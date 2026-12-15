using System.Net;
using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouCookieImportTests
{
    [Theory]
    [InlineData(1, PublishPlatform.KuaishouEnterpriseRevenue, "测试公司")]
    [InlineData(2, PublishPlatform.KuaishouPersonalRevenue, "")]
    public async Task Verification_reads_profile_and_only_reads_company_for_enterprise(int settleType, PublishPlatform platform, string company)
    {
        var handler = new TestHandler(settleType);
        using var http = new HttpClient(handler);
        var account = await KuaishouCookieImport.VerifyAsync(http, KuaishouCookieImport.Parse("Cookie: session=example=="), CancellationToken.None);
        Assert.Equal("42", account.UserId);
        Assert.Equal("测试昵称", account.Nickname);
        Assert.Equal(platform, account.Platform);
        Assert.Equal(company, account.Company);
        Assert.Equal(settleType == 1 ? 3 : 2, handler.Calls);
    }

    [Fact]
    public async Task Invalid_session_cannot_return_a_verified_account()
    {
        using var http = new HttpClient(new TestHandler(2, Expired: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouCookieImport.VerifyAsync(http, KuaishouCookieImport.Parse("session=expired"), CancellationToken.None));
    }

    [Fact]
    public async Task Confirmed_save_writes_scoped_session_and_refuses_to_overwrite_newer_state()
    {
        using var http = new HttpClient(new TestHandler(2));
        var account = await KuaishouCookieImport.VerifyAsync(http, KuaishouCookieImport.Parse("session=example=="), CancellationToken.None);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "state.json");
            await File.WriteAllTextAsync(path, """
                {"cookies":[{"name":"session","value":"old","domain":"kdj.kuaishou.com","path":"/"},
                {"name":"oldOnly","value":"old","domain":"kdj.kuaishou.com","path":"/"}],"origins":[]}
                """);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-2));
            var before = File.GetLastWriteTimeUtc(path);
            using var existing = KuaishouApiSession.Open(path, new TestHandler(2));
            await account.SaveAsync(path, before, CancellationToken.None);
            using var state = JsonDocument.Parse(File.ReadAllText(path));
            var cookie = state.RootElement.GetProperty("cookies")[0];
            Assert.Equal("kdj.kuaishou.com", cookie.GetProperty("domain").GetString());
            Assert.Equal("example==", cookie.GetProperty("value").GetString());
            using var reopened = KuaishouApiSession.Open(path, new TestHandler(2));
            Assert.Equal("session=example==", reopened.GetOperatorCookieHeader(KuaishouOperatorPortal.Native));
            Assert.Equal("session=example==", reopened.GetOperatorCookieHeader(KuaishouOperatorPortal.Legacy));
            await existing.GetAsync(KuaishouApiSession.OperatorIdentityUrl, CancellationToken.None);
            Assert.Equal("session=example==", existing.GetOperatorCookieHeader(KuaishouOperatorPortal.Native));
            await Assert.ThrowsAsync<InvalidOperationException>(() => account.SaveAsync(path, before, CancellationToken.None));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(1, PublishPlatform.KuaishouEnterpriseRevenue)]
    [InlineData(2, PublishPlatform.KuaishouPersonalRevenue)]
    public async Task ConfirmedImportBindsIdAndSurvivesSavingAnOlderForm(int type, PublishPlatform platform)
    {
        using var http = new HttpClient(new TestHandler(type));
        var verified = await KuaishouCookieImport.VerifyAsync(http, KuaishouCookieImport.Parse("session=test"), default);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            var state = Path.Combine(folder.FullName, "state.json");
            var job = new PublishJob { AccountId = folder.Name, Platform = platform, ConfigPath = path };
            var form = new KuaishouPersonalConfig { KuaishouNickname = "测试昵称", AdvertiserId = "700" };
            await form.SaveAsync(path);
            await verified.SaveAsync(state, File.GetLastWriteTimeUtc(state), default, job);
            Assert.Equal("42", KuaishouPersonalConfig.ReadPortableConfigSource(job).KuaishouId);
            form.KuaishouNickname = "新昵称";
            await form.SaveAsync(path);
            var saved = KuaishouPersonalConfig.ReadPortableConfigSource(job);
            Assert.Equal("42", saved.KuaishouId);
            Assert.Equal("700", saved.AdvertiserId);
            Assert.Equal("新昵称", saved.KuaishouNickname);
            await verified.SaveAsync(state, File.GetLastWriteTimeUtc(state), default, job);
            var refreshed = KuaishouPersonalConfig.ReadPortableConfigSource(job);
            Assert.Equal("测试昵称", refreshed.KuaishouNickname);
            Assert.Equal("700", refreshed.AdvertiserId);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                KuaishouPersonalConfig.BindIdentityAsync(job, new("43", "新昵称"), default));
            Assert.Equal("42", KuaishouPersonalConfig.ReadPortableConfigSource(job).KuaishouId);
        }
        finally { folder.Delete(true); }
    }

    private sealed class TestHandler(int settleType, bool Expired = false) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var path = request.RequestUri!.AbsolutePath;
            var json = Expired ? """{"result":109}""" :
                path.EndsWith("/teacher/info", StringComparison.Ordinal) ? """{"result":1,"data":{"userId":42,"name":"测试昵称"}}""" :
                path.EndsWith("/account/identity", StringComparison.Ordinal) ? JsonSerializer.Serialize(new { result = 1, data = new { settleType } }) :
                """{"result":1,"data":{"organizationName":"测试公司"}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
