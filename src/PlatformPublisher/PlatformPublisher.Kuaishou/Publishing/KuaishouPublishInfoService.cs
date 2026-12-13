using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed record KuaishouPublishInfoAiSettings(
    string Endpoint,
    string ApiKey,
    string Model,
    int TimeoutSeconds,
    string Prompt);

/// <summary>
/// 生成并校验快手剧名、发布简介、演员和分类。
/// </summary>
public sealed class KuaishouPublishInfoService
{
    public const int TitleMinLength = 2;
    public const int TitleMaxLength = 12;
    public const int ShortTitleMinLength = 6;
    public const int ShortTitleMaxLength = 16;
    public const int SynopsisMinLength = 100;
    public const int SynopsisMaxLength = 200;
    public const int MaxAttempts = 3;
    public const string OriginalSynopsisKey = "原简介";
    private const string AudiencePromptRule = "根据输入 synopsis 中的原简介判断剧集受众。始终在 JSON 的 audience 字段中从 audience_options 原样选一个最贴合剧情的选项。仅当剧情没有明显受众倾向时选择不限。";
    private const string SynopsisPromptRule = "简介规则以输入的 rewrite_description 为准：true 时根据原简介输出 description，100–200 字（含标点），以句号结尾；false 时省略 description。此规则优先于前面的简介设置。";

    private const string FieldPromptRule = "字段格式以输入为准：short_title 只能是 short_title_min_length 至 short_title_max_length 个汉字，不含标点、空格、数字或字母。tags、categories、plots 的元素优先填写对应编号表中的整数 id，也可填写候选原文，不得自造选项。retry.fields 非空时，只返回列出的字段，retry.keep_fields 中已有值保留不变。这些规则优先于前面的字段格式和重试说明。";

    public static string SourceSynopsis(IReadOnlyDictionary<string, string> info) =>
        First(info, OriginalSynopsisKey, "简介", "剧情简介", "剧情", "介绍");

    internal static string PublishSynopsis(IReadOnlyDictionary<string, string> info, string sourceSynopsis)
    {
        var existing = First(info, "简介");
        return IsMissingSynopsis(existing) ? sourceSynopsis : existing;
    }

    internal static string SourceSynopsis(IReadOnlyDictionary<string, string> info, string sourceDirectory)
    {
        var original = First(info, OriginalSynopsisKey);
        if (!IsMissingSynopsis(original)) return original;
        var metadata = Path.Combine(sourceDirectory, "shortdrama-project.json");
        if (File.Exists(metadata))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(metadata));
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var intro = Text(document.RootElement, "intro");
                    if (!IsMissingSynopsis(intro)) return intro;
                }
            }
            catch (JsonException) { }
        }
        var fallback = First(info, "简介", "剧情简介", "剧情", "介绍");
        return IsMissingSynopsis(fallback) ? "" : fallback;
    }

    private static Dictionary<string, string> WithOriginalSynopsis(Dictionary<string, string> updates, string sourceSynopsis)
    {
        if (sourceSynopsis.Length > 0)
            updates[OriginalSynopsisKey] = sourceSynopsis;
        return updates;
    }

    private static readonly JsonSerializerOptions PromptJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly KuaishouPublishInfoClient DefaultClient =
        new(new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
    private readonly KuaishouPublishInfoClient _client;
    private readonly Func<KuaishouPersonalConfig, CancellationToken, Task<KuaishouSeriesCatalog>> _loadCatalog =
        KuaishouClassificationCatalog.LoadForPreparationAsync;
    private static readonly string[] ResponseFields =
        ["title", "short_title", "description", "tags", "actors", "audience", "categories", "plots"];

    public KuaishouPublishInfoService() => _client = DefaultClient;

    internal KuaishouPublishInfoService(KuaishouQueueSessionManager? queue) : this()
    {
        if (queue is not null)
            _loadCatalog = (config, ct) => queue.RunAsync(
                () => KuaishouClassificationCatalog.LoadForPreparationAsync(config, ct), ct);
    }

    internal KuaishouPublishInfoService(HttpClient http,
        Func<KuaishouPersonalConfig, CancellationToken, Task<KuaishouSeriesCatalog>>? loadCatalog = null)
    {
        _client = new(http);
        if (loadCatalog is not null)
            _loadCatalog = loadCatalog;
    }

    public async Task PrepareAsync(
        string projectDirectory,
        KuaishouPersonalConfig config,
        KuaishouPublishInfoAiSettings ai,
        bool rewrite,
        bool autoFill,
        bool enterprise,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        string? preparedVideoPath = null)
    {
        if (!rewrite && !autoFill)
            return;
        if (string.IsNullOrWhiteSpace(ai.Endpoint) || string.IsNullOrWhiteSpace(ai.ApiKey) || string.IsNullOrWhiteSpace(ai.Model))
            throw new InvalidOperationException("请在快手发布配置中补全 AI 文本模型，并在系统设置 → 平台配置中填写快手默认 Key，或填写账号专用 Key。");
        ai = ai with { Prompt = ai.Prompt.TrimEnd() + "\n\n" + SynopsisPromptRule + "\n" + AudiencePromptRule + "\n" + FieldPromptRule };

        var directories = KuaishouArtifactColumnStatusReader.ResolveDirectories(projectDirectory);
        var infoPath = Path.Combine(directories.WorkflowDirectory, "短剧信息.txt");
        if (!File.Exists(infoPath))
        {
            var sourceInfo = Path.Combine(directories.SourceDirectory, "短剧信息.txt");
            if (File.Exists(sourceInfo))
            {
                Directory.CreateDirectory(directories.WorkflowDirectory);
                File.Copy(sourceInfo, infoPath, overwrite: false);
            }
        }
        if (!File.Exists(infoPath))
            throw new InvalidOperationException("未找到短剧信息.txt，请先下载剧集或导入项目。");

        var info = ReadInfo(infoPath);
        var originalTitle = First(info, "原剧名", "原剧名称", "剧名");
        var sourceSynopsis = SourceSynopsis(info, directories.SourceDirectory).ReplaceLineEndings(" ");
        if (IsMissingSynopsis(sourceSynopsis))
            throw new InvalidOperationException("缺少有效的原始简介，不能只凭剧名生成快手发布信息。");

        var existingTitle = First(info, "新剧名");
        var autoFillPath = Path.Combine(directories.WorkflowDirectory,
            enterprise ? "kuaishou-enterprise-auto-fill.json" : "kuaishou-auto-fill.json");
        var existingAudienceCode = KuaishouSeriesDraftClient.ReadAudienceGender(directories.WorkflowDirectory, enterprise);
        var existingAudience = KuaishouFormCatalog.Audience.FirstOrDefault(option => option.Value == existingAudienceCode);
        var catalog = autoFill ? await _loadCatalog(config, cancellationToken) : null;
        var categories = catalog?.Tags ?? KuaishouFormCatalog.Categories;
        var plots = catalog?.Plots ?? KuaishouFormCatalog.Plots;
        string? retry = null;
        KuaishouTextRequestOptions options = default;
        string? lastFailure = null;
        var keptFields = new JsonObject();
        IReadOnlyCollection<string> retryFields = [];
        JsonElement? accepted = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt == 1)
                progress?.Report(rewrite ? "快手发布信息：开始改写简介并提取演员" : "快手发布信息：开始从原简介提取演员和发布字段");
            JsonElement payload;
            string diagnostic;
            try
            {
                (payload, diagnostic) = await _client.SendAsync(ai, BuildUserPrompt(
                    originalTitle, sourceSynopsis, First(info, "集数"), rewrite, existingTitle, retry, retryFields, keptFields, categories, plots),
                    options, cancellationToken);
            }
            catch (KuaishouTextRequestException ex)
            {
                lastFailure = $"{ex.Message} · 第 {attempt}/{MaxAttempts} 次请求";
                if (ex.Kind == KuaishouTextFailure.Terminal)
                    throw new InvalidOperationException(lastFailure, ex);
                if (attempt == MaxAttempts)
                    break;

                retry = ex.Reason + (retryFields.Count == 0 ? " 请重新生成合法的 JSON 对象。" : " 请重新返回指定字段的合法 JSON 对象。");
                options = ex.Kind switch
                {
                    KuaishouTextFailure.Truncated when options.OutputLimit is { } limit =>
                        options with { OutputLimit = Math.Min(limit * 2, 16384) },
                    KuaishouTextFailure.UnsupportedJsonMode => options with { JsonMode = false },
                    KuaishouTextFailure.UnsupportedOutputLimit => options with { OutputLimit = null },
                    _ => options,
                };
                progress?.Report($"快手发布信息将重试 · {lastFailure}");
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), cancellationToken);
                continue;
            }

            var merged = JsonNode.Parse(payload.GetRawText())!.AsObject();
            NormalizeOptions(merged, "tags", categories);
            NormalizeOptions(merged, "categories", categories);
            NormalizeOptions(merged, "plots", plots);
            foreach (var field in keptFields)
                merged[field.Key] = field.Value?.DeepClone();

            var candidate = JsonSerializer.SerializeToElement(merged);
            var issues = ValidateFields(candidate, originalTitle, sourceSynopsis, rewrite, autoFill, existingTitle,
                catalog, existingAudience, keptFields.ContainsKey("short_title"));
            if (issues.Count == 0)
            {
                accepted = candidate;
                progress?.Report($"快手发布信息字段已通过校验 · {diagnostic} · 第 {attempt}/{MaxAttempts} 次请求");
                break;
            }

            foreach (var field in ResponseFields)
            {
                if (merged[field] is { } value && !issues.ContainsKey(field) &&
                    (field != "audience" || ReadAudience(candidate) is not null) &&
                    (field != "actors" || value is JsonArray))
                    keptFields[field] = value.DeepClone();
            }
            retryFields = issues.Keys;
            retry = string.Join("；", issues.Values);
            lastFailure = $"快手发布信息字段校验不通过：{retry} · {diagnostic} · 第 {attempt}/{MaxAttempts} 次请求";
            if (attempt < MaxAttempts)
                progress?.Report($"快手发布信息将重试 · {lastFailure}");
        }
        if (accepted is null)
            throw new InvalidOperationException(lastFailure ?? "未取得可用的快手发布信息。");
        var publishSynopsis = rewrite ? Collapse(Text(accepted.Value, "description")) : PublishSynopsis(info, sourceSynopsis);

        KuaishouPersonalFormResolver.Resolved? autoFillForm = null;
        if (autoFill)
        {
            var videoPath = preparedVideoPath ?? KuaishouSettlementEpisodeVideoService.ReadFirstSource(
                directories.SourceDirectory, directories.WorkflowDirectory);
            var size = await KuaishouPersonalFirstPageService.ProbeVideoSizeAsync(videoPath, cancellationToken);
            autoFillForm = KuaishouPersonalFormResolver.Resolve(config, size.Width, size.Height);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var generatedAudience = ReadAudience(accepted.Value);
        var audience = generatedAudience ?? existingAudience
            ?? throw new InvalidOperationException("AI 没有返回有效的剧集受众，请重新生成。");
        var draft = ReadDraft(accepted.Value, sourceSynopsis, publishSynopsis, audience, categories, plots);
        progress?.Report(generatedAudience is null
            ? $"AI 未返回有效的剧集受众，沿用已有受众：{audience.Label}。"
            : $"AI 选定剧集受众：{audience.Label}。");
        if (rewrite)
        {
            WriteInfo(infoPath, WithOriginalSynopsis(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["新剧名"] = draft.Title,
                ["短标题"] = draft.ShortTitle,
                ["简介"] = draft.Description,
                ["标签"] = string.Join(' ', draft.Tags),
            }, sourceSynopsis), ["推荐语"]);
            progress?.Report($"快手发布信息已写入：新剧名={draft.Title}，短标题={draft.ShortTitle}");
        }
        else if (autoFill)
        {
            WriteInfo(infoPath, WithOriginalSynopsis(new Dictionary<string, string>(StringComparer.Ordinal), sourceSynopsis), []);
        }

        if (autoFillForm is not null)
        {
            WriteAutoFill(autoFillPath, draft, config, autoFillForm, enterprise);
            progress?.Report($"快手字段已补齐：{Path.GetFileName(autoFillPath)}");
        }
        else if (generatedAudience is not null)
        {
            var payload = ReadAutoFillForUpdate(autoFillPath);
            payload["audience_gender"] = audience.Value;
            payload["audience_gender_label"] = audience.Label;
            WriteAutoFillJson(autoFillPath, payload);
        }
    }

    public static IReadOnlyList<string> Validate(
        JsonElement payload,
        KuaishouPersonalConfig config,
        string originalTitle,
        string sourceSynopsis,
        bool rewrite,
        bool autoFill,
        string existingTitle,
        KuaishouSeriesCatalog? catalog = null,
        KuaishouFormOption? existingAudience = null) =>
        ValidateFields(payload, originalTitle, sourceSynopsis, rewrite, autoFill, existingTitle,
            catalog, existingAudience, preserveShortTitle: false).Values.ToArray();

    private static Dictionary<string, string> ValidateFields(
        JsonElement payload, string originalTitle, string sourceSynopsis, bool rewrite, bool autoFill,
        string existingTitle, KuaishouSeriesCatalog? catalog, KuaishouFormOption? existingAudience, bool preserveShortTitle)
    {
        var issues = new Dictionary<string, string>(StringComparer.Ordinal);
        var title = Text(payload, "title", trim: false);
        var shortTitle = Text(payload, "short_title", trim: false);
        if (rewrite)
        {
            if (!IsHanTitle(title, TitleMinLength, TitleMaxLength))
                issues["title"] = $"新剧名必须是 {TitleMinLength}-{TitleMaxLength} 个汉字";
            else if (SameText(title, originalTitle))
                issues["title"] = "新剧名不能与原剧名相同";
            if (!IsHanTitle(shortTitle, ShortTitleMinLength, ShortTitleMaxLength))
                issues["short_title"] = $"短标题必须是 {ShortTitleMinLength}-{ShortTitleMaxLength} 个汉字";
            else if (SameText(shortTitle, originalTitle))
                issues["short_title"] = "短标题不能与原剧名相同";
            else if (!issues.ContainsKey("title") && SameText(shortTitle, title))
            {
                if (preserveShortTitle)
                    issues["title"] = "新剧名不能与已通过校验的短标题相同";
                else
                    issues["short_title"] = "短标题不能与新剧名或原剧名相同";
            }
            if (!TryReadOutputStrings(payload, "tags", out var tags) || tags.Count != 3)
                issues["tags"] = "标签必须是包含 3 个非空字符串或有效候选编号的数组";
            else if (tags.Any(tag => tag.Contains('#') || tag.Contains('＃')))
                issues["tags"] = "标签不能带 # 或 ＃";
            else if (tags.Any(tag => tag.Trim().Any(char.IsWhiteSpace) || tag.IndexOfAny([',', '，', '、', ';', '；', '|']) >= 0))
                issues["tags"] = "每项只填写一个短标签，不能包含空格或分隔符";
            else if (tags.Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tags.Count)
                issues["tags"] = "3 个标签不能重复";
            else if (tags.Any(tag => !(catalog?.Tags ?? KuaishouFormCatalog.Categories).Any(option => option.Label == tag)))
                issues["tags"] = "标签含有不在 tag_options 中的值";

            var description = Collapse(Text(payload, "description"));
            if (description.Length is < SynopsisMinLength or > SynopsisMaxLength)
                issues["description"] = $"简介必须是 {SynopsisMinLength}–{SynopsisMaxLength} 字（含标点），当前 {description.Length} 字";
            else if (!description.EndsWith('。'))
                issues["description"] = "简介必须以句号结尾";
            else if (SameText(description, sourceSynopsis))
                issues["description"] = "简介必须根据原简介改写";
        }
        else if (existingTitle.Length > 0 && title != existingTitle)
        {
            issues["title"] = "这次只补齐字段，新剧名必须保持原值";
        }

        if ((rewrite || autoFill) && ReadAudience(payload) is null && existingAudience is null)
            issues["audience"] = "目标观众（剧集受众）必须从「男频」「女频」「不限」中选择一项，请重新生成";

        if (autoFill)
        {
            if (OptionIssue(payload, "categories", catalog?.Tags ?? KuaishouFormCatalog.Categories, 1, 3, "短剧分类") is { } categoryIssue)
                issues["categories"] = categoryIssue;
            if (OptionIssue(payload, "plots", catalog?.Plots ?? KuaishouFormCatalog.Plots, 1, 3, "情节") is { } plotIssue)
                issues["plots"] = plotIssue;
        }
        return issues;
    }

    public static string UpsertInfo(string existing, IReadOnlyDictionary<string, string> updates, IReadOnlyCollection<string> remove)
    {
        var lines = existing.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = lines.Count - 1; index >= 0; index--)
        {
            var key = InfoKey(lines[index]);
            if (key.Length == 0)
                continue;
            if (remove.Contains(key))
            {
                lines.RemoveAt(index);
                continue;
            }
            if (!updates.TryGetValue(key, out var value))
                continue;
            var separator = lines[index].Contains('：') ? "：" : ":";
            lines[index] = key + separator + value;
            seen.Add(key);
        }
        foreach (var pair in updates)
        {
            if (!seen.Contains(pair.Key))
                lines.Add(pair.Key + "：" + pair.Value);
        }
        return string.Join(Environment.NewLine, lines.Where((_, index) => index < lines.Count));
    }

    internal static void WriteInfo(string path, IReadOnlyDictionary<string, string> updates, IReadOnlyCollection<string> remove)
    {
        var existing = File.Exists(path) ? File.ReadAllText(path) : "";
        File.WriteAllText(path, UpsertInfo(existing, updates, remove).TrimEnd() + Environment.NewLine, new UTF8Encoding(false));
    }

    private static void WriteAutoFill(
        string path, Draft draft, KuaishouPersonalConfig config, KuaishouPersonalFormResolver.Resolved form, bool enterprise)
    {
        var (director, screenwriter) = KuaishouPersonalFormResolver.ResolveCrew(config, form, enterprise);
        var actors = KuaishouPersonalFormResolver.CompleteActors(config, draft.Actors);
        var payload = new JsonObject
        {
            ["generated_at"] = DateTimeOffset.Now.ToString("s"),
            ["material_type"] = 4,
            ["description"] = draft.Description,
            ["audience_gender"] = draft.Audience.Value,
            ["audience_gender_label"] = draft.Audience.Label,
            ["plot_list"] = Ids(draft.Plots),
            ["plot_label_list"] = Labels(draft.Plots),
            ["plot_catalog_version"] = 2,
            ["tag_catalog_version"] = 2,
            ["people_rule_version"] = 3,
            ["tag_list"] = Ids(draft.Categories),
            ["tag_label_list"] = Labels(draft.Categories),
            ["content_type"] = form.ContentTypeLabel,
            ["comic_product_method"] = ComicMethodCode(form.ComicMethodLabel),
            ["is_finished"] = form.Finished,
            ["full_scene_display"] = form.FullSceneDisplay,
            ["copyright_proof_type"] = form.CopyrightProofTypeLabel,
            ["has_record_number"] = form.HasRecordNumber,
            ["production_form"] = form.ProductionForm,
            ["production_year"] = form.ProductionYear,
            ["episode_average_duration_minutes"] = form.AverageDurationMinutes,
            ["broadcast_info"] = new JsonObject
            {
                ["platform"] = form.BroadcastPlatform,
                ["channel"] = form.BroadcastChannel,
                ["time_mode"] = string.IsNullOrWhiteSpace(config.BroadcastTimeMode) ? "today" : config.BroadcastTimeMode,
                ["date"] = form.BroadcastDate,
            },
            ["actor_info_list"] = People(actors.Select(actor => (actor.Name, actor.Gender, actor.Role))),
            ["director_info_list"] = People([(director.Name, director.Gender, "")]),
            ["screenwriter_info_list"] = People([(screenwriter.Name, screenwriter.Gender, "")]),
            ["production_org"] = form.ProductionOrg,
            ["special_theme"] = form.SpecialTheme,
            ["sale_type"] = form.SaleTypeCode,
            ["free_episode_count"] = form.FreeEpisodeCount,
            ["unlock_count"] = form.UnlockCount,
            ["small_amount_unlock"] = form.SmallAmountUnlock,
            ["series_price_yuan"] = ParseDouble(config.SeriesPrice, 1),
        };
        if (enterprise && ReadAutoFillForUpdate(path)["producer_info"] is JsonObject projectProducer)
            payload["producer_info"] = projectProducer.DeepClone();
        WriteAutoFillJson(path, payload);
    }

    private static JsonObject ReadAutoFillForUpdate(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                // A malformed artifact cannot supply previously prepared fields.
            }
        }
        return new JsonObject();
    }

    private static void WriteAutoFillJson(string path, JsonObject payload)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, payload.ToJsonString(new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                WriteIndented = true,
            }), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static async Task<JsonElement> RequestAsync(
        KuaishouPublishInfoAiSettings ai,
        string userPrompt,
        CancellationToken cancellationToken)
    {
        var (payload, _) = await DefaultClient.SendAsync(ai, userPrompt, default, cancellationToken);
        return payload;
    }

    public static Exception RequestFailure(OperationCanceledException exception, CancellationToken callerToken, int timeoutSeconds)
    {
        if (callerToken.IsCancellationRequested)
            return exception;
        var seconds = Math.Clamp(timeoutSeconds, 10, 600);
        return new InvalidOperationException($"快手发布信息请求超时（{seconds} 秒）", exception);
    }

    private static string BuildUserPrompt(
        string originalTitle,
        string synopsis,
        string episodeCount,
        bool rewrite,
        string existingTitle,
        string? retry,
        IReadOnlyCollection<string> retryFields,
        JsonObject keptFields,
        IReadOnlyList<KuaishouFormOption> categories,
        IReadOnlyList<KuaishouFormOption> plots)
    {
        var payload = new JsonObject
        {
            ["original_title"] = originalTitle,
            ["synopsis"] = synopsis,
            ["episode_count"] = episodeCount,
            ["title_max_length"] = TitleMaxLength,
            ["short_title_min_length"] = ShortTitleMinLength,
            ["short_title_max_length"] = ShortTitleMaxLength,
            ["keep_existing_title"] = rewrite ? "" : existingTitle,
            ["rewrite_description"] = rewrite,
            ["description_min_length"] = SynopsisMinLength,
            ["description_max_length"] = SynopsisMaxLength,
            ["audience_options"] = new JsonArray(KuaishouFormCatalog.Audience.Select(item => JsonValue.Create(item.Label)).ToArray()),
            ["category_options"] = new JsonArray(categories.Select(item => JsonValue.Create(item.Label)).ToArray()),
            ["tag_options"] = new JsonArray(categories.Select(item => JsonValue.Create(item.Label)).ToArray()),
            ["output_rules"] = "只输出发布字段。短标题只能使用规定数量的汉字，不得含标点、空格、数字或字母。rewrite_description 为 true 时根据 synopsis 改写 description，默认 100–200 字（含标点），以句号结尾，保留人物关系、冲突、因果和既有转折，禁止编造或重复。为 false 时省略 description。tags 选择 3 个 tag_option_ids，categories 和 plots 分别从各自编号表选 1–3 项，不得重复；编号填入原字段数组。actors 从原简介提取最多两位主要角色，每项包含 roleName、actorName、gender，未明确的演员姓名或性别留空，禁止编造署名。",
            ["plot_options"] = new JsonArray(plots.Select(item => JsonValue.Create(item.Label)).ToArray()),
            ["tag_option_ids"] = NumberedOptions(categories),
            ["category_option_ids"] = NumberedOptions(categories),
            ["plot_option_ids"] = NumberedOptions(plots),
        };
        if (!string.IsNullOrWhiteSpace(retry))
        {
            payload["retry"] = new JsonObject
            {
                ["reason"] = retry,
                ["fields"] = new JsonArray(retryFields.Select(field => JsonValue.Create(field)).ToArray()),
                ["keep_fields"] = keptFields.DeepClone(),
            };
        }
        return payload.ToJsonString(PromptJsonOptions);
    }

    private static JsonArray NumberedOptions(IReadOnlyList<KuaishouFormOption> options) =>
        new(options.Select((option, index) => (JsonNode)new JsonObject { ["id"] = index + 1, ["label"] = option.Label }).ToArray());

    private static void NormalizeOptions(JsonObject payload, string field, IReadOnlyList<KuaishouFormOption> options)
    {
        if (payload[field] is not JsonArray values)
            return;
        for (var index = 0; index < values.Count; index++)
        {
            if (values[index] is not JsonValue value)
                continue;
            if (value.TryGetValue<string>(out var label))
            {
                var trimmed = label.Trim();
                if (options.Any(option => option.Label == trimmed))
                {
                    if (label != trimmed)
                        values[index] = trimmed;
                    continue;
                }
                if (!int.TryParse(trimmed, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var numericLabel) ||
                    numericLabel < 1 || numericLabel > options.Count)
                    continue;
                values[index] = options[numericLabel - 1].Label;
            }
            else if (value.TryGetValue<int>(out var id) && id >= 1 && id <= options.Count)
            {
                values[index] = options[id - 1].Label;
            }
        }
    }

    private static KuaishouFormOption? ReadAudience(JsonElement payload) =>
        KuaishouFormCatalog.Audience.FirstOrDefault(option => option.Label == Text(payload, "audience", trim: false));

    private static Draft ReadDraft(JsonElement payload, string sourceSynopsis, string publishSynopsis,
        KuaishouFormOption audience, IReadOnlyList<KuaishouFormOption> categories, IReadOnlyList<KuaishouFormOption> plots)
    {
        return new Draft(
            Text(payload, "title"),
            Text(payload, "short_title"),
            publishSynopsis,
            Texts(payload, "tags"),
            audience,
            MatchAll(payload, "categories", categories),
            MatchAll(payload, "plots", plots),
            ReadActors(payload, sourceSynopsis));
    }

    internal static IReadOnlyList<KuaishouPersonalActor> ReadActors(JsonElement payload, string sourceSynopsis) =>
        payload.TryGetProperty("actors", out var actors) && actors.ValueKind == JsonValueKind.Array
            ? actors.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
                .Select(item =>
                {
                    var name = Text(item, "actorName");
                    return new KuaishouPersonalActor(
                        sourceSynopsis.Contains(name, StringComparison.Ordinal) ? name : "", Text(item, "gender"), Text(item, "roleName"));
                })
                .Where(actor => actor.Role.Length > 0 || actor.Name.Length > 0).Take(2).ToArray()
            : [];

    private static string? OptionIssue(
        JsonElement payload, string name, IReadOnlyList<KuaishouFormOption> options, int min, int max, string label)
    {
        if (!TryReadOutputStrings(payload, name, out var values) || values.Count < min || values.Count > max)
            return $"{label}必须是包含 {min}-{max} 个有效候选项的数组";
        var unknown = values.Where(value => !options.Any(option => option.Label == value)).ToArray();
        if (unknown.Length > 0)
            return $"{label}含有不在选项中的值";
        return values.Distinct(StringComparer.Ordinal).Count() == values.Count ? null : $"{label}不能重复";
    }

    private static IReadOnlyList<KuaishouFormOption> MatchAll(
        JsonElement payload, string name, IReadOnlyList<KuaishouFormOption> options) =>
        Texts(payload, name)
            .Select(value => KuaishouFormCatalog.TryMatch(options, value, out var option) ? option : null)
            .Where(option => option is not null)
            .Select(option => option!)
            .DistinctBy(option => option.Value)
            .ToArray();

    private static bool IsMissingSynopsis(string value)
    {
        var compact = string.Concat(value.Where(character => !char.IsWhiteSpace(character)));
        return compact.Length == 0 || compact.EndsWith("，待补充简介。", StringComparison.Ordinal);
    }

    private static bool SameText(string left, string right) =>
        string.Concat((left ?? "").Where(character => !char.IsWhiteSpace(character)))
            .Equals(string.Concat((right ?? "").Where(character => !char.IsWhiteSpace(character))), StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement payload, string name, bool trim = true)
    {
        var text = payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        return trim ? text.Trim() : text;
    }

    private static bool TryReadOutputStrings(JsonElement payload, string name, out IReadOnlyList<string> values)
    {
        values = [];
        if (!payload.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Array)
            return false;
        var items = new List<string>();
        foreach (var item in field.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                return false;
            items.Add(item.GetString()!);
        }
        values = items;
        return true;
    }

    private static bool IsHanTitle(string title, int min, int max)
    {
        var count = 0;
        foreach (var rune in title.EnumerateRunes())
        {
            if (rune.Value is not (0x3007 or >= 0x3400 and <= 0x4DBF or
                >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or
                >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x323AF))
                return false;
            count++;
        }
        return count >= min && count <= max;
    }

    private static IReadOnlyList<string> Texts(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var value))
            return [];
        if (value.ValueKind == JsonValueKind.String)
            return Split(value.GetString());
        if (value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : item.ToString())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string Collapse(string value) =>
        string.Join(' ', value.Replace('\r', ' ').Replace('\n', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries));


    private static double ParseDouble(string? value, double fallback) =>
        double.TryParse(value, out var parsed) ? parsed : fallback;

    private static int ComicMethodCode(string label) => label switch
    {
        "简笔动画" => 1,
        "小说剧" => 2,
        "沙雕动画" => 4,
        "3D动画" => 5,
        "2D动画" => 6,
        _ => 3,
    };

    private static JsonArray Ids(IReadOnlyList<KuaishouFormOption> options) =>
        new(options.Select(option => (JsonNode?)JsonValue.Create(option.Value)).ToArray());

    private static JsonArray Labels(IReadOnlyList<KuaishouFormOption> options) =>
        new(options.Select(option => (JsonNode?)JsonValue.Create(option.Label)).ToArray());

    private static JsonArray People(IEnumerable<(string Name, string Gender, string Role)> people)
    {
        var array = new JsonArray();
        foreach (var person in people)
        {
            var item = new JsonObject { ["name"] = person.Name, ["gender"] = person.Gender };
            if (person.Role.Length > 0)
                item["role"] = person.Role;
            array.Add(item);
        }
        return array;
    }

    private static Dictionary<string, string> ReadInfo(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            var key = InfoKey(line);
            if (key.Length > 0 && !result.ContainsKey(key))
                result[key] = InfoValue(line);
        }
        return result;
    }

    private static string InfoKey(string line)
    {
        var index = line.IndexOfAny([':', '：']);
        return index > 0 ? line[..index].Trim() : "";
    }

    private static string InfoValue(string line)
    {
        var index = line.IndexOfAny([':', '：']);
        return index >= 0 ? line[(index + 1)..].Trim() : "";
    }

    private static string First(IReadOnlyDictionary<string, string> info, params string[] keys) =>
        keys.Select(key => info.TryGetValue(key, out var value) ? value.Trim() : "")
            .FirstOrDefault(value => value.Length > 0) ?? "";

    private static IReadOnlyList<string> Split(string? value) =>
        (value ?? "").Split([' ', '，', ',', '、', '|', '；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private sealed record Draft(
        string Title,
        string ShortTitle,
        string Description,
        IReadOnlyList<string> Tags,
        KuaishouFormOption Audience,
        IReadOnlyList<KuaishouFormOption> Categories,
        IReadOnlyList<KuaishouFormOption> Plots,
        IReadOnlyList<KuaishouPersonalActor> Actors);
}
