using System.Text.Json;
using System.Text.Json.Nodes;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Persistence;
using PlatformPublisher.Weixin.Publishing;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using Xunit;
using static PlatformPublisher.Weixin.Publishing.WeixinSeriesFields;

namespace PlatformPublisher.Weixin.Tests;

public sealed class WeixinSeriesFormServiceTests
{
    [Fact]
    public async Task SavedProjectFormFeedsBrowserAndApiWithoutChangingSource()
    {
        using var fixture = new Fixture();
        var preset = new WeixinSeriesPreset
        {
            Name = "漫剧",
            Values = new() { [DramaType] = "自动", [TrialSeconds] = "80", [Producer] = "方案制作方", [EpisodeMode] = "全部" },
        };
        fixture.Store.Save("first", new() { DefaultId = preset.Id, Presets = [preset] });
        fixture.Store.SaveProject("first", fixture.Directory, new(preset.Id, new() { [Producer] = "当前项目制作方" }, PresetSnapshot: preset));
        var form = fixture.Store.LoadProject("first", fixture.Directory);
        Assert.Null(fixture.Store.LoadProject("second", fixture.Directory));
        Assert.Empty(fixture.Store.Load("second").Presets);

        var job = fixture.NewJob();
        var preview = await fixture.Service.PreviewAsync(job, form, CancellationToken.None);
        Assert.Empty(preview.Errors);
        Assert.Equal("当前项目制作方", PreviewValue(preview, Producer).Value);
        Assert.Equal("本项目覆盖", PreviewValue(preview, Producer).Source);
        Assert.Equal("漫剧", PreviewValue(preview, DramaType).Value);
        Assert.Equal("4", PreviewValue(preview, FreeEpisodes).Value);
        Assert.Equal("report.png", Path.GetFileName(PreviewValue(preview, Report).Value));
        Assert.Equal(WeixinSeriesFieldStatus.Unused, PreviewValue(preview, Seal).Status);
        Assert.Contains("100 秒", preview.TrialSummary);
        Assert.All(preview.Episodes, item => Assert.True(item.Selected));

        var source = await File.ReadAllTextAsync(fixture.Config);
        fixture.Store.SaveAccountForm("first", new() { [FreeEpisodes] = "3", [Producer] = "新的账号制作方" });
        var effective = await fixture.Service.PrepareUploadAsync(job, null, CancellationToken.None);
        Assert.NotNull(effective);
        var browser = new WeixinSeriesConfigOverrideService(fixture.Directory).Prepare(job, effective);
        Assert.Equal(4, browser!.SelectedVideoCount);
        var api = await WeixinSeriesApiProject.LoadAsync(effective!, job.ProjectName,
            new WeixinPublishOptions { SeriesUploadMode = WeixinSeriesUploadMode.ApiSubmit, EpisodeSelectionMode = "range" },
            1, CancellationToken.None);
        Assert.Equal("当前项目制作方", api.Form!.Producer);
        Assert.Equal(4, api.Form.TrialCount);
        Assert.Equal(4, api.EpisodeCount);
        Assert.Equal(source, await File.ReadAllTextAsync(fixture.Config));
        var otherAccount = fixture.NewJob();
        otherAccount.AccountId = "second";
        Assert.Null(await fixture.Service.PrepareUploadAsync(otherAccount, null, CancellationToken.None));
    }

    [Fact]
    public async Task PreviewReportsMissingMaterialsAndExplicitEpisodes()
    {
        using var fixture = new Fixture();
        fixture.Store.SaveAccountForm("first", new()
        {
            [EpisodeMode] = "指定集数", [EpisodeIndexes] = "2,6-7", [Identity] = "剧目发行方",
            [Qualification] = "普通微短剧", [AiOwnershipMode] = "启用",
        });
        var preview = await fixture.Service.PreviewAsync(fixture.NewJob(WeixinSeriesUploadMode.ApiSubmit), null, CancellationToken.None);
        Assert.Contains(preview.Errors, error => error.Contains("6、7"));
        Assert.Contains(preview.Errors, error => error.Contains("备案号"));
        Assert.Contains(preview.Errors, error => error.Contains("授权证明"));
        Assert.Contains(preview.Errors, error => error.Contains("AI 软件权属证明"));
        Assert.Equal(2, Assert.Single(preview.Episodes, item => item.Selected).Number);
    }

    [Fact]
    public async Task CancellingThePreviewLeavesNoProjectConfigurationChanges()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Service.PreviewAsync(fixture.NewJob(), null, cancellation.Token));
        Assert.Null(fixture.Store.LoadProject("first", fixture.Directory));
    }

    [Fact]
    public void AccountFormReadsThePriorDefaultAndAnExplicitClearDoesNotRestoreIt()
    {
        using var fixture = new Fixture();
        var legacyDefault = new WeixinSeriesPreset { Values = new() { [Producer] = "原账号默认制作方" } };
        var unusedPreset = new WeixinSeriesPreset { Values = new() { [Producer] = "未启用的制作方" } };
        fixture.Store.Save("first", new() { DefaultId = legacyDefault.Id, Presets = [unusedPreset, legacyDefault] });
        fixture.Store.Save("second", new() { Presets = [unusedPreset] });

        Assert.Equal("原账号默认制作方", fixture.Store.LoadAccountForm("first")[Producer]);
        Assert.Empty(fixture.Store.LoadAccountForm("second"));
        fixture.Store.SaveAccountForm("first", []);
        Assert.Empty(fixture.Store.LoadAccountForm("first"));
        Assert.Equal(legacyDefault.Id, fixture.Store.Load("first").DefaultId);
    }

    [Fact]
    public async Task AccountFormsAreIsolatedAndNewProjectFormsInheritTheLatestSavedValues()
    {
        using var fixture = new Fixture();
        fixture.Store.SaveAccountForm("first", new() { [Producer] = "账号甲", [DramaType] = "漫剧" });
        fixture.Store.SaveAccountForm("second", new() { [Producer] = "账号乙", [DramaType] = "真人" });
        var first = fixture.NewJob();
        var second = fixture.NewJob();
        second.AccountId = "second";
        var project = new WeixinSeriesProjectForm("", new() { [Title] = "项目剧名" });
        fixture.Store.SaveProject(first.AccountId, first.ProjectDirectory, project);

        var firstPreview = await fixture.Service.PreviewAsync(first, project, CancellationToken.None);
        var secondPreview = await fixture.Service.PreviewAsync(second, null, CancellationToken.None);
        Assert.Equal("账号甲", PreviewValue(firstPreview, Producer).Value);
        Assert.Equal("账号配置", PreviewValue(firstPreview, Producer).Source);
        Assert.Equal("项目剧名", PreviewValue(firstPreview, Title).Value);
        Assert.Equal("账号乙", PreviewValue(secondPreview, Producer).Value);
        Assert.Equal("测试剧", PreviewValue(secondPreview, Title).Value);

        fixture.Store.SaveAccountForm("first", new() { [Producer] = "账号甲更新", [DramaType] = "漫剧" });
        var effective = await fixture.Service.PrepareUploadAsync(first, null, CancellationToken.None);
        Assert.NotNull(effective);
        var api = await WeixinSeriesApiProject.LoadAsync(effective!, first.ProjectName,
            new WeixinPublishOptions { SeriesUploadMode = WeixinSeriesUploadMode.ApiSubmit },
            1, CancellationToken.None);
        Assert.Equal("账号甲更新", api.Form!.Producer);
        Assert.Equal("账号乙", fixture.Store.LoadAccountForm("second")[Producer]);
    }

    [Fact]
    public async Task UploadOnlyUsesSelectedMaterialsAndVideosWithoutRequiringSubmissionFields()
    {
        using var fixture = new Fixture();
        var root = JsonNode.Parse(File.ReadAllText(fixture.Config))!.AsObject();
        root["first_page"]!["actions"] = JsonNode.Parse("""
            [{"type":"upload","label":"剧目海报","paths":["poster.jpg"]}]
            """);
        File.WriteAllText(fixture.Config, root.ToJsonString());
        fixture.Store.SaveAccountForm("first", new() { [DramaType] = "自动", [GenerateText] = "启用", [TrialSeconds] = "bad" });
        fixture.Store.SaveProject("first", fixture.Directory, new("", new() { [EpisodeMode] = "指定集数", [EpisodeIndexes] = "2" }));
        var job = fixture.NewJob(WeixinSeriesUploadMode.ApiUpload);
        var preview = await fixture.Service.PreviewAsync(job, fixture.Store.LoadProject("first", fixture.Directory), CancellationToken.None);
        Assert.Empty(preview.Errors);
        Assert.Equal(WeixinSeriesFieldStatus.Unused, PreviewValue(preview, Intro).Status);
        Assert.Equal(2, Assert.Single(preview.Episodes, episode => episode.Selected).Number);

        var path = await fixture.Service.PrepareUploadAsync(job, null, CancellationToken.None);
        var result = await WeixinSeriesApiProject.LoadAsync(path!, job.ProjectName, WeixinPublishOptions.FromJob(job),
            job.PublishCount, CancellationToken.None);
        Assert.Null(result.Form);
        Assert.Equal(new[] { "poster.jpg", "第2集.mp4" }, result.Files.Select(file => file.Name));
    }

    [Fact]
    public async Task BrowserAndApiUseTheSameActorPhotoPairingAndBrowserWaitsForAiProofField()
    {
        using var fixture = new Fixture();
        fixture.Store.SaveAccountForm("first", new() { [RecommendationMode] = "不填写", [Recommendation] = "旧账号推荐语" });
        var photos = new[] { Path.Combine(fixture.Directory, "a.jpg"), Path.Combine(fixture.Directory, "b.jpg") };
        foreach (var path in photos) File.WriteAllText(path, "photo");
        fixture.Store.SaveProject("first", fixture.Directory, new("", new()
        {
            [DramaType] = "真人", [AiDeclared] = "是", [AiProduction] = "prove.png",
            [AiOwnershipMode] = "启用", [AiOwnership] = "report.png",
            [ActorRows] = JsonSerializer.Serialize(new WeixinSeriesActorRow[]
            {
                new("演员甲", "角色甲", "简介甲", photos[0]), new("演员乙", "角色乙", "简介乙", photos[1]),
            }),
        }));

        var browserJob = fixture.NewJob();
        var browserPath = await fixture.Service.PrepareUploadAsync(browserJob, null, CancellationToken.None);
        var browserActions = JsonNode.Parse(File.ReadAllText(browserPath!))!["first_page"]!["actions"]!.AsArray();
        Assert.DoesNotContain(browserActions, action => (string?)action?["label"] == Recommendation);
        var toggle = Assert.Single(browserActions, action => (string?)action?["label"] == AiDeclared);
        Assert.Equal(AiProduction, (string?)toggle!["reveal_label"]);
        var proof = Assert.Single(browserActions, action => (string?)action?["label"] == AiProduction);
        Assert.True(browserActions.IndexOf(toggle) < browserActions.IndexOf(proof));
        var fill = Assert.Single(browserActions, action => (string?)action?["type"] == "fill_actors");
        Assert.Equal(photos, fill!["actors"]!.AsArray().Select(row => (string?)row!["photo_path"]));
        Assert.DoesNotContain(browserActions, action => (string?)action?["label"] == ActorPhotos);
        Assert.DoesNotContain(browserActions, action => (string?)action?["label"] == AiOwnership);

        var apiJob = fixture.NewJob(WeixinSeriesUploadMode.ApiSubmit);
        var apiPath = await fixture.Service.PrepareUploadAsync(apiJob, null, CancellationToken.None);
        var api = await WeixinSeriesApiProject.LoadAsync(apiPath!, apiJob.ProjectName, WeixinPublishOptions.FromJob(apiJob),
            apiJob.PublishCount, CancellationToken.None);
        Assert.Equal(new[] { "演员甲", "演员乙" }, api.Form!.Actors.Select(row => row.Name));
        Assert.Equal(photos, api.Files.Where(file => file.Label == ActorPhotos).Select(file => file.Path));
        Assert.Equal("", api.Form.Tagline);
        var receipts = api.Files.Select(file => new WeixinSeriesApiReceipt(file,
            file.Episode?.ToString() ?? (file.Label == AiOwnership ? "ownership" : file.Label == AiProduction ? "production-ai" : file.Name))).ToList();
        var payload = api.Form.BuildPayload(receipts)["extraInfo"]!;
        Assert.Contains(payload["copyright"]!["proofOfProduction"]!.AsArray(), id => (string?)id == "production-ai");
        var ownership = Assert.Single(payload["otherInfo"]!["aiSoftwareOwnershipProofList"]!.AsArray());
        Assert.Equal("ownership", (string?)ownership!["mediaId"]);
    }

    [Fact]
    public async Task QualifiedDistributorsKeepPermitAndAuthorizationAndSkipOtherMaterialBranches()
    {
        using var fixture = new Fixture();
        var original = JsonNode.Parse(File.ReadAllText(fixture.Config))!.AsObject();
        original["first_page"]!["include_ai_software_ownership_proof"] = false;
        File.WriteAllText(fixture.Config, original.ToJsonString());
        fixture.Store.SaveAccountForm("first", new() { [DramaType] = "漫剧" });
        var form = new WeixinSeriesProjectForm("", new()
        {
            [Identity] = "剧目发行方", [Qualification] = "普通微短剧", [Permit] = "备案0001",
            [QualificationFile] = "prove.png", [Authorization] = "prove.png",
            [AiDeclared] = "否", [AiProduction] = "unused-missing.png", [AiOwnership] = "unused-missing.png",
        });
        fixture.Store.SaveProject("first", fixture.Directory, form);
        var job = fixture.NewJob(WeixinSeriesUploadMode.ApiSubmit);
        var preview = await fixture.Service.PreviewAsync(job, form, CancellationToken.None);
        Assert.Empty(preview.Errors);
        Assert.Equal("关闭", PreviewValue(preview, AiOwnershipMode).Value);
        Assert.Equal(WeixinSeriesFieldStatus.Unused, PreviewValue(preview, AiOwnership).Status);
        Assert.Equal(WeixinSeriesFieldStatus.Unused, PreviewValue(preview, Report).Status);
        Assert.Equal(WeixinSeriesFieldStatus.Unused, PreviewValue(preview, Actors).Status);
        var effective = await fixture.Service.PrepareUploadAsync(job, null, CancellationToken.None);
        var api = await WeixinSeriesApiProject.LoadAsync(effective!, job.ProjectName, WeixinPublishOptions.FromJob(job),
            job.PublishCount, CancellationToken.None);
        Assert.Equal("备案0001", api.Form!.PermitNumber);
        Assert.Null(api.Form.CostWan);
        Assert.Single(api.Files, file => file.Label == Authorization);
        Assert.DoesNotContain(api.Files, file => file.Label is AiProduction or AiOwnership or Qualification);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingCostReportIsGeneratedByDefaultEvenWhenTheOldSwitchWasOff(bool legacySwitch)
    {
        using var fixture = new Fixture(new CostReportProjectParser());
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        var root = JsonNode.Parse(File.ReadAllText(fixture.Config))!;
        var actions = root["first_page"]!["actions"]!.AsArray();
        actions.Remove(Assert.Single(actions, action => (string?)action?["type"] == "upload" &&
            (string?)action?["label"] == Qualification));
        if (legacySwitch)
            actions.Add(new JsonObject
            {
                ["type"] = "upload", ["label"] = Qualification, ["paths"] = new JsonArray(JsonValue.Create("成本报表.png")),
            });
        Assert.Single(actions, action => (string?)action?["field_label"] == DramaType)!["option_text"] = "漫剧";
        foreach (var (label, name) in new[] { (Seal, "seal.png"), (Signature, "sign.png") })
        {
            File.WriteAllBytes(Path.Combine(fixture.Directory, name), png);
            actions.Add(new JsonObject { ["type"] = "upload", ["label"] = label, ["paths"] = new JsonArray(JsonValue.Create(name)) });
        }
        var original = root.ToJsonString();
        File.WriteAllText(fixture.Config, original);
        const string retired = "生成成本报表";
        if (legacySwitch)
        {
            fixture.Store.SaveAccountForm("first", new() { [retired] = "关闭" });
            fixture.Store.SaveProject("first", fixture.Directory, new("", new() { [retired] = "关闭" }));
            Assert.Empty(fixture.Store.LoadAccountForm("first"));
            Assert.Empty(fixture.Store.LoadProject("first", fixture.Directory)!.Values);
        }

        var job = fixture.NewJob(WeixinSeriesUploadMode.ApiSubmit);
        var preview = await fixture.Service.PreviewAsync(job, null, CancellationToken.None);
        Assert.Empty(preview.Errors);
        Assert.Equal("自动生成", PreviewValue(preview, Report).Source);
        Assert.DoesNotContain(preview.Fields, field => field.Key == retired);
        var config = await fixture.Service.PrepareUploadAsync(job, null, CancellationToken.None);
        var api = await WeixinSeriesApiProject.LoadAsync(config!, job.ProjectName, WeixinPublishOptions.FromJob(job),
            job.PublishCount, CancellationToken.None);
        var report = Assert.Single(api.Files, file => file.Label == Qualification);
        Assert.Equal("成本报表.png", report.Name);
        Assert.Equal(png[..8], (await File.ReadAllBytesAsync(report.Path))[..8]);
        Assert.DoesNotContain(api.Files, file => file.Label is Seal or Signature);
        Assert.Equal(original, await File.ReadAllTextAsync(fixture.Config));
    }

    [Fact]
    public async Task ExistingProjectCostReportIsReusedWhenTheFormDoesNotReferenceIt()
    {
        using var fixture = new Fixture();
        var root = JsonNode.Parse(File.ReadAllText(fixture.Config))!;
        var actions = root["first_page"]!["actions"]!.AsArray();
        actions.Remove(Assert.Single(actions, action => (string?)action?["type"] == "upload" &&
            (string?)action?["label"] == Qualification));
        Assert.Single(actions, action => (string?)action?["field_label"] == DramaType)!["option_text"] = "漫剧";
        File.WriteAllText(fixture.Config, root.ToJsonString());
        var existing = Path.Combine(fixture.Directory, "成本报表.png");
        File.Copy(Path.Combine(fixture.Directory, "report.png"), existing);

        var job = fixture.NewJob(WeixinSeriesUploadMode.ApiSubmit);
        var config = await fixture.Service.PrepareUploadAsync(job, null, CancellationToken.None);
        var api = await WeixinSeriesApiProject.LoadAsync(config!, job.ProjectName, WeixinPublishOptions.FromJob(job),
            job.PublishCount, CancellationToken.None);
        Assert.Equal(existing, Assert.Single(api.Files, file => file.Label == Qualification).Path);
    }

    private static WeixinSeriesFormValue PreviewValue(WeixinSeriesFormPreview preview, string key) =>
        Assert.Single(preview.Fields, item => item.Key == key);

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = System.IO.Directory.CreateTempSubdirectory("weixin-series-preset-");
        public string Directory => _root.FullName;
        public string Config => Path.Combine(Directory, "weixin-channel-submit.json");
        public WeixinSeriesPresetStore Store { get; }
        public WeixinSeriesFormService Service { get; }

        public Fixture(IProjectInfoParser? parser = null)
        {
            Store = new WeixinSeriesPresetStore(new AccountJsonSettingStore(new PlatformDatabase(Path.Combine(Directory, "app.db"))));
            Service = new WeixinSeriesFormService(Store, new FakeProbe(), parser ?? new UnusedProjectParser(), EmptyAiRuntimeSettingsProvider.Instance, Directory);
            File.WriteAllText(Path.Combine(Directory, "简介.txt"), "剧集类型：漫剧\n");
            foreach (var file in new[] { "poster.jpg", "prove.png", "report.png", "第1集.mp4", "第2集.mp4", "第3集.mp4", "第4集.mp4" })
                File.WriteAllText(Path.Combine(Directory, file), "fixture");
            File.WriteAllText(Config, """
                {
                  "first_page": { "actions": [
                    { "type": "fill", "label": "剧目名称", "value": "测试剧" },
                    { "type": "fill", "label": "剧目简介", "value": "测试简介" },
                    { "type": "fill", "label": "制作方名称", "value": "原制作公司" },
                    { "type": "fill", "label": "总集数", "value": "4" },
                    { "type": "fill", "label": "试看集数", "value": "3" },
                    { "type": "fill", "label": "制作成本", "value": "12" },
                    { "type": "choose", "field_label": "剧目类型", "option_text": "真人" },
                    { "type": "upload", "label": "剧目海报", "paths": ["poster.jpg"] },
                    { "type": "upload", "label": "剧目制作证明材料", "paths": ["prove.png"] },
                    { "type": "upload", "label": "剧目资质", "paths": ["report.png"] },
                    { "type": "set_checked", "label": "我已知悉并同意", "enabled": true }
                  ] },
                  "second_page": { "upload": { "paths": ["第1集.mp4","第2集.mp4","第3集.mp4","第4集.mp4"] } }
                }
                """);
        }

        public PublishJob NewJob(WeixinSeriesUploadMode mode = WeixinSeriesUploadMode.Browser) => new()
        {
            AccountId = "first", ProjectDirectory = Directory, ProjectName = "测试剧",
            PlatformOptionsJson = new WeixinPublishOptions { SeriesUploadMode = mode }.ToJson(),
        };

        public void Dispose() => _root.Delete(recursive: true);
    }

    private sealed class FakeProbe : IExternalProcessRunner
    {
        public Task<ExternalProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory,
            CancellationToken cancellationToken) => Task.FromResult(new ExternalProcessResult(0, "25", ""));
    }

    private sealed class UnusedProjectParser : IProjectInfoParser
    {
        public Task<ProjectInfo> ParseAsync(string projectDir, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class CostReportProjectParser : IProjectInfoParser
    {
        public Task<ProjectInfo> ParseAsync(string projectDir, CancellationToken cancellationToken) =>
            Task.FromResult(new ProjectInfo("原剧名", "测试剧", null, null, null, null, 4, 10, 12, "测试制作方", projectDir, ""));
    }
}
