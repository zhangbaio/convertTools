using System.Text.Json;
using TikTokPublisher.Ui.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

public sealed class XingeStartupRegistrationTests
{
    [Fact]
    public async Task RegistersBeforeHistoryAndRenewsPresenceWithSyncingState()
    {
        var full = CreateSnapshot();
        var history = new TaskCompletionSource<XingeRemoteRegistrationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await XingeRemoteCommandService.RegisterStartupAsync(
            full,
            ct =>
            {
                Assert.Equal(1, registered);
                return history.Task.WaitAsync(ct);
            },
            (pending, _) =>
            {
                Assert.Equal("profile-1", pending.AccountProfiles[0].Id);
                Assert.True(pending.AccountProfiles[0].AuthReady);
                Assert.True(pending.DispatchSyncing);
                Assert.Null(pending.AccountProfiles[0].UploadedToday);
                if (++registered == 2)
                    history.TrySetResult(full);
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(25),
            timeout.Token);

        Assert.Equal(2, registered);
        Assert.Same(full, result);
        Assert.Single(result.AccountProfiles[0].UploadedToday!);
    }

    [Fact]
    public async Task HistoryFailureLeavesDispatchDisabled()
    {
        var registered = new List<XingeRemoteRegistrationSnapshot>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => XingeRemoteCommandService.RegisterStartupAsync(
            CreateSnapshot(),
            _ => Task.FromException<XingeRemoteRegistrationSnapshot>(new IOException("scan failed")),
            (pending, _) =>
            {
                registered.Add(pending);
                return Task.CompletedTask;
            },
            TimeSpan.FromSeconds(30),
            timeout.Token));

        Assert.True(Assert.Single(registered).DispatchSyncing);
    }

    [Fact]
    public void Automatic_quota_gate_includes_the_local_platform_limit_for_only_that_account()
    {
        var service = new XingeRemoteCommandService
        {
            IsLocalDailyLimitReached = id => id == "limited",
        };

        Assert.True(service.IsAccountQuotaFull(" limited "));
        Assert.False(service.IsAccountQuotaFull("available"));
        Assert.False(service.IsAccountQuotaFull(null));
        service.IsLocalDailyLimitReached = _ => false;
        Assert.False(service.IsAccountQuotaFull("limited"));
    }

    [Theory]
    [InlineData("local-marker", "local-folder", "server-account", "local-marker")]
    [InlineData(null, "local-folder", "server-account", "local-folder")]
    [InlineData(null, null, "server-account", "server-account")]
    [InlineData(null, null, "", "command-only")]
    public void Recovery_resolves_the_account_even_when_the_local_project_is_not_imported(
        string? marker, string? location, string serverAccount, string expected)
    {
        var assignment = new XingeRemoteCommandService.XingeOpenAutoPublishAssignment
        {
            AccountProfileId = serverAccount,
            Command = JsonSerializer.Deserialize<JsonElement>("""
                {"command":"tiktok_upload_series","titles":["Drama"],"auto_publish_assignment_id":17,"account_profile_id":"command-only"}
                """),
        };

        Assert.Equal(expected, MainViewModel.RecoveryAccountId(assignment, marker, location));
    }

    private static XingeRemoteRegistrationSnapshot CreateSnapshot() =>
        new("workspace", "profile-1", "hgoffline",
        [
            new("profile-1", "Test account", true, true,
                [new("series-1", "Test series", "2026-11-23T20:00:00+08:00")]),
        ]);
}
