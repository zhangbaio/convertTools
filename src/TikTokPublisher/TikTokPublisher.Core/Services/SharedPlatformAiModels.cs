using System.Text.Json.Serialization;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

public sealed record SharedPlatformAiPreset(PlatformAiModelPreset Model)
{
    // Read the former per-platform fields so existing encrypted catalogs can be upgraded in place.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TikTokKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KuaishouKey { get; init; }

    public string[]? TikTokLegacyIds { get; init; }
    public string[]? KuaishouLegacyIds { get; init; }

    public string Name => Model.Name;

    internal string LegacyKeyFor(PlatformAiTarget target) =>
        (target == PlatformAiTarget.TikTok ? TikTokKey : KuaishouKey) ?? "";
}

public sealed record SharedPlatformAiModels(
    SharedPlatformAiPreset[] TextPresets,
    SharedPlatformAiPreset[] ImagePresets,
    string DefaultTextPresetId,
    string DefaultImagePresetId)
{
    public const string SystemTextId = "platform-ai:system-text";
    public const string SystemImageId = "platform-ai:system-image";

    public PlatformAiServiceKey[]? ServiceKeys { get; init; }
    public string[]? RetiredImagePresetIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlatformAiServiceKey? TikTokLegacyKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlatformAiServiceKey? KuaishouLegacyKey { get; init; }

    public SharedPlatformAiModels UseSharedKeys()
    {
        if (ServiceKeys is not null && TikTokLegacyKey is null && KuaishouLegacyKey is null &&
            TextPresets.Concat(ImagePresets).All(preset => preset.TikTokKey is null && preset.KuaishouKey is null))
            return this;

        var keys = new Dictionary<string, PlatformAiServiceKey>(StringComparer.OrdinalIgnoreCase);
        if (ServiceKeys is { } existing)
        {
            foreach (var key in existing)
                Add(key.Origin, key.Value);
        }
        else
        {
            var ordered = TextPresets.Concat(ImagePresets)
                .OrderByDescending(preset => preset.Model.Id == DefaultTextPresetId || preset.Model.Id == DefaultImagePresetId)
                .ToArray();
            foreach (var preset in ordered.Where(preset => preset.Model.SupportsSharedImage))
                Add(preset.Model.Endpoint, preset.TikTokKey);
            Add(TikTokLegacyKey?.Origin, TikTokLegacyKey?.Value);
            foreach (var preset in ordered)
                Add(preset.Model.Endpoint, preset.KuaishouKey);
            Add(KuaishouLegacyKey?.Origin, KuaishouLegacyKey?.Value);
        }

        return this with
        {
            ServiceKeys = keys.Values.ToArray(),
            TikTokLegacyKey = null,
            KuaishouLegacyKey = null,
            TextPresets = TextPresets.Select(ClearLegacyKeys).ToArray(),
            ImagePresets = ImagePresets.Select(ClearLegacyKeys).ToArray(),
        };

        void Add(string? endpoint, string? value)
        {
            if (PlatformAiServiceKey.OriginOf(endpoint) is { } origin && !string.IsNullOrWhiteSpace(value))
                keys.TryAdd(origin, new PlatformAiServiceKey(origin, value.Trim()));
        }
    }

    private static SharedPlatformAiPreset ClearLegacyKeys(SharedPlatformAiPreset preset) =>
        preset with { TikTokKey = null, KuaishouKey = null };

    public SharedPlatformAiModels UseDoubaoImages()
    {
        var retired = ImagePresets.Where(item => !item.Model.SupportsSharedImage).ToArray();
        if (retired.Length == 0 && ImagePresets.Length > 0)
            return this;

        var images = ImagePresets.Where(item => item.Model.SupportsSharedImage).ToArray();
        if (images.Length == 0)
            images = [new(SystemPreset(new ClientSettings(), image: true))];

        var retiredIds = (RetiredImagePresetIds ?? []).Concat(retired.SelectMany(item =>
            (item.TikTokLegacyIds ?? []).Concat(item.KuaishouLegacyIds ?? []).Append(item.Model.Id)))
            .Distinct(StringComparer.Ordinal).ToArray();
        var selected = retiredIds.Contains(DefaultImagePresetId, StringComparer.Ordinal) || ImagePresets.Length == 0
            ? (images.FirstOrDefault(item => item.Model.Id == SystemImageId) ?? images[0]).Model.Id
            : DefaultImagePresetId;
        return this with { ImagePresets = images, DefaultImagePresetId = selected, RetiredImagePresetIds = retiredIds };
    }

    public PlatformAiKeyConfiguration ForPlatform(PlatformAiTarget target)
    {
        var shared = UseSharedKeys().UseDoubaoImages();
        PlatformAiModelPreset Materialize(SharedPlatformAiPreset preset) =>
            preset.Model with
            {
                ApiKey = "",
                LegacyIds = target == PlatformAiTarget.TikTok ? preset.TikTokLegacyIds : preset.KuaishouLegacyIds,
            };

        return new()
        {
            SharedServiceKeys = shared.ServiceKeys,
            RetiredImagePresetIds = shared.RetiredImagePresetIds,
            DefaultTextPresetId = shared.DefaultTextPresetId,
            DefaultImagePresetId = shared.DefaultImagePresetId,
            TextPresets = shared.TextPresets.Select(Materialize).ToArray(),
            ImagePresets = shared.ImagePresets.Select(Materialize).ToArray(),
        };
    }

    public static SharedPlatformAiModels FromLegacy(
        ClientSettings? tikTok, PlatformAiKeyConfiguration? tikTokLegacy,
        ClientSettings? kuaishou, PlatformAiKeyConfiguration? kuaishouLegacy,
        IReadOnlyList<SharedAiPreset>? sharedLegacy = null)
    {
        if (tikTok is null && tikTokLegacy is not null)
            tikTok = new ClientSettings();
        if (kuaishou is null && kuaishouLegacy is not null)
            kuaishou = new ClientSettings();
        var defaults = tikTok ?? kuaishou ?? new ClientSettings();
        var (text, textId) = Merge(image: false);
        var (images, imageId) = Merge(image: true);
        return (new SharedPlatformAiModels(text, images, textId, imageId)
        {
            TikTokLegacyKey = tikTokLegacy?.ActiveKey,
            KuaishouLegacyKey = kuaishouLegacy?.ActiveKey,
        }).UseSharedKeys().UseDoubaoImages();

        (SharedPlatformAiPreset[] Presets, string Default) Merge(bool image)
        {
            var systemId = image ? SystemImageId : SystemTextId;
            var system = SystemPreset(defaults, image);
            var rows = new List<SharedPlatformAiPreset> { new(system) };
            var tikTokId = tikTok is null ? "" : AddPlatform(tikTok, tikTokLegacy, PlatformAiTarget.TikTok);
            var kuaishouId = kuaishou is null ? "" : AddPlatform(kuaishou, kuaishouLegacy, PlatformAiTarget.Kuaishou);
            foreach (var legacy in sharedLegacy ?? [])
            {
                if ((legacy.Kind == SharedAiPresetKind.Image) != image)
                    continue;
                var preset = new PlatformAiModelPreset(legacy.Id, legacy.Name, legacy.Endpoint, legacy.Model,
                    legacy.Timeout, Size: legacy.Ratio);
                Add(preset, PlatformAiTarget.TikTok, "");
                Add(preset, PlatformAiTarget.Kuaishou, "");
            }

            var selected = tikTok is not null && kuaishou is not null && tikTokId != kuaishouId
                ? "" : tikTokId.Length > 0 ? tikTokId : kuaishouId.Length > 0 ? kuaishouId : systemId;
            return (rows.ToArray(), selected);

            string AddPlatform(ClientSettings settings, PlatformAiKeyConfiguration? legacy, PlatformAiTarget target)
            {
                var selected = image ? legacy?.DefaultImagePresetId : legacy?.DefaultTextPresetId;
                var presets = image ? legacy?.ImagePresets : legacy?.TextPresets;
                var builtin = SystemPreset(settings, image);
                var name = target == PlatformAiTarget.TikTok ? "TikTok 旧默认" : "快手旧默认";
                var legacyKey = target == PlatformAiTarget.TikTok && legacy is null
                    ? image ? settings.ImageModelApiKey : settings.AiTextApiKey : "";
                var active = Add(builtin with { Id = $"platform-ai:legacy-{target}-{systemId}", Name = name }, target, legacyKey);
                foreach (var preset in presets ?? [])
                {
                    var id = Add(preset, target, preset.ApiKey);
                    if (preset.Id == selected && (!image || preset.SupportsSharedImage))
                        active = id;
                }
                return active;
            }

            string Add(PlatformAiModelPreset preset, PlatformAiTarget target, string key)
            {
                var clean = preset with { ApiKey = "" };
                var index = rows.FindIndex(row =>
                    Comparable(row.Model) == Comparable(clean));
                if (index < 0)
                {
                    var entry = new SharedPlatformAiPreset(clean with
                    {
                        Id = $"platform-ai:{Guid.NewGuid():N}", LegacyIds = null,
                    });
                    rows.Add(WithLegacy(entry, target, clean, key));
                    return entry.Model.Id;
                }

                rows[index] = WithLegacy(rows[index], target, clean, key);
                return rows[index].Model.Id;
            }
        }
    }

    private static SharedPlatformAiPreset WithLegacy(
        SharedPlatformAiPreset preset, PlatformAiTarget target, PlatformAiModelPreset original, string key)
    {
        var existing = target == PlatformAiTarget.TikTok ? preset.TikTokLegacyIds : preset.KuaishouLegacyIds;
        var aliases = (existing ?? []).Append(original.Id).Concat(original.LegacyIds ?? [])
            .Distinct(StringComparer.Ordinal).ToArray();
        return target == PlatformAiTarget.TikTok
            ? preset with { TikTokKey = preset.LegacyKeyFor(target).Length == 0 ? key : preset.TikTokKey, TikTokLegacyIds = aliases }
            : preset with { KuaishouKey = preset.LegacyKeyFor(target).Length == 0 ? key : preset.KuaishouKey, KuaishouLegacyIds = aliases };
    }

    private static PlatformAiModelPreset Comparable(PlatformAiModelPreset preset) =>
        preset with { Id = "", Name = "", Endpoint = preset.Endpoint.Trim().TrimEnd('/'), ApiKey = "", LegacyIds = null };

    private static PlatformAiModelPreset SystemPreset(ClientSettings settings, bool image) =>
        image
            ? new(SystemImageId, "系统默认", settings.ImageModelEndpoint, settings.ImageModelId,
                Size: settings.DoubaoImageRatio, Quality: settings.DoubaoImageResolution)
            : new(SystemTextId, "系统默认", settings.AiTextEndpoint, settings.AiTextModel, settings.AiTextTimeoutSeconds);
}
