using System.Text.Json;
using Microsoft.Data.Sqlite;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class TikTokSeriesCatalogTests : IDisposable
{
    private static readonly DateTimeOffset BeijingMidnight = new(2026, 11, 30, 0, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateOnly Day = new(2026, 11, 30);
    private static readonly long Start = BeijingMidnight.ToUnixTimeSeconds();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tiktok-catalog-");

    [Fact]
    public async Task Complete_catalog_counts_both_Beijing_day_boundaries_and_ignores_playback_snapshots()
    {
        var store = NewStore();
        store.UpsertSeries("acct", [new TikTokSeriesSnapshot("legacy", "old", Day, Day, 0, 0, 0, 0, 0)]);
        var pages = new[]
        {
            Page(1, 5, true, new("1", 72, Start - 1), new("2", 72, Start), new("3", 53, Start)),
            Page(2, 5, false, new("3", 53, Start), new("4", 72, Start + 86399), new("5", 72, Start + 86400)),
        };
        var seen = new List<int>();
        var result = await TikTokSeriesCatalogSyncService.SyncAsync(
            "acct", TikTokApiSites.Domestic, store, (page, _) =>
            {
                seen.Add(page);
                return Task.FromResult(pages[page - 1]);
            }, CancellationToken.None, new FixedClock(BeijingMidnight.AddHours(1)));

        Assert.Equal(new[] { 1, 2 }, seen);
        Assert.Equal(5, result);
        Assert.Equal(1, store.GetListingCounts("acct", Day).Listed);
        Assert.Equal(new TikTokSeriesCatalogSummary(4, 2, BeijingMidnight.AddHours(1)),
            store.GetCatalogSummary("acct", TikTokApiSites.Domestic, Day));
        Assert.Null(store.GetCatalogSummary("acct", TikTokApiSites.International, Day));
        Assert.Null(store.GetCatalogSummary("another-account", TikTokApiSites.Domestic, Day));
        Assert.Equal(Day.AddDays(-1), TikTokSeriesCatalogSyncService.BeijingDate(BeijingMidnight.AddSeconds(-1).ToUniversalTime()));
        Assert.Equal(Day, TikTokSeriesCatalogSyncService.BeijingDate(BeijingMidnight.ToUniversalTime()));
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("missing_items")]
    [InlineData("changed_total")]
    [InlineData("changed_duplicate")]
    [InlineData("wrong_page")]
    public async Task Failed_page_preserves_the_previous_counts_and_sync_time(string error)
    {
        var store = NewStore();
        await SeedAsync(store);
        var saved = store.GetCatalogSummary("acct", TikTokApiSites.Domestic, Day);

        async Task LoadAsync()
        {
            await TikTokSeriesCatalogSyncService.SyncAsync(
                "acct", TikTokApiSites.Domestic, store, (page, _) => Task.FromResult(page == 1
                    ? Page(1, 3, true, new TikTokSeriesCatalogEntry("1", 72, Start))
                    : error switch
                    {
                        "transport" => throw new HttpRequestException("network unavailable"),
                        "missing_items" => Page(2, 3, false, new TikTokSeriesCatalogEntry("2", 72, Start)),
                        "changed_total" => Page(2, 2, false, new TikTokSeriesCatalogEntry("2", 72, Start)),
                        "changed_duplicate" => Page(2, 3, true, new TikTokSeriesCatalogEntry("1", 53, Start)),
                        "wrong_page" => Page(1, 3, false, new TikTokSeriesCatalogEntry("2", 72, Start)),
                        _ => throw new ArgumentException("Unknown scenario"),
                    }), CancellationToken.None, new FixedClock(BeijingMidnight.AddHours(2)));
        }

        var failure = await Record.ExceptionAsync(LoadAsync);
        Assert.True(failure is InvalidOperationException or HttpRequestException);
        Assert.Equal(saved, store.GetCatalogSummary("acct", TikTokApiSites.Domestic, Day));
    }

    [Fact]
    public async Task Cancelled_fetch_leaves_the_old_catalog()
    {
        var store = NewStore();
        await SeedAsync(store);
        var saved = store.GetCatalogSummary("acct", TikTokApiSites.Domestic, Day);
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TikTokSeriesCatalogSyncService.SyncAsync(
            "acct", TikTokApiSites.Domestic, store, (page, _) =>
            {
                if (page == 2)
                    cancel.Cancel();
                return Task.FromResult(Page(page, 2, page == 1, new TikTokSeriesCatalogEntry(page.ToString(), 72, Start)));
            }, cancel.Token, new FixedClock(BeijingMidnight.AddHours(2))));

        Assert.Equal(saved, store.GetCatalogSummary("acct", TikTokApiSites.Domestic, Day));
    }

    [Fact]
    public async Task A_complete_empty_catalog_is_a_real_zero_and_is_not_overwritten_by_an_older_request()
    {
        var store = NewStore();
        await SeedAsync(store);
        var newer = BeijingMidnight.AddHours(2);
        await TikTokSeriesCatalogSyncService.SyncAsync(
            "acct", TikTokApiSites.Domestic, store, (_, _) => Task.FromResult(Page(1, 0, false)),
            CancellationToken.None, new FixedClock(newer));
        await SeedAsync(store);

        Assert.Equal(new TikTokSeriesCatalogSummary(0, 0, newer), store.GetCatalogSummary("acct", TikTokApiSites.Domestic, Day));
    }

    private static Task<int> SeedAsync(TikTokAccountAnalyticsStore store) =>
        TikTokSeriesCatalogSyncService.SyncAsync("acct", TikTokApiSites.Domestic, store,
            (_, _) => Task.FromResult(Page(1, 1, false, new TikTokSeriesCatalogEntry("original", 72, Start))),
            CancellationToken.None, new FixedClock(BeijingMidnight.AddHours(1)));

    private TikTokAccountAnalyticsStore NewStore() => new(Path.Combine(_directory.FullName, "analytics.db"));

    private static string Page(int pageIndex, int total, bool hasMore, params TikTokSeriesCatalogEntry[] entries) =>
        JsonSerializer.Serialize(new
        {
            code = 0,
            data = new
            {
                pageIndex,
                total,
                hasMore,
                list = entries.Select(entry => new
                {
                    info = new { contractId = entry.SeriesId, publishTime = entry.PublishTime?.ToString() },
                    presentationStatus = new { status = entry.Status },
                }),
            },
        });

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }
}
