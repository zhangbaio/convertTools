using System.Text.RegularExpressions;
using TikTokPublisher.Core.Queue;
using System.Text.Json;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Core.Services;

/// <summary>解析项目目录内待上传视频（对齐 Python <c>project_payload.py</c>）。</summary>
public static class ProjectVideoResolver
{
    private const string UploadStagingDirName = "tiktok_upload_videos";
    public const string SourceOriginalsDirectoryName = "source-originals";
    public const string MaterialVideoDirectoryName = "material-videos";
    public const string PublishedMaterialDirectoryName = "tiktok-published";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".webm", ".mkv", ".avi", ".flv", ".wmv",
    };

    private static readonly HashSet<string> IgnoredSourceDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "workflow", "archive", UploadStagingDirName, SourceOriginalsDirectoryName, "去重成片", TikTokDedupUploadBatch.PlanDirectoryName,
    };

    private static readonly string[] IncompleteDownloadSuffixes =
    [
        ".aria2", ".part", ".partial", ".download", ".crdownload",
    ];

    public static IReadOnlyList<string> ResolveUploadVideos(string sourceProjectDir, bool allowStagedFallback = false)
    {
        var source = Path.GetFullPath(sourceProjectDir);
        if (!Directory.Exists(source))
            return Array.Empty<string>();

        var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(source);
        if (string.IsNullOrWhiteSpace(workflow))
            workflow = source;

        if (TikTokDedupUploadBatch.TryRead(workflow, out _, out var deduplicated))
            return deduplicated;

        var sourceVideos = ResolveSourceVideosFromRoots(source, workflow);
        var stagedVideos = ResolveStagedUploadVideosFromWorkflow(workflow);

        // Once the upload staging directory contains videos, it is the canonical
        // upload set. Source/material copies must not override or inflate it.
        var videoPaths = allowStagedFallback && stagedVideos.Count > 0
            ? stagedVideos
            : sourceVideos;

        if (videoPaths.Count == 0)
            return Array.Empty<string>();

        return videoPaths;
    }

    public static IReadOnlyList<string> ResolveSourceVideos(
        string sourceProjectDir,
        bool allowStagedFallback = false,
        bool applyOverLimitSlice = true)
    {
        var source = Path.GetFullPath(sourceProjectDir);
        if (!Directory.Exists(source))
            return Array.Empty<string>();

        var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(source);
        if (string.IsNullOrWhiteSpace(workflow))
            workflow = source;

        var sourceVideos = ResolveSourceVideosFromRoots(source, workflow, applyOverLimitSlice);
        if (sourceVideos.Count > 0)
            return sourceVideos;

        return allowStagedFallback ? ResolveStagedUploadVideosFromWorkflow(workflow) : Array.Empty<string>();
    }

    public static IReadOnlyList<string> ResolveStagedUploadVideos(string sourceProjectDir)
    {
        var source = Path.GetFullPath(sourceProjectDir);
        if (!Directory.Exists(source))
            return Array.Empty<string>();

        var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(source);
        if (string.IsNullOrWhiteSpace(workflow))
            workflow = source;

        return TikTokDedupUploadBatch.TryRead(workflow, out _, out var deduplicated)
            ? deduplicated
            : ResolveStagedUploadVideosFromWorkflow(workflow);
    }

    internal static bool TryResolveDedupUploadVideos(string sourceProjectDir, out IReadOnlyList<string> paths, out int expectedCount)
    {
        var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(sourceProjectDir);
        var managed = TikTokDedupUploadBatch.TryRead(workflow, out var batch, out paths);
        expectedCount = batch?.EpisodeCount ?? 0;
        return managed;
    }

    /// <summary>
    /// Resolves videos that may be used to generate local materials. Unlike
    /// <see cref="ResolveUploadVideos"/>, this includes the isolated cache restored
    /// from an already-uploaded TikTok series. The cache is deliberately never part
    /// of the upload resolver, so a later forced upload cannot publish platform
    /// downloads as if they were original source files.
    /// </summary>
    public static IReadOnlyList<string> ResolveMaterialVideos(
        string sourceProjectDir,
        bool allowStagedFallback = true)
    {
        var source = Path.GetFullPath(sourceProjectDir);
        if (!Directory.Exists(source))
            return Array.Empty<string>();

        var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(source);
        if (string.IsNullOrWhiteSpace(workflow))
            workflow = source;

        if (TikTokDedupUploadBatch.TryRead(workflow, out _, out var deduplicated))
            return deduplicated;

        var local = ResolveSourceVideosFromRoots(source, workflow);
        if (local.Count == 0 && allowStagedFallback)
            local = ResolveStagedUploadVideosFromWorkflow(workflow);

        var published = ResolvePublishedMaterialVideosFromWorkflow(workflow);
        var recovery = ResolvePublishedRecoveryCacheVideos(source);
        if (published.Count == 0 && recovery.Count == 0)
            return local;

        return DedupeAndSort(
            local.Concat(published).Concat(recovery).ToList(),
            path => NaturalKey(Path.GetFileName(path)));
    }

    /// <summary>Material videos suitable for ASR, scripts, outlines, and character discovery.</summary>
    public static IReadOnlyList<string> ResolveNarrativeVideos(
        string sourceProjectDir,
        bool allowStagedFallback = true) =>
        ResolveMaterialVideos(sourceProjectDir, allowStagedFallback)
            .Where(path => !string.Equals(
                Path.GetFileName(path),
                "证明材料抽帧兜底.mp4",
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

    public static string ResolvePublishedMaterialVideoDirectory(string sourceProjectDir)
    {
        var source = Path.GetFullPath(sourceProjectDir);
        var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(source);
        if (string.IsNullOrWhiteSpace(workflow))
            workflow = source;
        return Path.Combine(
            workflow,
            MaterialVideoDirectoryName,
            PublishedMaterialDirectoryName);
    }

    private static List<string> ResolveSourceVideosFromRoots(
        string sourceProjectDir,
        string workflowProjectDir,
        bool applyOverLimitSlice = true)
    {
        var candidates = new List<string>();
        foreach (var root in new[] { sourceProjectDir, Path.Combine(sourceProjectDir, "videos"), Path.Combine(workflowProjectDir, "videos") })
        {
            if (!Directory.Exists(root)) continue;
            candidates.AddRange(EnumerateSourceVideos(root));
        }

        var sorted = DedupeAndSort(candidates);
        return applyOverLimitSlice ? ApplyOverLimitEpisodeSlice(sourceProjectDir, sorted) : sorted;
    }

    private static IEnumerable<string> EnumerateSourceVideos(string root)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*.*", SearchOption.TopDirectoryOnly))
        {
            if (IsCandidateVideoFile(path))
                yield return Path.GetFullPath(path);
        }

        foreach (var child in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(child);
            if (string.IsNullOrWhiteSpace(name) ||
                name.StartsWith(".", StringComparison.Ordinal) ||
                IgnoredSourceDirectoryNames.Contains(name))
            {
                continue;
            }

            foreach (var path in EnumerateSourceVideos(child))
                yield return path;
        }
    }

    private static List<string> ResolveStagedUploadVideosFromWorkflow(string workflowProjectDir)
    {
        var stagingRoot = Path.Combine(workflowProjectDir, UploadStagingDirName);
        if (!Directory.Exists(stagingRoot)) return new List<string>();

        var candidates = Directory.EnumerateFiles(stagingRoot, "*.*", SearchOption.AllDirectories)
            .Where(IsCandidateVideoFile)
            .Select(Path.GetFullPath)
            .ToList();

        return DedupeAndSort(candidates, path =>
        {
            var relative = Path.GetRelativePath(stagingRoot, path);
            return NaturalKey(relative);
        });
    }

    private static List<string> ResolvePublishedMaterialVideosFromWorkflow(string workflowProjectDir)
    {
        var cacheRoot = Path.Combine(
            workflowProjectDir,
            MaterialVideoDirectoryName,
            PublishedMaterialDirectoryName);
        if (!Directory.Exists(cacheRoot)) return new List<string>();

        var candidates = Directory.EnumerateFiles(cacheRoot, "*.*", SearchOption.AllDirectories)
            .Where(IsCandidateVideoFile)
            .Select(Path.GetFullPath)
            .ToList();
        return DedupeAndSort(candidates, path =>
            NaturalKey(Path.GetRelativePath(cacheRoot, path)));
    }

    private static List<string> ResolvePublishedRecoveryCacheVideos(string sourceProjectDir)
    {
        var metadataPath = Path.Combine(sourceProjectDir, "shortdrama-project.json");
        if (!File.Exists(metadataPath)) return new List<string>();

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
            var root = document.RootElement;
            if (!TryGetString(root, "queueEntryDramaType", out var sourceType) ||
                !string.Equals(
                    sourceType,
                    DeletedCopyrightProofPublishedVideoRecoveryService.RecoverySourceType,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new List<string>();
            }

            var title = FirstJsonString(root, "newTitle", "title", "displayName");
            var seriesId = FirstJsonString(root, "tiktokSeriesId");
            var workspaceRoot = Directory.GetParent(sourceProjectDir)?.FullName;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(workspaceRoot))
                return new List<string>();

            var cacheRoot = DeletedCopyrightProofPublishedVideoRecoveryService
                .ResolveStagingDirectory(workspaceRoot, title, seriesId);
            if (!Directory.Exists(cacheRoot)) return new List<string>();

            return DedupeAndSort(
                Directory.EnumerateFiles(cacheRoot, "*.*", SearchOption.AllDirectories)
                    .Where(IsCandidateVideoFile)
                    .Select(Path.GetFullPath)
                    .ToList(),
                path => NaturalKey(Path.GetRelativePath(cacheRoot, path)));
        }
        catch (JsonException)
        {
            return new List<string>();
        }
        catch (IOException)
        {
            return new List<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    private static string FirstJsonString(JsonElement root, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (TryGetString(root, propertyName, out var value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return string.Empty;
    }

    private static bool TryGetString(JsonElement root, string propertyName, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString() ?? string.Empty;
        return true;
    }

    internal static bool IsCompleteVideoFile(string path)
    {
        var name = Path.GetFileName(path);
        return VideoExtensions.Contains(Path.GetExtension(path))
            && !name.EndsWith(".silencefix.mp4", StringComparison.OrdinalIgnoreCase)
            && !IncompleteDownloadSuffixes.Any(suffix => File.Exists(path + suffix));
    }

    private static bool IsCandidateVideoFile(string path) => IsCompleteVideoFile(path);

    private static List<string> ApplyOverLimitEpisodeSlice(string sourceProjectDir, List<string> videos)
    {
        if (videos.Count == 0)
            return videos;

        var limit = ReadOverLimitKeepCount(sourceProjectDir);
        if (limit is null || videos.Count <= limit.Value)
            return videos;

        return videos.Take(limit.Value).ToList();
    }

    private static int? ReadOverLimitKeepCount(string sourceProjectDir)
    {
        var path = Path.Combine(sourceProjectDir, "shortdrama-project.json");
        if (!File.Exists(path))
            return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            if (!ReadBool(document.RootElement, "truncatedForTikTokUpload") &&
                !ReadBool(document.RootElement, "truncated_for_tiktok_upload"))
                return null;

            foreach (var key in new[] { "downloadEpisodeLimit", "download_episode_limit", "effectiveEpisodeCount", "effective_episode_count" })
            {
                if (document.RootElement.TryGetProperty(key, out var property) &&
                    property.TryGetInt32(out var count) &&
                    count > 0)
                    return count;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static bool ReadBool(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
            return false;
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(property.GetString(), out var value) && value,
            _ => false,
        };
    }

    private static List<string> DedupeAndSort(List<string> paths, Func<string, IComparable[]>? keyFn = null)
    {
        keyFn ??= NaturalKey;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();
        foreach (var path in paths.OrderBy(p => keyFn(p), Comparer<IComparable[]>.Create(CompareNaturalKeys)))
        {
            if (!seen.Add(path)) continue;
            ordered.Add(path);
        }
        return ordered;
    }

    private static IComparable[] NaturalKey(string value)
    {
        var parts = new List<IComparable>();
        foreach (var token in Regex.Split(value, @"(\d+)"))
        {
            if (string.IsNullOrEmpty(token)) continue;
            parts.Add(int.TryParse(token, out var n) ? n : token.ToLowerInvariant());
        }
        return parts.ToArray();
    }

    private static int CompareNaturalKeys(IComparable[]? left, IComparable[]? right)
    {
        left ??= Array.Empty<IComparable>();
        right ??= Array.Empty<IComparable>();
        var count = Math.Max(left.Length, right.Length);
        for (var i = 0; i < count; i++)
        {
            if (i >= left.Length) return -1;
            if (i >= right.Length) return 1;
            var cmp = Comparer<IComparable>.Default.Compare(left[i], right[i]);
            if (cmp != 0) return cmp;
        }
        return 0;
    }
}
