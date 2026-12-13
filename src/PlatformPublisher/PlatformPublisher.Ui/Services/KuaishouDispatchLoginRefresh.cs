using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouDispatchLoginRefresh(
    KuaishouDispatchLoginCache cache,
    Func<string?, CancellationToken, Task<KuaishouDispatchLoginState>> probe,
    Action<Exception>? onFailure = null,
    Func<string, string, bool>? queueRunning = null)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private Task _refresh = Task.CompletedTask;

    internal Task Current
    {
        get { lock (_gate) return _refresh; }
    }

    internal Task? Schedule(KuaishouDispatchLoginCache.Snapshot[] accounts, DateTimeOffset now, CancellationToken stop)
    {
        lock (_gate)
        {
            if (!_refresh.IsCompleted || stop.IsCancellationRequested)
                return null;

            var due = accounts.Where(account => cache.NeedsProbe(account, now, Interval) &&
                queueRunning?.Invoke(account.Key.Account, account.Key.Edition) != true).ToArray();
            if (due.Length == 0)
                return null;
            _refresh = Task.Run(() => ProbeAsync(due, stop));
            return _refresh;
        }
    }

    private async Task ProbeAsync(KuaishouDispatchLoginCache.Snapshot[] accounts, CancellationToken stop)
    {
        try
        {
            await Parallel.ForEachAsync(accounts,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop }, async (account, token) =>
                {
                    try
                    {
                        var state = await probe(account.File.Path, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        cache.Observe(account, state);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        cache.Observe(account, KuaishouDispatchLoginState.Unknown);
                        onFailure?.Invoke(ex);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }
}
