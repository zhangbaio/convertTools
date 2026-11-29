using System.Diagnostics;

namespace PlatformPublisher.Desktop.Services;

internal static class PlatformFileManager
{
    public static void RevealFile(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
            return;
        }
        var info = new ProcessStartInfo { FileName = OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open" };
        if (OperatingSystem.IsMacOS()) info.ArgumentList.Add("-R");
        info.ArgumentList.Add(OperatingSystem.IsMacOS() ? full : Path.GetDirectoryName(full)!);
        Process.Start(info);
    }
}
