using Avalonia.Controls;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;
using GlobalAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal sealed record CookieImportPlan(string Message, bool Warning, Func<CancellationToken, Task> Save);

    internal async Task<GlobalAccount?> ShowKuaishouCookieImportAsync(Window owner)
    {
        var account = _activeGlobalAccount;
        if (account is null || account.KuaishouRemovedFromWorkspace)
        {
            StatusMessage = "请先在左侧选择要导入 Cookie 的快手账号。";
            return null;
        }
        var target = $"导入到：{KuaishouAccountConfig.DisplayName(account)}（{KuaishouAccountEdition.Label(account.KuaishouAccountEdition)}）";
        var confirmed = await KuaishouCookieImportDialog.ShowAsync(owner, target, verified =>
        {
            var plan = PlanCookieImport(account, _globalAccountStore.Accounts, verified, IsKuaishouPublishRunning);
            return plan with
            {
                Save = async ct =>
                {
                    await plan.Save(ct);
                    KsSettleLogins.OfferAvatar(account.Id, verified.UserId, verified.HeadUrl);
                    KsSettleLogins.Invalidate(account.Id, KsSettleEdition(verified.Platform));
                    StatusMessage = $"已把快手账号「{verified.Nickname}」的 Cookie 导入到「{account.Name}」。";
                    ScanSaved?.Invoke(account.Id);
                    ScanChanged?.Invoke(account.Id);
                }
            };
        });
        return confirmed ? account : null;
    }

    internal static CookieImportPlan PlanCookieImport(GlobalAccount account, IEnumerable<GlobalAccount> accounts,
        KuaishouCookieImport.VerifiedAccount verified, Func<string, PublishPlatform, bool> running)
    {
        var roster = accounts.ToArray();
        var platform = verified.Platform;
        var edition = EditionLabel(platform);
        var typed = KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var accountPlatform);
        bool Busy() => running(account.Id, platform) || typed && running(account.Id, accountPlatform);
        if (Busy())
            throw new InvalidOperationException("该账号正在执行任务，请停止任务后再导入。");

        var job = CookieImportJob(account, platform);
        var config = KuaishouPersonalConfig.ReadPortableConfigSource(job);
        var originalUid = config.KuaishouId ?? "";
        var originalName = config.KuaishouNickname ?? "";
        var boundUid = KuaishouOperatorIdentity.FromConfiguration(originalUid, null).UserId;
        var replace = originalUid.Trim().Length > 0 && boundUid != verified.UserId;
        var path = ReadUniqueCookieImportAuthPath(roster, account, platform);
        var stamp = File.GetLastWriteTimeUtc(path);

        var lines = new List<string>();
        var warning = false;
        if (replace)
        {
            warning = true;
            lines.Add($"⚠ 此账号当前绑定快手号 {originalUid.Trim()}，Cookie 属于 {verified.UserId}。导入后改绑为 {verified.UserId}，" +
                      "原登录态会被替换，已保存的登录账号和密码会清除。");
        }
        else if (boundUid.Length == 0)
            lines.Add($"将绑定快手号 {verified.Nickname}（{verified.UserId}）。");
        else
            lines.Add("将更新此账号的登录态。");

        if (!replace && KuaishouOperatorIdentity.UsableName(originalName, originalUid) && originalName.Trim() != verified.Nickname)
            lines.Add($"昵称将从「{originalName.Trim()}」更新为「{verified.Nickname}」。");

        var others = roster.Where(other => other.Id != account.Id && !other.KuaishouRemovedFromWorkspace &&
                KuaishouAccountEdition.TryGetPlatform(other.KuaishouAccountEdition, out _) &&
                BoundUid(other, platform) == verified.UserId)
            .Select(other => $"「{KuaishouAccountConfig.DisplayName(other)}」").ToArray();
        if (others.Length > 0)
        {
            warning = true;
            lines.Add($"⚠ 快手号 {verified.UserId} 也绑定在{string.Join("", others)}，导入后多个档案会使用同一个快手号。");
        }

        if (!typed)
        {
            warning = true;
            lines.Add($"⚠ 此账号未设置账号类型，Cookie 是{edition}。登录态按{edition}保存，请在「发布配置」中把账号类型设为{edition}。");
        }
        else if (accountPlatform != platform)
        {
            warning = true;
            var current = EditionLabel(accountPlatform);
            lines.Add($"⚠ Cookie 是{edition}，此账号是{current}。登录态按{edition}保存，请在「发布配置」中把账号类型改为{edition}，" +
                      $"否则上传仍使用{current}的登录态。");
        }

        switch (verified.Renewal)
        {
            case KuaishouCookieRenewal.Renewed:
                lines.Add("含 passToken，已验证可自动续期。");
                break;
            case KuaishouCookieRenewal.Rejected:
                warning = true;
                lines.Add("⚠ passToken 已被快手拒绝，导入后会话过期时无法自动续期，需要重新扫码。");
                break;
            case KuaishouCookieRenewal.Unverified:
                warning = true;
                lines.Add("⚠ 暂时无法验证 passToken，已一并保存，后台核验时会再尝试续期。");
                break;
            default:
                warning = true;
                lines.Add("⚠ Cookie 不含 passToken，会话过期后无法自动续期。可在浏览器开发者工具「应用 → Cookie → " +
                          "id.kuaishou.com」复制 passToken 的值，以「; passToken=值」接在 Cookie 末尾后重新验证。");
                break;
        }

        return new(string.Join(Environment.NewLine, lines), warning, async ct =>
        {
            if (Busy())
                throw new InvalidOperationException("该账号正在执行任务，请停止任务后再导入。");
            if (ReadUniqueCookieImportAuthPath(roster, account, platform) != path || File.GetLastWriteTimeUtc(path) != stamp)
                throw new InvalidOperationException("此账号的登录态已被其他操作更新，请重新验证后再导入。");
            await verified.SaveAsync(path, stamp, ct, job, originalUid, originalName, replace);
        });
    }

    private static string BoundUid(GlobalAccount account, PublishPlatform platform)
    {
        try
        {
            return KuaishouOperatorIdentity.FromConfiguration(
                KuaishouPersonalConfig.ReadPortableConfigSource(CookieImportJob(account, platform)).KuaishouId, null).UserId;
        }
        catch (InvalidOperationException)
        {
            return "";
        }
    }

    private static string EditionLabel(PublishPlatform platform) =>
        platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";

    private static PublishJob CookieImportJob(GlobalAccount account, PublishPlatform platform) => new()
    {
        AccountId = account.Id,
        AccountName = account.Name,
        Platform = platform,
        ConfigPath = ResolveGlobalConfigPath(account, platform),
    };

    private static string ReadCookieImportAuthPath(GlobalAccount account, PublishPlatform platform) =>
        KuaishouPersonalConfig.ReadAuthStatePath(CookieImportJob(account, platform));

    private string ReadUniqueCookieImportAuthPath(GlobalAccount account, PublishPlatform platform) =>
        ReadUniqueCookieImportAuthPath(_globalAccountStore.Accounts, account, platform);

    private static string ReadUniqueCookieImportAuthPath(IEnumerable<GlobalAccount> accounts, GlobalAccount account, PublishPlatform platform)
    {
        var path = Path.GetFullPath(ReadCookieImportAuthPath(account, platform));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var other in accounts)
        {
            if (other.Id == account.Id || !KuaishouAccountEdition.TryGetPlatform(other.KuaishouAccountEdition, out var otherPlatform))
                continue;
            if (string.Equals(path, Path.GetFullPath(ReadCookieImportAuthPath(other, otherPlatform)), comparison))
                throw new InvalidOperationException("多个账号共用同一个登录态路径，请先核对账号配置。");
        }
        return path;
    }
}
