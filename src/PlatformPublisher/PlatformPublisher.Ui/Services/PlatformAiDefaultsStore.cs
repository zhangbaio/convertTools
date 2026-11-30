using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

/// <summary>Stores each platform's defaults as an encrypted, machine-local setting.</summary>
public sealed class PlatformAiDefaultsStore(ISecureBlobStore blobs, IDataProtector protector) : IPlatformAiDefaultsStore
{
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static void ConfigureForDesktop()
    {
        if (!IsSupported)
            return;
        IDataProtector protector = OperatingSystem.IsMacOS()
            ? new MacKeychainDataProtector() : new WindowsDataProtector();
        PlatformAiDefaults.Store = new PlatformAiDefaultsStore(
            new SecureBlobStore(new PlatformDatabase(PlatformPublisherPaths.MainDatabasePath)), protector);
    }

    public PlatformAiKeyConfiguration? Load(PlatformAiTarget platform)
    {
        var identity = SettingKey(platform);
        var encrypted = blobs.Load(identity, identity);
        if (encrypted is null)
            return null;
        try
        {
            var plaintext = protector.Unprotect(encrypted);
            try
            {
                return JsonSerializer.Deserialize<PlatformAiKeyConfiguration>(plaintext) ?? new();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or Win32Exception or JsonException)
        {
            throw new InvalidOperationException("无法读取平台默认 AI Key，请在平台配置中重新填写。", ex);
        }
    }

    public void Save(PlatformAiTarget platform, PlatformAiKeyConfiguration settings)
    {
        var identity = SettingKey(platform);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(settings);
        try
        {
            blobs.Save(identity, identity, protector.Protect(plaintext), protector.EncryptionKind);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string SettingKey(PlatformAiTarget platform) => platform switch
    {
        PlatformAiTarget.TikTok => "platform.ai.defaults.tiktok",
        PlatformAiTarget.Kuaishou => "platform.ai.defaults.kuaishou",
        _ => throw new ArgumentOutOfRangeException(nameof(platform)),
    };
}
