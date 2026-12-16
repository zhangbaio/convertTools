using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public interface IKuaishouKdjGateway
{
    internal KuaishouShelfSkipStore? ShelfSkips => null;
    Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken);

    Task<string> PostJsonResponseAsync(string url, string body, CancellationToken cancellationToken) =>
        PostJsonAsync(url, body, cancellationToken);

    Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken);

    Task<string> GetAsync(string url, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    Task<string> PostBytesAsync(string url, byte[] body, CancellationToken cancellationToken, string? contentRange = null) =>
        throw new NotSupportedException();
}

public static class KuaishouUploadTransport
{
    public const string Playwright = "playwright";
    public const string Api = "api";

    public static bool IsApi(string? value)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text)
            || string.Equals(text, Api, StringComparison.OrdinalIgnoreCase);
    }
}

public static class KuaishouAuthCookies
{
    public static CookieContainer Load(string authStatePath)
    {
        if (string.IsNullOrWhiteSpace(authStatePath) || !File.Exists(authStatePath))
            throw new InvalidOperationException("快手登录态无效，请先扫码登录。");
        var container = new CookieContainer();
        if (AddFromFile(container, authStatePath) == 0)
            throw new InvalidOperationException("快手登录态无效，请先扫码登录。");
        return container;
    }

    public static void MergeInto(CookieContainer container, string authStatePath)
    {
        if (string.IsNullOrWhiteSpace(authStatePath) || !File.Exists(authStatePath))
            return;
        AddFromFile(container, authStatePath);
    }

    internal static void ReplaceFromFile(CookieContainer container, string authStatePath)
    {
        var replacement = Load(authStatePath);
        foreach (System.Net.Cookie cookie in container.GetAllCookies())
            cookie.Expired = true;
        container.Add(replacement.GetAllCookies());
    }

    public static void Store(string authStatePath, CookieContainer container)
    {
        if (string.IsNullOrWhiteSpace(authStatePath))
            throw new InvalidOperationException("快手登录态路径无效。");
        var fullPath = Path.GetFullPath(authStatePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        if (!File.Exists(fullPath))
            File.WriteAllText(fullPath, """{"cookies":[],"origins":[]}""");
        Save(fullPath, container);
    }

    public static void Save(string authStatePath, CookieContainer container)
    {
        if (string.IsNullOrWhiteSpace(authStatePath) || !File.Exists(authStatePath))
            return;
        var root = JsonNode.Parse(File.ReadAllText(authStatePath)) as JsonObject
            ?? throw new JsonException("快手登录态无法读取。");
        var cookies = root["cookies"] as JsonArray ?? new JsonArray();
        root["cookies"] = cookies;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uri in new[] { "https://kdj.kuaishou.com/", "https://id.kuaishou.com/" })
        {
            foreach (System.Net.Cookie cookie in container.GetCookies(new Uri(uri)))
            {
                if (!seen.Add(cookie.Name + "|" + DomainKey(cookie.Domain)))
                    continue;
                var match = Find(cookies, cookie.Name, cookie.Domain);
                if (match is null)
                    cookies.Add(ToNode(cookie));
                else
                {
                    match["value"] = cookie.Value;
                    if (cookie.Expires != DateTime.MinValue)
                        match["expires"] = ToNode(cookie)["expires"]!.DeepClone();
                }
            }
        }

        var temp = authStatePath + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            File.WriteAllText(temp, root.ToJsonString());
            File.Move(temp, authStatePath, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>读取登录态中的续期凭据。文件不可读时返回 null。</summary>
    public static (bool Present, DateTimeOffset? Expires)? ReadPassToken(string? authStatePath)
    {
        if (string.IsNullOrWhiteSpace(authStatePath) || !File.Exists(authStatePath))
            return null;
        try
        {
            var container = new CookieContainer();
            AddFromFile(container, authStatePath);
            if (container.GetCookies(KuaishouApiSession.PassportOrigin)["passToken"] is not { Expired: false, Value.Length: > 0 } token)
                return (false, null);
            return (true, token.Expires == DateTime.MinValue ? null : new DateTimeOffset(token.Expires.ToUniversalTime()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static int AddFromFile(CookieContainer container, string authStatePath)
    {
        using var stream = new FileStream(authStatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return AddFromState(container, reader.ReadToEnd());
    }

    internal static int AddFromState(CookieContainer container, string state)
    {
        using var document = JsonDocument.Parse(state);
        var count = 0;
        if (!document.RootElement.TryGetProperty("cookies", out var cookies) || cookies.ValueKind != JsonValueKind.Array)
            return 0;
        foreach (var item in cookies.EnumerateArray())
        {
            var domain = Text(item, "domain");
            if (!domain.Contains("kuaishou.com", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = Text(item, "name");
            var value = Text(item, "value");
            if (name.Length == 0 || value.Length == 0)
                continue;
            var path = Text(item, "path");
            if (path.Length == 0)
                path = "/";
            try
            {
                var cookie = new System.Net.Cookie(name, value, path, domain);
                if (item.TryGetProperty("expires", out var expires) && expires.TryGetDouble(out var unix) && unix > 0)
                    cookie.Expires = DateTimeOffset.FromUnixTimeSeconds((long)unix).UtcDateTime;
                if (item.TryGetProperty("secure", out var secure) && secure.ValueKind == JsonValueKind.True)
                    cookie.Secure = true;
                if (item.TryGetProperty("httpOnly", out var httpOnly) && httpOnly.ValueKind == JsonValueKind.True)
                    cookie.HttpOnly = true;
                container.Add(cookie);
                count++;
            }
            catch (CookieException)
            {
            }
            catch (ArgumentException)
            {
            }
        }

        return count;
    }

    private static JsonObject? Find(JsonArray cookies, string name, string domain)
    {
        var key = DomainKey(domain);
        foreach (var node in cookies)
        {
            if (node is not JsonObject item)
                continue;
            if (!string.Equals(NodeText(item["name"]), name, StringComparison.Ordinal))
                continue;
            if (DomainKey(NodeText(item["domain"])) == key)
                return item;
        }

        return null;
    }

    internal static JsonObject ToNode(System.Net.Cookie cookie)
    {
        var expires = cookie.Expires == DateTime.MinValue
            ? -1
            : new DateTimeOffset(cookie.Expires.ToUniversalTime()).ToUnixTimeSeconds();
        return new JsonObject
        {
            ["name"] = cookie.Name,
            ["value"] = cookie.Value,
            ["domain"] = cookie.Domain,
            ["path"] = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
            ["expires"] = expires,
            ["httpOnly"] = cookie.HttpOnly,
            ["secure"] = cookie.Secure,
            ["sameSite"] = "Lax",
        };
    }

    private static string DomainKey(string domain) => domain.Trim().TrimStart('.').ToLowerInvariant();

    private static string NodeText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}

public static class KuaishouPassTokenLogin
{
    public const string Message = "快手登录态无效，请先打开经营者管理平台。";
    private const string PassTokenPath = "/pass/kuaishou/login/passToken";

    public static bool IsRejected(string text) => TryRead(text, out _, out _);

    public static bool TryGetPassTokenUrl(string text, out string loginUrl)
    {
        loginUrl = string.Empty;
        return TryRead(text, out loginUrl, out var accepted) && accepted;
    }

    public static bool IsPassTokenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        return uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort
            && uri.Host.Equals("id.kuaishou.com", StringComparison.OrdinalIgnoreCase)
            && path.Equals(PassTokenPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPassportLogin(Uri? uri) =>
        uri is { IsAbsoluteUri: true } &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("passport.kuaishou.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.TrimEnd('/').Equals("/pc/account/login", StringComparison.Ordinal);

    private static bool TryRead(string text, out string loginUrl, out bool passToken)
    {
        loginUrl = string.Empty;
        passToken = false;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        try
        {
            using var body = JsonDocument.Parse(text);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out var result))
                return false;
            var rejected = (result.ValueKind == JsonValueKind.Number && result.TryGetInt32(out var code) && code == 109)
                || (result.ValueKind == JsonValueKind.String && result.GetString() == "109");
            if (!rejected)
                return false;
            if (root.TryGetProperty("loginUrl", out var url) && url.ValueKind == JsonValueKind.String)
            {
                var candidate = url.GetString()?.Trim() ?? string.Empty;
                if (IsPassTokenUrl(candidate))
                {
                    loginUrl = candidate;
                    passToken = true;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed class KuaishouPageGateway : IKuaishouKdjGateway
{
    private readonly IPage _page;

    public KuaishouPageGateway(IPage page) => _page = page;

    public async Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var raw = await _page.EvaluateAsync<string>(
            """
            async ({ url, body }) => {
              const response = await fetch(url, {
                method: 'POST', credentials: 'include',
                headers: { 'Content-Type': 'application/json' },
                body,
              });
              const text = await response.text();
              return JSON.stringify({ status: response.status, text: text.slice(0, 200000) });
            }
            """,
            new { url, body });
        return KuaishouSeriesDraftClient.Unwrap(raw, "快手接口");
    }

    public async Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"缺少{label}。", path);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        if (bytes.Length > byteLimit)
            throw new InvalidOperationException($"{label}超过 {byteLimit / 1024 / 1024} MB。");
        var payload = JsonSerializer.Serialize(new
        {
            name = Path.GetFileName(path),
            type = Mime(path),
            base64 = Convert.ToBase64String(bytes),
        });
        var raw = await _page.EvaluateAsync<string>(
            """
            async ({ url, payload }) => {
              const file = JSON.parse(payload);
              const binary = atob(file.base64);
              const bytes = new Uint8Array(binary.length);
              for (let index = 0; index < binary.length; index += 1) bytes[index] = binary.charCodeAt(index);
              const form = new FormData();
              form.append('file', new Blob([bytes], { type: file.type }), file.name);
              const response = await fetch(url, { method: 'POST', credentials: 'include', body: form });
              const text = await response.text();
              return JSON.stringify({ status: response.status, text: text.slice(0, 4000) });
            }
            """,
            new { url, payload });
        return KuaishouSeriesDraftClient.Unwrap(raw, label);
    }

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".pdf" => "application/pdf",
        _ => "image/jpeg",
    };
}

public enum KuaishouDispatchLoginState { Unknown, Verified, Expired }

public sealed class KuaishouApiSession : IDisposable, IKuaishouKdjGateway
{
    public const string Origin = "https://kdj.kuaishou.com";
    private static readonly ConcurrentDictionary<string, RefreshGate> RefreshGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _http;
    private readonly CookieContainer _cookies;
    private readonly string _authStatePath;
    private readonly RefreshGate _refreshGate;
    private int _loadedGeneration;
    internal KuaishouShelfSkipStore? ShelfSkips { get; set; }
    KuaishouShelfSkipStore? IKuaishouKdjGateway.ShelfSkips => ShelfSkips;
    internal KuaishouQueueSessionManager? QueueSession { get; set; }

    private KuaishouApiSession(HttpClient http, CookieContainer cookies, string authStatePath, RefreshGate refreshGate, int generation)
    {
        _http = http;
        _cookies = cookies;
        _authStatePath = authStatePath;
        _refreshGate = refreshGate;
        _loadedGeneration = generation;
    }

    public static KuaishouApiSession Open(string authStatePath, string? entryUrl = null)
    {
        var gate = GetRefreshGate(authStatePath);
        var generation = Volatile.Read(ref gate.Generation);
        var cookies = KuaishouAuthCookies.Load(authStatePath);
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
        };
        return new KuaishouApiSession(CreateClient(handler, entryUrl, KuaishouBrowserIdentity.ForStateFile(authStatePath)),
            cookies, authStatePath, gate, generation);
    }

    public static KuaishouApiSession Open(string authStatePath, HttpMessageHandler handler)
    {
        var gate = GetRefreshGate(authStatePath);
        var generation = Volatile.Read(ref gate.Generation);
        return new(CreateClient(handler, null, KuaishouBrowserIdentity.ForStateFile(authStatePath)),
            KuaishouAuthCookies.Load(authStatePath), authStatePath, gate, generation);
    }

    // Keep any ticket refresh in memory until the candidate session has been verified.
    internal static KuaishouApiSession OpenPending(CookieContainer cookies, HttpMessageHandler? handler)
    {
        handler ??= new HttpClientHandler { CookieContainer = cookies };
        return new(CreateClient(handler), cookies, "", new RefreshGate(), 0);
    }

    private static RefreshGate GetRefreshGate(string path) =>
        RefreshGates.GetOrAdd(Path.GetFullPath(path), _ => new RefreshGate());

    internal static async Task<DateTime?> SaveBrowserStateAsync(
        string path, string state, DateTime expectedWriteTime, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? bindIdentity = null, bool protectPrevious = false)
    {
        var gate = GetRefreshGate(path);
        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        var pending = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (File.GetLastWriteTimeUtc(path) != expectedWriteTime)
                return null;
            await File.WriteAllTextAsync(pending, state, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (protectPrevious)
            {
                if (File.GetLastWriteTimeUtc(path) != expectedWriteTime) return null;
                await KuaishouScan.CommitAsync(path, pending, state, bindIdentity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (bindIdentity is not null)
                    await bindIdentity(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(pending, path, overwrite: true);
            }
            Interlocked.Increment(ref gate.Generation);
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("已确认快手登录，但登录态写入失败。", ex);
        }
        finally
        {
            gate.Semaphore.Release();
            if (File.Exists(pending))
                File.Delete(pending);
        }
    }

    internal static async Task<DateTime?> ClearBrowserStateAsync(
        string path, DateTime expectedWriteTime, CancellationToken cancellationToken)
    {
        var gate = GetRefreshGate(path);
        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.GetLastWriteTimeUtc(path) != expectedWriteTime)
                return null;

            File.Delete(path);
            File.Delete(path + ".previous.enc");
            Interlocked.Increment(ref gate.Generation);
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("快手网页已退出，但本机登录态清除失败。", ex);
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    internal static async Task<KuaishouOperatorIdentity?> ReadOperatorIdentityAsync(
        string state, string entryUrl, CancellationToken cancellationToken, PublishPlatform? requiredEdition = null,
        Action<PublishPlatform>? onEdition = null)
    {
        var cookies = new CookieContainer();
        if (KuaishouAuthCookies.AddFromState(cookies, state) == 0)
            return null;

        using var http = CreateClient(new HttpClientHandler
        {
            CookieContainer = cookies,
            AllowAutoRedirect = false,
        }, entryUrl, KuaishouBrowserIdentity.FromState(state));
        http.Timeout = TimeSpan.FromSeconds(15);
        using var response = await http.GetAsync(OperatorIdentityUrl, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        var profile = KuaishouOperatorIdentity.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        if (profile is null || requiredEdition is null && onEdition is null)
            return profile;
        var edition = await KuaishouCookieImport.ReadEditionAsync(http, cancellationToken).ConfigureAwait(false);
        onEdition?.Invoke(edition);
        if (requiredEdition is not null && edition != requiredEdition) return null;
        return await profile.CompleteNameAsync(http, cancellationToken).ConfigureAwait(false);
    }

    public static Task<KuaishouDispatchLoginState> ProbeDispatchLoginAsync(string? path, CancellationToken cancellationToken) =>
        ProbeDispatchLoginAsync(path, cancellationToken, null);

    internal static async Task<KuaishouDispatchLoginState> ProbeDispatchLoginAsync(string? path, CancellationToken cancellationToken,
        Action<KuaishouOperatorIdentity>? onIdentity)
    {
        if (string.IsNullOrWhiteSpace(path))
            return KuaishouDispatchLoginState.Expired;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            var state = await File.ReadAllTextAsync(path, timeout.Token).ConfigureAwait(false);
            var cookies = new CookieContainer();
            if (KuaishouAuthCookies.AddFromState(cookies, state) == 0)
                return KuaishouDispatchLoginState.Expired;
            var browser = KuaishouBrowserIdentity.FromState(state);
            using var http = CreateClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }, null, browser);
            using var response = await http.GetAsync(OperatorIdentityUrl, timeout.Token).ConfigureAwait(false);
            var text = response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false)
                : "";
            if (KuaishouPassTokenLogin.IsRejected(text))
            {
                KuaishouPassTokenLogin.TryGetPassTokenUrl(text, out var loginUrl);
                var renewed = await RenewAsync(cookies, loginUrl, timeout.Token, browser).ConfigureAwait(false);
                return renewed == KuaishouDispatchLoginState.Verified &&
                       !await SaveRenewalAsync(path, stamp, cookies, timeout.Token).ConfigureAwait(false)
                    ? KuaishouDispatchLoginState.Unknown
                    : renewed;
            }
            var result = AssessDispatchLoginResponse(response.StatusCode, response.Headers.Location, text);
            if (onIdentity != null && result == KuaishouDispatchLoginState.Verified &&
                KuaishouOperatorIdentity.Parse(text) is { } identity)
            {
                // A nickname lookup must not turn an already verified login into a timeout.
                try { onIdentity(await identity.CompleteNameAsync(http, timeout.Token).ConfigureAwait(false)); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { onIdentity(identity); }
            }
            return result;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return KuaishouDispatchLoginState.Expired;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException)
        {
            return KuaishouDispatchLoginState.Unknown;
        }
    }

    internal const string PassTokenRenewUrl = "https://id.kuaishou.com/pass/kuaishou/login/passToken?sid=kuaishou.cebp.skit" +
        "&callback=https%3A%2F%2Fkdj.kuaishou.com%2Frest%2Finfra%2Fsts%3FfollowUrl%3Dhttp%253A%252F%252Fkdj.kuaishou.com%252F";
    internal static readonly Uri PassportOrigin = new("https://id.kuaishou.com/");

    internal static bool HasPassToken(CookieContainer cookies) =>
        cookies.GetCookies(PassportOrigin)["passToken"] is { Expired: false, Value.Length: > 0 };

    /// <summary>用 passToken 换取新会话。成功时新 Cookie 写入 <paramref name="cookies"/>。</summary>
    internal static async Task<KuaishouDispatchLoginState> RenewAsync(CookieContainer cookies, string? loginUrl,
        CancellationToken cancellationToken, KuaishouBrowserIdentity? browser = null)
    {
        if (!HasPassToken(cookies))
            return KuaishouDispatchLoginState.Expired;
        var url = !string.IsNullOrEmpty(loginUrl) && KuaishouPassTokenLogin.IsPassTokenUrl(loginUrl) ? loginUrl : PassTokenRenewUrl;
        using (var http = CreateClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = true }, null, browser))
        using (var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false))
        {
            if ((int)response.StatusCode is >= 500 or 408 or 429)
                return KuaishouDispatchLoginState.Unknown;
            // An accepted passToken hands over to the kdj callback; a rejected one stays on id/passport.
            if (response.RequestMessage?.RequestUri?.Host != new Uri(Origin).Host)
                return KuaishouDispatchLoginState.Expired;
        }

        using var verify = CreateClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }, null, browser);
        using var check = await verify.GetAsync(OperatorIdentityUrl, cancellationToken).ConfigureAwait(false);
        var text = check.IsSuccessStatusCode ? await check.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false) : "";
        var state = AssessDispatchLoginResponse(check.StatusCode, check.Headers.Location, text);
        return state == KuaishouDispatchLoginState.Unknown && KuaishouPassTokenLogin.IsRejected(text)
            ? KuaishouDispatchLoginState.Expired
            : state;
    }

    private static async Task<bool> SaveRenewalAsync(string path, DateTime stamp, CookieContainer cookies, CancellationToken ct)
    {
        var gate = GetRefreshGate(path);
        await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.GetLastWriteTimeUtc(path) != stamp)
                return false;
            KuaishouAuthCookies.Save(path, cookies);
            Interlocked.Increment(ref gate.Generation);
            return true;
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    internal string? GetPassToken() => _cookies.GetCookies(PassportOrigin)["passToken"] is { Expired: false } token
        ? token.Value : null;

    internal static KuaishouDispatchLoginState AssessDispatchLoginResponse(HttpStatusCode status, Uri? redirect, string body)
    {
        if (status == HttpStatusCode.Unauthorized ||
            ((int)status is >= 300 and < 400 && KuaishouPassTokenLogin.IsPassportLogin(redirect)))
            return KuaishouDispatchLoginState.Expired;
        if ((int)status is < 200 or >= 300)
            return KuaishouDispatchLoginState.Unknown;
        if (KuaishouOperatorIdentity.Parse(body) is not null)
            return KuaishouDispatchLoginState.Verified;
        if (KuaishouPassTokenLogin.IsRejected(body) && !KuaishouPassTokenLogin.TryGetPassTokenUrl(body, out _))
            return KuaishouDispatchLoginState.Expired;
        return KuaishouDispatchLoginState.Unknown;
    }

    internal const string OperatorIdentityUrl = Origin + "/rest/ad/miniSeries/pc/teacher/info?withToken=false";

    internal static HttpClient CreateClient(HttpMessageHandler handler, string? entryUrl = null,
        KuaishouBrowserIdentity? browser = null)
    {
        if (handler is HttpClientHandler client)
            client.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli;
        var http = new HttpClient(new KuaishouBrowserIdentity.Handler(browser ?? KuaishouBrowserIdentity.Fallback, handler))
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", Origin);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", entryUrl ?? Origin + "/home/content/content-management");
        return http;
    }

    public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, url, new StringContent(body, Encoding.UTF8, "application/json"), cancellationToken);

    public Task<string> PostJsonResponseAsync(string url, string body, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, url, new StringContent(body, Encoding.UTF8, "application/json"),
            cancellationToken, validateBusinessResult: false);

    public async Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"缺少{label}。", path);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        if (bytes.Length > byteLimit)
            throw new InvalidOperationException($"{label}超过 {byteLimit / 1024 / 1024} MB。");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(Mime(path));
        form.Add(file, "file", Path.GetFileName(path));
        return await SendAsync(HttpMethod.Post, url, form, cancellationToken);
    }

    public Task<string> PostBytesAsync(string url, byte[] body, CancellationToken cancellationToken, string? contentRange = null)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (!string.IsNullOrWhiteSpace(contentRange))
            content.Headers.TryAddWithoutValidation("Content-Range", contentRange);
        return SendAsync(HttpMethod.Post, url, content, cancellationToken);
    }

    public Task<string> GetAsync(string url, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, url, null, cancellationToken);

    internal string GetOperatorCookieHeader(KuaishouOperatorPortal portal) =>
        KuaishouCookieExport.GetHeader(_cookies, portal);

    public void Dispose() => _http.Dispose();

    private async Task<string> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken cancellationToken,
        bool validateBusinessResult = true)
    {
        var request = await BufferAsync(method, url, content, cancellationToken).ConfigureAwait(false);
        if (QueueSession is { } queue)
        {
            // Creation and submission need draft reconciliation. Let their caller resume from its checkpoint.
            if (url == KuaishouApiVideoUploader.SubmitUrl || url == KuaishouSeriesDraftClient.CreateUrl ||
                url == KuaishouNativeDraftClient.ApiRoot + "/content/manage/create/baseInfo" ||
                url == KuaishouNativeDraftClient.ApiRoot + "/content/asset/manage/create")
                await queue.WaitAsync(cancellationToken).ConfigureAwait(false);
            else
                return await queue.RunAsync(() => SendBufferedAsync(request, validateBusinessResult, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
        }
        return await SendBufferedAsync(request, validateBusinessResult, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SendBufferedAsync(BufferedRequest request, bool validateBusinessResult, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _loadedGeneration) != Volatile.Read(ref _refreshGate.Generation))
        {
            await _refreshGate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ReloadCookiesIfReplaced();
            }
            finally
            {
                _refreshGate.Semaphore.Release();
            }
        }
        var text = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        if (!KuaishouPassTokenLogin.IsRejected(text))
        {
            if (validateBusinessResult)
                EnsureBusinessSuccess(text);
            return text;
        }

        if (!KuaishouPassTokenLogin.TryGetPassTokenUrl(text, out var loginUrl))
            throw new InvalidOperationException(KuaishouPassTokenLogin.Message);
        await RefreshAsync(loginUrl, cancellationToken).ConfigureAwait(false);
        text = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        if (KuaishouPassTokenLogin.IsRejected(text))
            throw new InvalidOperationException(KuaishouPassTokenLogin.Message);
        if (validateBusinessResult)
            EnsureBusinessSuccess(text);
        return text;
    }

    private async Task RefreshAsync(string loginUrl, CancellationToken cancellationToken)
    {
        var gate = _refreshGate;
        var seen = Volatile.Read(ref _loadedGeneration);
        await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref gate.Generation) != seen)
            {
                ReloadCookiesIfReplaced();
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, loginUrl);
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 500 or 408 or 429)
                throw new HttpRequestException($"快手会话刷新返回 HTTP {(int)response.StatusCode}。", null, response.StatusCode);
            if ((int)response.StatusCode >= 400)
                throw new InvalidOperationException(KuaishouPassTokenLogin.Message);
            try
            {
                if (_authStatePath.Length > 0)
                    KuaishouAuthCookies.Save(_authStatePath, _cookies);
                Volatile.Write(ref _loadedGeneration, Interlocked.Increment(ref gate.Generation));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    private void ReloadCookiesIfReplaced()
    {
        var generation = Volatile.Read(ref _refreshGate.Generation);
        if (Volatile.Read(ref _loadedGeneration) == generation)
            return;
        KuaishouAuthCookies.ReplaceFromFile(_cookies, _authStatePath);
        Volatile.Write(ref _loadedGeneration, generation);
    }

    private async Task<string> DispatchAsync(BufferedRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(request.Method, request.Url);
        if (request.Body is not null)
        {
            var content = new ByteArrayContent(request.Body);
            if (request.ContentType is not null)
                content.Headers.ContentType = request.ContentType;
            if (!string.IsNullOrWhiteSpace(request.ContentRange))
                content.Headers.TryAddWithoutValidation("Content-Range", request.ContentRange);
            message.Content = content;
        }

        using var response = await _http.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status is 401 or 403 && KuaishouPassTokenLogin.IsRejected(text)) return text;
        if (KuaishouPassTokenLogin.IsPassportLogin(response.RequestMessage?.RequestUri) ||
            status == 401 && request.Url.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("快手登录态无效，请先扫码登录。");
        if (status == 403)
            throw new InvalidOperationException("快手接口拒绝访问，请核对当前账号权限。");
        if (status >= 500 || status is 408 or 429)
            throw new HttpRequestException($"快手接口返回 HTTP {status}。", null, response.StatusCode);
        if (status is < 200 or >= 300)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(text) ? $"快手接口返回 HTTP {status}。" : $"快手接口返回 HTTP {status}。{Trim(text)}");
        return text;
    }

    private static async Task<BufferedRequest> BufferAsync(HttpMethod method, string url, HttpContent? content, CancellationToken cancellationToken)
    {
        if (content is null)
            return new BufferedRequest(method, url, null, null, null);
        var body = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var contentType = content.Headers.ContentType is null ? null : MediaTypeHeaderValue.Parse(content.Headers.ContentType.ToString());
        var contentRange = content.Headers.TryGetValues("Content-Range", out var ranges) ? ranges.FirstOrDefault() : null;
        return new BufferedRequest(method, url, body, contentType, contentRange);
    }

    private static void EnsureBusinessSuccess(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        try
        {
            using var body = JsonDocument.Parse(text);
            var root = body.RootElement;
            if (root.ValueKind == JsonValueKind.Object && ShouldCheckKdjResult(root))
                KuaishouSeriesDraft.EnsureSuccess(root);
        }
        catch (JsonException)
        {
        }
    }

    private static bool ShouldCheckKdjResult(JsonElement root)
    {
        if (root.TryGetProperty("result", out _) ||
            root.TryGetProperty("miniSeriesId", out _) ||
            root.TryGetProperty("imgKey", out _))
            return true;
        var fragment = root.TryGetProperty("fragment_index", out _) || root.TryGetProperty("fragmentIndex", out _);
        return !fragment && KuaishouSeriesDraft.ReadMessage(root).Length > 0;
    }

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".pdf" => "application/pdf",
        _ => "image/jpeg",
    };

    private static string Trim(string text) => text.Length <= 180 ? text : text[..180];

    private readonly record struct BufferedRequest(
        HttpMethod Method,
        string Url,
        byte[]? Body,
        MediaTypeHeaderValue? ContentType,
        string? ContentRange);

    private sealed class RefreshGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Generation;
    }
}
