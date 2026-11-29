using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TikTokPublisher.Ui.Services;

[SupportedOSPlatform("macos")]
internal sealed class MacMachineResources
{
    private const string SystemLib = "/usr/lib/libSystem.B.dylib";
    private const string IoKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    // One host port and two immutable registry keys are shared for the process lifetime.
    private static readonly uint Host = mach_host_self();
    private static readonly nint StatisticsKey = CFStringCreateWithCString(0, "PerformanceStatistics", 0x08000100);
    private static readonly nint UtilizationKey = CFStringCreateWithCString(0, "Device Utilization %", 0x08000100);
    private readonly ulong _physicalBytes = ReadPhysicalBytes();
    private readonly uint[] _cpu = new uint[4];
    private readonly uint[] _vm = new uint[15];
    private SystemTimeSample? _previous;

    public MachineResourceSnapshot Read()
    {
        int? cpu = null;
        uint count = (uint)_cpu.Length;
        if (host_statistics(Host, 3 /* HOST_CPU_LOAD_INFO */, _cpu, ref count) == 0 && count >= 4)
        {
            // CpuPercent expects kernel time to include idle, as on Windows.
            var current = new SystemTimeSample(_cpu[2], (ulong)_cpu[1] + _cpu[2], (ulong)_cpu[0] + _cpu[3]);
            if (_previous is { } previous)
                cpu = MachineResourceMath.CpuPercent(previous, current);
            _previous = current;
        }

        int? memory = null;
        count = (uint)_vm.Length;
        if (_physicalBytes > 0 && host_statistics(Host, 2 /* HOST_VM_INFO */, _vm, ref count) == 0 && count >= 3)
        {
            // Free and inactive pages can be reused without swapping.
            var available = ((ulong)_vm[0] + _vm[2]) * (ulong)Environment.SystemPageSize;
            memory = (int)Math.Clamp(Math.Round(100d * (1d - (double)available / _physicalBytes)), 0, 100);
        }

        var adapters = ReadAdapters();
        return new MachineResourceSnapshot(cpu, adapters.Max(a => (int?)a.Percent), memory, adapters);
    }

    private static ulong ReadPhysicalBytes()
    {
        nuint size = sizeof(ulong);
        return sysctlbyname("hw.memsize", out var bytes, ref size, 0, 0) == 0 ? bytes : 0;
    }

    private static List<GpuAdapterLoad> ReadAdapters()
    {
        List<GpuAdapterLoad> adapters = [];
        var matching = IOServiceMatching("IOAccelerator");
        if (matching == 0 || IOServiceGetMatchingServices(0, matching, out var iterator) != 0)
            return adapters;
        try
        {
            uint service;
            while ((service = IOIteratorNext(iterator)) != 0)
            {
                try
                {
                    var stats = IORegistryEntryCreateCFProperty(service, StatisticsKey, 0, 0);
                    if (stats == 0)
                        continue;
                    try
                    {
                        if (CFGetTypeID(stats) != CFDictionaryGetTypeID())
                            continue;
                        var value = CFDictionaryGetValue(stats, UtilizationKey);
                        if (value != 0 && CFGetTypeID(value) == CFNumberGetTypeID() &&
                            CFNumberGetValue(value, 3 /* kCFNumberSInt32Type */, out int load) != 0 &&
                            load is >= 0 and <= 100)
                        {
                            adapters.Add(new GpuAdapterLoad($"gpu-{adapters.Count}", $"GPU {adapters.Count + 1}", load));
                        }
                    }
                    finally { CFRelease(stats); }
                }
                finally { IOObjectRelease(service); }
            }
        }
        finally { IOObjectRelease(iterator); }
        return adapters;
    }

    [DllImport(SystemLib)] private static extern uint mach_host_self();
    [DllImport(SystemLib)] private static extern int host_statistics(uint host, int flavor, [Out] uint[] data, ref uint count);
    [DllImport(SystemLib)] private static extern int sysctlbyname(string name, out ulong value, ref nuint size, nint newValue, nuint newSize);
    [DllImport(IoKit)] private static extern nint IOServiceMatching(string name);
    [DllImport(IoKit)] private static extern int IOServiceGetMatchingServices(uint port, nint matching, out uint iterator);
    [DllImport(IoKit)] private static extern uint IOIteratorNext(uint iterator);
    [DllImport(IoKit)] private static extern int IOObjectRelease(uint obj);
    [DllImport(IoKit)] private static extern nint IORegistryEntryCreateCFProperty(uint entry, nint key, nint allocator, uint options);
    [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(nint obj);
    [DllImport(CoreFoundation)] private static extern nuint CFDictionaryGetTypeID();
    [DllImport(CoreFoundation)] private static extern nint CFDictionaryGetValue(nint dictionary, nint key);
    [DllImport(CoreFoundation)] private static extern nuint CFNumberGetTypeID();
    [DllImport(CoreFoundation)] private static extern byte CFNumberGetValue(nint number, nint type, out int value);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint obj);
}
