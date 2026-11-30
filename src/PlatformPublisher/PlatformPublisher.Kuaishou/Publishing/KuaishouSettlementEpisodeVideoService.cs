using System.Text.Json;
using System.Text.RegularExpressions;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public static class KuaishouSettlementEpisodeVideoService
{
    public const string DedupDirectoryName = ".kuaishou-dedup";
    public const string DedupOutputDirectoryName = "去重成片";
    public const string VideosDirectoryName = "videos";
    public const string DedupOriginalsDirectoryName = "原片";
    public const string DedupManifestName = ".validated.json";
    public const string DedupWritingName = ".kuaishou-dedup-writing.json";
    public const string MissingDraftBatchMessage = "已有快手草稿绑定的去重成片缺失或未通过校验。请恢复原批次后续传，或按新分集另建草稿。";
    private const string BatchPrefix = "批次-";

    private sealed record PublishedManifest(string Identity, string AccountKey, string[] Files, string[] EpisodeKeys);

    public sealed record DedupManifest(string Identity, string AccountKey, string[] Files, string? PresetFingerprint = null);

    public static string BatchAccountKey(string accountId) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(accountId.ToUpperInvariant())));

    public static bool HasManagedDedupVideos(string videosDirectory) =>
        File.Exists(Path.Combine(videosDirectory, DedupManifestName)) ||
        File.Exists(Path.Combine(videosDirectory, DedupWritingName));

    public static void EnsureDedupReady(string workflowDirectory)
    {
        if (File.Exists(Path.Combine(workflowDirectory, VideosDirectoryName, DedupWritingName)))
            throw new InvalidOperationException("去重成片尚未通过整批校验，请完成视频去重后再上传或补传。");
    }

    public static DedupManifest? ReadDedupManifest(string videosDirectory)
    {
        var path = Path.Combine(videosDirectory, DedupManifestName);
        if (!File.Exists(path))
            return null;
        var manifest = JsonSerializer.Deserialize<DedupManifest>(File.ReadAllText(path));
        if (manifest is not { Identity.Length: 64, AccountKey.Length: 64, Files.Length: > 0 } ||
            !manifest.Identity.All(Uri.IsHexDigit) || !manifest.AccountKey.All(Uri.IsHexDigit) ||
            !manifest.Files.Select((name, index) => name == DedupEpisodeName(index + 1)).All(matches => matches))
            throw new InvalidOperationException("去重成片校验记录无效，请检查项目的 videos 目录。");
        return manifest;
    }

    public static string DedupEpisodeName(int episode) => $"第{episode.ToString(System.Globalization.CultureInfo.InvariantCulture)}集.mp4";

    public static PublishVideoBatch? ReadCurrentDedupBatch(string workflowDirectory, string accountId)
    {
        EnsureDedupReady(workflowDirectory);
        var directory = Path.Combine(workflowDirectory, VideosDirectoryName);
        if (ReadDedupManifest(directory) is not { } manifest)
            return null;
        if (manifest.AccountKey != BatchAccountKey(accountId))
            throw new InvalidOperationException("videos 中的去重成片属于其他账号，请先使用当前账号重新执行视频去重。");
        var paths = manifest.Files.Select(file => Path.Combine(directory, file)).ToArray();
        EnsureDedupEpisodeOrder(paths);
        return new PublishVideoBatch(manifest.Identity, paths);
    }

    public static PublishVideoBatch ReadBoundDedupBatch(string workflowDirectory, string accountId, string identity)
    {
        Exception? currentFailure = null;
        try
        {
            if (ReadCurrentDedupBatch(workflowDirectory, accountId) is { } current && current.Identity == identity)
                return current;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException)
        {
            currentFailure = ex;
        }

        try
        {
            var paths = ReadHistoricalDedupVideos(workflowDirectory, accountId, identity);
            if (paths.Count > 0)
            {
                EnsureDedupEpisodeOrder(paths);
                return new PublishVideoBatch(identity, paths);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException(MissingDraftBatchMessage, ex);
        }

        throw new InvalidOperationException(MissingDraftBatchMessage, currentFailure);
    }

    public static IReadOnlyList<string> ReadValidatedDedupVideos(string workflowDirectory, string accountId, string identity)
    {
        if (!IsBatchIdentity(identity))
            return [];
        if (ReadCurrentDedupBatch(workflowDirectory, accountId) is { } current)
            return current.Identity == identity ? current.Paths : [];
        return ReadHistoricalDedupVideos(workflowDirectory, accountId, identity);
    }

    private static IReadOnlyList<string> ReadHistoricalDedupVideos(string workflowDirectory, string accountId, string identity)
    {
        if (!IsBatchIdentity(identity))
            return [];
        var accountKey = BatchAccountKey(accountId);
        var publishedRoot = Path.Combine(workflowDirectory, DedupOutputDirectoryName);
        foreach (var (_, batchAccountKey, batch) in ReadPublishedDedupBatches(publishedRoot))
        {
            if (batchAccountKey == accountKey && batch.Identity == identity)
                return batch.Paths;
        }

        var legacyDirectory = Path.Combine(workflowDirectory, DedupDirectoryName, accountKey[..16], identity[..32]);
        var legacyManifest = Path.Combine(legacyDirectory, DedupManifestName);
        return File.Exists(legacyManifest)
            ? ResolveHistoricalPaths(legacyDirectory, JsonSerializer.Deserialize<string[]>(File.ReadAllText(legacyManifest)) ?? [])
            : [];
    }

    private static bool IsBatchIdentity(string identity) => identity.Length == 64 && identity.All(Uri.IsHexDigit);

    public static IEnumerable<(string Directory, string AccountKey, PublishVideoBatch Batch)> ReadPublishedDedupBatches(string root)
    {
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            yield break;
        foreach (var directory in Directory.EnumerateDirectories(root, BatchPrefix + "*").OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory)[BatchPrefix.Length..], "N", out _) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                ReadPublishedManifest(directory) is not { } manifest)
                continue;
            var paths = ResolveHistoricalPaths(directory, manifest.Files);
            if (paths.Length > 0)
                yield return (directory, manifest.AccountKey, new PublishVideoBatch(manifest.Identity, paths));
        }
    }

    private static PublishedManifest? ReadPublishedManifest(string directory)
    {
        var path = Path.Combine(directory, DedupManifestName);
        if (!File.Exists(path))
            return null;
        try
        {
            var manifest = JsonSerializer.Deserialize<PublishedManifest>(File.ReadAllText(path));
            return manifest is { Identity.Length: 64, AccountKey.Length: 64, Files.Length: > 0, EpisodeKeys: not null } &&
                manifest.Identity.All(Uri.IsHexDigit) && manifest.AccountKey.All(Uri.IsHexDigit) ? manifest : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string[] ResolveHistoricalPaths(string directory, string[] names)
    {
        var paths = new string[names.Length];
        for (var index = 0; index < names.Length; index++)
        {
            var name = names[index];
            if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name ||
                !name.StartsWith($"第{index + 1:D4}集.", StringComparison.Ordinal))
                return [];
            paths[index] = Path.Combine(directory, name);
        }
        return paths;
    }

    public static async Task<FileStream> AcquireOutputLockAsync(string workflowDirectory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(workflowDirectory, ".kuaishou-dedup.lock");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(150, cancellationToken);
            }
        }
    }

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".avi",
    };

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "material-videos", "material-clip-output", "素材剪辑输出", "videos-智能重剪前",
        DedupDirectoryName, DedupOutputDirectoryName,
    };

    private static readonly Regex SettlementEpisodePattern = new(@"第\s*(\d+)\s*集", RegexOptions.Compiled);
    private static readonly Regex SortEpisodePattern = new(@"第\s*(\d+)\s*集|[Ee][Pp]\s*(\d+)|(\d+)", RegexOptions.Compiled);
    private static readonly Regex InvalidFileNameChars = new(@"[<>:""/\\|?*\u0000-\u001f]", RegexOptions.Compiled);

    public static IReadOnlyList<string> ReadSource(string sourceDirectory, string workflowDirectory)
    {
        var videos = CollectSourceVideos(sourceDirectory, workflowDirectory);
        return videos.Count == 0 ? [] : ResolveEpisodeNumbers(videos)
            .OrderBy(item => item.Episode).Select(item => item.Path).ToArray();
    }

    internal static string? ReadFirstSource(string sourceDirectory, string workflowDirectory) =>
        CollectSourceVideos(sourceDirectory, workflowDirectory).FirstOrDefault();

    private static List<string> CollectSourceVideos(string sourceDirectory, string workflowDirectory)
    {
        var prepared = Path.GetFullPath(Path.Combine(workflowDirectory, VideosDirectoryName));
        var originals = Path.GetFullPath(Path.Combine(workflowDirectory, DedupOriginalsDirectoryName));
        var videos = Directory.Exists(sourceDirectory) ? Collect(sourceDirectory, prepared, originals) : [];
        if (videos.Count == 0)
        {
            if (Directory.Exists(originals))
                videos = Collect(originals);
            if (Directory.Exists(prepared))
                videos.AddRange(Collect(prepared));
        }
        return videos;
    }

    public static void EnsureDedupEpisodeOrder(IReadOnlyList<string> videos)
    {
        if (videos.Count == 0)
            throw new InvalidOperationException("快手去重成片为空，请重新执行视频去重。");
        for (var index = 0; index < videos.Count; index++)
        {
            var path = videos[index];
            if (SettlementEpisode(Path.GetFileNameWithoutExtension(path)) != index + 1 ||
                !File.Exists(path) || new FileInfo(path).Length == 0)
                throw new InvalidOperationException($"快手去重成片第 {index + 1} 集缺失或集序不正确，请重新执行视频去重。");
        }
    }

    public static IReadOnlyList<string> Prepare(string sourceDirectory, string workflowDirectory, string seriesTitle)
    {
        var sourceDir = Path.GetFullPath(sourceDirectory);
        var workflowDir = Path.GetFullPath(workflowDirectory);
        var videosDir = Path.Combine(workflowDir, VideosDirectoryName);
        if (HasManagedDedupVideos(videosDir))
            return ReadSource(sourceDir, workflowDir);
        var sourceVideos = Directory.Exists(sourceDir) ? Collect(sourceDir) : [];
        if (sourceVideos.Count == 0 && Directory.Exists(videosDir))
            sourceVideos = Collect(videosDir);
        if (sourceVideos.Count == 0)
            return [];

        var titleStem = SafeFileStem(seriesTitle);
        if (string.IsNullOrWhiteSpace(titleStem))
            titleStem = SafeFileStem(Path.GetFileName(workflowDir).TrimStart('_'));
        if (string.IsNullOrWhiteSpace(titleStem))
            titleStem = "短剧";

        var planned = ResolveEpisodeNumbers(sourceVideos);
        Directory.CreateDirectory(videosDir);
        foreach (var (episodeNumber, sourcePath) in planned)
        {
            var suffix = VideoExtensions.Contains(Path.GetExtension(sourcePath))
                ? Path.GetExtension(sourcePath).ToLowerInvariant()
                : ".mp4";
            var targetPath = Path.GetFullPath(Path.Combine(videosDir, $"{titleStem}-第{episodeNumber}集{suffix}"));
            if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
                continue;
            if (File.Exists(targetPath))
            {
                var targetSize = new FileInfo(targetPath).Length;
                if (targetSize > 0 && targetSize == new FileInfo(sourcePath).Length)
                    continue;
                if (targetSize > 0)
                    throw new InvalidOperationException(
                        $"第{episodeNumber}集已存在不同的视频文件：{targetPath}（{targetSize} 字节）与 {sourcePath}（{new FileInfo(sourcePath).Length} 字节）冲突。");
                File.Delete(targetPath);
            }

            MoveFile(sourcePath, targetPath);
        }

        IReadOnlyList<string> prepared = Collect(videosDir);
        var titled = prepared.Where(path => Path.GetFileNameWithoutExtension(path).StartsWith(titleStem, StringComparison.Ordinal)).ToArray();
        if (titled.Length > 0)
            prepared = titled;
        ValidatePrepared(prepared, videosDir);
        return prepared
            .Select(path => (Path: path, Episode: SettlementEpisode(Path.GetFileNameWithoutExtension(path))!.Value))
            .OrderBy(item => item.Episode)
            .Select(item => item.Path)
            .ToArray();
    }

    private static IReadOnlyList<(int Episode, string Path)> ResolveEpisodeNumbers(IReadOnlyList<string> sourceVideos)
    {
        var numbered = sourceVideos.Select(path => (Episode: SettlementEpisode(Path.GetFileNameWithoutExtension(path)), Path: path)).ToArray();
        if (numbered.All(item => item.Episode is null))
            return numbered.Select((item, index) => (index + 1, item.Path)).ToArray();

        var missing = numbered.Where(item => item.Episode is null).Select(item => Path.GetFileName(item.Path)).Take(5).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException($"剧集视频命名不一致，无法确定集号：{string.Join('、', missing)}。请使用“第N集”命名。");

        var duplicates = numbered.GroupBy(item => item.Episode!.Value).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (duplicates.Length > 0)
            throw new InvalidOperationException($"剧集视频集号重复：{string.Join('、', duplicates.Select(value => $"第{value}集"))}。");
        var actual = numbered.Select(item => item.Episode!.Value).OrderBy(value => value).ToArray();
        if (!actual.SequenceEqual(Enumerable.Range(1, actual.Length)))
        {
            var absent = Enumerable.Range(1, actual.Max()).Except(actual).Select(value => $"第{value}集");
            throw new InvalidOperationException($"剧集集号不连续，缺少 {string.Join('、', absent)}。");
        }

        return numbered.Select(item => (item.Episode!.Value, item.Path)).ToArray();
    }

    private static void ValidatePrepared(IReadOnlyList<string> prepared, string videosDir)
    {
        var episodes = new List<int>();
        foreach (var path in prepared)
        {
            var episode = SettlementEpisode(Path.GetFileNameWithoutExtension(path));
            if (episode is null)
                throw new InvalidOperationException($"整理后的剧集视频缺少集号：{Path.GetFileName(path)}（目录：{videosDir}）");
            episodes.Add(episode.Value);
        }

        var duplicates = episodes.GroupBy(value => value).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (duplicates.Length > 0)
            throw new InvalidOperationException($"整理后的剧集视频集号重复：{string.Join('、', duplicates.Select(value => $"第{value}集"))}（目录：{videosDir}）。");
        var ordered = episodes.OrderBy(value => value).ToArray();
        if (!ordered.SequenceEqual(Enumerable.Range(1, ordered.Length)))
        {
            var absent = Enumerable.Range(1, ordered.Max()).Except(ordered).Select(value => $"第{value}集");
            throw new InvalidOperationException($"剧集集号不连续，缺少 {string.Join('、', absent)}（目录：{videosDir}）。");
        }
    }

    private static List<string> Collect(string directory, string? excludedVideos = null, string? excludedOriginals = null)
    {
        var videos = new List<string>();
        Walk(Path.GetFullPath(directory), videos, excludedVideos, excludedOriginals);
        return videos
            .OrderBy(path => SortKey(path, directory))
            .ToList();
    }

    private static void Walk(string directory, List<string> videos, string? excludedVideos, string? excludedOriginals)
    {
        if (string.Equals(directory, excludedVideos, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(directory, excludedOriginals, StringComparison.OrdinalIgnoreCase) ||
            HasManagedDedupVideos(directory))
            return;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (!VideoExtensions.Contains(Path.GetExtension(path)))
                continue;
            var stem = Path.GetFileNameWithoutExtension(path).Trim().ToLowerInvariant();
            if (stem.EndsWith(".transcode", StringComparison.Ordinal) || stem.EndsWith(".pad", StringComparison.Ordinal))
                continue;
            videos.Add(Path.GetFullPath(path));
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (ExcludedDirectories.Contains(Path.GetFileName(child)))
                continue;
            Walk(child, videos, excludedVideos, excludedOriginals);
        }
    }

    private static (int Rank, int Episode, string Path) SortKey(string path, string baseDirectory)
    {
        var relative = Path.GetRelativePath(baseDirectory, path).Replace('\\', '/').ToLowerInvariant();
        var episode = SortEpisode(Path.GetFileNameWithoutExtension(path));
        return episode is null ? (1, int.MaxValue, relative) : (0, episode.Value, relative);
    }

    private static int? SettlementEpisode(string stem)
    {
        var match = SettlementEpisodePattern.Match(stem);
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) && value > 0 ? value : null;
    }

    private static int? SortEpisode(string stem)
    {
        var match = SortEpisodePattern.Match(stem);
        if (!match.Success)
            return null;
        var text = match.Groups.Cast<Group>().Skip(1).Select(group => group.Value).FirstOrDefault(value => !string.IsNullOrEmpty(value));
        return int.TryParse(text, out var value) && value > 0 ? value : null;
    }

    private static string SafeFileStem(string? value)
    {
        var text = InvalidFileNameChars.Replace(value ?? "", "");
        text = Regex.Replace(text, @"\s+", "").Trim(' ', '.');
        if (text.Length > 80)
            text = text[..80];
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
        };
        for (var index = 1; index < 10; index++)
        {
            reserved.Add($"COM{index}");
            reserved.Add($"LPT{index}");
        }

        if (reserved.Contains(text))
            text += "_";
        return text;
    }

    private static void MoveFile(string sourcePath, string targetPath)
    {
        try
        {
            File.Move(sourcePath, targetPath);
        }
        catch (IOException)
        {
            File.Copy(sourcePath, targetPath, overwrite: true);
            File.Delete(sourcePath);
        }
    }
}
