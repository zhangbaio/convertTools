using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PublisherShared.Licensing;

public static class LicenseStore
{
    private static readonly byte[] StateMagic = "TUC-ACCOUNT-STATE-V1\n"u8.ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private static readonly object StateLock = new();
    private static string? _stateDirectory;
    private static readonly string LegacyTikTokStateDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tiktok_publisher");

    public static string StateDirectory => _stateDirectory ?? LegacyTikTokStateDirectory;

    public static string StatePath => Path.Combine(StateDirectory, "license_state.bin");

    public static void UseStateDirectory(string? directory) =>
        _stateDirectory = string.IsNullOrWhiteSpace(directory) ? null : directory.Trim();

    public static event Action? StateChanged;

    public static LicenseState Load()
    {
        lock (StateLock)
            return ReadState();
    }

    private static LicenseState ReadState()
    {
        if (File.Exists(StatePath))
        {
            try
            {
                return ReadEncrypted(File.ReadAllBytes(StatePath));
            }
            catch
            {
                return new LicenseState();
            }
        }

        return new LicenseState();
    }

    public static void Save(LicenseState state)
    {
        lock (StateLock)
            WriteState(state);
        NotifyStateChanged();
    }

    internal static bool TryApplyVerification(LicenseState previous, LicenseState? updated)
    {
        lock (StateLock)
        {
            var current = ReadState();
            if (current.Token != previous.Token || current.RefreshToken != previous.RefreshToken ||
                !LicenseAuthService.IsSameLoginScope(current, previous))
                return false;

            if (updated is null)
                File.Delete(StatePath);
            else
                WriteState(updated);
        }

        NotifyStateChanged();
        return true;
    }

    internal static LicenseState PrepareRefresh(LicenseState previous, string appVersion)
    {
        lock (StateLock)
        {
            var current = ReadState();
            if (current.Token != previous.Token || current.RefreshToken != previous.RefreshToken ||
                !LicenseAuthService.IsSameLoginScope(current, previous))
                throw new LicenseServiceException("软件登录已变化，请重新校验");
            if (string.IsNullOrWhiteSpace(current.RefreshRequestId))
            {
                current.RefreshRequestId = Guid.NewGuid().ToString("N");
                current.RefreshAppVersion = appVersion;
                WriteState(current);
            }
            return current;
        }
    }

    private static void WriteState(LicenseState state)
    {
        Directory.CreateDirectory(StateDirectory);
        var json = JsonSerializer.Serialize(state, JsonOptions);
        var payload = Encoding.UTF8.GetBytes(json);
        var protectedBytes = DpapiProtect(payload);
        using var stream = new MemoryStream();
        stream.Write(StateMagic);
        stream.Write(protectedBytes);
        var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, stream.ToArray());
            File.Move(temporary, StatePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static void Clear()
    {
        lock (StateLock)
        {
            if (File.Exists(StatePath))
                File.Delete(StatePath);
        }
        NotifyStateChanged();
    }

    public static string MaskLicenseKey(string licenseKey)
    {
        var text = (licenseKey ?? "").Trim();
        return text.Length <= 8 ? text : $"{text[..4]}****{text[^4..]}";
    }

    private static LicenseState ReadEncrypted(byte[] raw)
    {
        if (raw.Length <= StateMagic.Length || !raw.AsSpan(0, StateMagic.Length).SequenceEqual(StateMagic))
            return new LicenseState();
        var payload = DpapiUnprotect(raw.AsSpan(StateMagic.Length).ToArray());
        var state = JsonSerializer.Deserialize<LicenseState>(Encoding.UTF8.GetString(payload), JsonOptions)
                    ?? new LicenseState();
        if (string.IsNullOrWhiteSpace(state.LicenseKeyMasked) && !string.IsNullOrWhiteSpace(state.LicenseKey))
            state.LicenseKeyMasked = MaskLicenseKey(state.LicenseKey);
        return state;
    }

    private static byte[] DpapiProtect(byte[] data)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return data;
        return ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
    }

    private static byte[] DpapiUnprotect(byte[] data)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return data;
        return ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
    }

    private static void NotifyStateChanged()
    {
        foreach (var handler in StateChanged?.GetInvocationList().Cast<Action>() ?? [])
        {
            try { handler(); }
            catch { /* 登录态保存不能被观察者异常打断。 */ }
        }
    }
}
