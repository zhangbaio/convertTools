namespace TikTokPublisher.Core.Services;

public enum PlatformAiTarget { TikTok, Kuaishou }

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

    internal static string? OriginOf(string? endpoint) =>
        Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
}

public sealed record PlatformAiKeyConfiguration(PlatformAiServiceKey? Primary = null, PlatformAiServiceKey? Secondary = null)
{
    public string Resolve(string? endpoint)
    {
        var origin = PlatformAiServiceKey.OriginOf(endpoint);
        if (origin is null)
            return "";
        if (Primary is { } primary && string.Equals(primary.Origin, origin, StringComparison.OrdinalIgnoreCase))
            return primary.Value;
        if (Secondary is { } secondary && string.Equals(secondary.Origin, origin, StringComparison.OrdinalIgnoreCase))
            return secondary.Value;
        return "";
    }
}

public interface IPlatformAiDefaultsStore
{
    PlatformAiKeyConfiguration? Load(PlatformAiTarget platform);
    void Save(PlatformAiTarget platform, PlatformAiKeyConfiguration settings);
}

/// <summary>The desktop host supplies the machine-local credential store.</summary>
public static class PlatformAiDefaults
{
    private static readonly AsyncLocal<IPlatformAiDefaultsStore?> TestStore = new();

    public static IPlatformAiDefaultsStore? Store { get; set; }

    public static PlatformAiKeyConfiguration? Load(PlatformAiTarget platform) =>
        (TestStore.Value ?? Store)?.Load(platform);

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
