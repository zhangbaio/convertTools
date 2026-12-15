using System.Net.Http.Headers;
using System.Text.Json;

namespace TikTokPublisher.Core.Services;

public static partial class TikTokManagementUploadRecordSyncService
{
    public static string ManualSyncDestination => ReadUploadSyncTarget().BaseUrl;

    public static Task<ManagementSeriesSyncResult> SyncMissingSeriesAsync(IEnumerable<ManagementSeriesRecord> records,
        IProgress<string>? progress, CancellationToken ct)
    {
        var target = ReadUploadSyncTarget();
        return SyncMissingSeriesAsync(records, async (path, payload, token) =>
        {
            if (!target.CanSend)
                throw new InvalidOperationException("请先登录软件授权账号，再同步剧集数据。");
            using var request = new HttpRequestMessage(HttpMethod.Post, target.BaseUrl + path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation("X-TT-Account", target.Account);
            request.Headers.TryAddWithoutValidation("X-TT-Machine-Id", target.MachineId);
            request.Headers.TryAddWithoutValidation("X-TT-Token", target.Token);
            request.Content = JsonContent(payload);
            using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"管理系统返回 HTTP {(int)response.StatusCode}。");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        }, progress, ct);
    }

    internal static async Task<ManagementSeriesSyncResult> SyncMissingSeriesAsync(
        IEnumerable<ManagementSeriesRecord> input,
        Func<string, Dictionary<string, object?>, CancellationToken, Task<JsonDocument>> request,
        IProgress<string>? progress, CancellationToken ct)
    {
        var records = ManagementSeriesSync.DistinctRecords(input).ToArray();
        var failed = new List<ManagementSeriesRecord>();
        var issues = new List<string>();
        var accountResults = new Dictionary<(string Platform, string AccountId, string Name), int[]>();
        var added = 0;
        var skipped = 0;
        var index = 0;
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var title = ManagementSeriesSync.Original(record);
            var platform = record.Platform == "tt" ? "TikTok" : "快手";
            var caption = $"{platform} · {record.AccountName} · 《{title}》";
            var accountKey = (platform, record.AccountId, record.AccountName);
            if (!accountResults.TryGetValue(accountKey, out var counts))
                accountResults.Add(accountKey, counts = new int[3]);
            progress?.Report($"{++index}/{records.Length} · {caption}");
            try
            {
                var identity = record.Platform == "tt" ? record.AccountLogin : record.AccountId;
                if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(title))
                    throw new InvalidOperationException("账号标识或剧名缺失，待核对。");
                using var check = await request("/client-api/upload-records/check-duplicates", new()
                {
                    ["platform"] = record.Platform,
                    ["dedupe_scope"] = "tiktok_username",
                    ["tiktok_username"] = identity,
                    ["original_names"] = new[] { title },
                    ["series"] = new[] { new { original_name = title, source_series_id = record.SourceId, episodes = record.Episodes } },
                }, ct).ConfigureAwait(false);
                var result = ReadSuccessfulData(check, "查重失败");
                if (!result.TryGetProperty("duplicates", out var duplicates) || duplicates.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("查重响应缺少结果，待核对。");
                var matchingTitle = duplicates.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String &&
                    string.Equals(value.GetString(), title, StringComparison.OrdinalIgnoreCase));
                var hasIdCheck = result.TryGetProperty("series_matches", out var matches) &&
                    matches.ValueKind == JsonValueKind.Array && matches.GetArrayLength() == 1;
                var exists = hasIdCheck ? matches[0].ValueKind == JsonValueKind.True : matchingTitle;
                if (!exists && matchingTitle)
                    throw new InvalidOperationException("管理系统已有同名记录，剧集标识待核对。");
                if (exists)
                {
                    skipped++;
                    counts[1]++;
                    continue;
                }

                using var written = await request("/client-api/upload-records/batch",
                    new() { ["records"] = new[] { ManagementSeriesSync.Payload(record) } }, ct).ConfigureAwait(false);
                var saved = ReadSuccessfulData(written, "补录失败");
                if (saved.TryGetProperty("failed", out var errors) && errors.TryGetInt32(out var count) && count > 0)
                    throw new InvalidOperationException("管理系统未接受该剧集。");
                if (saved.TryGetProperty("updated", out var updated) && updated.TryGetInt32(out var updates) && updates > 0)
                {
                    skipped++;
                    counts[1]++;
                }
                else
                {
                    added++;
                    counts[0]++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                issues.Add($"{caption}：{(ex is OperationCanceledException ? "请求超时，请重试。" : ex.Message)}");
                failed.Add(record);
                counts[2]++;
            }
        }
        var accountSummaries = accountResults.Select(entry =>
            $"{entry.Key.Platform} · {entry.Key.Name}　新增 {entry.Value[0]}，跳过 {entry.Value[1]}，待处理 {entry.Value[2]}").ToArray();
        return new(added, skipped, issues, failed, accountSummaries);
    }

    private static JsonElement ReadSuccessfulData(JsonDocument response, string fallback)
    {
        var root = response.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var ok) &&
            ok.ValueKind == JsonValueKind.True && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            return data;
        throw new InvalidOperationException(root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString() ?? fallback : fallback);
    }
}
