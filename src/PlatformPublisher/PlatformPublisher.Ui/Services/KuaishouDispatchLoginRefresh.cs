using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouDispatchLoginRefresh(
    KuaishouDispatchLoginCache cache,
    Func<string?, CancellationToken, Task<KuaishouDispatchLoginState>> probe,
    Action<Exception>? onFailure = null)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private DateTimeOffset _nextRefresh;
    private Task _refresh = Task.CompletedTask;

    internal Task? Schedule(KuaishouDispatchLoginCache.Snapshot[] accounts, DateTimeOffset now, CancellationToken stop)
    {
        lock (_gate)
        {
            if (accounts.Length == 0 || !_refresh.IsCompleted || now < _nextRefresh || stop.IsCancellationRequested)
                return null;

            _nextRefresh = now + Interval;
            _refresh = Task.Run(() => ProbeAsync(accounts, stop));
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
                        onFailure?.Invoke(ex);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }
}
