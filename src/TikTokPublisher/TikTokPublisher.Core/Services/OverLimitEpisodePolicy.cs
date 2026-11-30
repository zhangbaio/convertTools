using System.Text.Json.Nodes;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;

namespace TikTokPublisher.Core.Services;

/// <summary>
/// 读取剧集上下限及旧项目已记录的截取集数。
/// </summary>
public static class OverLimitEpisodePolicy
{
    public static (int Minimum, int Maximum) ResolveEpisodeBounds() =>
        ResolveEpisodeBounds(ClientSettingsStore.Load());

    public static (int Minimum, int Maximum) ResolveEpisodeBounds(ClientSettings settings) =>
        TikTokAccountProfile.NormalizeEpisodeCountBounds(
            settings.PublishMinimumEpisodeCount, settings.PublishMaximumEpisodeCount);

    public static string LimitSelectionToPrefix(string? selection, int keep)
    {
        var text = string.IsNullOrWhiteSpace(selection) ? "all" : selection.Trim();
        return text.Equals("all", StringComparison.OrdinalIgnoreCase) || SelectionExceeds(text, keep)
            ? $"1-{keep}"
            : text;
    }

    public static bool TryReadOriginalEpisodeCount(string projectDir, out int originalEpisodeCount)
    {
        originalEpisodeCount = 0;
        var path = MetadataPath(projectDir);
        if (!File.Exists(path))
            return false;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root is null)
                return false;
            foreach (var key in new[] { "originalEpisodeCount", "original_episode_count" })
            {
                if (root[key] is JsonValue value && value.TryGetValue<int>(out var count) && count > 0)
                {
                    originalEpisodeCount = count;
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    public static bool TryReadKeepCount(string projectDir, out int keepCount)
    {
        keepCount = 0;
        var path = MetadataPath(projectDir);
        if (!File.Exists(path))
            return false;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root is null || !ReadBool(root, "truncatedForTikTokUpload") && !ReadBool(root, "truncated_for_tiktok_upload"))
                return false;
            foreach (var key in new[] { "downloadEpisodeLimit", "download_episode_limit", "effectiveEpisodeCount", "effective_episode_count" })
            {
                if (root[key] is JsonValue value && value.TryGetValue<int>(out var count) && count > 0)
                {
                    keepCount = count;
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static bool SelectionExceeds(string selection, int keep)
    {
        foreach (var part in selection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Contains('-', StringComparison.Ordinal))
            {
                var pieces = part.Split('-', 2, StringSplitOptions.TrimEntries);
                if (pieces.Length == 2 &&
                    int.TryParse(pieces[0], out var start) &&
                    int.TryParse(pieces[1], out var end) &&
                    (start > keep || end > keep))
                    return true;
            }
            else if (int.TryParse(part, out var episode) && episode > keep)
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveSourceDir(string projectDir)
    {
        try
        {
            var source = ProjectWorkspaceService.LoadContext(projectDir).SourceProjectDir;
            return string.IsNullOrWhiteSpace(source) ? Path.GetFullPath(projectDir) : source;
        }
        catch
        {
            return Path.GetFullPath(projectDir);
        }
    }

    private static string MetadataPath(string projectDir) =>
        Path.Combine(ResolveSourceDir(projectDir), "shortdrama-project.json");

    private static bool ReadBool(JsonObject root, string name)
    {
        if (root[name] is not JsonValue value)
            return false;
        if (value.TryGetValue<bool>(out var flag))
            return flag;
        return value.TryGetValue<string>(out var text) && bool.TryParse(text, out flag) && flag;
    }
}
