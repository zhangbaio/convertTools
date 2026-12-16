using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed class KuaishouQueueLogin(
    PublishJob account,
    KuaishouPersonalSessionService browser,
    Action<string> report,
    Action<KuaishouLoginResult> confirmed,
    Action<string>? verifying = null)
{
    private string? _verifiedPath;
    private string? _verifiedId;

    internal void CheckScope(PublishJob job, KuaishouPersonalConfig config)
    {
        if (job.Platform != account.Platform || !string.Equals(job.AccountId, account.AccountId, StringComparison.OrdinalIgnoreCase) ||
            _verifiedPath != config.SessionAuthStatePath || _verifiedId != config.KuaishouId)
            throw new KuaishouQueueLoginException("队列运行期间快手账号或登录档案已变更，请重新启动队列。");
    }

    private void Confirm(KuaishouLoginResult login)
    {
        var config = KuaishouPersonalConfig.Load(account);
        if (_verifiedPath is not null) CheckScope(account, config);
        _verifiedPath = login.StatePath;
        _verifiedId = config.KuaishouId;
        confirmed(login);
    }

    public async Task VerifyAsync(CancellationToken ct)
    {
        report("队列启动，正在校验快手登录状态。");
        var config = KuaishouPersonalConfig.Load(account);
        var path = config.SessionAuthStatePath;
        verifying?.Invoke(path);
        if (string.IsNullOrWhiteSpace(config.KuaishouNickname))
            config.KuaishouNickname = account.AccountName;
        using var session = OpenSession(path, config.ResolveUploadPortal() == KuaishouOperatorPortal.Native
            ? KuaishouNativeDraftClient.EntryUrl : config.EntryUrl);
        var identity = await new KuaishouNativeDraftClient(session).CheckAccountAsync(config, account.Platform, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(config.KuaishouId))
            await KuaishouPersonalConfig.BindIdentityAsync(account, identity, ct).ConfigureAwait(false);
        Confirm(new(identity.Nickname, "", path, File.GetLastWriteTimeUtc(path)) { Identity = identity });
        report("快手登录有效，已核对账号及分账类型。");
    }

    private static KuaishouApiSession OpenSession(string path, string entry)
    {
        try
        {
            return KuaishouApiSession.Open(path, entry);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException("快手登录态无效，登录文件无法读取。", ex);
        }
    }

    public async Task RecoverAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var config = KuaishouPersonalConfig.Load(account);
        if (_verifiedPath is not null) CheckScope(account, config);
        var portal = config.ResolveUploadPortal();
        var path = config.SessionAuthStatePath;
        var stamp = File.GetLastWriteTimeUtc(path);
        var phone = KuaishouPasswordLogin.NormalizePhone(config.LoginPhone);
        if (phone.Length == 11 && phone.All(char.IsAsciiDigit) && !string.IsNullOrEmpty(config.LoginPassword))
        {
            report("快手登录态已失效，正在自动登录。");
            try
            {
                var result = await KuaishouPasswordLogin.SignInAsync(account, config, portal,
                    config.LoginPhone, config.LoginPassword, ct).ConfigureAwait(false);
                Confirm(result);
                report("自动登录成功，继续执行队列。");
                return;
            }
            catch (KuaishouVerificationRequiredException)
            {
                report("快手要求安全验证，请在打开的窗口中完成验证。");
            }
            catch (KuaishouPasswordRejectedException)
            {
                report("快手拒绝了账号密码登录，请核对密码或扫码登录。");
            }
            catch (KuaishouLoginValidationException ex)
            {
                if (File.GetLastWriteTimeUtc(path) != stamp && File.Exists(path))
                {
                    await VerifyAsync(ct).ConfigureAwait(false);
                    return;
                }
                throw new KuaishouQueueLoginException(ex.Message, ex);
            }
        }

        report("当前账号暂停上传，请在快手窗口扫码登录，验证通过后自动继续。");
        var progress = new Progress<KuaishouOperatorLoginStatus>(status =>
        {
            if (status == KuaishouOperatorLoginStatus.AccountMismatch)
                report("扫码账号与当前快手档案不符，请切换账号后重新扫码。");
            if (status == KuaishouOperatorLoginStatus.AccountUnverified)
                report("未能核对账号和分账类型，请检查网络或刷新页面。");
        });
        var captured = new CapturedLogin();
        var saved = OperatingSystem.IsMacOS()
            ? await WaitForScanAsync(token => browser.OpenLoginAsync(account, token, portal, progress, stopAfterSave: true, onSaved: captured),
                TimeSpan.FromSeconds(config.LoginTimeoutSeconds), ct).ConfigureAwait(false)
            : await browser.OpenLoginAsync(account, ct, portal, progress, stopAfterSave: true, onSaved: captured).ConfigureAwait(false);
        if (!saved)
        {
            if (File.GetLastWriteTimeUtc(path) != stamp && File.Exists(path))
            {
                await VerifyAsync(ct).ConfigureAwait(false);
                return;
            }
            throw new KuaishouQueueLoginException("登录窗口已关闭，尚未确认登录。请登录后重新执行队列。");
        }
        Confirm(captured.Result ?? new(config.KuaishouNickname, "", path, File.GetLastWriteTimeUtc(path)));
        report("快手已确认登录，继续执行队列。");
    }

    private sealed class CapturedLogin : IProgress<KuaishouLoginResult>
    {
        public KuaishouLoginResult? Result { get; private set; }
        public void Report(KuaishouLoginResult value) => Result = value;
    }

    internal static async Task<bool> WaitForScanAsync(Func<CancellationToken, Task<bool>> scan,
        TimeSpan timeout, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(timeout);
        try
        {
            return await scan(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!stop.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new KuaishouQueueLoginException("快手扫码登录超时，已暂停当前账号。请打开经营者管理平台登录后重新执行队列。", ex);
        }
    }
}
