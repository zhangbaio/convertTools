using System.Net;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using SkiaSharp;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouAvatarTests
{
    private const string Url = "https://p1.yximgs.com/avatar.png";

    [Fact]
    public void IdentityParsesOptionalAvatarWithoutRequiringItForLogin()
    {
        var profile = KuaishouOperatorIdentity.Parse("""{"result":1,"data":{"userId":42,"name":"星燃","headUrl":"https://p1.yximgs.com/avatar.png"}}""");
        Assert.Equal(Url, profile?.HeadUrl);
        Assert.True(profile!.Matches(new("42", "旧昵称")));
        var missing = KuaishouOperatorIdentity.Parse("""{"result":1,"data":{"userId":42,"headUrl":null}}""");
        Assert.NotNull(missing);
        Assert.Null(missing.HeadUrl);
    }

    [Theory]
    [InlineData("http://p1.yximgs.com/p.png")]
    [InlineData("https://p1.yximgs.com.example.org/p.png")]
    [InlineData("https://127.0.0.1/p.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://foo@p1.yximgs.com/image")]
    public void RejectsUnexpectedAvatarOrigin(string url) =>
        Assert.False(KuaishouAvatarCache.IsAvatarUri(new Uri(url)));

    [Fact]
    public async Task CacheIsIsolatedAndKeepsLastImageWhenRefreshFails()
    {
        var folder = Directory.CreateTempSubdirectory("ks-avatar-");
        try
        {
            var handler = new ImageHandler();
            using var http = new HttpClient(handler);
            var one = new KuaishouAvatarCache(folder.FullName, http);
            var two = new KuaishouAvatarCache(Path.Combine(folder.FullName, "other"), http);
            Assert.Null(await one.RefreshAsync("../42", Url, default));
            var requests = await Task.WhenAll(one.RefreshAsync("42", Url, default), one.RefreshAsync("42", Url, default));
            var png = Assert.Single(requests.Where(x => x != null));
            Assert.Equal(1, handler.Count);
            using var image = SKBitmap.Decode(png!);
            Assert.Equal(96, image.Width);
            Assert.Equal(96, image.Height);
            Assert.Null(await two.ReadAsync("42", default));
            Assert.Null(await one.ReadAsync("43", default));
            var reopened = new KuaishouAvatarCache(folder.FullName, http);
            Assert.Null(await reopened.RefreshAsync("42", Url, default));
            Assert.Equal(1, handler.Count);
            Assert.Null(await reopened.RefreshAsync("42", Url + "?broken", default));
            Assert.Equal(png, await reopened.ReadAsync("42", default));
            Assert.NotNull(await reopened.RefreshAsync("42", Url + "?changed", default));
            Assert.Equal(3, handler.Count);
        }
        finally { folder.Delete(true); }
    }

    private sealed class ImageHandler : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            using var bitmap = new SKBitmap(160, 120);
            bitmap.Erase(SKColors.Blue);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.RequestUri!.Query == "?broken" ? [0, 1, 2] : data.ToArray())
            });
        }
    }
}
