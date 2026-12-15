using System.Text.Json;
using Microsoft.Data.Sqlite;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Services;

public static class TikTokAccountAnalyticsSyncService
{
    public static async Task SyncRevenueAsync(
        TikTokAccountProfile account,
        TikTokAccountAnalyticsStore store,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var site = TikTokApiSites.Normalize(account.TiktokApiSite);
        var host = new Uri(TikTokApiSites.Origin(site)).Host;
        var (cookie, proxy) = ReadConnection(account, account.DisplayName, host);
        var client = new TikTokAccountAnalyticsClient();
        try
        {
            var json = await client.GetRevenueAsync(site, cookie, proxy, ct).ConfigureAwait(false);
            var revenue = TikTokAccountAnalyticsLogic.ParseRevenue(json);
            store.UpsertRevenue(account.Id, revenue, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("收益接口请求超时。", ex);
        }
    }

    public static async Task SyncPlaybackAndCatalogAsync(
        TikTokAccountProfile account,
        TikTokAccountAnalyticsStore store,
        Action<string>? log,
        CancellationToken ct,
        Action? catalogUpdated = null)
    {
        var name = string.IsNullOrWhiteSpace(account.DisplayName) ? account.Id : account.DisplayName;
        var mode = TikTokUploadChannels.IsApi(account.TiktokUploadStrategy) ? " 接口统计 ·" : "";
        var prefix = $"[{name}]{mode}";
        var failures = new List<string>();
        log?.Invoke($"{prefix} 正在拉取原剧管理上架数据");
        try
        {
            var count = await TikTokSeriesCatalogSyncService.SyncAsync(account, store, ct).ConfigureAwait(false);
            log?.Invoke($"{prefix} 已核对原剧管理共 {count} 部，更新上架统计");
            catalogUpdated?.Invoke();
        }
        catch (Exception ex) when (IsRequestFailure(ex, ct) || ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            failures.Add($"[{name}] 上架数据更新失败，已保留原缓存：{DescribeFailure(ex)}");
        }

        try
        {
            await SyncPlaybackAsync(account, store, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRequestFailure(ex, ct) || ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            failures.Add(DescribeFailure(ex));
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join("；", failures));
    }

    public static async Task SyncPlaybackAsync(
        TikTokAccountProfile account, TikTokAccountAnalyticsStore store, Action<string>? log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var name = string.IsNullOrWhiteSpace(account.DisplayName) ? account.Id : account.DisplayName;
        var prefix = $"[{name}] 接口统计 ·";
        var client = new TikTokAccountAnalyticsClient();
        var failures = new List<string>();
        var (cookie, proxy) = ReadConnection(account, name);
        var today = TikTokSeriesCatalogSyncService.BeijingDate(DateTimeOffset.UtcNow);
        foreach (var (windowStart, windowEnd) in
                 TikTokAccountAnalyticsLogic.DailySyncWindows(store.ListDaily(account.Id), today))
        {
            ct.ThrowIfCancellationRequested();
            log?.Invoke($"{prefix} 正在拉取 {windowStart:yyyy-MM-dd} 至 {windowEnd:yyyy-MM-dd} 的每日播放");
            try
            {
                var json = await client.PostDailyStatsAsync(cookie, proxy, windowStart, windowEnd, ct).ConfigureAwait(false);
                store.UpsertDaily(account.Id, TikTokAccountAnalyticsLogic.ParseDailyStats(json, windowStart, windowEnd), ct);
            }
            catch (Exception ex) when (IsRequestFailure(ex, ct))
            {
                failures.Add($"{windowStart:yyyy-MM-dd} 至 {windowEnd:yyyy-MM-dd} 的每日播放：{DescribeFailure(ex)}");
            }
        }

        log?.Invoke($"{prefix} 正在拉取剧集明细");
        var series = new List<TikTokSeriesSnapshot>();
        var seenSeries = new HashSet<string>(StringComparer.Ordinal);
        long total = long.MaxValue;
        const int pageSize = 50;
        try
        {
            for (var page = 1; series.Count < total && page <= 80; page++)
            {
                ct.ThrowIfCancellationRequested();
                var json = await client.PostSeriesPageAsync(cookie, proxy, page, pageSize, ct).ConfigureAwait(false);
                var parsed = TikTokAccountAnalyticsLogic.ParseSeriesPage(json, today);
                if (page > 1 && parsed.Total != total)
                    throw new InvalidOperationException("分页期间接口返回的剧集总数发生变化。");
                total = parsed.Total;
                var added = 0;
                foreach (var item in parsed.Items)
                {
                    if (!seenSeries.Add(item.SeriesId))
                        continue;
                    series.Add(item);
                    added++;
                }

                if (added == 0)
                    break;
            }
            if (series.Count != total)
                throw new InvalidOperationException($"已获取 {series.Count} 条，接口报告共 {total} 条。");

            ct.ThrowIfCancellationRequested();
            if (series.Count > 0)
                store.UpsertSeries(account.Id, series);
            log?.Invoke($"{prefix} 已拉取 {series.Count} 条剧集明细");
        }
        catch (Exception ex) when (IsRequestFailure(ex, ct))
        {
            failures.Add($"剧集明细更新不完整：{DescribeFailure(ex)}");
        }

        if (failures.Count > 0)
            throw new InvalidOperationException($"[{name}] " + string.Join("；", failures));
    }

    internal static (string Cookie, TikTokProxyHelper.ProxyConfig? Proxy) ReadConnection(
        TikTokAccountProfile account, string name, string? host = null)
    {
        var authPath = EmbeddedBrowserLoginHelper.ResolveAuthPath(account);
        if (string.IsNullOrWhiteSpace(authPath) || !File.Exists(authPath))
            throw new InvalidOperationException($"[{name}] 还没有登录态，请先在浏览器页登录这个账号。");

        host ??= new Uri(TikTokApiSites.Origin(account.TiktokApiSite)).Host;
        var cookie = TikTokAccountAnalyticsClient.ReadCookieHeader(authPath, host);
        if (string.IsNullOrWhiteSpace(cookie))
            throw new InvalidOperationException($"[{name}] 登录态里没有可用的 Cookie，请重新登录。");

        return (cookie, TikTokProxyHelper.BuildFromAccount(account));
    }

    private static bool IsRequestFailure(Exception exception, CancellationToken ct) =>
        exception is InvalidOperationException or HttpRequestException or JsonException
        || (exception is OperationCanceledException && !ct.IsCancellationRequested);

    private static string DescribeFailure(Exception exception) =>
        exception is OperationCanceledException ? "接口请求超时。" : exception.Message;
}
