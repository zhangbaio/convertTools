using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Playwright;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Services.TikTok;

public static partial class TikTokApiUploadService
{
    private const string CreateSeriesPath = "/api/content-partner/series";
    private const int MaxSeriesCreateRetries = 2;
    private const int CreateReviewPageSize = 50;
    private const int CreateReviewMaxPages = 10;
    private static readonly TimeSpan RecentSeriesIdLifetime = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<(string Site, string Account, string Title), SeriesCreationGate> SeriesCreationGates = new();

    private sealed class SeriesCreationGate
    {
        internal SemaphoreSlim Capacity { get; } = new(1, 1);
        internal bool Pending { get; set; }
        internal string? SeriesId { get; set; }
        internal DateTimeOffset ConfirmedAt { get; set; }
    }

    internal sealed class SeriesCreationQuotaBlockedException : InvalidOperationException { }

    internal sealed class SeriesCreationReviewException(string reason, Exception? cause = null)
        : InvalidOperationException($"建剧结果待核对：{reason}", cause);

    private static async Task<string> ResolveOrCreateSeriesAsync(
        IPage? page,
        string title,
        TikTokApiSeriesDocument.TikTokSeriesContractBinding contractBinding,
        string? workflowDir,
        string? accountId,
        Action<string>? log,
        CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task> waitAsync,
        Func<bool>? isCreationQuotaFull)
    {
        title = title.Trim();
        if (title.Length == 0)
            throw new InvalidOperationException("接口上传：缺少剧名，无法核对同名草稿。");

        var accountKey = (accountId ?? "").Trim().ToUpperInvariant();
        var site = PartnerSession.Current.Value?.Site ??
            (page is not null && TikTokApiSites.IsInternationalHost(page.Url) ? TikTokApiSites.International : TikTokApiSites.Domestic);
        var gate = SeriesCreationGates.GetOrAdd((site, accountKey, title), static _ => new SeriesCreationGate());
        await gate.Capacity.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (gate.SeriesId is { } recentId && DateTimeOffset.UtcNow - gate.ConfirmedAt < RecentSeriesIdLifetime)
            {
                log?.Invoke($"接口上传：复用本客户端刚确认的同名草稿 {recentId}。");
                return recentId;
            }

            string? seriesId;
            if (gate.Pending || (!string.IsNullOrWhiteSpace(workflowDir) &&
                                 TikTokUploadStateStore.IsSeriesCreationPending(workflowDir, title, accountKey)))
            {
                gate.Pending = true;
                log?.Invoke("接口上传：上次建剧结果待核对，先查询同名草稿。");
                seriesId = await ConfirmDraftAfterCreateFailureAsync(
                    page, title, TimeSpan.FromSeconds(3), log, ct, waitAsync).ConfigureAwait(false);
            }
            else
            {
                seriesId = await TryReadExistingDraftIdAsync(page, title, log, ct).ConfigureAwait(false);
                if (seriesId is not null)
                    log?.Invoke($"接口上传：使用已有草稿 {seriesId}。");
            }

            if (seriesId is null && isCreationQuotaFull?.Invoke() == true)
                throw new SeriesCreationQuotaBlockedException();

            seriesId ??= await CreateSeriesWithReviewAsync(
                page, title, contractBinding, workflowDir, accountKey, gate, log, ct, waitAsync).ConfigureAwait(false);
            if (accountKey.Length > 0)
            {
                gate.SeriesId = seriesId;
                gate.ConfirmedAt = DateTimeOffset.UtcNow;
            }
            gate.Pending = false;
            return seriesId;
        }
        finally
        {
            gate.Capacity.Release();
        }
    }

    private static async Task<string> CreateSeriesWithReviewAsync(
        IPage? page, string title, TikTokApiSeriesDocument.TikTokSeriesContractBinding contractBinding,
        string? workflowDir, string accountKey, SeriesCreationGate gate, Action<string>? log,
        CancellationToken ct, Func<TimeSpan, CancellationToken, Task> waitAsync)
    {
        var licenseId = contractBinding.LicenseId?.Trim() ?? "";
        var contractedId = contractBinding.ContractedId?.Trim() ?? "";
        if (licenseId.Length == 0 && !TikTokApiSeriesDocument.IsPlatformContractId(contractedId))
        {
            throw new InvalidOperationException(
                "接口上传：没有可用的合同，已停止。请在「账号管理 → 发布配置」填写带 CT 的合同 ID。");
        }

        log?.Invoke(licenseId.Length > 0
            ? $"接口上传：使用授权合同 {licenseId} 新建剧集。"
            : $"接口上传：使用平台合同 {contractedId} 新建剧集。");
        var body = TikTokApiSeriesDocument.BuildCreateBody(title, contractBinding);
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(workflowDir))
            TikTokUploadStateStore.MarkSeriesCreationPending(workflowDir, title, accountKey);
        var wasPending = gate.Pending;
        gate.SeriesId = null;
        gate.Pending = true;
        for (var retries = 0; ; retries++)
        {
            try
            {
                using var created = await PageFetchAsync(page, "POST", CreateSeriesPath, body, ct).ConfigureAwait(false);
                string seriesId;
                try { seriesId = ReadCreatedSeriesId(created.RootElement); }
                catch (InvalidOperationException ex)
                {
                    throw new SeriesCreationReviewException("建剧返回成功，但响应中缺少可用的剧集 ID。", ex);
                }
                log?.Invoke($"接口上传：已新建剧集 {seriesId}。");
                return seriesId;
            }
            catch (PageFetchException ex) when (ex.Code == 3016009 || ex.Message.Contains("3016009", StringComparison.Ordinal))
            {
                if (!wasPending && retries == 0)
                    ClearPending();
                log?.Invoke($"接口上传：平台返回单日创建剧集上限。{ex.Message}");
                throw new TikTokDailyLimitException("今日创建额度已用完");
            }
            catch (PageFetchException ex) when (ex.Code == 4097 || ex.Message.Contains("4097", StringComparison.Ordinal))
            {
                var existing = await CheckDraftAfterCreateFailureAsync(page, title, log, ct).ConfigureAwait(false);
                return existing ?? throw new SeriesCreationReviewException("平台提示同名剧集已存在，列表暂无可确认的草稿。", ex);
            }
            catch (PageFetchException ex) when (ex.Status == 500)
            {
                log?.Invoke($"{QueueStepLogFilters.SeriesRequestDiagnosticPrefix} 建剧 HTTP 500，code {ex.Code}，logId={ex.LogId}，先核对同名草稿。");
                var delay = TimeSpan.FromSeconds(retries == 0 ? 3 : 10);
                if (ex.RetryAfter is { } retryAfter && retryAfter > delay)
                    delay = retryAfter;

                var existing = await ConfirmDraftAfterCreateFailureAsync(
                    page, title, delay, log, ct, waitAsync).ConfigureAwait(false);
                if (existing is not null)
                    return existing;

                if (retries >= MaxSeriesCreateRetries)
                    throw new InvalidOperationException($"接口上传：建剧 HTTP 500，已自动重试 {MaxSeriesCreateRetries} 次，最后核对仍无同名草稿。{ex.Message}", ex);

                log?.Invoke($"{QueueStepLogFilters.SeriesRequestDiagnosticPrefix} 连续两次完整查询均无同名记录，自动重试建剧（{retries + 1}/{MaxSeriesCreateRetries}）。");
            }
            catch (PageFetchException ex) when (ex.Status is >= 400 and < 500 and not 408)
            {
                if (!wasPending && retries == 0)
                    ClearPending();
                throw;
            }
        }

        void ClearPending()
        {
            if (!string.IsNullOrWhiteSpace(workflowDir))
                TikTokUploadStateStore.ClearSeriesCreationPending(workflowDir, title, accountKey);
            gate.Pending = false;
        }
    }

    private static async Task<string?> ConfirmDraftAfterCreateFailureAsync(
        IPage? page, string title, TimeSpan wait, Action<string>? log, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task> waitAsync)
    {
        var existing = await CheckDraftAfterCreateFailureAsync(page, title, log, ct).ConfigureAwait(false);
        if (existing is not null)
            return existing;

        log?.Invoke($"{QueueStepLogFilters.SeriesRequestDiagnosticPrefix} 首次完整查询无同名记录，等待 {Math.Ceiling(wait.TotalSeconds)} 秒后复查。");
        await waitAsync(wait, ct).ConfigureAwait(false);
        return await CheckDraftAfterCreateFailureAsync(page, title, log, ct).ConfigureAwait(false);
    }

    private static async Task<string?> CheckDraftAfterCreateFailureAsync(IPage? page, string title, Action<string>? log, CancellationToken ct)
    {
        DraftSeriesLookup found;
        try
        {
            found = await ReadCompleteDraftLookupAsync(page, title, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or PlaywrightException or JsonException
                                   or TimeoutException or OperationCanceledException)
        {
            throw new SeriesCreationReviewException($"同名草稿查询未完成。{ex.Message}", ex);
        }

        if (found.DraftIds.Count == 1 && found.UntaggedIds.Count == 0)
        {
            log?.Invoke($"{QueueStepLogFilters.SeriesRequestDiagnosticPrefix} 找到唯一同名草稿，复用剧集 ID {found.DraftIds[0]}。");
            return found.DraftIds[0];
        }

        if (found.DraftIds.Count > 1)
            throw new SeriesCreationReviewException($"找到 {found.DraftIds.Count} 个同名草稿。");
        if (found.UntaggedIds.Count > 0 || found.OtherIds.Count > 0)
            throw new SeriesCreationReviewException("找到同名剧集，无法确认可用草稿。");
        return null;
    }

    private static async Task<DraftSeriesLookup> ReadCompleteDraftLookupAsync(IPage? page, string title, CancellationToken ct) =>
        FindDraftSeries(await ReadCompleteMatchingSeriesAsync(page, title, ct).ConfigureAwait(false));

    internal sealed class PreviousUploadReviewException(string message)
        : InvalidOperationException(message);

    internal sealed record PreviousUploadReview(string? DraftId, bool Submitted);

    internal static async Task<PreviousUploadReview> ReviewPreviousUploadAsync(
        IPage? page, string title, string? workflowDir, Action<string>? log, CancellationToken ct)
    {
        title = title.Trim();
        try
        {
            string? knownId = null;
            if (!string.IsNullOrWhiteSpace(workflowDir))
            {
                var state = TikTokUploadStateStore.LoadState(workflowDir);
                if (state.TryGetValue("last_upload_title", out var previousTitle) &&
                    previousTitle.ValueKind == JsonValueKind.String && previousTitle.GetString()?.Trim() is { Length: > 0 } savedTitle)
                    title = savedTitle;
                knownId = TryReadSeriesIdFromUrl(TikTokUploadStateStore.LoadCachedEditDetailUrl(workflowDir));
            }
            if (title.Length == 0)
                throw new PreviousUploadReviewException("缺少剧名，无法核对上次上传。");
            log?.Invoke($"核对上次上传：正在查询平台上的剧集「{title}」。");
            var rows = await ReadCompleteMatchingSeriesAsync(page, title, ct).ConfigureAwait(false);
            if (rows.Count == 0 && knownId is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                rows = await ReadCompleteMatchingSeriesAsync(page, title, ct).ConfigureAwait(false);
            }

            var review = ClassifyPreviousUpload(rows, knownId);
            log?.Invoke(review.Submitted ? "平台确认上次已提交。" :
                review.DraftId is { } draftId ? $"平台确认已有草稿 {draftId}，从草稿继续。" :
                "连续两次完整查询均无同名剧集，可继续上传。");
            return review;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not PreviousUploadReviewException)
        {
            throw new PreviousUploadReviewException($"平台查询未完成：{ex.Message}");
        }
    }

    internal static PreviousUploadReview ClassifyPreviousUpload(
        IReadOnlyList<TikTokSeriesListRow> rows, string? knownId)
    {
        if (rows.Count == 0 && string.IsNullOrWhiteSpace(knownId))
            return new(null, false);
        var matches = string.IsNullOrWhiteSpace(knownId)
            ? rows
            : rows.Where(row => string.Equals(row.SeriesId, knownId, StringComparison.Ordinal)).ToArray();
        if (matches.Count != 1)
            throw new PreviousUploadReviewException("无法唯一确认上次上传的剧集，请在平台核对。");
        var match = matches[0];
        if (IsDraftLabel(match.PlatformStatus))
            return new(match.SeriesId, false);
        if (TikTokEditFlowService.IsNonDraftUploadedStatus(match.PlatformStatus))
            return new(null, true);
        throw new PreviousUploadReviewException("平台剧集状态不明确，请核对是否已提交。");
    }

    private static async Task<IReadOnlyList<TikTokSeriesListRow>> ReadCompleteMatchingSeriesAsync(
        IPage? page, string title, CancellationToken ct)
    {
        var matched = new List<TikTokSeriesListRow>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        int? total = null;
        for (var pageIndex = 1; pageIndex <= CreateReviewMaxPages; pageIndex++)
        {
            var body = JsonSerializer.Serialize(new { title, pageIndex, pageSize = CreateReviewPageSize });
            using var response = await PageFetchAsync(page, "POST", SessionVerificationPath, body, ct).ConfigureAwait(false);
            var result = TikTokSeriesListLookupService.ParseCompleteSeriesListPage(response.RootElement, PartnerSession.Current.Value?.Site);
            if (result.Total is { } pageTotal)
            {
                if (total is { } expected && expected != pageTotal)
                    throw new InvalidOperationException("分页期间剧集总数发生变化。");
                total = pageTotal;
            }

            var previousCount = seenIds.Count;
            foreach (var row in result.Rows)
            {
                if (!seenIds.Add(row.SeriesId))
                    throw new InvalidOperationException("分页结果包含重复的剧集。");
                if (string.Equals(row.Title.Trim(), title, StringComparison.Ordinal))
                    matched.Add(row);
            }

            if (total is { } known)
            {
                var expectedRows = Math.Min(CreateReviewPageSize, known - previousCount);
                if (result.Rows.Count != expectedRows ||
                    (result.HasMore is { } hasMore && hasMore != (seenIds.Count < known)))
                    throw new InvalidOperationException("分页结果与剧集总数不一致。");
                if (seenIds.Count == known)
                    return matched;
            }
            else if (result.HasMore == false || (result.Rows.Count == 0 && result.HasMore is null))
            {
                return matched;
            }
            else if (result.Rows.Count == 0)
            {
                throw new InvalidOperationException("列表提示还有下一页，但当前页为空。");
            }
        }

        throw new InvalidOperationException("已达到剧集列表的查询页数上限，仍无法确认列表完整。");
    }
}
