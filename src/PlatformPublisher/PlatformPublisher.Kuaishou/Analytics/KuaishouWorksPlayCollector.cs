using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Kuaishou.Analytics;

public sealed class KuaishouWorksPlayCollector
{
    public Task<IReadOnlyDictionary<DateOnly, long>> CollectAsync(
        AnalyticsAccount account, DateOnly start, DateOnly end, CancellationToken cancellationToken)
    {
        var job = new PublishJob
        {
            Platform = account.Platform,
            AccountId = account.Id,
            AccountName = account.Name,
            ProjectName = "数据统计",
            ProjectDirectory = string.IsNullOrWhiteSpace(account.SessionDirectory) ? Path.GetTempPath() : account.SessionDirectory,
            ConfigPath = account.ConfigPath,
        };
        var authStatePath = KuaishouPersonalConfig.ReadAuthStatePath(job);
        return KuaishouWorksPlayApi.CollectAsync(authStatePath, start, end, cancellationToken);
    }
}
