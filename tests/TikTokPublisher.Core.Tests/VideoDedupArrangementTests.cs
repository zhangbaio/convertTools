using System.Text.Json;
using FluentAssertions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Core.Tests;

public sealed class VideoDedupArrangementTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("video-dedup-arrangement-");

    [Fact]
    public async Task A_completed_plan_is_reused_after_copying_the_originals_to_a_new_project()
    {
        var dataRoot = root.CreateSubdirectory("app-data").FullName;
        var store = new VideoDedupArrangementStore(dataRoot);
        var original = root.CreateSubdirectory("original");
        var copy = root.CreateSubdirectory("new-title");
        var first = Path.Combine(original.FullName, "1.mp4");
        var second = Path.Combine(original.FullName, "2.mp4");
        await File.WriteAllBytesAsync(first, new byte[200_000]);
        await File.WriteAllBytesAsync(second, [2]);
        var referenceRoot = original.CreateSubdirectory(Path.Combine("dedup-plan", "reference"));
        await File.WriteAllTextAsync(Path.Combine(referenceRoot.FullName, "manifest.json"), JsonSerializer.Serialize(new
        {
            items = new[] { first, second }.Select(path => new
            {
                relativePath = Path.GetFileName(path),
                size = new FileInfo(path).Length,
                lastWriteTimeUtc = File.GetLastWriteTimeUtc(path),
                durationMs = 30_000,
                fingerprint = VideoDedupProcessorPlan.QuickFingerprint(path),
            }),
        }));
        var jobs = referenceRoot.CreateSubdirectory("jobs");
        const string job = """
            {
              "schemaVersion": 1, "status": "Completed",
              "presetSnapshot": {
                "minimumDurationSeconds": 20, "maximumDurationSeconds": 40,
                "steps": [{ "type": "frameDrop", "frameDropPercent": 8 }]
              },
              "items": [
                { "planSnapshot": {
                  "planVersion": 6, "estimatedOutputDuration": "00:00:23",
                  "inputs": [{ "sourceRelativePath": "1.mp4", "start": "00:00:00", "duration": "00:00:23" }],
                  "timeline": { "sourceDuration": "00:00:23" }, "frameDrop": { "seed": 42 }
                }},
                { "planSnapshot": {
                  "planVersion": 6, "estimatedOutputDuration": "00:00:37",
                  "inputs": [
                    { "sourceRelativePath": "1.mp4", "start": "00:00:23", "duration": "00:00:07" },
                    { "sourceRelativePath": "2.mp4", "start": "00:00:00", "duration": "00:00:30" }
                  ],
                  "timeline": { "sourceDuration": "00:00:37" }, "frameDrop": { "seed": 43 }
                }}
              ]
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(jobs.FullName, "job-1.json"), job);
        using var document = JsonDocument.Parse(job);
        var preset = VideoDedupPresetImporter.FromProcessorJson(document.RootElement.GetProperty("presetSnapshot").GetRawText());
        var registered = await ResolveAsync(store, [first, second], preset, original.FullName, referenceRoot.FullName);
        registered.Cuts[0].Should().Equal(new VideoDedupSlice(0, 0, 23));
        registered.Reference!.Episodes.Select(episode => episode.FrameDropSeed).Should().Equal(42, 43);

        var renamed = new[] { CopyWithDifferentTimestamp(first, copy, "第1集.mp4"), CopyWithDifferentTimestamp(second, copy, "第2集.mp4") };
        var reused = await ResolveAsync(store, renamed, preset, copy.FullName);
        reused.Cuts.Should().BeEquivalentTo(registered.Cuts, options => options.WithStrictOrdering());
        reused.Reference!.Episodes.Select(episode => episode.FrameDropSeed).Should().Equal(42, 43);

        var renderPreset = preset.Clone();
        renderPreset.VideoBitrateMbps = 4;
        var withDifferentBitrate = await ResolveAsync(store, renamed, renderPreset, copy.FullName);
        withDifferentBitrate.Cuts.Should().BeEquivalentTo(registered.Cuts, options => options.WithStrictOrdering());
        withDifferentBitrate.Reference.Should().BeNull();
        renderPreset.TrimEndSeconds = 2;
        var trimmed = await ResolveAsync(store, renamed, renderPreset, copy.FullName);
        trimmed.Cuts.Should().HaveCount(2);
        trimmed.Cuts[0].Should().Equal(new VideoDedupSlice(0, 0, 21));
        trimmed.Cuts[1][0].StartSeconds.Should().Be(23);
        RecordFiles(dataRoot).Should().ContainSingle();

        var originalFingerprint = VideoDedupProcessorPlan.QuickFingerprint(first);
        ChangeMiddleByte(first);
        VideoDedupProcessorPlan.QuickFingerprint(first).Should().Be(originalFingerprint);
        var changed = await ResolveAsync(store, [first, second], preset, original.FullName, referenceRoot.FullName);
        changed.Reference.Should().BeNull();
        RecordFiles(dataRoot).Should().HaveCount(2);
    }

    [Fact]
    public async Task New_plans_are_deterministic_across_empty_stores_and_input_changes_get_distinct_records()
    {
        var original = root.CreateSubdirectory("original");
        var copy = root.CreateSubdirectory("copy");
        var first = Path.Combine(original.FullName, "1.mp4");
        var second = Path.Combine(original.FullName, "2.mp4");
        await File.WriteAllBytesAsync(first, new byte[200_000]);
        await File.WriteAllBytesAsync(second, [2]);
        var preset = new VideoDedupPreset { MinimumDurationSeconds = 20, MaximumDurationSeconds = 40 };

        var firstStore = new VideoDedupArrangementStore(root.CreateSubdirectory("first-store").FullName);
        var expected = await ResolveAsync(firstStore, [first, second], preset, original.FullName);
        var dataRoot = root.CreateSubdirectory("second-store").FullName;
        var store = new VideoDedupArrangementStore(dataRoot);
        var copiedFirst = CopyWithDifferentTimestamp(first, copy, "first.mp4");
        var copiedSecond = CopyWithDifferentTimestamp(second, copy, "second.mp4");

        var copies = new[] { copiedFirst, copiedSecond };
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ResolveAsync(store, copies, preset, copy.FullName)));
        foreach (var result in results)
            result.Cuts.Should().BeEquivalentTo(expected.Cuts, options => options.WithStrictOrdering());
        RecordFiles(dataRoot).Should().ContainSingle();

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = () => ResolveAsync(store, copies, preset, copy.FullName, ct: cancellation.Token);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        RecordFiles(dataRoot).Should().ContainSingle();

        ChangeMiddleByte(copiedFirst);
        await ResolveAsync(store, copies, preset, copy.FullName);
        await ResolveAsync(store, [copiedSecond, copiedFirst], preset, copy.FullName);
        preset.MaximumDurationSeconds = 60;
        await ResolveAsync(store, copies, preset, copy.FullName);
        RecordFiles(dataRoot).Should().HaveCount(4);
    }

    private static Task<VideoDedupArrangement> ResolveAsync(
        VideoDedupArrangementStore store, string[] paths, VideoDedupPreset preset, string project,
        string? reference = null, CancellationToken ct = default) =>
        store.ResolveAsync(paths,
            paths.Select(path => new VideoDedupClip(path, new VideoDedupProbe(30, 1080, 1920, true))).ToArray(),
            preset.NormalizedCopy(), project, reference, ct);

    private static string CopyWithDifferentTimestamp(string source, DirectoryInfo target, string name)
    {
        var path = Path.Combine(target.FullName, name);
        File.Copy(source, path);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(source).AddHours(1));
        return path;
    }

    private static void ChangeMiddleByte(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = 100_000;
            stream.WriteByte(1);
        }
        File.SetLastWriteTimeUtc(path, stamp);
    }

    private static IEnumerable<string> RecordFiles(string dataRoot) =>
        Directory.EnumerateFiles(Path.Combine(dataRoot, "dedup-arrangements"), "*.json");

    public void Dispose() => root.Delete(recursive: true);
}
