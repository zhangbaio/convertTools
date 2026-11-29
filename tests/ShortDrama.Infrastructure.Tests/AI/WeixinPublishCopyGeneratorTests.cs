using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ShortDrama.Infrastructure.AI;
using ShortDrama.Infrastructure.Parsing;
using ShortDrama.Core.Models;
using Xunit;

namespace ShortDrama.Infrastructure.Tests.AI;

public sealed class WeixinPublishCopyGeneratorTests
{
    private const string Description = "这场重逢牵动了旧日心事，面对无法轻易说出口的真相，她还愿意相信眼前的人吗？";

    [Fact]
    public async Task MissingIntroIsAllowedAndOnlyInvalidFieldsAreRetried()
    {
        using var handler = new ChatHandler(
            JsonSerializer.Serialize(new { title = "原来的剧名", description = Description, recommendation = "重逢能否放下旧心事" }),
            """{"title":"春山藏旧约"}""");
        using var http = new HttpClient(handler);
        var result = await new WeixinPublishCopyGenerator(http).GenerateAsync("https://model.example/v1", "test-key",
            "test-model", 30, "原来的剧名", "", null, null, CancellationToken.None);

        Assert.Equal("春山藏旧约", result.Title);
        Assert.Equal(Description, result.Description);
        Assert.Equal("", handler.Inputs[0].GetProperty("original_description").GetString());
        Assert.Equal(new[] { "title" }, handler.Inputs[1].GetProperty("requested_fields").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(Description, handler.Inputs[1].GetProperty("accepted_fields").GetProperty("description").GetString());
    }

    [Theory]
    [InlineData("title", "新 剧名")]
    [InlineData("title", "春风吹又生啊")]
    [InlineData("description", "太短")]
    [InlineData("description", "这场重逢牵动了旧日心事，面对无法轻易说出口的真相，她还愿意相信眼前的人吗?")]
    [InlineData("recommendation", "重逢了！")]
    [InlineData("recommendation", "逆风翻盘，活出精彩")]
    public void FieldValidationRejectsUnsupportedText(string key, string value) =>
        Assert.NotNull(WeixinPublishCopyGenerator.Validate(key, value, "春风吹又生"));

    [Fact]
    public async Task WorkflowRewriteWritesAllThreeFieldsAndRetainsAnOriginallyBlankSynopsisOnRerun()
    {
        var directory = Directory.CreateTempSubdirectory("weixin-copy-test-");
        try
        {
            var info = Path.Combine(directory.FullName, "短剧信息.txt");
            await File.WriteAllTextAsync(info, "原剧名：春风吹又生\n新剧名：春风吹又生\n简介：\n集数：12\n制作公司：测试公司\n成本：8\n");
            var config = Path.Combine(directory.FullName, "config.json");
            await File.WriteAllTextAsync(config, """
                {"WeixinPublishCopyMode":true,"AiTextEndpoint":"https://model.example/v1","AiTextModel":"test-model"}
                """);
            var modelOutput = JsonSerializer.Serialize(new { title = "归人问春山", description = Description, recommendation = "旧心事遇上新答案" });
            using var handler = new ChatHandler(modelOutput, modelOutput);
            using var http = new HttpClient(handler);
            var rewriter = new ProjectInfoRewriter(new TxtProjectInfoParser(), http, NullLogger<ProjectInfoRewriter>.Instance);
            var request = new ProjectInfoRewriteRequest(directory.FullName, config, info, Overwrite: true);
            await rewriter.RewriteAsync(request, CancellationToken.None);
            var result = await rewriter.RewriteAsync(request, CancellationToken.None);
            Assert.Equal("归人问春山", result.Title);
            Assert.Equal("旧心事遇上新答案", result.Tagline);
            Assert.Contains("成本: 8", await File.ReadAllTextAsync(info));
            Assert.All(handler.Inputs, input => Assert.Equal("", input.GetProperty("original_description").GetString()));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ChatHandler(params string[] responses) : HttpMessageHandler
    {
        public List<JsonElement> Inputs { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var requestJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            using var input = JsonDocument.Parse(requestJson.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            Inputs.Add(input.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content = responses[Inputs.Count - 1] } } } }),
            };
        }
    }
}
