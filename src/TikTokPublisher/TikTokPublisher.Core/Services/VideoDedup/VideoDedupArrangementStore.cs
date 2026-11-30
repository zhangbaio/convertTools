using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal sealed record VideoDedupArrangementRecord(
    long[] EpisodeMilliseconds, string? ReferencePreset = null, VideoDedupProcessorPlan? Reference = null)
{
    internal static bool HasValidLengths(long[]? lengths, long total)
    {
        if (lengths is not { Length: > 0 })
            return false;
        foreach (var length in lengths)
        {
            if (length <= 0 || length > total)
                return false;
            total -= length;
        }
        return total == 0;
    }
}

internal sealed record VideoDedupArrangement(
    IReadOnlyList<IReadOnlyList<VideoDedupSlice>> Cuts, VideoDedupProcessorPlan? Reference, string? ImportedDirectory);

internal sealed class VideoDedupArrangementStore(string dataRoot)
{
    private readonly string directory = Path.Combine(dataRoot, "dedup-arrangements");

    internal async Task<VideoDedupArrangement> ResolveAsync(
        IReadOnlyList<string> paths, IReadOnlyList<VideoDedupClip> clips, VideoDedupPreset preset,
        string? sourceProject, string? storedReference, CancellationToken ct)
    {
        var durations = clips.Select(clip => clip.Probe.DurationSeconds).ToArray();
        var milliseconds = durations.Select(VideoDedupPlanner.Milliseconds).ToArray();
        var total = milliseconds.Sum();
        var minimum = VideoDedupPlanner.Milliseconds(preset.MinimumDurationSeconds);
        var maximum = VideoDedupPlanner.Milliseconds(preset.MaximumDurationSeconds);
        var hashes = new string[paths.Count];
        for (var index = 0; index < paths.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            await using var source = new FileStream(paths[index], FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            hashes[index] = Convert.ToHexString(await SHA256.HashDataAsync(source, ct).ConfigureAwait(false));
        }

        var key = VideoDedupRandom.ArrangementKey(milliseconds, minimum, maximum, hashes);
        var recordPath = Path.Combine(directory, Convert.ToHexString(key) + ".json");
        var record = Read(recordPath, total);
        var imported = VideoDedupProcessorPlan.ReadWorkspace(paths, clips, preset, sourceProject, ct, storedReference);
        var bindingPath = imported is null ? null : Path.Combine(directory, imported.ManifestIdentity + ".source");
        var contentIdentity = bindingPath is null ? null : Convert.ToHexString(
            SHA256.HashData(Encoding.ASCII.GetBytes(string.Join('\n', hashes))));
        if (!MatchesBinding(bindingPath, contentIdentity))
            imported = null;
        if (record is null)
        {
            var calculated = new VideoDedupArrangementRecord(
                VideoDedupPlanner.ArrangeLengths(total, minimum, maximum, VideoDedupRandom.ArrangementSeed(key)));
            if (calculated.EpisodeMilliseconds.Length == 0)
                return new VideoDedupArrangement([], null, imported?.DirectoryPath);
            record = await SaveOrReadWinnerAsync(directory, recordPath, calculated, imported?.Arrangement,
                bindingPath, contentIdentity, total, ct).ConfigureAwait(false);
        }

        var cuts = VideoDedupPlanner.Plan(durations, preset, record.EpisodeMilliseconds);
        var reference = record.ReferencePreset == preset.Fingerprint() ? record.Reference
            : MatchesBinding(bindingPath, contentIdentity) ? imported?.Plan : null;
        if (reference is not null && !reference.MatchesCuts(cuts))
            reference = null;
        return new VideoDedupArrangement(cuts, reference, imported?.DirectoryPath);
    }

    private static bool MatchesBinding(string? path, string? contentIdentity)
    {
        if (path is null)
            return true;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return string.Equals(JsonSerializer.Deserialize<string>(stream), contentIdentity, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static VideoDedupArrangementRecord? Read(string path, long total)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var record = JsonSerializer.Deserialize<VideoDedupArrangementRecord>(stream);
            return HasValidRecord(record, total) ? record : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    private static bool HasValidRecord(VideoDedupArrangementRecord? record, long total) =>
        record is not null && VideoDedupArrangementRecord.HasValidLengths(record.EpisodeMilliseconds, total) &&
        (record.Reference is null || record.Reference.Episodes?.Count == record.EpisodeMilliseconds.Length &&
            record.Reference.Episodes.All(episode => episode?.Slices is not null && episode.Transitions is not null));

    private static async Task<VideoDedupArrangementRecord> SaveOrReadWinnerAsync(
        string directory, string path, VideoDedupArrangementRecord calculated, VideoDedupArrangementRecord? imported,
        string? bindingPath, string? contentIdentity, long total, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, ".write.lock");
        FileStream lease;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }

        using (lease)
        {
            var existing = Read(path, total);
            if (existing is not null)
                return existing;

            var candidate = calculated;
            if (imported is not null && MatchesBinding(bindingPath, contentIdentity))
            {
                // An imported manifest may only have sampled fingerprints. Bind it to the first
                // verified full source set, so later edits cannot acquire its historical cuts.
                if (!File.Exists(bindingPath))
                    await WriteAsync(bindingPath!, contentIdentity!, ct).ConfigureAwait(false);
                candidate = imported;
            }
            await WriteAsync(path, candidate, ct).ConfigureAwait(false);
            return candidate;
        }
    }

    private static async Task WriteAsync<T>(string path, T value, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, value, cancellationToken: ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            ResilientFileSystem.TryDeleteFile(temporary);
        }
    }
}
