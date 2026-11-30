using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal sealed record TikTokDedupUploadBatch(string Preset, string SourceIdentity, int EpisodeCount)
{
    private const string ManifestName = ".dedup-batch.json";
    internal const string PlanDirectoryName = "dedup-plan";
    internal const string WorkingDirectoryName = "working";
    private const string PreviousDirectoryName = "previous-upload";

    internal static bool TryRead(string workflow, out TikTokDedupUploadBatch? batch, out IReadOnlyList<string> videos)
    {
        batch = null;
        videos = [];
        var directory = Path.Combine(workflow, TikTokUploadStagingService.StagingDirName);
        var manifest = Path.Combine(directory, ManifestName);
        if (!File.Exists(manifest))
        {
            // A process stopped between the two directory moves. Do not fall back to raw videos
            // while the previous managed upload set is waiting to be restored.
            return Directory.Exists(Path.Combine(workflow, PlanDirectoryName, PreviousDirectoryName));
        }

        try
        {
            batch = JsonSerializer.Deserialize<TikTokDedupUploadBatch>(File.ReadAllText(manifest));
            if (batch is not { EpisodeCount: > 0 } ||
                string.IsNullOrWhiteSpace(batch.Preset) || string.IsNullOrWhiteSpace(batch.SourceIdentity))
                return true;

            var files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .Where(file => string.Equals(Path.GetExtension(file), ".mp4", StringComparison.OrdinalIgnoreCase))
                .Select(file => (File: file, Episode: TikTokUploadStagingService.ResolveEpisode(file)))
                .OrderBy(entry => entry.Episode)
                .ToArray();
            if (files.Length == batch.EpisodeCount && files.Select((entry, index) =>
                entry.Episode == index + 1 && new FileInfo(entry.File).Length > 0 &&
                ProjectVideoResolver.IsCompleteVideoFile(entry.File)).All(valid => valid))
            {
                videos = files.Select(entry => entry.File).ToArray();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged batch is still managed, so the original source is not substituted for it.
        }
        return true;
    }

    internal static string IdentifySources(IEnumerable<(string Key, string Path)> sources)
    {
        var entries = sources.Select(source =>
        {
            var file = new FileInfo(source.Path);
            return FormattableString.Invariant($"{source.Key}:{file.Length}:{file.LastWriteTimeUtc.Ticks}");
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries))));
    }

    internal static FileStream Acquire(string planRoot)
    {
        Directory.CreateDirectory(planRoot);
        try
        {
            return new FileStream(Path.Combine(planRoot, "render.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("当前项目的视频去重正在执行，请等本轮处理结束。", ex);
        }
    }

    internal static void RecoverPrevious(string workflow, string planRoot)
    {
        var previous = Path.Combine(planRoot, PreviousDirectoryName);
        if (!Directory.Exists(previous))
            return;
        var upload = Path.Combine(workflow, TikTokUploadStagingService.StagingDirName);
        if (Directory.Exists(upload))
            ResilientFileSystem.DeleteDirectory(previous);
        else
            Directory.Move(previous, upload);
    }

    internal void Publish(string workflow, string planRoot, string working)
    {
        var upload = Path.Combine(workflow, TikTokUploadStagingService.StagingDirName);
        var previous = Path.Combine(planRoot, PreviousDirectoryName);
        File.WriteAllText(Path.Combine(working, ManifestName), JsonSerializer.Serialize(this));

        if (Directory.Exists(upload))
            Directory.Move(upload, previous);
        try
        {
            Directory.Move(working, upload);
        }
        catch
        {
            if (Directory.Exists(previous) && !Directory.Exists(upload))
                Directory.Move(previous, upload);
            throw;
        }
        ResilientFileSystem.TryDeleteDirectory(previous);
    }
}
