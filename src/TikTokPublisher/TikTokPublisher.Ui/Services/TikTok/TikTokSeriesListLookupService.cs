using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Ui.Services.TikTok;

internal sealed record TikTokSeriesListRow(
    string Title,
    string PlatformStatus,
    string SeriesId,
    string DetailUrl,
    string RawText);

internal sealed record TikTokSeriesListEnumerationAttempt(
    IReadOnlyList<TikTokSeriesListRow> Rows,
    int? ExpectedTotal,
    int RawVisibleRowCount,
    int SkippedRowCount,
    IReadOnlyDictionary<string, int> DuplicateKeyCounts,
    string EndReason)
{
    public bool IsComplete => ExpectedTotal is null or <= 0 || Rows.Count >= ExpectedTotal.Value;
}

internal sealed record TikTokSeriesPageScanResult(
    IReadOnlyList<TikTokSeriesListRow> Rows,
    int VisibleRowCount,
    int SkippedRowCount);

internal sealed record TikTokSeriesPageReadinessSnapshot(
    int? ActivePageNumber,
    int VisibleRowCount,
    string Fingerprint,
    string RangeText);

internal sealed record TikTokSeriesListEnumerationProgress(
    string PlatformStatus,
    int AttemptNumber,
    int CurrentPage,
    int? TotalPages,
    int? CurrentPageRowCount,
    int CollectedUniqueCount);

internal static class TikTokSeriesListLookupService
{
    private const string ListSeriesPath = "/api/content-partner/series/v2/list";
    private const int SeriesListPageSize = 50;
    private const int SeriesListMaxPages = 10;

    private static readonly Regex SeriesIdPattern =
        new(@"\b(\d{16,20})\b", RegexOptions.Compiled);

    private static readonly string[] StatusMarkers =
    [
        TikTokCopyrightProofAuditSelection.CopyrightSuspectedStatus,
        "疑似版权问题",
        "版权审核未通过",
        "版权审核中",
        "已下架",
        "视频检测中",
        "检测中",
        "待审核",
        "审核中",
        "发布中",
        "已发布",
        "草稿",
        "分发受限",
        "Published",
        "Reviewing",
        "In review",
        "Draft",
    ];

    // TikTok 前端偶尔漏加载翻译，列表直接显示 i18n key；中文取自前端语言包。
    private static readonly IReadOnlyDictionary<string, string> UntranslatedStatusKeys =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["contentPartnerHub_seriesStatus_netdiskProcessing"] = "视频解析中",
            ["contentPartnerHub_seriesStatus_netdiskParsing"] = "网盘解析中",
            ["contentPartnerHub_seriesStatus_netdiskFailed"] = "网盘解析失败",
            ["contentPartnerHub_seriesStatus_copyrightReviewing"] = "版权审核中",
            ["contentPartnerHub_seriesStatus_copyrightRejected"] = "版权审核未通过",
            ["contentPartnerHub_seriesStatus_reviewRejected"] = "审核未通过",
            ["contentPartnerHub_seriesStatus_partialReviewRejected"] = "部分集审核未通过",
            ["contentPartnerHub_seriesStatus_distributionFull"] = "整剧分发受限",
            ["contentPartnerHub_seriesStatus_distributionPartial"] = "部分集分发受限",
            ["contentPartnerHub_seriesStatus_copyrightSuspected"] = "疑似版权问题",
            ["contentPartnerHub_selfUpload_statusProcessing"] = "处理中",
            ["contentPartnerHub_selfUpload_statusChecking"] = "检测中",
            ["contentPartnerHub_selfUpload_statusCheckFailed"] = "检测未通过",
            ["contentPartnerHub_selfUpload_statusAppealing"] = "申诉中",
            ["contentPartnerHub_selfUpload_statusAppealRejected"] = "申诉拒绝",
        };

    private static readonly Regex StatusKeyPattern =
        new(@"contentPartnerHub_(?:seriesStatus|selfUpload)_[A-Za-z]+", RegexOptions.Compiled);

    internal static string TranslateUntranslatedStatusKeys(string rowText) =>
        string.IsNullOrEmpty(rowText) || !rowText.Contains("contentPartnerHub_", StringComparison.Ordinal)
            ? rowText
            : StatusKeyPattern.Replace(
                rowText,
                match => UntranslatedStatusKeys.TryGetValue(match.Value, out var text) ? text : match.Value);

    public static async Task OpenAsync(
        IPage page,
        Action<string>? log,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await page.GotoAsync(TikTokUrls.DefaultSeriesListUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 90000,
        }).ConfigureAwait(false);
        try
        {
            await page.WaitForLoadStateAsync(
                LoadState.NetworkIdle,
                new PageWaitForLoadStateOptions { Timeout = 15000 }).ConfigureAwait(false);
        }
        catch
        {
            // TikTok 原创管理是 SPA，持续网络请求不影响列表检索。
        }

        await TikTokBrowserActions.DismissFloatingAssistantAsync(page, log).ConfigureAwait(false);
        if (IsLoginPage(page.Url))
            throw new InvalidOperationException("TikTok 登录态失效，请先重新登录当前账号。");

        var search = await FindSearchInputAsync(page).ConfigureAwait(false);
        if (search is null)
            log?.Invoke("原创管理页面未找到剧集搜索框，按剧名查找改用列表接口。");
    }

    public static async Task<IReadOnlyList<TikTokSeriesListRow>> EnumerateAllAsync(
        IPage page,
        Action<string>? log,
        CancellationToken ct,
        IReadOnlyList<string>? statusFilters = null,
        IReadOnlyList<string>? pendingFilters = null,
        int? preferredPageSize = null,
        IProgress<TikTokSeriesListEnumerationProgress>? progress = null)
    {
        TikTokSeriesListEnumerationAttempt? previousAttempt = null;
        for (var attemptNumber = 1; attemptNumber <= 2; attemptNumber++)
        {
            await ConfigureListAsync(
                    page,
                    statusFilters,
                    pendingFilters,
                    preferredPageSize,
                    log,
                    ct)
                .ConfigureAwait(false);
            var attempt = await EnumerateAllOnceAsync(
                    page,
                    log,
                    ct,
                    attemptNumber,
                    statusFilters,
                    pendingFilters,
                    progress)
                .ConfigureAwait(false);
            if (attempt.IsComplete)
                return attempt.Rows;

            if (attemptNumber == 1)
            {
                log?.Invoke(
                    "原创管理分页首次读取不完整，等待列表稳定后自动从第 1 页重试：" +
                    DescribeAttempt(attempt));
                previousAttempt = attempt;
                await page.WaitForTimeoutAsync(1200).ConfigureAwait(false);
                // Reload the SPA before retrying. This obtains a fresh, stable
                // pagination snapshot and avoids driving the stale page-73 React
                // component back to page 1 after the underlying list has changed.
                await OpenAsync(page, log, ct).ConfigureAwait(false);
                continue;
            }

            if (previousAttempt is not null &&
                HasStableDuplicateOnlyShortfall(previousAttempt, attempt))
            {
                log?.Invoke(
                    "原创管理连续两次读取到相同的稳定重复行；将按唯一剧集继续检查：" +
                    DescribeAttempt(attempt));
                return attempt.Rows;
            }

            throw new InvalidOperationException(
                "原创管理分页读取不完整：" + DescribeAttempt(attempt) +
                "。已自动重试 1 次，仍无法确认全部剧集，本次检查已停止，避免遗漏剧集。");
        }

        return [];
    }

    private static async Task<TikTokSeriesListEnumerationAttempt> EnumerateAllOnceAsync(
        IPage page,
        Action<string>? log,
        CancellationToken ct,
        int attemptNumber,
        IReadOnlyList<string>? statusFilters,
        IReadOnlyList<string>? pendingFilters,
        IProgress<TikTokSeriesListEnumerationProgress>? progress)
    {
        var search = await FindSearchInputAsync(page).ConfigureAwait(false)
            ?? throw new InvalidOperationException("原创管理页面未找到剧集搜索框。");
        await search.FillAsync(string.Empty).ConfigureAwait(false);
        try { await search.PressAsync("Enter").ConfigureAwait(false); }
        catch { /* 部分版本清空后会自动查询。 */ }
        await page.WaitForTimeoutAsync(500).ConfigureAwait(false);
        var expectedTotal = await TryReadTotalCountAsync(page).ConfigureAwait(false);
        var pageSize = await TryReadPageSizeAsync(page).ConfigureAwait(false);
        await GoToFirstPageAsync(page, expectedTotal, pageSize, ct).ConfigureAwait(false);

        var collected = new List<TikTokSeriesListRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicateKeyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var rawVisibleRowCount = 0;
        var skippedRowCount = 0;
        string? previousFingerprint = null;
        var endReason = "达到分页安全上限";

        for (var pageNumber = 1; pageNumber <= 1000; pageNumber++)
        {
            ct.ThrowIfCancellationRequested();
            var totalPages = ExpectedPageCount(expectedTotal, pageSize);
            progress?.Report(new TikTokSeriesListEnumerationProgress(
                FormatFilters(statusFilters, pendingFilters),
                attemptNumber,
                pageNumber,
                totalPages,
                CurrentPageRowCount: null,
                collected.Count));
            var scan = await ScanCurrentPageRowsAsync(page, ct).ConfigureAwait(false);
            var pageRows = scan.Rows;
            rawVisibleRowCount += scan.VisibleRowCount;
            skippedRowCount += scan.SkippedRowCount;
            if (pageRows.Count == 0)
            {
                if (pageNumber == 1)
                    throw new InvalidOperationException("原创管理列表没有读取到任何剧集行。");
                endReason = "当前页没有可解析剧集行";
                break;
            }

            foreach (var row in pageRows)
            {
                var key = !string.IsNullOrWhiteSpace(row.SeriesId)
                    ? $"id:{row.SeriesId}"
                    : $"url:{row.DetailUrl}|title:{NormalizeTitle(row.Title)}";
                if (seen.Add(key))
                    collected.Add(row);
                else
                    duplicateKeyCounts[key] = duplicateKeyCounts.GetValueOrDefault(key) + 1;
            }

            progress?.Report(new TikTokSeriesListEnumerationProgress(
                FormatFilters(statusFilters, pendingFilters),
                attemptNumber,
                pageNumber,
                totalPages,
                scan.VisibleRowCount,
                collected.Count));

            log?.Invoke(
                $"第 {attemptNumber} 次扫描原创管理第 {pageNumber} 页：" +
                $"可见 {scan.VisibleRowCount} 行，解析 {pageRows.Count} 个，" +
                $"累计唯一 {collected.Count} 个，重复 {duplicateKeyCounts.Values.Sum()} 个，" +
                $"跳过 {skippedRowCount} 行。");

            expectedTotal ??= await TryReadTotalCountAsync(page).ConfigureAwait(false);
            var fingerprint = BuildPageFingerprint(pageRows);
            if (string.Equals(previousFingerprint, fingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("原创管理分页未发生变化，已停止以避免重复扫描。");
            previousFingerprint = fingerprint;

            var next = await FindNextPageButtonAsync(page).ConfigureAwait(false);
            var isLastPage = next is not null &&
                             await IsDisabledAsync(next).ConfigureAwait(false);
            if (next is null || isLastPage)
            {
                endReason = next is null
                    ? "未找到“下一页”按钮"
                    : "“下一页”按钮已禁用";
                break;
            }

            await next.ScrollIntoViewIfNeededAsync(new() { Timeout = 10000 }).ConfigureAwait(false);
            await next.ClickAsync(new() { Timeout = 10000 }).ConfigureAwait(false);
            var nextPageNumber = pageNumber + 1;
            var changed = await WaitForPageReadyAsync(
                    page,
                    nextPageNumber,
                    ExpectedRowCount(expectedTotal, pageSize, nextPageNumber),
                    fingerprint,
                    ct)
                .ConfigureAwait(false);
            if (!changed)
                throw new InvalidOperationException(
                    $"点击原创管理下一页后，第 {nextPageNumber} 页未在规定时间内稳定加载。");
        }

        return new TikTokSeriesListEnumerationAttempt(
            collected,
            expectedTotal,
            rawVisibleRowCount,
            skippedRowCount,
            duplicateKeyCounts,
            endReason);
    }

    internal static bool HasStableDuplicateOnlyShortfall(
        TikTokSeriesListEnumerationAttempt first,
        TikTokSeriesListEnumerationAttempt second)
    {
        if (first.ExpectedTotal is not > 0 ||
            second.ExpectedTotal != first.ExpectedTotal ||
            first.SkippedRowCount != 0 || second.SkippedRowCount != 0 ||
            first.RawVisibleRowCount < first.ExpectedTotal ||
            second.RawVisibleRowCount < second.ExpectedTotal ||
            first.DuplicateKeyCounts.Count == 0 ||
            first.Rows.Count != second.Rows.Count)
        {
            return false;
        }

        var duplicateCount = second.DuplicateKeyCounts.Values.Sum();
        if (second.Rows.Count + duplicateCount < second.ExpectedTotal)
            return false;

        return first.DuplicateKeyCounts.Count == second.DuplicateKeyCounts.Count &&
               first.DuplicateKeyCounts.All(pair =>
                   second.DuplicateKeyCounts.TryGetValue(pair.Key, out var count) &&
                   count == pair.Value);
    }

    private static string DescribeAttempt(TikTokSeriesListEnumerationAttempt attempt)
    {
        var duplicateSample = attempt.DuplicateKeyCounts.Keys
            .Take(3)
            .Select(DescribeSeriesKey)
            .ToArray();
        var duplicateText = duplicateSample.Length == 0
            ? "无"
            : string.Join("、", duplicateSample);
        return
            $"页面显示共 {attempt.ExpectedTotal?.ToString() ?? "未知"} 个，" +
            $"扫描可见行 {attempt.RawVisibleRowCount} 个，唯一剧集 {attempt.Rows.Count} 个，" +
            $"重复 {attempt.DuplicateKeyCounts.Values.Sum()} 个（{duplicateText}），" +
            $"跳过 {attempt.SkippedRowCount} 行，结束原因：{attempt.EndReason}";
    }

    private static string DescribeSeriesKey(string key) =>
        key.StartsWith("id:", StringComparison.Ordinal) ? key[3..] : key;

    public static async Task<IReadOnlyList<TikTokSeriesListRow>> SearchExactAsync(
        IPage page,
        string newTitle,
        CancellationToken ct,
        Action<string>? log = null)
    {
        ct.ThrowIfCancellationRequested();
        var title = (newTitle ?? string.Empty).Trim();
        if (title.Length == 0)
            return [];

        await EnsureSeriesOriginAsync(page, ct).ConfigureAwait(false);
        var matched = new List<TikTokSeriesListRow>();
        int? total = null;
        var pagesRead = 0;
        for (var pageIndex = 1; pageIndex <= SeriesListMaxPages; pageIndex++)
        {
            ct.ThrowIfCancellationRequested();
            var body = JsonSerializer.Serialize(new
            {
                title,
                pageIndex,
                pageSize = SeriesListPageSize,
            });
            using var document = await PostSeriesListAsync(page, body, ct).ConfigureAwait(false);
            var site = TikTokApiSites.IsInternationalHost(page.Url)
                ? TikTokApiSites.International
                : TikTokApiSites.Domestic;
            var parsed = ParseSeriesList(document.RootElement, site);
            total ??= parsed.Total;
            pagesRead = pageIndex;
            foreach (var row in parsed.Rows)
            {
                if (string.Equals(row.Title.Trim(), title, StringComparison.Ordinal))
                    matched.Add(row);
            }

            if (parsed.Rows.Count < SeriesListPageSize)
                break;
            if (total is int known && pageIndex * SeriesListPageSize >= known)
                break;
        }

        var distinct = DistinctSeriesRows(matched);
        if (pagesRead == SeriesListMaxPages && total is int remaining && remaining > pagesRead * SeriesListPageSize)
            log?.Invoke($"原剧管理接口仍有后续结果，本次只核对了前 {pagesRead * SeriesListPageSize} 条。");
        return distinct;
    }

    private static async Task<TikTokSeriesPageScanResult> ScanCurrentPageRowsAsync(
        IPage page,
        CancellationToken ct)
    {
        ILocator? rows = null;
        foreach (var selector in new[] { "tbody tr", "[role='rowgroup'] [role='row']", "tr" })
        {
            var candidate = page.Locator(selector);
            if (await candidate.CountAsync().ConfigureAwait(false) == 0)
                continue;
            rows = candidate;
            break;
        }

        if (rows is null)
            return new TikTokSeriesPageScanResult([], 0, 0);

        var results = new List<TikTokSeriesListRow>();
        var visibleRowCount = 0;
        var skippedRowCount = 0;
        var count = Math.Min(await rows.CountAsync().ConfigureAwait(false), 200);
        for (var index = 0; index < count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows.Nth(index);
            string rawText;
            try
            {
                if (!await row.IsVisibleAsync().ConfigureAwait(false))
                    continue;
                visibleRowCount++;
                rawText = TranslateUntranslatedStatusKeys(
                    await row.InnerTextAsync(new() { Timeout = 1500 }).ConfigureAwait(false));
            }
            catch
            {
                skippedRowCount++;
                continue;
            }

            var lines = rawText
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var title = ExtractTitle(lines, rawText);
            if (string.IsNullOrWhiteSpace(title))
            {
                skippedRowCount++;
                continue;
            }

            var urls = await FindSeriesUrlsAsync(page, row).ConfigureAwait(false);
            var ids = urls
                .Select(ExtractSeriesId)
                .Concat(SeriesIdPattern.Matches(rawText).Select(match => match.Groups[1].Value))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var detailUrl = urls.FirstOrDefault() ?? BuildFallbackUrl(rawText, ids, page.Url);
            results.Add(new TikTokSeriesListRow(
                title,
                ExtractStatus(lines, rawText),
                ids.Length == 1 ? ids[0] : string.Empty,
                detailUrl,
                rawText));
        }

        var distinctRows = results
            .DistinctBy(row => string.Join(
                "\n",
                row.Title,
                row.SeriesId,
                row.DetailUrl))
            .ToArray();
        skippedRowCount += results.Count - distinctRows.Length;
        return new TikTokSeriesPageScanResult(
            distinctRows,
            visibleRowCount,
            skippedRowCount);
    }

    private static string ExtractTitle(IReadOnlyList<string> lines, string rawText)
    {
        var idLineIndex = -1;
        for (var index = 0; index < lines.Count; index++)
        {
            if (!SeriesIdPattern.IsMatch(lines[index]))
                continue;
            idLineIndex = index;
            break;
        }

        if (idLineIndex > 0)
            return NormalizeTitle(lines[idLineIndex - 1]);

        var inline = Regex.Match(
            rawText,
            @"^\s*(?<title>.+?)\s+ID\s*\d{16,20}\b",
            RegexOptions.IgnoreCase);
        if (inline.Success)
            return NormalizeTitle(inline.Groups["title"].Value);

        return lines
            .Select(NormalizeTitle)
            .FirstOrDefault(line =>
                !string.IsNullOrWhiteSpace(line) &&
                !SeriesIdPattern.IsMatch(line) &&
                !Regex.IsMatch(line, @"^\d+\s*集$")) ?? string.Empty;
    }

    private static string BuildPageFingerprint(IReadOnlyList<TikTokSeriesListRow> rows) =>
        string.Join(
            "|",
            rows.Select(row =>
                !string.IsNullOrWhiteSpace(row.SeriesId)
                    ? row.SeriesId
                    : $"{NormalizeTitle(row.Title)}:{row.DetailUrl}"));

    private static async Task GoToFirstPageAsync(
        IPage page,
        int? expectedTotal,
        int? pageSize,
        CancellationToken ct)
    {
        foreach (var selector in new[]
                 {
                     ".semi-page .semi-page-item",
                     ".semi-pagination .semi-pagination-item",
                     "[class*='pagination'] button",
                 })
        {
            var candidates = page.Locator(selector);
            var count = await candidates.CountAsync().ConfigureAwait(false);
            for (var index = 0; index < count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = candidates.Nth(index);
                string text;
                try
                {
                    if (!await candidate.IsVisibleAsync().ConfigureAwait(false))
                        continue;
                    text = (await candidate.InnerTextAsync(new() { Timeout = 1200 })
                            .ConfigureAwait(false))
                        .Trim();
                }
                catch
                {
                    continue;
                }

                if (!string.Equals(text, "1", StringComparison.Ordinal))
                    continue;

                var className =
                    await candidate.GetAttributeAsync("class").ConfigureAwait(false) ??
                    string.Empty;
                var ariaCurrent =
                    await candidate.GetAttributeAsync("aria-current").ConfigureAwait(false);
                if (className.Contains("active", StringComparison.OrdinalIgnoreCase) ||
                    className.Contains("selected", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ariaCurrent, "page", StringComparison.OrdinalIgnoreCase))
                {
                    if (await WaitForPageReadyAsync(
                            page,
                            1,
                            ExpectedRowCount(expectedTotal, pageSize, 1),
                            previousFingerprint: null,
                            ct).ConfigureAwait(false))
                    {
                        return;
                    }

                    throw new InvalidOperationException("原创管理第 1 页未在规定时间内稳定加载。");
                }

                await candidate.ScrollIntoViewIfNeededAsync(
                        new() { Timeout = 10000 })
                    .ConfigureAwait(false);
                await candidate.ClickAsync(new() { Timeout = 10000 }).ConfigureAwait(false);
                if (await WaitForPageReadyAsync(
                        page,
                        1,
                        ExpectedRowCount(expectedTotal, pageSize, 1),
                        previousFingerprint: null,
                        ct).ConfigureAwait(false))
                {
                    return;
                }

                throw new InvalidOperationException("返回原创管理第 1 页后，列表未在规定时间内稳定加载。");
            }
        }

        if (!await WaitForPageReadyAsync(
                page,
                expectedPageNumber: null,
                ExpectedRowCount(expectedTotal, pageSize, 1),
                previousFingerprint: null,
                ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("原创管理列表未在规定时间内稳定加载。");
        }
    }

    private static async Task ConfigureListAsync(
        IPage page,
        IReadOnlyList<string>? statusFilters,
        IReadOnlyList<string>? pendingFilters,
        int? preferredPageSize,
        Action<string>? log,
        CancellationToken ct)
    {
        if (statusFilters is { Count: > 0 } && pendingFilters is { Count: > 0 })
            throw new InvalidOperationException("“状态”和“待处理”筛选不能同时生效。");

        if (statusFilters is not null || pendingFilters is not null)
        {
            if (statusFilters is { Count: > 0 })
            {
                await ApplyFilterOptionsAsync(page, "待处理", [], log, ct)
                    .ConfigureAwait(false);
                await ApplyFilterOptionsAsync(page, "状态", statusFilters, log, ct)
                    .ConfigureAwait(false);
            }
            else if (pendingFilters is { Count: > 0 })
            {
                await ApplyFilterOptionsAsync(page, "状态", [], log, ct)
                    .ConfigureAwait(false);
                await ApplyFilterOptionsAsync(page, "待处理", pendingFilters, log, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                if (statusFilters is not null)
                    await ApplyFilterOptionsAsync(page, "状态", [], log, ct)
                        .ConfigureAwait(false);
                if (pendingFilters is not null)
                    await ApplyFilterOptionsAsync(page, "待处理", [], log, ct)
                        .ConfigureAwait(false);
            }
        }

        if (preferredPageSize is > 0)
            await TrySetPageSizeAsync(page, preferredPageSize.Value, log, ct).ConfigureAwait(false);
    }

    private static string FormatFilters(
        IReadOnlyList<string>? statuses,
        IReadOnlyList<string>? pendingFilters)
    {
        if (pendingFilters is { Count: > 0 })
            return "待处理：疑似版权问题";
        return statuses is { Count: > 0 }
            ? string.Join("、", statuses.Where(value => !string.IsNullOrWhiteSpace(value)))
            : "全部";
    }

    private static async Task ApplyFilterOptionsAsync(
        IPage page,
        string filterLabel,
        IReadOnlyList<string> statuses,
        Action<string>? log,
        CancellationToken ct)
    {
        var expected = statuses
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        ct.ThrowIfCancellationRequested();
        for (var attempt = 1; attempt <= 30; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var combo = await FindComboboxContainingTextAsync(page, filterLabel).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"原创管理页面未找到“{filterLabel}”筛选器。");
            if (!string.Equals(
                    await combo.GetAttributeAsync("aria-expanded").ConfigureAwait(false),
                    "true",
                    StringComparison.OrdinalIgnoreCase))
            {
                await combo.ClickAsync(new() { Timeout = 10000 }).ConfigureAwait(false);
                await page.WaitForTimeoutAsync(500).ConfigureAwait(false);
                combo = await FindComboboxContainingTextAsync(page, filterLabel).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"原创管理“{filterLabel}”筛选器在展开后丢失。");
            }

            var selected = await ReadSelectedStatusOptionTextsAsync(page, combo)
                .ConfigureAwait(false);
            if (IsExactStatusSelection(selected, expected))
            {
                try { await combo.PressAsync("Escape").ConfigureAwait(false); }
                catch { /* 下拉框可能已自动关闭。 */ }
                log?.Invoke(expected.Length == 0
                    ? $"原创管理已清空“{filterLabel}”筛选。"
                    : $"原创管理已选择“{filterLabel}”：{string.Join("、", expected)}。");
                return;
            }

            var extra = selected.FirstOrDefault(value =>
                !expected.Contains(value, StringComparer.Ordinal));
            var missing = expected.FirstOrDefault(value =>
                !selected.Contains(value, StringComparer.Ordinal));
            var optionText = extra ?? missing;
            if (string.IsNullOrWhiteSpace(optionText))
                continue;
            var option = await FindStatusOptionByTextAsync(page, combo, optionText)
                .ConfigureAwait(false);
            if (option is null)
            {
                // Semi Select 的弹层选项是异步挂载的，首次展开时可能尚未进入 DOM。
                await page.WaitForTimeoutAsync(300).ConfigureAwait(false);
                continue;
            }
            await option.ClickAsync(new() { Timeout = 10000 }).ConfigureAwait(false);
            await page.WaitForTimeoutAsync(250).ConfigureAwait(false);
        }

        var finalCombo = await FindComboboxContainingTextAsync(page, filterLabel).ConfigureAwait(false);
        var finalSelected = finalCombo is null
            ? []
            : await ReadSelectedStatusOptionTextsAsync(page, finalCombo).ConfigureAwait(false);
        throw new InvalidOperationException(
            $"原创管理未能切换“{filterLabel}”为“{string.Join("、", expected)}”；" +
            $"当前选中：{(finalSelected.Count == 0 ? "无" : string.Join("、", finalSelected))}。");
    }

    private static async Task TrySetPageSizeAsync(
        IPage page,
        int pageSize,
        Action<string>? log,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var combo = await FindComboboxContainingTextAsync(page, "每页条数")
                .ConfigureAwait(false);
            if (combo is null)
            {
                log?.Invoke("WARN 原创管理未找到每页条数选择器，将沿用网页当前分页数量。");
                return;
            }

            var expected = $"每页条数：{pageSize}";
            var currentText = await ReadInnerTextAsync(combo).ConfigureAwait(false);
            if (currentText.Contains(expected, StringComparison.Ordinal))
                return;

            await combo.ClickAsync(new() { Timeout = 10000 }).ConfigureAwait(false);
            var option = await FindVisibleOptionByTextAsync(page, expected).ConfigureAwait(false);
            if (option is null)
            {
                try { await combo.PressAsync("Escape").ConfigureAwait(false); }
                catch { /* 下拉框可能已经自动关闭。 */ }
                log?.Invoke($"WARN 原创管理没有“{expected}”选项，将沿用网页当前分页数量。");
                return;
            }

            await option.ClickAsync(new() { Timeout = 10000 }).ConfigureAwait(false);
            await page.WaitForTimeoutAsync(700).ConfigureAwait(false);
            currentText = await ReadInnerTextAsync(combo).ConfigureAwait(false);
            log?.Invoke(currentText.Contains(expected, StringComparison.Ordinal)
                ? $"原创管理每页条数已设置为 {pageSize}。"
                : $"WARN 原创管理每页条数未确认切换为 {pageSize}，继续使用网页当前设置。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Invoke($"WARN 设置原创管理每页条数失败，将沿用网页当前设置：{ex.Message}");
        }
    }

    private static async Task<ILocator?> FindComboboxContainingTextAsync(
        IPage page,
        string text)
    {
        var candidates = page.Locator("[role='combobox']");
        var count = await candidates.CountAsync().ConfigureAwait(false);
        for (var index = 0; index < count; index++)
        {
            var candidate = candidates.Nth(index);
            try
            {
                if (!await candidate.IsVisibleAsync().ConfigureAwait(false))
                    continue;
                var candidateText = await ReadInnerTextAsync(candidate).ConfigureAwait(false);
                if (candidateText.Contains(text, StringComparison.Ordinal))
                    return candidate;
            }
            catch
            {
                // 下拉框可能正在重绘，继续尝试其他候选。
            }
        }

        return null;
    }

    internal static bool IsExactStatusSelection(
        IEnumerable<string> selectedStatuses,
        IEnumerable<string> expectedStatuses)
    {
        var selected = selectedStatuses
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(NormalizeFilterValue)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var expected = expectedStatuses
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(NormalizeFilterValue)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return selected.Length == expected.Length &&
               selected.All(value => expected.Contains(value, StringComparer.Ordinal));
    }

    internal static string NormalizeFilterValue(string value)
    {
        var normalized = (value ?? string.Empty).Trim();
        return normalized switch
        {
            "疑似版权问题" =>
                TikTokCopyrightProofAuditSelection.CopyrightSuspectedStatus,
            _ => normalized,
        };
    }

    private static async Task<ILocator> ResolveStatusOptionsAsync(
        IPage page,
        ILocator combo)
    {
        // 真实 DOM 中 Semi Select 的选项 ID 使用“下拉框 ID-option-序号”，
        // aria-controls 则指向另一个弹层容器 ID。优先按选项 ID 前缀定位，
        // 避免读到其他下拉框的隐藏或残留选项。
        var comboId = await combo.GetAttributeAsync("id").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(comboId))
        {
            var escapedComboId = comboId.Replace("'", "\\'", StringComparison.Ordinal);
            var byOptionId = page.Locator(
                $"[role='option'][id^='{escapedComboId}-option-']");
            if (await byOptionId.CountAsync().ConfigureAwait(false) > 0)
                return byOptionId;
        }

        var controlId = await combo.GetAttributeAsync("aria-controls").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(controlId))
        {
            var escaped = controlId.Replace("'", "\\'", StringComparison.Ordinal);
            var scoped = page.Locator($"[id='{escaped}'] [role='option']");
            if (await scoped.CountAsync().ConfigureAwait(false) > 0)
                return scoped;
        }

        return page.Locator("[role='option']");
    }

    private static async Task<IReadOnlyList<string>> ReadSelectedStatusOptionTextsAsync(
        IPage page,
        ILocator combo)
    {
        // Semi Select 会把真实选中值渲染到下拉框内的 tag；弹层关闭、
        // 重绘或分页刷新时，option 的 aria-selected 可能短暂不可读。
        // 优先从 combo 自身读取，这也是用户在页面上实际看到的选中值。
        var selectedTags = combo.Locator(".semi-tag-content");
        var selectedTagTexts = new List<string>();
        var selectedTagCount = await selectedTags.CountAsync().ConfigureAwait(false);
        for (var index = 0; index < selectedTagCount; index++)
        {
            try
            {
                var text = (await selectedTags.Nth(index)
                        .TextContentAsync(new() { Timeout = 1200 })
                        .ConfigureAwait(false) ?? string.Empty)
                    .Trim();
                if (!string.IsNullOrWhiteSpace(text))
                    selectedTagTexts.Add(text);
            }
            catch
            {
                // tag 可能正在重绘，继续读取其他 tag。
            }
        }

        var hasCollapsedSummary = HasCollapsedSelectionSummary(selectedTagTexts);
        if (selectedTagTexts.Count > 0 && !hasCollapsedSummary)
            return selectedTagTexts.Distinct(StringComparer.Ordinal).ToArray();

        var options = await ResolveStatusOptionsAsync(page, combo).ConfigureAwait(false);
        var selected = new List<string>();
        var count = await options.CountAsync().ConfigureAwait(false);
        for (var index = 0; index < count; index++)
        {
            var option = options.Nth(index);
            try
            {
                if (!await option.IsVisibleAsync().ConfigureAwait(false) ||
                    !string.Equals(
                        await option.GetAttributeAsync("aria-selected").ConfigureAwait(false),
                        "true",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                selected.Add((await option.InnerTextAsync(new() { Timeout = 1200 })
                        .ConfigureAwait(false))
                    .Trim());
            }
            catch
            {
                // 选项可能正在重绘，下一轮会重新读取完整状态。
            }
        }

        if (selected.Count > 0)
            return selected.Distinct(StringComparer.Ordinal).ToArray();

        return selectedTagTexts
            .Where(text => !IsCollapsedSelectionSummary(text))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    internal static bool HasCollapsedSelectionSummary(IEnumerable<string> values) =>
        values.Any(IsCollapsedSelectionSummary);

    private static bool IsCollapsedSelectionSummary(string value) =>
        Regex.IsMatch((value ?? string.Empty).Trim(), @"^\+\d+$");

    private static async Task<ILocator?> FindStatusOptionByTextAsync(
        IPage page,
        ILocator combo,
        string expectedText)
    {
        var options = await ResolveStatusOptionsAsync(page, combo).ConfigureAwait(false);
        var count = await options.CountAsync().ConfigureAwait(false);
        for (var index = 0; index < count; index++)
        {
            var option = options.Nth(index);
            try
            {
                if (!await option.IsVisibleAsync().ConfigureAwait(false))
                    continue;
                var text = (await option.InnerTextAsync(new() { Timeout = 1200 })
                        .ConfigureAwait(false))
                    .Trim();
                if (string.Equals(
                        NormalizeFilterValue(text),
                        NormalizeFilterValue(expectedText),
                        StringComparison.Ordinal))
                    return option;
            }
            catch
            {
                // 选项可能正在重绘，继续尝试其他候选。
            }
        }

        return null;
    }

    private static async Task<ILocator?> FindVisibleOptionByTextAsync(
        IPage page,
        string expectedText)
    {
        var options = page.Locator("[role='option']");
        var count = await options.CountAsync().ConfigureAwait(false);
        for (var index = 0; index < count; index++)
        {
            var option = options.Nth(index);
            try
            {
                if (!await option.IsVisibleAsync().ConfigureAwait(false))
                    continue;
                var text = await ReadInnerTextAsync(option).ConfigureAwait(false);
                if (string.Equals(text, expectedText.Replace(" ", string.Empty),
                        StringComparison.Ordinal))
                {
                    return option;
                }
            }
            catch
            {
                // 下拉选项可能正在重绘，继续尝试其他候选。
            }
        }

        return null;
    }

    private static async Task<string> ReadInnerTextAsync(ILocator locator)
    {
        try
        {
            return (await locator.InnerTextAsync(new() { Timeout = 1500 }).ConfigureAwait(false))
                .Replace(" ", string.Empty, StringComparison.Ordinal)
                .Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<ILocator?> FindNextPageButtonAsync(IPage page)
    {
        foreach (var selector in new[]
                 {
                     ".semi-page-item-next",
                     ".semi-page-next",
                     ".semi-pagination-item-next",
                     ".semi-page-item[aria-label*='next' i]",
                     ".semi-pagination [class*='next' i]",
                     "[aria-label='Next page']",
                     "[aria-label='Next Page']",
                     "[aria-label='下一页']",
                     "button[aria-label='next']",
                     "button[title='下一页']",
                 })
        {
            var candidates = page.Locator(selector);
            var count = await candidates.CountAsync().ConfigureAwait(false);
            for (var index = 0; index < count; index++)
            {
                var candidate = candidates.Nth(index);
                try
                {
                    if (await candidate.IsVisibleAsync().ConfigureAwait(false))
                        return candidate;
                }
                catch
                {
                    // 分页可能正在重绘，继续尝试其他候选。
                }
            }
        }

        return null;
    }

    private static async Task<int?> TryReadTotalCountAsync(IPage page)
    {
        string bodyText;
        try
        {
            bodyText = await page.Locator("body").InnerTextAsync(
                    new() { Timeout = 3000 })
                .ConfigureAwait(false);
        }
        catch
        {
            return null;
        }

        var totals = new List<int>();
        foreach (var pattern in new[]
                 {
                     @"共\s*(?<count>\d[\d,]*)\s*条",
                     @"共\s*(?<count>\d[\d,]*)\s*个",
                     @"\btotal\s*:?\s*(?<count>\d[\d,]*)\b",
                 })
        {
            var matches = Regex.Matches(
                bodyText,
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (Match match in matches)
            {
                var raw = match.Groups["count"].Value.Replace(",", string.Empty);
                if (int.TryParse(raw, out var count) && count > 0)
                    totals.Add(count);
            }
        }

        return totals.Count == 0 ? null : totals.Max();
    }

    private static async Task<int?> TryReadPageSizeAsync(IPage page)
    {
        var combo = await FindComboboxContainingTextAsync(page, "每页条数").ConfigureAwait(false);
        if (combo is null)
            return null;
        var text = await ReadInnerTextAsync(combo).ConfigureAwait(false);
        var match = Regex.Match(text, @"每页条数[：:]?(?<count>\d+)");
        return match.Success && int.TryParse(match.Groups["count"].Value, out var count) && count > 0
            ? count
            : null;
    }

    internal static int? ExpectedRowCount(
        int? expectedTotal,
        int? pageSize,
        int pageNumber)
    {
        if (expectedTotal is not > 0 || pageSize is not > 0 || pageNumber <= 0)
            return null;
        var remaining = expectedTotal.Value - ((pageNumber - 1) * pageSize.Value);
        return remaining <= 0 ? 0 : Math.Min(pageSize.Value, remaining);
    }

    internal static int? ExpectedPageCount(int? expectedTotal, int? pageSize)
    {
        if (expectedTotal is not > 0 || pageSize is not > 0)
            return null;
        return (int)Math.Ceiling(expectedTotal.Value / (double)pageSize.Value);
    }

    internal static bool IsPageReadinessSampleAcceptable(
        int? expectedPageNumber,
        int? activePageNumber,
        int? expectedVisibleRowCount,
        int actualVisibleRowCount,
        string? previousFingerprint,
        string currentFingerprint)
    {
        if (expectedPageNumber.HasValue && activePageNumber != expectedPageNumber)
            return false;
        if (actualVisibleRowCount <= 0 || string.IsNullOrWhiteSpace(currentFingerprint))
            return false;
        if (expectedVisibleRowCount.HasValue &&
            actualVisibleRowCount != expectedVisibleRowCount.Value)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(previousFingerprint) ||
               !string.Equals(previousFingerprint, currentFingerprint, StringComparison.Ordinal);
    }

    private static async Task<bool> IsDisabledAsync(ILocator locator)
    {
        try
        {
            if (await locator.IsDisabledAsync().ConfigureAwait(false))
                return true;
        }
        catch
        {
            // li 等非表单节点不支持 IsDisabled，继续检查属性。
        }

        var ariaDisabled = await locator.GetAttributeAsync("aria-disabled").ConfigureAwait(false);
        var className = await locator.GetAttributeAsync("class").ConfigureAwait(false) ?? string.Empty;
        return string.Equals(ariaDisabled, "true", StringComparison.OrdinalIgnoreCase) ||
               className.Contains("disabled", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<TikTokSeriesPageReadinessSnapshot>
        ReadPageReadinessSnapshotAsync(IPage page)
    {
        var json = await page.EvaluateAsync<string>(
            """
            () => {
              const visible = element => {
                if (!(element instanceof HTMLElement)) return false;
                const style = getComputedStyle(element);
                const rect = element.getBoundingClientRect();
                return style.display !== 'none' && style.visibility !== 'hidden' &&
                  Number(style.opacity || '1') > 0 && rect.width > 0 && rect.height > 0;
              };
              let rows = [...document.querySelectorAll('tbody tr')].filter(visible);
              if (rows.length === 0)
                rows = [...document.querySelectorAll('[role="rowgroup"] [role="row"]')]
                  .filter(visible);
              if (rows.length === 0)
                rows = [...document.querySelectorAll('tr')].filter(visible);
              const keys = rows.map(row => {
                const text = (row.innerText || row.textContent || '').trim();
                const id = text.match(/\b\d{16,20}\b/)?.[0];
                return id || text.replace(/\s+/g, ' ').slice(0, 160);
              });
              const active = [...document.querySelectorAll(
                '.semi-page-item-active, .semi-pagination-item-active, [aria-current="page"]')]
                .find(visible);
              const activeText = (active?.innerText || active?.textContent || '').trim();
              const activePageNumber = /^\d+$/.test(activeText) ? Number(activeText) : null;
              const bodyText = document.body?.innerText || '';
              const rangeText = bodyText.match(
                /显示第\s*\d+\s*条-第\s*\d+\s*条，?共\s*\d+\s*条/)?.[0] || '';
              return JSON.stringify({
                activePageNumber,
                visibleRowCount: rows.length,
                fingerprint: keys.join('|'),
                rangeText,
              });
            }
            """).ConfigureAwait(false);
        return ParsePageReadinessSnapshot(json);
    }

    internal static TikTokSeriesPageReadinessSnapshot ParsePageReadinessSnapshot(
        string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("原创管理分页就绪快照为空。");
        return JsonSerializer.Deserialize<TikTokSeriesPageReadinessSnapshot>(
                   json,
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidDataException("原创管理分页就绪快照无法解析。");
    }

    private static async Task<bool> WaitForPageReadyAsync(
        IPage page,
        int? expectedPageNumber,
        int? expectedVisibleRowCount,
        string? previousFingerprint,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        string? stableFingerprint = null;
        var stableSamples = 0;
        const int requiredStableSamples = 2;
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(20))
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await ReadPageReadinessSnapshotAsync(page).ConfigureAwait(false);
            var fingerprint = snapshot.Fingerprint;
            if (IsPageReadinessSampleAcceptable(
                    expectedPageNumber,
                    snapshot.ActivePageNumber,
                    expectedVisibleRowCount,
                    snapshot.VisibleRowCount,
                    previousFingerprint,
                    fingerprint))
            {
                if (string.Equals(stableFingerprint, fingerprint, StringComparison.Ordinal))
                    stableSamples++;
                else
                {
                    stableFingerprint = fingerprint;
                    stableSamples = 1;
                }

                if (stableSamples >= requiredStableSamples)
                    return true;
            }
            else
            {
                stableFingerprint = null;
                stableSamples = 0;
            }

            await page.WaitForTimeoutAsync(250).ConfigureAwait(false);
        }

        return false;
    }

    private static string NormalizeTitle(string value) =>
        Regex.Replace(
                (value ?? string.Empty)
                .Replace('\u00A0', ' ')
                .Replace("\u200B", string.Empty, StringComparison.Ordinal)
                .Replace("\u200C", string.Empty, StringComparison.Ordinal)
                .Replace("\u200D", string.Empty, StringComparison.Ordinal)
                .Replace("\uFEFF", string.Empty, StringComparison.Ordinal),
                @"\s+",
                " ")
            .Trim();

    private static async Task<ILocator?> FindSearchInputAsync(IPage page)
    {
        foreach (var selector in new[]
                 {
                     "input[placeholder*='短剧']",
                     "input[placeholder*='搜索']",
                     "input[placeholder*='查询']",
                     "input[type='search']",
                 })
        {
            var locator = page.Locator(selector).First;
            if (await locator.CountAsync().ConfigureAwait(false) == 0)
                continue;
            try
            {
                if (await locator.IsVisibleAsync().ConfigureAwait(false))
                    return locator;
            }
            catch
            {
                // 尝试下一个定位器。
            }
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>> FindSeriesUrlsAsync(
        IPage page,
        ILocator row)
    {
        var links = row.Locator("a[href*='/series/detail/'], a[href*='/series/draft/']");
        var count = await links.CountAsync().ConfigureAwait(false);
        var urls = new List<string>();
        for (var index = 0; index < count; index++)
        {
            var href = await links.Nth(index).GetAttributeAsync("href").ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(href))
                continue;
            urls.Add(new Uri(new Uri(page.Url), href).ToString());
        }

        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string ExtractStatus(IReadOnlyList<string> lines, string rawText)
    {
        foreach (var marker in StatusMarkers)
        {
            var exact = lines.FirstOrDefault(line =>
                string.Equals(line, marker, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(exact))
                return marker;
        }

        foreach (var marker in StatusMarkers.Where(marker =>
                     !string.Equals(marker, "Published", StringComparison.OrdinalIgnoreCase)))
        {
            if (rawText.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return marker;
        }

        return Regex.IsMatch(rawText, @"\bPublished\b", RegexOptions.IgnoreCase)
            ? "Published"
            : "状态未知";
    }

    private static string ExtractSeriesId(string url)
    {
        var match = SeriesIdPattern.Match(url ?? string.Empty);
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private static string BuildFallbackUrl(string rawText, IReadOnlyList<string> ids, string? pageUrl = null)
    {
        if (ids.Count != 1)
            return string.Empty;
        var segment = rawText.Contains("草稿", StringComparison.OrdinalIgnoreCase) ||
                      rawText.Contains("Draft", StringComparison.OrdinalIgnoreCase)
            ? "draft"
            : "detail";
        var origin = TikTokApiSites.IsInternationalHost(pageUrl)
            ? TikTokApiSites.InternationalOrigin
            : TikTokApiSites.DomesticOrigin;
        return $"{origin}/series/{segment}/{ids[0]}";
    }

    private static bool IsLoginPage(string? url) =>
        (url ?? string.Empty).Contains("/login", StringComparison.OrdinalIgnoreCase);

    internal sealed record SeriesListDocument(IReadOnlyList<TikTokSeriesListRow> Rows, int? Total);

    internal sealed record CompleteSeriesListPage(IReadOnlyList<TikTokSeriesListRow> Rows, int? Total, bool? HasMore);

    internal static CompleteSeriesListPage ParseCompleteSeriesListPage(JsonElement root, string? site)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data))
            throw new InvalidOperationException("剧集列表缺少数据。");

        var array = data;
        if (data.ValueKind == JsonValueKind.Object)
        {
            var lists = new[] { "seriesList", "list", "rows", "items", "records" }
                .Where(name => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
                .ToArray();
            if (lists.Length != 1)
                throw new InvalidOperationException("无法确认剧集列表的数据格式。");
            array = data.GetProperty(lists[0]);
        }
        if (array.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("剧集列表缺少可核对的项目数组。");

        int? total = null;
        bool? hasMore = null;
        ReadPageMetadata(root);
        if (data.ValueKind == JsonValueKind.Object)
            ReadPageMetadata(data);

        var rows = new List<TikTokSeriesListRow>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            var row = new List<TikTokSeriesListRow>();
            if (item.ValueKind == JsonValueKind.Object)
                ConsiderSeriesRow(item, row, site);
            if (row.Count != 1)
                throw new InvalidOperationException("列表有剧集缺少完整剧名或剧集 ID。");
            rows.Add(row[0]);
        }
        return new CompleteSeriesListPage(rows, total, hasMore);

        void ReadPageMetadata(JsonElement page)
        {
            foreach (var key in new[] { "total", "totalCount", "totalNum" })
            {
                if (!page.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
                    continue;
                var parsed = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count)
                    ? count
                    : value.ValueKind == JsonValueKind.String &&
                      int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out count)
                        ? count
                        : -1;
                if (parsed < 0 || (total is { } previous && previous != parsed))
                    throw new InvalidOperationException("列表的项目总数无效或不一致。");
                total = parsed;
            }

            if (!page.TryGetProperty("hasMore", out var hasMoreValue))
                return;
            var parsedHasMore = hasMoreValue.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when hasMoreValue.TryGetInt32(out var flag) && flag is 0 or 1 => flag == 1,
                _ => throw new InvalidOperationException("列表的下一页标记无效。"),
            };
            if (hasMore is { } previousHasMore && previousHasMore != parsedHasMore)
                throw new InvalidOperationException("列表的下一页标记不一致。");
            hasMore = parsedHasMore;
        }
    }

    internal static SeriesListDocument ParseSeriesList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new SeriesListDocument([], null);
        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseSeriesList(document.RootElement);
        }
        catch (JsonException)
        {
            return new SeriesListDocument([], null);
        }
    }

    internal static SeriesListDocument ParseSeriesList(JsonElement root, string? site = null)
    {
        var rows = new List<TikTokSeriesListRow>();
        CollectSeriesRows(root, rows, 0, site);
        return new SeriesListDocument(DistinctSeriesRows(rows), ReadSeriesTotal(root));
    }

    private static async Task EnsureSeriesOriginAsync(IPage page, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsLoginPage(page.Url))
            throw new InvalidOperationException("TikTok 登录态失效，请先重新登录当前账号。");
        if (TikTokApiSites.IsConsoleHost(page.Url))
            return;

        await page.GotoAsync(TikTokUrls.DefaultSeriesListUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 90000,
        }).ConfigureAwait(false);
        if (IsLoginPage(page.Url))
            throw new InvalidOperationException("TikTok 登录态失效，请先重新登录当前账号。");
    }

    private static async Task<JsonDocument> PostSeriesListAsync(IPage page, string body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await page.EvaluateAsync<JsonElement>(
            """
            async ([path, body]) => {
              const res = await fetch(path, {
                method: 'POST',
                credentials: 'include',
                headers: { 'content-type': 'application/json' },
                body,
              });
              return { status: res.status, text: await res.text() };
            }
            """,
            new object[] { ListSeriesPath, body }).ConfigureAwait(false);
        var status = result.TryGetProperty("status", out var statusElement) && statusElement.TryGetInt32(out var statusValue)
            ? statusValue
            : 0;
        var text = result.TryGetProperty("text", out var textElement) ? textElement.GetString() ?? "" : "";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"原剧管理列表接口返回无法解析（HTTP {status}）。");
        }

        var root = document.RootElement;
        var code = root.TryGetProperty("code", out var codeElement) && codeElement.TryGetInt64(out var codeValue)
            ? codeValue
            : -1;
        if (status is < 200 or >= 300 || code != 0)
        {
            var message = root.TryGetProperty("message", out var messageElement) &&
                          messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString() ?? ""
                : "";
            document.Dispose();
            if (message.Length > 180)
                message = message[..180];
            throw new InvalidOperationException($"原剧管理列表接口失败（HTTP {status}，code {code}）：{message}");
        }

        return document;
    }

    private static void CollectSeriesRows(JsonElement element, List<TikTokSeriesListRow> rows, int depth, string? site)
    {
        if (depth > 8)
            return;
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                CollectSeriesRows(item, rows, depth + 1, site);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        ConsiderSeriesRow(element, rows, site);
        foreach (var property in element.EnumerateObject())
            CollectSeriesRows(property.Value, rows, depth + 1, site);
    }

    private static void ConsiderSeriesRow(JsonElement element, List<TikTokSeriesListRow> rows, string? site)
    {
        if (element.TryGetProperty("orderNum", out _) || element.TryGetProperty("videoId", out _))
            return;

        var title = ReadDirectText(element, "title", "seriesTitle", "dramaTitle");
        var seriesId = ReadDirectSeriesId(element);
        var status = ReadDirectStatus(element);
        foreach (var name in new[] { "seriesInfo", "series", "drama", "baseInfo", "info" })
        {
            if (!element.TryGetProperty(name, out var child) || child.ValueKind != JsonValueKind.Object)
                continue;
            title ??= ReadDirectText(child, "title", "seriesTitle", "dramaTitle");
            seriesId ??= ReadDirectSeriesId(child);
            if (string.IsNullOrWhiteSpace(status))
                status = ReadDirectStatus(child);
        }

        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(seriesId))
            return;

        var label = status ?? "";
        rows.Add(new TikTokSeriesListRow(
            title.Trim(),
            label,
            seriesId,
            BuildSeriesUrl(label, seriesId, site),
            string.IsNullOrWhiteSpace(label)
                ? $"{title.Trim()} ID: {seriesId}"
                : $"{title.Trim()} ID: {seriesId} {label}"));
    }

    private static string? ReadDirectText(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
                continue;
            var text = value.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text))
                return text;
        }

        return null;
    }

    private static string? ReadDirectSeriesId(JsonElement element)
    {
        foreach (var name in new[] { "seriesId", "id", "dramaId", "contractId" })
        {
            if (!element.TryGetProperty(name, out var value))
                continue;
            var raw = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            };
            var trimmed = raw?.Trim() ?? "";
            var match = SeriesIdPattern.Match(trimmed);
            if (match.Success && string.Equals(match.Value, trimmed, StringComparison.Ordinal))
                return trimmed;
        }

        return null;
    }

    private static string? ReadDirectStatus(JsonElement element)
    {
        foreach (var name in new[] { "presentationStatus", "status", "seriesStatus" })
        {
            if (!element.TryGetProperty(name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
                return DescribePresentationStatus(number);
            if (value.ValueKind == JsonValueKind.Object)
            {
                var nested = ReadDirectStatus(value);
                if (!string.IsNullOrWhiteSpace(nested))
                    return nested;
                continue;
            }

            if (value.ValueKind != JsonValueKind.String)
                continue;
            var text = value.GetString()?.Trim() ?? "";
            if (text.Length == 0)
                continue;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return DescribePresentationStatus(parsed);
            return DescribePresentationStatusName(text);
        }

        return null;
    }

    internal static string DescribePresentationStatus(int status) => status switch
    {
        11 => "已删除",
        12 or 21 => "已下架",
        31 => "草稿",
        32 => "网盘解析中",
        33 => "版权审核中",
        34 => "网盘解析失败",
        41 => "申诉拒绝",
        42 or 43 => "审核未通过",
        44 => "分发受限",
        45 => "部分集审核未通过",
        46 => "部分集分发受限",
        47 => "版权审核未通过",
        51 => "申诉中",
        52 => "视频检测中",
        53 => "处理中",
        54 => "审核中",
        61 => "可优化",
        71 => "发布中",
        72 => "已发布",
        _ => status.ToString(CultureInfo.InvariantCulture),
    };

    private static string DescribePresentationStatusName(string text)
    {
        if (text.Contains("草稿", StringComparison.Ordinal) ||
            text.Equals("InDraft", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("Draft", StringComparison.OrdinalIgnoreCase))
            return "草稿";
        if (text.Equals("Published", StringComparison.OrdinalIgnoreCase))
            return "已发布";
        if (text.Equals("CopyrightReviewing", StringComparison.OrdinalIgnoreCase))
            return "版权审核中";
        if (text.Equals("InReview", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("Reviewing", StringComparison.OrdinalIgnoreCase))
            return "审核中";
        return text;
    }

    private static string BuildSeriesUrl(string status, string seriesId, string? site)
    {
        var segment = status.Contains("草稿", StringComparison.Ordinal) ? "draft" : "detail";
        return $"{TikTokApiSites.Origin(site)}/series/{segment}/{seriesId}";
    }

    private static int? ReadSeriesTotal(JsonElement root)
    {
        int? total = ReadTotal(root);
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object)
            total ??= ReadTotal(data);
        return total;
    }

    private static int? ReadTotal(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var name in new[] { "total", "totalCount", "totalNum" })
        {
            if (!element.TryGetProperty(name, out var value) || !value.TryGetInt32(out var number))
                continue;
            if (number is >= 0 and < 1_000_000)
                return number;
        }

        return null;
    }

    private static IReadOnlyList<TikTokSeriesListRow> DistinctSeriesRows(List<TikTokSeriesListRow> rows)
    {
        var byId = new Dictionary<string, TikTokSeriesListRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.SeriesId))
                continue;
            if (!byId.TryGetValue(row.SeriesId, out var existing) ||
                string.IsNullOrWhiteSpace(existing.PlatformStatus))
                byId[row.SeriesId] = row;
        }

        return byId.Values.ToArray();
    }
}
