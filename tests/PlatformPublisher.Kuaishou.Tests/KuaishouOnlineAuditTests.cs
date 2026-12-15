using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouOnlineAuditTests
{
    private static KuaishouOnlineSeries Row(int id, int status = 5) =>
        KuaishouOnlineSeriesService.Parse(JsonSerializer.SerializeToElement(new
        {
            seriesId = id, seriesName = "示例", seriesAuditStatus = status, canEdit = true
        }));

    [Fact]
    public async Task FetchesOnlyMissingRejectedRowsAndKeepsReasonsWithTheirIds()
    {
        var gateway = new Gateway();
        var rows = await KuaishouOnlineSeriesService.WithReasonsAsync(gateway,
            [Row(1), Row(2), Row(3), Row(4, 4), Row(5) with { Reason = "已有原因" }, Row(6)], default);
        Assert.Equal(4, gateway.Calls);
        Assert.Equal("剧名与简介需要修改", rows[0].DisplayReason);
        Assert.True(rows[0].CanRepair);
        Assert.Contains("第 2 集", rows[1].DisplayReason);
        Assert.Contains("视频重复", rows[1].DisplayReason);
        Assert.False(rows[1].CanRepair);
        Assert.Contains("加载失败", rows[2].DisplayReason);
        Assert.Equal("—", rows[3].DisplayReason);
        Assert.Equal("已有原因", rows[4].DisplayReason);
        Assert.Equal("平台未返回拒审原因", rows[5].DisplayReason);
        Assert.All(rows.Skip(2), x => Assert.False(x.CanRepair));
    }

    [Fact]
    public async Task PropagatesCancellationBeforeRequest()
    {
        var gateway = new Gateway();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KuaishouOnlineSeriesService.WithReasonsAsync(gateway, [Row(1)], new CancellationToken(true)));
        Assert.Equal(0, gateway.Calls);
    }

    private sealed class Gateway : IKuaishouKdjGateway
    {
        public int Calls;

        public Task<string> PostJsonAsync(string url, string body, CancellationToken ct)
        {
            Assert.EndsWith("/native/series/content/manage/info/auditFailReason", url);
            Interlocked.Increment(ref Calls);
            using var document = JsonDocument.Parse(body);
            return Task.FromResult(document.RootElement.GetProperty("seriesId").GetInt64() switch
            {
                1 => """{"result":1,"data":{"seriesFailReason":{"title":"示例","failReason":"剧名与简介需要修改"},"episodeFailReasonList":null}}""",
                2 => """{"result":1,"data":{"seriesFailReason":null,"episodeFailReasonList":[{"episodeSeqNo":2,"failReason":"视频重复"}]}}""",
                3 => throw new HttpRequestException(),
                6 => """{"result":1,"data":{"seriesFailReason":null,"episodeFailReasonList":[]}}""",
                _ => throw new NotSupportedException()
            });
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
