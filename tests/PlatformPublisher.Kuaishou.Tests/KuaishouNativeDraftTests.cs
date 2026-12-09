using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouNativeDraftTests
{
    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, null, KuaishouOperatorPortal.Native)]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, KuaishouOperatorPortal.Legacy, KuaishouOperatorPortal.Legacy)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, null, KuaishouOperatorPortal.Native)]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, KuaishouOperatorPortal.Native, KuaishouOperatorPortal.Native)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, KuaishouOperatorPortal.Legacy, KuaishouOperatorPortal.Legacy)]
    public void NewSeriesDefaultsToNativeAndHonorsTheAccountPortal(PublishPlatform platform, KuaishouOperatorPortal? choice,
        KuaishouOperatorPortal expected)
    {
        var config = JsonSerializer.Deserialize<KuaishouPersonalConfig>(choice is null
            ? "{}" : JsonSerializer.Serialize(new KuaishouPersonalConfig { UploadPortal = choice }))!;
        Assert.Equal(expected, config.ResolveUploadPortal());
        Assert.Equal(expected == KuaishouOperatorPortal.Native, KuaishouNativeDraftUpload.ShouldUse(platform, config, new()));
    }

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue)]
    public void BoundDraftsStayOnTheirOriginalPortalAfterTheSettingChanges(PublishPlatform platform)
    {
        var native = new KuaishouPersonalConfig { UploadPortal = KuaishouOperatorPortal.Native };
        var legacy = new KuaishouPersonalConfig { UploadPortal = KuaishouOperatorPortal.Legacy };
        Assert.False(KuaishouNativeDraftUpload.ShouldUse(platform, native, new() { MiniSeriesId = "123" }));
        Assert.False(KuaishouNativeDraftUpload.ShouldUse(platform, native, new() { CurrentStage = "submission_pending" }));
        Assert.False(KuaishouNativeDraftUpload.ShouldUse(platform, native, new() { ReplaceExistingVideos = true }));
        Assert.False(KuaishouNativeDraftUpload.ShouldUse(platform, native, new() { VideosUploaded = true }));
        Assert.True(KuaishouNativeDraftUpload.ShouldUse(platform, legacy, new() { MiniSeriesId = "456", NativeDraft = new() }));
        Assert.True(KuaishouNativeDraftUpload.ShouldUse(platform, legacy, new() { NativeDraft = new() { CreationPending = true } }));
    }

    [Fact]
    public void PersonalProducerAndProductionOrganizationUsePersonalAccountFields()
    {
        var config = new KuaishouPersonalConfig
        {
            Username = "个人制片人", Gender = "女", NativeProducerName = "企业制片人",
            KuaishouNickname = "个人剧场", KuaishouId = "12345", ProductionOrganization = "企业机构",
        };
        var form = KuaishouPersonalFormResolver.Resolve(config);
        Assert.Equal(("个人制片人", "female"), KuaishouNativeDraftUpload.ResolveProducer("", config, enterprise: false));
        Assert.Equal("个人剧场+12345", KuaishouNativeDraftUpload.ResolveProductionOrganization(config, form, enterprise: false));
        Assert.Equal("企业机构", KuaishouNativeDraftUpload.ResolveProductionOrganization(config, form, enterprise: true));
    }

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, 2, true)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, 1, true)]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, 1, false)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, 2, false)]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, 0, false)]
    public async Task NativeAccountUsesThePortalAccountTypeRatherThanTheCopyrightFlag(
        PublishPlatform platform, int accountType, bool matches)
    {
        var gateway = new AccountGateway(accountType);
        var client = new KuaishouNativeDraftClient(gateway);
        var config = new KuaishouPersonalConfig { KuaishouId = "5162494128", KuaishouNickname = "原昵称" };
        Task CheckAsync() => client.CheckAccountAsync(config, platform, CancellationToken.None);
        if (matches)
            await CheckAsync();
        else
            Assert.Contains("账号", (await Assert.ThrowsAsync<InvalidOperationException>(CheckAsync)).Message);
    }

    [Fact]
    public async Task NativeAccountStopsForAnotherAccountEvenWhenTheNicknameMatches()
    {
        var gateway = new AccountGateway(2);
        var client = new KuaishouNativeDraftClient(gateway);
        var config = new KuaishouPersonalConfig { KuaishouId = "12", KuaishouNickname = "当前昵称" };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CheckAccountAsync(config, PublishPlatform.KuaishouPersonalRevenue, CancellationToken.None));
        Assert.Contains("账号与发布配置不符", failure.Message);
        Assert.False(gateway.AccountTypeRequested);
    }

    [Fact]
    public async Task NativeFileRejectionReportsTheMaterialStageAndActualPlatformMessage()
    {
        var gateway = new AccountGateway(2);
        var client = new KuaishouNativeDraftClient(gateway);
        await client.CheckAccountAsync(new() { KuaishouNickname = "当前昵称" },
            PublishPlatform.KuaishouPersonalRevenue, CancellationToken.None);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.UploadImageAsync("承诺函.pdf", "承诺函", 5 * 1024 * 1024, CancellationToken.None));
        Assert.Contains("快手新版承诺函上传失败：平台拒绝该文件", failure.Message);
    }

    [Theory]
    [InlineData(1, "待提交", false)]
    [InlineData(2, "审核中", true)]
    [InlineData(9, "状态未知", false)]
    public async Task NativeReviewRecordsOnlyConfirmedSubmission(int status, string label, bool submitted)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var gateway = new RecordingGateway
            {
                Reply = path => path.EndsWith(KuaishouNativeDraftClient.ListPath, StringComparison.Ordinal)
                    ? JsonSerializer.Serialize(new { result = 1, data = new { data = new[] { new { seriesId = 42, seriesAuditStatus = status, seriesAuditStatusDesc = label } } } })
                    : """{"result":1,"data":{"seriesId":42,"seriesContentType":2,"miniSeriesTitle":"测试剧","coverImgKey":"cover"}}""",
            };
            var job = new PublishJob { AccountId = "personal", Platform = PublishPlatform.KuaishouPersonalRevenue };
            var state = new KuaishouPersonalUploadState
            {
                MiniSeriesId = "42",
                VideosUploaded = true,
                Status = "draft_saved",
                NativeDraft = new() { AccountId = "personal", Title = "测试剧", CoverKey = "cover", Sale = new("默认版本", 3, 2, 1, 0, 0) },
            };
            var store = new KuaishouPersonalUploadStateStore();
            await store.SaveAsync(directory.FullName, state, CancellationToken.None, job.Platform);
            Assert.Equal(submitted, await KuaishouNativeDraftUpload.ReconcileReviewAsync(new(gateway), store, job, directory.FullName, state, CancellationToken.None));
            var saved = store.Load(directory.FullName, job.Platform);
            Assert.Equal(submitted, saved.ReviewSubmitted);
            Assert.Equal(submitted ? "completed" : "draft_saved", saved.Status);
        }
        finally { directory.Delete(recursive: true); }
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
    public void ProducerPrefersAccountConfigurationAndFallsBackToProjectCredit()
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
            Assert.Equal(("默认制片人", "male"), KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            config.NativeProducerName = "";
            Assert.Equal(("项目制片人", "female"), KuaishouNativeDraftUpload.ResolveProducer(folder.FullName, config));
            File.Delete(Path.Combine(folder.FullName, "短剧信息.txt"));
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

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "测试剧场+12345", "个人导演", "个人编剧", "个人制片人", 1)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, "企业机构", "企业导演", "企业编剧", "企业制片人", 2)]
    public async Task NativeBaseInfoUsesTheSelectedEditionsAudienceAndCredits(PublishPlatform platform,
        string organization, string director, string screenwriter, string producer, int audience)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "source.png");
            using (var image = new Image<Rgba32>(24, 32))
                await image.SaveAsPngAsync(path);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "kuaishou-auto-fill.json"),
                """{"audience_gender":1,"tag_label_list":["家庭"],"tag_list":[6],"plot_label_list":["豪门赘婿"],"plot_list":[1]}""");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "kuaishou-enterprise-auto-fill.json"),
                """{"audience_gender":2,"tag_label_list":["家庭"],"tag_list":[6],"plot_label_list":["豪门赘婿"],"plot_list":[1]}""");
            var data = new KuaishouPersonalProjectData(directory.FullName, directory.FullName,
                "测试漫剧", "简介", "", [], path, path, path, [path, path, path, path], ["unused.mp4"], []);
            var personal = platform == PublishPlatform.KuaishouPersonalRevenue;
            var config = new KuaishouPersonalConfig
            {
                KuaishouNickname = "测试剧场", KuaishouId = "12345", ProductionOrganization = "企业机构",
                Username = "个人制片人", Gender = "女", NativeProducerName = "企业制片人", NativeProducerGender = "男",
                DirectorInfoJson = personal ? """[{"name":"个人导演","gender":"女"}]""" : """[{"name":"企业导演","gender":"男"}]""",
                ScreenwriterInfoJson = personal ? """[{"name":"个人编剧","gender":"男"}]""" : """[{"name":"企业编剧","gender":"女"}]""",
            };
            var gateway = new CoverGateway();
            var client = new KuaishouNativeDraftClient(gateway);
            var flow = new KuaishouNativeDraftUpload(null!, new(), null!, null);
            var job = new PublishJob { Platform = platform, AccountId = "account" };
            var (fields, _) = await flow.PrepareBaseAsync(gateway, client, job, config, data, null, CancellationToken.None);

            Assert.Equal(42L, await client.CreateAsync(fields, CancellationToken.None));
            using var payload = JsonDocument.Parse(Assert.IsType<string>(gateway.BaseInfo));
            var root = payload.RootElement;
            Assert.Equal(organization, root.GetProperty("productionOrg").GetString());
            Assert.Equal(10, root.GetProperty("productionCost").GetDouble());
            Assert.Equal("vertical", root.GetProperty("productionForm").GetString());
            Assert.Equal(audience, root.GetProperty("audienceGender").GetInt32());
            Assert.Equal(director, root.GetProperty("directorInfoList")[0].GetProperty("name").GetString());
            Assert.Equal(screenwriter, root.GetProperty("screenwriterInfoList")[0].GetProperty("name").GetString());
            Assert.Equal(producer, root.GetProperty("producerInfo").GetProperty("name").GetString());
            Assert.Equal(personal ? "female" : "male", root.GetProperty("directorInfoList")[0].GetProperty("gender").GetString());
            Assert.Equal(personal ? "male" : "female", root.GetProperty("screenwriterInfoList")[0].GetProperty("gender").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(1920, 1080, "horizontal")]
    [InlineData(1080, 1920, "vertical")]
    public void NativeProductionFormUsesPortalValuesForVideoOrientation(int width, int height, string expected)
    {
        var form = KuaishouPersonalFormResolver.Resolve(new(), width, height);
        Assert.Equal(expected, KuaishouNativeDraftUpload.MapProductionForm(form.ProductionForm));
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

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "accepted")]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, "accepted")]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, "timeout")]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "existing-sale")]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "rejected")]
    public async Task ResumesExistingDraftAndSubmitsSaleAtMostOnce(PublishPlatform platform, string outcome)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "第1集.mp4");
            File.WriteAllText(path, "本地测试片段");
            var file = new FileInfo(path);
            var gateway = new ResumeGateway(outcome, platform == PublishPlatform.KuaishouEnterpriseRevenue ? 1 : 2);
            var config = new KuaishouPersonalConfig { KuaishouNickname = "测试企业", FreeEpisodeCount = 0 };
            var job = new PublishJob { AccountId = "bound-account", Platform = platform };
            var data = new KuaishouPersonalProjectData(folder.FullName, folder.FullName,
                "旧剧", "简介", "", [], "", "", "", [], [path], []);
            var state = new KuaishouPersonalUploadState { MiniSeriesId = "42", FirstPageCompleted = true };
            state.NativeDraft = new()
            {
                AccountId = job.AccountId, Title = "旧剧", CoverKey = "old-cover", EpisodeCoverKey = "old-cover",
                Videos = [$"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"], FinishedResources = new() { [1] = 100 },
                Sale = new("旧售卖版本", 3, 1, 1, 0, 0),
            };
            var store = new KuaishouPersonalUploadStateStore();
            var flow = new KuaishouNativeDraftUpload(null!, store, null!, null);
            Task RunAsync() => flow.ExecuteAsync(gateway, job, config, data, state, null, CancellationToken.None);
            if (outcome == "accepted")
            {
                await RunAsync();
                Assert.Equal("completed", state.Status);
                Assert.True(state.ReviewSubmitted);
                await RunAsync();
            }
            else
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
                Assert.False(state.ReviewSubmitted);
                Assert.Equal("failed", state.Status);
                if (outcome == "timeout")
                {
                    Assert.Contains("提审结果待核对", failure.Message);
                    Assert.Equal("native_sale_submitting", store.Load(folder.FullName, platform).CurrentStage);
                    await Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
                    gateway.Submitted = true;
                    await RunAsync();
                    Assert.True(state.ReviewSubmitted);
                }
                else if (outcome == "rejected")
                {
                    Assert.Contains("售卖配置有误", failure.Message);
                    Assert.Equal("native_sale_ready", store.Load(folder.FullName, platform).CurrentStage);
                }
                else
                {
                    Assert.Contains("已有售卖版本", failure.Message);
                }
            }
            Assert.Equal("42", state.MiniSeriesId);
            Assert.Equal("默认版本", state.NativeDraft.Sale!.VersionName);
            Assert.Equal(outcome == "existing-sale" ? 0 : 1, gateway.SaleCalls);
            if (gateway.SaleBody is { } body)
            {
                using var sale = JsonDocument.Parse(body);
                var root = sale.RootElement;
                Assert.Equal(42, root.GetProperty("seriesId").GetInt32());
                Assert.Equal("默认版本", root.GetProperty("assetName").GetString());
                Assert.Equal(1, root.GetProperty("unlockStart").GetInt32());
                Assert.Equal(0, root.GetProperty("assetCreateScene").GetInt32());
                Assert.Equal(2, root.GetProperty("saleInfo").GetProperty("revenueType").GetInt32());
                Assert.Equal(1, root.GetProperty("saleInfo").GetProperty("adUnlockCount").GetInt32());
                Assert.False(root.GetProperty("transSaleTypeFlag").GetBoolean());
                Assert.Equal(2, root.GetProperty("assetPromotionType").GetInt32());
                Assert.Equal(1, root.GetProperty("onlineType").GetInt32());
                Assert.Equal(1, root.GetProperty("seriesOnlineType").GetInt32());
                Assert.Equal(1, root.GetProperty("submitType").GetInt32());
            }
            using var saved = JsonDocument.Parse(Assert.IsType<string>(gateway.Episodes));
            Assert.Equal("old-cover", saved.RootElement.GetProperty("episodeInfoList")[0].GetProperty("coverImgKey").GetString());
            Assert.Equal(100, saved.RootElement.GetProperty("episodeInfoList")[0].GetProperty("videoResourceId").GetInt64());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void NativeSaleDefaultsToThreeFreeEpisodesAndUsesConfiguredCountsEvenWithAnOldPaidSetting()
    {
        var sale = KuaishouNativeSaleDraft.FromConfig(new(), 6);
        Assert.Equal(new KuaishouNativeSaleDraft("默认版本", 3, 4, 1, 0, 0), sale);

        var old = JsonSerializer.Deserialize<KuaishouPersonalConfig>("""{"SaleType":"2","FreeEpisodeCount":2,"UnlockEpisodeCount":2}""")!;
        var configured = KuaishouNativeSaleDraft.FromConfig(old, 6);
        Assert.Equal(new KuaishouNativeSaleDraft("默认版本", 3, 3, 2, 0, 0), configured);
        Assert.Throws<InvalidOperationException>(() => KuaishouNativeSaleDraft.FromConfig(old, 2));
        Assert.Throws<InvalidOperationException>(() => KuaishouNativeSaleDraft.FromConfig(old, 3));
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
        public string? BaseInfo { get; private set; }

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken)
        {
            if (url.EndsWith("/tagList", StringComparison.Ordinal))
                return Task.FromResult("""{"result":1,"data":{"miniSeriesTagIdList":[{"tagId":6,"tagName":"家庭"}],"plotList":[{"plotId":1,"plotDesc":"豪门赘婿"}]}}""");
            if (!url.EndsWith("/create/baseInfo", StringComparison.Ordinal))
                throw new NotSupportedException(url);

            BaseInfo = body;
            return Task.FromResult("""{"result":1,"data":{"seriesId":42}}""");
        }

        public async Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken)
        {
            var image = await Image.IdentifyAsync(path, cancellationToken);
            Covers.Add((label, image.Width, image.Height));
            return JsonSerializer.Serialize(new { result = 1, data = new { imgKey = $"key-{Covers.Count}" } });
        }
    }

    private sealed class AccountGateway(int settleType) : IKuaishouKdjGateway
    {
        public bool AccountTypeRequested { get; private set; }

        public Task<string> GetAsync(string url, CancellationToken cancellationToken)
        {
            if (url == KuaishouApiSession.OperatorIdentityUrl)
                return Task.FromResult("""{"result":1,"data":{"name":"当前昵称","userId":5162494128}}""");
            AccountTypeRequested = true;
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                result = 1,
                data = new { settleType, hasCopyrightPermission = false },
            }));
        }

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken) =>
            throw new NotSupportedException(url);

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken) =>
            Task.FromResult("""{"result":403,"error_msg":"平台拒绝该文件"}""");
    }

    private sealed class ResumeGateway(string outcome, int settleType) : IKuaishouKdjGateway
    {
        public string? Episodes { get; private set; }
        public string? SaleBody { get; private set; }
        public int SaleCalls { get; private set; }
        public bool Submitted { get; set; }

        public Task<string> GetAsync(string url, CancellationToken cancellationToken) => Task.FromResult(
            url.Contains("/teacher/info?", StringComparison.Ordinal)
                ? """{"result":1,"data":{"name":"测试企业"}}"""
                : JsonSerializer.Serialize(new { result = 1, data = new { settleType, hasCopyrightPermission = false } }));

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken)
        {
            var result = new Uri(url).AbsolutePath.Replace("/rest/ad/native/series", "", StringComparison.Ordinal) switch
            {
                "/content/query/list" => JsonSerializer.Serialize(new
                {
                    result = 1,
                    data = new
                    {
                        data = new[] { new
                        {
                            seriesId = 42,
                            seriesAuditStatus = Submitted ? 2 : 1,
                            seriesAuditStatusDesc = Submitted ? "审核中" : "待提交",
                            assetCount = Submitted || outcome == "existing-sale" ? 1 : 0,
                        } },
                    },
                }),
                "/content/manage/info/baseInfo" =>
                    """{"result":1,"data":{"seriesId":42,"seriesContentType":2,"miniSeriesTitle":"旧剧","coverImgKey":"old-cover"}}""",
                "/content/manage/info/episodeInfo" => Episodes is null
                    ? """{"result":1,"data":{"seriesId":42,"episodeInfoList":[]}}"""
                    : """{"result":1,"data":{"seriesId":42,"episodeInfoList":[{"episodeSeqNo":1,"episodeId":10,"coverImgKey":"old-cover","videoResourceId":100,"videoPreviewUrl":"preview"}]}}""",
                "/content/manage/create/episodeInfo" => SaveEpisodes(body),
                "/content/asset/manage/create" => SubmitSale(body),
                _ => throw new InvalidOperationException($"旧草稿续传调用了意外接口 {url}。"),
            };
            return Task.FromResult(result);
        }

        private string SaveEpisodes(string body)
        {
            Episodes = body;
            return """{"result":1}""";
        }

        private string SubmitSale(string body)
        {
            SaleCalls++;
            SaleBody = body;
            if (outcome == "timeout")
                throw new HttpRequestException("响应丢失");
            if (outcome == "rejected")
                return """{"result":400,"error_msg":"售卖配置有误"}""";

            Submitted = true;
            return """{"result":1,"data":{"assetId":7}}""";
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("续传已上传的草稿不需要上传图片。");
    }
}
