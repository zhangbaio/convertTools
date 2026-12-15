using Microsoft.Data.Sqlite;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Controls;
using TikTokPublisher.Ui.Views;

namespace TikTokPublisher.Core.Tests;

public class TikTokAccountAnalyticsTests
{
    [Theory]
    [InlineData(1_357_014d, "135.7万")]
    [InlineData(311_200d, "31.12万")]
    [InlineData(14_954d, "1.5万")]
    [InlineData(5_198d, "5,198")]
    [InlineData(0d, "0")]
    [InlineData(123_450_000d, "1.23亿")]
    public void Playback_hover_uses_dashboard_units_and_preserves_the_plot_value(double views, string formatted)
    {
        var point = AnalyticsChartPoint.ForPlayback("11-27", views, "2026-11-27");

        Assert.Equal($"2026-11-27  {formatted}", point.ToolTip);
        Assert.Equal(views, point.Value);
    }

    [Fact]
    public void Aggregated_playback_hover_uses_the_same_units_and_leaves_missing_data_empty()
    {
        var summary = AnalyticsDashboardSummary.Aggregate(
            [
                new("first", new("账号1", default, [new("11-27", 1_357_014, ""), new("11-28", double.NaN, "")])),
                new("second", new("账号2", default, [new("11-27", 311_200, ""), new("11-28", double.NaN, "")])),
            ],
            "全部账号");

        Assert.Equal(1_668_214d, summary.Points[0].Value);
        Assert.Equal("11-27  166.82万", summary.Points[0].ToolTip);
        Assert.Empty(summary.Points[1].ToolTip);
    }

    [Fact]
    public void First_sync_starts_at_the_platform_earliest_day_and_splits_60_day_windows()
    {
        var today = new DateOnly(2026, 10, 12);
        var start = TikTokAccountAnalyticsLogic.NextDailyStart(null, today);
        Assert.Equal(new DateOnly(2026, 3, 1), start);
        var windows = TikTokAccountAnalyticsLogic.Windows(start, today).ToList();
        Assert.Equal(4, windows.Count);
        Assert.Equal(new DateOnly(2026, 3, 1), windows[0].Start);
        Assert.Equal(windows[0].End.AddDays(1), windows[1].Start);
        Assert.Equal(today, windows[^1].End);
        Assert.True(windows.All(item => item.End.DayNumber - item.Start.DayNumber + 1 <= 60));
        Assert.Equal(windows, TikTokAccountAnalyticsLogic.DailySyncWindows([], today).ToList());
    }

    [Fact]
    public void Later_sync_refetches_the_latest_stored_day()
    {
        var today = new DateOnly(2026, 10, 12);
        var start = TikTokAccountAnalyticsLogic.NextDailyStart(new DateOnly(2026, 10, 8), today);
        Assert.Equal(new DateOnly(2026, 10, 8), start);
    }

    [Fact]
    public void Daily_parser_keeps_valid_views_and_fills_missing_days_inside_the_window()
    {
        const string json = """
            {"code":0,"data":{"latestEventDate":"2026-10-08","dailyRows":[
              {"eventDate":"2026-10-07","metrics":{"vv":"10","innerfeedVv":"8"}},
              {"eventDate":"2026-10-08","metrics":{"vv":"3","innerfeedVv":"2"}}
            ]}}
            """;
        var rows = TikTokAccountAnalyticsLogic.ParseDailyStats(json, new DateOnly(2026, 10, 6), new DateOnly(2026, 10, 8));
        Assert.Equal(3, rows.Count);
        Assert.Equal(0, rows[0].ValidViews);
        Assert.False(rows[0].HasValidViews);
        Assert.Equal(8, rows[1].ValidViews);
        Assert.True(rows[1].HasValidViews);
        Assert.Equal(2, rows[2].ValidViews);
    }

    [Fact]
    public void Monthly_chart_distinguishes_reported_zero_from_an_empty_month_and_shows_partial_coverage()
    {
        const string json = """
            {"code":0,"data":{"latestEventDate":"2027-01-03","dailyRows":[
              {"eventDate":"2026-11-29","metrics":{"innerfeedVv":"10"}},
              {"eventDate":"2026-11-30","metrics":{"innerfeedVv":"25"}},
              {"eventDate":"2026-12-01","metrics":{"vv":"10"}},
              {"eventDate":"2027-01-03","metrics":{"innerfeedVv":"0"}}
            ]}}
            """;
        var months = new[] { new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 1) };
        var rows = TikTokAccountAnalyticsLogic.ParseDailyStats(json, months[0], new DateOnly(2027, 1, 5));
        var points = TikTokAccountAnalyticsView.BuildMonthlyPoints(months, rows);

        Assert.Equal(new[] { "2026-11", "2026-12", "2027-01" }, points.Select(point => point.Label));
        Assert.Equal(35d, points[0].Value);
        Assert.Contains("截至 11-30", points[0].ToolTip);
        Assert.Contains("部分数据 · 2 天", points[0].ToolTip);
        Assert.True(double.IsNaN(points[1].Value));
        Assert.Empty(points[1].ToolTip);
        Assert.Equal(0d, points[2].Value);
        Assert.Contains("截至 01-03", points[2].ToolTip);
    }

    [Fact]
    public void Daily_sync_backfills_missing_history_and_also_rechecks_the_latest_window_without_overlap()
    {
        var today = new DateOnly(2026, 12, 1);
        var first = TikTokAccountAnalyticsLogic.EarliestDate;
        var gap = first.AddDays(5);
        var last = today.AddDays(-3);
        var rows = Enumerable.Range(0, last.DayNumber - first.DayNumber + 1)
            .Select(first.AddDays)
            .Select(date => new TikTokAccountDailyStat(date, 0, 0) { ValidViewsReported = date != gap })
            .ToArray();

        var windows = TikTokAccountAnalyticsLogic.DailySyncWindows(rows, today).ToArray();

        Assert.Equal(2, windows.Length);
        Assert.Equal((gap, gap), windows[0]);
        Assert.Equal((last, today), windows[1]);
        Assert.Equal((last, today), Assert.Single(TikTokAccountAnalyticsLogic.DailySyncWindows(
            rows.Select(row => row with { ValidViewsReported = true }).ToArray(), today)));
    }

    [Fact]
    public void Old_daily_cache_keeps_known_views_and_can_recover_an_unverified_zero_from_the_api()
    {
        var directory = Directory.CreateTempSubdirectory("tiktok-monthly-cache-");
        var path = Path.Combine(directory.FullName, "analytics.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE account_daily_stats (
                        account_id TEXT NOT NULL, event_date TEXT NOT NULL,
                        total_views INTEGER NOT NULL, valid_views INTEGER NOT NULL, fetched_at TEXT NOT NULL,
                        PRIMARY KEY (account_id, event_date)
                    );
                    INSERT INTO account_daily_stats VALUES
                        ('a', '2026-10-01', 10, 8, '2026-10-05T00:00:00Z'),
                        ('a', '2026-10-02', 0, 0, '2026-10-05T00:00:00Z');
                    """;
                cmd.ExecuteNonQuery();
            }
            var store = new TikTokAccountAnalyticsStore(path);
            var rows = store.ListDaily("a");
            Assert.Null(rows[0].ValidViewsReported);
            Assert.True(rows[0].HasValidViews);
            Assert.False(rows[1].HasValidViews);
            Assert.Equal(1, Assert.Single(TikTokAccountAnalyticsLogic.SumByMonth(rows)).CoveredDays);

            store.UpsertDaily("a",
            [
                new(rows[0].Date, 0, 0) { ValidViewsReported = false },
                new(rows[1].Date, 0, 0),
            ]);
            store.UpsertDaily("b", [new(rows[0].Date, 110, 100)]);
            var reopened = new TikTokAccountAnalyticsStore(path);
            var monthly = Assert.Single(TikTokAccountAnalyticsLogic.SumByMonth(reopened.ListDaily("a")));
            Assert.Equal(8, monthly.ValidViews);
            Assert.Equal(2, monthly.CoveredDays);
            Assert.Equal(rows[1].Date, monthly.LatestDate);
            Assert.Equal(100, Assert.Single(TikTokAccountAnalyticsLogic.SumByMonth(reopened.ListDaily("b"))).ValidViews);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void V2_daily_response_without_total_views_updates_valid_views_and_preserves_known_totals()
    {
        const string json = """
            {"code":0,"data":{"latestEventDate":"2026-12-02",
              "actualDateRangeStart":"2026-12-01","actualDateRangeEnd":"2026-12-02","dailyRows":[
                {"eventDate":"2026-12-01","metrics":{"innerfeedVv":"22"}},
                {"eventDate":"2026-12-02","metrics":{"innerfeedVv":"0"}}
              ]}}
            """;
        var start = new DateOnly(2026, 12, 1);
        var end = new DateOnly(2026, 12, 4);
        var directory = Directory.CreateTempSubdirectory("tiktok-v2-daily-");
        try
        {
            var store = new TikTokAccountAnalyticsStore(Path.Combine(directory.FullName, "analytics.db"));
            store.UpsertDaily("a", [new(start, 150, 18)]);
            store.UpsertDaily("a", TikTokAccountAnalyticsLogic.ParseDailyStats(json, start, end));
            var saved = store.ListDaily("a");
            Assert.Equal(2, saved.Count);
            Assert.Equal(150, saved[0].TotalViews);
            Assert.Equal(22, saved[0].ValidViews);
            Assert.True(saved[1].HasValidViews);
            Assert.Equal(0, saved[1].ValidViews);
            var report = TikTokPublisher.Ui.Services.TikTokDailyAnalyticsService.Parse(json, start, end);
            Assert.Equal(2, report.Rows.Count);
            Assert.Null(report.Rows[0].TotalViews);
            Assert.Equal(22, report.Rows[0].ValidViews);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Series_page_reads_cumulative_valid_views()
    {
        const string json = """
            {"code":0,"data":{"total":"2","contractBlocks":[{
              "contractID":"7658895079998198791",
              "aggregatedMetrics":{"innerfeedVv":"78966310","avgPlayDurationPerUser":"1818","favouriteCnt":"258161","commentCnt":"11709","likeCnt":"1803855"},
              "contractInfo":{"contractTitle":"农家致富路灵鸡助我改人生","publishTimeSec":"1752750000"}
            }]}}
            """;
        var parsed = TikTokAccountAnalyticsLogic.ParseSeriesPage(json, new DateOnly(2026, 10, 12));
        Assert.Equal(2, parsed.Total);
        Assert.Equal("农家致富路灵鸡助我改人生", parsed.Items[0].Title);
        Assert.Equal(78966310, parsed.Items[0].ValidViews);
        Assert.Equal(1818, parsed.Items[0].AverageWatchSeconds);
    }

    [Fact]
    public void Revenue_parser_reads_pending_amount_directly_from_account_summary()
    {
        const string json = """
            {"code":0,"data":{
              "enterprises":[{"name":"示例公司"}],
              "totalBalance":{
                "totalAmount":{"amount":"4047.74","currency":"USD"},
                "pendingSettlementAmount":{"amount":"416.56","currency":"USD"},
                "paymentProcessingAmount":{"amount":0,"currency":"USD"},
                "paidAmount":{"amount":"3631.18","currency":"USD"}
              }}}
            """;
        var revenue = TikTokAccountAnalyticsLogic.ParseRevenue(json);
        Assert.Equal("4047.74", revenue.TotalAmount);
        Assert.Equal("416.56", revenue.PendingAmount);
        Assert.Equal("0", revenue.PayingAmount);
        Assert.Equal("3631.18", revenue.CompletedAmount);
        Assert.Equal("示例公司", revenue.CompanyName);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(",\"pendingSettlementAmount\":null", null)]
    [InlineData(",\"pendingSettlementAmount\":{\"amount\":\"N/A\"}", null)]
    [InlineData(",\"pendingSettlementAmount\":{\"amount\":\"0.00\"}", "0.00")]
    public void Revenue_parser_distinguishes_missing_or_invalid_pending_amount_from_reported_zero(
        string pending, string? expected)
    {
        var response = $$"""
            {"code":0,"data":{"totalBalance":{"totalAmount":10,"paymentProcessingAmount":0,"paidAmount":10{{pending}} } } }
            """;

        if (expected is null)
            Assert.Contains("pendingSettlementAmount",
                Assert.Throws<InvalidOperationException>(() => TikTokAccountAnalyticsLogic.ParseRevenue(response)).Message);
        else
            Assert.Equal(expected, TikTokAccountAnalyticsLogic.ParseRevenue(response).PendingAmount);
    }

    [Fact]
    public void Growth_uses_the_whole_gap_when_a_day_was_not_snapshotted()
    {
        var snapshots = new[]
        {
            Snapshot("1", new DateOnly(2026, 10, 10), 100),
            Snapshot("1", new DateOnly(2026, 10, 12), 160),
        };
        var growth = TikTokAccountAnalyticsLogic.BuildGrowth(snapshots);
        Assert.Single(growth);
        Assert.Equal(60, growth[0].Growth);
        Assert.Equal(2, growth[0].SpanDays);
    }

    [Fact]
    public void Store_replaces_the_same_day_and_reports_the_latest_date()
    {
        var path = Path.Combine(Path.GetTempPath(), "tiktok-analytics-tests", Guid.NewGuid().ToString("N") + ".db");
        var store = new TikTokAccountAnalyticsStore(path);
        store.UpsertDaily("acct", [new TikTokAccountDailyStat(new DateOnly(2026, 10, 8), 10, 8)]);
        store.UpsertDaily("acct", [new TikTokAccountDailyStat(new DateOnly(2026, 10, 8), 12, 9)]);
        Assert.Equal(new DateOnly(2026, 10, 8), store.LatestDailyDate("acct"));
        Assert.Equal(9, store.ListDaily("acct").Single().ValidViews);
    }

    [Fact]
    public void Listing_date_is_unknown_on_the_first_day_and_set_when_a_series_appears_later()
    {
        var path = Path.Combine(Path.GetTempPath(), "tiktok-analytics-tests", Guid.NewGuid().ToString("N") + ".db");
        var store = new TikTokAccountAnalyticsStore(path);
        var first = new DateOnly(2026, 10, 11);
        var second = new DateOnly(2026, 10, 12);
        store.UpsertSeries("acct", [Snapshot("old", first, 10)]);
        store.UpsertSeries("acct", [Snapshot("old", second, 12), Snapshot("new", second, 3)]);

        var rows = store.ListLatestSeriesListing("acct").ToDictionary(item => item.Latest.SeriesId);
        Assert.Null(rows["old"].ListedOn);
        Assert.Equal(second, rows["new"].ListedOn);

        Assert.Equal((2, 0), store.GetListingCounts("acct", first));
        Assert.Equal((2, 1), store.GetListingCounts("acct", second));
    }

    [Fact]
    public void Series_identity_prefers_excel_over_archive_and_queue()
    {
        var index = TikTokSeriesIdentityIndex.Merge(
            [("新剧A", new TikTokSeriesIdentity("原剧Excel", "80", "2026-07-01 10:00"))],
            [("新剧A", new TikTokSeriesIdentity("原剧归档", "70", "2026-06-01")), ("新剧B", new TikTokSeriesIdentity("只有归档", "12", ""))],
            [("新剧B", new TikTokSeriesIdentity("队列名", "9", "2026-05-01")), ("新剧C", new TikTokSeriesIdentity("队列独有", "3", "2026-04-01"))]);

        Assert.Equal("原剧Excel", index.Find("新剧A").OriginalTitle);
        Assert.Equal("80", index.Find("新剧A").EpisodeCount);

        var repaired = TikTokSeriesIdentityIndex.Merge(
            [("已归档", new TikTokSeriesIdentity("原剧", "1", "2026-07-01"))],
            [("已归档", new TikTokSeriesIdentity("原剧", "53", ""))],
            []);
        Assert.Equal("53", repaired.Find("已归档").EpisodeCount);
        Assert.Equal("只有归档", index.Find("新剧B").OriginalTitle);
        Assert.Equal("队列独有", index.Find("新 剧C").OriginalTitle);
        Assert.Equal("", index.Find("没有").OriginalTitle);
    }

    private static TikTokSeriesSnapshot Snapshot(string id, DateOnly date, long views) =>
        new(id, "剧", date, null, views, 0, 0, 0, 0);
}
