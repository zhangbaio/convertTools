using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace PlatformPublisher.Iqiyi.Publishing;

public sealed partial class IqiyiAiService(IIqiyiAiCatalog catalog, HttpClient? client = null) : IIqiyiAiGenerator
{
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public IqiyiAiSnapshot Capture(IqiyiAiOptions? options) =>
        IqiyiAiSnapshot.Create(options, TryFind(options?.TextModelId, false), TryFind(options?.ImageModelId, true));

    private IqiyiAiModel? TryFind(string? id, bool image)
    {
        try { return catalog.Find(id, image); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<IqiyiAiTextDraft> GenerateTextAsync(IqiyiQueueItem item, IqiyiAiSnapshot settings, CancellationToken ct)
    {
        var (model, key) = RequireModel(settings.TextModel, image: false);
        var synopsis = string.IsNullOrWhiteSpace(item.Report?.Synopsis) ? item.Fields.Synopsis : item.Report.Synopsis;
        if (string.IsNullOrWhiteSpace(synopsis))
            throw new InvalidOperationException("请先在单剧表单中补充原简介。");
        var options = settings.Options;
        var singleChoices = ParseOptions(item.Fields.DramaType == IqiyiDramaType.ShortDrama ? options.CategoryOptions : options.AudienceOptions);
        var tagChoices = ParseOptions(options.TagOptions);
        var endpoint = new UriBuilder(model.Endpoint);
        endpoint.Path = endpoint.Path.TrimEnd('/');
        if (!endpoint.Path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            endpoint.Path += "/chat/completions";
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            model = model.Model,
            messages = new[]
            {
                new { role = "system", content = options.TextPrompt + "\n输出契约：title、description、recommendation 必须是非空字符串。singleCode 必须从当前剧集候选选择一个，候选为空时填空字符串。tagCodes 必须是所给候选中的 1–5 个不同代码，候选为空时填空数组。只输出 JSON 对象。" },
                new { role = "user", content = JsonSerializer.Serialize(new
                {
                    originalTitle = item.OriginalTitle, synopsis,
                    dramaType = item.Fields.DramaType == IqiyiDramaType.ShortDrama ? "短剧" : "漫剧",
                    singleOptions = singleChoices, tagOptions = tagChoices
                }) }
            }
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(model.TimeoutSeconds, 5, 600)));
        try
        {
            using var response = await (client ?? DefaultClient).SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"AI 文本生成失败（HTTP {(int)response.StatusCode}）。");
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var content = envelope.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            return ParseTextResult(content ?? "", singleChoices, tagChoices);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("AI 文本生成超时，请重试。");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException("AI 文本响应格式不正确，请检查提示词或模型后重试。", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("无法连接 AI 文本服务，请检查模型接口或网络。", ex);
        }
    }

    public static IReadOnlyDictionary<string, string> ParseOptions(string text)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (fields.Length != 2 || fields[0].Length == 0 || fields[1].Length == 0 || !options.TryAdd(fields[0], fields[1]))
                throw new InvalidOperationException("分类、受众和标签候选请按每行「代码=名称」填写，代码不能重复。");
        }
        return options;
    }

    private static IqiyiAiTextDraft ParseTextResult(string json, IReadOnlyDictionary<string, string> single,
        IReadOnlyDictionary<string, string> tags)
    {
        using var document = JsonDocument.Parse(json);
        var result = document.RootElement;
        if (result.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        var title = ReadString("title");
        var description = ReadString("description");
        var recommendation = ReadString("recommendation");
        if (title.Length == 0 || description.Length == 0 || recommendation.Length == 0)
            throw new InvalidOperationException("AI 文本缺少剧名、简介或推荐语。");
        var selected = ReadString("singleCode");
        if (single.Count == 0 ? selected.Length != 0 : !single.ContainsKey(selected))
            throw new InvalidOperationException("AI 返回的分类或受众代码不在配置的候选中。");
        var tagList = result.GetProperty("tagCodes");
        if (tagList.ValueKind != JsonValueKind.Array)
            throw new JsonException();
        var codes = tagList.EnumerateArray().Select(tag => tag.ValueKind == JsonValueKind.String
            ? tag.GetString()?.Trim() ?? "" : throw new JsonException()).ToArray();
        if (tags.Count == 0 ? codes.Length != 0 : codes.Length is < 1 or > 5 ||
            codes.Distinct(StringComparer.Ordinal).Count() != codes.Length || codes.Any(code => !tags.ContainsKey(code)))
            throw new InvalidOperationException("AI 返回的标签代码超出候选、数量不符或存在重复。");
        return new(title, description, recommendation, selected, codes);

        string ReadString(string name) => result.GetProperty(name) is { ValueKind: JsonValueKind.String } property
            ? property.GetString()?.Trim() ?? "" : throw new JsonException();
    }

    private (IqiyiAiModel Model, string Key) RequireModel(IqiyiAiModel? model, bool image)
    {
        var label = image ? "图片" : "文本";
        if (model is null || !Uri.TryCreate(model.Endpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 ||
            string.IsNullOrWhiteSpace(model.Model))
            throw new InvalidOperationException($"此任务缺少有效的 AI {label}模型。请配置模型并将方案应用到任务。");
        var key = catalog.ResolveKey(model, image);
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"AI {label}模型缺少对应服务地址的 API Key，请检查共享 AI 模型配置。");
        return (model, key);
    }
}
