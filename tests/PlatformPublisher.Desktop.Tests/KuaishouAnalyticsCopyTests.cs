using System.Globalization;
using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Analytics.Services;
using PlatformPublisher.Desktop.ViewModels;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouAnalyticsCopyTests
{
    [Theory]
    [InlineData("个人")]
    [InlineData("企业")]
    public void CopyIncludesAccountTypeAndUsesInvariantDecimalFormatting(string edition)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var row = Row(hasCompleteMonth: true, sharedSupplier: false, amount: 356.04m, edition: edition);
            Assert.Equal(string.Join(Environment.NewLine,
                $"昵称：星糯剧场（{edition}）", "播放量：278266", "金额：356.04", "万播：12.79"), row.MonthlyCopyText);
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
    }

    [Theory]
    [InlineData(false, false, true, "—", "356.04", "—")]
    [InlineData(true, true, true, "278266", "—", "—")]
    [InlineData(true, false, false, "278266", "0.00", "0.00")]
    public void CopyMarksPartialOrSharedAmountsAndPreservesZero(bool complete, bool shared, bool nonzero,
        string views, string amount, string price)
    {
        var row = Row(complete, shared, nonzero ? 356.04m : 0m);
        Assert.Equal(string.Join(Environment.NewLine,
            "昵称：星糯剧场（个人）", $"播放量：{views}", $"金额：{amount}", $"万播：{price}"), row.MonthlyCopyText);
    }

    private static KuaishouPlayCardViewModel Row(bool hasCompleteMonth, bool sharedSupplier, decimal amount, string edition = "个人")
    {
        var card = new KuaishouPlayCard("a", "星糯剧场", edition, "27.83万", "0", true, "", 278_266, hasCompleteMonth);
        var bill = new KuaishouMonthlyBill(new(2026, 11, 1), "supplier", "主体", amount, "审核中", DateTimeOffset.UtcNow);
        return new(card, null!, bill, false, sharedSupplier, null, "2026-11-01 至 2026-11-30");
    }
}
