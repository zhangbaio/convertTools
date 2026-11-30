using FluentAssertions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Core.Tests;

[Collection("Video dedup account data root")]
public sealed class VideoDedupTests : IDisposable
{
    private readonly DirectoryInfo dataRoot = Directory.CreateTempSubdirectory("video-dedup-data-");
    private readonly string? previousDataRoot = AppPaths.DataRootOverride;

    public VideoDedupTests() => AppPaths.DataRootOverride = dataRoot.FullName;

    public void Dispose()
    {
        AppPaths.DataRootOverride = previousDataRoot;
        dataRoot.Delete(recursive: true);
    }

    private static Task RunWithTestPresetAsync(QueueProjectItem item, TikTokAccountProfile account, bool force,
        Action<string>? log, CancellationToken ct, int minimumEpisodeCount = 1) =>
        VideoDedupService.RunWithPresetAsync(item, account, account.VideoDedupPreset?.Clone(),
            minimumEpisodeCount, force, log, ct);

    [Fact]
    public void Step_order_puts_dedup_after_download_and_retires_source_deletion()
    {
        QueueStepRegistry.All.Select(step => step.Key).Should().ContainInOrder(
            QueueStepKeys.Download,
            QueueStepKeys.VideoDedup,
            QueueStepKeys.RewriteInfo);
        QueueStepRegistry.All.Select(step => step.Key).Should().NotContain(QueueStepKeys.DeleteSourceVideos);
        QueueStepRegistry.UserSelectable.Select(step => step.Key).Should().Contain(QueueStepKeys.VideoDedup);
        QueueStepRegistry.LabelOf(QueueStepKeys.VideoDedup).Should().Be("视频去重");

        var options = QueueRunOptions.FromDictionary(new Dictionary<string, object?>
        {
            ["enabled_steps"] = new List<object?> { "download", "delete_source_videos", "video_dedup" },
        });
        options.EnabledSteps.Should().Equal(QueueStepKeys.Download, QueueStepKeys.VideoDedup);
    }

    [Fact]
    public void Importer_reads_the_processor_default_preset()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "name": "默认方案",
              "encodingPreference": "HardwareFirst",
              "parallel": 2,
              "minimumDurationSeconds": null,
              "maximumDurationSeconds": null,
              "steps": [
                { "type": "fps", "fps": 30 },
                { "type": "videoEncode", "codec": "h264", "bitrateMode": "Variable", "bitrateKbps": 4200 },
                { "type": "audioEncode", "codec": "aac" }
              ]
            }
            """;

        var preset = VideoDedupPresetImporter.FromProcessorJson(json);

        preset.Name.Should().Be("默认方案");
        preset.EncodingPreference.Should().Be(VideoDedupPreset.EncodingHardwareFirst);
        preset.Parallel.Should().Be(2);
        preset.Fps.Should().Be(30);
        preset.VideoCodec.Should().Be("h264");
        preset.BitrateMode.Should().Be(VideoDedupPreset.BitrateVbr);
        preset.VideoBitrateMbps.Should().Be(4.2);
        preset.AudioCodec.Should().Be("aac");
        preset.HasDurationLimit.Should().BeFalse();
    }

    [Fact]
    public void Importer_reads_transition_candidates_quality_mode_and_enabled_effects()
    {
        const string json = """
            {
              "name": "视频号",
              "effects": {
                "basic": {
                  "gamma": { "value": 1.2, "enabled": true, "amount": 50 },
                  "tint": { "value": 30, "enabled": false, "amount": 100 }
                },
                "style": {
                  "curves": {
                    "master": [ { "x": 0, "y": 0 }, { "x": 0.5, "y": 0.6 }, { "x": 1, "y": 1 } ],
                    "enabled": true, "amount": 80
                  }
                },
                "spatial": {
                  "vignette": { "radius": 60, "feather": 40, "enabled": true, "amount": 70 },
                  "grain": { "size": 0.15, "density": 50, "enabled": true, "amount": 40 }
                }
              },
              "transitions": { "enabled": true, "candidates": [ "FadeBlack", "Zoom" ] },
              "steps": [
                { "type": "videoEncode", "codec": "h264", "bitrateMode": "Quality", "quality": 24 }
              ]
            }
            """;

        var preset = VideoDedupPresetImporter.FromProcessorJson(json);

        preset.TransitionsEnabled.Should().BeTrue();
        preset.TransitionFadeBlack.Should().BeTrue();
        preset.TransitionZoom.Should().BeTrue();
        preset.TransitionDissolve.Should().BeFalse();
        preset.BitrateMode.Should().Be(VideoDedupPreset.BitrateCrf);
        preset.Crf.Should().Be(24);
        preset.Effects.Gamma.Should().BeApproximately(20, 0.001);
        preset.Effects.Tint.Should().Be(0);
        preset.Effects.CurveAmount.Should().Be(80);
        preset.Effects.CurveMaster.Should().HaveCount(3);
        preset.Effects.VignetteAmount.Should().Be(70);
        preset.Effects.VignetteRadius.Should().Be(60);
        preset.Effects.GrainAmount.Should().Be(40);
        preset.Effects.GrainSize.Should().BeApproximately(15, 0.001);
    }

    [Fact]
    public void Single_source_drops_frames_before_speed_and_fps_without_speeding_audio_twice()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.SpeedFactor = 1.1;
        preset.FrameDropPercent = 8;
        preset.Normalize();
        var clip = new VideoDedupClip("episode-1.mp4", new VideoDedupProbe(60, 1080, 1920, true));

        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 5));

        var speed = joined.IndexOf("setpts=PTS/1.1", StringComparison.Ordinal);
        var fps = joined.IndexOf("fps=30", StringComparison.Ordinal);
        var drop = joined.IndexOf("select=", StringComparison.Ordinal);
        speed.Should().BeGreaterThan(0);
        fps.Should().BeGreaterThan(speed);
        drop.Should().BeGreaterThan(0).And.BeLessThan(speed);
        joined.Should().Contain("atempo=1.1 ");
        joined.Should().Contain("aresample=48000");
        VideoDedupPlanner.ProcessedDuration(60, preset).Should().BeApproximately(60 / 1.1, 0.0001);
    }

    [Fact]
    public void SplitMix64_keeps_first_and_last_and_matches_the_processor_drop_positions()
    {
        const ulong seed = 0xfedcba9876543210;
        const int frames = 100;
        var masks = VideoDedupPlanner.BuildFrameKeepMasks(8, seed, frames);
        var width = VideoDedupPlanner.FrameMaskWidth;
        var dropped = Enumerable.Range(0, frames)
            .Where(index => (masks[index / width] & (1u << (index % width))) == 0)
            .Select(index => index + 1);
        dropped.Should().Equal(3, 7, 13, 22, 53, 71, 81, 93, 96);
        VideoDedupPlanner.BuildFrameKeepMasks(40, seed, 1).Should().Equal(1u);
        VideoDedupPlanner.BuildFrameKeepMasks(40, seed, 2).Should().Equal(3u);
    }

    [Fact]
    public void Duration_limit_selects_cut_points_on_the_original_timeline()
    {
        var preset = LimitedPreset(35, 65);
        var inputs = new[] { 40.123, 50.567, 60.321 };
        var plan = VideoDedupPlanner.Plan(inputs, preset);
        var lengths = plan.Select(group => group.Sum(slice => slice.Length)).ToArray();

        lengths.Should().OnlyContain(length => length >= 35 && length <= 65);
        lengths.Sum().Should().BeApproximately(inputs.Sum(), 0.001);
        lengths.Take(lengths.Length - 1).Should().OnlyContain(length => Math.Abs(length - Math.Round(length)) < 0.001);
        plan.SelectMany(group => group).Select(slice => slice.ClipIndex).Should().BeInAscendingOrder();

        preset.SpeedFactor = 1.3;
        preset.FrameDropPercent = 8;
        VideoDedupPlanner.Plan(inputs, preset).Should().BeEquivalentTo(plan, options => options.WithStrictOrdering());
    }

    [Fact]
    public void Long_episode_is_split_before_each_result_is_trimmed()
    {
        var preset = LimitedPreset(110, 110);
        preset.TrimStartSeconds = preset.TrimEndSeconds = 2;
        var split = VideoDedupPlanner.Plan([224.321], preset);
        split.Should().HaveCount(2);
        split[0][0].Should().Be(new VideoDedupSlice(0, 2, 108));
        split[1][0].Should().Be(new VideoDedupSlice(0, 112, 222.321));

        var clip = new VideoDedupClip("long.mp4", new VideoDedupProbe(224.321, 1080, 1920, true));
        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], split[1], "out.mp4", "libx264", seed: 1));
        joined.Should().Contain("-ss 112 -t 111.321 -i long.mp4");
        joined.Should().Contain("trim=start=0:end=110.321");
        joined.Should().Contain("atrim=start=0:end=110.321");
    }

    [Fact]
    public void Two_slices_of_one_file_open_separate_inputs_when_only_the_later_one_seeks()
    {
        var preset = VideoDedupPreset.CreateDefault().NormalizedCopy();
        var clip = new VideoDedupClip("long.mp4", new VideoDedupProbe(200, 1080, 1920, true));
        VideoDedupSlice[] slices = [new(0, 0, 50), new(0, 130, 180)];

        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], slices, "out.mp4", "libx264", seed: 1));

        joined.Should().MatchRegex(@"-i long\.mp4 -threads:v \d+ -ss 130 -t 51 -i long\.mp4");
        joined.Should().Contain("[0:v]");
        joined.Should().Contain("[1:v]");
        joined.Should().NotContain("trim=start=130");
    }

    [Fact]
    public void An_input_shorter_than_the_requested_minimum_is_kept()
    {
        var preset = LimitedPreset(60, 130);
        preset.TrimStartSeconds = preset.TrimEndSeconds = 2;
        var tail = VideoDedupPlanner.Plan([49.9], preset);
        tail.Should().ContainSingle();
        tail[0].Should().ContainSingle().Which.Should().Be(new VideoDedupSlice(0, 2, 47.9));
    }

    [Fact]
    public void Duration_limit_trims_a_fitting_episode_after_it_is_arranged()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.MinimumDurationSeconds = 60;
        preset.MaximumDurationSeconds = 130;
        preset.TrimStartSeconds = 2;
        preset.TrimEndSeconds = 2;
        preset.Normalize();

        var groups = VideoDedupPlanner.Plan([80], preset);

        groups.Should().HaveCount(1);
        groups[0][0].StartSeconds.Should().Be(2);
        groups[0][0].EndSeconds.Should().Be(78);
    }

    [Fact]
    public void Partial_duration_limit_does_not_merge_episodes_and_cannot_be_saved()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.MinimumDurationSeconds = 60;
        preset.Normalize();

        preset.HasDurationLimit.Should().BeFalse();
        preset.DurationRangeError().Should().Contain("同时填写");
        VideoDedupPlanner.Plan([20, 20, 20], preset).Should().HaveCount(3);

        preset.MaximumDurationSeconds = 40;
        preset.Normalize();
        preset.DurationRangeError().Should().Contain("不能大于");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dedup_uses_a_copied_plan_after_timestamps_change_and_replans_after_bytes_change(bool uploadStaging)
    {
        var root = Directory.CreateTempSubdirectory("video-dedup-reference-");
        var source = root.CreateSubdirectory("input");
        var output = root.CreateSubdirectory("output");
        var jobs = source.CreateSubdirectory(Path.Combine(".sdp", "jobs"));
        var first = Path.Combine(source.FullName, "1.mp4");
        var second = Path.Combine(source.FullName, "2.mp4");
        try
        {
            await File.WriteAllBytesAsync(first, [1]);
            await File.WriteAllBytesAsync(second, [2]);
            var manifest = new
            {
                items = new[] { first, second }.Select(path => new
                {
                    relativePath = Path.GetFileName(path),
                    size = new FileInfo(path).Length,
                    lastWriteTimeUtc = File.GetLastWriteTimeUtc(path),
                    durationMs = 30_000,
                    fingerprint = VideoDedupProcessorPlan.QuickFingerprint(path),
                }).ToArray(),
            };
            await File.WriteAllTextAsync(Path.Combine(source.FullName, ".sdp", "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(manifest));
            File.SetLastWriteTimeUtc(first, manifest.items[0].lastWriteTimeUtc.AddSeconds(30));
            File.SetLastWriteTimeUtc(second, manifest.items[1].lastWriteTimeUtc.AddSeconds(45));
            const string job = """
                {
                  "schemaVersion": 1, "status": "Completed",
                  "presetSnapshot": {
                    "minimumDurationSeconds": 20, "maximumDurationSeconds": 60,
                    "transitions": { "enabled": true, "candidates": ["Push"] },
                    "steps": [
                      { "type": "trim", "trimStartMs": 2000 },
                      { "type": "frameDrop", "frameDropPercent": 8 }
                    ]
                  },
                  "items": [{
                    "planSnapshot": {
                      "planVersion": 6,
                      "estimatedOutputDuration": "00:00:57.600",
                      "inputs": [
                        { "sourceRelativePath": "1.mp4", "start": "00:00:02", "duration": "00:00:28" },
                        { "sourceRelativePath": "2.mp4", "start": "00:00:00", "duration": "00:00:30" }
                      ],
                      "frameDrop": { "seed": 18446744073709551600 },
                      "timeline": { "sourceDuration": "00:01:00", "transitions": { "seams": [
                        { "leftIndex": 0, "rightIndex": 1, "kind": "Push", "direction": "Down", "overlap": "00:00:00.400" }
                      ] } }
                    }
                  }]
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(jobs.FullName, "job-1.json"), job);
            using var document = System.Text.Json.JsonDocument.Parse(job);
            var preset = VideoDedupPresetImporter.FromProcessorJson(
                document.RootElement.GetProperty("presetSnapshot").GetRawText());
            VideoDedupService.ProbeForTests = (_, _) =>
                Task.FromResult(new VideoDedupProbe(30, 1036, 1804, true));
            VideoDedupService.EncoderForTests = "h264_amf";
            string? arguments = null;
            VideoDedupService.RunProcessForTests = (args, _) =>
            {
                arguments = string.Join(' ', args);
                File.WriteAllBytes(args[^1], [8]);
                return Task.CompletedTask;
            };

            var logs = new List<string>();
            var item = new QueueProjectItem { ProjectDir = source.FullName, NewTitle = "新剧名", EpisodeCount = 2 };
            async Task<IReadOnlyList<string>> Run()
            {
                if (!uploadStaging)
                    return await VideoDedupService.RunDirectSeriesAsync(
                        output.FullName, [first, second], "a", preset, _ => { }, logs.Add, CancellationToken.None);

                await VideoDedupService.RunWithPresetAsync(item, new TikTokAccountProfile { Name = "a" }, preset,
                    1, true, logs.Add, CancellationToken.None, stageForTikTok: true);
                return ProjectVideoResolver.ResolveStagedUploadVideos(source.FullName);
            }

            (await Run()).Should().ContainSingle();
            arguments.Should().Contain("-ss 2 -t 29").And.Contain("transition=slidedown:duration=0.4:offset=27.6");
            arguments.Should().Contain("trim=end_frame=1728").And.Contain("atrim=end_sample=2764800");
            if (uploadStaging)
            {
                var workflow = ProjectWorkspaceService.ResolveWorkflowProjectDir(source.FullName);
                File.Exists(Path.Combine(workflow, "dedup-plan", "reference", "manifest.json")).Should().BeTrue();
                Directory.Exists(Path.Combine(source.FullName, ".sdp")).Should().BeFalse();
            }

            preset.VideoBitrateMbps = 4;
            logs.Clear();
            (await Run()).Should().ContainSingle();
            logs.Should().NotContain(line => line.Contains("SDP", StringComparison.OrdinalIgnoreCase));
            arguments.Should().Contain("-b:v 4000k").And.NotContain("atrim=end_sample=");

            preset.VideoBitrateMbps = 2;
            await File.WriteAllBytesAsync(first, [3]);
            logs.Clear();
            (await Run()).Should().ContainSingle();
            logs.Should().NotContain(line => line.Contains("SDPwh", StringComparison.Ordinal));
            arguments.Should().Contain("-ss 2").And.NotContain("atrim=end_sample=");
        }
        finally
        {
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TikTok_dedup_publishes_one_complete_batch_and_keeps_originals_on_failure_and_rename()
    {
        var root = Directory.CreateTempSubdirectory("video-dedup-upload-batch-");
        var source = root.CreateSubdirectory("原剧名");
        var item = new QueueProjectItem { ProjectDir = source.FullName, OriginalTitle = "原剧名", EpisodeCount = 3 };
        var account = new TikTokAccountProfile { Name = "a" };
        var preset = LimitedPreset(28, 30);
        var failEpisode = 2;
        var encoded = 0;
        var previousConcurrency = VideoDedupCpuBudget.ConcurrencyForTests;
        try
        {
            for (var index = 1; index <= 3; index++)
                await File.WriteAllBytesAsync(Path.Combine(source.FullName, $"{index}.mp4"), [(byte)index]);
            var downloadState = Path.Combine(source.FullName, ".weixin-channel-download-state.json");
            const string downloadJson = """{"ok":true,"video_count":3}""";
            await File.WriteAllTextAsync(downloadState, downloadJson);
            VideoDedupCpuBudget.ConcurrencyForTests = 1;
            VideoDedupService.ProbeForTests = (_, _) =>
                Task.FromResult(new VideoDedupProbe(20, 1080, 1920, true));
            VideoDedupService.EncoderForTests = "libx264";
            VideoDedupService.RunProcessForTests = (args, _) =>
            {
                Interlocked.Increment(ref encoded);
                if (TikTokUploadStagingService.ResolveEpisode(args[^1]) == failEpisode)
                    throw new InvalidOperationException("测试转码失败");
                File.WriteAllBytes(args[^1], [9, 8]);
                return Task.CompletedTask;
            };
            Task Run(bool force) => VideoDedupService.RunWithPresetAsync(item, account, preset, 1, force, null,
                CancellationToken.None, stageForTikTok: true);

            await ((Func<Task>)(() => Run(false))).Should().ThrowAsync<InvalidOperationException>();
            encoded.Should().Be(2);
            ProjectVideoResolver.ResolveStagedUploadVideos(source.FullName).Should().BeEmpty();
            var planRoot = Path.Combine(ProjectWorkspaceService.ResolveWorkflowProjectDir(source.FullName), "dedup-plan");
            File.Exists(Path.Combine(planRoot, "dedup-resume.json")).Should().BeTrue();
            failEpisode = 0;
            await Run(false);
            encoded.Should().Be(3);
            File.Exists(Path.Combine(planRoot, "plan.json")).Should().BeTrue();
            File.Exists(Path.Combine(planRoot, "dedup-resume.json")).Should().BeFalse();
            item.EpisodeCount.Should().Be(2);
            item.SourceEpisodeCount.Should().Be(3);
            (await File.ReadAllTextAsync(downloadState)).Should().Be(downloadJson);
            Directory.Exists(Path.Combine(source.FullName, "source-originals")).Should().BeFalse();
            ProjectVideoResolver.ResolveSourceVideos(source.FullName).Should().HaveCount(3);
            for (var index = 1; index <= 3; index++)
                (await File.ReadAllBytesAsync(Path.Combine(source.FullName, $"{index}.mp4"))).Should().Equal([(byte)index]);
            var previous = ProjectVideoResolver.ResolveStagedUploadVideos(source.FullName);
            previous.Should().HaveCount(2);
            ProjectVideoResolver.ResolveMaterialVideos(source.FullName).Should().Equal(previous);
            TikTokMaterialValidationService.CountActualUploadVideos(source.FullName).Should().Be(2);
            TikTokUploadEpisodeConsistencyService.ValidateBeforeUpload(item).Ok.Should().BeTrue();
            WorkspaceProjectScanner.BuildProject(source.FullName).EpisodeCount.Should().Be(2);

            await Run(false);
            encoded.Should().Be(3);
            failEpisode = 1;
            await ((Func<Task>)(() => Run(true))).Should().ThrowAsync<InvalidOperationException>();
            ProjectVideoResolver.ResolveStagedUploadVideos(source.FullName).Should().Equal(previous);
            previous.Should().OnlyContain(path => File.Exists(path) && new FileInfo(path).Length == 2);

            var moved = ProjectWorkspaceService.SyncWorkflowProjectDirName(source.FullName, "改写后的剧名");
            var payload = TikTokUploadStagingService.BuildPayload(source.FullName, "改写后的剧名", "原剧名",
                rebuildStaging: true, repairSmallVideos: false, log: null);
            payload.UploadPaths.Select(Path.GetFileName).Should().Equal("改写后的剧名-第1集.mp4", "改写后的剧名-第2集.mp4");
            payload.UploadPaths.Should().OnlyContain(path => path.StartsWith(moved, StringComparison.OrdinalIgnoreCase));
            payload.SourcePaths.Should().Equal(payload.UploadPaths);

            File.Delete(payload.UploadPaths[0]);
            TikTokUploadEpisodeConsistencyService.ValidateBeforeUpload(item).Ok.Should().BeFalse();
            ProjectVideoResolver.ResolveUploadVideos(source.FullName, allowStagedFallback: true).Should().BeEmpty();
        }
        finally
        {
            VideoDedupCpuBudget.ConcurrencyForTests = previousConcurrency;
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TikTok_dedup_starts_episodes_in_order_with_two_parallel_encodes()
    {
        if (Environment.ProcessorCount < 2)
            return;

        var root = Directory.CreateTempSubdirectory("video-dedup-start-order-");
        var source = root.CreateSubdirectory("原剧名");
        var previousConcurrency = VideoDedupCpuBudget.ConcurrencyForTests;
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var finishes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            for (var index = 1; index <= 3; index++)
                await File.WriteAllBytesAsync(Path.Combine(source.FullName, $"{index}.mp4"), [(byte)index]);

            VideoDedupCpuBudget.ConcurrencyForTests = 2;
            VideoDedupService.ProbeForTests = (_, _) =>
                Task.FromResult(new VideoDedupProbe(8, 1080, 1920, true));
            VideoDedupService.EncoderForTests = "libx264";
            VideoDedupService.RunProcessForTests = async (args, token) =>
            {
                var episode = TikTokUploadStagingService.ResolveEpisode(args[^1]);
                starts.Enqueue(episode);
                if (episode == 1)
                    await releaseFirst.Task.WaitAsync(token);
                File.WriteAllBytes(args[^1], [(byte)episode]);
                finishes.Enqueue(episode);
                if (episode == 3)
                    thirdStarted.TrySetResult();
            };

            var item = new QueueProjectItem { ProjectDir = source.FullName, OriginalTitle = "原剧名", EpisodeCount = 3 };
            var run = VideoDedupService.RunWithPresetAsync(item, new TikTokAccountProfile { Name = "a" },
                VideoDedupPreset.CreateDefault(), 1, false, null, timeout.Token, stageForTikTok: true);
            try
            {
                await thirdStarted.Task.WaitAsync(timeout.Token);
                starts.Should().Equal(1, 2, 3);
                finishes.Should().Equal(2, 3);
            }
            finally
            {
                releaseFirst.TrySetResult();
                await run;
            }
            finishes.Should().Equal(2, 3, 1);
            ProjectVideoResolver.ResolveStagedUploadVideos(source.FullName).Should().HaveCount(3);
        }
        finally
        {
            VideoDedupCpuBudget.ConcurrencyForTests = previousConcurrency;
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Multi_slice_timeline_transitions_before_speed_and_random_frame_drop()
    {
        var preset = LimitedPreset(60, 130);
        preset.TransitionsEnabled = preset.TransitionDissolve = true;
        preset.SpeedFactor = 1.1;
        preset.FrameDropPercent = 8;
        VideoDedupClip[] clips =
        [
            new("a.mp4", new VideoDedupProbe(60, 1080, 1880, true)),
            new("b.mp4", new VideoDedupProbe(1, 1080, 1880, true)),
        ];
        VideoDedupSlice[] slices = [new(0, 0, 60), new(1, 0, 1)];
        var args = VideoDedupPlanner.BuildArguments(preset, clips, slices, "out.mp4", "h264_amf", seed: 1);
        var graph = args.SkipWhile(arg => arg != "-filter_complex").Skip(1).First();

        graph.Should().Contain("xfade=transition=fade:duration=0.3333:offset=59.6667");
        graph.Should().Contain("[ajoin]atempo=1.1[aout]");
        graph.Should().Contain("setpts=PTS/1.1,fps=30,tpad=").And.Contain("select='gt(bitand(");
        graph.Split("select=").Should().HaveCount(2);
        VideoDedupPlanner.PredictedOutputSeconds(slices, preset, seed: 1)
            .Should().BeApproximately((61 - 1d / 3) / 1.1, 0.001);
    }

    private static VideoDedupPreset LimitedPreset(double minimum, double maximum)
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.MinimumDurationSeconds = minimum;
        preset.MaximumDurationSeconds = maximum;
        preset.Normalize();
        return preset;
    }

    [Fact]
    public void Default_encode_arguments_use_h264_vbr_and_aac()
    {
        var preset = VideoDedupPreset.CreateDefault().NormalizedCopy();
        var clip = new VideoDedupClip(
            "episode-1.mp4",
            new VideoDedupProbe(12, 1080, 1920, true));

        var args = VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 3);
        var joined = string.Join(" ", args);

        joined.Should().Contain("-c:v libx264");
        joined.Should().Contain("-b:v 2000k");
        joined.Should().Contain("-r 30");
        joined.Should().Contain("-c:a aac");
        joined.Should().Contain("-b:a 128k");
        joined.Should().Contain("-profile:v main");
        joined.Should().Contain("setparams=range=tv:color_primaries=bt709");
        joined.Should().Contain("aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo");
        joined.Should().NotContain("scale=");
        args[^1].Should().Be("out.mp4");
    }

    [Fact]
    public void Empty_audio_bitrate_uses_128_kbps()
    {
        var preset = VideoDedupPreset.CreateDefault().NormalizedCopy();
        var clip = new VideoDedupClip(
            "episode-1.mp4",
            new VideoDedupProbe(12, 1080, 1920, true, 192));

        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 3));
        joined.Should().Contain("-b:a 128k");

        preset.AudioBitrateKbps = 160;
        var configured = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 3));
        configured.Should().Contain("-b:a 160k");
        configured.Should().NotContain("-b:a 128k");
    }

    [Fact]
    public void Landscape_source_swaps_the_single_resolution()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.PortraitWidth = 720;
        preset.PortraitHeight = 1280;
        preset.LandscapeWidth = 640;
        preset.LandscapeHeight = 360;
        preset.CropTopPercent = 2;
        preset.CropBottomPercent = 6;
        preset.Normalize();

        preset.CropTopPercent.Should().Be(6);
        preset.CropBottomPercent.Should().Be(6);
        preset.LandscapeWidth.Should().Be(1280);
        preset.LandscapeHeight.Should().Be(720);

        preset.PortraitWidth = 1080;
        preset.PortraitHeight = 1920;
        var clip = new VideoDedupClip("wide.mp4", new VideoDedupProbe(12, 1920, 1080, true));
        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1));
        joined.Should().Contain("scale=1920:1080:flags=bicubic");
        joined.Should().NotContain("force_original_aspect_ratio");
    }

    [Fact]
    public void Crop_below_1080_keeps_the_cropped_size()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.PortraitWidth = 0;
        preset.PortraitHeight = 0;
        preset.CropTopPercent = 3;
        preset.CropBottomPercent = 3;
        preset.CropLeftPercent = 3;
        preset.CropRightPercent = 3;
        preset.Normalize();

        var frame = VideoDedupPlanner.ResolveUploadFrame(1080, 1920, preset);
        frame.Width.Should().Be(1014);
        frame.Height.Should().Be(1804);
        frame.Scaled.Should().BeFalse();

        var clip = new VideoDedupClip("tall.mp4", new VideoDedupProbe(42, 1080, 1920, true));
        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1));
        joined.Should().NotContain("scale=");
        joined.Should().Contain("crop=trunc(iw*");
    }

    [Theory]
    [InlineData("4:3", 1382, 1844)]
    public void Single_episode_scales_after_crop_and_normalizes_sample_aspect_ratio(
        string sourceRatio, int outputWidth, int outputHeight)
    {
        var preset = new VideoDedupPreset
        {
            PortraitWidth = 0, PortraitHeight = 0,
            CropTopPercent = 2, CropBottomPercent = 2, CropLeftPercent = 2, CropRightPercent = 2,
        };
        var format = new VideoDedupSourceFormat(
            "h264", "High", "yuv420p", sourceRatio, "tv", "bt709", "bt709", "bt709",
            "progressive", "25/1", false, 1, 1);
        var clip = new VideoDedupClip("tall.mp4", new VideoDedupProbe(42, 1080, 1922, true, Format: format));

        var args = VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1);

        string.Join(" ", args).Should().Contain($"scale={outputWidth}:{outputHeight}:flags=bicubic,setsar=1");
    }

    [Fact]
    public void Anamorphic_sd_keeps_its_display_shape_at_source_height()
    {
        var format = new VideoDedupSourceFormat(
            "h264", "High", "yuv420p", "16:15", "tv", "bt709", "bt709", "bt709",
            "progressive", "25/1", false, 1, 1);
        var source = new VideoDedupProbe(42, 720, 576, true, Format: format);
        var preset = new VideoDedupPreset { PortraitWidth = 0, PortraitHeight = 0 };

        VideoDedupPlanner.ResolveUploadFrame(source, preset)
            .Should().Be(new VideoDedupPlanner.UploadFrame(768, 576, true));
    }

    [Fact]
    public void Mixed_frame_sizes_in_one_episode_scale_to_one_upload_frame()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.PortraitWidth = 0;
        preset.PortraitHeight = 0;
        preset.CropTopPercent = 3;
        preset.CropBottomPercent = 3;
        preset.CropLeftPercent = 3;
        preset.CropRightPercent = 3;
        preset.TransitionsEnabled = true;
        preset.TransitionDissolve = true;
        preset.Normalize();

        var small = new VideoDedupClip("small.mp4", new VideoDedupProbe(12, 720, 1282, true));
        var tall = new VideoDedupClip("tall.mp4", new VideoDedupProbe(12, 1080, 1922, true));
        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [small, tall], "out.mp4", "libx264", seed: 1));
        joined.Split("scale=1080:1920:").Length.Should().Be(3);
        joined.Should().NotContain("scale=1080:1922:");
        joined.Should().Contain("xfade=");

        preset.TransitionsEnabled = false;
        var concat = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [small, tall], "out.mp4", "libx264", seed: 1));
        concat.Split("scale=1080:1920:").Length.Should().Be(3);
        concat.Should().Contain("concat=n=2");
        concat.Should().NotContain("xfade=");

        var uniform = string.Join(" ", VideoDedupPlanner.BuildArguments(
            preset,
            [
                new VideoDedupClip("a.mp4", new VideoDedupProbe(12, 1080, 1922, true)),
                new VideoDedupClip("b.mp4", new VideoDedupProbe(12, 1080, 1922, true)),
            ],
            "out.mp4",
            "libx264",
            seed: 1));
        uniform.Should().NotContain("scale=");

        var wide = string.Join(" ", VideoDedupPlanner.BuildArguments(
            preset,
            [
                new VideoDedupClip("wide-small.mp4", new VideoDedupProbe(12, 1280, 720, true)),
                new VideoDedupClip("wide.mp4", new VideoDedupProbe(12, 1922, 1080, true)),
            ],
            "out.mp4",
            "libx264",
            seed: 1));
        wide.Split("scale=1920:1080:").Length.Should().Be(3);
        wide.Should().NotContain("scale=1922:1080:");

        VideoDedupClip[] clips =
        [
            new("p1.mp4", new VideoDedupProbe(12, 720, 1282, true)),
            new("p2.mp4", new VideoDedupProbe(12, 720, 1282, true)),
            new("wide.mp4", new VideoDedupProbe(12, 1922, 1080, true)),
        ];
        VideoDedupPlanner.SharedEpisodeFrame(
            clips,
            [new VideoDedupSlice(0, 0, 12), new VideoDedupSlice(1, 0, 12), new VideoDedupSlice(2, 0, 12)],
            preset).Should().Be(new VideoDedupPlanner.UploadFrame(1080, 1920, true));
        VideoDedupPlanner.SharedEpisodeFrame(
            clips,
            [new VideoDedupSlice(2, 0, 12), new VideoDedupSlice(0, 0, 12)],
            preset).Should().Be(new VideoDedupPlanner.UploadFrame(1920, 1080, true));
    }

    [Theory]
    [InlineData(false, "concat=n=2")]
    [InlineData(true, "xfade=")]
    public void Multi_slice_output_normalizes_sample_aspect_ratio_after_scaling(bool transitions, string joinFilter)
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.PortraitWidth = 1080;
        preset.PortraitHeight = 1920;
        preset.CropTopPercent = preset.CropBottomPercent = 2;
        preset.CropLeftPercent = preset.CropRightPercent = 2;
        preset.TransitionsEnabled = transitions;
        preset.TransitionDissolve = true;
        preset.Normalize();

        VideoDedupClip[] clips =
        [
            new("episode-4.mp4", new VideoDedupProbe(12, 1080, 1922, true)),
            new("episode-5.mp4", new VideoDedupProbe(12, 1080, 1920, true)),
        ];
        var args = VideoDedupPlanner.BuildArguments(preset, clips, "out.mp4", "libx264", seed: 1);
        var graph = args.SkipWhile(arg => arg != "-filter_complex").Skip(1).First();

        graph.Should().Contain(joinFilter);
        graph.Split("scale=1080:1920:flags=bicubic,setsar=1,").Should().HaveCount(3);
    }

    [Fact]
    public void Source_below_1080_keeps_its_size_without_a_scale_step()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.PortraitWidth = 0;
        preset.PortraitHeight = 0;
        preset.Normalize();

        var portrait = VideoDedupPlanner.ResolveUploadFrame(720, 1280, preset);
        portrait.Width.Should().Be(720);
        portrait.Height.Should().Be(1280);

        var landscape = VideoDedupPlanner.ResolveUploadFrame(1280, 720, preset);
        landscape.Width.Should().Be(1280);
        landscape.Height.Should().Be(720);

        var smallTarget = VideoDedupPreset.CreateDefault();
        smallTarget.PortraitWidth = 720;
        smallTarget.PortraitHeight = 1280;
        smallTarget.Normalize();
        var raised = VideoDedupPlanner.ResolveUploadFrame(1080, 1920, smallTarget);
        raised.Width.Should().Be(1080);
        raised.Height.Should().Be(1920);
        raised.Scaled.Should().BeFalse();
    }

    [Fact]
    public void Original_resolution_keeps_a_cropped_frame_that_stays_at_least_1080()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.PortraitWidth = 0;
        preset.PortraitHeight = 0;
        preset.CropTopPercent = 4;
        preset.Normalize();

        preset.KeepsOriginalResolution.Should().BeTrue();
        preset.LandscapeWidth.Should().Be(0);
        preset.LandscapeHeight.Should().Be(0);

        var clip = new VideoDedupClip("wide.mp4", new VideoDedupProbe(12, 2560, 1440, true));
        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1));
        joined.Should().NotContain("scale=");
        joined.Should().Contain("crop=trunc(iw*");
        joined.Should().Contain("setparams=range=tv");
        joined.Should().Contain("fps=30");
    }

    [Fact]
    public void Encoder_arguments_fit_each_vendor_and_rate_mode()
    {
        var clip = new VideoDedupClip("episode-1.mp4", new VideoDedupProbe(12, 1080, 1920, true));
        string Build(VideoDedupPreset preset, string encoder) =>
            string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", encoder, seed: 1));

        var vbr = VideoDedupPreset.CreateDefault().NormalizedCopy();
        vbr.VideoBitrateMbps = 2;
        Build(vbr, "libx264").Should().Contain("-b:v 2000k -maxrate 2900k -bufsize 4000k");
        Build(vbr, "libx265").Should().Contain("-bufsize 4000k").And.Contain("-tag:v hvc1");
        Build(vbr, "hevc_amf").Should().Contain("-tag:v hvc1");
        Build(vbr, "hevc_nvenc").Should().Contain("-tag:v hvc1");
        Build(vbr, "h264_amf").Should().NotContain("-tag:v");
        Build(vbr, "h264_qsv").Should().Contain("-pix_fmt nv12").And.NotContain("-pix_fmt yuv420p");
        Build(vbr, "h264_amf").Should().Contain("-pix_fmt yuv420p");

        var crf = VideoDedupPreset.CreateDefault();
        crf.BitrateMode = VideoDedupPreset.BitrateCrf;
        crf.Crf = 23;
        crf.Normalize();
        Build(crf, "h264_amf").Should().Contain("-rc cqp -qp_i 25 -qp_p 27 -qp_b 27");
        Build(crf, "libx264").Should().Contain("-crf 23");
        Build(crf, "h264_nvenc").Should().Contain("-cq 23");
        Build(crf, "h264_qsv").Should().Contain("-global_quality 23");
    }

    [Fact]
    public void Encoder_probe_uses_the_real_encoder_arguments()
    {
        var preset = VideoDedupPreset.CreateDefault().NormalizedCopy();
        var probe = string.Join(" ", VideoDedupPlanner.BuildProbeArguments(preset, "h264_nvenc"));
        probe.Should().Contain("testsrc=size=1080x1920");
        probe.Should().Contain("-c:v h264_nvenc");
        probe.Should().Contain("-b_ref_mode middle");
        probe.Should().Contain("-profile:v main");
        probe.Should().NotContain("-c:a");
        probe.Should().EndWith("-f null -");
    }

    [Fact]
    public void Hardware_arguments_follow_the_vendor_encoder()
    {
        var preset = VideoDedupPreset.CreateDefault().NormalizedCopy();
        var clip = new VideoDedupClip("episode-1.mp4", new VideoDedupProbe(12, 1080, 1920, true));

        var nvenc = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "h264_nvenc", seed: 1));
        nvenc.Should().Contain("-c:v h264_nvenc");
        nvenc.Should().Contain("-preset p2");
        nvenc.Should().Contain("-rc-lookahead 0");
        nvenc.Should().Contain("-gpu any");
        nvenc.Should().Contain("-rc vbr");
        nvenc.Should().Contain("-profile:v main");

        var amf = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "h264_amf", seed: 1));
        amf.Should().Contain("-c:v h264_amf");
        amf.Should().Contain("-usage transcoding");
        amf.Should().Contain("-quality speed");
        amf.Should().Contain("-rc vbr_peak");
        amf.Should().NotContain("-preset");

        var qsv = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "h264_qsv", seed: 1));
        qsv.Should().Contain("-c:v h264_qsv");
        qsv.Should().Contain("-preset veryfast");
        qsv.Should().Contain("-b:v 2000k");
        qsv.Should().NotContain("-gpu");
    }

    [Fact]
    public async Task Auto_encoder_uses_the_first_card_that_can_encode()
    {
        VideoDedupService.EncoderWorksForTests = (encoder, _) =>
            Task.FromResult(encoder is "h264_amf");
        try
        {
            var choice = await VideoDedupService.ResolveEncoderForTests(
                VideoDedupPreset.CreateDefault(),
                CancellationToken.None);

            choice.Encoder.Should().Be("h264_amf");
            choice.Device.Should().Be("AMD");
        }
        finally
        {
            VideoDedupService.EncoderWorksForTests = null;
        }
    }

    [Fact]
    public async Task Auto_encoder_uses_cpu_when_no_graphics_card_can_encode()
    {
        VideoDedupService.EncoderWorksForTests = (_, _) => Task.FromResult(false);
        try
        {
            var choice = await VideoDedupService.ResolveEncoderForTests(
                VideoDedupPreset.CreateDefault(),
                CancellationToken.None);

            choice.Encoder.Should().Be("libx264");
            choice.Device.Should().Be("CPU");
            choice.Note.Should().Contain("NVIDIA").And.Contain("AMD");
        }
        finally
        {
            VideoDedupService.EncoderWorksForTests = null;
        }
    }

    [Fact]
    public void Saved_hardware_only_preference_becomes_automatic()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.EncodingPreference = "HardwareOnly";
        preset.Normalize();

        preset.EncodingPreference.Should().Be(VideoDedupPreset.EncodingHardwareFirst);
    }

    [Fact]
    public async Task Explicit_nvidia_fails_when_that_card_cannot_encode()
    {
        VideoDedupService.EncoderWorksForTests = (encoder, _) =>
            Task.FromResult(encoder is "h264_amf");
        try
        {
            var preset = VideoDedupPreset.CreateDefault();
            preset.EncodingPreference = VideoDedupPreset.EncodingNvenc;
            var act = () => VideoDedupService.ResolveEncoderForTests(preset, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*NVIDIA*");
        }
        finally
        {
            VideoDedupService.EncoderWorksForTests = null;
        }
    }

    [Fact]
    public async Task Run_replaces_visible_videos_and_keeps_originals()
    {
        var root = Path.Combine(Path.GetTempPath(), "video-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "01.mp4");
        await File.WriteAllBytesAsync(source, [1, 2, 3, 4]);
        var staging = Path.Combine(
            ProjectWorkspaceService.ResolveWorkflowProjectDir(root),
            TikTokUploadStagingService.StagingDirName);
        Directory.CreateDirectory(staging);
        await File.WriteAllBytesAsync(Path.Combine(staging, "old-第1集.mp4"), [7]);
        VideoDedupService.ProbeForTests = (_, _) =>
            Task.FromResult(new VideoDedupProbe(8, 720, 1280, true));
        VideoDedupService.EncoderForTests = "libx264";
        VideoDedupService.RunProcessForTests = (args, _) =>
        {
            File.WriteAllBytes(args[^1], [9, 9, 9, 9, 9]);
            return Task.CompletedTask;
        };
        try
        {
            var item = new QueueProjectItem { ProjectDir = root, EpisodeCount = 1 };
            var account = new TikTokAccountProfile { Id = "a1", Name = "账号1" };
            var logs = new List<string>();

            await RunWithTestPresetAsync(item, account, force: false, logs.Add, CancellationToken.None);

            item.EpisodeCount.Should().Be(1);
            (await File.ReadAllBytesAsync(source)).Should().Equal([9, 9, 9, 9, 9]);
            var archived = Path.Combine(root, "source-originals", "01.mp4");
            (await File.ReadAllBytesAsync(archived)).Should().Equal([1, 2, 3, 4]);
            logs.Should().Contain(line => line.Contains("使用内置默认方案", StringComparison.Ordinal));
            logs.Should().Contain(line => line.Contains("去重操作：上裁边 0%，下裁边 0%，左裁边 0%，右裁边 0%", StringComparison.Ordinal) && line.Contains("编码器自动选择", StringComparison.Ordinal) && line.Contains("H.264", StringComparison.Ordinal) && line.Contains("VBR 2 Mbps", StringComparison.Ordinal));
            logs.Should().Contain(line => line.Contains("第 1/1 集去重准备：01.mp4（8 秒，720x1280） → 01.mp4，成片 720×1280。", StringComparison.Ordinal));
            logs.Should().NotContain(line => line.Contains("集去重准备", StringComparison.Ordinal) && line.Contains("裁边", StringComparison.Ordinal));
            logs.Count(line => line.Contains("去重操作：", StringComparison.Ordinal)).Should().Be(1);
            logs.Single(line => line.Contains("第 1/1 集去重完成", StringComparison.Ordinal))
                .Should().Contain("转码耗时").And.NotContain("含排队");
            logs.Should().Contain(line => line.Contains("已清除旧的上传副本", StringComparison.Ordinal));
            Directory.Exists(staging).Should().BeFalse();

            Directory.CreateDirectory(staging);
            await File.WriteAllBytesAsync(Path.Combine(staging, "kept-第1集.mp4"), [6]);
            logs.Clear();
            await RunWithTestPresetAsync(item, account, force: false, logs.Add, CancellationToken.None);
            logs.Should().Contain(line => line.StartsWith("跳过", StringComparison.Ordinal));
            File.Exists(Path.Combine(staging, "kept-第1集.mp4")).Should().BeTrue();
        }
        finally
        {
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Duration_merge_replaces_visible_files_and_updates_episode_count()
    {
        var root = Path.Combine(Path.GetTempPath(), "video-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "a.mp4"), [1, 1]);
        await File.WriteAllBytesAsync(Path.Combine(root, "b.mp4"), [2, 2, 2]);
        await File.WriteAllTextAsync(
            Path.Combine(root, ".weixin-channel-download-state.json"),
            """{"video_count":2}""");
        VideoDedupService.ProbeForTests = (_, _) =>
            Task.FromResult(new VideoDedupProbe(15, 1080, 1920, true));
        VideoDedupService.EncoderForTests = "libx264";
        VideoDedupService.RunProcessForTests = (args, _) =>
        {
            File.WriteAllBytes(args[^1], [8, 8, 8]);
            return Task.CompletedTask;
        };
        try
        {
            var preset = VideoDedupPreset.CreateDefault();
            preset.MinimumDurationSeconds = 20;
            preset.MaximumDurationSeconds = 40;
            var item = new QueueProjectItem { ProjectDir = root, EpisodeCount = 2, SourceEpisodeCount = 2 };
            var account = new TikTokAccountProfile { Id = "a1", Name = "账号1", VideoDedupPreset = preset };
            var logs = new List<string>();

            await RunWithTestPresetAsync(item, account, force: false, logs.Add, CancellationToken.None);

            logs.Should().Contain(line => line.Contains("分集完成：2 个原片按原始时间轴切成 1 集。", StringComparison.Ordinal));

            item.EpisodeCount.Should().Be(1);
            item.SourceEpisodeCount.Should().Be(2);
            File.Exists(Path.Combine(root, "a.mp4")).Should().BeFalse();
            File.Exists(Path.Combine(root, "b.mp4")).Should().BeFalse();
            (await File.ReadAllBytesAsync(Path.Combine(root, "01.mp4"))).Should().Equal([8, 8, 8]);
            (await File.ReadAllBytesAsync(Path.Combine(root, "source-originals", "a.mp4"))).Should().Equal([1, 1]);
            (await File.ReadAllBytesAsync(Path.Combine(root, "source-originals", "b.mp4"))).Should().Equal([2, 2, 2]);
            var state = await File.ReadAllTextAsync(Path.Combine(root, ".weixin-channel-download-state.json"));
            state.Should().Contain("\"video_count\": 1");
            state.Should().Contain("\"source_video_count\": 2");
        }
        finally
        {
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    [Theory]
    [InlineData(54, 27)]
    [InlineData(60, 30)]
    public async Task Minimum_episode_check_uses_the_resegmented_count_before_archiving_or_encoding(
        int sourceCount, int plannedCount)
    {
        var project = Directory.CreateTempSubdirectory("video-dedup-count-");
        try
        {
            var sourceFiles = Enumerable.Range(1, sourceCount)
                .Select(index => Path.Combine(project.FullName, $"episode-{index}.mp4"))
                .ToArray();
            foreach (var file in sourceFiles)
                await File.WriteAllBytesAsync(file, [1, 2]);

            VideoDedupService.ProbeForTests = (_, _) =>
                Task.FromResult(new VideoDedupProbe(15, 1080, 1920, true));
            VideoDedupService.EncoderForTests = "libx264";
            var encoded = 0;
            VideoDedupService.RunProcessForTests = (args, _) =>
            {
                Interlocked.Increment(ref encoded);
                File.WriteAllBytes(args[^1], [8, 8, 8]);
                return Task.CompletedTask;
            };

            var preset = VideoDedupPreset.CreateDefault();
            preset.MinimumDurationSeconds = 30;
            preset.MaximumDurationSeconds = 30;
            var account = new TikTokAccountProfile { Id = "a1", Name = "账号1", VideoDedupPreset = preset };
            var item = new QueueProjectItem { ProjectDir = project.FullName, EpisodeCount = sourceCount };
            Func<Task> run = () => RunWithTestPresetAsync(item, account, force: false, null, CancellationToken.None,
                minimumEpisodeCount: TikTokAccountProfile.DefaultMinimumEpisodeCount);

            if (plannedCount < 30)
            {
                await run.Should().ThrowAsync<InvalidOperationException>()
                    .WithMessage("预计去重后 27 集，低于平台配置的最小集数 30，未开始编码。");
                encoded.Should().Be(0);
                item.EpisodeCount.Should().Be(sourceCount);
                Directory.GetFileSystemEntries(project.FullName).Should().BeEquivalentTo(sourceFiles);
                sourceFiles.Should().OnlyContain(file => new FileInfo(file).Length == 2);
            }
            else
            {
                await run();
                encoded.Should().Be(plannedCount);
                item.EpisodeCount.Should().Be(plannedCount);
                Directory.GetFiles(project.FullName, "*.mp4").Should().HaveCount(plannedCount);
            }
        }
        finally
        {
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            project.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Duration_limit_keeps_one_episode_when_remaining_time_cannot_form_two()
    {
        var root = Path.Combine(Path.GetTempPath(), "video-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var first = Path.Combine(root, "a.mp4");
        var second = Path.Combine(root, "b.mp4");
        await File.WriteAllBytesAsync(first, [1, 1]);
        await File.WriteAllBytesAsync(second, [2, 2, 2]);
        var encoded = 0;
        VideoDedupService.ProbeForTests = (path, _) =>
            Task.FromResult(new VideoDedupProbe(
                Path.GetFileName(path).StartsWith("b", StringComparison.OrdinalIgnoreCase) ? 10 : 50,
                1080,
                1920,
                true));
        VideoDedupService.EncoderForTests = "libx264";
        VideoDedupService.RunProcessForTests = (args, _) =>
        {
            Interlocked.Increment(ref encoded);
            File.WriteAllBytes(args[^1], [8]);
            return Task.CompletedTask;
        };
        try
        {
            var preset = VideoDedupPreset.CreateDefault();
            preset.MinimumDurationSeconds = 35;
            preset.MaximumDurationSeconds = 50;
            var item = new QueueProjectItem { ProjectDir = root, EpisodeCount = 2 };
            var account = new TikTokAccountProfile { Id = "a1", Name = "账号1", VideoDedupPreset = preset };
            var logs = new List<string>();

            await RunWithTestPresetAsync(item, account, force: false, logs.Add, CancellationToken.None);

            encoded.Should().Be(1);
            item.EpisodeCount.Should().Be(1);
            (await File.ReadAllBytesAsync(Path.Combine(root, "source-originals", "a.mp4"))).Should().Equal([1, 1]);
            (await File.ReadAllBytesAsync(Path.Combine(root, "source-originals", "b.mp4"))).Should().Equal([2, 2, 2]);
            logs.Should().Contain(line => line.Contains("分集完成", StringComparison.Ordinal));
        }
        finally
        {
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Duration_merge_updates_declared_episode_count_and_reruns_later_steps()
    {
        var root = Path.Combine(Path.GetTempPath(), "video-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "a.mp4"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(root, "b.mp4"), [2]);
        await File.WriteAllTextAsync(
            Path.Combine(root, ".weixin-channel-download-state.json"),
            """
            {
              "ok": true,
              "video_count": 2,
              "episode_number_mode": "source",
              "episode_mappings": [
                { "source_episode_number": 3, "sequence_episode_number": 1 },
                { "source_episode_number": 8, "sequence_episode_number": 2 }
              ]
            }
            """);
        await File.WriteAllTextAsync(
            Path.Combine(root, "短剧信息.txt"),
            "新剧名: 测试\n集数: 2\n总集数: 2\n");
        await File.WriteAllTextAsync(
            Path.Combine(root, "shortdrama-project.json"),
            """
            {
              "episodeCount": 2,
              "effectiveEpisodeCount": 2,
              "downloadEpisodeLimit": 2,
              "originalEpisodeCount": 9,
              "truncatedForTikTokUpload": true
            }
            """);
        VideoDedupService.ProbeForTests = (_, _) =>
            Task.FromResult(new VideoDedupProbe(15, 1080, 1920, true));
        VideoDedupService.EncoderForTests = "libx264";
        VideoDedupService.RunProcessForTests = (args, _) =>
        {
            File.WriteAllBytes(args[^1], [8]);
            return Task.CompletedTask;
        };
        try
        {
            var preset = VideoDedupPreset.CreateDefault();
            preset.MinimumDurationSeconds = 20;
            preset.MaximumDurationSeconds = 40;
            var item = new QueueProjectItem
            {
                ProjectDir = root,
                EpisodeCount = 2,
                SourceEpisodeCount = 9,
                StatusText = QueueStepStatus.Completed,
            };
            item.StepStates[QueueStepKeys.RewriteInfo] = QueueStepStatus.Completed;
            item.StepStates[QueueStepKeys.UploadSeries] = QueueStepStatus.Completed;
            var account = new TikTokAccountProfile { Id = "a1", Name = "账号1", VideoDedupPreset = preset };

            await RunWithTestPresetAsync(item, account, force: false, _ => { }, CancellationToken.None);

            item.EpisodeCount.Should().Be(1);
            item.SourceEpisodeCount.Should().Be(9);
            item.StepStates[QueueStepKeys.RewriteInfo].Should().Be(QueueStepStatus.Pending);
            item.StepStates[QueueStepKeys.UploadSeries].Should().Be(QueueStepStatus.Pending);
            item.StatusText.Should().Be(QueueStepStatus.Pending);
            var state = await File.ReadAllTextAsync(Path.Combine(root, ".weixin-channel-download-state.json"));
            state.Should().Contain("\"video_count\": 1");
            state.Should().Contain("\"source_video_count\": 2");
            state.Should().Contain("\"episode_number_mode\": \"continuous\"");
            state.Should().NotContain("\"source_episode_number\": 8");
            var info = await File.ReadAllTextAsync(Path.Combine(root, "短剧信息.txt"));
            info.Should().Contain("集数: 1");
            info.Should().Contain("总集数: 1");
            var metadata = await File.ReadAllTextAsync(Path.Combine(root, "shortdrama-project.json"));
            metadata.Should().Contain("\"effectiveEpisodeCount\": 1");
            metadata.Should().Contain("\"downloadEpisodeLimit\": 1");
            metadata.Should().Contain("\"originalEpisodeCount\": 9");
        }
        finally
        {
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Failed_encode_leaves_the_downloaded_video_in_place()
    {
        var root = Path.Combine(Path.GetTempPath(), "video-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "01.mp4");
        await File.WriteAllBytesAsync(source, [4, 5, 6]);
        var staging = Path.Combine(
            ProjectWorkspaceService.ResolveWorkflowProjectDir(root),
            TikTokUploadStagingService.StagingDirName);
        Directory.CreateDirectory(staging);
        var staleCopy = Path.Combine(staging, "old-第1集.mp4");
        await File.WriteAllBytesAsync(staleCopy, [7]);
        VideoDedupService.ProbeForTests = (_, _) =>
            Task.FromResult(new VideoDedupProbe(8, 720, 1280, true));
        VideoDedupService.EncoderForTests = "libx264";
        VideoDedupService.RunProcessForTests = (_, _) => throw new InvalidOperationException("encode failed");
        try
        {
            var item = new QueueProjectItem { ProjectDir = root, EpisodeCount = 1 };
            var account = new TikTokAccountProfile { Id = "a1", Name = "账号1" };
            var act = () => RunWithTestPresetAsync(item, account, force: false, _ => { }, CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>();
            (await File.ReadAllBytesAsync(source)).Should().Equal([4, 5, 6]);
            (await File.ReadAllBytesAsync(staleCopy)).Should().Equal([7]);
            item.EpisodeCount.Should().Be(1);
        }
        finally
        {
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public async Task Interrupted_dedup_resumes_from_the_finished_episode()
    {
        var root = Path.Combine(Path.GetTempPath(), "video-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "01.mp4"), [1, 1, 1]);
        await File.WriteAllBytesAsync(Path.Combine(root, "02.mp4"), [2, 2, 2]);
        VideoDedupService.ProbeForTests = (_, _) =>
            Task.FromResult(new VideoDedupProbe(8, 1080, 1920, true));
        VideoDedupService.EncoderForTests = "libx264";
        string? interruptedFilter = null;
        VideoDedupService.RunProcessForTests = (args, _) =>
        {
            if (Path.GetFileName(args[^1]).StartsWith("02", StringComparison.OrdinalIgnoreCase))
            {
                interruptedFilter = args.SkipWhile(arg => arg != "-vf").Skip(1).First();
                throw new InvalidOperationException("第二集中断");
            }
            File.WriteAllBytes(args[^1], [9, 9, 9]);
            return Task.CompletedTask;
        };
        try
        {
            VideoDedupCpuBudget.ConcurrencyForTests = 1;
            var preset = VideoDedupPreset.CreateDefault();
            preset.Parallel = 1;
            preset.FrameDropPercent = 8;
            var item = new QueueProjectItem { ProjectDir = root, EpisodeCount = 2 };
            var account = new TikTokAccountProfile { Id = "a1", Name = "账号1", VideoDedupPreset = preset };

            var interrupted = () => RunWithTestPresetAsync(item, account, force: false, _ => { }, CancellationToken.None);
            await interrupted.Should().ThrowAsync<InvalidOperationException>();
            (await File.ReadAllBytesAsync(Path.Combine(root, "01.mp4"))).Should().Equal([1, 1, 1]);

            var encoded = 0;
            VideoDedupService.RunProcessForTests = (args, _) =>
            {
                encoded++;
                Path.GetFileName(args[^1]).Should().Be("02.mp4");
                interruptedFilter.Should().NotBeNullOrEmpty();
                args.SkipWhile(arg => arg != "-vf").Skip(1).First().Should().Be(interruptedFilter);
                File.WriteAllBytes(args[^1], [8, 8, 8]);
                return Task.CompletedTask;
            };
            var logs = new List<string>();
            await RunWithTestPresetAsync(item, account, force: false, logs.Add, CancellationToken.None);

            encoded.Should().Be(1);
            logs.Should().Contain(line => line.Contains("第 1/2 集已完成，跳过编码", StringComparison.Ordinal));
            (await File.ReadAllBytesAsync(Path.Combine(root, "01.mp4"))).Should().Equal([9, 9, 9]);
            (await File.ReadAllBytesAsync(Path.Combine(root, "02.mp4"))).Should().Equal([8, 8, 8]);
            (await File.ReadAllBytesAsync(Path.Combine(root, "source-originals", "01.mp4"))).Should().Equal([1, 1, 1]);
        }
        finally
        {
            VideoDedupCpuBudget.ConcurrencyForTests = null;
            VideoDedupCpuBudget.Configure(VideoDedupCpuBudget.DefaultConcurrency, Environment.ProcessorCount);
            VideoDedupService.ProbeForTests = null;
            VideoDedupService.EncoderForTests = null;
            VideoDedupService.RunProcessForTests = null;
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public void Picture_filters_are_appended_after_geometry()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.Effects.Temperature = 40;
        preset.Sharpness = -1;
        preset.Effects.CurveAmount = 100;
        preset.Effects.CurveMaster =
        [
            new VideoDedupCurvePoint { X = 0, Y = 0 },
            new VideoDedupCurvePoint { X = 0.5, Y = 0.8 },
            new VideoDedupCurvePoint { X = 1, Y = 1 },
        ];
        preset.Effects.Layers.Add(new VideoDedupOverlayLayer
        {
            Kind = VideoDedupOverlayLayer.KindBorder,
            Color = "#FFFFFF",
            BorderPercent = 2,
        });
        preset.Normalize();

        var clip = new VideoDedupClip("episode-1.mp4", new VideoDedupProbe(12, 1080, 1920, true));
        var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1));

        joined.Should().Contain("setparams=range=tv:color_primaries=bt709");
        joined.Should().Contain("colorbalance=rm=0.2:bm=-0.2");
        joined.Should().Contain("gblur=sigma=1");
        joined.Should().NotContain("unsharp=");
        joined.Should().Contain("curves=");
        joined.Should().Contain("0.5/0.8");
        joined.Should().Contain("drawbox=");
        var geometryAt = joined.IndexOf("setparams=range=tv", StringComparison.Ordinal);
        var colorAt = joined.IndexOf("colorbalance=rm=0.2", StringComparison.Ordinal);
        colorAt.Should().BeGreaterThan(geometryAt);
    }

    [Fact]
    public void Mosaic_and_partial_lut_use_a_filter_graph()
    {
        var lut = Path.Combine(Path.GetTempPath(), "dedup-lut-" + Guid.NewGuid().ToString("N") + ".cube");
        File.WriteAllText(lut, "LUT_3D_SIZE 2");
        try
        {
            var preset = VideoDedupPreset.CreateDefault();
            preset.Effects.LutAmount = 50;
            preset.Effects.LutPath = lut;
            preset.Effects.MosaicAmount = 80;
            preset.Effects.MosaicRegions.Add(new VideoDedupMosaicRegion { X = 10, Y = 20, Width = 30, Height = 15, Block = 16 });
            preset.Normalize();

            var clip = new VideoDedupClip("episode-1.mp4", new VideoDedupProbe(12, 1080, 1920, false));
            var joined = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1));
            joined.Should().Contain("-filter_complex");
            joined.Should().Contain("lut3d=");
            joined.Should().Contain("blend=all_opacity=0.5");
            joined.Should().Contain("crop=w=iw*0.3:h=ih*0.15");
        }
        finally
        {
            File.Delete(lut);
        }
    }

    [Fact]
    public void Missing_filter_asset_fails_before_encode()
    {
        var preset = VideoDedupPreset.CreateDefault();
        preset.Effects.LutAmount = 100;
        preset.Effects.LutPath = Path.Combine(Path.GetTempPath(), "missing-dedup-lut.cube");
        var clip = new VideoDedupClip("episode-1.mp4", new VideoDedupProbe(12, 1080, 1920, false));

        var act = () => VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1);
        act.Should().Throw<InvalidOperationException>().WithMessage("*3D LUT*");
    }

    [Fact]
    public void Copying_a_preset_onto_accounts_leaves_their_other_settings_alone()
    {
        var source = VideoDedupPreset.CreateDefault();
        source.VideoBitrateMbps = 2;
        source.TrimStartSeconds = 2;
        var first = new TikTokAccountProfile { Id = "a", TiktokProxyHost = "10.0.0.1", VideoDedupPreset = VideoDedupPreset.CreateDefault() };
        var second = new TikTokAccountProfile { Id = "b", TiktokProxyHost = "10.0.0.2" };
        first.VideoDedupPreset!.VideoBitrateMbps = 4.2;

        source.CopyOnto([first, second]);

        first.TiktokProxyHost.Should().Be("10.0.0.1");
        second.TiktokProxyHost.Should().Be("10.0.0.2");
        first.VideoDedupPreset!.Fingerprint().Should().Be(source.Fingerprint());
        second.VideoDedupPreset!.Fingerprint().Should().Be(source.Fingerprint());
        first.VideoDedupPreset.VideoBitrateMbps = 8;
        second.VideoDedupPreset.VideoBitrateMbps.Should().Be(2);
        source.VideoBitrateMbps.Should().Be(2);
    }

    [Fact]
    public void Inactive_effects_do_not_change_the_dedup_fingerprint()
    {
        var untouched = VideoDedupPreset.CreateDefault().Fingerprint();
        var explicitDefaults = VideoDedupPreset.CreateDefault();
        explicitDefaults.Effects = new VideoDedupEffects();
        explicitDefaults.Fingerprint().Should().Be(untouched);

        var changed = VideoDedupPreset.CreateDefault();
        changed.Effects.Temperature = 12;
        changed.Fingerprint().Should().NotBe(untouched);
    }

    [Theory]
    [InlineData(0, 16, 2)]
    [InlineData(-3, 16, 2)]
    [InlineData(2, 16, 2)]
    [InlineData(8, 16, 8)]
    [InlineData(99, 16, 16)]
    [InlineData(4, 1, 1)]
    public void Concurrency_uses_the_configured_value_up_to_the_processor_count(
        int configured,
        int logicalProcessors,
        int expected) =>
        VideoDedupCpuBudget.Normalize(configured, logicalProcessors).Should().Be(expected);

    [Theory]
    [InlineData(16, 2, true)]
    [InlineData(16, 2, false)]
    [InlineData(16, 3, true)]
    [InlineData(8, 1, false)]
    public void Full_encode_load_splits_every_processor_across_the_configured_lanes(
        int logicalProcessors,
        int concurrency,
        bool hardware)
    {
        var lanes = VideoDedupCpuBudget.Normalize(concurrency, logicalProcessors);
        var total = 0;
        for (var lane = 0; lane < lanes; lane++)
        {
            var threads = VideoDedupCpuBudget.ThreadsFor(logicalProcessors, lanes, 100, lane, hardware);
            var perProcess = hardware
                ? threads.DecoderThreads + threads.FilterThreads
                : threads.DecoderThreads + threads.EncoderThreads + threads.FilterThreads;
            perProcess.Should().BeGreaterThan(0);
            if (hardware)
                threads.EncoderThreads.Should().Be(1);
            total += perProcess;
        }

        total.Should().Be(logicalProcessors);
    }

    [Theory]
    [InlineData(16, 90, 14)]
    [InlineData(8, 90, 7)]
    [InlineData(4, 90, 4)]
    [InlineData(32, 90, 29)]
    [InlineData(2, 90, 2)]
    [InlineData(16, 100, 16)]
    [InlineData(16, 50, 8)]
    [InlineData(16, 0, 14)]
    [InlineData(6, 49, 3)]
    public void Cpu_percent_uses_each_machines_processor_count(int logicalProcessors, int percent, int expected) =>
        VideoDedupCpuBudget.ProcessorBudget(logicalProcessors, percent).Should().Be(expected);

    [Fact]
    public void Cpu_percent_remainder_is_spread_across_lanes()
    {
        VideoDedupCpuBudget.ShareForLane(8, 2, 90, 0).Should().Be(4);
        VideoDedupCpuBudget.ShareForLane(8, 2, 90, 1).Should().Be(3);
        VideoDedupCpuBudget.ShareForLane(16, 2, 90, 0).Should().Be(7);
        VideoDedupCpuBudget.ShareForLane(16, 2, 90, 1).Should().Be(7);
        VideoDedupCpuBudget.ShareForLane(32, 4, 90, 0).Should().Be(8);
        VideoDedupCpuBudget.ShareForLane(32, 4, 90, 1).Should().Be(7);
        VideoDedupCpuBudget.ShareForLane(32, 4, 90, 3).Should().Be(7);
        VideoDedupCpuBudget.ShareForLane(4, 2, 90, 0).Should().Be(2);
        VideoDedupCpuBudget.ShareForLane(4, 2, 90, 1).Should().Be(2);

        var hardware = VideoDedupCpuBudget.ThreadsFor(16, 2, 90, 0, hardwareEncoder: true);
        hardware.EncoderThreads.Should().Be(1);
        hardware.DecoderThreads.Should().Be(2);
        hardware.FilterThreads.Should().Be(5);
        var software = VideoDedupCpuBudget.ThreadsFor(8, 2, 90, 1, hardwareEncoder: false);
        (software.DecoderThreads + software.EncoderThreads + software.FilterThreads).Should().Be(3);
    }

    [Fact]
    public async Task Encode_gate_admits_the_next_episode_when_concurrency_rises()
    {
        if (Environment.ProcessorCount < 2)
            return;

        using var first = VideoDedupEncodeGate.BeginSeries();
        using var next = VideoDedupEncodeGate.BeginSeries();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        VideoDedupEncodeGate.Configure(1);
        try
        {
            await VideoDedupEncodeGate.WaitAsync(first, deadline.Token);
            var waiting = VideoDedupEncodeGate.WaitAsync(next, deadline.Token);
            waiting.IsCompleted.Should().BeFalse();
            VideoDedupEncodeGate.Configure(2);
            await waiting;
        }
        finally
        {
            deadline.Cancel();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Configure(VideoDedupCpuBudget.DefaultConcurrency);
        }
    }

    [Theory]
    [InlineData(16, 24, true, 2)]
    [InlineData(16, 24, false, 8)]
    [InlineData(16, 12, false, 4)]
    [InlineData(16, 2, false, 1)]
    [InlineData(8, 0, true, 1)]
    [InlineData(4, 24, false, 2)]
    [InlineData(128, 256, false, 32)]
    public void Shared_video_limit_uses_hardware_capacity(int cores, int memoryGiB, bool hardware, int expected)
    {
        var memory = (ulong)memoryGiB * 1024 * 1024 * 1024;
        VideoProcessingConcurrency.CalculateLimit(cores, memory, hardware).Should().Be(expected);
    }

    [Fact]
    public async Task Single_lane_keeps_the_current_series_across_episodes_and_releases_it_when_finished()
    {
        using var tikTok = VideoDedupEncodeGate.BeginSeries();
        using var kuaishou = VideoDedupEncodeGate.BeginSeries();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        VideoDedupEncodeGate.Configure(1);
        try
        {
            var first = await VideoDedupEncodeGate.WaitAsync(tikTok, deadline.Token);
            var waiting = VideoDedupEncodeGate.WaitAsync(kuaishou, deadline.Token);
            waiting.IsCompleted.Should().BeFalse();
            VideoDedupEncodeGate.Release(first);
            waiting.IsCompleted.Should().BeFalse("the current series may have a gap between two episodes");

            var second = await VideoDedupEncodeGate.WaitAsync(tikTok, deadline.Token);
            waiting.IsCompleted.Should().BeFalse();
            VideoDedupEncodeGate.Release(second);
            tikTok.Dispose();
            VideoDedupEncodeGate.Release(await waiting);
        }
        finally
        {
            deadline.Cancel();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Configure(VideoDedupCpuBudget.DefaultConcurrency);
        }
    }

    [Fact]
    public async Task Multi_lane_rotates_between_series_when_both_wait()
    {
        if (Environment.ProcessorCount < 2)
            return;

        using var tikTok = VideoDedupEncodeGate.BeginSeries();
        using var kuaishou = VideoDedupEncodeGate.BeginSeries();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        VideoDedupEncodeGate.Configure(2);
        try
        {
            var first = await VideoDedupEncodeGate.WaitAsync(tikTok, deadline.Token);
            var second = await VideoDedupEncodeGate.WaitAsync(tikTok, deadline.Token);
            var tikTokNext = VideoDedupEncodeGate.WaitAsync(tikTok, deadline.Token);
            var kuaishouNext = VideoDedupEncodeGate.WaitAsync(kuaishou, deadline.Token);

            VideoDedupEncodeGate.Release(first);
            var kuaishouSlot = await kuaishouNext;
            tikTokNext.IsCompleted.Should().BeFalse();

            VideoDedupEncodeGate.Release(second);
            VideoDedupEncodeGate.Release(await tikTokNext);
            VideoDedupEncodeGate.Release(kuaishouSlot);
        }
        finally
        {
            deadline.Cancel();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Configure(VideoDedupCpuBudget.DefaultConcurrency);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Single_lane_hands_off_when_the_current_series_is_cancelled_or_fails(bool cancel)
    {
        using var nextSeries = VideoDedupEncodeGate.BeginSeries();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        VideoDedupEncodeGate.Configure(1);

        async Task RunCurrentSeries()
        {
            using var current = VideoDedupEncodeGate.BeginSeries();
            var slot = await VideoDedupEncodeGate.WaitAsync(current, stop.Token);
            try
            {
                started.SetResult();
                await finish.Task.WaitAsync(stop.Token);
            }
            finally { VideoDedupEncodeGate.Release(slot); }
        }

        var running = RunCurrentSeries();
        try
        {
            await started.Task.WaitAsync(deadline.Token);
            var waiting = VideoDedupEncodeGate.WaitAsync(nextSeries, deadline.Token);
            waiting.IsCompleted.Should().BeFalse();
            if (cancel)
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            }
            else
            {
                finish.TrySetException(new InvalidOperationException("test encoder failure"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => running);
            }
            VideoDedupEncodeGate.Release(await waiting);
        }
        finally
        {
            stop.Cancel();
            deadline.Cancel();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Configure(VideoDedupCpuBudget.DefaultConcurrency);
        }
    }

    [Fact]
    public async Task Cancelled_encode_wait_does_not_keep_a_slot()
    {
        using var series = VideoDedupEncodeGate.BeginSeries();
        VideoDedupEncodeGate.Configure(1);
        try
        {
            await VideoDedupEncodeGate.WaitAsync(series, CancellationToken.None);
            using var cts = new CancellationTokenSource();
            var waiting = VideoDedupEncodeGate.WaitAsync(series, cts.Token);
            cts.Cancel();
            var act = async () => await waiting;
            await act.Should().ThrowAsync<OperationCanceledException>();
            VideoDedupEncodeGate.Release();

            var entered = VideoDedupEncodeGate.WaitAsync(series, CancellationToken.None);
            await entered.WaitAsync(TimeSpan.FromSeconds(2));
            VideoDedupEncodeGate.Release();
        }
        finally
        {
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Configure(VideoDedupCpuBudget.DefaultConcurrency);
        }
    }

    [Fact]
    public void Encoder_arguments_limit_threads_for_the_current_machine()
    {
        var preset = VideoDedupPreset.CreateDefault().NormalizedCopy();
        var clip = new VideoDedupClip("episode-1.mp4", new VideoDedupProbe(12, 1080, 1920, true));
        var software = VideoDedupCpuBudget.ThreadsFor(Environment.ProcessorCount, hardwareEncoder: false);
        var cpu = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1));
        cpu.Should().Contain($"-threads:v {software.DecoderThreads} -i episode-1.mp4");
        cpu.Should().Contain($"-threads:v {software.EncoderThreads} -r 30 -c:v libx264");
        cpu.Should().Contain($"-filter_threads {software.FilterThreads}");
        cpu.Should().Contain($"-filter_complex_threads {software.FilterThreads}");
        cpu.Should().Contain($"threads={software.EncoderThreads}:lookahead-threads=1");

        var hardware = VideoDedupCpuBudget.ThreadsFor(Environment.ProcessorCount, hardwareEncoder: true);
        var amf = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "h264_amf", seed: 1));
        amf.Should().Contain($"-threads:v {hardware.DecoderThreads} -i episode-1.mp4");
        amf.Should().Contain($"-threads:v {hardware.EncoderThreads} -r 30 -c:v h264_amf");
        amf.Should().Contain($"-filter_threads {hardware.FilterThreads}");
        amf.Should().NotContain("x264-params");
    }

    [Fact]
    public async Task Reducing_encode_concurrency_counts_slots_above_the_new_limit()
    {
        if (Environment.ProcessorCount < 2)
            return;

        using var preferred = VideoDedupEncodeGate.BeginSeries();
        using var other = VideoDedupEncodeGate.BeginSeries();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        VideoDedupEncodeGate.Configure(2);
        try
        {
            var first = await VideoDedupEncodeGate.WaitAsync(preferred, cancellation.Token);
            var second = await VideoDedupEncodeGate.WaitAsync(other, cancellation.Token);
            VideoDedupEncodeGate.Configure(1);
            VideoDedupEncodeGate.ReadUsage().Should().Be((2, 1));
            VideoDedupEncodeGate.Release(first);
            var waiting = VideoDedupEncodeGate.WaitAsync(other, cancellation.Token);
            var preferredNext = VideoDedupEncodeGate.WaitAsync(preferred, cancellation.Token);
            waiting.IsCompleted.Should().BeFalse();
            preferredNext.IsCompleted.Should().BeFalse();
            VideoDedupEncodeGate.Release(second);
            VideoDedupEncodeGate.Release(await preferredNext);
            waiting.IsCompleted.Should().BeFalse();
            preferred.Dispose();
            VideoDedupEncodeGate.Release(await waiting);
        }
        finally
        {
            cancellation.Cancel();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Release();
            VideoDedupEncodeGate.Configure(VideoDedupCpuBudget.DefaultConcurrency);
        }
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(24, false)]
    [InlineData(0, false)]
    public void Only_downsampling_a_simple_clip_moves_fps_before_scale(double sourceFps, bool downsample)
    {
        var preset = VideoDedupPreset.CreateDefault().NormalizedCopy();
        preset.PortraitWidth = 1080;
        preset.PortraitHeight = 1920;
        preset.FrameDropPercent = 0;
        preset.Fps = 30;
        preset.SpeedFactor = 1.1;
        var clip = new VideoDedupClip("episode.mp4", new VideoDedupProbe(
            12, 720, 1280, true, AverageFramesPerSecond: sourceFps));
        var command = string.Join(" ", VideoDedupPlanner.BuildArguments(preset, [clip], "out.mp4", "libx264", seed: 1));
        var fps = command.IndexOf("fps=30", StringComparison.Ordinal);
        var scale = command.IndexOf("scale=1080:1920", StringComparison.Ordinal);
        scale.Should().BeGreaterThanOrEqualTo(0);
        fps.Should().BeGreaterThanOrEqualTo(0);
        (fps < scale).Should().Be(downsample);
    }

    [Theory]
    [InlineData("h264_nvenc", "[h264_nvenc @ 1] OpenEncodeSessionEx failed: out of memory", true)]
    [InlineData("hevc_qsv", "[hevc_qsv @ 1] Error initializing an internal MFX session", true)]
    [InlineData("h264_amf", "[h264_amf @ 1] CreateComponent(AMFVideoEncoderVCE_AVC) failed", true)]
    [InlineData("h264_nvenc", "[out#0/mp4 @ 1] Error opening output: Permission denied", false)]
    [InlineData("h264_nvenc", "[vf#0:0 @ 1] Error reinitializing filters", false)]
    [InlineData("libx264", "[libx264 @ 1] Cannot load device", false)]
    public void Only_encoder_device_errors_trigger_hardware_fallback(string encoder, string error, bool recoverable) =>
        VideoDedupService.IsHardwareEncoderFailure(encoder, error).Should().Be(recoverable);

    [Fact]
    public void Composition_effects_survive_normalization_and_apply_to_each_joined_slice()
    {
        var preset = VideoDedupPreset.CreateDefault();
        var defaultFingerprint = preset.Fingerprint();
        preset.Effects.FrameMixCount = 3;
        preset.Effects.ReframeKeepPercent = 94;
        preset.Fingerprint().Should().Be(defaultFingerprint);

        preset.Effects.FrameMixEnabled = true;
        preset.Effects.ReframeEnabled = true;
        preset.Effects.ReframeVaryByEpisode = true;
        preset.Effects.NaturalColorStrength = 50;
        var normalized = preset.NormalizedCopy();
        normalized.Fingerprint().Should().NotBe(defaultFingerprint);
        VideoDedupClip[] clips =
        [
            new("episode-1.mp4", new VideoDedupProbe(12, 1080, 1920, true)),
            new("episode-2.mp4", new VideoDedupProbe(12, 1080, 1920, true)),
        ];
        VideoDedupSlice[] slices = [new(0, 0, 6), new(1, 0, 6)];
        var arguments = VideoDedupPlanner.BuildArguments(normalized, clips, slices, "out.mp4", "libx264", seed: 1);
        var graph = string.Join(" ", arguments);
        graph.Split("tmix=frames=3:weights='1 1 4'").Should().HaveCount(3);
        graph.Split("crop=trunc(iw*0.94/2)").Should().HaveCount(3);
        graph.Should().Contain("eq=contrast=1.015");
    }

    [Fact]
    public void Auto_encoder_tries_the_detected_vendor_before_the_others()
    {
        VideoDedupHardwareOrder.Encoders(false, new VideoDedupHardwareOrder.Vendors(false, true, false), mac: false)
            .Should().ContainInOrder("h264_amf", "h264_nvenc", "h264_qsv");
        VideoDedupHardwareOrder.Encoders(false, new VideoDedupHardwareOrder.Vendors(true, true, true), mac: false)
            .Should().ContainInOrder("h264_nvenc", "h264_amf", "h264_qsv");
        VideoDedupHardwareOrder.Encoders(true, new VideoDedupHardwareOrder.Vendors(false, false, true), mac: true)
            .Should().ContainInOrder("hevc_qsv", "hevc_nvenc", "hevc_amf", "hevc_videotoolbox");
    }
}
