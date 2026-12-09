using PublisherShared.Scheduling;
using PublisherShared.Licensing;
using System.Collections.Concurrent;
using System.Diagnostics;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using TikTokPublisher.Core.Archive;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Core.Queue;

public sealed class QueueWorkerProgress
{
    public required string WorkspaceRoot { get; init; }
    public string BatchId { get; init; } = "";
    public QueueProjectItem? Item { get; init; }
    public string Message { get; init; } = "";
    public string? StepKey { get; init; }
    public string? PlatformDailyLimitAccountId { get; init; }
}

public sealed class QueueWorkerSummary
{
    public int TotalCount { get; init; }
    public int SuccessCount { get; init; }
    public int FailedCount { get; init; }
    public int StoppedAccountCount { get; init; }
    public bool Stopped { get; init; }
}

/// <summary>由 UI 层提供内置浏览器 CDP 与剧集发布能力。</summary>
public interface IQueuePublishHost
{
    Task<QueueBrowserReadyResult> EnsureAccountBrowserReadyAsync(
        TikTokAccountProfile account,
        Action<string>? log,
        CancellationToken ct);
    Task<PublishResult> PublishProjectAsync(
        TikTokAccountProfile account,
        QueueProjectItem project,
        FinalAction finalAction,
        QueueRunOptions options,
        Action<string> log,
        CancellationToken ct);

    Task<QueueRoleVideoFallbackResult> DownloadRoleReferenceEpisodesAsync(
        string workspaceRoot,
        TikTokAccountProfile account,
        QueueProjectItem project,
        IReadOnlyList<int> episodeNumbers,
        Action<string> log,
        CancellationToken ct) =>
        Task.FromResult(QueueRoleVideoFallbackResult.NotAvailable(
            "当前队列宿主未提供 TikTok 已上传视频补源能力。"));
}

public sealed record QueueRoleVideoFallbackResult(
    bool Ok,
    string Message,
    IReadOnlyDictionary<int, string> EpisodeFiles)
{
    public static QueueRoleVideoFallbackResult NotAvailable(string message) =>
        new(false, message, new Dictionary<int, string>());
}

internal delegate Task<string> QueueProofMaterialPrerequisite(
    QueueProjectItem item,
    TikTokAccountProfile? account,
    Action<string>? log,
    CancellationToken cancellationToken);

internal delegate Task<string> QueueProofMaterialPrerequisiteWithFallback(
    QueueProjectItem item,
    TikTokAccountProfile? account,
    Action<string>? log,
    CancellationToken cancellationToken,
    RoleReferenceEpisodeFallback? episodeFallback,
    QueueRunOptions runOptions);

internal interface IQueueStepException
{
    string StepKey { get; }
}

internal sealed class QueueStepExecutionException(string stepKey, Exception innerException)
    : Exception(innerException.Message, innerException), IQueueStepException
{
    public string StepKey { get; } = stepKey;
}

internal sealed class QueueStepCanceledException(
    string stepKey,
    OperationCanceledException innerException)
    : OperationCanceledException(innerException.Message, innerException, innerException.CancellationToken),
        IQueueStepException
{
    public string StepKey { get; } = stepKey;
}

public sealed class QueueSelectedStepsCompletedException()
    : InvalidOperationException(QueueWorkerRunner.NoRunnableSelectedProjectsMessage);

/// <summary>工作目录队列 Worker（预处理步骤 + <c>upload_series</c>，支持项目级并行）。</summary>
public sealed class QueueWorkerRunner
{
    internal const string NoRunnableSelectedProjectsMessage = "项目筛选未匹配到可执行的队列项目，队列未启动。";
    private const int ProjectConcurrencyHardMax = 20;

    private readonly UploadSlotCoordinator _uploadSlots;
    private readonly QueueProjectSlotCoordinator? _projectSlots;
    private readonly Dictionary<QueueProjectItem, string> _heldProjectSlots = new(ReferenceEqualityComparer.Instance);
    private readonly QueueProofMaterialPrerequisiteWithFallback _ensureProofMaterial;
    private readonly IDramaDownloader? _dramaDownloader;
    private readonly List<QueueProjectItem> _incomingItems = new();
    private readonly ConcurrentDictionary<string, bool> _automaticRetryProjects = new(StringComparer.OrdinalIgnoreCase);
    internal event Action? AutomaticRetryChanged;
    internal event Action? ProjectOccupancyChanged;
    internal Func<string, bool>? IsUploadQuotaFull { get; init; }

    internal IReadOnlyList<(string AccountId, string ProjectDir, string Title, bool UploadUnconfirmed)> ActiveDispatchProjects()
    {
        lock (_heldProjectSlots)
            return _heldProjectSlots.Select(pair => (pair.Value, pair.Key.ProjectDir,
                string.IsNullOrWhiteSpace(pair.Key.OriginalTitle) ? pair.Key.Title : pair.Key.OriginalTitle,
                pair.Key.UploadConfirmationPending)).ToArray();
    }
    internal IReadOnlyDictionary<string, bool> AutomaticRetryProjects() =>
        new Dictionary<string, bool>(_automaticRetryProjects, StringComparer.OrdinalIgnoreCase);
    private readonly List<QueueProjectItem> _incomingVisibleOnly = new();
    private readonly object _incomingLock = new();
    private bool _acceptingItems = true;
    private bool _runStarted;
    private IList<QueueProjectItem>? _runItems;
    private Action<IReadOnlyList<QueueProjectItem>>? _runPersist;
    private readonly HashSet<string> _removedProjectDirs = new(StringComparer.OrdinalIgnoreCase);
    public ManualInterventionCoordinator ManualIntervention { get; } = new();
    private volatile bool _isWaitingForProjectSlot;
    internal bool IsWaitingForProjectSlot => _isWaitingForProjectSlot;
    internal WorkspaceQueueActivity UploadWaitActivity => _uploadWaitActivity;
    private volatile WorkspaceQueueActivity _uploadWaitActivity;
    private volatile bool _isWaitingForDownloadRateLimit;
    internal bool IsWaitingForDownloadRateLimit => _isWaitingForDownloadRateLimit;
    internal const string DownloadRateLimitExhausted = "DramaBox 签名限流，自动重试已耗尽";
    private const int DownloadRateLimitRetryCount = XingeAutoPublishRecovery.LocalRetryLimit;

    private sealed record DownloadRetry(DateTimeOffset RetryAt, int Attempts, DramaDownloadResume? Resume);
    internal event Action? ProjectSlotWaitChanged;

    private void SetWaitingForProjectSlot(bool waiting)
    {
        if (_isWaitingForProjectSlot == waiting)
            return;
        _isWaitingForProjectSlot = waiting;
        ProjectSlotWaitChanged?.Invoke();
    }

    internal static bool IsQueueWaitingForProjectSlot(
        bool hasActiveProjects, IEnumerable<QueueProjectItem> pendingProjects, IReadOnlySet<QueueProjectItem> blockedProjects)
    {
        if (hasActiveProjects || blockedProjects.Count == 0)
            return false;

        var hasPending = false;
        foreach (var item in pendingProjects)
        {
            if (!item.Enabled)
                continue;
            if (!blockedProjects.Contains(item))
                return false;
            hasPending = true;
        }
        return hasPending;
    }

    /// <param name="sharedProjectSlots">
    /// 本机所有账号队列共享的剧集名额。传入后，同时运行剧集、账号顺序和全机上传上限按系统设置生效。
    /// </param>
    public QueueWorkerRunner(
        UploadSlotCoordinator? sharedUploadSlots = null,
        QueueProjectSlotCoordinator? sharedProjectSlots = null)
        : this(
            (item, account, log, ct, episodeFallback, runOptions) =>
                TikTokProofMaterialService.EnsureCurrentForUploadAsync(
                    item,
                    account,
                    log,
                    ct,
                    episodeFallback,
                    runOptions),
            sharedUploadSlots,
            sharedProjectSlots)
    {
    }

    internal QueueWorkerRunner(
        QueueProofMaterialPrerequisite ensureProofMaterial,
        UploadSlotCoordinator? sharedUploadSlots = null,
        QueueProjectSlotCoordinator? sharedProjectSlots = null,
        IDramaDownloader? dramaDownloader = null)
        : this(
            (item, account, log, ct, _, _) => ensureProofMaterial(item, account, log, ct),
            sharedUploadSlots,
            sharedProjectSlots)
    {
        _dramaDownloader = dramaDownloader;
    }

    private QueueWorkerRunner(
        QueueProofMaterialPrerequisiteWithFallback ensureProofMaterial,
        UploadSlotCoordinator? sharedUploadSlots,
        QueueProjectSlotCoordinator? sharedProjectSlots)
    {
        _ensureProofMaterial = ensureProofMaterial ?? throw new ArgumentNullException(nameof(ensureProofMaterial));
        _uploadSlots = sharedUploadSlots ?? new UploadSlotCoordinator();
        _projectSlots = sharedProjectSlots;
    }

    /// <summary>
    /// 取消本次运行里除保留项目以外的勾选。已经开始的项目继续跑完，还没开始的不再执行。
    /// </summary>
    public int UncheckExcept(IReadOnlyCollection<string> keepProjectDirs)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in keepProjectDirs)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            keep.Add(Path.GetFullPath(path));
        }

        IList<QueueProjectItem>? items;
        Action<IReadOnlyList<QueueProjectItem>>? persist;
        int changed;
        lock (_incomingLock)
        {
            items = _runItems;
            persist = _runPersist;
            if (items is null)
                return 0;

            changed = DisableEnabledProjectsExcept(items, keep);
        }

        if (changed > 0)
            Persist("", items, persist);
        return changed;
    }

    /// <summary>
    /// 从本轮执行列表里拿掉已删除的项目。还没开始的步骤不再执行，之后的落盘也不再写回这些项目。
    /// </summary>
    public int RemoveProjects(IReadOnlyCollection<string> projectDirs)
    {
        var remove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in projectDirs)
        {
            var full = NormalizeProjectDir(path);
            if (full.Length > 0)
                remove.Add(full);
        }

        if (remove.Count == 0)
            return 0;

        IList<QueueProjectItem>? items;
        Action<IReadOnlyList<QueueProjectItem>>? persist;
        var changed = 0;
        lock (_incomingLock)
        {
            foreach (var dir in remove)
            {
                if (_removedProjectDirs.Add(dir))
                    changed++;
            }

            _incomingItems.RemoveAll(item => remove.Contains(NormalizeProjectDir(item.ProjectDir)));
            _incomingVisibleOnly.RemoveAll(item => remove.Contains(NormalizeProjectDir(item.ProjectDir)));
            items = _runItems;
            persist = _runPersist;
            if (items is not null)
            {
                foreach (var item in items)
                {
                    var full = NormalizeProjectDir(item?.ProjectDir);
                    if (full.Length == 0 || !remove.Contains(full) || item is null || !item.Enabled)
                        continue;
                    item.Enabled = false;
                    changed++;
                }
            }
        }

        if (changed > 0 && items is not null)
            Persist("", items, persist);
        return changed;
    }

    /// <summary>
    /// 同一账号里步骤已失败、且上传尚未完成的项目。按加入队列的时间排在新剧前面。
    /// </summary>
    public static IReadOnlyList<string> FailedRetryProjectDirsBefore(
        IEnumerable<QueueProjectItem> items,
        string? accountProfileId,
        IEnumerable<string> excludeProjectDirs)
    {
        var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in excludeProjectDirs)
        {
            var full = NormalizeProjectDir(dir);
            if (full.Length > 0)
                exclude.Add(full);
        }

        var accountId = (accountProfileId ?? "").Trim();
        var ordered = new List<(string QueuedAt, string ProjectDir)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.Archived || !HasRetryableFailure(item))
                continue;
            var id = (item.AccountProfileId ?? "").Trim();
            if (accountId.Length > 0 && id.Length > 0 &&
                !string.Equals(id, accountId, StringComparison.OrdinalIgnoreCase))
                continue;
            var full = NormalizeProjectDir(item.ProjectDir);
            if (full.Length == 0 || exclude.Contains(full) || !seen.Add(full))
                continue;
            ordered.Add((string.IsNullOrWhiteSpace(item.QueuedAt) ? "9999" : item.QueuedAt, full));
        }

        ordered.Sort((left, right) =>
        {
            var byTime = string.Compare(left.QueuedAt, right.QueuedAt, StringComparison.Ordinal);
            return byTime != 0
                ? byTime
                : string.Compare(left.ProjectDir, right.ProjectDir, StringComparison.OrdinalIgnoreCase);
        });
        return ordered.Select(item => item.ProjectDir).ToArray();
    }

    /// <summary>
    /// 今日上传已达标时，取消该账号还没上传完成的项目。已经上传完成的保留。
    /// </summary>
    public static int DisableAccountProjectsBeforeUpload(IEnumerable<QueueProjectItem> items, string? accountProfileId, bool letUploadsFinish = false)
    {
        var accountId = (accountProfileId ?? "").Trim();
        var changed = 0;
        foreach (var item in items)
        {
            if (item is null || item.Archived || !item.Enabled)
                continue;
            var id = (item.AccountProfileId ?? "").Trim();
            if (accountId.Length > 0 && id.Length > 0 &&
                !string.Equals(id, accountId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (HasFinishedUpload(item) || (letUploadsFinish &&
                (item.UploadConfirmationPending || item.StepStates.GetValueOrDefault(QueueStepKeys.UploadSeries) == QueueStepStatus.Running)))
                continue;
            item.Enabled = false;
            changed++;
        }

        return changed;
    }

    public static bool HasFinishedUpload(QueueProjectItem item) =>
        item.StepStates.GetValueOrDefault(QueueStepKeys.UploadSeries) == QueueStepStatus.Completed
        || !string.IsNullOrWhiteSpace(item.UploadCompletedAt);

    public int DisableAccountBeforeUpload(string? accountProfileId, bool letUploadsFinish = false)
    {
        IList<QueueProjectItem>? items;
        Action<IReadOnlyList<QueueProjectItem>>? persist;
        int changed;
        lock (_incomingLock)
        {
            items = _runItems;
            persist = _runPersist;
            if (items is null)
                return 0;
            changed = DisableAccountProjectsBeforeUpload(items, accountProfileId, letUploadsFinish);
        }

        if (changed > 0)
            Persist("", items, persist);
        return changed;
    }

    public static bool HasRetryableFailure(QueueProjectItem item)
    {
        if (item.StepStates.GetValueOrDefault(QueueStepKeys.UploadSeries) == QueueStepStatus.Completed)
            return false;
        if (item.StatusText == QueueStepStatus.Failed)
            return true;
        foreach (var status in item.StepStates.Values)
        {
            if (status == QueueStepStatus.Failed)
                return true;
        }

        return false;
    }

    private static string NormalizeProjectDir(string? projectDir)
    {
        if (string.IsNullOrWhiteSpace(projectDir))
            return "";
        try
        {
            return Path.GetFullPath(projectDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    public static int DisableEnabledProjectsExcept(
        IEnumerable<QueueProjectItem> items,
        IReadOnlyCollection<string> keepProjectDirs)
    {
        var keep = keepProjectDirs as HashSet<string>;
        if (keep is null || keep.Comparer != StringComparer.OrdinalIgnoreCase)
        {
            keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in keepProjectDirs)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                keep.Add(Path.GetFullPath(path));
            }
        }

        var changed = 0;
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.ProjectDir) || !item.Enabled)
                continue;
            if (keep.Contains(Path.GetFullPath(item.ProjectDir)))
                continue;

            item.Enabled = false;
            changed++;
        }

        return changed;
    }

    public int AddItems(IEnumerable<QueueProjectItem> items)
    {
        var added = items
            .Where(item => item.Enabled)
            .Select(CloneQueueItem)
            .ToList();
        if (added.Count == 0)
            return 0;

        lock (_incomingLock)
        {
            if (!_acceptingItems)
                return 0;
            _incomingItems.AddRange(added);
        }
        return added.Count;
    }

    /// <summary>
    /// 放进当前队列的列表里，但不参加这一轮执行。轮流分发时后到的剧要看得见，等当前这部结束再启动。
    /// </summary>
    public int ShowItems(IEnumerable<QueueProjectItem> items)
    {
        var added = items
            .Where(item => item.Enabled)
            .Select(CloneQueueItem)
            .ToList();
        if (added.Count == 0)
            return 0;

        lock (_incomingLock)
        {
            if (!_acceptingItems)
                return 0;
            _incomingVisibleOnly.AddRange(added);
        }

        return added.Count;
    }

    private void StopAcceptingItems()
    {
        lock (_incomingLock)
            _acceptingItems = false;
    }

    private static Dictionary<string, int>? BuildProjectDirOrder(IReadOnlyCollection<string>? projectDirFilter)
    {
        if (projectDirFilter is null)
            return null;
        if (projectDirFilter.Count == 0)
            throw new InvalidOperationException("已指定项目筛选，但筛选列表为空，队列未启动。");

        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in projectDirFilter)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            var fullPath = Path.GetFullPath(path);
            if (!order.ContainsKey(fullPath))
                order[fullPath] = order.Count;
        }

        if (order.Count == 0)
            throw new InvalidOperationException("已指定项目筛选，但筛选列表中没有有效的项目路径，队列未启动。");

        return order;
    }

    public static int ValidateRunSelection(
        IEnumerable<QueueProjectItem> items,
        QueueRunOptions options,
        AccountStore accountStore,
        IReadOnlyCollection<string>? projectDirFilter = null) =>
        ValidateRunSelection(items, options, accountStore, projectDirFilter, settingsLoader: null);

    internal static int ValidateRunSelection(
        IEnumerable<QueueProjectItem> items,
        QueueRunOptions options,
        AccountStore accountStore,
        IReadOnlyCollection<string>? projectDirFilter,
        Func<ClientSettings>? settingsLoader)
    {
        var filterOrder = BuildProjectDirOrder(projectDirFilter);
        var candidates = BuildInitialCandidates(
            items,
            options,
            accountStore,
            filterOrder,
            options.OrderedEnabledSteps(),
            settingsLoader);
        return candidates.Count;
    }

    private static List<QueueProjectItem> BuildInitialCandidates(
        IEnumerable<QueueProjectItem> items,
        QueueRunOptions options,
        AccountStore accountStore,
        Dictionary<string, int>? filterOrder,
        IReadOnlyList<string> orderedSteps,
        Func<ClientSettings>? settingsLoader = null)
    {
        // 一次候选筛选内所有项目、所有步骤共用同一份全局设置，避免逐项逐步读库。
        var settings = new Lazy<ClientSettings>(settingsLoader ?? (() => ClientSettingsStore.Load()));
        var selected = items
            .Where(i => i.Enabled && !i.Archived)
            .Where(i => filterOrder is null || filterOrder.ContainsKey(Path.GetFullPath(i.ProjectDir)))
            .ToList();
        var candidateQuery = selected.Where(i =>
        {
            var account = QueueAccountBindingResolver.Resolve(accountStore, i);
            return orderedSteps.Any(stepKey => ShouldRunStep(i, stepKey, options, account, settings));
        });
        var candidates = filterOrder is not null
            ? candidateQuery
                .OrderBy(i => filterOrder.GetValueOrDefault(Path.GetFullPath(i.ProjectDir), int.MaxValue))
                .ThenBy(i => i.ProjectDir, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : candidateQuery
                .OrderBy(i => string.IsNullOrWhiteSpace(i.QueuedAt) ? "9999" : i.QueuedAt, StringComparer.Ordinal)
                .ThenBy(i => i.ProjectDir, StringComparer.OrdinalIgnoreCase)
                .ToList();

        if (filterOrder is not null && candidates.Count == 0)
        {
            var matchedPaths = selected.Select(i => Path.GetFullPath(i.ProjectDir))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (orderedSteps.Count > 0 && filterOrder.Keys.All(matchedPaths.Contains) &&
                selected.All(i => orderedSteps.All(stepKey => i.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed)))
            {
                throw new QueueSelectedStepsCompletedException();
            }
            throw new InvalidOperationException(NoRunnableSelectedProjectsMessage);
        }
        return candidates;
    }

    public async Task<QueueWorkerSummary> RunAsync(
        string workspaceRoot,
        IList<QueueProjectItem> items,
        QueueRunOptions options,
        IQueuePublishHost host,
        AccountStore accountStore,
        FinalAction finalAction,
        Action<QueueWorkerProgress>? onProgress,
        Action<IReadOnlyList<QueueProjectItem>>? onPersist,
        CancellationToken ct,
        IReadOnlyCollection<string>? projectDirFilter = null)
    {
        lock (_incomingLock)
        {
            if (_runStarted)
                throw new InvalidOperationException("QueueWorkerRunner instances can only be run once.");
            _runStarted = true;
        }

        try
        {
            lock (_incomingLock)
                _runItems = items;
            return await RunCoreAsync(
                workspaceRoot,
                items,
                options,
                host,
                accountStore,
                finalAction,
                onProgress,
                onPersist,
                ct,
                projectDirFilter).ConfigureAwait(false);
        }
        finally
        {
            StopAcceptingItems();
            ReleaseAllProjectSlots();
            lock (_incomingLock)
            {
                _runItems = null;
                _runPersist = null;
            }
        }
    }

    private bool TryAcquireProjectSlot(QueueProjectItem item, string accountKey, int accountOrder)
    {
        if (_projectSlots is null)
            return true;
        lock (_heldProjectSlots)
        {
            if (_heldProjectSlots.ContainsKey(item))
                return true;
            if (!_projectSlots.TryAcquire(accountKey, accountOrder, _uploadSlots))
                return false;
            _heldProjectSlots[item] = accountKey;
            ProjectOccupancyChanged?.Invoke();
            return true;
        }
    }

    private UploadAdmission TryAcquireUploadSlots(QueueProjectItem item, string accountKey, int accountOrder)
    {
        lock (_heldProjectSlots)
        {
            if (_projectSlots is null || _heldProjectSlots.ContainsKey(item))
                return _uploadSlots.TryAcquire(accountKey) ? UploadAdmission.Acquired : UploadAdmission.WaitingForUploadSlot;

            var admission = _projectSlots.TryAcquireForUpload(accountKey, accountOrder, _uploadSlots);
            if (admission == UploadAdmission.Acquired)
            {
                _heldProjectSlots[item] = accountKey;
                ProjectOccupancyChanged?.Invoke();
            }
            return admission;
        }
    }

    private bool HoldsProjectSlot(QueueProjectItem item)
    {
        if (_projectSlots is null)
            return true;
        lock (_heldProjectSlots)
            return _heldProjectSlots.ContainsKey(item);
    }

    private void ReleaseProjectSlot(QueueProjectItem item)
    {
        if (_projectSlots is null)
            return;
        lock (_heldProjectSlots)
        {
            if (_heldProjectSlots.Remove(item, out var accountKey))
            {
                _projectSlots.Release(accountKey);
                ProjectOccupancyChanged?.Invoke();
            }
        }
    }

    private void ReleaseAllProjectSlots()
    {
        _uploadSlots.ClearReady(this);
        if (_projectSlots is null)
            return;
        _projectSlots.ClearDemand(this);
        lock (_heldProjectSlots)
        {
            foreach (var accountKey in _heldProjectSlots.Values)
                _projectSlots.Release(accountKey);
            if (_heldProjectSlots.Count > 0)
            {
                _heldProjectSlots.Clear();
                ProjectOccupancyChanged?.Invoke();
            }
        }
    }

    internal static int AccountOrderOf(AccountStore accountStore, string? accountKey)
    {
        var key = (accountKey ?? "").Trim();
        if (key.Length == 0)
            return int.MaxValue;
        var accounts = accountStore.Accounts;
        for (var i = 0; i < accounts.Count; i++)
        {
            if (string.Equals(accounts[i].Id, key, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return int.MaxValue;
    }

    private async Task<QueueWorkerSummary> RunCoreAsync(
        string workspaceRoot,
        IList<QueueProjectItem> items,
        QueueRunOptions options,
        IQueuePublishHost host,
        AccountStore accountStore,
        FinalAction finalAction,
        Action<QueueWorkerProgress>? onProgress,
        Action<IReadOnlyList<QueueProjectItem>>? onPersist,
        CancellationToken ct,
        IReadOnlyCollection<string>? projectDirFilter = null)
    {
        var workspace = Path.GetFullPath(workspaceRoot);
        lock (_incomingLock)
        {
            _runItems = items;
            _runPersist = onPersist;
        }
        var filterOrder = BuildProjectDirOrder(projectDirFilter);
        var projectConcurrency = Math.Clamp(options.ProjectConcurrency, 1, ProjectConcurrencyHardMax);
        var orderedSteps = options.OrderedEnabledSteps();
        var preUploadSteps = orderedSteps.Where(s => s != QueueStepRegistry.UploadSeries).ToList();
        options = options.Clone();
        IReadOnlyDictionary<string, VideoDedupPreset?> dedupPresets =
            preUploadSteps.Contains(QueueStepRegistry.VideoDedup)
                ? VideoDedupTemplateCatalog.OpenDefault().CaptureRunPresets(accountStore.Accounts.ToArray(),
                    message => System.Diagnostics.Trace.TraceWarning(message))
                : new Dictionary<string, VideoDedupPreset?>(StringComparer.OrdinalIgnoreCase);

        var candidates = BuildInitialCandidates(items, options, accountStore, filterOrder, orderedSteps);
        ManualIntervention.Reset();

        var success = 0;
        var failed = 0;
        var stopped = false;
        var platformLimitedAccounts = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        bool HasPlatformDailyLimit() => !platformLimitedAccounts.IsEmpty &&
            candidates.All(item => platformLimitedAccounts.ContainsKey(SlotAccountOf(item).Key));
        var stateLock = new object();

        var pendingPreUpload = new Queue<(int Index, QueueProjectItem Item)>(
            candidates.Select((item, index) => (index + 1, item)));
        var downloadRetries = new Dictionary<QueueProjectItem, DownloadRetry>();
        var readyForUpload = new Queue<QueueProjectItem>();
        var preUploadTasks = new Dictionary<Task, QueueProjectItem>();
        var preUploadStepsByTask = new Dictionary<Task, IReadOnlyList<string>>();
        var uploadTasks = new Dictionary<Task<bool>, (QueueProjectItem Item, string AccountKey, TikTokAccountProfile Account)>();
        var waitingProjectSlotReported = new HashSet<QueueProjectItem>(ReferenceEqualityComparer.Instance);
        var blockedProjectSlots = new HashSet<QueueProjectItem>(ReferenceEqualityComparer.Instance);
        var limitsRefreshTimer = new Stopwatch();

        var runActionLabel = IsReplaceDraftRun(options)
            ? "新剧替换草稿"
            : IsEditUploadRun(options) ? "编辑剧集" : "队列";
        var enabledStepLabels = FormatEnabledStepLabels(orderedSteps, options);
        Report(onProgress, workspace, null,
            $"开始执行{runActionLabel}，共 {candidates.Count} 个项目（启用步骤：{enabledStepLabels}，" +
            $"强制重跑：{(options.ForceRerunCompletedSteps ? "开" : "关")}，项目并发 {projectConcurrency}）");

        void Mutate(Action action)
        {
            lock (stateLock)
            {
                action();
                Persist(workspace, items, onPersist);
            }
        }

        _automaticRetryProjects.Clear();
        if (options.PrioritizeFailedProjects && !options.ForceRerunCompletedSteps)
        {
            foreach (var item in candidates.Where(item => TikTokAutomaticRetry.IsEligible(item, enabledSteps: orderedSteps)))
                _automaticRetryProjects[item.ProjectDir] = false;
            if (!_automaticRetryProjects.IsEmpty)
                AutomaticRetryChanged?.Invoke();
        }

        Mutate(() =>
        {
            foreach (var item in candidates)
                MarkQueuedForRun(
                    item,
                    orderedSteps,
                    options,
                    QueueAccountBindingResolver.Resolve(accountStore, item));
        });

        (string Key, int Order) SlotAccountOf(QueueProjectItem item)
        {
            var key = QueueAccountBindingResolver.Resolve(accountStore, item)?.Id
                      ?? (item.AccountProfileId ?? "").Trim();
            return (key, AccountOrderOf(accountStore, key));
        }

        void ReportWaitingProjectSlot(QueueProjectItem item)
        {
            if (_projectSlots is null)
                return;
            blockedProjectSlots.Add(item);
            if (!waitingProjectSlotReported.Add(item))
                return;
            Report(
                onProgress,
                workspace,
                item,
                $"等待全局剧集名额（运行中 {_projectSlots.ActiveCount}/{_projectSlots.Capacity}）");
        }

        bool IsCoolingDown(QueueProjectItem item) =>
            downloadRetries.TryGetValue(item, out var retry) && retry.RetryAt > DateTimeOffset.UtcNow;

        bool IsBlockedByUploadQuota(string accountId) =>
            !options.ReviewPlatformBeforeUpload && !options.IsCopyrightProofOnlyRun() && !IsEditUploadRun(options) && !IsReplaceDraftRun(options) &&
            (platformLimitedAccounts.ContainsKey(accountId) || IsUploadQuotaFull?.Invoke(accountId) == true);

        // 只登记本队列此刻能马上开始的剧，避免本队列自己的项目并发已满时还挡住其他账号。
        void PublishProjectSlotDemand()
        {
            if (_projectSlots is null)
                return;
            var demand = new List<QueueProjectSlotDemand>();

            if (!stopped && !ct.IsCancellationRequested)
            {
                var free = Math.Max(0, projectConcurrency - preUploadTasks.Count);
                foreach (var (_, item) in pendingPreUpload)
                {
                    if (free <= 0)
                        break;
                    if (!item.Enabled || IsCoolingDown(item) ||
                        (!_automaticRetryProjects.IsEmpty && !IsTrackedRetry(item)))
                        continue;
                    var (key, order) = SlotAccountOf(item);
                    if (options.IsXingeAutoPublish && IsBlockedByUploadQuota(key))
                        continue;
                    demand.Add(new(key, order, 1));
                    free--;
                }

                foreach (var item in readyForUpload)
                {
                    if (!item.Enabled ||
                        QueueAccountBindingResolver.Resolve(accountStore, item) is not { } account ||
                        IsBlockedByUploadQuota(account.Id))
                        continue;
                    demand.Add(new(account.Id, AccountOrderOf(accountStore, account.Id), 1, ReadyToUpload: true));
                }
            }

            _projectSlots.SetDemand(this, demand);
        }

        void PublishUploadReady()
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in readyForUpload)
            {
                if (!item.Enabled)
                    continue;
                var account = QueueAccountBindingResolver.Resolve(accountStore, item);
                if (account is null || string.IsNullOrWhiteSpace(account.Id) || IsBlockedByUploadQuota(account.Id))
                    continue;
                counts[account.Id] = counts.GetValueOrDefault(account.Id) + 1;
            }

            _uploadSlots.SetReady(
                this,
                counts.Select(pair => new UploadReadyDemand(pair.Key, pair.Value)).ToArray());
        }

        void RefreshSharedLimits()
        {
            if (_projectSlots is null || (limitsRefreshTimer.IsRunning && limitsRefreshTimer.Elapsed < TimeSpan.FromSeconds(5)))
                return;
            limitsRefreshTimer.Restart();
            try
            {
                var limits = ClientSettingsStore.Load();
                _projectSlots.Configure(
                    limits.TiktokGlobalProjectConcurrency,
                    QueueProjectSlotCoordinator.SlotModeForServer(limits.ServerDispatchMode));
                _uploadSlots.Configure(limits.TiktokUploadConcurrency);
            }
            catch
            {
                // 读设置失败时沿用上一次的上限。
            }
        }

        bool IsTrackedRetry(QueueProjectItem item) => _automaticRetryProjects.ContainsKey(item.ProjectDir);

        void FinishTrackedRetry(QueueProjectItem item)
        {
            if (_automaticRetryProjects.TryRemove(item.ProjectDir, out _))
                AutomaticRetryChanged?.Invoke();
        }

        void BeginTrackedRetry(QueueProjectItem item)
        {
            if (_automaticRetryProjects.TryUpdate(item.ProjectDir, true, false))
            {
                item.AutomaticRetryAttempts++;
                Persist(workspace, items, onPersist);
                AutomaticRetryChanged?.Invoke();
            }
        }

        void RetryOrFinish(QueueProjectItem item)
        {
            if (!options.PrioritizeFailedProjects || options.ForceRerunCompletedSteps ||
                stopped || ct.IsCancellationRequested ||
                !TikTokAutomaticRetry.IsEligible(item, enabledSteps: options.OrderedEnabledSteps()))
            {
                FinishTrackedRetry(item);
                return;
            }

            _automaticRetryProjects[item.ProjectDir] = false;
            pendingPreUpload.Enqueue((candidates.IndexOf(item) + 1, item));
            Persist(workspace, items, onPersist);
            AutomaticRetryChanged?.Invoke();
        }

        void FillPreUploadSlots()
        {
            lock (stateLock)
            {
                var entries = pendingPreUpload.OrderByDescending(entry => IsTrackedRetry(entry.Item)).ToList();
                pendingPreUpload.Clear();
                var waiting = new List<(int Index, QueueProjectItem Item)>();
                foreach (var entry in entries)
                {
                    if (stopped || HasPlatformDailyLimit() || ct.IsCancellationRequested || preUploadTasks.Count >= projectConcurrency)
                    {
                        waiting.Add(entry);
                        continue;
                    }

                    var item = entry.Item;
                    if (!item.Enabled)
                    {
                        downloadRetries.Remove(item);
                        FinishTrackedRetry(item);
                        continue;
                    }
                    if (options.IsXingeAutoPublish && IsBlockedByUploadQuota(SlotAccountOf(item).Key))
                    {
                        downloadRetries.Remove(item);
                        FinishTrackedRetry(item);
                        continue;
                    }
                    if (IsCoolingDown(item))
                    {
                        waiting.Add(entry);
                        continue;
                    }
                    if (!_automaticRetryProjects.IsEmpty && !IsTrackedRetry(item))
                    {
                        waiting.Add(entry);
                        continue;
                    }
                    if (!ClientFeaturePermissions.Allows("tiktok"))
                    {
                        MarkStopped(item, item.CurrentStep);
                        FinishTrackedRetry(item);
                        Report(onProgress, workspace, item, "当前用户无 TikTok 功能权限，暂停新项目。");
                        Persist(workspace, items, onPersist);
                        continue;
                    }
                    var currentSteps = options.OrderedEnabledSteps();
                    var itemPreUploadSteps = currentSteps
                        .Where(step => step != QueueStepRegistry.UploadSeries)
                        .ToList();
                    if (itemPreUploadSteps.Count > 0)
                    {
                        var slotAccount = SlotAccountOf(item);
                        if (!TryAcquireProjectSlot(item, slotAccount.Key, slotAccount.Order))
                        {
                            waiting.Add(entry);
                            ReportWaitingProjectSlot(item);
                            continue;
                        }
                    }

                    waitingProjectSlotReported.Remove(item);
                    MarkQueuedForRun(
                        item,
                        currentSteps,
                        options,
                        QueueAccountBindingResolver.Resolve(accountStore, item));

                    if (itemPreUploadSteps.Count > 0)
                    {
                        BeginTrackedRetry(item);
                        var captured = item;
                        var downloadResume = downloadRetries.GetValueOrDefault(item)?.Resume;
                        var task = MakeUniqueTask(StartPreUploadPipeline(
                            () => RunPreUploadPipelineAsync(
                                workspace,
                                captured,
                                itemPreUploadSteps,
                                options,
                                host,
                                accountStore,
                                dedupPresets,
                                onProgress,
                                ct,
                                 Mutate,
                                 downloadResume),
                            ct));
                        preUploadTasks[task] = captured;
                        preUploadStepsByTask[task] = itemPreUploadSteps;
                        continue;
                    }

                    if (options.IsStepEnabled(QueueStepRegistry.UploadSeries) && ShouldRunStep(item, QueueStepRegistry.UploadSeries, options))
                    {
                        MarkPendingUpload(item);
                        readyForUpload.Enqueue(item);
                    }
                    else
                    {
                        success++;
                        MarkProjectCompleted(item);
                        FinishTrackedRetry(item);
                    }

                    Persist(workspace, items, onPersist);
                }

                foreach (var entry in waiting)
                    pendingPreUpload.Enqueue(entry);
                PublishProjectSlotDemand();
            }
        }

        void PromoteReadyUploads()
        {
            if (!options.IsStepEnabled(QueueStepRegistry.UploadSeries))
                return;

            var settings = new Lazy<ClientSettings>(() => ClientSettingsStore.Load());
            var promoted = false;
            for (var count = pendingPreUpload.Count; count > 0; count--)
            {
                var entry = pendingPreUpload.Dequeue();
                var item = entry.Item;
                var account = QueueAccountBindingResolver.Resolve(accountStore, item);
                if (IsCoolingDown(item) ||
                    !CanUploadWithoutPreprocessing(item, options, account, preUploadSteps, settings))
                {
                    pendingPreUpload.Enqueue(entry);
                    continue;
                }

                MarkPendingUpload(item);
                readyForUpload.Enqueue(item);
                foreach (var step in preUploadSteps)
                    Report(onProgress, workspace, item, $"{QueueStepRegistry.LabelOf(step)} 已完成，跳过", step);
                promoted = true;
            }

            if (promoted)
                Persist(workspace, items, onPersist);
        }

        int StartReadyUploads()
        {
            lock (stateLock)
            {
                if (readyForUpload.Count == 0)
                {
                    PublishUploadReady();
                    return 0;
                }

                if (!_automaticRetryProjects.IsEmpty)
                {
                    var ordered = readyForUpload.OrderByDescending(IsTrackedRetry).ToArray();
                    readyForUpload.Clear();
                    foreach (var item in ordered)
                        readyForUpload.Enqueue(item);
                }

                var started = 0;
                var rotations = readyForUpload.Count;
                while (readyForUpload.Count > 0 && rotations > 0 && !HasPlatformDailyLimit())
                {
                    var item = readyForUpload.Dequeue();
                    if (!ClientFeaturePermissions.Allows("tiktok") && (_projectSlots is null || !HoldsProjectSlot(item)))
                    {
                        MarkStopped(item, QueueStepRegistry.UploadSeries);
                        FinishTrackedRetry(item);
                        Report(onProgress, workspace, item, "当前用户无 TikTok 功能权限，暂停新项目。");
                        Persist(workspace, items, onPersist);
                        rotations = readyForUpload.Count;
                        continue;
                    }
                    if (!item.Enabled)
                    {
                        if (QueueStepStatus.IsWaitingToUpload(item.UploadSeriesStatus))
                        {
                            item.StatusText = QueueStepStatus.Pending;
                            item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.Pending;
                            Persist(workspace, items, onPersist);
                        }
                        FinishTrackedRetry(item);
                        ReleaseProjectSlot(item);
                        rotations = readyForUpload.Count;
                        continue;
                    }
                    var account = QueueAccountBindingResolver.Resolve(accountStore, item);
                    if (account is null)
                    {
                        MarkFailed(
                            item,
                            QueueStepRegistry.UploadSeries,
                            $"未找到绑定账号：{DescribeBoundAccount(item)}，已中止上传，避免误用当前账号。");
                        failed++;
                        FinishTrackedRetry(item);
                        ReleaseProjectSlot(item);
                        Persist(workspace, items, onPersist);
                        rotations = readyForUpload.Count;
                        continue;
                    }

                    var accountKey = account.Id;
                    if (IsBlockedByUploadQuota(accountKey))
                    {
                        MarkPendingUpload(item, QueueStepStatus.UploadDailyLimit);
                        FinishTrackedRetry(item);
                        ReleaseProjectSlot(item);
                        Persist(workspace, items, onPersist);
                        Report(onProgress, workspace, item,
                            $"账号「{account.DisplayName}」已达日上限，当前剧集暂缓上传。", QueueStepRegistry.UploadSeries);
                        rotations = readyForUpload.Count;
                        continue;
                    }

                    var admission = TryAcquireUploadSlots(item, accountKey, AccountOrderOf(accountStore, accountKey));
                    if (admission != UploadAdmission.Acquired)
                    {
                        var waitingForProject = admission == UploadAdmission.WaitingForProjectSlot;
                        var status = waitingForProject ? QueueStepStatus.WaitingUploadProjectSlot : QueueStepStatus.WaitingUploadSlot;
                        if (item.UploadSeriesStatus != status)
                        {
                            MarkPendingUpload(item, status);
                            Persist(workspace, items, onPersist);
                            Report(onProgress, workspace, item,
                                waitingForProject ? "已就绪，等待全局剧集名额。" : "已就绪，等待上传槽位。",
                                QueueStepRegistry.UploadSeries);
                        }
                        if (waitingForProject)
                            blockedProjectSlots.Add(item);
                        readyForUpload.Enqueue(item);
                        rotations--;
                        continue;
                    }
                    waitingProjectSlotReported.Remove(item);
                    BeginTrackedRetry(item);

                    if (!string.Equals((item.AccountProfileId ?? "").Trim(), account.Id, StringComparison.Ordinal) ||
                        !string.Equals((item.AccountProfileName ?? "").Trim(), account.DisplayName, StringComparison.Ordinal))
                    {
                        var oldBinding = DescribeBoundAccount(item);
                        item.AccountProfileId = account.Id;
                        item.AccountProfileName = account.DisplayName;
                        Report(
                            onProgress,
                            workspace,
                            item,
                            $"已修复队列账号绑定：{oldBinding} -> {account.DisplayName} ({account.Id})",
                            QueueStepRegistry.UploadSeries);
                        Persist(workspace, items, onPersist);
                    }

                    var capturedAccount = account;
                    var capturedItem = item;
                    var uploadOptions = options.Clone();
                    if (!options.IsCopyrightProofOnlyRun())
                        uploadOptions.NotifyPlatformDailyLimit = () => platformLimitedAccounts.TryAdd(accountKey, 0);
                    if (options.ReviewPlatformBeforeUpload)
                        uploadOptions.IsSeriesCreationQuotaFull = () =>
                            platformLimitedAccounts.ContainsKey(accountKey) || IsUploadQuotaFull?.Invoke(accountKey) == true;
                    var task = MakeUniqueTask(RunUploadPipelineAsync(
                        workspace,
                        capturedItem,
                        capturedAccount,
                        host,
                        finalAction,
                        uploadOptions,
                        onProgress,
                        ct,
                        Mutate,
                        // 队列必须可无人值守执行：单个项目上传失败后直接标记失败并释放上传槽，
                        // 不能等待人工弹窗而阻塞同账号的后续项目。
                        manualIntervention: null,
                        ensureProofMaterial: _ensureProofMaterial));
                    uploadTasks[task] = (capturedItem, accountKey, capturedAccount);
                    PublishUploadReady();
                    PublishProjectSlotDemand();
                    started++;
                    rotations = readyForUpload.Count;
                }

                PublishUploadReady();
                PublishProjectSlotDemand();
                return started;
            }
        }

        void DrainPendingAsStopped()
        {
            Mutate(() =>
            {
                while (pendingPreUpload.Count > 0)
                {
                    var (_, item) = pendingPreUpload.Dequeue();
                    if (!item.Enabled)
                        continue;
                    if (item.UploadSeriesStatus == QueueStepStatus.PreparingUpload)
                        item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.Pending;
                    MarkStopped(item, item.CurrentStep);
                }

                while (readyForUpload.Count > 0)
                {
                    var item = readyForUpload.Dequeue();
                    ReleaseProjectSlot(item);
                    if (!item.Enabled)
                        continue;
                    MarkStopped(item, QueueStepRegistry.UploadSeries);
                }

                PublishProjectSlotDemand();
            });
        }

        bool TryStopAcceptingWhenIdle()
        {
            if (pendingPreUpload.Count > 0 ||
                preUploadTasks.Count > 0 ||
                readyForUpload.Count > 0 ||
                uploadTasks.Count > 0)
            {
                return false;
            }

            lock (_incomingLock)
            {
                if (_incomingItems.Count > 0 || _incomingVisibleOnly.Count > 0)
                    return false;

                _acceptingItems = false;
                return true;
            }
        }

        void DrainIncoming()
        {
            DrainIncomingItems(
                workspace,
                items,
                candidates,
                pendingPreUpload,
                readyForUpload,
                preUploadTasks.Values,
                uploadTasks.Values.Select(ctx => ctx.Item),
                stateLock,
                orderedSteps,
                options,
                accountStore,
                onPersist);
        }

        void ScheduleAvailableProjects()
        {
            blockedProjectSlots.Clear();
            lock (stateLock)
            {
                PromoteReadyUploads();
                PublishUploadReady();
                PublishProjectSlotDemand();
            }
            StartReadyUploads();
            FillPreUploadSlots();

            bool waiting;
            bool coolingDown;
            WorkspaceQueueActivity uploadWait;
            lock (stateLock)
            {
                coolingDown = !ct.IsCancellationRequested && preUploadTasks.Count == 0 && uploadTasks.Count == 0 &&
                    readyForUpload.Count == 0 && pendingPreUpload.Count > 0 &&
                    pendingPreUpload.All(entry => entry.Item.Enabled && IsCoolingDown(entry.Item));
                waiting = !ct.IsCancellationRequested && IsQueueWaitingForProjectSlot(
                    preUploadTasks.Count > 0 || uploadTasks.Count > 0,
                    pendingPreUpload.Select(entry => entry.Item).Concat(readyForUpload), blockedProjectSlots);
                uploadWait = ct.IsCancellationRequested || preUploadTasks.Count > 0 || uploadTasks.Count > 0
                    ? WorkspaceQueueActivity.Idle
                    : readyForUpload.Any(item => item.Enabled && item.UploadSeriesStatus == QueueStepStatus.WaitingUploadProjectSlot)
                        ? WorkspaceQueueActivity.WaitingForReadyUploadProjectSlot
                        : readyForUpload.Any(item => item.Enabled && item.UploadSeriesStatus == QueueStepStatus.WaitingUploadSlot)
                            ? WorkspaceQueueActivity.WaitingForUploadSlot
                            : WorkspaceQueueActivity.Idle;
            }
            if (_uploadWaitActivity != uploadWait)
            {
                _uploadWaitActivity = uploadWait;
                ProjectSlotWaitChanged?.Invoke();
            }
            if (_isWaitingForDownloadRateLimit != coolingDown)
            {
                _isWaitingForDownloadRateLimit = coolingDown;
                ProjectSlotWaitChanged?.Invoke();
            }
            SetWaitingForProjectSlot(waiting);
        }

        RefreshSharedLimits();
        ScheduleAvailableProjects();

        while (true)
        {
            RefreshSharedLimits();
            if (stopped || ct.IsCancellationRequested || HasPlatformDailyLimit())
            {
                StopAcceptingItems();
                // AddItems may have succeeded immediately before cancellation. Merge those accepted
                // items into the runner-owned list before marking pending work as stopped, so a later
                // run can retry them instead of losing them with the incoming buffer.
                DrainIncoming();
            }

            if (!stopped && (ct.IsCancellationRequested || HasPlatformDailyLimit()))
            {
                stopped = true;
                DrainPendingAsStopped();
            }

            if (TryStopAcceptingWhenIdle())
                break;

            if (!stopped)
            {
                DrainIncoming();
                ScheduleAvailableProjects();
            }
            else if (preUploadTasks.Count == 0 && uploadTasks.Count == 0)
            {
                DrainPendingAsStopped();
                break;
            }

            Task[] watchTasks;
            lock (stateLock)
            {
                watchTasks = preUploadTasks.Keys.Concat(uploadTasks.Keys).ToArray();
                // 名额被其他账号的队列占着时，本队列自己的任务不会结束，要定时醒来重新申请。
                if (_projectSlots is not null && watchTasks.Length > 0 &&
                    (pendingPreUpload.Count > 0 || readyForUpload.Count > 0))
                {
                    watchTasks = watchTasks.Append(Task.Delay(500, ct)).ToArray();
                }
            }

            if (watchTasks.Length > 0)
            {
                // 当前步骤还在跑时，后到的剧也要在这一轮醒来后进列表，不能等这部下完才看得到。
                watchTasks = watchTasks.Append(Task.Delay(400, ct)).ToArray();
            }

            if (watchTasks.Length == 0)
            {
                if (readyForUpload.Count > 0 || pendingPreUpload.Count > 0)
                {
                    try
                    {
                        await Task.Delay(100, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        stopped = true;
                        DrainPendingAsStopped();
                    }

                    continue;
                }

                continue;
            }

            Task completed;
            try
            {
                completed = await Task.WhenAny(watchTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                stopped = true;
                DrainPendingAsStopped();
                break;
            }

            if (preUploadTasks.Remove(completed, out var preItem))
            {
                var downloadRateLimited = false;
                preUploadStepsByTask.Remove(completed, out var startedPreUploadSteps);
                var failureSteps = startedPreUploadSteps ?? preUploadSteps;
                var uploadEnabledNow = options.IsStepEnabled(QueueStepRegistry.UploadSeries);
                try
                {
                    await completed.ConfigureAwait(false);
                    Mutate(() =>
                    {
                        if (stopped)
                        {
                            MarkStopped(preItem, uploadEnabledNow ? QueueStepRegistry.UploadSeries : preItem.CurrentStep);
                        }
                        else if (ShouldStopAfterDownloadFailure(preItem, QueueStepRegistry.UploadSeries))
                        {
                            if (preItem.StatusText != QueueStepStatus.Failed)
                                MarkFailed(preItem, QueueStepRegistry.Download, "下载失败，不再执行后续步骤");
                        }
                        else if (uploadEnabledNow && ShouldRunStep(preItem, QueueStepRegistry.UploadSeries, options))
                        {
                            MarkPendingUpload(preItem);
                            readyForUpload.Enqueue(preItem);
                            PublishUploadReady();
                            PublishProjectSlotDemand();
                        }
                        else
                        {
                            success++;
                            MarkProjectCompleted(preItem);
                        }
                    });
                }
                catch (OperationCanceledException ex)
                {
                    var failedStep = ResolveFailedStep(ex, preItem, failureSteps);
                    if (ct.IsCancellationRequested)
                    {
                        Mutate(() => MarkStopped(preItem, failedStep));
                        stopped = true;
                        DrainPendingAsStopped();
                    }
                    else
                    {
                        var message = BuildNonQueueCancellationMessage(QueueStepRegistry.LabelOf(failedStep), ex);
                        Mutate(() =>
                        {
                            MarkFailed(preItem, failedStep, message);
                            failed++;
                        });
                        Report(
                            onProgress,
                            workspace,
                            preItem,
                            $"{message} 已标记此项目失败并继续后续队列。",
                            failedStep);
                        Report(
                            onProgress,
                            workspace,
                            preItem,
                            BuildExceptionDiagnostics(ex, ct, failedStep),
                            failedStep);
                    }
                }
                catch (QueueStepExecutionException ex) when (ex is
                    { StepKey: QueueStepKeys.Download, InnerException: DramaDownloadRateLimitException })
                {
                    downloadRateLimited = true;
                    var rateLimit = (DramaDownloadRateLimitException)ex.InnerException!;
                    var previous = downloadRetries.GetValueOrDefault(preItem);
                    var retryCount = previous?.Attempts ?? 0;
                    const string step = QueueStepKeys.Download;
                    string message;
                    if (ct.IsCancellationRequested || stopped)
                    {
                        Mutate(() => MarkStopped(preItem, step));
                        message = "已停止等待片源限流恢复";
                        downloadRetries.Remove(preItem);
                    }
                    else if (retryCount >= DownloadRateLimitRetryCount)
                    {
                        message = $"{DownloadRateLimitExhausted}（{DownloadRateLimitRetryCount} 次）。{rateLimit.Message}";
                        Mutate(() =>
                        {
                            MarkFailed(preItem, step, message);
                            failed++;
                        });
                        downloadRetries.Remove(preItem);
                    }
                    else
                    {
                        var retryAt = rateLimit.Limit.RetryAt;
                        var progress = rateLimit.VideoCount is { } count ? $"，本地已有 {count} 集" : "";
                        message = $"片源限流，等待重试{progress}。{retryAt.ToLocalTime():HH:mm:ss} 后补缺集（{retryCount + 1}/{DownloadRateLimitRetryCount}）";
                        Mutate(() =>
                        {
                            preItem.CurrentStep = step;
                            preItem.StatusText = QueueStepStatus.WaitingDownloadRateLimit;
                            preItem.StepStates[step] = QueueStepStatus.WaitingDownloadRateLimit;
                            downloadRetries[preItem] = new DownloadRetry(retryAt, retryCount + 1, rateLimit.Resume ?? previous?.Resume);
                            pendingPreUpload.Enqueue((candidates.IndexOf(preItem) + 1, preItem));
                        });
                    }
                    Report(onProgress, workspace, preItem, message, step);
                }
                catch (Exception ex)
                {
                    var failedStep = ResolveFailedStep(ex, preItem, failureSteps);
                    var failureMessage = ex.Message;
                    Mutate(() =>
                    {
                        MarkFailed(preItem, failedStep, failureMessage);
                        failed++;
                    });
                    var stepLabel = QueueStepRegistry.LabelOf(failedStep);
                    if (TrySplitDurationGuidance(failureMessage, out var durationHint, out var durationDetail))
                    {
                        Report(onProgress, workspace, preItem, $"{stepLabel} 失败：{durationHint}", failedStep);
                        Report(onProgress, workspace, preItem, $"{stepLabel} 失败：{durationDetail}", failedStep);
                    }
                    else
                    {
                        Report(
                            onProgress,
                            workspace,
                            preItem,
                            $"{stepLabel} 失败：{failureMessage}",
                            failedStep);
                        if (!IsPosterSensitiveContent(ex) &&
                            !TikTokReferenceSourcePackageService.IsRoleRecoveryStopMessage(failureMessage))
                        {
                            Report(
                                onProgress,
                                workspace,
                                preItem,
                                BuildExceptionDiagnostics(ex, ct, failedStep),
                                failedStep);
                        }
                    }
                }

                lock (stateLock)
                {
                    if (!downloadRateLimited)
                        downloadRetries.Remove(preItem);
                    ReleaseProjectSlot(preItem);
                    if (!readyForUpload.Contains(preItem))
                    {
                        if (downloadRateLimited)
                            FinishTrackedRetry(preItem);
                        else
                            RetryOrFinish(preItem);
                    }
                }

                continue;
            }

            if (completed is Task<bool> uploadTask && uploadTasks.Remove(uploadTask, out var uploadCtx))
            {
                _uploadSlots.Release(uploadCtx.AccountKey);
                ReleaseProjectSlot(uploadCtx.Item);

                try
                {
                    var ok = await uploadTask.ConfigureAwait(false);
                    if (ok)
                    {
                        success++;
                        if (options.AutoArchiveAfterUpload)
                        {
                            try
                            {
                                await TikTokArchivedProjectService
                                    .ArchiveQueueProjectAsync(
                                        workspace,
                                        uploadCtx.Item.ProjectDir,
                                        archiveRootDir: uploadCtx.Account?.ResolveArchiveRootPath(workspace),
                                        account: uploadCtx.Account,
                                        queuedAt: uploadCtx.Item.QueuedAt,
                                        ct: ct)
                                    .ConfigureAwait(false);
                                Mutate(() =>
                                {
                                    uploadCtx.Item.Archived = true;
                                    items.Remove(uploadCtx.Item);
                                });
                                Report(onProgress, workspace, uploadCtx.Item,
                                    "上传完成，已自动归档", QueueStepRegistry.UploadSeries);
                            }
                            catch (Exception ex)
                            {
                                Report(onProgress, workspace, uploadCtx.Item,
                                    $"自动归档失败：{ex.Message}", QueueStepRegistry.UploadSeries);
                            }
                        }
                    }
                    else
                    {
                        failed++;
                    }
                }
                catch (QueueStopRequestedException ex)
                {
                    failed++;
                    stopped = true;
                    Report(onProgress, workspace, uploadCtx.Item,
                        $"队列已停止：{ex.Message}", QueueStepRegistry.UploadSeries);
                    DrainPendingAsStopped();
                }
                catch (OperationCanceledException ex)
                {
                    if (ct.IsCancellationRequested)
                    {
                        Mutate(() => MarkStopped(uploadCtx.Item, QueueStepRegistry.UploadSeries));
                        stopped = true;
                        DrainPendingAsStopped();
                    }
                    else
                    {
                        var message = BuildNonQueueCancellationMessage(QueueStepRegistry.LabelOf(QueueStepRegistry.UploadSeries), ex);
                        Mutate(() =>
                        {
                            MarkFailed(uploadCtx.Item, QueueStepRegistry.UploadSeries, message);
                            failed++;
                        });
                        Report(
                            onProgress,
                            workspace,
                            uploadCtx.Item,
                            $"{message} 已标记此项目失败并继续后续队列。",
                            QueueStepRegistry.UploadSeries);
                    }
                }
                catch (Exception ex)
                {
                    var message = $"{ex.GetType().Name}: {ex.Message}";
                    Mutate(() =>
                    {
                        MarkFailed(uploadCtx.Item, QueueStepRegistry.UploadSeries, message);
                        failed++;
                    });
                    Report(
                        onProgress,
                        workspace,
                        uploadCtx.Item,
                        $"上传异常，已跳过当前项目并继续后续队列：{message}",
                        QueueStepRegistry.UploadSeries);
                }
                RetryOrFinish(uploadCtx.Item);
            }
        }

        var summary = new QueueWorkerSummary
        {
            TotalCount = candidates.Count,
            SuccessCount = success,
            FailedCount = options.PrioritizeFailedProjects
                ? candidates.Count(item => item.StatusText == QueueStepStatus.Failed)
                : failed,
            StoppedAccountCount = candidates
                .Where(item => item.StepStates.GetValueOrDefault(QueueStepRegistry.UploadSeries) == QueueStepStatus.Stopped)
                .Select(item => item.AccountProfileId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count(),
            Stopped = stopped || ct.IsCancellationRequested,
        };
        Report(onProgress, workspace, null,
            summary.Stopped
                ? $"队列已停止：成功 {summary.SuccessCount}，失败 {summary.FailedCount}"
                : $"队列执行结束：成功 {summary.SuccessCount}，失败 {summary.FailedCount}");
        return summary;
    }

    private async Task RunPreUploadPipelineAsync(
        string workspace,
        QueueProjectItem item,
        IReadOnlyList<string> preUploadSteps,
        QueueRunOptions options,
        IQueuePublishHost host,
        AccountStore accountStore,
        IReadOnlyDictionary<string, VideoDedupPreset?> dedupPresets,
        Action<QueueWorkerProgress>? onProgress,
        CancellationToken ct,
        Action<Action> mutate,
        DramaDownloadResume? downloadResume)
    {
        var parallelDependencies = QueueStepExecutionGraph.BuildDependencies(preUploadSteps);
        var parallelSteps = parallelDependencies.Keys.ToHashSet(StringComparer.Ordinal);
        var parallelGroupStarted = false;
        var clientSettings = ClientSettingsStore.Load();
        QueueWorkloadResourceScheduler.Configure(clientSettings);
        var projectAccount = QueueAccountBindingResolver.Resolve(accountStore, item);
        var accountLimit = projectAccount?.TiktokProjectConcurrency ?? options.ProjectConcurrency;
        var projectGenerationSlots = QueueWorkloadResourceScheduler.CreateProjectGate(accountLimit);
        var checkExistingDedup = !item.IsUploadCompleted && !options.IsCopyrightProofWorkflowRun() &&
            !(options.ForceRerunCompletedSteps && preUploadSteps.Contains(QueueStepRegistry.VideoDedup));

        foreach (var stepKey in preUploadSteps)
        {
            ct.ThrowIfCancellationRequested();
            if (checkExistingDedup && stepKey is not (QueueStepRegistry.Download or QueueStepRegistry.VideoDedup))
            {
                checkExistingDedup = false;
                if (item.StepStates.GetValueOrDefault(QueueStepRegistry.VideoDedup) == QueueStepStatus.Completed)
                {
                    var minimum = OverLimitEpisodePolicy.ResolveEpisodeBounds(clientSettings).Minimum;
                    var count = TikTokMaterialValidationService.CountActualUploadVideos(item.ProjectDir);
                    if (count > 0 && count < minimum)
                    {
                        throw new QueueStepExecutionException(
                            QueueStepRegistry.MaterialValidate,
                            new InvalidOperationException(TikTokMaterialValidationService.BuildMinimumEpisodeRejection(count, minimum)));
                    }
                }
            }

            if (!parallelSteps.Contains(stepKey))
            {
                await RunStepAsync(stepKey, [stepKey]).ConfigureAwait(false);
                continue;
            }

            if (parallelGroupStarted) continue;
            parallelGroupStarted = true;

            var groupOrder = preUploadSteps.Where(parallelSteps.Contains).ToArray();
            Dictionary<string, Lazy<Task>>? taskFactories = null;
            taskFactories = groupOrder.ToDictionary(
                groupStep => groupStep,
                groupStep => new Lazy<Task>(
                    () => RunNodeAsync(groupStep),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                StringComparer.Ordinal);
            await Task.WhenAll(groupOrder.Select(groupStep => taskFactories![groupStep].Value))
                .ConfigureAwait(false);

            async Task RunNodeAsync(string groupStep)
            {
                await Task.Yield();
                var dependencyTasks = parallelDependencies[groupStep]
                    .Select(dependency => taskFactories![dependency].Value)
                    .ToArray();
                if (dependencyTasks.Length > 0)
                    await Task.WhenAll(dependencyTasks).ConfigureAwait(false);
                await RunStepAsync(groupStep, parallelSteps).ConfigureAwait(false);
            }
        }

        async Task RunStepAsync(string stepKey, IReadOnlyCollection<string> activeSteps)
        {
            ct.ThrowIfCancellationRequested();

            if (ShouldStopAfterDownloadFailure(item, stepKey))
            {
                throw new QueueStepExecutionException(
                    QueueStepRegistry.Download,
                    new InvalidOperationException("下载失败，不再执行后续步骤"));
            }

            var wasCompletedBeforeRun = item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed;
            var stepAccount = QueueAccountBindingResolver.Resolve(accountStore, item);
            if (!ShouldRunStep(item, stepKey, options, stepAccount))
            {
                Report(onProgress, workspace, item, $"{QueueStepRegistry.LabelOf(stepKey)} 已完成，跳过", stepKey);
                return;
            }

            if (string.Equals(stepKey, QueueStepRegistry.Download, StringComparison.Ordinal) &&
                !options.ForceRerunCompletedSteps &&
                item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Failed &&
                QueueMaterialStepService.CanSkipFailedDownloadUsingUploadCopies(item))
            {
                mutate(() =>
                {
                    item.StepStates[stepKey] = QueueStepStatus.Completed;
                    if ((item.LastError ?? "").Contains(QueueMaterialStepService.EmptyDownloadVideoMessage, StringComparison.Ordinal))
                        item.LastError = "";
                    if (item.StatusText == QueueStepStatus.Failed)
                        item.StatusText = QueueStepStatus.Pending;
                });
                QueueMaterialStepService.ClearEmptyVideoDownloadFailure(item.ProjectDir);
                Report(onProgress, workspace, item, "上传副本齐全，下载已完成，跳过", stepKey);
                return;
            }

            if (!QueueStepRegistry.IsImplemented(stepKey))
            {
                Report(onProgress, workspace, item,
                    $"{QueueStepRegistry.LabelOf(stepKey)} 尚未接入 C# 版，跳过", stepKey);
                return;
            }

            mutate(() => MarkRunning(item, stepKey));
            Report(onProgress, workspace, item, $"开始 {QueueStepRegistry.LabelOf(stepKey)}…", stepKey);
            var stepTimer = Stopwatch.StartNew();

            var useSummaryLog = wasCompletedBeforeRun && options.ForceRerunCompletedSteps;
            Action<string> stepLog = useSummaryLog
                ? QueueStepLogFilters.SummaryOnly(msg => Report(onProgress, workspace, item, msg, stepKey))
                : msg => Report(onProgress, workspace, item, msg, stepKey);

            try
            {
                if (stepKey == QueueStepRegistry.VideoDedup)
                    QueueWorkloadResourceScheduler.Configure(ClientSettingsStore.Load());
                var useProjectGate = activeSteps.Count > 1;
                if (useProjectGate)
                    await projectGenerationSlots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await QueueStepResourceScheduler.RunAsync(
                        stepKey,
                        () => RunPreUploadStepAsync(
                            workspace,
                            item,
                            stepKey,
                            options,
                            stepAccount,
                            stepAccount is not null && dedupPresets.TryGetValue(stepAccount.Id, out var capturedPreset)
                                ? capturedPreset
                                : stepAccount is not null && stepKey == QueueStepRegistry.VideoDedup
                                    ? VideoDedupTemplateCatalog.BuiltInFor(VideoDedupTemplateAccount.ForTikTok(stepAccount))
                                    : null,
                            host,
                            stepLog,
                             ct,
                             downloadResume),
                        stepLog,
                        ct).ConfigureAwait(false);
                }
                finally
                {
                    if (useProjectGate) projectGenerationSlots.Release();
                }
            }
            catch (OperationCanceledException ex)
            {
                throw new QueueStepCanceledException(stepKey, ex);
            }
            catch (Exception ex)
            {
                throw new QueueStepExecutionException(stepKey, ex);
            }

            mutate(() => MarkParallelStepCompleted(item, stepKey, activeSteps));
            Report(
                onProgress,
                workspace,
                item,
                $"{QueueStepRegistry.LabelOf(stepKey)} 完成（耗时 {FormatStepElapsed(stepTimer.Elapsed)}）",
                stepKey);
        }
    }

    private async Task<bool> RunUploadPipelineAsync(
        string workspace,
        QueueProjectItem item,
        TikTokAccountProfile account,
        IQueuePublishHost host,
        FinalAction finalAction,
        QueueRunOptions options,
        Action<QueueWorkerProgress>? onProgress,
        CancellationToken ct,
        Action<Action> mutate,
        ManualInterventionCoordinator? manualIntervention,
        QueueProofMaterialPrerequisiteWithFallback ensureProofMaterial)
    {
        var wasCompletedBeforeRun =
            item.StepStates.GetValueOrDefault(QueueStepRegistry.UploadSeries) == QueueStepStatus.Completed;
        var useSummaryLog = wasCompletedBeforeRun && options.ForceRerunCompletedSteps;
        Action<string> uploadLog = useSummaryLog
            ? QueueStepLogFilters.SummaryOnly(msg =>
                Report(onProgress, workspace, item, msg, QueueStepRegistry.UploadSeries))
            : msg => Report(onProgress, workspace, item, msg, QueueStepRegistry.UploadSeries);

        ct.ThrowIfCancellationRequested();
        mutate(() => MarkRunning(item, QueueStepRegistry.UploadSeries));
        Report(onProgress, workspace, item, "已获得上传名额，开始上传前检查。", QueueStepRegistry.UploadSeries);

        var copyrightProofOnly = options.IsCopyrightProofOnlyRun();
        if (options.IsAiOutlineSupplementRun())
        {
            uploadLog(
                "AI 大纲补全专用模式：跳过时间戳及其他证明材料准备，" +
                "不会触发视频下载补源，仅追加 AI剧本大纲.pdf。");
        }

        try
        {
            TikTokPublishConstants.ValidatePublishConfiguration(account);
        }
        catch (InvalidOperationException ex)
        {
            mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, ex.Message));
            Report(onProgress, workspace, item, ex.Message, QueueStepRegistry.UploadSeries);
            return false;
        }

        if (!copyrightProofOnly)
        {
            try
            {
                var episodeBounds = OverLimitEpisodePolicy.ResolveEpisodeBounds();
                TikTokMaterialValidationService.EnsureEpisodeCountBounds(
                    item.ProjectDir,
                    episodeBounds.Minimum,
                    episodeBounds.Maximum);
            }
            catch (InvalidOperationException ex)
            {
                mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, ex.Message));
                Report(onProgress, workspace, item, ex.Message, QueueStepRegistry.UploadSeries);
                return false;
            }

            var consistency = TikTokUploadEpisodeConsistencyService.ValidateBeforeUpload(item);
            if (!consistency.Ok)
            {
                mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, consistency.Message));
                Report(onProgress, workspace, item, consistency.Message, QueueStepRegistry.UploadSeries);
                return false;
            }

            var preflight = await TikTokUploadFilePreflightService
                .ValidateAsync(item, uploadLog, ct)
                .ConfigureAwait(false);
            if (!preflight.Ok)
            {
                mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, preflight.Message));
                Report(onProgress, workspace, item, preflight.Message, QueueStepRegistry.UploadSeries);
                return false;
            }
        }

        IReadOnlyList<string> materialTypes;
        try
        {
            materialTypes = TikTokPublishConstants.ValidateCopyrightMaterialTypes(
                account.TiktokCopyrightMaterialTypes);
        }
        catch (InvalidOperationException ex)
        {
            mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, ex.Message));
            Report(onProgress, workspace, item, ex.Message, QueueStepRegistry.UploadSeries);
            return false;
        }

        // AI outline supplementation edits only the AI-generation material field with an
        // already generated PDF. It must not prepare the account's other configured proof
        // materials here, because that preparation may hydrate missing source videos.
        var aiOutlineSupplement = options.IsAiOutlineSupplementRun();

        if (!aiOutlineSupplement &&
            TikTokPublishConstants.RequiresTimestampCertificate(materialTypes) &&
            !TikTokTimestampCertificateService.HasCurrentOutput(item))
        {
            var message = TikTokTimestampCertificateService.MissingOutputMessage;
            mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, message));
            Report(onProgress, workspace, item, message, QueueStepRegistry.UploadSeries);
            return false;
        }

        if (!aiOutlineSupplement &&
            options.IsStepEnabled(QueueStepRegistry.GenerateProofMaterial) &&
            TikTokPublishConstants.RequiresAutoGeneratedCopyrightMaterial(materialTypes))
        {
            var proofAlreadyCompleted =
                item.StepStates.GetValueOrDefault(QueueStepRegistry.GenerateProofMaterial) ==
                QueueStepStatus.Completed;
            var reuseExistingProof = proofAlreadyCompleted && !options.ForceRerunCompletedSteps;
            string? reusableProofPath = null;
            string? automaticRepairMessage = null;
            if (reuseExistingProof)
            {
                try
                {
                    var requiresAgreement =
                        TikTokPublishConstants.RequiresGeneratedProofMaterial(materialTypes);
                    var requiresAuxiliaryGeneratedMaterial = materialTypes.Any(type =>
                        type is TikTokPublishConstants.SourceFileInformationMaterialType or
                            TikTokPublishConstants.AiGenerationScreenshotsMaterialType or
                            TikTokPublishConstants.EditingProjectFilesMaterialType);
                    if (requiresAuxiliaryGeneratedMaterial)
                    {
                        var proofSettings = ClientSettingsStore.Load();
                        var reuseIssues = TikTokProofMaterialService.GetProofMaterialReuseIssues(
                            item,
                            proofSettings,
                            account,
                            options);
                        if (reuseIssues.Count > 0)
                        {
                            throw new InvalidOperationException(
                                "生成证明材料步骤已完成，但当前账号勾选的材料需要修复：" +
                                string.Join("；", reuseIssues));
                        }
                    }

                    reusableProofPath = requiresAgreement
                        ? TikTokProofMaterialService.ValidateExistingForUpload(item)
                        : string.Empty;
                    Report(
                        onProgress,
                        workspace,
                        item,
                        options.RegeneratesCopyrightProofMaterials()
                            ? "上传将使用刚按当前账号配置重新生成的证明材料…"
                            : "生成证明材料已完成，上传前仅校验现有文件，不重新生成…",
                        QueueStepRegistry.GenerateProofMaterial);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    reuseExistingProof = false;
                    automaticRepairMessage =
                        "生成证明材料状态为已完成，但本机文件缺失或无效，已自动转为重新生成：" + ex.Message;
                }
            }
            if (!reuseExistingProof)
            {
                mutate(() => MarkRunning(item, QueueStepRegistry.GenerateProofMaterial));
                Report(
                    onProgress,
                    workspace,
                    item,
                    automaticRepairMessage ?? "已勾选版权证明材料，上传前检查当前项目证明材料…",
                    QueueStepRegistry.GenerateProofMaterial);
            }

            try
            {
                var proofPath = reuseExistingProof
                    ? reusableProofPath!
                    : await ensureProofMaterial(
                            item,
                            account,
                            uploadLog,
                            ct,
                            CreateUploadedMaterialVideoFallback(
                                workspace,
                                item,
                                account,
                                host,
                                uploadLog),
                            options)
                        .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(proofPath))
                    TikTokProofMaterialPdfRenderService.ValidatePdf(proofPath);
                if (!reuseExistingProof)
                    mutate(() => MarkCompleted(item, QueueStepRegistry.GenerateProofMaterial));
                Report(
                    onProgress,
                    workspace,
                    item,
                    string.IsNullOrWhiteSpace(proofPath)
                        ? "当前账号勾选的辅助证明材料已就绪"
                        : $"当前项目证明材料已就绪：{proofPath}",
                    QueueStepRegistry.GenerateProofMaterial);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                mutate(() =>
                {
                    MarkStopped(item, QueueStepRegistry.GenerateProofMaterial);
                    item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.Stopped;
                });
                throw;
            }
            catch (Exception ex)
            {
                var message = ex.Message.StartsWith("上传合作协议前准备证明材料失败", StringComparison.Ordinal)
                    ? ex.Message
                    : $"上传合作协议前准备证明材料失败：{ex.Message}";
                mutate(() =>
                {
                    MarkFailed(item, QueueStepRegistry.GenerateProofMaterial, message);
                    item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.Failed;
                });
                Report(onProgress, workspace, item, message, QueueStepRegistry.GenerateProofMaterial);
                return false;
            }
        }

        mutate(() => MarkRunning(item, QueueStepRegistry.UploadSeries));
        Report(onProgress, workspace, item, $"[{account.DisplayName}] 准备内置浏览器…", QueueStepRegistry.UploadSeries);

        var recordsCopyrightProofCompletion = string.Equals(
            options.UploadEntryMode,
            QueueRunOptions.CopyrightProofOnlyEntryMode,
            StringComparison.OrdinalIgnoreCase);
        if (recordsCopyrightProofCompletion)
        {
            try
            {
                TikTokUploadStateStore.MarkCopyrightProofStepStarted(item.ProjectDir);
            }
            catch (Exception ex)
            {
                Report(
                    onProgress,
                    workspace,
                    item,
                    $"记录版权证明补全状态失败：{ex.Message}",
                    QueueStepRegistry.UploadSeries);
            }
        }

        var failureMessage = "";
        var stopQueue = false;
        var skipManualIntervention = false;
        var dailyLimitDraftPreserved = false;
        var platformDailyLimit = false;
        var reviewBeforeUpload = options.ReviewPlatformBeforeUpload && !copyrightProofOnly &&
                                 !IsEditUploadRun(options) && !IsReplaceDraftRun(options);
        var verifyPreviousUpload = item.UploadConfirmationPending && !copyrightProofOnly && !IsEditUploadRun(options);
        try
        {
            Action<string> browserLog = msg =>
                Report(onProgress, workspace, item, msg, QueueStepRegistry.UploadSeries);
            var browserReady = await host.EnsureAccountBrowserReadyAsync(account, browserLog, ct).ConfigureAwait(false);
            if (!browserReady.Ok)
            {
                failureMessage = browserReady.Message;
                skipManualIntervention = failureMessage.Contains("请先配置合同", StringComparison.Ordinal);
                Report(onProgress, workspace, item, $"上传失败：{failureMessage}", QueueStepRegistry.UploadSeries);
            }
            else
            {
                await PublisherShared.Licensing.LicenseQueueAccess.WaitBeforeUploadAsync(uploadLog, ct).ConfigureAwait(false);
                Report(
                    onProgress,
                    workspace,
                    item,
                    copyrightProofOnly
                        ? "开始补全版权证明…"
                        : IsReplaceDraftRun(options) ? "开始新剧替换草稿…" : "开始上传发布…",
                    QueueStepRegistry.UploadSeries);
                var attemptOptions = options;
                if (verifyPreviousUpload || reviewBeforeUpload)
                {
                    attemptOptions = options.Clone();
                    attemptOptions.VerifyPreviousUpload = verifyPreviousUpload;
                    if (reviewBeforeUpload)
                        attemptOptions.IsSeriesCreationQuotaFull ??= () => IsUploadQuotaFull?.Invoke(account.Id) == true;
                    Report(onProgress, workspace, item, "上传前核对平台上的剧集状态。", QueueStepRegistry.UploadSeries);
                }
                if (!copyrightProofOnly && !IsEditUploadRun(options))
                    mutate(() => item.UploadConfirmationPending = true);
                var result = await host.PublishProjectAsync(
                    account,
                    item,
                    finalAction,
                    attemptOptions,
                    uploadLog,
                    ct).ConfigureAwait(false);

                if (!result.Ok)
                    ct.ThrowIfCancellationRequested();
                if (result.CreationQuotaBlocked)
                {
                    mutate(() =>
                    {
                        item.UploadConfirmationPending = false;
                        MarkPendingUpload(item, QueueStepStatus.UploadDailyLimit);
                    });
                    Report(onProgress, workspace, item,
                        $"账号「{account.DisplayName}」{result.Message}", QueueStepRegistry.UploadSeries);
                    return false;
                }
                if (!result.Ok && !result.UploadConfirmationPending && !verifyPreviousUpload)
                    mutate(() => item.UploadConfirmationPending = false);

                if (result.Ok)
                {
                    mutate(() =>
                    {
                        MarkCompleted(item, QueueStepRegistry.UploadSeries);
                        item.UploadConfirmationPending = false;
                        // Copyright-proof completion edits an existing TikTok series. It is not a
                        // new upload and must not move the historical upload time into today's count.
                        if (!copyrightProofOnly && !result.AlreadySubmitted)
                            item.UploadCompletedAt = DateTimeOffset.Now.ToString("o");
                        item.AccountProfileId = account.Id;
                        item.AccountProfileName = account.DisplayName;
                    });
                    if (recordsCopyrightProofCompletion)
                    {
                        try
                        {
                            TikTokUploadStateStore.MarkCopyrightProofStepCompleted(
                                item.ProjectDir,
                                account.Id);
                        }
                        catch (Exception ex)
                        {
                            Report(
                                onProgress,
                                workspace,
                                item,
                                $"保存版权证明补全成功标记失败：{ex.Message}",
                                QueueStepRegistry.UploadSeries);
                        }
                    }
                    Report(onProgress, workspace, item, result.Message, QueueStepRegistry.UploadSeries);
                    if (!copyrightProofOnly)
                        await SyncManagementAfterUploadAsync(workspace, item, account, onProgress).ConfigureAwait(false);
                    return true;
                }
                failureMessage = result.Message;
                stopQueue = result.StopQueue && !copyrightProofOnly;
                platformDailyLimit = result.PlatformDailyLimitReached && !copyrightProofOnly;
                dailyLimitDraftPreserved = result.UploadConfirmationPending;
                if (copyrightProofOnly && result.StopQueue)
                {
                    Report(
                        onProgress,
                        workspace,
                        item,
                        "版权证明编辑失败仅影响当前项目，已忽略停止整个队列标记。",
                        QueueStepRegistry.UploadSeries);
                }
                skipManualIntervention = result.SkipManualIntervention;
            }
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested)
            {
                mutate(() => MarkStopped(item, QueueStepRegistry.UploadSeries));
                Report(onProgress, workspace, item,
                    "上传中断：队列收到停止信号（手动停止或程序退出），重新执行时将自动续传已有草稿",
                    QueueStepRegistry.UploadSeries);
                throw;
            }

            failureMessage = BuildNonQueueCancellationMessage(QueueStepRegistry.LabelOf(QueueStepRegistry.UploadSeries), ex);
        }
        catch (LicenseServiceException ex)
        {
            mutate(() => MarkStopped(item, QueueStepRegistry.UploadSeries));
            Report(onProgress, workspace, item, $"软件授权复验失败，已停止上传：{ex.Message}", QueueStepRegistry.UploadSeries);
            throw new QueueStopRequestedException(ex.Message);
        }
        catch (Exception ex)
        {
            failureMessage = ex.Message;
        }

        if (stopQueue)
        {
            // 单日创建剧集上限：对齐 Python，项目标记为「已停止」而非失败（明天重跑即可），并输出专用提示。
            if (platformDailyLimit)
            {
                options.NotifyPlatformDailyLimit?.Invoke();
                mutate(() =>
                {
                    item.UploadConfirmationPending = dailyLimitDraftPreserved;
                    MarkStopped(item, QueueStepRegistry.UploadSeries);
                    item.StatusText = QueueStepStatus.UploadDailyLimit;
                    item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.UploadDailyLimit;
                });
                var accountLabel = DescribeDailyLimitAccount(account);
                var message = dailyLimitDraftPreserved
                    ? $"账号「{accountLabel}」已达单日创建剧集上限，已暂停该账号新建剧集。当前剧集保留草稿续传状态，额度恢复后将先核对平台并按原草稿续传。"
                    : $"账号「{accountLabel}」已达单日创建剧集上限，已暂停该账号新建剧集。正在上传的剧集会继续执行。";
                Report(onProgress, workspace, item, message, QueueStepRegistry.UploadSeries, platformDailyLimitAccountId: account.Id);
                return false;
            }
            else
            {
                mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, failureMessage));
                Report(onProgress, workspace, item,
                    $"上传失败，已停止后续队列：{failureMessage}",
                    QueueStepRegistry.UploadSeries);
            }

            throw new QueueStopRequestedException(failureMessage);
        }

        // 自动上新派单无人值守，等待人工处理会让账号一直占着进行中名额；直接按失败回传，由派单端重试或改派。
        if (!skipManualIntervention &&
            manualIntervention is not null &&
            !XingeAutoPublishMarkerStore.IsActive(item.ProjectDir) &&
            !ct.IsCancellationRequested &&
            !manualIntervention.WasResolved(item.ProjectDir))
        {
            mutate(() => MarkManualIntervention(item, failureMessage));
            Report(onProgress, workspace, item,
                $"上传失败：{failureMessage}｜浏览器保持打开，等待弹窗选择人工处理完成或跳过",
                QueueStepRegistry.UploadSeries);

            ManualInterventionResult action;
            try
            {
                action = await manualIntervention.AwaitAsync(item, failureMessage, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                mutate(() => MarkStopped(item, QueueStepRegistry.UploadSeries));
                throw;
            }

            switch (action)
            {
                case ManualInterventionResult.Success:
                    mutate(() =>
                    {
                        MarkCompleted(item, QueueStepRegistry.UploadSeries);
                        if (!copyrightProofOnly)
                            item.UploadCompletedAt = DateTimeOffset.Now.ToString("o");
                        item.AccountProfileId = account.Id;
                        item.AccountProfileName = account.DisplayName;
                    });
                    if (recordsCopyrightProofCompletion)
                    {
                        try
                        {
                            TikTokUploadStateStore.MarkCopyrightProofStepCompleted(
                                item.ProjectDir,
                                account.Id);
                        }
                        catch (Exception ex)
                        {
                            Report(
                                onProgress,
                                workspace,
                                item,
                                $"保存版权证明补全成功标记失败：{ex.Message}",
                                QueueStepRegistry.UploadSeries);
                        }
                    }
                    Report(onProgress, workspace, item, "人工介入：已标记上传成功", QueueStepRegistry.UploadSeries);
                    if (!copyrightProofOnly)
                        await SyncManagementAfterUploadAsync(workspace, item, account, onProgress).ConfigureAwait(false);
                    return true;
                case ManualInterventionResult.Failed:
                    mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, failureMessage));
                    Report(onProgress, workspace, item, "人工介入：已跳过此项目并标记上传失败", QueueStepRegistry.UploadSeries);
                    return false;
                case ManualInterventionResult.Stopped:
                    mutate(() => MarkStopped(item, QueueStepRegistry.UploadSeries));
                    return false;
            }
        }

        if (item.UploadConfirmationPending && !copyrightProofOnly && !IsEditUploadRun(options))
        {
            mutate(() =>
            {
                MarkFailed(item, QueueStepRegistry.UploadSeries, failureMessage);
                item.StatusText = QueueStepStatus.UploadConfirmationRequired;
                item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.UploadConfirmationRequired;
            });
            Report(onProgress, workspace, item,
                $"上传结果待核对：{failureMessage}", QueueStepRegistry.UploadSeries);
            return false;
        }

        mutate(() => MarkFailed(item, QueueStepRegistry.UploadSeries, failureMessage));
        Report(onProgress, workspace, item,
            $"上传失败，已跳过当前项目并继续后续队列：{failureMessage}",
            QueueStepRegistry.UploadSeries);
        return false;
    }

    private async Task RunPreUploadStepAsync(
        string workspace,
        QueueProjectItem item,
        string stepKey,
        QueueRunOptions options,
        TikTokAccountProfile? account,
        VideoDedupPreset? dedupPreset,
        IQueuePublishHost host,
        Action<string> log,
        CancellationToken ct,
        DramaDownloadResume? downloadResume)
    {
        var globalSettings = TikTokAccountAiSettings.Apply(ClientSettingsStore.Load(), account);
        var settings = VisibleDramaSource.SettingsFor(globalSettings, account?.TiktokDramaMarket);
        QueueWorkloadResourceScheduler.Configure(settings);
        var materialOptions = TikTokMaterialValidationService.Options.FromSettings(
            settings,
            options,
            allowMissingUploadVideos: item.IsUploadCompleted);
        var materialVideoFallback = CreateUploadedMaterialVideoFallback(
            workspace,
            item,
            account,
            host,
            log);
        switch (stepKey)
        {
            case QueueStepRegistry.Download:
                await QueueMaterialStepService.RunDownloadAsync(
                    item,
                    globalSettings,
                    account,
                    options.ForceRerunCompletedSteps,
                    log,
                    ct,
                    _dramaDownloader ?? ShortDramaDramaServices.Downloader,
                    downloadResume).ConfigureAwait(false);
                break;
            case QueueStepRegistry.VideoDedup:
                if (account is null || string.IsNullOrWhiteSpace(account.Id))
                    throw new InvalidOperationException("项目没有绑定账号，无法读取视频去重预设。");
                await VideoDedupService.RunWithPresetAsync(
                    item,
                    account,
                    dedupPreset,
                    materialOptions.MinimumEpisodeCount,
                    options.ForceRerunCompletedSteps,
                    log,
                    ct, allowMacHybrid: true, stageForTikTok: true).ConfigureAwait(false);
                break;
            case QueueStepRegistry.RewriteInfo:
                await QueueMaterialStepService.RunRewriteAsync(
                    item, settings, account, options.ForceRerunCompletedSteps, log, ct).ConfigureAwait(false);
                break;
            case QueueStepRegistry.GeneratePoster:
                await QueueMaterialStepService.RunGeneratePosterAsync(item, globalSettings, account, log, ct).ConfigureAwait(false);
                break;
            case QueueStepRegistry.GenerateEpisodeScript:
                await TikTokEpisodeScriptService.GenerateAsync(
                    item,
                    settings,
                    account,
                    options.ForceRerunCompletedSteps,
                    log,
                    ct,
                    materialVideoFallback).ConfigureAwait(false);
                break;
            case QueueStepRegistry.GenerateAiScriptOutline:
                await TikTokAiScriptOutlineService.GenerateAsync(
                    item,
                    settings,
                    account,
                    options.ForceRerunCompletedSteps,
                    log,
                    ct,
                    materialVideoFallback).ConfigureAwait(false);
                break;
            case QueueStepRegistry.GenerateAiDramaMaterials:
                await TikTokAiDramaProductionMaterialService.GenerateAsync(
                    item,
                    settings,
                    options.ForceRerunCompletedSteps,
                    log,
                    ct,
                    materialVideoFallback).ConfigureAwait(false);
                break;
            case QueueStepRegistry.GenerateRoleVector:
                if (materialVideoFallback is not null)
                {
                    _ = await QueueMaterialStepService.EnsureProofMaterialVideosAsync(
                            item,
                            settings,
                            requiredEpisodeCount: 1,
                            log,
                            ct,
                            materialVideoFallback)
                        .ConfigureAwait(false);
                }
                await TikTokRoleVectorService.GenerateAsync(
                    item,
                    settings,
                    account?.TiktokRoleVectorCharacterCount ?? TikTokAccountProfile.DefaultRoleVectorCharacterCount,
                    options.ForceRerunCompletedSteps,
                    log,
                    ct,
                    account?.TiktokRoleVectorMinimumCharacterCount ??
                    TikTokAccountProfile.DefaultRoleVectorMinimumCharacterCount,
                    materialVideoFallback).ConfigureAwait(false);
                break;
            case QueueStepRegistry.GenerateProjectImages:
            {
                var imageSettings = TikTokProjectImageOptions.Apply(settings, account);
                _ = await QueueMaterialStepService.EnsureProofMaterialVideosAsync(
                        item,
                        imageSettings,
                        TikTokProofMaterialService.ResolveTemporaryVideoEpisodeCount(
                            generateAiScreenshots: false,
                            generateEditingProjectFiles: true),
                        log,
                        ct,
                        materialVideoFallback)
                    .ConfigureAwait(false);
                await TikTokProjectImageService.GenerateAsync(
                    item,
                    imageSettings,
                    options.ForceRerunCompletedSteps || options.RegeneratesCopyrightProofMaterials(),
                    log,
                    ct).ConfigureAwait(false);
                break;
            }
            case QueueStepRegistry.GenerateProofMaterial:
                await TikTokProofMaterialService.GenerateAsync(
                    item,
                    settings,
                    account,
                    options.ForceRerunCompletedSteps || options.RegeneratesCopyrightProofMaterials(),
                    log,
                    ct,
                    materialVideoFallback,
                    options).ConfigureAwait(false);
                break;
            case QueueStepRegistry.VideoTranslate:
                await TikTokVideoTranslateService.TranslateAsync(
                    item.ProjectDir, item.Title, item.OriginalTitle, settings, log, ct).ConfigureAwait(false);
                break;
            case QueueStepRegistry.MaterialValidate:
                await TikTokMaterialValidationService.ValidateAsync(
                    item.ProjectDir, item.Title, item.OriginalTitle, materialOptions, log, ct, account).ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException($"未知预处理步骤：{stepKey}");
        }

    }

    private static RoleReferenceEpisodeFallback? CreateUploadedMaterialVideoFallback(
        string workspace,
        QueueProjectItem item,
        TikTokAccountProfile? account,
        IQueuePublishHost host,
        Action<string> log)
    {
        if (account is null)
            return null;

        var isPublishedRecovery =
            PublishedRecoveryOriginalTitleCompletionService.CanComplete(item);
        if (!isPublishedRecovery &&
            string.IsNullOrWhiteSpace(item.UploadCompletedAt) &&
            item.StepStates.GetValueOrDefault(QueueStepRegistry.UploadSeries) != QueueStepStatus.Completed)
        {
            return null;
        }

        return async (fallbackItem, episodeNumbers, fallbackLog, token) =>
        {
            var writeLog = fallbackLog ?? log;
            var result = await host.DownloadRoleReferenceEpisodesAsync(
                    workspace,
                    account,
                    fallbackItem,
                    episodeNumbers,
                    writeLog,
                    token)
                .ConfigureAwait(false);
            if (!result.Ok)
                writeLog(result.Message);
            return result.EpisodeFiles;
        };
    }

    private static async Task SyncManagementAfterUploadAsync(
        string workspace,
        QueueProjectItem item,
        TikTokAccountProfile account,
        Action<QueueWorkerProgress>? onProgress)
    {

        try
        {
            var result = await TikTokManagementUploadRecordSyncService
                .SyncUploadRecordAsync(item, account, CancellationToken.None)
                .ConfigureAwait(false);
            Report(
                onProgress,
                workspace,
                item,
                result.Ok
                    ? $"已同步管理系统：{result.Message}"
                    : $"上传成功，管理系统待同步：{result.Message}",
                QueueStepRegistry.UploadSeries);
        }
        catch (Exception ex)
        {
            Report(onProgress, workspace, item, $"上传成功，管理系统同步未完成：{ex.Message}", QueueStepRegistry.UploadSeries);
        }
    }

    private static bool IsEditUploadRun(QueueRunOptions options) =>
        string.Equals(options.UploadEntryMode, "edit", StringComparison.OrdinalIgnoreCase);

    private static bool IsReplaceDraftRun(QueueRunOptions options) =>
        options.IsReplaceDraftRun();

    private static string FormatEnabledStepLabels(IEnumerable<string> orderedSteps, QueueRunOptions options)
    {
        var uploadLabel = IsReplaceDraftRun(options)
            ? "新剧替换草稿"
            : IsEditUploadRun(options) ? "编辑剧集" : "";
        return string.Join(", ", orderedSteps.Select(step =>
            uploadLabel.Length > 0 && step == QueueStepRegistry.UploadSeries
                ? uploadLabel
                : QueueStepRegistry.LabelOf(step)));
    }

    // 下载步骤失败时，改写、海报、修复、上传等后续步骤都不再跑。
    internal static bool ShouldStopAfterDownloadFailure(QueueProjectItem item, string stepKey)
    {
        if (string.Equals(stepKey, QueueStepRegistry.Download, StringComparison.Ordinal))
            return false;
        return string.Equals(
            item.StepStates.GetValueOrDefault(QueueStepRegistry.Download),
            QueueStepStatus.Failed,
            StringComparison.Ordinal);
    }

    public static bool CanUploadWithoutPreprocessing(
        QueueProjectItem item, QueueRunOptions options, TikTokAccountProfile? account) =>
        CanUploadWithoutPreprocessing(item, options, account,
            options.OrderedEnabledSteps().Where(step => step != QueueStepRegistry.UploadSeries),
            new Lazy<ClientSettings>(() => ClientSettingsStore.Load()));

    private static bool CanUploadWithoutPreprocessing(
        QueueProjectItem item, QueueRunOptions options, TikTokAccountProfile? account,
        IEnumerable<string> preUploadSteps, Lazy<ClientSettings> settings) =>
        item.Enabled && !item.Archived && options.IsStepEnabled(QueueStepRegistry.UploadSeries) &&
        ShouldRunStep(item, QueueStepRegistry.UploadSeries, options, account, settings) &&
        !preUploadSteps.Any(step => ShouldRunStep(item, step, options, account, settings));

    internal static bool ShouldRunStep(
        QueueProjectItem item,
        string stepKey,
        QueueRunOptions options,
        TikTokAccountProfile? account = null,
        Lazy<ClientSettings>? settings = null)
    {
        ClientSettings LoadSettings() => TikTokAccountAiSettings.Apply(settings?.Value ?? ClientSettingsStore.Load(), account);

        if (!QueueStepRegistry.IsAvailable(stepKey))
            return false;
        if (stepKey == QueueStepRegistry.UploadSeries && options.IsCopyrightProofOnlyRun())
            return true;
        if (options.ForceRerunCompletedSteps) return true;
        if (stepKey == QueueStepRegistry.Download &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed &&
            NeedsDownloadArtifacts(item))
        {
            return true;
        }
        if (stepKey == QueueStepRegistry.RewriteInfo &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed &&
            QueueMaterialStepService.NeedsAiRewrite(item, account))
        {
            return true;
        }
        if (stepKey == QueueStepRegistry.GeneratePoster &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed &&
            TikTokPosterGenerationStateService.NeedsGeneratePoster(item, LoadSettings()))
        {
            return true;
        }
        if (stepKey == QueueStepRegistry.GenerateProjectImages &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed &&
            TikTokProjectImageService.NeedsGenerateProjectImages(
                item, TikTokProjectImageOptions.Apply(LoadSettings(), account)))
        {
            return true;
        }
        if (stepKey == QueueStepRegistry.GenerateEpisodeScript &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed &&
            !TikTokEpisodeScriptService.HasCurrentOutput(item, account))
        {
            return true;
        }
        if (stepKey == QueueStepRegistry.GenerateAiScriptOutline &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed &&
            !TikTokAiScriptOutlineService.HasCurrentOutput(item))
        {
            return true;
        }
        if (stepKey == QueueStepRegistry.GenerateAiDramaMaterials &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed)
        {
            try
            {
                var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(item.ProjectDir);
                if (!TikTokAiDramaProductionMaterialService.HasCurrentOutput(workflow)) return true;
            }
            catch
            {
                return true;
            }
        }
        if (options.RegeneratesCopyrightProofMaterials() &&
            stepKey is QueueStepRegistry.GenerateProofMaterial or
                QueueStepRegistry.GenerateProjectImages)
        {
            return true;
        }
        // 校验排在上传前面。证明材料虽然已完成，账号后来勾了合作协议、或 PDF 已经不在时，
        // 也要先补生成。只在没勾上传时才检查的话，成片检查会在补文件之前失败。
        // 账号还没解析出来时不在这里重跑，避免配置读失败被当成必须重做。
        if (stepKey == QueueStepRegistry.GenerateProofMaterial &&
            account is not null &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed &&
            TikTokProofMaterialService.NeedsGenerateProofMaterial(
                item,
                LoadSettings(),
                account,
                options))
        {
            return true;
        }
        if (stepKey == QueueStepRegistry.GenerateRoleVector &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed)
        {
            try
            {
                var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(item.ProjectDir);
                var configuredCount = account?.TiktokRoleVectorCharacterCount ??
                                      TikTokAccountProfile.DefaultRoleVectorCharacterCount;
                var minimumCount = account?.TiktokRoleVectorMinimumCharacterCount ??
                                   TikTokAccountProfile.DefaultRoleVectorMinimumCharacterCount;
                var viewMode = LoadSettings().TiktokRoleVectorViewMode;
                if (!TikTokRoleVectorService.HasCurrentOutput(
                        workflow,
                        configuredCount,
                        minimumCount,
                        viewMode)) return true;
            }
            catch
            {
                return true;
            }
        }
        if (stepKey == QueueStepRegistry.MaterialValidate &&
            item.StepStates.GetValueOrDefault(stepKey) == QueueStepStatus.Completed)
        {
            var validationSettings = LoadSettings();
            var validationOptions = TikTokMaterialValidationService.Options.FromSettings(
                validationSettings,
                options,
                allowMissingUploadVideos: item.IsUploadCompleted);
            if (!TikTokMaterialValidationService.HasCurrentValidationState(
                    item.ProjectDir,
                    validationOptions.MinimumEpisodeCount,
                    validationOptions.MaximumEpisodeCount) ||
                !TikTokMaterialValidationService.HasCurrentGeneratedUploadMaterials(
                    item.ProjectDir,
                    account,
                    validationOptions))
            {
                return true;
            }
        }
        return item.StepStates.GetValueOrDefault(stepKey) is not
            (QueueStepStatus.Completed or QueueStepStatus.Skipped);
    }

    private static bool NeedsDownloadArtifacts(QueueProjectItem item)
    {
        if (item.StepStates.GetValueOrDefault(QueueStepRegistry.UploadSeries) == QueueStepStatus.Completed ||
            item.StepStates.GetValueOrDefault(QueueStepKeys.DeleteSourceVideos) == QueueStepStatus.Completed)
        {
            return false;
        }

        return !QueueMaterialStepService.HasCompleteDownloadArtifacts(item);
    }

    private static string BuildNonQueueCancellationMessage(string stepLabel, OperationCanceledException ex)
    {
        var detail = (ex.Message ?? "").Trim();
        return string.IsNullOrWhiteSpace(detail)
            ? $"{stepLabel} 被取消或超时。"
            : $"{stepLabel} 被取消或超时：{detail}";
    }

    private static string FormatStepElapsed(TimeSpan elapsed) =>
        elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes}分{elapsed.Seconds:D2}秒"
            : $"{Math.Max(0.01, elapsed.TotalSeconds):0.00}秒";

    private static string ResolveFailedStep(
        Exception exception,
        QueueProjectItem item,
        IReadOnlyList<string> preUploadSteps)
    {
        if (exception is IQueueStepException stepException &&
            !string.IsNullOrWhiteSpace(stepException.StepKey))
        {
            return stepException.StepKey;
        }

        return string.IsNullOrWhiteSpace(item.CurrentStep)
            ? preUploadSteps.LastOrDefault() ?? QueueStepRegistry.UploadSeries
            : item.CurrentStep;
    }

    internal static bool IsPosterSensitiveContent(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message ?? "";
            if (message.Contains("被内容审核拦截", StringComparison.Ordinal) ||
                message.Contains("InputImageSensitiveContentDetected", StringComparison.Ordinal) ||
                message.Contains("OutputImageSensitiveContentDetected", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool TrySplitDurationGuidance(string message, out string hint, out string detail)
    {
        hint = VideoDedupPlanner.DurationAdjustmentHint;
        var marker = hint + Environment.NewLine;
        if (message.StartsWith(marker, StringComparison.Ordinal))
        {
            detail = message[marker.Length..];
            return detail.Length > 0;
        }

        hint = "";
        detail = "";
        return false;
    }

    private static string BuildExceptionDiagnostics(
        Exception exception,
        CancellationToken queueCancellationToken,
        string stepKey)
    {
        var lines = new List<string>
        {
            $"详细异常：步骤={QueueStepRegistry.LabelOf(stepKey)} ({stepKey})，类型={exception.GetType().FullName}，" +
            $"HResult=0x{exception.HResult:X8}，队列取消={queueCancellationToken.IsCancellationRequested}。",
        };

        var current = exception;
        for (var depth = 0; current is not null && depth < 8; depth++, current = current.InnerException)
            lines.Add($"异常链[{depth}]：{current.GetType().FullName}: {current.Message}");

        if (!string.IsNullOrWhiteSpace(exception.StackTrace))
            lines.Add("调用堆栈：" + Environment.NewLine + exception.StackTrace);

        return string.Join(Environment.NewLine, lines);
    }

    private static Task MakeUniqueTask(Task task)
    {
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        task.ContinueWith(
            completed =>
            {
                if (completed.IsCanceled)
                    tcs.TrySetCanceled();
                else if (completed.IsFaulted)
                    tcs.TrySetException(completed.Exception!.InnerExceptions);
                else
                    tcs.TrySetResult(null);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return tcs.Task;
    }

    internal static Task StartPreUploadPipeline(
        Func<Task> pipeline,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        return Task.Run(pipeline, cancellationToken);
    }

    private static Task<bool> MakeUniqueTask(Task<bool> task)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        task.ContinueWith(
            completed =>
            {
                if (completed.IsCanceled)
                    tcs.TrySetCanceled();
                else if (completed.IsFaulted)
                    tcs.TrySetException(completed.Exception!.InnerExceptions);
                else
                    tcs.TrySetResult(completed.Result);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return tcs.Task;
    }

    private static void MarkQueuedForRun(
        QueueProjectItem item,
        IReadOnlyList<string> orderedSteps,
        QueueRunOptions options,
        TikTokAccountProfile? account)
    {
        var hasRunnableStep = orderedSteps.Any(stepKey => ShouldRunStep(item, stepKey, options, account));
        if (!hasRunnableStep)
            return;

        if (item.UploadSeriesStatus == QueueStepStatus.Running)
            item.UploadConfirmationPending = true;
        item.CurrentStep = "";
        item.StatusText = QueueStepStatus.Pending;
        item.LastError = "";
        foreach (var key in item.StepStates.Keys.ToList())
        {
            if (item.StepStates[key] is QueueStepStatus.Failed or QueueStepStatus.Stopped or QueueStepStatus.ManualIntervention)
                item.StepStates[key] = QueueStepStatus.Pending;
        }

        foreach (var stepKey in orderedSteps)
        {
            if (!ShouldRunStep(item, stepKey, options, account))
                continue;
            if (stepKey == QueueStepRegistry.UploadSeries)
            {
                item.ManualUploadStatus = "";
                item.StepStates[stepKey] = QueueStepStatus.PreparingUpload;
            }
            else
                item.StepStates[stepKey] = QueueStepStatus.Pending;
        }
    }

    private static string DescribeBoundAccount(QueueProjectItem item)
    {
        var id = (item.AccountProfileId ?? "").Trim();
        var name = (item.AccountProfileName ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
            return $"{name} ({id})";
        return !string.IsNullOrWhiteSpace(id)
            ? id
            : !string.IsNullOrWhiteSpace(name)
                ? name
                : "未绑定";
    }

    private static string DescribeDailyLimitAccount(TikTokAccountProfile account)
    {
        var displayName = (account.DisplayName ?? "").Trim();
        var loginEmail = (account.ResolveTikTokAccountName() ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(displayName) &&
            !string.IsNullOrWhiteSpace(loginEmail) &&
            !string.Equals(displayName, loginEmail, StringComparison.OrdinalIgnoreCase))
        {
            return $"{displayName}（{loginEmail}）";
        }

        return !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : !string.IsNullOrWhiteSpace(loginEmail)
                ? loginEmail
                : account.Id;
    }

    private static void MarkRunning(QueueProjectItem item, string stepKey)
    {
        if (stepKey == QueueStepRegistry.UploadSeries)
            item.ManualUploadStatus = "";
        item.CurrentStep = stepKey;
        item.StatusText = QueueStepStatus.Running;
        item.StepStates[stepKey] = QueueStepStatus.Running;
        item.LastError = "";
    }

    private static void MarkCompleted(QueueProjectItem item, string stepKey)
    {
        if (stepKey == QueueStepRegistry.UploadSeries)
            item.ManualUploadStatus = "";
        item.CurrentStep = "";
        item.StatusText = QueueStepStatus.Completed;
        item.StepStates[stepKey] = QueueStepStatus.Completed;
        item.LastError = "";
        item.NormalizeStepStates();
    }

    private static void MarkParallelStepCompleted(
        QueueProjectItem item,
        string stepKey,
        IReadOnlyCollection<string> activeSteps)
    {
        if (stepKey == QueueStepRegistry.UploadSeries)
            item.ManualUploadStatus = "";
        item.StepStates[stepKey] = QueueStepStatus.Completed;
        item.LastError = "";

        var runningStep = activeSteps.FirstOrDefault(key =>
            item.StepStates.GetValueOrDefault(key) == QueueStepStatus.Running);
        if (!string.IsNullOrWhiteSpace(runningStep))
        {
            item.CurrentStep = runningStep;
            item.StatusText = QueueStepStatus.Running;
            return;
        }

        item.CurrentStep = "";
        item.StatusText = QueueStepStatus.Completed;
        item.NormalizeStepStates();
    }

    private static void MarkProjectCompleted(QueueProjectItem item)
    {
        item.CurrentStep = "";
        item.StatusText = QueueStepStatus.Completed;
        item.LastError = "";
        item.NormalizeStepStates();
    }

    private static void MarkFailed(QueueProjectItem item, string stepKey, string error)
    {
        if (stepKey == QueueStepRegistry.UploadSeries)
            item.ManualUploadStatus = "";
        item.CurrentStep = "";
        item.StatusText = QueueStepStatus.Failed;
        item.StepStates[stepKey] = QueueStepStatus.Failed;
        item.LastError = error;
    }

    private static void MarkStopped(QueueProjectItem item, string stepKey)
    {
        if (stepKey == QueueStepRegistry.UploadSeries)
            item.ManualUploadStatus = "";
        item.CurrentStep = "";
        item.StatusText = QueueStepStatus.Stopped;
        if (!string.IsNullOrWhiteSpace(stepKey))
            item.StepStates[stepKey] = QueueStepStatus.Stopped;
    }

    private static void MarkPendingUpload(QueueProjectItem item, string status = QueueStepStatus.ReadyToUpload)
    {
        item.ManualUploadStatus = "";
        item.CurrentStep = "";
        item.StatusText = status;
        item.StepStates[QueueStepRegistry.UploadSeries] = status;
    }

    private static void MarkManualIntervention(QueueProjectItem item, string error)
    {
        item.ManualUploadStatus = "";
        item.CurrentStep = "";
        item.StatusText = QueueStepStatus.ManualIntervention;
        item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.ManualIntervention;
        item.LastError = error ?? "";
    }

    private void Persist(
        string workspace,
        IList<QueueProjectItem>? items,
        Action<IReadOnlyList<QueueProjectItem>>? onPersist)
    {
        if (onPersist is null || items is null) return;
        List<QueueProjectItem> snapshot;
        lock (_incomingLock)
        {
            snapshot = new List<QueueProjectItem>(items.Count);
            foreach (var item in items)
            {
                if (item is null)
                    continue;
                var full = NormalizeProjectDir(item.ProjectDir);
                if (full.Length > 0 && _removedProjectDirs.Contains(full))
                    continue;
                snapshot.Add(item);
            }
        }

        onPersist(snapshot);
    }

    private static void Report(
        Action<QueueWorkerProgress>? onProgress,
        string workspace,
        QueueProjectItem? item,
        string message,
        string? stepKey = null,
        string? platformDailyLimitAccountId = null)
    {
        onProgress?.Invoke(new QueueWorkerProgress
        {
            WorkspaceRoot = workspace,
            Item = item,
            Message = message,
            StepKey = stepKey,
            PlatformDailyLimitAccountId = platformDailyLimitAccountId,
        });
    }

    private static bool SameProjectDir(QueueProjectItem item, string projectDir) =>
        string.Equals(Path.GetFullPath(item.ProjectDir), projectDir, StringComparison.OrdinalIgnoreCase);

    private void DrainIncomingItems(
        string workspace,
        IList<QueueProjectItem> items,
        List<QueueProjectItem> candidates,
        Queue<(int Index, QueueProjectItem Item)> pendingPreUpload,
        Queue<QueueProjectItem> readyForUpload,
        IEnumerable<QueueProjectItem> activePreUploadItems,
        IEnumerable<QueueProjectItem> activeUploadItems,
        object stateLock,
        IReadOnlyList<string> orderedSteps,
        QueueRunOptions options,
        AccountStore accountStore,
        Action<IReadOnlyList<QueueProjectItem>>? onPersist)
    {
        List<QueueProjectItem> batch;
        List<QueueProjectItem> visibleOnly;
        lock (_incomingLock)
        {
            if (_incomingItems.Count == 0 && _incomingVisibleOnly.Count == 0)
                return;
            batch = _incomingItems.ToList();
            visibleOnly = _incomingVisibleOnly.ToList();
            _incomingItems.Clear();
            _incomingVisibleOnly.Clear();
        }

        lock (stateLock)
        {
            orderedSteps = options.OrderedEnabledSteps();
            var added = false;
            foreach (var item in batch)
            {
                if (!item.Enabled)
                    continue;

                var projectDir = Path.GetFullPath(item.ProjectDir);
                var existingCandidate = candidates.FirstOrDefault(existing => SameProjectDir(existing, projectDir));
                if (existingCandidate is not null)
                {
                    if (IsProjectScheduledOrActive(projectDir, pendingPreUpload, readyForUpload, activePreUploadItems, activeUploadItems))
                        continue;

                    CopyQueueItemForAppend(existingCandidate, item);
                    var existingAccount = QueueAccountBindingResolver.Resolve(accountStore, existingCandidate);
                    MarkQueuedForRun(existingCandidate, orderedSteps, options, existingAccount);
                    if (!orderedSteps.Any(stepKey =>
                            ShouldRunStep(existingCandidate, stepKey, options, existingAccount)))
                        continue;

                    pendingPreUpload.Enqueue((candidates.IndexOf(existingCandidate) + 1, existingCandidate));
                    added = true;
                    continue;
                }

                var queueItem = items.FirstOrDefault(existing => SameProjectDir(existing, projectDir));
                if (queueItem is null)
                {
                    queueItem = item;
                    items.Add(queueItem);
                }

                queueItem.Enabled = true;
                CopyQueueItemForAppend(queueItem, item);
                MarkQueuedForRun(
                    queueItem,
                    orderedSteps,
                    options,
                    QueueAccountBindingResolver.Resolve(accountStore, queueItem));
                candidates.Add(queueItem);
                pendingPreUpload.Enqueue((candidates.Count, queueItem));
                added = true;
            }

            foreach (var item in visibleOnly)
            {
                if (!item.Enabled || string.IsNullOrWhiteSpace(item.ProjectDir))
                    continue;
                var projectDir = Path.GetFullPath(item.ProjectDir);
                if (candidates.Any(existing => SameProjectDir(existing, projectDir)) ||
                    items.Any(existing => SameProjectDir(existing, projectDir)))
                    continue;

                item.Enabled = true;
                item.StatusText = QueueStepStatus.Pending;
                items.Add(item);
                added = true;
            }

            if (added)
                Persist(workspace, items, onPersist);
        }
    }

    private static bool IsProjectScheduledOrActive(
        string projectDir,
        Queue<(int Index, QueueProjectItem Item)> pendingPreUpload,
        Queue<QueueProjectItem> readyForUpload,
        IEnumerable<QueueProjectItem> activePreUploadItems,
        IEnumerable<QueueProjectItem> activeUploadItems) =>
        pendingPreUpload.Any(entry => SameProjectDir(entry.Item, projectDir)) ||
        readyForUpload.Any(item => SameProjectDir(item, projectDir)) ||
        activePreUploadItems.Any(item => SameProjectDir(item, projectDir)) ||
        activeUploadItems.Any(item => SameProjectDir(item, projectDir));

    private static void CopyQueueItemForAppend(QueueProjectItem target, QueueProjectItem source)
    {
        target.DisplayName = source.DisplayName;
        target.OriginalTitle = source.OriginalTitle;
        target.NewTitle = source.NewTitle;
        target.EpisodeCount = source.EpisodeCount;
        target.SourceEpisodeCount = source.SourceEpisodeCount;
        target.VideoVertical = source.VideoVertical;
        target.GenreCategory = source.GenreCategory;
        target.Description = source.Description;
        target.QueueEntryDramaType = source.QueueEntryDramaType;
        target.AccountProfileId = source.AccountProfileId;
        target.AccountProfileName = source.AccountProfileName;
        target.QueuedAt = source.QueuedAt;
        target.UploadCompletedAt = source.UploadCompletedAt;
        target.Enabled = source.Enabled;
        target.CurrentStep = source.CurrentStep;
        target.StatusText = source.StatusText;
        target.LastError = source.LastError;
        target.AutomaticRetryAttempts = Math.Max(target.AutomaticRetryAttempts, source.AutomaticRetryAttempts);
        target.UploadConfirmationPending |= source.UploadConfirmationPending;
        target.Remark = source.Remark;
        target.ManualUploadStatus = source.ManualUploadStatus;
        target.StepStates = new Dictionary<string, string>(source.StepStates);
        target.Archived = source.Archived;
        target.PrimaryVideoPath = source.PrimaryVideoPath;
        target.CoverPath = source.CoverPath;
        target.NormalizeStepStates();
    }

    private static QueueProjectItem CloneQueueItem(QueueProjectItem item) =>
        QueueProjectItem.FromPayload(item.ToPayload());

    private sealed class QueueStopRequestedException(string message) : Exception(message);
}
