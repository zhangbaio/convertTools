using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouVideoDedupTests
{
    [Fact]
    public void ExistingDraftRequiresTheSameVideoBatch()
    {
        var batch = new PublishVideoBatch("template-and-source-version", ["first.mp4"]);
        var state = new KuaishouPersonalUploadState();
        state.BindVideoBatch(batch);
        state.MiniSeriesId = "123";
        state = JsonSerializer.Deserialize<KuaishouPersonalUploadState>(JsonSerializer.Serialize(state))!;

        state.BindVideoBatch(batch);
        Assert.Equal(1, state.VideoBatchEpisodeCount);
        Assert.Contains("旧草稿 1 集，本次成片 2 集", Assert.Throws<InvalidOperationException>(() =>
            state.BindVideoBatch(batch with { Paths = ["first.mp4", "second.mp4"] })).Message);
        Assert.Throws<InvalidOperationException>(() => state.BindVideoBatch(null));
        Assert.Throws<InvalidOperationException>(() => state.BindVideoBatch(batch with { Identity = "changed" }));
        Assert.Throws<InvalidOperationException>(() => new KuaishouPersonalUploadState { MiniSeriesId = "123" }.BindVideoBatch(batch));
    }

    [Fact]
    public async Task UploadUsesTheResegmentedBatchInsteadOfTheOriginalCount()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "短剧信息.txt"), "剧名：测试剧集");
            File.WriteAllText(Path.Combine(root.FullName, "第1集.mp4"), "first original");
            File.WriteAllText(Path.Combine(root.FullName, "第2集.mp4"), "second original");
            var videos = root.CreateSubdirectory(KuaishouSettlementEpisodeVideoService.VideosDirectoryName);
            var merged = Path.Combine(videos.FullName, "第1集.mp4");
            File.WriteAllText(merged, "merged output");
            const string account = "test-account";
            var identity = new string('A', 64);
            File.WriteAllText(Path.Combine(videos.FullName, KuaishouSettlementEpisodeVideoService.DedupManifestName),
                JsonSerializer.Serialize(new KuaishouSettlementEpisodeVideoService.DedupManifest(
                    identity, KuaishouSettlementEpisodeVideoService.BatchAccountKey(account), ["第1集.mp4"])));
            var dataService = new KuaishouPersonalProjectDataService(null!);
            var config = new KuaishouPersonalConfig();

            foreach (var platform in new[] { PublishPlatform.KuaishouPersonalRevenue, PublishPlatform.KuaishouEnterpriseRevenue })
            {
                var job = new PublishJob { AccountId = account, Platform = platform, ProjectDirectory = root.FullName };
                var data = await dataService.ResolveForUploadAsync(job, config, CancellationToken.None);
                Assert.Equal(merged, Assert.Single(data.VideoPaths));
                Assert.Equal(identity, data.VideoBatchIdentity);
                Assert.Equal(merged, KuaishouPersonalEpisodeUploadService.MatchEpisodeFile(data.VideoPaths, 1));
                Assert.Null(KuaishouPersonalEpisodeUploadService.MatchEpisodeFile(data.VideoPaths, 2));
                var checkedDataService = new KuaishouPersonalProjectDataService(null!,
                    validateUploadEpisodeCount: count => count < 2 ? $"实际上传 {count} 集，低于限制" : "");
                var episodeError = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => checkedDataService.ResolveForUploadAsync(job, config, CancellationToken.None));
                Assert.Equal("实际上传 1 集，低于限制", episodeError.Message);
                job.PreparedUploadVideos = new PublishVideoBatch(new string('B', 64), [merged]);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => dataService.ResolveForUploadAsync(job, config, CancellationToken.None));

                job.PreparedUploadVideos = null;
                job.UseOriginalUploadVideos = true;
                var originals = await checkedDataService.ResolveForUploadAsync(job, config, CancellationToken.None);
                Assert.Equal(new[] { Path.Combine(root.FullName, "第1集.mp4"), Path.Combine(root.FullName, "第2集.mp4") },
                    originals.VideoPaths);
                Assert.Empty(originals.VideoBatchIdentity);
            }

            Assert.Equal(2, KuaishouSettlementEpisodeVideoService.ReadSource(root.FullName, root.FullName).Count);
            File.WriteAllText(Path.Combine(videos.FullName, KuaishouSettlementEpisodeVideoService.DedupWritingName), "[]");
            var blocked = new PublishJob { AccountId = account, ProjectDirectory = root.FullName };
            blocked.PreparedUploadVideos = new PublishVideoBatch(identity, [merged]);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => dataService.ResolveForUploadAsync(blocked, config, CancellationToken.None));

            blocked.PreparedUploadVideos = null;
            blocked.UseOriginalUploadVideos = true;
            var bypassed = await dataService.ResolveForUploadAsync(blocked, config, CancellationToken.None);
            Assert.Equal(2, bypassed.VideoPaths.Count);
            Assert.Empty(bypassed.VideoBatchIdentity);
            Assert.True(File.Exists(Path.Combine(videos.FullName, KuaishouSettlementEpisodeVideoService.DedupWritingName)));
            Assert.Equal("merged output", File.ReadAllText(merged));

            File.Delete(Path.Combine(root.FullName, "第1集.mp4"));
            File.Delete(Path.Combine(root.FullName, "第2集.mp4"));
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => dataService.ResolveForUploadAsync(blocked, config, CancellationToken.None));
            Assert.Contains("未找到可上传的原片", failure.Message);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, false)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, true)]
    public async Task UploadWithoutDedupStillUsesTheOriginalBatchOfABoundDraft(PublishPlatform platform, bool historical)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string account = "test-account";
            var identity = new string('A', 64);
            File.WriteAllText(Path.Combine(root.FullName, "短剧信息.txt"), "剧名：测试剧集");
            File.WriteAllText(Path.Combine(root.FullName, "第1集.mp4"), "original video");
            var current = root.CreateSubdirectory(KuaishouSettlementEpisodeVideoService.VideosDirectoryName);
            var batchDirectory = historical
                ? root.CreateSubdirectory(KuaishouSettlementEpisodeVideoService.DedupOutputDirectoryName)
                    .CreateSubdirectory("批次-" + Guid.NewGuid().ToString("N"))
                : current;
            var episode = historical ? "第0001集.mp4" : "第1集.mp4";
            var boundPath = Path.Combine(batchDirectory.FullName, episode);
            File.WriteAllText(boundPath, "validated video bound to the draft");
            File.WriteAllText(Path.Combine(batchDirectory.FullName, KuaishouSettlementEpisodeVideoService.DedupManifestName),
                JsonSerializer.Serialize(new
                {
                    Identity = identity,
                    AccountKey = KuaishouSettlementEpisodeVideoService.BatchAccountKey(account),
                    Files = new[] { episode },
                    EpisodeKeys = new[] { "episode" },
                }));
            if (historical)
                File.WriteAllText(Path.Combine(current.FullName, KuaishouSettlementEpisodeVideoService.DedupWritingName), "[]");

            var documents = new ProjectStateDocumentStore();
            var store = new KuaishouPersonalUploadStateStore(documents);
            await store.SaveAsync(root.FullName, new KuaishouPersonalUploadState
            {
                MiniSeriesId = "100",
                VideoBatchIdentity = identity,
                VideoBatchEpisodeCount = 1,
            }, CancellationToken.None, platform);
            File.Delete(KuaishouPersonalUploadStateStore.GetPath(root.FullName, platform));

            var dataService = new KuaishouPersonalProjectDataService(null!, store);
            var job = new PublishJob
            {
                AccountId = account,
                Platform = platform,
                ProjectDirectory = root.FullName,
                UseOriginalUploadVideos = true,
            };

            var data = await dataService.ResolveForUploadAsync(job, new KuaishouPersonalConfig(), CancellationToken.None);
            Assert.Equal(boundPath, Assert.Single(data.VideoPaths));
            Assert.Equal(identity, data.VideoBatchIdentity);

            File.Delete(boundPath);
            File.WriteAllText(Path.Combine(current.FullName, "第1集.mp4"), "a different batch");
            File.WriteAllText(Path.Combine(current.FullName, KuaishouSettlementEpisodeVideoService.DedupManifestName),
                JsonSerializer.Serialize(new KuaishouSettlementEpisodeVideoService.DedupManifest(
                    new string('B', 64), KuaishouSettlementEpisodeVideoService.BatchAccountKey(account), ["第1集.mp4"])));
            File.Delete(Path.Combine(current.FullName, KuaishouSettlementEpisodeVideoService.DedupWritingName));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                dataService.ResolveForUploadAsync(job, new KuaishouPersonalConfig(), CancellationToken.None));
            Assert.Contains("请恢复原批次后续传", failure.Message);
            Assert.Equal(identity, store.Load(root.FullName, platform).VideoBatchIdentity);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalUploadReadsExistingFilesInOrderAndRejectsEmptyEpisodes(bool emptyEpisode)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "短剧信息.txt"), "剧名：测试剧集");
            var first = Path.Combine(root.FullName, "1.mp4");
            var second = Path.Combine(root.FullName, "2.mp4");
            File.WriteAllText(second, emptyEpisode ? "" : "second");
            File.WriteAllText(first, "first");
            var dataService = new KuaishouPersonalProjectDataService(null!);
            var job = new PublishJob { ProjectDirectory = root.FullName, UseOriginalUploadVideos = true };

            if (emptyEpisode)
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    dataService.ResolveForUploadAsync(job, new KuaishouPersonalConfig(), CancellationToken.None));
                Assert.Contains("第 2 集原片缺失或为空", failure.Message);
            }
            else
            {
                var data = await dataService.ResolveForUploadAsync(job, new KuaishouPersonalConfig(), CancellationToken.None);
                Assert.Equal(new[] { first, second }, data.VideoPaths);
            }

            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "videos")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReadingOriginalsKeepsTheirOrderAndExcludesDedupCache()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var cache = root.CreateSubdirectory(KuaishouSettlementEpisodeVideoService.DedupDirectoryName);
            var published = root.CreateSubdirectory(KuaishouSettlementEpisodeVideoService.DedupOutputDirectoryName)
                .CreateSubdirectory("批次-测试");
            var first = Path.Combine(root.FullName, "第1集.mp4");
            var second = Path.Combine(root.FullName, "第2集.mp4");
            File.WriteAllText(second, "second");
            File.WriteAllText(first, "first");
            File.WriteAllText(Path.Combine(cache.FullName, "第1集.mp4"), "processed");
            File.WriteAllText(Path.Combine(published.FullName, "第0001集.mp4"), "current output");

            var sources = KuaishouSettlementEpisodeVideoService.ReadSource(root.FullName, root.FullName);

            Assert.Equal(new[] { first, second }, sources);
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "videos")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void TemplateSelectionIsSavedPerAccountAndOldConfigurationHasNoSelection()
    {
        var first = JsonSerializer.Deserialize<KuaishouPersonalConfig>("""{"VideoDedupTemplateId":"first-template"}""")!;
        var second = JsonSerializer.Deserialize<KuaishouPersonalConfig>("""{"VideoDedupTemplateId":"second-template"}""")!;
        Assert.Equal("first-template", JsonSerializer.Deserialize<KuaishouPersonalConfig>(JsonSerializer.Serialize(first))!.VideoDedupTemplateId);
        Assert.Equal("second-template", second.VideoDedupTemplateId);
        Assert.Equal("", JsonSerializer.Deserialize<KuaishouPersonalConfig>("{}")!.VideoDedupTemplateId);
    }
}
