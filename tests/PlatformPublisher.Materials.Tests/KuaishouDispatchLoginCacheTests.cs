using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouDispatchLoginCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kuaishou-dispatch-login-").FullName;
    private readonly KuaishouDispatchLoginCache _cache = new();

    [Fact]
    public void RescanningClearsOnlyTheAffectedSessionAndIgnoresItsOldInFlightResult()
    {
        var personal = SaveState("personal");
        var enterprise = SaveState("enterprise");
        var oldProbe = _cache.Capture("account", "personal", personal);
        var other = _cache.Capture("account", "enterprise", enterprise);
        _cache.Observe(oldProbe, KuaishouDispatchLoginState.Expired);
        _cache.Observe(other, KuaishouDispatchLoginState.Expired);
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.Read("account", "personal", personal));

        var revision = _cache.Revision;
        _cache.Invalidate("ACCOUNT", "Personal");
        var replacement = _cache.Capture("account", "personal", personal);
        _cache.Observe(oldProbe, KuaishouDispatchLoginState.Expired);
        _cache.Observe(replacement, KuaishouDispatchLoginState.Unknown);

        Assert.True(_cache.Revision > revision);
        Assert.Equal(KuaishouDispatchLoginState.Unknown, _cache.Read("account", "personal", personal));
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.Read("account", "enterprise", enterprise));
    }

    [Fact]
    public void ReplacingOrLoggingOutTheStorageFileInvalidatesPriorObservations()
    {
        var path = SaveState("personal");
        var oldProbe = _cache.Capture("account", "personal", path);
        _cache.Observe(oldProbe, KuaishouDispatchLoginState.Expired);
        File.WriteAllText(path, """{"cookies":[],"newSession":true}""");
        _cache.Observe(oldProbe, KuaishouDispatchLoginState.Expired);
        var newProbe = _cache.Capture("account", "personal", path);
        Assert.Equal(KuaishouDispatchLoginState.Unknown, newProbe.State);

        _cache.Observe(newProbe, KuaishouDispatchLoginState.Verified);
        _cache.Observe(newProbe, KuaishouDispatchLoginState.Unknown);
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("account", "personal", path));
        File.Delete(path);
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.Read("account", "personal", path));
    }

    [Fact]
    public void UncertainProbeKeepsTheLastConfirmedStateAndRecordsTheAttempt()
    {
        var path = SaveState("personal");
        var snapshot = _cache.Capture("account", "personal", path);
        _cache.Observe(snapshot, KuaishouDispatchLoginState.Verified);
        var confirmed = _cache.Capture("account", "personal", path);
        _cache.Observe(snapshot, KuaishouDispatchLoginState.Unknown);
        var uncertain = _cache.Capture("account", "personal", path);

        Assert.Equal(KuaishouDispatchLoginState.Verified, uncertain.State);
        Assert.NotNull(confirmed.ConfirmedAt);
        Assert.Equal(confirmed.ConfirmedAt, uncertain.ConfirmedAt);
        Assert.True(uncertain.Uncertain);
        Assert.NotNull(uncertain.CheckedAt);
        Assert.Equal(KuaishouDispatchLoginState.Unknown, _cache.Capture("new", "enterprise", path).State);
    }

    [Fact]
    public async Task ForcedRefreshPublishesPendingAndIgnoresOlderProbeResults()
    {
        var path = SaveState("personal");
        var first = _cache.Capture("account", "personal", path);
        _cache.Observe(first, KuaishouDispatchLoginState.Verified);
        var verified = _cache.Capture("account", "personal", path);
        var pending = _cache.MarkPending("account", "personal", path);
        Assert.Equal("pending", pending.ReportState);
        Assert.True(pending.ReportRevision > verified.ReportRevision);
        Assert.Equal(verified.CheckedAt, pending.CheckedAt);
        var worker = new KuaishouDispatchLoginRefresh(_cache,
            (_, _) => Task.FromResult(KuaishouDispatchLoginState.Verified));
        var now = DateTimeOffset.UtcNow;
        worker.UpdateAccounts([pending], now, force: true);
        await worker.Tick(now, default)!;
        var current = _cache.Capture("account", "personal", path);
        Assert.Equal("verified", current.ReportState);
        Assert.True(current.ReportRevision > pending.ReportRevision);
        _cache.Observe(first, KuaishouDispatchLoginState.Expired);
        _cache.Observe(pending, KuaishouDispatchLoginState.Expired);
        Assert.Equal(current.ReportRevision, _cache.Capture("account", "personal", path).ReportRevision);
    }

    [Fact]
    public async Task RunningQueueSuppressesOnlyItsOwnBackgroundLoginProbe()
    {
        var personal = _cache.Capture("account", "personal", SaveState("personal"));
        var enterprise = _cache.Capture("account", "enterprise", SaveState("enterprise"));
        var active = true;
        var worker = new KuaishouDispatchLoginRefresh(_cache,
            (_, _) => Task.FromResult(KuaishouDispatchLoginState.Verified),
            queueRunning: (account, edition) => active && (account, edition) == personal.Key);
        var now = DateTimeOffset.UtcNow;
        worker.UpdateAccounts([personal, enterprise], now);
        await worker.Tick(now, default)!;
        Assert.Equal(KuaishouDispatchLoginState.Unknown, _cache.Read("account", "personal", personal.File.Path));
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("account", "enterprise", enterprise.File.Path));
        active = false;
        worker.QueueChanged("account");
        await worker.Tick(now.AddSeconds(2), default)!;
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("account", "personal", personal.File.Path));
    }

    [Fact]
    public async Task ReimportRefreshesOnlyTheInvalidatedAccountWithinThePollingInterval()
    {
        var personal = SaveState("personal");
        var enterprise = SaveState("enterprise");
        var missing = Path.Combine(_root, "missing.json");
        var observed = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = new KuaishouDispatchLoginRefresh(_cache, (path, _) =>
        {
            observed.Enqueue(path);
            return Task.FromResult(KuaishouDispatchLoginState.Verified);
        });
        KuaishouDispatchLoginCache.Snapshot[] Capture() =>
        [
            _cache.Capture("account", "personal", personal),
            _cache.Capture("account", "enterprise", enterprise),
            _cache.Capture("missing", "personal", missing),
        ];

        var now = DateTimeOffset.UtcNow;
        worker.UpdateAccounts(Capture(), now);
        var initial = worker.Tick(now, stop.Token);
        Assert.NotNull(initial);
        await initial.WaitAsync(stop.Token);
        await worker.Tick(now.AddSeconds(2), stop.Token)!;
        await worker.Tick(now.AddSeconds(4), stop.Token)!;
        Assert.Equal(2, observed.Count);
        Assert.DoesNotContain(missing, observed);

        var invalidated = new List<(string Account, string Edition)>();
        _cache.Invalidated += (account, edition) => invalidated.Add((account, edition));
        _cache.Invalidate("account", "personal");
        Assert.Equal(("account", "personal"), Assert.Single(invalidated));
        worker.UpdateAccounts(Capture(), now.AddSeconds(5));
        var refresh = worker.Tick(now.AddSeconds(6), stop.Token);
        Assert.NotNull(refresh);
        await refresh.WaitAsync(stop.Token);
        Assert.Equal(personal, observed.Last());
        Assert.Equal(3, observed.Count);
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.Read("missing", "personal", missing));
    }

    [Fact]
    public async Task ThreeProbesRunTogetherAndIdleAccountsRemainStaggered()
    {
        var accounts = Enumerable.Range(0, 4).Select(index => _cache.Capture(
            $"account-{index}", "personal", SaveState($"account-{index}"))).ToArray();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        var worker = new KuaishouDispatchLoginRefresh(_cache, async (path, token) =>
        {
            calls.Enqueue(path);
            if (calls.Count == 3) firstThree.TrySetResult();
            await release.Task.WaitAsync(token);
            return KuaishouDispatchLoginState.Verified;
        });
        var now = DateTimeOffset.UtcNow;
        worker.UpdateAccounts(accounts, now);
        var pending = Enumerable.Range(0, 3).Select(_ => worker.Tick(now, stop.Token)!).ToArray();
        try
        {
            await firstThree.Task.WaitAsync(stop.Token);
            Assert.Null(worker.Tick(now.AddSeconds(3), stop.Token));
            Assert.Equal(3, calls.Distinct().Count());
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(pending).WaitAsync(stop.Token);
        }
        await worker.Tick(now.AddSeconds(4), stop.Token)!;
        worker.UpdateAccounts(accounts, now.AddSeconds(10));
        Assert.Null(worker.Tick(now.AddSeconds(299), stop.Token));
        foreach (var second in new[] { 300, 375, 450, 525, 600 })
        {
            await worker.Tick(now.AddSeconds(second), stop.Token)!;
            Assert.Null(worker.Tick(now.AddSeconds(second + 5), stop.Token));
        }
        Assert.Equal(Enumerable.Range(3, 6).Select(i => accounts[i % 4].File.Path), calls.Skip(3));
    }

    [Fact]
    public async Task DefaultWorkerFillsReleasedSlotWithoutWaitingForSlowAccounts()
    {
        var accounts = Enumerable.Range(0, 4).Select(i => _cache.Capture(
            $"account-{i}", "personal", SaveState($"account-{i}"))).ToArray();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var releaseOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new KuaishouDispatchLoginRefresh(_cache, async (path, token) =>
        {
            started.Writer.TryWrite(path!);
            if (path == accounts[0].File.Path) await releaseOne.Task.WaitAsync(token);
            else await Task.Delay(Timeout.Infinite, token);
            return KuaishouDispatchLoginState.Verified;
        });
        worker.UpdateAccounts(accounts, DateTimeOffset.UtcNow);
        worker.Start(stop.Token);
        try
        {
            var paths = new HashSet<string>();
            for (int i = 0; i < 3; i++) paths.Add(await started.Reader.ReadAsync(stop.Token));
            Assert.True(paths.SetEquals(accounts.Take(3).Select(a => a.File.Path!)));
            Assert.False(started.Reader.TryRead(out _));
            releaseOne.TrySetResult();
            Assert.Equal(accounts[3].File.Path, await started.Reader.ReadAsync(stop.Token));
        }
        finally
        {
            stop.Cancel();
            releaseOne.TrySetResult();
        }
    }

    [Fact]
    public async Task QueueStartCancelsProbeAndFinishPrioritizesRecheck()
    {
        var account = _cache.Capture("test", "enterprise", SaveState("enterprise"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = false;
        var worker = new KuaishouDispatchLoginRefresh(_cache, async (_, token) =>
        {
            if (started.TrySetResult()) await Task.Delay(Timeout.Infinite, token);
            return KuaishouDispatchLoginState.Verified;
        }, queueRunning: (_, _) => busy);
        var now = DateTimeOffset.UtcNow;
        worker.UpdateAccounts([account], now);
        var pending = worker.Tick(now, stop.Token)!;
        await started.Task.WaitAsync(stop.Token);
        busy = true;
        worker.QueueChanged("test");
        await pending.WaitAsync(stop.Token);
        Assert.Null(worker.Tick(now.AddSeconds(3), stop.Token));
        busy = false;
        worker.QueueChanged("test");
        await worker.Tick(now.AddSeconds(4), stop.Token)!;
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("test", "enterprise", account.File.Path));
    }

    [Fact]
    public void ThreeUncertainAttemptsPreserveLastConfirmedResultUntilRecovery()
    {
        var path = SaveState("unstable");
        var account = _cache.Capture("test", "personal", path);
        _cache.Observe(account, KuaishouDispatchLoginState.Verified);
        for (var i = 1; i <= 3; i++)
        {
            _cache.Observe(account, KuaishouDispatchLoginState.Unknown);
            var result = _cache.Capture("test", "personal", path);
            Assert.Equal(i, result.Failures);
            Assert.Equal(KuaishouDispatchLoginState.Verified, result.State);
        }
        _cache.Observe(account, KuaishouDispatchLoginState.Expired);
        Assert.Equal(0, _cache.Capture("test", "personal", path).Failures);
    }

    [Fact]
    public void ConfirmedLoginImmediatelyRefreshesOnlyTheMatchingSnapshot()
    {
        var path = SaveState("account");
        var before = _cache.Capture("account", "personal", path);
        var updates = new List<(string, string)>();
        _cache.Invalidated += (account, edition) => updates.Add((account, edition));
        var result = new KuaishouLoginResult("测试", "", path, File.GetLastWriteTimeUtc(path));
        _cache.ConfirmLogin("account", "personal", result);
        _cache.Observe(before, KuaishouDispatchLoginState.Expired);
        Assert.Equal(("account", "personal"), Assert.Single(updates));
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("account", "personal", path));
        Assert.Equal(KuaishouDispatchLoginState.Unknown, _cache.Read("account", "enterprise", path));
        File.Delete(path);
        _cache.ConfirmLogin("account", "personal", result);
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.Read("account", "personal", path));
    }

    [Fact]
    public async Task ForcedRefreshKeepsQueueVerificationAndChecksOtherAccountsUntilQueueEnds()
    {
        var path = SaveState("active");
        var other = SaveState("idle");
        var now = DateTimeOffset.UtcNow;
        var busy = true;
        var calls = new List<string?>();
        var worker = new KuaishouDispatchLoginRefresh(_cache, (file, _) =>
        {
            calls.Add(file);
            return Task.FromResult(KuaishouDispatchLoginState.Verified);
        }, queueRunning: (account, _) => busy && account == "ACTIVE");
        var login = new KuaishouLoginResult("莉莉剧场", "", path, File.GetLastWriteTimeUtc(path));
        _cache.ConfirmLogin("active", "personal", login);
        var before = _cache.Capture("active", "personal", path);
        worker.UpdateAccounts([before], now);
        var active = _cache.MarkPending("active", "personal", path, queueRunning: true);
        var idle = _cache.MarkPending("idle", "personal", other);
        Assert.Equal("verified", active.ReportState);
        Assert.Equal(before.Generation, active.Generation);
        Assert.Equal(before.ConfirmedAt, active.ConfirmedAt);
        Assert.Equal("pending", idle.ReportState);
        worker.UpdateAccounts([active, idle], now, force: true);
        await worker.Tick(now, default)!;
        Assert.Equal(other, Assert.Single(calls));
        Assert.Equal("verified", _cache.MarkPending("active", "personal", path, true).ReportState);
        busy = false;
        worker.QueueChanged("active");
        await worker.Tick(now.AddSeconds(1), default)!;
        Assert.Equal(new[] { other, path }, calls);
    }

    [Fact]
    public void ActiveQueueCannotHideExpiryOrInvalidateAReplacementLogin()
    {
        var path = SaveState("active");
        var login = new KuaishouLoginResult("测试", "", path, File.GetLastWriteTimeUtc(path));
        var verified = _cache.ConfirmLogin("active", "personal", login)!.Value;
        _cache.RejectQueueSession(verified);
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.MarkPending("active", "personal", path, true).State);
        _cache.ConfirmLogin("active", "personal", login);
        _cache.RejectQueueSession(verified);
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("active", "personal", path));
        File.AppendAllText(path, " ");
        Assert.Equal(KuaishouDispatchLoginState.Unknown, _cache.MarkPending("active", "personal", path, true).State);
        File.Delete(path);
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.MarkPending("active", "personal", path, true).State);
    }

    private string SaveState(string name)
    {
        var path = Path.Combine(_root, name + ".json");
        File.WriteAllText(path, """{"cookies":[]}""");
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
