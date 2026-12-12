using PublisherShared.Licensing;
using TikTokPublisher.Ui.ViewModels;
using Xunit;

namespace TikTokPublisher.Core.Tests;

public sealed class LicenseAccountDisplayTests
{
    [Fact]
    public void Current_session_shows_the_account_masked_device_and_last_check()
    {
        var model = new SystemServicesViewModel { ComputerAlias = "正在编辑的名称" };
        var verifiedAt = new DateTimeOffset(2026, 12, 9, 17, 37, 7, TimeSpan.FromHours(8));
        var expiresAt = DateTimeOffset.UtcNow.AddDays(2);
        model.UpdateLicenseDisplay(new LicenseState
        {
            AccountUsername = "test-account",
            Token = "test-token",
            MachineId = "hw1:48ef3005abcdef68a8ce95",
            LastVerifiedAt = verifiedAt.ToString("O"),
            ExpiresAt = expiresAt.ToString("O"),
        });

        Assert.Equal("test-account", model.AuthorizationAccount);
        Assert.Equal("已登录", model.AuthorizationStatus);
        Assert.Equal("hw1:48ef…ce95", model.AuthorizationDevice);
        Assert.Equal(verifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), model.AuthorizationLastVerified);
        Assert.Equal(expiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), model.AuthorizationExpiresAt);
        Assert.Equal("正在编辑的名称", model.ComputerAlias);
        Assert.Equal("更换账号", model.AuthorizationLoginLabel);
        Assert.True(model.AuthorizationActive);
    }

    [Fact]
    public void Expired_and_signed_out_states_show_status_without_retaining_previous_account_details()
    {
        var model = new SystemServicesViewModel();
        model.UpdateLicenseDisplay(new LicenseState
        {
            LicenseKey = "private-legacy-code",
            LicenseKeyMasked = "****code",
            Token = "test-token",
            MachineId = "short",
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1).ToString("O"),
        });
        Assert.Equal("已到期", model.AuthorizationStatus);
        Assert.Equal("****code", model.AuthorizationAccount);
        Assert.DoesNotContain("short", model.AuthorizationDevice);
        Assert.False(model.AuthorizationActive);

        model.UpdateLicenseDisplay(new LicenseState());
        Assert.False(model.HasAuthorizationSession);
        Assert.Equal("未登录", model.AuthorizationStatus);
        Assert.Equal("未登录", model.AuthorizationAccount);
        Assert.Equal("—", model.AuthorizationDevice);
        Assert.Equal("—", model.AuthorizationLastVerified);
        Assert.Equal("—", model.AuthorizationExpiresAt);
        Assert.Equal("登录", model.AuthorizationLoginLabel);
    }
}
