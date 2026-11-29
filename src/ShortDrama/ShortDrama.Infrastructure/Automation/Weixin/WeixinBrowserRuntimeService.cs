using Microsoft.Playwright;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;

namespace ShortDrama.Infrastructure.Automation.Weixin;

public sealed class WeixinBrowserRuntimeService : IWeixinBrowserRuntimeService
{
    public Task<WeixinBrowserRuntimeStatus> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var browserRoot = ResolveBrowserRoot();
        if (browserRoot is not null)
        {
            var playwrightExecutablePath = ResolveChromiumExecutable(browserRoot);
            if (playwrightExecutablePath is not null)
            {
                return Task.FromResult(new WeixinBrowserRuntimeStatus(
                    IsReady: true,
                    BrowserType: "chromium",
                    BrowserRootDirectory: browserRoot,
                    BrowserExecutablePath: playwrightExecutablePath,
                    Message: $"Detected Playwright Chromium runtime: {playwrightExecutablePath}",
                    NeedsInstall: false));
            }
        }

        var localBrowser = ResolveLocalBrowserExecutable();
        if (localBrowser is not null)
        {
            return Task.FromResult(new WeixinBrowserRuntimeStatus(
                IsReady: true,
                BrowserType: localBrowser.Type,
                BrowserRootDirectory: null,
                BrowserExecutablePath: localBrowser.Path,
                Message: $"已检测到本机浏览器({localBrowser.DisplayName})：{localBrowser.Path}",
                NeedsInstall: false));
        }

        if (browserRoot is null)
        {
            return Task.FromResult(new WeixinBrowserRuntimeStatus(
                IsReady: false,
                BrowserType: "chromium",
                BrowserRootDirectory: WeixinRuntimePaths.DefaultPlaywrightBrowserDirectory,
                BrowserExecutablePath: null,
                Message: $"未找到 Playwright Chromium 运行时。建议安装到 {WeixinRuntimePaths.DefaultPlaywrightBrowserDirectory}",
                NeedsInstall: true));
        }

        var executablePath = ResolveChromiumExecutable(browserRoot);
        return Task.FromResult(new WeixinBrowserRuntimeStatus(
            IsReady: executablePath is not null,
            BrowserType: "chromium",
            BrowserRootDirectory: browserRoot,
            BrowserExecutablePath: executablePath,
            Message: executablePath is null
                ? $"检测到 Playwright 浏览器目录，但未找到 Chromium 可执行文件: {browserRoot}"
                : $"已检测到 Chromium 运行时: {executablePath}",
            NeedsInstall: executablePath is null));
    }

    public Task<WeixinBrowserRuntimeStatus> InspectInstalledEdgeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var edge = ResolveLocalEdgeExecutable();
        if (edge is not null)
        {
            return Task.FromResult(new WeixinBrowserRuntimeStatus(
                IsReady: true,
                BrowserType: edge.Type,
                BrowserRootDirectory: null,
                BrowserExecutablePath: edge.Path,
                Message: $"已检测到本机 Microsoft Edge：{edge.Path}",
                NeedsInstall: false));
        }

        return Task.FromResult(new WeixinBrowserRuntimeStatus(
            IsReady: false,
            BrowserType: "msedge",
            BrowserRootDirectory: null,
            BrowserExecutablePath: null,
            Message: "未找到本机 Microsoft Edge，请先安装 Edge 后再运行素材发布。",
            NeedsInstall: true));
    }

    public void ConfigureEnvironment(WeixinBrowserRuntimeStatus status)
    {
        if (string.IsNullOrWhiteSpace(status.BrowserRootDirectory) &&
            !string.IsNullOrWhiteSpace(status.BrowserExecutablePath))
        {
            return;
        }

        var browserRoot = !string.IsNullOrWhiteSpace(status.BrowserRootDirectory)
            ? status.BrowserRootDirectory
            : WeixinRuntimePaths.ResolveExistingPlaywrightBrowserDirectory() ?? WeixinRuntimePaths.DefaultPlaywrightBrowserDirectory;

        Environment.SetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH", browserRoot);
    }

    public async Task<IPlaywright> CreatePlaywrightAsync(CancellationToken cancellationToken)
    {
        var status = await InspectAsync(cancellationToken);
        return await CreatePlaywrightAsync(status, cancellationToken);
    }

    public async Task<IPlaywright> CreatePlaywrightAsync(
        WeixinBrowserRuntimeStatus status,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ConfigureEnvironment(status);
        return await Playwright.CreateAsync();
    }

    private static string? ResolveBrowserRoot()
    {
        var configured = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return Path.GetFullPath(configured);
        }

        return WeixinRuntimePaths.ResolveExistingPlaywrightBrowserDirectory();
    }

    private static string? ResolveChromiumExecutable(string browserRoot)
    {
        var chromiumDirs = Directory.EnumerateDirectories(browserRoot, "chromium-*", SearchOption.TopDirectoryOnly)
            .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var chromiumDir in chromiumDirs)
        {
            foreach (var candidate in WeixinRuntimePaths.GetChromiumExecutableCandidates(chromiumDir))
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static LocalBrowserExecutable? ResolveLocalBrowserExecutable()
    {
        foreach (var candidate in EnumerateLocalBrowserCandidates())
        {
            if (!string.IsNullOrWhiteSpace(candidate.Path) && File.Exists(candidate.Path))
            {
                return candidate with { Path = Path.GetFullPath(candidate.Path) };
            }
        }

        return null;
    }

    private static LocalBrowserExecutable? ResolveLocalEdgeExecutable()
    {
        foreach (var candidate in EnumerateLocalBrowserCandidates().Where(candidate => candidate.Type == "msedge"))
        {
            if (!string.IsNullOrWhiteSpace(candidate.Path) && File.Exists(candidate.Path))
            {
                return candidate with { Path = Path.GetFullPath(candidate.Path) };
            }
        }

        var pathEdge = ResolveExecutableFromPath("msedge.exe");
        return string.IsNullOrWhiteSpace(pathEdge)
            ? null
            : new LocalBrowserExecutable("msedge", "Edge", pathEdge);
    }

    private static IEnumerable<LocalBrowserExecutable> EnumerateLocalBrowserCandidates()
    {
        if (OperatingSystem.IsMacOS())
        {
            foreach (var root in new[] { "/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications") })
            {
                yield return new("chrome", "Chrome", Path.Combine(root, "Google Chrome.app/Contents/MacOS/Google Chrome"));
                yield return new("msedge", "Edge", Path.Combine(root, "Microsoft Edge.app/Contents/MacOS/Microsoft Edge"));
            }
            yield break;
        }
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        yield return new LocalBrowserExecutable(
            "msedge",
            "Edge",
            Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"));
        yield return new LocalBrowserExecutable(
            "msedge",
            "Edge",
            Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"));
        yield return new LocalBrowserExecutable(
            "msedge",
            "Edge",
            Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"));
        yield return new LocalBrowserExecutable(
            "chrome",
            "Chrome",
            Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"));
        yield return new LocalBrowserExecutable(
            "chrome",
            "Chrome",
            Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"));
        yield return new LocalBrowserExecutable(
            "chrome",
            "Chrome",
            Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe"));
    }

    private static string? ResolveExecutableFromPath(string executableName)
    {
        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return null;
        }

        foreach (var directory in pathValue.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(directory.Trim(), executableName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private sealed record LocalBrowserExecutable(string Type, string DisplayName, string Path);
}
