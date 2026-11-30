using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using Xunit;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouAccountQueueStatusTests
{
    [Theory]
    [InlineData(false, false, "")]
    [InlineData(true, false, "执行中")]
    [InlineData(false, true, "已达上限")]
    [InlineData(true, true, "已达上限 · 执行中")]
    public void Status_text_preserves_running_and_quota_as_independent_states(
        bool running, bool quotaReached, string text)
    {
        var state = new KuaishouAccountQueueStatus(running, quotaReached);

        Assert.Equal(text, state.Text);
        Assert.Equal(text.Length > 0, state.IsVisible);
    }

    [Fact]
    public void Quota_from_registration_is_scoped_by_account_and_edition_and_expires_at_until()
    {
        var quota = new KuaishouDispatchQuota();
        var accounts = JsonSerializer.Deserialize<List<KuaishouDispatchQuota.Account>>("""
            [
              {"id":"Account-A","edition":"personal","until":"2026-12-01T00:00:00+08:00"},
              {"id":"Account-B","edition":"enterprise","until":"2026-12-01T01:00:00+08:00"}
            ]
            """);
        var firstExpiry = new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero);
        var before = firstExpiry.AddSeconds(-1);

        Assert.True(quota.Replace(accounts));
        Assert.False(quota.Replace(accounts));
        Assert.True(quota.IsFull(" account-a ", before, PublishPlatform.KuaishouPersonalRevenue));
        Assert.False(quota.IsFull("account-a", before, PublishPlatform.KuaishouEnterpriseRevenue));
        Assert.True(quota.IsFull("account-b", before, PublishPlatform.KuaishouEnterpriseRevenue));
        Assert.False(quota.IsFull("account-c", before, PublishPlatform.KuaishouEnterpriseRevenue));
        Assert.True(quota.IsFull("account-a", before));
        Assert.False(quota.IsFull("account-a", firstExpiry, PublishPlatform.KuaishouPersonalRevenue));
        Assert.True(quota.IsFull("account-b", firstExpiry, PublishPlatform.KuaishouEnterpriseRevenue));
    }

    [Fact]
    public void An_omitted_snapshot_keeps_valid_quota_and_an_empty_snapshot_clears_it()
    {
        var quota = new KuaishouDispatchQuota();
        var now = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
        Assert.True(quota.Replace([
            new("account-a", null, "2026-12-01T00:00:00+08:00"),
            new("account-b", "enterprise", "invalid-until"),
        ]));

        Assert.False(quota.Replace(null));
        Assert.True(quota.IsFull("account-a", now, PublishPlatform.KuaishouPersonalRevenue));
        Assert.True(quota.IsFull("account-a", now, PublishPlatform.KuaishouEnterpriseRevenue));
        Assert.False(quota.IsFull("account-b", now, PublishPlatform.KuaishouEnterpriseRevenue));

        Assert.True(quota.Replace([]));
        Assert.False(quota.IsFull("account-a", now, PublishPlatform.KuaishouPersonalRevenue));
        Assert.False(quota.Replace([]));
    }
}
