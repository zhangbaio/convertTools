using System.Security.Cryptography;
using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using static PlatformPublisher.Kuaishou.Publishing.KuaishouSettlementEpisodeVideoService;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services.VideoDedup;

namespace PlatformPublisher.Desktop.Services;

internal static class KuaishouVideoDedup
{
    internal const string Step = "kuaishou-video-dedup";
    internal const string DispatchStep = "video_dedup";
    internal const string Label = "视频去重";
    internal const string MissingDraftBatchMessage = KuaishouSettlementEpisodeVideoService.MissingDraftBatchMessage;
    private static readonly object StoreGate = new();
    private static (string Path, AccountJsonSettingStore Store)? _accounts;
    private static AccountJsonSettingStore Accounts
    {
        get
        {
            lock (StoreGate)
            {
                var path = PlatformPublisherPaths.MainDatabasePath;
                if (_accounts?.Path != path)
                    _accounts = (path, new AccountJsonSettingStore(new PlatformDatabase(path)));
                return _accounts.Value.Store;
            }
        }
    }
    private static readonly KuaishouPersonalUploadStateStore UploadStates = new(new ProjectStateDocumentStore());
    internal const string EnabledKey = "kuaishou.video-dedup.enabled";
    private const string ManifestName = ".validated.json";

    internal sealed class FailedException(Exception cause) : InvalidOperationException($"视频去重失败：{cause.Message}", cause)
    {
    }

    internal sealed class DraftBatchUnavailableException(Exception? inner = null) : InvalidOperationException(MissingDraftBatchMessage, inner)
    {
    }

    internal static bool IsEnabled(string accountId) =>
        Accounts.TryLoad<bool>(accountId, EnabledKey, out var enabled) && enabled;

    internal static void SetEnabled(string accountId, bool enabled) => Accounts.Save(accountId, EnabledKey, enabled);

    internal static VideoDedupPreset LoadPreset(string accountId, VideoDedupTemplateCatalog? catalog = null) =>
        (catalog ?? VideoDedupTemplateCatalog.OpenDefault()).CaptureRunPreset(
            VideoDedupTemplateAccount.ForKuaishou(accountId), message => System.Diagnostics.Trace.TraceWarning(message));

    internal static void Validate(VideoDedupPreset preset)
    {
        if (preset.DurationRangeError() is { } durationError)
            throw new InvalidOperationException(durationError);
        VideoDedupEffectFilters.Validate(preset);
    }

    internal static async Task<PublishVideoBatch> RunAsync(
        KuaishouPersonalProjectData data, string accountId, string accountName, VideoDedupPreset preset,
        PublishPlatform platform, bool force, Action<string> log, Func<string, CancellationToken, Task<bool>> canPlay,
        CancellationToken ct)
    {
        var workflow = Path.GetFullPath(data.WorkflowDirectory);
        EnsureOrdinaryDirectory(workflow);
        await using var lease = await AcquireOutputLockAsync(workflow, ct);
        var directory = Path.Combine(workflow, VideosDirectoryName);
        EnsureOrdinaryDirectory(directory);
        var presetFingerprint = preset.Fingerprint();

        if (!force)
        {
            var upload = UploadStates.Load(workflow, platform);
            if (upload.HasBoundDedupBatch())
            {
                try
                {
                    var bound = ReadBoundDedupBatch(workflow, accountId, upload.VideoBatchIdentity);
                    upload.BindVideoBatch(bound);
                    log($"复用草稿绑定的 {bound.Paths.Count} 集去重成片。");
                    return bound;
                }
                catch (InvalidOperationException ex)
                {
                    throw new DraftBatchUnavailableException(ex);
                }
            }

            PublishVideoBatch? current = null;
            string? reuseFailure = null;
            try
            {
                current = ReadCurrentDedupBatch(workflow, accountId);
            }
            catch (InvalidOperationException ex)
            {
                reuseFailure = ex.Message;
            }

            if (current is null && !string.IsNullOrWhiteSpace(upload.MiniSeriesId))
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(upload.VideoBatchIdentity)
                    ? "已有快手草稿使用原片。请取消视频去重后续传，或按新分集另建草稿。"
                    : MissingDraftBatchMessage);
            }
            if (current is not null && (!string.IsNullOrWhiteSpace(upload.MiniSeriesId) ||
                ReadDedupManifest(directory)?.PresetFingerprint == presetFingerprint))
            {
                upload.BindVideoBatch(current);
                log($"复用当前账号已校验的 {current.Paths.Count} 集去重成片。");
                return current;
            }
            if (current is not null)
                log("现有成片的模板参数与当前模板不同，将使用原片重新生成。");
            else if (reuseFailure is not null)
                log($"无法复用旧去重批次，将继续使用原片重新生成：{reuseFailure}");
        }

        Validate(preset);
        var originals = KuaishouSettlementEpisodeVideoService.ReadSource(data.SourceDirectory, workflow);
        if (originals.Count == 0)
            originals = data.VideoPaths;
        if (originals.Count == 0)
            throw new InvalidOperationException("没有可去重的原视频，请先下载或导入剧集。");

        var previous = ReadDedupManifest(directory);
        var writingPath = Path.Combine(directory, DedupWritingName);
        var manifestPath = Path.Combine(directory, DedupManifestName);
        var oldFiles = (previous?.Files ?? []).Concat(ReadInterruptedFiles(writingPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sources = new List<FileInfo>(originals.Count);
        for (var index = 0; index < originals.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var source = new FileInfo(originals[index]);
            if ((IsInside(directory, source.FullName) && HasManagedDedupVideos(directory)) ||
                IsInside(Path.Combine(workflow, DedupDirectoryName), source.FullName) ||
                IsInside(Path.Combine(workflow, DedupOutputDirectoryName), source.FullName) ||
                !source.Exists || source.Length == 0 || !await canPlay(source.FullName, ct))
                throw new InvalidOperationException($"第 {index + 1} 集原视频缺失或无法读取：{source.Name}");
            sources.Add(source);
        }
        MoveOriginalsOutOfVideos(workflow, directory, sources, ct);
        var copies = await FindPreparedSourceCopiesAsync(directory, sources, oldFiles, ct);

        var identity = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        string[]? generatedFiles = null;
        try
        {
            var paths = await VideoDedupService.RunDirectSeriesAsync(
                directory, sources.Select(source => source.FullName).ToArray(), accountName, preset, targets =>
                {
                    ct.ThrowIfCancellationRequested();
                    var planned = targets.Select(Path.GetFileName).Select(name => name!).ToArray();
                    foreach (var target in targets)
                    {
                        if (Directory.Exists(target) ||
                            (File.Exists(target) && !oldFiles.Contains(Path.GetFileName(target)) && !copies.Contains(target)))
                            throw new IOException($"videos 中已有不属于旧去重批次的同名文件：{Path.GetFileName(target)}");
                    }

                    foreach (var copy in copies)
                        DeleteOutput(directory, Path.GetFileName(copy));

                    var owned = oldFiles.Concat(planned).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    WriteMarker(writingPath, owned);
                    // 删除旧集的过程中若出错，由记录保留待清理的范围，下一次从原片重试。
                    File.Delete(manifestPath);
                    foreach (var file in oldFiles)
                        DeleteOutput(directory, file);

                    CleanOtherBatches(workflow, Path.Combine(workflow, DedupOutputDirectoryName),
                        Path.Combine(workflow, DedupDirectoryName), log);
                    if (oldFiles.Count > 0)
                        log($"已清除本项目之前的去重成片，使用原视频重新转码。");
                    generatedFiles = planned;
                }, log, ct);

            EnsureDedupEpisodeOrder(paths);
            for (var index = 0; index < paths.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (!await canPlay(paths[index], ct))
                    throw new InvalidOperationException($"第 {index + 1} 集去重成片无法播放。");
            }
            ct.ThrowIfCancellationRequested();
            WriteMarker(manifestPath, new DedupManifest(identity, BatchAccountKey(accountId), generatedFiles!, presetFingerprint));
            File.Delete(writingPath);
            log($"已校验去重成片，原片 {sources.Count} 集，成片 {paths.Count} 集。目录 {directory}。");
            return new PublishVideoBatch(identity, paths);
        }
        catch
        {
            if (generatedFiles is not null && File.Exists(writingPath))
            {
                File.Delete(manifestPath);
                foreach (var file in generatedFiles)
                {
                    try { DeleteOutput(directory, file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log($"清理未完成的成片失败：{ex.Message}");
                    }
                }
            }
            throw;
        }
    }

    private static void MoveOriginalsOutOfVideos(string workflow, string directory, List<FileInfo> sources, CancellationToken ct)
    {
        var originals = Path.Combine(workflow, DedupOriginalsDirectoryName);
        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            if (!IsInside(directory, source.FullName))
                continue;
            ct.ThrowIfCancellationRequested();
            EnsureOrdinaryDirectory(originals);
            var target = Path.Combine(originals, source.Name);
            File.Move(source.FullName, target);
            sources[index] = new FileInfo(target);
        }
    }

    private static async Task<HashSet<string>> FindPreparedSourceCopiesAsync(
        string directory, IReadOnlyList<FileInfo> sources, HashSet<string> oldFiles, CancellationToken ct)
    {
        var copies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prepared = Directory.EnumerateFiles(directory).Where(path =>
            !oldFiles.Contains(Path.GetFileName(path)) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0).ToArray();
        for (var index = 0; index < sources.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[index];
            var copy = KuaishouPersonalEpisodeUploadService.MatchEpisodeFile(prepared, index + 1);
            if (copy is null || new FileInfo(copy).Length != source.Length)
                continue;
            await using var original = source.OpenRead();
            await using var candidate = File.OpenRead(copy);
            var originalHash = await SHA256.HashDataAsync(original, ct);
            var candidateHash = await SHA256.HashDataAsync(candidate, ct);
            if (originalHash.SequenceEqual(candidateHash))
                copies.Add(copy);
        }
        return copies;
    }

    private static bool IsInside(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != "." && relative != ".." && !Path.IsPathRooted(relative) &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string[] ReadInterruptedFiles(string marker)
    {
        if (!File.Exists(marker))
            return [];
        var files = JsonSerializer.Deserialize<string[]>(File.ReadAllText(marker));
        if (files is null || files.Any(file => file is null || file.Length < 7 ||
                !file.StartsWith("第", StringComparison.Ordinal) || !file.EndsWith("集.mp4", StringComparison.Ordinal) ||
                !int.TryParse(file.AsSpan(1, file.Length - 6), out var number) || file != DedupEpisodeName(number) ||
                number < 1))
            throw new InvalidOperationException("未完成的去重记录无效，请检查项目的 videos 目录。");
        return files;
    }

    private static void DeleteOutput(string directory, string file)
    {
        var path = Path.Combine(directory, file);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"去重成片路径是文件链接：{path}");
        File.Delete(path);
    }

    private static void CleanOtherBatches(string workflow, string publishedRoot, string stagingRoot, Action<string> log)
    {
        foreach (var (directory, _, batch) in ReadPublishedDedupBatches(publishedRoot).ToArray())
        {
            foreach (var path in batch.Paths)
                DeleteOutput(directory, Path.GetFileName(path));
            File.Delete(Path.Combine(directory, ManifestName));
            if (Directory.GetFileSystemEntries(directory).Length == 0)
                Directory.Delete(directory);
            else
                log($"已清除旧批次视频，保留其他文件：{directory}。");
        }
        if (Directory.Exists(publishedRoot) && (File.GetAttributes(publishedRoot) & FileAttributes.ReparsePoint) == 0 &&
            Directory.GetFileSystemEntries(publishedRoot).Length == 0)
            Directory.Delete(publishedRoot);
        DeleteLegacyStaging(workflow, stagingRoot);
    }

    private static void DeleteLegacyStaging(string workflow, string directory)
    {
        if (!Directory.Exists(directory))
            return;
        if (!IsInside(workflow, directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"旧去重目录无法安全清理：{directory}");
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var parent))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"旧去重目录中包含文件或目录链接：{entry}");
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
            }
        }
        Directory.Delete(directory, recursive: true);
    }

    private static void EnsureOrdinaryDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"去重目录不能是目录链接：{directory}");
    }

    private static void WriteMarker<T>(string path, T value)
    {
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
