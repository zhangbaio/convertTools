using System.Globalization;
using System.Text.Json;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed partial class KuaishouNativeShelfApiClient(IKuaishouKdjGateway gateway)
{
    internal const string ChangeStatusPath = "/content/manage/changeStatus";
    internal const int Published = 4;
    internal const int Rejected = 5;
    internal const int Online = 1;
    internal const int Offline = 2;
    internal const int GoingOnline = 3;
    private static readonly SemaphoreSlim[] ShelfGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    internal readonly record struct Series(long Id, string Title, int AuditStatus, int ShelfStatus, bool CanChangeStatus, bool Scheduled, string Version = "")
    {
        internal SavedShelfSkip? Remembered { get; init; }
        internal ShelfObservation Observation => new(Id.ToString(CultureInfo.InvariantCulture), Title, Version,
            ShelfStatus == Online, AuditStatus is 1 or 2 or Rejected);
        public bool CanShelf => BlockReason.Length == 0;
        public string BlockReason => ShelfStatus == Online ? "已上架" :
            ShelfStatus == GoingOnline ? "上架中" :
            Remembered != null ? $"自动跳过 · {Remembered.Reason}" :
            AuditStatus != Published ? "尚未审核通过" :
            Scheduled ? "已预约上架，请先在平台取消预约" :
            ShelfStatus != Offline ? "当前售卖状态不支持上架" :
            !CanChangeStatus ? "平台未开放上架权限" : "";
    }

    internal Task<(Series[] Rows, int Raw)> ListOfflinePageAsync(int page, int pageSize, CancellationToken ct) =>
        ListAsync(new { seriesStatus = Offline, seriesAuditStatus = Published, pageQueryParam = new { pageIndex = page, pageSize } }, ct);

    internal async Task<Series?> ReadAsync(long id, CancellationToken ct)
    {
        var (rows, _) = await ListAsync(new { seriesIdList = new[] { id }, pageQueryParam = new { pageIndex = 1, pageSize = 5 } }, ct);
        var row = rows.SingleOrDefault(row => row.Id == id);
        return row.Id > 0 ? row : null;
    }

    internal async Task<bool> SetOnlineAsync(long id, CancellationToken ct)
        => await TrySetOnlineAsync(id, ct)
            ?? throw new InvalidOperationException($"快手新版短剧 {id} 的当前状态不允许上架。");

    internal async Task<bool?> TrySetOnlineAsync(long id, CancellationToken ct)
    {
        var gate = ShelfGates[(int)((ulong)id % (ulong)ShelfGates.Length)];
        await gate.WaitAsync(ct);
        try
        {
            var before = await ReadAsync(id, ct);
            if (before?.ShelfStatus == Online)
                return false;
            if (before?.ShelfStatus == GoingOnline) throw new ShelfBlockedException("上架中，请等待平台生效");
            if (before is { Remembered: not null } blocked) throw new ShelfBlockedException(blocked.BlockReason);
            if (before is not { CanShelf: true })
                return null;
            await SubmitAsync(before.Value, ct);
            if ((await ReadAsync(id, ct))?.ShelfStatus != Online)
                throw new InvalidOperationException($"快手新版尚未确认短剧 {id} 已上架，下次先核对状态。");
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SubmitAsync(Series row, CancellationToken ct)
    {
        var response = await gateway.PostJsonResponseAsync(KuaishouNativeDraftClient.ApiRoot + ChangeStatusPath,
            JsonSerializer.Serialize(new { seriesId = row.Id, online = true }), ct);
        using var body = JsonDocument.Parse(response);
        if (!KuaishouSeriesDraft.IsSuccess(body.RootElement))
        {
            var reason = KuaishouSeriesDraft.ReadMessage(body.RootElement);
            if (KuaishouShelfSkipStore.ExplicitRefusal(reason))
            {
                var saved = gateway.ShelfSkips is { } store
                    ? await store.RememberAsync(row.Observation, body.RootElement, reason) : null;
                throw new ShelfBlockedException($"自动跳过 · {reason}", saved);
            }
        }
        KuaishouSeriesDraft.EnsureSuccess(body.RootElement);
    }

    private async Task<(Series[] Rows, int Raw)> ListAsync(object filter, CancellationToken ct)
    {
        var response = await gateway.PostJsonAsync(KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath,
            JsonSerializer.Serialize(filter), ct);
        using var body = JsonDocument.Parse(response);
        KuaishouSeriesDraft.EnsureSuccess(body.RootElement);
        if (Property(Property(body.RootElement, "data"), "data") is not { ValueKind: JsonValueKind.Array } list)
            throw new InvalidOperationException("快手新版短剧列表响应缺少数据。");
        var rows = list.EnumerateArray().Select(ParseRow).Where(row => row.Id > 0).ToArray();
        if (gateway.ShelfSkips is { } skips)
        {
            var saved = await skips.MatchAsync(rows.DistinctBy(x => x.Id).Select(x => x.Observation), ct);
            for (var i = 0; i < rows.Length; i++)
                if (saved.TryGetValue(rows[i].Observation.Id, out var match))
                    rows[i] = rows[i] with { Remembered = match };
        }
        return (rows, list.GetArrayLength());
    }

    internal static Series ParseRow(JsonElement row) => new Series(
            Number(row, "seriesId"), Property(row, "seriesName").ToString(), (int)Number(row, "seriesAuditStatus"),
            (int)Number(row, "seriesStatus"), Property(row, "canOnlineOffline").ValueKind == JsonValueKind.True,
            Property(row, "scheduleOnlineTime").ToString().Trim() is not ("" or "0"), Property(row, "updateTime").ToString());

    private static JsonElement Property(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

    private static long Number(JsonElement row, string key) =>
        long.TryParse(Property(row, key).ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
}
