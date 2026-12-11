using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using PublishAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    public IReadOnlyList<AnalyticsAccount> ListAnalyticsAccounts() => ListAnalyticsAccounts(_globalAccounts);

    internal static IReadOnlyList<AnalyticsAccount> ListAnalyticsAccounts(
        IEnumerable<PublishAccount> accounts, AccountJsonSettingStore? configStore = null) => accounts
        .Select(account =>
        {
            if (!KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform))
                return null;
            var configPath = platform == PublishPlatform.KuaishouEnterpriseRevenue
                ? FirstConfigured(account.KuaishouEnterpriseConfigPath, account.KuaishouPersonalConfigPath)
                : FirstConfigured(account.KuaishouPersonalConfigPath, account.KuaishouEnterpriseConfigPath);
            return new AnalyticsAccount(
                account.Id,
                platform,
                KuaishouAccountConfig.DisplayName(account, configStore),
                Path.GetDirectoryName(configPath) ?? string.Empty,
                configPath);
        })
        .OfType<AnalyticsAccount>()
        .ToArray();

    private static string FirstConfigured(string? preferred, string? fallback) =>
        string.IsNullOrWhiteSpace(preferred) ? fallback ?? string.Empty : preferred;
}
