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

    internal static KuaishouTextPreset DefaultText(ClientSettings settings) =>
        new("", "本机默认", settings.AiTextEndpoint, settings.AiTextModel, settings.AiTextTimeoutSeconds);

    internal static KuaishouImagePreset DefaultImage(ClientSettings settings)
    {
        var provider = PosterImageConfigHelper.NormalizeImageProvider(settings.ImageProvider);
        return provider == "ofox_image2"
            ? new("", "本机默认",
                string.IsNullOrWhiteSpace(settings.OfoxImage2Endpoint) ? "https://api.ofox.ai/v1" : settings.OfoxImage2Endpoint,
                settings.OfoxImage2ModelId, provider, settings.OfoxImage2Size, settings.OfoxImage2Quality)
            : new("", "本机默认", settings.ImageModelEndpoint, settings.ImageModelId, provider,
                settings.DoubaoImageRatio, settings.DoubaoImageResolution);
    }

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

    private static string ResolveKey(IReadOnlyDictionary<string, string> keys, string endpoint,
        PlatformAiKeyConfiguration? platformKeys)
    {
        var address = KuaishouAccountAiOptions.EndpointKey(endpoint);
        if (address.Length == 0)
            return "";
        if (keys.TryGetValue(address, out var key) && !string.IsNullOrWhiteSpace(key))
            return key.Trim();
        return platformKeys?.Resolve(endpoint) ?? "";
    }

    private static SharedAiPreset? ResolveSharedPreset(IReadOnlyList<SharedAiPreset> presets, string id, SharedAiPresetKind kind)
    {
        if (!SharedAiPresetStore.IsShared(id))
            return null;
        return presets.FirstOrDefault(preset => preset.Id == id && preset.Kind == kind)
            ?? throw new InvalidOperationException($"本机缺少所选的共享{(kind == SharedAiPresetKind.Text ? "文本" : "图片")}模型预设，请在快手发布配置中重新选择。");
    }

    internal static ClientSettings Apply(ClientSettings defaults, KuaishouAccountAiOptions options)
    {
        var settings = WithoutAiKeys(defaults);
        var platformKeys = PlatformAiDefaults.Load(PlatformAiTarget.Kuaishou);
        IReadOnlyList<SharedAiPreset> shared = SharedAiPresetStore.IsShared(options.TextPresetId) || SharedAiPresetStore.IsShared(options.ImagePresetId)
            ? SharedAiPresetStore.List()
            : [];
        var sharedText = ResolveSharedPreset(shared, options.TextPresetId, SharedAiPresetKind.Text);
        var text = sharedText is not null
            ? SharedText(sharedText)
            : options.TextPresets.FirstOrDefault(preset => preset.Id == options.TextPresetId) ?? DefaultText(defaults);
        settings.AiTextEndpoint = text.Endpoint;
        settings.AiTextModel = text.Model;
        settings.AiTextTimeoutSeconds = text.Timeout;
        settings.AiTextApiKey = ResolveKey(options.TextKeys, text.Endpoint, platformKeys);

        var sharedImage = ResolveSharedPreset(shared, options.ImagePresetId, SharedAiPresetKind.Image);
        var image = sharedImage is not null
            ? SharedImage(sharedImage)
            : options.ImagePresets.FirstOrDefault(preset => preset.Id == options.ImagePresetId) ?? DefaultImage(defaults);
        ApplyImage(settings, image, ResolveKey(options.ImageKeys, image.Endpoint, platformKeys));

        if (options.PublishPrompt.Length > 0) settings.KuaishouPublishInfoPrompt = options.PublishPrompt;
        if (options.PosterMode.Length > 0) settings.PosterMode = options.PosterMode;
        if (options.VerticalDirectPrompt.Length > 0) settings.KuaishouPosterVerticalDirectPrompt = options.VerticalDirectPrompt;
        if (options.HorizontalDirectPrompt.Length > 0) settings.KuaishouPosterHorizontalDirectPrompt = options.HorizontalDirectPrompt;
        if (options.VerticalErasePrompt.Length > 0) settings.KuaishouPosterVerticalErasePrompt = options.VerticalErasePrompt;
        if (options.HorizontalErasePrompt.Length > 0) settings.KuaishouPosterHorizontalErasePrompt = options.HorizontalErasePrompt;
        return settings;
    }

    private static void ApplyImage(ClientSettings settings, KuaishouImagePreset image, string imageKey)
    {
        settings.ImageProvider = image.Provider;
        if (image.Provider == "ofox_image2")
        {
            settings.OfoxImage2Endpoint = image.Endpoint;
            settings.OfoxImage2ModelId = image.Model;
            settings.OfoxImage2Size = image.Size;
            settings.OfoxImage2Quality = image.Quality;
            settings.OfoxImage2ApiKey = imageKey;
        }
        else
        {
            settings.ImageModelEndpoint = image.Endpoint;
            settings.ImageModelId = image.Model;
            settings.DoubaoImageRatio = image.Size;
            settings.DoubaoImageResolution = image.Quality;
            settings.ImageModelApiKey = imageKey;
        }
    }
}
