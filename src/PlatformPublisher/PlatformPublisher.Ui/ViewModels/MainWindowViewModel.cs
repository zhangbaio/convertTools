using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Publishing;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Weixin.Publishing;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure.Automation;
using TikTokPublisher.Core.Archive;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Ui.ViewModels;
using TikTokPublisher.Ui.Views;
using GlobalAccount = ChannelsPublisher.Core.Models.PublishAccount;
using GlobalAccountStore = ChannelsPublisher.Core.Services.AccountStore;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    public event Action? ActiveAccountWorkRootDirectoryChanged;
    public event Action<string, string>? KuaishouDailyUploadLimitReached;
    internal event Action<string>? KuaishouAccountRunChanged;
    internal event Action<string>? KuaishouOnlineChanged;
    internal event Action? KuaishouQueueRowsRefreshed;
    internal event Action? WorkflowSettingsSaved;
    internal KuaishouAccountAiStore AccountAiStore { get; }

    private readonly object _ksDailyLimitGate = new();
    private readonly Dictionary<string, DateOnly> _ksDailyLimitDay = new(StringComparer.OrdinalIgnoreCase);

    private static readonly (string Key, string Label)[] WorkflowStepDefinitions =
    [
        ("download", "下载剧集"),
        ("smart-recut", "智能重剪"),
        ("rewrite", "改写信息"),
        ("poster-rename", "生成海报"),
        ("transcode", "素材转码"),
        ("material-auto-repair", "一键修复"),
        ("auto-fill-info", "补齐字段"),
        ("cost-report", "成本报表"),
        ("project-image", "工程图"),
        ("ai-proof", "AI制作证明"),
        ("timestamp-certificate", "可信时间戳"),
        ("material-validate", "素材校验"),
        ("kuaishou-personal-artifacts", "快手个人版产物"),
        ("weixin-upload", "上传剧集"),
        ("shelf", "上架"),
        ("management-sync", "管理同步"),
    ];
    private readonly PublishJobStore _store;
    private readonly PublishAccountStore _accountStore;
    private readonly GlobalAccountStore _globalAccountStore;
    private readonly PlatformPublishCoordinator _coordinator;
    private readonly IWorkflowInteractionService _interactionService;
    private readonly IWorkService _workService;
    private readonly IMaterialValidationService _materialValidationService;
    private readonly IProjectScanner _projectScanner;
    private readonly IProjectArchiveService _projectArchiveService;
    private readonly WeixinWorkflowSettingsStore _workflowSettingsStore;
    private readonly WeixinAutoShelfService _autoShelfService;
    private readonly WeixinSmartRecutService _smartRecutService;
    private readonly WeixinManagementSyncService _managementSyncService;
    private readonly WeixinProofArtifactsService _proofArtifactsService;
    private readonly KuaishouPersonalProjectDataService _kuaishouPersonalProjectDataService;
    private readonly KuaishouPersonalPreparationService _kuaishouPersonalPreparationService;
    private readonly DramaTitleImportService _dramaTitleImportService;
    private readonly KuaishouScheduledShelfService _scheduledShelfService;
    private readonly KuaishouPersonalUploadService _kuaishouUploadService;
    private readonly KuaishouPersonalSessionService _kuaishouSessionService;
    private readonly DramaSourceRouter _dramaDownloader;
    private readonly YunfanDramaSettingsProvider _dramaSettings;
    private int _scheduledShelfGate;
    private readonly HashSet<string> _scheduledShelfIdleAnnounced = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PublishJob> _jobs = [];
    private readonly List<GlobalAccount> _globalAccounts = [];
    private readonly DispatcherTimer _scheduleTimer;
    private CancellationTokenSource? _operationCts;
    private readonly Dictionary<string, CancellationTokenSource> _kuaishouAccountRuns = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _kuaishouRunGate = new();
    private bool _shuttingDown;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _kuaishouProjectRunLocks =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PublishJobRowViewModel> _jobRowCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<KuaishouLogProject>> _kuaishouLogsByAccount = new(StringComparer.OrdinalIgnoreCase);
    private int _visibleJobGeneration;
    private int _logRefreshPosted;
    private int _workspaceLoadGeneration;
    private int _kuaishouListingDepth;
    private int _listedVerifyGeneration;
    private int _archiveListGeneration;
    private IReadOnlyList<ArchivedProjectRowViewModel> _kuaishouArchivedRows = [];
    private readonly List<string> _kuaishouListedMisses = [];
    private string _kuaishouScannedWorkspace = "";
    private long _kuaishouScannedTick;
    private const int KuaishouWorkspaceFreshMilliseconds = 30_000;
    private readonly Queue<(string? AccountKey, ActivityLogRecord Record)> _pendingActivityLogs = new();
    private int _activityLogFlushScheduled;
    private long _nextActivityLogFlushTick;
    private int _kuaishouLogNotifyPending;
    private long _nextKuaishouLogNotifyTick;
    private readonly Dictionary<string, Task> _managementBrowsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _managementBrowserLifetime = new();
    private readonly object _managementBrowserGate = new();
    private bool _scheduleTickRunning;
    private CancellationTokenSource? _episodeLoadCts;
    private WorkflowInteractionRequest? _currentInteractionRequest;
    private string _activeWeixinAccountId = string.Empty;
    private readonly WeixinSeriesAiSettings? _weixinSeriesAiSettings;
    private string _activeWeixinAccountSessionDirectory = string.Empty;
    private GlobalAccount? _activeGlobalAccount;
    private readonly PublishJobScope _jobScope;
    private PublishJobScope _persistJobScope;
    private Func<bool>? _canStartEmbeddedWeixinWork;
    private Func<string, CancellationToken, Task>? _prepareEmbeddedWeixinSession;
    private Func<int, Task<bool>>? _confirmEmbeddedWeixinQueue;

    public MainWindowViewModel(
        PublishJobStore store,
        PublishAccountStore accountStore,
        GlobalAccountStore globalAccountStore,
        PlatformPublishCoordinator coordinator,
        IWorkflowInteractionService interactionService,
        IWorkService workService,
        IMaterialValidationService materialValidationService,
        IProjectScanner projectScanner,
        IProjectArchiveService projectArchiveService,
        WeixinWorkflowSettingsStore workflowSettingsStore,
        WeixinAutoShelfService autoShelfService,
        WeixinSmartRecutService smartRecutService,
        WeixinManagementSyncService managementSyncService,
        WeixinProofArtifactsService proofArtifactsService,
        WeixinStoryboardRecordingService storyboardRecordingService,
        KuaishouPersonalProjectDataService kuaishouPersonalProjectDataService,
        KuaishouPersonalPreparationService kuaishouPersonalPreparationService,
        DramaTitleImportService dramaTitleImportService,
        KuaishouScheduledShelfService scheduledShelfService,
        KuaishouPersonalUploadService kuaishouUploadService,
        KuaishouPersonalSessionService kuaishouSessionService,
        DramaSourceRouter dramaDownloader,
        YunfanDramaSettingsProvider dramaSettings,
        KuaishouAccountAiStore accountAiStore,
        PublishJobScope jobScope = PublishJobScope.All,
        WeixinSeriesAiSettings? weixinSeriesAiSettings = null)
    {
        _store = store;
        _jobScope = jobScope;
        KsSettleLoginRefresh = new(KsSettleLogins, KuaishouApiSession.ProbeDispatchLoginAsync,
            error => LogKsSettleDispatch($"快手登录检查暂不可用（{error.GetType().Name}），等待下次检查。"),
            (account, edition) => KuaishouAccountEdition.TryGetPlatform(edition, out var platform) &&
                IsKuaishouPublishRunning(account, platform), ProbeAndRepairNicknameAsync);
        _persistJobScope = jobScope == PublishJobScope.Kuaishou ? PublishJobScope.All : jobScope;
        _accountStore = accountStore;
        _globalAccountStore = globalAccountStore;
        _coordinator = coordinator;
        _interactionService = interactionService;
        _workService = workService;
        _materialValidationService = materialValidationService;
        _projectScanner = projectScanner;
        _projectArchiveService = projectArchiveService;
        _workflowSettingsStore = workflowSettingsStore;
        _autoShelfService = autoShelfService;
        _smartRecutService = smartRecutService;
        _managementSyncService = managementSyncService;
        _proofArtifactsService = proofArtifactsService;
        _storyboardRecordingService = storyboardRecordingService;
        _kuaishouPersonalProjectDataService = kuaishouPersonalProjectDataService;
        _kuaishouPersonalPreparationService = kuaishouPersonalPreparationService;
        _dramaTitleImportService=dramaTitleImportService;
        _scheduledShelfService = scheduledShelfService;
        _kuaishouUploadService = kuaishouUploadService;
        _kuaishouSessionService = kuaishouSessionService;
        _dramaDownloader = dramaDownloader;
        _dramaSettings = dramaSettings;
        AccountAiStore = accountAiStore;
        _weixinSeriesAiSettings = weixinSeriesAiSettings;
        Platforms =
        [
            new(PublishPlatform.WeixinChannel, "视频号", "剧集上传、提交与断点恢复"),
            new(PublishPlatform.KuaishouPersonalRevenue, "快手分账 · 个人", "独立个人分账任务通道"),
            new(PublishPlatform.KuaishouEnterpriseRevenue, "快手分账 · 企业", "独立企业分账任务通道"),
        ];
        JobKinds =
        [
            new(PublishJobKind.Series, "剧集上传", "使用项目内剧集配置创建并上传分集"),
            new(PublishJobKind.DirectoryMaterials, "目录批量发表", "每个一级子目录发表一条视频"),
            new(PublishJobKind.SystemHighlight, "系统高光发表", "按剧名选择平台系统高光并发表"),
            new(PublishJobKind.ProjectMaterials, "项目素材发表", "从 material-videos 或 videos 目录发表"),
            new(PublishJobKind.LocalVideos, "本地视频发表", "发表所选目录顶层的视频"),
            new(PublishJobKind.CustomVideos, "自选视频发表", "手工选择一个或多个视频文件"),
        ];
        MaterialJobKinds = JobKinds.Where(item => item.Value != PublishJobKind.Series).ToArray();
        JobStatusChoices =
        [
            new(PublishJobStatus.Pending, "待执行"),
            new(PublishJobStatus.Succeeded, "已完成"),
            new(PublishJobStatus.Failed, "失败"),
            new(PublishJobStatus.Blocked, "已阻止"),
        ];
        _selectedPlatform = Platforms[0];
        _selectedJobKind = JobKinds[0];
        _selectedJobStatusChoice = JobStatusChoices[0];
        AddJobCommand = new AsyncRelayCommand(AddJobAsync, CanAddJob);
        RunSelectedCommand = new AsyncRelayCommand(RunSelectedAsync, CanRunSelected, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        RunRunnableCommand = new AsyncRelayCommand(RunRunnableAsync, CanRunRunnable);
        RetryFailedCommand = new AsyncRelayCommand(RetryFailedAsync, CanRetryFailed);
        OpenLoginCommand = new AsyncRelayCommand(OpenLoginAsync, CanOpenLogin);
        OpenKuaishouLegacyPlatformCommand = new AsyncRelayCommand(
            () => OpenKuaishouManagementPlatformAsync(KuaishouOperatorPortal.Legacy), CanOpenKuaishouPlatform);
        OpenKuaishouNativePlatformCommand = new AsyncRelayCommand(
            () => OpenKuaishouManagementPlatformAsync(KuaishouOperatorPortal.Native), CanOpenKuaishouPlatform);
        RemoveSelectedCommand = new AsyncRelayCommand(RemoveSelectedAsync, () => SelectedJob is not null && !IsBusy);
        StopCommand = new RelayCommand(Stop, CanStopCurrentWork);
        TakeoverInteractionCommand = new RelayCommand(() => ResolveInteraction("manual"), () => CanResolveInteraction("manual"));
        ResumeInteractionCommand = new RelayCommand(() => ResolveInteraction("resume"), () => CanResolveInteraction("resume"));
        SkipCurrentVideoCommand = new RelayCommand(() => ResolveInteraction("skip_video"), () => CanResolveInteraction("skip_video"));
        SkipCurrentProjectCommand = new RelayCommand(() => ResolveInteraction("skip_project"), () => CanResolveInteraction("skip_project"));
        StopInteractionCommand = new RelayCommand(() => ResolveInteraction("stop"), () => CanResolveInteraction("stop"));
        ClearActivityLogsCommand = new RelayCommand(ClearActivityLogs);
        RefreshSelectedEpisodesCommand = new AsyncRelayCommand(() => LoadSelectedProjectEpisodesAsync(SelectedJob));
        OpenSelectedEpisodeDirectoryCommand = new RelayCommand(OpenSelectedEpisodeDirectory, () => SelectedEpisode is not null);
        RunSharedPipelineCommand = new AsyncRelayCommand(RunSharedPipelineAsync, CanRunSharedPipeline, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        ScanWorkspaceCommand = new AsyncRelayCommand(ScanWorkspaceAsync, CanScanWorkspace);
        RefreshArchivedProjectsCommand = new RelayCommand(RefreshArchivedProjects);
        ResetSelectedJobCommand = new AsyncRelayCommand(ResetSelectedJobAsync, () => SelectedJob is not null && !IsBusy);
        SaveWorkflowSettingsCommand = new AsyncRelayCommand(SaveWorkflowSettingsAsync, () => !IsBusy);
        CreateNamedProjectCommand = new AsyncRelayCommand(CreateNamedProjectAsync, CanCreateNamedProject);
        RunCheckedCommand = new AsyncRelayCommand(RunCheckedAsync, CanRunChecked, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        CheckAllVisibleCommand = new AsyncRelayCommand(() => SetVisibleCheckedAsync(_ => true), () => !IsBusy);
        CheckPendingCommand = new AsyncRelayCommand(() => SetVisibleCheckedAsync(row => row.Model.Status is PublishJobStatus.Pending or PublishJobStatus.Failed), () => !IsBusy);
        UncheckAllVisibleCommand = new AsyncRelayCommand(() => SetVisibleCheckedAsync(_ => false), () => !IsBusy);
        ResetCheckedJobsCommand = new AsyncRelayCommand(ResetCheckedJobsAsync, () => !IsBusy);
        RemoveCheckedJobsCommand = new AsyncRelayCommand(RemoveCheckedJobsAsync, () => !IsBusy);
        CheckToCurrentCommand = new AsyncRelayCommand(CheckToCurrentAsync, () => !IsBusy);
        CheckCompletedCommand = new AsyncRelayCommand(() => SetVisibleCheckedAsync(row => row.Model.Status == PublishJobStatus.Succeeded), () => !IsBusy);
        ApplyCheckedStatusCommand = new AsyncRelayCommand(ApplyCheckedStatusAsync, () => !IsBusy);
        AssignCheckedToCurrentAccountCommand = new AsyncRelayCommand(AssignCheckedToCurrentAccountAsync, () => !IsBusy);
        AutoShelfCommand = new AsyncRelayCommand(AutoShelfAsync, () => SelectedJob is not null && !IsBusy);
        SyncCheckedManagementCommand = new AsyncRelayCommand(SyncCheckedManagementAsync, () => !IsBusy);
        _interactionService.RequestChanged += OnInteractionRequestChanged;
        _scheduleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _scheduleTimer.Tick += OnScheduleTimerTick;
        if (jobScope != PublishJobScope.Weixin)
            _scheduleTimer.Start();
        Initialization = LoadAsync();
    }

    public IReadOnlyList<PlatformOptionViewModel> Platforms { get; }
    public Task Initialization { get; }
    public IReadOnlyList<PublishJobKindOptionViewModel> JobKinds { get; }
    public IReadOnlyList<PublishJobKindOptionViewModel> MaterialJobKinds { get; }
    public IReadOnlyList<PublishJobStatusOptionViewModel> JobStatusChoices { get; }
    public ObservableCollection<PublishJobRowViewModel> VisibleJobs { get; } = [];
    public ObservableCollection<PublishAccountItemViewModel> VisibleAccounts { get; } = [];
    public ObservableCollection<string> ActivityLogs { get; } = [];
    public ObservableCollection<ActivityLogRecord> ActivityLogRecords { get; } = [];
    private static readonly AsyncLocal<PublishPlatform?> ActivityLogPlatformScope = new();
    public IReadOnlyList<KuaishouLogProject> KuaishouLogProjects =>
        CurrentKuaishouRunKey() is { } key && _kuaishouLogsByAccount.TryGetValue(key, out var projects)
            ? projects
            : Array.Empty<KuaishouLogProject>();
    public event EventHandler? KuaishouLogProjectsChanged;
    public string? KuaishouLogAccountKey => CurrentKuaishouRunKey();
    private string _activityLogProject = "";
    private static readonly AsyncLocal<string?> ActivityLogProjectScope = new();
    private static readonly AsyncLocal<string?> ActivityLogAccountScope = new();
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    public ObservableCollection<string> FilteredActivityLogs { get; } = [];
    public ObservableCollection<EpisodeRowViewModel> SelectedProjectEpisodes { get; } = [];
    public ObservableCollection<ArchivedProjectRowViewModel> ArchivedProjects { get; } = [];
    public IAsyncRelayCommand AddJobCommand { get; }
    public IAsyncRelayCommand RunSelectedCommand { get; }
    public IAsyncRelayCommand RunRunnableCommand { get; }
    public IAsyncRelayCommand RetryFailedCommand { get; }
    public IAsyncRelayCommand OpenLoginCommand { get; }
    public IAsyncRelayCommand OpenKuaishouLegacyPlatformCommand { get; }
    public IAsyncRelayCommand OpenKuaishouNativePlatformCommand { get; }
    public IAsyncRelayCommand RemoveSelectedCommand { get; }
    public IRelayCommand StopCommand { get; }
    public IRelayCommand TakeoverInteractionCommand { get; }
    public IRelayCommand ResumeInteractionCommand { get; }
    public IRelayCommand SkipCurrentVideoCommand { get; }
    public IRelayCommand SkipCurrentProjectCommand { get; }
    public IRelayCommand StopInteractionCommand { get; }
    public IRelayCommand ClearActivityLogsCommand { get; }
    public IAsyncRelayCommand RefreshSelectedEpisodesCommand { get; }
    public IRelayCommand OpenSelectedEpisodeDirectoryCommand { get; }
    public IAsyncRelayCommand RunSharedPipelineCommand { get; }
    public IAsyncRelayCommand ScanWorkspaceCommand { get; }
    public IRelayCommand RefreshArchivedProjectsCommand { get; }
    public IAsyncRelayCommand ResetSelectedJobCommand { get; }
    public IAsyncRelayCommand SaveWorkflowSettingsCommand { get; }
    public IAsyncRelayCommand CreateNamedProjectCommand { get; }
    public IAsyncRelayCommand RunCheckedCommand { get; }
    public IAsyncRelayCommand CheckAllVisibleCommand { get; }
    public IAsyncRelayCommand CheckPendingCommand { get; }
    public IAsyncRelayCommand UncheckAllVisibleCommand { get; }
    public IAsyncRelayCommand ResetCheckedJobsCommand { get; }
    public IAsyncRelayCommand RemoveCheckedJobsCommand { get; }
    public IAsyncRelayCommand CheckToCurrentCommand { get; }
    public IAsyncRelayCommand CheckCompletedCommand { get; }
    public IAsyncRelayCommand ApplyCheckedStatusCommand { get; }
    public IAsyncRelayCommand AssignCheckedToCurrentAccountCommand { get; }
    public IAsyncRelayCommand AutoShelfCommand { get; }
    public IAsyncRelayCommand SyncCheckedManagementCommand { get; }

    [ObservableProperty]
    private PlatformOptionViewModel _selectedPlatform;

    [ObservableProperty]
    private PublishJobKindOptionViewModel _selectedJobKind;

    [ObservableProperty]
    private PublishJobRowViewModel? _selectedJob;

    [ObservableProperty]
    private EpisodeRowViewModel? _selectedEpisode;

    [ObservableProperty]
    private bool _isEpisodeListLoading;

    [ObservableProperty]
    private string _episodeListSummary = "请选择上方项目查看剧集";

    [ObservableProperty]
    private string _runtimeLogFilterText = string.Empty;

    [ObservableProperty]
    private bool _runtimeLogProblemsOnly;

    [ObservableProperty]
    private string _runtimeLogScope = "全部日志";

    public IReadOnlyList<string> RuntimeLogScopes { get; } = ["全部日志", "视频号剧集", "视频号素材", "快手个人版", "快手企业版", "系统日志"];

    [ObservableProperty]
    private PublishJobStatusOptionViewModel _selectedJobStatusChoice;

    [ObservableProperty]
    private PublishAccountItemViewModel? _selectedAccount;

    [ObservableProperty]
    private string _draftProjectDirectory = string.Empty;

    [ObservableProperty]
    private string _draftConfigPath = string.Empty;

    [ObservableProperty]
    private string _draftAccountName = string.Empty;

    [ObservableProperty]
    private bool _draftDeclareOriginal = true;

    [ObservableProperty]
    private bool _draftHideLocation = true;

    [ObservableProperty]
    private bool _draftAllowDuplicatePublish;

    [ObservableProperty]
    private bool _draftScheduleEnabled;

    [ObservableProperty]
    private string _draftScheduleText = DateTime.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm");

    [ObservableProperty]
    private string _draftDramaTitle = string.Empty;

    [ObservableProperty]
    private int _draftPublishCount = 1;

    [ObservableProperty]
    private string _draftPublishVideoTypes = "混剪,解说,切片";

    [ObservableProperty]
    private bool _draftRegenerateHighlightsAfterPublish;

    [ObservableProperty]
    private string _draftPublishDescription = "热门短剧，精彩内容持续更新。";

    [ObservableProperty]
    private string _draftCustomVideoFilesText = string.Empty;

    [ObservableProperty]
    private string _draftPlatformOptionsJson = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "多平台发布助手已启动，数据与 TikTok 助手完全隔离。";

    [ObservableProperty]
    private string _footerLogText = "多平台发布助手已启动，数据与 TikTok 助手完全隔离。";

    [ObservableProperty]
    private string _otherAccountFooterLogText = "";

    [ObservableProperty]
    private string _activeWeixinAccountName = "请先在左侧选择账号";

    [ObservableProperty]
    private string _dramaSourceStatusText = "正在读取数据链路配置…";

    public bool HasActiveWeixinAccount => !string.IsNullOrWhiteSpace(_activeWeixinAccountId);

    [ObservableProperty] private bool _pipelineDownloadEnabled;
    [ObservableProperty] private bool _pipelineRewriteEnabled = true;
    [ObservableProperty] private bool _pipelinePosterEnabled = true;
    [ObservableProperty] private bool _pipelineTranscodeEnabled = true;
    [ObservableProperty] private bool _pipelineAutoRepairEnabled = true;
    [ObservableProperty] private bool _pipelineAutoFillEnabled = true;
    [ObservableProperty] private bool _pipelineCostReportEnabled = true;
    [ObservableProperty] private bool _pipelineProjectImageEnabled = true;
    [ObservableProperty] private bool _pipelineMaterialValidateEnabled = true;
    [ObservableProperty] private bool _pipelineUploadEpisodesEnabled = true;
    [ObservableProperty] private bool _pipelineForceRerun;
    [ObservableProperty] private bool _pipelineAutoArchiveAfterUpload;
    [ObservableProperty] private bool _pipelinePreferUploadWhenReady = true;

    [ObservableProperty] private string _archiveRootDirectory = string.Empty;
    [ObservableProperty] private ArchivedProjectRowViewModel? _selectedArchivedProject;
    [ObservableProperty] private string _kuaishouTodayUploadText = "";
    [ObservableProperty] private bool _kuaishouArchiveIsPersonal = true;
    [ObservableProperty] private string _kuaishouArchiveRootText = "";
    [ObservableProperty] private string _kuaishouArchiveFilterText = "";
    [ObservableProperty] private bool _kuaishouArchiveAllAccounts;
    public bool UseKuaishouArchiveAccountScope { get; set; }
    [ObservableProperty] private string _workflowFilterText = string.Empty;
    [ObservableProperty] private string _draftNewProjectName = string.Empty;
    [ObservableProperty] private int _autoShelfMaxPages = 10;
    [ObservableProperty] private int _autoShelfMaxRounds = 20;
    [ObservableProperty] private bool _pipelineSmartRecutEnabled;
    [ObservableProperty] private int _smartRecutEpisodeCount;
    [ObservableProperty] private int _smartRecutMinSeconds = 60;
    [ObservableProperty] private int _smartRecutMaxSeconds = 180;
    [ObservableProperty] private bool _pipelineSyncManagementAfterUpload;
    [ObservableProperty] private bool _pipelineGenerateAiProofEnabled;
    [ObservableProperty] private bool _pipelineGenerateTimestampCertificateEnabled;

    public string ArchivedProjectsSummary => $"已归档 {ArchivedProjects.Count} 个项目";

    public string KuaishouArchivedProjectsSummary =>
        string.IsNullOrWhiteSpace(KuaishouArchiveFilterText)
            ? $"已归档 {_kuaishouArchivedRows.Count} 个项目"
            : $"已归档 {ArchivedProjects.Count} / {_kuaishouArchivedRows.Count} 个项目";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _hasInteractionRequest;

    [ObservableProperty]
    private string _interactionTitle = "人工介入";

    [ObservableProperty]
    private string _interactionMessage = string.Empty;

    public string SelectedPlatformCapability =>
        _coordinator.GetAdapter(SelectedPlatform.Value).AvailabilityMessage;

    public string QueueSummary => _activeGlobalAccount is null
        ? $"尚未选择全局账号，当前平台 {VisibleJobs.Count} 条任务"
        : $"当前账号 {_activeGlobalAccount.Name}，当前平台 {VisibleJobs.Count} 条任务，共 {_jobs.Count} 条任务";

    public void SelectPlatform(PublishPlatform platform)
    {
        var option = Platforms.FirstOrDefault(item => item.Value == platform);
        if (option is not null)
            SelectedPlatform = option;
    }

    public void UseWeixinAccount(string? accountId, string? accountName, string? sessionDirectory)
    {
        _activeWeixinAccountId = accountId?.Trim() ?? string.Empty;
        _activeWeixinAccountSessionDirectory = sessionDirectory?.Trim() ?? string.Empty;
        ActiveWeixinAccountName = string.IsNullOrWhiteSpace(accountName)
            ? "请先在左侧选择账号"
            : accountName.Trim();
        if (!string.IsNullOrWhiteSpace(accountName))
            DraftAccountName = accountName.Trim();
        OnPropertyChanged(nameof(HasActiveWeixinAccount));
        AddJobCommand.NotifyCanExecuteChanged();
        ScanWorkspaceCommand.NotifyCanExecuteChanged();
        CreateNamedProjectCommand.NotifyCanExecuteChanged();
    }

    public void UseGlobalAccount(GlobalAccount? account)
    {
        _activeGlobalAccount = account;
        if (_jobScope == PublishJobScope.Weixin)
        {
            ApplyFooterLogs();
            UseWeixinAccount(account?.Id,
                account is null ? null : ChannelsPublisher.Core.Services.WeixinWorkspaceAccounts.DisplayName(account), account?.ProfileDir);
            DraftAccountName = account is null ? "" : ActiveWeixinAccountName;
            RefreshVisibleJobs();
            RefreshVisibleAccounts(account?.Id);
            NotifyCommands();
            return;
        }
        LoadKuaishouDedupOption();
        ApplyFooterLogs();
        UseWeixinAccount(account?.Id, account?.Name, account?.ProfileDir);
        DraftAccountName = account?.Name ?? string.Empty;
        DraftConfigPath = ResolveGlobalConfigPath(account, SelectedPlatform.Value);
        if (IsKuaishouPlatform)
        {
            AlignKuaishouPlatformToAccount();
            ApplyKuaishouWorkspace(account);
            RefreshKuaishouTodayUploadCount();
            _ = EnsureWorkspaceProjectsLoadedAsync();
        }
        else
        {
            RefreshVisibleJobs();
            RefreshKuaishouTodayUploadCount();
        }
        NotifyKuaishouEditionState();
        RefreshKuaishouArchivedProjects();
        NotifyKuaishouLogProjectsChanged();
        RefreshVisibleAccounts(account?.Id);
        OnPropertyChanged(nameof(QueueSummary));
        NotifyCommands();
    }

    public void UseGlobalAccounts(IEnumerable<GlobalAccount> accounts, GlobalAccount? selectedAccount)
    {
        _globalAccounts.Clear();
        _globalAccounts.AddRange(accounts);
        if (_jobScope == PublishJobScope.Kuaishou)
            Interlocked.Increment(ref _ksSettleRosterRevision);
        UseGlobalAccount(selectedAccount);
    }

    internal void BindEmbeddedWeixinWork(Func<bool> canStart, Func<string, CancellationToken, Task> prepareSession,
        Func<int, Task<bool>> confirmQueue)
    {
        _canStartEmbeddedWeixinWork = canStart;
        _prepareEmbeddedWeixinSession = prepareSession;
        _confirmEmbeddedWeixinQueue = confirmQueue;
    }

    internal void UseEmbeddedWeixinAccount(IEnumerable<GlobalAccount> accounts, GlobalAccount? account)
    {
        var accountChanged = !string.Equals(_activeGlobalAccount?.Id, account?.Id, StringComparison.OrdinalIgnoreCase);
        UseGlobalAccounts(accounts, account);
        var workDirectory = account is null ? "" :
            ChannelsPublisher.Core.Services.WeixinWorkspaceAccounts.WorkDirectory(account, _globalAccountStore.Accounts);
        if (accountChanged || account is null || !string.Equals(_savedWeixinWorkDirectory, workDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _savedWeixinWorkDirectory = workDirectory;
            DraftProjectDirectory = workDirectory;
            ArchiveRootDirectory = DraftProjectDirectory;
        }
    }

    public bool SetActiveAccountWorkRootDirectory(string? directory)
    {
        if (_activeGlobalAccount is null)
        {
            StatusMessage = "请先在左侧选择账号。";
            return false;
        }
        if (IsKuaishouPlatform && !HasKuaishouEdition)
        {
            StatusMessage = "请先在快手分账配置中选择账号类型。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            StatusMessage = $"请选择有效的{SelectedPlatform.Name}工作目录。";
            return false;
        }

        var normalized = Path.GetFullPath(directory);
        if (_jobScope == PublishJobScope.Weixin)
        {
            var previous = _activeGlobalAccount.WeixinWorkRootDirectory;
            _activeGlobalAccount.WeixinWorkRootDirectory = normalized;
            try { _globalAccountStore.Update(_activeGlobalAccount); }
            catch (Exception ex)
            {
                _activeGlobalAccount.WeixinWorkRootDirectory = previous;
                StatusMessage = $"保存视频号工作目录失败：{ex.Message}";
                return false;
            }
            _savedWeixinWorkDirectory = DraftProjectDirectory = normalized;
            ArchiveRootDirectory = normalized;
            StatusMessage = $"已保存视频号工作目录：{normalized}";
            ActiveAccountWorkRootDirectoryChanged?.Invoke();
            return true;
        }
        if (SelectedPlatform.Value == PublishPlatform.KuaishouPersonalRevenue)
            _activeGlobalAccount.KuaishouPersonalWorkRootDirectory = normalized;
        else if (SelectedPlatform.Value == PublishPlatform.KuaishouEnterpriseRevenue)
            _activeGlobalAccount.KuaishouEnterpriseWorkRootDirectory = normalized;
        else
            _activeGlobalAccount.WorkRootDirectory = normalized;
        if (string.IsNullOrWhiteSpace(_activeGlobalAccount.WorkRootDirectory))
            _activeGlobalAccount.WorkRootDirectory = normalized;
        _globalAccountStore.Update(_activeGlobalAccount);
        DraftProjectDirectory = normalized;
        StatusMessage = $"已保存账号「{_activeGlobalAccount.Name}」的{SelectedPlatform.Name}工作目录：{normalized}";
        AppendActivityLog(StatusMessage);
        ActiveAccountWorkRootDirectoryChanged?.Invoke();
        if (IsKuaishouPlatform)
            _ = EnsureWorkspaceProjectsLoadedAsync();
        return true;
    }

    public void LoadKuaishouWorkspace()
    {
        ApplyKuaishouWorkspace(_activeGlobalAccount);
        _ = EnsureWorkspaceProjectsLoadedAsync();
    }

    public void EnterKuaishouPage()
    {
        if (!IsKuaishouPlatform)
            SelectPlatform(PublishPlatform.KuaishouPersonalRevenue);
        AlignKuaishouPlatformToAccount();
        NotifyKuaishouEditionState();
        LoadKuaishouWorkspace();
    }

    public bool HasKuaishouEdition =>
        KuaishouAccountEdition.TryGetPlatform(_activeGlobalAccount?.KuaishouAccountEdition, out _);

    public bool ShowKuaishouEditionPrompt => IsKuaishouPlatform && !HasKuaishouEdition;

    public string KuaishouEditionHeading =>
        KuaishouAccountEdition.TryGetPlatform(_activeGlobalAccount?.KuaishouAccountEdition, out var platform)
            ? platform == PublishPlatform.KuaishouEnterpriseRevenue ? "快手分账 · 企业版" : "快手分账 · 个人版"
            : "快手分账";

    public async Task<bool> ConfirmKuaishouEditionChangeAsync(
        GlobalAccount account,
        string edition,
        Func<string, Task<bool>> confirm)
    {
        if (!KuaishouAccountEdition.TryGetPlatform(edition, out var platform))
        {
            StatusMessage = "请选择个人版或企业版。";
            return false;
        }

        if (string.Equals(account.KuaishouAccountEdition, edition, StringComparison.OrdinalIgnoreCase))
            return true;
        if (IsKuaishouPublishRunning(account.Id, PublishPlatform.KuaishouPersonalRevenue) ||
            IsKuaishouPublishRunning(account.Id, PublishPlatform.KuaishouEnterpriseRevenue))
        {
            StatusMessage = $"账号「{account.Name}」的快手队列正在执行，不能修改账号类型。";
            return false;
        }

        var other = KuaishouAccountEdition.Other(platform);
        var otherLabel = KuaishouAccountEdition.Label(other == PublishPlatform.KuaishouEnterpriseRevenue
            ? KuaishouAccountEdition.Enterprise
            : KuaishouAccountEdition.Personal);
        var count = _jobs.Count(job =>
            job.Platform == other &&
            string.Equals(job.AccountId, account.Id, StringComparison.OrdinalIgnoreCase));
        var message = count == 0
            ? $"将把账号「{account.Name}」设为{KuaishouAccountEdition.Label(edition)}。没有需要删除的{otherLabel}任务记录。是否继续？"
            : $"将把账号「{account.Name}」设为{KuaishouAccountEdition.Label(edition)}，并删除 {count} 个{otherLabel}任务记录（不删除文件）。是否继续？";
        return await confirm(message);
    }

    public async Task ApplyKuaishouEditionAsync(GlobalAccount account, string edition)
    {
        if (!KuaishouAccountEdition.TryGetPlatform(edition, out var platform))
            return;
        var canonical = platform == PublishPlatform.KuaishouEnterpriseRevenue
            ? KuaishouAccountEdition.Enterprise
            : KuaishouAccountEdition.Personal;
        account.KuaishouAccountEdition = canonical;
        var tracked = _globalAccounts.FirstOrDefault(item =>
            string.Equals(item.Id, account.Id, StringComparison.OrdinalIgnoreCase));
        if (tracked is not null)
            tracked.KuaishouAccountEdition = canonical;
        _globalAccountStore.Update(tracked ?? account);

        var other = KuaishouAccountEdition.Other(platform);
        var workspace = ResolveKuaishouWorkRoot(account, platform);
        var added = 0;
        if (Directory.Exists(workspace))
        {
            var fullWorkspace = Path.GetFullPath(workspace);
            var existing = KuaishouJobDirectories(platform);
            added = AddKuaishouJobs(
                platform,
                SeedKuaishouProjectsFromOtherEdition(fullWorkspace, platform, existing),
                existing,
                account.Id,
                account.Name);
            IReadOnlyList<string> directories;
            try
            {
                directories = await Task.Run(() => KuaishouWorkspaceProjects.List(fullWorkspace));
            }
            catch (Exception ex)
            {
                directories = [];
                AppendActivityLog($"扫描工作目录失败：{ex.Message}");
            }

            added += AddKuaishouJobs(
                platform,
                directories.Select(directory => (directory, Path.GetFileName(directory))),
                existing,
                account.Id,
                account.Name);
        }

        var removedJobs = _jobs.Where(job =>
            job.Platform == other &&
            string.Equals(job.AccountId, account.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var job in removedJobs)
        {
            _jobs.Remove(job);
            _jobRowCache.Remove(job.Id);
        }

        await PersistAsync();
        var viewing = IsKuaishouPlatform &&
                      string.Equals(_activeGlobalAccount?.Id, account.Id, StringComparison.OrdinalIgnoreCase);
        if (viewing)
        {
            KuaishouArchiveIsPersonal = platform != PublishPlatform.KuaishouEnterpriseRevenue;
            if (SelectedPlatform.Value != platform)
                SelectPlatform(platform);
            ApplyKuaishouWorkspace(account);
            RefreshVisibleJobs();
            RefreshKuaishouTodayUploadCount();
        }

        NotifyKuaishouEditionState();
        StatusMessage = removedJobs.Length == 0
            ? $"已将账号「{account.Name}」设为{KuaishouAccountEdition.Label(canonical)}，新增 {added} 个任务。"
            : $"已将账号「{account.Name}」设为{KuaishouAccountEdition.Label(canonical)}，新增 {added} 个任务，删除 {removedJobs.Length} 个另一版本任务记录。";
        AppendActivityLog(StatusMessage);
    }

    private void AlignKuaishouPlatformToAccount()
    {
        if (!TryGetActiveKuaishouPlatform(out var platform))
            return;
        KuaishouArchiveIsPersonal = platform != PublishPlatform.KuaishouEnterpriseRevenue;
        if (SelectedPlatform.Value != platform)
            SelectPlatform(platform);
    }

    private bool TryGetActiveKuaishouPlatform(out PublishPlatform platform) =>
        KuaishouAccountEdition.TryGetPlatform(_activeGlobalAccount?.KuaishouAccountEdition, out platform);

    private bool AllowsKuaishouWork() => !IsKuaishouPlatform || HasKuaishouEdition;

    private void NotifyKuaishouEditionState()
    {
        OnPropertyChanged(nameof(HasKuaishouEdition));
        OnPropertyChanged(nameof(ShowKuaishouEditionPrompt));
        OnPropertyChanged(nameof(KuaishouEditionHeading));
        NotifyCommands();
    }

    private void ApplyKuaishouWorkspace(GlobalAccount? account)
    {
        var workspace = ResolveKuaishouWorkRoot(account);
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            return;
        DraftProjectDirectory = Path.GetFullPath(workspace);
    }

    private string ResolveKuaishouWorkRoot(GlobalAccount? account) =>
        ResolveKuaishouWorkRoot(account, SelectedPlatform.Value);

    private static string ResolveKuaishouWorkRoot(GlobalAccount? account, PublishPlatform platform) =>
        KuaishouAccountDirectories.WorkRoot(account, platform);

    private async Task EnsureWorkspaceProjectsLoadedAsync()
    {
        var generation = Interlocked.Increment(ref _workspaceLoadGeneration);
        if (!IsKuaishouPlatform || _activeGlobalAccount is null)
            return;
        if (!HasKuaishouEdition)
        {
            RefreshVisibleJobs();
            StatusMessage = "请先在快手分账配置中选择账号类型。";
            return;
        }
        // 个人版和企业版各自记住工作目录。没单独配过的版本仍沿用原来的工作目录。
        var workspace = ResolveKuaishouWorkRoot(_activeGlobalAccount);
        if (!IsWorkspaceLoadCurrent(generation))
            return;
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            DraftProjectDirectory = string.Empty;
            RefreshVisibleJobs();
            return;
        }

        var fullWorkspace = Path.GetFullPath(workspace);
        DraftProjectDirectory = fullWorkspace;
        ArchiveRootDirectory = fullWorkspace;
        BeginKuaishouListing();
        try
        {
            RefreshVisibleJobs();
            if (!CanScanWorkspace() || !IsWorkspaceLoadCurrent(generation))
                return;
            if (IsKuaishouWorkspaceFresh(fullWorkspace))
            {
                await AdoptFreshKuaishouWorkspaceAsync(fullWorkspace, generation);
                return;
            }

            ArchiveRootDirectory = fullWorkspace;
            await ScanKuaishouWorkspaceAsync(fullWorkspace, SelectedPlatform.Value, CancellationToken.None, generation);
        }
        catch (OperationCanceledException)
        {
            if (!IsWorkspaceLoadCurrent(generation))
                return;
            StatusMessage = "扫描工作目录已停止。";
            AppendActivityLog(StatusMessage);
        }
        catch (Exception ex)
        {
            if (!IsWorkspaceLoadCurrent(generation))
                return;
            StatusMessage = $"扫描工作目录失败：{ex.Message}";
            AppendActivityLog(StatusMessage);
        }
        finally
        {
            EndKuaishouListing();
        }
    }

    private bool IsWorkspaceLoadCurrent(int generation) =>
        generation == 0 || generation == Volatile.Read(ref _workspaceLoadGeneration);

    private bool IsKuaishouWorkspaceFresh(string workspace) =>
        string.Equals(_kuaishouScannedWorkspace, workspace, StringComparison.OrdinalIgnoreCase) &&
        Environment.TickCount64 - _kuaishouScannedTick < KuaishouWorkspaceFreshMilliseconds;

    private void BeginKuaishouListing() => _kuaishouListingDepth++;

    private void EndKuaishouListing()
    {
        if (_kuaishouListingDepth > 0)
            _kuaishouListingDepth--;
        if (_kuaishouListingDepth == 0)
            ScheduleKuaishouListedVerification();
    }

    private async Task AdoptFreshKuaishouWorkspaceAsync(string workspace, int generation)
    {
        var platform = SelectedPlatform.Value;
        var existing = KuaishouJobDirectories(platform);
        var added = AddKuaishouJobs(platform, SeedKuaishouProjectsFromOtherEdition(workspace, platform, existing), existing);
        if (!IsWorkspaceLoadCurrent(generation))
            return;
        if (added > 0)
            await PersistAsync();
        if (!IsWorkspaceLoadCurrent(generation))
            return;
        RefreshVisibleJobs();
        if (added > 0)
            RefreshKuaishouTodayUploadCount();
    }

    private HashSet<string> KuaishouJobDirectories(PublishPlatform platform)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in _jobs.ToArray())
        {
            if (job.Platform != platform || job.Kind != PublishJobKind.Series || string.IsNullOrWhiteSpace(job.ProjectDirectory))
                continue;
            try
            {
                directories.Add(Path.GetFullPath(job.ProjectDirectory));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
            }
        }

        return directories;
    }

    public DramaSourceConfigurationStatus GetDramaSourceConfigurationStatus()
    {
        var status = DramaSourceConfigurationValidator.Check(_dramaSettings.LoadClientSettings());
        DramaSourceStatusText = status.Message;
        return status;
    }

    public void RefreshDramaSourceStatus() => GetDramaSourceConfigurationStatus();

    private PublishJobKind SelectedJobKindValue => SelectedJobKind?.Value ?? PublishJobKind.Series;

    public bool IsSystemHighlightKind => SelectedJobKindValue == PublishJobKind.SystemHighlight;
    public bool IsWeixinPlatform => SelectedPlatform.Value == PublishPlatform.WeixinChannel;
    public bool IsKuaishouPersonalPlatform => SelectedPlatform.Value == PublishPlatform.KuaishouPersonalRevenue;
    public bool IsKuaishouPlatform => SelectedPlatform.Value is
        PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue;
    public bool IsCustomVideoKind => SelectedJobKindValue == PublishJobKind.CustomVideos;
    public bool IsStandardMaterialKind => SelectedJobKindValue is
        PublishJobKind.ProjectMaterials or PublishJobKind.LocalVideos or PublishJobKind.CustomVideos;

    private bool _materialWorkflowActive;

    public void ActivateSeriesWorkflow()
    {
        if (!_materialWorkflowActive && SelectedJobKindValue == PublishJobKind.Series)
            return;
        _materialWorkflowActive = false;
        SelectedJobKind = JobKinds.First(item => item.Value == PublishJobKind.Series);
        RefreshVisibleJobs();
    }

    public void ActivateMaterialWorkflow()
    {
        _materialWorkflowActive = true;
        // A ComboBox can briefly write null while Avalonia swaps TabControl content.
        // Normalize it before reading the selection so opening this tab cannot terminate the app.
        if (SelectedJobKind is null || SelectedJobKindValue == PublishJobKind.Series)
            SelectedJobKind = MaterialJobKinds[0];
        RefreshVisibleJobs();
    }

    public void SelectMaterialJobKind(PublishJobKind kind)
    {
        var option = MaterialJobKinds.FirstOrDefault(item => item.Value == kind);
        if (option is not null) SelectedJobKind = option;
    }

    public void ActivateRuntimeLogView() => RefreshFilteredActivityLogs();

    partial void OnSelectedPlatformChanged(PlatformOptionViewModel value)
    {
        LoadKuaishouDedupOption();
        RefreshVisibleJobs();
        DraftAccountName = _activeGlobalAccount?.Name ?? string.Empty;
        DraftConfigPath = ResolveGlobalConfigPath(_activeGlobalAccount, value.Value);
        RefreshVisibleAccounts(_activeGlobalAccount?.Id);
        OnPropertyChanged(nameof(SelectedPlatformCapability));
        OnPropertyChanged(nameof(IsWeixinPlatform));
        OnPropertyChanged(nameof(IsKuaishouPersonalPlatform));
        OnPropertyChanged(nameof(IsKuaishouPlatform));
        NotifyKuaishouEditionState();
        RefreshKuaishouTodayUploadCount();
        NotifyCommands();
    }

    public void RememberKuaishouConfigPath(string accountId, PublishPlatform platform, string path)
    {
        var account = _globalAccounts.FirstOrDefault(item =>
            string.Equals(item.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (account is null) return;
        var fullPath = Path.GetFullPath(path);
        account.KuaishouPersonalConfigPath = fullPath;
        account.KuaishouEnterpriseConfigPath = fullPath;
        if (string.IsNullOrWhiteSpace(account.KuaishouPersonalAccount))
            account.KuaishouPersonalAccount = account.Name;
        if (string.IsNullOrWhiteSpace(account.KuaishouEnterpriseAccount))
            account.KuaishouEnterpriseAccount = account.Name;
        _globalAccountStore.Update(account);
        StatusMessage = $"快手分账配置已保存到账号「{account.Name}」。";
        RefreshKuaishouSidebarUploadCounts();
        if (!IsKuaishouPlatform || SelectedPlatform.Value != platform ||
            !string.Equals(_activeGlobalAccount?.Id, accountId, StringComparison.OrdinalIgnoreCase))
            return;
        if (!string.Equals(DraftProjectDirectory, ResolveKuaishouWorkRoot(account, platform), StringComparison.OrdinalIgnoreCase))
        {
            _ = EnsureWorkspaceProjectsLoadedAsync();
            ActiveAccountWorkRootDirectoryChanged?.Invoke();
        }
        RefreshKuaishouArchivedProjects();
        RefreshKuaishouTodayUploadCount();
    }

    public async Task UpdateSelectedAccountConfigPathAsync(string configPath)
    {
        if (_activeGlobalAccount is null) throw new InvalidOperationException("请先在左侧选择全局账号。");
        var path = Path.GetFullPath(configPath);
        if (SelectedPlatform.Value is not (PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue))
            throw new InvalidOperationException("当前平台不使用独立配置文件。");
        _activeGlobalAccount.KuaishouPersonalConfigPath = path;
        _activeGlobalAccount.KuaishouEnterpriseConfigPath = path;
        if (string.IsNullOrWhiteSpace(_activeGlobalAccount.KuaishouPersonalAccount))
            _activeGlobalAccount.KuaishouPersonalAccount = _activeGlobalAccount.Name;
        if (string.IsNullOrWhiteSpace(_activeGlobalAccount.KuaishouEnterpriseAccount))
            _activeGlobalAccount.KuaishouEnterpriseAccount = _activeGlobalAccount.Name;
        _globalAccountStore.Update(_activeGlobalAccount);
        DraftConfigPath = path;
        RefreshVisibleAccounts(_activeGlobalAccount.Id);
        StatusMessage = $"快手分账配置已保存到全局账号「{_activeGlobalAccount.Name}」：{path}";
        await Task.CompletedTask;
    }

    partial void OnSelectedJobChanged(PublishJobRowViewModel? value)
    {
        NotifyCommands();
        _ = LoadSelectedProjectEpisodesAsync(value);
    }
    partial void OnSelectedEpisodeChanged(EpisodeRowViewModel? value) => OpenSelectedEpisodeDirectoryCommand.NotifyCanExecuteChanged();
    partial void OnRuntimeLogFilterTextChanged(string value) => RefreshFilteredActivityLogs();
    partial void OnRuntimeLogProblemsOnlyChanged(bool value) => RefreshFilteredActivityLogs();
    partial void OnRuntimeLogScopeChanged(string value) => RefreshFilteredActivityLogs();
    partial void OnWorkflowFilterTextChanged(string value) => RefreshVisibleJobs(SelectedJob?.Id);
    partial void OnSelectedAccountChanged(PublishAccountItemViewModel? value)
    {
        if (value is not null)
        {
            DraftAccountName = value.Model.Name;
            DraftConfigPath = value.Model.BaseConfigPath;
        }
        NotifyCommands();
    }
    partial void OnSelectedJobKindChanged(PublishJobKindOptionViewModel value)
    {
        OnPropertyChanged(nameof(IsSystemHighlightKind));
        OnPropertyChanged(nameof(IsCustomVideoKind));
        OnPropertyChanged(nameof(IsStandardMaterialKind));
        AddJobCommand.NotifyCanExecuteChanged();
    }
    partial void OnDraftProjectDirectoryChanged(string value)
    {
        AddJobCommand.NotifyCanExecuteChanged();
        RunSharedPipelineCommand.NotifyCanExecuteChanged();
        ScanWorkspaceCommand.NotifyCanExecuteChanged();
        CreateNamedProjectCommand.NotifyCanExecuteChanged();
    }
    partial void OnDraftDramaTitleChanged(string value) => AddJobCommand.NotifyCanExecuteChanged();
    partial void OnDraftScheduleEnabledChanged(bool value) => AddJobCommand.NotifyCanExecuteChanged();
    partial void OnDraftScheduleTextChanged(string value) => AddJobCommand.NotifyCanExecuteChanged();
    partial void OnDraftCustomVideoFilesTextChanged(string value) => AddJobCommand.NotifyCanExecuteChanged();
    partial void OnDraftNewProjectNameChanged(string value) => CreateNamedProjectCommand.NotifyCanExecuteChanged();
    partial void OnPipelineDownloadEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineSmartRecutEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineRewriteEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelinePosterEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineTranscodeEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineAutoRepairEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineAutoFillEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineCostReportEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineProjectImageEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineGenerateAiProofEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineGenerateTimestampCertificateEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineMaterialValidateEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineUploadEpisodesEnabledChanged(bool value) => OnWorkflowStepChanged();
    partial void OnPipelineForceRerunChanged(bool value) => RememberWorkflowSteps();
    partial void OnPipelineAutoArchiveAfterUploadChanged(bool value) => RememberWorkflowSteps();

    private async Task LoadAsync()
    {
        try
        {
            if (_jobScope != PublishJobScope.Weixin)
            {
                _globalAccountStore.Load();
                _ksSettleRosterLoaded = true;
            }
            _globalAccounts.Clear();
            _globalAccounts.AddRange(_globalAccountStore.Accounts);
            var loadJobs = _store.LoadAsync(_persistJobScope);
            var loadAccounts = _jobScope == PublishJobScope.Weixin
                ? Task.FromResult<IReadOnlyList<PublishAccount>>([])
                : _accountStore.LoadAsync();
            var loadWorkflowSettings = _workflowSettingsStore.LoadAsync();
            await Task.WhenAll(loadJobs, loadAccounts, loadWorkflowSettings);
            _jobs.AddRange(await loadJobs);
            var recoveredSteps = 0;
            var recoveredRemuxFailures = 0;
            foreach (var job in _jobs)
            {
                EnsureStepStates(job);
                if (_jobScope != PublishJobScope.Kuaishou && WeixinPublishQueueSteps.RecoverRetiredRemuxFailure(job))
                    recoveredRemuxFailures++;
                foreach (var step in WeixinPublishQueueSteps.ActiveStates(job).Where(step => step.Status == PublishJobStepStatus.Running))
                {
                    step.Status = PublishJobStepStatus.Pending;
                    step.Message = "上次运行意外中断，已恢复为待执行";
                    step.UpdatedAt = DateTimeOffset.Now;
                    recoveredSteps++;
                }
            }
            var legacyAccounts = await loadAccounts;
            await MigrateLegacyPlatformAccountsAsync(legacyAccounts);
            ApplyWorkflowSettings(await loadWorkflowSettings);
            var recovered = PublishSchedulePolicy.RecoverInterrupted(_jobs);
            var restoredChecks = 0;
            var restoredAt = DateTimeOffset.Now;
            foreach (var job in _jobs)
            {
                if (job.Platform is not (PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
                    || job.IsChecked)
                    continue;
                if (!KuaishouDispatchSelection.ShouldStayChecked(job, alreadyChecked: false, restoredAt))
                    continue;
                job.IsChecked = true;
                restoredChecks++;
            }
            if (recovered > 0 || recoveredSteps > 0 || recoveredRemuxFailures > 0 || restoredChecks > 0)
            {
                await PersistAsync();
                if (restoredChecks > 0)
                    StatusMessage = $"已勾选今日分发和今日执行的 {restoredChecks} 部剧。";
                else if (recoveredRemuxFailures > 0)
                    StatusMessage = $"已恢复 {recovered + recoveredRemuxFailures} 条任务、{recoveredSteps} 个中断步骤（含 {recoveredRemuxFailures} 条旧重封装失败任务）。";
                else
                    StatusMessage = $"已恢复 {recovered} 条任务、{recoveredSteps} 个中断步骤。";
            }
            if (_jobScope == PublishJobScope.Kuaishou)
            {
                // Global legacy accounts and jobs are migrated before either embedded workspace opens.
                _jobs.RemoveAll(job => job.Platform is not (PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue));
                _persistJobScope = _jobScope;
            }
            RefreshVisibleJobs();
            RefreshVisibleAccounts(_activeGlobalAccount?.Id);
            RefreshDramaSourceStatus();
        }
        catch (Exception ex)
        {
            StatusMessage = $"读取独立任务队列失败：{ex.Message}";
            if (_jobScope != PublishJobScope.All)
                throw;
        }
    }

    private bool CanAddJob() =>
        AllowsKuaishouWork() &&
        !IsBusy &&
        _activeGlobalAccount is not null &&
        HasValidDraftSource() &&
        (SelectedJobKindValue != PublishJobKind.SystemHighlight || !string.IsNullOrWhiteSpace(DraftDramaTitle)) &&
        (!DraftScheduleEnabled || PublishSchedulePolicy.TryParseLocal(DraftScheduleText, out _));

    private bool HasValidDraftSource()
    {
        if (SelectedJobKindValue != PublishJobKind.CustomVideos)
            return Directory.Exists(DraftProjectDirectory);

        return ParseCustomVideoFiles().Any(File.Exists);
    }

    private async Task AddJobAsync()
    {
        var customVideoFiles = ParseCustomVideoFiles().Where(File.Exists).Select(Path.GetFullPath).ToList();
        var directory = Directory.Exists(DraftProjectDirectory)
            ? Path.GetFullPath(DraftProjectDirectory)
            : Path.GetDirectoryName(customVideoFiles.First())!;
        var adapter = _coordinator.GetAdapter(SelectedPlatform.Value);
        DateTimeOffset? scheduledAt = null;
        if (DraftScheduleEnabled)
        {
            if (!PublishSchedulePolicy.TryParseLocal(DraftScheduleText, out var parsedSchedule))
            {
                StatusMessage = "定时时间格式无效，请使用 yyyy-MM-dd HH:mm。";
                return;
            }

            scheduledAt = parsedSchedule;
        }

        var job = new PublishJob
        {
            Platform = SelectedPlatform.Value,
            Kind = SelectedJobKindValue,
            ProjectName = SelectedJobKindValue == PublishJobKind.SystemHighlight
                ? DraftDramaTitle.Trim()
                : Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            ProjectDirectory = directory,
            ConfigPath = ResolveGlobalConfigPath(_activeGlobalAccount, SelectedPlatform.Value),
            AccountId = _activeGlobalAccount!.Id,
            AccountName = _jobScope == PublishJobScope.Weixin ? ActiveWeixinAccountName : _activeGlobalAccount.Name,
            AccountSessionDirectory = SelectedPlatform.Value == PublishPlatform.WeixinChannel
                ? _activeGlobalAccount.ProfileDir
                : string.Empty,
            DeclareOriginal = DraftDeclareOriginal,
            HideLocation = DraftHideLocation,
            AllowDuplicatePublish = DraftAllowDuplicatePublish,
            DramaTitle = DraftDramaTitle.Trim(),
            PublishCount = Math.Clamp(DraftPublishCount, 1, 100),
            PublishVideoTypes = DraftPublishVideoTypes.Trim(),
            RegenerateHighlightsAfterPublish = DraftRegenerateHighlightsAfterPublish,
            PublishDescription = DraftPublishDescription.Trim(),
            CustomVideoFiles = customVideoFiles,
            PlatformOptionsJson = DraftPlatformOptionsJson,
            ScheduledAt = scheduledAt,
            Status = adapter.IsAvailable ? PublishJobStatus.Pending : PublishJobStatus.Blocked,
            StatusMessage = adapter.IsAvailable
                ? scheduledAt is null ? "等待执行" : $"计划于 {scheduledAt:yyyy-MM-dd HH:mm} 执行"
                : adapter.AvailabilityMessage,
        };
        KuaishouDownloadCheck.Initialize(job);
        EnsureStepStates(job);
        _jobs.Add(job);
        await PersistAsync();
        RefreshVisibleJobs(job.Id);
        StatusMessage = $"已加入{job.Platform.DisplayName()}任务：{job.ProjectName}";
        AppendActivityLog(StatusMessage);
    }

    private IReadOnlyList<string> ParseCustomVideoFiles() =>
        (DraftCustomVideoFilesText ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private bool CanCreateNamedProject() =>
        !IsBusy && HasActiveWeixinAccount && Directory.Exists(DraftProjectDirectory) &&
        IsValidProjectDirectoryName(DraftNewProjectName);

    private async Task CreateNamedProjectAsync()
    {
        var directory = Path.Combine(Path.GetFullPath(DraftProjectDirectory), DraftNewProjectName.Trim());
        Directory.CreateDirectory(directory);
        var added = await AddImportedProjectJobsAsync([directory], platform: SelectedPlatform.Value);
        StatusMessage = added > 0
            ? $"已按剧名创建项目：{DraftNewProjectName.Trim()}"
            : $"项目已存在于队列：{DraftNewProjectName.Trim()}";
        AppendActivityLog(StatusMessage);
        DraftNewProjectName = string.Empty;
    }

    private static void EnsureStepStates(PublishJob job)
    {
        job.StepStates ??= new Dictionary<string, PublishJobStepState>(StringComparer.OrdinalIgnoreCase);
        if (IsStoryboardJob(job))
            job.StepStates.TryAdd(WeixinStoryboardRecordingService.StepKey, new PublishJobStepState
            { Key = WeixinStoryboardRecordingService.StepKey, Label = WeixinStoryboardRecordingService.StepLabel });
        if (job.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
            job.StepStates.TryAdd(KuaishouVideoDedup.Step, new PublishJobStepState
                { Key = KuaishouVideoDedup.Step, Label = KuaishouVideoDedup.Label });
        foreach (var (key, label) in WorkflowStepDefinitions)
        {
            if (job.StepStates.ContainsKey(key)) continue;
            job.StepStates[key] = new PublishJobStepState { Key = key, Label = label };
        }
    }

    public async Task<int> ImportLocalProjectDirectoriesAsync(IEnumerable<string> directories)
    {
        if (_activeGlobalAccount is null)
        {
            StatusMessage = "请先在左侧选择账号。";
            return 0;
        }
        if (!AllowsKuaishouWork())
        {
            StatusMessage = "请先在快手分账配置中选择账号类型。";
            return 0;
        }
        var added = await AddImportedProjectJobsAsync(directories, platform: SelectedPlatform.Value);
        StatusMessage = $"导入{SelectedPlatform.Name}本地项目完成：新增 {added} 个任务。";
        AppendActivityLog(StatusMessage);
        return added;
    }

    public IReadOnlyList<KuaishouLocalDramaCandidate> ListKuaishouLocalImportCandidates()
    {
        if (!Directory.Exists(DraftProjectDirectory))
            return [];
        return KuaishouLocalDramaImportService.ListCandidates(DraftProjectDirectory);
    }

    public async Task<int> ImportKuaishouLocalDramasAsync(IEnumerable<string> directories)
    {
        if (_activeGlobalAccount is null)
        {
            StatusMessage = "请先在左侧选择账号。";
            return 0;
        }

        var imported = new List<string>();
        var failed = new List<string>();
        var (minimum, maximum) = OverLimitEpisodePolicy.ResolveEpisodeBounds();
        await Task.Run(() =>
        {
            foreach (var directory in directories)
            {
                try
                {
                    var projectDirectory = KuaishouLocalDramaImportService.Bootstrap(directory,
                        count => UploadTitleImportService.ResolveEpisodeLimitError(count, minimum, maximum)).ProjectDirectory;
                    KuaishouWorkspaceProjects.Invalidate(projectDirectory);
                    imported.Add(projectDirectory);
                }
                catch (Exception ex)
                {
                    failed.Add($"{Path.GetFileName(directory)}：{ex.Message}");
                }
            }
        });
        var added = await AddImportedProjectJobsAsync(imported, platform: SelectedPlatform.Value);
        StatusMessage = $"导入本地短剧完成：成功 {imported.Count} 个，新增 {added} 个，失败 {failed.Count} 个。";
        AppendActivityLog(StatusMessage);
        foreach (var message in failed.Take(20))
            AppendActivityLog($"导入失败：{message}");
        return imported.Count;
    }

    public Task<int> ImportVideoChannelProjectDirectoriesAsync(TikTokQueueImportRequest request) =>
        ImportDownloadedProjectsAsync(request);

    public async Task<int> ImportDownloadedProjectsAsync(TikTokQueueImportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var account = _globalAccounts.FirstOrDefault(item =>
            string.Equals(item.Id, request.Target.AccountProfileId, StringComparison.OrdinalIgnoreCase));
        var platformLabel = string.IsNullOrWhiteSpace(request.Target.PlatformLabel)
            ? "队列"
            : request.Target.PlatformLabel;
        if (account is null)
        {
            StatusMessage = $"{platformLabel}队列导入失败：账号「{request.Target.AccountProfileName}」已不存在。";
            AppendActivityLog(StatusMessage);
            return 0;
        }

        if (!TryResolveImportPlatform(request.Target.PlatformKey, account, out var platform, out var resolveError))
        {
            StatusMessage = resolveError;
            AppendActivityLog(StatusMessage);
            return 0;
        }
        platformLabel = string.IsNullOrWhiteSpace(request.Target.PlatformLabel)
            ? platform.DisplayName()
            : request.Target.PlatformLabel;

        var kuaishou = platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue;
        var newJobs = kuaishou ? new List<PublishJob>() : null;
        var added = await AddImportedProjectJobsAsync(
            request.ProjectDirs,
            account.Id,
            account.Name,
            account.ProfileDir,
            platform,
            ResolveGlobalConfigPath(account, platform),
            batchJobs: newJobs, checkNewJobs: kuaishou);
        if (kuaishou && added == 0 && !request.ProjectDirs.Any(Directory.Exists))
        {
            StatusMessage = $"账号「{account.Name}」没有可入队的项目目录。";
            AppendActivityLog(StatusMessage);
            return 0;
        }
        var message = newJobs is null
            ? $"已加入「{account.Name}」的{platformLabel}队列：新增 {added} 个任务，工作目录 {request.Target.WorkspaceRoot}"
            : await AppendImportedKuaishouProjectsAsync(account.Id, account.Name, platform, newJobs);
        StatusMessage = message;
        AppendActivityLog(message);
        if (kuaishou)
            request.ReportOutcome?.Invoke(added, message);
        return added;
    }

    private static bool TryResolveImportPlatform(
        string platformKey,
        GlobalAccount account,
        out PublishPlatform platform,
        out string error)
    {
        error = "";
        if (platformKey == DramaQueuePlatforms.Kuaishou)
        {
            if (KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out platform))
                return true;
            platform = default;
            error = $"「{account.Name}」还没有选择快手分账账号类型。";
            return false;
        }

        platform = platformKey switch
        {
            DramaQueuePlatforms.KuaishouPersonal => PublishPlatform.KuaishouPersonalRevenue,
            DramaQueuePlatforms.KuaishouEnterprise => PublishPlatform.KuaishouEnterpriseRevenue,
            _ => PublishPlatform.WeixinChannel,
        };
        if (platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue &&
            KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var edition) &&
            edition != platform)
        {
            error = $"「{account.Name}」是{KuaishouAccountEdition.Label(account.KuaishouAccountEdition)}，不能导入到另一版本。";
            return false;
        }
        if (platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue &&
            !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out _))
        {
            error = $"「{account.Name}」还没有选择快手分账账号类型。";
            return false;
        }
        return true;
    }

    public async Task<string> ImportDramaTitlesAsync(string titlesText)
    {
        if(_activeGlobalAccount is null){StatusMessage="请先在左侧选择账号。";return StatusMessage;}
        if(!AllowsKuaishouWork()){StatusMessage="请先在快手分账配置中选择账号类型。";return StatusMessage;}
        if(!Directory.Exists(DraftProjectDirectory)){StatusMessage="请先选择有效的工作目录。";return StatusMessage;}
        var sourceStatus=GetDramaSourceConfigurationStatus();
        if(!sourceStatus.IsConfigured){StatusMessage=sourceStatus.Message;AppendActivityLog(StatusMessage);return StatusMessage;}
        if(IsBusy){StatusMessage="当前已有任务正在执行，请稍后再上传短剧。";return StatusMessage;}
        var resultMessage=string.Empty;
        await RunBusyAsync(async cancellationToken=>
        {
            try
            {
                StatusMessage="正在按剧名精确搜索并创建短剧项目…";AppendActivityLog(StatusMessage);
                var outcome = await _dramaTitleImportService.ImportAsync(DraftProjectDirectory, titlesText,
                    AppendActivityLog, cancellationToken, usePlatformEpisodeLimits: IsKuaishouPlatform);
                var added=await AddImportedProjectJobsAsync(outcome.ProjectDirectories, platform: SelectedPlatform.Value);
                var existing=outcome.ProjectDirectories.Count-added;
                StatusMessage=$"上传短剧完成：请求 {outcome.RequestedCount} 个，新增 {added} 个，已存在 {existing} 个，失败 {outcome.Failures.Count} 个。";
                if(outcome.Failures.Count>0)
                    StatusMessage += Environment.NewLine + string.Join(Environment.NewLine,
                        outcome.Failures.Take(3).Select(failure=>$"{failure.Title}：{failure.Reason}"));
                resultMessage=StatusMessage;
                AppendActivityLog(StatusMessage);
                foreach(var failure in outcome.Failures.Take(20))AppendActivityLog($"[{failure.Title}] {failure.Reason}");
            }
            catch(OperationCanceledException){StatusMessage="上传短剧已停止。";resultMessage=StatusMessage;AppendActivityLog(StatusMessage);}
            catch(Exception ex){StatusMessage="上传短剧失败："+ex.Message;resultMessage=StatusMessage;AppendActivityLog(StatusMessage);}
        });
        return string.IsNullOrWhiteSpace(resultMessage) ? StatusMessage : resultMessage;
    }

    private async Task<int> AddImportedProjectJobsAsync(
        IEnumerable<string> directories,
        string? targetAccountId = null,
        string? targetAccountName = null,
        string? targetSessionDirectory = null,
        PublishPlatform? platform = null,
        string? configPath = null,
        List<PublishJob>? batchJobs = null,
        bool checkNewJobs = false)
    {
        var effectivePlatform = platform ?? PublishPlatform.WeixinChannel;
        var effectiveAccountId = string.IsNullOrWhiteSpace(targetAccountId) ? _activeWeixinAccountId : targetAccountId;
        var existing = _jobs
            .Where(job => job.Platform == effectivePlatform && job.Kind == PublishJobKind.Series)
            .Where(job => string.Equals(job.AccountId, effectiveAccountId, StringComparison.OrdinalIgnoreCase))
            .Where(job => !string.IsNullOrWhiteSpace(job.ProjectDirectory))
            .Select(job => Path.TrimEndingDirectorySeparator(Path.GetFullPath(job.ProjectDirectory)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var rawDirectory in directories)
        {
            if (string.IsNullOrWhiteSpace(rawDirectory) || !Directory.Exists(rawDirectory)) continue;
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDirectory));
            if (!existing.Add(directory)) continue;
            var job = new PublishJob
            {
                Platform = effectivePlatform,
                Kind = PublishJobKind.Series,
                ProjectName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                ProjectDirectory = directory,
                ConfigPath = effectivePlatform == PublishPlatform.WeixinChannel
                    ? ResolveScannedWeixinConfig(directory)
                    : string.IsNullOrWhiteSpace(configPath)
                        ? ResolveGlobalConfigPath(_activeGlobalAccount, effectivePlatform)
                        : configPath,
                AccountId = effectiveAccountId,
                AccountName = string.IsNullOrWhiteSpace(targetAccountName) ? ActiveWeixinAccountName : targetAccountName,
                AccountSessionDirectory = effectivePlatform == PublishPlatform.WeixinChannel
                    ? string.IsNullOrWhiteSpace(targetSessionDirectory) ? _activeWeixinAccountSessionDirectory : targetSessionDirectory
                    : string.Empty,
                Status = PublishJobStatus.Pending,
                IsChecked = checkNewJobs,
                StatusMessage = batchJobs is null ? "本地导入，等待执行" : "按剧名入队，等待执行",
            };
            KuaishouDownloadCheck.Initialize(job);
            EnsureStepStates(job);
            _jobs.Add(job);
            batchJobs?.Add(job);
            added++;
        }
        if (added > 0)
        {
            try
            {
                await PersistAsync();
            }
            catch when (batchJobs is not null)
            {
                foreach (var job in batchJobs)
                    _jobs.Remove(job);
                batchJobs.Clear();
                throw;
            }
            RefreshVisibleJobs();
        }
        return added;
    }

    private static bool IsValidProjectDirectoryName(string? value)
    {
        var name = value?.Trim();
        return !string.IsNullOrWhiteSpace(name) && name is not "." and not ".." &&
               name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
               !name.Contains(Path.DirectorySeparatorChar) && !name.Contains(Path.AltDirectorySeparatorChar);
    }

    private bool CanRunSharedPipeline() =>
        AllowsKuaishouWork() &&
        (IsKuaishouPlatform ? !IsKuaishouAccountRunning(CurrentKuaishouRunKey()) : !IsBusy) &&
        (_jobScope == PublishJobScope.Weixin
            ? VisibleJobs.Any(row => row.IsChecked && Directory.Exists(row.ProjectDirectory))
            : Directory.Exists(DraftProjectDirectory)) &&
        (PipelineDownloadEnabled || (IsKuaishouPlatform && PipelineKuaishouDedupEnabled) || PipelineSmartRecutEnabled || PipelineRewriteEnabled || PipelinePosterEnabled ||
         PipelineTranscodeEnabled || PipelineAutoRepairEnabled || PipelineAutoFillEnabled ||
         PipelineCostReportEnabled || PipelineProjectImageEnabled || PipelineGenerateAiProofEnabled ||
         (!IsKuaishouPlatform && PipelineStoryboardRecordingEnabled) ||
         PipelineGenerateTimestampCertificateEnabled || PipelineMaterialValidateEnabled ||
         (IsKuaishouPlatform && PipelineUploadEpisodesEnabled));

    private bool CanScanWorkspace() =>
        AllowsKuaishouWork() &&
        _activeGlobalAccount is not null && Directory.Exists(DraftProjectDirectory) &&
        (IsKuaishouPlatform || !IsBusy);

    private async Task ScanWorkspaceAsync()
    {
        var rootDirectory = Path.GetFullPath(DraftProjectDirectory);
        var platform = SelectedPlatform.Value;
        ArchiveRootDirectory = rootDirectory;
        if (platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
        {
            await ScanWorkspaceCoreAsync(rootDirectory, platform, CancellationToken.None);
            return;
        }

        await RunBusyAsync(cancellationToken => ScanWorkspaceCoreAsync(rootDirectory, platform, cancellationToken));
    }

    private async Task ScanWorkspaceCoreAsync(string rootDirectory, PublishPlatform platform, CancellationToken cancellationToken)
    {
        try
        {
            StatusMessage = $"正在扫描{platform.DisplayName()}工作目录：{rootDirectory}";
            AppendActivityLog(StatusMessage);
            if (platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
            {
                await ScanKuaishouWorkspaceAsync(rootDirectory, platform, cancellationToken, generation: 0);
                return;
            }

            var result = await _projectScanner.ScanAsync(rootDirectory, null, cancellationToken);
            var projects = result.Projects;

            var existing = _jobs
                .Where(job => job.Platform == platform && job.Kind == PublishJobKind.Series)
                .Where(job => _jobScope != PublishJobScope.Weixin ||
                    string.Equals(job.AccountId, _activeWeixinAccountId, StringComparison.OrdinalIgnoreCase))
                .Select(job => Path.GetFullPath(job.ProjectDirectory))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var project in projects)
            {
                var sourceDirectory = Path.GetFullPath(project.SourceProjectDir);
                if (!existing.Add(sourceDirectory)) continue;
                var job = new PublishJob
                {
                    Platform = platform,
                    Kind = PublishJobKind.Series,
                    ProjectName = project.DisplayName,
                    ProjectDirectory = sourceDirectory,
                    ConfigPath = platform == PublishPlatform.WeixinChannel
                        ? ResolveScannedWeixinConfig(project.WorkflowProjectDir)
                        : ResolveGlobalConfigPath(_activeGlobalAccount, platform),
                    AccountId = _activeWeixinAccountId,
                    AccountName = ActiveWeixinAccountName,
                    AccountSessionDirectory = platform == PublishPlatform.WeixinChannel
                        ? _activeWeixinAccountSessionDirectory
                        : string.Empty,
                    Status = PublishJobStatus.Pending,
                    StatusMessage = "扫描导入，等待执行",
                };
                EnsureStepStates(job);
                _jobs.Add(job);
                added++;
            }
            await PersistAsync(cancellationToken);
            RefreshVisibleJobs();
            StatusMessage = $"扫描完成：发现 {projects.Count} 个项目，新增 {added} 个任务。";
            AppendActivityLog(StatusMessage);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "扫描工作目录已停止。";
            AppendActivityLog(StatusMessage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = $"扫描工作目录失败：{ex.Message}";
            AppendActivityLog(StatusMessage);
        }
    }

    private async Task ScanKuaishouWorkspaceAsync(
        string rootDirectory,
        PublishPlatform platform,
        CancellationToken cancellationToken,
        int generation)
    {
        if (!IsWorkspaceLoadCurrent(generation))
            return;

        BeginKuaishouListing();
        try
        {
            var existing = KuaishouJobDirectories(platform);
            var added = AddKuaishouJobs(platform, SeedKuaishouProjectsFromOtherEdition(rootDirectory, platform, existing), existing);
            if (added > 0 && IsWorkspaceLoadCurrent(generation))
            {
                RefreshVisibleJobs();
                StatusMessage = $"已显示同目录另一版本的 {added} 个剧集，正在核对 {platform.DisplayName()} 工作目录…";
            }

            var directories = await Task.Run(
                () => KuaishouWorkspaceProjects.List(rootDirectory),
                cancellationToken);
            if (!IsWorkspaceLoadCurrent(generation))
                return;

            added += AddKuaishouJobs(
                platform,
                directories.Select(directory => (directory, Path.GetFileName(directory))),
                existing);
            if (added > 0)
                await PersistAsync(cancellationToken);
            if (!IsWorkspaceLoadCurrent(generation))
                return;

            _kuaishouScannedWorkspace = rootDirectory;
            _kuaishouScannedTick = Environment.TickCount64;
            RefreshVisibleJobs();
            if (added > 0)
                RefreshKuaishouTodayUploadCount();
            StatusMessage = $"扫描完成：发现 {directories.Count} 个项目，新增 {added} 个任务。";
            AppendActivityLog(StatusMessage);
        }
        finally
        {
            EndKuaishouListing();
        }
    }

    private List<(string Directory, string Name)> SeedKuaishouProjectsFromOtherEdition(
        string rootDirectory,
        PublishPlatform platform,
        HashSet<string> existing)
    {
        var seeded = new List<(string Directory, string Name)>();
        var other = platform == PublishPlatform.KuaishouEnterpriseRevenue
            ? PublishPlatform.KuaishouPersonalRevenue
            : PublishPlatform.KuaishouEnterpriseRevenue;
        var root = rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // 先复制再添加。添加时会改 _jobs，不能边遍历边写。
        foreach (var job in _jobs.ToArray())
        {
            if (job.Platform != other || job.Kind != PublishJobKind.Series)
                continue;
            string directory;
            try
            {
                directory = Path.GetFullPath(job.ProjectDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }

            if (!string.Equals(Path.GetDirectoryName(directory), root, StringComparison.OrdinalIgnoreCase) ||
                existing.Contains(directory))
            {
                continue;
            }

            seeded.Add((directory, string.IsNullOrWhiteSpace(job.ProjectName) ? Path.GetFileName(directory) : job.ProjectName));
        }

        return seeded;
    }

    private int AddKuaishouJobs(
        PublishPlatform platform,
        IEnumerable<(string Directory, string Name)> projects,
        HashSet<string> existing,
        string? accountId = null,
        string? accountName = null)
    {
        var added = 0;
        foreach (var project in projects)
        {
            var directory = Path.GetFullPath(project.Directory);
            if (!existing.Add(directory))
                continue;
            var owner = _globalAccounts.FirstOrDefault(item =>
                string.Equals(item.Id, accountId, StringComparison.OrdinalIgnoreCase));
            var job = new PublishJob
            {
                Platform = platform,
                Kind = PublishJobKind.Series,
                ProjectName = project.Name,
                ProjectDirectory = directory,
                ConfigPath = ResolveGlobalConfigPath(owner ?? _activeGlobalAccount, platform),
                AccountId = string.IsNullOrWhiteSpace(accountId) ? _activeWeixinAccountId : accountId,
                AccountName = string.IsNullOrWhiteSpace(accountName) ? ActiveWeixinAccountName : accountName,
                Status = PublishJobStatus.Pending,
                StatusMessage = "扫描导入，等待执行",
            };
            KuaishouDownloadCheck.Initialize(job);
            EnsureStepStates(job);
            _jobs.Add(job);
            added++;
        }

        return added;
    }

    private bool _applyingWorkflowSettings;

    private void OnWorkflowStepChanged()
    {
        OnPropertyChanged(nameof(WeixinStepsSummary));
        RunSharedPipelineCommand.NotifyCanExecuteChanged();
        RememberWorkflowSteps();
    }

    private void RememberWorkflowSteps()
    {
        if (_applyingWorkflowSettings)
            return;
        _ = _workflowSettingsStore.SaveAsync(CreateWorkflowSettings());
    }

    private void ApplyWorkflowSettings(WeixinWorkflowSettings settings)
    {
        _applyingWorkflowSettings = true;
        try
        {
        DraftProjectDirectory = settings.LastWorkspaceDirectory;
        ArchiveRootDirectory = settings.ArchiveRootDirectory;
        PipelineDownloadEnabled = settings.DownloadEnabled;
        PipelineSmartRecutEnabled = settings.SmartRecutEnabled;
        SmartRecutEpisodeCount = Math.Clamp(settings.SmartRecutEpisodeCount, 0, 100);
        SmartRecutMinSeconds = Math.Clamp(settings.SmartRecutMinSeconds, 30, 1800);
        SmartRecutMaxSeconds = Math.Clamp(settings.SmartRecutMaxSeconds, SmartRecutMinSeconds, 3600);
        PipelineRewriteEnabled = settings.RewriteEnabled;
        PipelinePosterEnabled = settings.PosterEnabled;
        PipelineTranscodeEnabled = settings.TranscodeEnabled;
        PipelineAutoRepairEnabled = settings.AutoRepairEnabled;
        PipelineAutoFillEnabled = settings.AutoFillEnabled;
        PipelineCostReportEnabled = settings.CostReportEnabled;
        PipelineProjectImageEnabled = settings.ProjectImageEnabled;
        PipelineMaterialValidateEnabled = settings.MaterialValidateEnabled;
        PipelineUploadEpisodesEnabled = settings.UploadEpisodesEnabled;
        PipelineForceRerun = settings.ForceRerun;
        PipelineAutoArchiveAfterUpload = settings.AutoArchiveAfterUpload;
        PipelinePreferUploadWhenReady = settings.PreferUploadWhenReady;
        PipelineSyncManagementAfterUpload = settings.SyncManagementAfterUpload;
        PipelineGenerateAiProofEnabled = settings.GenerateAiProofEnabled;
        PipelineStoryboardRecordingEnabled = !IsKuaishouPlatform && settings.GenerateStoryboardRecordingEnabled;
        StoryboardTemplateIndex = Math.Clamp(settings.StoryboardTemplateIndex, 0, 1);
        StoryboardEpisodes = settings.StoryboardEpisodes ?? "";
        StoryboardArkEnabled = settings.StoryboardArkEnabled;
        PipelineGenerateTimestampCertificateEnabled = settings.GenerateTimestampCertificateEnabled;
        AutoShelfMaxPages = Math.Clamp(settings.AutoShelfMaxPages, 1, 100);
        AutoShelfMaxRounds = Math.Clamp(settings.AutoShelfMaxRounds, 1, 100);
        RefreshArchivedProjects();
        }
        finally
        {
            _applyingWorkflowSettings = false;
        }
    }

    private WeixinWorkflowSettings CreateWorkflowSettings() => new()
    {
        LastWorkspaceDirectory = DraftProjectDirectory,
        ArchiveRootDirectory = ArchiveRootDirectory,
        DownloadEnabled = PipelineDownloadEnabled,
        SmartRecutEnabled = PipelineSmartRecutEnabled,
        SmartRecutEpisodeCount = SmartRecutEpisodeCount,
        SmartRecutMinSeconds = SmartRecutMinSeconds,
        SmartRecutMaxSeconds = SmartRecutMaxSeconds,
        RewriteEnabled = PipelineRewriteEnabled,
        PosterEnabled = PipelinePosterEnabled,
        TranscodeEnabled = PipelineTranscodeEnabled,
        AutoRepairEnabled = PipelineAutoRepairEnabled,
        AutoFillEnabled = PipelineAutoFillEnabled,
        CostReportEnabled = PipelineCostReportEnabled,
        ProjectImageEnabled = PipelineProjectImageEnabled,
        MaterialValidateEnabled = PipelineMaterialValidateEnabled,
        UploadEpisodesEnabled = PipelineUploadEpisodesEnabled,
        ForceRerun = PipelineForceRerun,
        AutoArchiveAfterUpload = PipelineAutoArchiveAfterUpload,
        PreferUploadWhenReady = PipelinePreferUploadWhenReady,
        SyncManagementAfterUpload = PipelineSyncManagementAfterUpload,
        GenerateAiProofEnabled = PipelineGenerateAiProofEnabled,
        GenerateStoryboardRecordingEnabled = !IsKuaishouPlatform && PipelineStoryboardRecordingEnabled,
        StoryboardTemplateIndex = StoryboardTemplateIndex,
        StoryboardEpisodes = StoryboardEpisodes.Trim(),
        StoryboardArkEnabled = StoryboardArkEnabled,
        GenerateTimestampCertificateEnabled = PipelineGenerateTimestampCertificateEnabled,
        AutoShelfMaxPages = AutoShelfMaxPages,
        AutoShelfMaxRounds = AutoShelfMaxRounds,
    };

    private async Task SaveWorkflowSettingsAsync()
    {
        try
        {
            await _workflowSettingsStore.SaveAsync(CreateWorkflowSettings());
        }
        catch (Exception ex)
        {
            StatusMessage = $"步骤设置保存失败：{ex.Message}";
            AppendActivityLog(StatusMessage);
            return;
        }
        StatusMessage = "步骤勾选已保存。";
        AppendActivityLog(StatusMessage);
        WorkflowSettingsSaved?.Invoke();
    }

    private static string ResolveScannedWeixinConfig(string? workflowProjectDirectory)
    {
        if (string.IsNullOrWhiteSpace(workflowProjectDirectory) || !Directory.Exists(workflowProjectDirectory))
            return string.Empty;
        foreach (var name in new[] { "weixin-channel-autogen.json", "weixin-channel-submit.json", "weixin-channel-config.json" })
        {
            var path = Path.Combine(workflowProjectDirectory, name);
            if (File.Exists(path)) return path;
        }
        return string.Empty;
    }

    private Task RunSharedPipelineAsync() => RunSharedPipelineAsync(null);

    private async Task RunSharedPipelineAsync(IReadOnlyList<string>? targetsOverride)
    {
        if (IsKuaishouPlatform && targetsOverride is null)
        {
            var missing = VisibleJobs.Where(row => row.IsChecked && !Directory.Exists(row.Model.ProjectDirectory))
                .Select(row => $"任务队列：项目「{row.Model.ProjectName}」的目录不存在，请重新绑定工作目录或取消勾选该项目。")
                .Distinct().ToArray();
            if (missing.Length > 0)
            {
                await ShowKuaishouPreflightIssuesAsync(_activeGlobalAccount?.Name ?? "快手", missing);
                return;
            }
        }
        var targets = targetsOverride ?? ResolveSharedPipelineTargets();
        if (targets.Count == 0)
        {
            var checkedCount = VisibleJobs.Count(row => row.IsChecked);
            StatusMessage = IsKuaishouPlatform
                ? checkedCount > 0
                    ? $"勾选了 {checkedCount} 个项目，但目录已经不存在，无法执行。"
                    : "请先勾选要执行的项目。"
                : "请先勾选或选择要执行的项目。";
            AppendActivityLog(StatusMessage);
            return;
        }

        if (IsKuaishouPlatform)
        {
            await RunCurrentKuaishouAccountPipelineAsync(targets, allowAppend: targetsOverride is null);
            return;
        }

        var options = CaptureWeixinPreparationOptions(YunfanClientSettingsRepository.Shared.Load());
        await RunBusyAsync(async cancellationToken =>
        {
            try
            {
                await RunWeixinPreparationAsync(targets, options, ActiveWeixinAccountName, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "共享项目流水线已停止。";
                AppendActivityLog(StatusMessage);
            }
        });
    }

    private async Task<IReadOnlySet<string>> RunWeixinPreparationAsync(
        IReadOnlyList<string> targets, WeixinPreparationOptions options, string accountName,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, PublishJob>? batchJobs = null)
    {
        var progress = new Progress<WorkRunEvent>(item =>
        {
            if (string.IsNullOrWhiteSpace(item.Message)) return;
            var line = string.Equals(item.StepType, "download", StringComparison.Ordinal)
                ? item.Message
                : $"[{item.DisplayName}] {item.Message}";
            StatusMessage = line;
            AppendActivityLog(line);
        });
        var succeeded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failed = 0;
        var stepNames = options.Steps.Select(step => step.Label).ToList();
        if (options.AutoRepair) stepNames.Add("一键修复");
        if (options.AutoFill) stepNames.Add("补齐字段");
        AppendActivityLog($"执行勾选步骤：{targets.Count} 个项目，步骤：{(stepNames.Count == 0 ? "无" : string.Join("、", stepNames))}。已完成的步骤会跳过。");
        var selectedAccountId = _activeWeixinAccountId;
        foreach (var projectDirectory in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trackedJob = batchJobs is null ? _jobs.FirstOrDefault(job =>
                (_jobScope != PublishJobScope.Weixin || (job.Platform == PublishPlatform.WeixinChannel &&
                    job.Kind == PublishJobKind.Series &&
                    string.Equals(job.AccountId, selectedAccountId, StringComparison.OrdinalIgnoreCase))) &&
                !string.IsNullOrWhiteSpace(job.ProjectDirectory) &&
                string.Equals(Path.GetFullPath(job.ProjectDirectory), projectDirectory, StringComparison.OrdinalIgnoreCase))
                : batchJobs.GetValueOrDefault(projectDirectory);
            if (trackedJob is not null) EnsureStepStates(trackedJob);
            var trackedRow = trackedJob is null ? null : RowForJob(trackedJob);
            var accountId = trackedJob?.AccountId ?? selectedAccountId;
            var ai = new Lazy<WeixinSeriesAiOptions>(() => _weixinSeriesAiSettings?.Load(accountId) ?? new());
            var runtimeConfigs = new Dictionary<string, string>(StringComparer.Ordinal);
            string RuntimeConfig(string step = "")
            {
                var kind = step is "rewrite" or "poster-rename" ? step : "";
                if (runtimeConfigs.TryGetValue(kind, out var cached)) return cached;
                var path = PrepareWeixinRuntimeConfig(options.RuntimeSettings, projectDirectory, accountName,
                    kind.Length > 0 ? ai.Value : null, kind,
                    kind == "poster-rename" ? _weixinSeriesAiSettings?.ReadProjectTitle(accountId, projectDirectory) : null);
                runtimeConfigs.Add(kind, path);
                return path;
            }
            _activityLogProject = trackedJob?.ProjectName ?? Path.GetFileName(projectDirectory);
            var publishAssetsChanged = false;
            try
            {
                foreach (var (key, label) in options.Steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (key == WeixinStoryboardRecordingService.StepKey)
                    {
                        var storyboardRow = trackedJob is not null && IsStoryboardJob(trackedJob)
                            ? trackedRow
                            : VisibleJobs.FirstOrDefault(row => IsStoryboardJob(row.Model)
                                && !string.IsNullOrWhiteSpace(row.Model.ProjectDirectory)
                                && string.Equals(Path.GetFullPath(row.Model.ProjectDirectory), projectDirectory, StringComparison.OrdinalIgnoreCase));
                        var storyboardJob = storyboardRow?.Model ??
                            (trackedJob is not null && IsStoryboardJob(trackedJob) ? trackedJob : null);
                        await RunStoryboardStepAsync(projectDirectory, storyboardJob, storyboardRow, options.Storyboard, cancellationToken);
                        continue;
                    }
                    await RunTrackedStepAsync(trackedJob, trackedRow, key, label, options.Force, async () =>
                    {
                        if (key == "download")
                        {
                            var concurrent = Math.Clamp(options.RuntimeSettings.DramaDownloadConcurrent, 1, 10);
                            var segments = Math.Clamp(options.RuntimeSettings.DownloadFileSegments <= 0 ? 4 : options.RuntimeSettings.DownloadFileSegments, 1, 8);
                            var parallel = Math.Clamp(
                                options.RuntimeSettings.DramaDownloadMaxParallelProjects <= 0 ? 1 : options.RuntimeSettings.DramaDownloadMaxParallelProjects,
                                1,
                                4);
                            var timeoutSeconds = Math.Clamp(options.RuntimeSettings.HongguoDownloadTimeoutSeconds, 10, 600);
                            var attempts = Math.Clamp(options.RuntimeSettings.HongguoEpisodeDownloadAttempts, 1, 20);
                            AppendActivityLog($"分集下载并发: {concurrent}，单集分块连接数: {segments}，同时下载剧数: {parallel}，单集超时: {timeoutSeconds}s，重试次数: {attempts}");
                        }
                        if (key == "smart-recut")
                        {
                            await _smartRecutService.RunAsync(
                                projectDirectory,
                                options.SmartRecutEpisodeCount,
                                options.SmartRecutMinSeconds,
                                options.SmartRecutMaxSeconds,
                                options.Force,
                                new Progress<string>(message => AppendActivityLog($"智能重剪：{message}")),
                                cancellationToken);
                            await UpdateStepStateAsync(
                                trackedJob,
                                trackedRow,
                                "transcode",
                                "素材转码",
                                PublishJobStepStatus.Skipped,
                                "智能重剪已直接生成工作视频");
                            return;
                        }
                        if (key == "ai-proof" || key == "timestamp-certificate")
                        {
                            var artifactProgress = new Progress<string>(message => AppendActivityLog($"证明材料：{message}"));
                            if (key == "ai-proof")
                                await _proofArtifactsService.GenerateAiProofAsync(
                                    trackedJob ?? new PublishJob { ProjectDirectory = projectDirectory, ProjectName = Path.GetFileName(projectDirectory) },
                                    options.Force,
                                    artifactProgress,
                                    cancellationToken);
                            else
                                await _proofArtifactsService.GenerateTimestampCertificateAsync(
                                    trackedJob ?? new PublishJob { ProjectDirectory = projectDirectory, ProjectName = Path.GetFileName(projectDirectory) },
                                    options.RuntimeSettings.TiktokProofDeclarantCompanyName,
                                    options.Force,
                                    artifactProgress,
                                    cancellationToken);
                            return;
                        }
                        var result = await _workService.RunProjectStepAsync(
                            projectDirectory, null, key, options.Force, progress, cancellationToken, RuntimeConfig(key));
                        if (!result.Ok)
                            throw new InvalidOperationException(result.Message ?? $"{label}执行失败。");
                        if (key == "rewrite")
                            await UpdateStepStateAsync(trackedJob, trackedRow, "poster-rename", "海报",
                                PublishJobStepStatus.Pending, "剧名已更新，待生成海报");
                        if (key is "rewrite" or "poster-rename")
                        {
                            publishAssetsChanged = true;
                            await UpdateStepStateAsync(trackedJob, trackedRow, "material-validate", "素材校验",
                                PublishJobStepStatus.Pending, "发布素材已更新，待校验");
                        }
                    });
                }

                if (options.AutoRepair)
                {
                    await RunTrackedStepAsync(trackedJob, trackedRow, "material-auto-repair", "一键修复", options.Force,
                        async () =>
                        {
                            publishAssetsChanged |= await RunMaterialAutoRepairAsync(projectDirectory, RuntimeConfig, progress, cancellationToken);
                        });
                }

                if (options.AutoFill)
                {
                    await RunTrackedStepAsync(trackedJob, trackedRow, "auto-fill-info", "补齐字段", options.Force,
                        async () => await _workService.AutoFillProjectInfoAsync(projectDirectory, null, cancellationToken));
                }

                if (options.Validate)
                {
                    await RunTrackedStepAsync(trackedJob, trackedRow, "material-validate", "素材校验", options.Force, async () =>
                    {
                        var configPath = await _workService.EnsureWeixinUploadConfigAsync(projectDirectory, null, cancellationToken);
                        if (_jobScope == PublishJobScope.Weixin && trackedJob is not null)
                            trackedJob.ConfigPath = configPath;
                        var workflowDirectory = Path.GetDirectoryName(configPath)
                                                ?? throw new InvalidOperationException("无法定位视频号工作项目目录。");
                        var validation = await _materialValidationService.ValidateAsync(workflowDirectory, cancellationToken);
                        if (validation.HasErrors)
                        {
                            var errors = validation.Issues.Where(item => item.Severity == "错误").Select(item => item.Message);
                            throw new InvalidOperationException($"素材校验失败：{string.Join("；", errors)}");
                        }
                        foreach (var issue in validation.Issues)
                            AppendActivityLog($"素材校验[{issue.Severity}]：{issue.Message}");
                    });
                }
                else if (publishAssetsChanged)
                {
                    var configPath = await _workService.EnsureWeixinUploadConfigAsync(projectDirectory, null, cancellationToken);
                    if (trackedJob is not null && (string.IsNullOrWhiteSpace(trackedJob.ConfigPath) ||
                        string.Equals(Path.GetFileName(trackedJob.ConfigPath), "weixin-channel-autogen.json", StringComparison.OrdinalIgnoreCase)))
                    {
                        trackedJob.ConfigPath = configPath;
                        await PersistAsync(cancellationToken);
                    }
                }

                StatusMessage = $"共享项目流水线完成：{Path.GetFileName(projectDirectory)}";
                AppendActivityLog(StatusMessage);
                succeeded.Add(projectDirectory);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                StatusMessage = $"共享项目流水线失败：{ex.Message}";
                AppendActivityLog(StatusMessage);
            }
            finally
            {
                _activityLogProject = "";
                foreach (var runtimeConfigPath in runtimeConfigs.Values)
                {
                    try
                    {
                        var runtimeDir = Path.GetDirectoryName(runtimeConfigPath);
                        if (runtimeDir is not null && Path.GetFileName(runtimeDir).StartsWith("weixin-runtime-", StringComparison.Ordinal))
                            Directory.Delete(runtimeDir, true);
                        else
                            File.Delete(runtimeConfigPath);
                    }
                    catch { /* 临时配置清理由下次系统临时目录维护。 */ }
                }
            }
        }

        if (targets.Count > 1)
        {
            StatusMessage = $"勾选步骤结束：成功 {succeeded.Count}，失败 {failed}。";
            AppendActivityLog(StatusMessage);
        }
        return succeeded;
    }

    private IReadOnlyList<string> ResolveSharedPipelineTargets()
    {
        var checkedDirectories = VisibleJobs
            .Where(row => row.IsChecked && Directory.Exists(row.Model.ProjectDirectory))
            .Select(row => Path.GetFullPath(row.Model.ProjectDirectory))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (checkedDirectories.Length > 0 || IsKuaishouPlatform || _jobScope == PublishJobScope.Weixin)
            return checkedDirectories;
        if (SelectedJob is not null && Directory.Exists(SelectedJob.Model.ProjectDirectory))
            return [Path.GetFullPath(SelectedJob.Model.ProjectDirectory)];
        var draft = string.IsNullOrWhiteSpace(DraftProjectDirectory) ? "" : Path.GetFullPath(DraftProjectDirectory);
        return IsSingleProjectDirectory(draft) ? [draft] : [];
    }

    private static bool IsSingleProjectDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return false;
        if (File.Exists(Path.Combine(path, "shortdrama-project.json")) ||
            File.Exists(Path.Combine(path, "短剧信息.txt")))
            return true;
        return Directory.EnumerateFiles(path).Any(file =>
            file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase));
    }

    private static string PrepareWeixinRuntimeConfig(
        TikTokPublisher.Core.Models.ClientSettings settings,
        string projectDirectory,
        string accountName,
        WeixinSeriesAiOptions? ai = null,
        string aiStep = "",
        string? posterTitle = null)
    {
        if (ai is not null)
        {
            if (aiStep == "rewrite" || !ai.FixedTitle)
                settings = WeixinSeriesAiSettings.ApplyText(settings, ai);
            if (aiStep == "poster-rename")
                settings = WeixinSeriesAiSettings.ApplyImage(settings, ai);
        }
        var runtimeDir = Path.Combine(PlatformPublisherPaths.DataRoot, "runtime", "weixin-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runtimeDir);
        var configPath = Path.Combine(runtimeDir, "config.json");
        var payload = JsonSerializer.SerializeToNode(ShortDramaWorkflowConfig.CreatePayload(settings))!.AsObject();
        if (ai is not null)
        {
            payload["WeixinPublishCopyMode"] = aiStep == "rewrite";
            payload["WeixinPublishCopyPrompt"] = ai.TextPrompt;
            payload["WeixinPosterMode"] = aiStep == "poster-rename";
            payload["WeixinPosterPrompt"] = ai.FixedTitle ? ai.FixedPosterPrompt : ai.DirectPosterPrompt;
            payload["WeixinPosterTitle"] = posterTitle;
        }

        var info = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var infoPath = Path.Combine(projectDirectory, "短剧信息.txt");
        if (File.Exists(infoPath))
        {
            foreach (var line in File.ReadLines(infoPath))
            {
                var index = line.IndexOfAny([':', '：']);
                if (index > 0) info[line[..index].Trim()] = line[(index + 1)..].Trim();
            }
        }
        var company = info.GetValueOrDefault("制作公司", string.Empty);
        var legacyPath = KuaishouLegacyConfigImporter.DefaultSettingsPath;
        if (File.Exists(legacyPath))
        {
            try
            {
                var legacy = JsonNode.Parse(File.ReadAllText(legacyPath))?.AsObject();
                var profilesText = legacy?["account_profiles_json"]?.GetValue<string>() ?? "[]";
                var profiles = JsonNode.Parse(profilesText)?.AsArray();
                var selected = profiles?.OfType<JsonObject>().FirstOrDefault(profile =>
                                   !string.IsNullOrWhiteSpace(company) &&
                                   string.Equals(profile["cost_report_company_name"]?.ToString(), company, StringComparison.Ordinal))
                               ?? profiles?.OfType<JsonObject>().FirstOrDefault(profile =>
                                   !string.IsNullOrWhiteSpace(accountName) &&
                                   string.Equals(profile["name"]?.ToString(), accountName, StringComparison.Ordinal));
                if (selected is not null)
                {
                    CopyLegacyAsset(selected, "cost_report_sign_path", Path.Combine(runtimeDir, "sign.png"));
                    CopyLegacyAsset(selected, "cost_report_seal_path", Path.Combine(runtimeDir, "seal.png"));
                    var template = selected["cost_report_template_docx_path"]?.ToString();
                    if (string.IsNullOrWhiteSpace(template) || !File.Exists(template))
                        template = new[]
                        {
                            @"D:\Program Files\shortdrama-assistant\_internal\成本报表模板示例.docx",
                            @"D:\code\weixin-channel-tool\成本报表模板示例.docx",
                        }.FirstOrDefault(File.Exists);
                    if (!string.IsNullOrWhiteSpace(template) && File.Exists(template))
                    {
                        var target = Path.Combine(runtimeDir, "成本报表模板.docx");
                        File.Copy(template, target, true);
                        payload["TemplateDocxPath"] = target;
                        payload["CostReportTemplatePath"] = target;
                    }
                    payload["CompanyName"] = string.IsNullOrWhiteSpace(company)
                        ? selected["cost_report_company_name"]?.ToString()
                        : company;
                    payload["CostReportActorPayRatio"] = selected["cost_report_actor_pay_ratio"]?.DeepClone();
                    payload["CostReportLegalRepresentative"] = selected["cost_report_legal_representative"]?.DeepClone();
                }
            }
            catch
            {
                // 旧配置不可用时仍保留独立运行时配置，具体缺失资源由对应步骤报告。
            }
        }
        File.WriteAllText(configPath, payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return configPath;
    }

    private static void CopyLegacyAsset(JsonObject profile, string key, string target)
    {
        var source = profile[key]?.ToString();
        if (!string.IsNullOrWhiteSpace(source) && File.Exists(source)) File.Copy(source, target, true);
    }

    private readonly record struct KuaishouPipelineRequest(
        PublishPlatform Platform,
        string AccountId,
        string AccountName,
        string ConfigPath,
        bool Download,
        bool Rewrite,
        bool Poster,
        bool ProjectImages,
        bool AutoFill,
        bool Upload,
        bool Force,
        string EditionLabel,
        bool AutoArchive = false,
        VideoDedupPreset? VideoDedupPreset = null,
        bool? RemoteVideoDedup = null)
    {
        public bool RunVideoDedup => RemoteVideoDedup ?? (VideoDedupPreset is not null);
        public string? DramaSourceChain { get; init; }
        public KuaishouQueueSessionManager? Session { get; init; }
        public Action? OnLoginFailure { get; init; }
    }

    private KuaishouPipelineRequest CreateKuaishouPipelineRequest(out KuaishouPersonalConfig config)
    {
        var platform = SelectedPlatform.Value;
        var accountId = _activeGlobalAccount?.Id ?? SelectedAccount?.Model.Id ?? string.Empty;
        var accountName = _activeGlobalAccount?.Name ?? SelectedAccount?.Model.Name ?? string.Empty;
        var configPath = SelectedAccount?.Model.BaseConfigPath ?? DraftConfigPath;
        config = KuaishouPersonalConfig.Load(new PublishJob
        {
            Platform = platform,
            AccountId = accountId,
            ConfigPath = configPath,
        });
        var enterprise = platform == PublishPlatform.KuaishouEnterpriseRevenue;
        return new KuaishouPipelineRequest(
            platform,
            accountId,
            accountName,
            configPath,
            PipelineDownloadEnabled,
            PipelineRewriteEnabled,
            PipelinePosterEnabled,
            PipelineProjectImageEnabled,
            PipelineAutoFillEnabled,
            PipelineUploadEpisodesEnabled,
            PipelineForceRerun,
            enterprise ? "企业版" : "个人版",
            PipelineAutoArchiveAfterUpload,
            GetKuaishouDedupPreset(accountId, PipelineKuaishouDedupEnabled));
    }

    private async Task RunCurrentKuaishouAccountPipelineAsync(IReadOnlyList<string> targets, bool allowAppend)
    {
        var account = _activeGlobalAccount;
        if (account is null)
        {
            await ShowKuaishouPreflightIssuesAsync("快手", ["请先在左侧选择账号。"]);
            return;
        }
        if (!KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var editionPlatform))
        {
            await ShowKuaishouPreflightIssuesAsync(account.Name, ["请先在快手分账配置中选择账号类型。"]);
            return;
        }
        if (editionPlatform != SelectedPlatform.Value)
        {
            var taskLabel = SelectedPlatform.Value == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";
            await ShowKuaishouPreflightIssuesAsync(account.Name, [$"当前任务是{taskLabel}，请选择相同版本的账号。"]);
            return;
        }

        KuaishouPipelineRequest request;
        KuaishouPersonalConfig config;
        try
        {
            request = CreateKuaishouPipelineRequest(out config);
        }
        catch (Exception ex)
        {
            await ShowKuaishouPreflightIssuesAsync(account.Name, [ex.Message]);
            return;
        }

        var key = KuaishouRunKey(account.Id, SelectedPlatform.Value);
        CancellationTokenSource cts;
        lock (_kuaishouRunGate)
        {
            if (_shuttingDown)
                return;
            if (_kuaishouAccountRuns.ContainsKey(key) || string.Equals(key, _ksSettleDeletionKey, StringComparison.OrdinalIgnoreCase))
            {
                StatusMessage = $"账号「{account.Name}」的勾选队列正在执行或删除项目。";
                return;
            }

            cts = new CancellationTokenSource();
            _kuaishouAccountRuns[key] = cts;
        }

        NotifyCommands();
        NotifyKuaishouAccountRunChanged(account.Id);
        var otherPlatform = SelectedPlatform.Value == PublishPlatform.KuaishouEnterpriseRevenue
            ? PublishPlatform.KuaishouPersonalRevenue
            : PublishPlatform.KuaishouEnterpriseRevenue;
        var otherRunning = IsKuaishouAccountRunning(KuaishouRunKey(account.Id, otherPlatform));
        try
        {
            var jobs = _jobs.Where(j => j.Platform == request.Platform &&
                string.Equals(j.AccountId, request.AccountId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(j.ProjectDirectory)).ToArray();
            IReadOnlyList<string> issues;
            try
            {
                issues = await Task.Run(() => CheckKuaishouQueueConfiguration(request, config, targets, jobs, cts.Token), cts.Token);
                cts.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
            catch (Exception ex) { issues = [ex.Message]; }
            if (issues.Count > 0)
            {
                await ShowKuaishouPreflightIssuesAsync(account.Name, issues);
                return;
            }
            StatusMessage = otherRunning
                ? $"账号「{account.Name}」的{request.EditionLabel}开始执行。另一版本的队列继续执行。"
                : $"账号「{account.Name}」开始执行勾选队列。其他账号和个人版、企业版可以同时执行。";
            PrepareKuaishouLogProjects(targets, key);
            await RunKuaishouCheckedProjectsAsync(targets, key, request, KuaishouMachineGate.Shared, cts.Token,
                appendConfig: allowAppend ? config : null);
        }
        finally
        {
            lock (_kuaishouRunGate)
            {
                if (_kuaishouAccountRuns.TryGetValue(key, out var current) && ReferenceEquals(current, cts))
                {
                    _kuaishouAccountRuns.Remove(key);
                    _kuaishouManualRuns.Remove(key);
                }
            }

            cts.Dispose();
            NotifyCommands();
            NotifyKuaishouAccountRunChanged(account.Id);
            NotifyKuaishouLogProjectsChanged();
        }
    }

    private void NotifyKuaishouAccountRunChanged(string accountId) =>
        PostUi(() =>
        {
            KsSettleLoginRefresh.QueueChanged(accountId);
            KuaishouAccountRunChanged?.Invoke(accountId);
        });

    internal void TrackKuaishouLogins(KuaishouDispatchLoginCache.Snapshot[] accounts, bool fullRoster = true)
    {
        KsSettleLoginRefresh.UpdateAccounts(accounts, DateTimeOffset.UtcNow, fullRoster);
        KsSettleLoginRefresh.Start(_managementBrowserLifetime.Token);
    }

    private static string KuaishouRunKey(string accountId, PublishPlatform platform) =>
        accountId + "|" + (int)platform;

    private string? CurrentKuaishouRunKey() =>
        IsKuaishouPlatform && _activeGlobalAccount is not null
            ? KuaishouRunKey(_activeGlobalAccount.Id, SelectedPlatform.Value)
            : null;

    public bool IsKuaishouPublishRunning(string accountId, PublishPlatform platform) =>
        IsKuaishouAccountRunning(KuaishouRunKey(accountId, platform));

    private bool IsKuaishouAccountRunning(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;
        lock (_kuaishouRunGate)
            return _kuaishouAccountRuns.ContainsKey(key);
    }

    private bool CanRunChecked() =>
        AllowsKuaishouWork() &&
        (_jobScope != PublishJobScope.Weixin || VisibleJobs.Any(row => row.IsChecked &&
            row.Model.Status is PublishJobStatus.Pending or PublishJobStatus.Failed)) &&
        (IsKuaishouPlatform ? !IsKuaishouAccountRunning(CurrentKuaishouRunKey()) : !IsBusy);

    private bool CanStopCurrentWork() =>
        IsBusy || IsKuaishouAccountRunning(CurrentKuaishouRunKey());

    public bool IsCurrentWorkStoppable => CanStopCurrentWork();

    private bool IsViewingKuaishouRun(KuaishouPipelineRequest request) =>
        SelectedPlatform.Value == request.Platform &&
        string.Equals(_activeGlobalAccount?.Id, request.AccountId, StringComparison.OrdinalIgnoreCase);

    private bool CanResumeKuaishouUpload(string projectDirectory, PublishPlatform platform)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
                return false;
            var workflow = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory).WorkflowDirectory;
            if (string.IsNullOrWhiteSpace(workflow) || !Directory.Exists(workflow))
                workflow = projectDirectory;
            var state = new KuaishouPersonalUploadStateStore().Load(workflow, platform);
            return KuaishouDailyUploadLimit.AllowsResume(state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool HasKuaishouUploadStarted(string projectDirectory, PublishPlatform platform)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
                return false;
            var workflow = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory).WorkflowDirectory;
            if (string.IsNullOrWhiteSpace(workflow) || !Directory.Exists(workflow))
                workflow = projectDirectory;
            var state = new KuaishouPersonalUploadStateStore().Load(workflow, platform);
            return KuaishouDailyUploadLimit.HasStartedUpload(state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool ShouldContinueKuaishouReplace(string projectDirectory, PublishPlatform platform)
    {
        try
        {
            return KuaishouDraftReplace.ContinueDespiteDailyCap(LoadKuaishouUploadState(projectDirectory, platform));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private KuaishouPersonalUploadState? LoadKuaishouUploadState(string projectDirectory, PublishPlatform platform)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            return null;
        var workflow = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory).WorkflowDirectory;
        if (string.IsNullOrWhiteSpace(workflow) || !Directory.Exists(workflow))
            workflow = projectDirectory;
        return new KuaishouPersonalUploadStateStore().Load(workflow, platform);
    }

    public bool IsKuaishouDailyUploadLimited(string? accountId) =>
        KuaishouDailyUploadLimit.IsNoted(accountId);

    public void NoteKuaishouDailyUploadLimit(string? accountId, string? accountName)
    {
        var id = (accountId ?? "").Trim();
        if (id.Length == 0)
            return;
        KuaishouDailyUploadLimit.TryNote(id);
        var today = KuaishouDailyUploadLimit.CurrentBusinessDay;
        var first = false;
        lock (_ksDailyLimitGate)
        {
            if (!_ksDailyLimitDay.TryGetValue(id, out var day) || day != today)
            {
                _ksDailyLimitDay[id] = today;
                first = true;
            }
        }
        if (!first)
            return;
        var name = string.IsNullOrWhiteSpace(accountName) ? id : accountName.Trim();
        var message = $"账号「{name}」{KuaishouDailyUploadLimit.Detail}。正在上传的会传完，还没开始的今天不再新建。";
        AppendActivityLog(message);
        Dispatcher.UIThread.Post(() => KuaishouDailyUploadLimitReached?.Invoke(id, message));
    }

    private async Task<(int Succeeded, int Failed, string Error)> RunKuaishouCheckedProjectsAsync(
        IReadOnlyList<string> targets,
        string accountKey,
        KuaishouPipelineRequest request,
        KuaishouMachineGate machineGate,
        CancellationToken cancellationToken,
        KuaishouPersonalConfig? appendConfig = null)
    {
        var lastError = "";
        var waitingForLogin = 0;
        var loginHint = "快手登录未恢复，请核对当前账号并扫码登录后重新执行勾选队列。";

        var projectCapacity = machineGate.ProjectCapacity;
        if (targets.Count > 1)
            AppendActivityLog($"快手分账{request.EditionLabel}勾选队列使用快手全局项目并发上限：{projectCapacity} 部。");

        void ReportRunStatus(string message)
        {
            if (IsViewingKuaishouRun(request))
                SetStatusMessage(message);
        }

        if (request.Upload)
        {
            var session = request.Session ?? CreateQueueSession(request, cancellationToken);
            try
            {
                await session.WaitAsync(cancellationToken);
                request = request with { Session = session };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ReportRunStatus("快手队列已停止。");
                return (0, 0, "已停止");
            }
            catch (Exception ex)
            {
                if (IsKuaishouLoginFailure(ex)) request.OnLoginFailure?.Invoke();
                var message = $"账号「{request.AccountName}」启动校验失败：{ex.Message}";
                ReportRunStatus(message);
                AppendActivityLog(message);
                return (0, 0, message);
            }
        }
        var counts = new int[3];
        var work = targets.Select(directory =>
        {
            var trackedJob = _jobs.FirstOrDefault(job =>
                job.Platform == request.Platform &&
                string.Equals(job.AccountId, request.AccountId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(job.ProjectDirectory) &&
                string.Equals(Path.GetFullPath(job.ProjectDirectory), directory, StringComparison.OrdinalIgnoreCase));
            if (trackedJob is not null)
                EnsureStepStates(trackedJob);
            var trackedRow = trackedJob is null
                ? null
                : RowForJob(trackedJob);
            return new KuaishouQueueWork(directory, trackedJob, trackedRow);
        }).ToArray();
        await MarkQueuedRetriesAsync(work, request);

        KuaishouLiveProjectQueue<KuaishouQueueWork>? liveQueue = null;
        if (appendConfig is not null)
        {
            liveQueue = new(work, item => Path.TrimEndingDirectorySeparator(item.Directory), cancellationToken);
            lock (_kuaishouRunGate)
                _kuaishouManualRuns[accountKey] = new(liveQueue, request with { Force = false }, appendConfig, cancellationToken);
        }

        async Task ExecuteAsync(KuaishouQueueWork item, int index, bool appended, CancellationToken ct)
        {
            var projectRequest = appended ? request with { Force = false } : request;
            var projectName = string.IsNullOrWhiteSpace(item.Job?.ProjectName)
                ? Path.GetFileName(item.Directory)
                : item.Job!.ProjectName;
            ActivityLogProjectScope.Value = projectName;
            ActivityLogAccountScope.Value = accountKey;
            ActivityLogPlatformScope.Value = projectRequest.Platform;

            bool ShouldDeferForDailyLimit()
            {
                if (!IsKuaishouDailyUploadLimited(projectRequest.AccountId) ||
                    CanResumeKuaishouUpload(item.Directory, projectRequest.Platform) ||
                    ShouldContinueKuaishouReplace(item.Directory, projectRequest.Platform))
                    return false;

                AppendActivityLog($"{KuaishouDailyUploadLimit.Detail}，{projectName} 还没开始上传，今天不再新建。", projectName);
                SetKuaishouLogTone(item.Directory, "none");
                return true;
            }

            try
            {
                if (Volatile.Read(ref waitingForLogin) != 0)
                {
                    Interlocked.Increment(ref counts[2]);
                    return;
                }
                if (ShouldDeferForDailyLimit())
                    return;
                Task<IDisposable> AcquireProject(CancellationToken token) => machineGate.AcquireProjectAsync(
                    projectRequest.AccountId,
                    KuaishouAccountOrder(projectRequest.AccountId),
                    token,
                    () => AppendActivityLog($"等待全局剧集名额：{projectName}", projectName));
                var lease = await AcquireProject(ct);
                using var projectSlot = projectRequest.Session?.TrackSlot(lease, AcquireProject) ?? lease;
                if (Volatile.Read(ref waitingForLogin) != 0)
                {
                    Interlocked.Increment(ref counts[2]);
                    return;
                }
                if (ShouldDeferForDailyLimit())
                    return;
                if (!ClientFeaturePermissions.Allows("kuaishou"))
                {
                    AppendActivityLog("当前用户无快手功能权限，暂停新项目。", projectName);
                    return;
                }
                SetKuaishouLogTone(item.Directory, "running");
                AppendActivityLog($"快手分账{projectRequest.EditionLabel} {index + 1}/{liveQueue?.ProjectCount ?? work.Length}：{projectName}", projectName);
                await RunKuaishouSettlementPipelineAsync(
                    item.Directory,
                    item.Job,
                    item.Row,
                    projectRequest,
                    ct,
                    index);
                if (projectRequest.Upload && item.Job?.Status == PublishJobStatus.Blocked &&
                    LoadKuaishouUploadState(item.Directory, projectRequest.Platform).HasNativeDraftReadyForReview())
                {
                    SetKuaishouLogTone(item.Directory, "none");
                    ReportRunStatus(item.Job.StatusMessage);
                    AppendActivityLog(item.Job.StatusMessage, projectName);
                    Interlocked.Increment(ref counts[2]);
                    return;
                }
                SetKuaishouLogTone(item.Directory, "ok");
                RememberKuaishouUploadReport(item.Directory, projectRequest, succeeded: true, error: "");
                var done = $"共享项目流水线完成：{Path.GetFileName(item.Directory)}";
                ReportRunStatus(done);
                AppendActivityLog(done, projectName);
                Interlocked.Increment(ref counts[0]);
            }
            catch (KuaishouDraftOnHoldException ex)
            {
                SetKuaishouLogTone(item.Directory, "none");
                ReportRunStatus(ex.Message);
                AppendActivityLog(ex.Message, projectName);
                Interlocked.Increment(ref counts[2]);
            }
            catch (OperationCanceledException)
            {
                SetKuaishouLogTone(item.Directory, "none");
                throw;
            }
            catch (Exception ex) when (projectRequest.Upload && !string.IsNullOrWhiteSpace(projectRequest.AccountId) && IsKuaishouLoginFailure(ex))
            {
                var first = Interlocked.Exchange(ref waitingForLogin, 1) == 0;
                if (first)
                {
                    request.OnLoginFailure?.Invoke();
                    loginHint = KuaishouQueueSessionManager.Failure(ex)?.Message ?? loginHint;
                    NotifyKsSettleLoginChanged();
                }
                liveQueue?.StopAccepting();
                Interlocked.Increment(ref counts[2]);
                if (item.Job is { } job)
                {
                    job.Status = PublishJobStatus.Blocked;
                    job.StatusMessage = loginHint;
                    await UpdateStepStateAsync(job, item.Row, "weixin-upload", "上传剧集", PublishJobStepStatus.Pending, loginHint);
                }
                SetKuaishouLogTone(item.Directory, "none");
                if (first)
                {
                    ReportRunStatus(loginHint);
                    AppendActivityLog(loginHint, projectName);
                }
            }
            catch (Exception ex) when (KuaishouDailyUploadLimit.Is(ex))
            {
                NoteKuaishouDailyUploadLimit(projectRequest.AccountId, projectRequest.AccountName);
                if (ShouldContinueKuaishouReplace(item.Directory, projectRequest.Platform))
                {
                    SetKuaishouLogTone(item.Directory, "running");
                    var kept = $"{projectName} 正在替换已有短剧，今日新建限额不中断，继续替换。";
                    ReportRunStatus(kept);
                    AppendActivityLog(kept, projectName);
                }
                else if (HasKuaishouUploadStarted(item.Directory, projectRequest.Platform))
                {
                    SetKuaishouLogTone(item.Directory, "running");
                    var kept = $"{projectName} 已在上传，今日新建限额不中断，继续传完。";
                    ReportRunStatus(kept);
                    AppendActivityLog(kept, projectName);
                }
                else
                {
                    SetKuaishouLogTone(item.Directory, "none");
                    var skipped = $"{KuaishouDailyUploadLimit.Detail}，{projectName} 还没开始上传，今天不再新建。";
                    ReportRunStatus(skipped);
                    AppendActivityLog(skipped, projectName);
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref counts[1]);
                lastError = ex.Message;
                SetKuaishouLogTone(item.Directory, "failed");
                RememberKuaishouUploadReport(item.Directory, projectRequest, succeeded: false, error: ex.Message);
                var message = $"共享项目流水线失败：{ex.Message}";
                ReportRunStatus(message);
                AppendActivityLog(message, projectName);
            }
            finally
            {
                ActivityLogProjectScope.Value = null;
                ActivityLogAccountScope.Value = null;
                ActivityLogPlatformScope.Value = null;
            }
        }

        try
        {
            if (liveQueue is null)
                await KuaishouProjectQueue.RunAsync(work.Length, projectCapacity,
                    (index, ct) => ExecuteAsync(work[index], index, false, ct), cancellationToken);
            else
                await liveQueue.RunAsync(projectCapacity, ExecuteAsync);
        }
        catch (OperationCanceledException)
        {
            ReportRunStatus("共享项目流水线已停止。");
            AppendActivityLog("共享项目流水线已停止。");
            return (counts[0], counts[1], "已停止");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReportRunStatus("共享项目流水线已停止。");
            AppendActivityLog("共享项目流水线已停止。");
            return (counts[0], counts[1], "已停止");
        }

        var pending = counts[2] > 0 ? $"，待确认 {counts[2]}" : "";
        var loginPaused = Volatile.Read(ref waitingForLogin) != 0;
        var summary = $"勾选队列执行结束：成功 {counts[0]}，失败 {counts[1]}{pending}。" + (loginPaused ? loginHint : "");
        ReportRunStatus(summary);
        AppendActivityLog(summary);
        return (counts[0], counts[1], loginPaused ? loginHint : lastError);
    }

    private async Task MarkQueuedRetriesAsync(
        IReadOnlyList<KuaishouQueueWork> work,
        KuaishouPipelineRequest request)
    {
        var steps = new List<(string Key, string Label)>();
        if (request.Download) steps.Add(("download", "下载剧集"));
        if (request.RunVideoDedup) steps.Add((KuaishouVideoDedup.Step, KuaishouVideoDedup.Label));
        if (request.Rewrite) steps.Add(("rewrite", "改写信息"));
        if (request.Poster) steps.Add(("poster-rename", "生成海报"));
        if (request.ProjectImages) steps.Add(("project-image", "生成工程图"));
        if (request.AutoFill) steps.Add(("auto-fill-info", "补齐字段"));
        if (request.Upload) steps.Add(("weixin-upload", "上传剧集"));
        foreach (var item in work)
        {
            var job = item.Job;
            if (job is null)
                continue;
            var failedBefore = job.Status == PublishJobStatus.Failed;
            if (failedBefore)
            {
                job.Status = PublishJobStatus.Pending;
                job.StatusMessage = "未执行";
            }

            var cleared = false;
            foreach (var step in steps)
            {
                if (!job.StepStates.TryGetValue(step.Key, out var state) || state.Status != PublishJobStepStatus.Failed)
                    continue;
                await UpdateStepStateAsync(job, item.Row, step.Key, step.Label, PublishJobStepStatus.Pending, "未执行");
                cleared = true;
            }

            if (request.Upload &&
                job.StepStates.TryGetValue("weixin-upload", out var upload) &&
                upload.Status != PublishJobStepStatus.Succeeded &&
                (failedBefore || upload.Status == PublishJobStepStatus.Failed) &&
                !string.Equals(upload.Message, "未执行", StringComparison.Ordinal))
            {
                await UpdateStepStateAsync(job, item.Row, "weixin-upload", "上传剧集", PublishJobStepStatus.Pending, "未执行");
                cleared = true;
            }

            if (failedBefore && !cleared)
                item.Row?.Refresh(reloadArtifacts: false);
        }
    }

    private void RememberKuaishouUploadReport(
        string projectDirectory,
        KuaishouPipelineRequest request,
        bool succeeded,
        string error)
    {
        if (!request.Upload)
            return;

        try
        {
            KuaishouTodayUploadCounter.AppendRun(
                request.Platform,
                request.AccountId,
                request.AccountName,
                projectDirectory,
                succeeded,
                error,
                nickname: KuaishouNickname(request.Platform, request.AccountId),
                sourceSeriesId: TikTokTodayUploadCountService.ReadProjectBookId(projectDirectory));
            RefreshKuaishouUploadReport(request.Platform, request.AccountId);
        }
        catch (Exception ex)
        {
            AppendActivityLog($"上传记录写入失败：{ex.Message}");
        }
    }

    private string KuaishouNickname(PublishPlatform platform, string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return "";
        try
        {
            return KuaishouPersonalConfig.Load(new PublishJob
            {
                Platform = platform,
                AccountId = accountId,
                ProjectName = "上传记录",
            }).KuaishouNickname?.Trim() ?? "";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public async Task OpenKuaishouUploadReportAsync()
    {
        if (!IsKuaishouPlatform) return;
        var platform = SelectedPlatform.Value;
        var path = await Task.Run(() => KuaishouTodayUploadCounter.ExportExcel(platform));
        if (path is null)
        {
            StatusMessage = $"{platform.DisplayName()}暂无上传记录。";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            StatusMessage = $"已打开最新上传记录：{path}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"上传记录已导出到 {path}，打开失败：{ex.Message}";
        }
        AppendActivityLog(StatusMessage);
    }

    private static KuaishouPosterSettings CreateKuaishouPosterSettings(ClientSettings settings)
    {
        var erase = ClientSettingsDefaults.IsEraseFixedTitlePosterMode(settings.PosterMode);
        var vertical = ClientSettingsPolicy.ResolveKuaishouPosterPrompt(settings, horizontal: false, settings.PosterMode);
        var horizontal = ClientSettingsPolicy.ResolveKuaishouPosterPrompt(settings, horizontal: true, settings.PosterMode);

        const string safePrefix = "这是合规的短剧海报设计。人物着装和动作保持得体，画面避免暴力、血腥、裸露或低俗暗示。\n\n";
        var endpoint = settings.ImageModelEndpoint?.Trim() ?? "";
        return new KuaishouPosterSettings(
            erase,
            vertical,
            safePrefix + vertical,
            horizontal,
            safePrefix + horizontal,
            settings.ImageModelId?.Trim() ?? "",
            settings.ImageModelApiKey?.Trim() ?? "",
            endpoint,
            PosterImageConfigHelper.DefaultImageEditPath(endpoint),
            settings.AiTextEndpoint,
            settings.AiTextApiKey,
            settings.AiTextModel,
            settings.PosterTitleVerifyEnabled,
            settings.PosterTitleVerifyMode,
            settings.PosterTitleVerifyAiRetryCount,
            ClientSettingsDefaults.PosterLayoutDetectPrompt);
    }

    private static bool KuaishouArtifactDone(KuaishouArtifactColumnStatus? artifacts, string assistantKey)
    {
        var status = assistantKey switch
        {
            "download" => artifacts?.DownloadStatus,
            "rewrite_info" => artifacts?.RewriteStatus,
            "generate_poster" => artifacts?.PosterStatus,
            "generate_project_images" => artifacts?.ProjectImageStatus,
            "auto_fill_info" => artifacts?.AutoFillStatus,
            _ => null,
        };
        return status?.StartsWith("已完成", StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// 本地勾选队列和星鸽派单都会跑这条流水线。同一部剧同时跑两轮时，一轮在下载、另一轮已经去改写和做海报，
    /// 会拿到没下载完的海报、把改写后的简介当原文再改一遍。同一目录只能一轮一轮执行。
    /// </summary>
    private async Task RunKuaishouSettlementPipelineAsync(
        string projectDirectory,
        PublishJob? trackedJob,
        PublishJobRowViewModel? trackedRow,
        KuaishouPipelineRequest request,
        CancellationToken cancellationToken,
        int listOrder = int.MaxValue,
        Func<Task>? beforeArchive = null,
        Func<string, string, Task>? reportDispatchStep = null)
    {
        var runLock = _kuaishouProjectRunLocks.GetOrAdd(Path.GetFullPath(projectDirectory), _ => new SemaphoreSlim(1, 1));
        if (!await runLock.WaitAsync(0, cancellationToken))
        {
            var projectName = string.IsNullOrWhiteSpace(trackedJob?.ProjectName)
                ? Path.GetFileName(projectDirectory)
                : trackedJob!.ProjectName;
            AppendActivityLog("这部剧已有一轮正在执行，等上一轮结束后再继续，已完成的步骤会跳过。", projectName);
            await runLock.WaitAsync(cancellationToken);
        }

        try
        {
            await RunKuaishouSettlementPipelineCoreAsync(
                projectDirectory, trackedJob, trackedRow, request, cancellationToken, listOrder, beforeArchive, reportDispatchStep);
        }
        finally
        {
            runLock.Release();
        }
    }

    private async Task RunKuaishouSettlementPipelineCoreAsync(
        string projectDirectory,
        PublishJob? trackedJob,
        PublishJobRowViewModel? trackedRow,
        KuaishouPipelineRequest request,
        CancellationToken cancellationToken,
        int listOrder,
        Func<Task>? beforeArchive,
        Func<string, string, Task>? reportDispatchStep)
    {
        if (request.Upload && !request.Force && reportDispatchStep is null && trackedJob is not null)
        {
            if (request.Session is { } session)
                await session.RunAsync(_ => CheckKuaishouDraftBeforeRetryAsync(trackedJob, trackedRow, cancellationToken), cancellationToken);
            else
                await CheckKuaishouDraftBeforeRetryAsync(trackedJob, trackedRow, cancellationToken);
        }

        var steps = new (string YunfanKey, string AssistantKey, string Label, bool Enabled)[]
        {
            ("download", "download", "下载剧集", request.Download),
            (KuaishouVideoDedup.Step, KuaishouVideoDedup.DispatchStep, KuaishouVideoDedup.Label, request.RunVideoDedup),
            ("rewrite", "rewrite_info", "改写信息", request.Rewrite),
            ("poster-rename", "generate_poster", "生成海报", request.Poster),
            ("project-image", "generate_project_images", "生成工程图", request.ProjectImages),
            ("auto-fill-info", "auto_fill_info", "补齐字段", request.AutoFill),
        };
        var projectName = string.IsNullOrWhiteSpace(trackedJob?.ProjectName)
            ? Path.GetFileName(projectDirectory)
            : trackedJob.ProjectName;
        var enabled = steps.Where(step => step.Enabled).ToArray();
        var submittedDedupBatch = false;
        var skipDedupForCompletedUpload = request.RunVideoDedup && !request.Force && trackedJob is not null &&
            KuaishouUploadCompleted(trackedJob, projectDirectory, request, out submittedDedupBatch);
        PublishVideoBatch? preparedVideos = null;
        if (enabled.Length > 0)
        {
            var preparationJob = new PublishJob
            {
                Platform = request.Platform,
                AccountId = request.AccountId,
                ConfigPath = request.ConfigPath,
                ProjectDirectory = projectDirectory,
                UseOriginalUploadVideos = !request.RunVideoDedup,
            };
            var config = KuaishouPersonalConfig.Load(preparationJob);
            var preserved = new HashSet<string>(StringComparer.Ordinal);
            if (!request.Force)
            {
                KuaishouArtifactColumnStatus? artifacts = null;
                try
                {
                    if (Directory.Exists(projectDirectory))
                        artifacts = KuaishouArtifactColumnStatusReader.Read(
                            projectDirectory,
                            request.Platform == PublishPlatform.KuaishouEnterpriseRevenue);
                }
                catch
                {
                    artifacts = null;
                }

                foreach (var step in enabled)
                {
                    if (step.YunfanKey == KuaishouVideoDedup.Step)
                        continue;
                    if (step.YunfanKey == "download" && trackedJob?.KuaishouExpectedEpisodes is not null &&
                        !skipDedupForCompletedUpload)
                        continue;
                    if (!IsPreparedKuaishouStep(trackedJob, artifacts, step.YunfanKey, step.AssistantKey))
                        continue;
                    preserved.Add(step.YunfanKey);
                    if (trackedJob?.StepStates.TryGetValue(step.YunfanKey, out var running) == true
                        && running.Status is PublishJobStepStatus.Running or PublishJobStepStatus.Failed)
                        await UpdateStepStateAsync(trackedJob, trackedRow, step.YunfanKey, step.Label, PublishJobStepStatus.Succeeded, "已完成，跳过");
                }

                if (preserved.Count > 0)
                {
                    var skipped = string.Join("、", enabled.Where(step => preserved.Contains(step.YunfanKey)).Select(step => step.Label));
                    AppendActivityLog($"已完成的步骤跳过：{skipped}。", projectName);
                }
            }

            foreach (var step in enabled)
            {
                if (preserved.Contains(step.YunfanKey))
                    continue;
                if (trackedJob?.StepStates.TryGetValue(step.YunfanKey, out var stale) == true &&
                    stale.Status == PublishJobStepStatus.Running)
                    await UpdateStepStateAsync(trackedJob, trackedRow, step.YunfanKey, step.Label, PublishJobStepStatus.Pending, "等待执行");
            }

            try
            {
                var needsAi = enabled.Any(step => !preserved.Contains(step.YunfanKey) &&
                    step.YunfanKey is "rewrite" or "auto-fill-info" or "poster-rename");
                var aiSettings = needsAi ? KuaishouAccountAiSettings.Load(request.AccountId, AccountAiStore) : null;
                async Task SkipIfCompletedMeanwhileAsync(string yunfanKey)
                {
                    if (request.Force || preserved.Contains(yunfanKey))
                        return;
                    var step = enabled.FirstOrDefault(item => item.YunfanKey == yunfanKey);
                    if (step.YunfanKey is null)
                        return;
                    KuaishouArtifactColumnStatus? current;
                    try
                    {
                        current = KuaishouArtifactColumnStatusReader.Read(
                            projectDirectory,
                            request.Platform == PublishPlatform.KuaishouEnterpriseRevenue);
                    }
                    catch
                    {
                        return;
                    }
                    if (!KuaishouArtifactDone(current, step.AssistantKey))
                        return;
                    preserved.Add(yunfanKey);
                    AppendActivityLog($"{step.Label}已经完成，跳过。", projectName);
                    await UpdateStepStateAsync(trackedJob, trackedRow, step.YunfanKey, step.Label, PublishJobStepStatus.Succeeded, "已完成，跳过");
                }

                void MarkPrepareStep(string step)
                {
                    var workflow = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory).WorkflowDirectory;
                    if (Directory.Exists(workflow))
                        KuaishouPrepareStateStore.Mark(
                            workflow,
                            request.Platform == PublishPlatform.KuaishouEnterpriseRevenue,
                            step);
                }

                var checkEpisodes = trackedJob?.KuaishouExpectedEpisodes is not null && !skipDedupForCompletedUpload;
                var resumeEpisodes = checkEpisodes && !request.Force &&
                    KuaishouDownloadCheck.Inspect(trackedJob!).Files.Count > 0;
                if (request.Download && !preserved.Contains("download") && !resumeEpisodes)
                {
                    var directories = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory);
                    await UpdateStepStateAsync(trackedJob, trackedRow, "download", "下载剧集", PublishJobStepStatus.Running, "正在下载剧集");
                    SyncKuaishouWorkflow(directories.SourceDirectory, projectName);
                    if (KuaishouDownloadPolicy.ShouldSkip(projectDirectory))
                    {
                        AppendActivityLog("本地导入项目已有视频，跳过下载。", projectName);
                    }
                    else
                    {
                        var runtimeSettings = KuaishouAccountAiSettings.WithoutAiKeys(_dramaSettings.LoadClientSettings());
                        if (request.DramaSourceChain is { } sourceChain)
                            runtimeSettings.DramaSourceChain = sourceChain;
                        AppendActivityLog($"下载链路：{VisibleDramaSource.Label(runtimeSettings.DramaSourceChain)}（本土剧）", projectName);
                        var runtimeConfigPath = PrepareWeixinRuntimeConfig(runtimeSettings, directories.SourceDirectory, "");
                        try
                        {
                            var downloadProgress = new Progress<WorkRunEvent>(item =>
                            {
                                if (!string.IsNullOrWhiteSpace(item.Message))
                                    AppendActivityLog(item.Message, projectName);
                            });
                            var downloaded = await _workService.RunProjectStepAsync(
                                directories.SourceDirectory,
                                null,
                                "download",
                                request.Force,
                                downloadProgress,
                                cancellationToken,
                                runtimeConfigPath);
                            if (!downloaded.Ok)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                ThrowIfPlayletAuthorizationFailed(downloaded.Message, projectName);
                                if (!checkEpisodes || trackedJob!.KuaishouExpectedEpisodes!.Length == 0 ||
                                    !KuaishouDownloadCheck.Inspect(trackedJob).Missing.Any())
                                    throw new InvalidOperationException(downloaded.Message ?? "下载剧集失败。");
                                AppendActivityLog(downloaded.Message ?? "下载未完成，准备核对缺集。", projectName);
                            }
                        }
                        finally
                        {
                            TryDeleteKuaishouRuntimeConfig(runtimeConfigPath);
                        }

                        SyncKuaishouWorkflow(directories.SourceDirectory, projectName);
                    }

                    if (!checkEpisodes)
                    {
                        await UpdateStepStateAsync(trackedJob, trackedRow, "download", "下载剧集", PublishJobStepStatus.Running, "正在检查视频能否播放");
                        try
                        {
                            await _dramaDownloader.EnsureDownloadReadyAsync(
                                directories.SourceDirectory,
                                KuaishouDownloadPolicy.ListVideosForPlaybackCheck(directories.SourceDirectory, directories.WorkflowDirectory),
                                new Progress<string>(message => AppendActivityLog(message, projectName)),
                                cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            await UpdateStepStateAsync(trackedJob, trackedRow, "download", "下载剧集", PublishJobStepStatus.Failed, ex.Message);
                            throw;
                        }

                        await UpdateStepStateAsync(trackedJob, trackedRow, "download", "下载剧集", PublishJobStepStatus.Succeeded, "执行完成");
                        MarkPrepareStep("download");
                    }
                }

                if (checkEpisodes)
                {
                    await ValidateKuaishouDownloadAsync(trackedJob!, trackedRow, request.Download, cancellationToken);
                    if (request.Download)
                        MarkPrepareStep("download");
                }
                if (skipDedupForCompletedUpload)
                {
                    trackedJob!.StepStates.TryGetValue(KuaishouVideoDedup.Step, out var dedup);
                    var status = submittedDedupBatch || dedup?.Status == PublishJobStepStatus.Succeeded
                        ? PublishJobStepStatus.Succeeded : PublishJobStepStatus.Skipped;
                    var detail = status == PublishJobStepStatus.Succeeded
                        ? "视频去重已完成，沿用已完成记录" : "上传已完成，跳过视频去重";
                    AppendActivityLog(detail, projectName);
                    if (dedup?.Status != status)
                        await UpdateStepStateAsync(trackedJob, trackedRow, KuaishouVideoDedup.Step,
                            KuaishouVideoDedup.Label, status, detail);
                    if (reportDispatchStep is not null)
                        await reportDispatchStep(KuaishouVideoDedup.DispatchStep, detail);
                }
                else if (request.RunVideoDedup)
                {
                    if (reportDispatchStep is not null)
                        await reportDispatchStep(KuaishouVideoDedup.DispatchStep, "正在执行视频去重");
                    try
                    {
                        // 续传需要重新取得批次路径和身份，是否重新转码由去重服务按请求决定。
                        await RunTrackedStepAsync(trackedJob, trackedRow, KuaishouVideoDedup.Step, KuaishouVideoDedup.Label,
                            force: true, async () => preparedVideos = await PrepareKuaishouDedupAsync(
                                projectDirectory, projectName, config, request, cancellationToken));
                    }
                    catch (KuaishouVideoDedup.DraftBatchUnavailableException ex)
                    {
                        AppendActivityLog($"视频去重历史已完成，续传检查失败：{ex.Message}", projectName);
                        if (request.Upload)
                            await UpdateStepStateAsync(trackedJob, trackedRow, "weixin-upload", "上传剧集",
                                PublishJobStepStatus.Failed, ex.Message);
                        throw;
                    }
                    catch (Exception ex) when (reportDispatchStep is not null && ex is not OperationCanceledException)
                    {
                        throw new KuaishouVideoDedup.FailedException(ex);
                    }
                    if (reportDispatchStep is not null)
                        await reportDispatchStep(KuaishouVideoDedup.DispatchStep, "视频去重已完成，成片通过整批校验");
                }

                await SkipIfCompletedMeanwhileAsync("rewrite");
                await SkipIfCompletedMeanwhileAsync("auto-fill-info");
                if ((request.Rewrite && !preserved.Contains("rewrite")) ||
                    (request.AutoFill && !preserved.Contains("auto-fill-info")))
                {
                    if (request.Rewrite && !preserved.Contains("rewrite"))
                        await UpdateStepStateAsync(trackedJob, trackedRow, "rewrite", "改写信息", PublishJobStepStatus.Running, "正在生成快手发布信息");
                    if (request.AutoFill && !preserved.Contains("auto-fill-info"))
                        await UpdateStepStateAsync(trackedJob, trackedRow, "auto-fill-info", "补齐字段", PublishJobStepStatus.Running, "正在补齐快手字段");
                    var ai = aiSettings!;
                    await new KuaishouPublishInfoService(request.Session).PrepareAsync(
                        projectDirectory,
                        config,
                        new KuaishouPublishInfoAiSettings(
                            ai.AiTextEndpoint,
                            ai.AiTextApiKey,
                            ai.AiTextModel,
                            ai.AiTextTimeoutSeconds,
                            ClientSettingsPolicy.ResolveKuaishouPublishInfoPrompt(ai)),
                        request.Rewrite && !preserved.Contains("rewrite"),
                        request.AutoFill && !preserved.Contains("auto-fill-info"),
                        request.Platform == PublishPlatform.KuaishouEnterpriseRevenue,
                        new Progress<string>(message => AppendActivityLog(message, projectName)),
                        cancellationToken,
                        preparedVideoPath: preparedVideos?.Paths.FirstOrDefault());
                    if (request.Rewrite && !preserved.Contains("rewrite"))
                    {
                        await UpdateStepStateAsync(trackedJob, trackedRow, "rewrite", "改写信息", PublishJobStepStatus.Succeeded, "执行完成");
                        MarkPrepareStep("rewrite_info");
                    }
                }
                if (request.AutoFill && !preserved.Contains("auto-fill-info"))
                {
                    await UpdateStepStateAsync(trackedJob, trackedRow, "auto-fill-info", "补齐字段", PublishJobStepStatus.Succeeded, "执行完成");
                    MarkPrepareStep("auto_fill_info");
                }
                await SkipIfCompletedMeanwhileAsync("poster-rename");
                if (request.Poster && !preserved.Contains("poster-rename"))
                {
                    await UpdateStepStateAsync(trackedJob, trackedRow, "poster-rename", "生成海报", PublishJobStepStatus.Running, "正在生成快手海报");
                    var posterDirectories = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory);
                    if (!KuaishouPosterService.HasSourcePoster(posterDirectories.SourceDirectory, posterDirectories.WorkflowDirectory))
                    {
                        AppendActivityLog("海报原图缺失，开始补下海报，不重新下载视频。", projectName);
                        await _dramaDownloader.DownloadMissingPosterAsync(
                            posterDirectories.SourceDirectory,
                            projectName,
                            new Progress<string>(message => AppendActivityLog(message, projectName)),
                            cancellationToken);
                        SyncKuaishouWorkflow(posterDirectories.SourceDirectory, projectName);
                    }
                    await new KuaishouPosterService().PrepareAsync(
                        projectDirectory,
                        CreateKuaishouPosterSettings(aiSettings!),
                        new Progress<string>(message => AppendActivityLog(message, projectName)),
                        cancellationToken);
                    await UpdateStepStateAsync(trackedJob, trackedRow, "poster-rename", "生成海报", PublishJobStepStatus.Succeeded, "执行完成");
                    MarkPrepareStep("generate_poster");
                }
                if (request.ProjectImages && !preserved.Contains("project-image"))
                {
                    await UpdateStepStateAsync(trackedJob, trackedRow, "project-image", "生成工程图", PublishJobStepStatus.Running, "等待槽位");
                    await GenerateKuaishouProjectImagesAsync(
                        projectDirectory,
                        trackedJob,
                        cancellationToken,
                        request.Platform,
                        request.AccountId,
                        request.ConfigPath,
                        request.Force,
                        trackedRow);
                    await UpdateStepStateAsync(trackedJob, trackedRow, "project-image", "生成工程图", PublishJobStepStatus.Succeeded, "执行完成");
                    MarkPrepareStep("generate_project_images");
                }
            }
            catch (OperationCanceledException)
            {
                foreach (var step in enabled)
                {
                    if (preserved.Contains(step.YunfanKey))
                        continue;
                    if (trackedJob?.StepStates.TryGetValue(step.YunfanKey, out var state) == true &&
                        state.Status == PublishJobStepStatus.Running)
                        await UpdateStepStateAsync(trackedJob, trackedRow, step.YunfanKey, step.Label, PublishJobStepStatus.Pending, "已停止，可继续执行");
                }
                throw;
            }
            catch (Exception ex)
            {
                if (trackedJob is not null)
                {
                    trackedJob.Status = PublishJobStatus.Failed;
                    trackedJob.StatusMessage = ex.Message;
                    trackedJob.LastCompletedAt = DateTimeOffset.Now;
                }
                foreach (var step in enabled)
                {
                    if (trackedJob?.StepStates.TryGetValue(step.YunfanKey, out var state) == true &&
                        state.Status == PublishJobStepStatus.Running)
                        await UpdateStepStateAsync(trackedJob, trackedRow, step.YunfanKey, step.Label, PublishJobStepStatus.Failed, ex.Message);
                }
                throw;
            }
        }

        if (!request.Upload)
        {
            if (beforeArchive is not null)
                await beforeArchive();
            if (trackedJob is not null &&
                KuaishouAutoArchivePolicy.ShouldArchive(request.AutoArchive, KuaishouUploadCompleted(trackedJob, projectDirectory, request, out _)))
                await TryAutoArchiveKuaishouProjectAsync(trackedJob, cancellationToken);
            return;
        }
        if (trackedJob is null || trackedRow is null)
            throw new InvalidOperationException("上传剧集需要先把项目加入队列。");

        var uploadConfig = KuaishouPersonalConfig.Load(trackedJob);
        var usesNativeDraft = _kuaishouUploadService.UsesNativeDraft(trackedJob.Platform, projectDirectory, uploadConfig);

        var uploadStepSucceeded = trackedJob.StepStates.TryGetValue("weixin-upload", out var existingUpload)
            && existingUpload.Status == PublishJobStepStatus.Succeeded;
        if (skipDedupForCompletedUpload && !uploadStepSucceeded)
        {
            await UpdateStepStateAsync(trackedJob, trackedRow, "weixin-upload", "上传剧集",
                PublishJobStepStatus.Succeeded, "已上传，跳过");
            uploadStepSucceeded = true;
        }
        var rerunUploadStep = request.Force ||
            uploadStepSucceeded && WasKuaishouUploadStoppedBeforeReview(projectDirectory, request.Platform);
        var uploadAlreadyDone = uploadStepSucceeded && !rerunUploadStep;

        if (!uploadAlreadyDone)
            await PublisherShared.Licensing.LicenseQueueAccess.WaitBeforeUploadAsync(
                message => AppendActivityLog(message, projectName), cancellationToken);

        IDisposable? machineUploadLease = null;
        var announcedUploadWait = false;
        var browserUpload = !uploadAlreadyDone
            && !usesNativeDraft && !KuaishouUploadTransport.IsApi(uploadConfig.UploadTransport);
        if (browserUpload)
        {
            async Task AnnounceUploadWaitAsync(string message)
            {
                announcedUploadWait = true;
                AppendActivityLog(message, projectName);
                SetStatusMessage(message);
                await UpdateStepStateAsync(trackedJob, trackedRow, "weixin-upload", "上传剧集", PublishJobStepStatus.Running, "等待槽位");
            }

            try
            {
                Task<IDisposable> AcquireBrowser(CancellationToken ct) => KuaishouMachineGate.Shared.AcquireUploadAsync(
                    ct,
                    KuaishouUploadHolderLabel(request.AccountName, projectName),
                    async holder =>
                    {
                        var who = string.IsNullOrWhiteSpace(holder) ? "其他账号" : holder.Trim();
                        await AnnounceUploadWaitAsync($"等待上传名额：{who}");
                    },
                    KuaishouUploadAccountKey(request),
                    listOrder);
                var lease = await AcquireBrowser(cancellationToken);
                machineUploadLease = request.Session?.TrackSlot(lease, AcquireBrowser) ?? lease;
            }
            catch (OperationCanceledException)
            {
                machineUploadLease?.Dispose();
                machineUploadLease = null;
                if (announcedUploadWait)
                    await UpdateStepStateAsync(trackedJob, trackedRow, "weixin-upload", "上传剧集", PublishJobStepStatus.Pending, "已停止，可继续执行");
                throw;
            }
        }

        try
        {
            await RunTrackedStepAsync(trackedJob, trackedRow, "weixin-upload", "上传剧集", rerunUploadStep, async () =>
            {
                if (trackedJob.KuaishouExpectedEpisodes is not null)
                    await ValidateKuaishouDownloadAsync(trackedJob, trackedRow, false, cancellationToken);
                var adapter = _coordinator.GetAdapter(trackedJob.Platform);
                if (!adapter.IsAvailable)
                    throw new InvalidOperationException(adapter.AvailabilityMessage);
                await PublisherShared.Licensing.LicenseQueueAccess.WaitBeforeUploadAsync(
                    message => AppendActivityLog(message, projectName), cancellationToken);
                if (reportDispatchStep is not null)
                    await reportDispatchStep("upload_series", "正在上传剧集");
                trackedJob.AttemptCount++;
                trackedJob.LastStartedAt = DateTimeOffset.Now;
                trackedJob.Status = PublishJobStatus.Running;
                var uploadProgress = new Progress<string>(message =>
                {
                    trackedJob.StatusMessage = message;
                    var line = $"[{projectName}] {message}";
                    PostUi(() =>
                    {
                        if (!IsViewingKuaishouRun(request))
                            return;
                        if (VisibleJobs.Contains(trackedRow))
                            trackedRow.Refresh(reloadArtifacts: false);
                        StatusMessage = line;
                    });
                    ActivityLogAccountScope.Value = KuaishouRunKey(request.AccountId, request.Platform);
                    ActivityLogPlatformScope.Value = request.Platform;
                    AppendActivityLog(line, projectName);
                });
                trackedJob.PreparedUploadVideos = preparedVideos;
                trackedJob.UseOriginalUploadVideos = !request.RunVideoDedup;
                try
                {
                    if (request.Session is { } queue && adapter is KuaishouPersonalPublishAdapter or KuaishouEnterprisePublishAdapter)
                        await _kuaishouUploadService.RunQueuedAsync(trackedJob, queue, uploadProgress, cancellationToken);
                    else
                        await adapter.RunAsync(trackedJob, uploadProgress, cancellationToken);
                }
                finally
                {
                    trackedJob.PreparedUploadVideos = null;
                    trackedJob.UseOriginalUploadVideos = false;
                }
                var uploadState = LoadKuaishouUploadState(projectDirectory, request.Platform);
                PostUi(() => KuaishouOnlineChanged?.Invoke(request.AccountId));
                var nativeDraftReady = uploadState.HasNativeDraftReadyForReview();
                trackedJob.Status = nativeDraftReady ? PublishJobStatus.Blocked : PublishJobStatus.Succeeded;
                trackedJob.StatusMessage = nativeDraftReady ? "新版草稿已保存，待提审" : "发布流程执行完成";
                trackedJob.LastCompletedAt = DateTimeOffset.Now;
            });
        }
        finally
        {
            machineUploadLease?.Dispose();
        }

        if (LoadKuaishouUploadState(projectDirectory, request.Platform) is { NativeDraft: not null, ReviewSubmitted: false })
        {
            if (reportDispatchStep is not null)
                await reportDispatchStep("upload_series", "新版草稿已保存，等待继续执行队列上传并提审。");
            return;
        }
        if (beforeArchive is not null)
            await beforeArchive();
        else if (KsSettleMarker.Read(projectDirectory) is { AssignmentId: > 0 } assignment)
            KsSettleMarker.WriteFinal(projectDirectory, assignment.AssignmentId, "success");
        if (KuaishouAutoArchivePolicy.ShouldArchive(request.AutoArchive, uploadCompleted: true))
            await TryAutoArchiveKuaishouProjectAsync(trackedJob, cancellationToken);
    }

    private static string KuaishouUploadAccountKey(KuaishouPipelineRequest request)
    {
        var id = string.IsNullOrWhiteSpace(request.AccountId) ? "default" : request.AccountId.Trim();
        var edition = request.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "enterprise" : "personal";
        return id + "|" + edition;
    }

    private static bool IsKuaishouLoginFailure(Exception ex) =>
        KuaishouQueueSessionManager.Failure(ex) is not null || KuaishouQueueSessionManager.IsExpired(ex);

    private static string KuaishouUploadHolderLabel(string? accountName, string projectName)
    {
        var project = string.IsNullOrWhiteSpace(projectName) ? "当前剧" : projectName.Trim();
        var account = (accountName ?? "").Trim();
        return account.Length == 0 ? project : $"{account} · {project}";
    }

    private int KuaishouAccountOrder(string? accountId)
    {
        var id = (accountId ?? "").Trim();
        for (var i = 0; i < _globalAccounts.Count; i++)
        {
            if (string.Equals(_globalAccounts[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return int.MaxValue;
    }

    private static bool KuaishouUploadCompleted(
        PublishJob job, string projectDirectory, KuaishouPipelineRequest request, out bool submittedDedupBatch)
    {
        submittedDedupBatch = false;
        if (WasKuaishouUploadStoppedBeforeReview(projectDirectory, request.Platform))
            return false;
        var stepSucceeded = job.StepStates.TryGetValue("weixin-upload", out var state)
            && state.Status == PublishJobStepStatus.Succeeded;
        string? artifactStatus = null;
        try
        {
            if (Directory.Exists(projectDirectory))
            {
                var artifacts = KuaishouArtifactColumnStatusReader.Read(
                    projectDirectory,
                    request.Platform == PublishPlatform.KuaishouEnterpriseRevenue);
                artifactStatus = artifacts.UploadStatus;
                submittedDedupBatch = artifacts.HasSubmittedDedupBatch;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            artifactStatus = null;
        }
        return KuaishouAutoArchivePolicy.UploadCompleted(stepSucceeded || submittedDedupBatch, artifactStatus);
    }

    private static bool WasKuaishouUploadStoppedBeforeReview(string projectDirectory, PublishPlatform platform)
    {
        if (!Directory.Exists(projectDirectory))
            return false;
        var workflow = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory).WorkflowDirectory;
        return new KuaishouPersonalUploadStateStore().Load(workflow, platform).WasStoppedBeforeReview();
    }

    private async Task TryAutoArchiveKuaishouProjectAsync(PublishJob job, CancellationToken cancellationToken)
    {
        try
        {
            var workspace = Directory.GetParent(job.ProjectDirectory)?.FullName ?? "";
            if (!Directory.Exists(workspace))
                throw new InvalidOperationException("无法确定快手分账工作目录，未自动归档。");
            if (!Directory.Exists(job.ProjectDirectory))
                throw new InvalidOperationException("项目目录不存在，未自动归档。");
            var account = FindKuaishouArchiveAccount(job.AccountId);
            var configuredWorkspace = ResolveKuaishouWorkRoot(account, job.Platform);
            var archiveRoot = KuaishouAccountDirectories.ArchiveRoot(
                account, job, configuredWorkspace.Length > 0 ? configuredWorkspace : workspace);
            AppendActivityLog($"上传完成，开始自动归档：{job.ProjectName}", job.ProjectName);
            KuaishouWorkspaceProjects.Invalidate(job.ProjectDirectory);
            await TikTokArchivedProjectService.ArchiveQueueProjectAsync(
                workspace,
                job.ProjectDirectory,
                archiveRoot,
                preserveWorkflowEpisodes: null,
                deleteSourceVideos: true,
                deleteWorkflowVideos: true,
                deleteMaterialVideos: true,
                source: job.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "kuaishou_enterprise" : "kuaishou_personal",
                account: new TikTokAccountProfile
                {
                    Id = job.AccountId,
                    Name = job.AccountName,
                },
                queuedAt: job.CreatedAt.ToString("O"),
                uploadCompletedAt: job.LastCompletedAt?.ToString("O"),
                ct: cancellationToken,
                useQueueState: false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _jobs.Remove(job);
                RefreshVisibleJobs();
            });
            await PersistAsync(cancellationToken);
            job.StatusMessage = "发布完成并已归档";
            AppendActivityLog($"已自动归档：{job.ProjectName}", job.ProjectName);
            RefreshKuaishouTodayUploadCount();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            job.StatusMessage = $"发布完成；自动归档失败：{ex.Message}";
            AppendActivityLog(job.StatusMessage, job.ProjectName);
        }
    }

    private void SyncKuaishouWorkflow(string sourceDirectory, string projectName)
    {
        var workflowDirectory = ProjectWorkspaceService.PrepareWorkflowProject(sourceDirectory, message => AppendActivityLog(message, projectName));
        var sourceInfo = Path.Combine(sourceDirectory, "短剧信息.txt");
        var workflowInfo = Path.Combine(workflowDirectory, "短剧信息.txt");
        if (File.Exists(sourceInfo) && !File.Exists(workflowInfo))
            ProjectWorkspaceService.CopyFileResilient(sourceInfo, workflowInfo);
        var episodeCount = Math.Max(1, ProjectWorkspaceService.ResolveSourceEpisodeCount(sourceDirectory));
        ProjectWorkspaceService.EnsureWorkflowInfo(sourceDirectory, episodeCount, message => AppendActivityLog(message, projectName));
    }

    private static void TryDeleteKuaishouRuntimeConfig(string runtimeConfigPath)
    {
        try
        {
            var runtimeDir = Path.GetDirectoryName(runtimeConfigPath);
            if (runtimeDir is not null && Path.GetFileName(runtimeDir).StartsWith("weixin-runtime-", StringComparison.Ordinal))
                Directory.Delete(runtimeDir, true);
            else
                File.Delete(runtimeConfigPath);
        }
        catch
        {
            // 临时配置清理由下次系统临时目录维护。
        }
    }

    private async Task GenerateKuaishouProjectImagesAsync(
        string projectDirectory,
        PublishJob? job,
        CancellationToken cancellationToken,
        PublishPlatform? platform = null,
        string? accountId = null,
        string? configPath = null,
        bool? force = null,
        PublishJobRowViewModel? row = null)
    {
        var title = string.IsNullOrWhiteSpace(job?.ProjectName)
            ? Path.GetFileName(projectDirectory)
            : job.ProjectName;
        await UpdateStepStateAsync(job, row, "project-image", "生成工程图", PublishJobStepStatus.Running, "等待槽位");
        using var projectImageLease = await KuaishouMachineGate.Shared.AcquireProjectImageAsync(
            cancellationToken,
            () => AppendActivityLog($"等待全局工程图名额：{title}", title));
        await UpdateStepStateAsync(job, row, "project-image", "生成工程图", PublishJobStepStatus.Running, "正在生成工程图");

        var settings = KuaishouAccountAiSettings.WithoutAiKeys(YunfanClientSettingsRepository.Shared.Load());
        var selectedPlatform = platform ?? SelectedPlatform.Value;
        var config = KuaishouPersonalConfig.Load(new PublishJob
        {
            Platform = selectedPlatform,
            AccountId = accountId ?? SelectedAccount?.Model.Id ?? string.Empty,
            ConfigPath = configPath ?? SelectedAccount?.Model.BaseConfigPath ?? DraftConfigPath,
            ProjectDirectory = projectDirectory,
        });
        var templateId = selectedPlatform == PublishPlatform.KuaishouEnterpriseRevenue
            ? config.EnterpriseProjectImageTemplateId
            : config.PersonalProjectImageTemplateId;
        if (string.IsNullOrWhiteSpace(templateId))
            templateId = config.ProjectImageTemplateId;
        if (!string.IsNullOrWhiteSpace(templateId))
            settings.TiktokProjectImageTemplateId = templateId.Trim();
        if (Directory.Exists(config.RestoredProjectImageRoot))
            settings.TiktokProjectImageTemplateRoot = config.RestoredProjectImageRoot;

        await TikTokProjectImageService.GenerateAsync(
            new QueueProjectItem
            {
                ProjectDir = projectDirectory,
                OriginalTitle = title,
                EpisodeCount = ProjectWorkspaceService.ResolveSourceEpisodeCount(projectDirectory),
            },
            settings,
            force ?? PipelineForceRerun,
            AppendActivityLog,
            cancellationToken);

        var context = ProjectWorkspaceService.LoadContext(projectDirectory);
        var generatedDir = TikTokProjectImageService.GetOutputDirectory(context.WorkflowProjectDir);
        if (!Directory.Exists(generatedDir))
            throw new InvalidOperationException("工程图目录没有生成。");

        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(generatedDir, "工程图_*.png"))
        {
            File.Copy(file, Path.Combine(context.WorkflowProjectDir, Path.GetFileName(file)), overwrite: true);
            copied++;
        }

        if (copied == 0)
            throw new InvalidOperationException("没有生成可上传的工程图。");
        AppendActivityLog($"快手工程图已同步到工作目录：{copied} 张。");
    }

    private async Task RunTrackedStepAsync(
        PublishJob? job,
        PublishJobRowViewModel? row,
        string key,
        string label,
        bool force,
        Func<Task> action)
    {
        if (key != WeixinStoryboardRecordingService.StepKey && job is not null && job.StepStates.TryGetValue(key, out var existing) &&
            existing.Status == PublishJobStepStatus.Succeeded && !force)
        {
            AppendActivityLog($"共享流水线：{label}已完成，跳过。");
            if (key == "weixin-upload")
                RefreshKuaishouTodayUploadCount();
            return;
        }

        var line = $"共享流水线：{label}";
        if (job is null || string.Equals(job.AccountId, _activeGlobalAccount?.Id, StringComparison.OrdinalIgnoreCase))
            SetStatusMessage(line);
        AppendActivityLog(line);
        await UpdateStepStateAsync(job, row, key, label, PublishJobStepStatus.Running, "正在执行");
        try
        {
            await action();
            if (key == "weixin-upload" && job?.Status == PublishJobStatus.Blocked)
                await UpdateStepStateAsync(job, row, key, label, PublishJobStepStatus.Pending, job.StatusMessage);
            else
                await UpdateStepStateAsync(job, row, key, label, PublishJobStepStatus.Succeeded, "执行完成");
        }
        catch (OperationCanceledException)
        {
            if (job is not null && job.Status == PublishJobStatus.Running)
            {
                job.Status = PublishJobStatus.Pending;
                job.StatusMessage = "已停止，可继续执行";
            }
            await UpdateStepStateAsync(job, row, key, label, PublishJobStepStatus.Pending, "已停止，可继续执行");
            throw;
        }
        catch (Exception ex)
        {
            if (job is not null)
            {
                job.Status = PublishJobStatus.Failed;
                job.StatusMessage = ex.Message;
                job.LastCompletedAt = DateTimeOffset.Now;
            }
            var historicalDedupCompleted = key == KuaishouVideoDedup.Step && ex is KuaishouVideoDedup.DraftBatchUnavailableException;
            await UpdateStepStateAsync(job, row, key, label,
                historicalDedupCompleted ? PublishJobStepStatus.Succeeded : PublishJobStepStatus.Failed,
                historicalDedupCompleted ? "历史去重已完成" : ex.Message);
            throw;
        }
    }

    private async Task UpdateStepStateAsync(
        PublishJob? job,
        PublishJobRowViewModel? row,
        string key,
        string label,
        PublishJobStepStatus status,
        string message)
    {
        if (job is null) return;
        await _persistGate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureStepStates(job);
            var step = job.StepStates[key];
            step.Key = key;
            step.Label = label;
            step.Status = status;
            step.Message = message;
            step.UpdatedAt = DateTimeOffset.Now;
            job.UpdatedAt = DateTimeOffset.Now;
            await _store.SaveAsync(_jobs, _persistJobScope).ConfigureAwait(false);
            if (key == "weixin-upload" && status == PublishJobStepStatus.Succeeded &&
                job.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
                RefreshKuaishouTodayUploadCount();
        }
        finally
        {
            _persistGate.Release();
        }

        if (row is not null)
        {
            var kuaishou = job.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue;
            var reloadTitle = status == PublishJobStepStatus.Succeeded && kuaishou;
            PostUi(() =>
            {
                row.Refresh(reloadArtifacts: reloadTitle);
                if (kuaishou)
                    NotifyKuaishouLogProjectsChanged();
                else if (IsWeixinPlatform)
                {
                    if (ShowOnlyWeixinPendingUpload) RefreshVisibleJobs(SelectedJob?.Id);
                    else RefreshWeixinQueueIndicators();
                }
            });
        }
    }

    private async Task<bool> RunMaterialAutoRepairAsync(
        string projectDirectory,
        Func<string, string> runtimeConfig,
        IProgress<WorkRunEvent> progress,
        CancellationToken cancellationToken)
    {
        var configPath = await _workService.EnsureWeixinUploadConfigAsync(projectDirectory, null, cancellationToken);
        var workflowDirectory = Path.GetDirectoryName(configPath)
                                ?? throw new InvalidOperationException("一键修复无法定位工作项目目录。");
        var validation = await _materialValidationService.ValidateAsync(workflowDirectory, cancellationToken);
        var codes = validation.Issues
            .Where(issue => issue.CanAutoFix)
            .Select(issue => issue.Code)
            .ToHashSet(StringComparer.Ordinal);
        if (codes.Count == 0)
        {
            AppendActivityLog("一键修复：未发现可自动修复的问题。");
            return false;
        }

        var rewrite = codes.Contains("info-missing") || codes.Contains("info-invalid");
        var poster = rewrite || codes.Contains("poster-missing");
        var repairSteps = new List<(bool Needed, string Key, string Label, bool Force)>
        {
            (rewrite, "rewrite", "改写信息", true),
            (codes.Contains("video-bitrate-low") || codes.Contains("videos-dir-missing") || codes.Contains("video-bitrate-unreadable"), "transcode", "素材转码", PipelineForceRerun),
            (poster, "poster-rename", "生成海报", true),
            (codes.Contains("project-images-missing"), "project-image", "生成工程图", true),
            (codes.Contains("material-video-title-mismatch"), "material-convert", "重建素材视频", true),
            (codes.Contains("cost-missing"), "cost-report", "生成成本报表", true),
            (codes.Contains("video-title-mismatch"), "batch-file-rename", "修正视频文件名", true),
        };
        foreach (var (_, key, label, force) in repairSteps.Where(item => item.Needed))
        {
            AppendActivityLog($"一键修复：{label}");
            var result = await _workService.RunProjectStepAsync(
                projectDirectory, null, key, force, progress, cancellationToken, runtimeConfig(key));
            if (!result.Ok)
                throw new InvalidOperationException(result.Message ?? $"一键修复步骤失败：{label}");
        }

        if (poster || codes.Contains("weixin-upload-config-missing"))
            workflowDirectory = Path.GetDirectoryName(await _workService.EnsureWeixinUploadConfigAsync(projectDirectory, null, cancellationToken))
                ?? throw new InvalidOperationException("一键修复无法定位工作项目目录。");
        if (codes.Contains("weixin-title-mismatch"))
            await _workService.RefreshWeixinConfigsAsync(projectDirectory, null, cancellationToken);

        var after = await _materialValidationService.ValidateAsync(workflowDirectory, cancellationToken);
        if (after.HasErrors)
        {
            var remaining = after.Issues.Where(issue => issue.Severity == "错误").Select(issue => issue.Message);
            throw new InvalidOperationException($"一键修复后仍有问题：{string.Join("；", remaining)}");
        }
        AppendActivityLog("一键修复完成。");
        return poster;
    }

    private bool CanRunSelected() =>
        AllowsKuaishouWork() &&
        SelectedJob is not null && (IsKuaishouPlatform ? !IsKuaishouAccountRunning(CurrentKuaishouRunKey()) : !IsBusy);
    private bool CanRunRunnable() => !IsBusy && VisibleJobs.Any(row =>
        PublishSchedulePolicy.CanRunNow(row.Model, DateTimeOffset.Now) &&
        _coordinator.GetAdapter(row.Platform).IsAvailable);
    private bool CanRetryFailed() => !IsBusy && VisibleJobs.Any(IsRetryableUpload);

    private bool IsRetryableUpload(PublishJobRowViewModel row) =>
        row.Model.Status == PublishJobStatus.Failed &&
        (_jobScope != PublishJobScope.Weixin ||
         row.Model.StepStates.GetValueOrDefault("weixin-upload")?.Status == PublishJobStepStatus.Failed);
    private bool CanOpenLogin() => IsKuaishouPlatform
        ? CanOpenKuaishouPlatform()
        : SelectedJob is not null && !IsBusy;

    private bool CanOpenKuaishouPlatform() =>
        !_shuttingDown && IsKuaishouPlatform && ResolveOperatorPlatformJob() is not null;

    private async Task RunSelectedAsync()
    {
        if (SelectedJob is null)
            return;
        if (IsKuaishouPlatform)
        {
            await RunSharedPipelineAsync([Path.GetFullPath(SelectedJob.Model.ProjectDirectory)]);
            return;
        }

        await RunRowsAsync([SelectedJob], clearSchedule: true);
    }

    private async Task AutoShelfAsync()
    {
        if (SelectedJob is null) return;
        var row = SelectedJob;
        var job = row.Model;
        if (!BindEmbeddedWeixinJobAccount(job))
            return;
        await RunBusyAsync(async cancellationToken =>
        {
            await UpdateStepStateAsync(job, row, "shelf", "自动上架", PublishJobStepStatus.Running, "正在扫描未上架剧集");
            try
            {
                if (_prepareEmbeddedWeixinSession is { } prepareSession)
                    await prepareSession(job.AccountId, cancellationToken);
                var progress = new Progress<string>(message =>
                {
                    StatusMessage = $"[自动上架] {message}";
                    AppendActivityLog(StatusMessage);
                });
                var result = await _autoShelfService.RunAsync(
                    job,
                    Math.Clamp(AutoShelfMaxPages, 1, 100),
                    Math.Clamp(AutoShelfMaxRounds, 1, 100),
                    progress,
                    cancellationToken);
                var message = $"完成：上架 {result.ShelvedCount}，失败 {result.FailedCount}，扫描 {result.ScannedRows} 行";
                var status = result.FailedCount > 0 && result.ShelvedCount == 0
                    ? PublishJobStepStatus.Failed
                    : PublishJobStepStatus.Succeeded;
                await UpdateStepStateAsync(job, row, "shelf", "自动上架", status, message);
                StatusMessage = $"自动上架{message}";
                AppendActivityLog(StatusMessage);
            }
            catch (OperationCanceledException)
            {
                await UpdateStepStateAsync(job, row, "shelf", "自动上架", PublishJobStepStatus.Pending, "已停止，可继续执行");
                StatusMessage = "自动上架已停止。";
            }
            catch (Exception ex)
            {
                await UpdateStepStateAsync(job, row, "shelf", "自动上架", PublishJobStepStatus.Failed, ex.Message);
                StatusMessage = $"自动上架失败：{ex.Message}";
                AppendActivityLog(StatusMessage);
            }
        });
    }

    private async Task SyncCheckedManagementAsync()
    {
        var rows = VisibleJobs.Where(row => row.IsChecked).ToArray();
        if (rows.Length == 0 && SelectedJob is not null) rows = [SelectedJob];
        if (rows.Length == 0)
        {
            StatusMessage = "请先勾选或选择要同步的任务。";
            return;
        }
        await RunBusyAsync(async cancellationToken =>
        {
            var succeeded = 0;
            var failed = 0;
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var uploaded = row.Model.Status == PublishJobStatus.Succeeded ||
                               row.Model.StepStates.GetValueOrDefault("weixin-upload")?.Status == PublishJobStepStatus.Succeeded
                    ? "是"
                    : "否";
                if (await TrySyncManagementAsync(row.Model, row, uploaded, cancellationToken)) succeeded++;
                else failed++;
            }
            StatusMessage = $"管理系统同步结束：成功 {succeeded}，失败 {failed}。";
            AppendActivityLog(StatusMessage);
        });
    }

    private async Task<bool> TrySyncManagementAsync(
        PublishJob job,
        PublishJobRowViewModel row,
        string uploaded,
        CancellationToken cancellationToken)
    {
        await UpdateStepStateAsync(job, row, "management-sync", "管理同步", PublishJobStepStatus.Running, "正在同步");
        try
        {
            var settings = YunfanClientSettingsRepository.Shared.Load();
            var credentials = new WeixinManagementCredentials(
                settings.AuthServerUrl,
                settings.AuthAccount,
                settings.AuthPassword);
            var result = await _managementSyncService.SyncAsync(
                job,
                credentials,
                uploaded,
                job.AccountName,
                cancellationToken);
            await UpdateStepStateAsync(job, row, "management-sync", "管理同步", PublishJobStepStatus.Succeeded, result.Message);
            AppendActivityLog($"[{job.ProjectName}] {result.Message}");
            return true;
        }
        catch (OperationCanceledException)
        {
            await UpdateStepStateAsync(job, row, "management-sync", "管理同步", PublishJobStepStatus.Pending, "已停止，可继续同步");
            throw;
        }
        catch (Exception ex)
        {
            await UpdateStepStateAsync(job, row, "management-sync", "管理同步", PublishJobStepStatus.Failed, ex.Message);
            AppendActivityLog($"[{job.ProjectName}] 管理系统同步失败：{ex.Message}");
            return false;
        }
    }

    private async Task RunCheckedAsync()
    {
        if (IsKuaishouPlatform)
        {
            await RunSharedPipelineAsync();
            return;
        }
        var rows = VisibleJobs.Where(row => row.IsChecked).ToArray();
        if (rows.Length == 0)
        {
            StatusMessage = "请先勾选要执行的任务。";
            return;
        }
        await RunRowsAsync(rows, clearSchedule: true);
    }

    internal async Task SaveQueueSelectionAsync(PublishJobRowViewModel row)
    {
        RefreshWeixinQueueIndicators();
        await _persistGate.WaitAsync();
        try
        {
            await _store.SaveCheckedAsync(row.Id, row.IsChecked);
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存任务勾选失败：{ex.Message}";
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private async Task SetVisibleCheckedAsync(Func<PublishJobRowViewModel, bool> selector)
    {
        foreach (var row in VisibleJobs)
            row.IsChecked = selector(row);
        RefreshWeixinQueueIndicators();
        await PersistAsync();
        StatusMessage = $"当前筛选结果已勾选 {VisibleJobs.Count(row => row.IsChecked)} 条。";
    }

    private async Task CheckToCurrentAsync()
    {
        if (SelectedJob is null)
        {
            StatusMessage = "请先选择当前项目。";
            return;
        }
        var currentIndex = VisibleJobs.IndexOf(SelectedJob);
        if (currentIndex < 0) return;
        for (var index = 0; index < VisibleJobs.Count; index++)
            VisibleJobs[index].IsChecked = index <= currentIndex;
        RefreshWeixinQueueIndicators();
        await PersistAsync();
        StatusMessage = $"已勾选到当前项目，共 {currentIndex + 1} 条。";
    }

    private async Task ApplyCheckedStatusAsync()
    {
        var rows = VisibleJobs.Where(row => row.IsChecked).ToArray();
        foreach (var row in rows)
        {
            row.Model.Status = SelectedJobStatusChoice.Value;
            row.Model.StatusMessage = $"手动修改为{SelectedJobStatusChoice.Label}";
            row.Model.UpdatedAt = DateTimeOffset.Now;
            row.Refresh();
        }
        if (rows.Length > 0) await PersistAsync();
        StatusMessage = rows.Length == 0
            ? "没有勾选任务。"
            : $"已将 {rows.Length} 条任务修改为{SelectedJobStatusChoice.Label}。";
        AppendActivityLog(StatusMessage);
    }

    private async Task AssignCheckedToCurrentAccountAsync()
    {
        if (!HasActiveWeixinAccount)
        {
            StatusMessage = "请先在左侧选择视频号账号。";
            return;
        }
        var rows = VisibleJobs.Where(row => row.IsChecked).ToArray();
        foreach (var row in rows)
        {
            row.Model.AccountId = _activeWeixinAccountId;
            row.Model.AccountName = ActiveWeixinAccountName;
            row.Model.AccountSessionDirectory = _activeWeixinAccountSessionDirectory;
            row.Model.UpdatedAt = DateTimeOffset.Now;
            row.Refresh();
        }
        if (rows.Length > 0)
        {
            await PersistAsync();
            RefreshVisibleJobs(rows[0].Id);
        }
        StatusMessage = rows.Length == 0
            ? "没有勾选任务。"
            : $"已将 {rows.Length} 条任务归属到账号：{ActiveWeixinAccountName}。";
        AppendActivityLog(StatusMessage);
    }

    private async Task ResetCheckedJobsAsync()
    {
        var rows = VisibleJobs.Where(row => row.IsChecked).ToArray();
        foreach (var row in rows)
        {
            row.Model.Status = PublishJobStatus.Pending;
            row.Model.StatusMessage = "已批量重置为待执行";
            ResetFailedStepStates(row.Model);
            row.Model.UpdatedAt = DateTimeOffset.Now;
            row.Refresh();
        }
        if (rows.Length > 0) await PersistAsync();
        StatusMessage = rows.Length == 0 ? "没有勾选任务。" : $"已重置 {rows.Length} 条任务。";
        AppendActivityLog(StatusMessage);
    }

    private async Task RemoveCheckedJobsAsync()
    {
        var targets = VisibleJobs.Where(row => row.IsChecked).Select(row => row.Model).ToArray();
        if (targets.Length == 0)
        {
            StatusMessage = "没有勾选任务。";
            AppendActivityLog(StatusMessage);
            return;
        }

        if (IsKuaishouPlatform)
        {
            await DeleteCheckedKuaishouProjectsAsync(targets);
            return;
        }

        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            "确认删除勾选",
            $"确认从队列移出 {targets.Length} 条任务？项目文件不会删除。",
            460,
            180);
        if (!confirmed)
            return;

        foreach (var job in targets)
            _jobs.Remove(job);
        await PersistAsync();
        RefreshVisibleJobs();
        StatusMessage = $"已从队列移出 {targets.Length} 条任务，项目文件未删除。";
        AppendActivityLog(StatusMessage);
    }

    private async Task DeleteCheckedKuaishouProjectsAsync(PublishJob[] targets)
    {
        var workspace = DraftProjectDirectory;
        var key = CurrentKuaishouRunKey();
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var confirmed = await ConfirmDialog.ShowAsync(
            owner,
            "确认删除勾选",
            $"确认删除勾选的 {targets.Length} 部剧？将删除对应文件夹，未上传成功的派单会在删除后通知 XINGE 释放。",
            520,
            220);
        if (!confirmed)
            return;
        if (!string.Equals(key, CurrentKuaishouRunKey(), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(workspace, DraftProjectDirectory, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "当前账号或工作目录已切换，请重新勾选后删除。";
            return;
        }
        if (!await _ksSettleImportDeletionGate.WaitAsync(0))
        {
            StatusMessage = "快手正在导入或恢复派单，请稍后再删除。";
            return;
        }
        try
        {
            lock (_kuaishouRunGate)
            {
                if (key is null || _kuaishouAccountRuns.ContainsKey(key))
                {
                    StatusMessage = "该账号正在执行队列，请先停止后再删除项目。";
                    return;
                }
                _ksSettleDeletionKey = key;
            }
            await DeleteIdleKuaishouProjectsAsync(workspace, targets);
        }
        finally
        {
            lock (_kuaishouRunGate)
                _ksSettleDeletionKey = null;
            _ksSettleImportDeletionGate.Release();
        }
    }

    private async Task DeleteIdleKuaishouProjectsAsync(string workspace, IReadOnlyList<PublishJob> targets)
    {
        var removed = new List<(PublishJob Job, XingeDeletedAssignment? Release, KuaishouCheckedProjectDeletion.StagedRemoval Files)>();
        var deletedDirectories = 0;
        var errors = new List<string>();
        var outbox = YunfanXingeDispatchService.DeletedAssignments;
        foreach (var job in targets)
        {
            XingeDeletedAssignment? prepared = null;
            KuaishouCheckedProjectDeletion.Plan? plan = null;
            try
            {
                if (!_jobs.Contains(job) || job.Status == PublishJobStatus.Running)
                    throw new InvalidOperationException("任务正在执行或已移出队列。");
                plan = KuaishouCheckedProjectDeletion.Resolve(workspace, job.ProjectDirectory);
                if (plan.Refusal is not null)
                    throw new InvalidOperationException(plan.Refusal);

                var release = BuildKuaishouDeletionRelease(job);
                if (release is not null)
                {
                    outbox.Prepare(release);
                    prepared = release;
                }
                var files = await Task.Run(() => KuaishouCheckedProjectDeletion.Stage(workspace, plan));
                foreach (var path in plan.Directories)
                    KuaishouWorkspaceProjects.Invalidate(path);

                _jobs.Remove(job);
                removed.Add((job, release, files));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (prepared is not null && plan is not null && plan.Directories.All(Directory.Exists))
                {
                    try { outbox.Cancel(prepared); }
                    catch (Exception cancel) when (cancel is IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"{job.ProjectName}：{cancel.Message}");
                    }
                }
                errors.Add($"{job.ProjectName}：{ex.Message}");
            }
        }

        var pending = 0;
        if (removed.Count > 0)
        {
            try
            {
                await PersistAsync();
            }
            catch (Exception ex)
            {
                _jobs.AddRange(removed.Select(item => item.Job));
                foreach (var (job, release, files) in removed)
                {
                    try
                    {
                        await Task.Run(files.Restore);
                        if (release is not null)
                            outbox.Cancel(release);
                    }
                    catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                    {
                        AppendActivityLog($"恢复「{job.ProjectName}」失败：{restore.Message}");
                    }
                }
                RefreshVisibleJobs();
                StatusMessage = $"快手队列删除尚未保存，未释放派单：{ex.Message}";
                AppendActivityLog(StatusMessage);
                return;
            }

            foreach (var (job, release, files) in removed)
            {
                _jobRowCache.Remove(job.Id);
                try
                {
                    await Task.Run(files.Purge);
                    deletedDirectories += files.Count;
                }
                catch (Exception purge) when (purge is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{job.ProjectName}：暂存目录清理失败。{purge.Message}");
                }
                if (release is null)
                    continue;
                pending++;
                try { outbox.ConfirmDeleted(release); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{job.ProjectName}：派单释放待恢复。{ex.Message}");
                }
            }
        }

        RefreshVisibleJobs();
        StatusMessage = $"已删除 {removed.Count} 部剧，共 {deletedDirectories} 个文件夹";
        if (pending > 0)
            StatusMessage += $"，{pending} 条派单待 XINGE 确认释放";
        if (errors.Count > 0)
            StatusMessage += $"，{errors.Count} 项异常";
        AppendActivityLog(StatusMessage);
        foreach (var error in errors.Take(5))
            AppendActivityLog($"删除异常：{error}");
    }

    private static XingeDeletedAssignment? BuildKuaishouDeletionRelease(PublishJob job)
    {
        var marker = KsSettleMarker.Read(job.ProjectDirectory);
        if (marker is null && File.Exists(Path.Combine(job.ProjectDirectory, KsSettleAutoPublishRecovery.MarkerFileName)))
            throw new InvalidOperationException("无法读取派单记录，请核对项目后再删除。");
        if (marker is not { AssignmentId: > 0 })
            return null;
        var preparationOnly = marker.Steps is { Length: > 0 } &&
            !marker.Steps.Contains("upload_series", StringComparer.OrdinalIgnoreCase);
        if (!preparationOnly && marker.FinalStatus == "success")
            return null;

        var upload = KuaishouArtifactColumnStatusReader.ReadUploadDeletionState(job.ProjectDirectory,
            job.Platform == PublishPlatform.KuaishouEnterpriseRevenue);
        if (upload == KuaishouUploadDeletionState.Submitted)
            return null;
        if (upload == KuaishouUploadDeletionState.Unconfirmed)
            throw new InvalidOperationException("上传结果待确认，请先核对平台记录后再删除。");

        var scope = string.IsNullOrWhiteSpace(marker.ConnectionScope)
            ? YunfanXingeDispatchService.CurrentDeletionScope() : marker.ConnectionScope;
        return new(marker.AssignmentId, job.AccountId, scope,
            string.IsNullOrWhiteSpace(marker.SeriesId) ? job.ProjectName : marker.SeriesId, job.ProjectDirectory, job.Id);
    }

    private async Task RunRunnableAsync()
    {
        var now = DateTimeOffset.Now;
        var rows = VisibleJobs
            .Where(row => PublishSchedulePolicy.CanRunNow(row.Model, now))
            .Where(row => _coordinator.GetAdapter(row.Platform).IsAvailable)
            .OrderBy(row => PipelinePreferUploadWhenReady ? ResolveUploadPriority(row.Model) : 0)
            .ThenBy(row => row.Model.ScheduledAt ?? row.Model.CreatedAt)
            .ToArray();
        await RunRowsAsync(rows, clearSchedule: true);
    }

    private static int ResolveUploadPriority(PublishJob job)
    {
        if (job.Kind != PublishJobKind.Series)
            return 1;
        if (!string.IsNullOrWhiteSpace(job.ConfigPath) && File.Exists(job.ConfigPath))
            return 0;
        if (!Directory.Exists(job.ProjectDirectory))
            return 1;
        return new[] { "weixin-channel-autogen.json", "weixin-channel-submit.json", "weixin-channel-config.json" }
            .Any(name => File.Exists(Path.Combine(job.ProjectDirectory, name))) ? 0 : 1;
    }

    private async Task RetryFailedAsync()
    {
        var rows = VisibleJobs.Where(IsRetryableUpload).ToArray();
        var storyboardRows = rows.Where(IsStoryboardFailure).ToArray();
        if (storyboardRows.Length > 0 && !await RetryStoryboardRowsAsync(storyboardRows))
            return;
        rows = rows.Except(storyboardRows).ToArray();
        if (rows.Length == 0 && storyboardRows.Length > 0)
            return;
        await RunRowsAsync(rows, clearSchedule: true);
    }

    private async Task RunRowsAsync(IReadOnlyList<PublishJobRowViewModel> rows, bool clearSchedule)
    {
        if (_jobScope == PublishJobScope.Weixin)
        {
            rows = rows.Where(row => row.Model.Status is PublishJobStatus.Pending or PublishJobStatus.Failed).ToArray();
            if (rows.Count == 0)
            {
                StatusMessage = "没有待执行或失败的剧集任务。";
                return;
            }
            if (rows.Any(row => !BindEmbeddedWeixinJobAccount(row.Model)))
                return;
        }
        if (rows.Count == 0)
            return;

        await RunBusyAsync(async cancellationToken =>
        {
            try
            {
                if (!await ExecuteQueueRowsAsync(rows, clearSchedule, cancellationToken))
                    StatusMessage = "已取消剧集队列执行。";
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "批量执行已停止，未开始的任务仍保留在队列中。";
            }
            catch (WeixinSeriesApiQuotaExceededException ex)
            {
                StatusMessage = $"视频号提审额度已用完，已停止本批任务。{ex.Message}";
                AppendActivityLog(StatusMessage);
            }
        });
    }

    private async Task<bool> ExecuteQueueRowsAsync(IReadOnlyList<PublishJobRowViewModel> rows, bool clearSchedule,
        CancellationToken cancellationToken, bool storyboardPrepared = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_confirmEmbeddedWeixinQueue is { } confirmQueue && !await confirmQueue(rows.Count))
            return false;

        for (var index = 0; index < rows.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StatusMessage = $"批量执行 {index + 1}/{rows.Count}：{rows[index].ProjectName}";
            AppendActivityLog(StatusMessage);
            await ExecuteJobAsync(rows[index], clearSchedule, cancellationToken, storyboardPrepared);
        }

        return true;
    }

    private async Task ExecuteJobAsync(
        PublishJobRowViewModel row,
        bool clearSchedule,
        CancellationToken cancellationToken,
        bool storyboardPrepared = false)
    {
        var job = row.Model;
        var adapter = _coordinator.GetAdapter(job.Platform);
        if (!adapter.IsAvailable)
        {
            job.Status = PublishJobStatus.Blocked;
            job.StatusMessage = adapter.AvailabilityMessage;
            row.Refresh();
            StatusMessage = adapter.AvailabilityMessage;
            await PersistAsync(cancellationToken);
            return;
        }

        if (clearSchedule)
            job.ScheduledAt = null;
        job.AttemptCount++;
        job.LastStartedAt = DateTimeOffset.Now;
        job.Status = PublishJobStatus.Running;
        job.StatusMessage = "正在启动发布流程…";
        job.UpdatedAt = DateTimeOffset.Now;
        row.Refresh();
        await PersistAsync(cancellationToken);
        _activityLogProject = job.ProjectName;

        var progress = new Progress<string>(message =>
        {
            job.StatusMessage = message;
            row.Refresh();
            StatusMessage = $"[{job.ProjectName}] {message}";
            AppendActivityLog(StatusMessage);
        });
        var uploadLabel = job.Kind == PublishJobKind.Series ? "上传剧集" : "素材发表";
        var preparingStoryboard = false;

        try
        {
            if (!storyboardPrepared && IsStoryboardJob(job) && PipelineStoryboardRecordingEnabled)
            {
                preparingStoryboard = true;
                await RunStoryboardStepAsync(job.ProjectDirectory, job, row, GetStoryboardOptions(), cancellationToken);
                preparingStoryboard = false;
            }
            if (_prepareEmbeddedWeixinSession is { } prepareSession)
            {
                await prepareSession(job.AccountId, cancellationToken);
            }
            await UpdateStepStateAsync(job, row, "weixin-upload", uploadLabel, PublishJobStepStatus.Running, "正在执行");
            string? apiStatus = null;
            if (adapter is WeixinChannelPublishAdapter weixin && job.Kind == PublishJobKind.Series &&
                WeixinPublishOptions.FromJob(job).SeriesUploadMode != WeixinSeriesUploadMode.Browser)
            {
                var result = await weixin.RunSeriesApiAsync(job, progress, confirm: null, cancellationToken);
                apiStatus = WeixinChannelPublishAdapter.DescribeApiResult(result);
                if (result is WeixinSeriesApiResult.Uploaded or WeixinSeriesApiResult.Cancelled)
                {
                    await UpdateStepStateAsync(job, row, "weixin-upload", uploadLabel, PublishJobStepStatus.Pending, apiStatus);
                    job.Status = PublishJobStatus.Pending;
                    job.StatusMessage = apiStatus;
                    StatusMessage = $"[{job.ProjectName}] {apiStatus}";
                    AppendActivityLog(StatusMessage);
                    return;
                }
            }
            else
                await adapter.RunAsync(job, progress, cancellationToken);
            await UpdateStepStateAsync(job, row, "weixin-upload", uploadLabel, PublishJobStepStatus.Succeeded, apiStatus ?? "执行完成");
            job.Status = PublishJobStatus.Succeeded;
            job.StatusMessage = apiStatus ?? "发布流程执行完成";
            StatusMessage = $"[{job.ProjectName}] {apiStatus ?? "发布完成"}";
            AppendActivityLog(StatusMessage);
            if (PipelineSyncManagementAfterUpload)
                await TrySyncManagementAsync(job, row, "是", CancellationToken.None);
            if (PipelineAutoArchiveAfterUpload && job.Kind == PublishJobKind.Series)
                await TryArchivePublishedProjectAsync(job, cancellationToken);
        }
        catch (WeixinSeriesApiQuotaExceededException ex)
        {
            await UpdateStepStateAsync(job, row, "weixin-upload", uploadLabel, PublishJobStepStatus.Pending, ex.Message);
            job.Status = PublishJobStatus.Blocked;
            job.StatusMessage = ex.Message;
            AppendActivityLog($"[{job.ProjectName}] {ex.Message}");
            throw;
        }
        catch (WeixinSeriesSubmissionPendingException ex)
        {
            await UpdateStepStateAsync(job, row, "weixin-upload", uploadLabel, PublishJobStepStatus.Pending, ex.Message);
            job.Status = PublishJobStatus.Blocked;
            job.StatusMessage = ex.Message;
            StatusMessage = $"[{job.ProjectName}] {ex.Message}";
            AppendActivityLog(StatusMessage);
        }
        catch (OperationCanceledException)
        {
            if (!preparingStoryboard)
                await UpdateStepStateAsync(job, row, "weixin-upload", uploadLabel, PublishJobStepStatus.Pending, "已停止，可继续执行");
            job.Status = PublishJobStatus.Pending;
            job.StatusMessage = "已停止，可继续执行";
            StatusMessage = $"[{job.ProjectName}] 已停止";
            AppendActivityLog(StatusMessage);
        }
        catch (Exception ex)
        {
            if (!preparingStoryboard)
                await UpdateStepStateAsync(job, row, "weixin-upload", uploadLabel, PublishJobStepStatus.Failed, ex.Message);
            job.Status = PublishJobStatus.Failed;
            job.StatusMessage = ex.Message;
            StatusMessage = $"[{job.ProjectName}] {(preparingStoryboard ? WeixinStoryboardRecordingService.StepLabel : "发布")}失败：{ex.Message}";
            AppendActivityLog(StatusMessage);
        }
        finally
        {
            _activityLogProject = "";
            job.UpdatedAt = DateTimeOffset.Now;
            job.LastCompletedAt = DateTimeOffset.Now;
            row.Refresh();
            await PersistAsync();
        }
    }

    private async Task TryArchivePublishedProjectAsync(PublishJob job, CancellationToken cancellationToken)
    {
        try
        {
            var rootDirectory = Directory.GetParent(job.ProjectDirectory)?.FullName;
            if (string.IsNullOrWhiteSpace(rootDirectory))
                throw new InvalidOperationException("无法确定项目根目录。");
            ArchiveRootDirectory = rootDirectory;
            var scan = await _projectScanner.ScanAsync(rootDirectory, null, cancellationToken);
            var project = scan.Projects.FirstOrDefault(item =>
                string.Equals(Path.GetFullPath(item.SourceProjectDir), Path.GetFullPath(job.ProjectDirectory), StringComparison.OrdinalIgnoreCase));
            if (project is null)
                throw new InvalidOperationException("扫描结果中未找到刚完成上传的项目。");
            AppendActivityLog($"上传完成，开始自动归档：{job.ProjectName}");
            var result = await _projectArchiveService.ArchiveAsync(
                rootDirectory, project, new ProjectArchiveOptions(), cancellationToken);
            if (!result.Ok)
                throw new InvalidOperationException(result.Message);
            job.ProjectDirectory = result.ArchiveProjectDir;
            job.StatusMessage = $"发布完成并已归档：{result.Message}";
            AppendActivityLog(job.StatusMessage);
            RefreshArchivedProjects();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            job.StatusMessage = $"发布完成；自动归档失败：{ex.Message}";
            AppendActivityLog(job.StatusMessage);
        }
    }

    private async Task OpenLoginAsync()
    {
        if (IsKuaishouPlatform)
        {
            await OpenKuaishouManagementPlatformAsync();
            return;
        }

        if (SelectedJob is null)
            return;

        var job = SelectedJob.Model;
        var adapter = _coordinator.GetAdapter(job.Platform);
        if (!adapter.IsAvailable)
        {
            StatusMessage = adapter.AvailabilityMessage;
            return;
        }

        await RunBusyAsync(async cancellationToken =>
        {
            StatusMessage = $"[{job.ProjectName}] 已打开登录窗口，关闭浏览器后返回助手。";
            try
            {
                await adapter.OpenLoginAsync(job, cancellationToken);
                StatusMessage = $"[{job.ProjectName}] 登录窗口已关闭，登录态已保存。";
            }
            catch (OperationCanceledException)
            {
                StatusMessage = $"[{job.ProjectName}] 登录操作已停止。";
            }
            catch (Exception ex)
            {
                StatusMessage = $"[{job.ProjectName}] 打开登录窗口失败：{ex.Message}";
            }
        });
    }

    private PublishJob? ResolveOperatorPlatformJob()
    {
        if (_activeGlobalAccount is not null)
        {
            return new PublishJob
            {
                Platform = SelectedPlatform.Value,
                AccountId = _activeGlobalAccount.Id,
                AccountName = _activeGlobalAccount.Name,
                ConfigPath = ResolveGlobalConfigPath(_activeGlobalAccount, SelectedPlatform.Value),
                ProjectDirectory = DraftProjectDirectory,
                ProjectName = string.IsNullOrWhiteSpace(_activeGlobalAccount.Name) ? "经营者管理平台" : _activeGlobalAccount.Name,
            };
        }
        if (SelectedJob?.Model is { } selected && selected.Platform == SelectedPlatform.Value &&
            (SelectedAccount is null || string.Equals(selected.AccountId, SelectedAccount.Model.Id, StringComparison.OrdinalIgnoreCase)))
            return selected;
        var account = SelectedAccount?.Model;
        if (account is null)
            return null;
        return new PublishJob
        {
            Platform = SelectedPlatform.Value,
            AccountId = account.Id,
            AccountName = account.Name,
            ConfigPath = string.IsNullOrWhiteSpace(account.BaseConfigPath) ? DraftConfigPath : account.BaseConfigPath,
            ProjectDirectory = DraftProjectDirectory,
            ProjectName = string.IsNullOrWhiteSpace(account.Name) ? "经营者管理平台" : account.Name,
        };
    }

    private Task OpenKuaishouManagementPlatformAsync(KuaishouOperatorPortal? portal = null)
    {
        var job = ResolveOperatorPlatformJob();
        if (job is null)
        {
            StatusMessage = "请先选择账号后再打开经营者管理平台。";
            return Task.CompletedTask;
        }
        return OpenKuaishouManagementPlatformAsync(job, portal, showLoginReminder: portal != KuaishouOperatorPortal.Native);
    }

    internal Task OpenKuaishouManagementPlatformAsync(PublishJob job, KuaishouOperatorPortal? portal, string? nickname = null, bool showLoginReminder = true)
    {
        KuaishouOperatorPortal selectedPortal;
        try
        {
            selectedPortal = portal ?? KuaishouPersonalConfig.Load(job).ResolveUploadPortal();
        }
        catch (Exception ex)
        {
            StatusMessage = $"读取快手发布配置失败：{ex.Message}";
            AppendActivityLog(StatusMessage);
            return Task.CompletedTask;
        }

        var key = ManagementBrowserKey(job, selectedPortal);
        var accountName = string.IsNullOrWhiteSpace(job.AccountName) ? job.ProjectName : job.AccountName.Trim();
        var platformName = selectedPortal == KuaishouOperatorPortal.Native ? "新平台" : "旧平台";
        var adapter = _coordinator.GetAdapter(job.Platform);
        if (!adapter.IsAvailable)
        {
            StatusMessage = adapter.AvailabilityMessage;
            return Task.CompletedTask;
        }

        void Report(string message)
        {
            if (_shuttingDown)
                return;
            var line = $"「{accountName}」{platformName}{message}";
            var active = IsKuaishouPlatform ? ResolveOperatorPlatformJob() : null;
            if (active is not null && ManagementBrowserKey(active, selectedPortal) == key)
                StatusMessage = line;
            AppendActivityLog(line);
        }

        var lifetime = _managementBrowserLifetime.Token;
        var browseOnly = IsKuaishouPublishRunning(job.AccountId, job.Platform);
        KuaishouOperatorLoginStatus? logoutStatus = null;
        var progress = new Progress<KuaishouOperatorLoginStatus>(status =>
        {
            if (status is KuaishouOperatorLoginStatus.LoggedOut or KuaishouOperatorLoginStatus.LogoutNewerStateKept)
                logoutStatus = status;
            if (status is KuaishouOperatorLoginStatus.NewerStateKept
                or KuaishouOperatorLoginStatus.LoggedOut or KuaishouOperatorLoginStatus.LogoutNewerStateKept)
                KsSettleLogins.Invalidate(job.AccountId, KsSettleEdition(job.Platform));
            if (status is KuaishouOperatorLoginStatus.Verifying or KuaishouOperatorLoginStatus.RetryingVerification)
                ScanStatus[job.AccountId] = "验证中";
            else ScanStatus.Remove(job.AccountId);
            ScanChanged?.Invoke(job.AccountId);
            Report(status switch
            {
                KuaishouOperatorLoginStatus.Browsing => "队列执行中，本窗口仅供浏览，登录变更不会保存到本机。",
                KuaishouOperatorLoginStatus.Verifying => "正在核验扫码账号…",
                KuaishouOperatorLoginStatus.SavedElsewhere => "登录态已保存到所选档案，原档案未替换。",
                KuaishouOperatorLoginStatus.Cancelled => "已取消本次保存。",
                KuaishouOperatorLoginStatus.StateMissing => "当前工作区未找到该账号的登录态文件，请扫码登录。",
                KuaishouOperatorLoginStatus.StateUnreadable => "无法加载本地登录态，已保留原文件，请扫码登录。",
                KuaishouOperatorLoginStatus.ScanRequired => "快手要求登录，请在窗口内扫码。",
                KuaishouOperatorLoginStatus.AccountMismatch => "扫码账号不匹配，请切换到当前选中的快手账号后重试。",
                KuaishouOperatorLoginStatus.RetryingVerification => "正在重新核对扫码账号，请保持网页打开，等提示登录态已保存后再关窗。",
                KuaishouOperatorLoginStatus.AccountUnverified => "账号核验未通过，登录态未保存。请检查账号配置和网络后刷新快手页面。",
                KuaishouOperatorLoginStatus.Saved => "登录态已保存，可以继续执行队列。",
                KuaishouOperatorLoginStatus.NewerStateKept => "账号已确认，已保留更新的本地登录态。",
                KuaishouOperatorLoginStatus.OtherPortalOpened => "被快手跳转到了另一个入口。请使用对应的旧平台或新平台按钮确认登录。",
                KuaishouOperatorLoginStatus.LoggedOut => "已退出登录，本机登录态已清除。请重新扫码登录。",
                KuaishouOperatorLoginStatus.LogoutNewerStateKept => "当前窗口已退出，已保留更新的本机登录态。",
                _ => "",
            });
        });

        lock (_managementBrowserGate)
        {
            if (_managementBrowsers.TryGetValue(key, out var running) && !running.IsCompleted)
            {
                Report("已打开，请在该浏览器窗口中操作。");
                return Task.CompletedTask;
            }
            Report("正在打开，确认登录后会自动保存登录态。");
            _managementBrowsers[key] = Task.Run(async () =>
            {
                try
                {
                    if (showLoginReminder && !await Dispatcher.UIThread.InvokeAsync(() => AllowScanAsync(accountName, lifetime)))
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => Report("已取消打开。"));
                        return;
                    }
                    string? approvedUid = null;
                    var saved = await _kuaishouSessionService.OpenInteractiveAsync(job, selectedPortal, progress,
                        async (scan, stamp, ct) =>
                        {
                            var result = await Dispatcher.UIThread.InvokeAsync(() =>
                                ChooseScanAsync(job, scan, stamp, ct, approvedUid));
                            if (result?.AccountId == job.AccountId) approvedUid = scan.Identity.UserId;
                            return result;
                        }, lifetime, () => browseOnly || IsKuaishouPublishRunning(job.AccountId, job.Platform));
                    await Dispatcher.UIThread.InvokeAsync(() => Report(saved
                        ? "窗口已关闭，登录态已保存。"
                        : logoutStatus switch
                        {
                            KuaishouOperatorLoginStatus.LoggedOut => "窗口已关闭，登录态已清除。下次打开请扫码登录。",
                            KuaishouOperatorLoginStatus.LogoutNewerStateKept => "窗口已关闭，已保留更新的本机登录态。",
                            _ => "窗口已关闭，登录态未更新。",
                        }));
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (OperationCanceledException)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Report("确认已超时，未保存本次扫码。"));
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Report($"打开失败：{ex.Message}"));
                }
                finally
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        ScanStatus.Remove(job.AccountId);
                        ScanChanged?.Invoke(job.AccountId);
                    });
                    lock (_managementBrowserGate)
                        _managementBrowsers.Remove(key);
                }
            });
        }
        return Task.CompletedTask;
    }

    private static string ManagementBrowserKey(PublishJob job, KuaishouOperatorPortal portal)
    {
        var account = job.AccountId?.Trim() ?? string.Empty;
        if (account.Length == 0)
            account = string.IsNullOrWhiteSpace(job.ConfigPath) ? job.ProjectName?.Trim() ?? string.Empty : job.ConfigPath.Trim();
        return account + "|" + job.Platform;
    }

    private async Task RemoveSelectedAsync()
    {
        if (SelectedJob is null)
            return;

        var name = SelectedJob.ProjectName;
        _jobs.Remove(SelectedJob.Model);
        await PersistAsync();
        RefreshVisibleJobs();
        StatusMessage = $"已从独立队列移除：{name}（项目文件未删除）";
    }

    private async Task ResetSelectedJobAsync()
    {
        if (SelectedJob is null) return;
        var job = SelectedJob.Model;
        job.Status = PublishJobStatus.Pending;
        job.StatusMessage = "已重置为待执行";
        ResetFailedStepStates(job);
        job.UpdatedAt = DateTimeOffset.Now;
        SelectedJob.Refresh();
        await PersistAsync();
        StatusMessage = $"已重置任务状态：{job.ProjectName}";
        AppendActivityLog(StatusMessage);
        NotifyCommands();
    }

    private static void ResetFailedStepStates(PublishJob job)
    {
        EnsureStepStates(job);
        foreach (var step in WeixinPublishQueueSteps.ActiveStates(job).Where(step => step.Status is PublishJobStepStatus.Failed or PublishJobStepStatus.Running))
        {
            step.Status = PublishJobStepStatus.Pending;
            step.Message = "已重置为待执行";
            step.UpdatedAt = DateTimeOffset.Now;
        }
    }

    private async Task RunBusyAsync(Func<CancellationToken, Task> action)
    {
        if (IsBusy || _shuttingDown)
            return;
        if (_canStartEmbeddedWeixinWork?.Invoke() == false)
        {
            StatusMessage = "有其他视频号任务正在运行，请等任务结束后再操作。";
            return;
        }
        if (_jobScope == PublishJobScope.Weixin && !HasActiveWeixinAccount)
        {
            StatusMessage = "请先在左侧选择视频号账号。";
            return;
        }

        IsBusy = true;
        _operationCts = new CancellationTokenSource();
        NotifyCommands();
        try
        {
            await action(_operationCts.Token);
        }
        finally
        {
            _operationCts.Dispose();
            _operationCts = null;
            IsBusy = false;
            NotifyCommands();
        }
    }

    public void Stop()
    {
        _operationCts?.Cancel();
        var key = CurrentKuaishouRunKey();
        if (key is null)
            return;
        lock (_kuaishouRunGate)
        {
            if (_kuaishouAccountRuns.TryGetValue(key, out var cts))
                cts.Cancel();
        }
    }

    public void Shutdown()
    {
        _releaseDispatcher?.Stop();
        _scheduleTimer.Stop();
        _interactionService.RequestChanged -= OnInteractionRequestChanged;
        CancellationTokenSource[] runs;
        lock (_kuaishouRunGate)
        {
            _shuttingDown = true;
            runs = _kuaishouAccountRuns.Values.Distinct().ToArray();
        }
        _operationCts?.Cancel();
        _managementBrowserLifetime.Cancel();
        foreach (var run in runs)
        {
            try { run.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public async Task ShutdownAsync()
    {
        var dispatchStopping = _releaseDispatcher?.StopForExitAsync() ?? Task.CompletedTask;
        Shutdown();
        await Initialization;
        await dispatchStopping;
        _scheduleTimer.Stop();
        Task[] browsers;
        lock (_managementBrowserGate) browsers = _managementBrowsers.Values.ToArray();
        await Task.WhenAll(browsers);
        while (HasRunningWork())
            await Task.Delay(50);
        await PersistAsync();
    }

    internal bool HasRunningWork()
    {
        lock (_kuaishouRunGate)
            return IsBusy || _kuaishouAccountRuns.Count > 0;
    }

    private void OnInteractionRequestChanged(WorkflowInteractionRequest? request)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _currentInteractionRequest = request;
            HasInteractionRequest = request is not null;
            InteractionTitle = request is null ? "人工介入" : $"人工介入 · {request.DisplayName}";
            InteractionMessage = request?.Message ?? string.Empty;
            if (request is not null)
                StatusMessage = $"等待人工处理：{request.DisplayName}";
            NotifyCommands();
        });
    }

    private bool CanResolveInteraction(string decision) =>
        _currentInteractionRequest?.Options.Contains(decision, StringComparer.Ordinal) == true;

    private void ResolveInteraction(string decision)
    {
        if (!_interactionService.TryResolve(decision))
            return;
        StatusMessage = decision switch
        {
            "manual" => "已切换到人工接管，请在浏览器完成处理后点击继续。",
            "resume" => "已提交继续执行。",
            "skip_video" => "已提交跳过当前视频。",
            "skip_project" => "已提交跳过当前项目。",
            "stop" => "已提交停止任务。",
            _ => $"已提交人工处理决策：{decision}",
        };
    }

    private void KickKuaishouScheduledShelf()
    {
        if (Interlocked.CompareExchange(ref _scheduledShelfGate, 1, 0) != 0)
            return;
        var accounts = _globalAccounts
            .Where(account => !string.IsNullOrWhiteSpace(account.Id))
            .Select(account => (account.Id, account.Name, account.KuaishouAccountEdition))
            .ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                await RunDueKuaishouScheduledShelvesAsync(accounts);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppendActivityLog($"定时上架检查失败：{ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _scheduledShelfGate, 0);
            }
        });
    }

    private async Task RunDueKuaishouScheduledShelvesAsync(
        (string Id, string Name, string Edition)[] accounts)
    {
        foreach (var account in accounts)
        {
            if (!KuaishouAccountEdition.TryGetPlatform(account.Edition, out var platform))
                continue;
            var job = new PublishJob
            {
                AccountId = account.Id,
                AccountName = account.Name,
                Platform = platform,
            };
            var config = KuaishouPersonalConfig.Load(job);
            var key = KuaishouRunKey(account.Id, platform);
            var label = string.IsNullOrWhiteSpace(account.Name) ? account.Id : account.Name;
            var lastRun = KuaishouScheduledShelfStateStore.ReadLastRun(config);
            var due = KuaishouScheduledShelfSchedule.IsDue(
                config.ScheduledShelfEnabled,
                config.ScheduledShelfMode,
                config.ScheduledShelfIntervalHours,
                config.ScheduledShelfDailyTime,
                lastRun,
                DateTimeOffset.Now);
            if (!due)
            {
                _scheduledShelfIdleAnnounced.Remove(key);
                continue;
            }

            if (config.ScheduledShelfOnlyWhenIdle && IsKuaishouPublishRunning(account.Id, platform))
            {
                if (_scheduledShelfIdleAnnounced.Add(key))
                    AppendActivityLog($"{label}：定时上架已到点，上传进行中，本轮跳过。");
                continue;
            }

            _scheduledShelfIdleAnnounced.Remove(key);
            KuaishouScheduledShelfStateStore.WriteLastRun(config, DateTimeOffset.Now);
            var progress = new Progress<string>(message =>
            {
                ActivityLogAccountScope.Value = key;
                ActivityLogPlatformScope.Value = platform;
                AppendActivityLog($"{label}：{message}");
            });
            try
            {
                ActivityLogAccountScope.Value = key;
                ActivityLogPlatformScope.Value = platform;
                AppendActivityLog($"{label}：开始定时上架，筛选已下架且发布成功的短剧。");
                await _scheduledShelfService.RunAsync(job, progress, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ActivityLogAccountScope.Value = key;
                ActivityLogPlatformScope.Value = platform;
                AppendActivityLog($"{label}：定时上架失败：{ex.Message}");
            }
            finally
            {
                ActivityLogAccountScope.Value = null;
                ActivityLogPlatformScope.Value = null;
            }
        }
    }

    private async void OnScheduleTimerTick(object? sender, EventArgs e)
    {
        if (!Initialization.IsCompletedSuccessfully)
            return;
        if (IsKuaishouPlatform)
            RefreshKuaishouTodayUploadCount();
        KickKuaishouScheduledShelf();
        if (_scheduleTickRunning || IsBusy)
            return;

        var dueJobs = _jobs
            .Where(job => PublishSchedulePolicy.IsDue(job, DateTimeOffset.Now))
            .Where(job => YunfanFeatures.WeixinAssistantEnabled || job.Platform != PublishPlatform.WeixinChannel)
            .OrderBy(job => job.ScheduledAt)
            .ToArray();
        if (dueJobs.Length == 0)
            return;

        _scheduleTickRunning = true;
        try
        {
            var rows = dueJobs.Select(job =>
                VisibleJobs.FirstOrDefault(row => row.Id == job.Id) ?? new PublishJobRowViewModel(job)).ToArray();
            StatusMessage = $"检测到 {rows.Length} 条到期任务，开始自动执行。";
            await RunRowsAsync(rows, clearSchedule: true);
            RefreshVisibleJobs(SelectedJob?.Id);
        }
        finally
        {
            _scheduleTickRunning = false;
        }
    }

    private async Task PersistAsync(CancellationToken cancellationToken = default)
    {
        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _store.SaveAsync(_jobs, _persistJobScope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private async Task LoadSelectedProjectEpisodesAsync(PublishJobRowViewModel? row)
    {
        _episodeLoadCts?.Cancel();
        _episodeLoadCts?.Dispose();
        _episodeLoadCts = new CancellationTokenSource();
        var cancellationToken = _episodeLoadCts.Token;
        SelectedProjectEpisodes.Clear();
        SelectedEpisode = null;
        if (row is null || row.Model.Kind != PublishJobKind.Series)
        {
            EpisodeListSummary = "请选择上方剧集项目查看剧集";
            return;
        }

        IsEpisodeListLoading = true;
        EpisodeListSummary = $"正在读取《{row.ProjectName}》剧集…";
        if (IsBusy)
        {
            IsEpisodeListLoading = false;
            EpisodeListSummary = "任务执行中，返回队列后暂不读取剧集信息";
            return;
        }
        try
        {
            var paths = await Task.Run(() => ResolveEpisodeVideoPaths(row.ProjectDirectory), cancellationToken);
            if (paths.Count == 0)
            {
                EpisodeListSummary = "未找到剧集视频；请检查项目 videos 目录或源项目目录";
                return;
            }

            using var gate = new SemaphoreSlim(4);
            var tasks = paths.Select(async path =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return await EpisodeRowViewModel.CreateAsync(
                        path,
                        row.UploadStepStatus,
                        row.Model.AttemptCount,
                        cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();
            var episodes = await Task.WhenAll(tasks);
            cancellationToken.ThrowIfCancellationRequested();
            if (SelectedJob?.Id != row.Id) return;
            foreach (var episode in episodes.OrderBy(item => item.EpisodeNumber == 0 ? int.MaxValue : item.EpisodeNumber).ThenBy(item => item.FileName))
                SelectedProjectEpisodes.Add(episode);
            EpisodeListSummary = $"《{row.NewTitle}》共 {SelectedProjectEpisodes.Count} 集";
            SelectedEpisode = SelectedProjectEpisodes.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            // 快速切换项目时丢弃旧项目结果。
        }
        catch (Exception ex)
        {
            EpisodeListSummary = $"读取剧集失败：{ex.Message}";
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested) IsEpisodeListLoading = false;
        }
    }

    private static IReadOnlyList<string> ResolveEpisodeVideoPaths(string projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory)) return [];
        var selected = Path.GetFullPath(projectDirectory);
        var candidates = new List<string>();
        var metadataPath = Path.Combine(selected, "shortdrama-project.json");
        if (File.Exists(metadataPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
                if (document.RootElement.TryGetProperty("workflowProjectDir", out var workflow) &&
                    workflow.ValueKind == JsonValueKind.String && Directory.Exists(workflow.GetString()))
                    candidates.Add(Path.Combine(workflow.GetString()!, "videos"));
            }
            catch (JsonException) { }
        }
        candidates.Add(Path.Combine(selected, "videos"));
        candidates.Add(selected);
        var extensions = new HashSet<string>([".mp4", ".mov", ".m4v", ".mkv", ".avi", ".flv", ".wmv", ".webm"], StringComparer.OrdinalIgnoreCase);
        foreach (var directory in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(directory)) continue;
            var paths = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .Where(path => extensions.Contains(Path.GetExtension(path)))
                .OrderBy(EpisodeRowViewModel.ParseEpisodeNumber)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (paths.Length > 0) return paths;
        }
        return [];
    }

    private void OpenSelectedEpisodeDirectory()
    {
        if (SelectedEpisode is null || !File.Exists(SelectedEpisode.FilePath)) return;
        PlatformPublisher.Desktop.Services.PlatformFileManager.RevealFile(SelectedEpisode.FilePath);
    }

    private void ClearActivityLogs()
    {
        ActivityLogs.Clear();
        ActivityLogRecords.Clear();
        FilteredActivityLogs.Clear();
    }

    private static string ExtractLeadingProject(string message)
    {
        var text = (message ?? "").Trim();
        if (!text.StartsWith('['))
            return "";
        var end = text.IndexOf(']');
        return end > 1 ? text[1..end].Trim() : "";
    }

    private void RefreshFilteredActivityLogs()
    {
        void Refresh()
        {
            FilteredActivityLogs.Clear();
            foreach (var entry in ActivityLogs.Where(MatchesRuntimeLogFilter))
                FilteredActivityLogs.Add(entry);
        }
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    private bool MatchesRuntimeLogFilter(string entry)
    {
        if (RuntimeLogProblemsOnly &&
            !entry.Contains("失败", StringComparison.OrdinalIgnoreCase) &&
            !entry.Contains("错误", StringComparison.OrdinalIgnoreCase) &&
            !entry.Contains("WARN", StringComparison.OrdinalIgnoreCase) &&
            !entry.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(RuntimeLogFilterText) &&
            !entry.Contains(RuntimeLogFilterText.Trim(), StringComparison.CurrentCultureIgnoreCase))
            return false;
        return RuntimeLogScope switch
        {
            "视频号剧集" => entry.Contains("视频号", StringComparison.OrdinalIgnoreCase) || entry.Contains("剧集", StringComparison.OrdinalIgnoreCase),
            "视频号素材" => entry.Contains("素材", StringComparison.OrdinalIgnoreCase) || entry.Contains("发表", StringComparison.OrdinalIgnoreCase),
            "快手个人版" => entry.Contains("快手个人", StringComparison.OrdinalIgnoreCase),
            "快手企业版" => entry.Contains("快手企业", StringComparison.OrdinalIgnoreCase),
            "系统日志" => entry.Contains("系统", StringComparison.OrdinalIgnoreCase) || entry.Contains("服务", StringComparison.OrdinalIgnoreCase),
            _ => true,
        };
    }

    private void PrepareKuaishouLogProjects(IReadOnlyList<string> directories, string accountKey) =>
        StoreKuaishouLogProjects(directories, accountKey, "waiting", replace: true);

    private void AppendKuaishouLogProjects(IReadOnlyList<string> directories, string accountKey) =>
        StoreKuaishouLogProjects(directories, accountKey, "running", replace: false);

    private void StoreKuaishouLogProjects(
        IReadOnlyList<string> directories,
        string accountKey,
        string tone,
        bool replace)
    {
        var projects = new List<KuaishouLogProject>();
        foreach (var directory in directories)
        {
            var normalized = NormalizeLogDirectory(directory);
            var job = _jobs.FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(item.ProjectDirectory) &&
                string.Equals(NormalizeLogDirectory(item.ProjectDirectory), normalized, StringComparison.OrdinalIgnoreCase));
            var name = string.IsNullOrWhiteSpace(job?.ProjectName)
                ? Path.GetFileName(normalized)
                : job.ProjectName;
            projects.Add(new KuaishouLogProject(name, normalized, tone));
        }

        if (!replace && _kuaishouLogsByAccount.TryGetValue(accountKey, out var existing))
            KuaishouLogProject.MergeInto(existing, projects);
        else
            _kuaishouLogsByAccount[accountKey] = projects;
        NotifyKuaishouLogProjectsChanged();
    }

    private void SetKuaishouLogTone(string directory, string tone)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            var directoryCopy = directory;
            var toneCopy = tone;
            Dispatcher.UIThread.Post(() => SetKuaishouLogTone(directoryCopy, toneCopy));
            return;
        }

        var normalized = NormalizeLogDirectory(directory);
        var project = _kuaishouLogsByAccount.Values
            .SelectMany(list => list)
            .FirstOrDefault(item => string.Equals(item.ProjectDirectory, normalized, StringComparison.OrdinalIgnoreCase));
        if (project is null || project.Tone == tone)
            return;
        project.Tone = tone;
        if (CurrentKuaishouRunKey() is { } key &&
            _kuaishouLogsByAccount.TryGetValue(key, out var visible) &&
            visible.Contains(project))
            NotifyKuaishouLogProjectsChanged();
    }

    private void RememberKuaishouProjectLog(string? accountKey, string projectName, string text)
    {
        if (string.IsNullOrWhiteSpace(projectName) || _kuaishouLogsByAccount.Count == 0)
            return;

        if (!string.IsNullOrWhiteSpace(accountKey) &&
            _kuaishouLogsByAccount.TryGetValue(accountKey, out var scoped) &&
            AppendKuaishouProjectLog(scoped, projectName, text))
            return;

        KuaishouLogProject? fallback = null;
        foreach (var projects in _kuaishouLogsByAccount.Values)
        {
            foreach (var project in projects)
            {
                if (!string.Equals(project.ProjectName, projectName, StringComparison.Ordinal))
                    continue;
                if (project.Tone == "running")
                {
                    project.AppendLine(text);
                    return;
                }

                fallback ??= project;
            }
        }

        fallback?.AppendLine(text);
    }

    private static bool AppendKuaishouProjectLog(List<KuaishouLogProject> projects, string projectName, string text)
    {
        var project = projects.FirstOrDefault(item =>
            string.Equals(item.ProjectName, projectName, StringComparison.Ordinal));
        if (project is null)
            return false;
        project.AppendLine(text);
        return true;
    }

    private void NotifyKuaishouLogProjectsChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(NotifyKuaishouLogProjectsChanged);
            return;
        }

        var now = Environment.TickCount64;
        if (now >= _nextKuaishouLogNotifyTick)
        {
            _nextKuaishouLogNotifyTick = now + 250;
            KuaishouLogProjectsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (Interlocked.Exchange(ref _kuaishouLogNotifyPending, 1) == 1)
            return;
        var wait = (int)Math.Max(1, _nextKuaishouLogNotifyTick - now);
        _ = NotifyKuaishouLogProjectsAfterDelayAsync(wait);
    }

    private async Task NotifyKuaishouLogProjectsAfterDelayAsync(int wait)
    {
        try
        {
            await Task.Delay(wait).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _kuaishouLogNotifyPending, 0);
                _nextKuaishouLogNotifyTick = Environment.TickCount64 + 250;
                KuaishouLogProjectsChanged?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _kuaishouLogNotifyPending, 0);
        }
    }

    private static string NormalizeLogDirectory(string directory)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch
        {
            return directory.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private void PostUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private void SetStatusMessage(string message) => PostUi(() => StatusMessage = message);

    partial void OnStatusMessageChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "软件授权联网校验通过")
            return;
        if (_kuaishouQueueStatusVisible)
        {
            HideQueueStatusFromFooter();
            return;
        }

        FooterLogText = value;
    }

    public void PublishActivityNotice(string message) => AppendActivityLog(message);

    private readonly Dictionary<string, string> _lastLogByAccount = new(StringComparer.OrdinalIgnoreCase);
    private string _lastUnaffiliatedLog = "";
    private string _lastOtherAccountId = "";
    private bool _kuaishouQueueStatusVisible;

    /// <summary>
    /// 快手队列页自己的状态条已经显示当前账号上传日志。窗口底部只保留其他账号，避免同一条再出现一次。
    /// </summary>
    public void SetKuaishouQueueStatusVisible(bool visible)
    {
        if (_kuaishouQueueStatusVisible == visible)
            return;
        _kuaishouQueueStatusVisible = visible;
        if (visible)
            HideQueueStatusFromFooter();
        else
            ApplyFooterLogs();
    }

    private void NoteFooterLog(string? accountKey, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (string.IsNullOrWhiteSpace(accountKey))
            _lastUnaffiliatedLog = text;
        else
            _lastLogByAccount[accountKey] = text;

        if (_kuaishouQueueStatusVisible &&
            (IsCurrentAccountLogKey(accountKey) || SameLogProject(text, StatusMessage)))
        {
            HideQueueStatusFromFooter();
            return;
        }

        if (IsCurrentAccountLogKey(accountKey))
        {
            FooterLogText = text;
            return;
        }

        _lastOtherAccountId = accountKey!;
        OtherAccountFooterLogText = text;
    }

    private void HideQueueStatusFromFooter()
    {
        FooterLogText = "";
        if (SameLogProject(OtherAccountFooterLogText, StatusMessage))
            OtherAccountFooterLogText = "";
    }

    private bool IsCurrentAccountLogKey(string? accountKey)
    {
        var currentId = _activeGlobalAccount?.Id ?? "";
        if (string.IsNullOrWhiteSpace(accountKey))
            return true;
        if (string.IsNullOrWhiteSpace(currentId))
            return false;
        return string.Equals(accountKey, currentId, StringComparison.OrdinalIgnoreCase)
            || accountKey.StartsWith(currentId + "|", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameLogProject(string? left, string? right)
    {
        var a = ExtractLeadingProject(StripLogClock(left ?? ""));
        var b = ExtractLeadingProject(StripLogClock(right ?? ""));
        return a.Length > 0 && b.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
    }

    private static string StripLogClock(string text)
    {
        var value = text.Trim();
        if (value.Length >= 10 && value[0] == '[' && value[3] == ':' && value[6] == ':' && value[9] == ']')
            return value[10..].TrimStart();
        return value;
    }

    private void ApplyFooterLogs()
    {
        if (_kuaishouQueueStatusVisible)
        {
            HideQueueStatusFromFooter();
            return;
        }

        var currentId = _activeGlobalAccount?.Id ?? "";
        FooterLogText = "";
        if (!string.IsNullOrWhiteSpace(currentId))
        {
            foreach (var pair in _lastLogByAccount)
            {
                if (IsCurrentAccountLogKey(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                    FooterLogText = pair.Value;
            }
        }

        if (string.IsNullOrWhiteSpace(FooterLogText) && !string.IsNullOrWhiteSpace(_lastUnaffiliatedLog))
            FooterLogText = _lastUnaffiliatedLog;

        OtherAccountFooterLogText = "";
        if (!string.IsNullOrWhiteSpace(_lastOtherAccountId) &&
            !IsCurrentAccountLogKey(_lastOtherAccountId) &&
            _lastLogByAccount.TryGetValue(_lastOtherAccountId, out var other) &&
            !string.IsNullOrWhiteSpace(other))
        {
            OtherAccountFooterLogText = other;
            return;
        }

        foreach (var pair in _lastLogByAccount)
        {
            if (IsCurrentAccountLogKey(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                continue;
            OtherAccountFooterLogText = pair.Value;
        }
    }

    private void AppendActivityLog(string message) => AppendActivityLog(message, null);

    private void AppendActivityLog(string message, string? project)
    {
        if (string.IsNullOrWhiteSpace(project))
            project = ActivityLogProjectScope.Value;
        if (string.IsNullOrWhiteSpace(project))
            project = _activityLogProject;
        if (string.IsNullOrWhiteSpace(project))
            project = ExtractLeadingProject(message);
        var accountKey = ActivityLogAccountScope.Value;
        var record = new ActivityLogRecord
        {
            Text = $"[{DateTime.Now:HH:mm:ss}] {message}",
            ProjectName = project,
            Platform = ActivityLogPlatformScope.Value ?? SelectedPlatform.Value,
            AccountKey = accountKey ?? CurrentKuaishouRunKey(),
        };
        EnqueueActivityLog(accountKey, record);
    }

    private void EnqueueActivityLog(string? accountKey, ActivityLogRecord record)
    {
        var start = false;
        lock (_pendingActivityLogs)
        {
            _pendingActivityLogs.Enqueue((accountKey, record));
            if (_activityLogFlushScheduled == 0)
            {
                _activityLogFlushScheduled = 1;
                start = true;
            }
        }

        if (!start)
            return;
        var wait = (int)Math.Max(0, _nextActivityLogFlushTick - Environment.TickCount64);
        if (wait == 0)
            Dispatcher.UIThread.Post(FlushActivityLogs, DispatcherPriority.Background);
        else
            _ = FlushActivityLogsAfterDelayAsync(wait);
    }

    private async Task FlushActivityLogsAfterDelayAsync(int wait)
    {
        try
        {
            await Task.Delay(wait).ConfigureAwait(false);
            Dispatcher.UIThread.Post(FlushActivityLogs, DispatcherPriority.Background);
        }
        catch (Exception)
        {
            lock (_pendingActivityLogs)
                _activityLogFlushScheduled = 0;
        }
    }

    private void FlushActivityLogs()
    {
        List<(string? AccountKey, ActivityLogRecord Record)> batch;
        lock (_pendingActivityLogs)
        {
            batch = _pendingActivityLogs.ToList();
            _pendingActivityLogs.Clear();
            _activityLogFlushScheduled = 0;
        }

        foreach (var (accountKey, record) in batch)
        {
            ActivityLogs.Add(record.Text);
            ActivityLogRecords.Add(record);
            RememberKuaishouProjectLog(accountKey, record.ProjectName, record.Text);
            NoteFooterLog(accountKey, record.Text);
        }

        while (ActivityLogs.Count > 500)
            ActivityLogs.RemoveAt(0);
        while (ActivityLogRecords.Count > 500)
            ActivityLogRecords.RemoveAt(0);
        if (batch.Count > 0)
        {
            _nextActivityLogFlushTick = Environment.TickCount64 + 200;
            ScheduleFilteredLogRefresh();
        }

        var more = false;
        lock (_pendingActivityLogs)
        {
            if (_pendingActivityLogs.Count > 0 && _activityLogFlushScheduled == 0)
            {
                _activityLogFlushScheduled = 1;
                more = true;
            }
        }

        if (more)
            _ = FlushActivityLogsAfterDelayAsync(200);
    }

    private void ScheduleFilteredLogRefresh()
    {
        if (Interlocked.Exchange(ref _logRefreshPosted, 1) == 1)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _logRefreshPosted, 0);
            RefreshFilteredActivityLogs();
        }, DispatcherPriority.Background);
    }

    public async Task<IReadOnlyList<string>> ArchiveCheckedKuaishouAsync()
    {
        if (!IsKuaishouPlatform)
            return ["当前不是快手分账页面。"];
        var rows = VisibleJobs.Where(row => row.IsChecked && Directory.Exists(row.Model.ProjectDirectory)).ToArray();
        if (rows.Length == 0)
        {
            StatusMessage = "请先勾选要归档的项目。";
            return ["请先勾选要归档的项目。"];
        }

        var workspace = Path.GetFullPath(DraftProjectDirectory);
        if (!Directory.Exists(workspace))
        {
            StatusMessage = "请先选择快手分账工作目录。";
            return ["请先选择快手分账工作目录。"];
        }

        var failures = new List<string>();
        var source = IsKuaishouPersonalPlatform ? "kuaishou_personal" : "kuaishou_enterprise";
        await RunBusyAsync(async cancellationToken =>
        {
            var succeeded = 0;
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var account = FindKuaishouArchiveAccount(row.Model.AccountId);
                    var archiveRoot = KuaishouAccountDirectories.ArchiveRoot(account, row.Model, workspace);
                    AppendActivityLog($"准备归档：{row.ProjectName}");
                    KuaishouWorkspaceProjects.Invalidate(row.Model.ProjectDirectory);
                    await TikTokArchivedProjectService.ArchiveQueueProjectAsync(
                        workspace,
                        row.Model.ProjectDirectory,
                        archiveRoot,
                        preserveWorkflowEpisodes: null,
                        deleteSourceVideos: true,
                        deleteWorkflowVideos: true,
                        deleteMaterialVideos: true,
                        source: source,
                        account: new TikTokAccountProfile
                        {
                            Id = _activeGlobalAccount?.Id ?? row.Model.AccountId,
                            Name = _activeGlobalAccount?.Name ?? row.Model.AccountName,
                        },
                        queuedAt: row.Model.CreatedAt.ToString("O"),
                        uploadCompletedAt: row.Model.LastCompletedAt?.ToString("O"),
                        ct: cancellationToken,
                        useQueueState: false);
                    _jobs.Remove(row.Model);
                    succeeded++;
                    AppendActivityLog($"已归档：{row.ProjectName}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var reason = $"{row.ProjectName}：{ex.Message}";
                    failures.Add(reason);
                    AppendActivityLog($"归档失败：{reason}");
                }
            }

            await PersistAsync(cancellationToken);
            RefreshVisibleJobs();
            RefreshKuaishouTodayUploadCount();
            StatusMessage = failures.Count == 0
                ? $"归档结束：成功 {succeeded}。原视频、转码视频和素材视频已按快手分账规则清理。"
                : $"归档结束：成功 {succeeded}，失败 {failures.Count}。";
            AppendActivityLog(StatusMessage);
        });
        return failures;
    }

    partial void OnKuaishouArchiveIsPersonalChanged(bool value) => RefreshKuaishouArchivedProjects();

    partial void OnKuaishouArchiveFilterTextChanged(string value) =>
        ShowKuaishouArchivedProjects(SelectedArchivedProject?.ProjectKey);

    public void SelectKuaishouArchiveEdition(bool personal) => KuaishouArchiveIsPersonal = personal;

    public void SaveKuaishouArchiveRoot(string directory)
    {
        if (KuaishouArchiveAllAccounts)
            return;
        if (_activeGlobalAccount is null)
        {
            StatusMessage = "请先在左侧选择账号。";
            return;
        }
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            StatusMessage = "请选择有效的归档目录。";
            return;
        }

        var platform = KuaishouArchivePlatform();
        var normalized = Path.GetFullPath(directory);
        var previous = KuaishouAccountDirectories.SavedPaths(_activeGlobalAccount, platform);
        KuaishouAccountDirectories.SetPaths(_activeGlobalAccount, platform, previous.Workspace, normalized);
        try { _globalAccountStore.Update(_activeGlobalAccount); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            KuaishouAccountDirectories.SetPaths(_activeGlobalAccount, platform, previous.Workspace, previous.Archive);
            StatusMessage = $"保存归档目录失败：{ex.Message}";
            return;
        }
        KuaishouArchiveRootText = normalized;
        StatusMessage = $"已保存账号「{_activeGlobalAccount.Name}」的{(KuaishouArchiveIsPersonal ? "个人版" : "企业版")}归档目录：{normalized}";
        AppendActivityLog(StatusMessage);
        RefreshKuaishouArchivedProjects();
        RefreshKuaishouSidebarUploadCounts();
        RefreshKuaishouTodayUploadCount();
    }

    public void RefreshKuaishouArchivedProjects()
    {
        var generation = Interlocked.Increment(ref _archiveListGeneration);
        var selectedKey = SelectedArchivedProject?.ProjectKey;
        var account = _activeGlobalAccount;
        var platform = KuaishouArchivePlatform();
        var all = KuaishouArchiveAllAccounts;
        var scoped = UseKuaishouArchiveAccountScope;
        if (account is null && !all)
        {
            ApplyKuaishouArchivedProjects(generation, selectedKey, "", []);
            return;
        }

        var targets = _globalAccounts
            .Select(candidate => (Account: candidate, Platform: KuaishouAccountEdition.TryGetPlatform(
                candidate.KuaishouAccountEdition, out var edition) ? (PublishPlatform?)edition : null))
            .Where(target => target.Platform.HasValue)
            .Select(target => CreateArchiveTarget(target.Account, target.Platform!.Value,
                ResolveKuaishouWorkRoot(target.Account, target.Platform.Value))).ToArray();
        var current = account is null ? null :
            CreateArchiveTarget(account, platform, ResolveKuaishouWorkRoot(account, platform));
        if (scoped)
        {
            _kuaishouArchivedRows = [];
            ShowKuaishouArchivedProjects(null);
        }
        _ = Task.Run(() =>
        {
            string archiveRoot;
            IReadOnlyList<ArchivedProjectRowViewModel> rows;
            try
            {
                archiveRoot = all || current is null ? "" : ReadArchiveRoot(current);
                if (all)
                {
                    rows = targets.SelectMany(target => ReadArchiveRows(target, ReadArchiveRoot(target), false, true))
                        .DistinctBy(row => row.ArchiveProjectDirectory, StringComparer.OrdinalIgnoreCase)
                        .OrderByDescending(row => row.ArchivedAt)
                        .ToArray();
                }
                else if (current is not null)
                {
                    var shared = scoped && targets.Any(target => target.Job.Platform == platform &&
                        target.Job.AccountId != current.Job.AccountId &&
                        string.Equals(ReadArchiveRoot(target), archiveRoot, StringComparison.OrdinalIgnoreCase));
                    rows = ReadArchiveRows(current, archiveRoot, scoped, !shared).ToArray();
                }
                else
                    rows = [];
            }
            catch (Exception ex)
            {
                archiveRoot = "";
                rows = [];
                PostUi(() => AppendActivityLog($"读取快手归档项目失败：{ex.Message}"));
            }

            PostUi(() => ApplyKuaishouArchivedProjects(generation, selectedKey, archiveRoot, rows));
        });
    }

    private GlobalAccount? FindKuaishouArchiveAccount(string accountId) =>
        _globalAccounts.FirstOrDefault(account => string.Equals(account.Id, accountId, StringComparison.OrdinalIgnoreCase));

    private sealed record KuaishouArchiveTarget(PublishJob Job, GlobalAccount Account);

    private KuaishouArchiveTarget CreateArchiveTarget(GlobalAccount account, PublishPlatform platform, string workspace) =>
        new(new PublishJob
        {
            Platform = platform,
            AccountId = account.Id,
            ConfigPath = ResolveGlobalConfigPath(account, platform),
            ProjectDirectory = workspace,
            ProjectName = "已归档",
        }, account);

    private static string ReadArchiveRoot(KuaishouArchiveTarget target) =>
        KuaishouAccountDirectories.ArchiveRoot(target.Account, target.Job, target.Job.ProjectDirectory);

    private static IEnumerable<ArchivedProjectRowViewModel> ReadArchiveRows(
        KuaishouArchiveTarget target, string root, bool scoped, bool allowUnassigned)
    {
        if (!Directory.Exists(root))
            yield break;
        var workspace = Directory.Exists(target.Job.ProjectDirectory) ? target.Job.ProjectDirectory : root;
        var source = target.Job.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "kuaishou_enterprise" : "kuaishou_personal";
        foreach (var item in TikTokArchivedProjectService.ListBySource(workspace, root, source))
        {
            if (scoped && !TikTokArchivedProjectService.MatchesAccount(item, target.Job.AccountId, target.Account.Name, allowUnassigned))
                continue;
            DateTimeOffset? archivedAt = DateTimeOffset.TryParse(item.ArchivedAt, out var parsed) ? parsed : null;
            var title = FirstArchiveTitle(item);
            yield return new ArchivedProjectRowViewModel(item.ProjectKey, title, item.MetadataPath,
                item.ArchivedSourceDir, item.ArchivedWorkflowDir, archivedAt, 0, 0, item.OriginalTitle,
                string.IsNullOrWhiteSpace(item.NewTitle) ? title : item.NewTitle,
                string.IsNullOrWhiteSpace(item.AccountProfileName) ? target.Account.Name : item.AccountProfileName);
        }
    }

    private void ApplyKuaishouArchivedProjects(
        int generation,
        string? selectedKey,
        string archiveRoot,
        IReadOnlyList<ArchivedProjectRowViewModel> rows)
    {
        if (generation != _archiveListGeneration)
            return;
        _kuaishouArchivedRows = rows;
        KuaishouArchiveRootText = archiveRoot;
        ShowKuaishouArchivedProjects(selectedKey);
    }

    private void ShowKuaishouArchivedProjects(string? selectedKey)
    {
        ArchivedProjects.Clear();
        foreach (var row in _kuaishouArchivedRows)
        {
            if (ArchivedProjectSearch.Matches(
                    KuaishouArchiveFilterText,
                    row.DisplayName,
                    row.OriginalTitle,
                    row.NewTitle,
                    row.AccountName,
                    row.ArchiveProjectDirectory,
                    row.ArchivedSourceDirectory,
                    row.ArchivedWorkflowDirectory))
                ArchivedProjects.Add(row);
        }

        SelectedArchivedProject = string.IsNullOrWhiteSpace(selectedKey)
            ? null
            : ArchivedProjects.FirstOrDefault(item => item.ProjectKey == selectedKey);
        if (SelectedArchivedProject is null && string.IsNullOrWhiteSpace(KuaishouArchiveFilterText))
            SelectedArchivedProject = ArchivedProjects.FirstOrDefault();
        OnPropertyChanged(nameof(ArchivedProjectsSummary));
        OnPropertyChanged(nameof(KuaishouArchivedProjectsSummary));
    }

    private PublishPlatform KuaishouArchivePlatform() =>
        KuaishouArchiveIsPersonal
            ? PublishPlatform.KuaishouPersonalRevenue
            : PublishPlatform.KuaishouEnterpriseRevenue;

    private PublishJob CreateKuaishouArchiveJob(PublishPlatform platform, string projectName) => new()
    {
        Platform = platform,
        AccountId = _activeGlobalAccount?.Id ?? string.Empty,
        ConfigPath = ResolveGlobalConfigPath(_activeGlobalAccount, platform),
        ProjectDirectory = ResolveKuaishouWorkRoot(_activeGlobalAccount, platform),
        ProjectName = projectName,
    };

    public async Task RestoreSelectedKuaishouArchiveAsync()
    {
        if (KuaishouArchiveAllAccounts || !IsKuaishouPlatform || SelectedArchivedProject is not { } row)
        {
            StatusMessage = "请先选择要回退的归档项目。";
            return;
        }

        var platform = KuaishouArchivePlatform();
        var job = CreateKuaishouArchiveJob(platform, row.DisplayName);
        if (!Directory.Exists(job.ProjectDirectory))
        {
            StatusMessage = "请先配置当前版本的上传工作目录，再回退归档项目。";
            return;
        }
        var workspace = Path.GetFullPath(job.ProjectDirectory);
        var archiveRoot = KuaishouAccountDirectories.ArchiveRoot(_activeGlobalAccount, job, workspace);
        await RunBusyAsync(cancellationToken =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            TikTokArchivedProjectService.Restore(workspace, row.ArchiveProjectDirectory, archiveRoot, useQueueState: false);
            StatusMessage = $"已回退归档项目：{row.DisplayName}";
            AppendActivityLog(StatusMessage);
            return Task.CompletedTask;
        });
        RefreshKuaishouArchivedProjects();
        if (!IsBusy)
            await ScanWorkspaceAsync();
    }

    private static string FirstArchiveTitle(ArchivedProjectItem item)
    {
        foreach (var value in new[] { item.NewTitle, item.DisplayName, item.OriginalTitle, item.ProjectKey })
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return item.ProjectKey;
    }

    public void RefreshArchivedProjects()
    {
        var selectedKey = SelectedArchivedProject?.ProjectKey;
        ArchivedProjects.Clear();
        if (string.IsNullOrWhiteSpace(ArchiveRootDirectory))
        {
            OnPropertyChanged(nameof(ArchivedProjectsSummary));
            SelectedArchivedProject = null;
            return;
        }

        var archiveRoot = Path.Combine(Path.GetFullPath(ArchiveRootDirectory), "archive");
        if (!Directory.Exists(archiveRoot))
        {
            OnPropertyChanged(nameof(ArchivedProjectsSummary));
            SelectedArchivedProject = null;
            return;
        }

        var rows = new List<ArchivedProjectRowViewModel>();
        foreach (var directory in Directory.EnumerateDirectories(archiveRoot))
        {
            try
            {
                var metadataPath = Path.Combine(directory, "archive-meta.json");
                using var document = File.Exists(metadataPath)
                    ? JsonDocument.Parse(File.ReadAllText(metadataPath))
                    : null;
                var root = document?.RootElement;
                var projectKey = ReadString(root, "ProjectKey") ?? Path.GetFileName(directory);
                rows.Add(new ArchivedProjectRowViewModel(
                    projectKey,
                    ReadString(root, "DisplayName") ?? projectKey,
                    directory,
                    ReadString(root, "archivedSourceDir") ?? Path.Combine(directory, "source"),
                    ReadString(root, "archivedWorkflowDir") ?? Path.Combine(directory, "workflow"),
                    ReadDateTimeOffset(root, "ArchivedAt"),
                    ReadInt32(root, "deletedVideoFileCount"),
                    ReadInt32(root, "preservedVideoFileCount")));
            }
            catch (Exception ex)
            {
                AppendActivityLog($"读取归档项目失败：{directory}，{ex.Message}");
            }
        }

        foreach (var row in rows.OrderByDescending(item => item.ArchivedAt))
            ArchivedProjects.Add(row);
        SelectedArchivedProject = selectedKey is null
            ? ArchivedProjects.FirstOrDefault()
            : ArchivedProjects.FirstOrDefault(item => item.ProjectKey == selectedKey) ?? ArchivedProjects.FirstOrDefault();
        OnPropertyChanged(nameof(ArchivedProjectsSummary));
    }

    private static string? ReadString(JsonElement? root, string propertyName) =>
        root is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int ReadInt32(JsonElement? root, string propertyName) =>
        root is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(propertyName, out var property) &&
        property.TryGetInt32(out var result)
            ? result
            : 0;

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement? root, string propertyName) =>
        root is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(property.GetString(), out var result)
            ? result
            : null;

    private void RefreshVisibleJobs(string? selectId = null)
    {
        void Refresh()
        {
            _kuaishouListedMisses.Clear();
            var jobs = _jobs.ToArray();
            var rows = new List<PublishJobRowViewModel>();
            var visibleJobs = jobs
                .Where(job => job.Platform == SelectedPlatform.Value)
                .Where(job => !IsKuaishouPlatform || HasKuaishouEdition)
                .Where(job => !IsKuaishouPlatform ||
                              IsKuaishouJobListed(DraftProjectDirectory, job.ProjectDirectory))
                .Where(job => IsKuaishouPlatform || IsVisibleWeixinJob(job))
                .Where(job => SelectedPlatform.Value != PublishPlatform.WeixinChannel ||
                              (_materialWorkflowActive
                                  ? job.Kind != PublishJobKind.Series
                                  : job.Kind == PublishJobKind.Series));
            var orderedJobs = IsKuaishouPlatform
                ? visibleJobs.OrderBy(job => job.CreatedAt)
                : visibleJobs.OrderByDescending(job => job.CreatedAt);
            foreach (var job in orderedJobs)
            {
                var row = RowForJob(job);
                if ((IsWeixinPlatform && ShowOnlyWeixinPendingUpload && !row.IsReadyForWeixinUpload) ||
                    !MatchesWorkflowFilter(row))
                    continue;
                rows.Add(row);
            }

            var liveIds = jobs.Select(job => job.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var stale in _jobRowCache.Keys.Where(id => !liveIds.Contains(id)).ToArray())
                _jobRowCache.Remove(stale);

            var selectedId = selectId ?? SelectedJob?.Id;
            for (var index = 0; index < rows.Count; index++)
                rows[index].QueueIndex = index + 1;

            _visibleJobGeneration++;
            if (!VisibleJobs.SequenceEqual(rows))
            {
                VisibleJobs.Clear();
                foreach (var row in rows)
                    VisibleJobs.Add(row);
            }

            SelectedJob = rows.Find(row => row.Id == selectedId) ?? rows.FirstOrDefault();
            AutoShelfCommand.NotifyCanExecuteChanged();
            SyncCheckedManagementCommand.NotifyCanExecuteChanged();
            if (IsKuaishouPlatform)
                KuaishouQueueRowsRefreshed?.Invoke();
            OnPropertyChanged(nameof(QueueSummary));
            RefreshWeixinQueueIndicators();
            ScheduleKuaishouListedVerification();
        }

        if (Dispatcher.UIThread.CheckAccess())
            Refresh();
        else
            Dispatcher.UIThread.Post(Refresh);
    }

    private bool IsVisibleWeixinJob(PublishJob job) =>
        _activeGlobalAccount is { } account
            ? string.Equals(job.AccountId, account.Id, StringComparison.OrdinalIgnoreCase) ||
              (_jobScope == PublishJobScope.Weixin && string.IsNullOrWhiteSpace(job.AccountId))
            : _jobScope != PublishJobScope.Weixin;

    private bool BindEmbeddedWeixinJobAccount(PublishJob job)
    {
        if (_jobScope != PublishJobScope.Weixin)
            return true;
        if (_activeGlobalAccount is { } account && !string.IsNullOrWhiteSpace(account.ProfileDir) &&
            string.Equals(job.AccountId, account.Id, StringComparison.OrdinalIgnoreCase))
        {
            job.AccountId = account.Id;
            job.AccountName = ActiveWeixinAccountName;
            job.AccountSessionDirectory = account.ProfileDir;
            return true;
        }
        StatusMessage = $"「{job.ProjectName}」缺少当前账号的会话目录，请确认任务已归属当前账号并检查账号配置。";
        AppendActivityLog(StatusMessage);
        return false;
    }

    private bool MatchesWorkflowFilter(PublishJobRowViewModel row)
    {
        if (string.IsNullOrWhiteSpace(WorkflowFilterText))
            return true;
        if (row.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
            row.LoadTableInfo();
        return WorkflowJobFilter.Matches(
            WorkflowFilterText,
            row.ProjectName,
            row.AccountName,
            row.ProjectDirectory,
            row.StatusMessage,
            row.OriginalTitle,
            row.NewTitle,
            row.StatusText,
            row.DownloadStepStatus,
            row.VideoDedupStepStatus,
            row.RewriteStepStatus,
            row.PosterStepStatus,
            row.ProjectImageStepStatus,
            row.AutoFillStepStatus,
            row.UploadStepStatus);
    }

    private bool IsKuaishouJobListed(string workspace, string projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            return false;
        if (KuaishouWorkspaceProjects.TryGetListed(workspace, projectDirectory, out var listed))
            return listed;
        if (KuaishouWorkspaceProjects.IsStructuralChild(workspace, projectDirectory))
            _kuaishouListedMisses.Add(projectDirectory);
        return false;
    }

    private void ScheduleKuaishouListedVerification()
    {
        if (_kuaishouListingDepth > 0 || !IsKuaishouPlatform || _kuaishouListedMisses.Count == 0)
            return;
        var workspace = DraftProjectDirectory;
        var pending = _kuaishouListedMisses.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var generation = Interlocked.Increment(ref _listedVerifyGeneration);
        _ = Task.Run(() =>
        {
            var changed = false;
            foreach (var directory in pending)
            {
                if (KuaishouWorkspaceProjects.IsListed(workspace, directory))
                    changed = true;
            }

            if (!changed)
                return;
            PostUi(() =>
            {
                if (generation != _listedVerifyGeneration || _kuaishouListingDepth > 0)
                    return;
                if (!string.Equals(DraftProjectDirectory, workspace, StringComparison.OrdinalIgnoreCase))
                    return;
                RefreshVisibleJobs();
            });
        });
    }

    private PublishJobRowViewModel RowForJob(PublishJob job)
    {
        if (_jobRowCache.TryGetValue(job.Id, out var row))
            return row;
        var deferTable = job.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue;
        row = new PublishJobRowViewModel(job, loadArtifacts: false, loadTableInfo: !deferTable);
        _jobRowCache[job.Id] = row;
        return row;
    }

    internal async Task LoadVisibleKuaishouArtifactsAsync(IReadOnlyList<PublishJobRowViewModel> rows)
    {
        if (!IsKuaishouPlatform || rows.Count == 0)
            return;
        var generation = _visibleJobGeneration;
        var loaded = await Task.Run(() =>
            rows.Select(row => (Row: row, Data: row.ReadKuaishouQueueData())).ToArray()).ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != _visibleJobGeneration)
                return;
            foreach (var item in loaded)
                item.Row.ApplyKuaishouQueueData(item.Data);
        });
    }

    private void RefreshVisibleAccounts(string? selectId = null)
    {
        void Refresh()
        {
            VisibleAccounts.Clear();
            if (_activeGlobalAccount is not null)
            {
                VisibleAccounts.Add(new PublishAccountItemViewModel(new PublishAccount
                {
                    Id = _activeGlobalAccount.Id,
                    Platform = SelectedPlatform.Value,
                    Name = _activeGlobalAccount.Name,
                    BaseConfigPath = ResolveGlobalConfigPath(_activeGlobalAccount, SelectedPlatform.Value),
                }));
            }

            SelectedAccount = VisibleAccounts.FirstOrDefault(account =>
                                  string.IsNullOrWhiteSpace(selectId) || account.Id == selectId)
                              ?? VisibleAccounts.FirstOrDefault();
            OnPropertyChanged(nameof(QueueSummary));
        }

        if (Dispatcher.UIThread.CheckAccess())
            Refresh();
        else
            Dispatcher.UIThread.Post(Refresh);
    }

    private static string ResolveGlobalConfigPath(GlobalAccount? account, PublishPlatform platform)
    {
        if (platform is not (PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue))
            return string.Empty;
        var personal = account?.KuaishouPersonalConfigPath?.Trim() ?? string.Empty;
        var enterprise = account?.KuaishouEnterpriseConfigPath?.Trim() ?? string.Empty;
        if (File.Exists(personal)) return personal;
        if (File.Exists(enterprise)) return enterprise;
        return string.IsNullOrWhiteSpace(personal) ? enterprise : personal;
    }

    private async Task MigrateLegacyPlatformAccountsAsync(IReadOnlyList<PublishAccount> legacyAccounts)
    {
        if (legacyAccounts.Count == 0)
            return;

        var globalChanged = false;
        var jobsChanged = false;
        foreach (var legacy in legacyAccounts)
        {
            var global = FindMatchingGlobalAccount(legacy);
            if (global is null)
            {
                global = _globalAccountStore.Add(legacy.Name);
                _globalAccounts.Add(global);
                globalChanged = true;
            }

            switch (legacy.Platform)
            {
                case PublishPlatform.KuaishouPersonalRevenue:
                    if (string.IsNullOrWhiteSpace(global.KuaishouPersonalAccount))
                    {
                        global.KuaishouPersonalAccount = legacy.Name;
                        globalChanged = true;
                    }
                    if (string.IsNullOrWhiteSpace(global.KuaishouPersonalConfigPath) &&
                        !string.IsNullOrWhiteSpace(legacy.BaseConfigPath))
                    {
                        global.KuaishouPersonalConfigPath = legacy.BaseConfigPath;
                        globalChanged = true;
                    }
                    break;
                case PublishPlatform.KuaishouEnterpriseRevenue:
                    if (string.IsNullOrWhiteSpace(global.KuaishouEnterpriseAccount))
                    {
                        global.KuaishouEnterpriseAccount = legacy.Name;
                        globalChanged = true;
                    }
                    if (string.IsNullOrWhiteSpace(global.KuaishouEnterpriseConfigPath) &&
                        !string.IsNullOrWhiteSpace(legacy.BaseConfigPath))
                    {
                        global.KuaishouEnterpriseConfigPath = legacy.BaseConfigPath;
                        globalChanged = true;
                    }
                    break;
            }

            foreach (var job in _jobs.Where(job =>
                         job.Platform == legacy.Platform &&
                         string.Equals(job.AccountId, legacy.Id, StringComparison.OrdinalIgnoreCase)))
            {
                job.AccountId = global.Id;
                job.AccountName = global.Name;
                if (string.IsNullOrWhiteSpace(job.ConfigPath))
                    job.ConfigPath = ResolveGlobalConfigPath(global, job.Platform);
                job.UpdatedAt = DateTimeOffset.Now;
                jobsChanged = true;
            }
        }

        if (globalChanged && _globalAccounts.Count > 0)
            _globalAccountStore.Update(_globalAccounts[0]);
        if (jobsChanged)
            await PersistAsync();

        // 迁移完成后软删除旧 owner='platform' 账号，避免形成第二套账号源。
        await _accountStore.SaveAsync([]);
        AppendActivityLog($"账号体系迁移完成：已合并 {legacyAccounts.Count} 个旧平台账号档案。");
    }

    private GlobalAccount? FindMatchingGlobalAccount(PublishAccount legacy)
    {
        var byId = _globalAccounts.FirstOrDefault(account =>
            string.Equals(account.Id, legacy.Id, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
            return byId;

        return _globalAccounts.FirstOrDefault(account =>
            string.Equals(account.Name, legacy.Name, StringComparison.CurrentCultureIgnoreCase) ||
            legacy.Platform == PublishPlatform.KuaishouPersonalRevenue &&
            string.Equals(account.KuaishouPersonalAccount, legacy.Name, StringComparison.CurrentCultureIgnoreCase) ||
            legacy.Platform == PublishPlatform.KuaishouEnterpriseRevenue &&
            string.Equals(account.KuaishouEnterpriseAccount, legacy.Name, StringComparison.CurrentCultureIgnoreCase));
    }

    private void NotifyCommands()
    {
        AddJobCommand.NotifyCanExecuteChanged();
        RunSelectedCommand.NotifyCanExecuteChanged();
        RunRunnableCommand.NotifyCanExecuteChanged();
        RetryFailedCommand.NotifyCanExecuteChanged();
        OpenLoginCommand.NotifyCanExecuteChanged();
        OpenKuaishouLegacyPlatformCommand.NotifyCanExecuteChanged();
        OpenKuaishouNativePlatformCommand.NotifyCanExecuteChanged();
        RemoveSelectedCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        TakeoverInteractionCommand.NotifyCanExecuteChanged();
        ResumeInteractionCommand.NotifyCanExecuteChanged();
        SkipCurrentVideoCommand.NotifyCanExecuteChanged();
        SkipCurrentProjectCommand.NotifyCanExecuteChanged();
        StopInteractionCommand.NotifyCanExecuteChanged();
        RunSharedPipelineCommand.NotifyCanExecuteChanged();
        ScanWorkspaceCommand.NotifyCanExecuteChanged();
        ResetSelectedJobCommand.NotifyCanExecuteChanged();
        SaveWorkflowSettingsCommand.NotifyCanExecuteChanged();
        CreateNamedProjectCommand.NotifyCanExecuteChanged();
        RunCheckedCommand.NotifyCanExecuteChanged();
        CheckAllVisibleCommand.NotifyCanExecuteChanged();
        CheckPendingCommand.NotifyCanExecuteChanged();
        UncheckAllVisibleCommand.NotifyCanExecuteChanged();
        ResetCheckedJobsCommand.NotifyCanExecuteChanged();
        RemoveCheckedJobsCommand.NotifyCanExecuteChanged();
        CheckToCurrentCommand.NotifyCanExecuteChanged();
        CheckCompletedCommand.NotifyCanExecuteChanged();
        ApplyCheckedStatusCommand.NotifyCanExecuteChanged();
        AssignCheckedToCurrentAccountCommand.NotifyCanExecuteChanged();
    }
}
