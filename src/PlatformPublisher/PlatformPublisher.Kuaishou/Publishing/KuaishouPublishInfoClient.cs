using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ShortDrama.Core.Services;

namespace PlatformPublisher.Kuaishou.Publishing;

internal enum KuaishouTextFailure
{
    Retryable,
    Truncated,
    UnsupportedJsonMode,
    UnsupportedOutputLimit,
    Terminal,
}

internal sealed class KuaishouTextRequestException(
    KuaishouTextFailure kind, string reason, string diagnostic)
    : InvalidOperationException($"{reason} · {diagnostic}")
{
    internal KuaishouTextFailure Kind { get; } = kind;
    internal string Reason { get; } = reason;
}

internal readonly record struct KuaishouTextRequestOptions(bool JsonMode, int? OutputLimit);

internal sealed class KuaishouPublishInfoClient(HttpClient http)
{
    internal async Task<(JsonElement Payload, string Diagnostic)> SendAsync(
        KuaishouPublishInfoAiSettings ai, string userPrompt, KuaishouTextRequestOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var model = ai.Model.Trim();
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["temperature"] = 0.4,
            ["thinking"] = new { type = "disabled" },
            ["messages"] = new[]
            {
                new { role = "system", content = ai.Prompt },
                new { role = "user", content = userPrompt },
            },
        };
        if (options.JsonMode)
            body["response_format"] = new { type = "json_object" };
        if (options.OutputLimit is { } limit)
            body["max_completion_tokens"] = limit;

        using var request = new HttpRequestMessage(HttpMethod.Post, ai.Endpoint.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ai.ApiKey.Trim());
        var seconds = Math.Clamp(ai.TimeoutSeconds, 10, 600);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        int? status = null;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            status = (int)response.StatusCode;
            var raw = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw HttpFailure(status.Value, raw, model, options);
            return ReadCompletion(raw, model, status.Value);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            var reason = KuaishouPublishInfoService.RequestFailure(ex, ct, seconds).Message;
            throw new KuaishouTextRequestException(KuaishouTextFailure.Retryable, reason, Diagnostic(model, status));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new KuaishouTextRequestException(KuaishouTextFailure.Retryable,
                "快手发布信息模型连接失败或响应读取中断。", Diagnostic(model, status));
        }
    }

    private static (JsonElement Payload, string Diagnostic) ReadCompletion(string raw, string model, int status)
    {
        try
        {
            using var envelope = JsonDocument.Parse(raw);
            var root = envelope.RootElement;
            var error = Property(root, "error");
            if (IsContentFilter(ReadText(error, "code")))
                throw Refusal(model, status, "content_filter", 0);
            var choices = Property(root, "choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                throw new KuaishouTextRequestException(KuaishouTextFailure.Retryable,
                    "快手发布信息接口未返回候选回复。", Diagnostic(model, status));

            var choice = choices[0];
            var finish = ReadText(choice, "finish_reason");
            var message = Property(choice, "message");
            var content = ReadText(message, "content");
            var diagnostic = Diagnostic(model, status, finish, content?.Length ?? 0);
            if (finish is "content_filter" or "refusal" || !string.IsNullOrWhiteSpace(ReadText(message, "refusal")))
                throw Refusal(model, status, finish, content?.Length ?? 0);
            if (finish is "length" or "max_tokens" or "max_completion_tokens")
                throw new KuaishouTextRequestException(KuaishouTextFailure.Truncated,
                    "快手发布信息模型输出被截断。", diagnostic);
            if (string.IsNullOrWhiteSpace(content))
                throw new KuaishouTextRequestException(KuaishouTextFailure.Retryable,
                    "快手发布信息模型返回空正文。", diagnostic);

            var start = content.IndexOf('{');
            var end = content.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                try
                {
                    using var json = JsonDocument.Parse(content[start..(end + 1)]);
                    if (json.RootElement.ValueKind == JsonValueKind.Object)
                        return (json.RootElement.Clone(), diagnostic);
                }
                catch (JsonException)
                {
                    // Redact model text and parser error details from the log.
                }
            }
            throw new KuaishouTextRequestException(KuaishouTextFailure.Retryable,
                "快手发布信息模型正文缺少完整或有效的 JSON 对象。", diagnostic);
        }
        catch (JsonException)
        {
            throw new KuaishouTextRequestException(KuaishouTextFailure.Retryable,
                "快手发布信息接口响应格式无效。", Diagnostic(model, status));
        }
    }

    private static KuaishouTextRequestException HttpFailure(
        int status, string raw, string model, KuaishouTextRequestOptions options)
    {
        var diagnostic = Diagnostic(model, status);
        if (AiApiErrorMessage.IsDoubaoOverdue(raw))
            return new(KuaishouTextFailure.Terminal, AiApiErrorMessage.DoubaoOverdueMessage, diagnostic);
        if (status is 401 or 403)
            return new(KuaishouTextFailure.Terminal, "快手文本模型鉴权失败，请核对当前账号的 API Key 和模型权限。", diagnostic);

        if (status is 400 or 422)
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                var error = Property(document.RootElement, "error");
                if (IsContentFilter(ReadText(error, "code")))
                    return Refusal(model, status, "content_filter", 0);
                if (options.JsonMode && ExplicitlyUnsupported(error, "response_format"))
                    return new(KuaishouTextFailure.UnsupportedJsonMode, "当前接口不支持 JSON 输出参数。", diagnostic);
                if (options.OutputLimit is not null && ExplicitlyUnsupported(error, "max_completion_tokens"))
                    return new(KuaishouTextFailure.UnsupportedOutputLimit, "当前接口不支持输出长度参数。", diagnostic);
            }
            catch (JsonException) { }
        }

        return new(status is 408 or 429 or >= 500 and <= 599 ? KuaishouTextFailure.Retryable : KuaishouTextFailure.Terminal,
            status == 429 ? "快手文本模型请求受限流。" : "快手发布信息接口请求失败。", diagnostic);
    }

    private static bool ExplicitlyUnsupported(JsonElement error, string field)
    {
        var code = ReadText(error, "code") ?? "";
        var parameter = ReadText(error, "param") ?? "";
        var message = ReadText(error, "message") ?? "";
        return (parameter.Equals(field, StringComparison.OrdinalIgnoreCase) ||
                message.Contains(field, StringComparison.OrdinalIgnoreCase)) &&
               (code.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("not support", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("unrecognized", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("unknown parameter", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("不支持", StringComparison.Ordinal));
    }

    private static bool IsContentFilter(string? code) =>
        code is not null && (code.Contains("contentfilter", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("content_filter", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("contentpolicy", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("content_policy", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("textrisk", StringComparison.OrdinalIgnoreCase));

    private static KuaishouTextRequestException Refusal(string model, int status, string? finish, int length) =>
        new(KuaishouTextFailure.Terminal, "快手发布信息模型明确拒绝或被内容审核拦截，请人工核对。", Diagnostic(model, status, finish, length));

    private static string Diagnostic(string model, int? status, string? finish = null, int? length = null)
    {
        var safeModel = new string(model.Take(100).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' ? c : '?').ToArray());
        var safeFinish = finish switch
        {
            null or "" => "—",
            "stop" or "length" or "max_tokens" or "max_completion_tokens" or "content_filter" or "refusal" or "tool_calls" => finish,
            _ => "其他",
        };
        return $"模型 {safeModel} · HTTP {status?.ToString() ?? "—"} · finish_reason={safeFinish} · 正文长度 {length?.ToString() ?? "—"}";
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadText(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
