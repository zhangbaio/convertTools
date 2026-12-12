using System.Net;
using System.Text;
using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouPasswordLoginTests : IDisposable
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _folders = [];

    public KuaishouPasswordLoginTests() => Gate.Wait();

    public void Dispose()
    {
        KuaishouPasswordLogin.Transport = null;
        KuaishouPasswordLogin.SessionTransport = null;
        foreach (var item in _disposables)
            item.Dispose();
        foreach (var folder in _folders)
        {
            try { Directory.Delete(folder, true); }
            catch (IOException) { }
        }
        Gate.Release();
    }

    [Fact]
    public async Task Missing_credentials_leave_the_existing_login_flow_alone()
    {
        var login = new RecordingHandler();
        _disposables.Add(login);
        KuaishouPasswordLogin.Transport = () => login;
        var folder = TempFolder();
        var config = Config(folder, "", "");

        await KuaishouPasswordLogin.EnsureAsync(config, null, CancellationToken.None);

        Assert.Empty(login.Urls);
        Assert.False(File.Exists(config.SessionAuthStatePath));
    }

    [Fact]
    public async Task A_valid_session_is_not_replaced()
    {
        var login = new RecordingHandler();
        var calls = 0;
        _disposables.Add(login);
        KuaishouPasswordLogin.Transport = () => login;
        KuaishouPasswordLogin.SessionTransport = _ =>
        {
            Interlocked.Increment(ref calls);
            return new SessionHandler(HttpStatusCode.OK, """{"result":1}""");
        };
        var folder = TempFolder();
        var config = Config(folder, "13200000000", "plain-secret");
        File.WriteAllText(config.SessionAuthStatePath, SampleState("userId", "1"));

        await KuaishouPasswordLogin.EnsureAsync(config, null, CancellationToken.None);

        Assert.Empty(login.Urls);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task An_expired_session_logs_in_and_stores_operator_cookies()
    {
        var login = new RecordingHandler();
        var calls = 0;
        _disposables.Add(login);
        KuaishouPasswordLogin.Transport = () => login;
        KuaishouPasswordLogin.SessionTransport = _ =>
        {
            var call = Interlocked.Increment(ref calls);
            return new SessionHandler(
                call == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK,
                call == 1 ? "" : """{"result":1}""");
        };
        var folder = TempFolder();
        var config = Config(folder, "13200000000", "plain-secret");
        File.WriteAllText(config.SessionAuthStatePath, SampleState("userId", "1"));
        var messages = new List<string>();

        await KuaishouPasswordLogin.EnsureAsync(config, new Progress<string>(messages.Add), CancellationToken.None);

        Assert.Equal(2, login.Urls.Count);
        Assert.Contains("/pass/kuaishou/login/phone/v2", login.Urls[0]);
        Assert.Contains("/rest/infra/sts", login.Urls[1]);
        Assert.Contains("authToken=auth-token", login.Urls[1]);
        Assert.Contains("sid=kuaishou.cebp.skit", login.Bodies[0]);
        Assert.Contains("channelType=PC_PAGE", login.Bodies[0]);
        Assert.Contains("countryCode=%2B86", login.Bodies[0]);
        Assert.DoesNotContain("plain-secret", login.Bodies[0]);
        Assert.Equal("version0", login.Header(0, "yzzh-vs"));
        Assert.Equal(10, login.Header(0, "yzzh-nc").Length);
        Assert.Matches("(^|&)phone=[0-9a-f]{512}(&|$)", login.Bodies[0]);
        Assert.Matches("(^|&)password=[0-9a-f]{512}(&|$)", login.Bodies[0]);
        var state = File.ReadAllText(config.SessionAuthStatePath);
        Assert.Contains("passToken", state);
        Assert.Contains("kuaishou.cebp.skit_st", state);
        Assert.DoesNotContain("plain-secret", state);
        Assert.Contains("账号密码登录成功。", messages);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Captcha_is_reported_without_writing_a_session()
    {
        var login = new RecordingHandler { Result = 100110013 };
        _disposables.Add(login);
        KuaishouPasswordLogin.Transport = () => login;
        var folder = TempFolder();
        var config = Config(folder, "13200000000", "plain-secret");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouPasswordLogin.EnsureAsync(config, null, CancellationToken.None));

        Assert.Contains("验证码", error.Message);
        Assert.False(File.Exists(config.SessionAuthStatePath));
        Assert.DoesNotContain("plain-secret", error.Message);
    }

    [Fact]
    public void Old_credential_blobs_still_load_without_a_login_password()
    {
        var stored = """{"AppSecret":"a","AuthCode":"b","AccessToken":"c","RefreshToken":"d"}""";
        var credentials = JsonSerializer.Deserialize<KuaishouCredentials>(stored);
        Assert.NotNull(credentials);
        Assert.Equal("a", credentials.AppSecret);
        Assert.Equal("", credentials.LoginPhone);
        Assert.Equal("", credentials.LoginPassword);

        var saved = JsonSerializer.Serialize(credentials with { LoginPhone = "13200000000", LoginPassword = "kept" });
        Assert.Contains("kept", saved);
        Assert.Contains("13200000000", saved);
    }

    [Fact]
    public async Task Live_password_login_can_query_the_operator_list()
    {
        var phone = Environment.GetEnvironmentVariable("KUAISHOU_LOGIN_PHONE");
        var password = Environment.GetEnvironmentVariable("KUAISHOU_LOGIN_PASSWORD");
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(password))
            return;

        var folder = TempFolder();
        var config = Config(folder, phone, password);
        await KuaishouPasswordLogin.EnsureAsync(config, null, CancellationToken.None);
        var state = File.ReadAllText(config.SessionAuthStatePath);
        Assert.Contains("kuaishou.cebp.skit_st", state);
        Assert.DoesNotContain(password, state);
    }

    private string TempFolder()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        _folders.Add(folder);
        return folder;
    }

    private static KuaishouPersonalConfig Config(string folder, string phone, string password) => new()
    {
        AuthStatePath = Path.Combine(folder, "kuaishou_enterprise_kdj_auth_state.json"),
        LoginPhone = phone,
        LoginPassword = password,
        UploadPortal = KuaishouOperatorPortal.Native,
    };

    private static string SampleState(string name, string value) =>
        $$"""{"cookies":[{"name":"{{name}}","value":"{{value}}","domain":".kuaishou.com","path":"/","expires":-1,"httpOnly":true,"secure":true,"sameSite":"Lax"}],"origins":[]}""";

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public List<string> Bodies { get; } = [];
        public List<Dictionary<string, string>> Headers { get; } = [];
        public int Result { get; init; } = 1;

        public string Header(int index, string name) => Headers[index][name];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            Headers.Add(request.Headers.ToDictionary(item => item.Key, item => string.Join(",", item.Value), StringComparer.OrdinalIgnoreCase));
            if (request.RequestUri.AbsolutePath.Contains("phone/v2", StringComparison.Ordinal))
            {
                var body = Result == 1
                    ? """{"result":1,"sid":"kuaishou.cebp.skit","stsUrl":"https://kdj.kuaishou.com/rest/infra/sts","kuaishou.cebp.skit.at":"auth-token"}"""
                    : $$"""{"result":{{Result}},"error_msg":"需要验证码"}""";
                return Json(HttpStatusCode.OK, body, "passToken=saved-token; Domain=.kuaishou.com; Path=/; HttpOnly; Secure");
            }

            return Json(HttpStatusCode.OK, "{}", "kuaishou.cebp.skit_st=saved-st; Domain=.kuaishou.com; Path=/; HttpOnly; Secure");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body, string setCookie)
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            response.Headers.TryAddWithoutValidation("Set-Cookie", setCookie);
            return response;
        }
    }

    private sealed class SessionHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public int Calls { get; private set; }

        public SessionHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var status = Calls == 1 ? _status : HttpStatusCode.OK;
            var body = Calls == 1 ? _body : """{"result":1}""";
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
