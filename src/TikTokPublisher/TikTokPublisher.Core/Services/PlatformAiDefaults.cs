namespace TikTokPublisher.Core.Services;

public enum PlatformAiTarget { TikTok, Kuaishou }

public sealed record PlatformAiModelPreset(
    string Id, string Name, string Endpoint, string Model, int Timeout = 60,
    string Provider = "doubao", string Size = "3:4", string Quality = "2K", string ApiKey = "")
{
    public string[]? LegacyIds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SupportsSharedImage => !PosterImageConfigHelper.IsOpenAiImageProvider(Provider);

    public static bool IsPlatformPreset(string? id) =>
        id?.StartsWith("platform-ai:", StringComparison.Ordinal) == true;

    public override string ToString() => Name;
}

public sealed record PlatformAiServiceKey(string Origin, string Value)
{
    public static PlatformAiServiceKey? Create(string endpoint, string value)
    {
        if (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(value))
            return null;
        if (OriginOf(endpoint) is not { } origin || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("请填写有效的 HTTP(S) 服务地址和 API Key。");
        return new(origin, value.Trim());
    }

    public static string? OriginOf(string? endpoint) =>
        Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
}

public sealed record PlatformAiKeyConfiguration(PlatformAiServiceKey? Primary = null, PlatformAiServiceKey? Secondary = null)
{
    public PlatformAiModelPreset[]? TextPresets { get; init; }
    public PlatformAiModelPreset[]? ImagePresets { get; init; }
    public string DefaultTextPresetId { get; init; } = "";
    public string DefaultImagePresetId { get; init; } = "";
    public PlatformAiServiceKey[]? SharedServiceKeys { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public PlatformAiServiceKey[]? LegacyFallbackServiceKeys { get; init; }
    public string[]? RetiredImagePresetIds { get; init; }

    public PlatformAiModelPreset? FindText(string? id) =>
        Find(TextPresets, id, DefaultTextPresetId);

    public PlatformAiModelPreset? FindDoubaoImage(string? id) =>
        Find(ImagePresets, id, DefaultImagePresetId) is { SupportsSharedImage: true } preset ? preset : null;

    public bool IsRetiredImagePreset(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return false;
        var preset = Find(ImagePresets, id, DefaultImagePresetId);
        return preset is not null ? !preset.SupportsSharedImage :
            RetiredImagePresetIds?.Contains(id, StringComparer.Ordinal) == true;
    }

    public static bool HasSamePresets(PlatformAiKeyConfiguration? left, PlatformAiKeyConfiguration? right) =>
        left?.DefaultTextPresetId == right?.DefaultTextPresetId &&
        left?.DefaultImagePresetId == right?.DefaultImagePresetId &&
        left?.ActiveKey == right?.ActiveKey &&
        (left?.SharedServiceKeys ?? []).SequenceEqual(right?.SharedServiceKeys ?? []) &&
        (left?.LegacyFallbackServiceKeys ?? []).SequenceEqual(right?.LegacyFallbackServiceKeys ?? []) &&
        (left?.RetiredImagePresetIds ?? []).SequenceEqual(right?.RetiredImagePresetIds ?? []) &&
        SameCatalog(left?.TextPresets, right?.TextPresets) &&
        SameCatalog(left?.ImagePresets, right?.ImagePresets);

    private static bool SameCatalog(PlatformAiModelPreset[]? left, PlatformAiModelPreset[]? right)
    {
        left ??= [];
        right ??= [];
        return left.Length == right.Length && left.Zip(right).All(pair =>
            (pair.First with { LegacyIds = null }) == (pair.Second with { LegacyIds = null }) &&
            (pair.First.LegacyIds ?? []).SequenceEqual(pair.Second.LegacyIds ?? []));
    }

    private static PlatformAiModelPreset? Find(PlatformAiModelPreset[]? presets, string? id, string defaultId)
    {
        var selected = string.IsNullOrEmpty(id) ? defaultId : id;
        return presets?.FirstOrDefault(item => string.Equals(item.Id, selected, StringComparison.Ordinal))
            ?? presets?.FirstOrDefault(item => item.LegacyIds?.Contains(selected, StringComparer.Ordinal) == true);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public PlatformAiServiceKey? ActiveKey => Primary ?? Secondary;

    public string Resolve(string? endpoint, PlatformAiModelPreset? preset = null)
    {
        var origin = PlatformAiServiceKey.OriginOf(endpoint);
        if (origin is null)
            return "";
        if (SharedServiceKeys is { } shared)
            return shared.FirstOrDefault(key => string.Equals(key.Origin, origin, StringComparison.OrdinalIgnoreCase))?.Value ?? "";

        string? KeyFrom(PlatformAiModelPreset? model) =>
            model is { } item && !string.IsNullOrWhiteSpace(item.ApiKey) &&
            string.Equals(PlatformAiServiceKey.OriginOf(item.Endpoint), origin, StringComparison.OrdinalIgnoreCase)
                ? item.ApiKey : null;

        var key = KeyFrom(preset) ?? KeyFrom(FindText(null)) ?? KeyFrom(FindDoubaoImage(null));
        if (key is not null)
            return key;
        return ActiveKey is { } active && string.Equals(active.Origin, origin, StringComparison.OrdinalIgnoreCase)
            ? active.Value
            : LegacyFallbackServiceKeys?.FirstOrDefault(key =>
                string.Equals(key.Origin, origin, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
    }
}

public interface IPlatformAiDefaultsStore
{
    PlatformAiKeyConfiguration? Load(PlatformAiTarget platform);
    PlatformAiKeyConfiguration? LoadLegacy(PlatformAiTarget platform) => Load(platform);
    void Save(PlatformAiTarget platform, PlatformAiKeyConfiguration settings);
    SharedPlatformAiModels? LoadShared();
    void SaveShared(SharedPlatformAiModels settings);
}

/// <summary>The desktop host supplies the machine-local credential store.</summary>
public static class PlatformAiDefaults
{
    private static readonly AsyncLocal<IPlatformAiDefaultsStore?> TestStore = new();

    public static IPlatformAiDefaultsStore? Store { get; set; }
    internal static IPlatformAiDefaultsStore? Current => TestStore.Value ?? Store;

    public static PlatformAiKeyConfiguration? Load(PlatformAiTarget platform) =>
        Current?.Load(platform);

    internal static IDisposable UseStoreForTests(IPlatformAiDefaultsStore store)
    {
        var old = TestStore.Value;
        TestStore.Value = store;
        return new RestoreStore(old);
    }

    private sealed class RestoreStore(IPlatformAiDefaultsStore? old) : IDisposable
    {
        public void Dispose() => TestStore.Value = old;
    }
}
