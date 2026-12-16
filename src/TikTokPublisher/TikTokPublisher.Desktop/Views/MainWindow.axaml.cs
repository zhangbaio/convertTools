using PublisherShared.Scheduling;
using PublisherShared.Licensing.Ui;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Iqiyi.Publishing;
using PlatformPublisher.Persistence;
using ShortDrama.Infrastructure.Parsing;
using ShortDrama.Infrastructure.Process;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Desktop;
using TikTokPublisher.Ui.Services;
using TikTokPublisher.Ui.Services.TikTok;
using TikTokPublisher.Ui.ViewModels;
using TikTokPublisher.Ui.Views;

namespace TikTokPublisher.Desktop.Views;

public partial class MainWindow : Window
{

    private readonly AccountStore _accountStore = new();
    private readonly BrowserSessionHost _browserHost = new();
    private readonly MainViewModel _viewModel;
    private readonly IqiyiWorkspaceViewModel _iqiyiWorkspace;
    private readonly TikTokAccountInventorySyncCoordinator _accountInventorySync;
    private readonly Dictionary<string, CancellationTokenSource> _accountLoginAttempts = new(StringComparer.Ordinal);
    private string _activeNavTag = "queue";
    private string _tikTokSubPage = "queue";
    private bool _navigationPending;
    private bool _startupNavigationPending;
    private bool _exitPending;
    private bool _exitReady;
    private bool _licenseRequiresClose;
    private bool _historyKuaishou;
    private const double CollapsedRailWidth = 52;
    private readonly HashSet<string> _collapsedAccountPanels = [];
    private bool _moduleRailCollapsed;
    private bool _compactLayout;
    private bool _startupLayoutApplied;
    private bool _suspendPlacementTracking;
    private MainWindowPlacement? _normalPlacement;
    private DispatcherTimer? _licenseVerifyTimer;
    private bool _licenseVerifyRunning;
    private bool _licenseLoginDialogOpen;
    private MachineResourceMonitor? _resourceMonitor;
    private IBrush? _resourceNormalBrush;
    private IBrush? _resourceWarmBrush;
    private IBrush? _resourceHotBrush;

    public Task CheckClientUpdateOnStartupAsync() =>
        _viewModel.SystemServices.CheckClientUpdateOnStartupAsync(model =>
            _exitPending || _exitReady ? Task.CompletedTask : ClientUpdateDialog.ShowAsync(this, model));

    public MainWindow()
    {
        var context = new AccountContextService(_accountStore);
        _viewModel = new MainViewModel(_accountStore, context, YunfanClientSettingsRepository.Shared);
        _accountInventorySync = new TikTokAccountInventorySyncCoordinator(_accountStore);
        InitializeComponent();
        DataContext = _viewModel;
        var iqiyiStore = new IqiyiWorkspaceStore(new PlatformDatabase(PlatformPublisherPaths.MainDatabasePath));
        var iqiyiQueue = new IqiyiQueue(
            new IqiyiProjectImporter(new TxtProjectInfoParser(), new ExternalProcessRunner()),
            new IqiyiPackageExporter(), iqiyiStore, new IqiyiAiService(new IqiyiSharedAiCatalog()));
        _iqiyiWorkspace = new IqiyiWorkspaceViewModel(iqiyiQueue, iqiyiStore);
        IqiyiWorkspace.DataContext = _iqiyiWorkspace;

        _browserHost.Attach(BrowserHostMount);
        _browserHost.PresentationLayoutChanged += () =>
        {
            if (IsTikTokBrowserActive)
                ScheduleBrowserHostMountLayout();
        };
        QueueView.Initialize(_viewModel, _browserHost, EnsureBrowserHostMounted);
        _browserHost.IsAccountInUse = QueueView.IsBrowserInUse;
        if (OperatingSystem.IsMacOS())
        {
            BrowserHostMount.IsVisible = false;
            _macBrowserPane = new MacDramaBrowserPane();
            BrowserView.InitializeMac(_viewModel, _macBrowserPane);
            _viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.SelectedAccount) && IsTikTokBrowserActive)
                    _macBrowserPane.ShowAccount(_viewModel.SelectedAccount?.Model);
            };
            _viewModel.AccountProfileNetworkChanged += account =>
            {
                if (IsTikTokBrowserActive && account.Id == _viewModel.SelectedAccount?.Id)
                    _macBrowserPane.ShowAccount(account);
            };
        }
        else
            BrowserView.Initialize(_browserHost, _viewModel);
        BrowserView.LayoutUpdated += (_, _) =>
        {
            if (IsTikTokBrowserActive)
                SyncBrowserHostMountLayout();
        };
        AccountSidebar.DataContext = _viewModel;
        AccountSidebar.CanChangeAccountAsync = ConfirmTikTokAccountChangeAsync;
        var publishAccountRunner = new TikTokPublishAccountBatchRunner(_viewModel);
        AccountSidebar.PublishAccountRunner = publishAccountRunner;
        QueueView.PublishAccountRunner = publishAccountRunner;
        KuaishouWorkspace.MountAccountPanel(AccountPanelHost);
        WeixinWorkspace.Bind(AccountPanelHost, KuaishouWorkspace);
        WeixinWorkspace.RuntimeChanged += UpdateWeixinStatus;
        WeixinWorkspace.SettingsRequested += () => NavigateTo("settings");
        if (WeixinWorkspace.IsMaterialPublishVisible)
            MaterialClipPage.BindWeixinExport(SendClippedMaterialsToWeixinAsync);
        AccountsView.Bind(_viewModel);
        AccountsView.UseWorkspaceNavigation();
        DedupAccountView.Bind(_viewModel);
        TikTokBasicSettingsButton.IsVisible = AccountsView.HasWorkspacePage("基础设置");
        KuaishouWorkspace.SettingsRequested += () => NavigateTo("settings");
        KuaishouWorkspace.RuntimeChanged += () =>
        {
            if (HistoryWorkspace.IsVisible)
                ApplyHistoryPage(_activeNavTag);
        };
        LogView.Bind(_viewModel, _viewModel.Logs);
        _viewModel.SystemSettings.ShowStartupPageSetting = true;
        SettingsView.Bind(_viewModel.SystemSettings);
        _viewModel.SystemServices.VerifyAuthorizationAsync = VerifyLicenseOnlineAsync;
        ClientUpdateCoordinator.Bind(
            () => _exitPending || HasWorkspaceTasks,
            _viewModel.FlushActiveAccountSelection);
        SettingsView.BindServices(_viewModel.SystemServices);
        _viewModel.SystemServices.BindManagementSeriesSync(async ct =>
        {
            var accounts = _viewModel.Accounts.Select(account => account.Model).ToArray();
            var tiktok = await Task.Run(() => ManagementSeriesSync.ReadTikTok(accounts, ct), ct);
            try
            {
                var kuaishou = await KuaishouWorkspace.ReadManagementSeriesAsync(ct);
                return new(tiktok.Records.Concat(kuaishou.Records).ToArray(), tiktok.Issues.Concat(kuaishou.Issues).ToArray());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new(tiktok.Records, tiktok.Issues.Append($"快手：读取记录失败，{ex.Message}").ToArray());
            }
        });
        bool TransferringBlocked() => _exitPending || _viewModel.IsQueueRunning || KuaishouWorkspace.HasActiveUploads ||
            _viewModel.DramaDownload.IsDownloading || _accountLoginAttempts.Count > 0;
        AccountSidebar.FindControl<CloudConfigButtons>("CloudSync")?.Configure(_viewModel.SystemServices, busy: TransferringBlocked);
        KuaishouWorkspace.FindControl<CloudConfigButtons>("CloudSync")?.Configure(_viewModel.SystemServices, KuaishouWorkspace.GetCloudConfigSectionAsync, TransferringBlocked, KuaishouWorkspace.RefreshCloudUploadLoginStates, KuaishouWorkspace.RepairCloudAccountAsync);
        _viewModel.SystemServices.ConfigImported += () =>
        {
            _viewModel.ReloadAccountsFromDisk();
            _viewModel.SystemSettings.Load();
            _viewModel.SystemServices.Load();
            KuaishouWorkspace.RefreshCloudConfig();
        };
        _viewModel.SystemServices.PlatformCloudConfigImported += kuaishou =>
        {
            if (kuaishou)
            {
                _viewModel.SystemSettings.Load();
                KuaishouWorkspace.RefreshCloudConfig();
            }
            else
            {
                _viewModel.ReloadAccountsFromDisk();
                _viewModel.SystemSettings.Load();
                _viewModel.SystemServices.Load();
            }
        };
        ArchivedView.Bind(_viewModel.ArchivedProjects);
        _viewModel.BindKuaishouDownloadQueue(() => KuaishouWorkspace.SelectedDownloadTarget,
            KuaishouWorkspace.GetDownloadTargets, KuaishouWorkspace.ImportDownloadedProjectsAsync);
        DownloadView.Bind(_viewModel.DramaDownload, _viewModel.AppendLog);
        DownloadView.BindKuaishouReleaseDispatch(KuaishouWorkspace.ShowKuaishouReleaseDispatchAsync);
        AnalyticsView.Bind(_viewModel.Accounts, _viewModel.AppendLog);

        QueueView.OpenBrowserRequested += (_, _) => NavigateTo("browser");
        QueueView.PublishBrowserFocusRequested += account =>
        {
            if (_viewModel.SelectedAccount?.Id != account.Id)
                _viewModel.SelectedAccount = account;
            NavigateTo("browser");
        };
        QueueView.OpenLogsRequested += (_, _) => _ = NavigateAsync("queue", "logs");
        AccountsView.LoginRequested += (_, _) => BeginAccountLogin(forceRelogin: false);
        AccountsView.ReloginRequested += (_, _) => BeginAccountLogin(forceRelogin: true);
        AccountsView.LogoutRequested += (_, _) => _ = LogoutSelectedTikTokAccountAsync();
        _viewModel.AccountLoginRequested += OnAccountLoginRequested;
        _browserHost.AuthSaved += args => _viewModel.HandleEmbeddedAuthSaved(args.Account, args.Result);
        _browserHost.AuthSaveFailed += _viewModel.HandleEmbeddedAuthSaveFailed;
        _browserHost.AuthStatusChanged += _viewModel.HandleEmbeddedAuthStatusChanged;
        _browserHost.LedgerEnterpriseVerified += ShowLedgerEnterpriseReview;
        LogView.ReturnRequested += (_, _) => _ = NavigateAsync("queue", "queue");
        _viewModel.NavigatePageRequested += NavigateTo;
        _viewModel.RemoteQueueRunRequested += QueueView.StartQueueRunFromRemoteAsync;
        _viewModel.RemoteAllQueueRunRequested += QueueView.StartAllQueueRunFromRemoteAsync;
        _viewModel.CheckedQueueRunRequested += QueueView.StartCheckedQueueLikeButtonAsync;
        _viewModel.StartXingeRemoteCommandService();
        _accountInventorySync.StatusChanged += _viewModel.AppendLog;
        _accountInventorySync.Start();
        _viewModel.AccountProfileNetworkChanged += profile => _browserHost.InvalidateHostIfNetworkChanged(profile);
        _viewModel.AccountSwitchRequested += OnAccountSwitchRequested;

        ApplyAccountPanelLayout();
        NavigateTo("queue");
        _startupNavigationPending = true;
        Closed += OnWindowClosed;
        Opened += async (_, _) =>
        {
            _featurePermissionTimer.Tick += async (_, _) => await RefreshModulePermissionsAsync();
            LicenseStore.StateChanged += OnFeaturePermissionSessionChanged;
            _featurePermissionTimer.Start();
            await RefreshModulePermissionsAsync();
            if (_startupNavigationPending && _featurePermissionTimer.IsEnabled && !_exitPending)
            {
                var savedPage = _viewModel.SystemSettings.ReadSavedStartupPage();
                var startupPage = ClientStartupPage.Resolve(savedPage, IsModuleAllowed);
                if (startupPage != _activeNavTag)
                    await NavigateAsync(startupPage);
            }
            _startupNavigationPending = false;
        };
        Closed += (_, _) =>
        {
            LicenseStore.StateChanged -= OnFeaturePermissionSessionChanged;
            _featurePermissionTimer.Stop();
            AnalyticsView.SetEnabled(false);
        };
        ApplyStartupLayout();
        SizeChanged += (_, _) => RememberNormalPlacement();
        PositionChanged += (_, _) => RememberNormalPlacement();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_startupLayoutApplied)
            ApplyStartupLayout();
        StartResourceMonitor();
        _ = KuaishouWorkspace.PrepareAsync();
    }

    private void StartResourceMonitor()
    {
        if (_resourceMonitor is not null || !(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
            return;
        _resourceMonitor = new MachineResourceMonitor();
        _resourceMonitor.Updated += OnMachineResourceUpdated;
        _resourceMonitor.Start();
    }

    private void StopResourceMonitor()
    {
        if (_resourceMonitor is null)
            return;
        _resourceMonitor.Updated -= OnMachineResourceUpdated;
        _resourceMonitor.Dispose();
        _resourceMonitor = null;
    }

    private void OnMachineResourceUpdated(MachineResourceSnapshot snapshot)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyResourceText(CpuUsageText, "CPU", snapshot.CpuPercent);
            ApplyResourceText(GpuUsageText, "GPU", snapshot.GpuPercent);
            ApplyResourceText(MemUsageText, "MEM", snapshot.MemoryPercent);
            ToolTip.SetTip(GpuUsageText, MachineResourceMath.GpuTooltip(snapshot.Adapters));
        });
    }

    private void ApplyResourceText(TextBlock target, string label, int? percent)
    {
        target.Text = MachineResourceMath.FormatUsage(label, percent);
        target.Foreground = BrushFor(percent);
    }

    private IBrush BrushFor(int? percent)
    {
        _resourceNormalBrush ??= BrushOrFallback("PythonMutedBrush", Color.Parse("#64748B"));
        _resourceWarmBrush ??= BrushOrFallback("PythonPendingText", Color.Parse("#B45309"));
        _resourceHotBrush ??= BrushOrFallback("PythonDangerText", Color.Parse("#D92D20"));
        if (percent is not int value || value < 80)
            return _resourceNormalBrush;
        return value >= 90 ? _resourceHotBrush : _resourceWarmBrush;
    }

    private IBrush BrushOrFallback(string key, Color fallback)
    {
        if (this.TryFindResource(key, out var found))
        {
            if (found is IBrush brush)
                return brush;
            if (found is Color color)
                return new SolidColorBrush(color);
        }

        return new SolidColorBrush(fallback);
    }

    private double ExpandedSidebarWidth =>
        _compactLayout ? LaptopLayout.CompactSidebarWidth : LaptopLayout.ExpandedSidebarWidth;

    private void OnNavItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && !string.IsNullOrWhiteSpace(tag))
            NavigateTo(tag);
    }

    private void OnSidebarToggleClick(object? sender, RoutedEventArgs e)
    {
        if (!_collapsedAccountPanels.Remove(AccountPanelLayoutKey))
            _collapsedAccountPanels.Add(AccountPanelLayoutKey);
        ApplyAccountPanelLayout(animate: true);
    }

    private void OnModuleRailToggleClick(object? sender, RoutedEventArgs e)
    {
        _moduleRailCollapsed = !_moduleRailCollapsed;
        ModuleRail.Width = _moduleRailCollapsed ? CollapsedRailWidth : 148;
        ModuleRail.Classes.Set("moduleRailCollapsed", _moduleRailCollapsed);
        var label = _moduleRailCollapsed ? "展开左侧菜单" : "收起左侧菜单";
        ToolTip.SetTip(ModuleRailToggleButton, label);
        Avalonia.Automation.AutomationProperties.SetName(ModuleRailToggleButton, label);
    }

    private async void OnTikTokSubPageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page })
            await NavigateAsync("queue", page);
    }

    private string AccountPanelLayoutKey => _activeNavTag == "kuaishou" ? "queue" : _activeNavTag;

    private void ApplyAccountPanelLayout(bool animate = false)
    {
        var hasAccounts = _activeNavTag is "queue" or "kuaishou" or "weixin";
        var collapsed = _collapsedAccountPanels.Contains(AccountPanelLayoutKey);
        var showAccounts = hasAccounts && !collapsed;
        AccountRail.Classes.Set("animateAccountRail", animate);
        AccountRail.IsVisible = hasAccounts;
        // Reserve the number column and its spacing only for Kuaishou.
        var expandedWidth = ExpandedSidebarWidth + (_activeNavTag == "kuaishou" ? 62 : 0);
        AccountPanelHost.Width = expandedWidth;
        AccountPanelHost.IsHitTestVisible = showAccounts;
        if (!animate || !hasAccounts || showAccounts)
            AccountPanelHost.IsVisible = showAccounts;
        AccountSidebar.SetAccountPanelVisible(_activeNavTag == "queue");
        KuaishouWorkspace.SetAccountPanelVisible(_activeNavTag == "kuaishou");
        WeixinWorkspace.SetAccountPanelVisible(_activeNavTag == "weixin");

        if (hasAccounts)
            AccountRail.Width = collapsed ? CollapsedRailWidth : expandedWidth;
        AccountRail.Classes.Set("accountRailCollapsed", !showAccounts);
        var toggleLabel = collapsed ? "展开账号栏" : "收起账号栏";
        ToolTip.SetTip(SidebarToggleButton, toggleLabel);
        Avalonia.Automation.AutomationProperties.SetName(SidebarToggleButton, toggleLabel);
    }

    private void OnAccountRailSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!AccountPanelHost.IsHitTestVisible && e.NewSize.Width <= CollapsedRailWidth)
            AccountPanelHost.IsVisible = false;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_exitReady)
        {
            e.Cancel = true;
            RequestExit();
        }
        base.OnClosing(e);
    }

    internal bool IsExitReady => _exitReady;

    internal void RequestExit()
    {
        if (_exitPending || _exitReady)
            return;
        _exitPending = true;
        Dispatcher.UIThread.Post(async () => await PrepareToExitAsync());
    }

    internal bool HasWorkspaceTasks => _viewModel.IsQueueRunning || KuaishouWorkspace.HasActiveUploads ||
        WeixinWorkspace.HasActiveUploads || _iqiyiWorkspace.IsBusy || MaterialClipPage.IsRunning ||
        _viewModel.DramaDownload.IsDownloading || _accountLoginAttempts.Count > 0;

    internal async Task<bool> StopForSwitchAsync()
    {
        if (_exitPending || _exitReady || _licenseVerifyRunning || _viewModel.SystemServices.IsBusy)
        {
            await InfoDialog.ShowAsync(this, "正在处理授权或系统设置，请稍后再切换。", "切换账号");
            return false;
        }
        _exitPending = true;
        await PrepareToExitAsync(switching: true);
        return _exitReady;
    }

    private async Task PrepareToExitAsync(bool switching = false)
    {
        try
        {
            if (!switching && !_licenseRequiresClose && WeixinWorkspace.HasActiveUploads &&
                !await ConfirmDialog.ShowAsync(this, "关闭短剧助手", "微信视频号还有任务在运行。停止任务并保存进度后退出？"))
                return;

            IsEnabled = false;
            _licenseVerifyTimer?.Stop();
            _featurePermissionTimer.Stop();
            _viewModel.StatusMessage = "正在停止任务、保存进度并等待转码进程退出…";

            foreach (var attempt in _accountLoginAttempts.Values.ToArray()) attempt.Cancel();
            MaterialClipPage.Stop();
            WeixinWorkspace.StopUploads();
            await Task.WhenAll(
                _viewModel.StopQueuesForExitAsync(),
                _viewModel.DramaDownload.StopForExitAsync(),
                KuaishouWorkspace.StopForExitAsync(),
                _iqiyiWorkspace.StopAsync(),
                WaitForOtherWorkToStopAsync(),
                MediaProcessGroup.Shared.StopAsync());

            await WeixinWorkspace.CloseWorkspaceAsync();
            _viewModel.FlushActiveAccountSelection();
            _exitReady = true;
            Close();
        }
        catch (Exception ex)
        {
            IsEnabled = true;
            var message = $"无法退出，停止任务或保存进度失败：{ex.Message}";
            _viewModel.StatusMessage = message;
            _viewModel.AppendLog(message);
            System.Diagnostics.Trace.TraceError("退出前清理失败：{0}", ex);
            await ConfirmDialog.ShowAsync(this, "无法退出短剧助手", message);
        }
        finally
        {
            if (!_exitReady) ClientWorkspace.CancelExit();
            _exitPending = false;
        }
    }

    private async Task WaitForOtherWorkToStopAsync()
    {
        while (WeixinWorkspace.HasActiveUploads || MaterialClipPage.IsRunning || _accountLoginAttempts.Count > 0)
            await Task.Delay(50);
    }

    private async Task<string?> SendClippedMaterialsToWeixinAsync(IReadOnlyList<string> paths)
    {
        await NavigateAsync("weixin");
        if (_activeNavTag != "weixin")
            return "未打开视频号工作区。";
        await WeixinWorkspace.ActivateAsync();
        return await WeixinWorkspace.QueueClippedMaterialsAsync(paths);
    }

    private void UpdateWeixinStatus()
    {
        var status = WeixinWorkspace.RuntimeStatus;
        var showWeixin = _activeNavTag == "weixin" || WeixinWorkspace.HasActiveUploads;
        WeixinStatusText.IsVisible = showWeixin;
        PrimaryStatusText.IsVisible = !showWeixin;
        WeixinStatusText.Text = string.IsNullOrWhiteSpace(status) ? "微信视频号" : $"视频号 · {status}";
        ToolTip.SetTip(WeixinStatusText, WeixinStatusText.Text);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _viewModel.SystemServices.CancelClientUpdateChecks();
        foreach (var check in _accountLoginAttempts.Values.ToArray())
            check.Cancel();
        _accountLoginAttempts.Clear();
        SavePlacement();
        StopResourceMonitor();
        _licenseVerifyTimer?.Stop();
        _licenseVerifyTimer = null;
        _viewModel.StopXingeRemoteCommandService();
        _accountInventorySync.StatusChanged -= _viewModel.AppendLog;
        _accountInventorySync.Dispose();
        KuaishouWorkspace.Dispose();
        MaterialClipPage.Stop();
        _browserHost.CloseAll();
    }

    public void StartLicenseVerifyTimer()
    {
        LicenseQueueAccess.Enable();
        _licenseVerifyTimer?.Stop();
        _licenseVerifyTimer = new DispatcherTimer
        {
            Interval = LicenseAuthService.OnlineVerificationInterval,
        };
        _licenseVerifyTimer.Tick += OnLicenseVerifyTimerTick;
        _licenseVerifyTimer.Start();
    }

    private async void OnLicenseVerifyTimerTick(object? sender, EventArgs e) =>
        await VerifyLicenseOnlineAsync();

    private async Task<string> VerifyLicenseOnlineAsync()
    {
        if (_licenseVerifyRunning)
            return "授权正在校验，请稍后刷新。";

        _licenseVerifyRunning = true;
        try
        {
            var previousToken = LicenseStore.Load().Token;
            LicenseState? state;
            try
            {
                state = await LicenseQueueAccess.VerifyOnlineAsync(force: true);
                if (_licenseVerifyTimer is { } activeTimer)
                    activeTimer.Interval = LicenseAuthService.OnlineVerificationInterval;
            }
            catch (LicenseNetworkException)
            {
                if (_licenseVerifyTimer is { } recoveryTimer)
                    recoveryTimer.Interval = LicenseQueueAccess.RecoveryInterval;
                _viewModel.StatusMessage = "授权服务暂时无法连接，等待联网复验后继续上传。";
                return "无法联网，已保留上次成功校验记录。";
            }
            catch (LicenseServiceException)
            {
                state = null;
            }
            var current = LicenseStore.Load();
            if (state is not null && ClientWorkspace.Matches(state))
            {
                if (current.Token != state.Token)
                    return "授权账号已变更，请重新刷新。";
                SaveVerifiedLicenseState(state);
                _viewModel.StatusMessage = "软件授权联网校验通过";
                return "授权状态已刷新。";
            }

            if (current.IsActivated() && ClientWorkspace.Matches(current) && current.Token != previousToken)
                return "授权账号已变更，请重新刷新。";
            _licenseVerifyTimer?.Stop();
            _viewModel.StopXingeRemoteCommandService();
            _viewModel.StatusMessage = "软件授权联网校验失败，软件即将退出。";
            _viewModel.RequestStopQueue();
            _licenseRequiresClose = true;
            Close();
            return "软件授权已失效，请重新登录。";
        }
        finally
        {
            _licenseVerifyRunning = false;
        }
    }

    private async Task RequireLicenseReloginAsync(string message)
    {
        _licenseVerifyTimer?.Stop();
        _viewModel.StopXingeRemoteCommandService();
        _viewModel.StatusMessage = message;
        _viewModel.RequestStopQueue();
        WeixinWorkspace.StopUploads();
        _iqiyiWorkspace.Cancel();
        HideForLicenseGate();

        if (ClientWorkspace.Active)
        {
            _licenseRequiresClose = true;
            ClientWorkspace.RequestExit(true);
            Close();
            return;
        }
        var loggedIn = await ShowLicenseLoginDialogAsync(message, standalone: true);
        if (loggedIn)
        {
            _viewModel.StatusMessage = "软件授权登录成功";
            ShowAfterLicenseGate();
            StartLicenseVerifyTimer();
            return;
        }

        _licenseRequiresClose = true;
        Close();
    }

    private async Task<bool> ShowLicenseLoginDialogAsync(string message, bool standalone = false)
    {
        if (_licenseLoginDialogOpen)
            return false;

        _licenseLoginDialogOpen = true;
        try
        {
            var login = LicenseGate.GetLoginDefaults();
            var result = standalone
                ? await LicenseLoginDialog.ShowStandaloneAsync(
                    login.ServerUrl,
                    login.Account,
                    login.Password,
                    message,
                    showServerSettings: true)
                : await LicenseLoginDialog.ShowAsync(
                    this,
                    login.ServerUrl,
                    login.Account,
                    login.Password,
                    message,
                    showServerSettings: true);
            if (result is null)
                return false;

            SaveLicenseLoginResult(result);
            return true;
        }
        finally
        {
            _licenseLoginDialogOpen = false;
        }
    }

    private void SaveLicenseLoginResult(LicenseLoginDialogResult result)
    {
        LicenseGate.SaveLoginResult(result);
        _ = RefreshModulePermissionsAsync();
        _viewModel.SystemServices.Load();
        _viewModel.SystemServices.RefreshLicenseSummaryDisplay();
        _viewModel.StartXingeRemoteCommandService();
    }

    private void SaveVerifiedLicenseState(LicenseState state)
    {
        LicenseGate.SaveVerifiedState(state);
        _ = RefreshModulePermissionsAsync();
        _viewModel.SystemServices.RefreshLicenseSummaryDisplay();
        _viewModel.StartXingeRemoteCommandService();
    }

    private void HideForLicenseGate()
    {
        CollapseBrowserHostMount();
        _browserHost.SetPresentationVisible(false);
        Hide();
    }

    private void ShowAfterLicenseGate()
    {
        Show();
        Activate();
        ShowPage(_activeNavTag);
    }

    private void BeginAccountLogin(bool forceRelogin)
    {
        if (_viewModel.SelectedAccount is null)
        {
            _viewModel.StatusMessage = "请先在左侧选择一个账号";
            return;
        }

        _viewModel.BeginAccountLogin(forceRelogin);
    }

    private async void OnAccountLoginRequested(AccountItemViewModel account, bool forceRelogin)
    {
        if (_accountLoginAttempts.ContainsKey(account.Id))
        {
            _viewModel.StatusMessage = $"[{account.DisplayName}] 已有登录流程正在进行";
            return;
        }

        using var login = new CancellationTokenSource();
        _accountLoginAttempts.Add(account.Id, login);
        account.Status = AccountStatus.LoggingIn;
        _viewModel.BrowserAuthStatus = "正在通过接口登录 TikTok";
        _viewModel.StatusMessage = $"[{account.DisplayName}] 正在通过接口登录 TikTok";
        try
        {
            await LoginAccountAsync(account, forceRelogin, login.Token);
        }
        catch (OperationCanceledException) when (login.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            account.Status = AccountStatus.Offline;
            _viewModel.StatusMessage = $"[{account.DisplayName}] 无法打开 TikTok 浏览器登录";
            _viewModel.AppendLog(_viewModel.StatusMessage);
        }
        finally
        {
            if (_accountLoginAttempts.TryGetValue(account.Id, out var current) && ReferenceEquals(current, login))
                _accountLoginAttempts.Remove(account.Id);
        }
    }

    private async Task LoginAccountAsync(AccountItemViewModel account, bool forceRelogin, CancellationToken ct)
    {
        var profile = account.Model;
        var email = profile.TiktokLoginEmail.Trim();
        var site = TikTokApiSites.Normalize(profile.TiktokApiSite);
        if (!forceRelogin && string.IsNullOrEmpty(profile.TiktokLoginPassword) &&
            TikTokUploadChannels.IsApi(profile.TiktokUploadStrategy) &&
            await TikTokApiUploadService.VerifySavedLoginAsync(profile, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (_viewModel.Accounts.Contains(account))
                _viewModel.HandleApiLoginVerified(account);
            return;
        }

        var attempt = await TikTokApiLoginService.TryLoginAsync(profile, ct);
        ct.ThrowIfCancellationRequested();
        if (!_viewModel.Accounts.Contains(account))
            return;
        if (!string.Equals(email, profile.TiktokLoginEmail.Trim(), StringComparison.Ordinal) ||
            site != TikTokApiSites.Normalize(profile.TiktokApiSite))
        {
            account.Status = AccountStatus.Offline;
            _viewModel.StatusMessage = $"[{account.DisplayName}] 登录配置已修改，请重新登录";
            return;
        }

        var failure = attempt.FailureReason;
        if (attempt.State is { } state)
        {
            TikTokLoginResult? saved = null;
            try
            {
                saved = TikTokApiLoginService.SaveVerifiedLogin(EmbeddedBrowserLoginHelper.ResolveAuthPath(profile), email, state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                failure = "无法保存接口登录态";
            }
            if (saved is not null)
            {
                _viewModel.HandleApiLoginSaved(account, saved);
                if (IsTikTokBrowserActive && _viewModel.SelectedAccount?.Id == account.Id)
                    _macBrowserPane?.ShowAccount(account.Model);
                await _browserHost.SyncExternalAuthAsync(account, notifyStatus: false);
                return;
            }
        }

        _viewModel.StatusMessage = $"[{account.DisplayName}] {failure}，转到浏览器登录";
        _viewModel.AppendLog(_viewModel.StatusMessage);
        if (ReferenceEquals(_viewModel.SelectedAccount, account))
            _viewModel.BrowserAuthStatus = "等待浏览器登录";
        if (OperatingSystem.IsMacOS() || string.Equals(profile.TiktokUploadBrowserMode, "playwright", StringComparison.OrdinalIgnoreCase))
        {
            await BeginExternalAccountLoginAsync(account, forceRelogin, ct);
            return;
        }

        if (forceRelogin)
        {
            var resetWarning = await _browserHost.ResetAccountAsync(account, ct, preserveSavedAuth: true);
            if (!string.IsNullOrWhiteSpace(resetWarning))
                _viewModel.AppendLog($"[{account.DisplayName}] {resetWarning}");
        }

        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_viewModel.SelectedAccount, account))
        {
            account.Status = AccountStatus.Offline;
            _viewModel.StatusMessage = $"[{account.DisplayName}] 请切回该账号重试登录";
            return;
        }
        _browserHost.BeginLogin(account, forceRelogin);
        await NavigateAsync("queue", "browser");
    }

    private async Task BeginExternalAccountLoginAsync(AccountItemViewModel account, bool forceRelogin, CancellationToken ct)
    {
        try
        {
            var result = await TikTokLoginService.LoginAsync(
                account.Model,
                _viewModel.AppendLog,
                ct,
                timeoutSeconds: 300,
                forceLaunchBrowser: true,
                reuseSavedLogin: !forceRelogin);
            ct.ThrowIfCancellationRequested();
            if (!_viewModel.Accounts.Contains(account))
                return;
            _viewModel.HandleExternalAuthSaved(account, result);
            if (IsTikTokBrowserActive && _viewModel.SelectedAccount?.Id == account.Id)
                _macBrowserPane?.ShowAccount(account.Model);
            await _browserHost.SyncExternalAuthAsync(account);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            account.Status = AccountStatus.Offline;
            _viewModel.BrowserAuthStatus = "外部浏览器登录失败";
            _viewModel.StatusMessage = $"[{account.DisplayName}] 外部浏览器登录失败：{ex.Message}";
            _viewModel.AppendLog(_viewModel.StatusMessage);
        }
    }

    private async Task LogoutSelectedTikTokAccountAsync()
    {
        var account = _viewModel.SelectedAccount;
        if (account is null)
        {
            _viewModel.StatusMessage = "请先在左侧选择一个账号";
            return;
        }

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "确认退出登录",
            $"确认退出「{account.DisplayName}」的 TikTok 登录？\n\n这会删除本机授权文件并清空该账号的内置浏览器会话，账号配置和工作目录会保留。");
        if (!confirmed)
            return;

        if (_accountLoginAttempts.Remove(account.Id, out var pendingLogin))
            pendingLogin.Cancel();
        var warning = await _browserHost.ResetAccountAsync(account);
        account.Model.TiktokLastLoginEmail = "";
        account.Model.TiktokLastLoginAt = "";
        account.Status = AccountStatus.Offline;
        _viewModel.SaveAccountProfile(account.Model);
        account.RefreshFromModel();
        AccountsView.RefreshSelectedAccount();

        _viewModel.HandleEmbeddedAuthStatusChanged("已退出登录");
        _macBrowserPane?.Reset();
        if (IsTikTokBrowserActive) _macBrowserPane?.ShowAccount(_viewModel.SelectedAccount?.Model);
        _viewModel.StatusMessage = $"[{account.DisplayName}] 已退出 TikTok 登录";
        if (!string.IsNullOrWhiteSpace(warning))
            _viewModel.StatusMessage += $"；{warning}";
        _viewModel.AppendLog(_viewModel.StatusMessage);
    }

    private void OnAccountSwitchRequested(AccountItemViewModel account)
    {
        if (IsTikTokBrowserActive)
            ScheduleBrowserHostMountLayout();
        else if (_activeNavTag == "queue")
        {
            if (_tikTokSubPage == "logs")
                RefreshTikTokLogScope();
            else if (IsTikTokArchiveVisible)
                RefreshTikTokArchiveScope();
        }
    }

    private void EnsureBrowserHostMounted()
    {
        // 浏览器页正在展示时不得折叠挂载层/关闭渲染（否则页面变成不绘制的黑色原生窗口）。
        if (IsTikTokBrowserActive)
            return;

        // 后台上传：WebView2 挂在 1×1 隐藏层，避免原生 HWND 盖住队列页。
        CollapseBrowserHostMount();
        _browserHost.SetPresentationVisible(false);
    }

    private void CollapseBrowserHostMount()
    {
        BrowserHostMount.Margin = new Thickness(0);
        BrowserHostMount.Width = 1;
        BrowserHostMount.Height = 1;
        BrowserHostMount.HorizontalAlignment = HorizontalAlignment.Left;
        BrowserHostMount.VerticalAlignment = VerticalAlignment.Top;
        BrowserHostMount.ZIndex = 5;
    }

    private void SyncBrowserHostMountLayout()
    {
        if (!IsTikTokBrowserActive || !BrowserView.IsVisible)
        {
            CollapseBrowserHostMount();
            return;
        }

        var bounds = BrowserView.GetBrowserAreaBoundsIn(ContentHostPanel);
        if (bounds is null or { Width: <= 1 } or { Height: <= 1 })
            return;

        var rect = bounds.Value;
        // 仅在几何真正变化时更新，避免 LayoutUpdated → 改布局 → LayoutUpdated 死循环。
        var current = BrowserHostMount.Margin;
        var unchanged =
            Math.Abs(current.Left - rect.X) < 0.5 &&
            Math.Abs(current.Top - rect.Y) < 0.5 &&
            Math.Abs(BrowserHostMount.Width - rect.Width) < 0.5 &&
            Math.Abs(BrowserHostMount.Height - rect.Height) < 0.5;
        var windowMoved = ConsumeBrowserWindowMovement();
        // 切账号会触发布局，但挂载区域没变。此时再同步 WebView2 会在 UI 线程上
        // 反复调用 NotifyParentWindowPositionChanged，表现为点左侧账号卡住。
        // 窗口本身被拖动时矩形不变，仍要单独通知一次，否则网页停在旧位置。
        if (unchanged)
        {
            if (windowMoved)
                _browserHost.NotifyPresentationParentMoved();
            return;
        }

        BrowserHostMount.Margin = new Thickness(rect.X, rect.Y, 0, 0);
        BrowserHostMount.Width = rect.Width;
        BrowserHostMount.Height = rect.Height;
        BrowserHostMount.HorizontalAlignment = HorizontalAlignment.Left;
        BrowserHostMount.VerticalAlignment = VerticalAlignment.Top;
        BrowserHostMount.ZIndex = 11;
        _browserHost.RefreshPresentationBounds();
    }

    private bool _mountLayoutSyncPending;
    private bool _browserWindowMetricsReady;
    private PixelPoint _browserWindowPosition;
    private Size _browserWindowClientSize;

    private bool ConsumeBrowserWindowMovement()
    {
        var position = Position;
        var clientSize = ClientSize;
        var moved = !_browserWindowMetricsReady ||
                    position != _browserWindowPosition ||
                    clientSize != _browserWindowClientSize;
        _browserWindowMetricsReady = true;
        _browserWindowPosition = position;
        _browserWindowClientSize = clientSize;
        return moved;
    }

    private void ScheduleBrowserHostMountLayout()
    {
        // 合并多次调度；回调内不得调用 ShowAccount（会再触发 PresentationLayoutChanged 造成死循环）。
        if (_mountLayoutSyncPending)
            return;

        _mountLayoutSyncPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _mountLayoutSyncPending = false;
            SyncBrowserHostMountLayout();
        }, DispatcherPriority.Background);
    }

    private readonly DispatcherTimer _featurePermissionTimer = new() { Interval = TimeSpan.FromSeconds(30) };

    private static bool IsModuleAllowed(string tag) => tag switch
    {
        "download" => ClientFeaturePermissions.Allows("download"),
        "material-clip" => ClientFeaturePermissions.Allows("edit"),
        "queue" => ClientFeaturePermissions.Allows("tiktok"),
        "kuaishou" => ClientFeaturePermissions.Allows("kuaishou"),
        "iqiyi" => ClientFeaturePermissions.Allows("iqiyi"),
        "weixin" => ClientFeaturePermissions.Allows("weixin"),
        "analytics" => ClientFeaturePermissions.AllowsFromManagement("analytics"),
        _ => true,
    };

    private void OnFeaturePermissionSessionChanged() =>
        Dispatcher.UIThread.Post(async () => await RefreshModulePermissionsAsync());

    private async Task RefreshModulePermissionsAsync()
    {
        if (!_featurePermissionTimer.IsEnabled)
            return;
        ApplyModulePermissions();
        await ClientFeaturePermissions.RefreshAsync(CancellationToken.None);
        if (_featurePermissionTimer.IsEnabled)
            ApplyModulePermissions();
    }

    private void ApplyModulePermissions()
    {
        var analyticsAllowed = IsModuleAllowed("analytics");
        AnalyticsView.SetEnabled(analyticsAllowed);
        foreach (var button in ModuleNav.Children.OfType<Button>())
            if (button.Tag is string tag)
                button.IsVisible = tag == "analytics" ? analyticsAllowed : IsModuleAllowed(tag);
        if (_activeNavTag == "analytics" ? !analyticsAllowed : !IsModuleAllowed(_activeNavTag))
        {
            _activeNavTag = "settings";
            UpdateNavHighlight();
            ShowPage(_activeNavTag);
        }
    }

    private void NavigateTo(string tag) => _ = NavigateAsync(tag);

    private bool IsTikTokBrowserActive => _activeNavTag == "queue" && _tikTokSubPage == "browser";
    private readonly MacDramaBrowserPane? _macBrowserPane;

    private Task<bool> ConfirmTikTokAccountChangeAsync()
    {
        if (_activeNavTag != "queue")
            return Task.FromResult(true);
        if (_tikTokSubPage == "dedup")
            return DedupAccountView.TryLeaveAsync(this);
        return IsTikTokConfigurationPage(_tikTokSubPage) ? AccountsView.TryLeaveAsync(this) : Task.FromResult(true);
    }

    private static bool IsTikTokConfigurationPage(string page) =>
        page is "accounts" or "basics";

    private async Task NavigateAsync(string tag, string? tikTokSubPage = null, Action? beforeShow = null)
    {
        _startupNavigationPending = false;
        if (_navigationPending)
            return;
        if (tikTokSubPage == "upload-settings")
            tikTokSubPage = "queue";
        if (tag is "accounts" or "browser")
        {
            tikTokSubPage = tag;
            tag = "queue";
        }
        if (!IsModuleAllowed(tag))
            return;
        _navigationPending = true;
        try
        {
            if (_activeNavTag == "kuaishou" && tag != "kuaishou" &&
                !await KuaishouWorkspace.TryLeaveAsync(this))
                return;
            var staysOnEditor = tag == "queue" && (tikTokSubPage is null || tikTokSubPage == _tikTokSubPage ||
                (IsTikTokConfigurationPage(_tikTokSubPage) && IsTikTokConfigurationPage(tikTokSubPage)));
            if (!staysOnEditor && !await ConfirmTikTokAccountChangeAsync())
                return;
            if (tag == "analytics" && !IsModuleAllowed(tag))
                return;
            beforeShow?.Invoke();
            if (tikTokSubPage is not null)
                _tikTokSubPage = tikTokSubPage;
            if (tag == "analytics" && _activeNavTag is "queue" or "kuaishou")
                _historyKuaishou = _activeNavTag == "kuaishou";
            _activeNavTag = tag;
            UpdateNavHighlight();
            ShowPage(tag);
        }
        finally
        {
            _navigationPending = false;
        }
    }

    private void UpdateNavHighlight()
    {
        foreach (var child in ModuleNav.Children)
        {
            if (child is not Button btn) continue;
            var tag = btn.Tag?.ToString() ?? "";
            var isActive = string.Equals(tag, _activeNavTag, StringComparison.OrdinalIgnoreCase);
            btn.Classes.Set("moduleNavActive", isActive);
            if (isActive && btn.IsLoaded)
                btn.BringIntoView();
        }
    }

    private void ShowPage(string tag)
    {
        var browserActive = IsTikTokBrowserActive;
        var tikTokActive = tag == "queue";
        var dedupActive = tikTokActive && _tikTokSubPage == "dedup";
        var kuaishouActive = tag == "kuaishou";
        var showUploadWorkspaces = tikTokActive || kuaishouActive;
        const int activeZ = 10;
        const int inactiveZ = 0;

        DownloadView.IsVisible = tag == "download";
        MaterialClipPage.IsVisible = tag == "material-clip";
        MaterialClipPage.ZIndex = tag == "material-clip" ? activeZ : inactiveZ;
        SetUploadWorkspacePresentation(TikTokWorkspace, showUploadWorkspaces, tikTokActive);
        if (DedupAccountView.IsVisible != dedupActive)
        {
            DedupAccountView.IsVisible = dedupActive;
            if (dedupActive)
                DedupAccountView.RefreshSelectedAccount();
        }
        SetUploadWorkspacePresentation(KuaishouWorkspace, showUploadWorkspaces, kuaishouActive);
        IqiyiWorkspace.IsVisible = tag == "iqiyi";
        if (IqiyiWorkspace.IsVisible)
            IqiyiWorkspace.Activate();
        WeixinWorkspace.IsVisible = tag == "weixin";
        if (WeixinWorkspace.IsVisible)
            _ = WeixinWorkspace.ActivateAsync();
        else
            WeixinWorkspace.Deactivate();
        UpdateWeixinStatus();
        ApplyAccountPanelLayout();
        if (kuaishouActive)
            _ = KuaishouWorkspace.ActivateAsync();
        else
            KuaishouWorkspace.Deactivate();
        if (tikTokActive)
        {
            QueueView.IsVisible = _tikTokSubPage == "queue";
            TikTokQueueFooter.IsVisible = QueueView.IsVisible;
            LogView.IsVisible = _tikTokSubPage == "logs";
            TikTokAllLogAccounts.IsVisible = LogView.IsVisible;
            if (LogView.IsVisible)
                RefreshTikTokLogScope();
            AccountsView.IsVisible = IsTikTokConfigurationPage(_tikTokSubPage);
            if (AccountsView.IsVisible)
                AccountsView.SelectWorkspacePage(_tikTokSubPage == "basics" ? "基础设置" : "发布配置");
            ArchivedView.IsVisible = IsTikTokArchiveVisible;
            TikTokAllArchiveAccounts.IsVisible = ArchivedView.IsVisible;
            if (ArchivedView.IsVisible)
                RefreshTikTokArchiveScope();
            foreach (var button in TikTokSubNavigation.Children.OfType<Button>())
            {
                var active = Equals(button.Tag, _tikTokSubPage);
                button.Classes.Set("topNavItemActive", active);
                if (active && button.IsLoaded)
                    button.BringIntoView();
            }
        }
        SettingsView.IsVisible = tag == "settings";
        ApplyHistoryPage(tag);

        DownloadView.ZIndex = tag == "download" ? activeZ : inactiveZ;
        TikTokWorkspace.ZIndex = tikTokActive ? activeZ : inactiveZ;
        KuaishouWorkspace.ZIndex = kuaishouActive ? activeZ : inactiveZ;
        SettingsView.ZIndex = tag == "settings" ? activeZ : inactiveZ;
        HistoryWorkspace.ZIndex = HistoryWorkspace.IsVisible ? activeZ : inactiveZ;

        if (browserActive)
        {
            BrowserView.IsVisible = true;
            BrowserView.IsHitTestVisible = true;
            _macBrowserPane?.ShowAccount(_viewModel.SelectedAccount?.Model);
            if (!OperatingSystem.IsMacOS())
            {
                _browserHost.ShowAccount(_viewModel.SelectedAccount);
                SyncBrowserHostMountLayout();
                _browserHost.SetPresentationVisible(true);
                ScheduleBrowserHostMountLayout();
            }
        }
        else
        {
            BrowserView.IsVisible = false;
            CollapseBrowserHostMount();
            _browserHost.SetPresentationVisible(false);
        }

        if (tag == "download" || (tag == "analytics" && _historyKuaishou))
            _ = KuaishouWorkspace.PrepareAsync();
        if (tag == "settings")
        {
            _viewModel.SystemServices.RefreshLicenseSummaryDisplay();
        }
    }

    private static void SetUploadWorkspacePresentation(Control workspace, bool visible, bool active)
    {
        // Both upload queues contribute their toolbar height while either workspace is open.
        workspace.IsVisible = visible;
        workspace.Opacity = active ? 1 : 0;
        workspace.IsHitTestVisible = active;
        workspace.IsEnabled = active;
    }

    private void OnAnalyticsPlatformChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_activeNavTag != "analytics" || sender is not TabStrip { SelectedItem: TabStripItem tab })
            return;
        var showKuaishou = ReferenceEquals(tab, KuaishouAnalyticsTab);
        if (_historyKuaishou == showKuaishou)
            return;
        _historyKuaishou = showKuaishou;
        ApplyHistoryPage(_activeNavTag);
        if (showKuaishou)
            _ = KuaishouWorkspace.PrepareAsync();
    }

    private void ApplyHistoryPage(string tag)
    {
        HistoryWorkspace.IsVisible = tag == "analytics" && IsModuleAllowed(tag);
        if (!HistoryWorkspace.IsVisible)
            return;

        var showKuaishou = _historyKuaishou;
        AnalyticsPlatformTabs.SelectedItem = showKuaishou ? KuaishouAnalyticsTab : TikTokAnalyticsTab;
        var kuaishouReady = showKuaishou &&
            KuaishouWorkspace.BindAnalytics(KuaishouAnalyticsView);
        HistoryUnavailable.IsVisible = showKuaishou && !kuaishouReady;
        AnalyticsView.IsVisible = !showKuaishou;
        KuaishouAnalyticsView.IsVisible = kuaishouReady;

        if (AnalyticsView.IsVisible) AnalyticsView.Activate();
    }

    private bool IsTikTokArchiveVisible =>
        _activeNavTag == "queue" && _tikTokSubPage == "archived";

    private void OnTikTokLogScopeChanged(object? sender, RoutedEventArgs e)
    {
        if (_activeNavTag == "queue" && _tikTokSubPage == "logs")
            RefreshTikTokLogScope();
    }

    private void RefreshTikTokLogScope() =>
        _viewModel.SetLogAccountScope(TikTokAllLogAccounts.IsChecked == true);

    private void OnTikTokArchiveScopeChanged(object? sender, RoutedEventArgs e)
    {
        if (IsTikTokArchiveVisible)
            RefreshTikTokArchiveScope();
    }

    private void RefreshTikTokArchiveScope()
    {
        _viewModel.ArchivedProjects.UseAccountScope = true;
        _viewModel.ArchivedProjects.ShowAllAccounts = TikTokAllArchiveAccounts.IsChecked == true;
        _viewModel.ArchivedProjects.RefreshCommand.Execute(null);
    }

    private void ApplyStartupLayout()
    {
        var screens = Screens;
        if (screens is null)
            return;

        MainWindowPlacement? saved = null;
        try
        {
            if (AppSettingStore.TryLoadJson<MainWindowPlacement>(LaptopLayout.MainWindowPlacementKey, out var loaded))
                saved = loaded;
        }
        catch
        {
            saved = null;
        }

        var screen = saved is null
            ? screens.Primary
            : screens.ScreenFromPoint(new PixelPoint(saved.X + 16, saved.Y + 16)) ?? screens.Primary;
        if (screen is null)
            return;

        var scale = screen.Scaling <= 0 ? 1d : screen.Scaling;
        var workWidth = screen.WorkingArea.Width / scale;
        var workHeight = screen.WorkingArea.Height / scale;
        if (workWidth < 640 || workHeight < 480)
            return;

        var fit = LaptopLayout.FitWindow(workWidth, workHeight);

        _suspendPlacementTracking = true;
        try
        {
            MinWidth = fit.MinWidth;
            MinHeight = fit.MinHeight;

            ApplyCompactLayout(LaptopLayout.IsCompact(workWidth, workHeight));
            WindowStartupLocation = WindowStartupLocation.Manual;

            var restoreSaved = saved is not null
                && LaptopLayout.PlacementFits(saved.Width, saved.Height, workWidth, workHeight)
                && RestoredWindowMostlyVisible(saved, screen);
            if (restoreSaved && saved is not null)
            {
                Width = saved.Width;
                Height = saved.Height;
                Position = new PixelPoint(saved.X, saved.Y);
                _normalPlacement = saved;
                if (saved.Maximized)
                    WindowState = WindowState.Maximized;
            }
            else
            {
                Width = fit.Width;
                Height = fit.Height;
                var x = screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - fit.Width * scale) / 2);
                var y = screen.WorkingArea.Y + (int)Math.Round((screen.WorkingArea.Height - fit.Height * scale) / 2);
                Position = new PixelPoint(Math.Max(screen.WorkingArea.X, x), Math.Max(screen.WorkingArea.Y, y));
                _normalPlacement = new MainWindowPlacement
                {
                    X = Position.X,
                    Y = Position.Y,
                    Width = fit.Width,
                    Height = fit.Height,
                };
            }
        }
        finally
        {
            _suspendPlacementTracking = false;
            _startupLayoutApplied = true;
        }
    }

    private void ApplyCompactLayout(bool compact)
    {
        _compactLayout = compact;
        Classes.Set("compact", compact);
        ApplyAccountPanelLayout();
        LogView.SetCompactLayout(compact);
        QueueView.SetCompactLayout(compact);
    }

    private void RememberNormalPlacement()
    {
        if (_suspendPlacementTracking || WindowState != WindowState.Normal)
            return;
        if (double.IsNaN(Width) || double.IsNaN(Height) || Width < 200 || Height < 200)
            return;

        _normalPlacement = new MainWindowPlacement
        {
            X = Position.X,
            Y = Position.Y,
            Width = Width,
            Height = Height,
        };
    }

    private void SavePlacement()
    {
        if (_normalPlacement is null)
            RememberNormalPlacement();
        if (_normalPlacement is null)
            return;

        _normalPlacement.Maximized = WindowState == WindowState.Maximized;
        try
        {
            AppSettingStore.SaveJson(LaptopLayout.MainWindowPlacementKey, _normalPlacement);
        }
        catch
        {
            // 关闭时写窗口位置失败不影响退出。
        }
    }

    private static bool RestoredWindowMostlyVisible(MainWindowPlacement saved, Screen screen)
    {
        var scale = screen.Scaling <= 0 ? 1d : screen.Scaling;
        var window = new PixelRect(
            saved.X,
            saved.Y,
            Math.Max(1, (int)Math.Round(saved.Width * scale)),
            Math.Max(1, (int)Math.Round(saved.Height * scale)));
        var overlap = window.Intersect(screen.WorkingArea);
        var windowArea = (double)window.Width * window.Height;
        var overlapArea = (double)overlap.Width * overlap.Height;
        return windowArea > 0 && overlapArea >= windowArea * 0.6;
    }

    private sealed class MainWindowPlacement
    {
        public int X { get; set; }
        public int Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
    }
}
