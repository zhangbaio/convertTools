using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ShortDrama.Core.Models;

namespace ShortDrama.Infrastructure.Automation;

public readonly record struct HongguoRankPage(
    IReadOnlyList<DramaSearchItem> Items,
    bool HasMore,
    int NextOffset);

public readonly record struct HongguoAppReleasePage(
    IReadOnlyList<DramaSearchItem> Items,
    bool HasMore,
    int NextOffset,
    string SessionId);

public readonly record struct HongguoHighDateWindow(DateOnly StartDate, DateOnly EndDate)
{
    public string DisplayText => StartDate == EndDate
        ? EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : $"{StartDate:yyyy-MM-dd} ~ {EndDate:yyyy-MM-dd}";
}

public static class HongguoHighCalendarMapper
{
    private static readonly Regex LastChapterNumberRegex =
        new(@"第\s*0*(\d+)\s*集", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] NestedKeys =
    [
        "book_info", "bookInfo", "series_info", "seriesInfo",
        "video_data", "videoData", "video_detail", "videoDetail",
        "album_info", "albumInfo"
    ];

    private static readonly string[] BookIdKeys =
        ["book_id", "bookId", "series_id", "seriesId", "series_id_str", "seriesIdStr"];

    private static readonly string[] TitleKeys =
        ["title", "series_title", "book_name", "bookName", "name"];

    private static readonly string[] AuthorKeys =
        ["author", "author_name", "authorName", "anchor", "producer", "copyright"];

    private static readonly string[] IntroKeys =
        ["intro", "series_intro", "abstract", "description", "video_desc"];

    private static readonly string[] CategoryKeys =
        ["category", "tag_text", "type", "complete_category", "tags"];

    private static readonly string[] CoverKeys =
    [
        "series_cover", "seriesCover", "book_cover", "bookCover",
        "poster_url", "posterUrl", "poster", "cover",
        "origin_cover", "originCover", "cover_url", "coverUrl",
        "thumb_url", "thumbUrl", "thumb_uri", "thumbUri",
        "audio_thumb_uri", "audioThumbUri", "horiz_thumb_url", "horizThumbUrl",
        "image_url", "imageUrl"
    ];

    private static readonly string[] MediaValueKeys =
    [
        "url_list", "urlList", "urls", "url",
        "cover_url", "coverUrl", "main_url", "mainUrl",
        "uri", "web_uri", "webUri"
    ];

    private static readonly string[] PublishKeys =
    [
        "media_book_first_recommend_time", "firstOnlineTime", "first_online_time",
        "first_visible_time", "onlineTime", "online_time", "createTime", "create_time",
        "publish_time", "cache_date", "cacheDate"
    ];

    private static readonly string[] EpisodeKeys =
    [
        "drama_chapter_number", "dramaChapterNumber", "final_chapter_number", "finalChapterNumber",
        "serial_count", "episode_cnt", "episode_count", "episodeCount", "chapter_number"
    ];

    private static readonly string[] LastChapterTitleKeys = ["last_chapter_title", "lastChapterTitle"];

    private static readonly string[] TimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss",
        "yyyy/MM/dd HH:mm:ss",
        "yyyy-MM-dd HH:mm",
        "yyyy/MM/dd HH:mm",
        "yyyy-MM-dd",
        "yyyyMMdd"
    ];

    public static IReadOnlyList<DramaSearchItem> MapPayload(JsonNode? payload)
    {
        var results = new List<DramaSearchItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in ExtractItems(payload))
        {
            var mapped = TryMapItem(raw);
            if (mapped is null || !seen.Add(mapped.BookId))
            {
                continue;
            }

            results.Add(mapped);
        }

        return results;
    }

    public static IReadOnlyList<JsonObject> ExtractItems(JsonNode? payload)
    {
        switch (payload)
        {
            case JsonArray array:
            {
                var items = new List<JsonObject>();
                foreach (var entry in array)
                {
                    if (entry is JsonObject obj &&
                        string.Equals(ReadString(obj, "type"), "calendarResults", StringComparison.Ordinal))
                    {
                        items.AddRange(ExtractItems(obj["items"] ?? obj["data"]));
                    }
                    else if (entry is JsonObject dict)
                    {
                        items.Add(dict);
                    }
                }

                return items;
            }
            case JsonObject root:
                if (string.Equals(ReadString(root, "type"), "calendarResults", StringComparison.Ordinal))
                {
                    return ExtractItems(root["items"] ?? root["data"]);
                }

                foreach (var key in new[] { "items", "data", "results", "list", "books", "records" })
                {
                    if (root[key] is JsonArray or JsonObject)
                    {
                        var extracted = ExtractItems(root[key]);
                        if (extracted.Count > 0)
                        {
                            return extracted;
                        }
                    }
                }

                return [];
            default:
                return [];
        }
    }

    public static IReadOnlyList<JsonObject> ExtractLandpageItems(JsonNode? payload)
    {
        var found = new List<JsonObject>();
        var seen = new HashSet<int>();
        Walk(payload);
        return found;

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                {
                    JsonObject? candidate = null;
                    var video = obj["video_data"] as JsonObject ?? obj["videoData"] as JsonObject;
                    if (video is not null &&
                        (!string.IsNullOrWhiteSpace(ReadString(video, "series_id")) ||
                         !string.IsNullOrWhiteSpace(ReadString(video, "seriesId")) ||
                         !string.IsNullOrWhiteSpace(ReadString(video, "series_id_str")) ||
                         !string.IsNullOrWhiteSpace(ReadString(video, "seriesIdStr"))))
                    {
                        // The official client resolves fields from both the outer landpage cell
                        // and video_data. Covers are frequently siblings of video_data, so
                        // returning only the nested object silently drops them.
                        candidate = obj.DeepClone().AsObject();
                        foreach (var property in video)
                            candidate[property.Key] = property.Value?.DeepClone();
                    }
                    else if (!string.IsNullOrWhiteSpace(ReadString(obj, "series_id")) ||
                             !string.IsNullOrWhiteSpace(ReadString(obj, "series_title")) ||
                             !string.IsNullOrWhiteSpace(ReadString(obj, "series_id_str")))
                    {
                        candidate = obj;
                    }

                    if (candidate is not null)
                    {
                        var marker = candidate.GetHashCode();
                        if (seen.Add(marker))
                        {
                            found.Add(candidate);
                        }

                        return;
                    }

                    foreach (var property in obj)
                    {
                        Walk(property.Value);
                    }

                    break;
                }
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Walk(item);
                    }

                    break;
            }
        }
    }

    public static DramaSearchItem? TryMapItem(JsonObject obj)
    {
        var nested = NestedObjects(obj);
        var bookId = FirstMeaningful(obj, BookIdKeys, nested);
        if (string.IsNullOrWhiteSpace(bookId))
        {
            return null;
        }

        var category = FirstMeaningful(obj, CategoryKeys, nested) ?? "";
        if (category.All(char.IsDigit))
        {
            category = "";
        }

        var item = new DramaSearchItem(
            BookId: HongguoHighCrypto.EnsureBookPrefix(bookId),
            Title: FirstMeaningful(obj, TitleKeys, nested) ?? bookId,
            Category: category,
            EpisodeTotal: ReadEpisodeTotal(obj, nested),
            Intro: FirstMeaningful(obj, IntroKeys, nested) ?? "",
            PosterUrl: FirstMediaUrl(obj, CoverKeys, nested) ?? ExtractMediaUrl(obj) ?? "",
            Author: FirstMeaningful(obj, AuthorKeys, nested) ?? "",
            PublishTime: NormalizePublishTime(CollectPublishValues(obj, nested)),
            FavoriteCount: FirstPositiveInt(obj, FavoriteCountKeys, nested),
            PlayCount: FirstPositiveInt(obj, PlayCountKeys, nested))
        {
            Rating = ReadRating(obj, nested)
        };
        return ApplyCardFields(item, obj);
    }

    private static decimal? ReadRating(JsonObject obj, IReadOnlyList<JsonObject> nested)
    {
        var text = FirstMeaningful(obj, ["book_score", "score", "rating"], nested);
        return decimal.TryParse(text?.Trim().TrimEnd('分'), System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out var rating) && rating is > 0 and <= 10 ? rating : null;
    }

    public static DramaSearchItem ApplyBookInfo(DramaSearchItem item, JsonObject bookInfo)
    {
        item = item with { Rating = ReadRating(bookInfo, []) ?? item.Rating };
        var author = FirstMeaningful(bookInfo, AuthorKeys, []) ?? item.Author;
        var category = item.Category;
        if (string.IsNullOrWhiteSpace(category))
        {
            var fromInfo = FirstMeaningful(bookInfo, CategoryKeys, []);
            if (!string.IsNullOrWhiteSpace(fromInfo) && !fromInfo.All(char.IsDigit))
            {
                category = fromInfo;
            }
        }

        var resolvedEpisodeTotal = ReadEpisodeTotal(bookInfo, []);
        var episodeTotal = resolvedEpisodeTotal > 0 ? resolvedEpisodeTotal : item.EpisodeTotal;
        var publishTime = NormalizePublishTime(
            CollectPublishValues(bookInfo, []).Append(item.PublishTime));
        var intro = string.IsNullOrWhiteSpace(item.Intro)
            ? FirstMeaningful(bookInfo, IntroKeys, []) ?? ""
            : item.Intro;
        var poster = string.IsNullOrWhiteSpace(item.PosterUrl)
            ? FirstMediaUrl(bookInfo, CoverKeys, []) ?? ""
            : item.PosterUrl;
        var favorite = item.FavoriteCount > 0
            ? item.FavoriteCount
            : FirstPositiveInt(bookInfo, ["add_bookshelf_count", "addBookshelfCount", "collect_count", "favorite_count"], []);
        var playCount = item.PlayCount > 0
            ? item.PlayCount
            : FirstPositiveInt(bookInfo, PlayCountKeys, []);
        return item with
        {
            Author = author,
            Category = category,
            EpisodeTotal = episodeTotal,
            PublishTime = publishTime,
            Intro = intro,
            PosterUrl = poster,
            FavoriteCount = favorite,
            PlayCount = playCount
        };
    }

    public static bool TryParsePublishDate(string? value, out DateTime publishedAt)
    {
        publishedAt = default;
        var text = NormalizePublishTime(value);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out publishedAt) ||
               DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out publishedAt);
    }

    public static IReadOnlyList<DramaSearchItem> FilterByRecentDays(IEnumerable<DramaSearchItem> items, int days)
        => FilterByDateWindow(items, ResolveRecentDateWindow(days), keepUnknownDate: true);

    /// <summary>
    /// Applies the authoritative date filter after directory details have supplied
    /// publish timestamps. Unknown dates are excluded at this stage so a one-day
    /// query cannot keep an item that cannot be proven to belong to today.
    /// </summary>
    public static IReadOnlyList<DramaSearchItem> FilterEnrichedByRecentDays(
        IEnumerable<DramaSearchItem> items,
        int days)
        => FilterByDateWindow(items, ResolveRecentDateWindow(days), keepUnknownDate: false);

    public static IReadOnlyList<DramaSearchItem> FilterByDateWindow(
        IEnumerable<DramaSearchItem> items,
        HongguoHighDateWindow window,
        bool keepUnknownDate)
    {
        return items
            .Where(item =>
            {
                if (!TryParsePublishDate(item.PublishTime, out var publishedAt))
                    return keepUnknownDate;
                var date = DateOnly.FromDateTime(publishedAt);
                return date >= window.StartDate && date <= window.EndDate;
            })
            .ToArray();
    }

    public static HongguoHighDateWindow ResolveRecentDateWindow(int days)
    {
        var windowDays = Math.Clamp(days, 1, 30);
        var today = DateOnly.FromDateTime(GetChinaNow().DateTime);
        return new HongguoHighDateWindow(today.AddDays(-(windowDays - 1)), today);
    }

    public static HongguoHighDateWindow ResolveRecentDateWindow(int days, DateOnly today)
    {
        var windowDays = Math.Clamp(days, 1, 30);
        return new HongguoHighDateWindow(today.AddDays(-(windowDays - 1)), today);
    }

    public static string NormalizePublishTime(params string?[] values) =>
        NormalizePublishTime((IEnumerable<string?>)values);

    public static string NormalizePublishTime(IEnumerable<string?> values)
    {
        var fallback = "";
        foreach (var value in values)
        {
            foreach (var timestamp in IterTimestamps(value))
            {
                DateTime clock;
                try
                {
                    clock = DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().DateTime;
                }
                catch
                {
                    continue;
                }

                var formatted = clock.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                if (clock.Hour != 0 || clock.Minute != 0 || clock.Second != 0)
                {
                    return formatted;
                }

                if (string.IsNullOrWhiteSpace(fallback))
                {
                    fallback = formatted;
                }
            }
        }

        return fallback;
    }

    private static IEnumerable<string?> CollectPublishValues(JsonObject obj, IReadOnlyList<JsonObject> nested)
    {
        foreach (var key in PublishKeys)
        {
            yield return ReadString(obj, key);
            foreach (var child in nested)
            {
                yield return ReadString(child, key);
            }
        }
    }

    private static IReadOnlyList<JsonObject> NestedObjects(JsonObject obj)
    {
        var nested = new List<JsonObject>();
        foreach (var key in NestedKeys)
        {
            if (obj[key] is JsonObject child)
            {
                nested.Add(child);
            }
        }

        return nested;
    }

    private static string? FirstMeaningful(JsonObject obj, IEnumerable<string> keys, IReadOnlyList<JsonObject> nested)
    {
        foreach (var key in keys)
        {
            var value = Meaningful(ReadString(obj, key));
            if (value is not null)
            {
                return value;
            }

            foreach (var child in nested)
            {
                value = Meaningful(ReadString(child, key));
                if (value is not null)
                {
                    return value;
                }
            }
        }

        return null;
    }

    private static DateTimeOffset GetChinaNow()
    {
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
        }
        catch (TimeZoneNotFoundException)
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        }
        return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
    }

    public static IReadOnlyList<DramaSearchItem> ReadRankItems(JsonNode? payload) =>
        ReadRankPage(payload).Items;

    public static HongguoRankPage ReadRankPage(JsonNode? payload)
    {
        var items = new List<DramaSearchItem>();
        foreach (var raw in ExtractSearchTabItems(payload))
        {
            var item = TryMapItem(raw);
            if (item is not null)
                items.Add(item);
        }

        var paging = FindRankPaging(payload);
        var hasMore = paging.Found ? paging.HasMore : items.Count >= 20;
        var nextOffset = paging.Found && paging.NextOffset > 0 ? paging.NextOffset : items.Count;
        if (items.Count == 0)
            hasMore = false;
        return new HongguoRankPage(items, hasMore, nextOffset);
    }

    private readonly record struct RankPaging(bool Found, bool HasMore, int NextOffset);

    private static RankPaging FindRankPaging(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj when obj.ContainsKey("has_more") || obj.ContainsKey("next_offset"):
                return new RankPaging(true, ReadJsonBool(obj["has_more"]), ReadJsonInt(obj["next_offset"]));
            case JsonObject obj:
                foreach (var property in obj)
                {
                    var nested = FindRankPaging(property.Value);
                    if (nested.Found)
                        return nested;
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    var nested = FindRankPaging(item);
                    if (nested.Found)
                        return nested;
                }
                break;
        }

        return default;
    }

    private static bool ReadJsonBool(JsonNode? node)
    {
        if (node is not JsonValue value)
            return false;
        return value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetValue<int>(out var number) && number != 0,
            JsonValueKind.String => bool.TryParse(value.GetValue<string>(), out var flag) && flag
                || string.Equals(value.GetValue<string>(), "1", StringComparison.Ordinal),
            _ => false
        };
    }

    private static int ReadJsonInt(JsonNode? node)
    {
        if (node is not JsonValue value)
            return 0;
        if (value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number))
            return number;
        if (value.GetValueKind() == JsonValueKind.String &&
            int.TryParse(value.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0;
    }

    /// <summary>
    /// The v2.1.6 client search endpoint returns cells whose authoritative drama fields live in
    /// <c>video_data[0]</c> and <c>video_detail</c>. Flatten those layers so the common mapper uses
    /// the same 58-style episode count shown by the official client instead of unrelated book
    /// chapter counters.
    /// </summary>
    public static IReadOnlyList<JsonObject> ExtractSearchTabItems(JsonNode? payload)
    {
        var found = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Walk(payload);
        return found;

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                {
                    var videoArray = obj["video_data"] as JsonArray ?? obj["videoData"] as JsonArray;
                    var video = videoArray?.OfType<JsonObject>().FirstOrDefault();
                    var bookId = ReadString(obj, "book_id") ?? ReadString(obj, "bookId");
                    if (string.IsNullOrWhiteSpace(bookId) && video is not null)
                        bookId = ReadString(video, "series_id") ?? ReadString(video, "seriesId");
                    if (video is not null && !string.IsNullOrWhiteSpace(bookId))
                    {
                        var candidate = obj.DeepClone().AsObject();
                        foreach (var property in video)
                            candidate[property.Key] = property.Value?.DeepClone();
                        var detail = video["video_detail"] as JsonObject;
                        if (detail is not null)
                        {
                            foreach (var property in detail)
                                candidate[property.Key] = property.Value?.DeepClone();
                        }
                        var authoritativeEpisodeCount = detail is null ? 0 : ReadPositiveInt(detail, "episode_cnt");
                        if (authoritativeEpisodeCount <= 0)
                            authoritativeEpisodeCount = ReadPositiveInt(video, "episode_cnt");
                        if (authoritativeEpisodeCount > 0)
                        {
                            candidate["last_chapter_title"] = $"第{authoritativeEpisodeCount}集";
                            candidate["drama_chapter_number"] = authoritativeEpisodeCount;
                            candidate["episode_cnt"] = authoritativeEpisodeCount;
                        }
                        candidate["book_id"] = bookId;
                        if (seen.Add(bookId)) found.Add(candidate);
                        return;
                    }

                    foreach (var property in obj)
                        Walk(property.Value);
                    break;
                }
                case JsonArray array:
                    foreach (var item in array)
                        Walk(item);
                    break;
            }
        }
    }

    private static string? FirstMediaUrl(
        JsonObject obj,
        IEnumerable<string> keys,
        IReadOnlyList<JsonObject> nested)
    {
        foreach (var key in keys)
        {
            if (obj.TryGetPropertyValue(key, out var value))
            {
                var url = MediaUrlValue(value);
                if (url is not null)
                    return url;
            }

            foreach (var child in nested)
            {
                if (!child.TryGetPropertyValue(key, out value))
                    continue;
                var url = MediaUrlValue(value);
                if (url is not null)
                    return url;
            }
        }

        return null;
    }

    private static string? MediaUrlValue(JsonNode? value)
    {
        switch (value)
        {
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                return NormalizeMediaUrl(text);
            case JsonArray array:
                foreach (var item in array)
                {
                    var url = MediaUrlValue(item);
                    if (url is not null)
                        return url;
                }
                break;
            case JsonObject obj:
                foreach (var key in MediaValueKeys)
                {
                    if (!obj.TryGetPropertyValue(key, out var nested))
                        continue;
                    var url = MediaUrlValue(nested);
                    if (url is not null)
                        return url;
                }
                break;
        }

        return null;
    }

    internal static string? ExtractMediaUrl(JsonNode? value) =>
        ExtractMediaUrl(value, allowAnyHttpUrl: false);

    private static string? ExtractMediaUrl(JsonNode? value, bool allowAnyHttpUrl)
    {
        switch (value)
        {
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
            {
                var url = NormalizeMediaUrl(text);
                return url is not null && (allowAnyHttpUrl || LooksLikeImageUrl(url)) ? url : null;
            }
            case JsonArray array:
                foreach (var item in array)
                {
                    var url = ExtractMediaUrl(item, allowAnyHttpUrl);
                    if (url is not null)
                        return url;
                }
                break;
            case JsonObject obj:
                foreach (var key in CoverKeys.Concat(MediaValueKeys))
                {
                    if (!obj.TryGetPropertyValue(key, out var candidate))
                        continue;
                    var url = ExtractMediaUrl(candidate, allowAnyHttpUrl: true);
                    if (url is not null)
                        return url;
                }

                foreach (var property in obj)
                {
                    var key = property.Key;
                    if (!key.Contains("cover", StringComparison.OrdinalIgnoreCase) &&
                        !key.Contains("poster", StringComparison.OrdinalIgnoreCase) &&
                        !key.Contains("thumb", StringComparison.OrdinalIgnoreCase) &&
                        !key.Contains("image", StringComparison.OrdinalIgnoreCase) &&
                        !key.Contains("pic", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var url = ExtractMediaUrl(property.Value, allowAnyHttpUrl: true);
                    if (url is not null)
                        return url;
                }

                foreach (var property in obj)
                {
                    var url = ExtractMediaUrl(property.Value, allowAnyHttpUrl: false);
                    if (url is not null)
                        return url;
                }
                break;
        }

        return null;
    }

    private static bool LooksLikeImageUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;
        var path = uri.AbsolutePath;
        return uri.Host.EndsWith(".byteimg.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".fqnovelpic.com", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("/novel-pic/", StringComparison.OrdinalIgnoreCase) ||
               new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif" }
                   .Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    internal static string? NormalizeMediaUrl(string? value)
    {
        var raw = (value ?? "").Trim();
        if (raw.StartsWith("//", StringComparison.Ordinal))
            raw = "https:" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        const string marker = "/novel-pic/";
        var path = uri.AbsolutePath;
        var markerIndex = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        var templateIndex = markerIndex >= 0
            ? path.IndexOf('~', markerIndex + marker.Length)
            : -1;
        if (uri.Host.EndsWith(".byteimg.com", StringComparison.OrdinalIgnoreCase) &&
            markerIndex >= 0 &&
            templateIndex > markerIndex)
        {
            var imageId = path[(markerIndex + marker.Length)..templateIndex];
            if (!string.IsNullOrWhiteSpace(imageId))
            {
                var prefix = path[..markerIndex];
                if (prefix.EndsWith("/img", StringComparison.OrdinalIgnoreCase))
                    prefix = prefix[..^4];
                if (!prefix.EndsWith("/origin", StringComparison.OrdinalIgnoreCase))
                    prefix += "/origin";
                return $"{uri.Scheme}://{uri.Authority}{prefix}{marker}{imageId}";
            }
        }

        return uri.AbsoluteUri;
    }

    private static readonly string[] FavoriteCountKeys =
    [
        "favorite_cnt",
        "favorite_count",
        "followed_cnt",
        "collect_cnt",
        "collect_count",
        "add_bookshelf_count",
        "addBookshelfCount"
    ];

    private static readonly Regex FavoriteTextPattern = new(
        @"(?<number>\d+(?:\.\d+)?)\s*(?<unit>万|亿)?\s*收藏",
        RegexOptions.Compiled);

    private static readonly Regex OnlineTimeTextPattern = new(
        @"上线\s*(?<time>\d{4}-\d{2}-\d{2}(?:[ T]\d{2}:\d{2}(?::\d{2})?)?)",
        RegexOptions.Compiled);

    private static readonly Regex CardCategoryPattern = new(
        @"(?<orientation>横屏|竖屏)\s*[|｜]\s*(?<genre>[^|｜]{1,16})",
        RegexOptions.Compiled);

    private static readonly Regex EpisodeLabelPattern = new(@"^第\d+集$", RegexOptions.Compiled);

    private static DramaSearchItem ApplyCardFields(DramaSearchItem item, JsonObject obj)
    {
        var favorite = item.FavoriteCount > 0 ? item.FavoriteCount : ReadFavoriteFromText(obj);
        var publish = string.IsNullOrWhiteSpace(item.PublishTime) ? ReadOnlineTimeFromText(obj) : item.PublishTime;
        var category = ReadCardCategory(obj);
        if (string.IsNullOrWhiteSpace(category))
            category = IsEpisodeLabel(item.Category) ? "" : item.Category;
        return item with
        {
            FavoriteCount = favorite,
            PublishTime = publish,
            Category = category
        };
    }

    private static string ReadCardCategory(JsonObject obj)
    {
        var read = HongguoDramaFieldReader.Read(obj);
        var orientation = read.Orientation.Trim();
        var genre = string.Join(
            "、",
            read.Genre.Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(token => !IsEpisodeLabel(token) && !token.All(char.IsDigit)));
        if (orientation.Length > 0 && genre.Length > 0)
            return $"{orientation} | {genre}";
        if (orientation.Length > 0)
            return orientation;
        if (genre.Length > 0)
            return genre;

        foreach (var text in EnumerateStrings(obj))
        {
            var match = CardCategoryPattern.Match(text);
            if (!match.Success || IsEpisodeLabel(match.Groups["genre"].Value))
                continue;
            return $"{match.Groups["orientation"].Value} | {match.Groups["genre"].Value.Trim()}";
        }

        return "";
    }

    private static int ReadFavoriteFromText(JsonObject obj)
    {
        foreach (var text in EnumerateStrings(obj))
        {
            var match = FavoriteTextPattern.Match(text);
            if (!match.Success)
                continue;
            if (!double.TryParse(match.Groups["number"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                continue;
            var unit = match.Groups["unit"].Value;
            var scaled = unit switch
            {
                "亿" => number * 100_000_000d,
                "万" => number * 10_000d,
                _ => number
            };
            if (scaled >= 1 && scaled <= int.MaxValue)
                return (int)Math.Round(scaled);
        }

        return 0;
    }

    private static string ReadOnlineTimeFromText(JsonObject obj)
    {
        foreach (var text in EnumerateStrings(obj))
        {
            var match = OnlineTimeTextPattern.Match(text);
            if (!match.Success)
                continue;
            var normalized = NormalizePublishTime(match.Groups["time"].Value);
            if (!string.IsNullOrWhiteSpace(normalized))
                return normalized;
        }

        return "";
    }

    private static bool IsEpisodeLabel(string? value) =>
        !string.IsNullOrWhiteSpace(value) && EpisodeLabelPattern.IsMatch(value.Trim());

    private static IEnumerable<string> EnumerateStrings(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var property in obj)
                {
                    foreach (var text in EnumerateStrings(property.Value))
                        yield return text;
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    foreach (var text in EnumerateStrings(item))
                        yield return text;
                }
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var raw = value.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(raw))
                    yield return raw.Trim();
                break;
        }
    }

    private static readonly string[] PlayCountKeys =
    [
        "read_count",
        "play_count",
        "play_cnt",
        "series_play_cnt",
        "play_num",
        "read_cnt",
        "view_count"
    ];

    private static int FirstPositiveInt(JsonObject obj, IEnumerable<string> keys, IReadOnlyList<JsonObject> nested)
    {
        foreach (var key in keys)
        {
            var value = ReadPositiveInt(obj, key);
            if (value > 0)
            {
                return value;
            }

            foreach (var child in nested)
            {
                value = ReadPositiveInt(child, key);
                if (value > 0)
                {
                    return value;
                }
            }
        }

        return 0;
    }

    public static int ReadEpisodeTotal(JsonObject obj) => ReadEpisodeTotal(obj, NestedObjects(obj));

    private static int ReadEpisodeTotal(JsonObject obj, IReadOnlyList<JsonObject> nested)
    {
        var lastChapterNumber = ParseLastChapterNumber(FirstMeaningful(obj, LastChapterTitleKeys, nested));
        return lastChapterNumber > 0
            ? lastChapterNumber
            : FirstPositiveInt(obj, EpisodeKeys, nested);
    }

    private static int ParseLastChapterNumber(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return 0;
        }

        var match = LastChapterNumberRegex.Match(title);
        return match.Success && int.TryParse(match.Groups[1].Value, out var parsed)
            ? Math.Max(0, parsed)
            : 0;
    }

    private static int ReadPositiveInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return 0;
        }

        try
        {
            if (node.GetValueKind() == JsonValueKind.Number)
            {
                return Math.Max(0, node.GetValue<int>());
            }

            var text = Meaningful(node.GetValue<string>());
            return int.TryParse(text, out var parsed) ? Math.Max(0, parsed) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static IEnumerable<long> IterTimestamps(string? value)
    {
        var text = Meaningful(value);
        if (text is null)
        {
            yield break;
        }

        if (text.Contains('T', StringComparison.Ordinal))
        {
            if (DateTimeOffset.TryParse(text.Replace("Z", "+00:00", StringComparison.Ordinal), out var iso))
            {
                yield return iso.ToUnixTimeSeconds();
                yield break;
            }
        }

        if (text.Length == 8 && text.All(char.IsDigit) && (text.StartsWith("19", StringComparison.Ordinal) || text.StartsWith("20", StringComparison.Ordinal)))
        {
            if (DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var cacheDate))
            {
                yield return new DateTimeOffset(cacheDate).ToUnixTimeSeconds();
                yield break;
            }
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) && numeric > 0)
        {
            yield return numeric > 1_000_000_000_000 ? numeric / 1000 : numeric;
            yield break;
        }

        foreach (var format in TimeFormats)
        {
            if (DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                yield return new DateTimeOffset(parsed).ToUnixTimeSeconds();
                yield break;
            }
        }

        if (DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var loose))
        {
            yield return new DateTimeOffset(loose).ToUnixTimeSeconds();
        }
    }

    private static string? Meaningful(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text is "0" or "0.0" or "-" or "null" or "None")
        {
            return null;
        }

        return text;
    }

    private static string? ReadString(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        return node.GetValueKind() switch
        {
            JsonValueKind.String => node.GetValue<string>()?.Trim(),
            JsonValueKind.Number => node.ToJsonString(),
            _ => null
        };
    }
}
