using System.Globalization;
using System.Net;
using System.Text.Json;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public enum KuaishouCookieRenewal
{
    /// <summary>Cookie 不含 passToken。</summary>
    Missing,
    /// <summary>passToken 已实测续期成功。</summary>
    Renewed,
    /// <summary>passToken 已被快手拒绝。</summary>
    Rejected,
    /// <summary>网络原因暂时无法验证 passToken。</summary>
    Unverified,
}

public static class KuaishouCookieImport
{
    private static readonly Uri Origin = new(KuaishouApiSession.Origin);
    private const string QualificationUrl = KuaishouApiSession.Origin + "/rest/lightks/ad/miniSeries/pc/creator/info";
    private static readonly HashSet<string> DeviceCookies = new(StringComparer.Ordinal) { "did", "kwfv1", "weblogger_did" };

    public sealed class VerifiedAccount
    {
        private readonly CookieContainer _cookies;

        internal VerifiedAccount(string id, string nickname, PublishPlatform platform, string company, CookieContainer cookies)
        {
            UserId = id;
            Nickname = nickname;
            Platform = platform;
            Company = company;
            _cookies = cookies;
        }

        public string UserId { get; }
        public string Nickname { get; }
        internal string? HeadUrl { get; init; }
        public PublishPlatform Platform { get; }
        public string Company { get; }
        public KuaishouCookieRenewal Renewal { get; internal init; }
        /// <summary>复制 Cookie 的浏览器；之后的接口请求沿用它的请求头。</summary>
        public KuaishouBrowserIdentity? Browser { get; internal init; }

        internal VerifiedAccount WithRenewal(KuaishouCookieRenewal renewal) =>
            new(UserId, Nickname, Platform, Company, _cookies) { Renewal = renewal, HeadUrl = HeadUrl, Browser = Browser };

        internal VerifiedAccount WithBrowser(KuaishouBrowserIdentity? browser) =>
            new(UserId, Nickname, Platform, Company, _cookies) { Renewal = Renewal, HeadUrl = HeadUrl, Browser = browser };

        public async Task SaveAsync(string path, DateTime expectedWriteTime, CancellationToken ct, PublishJob? job = null,
            string? originalUid = null, string? originalName = null, bool replace = false)
        {
            var state = JsonSerializer.Serialize(new
            {
                cookies = _cookies.GetAllCookies().Where(cookie => !cookie.Expired).Select(cookie => new
                {
                    name = cookie.Name, value = cookie.Value, domain = cookie.Domain,
                    path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
                    expires = cookie.Expires == DateTime.MinValue
                        ? -1 : new DateTimeOffset(cookie.Expires.ToUniversalTime()).ToUnixTimeSeconds(),
                    httpOnly = cookie.HttpOnly, secure = cookie.Secure, sameSite = "Lax",
                }),
                origins = Browser is null ? Array.Empty<object>() : new[] { Browser.ToOrigin() },
            });
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            if (job is not null && job.Platform != Platform)
                throw new InvalidOperationException("快手分账类型与所选账号不符。");
            // A chosen profile accepts the cookie's identity; the UID observed at confirmation guards against concurrent edits.
            Func<CancellationToken, Task>? bind = job is null ? null : originalUid is null
                ? token => KuaishouPersonalConfig.BindIdentityAsync(job, new(UserId, Nickname), token, refreshNickname: true)
                : token => KuaishouPersonalConfig.BindIdentityAsync(job, new(UserId, Nickname), token, originalName,
                    Nickname, refreshNickname: true, replaceUid: replace ? originalUid : null, expectedUid: originalUid);
            if (await KuaishouApiSession.SaveBrowserStateAsync(path, state, expectedWriteTime, ct, bind,
                    protectPrevious: originalUid is not null) is null)
                throw new InvalidOperationException("登录态已被其他操作更新，请重新验证后再导入。");
        }
    }

    public static Task<VerifiedAccount> VerifyAsync(string input, CancellationToken ct) => VerifyAsync(input, null, ct);

    /// <param name="userAgent">复制 Cookie 的浏览器 User-Agent，留空时沿用本机浏览器版本。</param>
    public static async Task<VerifiedAccount> VerifyAsync(string input, string? userAgent, CancellationToken ct)
    {
        var cookies = Parse(input);
        var browser = string.IsNullOrWhiteSpace(userAgent)
            ? null
            : KuaishouBrowserIdentity.FromUserAgent(userAgent)
              ?? throw new InvalidOperationException("User-Agent 格式无效，请从浏览器开发者工具重新复制。");
        using var handler = new HttpClientHandler
        {
            CookieContainer = cookies, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All,
        };
        using var http = new HttpClient(new KuaishouBrowserIdentity.Handler(browser ?? KuaishouBrowserIdentity.Fallback, handler))
            { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.Referrer = new Uri(KuaishouNativeDraftClient.EntryUrl);
        var account = (await VerifyAsync(http, cookies, ct).ConfigureAwait(false)).WithBrowser(browser);
        if (!KuaishouApiSession.HasPassToken(cookies))
            return account;

        KuaishouDispatchLoginState renewed;
        try
        {
            renewed = await KuaishouApiSession.RenewAsync(cookies, null, ct, browser).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            renewed = KuaishouDispatchLoginState.Unknown;
        }
        if (renewed == KuaishouDispatchLoginState.Expired)
        {
            foreach (var cookie in cookies.GetCookies(KuaishouApiSession.PassportOrigin).Cast<Cookie>()
                         .Where(cookie => cookie.Domain.TrimStart('.') == KuaishouApiSession.PassportOrigin.Host))
                cookie.Expired = true;
            return account.WithRenewal(KuaishouCookieRenewal.Rejected);
        }
        if (renewed != KuaishouDispatchLoginState.Verified)
            return account.WithRenewal(KuaishouCookieRenewal.Unverified);

        var current = await VerifyAsync(http, cookies, ct).ConfigureAwait(false);
        if (current.UserId != account.UserId)
            throw new InvalidOperationException("passToken 与 Cookie 不属于同一个快手账号，请重新复制。");
        return current.WithBrowser(browser).WithRenewal(KuaishouCookieRenewal.Renewed);
    }

    internal static async Task<VerifiedAccount> VerifyAsync(HttpClient http, CookieContainer cookies, CancellationToken ct)
    {
        var profile = await ReadDataAsync(http, KuaishouApiSession.OperatorIdentityUrl, ct);
        var id = Text(profile, "userId");
        var nickname = Text(profile, "name");
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0 || nickname.Length == 0)
            throw new InvalidOperationException("快手未返回完整账号身份，请重新登录后重试。");

        var platform = await ReadEditionAsync(http, ct);
        var company = platform == PublishPlatform.KuaishouEnterpriseRevenue
            ? Text(await ReadDataAsync(http, QualificationUrl, ct), "organizationName") : "";
        return new(number.ToString(CultureInfo.InvariantCulture), nickname, platform, company, cookies)
            { HeadUrl = KuaishouOperatorIdentity.ReadHeadUrl(profile) };
    }

    internal static async Task<PublishPlatform> ReadEditionAsync(HttpClient http, CancellationToken ct)
    {
        var identity = await ReadDataAsync(http, KuaishouNativeDraftClient.ApiRoot + "/account/identity", ct);
        return ParseEdition(identity);
    }

    internal static PublishPlatform ParseEdition(JsonElement identity)
    {
        return Text(identity, "settleType") switch
        {
            "1" => PublishPlatform.KuaishouEnterpriseRevenue,
            "2" => PublishPlatform.KuaishouPersonalRevenue,
            _ => throw new InvalidOperationException("快手未返回可识别的分账账号类型。"),
        };
    }

    private static async Task<JsonElement> ReadDataAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            (int)response.StatusCode is >= 300 and < 400)
            throw new InvalidOperationException("Cookie 无效或快手拒绝访问，请重新登录后重试。");
        response.EnsureSuccessStatusCode();
        return ParseData(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    internal static JsonElement ParseData(string json)
    {
        using var body = JsonDocument.Parse(json);
        if (Text(body.RootElement, "result") != "1" ||
            !body.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("快手未确认登录状态，请重新登录后重试。");
        return data.Clone();
    }

    private static string Text(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var item) ? item.ToString().Trim() : "";

    internal static CookieContainer Parse(string input)
    {
        var text = input.Trim();
        if (text.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            text = text["Cookie:".Length..].Trim();
        if (text.Length == 0 || text.Any(char.IsControl))
            throw new InvalidOperationException("请输入单行 Cookie。");

        var cookies = new CookieContainer();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equal = part.IndexOf('=');
            if (equal <= 0)
                throw new InvalidOperationException("Cookie 格式无效，请重新复制。");
            values.TryAdd(part[..equal].Trim(), part[(equal + 1)..].Trim());
        }
        var passport = KuaishouApiSession.PassportOrigin.Host;
        try
        {
            foreach (var (name, value) in values)
            {
                // passToken renews the session from id.kuaishou.com; device ids are shared across Kuaishou hosts.
                if (name == "passToken")
                    cookies.Add(new Cookie(name, value, "/", passport) { HttpOnly = true, Secure = true });
                else if (DeviceCookies.Contains(name))
                    cookies.Add(new Cookie(name, value, "/", ".kuaishou.com") { Expires = DateTime.UtcNow.AddYears(1) });
                else
                    cookies.Add(Origin, new Cookie(name, value, "/") { HttpOnly = true, Secure = true });
            }
            if (values.ContainsKey("passToken") && values.TryGetValue("userId", out var userId))
                cookies.Add(new Cookie("userId", userId, "/", passport) { Secure = true });
        }
        catch (CookieException)
        {
            throw new InvalidOperationException("Cookie 格式无效，请重新复制。");
        }
        if (cookies.Count == 0)
            throw new InvalidOperationException("请输入单行 Cookie。");
        return cookies;
    }
}
