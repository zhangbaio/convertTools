using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using TikTokPublisher.Core.Media;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

[Collection("Account AI data root")]
public sealed class MacHybridTranscodingTests : IDisposable
{
    private readonly string? _previousRoot = AppPaths.DataRootOverride;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("tiktok-mac-hybrid-");

    public MacHybridTranscodingTests() => AppPaths.DataRootOverride = _temp.FullName;

    public void Dispose()
    {
        AppPaths.DataRootOverride = _previousRoot;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Delete(recursive: true);
    }

    [Fact]
    public void Opt_in_is_machine_specific_off_by_default_and_not_exported()
    {
        Assert.False(MacHybridTranscoding.SupportsMachine(false, Architecture.Arm64));
        Assert.False(MacHybridTranscoding.SupportsMachine(false, Architecture.X64));
        Assert.False(MacHybridTranscoding.SupportsMachine(true, Architecture.X64));
        Assert.True(MacHybridTranscoding.SupportsMachine(true, Architecture.Arm64));
        Assert.False(MacHybridTranscoding.Enabled);
        MacHybridTranscoding.SetEnabled(true);
        Assert.Equal(MacHybridTranscoding.Supported, MacHybridTranscoding.Enabled);
        if (!MacHybridTranscoding.Supported)
            Assert.Empty(_temp.EnumerateFiles());
        var zip = Path.Combine(_temp.FullName, "config.zip");
        File.WriteAllText(AppPaths.AccountsFile, "[]");
        PublisherConfigTransfer.ExportTo(zip, includeRunData: false);
        using (var archive = ZipFile.OpenRead(zip))
            Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains("mac-hybrid", StringComparison.Ordinal));
        MacHybridTranscoding.SetEnabled(false);
        Assert.False(MacHybridTranscoding.Enabled);
    }

    [Fact]
    public async Task Settings_ui_applies_the_local_toggle_only_when_saved()
    {
        var repository = new TikTokClientSettingsRepository(AppPaths.AppDatabaseFile);
        var model = new ProjectConcurrencySettingsViewModel(repository, null);
        model.Load();
        Assert.Equal(MacHybridTranscoding.Supported, model.ShowsMacHybrid);
        model.MacHybridEnabled = true;
        Assert.False(MacHybridTranscoding.Enabled);
        await model.SaveCommand.ExecuteAsync(null);
        model.Load();
        Assert.Equal(MacHybridTranscoding.Supported, model.MacHybridEnabled);
        model.MacHybridEnabled = false;
        await model.SaveCommand.ExecuteAsync(null);
        Assert.False(MacHybridTranscoding.Enabled);
    }

    [Fact]
    public async Task Only_the_fourth_shared_slot_can_opt_in_and_failure_retries_the_same_episode_on_vt()
    {
        if (VideoProcessingConcurrency.ManualMaximum < 4) return;
        var previous = VideoDedupEncodeGate.ReadUsage().Limit;
        var cpuLimit = VideoDedupCpuBudget.CurrentConcurrency;
        var held = new List<int>();
        using var series = VideoDedupEncodeGate.BeginSeries();
        VideoDedupEncodeGate.Configure(4);
        var preset = VideoDedupPreset.CreateDefault();
        VideoDedupClip[] clips = [new("01.mp4", new(4, 1080, 1920, false))];
        VideoDedupSlice[] slices = [new(0, 0, 4)];
        bool Eligible(bool tikTok = true, string encoder = "h264_videotoolbox") =>
            MacHybridTranscoding.ShouldUse(tikTok, encoder, preset, clips, slices);
        try
        {
            for (int i = 0; i < 4; i++)
                held.Add(await VideoDedupEncodeGate.WaitAsync(series, CancellationToken.None));
            VideoDedupCpuBudget.UseLane(3);
            Assert.False(Eligible());
            MacHybridTranscoding.SetEnabled(true);
            foreach (var lane in held)
            {
                VideoDedupCpuBudget.UseLane(lane);
                Assert.Equal(MacHybridTranscoding.Supported && lane == 3, Eligible());
            }
            Assert.False(Eligible(false));
            Assert.False(Eligible(encoder: "hevc_videotoolbox"));
            preset.BitrateMode = VideoDedupPreset.BitrateCrf;
            Assert.False(Eligible());
            preset.BitrateMode = VideoDedupPreset.BitrateVbr;
            preset.EncodingPreference = VideoDedupPreset.EncodingSoftwareOnly;
            Assert.False(Eligible());
            preset.EncodingPreference = VideoDedupPreset.EncodingHardwareFirst;
            preset.PortraitWidth = 2160;
            preset.PortraitHeight = 3840;
            Assert.False(Eligible());
            preset.PortraitWidth = 1080;
            preset.PortraitHeight = 1920;
            var project = _temp.CreateSubdirectory("project").FullName;
            File.WriteAllBytes(Path.Combine(project, "01.mp4"), [1]);
            var encoders = new List<string>();
            VideoDedupService.ProbeForTests = (_, _) => Task.FromResult(clips[0].Probe);
            VideoDedupService.EncoderForTests = "h264_videotoolbox";
            VideoDedupService.RunProcessForTests = (args, _) =>
            {
                var encoder = args[args.ToList().IndexOf("-c:v") + 1];
                encoders.Add(encoder);
                if (encoder == "libx264")
                {
                    Assert.Contains("threads=2:lookahead-threads=1", args);
                    throw new InvalidOperationException("fixture: libx264 unavailable");
                }
                File.WriteAllBytes(args[^1], [2]);
                return Task.CompletedTask;
            };
            await VideoDedupService.RunWithPresetAsync(new QueueProjectItem { ProjectDir = project, EpisodeCount = 1 },
                new TikTokAccountProfile { Id = "test" }, preset, 1, true, null, CancellationToken.None, allowMacHybrid: true);
            Assert.Equal(MacHybridTranscoding.Supported ? new[] { "libx264", "h264_videotoolbox" } : new[] { "h264_videotoolbox" }, encoders);
        }
        finally
        {
            VideoDedupService.RunProcessForTests = null;
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            foreach (var slot in held) VideoDedupEncodeGate.Release(slot);
            VideoDedupCpuBudget.UseLane(0);
            VideoDedupCpuBudget.Configure(cpuLimit, Environment.ProcessorCount);
            VideoDedupEncodeGate.Configure(previous);
        }
    }

    [MacFfmpegFact]
    public async Task Real_four_lane_batch_outputs_h264_on_both_encoders()
    {
        var saved = VideoProcessingConcurrency.LoadSettings();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        try
        {
            await VideoProcessingConcurrency.SaveSettingsAsync(new(false, 4), ct);
            MacHybridTranscoding.SetEnabled(true);
            var project = _temp.CreateSubdirectory("project").FullName;
            var first = Path.Combine(project, "01.mp4");
            await FfmpegRunner.RunAsync(FfmpegLocator.ResolveFfmpeg(), ["-loglevel", "error", "-f", "lavfi", "-i",
                "testsrc2=size=1080x1920:rate=30:duration=3", "-c:v", "libx264", "-preset", "ultrafast", first], ct);
            for (var i = 2; i <= 8; i++) File.Copy(first, Path.Combine(project, $"0{i}.mp4"));
            var logs = new ConcurrentBag<string>();
            await VideoDedupService.RunWithPresetAsync(new QueueProjectItem { ProjectDir = project, EpisodeCount = 8 },
                new TikTokAccountProfile { Id = "test" }, VideoDedupPreset.CreateDefault(), 1, true, logs.Add, ct, allowMacHybrid: true);
            Assert.Contains(logs, line => line.Contains("第 4 路使用 libx264"));
            Assert.Contains(logs, line => line.Contains("CPU 解码和滤镜 · h264_videotoolbox"));
            Assert.DoesNotContain(logs, line => line.Contains("混合软编码失败"));
            var outputs = Directory.GetFiles(project, "*.mp4");
            Assert.Equal(8, outputs.Length);
            foreach (var file in outputs)
            {
                var probe = await FfmpegRunner.RunCaptureAsync("ffprobe", ["-v", "error", "-select_streams", "v:0",
                    "-show_entries", "stream=codec_name,width,height,nb_frames", "-of", "csv=p=0", file], ct);
                Assert.Equal("h264,1080,1920,90", probe.Stdout.Trim());
            }
        }
        finally { await VideoProcessingConcurrency.SaveSettingsAsync(saved); }
    }

    private sealed class MacFfmpegFactAttribute : FactAttribute
    {
        public MacFfmpegFactAttribute()
        {
            if (!MacHybridTranscoding.Supported || Environment.GetEnvironmentVariable("RUN_MAC_HYBRID_FFMPEG_TEST") != "1")
                Skip = "Requires Apple Silicon, FFmpeg and RUN_MAC_HYBRID_FFMPEG_TEST=1";
        }
    }
}
