using PublisherShared.Scheduling;
using Avalonia.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using PlatformPublisher.Persistence;
using TikTokPublisher.Ui.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Publishing;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Weixin.Publishing;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Ui.ViewModels;
using TikTokPublisher.Ui.Views;
using PlatformPublisher.Adx.Automation;
using PlatformPublisher.Adx.Storage;
using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Publishing.Models;
using ShortDrama.Core.Interfaces;
using ShortDrama.Desktop.Services;

namespace PlatformPublisher.Desktop.Views;

public partial class MainWindow : Window
{
    private const string PlacementKey = "ui.yunfan_main_window_placement";
    private const double CollapsedSidebarWidth = 42;
    private PlatformDatabase? _platformDatabase;
    private DatabaseBackupService? _databaseBackupService;
    private IJsonSettingStore? _windowSettings;
    private YunfanXingeDispatchService? _xingeDispatch;
    private WeixinSeriesUploadView? _weixinSeriesUpload;
    private bool _isGlobalSidebarCollapsed;
    private bool _compactLayout;
    private bool _startupLayoutApplied;
    private bool _exitPending;
    private bool _exitReady;
    private bool _suspendPlacementTracking;
    private MainWindowPlacement? _normalPlacement;

    private double ExpandedSidebarWidth =>
        _compactLayout ? LaptopLayout.CompactSidebarWidth : LaptopLayout.ExpandedSidebarWidth;

    public MainWindow()
    {
        InitializeComponent();
        WeixinPublisherView.SetSidebarVisible(false);
        WeixinPublisherView.SetAccountSettingsOnly(!YunfanFeatures.WeixinAssistantEnabled);
        WeixinNavButton.IsVisible = YunfanFeatures.WeixinAssistantEnabled;
        GlobalAccountSidebar.UseShellChrome();
        KuaishouWorkflowPage.PropertyChanged += (_, e) =>
        {
            if (e.Property.Name == nameof(IsVisible))
                ViewModel?.SetKuaishouQueueStatusVisible(KuaishouWorkflowPage.IsVisible);
        };
        KuaishouWorkflowPage.KuaishouConfigRequested += (_, _) =>
            ShowKuaishouConfigPage(ViewModel?.IsKuaishouPlatform == true
                ? ViewModel.SelectedPlatform.Value
                : PublishPlatform.KuaishouPersonalRevenue);
        KuaishouWorkflowPage.KuaishouCookieImported += account =>
        {
            WeixinPublisherView.RefreshImportedAccounts([account]);
            ViewModel?.UseGlobalAccounts(WeixinPublisherView.AccountProfiles, account);
        };
        KuaishouWorkflowPage.SettingsRequested += (_, _) => ShowSettingsPage();
        KuaishouWorkflowPage.ViewLogsRequested += (_, _) => ShowKuaishouLogs();
        KuaishouWorkflowPage.ArchiveRequested += (_, _) => _ = ConfirmAndArchiveKuaishouAsync();
        KuaishouLogPage.ReturnRequested += (_, _) => ReturnToKuaishouQueue();
        KuaishouArchivePage.ReturnRequested += (_, _) => ReturnToKuaishouQueue();
        Opened += (_, _) =>
        {
            if (!_startupLayoutApplied)
                ApplyStartupLayout();
            ShowKuaishouPage();
        };
        Closed += (_, _) =>
        {
            StopYunfanLicenseVerifyTimer();
            SavePlacement();
        };
        SizeChanged += (_, _) => RememberNormalPlacement();
        PositionChanged += (_, _) => RememberNormalPlacement();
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

    public bool IsExitReady => _exitReady;

    public void RequestExit()
    {
        if (_exitPending || _exitReady)
            return;
        _exitPending = true;
        Dispatcher.UIThread.Post(async () => await PrepareToExitAsync());
    }

    public bool HasWorkspaceTasks => ViewModel?.HasRunningWork() == true ||
        WeixinPublisherView.HasActivePublish || _weixinSeriesUpload?.IsRunning == true ||
        _weixinDownloadSettingsTarget?.IsDownloading == true || IqiyiPage.DataContext is IqiyiWorkspaceViewModel { IsBusy: true };

    public async Task<bool> StopForSwitchAsync()
    {
        if (_exitPending || _exitReady || _licenseVerifyRunning)
        {
            await TikTokPublisher.Ui.Views.InfoDialog.ShowAsync(this, "正在处理授权或退出请求，请稍后再切换。", "切换账号");
            return false;
        }
        _exitPending = true;
        await PrepareToExitAsync();
        return _exitReady;
    }

    private async Task PrepareToExitAsync()
    {
        try
        {
            IsEnabled = false;
            StopYunfanLicenseVerifyTimer();
            var dispatch = _xingeDispatch?.StopAsync() ?? Task.CompletedTask;
            WeixinPublisherView.StopWorkspace();
            _weixinSeriesUpload?.Stop();
            var iqiyiStopping = IqiyiPage.DataContext is IqiyiWorkspaceViewModel iqiyi
                ? iqiyi.StopAsync()
                : Task.CompletedTask;

            var stopping = Task.CompletedTask;
            if (ViewModel is { } viewModel)
            {
                viewModel.StatusMessage = "正在停止任务、保存进度并等待转码进程退出…";
                stopping = viewModel.ShutdownAsync();
            }

            await Task.WhenAll(stopping, iqiyiStopping, dispatch, MediaProcessGroup.Shared.StopAsync(),
                _weixinDownloadSettingsTarget?.StopForExitAsync() ?? Task.CompletedTask);
            while (WeixinPublisherView.HasActivePublish || _weixinSeriesUpload?.IsRunning == true)
                await Task.Delay(50);
            await WeixinPublisherView.DisposeWorkspaceAsync();
            _exitReady = true;
            Close();
        }
        catch (Exception ex)
        {
            IsEnabled = true;
            var message = $"无法退出，停止任务或保存进度失败：{ex.Message}";
            if (ViewModel is { } viewModel)
                viewModel.StatusMessage = message;
            System.Diagnostics.Trace.TraceError("退出前清理失败：{0}", ex);
            await ConfirmDialog.ShowAsync(this, "无法退出云帆助手", message);
        }
        finally
        {
            if (!_exitReady) TikTokPublisher.Core.Services.ClientWorkspace.CancelExit();
            _exitPending = false;
        }
    }

    public void BindWindowPlacement(IJsonSettingStore settingsStore) => _windowSettings = settingsStore;

    public void BindSettings(SystemSettingsViewModel viewModel)
    {
        SharedSettingsView.Bind(viewModel);
        viewModel.Load();
        viewModel.SettingsSaved += settings =>
        {
            ViewModel?.RefreshDramaSourceStatus();
            _weixinDownloadSettingsTarget?.ApplyClientSettings(settings);
        };
    }

    public void BindAdxSettings(AdxAutomationService service) => AdxSettingsView.Bind(service);

    public void BindDatabaseMaintenance(PlatformDatabase database,DatabaseBackupService backupService)
    {
        _platformDatabase=database;_databaseBackupService=backupService;
    }

    public void BindWeixinSeries(IPlatformPublishAdapter adapter)
    {
        _weixinSeriesUpload = new WeixinSeriesUploadView();
        _weixinSeriesUpload.Bind(adapter, () => WeixinPublisherView.SelectedAccountProfile);
        WeixinPublisherView.SetSeriesPublishContent(_weixinSeriesUpload);
    }

    public void BindWeixinWorkflow(MainWindowViewModel viewModel, IProjectScanner projectScanner,
        AdxAutomationService adxService, AdxBatchStore adxBatchStore,
        WeixinDirectoryMaterialPublishService directoryPublishService,
        WeixinMaterialDownloadService materialDownloadService,
        WeixinHighlightScheduleService highlightScheduleService,
        WeixinMaterialChannelVideoDeleteService channelVideoDeleteService,
        UnifiedPublishViewModel unifiedPublishViewModel)
    {
        unifiedPublishViewModel.BindAccounts(() => WeixinPublisherView.AccountProfiles.Select((account,index) =>
            new PublishTarget(account.Id,account.Name,account.ProfileDir,index)).ToArray());
        var unifiedPublishView=new UnifiedPublishView{DataContext=unifiedPublishViewModel};
        WeixinPublisherView.SetUnifiedPublishContent(unifiedPublishView);
        var workflowView = new WeixinWorkflowView { DataContext = viewModel };
        workflowView.Bind(() => WeixinPublisherView.SelectedAccountProfile);
        workflowView.SettingsRequested += (_, _) => ShowSettingsPage();
        var materialView = new WeixinMaterialUploadView();
        materialView.Bind(
            () => WeixinPublisherView.AccountProfiles,
            () => WeixinPublisherView.SelectedAccountProfile,
            WeixinPublisherView.SelectAccount,
            viewModel,
            projectScanner,
            adxService,
            adxBatchStore,
            directoryPublishService,
            materialDownloadService,
            highlightScheduleService,
            channelVideoDeleteService,
            unifiedPublishViewModel,
            WeixinPublisherView.ShowUnifiedPublish,
            ShowSettingsPage);
        WeixinPublisherView.SelectedAccountChanged += account =>
        {
            if (!viewModel.IsWeixinPlatform)
                return;
            workflowView.ApplyAccount(account);
            materialView.ApplyAccount(account);
            unifiedPublishViewModel.RefreshCommand.Execute(null);
        };
        WeixinPublisherView.SetWorkflowContent(workflowView);
        WeixinPublisherView.SetMaterialWorkflowContent(materialView);
        WeixinPublisherView.SetRuntimeLogContent(new WeixinRuntimeLogView { DataContext = viewModel });
        WeixinPublisherView.SetArchivedProjectsContent(new WeixinArchivedProjectsView { DataContext = viewModel });
    }

    public void BindKuaishouAdx(AdxAutomationService adxService, AdxBatchStore adxBatchStore,
        KuaishouAdxBatchResolver resolver)
    {
        KuaishouWorkflowPage.KuaishouAdxRequested += async (_, request) =>
        {
            var context = ViewModel?.GetKuaishouAdxProjectContext();
            if (context is null)
            {
                if (ViewModel is not null)
                    ViewModel.StatusMessage = "请先在快手分账列表中选择一个剧集项目。";
                return;
            }
            if (string.IsNullOrWhiteSpace(context.OriginalTitle) || string.IsNullOrWhiteSpace(context.NewTitle))
            {
                ViewModel!.StatusMessage = "所选项目必须同时包含原剧名和新剧名。";
                return;
            }
            var dialog = new KuaishouAdxMaterialsDialog(adxService, adxBatchStore, resolver,
                context, request.TopCount, request.PublishLocal, ViewModel!.QueueKuaishouAdxPublishAsync);
            await dialog.ShowDialog(this);
        };
    }

    public void BindAccountDatabase(ChannelsPublisher.Core.Services.AccountStore accountStore)
    {
        WeixinPublisherView.UseAccountStore(accountStore);
        KuaishouConfigPage.LoginHost = ViewModel;
        KuaishouConfigPage.UseAccountStore(accountStore);
        if (ViewModel is { } viewModel)
            KuaishouConfigPage.UseAccountAiStore(viewModel.AccountAiStore);
        KuaishouConfigPage.AccountsImported += accounts =>
        {
            WeixinPublisherView.RefreshImportedAccounts(accounts);
            ViewModel?.UseGlobalAccounts(WeixinPublisherView.AccountProfiles, WeixinPublisherView.SelectedAccountProfile);
        };
        GlobalAccountSidebar.DataContext = WeixinPublisherView.DataContext;
        CancellationTokenSource? accountSwitchDelay = null;
        WeixinPublisherView.SelectedAccountChanged += async account =>
        {
            var previous = accountSwitchDelay;
            var next = new CancellationTokenSource();
            accountSwitchDelay = next;
            previous?.Cancel();
            previous?.Dispose();
            try
            {
                await Task.Delay(160, next.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            ViewModel?.UseGlobalAccounts(WeixinPublisherView.AccountProfiles, account);
            await SwitchKuaishouConfigAccountAsync(account);
        };
        KuaishouConfigPage.ConfigSaved += (accountId, platform, path) =>
        {
            ViewModel?.RememberKuaishouConfigPath(accountId, platform, path);
            if (AnalyticsPage.DataContext is AnalyticsViewModel analytics)
                analytics.RefreshAccountNames();
            return Task.CompletedTask;
        };
        KuaishouConfigPage.ConfirmAccountEdition += (account, edition) =>
            ViewModel?.ConfirmKuaishouEditionChangeAsync(
                account,
                edition,
                message => ConfirmDialog.ShowAsync(this, "修改快手分账账号类型", message, 520, 220))
            ?? Task.FromResult(false);
        KuaishouConfigPage.AccountEditionApplied += async (account, edition) =>
        {
            if (ViewModel is null)
                return;
            await ViewModel.ApplyKuaishouEditionAsync(account, edition);
            RefreshAccountEditionSummary(account.Id);
        };
        KuaishouConfigPage.LoadAccount(WeixinPublisherView.SelectedAccountProfile, PublishPlatform.KuaishouPersonalRevenue);
        ViewModel?.UseGlobalAccounts(WeixinPublisherView.AccountProfiles, WeixinPublisherView.SelectedAccountProfile);
    }

    public void BindLegacySessionImport(LegacyAccountSessionImportService importService)
    {
        WeixinPublisherView.LegacySessionImportRequested += async (_, _) =>
        {
            var dialog = new LegacySessionImportDialog(importService, WeixinPublisherView.AccountProfiles);
            if (!await dialog.ShowDialog<bool>(this) || dialog.ImportedAccounts.Count == 0) return;
            WeixinPublisherView.RefreshImportedAccounts(dialog.ImportedAccounts);
            ViewModel?.UseGlobalAccounts(WeixinPublisherView.AccountProfiles, WeixinPublisherView.SelectedAccountProfile);
            if (ViewModel is not null)
                ViewModel.StatusMessage = $"已导入 {dialog.ImportedAccounts.Count} 个旧版账号登录状态。";
        };
    }

    private DramaDownloadViewModel? _weixinDownloadSettingsTarget;

    public void BindWeixinDownload(MainWindowViewModel mainViewModel)
    {
        var repository = YunfanClientSettingsRepository.Shared;
        var viewModel = new DramaDownloadViewModel(settingsRepository: repository,
            queueRepository: new YunfanDramaDownloadQueueRepository(new PlatformDatabase(repository.DatabasePath)));
        _weixinDownloadSettingsTarget = viewModel;
        viewModel.ConfigurePlatformQueues(DramaQueuePlatformKeys()
            .Select(key => (key, DramaQueuePlatformLabel(key)))
            .ToArray());
        viewModel.PlatformQueueTargetRequested += ResolveDramaQueueTarget;
        viewModel.TikTokQueueTargetRequested += () =>
        {
            var account = WeixinPublisherView.SelectedAccountProfile;
            return account is null
                ? null
                : new TikTokQueueImportTarget(account.Id, account.Name, account.WorkRootDirectory ?? string.Empty);
        };
        viewModel.TikTokQueueTargetsRequested += ListDramaQueueTargets;
        viewModel.ImportToQueueRequested += async request =>
        {
            await mainViewModel.ImportDownloadedProjectsAsync(request);
        };
        var view = new DramaDownloadView();
        view.Bind(viewModel, message => mainViewModel.StatusMessage = message);
        var autoDispatch = mainViewModel.UseKuaishouReleaseDispatcher(
            _windowSettings ?? new JsonSettingStore(new PlatformDatabase(repository.DatabasePath)));
        view.BindKuaishouReleaseDispatch(owner => new KuaishouReleaseDispatchDialog(autoDispatch).ShowDialog(owner));
        void RefreshTarget()
        {
            var account = WeixinPublisherView.SelectedAccountProfile;
            viewModel.UpdateTikTokQueueTarget(account is null
                ? null
                : new TikTokQueueImportTarget(account.Id, account.Name, account.WorkRootDirectory ?? string.Empty));
        }
        WeixinPublisherView.SelectedAccountChanged += _ => RefreshTarget();
        mainViewModel.ActiveAccountWorkRootDirectoryChanged += RefreshTarget;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DramaDownloadViewModel.DownloadWorkspace))
                RefreshTarget();
        };
        RefreshTarget();
        DramaDownloadHost.Content = view;
        if (YunfanFeatures.WeixinAssistantEnabled)
            WeixinPublisherView.SetDramaDownloadContent(CreateDramaDownloadShortcut());
    }

    private static string[] DramaQueuePlatformKeys() => YunfanFeatures.WeixinAssistantEnabled
        ? [DramaQueuePlatforms.Kuaishou, DramaQueuePlatforms.Weixin]
        : [DramaQueuePlatforms.Kuaishou];

    private Control CreateDramaDownloadShortcut()
    {
        var panel = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(new TextBlock
        {
            Text = "短剧搜索和下载在顶部「短剧下载」。可以把选中的剧加入快手分账或视频号队列。",
            Foreground = new SolidColorBrush(Color.Parse("#64748B")),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 520,
            TextAlignment = TextAlignment.Center,
        });
        var button = new Button
        {
            Content = "打开短剧下载",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        button.Click += (_, _) => ShowDramaDownloadPage();
        panel.Children.Add(button);
        return panel;
    }

    private TikTokQueueImportTarget? ResolveDramaQueueTarget(string platformKey)
    {
        var account = WeixinPublisherView.SelectedAccountProfile;
        if (account is null) return null;
        if (platformKey == DramaQueuePlatforms.Kuaishou &&
            !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out _))
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = "请先在快手分账配置中选择账号类型。";
            return null;
        }
        var workspace = ResolveDramaQueueWorkspace(account, platformKey);
        if (workspace is null) return null;
        return new TikTokQueueImportTarget(
            account.Id,
            DramaQueueAccountName(account, platformKey),
            workspace,
            platformKey,
            DramaQueuePlatformLabel(platformKey));
    }

    private IReadOnlyList<TikTokQueueImportTarget> ListDramaQueueTargets()
    {
        var targets = new List<TikTokQueueImportTarget>();
        foreach (var account in WeixinPublisherView.AccountProfiles)
        {
            foreach (var platformKey in DramaQueuePlatformKeys())
            {
                var workspace = ResolveDramaQueueWorkspace(account, platformKey);
                if (workspace is null) continue;
                targets.Add(new TikTokQueueImportTarget(
                    account.Id,
                    DramaQueueAccountName(account, platformKey),
                    workspace,
                    platformKey,
                    DramaQueuePlatformLabel(platformKey)));
            }
        }
        return targets;
    }

    private static string? ResolveDramaQueueWorkspace(ChannelsPublisher.Core.Models.PublishAccount account, string platformKey)
    {
        var kuaishou = IsKuaishouDramaQueue(platformKey);
        var configPath = kuaishou
            ? FirstExisting(account.KuaishouPersonalConfigPath, account.KuaishouEnterpriseConfigPath)
            : string.Empty;
        if (kuaishou && (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath)))
            return null;
        if (kuaishou && KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var edition))
        {
            var editionRoot = edition == PublishPlatform.KuaishouEnterpriseRevenue
                ? account.KuaishouEnterpriseWorkRootDirectory
                : account.KuaishouPersonalWorkRootDirectory;
            if (Directory.Exists(editionRoot)) return Path.GetFullPath(editionRoot);
        }
        var configured = ReadConfigWorkspace(configPath);
        if (Directory.Exists(configured)) return Path.GetFullPath(configured);
        return Directory.Exists(account.WorkRootDirectory) ? Path.GetFullPath(account.WorkRootDirectory) : null;
    }

    private static string DramaQueueAccountName(ChannelsPublisher.Core.Models.PublishAccount account, string platformKey) =>
        IsKuaishouDramaQueue(platformKey) ? KuaishouAccountConfig.DisplayName(account) : account.Name;

    private static bool IsKuaishouDramaQueue(string platformKey) =>
        platformKey is DramaQueuePlatforms.Kuaishou or DramaQueuePlatforms.KuaishouPersonal or DramaQueuePlatforms.KuaishouEnterprise;

    private static string FirstExisting(params string?[] paths) =>
        paths.Select(path => path?.Trim()).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path)) ?? "";

    private void RefreshAccountEditionSummary(string accountId)
    {
        if (WeixinPublisherView.DataContext is not ChannelsPublisher.Desktop.ViewModels.MainViewModel sidebar)
            return;
        sidebar.Accounts.FirstOrDefault(item =>
            string.Equals(item.Id, accountId, StringComparison.OrdinalIgnoreCase))
            ?.NotifyKuaishouEditionChanged();
    }

    private static string ReadConfigWorkspace(string? configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath)) return string.Empty;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath));
            if (document.RootElement.TryGetProperty("LastWorkspace", out var workspace))
                return workspace.GetString()?.Trim() ?? string.Empty;
        }
        catch (System.Text.Json.JsonException)
        {
        }
        catch (IOException)
        {
        }
        return string.Empty;
    }

    private static string DramaQueuePlatformLabel(string platformKey) => platformKey switch
    {
        DramaQueuePlatforms.Kuaishou => "快手分账",
        DramaQueuePlatforms.KuaishouPersonal => "快手分账个人",
        DramaQueuePlatforms.KuaishouEnterprise => "快手分账企业",
        _ => "视频号",
    };

    public void BindAnalytics(AnalyticsViewModel analyticsViewModel, MainWindowViewModel mainViewModel)
    {
        analyticsViewModel.Bind(
            () => mainViewModel.ListAnalyticsAccounts()
                .Where(account => account.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
                .ToArray());
        AnalyticsPage.DataContext = analyticsViewModel;
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    private void OnGlobalSidebarToggleClick(object? sender, RoutedEventArgs e)
    {
        _isGlobalSidebarCollapsed = !_isGlobalSidebarCollapsed;
        ApplySidebarWidth();
    }

    private void OnGlobalAccountSettingsRequested(object? sender, EventArgs e)
    {
        if (YunfanFeatures.WeixinAssistantEnabled)
            ShowWeixinPage();
        else
            ShowAccountSettingsPage();
        WeixinPublisherView.ShowAccountSettings();
    }

    private void ShowAccountSettingsPage()
    {
        WeixinPublisherView.IsVisible = true;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(WeixinNavButton);
    }

    private void OnWeixinNavClick(object? sender, RoutedEventArgs e) => ShowWeixinPage();

    private void OnDramaDownloadNavClick(object? sender, RoutedEventArgs e) => ShowDramaDownloadPage();

    private void OnKuaishouNavClick(object? sender, RoutedEventArgs e) => ShowKuaishouPage();

    public void BindIqiyi(IqiyiWorkspaceViewModel viewModel)
    {
        IqiyiPage.DataContext = viewModel;
        IqiyiNavButton.IsVisible = true;
    }

    private void OnIqiyiNavClick(object? sender, RoutedEventArgs e)
    {
        IqiyiPage.Activate();
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(IqiyiNavButton);
    }

    private void OnKuaishouConfigNavClick(object? sender, RoutedEventArgs e) =>
        ShowKuaishouConfigPage(KuaishouConfigPage.CurrentPlatform);

    private void OnKuaishouArchiveNavClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { HasKuaishouEdition: true } viewModel)
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = "请先在快手分账配置中选择账号类型。";
            return;
        }
        if (!viewModel.IsKuaishouPlatform)
            viewModel.EnterKuaishouPage();
        else
            viewModel.LoadKuaishouWorkspace();
        ShowKuaishouArchive();
    }

    private void OnSettingsNavClick(object? sender, RoutedEventArgs e) => ShowSettingsPage();
    private void OnAnalyticsNavClick(object? sender, RoutedEventArgs e) => ShowAnalyticsPage();
    private async void OnDatabaseClick(object? sender,RoutedEventArgs e)
    {
        if(_platformDatabase is null||_databaseBackupService is null)return;
        await new DatabaseMaintenanceDialog(_platformDatabase,_databaseBackupService).ShowDialog(this);
    }

    private void ShowWeixinPage()
    {
        ViewModel?.SelectPlatform(PublishPlatform.WeixinChannel);
        WeixinPublisherView.IsVisible = true;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(WeixinNavButton);
    }

    private void ShowDramaDownloadPage()
    {
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = true;
        PipelinePage.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(DramaDownloadNavButton);
    }

    private void ShowKuaishouPage()
    {
        ViewModel?.EnterKuaishouPage();
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = true;
        PipelineContent.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = true;
        KuaishouWorkflowPage.IsKuaishouMode = true;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(KuaishouNavButton);
    }

    private void ReturnToKuaishouQueue()
    {
        if (ViewModel?.IsKuaishouPlatform != true)
            return;
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = true;
        PipelineContent.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = true;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(KuaishouNavButton);
    }

    private void ShowKuaishouLogs()
    {
        if (ViewModel?.IsKuaishouPlatform != true)
            return;
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = true;
        PipelineContent.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = true;
        KuaishouArchivePage.IsVisible = false;
        KuaishouLogPage.Refresh();
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(KuaishouNavButton);
    }

    private void ShowKuaishouArchive()
    {
        if (ViewModel?.IsKuaishouPlatform != true)
            return;
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = true;
        PipelineContent.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = true;
        KuaishouArchivePage.Refresh();
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(KuaishouArchiveNavButton);
    }

    private async Task ConfirmAndArchiveKuaishouAsync()
    {
        if (ViewModel is null || !ViewModel.IsKuaishouPlatform)
            return;
        var count = ViewModel.VisibleJobs.Count(row => row.IsChecked);
        if (count == 0)
        {
            ViewModel.StatusMessage = "请先勾选要归档的项目。";
            return;
        }

        var dialog = new Window
        {
            Title = "确认归档",
            Width = 480,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"确认归档 {count} 个快手分账项目？归档后保持 source/workflow 目录，并删除原视频、转码视频和素材视频。",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                },
            },
        };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
        };
        ((StackPanel)dialog.Content).Children.Add(buttons);
        var confirmed = false;
        var cancel = new Button { Content = "取消" };
        var ok = new Button { Content = "归档" };
        cancel.Click += (_, _) => dialog.Close();
        ok.Click += (_, _) =>
        {
            confirmed = true;
            dialog.Close();
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        await dialog.ShowDialog(this);
        if (!confirmed)
            return;
        var failures = await ViewModel.ArchiveCheckedKuaishouAsync();
        if (failures.Count == 0)
            return;
        await ShowNoticeAsync(
            "归档失败",
            string.Join(Environment.NewLine + Environment.NewLine, failures));
    }

    private async Task ShowNoticeAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 520,
            Height = 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                },
            },
        };
        var close = new Button { Content = "知道了", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close();
        ((StackPanel)dialog.Content).Children.Add(close);
        await dialog.ShowDialog(this);
    }

    private void ShowSettingsPage()
    {
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = true;
        PipelineContent.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = true;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(SettingsNavButton);
    }

    private void OnXingeServicesNavClick(object? sender, RoutedEventArgs e) => ShowXingeServicesPage();

    private void ShowXingeServicesPage()
    {
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = true;
        PipelineContent.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = true;
        AnalyticsPage.IsVisible = false;
        SetActiveNavigation(XingeServicesNavButton);
    }

    public void BindXinge()
    {
        if (ViewModel is null || _xingeDispatch is not null)
            return;
        var connection = new XingeConnectionViewModel(
            PlatformPublisherPaths.SettingsDatabasePath,
            "云帆",
            "启用后客户端用账号登录 XINGE，注册当前工作目录和快手分账账号，并接收 XINGE 下发的快手分账上传命令。客户端 ID/Token 仅用于兼容旧配置。")
        {
            ShowHeading = true,
            ShowSaveButton = true,
            Heading = "系统服务",
        };
        connection.Load();
        connection.StatusRequested += message =>
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = message;
        };
        XingeConnectionView.Bind(connection);
        ViewModel.KuaishouDailyUploadLimitReached += (accountId, message) =>
        {
            _xingeDispatch?.ReportDailyUploadLimit(accountId);
            _ = ConfirmDialog.ShowAsync(this, KuaishouDailyUploadLimit.Detail, message, 480, 210);
        };
        _xingeDispatch = new YunfanXingeDispatchService(ViewModel);
        _xingeDispatch.StatusChanged += message =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                connection.Status = message;
                if (message.Contains("已登录", StringComparison.Ordinal))
                    connection.RefreshCredentials();
                if (ViewModel is not null)
                    ViewModel.StatusMessage = message;
            });
        };
        _xingeDispatch.Start();
        Closed += (_, _) => _xingeDispatch?.Stop();
    }

    private void ShowAnalyticsPage()
    {
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        KuaishouConfigPage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = true;
        SetActiveNavigation(AnalyticsNavButton);
    }

    private void SetActiveNavigation(Button activeButton)
    {
        IqiyiPage.IsVisible = ReferenceEquals(activeButton, IqiyiNavButton);
        ApplySidebarWidth();
        foreach (var button in new[]
                 {
                     WeixinNavButton,
                     DramaDownloadNavButton,
                     KuaishouNavButton,
                     IqiyiNavButton,
                     KuaishouConfigNavButton,
                     KuaishouArchiveNavButton,
                     AnalyticsNavButton,
                     SettingsNavButton,
                     XingeServicesNavButton,
                 })
        {
            SetActiveNav(button, ReferenceEquals(button, activeButton));
        }
    }

    private static void SetActiveNav(Button button, bool active)
    {
        if (active)
            button.Classes.Add("navActive");
        else
            button.Classes.Remove("navActive");
    }

    private async void PickProjectDirectory_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择短剧项目目录",
            AllowMultiple = false,
        });
        if (folders.Count > 0 && ViewModel is not null)
            ViewModel.DraftProjectDirectory = folders[0].Path.LocalPath;
    }

    private async void PickConfigFile_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择平台账号配置",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("JSON 配置") { Patterns = ["*.json"] },
                FilePickerFileTypes.All,
            ],
        });
        if (files.Count > 0 && ViewModel is not null)
        {
            var path = files[0].Path.LocalPath;
            if (ViewModel.SelectedPlatform.Value is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
                await ViewModel.UpdateSelectedAccountConfigPathAsync(path);
            else
                ViewModel.DraftConfigPath = path;
        }
    }

    private async void PickCustomVideoFiles_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要发表的视频",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("视频文件")
                {
                    Patterns = ["*.mp4", "*.mov", "*.m4v", "*.mkv", "*.avi", "*.flv", "*.ts", "*.wmv", "*.webm"],
                },
                FilePickerFileTypes.All,
            ],
        });
        if (files.Count == 0 || ViewModel is null)
            return;

        var paths = files.Select(file => file.Path.LocalPath).ToArray();
        ViewModel.DraftCustomVideoFilesText = string.Join(Environment.NewLine, paths);
        if (!Directory.Exists(ViewModel.DraftProjectDirectory))
            ViewModel.DraftProjectDirectory = Path.GetDirectoryName(paths[0]) ?? string.Empty;
    }

    private async void OpenWeixinPublishConfig_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
            return;

        var draftJob = new PublishJob
        {
            PlatformOptionsJson = ViewModel.DraftPlatformOptionsJson,
            PublishDescription = ViewModel.DraftPublishDescription,
            DeclareOriginal = ViewModel.DraftDeclareOriginal,
            HideLocation = ViewModel.DraftHideLocation,
        };
        var result = await WeixinPublishConfigDialog.ShowAsync(this, WeixinPublishOptions.FromJob(draftJob),
            showSeriesUploadMode: ViewModel.IsWeixinPlatform && ViewModel.SelectedJobKind?.Value == PublishJobKind.Series);
        if (result is null)
            return;

        ViewModel.DraftPlatformOptionsJson = result.ToJson();
        ViewModel.DraftPublishDescription = result.DescriptionTemplate;
        ViewModel.DraftDeclareOriginal = result.DeclareOriginal;
        ViewModel.DraftHideLocation = !string.IsNullOrWhiteSpace(result.LocationOptionText);
        ViewModel.StatusMessage = "视频号高级发表配置已应用到新任务。";
    }

    private bool _switchingKuaishouConfig;

    private void ShowKuaishouConfigPage(PublishPlatform platform)
    {
        if (ViewModel?.SelectedAccount is null)
        {
            if (ViewModel is not null) ViewModel.StatusMessage = "请先在左侧添加并选择账号。";
            return;
        }
        WeixinPublisherView.IsVisible = false;
        DramaDownloadPage.IsVisible = false;
        PipelinePage.IsVisible = false;
        KuaishouWorkflowPage.IsVisible = false;
        KuaishouLogPage.IsVisible = false;
        KuaishouArchivePage.IsVisible = false;
        SettingsPage.IsVisible = false;
        XingeServicesPage.IsVisible = false;
        AnalyticsPage.IsVisible = false;
        KuaishouConfigPage.IsVisible = true;
        KuaishouConfigPage.LoadAccount(WeixinPublisherView.SelectedAccountProfile, platform);
        SetActiveNavigation(KuaishouConfigNavButton);
    }

    private async void OpenKuaishouPersonalConfig_Click(object? sender, RoutedEventArgs e)
    {
        var platform = ViewModel?.IsKuaishouPlatform == true
            ? ViewModel.SelectedPlatform.Value
            : PublishPlatform.KuaishouPersonalRevenue;
        if (KuaishouConfigPage.IsVisible && !await KuaishouConfigPage.TryLeaveAsync(this)) return;
        ShowKuaishouConfigPage(platform);
    }

    private async Task SwitchKuaishouConfigAccountAsync(ChannelsPublisher.Core.Models.PublishAccount? account)
    {
        if (_switchingKuaishouConfig) return;
        if (!KuaishouConfigPage.IsVisible)
            return;
        var previousId = KuaishouConfigPage.AccountId;
        if (!string.IsNullOrEmpty(previousId) &&
            string.Equals(previousId, account?.Id, StringComparison.OrdinalIgnoreCase))
            return;
        _switchingKuaishouConfig = true;
        try
        {
            if (!await KuaishouConfigPage.TryLeaveAsync(this))
            {
                if (!string.IsNullOrEmpty(previousId))
                    WeixinPublisherView.SelectAccount(previousId);
                return;
            }
            KuaishouConfigPage.LoadAccount(account, KuaishouConfigPage.CurrentPlatform);
        }
        finally
        {
            _switchingKuaishouConfig = false;
        }
    }

    private void ApplyStartupLayout()
    {
        var screens = Screens;
        if (screens is null)
            return;

        MainWindowPlacement? saved = null;
        try
        {
            if (_windowSettings is not null &&
                _windowSettings.TryLoad<MainWindowPlacement>(PlacementKey, out var loaded))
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
            ApplyCompactLayout(LaptopLayout.IsCompact(workWidth, workHeight), LaptopLayout.ShouldShortenNav(workWidth));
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

    private void ApplyCompactLayout(bool compact, bool shortenNav)
    {
        _compactLayout = compact;
        Classes.Set("compact", compact);
        ApplySidebarWidth();
        BrandTitle.Text = compact ? "云帆" : "云帆多平台发布助手";
        ToolTip.SetTip(BrandTitle, compact ? "云帆多平台发布助手" : null);
        SetNavLabel(WeixinNavButton, "视频号助手", "视频号", shortenNav);
        SetNavLabel(DramaDownloadNavButton, "短剧下载", "下载", shortenNav);
        SetNavLabel(KuaishouNavButton, "快手分账", "快手", shortenNav);
        SetNavLabel(IqiyiNavButton, "爱奇艺发布", "爱奇艺", shortenNav);
        SetNavLabel(AnalyticsNavButton, "数据统计", "统计", shortenNav);
        SetNavLabel(DatabaseNavButton, "数据库", "数据库", shortenNav);
        SetNavLabel(SettingsNavButton, "系统设置", "设置", shortenNav);
        SetNavLabel(XingeServicesNavButton, "系统服务", "服务", shortenNav);
    }

    private void ApplySidebarWidth()
    {
        ShellLayout.ColumnDefinitions[0].Width = new GridLength(
            IqiyiPage.IsVisible ? 0 : _isGlobalSidebarCollapsed ? CollapsedSidebarWidth : ExpandedSidebarWidth);
        ExpandedGlobalSidebar.IsVisible = !IqiyiPage.IsVisible && !_isGlobalSidebarCollapsed;
        CollapsedGlobalSidebar.IsVisible = !IqiyiPage.IsVisible && _isGlobalSidebarCollapsed;
    }

    private static void SetNavLabel(Button button, string full, string shortLabel, bool shorten)
    {
        var useShort = shorten && !string.Equals(shortLabel, full, StringComparison.Ordinal);
        button.Content = useShort ? shortLabel : full;
        ToolTip.SetTip(button, useShort ? full : null);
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
        if (_windowSettings is null)
            return;
        if (_normalPlacement is null)
            RememberNormalPlacement();
        if (_normalPlacement is null)
            return;

        _normalPlacement.Maximized = WindowState == WindowState.Maximized;
        try
        {
            _windowSettings.Save(PlacementKey, _normalPlacement);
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
