using System.Runtime.InteropServices;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services.VideoDedup;

public static class MacHybridTranscoding
{
    internal static bool SupportsMachine(bool mac, Architecture process) => mac && process == Architecture.Arm64;
    public static bool Supported => SupportsMachine(OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture);
    private static string OptInPath => Path.Combine(AppPaths.DataRoot, "mac-hybrid-transcode.enabled");
    public static bool Enabled => Supported && File.Exists(OptInPath);

    public static void SetEnabled(bool enabled)
    {
        if (!Supported) return;
        if (enabled)
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            using var marker = File.Open(OptInPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        }
        else if (File.Exists(OptInPath))
            File.Delete(OptInPath);
    }

    internal static bool ShouldUse(bool tikTok, string encoder, VideoDedupPreset preset,
        IReadOnlyList<VideoDedupClip> clips, IReadOnlyList<VideoDedupSlice> slices)
    {
        // Slot indices are unique across all series and accounts until FFmpeg exits.
        if (!tikTok || !Supported || VideoDedupCpuBudget.CurrentLane != 3 ||
            encoder != "h264_videotoolbox" || preset.EncodingPreference != VideoDedupPreset.EncodingHardwareFirst ||
            preset.BitrateMode != VideoDedupPreset.BitrateVbr || VideoDedupEncodeGate.ReadUsage() != (4, 4) || !Enabled)
            return false;
        var frame = VideoDedupPlanner.SharedEpisodeFrame(clips, slices, preset) ??
            VideoDedupPlanner.ResolveUploadFrame(clips[slices[0].ClipIndex].Probe, preset);
        return (frame.Width, frame.Height) is (1080, 1920) or (1920, 1080);
    }
}
