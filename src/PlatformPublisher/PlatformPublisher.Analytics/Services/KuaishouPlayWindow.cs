using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Analytics.Storage;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Analytics.Services;

public static class KuaishouPlayWindow
{
    public const int Days = 30;

    public static DateOnly End(DateOnly today) => today.AddDays(-1);

    public static (DateOnly Start, DateOnly End) PreviousMonth(DateOnly today)
    {
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        return (thisMonth.AddMonths(-1), thisMonth.AddDays(-1));
    }

    public static DateOnly CacheStart(DateOnly today)
    {
        var monthStart = PreviousMonth(today).Start;
        var rollingStart = today.AddDays(-Days);
        return monthStart < rollingStart ? monthStart : rollingStart;
    }

    public static IReadOnlyList<DateOnly> Dates(DateOnly today)
    {
        var end = End(today);
        var start = end.AddDays(1 - Days);
        return Enumerable.Range(0, Days).Select(start.AddDays).ToArray();
    }

    public static IReadOnlyList<DateOnly> Visible(DateOnly today, int rangeDays)
    {
        var dates = Dates(today);
        var count = rangeDays >= Days ? Days : Math.Clamp(rangeDays, 1, Days);
        return dates.Skip(Days - count).ToArray();
    }

    public static bool NeedsCollection(IReadOnlyList<DateOnly> window, IEnumerable<DateOnly> successfulDates, int hour)
    {
        if (window.Count == 0) return false;
        var saved = successfulDates.ToHashSet();
        var missing = window.Where(date => !saved.Contains(date)).ToArray();
        if (missing.Length == 0) return false;
        return missing.Length > 1 || missing[0] != window[^1] || hour >= 12;
    }

    public static IReadOnlyList<(DateOnly Start, DateOnly End)> CollectionRanges(
        DateOnly today, IEnumerable<DateOnly> successfulDates, int hour, bool refreshRollingWindow)
    {
        var start = CacheStart(today);
        var end = End(today);
        var required = Enumerable.Range(0, end.DayNumber - start.DayNumber + 1).Select(start.AddDays).ToArray();
        var saved = successfulDates.ToHashSet();
        if (!refreshRollingWindow && !NeedsCollection(required, saved, hour))
            return [];

        return required.Reverse().Chunk(Days)
            .Select((block, index) => refreshRollingWindow && index == 0
                ? block
                : block.Where(date => !saved.Contains(date)).ToArray())
            .Where(block => block.Length > 0)
            .Select(block => (block[^1], block[0]))
            .ToArray();
    }
}

public static class KuaishouPlayFormat
{
    public static string Count(long? value) => value is null ? "—" : Count(value.Value);

    public static string Count(long value)
    {
        var abs = Math.Abs(value);
        if (abs >= 100_000_000) return Trim(value / 100_000_000d) + "亿";
        if (abs >= 10_000) return Trim(value / 10_000d) + "万";
        return value.ToString("N0");
    }

    private static string Trim(double value) => value.ToString("0.##");
}

public static class KuaishouPlayBoard
{
    public static string Key(AnalyticsAccount account) => ((int)account.Platform) + ":" + account.Id;

    public static string Edition(PublishPlatform platform) =>
        platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业" : "个人";

    public static string Label(AnalyticsAccount account) => account.Name + " · " + Edition(account.Platform);

    public static KuaishouPlayBoardResult Build(
        IReadOnlyList<AnalyticsAccount> accounts,
        IReadOnlyList<DailyAnalyticsRecord> records,
        DateOnly today,
        int rangeDays,
        string? selectedKey)
    {
        var (monthStart, monthEnd) = KuaishouPlayWindow.PreviousMonth(today);
        var monthDays = monthEnd.DayNumber - monthStart.DayNumber + 1;
        var visible = KuaishouPlayWindow.Visible(today, rangeDays);
        var ordered = accounts
            .Where(account => account.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
            .OrderBy(account => account.Platform)
            .ThenBy(account => account.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var cards = new List<KuaishouPlayCard>();
        var series = new List<KuaishouPlaySeries>();
        foreach (var account in ordered)
        {
            var mine = records.Where(record => SameAccount(record, account) && record.Status == AnalyticsRecordStatus.Success && record.SeriesViewsTotal.HasValue)
                .GroupBy(record => record.MetricDate)
                .ToDictionary(group => group.Key, group => group.Last().SeriesViewsTotal!.Value);
            var values = mine.Where(pair => pair.Key >= monthStart && pair.Key <= monthEnd).Select(pair => pair.Value).ToArray();
            var hasData = values.Length > 0;
            var totalViews = hasData ? values.Sum() : (long?)null;
            var latest = mine.TryGetValue(KuaishouPlayWindow.End(today), out var latestValue) ? KuaishouPlayFormat.Count(latestValue) : "未出数";
            cards.Add(new KuaishouPlayCard(
                Key(account),
                account.Name,
                Edition(account.Platform),
                hasData ? KuaishouPlayFormat.Count(totalViews) : "暂无数据",
                latest,
                hasData,
                hasData && values.Length < monthDays ? $"已出 {values.Length}/{monthDays} 天" : "",
                totalViews,
                values.Length == monthDays));
            if (!string.IsNullOrEmpty(selectedKey) && !string.Equals(selectedKey, Key(account), StringComparison.Ordinal))
                continue;
            series.Add(new KuaishouPlaySeries(Key(account), Label(account), visible.Select(date =>
                new KuaishouPlayPoint(date, mine.TryGetValue(date, out var views) ? views : null)).ToArray()));
        }
        return new KuaishouPlayBoardResult(cards, series);
    }

    private static bool SameAccount(DailyAnalyticsRecord record, AnalyticsAccount account) =>
        record.Platform == account.Platform &&
        string.Equals(record.AccountId, account.Id, StringComparison.OrdinalIgnoreCase);
}

public static class KuaishouPlayStore
{
    public static int Save(AnalyticsRepository repository, AnalyticsAccount account, IReadOnlyDictionary<DateOnly, long> plays, DateOnly today)
    {
        var start = KuaishouPlayWindow.CacheStart(today);
        var end = KuaishouPlayWindow.End(today);
        var written = 0;
        foreach (var pair in plays)
        {
            if (pair.Key < start || pair.Key > end) continue;
            repository.UpsertDaily(new DailyAnalyticsRecord
            {
                Platform = account.Platform,
                AccountId = account.Id,
                MetricDate = pair.Key,
                CollectedAt = DateTimeOffset.Now,
                Status = AnalyticsRecordStatus.Success,
                SeriesViewsTotal = pair.Value,
            });
            written++;
        }
        repository.DeleteDailyBefore(account.Platform, account.Id, start);
        return written;
    }
}

public sealed record KuaishouPlayCard(string Key, string Name, string Edition, string TotalText, string LatestText,
    bool HasData, string CoverageText, long? MonthViews, bool HasCompleteMonth)
{
    public (decimal? Price, string? UnavailableReason) PricePerTenThousand(decimal? billAmount, bool sharedSupplier)
    {
        if (sharedSupplier) return (null, "共用结算主体，账单金额无法归属到单个账号。");
        if (!HasCompleteMonth) return (null, "上个月播放数据未齐全。");
        if (MonthViews is not > 0) return (null, "上个月播放次数为 0。");
        if (billAmount is not { } amount) return (null, "暂无可计算的上个月账单金额。");
        return (decimal.Round(amount * 10_000m / MonthViews.Value, 2, MidpointRounding.AwayFromZero), null);
    }
}

public sealed record KuaishouPlayPoint(DateOnly Date, long? Views);

public sealed record KuaishouPlaySeries(string Key, string Name, IReadOnlyList<KuaishouPlayPoint> Points);

public sealed record KuaishouPlayBoardResult(IReadOnlyList<KuaishouPlayCard> Cards, IReadOnlyList<KuaishouPlaySeries> Series);
