using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using PlatformPublisher.Adx.Automation;
using PlatformPublisher.Adx.Storage;
using PlatformPublisher.Analytics.Storage;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Common;
using TikTokPublisher.Ui.ViewModels;
using TikTokPublisher.Ui.Views;
using Account = ChannelsPublisher.Core.Models.PublishAccount;
using AccountStore = ChannelsPublisher.Core.Services.AccountStore;
using WorkspaceViewModel = PlatformPublisher.Desktop.ViewModels.MainWindowViewModel;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouUploadWorkspace : UserControl, IDisposable
{
    private const string SelectedAccountKey = "ui.kuaishou_active_account";
    private readonly DispatcherTimer _queueStatusTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly ObservableCollection<SidebarAccount> _visibleSidebarAccounts = new();
    private readonly Dictionary<string, SidebarAccount> _sidebarAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly SidebarListState _sidebarListState;
    private ServiceProvider? _services;
    private FileStream? _lease;
    private WorkspaceViewModel? _viewModel;
    private AccountStore? _accounts;
    private IJsonSettingStore? _settings;
    private YunfanXingeDispatchService? _dispatch;
    private Account? _selectedAccount;
    private string _page = "queue";
    private bool _updatingSelection;
    private bool _changingAccount;
    private bool _changingPage;
    private bool _active;
    private bool _disposed;
    private Task? _initialization;

    public event Action? SettingsRequested;
    public event Action? RuntimeChanged;
    public bool HasActiveUploads => _viewModel?.HasRunningWork() == true || WorkspaceAccounts.Any(IsRunning);

    private IEnumerable<Account> WorkspaceAccounts =>
        _accounts?.Accounts.Where(account => !account.KuaishouRemovedFromWorkspace) ?? [];

    public KuaishouUploadWorkspace()
    {
        InitializeComponent();
        _sidebarListState = new SidebarListState(AccountList);
        AccountList.ItemsSource = _visibleSidebarAccounts;
        _queueStatusTimer.Tick += (_, _) => RefreshSidebarQueueStatuses();
        Workflow.UseEmbeddedUploadLayout();
        Configuration.UseWorkspaceNavigation();
        Workflow.KuaishouConfigRequested += async (_, _) => await ShowPageAsync("config");
        Workflow.KuaishouCookieImported += account =>
        {
            AccountSearch.Text = "";
            SelectAccount(account);
            if (AccountList.SelectedItem is { } selected) AccountList.ScrollIntoView(selected);
        };
        Workflow.SettingsRequested += (_, _) => SettingsRequested?.Invoke();
        Workflow.ViewLogsRequested += async (_, _) => await ShowPageAsync("logs");
        LogView.ReturnRequested += async (_, _) => await ShowPageAsync("queue");
        ArchiveView.ReturnRequested += async (_, _) => await ShowPageAsync("queue");
        Workflow.ArchiveRequested += async (_, _) => await ArchiveCheckedAsync();
        Workflow.KuaishouAdxRequested += async (_, request) => await OpenAdxAsync(request);
    }

    private Window? Owner => TopLevel.GetTopLevel(this) as Window;

    public void MountAccountPanel(Panel host)
    {
        WorkspaceLayout.Children.Remove(Sidebar);
        WorkspaceLayout.ColumnDefinitions[0].Width = new GridLength(0);
        host.Children.Add(Sidebar);
    }

    public void SetAccountPanelVisible(bool visible)
    {
        if (Sidebar.IsVisible == visible)
            return;
        if (!visible)
            _sidebarListState.CaptureScroll();
        Sidebar.IsVisible = visible;
        if (visible)
            _sidebarListState.RestoreScroll();
    }

    public async Task ActivateAsync()
    {
        _active = true;
        if (await EnsureInitializedAsync() && _active && !_disposed)
        {
            _viewModel?.SetKuaishouQueueStatusVisible(Workflow.IsVisible);
            RefreshSidebar();
            _viewModel?.RefreshKuaishouSidebarUploadCounts();
            _queueStatusTimer.Start();
            RefreshHistory();
        }
    }

    public void Deactivate()
    {
        _active = false;
        _queueStatusTimer.Stop();
        _viewModel?.SetKuaishouQueueStatusVisible(false);
    }

    public Task<bool> TryLeaveAsync(Window owner) =>
        DedupConfiguration.IsVisible ? DedupConfiguration.TryLeaveAsync(owner) :
        Configuration.IsVisible ? Configuration.TryLeaveAsync(owner) : Task.FromResult(true);

    public bool BindAnalytics(AnalyticsView analytics)
    {
        if (_viewModel is not { } viewModel || _services is null)
            return false;
        if (analytics.DataContext is not AnalyticsViewModel)
        {
            var analyticsModel = _services.GetRequiredService<AnalyticsViewModel>();
            analyticsModel.Bind(
                () => viewModel.ListAnalyticsAccounts()
                    .Where(account => account.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
                    .ToArray());
            analytics.DataContext = analyticsModel;
        }
        else if (analytics.IsVisible && analytics.DataContext is AnalyticsViewModel existingAnalytics)
        {
            // Re-entering statistics can show its parent without changing the child's IsVisible.
            existingAnalytics.RefreshAccountNames();
        }
        return true;
    }

    private async Task<bool> EnsureInitializedAsync()
    {
        if (_disposed)
            return false;
        if (_viewModel is not null && _initialization?.IsCompleted != false)
            return true;
        var initialization = _initialization ??= InitializeAsync();
        await initialization;
        if (_viewModel is not null)
            return !_disposed;
        if (ReferenceEquals(_initialization, initialization))
            _initialization = null;
        return false;
    }

    private async Task InitializeAsync()
    {
        StartupError.Text = "正在加载快手工作区…";
        Unavailable.IsVisible = true;
        ServiceProvider? services = null;
        FileStream? lease = null;
        WorkspaceViewModel? viewModel = null;
        try
        {
            (services, lease) = await Task.Run(() =>
            {
                var oldClients = Process.GetProcessesByName("YunfanPlatformPublisher");
                try
                {
                    if (oldClients.Any(process => process.Id != Environment.ProcessId))
                        throw new InvalidOperationException("请先退出独立云帆客户端，再打开快手上传，以免后台任务重复运行。");
                }
                finally
                {
                    foreach (var process in oldClients) process.Dispose();
                }

                var ownership = KuaishouWorkspaceLease.Acquire();
                ServiceProvider? provider = null;
                try
                {
                    provider = PlatformPublisherServices.Build(embeddedInTikTok: true);
                    _ = provider.GetRequiredService<AnalyticsRepository>();
                    provider.GetRequiredService<LegacyDatabaseImporter>().Import(
                        PlatformPublisherPaths.LegacySettingsDatabasePath,
                        PlatformPublisherPaths.LegacyAnalyticsDatabasePath);
                    return (provider, ownership);
                }
                catch
                {
                    provider?.Dispose();
                    ownership.Dispose();
                    throw;
                }
            });

            if (_disposed)
                return;
            KuaishouPersonalConfig.ConfigureDatabase(
                services.GetRequiredService<AccountJsonSettingStore>(),
                services.GetRequiredService<KuaishouCredentialStore>(), services.GetRequiredService<PlatformDatabase>());
            var accounts = services.GetRequiredService<AccountStore>();
            var settings = services.GetRequiredService<IJsonSettingStore>();
            accounts.Load();
            foreach (var profile in accounts.Accounts)
                ClientWorkspace.RegisterDirectories(profile.KuaishouPersonalWorkRootDirectory, profile.KuaishouEnterpriseWorkRootDirectory,
                    profile.KuaishouPersonalArchiveRootDirectory, profile.KuaishouEnterpriseArchiveRootDirectory);
            viewModel = services.GetRequiredService<WorkspaceViewModel>();
            await viewModel.Initialization;
            if (_disposed)
                return;
            _accounts = accounts;
            _settings = settings;
            _services = services;
            _lease = lease;
            _viewModel = viewModel;
            _viewModel.KsSettleLoginRefresh.Updated += OnSidebarProbeCompleted;
            _avatarCache = new KuaishouAvatarCache(Path.GetDirectoryName(services.GetRequiredService<PlatformDatabase>().Path)!);
            _avatarLifetime = new CancellationTokenSource();
            _viewModel.KsSettleLogins.AvatarAvailable += OnAvatarAvailable;
            _viewModel.KsSettleLogins.Invalidated += OnSidebarLoginInvalidated;
            _viewModel.ScanChanged += OnScanChanged;
            _viewModel.ScanSaved += OnScanSaved;
            _viewModel.KuaishouTodayUploadCountsChanged += RefreshSidebarUploadCounts;
            OnlineSeries.UseCache(services.GetRequiredService<PlatformDatabase>());
            _viewModel.KuaishouOnlineChanged += OnlineSeries.Invalidate;
            _viewModel.KuaishouAccountRunChanged += OnSidebarQueueChanged;
            lease = null;
            services = null;
            viewModel = null;

            DataContext = _viewModel;
            Sidebar.DataContext = _viewModel;
            Workflow.Bind(() => _selectedAccount);
            Configuration.LoginHost = _viewModel;
            Configuration.UseAccountStore(accounts);
            Configuration.UseAccountAiStore(_viewModel.AccountAiStore);
            Configuration.ConfigSaved += OnConfigSavedAsync;
            Configuration.ConfirmAccountEdition += ConfirmEditionAsync;
            Configuration.AccountEditionApplied += ApplyEditionAsync;
            Configuration.AccountsImported += OnAccountsImported;
            var selectedId = settings.Load(SelectedAccountKey, () => "");
            SelectAccount(WorkspaceAccounts.FirstOrDefault(account => account.Id == selectedId) ??
                WorkspaceAccounts.FirstOrDefault());
            _viewModel.UseKuaishouReleaseDispatcher(settings);
            _services.GetRequiredService<KuaishouOnlineQueueWorker>().Start();
            _dispatch = new YunfanXingeDispatchService(
                _viewModel,
                _services.GetRequiredService<YunfanDramaSettingsProvider>(),
                followSoftwareLogin: true);
            _viewModel.KuaishouDailyUploadLimitReached += OnDailyLimitReached;
            _dispatch.Start();
            ApplyPage();
            RuntimeChanged?.Invoke();
        }
        catch (Exception ex)
        {
            StartupError.Text = $"快手工作区加载失败：{ex.Message}";
            Trace.TraceError(ex.ToString());
            ReleaseRuntime();
            ApplyPage();
            RuntimeChanged?.Invoke();
        }
        finally
        {
            viewModel?.Shutdown();
            services?.Dispose();
            lease?.Dispose();
        }
    }

    private async void Retry_Click(object? sender, RoutedEventArgs e) => await ActivateAsync();

    private async void SubPage_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page })
            await ShowPageAsync(page);
    }

    private async Task ShowPageAsync(string page)
    {
        if (page == "global")
            page = "queue";
        if (_page == page || _changingPage || _viewModel is null)
            return;
        _changingPage = true;
        try
        {
            if ((!IsConfigurationPage(page) || _page == "dedup") && Owner is { } owner && !await TryLeaveAsync(owner))
                return;
            if (page == "dedup")
                LoadDedupAccount();
            if (page == "config" && !IsConfigurationPage(_page))
                Configuration.LoadAccount(_selectedAccount, _viewModel.SelectedPlatform.Value);
            _page = page;
            ApplyPage();
        }
        finally
        {
            _changingPage = false;
        }
    }

    private static bool IsConfigurationPage(string page) => page is "config" or "shelf";

    private void ApplyPage()
    {
        var ready = _viewModel is not null;
        Unavailable.IsVisible = !ready;
        SubNavigation.IsEnabled = ready;
        Sidebar.IsEnabled = ready;
        OnlineSeries.IsVisible = ready && _page == "online";
        BindOnlineSeries();
        QueueFooter.IsVisible = _page != "online";
        Workflow.IsVisible = ready && _page == "queue";
        Configuration.IsVisible = ready && IsConfigurationPage(_page);
        DedupConfiguration.IsVisible = ready && _page == "dedup";
        LogView.IsVisible = ready && _page == "logs";
        ArchiveView.IsVisible = ready && _page == "archived";
        AllHistoryAccounts.IsVisible = LogView.IsVisible || ArchiveView.IsVisible;
        _viewModel?.SetKuaishouQueueStatusVisible(_active && Workflow.IsVisible);
        foreach (var button in SubNavigation.Children.OfType<Button>())
        {
            var active = Equals(button.Tag, _page);
            button.Classes.Set("topNavItemActive", active);
            if (active && _active && button.IsLoaded)
                button.BringIntoView();
        }
        if (Configuration.IsVisible)
            Configuration.SelectWorkspacePage(_page == "shelf");
        RefreshHistory();
    }

    private void OnHistoryScopeChanged(object? sender, RoutedEventArgs e) => RefreshHistory();

    private void RefreshHistory()
    {
        if (_viewModel is not { } viewModel)
            return;
        var all = AllHistoryAccounts.IsChecked == true;
        if (_page == "logs")
            LogView.SetAccountScope(all);
        if (_page == "archived")
        {
            viewModel.UseKuaishouArchiveAccountScope = true;
            viewModel.KuaishouArchiveAllAccounts = all;
            ArchiveView.Refresh();
        }
    }

    private void AccountSearch_TextChanged(object? sender, TextChangedEventArgs e) =>
        RefreshSidebar(refreshNames: false);

    private void RefreshSidebar(bool refreshNames = true)
    {
        if (_accounts is null || AccountList is null)
            return;
        _updatingSelection = true;
        try
        {
            var keyword = AccountSearch.Text?.Trim() ?? "";
            var configStore = _services?.GetRequiredService<AccountJsonSettingStore>();
            var visible = new List<SidebarAccount>();
            var stale = _sidebarAccounts.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sequenceNumber = 0;
            foreach (var account in WorkspaceAccounts)
            {
                stale.Remove(account.Id);
                if (!_sidebarAccounts.TryGetValue(account.Id, out var row))
                {
                    row = new SidebarAccount(account);
                    _sidebarAccounts.Add(account.Id, row);
                }

                // Number the full workspace before applying the sidebar search.
                row.SequenceNumber = ++sequenceNumber;
                if (refreshNames && configStore is not null)
                {
                    var identity = KuaishouAccountConfig.SidebarIdentity(account, configStore);
                    row.UpdateAccount(account, identity.Name, AccountSummary(account));
                    row.UserId = identity.UserId;
                    BindAvatar(row);
                }
                row.UploadBadge = GetUploadBadge(account);
                row.QueueStatus = ReadQueueStatus(account);
                if (row.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    account.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    row.UserId.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    account.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    account.Nickname.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    visible.Add(row);
            }

            foreach (var id in stale)
                _sidebarAccounts.Remove(id);
            if (refreshNames)
            {
                // Group before filtering so a search cannot change the badge or its color.
                foreach (var group in _sidebarAccounts.Values.GroupBy(row => row.Name))
                {
                    var badges = KuaishouUidBadge.ForNamesakes(group.Select(row => row.UserId));
                    var sameId = group.ToLookup(row => row.UserId);
                    foreach (var row in group)
                    {
                        row.UidBadge = badges.GetValueOrDefault(row.UserId, KuaishouUidBadge.Empty);
                        if (group.Count() == 1) continue;
                        var local = row.Account.Id;
                        var profile = local[^Math.Min(4, local.Length)..];
                        var suffix = row.UserId.Length == 0 ? profile :
                            sameId[row.UserId].Count() > 1 ? $"{row.UserId} · {profile}" :
                            row.UidBadge.ShowFullId ? row.UserId : "";
                        if (suffix.Length > 0)
                            row.UpdateAccount(row.Account, row.Name, $"{AccountSummary(row.Account)} · {suffix}");
                    }
                }
            }
            SidebarListState.UpdateRows(_visibleSidebarAccounts, visible);
            var selected = visible.FirstOrDefault(row =>
                string.Equals(row.Account.Id, _selectedAccount?.Id, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(AccountList.SelectedItem, selected))
                AccountList.SelectedItem = selected;
        }
        finally
        {
            _updatingSelection = false;
        }
        if (refreshNames)
            RefreshSidebarLoginStatuses();
    }

    private static string AccountSummary(Account account) =>
        KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out _)
            ? KuaishouAccountEdition.Label(account.KuaishouAccountEdition)
            : "未设置账号类型";

    private KuaishouUploadCountBadge GetUploadBadge(Account account) =>
        KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform) && _viewModel is { } vm
            ? KuaishouUploadCountBadge.Create(vm.GetKuaishouTodayUploadCount(platform, account.Id),
                vm.IsKuaishouDailyUploadLimited(account.Id))
            : KuaishouUploadCountBadge.Unknown;

    private void RefreshSidebarUploadCounts()
    {
        foreach (var row in _sidebarAccounts.Values)
            row.UploadBadge = GetUploadBadge(row.Account);
    }

    private KuaishouAccountQueueStatus ReadQueueStatus(Account account)
    {
        if (_viewModel is not { } viewModel ||
            !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform))
            return default;

        return new KuaishouAccountQueueStatus(
            viewModel.IsKuaishouPublishRunning(account.Id, platform));
    }

    private void RefreshSidebarQueueStatuses(string? accountId = null)
    {
        if (_disposed)
            return;
        foreach (var row in _sidebarAccounts.Values)
        {
            if (accountId is null || string.Equals(row.Account.Id, accountId, StringComparison.OrdinalIgnoreCase))
                row.QueueStatus = ReadQueueStatus(row.Account);
        }
    }

    private void OnSidebarQueueChanged(string accountId)
    {
        RefreshSidebarQueueStatuses(accountId);
        if (_active) RefreshSidebarLoginStatuses(accountId);
    }

    private KuaishouAvatarCache? _avatarCache;
    private CancellationTokenSource? _avatarLifetime;
    private readonly Dictionary<string, Bitmap> _avatars = new();
    private readonly HashSet<string> _avatarReads = new();

    private void BindAvatar(SidebarAccount row)
    {
        var uid = row.UserId;
        row.Avatar = _avatars.GetValueOrDefault(uid);
        if (row.Avatar == null && KuaishouAvatarCache.ValidUid(uid) && _avatarReads.Add(uid))
            _ = LoadAvatarAsync(uid, null);
    }

    private void OnAvatarAvailable(string accountId, string uid, string? url)
    {
        var cache = _avatarCache;
        Dispatcher.UIThread.Post(() =>
        {
            if (cache == null || cache != _avatarCache || _disposed) return;
            // Password and queue logins can bind a previously empty profile.
            if (!_sidebarAccounts.TryGetValue(accountId, out var row) || row.UserId != uid)
                RefreshSidebar();
            if (string.IsNullOrWhiteSpace(url) || !_sidebarAccounts.TryGetValue(accountId, out row) || row.UserId != uid)
                return;
            _ = LoadAvatarAsync(uid, url);
        });
    }

    private async Task LoadAvatarAsync(string uid, string? url)
    {
        if (_avatarCache is not { } cache || _avatarLifetime is not { } lifetime) return;
        var ct = lifetime.Token;
        try
        {
            var bytes = await Task.Run(() => url == null ? cache.ReadAsync(uid, ct) : cache.RefreshAsync(uid, url, ct), ct);
            if (bytes == null || _disposed || cache != _avatarCache || ct.IsCancellationRequested ||
                url == null && _avatars.ContainsKey(uid)) return;
            using var stream = new MemoryStream(bytes);
            var image = new Bitmap(stream);
            _avatars.Remove(uid, out var previous);
            _avatars[uid] = image;
            foreach (var row in _sidebarAccounts.Values)
                if (row.UserId == uid) row.Avatar = image;
            previous?.Dispose();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Trace.TraceWarning($"快手头像加载失败（{ex.GetType().Name}）"); }
    }

    private void OnScanSaved(string accountId)
    {
        if (_disposed || _viewModel == null) return;
        if (_selectedAccount?.Id == accountId) Configuration.RefreshScanIdentity();
    }

    private void OnScanChanged(string accountId)
    {
        if (_disposed || _viewModel == null) return;
        RefreshSidebar();
    }

    private void OnSidebarLoginInvalidated(string accountId, string edition) =>
        Dispatcher.UIThread.Post(() => RefreshSidebarLoginStatuses(accountId, edition));

    private void OnSidebarProbeCompleted(string accountId, string edition) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_active && !_disposed && _viewModel is { } vm && _services is not null)
                CaptureSidebarLogins(vm, _services.GetRequiredService<AccountJsonSettingStore>(), accountId, edition);
        });

    private void RefreshSidebarLoginStatuses(string? accountId = null, string? edition = null)
    {
        if (_disposed || _viewModel is not { } viewModel || _services is null)
            return;
        var store = _services.GetRequiredService<AccountJsonSettingStore>();
        var snapshots = CaptureSidebarLogins(viewModel, store, accountId, edition);
        viewModel.TrackKuaishouLogins(snapshots, fullRoster: accountId is null);
    }

    private KuaishouDispatchLoginCache.Snapshot[] CaptureSidebarLogins(
        WorkspaceViewModel viewModel, AccountJsonSettingStore configStore, string? accountId, string? edition)
    {
        var snapshots = new List<KuaishouDispatchLoginCache.Snapshot>();
        foreach (var row in _sidebarAccounts.Values)
        {
            var account = row.Account;
            if (accountId is not null && !string.Equals(accountId, account.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform))
            {
                row.UpdateLoginStatus(null);
                continue;
            }
            var accountEdition = WorkspaceViewModel.KsSettleEdition(platform);
            if (edition is not null && !string.Equals(edition, accountEdition, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var path = WorkspaceViewModel.ReadKsSettleAuthPath(account, platform, configStore);
                var snapshot = viewModel.KsSettleLogins.Capture(account.Id, accountEdition, path);
                snapshots.Add(snapshot);
                var renewal = KuaishouAuthCookies.ReadPassToken(path) switch
                {
                    null => null,
                    { Present: false } => "无续期凭据，会话过期后需重新扫码",
                    { Expires: { } expires } => $"可自动续期，passToken 到期 {expires.ToLocalTime():MM-dd HH:mm}",
                    _ => "可自动续期",
                };
                row.UpdateLoginStatus(snapshot, viewModel.ScanStatus.GetValueOrDefault(account.Id),
                    viewModel.KsSettleLoginRefresh.NextCheck(snapshot), renewal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                      InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
            {
                row.UpdateLoginStatus(null, "暂时无法读取快手登录态。");
            }
        }
        return snapshots.ToArray();
    }

    private async void AccountList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelection || _changingAccount || !Sidebar.IsEffectivelyVisible ||
            AccountList.SelectedItem is not SidebarAccount row ||
            string.Equals(row.Account.Id, _selectedAccount?.Id, StringComparison.OrdinalIgnoreCase))
            return;
        _changingAccount = true;
        try
        {
            if (Owner is not { } owner || await TryLeaveAsync(owner))
                SelectAccount(row.Account);
            else
                RefreshSidebar();
        }
        finally
        {
            _changingAccount = false;
        }
    }

    private void BindOnlineSeries()
    {
        var id = _selectedAccount?.Id ?? "";
        OnlineSeries.Bind(OnlineSeries.IsVisible && _viewModel != null ? () => _viewModel.OnlineSeriesFor(id) : null);
    }

    private void SelectAccount(Account? account)
    {
        _selectedAccount = account;
        _viewModel!.UseGlobalAccounts(WorkspaceAccounts, account);
        if (!_viewModel.IsKuaishouPlatform)
            _viewModel.EnterKuaishouPage();
        Configuration.LoadAccount(account, _viewModel.SelectedPlatform.Value);
        if (_page == "dedup")
            LoadDedupAccount();
        BindOnlineSeries();
        _settings!.Save(SelectedAccountKey, account?.Id ?? "");
        RefreshSidebar();
        RefreshHistory();
    }

    private void LoadDedupAccount() =>
        DedupConfiguration.LoadAccount(_selectedAccount?.Id, _selectedAccount?.Name);

    private async void AddAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (_accounts is null || _changingAccount || Owner is not { } owner)
            return;
        _changingAccount = true;
        try
        {
            if (!await TryLeaveAsync(owner)) return;
            var account = _accounts.Add($"快手账号{_accounts.Accounts.Count + 1}");
            AccountSearch.Text = "";
            SelectAccount(account);
            await ShowPageAsync("config");
        }
        finally
        {
            _changingAccount = false;
        }
    }

    private async void RemoveAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (_accounts is null || _selectedAccount is not { } account || _changingAccount || Owner is not { } owner)
            return;
        _changingAccount = true;
        try
        {
            if (IsRunning(account))
            {
                _viewModel!.StatusMessage = "请先停止该账号的上传任务。";
                return;
            }
            if (!await TryLeaveAsync(owner) ||
                !await ConfirmDialog.ShowAsync(owner, "移除快手账号", $"从快手上传移除「{account.Name}」？该账号将停止接收快手任务和自动上架，项目文件和其他平台的账号数据将保留。") ||
                IsRunning(account))
                return;
            account.KuaishouRemovedFromWorkspace = true;
            _accounts.Update(account);
            SelectAccount(WorkspaceAccounts.FirstOrDefault());
            await OnlineSeries.RemoveAsync(account.Id);
        }
        finally
        {
            _changingAccount = false;
        }
    }

    private bool IsRunning(Account account) =>
        _viewModel?.IsKuaishouPublishRunning(account.Id, PublishPlatform.KuaishouPersonalRevenue) == true ||
        _viewModel?.IsKuaishouPublishRunning(account.Id, PublishPlatform.KuaishouEnterpriseRevenue) == true;

    private Task OnConfigSavedAsync(string accountId, PublishPlatform platform, string path)
    {
        _viewModel?.RememberKuaishouConfigPath(accountId, platform, path);
        RefreshSidebar();
        return Task.CompletedTask;
    }

    private Task<bool> ConfirmEditionAsync(Account account, string edition) =>
        Owner is { } owner && _viewModel is { } viewModel
            ? viewModel.ConfirmKuaishouEditionChangeAsync(account, edition,
                message => ConfirmDialog.ShowAsync(owner, "修改快手分账账号类型", message, 520, 220))
            : Task.FromResult(false);

    private async Task ApplyEditionAsync(Account account, string edition)
    {
        await _viewModel!.ApplyKuaishouEditionAsync(account, edition);
        RefreshSidebar();
        _viewModel.RefreshKuaishouSidebarUploadCounts();
    }

    private void OnAccountsImported(IReadOnlyList<Account> accounts)
    {
        foreach (var account in accounts)
            account.KuaishouRemovedFromWorkspace = false;
        _accounts?.Save();
        SelectAccount(accounts.LastOrDefault() ?? WorkspaceAccounts.FirstOrDefault());
        _viewModel?.RefreshKuaishouSidebarUploadCounts();
    }

    private void OnDailyLimitReached(string accountId, string message)
    {
        RefreshSidebarQueueStatuses(accountId);
        if (_sidebarAccounts.TryGetValue(accountId, out var row))
            row.UploadBadge = GetUploadBadge(row.Account);
        _dispatch?.ReportDailyUploadLimit(accountId);
    }

    private async Task OpenAdxAsync(KuaishouAdxRequestedEventArgs request)
    {
        if (_viewModel?.GetKuaishouAdxProjectContext() is not { } context ||
            string.IsNullOrWhiteSpace(context.OriginalTitle) || string.IsNullOrWhiteSpace(context.NewTitle) ||
            _services is null || Owner is not { } owner)
        {
            if (_viewModel is not null) _viewModel.StatusMessage = "请选择包含原剧名和新剧名的快手项目。";
            return;
        }
        var dialog = new KuaishouAdxMaterialsDialog(_services.GetRequiredService<AdxAutomationService>(),
            _services.GetRequiredService<AdxBatchStore>(), _services.GetRequiredService<KuaishouAdxBatchResolver>(),
            context, request.TopCount, request.PublishLocal, _viewModel.QueueKuaishouAdxPublishAsync);
        await dialog.ShowDialog(owner);
    }

    private async Task ArchiveCheckedAsync()
    {
        var count = _viewModel?.VisibleJobs.Count(row => row.IsChecked) ?? 0;
        if (count == 0)
        {
            if (_viewModel is not null) _viewModel.StatusMessage = "请先勾选要归档的项目。";
            return;
        }
        if (Owner is not { } owner || !await ConfirmDialog.ShowAsync(owner, "确认归档",
            $"归档 {count} 个快手分账项目？归档后保留 source/workflow 目录，并删除原视频、转码视频和素材视频。", 520, 220))
            return;
        var errors = await _viewModel!.ArchiveCheckedKuaishouAsync();
        if (errors.Count > 0)
            await ConfirmDialog.ShowAsync(owner, "归档失败", string.Join(Environment.NewLine, errors), 600, 260);
    }

    public Task PrepareAsync() => EnsureInitializedAsync();

    public async Task<ManagementSeriesCollection> ReadManagementSeriesAsync(CancellationToken ct)
    {
        if (!await EnsureInitializedAsync() || _viewModel is null)
            return new([], [StartupError.Text ?? "快手工作区未就绪。"]);
        return await _viewModel.ReadKuaishouManagementSeriesAsync(ct);
    }

    public void RefreshCloudUploadLoginStates()
    {
        if (_viewModel is not { } viewModel) return;
        try
        {
            viewModel.RefreshKuaishouDispatchLogins();
        }
        catch (Exception ex)
        {
            viewModel.LogKsSettleDispatch($"无法安排快手登录核验：{ex.Message}");
        }
    }

    public async Task<TikTokPublisher.Core.Services.IKuaishouCloudConfigSection> GetCloudConfigSectionAsync()
    {
        if (!await EnsureInitializedAsync() || _services is not { } services)
            throw new InvalidOperationException("快手账号存储尚未就绪。");
        if (Owner is { } owner && !await TryLeaveAsync(owner))
            throw new OperationCanceledException();
        return new KuaishouCloudConfigTransfer(
            services.GetRequiredService<PlatformDatabase>(),
            services.GetRequiredService<KuaishouAccountAiStore>(),
            TikTokPublisher.Core.Services.VideoDedup.VideoDedupTemplateCatalog.OpenDefault(),
            services.GetRequiredService<KuaishouCredentialStore>(),
            new TikTokPublisher.Core.Services.TikTokClientSettingsRepository(),
            YunfanClientSettingsRepository.Shared,
            (id, edition, path) => _viewModel?.KsSettleLogins.Read(id, edition, path) == KuaishouDispatchLoginState.Expired);
    }

    public async Task RepairCloudAccountAsync(TikTokPublisher.Core.Services.CloudUploadRow row)
    {
        if (_disposed || Owner is not { } owner || !await TryLeaveAsync(owner)) return;
        var account = WorkspaceAccounts.SingleOrDefault(a => a.Id == row.Id && string.Equals(a.KuaishouAccountEdition, row.Edition, StringComparison.OrdinalIgnoreCase));
        if (account == null) throw new InvalidOperationException("该账号已变化，请重新检测。");
        AccountSearch.Text = "";
        SelectAccount(account);
        if (AccountList.SelectedItem is { } selected) AccountList.ScrollIntoView(selected);
        if (row.Login && _viewModel != null)
        {
            await ShowPageAsync("queue");
            await _viewModel.OpenKuaishouNativePlatformCommand.ExecuteAsync(null);
            return;
        }
        await ShowPageAsync("config");
        Configuration.ShowUploadIssue(row.Problem ?? "", row.PdfProblem);
    }

    public void RefreshCloudConfig()
    {
        if (_accounts is null || _viewModel is null || _disposed)
            return;
        var selectedId = _selectedAccount?.Id;
        _accounts.Load();
        foreach (var account in WorkspaceAccounts)
            if (KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform))
                _viewModel.KsSettleLogins.Invalidate(account.Id, WorkspaceViewModel.KsSettleEdition(platform));
        SelectAccount(WorkspaceAccounts.FirstOrDefault(account => account.Id == selectedId) ??
            WorkspaceAccounts.FirstOrDefault());
    }

    internal async Task<IServiceProvider?> GetEmbeddedPlatformServicesAsync() =>
        await EnsureInitializedAsync() ? _services : null;

    public IReadOnlyList<TikTokQueueImportTarget> GetDownloadTargets()
    {
        var configStore = _services?.GetRequiredService<AccountJsonSettingStore>();
        return WorkspaceAccounts.Select(account => CreateTarget(account, configStore))
            .OfType<TikTokQueueImportTarget>().ToArray();
    }

    public async Task ShowKuaishouReleaseDispatchAsync(Window owner)
    {
        if (!await EnsureInitializedAsync() || _viewModel is null || _settings is null)
            throw new InvalidOperationException(StartupError.Text ?? "快手工作区未就绪。");
        await new KuaishouReleaseDispatchDialog(_viewModel.UseKuaishouReleaseDispatcher(_settings)).ShowDialog(owner);
    }

    public TikTokQueueImportTarget? SelectedDownloadTarget =>
        _selectedAccount is { } account
            ? CreateTarget(account, _services?.GetRequiredService<AccountJsonSettingStore>())
            : null;

    internal static TikTokQueueImportTarget? CreateTarget(Account account, AccountJsonSettingStore? configStore)
    {
        if (!KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform))
            return null;
        var enterprise = platform == PublishPlatform.KuaishouEnterpriseRevenue;
        var directory = enterprise ? account.KuaishouEnterpriseWorkRootDirectory : account.KuaishouPersonalWorkRootDirectory;
        if (!Directory.Exists(directory) &&
            configStore?.TryLoad<KuaishouPersonalConfig>(
                account.Id, enterprise ? "kuaishou.enterprise.config" : "kuaishou.personal.config", out var config) == true &&
            Directory.Exists(config?.LastWorkspace))
            directory = config!.LastWorkspace;
        if (!Directory.Exists(directory))
            directory = account.WorkRootDirectory;
        return Directory.Exists(directory)
            ? new TikTokQueueImportTarget(account.Id, KuaishouAccountConfig.DisplayName(account, configStore), Path.GetFullPath(directory),
                DramaQueuePlatforms.Kuaishou, "快手")
            : null;
    }

    public async Task ImportDownloadedProjectsAsync(TikTokQueueImportRequest request)
    {
        if (!await EnsureInitializedAsync())
            throw new InvalidOperationException(StartupError.Text ?? "快手工作区未就绪。");
        var reported = false;
        var added = await _viewModel!.ImportDownloadedProjectsAsync(request with
        {
            ReportOutcome = (count, message) =>
            {
                reported = true;
                request.ReportOutcome?.Invoke(count, message);
            },
        });
        if (added == 0 && !reported)
            throw new InvalidOperationException(_viewModel.StatusMessage);
    }

    public async Task StopForExitAsync()
    {
        _disposed = true;
        await Task.WhenAll(_dispatch?.StopAsync() ?? Task.CompletedTask,
            _viewModel?.ShutdownAsync() ?? Task.CompletedTask);
        if (_initialization is not null)
            await _initialization;
    }

    public void Dispose()
    {
        _disposed = true;
        ReleaseRuntime();
    }

    private void ReleaseRuntime()
    {
        _queueStatusTimer.Stop();
        OnlineSeries.ReleaseCache();
        Configuration.LoginHost = null;
        if (_dispatch is not null)
        {
            _dispatch.Stop();
            _dispatch = null;
        }
        if (_viewModel is not null)
        {
            _viewModel.KsSettleLogins.AvatarAvailable -= OnAvatarAvailable;
            _viewModel.KsSettleLogins.Invalidated -= OnSidebarLoginInvalidated;
            _viewModel.ScanChanged -= OnScanChanged;
            _viewModel.ScanSaved -= OnScanSaved;
            _viewModel.KsSettleLoginRefresh.Updated -= OnSidebarProbeCompleted;
            _viewModel.KuaishouDailyUploadLimitReached -= OnDailyLimitReached;
            _viewModel.KuaishouTodayUploadCountsChanged -= RefreshSidebarUploadCounts;
            _viewModel.KuaishouOnlineChanged -= OnlineSeries.Invalidate;
            _viewModel.KuaishouAccountRunChanged -= OnSidebarQueueChanged;
            _viewModel.Shutdown();
            _viewModel = null;
        }
        _avatarLifetime?.Cancel();
        _avatarLifetime?.Dispose();
        _avatarLifetime = null;
        _avatarCache = null;
        foreach (var row in _sidebarAccounts.Values) row.Avatar = null;
        foreach (var image in _avatars.Values) image.Dispose();
        _avatars.Clear();
        _avatarReads.Clear();
        _services?.Dispose();
        _services = null;
        _lease?.Dispose();
        _lease = null;
    }

    private sealed class SidebarAccount(Account account) : ObservableObject
    {
        private int _sequenceNumber;
        private string _name = account.Name;
        private string _summary = "";
        private KuaishouUploadCountBadge _uploadBadge = KuaishouUploadCountBadge.Unknown;
        private KuaishouAccountQueueStatus _queueStatus;
        private KuaishouLoginIcon _loginIcon = KuaishouLoginIcon.Unknown;
        private string _loginStatusText = "快手登录态尚未核验";
        public Account Account { get; private set; } = account;
        public int SequenceNumber
        {
            get => _sequenceNumber;
            set => SetProperty(ref _sequenceNumber, value);
        }
        public string Name => _name;
        public string Initial => string.IsNullOrWhiteSpace(Name) ? "快" : System.Globalization.StringInfo.GetNextTextElement(Name.Trim());
        private Bitmap? _avatar;
        public Bitmap? Avatar
        {
            get => _avatar;
            set => SetProperty(ref _avatar, value);
        }
        public string UserId { get; set; } = "";
        private KuaishouUidBadge _uidBadge = KuaishouUidBadge.Empty;
        public KuaishouUidBadge UidBadge
        {
            get => _uidBadge;
            set => SetProperty(ref _uidBadge, value);
        }
        public string Summary => _summary;
        public KuaishouLoginIcon LoginIcon => _loginIcon;
        public string LoginStatusText => _loginStatusText;

        public void UpdateLoginStatus(KuaishouDispatchLoginCache.Snapshot? snapshot, string? detail = null,
            DateTimeOffset? nextCheck = null, string? renewal = null)
        {
            var (icon, text) = KuaishouLoginIcon.Resolve(snapshot?.State, snapshot?.File.Exists,
                snapshot?.Failures ?? 0, detail);
            text = $"{Name} · {Summary}\n{text}";
            if (renewal is not null)
                text += $"\n{renewal}";
            if (snapshot?.ConfirmedAt is { } confirmed)
                text += $"\n最近确认 {confirmed.ToLocalTime():MM-dd HH:mm:ss}";
            if (snapshot is { Uncertain: true, CheckedAt: { } checkedAt })
                text += $"\n{checkedAt.ToLocalTime():HH:mm:ss} 本次核验超时或暂不可用";
            if (nextCheck is { } next && snapshot?.File.Exists != false)
                text += $"\n预计下次检测 {next.ToLocalTime():HH:mm:ss}";
            SetProperty(ref _loginIcon, icon, nameof(LoginIcon));
            SetProperty(ref _loginStatusText, text, nameof(LoginStatusText));
        }

        public void UpdateAccount(Account value, string name, string summary)
        {
            Account = value;
            if (SetProperty(ref _name, name, nameof(Name))) OnPropertyChanged(nameof(Initial));
            SetProperty(ref _summary, summary, nameof(Summary));
        }

        public KuaishouUploadCountBadge UploadBadge
        {
            get => _uploadBadge;
            set => SetProperty(ref _uploadBadge, value);
        }

        public KuaishouAccountQueueStatus QueueStatus
        {
            set
            {
                if (!SetProperty(ref _queueStatus, value))
                    return;
                OnPropertyChanged(nameof(HasQueueStatus));
                OnPropertyChanged(nameof(QueueStatusText));
            }
        }

        public bool HasQueueStatus => _queueStatus.IsVisible;
        public string QueueStatusText => _queueStatus.Text;
    }
}
