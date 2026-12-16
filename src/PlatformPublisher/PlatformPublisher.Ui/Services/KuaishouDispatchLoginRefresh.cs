using PlatformPublisher.Kuaishou.Publishing;
using Snapshot = PlatformPublisher.Desktop.Services.KuaishouDispatchLoginCache.Snapshot;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouDispatchLoginRefresh(
    KuaishouDispatchLoginCache cache,
    Func<string?, CancellationToken, Task<KuaishouDispatchLoginState>> probe,
    Action<Exception>? onFailure = null,
    Func<string, string, bool>? queueRunning = null,
    Func<Snapshot, CancellationToken, Task<KuaishouDispatchLoginState>>? probeAccount = null)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly Dictionary<(string Account, string Edition), Target> _targets = new();
    private const int MaxConcurrentProbes = 3;
    private DateTimeOffset _firstCycle;
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private Task? _loop;

    private sealed class Target(Snapshot snapshot, DateTimeOffset due)
    {
        public Snapshot Snapshot = snapshot;
        public DateTimeOffset Due = due;
        public bool Busy;
        public CancellationTokenSource? Request;
    }

    public event Action<string, string>? Updated;

    public void Start(CancellationToken stop)
    {
        lock (_gate)
            _loop ??= Task.Run(() => Task.WhenAll(Enumerable.Range(0, MaxConcurrentProbes)
                .Select(_ => RunAsync(stop))), stop);
    }

    private async Task RunAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var pending = Tick(DateTimeOffset.UtcNow, stop);
                if (pending != null)
                    await pending.ConfigureAwait(false);
                else if (!await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
                    break;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public void UpdateAccounts(Snapshot[] accounts, DateTimeOffset now, bool fullRoster = true, bool force = false)
    {
        lock (_gate)
        {
            if (fullRoster)
            {
                var keys = accounts.Select(account => account.Key).ToHashSet();
                foreach (var key in _targets.Keys.Where(key => !keys.Contains(key)).ToArray())
                {
                    _targets[key].Request?.Cancel();
                    _targets.Remove(key);
                }
            }
            if (_targets.Count == 0) _firstCycle = now + Interval;
            foreach (var account in accounts)
            {
                if (_targets.TryGetValue(account.Key, out var existing))
                {
                    if (existing.Snapshot.Generation >= account.Generation)
                    {
                        if (force) CheckQueue(existing);
                        continue;
                    }
                    existing.Request?.Cancel();
                }
                var due = !force && existing is not null && account.CheckedAt is { } last ? last + Interval : now;
                var target = new Target(account, due);
                CheckQueue(target);
                _targets[account.Key] = target;
            }
        }
    }

    public DateTimeOffset? NextCheck(Snapshot snapshot)
    {
        lock (_gate)
            return _targets.TryGetValue(snapshot.Key, out var target) && !target.Busy &&
                   target.Snapshot.Generation == snapshot.Generation && target.Due > DateTimeOffset.UtcNow
                ? target.Due : null;
    }

    public void QueueChanged(string accountId)
    {
        lock (_gate)
        {
            foreach (var (key, target) in _targets)
                if (string.Equals(key.Account, accountId, StringComparison.OrdinalIgnoreCase))
                    CheckQueue(target);
        }
    }

    private void CheckQueue(Target target)
    {
        var key = target.Snapshot.Key;
        var busy = queueRunning?.Invoke(key.Account, key.Edition) == true;
        if (target.Busy == busy) return;
        target.Busy = busy;
        if (busy) target.Request?.Cancel();
        else target.Due = DateTimeOffset.MinValue;
    }

    internal Task? Tick(DateTimeOffset now, CancellationToken stop)
    {
        lock (_gate)
        {
            if (_running.Count >= MaxConcurrentProbes || stop.IsCancellationRequested) return null;
            Target? next = null;
            var idle = 0;
            var index = 0;
            foreach (var target in _targets.Values)
            {
                if (target.Busy || target.Due <= now)
                    CheckQueue(target);
                if (target.Busy) continue;
                if (target.Due <= now && !_running.Contains(target.Snapshot.Key.Account) &&
                    (next is null || target.Due < next.Due))
                {
                    next = target;
                    index = idle;
                }
                idle++;
            }
            if (next is null) return null;

            // Spread the second round across five minutes after the initial quick scan.
            var first = next.Snapshot.CheckedAt is null && next.Due != DateTimeOffset.MinValue;
            var slot = _firstCycle + Interval * index / idle;
            next.Due = first && slot > now ? slot : now + Interval;
            _running.Add(next.Snapshot.Key.Account);
            next.Request = CancellationTokenSource.CreateLinkedTokenSource(stop);
            return Task.Run(() => ProbeAsync(next, next.Request.Token));
        }
    }

    private async Task ProbeAsync(Target target, CancellationToken token)
    {
        var key = target.Snapshot.Key;
        try
        {
            Snapshot snapshot;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                snapshot = cache.Capture(key.Account, key.Edition, target.Snapshot.File.Path);
            }
            if (snapshot.File.Exists == false)
                cache.Observe(snapshot, KuaishouDispatchLoginState.Expired);
            else if (queueRunning?.Invoke(key.Account, key.Edition) != true)
            {
                KuaishouDispatchLoginState state;
                try
                {
                    state = await (probeAccount != null ? probeAccount(snapshot, token) :
                        probe(snapshot.File.Path, token)).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    state = KuaishouDispatchLoginState.Unknown;
                    onFailure?.Invoke(ex);
                }
                token.ThrowIfCancellationRequested();
                cache.Observe(snapshot, state);
            }
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                target.Snapshot = cache.Capture(key.Account, key.Edition, snapshot.File.Path);
                if (target.Snapshot.Generation != snapshot.Generation && target.Snapshot.CheckedAt is null)
                    target.Due = DateTimeOffset.MinValue;
            }
            Updated?.Invoke(key.Account, key.Edition);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { onFailure?.Invoke(ex); }
        finally
        {
            lock (_gate)
            {
                target.Request?.Dispose();
                target.Request = null;
                _running.Remove(key.Account);
            }
        }
    }
}
