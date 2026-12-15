using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PublisherShared.Security;

namespace PublisherShared.Licensing;

public static class LicenseStore
{
    private static readonly byte[] StateMagic = "TUC-ACCOUNT-STATE-V1\n"u8.ToArray();
    private static readonly byte[] MacMagic = "TUC-ACCOUNT-STATE-MAC-V2\n"u8.ToArray();
    internal static readonly AsyncLocal<Func<bool, byte[]>?> MacTestKey = new();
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

    public static void MigrateMacStateOnStartup()
    {
        if (!OperatingSystem.IsMacOS()) return;
        lock (StateLock)
        {
            try
            {
                if (!File.Exists(StatePath)) return;
                var raw = File.ReadAllBytes(StatePath);
                try
                {
                    if (!raw.AsSpan().StartsWith(StateMagic)) return;
                    var state = JsonSerializer.Deserialize<LicenseState>(raw.AsSpan(StateMagic.Length), JsonOptions);
                    if (state is not null) WriteState(state, migrating: raw);
                }
                finally { CryptographicOperations.ZeroMemory(raw); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("旧版 Mac 授权迁移未完成，保留原文件，下次启动时重试。");
            }
        }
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

    private static void WriteState(LicenseState state, byte[]? migrating = null)
    {
        Directory.CreateDirectory(StateDirectory);
        var payload = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
        byte[] protectedBytes;
        if (OperatingSystem.IsMacOS())
        {
            try { protectedBytes = new MacKeychainCipher("ConvertTools.Licensing", MacTestKey.Value).Protect(payload); }
            finally { CryptographicOperations.ZeroMemory(payload); }
        }
        else protectedBytes = DpapiProtect(payload);
        using var stream = new MemoryStream();
        stream.Write(OperatingSystem.IsMacOS() ? MacMagic : StateMagic);
        stream.Write(protectedBytes);
        var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (OperatingSystem.IsMacOS()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options)) file.Write(stream.ToArray());
            if (migrating is not null && !File.ReadAllBytes(StatePath).AsSpan().SequenceEqual(migrating))
                return;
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
        var legacy = raw.AsSpan().StartsWith(StateMagic);
        byte[] payload;
        if (OperatingSystem.IsMacOS() && raw.AsSpan().StartsWith(MacMagic))
            payload = new MacKeychainCipher("ConvertTools.Licensing", MacTestKey.Value).Unprotect(raw[MacMagic.Length..]);
        else if (legacy && raw.Length > StateMagic.Length)
            payload = DpapiUnprotect(raw[StateMagic.Length..]);
        else return new LicenseState();
        LicenseState? state;
        try { state = JsonSerializer.Deserialize<LicenseState>(payload, JsonOptions); }
        finally { CryptographicOperations.ZeroMemory(payload); }
        if (state is null) return new LicenseState();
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
