using System.Globalization;
using System.Net;
using System.Text.Json;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public static class KuaishouCookieImport
{
    private static readonly Uri Origin = new(KuaishouApiSession.Origin);
    private const string QualificationUrl = KuaishouApiSession.Origin + "/rest/lightks/ad/miniSeries/pc/creator/info";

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
        public PublishPlatform Platform { get; }
        public string Company { get; }

        public async Task SaveAsync(string path, DateTime expectedWriteTime, CancellationToken ct, PublishJob? job = null,
            string? originalUid = null, string? originalName = null, bool replace = false)
        {
            var state = JsonSerializer.Serialize(new
            {
                cookies = _cookies.GetCookies(Origin).Cast<Cookie>().Select(cookie => new
                {
                    name = cookie.Name, value = cookie.Value, domain = Origin.Host, path = "/",
                    expires = -1, httpOnly = true, secure = true, sameSite = "Lax",
                }),
                origins = Array.Empty<object>(),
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

    public static async Task<VerifiedAccount> VerifyAsync(string input, CancellationToken ct)
    {
        var cookies = Parse(input);
        using var handler = new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.Referrer = new Uri(KuaishouNativeDraftClient.EntryUrl);
        return await VerifyAsync(http, cookies, ct).ConfigureAwait(false);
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
        return new(number.ToString(CultureInfo.InvariantCulture), nickname, platform, company, cookies);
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
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equal = part.IndexOf('=');
            if (equal <= 0)
                throw new InvalidOperationException("Cookie 格式无效，请重新复制。");
            var name = part[..equal].Trim();
            if (!names.Add(name))
                continue;
            try
            {
                cookies.Add(Origin, new Cookie(name, part[(equal + 1)..].Trim(), "/") { HttpOnly = true, Secure = true });
            }
            catch (CookieException)
            {
                throw new InvalidOperationException("Cookie 格式无效，请重新复制。");
            }
        }
        if (cookies.Count == 0)
            throw new InvalidOperationException("请输入单行 Cookie。");
        return cookies;
    }
}
