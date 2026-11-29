using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PlatformPublisher.Common.Services;

namespace PlatformPublisher.Weixin.Publishing;

internal static class WeixinSeriesFormAgent
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });

    public static async Task<string> ClassifyAsync(
        AiRuntimeSettings settings, string title, string intro,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(settings.Endpoint.TrimEnd('/'), UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(settings.Model))
            throw new InvalidOperationException("请先配置 AI 文本模型，或手动指定剧集类型。");
        var url = endpoint.AbsoluteUri.TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Post,
            url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? url : url + "/chat/completions");
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        const string instructions = "只用给定资料判断剧集类型。返回 JSON 对象，dramaType 只能为漫剧、真人、数字真人，无法判断时返回空字符串。";
        request.Content = JsonContent.Create(new
        {
            model = settings.Model,
            temperature = 0.2,
            messages = new[]
            {
                new { role = "system", content = instructions },
                new { role = "user", content = JsonSerializer.Serialize(new { title, intro }) },
            },
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 180)));
        try
        {
            using var response = await Client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"视频号表单 AI Agent 调用失败（HTTP {(int)response.StatusCode}）。");
            using var envelope = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token),
                cancellationToken: timeout.Token);
            var result = envelope.RootElement.Get("choices").Items().FirstOrDefault().Get("message").Text("content");
            var start = result.IndexOf('{');
            var end = result.LastIndexOf('}');
            if (start < 0 || end < start) throw new JsonException();
            using var document = JsonDocument.Parse(result[start..(end + 1)]);
            var type = document.RootElement.Text("dramaType");
            if (type is not ("漫剧" or "真人" or "数字真人"))
                throw new InvalidOperationException("AI 无法确定剧集类型，请在项目表单中手动指定。");
            return type;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("视频号表单 AI Agent 响应超时。");
        }
    }
}
