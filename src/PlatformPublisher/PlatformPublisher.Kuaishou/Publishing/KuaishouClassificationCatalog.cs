using System.Collections.Concurrent;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

internal static class KuaishouClassificationCatalog
{
    private const string TagListUrl = "https://kdj.kuaishou.com/rest/ad/miniSeries/product/pc/tagList";
    private static readonly ConcurrentDictionary<(string AccountId, PublishPlatform Platform), CacheEntry> Cache = new();

    private sealed record CacheEntry(string AuthPath, DateTime AuthTimestamp, DateTimeOffset Expires, KuaishouSeriesCatalog Catalog);

    internal static async Task<KuaishouSeriesCatalog> LoadForPreparationAsync(KuaishouPersonalConfig config, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (config.StorageAccountId, config.StoragePlatform);
        var path = config.SessionAuthStatePath;
        var stamp = File.GetLastWriteTimeUtc(path);
        if (key.StorageAccountId.Length > 0 && File.Exists(path) && Cache.TryGetValue(key, out var previous) &&
            previous.AuthPath == path && previous.AuthTimestamp == stamp && previous.Expires > DateTimeOffset.UtcNow)
            return previous.Catalog;

        using var session = KuaishouApiSession.Open(path);
        var catalog = await LoadAsync(session, ct);
        if (key.StorageAccountId.Length > 0)
            Cache[key] = new(path, stamp, DateTimeOffset.UtcNow.AddMinutes(5), catalog);
        return catalog;
    }

    internal static async Task<KuaishouSeriesCatalog> LoadAsync(IKuaishouKdjGateway gateway, CancellationToken ct)
    {
        var catalog = KuaishouSeriesCatalog.Parse(await gateway.PostJsonAsync(TagListUrl, "{}", ct));
        if (catalog.TagNames.Count == 0)
            throw new InvalidOperationException("快手接口未返回分类目录，请检查账号登录状态后重试。");
        return catalog;
    }
}
