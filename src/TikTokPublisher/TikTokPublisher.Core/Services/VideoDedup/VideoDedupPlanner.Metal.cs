using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal static partial class VideoDedupPlanner
{
    internal static bool MetalOutputMatches(VideoDedupPreset preset, IReadOnlyList<VideoDedupClip> clips,
        IReadOnlyList<VideoDedupSlice> slices, int seed, VideoDedupProbe output)
    {
        var source = clips[slices[0].ClipIndex].Probe;
        var expected = PredictedOutputSeconds(slices, preset, seed);
        var tolerance = 0.20 + slices.Count * 2d / preset.Fps;
        return output.Format is
        {
            Codec: "h264", PixelFormat: "yuv420p", Range: "tv", ColorSpace: "bt709",
            Transfer: "bt709", Primaries: "bt709"
        } &&
               output.Width == source.Width && output.Height == source.Height && output.HasAudio == source.HasAudio &&
               Math.Abs(output.AverageFramesPerSecond - preset.Fps) < 0.02 &&
               Math.Abs(output.VideoDuration - expected) <= tolerance &&
               (!source.HasAudio || Math.Abs(output.AudioDuration - output.VideoDuration) <= tolerance);
    }

    internal static IReadOnlyList<string>? MetalArguments(VideoDedupPreset preset, IReadOnlyList<VideoDedupClip> clips,
        IReadOnlyList<VideoDedupSlice> slices, string output, int seed, bool software)
    {
        if (!CanTransition(preset, slices) || preset.FrameDropPercent > 0 ||
            Math.Abs(preset.SpeedFactor - 1) > 0.0001 || preset.EncodingPreference != VideoDedupPreset.EncodingHardwareFirst ||
            preset.VideoCodec is not (VideoDedupPreset.CodecDefault or VideoDedupPreset.CodecH264) ||
            preset.BitrateMode != VideoDedupPreset.BitrateVbr || VideoDedupEffectFilters.NeedsGraph(preset))
            return null;
        VideoDedupEffectFilters.Validate(preset);
        var effects = preset.Effects ?? new VideoDedupEffects();
        var strength = effects.NaturalColorStrength;
        // Do not drop a LUT, overlay, tone curve, sharpening pass, etc. to gain eligibility.
        var supportedEffects = new VideoDedupPreset { Effects = new() { NaturalColorStrength = strength } };
        if (VideoDedupEffectFilters.CompositionFilters(effects, 0).Any() ||
            VideoDedupEffectFilters.LinearFilters(preset) != VideoDedupEffectFilters.LinearFilters(supportedEffects))
            return null;
        var first = clips[slices[0].ClipIndex].Probe;
        if ((first.Width, first.Height) is not ((1080, 1920) or (1920, 1080))) return null;
        foreach (var slice in slices)
        {
            var source = clips[slice.ClipIndex].Probe;
            var frame = ResolveUploadFrame(source, preset);
            if (source.Format is not { IsSupported: true } || source.HasAudio != first.HasAudio ||
                (source.Width, source.Height) != (first.Width, first.Height) ||
                (frame.Width, frame.Height) != (first.Width, first.Height))
                return null;
        }

        var junctions = Enumerable.Range(1, slices.Count - 1).Select(i => Junction(preset, slices, seed, i)).ToArray();
        if (junctions.Any(j => j.Duration <= 0 || j.Name is not ("slideleft" or "fade"))) return null;
        var opened = OpenInputs(slices);
        var args = new List<string> { "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-filter_complex_threads", "1" };
        foreach (var input in opened.Inputs)
        {
            args.AddRange(["-hwaccel", "videotoolbox", "-hwaccel_output_format", "videotoolbox_vld", "-threads:v", "1"]);
            if (input.SeekSeconds > 0.001) args.AddRange(["-ss", Num(input.SeekSeconds), "-t", Num(input.ReadSeconds)]);
            args.AddRange(["-i", clips[input.ClipIndex].Path]);
        }
        var graph = new List<string>();
        for (var i = 0; i < slices.Count; i++)
        {
            var slice = slices[i];
            var clip = clips[slice.ClipIndex];
            var input = opened.SliceInput[i];
            var origin = opened.Origin[i];
            var filters = new List<string>();
            if (slice.StartSeconds - origin > 0.001 || slice.EndSeconds < clip.Probe.DurationSeconds - 0.001)
                filters.Add($"trim=start={Num(slice.StartSeconds - origin)}:end={Num(slice.EndSeconds - origin)},setpts=PTS-STARTPTS");
            AppendFrameRateFilters(filters, preset);
            filters.Add("settb=AVTB");
            graph.Add($"[{input}:v]{string.Join(",", filters)}[v{i}]");
            if (first.HasAudio) graph.Add($"[{input}:a]{BuildAudioFilter(clip, slice, preset, origin)}[a{i}]");
        }
        var width = CroppedEven(first.Width, 1 - (preset.CropLeftPercent + preset.CropRightPercent) / 100d);
        var height = CroppedEven(first.Height, 1 - (preset.CropTopPercent + preset.CropBottomPercent) / 100d);
        var x = CroppedEven(first.Width, preset.CropLeftPercent / 100d);
        var y = CroppedEven(first.Height, preset.CropTopPercent / 100d);
        if (width < 2 || height < 2 || x + width > first.Width || y + height > first.Height) return null;
        var elapsed = slices[0].Length;
        string video = "v0", audio = "a0";
        for (var i = 1; i < slices.Count; i++)
        {
            var (name, duration) = junctions[i - 1];
            var final = i == slices.Count - 1;
            var tail = !final ? "" : ",setsar=1,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709"
                + (software ? ",hwdownload,format=nv12,format=yuv420p" : "");
            graph.Add(FormattableString.Invariant($"[{video}][v{i}]tttransition=mode={(name == "fade" ? 2 : 1)}:duration={Num(duration)}:offset={Num(Math.Max(0, elapsed - duration))}:x={x}:y={y}:w={width}:h={height}:prepared={(i > 1 ? 1 : 0)}:strength={Num(final ? strength / 100d : 0)}{tail}[vx{i}]"));
            if (first.HasAudio) graph.Add($"[{audio}][a{i}]acrossfade=d={Num(duration)}:c1=tri:c2=tri[ax{i}]");
            video = $"vx{i}"; audio = $"ax{i}";
            elapsed += slices[i].Length - duration;
        }
        args.AddRange(["-filter_complex", string.Join(";", graph), "-map", $"[{video}]"]);
        if (first.HasAudio) args.AddRange(["-map", $"[{audio}]"]); else args.Add("-an");
        args.AddRange(["-threads:v", software ? "2" : "1"]);
        AppendEncoder(args, preset, software ? "libx264" : "h264_videotoolbox", first.HasAudio,
            hardwareFrames: !software, videoBitrateMbps: ResolveVideoBitrate(preset, clips, slices).Mbps, softwareThreads: 2);
        if (!software) args.AddRange(["-pix_fmt", "videotoolbox_vld"]);
        args.AddRange(["-movflags", "+faststart", output]);
        return args;
    }
}
