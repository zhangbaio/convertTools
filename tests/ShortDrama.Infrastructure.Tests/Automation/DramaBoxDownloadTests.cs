using System.Net;
using System.Text.Json;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure.Automation;
using Xunit;

namespace ShortDrama.Infrastructure.Tests.Automation;

public class DramaBoxDownloadTests
{
    [Fact]
    public async Task Multiple_episodes_share_one_chapter_list_and_one_refresh()
    {
        using var handler = new ChapterHandler();
        using var client = new HttpClient(handler);
        var api = new DramaBoxApiService(client);
        using var chapters = api.OpenDownloadChapterList(
            new DramaSourceSettings { DramaBoxDeviceId = Guid.NewGuid().ToString("N") }, "dramabox:book");

        var all = await chapters.GetEpisodesAsync(CancellationToken.None);
        var addresses = await Task.WhenAll(all.Select(episode =>
            chapters.GetPlaybackAsync(episode.VideoId, "1080P", CancellationToken.None)));

        Assert.Equal(2, addresses.Length);
        Assert.Equal(1, handler.Signatures);
        Assert.Equal("https://video.example/first.mp4", addresses[0].Url);
        Assert.Equal("https://video.example/second.mp4", addresses[1].Url);

        foreach (var address in addresses)
            address.Invalidate();
        await Task.WhenAll(all.Select(episode =>
            chapters.GetPlaybackAsync(episode.VideoId, "1080P", CancellationToken.None)));
        Assert.Equal(2, handler.Signatures);
    }

    [Fact]
    public async Task Shared_cooldown_obeys_retry_after_and_starts_one_probe()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var gate = new DramaBoxSigningCooldown(clock);
        var until = clock.GetUtcNow().AddSeconds(40);
        var sent = 0;
        var limited = new DramaDownloadRateLimit(until, "请求过于频繁", 429);
        var first = await Assert.ThrowsAsync<DramaDownloadRateLimitException>(() => gate.SendAsync<int>(() =>
        {
            sent++;
            throw new DramaDownloadRateLimitException(limited);
        }, CancellationToken.None));
        Assert.Equal(until, first.Limit.RetryAt);
        var otherAccount = await Assert.ThrowsAsync<DramaDownloadRateLimitException>(() => gate.SendAsync(() =>
        {
            sent++;
            return Task.FromResult(1);
        }, CancellationToken.None));
        Assert.Equal(first.Limit, otherAccount.Limit);
        Assert.Equal(1, sent);

        clock.Advance(TimeSpan.FromSeconds(40));
        var probeInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = gate.SendAsync<int>(async () =>
        {
            probeInFlight.SetResult();
            await finishProbe.Task;
            throw new DramaDownloadRateLimitException(limited);
        }, CancellationToken.None);
        await probeInFlight.Task;
        var waiting = gate.SendAsync(() =>
        {
            sent++;
            return Task.FromResult(1);
        }, CancellationToken.None);
        finishProbe.SetResult();
        var second = await Assert.ThrowsAsync<DramaDownloadRateLimitException>(() => probe);
        await Assert.ThrowsAsync<DramaDownloadRateLimitException>(() => waiting);
        Assert.Equal(clock.GetUtcNow().AddSeconds(30), second.Limit.RetryAt);
        Assert.Equal(1, sent);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.SendAsync(() => Task.FromResult(1), canceled.Token));

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await gate.SendAsync(() => Task.FromResult(1), CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"success":false,"message":"请求过于频繁，请稍后再试"}""", true)]
    [InlineData("""{"success":false,"code":429}""", true)]
    [InlineData("""{"success":false,"message":"设备未授权"}""", false)]
    public void Recognizes_business_rate_limit_responses(string body, bool limited)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Equal(limited, DramaBoxApiService.IsSigningRateLimited(json.RootElement));
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class ChapterHandler : HttpMessageHandler
    {
        private int _signatures;
        public int Signatures => Volatile.Read(ref _signatures);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path switch
            {
                "/api/dr/license_verify.php" => """{"success":true,"data":{"access_token":"test"}}""",
                "/api/dr/sign" => Sign(),
                "/chapters" => """
                    {"data":{"chapterCount":2,"chapterList":[
                      {"chapterId":"1","chapterIndex":1,"cdnList":[{"videoPathList":[{"quality":1080,"videoPath":"https://video.example/first.mp4"}]}]},
                      {"chapterId":"2","chapterIndex":2,"cdnList":[{"videoPathList":[{"quality":1080,"videoPath":"https://video.example/second.mp4"}]}]}
                    ]}}
                    """,
                _ => throw new InvalidOperationException($"Unexpected test URL {path}"),
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }

        private string Sign()
        {
            Interlocked.Increment(ref _signatures);
            return """{"success":true,"data":{"url":"https://test.example/chapters"}}""";
        }
    }
}
