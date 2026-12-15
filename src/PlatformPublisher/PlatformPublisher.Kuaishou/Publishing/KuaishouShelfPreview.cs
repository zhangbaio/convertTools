using System.Collections.Concurrent;
using System.Text.Json;
using PlatformPublisher.Common.Models;
using Row = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;
using Native = PlatformPublisher.Kuaishou.Publishing.KuaishouNativeShelfApiClient;

namespace PlatformPublisher.Kuaishou.Publishing;

internal enum ShelfDecision { Online, Pending, Skipped, Failed }
internal sealed record ShelfDetail(Row Row, ShelfDecision Decision, string Message, SavedShelfSkip? Saved = null);
internal sealed record KuaishouShelfPreview(KuaishouOperatorIdentity Identity, PublishPlatform Platform,
    bool All, Row[] Targets, ShelfDetail[] Skipped);

public sealed partial class KuaishouOnlineSeriesService
{
    internal async Task<KuaishouShelfPreview> PreviewShelfAsync(Row[]? selected, CancellationToken ct)
    {
        var (session, identity) = await Shelf.OpenVerifiedAsync(ct);
        using (session) return await PreviewShelfAsync(session, identity, platform, selected, ct);
    }

    internal static async Task<KuaishouShelfPreview> PreviewShelfAsync(IKuaishouKdjGateway gateway,
        KuaishouOperatorIdentity identity, PublishPlatform edition, Row[]? selected, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(identity.UserId))
            throw new InvalidOperationException("无法核实当前账号 UID，请重新登录。");
        Native.PrunePending();
        var rows = new Dictionary<string, Row>();
        var skipped = new List<ShelfDetail>();
        if (selected == null)
        {
            var results = await ReadAsync(gateway, null, ct, request: (page, size) =>
                JsonSerializer.Serialize(new
                {
                    seriesStatus = Native.Offline, seriesAuditStatus = Native.Published,
                    pageQueryParam = new { pageIndex = page, pageSize = size }
                }));
            foreach (var row in results)
                if (row.ShelfStatus == Native.Offline) rows[row.Id] = row;
        }
        else
        {
            foreach (var group in selected.DistinctBy(x => x.Id).Chunk(20))
            {
                var ids = group.Select(x => long.Parse(x.Id)).ToArray();
                var results = await ReadAsync(gateway, null, ct, request: (page, size) =>
                    JsonSerializer.Serialize(new { seriesIdList = ids, pageQueryParam = new { pageIndex = page, pageSize = size } }));
                var current = results.ToDictionary(x => x.Id);
                foreach (var item in group)
                {
                    if (current.TryGetValue(item.Id, out var row)) rows.Add(row.Id, row);
                    else skipped.Add(new(item, ShelfDecision.Skipped, "当前账号未查到该剧集"));
                }
            }
        }

        var targets = new List<Row>();
        foreach (var row in rows.Values)
        {
            if (row.ShelfStatus is Native.Online or Native.GoingOnline) continue;
            if (!row.CanShelf) skipped.Add(new(row, ShelfDecision.Skipped, row.ShelfBlock, row.Remembered));
            else if (Native.IsAwaitingConfirmation(identity.UserId, row.Id))
                skipped.Add(new(row, ShelfDecision.Pending, "刚提交过上架请求，请刷新核对售卖状态"));
            else targets.Add(row);
        }
        return new(identity, edition, selected == null, targets.ToArray(), skipped.ToArray());
    }

    internal async Task ReleaseSkipAsync(KuaishouShelfPreview plan, SavedShelfSkip saved, CancellationToken ct)
    {
        var (session, identity) = await Shelf.OpenVerifiedAsync(ct);
        using (session)
        {
            if (identity.UserId != plan.Identity.UserId || platform != plan.Platform || session.ShelfSkips == null)
                throw new InvalidOperationException("无法核实原账号，请重新打开上架窗口。");
            await session.ShelfSkips.ReleaseAsync(saved, ct);
        }
    }

    internal async Task ExecuteShelfAsync(KuaishouShelfPreview plan, Action<ShelfDetail> report, CancellationToken ct)
    {
        var (session, identity) = await Shelf.OpenVerifiedAsync(ct);
        using (session) await ExecuteVerifiedAsync(session, identity, platform, plan, report, ct);
    }

    internal static async Task ExecuteVerifiedAsync(IKuaishouKdjGateway gateway, KuaishouOperatorIdentity identity,
        PublishPlatform edition, KuaishouShelfPreview plan, Action<ShelfDetail> report, CancellationToken ct)
    {
        if (identity.UserId != plan.Identity.UserId || edition != plan.Platform)
            throw new InvalidOperationException("登录账号已变化，请重新核对上架名单。");
        var client = new Native(gateway);
        foreach (var row in plan.Targets)
        {
            ct.ThrowIfCancellationRequested();
            var result = await client.SubmitConfirmedAsync(identity.UserId, row, ct);
            report(result);
        }
    }
}

internal sealed partial class KuaishouNativeShelfApiClient
{
    // A delayed platform update must not turn a second manual click into another submission.
    private static readonly ConcurrentDictionary<(string User, string Series), DateTimeOffset> Pending = new();

    internal static void PrunePending()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in Pending)
            if (item.Value <= now) Pending.TryRemove(item);
    }

    internal static bool IsAwaitingConfirmation(string user, string series) =>
        Pending.TryGetValue((user, series), out var until) && until > DateTimeOffset.UtcNow;

    internal async Task<ShelfDetail> SubmitConfirmedAsync(string user, Row target, CancellationToken ct)
    {
        var id = long.Parse(target.Id);
        var gate = ShelfGates[(int)((ulong)id % (ulong)ShelfGates.Length)];
        await gate.WaitAsync(ct);
        var key = (user, target.Id);
        try
        {
            var current = await ReadAsync(id, ct);
            if (current is not { } row)
                return new(target, ShelfDecision.Skipped, "未找到剧集");
            if (row.ShelfStatus == GoingOnline) return new(target, ShelfDecision.Pending, "上架中，请等待平台生效");
            if (!row.CanShelf) return new(target, ShelfDecision.Skipped, row.BlockReason, row.Remembered);
            if (row.Title != target.Title) return new(target, ShelfDecision.Skipped, "剧名已变化，请重新核对");
            if (IsAwaitingConfirmation(user, target.Id))
                return new(target, ShelfDecision.Pending, "已提交过请求，请刷新核对");
            ct.ThrowIfCancellationRequested();
            Pending[key] = DateTimeOffset.UtcNow.AddMinutes(5);
            var accepted = false;
            try
            {
                await SubmitAsync(row, ct);
                accepted = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TimeoutException or OperationCanceledException)
            {
                // A lost response is ambiguous. Only read status, never replay the write.
            }
            catch
            {
                Pending.TryRemove(key, out _);
                throw;
            }
            try
            {
                if (!ct.IsCancellationRequested && (await ReadAsync(id, ct))?.ShelfStatus == Online)
                {
                    Pending.TryRemove(key, out _);
                    return new(target, ShelfDecision.Online, "已上架");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new(target, ShelfDecision.Pending, $"上架结果待核对 · {ex.Message}");
            }
            return new(target, ShelfDecision.Pending, accepted
                ? "平台已接受提交，上架可能延迟，请刷新售卖状态"
                : "未收到明确提交结果，请刷新售卖状态，勿重复提交");
        }
        catch (ShelfBlockedException ex)
        {
            return new(target, ShelfDecision.Skipped, ex.Message, ex.Saved);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            return new(target, ShelfDecision.Failed, ex.Message);
        }
        finally { gate.Release(); }
    }
}
