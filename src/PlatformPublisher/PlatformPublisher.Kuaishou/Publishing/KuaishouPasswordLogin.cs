using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PlatformPublisher.Kuaishou.Publishing;

internal static class KuaishouPasswordLogin
{
    internal const string Sid = "kuaishou.cebp.skit";
    private const string LoginUrl = "https://id.kuaishou.com/pass/kuaishou/login/phone/v2";
    private const string PublicKey =
        "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAjWfCb9IR5pMheXLUHCQko8VddGGDZ2jN0Edj/yQoXl91plE6r/muh1oKeuWtSpDwqDDAO5s3lHYfPFb45eWTky0a4ijOBlGbls5WJBQqoqD3gYTPcZyc1KFmn9wRTbNLMFhWN2kCHzo6YOO9kRcCQdAuXaj2sxFrirdglL8v7I0gp0n2ME+3V4Jwiv86cL24t6DfzxHqW/CO7Q/7P6bE5xVZHkuup7J1vXrjewN0r9nXovmahYlLIop4QuWC6zDVHDSTk/SXifHJBidOgEWHKgQSC5FS3xism5bth8XKWu4WX/z2pND4vA4STNE9LwULQPX2MJFjqUdYG7fBePZnIwIDAQAB";
    private const string NonceAlphabet = "ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    internal static Func<HttpMessageHandler>? Transport { get; set; }
    internal static Func<string, HttpMessageHandler>? SessionTransport { get; set; }

    public static async Task EnsureAsync(KuaishouPersonalConfig config, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var phone = NormalizePhone(config.LoginPhone);
        var password = config.LoginPassword ?? "";
        if (phone.Length == 0 && password.Length == 0)
            return;
        if (phone.Length == 0 || password.Length == 0)
            throw new InvalidOperationException("自动登录需要同时填写登录账号和登录密码。");
        if (await SessionWorksAsync(config, cancellationToken).ConfigureAwait(false))
            return;

        progress?.Report("登录态已失效，正在用账号密码登录。");
        await LoginAsync(config, phone, password, cancellationToken).ConfigureAwait(false);
        if (!await SessionWorksAsync(config, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("账号密码登录后仍无法访问经营者平台。");
        progress?.Report("账号密码登录成功。");
    }

    private static async Task<bool> SessionWorksAsync(KuaishouPersonalConfig config, CancellationToken cancellationToken)
    {
        var path = config.SessionAuthStatePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;
        try
        {
            using var session = SessionTransport is null
                ? KuaishouApiSession.Open(path)
                : KuaishouApiSession.Open(path, SessionTransport(path));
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

    private static async Task LoginAsync(KuaishouPersonalConfig config, string phone, string password, CancellationToken cancellationToken)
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

        using var http = new HttpClient(handler, disposeHandler: Transport is null) { Timeout = TimeSpan.FromSeconds(30) };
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
        login.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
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
        stsRequest.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var stsResponse = await http.SendAsync(stsRequest, cancellationToken).ConfigureAwait(false);
        CaptureCookies(cookies, sts, stsResponse);
        if (!stsResponse.IsSuccessStatusCode)
            throw new InvalidOperationException("账号密码登录后换取经营者平台登录态失败。");
        if (!HasOperatorCookies(cookies))
            throw new InvalidOperationException("账号密码登录后没有写入经营者平台登录态。");
        KuaishouAuthCookies.Store(path, cookies);
    }

    private static void EnsureLoginAccepted(JsonElement root)
    {
        var result = root.TryGetProperty("result", out var value) && value.TryGetInt32(out var code) ? code : 0;
        if (result is 100110013 or 101100128)
            throw new InvalidOperationException("账号密码登录需要验证码，请先在窗口内扫码登录。");
        if (result is >= 400001 and <= 410999)
            throw new InvalidOperationException("账号密码登录需要身份验证，请先在窗口内扫码登录。");
        if (result == 1)
            return;
        var message = ReadString(root, "error_msg");
        if (message.Length == 0)
            message = ReadString(root, "errorMsg");
        throw new InvalidOperationException(message.Length == 0 ? "账号密码登录失败。" : $"账号密码登录失败：{message}");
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

    private static string NormalizePhone(string? phone)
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
