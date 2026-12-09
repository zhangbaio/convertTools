namespace TikTokPublisher.Core.Models;

public sealed record TikTokAccountDailyStat(DateOnly Date, long TotalViews, long ValidViews)
{
    public DateTimeOffset? FetchedAt { get; init; }
    public bool TotalViewsReported { get; init; } = true;
    public bool? ValidViewsReported { get; init; } = true;

    // Older cache entries do not distinguish reported zeroes from generated placeholders.
    public bool HasValidViews => ValidViewsReported ?? ValidViews > 0;
}

public sealed record TikTokAccountMonthlyStat(DateOnly Month, long ValidViews, int CoveredDays, DateOnly LatestDate)
{
    public bool IsPartial => CoveredDays < DateTime.DaysInMonth(Month.Year, Month.Month);
}

public sealed record TikTokSeriesSnapshot(
    string SeriesId,
    string Title,
    DateOnly SnapshotDate,
    DateOnly? PublishedOn,
    long ValidViews,
    int AverageWatchSeconds,
    long Favorites,
    long Comments,
    long Likes);

public sealed record TikTokSeriesCatalogEntry(string SeriesId, int Status, long? PublishTime);

public sealed record TikTokSeriesCatalogSummary(int Listed, int AddedToday, DateTimeOffset FetchedAt);

public sealed record TikTokAccountRevenue(
    string TotalAmount,
    string PendingAmount,
    string PayingAmount,
    string CompletedAmount,
    string Currency,
    string CompanyName)
{
    public DateTimeOffset? FetchedAt { get; init; }
}

public sealed record TikTokSeriesGrowthPoint(
    DateOnly FromDate,
    DateOnly ToDate,
    long Growth,
    int SpanDays);
