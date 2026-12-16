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

    [Theory]
    [InlineData("  武汉映正科技有限公司  ", "", "", "", "武汉映正科技有限公司")]
    [InlineData("", "阳光剧场", "5960897588", "123", "阳光剧场+5960897588")]
    [InlineData("   ", " 阳光剧场 ", "", "123", "阳光剧场+123")]
    [InlineData(null, "阳光剧场", "", "123", "历史手填机构")]
    [InlineData("", "阳光剧场", "", "", "")]
    [InlineData("", "", "123", "", "")]
    public void PersonalOrganizationPrefersManualValueAndDoesNotPersistFallback(
        string? manual, string name, string advertiser, string id, string expected)
    {
        var config = new KuaishouPersonalConfig
        {
            PersonalProductionOrganization = manual, CommitmentRecipientCompanyName = "历史手填机构",
            KuaishouNickname = name, AdvertiserId = advertiser, KuaishouId = id
        };
        var form = KuaishouPersonalFormResolver.Resolve(config);
        Assert.Equal(expected, form.ProductionOrg);
        Assert.Equal(manual, config.PersonalProductionOrganization);
        Assert.Equal("历史手填机构", config.CommitmentRecipientCompanyName);
        if (expected.Length == 0)
            Assert.Throws<InvalidOperationException>(() => KuaishouNativeDraftUpload.ResolveProductionOrganization(config, form, false));
        else Assert.Equal(expected, KuaishouNativeDraftUpload.ResolveProductionOrganization(config, form, false));
        Assert.Equal("历史手填机构", KuaishouNativeDraftUpload.ResolveProductionOrganization(config, form, true));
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
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "手填机构", "个人导演", "个人编剧", "个人制片人", 1)]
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
                PersonalProductionOrganization = "手填机构",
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

    [Theory]
    [InlineData(true, "accepted")]
    [InlineData(false, "existing-sale")]
    [InlineData(false, "accepted")]
    public async Task Native_replacement_requires_an_editable_pending_draft_without_a_sale(bool auditing, string outcome)
    {
        var gateway = new ResumeGateway(outcome, 1) { Submitted = auditing, CanEdit = auditing || outcome == "existing-sale" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new KuaishouNativeDraftClient(gateway).ReadReplaceTargetAsync(42, CancellationToken.None));
        Assert.Contains("待提交", error.Message);
        Assert.Equal(0, gateway.BaseUpdates);
        Assert.Empty(gateway.EpisodeWrites);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, true)]
    public async Task Native_replacement_submits_and_resumes_without_repeating_writes(
        bool loseResponse, bool emptyDraft, bool loseSaleResponse, bool previouslySaved)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "第1集.mp4");
            File.WriteAllText(path, "本地测试片段");
            var file = new FileInfo(path);
            var store = new KuaishouPersonalUploadStateStore();
            var flow = new KuaishouNativeDraftUpload(null!, store, null!, null);
            var job = new PublishJob { AccountId = "bound-account", Platform = PublishPlatform.KuaishouEnterpriseRevenue };
            var config = new KuaishouPersonalConfig { KuaishouNickname = "测试企业", FreeEpisodeCount = 0 };
            var data = new KuaishouPersonalProjectData(folder.FullName, folder.FullName, "新剧", "简介", "", [], "", "", "", [], [path], []);
            var gateway = new ResumeGateway("accepted", 1)
            {
                LoseBaseResponse = loseResponse,
                LoseAcceptedSaleResponse = loseSaleResponse,
            };
            var original = new Dictionary<int, KuaishouNativeOriginalEpisode>();
            if (!emptyDraft)
            {
                gateway.OnlineEpisodes.Add(new(1, 91, "旧剧 第1集", "old-cover", 52, true));
                original.Add(1, new(91, 52));
            }
            var state = new KuaishouPersonalUploadState
            {
                MiniSeriesId = "42", ReplaceExistingVideos = true, SkipTodayUploadCount = true,
                NativeDraft = new()
                {
                    AccountId = job.AccountId, Title = "新剧", CoverKey = "new-cover", EpisodeCoverKey = "new-episode",
                    Videos = [$"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"],
                    Replacement = new("旧剧", "old-cover", "", original,
                        JsonSerializer.SerializeToElement(new { miniSeriesTitle = "新剧", coverImgKey = "new-cover" })),
                },
            };
            if (previouslySaved)
            {
                gateway.SetBase("新剧", "new-cover");
                gateway.OnlineEpisodes[0] = new(1, 91, "新剧 第1集", "new-episode", 101, true);
                state.NativeDraft!.FinishedResources[1] = 101;
                state.FirstPageCompleted = state.EpisodeInfoCompleted = state.VideosUploaded = true;
                state.Status = "draft_saved";
                state.CurrentStage = KuaishouNativeDraftUpload.ReplacementDraftReady;
            }
            Task Run() => flow.ExecuteAsync(gateway, job, config, data, state, null, CancellationToken.None);
            if (loseResponse)
            {
                await Assert.ThrowsAnyAsync<Exception>(Run);
                state = store.Load(folder.FullName, job.Platform);
            }
            if (loseSaleResponse)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(Run);
                state = store.Load(folder.FullName, job.Platform);
                Assert.Equal(KuaishouNativeDraftUpload.SaleSubmissionPending, state.CurrentStage);
            }
            await Run();
            Assert.Equal("42", state.MiniSeriesId);
            Assert.Equal("completed", state.Status);
            Assert.True(state.FirstPageCompleted);
            Assert.True(state.ReviewSubmitted);
            Assert.True(state.SkipTodayUploadCount);
            Assert.Equal(previouslySaved ? 0 : 1, gateway.BaseUpdates);
            if (previouslySaved) Assert.Empty(gateway.EpisodeWrites);
            else Assert.Equal(!emptyDraft, Assert.Single(gateway.EpisodeWrites).Update);
            var episode = Assert.Single(gateway.OnlineEpisodes);
            if (!emptyDraft)
                Assert.Equal(91, episode.Id);
            Assert.Equal("新剧 第1集", episode.Title);
            Assert.NotEqual(52, episode.ResourceId);
            Assert.Equal(previouslySaved ? 0 : 1, gateway.VideoStarts);
            Assert.Equal(1, gateway.SaleCalls);
            await Run();
            Assert.Equal(previouslySaved ? 0 : 1, gateway.EpisodeWrites.Count);
            Assert.Equal(previouslySaved ? 0 : 1, gateway.VideoStarts);
            Assert.Equal(1, gateway.SaleCalls);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("您今日的短剧上传已达上限", 0, false, true, "今日的短剧上传已达上限")]
    [InlineData("您今日的短剧上传已达上限", -1, false, false, "上次创建草稿因快手单日上传限额被拒绝")]
    [InlineData("请求超时", 0, false, false, "本次未查到同名短剧")]
    [InlineData("请求超时", 0, true, true, "今日的短剧上传已达上限")]
    public async Task Pending_creation_reports_confirmed_quota_without_overwriting_original_error(
        string originalError, int dayOffset, bool accountLimited, bool expectQuota, string message)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = new FileInfo(Path.Combine(folder.FullName, "第1集.mp4"));
            File.WriteAllText(file.FullName, "本地测试片段");
            var store = new KuaishouPersonalUploadStateStore();
            var flow = new KuaishouNativeDraftUpload(null!, store, null!, null);
            var job = new PublishJob { AccountId = Guid.NewGuid().ToString(), Platform = PublishPlatform.KuaishouPersonalRevenue };
            var config = new KuaishouPersonalConfig { KuaishouNickname = "测试企业", FreeEpisodeCount = 0 };
            var data = new KuaishouPersonalProjectData(folder.FullName, folder.FullName, "新剧", "简介", "", [], "", "", "", [], [file.FullName], []);
            var state = new KuaishouPersonalUploadState
            {
                Status = "failed", CurrentStage = "native_create_pending", LastError = originalError,
                NativeDraft = new()
                {
                    AccountId = job.AccountId, Title = data.Title, CreationPending = true,
                    Videos = [$"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"],
                },
            };
            await store.SaveAsync(folder.FullName, state, CancellationToken.None, job.Platform);
            if (dayOffset < 0)
            {
                state.UpdatedAt = state.UpdatedAt.AddDays(dayOffset);
                File.WriteAllText(KuaishouPersonalUploadStateStore.GetPath(folder.FullName, job.Platform), JsonSerializer.Serialize(state));
            }
            var originalUpdatedAt = state.UpdatedAt;
            if (accountLimited)
                KuaishouDailyUploadLimit.TryNote(job.AccountId);

            var gateway = new ResumeGateway("accepted", 2);
            var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
                flow.ExecuteAsync(gateway, job, config, data, state, null, CancellationToken.None));

            Assert.Contains(message, error.Message);
            Assert.Equal(expectQuota, KuaishouDailyUploadLimit.Is(error));
            var saved = store.Load(folder.FullName, job.Platform);
            Assert.Equal(originalError, saved.LastError);
            Assert.Equal(originalUpdatedAt, saved.UpdatedAt);
            Assert.Empty(saved.MiniSeriesId);
            Assert.True(saved.NativeDraft!.CreationPending);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("今日的短剧上传已达上限", true, false, true)]
    [InlineData("今日的短剧上传已达上限", true, true, false)]
    [InlineData("请求超时", true, false, false)]
    [InlineData("今日的短剧上传已达上限", false, false, false)]
    public async Task Replacement_rebinds_only_confirmed_rejected_creations(string error, bool sameAccount, bool titleExists, bool allowed)
    {
        var gateway = new ResumeGateway("accepted", 1) { ReplacementTitleExists = titleExists };
        var job = new PublishJob { AccountId = "active" };
        var state = new KuaishouPersonalUploadState
        {
            Status = "failed", CurrentStage = "native_create_pending", LastError = error,
            NativeDraft = new() { AccountId = sameAccount ? "active" : "other", Title = "已尝试创建", CreationPending = true },
        };
        Task Check() => KuaishouNativeDraftUpload.CheckReplacementBindingAsync(new(gateway), job, state, CancellationToken.None);
        if (allowed) await Check();
        else await Assert.ThrowsAsync<InvalidOperationException>(Check);
        Assert.NotNull(state.NativeDraft);
        Assert.Equal("", state.MiniSeriesId);
        Assert.Equal(0, gateway.BaseUpdates);
    }

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "accepted", false)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, "full-write-response-lost", false)]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "partial-write-response-lost", false)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue, "partial-write-cancelled", false)]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue, "accepted", true)]
    public async Task ReconcilesPartialDraftWithoutReuploading(
        PublishPlatform platform, string outcome, bool conflictingResource)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var videos = Enumerable.Range(1, 50).Select(number =>
            {
                var path = Path.Combine(folder.FullName, $"第{number}集.mp4");
                File.WriteAllText(path, "本地测试片段");
                return new FileInfo(path);
            }).ToArray();

            using var cancellation = new CancellationTokenSource();
            var resources = Enumerable.Range(1, 50).ToDictionary(number => number, number => 99L + number);
            var gateway = new ResumeGateway(outcome, platform == PublishPlatform.KuaishouEnterpriseRevenue ? 1 : 2);
            if (outcome == "partial-write-cancelled")
                gateway.CancelEpisodeWrite = cancellation.Cancel;
            gateway.OnlineEpisodes.AddRange(Enumerable.Range(1, 22).Select(number => new KuaishouNativeEpisode(
                number, 9 + number, $"已保存的第{number}集", "old-cover",
                conflictingResource && number == 22 ? 999 : resources[number], true)));

            var config = new KuaishouPersonalConfig { KuaishouNickname = "测试企业", FreeEpisodeCount = 3 };
            var job = new PublishJob { AccountId = "bound-account", Platform = platform };
            var data = new KuaishouPersonalProjectData(folder.FullName, folder.FullName,
                "旧剧", "简介", "", [], "", "", "", [], videos.Select(file => file.FullName).ToArray(), []);
            var state = new KuaishouPersonalUploadState
            {
                MiniSeriesId = "42", FirstPageCompleted = true,
                NativeDraft = new()
                {
                    AccountId = job.AccountId, Title = "旧剧", CoverKey = "old-cover", EpisodeCoverKey = "old-cover",
                    Videos = videos.Select(file => $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}").ToList(),
                    FinishedResources = resources,
                },
            };
            var store = new KuaishouPersonalUploadStateStore();
            var flow = new KuaishouNativeDraftUpload(null!, store, null!, null);
            Task RunAsync(CancellationToken token = default) => flow.ExecuteAsync(gateway, job, config, data, state, null, token);

            if (conflictingResource)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync());
                Assert.Contains("第 22 集线上视频与本地上传记录不符", error.Message);
                Assert.Empty(gateway.EpisodeWrites);
                Assert.Equal(0, gateway.SaleCalls);
                return;
            }

            var interrupted = outcome is "partial-write-response-lost" or "partial-write-cancelled";
            if (interrupted)
            {
                if (outcome == "partial-write-cancelled")
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(cancellation.Token));
                else
                    await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync());
                state = store.Load(folder.FullName, platform);
                Assert.Equal(outcome == "partial-write-cancelled" ? "stopped" : "failed", state.Status);
                Assert.False(state.EpisodeInfoCompleted);
                Assert.False(state.ReviewSubmitted);
                Assert.Equal(30, gateway.OnlineEpisodes.Count);
                Assert.Equal(50, state.NativeDraft!.FinishedResources.Count);
                Assert.Equal(0, gateway.SaleCalls);
            }

            await RunAsync();
            Assert.True(state.EpisodeInfoCompleted);
            Assert.True(state.ReviewSubmitted);
            Assert.Equal("42", state.MiniSeriesId);
            Assert.Equal(1, gateway.SaleCalls);
            Assert.Equal(interrupted ? 2 : 1, gateway.EpisodeWrites.Count);
            Assert.Equal(resources.Values, gateway.OnlineEpisodes.Select(row => row.ResourceId));
            for (var attempt = 0; attempt < gateway.EpisodeWrites.Count; attempt++)
            {
                var write = gateway.EpisodeWrites[attempt];
                Assert.True(write.Update);
                using var request = JsonDocument.Parse(write.Body);
                var rows = request.RootElement.GetProperty("episodeInfoList").EnumerateArray().ToArray();
                var alreadySaved = attempt == 0 ? 22 : 30;
                for (var index = 0; index < rows.Length; index++)
                {
                    Assert.Equal(index + 1, rows[index].GetProperty("episodeSeqNo").GetInt32());
                    Assert.Equal(resources[index + 1], rows[index].GetProperty("videoResourceId").GetInt64());
                    if (index < alreadySaved)
                        Assert.Equal(10 + index, rows[index].GetProperty("episodeId").GetInt64());
                    else
                        Assert.False(rows[index].TryGetProperty("episodeId", out _));
                }
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetriesTheSameEpisodeAndContinuesWithoutResendingItsFragments(bool restart)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var videos = Enumerable.Range(1, 107).Select(number =>
            {
                var path = Path.Combine(folder.FullName, $"第{number}集.mp4");
                File.WriteAllText(path, "video");
                return new FileInfo(path);
            }).ToArray();
            var gateway = new ResumeGateway("accepted", 2) { FailFirstVideoFinish = true };
            for (var number = 1; number <= 80; number++)
                gateway.OnlineEpisodes.Add(new(number, 9 + number, $"第{number}集", "old-cover", 99 + number, true));
            var config = new KuaishouPersonalConfig { KuaishouNickname = "测试企业", FreeEpisodeCount = 3 };
            var job = new PublishJob { AccountId = "bound-account", Platform = PublishPlatform.KuaishouPersonalRevenue };
            var data = new KuaishouPersonalProjectData(folder.FullName, folder.FullName,
                "旧剧", "简介", "", [], "", "", "", [], videos.Select(file => file.FullName).ToArray(), []);
            var state = new KuaishouPersonalUploadState
            {
                MiniSeriesId = "42", FirstPageCompleted = true,
                NativeDraft = new()
                {
                    AccountId = job.AccountId, Title = "旧剧", CoverKey = "old-cover", EpisodeCoverKey = "old-cover",
                    Videos = videos.Select(file => $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}").ToList(),
                    FinishedResources = Enumerable.Range(1, 80).ToDictionary(number => number, number => 99L + number),
                },
            };
            var waits = new List<double>();
            using var interrupted = new CancellationTokenSource();
            var store = new KuaishouPersonalUploadStateStore();
            var flow = new KuaishouNativeDraftUpload(null!, store, null!, null, (delay, token) =>
            {
                waits.Add(delay.TotalSeconds);
                var pending = store.Load(folder.FullName, job.Platform).NativeDraft!.PendingUploads[81];
                Assert.True(pending.TransferCompleted);
                Assert.Equal(1001L, pending.ResourceId);
                Assert.DoesNotContain("ticket-1001", System.Text.Encoding.UTF8.GetString(pending.ProtectedTicket));
                if (restart)
                    interrupted.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

            if (restart)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    flow.ExecuteAsync(gateway, job, config, data, state, null, interrupted.Token));
                state = store.Load(folder.FullName, job.Platform);
                Assert.False(state.ReviewSubmitted);
                Assert.Equal(80, state.NativeDraft!.FinishedResources.Count);
                Assert.Equal(1, gateway.VideoFragments);
            }

            await flow.ExecuteAsync(gateway, job, config, data, state, null, CancellationToken.None);

            Assert.Equal(new double[] { 2 }, waits);
            Assert.Equal(27, gateway.VideoStarts);
            Assert.Equal(27, gateway.VideoFragments);
            Assert.Equal(new long[] { 1001, 1001, 1002 }, gateway.VideoFinishes.Take(3));
            Assert.Equal(107, state.NativeDraft!.FinishedResources.Count);
            Assert.Empty(store.Load(folder.FullName, job.Platform).NativeDraft!.PendingUploads);
            Assert.True(state.ReviewSubmitted);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("exhausted")]
    [InlineData("cancelled")]
    [InlineData("already-finished")]
    [InlineData("response-lost")]
    [InlineData("forbidden")]
    public async Task KeepsTheFinishCheckpointAcrossRetryOutcomes(string outcome)
    {
        var gateway = new ResumeGateway("accepted", 2)
        {
            FailFirstVideoFinish = true,
            FailEveryVideoFinish = outcome == "exhausted",
            DenyVideoFinish = outcome == "forbidden",
            LoseFinishedVideoResponse = outcome == "response-lost",
        };
        if (outcome == "already-finished")
            gateway.OnlineEpisodes.Add(new(81, 90, "第81集", "old-cover", 1001, true));
        using var cancellation = new CancellationTokenSource();
        var waits = new List<double>();
        var client = new KuaishouNativeDraftClient(gateway, (delay, token) =>
        {
            waits.Add(delay.TotalSeconds);
            if (outcome == "cancelled")
                cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        var pending = new KuaishouNativeVideoUpload(1001, new("upload.example", "ticket-1001", "1001"), true);
        Task<long> RunAsync() => client.UploadEpisodeAsync(42, "already-transferred.mp4", 81, 107, pending,
            _ => throw new InvalidOperationException("已存在的收尾断点不应重新分配或传输。"), null, cancellation.Token);

        if (outcome is "already-finished" or "response-lost")
        {
            Assert.Equal(1001, await RunAsync());
            Assert.Equal(outcome == "already-finished" ? 0 : 1, gateway.VideoFinishes.Count);
        }
        else if (outcome == "cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(RunAsync);
            Assert.Single(gateway.VideoFinishes);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
            Assert.Equal(outcome == "exhausted" ? 4 : 1, gateway.VideoFinishes.Count);
        }
        Assert.Equal(outcome switch
        {
            "exhausted" => new double[] { 2, 5, 10 },
            "cancelled" or "response-lost" => [2],
            _ => [],
        }, waits);
        Assert.Equal(0, gateway.VideoStarts);
        Assert.Equal(0, gateway.VideoFragments);
        Assert.Equal(0, gateway.SaleCalls);
    }

    [Fact]
    public async Task RetriesInitializationAndResumesFromTheAcceptedFragment()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var video = File.OpenWrite(path))
                video.SetLength(KuaishouApiVideoUploader.ChunkBytes + 1);
            var gateway = new ResumeGateway("accepted", 2) { FailFirstVideoStart = true, LoseFirstFragmentResponse = true };
            var waits = new List<double>();
            var client = new KuaishouNativeDraftClient(gateway, (delay, _) =>
            {
                waits.Add(delay.TotalSeconds);
                return Task.CompletedTask;
            });
            var checkpoints = new List<KuaishouNativeVideoUpload>();
            var id = await client.UploadEpisodeAsync(42, path, 1, 2, null, pending =>
            {
                checkpoints.Add(pending);
                return Task.CompletedTask;
            }, null, CancellationToken.None);

            Assert.Equal(1002, id);
            Assert.Equal(2, gateway.VideoStarts);
            Assert.Equal(2, gateway.VideoFragments);
            Assert.Equal(1, gateway.VideoResumeCalls);
            Assert.Equal(new double[] { 2, 5 }, waits);
            Assert.Equal(new[] { false, true }, checkpoints.Select(item => item.TransferCompleted));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class ResumeGateway(string outcome, int settleType) : IKuaishouKdjGateway
    {
        public List<KuaishouNativeEpisode> OnlineEpisodes { get; } = [];
        public List<(bool Update, string Body)> EpisodeWrites { get; } = [];
        public bool LoseBaseResponse { get; init; }
        public bool LoseAcceptedSaleResponse { get; init; }
        public bool CanEdit { get; init; } = true;
        public bool ReplacementTitleExists { get; init; }
        public int BaseUpdates { get; private set; }
        private string _title = "旧剧";
        private string _cover = "old-cover";
        public void SetBase(string title, string cover) => (_title, _cover) = (title, cover);
        public string? Episodes => EpisodeWrites.LastOrDefault().Body;
        public Action? CancelEpisodeWrite { get; set; }
        public string? SaleBody { get; private set; }
        public int SaleCalls { get; private set; }
        public bool Submitted { get; set; }
        public bool FailFirstVideoFinish { get; init; }
        public bool FailEveryVideoFinish { get; init; }
        public bool DenyVideoFinish { get; init; }
        public bool LoseFinishedVideoResponse { get; init; }
        public bool FailFirstVideoStart { get; init; }
        public bool LoseFirstFragmentResponse { get; init; }
        public int VideoStarts { get; private set; }
        public int VideoFragments { get; private set; }
        public int VideoResumeCalls { get; private set; }
        public List<long> VideoFinishes { get; } = [];


        public Task<string> GetAsync(string url, CancellationToken cancellationToken)
        {
            if (url.Contains("/api/upload/resume?", StringComparison.Ordinal))
            {
                VideoResumeCalls++;
                return Task.FromResult("""{"fragment_index":0,"fragment_index_bytes":5242880}""");
            }
            return Task.FromResult(url.Contains("/teacher/info?", StringComparison.Ordinal)
                ? """{"result":1,"data":{"name":"测试企业"}}"""
                : JsonSerializer.Serialize(new { result = 1, data = new { settleType, hasCopyrightPermission = false } }));
        }

        public Task<string> PostBytesAsync(string url, byte[] body, CancellationToken cancellationToken, string? contentRange = null)
        {
            if (url.Contains("/api/upload/fragment?", StringComparison.Ordinal))
            {
                VideoFragments++;
                if (LoseFirstFragmentResponse && VideoFragments == 1)
                    throw new HttpRequestException("响应丢失");
            }
            return Task.FromResult("""{"result":1}""");
        }

        private string StartVideo()
        {
            VideoStarts++;
            if (FailFirstVideoStart && VideoStarts == 1)
                throw new HttpRequestException("暂时不可用", null, System.Net.HttpStatusCode.ServiceUnavailable);
            return JsonSerializer.Serialize(new
            {
                result = 1,
                data = new { videoResourceId = 1000 + VideoStarts, uploadToken = $"ticket-{1000 + VideoStarts}", httpEndpointList = new[] { "upload.example" } },
            });
        }

        private string FinishVideo(string body)
        {
            using var request = JsonDocument.Parse(body);
            var id = request.RootElement.GetProperty("videoResourceId").GetInt64();
            Assert.Equal($"ticket-{id}", request.RootElement.GetProperty("uploadToken").GetString());
            VideoFinishes.Add(id);
            if (DenyVideoFinish)
                throw new InvalidOperationException("没有权限");
            if (LoseFinishedVideoResponse)
            {
                OnlineEpisodes.Add(new(81, 90, "第81集", "old-cover", id, true));
                throw new HttpRequestException("收尾响应丢失");
            }
            if (FailEveryVideoFinish || (FailFirstVideoFinish && VideoFinishes.Count == 1))
                throw new HttpRequestException("快手接口返回 HTTP 500。", null, System.Net.HttpStatusCode.InternalServerError);
            return """{"result":1}""";
        }

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken)
        {
            var result = new Uri(url).AbsolutePath.Replace("/rest/ad/native/series", "", StringComparison.Ordinal) switch
            {
                "/content/query/suggest" => ReplacementTitleExists
                    ? """{"result":1,"data":{"items":[{"id":10001,"name":"已尝试创建"}],"nextCursor":""}}"""
                    : """{"result":1,"data":{"items":[],"nextCursor":""}}""",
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
                            canEdit = CanEdit,
                        } },
                    },
                }),
                "/content/manage/info/baseInfo" => JsonSerializer.Serialize(new
                {
                    result = 1, data = new { seriesId = 42, seriesContentType = 2, miniSeriesTitle = _title, coverImgKey = _cover }
                }),
                "/content/manage/update/baseInfo" => UpdateBase(body),
                "/content/manage/info/episodeInfo" => ReadEpisodes(),
                "/content/manage/create/videoUpload/start" => StartVideo(),
                "/content/manage/create/videoUpload/finish" => FinishVideo(body),
                "/content/manage/create/episodeInfo" => SaveEpisodes(body, update: false, cancellationToken),
                "/content/manage/update/episodeInfo" => SaveEpisodes(body, update: true, cancellationToken),
                "/content/asset/manage/create" => SubmitSale(body),
                _ => throw new InvalidOperationException($"旧草稿续传调用了意外接口 {url}。"),
            };
            return Task.FromResult(result);
        }

        private string UpdateBase(string body)
        {
            using var request = JsonDocument.Parse(body);
            Assert.Equal(42, request.RootElement.GetProperty("seriesId").GetInt64());
            _title = request.RootElement.GetProperty("miniSeriesTitle").GetString()!;
            _cover = request.RootElement.GetProperty("coverImgKey").GetString()!;
            BaseUpdates++;
            if (LoseBaseResponse && BaseUpdates == 1) throw new HttpRequestException("基本信息更新响应丢失");
            return """{"result":1}""";
        }

        private string ReadEpisodes() => JsonSerializer.Serialize(new
        {
            result = 1,
            data = new
            {
                seriesId = 42,
                episodeInfoList = OnlineEpisodes.Select(row => new
                {
                    episodeSeqNo = row.Number, episodeId = row.Id, episodeTitle = row.Title,
                    coverImgKey = row.CoverKey, videoResourceId = row.ResourceId, videoPreviewUrl = "preview",
                }),
            },
        });

        private string SaveEpisodes(string body, bool update, CancellationToken cancellationToken)
        {
            EpisodeWrites.Add((update, body));
            using var request = JsonDocument.Parse(body);
            var rows = request.RootElement.GetProperty("episodeInfoList").EnumerateArray()
                .Select(item =>
                {
                    var number = item.GetProperty("episodeSeqNo").GetInt32();
                    return new KuaishouNativeEpisode(number, item.TryGetProperty("episodeId", out var id) ? id.GetInt64() : number + 9,
                        item.GetProperty("episodeTitle").GetString()!, item.GetProperty("coverImgKey").GetString()!,
                        item.GetProperty("videoResourceId").GetInt64(), true);
                }).ToArray();
            var partialWrite = (outcome is "partial-write-response-lost" or "partial-write-cancelled") && EpisodeWrites.Count == 1;
            OnlineEpisodes.Clear();
            OnlineEpisodes.AddRange(partialWrite ? rows.Take(30) : rows);
            if (partialWrite)
                CancelEpisodeWrite?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (partialWrite || outcome == "full-write-response-lost")
                throw new HttpRequestException("分集保存响应丢失");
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
            if (LoseAcceptedSaleResponse) throw new HttpRequestException("提审响应丢失");
            return """{"result":1,"data":{"assetId":7}}""";
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("续传已上传的草稿不需要上传图片。");
    }
}
