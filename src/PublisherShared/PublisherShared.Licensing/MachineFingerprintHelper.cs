using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace PublisherShared.Licensing;

public static class MachineFingerprintHelper
{
    private const string WindowsFingerprintKey = @"Software\ConvertTools\DeviceIdentity";
    private static readonly object FingerprintLock = new();

    public static string GetMachineFingerprint()
    {
        var sources = new List<string>();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                var guid = key?.GetValue("MachineGuid")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(guid))
                    sources.Add(guid);
            }
            catch
            {
                // ignored
            }
        }

        sources.Add(Environment.MachineName);
        sources.Add(Environment.OSVersion.VersionString);
        var joined = string.Join("|", sources.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (joined.Length == 0)
            joined = "UNKNOWN-MACHINE";
        var fingerprint = Sha256Hex(joined);
        if (!OperatingSystem.IsWindows())
            return fingerprint;

        // Preserve the current server identity while removing the OS version from future lookups.
        var hardwareKey = GetMachineFingerprintLegacy();
        lock (FingerprintLock)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(WindowsFingerprintKey);
                if (key.GetValue(hardwareKey) is string saved && saved.Length == 64 && saved.All(Uri.IsHexDigit))
                    return saved;

                key.SetValue(hardwareKey, fingerprint, RegistryValueKind.String);
                return fingerprint;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                return hardwareKey;
            }
        }
    }

    public static string GetMachineFingerprintLegacy()
    {
        var sources = new List<string>();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                var guid = key?.GetValue("MachineGuid")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(guid))
                    sources.Add(guid);
            }
            catch
            {
                // ignored
            }
        }

        sources.Add(Environment.MachineName);
        var joined = string.Join("|", sources.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (joined.Length == 0)
            joined = "UNKNOWN-MACHINE";
        return Sha256Hex(joined);
    }

    private static string Sha256Hex(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash);
    }
}
