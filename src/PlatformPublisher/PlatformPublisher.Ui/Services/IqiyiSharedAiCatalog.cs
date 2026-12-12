using PlatformPublisher.Iqiyi.Publishing;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

public sealed class IqiyiSharedAiCatalog : IIqiyiAiCatalog
{
    public IqiyiAiModel? Find(string? id, bool image)
    {
        var catalog = Load();
        var target = string.IsNullOrWhiteSpace(id) ? (image ? catalog.DefaultImagePresetId : catalog.DefaultTextPresetId) : id;
        var selected = (image ? catalog.ImagePresets : catalog.TextPresets).FirstOrDefault(entry => entry.Model.Id == target);
        return selected is null ? null : Convert(selected.Model);
    }

    public string ResolveKey(IqiyiAiModel model, bool image)
    {
        var origin = PlatformAiServiceKey.OriginOf(model.Endpoint);
        if (origin is null)
            return "";
        return Load().ServiceKeys?.FirstOrDefault(key =>
            string.Equals(key.Origin, origin, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
    }

    public static SharedPlatformAiModels Load()
    {
        var store = PlatformAiDefaults.Store;
        return (store?.LoadShared() ?? SharedPlatformAiModels.FromLegacy(
            ClientSettingsStore.Load(), store?.LoadLegacy(PlatformAiTarget.TikTok),
            YunfanClientSettingsRepository.Shared.Load(), store?.LoadLegacy(PlatformAiTarget.Kuaishou),
            SharedAiPresetStore.List())).UseSharedKeys().UseDoubaoImages();
    }

    private static IqiyiAiModel Convert(PlatformAiModelPreset preset) =>
        new(preset.Id, preset.Name, preset.Endpoint, preset.Model, preset.Timeout);
}
