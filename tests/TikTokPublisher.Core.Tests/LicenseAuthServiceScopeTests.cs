using FluentAssertions;
using PublisherShared.Licensing;
using System.Net;
using System.Text.Json.Nodes;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class LicenseAuthServiceScopeTests
{
    [Fact]
    public async Task LogoutWaitsForRotationAndRevokesTheLatestCredentials()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var rotationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRotation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new LicenseState { AccountUsername = "test", MachineId = "device", Token = "access-1", RefreshToken = "refresh-1" };
        string? revokedToken = null;
        var rotation = LicenseAuthService.RunSessionOperationAsync(async () =>
        {
            rotationStarted.TrySetResult();
            await finishRotation.Task.WaitAsync(timeout.Token);
            state = new LicenseState { AccountUsername = "test", MachineId = "device", Token = "access-2", RefreshToken = "refresh-2" };
            return state;
        }, timeout.Token);

        await rotationStarted.Task.WaitAsync(timeout.Token);
        var logout = LicenseAuthService.LogoutAsync(() => state, (session, _) =>
        {
            revokedToken = session.RefreshToken;
            return Task.CompletedTask;
        }, () => state = new LicenseState(), timeout.Token);
        Assert.False(logout.IsCompleted);
        Assert.Null(revokedToken);
        finishRotation.TrySetResult();
        await Task.WhenAll(rotation, logout).WaitAsync(timeout.Token);
        Assert.Equal("refresh-2", revokedToken);
        Assert.False(state.IsActivated());
    }

    [Fact]
    public void AccessRotationUsesExpiryAndRetainsPendingRefreshOperations()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new LicenseState { RefreshToken = "test", AccessExpiresAt = now.AddMinutes(10).ToUnixTimeSeconds() };
        LicenseAuthService.ShouldRotateAccessToken(session, now).Should().BeFalse();
        LicenseAuthService.ShouldRotateAccessToken(session, now.AddMinutes(6)).Should().BeTrue();
        session.RefreshRequestId = Guid.NewGuid().ToString("N");
        LicenseAuthService.ShouldRotateAccessToken(session, now).Should().BeTrue();
        session.RefreshToken = "";
        LicenseAuthService.ShouldRotateAccessToken(session, now).Should().BeFalse();
    }

    [Fact]
    public async Task UploadWaitsForSuccessfulVerificationAndOnlyStartsOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var offline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var online = new TaskCompletionSource<LicenseState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var uploads = 0;
        var logs = new List<string>();
        async Task RunAsync()
        {
            await LicenseQueueAccess.WaitForVerificationAsync(ct =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new LicenseNetworkException("offline");
                return online.Task.WaitAsync(ct);
            }, TimeSpan.Zero, line =>
            {
                logs.Add(line);
                if (line.Contains("暂停"))
                    offline.TrySetResult();
            }, timeout.Token);
            Interlocked.Increment(ref uploads);
        }
        var work = RunAsync();
        await offline.Task.WaitAsync(timeout.Token);
        uploads.Should().Be(0);
        online.SetResult(new LicenseState());
        await work.WaitAsync(timeout.Token);
        uploads.Should().Be(1);
        logs.Should().HaveCount(2);
    }

    [Fact]
    public async Task RejectedSessionDoesNotRetryAndManualStopCancelsTheNetworkWait()
    {
        await Assert.ThrowsAsync<LicenseRejectedException>(() => LicenseQueueAccess.WaitForVerificationAsync(
            _ => throw new LicenseRejectedException("revoked"), TimeSpan.Zero, null, CancellationToken.None));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LicenseQueueAccess.WaitForVerificationAsync(
                _ => throw new LicenseNetworkException("offline"), TimeSpan.FromMinutes(1), _ => stop.Cancel(), stop.Token));
    }

    [Theory]
    [InlineData("https://xinge.dramaflow.vip", true)]
    [InlineData("HTTPS://XINGE.DRAMAFLOW.VIP:443/", true)]
    [InlineData("http://xinge.dramaflow.vip", false)]
    [InlineData("https://xinge.dramaflow.vip:444", false)]
    [InlineData("https://xinge.dramaflow.vip/manage", false)]
    [InlineData("https://xinge.dramaflow.vip?query=1", false)]
    [InlineData("https://other.example", false)]
    [InlineData("https://xinge.dramaflow.vip@other.example", false)]
    public void OfficialOriginRejectsUntrustedServerConfiguration(string origin, bool trusted) =>
        LicenseServerTrust.IsTrustedOrigin(origin).Should().Be(trusted);

    [Fact]
    public async Task RuntimeBlocksCredentialsBeforeTheTransportAndDoesNotFollowRedirectResponses()
    {
        using var transport = new RecordingTransport();
        using var client = new HttpClient(new LicenseServerTrust.OriginHandler(transport));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.PostAsync("https://other.example/login", new StringContent("synthetic credential")));
        transport.RequestCount.Should().Be(0);

        using var response = await client.PostAsync(LicenseServerTrust.ProductionOrigin + "/login", new StringContent("synthetic credential"));
        response.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
        transport.RequestCount.Should().Be(1);
    }

    [Theory]
    [InlineData("https://xinge.dramaflow.vip", true)]
    [InlineData("https://manjushortdrama.dramaflow.vip", false)]
    [InlineData("", false)]
    public void LoginFormDoesNotPrefillPasswordsSavedForAnUntrustedOrigin(string origin, bool allowsPrefill)
    {
        var settings = new TikTokPublisher.Core.Models.ClientSettings
        {
            AuthServerUrl = origin,
            AuthPassword = "test-only",
        };

        TikTokPublisher.Core.Licensing.LicenseSettingsBridge.ResolveSavedPassword(settings)
            .Should().Be(allowsPrefill ? "test-only" : "");
    }

    [Fact]
    public void ImportedUntrustedServerCannotCarryItsCredentialsToTheOfficialServer()
    {
        var settings = JsonNode.Parse("""{"auth_server_url":"http://other.example","auth_account":"example","auth_password":"test-only","setting":true}""")!.AsObject();
        PublisherConfigTransfer.SanitizeAuthorizationSettings(settings);
        settings["auth_server_url"]!.GetValue<string>().Should().Be(LicenseServerTrust.ProductionOrigin);
        settings.ContainsKey("auth_password").Should().BeFalse();
        settings.ContainsKey("auth_account").Should().BeFalse();
        settings["setting"]!.GetValue<bool>().Should().BeTrue();
    }

    [Theory]
    [InlineData(" https://EXAMPLE.org:8443/ ", "https://example.org:8443")]
    [InlineData("https://example.org:443/", "https://example.org")]
    [InlineData("http://example.org", "")]
    [InlineData("https://example.org/path", "")]
    [InlineData("https://example.org/../", "")]
    [InlineData("https://example.org?x=1", "")]
    [InlineData("https://user@example.org", "")]
    [InlineData("https://example.org#test", "")]
    [InlineData("", "")]
    public void LoginServerAcceptsOnlyHttpsOrigins(string input, string expected)
    {
        LicenseServerTrust.TryNormalizeServer(input, out var actual).Should().Be(expected.Length > 0);
        actual.Should().Be(expected);
    }

    [Fact]
    public void CustomServerRequiresConfirmationAndCannotReceiveAnotherSessionsToken()
    {
        var state = new LicenseState { ServerUrl = "https://auth.example:8443" };
        LicenseServerTrust.MatchesSession(state.ServerUrl, state).Should().BeFalse();
        state.CustomServerConfirmed = true;
        LicenseServerTrust.MatchesSession("https://AUTH.example:8443/", state).Should().BeTrue();
        LicenseServerTrust.MatchesSession("https://auth.example", state).Should().BeFalse();
        LicenseServerTrust.MatchesSession(LicenseServerTrust.ProductionOrigin, state).Should().BeFalse();
        LicenseServerTrust.LoginAddress(null, state).Should().Be(state.ServerUrl);
        LicenseServerTrust.LoginAddress("https://other.example/", state).Should().Be("https://other.example");
    }

    [Fact]
    public async Task InteractiveLoginTransportIsPinnedToTheSelectedServer()
    {
        using var transport = new RecordingTransport();
        using var client = new HttpClient(new LicenseServerTrust.OriginHandler(transport, "https://auth.example:8443"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://auth.example/login"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(LicenseServerTrust.ProductionOrigin));
        using var result = await client.GetAsync("https://auth.example:8443/login");
        result.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
        transport.RequestCount.Should().Be(1);
    }

    private sealed class RecordingTransport : HttpMessageHandler
    {
        internal int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://other.example/login");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public void IsSameLoginScope_AcceptsSharedCanonicalIdentity()
    {
        var previous = State("https://manage.example/", "machine-a", "old-name", "same@example.test");
        var current = State("https://MANAGE.example", "MACHINE-A", "new-name", "same@example.test");

        LicenseAuthService.IsSameLoginScope(previous, current).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://other.example", "machine-a", "user-a", "a@example.test")]
    [InlineData("https://manage.example", "machine-b", "user-a", "a@example.test")]
    [InlineData("https://manage.example", "machine-a", "user-b", "b@example.test")]
    public void IsSameLoginScope_RejectsDifferentOwnerServerOrMachine(
        string serverUrl,
        string machineId,
        string username,
        string email)
    {
        var previous = State("https://manage.example", "machine-a", "user-a", "a@example.test");
        var current = State(serverUrl, machineId, username, email);

        LicenseAuthService.IsSameLoginScope(previous, current).Should().BeFalse();
    }

    private static LicenseState State(
        string serverUrl,
        string machineId,
        string username,
        string email) => new()
    {
        ServerUrl = serverUrl,
        MachineId = machineId,
        AccountUsername = username,
        Email = email,
        LicenseKey = username,
        Token = "token",
    };
}
