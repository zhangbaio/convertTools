using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouNicknameTests
{
    private const string Id = "5720698539";

    [Theory]
    [InlineData("""{"userId":5720698539,"name":"5720698539","nickName":"真实昵称"}""", "真实昵称")]
    [InlineData("""{"userId":"5720698539","name":" 5720698539 "}""", "")]
    [InlineData("""{"userId":"5720698539","name":"123456"}""", "123456")]
    [InlineData("""{"userId":"5720698539","name":"普通剧场"}""", "普通剧场")]
    public void IgnoresOnlyExactIdPlaceholder(string data, string expected)
    {
        var identity = KuaishouOperatorIdentity.Parse("{\"result\":1,\"data\":" + data + "}");
        Assert.Equal(Id, identity?.UserId);
        Assert.Equal(expected, identity?.Nickname);
    }

    [Fact]
    public void CreatorFallbackRequiresSameUid()
    {
        var identity = new KuaishouOperatorIdentity(Id, "");
        var json = """{"result":1,"data":{"data":[{"creatorUid":12,"creatorName":"其他账号"},{"creatorUid":5720698539,"creatorName":"同账号"}]}}""";
        Assert.Equal("同账号", identity.CreatorName(json));
        Assert.Empty(identity.CreatorName(json.Replace(Id, "55")));
        Assert.Empty(identity.CreatorName(json.Replace("同账号", Id)));
    }

    [Theory]
    [InlineData(Id, Id, true, true)]
    [InlineData(Id, "", true, true)]
    [InlineData(Id, "已填写的昵称", true, false)]
    [InlineData("123", "123", true, false)]
    [InlineData(Id, Id, false, false)]
    public async Task AutoRepairOnlyTouchesMatchingPlaceholder(string uid, string name, bool current, bool expected)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var job = new PublishJob { AccountId = dir.Name, AccountName = "快手账号12",
                Platform = PublishPlatform.KuaishouPersonalRevenue, ConfigPath = Path.Combine(dir.FullName, "config.json") };
            var path = Path.Combine(dir.FullName, "session.json");
            await File.WriteAllTextAsync(path, "unchanged");
            await File.WriteAllTextAsync(job.ConfigPath, JsonSerializer.Serialize(new KuaishouPersonalConfig
            {
                KuaishouNickname = name, KuaishouId = uid, AdvertiserId = "111", LegacyImportCompleted = true, AuthStatePath = path
            }));
            var stamp = File.GetLastWriteTimeUtc(path);
            var changed = await KuaishouPersonalConfig.RepairNicknameAsync(job, new(Id, "自动昵称"), path,
                current ? stamp : stamp.AddMinutes(-1), default);
            Assert.Equal(expected, changed);
            var config = KuaishouPersonalConfig.ReadPortableConfigSource(job);
            Assert.Equal(expected ? "自动昵称" : name, config.KuaishouNickname);
            Assert.Equal(uid, config.KuaishouId);
            Assert.Equal("111", config.AdvertiserId);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Equal("unchanged", await File.ReadAllTextAsync(path));
        }
        finally { dir.Delete(true); }
    }
}
