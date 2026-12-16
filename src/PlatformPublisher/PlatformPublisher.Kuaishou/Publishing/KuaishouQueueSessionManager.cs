using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed class KuaishouQueueLoginException(string message, Exception? cause = null)
    : InvalidOperationException(message, cause);

/// <summary>一轮队列共用一次身份核验。旧会话迟到的失败只能等待已经发起的恢复。</summary>
internal sealed class KuaishouQueueSessionManager
{
    private readonly object _gate = new();
    private readonly Func<CancellationToken, Task> _recover;
    private readonly CancellationToken _stop;
    private readonly Action? _rejected;
    private Lazy<Task> _ready;
    private readonly KuaishouQueueLogin? _login;
    private readonly AsyncLocal<Slot?> _slot = new();

    internal KuaishouQueueSessionManager(KuaishouQueueLogin login, CancellationToken stop, Action? rejected = null)
        : this(login.VerifyAsync, login.RecoverAsync, stop, rejected) => _login = login;

    internal void CheckScope(PublishJob job, KuaishouPersonalConfig config) => _login?.CheckScope(job, config);

    internal KuaishouQueueSessionManager(Func<CancellationToken, Task> verify,
        Func<CancellationToken, Task> recover, CancellationToken stop, Action? rejected = null)
    {
        _rejected = rejected;
        _stop = stop;
        _recover = recover;
        _ready = new(() => StartAsync(verify));
    }

    private async Task StartAsync(Func<CancellationToken, Task> verify)
    {
        _stop.ThrowIfCancellationRequested();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await verify(_stop).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsExpired(ex))
            {
                await RecoverAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < 2 && !_stop.IsCancellationRequested &&
                ex is HttpRequestException or TimeoutException or TaskCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), _stop).ConfigureAwait(false);
            }
        }
    }

    private async Task RecoverAsync()
    {
        _stop.ThrowIfCancellationRequested();
        _rejected?.Invoke();
        try { await _recover(_stop).ConfigureAwait(false); }
        catch (Exception ex) when (!_stop.IsCancellationRequested && ex is not KuaishouQueueLoginException)
        {
            throw new KuaishouQueueLoginException($"快手登录恢复失败：{ex.Message}", ex);
        }
    }

    private Lazy<Task> Current()
    {
        lock (_gate) return _ready;
    }

    // Slots belong to an individual project, even when several projects await the same login.
    internal IDisposable TrackSlot(IDisposable lease, Func<CancellationToken, Task<IDisposable>> acquire)
    {
        var slot = new Slot(_slot, lease, acquire);
        _slot.Value = slot;
        return slot;
    }

    private sealed class Slot(AsyncLocal<Slot?> current, IDisposable lease,
        Func<CancellationToken, Task<IDisposable>> acquire) : IDisposable
    {
        private readonly Slot? _parent = current.Value;
        private IDisposable? _lease = lease;

        public async Task YieldUntilAsync(Task ready, CancellationToken ct)
        {
            _lease?.Dispose();
            _lease = null;
            if (_parent is null)
                await ready.WaitAsync(ct).ConfigureAwait(false);
            else
                await _parent.YieldUntilAsync(ready, ct).ConfigureAwait(false);
            _lease = await acquire(ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            current.Value = _parent;
            _lease?.Dispose();
        }
    }

    private Task WaitForLoginAsync(Task ready, CancellationToken ct) =>
        !ready.IsCompleted && _slot.Value is { } slot ? slot.YieldUntilAsync(ready, ct) : ready.WaitAsync(ct);

    public Task WaitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return WaitForLoginAsync(Current().Value, ct);
    }

    public Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken ct) =>
        RunAsync(_ => operation(), ct);

    public async Task RunAsync(Func<bool, Task> operation, CancellationToken ct)
    {
        await RunAsync(async retry =>
        {
            await operation(retry).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<T> RunAsync<T>(Func<bool, Task<T>> operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var observed = Current();
        await WaitForLoginAsync(observed.Value, ct).ConfigureAwait(false);
        try
        {
            return await operation(false).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpired(ex))
        {
            ct.ThrowIfCancellationRequested();
            Lazy<Task> recovery;
            lock (_gate)
            {
                if (ReferenceEquals(_ready, observed))
                    _ready = new(RecoverAsync);
                recovery = _ready;
            }
            await WaitForLoginAsync(recovery.Value, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            try { return await operation(true).ConfigureAwait(false); }
            catch (Exception retry) when (IsExpired(retry))
            {
                var error = new KuaishouQueueLoginException("恢复登录后快手仍拒绝访问，已暂停当前账号，请重新扫码登录。", retry);
                var stopped = false;
                lock (_gate)
                {
                    if (ReferenceEquals(_ready, recovery))
                    {
                        _ready = new(() => Task.FromException(error));
                        stopped = true;
                    }
                }
                if (stopped) _rejected?.Invoke();
                throw error;
            }
        }
    }

    internal static KuaishouQueueLoginException? Failure(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
            if (cause is KuaishouQueueLoginException failure) return failure;
        return null;
    }

    internal static bool IsExpired(Exception error)
    {
        if (Failure(error) is not null) return false;
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is InvalidOperationException && cause.Message.Contains("登录态无效", StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
