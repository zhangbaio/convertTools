using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouShelfReportTests
{
    private static readonly KuaishouOnlineSeries Row =
        new("42", "示例剧集", "", "已下架", "审核通过", "", "漫剧", "", true, true);

    [Theory]
    [InlineData("自动跳过 · 短剧状态不可上架", "短剧状态不可上架")]
    [InlineData("已跳过 · 自动跳过 · 禁止上架", "禁止上架")]
    [InlineData("平台未开放上架权限", "平台未开放上架权限")]
    public void Explanation_does_not_duplicate_result_label(string message, string expected)
    {
        Assert.Equal(expected, KuaishouShelfResultWindow.Explanation(new(Row, ShelfDecision.Skipped, message)));
    }

    [Fact]
    public void Report_keeps_full_snapshot_after_skip_is_released()
    {
        var skip = new SavedShelfSkip("42", "短剧状态不可上架", "1", "2026-01-01");
        var skipped = new ShelfDetail(Row, ShelfDecision.Skipped, "自动跳过 · 短剧状态不可上架", skip);
        var second = Row with { Id = "43", Title = "第二部" };
        var plan = new KuaishouShelfPreview(new("123", "账号"), PublishPlatform.KuaishouEnterpriseRevenue,
            true, [second], [skipped]);
        var report = new KuaishouShelfReport(plan, DateTimeOffset.Now);
        Assert.Equal(1, report.Remaining);
        report.Items.Add(new(second, ShelfDecision.Online, "已上架"));
        report.Released.Add(skip);
        Assert.Equal(0, report.Remaining);
        Assert.Contains("UID 123", report.Account);
        Assert.Contains("企业版", report.Account);
        Assert.Equal(skipped, report.Items[0]);
        Assert.Equal("上架成功", KuaishouShelfResultWindow.Explanation(report.Items[1]));
    }
}
