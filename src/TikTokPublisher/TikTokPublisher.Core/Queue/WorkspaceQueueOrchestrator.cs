using PublisherShared.Scheduling;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Queue;

public enum WorkspaceQueueActivity
{
    Idle,
    WaitingForDownloadRateLimit,
    WaitingForProjectSlot,
    WaitingForReadyUploadProjectSlot,
    WaitingForUploadSlot,
    Running,
    ManualIntervention,
}

public sealed record WorkspaceQueueRunInfo(
    string WorkspaceRoot,
    string DisplayLabel,
    bool IsRunning,
    int SuccessCount,
    int FailedCount,
    bool Stopped,
    WorkspaceQueueActivity Activity = WorkspaceQueueActivity.Idle);

/// <summary>并行管理多个工作目录队列；上传槽位按账号全局共享。</summary>
public sealed class WorkspaceQueueOrchestrator
{
    private readonly UploadSlotCoordinator _sharedUploadSlots = new();
    private readonly QueueProjectSlotCoordinator _sharedProjectSlots = new();
    private readonly XingeUploadTaskObserver _uploadTaskObserver = new();
    private readonly XingeUploadTaskReporter _uploadTaskReporter;
    private readonly object _lock = new();

    public WorkspaceQueueOrchestrator(XingeUploadTaskReporter? uploadTaskReporter = null) =>
        _uploadTaskReporter = uploadTaskReporter ?? XingeUploadTaskReporter.Shared;
    private readonly Dictionary<string, ActiveRun> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _projectDeletionWorkspaces = new(StringComparer.OrdinalIgnoreCase);

    public event Action<QueueProjectItem, string, string>? ManualInterventionPending;
    public event Action? QueueActivityChanged;
    public event Action? AutomaticRetryChanged;
    public event Action? ProjectOccupancyChanged;
    public Func<string, bool>? IsUploadQuotaFull { get; set; }

    public IReadOnlyList<(string AccountId, string ProjectDir, string Title, bool UploadUnconfirmed)> ActiveDispatchProjects()
    {
        lock (_lock)
            return _runs.Values.Where(run => !run.Task.IsCompleted)
                .SelectMany(run => run.Runner.ActiveDispatchProjects()).ToArray();
    }

    public IReadOnlyDictionary<string, bool> AutomaticRetryProjects(string workspace)
    {
        lock (_lock)
        {
            return _runs.TryGetValue(workspace, out var run) && !run.Task.IsCompleted
                ? run.Runner.AutomaticRetryProjects()
                : new Dictionary<string, bool>();
        }
    }

    public void ApplyProjectLimit(ClientSettings settings)
    {
        _sharedProjectSlots.Configure(settings.TiktokGlobalProjectConcurrency,
            QueueProjectSlotCoordinator.SlotModeForServer(settings.ServerDispatchMode));
        QueueWorkloadResourceScheduler.Configure(settings);
    }

    public bool AnyRunning
    {
        get
        {
            lock (_lock)
                return _runs.Values.Any(run => !run.Task.IsCompleted);
        }
    }

    internal bool IsWorkspaceOccupied(string workspaceRoot)
    {
        lock (_lock)
            return _projectDeletionWorkspaces.Contains(workspaceRoot) ||
                   (_runs.TryGetValue(workspaceRoot, out var run) && !run.Task.IsCompleted);
    }

    public IReadOnlyList<WorkspaceQueueRunInfo> Snapshot()
    {
        lock (_lock)
        {
            return _runs.Values
                .Select(run => new WorkspaceQueueRunInfo(
                    run.WorkspaceRoot,
                    run.DisplayLabel,
                    !run.Task.IsCompleted,
                    run.Summary?.SuccessCount ?? 0,
                    run.Summary?.FailedCount ?? 0,
                    run.Summary?.Stopped ?? false,
                    run.Task.IsCompleted ? WorkspaceQueueActivity.Idle : GetActivity(run.Runner)))
                .OrderBy(info => info.WorkspaceRoot, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static WorkspaceQueueActivity GetActivity(QueueWorkerRunner runner)
    {
        if (runner.ManualIntervention.HasPending)
            return WorkspaceQueueActivity.ManualIntervention;
        if (runner.IsWaitingForDownloadRateLimit)
            return WorkspaceQueueActivity.WaitingForDownloadRateLimit;
        if (runner.UploadWaitActivity != WorkspaceQueueActivity.Idle)
            return runner.UploadWaitActivity;
        return runner.IsWaitingForProjectSlot ? WorkspaceQueueActivity.WaitingForProjectSlot : WorkspaceQueueActivity.Running;
    }

    public async Task<QueueWorkerSummary?> RunWorkspaceAsync(
        string workspaceRoot,
        IList<QueueProjectItem> items,
        QueueRunOptions options,
        IQueuePublishHost host,
        AccountStore store,
        FinalAction finalAction,
        string displayLabel,
        Action<QueueWorkerProgress> onProgress,
        Action<string, IReadOnlyList<QueueProjectItem>> onPersist,
        CancellationToken ct,
        IReadOnlyCollection<string>? projectDirFilter = null,
        Action? onStarted = null,
        bool selectionValidated = false)
    {
        var root = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"工作目录不存在：{root}");

        // 必须在注册 ActiveRun / 通知远程 started 之前确认筛选确实能产生任务。
        // 调用方已在后台用同一份 items/options/筛选校验过时跳过，避免在 UI 线程重复扫描产物。
        // 校验与注册之间不得出现 await，否则停止请求可能落在未注册的空窗里丢失。
        if (!selectionValidated)
            QueueWorkerRunner.ValidateRunSelection(items, options, store, projectDirFilter);

        var uploadStepEnabled = RunsRealUpload(options);
        Func<QueueProjectItem, XingeUploadTaskAccount?> resolveAccount = item => ResolveTaskAccount(store, item);
        CancellationTokenSource linkedCts;
        ActiveRun run;
        lock (_lock)
        {
            if (_projectDeletionWorkspaces.Contains(Path.TrimEndingDirectorySeparator(root)))
                throw new InvalidOperationException($"工作目录正在删除项目：{root}");
            if (_runs.TryGetValue(root, out var existing) && !existing.Task.IsCompleted)
                throw new InvalidOperationException($"工作目录队列已在运行：{root}");

            var visible = WorkspaceQueueService.WithoutDeletedProjects(root, items);
            if (visible.Count != items.Count)
            {
                QueueWorkerRunner.ValidateRunSelection(visible, options, store, projectDirFilter);
                items = visible;
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var runner = new QueueWorkerRunner(_sharedUploadSlots, _sharedProjectSlots)
            {
                IsUploadQuotaFull = IsUploadQuotaFull,
            };
            runner.ProjectSlotWaitChanged += () => QueueActivityChanged?.Invoke();
            runner.AutomaticRetryChanged += () => AutomaticRetryChanged?.Invoke();
            runner.ProjectOccupancyChanged += () => ProjectOccupancyChanged?.Invoke();
            runner.ManualIntervention.PendingChanged += (item, message) =>
                ManualInterventionPending?.Invoke(item, message, root);

            var task = Task.Run(
                () => ExecuteRunAsync(
                    runner,
                    root,
                    items,
                    options,
                    host,
                    store,
                    finalAction,
                    progress =>
                    {
                        ReportUploadTaskProgress(progress, uploadStepEnabled, resolveAccount);
                        onProgress(progress);
                    },
                    onPersist,
                    linkedCts.Token,
                    projectDirFilter),
                linkedCts.Token);

            run = new ActiveRun(root, displayLabel, runner, linkedCts, task, options);
            _runs[root] = run;
        }

        try
        {
            QueueActivityChanged?.Invoke();
            // 此时 ActiveRun 已在锁内注册，远程命令可安全返回并允许后续命令追加项目。
            // 启动通知只用于握手，通知方异常不能中断或遗失已经启动的 worker。
            try { onStarted?.Invoke(); }
            catch { }
            return await run.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (_runs.TryGetValue(root, out var current) && ReferenceEquals(current, run))
                    _runs.Remove(root);
            }

            run.Cts.Dispose();
            run.Runner.ManualIntervention.Reset();
            QueueActivityChanged?.Invoke();
            ReportUploadTaskRunFinished(root, items, resolveAccount);
        }
    }

    // 只补跑存证 / 大纲等不产生新上传的模式不计入上传任务。
    private static bool RunsRealUpload(QueueRunOptions options) =>
        options.IsStepEnabled(QueueStepRegistry.UploadSeries) &&
        options.UploadEntryMode is not (QueueRunOptions.CopyrightProofOnlyEntryMode
            or QueueRunOptions.CopyrightProofMaterialOnlyEntryMode
            or QueueRunOptions.AiOutlineSupplementEntryMode);

    private static XingeUploadTaskAccount? ResolveTaskAccount(AccountStore store, QueueProjectItem item)
    {
        try
        {
            var account = QueueAccountBindingResolver.Resolve(store, item);
            return account is null ? null : new XingeUploadTaskAccount(account.Id, account.DisplayName);
        }
        catch
        {
            return null;
        }
    }

    private void ReportUploadTaskProgress(
        QueueWorkerProgress progress,
        bool uploadStepEnabled,
        Func<QueueProjectItem, XingeUploadTaskAccount?> resolveAccount)
    {
        try
        {
            var report = _uploadTaskObserver.Observe(progress, uploadStepEnabled, resolveAccount);
            if (report is not null)
                _uploadTaskReporter.Enqueue(report);
        }
        catch
        {
            // 上报是旁路能力，任何异常都不能影响队列执行。
        }
    }

    private void ReportUploadTaskRunFinished(
        string root,
        IList<QueueProjectItem> items,
        Func<QueueProjectItem, XingeUploadTaskAccount?> resolveAccount)
    {
        try
        {
            foreach (var report in _uploadTaskObserver.ObserveRunFinished(root, items.ToArray(), resolveAccount))
                _uploadTaskReporter.Enqueue(report);
        }
        catch
        {
            // 上报失败不影响队列收尾。
        }
    }

    public async Task<IReadOnlyList<QueueWorkerSummary?>> RunWorkspacesAsync(
        IReadOnlyList<WorkspaceQueueTarget> targets,
        IQueuePublishHost host,
        AccountStore store,
        FinalAction fallbackFinalAction,
        Func<WorkspaceQueueTarget, QueueRunOptions> optionsFactory,
        Action<QueueWorkerProgress> onProgress,
        Action<string, IReadOnlyList<QueueProjectItem>> onPersist,
        CancellationToken ct)
    {
        var tasks = targets
            .Select(target =>
            {
                var items = WorkspaceQueueService.ScanProjects(target.WorkspaceRoot).ToList();
                var options = optionsFactory(target);
                return RunWorkspaceAsync(
                    target.WorkspaceRoot,
                    items,
                    options,
                    host,
                    store,
                    target.FinalActionOverride ?? fallbackFinalAction,
                    target.DisplayLabel,
                    onProgress,
                    onPersist,
                    ct,
                    target.ProjectDirFilter);
            })
            .ToArray();

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public void StopWorkspace(string workspaceRoot)
    {
        var root = Path.GetFullPath(workspaceRoot);
        lock (_lock)
        {
            if (_runs.TryGetValue(root, out var run))
                run.Cts.Cancel();
        }
    }

    public void StopAll()
    {
        lock (_lock)
        {
            foreach (var run in _runs.Values)
                run.Cts.Cancel();
        }
    }

    public bool ApplyRunningQueueSteps(string workspaceRoot, QueueRunOptions source)
    {
        if (source is null || string.IsNullOrWhiteSpace(workspaceRoot))
            return false;

        var root = Path.GetFullPath(workspaceRoot);
        lock (_lock)
        {
            if (!_runs.TryGetValue(root, out var run) || run.Task.IsCompleted)
                return false;

            run.Options.EnabledSteps = source.EnabledSteps?.ToList() ?? [];
            run.Options.AutoArchiveAfterUpload = source.AutoArchiveAfterUpload;
            run.Options.ForceRerunCompletedSteps = source.ForceRerunCompletedSteps;
            run.Options.SyncManagementAfterUpload = source.SyncManagementAfterUpload;
            return true;
        }
    }

    public int DisableAccountProjectsBeforeUpload(string workspaceRoot, string accountProfileId, bool autoPublishOnly = false)
    {
        var root = Path.GetFullPath(workspaceRoot);
        lock (_lock)
        {
            if (_runs.TryGetValue(root, out var run) && !run.Task.IsCompleted &&
                (!autoPublishOnly || run.Options.IsXingeAutoPublish))
                return run.Runner.DisableAccountBeforeUpload(accountProfileId, letUploadsFinish: autoPublishOnly);
        }

        return 0;
    }

    public int RemoveRunningProjects(string workspaceRoot, IReadOnlyCollection<string> projectDirs)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || projectDirs is null || projectDirs.Count == 0)
            return 0;

        var root = Path.GetFullPath(workspaceRoot);
        lock (_lock)
        {
            if (_runs.TryGetValue(root, out var run) && !run.Task.IsCompleted)
                return run.Runner.RemoveProjects(projectDirs);
        }

        return 0;
    }

    public IDisposable? TryReserveWorkspaceForDeletion(string workspaceRoot)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        lock (_lock)
        {
            if (_runs.Any(pair => !pair.Value.Task.IsCompleted &&
                string.Equals(Path.TrimEndingDirectorySeparator(pair.Key), key, StringComparison.OrdinalIgnoreCase)))
                return null;
            if (!_projectDeletionWorkspaces.Add(key))
                return null;
            return new DeletionReservation(this, key);
        }
    }

    private sealed class DeletionReservation(WorkspaceQueueOrchestrator owner, string key) : IDisposable
    {
        private WorkspaceQueueOrchestrator? _owner = owner;

        public void Dispose()
        {
            var orchestrator = Interlocked.Exchange(ref _owner, null);
            if (orchestrator is null)
                return;
            lock (orchestrator._lock)
                orchestrator._projectDeletionWorkspaces.Remove(key);
        }
    }

    public int UncheckRunningProjectsExcept(string workspaceRoot, IReadOnlyCollection<string> keepProjectDirs)
    {
        var root = Path.GetFullPath(workspaceRoot);
        lock (_lock)
        {
            if (_runs.TryGetValue(root, out var run) && !run.Task.IsCompleted)
                return run.Runner.UncheckExcept(keepProjectDirs);
        }

        return 0;
    }

    public int TryAppendItemsToRunningWorkspace(string workspaceRoot, IEnumerable<QueueProjectItem> items)
    {
        var root = Path.GetFullPath(workspaceRoot);
        lock (_lock)
        {
            if (_runs.TryGetValue(root, out var run) && !run.Task.IsCompleted)
                return run.Runner.AddItems(items);
        }

        return 0;
    }

    internal int TryAppendRetryItemsToRunningWorkspace(string workspaceRoot, IEnumerable<QueueProjectItem> items)
    {
        lock (_lock)
        {
            if (_runs.TryGetValue(workspaceRoot, out var run) && !run.Task.IsCompleted && !run.Options.ForceRerunCompletedSteps)
                return run.Runner.AddItems(items);
        }
        return 0;
    }

    public int ShowItemsInRunningWorkspace(string workspaceRoot, IEnumerable<QueueProjectItem> items)
    {
        var root = Path.GetFullPath(workspaceRoot);
        lock (_lock)
        {
            if (_runs.TryGetValue(root, out var run) && !run.Task.IsCompleted)
                return run.Runner.ShowItems(items);
        }

        return 0;
    }

    public bool ResolveManualIntervention(string action, string? workspaceRoot = null)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                var root = Path.GetFullPath(workspaceRoot);
                return _runs.TryGetValue(root, out var run) && run.Runner.ManualIntervention.Resolve(action);
            }

            foreach (var run in _runs.Values)
            {
                if (run.Runner.ManualIntervention.Resolve(action))
                    return true;
            }
        }

        return false;
    }

    public bool HasManualInterventionPending
    {
        get
        {
            lock (_lock)
                return _runs.Values.Any(run => run.Runner.ManualIntervention.HasPending);
        }
    }

    private static async Task<QueueWorkerSummary?> ExecuteRunAsync(
        QueueWorkerRunner runner,
        string workspaceRoot,
        IList<QueueProjectItem> items,
        QueueRunOptions options,
        IQueuePublishHost host,
        AccountStore store,
        FinalAction finalAction,
        Action<QueueWorkerProgress> onProgress,
        Action<string, IReadOnlyList<QueueProjectItem>> onPersist,
        CancellationToken ct,
        IReadOnlyCollection<string>? projectDirFilter = null)
    {
        try
        {
            return await runner.RunAsync(
                workspaceRoot,
                items,
                options,
                host,
                store,
                finalAction,
                onProgress,
                list => onPersist(workspaceRoot, list),
                ct,
                projectDirFilter).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new QueueWorkerSummary { Stopped = true };
        }
    }

    private sealed class ActiveRun
    {
        public ActiveRun(
            string workspaceRoot,
            string displayLabel,
            QueueWorkerRunner runner,
            CancellationTokenSource cts,
            Task<QueueWorkerSummary?> task,
            QueueRunOptions options)
        {
            WorkspaceRoot = workspaceRoot;
            DisplayLabel = displayLabel;
            Runner = runner;
            Cts = cts;
            Task = task;
            Options = options;
        }

        public string WorkspaceRoot { get; }
        public string DisplayLabel { get; }
        public QueueWorkerRunner Runner { get; }
        public CancellationTokenSource Cts { get; }
        public Task<QueueWorkerSummary?> Task { get; }
        public QueueRunOptions Options { get; }
        public QueueWorkerSummary? Summary => Task.IsCompletedSuccessfully ? Task.Result : null;
    }
}

public sealed record WorkspaceQueueTarget(
    string WorkspaceRoot,
    string DisplayLabel,
    string? AccountProfileId,
    IReadOnlyCollection<string>? ProjectDirFilter = null,
    FinalAction? FinalActionOverride = null,
    bool PreferPersistedQueueSnapshot = false,
    bool PreserveCompletedSteps = false);
