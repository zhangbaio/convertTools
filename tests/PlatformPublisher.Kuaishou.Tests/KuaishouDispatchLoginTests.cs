using System.Net;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouDispatchLoginTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, null, KuaishouDispatchLoginState.Expired)]
    [InlineData(HttpStatusCode.Redirect, "https://passport.kuaishou.com/pc/account/login", KuaishouDispatchLoginState.Expired)]
    [InlineData(HttpStatusCode.Forbidden, null, KuaishouDispatchLoginState.Unknown)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, KuaishouDispatchLoginState.Unknown)]
    public void OnlyExplicitLoginRejectionExpiresAccount(HttpStatusCode status, string? location, KuaishouDispatchLoginState expected)
    {
        var redirect = location is null ? null : new Uri(location);
        Assert.Equal(expected, KuaishouApiSession.AssessDispatchLoginResponse(status, redirect, ""));
    }

    [Fact]
    public void ASuccessfulResponseMustContainAnOperatorIdentity()
    {
        const string valid = """{"result":1,"data":{"userId":123,"name":"test"}}""";
        Assert.Equal(KuaishouDispatchLoginState.Verified, KuaishouApiSession.AssessDispatchLoginResponse(HttpStatusCode.OK, null, valid));
        Assert.Equal(KuaishouDispatchLoginState.Unknown, KuaishouApiSession.AssessDispatchLoginResponse(HttpStatusCode.OK, null, "{}"));
    }
}
