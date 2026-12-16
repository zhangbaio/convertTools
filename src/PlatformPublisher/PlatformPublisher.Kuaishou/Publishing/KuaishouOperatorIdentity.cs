using System.Globalization;
using System.Text.Json;
using System.Text;
using Microsoft.Playwright;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed record KuaishouOperatorIdentity(string UserId, string Nickname)
{
    internal string? HeadUrl { get; init; }

    internal static string? ReadHeadUrl(JsonElement data) =>
        data.TryGetProperty("headUrl", out var url) && url.ValueKind == JsonValueKind.String
            ? url.GetString()?.Trim() : null;

    internal async Task<KuaishouOperatorIdentity> CompleteAvatarAsync(IPage tab, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(HeadUrl) || UserId.Length == 0) return this;
        try
        {
            var url = await tab.EvaluateAsync<string>("""
                () => {
                    if (location.origin !== 'https://kdj.kuaishou.com') return '';
                    const images = document.querySelectorAll('[class*="rightContent"] .pro-avatar img');
                    return images.length === 1 ? images[0].currentSrc || images[0].src : '';
                }
                """).WaitAsync(TimeSpan.FromSeconds(1), ct);
            return this with { HeadUrl = url };
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { return this; }
    }

    public bool Matches(KuaishouOperatorIdentity expected) =>
        expected.UserId.Length > 0
            ? UserId == expected.UserId
            : expected.Nickname.Length > 0 && Nickname == expected.Nickname;

    public static KuaishouOperatorIdentity FromConfiguration(string? userId, string? nickname)
    {
        var id = long.TryParse(userId, out var number) && number > 0
            ? number.ToString(CultureInfo.InvariantCulture) : "";
        return new(id, nickname?.Trim() ?? "");
    }

    internal static bool UsableName(string? value, string? uid) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() != uid?.Trim();

    internal static string ReadName(JsonElement data, string uid)
    {
        foreach (var field in new[] { "nickName", "nickname", "userNickName", "name" })
            if (data.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
                UsableName(value.GetString(), uid)) return value.GetString()!.Trim();
        return "";
    }

    internal string CreatorName(string json)
    {
        if (UserId.Length == 0) return "";
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out _) ||
            !KuaishouSeriesDraft.IsSuccess(root) || !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("data", out var rows) ||
            rows.ValueKind != JsonValueKind.Array) return "";
        foreach (var row in rows.EnumerateArray())
            if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("creatorUid", out var uid) &&
                uid.ToString().Trim() == UserId && row.TryGetProperty("creatorName", out var name) &&
                name.ValueKind == JsonValueKind.String && UsableName(name.GetString(), UserId))
                return name.GetString()!.Trim();
        return "";
    }

    private const string ListQuery = """{"pageQueryParam":{"pageIndex":1,"pageSize":20}}""";
    private const string ListUrl = KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath;

    internal async Task<KuaishouOperatorIdentity> CompleteNameAsync(HttpClient http, CancellationToken ct)
    {
        if (Nickname.Length > 0 || UserId.Length == 0) return this;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var content = new StringContent(ListQuery, Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(ListUrl, content, limit.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return this with { Nickname = CreatorName(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false)) };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException) { }
        return this;
    }

    internal async Task<KuaishouOperatorIdentity> CompleteNameAsync(IPage tab, CancellationToken ct)
    {
        if (Nickname.Length > 0 || UserId.Length == 0) return this;
        try
        {
            var result = await tab.EvaluateAsync<string[]>("""
                async ([url, query, uid]) => {
                    if (location.origin !== new URL(url).origin) return ['', ''];
                    const names = document.querySelectorAll('[class*="rightContent"] span[class*="username"]');
                    const name = names.length === 1 ? names[0].innerText.trim() : '';
                    if (name && name !== uid) return [name, ''];
                    const res = await fetch(url, {method:'POST', headers:{'Content-Type':'application/json'},
                        body:query, credentials:'same-origin', redirect:'error', signal:AbortSignal.timeout(2500)});
                    return ['', res.ok ? await res.text() : ''];
                }
                """, new[] { ListUrl, ListQuery, UserId }).WaitAsync(TimeSpan.FromSeconds(3), ct);
            if (UsableName(result[0], UserId)) return this with { Nickname = result[0].Trim() };
            if (result[1].Length > 0) return this with { Nickname = CreatorName(result[1]) };
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or JsonException) { }
        return this;
    }

    public static KuaishouOperatorIdentity? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out _) ||
                !KuaishouSeriesDraft.IsSuccess(root) || !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object)
                return null;

            var id = data.TryGetProperty("userId", out var userId) ? userId.ToString().Trim() : "";
            var name = ReadName(data, id);
            return id.Length > 0 || name.Length > 0 ? new(id, name) { HeadUrl = ReadHeadUrl(data) } : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
