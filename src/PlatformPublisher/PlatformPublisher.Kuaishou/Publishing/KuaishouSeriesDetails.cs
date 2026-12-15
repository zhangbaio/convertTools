using System.Text.Json;
using Series = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed record KuaishouOnlineEpisode(string Id, string VideoId, int Number, string Title, string Cover,
    string Status, string Reason, string Uploaded, string Duration)
{
    public string Label => $"第 {Number} 集   {Title}   ID {Id}   视频 {VideoId}";
    public bool Abnormal => Reason.Length > 0 || Uploaded == "否" || Status.Contains("未通过") ||
        Status.Contains("失败") || Status.Contains("拒") || Status.Contains("驳回") || Status.Contains("不通过");
}

internal sealed record KuaishouSeriesInfo(string Description, string Category, string Tags, string Revenue,
    string Promotion, string Price, string Finished, string Deadline, string Created, string Updated, int Total);

internal sealed record KuaishouAuditInfo(Series Series, string Review, string Upload, string Disposal,
    IReadOnlyDictionary<string, string> EpisodeReasons);

internal sealed record KuaishouEpisodeList(KuaishouOnlineEpisode[] Rows, string Warning);

public sealed partial class KuaishouOnlineSeriesService
{
    private const string ContentRoot = KuaishouNativeDraftClient.ApiRoot + "/content/";

    internal static async Task<Series> ReadCurrentAsync(IKuaishouKdjGateway gateway, string id, CancellationToken ct)
    {
        var data = await PostAsync(gateway, ContentRoot + "query/list", JsonSerializer.Serialize(new
        {
            seriesIdList = new[] { long.Parse(id) }, pageQueryParam = new { pageIndex = 1, pageSize = 5 }
        }), ct);
        var item = Field(data, "data").EnumerateArray().SingleOrDefault(x => Text(x, "seriesId") == id);
        if (item.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("未找到当前账号的剧集。");
        var series = Parse(item);
        if (gateway.ShelfSkips is not { } store) return series;
        var matches = await store.MatchAsync([KuaishouNativeShelfApiClient.ParseRow(item).Observation], ct);
        return series.ShelfStatus == KuaishouNativeShelfApiClient.Offline && matches.TryGetValue(series.Id, out var entry)
            ? series with { CanShelf = false, ShelfBlock = $"自动跳过 · {entry.Reason}", Remembered = entry }
            : series;
    }

    internal static async Task<KuaishouSeriesInfo> ReadInfoAsync(IKuaishouKdjGateway gateway, string id, CancellationToken ct)
    {
        var data = await PostAsync(gateway, ContentRoot + "query/detail/base",
            JsonSerializer.Serialize(new { seriesId = long.Parse(id) }), ct);
        var info = Field(data, "contentBaseInfoVO");
        if (Text(info, "seriesId") != id) throw new InvalidOperationException("平台返回的剧集身份不匹配。");
        string Options(string key)
        {
            var values = Field(info, key);
            return values.ValueKind == JsonValueKind.Array
                ? string.Join(" / ", values.EnumerateArray().Select(x => Text(x, "desc")).Where(s => s.Length > 0)) : "";
        }
        return new(Text(info, "seriesDesc"), Text(info, "episodeTypeDesc"), Text(info, "contentTagDesc"),
            Options("seriesRevenueList").ToUpperInvariant(), Options("seriesPromotionList"), Text(info, "priceDesc"),
            Field(info, "isFinished").ToString() switch { "1" or "True" => "是", "0" or "False" => "否", _ => "" },
            DisplayTime(Text(info, "cooperationEndTime")), DisplayTime(Text(info, "createTime")),
            DisplayTime(Text(info, "updateTime")), Number(info, "episodeCount"));
    }

    private static string DisplayTime(string value)
    {
        if (!long.TryParse(value, out var stamp)) return value;
        if (stamp <= 0 || stamp >= 253402300800000) return "";
        return (stamp > 9999999999 ? DateTimeOffset.FromUnixTimeMilliseconds(stamp)
            : DateTimeOffset.FromUnixTimeSeconds(stamp)).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    internal static async Task<KuaishouAuditInfo> ReadAuditInfoAsync(IKuaishouKdjGateway gateway, Series row, CancellationToken ct)
    {
        if (!row.Rejected) return new(row, row.Reason, row.UploadFailure, row.Disposal, new Dictionary<string, string>());
        var data = await PostAsync(gateway, ContentRoot + "manage/info/auditFailReason",
            JsonSerializer.Serialize(new { seriesId = long.Parse(row.Id) }), ct);
        var updated = ParseAudit(row, data);
        var series = Field(data, "seriesFailReason");
        var reasons = new Dictionary<string, string>();
        var list = Field(data, "episodeFailReasonList");
        if (list.ValueKind == JsonValueKind.Array)
            foreach (var ep in list.EnumerateArray())
            {
                var reason = Text(ep, "failReason", "rejectReason", "auditFailReason");
                if (reason.Length == 0) continue;
                if (Text(ep, "episodeId") is { Length: > 0 } id) reasons[id] = reason;
                else if (Text(ep, "episodeSeqNo", "episodeNo") is { Length: > 0 } seq) reasons["#" + seq] = reason;
            }
        var review = Text(series, "failReason");
        var upload = Text(series, "uploadFailReason", "uploadReason");
        var disposal = Text(series, "disposeReason", "punishReason");
        return new(updated, review.Length > 0 ? review : updated.DisplayReason,
            upload.Length > 0 ? upload : row.UploadFailure, disposal.Length > 0 ? disposal : row.Disposal, reasons);
    }

    internal static async Task<KuaishouEpisodeList> ReadEpisodesAsync(IKuaishouKdjGateway gateway, string id, CancellationToken ct)
    {
        var seriesId = long.Parse(id);
        var rows = new Dictionary<string, JsonElement>();
        var warning = "";
        try
        {
            for (int page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                var data = await PostAsync(gateway, ContentRoot + "query/detail/episodes",
                    JsonSerializer.Serialize(new { seriesId, pageQueryParam = new { pageIndex = page, pageSize = 100 } }), ct);
                if (Text(data, "seriesId") is { Length: > 0 } actual && actual != id)
                    throw new InvalidOperationException("分集列表的剧集 ID 不匹配。");
                int before = rows.Count;
                foreach (var ep in Field(data, "data").EnumerateArray())
                    if (Text(ep, "episodeId") is { Length: > 0 } key) rows.TryAdd(key, ep);
                var total = Number(data, "totalCount");
                if (total > 0 ? rows.Count >= total : Field(data, "hasMore").ValueKind != JsonValueKind.True) break;
                if (rows.Count == before) throw new InvalidOperationException("分集列表重复或缺页。");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            rows.Clear();
            warning = $"分集审核信息加载失败，显示上传资料 · {ex.Message}";
        }

        var uploads = new Dictionary<string, JsonElement>();
        try
        {
            var data = await PostAsync(gateway, ContentRoot + "manage/info/episodeInfo",
                JsonSerializer.Serialize(new { seriesId }), ct);
            if (Text(data, "seriesId") != id) throw new InvalidOperationException("上传资料的剧集 ID 不匹配。");
            foreach (var ep in Field(data, "episodeInfoList").EnumerateArray())
                if (Text(ep, "episodeId") is { Length: > 0 } key) uploads.TryAdd(key, ep);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (rows.Count == 0) throw new InvalidOperationException($"{warning} 上传资料读取失败 · {ex.Message}", ex);
            warning = $"上传资料读取失败 · {ex.Message}";
        }
        return new(rows.Keys.Union(uploads.Keys).Select(key => Episode(key, rows.GetValueOrDefault(key),
            uploads.GetValueOrDefault(key))).OrderBy(ep => ep.Number).ToArray(), warning);
    }

    private static KuaishouOnlineEpisode Episode(string id, JsonElement ep, JsonElement upload)
    {
        string Pick(string name, string alternative) => Text(ep, name) is { Length: > 0 } value ? value : Text(upload, alternative);
        var video = Text(upload, "videoResourceId");
        var uploaded = long.TryParse(video, out var resource) && resource > 0 || Pick("videoUrl", "videoPreviewUrl").Length > 0
            ? "是" : upload.ValueKind == JsonValueKind.Object ? "否" : "—";
        int ms = Number(ep, "videoDuration");
        if (ms <= 0) ms = Number(upload, "videoDuration");
        var number = Number(ep, "episodeSeqNo");
        return new(id, video, number > 0 ? number : Number(upload, "episodeSeqNo"), Pick("episodeName", "episodeTitle"),
            Pick("episodeCover", "coverImgUrl"), Text(ep, "auditStatusDesc"), Text(ep, "auditReason", "failReason"),
            uploaded, ms > 0 ? $"{ms / 60000:00}:{ms / 1000 % 60:00}" : "—");
    }
}
