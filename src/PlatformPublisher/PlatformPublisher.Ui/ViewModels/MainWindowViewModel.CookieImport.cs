using Avalonia.Controls;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;
using GlobalAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal Task<bool> ShowKuaishouCookieImportAsync(Window owner) =>
        KuaishouCookieImportDialog.ShowAsync(owner, PrepareCookieImport);

    private (string Message, Func<CancellationToken, Task> Save) PrepareCookieImport(KuaishouCookieImport.VerifiedAccount verified)
    {
        var match = FindCookieImportAccount(verified);
        if (match is null)
            return ("确认后将新建账号档案。", ct => SaveNewCookieAccountAsync(verified, ct));

        var path = ReadUniqueCookieImportAuthPath(match, verified.Platform);
        var lastWrite = File.GetLastWriteTimeUtc(path);
        return ($"确认后将更新账号「{match.Name}」的登录态。", async ct =>
        {
            if (FindCookieImportAccount(verified)?.Id != match.Id ||
                ReadUniqueCookieImportAuthPath(match, verified.Platform) != path)
                throw new InvalidOperationException("账号档案已变更，请重新验证。");
            if (IsKuaishouAccountRunning(KuaishouRunKey(match.Id, verified.Platform)))
                throw new InvalidOperationException("该账号正在执行任务，请稍后导入。");
            await verified.SaveAsync(path, lastWrite, ct, CookieImportJob(match, verified.Platform));
            KsSettleLogins.Invalidate(match.Id, KsSettleEdition(verified.Platform));
            StatusMessage = $"快手账号「{match.Name}」登录态已更新。";
        });
    }

    private GlobalAccount? FindCookieImportAccount(KuaishouCookieImport.VerifiedAccount verified)
    {
        var matches = _globalAccountStore.Accounts.Where(account =>
        {
            var job = CookieImportJob(account, verified.Platform);
            var configuredId = KuaishouPersonalConfig.ReadPortableConfigSource(job).KuaishouId;
            return long.TryParse(configuredId, out var id) && id.ToString(System.Globalization.CultureInfo.InvariantCulture) == verified.UserId;
        }).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("多个本地档案绑定了同一个快手用户 ID，请先核对账号配置。");
        var match = matches.SingleOrDefault();
        if (match is not null && (!KuaishouAccountEdition.TryGetPlatform(match.KuaishouAccountEdition, out var edition) ||
                                  edition != verified.Platform || match.KuaishouRemovedFromWorkspace))
            throw new InvalidOperationException("找到已绑定的档案，请先在账号管理核对分账类型和启用状态。");
        if (match is not null)
            return match;

        var sameName = _globalAccountStore.Accounts.Where(account =>
        {
            if (account.KuaishouRemovedFromWorkspace ||
                !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform) ||
                platform != verified.Platform)
                return false;
            var config = KuaishouPersonalConfig.ReadPortableConfigSource(CookieImportJob(account, platform));
            var nickname = string.IsNullOrWhiteSpace(config.KuaishouNickname) ? account.Name : config.KuaishouNickname;
            return string.Equals(nickname.Trim(), verified.Nickname, StringComparison.Ordinal);
        }).ToArray();
        if (sameName.Length > 1)
            throw new InvalidOperationException("多个同类型档案使用该昵称，请先核对账号，或在对应档案中登录。");
        var candidate = sameName.SingleOrDefault();
        if (candidate is not null && !string.IsNullOrWhiteSpace(
                KuaishouPersonalConfig.ReadPortableConfigSource(CookieImportJob(candidate, verified.Platform)).KuaishouId))
            throw new InvalidOperationException("同名档案已绑定其他快手账号，请核对账号。");
        return candidate;
    }

    private async Task SaveNewCookieAccountAsync(KuaishouCookieImport.VerifiedAccount verified, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FindCookieImportAccount(verified) is not null)
            throw new InvalidOperationException("此账号已添加，请重新验证。");

        var account = _globalAccountStore.Add(verified.Nickname);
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
            _globalAccountStore.Update(account);
            await verified.SaveAsync(authPath, lastWrite, ct);
        }
        catch
        {
            _globalAccountStore.Remove(account);
            throw;
        }
        UseGlobalAccounts(_globalAccountStore.Accounts.Where(item => !item.KuaishouRemovedFromWorkspace), _activeGlobalAccount);
        StatusMessage = $"快手账号「{account.Name}」已导入。";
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
