namespace TikTokPublisher.Core.Services.VideoDedup;

public static class MacMetalTransitions
{
    public static bool Supported => OperatingSystem.IsMacOSVersionAtLeast(26) && MacHybridTranscoding.Supported;
    internal static string Helper => Path.Combine(AppPaths.DataRoot, "tools", "metal4-v1", "ffmpeg");
    private static string Marker => Path.Combine(AppPaths.DataRoot, "mac-metal4-transitions.enabled");
    public static bool Enabled => Supported && File.Exists(Marker);

    public static void SetEnabled(bool value)
    {
        if (!Supported) return;
        if (value)
        {
            if (!File.Exists(Helper))
                throw new IOException("未安装本机 Metal 4 工具，请先运行 bash tools/MacMetalTransitions/build.sh。");
            Directory.CreateDirectory(AppPaths.DataRoot);
            using var marker = File.Open(Marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        }
        else if (File.Exists(Marker)) File.Delete(Marker);
    }
}
