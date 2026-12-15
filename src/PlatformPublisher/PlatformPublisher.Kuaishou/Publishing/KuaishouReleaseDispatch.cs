using System.Globalization;
using ShortDrama.Core.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

internal enum KuaishouReleaseMatch { Eligible, Excluded, MissingData }
internal enum KuaishouReleaseStage { Pending, Reserved, Queued, Running, Completed, Failed, Skipped }
internal enum KuaishouReleaseResult { Pending, Uploaded, UploadFailed, Finished, Failed }

internal sealed record KuaishouReleaseFilters(int? MinimumEpisodes, int? MaximumEpisodes,
    int? MinimumPlays, int? MinimumFavorites, string IncludeCategories, string ExcludeCategories,
    string ExcludeAuthors, string ExcludeKeywords)
{
    public static KuaishouReleaseFilters Empty { get; } = new(null, null, null, null, "", "", "", "");

    public KuaishouReleaseMatch Evaluate(DramaSearchItem drama) => Inspect(drama).Match;

    public (KuaishouReleaseMatch Match, string Reason) Inspect(DramaSearchItem drama)
    {
        var included = Words(IncludeCategories);
        var excluded = Words(ExcludeCategories);
        var authors = Words(ExcludeAuthors);
        var keywords = Words(ExcludeKeywords);
        if (drama.EpisodeTotal > 0 && (drama.EpisodeTotal < MinimumEpisodes || drama.EpisodeTotal > MaximumEpisodes))
            return (KuaishouReleaseMatch.Excluded, "总集数超出范围");
        if (drama.PlayCount > 0 && drama.PlayCount < MinimumPlays)
            return (KuaishouReleaseMatch.Excluded, "播放量未达门槛");
        if (drama.FavoriteCount > 0 && drama.FavoriteCount < MinimumFavorites)
            return (KuaishouReleaseMatch.Excluded, "收藏量未达门槛");
        if (excluded.Any(word => Contains(drama.Category, word)))
            return (KuaishouReleaseMatch.Excluded, "命中排除分类");
        if (authors.Any(word => Contains(drama.Author, word)))
            return (KuaishouReleaseMatch.Excluded, "命中排除作者");
        if (keywords.Any(word => Contains(drama.Title, word) || Contains(drama.Intro, word) || Contains(drama.Category, word)))
            return (KuaishouReleaseMatch.Excluded, "命中题材排除关键词");
        if (included.Length > 0 && !string.IsNullOrWhiteSpace(drama.Category) &&
            !included.Any(word => Contains(drama.Category, word)))
            return (KuaishouReleaseMatch.Excluded, "未命中包含分类");

        if ((MinimumEpisodes.HasValue || MaximumEpisodes.HasValue) && drama.EpisodeTotal <= 0)
            return (KuaishouReleaseMatch.MissingData, "缺少总集数");
        if (MinimumPlays > 0 && drama.PlayCount <= 0)
            return (KuaishouReleaseMatch.MissingData, "缺少播放量");
        if (MinimumFavorites > 0 && drama.FavoriteCount <= 0)
            return (KuaishouReleaseMatch.MissingData, "缺少收藏量");
        if ((included.Length > 0 || excluded.Length > 0 || keywords.Length > 0) && string.IsNullOrWhiteSpace(drama.Category))
            return (KuaishouReleaseMatch.MissingData, "缺少分类");
        if (authors.Length > 0 && string.IsNullOrWhiteSpace(drama.Author))
            return (KuaishouReleaseMatch.MissingData, "缺少作者");
        if (keywords.Length > 0 && string.IsNullOrWhiteSpace(drama.Intro))
            return (KuaishouReleaseMatch.MissingData, "缺少简介");

        return (KuaishouReleaseMatch.Eligible, "");
    }

    private static bool Contains(string? value, string word) =>
        value?.Contains(word, StringComparison.OrdinalIgnoreCase) == true;

    private static string[] Words(string value) =>
        value.Split([',', '，', '、', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}

internal sealed record KuaishouReleaseOptions(string Source, bool Ai, bool Manga, string[] AccountIds,
    KuaishouReleaseFilters Filters, int RefreshSeconds = 120, bool RunAfterImport = true, int FailureLimit = 5)
{
    public static KuaishouReleaseOptions Default { get; } = new("playlet", true, false, [], KuaishouReleaseFilters.Empty);
    public bool Includes(string kind) => kind == "aiju" ? Ai : Manga;
}

internal sealed record KuaishouRelease(string Source, string Kind, DramaSearchItem Drama, int FeedOrder)
{
    public string Key => Source + "|" + Drama.BookId.Trim().ToUpperInvariant();
    public DateTimeOffset? PublishedAt
    {
        get
        {
            if (long.TryParse(Drama.PublishTime, NumberStyles.None, CultureInfo.InvariantCulture, out var unix))
            {
                if (unix is >= 946684800000 and <= 4102444800000) return DateTimeOffset.FromUnixTimeMilliseconds(unix);
                if (unix is >= 946684800 and <= 4102444800) return DateTimeOffset.FromUnixTimeSeconds(unix);
            }
            return DateTimeOffset.TryParse(Drama.PublishTime, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var timestamp) ? timestamp : null;
        }
    }
    public string Feed => Source + "|" + Kind;

    public bool MayBeNewSince(DateTimeOffset started)
    {
        if (DateOnly.TryParse(Drama.PublishTime, CultureInfo.InvariantCulture, out var date))
            return date >= DateOnly.FromDateTime(started.LocalDateTime);
        return PublishedAt is not { } timestamp || timestamp >= started;
    }
}

internal sealed record KuaishouReleaseAssignment(KuaishouRelease Release, DateTimeOffset DiscoveredAt)
{
    public KuaishouReleaseStage Stage { get; set; }
    public string AccountId { get; set; } = "";
    public string AccountName { get; set; } = "";
    public int Platform { get; set; }
    public string Workspace { get; set; } = "";
    public string Project { get; set; } = "";
    public string JobId { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTimeOffset? RetryAfter { get; set; }
    public bool RunAfterImport { get; set; }
    public bool IsActive => Stage is KuaishouReleaseStage.Reserved or KuaishouReleaseStage.Queued or KuaishouReleaseStage.Running;
}

internal sealed record KuaishouReleaseFailures(int Count, bool Paused, string RecentFailure);

internal sealed class KuaishouReleaseState
{
    public KuaishouReleaseOptions Options { get; set; } = KuaishouReleaseOptions.Default;
    public bool Enabled { get; set; }
    public DateTimeOffset? LastRefresh { get; set; }
    public string LastAccount { get; set; } = "";
    public Dictionary<string, DateTimeOffset> Baselines { get; set; } = new();
    public HashSet<string> Seen { get; set; } = [];
    public Dictionary<string, KuaishouReleaseAssignment> Assignments { get; set; } = new();
    public Dictionary<string, KuaishouReleaseFailures> Failures { get; set; } = new();

    public void RecordRefresh(IReadOnlyList<KuaishouRelease> releases, IReadOnlyList<string> feeds,
        DateTimeOffset now, int firstRoundCapacity, IReadOnlySet<string>? queuedTitles = null)
    {
        var firstRound = Baselines.Count == 0;
        var initial = firstRound
            ? Latest(releases.Where(item => Options.Filters.Evaluate(item.Drama) == KuaishouReleaseMatch.Eligible &&
                queuedTitles?.Contains(item.Drama.Title.Trim()) != true))
                .DistinctBy(item => item.Key).DistinctBy(item => item.Drama.Title.Trim(), StringComparer.OrdinalIgnoreCase)
                .Take(firstRoundCapacity).Select(item => item.Key).ToHashSet()
            : [];
        foreach (var release in Latest(releases))
        {
            if (Assignments.TryGetValue(release.Key, out var existing) && existing.Stage == KuaishouReleaseStage.Pending)
                Assignments[release.Key] = existing with { Release = release };
            if (!Seen.Add(release.Key))
                continue;

            if (initial.Contains(release.Key) || Baselines.TryGetValue(release.Feed, out var started) &&
                release.MayBeNewSince(started))
                Assignments[release.Key] = new(release, now);
        }

        foreach (var feed in feeds)
            Baselines.TryAdd(feed, now);
        LastRefresh = now;
    }

    public IEnumerable<KuaishouReleaseAssignment> Pending() => Assignments.Values
        .Where(item => item.Stage == KuaishouReleaseStage.Pending && item.Release.Source == Options.Source &&
            Options.Includes(item.Release.Kind) && Options.Filters.Evaluate(item.Release.Drama) == KuaishouReleaseMatch.Eligible)
        .OrderByDescending(item => item.Release.PublishedAt)
        .ThenByDescending(item => item.DiscoveredAt)
        .ThenBy(item => item.Release.FeedOrder);

    public IEnumerable<string> AccountOrder(string[] ids)
    {
        var next = Array.IndexOf(ids, LastAccount) + 1;
        return ids.Skip(next).Concat(ids.Take(next));
    }

    public bool IsPaused(string accountId) => Failures.TryGetValue(accountId, out var state) &&
        (state.Paused || state.Count >= Options.FailureLimit);

    public void Finish(KuaishouReleaseAssignment item, KuaishouReleaseResult result, string detail)
    {
        if (!item.IsActive || result == KuaishouReleaseResult.Pending)
            return;

        item.Stage = result is KuaishouReleaseResult.UploadFailed or KuaishouReleaseResult.Failed
            ? KuaishouReleaseStage.Failed : KuaishouReleaseStage.Completed;
        item.Detail = detail;
        if (result == KuaishouReleaseResult.Uploaded && !IsPaused(item.AccountId))
            Failures.Remove(item.AccountId);
        if (result != KuaishouReleaseResult.UploadFailed)
            return;

        var count = (Failures.GetValueOrDefault(item.AccountId)?.Count ?? 0) + 1;
        Failures[item.AccountId] = new(count, IsPaused(item.AccountId) || count >= Options.FailureLimit, detail);
    }

    public static IOrderedEnumerable<KuaishouRelease> Latest(IEnumerable<KuaishouRelease> releases) =>
        releases.OrderByDescending(item => item.PublishedAt).ThenBy(item => item.FeedOrder);
}
