using System.Net;
using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouBrowserIdentityTests
{
    private const string Chrome149 =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36";

    [Fact]
    public void UserAgentDerivesMatchingClientHints()
    {
        var chrome = KuaishouBrowserIdentity.FromUserAgent(" User-Agent: " + Chrome149)!;
        var edge = KuaishouBrowserIdentity.FromUserAgent(Chrome149 + " Edg/149.0.3000.1")!;

        Assert.Equal(Chrome149, chrome.UserAgent);
        Assert.Equal("\"Google Chrome\";v=\"149\", \"Chromium\";v=\"149\", \"Not:A-Brand\";v=\"99\"", chrome.Brands);
        Assert.Equal("Windows", chrome.Platform);
        Assert.Contains("\"Microsoft Edge\";v=\"149\"", edge.Brands);
    }

    [Theory]
    [InlineData("")]
    [InlineData("curl/8.0")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) HeadlessChrome/145.0.0.0 Chrome/145.0.0.0")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Firefox/130.0")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0)\nChrome/145.0.0.0")]
    public void UnusableUserAgentsAreRejected(string userAgent) =>
        Assert.Null(KuaishouBrowserIdentity.FromUserAgent(userAgent));

    [Fact]
    public void RecordedBrowserRoundTripsThroughTheStateFile()
    {
        var recorded = KuaishouBrowserIdentity.FromUserAgent(Chrome149)! with
        {
            Brands = "\"Google Chrome\";v=\"149\", \"Not.A/Brand\";v=\"8\", \"Chromium\";v=\"149\"",
        };
        var state = JsonSerializer.Serialize(new { cookies = Array.Empty<object>(), origins = new[] { recorded.ToOrigin() } });

        Assert.Equal(recorded, KuaishouBrowserIdentity.FromState(state));
        Assert.Null(KuaishouBrowserIdentity.FromState("""{"cookies":[],"origins":[]}"""));
        Assert.Null(KuaishouBrowserIdentity.FromState("not json"));
    }

    [Fact]
    public void FallbackFollowsTheLocalBrowserVersion()
    {
        var identity = KuaishouBrowserIdentity.FromVersion("145.0.7632.6");

        Assert.Contains("Chrome/145.0.0.0", identity.UserAgent);
        Assert.Equal("\"Chromium\";v=\"145\", \"Not:A-Brand\";v=\"99\"", identity.Brands);
    }

    [Fact]
    public async Task RequestsCarryTheBrowserHeadersOfTheKdjPage()
    {
        var transport = new Recorder();
        var browser = KuaishouBrowserIdentity.FromUserAgent(Chrome149)!;
        using var http = KuaishouApiSession.CreateClient(transport, null, browser);

        await http.GetAsync(KuaishouApiSession.OperatorIdentityUrl);
        await http.PostAsync(KuaishouApiSession.Origin + "/rest/x", new StringContent("{}"));
        await http.PostAsync("https://upload.kuaishouzt.com/api/upload", new StringContent("{}"));

        var get = transport.Requests[0];
        Assert.Equal(Chrome149, Header(get, "User-Agent"));
        Assert.Equal(browser.Brands, Header(get, "sec-ch-ua"));
        Assert.Equal("?0", Header(get, "sec-ch-ua-mobile"));
        Assert.Equal("\"Windows\"", Header(get, "sec-ch-ua-platform"));
        Assert.Equal("same-origin", Header(get, "sec-fetch-site"));
        Assert.Equal("cors", Header(get, "sec-fetch-mode"));
        Assert.Equal("empty", Header(get, "sec-fetch-dest"));
        Assert.Equal("application/json", Header(get, "Accept"));
        Assert.Equal("zh-CN,zh;q=0.9", Header(get, "Accept-Language"));
        Assert.False(get.Headers.Contains("Origin"));

        Assert.Equal(KuaishouApiSession.Origin, Header(transport.Requests[1], "Origin"));
        Assert.Equal("application/json, text/plain, */*", Header(transport.Requests[1], "Accept"));
        Assert.Equal("cross-site", Header(transport.Requests[2], "sec-fetch-site"));
        Assert.Equal(KuaishouApiSession.Origin, Header(transport.Requests[2], "Origin"));
    }

    private static string Header(HttpRequestMessage request, string name) =>
        request.Headers.NonValidated[name].ToString();

    private sealed class Recorder : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }
}
