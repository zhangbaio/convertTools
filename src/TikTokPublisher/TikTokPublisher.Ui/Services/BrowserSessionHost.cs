using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Controls;
using TikTokPublisher.Ui.Services.TikTok;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Services;

public sealed record EmbeddedAuthSavedEventArgs(
    AccountItemViewModel Account,
    EmbeddedAuthSaveResult Result);

/// <summary>管理各账号独立的 WebView2 会话及空闲缓存。</summary>
public sealed class BrowserSessionHost
{
    private const int LoginAutofillMaxAttempts = 6;
    private const int RetainedHostCount = 3;
    private static readonly TimeSpan RecycleIdleAge = TimeSpan.FromMinutes(2);
    private DispatcherTimer? _recycleTimer;

    public Func<string, bool>? IsAccountInUse { get; set; }

    private readonly ConcurrentDictionary<string, WebView2Host> _hosts = new();
    private readonly Dictionary<string, LoginAutofillState> _autofillStates = new();
    private readonly Dictionary<string, bool> _wasOnLoginPage = new();
    private LedgerBrowserOpen? _ledgerOpen;
    private readonly int[] _autofillDelaysMs = [1200, 2200, 3500, 5000, 6500, 8000];
    private Panel? _container;
    private TextBlock? _emptyHint;
    private Control? _runtimeMissingHint;

    public void Attach(Panel container, TextBlock? emptyHint = null)
    {
        _container = container;
        _emptyHint = emptyHint;
    }

    public void SetEmptyHint(TextBlock? emptyHint) => _emptyHint = emptyHint;

    public void SetRuntimeMissingHint(Control? hint) => _runtimeMissingHint = hint;

    public IReadOnlyDictionary<string, WebView2Host> Hosts => _hosts;

    public event Action<EmbeddedAuthSavedEventArgs>? AuthSaved;
    public event Action<string>? AuthStatusChanged;
    public event Action<string>? AuthSaveFailed;

    private readonly Dictionary<string, string> _proxyFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private bool _presentationVisible = true;
    private string? _activeAccountId;

    public event Action? PresentationLayoutChanged;

    /// <summary>非浏览器页时隐藏 WebView2 展示（保持会话与 CDP），避免原生 HWND 叠在队列页上。</summary>
    public void SetPresentationVisible(bool visible)
    {
        _presentationVisible = visible;
        foreach (var entry in _hosts)
        {
            var host = entry.Value;
            host.IsVisible = true;
            ApplyHostVisibility(
                host,
                visible && string.Equals(entry.Key, _activeAccountId, StringComparison.Ordinal));
        }

        if (_emptyHint is not null)
            _emptyHint.IsVisible = visible && _hosts.Count == 0;
    }

    private static bool ApplyHostVisibility(WebView2Host host, bool rendered)
    {
        // 禁止把原生控件从视觉树移除再添加（会销毁 WebView2 宿主 HWND，
        // 导致后续 CoreWebView2Controller COM 调用挂死 UI 线程）。
        // 同一时刻仅一个 host 以非零 bounds 渲染，无需调整 Z 序。
        // 状态未变时不要再写宽高和边距，否则切账号会让每个 WebView 都重新布局。
        if (!host.TryBeginPresentation(rendered))
            return false;

        if (rendered)
        {
            host.Width = double.NaN;
            host.Height = double.NaN;
            host.Margin = new Avalonia.Thickness(0);
            host.HorizontalAlignment = HorizontalAlignment.Stretch;
            host.VerticalAlignment = VerticalAlignment.Stretch;
            host.ZIndex = 10;
            host.IsVisible = true;
            host.SetRenderedVisible(true);
            Dispatcher.UIThread.Post(host.RefreshBounds, DispatcherPriority.Render);
            Dispatcher.UIThread.Post(host.RefreshBounds, DispatcherPriority.Background);
        }
        else
        {
            host.SetRenderedVisible(false);
            host.Width = 1;
            host.Height = 1;
            host.Margin = new Avalonia.Thickness(-4096, -4096, 0, 0);
            host.HorizontalAlignment = HorizontalAlignment.Left;
            host.VerticalAlignment = VerticalAlignment.Top;
            host.ZIndex = 0;
        }

        return true;
    }

    private void OnHostRuntimeMissing(AccountItemViewModel account, WebView2Host host)
    {
        Dispatcher.UIThread.Post(() =>
        {
            AuthStatusChanged?.Invoke(
                "未检测到 WebView2 运行时，内置浏览器无法显示，请在页面中点「下载并安装 WebView2 运行时」后重试。");

            if (_presentationVisible && string.Equals(_activeAccountId, account.Id, StringComparison.Ordinal))
                ShowRuntimeMissingOverlay(host);
        });
    }

    private void ShowRuntimeMissingOverlay(WebView2Host host)
    {
        // 运行时缺失时原生宿主 HWND 是一块黑色空窗，移出可视区避免遮挡上方的 Avalonia 覆盖层。
        ApplyHostVisibility(host, rendered: false);
        if (_emptyHint is not null)
            _emptyHint.IsVisible = false;
        if (_runtimeMissingHint is not null)
            _runtimeMissingHint.IsVisible = true;
    }

    private void HideRuntimeMissingOverlay()
    {
        if (_runtimeMissingHint is not null)
            _runtimeMissingHint.IsVisible = false;
    }

    private async Task OnHostReadyAsync(AccountItemViewModel account, WebView2Host host)
    {
        if (host.ImportSavedAuthOnReady)
            await ImportAuthStateCoreAsync(account, host, navigateHome: false).ConfigureAwait(true);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_hosts.TryGetValue(account.Id, out var current) || !ReferenceEquals(current, host))
                return;

            if (!_presentationVisible ||
                !string.Equals(_activeAccountId, account.Id, StringComparison.Ordinal))
            {
                ApplyHostVisibility(host, rendered: false);
                return;
            }

            // 活动账号成功就绪，隐藏可能残留的运行时缺失覆盖层。
            HideRuntimeMissingOverlay();
            ApplyHostVisibility(host, rendered: true);
            PresentationLayoutChanged?.Invoke();
        }, DispatcherPriority.Loaded);
    }

    public async Task SyncExternalAuthAsync(AccountItemViewModel account, bool notifyStatus = true)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => SyncExternalAuthAsync(account, notifyStatus)).ConfigureAwait(false);
            return;
        }

        if (!_hosts.TryGetValue(account.Id, out var host))
            return;

        host.ImportSavedAuthOnReady = true;
        if (!host.IsEngineReady)
        {
            host.Navigate(EmbeddedBrowserLoginHelper.ResolveHomeUrl(account.Model));
            return;
        }

        await ImportAuthStateCoreAsync(account, host, notifyStatus).ConfigureAwait(true);
    }

    private async Task ImportAuthStateCoreAsync(
        AccountItemViewModel account, WebView2Host host, bool notifyStatus = true, bool navigateHome = true)
    {
        var authPath = EmbeddedBrowserLoginHelper.ResolveAuthPath(account.Model);
        if (!File.Exists(authPath))
            return;

        using var lease = host.AcquireAutomation();
        try
        {
            var cookieCount = await host.ImportStorageStateAsync(authPath).ConfigureAwait(true);
            if (cookieCount <= 0 || !_hosts.TryGetValue(account.Id, out var current) || !ReferenceEquals(current, host))
                return;

            _autofillStates.Remove(account.Id);
            _wasOnLoginPage.Remove(account.Id);
            if (navigateHome)
                host.Navigate(EmbeddedBrowserLoginHelper.ResolveHomeUrl(account.Model));
            if (notifyStatus)
                AuthStatusChanged?.Invoke($"已同步外部浏览器授权到内置浏览器（{cookieCount} 个 Cookie）");
        }
        catch (Exception ex)
        {
            if (notifyStatus)
                AuthStatusChanged?.Invoke($"同步外部浏览器授权失败：{ex.Message}");
        }
    }

    public void RefreshPresentationBounds()
    {
        foreach (var host in _hosts.Values)
            host.RefreshBounds();
    }

    public void NotifyPresentationParentMoved()
    {
        foreach (var host in _hosts.Values)
            host.NotifyParentMoved();
    }

    public void ShowAccount(AccountItemViewModel? account, bool createIfMissing = true)
    {
        if (_container is null) return;

        _activeAccountId = account?.Id;
        var presentationChanged = false;

        foreach (var entry in _hosts)
        {
            var isTarget = account is not null
                           && string.Equals(entry.Key, account.Id, StringComparison.Ordinal);
            if (!isTarget || !_presentationVisible)
                presentationChanged |= ApplyHostVisibility(entry.Value, rendered: false);
        }

        if (account is null)
        {
            HideRuntimeMissingOverlay();
            if (_emptyHint is not null)
                _emptyHint.IsVisible = _presentationVisible && _hosts.Count == 0;
            return;
        }

        if (_hosts.TryGetValue(account.Id, out var existing))
        {
            existing.MarkUsed();
            if (_presentationVisible)
            {
                // 该账号的内置浏览器因缺少运行时初始化失败：显示安装引导覆盖层，不渲染黑色宿主。
                if (existing.IsRuntimeMissing)
                {
                    ShowRuntimeMissingOverlay(existing);
                    PresentationLayoutChanged?.Invoke();
                    return;
                }

                HideRuntimeMissingOverlay();
                presentationChanged |= ApplyHostVisibility(existing, rendered: true);
                if (_emptyHint is not null)
                    _emptyHint.IsVisible = false;

                if (!string.IsNullOrWhiteSpace(existing.LastInitError))
                {
                    AuthStatusChanged?.Invoke(
                        $"内置浏览器初始化异常：{existing.LastInitError}，请点「重新登录」或「刷新」");
                }
                else if (existing.IsEngineReady &&
                         EmbeddedBrowserLoginHelper.IsLoginUrl(existing.CurrentUrl))
                {
                    // 地址还是空的说明首页导航尚未落地，不要再 Navigate 一次把加载打断。
                    // 已经请求过首页却仍停在登录页时，重复跳转只会让切账号越来越卡。
                    var home = EmbeddedBrowserLoginHelper.ResolveHomeUrl(account.Model);
                    if (!string.Equals(existing.LastRequestedUrl, home, StringComparison.OrdinalIgnoreCase))
                        existing.Navigate(home);
                }
            }

            if (presentationChanged)
                PresentationLayoutChanged?.Invoke();
            return;
        }

        if (!createIfMissing)
        {
            if (_emptyHint is not null)
                _emptyHint.IsVisible = _presentationVisible;
            return;
        }

        var target = GetOrCreateHost(account);
        if (_presentationVisible)
        {
            HideRuntimeMissingOverlay();
            ApplyHostVisibility(target, rendered: true);
            if (_emptyHint is not null)
                _emptyHint.IsVisible = false;
        }

        PresentationLayoutChanged?.Invoke();
    }

    public void BeginLogin(AccountItemViewModel account, bool forceRelogin = false)
    {
        account.Status = AccountStatus.LoggingIn;
        account.Model.TiktokLoginBrowserMode = "embedded";

        if (forceRelogin)
        {
            _autofillStates.Remove(account.Id);
            _wasOnLoginPage.Remove(account.Id);
        }

        var email = account.Model.ResolveTikTokAccountName();
        var pwd = account.Model.TiktokLoginPassword ?? "";
        if (!string.IsNullOrEmpty(email) || !string.IsNullOrEmpty(pwd))
        {
            _autofillStates[account.Id] = new LoginAutofillState(email, pwd, 0);
        }

        var host = GetOrCreateHost(account, out _, importSavedAuth: !forceRelogin);
        ShowAccount(account);
        _wasOnLoginPage[account.Id] = true;
        host.Navigate(MainViewModel.TikTokLoginUrl);
        AuthStatusChanged?.Invoke("请在下方浏览器完成 TikTok 登录");
    }

    public async Task<EmbeddedAuthSaveResult> BeginLoginAndWaitForAuthAsync(
        AccountItemViewModel account,
        bool forceRelogin,
        TimeSpan timeout,
        CancellationToken ct,
        Action<string>? log = null)
    {
        if (forceRelogin)
        {
            var warning = await ResetAccountAsync(account, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(warning))
                log?.Invoke($"内置浏览器清理旧会话提示：{warning}");
        }

        var authPath = EmbeddedBrowserLoginHelper.ResolveAuthPath(account.Model);
        var saved = new TaskCompletionSource<EmbeddedAuthSaveResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnAuthSaved(EmbeddedAuthSavedEventArgs args)
        {
            if (string.Equals(args.Account.Id, account.Id, StringComparison.Ordinal))
                saved.TrySetResult(args.Result);
        }

        AuthSaved += OnAuthSaved;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => BeginLogin(account, forceRelogin))
                .GetTask()
                .ConfigureAwait(false);

            log?.Invoke($"已打开账号「{account.DisplayName}」的内置浏览器自动登录，等待授权文件生成...");
            return await WaitForAuthSavedOrExportAsync(
                    account,
                    authPath,
                    saved.Task,
                    timeout,
                    log,
                    ct)
                .ConfigureAwait(false);
        }
        finally
        {
            AuthSaved -= OnAuthSaved;
        }
    }

    private async Task<EmbeddedAuthSaveResult> WaitForAuthSavedOrExportAsync(
        AccountItemViewModel account,
        string authPath,
        Task<EmbeddedAuthSaveResult> savedTask,
        TimeSpan timeout,
        Action<string>? log,
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var pollInterval = TimeSpan.FromSeconds(1);
        var lastExportProbe = DateTimeOffset.MinValue;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (savedTask.IsCompleted)
                return await savedTask.ConfigureAwait(false);

            if (TryReadExistingAuthFile(authPath) is { } existing)
                return existing;

            var now = DateTimeOffset.UtcNow;
            if (now >= deadline)
                break;

            var remaining = deadline - now;
            var delay = remaining < pollInterval ? remaining : pollInterval;
            if (delay > TimeSpan.Zero)
            {
                var completed = await Task.WhenAny(savedTask, Task.Delay(delay, ct)).ConfigureAwait(false);
                if (completed == savedTask)
                    return await savedTask.ConfigureAwait(false);
            }

            if (DateTimeOffset.UtcNow - lastExportProbe < TimeSpan.FromSeconds(2))
                continue;

            lastExportProbe = DateTimeOffset.UtcNow;
            if (await TryExportAuthFromLoggedInBrowserAsync(account, log, ct).ConfigureAwait(false) &&
                savedTask.IsCompleted)
            {
                return await savedTask.ConfigureAwait(false);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (TryReadExistingAuthFile(authPath) is { } finalExisting)
            return finalExisting;

        throw new TimeoutException("内置浏览器自动登录超时，请在「浏览器」页确认是否需要验证码或人工处理。");
    }

    private static EmbeddedAuthSaveResult? TryReadExistingAuthFile(string authPath)
    {
        if (!File.Exists(authPath))
            return null;

        var savedAt = File.GetLastWriteTime(authPath).ToString("yyyy-MM-ddTHH:mm:ss");
        return new EmbeddedAuthSaveResult(authPath, 0, 0, savedAt);
    }

    public async Task<bool> TryExportAuthFromLoggedInBrowserAsync(
        AccountItemViewModel account,
        Action<string>? log,
        CancellationToken ct)
    {
        var host = TryGetHost(account.Id);
        if (host is null)
            return false;

        var snapshot = await ReadHostSnapshotOnUiThreadAsync(host).ConfigureAwait(false);
        if (!snapshot.IsEngineReady ||
            string.IsNullOrWhiteSpace(snapshot.CurrentUrl) ||
            EmbeddedBrowserLoginHelper.IsLoginUrl(snapshot.CurrentUrl) ||
            !IsTikTokPage(snapshot.CurrentUrl))
        {
            return false;
        }

        var result = await SaveAuthOnUiThreadAsync(
                account,
                auto: true,
                notifyFailure: false,
                ct)
            .ConfigureAwait(false);

        if (result is not null)
        {
            log?.Invoke($"检测到账号「{account.DisplayName}」已登录，授权文件已自动保存：{result.AuthPath}");
            return true;
        }

        return false;
    }

    private static bool IsTikTokPage(string? url)
    {
        var text = (url ?? "").Trim();
        return text.Contains("tiktokdramacenter.com", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("tiktok.com", StringComparison.OrdinalIgnoreCase);
    }

    public WebView2Host GetOrCreateHost(AccountItemViewModel account) =>
        GetOrCreateHost(account, out _);

    public WebView2Host GetOrCreateHost(AccountItemViewModel account, out bool created, bool importSavedAuth = true)
    {
        created = false;
        if (_hosts.TryGetValue(account.Id, out var existing))
        {
            SyncProxySettings(existing, account.Model);
            if (_hosts.TryGetValue(account.Id, out existing))
            {
                existing.MarkUsed();
                return existing;
            }
        }

        if (_container is null)
            throw new InvalidOperationException("BrowserSessionHost 尚未 Attach 到容器。");

        created = true;
        var host = new WebView2Host
        {
            UserDataFolder = account.Model.ProfileDir,
            ImportSavedAuthOnReady = importSavedAuth,
            RemoteDebuggingPort = AccountBrowserPortAllocator.Allocate(account.Id),
            IsVisible = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
        };
        ApplyProxySettings(host, account.Model);

        host.PrepareSessionAsync = () => OnHostReadyAsync(account, host);
        host.NavigationCompleted += url => _ = OnNavigationCompletedAsync(account, url);
        host.ProcessFailed += message => OnHostProcessFailed(account, message);
        host.RuntimeMissing += () => OnHostRuntimeMissing(account, host);
        _hosts[account.Id] = host;
        if (_hosts.Count > RetainedHostCount)
        {
            if (_recycleTimer is null)
            {
                _recycleTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromSeconds(15)
                };
                _recycleTimer.Tick += (_, _) => RecycleIdleHosts();
            }

            _recycleTimer.Start();
        }
        _container.Children.Add(host);
        ApplyHostVisibility(
            host,
            rendered: _presentationVisible && string.Equals(_activeAccountId, account.Id, StringComparison.Ordinal));
        host.Navigate(EmbeddedBrowserLoginHelper.ResolveHomeUrl(account.Model));
        return host;
    }

    private void OnHostProcessFailed(AccountItemViewModel account, string message)
    {
        Dispatcher.UIThread.Post(() =>
            AuthStatusChanged?.Invoke($"账号「{account.DisplayName}」内置浏览器已断开：{message}"));
    }

    public void InvalidateHostIfNetworkChanged(TikTokAccountProfile account)
    {
        if (!_hosts.TryGetValue(account.Id, out var host))
            return;

        var fingerprint = TikTokProxyHelper.BuildFingerprint(account);
        if (string.Equals(_proxyFingerprints.GetValueOrDefault(account.Id), fingerprint, StringComparison.Ordinal))
            return;

        RemoveHostCore(account.Id);
    }

    public async Task<WebView2Host> RecreateHostAsync(
        AccountItemViewModel account,
        CancellationToken ct = default,
        Action<string>? log = null,
        string? navigateUrl = null)
    {
        var host = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RemoveHostCore(account.Id);
            var created = GetOrCreateHost(account);
            if (!string.IsNullOrWhiteSpace(navigateUrl))
                created.Navigate(navigateUrl);
            if (_presentationVisible && string.Equals(_activeAccountId, account.Id, StringComparison.Ordinal))
                ApplyHostVisibility(created, rendered: true);
            return created;
        }).GetTask().ConfigureAwait(false);

        log?.Invoke($"已重建账号「{account.DisplayName}」内置浏览器会话");
        await Task.Delay(500, ct).ConfigureAwait(false);
        return host;
    }

    private void RecycleIdleHosts()
    {
        var now = Environment.TickCount64;
        var candidates = _hosts.OrderBy(entry => entry.Value.LastUsedAt).ToArray();
        foreach (var (accountId, host) in candidates)
        {
            if (_hosts.Count <= RetainedHostCount)
                break;

            if (now - host.LastUsedAt < RecycleIdleAge.TotalMilliseconds
                || !host.CanRecycle
                || _autofillStates.ContainsKey(accountId)
                || EmbeddedBrowserLoginHelper.IsLoginUrl(host.CurrentUrl)
                || IsAccountInUse?.Invoke(accountId) == true)
                continue;

            RemoveHostCore(accountId);
            _wasOnLoginPage.Remove(accountId);
        }

        if (_hosts.Count <= RetainedHostCount)
            _recycleTimer?.Stop();
    }

    private void RemoveHostCore(string accountId)
    {
        if (_hosts.TryRemove(accountId, out var existing))
        {
            existing.CloseBrowser();
            _container?.Children.Remove(existing);
        }

        AccountBrowserPortAllocator.Release(accountId);
        _proxyFingerprints.Remove(accountId);
    }

    public void CloseAll()
    {
        _recycleTimer?.Stop();
        foreach (var host in _hosts.Values.ToArray())
        {
            host.CloseBrowser();
            _container?.Children.Remove(host);
        }
        _hosts.Clear();
        _proxyFingerprints.Clear();
    }

    private void ApplyProxySettings(WebView2Host host, TikTokAccountProfile account)
    {
        var proxy = TikTokProxyHelper.BuildFromAccount(account);
        if (proxy is null)
        {
            host.ProxyServer = "";
            host.ProxyUsername = "";
            host.ProxyPassword = "";
            _proxyFingerprints[account.Id] = "direct";
            return;
        }

        host.ProxyServer = proxy.Server;
        host.ProxyUsername = proxy.Username;
        host.ProxyPassword = proxy.Password;
        _proxyFingerprints[account.Id] = TikTokProxyHelper.BuildFingerprint(account);
    }

    private void SyncProxySettings(WebView2Host host, TikTokAccountProfile account)
    {
        var fingerprint = TikTokProxyHelper.BuildFingerprint(account);
        if (string.Equals(_proxyFingerprints.GetValueOrDefault(account.Id), fingerprint, StringComparison.Ordinal))
            return;

        // WebView2 代理在环境创建后不可热更新，需重建会话。
        InvalidateHostIfNetworkChanged(account);
    }

    public WebView2Host? TryGetHost(string accountId)
    {
        var host = _hosts.GetValueOrDefault(accountId);
        host?.MarkUsed();
        return host;
    }

    public async Task<string> ResetAccountAsync(AccountItemViewModel account, CancellationToken ct = default, bool preserveSavedAuth = false)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => ResetAccountAsync(account, ct, preserveSavedAuth))
                .ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (_hosts.TryRemove(account.Id, out var existing))
        {
            existing.CloseBrowser();
            _container?.Children.Remove(existing);
            await Task.Delay(250, ct).ConfigureAwait(true);
        }

        AccountBrowserPortAllocator.Release(account.Id);
        _proxyFingerprints.Remove(account.Id);

        _autofillStates.Remove(account.Id);
        _wasOnLoginPage.Remove(account.Id);
        if (!preserveSavedAuth)
            AccountLoginStatusHelper.DeleteAuthState(account.Model);

        var profileDir = account.Model.ProfileDir;
        // The authorization file and account materials can share WebView2's user data folder.
        var browserDir = preserveSavedAuth ? Path.Combine(profileDir, "EBWebView") : profileDir;
        if (preserveSavedAuth && Path.GetFullPath(EmbeddedBrowserLoginHelper.ResolveAuthPath(account.Model))
            .StartsWith(Path.GetFullPath(browserDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "授权文件位于浏览器数据目录中，已跳过目录清理";

        var warning = await Task.Run(() => TryDeleteProfileDirectoryAsync(browserDir, ct), ct).ConfigureAwait(true);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(account.Model.ProfileDir);
        account.Status = AccountStatus.Offline;
        return warning;
    }

    public async Task<bool> EnsureReadyAsync(TikTokAccountProfile account, CancellationToken ct)
    {
        if (OperatingSystem.IsMacOS()) return false;
        var host = TryGetHost(account.Id);
        if (host is null) return false;

        for (var attempt = 0; attempt < 240; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var endpoint = await ReadCdpEndpointOnUiThreadAsync(host).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(endpoint)
                && await IsHostCdpUsableAsync(host, endpoint, ct).ConfigureAwait(false))
                return true;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>为剧集上传准备内置浏览器：创建会话、等待 CDP、校验登录态（默认不切前台）。</summary>
    public async Task<EmbeddedPublishPrepareResult> PrepareForPublishAsync(
        AccountItemViewModel account,
        bool bringToFront = false,
        CancellationToken ct = default,
        Action<string>? log = null)
    {
        if (OperatingSystem.IsMacOS())
            return new EmbeddedPublishPrepareResult(false, null, "macOS 暂不支持内置浏览器上传，请在账号设置中选择外部浏览器。");
        account.Model.TiktokLoginBrowserMode = "embedded";
        if (bringToFront)
            ShowAccount(account);

        var host = TryGetHost(account.Id) ?? GetOrCreateHost(account);
        var recreated = false;

        for (var attempt = 0; attempt < 240; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await ReadHostSnapshotOnUiThreadAsync(host).ConfigureAwait(false);
            var initError = await ReadInitErrorOnUiThreadAsync(host).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(snapshot.ProcessFailure))
            {
                if (!recreated)
                {
                    log?.Invoke($"内置浏览器会话异常，正在重建：{snapshot.ProcessFailure}");
                    host = await RecreateHostAsync(account, ct, log, TikTokUrls.DefaultSeriesListUrl)
                        .ConfigureAwait(false);
                    recreated = true;
                    continue;
                }

                return new EmbeddedPublishPrepareResult(
                    false,
                    null,
                    $"内置浏览器会话异常：{snapshot.ProcessFailure}，自动重建后仍未恢复，请在「浏览器」页刷新或重新登录。");
            }

            if (!string.IsNullOrWhiteSpace(initError) && !snapshot.IsEngineReady && attempt >= 3)
            {
                return new EmbeddedPublishPrepareResult(
                    false,
                    null,
                    $"内置浏览器初始化失败：{initError}（详见 %TEMP%\\webview2-host.log）");
            }

            if (!string.IsNullOrEmpty(snapshot.CdpEndpoint)
                && await IsHostCdpUsableAsync(host, snapshot.CdpEndpoint, ct).ConfigureAwait(false))
            {
                // 不写回 account.TiktokExternalBrowserCdpEndpoint：那是用户为“外部浏览器”配置的端点，
                // 内置浏览器的运行时端点通过返回值与 IEmbeddedBrowser.CdpEndpoint 传递即可，写回会污染外部模式配置。
                if (EmbeddedBrowserLoginHelper.IsLoginUrl(snapshot.CurrentUrl))
                {
                    return new EmbeddedPublishPrepareResult(
                        false,
                        snapshot.CdpEndpoint,
                        "账号未登录，请在内置浏览器完成 TikTok 登录后重试");
                }

                return new EmbeddedPublishPrepareResult(true, snapshot.CdpEndpoint, "");
            }

            if (!string.IsNullOrWhiteSpace(snapshot.CdpEndpoint) && attempt == 20 && !recreated)
            {
                log?.Invoke("内置浏览器 CDP 探测不可用，正在重建浏览器会话后重试。");
                host = await RecreateHostAsync(account, ct, log, TikTokUrls.DefaultSeriesListUrl)
                    .ConfigureAwait(false);
                recreated = true;
                continue;
            }

            if (attempt == 0)
                log?.Invoke("正在初始化内置浏览器会话…");
            else if (attempt % 10 == 0)
                log?.Invoke($"等待内置浏览器 CDP 就绪…（{attempt / 2} 秒）");

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        var lastError = await ReadInitErrorOnUiThreadAsync(host).ConfigureAwait(false);
        var suffix = string.IsNullOrWhiteSpace(lastError) ? "" : $" 初始化错误：{lastError}";
        return new EmbeddedPublishPrepareResult(
            false,
            null,
            $"内置浏览器 CDP 未就绪（已等待约 120 秒），请打开「浏览器」页完成登录并等待页面加载完成。{suffix}");
    }

    private static Task<string?> ReadInitErrorOnUiThreadAsync(WebView2Host host) =>
        Dispatcher.UIThread.InvokeAsync(() => host.LastInitError).GetTask();

    private static Task<string?> ReadCdpEndpointOnUiThreadAsync(WebView2Host host) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.MarkUsed();
            return host.CdpEndpoint;
        }).GetTask();

    private static Task<HostSnapshot> ReadHostSnapshotOnUiThreadAsync(WebView2Host host) =>
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            host.MarkUsed();
            return new HostSnapshot(host.CdpEndpoint, host.CurrentUrl, host.IsEngineReady, host.LastProcessFailure);
        }).GetTask();

    private sealed record HostSnapshot(string? CdpEndpoint, string? CurrentUrl, bool IsEngineReady, string? ProcessFailure);

    private static async Task<bool> IsHostCdpUsableAsync(WebView2Host host, string? endpoint, CancellationToken ct)
    {
        var snapshot = await ReadHostSnapshotOnUiThreadAsync(host).ConfigureAwait(false);
        if (!snapshot.IsEngineReady || !string.IsNullOrWhiteSpace(snapshot.ProcessFailure) || string.IsNullOrEmpty(endpoint))
            return false;

        return await EmbeddedBrowserCdpProbe.IsReachableAsync(endpoint, ct).ConfigureAwait(false);
    }

    public Task<EmbeddedPublishPrepareResult> PrepareForPublishAsync(
        TikTokAccountProfile account,
        Func<TikTokAccountProfile, AccountItemViewModel?> resolveAccountVm,
        bool bringToFront = false,
        CancellationToken ct = default)
    {
        var accountVm = resolveAccountVm(account);
        if (accountVm is null)
        {
            return Task.FromResult(new EmbeddedPublishPrepareResult(
                false,
                null,
                $"未找到账号视图：{account.DisplayName}"));
        }

        return PrepareForPublishAsync(accountVm, bringToFront, ct);
    }

    public async Task SaveAuthAsync(AccountItemViewModel account, bool auto = false)
    {
        await SaveAuthCoreAsync(account, auto, notifyFailure: true).ConfigureAwait(true);
    }

    private async Task<EmbeddedAuthSaveResult?> SaveAuthOnUiThreadAsync(
        AccountItemViewModel account,
        bool auto,
        bool notifyFailure,
        CancellationToken ct)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return await SaveAuthCoreAsync(account, auto, notifyFailure).ConfigureAwait(true);

        var tcs = new TaskCompletionSource<EmbeddedAuthSaveResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() => tcs.TrySetCanceled(ct));
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var result = await SaveAuthCoreAsync(account, auto, notifyFailure).ConfigureAwait(true);
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task<EmbeddedAuthSaveResult?> SaveAuthCoreAsync(
        AccountItemViewModel account,
        bool auto,
        bool notifyFailure)
    {
        var host = TryGetHost(account.Id);
        if (host is null)
        {
            if (notifyFailure)
                AuthSaveFailed?.Invoke("内置浏览器尚未打开账号页面。");
            return null;
        }

        var currentUrl = host.CurrentUrl ?? "";
        if (EmbeddedBrowserLoginHelper.IsLoginUrl(currentUrl))
        {
            if (notifyFailure)
                AuthSaveFailed?.Invoke("当前仍在登录页，请登录成功后再保存授权。");
            return null;
        }

        using var lease = host.AcquireAutomation();
        if (notifyFailure)
            AuthStatusChanged?.Invoke(auto ? "检测到登录成功，正在保存授权..." : "正在读取授权...");
        try
        {
            var cookies = await host.GetCookiesAsync().ConfigureAwait(true);
            var rawLocalStorage = await host.ExecuteScriptAsync(EmbeddedBrowserScripts.LocalStorageExport).ConfigureAwait(true);
            var localStorageText = UnwrapScriptResult(rawLocalStorage);
            var localStorageByOrigin = EmbeddedAuthExportService.ParseLocalStorageExport(localStorageText);
            var result = EmbeddedAuthExportService.SaveAuthState(account.Model, cookies, localStorageByOrigin);
            account.Status = AccountStatus.Online;
            account.RefreshFromModel();
            _wasOnLoginPage[account.Id] = false;
            _autofillStates.Remove(account.Id);
            AuthSaved?.Invoke(new EmbeddedAuthSavedEventArgs(account, result));
            AuthStatusChanged?.Invoke($"授权已保存（{result.CookieCount} 个 Cookie）");
            return result;
        }
        catch (Exception ex)
        {
            if (notifyFailure)
            {
                AuthSaveFailed?.Invoke(ex.Message);
                AuthStatusChanged?.Invoke("保存失败");
            }
            return null;
        }
    }

    public event Action<TikTokLedgerOpenAccount>? LedgerEnterpriseVerified;

    public void OpenLedgerEnterprise(AccountItemViewModel account, TikTokLedgerOpenAccount expected, CancellationToken stop)
    {
        _ledgerOpen = new LedgerBrowserOpen(account.Id, expected, stop);
        AuthStatusChanged?.Invoke($"正在核对 TikTok 登录账号（{expected.Email}）");
        GetOrCreateHost(account).Navigate(EmbeddedBrowserLoginHelper.ResolveHomeUrl(account.Model));
    }

    private async Task<bool> VerifyLedgerNavigationAsync(AccountItemViewModel account, string url)
    {
        if (_ledgerOpen is not { } pending || pending.AccountId != account.Id ||
            _activeAccountId != account.Id || !_presentationVisible || pending.Stop.IsCancellationRequested)
            return true;
        var attempt = ++pending.Attempt;
        var origin = TikTokApiSites.Origin(account.Model.TiktokApiSite);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var page) ||
            !string.Equals(page.GetLeftPart(UriPartial.Authority), origin, StringComparison.OrdinalIgnoreCase) ||
            TryGetHost(account.Id) is not { } host)
            return false;

        if (EmbeddedBrowserLoginHelper.IsLoginUrl(url))
        {
            var password = account.Model.TiktokLoginPassword;
            if (!pending.AutoLoginStarted && !string.IsNullOrEmpty(password))
            {
                pending.AutoLoginStarted = true;
                _autofillStates[account.Id] = new LoginAutofillState(pending.Expected.Email, password, 0, SingleAttempt: true);
                AuthStatusChanged?.Invoke("正在使用账号密码登录 TikTok");
            }
            else
            {
                AuthStatusChanged?.Invoke($"请用 {pending.Expected.Email} 完成 TikTok 登录或平台验证，核对通过后将打开企业认证");
            }
            return true;
        }
        var cookies = await host.GetCookiesAsync(origin + TikTokApiUploadService.LedgerProfilePath);
        var verified = await TikTokApiUploadService.VerifyLedgerBrowserAccountAsync(account.Model, pending.Expected, cookies, pending.Stop);
        if (!ReferenceEquals(_ledgerOpen, pending) || pending.Attempt != attempt || pending.Stop.IsCancellationRequested ||
            _activeAccountId != account.Id || !_presentationVisible || !ReferenceEquals(TryGetHost(account.Id), host) ||
            !string.Equals(host.CurrentUrl, url, StringComparison.Ordinal))
            return false;
        if (!verified)
        {
            AuthStatusChanged?.Invoke($"未能核对当前登录。请在 TikTok 账号菜单确认邮箱，必要时退出并用 {pending.Expected.Email} 登录");
            return false;
        }

        _ledgerOpen = null;
        AuthStatusChanged?.Invoke($"已核对 TikTok 登录账号（{pending.Expected.Email}）");
        host.Navigate(origin + "/cooperation/enterprise?tab=enterprise");
        if (pending.Expected.EnterpriseAccountId.HasValue)
            LedgerEnterpriseVerified?.Invoke(pending.Expected);
        return true;
    }

    private sealed record LedgerBrowserOpen(string AccountId, TikTokLedgerOpenAccount Expected, CancellationToken Stop)
    {
        public int Attempt { get; set; }
        public bool AutoLoginStarted { get; set; }
    }

    private async Task OnNavigationCompletedAsync(AccountItemViewModel account, string url)
    {
        if (!await VerifyLedgerNavigationAsync(account, url).ConfigureAwait(true))
            return;

        if (EmbeddedBrowserLoginHelper.IsLoginUrl(url))
        {
            _wasOnLoginPage[account.Id] = true;
            await ScheduleLoginAutofillAsync(account).ConfigureAwait(true);
            return;
        }

        if (_wasOnLoginPage.TryGetValue(account.Id, out var wasLogin) && wasLogin)
        {
            _wasOnLoginPage[account.Id] = false;
            _autofillStates.Remove(account.Id);
            await SaveAuthAsync(account, auto: true).ConfigureAwait(true);
            return;
        }

        if (_autofillStates.ContainsKey(account.Id))
            _autofillStates.Remove(account.Id);
    }

    private async Task ScheduleLoginAutofillAsync(AccountItemViewModel account)
    {
        if (!_autofillStates.TryGetValue(account.Id, out var state))
            return;

        var host = TryGetHost(account.Id);
        if (host is null) return;

        var delay = _autofillDelaysMs[Math.Min(state.Attempts, _autofillDelaysMs.Length - 1)];
        await Task.Delay(delay).ConfigureAwait(true);
        if (!_autofillStates.TryGetValue(account.Id, out var current) || !ReferenceEquals(current, state) ||
            !EmbeddedBrowserLoginHelper.IsLoginUrl(host.CurrentUrl))
            return;
        if (state.SingleAttempt && (_ledgerOpen is not { } pending || pending.AccountId != account.Id ||
            pending.Stop.IsCancellationRequested || _activeAccountId != account.Id || !_presentationVisible))
        {
            _autofillStates.Remove(account.Id);
            return;
        }

        state = state with { Attempts = state.Attempts + 1 };
        _autofillStates[account.Id] = state;

        var script = EmbeddedBrowserScripts.BuildLoginAutofillScript(state.Email, state.Password, state.SingleAttempt);
        await host.ExecuteScriptAsync(script).ConfigureAwait(true);

        if (!state.SingleAttempt && state.Attempts < LoginAutofillMaxAttempts
            && _autofillStates.ContainsKey(account.Id)
            && EmbeddedBrowserLoginHelper.IsLoginUrl(host.CurrentUrl))
        {
            _ = ScheduleLoginAutofillAsync(account);
        }
        else
        {
            _autofillStates.Remove(account.Id);
        }
    }

    private async Task ContinueAutofillAsync(AccountItemViewModel account)
    {
        await ScheduleLoginAutofillAsync(account).ConfigureAwait(true);
    }

    private static string? UnwrapScriptResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var text = raw.Trim();
        if (text.Length >= 2 && text.StartsWith('"') && text.EndsWith('"'))
        {
            try { return System.Text.Json.JsonSerializer.Deserialize<string>(text); }
            catch { return text.Trim('"'); }
        }
        return text;
    }

    private static async Task<string> TryDeleteProfileDirectoryAsync(string profileDir, CancellationToken ct)
    {
        var fullPath = "";
        try
        {
            fullPath = Path.GetFullPath(profileDir);
            var profilesRoot = Path.GetFullPath(AppPaths.ProfilesRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var rootWithSeparator = profilesRoot + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                return $"跳过清理非默认账号目录：{fullPath}";

            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(fullPath))
                        Directory.Delete(fullPath, recursive: true);
                    return "";
                }
                catch (IOException) when (attempt < 4)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) when (attempt < 4)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }

        return string.IsNullOrWhiteSpace(fullPath)
            ? "清理账号浏览器会话失败"
            : $"清理账号浏览器会话失败：{fullPath}";
    }

    private sealed record LoginAutofillState(string Email, string Password, int Attempts, bool SingleAttempt = false);
}
