using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlatformPublisher.Kuaishou.Publishing;

/// <summary>接口请求所模拟的浏览器。与创建登录态的浏览器保持一致，降低被风控识别为脚本的概率。</summary>
public sealed partial record KuaishouBrowserIdentity(string UserAgent, string Brands, string Platform)
{
    /// <summary>扫码浏览器写入 kdj 页面本地存储的键名，随登录态文件一起保存和同步。</summary>
    internal const string StorageKey = "yunfan.kuaishou.browser";

    internal const string CaptureScript = """
        (() => {
          try {
            if (location.origin !== 'https://kdj.kuaishou.com' || /Headless/i.test(navigator.userAgent)) return;
            const data = navigator.userAgentData;
            localStorage.setItem('yunfan.kuaishou.browser', JSON.stringify({
              userAgent: navigator.userAgent,
              brands: data ? data.brands.map(b => `"${b.brand}";v="${b.version}"`).join(', ') : '',
              platform: data ? data.platform : '',
            }));
          } catch {}
        })();
        """;

    private static KuaishouBrowserIdentity? _fallback;

    /// <summary>没有记录来源浏览器时使用本机扫码浏览器的版本。</summary>
    public static KuaishouBrowserIdentity Fallback
    {
        get => Volatile.Read(ref _fallback) ?? Interlocked.CompareExchange(ref _fallback, FromVersion(DetectLocalVersion()), null) ?? _fallback!;
        internal set => Volatile.Write(ref _fallback, value);
    }

    public static KuaishouBrowserIdentity? FromUserAgent(string? userAgent)
    {
        var text = userAgent?.Trim() ?? "";
        if (text.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase))
            text = text["User-Agent:".Length..].Trim();
        if (text.Length is 0 or > 512 || text.Any(char.IsControl) || !text.StartsWith("Mozilla/5.0 ", StringComparison.Ordinal) ||
            text.Contains("Headless", StringComparison.OrdinalIgnoreCase) || ChromeVersion().Match(text) is not { Success: true } chrome)
            return null;
        var major = chrome.Groups[1].Value;
        var edge = EdgeVersion().Match(text);
        var brands = edge.Success
            ? $"\"Chromium\";v=\"{major}\", \"Microsoft Edge\";v=\"{edge.Groups[1].Value}\", \"Not:A-Brand\";v=\"99\""
            : $"\"Google Chrome\";v=\"{major}\", \"Chromium\";v=\"{major}\", \"Not:A-Brand\";v=\"99\"";
        return new(text, brands, PlatformOf(text));
    }

    internal static KuaishouBrowserIdentity FromVersion(string? version)
    {
        var major = int.TryParse(version?.Split('.')[0], out var value) && value > 0 ? value : 145;
        return new($"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{major}.0.0.0 Safari/537.36",
            $"\"Chromium\";v=\"{major}\", \"Not:A-Brand\";v=\"99\"", "Windows");
    }

    /// <summary>读取登录态中记录的来源浏览器；没有记录时返回 null。</summary>
    public static KuaishouBrowserIdentity? FromState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
            return null;
        try
        {
            using var document = JsonDocument.Parse(state);
            if (!document.RootElement.TryGetProperty("origins", out var origins) || origins.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var origin in origins.EnumerateArray())
            {
                if (origin.ValueKind != JsonValueKind.Object || !origin.TryGetProperty("origin", out var name) ||
                    name.GetString() != KuaishouApiSession.Origin ||
                    !origin.TryGetProperty("localStorage", out var items) || items.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var key) ||
                        key.GetString() != StorageKey || !item.TryGetProperty("value", out var value) ||
                        value.ValueKind != JsonValueKind.String)
                        continue;
                    using var stored = JsonDocument.Parse(value.GetString()!);
                    var root = stored.RootElement;
                    if (FromUserAgent(Text(root, "userAgent")) is not { } identity)
                        return null;
                    var brands = Text(root, "brands");
                    var platform = Text(root, "platform");
                    return identity with
                    {
                        Brands = brands.Length is > 0 and < 512 && !brands.Any(char.IsControl) ? brands : identity.Brands,
                        Platform = platform.Length is > 0 and < 64 && !platform.Any(char.IsControl) ? platform : identity.Platform,
                    };
                }
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    public static KuaishouBrowserIdentity ForStateFile(string? path) => RecordedIn(path) ?? Fallback;

    internal static KuaishouBrowserIdentity? RecordedIn(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? FromState(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>写入 kdj 本地存储的记录，可直接放进登录态的 origins。</summary>
    internal object ToOrigin() => new
    {
        origin = KuaishouApiSession.Origin,
        localStorage = new[]
        {
            new { name = StorageKey, value = JsonSerializer.Serialize(new { userAgent = UserAgent, brands = Brands, platform = Platform }) },
        },
    };

    /// <summary>按浏览器在 kdj 页面内发起接口请求时的方式补齐请求头。</summary>
    internal void Apply(HttpRequestMessage request)
    {
        var headers = request.Headers;
        headers.Remove("User-Agent");
        headers.TryAddWithoutValidation("User-Agent", UserAgent);
        TryAdd(headers, "sec-ch-ua", Brands);
        TryAdd(headers, "sec-ch-ua-mobile", "?0");
        TryAdd(headers, "sec-ch-ua-platform", $"\"{Platform}\"");
        if (headers.Accept.Count == 0)
            headers.TryAddWithoutValidation("Accept", request.Method == HttpMethod.Get
                ? "application/json" : "application/json, text/plain, */*");
        if (headers.AcceptLanguage.Count == 0)
            headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        if (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
            headers.Remove("Origin");
        var host = request.RequestUri?.Host ?? "";
        var page = headers.Referrer?.Host ?? new Uri(KuaishouApiSession.Origin).Host;
        TryAdd(headers, "sec-fetch-site", string.Equals(host, page, StringComparison.OrdinalIgnoreCase) ? "same-origin"
            : host.EndsWith(".kuaishou.com", StringComparison.OrdinalIgnoreCase) && page.EndsWith(".kuaishou.com", StringComparison.OrdinalIgnoreCase)
                ? "same-site" : "cross-site");
        TryAdd(headers, "sec-fetch-mode", "cors");
        TryAdd(headers, "sec-fetch-dest", "empty");
    }

    private static void TryAdd(HttpRequestHeaders headers, string name, string value)
    {
        if (!headers.Contains(name))
            headers.TryAddWithoutValidation(name, value);
    }

    private static string PlatformOf(string userAgent) =>
        userAgent.Contains("Windows", StringComparison.Ordinal) ? "Windows"
        : userAgent.Contains("Macintosh", StringComparison.Ordinal) ? "macOS"
        : userAgent.Contains("Linux", StringComparison.Ordinal) ? "Linux" : "Windows";

    private static string Text(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim() : "";

    private static string? DetectLocalVersion()
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright");
            var chrome = Directory.Exists(root)
                ? Directory.EnumerateDirectories(root, "chromium-*")
                    .Select(dir => Path.Combine(dir, "chrome-win64", "chrome.exe"))
                    .Concat(Directory.EnumerateDirectories(root, "chromium-*").Select(dir => Path.Combine(dir, "chrome-win", "chrome.exe")))
                    .Where(File.Exists)
                    .Select(path => FileVersionInfo.GetVersionInfo(path).ProductVersion)
                    .OrderByDescending(version => int.TryParse(version?.Split('.')[0], out var major) ? major : 0)
                    .FirstOrDefault()
                : null;
            return chrome;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal sealed class Handler(KuaishouBrowserIdentity identity, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            identity.Apply(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    [GeneratedRegex(@"Chrome/(\d{2,4})\.")]
    private static partial Regex ChromeVersion();

    [GeneratedRegex(@"Edg/(\d{2,4})\.")]
    private static partial Regex EdgeVersion();
}
