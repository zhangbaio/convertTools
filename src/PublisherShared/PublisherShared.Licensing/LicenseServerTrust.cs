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

    internal static string RequireOrigin(string? value)
    {
        if (!IsTrustedOrigin(value))
            throw new LicenseServiceException(InvalidServerMessage);
        return ProductionOrigin;
    }

    public static HttpClient CreateHttpClient(TimeSpan timeout) =>
        new(new OriginHandler(new HttpClientHandler { AllowAutoRedirect = false })) { Timeout = timeout };

    internal sealed class OriginHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { IsAbsoluteUri: true, UserInfo.Length: 0 } uri ||
                !IsTrustedOrigin(uri.GetLeftPart(UriPartial.Authority)))
                throw new HttpRequestException(InvalidServerMessage);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
