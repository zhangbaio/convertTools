using System.Globalization;
using System.Text;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal static partial class VideoDedupPlanner
{
    // FFmpeg's expression bitwise operations use signed integers on Windows.
    internal const int FrameMaskWidth = 30;

    internal static uint[] BuildFrameKeepMasks(double percent, ulong seed, int frames)
    {
        var masks = new uint[(frames - 1) / FrameMaskWidth + 1];
        var probability = percent / 100;
        for (var index = 0; index < frames; index++)
        {
            // The selector sends the first frame straight through and flushes the pending last frame.
            if (index == 0 || index == frames - 1 || (VideoDedupRandom.Next(ref seed) >> 11) * (1d / (1UL << 53)) >= probability)
                masks[index / FrameMaskWidth] |= 1u << (index % FrameMaskWidth);
        }
        return masks;
    }

    private static string FrameDropFilter(double percent, ulong seed, int frames)
    {
        var masks = BuildFrameKeepMasks(percent, seed, frames);
        var expression = new StringBuilder("select='gt(bitand(");
        AppendMaskLookup(expression, masks, 0, masks.Length);
        expression.Append(",pow(2,mod(n,").Append(FrameMaskWidth.ToString(CultureInfo.InvariantCulture)).Append("))),0)'");
        return FormattableString.Invariant(
            $"tpad=stop_mode=clone:stop_duration=0.25,trim=end_frame={frames},{expression}");
    }

    private static void AppendMaskLookup(StringBuilder expression, uint[] masks, int start, int end)
    {
        if (end - start == 1)
        {
            expression.Append(masks[start].ToString(CultureInfo.InvariantCulture));
            return;
        }

        var middle = start + (end - start) / 2;
        expression.Append("if(lt(n,").Append((middle * FrameMaskWidth).ToString(CultureInfo.InvariantCulture)).Append("),");
        AppendMaskLookup(expression, masks, start, middle);
        expression.Append(',');
        AppendMaskLookup(expression, masks, middle, end);
        expression.Append(')');
    }

    private static double SourceFrameRate(VideoDedupProbe probe, int fallback) =>
        double.IsFinite(probe.AverageFramesPerSecond) && probe.AverageFramesPerSecond > 0
            ? probe.AverageFramesPerSecond : fallback;

    private static int FrameCount(double frames) => Math.Max(1, checked((int)Math.Ceiling(frames - 0.00001)));
}
