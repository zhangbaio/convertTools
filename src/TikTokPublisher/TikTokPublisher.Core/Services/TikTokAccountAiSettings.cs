using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using PublisherShared.Security;
using System.Text.Json;
using ShortDrama.Core.Posters;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

public interface ITikTokAiKeyProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

public static class TikTokAccountAiSettings
{
    private static readonly object Gate = new();

    public sealed record BoundKey(string Endpoint, string Value);
    public sealed record Keys(BoundKey? Text = null, BoundKey? Image = null);

    public sealed class Library
    {
        public Dictionary<string, TikTokAiTextPreset> Text { get; init; } = new();
        public Dictionary<string, TikTokAiImagePreset> Image { get; init; } = new();
        public Dictionary<string, Keys> AccountKeys { get; init; } = new();
        public Dictionary<string, byte[]> ProtectedAccountKeys { get; init; } = new();
    }

    private static string LibraryPath => Path.Combine(AppPaths.DataRoot, "account-ai-local.json");

    internal static readonly AsyncLocal<Func<bool, byte[]>?> MacTestKey = new();
    private static ITikTokAiKeyProtector? KeyProtector => PlatformAiDefaults.Current as ITikTokAiKeyProtector ??
        (OperatingSystem.IsWindows() ? new CurrentUserKeyProtector() :
            OperatingSystem.IsMacOS() ? new MacAccountKeyProtector() : null);

    [SupportedOSPlatform("macos")]
    private sealed class MacAccountKeyProtector : ITikTokAiKeyProtector
    {
        // Match the desktop host's existing PlatformAiDefaultsStore ciphertext and keychain service.
        private readonly MacKeychainCipher _cipher = new("ConvertTools.PlatformPublisher", MacTestKey.Value);
        public byte[] Protect(byte[] data) => _cipher.Protect(data);
        public byte[] Unprotect(byte[] data) => _cipher.Unprotect(data);
    }

    [SupportedOSPlatform("windows")]
    private sealed class CurrentUserKeyProtector : ITikTokAiKeyProtector
    {
        public byte[] Protect(byte[] data) => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
        public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
    }

    public static Library Load()
    {
        lock (Gate)
        {
            var path = LibraryPath;
            var library = File.Exists(path)
                ? JsonSerializer.Deserialize<Library>(File.ReadAllText(path)) ?? new()
                : new();
            if (KeyProtector is { } protector)
            {
                foreach (var (id, blob) in library.ProtectedAccountKeys)
                {
                    try
                    {
                        var plaintext = protector.Unprotect(blob);
                        try
                        {
                            if (JsonSerializer.Deserialize<Keys>(plaintext) is { } keys)
                                library.AccountKeys[id] = keys;
                        }
                        finally { CryptographicOperations.ZeroMemory(plaintext); }
                    }
                    catch (Exception ex) when (ex is CryptographicException or Win32Exception or JsonException)
                    {
                        // Preserve an unreadable blob so saving different accounts does not overwrite it.
                    }
                }
            }
            return library;
        }
    }

    public static void Save(string accountId, Keys keys,
        IEnumerable<TikTokAiTextPreset> text, IEnumerable<TikTokAiImagePreset> image)
    {
        lock (Gate)
        {
            var protector = KeyProtector;
            if (protector is null && keys != new Keys())
                throw new InvalidOperationException("当前系统无法加密保存账号专用 API Key。");
            var library = Load();
            foreach (var preset in text) library.Text[preset.Id] = preset;
            foreach (var preset in image) library.Image[preset.Id] = preset;
            if (keys == new Keys())
            {
                library.AccountKeys.Remove(accountId);
                library.ProtectedAccountKeys.Remove(accountId);
            }
            else
                library.AccountKeys[accountId] = keys;
            if (protector is not null)
            {
                foreach (var (id, accountKeys) in library.AccountKeys)
                {
                    var plaintext = JsonSerializer.SerializeToUtf8Bytes(accountKeys);
                    try { library.ProtectedAccountKeys[id] = protector.Protect(plaintext); }
                    finally { CryptographicOperations.ZeroMemory(plaintext); }
                }
                library.AccountKeys.Clear();
            }

            var path = LibraryPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(library));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    public static TikTokAiTextPreset DefaultText(ClientSettings settings, PlatformAiKeyConfiguration? platform = null) =>
        platform?.FindText(null) is { } preset
            ? PlatformText(preset) with { Id = "", Name = $"跟随平台默认 · {preset.Name}" }
            : new("", "跟随平台默认", settings.AiTextEndpoint, settings.AiTextModel, settings.AiTextTimeoutSeconds);

    public static TikTokAiImagePreset DefaultImage(ClientSettings settings, PlatformAiKeyConfiguration? platform = null) =>
        platform?.FindDoubaoImage(null) is { } preset
            ? PlatformImage(preset) with { Id = "", Name = $"跟随平台默认 · {preset.Name}" }
            : new("", "跟随平台默认", settings.ImageModelEndpoint, settings.ImageModelId,
                settings.DoubaoImageResolution, settings.DoubaoImageRatio);

    public static TikTokAiTextPreset PlatformText(PlatformAiModelPreset preset) =>
        new(preset.Id, $"平台 · {preset.Name}", preset.Endpoint, preset.Model, preset.Timeout);

    public static TikTokAiImagePreset PlatformImage(PlatformAiModelPreset preset) =>
        new(preset.Id, $"平台 · {preset.Name}", preset.Endpoint, preset.Model, preset.Quality, preset.Size, preset.Provider);

    public static bool IsVolcanoPreset(TikTokAiImagePreset preset) =>
        !PosterImageConfigHelper.IsOpenAiImageProvider(preset.Provider);

    public static string ResolveKey(BoundKey? local, string endpoint, string defaultEndpoint, string defaultKey)
    {
        if (local is not null && SameEndpoint(local.Endpoint, endpoint))
            return local.Value;
        return SameEndpoint(endpoint, defaultEndpoint) ? defaultKey : "";
    }

    public static ClientSettings Apply(ClientSettings defaults, TikTokAccountProfile? account)
    {
        var settings = defaults.Clone();
        var platformKeys = PlatformAiDefaults.Load(PlatformAiTarget.TikTok);
        settings.ImageProvider = "doubao";
        settings.TiktokRoleVectorViewMode = ClientSettingsDefaults.TiktokRoleVectorViewMode;
        settings.PosterTitleVerifyAiRetryCount = ClientSettingsDefaults.PosterTitleVerifyAiRetryCount;
        settings.PosterAgentDirectPrompt = ClientSettingsDefaults.PosterAgentDirectPrompt;
        settings.PosterAgentErasePrompt = ClientSettingsDefaults.PosterAgentErasePrompt;
        settings.PosterMode = ResolvePosterMode(account?.AiOptions is { } saved ? saved.PosterMode : defaults.PosterMode);
        if (PosterGenerationTemplates.SupportsPlainText(settings.PosterMode))
        {
            settings.PosterAgentDirectPrompt = PosterGenerationTemplates.ResolvePlainText(
                PosterGenerationTemplates.DirectMode, account?.AiOptions?.DirectPosterPrompt);
            settings.PosterAgentErasePrompt = PosterGenerationTemplates.ResolvePlainText(
                PosterGenerationTemplates.EraseMode, account?.AiOptions?.ErasePosterPrompt);
        }
        var options = account?.AiOptions;
        var library = account is null || options is null ? new Library() : Load();
        var keys = account is not null ? library.AccountKeys.GetValueOrDefault(account.Id) ?? new Keys() : new Keys();
        var textId = options?.TextPresetId ?? "";
        var imageId = options?.ImagePresetId ?? "";
        if (platformKeys?.IsRetiredImagePreset(imageId) == true ||
            (library.Image.TryGetValue(imageId, out var savedImage) && !IsVolcanoPreset(savedImage)))
            imageId = "";
        var platformText = platformKeys?.FindText(textId);
        var platformImage = platformKeys?.FindDoubaoImage(imageId);
        if ((PlatformAiModelPreset.IsPlatformPreset(textId) && platformText is null) ||
            (PlatformAiModelPreset.IsPlatformPreset(imageId) && platformImage is null))
            throw new InvalidOperationException("本机缺少所选的平台模型预设，请在 TikTok 发布配置中重新选择。");
        IReadOnlyList<SharedAiPreset> presets = (platformText is null && SharedAiPresetStore.IsShared(textId)) ||
            (platformImage is null && SharedAiPresetStore.IsShared(imageId)) ? SharedAiPresetStore.List() : [];
        var sharedText = platformText is null ? ResolveSharedPreset(presets, textId, SharedAiPresetKind.Text) : null;
        var text = sharedText is not null
            ? new TikTokAiTextPreset(sharedText.Id, sharedText.Name, sharedText.Endpoint, sharedText.Model, sharedText.Timeout)
            : platformText is not null ? PlatformText(platformText)
                : textId.Length == 0 ? DefaultText(defaults) : library.Text.GetValueOrDefault(textId);
        if (text is not null)
        {
            settings.AiTextEndpoint = text.Endpoint;
            settings.AiTextModel = text.Model;
            settings.AiTextTimeoutSeconds = text.Timeout;
        }
        settings.AiTextApiKey = text is null ? "" :
            ResolveEffectiveKey(keys.Text, text.Endpoint, defaults.AiTextEndpoint, defaults.AiTextApiKey, platformKeys, platformText);

        var sharedImage = platformImage is null ? ResolveSharedPreset(presets, imageId, SharedAiPresetKind.Image) : null;
        var imageDefault = DefaultImage(defaults, platformKeys);
        var image = sharedImage is not null
            ? new TikTokAiImagePreset(sharedImage.Id, sharedImage.Name, sharedImage.Endpoint, sharedImage.Model, "2K", sharedImage.Ratio)
            : platformImage is not null ? PlatformImage(platformImage)
                : imageId.Length == 0 ? imageDefault : library.Image.GetValueOrDefault(imageId);
        if (image is not null && !IsVolcanoPreset(image))
            image = imageDefault;
        if (image is not null)
        {
            settings.ImageModelEndpoint = image.Endpoint;
            settings.ImageModelId = image.Model;
            settings.DoubaoImageResolution = image.Resolution;
            settings.DoubaoImageRatio = image.Ratio;
        }
        settings.ImageModelApiKey = image is null ? "" :
            ResolveEffectiveKey(keys.Image, image.Endpoint, defaults.ImageModelEndpoint, defaults.ImageModelApiKey, platformKeys, platformImage);
        settings.OfoxImage2ApiKey = "";

        settings.AiPublishInfoPrompt = ResolvePublishPrompt(options?.PublishPrompt ?? settings.AiPublishInfoPrompt);
        if (options is null)
            return settings;
        settings.TiktokRoleReferenceSelectionMode = options.RoleSelectionMode;
        settings.TiktokRoleReferenceAiFallbackEnabled = options.RoleFallback;
        settings.PosterTitleVerifyEnabled = options.VerifyTitle;
        settings.PosterTitleVerifyMode = options.VerifyMode;
        return settings;
    }

    private static SharedAiPreset? ResolveSharedPreset(IReadOnlyList<SharedAiPreset> presets, string id, SharedAiPresetKind kind)
    {
        if (!SharedAiPresetStore.IsShared(id))
            return null;
        return presets.FirstOrDefault(preset => preset.Id == id && preset.Kind == kind)
            ?? throw new InvalidOperationException("本机缺少所选的共享模型预设，请在 TikTok 发布配置中重新选择。");
    }

    private static string ResolveEffectiveKey(BoundKey? local, string endpoint, string legacyEndpoint,
        string legacyKey, PlatformAiKeyConfiguration? platformKeys, PlatformAiModelPreset? preset)
    {
        var own = ResolveKey(local, endpoint, "", "");
        return own.Length > 0 ? own : platformKeys?.Resolve(endpoint, preset) ?? ResolveKey(null, endpoint, legacyEndpoint, legacyKey);
    }

    internal static string? GetPlainTextPosterPrompt(ClientSettings settings, string mode) => mode switch
    {
        PosterGenerationTemplates.DirectMode => settings.PosterAgentDirectPrompt ?? "",
        PosterGenerationTemplates.EraseMode => settings.PosterAgentErasePrompt ?? "",
        _ => null,
    };

    public static string ResolvePosterMode(string? value)
    {
        var mode = value?.Trim().ToLowerInvariant();
        return mode is null or "" or ClientSettingsDefaults.PosterModeReferenceRegenerate
            ? ClientSettingsDefaults.PosterModeDirect
            : mode;
    }

    public static string ResolvePublishPrompt(string? prompt)
    {
        const string defaultPrompt = ClientSettingsDefaults.TikTokUnifiedPublishInfoPrompt;
        if (string.IsNullOrWhiteSpace(prompt))
            return defaultPrompt;

        // Older installations saved the unified default with longer lines.
        return string.Equals(prompt.ReplaceLineEndings(""), defaultPrompt.ReplaceLineEndings(""), StringComparison.Ordinal)
            ? defaultPrompt
            : prompt;
    }

    public static bool SameEndpoint(string left, string right) =>
        string.Equals(left.Trim().TrimEnd('/'), right.Trim().TrimEnd('/'), StringComparison.Ordinal);
}
