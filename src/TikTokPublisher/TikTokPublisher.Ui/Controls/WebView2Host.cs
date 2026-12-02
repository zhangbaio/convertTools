using System.Drawing;
using Avalonia;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using TikTokPublisher.Core.Abstractions;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Services.TikTok;
using Microsoft.Web.WebView2.Core;

namespace TikTokPublisher.Ui.Controls;

/// <summary>把 WebView2（Edge 内核）内嵌进 Avalonia 的原生控件宿主。
///
/// 每实例一个账号：UserDataFolder 隔离登录态；启动带 --remote-debugging-port 暴露 CDP，
/// 供剧集上传经 ConnectOverCDP 驱动内置浏览器中的表单自动化。</summary>
public sealed class WebView2Host : NativeControlHost, IEmbeddedBrowser
{
    private static readonly string InitLog = Path.Combine(Path.GetTempPath(), "webview2-host.log");
    private static readonly string[] CookieSources =
    [
        "https://www.tiktokdramacenter.com",
        "https://tiktokdramacenter.com",
        "https://drama.tiktok.com",
        "https://www.tiktok.com",
    ];
    private const int MaxLoggedDialogMessageLength = 120;
    private static readonly TimeSpan IdleSuspendDelay = TimeSpan.FromSeconds(60);

    private CoreWebView2Controller? _controller;
    private int _automationLeases;
    private long _lastUsedAt = Environment.TickCount64;

    internal long LastUsedAt => Interlocked.Read(ref _lastUsedAt);
    internal void MarkUsed() => Interlocked.Exchange(ref _lastUsedAt, Environment.TickCount64);
    internal bool CanRecycle => IsIdle && (IsEngineReady || !string.IsNullOrWhiteSpace(LastInitError));
    private DispatcherTimer? _idleSuspendTimer;
    private readonly EventHandler<SizeChangedEventArgs> _sizeChangedHandler;
    private int _lifecycleGeneration;
    private bool _closed;
    private string? _pendingUrl;
    private bool _preparingSession;
    private readonly SemaphoreSlim _storageStateImport = new(1, 1);
    private string? _lastRequestedUrl;
    private string? _lastInitError;
    private string? _lastProcessFailure;
    private bool _renderedVisible;
    private bool _nativeHandleAlive;
    private IntPtr _nativeHandle;
    private int _initializationInProgress;
    private int _initializationRequested;
    private bool _staleProcessRecoveryAttempted;
    private string? _storageStateInitScriptId;

    public string? LastInitError => _lastInitError;
    public string? LastProcessFailure => _lastProcessFailure;

    /// <summary>本机缺少 Edge WebView2 Runtime 时为 true：内置浏览器无法承载，需引导用户安装运行时。</summary>
    public bool IsRuntimeMissing { get; private set; }

    public string UserDataFolder { get; set; } = "";
    public int RemoteDebuggingPort { get; set; }
    public string ProxyServer { get; set; } = "";
    public string ProxyUsername { get; set; } = "";
    public string ProxyPassword { get; set; } = "";
    public Uri? RestrictedOrigin { get; init; }
    public event Action<Uri, string>? PageMessage;

    public string? CurrentUrl
    {
        get
        {
            try { return _controller?.CoreWebView2?.Source; }
            catch { return null; }
        }
    }

    public string? CdpEndpoint =>
        _controller != null && string.IsNullOrWhiteSpace(_lastProcessFailure) && RemoteDebuggingPort > 0
            ? $"http://127.0.0.1:{RemoteDebuggingPort}"
            : null;

    public bool IsEngineReady
    {
        get
        {
            try { return string.IsNullOrWhiteSpace(_lastProcessFailure) && _controller?.CoreWebView2 is not null && RemoteDebuggingPort > 0; }
            catch { return false; }
        }
    }

    internal bool ImportSavedAuthOnReady { get; set; } = true;
    internal Func<Task>? PrepareSessionAsync { get; set; }
    public event Action<string>? NavigationCompleted;
    public event Action<string>? ProcessFailed;
    /// <summary>初始化时未找到 WebView2 运行时；用于在浏览器区域显示安装引导而非黑屏。</summary>
    public event Action? RuntimeMissing;

    public WebView2Host()
    {
        _sizeChangedHandler = OnSizeChanged;
        SizeChanged += _sizeChangedHandler;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs args) => UpdateBounds();

    private bool _renderedStateApplied;
    private bool _presentationApplied;
    private bool _presentationRendered;
    private bool _hasAppliedBounds;
    private Rectangle _appliedBounds;
    private CoreWebView2Controller? _boundsController;

    /// <summary>
    /// 记录这次要显示还是藏到屏外。返回 false 表示和上次相同，调用方应跳过布局和 COM。
    /// </summary>
    public bool TryBeginPresentation(bool rendered)
    {
        if (_presentationApplied && _presentationRendered == rendered)
            return false;

        _presentationApplied = true;
        _presentationRendered = rendered;
        MarkUsed();
        return true;
    }

    public string? LastRequestedUrl => _lastRequestedUrl;

    /// <summary>控制 WebView2 是否绘制到屏幕；与 Avalonia <see cref="IsVisible"/> 解耦以支持后台 CDP。</summary>
    public void SetRenderedVisible(bool visible)
    {
        // 幂等：状态未变时跳过 COM 调用（切账号时会对多个 host 重复设置，累积开销明显）。
        if (_renderedStateApplied && _renderedVisible == visible)
            return;
        _renderedVisible = visible;
        _renderedStateApplied = true;
        ApplyRenderedState();
    }

    public void RefreshBounds()
    {
        if (_renderedVisible)
            ApplyRenderedState();
    }

    /// <summary>
    /// 窗口平移但控件矩形没变时，只通知 WebView2 跟随父窗口。
    /// 不要走 UpdateBounds：矩形相同会被直接跳过，画面会停在旧位置。
    /// </summary>
    public void NotifyParentMoved()
    {
        if (!_renderedVisible)
            return;

        var controller = Volatile.Read(ref _controller);
        if (controller is null || !_nativeHandleAlive || _closed)
            return;

        NotifyParentWindowPositionChanged(controller);
    }

    /// <summary>后台自动化时的虚拟视口：移到父窗口可视区外但保持 IsVisible=true。
    /// 若用 IsVisible=false 隐藏，WebView2 会暂停渲染帧（rAF），Playwright 的
    /// 「元素稳定」检查依赖连续渲染帧，后台自动化的点击会全部超时失败。
    /// 没有自动化连接时才真正隐藏，否则启动参数禁用了节流，屏外页面会一直满帧软件渲染。</summary>
    private static readonly Rectangle HiddenViewportBounds = new(-20000, 0, 1280, 860);

    /// <summary>
    /// 让屏外的 WebView2 保持渲染，直到返回值被释放。CDP 自动化开始前必须在 UI 线程调用。
    /// </summary>
    public IDisposable AcquireAutomation()
    {
        _automationLeases++;
        MarkUsed();
        ApplyRenderedState();
        return new AutomationLease(this);
    }

    private void ReleaseAutomation()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_automationLeases > 0)
                _automationLeases--;
            MarkUsed();
            ApplyRenderedState();
        });
    }

    private bool IsIdle => !_renderedVisible && _automationLeases == 0;

    private void ApplyRenderedState()
    {
        var controller = Volatile.Read(ref _controller);
        try
        {
            // 宿主 HWND 已销毁时禁止调用 controller（同步 COM 调用可能挂死 UI 线程）。
            if (controller is null || !_nativeHandleAlive || _closed)
                return;

            if (IsIdle)
            {
                controller.Bounds = HiddenViewportBounds;
                controller.IsVisible = false;
                SetMemoryLevel(controller, CoreWebView2MemoryUsageTargetLevel.Low);
                ScheduleIdleSuspend();
                return;
            }

            StopIdleSuspend();
            ResumeIfSuspended(controller);
            SetMemoryLevel(controller, CoreWebView2MemoryUsageTargetLevel.Normal);
            controller.IsVisible = true;
            if (_renderedVisible)
                UpdateBounds();
            else
                controller.Bounds = HiddenViewportBounds;
        }
        catch (Exception ex) when (IsDisposedControllerException(ex))
        {
            if (controller is not null)
                InvalidateDisposedController(controller, ex);
        }
        catch { /* ignore */ }
    }

    private static void SetMemoryLevel(CoreWebView2Controller controller, CoreWebView2MemoryUsageTargetLevel level)
    {
        try
        {
            var webView = controller.CoreWebView2;
            if (webView is not null && webView.MemoryUsageTargetLevel != level)
                webView.MemoryUsageTargetLevel = level;
        }
        catch { /* 旧版运行时不支持时保持默认 */ }
    }

    private static void ResumeIfSuspended(CoreWebView2Controller controller)
    {
        try
        {
            var webView = controller.CoreWebView2;
            if (webView is not null && webView.IsSuspended)
                webView.Resume();
        }
        catch { /* ignore */ }
    }

    /// <summary>脚本、Cookie、导航调用前唤醒已暂停的页面；空闲时重新计时。</summary>
    private void WakeForCall()
    {
        var controller = Volatile.Read(ref _controller);
        if (controller is null || _closed)
            return;

        ResumeIfSuspended(controller);
        if (IsIdle)
            ScheduleIdleSuspend();
    }

    private void ScheduleIdleSuspend()
    {
        _idleSuspendTimer ??= CreateIdleSuspendTimer();
        _idleSuspendTimer.Stop();
        _idleSuspendTimer.Start();
    }

    private void StopIdleSuspend() => _idleSuspendTimer?.Stop();

    private DispatcherTimer CreateIdleSuspendTimer()
    {
        var timer = new DispatcherTimer { Interval = IdleSuspendDelay };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            var controller = Volatile.Read(ref _controller);
            if (!IsIdle || controller is null || !_nativeHandleAlive || _closed)
                return;
            try
            {
                var webView = controller.CoreWebView2;
                if (webView is not null && !webView.IsSuspended && !controller.IsVisible)
                    await webView.TrySuspendAsync().ConfigureAwait(true);
            }
            catch { /* 页面正在播放媒体等情况下不能暂停，保持后台隐藏即可 */ }
        };
        return timer;
    }

    private sealed class AutomationLease(WebView2Host host) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                host.ReleaseAutomation();
        }
    }

    public Task NavigateAsync(string url) => NavigateOnUiThreadAsync(url);

    public void Navigate(string url)
    {
        _lastRequestedUrl = url;
        if (!_preparingSession && _controller?.CoreWebView2 != null)
        {
            WakeForCall();
            _controller.CoreWebView2.Navigate(url);
        }
        else _pendingUrl = url;
    }

    public Task NavigateOnUiThreadAsync(string url)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Navigate(url);
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(() => Navigate(url)).GetTask();
    }

    public void Reload()
    {
        try
        {
            WakeForCall();
            _controller?.CoreWebView2?.Reload();
        }
        catch { /* ignore */ }
    }

    public async Task<string?> ExecuteScriptAsync(string script)
    {
        if (_controller?.CoreWebView2 is null)
            return null;
        try
        {
            WakeForCall();
            return await _controller.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<EmbeddedBrowserCookie>> GetCookiesAsync(string? targetUrl = null)
    {
        if (_controller?.CoreWebView2 is null)
            return [];

        WakeForCall();
        var manager = _controller.CoreWebView2.CookieManager;
        var byKey = new Dictionary<string, EmbeddedBrowserCookie>(StringComparer.Ordinal);
        foreach (var source in targetUrl is null ? CookieSources : new[] { targetUrl })
        {
            try
            {
                var cookies = await manager.GetCookiesAsync(source).ConfigureAwait(true);
                foreach (var cookie in cookies)
                {
                    var converted = ToEmbeddedCookie(cookie);
                    var key = $"{converted.Name}|{converted.Domain}|{converted.Path}";
                    byKey[key] = converted;
                }
            }
            catch
            {
                // 单个域名读取失败时继续
            }
        }

        return byKey.Values.ToList();
    }

    public async Task<int> ImportStorageStateAsync(string authPath)
    {
        await _storageStateImport.WaitAsync().ConfigureAwait(true);
        try
        {
            return await ImportStorageStateCoreAsync(authPath).ConfigureAwait(true);
        }
        finally
        {
            _storageStateImport.Release();
        }
    }

    private async Task<int> ImportStorageStateCoreAsync(string authPath)
    {
        var webView = _controller?.CoreWebView2
            ?? throw new InvalidOperationException("内置浏览器尚未初始化完成。");
        if (!File.Exists(authPath))
            return 0;
        WakeForCall();

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(authPath).ConfigureAwait(true));
        var root = document.RootElement;
        var cookieCount = 0;
        if (root.TryGetProperty("cookies", out var cookies) && cookies.ValueKind == JsonValueKind.Array)
        {
            var manager = webView.CookieManager;
            foreach (var item in cookies.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                var value = item.TryGetProperty("value", out var valueElement) ? valueElement.GetString() : null;
                var domain = item.TryGetProperty("domain", out var domainElement) ? domainElement.GetString() : null;
                var path = item.TryGetProperty("path", out var pathElement) ? pathElement.GetString() : "/";
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(domain))
                    continue;

                var cookie = manager.CreateCookie(name, value ?? "", EmbeddedAuthExportService.NormalizeCookieDomain(domain),
                    string.IsNullOrWhiteSpace(path) ? "/" : path);
                cookie.IsHttpOnly = item.TryGetProperty("httpOnly", out var httpOnly) && httpOnly.ValueKind == JsonValueKind.True;
                cookie.IsSecure = item.TryGetProperty("secure", out var secure) && secure.ValueKind == JsonValueKind.True;
                if (item.TryGetProperty("expires", out var expires) && expires.TryGetDouble(out var epochSeconds) && epochSeconds > 0)
                    cookie.Expires = DateTimeOffset.FromUnixTimeSeconds((long)epochSeconds).UtcDateTime;
                if (item.TryGetProperty("sameSite", out var sameSite))
                {
                    cookie.SameSite = sameSite.GetString()?.Trim().ToLowerInvariant() switch
                    {
                        "strict" => CoreWebView2CookieSameSiteKind.Strict,
                        "lax" => CoreWebView2CookieSameSiteKind.Lax,
                        "none" => CoreWebView2CookieSameSiteKind.None,
                        _ => CoreWebView2CookieSameSiteKind.Lax,
                    };
                }
                manager.AddOrUpdateCookie(cookie);
                cookieCount++;
            }
        }

        var localStorage = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("origins", out var origins) && origins.ValueKind == JsonValueKind.Array)
        {
            foreach (var originItem in origins.EnumerateArray())
            {
                var origin = originItem.TryGetProperty("origin", out var originElement) ? originElement.GetString() : null;
                if (string.IsNullOrWhiteSpace(origin) ||
                    !originItem.TryGetProperty("localStorage", out var entries) ||
                    entries.ValueKind != JsonValueKind.Array)
                    continue;

                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in entries.EnumerateArray())
                {
                    var key = entry.TryGetProperty("name", out var keyElement) ? keyElement.GetString() : null;
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    values[key] = entry.TryGetProperty("value", out var storedValue) ? storedValue.GetString() ?? "" : "";
                }
                localStorage[origin] = values;
            }
        }

        if (_storageStateInitScriptId is not null)
            webView.RemoveScriptToExecuteOnDocumentCreated(_storageStateInitScriptId);
        var stateJson = JsonSerializer.Serialize(localStorage);
        _storageStateInitScriptId = await webView.AddScriptToExecuteOnDocumentCreatedAsync(
            "(() => { const states = " + stateJson +
            "; const values = states[location.origin]; if (!values) return; " +
            "for (const [key, value] of Object.entries(values)) { try { localStorage.setItem(key, value); } catch {} } })();")
            .ConfigureAwait(true);

        Log($"imported storage_state udf={UserDataFolder} cookies={cookieCount} origins={localStorage.Count}");
        return cookieCount;
    }

    public void CloseBrowser()
    {
        _closed = true;
        _nativeHandleAlive = false;
        _nativeHandle = IntPtr.Zero;
        Interlocked.Increment(ref _lifecycleGeneration);
        SizeChanged -= _sizeChangedHandler;
        StopIdleSuspend();
        SafeCloseController(Interlocked.Exchange(ref _controller, null));
        _pendingUrl = null;
        _lastRequestedUrl = null;
        _lastProcessFailure = null;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var handle = base.CreateNativeControlCore(parent);
        if (!OperatingSystem.IsWindows())
            return handle;

        if (_closed)
            return handle;

        _nativeHandle = handle.Handle;
        _nativeHandleAlive = true;
        var generation = Interlocked.Increment(ref _lifecycleGeneration);
        if (_controller is null)
            BeginInitialization(handle.Handle, generation);
        else
        {
            ApplyRenderedState();
            // The preserved controller may have been disposed together with the old
            // native parent. ApplyRenderedState atomically invalidates it; recreate it
            // immediately for the newly attached HWND instead of leaving a blank host.
            if (_controller is null && IsLifecycleCurrent(generation))
                BeginInitialization(handle.Handle, generation);
        }

        return handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        // 切页时 Avalonia 可能销毁原生 HWND；保留 WebView2 进程与 CDP，避免上传前反复冷启动。
        try
        {
            if (_controller is not null && _nativeHandleAlive)
                _controller.IsVisible = false;
        }
        catch { /* ignore */ }

        _nativeHandleAlive = false;
        _nativeHandle = IntPtr.Zero;
        Interlocked.Increment(ref _lifecycleGeneration);
        base.DestroyNativeControlCore(control);
    }

    private void BeginInitialization(IntPtr hwnd, int generation)
    {
        if (hwnd == IntPtr.Zero || !IsLifecycleCurrent(generation))
            return;

        if (Interlocked.CompareExchange(ref _initializationInProgress, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _initializationRequested, 1);
            return;
        }

        _ = InitializeWithGateAsync(hwnd, generation);
    }

    private async Task InitializeWithGateAsync(IntPtr hwnd, int generation)
    {
        try
        {
            await InitAsync(hwnd, generation).ConfigureAwait(true);
        }
        finally
        {
            Volatile.Write(ref _initializationInProgress, 0);
            var retryRequested = Interlocked.Exchange(ref _initializationRequested, 0) != 0;
            if (retryRequested && !_closed && _nativeHandleAlive && _controller is null)
            {
                var currentGeneration = Volatile.Read(ref _lifecycleGeneration);
                BeginInitialization(_nativeHandle, currentGeneration);
            }
        }
    }

    private async Task InitAsync(IntPtr hwnd, int generation)
    {
        CoreWebView2Controller? createdController = null;
        try
        {
            _lastInitError = null;
            _lastProcessFailure = null;
            if (!_staleProcessRecoveryAttempted)
            {
                _staleProcessRecoveryAttempted = true;
                // Kill/WaitForExit 最长会停 5 秒。放在 UI 线程上时，浏览器页一切账号就卡死。
                var folder = UserDataFolder;
                await Task.Run(() => WebView2ProcessRecovery.RecoverStaleProcess(folder, Log))
                    .ConfigureAwait(true);
                if (!IsLifecycleCurrent(generation))
                    return;
            }
            var options = new CoreWebView2EnvironmentOptions();
            var browserArgs = new List<string>
            {
                // 部分新装 Windows 机器的显卡驱动/WebView2 GPU 合成会只显示黑色原生窗口。
                // 内置浏览器以稳定登录和后台自动化为主，使用软件渲染可跨机器可靠显示。
                "--disable-gpu",
                // 后台上传依赖持续的定时器与渲染帧；禁用 Chromium 的后台/遮挡节流。
                "--disable-background-timer-throttling",
                "--disable-backgrounding-occluded-windows",
                "--disable-renderer-backgrounding",
                "--disable-blink-features=AutomationControlled",
                $"--user-agent={QuoteChromiumArgumentValue(PlaywrightBrowserRuntime.DesktopChromeUserAgent)}",
            };
            if (RemoteDebuggingPort > 0)
                browserArgs.Add($"--remote-debugging-port={RemoteDebuggingPort}");
            if (!string.IsNullOrWhiteSpace(ProxyServer))
                browserArgs.Add($"--proxy-server={ProxyServer.Trim()}");
            if (browserArgs.Count > 0)
                options.AdditionalBrowserArguments = string.Join(" ", browserArgs);

            var udf = string.IsNullOrWhiteSpace(UserDataFolder) ? null : UserDataFolder;
            var env = await CoreWebView2Environment.CreateAsync(null, udf, options);
            createdController = await env.CreateCoreWebView2ControllerAsync(hwnd);
            if (!IsLifecycleCurrent(generation))
            {
                SafeCloseController(createdController);
                return;
            }

            var previousController = Interlocked.Exchange(ref _controller, createdController);
            if (previousController is not null && !ReferenceEquals(previousController, createdController))
                SafeCloseController(previousController);
            if (!IsLifecycleCurrent(generation))
            {
                if (ReferenceEquals(
                        Interlocked.CompareExchange(ref _controller, null, createdController),
                        createdController))
                {
                    SafeCloseController(createdController);
                }
                return;
            }

            ApplyRenderedState();

            if (createdController.CoreWebView2 is not null)
            {
                WebView2ProcessRecovery.SaveMarker(UserDataFolder, createdController.CoreWebView2.BrowserProcessId);
                createdController.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = false;
                createdController.CoreWebView2.ScriptDialogOpening += OnScriptDialogOpening;
                if (RestrictedOrigin is { } restricted)
                {
                    var webView = createdController.CoreWebView2;
                    bool SameOrigin(string url) => Uri.TryCreate(url, UriKind.Absolute, out var target) &&
                        Uri.Compare(restricted, target, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped,
                            StringComparison.OrdinalIgnoreCase) == 0;
                    webView.NavigationStarting += (_, args) => args.Cancel = !SameOrigin(args.Uri);
                    webView.NewWindowRequested += (_, args) => args.Handled = true;
                    webView.WebMessageReceived += (_, args) =>
                    {
                        if (SameOrigin(args.Source) && args.Source == webView.Source)
                        {
                            try { PageMessage?.Invoke(new Uri(args.Source), args.TryGetWebMessageAsString()); }
                            catch (ArgumentException) { }
                        }
                    };
                }

                if (!string.IsNullOrWhiteSpace(ProxyUsername) || !string.IsNullOrWhiteSpace(ProxyPassword))
                {
                    createdController.CoreWebView2.BasicAuthenticationRequested += (_, args) =>
                    {
                        args.Response.UserName = ProxyUsername;
                        args.Response.Password = ProxyPassword;
                    };
                }

                createdController.CoreWebView2.NavigationCompleted += (_, args) =>
                {
                    if (args.IsSuccess)
                        NavigationCompleted?.Invoke(createdController.CoreWebView2.Source);
                    else
                        Log($"navigation-failed udf={UserDataFolder} port={RemoteDebuggingPort} " +
                            $"status={args.WebErrorStatus} uri={createdController.CoreWebView2.Source}");
                };
                createdController.CoreWebView2.ProcessFailed += (_, args) =>
                {
                    var message = $"WebView2 进程异常：{args.ProcessFailedKind}";
                    Log($"process-failed udf={UserDataFolder} port={RemoteDebuggingPort} :: {message}");
                    InvalidateController(createdController, message);
                };
            }

            Log($"ready udf={udf} port={RemoteDebuggingPort} proxy={ProxyServer} cdp={CdpEndpoint}");
            _preparingSession = true;
            try
            {
                if (PrepareSessionAsync is { } prepareSession)
                    await prepareSession().ConfigureAwait(true);
            }
            finally
            {
                _preparingSession = false;
            }

            if (_pendingUrl != null && createdController.CoreWebView2 is not null &&
                IsLifecycleCurrent(generation))
            {
                createdController.CoreWebView2.Navigate(_pendingUrl);
                _pendingUrl = null;
            }
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            if (!IsLifecycleCurrent(generation))
                return;
            // 新装机器常见：未安装 Edge WebView2 Runtime，CreateAsync 直接抛此异常，
            // 原生宿主窗口只剩黑屏。标记状态并通知 UI 显示安装引导。
            IsRuntimeMissing = true;
            _lastInitError = "未检测到 WebView2 运行时（Microsoft Edge WebView2 Runtime），内置浏览器无法显示。";
            Log($"FAILED udf={UserDataFolder} port={RemoteDebuggingPort} :: runtime-missing :: {ex.Message}");
            RuntimeMissing?.Invoke();
        }
        catch (Exception ex)
        {
            if (!IsLifecycleCurrent(generation))
            {
                if (createdController is not null && ReferenceEquals(
                        Interlocked.CompareExchange(ref _controller, null, createdController),
                        createdController))
                {
                    SafeCloseController(createdController);
                }
                return;
            }
            if (createdController is not null && IsDisposedControllerException(ex))
                InvalidateDisposedController(createdController, ex);
            _lastInitError = $"{ex.GetType().Name}: {ex.Message}";
            Log($"FAILED udf={UserDataFolder} port={RemoteDebuggingPort} :: {_lastInitError}");
        }
    }

    private void OnScriptDialogOpening(object? sender, CoreWebView2ScriptDialogOpeningEventArgs args)
    {
        try
        {
            if (IsLeaveSiteDialog(args))
            {
                args.Accept();
                Log($"auto-accepted leave-site dialog udf={UserDataFolder} port={RemoteDebuggingPort} kind={args.Kind} uri={args.Uri}");
                return;
            }

            if (args.Kind == CoreWebView2ScriptDialogKind.Alert)
            {
                args.Accept();
                Log($"auto-accepted alert dialog udf={UserDataFolder} port={RemoteDebuggingPort} message={TrimDialogMessage(args.Message)}");
                return;
            }

            // With default dialogs disabled, not accepting confirm/prompt is the safe equivalent of Cancel.
            Log($"auto-canceled script dialog udf={UserDataFolder} port={RemoteDebuggingPort} kind={args.Kind} message={TrimDialogMessage(args.Message)}");
        }
        catch (Exception ex)
        {
            Log($"script-dialog handler failed udf={UserDataFolder} port={RemoteDebuggingPort} :: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool IsLeaveSiteDialog(CoreWebView2ScriptDialogOpeningEventArgs args)
    {
        if (args.Kind == CoreWebView2ScriptDialogKind.Beforeunload)
            return true;

        var message = args.Message ?? "";
        return message.Contains("是否离开网站", StringComparison.Ordinal) ||
               message.Contains("更改可能未保存", StringComparison.Ordinal) ||
               message.Contains("Changes you made may not be saved", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Leave site", StringComparison.OrdinalIgnoreCase);
    }

    private static string QuoteChromiumArgumentValue(string value) =>
        $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    private static string TrimDialogMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "";

        var normalized = message.ReplaceLineEndings(" ").Trim();
        return normalized.Length <= MaxLoggedDialogMessageLength
            ? normalized
            : normalized[..MaxLoggedDialogMessageLength] + "...";
    }

    private static EmbeddedBrowserCookie ToEmbeddedCookie(CoreWebView2Cookie cookie)
    {
        long expires = -1;
        try
        {
            if (!cookie.IsSession)
                expires = new DateTimeOffset(cookie.Expires).ToUnixTimeSeconds();
        }
        catch
        {
            expires = -1;
        }

        return new EmbeddedBrowserCookie(
            cookie.Name ?? "",
            cookie.Value ?? "",
            cookie.Domain ?? "",
            string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
            expires,
            cookie.IsHttpOnly,
            cookie.IsSecure,
            cookie.SameSite switch
            {
                CoreWebView2CookieSameSiteKind.Strict => "Strict",
                CoreWebView2CookieSameSiteKind.Lax => "Lax",
                CoreWebView2CookieSameSiteKind.None => "None",
                _ => "Lax",
            });
    }

    private void UpdateBounds()
    {
        var controller = Volatile.Read(ref _controller);
        if (controller is null || !_nativeHandleAlive || _closed)
            return;
        try
        {
            if (!ReferenceEquals(_boundsController, controller))
            {
                _boundsController = controller;
                _hasAppliedBounds = false;
            }

            Rectangle next;
            var notifyParent = false;
            if (!_renderedVisible)
            {
                next = HiddenViewportBounds;
            }
            else
            {
                var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
                var w = Math.Max(0, (int)(Bounds.Width * scaling));
                var h = Math.Max(0, (int)(Bounds.Height * scaling));
                if (w <= 1 || h <= 1)
                {
                    // 挂载层折叠成 1×1 时保持虚拟视口，避免布局塌缩破坏后台自动化。
                    next = HiddenViewportBounds;
                }
                else
                {
                    next = new Rectangle(0, 0, w, h);
                    notifyParent = true;
                }
            }

            if (_hasAppliedBounds && next == _appliedBounds)
                return;

            _hasAppliedBounds = true;
            _appliedBounds = next;
            controller.Bounds = next;
            if (notifyParent)
                NotifyParentWindowPositionChanged(controller);
        }
        catch (Exception ex) when (IsDisposedControllerException(ex))
        {
            InvalidateDisposedController(controller, ex);
        }
    }

    private static void NotifyParentWindowPositionChanged(CoreWebView2Controller controller)
    {
        try { controller.NotifyParentWindowPositionChanged(); }
        catch { /* ignore */ }
    }

    private bool IsLifecycleCurrent(int generation) =>
        !_closed && _nativeHandleAlive && generation == Volatile.Read(ref _lifecycleGeneration);

    private void InvalidateDisposedController(CoreWebView2Controller controller, Exception exception)
        => InvalidateController(
            controller,
            "WebView2 Controller 已失效，正在自动重建。",
            $"{exception.GetType().Name}: {exception.Message}");

    private void InvalidateController(
        CoreWebView2Controller controller,
        string message,
        string? logDetail = null)
    {
        string? recoveryUrl = null;
        try { recoveryUrl = controller.CoreWebView2?.Source; }
        catch { /* disposed process has no readable source */ }

        if (!ReferenceEquals(
                Interlocked.CompareExchange(ref _controller, null, controller),
                controller))
        {
            return;
        }

        _pendingUrl = !string.IsNullOrWhiteSpace(recoveryUrl)
            ? recoveryUrl
            : _lastRequestedUrl;
        _lastProcessFailure = message;
        Log($"controller-invalidated udf={UserDataFolder} port={RemoteDebuggingPort} :: " +
            (string.IsNullOrWhiteSpace(logDetail) ? message : logDetail));
        SafeCloseController(controller);
        ProcessFailed?.Invoke(_lastProcessFailure);
        ScheduleControllerRecovery();
    }

    private void ScheduleControllerRecovery()
    {
        if (_closed)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || !_nativeHandleAlive || _nativeHandle == IntPtr.Zero || _controller is not null)
                return;

            var generation = Volatile.Read(ref _lifecycleGeneration);
            Log($"controller-recovery-start udf={UserDataFolder} port={RemoteDebuggingPort}");
            BeginInitialization(_nativeHandle, generation);
        }, DispatcherPriority.Loaded);
    }

    private static bool IsDisposedControllerException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is InvalidOperationException &&
                current.Message.Contains("disposed", StringComparison.OrdinalIgnoreCase))
                return true;
            if (current is COMException comException && comException.HResult == unchecked((int)0x8007139F))
                return true;
        }
        return false;
    }

    private static void SafeCloseController(CoreWebView2Controller? controller)
    {
        if (controller is null) return;
        try { controller.Close(); }
        catch { /* ignore */ }
    }

    private static void Log(string message)
    {
        try { File.AppendAllText(InitLog, $"{DateTime.Now:HH:mm:ss} [WebView2] {message}{Environment.NewLine}"); }
        catch { /* ignore */ }
    }
}

internal sealed class AnonymousObserver<T> : IObserver<T>
{
    private readonly Action<T> _onNext;
    public AnonymousObserver(Action<T> onNext) => _onNext = onNext;
    public void OnCompleted() { }
    public void OnError(Exception error) { }
    public void OnNext(T value) => _onNext(value);
}
