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
            var before = File.GetLastWriteTimeUtc(path);
            await account.SaveAsync(path, before, CancellationToken.None);
            using var state = JsonDocument.Parse(File.ReadAllText(path));
            var cookie = state.RootElement.GetProperty("cookies")[0];
            Assert.Equal("kdj.kuaishou.com", cookie.GetProperty("domain").GetString());
            Assert.Equal("example==", cookie.GetProperty("value").GetString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => account.SaveAsync(path, before, CancellationToken.None));
        }
        finally { folder.Delete(recursive: true); }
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
