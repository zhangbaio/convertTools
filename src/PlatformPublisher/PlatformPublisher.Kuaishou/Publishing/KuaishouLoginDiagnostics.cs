using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Playwright;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Services;
using ShortDrama.Infrastructure.Automation.Weixin;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed class KuaishouLoginDiagnostics : IAsyncDisposable
{
    internal sealed record Result(string File, string Api, string Browser, string Advice);
    private readonly WeixinBrowserRuntimeService _runtime = new();
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    internal static string EnvironmentReport()
    {
        var mode = AppContext.GetData("Yunfan.ClientWorkspace.Root") is string ? "独立目录" : "原目录";
        var lines = new List<string>
        {
            $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}  ·  {mode}  ·  客户端 {Assembly.GetEntryAssembly()?.GetName().Version}",
        };
        var proxy = new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }.Any(key =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)));
        lines.Add(proxy ? "已设置代理环境变量" : "未设置代理环境变量");
        foreach (var assembly in new[] { typeof(KuaishouLoginDiagnostics).Assembly, typeof(IPlaywright).Assembly,
                     typeof(WeixinBrowserRuntimeService).Assembly })
        {
            var hash = "不可用";
            try
            {
                using var stream = File.OpenRead(assembly.Location);
                hash = Convert.ToHexString(SHA256.HashData(stream));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            lines.Add($"{assembly.GetName().Name} {assembly.GetName().Version}  SHA256 {hash}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal static string? HistoricalRootOverride { get; set; }

    internal static string HistoricalRoot =>
        string.IsNullOrWhiteSpace(HistoricalRootOverride) ? PlatformPublisherPaths.HistoricalDataRoot : HistoricalRootOverride;

    internal static (string Summary, bool CanProbe, int Count, int Expired) Inspect(string state, long now)
    {
        using var json = JsonDocument.Parse(state);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cookies", out var cookies) ||
            cookies.ValueKind != JsonValueKind.Array)
            return ("缺少 Cookie 列表", false, 0, 0);
        int count = 0, expired = 0;
        foreach (var cookie in cookies.EnumerateArray())
        {
            if (cookie.ValueKind != JsonValueKind.Object ||
                !cookie.TryGetProperty("domain", out var domain) || domain.ValueKind != JsonValueKind.String ||
                !cookie.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !cookie.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                return ("Cookie 格式异常", false, 0, 0);
            var host = domain.GetString()!.TrimStart('.');
            if (!(host.Equals("kuaishou.com", StringComparison.OrdinalIgnoreCase) ||
                  host.Equals("kdj.kuaishou.com", StringComparison.OrdinalIgnoreCase)) ||
                string.IsNullOrEmpty(name.GetString()) || string.IsNullOrEmpty(value.GetString())) continue;
            count++;
            if (cookie.TryGetProperty("expires", out var expiry) && expiry.ValueKind == JsonValueKind.Number &&
                expiry.TryGetDouble(out var seconds) && seconds > 0 && seconds <= now) expired++;
        }
        return ($"平台 Cookie {count} 个，已过期 {expired} 个", count > expired, count, expired);
    }

    internal static string DescribeEmptyWorkspace()
    {
        if (AppContext.GetData("Yunfan.ClientWorkspace.Root") is not string)
            return "当前工作区没有快手账号。";
        return HistoricalPresenceOf() switch
        {
            HistoricalKind.Login => "当前是独立空工作区，没有快手账号。账号和登录态还在更新前的目录。重新启动后选择「备份并沿用旧数据」。",
            HistoricalKind.Accounts => "当前是独立空工作区，没有快手账号。更新前的目录还有账号清单，没有登录文件。",
            _ => "当前工作区没有快手账号，更新前的目录也没有。"
        };
    }

    internal async Task<Result> CheckAsync(PublishJob job, bool online, CancellationToken ct)
    {
        var file = "账号配置";
        try
        {
            var path = KuaishouPersonalConfig.ReadAuthStatePath(job);
            var config = KuaishouPersonalConfig.ReadPortableConfigSource(job);
            var expected = KuaishouOperatorIdentity.FromConfiguration(config.KuaishouId,
                string.IsNullOrWhiteSpace(config.KuaishouNickname) ? job.AccountName : config.KuaishouNickname);
            var standard = KuaishouPersonalConfig.DefaultStatePath(job);
            var info = new FileInfo(path);
            var useDefault = string.Equals(info.FullName, Path.GetFullPath(standard),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            file = (useDefault ? "默认路径" : File.Exists(standard) ? "配置路径，另有默认文件" : "配置路径")
                + (expected.UserId.Length == 0 ? " · 未绑定 UID" : " · 已绑定 UID");
            var previous = FindHistorical(job, path);
            if (!info.Exists)
            {
                file += " · 当前目录：未找到";
                file += previous is null ? " · 更新前目录：未找到" : " · " + DescribeSnapshot(previous);
                return new(file, "—", "—", previous is null
                    ? "未找到文件。当前目录和更新前目录都没有登录文件，需要重新扫码或用账号密码登录。"
                    : LeftoverAdvice());
            }
            var size = info.Length;
            var stamp = info.LastWriteTimeUtc;
            file += $" · {size} B · {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}";
            if (size == 0 || size > 16 * 1024 * 1024)
                return new(file, "—", "—", size == 0 ? "文件为空" : "文件超过 16 MB，已跳过");
            var state = await File.ReadAllTextAsync(path, ct);
            var check = Inspect(state, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            file += " · 当前目录：" + check.Summary;
            if (previous is not null)
                file += " · " + DescribeSnapshot(previous);
            if (!check.CanProbe)
                return new(file, "—", "—", check.Count > 0 && check.Expired >= check.Count
                    ? "登录文件还在，Cookie 已过期。"
                    : "没有可用的平台 Cookie，请核对登录文件");
            if (!online) return new(file, "未验证", "未验证", "本地检查完成，联网后可确认登录状态");

            var api = await ProbeApiAsync(state, expected, ct);
            var browser = await ProbeBrowserAsync(state, ct);
            var advice = Explain(api, browser);
            info.Refresh();
            if (!info.Exists || stamp != info.LastWriteTimeUtc || size != info.Length)
                advice = "检测期间文件发生变化，请重新检测";
            return new(file, api, browser, advice);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new(file, "—", "—", ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "未找到文件，请核对工作区及账号路径",
                UnauthorizedAccessException => "读取权限不足",
                JsonException => "JSON 格式损坏",
                IOException => "文件读取失败",
                _ => "读取异常 · " + ex.GetType().Name,
            });
        }
    }

    internal static string Explain(string api, string browser)
    {
        if (api == "在线 · 昵称不同") return "未绑定 UID，昵称核验可能阻止扫码保存，请核对发布配置";
        if (api == "UID 不匹配") return "请核对绑定账号，暂勿发布";
        if (browser == "未载入 Cookie") return "浏览器未载入适用于新平台入口的 Cookie";
        if (browser == "加载失败") return "浏览器无法加载快照，请核对文件格式和浏览器版本";
        if (api == "在线" && browser == "在线") return "接口和新平台均可用";
        if (api == "未登录" && browser == "登录页") return "两端均未登录，快手已拒绝这份登录态，请重新扫码或用账号密码登录。";
        if (browser == "在线") return "网页可用，请检查接口请求及网络代理";
        if (api == "在线") return "接口可用，请检查新平台页面和浏览器环境";
        return "未能确认，请检查网络、代理和浏览器环境";
    }

    private static async Task<string> ProbeApiAsync(string state, KuaishouOperatorIdentity expected, CancellationToken ct)
    {
        try
        {
            var cookies = new CookieContainer();
            if (KuaishouAuthCookies.AddFromState(cookies, state) == 0) return "未载入 Cookie";
            using var http = KuaishouApiSession.CreateClient(new HttpClientHandler
                { CookieContainer = cookies, AllowAutoRedirect = false }, null, KuaishouBrowserIdentity.FromState(state));
            http.Timeout = TimeSpan.FromSeconds(8);
            using var response = await http.GetAsync(KuaishouApiSession.OperatorIdentityUrl, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var status = KuaishouApiSession.AssessDispatchLoginResponse(response.StatusCode, response.Headers.Location, body);
            if (status == KuaishouDispatchLoginState.Expired) return "未登录";
            if (status != KuaishouDispatchLoginState.Verified) return $"未确认 HTTP {(int)response.StatusCode}";
            var profile = KuaishouOperatorIdentity.Parse(body)!;
            if (expected.UserId.Length == 0 && expected.Nickname.Length > 0 &&
                profile.Nickname.Length > 0 && !profile.Matches(expected)) return "在线 · 昵称不同";
            if (expected.UserId.Length > 0 && profile.UserId.Length == 0) return "未返回 UID";
            return expected.UserId.Length > 0 && !profile.Matches(expected) ? "UID 不匹配" : "在线";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "超时"; }
        catch (HttpRequestException ex) { return "连接失败 · " + ex.HttpRequestError; }
        catch (JsonException) { return "响应格式异常"; }
    }

    internal string BrowserVersion => _browser?.Version ?? "未启动";

    private async Task<string> ProbeBrowserAsync(string state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var phase = "启动失败";
        try
        {
            if (_browser is null)
            {
                var runtime = await _runtime.InspectAsync(ct);
                if (!runtime.IsReady) return "浏览器不可用";
                _runtime.ConfigureEnvironment(runtime);
                _playwright ??= await _runtime.CreatePlaywrightAsync(runtime, ct);
                _browser = await _playwright.Chromium.LaunchAsync(new()
                    { ExecutablePath = runtime.BrowserExecutablePath, Headless = true, Timeout = 15000 });
            }
            phase = "加载失败";
            await using var context = await _browser.NewContextAsync(new() { StorageState = state });
            phase = "页面访问失败";
            var loaded = await context.CookiesAsync(new[] { KuaishouNativeDraftClient.EntryUrl });
            if (loaded.Count == 0) return "未载入 Cookie";
            return await CheckPortalAsync(context, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TimeoutException) { return "超时"; }
        catch (Exception) { return phase; }
    }

    internal static async Task<string> CheckPortalAsync(IBrowserContext context, CancellationToken ct)
    {
        var page = await context.NewPageAsync();
        using var confirmation = new KuaishouPersonalSessionService.ContentListConfirmation(page, stopAtLoginPage: true);
        await page.GotoAsync(KuaishouNativeDraftClient.EntryUrl,
            new() { WaitUntil = WaitUntilState.Commit, Timeout = 10000 }).WaitAsync(ct);
        return await confirmation.Result.WaitAsync(TimeSpan.FromSeconds(12), ct) ? "在线" : "登录页";
    }

    private static string? FindHistorical(PublishJob job, string currentPath)
    {
        var current = Path.GetFullPath(currentPath);
        foreach (var candidate in KuaishouPersonalConfig.HistoricalAuthStatePaths(job, HistoricalRoot))
        {
            var full = Path.GetFullPath(candidate);
            if (string.Equals(full, current, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                continue;
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static string DescribeSnapshot(string path)
    {
        try
        {
            var check = Inspect(File.ReadAllText(path), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return $"更新前目录：{check.Summary} · {File.GetLastWriteTime(path):yyyy-MM-dd HH:mm:ss}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "更新前目录：无法读取";
        }
    }

    private static string LeftoverAdvice() =>
        AppContext.GetData("Yunfan.ClientWorkspace.Root") is string
            ? "登录态留在更新前的目录，当前工作区没有载入。重新启动后选择「备份并沿用旧数据」。"
            : "当前目录没有登录文件，更新前的目录里还有。";

    private enum HistoricalKind { None, Accounts, Login }

    private static HistoricalKind HistoricalPresenceOf()
    {
        if (HasHistoricalLoginFile()) return HistoricalKind.Login;
        var accounts = Path.Combine(HistoricalRoot, "publish-accounts.json");
        if (!File.Exists(accounts)) return HistoricalKind.None;
        try
        {
            var text = File.ReadAllText(accounts).Trim();
            return text is "" or "[]" or "{}" ? HistoricalKind.None : HistoricalKind.Accounts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return HistoricalKind.None;
        }
    }

    private static bool HasHistoricalLoginFile()
    {
        foreach (var edition in new[] { "kuaishou-personal", "kuaishou-enterprise" })
        {
            var folder = Path.Combine(HistoricalRoot, edition, "accounts");
            if (!Directory.Exists(folder)) continue;
            try
            {
                foreach (var account in Directory.EnumerateDirectories(folder))
                    if (Directory.EnumerateFiles(account, "*auth_state.json").Any()) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        try { if (_browser is not null) await _browser.CloseAsync(); }
        finally { _playwright?.Dispose(); }
    }
}
