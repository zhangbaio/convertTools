using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouNativeDraftTests
{
    [Fact]
    public void BoundDraftTakesPrecedenceOverAccountPreference()
    {
        var config = new KuaishouPersonalConfig { EnterpriseNativeDraft = true };
        var job = new PublishJob { Platform = PublishPlatform.KuaishouEnterpriseRevenue };
        Assert.True(KuaishouNativeDraftUpload.ShouldUse(job, config, new()));
        Assert.False(KuaishouNativeDraftUpload.ShouldUse(job, config, new() { MiniSeriesId = "123" }));
        Assert.False(KuaishouNativeDraftUpload.ShouldUse(job, config, new() { CurrentStage = "submission_pending" }));

        var native = new KuaishouPersonalUploadState { MiniSeriesId = "456", NativeDraft = new() };
        config.EnterpriseNativeDraft = false;
        Assert.True(KuaishouNativeDraftUpload.ShouldUse(job, config, native));
        job.Platform = PublishPlatform.KuaishouPersonalRevenue;
        config.EnterpriseNativeDraft = true;
        Assert.False(KuaishouNativeDraftUpload.ShouldUse(job, config, new()));
    }

    [Fact]
    public async Task RestartPreservesUploadedResourceWithoutInferringEpisodesWereSaved()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new KuaishouPersonalUploadStateStore();
            const PublishPlatform platform = PublishPlatform.KuaishouEnterpriseRevenue;
            await store.SaveAsync(folder.FullName, new()
            {
                Status = "stopped", CurrentStage = "native_episode_upload", MiniSeriesId = "10",
                FirstPageCompleted = true, NativeDraft = new() { FinishedResources = new() { [1] = 20 } },
            }, CancellationToken.None, platform);

            var result = store.Load(folder.FullName, platform);
            Assert.Equal(20, result.NativeDraft!.FinishedResources[1]);
            Assert.False(result.EpisodeInfoCompleted);
            Assert.False(result.VideosUploaded);
            Assert.False(result.ReviewSubmitted);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ProducerIsAnIndependentProjectCreditAndGenderUsesPlatformCodes()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var config = new KuaishouPersonalConfig();
            var fields = Path.Combine(folder.FullName, "kuaishou-enterprise-auto-fill.json");
            File.WriteAllText(fields, """{"screenwriter_info_list":[{"name":"测试编剧","gender":"男"}]}""");
            Assert.Throws<InvalidOperationException>(() => KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            config.Username = "原配置署名";
            config.Gender = "男";
            Assert.Equal(("原配置署名", "male"), KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            File.WriteAllText(Path.Combine(folder.FullName, "短剧信息.txt"), "制片人：项目制片人\n制片人性别：女");
            config.NativeProducerName = "默认制片人";
            config.NativeProducerGender = "男";
            Assert.Equal(("项目制片人", "female"), KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            File.Delete(Path.Combine(folder.FullName, "短剧信息.txt"));
            Assert.Equal(("默认制片人", "male"), KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            config.NativeProducerName = "";
            Assert.Throws<InvalidOperationException>(() => KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            File.WriteAllText(fields, """{"producer_info":{"name":"补齐的制片人","gender":"Female"}}""");
            Assert.Equal(("补齐的制片人", "female"), KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            Assert.Equal("male", KuaishouNativeDraftUpload.MapGender(" 男 ", "导演"));
            Assert.Throws<InvalidOperationException>(() => KuaishouNativeDraftUpload.MapGender("未知", "制片人"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UploadsThreeSeparateCoversWithPlatformDimensions()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "source.png");
            using (var image = new Image<Rgba32>(24, 32))
                await image.SaveAsPngAsync(path);
            var data = new KuaishouPersonalProjectData(
                folder.FullName, folder.FullName, "测试漫剧", "简介", "", [], path, path, "", [], [], []);
            var gateway = new CoverGateway();
            var keys = await KuaishouNativeCovers.UploadAsync(new(gateway), data, CancellationToken.None);
            Assert.Equal(new KuaishouNativeCoverKeys("key-1", "key-2", "key-3"), keys);
            Assert.Equal(new[]
            {
                ("整剧封面", 672, 420), ("宣传海报", 672, 672), ("共享单集封面", 900, 1200),
            }, gateway.Covers);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("poster", true)]
    [InlineData("another-poster", false)]
    public async Task ChecksPosterOnNewDraftsAndAllowsOldDraftsWithoutPosterBinding(string poster, bool matches)
    {
        var gateway = new RecordingGateway
        {
            Reply = path => path.EndsWith(KuaishouNativeDraftClient.ListPath, StringComparison.Ordinal)
                ? """{"result":1,"data":{"data":[{"seriesId":42,"seriesAuditStatus":1}]}}"""
                : """{"result":1,"data":{"seriesId":42,"seriesContentType":2,"miniSeriesTitle":"旧剧","coverImgKey":"cover","posterImgKey":"poster"}}""",
        };
        var client = new KuaishouNativeDraftClient(gateway);
        var draft = new KuaishouNativeDraftState { Title = "旧剧", CoverKey = "cover", PosterKey = poster };
        var check = () => client.CheckDraftAsync(42, draft, CancellationToken.None);
        if (matches)
            await check();
        else
            await Assert.ThrowsAsync<InvalidOperationException>(check);
    }

    [Fact]
    public async Task ResumesExistingDraftWithItsOldCoverAndResourceWithoutRefillingBaseForm()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "第1集.mp4");
            File.WriteAllText(path, "本地测试片段");
            var file = new FileInfo(path);
            var gateway = new ResumeGateway();
            var config = new KuaishouPersonalConfig { KuaishouNickname = "测试企业", FreeEpisodeCount = 0 };
            var job = new PublishJob { AccountId = "enterprise", Platform = PublishPlatform.KuaishouEnterpriseRevenue };
            var data = new KuaishouPersonalProjectData(folder.FullName, folder.FullName,
                "旧剧", "简介", "", [], "", "", "", [], [path], []);
            var state = new KuaishouPersonalUploadState { MiniSeriesId = "42", FirstPageCompleted = true };
            state.NativeDraft = new()
            {
                AccountId = job.AccountId, Title = "旧剧", CoverKey = "old-cover", EpisodeCoverKey = "old-cover",
                Videos = [$"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"], FinishedResources = new() { [1] = 100 },
            };
            var flow = new KuaishouNativeDraftUpload(null!, new(), null!, null);
            await flow.ExecuteAsync(gateway, job, config, data, state, null, CancellationToken.None);
            Assert.Equal("42", state.MiniSeriesId);
            Assert.Equal("draft_saved", state.Status);
            Assert.False(state.ReviewSubmitted);
            using var saved = JsonDocument.Parse(Assert.IsType<string>(gateway.Episodes));
            Assert.Equal("old-cover", saved.RootElement.GetProperty("episodeInfoList")[0].GetProperty("coverImgKey").GetString());
            Assert.Equal(100, saved.RootElement.GetProperty("episodeInfoList")[0].GetProperty("videoResourceId").GetInt64());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("3", 0, 0, 2)]
    [InlineData("0", 199, 0, 0)]
    [InlineData("2", 199, 29, 0)]
    public void NaturalVersionMapsFreeEpisodesAndPrices(string saleType, int whole, int single, int ad)
    {
        var config = new KuaishouPersonalConfig
        {
            SaleType = saleType, FreeEpisodeCount = 2, UnlockEpisodeCount = 2, SeriesPrice = "1.99", EpisodePrice = "0.29",
        };
        var sale = KuaishouNativeSaleDraft.FromConfig(config, 6);
        Assert.Equal(3, sale.UnlockStart);
        Assert.Equal(ad, sale.AdUnlockCount);
        Assert.Equal(whole, sale.SeriesPriceCents);
        Assert.Equal(single, sale.EpisodePriceCents);
        Assert.Throws<InvalidOperationException>(() => KuaishouNativeSaleDraft.FromConfig(config, 2));
    }

    [Theory]
    [InlineData(false, "create")]
    [InlineData(true, "update")]
    public async Task SavingEpisodesUsesDraftModeAndPreservesResourceIds(bool update, string action)
    {
        var gateway = new RecordingGateway();
        var client = new KuaishouNativeDraftClient(gateway);
        await client.SaveEpisodesAsync(42, [new(1, update ? 5 : 0, "第1集", "cover", 100, false)], update, CancellationToken.None);
        Assert.EndsWith($"/content/manage/{action}/episodeInfo", gateway.Url);
        using var json = JsonDocument.Parse(gateway.Body);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("submitType").GetInt32());
        var episode = root.GetProperty("episodeInfoList")[0];
        Assert.Equal(100, episode.GetProperty("videoResourceId").GetInt64());
        Assert.Equal(update, episode.TryGetProperty("episodeId", out _));
    }

    private sealed class RecordingGateway : IKuaishouKdjGateway
    {
        public Func<string, string> Reply { get; init; } = _ => """{"result":1}""";
        public string Url { get; private set; } = "";
        public string Body { get; private set; } = "";

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken)
        {
            Url = url;
            Body = body;
            return Task.FromResult(Reply(url));
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class CoverGateway : IKuaishouKdjGateway
    {
        public List<(string Label, int Width, int Height)> Covers { get; } = [];

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken)
        {
            var image = await Image.IdentifyAsync(path, cancellationToken);
            Covers.Add((label, image.Width, image.Height));
            return JsonSerializer.Serialize(new { result = 1, data = new { imgKey = $"key-{Covers.Count}" } });
        }
    }

    private sealed class ResumeGateway : IKuaishouKdjGateway
    {
        public string? Episodes { get; private set; }

        public Task<string> GetAsync(string url, CancellationToken cancellationToken) => Task.FromResult(
            url.Contains("/teacher/info?", StringComparison.Ordinal)
                ? """{"result":1,"data":{"name":"测试企业"}}"""
                : """{"result":1,"data":{"hasCopyrightPermission":true}}""");

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken)
        {
            var result = new Uri(url).AbsolutePath.Replace("/rest/ad/native/series", "", StringComparison.Ordinal) switch
            {
                "/content/query/list" => """{"result":1,"data":{"data":[{"seriesId":42,"seriesAuditStatus":1}]}}""",
                "/content/manage/info/baseInfo" =>
                    """{"result":1,"data":{"seriesId":42,"seriesContentType":2,"miniSeriesTitle":"旧剧","coverImgKey":"old-cover"}}""",
                "/content/manage/info/episodeInfo" => Episodes is null
                    ? """{"result":1,"data":{"seriesId":42,"episodeInfoList":[]}}"""
                    : """{"result":1,"data":{"seriesId":42,"episodeInfoList":[{"episodeSeqNo":1,"episodeId":10,"coverImgKey":"old-cover","videoResourceId":100,"videoPreviewUrl":"preview"}]}}""",
                "/content/manage/create/episodeInfo" => SaveEpisodes(body),
                _ => throw new InvalidOperationException($"旧草稿续传调用了意外接口 {url}。"),
            };
            return Task.FromResult(result);
        }

        private string SaveEpisodes(string body)
        {
            Episodes = body;
            return """{"result":1}""";
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("续传已上传的草稿不需要上传图片。");
    }
}
