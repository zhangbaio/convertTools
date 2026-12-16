using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async Task<KuaishouDispatchLoginState> ProbeAndRepairNicknameAsync(
        KuaishouDispatchLoginCache.Snapshot snapshot, CancellationToken ct)
    {
        var file = snapshot.File;
        KuaishouOperatorIdentity? profile = null;
        var state = await KuaishouApiSession.ProbeDispatchLoginAsync(file.Path, ct, value => profile = value);
        if (profile == null || file.Path == null || string.IsNullOrWhiteSpace(profile.UserId) ||
            !KuaishouAccountEdition.TryGetPlatform(snapshot.Key.Edition, out var platform)) return state;

        try
        {
            ct.ThrowIfCancellationRequested();
            var job = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var account = _globalAccountStore.Accounts.FirstOrDefault(a => !a.KuaishouRemovedFromWorkspace &&
                    string.Equals(a.Id, snapshot.Key.Account, StringComparison.OrdinalIgnoreCase) &&
                    KuaishouAccountEdition.TryGetPlatform(a.KuaishouAccountEdition, out var edition) && edition == platform);
                return account == null || IsKuaishouPublishRunning(account.Id, platform) ? null : CookieImportJob(account, platform);
            });
            if (job == null || ct.IsCancellationRequested) return state;
            var stored = KuaishouPersonalConfig.ReadPortableConfigSource(job);
            if (stored.KuaishouId?.Trim() != profile.UserId ||
                KuaishouPersonalConfig.ReadAuthStatePath(job) != file.Path ||
                File.GetLastWriteTimeUtc(file.Path) != file.LastWriteUtc) return state;
            KsSettleLogins.OfferAvatar(job.AccountId, profile.UserId, profile.HeadUrl);
            if (profile.Nickname.Length == 0)
            {
                if (KuaishouOperatorIdentity.UsableName(stored.KuaishouNickname, profile.UserId)) return state;
                var browser = await _kuaishouSessionService.ReadMissingNicknameAsync(file.Path, file.LastWriteUtc, ct);
                if (browser == null || browser.UserId != profile.UserId) return state;
                profile = browser;
                KsSettleLogins.OfferAvatar(job.AccountId, profile.UserId, profile.HeadUrl);
            }
            if (await KuaishouPersonalConfig.RepairNicknameAsync(job, profile, file.Path, file.LastWriteUtc, ct))
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || _shuttingDown) return;
                    ScanSaved?.Invoke(job.AccountId);
                    ScanChanged?.Invoke(job.AccountId);
                });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogKsSettleDispatch($"快手昵称自动更新失败（{ex.GetType().Name}），下次核验时重试。");
        }
        return state;
    }

    private bool _skipLoginReminder;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    internal event Action<string>? ScanChanged;
    internal event Action<string>? ScanSaved;
    internal readonly Dictionary<string, string> ScanStatus = new(StringComparer.OrdinalIgnoreCase);
    private static Window ScanOwner => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
        ?.MainWindow ?? throw new InvalidOperationException("找不到确认窗口，请重新打开客户端。");

    private async Task<bool> AllowScanAsync(string name, CancellationToken ct)
    {
        if (_skipLoginReminder) return true;
        var result = await new KuaishouScanDialog().AskAsync(ScanOwner, "快手登录提醒",
            $"当前档案  {name}\n已有有效登录态时会直接打开快手页面。",
            "重新扫码可能使其他电脑或浏览器上的会话失效，影响正在上传的任务。请先确认其他设备的任务已完成。",
            "继续打开", ct, reminder: true);
        if (result == null) return false;
        _skipLoginReminder = result.Remember;
        return true;
    }

    internal sealed record ScanTarget(string Id, string Local, string Name, string Uid, PublishPlatform Platform,
        string Path, DateTime Stamp)
    {
        internal string Label => $"{Local} · {Name} · {(Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版")} · UID {(Uid.Length > 0 ? Uid : "未绑定")}";
    }

    internal static ScanTarget[] ScanMatches(IEnumerable<ScanTarget> accounts, PublishPlatform platform, string uid) =>
        accounts.Where(a => a.Platform == platform && KuaishouOperatorIdentity.FromConfiguration(a.Uid, null).UserId == uid).ToArray();

    private List<ScanTarget> ScanRoster()
    {
        var list = new List<ScanTarget>();
        foreach (var account in _globalAccountStore.Accounts)
        {
            if (account.KuaishouRemovedFromWorkspace ||
                !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform)) continue;
            var job = CookieImportJob(account, platform);
            var config = KuaishouPersonalConfig.ReadPortableConfigSource(job);
            var path = KuaishouPersonalConfig.ReadAuthStatePath(job);
            list.Add(new(account.Id, account.Name, config.KuaishouNickname ?? "", config.KuaishouId ?? "",
                platform, path, File.GetLastWriteTimeUtc(path)));
        }
        return list;
    }

    private async Task<ScanReceipt?> ChooseScanAsync(PublishJob source, KuaishouScan scan, DateTime expectedStamp,
        CancellationToken ct, string? approvedUid)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            var roster = ScanRoster();
            var current = roster.SingleOrDefault(a => a.Id == source.AccountId && a.Platform == source.Platform);
            if (current == null || current.Stamp != expectedStamp)
                throw new InvalidOperationException("当前档案已变化，请重新打开快手平台。");
            var uid = scan.Identity.UserId;
            var matches = ScanMatches(roster, scan.Platform, uid);
            var sameEdition = current.Platform == scan.Platform;
            var mismatch = !sameEdition || current.Uid.Length > 0 && !matches.Contains(current);
            var unboundOld = current.Uid.Length == 0 && File.Exists(current.Path);
            ScanTarget? target = current;
            var replace = false;
            if (mismatch || unboundOld || approvedUid != uid && matches.Any(m => m.Id != current.Id))
            {
                ScanStatus[current.Id] = "待确认";
                ScanChanged?.Invoke(current.Id);
                var edition = scan.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";
                var details = $"当前档案  {current.Label} · 档案 {current.Id[^Math.Min(6, current.Id.Length)..]}\n扫码账号  {(scan.Identity.Nickname.Length == 0 ? "昵称待同步" : scan.Identity.Nickname)} · {edition} · UID {uid}";
                var existing = matches.Length > 0;
                var title = existing ? "该快手账号已存在" : !sameEdition ? "扫码账号类型不同" :
                    unboundOld ? "旧档案尚未绑定 UID" : "扫码账号与当前绑定不同";
                var options = existing ? matches.Select(m =>
                    $"{m.Local} · 档案 {m.Id[^Math.Min(6, m.Id.Length)..]} · {LoginLabel(m)}").ToArray() : null;
                var canReplace = sameEdition && !existing && !unboundOld && !IsKuaishouPublishRunning(current.Id, current.Platform);
                var warning = existing ? "仅更新所选档案。其他同名档案、任务和记录会保留。" :
                    !sameEdition ? "个人版与企业版不能共用登录态。将按扫码账号类型新建档案。" :
                    unboundOld ? "确认后将绑定本次扫码的 UID，并替换此档案的旧登录态。" :
                    "建议保存为新账号。更换绑定将清除旧登录凭据，保留当前配置、队列和历史记录。请在发布前核对任务。";
                var choice = await new KuaishouScanDialog().AskAsync(ScanOwner, title, details, warning,
                    existing ? "更新选中档案" : unboundOld && sameEdition ? "绑定并保存" : "保存为新账号",
                    ct, options, canReplace);
                if (choice == null) return null;
                replace = choice.Replace && canReplace;
                target = existing ? matches[choice.Index] : replace || unboundOld && sameEdition ? current : null;
                var latest = ScanRoster();
                if (!latest.Contains(current) || !ScanMatches(latest, scan.Platform, uid).SequenceEqual(matches))
                    throw new InvalidOperationException("确认期间账号或登录态已变化，请重新扫码。");
            }
            ct.ThrowIfCancellationRequested();
            ScanReceipt receipt;
            if (target == null)
                receipt = await CreateScanAccountAsync(scan, ct);
            else
            {
                var account = _globalAccountStore.Accounts.Single(a => a.Id == target.Id);
                if (IsKuaishouPublishRunning(target.Id, target.Platform))
                    throw new InvalidOperationException("目标档案正在执行任务，未替换登录态。请停止任务后重试。");
                var path = ReadUniqueCookieImportAuthPath(account, target.Platform);
                if (path != target.Path) throw new InvalidOperationException("登录文件路径已变更。");
                receipt = await scan.SaveAsync(CookieImportJob(account, target.Platform), path, target.Stamp,
                    target.Uid, target.Name, replace, ct);
            }
            KsSettleLogins.ConfirmLogin(receipt.AccountId, KsSettleEdition(scan.Platform),
                new(scan.Identity.Nickname, "", receipt.Path, receipt.Stamp) { Identity = scan.Identity });
            ScanSaved?.Invoke(receipt.AccountId);
            ScanChanged?.Invoke(receipt.AccountId);
            return receipt;
        }
        finally { _scanGate.Release(); }
    }

    private string LoginLabel(ScanTarget target) => KsSettleLogins.Read(target.Id, KsSettleEdition(target.Platform), target.Path) switch
    {
        KuaishouDispatchLoginState.Verified => "在线",
        KuaishouDispatchLoginState.Expired => "未登录",
        _ => "待核验"
    };

    private async Task<ScanReceipt> CreateScanAccountAsync(KuaishouScan scan, CancellationToken ct)
    {
        var account = _globalAccountStore.Add(string.IsNullOrWhiteSpace(scan.Identity.Nickname)
            ? $"快手账号{_globalAccountStore.Accounts.Count + 1}" : scan.Identity.Nickname);
        try
        {
            account.KuaishouAccountEdition = KsSettleEdition(scan.Platform);
            account.KuaishouPersonalConfigPath = account.KuaishouEnterpriseConfigPath =
                KuaishouPersonalConfig.DefaultConfigPath(account.Id, scan.Platform);
            var path = ReadUniqueCookieImportAuthPath(account, scan.Platform);
            if (File.Exists(path)) throw new InvalidOperationException("新档案登录文件已存在。");
            _globalAccountStore.Update(account);
            var receipt = await scan.SaveAsync(CookieImportJob(account, scan.Platform), path,
                File.GetLastWriteTimeUtc(path), "", "", false, ct);
            return receipt;
        }
        catch
        {
            _globalAccountStore.Remove(account);
            throw;
        }
    }
}
