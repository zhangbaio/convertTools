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
    public async Task RunningQueueSuppressesOnlyItsOwnBackgroundLoginProbe()
    {
        var personal = _cache.Capture("account", "personal", SaveState("personal"));
        var enterprise = _cache.Capture("account", "enterprise", SaveState("enterprise"));
        var active = true;
        var worker = new KuaishouDispatchLoginRefresh(_cache,
            (_, _) => Task.FromResult(KuaishouDispatchLoginState.Verified),
            queueRunning: (account, edition) => active && (account, edition) == personal.Key);
        await worker.Schedule([personal, enterprise], DateTimeOffset.UtcNow, default)!;
        Assert.Equal(KuaishouDispatchLoginState.Unknown, _cache.Read("account", "personal", personal.File.Path));
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("account", "enterprise", enterprise.File.Path));
        active = false;
        await worker.Schedule([personal], DateTimeOffset.UtcNow, default)!;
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

        var initial = worker.Schedule(Capture(), DateTimeOffset.UtcNow, stop.Token);
        Assert.NotNull(initial);
        await initial.WaitAsync(stop.Token);
        Assert.Equal(2, observed.Count);
        Assert.DoesNotContain(missing, observed);

        var invalidated = new List<(string Account, string Edition)>();
        _cache.Invalidated += (account, edition) => invalidated.Add((account, edition));
        _cache.Invalidate("account", "personal");
        Assert.Equal(("account", "personal"), Assert.Single(invalidated));
        var refresh = worker.Schedule(Capture(), DateTimeOffset.UtcNow, stop.Token);
        Assert.NotNull(refresh);
        await refresh.WaitAsync(stop.Token);
        Assert.Equal(personal, observed.Last());
        Assert.Equal(3, observed.Count);
        Assert.Equal(KuaishouDispatchLoginState.Expired, _cache.Read("missing", "personal", missing));
    }

    [Fact]
    public async Task SlowLoginRefreshLeavesCachedResultsReadableAndCapsConcurrentProbes()
    {
        var accounts = Enumerable.Range(0, 6).Select(index => _cache.Capture(
            $"account-{index}", "personal", SaveState($"account-{index}"))).ToArray();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var worker = new KuaishouDispatchLoginRefresh(_cache, async (_, token) =>
        {
            if (Interlocked.Increment(ref started) == 4)
                fourStarted.TrySetResult();
            await release.Task.WaitAsync(token);
            return KuaishouDispatchLoginState.Verified;
        });
        var now = DateTimeOffset.UtcNow;
        var pending = worker.Schedule(accounts, now, stop.Token);
        Assert.NotNull(pending);

        try
        {
            await fourStarted.Task.WaitAsync(stop.Token);
            Assert.Equal(4, Volatile.Read(ref started));
            Assert.False(pending.IsCompleted);
            Assert.Null(worker.Schedule(accounts, now.AddMinutes(1), stop.Token));
            Assert.Equal(KuaishouDispatchLoginState.Unknown, _cache.Read("account-0", "personal", accounts[0].File.Path));
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(stop.Token);
        }

        Assert.Equal(6, started);
        Assert.Null(worker.Schedule(accounts, now.AddSeconds(5), stop.Token));
        Assert.Equal(KuaishouDispatchLoginState.Verified, _cache.Read("account-5", "personal", accounts[5].File.Path));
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

    private string SaveState(string name)
    {
        var path = Path.Combine(_root, name + ".json");
        File.WriteAllText(path, """{"cookies":[]}""");
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
