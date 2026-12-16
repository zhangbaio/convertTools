using System.Net;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouCookieExportTests
{
    [Theory]
    [InlineData(KuaishouOperatorPortal.Legacy, "legacy")]
    [InlineData(KuaishouOperatorPortal.Native, "native")]
    public void CopiesOnlyCookiesThatApplyToTheSelectedOperatorEndpoint(KuaishouOperatorPortal portal, string expected)
    {
        var cookies = new CookieContainer();
        cookies.Add(new Cookie("portal", "legacy", "/rest/ad/miniSeries", "kdj.kuaishou.com"));
        cookies.Add(new Cookie("portal", "native", "/rest/ad/native", "kdj.kuaishou.com"));
        cookies.Add(new Cookie("test_session", "example==", "/", ".kuaishou.com") { HttpOnly = true, Secure = true });
        cookies.Add(new Cookie("unrelated", "example", "/", "id.kuaishou.com"));
        cookies.Add(new Cookie("expired", "example", "/", "kdj.kuaishou.com") { Expires = DateTime.UtcNow.AddDays(-1) });

        var text = KuaishouCookieExport.GetHeader(cookies, portal);

        Assert.Equal($"portal={expected}; test_session=example==", text);
    }

    [Fact]
    public void PassTokenIsAppendedOnlyWhenRequestedAndPresent()
    {
        Assert.Equal(new("a=1; passToken=pt", true), KuaishouCookieExport.Compose("a=1", "pt", true));
        Assert.Equal(new("a=1", true), KuaishouCookieExport.Compose("a=1", "pt", false));
        Assert.Equal(new("a=1", false), KuaishouCookieExport.Compose("a=1", null, true));
        Assert.Equal(new("a=1", false), KuaishouCookieExport.Compose("a=1", "p;t", true));
    }

    [Fact]
    public void EmptyOperatorSessionIsRejected()
    {
        var cookies = new CookieContainer();
        cookies.Add(new Cookie("unrelated", "example", "/", "id.kuaishou.com"));
        Assert.Throws<InvalidOperationException>(() => KuaishouCookieExport.GetHeader(cookies, KuaishouOperatorPortal.Native));
    }

    [Theory]
    [InlineData(KuaishouOperatorPortal.Legacy)]
    [InlineData(KuaishouOperatorPortal.Native)]
    public async Task WrongAccountFailsVerificationBeforeAnotherRequest(KuaishouOperatorPortal portal)
    {
        var gateway = new IdentityGateway();
        var config = new KuaishouPersonalConfig { KuaishouId = "43" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouCookieExport.VerifyAsync(gateway, config, PublishPlatform.KuaishouPersonalRevenue, portal, CancellationToken.None));
        Assert.Equal(1, gateway.RequestCount);
    }

    private sealed class IdentityGateway : IKuaishouKdjGateway
    {
        public int RequestCount { get; private set; }

        public Task<string> GetAsync(string url, CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal(KuaishouApiSession.OperatorIdentityUrl, url);
            return Task.FromResult("""{"result":1,"data":{"userId":42,"name":"测试"}}""");
        }

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
