using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TikTokPublisher.Core.Services;

[SupportedOSPlatform("macos")]
public static class MacPhysicalMemory
{
    public static ulong ReadTotalBytes()
    {
        nuint size = sizeof(ulong);
        return sysctlbyname("hw.memsize", out var bytes, ref size, 0, 0) == 0 && size == sizeof(ulong)
            ? bytes : 0;
    }

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern int sysctlbyname(string name, out ulong value, ref nuint size, nint newValue, nuint newSize);
}
