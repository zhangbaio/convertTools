using System.Globalization;
using System.Text.Json;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

/// <summary>Syncs the authoritative original-series catalog independently of playback reporting.</summary>
public static class TikTokSeriesCatalogSyncService
{
    public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    internal const int PublishedStatus = 72;
    private const int PageSize = 50;
    private const long MaxUnixSeconds = 253402300799;

    public static DateOnly BeijingDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(instant.ToOffset(BeijingOffset).DateTime);

    public static Task<int> SyncAsync(TikTokAccountProfile account, TikTokAccountAnalyticsStore store, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var site = TikTokApiSites.Normalize(account.TiktokApiSite);
        var host = new Uri(TikTokApiSites.Origin(site)).Host;
        var path = Environment.ExpandEnvironmentVariables((account.TiktokStorageStatePath ?? "").Trim());
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new InvalidOperationException("还没有登录态，请先在浏览器页登录这个账号。");
        var cookie = TikTokAccountAnalyticsClient.ReadCookieHeader(path, host);
        if (string.IsNullOrWhiteSpace(cookie))
            throw new InvalidOperationException("原剧管理站点缺少登录态，请重新登录。");

        var client = new TikTokAccountAnalyticsClient();
        var proxy = TikTokProxyHelper.BuildFromAccount(account);
        return SyncAsync(account.Id, site, store,
            (page, token) => client.PostCatalogPageAsync(site, cookie, proxy, page, PageSize, token), ct);
    }

    internal static async Task<int> SyncAsync(
        string accountId, string site, TikTokAccountAnalyticsStore store,
        Func<int, CancellationToken, Task<string>> getPage, CancellationToken ct, TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var requestedAt = clock.GetUtcNow();
        var entries = new Dictionary<string, TikTokSeriesCatalogEntry>(StringComparer.Ordinal);
        int? total = null;
        for (var page = 1; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            var content = await getPage(page, ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(content);
            var data = ReadPage(document.RootElement, page, out var pageTotal, out var hasMore);
            if (total is not null && pageTotal != total)
                throw new InvalidOperationException("分页期间原剧管理接口的剧集总数发生变化。");
            total = pageTotal;

            var before = entries.Count;
            foreach (var row in data.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var item = ReadEntry(row);
                if (!entries.TryAdd(item.SeriesId, item) && entries[item.SeriesId] != item)
                    throw new InvalidOperationException("分页期间同一剧集的上架信息发生变化。");
            }

            if (!hasMore && entries.Count == total)
                break;
            if (!hasMore || entries.Count == before || entries.Count >= total)
                throw new InvalidOperationException($"原剧管理列表未完整返回，已获取 {entries.Count}/{total} 条。");
        }

        store.ReplaceSeriesCatalog(accountId, site, entries.Values, requestedAt, clock.GetUtcNow(), ct);
        return entries.Count;
    }

    private static JsonElement ReadPage(JsonElement root, int page, out int total, out bool hasMore)
    {
        if (!TryReadInteger(Property(root, "code"), out var code) || code != 0)
            throw new InvalidOperationException("原剧管理接口未返回成功结果。");
        var data = Property(root, "data");
        var rows = Property(data, "list");
        var more = Property(data, "hasMore");
        if (rows.ValueKind != JsonValueKind.Array || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !TryReadInteger(Property(data, "total"), out var count) || count is < 0 or > int.MaxValue ||
            !TryReadInteger(Property(data, "pageIndex"), out var actualPage) || actualPage != page)
            throw new InvalidOperationException("原剧管理接口的分页信息无效。");

        total = (int)count;
        hasMore = more.GetBoolean();
        return rows;
    }

    private static TikTokSeriesCatalogEntry ReadEntry(JsonElement row)
    {
        var info = Property(row, "info");
        var contractId = Property(info, "contractId");
        var seriesId = contractId.ValueKind switch
        {
            JsonValueKind.String => contractId.GetString()?.Trim(),
            JsonValueKind.Number => contractId.GetRawText(),
            _ => null,
        };
        var presentation = Property(row, "presentationStatus");
        if (string.IsNullOrWhiteSpace(seriesId) ||
            !TryReadInteger(Property(presentation, "status"), out var status) || status is < 0 or > int.MaxValue)
            throw new InvalidOperationException("原剧管理接口缺少剧集 ID 或发布状态。");

        var value = Property(info, "publishTime");
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return new(seriesId, (int)status, null);
        if (!TryReadInteger(value, out var time) || time is < 0 or > MaxUnixSeconds)
            throw new InvalidOperationException("原剧管理接口的发布时间无效。");
        return new(seriesId, (int)status, time > 0 ? time : null);
    }

    private static JsonElement Property(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;

    private static bool TryReadInteger(JsonElement value, out long number) =>
        value.ValueKind == JsonValueKind.Number
            ? value.TryGetInt64(out number)
            : long.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : null,
                NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
}
