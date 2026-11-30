using System.Globalization;
using System.Text;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal sealed record VideoDedupProbe(
    double DurationSeconds,
    int Width,
    int Height,
    bool HasAudio,
    int AudioBitrateKbps = 0,
    double AverageFramesPerSecond = 0,
    VideoDedupSourceFormat? Format = null,
    double VideoDuration = 0,
    double AudioDuration = 0,
    long FrameCount = 0,
    long VideoBitrateBps = 0);

internal sealed record VideoDedupClip(string Path, VideoDedupProbe Probe);

internal readonly record struct VideoDedupSlice(int ClipIndex, double StartSeconds, double EndSeconds)
{
    public double Length => Math.Max(0, EndSeconds - StartSeconds);
}

internal static partial class VideoDedupPlanner
{
    public static IReadOnlyList<IReadOnlyList<VideoDedupSlice>> Plan(
        IReadOnlyList<double> rawDurations,
        VideoDedupPreset preset,
        IReadOnlyList<long>? episodeMilliseconds = null)
    {
        var count = rawDurations.Count;
        if (count == 0)
            return [];

        if (!preset.HasDurationLimit)
        {
            var single = new List<IReadOnlyList<VideoDedupSlice>>(count);
            for (var i = 0; i < count; i++)
                single.Add(TrimWholeClip(i, Math.Max(0, rawDurations[i]), preset));
            return single;
        }

        var source = rawDurations.Select(duration => Milliseconds(Math.Max(0, duration))).ToArray();
        if (episodeMilliseconds is null)
        {
            var minimum = Milliseconds(preset.MinimumDurationSeconds);
            var maximum = Milliseconds(preset.MaximumDurationSeconds);
            var key = VideoDedupRandom.ArrangementKey(source, minimum, maximum, null);
            episodeMilliseconds = ArrangeLengths(source.Sum(), minimum, maximum, VideoDedupRandom.ArrangementSeed(key));
        }
        return SliceTimeline(source, preset, episodeMilliseconds);
    }

    internal static double PredictedOutputSeconds(
        IReadOnlyList<VideoDedupSlice> slices, VideoDedupPreset preset, int seed)
    {
        var seconds = slices.Sum(slice => slice.Length);
        if (CanTransition(preset, slices))
            for (var index = 1; index < slices.Count; index++)
                seconds -= Junction(preset, slices, seed, index).Duration;
        return seconds / preset.SpeedFactor;
    }

    internal const string DurationAdjustmentHint = "请调整单集时长，或改原片后再重跑。";

    internal static string DescribeArrangement(int sourceCount, int episodeCount) =>
        $"分集完成：{sourceCount.ToString(CultureInfo.InvariantCulture)} 个原片按原始时间轴切成 {episodeCount.ToString(CultureInfo.InvariantCulture)} 集。";

    private static List<VideoDedupSlice> TrimWholeClip(int index, double duration, VideoDedupPreset preset)
    {
        var start = Math.Clamp(preset.TrimStartSeconds, 0, duration);
        var end = Math.Max(0, duration - Math.Max(0, preset.TrimEndSeconds));
        if (end < start + 0.2)
            end = Math.Min(duration, start + 0.2);
        return [new VideoDedupSlice(index, start, end)];
    }

    internal static long[] ArrangeLengths(long total, long minimum, long maximum, ulong state)
    {
        var lengths = new List<long>();
        for (var remaining = total; remaining > 0;)
        {
            if (remaining < minimum && lengths.Count > 0)
            {
                lengths[^1] += remaining;
                break;
            }

            var upper = Math.Min(maximum, remaining - minimum);
            if (remaining <= maximum || upper < minimum)
            {
                lengths.Add(remaining);
                break;
            }

            var steps = (ulong)((upper - minimum) / 1000 + 1);
            var length = minimum + (long)(VideoDedupRandom.Next(ref state) % steps) * 1000;
            lengths.Add(length);
            remaining -= length;
        }
        return lengths.ToArray();
    }

    private static List<List<VideoDedupSlice>> SliceTimeline(
        IReadOnlyList<long> source, VideoDedupPreset preset, IReadOnlyList<long> lengths)
    {
        var trimStart = Milliseconds(preset.TrimStartSeconds);
        var trimEnd = Milliseconds(preset.TrimEndSeconds);
        var groups = new List<List<VideoDedupSlice>>(lengths.Count);
        var clip = 0;
        var sourceStart = 0L;
        var episodeStart = 0L;
        foreach (var length in lengths)
        {
            if (length <= trimStart + trimEnd)
                throw new InvalidOperationException($"第 {groups.Count + 1} 集时长不足以裁剪头尾。");

            var begin = episodeStart + trimStart;
            var end = episodeStart + length - trimEnd;
            var slices = new List<VideoDedupSlice>();
            while (sourceStart < end && clip < source.Count)
            {
                var sourceEnd = sourceStart + source[clip];
                var start = Math.Max(begin, sourceStart);
                var stop = Math.Min(end, sourceEnd);
                if (stop > start)
                    slices.Add(new VideoDedupSlice(clip, (start - sourceStart) / 1000d, (stop - sourceStart) / 1000d));
                if (sourceEnd > end)
                    break;
                sourceStart = sourceEnd;
                clip++;
            }
            groups.Add(slices);
            episodeStart += length;
        }
        return groups;
    }

    internal static long Milliseconds(double duration) =>
        checked((long)Math.Round(duration * 1000, MidpointRounding.ToEven));

    public static double ProcessedDuration(double rawSeconds, VideoDedupPreset preset) =>
        Math.Max(0.2, rawSeconds - preset.TrimStartSeconds - preset.TrimEndSeconds) / preset.SpeedFactor;

    public static IReadOnlyList<string> BuildArguments(
        VideoDedupPreset preset,
        IReadOnlyList<VideoDedupClip> clips,
        string outputPath,
        string videoEncoder,
        int seed) =>
        BuildArguments(preset, clips, WholeSlices(clips, preset), outputPath, videoEncoder, seed);

    public static IReadOnlyList<string> BuildArguments(
        VideoDedupPreset preset,
        IReadOnlyList<VideoDedupClip> clips,
        IReadOnlyList<VideoDedupSlice> slices,
        string outputPath,
        string videoEncoder,
        int seed,
        VideoDedupHardwareDevice? outputDevice = null,
        bool macHybrid = false,
        VideoDedupProcessorEpisode? reference = null,
        ulong? frameDropSeed = null)
    {
        if (slices.Count == 0)
            throw new InvalidOperationException("没有可编码的视频。");

        VideoDedupEffectFilters.Validate(preset);
        var useComplex = slices.Count > 1;
        var hasFrameDrop = preset.FrameDropPercent > 0;
        var dropSeed = reference?.FrameDropSeed ?? frameDropSeed ?? unchecked((ulong)(uint)seed);
        var videoSlices = slices;
        var joinedDropFrames = 0;
        var singleDropFrames = 0;
        if (hasFrameDrop)
        {
            if (useComplex)
            {
                joinedDropFrames = reference?.FrameDropInputFrames ??
                    FrameCount((reference?.OutputSeconds ?? PredictedOutputSeconds(slices, preset, seed)) * preset.Fps);
            }
            else
            {
                var slice = slices[0];
                var rate = SourceFrameRate(clips[slice.ClipIndex].Probe, preset.Fps);
                var firstFrame = Math.Floor(slice.StartSeconds * rate + 0.00001);
                videoSlices = [slice with { StartSeconds = firstFrame / rate }];
                singleDropFrames = reference?.FrameDropInputFrames ?? FrameCount(slice.EndSeconds * rate - firstFrame);
            }
        }
        var opened = OpenInputs(videoSlices);
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        outputDevice?.AppendDevice(args);
        var threads = macHybrid ? new VideoDedupCpuBudget.EncodeThreads(1, 2, 1)
            : VideoDedupCpuBudget.ThreadsFor(Environment.ProcessorCount, IsHardwareEncoder(videoEncoder));
        AppendFilterThreadLimits(args, threads);
        for (var index = 0; index < opened.Inputs.Count; index++)
        {
            var input = opened.Inputs[index];
            var decoderThreads = threads.DecoderThreads / opened.Inputs.Count
                + (index < threads.DecoderThreads % opened.Inputs.Count ? 1 : 0);
            args.AddRange(["-threads:v", Math.Max(1, decoderThreads).ToString(CultureInfo.InvariantCulture)]);
            if (input.SeekSeconds > 0.001)
                args.AddRange(["-ss", Num(input.SeekSeconds), "-t", Num(input.ReadSeconds)]);
            args.AddRange(["-i", clips[input.ClipIndex].Path]);
        }

        foreach (var image in VideoDedupEffectFilters.ImageInputs(preset))
            args.AddRange(["-i", image]);

        var hasAudio = slices.All(slice => clips[slice.ClipIndex].Probe.HasAudio);
        var transitions = useComplex && CanTransition(preset, slices);
        if (useComplex)
        {
            var graph = new StringBuilder(BuildFilterComplex(preset, clips, slices, opened, transitions, seed, reference));
            var label = VideoDedupEffectFilters.Finish(graph, "vout", preset, opened.Inputs.Count);
            label = AppendTimelineVideo(graph, label, preset, dropSeed, joinedDropFrames, afterJoin: true, reference?.OutputSeconds);
            args.AddRange(["-filter_complex", graph.ToString()]);
            args.AddRange(["-map", $"[{label}]"]);
            if (hasAudio)
                args.AddRange(["-map", "[aout]"]);
            else
                args.Add("-an");
        }
        else if (!VideoDedupEffectFilters.NeedsGraph(preset))
        {
            var slice = slices[0];
            var video = CombineFilters(
                BuildVideoFilter(clips[slice.ClipIndex], videoSlices[0], preset, opened.Origin[0],
                    reduceFramesBeforeScaling: !hasFrameDrop, skipFrameRate: hasFrameDrop),
                VideoDedupEffectFilters.LinearFilters(preset));
            if (hasFrameDrop)
                video = CombineFilters(video, FinalizeTimelineVideo(preset, dropSeed, singleDropFrames, afterJoin: false));
            if (reference is not null)
                video = CombineFilters(video, ReferenceVideoLength(reference.OutputSeconds, preset.Fps));
            if (outputDevice is not null)
                video = CombineFilters(video, "format=nv12,hwupload");
            if (video.Length > 0)
                args.AddRange(["-vf", video]);
            AppendSingleAudio(args, clips[slice.ClipIndex], slice, preset, opened.Origin[0], reference?.OutputSeconds);
        }
        else
        {
            var slice = slices[0];
            var graph = new StringBuilder();
            graph.Append("[0:v]").Append(BuildVideoFilter(clips[slice.ClipIndex], videoSlices[0], preset,
                opened.Origin[0], skipFrameRate: hasFrameDrop)).Append("[vgeo]");
            var label = VideoDedupEffectFilters.Finish(graph, "vgeo", preset, opened.Inputs.Count);
            label = AppendTimelineVideo(graph, label, preset, dropSeed, singleDropFrames, afterJoin: false, reference?.OutputSeconds);
            args.AddRange(["-filter_complex", graph.ToString(), "-map", $"[{label}]"]);
            if (clips[slice.ClipIndex].Probe.HasAudio)
            {
                args.AddRange(["-map", "0:a"]);
                var audio = BuildAudioFilter(clips[slice.ClipIndex], slice, preset, opened.Origin[0]);
                if (reference is not null)
                    audio = CombineFilters(audio, ReferenceAudioLength(reference.OutputSeconds));
                if (audio.Length > 0)
                    args.AddRange(["-af", audio]);
            }
            else
            {
                args.Add("-an");
            }
        }

        args.AddRange(["-threads:v", threads.EncoderThreads.ToString(CultureInfo.InvariantCulture)]);
        AppendEncoder(args, preset, videoEncoder, hasAudio,
            hardwareFrames: outputDevice is not null,
            videoBitrateMbps: ResolveVideoBitrate(preset, clips, slices).Mbps,
            softwareThreads: macHybrid ? threads.EncoderThreads : null);
        args.AddRange(["-movflags", "+faststart", outputPath]);
        return args;
    }

    public static bool CanTransition(VideoDedupPreset preset, IReadOnlyList<VideoDedupSlice> slices) =>
        preset.TransitionsEnabled && preset.HasAnyTransition && slices.Count > 1;

    private static VideoDedupSlice[] WholeSlices(IReadOnlyList<VideoDedupClip> clips, VideoDedupPreset preset)
    {
        var slices = new VideoDedupSlice[clips.Count];
        for (var i = 0; i < clips.Count; i++)
        {
            var duration = Math.Max(0, clips[i].Probe.DurationSeconds);
            var start = Math.Clamp(preset.TrimStartSeconds, 0, duration);
            var end = Math.Max(0, duration - Math.Max(0, preset.TrimEndSeconds));
            if (end < start + 0.2)
                end = Math.Min(duration, start + 0.2);
            slices[i] = new VideoDedupSlice(i, start, end);
        }

        return slices;
    }

    private static string PickTransition(VideoDedupPreset preset, Random random)
    {
        var options = new List<string>(5);
        if (preset.TransitionFadeBlack) options.Add("fadeblack");
        if (preset.TransitionDissolve) options.Add("fade");
        if (preset.TransitionPush) options.Add("slide");
        if (preset.TransitionSlide) options.Add("cover");
        if (preset.TransitionZoom) options.Add("zoomin");

        var name = options[random.Next(options.Count)];
        if (name is "slide" or "cover")
            name += random.Next(4) switch { 0 => "left", 1 => "right", 2 => "up", _ => "down" };
        return name;
    }

    /// <summary>用正式编码参数试编几帧，避免试编码通过而正式参数（profile、码控、B 帧）在这张卡上不被支持。</summary>
    public static IReadOnlyList<string> BuildProbeArguments(VideoDedupPreset preset, string videoEncoder)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error" };
        var threads = VideoDedupCpuBudget.ThreadsFor(Environment.ProcessorCount, IsHardwareEncoder(videoEncoder));
        AppendFilterThreadLimits(args, threads);
        args.AddRange([
            "-f", "lavfi", "-i", "testsrc=size=1080x1920:rate=30:duration=0.3",
            "-frames:v", "5", "-threads:v", threads.EncoderThreads.ToString(CultureInfo.InvariantCulture),
        ]);
        AppendEncoder(args, preset, videoEncoder, includeAudio: false);
        args.AddRange(["-f", "null", "-"]);
        return args;
    }

    private static void AppendEncoder(
        List<string> args,
        VideoDedupPreset preset,
        string videoEncoder,
        bool includeAudio,
        bool hardwareFrames = false,
        double? videoBitrateMbps = null,
        int? softwareThreads = null)
    {
        var rate = preset.Fps.ToString(CultureInfo.InvariantCulture);
        args.AddRange(["-r", rate, "-c:v", videoEncoder]);
        var qsv = videoEncoder.Contains("qsv", StringComparison.OrdinalIgnoreCase);
        var target = videoBitrateMbps ?? preset.VideoBitrateMbps;
        if (videoEncoder.Contains("nvenc", StringComparison.OrdinalIgnoreCase))
            AppendNvenc(args, preset, target);
        else if (videoEncoder.Contains("amf", StringComparison.OrdinalIgnoreCase))
            AppendAmf(args, preset, target);
        else if (qsv)
            AppendQsv(args, preset, target);
        else if (videoEncoder.Contains("videotoolbox", StringComparison.OrdinalIgnoreCase))
            AppendVideoToolbox(args, preset, target);
        else
            AppendSoftwareVideo(args, preset, videoEncoder, target, softwareThreads);
        // QSV 只接收 NV12，直接给 yuv420p 会被拒或多一次隐式转换。
        if (!hardwareFrames)
            args.AddRange(["-pix_fmt", qsv ? "nv12" : "yuv420p"]);
        if (IsHevcEncoder(videoEncoder))
            args.AddRange(["-tag:v", "hvc1"]);

        if (!includeAudio)
            return;

        var bitrate = preset.AudioBitrateKbps > 0 ? preset.AudioBitrateKbps : 128;
        args.AddRange(["-c:a", "aac", "-b:a", $"{bitrate.ToString(CultureInfo.InvariantCulture)}k"]);
    }

    internal static bool UsesSourceVideoBitrate(VideoDedupPreset preset) => preset.UseSourceVideoBitrate && !IsCrf(preset);

    internal static double ResolveVideoBitrate(VideoDedupPreset preset, VideoDedupProbe probe) =>
        UsesSourceVideoBitrate(preset) && probe.VideoBitrateBps > 0
            ? probe.VideoBitrateBps / 1_000_000d
            : preset.VideoBitrateMbps;

    internal static (double Mbps, bool UsesFallback) ResolveVideoBitrate(
        VideoDedupPreset preset, IReadOnlyList<VideoDedupClip> clips, IReadOnlyList<VideoDedupSlice> slices)
    {
        if (!UsesSourceVideoBitrate(preset))
            return (preset.VideoBitrateMbps, false);

        double totalSeconds = 0;
        double weightedMbps = 0;
        var usesFallback = false;
        foreach (var slice in slices)
        {
            if ((uint)slice.ClipIndex >= (uint)clips.Count || slice.Length <= 0)
                continue;
            var probe = clips[slice.ClipIndex].Probe;
            usesFallback |= probe.VideoBitrateBps <= 0;
            weightedMbps += ResolveVideoBitrate(preset, probe) * slice.Length;
            totalSeconds += slice.Length;
        }

        return totalSeconds > 0 ? (weightedMbps / totalSeconds, usesFallback) : (preset.VideoBitrateMbps, true);
    }

    private static void AppendNvenc(List<string> args, VideoDedupPreset preset, double target)
    {
        var bitrate = BitrateToken(target);
        var buffer = BufferToken(target);
        args.AddRange(["-preset", "p2", "-gpu", "any", "-profile:v", "main", "-rc-lookahead", "0", "-bf", "3", "-b_ref_mode", "middle"]);
        if (IsCrf(preset))
            args.AddRange(["-rc", "vbr", "-cq", preset.Crf.ToString(CultureInfo.InvariantCulture), "-b:v", "0"]);
        else if (IsCbr(preset))
            args.AddRange(["-rc", "cbr", "-b:v", bitrate, "-maxrate", bitrate, "-minrate", bitrate, "-bufsize", buffer]);
        else
            args.AddRange(["-rc", "vbr", "-b:v", bitrate, "-maxrate", MaxRateToken(target), "-bufsize", buffer]);
    }

    private static void AppendAmf(List<string> args, VideoDedupPreset preset, double target)
    {
        var bitrate = BitrateToken(target);
        var buffer = BufferToken(target);
        args.AddRange(["-usage", "transcoding", "-quality", "speed", "-profile:v", "main"]);
        if (IsCrf(preset))
        {
            // AMF 的固定 QP 比 x264 同数值的 CRF 码率高约一倍，I 帧 +2、P/B 帧 +4 后接近同等体积。
            var qpI = Math.Clamp(preset.Crf + 2, 0, 51).ToString(CultureInfo.InvariantCulture);
            var qpP = Math.Clamp(preset.Crf + 4, 0, 51).ToString(CultureInfo.InvariantCulture);
            args.AddRange(["-rc", "cqp", "-qp_i", qpI, "-qp_p", qpP, "-qp_b", qpP]);
        }
        else if (IsCbr(preset))
            args.AddRange(["-rc", "cbr", "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", buffer, "-filler_data", "1"]);
        else
            args.AddRange(["-rc", "vbr_peak", "-b:v", bitrate, "-maxrate", MaxRateToken(target), "-bufsize", buffer]);
    }

    private static void AppendQsv(List<string> args, VideoDedupPreset preset, double target)
    {
        args.AddRange(["-profile:v", "main", "-preset", "veryfast"]);
        if (IsCrf(preset))
        {
            args.AddRange(["-global_quality", preset.Crf.ToString(CultureInfo.InvariantCulture)]);
            return;
        }

        var bitrate = BitrateToken(target);
        args.AddRange([
            "-b:v", bitrate,
            "-maxrate", IsCbr(preset) ? bitrate : MaxRateToken(target),
            "-bufsize", BufferToken(target),
        ]);
    }

    private static void AppendVideoToolbox(List<string> args, VideoDedupPreset preset, double target)
    {
        if (IsCrf(preset))
            args.AddRange(["-q:v", preset.Crf.ToString(CultureInfo.InvariantCulture)]);
        else
            args.AddRange(["-b:v", BitrateToken(target), "-maxrate", IsCbr(preset) ? BitrateToken(target) : MaxRateToken(target), "-bufsize", BufferToken(target)]);
    }

    private static void AppendSoftwareVideo(List<string> args, VideoDedupPreset preset, string videoEncoder, double target, int? softwareThreads)
    {
        var hevc = IsHevcEncoder(videoEncoder);
        args.AddRange(["-profile:v", "main", "-preset", "veryfast"]);
        var bitrate = BitrateToken(target);
        if (IsCrf(preset))
            args.AddRange(["-crf", preset.Crf.ToString(CultureInfo.InvariantCulture)]);
        else if (IsCbr(preset))
            args.AddRange(["-b:v", bitrate, "-minrate", bitrate, "-maxrate", bitrate, "-bufsize", bitrate]);
        else
            args.AddRange(["-b:v", bitrate, "-maxrate", MaxRateToken(target), "-bufsize", BufferToken(target)]);
        var threads = softwareThreads ?? VideoDedupCpuBudget.ThreadsFor(Environment.ProcessorCount, hardwareEncoder: false).EncoderThreads;
        if (hevc)
            args.AddRange(["-x265-params", $"log-level=error:pools={threads.ToString(CultureInfo.InvariantCulture)}"]);
        else
            args.AddRange(["-x264-params", $"threads={threads.ToString(CultureInfo.InvariantCulture)}:lookahead-threads=1"]);
    }

    private static void AppendFilterThreadLimits(List<string> args, VideoDedupCpuBudget.EncodeThreads threads)
    {
        var filter = threads.FilterThreads.ToString(CultureInfo.InvariantCulture);
        args.AddRange([
            "-filter_threads", filter,
            "-filter_complex_threads", filter,
        ]);
    }

    internal static bool IsHardwareEncoder(string videoEncoder) =>
        videoEncoder.Contains("nvenc", StringComparison.OrdinalIgnoreCase) ||
        videoEncoder.Contains("amf", StringComparison.OrdinalIgnoreCase) ||
        videoEncoder.Contains("qsv", StringComparison.OrdinalIgnoreCase) ||
        videoEncoder.Contains("videotoolbox", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHevcEncoder(string videoEncoder) =>
        videoEncoder.Contains("265", StringComparison.OrdinalIgnoreCase) ||
        videoEncoder.Contains("hevc", StringComparison.OrdinalIgnoreCase);

    private static bool IsCrf(VideoDedupPreset preset) =>
        string.Equals(preset.BitrateMode, VideoDedupPreset.BitrateCrf, StringComparison.Ordinal);

    private static bool IsCbr(VideoDedupPreset preset) =>
        string.Equals(preset.BitrateMode, VideoDedupPreset.BitrateCbr, StringComparison.Ordinal);

    private static string BitrateToken(double target) => KbpsToken(target * 1000);

    private static string MaxRateToken(double target) => KbpsToken(target * 1450);

    private static string BufferToken(double target) => KbpsToken(target * 2000);

    private static string KbpsToken(double kbps) =>
        $"{Math.Max(1, Math.Round(kbps)).ToString("0", CultureInfo.InvariantCulture)}k";

    private static string BuildFilterComplex(
        VideoDedupPreset preset,
        IReadOnlyList<VideoDedupClip> clips,
        IReadOnlyList<VideoDedupSlice> slices,
        OpenedInputs opened,
        bool transitions,
        int seed,
        VideoDedupProcessorEpisode? reference)
    {
        var graph = new StringBuilder();
        var sharedFrame = SharedEpisodeFrame(clips, slices, preset);
        var hasAudio = slices.All(slice => clips[slice.ClipIndex].Probe.HasAudio);
        for (var i = 0; i < slices.Count; i++)
        {
            var slice = slices[i];
            var clip = clips[slice.ClipIndex];
            var input = opened.SliceInput[i].ToString(CultureInfo.InvariantCulture);
            var label = i.ToString(CultureInfo.InvariantCulture);
            var video = BuildVideoFilter(clip, slice, preset, opened.Origin[i], sharedFrame, timelineSegment: true);
            if (video.Length == 0)
                video = "setpts=PTS-STARTPTS";
            graph.Append($"[{input}:v]{video},format=yuv420p,settb=AVTB[v{label}];");
            if (hasAudio)
            {
                var audio = BuildAudioFilter(clip, slice, preset, opened.Origin[i], timelineSegment: true);
                if (audio.Length == 0)
                    audio = "asetpts=PTS-STARTPTS";
                graph.Append($"[{input}:a]{audio}[a{label}];");
            }
        }

        if (!transitions)
        {
            for (var i = 0; i < slices.Count; i++)
                graph.Append($"[v{i.ToString(CultureInfo.InvariantCulture)}]");
            graph.Append($"concat=n={slices.Count.ToString(CultureInfo.InvariantCulture)}:v=1:a=0[vout]");
            if (hasAudio)
            {
                graph.Append(';');
                for (var i = 0; i < slices.Count; i++)
                    graph.Append($"[a{i.ToString(CultureInfo.InvariantCulture)}]");
                graph.Append($"concat=n={slices.Count.ToString(CultureInfo.InvariantCulture)}:v=0:a=1[ajoin]");
                AppendTimelineAudio(graph, preset, reference?.OutputSeconds);
            }

            return graph.ToString();
        }

        var videoLabel = "v0";
        var audioLabel = "a0";
        var elapsed = slices[0].Length;
        for (var i = 1; i < slices.Count; i++)
        {
            if (graph[^1] != ';')
                graph.Append(';');
            var (name, duration) = reference?.Transitions[i - 1] ?? Junction(preset, slices, seed, i);
            var index = i.ToString(CultureInfo.InvariantCulture);
            var nextVideo = i == slices.Count - 1 ? "vout" : $"vx{index}";
            var videoJoin = duration > 0
                ? $"xfade=transition={name}:duration={Num(duration)}:offset={Num(Math.Max(0, elapsed - duration))}"
                : $"concat=n=2:v=1:a=0,fps={preset.Fps.ToString(CultureInfo.InvariantCulture)},settb=AVTB";
            graph.Append($"[{videoLabel}][v{index}]{videoJoin}[{nextVideo}]");
            videoLabel = nextVideo;
            if (hasAudio)
            {
                var nextAudio = i == slices.Count - 1 ? "ajoin" : $"ax{index}";
                var audioJoin = duration > 0 ? $"acrossfade=d={Num(duration)}:c1=tri:c2=tri" : "concat=n=2:v=0:a=1";
                graph.Append($";[{audioLabel}][a{index}]{audioJoin}[{nextAudio}]");
                audioLabel = nextAudio;
            }
            elapsed += slices[i].Length - duration;
        }

        if (hasAudio)
            AppendTimelineAudio(graph, preset, reference?.OutputSeconds);
        return graph.ToString();
    }

    internal readonly record struct UploadFrame(int Width, int Height, bool Scaled);

    private static VideoDedupTransition Junction(
        VideoDedupPreset preset, IReadOnlyList<VideoDedupSlice> slices, int seed, int index)
    {
        var random = new Random(unchecked(seed + index * 397));
        var name = PickTransition(preset, random);
        var requested = random.Next(300, 601) / 1000d * preset.SpeedFactor;
        var available = Math.Min(slices[index - 1].Length, slices[index].Length) / 3;
        var duration = Math.Min(requested, available);
        return new VideoDedupTransition(name, duration * preset.Fps >= 1 ? duration : 0);
    }

    internal static int EpisodeSeed(string path, int index) =>
        Hash(Path.GetFileName(path), index.ToString(CultureInfo.InvariantCulture), 17);

    internal static UploadFrame ResolveUploadFrame(VideoDedupProbe source, VideoDedupPreset preset)
    {
        var width = source.Width;
        if (preset.KeepsOriginalResolution &&
            source.Format is { HasDisplayTransform: false } format &&
            VideoDedupSourceFormat.TryReadRatio(format.SampleAspectRatio, ':', out var numerator, out var denominator))
        {
            var displayWidth = width * (double)numerator / denominator;
            // Keep the coded raster when the difference fits inside one chroma-aligned pixel pair.
            if (Math.Abs(displayWidth - width) >= 2 && displayWidth is >= 2 and <= int.MaxValue - 1)
                width = RoundEven(displayWidth);
        }

        var frame = ResolveUploadFrame(width, source.Height, preset);
        return frame with { Scaled = frame.Scaled || width != source.Width };
    }

    internal static UploadFrame ResolveUploadFrame(int sourceWidth, int sourceHeight, VideoDedupPreset preset)
    {
        var widthRatio = 1 - (preset.CropLeftPercent + preset.CropRightPercent) / 100d;
        var heightRatio = 1 - (preset.CropTopPercent + preset.CropBottomPercent) / 100d;
        var croppedWidth = CroppedEven(sourceWidth, widthRatio);
        var croppedHeight = CroppedEven(sourceHeight, heightRatio);
        if (croppedWidth <= 0 || croppedHeight <= 0)
            return default;

        var portrait = croppedHeight >= croppedWidth;
        if (!preset.KeepsOriginalResolution)
        {
            var targetWidth = portrait ? preset.PortraitWidth : preset.PortraitHeight;
            var targetHeight = portrait ? preset.PortraitHeight : preset.PortraitWidth;
            if (targetWidth <= 0 || targetHeight <= 0 || Math.Min(targetWidth, targetHeight) < TikTokVideoConstraints.MinShortSide)
            {
                targetWidth = portrait ? TikTokVideoConstraints.UploadPortraitWidth : TikTokVideoConstraints.UploadPortraitHeight;
                targetHeight = portrait ? TikTokVideoConstraints.UploadPortraitHeight : TikTokVideoConstraints.UploadPortraitWidth;
            }

            targetWidth = Even(targetWidth);
            targetHeight = Even(targetHeight);
            return new UploadFrame(targetWidth, targetHeight, targetWidth != croppedWidth || targetHeight != croppedHeight);
        }

        return new UploadFrame(croppedWidth, croppedHeight, false);
    }

    /// <summary>
    /// 同一集里各段成片尺寸不一致时，转场和拼接都要求宽高相同。
    /// 返回这一集统一使用的标准画面；尺寸已经一致时返回空，单段保持各自的尺寸。
    /// </summary>
    internal static UploadFrame? SharedEpisodeFrame(
        IReadOnlyList<VideoDedupClip> clips,
        IReadOnlyList<VideoDedupSlice> slices,
        VideoDedupPreset preset)
    {
        if (slices.Count < 2)
            return null;

        UploadFrame first = default;
        var haveFrame = false;
        var distinct = false;
        var portraitVotes = 0;
        var landscapeVotes = 0;
        foreach (var slice in slices)
        {
            var probe = clips[slice.ClipIndex].Probe;
            var frame = ResolveUploadFrame(probe, preset);
            if (frame.Width <= 0 || frame.Height <= 0)
                continue;
            if (!haveFrame)
            {
                first = frame;
                haveFrame = true;
            }
            else if (first.Width != frame.Width || first.Height != frame.Height)
            {
                distinct = true;
            }

            if (frame.Height >= frame.Width)
                portraitVotes++;
            else
                landscapeVotes++;
        }

        if (!distinct)
            return null;

        var portrait = portraitVotes > landscapeVotes ||
                       (portraitVotes == landscapeVotes && first.Height >= first.Width);
        return portrait
            ? new UploadFrame(TikTokVideoConstraints.UploadPortraitWidth, TikTokVideoConstraints.UploadPortraitHeight, true)
            : new UploadFrame(TikTokVideoConstraints.UploadPortraitHeight, TikTokVideoConstraints.UploadPortraitWidth, true);
    }

    private static int CroppedEven(int source, double ratio)
    {
        if (source <= 0 || ratio <= 0)
            return 0;
        return (int)(Math.Truncate(source * ratio / 2d) * 2d);
    }

    private static int Even(int value) => value <= 0 ? 0 : value - (value % 2);

    private static int RoundEven(double value) =>
        (int)Math.Round(Math.Min(value, int.MaxValue - 1d) / 2, MidpointRounding.AwayFromZero) * 2;

    private static string BuildVideoFilter(
        VideoDedupClip clip,
        VideoDedupSlice slice,
        VideoDedupPreset preset,
        double originSeconds,
        UploadFrame? sharedFrame = null,
        bool reduceFramesBeforeScaling = false,
        bool timelineSegment = false,
        bool skipFrameRate = false)
    {
        var filters = new List<string>();
        var start = slice.StartSeconds - originSeconds;
        var end = slice.EndSeconds - originSeconds;
        var limit = Math.Max(0, clip.Probe.DurationSeconds - originSeconds);
        if (start > 0.001 || end < limit - 0.001)
            filters.Add($"trim=start={Num(start)}:end={Num(end)},setpts=PTS-STARTPTS");

        if (preset.CropTopPercent + preset.CropBottomPercent + preset.CropLeftPercent + preset.CropRightPercent > 0)
        {
            var width = 1 - (preset.CropLeftPercent + preset.CropRightPercent) / 100d;
            var height = 1 - (preset.CropTopPercent + preset.CropBottomPercent) / 100d;
            filters.Add(
                $"crop=trunc(iw*{Num(width)}/2)*2:trunc(ih*{Num(height)}/2)*2:trunc(iw*{Num(preset.CropLeftPercent / 100d)}/2)*2:trunc(ih*{Num(preset.CropTopPercent / 100d)}/2)*2");
        }

        var effects = preset.Effects ?? new VideoDedupEffects();
        filters.AddRange(VideoDedupEffectFilters.CompositionFilters(effects, VideoDedupEffectFilters.CompositionSeed(clip.Path)));

        var frame = sharedFrame ?? ResolveUploadFrame(clip.Probe, preset);
        var downsampleBeforeScale = reduceFramesBeforeScaling && frame.Scaled
            && clip.Probe.AverageFramesPerSecond * preset.SpeedFactor > preset.Fps;
        if (downsampleBeforeScale)
            AppendFrameRateFilters(filters, preset);

        if (sharedFrame is not null || frame.Scaled || effects.ReframeEnabled && effects.ReframeKeepPercent < 100)
        {
            filters.Add(
                $"scale={frame.Width.ToString(CultureInfo.InvariantCulture)}:{frame.Height.ToString(CultureInfo.InvariantCulture)}:flags=bicubic");
        }

        // Crop and scale can produce a SAR too large for the encoder's bitstream fields.
        filters.Add("setsar=1");
        filters.Add("format=yuv420p,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709");

        if (timelineSegment)
            filters.Add($"fps={preset.Fps.ToString(CultureInfo.InvariantCulture)}");
        else if (!downsampleBeforeScale && !skipFrameRate)
            AppendFrameRateFilters(filters, preset);
        return string.Join(",", filters);
    }

    private static void AppendFrameRateFilters(List<string> filters, VideoDedupPreset preset)
    {
        // Convert frame rate after changing speed so the FPS filter sees the final timestamps.
        if (Math.Abs(preset.SpeedFactor - 1) > 0.0001)
            filters.Add($"setpts=PTS/{Num(preset.SpeedFactor)}");
        filters.Add($"fps={preset.Fps.ToString(CultureInfo.InvariantCulture)}");
    }

    private static string AppendTimelineVideo(
        StringBuilder graph, string input, VideoDedupPreset preset, ulong seed, int dropFrames,
        bool afterJoin, double? outputSeconds)
    {
        var filter = FinalizeTimelineVideo(preset, seed, dropFrames, afterJoin);
        if (outputSeconds is double seconds)
            filter = CombineFilters(filter, ReferenceVideoLength(seconds, preset.Fps));
        if (filter.Length == 0)
            return input;
        graph.Append($";[{input}]{filter}[vfinal]");
        return "vfinal";
    }

    private static string FinalizeTimelineVideo(VideoDedupPreset preset, ulong seed, int dropFrames, bool afterJoin)
    {
        var filters = new List<string>();
        if (afterJoin)
            AppendFrameRateFilters(filters, preset);
        if (dropFrames > 0)
        {
            filters.Add(FrameDropFilter(preset.FrameDropPercent, seed, dropFrames));
            if (afterJoin)
                filters.Add($"fps={preset.Fps.ToString(CultureInfo.InvariantCulture)}:eof_action=pass");
            else
                AppendFrameRateFilters(filters, preset);
        }
        return string.Join(",", filters);
    }

    private static void AppendTimelineAudio(StringBuilder graph, VideoDedupPreset preset, double? outputSeconds)
    {
        var tempo = Math.Abs(preset.SpeedFactor - 1) > 0.0001 ? BuildAtempo(preset.SpeedFactor) : "anull";
        if (outputSeconds is double seconds)
            tempo = CombineFilters(tempo, ReferenceAudioLength(seconds));
        graph.Append($";[ajoin]{tempo}[aout]");
    }

    private static void AppendSingleAudio(
        List<string> args,
        VideoDedupClip clip,
        VideoDedupSlice slice,
        VideoDedupPreset preset,
        double originSeconds,
        double? outputSeconds = null)
    {
        if (!clip.Probe.HasAudio)
        {
            args.Add("-an");
            return;
        }

        var audio = BuildAudioFilter(clip, slice, preset, originSeconds);
        if (outputSeconds is double seconds)
            audio = CombineFilters(audio, ReferenceAudioLength(seconds));
        if (audio.Length > 0)
            args.AddRange(["-af", audio]);
    }

    private static string ReferenceVideoLength(double seconds, int fps) =>
        FormattableString.Invariant($"tpad=stop_mode=clone:stop_duration=0.25,trim=end_frame={Math.Ceiling(seconds * fps)}");

    private static string ReferenceAudioLength(double seconds) =>
        FormattableString.Invariant($"apad=pad_dur=0.25,atrim=end_sample={Math.Round(seconds * 48000)}");

    private static string CombineFilters(string left, string right)
    {
        if (left.Length == 0)
            return right;
        if (right.Length == 0)
            return left;
        return left + "," + right;
    }

    private static string BuildAudioFilter(
        VideoDedupClip clip, VideoDedupSlice slice, VideoDedupPreset preset, double originSeconds, bool timelineSegment = false)
    {
        var filters = new List<string>();
        var start = slice.StartSeconds - originSeconds;
        var end = slice.EndSeconds - originSeconds;
        var limit = Math.Max(0, clip.Probe.DurationSeconds - originSeconds);
        if (start > 0.001 || end < limit - 0.001)
            filters.Add($"atrim=start={Num(start)}:end={Num(end)},asetpts=PTS-STARTPTS");
        filters.Add("aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo");

        if (!timelineSegment && Math.Abs(preset.SpeedFactor - 1) > 0.0001)
            filters.Add(BuildAtempo(preset.SpeedFactor));

        if (Math.Abs(preset.AudioLowGainDb) > 0.01)
            filters.Add($"equalizer=f=100:t=q:w=1:g={Num(preset.AudioLowGainDb)}");
        if (Math.Abs(preset.AudioMidGainDb) > 0.01)
            filters.Add($"equalizer=f=1000:t=q:w=1:g={Num(preset.AudioMidGainDb)}");
        if (Math.Abs(preset.AudioHighGainDb) > 0.01)
            filters.Add($"equalizer=f=8000:t=q:w=1:g={Num(preset.AudioHighGainDb)}");
        return string.Join(",", filters);
    }

    private static string BuildAtempo(double factor)
    {
        var filters = new List<string>();
        var remaining = factor;
        while (remaining < 0.5)
        {
            filters.Add("atempo=0.5");
            remaining /= 0.5;
        }

        while (remaining > 2)
        {
            filters.Add("atempo=2.0");
            remaining /= 2;
        }

        filters.Add($"atempo={Num(remaining)}");
        return string.Join(",", filters);
    }

    private static int Hash(string left, string right, int seed)
    {
        var text = left + "|" + right + "|" + seed.ToString(CultureInfo.InvariantCulture);
        unchecked
        {
            var hash = 17;
            foreach (var ch in text)
                hash = hash * 31 + ch;
            return hash;
        }
    }

    /// <summary>
    /// 切点离开片头超过 1 秒时，先快进到切点再按相对时间裁切。
    /// 同一原片的两个切点各开一路输入，避免共用一个跳转位置。
    /// </summary>
    private static OpenedInputs OpenInputs(IReadOnlyList<VideoDedupSlice> slices)
    {
        var inputs = new List<OpenedInput>();
        var sliceInput = new int[slices.Count];
        var origin = new double[slices.Count];
        for (var i = 0; i < slices.Count; i++)
        {
            var slice = slices[i];
            var seek = slice.StartSeconds >= 1d ? slice.StartSeconds : 0d;
            var index = -1;
            for (var slot = 0; slot < inputs.Count; slot++)
            {
                if (inputs[slot].ClipIndex == slice.ClipIndex && Math.Abs(inputs[slot].SeekSeconds - seek) < 0.001)
                {
                    index = slot;
                    break;
                }
            }

            if (index < 0)
            {
                index = inputs.Count;
                var read = seek > 0 ? slice.Length + 1d : 0d;
                inputs.Add(new OpenedInput(slice.ClipIndex, seek, read));
            }
            else if (seek > 0)
            {
                var read = Math.Max(inputs[index].ReadSeconds, slice.EndSeconds - seek + 1d);
                inputs[index] = inputs[index] with { ReadSeconds = read };
            }

            sliceInput[i] = index;
            origin[i] = seek;
        }

        return new OpenedInputs(inputs, sliceInput, origin);
    }

    private static string Num(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private readonly record struct OpenedInput(int ClipIndex, double SeekSeconds, double ReadSeconds);

    private readonly record struct OpenedInputs(List<OpenedInput> Inputs, int[] SliceInput, double[] Origin);
}
