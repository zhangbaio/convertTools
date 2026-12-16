using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouLoginIconTests
{
    [Fact]
    public void MissingAndExpiredSessionsHaveDifferentSymbols()
    {
        Assert.Same(KuaishouLoginIcon.Unknown, KuaishouLoginIcon.Resolve(null, null, 0, null).Icon);
        Assert.Same(KuaishouLoginIcon.Unknown, KuaishouLoginIcon.Resolve(KuaishouDispatchLoginState.Expired, false, 0, null).Icon);
        Assert.Same(KuaishouLoginIcon.Expired, KuaishouLoginIcon.Resolve(KuaishouDispatchLoginState.Expired, true, 0, null).Icon);
    }

    [Fact]
    public void ManualVerificationTakesPriorityOverCachedStatus()
    {
        const KuaishouDispatchLoginState state = KuaishouDispatchLoginState.Verified;
        Assert.Same(KuaishouLoginIcon.Checking, KuaishouLoginIcon.Resolve(state, true, 3, "验证中").Icon);
        Assert.Same(KuaishouLoginIcon.Warning, KuaishouLoginIcon.Resolve(state, true, 0, "待确认").Icon);
        Assert.Same(KuaishouLoginIcon.Online, KuaishouLoginIcon.Resolve(state, true, 0, null).Icon);
    }

    [Fact]
    public void UncertainChecksPreserveLastKnownStatusUntilFailureThreshold()
    {
        Assert.Same(KuaishouLoginIcon.Checking, KuaishouLoginIcon.Resolve(KuaishouDispatchLoginState.Unknown, true, 0, null).Icon);
        Assert.Same(KuaishouLoginIcon.Online, KuaishouLoginIcon.Resolve(KuaishouDispatchLoginState.Verified, true, 2, null).Icon);
        Assert.Same(KuaishouLoginIcon.Warning, KuaishouLoginIcon.Resolve(KuaishouDispatchLoginState.Verified, true, 3, null).Icon);
        Assert.Same(KuaishouLoginIcon.Warning, KuaishouLoginIcon.Resolve(null, null, 0, "读取失败").Icon);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(10, true)]
    public void NonzeroUploadCountsUseTheOnlineIconColor(int count, bool limited)
    {
        var badge = KuaishouUploadCountBadge.Create(count, limited);
        Assert.Same(KuaishouLoginIcon.Online.Fill, badge.Foreground);
        Assert.Equal(limited, badge.Hint.Contains("已达上传上限"));
        Assert.NotSame(badge.Foreground, KuaishouUploadCountBadge.Create(0, false).Foreground);
    }
}
