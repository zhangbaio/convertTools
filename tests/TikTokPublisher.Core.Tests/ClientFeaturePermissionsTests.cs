using System.Net;
using System.Text;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

[CollectionDefinition("Client feature permissions", DisableParallelization = true)]
public sealed class ClientFeaturePermissionsCollection { }

[Collection("Client feature permissions")]
public sealed class ClientFeaturePermissionsTests
{
    [Fact]
    public async Task Analytics_requires_a_management_grant_and_loses_access_when_revoked()
    {
        var root = Directory.CreateTempSubdirectory("managed-analytics-");
        var session = new XingeSoftwareSession("https://management.example", "operator", "machine", "token");
        var handler = new FeatureHandler();
        using var http = new HttpClient(handler);
        try
        {
            await RefreshAsync(() => null);
            Assert.False(Allows(session));

            await RefreshAsync(() => session);
            Assert.False(Allows(session));

            handler.Response = "{}";
            await RefreshAsync(() => session);
            Assert.False(Allows(session));

            handler.Response = """{"disabled_modules":[]}""";
            await RefreshAsync(() => session);
            Assert.True(Allows(session));
            Assert.False(Allows(new XingeSoftwareSession(session.BaseUrl, "other", session.MachineId, session.Token)));
            Assert.False(Allows(null));

            handler.Response = """{"disabled_modules":["analytics"]}""";
            await RefreshAsync(() => session);
            Assert.False(Allows(session));
        }
        finally
        {
            await RefreshAsync(() => null);
            root.Delete(recursive: true);
        }

        Task RefreshAsync(Func<XingeSoftwareSession?> readSession) =>
            ClientFeaturePermissions.RefreshAsync(readSession, http, root.FullName, CancellationToken.None);
    }

    [Fact]
    public async Task Analytics_reuses_the_current_accounts_cache_during_an_outage()
    {
        var root = Directory.CreateTempSubdirectory("managed-analytics-cache-");
        var session = new XingeSoftwareSession("https://management.example", "operator", "machine", "token");
        var handler = new FeatureHandler { Response = """{"disabled_modules":[]}""" };
        using var http = new HttpClient(handler);
        try
        {
            await RefreshAsync(() => null);
            await RefreshAsync(() => session);
            Assert.True(Allows(session));

            await RefreshAsync(() => null);
            handler.Response = null;
            await RefreshAsync(() => session);
            Assert.True(Allows(session));

            handler.Response = "";
            handler.StatusCode = HttpStatusCode.Forbidden;
            await RefreshAsync(() => session);
            Assert.True(Allows(session));

            await RefreshAsync(() => null);
            Assert.False(Allows(null));
            handler.Response = null;
            await RefreshAsync(() => session);
            Assert.True(Allows(session));
        }
        finally
        {
            await RefreshAsync(() => null);
            root.Delete(recursive: true);
        }

        Task RefreshAsync(Func<XingeSoftwareSession?> readSession) =>
            ClientFeaturePermissions.RefreshAsync(readSession, http, root.FullName, CancellationToken.None);
    }

    [Fact]
    public async Task Unauthorized_refresh_keeps_the_grant_and_retries_with_the_verified_token()
    {
        var root = Directory.CreateTempSubdirectory("managed-analytics-refresh-");
        XingeSoftwareSession? session = new("https://management.example", "operator", "machine", "old");
        var handler = new FeatureHandler { Response = """{"disabled_modules":[]}""" };
        using var http = new HttpClient(handler);
        var verifications = 0;
        try
        {
            await RefreshAsync();
            handler.StatusCode = HttpStatusCode.Unauthorized;
            await RefreshAsync(_ =>
            {
                Assert.True(Allows(session));
                verifications++;
                session = new("https://management.example", "operator", "machine", "new");
                handler.StatusCode = HttpStatusCode.OK;
                handler.Response = """{"disabled_modules":["analytics"]}""";
                return Task.CompletedTask;
            });
            Assert.Equal(1, verifications);
            Assert.Equal("new", handler.LastToken);
            Assert.False(Allows(session));
        }
        finally
        {
            session = null;
            await RefreshAsync();
            root.Delete(recursive: true);
        }

        Task RefreshAsync(Func<CancellationToken, Task>? verify = null) =>
            ClientFeaturePermissions.RefreshAsync(() => session, http, root.FullName, CancellationToken.None, verify);
    }

    private static bool Allows(XingeSoftwareSession? session) =>
        ClientFeaturePermissions.AllowsFromManagement("analytics", () => session);

    private sealed class FeatureHandler : HttpMessageHandler
    {
        public string? Response { get; set; }
        public string? LastToken { get; private set; }
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/client-api/account/features", request.RequestUri!.AbsolutePath);
            LastToken = request.Headers.Authorization?.Parameter;
            if (Response is null)
                throw new HttpRequestException("模拟管理系统暂时不可用");

            return Task.FromResult(new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(Response, Encoding.UTF8, "application/json"),
            });
        }
    }
}
