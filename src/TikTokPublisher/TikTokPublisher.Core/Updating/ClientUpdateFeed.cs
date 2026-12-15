using System.Reflection;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TikTokPublisher.Core.Updating;

public sealed record ClientUpdateOffer(string FeedUrl, string Version, string Notes, string SetupUrl);

public sealed record ClientUpdateCheckResult(string CurrentVersion, bool NeedsInstaller, ClientUpdatePlan? Update);

public sealed record ClientUpdatePlan(
    string Version,
    bool IsDownloaded,
    Func<Action<int>, CancellationToken, Task> DownloadAsync,
    Func<bool> TryApply);

public static class ClientUpdateRuntime
{
    // The current management feed contains only Windows Velopack packages.
    public static bool WindowsChannelAvailable { get; internal set; } = !OperatingSystem.IsMacOS();
    public static Func<string, CancellationToken, Task<ClientUpdateCheckResult>>? CheckAsync { get; set; }
    public static Func<string?>? ReadInstalledVersion { get; set; }

    public static string CurrentVersion =>
        ReadInstalledVersion?.Invoke() is { Length: > 0 } installed ? installed :
        Assembly.GetEntryAssembly()?.GetName().Version is { } build ? build.ToString(3) : "版本未知";
}

public static class ClientUpdateFeed
{
    public const string DefaultObjectPrefix = "client-releases/tiktok";

    public static string BuildFeedUrl(string publicBaseUrl, string? objectPrefix)
    {
        var baseUrl = (publicBaseUrl ?? "").Trim().TrimEnd('/');
        var prefix = string.IsNullOrWhiteSpace(objectPrefix) ? DefaultObjectPrefix : objectPrefix.Trim().Trim('/');
        return $"{baseUrl}/{prefix}/";
    }

    public static bool IsNewerVersion(string? current, string? remote)
    {
        if (!TryParseVersion(remote, out var remoteVersion))
            return false;
        if (!TryParseVersion(current, out var currentVersion))
            return true;
        return remoteVersion > currentVersion;
    }

    public static ClientUpdateOffer? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("available", out var available) &&
                available.ValueKind == JsonValueKind.False)
                return null;
            var feedUrl = ReadString(root, "feedUrl");
            var version = ReadString(root, "version");
            if (feedUrl.Length == 0 || version.Length == 0)
                return null;
            return new ClientUpdateOffer(feedUrl, version, ReadString(root, "notes"), ReadString(root, "setupUrl"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static async Task<ClientUpdateOffer?> FetchAsync(string? authServerUrl, CancellationToken cancellationToken)
    {
        var baseUrl = (authServerUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0)
            return null;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.GetAsync($"{baseUrl}/api/client-update/current?fileDelta=1", cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("更新服务返回了无效的版本信息。");
        if (document.RootElement.TryGetProperty("available", out var available) && available.ValueKind == JsonValueKind.False)
            return null;
        return Parse(body) ?? throw new InvalidDataException("更新服务返回的版本信息不完整。");
    }

    private static bool TryParseVersion(string? text, out Version version)
    {
        var value = (text ?? "").Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
            value = value[1..];
        return Version.TryParse(value, out version!);
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
