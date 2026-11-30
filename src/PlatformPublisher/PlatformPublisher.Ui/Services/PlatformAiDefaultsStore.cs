using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

/// <summary>Stores the shared catalog and credentials as encrypted, machine-local settings.</summary>
public sealed class PlatformAiDefaultsStore(
    ISecureBlobStore blobs,
    IDataProtector protector,
    Func<ClientSettings?>? loadLegacyTikTok = null,
    Func<ClientSettings?>? loadLegacyKuaishou = null)
    : IPlatformAiDefaultsStore, ITikTokAiKeyProtector
{
    byte[] ITikTokAiKeyProtector.Protect(byte[] data) => protector.Protect(data);
    byte[] ITikTokAiKeyProtector.Unprotect(byte[] data) => protector.Unprotect(data);

    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static void ConfigureForDesktop()
    {
        if (!IsSupported)
            return;
        IDataProtector protector = OperatingSystem.IsMacOS()
            ? new MacKeychainDataProtector() : new WindowsDataProtector();
        PlatformAiDefaults.Store = new PlatformAiDefaultsStore(
            new SecureBlobStore(new PlatformDatabase(PlatformPublisherPaths.MainDatabasePath)), protector,
            static () => ClientSettingsStore.Load(),
            static () => YunfanClientSettingsRepository.Shared.Load());
    }

    private const string SharedIdentity = "platform.ai.models.shared";

    public PlatformAiKeyConfiguration? Load(PlatformAiTarget platform)
    {
        if (LoadShared() is { } shared)
            return shared.ForPlatform(platform);

        var tikTok = LoadLegacy(PlatformAiTarget.TikTok);
        var kuaishou = LoadLegacy(PlatformAiTarget.Kuaishou);
        var tikTokKeys = SharedPlatformAiModels.FromLegacy(loadLegacyTikTok?.Invoke(), tikTok, null, null).ServiceKeys ?? [];
        var kuaishouKeys = SharedPlatformAiModels.FromLegacy(null, null, loadLegacyKuaishou?.Invoke(), kuaishou).ServiceKeys ?? [];
        var (platformDefaults, ownKeys, otherKeys) = platform switch
        {
            PlatformAiTarget.TikTok => (tikTok, tikTokKeys, kuaishouKeys),
            PlatformAiTarget.Kuaishou => (kuaishou, kuaishouKeys, tikTokKeys),
            _ => throw new ArgumentOutOfRangeException(nameof(platform)),
        };
        var fallbackKeys = ownKeys.Concat(otherKeys)
            .DistinctBy(key => key.Origin, StringComparer.OrdinalIgnoreCase).ToArray();

        // Until the catalog is saved, inherit keys only where the existing platform settings have none.
        return fallbackKeys.Length > 0
            ? (platformDefaults ?? new()) with { LegacyFallbackServiceKeys = fallbackKeys }
            : platformDefaults;
    }

    public PlatformAiKeyConfiguration? LoadLegacy(PlatformAiTarget platform) =>
        Read<PlatformAiKeyConfiguration>(SettingKey(platform));

    public SharedPlatformAiModels? LoadShared() => Read<SharedPlatformAiModels>(SharedIdentity)?.UseSharedKeys().UseDoubaoImages();

    public void SaveShared(SharedPlatformAiModels settings) => Write(SharedIdentity, settings.UseSharedKeys().UseDoubaoImages());

    public void Save(PlatformAiTarget platform, PlatformAiKeyConfiguration settings) =>
        Write(SettingKey(platform), settings);

    private T? Read<T>(string identity) where T : class
    {
        var encrypted = blobs.Load(identity, identity);
        if (encrypted is null)
            return null;
        try
        {
            var plaintext = protector.Unprotect(encrypted);
            try
            {
                return JsonSerializer.Deserialize<T>(plaintext) ?? throw new JsonException("AI 配置为空。");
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

    private void Write<T>(string identity, T settings)
    {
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
