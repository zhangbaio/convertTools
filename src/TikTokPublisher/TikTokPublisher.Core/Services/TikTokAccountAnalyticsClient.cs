using System.Net;
using System.Text;
using System.Text.Json;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;

namespace TikTokPublisher.Core.Services;

public sealed class TikTokAccountAnalyticsClient
{
    private const string Origin = "https://www.tiktokdramacenter.com";
    public const string DailyStatsPath = "/api/content-partner/analytics/v2/institution/daily-stats";
    private const string SeriesStatsPath = "/api/content-partner/analytics/v2/institution/contract-stats-list";

    internal Task<string> PostCatalogPageAsync(
        string site,
        string cookieHeader,
        TikTokProxyHelper.ProxyConfig? proxy,
        int pageIndex,
        int pageSize,
        CancellationToken ct)
    {
        var origin = TikTokApiSites.Origin(site);
        return SendAsync(HttpMethod.Post,
            origin + "/api/content-partner/series/v2/list",
            origin + "/series/list",
            cookieHeader, proxy, JsonSerializer.Serialize(new { pageIndex, pageSize }), ct, allowAutoRedirect: false);
    }

    public async Task<string> PostDailyStatsAsync(
        string cookieHeader,
        TikTokProxyHelper.ProxyConfig? proxy,
        DateOnly start,
        DateOnly end,
        CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            dateRange = new
            {
                startDate = start.ToString("yyyy-MM-dd"),
                endDate = end.ToString("yyyy-MM-dd"),
            },
        });
        return await SendAsync(
            HttpMethod.Post,
            Origin + DailyStatsPath,
            Origin + "/analytics/content-performance",
            cookieHeader,
            proxy,
            body,
            ct).ConfigureAwait(false);
    }

    public async Task<string> PostSeriesPageAsync(
        string cookieHeader,
        TikTokProxyHelper.ProxyConfig? proxy,
        int pageNum,
        int pageSize,
        CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            pageNum,
            pageSize,
        });
        return await SendAsync(
            HttpMethod.Post,
            Origin + SeriesStatsPath,
            Origin + "/analytics/content-performance",
            cookieHeader,
            proxy,
            body,
            ct).ConfigureAwait(false);
    }

    public async Task<string> PostLicenseContractsAsync(
        string cookieHeader,
        TikTokProxyHelper.ProxyConfig? proxy,
        CancellationToken ct) =>
        await SendAsync(
            HttpMethod.Post,
            Origin + "/api/content-partner/enterprise/license-contract/list",
            Origin + "/series/draft",
            cookieHeader,
            proxy,
            TikTokApiSeriesDocument.LicenseListRequestBody,
            ct).ConfigureAwait(false);

    public Task<string> GetRevenueAsync(
        string? site,
        string cookieHeader,
        TikTokProxyHelper.ProxyConfig? proxy,
        CancellationToken ct)
    {
        var origin = TikTokApiSites.Origin(site);
        return SendAsync(
            HttpMethod.Get,
            origin + "/api/content-partner/enterprise/batch-get-amount",
            origin + "/settlement/confirmed",
            cookieHeader,
            proxy,
            null,
            ct,
            allowAutoRedirect: false);
    }

    public static string ReadCookieHeader(string storageStatePath) => ReadCookieHeader(storageStatePath, null);

    public static string ReadCookieHeader(string storageStatePath, string? host)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(storageStatePath));
        if (!document.RootElement.TryGetProperty("cookies", out var cookies))
            return "";
        var parts = new List<string>();
        foreach (var cookie in cookies.EnumerateArray())
        {
            var domain = cookie.TryGetProperty("domain", out var domainNode) ? domainNode.GetString() ?? "" : "";
            if (!domain.Contains("tiktokdramacenter.com", StringComparison.OrdinalIgnoreCase) &&
                !domain.Contains("tiktok.com", StringComparison.OrdinalIgnoreCase))
                continue;
            if (host is not null && !host.Equals(domain.TrimStart('.'), StringComparison.OrdinalIgnoreCase) &&
                !(domain.StartsWith('.') && host.EndsWith(domain, StringComparison.OrdinalIgnoreCase)))
                continue;
            var name = cookie.TryGetProperty("name", out var nameNode) ? nameNode.GetString() : "";
            var value = cookie.TryGetProperty("value", out var valueNode) ? valueNode.GetString() : "";
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value))
                continue;
            parts.Add(name + "=" + value);
        }

        return string.Join("; ", parts);
    }

    private static async Task<string> SendAsync(
        HttpMethod method,
        string url,
        string referer,
        string cookieHeader,
        TikTokProxyHelper.ProxyConfig? proxy,
        string? jsonBody,
        CancellationToken ct,
        bool allowAutoRedirect = true)
    {
        using var handler = new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = DecompressionMethods.All,
            UseProxy = false,
        };
        if (proxy is not null)
        {
            handler.Proxy = new WebProxy(proxy.Server)
            {
                Credentials = string.IsNullOrEmpty(proxy.Username)
                    ? null
                    : new NetworkCredential(proxy.Username, proxy.Password),
            };
            handler.UseProxy = true;
        }

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
        Exception? lastError = null;
        var origin = new Uri(url).GetLeftPart(UriPartial.Authority);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("Origin", origin);
            request.Headers.TryAddWithoutValidation("Referer", referer);
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            if (jsonBody is not null)
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                if (!text.TrimStart().StartsWith('{'))
                    throw new InvalidOperationException("该账号登录态已失效，请先在浏览器页重新登录后再更新。");
                return text;
            }

            var status = (int)response.StatusCode;
            lastError = new InvalidOperationException(DescribeHttpFailure(status, text));
            if (status is not (429 or 500 or 502 or 503) || attempt == 3)
                throw lastError;
            await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
        }

        throw lastError ?? new InvalidOperationException("TikTok 接口没有返回数据。");
    }

    private static string DescribeHttpFailure(int status, string body)
    {
        if (status is 401 or 403)
            return "该账号登录态已失效，请先在浏览器页重新登录后再更新。";
        var message = ReadMessage(body);
        return string.IsNullOrWhiteSpace(message)
            ? $"TikTok 接口失败（{status}）。"
            : $"TikTok 接口失败（{status}）：{message}";
    }

    private static string ReadMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("message", out var message))
                return message.GetString() ?? "";
            if (document.RootElement.TryGetProperty("statusMessage", out var statusMessage))
                return statusMessage.GetString() ?? "";
        }
        catch
        {
            return "";
        }

        return "";
    }
}
