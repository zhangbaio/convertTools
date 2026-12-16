using PlatformPublisher.Desktop.Services;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouUidBadgeTests
{
    [Fact]
    public void DifferentAccountsKeepTheirColorsAndLeadingZeros()
    {
        var ids = new[] { "5960897588", "123450508", "67890400", "98760001" };
        var badges = KuaishouUidBadge.ForNamesakes(ids);
        var reordered = KuaishouUidBadge.ForNamesakes(ids.Reverse());
        Assert.Equal("7588", badges[ids[0]].Text);
        Assert.Equal("0508", badges[ids[1]].Text);
        Assert.Equal(4, badges.Values.Select(b => b.Foreground).Distinct().Count());
        foreach (var id in ids)
        {
            Assert.True(badges[id].Visible);
            Assert.Contains(id, badges[id].Hint);
            Assert.False(badges[id].ShowFullId);
            Assert.Equal(badges[id], reordered[id]);
        }
    }

    [Fact]
    public void UniqueAndUnboundAccountsDoNotReceiveUidBadges()
    {
        Assert.Empty(KuaishouUidBadge.ForNamesakes(["123"]));
        Assert.Empty(KuaishouUidBadge.ForNamesakes(["123", "123", ""]));
        Assert.False(KuaishouUidBadge.Empty.Visible);
    }

    [Fact]
    public void AdditionalAccountsDoNotRepeatTheFirstFourColors()
    {
        var badges = KuaishouUidBadge.ForNamesakes(["1", "2", "3", "4", "5", "6"]);
        Assert.Equal(6, badges.Values.Select(b => b.Foreground.ToString()).Distinct().Count());
    }

    [Fact]
    public void MatchingTailsKeepFullIdentifiersAvailable()
    {
        var badges = KuaishouUidBadge.ForNamesakes(["1000508", "2000508", "1000508", ""]);
        Assert.Equal(2, badges.Count);
        Assert.All(badges.Values, badge => Assert.True(badge.ShowFullId));
        Assert.NotEqual(badges["1000508"].Background, badges["2000508"].Background);
    }
}
