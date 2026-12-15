using System.Globalization;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed record KuaishouShelfTarget(string SeriesId, string Title, string SkipReason = "");

public enum KuaishouShelfOutcome { Online, Skipped, Failed }

public sealed record KuaishouShelfResult(KuaishouShelfTarget Target, KuaishouShelfOutcome Outcome, string Message);

public sealed class KuaishouManualShelfService(KuaishouPersonalConfig config, PublishPlatform platform)
{
    public KuaishouOperatorPortal Portal { get; } = config.ResolveUploadPortal();

    public async Task<IReadOnlyList<KuaishouShelfTarget>> ListAsync(CancellationToken ct)
    {
        using var gateway = await OpenAsync(ct);
        return await ListAsync(gateway, Portal, ct);
    }

    public async Task<IReadOnlyList<KuaishouShelfResult>> SetOnlineAsync(IReadOnlyList<KuaishouShelfTarget> targets,
        IProgress<int>? progress, CancellationToken ct)
    {
        using var gateway = await OpenAsync(ct);
        return await SetOnlineAsync(gateway, Portal, targets, progress, ct);
    }

    internal async Task<KuaishouApiSession> OpenAsync(CancellationToken ct) =>
        (await OpenVerifiedAsync(ct)).Session;

    internal async Task<(KuaishouApiSession Session, KuaishouOperatorIdentity Identity)> OpenVerifiedAsync(CancellationToken ct)
    {
        var native = Portal == KuaishouOperatorPortal.Native;
        var gateway = KuaishouApiSession.Open(config.SessionAuthStatePath, native ? KuaishouNativeDraftClient.EntryUrl : null);
        try
        {
            if (native)
                return (gateway, await new KuaishouNativeDraftClient(gateway).CheckAccountAsync(config, platform, ct));
            else
            {
                var expected = KuaishouOperatorIdentity.FromConfiguration(config.KuaishouId, config.KuaishouNickname);
                var current = KuaishouOperatorIdentity.Parse(await gateway.GetAsync(KuaishouApiSession.OperatorIdentityUrl, ct));
                if (current is null || !current.Matches(expected))
                    throw new InvalidOperationException("无法核实快手旧平台登录账号，请核对快手昵称并重新登录。");
                return (gateway, current);
            }
        }
        catch
        {
            gateway.Dispose();
            throw;
        }
    }

    internal static async Task<IReadOnlyList<KuaishouShelfTarget>> ListAsync(
        IKuaishouKdjGateway gateway, KuaishouOperatorPortal portal, CancellationToken ct)
    {
        var eligible = new Dictionary<string, KuaishouShelfTarget>(StringComparer.Ordinal);
        var pageSize = KuaishouShelfApi.PageSize;
        if (portal == KuaishouOperatorPortal.Native)
        {
            var client = new KuaishouNativeShelfApiClient(gateway);
            await ReadPagesAsync(async page =>
            {
                var (rows, raw) = await client.ListOfflinePageAsync(page, pageSize, ct);
                return (rows.Select(row => (new KuaishouShelfTarget(row.Id.ToString(CultureInfo.InvariantCulture), row.Title,
                    row.Remembered == null ? "" : row.BlockReason),
                    (row.CanShelf || row.Remembered != null) && row.ShelfStatus == KuaishouNativeShelfApiClient.Offline)), raw);
            });
        }
        else
        {
            var client = new KuaishouShelfApiClient();
            await ReadPagesAsync(async page =>
            {
                var (rows, raw) = await client.ListOfflinePageAsync(gateway, page, pageSize, ct);
                return (rows.Select(row => (new KuaishouShelfTarget(row.SeriesId, row.Title), row.CanShelf)), raw);
            });
        }
        return eligible.Values.ToArray();

        async Task ReadPagesAsync(Func<int, Task<(IEnumerable<(KuaishouShelfTarget Target, bool Eligible)> Rows, int Raw)>> read)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 1; ; page++)
            {
                ct.ThrowIfCancellationRequested();
                var (rows, raw) = await read(page);
                var previousCount = seen.Count;
                foreach (var (target, canShelf) in rows)
                {
                    seen.Add(target.SeriesId);
                    if (canShelf) eligible.TryAdd(target.SeriesId, target);
                }
                if (raw < pageSize)
                    return;
                if (seen.Count == previousCount)
                    throw new InvalidOperationException("快手返回了重复的列表页，无法确认已加载全部可上架剧集。");
            }
        }
    }

    internal static async Task<IReadOnlyList<KuaishouShelfResult>> SetOnlineAsync(
        IKuaishouKdjGateway gateway, KuaishouOperatorPortal portal, IReadOnlyList<KuaishouShelfTarget> targets,
        IProgress<int>? progress, CancellationToken ct)
    {
        var legacy = new KuaishouShelfApiClient();
        var native = new KuaishouNativeShelfApiClient(gateway);
        var results = new List<KuaishouShelfResult>();
        foreach (var target in targets.DistinctBy(row => row.SeriesId))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                bool? changed;
                if (portal == KuaishouOperatorPortal.Native)
                {
                    var id = KuaishouNativeDraftUpload.ParseId(target.SeriesId);
                    changed = await native.TrySetOnlineAsync(id, ct);
                }
                else
                {
                    var row = await legacy.ReadCandidateAsync(gateway, target.SeriesId, ct);
                    changed = row?.SellingStatus == KuaishouShelfApi.OnlineSellingStatus ? false : null;
                    if (row is { CanShelf: true })
                    {
                        await legacy.SetOnlineAsync(gateway, target.SeriesId, ct);
                        var verified = await legacy.ReadStatusAsync(gateway, target.SeriesId, ct);
                        if (verified?.SellingStatus != KuaishouShelfApi.OnlineSellingStatus)
                            throw new InvalidOperationException("快手尚未确认上架，请刷新列表核对。");
                        changed = true;
                    }
                }
                results.Add(changed switch
                {
                    true => new(target, KuaishouShelfOutcome.Online, "已上架"),
                    false => new(target, KuaishouShelfOutcome.Skipped, "已上架，跳过"),
                    null => new(target, KuaishouShelfOutcome.Skipped, "平台当前不允许上架，已跳过"),
                });
            }
            catch (ShelfBlockedException ex)
            {
                results.Add(new(target, KuaishouShelfOutcome.Skipped, ex.Message));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                results.Add(new(target, KuaishouShelfOutcome.Failed, ex.Message));
            }
            progress?.Report(results.Count);
        }
        return results;
    }
}
