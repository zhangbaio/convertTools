using System.Text.Json;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed partial class KuaishouOnlineSeriesService
{
    public async Task<KuaishouOnlineSeries[]> WithReasonsAsync(KuaishouOnlineSeries[] rows, CancellationToken ct)
    {
        if (!rows.Any(x => x.Rejected && x.Reason.Length == 0)) return rows;
        using var gateway = await Shelf.OpenAsync(ct);
        return await WithReasonsAsync(gateway, rows, ct);
    }

    internal static async Task<KuaishouOnlineSeries[]> WithReasonsAsync(IKuaishouKdjGateway gateway,
        KuaishouOnlineSeries[] rows, CancellationToken ct)
    {
        var result = rows.ToArray();
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (i, token) =>
            {
                try
                {
                    result[i] = await ReadReasonAsync(gateway, rows[i], token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is InvalidOperationException or HttpRequestException or IOException or JsonException or OperationCanceledException or TimeoutException)
                {
                    // Preserve the list and retry the missing reason on the next visit.
                    result[i] = rows[i] with { ReasonNotice = "拒审原因加载失败，请刷新重试" };
                }
            });
        return result;
    }

    private static async Task<KuaishouOnlineSeries> ReadReasonAsync(IKuaishouKdjGateway gateway,
        KuaishouOnlineSeries row, CancellationToken ct)
    {
        if (!row.Rejected || row.Reason.Length != 0) return row;
        var data = await PostAsync(gateway, KuaishouNativeDraftClient.ApiRoot + "/content/manage/info/auditFailReason",
            JsonSerializer.Serialize(new { seriesId = long.Parse(row.Id) }), ct);
        return ParseAudit(row, data);
    }

    internal static KuaishouOnlineSeries ParseAudit(KuaishouOnlineSeries row, JsonElement data)
    {
        var series = Field(data, "seriesFailReason");
        if (Text(data, "seriesId") is { Length: > 0 } id && id != row.Id ||
            Text(series, "title") is { Length: > 0 } title && row.Title.Length > 0 && title != row.Title)
            throw new InvalidOperationException("拒审信息与当前剧集不匹配，请刷新。");
        var reasons = new List<string>();
        if (Text(series, "failReason") is { Length: > 0 } reason) reasons.Add(reason);
        var episodes = Field(data, "episodeFailReasonList");
        if (episodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var episode in episodes.EnumerateArray())
            {
                var message = Text(episode, "failReason", "rejectReason", "auditFailReason");
                if (message.Length == 0) continue;
                var number = Text(episode, "episodeSeqNo", "episodeNo");
                var label = number.Length > 0 ? $"第 {number} 集" : Text(episode, "title", "episodeTitle", "episodeId");
                reasons.Add($"分集 {label}：{message}");
            }
        }
        return row with
        {
            Reason = string.Join("；", reasons.Distinct()),
            ReasonNotice = reasons.Count == 0 ? "平台未返回拒审原因" : ""
        };
    }
}
