using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PlatformPublisher.Iqiyi.Publishing;
using PlatformPublisher.Persistence;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure.Parsing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace PlatformPublisher.Iqiyi.Tests;

public sealed class IqiyiAiTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("iqiyi-ai-tests-").FullName;

    [Fact]
    public async Task UsesSnapshottedPromptAndRejectsCodesOutsideTheConfiguredOptions()
    {
        using var model = new ModelHandler(illegalCode: true);
        using var http = new HttpClient(model);
        var service = new IqiyiAiService(new TestCatalog(), http);
        var options = new IqiyiAiOptions(TextPrompt: "本方案自己的提示词", CategoryOptions: "C1=都市", TagOptions: "T1=剧情");
        var settings = service.Capture(options);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GenerateTextAsync(TaskItem(), settings, default));
        Assert.Contains("候选", error.Message);
        Assert.Contains("本方案自己的提示词", model.Prompts[0]);
    }

    [Theory]
    [InlineData(IqiyiPosterMode.Direct)]
    [InlineData(IqiyiPosterMode.FixedTitle)]
    public async Task GeneratesBothPosterSizesAndPreservesTheOriginalVerticalComposition(IqiyiPosterMode mode)
    {
        using var model = new ModelHandler();
        using var http = new HttpClient(model);
        var service = new IqiyiAiService(new TestCatalog(), http);
        var item = TaskItem();
        var settings = service.Capture(new IqiyiAiOptions(PosterMode: mode,
            PortraitPrompt: "竖版自定义 {title}", LandscapePrompt: "横版自定义"));
        var output = await service.GeneratePostersAsync(item, settings, Path.Combine(_root, "drafts"), null, default);
        Assert.Equal(IqiyiReviewStatus.Pending, output.Review);
        Assert.Contains("竖版自定义", model.Prompts[0]);
        Assert.Contains("横版自定义", model.Prompts[1]);
        if (mode == IqiyiPosterMode.FixedTitle)
            Assert.Contains("无字底图", model.Prompts[0]);
        else
            Assert.Contains(item.Fields.Title, model.Prompts[0]);
        using var portrait = Image.Load<Rgba32>(output.Portrait);
        using var landscape = Image.Load<Rgba32>(output.Landscape);
        Assert.Equal((1200, 1600), (portrait.Width, portrait.Height));
        Assert.Equal((1920, 1080), (landscape.Width, landscape.Height));
        Assert.True(portrait[20, 20].R > 170);
        Assert.True(landscape[960, 25].R > 170);
        Assert.True(landscape[20, 25].G > 170);
        Assert.True(File.Exists(item.Materials.PortraitPoster));
    }

    [Fact]
    public async Task QueueKeepsAccountPromptsAndRequiresReviewBeforeUsingGeneratedOutput()
    {
        var item = TaskItem();
        var videos = Directory.CreateDirectory(Path.Combine(item.ProjectDirectory, "videos")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(videos, "EP01.mp4"), [1, 2, 3]);
        await File.WriteAllTextAsync(Path.Combine(item.ProjectDirectory, "短剧信息.txt"),
            "原剧名：测试\n集数：1\n制作公司：测试方\n简介：测试原简介");
        var store = new IqiyiWorkspaceStore(new PlatformDatabase(Path.Combine(_root, "app.db")));
        var accountA = new IqiyiAccount(Guid.NewGuid(), "甲", OutputRoot: _root);
        var accountB = new IqiyiAccount(Guid.NewGuid(), "乙", OutputRoot: _root);
        store.SaveAccount(accountA);
        store.SaveAccount(accountB);
        var presetA = SavePreset(accountA.Id, "旧甲提示词");
        SavePreset(accountB.Id, "乙提示词");
        using var model = new ModelHandler();
        using var http = new HttpClient(model);
        IqiyiQueue Open() => new(new(new TxtProjectInfoParser(), new ProbeRunner()), new(), store,
            new IqiyiAiService(new TestCatalog(), http));
        var queue = Open();
        await queue.AddAsync([item.ProjectDirectory], null, null, default, accountA.Id);
        await queue.AddAsync([item.ProjectDirectory], null, null, default, accountB.Id);
        store.SavePreset(presetA with { Ai = new(TextPrompt: "新甲提示词") });
        var items = Open().Load();
        var a = items.Single(job => job.AccountId == accountA.Id);
        var b = items.Single(job => job.AccountId == accountB.Id);
        Assert.Equal("旧甲提示词", a.Ai?.Options.TextPrompt);
        Assert.Equal("乙提示词", b.Ai?.Options.TextPrompt);
        Assert.Equal(IqiyiAiDefaults.PortraitPrompt, a.Ai?.Options.PortraitPrompt);
        Assert.Equal("text", a.Ai?.TextModel?.Id);
        var ids = new HashSet<Guid> { a.Id };
        await queue.RunAsync(ids, IqiyiStep.Precheck | IqiyiStep.AiText | IqiyiStep.Form, false, null, null, null, default);
        a = Open().Load().Single(job => job.Id == a.Id);
        Assert.Equal("测试", a.Fields.Title);
        Assert.Equal("新标题", a.AiText?.Title);
        Assert.Equal(IqiyiReviewStatus.Pending, a.AiText?.Review);
        Assert.Equal(IqiyiStepStatus.Attention, a.StepResults.Form.Status);
        Assert.Contains("旧甲提示词", model.Prompts[0]);
        Assert.Contains("待确认", a.Message);
        queue.SaveForm(a, a.Fields with { Title = a.AiText!.Title }, a.Materials, a.VideoDirectory,
            textReview: IqiyiReviewStatus.Applied);
        await queue.RunAsync(ids, IqiyiStep.AiPoster | IqiyiStep.Form, false, null, null, null, default);
        var review = Open().Load().Single(job => job.Id == a.Id);
        Assert.Equal("新标题", review.AiPoster?.Title);
        Assert.Equal(IqiyiReviewStatus.Pending, review.AiPoster?.Review);
        Assert.Equal(IqiyiStepStatus.Attention, review.StepResults.Form.Status);
        var posters = review.AiPoster!;
        queue.SaveForm(review, review.Fields, review.Materials with
        {
            PortraitPoster = posters.Portrait,
            LandscapePoster = posters.Landscape
        }, review.VideoDirectory, posterReview: IqiyiReviewStatus.Applied);
        await queue.RunAsync(ids, IqiyiStep.All, false, null, null, null, default);
        var ready = Open().Load().Single(job => job.Id == a.Id);
        Assert.Equal("新标题", ready.Receipt?.Title);
        Assert.Equal(IqiyiReviewStatus.Applied, ready.AiText?.Review);
        Assert.Equal(IqiyiReviewStatus.Applied, ready.AiPoster?.Review);
        Assert.True(File.Exists(Path.Combine(ready.Receipt!.PackagePath, "materials", "横版海报.jpg")));
        Assert.Null(Open().Load().Single(job => job.Id == b.Id).AiText);
        Assert.DoesNotContain("test-key", store.LoadHistory().Single().PackagePath);
        Assert.DoesNotContain("test-key", File.ReadAllText(Path.Combine(ready.Receipt!.PackagePath, "爱奇艺发布表单.json")));

        IqiyiSeriesPreset SavePreset(Guid id, string prompt)
        {
            var preset = new IqiyiSeriesPreset(Guid.NewGuid(), "测试方案", IqiyiDramaType.ShortDrama,
                new(), "", AccountId: id, Ai: new(TextPrompt: prompt));
            store.SavePreset(preset);
            store.SetDefaultPreset(preset.Id, id);
            return preset;
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IqiyiQueueItem TaskItem()
    {
        var path = Path.Combine(_root, "海报原图.png");
        using (var source = new Image<Rgba32>(90, 120))
            source.SaveAsPng(path);
        return new(Guid.NewGuid(), _root, null, "原剧名", 1, new("测试剧", "测试简介", "", IqiyiDramaType.ShortDrama,
            "", "", new()), new(PortraitPoster: path), null, Guid.NewGuid(), DateTimeOffset.Now);
    }

    private sealed class TestCatalog : IIqiyiAiCatalog
    {
        public IqiyiAiModel Find(string? id, bool image) => new(image ? "image" : "text", "测试",
            "https://example.test/v1", image ? "image-model" : "text-model");
        public string ResolveKey(IqiyiAiModel model, bool image) => "test-key";
    }

    private sealed class ProbeRunner : IExternalProcessRunner
    {
        public Task<ExternalProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? workingDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(new ExternalProcessResult(0, "codec_type=video\nduration=90\n", ""));
    }

    private sealed class ModelHandler(bool illegalCode = false) : HttpMessageHandler
    {
        public List<string> Prompts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("test-key", request.Headers.Authorization?.Parameter);
            if (request.RequestUri!.AbsolutePath.EndsWith("/chat/completions"))
            {
                Prompts.Add(body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
                var result = JsonSerializer.Serialize(new
                {
                    title = "新标题", description = "新简介", recommendation = "新推荐语",
                    singleCode = illegalCode ? "不存在的代码" : "", tagCodes = illegalCode ? new[] { "T1" } : Array.Empty<string>()
                });
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { choices = new[] { new { message = new { content = result } } } })
                };
            }
            Assert.EndsWith("/images/generations", request.RequestUri.AbsolutePath);
            var prompt = body.RootElement.GetProperty("prompt").GetString()!;
            Prompts.Add(prompt);
            var landscape = prompt.Contains("16:9");
            using var generated = landscape
                ? new Image<Rgba32>(320, 180, new Rgba32(18, 220, 30))
                : new Image<Rgba32>(120, 160, new Rgba32(235, 25, 35));
            using var bytes = new MemoryStream();
            await generated.SaveAsPngAsync(bytes, ct);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { data = new[] { new { b64_json = Convert.ToBase64String(bytes.ToArray()) } } })
            };
        }
    }
}
