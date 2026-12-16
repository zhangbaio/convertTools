using System.Net;
using System.Text;
using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouPublishInfoServiceTests
{
    private const string SyntheticInfo = "原剧名：原来的剧名\n简介：原来的简介。\n集数：55\n";

    [Fact]
    public async Task Known_model_retries_truncation_and_plain_text_then_writes_valid_fields()
    {
        using var handler = new Replies(
            Completion("{\"title\":\"", "length"), Completion("下面是回复，无 JSON", "stop"), Completion(ValidCompletion()));
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-info-");
        try
        {
            var path = CreateInfo(directory.FullName);
            var progress = new CapturedProgress();
            await PrepareAsync(directory.FullName, http, progress);

            Assert.Equal(3, handler.Bodies.Count);
            Assert.All(handler.Bodies, body =>
            {
                Assert.False(body.TryGetProperty("response_format", out _));
                Assert.False(body.TryGetProperty("max_completion_tokens", out _));
                var prompt = body.GetProperty("messages")[0].GetProperty("content").GetString();
                Assert.StartsWith("只生成合法 JSON。", prompt);
                Assert.Contains("rewrite_description", prompt);
            });
            Assert.Contains("被截断", UserPrompt(handler.Bodies[1]));
            Assert.Contains("有效的 JSON 对象", UserPrompt(handler.Bodies[2]));
            Assert.Contains(progress.Messages, message => message.Contains("finish_reason=length") && message.Contains("HTTP 200"));
            Assert.Contains(progress.Messages, message => message.Contains("第 3/3 次请求") && message.Contains("已通过校验"));
            Assert.Contains("新剧名：归途灯火", File.ReadAllText(path));
            Assert.Contains("原简介：原来的简介。", File.ReadAllText(path));
            Assert.Contains($"简介：{Synopsis()}", File.ReadAllText(path));
            using var input = JsonDocument.Parse(UserPrompt(handler.Bodies[0]));
            Assert.Equal("原来的简介。", input.RootElement.GetProperty("synopsis").GetString());
            Assert.True(input.RootElement.GetProperty("rewrite_description").GetBoolean());
            Assert.Equal(200, input.RootElement.GetProperty("description_max_length").GetInt32());
            Assert.Equal(2, KuaishouSeriesDraftClient.ReadAudienceGender(Path.GetDirectoryName(path)!, enterprise: true));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RepairsOnlyFailedFieldsAndResolvesCandidateNumbersBeforeWriting()
    {
        var first = PublishPayload();
        first["title"] = "灯火再亮起来";
        first["short_title"] = "太短";
        first["tags"] = JsonSerializer.SerializeToNode(new[] { "家庭", "乡村", "目录之外" });
        first["categories"] = JsonSerializer.SerializeToNode(new[] { 42 });
        first["plots"] = JsonSerializer.SerializeToNode(new[] { 1 });
        using var handler = new Replies(
            Completion(first.ToJsonString()),
            Completion("""{"title":"不应覆盖","short_title":"灯火再亮起来","tags":[1,2,42],"categories":[2]}"""),
            Completion("""{"short_title":"太短","categories":[42],"tags":[1,"2",3]}"""));
        using var http = new HttpClient(handler);
        var catalog = KuaishouSeriesCatalog.Parse("""
            {"miniSeriesTagIdList":[{"tagId":17,"tagName":"家庭"},{"tagId":23,"tagName":"乡村"},{"tagId":31,"tagName":"年代"}],
             "plotList":[{"plotId":41,"plotDesc":"守护家人"}]}
            """);
        var directory = Directory.CreateTempSubdirectory("kuaishou-info-");
        try
        {
            var path = CreateInfo(directory.FullName);
            await new KuaishouPublishInfoService(http, (_, _) => Task.FromResult(catalog)).PrepareAsync(
                directory.FullName, new(), new("https://example.test/v1", "test-key", "test-model", 10, "只生成合法 JSON。"),
                rewrite: true, autoFill: true, enterprise: false, progress: null, CancellationToken.None,
                preparedVideoPath: Path.Combine(directory.FullName, "no-video-needed.mp4"));

            using var firstInput = JsonDocument.Parse(UserPrompt(handler.Bodies[0]));
            var categories = firstInput.RootElement.GetProperty("category_option_ids");
            Assert.Equal(2, categories[1].GetProperty("id").GetInt32());
            Assert.Equal("乡村", categories[1].GetProperty("label").GetString());

            using var secondInput = JsonDocument.Parse(UserPrompt(handler.Bodies[1]));
            var secondRetry = secondInput.RootElement.GetProperty("retry");
            Assert.Equal(new[] { "short_title", "tags", "categories" },
                secondRetry.GetProperty("fields").EnumerateArray().Select(field => field.GetString()));
            Assert.Equal("灯火再亮起来", secondRetry.GetProperty("keep_fields").GetProperty("title").GetString());

            using var thirdInput = JsonDocument.Parse(UserPrompt(handler.Bodies[2]));
            var thirdRetry = thirdInput.RootElement.GetProperty("retry");
            Assert.Equal("tags", Assert.Single(thirdRetry.GetProperty("fields").EnumerateArray()).GetString());
            Assert.Equal("灯火再亮起来", thirdRetry.GetProperty("keep_fields").GetProperty("short_title").GetString());

            var info = await File.ReadAllTextAsync(path);
            Assert.Contains("新剧名：灯火再亮起来", info);
            Assert.Contains("短标题：灯火再亮起来", info);
            Assert.Contains("标签：家庭 乡村 年代", info);
            using var written = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(Path.GetDirectoryName(path)!, "kuaishou-auto-fill.json")));
            Assert.Equal(23, written.RootElement.GetProperty("tag_list")[0].GetInt32());
            Assert.Equal(41, written.RootElement.GetProperty("plot_list")[0].GetInt32());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptsTheSameMainAndShortTitle(bool repairMainTitle)
    {
        const string sharedTitle = "灯火再亮起来";
        var first = PublishPayload();
        first["title"] = repairMainTitle ? "无" : sharedTitle;
        using var handler = repairMainTitle
            ? new Replies(Completion(first.ToJsonString()), Completion(JsonSerializer.Serialize(new { title = sharedTitle })))
            : new Replies(Completion(first.ToJsonString()));
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-info-");
        try
        {
            var path = CreateInfo(directory.FullName);
            await PrepareAsync(directory.FullName, http);
            Assert.Equal(repairMainTitle ? 2 : 1, handler.Bodies.Count);
            if (repairMainTitle)
            {
                using var input = JsonDocument.Parse(UserPrompt(handler.Bodies[1]));
                var retry = input.RootElement.GetProperty("retry");
                Assert.Equal("title", Assert.Single(retry.GetProperty("fields").EnumerateArray()).GetString());
                Assert.Equal(sharedTitle, retry.GetProperty("keep_fields").GetProperty("short_title").GetString());
            }
            var info = await File.ReadAllTextAsync(path);
            Assert.Contains($"新剧名：{sharedTitle}", info);
            Assert.Contains($"短标题：{sharedTitle}", info);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Seed_model_request_stays_a_plain_chat_completion()
    {
        using var handler = new Replies(Completion(ValidCompletion()));
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-info-");
        try
        {
            CreateInfo(directory.FullName);
            await PrepareAsync(directory.FullName, http);

            var body = Assert.Single(handler.Bodies);
            Assert.Equal("doubao-seed-2-1-lite-260915", body.GetProperty("model").GetString());
            Assert.Equal(0.4, body.GetProperty("temperature").GetDouble());
            Assert.Equal("disabled", body.GetProperty("thinking").GetProperty("type").GetString());
            Assert.False(body.TryGetProperty("response_format", out _));
            Assert.False(body.TryGetProperty("max_completion_tokens", out _));
            Assert.StartsWith("只生成合法 JSON。", body.GetProperty("messages")[0].GetProperty("content").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("format", 3, "JSON 对象")]
    [InlineData("invalid-fields", 3, "字段校验")]
    [InlineData("auth", 1, "鉴权失败")]
    [InlineData("forbidden", 1, "鉴权失败")]
    [InlineData("overdue", 1, "豆包 API 账号欠费，请充值后重试")]
    [InlineData("refusal", 1, "明确拒绝")]
    public async Task Terminal_or_exhausted_failures_preserve_source_and_never_log_response_text(
        string scenario, int attempts, string expected)
    {
        var reply = scenario switch
        {
            "format" => Completion("raw-sensitive-text"),
            "invalid-fields" => Completion("""{"title":"raw-sensitive-text"}"""),
            "forbidden" => (HttpStatusCode.Forbidden, """{"error":{"code":"AccessDenied","message":"raw-sensitive-text"}}"""),
            "overdue" => (HttpStatusCode.Forbidden, """{"error":{"code":"AccountOverdueError","message":"raw-sensitive-text"}}"""),
            "auth" => (HttpStatusCode.Unauthorized, """{"error":{"message":"raw-sensitive-text"}}"""),
            _ => Completion("raw-sensitive-text", "content_filter"),
        };
        using var handler = new Replies(reply, reply, reply);
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-info-");
        try
        {
            var path = CreateInfo(directory.FullName);
            var progress = new CapturedProgress();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PrepareAsync(directory.FullName, http, progress, endpoint: "https://example.test/v1"));
            Assert.Equal(attempts, handler.Bodies.Count);
            Assert.All(handler.Bodies, body =>
            {
                Assert.False(body.TryGetProperty("response_format", out _));
                Assert.False(body.TryGetProperty("max_completion_tokens", out _));
            });
            Assert.Contains(expected, failure.Message);
            Assert.DoesNotContain("raw-sensitive-text", failure.Message + string.Join("", progress.Messages));
            Assert.Equal(SyntheticInfo, File.ReadAllText(path));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Cancellation_after_a_bad_reply_does_not_consume_another_request_or_write_fields()
    {
        using var handler = new Replies(Completion("请重试"));
        using var http = new HttpClient(handler);
        using var cancel = new CancellationTokenSource();
        var directory = Directory.CreateTempSubdirectory("kuaishou-info-");
        try
        {
            var path = CreateInfo(directory.FullName);
            var progress = new CapturedProgress(message =>
            {
                if (message.Contains("将重试"))
                    cancel.Cancel();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                PrepareAsync(directory.FullName, http, progress, ct: cancel.Token));
            Assert.Single(handler.Bodies);
            Assert.Equal(SyntheticInfo, File.ReadAllText(path));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Task PrepareAsync(string directory, HttpClient http, CapturedProgress? progress = null,
        string endpoint = "https://ark.cn-beijing.volces.com/api/v3", CancellationToken ct = default) =>
        new KuaishouPublishInfoService(http).PrepareAsync(directory, new KuaishouPersonalConfig(),
            new(endpoint, "test-key", "doubao-seed-2-1-lite-260915", 10, "只生成合法 JSON。"),
            rewrite: true, autoFill: false, enterprise: true, progress, ct);

    private static string CreateInfo(string directory)
    {
        var workflow = KuaishouArtifactColumnStatusReader.ResolveDirectories(directory).WorkflowDirectory;
        Directory.CreateDirectory(workflow);
        var path = Path.Combine(workflow, "短剧信息.txt");
        File.WriteAllText(path, SyntheticInfo);
        return path;
    }

    private static string ValidCompletion() => JsonSerializer.Serialize(new
    {
        title = "归途灯火", short_title = "灯火再亮起来", description = Synopsis(), tags = new[] { "家庭", "乡村", "年代" },
        audience = "女频",
    });

    [Theory]
    [InlineData("不限", 3)]
    [InlineData("无效受众", 1)]
    public async Task Rewrite_updates_valid_audience_or_preserves_existing_fields(string answer, int expected)
    {
        var response = PublishPayload();
        response["audience"] = answer;
        using var handler = new Replies(Completion(response.ToJsonString()));
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-audience-");
        try
        {
            var workflow = Path.GetDirectoryName(CreateInfo(directory.FullName))!;
            var enterprise = Path.Combine(workflow, "kuaishou-enterprise-auto-fill.json");
            var personal = Path.Combine(workflow, "kuaishou-auto-fill.json");
            await File.WriteAllTextAsync(enterprise, """{"audience_gender":1,"audience_gender_label":"男频","plot_list":[17]}""");
            await File.WriteAllTextAsync(personal, """{"audience_gender":2}""");

            await PrepareAsync(directory.FullName, http);

            Assert.Equal(expected, KuaishouSeriesDraftClient.ReadAudienceGender(workflow, enterprise: true));
            Assert.Equal(2, KuaishouSeriesDraftClient.ReadAudienceGender(workflow, enterprise: false));
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(enterprise));
            Assert.Equal(17, result.RootElement.GetProperty("plot_list")[0].GetInt32());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Missing_audience_retries_and_stops_if_the_project_has_no_valid_value()
    {
        var response = PublishPayload();
        response.Remove("audience");
        var reply = Completion(response.ToJsonString());
        using var handler = new Replies(reply, reply, reply);
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-audience-");
        try
        {
            var path = CreateInfo(directory.FullName);
            var workflow = Path.GetDirectoryName(path)!;
            await File.WriteAllTextAsync(Path.Combine(workflow, "kuaishou-enterprise-auto-fill.json"),
                """{"audience_gender":"无效","audience_gender_label":"未知"}""");

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(directory.FullName, http));

            Assert.Contains("剧集受众", failure.Message);
            Assert.Equal(KuaishouPublishInfoService.MaxAttempts, handler.Bodies.Count);
            Assert.Equal(SyntheticInfo, await File.ReadAllTextAsync(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static string UserPrompt(JsonElement body) =>
        body.GetProperty("messages")[1].GetProperty("content").GetString()!;

    [Fact]
    public void Model_actors_preserve_verified_credit_and_only_fill_missing_name()
    {
        var actors = KuaishouPublishInfoService.ReadActors(Json("""
            {"actors":[{"roleName":"归村医生","actorName":"项目演员","gender":"男"},
                       {"roleName":"合作伙伴","actorName":"未经证实的署名","gender":"女"}]}
            """), "项目演员饰演归村医生，和合作伙伴共同经营诊所。");
        var complete = KuaishouPersonalFormResolver.CompleteActors(new(), actors);
        Assert.Equal(new KuaishouPersonalActor("项目演员", "男", "归村医生"), complete[0]);
        Assert.Equal(new KuaishouPersonalActor("苏晚晴", "女", "合作伙伴"), complete[1]);
    }

    private static (HttpStatusCode, string) Completion(string text, string finish = "stop") =>
        (HttpStatusCode.OK, JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = finish, message = new { content = text } } } }));

    private sealed class CapturedProgress(Action<string>? onMessage = null) : IProgress<string>
    {
        internal List<string> Messages { get; } = [];
        public void Report(string value)
        {
            Messages.Add(value);
            onMessage?.Invoke(value);
        }
    }

    private sealed class Replies(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        internal List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var reply = responses[Bodies.Count];
            Bodies.Add(payload.RootElement.Clone());
            return new HttpResponseMessage(reply.Status) { Content = new StringContent(reply.Body, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public void Catalog_contains_official_audience_category_and_plot()
    {
        Assert.Contains(KuaishouFormCatalog.Audience, option => option.Label == "男频" && option.Value == 1);
        Assert.Contains(KuaishouFormCatalog.Categories, option => option.Label == "甜宠");
        Assert.Contains(KuaishouFormCatalog.Plots, option => option.Label == "豪门赘婿" && option.Value == 1);
    }

    [Fact]
    public void Legacy_title_alias_settings_are_ignored()
    {
        var config = JsonSerializer.Deserialize<KuaishouPersonalConfig>(
            """{"NewTitleAliasEnabled":true,"NewTitleAliasPosition":"prefix","NewTitleAliasValue":"旧别名"}""")!;
        using var legacy = JsonDocument.Parse(
            """{"kuaishou_new_title_alias_enabled":true,"kuaishou_new_title_alias_position":"prefix","kuaishou_new_title_alias_value":"导入别名"}""");

        var import = KuaishouLegacyConfigImporter.ImportElement(
            legacy.RootElement, config, PublishPlatform.KuaishouPersonalRevenue);

        Assert.Equal(0, import.ImportedFields);
        Assert.DoesNotContain("NewTitleAlias", JsonSerializer.Serialize(config));
        Assert.False(KuaishouPersonalFormResolver.SettingsOverlay(config, enterprise: false)
            .ContainsKey("kuaishou_new_title_alias_enabled"));
    }

    [Fact]
    public void Validate_accepts_one_response_and_rejects_a_short_synopsis_or_unknown_option()
    {
        var config = new KuaishouPersonalConfig();
        var valid = Json("""
            {"title":"归途灯火","short_title":"灯火再亮起来","description":"DESCRIPTION","tags":["家庭","乡村","年代"],"audience":"女频","categories":["家庭"],"plots":["守护家人"]}
            """.Replace("DESCRIPTION", Synopsis()));

        Assert.Empty(KuaishouPublishInfoService.Validate(valid, config, "原来的剧名", "原来的简介。", true, true, ""));

        var shortSynopsis = Json("""
            {"title":"归途灯火","short_title":"灯火再亮起来","description":"太短了。","tags":["家庭","乡村","年代"],"audience":"女","categories":["不存在"],"plots":["守护家人"]}
            """);
        var issues = KuaishouPublishInfoService.Validate(shortSynopsis, config, "原来的剧名", "原来的简介。", true, true, "");
        Assert.Contains(issues, issue => issue.Contains("100–200", StringComparison.Ordinal));
        Assert.Contains(issues, issue => issue.Contains("短剧分类", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_still_rejects_using_the_original_title_for_both_fields()
    {
        const string originalTitle = "原来的那部剧";
        var payload = PublishPayload();
        payload["title"] = originalTitle;
        payload["short_title"] = originalTitle;

        var issues = KuaishouPublishInfoService.Validate(Json(payload.ToJsonString()), new(),
            originalTitle, "原来的简介。", true, true, "");

        Assert.Equal(new[] { "新剧名不能与原剧名相同", "短标题不能与原剧名相同" }, issues);
    }

    [Fact]
    public void Validator_rejects_invalid_title_labels_duplicate_options_and_non_array_tags()
    {
        var cases = new (string Field, string JsonValue, string Error)[]
        {
            ("title", "\"归途A火\"", "新剧名"),
            ("title", "\" 归途灯火\"", "新剧名"),
            ("title", "\"归途灯火！\"", "新剧名"),
            ("short_title", "\"灯火亮起123\"", "短标题"),
            ("tags", "[\"家庭\",\"误会\",\"团圆\",\"成长\"]", "3 个"),
            ("tags", "[\"家庭\",\"误会\",\"家庭 \"]", "标签不能重复"),
            ("tags", "[\"家庭\",\"误会\",\"＃团圆\"]", "标签不能带"),
            ("tags", "[\"家庭 团圆\",\"误会\",\"成长\"]", "分隔符"),
            ("tags", "[\"家庭\",\"误会\",42]", "非空字符串"),
            ("tags", "\"家庭 误会 团圆\"", "数组"),
            ("tags", "[\"家庭\",\"乡村\",\"目录外标签\"]", "tag_options"),
            ("audience", "\"女\"", "目标观众"),
            ("categories", "[\"家庭\",\"家庭\"]", "短剧分类不能重复"),
            ("plots", "[\"守护家人\",\"守护家人\"]", "情节不能重复"),
        };
        foreach (var (field, json, error) in cases)
        {
            var payload = PublishPayload();
            payload[field] = System.Text.Json.Nodes.JsonNode.Parse(json);
            var issues = KuaishouPublishInfoService.Validate(Json(payload.ToJsonString()),
                new(), "原来的剧名", "原来的简介。", true, true, "");
            Assert.Contains(issues, issue => issue.Contains(error, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Only_filling_fields_preserves_existing_title_and_ignores_model_description()
    {
        const string existingTitle = "旧剧名·续";
        var payload = PublishPayload();
        payload["title"] = existingTitle;
        payload.Remove("tags");
        var config = new KuaishouPersonalConfig();
        Assert.Empty(KuaishouPublishInfoService.Validate(Json(payload.ToJsonString()),
            config, "原来的剧名", "原来的简介。", false, true, existingTitle));

        payload["description"] = Synopsis().TrimEnd('。') + "！";
        payload.Remove("title");
        var issues = KuaishouPublishInfoService.Validate(Json(payload.ToJsonString()),
            config, "原来的剧名", "原来的简介。", false, true, existingTitle);
        Assert.Contains(issues, issue => issue.Contains("新剧名必须保持"));
        Assert.DoesNotContain(issues, issue => issue.Contains("句号"));
    }

    private static System.Text.Json.Nodes.JsonObject PublishPayload() =>
        System.Text.Json.Nodes.JsonNode.Parse("""
            {"title":"归途灯火","short_title":"灯火再亮起来","description":"DESCRIPTION","tags":["家庭","乡村","年代"],
             "audience":"女频","categories":["家庭"],"plots":["守护家人"]}
            """.Replace("DESCRIPTION", Synopsis()))!.AsObject();

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public void Rewrite_validates_length_including_final_punctuation(int length, bool valid)
    {
        var payload = PublishPayload();
        payload["description"] = new string('文', length - 1) + "。";
        var issues = KuaishouPublishInfoService.Validate(Json(payload.ToJsonString()), new(),
            "原剧名", "原简介。", true, true, "");
        Assert.Equal(valid, issues.Count == 0);
    }

    [Fact]
    public async Task Invalid_synopsis_retries_from_original_and_preserves_previous_version()
    {
        var response = PublishPayload();
        response["description"] = "字数不合格。";
        var reply = Completion(response.ToJsonString());
        using var handler = new Replies(reply, reply, reply);
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-info-");
        try
        {
            var path = CreateInfo(directory.FullName);
            const string existing = "原剧名：原来的剧名\n原简介：真实原简介。\n简介：以前已确认的发布简介。\n";
            await File.WriteAllTextAsync(path, existing);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(directory.FullName, http));
            Assert.Equal(existing, await File.ReadAllTextAsync(path));
            Assert.Equal(3, handler.Bodies.Count);
            Assert.All(handler.Bodies, body =>
            {
                using var input = JsonDocument.Parse(UserPrompt(body));
                Assert.Equal("真实原简介。", input.RootElement.GetProperty("synopsis").GetString());
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Legacy_word_lists_are_ignored_without_retrying_a_valid_form()
    {
        const string title = "锆石旧词";
        var config = JsonSerializer.Deserialize<KuaishouPersonalConfig>("""
            {"Username":"保留原配置","DramaTitlePolicyJson":{"categories":{"自定义":["锆石旧词"]}},
             "SynopsisPolicyJson":"旧词库格式不再校验","ContentPolicyMigrated":true}
            """)!;
        Assert.Equal("保留原配置", config.Username);
        Assert.Empty(KuaishouConfigurationValidator.Validate(config));
        var saved = JsonSerializer.Serialize(config);
        Assert.DoesNotContain("DramaTitlePolicyJson", saved);
        Assert.DoesNotContain("SynopsisPolicyJson", saved);

        var payload = PublishPayload();
        payload["title"] = title;
        using var handler = new Replies(Completion(payload.ToJsonString()));
        using var http = new HttpClient(handler);
        var directory = Directory.CreateTempSubdirectory("kuaishou-legacy-lexicon-");
        try
        {
            var path = CreateInfo(directory.FullName);
            await new KuaishouPublishInfoService(http).PrepareAsync(directory.FullName, config,
                new("https://ark.cn-beijing.volces.com/api/v3", "test-key", "doubao-seed-2-1-lite-260915", 10, "只生成合法 JSON。"),
                rewrite: true, autoFill: false, enterprise: true, progress: null, CancellationToken.None);

            using var prompt = JsonDocument.Parse(UserPrompt(Assert.Single(handler.Bodies)));
            Assert.False(prompt.RootElement.TryGetProperty("compliance", out _));
            Assert.Contains($"新剧名：{title}", await File.ReadAllTextAsync(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Request_timeout_is_a_failure_and_user_stop_stays_a_cancellation()
    {
        using var caller = new CancellationTokenSource();
        var timedOut = new OperationCanceledException();
        var failure = KuaishouPublishInfoService.RequestFailure(timedOut, caller.Token, 120);
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal("快手发布信息请求超时（120 秒）", error.Message);

        caller.Cancel();
        var stopped = KuaishouPublishInfoService.RequestFailure(timedOut, caller.Token, 120);
        Assert.Same(timedOut, stopped);
    }

    [Fact]
    public void Upsert_info_writes_publish_fields_and_drops_the_tagline()
    {
        var updated = KuaishouPublishInfoService.UpsertInfo(
            "原剧名：旧剧\n新剧名：旧剧\n推荐语：旧推荐\n简介：旧简介\n",
            new Dictionary<string, string>
            {
                ["新剧名"] = "归途灯火",
                ["短标题"] = "灯火再亮起来",
                ["简介"] = "新的简介。",
                ["标签"] = "家庭 团圆",
            },
            ["推荐语"]);

        Assert.Contains("新剧名：归途灯火", updated);
        Assert.Contains("短标题：灯火再亮起来", updated);
        Assert.Contains("标签：家庭 团圆", updated);
        Assert.DoesNotContain("推荐语", updated);
        Assert.Contains("原剧名：旧剧", updated);
    }

    [Fact]
    public void Regeneration_compares_against_the_saved_original_synopsis()
    {
        var firstRun = new Dictionary<string, string> { ["简介"] = "原文简介。" };
        Assert.Equal("原文简介。", KuaishouPublishInfoService.SourceSynopsis(firstRun));

        var written = KuaishouPublishInfoService.UpsertInfo(
            "原剧名：旧剧\n简介：原文简介。\n",
            new Dictionary<string, string>
            {
                ["简介"] = "改写后的简介。",
                [KuaishouPublishInfoService.OriginalSynopsisKey] = "原文简介。",
            },
            []);
        var reread = written.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('：', 2))
            .ToDictionary(parts => parts[0], parts => parts[1]);

        Assert.Equal("改写后的简介。", reread["简介"]);
        Assert.Equal("原文简介。", KuaishouPublishInfoService.SourceSynopsis(reread));
    }

    private static string Synopsis()
    {
        var parts = new List<string> { "林晚和哥哥因为一场误会分开，后来在追查旧账时重新理解彼此。" };
        var index = 1;
        while (string.Concat(parts).Length < 100)
            parts.Add($"第{index++}次对话让他们看清了当年不同的选择。");
        return string.Concat(parts);
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
