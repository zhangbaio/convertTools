using System.Net;
using PlatformPublisher.Common.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed class KuaishouLoginValidationException(string message) : InvalidOperationException(message);

public sealed class KuaishouVerificationRequiredException(string message) : InvalidOperationException(message);

internal sealed class KuaishouPasswordRejectedException(string message) : InvalidOperationException(message);

public sealed record KuaishouLoginResult(string Nickname, string Company, string StatePath, DateTime SavedAtUtc)
{
    internal KuaishouOperatorIdentity? Identity { get; init; }
}

public static class KuaishouPasswordLogin
{
    internal const string Sid = "kuaishou.cebp.skit";
    private const string LoginUrl = "https://id.kuaishou.com/pass/kuaishou/login/phone/v2";
    private const string PublicKey =
        "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAjWfCb9IR5pMheXLUHCQko8VddGGDZ2jN0Edj/yQoXl91plE6r/muh1oKeuWtSpDwqDDAO5s3lHYfPFb45eWTky0a4ijOBlGbls5WJBQqoqD3gYTPcZyc1KFmn9wRTbNLMFhWN2kCHzo6YOO9kRcCQdAuXaj2sxFrirdglL8v7I0gp0n2ME+3V4Jwiv86cL24t6DfzxHqW/CO7Q/7P6bE5xVZHkuup7J1vXrjewN0r9nXovmahYlLIop4QuWC6zDVHDSTk/SXifHJBidOgEWHKgQSC5FS3xism5bth8XKWu4WX/z2pND4vA4STNE9LwULQPX2MJFjqUdYG7fBePZnIwIDAQAB";
    private const string NonceAlphabet = "ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678";
    internal static Func<HttpMessageHandler>? Transport { get; set; }
    internal static Func<string, HttpMessageHandler>? SessionTransport { get; set; }

    public static async Task EnsureAsync(KuaishouPersonalConfig config, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var phone = NormalizePhone(config.LoginPhone);
        var password = config.LoginPassword ?? "";
        if (phone.Length == 0 && password.Length == 0)
            return;
        var path = config.SessionAuthStatePath;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("快手登录态路径无效。");
        var stamp = File.GetLastWriteTimeUtc(path);
        if (await SessionWorksAsync(config, cancellationToken).ConfigureAwait(false))
            return;
        if (phone.Length == 0 || password.Length == 0)
            throw new InvalidOperationException("自动登录需要同时填写登录账号和登录密码。");

        progress?.Report("登录态已失效，正在用账号密码登录。");
        try
        {
            var cookies = await LoginAsync(config, phone, password, cancellationToken).ConfigureAwait(false);
            if (!await SessionWorksAsync(config, cancellationToken, cookies).ConfigureAwait(false))
                throw new InvalidOperationException("账号密码登录后仍无法访问经营者平台。");
            if (!string.IsNullOrWhiteSpace(config.KuaishouId) || !string.IsNullOrWhiteSpace(config.KuaishouNickname))
                await VerifyAccountAsync(config, config.StoragePlatform, config.KuaishouNickname, cookies, cancellationToken)
                    .ConfigureAwait(false);
            await SaveSessionAsync(path, cookies, stamp, cancellationToken).ConfigureAwait(false);
        }
        catch (KuaishouVerificationRequiredException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        progress?.Report("账号密码登录成功。");
    }

    private static async Task<bool> SessionWorksAsync(KuaishouPersonalConfig config, CancellationToken cancellationToken,
        CookieContainer? pending = null)
    {
        var path = config.SessionAuthStatePath;
        if (string.IsNullOrWhiteSpace(path) || pending is null && !File.Exists(path))
            return false;
        try
        {
            var handler = SessionTransport?.Invoke(path);
            using var session = pending is not null
                ? KuaishouApiSession.OpenPending(pending, handler)
                : handler is null ? KuaishouApiSession.Open(path) : KuaishouApiSession.Open(path, handler);
            var native = config.ResolveUploadPortal() == KuaishouOperatorPortal.Native;
            var url = native
                ? KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath
                : KuaishouShelfApi.ListUrl;
            var body = native
                ? """{"seriesAuditStatus":4,"pageQueryParam":{"pageIndex":1,"pageSize":1}}"""
                : KuaishouShelfApi.ListBody(1, 1, 0, 0, []);
            await session.PostJsonAsync(url, body, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException ex) when (IsLoginFailure(ex))
        {
            return false;
        }
    }

    public static async Task<KuaishouLoginResult> SignInAsync(
        PublishJob job, KuaishouOperatorPortal portal, string phone, string password, CancellationToken ct,
        string? nickname = null)
    {
        var config = KuaishouPersonalConfig.Load(job);
        return await SignInAsync(job, config, portal, phone, password, ct, nickname).ConfigureAwait(false);
    }

    internal static async Task<KuaishouLoginResult> SignInAsync(
        PublishJob job, KuaishouPersonalConfig config, KuaishouOperatorPortal portal,
        string phone, string password, CancellationToken ct, string? nickname = null)
    {
        ct.ThrowIfCancellationRequested();
        phone = NormalizePhone(phone);
        if (phone.Length != 11 || !phone.All(char.IsAsciiDigit))
            throw new KuaishouLoginValidationException("请输入有效的快手登录手机号。");
        if (password.Length == 0 && phone == NormalizePhone(config.LoginPhone))
            password = config.LoginPassword;
        if (string.IsNullOrEmpty(password))
            throw new KuaishouLoginValidationException("请填写该手机号对应的登录密码。");

        var path = config.SessionAuthStatePath;
        var stamp = File.GetLastWriteTimeUtc(path);
        config.UploadPortal = portal;
        var cookies = await LoginAsync(config, phone, password, ct).ConfigureAwait(false);
        var expectedName = string.IsNullOrWhiteSpace(nickname) ? config.KuaishouNickname : nickname.Trim();
        if (string.IsNullOrWhiteSpace(expectedName)) expectedName = job.AccountName;
        var verified = await VerifyAccountAsync(config, job.Platform, expectedName, cookies, ct).ConfigureAwait(false);
        var identity = new KuaishouOperatorIdentity(verified.UserId, verified.Nickname);
        var written = await SaveSessionAsync(path, cookies, stamp, ct,
            token => KuaishouPersonalConfig.BindIdentityAsync(job, identity, token, config.KuaishouNickname, nickname)).ConfigureAwait(false);
        return new(verified.Nickname, verified.Company, path, written)
            { Identity = identity with { HeadUrl = verified.HeadUrl } };
    }

    private static async Task<KuaishouCookieImport.VerifiedAccount> VerifyAccountAsync(
        KuaishouPersonalConfig config, PublishPlatform platform, string expectedName, CookieContainer cookies, CancellationToken ct)
    {
        using var handler = SessionTransport?.Invoke(config.SessionAuthStatePath) ?? new HttpClientHandler
        {
            CookieContainer = cookies, AllowAutoRedirect = false,
        };
        using var http = new HttpClient(new KuaishouBrowserIdentity.Handler(
            KuaishouBrowserIdentity.ForStateFile(config.SessionAuthStatePath), handler)) { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.Referrer = new Uri(config.ResolveUploadPortal() == KuaishouOperatorPortal.Native
            ? KuaishouNativeDraftClient.EntryUrl : config.EntryUrl);
        var verified = await KuaishouCookieImport.VerifyAsync(http, cookies, ct).ConfigureAwait(false);
        if (verified.Platform != platform)
            throw new KuaishouLoginValidationException("登录账号的分账类型与当前档案不一致。");
        var expected = KuaishouOperatorIdentity.FromConfiguration(config.KuaishouId, expectedName);
        var identity = new KuaishouOperatorIdentity(verified.UserId, verified.Nickname);
        if (!identity.Matches(expected))
            throw new KuaishouLoginValidationException("登录账号与当前档案不匹配，请核对手机号和快手昵称。");

        return verified;
    }

    private static async Task<DateTime> SaveSessionAsync(string path, CookieContainer cookies, DateTime stamp,
        CancellationToken ct, Func<CancellationToken, Task>? bindIdentity = null)
    {
        var browser = KuaishouBrowserIdentity.RecordedIn(path);
        var state = JsonSerializer.Serialize(new
        {
            cookies = cookies.GetAllCookies().Cast<Cookie>().Where(cookie => !cookie.Expired)
                .Select(KuaishouAuthCookies.ToNode),
            origins = browser is null ? Array.Empty<object>() : new[] { browser.ToOrigin() },
        });
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var written = await KuaishouApiSession.SaveBrowserStateAsync(path, state, stamp, ct, bindIdentity).ConfigureAwait(false);
        if (written is null)
            throw new KuaishouLoginValidationException("登录态已被更新，请刷新后重试。");
        return written.Value;
    }

    private static async Task<CookieContainer> LoginAsync(KuaishouPersonalConfig config, string phone, string password, CancellationToken cancellationToken)
    {
        var path = config.SessionAuthStatePath;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("快手登录态路径无效。");
        var cookies = new CookieContainer();
        var handler = Transport?.Invoke() ?? new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
        };
        if (handler is HttpClientHandler clientHandler)
        {
            clientHandler.CookieContainer = cookies;
            clientHandler.UseCookies = true;
            clientHandler.AllowAutoRedirect = true;
        }

        if (handler is HttpClientHandler decompressing)
            decompressing.AutomaticDecompression = DecompressionMethods.All;
        using var http = new HttpClient(new KuaishouBrowserIdentity.Handler(KuaishouBrowserIdentity.ForStateFile(path), handler),
            disposeHandler: Transport is null) { Timeout = TimeSpan.FromSeconds(30) };
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var nonce = CreateNonce();
        using var login = new HttpRequestMessage(HttpMethod.Post, LoginUrl);
        login.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["sid"] = Sid,
            ["countryCode"] = "+86",
            ["phone"] = Encrypt(phone),
            ["password"] = Encrypt($"{timestamp}_{nonce}_{password}"),
            ["ignorePwd"] = "false",
            ["ignoreAccount"] = "false",
            ["channelType"] = "PC_PAGE",
        });
        login.Headers.TryAddWithoutValidation("yzzh-vs", "version0");
        login.Headers.TryAddWithoutValidation("yzzh-tsp", timestamp);
        login.Headers.TryAddWithoutValidation("yzzh-nc", nonce);
        login.Headers.TryAddWithoutValidation("Origin", "https://passport.kuaishou.com");
        login.Headers.TryAddWithoutValidation("Referer", "https://passport.kuaishou.com/");
        using var loginResponse = await http.SendAsync(login, cancellationToken).ConfigureAwait(false);
        CaptureCookies(cookies, login.RequestUri!, loginResponse);
        var loginText = await loginResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!loginResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"账号密码登录失败，接口返回 HTTP {(int)loginResponse.StatusCode}。");
        using var loginJson = JsonDocument.Parse(loginText);
        var root = loginJson.RootElement;
        EnsureLoginAccepted(root);
        var sid = ReadString(root, "sid");
        if (sid.Length == 0)
            sid = Sid;
        var authToken = ReadString(root, sid + ".at");
        var stsUrl = ReadString(root, "stsUrl");
        if (authToken.Length == 0 || stsUrl.Length == 0)
            throw new InvalidOperationException("账号密码登录后没有返回经营者平台登录凭证。");

        var follow = config.ResolveUploadPortal() == KuaishouOperatorPortal.Native
            ? KuaishouNativeDraftClient.EntryUrl
            : config.EntryUrl;
        var sts = new UriBuilder(stsUrl)
        {
            Query = "authToken=" + Uri.EscapeDataString(authToken) +
                    "&sid=" + Uri.EscapeDataString(sid) +
                    "&followUrl=" + Uri.EscapeDataString(follow),
        }.Uri;
        using var stsRequest = new HttpRequestMessage(HttpMethod.Get, sts);
        using var stsResponse = await http.SendAsync(stsRequest, cancellationToken).ConfigureAwait(false);
        CaptureCookies(cookies, sts, stsResponse);
        if (!stsResponse.IsSuccessStatusCode)
            throw new InvalidOperationException("账号密码登录后换取经营者平台登录态失败。");
        if (!HasOperatorCookies(cookies))
            throw new InvalidOperationException("账号密码登录后没有写入经营者平台登录态。");
        return cookies;
    }

    private static void EnsureLoginAccepted(JsonElement root)
    {
        var result = root.TryGetProperty("result", out var value) && value.TryGetInt32(out var code) ? code : 0;
        if (result is 100110013 or 101100128)
            throw new KuaishouVerificationRequiredException("账号密码登录需要验证码，请在快手窗口内完成验证。");
        if (result is >= 400001 and <= 410999)
            throw new KuaishouVerificationRequiredException("账号密码登录需要身份验证，请在快手窗口内完成验证。");
        if (result == 1)
            return;
        var message = ReadString(root, "error_msg");
        if (message.Length == 0)
            message = ReadString(root, "errorMsg");
        throw new KuaishouPasswordRejectedException(message.Length == 0 ? "账号密码登录失败。" : $"账号密码登录失败：{message}");
    }

    private static bool HasOperatorCookies(CookieContainer cookies)
    {
        foreach (var uri in new[] { "https://kdj.kuaishou.com/", "https://id.kuaishou.com/" })
        {
            if (cookies.GetCookies(new Uri(uri)).Count > 0)
                return true;
        }

        return false;
    }

    private static void CaptureCookies(CookieContainer container, Uri requestUri, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var lines))
            return;
        foreach (var line in lines)
        {
            var parts = line.Split(';');
            var pair = parts[0].Split('=', 2);
            if (pair.Length != 2 || pair[0].Trim().Length == 0)
                continue;
            var domain = requestUri.Host;
            var path = "/";
            var secure = false;
            var httpOnly = false;
            for (var i = 1; i < parts.Length; i++)
            {
                var item = parts[i].Trim();
                if (item.StartsWith("domain=", StringComparison.OrdinalIgnoreCase))
                    domain = item["domain=".Length..].Trim();
                else if (item.StartsWith("path=", StringComparison.OrdinalIgnoreCase))
                    path = item["path=".Length..].Trim();
                else if (item.Equals("secure", StringComparison.OrdinalIgnoreCase))
                    secure = true;
                else if (item.Equals("httponly", StringComparison.OrdinalIgnoreCase))
                    httpOnly = true;
            }

            if (path.Length == 0)
                path = "/";
            try
            {
                var cookie = new Cookie(pair[0].Trim(), pair[1].Trim(), path, domain)
                {
                    Secure = secure,
                    HttpOnly = httpOnly,
                };
                container.Add(cookie);
            }
            catch (CookieException)
            {
            }
        }
    }

    private static string Encrypt(string text)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
        var cipher = rsa.Encrypt(Encoding.UTF8.GetBytes(text), RSAEncryptionPadding.Pkcs1);
        return Convert.ToHexString(cipher).ToLowerInvariant();
    }

    private static string CreateNonce()
    {
        Span<byte> bytes = stackalloc byte[10];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[bytes.Length];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = NonceAlphabet[bytes[i] % NonceAlphabet.Length];
        return new string(chars);
    }

    internal static string NormalizePhone(string? phone)
    {
        var text = (phone ?? "").Trim().Replace(" ", "").Replace("-", "");
        if (text.StartsWith("+86", StringComparison.Ordinal))
            text = text[3..];
        else if (text.StartsWith("86", StringComparison.Ordinal) && text.Length > 11)
            text = text[2..];
        return text;
    }

    private static string ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";

    private static bool IsLoginFailure(Exception ex) =>
        ex.Message.Contains("登录态", StringComparison.Ordinal);
}
