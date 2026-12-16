using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

internal static class KuaishouAccountAiSettings
{
    internal static ClientSettings Load(string accountId, KuaishouAccountAiStore store)
    {
        var defaults = YunfanClientSettingsRepository.Shared.Load();
        return Apply(defaults, string.IsNullOrWhiteSpace(accountId) ? new() : store.Load(accountId));
    }

    internal static KuaishouTextPreset DefaultText(ClientSettings settings, PlatformAiKeyConfiguration? platform = null) =>
        platform?.FindText(null) is { } preset
            ? PlatformText(preset) with { Id = "", Name = $"跟随平台默认 · {preset.Name}" }
            : new("", "跟随平台默认", settings.AiTextEndpoint, settings.AiTextModel, settings.AiTextTimeoutSeconds);

    internal static KuaishouImagePreset DefaultImage(ClientSettings settings, PlatformAiKeyConfiguration? platform = null) =>
        platform?.FindDoubaoImage(null) is { } preset
            ? PlatformImage(preset) with { Id = "", Name = $"跟随平台默认 · {preset.Name}" }
            : new("", "跟随平台默认", settings.ImageModelEndpoint, settings.ImageModelId, "doubao",
                settings.DoubaoImageRatio, settings.DoubaoImageResolution);

    internal static bool IsDoubaoImage(KuaishouImagePreset preset) =>
        !PosterImageConfigHelper.IsOpenAiImageProvider(preset.Provider);

    internal static KuaishouTextPreset PlatformText(PlatformAiModelPreset preset) =>
        new(preset.Id, $"平台 · {preset.Name}", preset.Endpoint, preset.Model, preset.Timeout);

    internal static KuaishouImagePreset PlatformImage(PlatformAiModelPreset preset) =>
        new(preset.Id, $"平台 · {preset.Name}", preset.Endpoint, preset.Model, "doubao", preset.Size, preset.Quality);

    internal static KuaishouTextPreset SharedText(SharedAiPreset preset) =>
        new(preset.Id, $"共享 · {preset.Name}", preset.Endpoint, preset.Model, preset.Timeout);

    internal static KuaishouImagePreset SharedImage(SharedAiPreset preset) =>
        new(preset.Id, $"共享 · {preset.Name}", preset.Endpoint, preset.Model, "doubao", preset.Ratio, "2K");

    internal static ClientSettings WithoutAiKeys(ClientSettings defaults)
    {
        var settings = defaults.Clone();
        settings.AiTextApiKey = "";
        settings.ImageModelApiKey = "";
        settings.OfoxImage2ApiKey = "";
        return settings;
    }

    internal static string ResolveKey(IReadOnlyDictionary<string, string> keys,
        IReadOnlyDictionary<string, string>? backup, string endpoint,
        PlatformAiKeyConfiguration? platformKeys, PlatformAiModelPreset? preset)
    {
        var address = KuaishouAccountAiOptions.EndpointKey(endpoint);
        if (address.Length == 0)
            return "";
        if (keys.TryGetValue(address, out var key) && !string.IsNullOrWhiteSpace(key))
            return key.Trim();
        var shared = platformKeys?.Resolve(endpoint, preset);
        return !string.IsNullOrWhiteSpace(shared) ? shared : backup?.GetValueOrDefault(address)?.Trim() ?? "";
    }

    private static SharedAiPreset? ResolveSharedPreset(IReadOnlyList<SharedAiPreset> presets, string id, SharedAiPresetKind kind)
    {
        if (!SharedAiPresetStore.IsShared(id))
            return null;
        return presets.FirstOrDefault(preset => preset.Id == id && preset.Kind == kind)
            ?? throw new InvalidOperationException($"本机缺少所选的共享{(kind == SharedAiPresetKind.Text ? "文本" : "图片")}模型预设，请在快手发布配置中重新选择。");
    }

    internal static ClientSettings Apply(ClientSettings defaults, KuaishouAccountAiOptions options) =>
        Apply(defaults, options, PlatformAiDefaults.Load(PlatformAiTarget.Kuaishou));

    internal static ClientSettings Apply(ClientSettings defaults, KuaishouAccountAiOptions options,
        PlatformAiKeyConfiguration? platformKeys)
    {
        var settings = WithoutAiKeys(defaults);
        var imageId = options.ImagePresetId;
        var ownImage = options.ImagePresets.FirstOrDefault(preset => preset.Id == imageId);
        if (platformKeys?.IsRetiredImagePreset(imageId) == true || (ownImage is not null && !IsDoubaoImage(ownImage)))
        {
            imageId = "";
            ownImage = null;
        }
        var platformText = platformKeys?.FindText(options.TextPresetId);
        var platformImage = platformKeys?.FindDoubaoImage(imageId);
        if ((PlatformAiModelPreset.IsPlatformPreset(options.TextPresetId) && platformText is null) ||
            (PlatformAiModelPreset.IsPlatformPreset(imageId) && platformImage is null))
            throw new InvalidOperationException("本机缺少所选的平台模型预设，请在快手发布配置中重新选择。");
        IReadOnlyList<SharedAiPreset> shared = (platformText is null && SharedAiPresetStore.IsShared(options.TextPresetId)) ||
            (platformImage is null && SharedAiPresetStore.IsShared(imageId)) ? SharedAiPresetStore.List() : [];
        var sharedText = platformText is null ? ResolveSharedPreset(shared, options.TextPresetId, SharedAiPresetKind.Text) : null;
        var text = sharedText is not null
            ? SharedText(sharedText)
            : platformText is not null ? PlatformText(platformText)
                : options.TextPresets.FirstOrDefault(preset => preset.Id == options.TextPresetId) ?? DefaultText(defaults);
        settings.AiTextEndpoint = text.Endpoint;
        settings.AiTextModel = text.Model;
        settings.AiTextTimeoutSeconds = text.Timeout;
        settings.AiTextApiKey = ResolveKey(options.TextKeys, options.BackupTextKeys, text.Endpoint, platformKeys, platformText);

        var sharedImage = platformImage is null ? ResolveSharedPreset(shared, imageId, SharedAiPresetKind.Image) : null;
        var image = sharedImage is not null
            ? SharedImage(sharedImage)
            : platformImage is not null ? PlatformImage(platformImage)
                : ownImage ?? DefaultImage(defaults);
        settings.ImageProvider = "doubao";
        settings.ImageModelEndpoint = image.Endpoint;
        settings.ImageModelId = image.Model;
        settings.DoubaoImageRatio = image.Size;
        settings.DoubaoImageResolution = image.Quality;
        settings.ImageModelApiKey = ResolveKey(options.ImageKeys, options.BackupImageKeys, image.Endpoint, platformKeys, platformImage);

        if (options.PublishPrompt.Length > 0) settings.KuaishouPublishInfoPrompt = options.PublishPrompt;
        if (options.PosterMode.Length > 0) settings.PosterMode = options.PosterMode;
        if (options.VerticalDirectPrompt.Length > 0) settings.KuaishouPosterVerticalDirectPrompt = options.VerticalDirectPrompt;
        if (options.HorizontalDirectPrompt.Length > 0) settings.KuaishouPosterHorizontalDirectPrompt = options.HorizontalDirectPrompt;
        if (options.VerticalErasePrompt.Length > 0) settings.KuaishouPosterVerticalErasePrompt = options.VerticalErasePrompt;
        if (options.HorizontalErasePrompt.Length > 0) settings.KuaishouPosterHorizontalErasePrompt = options.HorizontalErasePrompt;
        return settings;
    }

}
