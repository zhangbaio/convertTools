using PublisherShared.Licensing;
using TikTokPublisher.Ui.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class XingeRemoteQuotaCacheTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Management_and_other_connections_cannot_read_cached_xinge_limits()
    {
        using var original = new CancellationTokenSource();
        var cache = new XingeRemoteQuotaCache();
        cache.Reset("original", original.Token);
        Assert.True(cache.Replace("original", original.Token, Accounts()));
        Assert.Equal("XINGE 派单额度已满 5/5", cache.GetText("profile", "original", Now));
        Assert.False(cache.IsFull("profile", null, Now));
        Assert.Empty(cache.GetText("profile", null, Now));
        Assert.Empty(cache.GetFullAccountIds("another", Now));
        Assert.False(cache.IsFull("profile", "original", Now.AddDays(1)));
    }

    [Fact]
    public void Stopped_and_old_workers_cannot_restore_the_old_quota()
    {
        using var original = new CancellationTokenSource();
        using var restarted = new CancellationTokenSource();
        var cache = new XingeRemoteQuotaCache();
        cache.Reset("xinge", original.Token);
        Assert.True(cache.Replace("xinge", original.Token, Accounts()));
        cache.Reset(null);
        Assert.False(cache.Replace("xinge", original.Token, Accounts()));
        cache.Reset("xinge", restarted.Token);
        Assert.False(cache.Replace("xinge", original.Token, Accounts()));
        Assert.Empty(cache.GetText("profile", "xinge", Now));
        Assert.True(cache.Replace("xinge", restarted.Token, Accounts()));
        restarted.Cancel();
        Assert.False(cache.IsFull("profile", "xinge", Now));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("management", false)]
    [InlineData("management", true)]
    public void Signed_in_management_displays_manual_mode(string serverKind, bool dispatchFlag)
    {
        var state = new LicenseState
        {
            ServerUrl = "https://manage.example", ServerKind = serverKind, XingeRemoteDispatch = dispatchFlag,
            AccountUsername = "profile-owner", MachineId = "test-device", Token = "fixture",
        };
        Assert.Equal("管理系统已登录 · 手动模式", XingeRemoteCommandService.StatusWithoutDispatch(state));
    }

    private static XingeRemoteQuotaCache.Account[] Accounts() =>
        [new("profile", Now.AddHours(12).ToString("O"), 5, 5)];
}
