using System.Collections.Concurrent;
using System.IO.Compression;
using TikTokPublisher.Core.Media;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

[Collection("Account AI data root")]
public sealed class MacMetalTransitionTests : IDisposable
{
    private readonly string? previous = AppPaths.DataRootOverride;
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("mac-metal-transitions-");
    public MacMetalTransitionTests() => AppPaths.DataRootOverride = temp.FullName;
    public void Dispose()
    {
        AppPaths.DataRootOverride = previous;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        temp.Delete(true);
    }

    private static readonly VideoDedupProbe Source = new(15, 1080, 1920, true, Format:
        new("hevc", "Main", "yuv420p", "1:1", "tv", "bt709", "bt709", "bt709", "progressive", "30/1", false, 1, 1));
    private static VideoDedupPreset Preset() => new() { TransitionsEnabled = true, TransitionDissolve = true };

    [Fact]
    public void Every_actual_junction_must_be_supported_and_the_timeline_matches_stock()
    {
        VideoDedupClip[] clips = [new("a", Source), new("b", Source), new("c", Source)];
        VideoDedupSlice[] slices = [new(0, 0, 15), new(1, 0, 15), new(2, 0, 15)];
        var preset = Preset();
        preset.TransitionPush = preset.TransitionSlide = preset.TransitionZoom = true;
        var tested = new HashSet<string>();
        var accepted = 0;
        var refused = 0;
        for (var seed = 0; seed < 128; seed++)
        {
            var stock = VideoDedupPlanner.BuildArguments(preset, clips, slices, "out", "h264_videotoolbox", seed);
            var graph = stock[stock.ToList().IndexOf("-filter_complex") + 1];
            var metal = VideoDedupPlanner.MetalArguments(preset, clips, slices, "out", seed, true);
            var transitions = System.Text.RegularExpressions.Regex.Matches(graph, @"xfade=transition=([a-z]+):")
                .Select(m => m.Groups[1].Value).ToArray();
            Assert.Equal(slices.Length - 1, transitions.Length);
            if (transitions.Any(name => name is not ("fade" or "slideleft")))
            {
                Assert.Null(metal);
                refused++;
                continue;
            }
            Assert.NotNull(metal);
            tested.UnionWith(transitions);
            var gpu = metal[metal.ToList().IndexOf("-filter_complex") + 1];
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(graph,
                         @"xfade=transition=(fade|slideleft):duration=([\d.]+):offset=([\d.]+)"))
            {
                var mode = match.Groups[1].Value == "fade" ? 2 : 1;
                Assert.Contains($"tttransition=mode={mode}:duration={match.Groups[2]}:offset={match.Groups[3]}", gpu);
            }
            Assert.Contains(":prepared=1:", gpu);
            Assert.Contains("hwdownload,format=nv12", gpu);
            Assert.Contains("threads=2:lookahead-threads=1", metal);
            accepted++;
        }
        Assert.True(accepted > 0 && refused > 0);
        Assert.Contains("slideleft", tested);
        Assert.Contains("fade", tested);
        preset = Preset();
        Assert.NotNull(VideoDedupPlanner.MetalArguments(preset, clips, slices, "out", 0, false));
        preset.Effects.FrameMixEnabled = true;
        Assert.Null(VideoDedupPlanner.MetalArguments(preset, clips, slices, "out", 0, false));
    }

    [Fact]
    public void Unsupported_sources_and_effects_never_request_a_private_encoder()
    {
        VideoDedupClip[] clips = [new("a", Source), new("b", Source)];
        VideoDedupSlice[] slices = [new(0, 0, 15), new(1, 0, 15)];
        var preset = Preset();
        IReadOnlyList<string>? Args() => VideoDedupPlanner.MetalArguments(preset, clips, slices, "out", 0, false);
        Assert.NotNull(Args());
        preset.Effects.NaturalColorStrength = 10;
        Assert.Contains(Args()!, a => a.Contains("strength=0.1"));
        preset.Effects.Exposure = 15;
        Assert.Null(Args());
        preset.Effects.Exposure = 0;
        preset.EncodingPreference = VideoDedupPreset.EncodingSoftwareOnly;
        Assert.Null(Args());
        preset.EncodingPreference = VideoDedupPreset.EncodingHardwareFirst;
        clips[1] = new("hdr", Source with { Format = Source.Format! with { PixelFormat = "yuv420p10le" } });
        Assert.Null(Args());
        clips[1] = new("silent", Source with { HasAudio = false });
        Assert.Null(Args());
        clips[1] = new("other-size", Source with { Height = 1922 });
        Assert.Null(Args());
    }

    [Fact]
    public void Local_opt_in_is_separate_from_hybrid_and_excluded_from_cloud()
    {
        Assert.False(MacMetalTransitions.Enabled);
        if (!MacMetalTransitions.Supported)
        {
            MacMetalTransitions.SetEnabled(true);
            Assert.Empty(temp.EnumerateFileSystemInfos());
            return;
        }
        Assert.Throws<IOException>(() => MacMetalTransitions.SetEnabled(true));
        Directory.CreateDirectory(Path.GetDirectoryName(MacMetalTransitions.Helper)!);
        File.WriteAllText(MacMetalTransitions.Helper, "fixture");
        MacMetalTransitions.SetEnabled(true);
        Assert.True(MacMetalTransitions.Enabled);
        Assert.False(MacHybridTranscoding.Enabled);
        var model = new ProjectConcurrencySettingsViewModel(new TikTokClientSettingsRepository(AppPaths.AppDatabaseFile), null);
        model.Load();
        Assert.True(model.ShowsMacMetal && model.MacMetalEnabled);
        var zip = Path.Combine(temp.FullName, "export.zip");
        File.WriteAllText(AppPaths.AccountsFile, "[]");
        PublisherConfigTransfer.ExportTo(zip, false);
        using var archive = ZipFile.OpenRead(zip);
        Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains("metal", StringComparison.OrdinalIgnoreCase));
        MacMetalTransitions.SetEnabled(false);
        Assert.False(MacMetalTransitions.Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_helper_retries_only_this_episode_but_cancellation_does_not_retry(bool cancel)
    {
        if (!MacMetalTransitions.Supported || VideoProcessingConcurrency.ManualMaximum < 4) return;
        var limit = VideoDedupEncodeGate.ReadUsage().Limit;
        var cpu = VideoDedupCpuBudget.CurrentConcurrency;
        VideoDedupEncodeGate.Configure(4);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var dir = temp.CreateSubdirectory("series").FullName;
            File.WriteAllBytes(Path.Combine(dir, "01.mp4"), [1]);
            File.WriteAllBytes(Path.Combine(dir, "02.mp4"), [2]);
            Directory.CreateDirectory(Path.GetDirectoryName(MacMetalTransitions.Helper)!);
            File.WriteAllText(MacMetalTransitions.Helper, "fixture");
            MacMetalTransitions.SetEnabled(true);
            var preset = Preset();
            preset.MinimumDurationSeconds = 20;
            preset.MaximumDurationSeconds = 40;
            var paths = new List<bool>();
            VideoDedupService.EncoderForTests = "h264_videotoolbox";
            VideoDedupService.ProbeForTests = (_, _) => Task.FromResult(Source);
            VideoDedupService.RunProcessForTests = (args, token) =>
            {
                var accelerated = args.Any(a => a.Contains("tttransition="));
                paths.Add(accelerated);
                if (accelerated)
                {
                    if (cancel) { ct.Cancel(); token.ThrowIfCancellationRequested(); }
                    throw new InvalidOperationException("fixture: no GPU");
                }
                File.WriteAllBytes(args[^1], [3]);
                return Task.CompletedTask;
            };
            var run = VideoDedupService.RunWithPresetAsync(new QueueProjectItem { ProjectDir = dir, EpisodeCount = 2 },
                new TikTokAccountProfile { Id = "test" }, preset, 1, true, null, ct.Token, allowMacHybrid: true);
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            else await run;
            Assert.Equal(cancel ? new[] { true } : new[] { true, false }, paths);
        }
        finally
        {
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.RunProcessForTests = null;
            VideoDedupEncodeGate.Configure(limit);
            VideoDedupCpuBudget.Configure(cpu, Environment.ProcessorCount);
        }
    }

    [MetalSmoke]
    public async Task Real_queue_encodes_on_all_four_slots_and_validates_outputs()
    {
        var limit = VideoProcessingConcurrency.LoadSettings();
        using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MacMetalTransitions.Helper)!);
            File.CreateSymbolicLink(MacMetalTransitions.Helper, Environment.GetEnvironmentVariable("TEST_METAL4_HELPER")!);
            MacMetalTransitions.SetEnabled(true);
            await VideoProcessingConcurrency.SaveSettingsAsync(new(false, 4), ct.Token);
            var dir = temp.CreateSubdirectory("series").FullName;
            var input = Path.Combine(dir, "01.mp4");
            await FfmpegRunner.RunAsync(FfmpegLocator.ResolveFfmpeg(), ["-loglevel","error","-f","lavfi","-i",
                "testsrc2=size=1080x1920:rate=30:duration=4","-f","lavfi","-i","sine=duration=4","-c:v","libx264",
                "-preset","ultrafast","-colorspace","bt709","-color_primaries","bt709","-color_trc","bt709","-color_range","tv","-c:a","aac",input], ct.Token);
            for (var i = 2; i <= 8; i++) File.Copy(input, Path.Combine(dir, $"{i:00}.mp4"));
            var preset = Preset();
            preset.MinimumDurationSeconds = 7;
            preset.MaximumDurationSeconds = 9;
            var logs = new ConcurrentBag<string>();
            await VideoDedupService.RunWithPresetAsync(new QueueProjectItem { ProjectDir = dir, EpisodeCount = 8 },
                new TikTokAccountProfile { Id = "test" }, preset, 1, true, logs.Add, ct.Token, allowMacHybrid: true);
            Assert.DoesNotContain(logs, line => line.Contains("Metal 4 不可用"));
            for (var i = 1; i <= 4; i++) Assert.Contains(logs, line => line.Contains($"第 {i} 路 · {(i <= 2 ? "h264_videotoolbox" : "libx264")}"));
            Assert.Equal(4, Directory.GetFiles(dir, "*.mp4").Length);
        }
        finally { await VideoProcessingConcurrency.SaveSettingsAsync(limit); }
    }

    private sealed class MetalSmokeAttribute : FactAttribute
    {
        public MetalSmokeAttribute()
        {
            if (!MacMetalTransitions.Supported || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_METAL4_HELPER")))
                Skip = "Requires Apple Silicon macOS 26 and TEST_METAL4_HELPER (absolute path to built helper)";
        }
    }
}
