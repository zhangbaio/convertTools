using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouQueueSessionTests
{
    private static InvalidOperationException Expired() => new(KuaishouPassTokenLogin.Message);

    [Fact]
    public async Task Scan_timeout_is_distinct_from_stopping_the_queue()
    {
        static async Task<bool> Scan(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return true;
        }
        var error = await Assert.ThrowsAsync<KuaishouQueueLoginException>(() =>
            KuaishouQueueLogin.WaitForScanAsync(Scan, TimeSpan.FromMilliseconds(50), default).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("扫码登录超时", error.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KuaishouQueueLogin.WaitForScanAsync(Scan, TimeSpan.FromSeconds(5), new CancellationToken(true)));
        Assert.True(await KuaishouQueueLogin.WaitForScanAsync(_ => Task.FromResult(true), TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task QueueVerifiesOnceIncludingAppendsAndSharesOneRecoveryAcrossConcurrentFailures()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var logins = 0;
        var queue = new KuaishouQueueSessionManager(_ =>
        {
            Interlocked.Increment(ref checks);
            return Task.CompletedTask;
        }, token =>
        {
            Interlocked.Increment(ref logins);
            started.TrySetResult();
            return ready.Task.WaitAsync(token);
        }, ct);
        await queue.WaitAsync(ct);
        var uploads = Enumerable.Range(1, 4).Select(id => queue.RunAsync(async retry =>
        {
            await expired.Task.WaitAsync(ct);
            if (!retry) throw new InvalidOperationException("分集上传失败", Expired());
            return id;
        }, ct)).ToArray();
        expired.SetResult();
        await started.Task.WaitAsync(ct);
        var appended = queue.RunAsync(() => Task.FromResult(5), ct);
        Assert.False(appended.IsCompleted);
        var other = new KuaishouQueueSessionManager(_ => Task.CompletedTask, _ => throw Expired(), ct);
        Assert.Equal(6, await other.RunAsync(() => Task.FromResult(6), ct));
        ready.SetResult();
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, await Task.WhenAll(uploads.Append(appended)));
        Assert.Equal(1, checks);
        Assert.Equal(1, logins);
        await queue.RunAsync(retry => retry ? Task.CompletedTask : Task.FromException(Expired()), ct);
        Assert.Equal(2, logins);
    }

    [Fact]
    public async Task InvalidStartupSessionRecoversBeforeWorkAndFreshQueueChecksAgain()
    {
        var checks = 0;
        var logins = 0;
        for (var run = 0; run < 2; run++)
        {
            var queue = new KuaishouQueueSessionManager(_ =>
            {
                checks++;
                return checks == 1 ? Task.FromException(Expired()) : Task.CompletedTask;
            }, _ => { logins++; return Task.CompletedTask; }, default);
            await queue.WaitAsync(default);
            for (var row = 0; row < 100; row++)
                await queue.RunAsync(_ => Task.CompletedTask, default);
        }
        Assert.Equal(2, checks);
        Assert.Equal(1, logins);
    }

    [Fact]
    public async Task WaitingForLoginReleasesMachineCapacityThenReacquiresInOrder()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new KuaishouQueueSessionManager(_ => Task.CompletedTask, _ => ready.Task, default);
        var events = new List<string>();
        IDisposable Acquire(string name)
        {
            events.Add("+" + name);
            return new Lease(() => events.Add("-" + name));
        }
        using (queue.TrackSlot(Acquire("project"), _ => Task.FromResult(Acquire("project"))))
        using (queue.TrackSlot(Acquire("browser"), _ => Task.FromResult(Acquire("browser"))))
        {
            var run = queue.RunAsync(retry => retry ? Task.CompletedTask : Task.FromException(Expired()), default);
            Assert.Equal(new[] { "+project", "+browser", "-browser", "-project" }, events);
            ready.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(new[] { "+project", "+browser", "-browser", "-project",
            "+project", "+browser", "-browser", "-project" }, events);
    }

    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [Fact]
    public async Task RejectionIsReportedBeforeRecoveryAndAgainIfRetryIsRejected()
    {
        var events = new List<string>();
        var queue = new KuaishouQueueSessionManager(_ => Task.CompletedTask,
            _ => { events.Add("recover"); return Task.CompletedTask; }, default, () => events.Add("expired"));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            queue.RunAsync(_ => Task.FromException(new HttpRequestException()), default));
        Assert.Empty(events);
        await Assert.ThrowsAsync<KuaishouQueueLoginException>(() =>
            queue.RunAsync(_ => Task.FromException(Expired()), default));
        Assert.Equal(new[] { "expired", "recover", "expired" }, events);
    }

    [Fact]
    public async Task StopCancelsAllWaitersAndDoesNotRetry()
    {
        using var stop = new CancellationTokenSource();
        var attempts = 0;
        var queue = new KuaishouQueueSessionManager(_ => Task.CompletedTask,
            ct => Task.Delay(Timeout.Infinite, ct), stop.Token);
        Task Start() => queue.RunAsync(_ =>
        {
            attempts++;
            return Task.FromException(Expired());
        }, stop.Token);
        var first = Start();
        var second = Start();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task ContinuousRejectionIsBoundedAndOtherFailuresDoNotTriggerLogin()
    {
        var logins = 0;
        var queue = new KuaishouQueueSessionManager(_ => Task.CompletedTask,
            _ => { logins++; return Task.CompletedTask; }, default);
        foreach (var error in new Exception[] { new HttpRequestException(), new KuaishouDailyUploadLimitException(),
                     new InvalidOperationException("账号与发布配置不符"), new TimeoutException() })
        {
            var actual = await Record.ExceptionAsync(() => queue.RunAsync(_ => Task.FromException(error), default));
            Assert.Same(error, actual);
        }
        Assert.Equal(0, logins);
        await Assert.ThrowsAsync<KuaishouQueueLoginException>(() => queue.RunAsync(
            _ => queue.RunAsync(_ => Task.FromException(Expired()), default), default));
        Assert.Equal(1, logins);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredCreationAndSubmissionReconcileBeforeWritingAgain(bool alreadyAccepted)
    {
        var logins = 0;
        var queue = new KuaishouQueueSessionManager(_ => Task.CompletedTask,
            _ => { logins++; return Task.CompletedTask; }, default);
        var gateway = new DraftGateway(alreadyAccepted);
        var client = new KuaishouNativeDraftClient(gateway);
        var draft = new KuaishouNativeDraftState { Title = "测试", CoverKey = "cover" };
        var id = await KuaishouNativeDraftUpload.CreateDraftAsync(client, queue, draft, new { }, default);
        Assert.Equal(42L, id);
        Assert.Equal(alreadyAccepted ? 1 : 2, gateway.Creates);
        var sale = new KuaishouNativeSaleDraft("默认版本", 3, 3, 1, 0, 0);
        Assert.Null(await KuaishouNativeDraftUpload.SubmitSaleAsync(client, queue, id, draft, sale, default));
        Assert.Equal(alreadyAccepted ? 1 : 2, gateway.Submits);
        Assert.Equal(2, logins);
    }

    private sealed class DraftGateway(bool accepted) : IKuaishouKdjGateway
    {
        internal int Creates { get; private set; }
        internal int Submits { get; private set; }

        public Task<string> PostJsonAsync(string url, string body, CancellationToken ct)
        {
            var response = url[KuaishouNativeDraftClient.ApiRoot.Length..] switch
            {
                "/content/manage/create/baseInfo" => ++Creates == 1 ? throw Expired() : """{"result":1,"data":{"seriesId":42}}""",
                "/content/query/suggest" => accepted
                    ? """{"result":1,"data":{"items":[{"name":"测试","id":42}]}}"""
                    : """{"result":1,"data":{"items":[]}}""",
                "/content/manage/info/baseInfo" =>
                    """{"result":1,"data":{"seriesId":42,"seriesContentType":2,"miniSeriesTitle":"测试","coverImgKey":"cover","defaultAssetId":0}}""",
                "/content/query/list" => accepted && Submits > 0
                    ? """{"result":1,"data":{"data":[{"seriesId":42,"seriesAuditStatus":2,"seriesAuditStatusDesc":"审核中"}]}}"""
                    : """{"result":1,"data":{"data":[{"seriesId":42,"seriesAuditStatus":1,"assetCount":0}]}}""",
                "/content/asset/manage/create" => ++Submits == 1 ? throw Expired() : """{"result":1}""",
                _ => throw new InvalidOperationException(url)
            };
            return Task.FromResult(response);
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
