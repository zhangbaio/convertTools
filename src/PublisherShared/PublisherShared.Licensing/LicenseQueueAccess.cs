namespace PublisherShared.Licensing;

/// <summary>Coordinates runtime checks and parks uploads before they can write to a platform.</summary>
public static class LicenseQueueAccess
{
    private static readonly SemaphoreSlim Verification = new(1, 1);
    private static readonly TimeSpan QueueVerificationWindow = TimeSpan.FromSeconds(20);
    public static TimeSpan RecoveryInterval { get; } = TimeSpan.FromSeconds(15);
    private static bool _enabled;
    private static string _verifiedToken = "";
    private static long _verifiedAt;
    private static bool _networkUnavailable;
    private static long _retryAt;
    private static readonly object State = new();

    public static void Enable()
    {
        lock (State)
        {
            _enabled = true;
            _verifiedToken = "";
            _verifiedAt = 0;
            _networkUnavailable = false;
            _retryAt = 0;
        }
    }

    public static async Task<LicenseState> VerifyOnlineAsync(bool force, CancellationToken ct = default)
    {
        await Verification.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var session = LicenseStore.Load();
            if (!session.IsActivated() || session.IsExpired() || !LicenseAuthService.IsAllowedOnThisMachine(session))
                throw new LicenseRejectedException("当前会话已失效，请重新登录。");

            lock (State)
            {
                var now = Environment.TickCount64;
                if (_networkUnavailable && now < _retryAt)
                    throw new LicenseNetworkException("授权服务暂时无法连接，等待联网复验。");
                if (!force && !_networkUnavailable && _verifiedToken == session.Token &&
                    now - _verifiedAt < QueueVerificationWindow.TotalMilliseconds)
                    return session;
            }

            try
            {
                var verified = await Task.Run(
                    () => LicenseAuthService.VerifyState(session, session.ServerUrl, ct), ct).ConfigureAwait(false);
                lock (State)
                {
                    _verifiedToken = verified.Token;
                    _verifiedAt = Environment.TickCount64;
                    _networkUnavailable = false;
                }
                return verified;
            }
            catch (LicenseNetworkException)
            {
                lock (State)
                {
                    _networkUnavailable = true;
                    _retryAt = Environment.TickCount64 + (long)RecoveryInterval.TotalMilliseconds;
                }
                throw;
            }
        }
        finally { Verification.Release(); }
    }

    public static Task WaitBeforeUploadAsync(Action<string>? log, CancellationToken ct)
    {
        lock (State)
        {
            if (!_enabled)
                return Task.CompletedTask;
        }
        return WaitForVerificationAsync(token => VerifyOnlineAsync(force: false, token), RecoveryInterval, log, ct);
    }

    internal static async Task WaitForVerificationAsync(
        Func<CancellationToken, Task<LicenseState>> verify, TimeSpan retryInterval, Action<string>? log, CancellationToken ct)
    {
        var waiting = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await verify(ct).ConfigureAwait(false);
                if (waiting)
                    log?.Invoke("授权联网复验通过，继续等待中的上传步骤。");
                return;
            }
            catch (LicenseNetworkException)
            {
                if (!waiting)
                    log?.Invoke("授权服务暂时无法连接，暂停开始新上传，等待联网复验。");
                waiting = true;
                await Task.Delay(retryInterval, ct).ConfigureAwait(false);
            }
        }
    }
}
