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
}
