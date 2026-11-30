using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal readonly record struct VideoDedupTransition(string Name, double Duration);

internal sealed record VideoDedupProcessorEpisode(
    IReadOnlyList<VideoDedupSlice> Slices,
    IReadOnlyList<VideoDedupTransition> Transitions,
    ulong? FrameDropSeed,
    double OutputSeconds,
    int? FrameDropInputFrames = null);

internal sealed record VideoDedupProcessorWorkspace(
    VideoDedupProcessorPlan? Plan,
    VideoDedupArrangementRecord? Arrangement,
    string DirectoryPath,
    string ManifestIdentity);

internal sealed record VideoDedupProcessorPlan(string Id, IReadOnlyList<VideoDedupProcessorEpisode> Episodes)
{
    internal static string QuickFingerprint(string path, long? originalLastWriteTicks = null)
    {
        const int chunkSize = 64 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = stream.Length;
        var stamp = originalLastWriteTicks ?? File.GetLastWriteTimeUtc(path).Ticks;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{length}:{stamp}:")));
        var buffer = new byte[(int)Math.Min(length, chunkSize)];
        stream.ReadExactly(buffer);
        hash.AppendData(buffer);
        if (length > chunkSize)
        {
            stream.Position = length - chunkSize;
            stream.ReadExactly(buffer);
            hash.AppendData(buffer);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static VideoDedupProcessorWorkspace? ReadWorkspace(
        IReadOnlyList<string> paths, IReadOnlyList<VideoDedupClip> clips, VideoDedupPreset preset,
        string? sourceProject, CancellationToken ct, string? storedReference = null)
    {
        if (paths.Count == 0 || paths.Count != clips.Count)
            return null;
        var parent = Path.GetDirectoryName(paths[0]);
        if (sourceProject is null &&
            paths.Any(path => !string.Equals(Path.GetDirectoryName(path), parent, StringComparison.OrdinalIgnoreCase)))
            return null;

        var project = sourceProject ?? parent;
        if (project is null)
            return null;
        var workspace = storedReference is not null && File.Exists(Path.Combine(storedReference, "manifest.json"))
            ? storedReference : Path.Combine(project, ".sdp");
        var manifestPath = Path.Combine(workspace, "manifest.json");
        if (!File.Exists(manifestPath))
            return null;

        try
        {
            var manifest = Read<Manifest>(manifestPath);
            if (manifest?.Items is not { } items || items.Length != paths.Count ||
                items.Any(item => item is null || string.IsNullOrWhiteSpace(item.RelativePath)))
                return null;

            var byPath = items.ToDictionary(item => item.RelativePath, StringComparer.OrdinalIgnoreCase);
            var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < paths.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var file = new FileInfo(paths[index]);
                if (!byPath.TryGetValue(file.Name, out var item) || file.Length != item.Size ||
                    Math.Abs(clips[index].Probe.DurationSeconds * 1000 - item.DurationMs) > 1)
                    return null;

                if (string.IsNullOrWhiteSpace(item.Fingerprint))
                {
                    if (file.LastWriteTimeUtc != item.LastWriteTimeUtc.UtcDateTime)
                        return null;
                }
                else
                {
                    // The fingerprint includes the timestamp from the original NTFS file, which may
                    // have changed on an exFAT volume. Verify the copied bytes with the original stamp.
                    var fingerprint = QuickFingerprint(file.FullName, item.LastWriteTimeUtc.UtcDateTime.Ticks);
                    if (!fingerprint.Equals(item.Fingerprint, StringComparison.OrdinalIgnoreCase))
                        return null;
                }
                indices.Add(item.RelativePath, index);
            }

            var (plan, arrangement) = ReadCompletedPlan(workspace, indices, clips, preset, ct);
            var identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(items)));
            return new VideoDedupProcessorWorkspace(plan, arrangement, workspace, identity);
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            // An incomplete SDPwh workspace can still be processed from the local source files.
            return null;
        }
    }

    internal static void MoveImportedReference(string directory, string destination)
    {
        if (Directory.Exists(destination) ||
            !string.Equals(Path.GetFileName(directory), ".sdp", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            // Only relocate the imported manifest and job cache. An original workspace
            // contains project metadata or other files belonging to the source application.
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "manifest.json", "jobs", "progress" };
            if (Directory.EnumerateFileSystemEntries(directory).Any(path => !allowed.Contains(Path.GetFileName(path))))
                return;
            Directory.Move(directory, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The verified source remains usable if the workspace is locked or on another disk.
        }
    }

    private static (VideoDedupProcessorPlan? Plan, VideoDedupArrangementRecord? Arrangement) ReadCompletedPlan(
        string workspace, IReadOnlyDictionary<string, int> indices, IReadOnlyList<VideoDedupClip> clips,
        VideoDedupPreset preset, CancellationToken ct)
    {
        var jobs = Path.Combine(workspace, "jobs");
        if (!Directory.Exists(jobs))
            return default;

        var fingerprint = preset.Fingerprint();
        var durations = clips.Select(clip => clip.Probe.DurationSeconds).ToArray();
        VideoDedupArrangementRecord? compatible = null;
        foreach (var path in Directory.EnumerateFiles(jobs, "job-*.json").OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var job = Read<Job>(path);
                if (job is not { Status: "Completed", Items.Length: > 0, SchemaVersion: 1 } ||
                    job.PresetSnapshot.ValueKind != JsonValueKind.Object)
                    continue;

                var importedPreset = VideoDedupPresetImporter.FromProcessorJson(job.PresetSnapshot.GetRawText());
                if (importedPreset.MinimumDurationSeconds != preset.MinimumDurationSeconds ||
                    importedPreset.MaximumDurationSeconds != preset.MaximumDurationSeconds)
                    continue;

                var episodes = new List<VideoDedupProcessorEpisode>(job.Items.Length);
                var lengths = new long[job.Items.Length];
                var previousClip = -1;
                var previousEnd = 0d;
                foreach (var item in job.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    var snapshot = item?.PlanSnapshot;
                    var episode = ReadEpisode(snapshot, indices, clips, importedPreset, ref previousClip, ref previousEnd);
                    if (episode is null)
                        break;
                    lengths[episodes.Count] = VideoDedupPlanner.Milliseconds(snapshot!.Timeline?.SourceDuration.TotalSeconds ?? 0);
                    var frameCount = episode.FrameDropSeed is null ? null : ReadFrameDropInputCount(workspace, path, item!.ItemId);
                    episodes.Add(episode with { FrameDropInputFrames = frameCount });
                }
                if (episodes.Count != job.Items.Length)
                    continue;

                var plan = new VideoDedupProcessorPlan(Path.GetFileNameWithoutExtension(path), episodes);
                var importedFingerprint = importedPreset.Fingerprint();
                VideoDedupArrangementRecord? arrangement = null;
                if (VideoDedupArrangementRecord.HasValidLengths(lengths, durations.Sum(VideoDedupPlanner.Milliseconds)) &&
                    plan.MatchesCuts(VideoDedupPlanner.Plan(durations, importedPreset, lengths)))
                    arrangement = new VideoDedupArrangementRecord(lengths, importedFingerprint, plan);
                if (importedFingerprint == fingerprint && arrangement is not null)
                    return (plan, arrangement);
                compatible ??= arrangement;
            }
            catch (Exception ex) when (Unreadable(ex))
            {
                // Another completed job may still match.
            }
        }
        return (null, compatible);
    }

    internal bool MatchesCuts(IReadOnlyList<IReadOnlyList<VideoDedupSlice>> cuts) =>
        Episodes.Count == cuts.Count && Episodes.Select((episode, index) =>
            episode.Slices.Count == cuts[index].Count && episode.Slices.Zip(cuts[index], (left, right) =>
                left.ClipIndex == right.ClipIndex &&
                Math.Abs(left.StartSeconds - right.StartSeconds) < 0.0005 &&
                Math.Abs(left.EndSeconds - right.EndSeconds) < 0.0005).All(match => match)).All(match => match);

    private static VideoDedupProcessorEpisode? ReadEpisode(
        EpisodePlan? plan, IReadOnlyDictionary<string, int> indices, IReadOnlyList<VideoDedupClip> clips,
        VideoDedupPreset preset, ref int previousClip, ref double previousEnd)
    {
        if (plan is not { Inputs.Length: > 0, PlanVersion: 6 } || plan.EstimatedOutputDuration <= TimeSpan.Zero)
            return null;

        var slices = new List<VideoDedupSlice>(plan.Inputs.Length);
        foreach (var input in plan.Inputs)
        {
            if (input is null || input.SourceRelativePath is null || !indices.TryGetValue(input.SourceRelativePath, out var index))
                return null;
            var start = input.Start.TotalSeconds;
            var end = start + input.Duration.TotalSeconds;
            if (start < 0 || end <= start || end > clips[index].Probe.DurationSeconds + 0.001 ||
                index < previousClip || (index == previousClip && start < previousEnd - 0.001))
                return null;
            slices.Add(new VideoDedupSlice(index, start, end));
            previousClip = index;
            previousEnd = end;
        }

        var transitions = new VideoDedupTransition[slices.Count - 1];
        Array.Fill(transitions, new VideoDedupTransition("fade", 0));
        foreach (var seam in plan.Timeline?.Transitions?.Seams ?? [])
        {
            if (seam is null || seam.LeftIndex < 0 || seam.LeftIndex >= transitions.Length || seam.RightIndex != seam.LeftIndex + 1)
                return null;
            if (seam.SkipReason is not null)
                continue;

            var direction = seam.Direction switch { "Left" => "left", "Right" => "right", "Up" => "up", "Down" => "down", _ => null };
            var name = seam.Kind switch
            {
                "FadeBlack" => "fadeblack",
                "Dissolve" => "fade",
                "Zoom" => "zoomin",
                "Push" when direction is not null => "slide" + direction,
                "Slide" when direction is not null => "cover" + direction,
                _ => null,
            };
            var duration = seam.Overlap.TotalSeconds;
            if (name is null || duration <= 0 ||
                duration > Math.Min(slices[seam.LeftIndex].Length, slices[seam.RightIndex].Length))
                return null;
            transitions[seam.LeftIndex] = new VideoDedupTransition(name, duration);
        }

        var seconds = plan.EstimatedOutputDuration.TotalSeconds;
        var expected = (slices.Sum(slice => slice.Length) - transitions.Sum(seam => seam.Duration)) / preset.SpeedFactor;
        if (Math.Abs(seconds - expected) > 0.002)
            return null;

        return new VideoDedupProcessorEpisode(slices, transitions, plan.FrameDrop?.Seed, seconds);
    }

    private static int? ReadFrameDropInputCount(string workspace, string jobFile, string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || !itemId.StartsWith("ep-", StringComparison.Ordinal) ||
            Path.GetFileName(itemId) != itemId || itemId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        var path = Path.Combine(workspace, "progress", Path.GetFileNameWithoutExtension(jobFile), itemId + ".json");
        try
        {
            var progress = Read<EpisodeProgress>(path);
            return progress is { Status: "Completed", ExecutionDiagnostics.FrameDropInputFrames: > 0 } &&
                   progress.ItemId == itemId && progress.JobId == Path.GetFileNameWithoutExtension(jobFile)
                ? progress.ExecutionDiagnostics.FrameDropInputFrames : null;
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            return null;
        }
    }

    private static T? Read<T>(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream, Json);
    }

    private static bool Unreadable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException;

    private sealed record Manifest(Source[]? Items);
    private sealed record Source(string RelativePath, long Size, DateTimeOffset LastWriteTimeUtc, long DurationMs, string? Fingerprint);
    private sealed record Job(int SchemaVersion, string Status, JsonElement PresetSnapshot, Item[]? Items);
    private sealed record Item(EpisodePlan? PlanSnapshot, string? ItemId);
    private sealed record EpisodeProgress(string Status, string ItemId, string JobId, ExecutionDiagnostics? ExecutionDiagnostics);
    private sealed record ExecutionDiagnostics(int FrameDropInputFrames);
    private sealed record EpisodePlan(
        int PlanVersion, Segment[]? Inputs, FrameDrop? FrameDrop, Timeline? Timeline, TimeSpan EstimatedOutputDuration);
    private sealed record Segment(string SourceRelativePath, TimeSpan Start, TimeSpan Duration);
    private sealed record FrameDrop(ulong Seed);
    private sealed record Timeline(TransitionPlan? Transitions, TimeSpan SourceDuration);
    private sealed record TransitionPlan(Seam[]? Seams);
    private sealed record Seam(int LeftIndex, int RightIndex, string Kind, string Direction, TimeSpan Overlap, string? SkipReason);
}
