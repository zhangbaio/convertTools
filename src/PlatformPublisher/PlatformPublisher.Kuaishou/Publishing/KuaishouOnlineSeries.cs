using System.Text.Json;
using PlatformPublisher.Common.Models;


namespace PlatformPublisher.Kuaishou.Publishing;

public sealed record KuaishouOnlineSeries(string Id, string Title, string Cover, string Sale, string Audit,
    string Reason, string Category, string Created, bool CanShelf, bool Editable)
{
    public string ReasonNotice { get; init; } = "正在读取拒审原因…";
    public string DisplayReason => Reason.Length > 0 ? Reason : Rejected ? ReasonNotice : "—";
    public bool Rejected => Audit == "审核未通过";
    public bool Rewrite => Reason.Contains("剧名") || Reason.Contains("简介") || Reason.Contains("短剧名称");
    public bool Artwork => Rewrite || Reason.Contains("海报") || Reason.Contains("短剧封面");
    public bool Letter => Reason.Contains("承诺函");
    public bool Organization => Reason.Contains("制作机构");
    public bool CanRepair => Rejected && Editable && (Artwork || Letter || Organization) &&
        !Reason.Contains("审核超时") && !Reason.Contains("视频") && !Reason.Contains("分集") && !Reason.Contains("单集");
    public string Plan
    {
        get
        {
            if (Reason.Contains("视频") || Reason.Contains("分集") || Reason.Contains("单集"))
                return "核对分集信息，在详情中选择问题集并补传修正视频";
            if (!Editable) return "平台未开放编辑，请到新平台核验";
            if (Reason.Contains("审核超时")) return "请在新平台核对售卖版本后重新提审";
            var steps = new List<string>();
            if (Reason.Contains("承诺函")) steps.Add("替换账号承诺函 PDF");
            if (Reason.Contains("制作机构")) steps.Add("更新制作机构");
            if (Rewrite) steps.Add("AI 改写剧名、简介并生成海报");
            if (!Rewrite && Artwork) steps.Add("重新生成海报");

            return (steps.Count == 0 ? "核实平台审核原因" : string.Join("、", steps));
        }
    }
}

public sealed record KuaishouOnlineEpisode(string Id, string VideoId, string Label)
{
    public override string ToString() => Label;
}

public sealed record KuaishouOnlineDetails(string Description, IReadOnlyList<KuaishouOnlineEpisode> Episodes);

public sealed partial class KuaishouOnlineSeriesService(KuaishouPersonalConfig config, PublishPlatform platform,
    Func<(KuaishouPublishInfoAiSettings Text, KuaishouPosterSettings Poster)> aiSettings)
{
    public KuaishouManualShelfService Shelf { get; } = config.ResolveUploadPortal() == KuaishouOperatorPortal.Native
        ? new(config, platform) : throw new InvalidOperationException("线上剧集仅支持新平台，请在发布配置中切换接口站点。");
    public string Account => string.IsNullOrWhiteSpace(config.KuaishouNickname) ? config.KuaishouId : config.KuaishouNickname;

    internal KuaishouOnlineScope Scope => new(config.StorageAccountId, platform, config.KuaishouId?.Trim() ?? "");

    internal async Task<IReadOnlyList<KuaishouOnlineSeries>> ListAsync(Action<KuaishouOnlineSeries[], int> page, CancellationToken ct)
    {
        using var gateway = await Shelf.OpenAsync(ct);
        return await ReadAsync(gateway, null, ct, page);
    }

    internal static async Task<IReadOnlyList<KuaishouOnlineSeries>> ReadAsync(IKuaishouKdjGateway gateway,
        IProgress<int>? progress, CancellationToken ct, Action<KuaishouOnlineSeries[], int>? onPage = null)
    {
        var rows = new Dictionary<string, KuaishouOnlineSeries>();
        const int size = 20;
        int expected = 0;
        for (int page = 1; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            var data = await PostAsync(gateway, KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath,
                JsonSerializer.Serialize(new { pageQueryParam = new { pageIndex = page, pageSize = size } }), ct);
            var items = Field(data, "data");
            if (items.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("快手剧集列表响应不完整，请刷新。");
            var batch = new List<KuaishouOnlineSeries>(size);
            foreach (var item in items.EnumerateArray())
            {
                var row = Parse(item);
                if (rows.TryAdd(row.Id, row)) batch.Add(row);
            }
            progress?.Report(rows.Count);
            var total = Number(data, "totalCount", "total");
            if (total == 0) total = Number(Field(data, "pageResult"), "totalCount", "total");
            if (total > 0) expected = total;
            ct.ThrowIfCancellationRequested();
            onPage?.Invoke(batch.ToArray(), expected);
            if (expected > 0 ? rows.Count >= expected : items.GetArrayLength() < size) break;
            if (batch.Count == 0)
                throw new InvalidOperationException("平台返回重复页或缺页，请重新刷新。");
        }
        return rows.Values.ToArray();
    }

    internal static KuaishouOnlineSeries Parse(JsonElement item)
    {
        var id = Text(item, "seriesId");
        if (!long.TryParse(id, out var value) || value <= 0 || !id.All(char.IsAsciiDigit))
            throw new InvalidOperationException("快手剧集 ID 无效。");
        var sale = Number(item, "seriesStatus");
        var audit = Number(item, "seriesAuditStatus");
        var status = audit switch
        {
            4 => "审核通过",
            5 => "审核未通过",
            1 => "待提交",
            2 => "审核中",
            _ => Text(item, "seriesAuditStatusDesc", "auditStatusDesc") is { Length: > 0 } desc ? desc : $"状态 {audit}"
        };
        var selling = sale switch
        {
            1 => "已上架", 2 => "已下架", 3 => "待上架",
            _ => Text(item, "seriesStatusDesc", "sellingStatusDesc") is { Length: > 0 } desc ? desc : $"状态 {sale}"
        };
        var reasons = new List<string>
        {
            Text(item, "rejectReason", "auditFailReason", "seriesAuditReason", "auditReason", "failReason"),
            Text(Field(item, "failReasonSummary"), "reviewReason"),
            Text(Field(item, "failReasonSummary"), "uploadReason"),
            Text(Field(item, "checkReasonDisplayInfo"), "rejectReason")
        };
        var failed = Field(Field(item, "checkReasonDisplayInfo"), "episodeDisplayInfos");
        if (failed.ValueKind == JsonValueKind.Array)
            foreach (var ep in failed.EnumerateArray())
                reasons.Add($"分集 {Text(ep, "episodeId")} {Text(ep, "rejectReason")}");
        var category = Text(item, "seriesContentTypeDesc", "contentTypeDesc", "contentTypeName");
        if (category == "") category = Text(item, "seriesContentType") switch { "2" => "漫剧", "1" => "真人剧", _ => "—" };
        var created = Text(item, "createTime", "createdAt", "createDate", "createTimeStr");
        if (long.TryParse(created, out var stamp) && stamp is > 0 and < 253402300800000)
            created = (stamp > 9999999999 ? DateTimeOffset.FromUnixTimeMilliseconds(stamp)
                : DateTimeOffset.FromUnixTimeSeconds(stamp)).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        var canShelf = KuaishouNativeShelfApiClient.ParseRow(item).CanShelf;
        return new(id, Text(item, "seriesName", "courseName", "miniSeriesTitle"),
            Text(item, "coverImgUrl", "coverUrl", "seriesCoverUrl", "courseCoverUrl", "coverImg", "posterImgUrl"),
            selling, status, string.Join("；", reasons.Where(x => x.Length > 0).Distinct()), category, created, canShelf, audit == 5 && Field(item, "canEdit").ValueKind == JsonValueKind.True);
    }

    public async Task<KuaishouOnlineDetails> DetailsAsync(string id, CancellationToken ct)
    {
        using var gateway = await Shelf.OpenAsync(ct);
        var payload = JsonSerializer.Serialize(new { seriesId = long.Parse(id) });
        var root = KuaishouNativeDraftClient.ApiRoot + "/content/manage/info/";
        var info = await PostAsync(gateway, root + "baseInfo", payload, ct);
        var data = await PostAsync(gateway, root + "episodeInfo", payload, ct);
        foreach (var part in new[] { info, data })
            if (Text(part, "seriesId") != id)
                throw new InvalidOperationException("平台返回的剧集身份不匹配。");
        var list = Field(data, "episodeInfoList");
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("未返回分集列表。");
        return new(Text(info, "description", "courseDescription", "seriesDescription"),
            list.EnumerateArray().Select((ep, i) => new KuaishouOnlineEpisode(Text(ep, "episodeId"), Text(ep, "videoResourceId"),
                $"第 {Text(ep, "episodeSeqNo") switch { "" => (i + 1).ToString(), var n => n }} 集  {Text(ep, "episodeTitle", "title")}   ID {Text(ep, "episodeId")}   视频 {Text(ep, "videoResourceId", "videoId")}   {Text(ep, "auditStatusDesc", "auditStatus")} {Text(ep, "rejectReason")}")).ToArray());
    }

    private static async Task<JsonElement> PostAsync(IKuaishouKdjGateway gateway, string url, string payload, CancellationToken ct)
    {
        using var response = JsonDocument.Parse(await gateway.PostJsonAsync(url, payload, ct));
        KuaishouSeriesDraft.EnsureSuccess(response.RootElement);
        var data = Field(response.RootElement, "data");
        return data.ValueKind == JsonValueKind.Undefined ? default : data.Clone();
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var field) ? field : default;

    private static int Number(JsonElement obj, params string[] keys) =>
        int.TryParse(Text(obj, keys), out var number) ? number : 0;

    private static string Text(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            var field = Field(obj, key);
            if (field.ValueKind is JsonValueKind.String or JsonValueKind.Number && field.ToString().Trim() is { Length: > 0 } s)
                return s;
        }
        return "";
    }
}
