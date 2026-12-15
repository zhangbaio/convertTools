using System.Data.Common;
using System.Diagnostics;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using PublishAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Desktop.Services;

internal static class KuaishouAccountConfig
{
    internal static string DisplayName(PublishAccount account, AccountJsonSettingStore? store = null) =>
        SidebarIdentity(account, store).Name;

    internal static (string Name, string UserId) SidebarIdentity(PublishAccount account, AccountJsonSettingStore? store)
    {
        try
        {
            var config = KuaishouPersonalConfig.ReadPortableConfigSource(new PublishJob
            {
                AccountId = account.Id,
                ConfigPath = ResolvePath(account),
            }, store);
            var uid = config.KuaishouId?.Trim() ?? "";
            var display = KuaishouOperatorIdentity.UsableName(config.KuaishouNickname, uid)
                ? config.KuaishouNickname.Trim() : account.Name;
            return (display == uid && uid.Length > 0 ? "昵称待同步" : display, uid);
        }
        catch (Exception ex) when (ex is DbException or ArgumentException or IOException or
            InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"读取快手账号 {account.Id} 的昵称失败：{ex.Message}");
            return (account.Name, "");
        }
    }

    internal static string ResolvePath(PublishAccount account)
    {
        var personal = account.KuaishouPersonalConfigPath?.Trim();
        var enterprise = account.KuaishouEnterpriseConfigPath?.Trim();
        if (KuaishouPersonalConfig.IsForeignWindowsPath(personal)) personal = null;
        if (KuaishouPersonalConfig.IsForeignWindowsPath(enterprise)) enterprise = null;
        if (!string.IsNullOrWhiteSpace(personal) && File.Exists(personal)) return Path.GetFullPath(personal);
        if (!string.IsNullOrWhiteSpace(enterprise) && File.Exists(enterprise)) return Path.GetFullPath(enterprise);
        if (!string.IsNullOrWhiteSpace(personal)) return Path.GetFullPath(personal);
        if (!string.IsNullOrWhiteSpace(enterprise)) return Path.GetFullPath(enterprise);
        return string.Empty;
    }
}
