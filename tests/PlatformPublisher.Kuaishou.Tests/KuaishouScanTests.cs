using System.Text;
using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouScanTests : IDisposable
{
    private const string State = """{"cookies":[{"name":"fixture","domain":"kdj.kuaishou.com","value":"test-login"}],"origins":[]}""";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("scan-test-");
    private readonly PublishJob _job;
    private readonly string _path;

    public KuaishouScanTests()
    {
        _path = Path.Combine(_dir.FullName, "state.json");
        _job = new PublishJob { AccountId = _dir.Name, AccountName = "快手账号12",
            Platform = PublishPlatform.KuaishouPersonalRevenue, ConfigPath = Path.Combine(_dir.FullName, "config.json") };
    }

    private void Setup(string uid)
    {
        var config = new KuaishouPersonalConfig { KuaishouNickname = "备注", KuaishouId = uid, AdvertiserId = uid,
            AuthStatePath = _path, LegacyImportCompleted = true };
        File.WriteAllText(_job.ConfigPath, JsonSerializer.Serialize(config));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("5720698539", false)]
    [InlineData("43", true)]
    public async Task ConfirmedScanUpdatesBindingAndProtectsPreviousFile(string uid, bool replace)
    {
        if (!OperatingSystem.IsWindows()) return;
        Setup(uid);
        var old = State.Replace("test-login", "old-login");
        await File.WriteAllTextAsync(_path, old);
        using var scan = new KuaishouScan(new("5720698539", "真实昵称"), _job.Platform, State, () => true);
        var receipt = await scan.SaveAsync(_job, _path, File.GetLastWriteTimeUtc(_path), uid, "备注", replace, default);
        Assert.Equal(File.GetLastWriteTimeUtc(_path), receipt.Stamp);
        Assert.Equal(State, await File.ReadAllTextAsync(_path));
        var stored = KuaishouPersonalConfig.ReadPortableConfigSource(_job);
        Assert.Equal("5720698539", stored.KuaishouId);
        Assert.Equal("5720698539", stored.AdvertiserId);
        Assert.Equal("真实昵称", stored.KuaishouNickname);
        var backup = await File.ReadAllBytesAsync(_path + ".previous.enc");
        Assert.Equal(old, Encoding.UTF8.GetString(new WindowsDataProtector().Unprotect(backup)));
        Assert.DoesNotContain("old-login", Encoding.UTF8.GetString(backup));
        await KuaishouApiSession.ClearBrowserStateAsync(_path, receipt.Stamp, default);
        Assert.False(File.Exists(_path + ".previous.enc"));
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("changed")]
    [InlineData("logout")]
    [InlineData("empty")]
    [InlineData("edition")]
    [InlineData("stale")]
    public async Task InvalidChoicesCannotReplaceTheOriginal(string reason)
    {
        Setup("42");
        var stamp = File.GetLastWriteTimeUtc(_path);
        await File.WriteAllTextAsync(_path, "old");
        using var scan = new KuaishouScan(new("43", "新昵称"),
            reason == "edition" ? PublishPlatform.KuaishouEnterpriseRevenue : _job.Platform,
            reason == "empty" ? """{"cookies":[]}""" : State, () => reason != "logout");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => scan.SaveAsync(_job, _path,
            reason == "stale" ? stamp : File.GetLastWriteTimeUtc(_path), reason == "changed" ? "41" : "42",
            "备注", reason != "conflict", default));
        Assert.Equal("old", await File.ReadAllTextAsync(_path));
        Assert.Equal("42", KuaishouPersonalConfig.ReadPortableConfigSource(_job).KuaishouId);
        Assert.Empty(_dir.GetFiles("*.tmp"));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("42", "备注")]
    public async Task MissingNicknameDoesNotBlockLoginOrEraseExistingName(string uid, string expected)
    {
        if (uid.Length > 0) Setup(uid);
        else await File.WriteAllTextAsync(_job.ConfigPath, JsonSerializer.Serialize(new KuaishouPersonalConfig
            { AuthStatePath = _path, LegacyImportCompleted = true }));
        using var scan = new KuaishouScan(new("42", ""), _job.Platform, State, () => true);
        await scan.SaveAsync(_job, _path, File.GetLastWriteTimeUtc(_path), uid, expected, false, default);
        var config = KuaishouPersonalConfig.ReadPortableConfigSource(_job);
        Assert.Equal(expected, config.KuaishouNickname);
        Assert.Equal("42", config.KuaishouId);
        Assert.Equal(State, await File.ReadAllTextAsync(_path));
    }

    public void Dispose() => _dir.Delete(true);
}
