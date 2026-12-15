namespace PublisherShared.Licensing;

public static class LicenseServerTrust
{
    public const string ProductionOrigin = "https://xinge.dramaflow.vip";
    public const string InvalidServerMessage = "授权服务器地址不受信任，请使用正式授权服务器。";

    public static bool IsTrustedOrigin(string? value)
    {
        var address = (value ?? "").Trim().TrimEnd('/');
        return string.Equals(address, ProductionOrigin, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(address, ProductionOrigin + ":443", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryNormalizeServer(string? value, out string origin)
    {
        origin = "";
        var text = value?.Trim() ?? "";
        const string prefix = "https://";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            text.Any(char.IsWhiteSpace) || text.Any(char.IsControl) ||
            text[prefix.Length..].TrimEnd('/').IndexOfAny(['/', '\\', '@', '?', '#', '%']) >= 0 ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.Port <= 0 || uri.UserInfo.Length != 0)
            return false;
        origin = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    public static string LoginAddress(string? configured, LicenseState state)
    {
        if (TryNormalizeServer(configured, out var address))
            return address;
        return TryNormalizeServer(state.ServerUrl, out address) ? address : ProductionOrigin;
    }

    public static bool MatchesSession(string? address, LicenseState state) =>
        TryNormalizeServer(address, out var candidate) &&
        TryNormalizeServer(state.ServerUrl, out var saved) &&
        string.Equals(candidate, saved, StringComparison.OrdinalIgnoreCase) &&
        (IsTrustedOrigin(saved) || state.CustomServerConfirmed);

    internal static string RequireOrigin(string? value)
    {
        if (!IsTrustedOrigin(value))
            throw new LicenseServiceException(InvalidServerMessage);
        return ProductionOrigin;
    }

    public static HttpClient CreateHttpClient(TimeSpan timeout) =>
        new(new OriginHandler(new HttpClientHandler { AllowAutoRedirect = false })) { Timeout = timeout };

    internal static HttpClient CreateLoginClient(string origin) =>
        new(new OriginHandler(new HttpClientHandler { AllowAutoRedirect = false }, origin))
        {
            Timeout = TimeSpan.FromSeconds(20),
        };

    internal sealed class OriginHandler(HttpMessageHandler innerHandler, string? loginOrigin = null) : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { IsAbsoluteUri: true, UserInfo.Length: 0 } uri ||
                !TryNormalizeServer(uri.GetLeftPart(UriPartial.Authority), out var origin))
                throw new HttpRequestException(InvalidServerMessage);
            var allowed = loginOrigin is null
                ? IsTrustedOrigin(origin) || MatchesSession(origin, LicenseStore.Load())
                : string.Equals(origin, loginOrigin, StringComparison.OrdinalIgnoreCase);
            if (!allowed)
                throw new HttpRequestException(InvalidServerMessage);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
