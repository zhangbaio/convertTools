using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Playwright;
using PlatformPublisher.Common.Models;
using ShortDrama.Infrastructure.Automation.Weixin;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed class KuaishouPersonalSessionService
{
    private readonly WeixinBrowserRuntimeService _runtimeService;
    public KuaishouPersonalSessionService(WeixinBrowserRuntimeService runtimeService) => _runtimeService = runtimeService;

    private readonly SemaphoreSlim _nicknameBrowser = new(1, 1);
    private readonly HashSet<(string Path, DateTime Stamp)> _nicknameAttempts = new();

    internal async Task<KuaishouOperatorIdentity?> ReadMissingNicknameAsync(string path, DateTime stamp, CancellationToken ct)
    {
        await _nicknameBrowser.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.GetLastWriteTimeUtc(path) != stamp || !_nicknameAttempts.Add((path, stamp))) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            KuaishouOperatorIdentity? result = null;
            var entry = KuaishouNativeDraftClient.EntryUrl;
            await RunBrowserAsync(new KuaishouPersonalConfig { AuthStatePath = path }, true,
                async (page, context, opened, token) =>
                {
                    if (opened != stamp) return;
                    await RequireLoginAsync(page, entry, 10000, "快手", token);
                    var snapshot = await context.StorageStateAsync().WaitAsync(token);
                    result = await ReadLoginIdentityAsync(context, snapshot, entry, token, null);
                }, timeout.Token, saveStorageState: false);
            return result;
        }
        finally { _nicknameBrowser.Release(); }
    }

    public async Task<bool> OpenLoginAsync(PublishJob job, CancellationToken cancellationToken,
        KuaishouOperatorPortal? portal = null, IProgress<KuaishouOperatorLoginStatus>? progress = null,
        string? nickname = null, bool stopAfterSave = false, IProgress<KuaishouLoginResult>? onSaved = null)
    {
        var config = KuaishouPersonalConfig.Load(job);
        var timeout = Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000;
        var selected = portal ?? config.ResolveUploadPortal();
        var entryUrl = selected == KuaishouOperatorPortal.Native ? KuaishouNativeDraftClient.EntryUrl : config.EntryUrl;
        var saved = false;
        await RunBrowserAsync(config, headless: false, async (page, context, writeTime, ct) =>
        {
            saved = await VerifyAndSaveLoginAsync(job, config, page, context, entryUrl, timeout, writeTime, ct,
                progress, nickname, stopAfterSave, onSaved);
        }, cancellationToken, allowInvalidStateFallback: true, saveStorageState: false, loginProgress: progress);
        return saved;
    }

    internal async Task<bool> OpenInteractiveAsync(PublishJob job, KuaishouOperatorPortal portal,
        IProgress<KuaishouOperatorLoginStatus> progress,
        Func<KuaishouScan, DateTime, CancellationToken, Task<ScanReceipt?>> choose, CancellationToken ct,
        Func<bool> browseOnly)
    {
        var config = KuaishouPersonalConfig.Load(job);
        var entry = portal == KuaishouOperatorPortal.Native ? KuaishouNativeDraftClient.EntryUrl : config.EntryUrl;
        var saved = false;
        await RunBrowserAsync(config, false, async (page, context, stamp, token) =>
        {
            KuaishouOperatorIdentity? profile = null;
            PublishPlatform? edition = null;
            saved = await OpenLoginInContextAsync(page, context, entry, config.SessionAuthStatePath,
                Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000, token, async (state, cancellation) =>
                {
                    edition = null;
                    profile = await ReadLoginIdentityAsync(context, state, entry, cancellation, null, value => edition = value);
                    return profile == null || edition == null ||
                        KuaishouOperatorIdentity.FromConfiguration(profile.UserId, null).UserId.Length == 0 ||
                        !KuaishouScan.HasPlatformCookies(state) ? KuaishouOperatorLoginStatus.AccountUnverified : null;
                }, progress, stamp, persist: async (state, expected, valid, cancellation) =>
                {
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    lifetime.CancelAfter(TimeSpan.FromMinutes(3));
                    using var scan = new KuaishouScan(profile!, edition!.Value, state, valid);
                    var receipt = await choose(scan, expected, lifetime.Token);
                    return (receipt?.Stamp, receipt != null && receipt.AccountId != job.AccountId);
                }, browseOnly: browseOnly);
        }, ct, allowInvalidStateFallback: true, saveStorageState: false, loginProgress: progress);
        return saved;
    }

    internal static Task<bool> VerifyAndSaveLoginAsync(PublishJob job, KuaishouPersonalConfig config,
        IPage page, IBrowserContext context, string entryUrl, int timeout, DateTime writeTime, CancellationToken ct,
        IProgress<KuaishouOperatorLoginStatus>? progress = null, string? nickname = null,
        bool stopAfterSave = false, IProgress<KuaishouLoginResult>? onSaved = null)
    {
        var expectedName = string.IsNullOrWhiteSpace(nickname) ? config.KuaishouNickname : nickname.Trim();
        if (string.IsNullOrWhiteSpace(expectedName)) expectedName = job.AccountName;
        var expected = KuaishouOperatorIdentity.FromConfiguration(config.KuaishouId, expectedName);
        // Only a manual login into an empty profile may establish its identity from the scan.
        // Queue recovery and existing sessions must still match their original account.
        var firstScan = !stopAfterSave && string.IsNullOrWhiteSpace(config.KuaishouId)
            && writeTime == DateTime.FromFileTimeUtc(0) && !File.Exists(config.SessionAuthStatePath);
        var nicknameAtLogin = firstScan || nickname is not null ? config.KuaishouNickname : null;
        KuaishouOperatorIdentity? verified = null;
        return OpenLoginInContextAsync(page, context, entryUrl, config.SessionAuthStatePath, timeout, ct,
            async (state, token) =>
            {
                var profile = await ReadLoginIdentityAsync(context, state, entryUrl, token,
                    stopAfterSave || expected.UserId.Length == 0 ? job.Platform : null);
                if (profile is null || KuaishouOperatorIdentity.FromConfiguration(profile.UserId, null).UserId.Length == 0)
                    return KuaishouOperatorLoginStatus.AccountUnverified;
                if (firstScan)
                {
                    if (string.IsNullOrWhiteSpace(profile.Nickname))
                        return KuaishouOperatorLoginStatus.AccountUnverified;
                }
                else if (!profile.Matches(expected))
                    return KuaishouOperatorLoginStatus.AccountMismatch;
                verified = profile;
                return null;
            }, progress, writeTime, token => KuaishouPersonalConfig.BindIdentityAsync(job, verified!, token,
                nicknameAtLogin,
                firstScan ? verified!.Nickname : nickname, refreshNickname: firstScan), stopAfterSave,
            stamp =>
            {
                // Pin subsequent scans even if the user logs out in the same window.
                expected = verified!;
                firstScan = false;
                nicknameAtLogin = null;
                onSaved?.Report(new(verified!.Nickname, "", config.SessionAuthStatePath, stamp) { Identity = verified });
            });
    }

    internal static async Task<KuaishouOperatorIdentity?> ReadLoginIdentityAsync(
        IBrowserContext context, string state, string entryUrl, CancellationToken token, PublishPlatform? requiredEdition,
        Action<PublishPlatform>? onEdition = null)
    {
        // Use the portal's own network session while it is available. A closing tab can
        // still be verified independently using the captured snapshot below.
        var tab = context.Pages.FirstOrDefault(p => p.Url.StartsWith(KuaishouApiSession.Origin + "/", StringComparison.Ordinal));
        if (tab is not null)
        {
            try
            {
                Task<string> ReadAsync(string url) => tab.EvaluateAsync<string>("""
                    async url => {
                        if (location.origin !== new URL(url).origin) return '';
                        const res = await fetch(url, {credentials: 'same-origin', cache: 'no-store',
                            redirect: 'error', signal: AbortSignal.timeout(3000)});
                        return res.ok ? await res.text() : '';
                    }
                    """, url).WaitAsync(TimeSpan.FromSeconds(4), token);

                var profile = KuaishouOperatorIdentity.Parse(await ReadAsync(KuaishouApiSession.OperatorIdentityUrl));
                if (profile is not null)
                {
                    if (requiredEdition is not null || onEdition != null)
                    {
                        var body = await ReadAsync(KuaishouNativeDraftClient.ApiRoot + "/account/identity");
                        var actual = KuaishouCookieImport.ParseEdition(KuaishouCookieImport.ParseData(body));
                        onEdition?.Invoke(actual);
                        if (requiredEdition is not null && actual != requiredEdition)
                            return null;
                    }
                    profile = await profile.CompleteNameAsync(tab, token);
                    profile = await profile.CompleteAvatarAsync(tab, token);
                    // Never associate a live tab's identity with another set of cookies.
                    using var before = JsonDocument.Parse(state);
                    using var after = JsonDocument.Parse(await context.StorageStateAsync().WaitAsync(token));
                    var cookies = before.RootElement.GetProperty("cookies");
                    if (cookies.GetArrayLength() == 0 ||
                        cookies.GetRawText() != after.RootElement.GetProperty("cookies").GetRawText())
                        return null;
                    return profile;
                }
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException or JsonException or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        return await KuaishouApiSession.ReadOperatorIdentityAsync(state, entryUrl, timeout.Token, requiredEdition, onEdition);
    }

    internal static async Task<bool> OpenLoginInContextAsync(
        IPage page, IBrowserContext context, string entryUrl, string authStatePath, int timeout,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<KuaishouOperatorLoginStatus?>>? verifySnapshot = null,
        IProgress<KuaishouOperatorLoginStatus>? progress = null, DateTime? initialWriteTime = null,
        Func<CancellationToken, Task>? bindIdentity = null, bool stopAfterSave = false, Action<DateTime>? onSaved = null,
        Func<string, DateTime, Func<bool>, CancellationToken, Task<(DateTime? Stamp, bool Redirected)>>? persist = null,
        Func<bool>? browseOnly = null)
    {
        var expectedListPath = entryUrl == KuaishouNativeDraftClient.EntryUrl
            ? KuaishouNativeDraftClient.ListPath : new Uri(KuaishouShelfApi.ListUrl).AbsolutePath;
        var lists = Channel.CreateBounded<(bool MatchesPortal, int LogoutVersion, Task<string?>? Capture)>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        async Task<string?> CaptureAsync()
        {
            try { return await context.StorageStateAsync(); }
            catch (PlaywrightException) { return null; }
        }
        using var confirmation = new ContentListConfirmation(page, managementContext: context,
            onListReady: (uri, version) =>
            {
                var matches = uri.AbsolutePath == expectedListPath;
                lists.Writer.TryWrite((matches, version, persist != null && matches && browseOnly?.Invoke() != true ? CaptureAsync() : null));
            });
        var writeTime = initialWriteTime ?? File.GetLastWriteTimeUtc(authStatePath);
        var browserStateWriteTime = writeTime;
        Task<bool>? waitingForList = null;
        var handledLogoutVersion = 0;
        var saved = false;
        var wasOnLoginPage = false;
        DateTime? retryAt = null;
        var retries = 0;
        KuaishouScan.ProtectedSnapshot? retrySnapshot = null;
        var finish = false;
        string? lastSnapshot = null;
        KuaishouOperatorLoginStatus? lastStatus = null;

        void Report(KuaishouOperatorLoginStatus status)
        {
            if (lastStatus == status) return;
            lastStatus = status;
            progress?.Report(status);
        }

        try
        {
            await page.BringToFrontAsync();
            try
            {
                await page.GotoAsync(entryUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Commit, Timeout = timeout });
            }
            catch (PlaywrightException ex) when (NavigationInterrupted(ex) || page.IsClosed)
            {
                // The login redirect may continue in a replacement tab in this account's context.
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hasPages = context.Pages.Count > 0;
                // Once the queue owns this account, the open window's snapshot may become stale.
                if (browseOnly?.Invoke() == true)
                {
                    Report(KuaishouOperatorLoginStatus.Browsing);
                    while (context.Pages.Count > 0)
                        await Task.Delay(250, cancellationToken);
                    break;
                }
                if (stopAfterSave && File.Exists(authStatePath) && File.GetLastWriteTimeUtc(authStatePath) != writeTime)
                    return false; // The queue will verify a session saved by another login window.
                var logoutVersion = confirmation.LogoutVersion;
                if (logoutVersion != handledLogoutVersion)
                {
                    var cleared = await KuaishouApiSession.ClearBrowserStateAsync(
                        authStatePath, browserStateWriteTime, cancellationToken);
                    if (cleared is { } stamp)
                        writeTime = browserStateWriteTime = stamp;

                    saved = false;
                    lastSnapshot = null;
                    handledLogoutVersion = logoutVersion;
                    retrySnapshot?.Dispose();
                    retrySnapshot = null;
                    retryAt = null;
                    try
                    {
                        if (context.Pages.Count > 0)
                            await context.ClearCookiesAsync();
                    }
                    catch (PlaywrightException) when (context.Pages.Count == 0)
                    {
                        // 网页退出后立即关窗时，登录态已经清理。
                    }
                    lists.Reader.TryRead(out _);
                    Report(cleared.HasValue
                        ? KuaishouOperatorLoginStatus.LoggedOut
                        : KuaishouOperatorLoginStatus.LogoutNewerStateKept);
                    continue;
                }

                if (!hasPages && (persist == null || !lists.Reader.TryPeek(out _) &&
                    (retrySnapshot == null || retryAt == null))) break;
                var onLoginPage = context.Pages.Any(tab => IsLoginPage(tab.Url));
                if (onLoginPage && !wasOnLoginPage)
                {
                    retryAt = null;
                    retrySnapshot?.Dispose();
                    retrySnapshot = null;
                    // The open browser still owns the snapshot it originally loaded.
                    lastSnapshot = null;
                    if (lastStatus is not (KuaishouOperatorLoginStatus.LoggedOut or KuaishouOperatorLoginStatus.LogoutNewerStateKept))
                        Report(KuaishouOperatorLoginStatus.ScanRequired);
                }
                wasOnLoginPage = onLoginPage;

                var ready = lists.Reader.TryRead(out var list);
                if (ready)
                {
                    retryAt = null;
                    retries = 0;
                }
                else if (retryAt <= DateTime.UtcNow && !onLoginPage)
                {
                    retryAt = null;
                    list = (true, handledLogoutVersion, null);
                    ready = true;
                }

                if (ready && list.LogoutVersion == handledLogoutVersion)
                {
                    if (!list.MatchesPortal)
                    {
                        if (!saved) Report(KuaishouOperatorLoginStatus.OtherPortalOpened);
                    }
                    else
                    {
                        string? candidate = null;
                        await TrySaveManagementLoginAsync(async () =>
                        {
                            var state = list.Capture != null ? await list.Capture : null;
                            if (state == null && hasPages)
                                state = persist == null ? await context.StorageStateAsync() : await CaptureAsync();
                            state ??= retrySnapshot?.Read();
                            if (state == null) return false;
                            retrySnapshot?.Dispose();
                            retrySnapshot = null;
                            if (state == lastSnapshot) return false;
                            if (persist != null) Report(KuaishouOperatorLoginStatus.Verifying);
                            var rejected = verifySnapshot is null
                                ? null : await TryVerifyOperatorAsync(verifySnapshot, state, cancellationToken);
                            if (list.LogoutVersion != confirmation.LogoutVersion || browseOnly?.Invoke() == true) return false;
                            if (rejected is { } reason)
                            {
                                if (reason == KuaishouOperatorLoginStatus.AccountMismatch)
                                    lastSnapshot = state;
                                if (reason == KuaishouOperatorLoginStatus.AccountUnverified && retries < 3)
                                {
                                    if (persist != null) retrySnapshot = new(state);
                                    retryAt = DateTime.UtcNow.AddMilliseconds(500 << retries++);
                                    Report(KuaishouOperatorLoginStatus.RetryingVerification);
                                }
                                else
                                    Report(reason);
                                return false;
                            }
                            candidate = state;
                            return true;
                        }, async () =>
                        {
                            DateTime? written;
                            if (persist != null)
                            {
                                var decision = await persist(candidate!, writeTime,
                                    () => list.LogoutVersion == confirmation.LogoutVersion, cancellationToken);
                                if (decision.Redirected || decision.Stamp == null)
                                {
                                    finish = true;
                                    saved = decision.Redirected;
                                    Report(saved ? KuaishouOperatorLoginStatus.SavedElsewhere : KuaishouOperatorLoginStatus.Cancelled);
                                    return;
                                }
                                written = decision.Stamp;
                            }
                            else
                                written = await KuaishouApiSession.SaveBrowserStateAsync(
                                    authStatePath, candidate!, writeTime, cancellationToken, bindIdentity);
                            lastSnapshot = candidate;
                            if (written is { } stamp)
                            {
                                writeTime = browserStateWriteTime = stamp;
                                saved = true;
                                onSaved?.Invoke(stamp);
                                Report(KuaishouOperatorLoginStatus.Saved);
                            }
                            else
                            {
                                Report(KuaishouOperatorLoginStatus.NewerStateKept);
                            }
                        }, () => context.Pages.Count == 0);
                        if (finish || stopAfterSave && saved) return saved;
                    }
                }

                // React to a confirmed list immediately, even if the user closes the tab soon afterwards.
                waitingForList ??= lists.Reader.WaitToReadAsync().AsTask();
                await Task.WhenAny(waitingForList, Task.Delay(250, cancellationToken));
                if (waitingForList.IsCompleted) waitingForList = null;
            }
        }
        catch (PlaywrightException) when (context.Pages.Count == 0)
        {
            // 关窗时，导航或获取会话快照可能仍在等待浏览器响应。
        }

        finally { retrySnapshot?.Dispose(); }

        cancellationToken.ThrowIfCancellationRequested();
        return saved;
    }

    private static async Task<KuaishouOperatorLoginStatus?> TryVerifyOperatorAsync(
        Func<string, CancellationToken, Task<KuaishouOperatorLoginStatus?>> verify, string state, CancellationToken cancellationToken)
    {
        try
        {
            return await verify(state, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException ||
                                   ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return KuaishouOperatorLoginStatus.AccountUnverified;
        }
    }

    internal static async Task<bool> TrySaveManagementLoginAsync(Func<Task<bool>> check, Func<Task> save, Func<bool> pageClosed)
    {
        try
        {
            if (!await check()) return false;
            await save();
            return true;
        }
        catch (PlaywrightException ex) when (pageClosed() || NavigationInterrupted(ex))
        {
            return false;
        }
    }

    private static bool NavigationInterrupted(PlaywrightException ex) =>
        ex.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("interrupted by another navigation", StringComparison.OrdinalIgnoreCase);

    public async Task ValidateLoginAsync(PublishJob job, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var config = KuaishouPersonalConfig.Load(job);
        var label = job.Platform.DisplayName();
        var timeout = Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000;
        await RunBrowserAsync(config, config.RevenueShareHeadless, async (page, _, _, ct) =>
        {
            progress?.Report($"{label}：正在打开经营者管理平台…");
            await RequireLoginAsync(page, config.EntryUrl, timeout, label, ct);
            progress?.Report($"{label}：经营者管理平台登录态有效。");
        }, cancellationToken);
    }

    public async Task ExecuteAuthenticatedAsync(
        PublishJob job,
        Func<IPage, KuaishouPersonalConfig, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        bool holdUntilClosed = false,
        bool? headless = null,
        bool saveStorageState = true,
        string? entryUrl = null)
    {
        var config = KuaishouPersonalConfig.Load(job);
        var label = job.Platform.DisplayName();
        var timeout = Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000;
        await RunBrowserAsync(config, headless ?? config.RevenueShareHeadless, async (page, context, _, ct) =>
        {
            await RequireLoginAsync(page, entryUrl ?? config.EntryUrl, timeout, label, ct);
            await action(page, config, ct);
            if (holdUntilClosed)
            {
                while (!ct.IsCancellationRequested && context.Pages.Count > 0)
                    await Task.Delay(500, ct);
            }
        }, cancellationToken, saveStorageState: saveStorageState);
    }

    /// <summary>
    /// 每部剧上传各自打开一个浏览器。登录、统计、上架和补传也各自打开独立浏览器。
    /// </summary>
    public Task ExecuteUploadAsync(
        PublishJob job,
        Func<IPage, KuaishouPersonalConfig, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null) =>
        ExecuteUploadAsync(job, action, cancellationToken, progress, null);

    internal async Task ExecuteUploadAsync(PublishJob job,
        Func<IPage, KuaishouPersonalConfig, CancellationToken, Task> action,
        CancellationToken cancellationToken, IProgress<string>? progress, KuaishouPersonalConfig? verifiedConfig)
    {
        var config = verifiedConfig ?? KuaishouPersonalConfig.Load(job);
        var label = job.Platform.DisplayName();
        var timeout = Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000;
        progress?.Report($"{label}：正在打开上传浏览器。");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await RunBrowserAsync(config, config.RevenueShareHeadless, async (page, _, _, ct) =>
            {
                if (verifiedConfig is null)
                    await RequireLoginAsync(page, config.EntryUrl, timeout, label, ct);
                else
                {
                    // Reuse the verified cookies. A redirect to passport interrupts any pending page waits.
                    page.FrameNavigated += (_, frame) =>
                    {
                        if (frame.ParentFrame is null && IsLoginPage(frame.Url)) lifetime.Cancel();
                    };
                    page.Response += (_, response) =>
                    {
                        if (response.Status == 401 && response.Url.StartsWith(KuaishouApiSession.Origin + "/rest/", StringComparison.OrdinalIgnoreCase))
                            lifetime.Cancel();
                    };
                    await OpenEntryAsync(page, config.EntryUrl, timeout);
                    ct.ThrowIfCancellationRequested();
                }
                await action(page, config, ct);
            }, lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{label}登录态无效，请先扫码登录。");
        }
    }

    private async Task RunBrowserAsync(
        KuaishouPersonalConfig config,
        bool headless,
        Func<IPage, IBrowserContext, DateTime, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        bool allowInvalidStateFallback = false,
        bool saveStorageState = true, IProgress<KuaishouOperatorLoginStatus>? loginProgress = null)
    {
        var runtime = await _runtimeService.InspectAsync(cancellationToken);
        if (!runtime.IsReady) throw new InvalidOperationException(runtime.Message);
        _runtimeService.ConfigureEnvironment(runtime);
        using var playwright = await _runtimeService.CreatePlaywrightAsync(runtime, cancellationToken);
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = runtime.BrowserExecutablePath,
            Headless = headless,
            Args = headless
                ? ["--disable-blink-features=AutomationControlled", "--no-sandbox", "--start-maximized", "--disable-site-isolation-trials", "--disable-gpu"]
                : ["--disable-blink-features=AutomationControlled", "--no-sandbox", "--start-maximized", "--disable-site-isolation-trials"],
        });
        KuaishouBrowserIdentity.Fallback = KuaishouBrowserIdentity.FromVersion(browser.Version);
        IBrowserContext? context = null;
        try
        {
            var options = new BrowserNewContextOptions { ViewportSize = headless ? new ViewportSize { Width = 1920, Height = 1030 } : ViewportSize.NoViewport };
            var expectedWriteTime = File.GetLastWriteTimeUtc(config.SessionAuthStatePath);
            if (File.Exists(config.SessionAuthStatePath)) options.StorageStatePath = config.SessionAuthStatePath;
            if (options.StorageStatePath is null)
                loginProgress?.Report(KuaishouOperatorLoginStatus.StateMissing);
            context = await CreateContextAsync(browser, options, allowInvalidStateFallback, loginProgress);
            await context.AddInitScriptAsync(KuaishouBrowserIdentity.CaptureScript);
            var page = await context.NewPageAsync();
            var succeeded = false;
            // 停止只取消令牌。关掉浏览器，进行中的页面动作才会返回，上传槽才能放开。
            using var closeOnCancel = cancellationToken.UnsafeRegister(static state =>
            {
                if (state is IBrowser openBrowser)
                    RequestBrowserClose(openBrowser);
            }, browser);
            try
            {
                await action(page, context, expectedWriteTime, cancellationToken);
                succeeded = true;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                if (ex is OperationCanceledException)
                    throw;
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && config.KeepBrowserOpenOnFailure && !headless
                && !KuaishouQueueSessionManager.IsExpired(ex))
            {
                while (!cancellationToken.IsCancellationRequested && context.Pages.Count > 0)
                    await Task.Delay(500, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                throw;
            }
            finally
            {
                try
                {
                    if (saveStorageState && succeeded && !page.IsClosed && !IsLoginPage(page.Url))
                        await KuaishouApiSession.SaveBrowserStateAsync(config.SessionAuthStatePath,
                            await context.StorageStateAsync(), expectedWriteTime, cancellationToken);
                }
                catch { /* 登录态保存失败由下次校验暴露。 */ }
            }
        }
        finally
        {
            if (context is not null)
            {
                try { await context.CloseAsync(); }
                catch { /* 停止时浏览器可能已经关掉。 */ }
            }

            try { await browser.CloseAsync(); }
            catch { /* 停止时浏览器可能已经关掉。 */ }
        }
    }

    private static void RequestBrowserClose(IBrowser browser) => _ = CloseBrowserQuietlyAsync(browser);

    private static async Task CloseBrowserQuietlyAsync(IBrowser browser)
    {
        try
        {
            await browser.CloseAsync().ConfigureAwait(false);
        }
        catch
        {
            // 浏览器已经退出。
        }
    }

    internal static async Task<IBrowserContext> CreateContextAsync(IBrowser browser, BrowserNewContextOptions options,
        bool allowInvalidStateFallback, IProgress<KuaishouOperatorLoginStatus>? loginProgress = null)
    {
        var path = options.StorageStatePath;
        try
        {
            if (path is not null)
            {
                // 读取完整快照，允许正在退出的上传浏览器替换登录态文件。
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(stream);
                options.StorageState = await reader.ReadToEndAsync();
            }
            options.StorageStatePath = null;
            return await browser.NewContextAsync(options);
        }
        catch when (allowInvalidStateFallback && path is not null)
        {
            options.StorageStatePath = null;
            loginProgress?.Report(KuaishouOperatorLoginStatus.StateUnreadable);
            options.StorageState = null;
            return await browser.NewContextAsync(options);
        }
    }

    private static Task<IResponse?> OpenEntryAsync(IPage page, string entryUrl, int timeout) =>
        page.GotoAsync(entryUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout });

    internal static async Task RequireLoginAsync(
        IPage page, string entryUrl, int timeout, string label, CancellationToken cancellationToken)
    {
        using var confirmation = new ContentListConfirmation(page, stopAtLoginPage: true);
        await OpenEntryAsync(page, entryUrl, timeout);
        bool authenticated;
        try
        {
            authenticated = await confirmation.Result.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException($"{label}未能通过内容列表接口确认登录，请检查网络或打开经营者管理平台查看。", ex);
        }

        if (!authenticated || IsLoginPage(page.Url))
            throw new InvalidOperationException($"{label}登录态无效，请先扫码登录。");
    }

    private static bool IsLoginPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        KuaishouPassTokenLogin.IsPassportLogin(uri);

    internal sealed class ContentListConfirmation : IDisposable
    {
        private static readonly Uri ContentListUri = new(KuaishouShelfApi.ListUrl);
        private const string LogoutPath = "/rest/infra/n/logout";
        private const string LogoutSid = "sid=kuaishou.cebp.skit";
        private readonly IPage _page;
        private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly IBrowserContext? _managementContext;
        private readonly Action<Uri, int>? _onListReady;
        private int _logoutVersion;

        public ContentListConfirmation(IPage page, bool stopAtLoginPage = false, IBrowserContext? managementContext = null,
            Action<Uri, int>? onListReady = null)
        {
            _page = page;
            _managementContext = managementContext;
            _onListReady = onListReady;
            if (_managementContext is not null) _managementContext.Response += OnResponse;
            else _page.Response += OnResponse;
            if (stopAtLoginPage)
                _page.FrameNavigated += OnFrameNavigated;
        }

        public Task<bool> Result => _result.Task;
        public int LogoutVersion => Volatile.Read(ref _logoutVersion);

        private void OnResponse(object? sender, IResponse response)
        {
            if (!response.Ok || !Uri.TryCreate(response.Url, UriKind.Absolute, out var uri) ||
                uri.Scheme != ContentListUri.Scheme || uri.Authority != ContentListUri.Authority)
                return;

            if (_managementContext is not null && uri.AbsolutePath == LogoutPath && response.Status == 200 &&
                uri.Query.TrimStart('?').Split('&').Contains(LogoutSid, StringComparer.Ordinal))
            {
                Interlocked.Increment(ref _logoutVersion);
                return;
            }

            if ((_onListReady is not null || !_result.Task.IsCompleted) &&
                (uri.AbsolutePath == ContentListUri.AbsolutePath || uri.AbsolutePath == KuaishouNativeDraftClient.ListPath))
                _ = ReadResultAsync(response, uri, LogoutVersion);
        }

        private async Task ReadResultAsync(IResponse response, Uri uri, int logoutVersion)
        {
            try
            {
                using var body = JsonDocument.Parse(await response.BodyAsync());
                var root = body.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("result", out _) && KuaishouSeriesDraft.IsSuccess(root) &&
                    root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("data", out var rows) && rows.ValueKind == JsonValueKind.Array)
                {
                    if (_onListReady is null)
                        _result.TrySetResult(true);
                    else if (logoutVersion == LogoutVersion)
                        _onListReady(uri, logoutVersion);
                }
            }
            catch (Exception ex) when (ex is PlaywrightException or JsonException)
            {
                // 空响应、非 JSON 和重定向期间不完整的响应均不能确认登录。
            }
        }

        private void OnFrameNavigated(object? sender, IFrame frame)
        {
            if (frame.ParentFrame is null && IsLoginPage(frame.Url))
                _result.TrySetResult(false);
        }

        public void Dispose()
        {
            if (_managementContext is not null) _managementContext.Response -= OnResponse;
            else _page.Response -= OnResponse;
            _page.FrameNavigated -= OnFrameNavigated;
        }
    }
}
