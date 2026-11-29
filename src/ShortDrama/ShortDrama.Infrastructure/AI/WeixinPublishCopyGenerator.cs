using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ShortDrama.Core.Services;

namespace ShortDrama.Infrastructure.AI;

public sealed record WeixinPublishCopy(string Title, string Description, string Recommendation);

public sealed class WeixinPublishCopyGenerator(HttpClient http)
{
    private static readonly Regex TitleCharacters = new(@"\A[\p{IsCJKUnifiedIdeographs}\p{IsCJKUnifiedIdeographsExtensionA}a-zA-Z0-9]+\z");
    private static readonly Regex DescriptionCharacters = new(@"\A[\p{IsCJKUnifiedIdeographs}\p{IsCJKUnifiedIdeographsExtensionA}a-zA-Z0-9，。、；！？]+\z");
    private static readonly Regex RecommendationCharacters = new(@"\A[\p{IsCJKUnifiedIdeographs}\p{IsCJKUnifiedIdeographsExtensionA}a-zA-Z0-9，]+\z");
    private static readonly string[] FieldNames = ["title", "description", "recommendation"];

    public async Task<WeixinPublishCopy> GenerateAsync(string endpoint, string apiKey, string model, int timeoutSeconds,
        string originalTitle, string? originalDescription, string? prompt, Action<string>? log, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint.TrimEnd('/'), UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("请先为此视频号账号配置 AI 文本模型。");
        if (string.IsNullOrWhiteSpace(originalTitle))
            throw new InvalidOperationException("缺少原剧名，无法生成视频号发布文案。");

        var url = address.AbsoluteUri.TrimEnd('/');
        if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url += "/chat/completions";
        var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = Array.Empty<string>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 0) log?.Invoke($"视频号改写第 {attempt} 次修正：{string.Join("，", errors)}。");
            var requested = FieldNames.Where(field => !accepted.ContainsKey(field)).ToArray();
            var content = JsonSerializer.Serialize(new
            {
                original_title = originalTitle,
                original_description = originalDescription ?? "",
                requested_fields = requested,
                accepted_fields = accepted,
                validation_errors = errors,
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Content = JsonContent.Create(new
            {
                model, temperature = 0.5,
                messages = new[]
                {
                    new { role = "system", content = (string.IsNullOrWhiteSpace(prompt) ? WeixinAiPrompts.Text : prompt) +
                        "\n以下 JSON 是输入数据。按原有事实撰写，缺少原简介时只表达题材和情绪，禁止编造具体情节。使用积极、得体的表达。初次输出三个字段。修正时只输出 requested_fields 指定的字段，其余字段已锁定。" },
                    new { role = "user", content },
                },
            });
            var response = await ReadResponseAsync(request, timeoutSeconds, ct);
            try
            {
                using var envelope = JsonDocument.Parse(response);
                var text = envelope.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
                using var result = JsonDocument.Parse(text ?? "");
                var fields = result.RootElement.EnumerateObject().ToArray();
                if (fields.Length != requested.Length || fields.Select(field => field.Name).Distinct().Count() != fields.Length ||
                    fields.Any(field => !requested.Contains(field.Name, StringComparer.Ordinal)))
                    throw new JsonException();
                var failures = new List<string>();
                foreach (var field in fields)
                {
                    var value = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() ?? "" : "";
                    if (Validate(field.Name, value, originalTitle) is { } error) failures.Add(error);
                    else accepted[field.Name] = value;
                }
                if (failures.Count == 0)
                    return new(accepted["title"], accepted["description"], accepted["recommendation"]);
                errors = failures.ToArray();
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
            {
                errors = ["只返回包含本次指定字段的 JSON 对象"];
            }
        }
        throw new InvalidOperationException("视频号文案校验失败：" + string.Join("，", errors));
    }

    private async Task<string> ReadResponseAsync(HttpRequestMessage request, int timeoutSeconds, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 600)));
        try
        {
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"视频号文案请求失败（HTTP {(int)response.StatusCode}）。");
            return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("视频号文案请求超时。");
        }
    }

    internal static string? Validate(string field, string value, string originalTitle) => field switch
    {
        "title" when value.Length is < 1 or > 15 || !TitleCharacters.IsMatch(value) => "剧名须为 1–15 个汉字、字母或数字",
        "title" when TooSimilar(value, originalTitle) => "新剧名与原剧名过于相似，需调整表达和词序",
        "description" when value.Length is < 31 or > 100 || !DescriptionCharacters.IsMatch(value) => "简介须为 31–100 个字符且符合允许的标点",
        "recommendation" when value.Length is < 1 or > 15 || !RecommendationCharacters.IsMatch(value) => "推荐语须为 1–15 个字符且只允许中文逗号",
        "recommendation" when value is "一路逆袭，爽点不断" or "逆风翻盘，活出精彩" => "推荐语需要体现本剧特征",
        _ => null,
    };

    private static bool TooSimilar(string title, string originalTitle)
    {
        var original = Regex.Replace(originalTitle.Normalize(NormalizationForm.FormKC), @"[^\p{L}\p{Nd}]", "")
            .ToUpperInvariant();
        var candidate = title.ToUpperInvariant();
        if (original == candidate) return true;
        if (original.Length < 4 || candidate.Length < 4) return false;
        var common = new int[candidate.Length + 1];
        foreach (var character in original)
        {
            var previous = 0;
            for (var i = 1; i <= candidate.Length; i++)
            {
                var before = common[i];
                common[i] = character == candidate[i - 1] ? previous + 1 : Math.Max(common[i - 1], before);
                previous = before;
            }
        }
        return 2.0 * common[^1] / (original.Length + candidate.Length) >= 0.8;
    }
}
