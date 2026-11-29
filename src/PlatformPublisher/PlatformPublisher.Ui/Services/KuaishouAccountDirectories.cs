using PublishAccount = ChannelsPublisher.Core.Models.PublishAccount;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Archive;

namespace PlatformPublisher.Desktop.Services;

internal static class KuaishouAccountDirectories
{
    internal static string WorkRoot(PublishAccount? account, PublishPlatform platform)
    {
        if (account is null)
            return "";
        var editionRoot = IsEnterprise(platform)
            ? account.KuaishouEnterpriseWorkRootDirectory
            : account.KuaishouPersonalWorkRootDirectory;
        return string.IsNullOrWhiteSpace(editionRoot) ? account.WorkRootDirectory?.Trim() ?? "" : editionRoot.Trim();
    }

    internal static (string Workspace, string? Archive) SavedPaths(PublishAccount account, PublishPlatform platform) =>
        IsEnterprise(platform)
            ? (account.KuaishouEnterpriseWorkRootDirectory, account.KuaishouEnterpriseArchiveRootDirectory)
            : (account.KuaishouPersonalWorkRootDirectory, account.KuaishouPersonalArchiveRootDirectory);

    internal static void SetPaths(PublishAccount account, PublishPlatform platform, string workspace, string? archive)
    {
        if (IsEnterprise(platform))
        {
            account.KuaishouEnterpriseWorkRootDirectory = workspace;
            account.KuaishouEnterpriseArchiveRootDirectory = archive;
        }
        else
        {
            account.KuaishouPersonalWorkRootDirectory = workspace;
            account.KuaishouPersonalArchiveRootDirectory = archive;
        }
    }

    internal static string ArchiveSetting(PublishAccount? account, PublishPlatform platform, string? legacy)
    {
        var configured = account is null ? null : SavedPaths(account, platform).Archive;
        return (configured ?? (string.IsNullOrWhiteSpace(legacy) ? account?.ArchiveRootDirectory : legacy))?.Trim() ?? "";
    }

    internal static string ArchiveRoot(PublishAccount? account, PublishJob job, string? workspace)
    {
        var legacy = account is null || SavedPaths(account, job.Platform).Archive is null
            ? KuaishouPersonalConfig.ReadUploadCountSettings(job).ArchiveRoot : null;
        return ArchiveRoot(account, job.Platform, workspace, legacy);
    }

    internal static string ArchiveRoot(PublishAccount? account, PublishPlatform platform, string? workspace, string? legacy)
    {
        var configured = ArchiveSetting(account, platform, legacy);
        if (configured.Length == 0 && string.IsNullOrWhiteSpace(workspace))
            return "";
        return TikTokArchivedProjectService.ResolveArchiveRoot(
            Environment.ExpandEnvironmentVariables(workspace?.Trim() ?? ""),
            Environment.ExpandEnvironmentVariables(configured));
    }

    private static bool IsEnterprise(PublishPlatform platform) => platform == PublishPlatform.KuaishouEnterpriseRevenue;
}
