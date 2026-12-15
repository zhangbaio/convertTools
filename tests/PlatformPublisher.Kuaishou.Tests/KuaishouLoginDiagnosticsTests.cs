using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouLoginDiagnosticsTests
{
    [Theory]
    [InlineData(".kuaishou.com", -1, true)]
    [InlineData("kdj.kuaishou.com", 101, true)]
    [InlineData(".kuaishou.com", 99, false)]
    [InlineData("evil-kuaishou.com", 101, false)]
    [InlineData("kuaishou.com.invalid", 101, false)]
    public void ChecksDomainAndExpirationWithoutPrintingSecrets(string domain, int expires, bool usable)
    {
        var state = JsonSerializer.Serialize(new { cookies = new[] { new { domain, expires, name = "secretKey", value = "secretValue" } } });
        var result = KuaishouLoginDiagnostics.Inspect(state, 100);
        Assert.Equal(usable, result.CanProbe);
        Assert.DoesNotContain("secret", result.Summary);
    }

    [Theory]
    [InlineData("在线 · 昵称不同", "在线", "昵称核验")]
    [InlineData("在线", "登录页", "浏览器环境")]
    [InlineData("超时", "在线", "网络代理")]
    [InlineData("未登录", "登录页", "两端均未登录")]
    [InlineData("UID 不匹配", "在线", "暂勿发布")]
    [InlineData("在线", "加载失败", "文件格式")]
    [InlineData("超时", "超时", "未能确认")]
    public void ClassifiesIndependentSignals(string api, string browser, string advice) =>
        Assert.Contains(advice, KuaishouLoginDiagnostics.Explain(api, browser));

    [Theory]
    [InlineData(null, "未找到文件")]
    [InlineData("", "文件为空")]
    [InlineData("not json", "JSON 格式损坏")]
    [InlineData("""{"cookies":[]}""", "没有可用")]
    [InlineData("""{"cookies":[{"domain":".kuaishou.com","name":"demo","value":"secret"}]}""", "本地检查完成")]
    public async Task OfflineCheckUsesConfiguredPathWithoutWritingOrLeakingData(string? data, string message)
    {
        var root = Directory.CreateTempSubdirectory("private-test-");
        try
        {
            var file = Path.Combine(root.FullName, "secret-login.json");
            var job = new PublishJob { AccountId = root.Name, AccountName = "secret-name",
                Platform = PublishPlatform.KuaishouPersonalRevenue, ConfigPath = Path.Combine(root.FullName, "config.json") };
            await File.WriteAllTextAsync(job.ConfigPath, JsonSerializer.Serialize(new KuaishouPersonalConfig
                { AuthStatePath = file, LegacyImportCompleted = true, KuaishouId = "7654321" }));
            if (data != null) await File.WriteAllTextAsync(file, data);
            var stamp = File.GetLastWriteTimeUtc(file);
            await using var service = new KuaishouLoginDiagnostics();
            var result = await service.CheckAsync(job, false, default);
            Assert.Contains(message, result.Advice);
            Assert.Contains("配置路径", result.File);
            Assert.DoesNotContain("secret", result.ToString());
            Assert.DoesNotContain("7654321", result.ToString());
            Assert.DoesNotContain(root.Name, result.ToString());
            Assert.Equal("未启动", service.BrowserVersion);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
            if (data != null) Assert.Equal(data, await File.ReadAllTextAsync(file));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task MissingCurrentFilePointsAtThePreUpdateDirectory()
    {
        var workspace = Directory.CreateTempSubdirectory("workspace-");
        var previous = Directory.CreateTempSubdirectory("previous-");
        var accountId = "studio-" + Guid.NewGuid().ToString("N");
        try
        {
            AppContext.SetData("Yunfan.ClientWorkspace.Root", workspace.FullName);
            KuaishouLoginDiagnostics.HistoricalRootOverride = previous.FullName;
            var kept = Path.Combine(previous.FullName, "kuaishou-personal", "accounts", accountId, "kuaishou_personal_kdj_auth_state.json");
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            await File.WriteAllTextAsync(kept, """{"cookies":[{"domain":".kuaishou.com","expires":-1,"name":"k","value":"kept-secret"}]}""");
            var job = new PublishJob
            {
                AccountId = accountId,
                AccountName = "kept-name",
                Platform = PublishPlatform.KuaishouPersonalRevenue,
                ConfigPath = Path.Combine(workspace.FullName, "config.json")
            };
            await File.WriteAllTextAsync(job.ConfigPath, JsonSerializer.Serialize(new KuaishouPersonalConfig { LegacyImportCompleted = true }));
            await using var service = new KuaishouLoginDiagnostics();
            var result = await service.CheckAsync(job, false, default);
            Assert.Contains("备份并沿用旧数据", result.Advice);
            Assert.Contains("当前目录：未找到", result.File);
            Assert.Contains("更新前目录：平台 Cookie 1 个", result.File);
            Assert.DoesNotContain("kept-secret", result.ToString());
            Assert.DoesNotContain(previous.FullName, result.ToString());
            Assert.DoesNotContain(accountId, result.ToString());
        }
        finally
        {
            AppContext.SetData("Yunfan.ClientWorkspace.Root", null);
            KuaishouLoginDiagnostics.HistoricalRootOverride = null;
            workspace.Delete(true);
            previous.Delete(true);
        }
    }

    [Fact]
    public async Task ExpiredCookiesStayWithTheCurrentFile()
    {
        var root = Directory.CreateTempSubdirectory("expired-");
        var previous = Directory.CreateTempSubdirectory("previous-empty-");
        try
        {
            KuaishouLoginDiagnostics.HistoricalRootOverride = previous.FullName;
            var file = Path.Combine(root.FullName, "login.json");
            var job = new PublishJob
            {
                AccountId = root.Name,
                Platform = PublishPlatform.KuaishouPersonalRevenue,
                ConfigPath = Path.Combine(root.FullName, "config.json")
            };
            await File.WriteAllTextAsync(job.ConfigPath, JsonSerializer.Serialize(new KuaishouPersonalConfig
                { AuthStatePath = file, LegacyImportCompleted = true }));
            await File.WriteAllTextAsync(file, """{"cookies":[{"domain":".kuaishou.com","expires":1,"name":"k","value":"secret-cookie"}]}""");
            await using var service = new KuaishouLoginDiagnostics();
            var result = await service.CheckAsync(job, false, default);
            Assert.Contains("Cookie 已过期", result.Advice);
            Assert.DoesNotContain("secret-cookie", result.ToString());
            Assert.DoesNotContain(root.Name, result.ToString());
        }
        finally
        {
            KuaishouLoginDiagnostics.HistoricalRootOverride = null;
            root.Delete(true);
            previous.Delete(true);
        }
    }

    [Fact]
    public void EmptyWorkspaceNamesThePreUpdateDirectoryWithoutPaths()
    {
        var workspace = Directory.CreateTempSubdirectory("workspace-");
        var previous = Directory.CreateTempSubdirectory("previous-");
        try
        {
            AppContext.SetData("Yunfan.ClientWorkspace.Root", workspace.FullName);
            KuaishouLoginDiagnostics.HistoricalRootOverride = previous.FullName;
            Assert.Contains("更新前的目录也没有", KuaishouLoginDiagnostics.DescribeEmptyWorkspace());

            var kept = Path.Combine(previous.FullName, "kuaishou-enterprise", "accounts", "studio", "kuaishou_enterprise_kdj_auth_state.json");
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            File.WriteAllText(kept, """{"cookies":[]}""");
            var note = KuaishouLoginDiagnostics.DescribeEmptyWorkspace();
            Assert.Contains("账号和登录态还在更新前的目录", note);
            Assert.Contains("备份并沿用旧数据", note);
            Assert.DoesNotContain(previous.FullName, note);

            File.Delete(kept);
            Directory.Delete(Path.GetDirectoryName(kept)!, true);
            File.WriteAllText(Path.Combine(previous.FullName, "publish-accounts.json"), """[{"name":"studio"}]""");
            Assert.Contains("还有账号清单", KuaishouLoginDiagnostics.DescribeEmptyWorkspace());
        }
        finally
        {
            AppContext.SetData("Yunfan.ClientWorkspace.Root", null);
            KuaishouLoginDiagnostics.HistoricalRootOverride = null;
            workspace.Delete(true);
            previous.Delete(true);
        }
    }
}
