using System.Text.Json;
using Microsoft.Playwright;
using PlatformPublisher.Common.Models;
using ShortDrama.Infrastructure.Automation.Weixin;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed class KuaishouPersonalSessionService
{
    private readonly WeixinBrowserRuntimeService _runtimeService;
    public KuaishouPersonalSessionService(WeixinBrowserRuntimeService runtimeService) => _runtimeService = runtimeService;

    public async Task<bool> OpenLoginAsync(PublishJob job, CancellationToken cancellationToken)
    {
        var config = KuaishouPersonalConfig.Load(job);
        var timeout = Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000;
        var saved = false;
        await RunBrowserAsync(config, headless: false, async (page, context, ct) =>
        {
            saved = await OpenLoginInContextAsync(page, context, config.EntryUrl, config.SessionAuthStatePath, timeout, ct);
        }, cancellationToken, allowInvalidStateFallback: true, saveStorageState: false);
        return saved;
    }

    internal static async Task<bool> OpenLoginInContextAsync(
        IPage page, IBrowserContext context, string entryUrl, string authStatePath, int timeout,
        CancellationToken cancellationToken)
    {
        using var confirmation = new ContentListConfirmation(page, managementContext: context);
        var saved = false;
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
            while (context.Pages.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!saved && confirmation.Result.IsCompletedSuccessfully)
                {
                    saved = await TrySaveManagementLoginAsync(() => confirmation.Result,
                        () => SaveStorageStateAsync(context, authStatePath, cancellationToken), () => context.Pages.Count == 0);
                }

                var delay = Task.Delay(250, cancellationToken);
                if (confirmation.Result.IsCompleted)
                    await delay;
                else
                    await Task.WhenAny(confirmation.Result, delay);
            }
        }
        catch (PlaywrightException) when (context.Pages.Count == 0)
        {
            // 关窗时，导航或获取会话快照可能仍在等待浏览器响应。
        }

        cancellationToken.ThrowIfCancellationRequested();
        return saved;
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
        await RunBrowserAsync(config, config.RevenueShareHeadless, async (page, _, ct) =>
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
        bool saveStorageState = true)
    {
        var config = KuaishouPersonalConfig.Load(job);
        var label = job.Platform.DisplayName();
        var timeout = Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000;
        await RunBrowserAsync(config, headless ?? config.RevenueShareHeadless, async (page, context, ct) =>
        {
            await RequireLoginAsync(page, config.EntryUrl, timeout, label, ct);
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
    public async Task ExecuteUploadAsync(
        PublishJob job,
        Func<IPage, KuaishouPersonalConfig, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        var config = KuaishouPersonalConfig.Load(job);
        var label = job.Platform.DisplayName();
        var timeout = Math.Clamp(config.LoginTimeoutSeconds, 30, 900) * 1000;
        progress?.Report($"{label}：正在打开上传浏览器。");
        await RunBrowserAsync(config, config.RevenueShareHeadless, async (page, _, ct) =>
        {
            await RequireLoginAsync(page, config.EntryUrl, timeout, label, ct);
            await action(page, config, ct);
        }, cancellationToken);
    }

    private async Task RunBrowserAsync(
        KuaishouPersonalConfig config,
        bool headless,
        Func<IPage, IBrowserContext, CancellationToken, Task> action,
        CancellationToken cancellationToken,
        bool allowInvalidStateFallback = false,
        bool saveStorageState = true)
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
        IBrowserContext? context = null;
        try
        {
            var options = new BrowserNewContextOptions { ViewportSize = headless ? new ViewportSize { Width = 1920, Height = 1030 } : ViewportSize.NoViewport };
            if (File.Exists(config.SessionAuthStatePath)) options.StorageStatePath = config.SessionAuthStatePath;
            context = await CreateContextAsync(browser, options, allowInvalidStateFallback);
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
                await action(page, context, cancellationToken);
                succeeded = true;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                if (ex is OperationCanceledException)
                    throw;
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && config.KeepBrowserOpenOnFailure && !headless)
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
                        await SaveStorageStateAsync(context, config.SessionAuthStatePath, cancellationToken);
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

    private static async Task SaveStorageStateAsync(IBrowserContext context, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = await context.StorageStateAsync();
        var pending = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(pending, state, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("已确认快手登录，但登录态写入失败。", ex);
        }
        finally
        {
            File.Delete(pending);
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

    private static async Task<IBrowserContext> CreateContextAsync(IBrowser browser, BrowserNewContextOptions options,
        bool allowInvalidStateFallback)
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
        uri.Host.Equals("passport.kuaishou.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.TrimEnd('/').Equals("/pc/account/login", StringComparison.Ordinal);

    private sealed class ContentListConfirmation : IDisposable
    {
        private static readonly Uri ContentListUri = new(KuaishouShelfApi.ListUrl);
        private readonly IPage _page;
        private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly IBrowserContext? _managementContext;

        public ContentListConfirmation(IPage page, bool stopAtLoginPage = false, IBrowserContext? managementContext = null)
        {
            _page = page;
            _managementContext = managementContext;
            if (_managementContext is not null) _managementContext.Response += OnResponse;
            else _page.Response += OnResponse;
            if (stopAtLoginPage)
                _page.FrameNavigated += OnFrameNavigated;
        }

        public Task<bool> Result => _result.Task;

        private void OnResponse(object? sender, IResponse response)
        {
            if (!_result.Task.IsCompleted && response.Ok && Uri.TryCreate(response.Url, UriKind.Absolute, out var uri) &&
                uri.Scheme == ContentListUri.Scheme && uri.Authority == ContentListUri.Authority &&
                uri.AbsolutePath == ContentListUri.AbsolutePath)
                _ = ReadResultAsync(response);
        }

        private async Task ReadResultAsync(IResponse response)
        {
            try
            {
                using var body = JsonDocument.Parse(await response.BodyAsync());
                var root = body.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("result", out _) && KuaishouSeriesDraft.IsSuccess(root) &&
                    root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("data", out var rows) && rows.ValueKind == JsonValueKind.Array)
                    _result.TrySetResult(true);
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
