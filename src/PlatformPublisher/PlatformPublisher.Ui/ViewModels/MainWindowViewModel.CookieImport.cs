using Avalonia.Controls;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;
using GlobalAccountStore = ChannelsPublisher.Core.Services.AccountStore;
using GlobalAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal async Task<GlobalAccount?> ShowKuaishouCookieImportAsync(Window owner)
    {
        GlobalAccount? imported = null;
        var confirmed = await KuaishouCookieImportDialog.ShowAsync(owner, verified =>
        {
            var plan = PrepareCookieImport(verified);
            return (plan.Message, async ct => { imported = await plan.Save(ct); });
        });
        return confirmed ? imported : null;
    }

    private (string Message, Func<CancellationToken, Task<GlobalAccount>> Save) PrepareCookieImport(KuaishouCookieImport.VerifiedAccount verified)
    {
        var match = FindCookieImportAccount(verified);
        if (match is null)
            return ("确认后将新建独立账号档案，保留已有档案和任务记录。", ct => SaveNewCookieAccountAsync(verified, ct));

        var path = ReadUniqueCookieImportAuthPath(match, verified.Platform);
        var lastWrite = File.GetLastWriteTimeUtc(path);
        return ($"确认后将更新账号「{match.Name}」的快手昵称和登录态。", async ct =>
        {
            if (FindCookieImportAccount(verified)?.Id != match.Id ||
                ReadUniqueCookieImportAuthPath(match, verified.Platform) != path)
                throw new InvalidOperationException("账号档案已变更，请重新验证。");
            if (IsKuaishouAccountRunning(KuaishouRunKey(match.Id, verified.Platform)))
                throw new InvalidOperationException("该账号正在执行任务，请稍后导入。");
            await verified.SaveAsync(path, lastWrite, ct, CookieImportJob(match, verified.Platform));
            KsSettleLogins.Invalidate(match.Id, KsSettleEdition(verified.Platform));
            StatusMessage = $"快手账号「{verified.Nickname}」登录态已更新。";
            return match;
        });
    }

    private GlobalAccount? FindCookieImportAccount(KuaishouCookieImport.VerifiedAccount verified) =>
        MatchCookieAccount(_globalAccountStore.Accounts, verified.Platform, verified.UserId, verified.Nickname,
            account => KuaishouPersonalConfig.ReadPortableConfigSource(CookieImportJob(account, verified.Platform)));

    internal static GlobalAccount? MatchCookieAccount(IEnumerable<GlobalAccount> accounts, PublishPlatform platform,
        string userId, string nickname, Func<GlobalAccount, KuaishouPersonalConfig> read)
    {
        GlobalAccount? exact = null;
        GlobalAccount? unbound = null;
        var sameNameCount = 0;
        foreach (var account in accounts)
        {
            if (account.KuaishouRemovedFromWorkspace ||
                !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var edition) ||
                edition != platform) continue;

            var config = read(account);
            if (long.TryParse(config.KuaishouId, out var id) &&
                id.ToString(System.Globalization.CultureInfo.InvariantCulture) == userId)
            {
                if (exact != null)
                    throw new InvalidOperationException("多个同类型档案已绑定该快手 ID，请先核对账号配置。");
                exact = account;
            }

            var name = string.IsNullOrWhiteSpace(config.KuaishouNickname) ? account.Name : config.KuaishouNickname;
            if (!string.Equals(name.Trim(), nickname, StringComparison.Ordinal)) continue;
            sameNameCount++;
            if (string.IsNullOrWhiteSpace(config.KuaishouId)) unbound = account;
        }
        // A nickname alone can only identify a single unbound profile.
        return exact ?? (sameNameCount == 1 ? unbound : null);
    }

    private async Task<GlobalAccount> SaveNewCookieAccountAsync(KuaishouCookieImport.VerifiedAccount verified, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FindCookieImportAccount(verified) is not null)
            throw new InvalidOperationException("此账号已添加，请重新验证。");

        var account = await CreateCookieAccountAsync(_globalAccountStore, verified, ct);
        KsSettleLogins.Invalidate(account.Id, KsSettleEdition(verified.Platform));
        StatusMessage = $"快手账号「{account.Name}」已导入。";
        return account;
    }

    internal static async Task<GlobalAccount> CreateCookieAccountAsync(GlobalAccountStore store,
        KuaishouCookieImport.VerifiedAccount verified, CancellationToken ct)
    {
        var name = verified.Nickname;
        if (store.Accounts.Any(item => item.Name == name))
            name += $"（{verified.UserId}）";
        var account = store.Add(name);
        var path = KuaishouPersonalConfig.DefaultConfigPath(account.Id, verified.Platform);
        try
        {
            var config = new KuaishouPersonalConfig
            {
                KuaishouId = verified.UserId,
                AdvertiserId = verified.UserId,
                KuaishouNickname = verified.Nickname,
                UploadPortal = KuaishouOperatorPortal.Native,
            };
            var authPath = ReadCookieImportAuthPath(account, verified.Platform);
            var lastWrite = File.GetLastWriteTimeUtc(authPath);
            if (File.Exists(authPath))
                throw new InvalidOperationException("新档案的登录态路径已存在，请重新验证后再导入。");
            await config.SaveAsync(path, ct);
            account.KuaishouAccountEdition = verified.Platform == PublishPlatform.KuaishouEnterpriseRevenue
                ? KuaishouAccountEdition.Enterprise : KuaishouAccountEdition.Personal;
            account.KuaishouPersonalConfigPath = account.KuaishouEnterpriseConfigPath = path;
            store.Update(account);
            await verified.SaveAsync(authPath, lastWrite, ct);
        }
        catch
        {
            store.Remove(account);
            throw;
        }
        return account;
    }

    private static PublishJob CookieImportJob(GlobalAccount account, PublishPlatform platform) => new()
    {
        AccountId = account.Id,
        AccountName = account.Name,
        Platform = platform,
        ConfigPath = ResolveGlobalConfigPath(account, platform),
    };

    private static string ReadCookieImportAuthPath(GlobalAccount account, PublishPlatform platform) =>
        KuaishouPersonalConfig.ReadAuthStatePath(CookieImportJob(account, platform));

    private string ReadUniqueCookieImportAuthPath(GlobalAccount account, PublishPlatform platform)
    {
        var path = Path.GetFullPath(ReadCookieImportAuthPath(account, platform));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var other in _globalAccountStore.Accounts)
        {
            if (other.Id == account.Id || !KuaishouAccountEdition.TryGetPlatform(other.KuaishouAccountEdition, out var otherPlatform))
                continue;
            if (string.Equals(path, Path.GetFullPath(ReadCookieImportAuthPath(other, otherPlatform)), comparison))
                throw new InvalidOperationException("多个账号共用同一个登录态路径，请先核对账号配置。");
        }
        return path;
    }
}
