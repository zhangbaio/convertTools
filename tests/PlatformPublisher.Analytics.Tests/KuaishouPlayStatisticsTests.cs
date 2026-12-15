using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Analytics.Services;
using PlatformPublisher.Analytics.Storage;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Analytics;
using Xunit;

namespace PlatformPublisher.Analytics.Tests;

public sealed class KuaishouPlayStatisticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kuaishou-play-" + Guid.NewGuid().ToString("N"));
    private static readonly DateOnly Today = new(2026, 11, 1);

    [Fact]
    public void WindowIsThirtyDaysEndingYesterday()
    {
        var dates = KuaishouPlayWindow.Dates(Today);
        Assert.Equal(30, dates.Count);
        Assert.Equal(new DateOnly(2026, 10, 2), dates[0]);
        Assert.Equal(new DateOnly(2026, 10, 31), dates[^1]);
        var visible = KuaishouPlayWindow.Visible(Today, 7);
        Assert.Equal(new DateOnly(2026, 10, 25), visible[0]);
        Assert.Equal(new DateOnly(2026, 10, 31), visible[^1]);
    }

    [Theory]
    [InlineData(2027, 1, 1, 2026, 12, 31)]
    [InlineData(2024, 3, 1, 2024, 2, 29)]
    [InlineData(2026, 3, 1, 2026, 2, 28)]
    [InlineData(2026, 12, 11, 2026, 11, 30)]
    public void PreviousMonthUsesCalendarBoundaries(int year, int month, int day, int previousYear, int previousMonth, int days)
    {
        var today = new DateOnly(year, month, day);
        Assert.Equal((new DateOnly(previousYear, previousMonth, 1), new DateOnly(previousYear, previousMonth, days)),
            KuaishouPlayWindow.PreviousMonth(today));
    }

    [Fact]
    public void CollectionBackfillsMissingMonthDaysAndRequestsAtMostThirtyDaysAtOnce()
    {
        var today = new DateOnly(2026, 12, 11);
        var saved = KuaishouPlayWindow.Dates(today);
        var missing = KuaishouPlayWindow.CollectionRanges(today, saved, 10, refreshRollingWindow: false);
        Assert.Equal((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 10)), Assert.Single(missing));

        var ranges = KuaishouPlayWindow.CollectionRanges(new DateOnly(2027, 1, 31), [], 10, refreshRollingWindow: true);
        Assert.Equal(3, ranges.Count);
        Assert.Equal((new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 30)), ranges[0]);
        Assert.Equal(new DateOnly(2026, 12, 1), ranges[^1].Start);
        Assert.All(ranges, range => Assert.InRange(range.End.DayNumber - range.Start.DayNumber + 1, 1, 30));
        Assert.Equal(61, ranges.Sum(range => range.End.DayNumber - range.Start.DayNumber + 1));
    }

    [Fact]
    public void StoreRefreshesReturnedDaysAndKeepsMissingDaysAndEditionsSeparate()
    {
        var repository = Repository();
        var personal = Account(PublishPlatform.KuaishouPersonalRevenue);
        var enterprise = Account(PublishPlatform.KuaishouEnterpriseRevenue);
        repository.UpsertDaily(Record(personal, new DateOnly(2026, 9, 1), 9));
        repository.UpsertDaily(Record(enterprise, new DateOnly(2026, 9, 1), 8));
        repository.UpsertDaily(Record(personal, new DateOnly(2026, 10, 2), 5));
        repository.UpsertDaily(Record(personal, new DateOnly(2026, 10, 3), 6));
        repository.UpsertDaily(Record(personal, new DateOnly(2026, 10, 31), 1));

        var written = KuaishouPlayStore.Save(repository, personal, new Dictionary<DateOnly, long>
        {
            [new DateOnly(2026, 9, 30)] = 99,
            [new DateOnly(2026, 10, 1)] = 4,
            [new DateOnly(2026, 10, 2)] = 9,
            [new DateOnly(2026, 10, 31)] = 12,
            [new DateOnly(2026, 10, 30)] = 0,
        }, Today);

        Assert.Equal(4, written);
        var personalRows = repository.ListDaily(new DateOnly(2026, 9, 1), Today).Where(row => row.Platform == personal.Platform).ToArray();
        Assert.All(personalRows, row => Assert.True(row.MetricDate >= new DateOnly(2026, 10, 1)));
        Assert.Equal(4, personalRows.Single(row => row.MetricDate == new DateOnly(2026, 10, 1)).SeriesViewsTotal);
        Assert.Equal(9, personalRows.Single(row => row.MetricDate == new DateOnly(2026, 10, 2)).SeriesViewsTotal);
        Assert.Equal(6, personalRows.Single(row => row.MetricDate == new DateOnly(2026, 10, 3)).SeriesViewsTotal);
        Assert.Equal(12, personalRows.Single(row => row.MetricDate == new DateOnly(2026, 10, 31)).SeriesViewsTotal);
        Assert.Equal(0, personalRows.Single(row => row.MetricDate == new DateOnly(2026, 10, 30)).SeriesViewsTotal);
        Assert.Equal(8, repository.ListDaily(new DateOnly(2026, 9, 1), Today).Single(row => row.Platform == enterprise.Platform).SeriesViewsTotal);
    }

    [Fact]
    public void BoardSplitsPersonalAndEnterpriseAndLeavesGapsEmpty()
    {
        var personal = Account(PublishPlatform.KuaishouPersonalRevenue, "薄荷剧场");
        var enterprise = Account(PublishPlatform.KuaishouEnterpriseRevenue, "薄荷剧场");
        var records = new[]
        {
            Record(personal, new DateOnly(2026, 10, 30), 5),
            Record(personal, new DateOnly(2026, 10, 31), 10),
        };
        var board = KuaishouPlayBoard.Build([personal, enterprise], records, Today, 7, null);
        var personalCard = Assert.Single(board.Cards, card => card.Edition == "个人");
        var enterpriseCard = Assert.Single(board.Cards, card => card.Edition == "企业");
        Assert.Equal("15", personalCard.TotalText);
        Assert.Equal("已出 2/31 天", personalCard.CoverageText);
        Assert.Equal("10", personalCard.LatestText);
        Assert.Equal("暂无数据", enterpriseCard.TotalText);
        Assert.Empty(enterpriseCard.CoverageText);
        Assert.Equal("未出数", enterpriseCard.LatestText);
        Assert.Equal(2, board.Series.Count);
        Assert.Equal(7, board.Series[0].Points.Count);
        Assert.Equal(10, board.Series[0].Points[^1].Views);
        Assert.Null(board.Series[0].Points[0].Views);
        Assert.All(board.Series[1].Points, point => Assert.Null(point.Views));

        var selected = KuaishouPlayBoard.Build([personal, enterprise], records, Today, 30, KuaishouPlayBoard.Key(enterprise));
        Assert.Equal(2, selected.Cards.Count);
        Assert.Equal(KuaishouPlayBoard.Key(enterprise), Assert.Single(selected.Series).Key);
    }

    [Fact]
    public void MonthTotalsIncludeZeroDaysAndKeepLatestDayAndChartOnTheirOwnRange()
    {
        var today = new DateOnly(2026, 12, 11);
        var account = Account(PublishPlatform.KuaishouPersonalRevenue);
        var nov1 = new DateOnly(2026, 11, 1);
        var nov30 = new DateOnly(2026, 11, 30);
        var dec10 = new DateOnly(2026, 12, 10);
        var records = Enumerable.Range(0, 30).Select(offset =>
            Record(account, nov1.AddDays(offset), offset == 0 ? 10 : 0))
            .Append(Record(account, dec10, 50))
            .Append(Record(account, nov1.AddDays(-1), 99))
            .ToArray();

        var board = KuaishouPlayBoard.Build([account], records, today, 30, null);
        var card = Assert.Single(board.Cards);
        Assert.Equal("10", card.TotalText);
        Assert.Equal(10, card.MonthViews);
        Assert.True(card.HasCompleteMonth);
        Assert.Empty(card.CoverageText);
        Assert.Equal("50", card.LatestText);
        var points = Assert.Single(board.Series).Points;
        Assert.Equal(new DateOnly(2026, 11, 11), points[0].Date);
        Assert.Equal(0, points.Single(point => point.Date == nov30).Views);
        Assert.Equal(50, points[^1].Views);

        var partial = KuaishouPlayBoard.Build([account], [Record(account, nov30, 0)], today, 7, null);
        Assert.Equal("0", Assert.Single(partial.Cards).TotalText);
        Assert.Equal("已出 1/30 天", Assert.Single(partial.Cards).CoverageText);
        Assert.False(Assert.Single(partial.Cards).HasCompleteMonth);
    }

    [Fact]
    public void MonthlyPriceUsesRawViewsAndKeepsARealZeroBill()
    {
        var card = new KuaishouPlayCard("a", "测试账号", "个人", "68.31万", "0", true, "", 683_147, true);

        Assert.Equal((24.44m, null), card.PricePerTenThousand(1669.84m, sharedSupplier: false));
        Assert.Equal((0m, null), card.PricePerTenThousand(0, sharedSupplier: false));
    }

    [Theory]
    [InlineData(683147, false, false, true, "上个月播放数据未齐全。")]
    [InlineData(0, true, false, true, "上个月播放次数为 0。")]
    [InlineData(683147, true, false, false, "暂无可计算的上个月账单金额。")]
    [InlineData(683147, true, true, true, "共用结算主体，账单金额无法归属到单个账号。")]
    public void MonthlyPriceIsUnavailableWhenTheBillAndViewsCannotBeCompared(
        long views, bool complete, bool shared, bool hasBill, string reason)
    {
        var card = new KuaishouPlayCard("a", "测试账号", "个人", "", "", true, "", views, complete);

        Assert.Equal((null, reason), card.PricePerTenThousand(hasBill ? 1669.84m : null, shared));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(14000, "1.4万")]
    [InlineData(20000, "2万")]
    public void PlayCountsUseWan(long value, string expected) => Assert.Equal(expected, KuaishouPlayFormat.Count(value));

    [Fact]
    public void ParserReadsDailyPlaysAndIgnoresVideoListsAndRangeSums()
    {
        var ms = new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var trend = KuaishouWorksPlayParser.Parse("""
            {"result":1,"data":{"trendList":[
              {"date":"2026-10-30","playCnt":12000},
              {"date":"2026-10-31","playCnt":"2万"}
            ]}}
            """);
        Assert.Equal(12000, trend[new DateOnly(2026, 10, 30)]);
        Assert.Equal(20000, trend[new DateOnly(2026, 10, 31)]);

        var merged = KuaishouWorksPlayParser.Parse($$"""{"trendList":[{"date":"2026-10-31","playCnt":1}]}""");
        KuaishouWorksPlayParser.Merge(merged, $$"""{"data":[{"time":{{ms}},"playCount":8}]}""");
        Assert.Equal(8, merged[new DateOnly(2026, 10, 31)]);

        Assert.Empty(KuaishouWorksPlayParser.Parse("""
            {"list":[{"date":"2026-10-31","playCnt":10,"photoId":"a"},{"date":"2026-10-30","playCnt":20,"photoId":"b"}]}
            """));
        Assert.Empty(KuaishouWorksPlayParser.Parse("""
            {"list":[{"date":"2026-10-31","playCnt":10},{"date":"2026-10-31","playCnt":20}]}
            """));
        Assert.Empty(KuaishouWorksPlayParser.Parse("""
            {"startDate":"2026-10-01","endDate":"2026-10-31","playCount":900000}
            """));
        Assert.Empty(KuaishouWorksPlayParser.Parse("""
            {"likeTrend":[{"date":"2026-10-31","count":9}]}
            """));
        Assert.Equal(0, KuaishouWorksPlayParser.Parse("""{"list":[{"statDate":"20261031","viewCount":0}]}""")[new DateOnly(2026, 10, 31)]);
        Assert.Equal(20000, KuaishouWorksPlayParser.Parse("""
            {"startDate":"2026-10-31","endDate":"2026-10-31","playCount":20000}
            """)[new DateOnly(2026, 10, 31)]);
        Assert.Equal(5, KuaishouWorksPlayParser.Parse("""
            {"播放量":[{"date":"2026-10-31","value":5}]}
            """)[new DateOnly(2026, 10, 31)]);

        var overview = KuaishouWorksPlayParser.Parse("""
            {"data":{"basicData":[
              {"name":"播放量","tab":"PLAY","trendData":[{"date":"20261031","count":12000},{"date":"20261101","count":96640}]},
              {"name":"点赞量","tab":"LIKE","trendData":[{"date":"20261101","count":223}]}
            ]}}
            """);
        Assert.Equal(12000, overview[new DateOnly(2026, 10, 31)]);
        Assert.Equal(96640, overview[new DateOnly(2026, 11, 1)]);
        Assert.Equal(2, overview.Count);
    }

    [Fact]
    public void OverviewApiUsesOnlyDailyPlayPointsWithinTheRequestedWindow()
    {
        var start = new DateOnly(2026, 11, 1);
        var end = start.AddDays(2);
        var points = KuaishouWorksPlayParser.ParseOverview("""
            {"result":1,"data":{"basicData":[
              {"tab":"PLAY","sumCount":99,"trendData":[
                {"date":"20261031","count":99},{"date":"20261101","count":0},
                {"date":"20261103","count":14},{"date":"20261104","count":17}
              ]},
              {"tab":"LIKE","trendData":[{"date":"20261102","count":91}]}
            ],"trafficData":[{"tab":"PLAY","trendData":[{"date":"20261101","count":100}]}]}}
            """, start, end);

        Assert.Equal(2, points.Count);
        Assert.Equal(0, points[start]);
        Assert.False(points.ContainsKey(start.AddDays(1)));
        Assert.Equal(14, points[end]);
        Assert.Empty(KuaishouWorksPlayParser.ParseOverview("""{"result":109}""", start, end));
    }

    [Fact]
    public void ScheduledRefreshWaitsUntilNoonForYesterdayOnly()
    {
        var window = KuaishouPlayWindow.Dates(Today);
        var saved = window.Take(window.Count - 1).ToArray();
        Assert.False(KuaishouPlayWindow.NeedsCollection(window, saved, 11));
        Assert.True(KuaishouPlayWindow.NeedsCollection(window, saved, 12));
        Assert.True(KuaishouPlayWindow.NeedsCollection(window, [window[^1]], 11));
        Assert.False(KuaishouPlayWindow.NeedsCollection(window, window, 15));
    }

    [Fact]
    public void PageTextReadsOneDayPlayAndRejectsARange()
    {
        const string page = "播放量\n超过96.5%同类\n播放量\n2万\n2026-10-31 ~ 2026-10-31";
        Assert.Equal(20000, KuaishouWorksPlayParser.ReadLabeledPlay(page));
        Assert.True(KuaishouWorksPlayParser.ShowsSingleDay(page, new DateOnly(2026, 10, 31)));
        Assert.False(KuaishouWorksPlayParser.ShowsSingleDay("2026-10-01 ~ 2026-10-31", new DateOnly(2026, 10, 31)));
    }

    private AnalyticsRepository Repository()
    {
        Directory.CreateDirectory(_root);
        return new AnalyticsRepository(Path.Combine(_root, "analytics.db"));
    }

    private static AnalyticsAccount Account(PublishPlatform platform, string name = "薄荷剧场") =>
        new("acct-1", platform, name, "");

    private static DailyAnalyticsRecord Record(AnalyticsAccount account, DateOnly date, long views) => new()
    {
        Platform = account.Platform,
        AccountId = account.Id,
        MetricDate = date,
        CollectedAt = DateTimeOffset.Now,
        Status = AnalyticsRecordStatus.Success,
        SeriesViewsTotal = views,
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
