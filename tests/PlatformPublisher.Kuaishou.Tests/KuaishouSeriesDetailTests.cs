using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;
using Service = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeriesService;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouSeriesDetailTests
{
    [Fact]
    public async Task LoadsBaseAndRejectsWrongSeries()
    {
        var gateway = new Gateway();
        var info = await Service.ReadInfoAsync(gateway, "91", default);
        Assert.Equal("IAA", info.Revenue);
        Assert.Equal("分账", info.Promotion);
        Assert.Equal("漫剧", info.Category);
        Assert.Equal("是", info.Finished);
        Assert.Equal("测试", info.Description);
        Assert.Empty(info.Price);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ReadInfoAsync(gateway, "92", default));
    }

    [Fact]
    public async Task JoinsMultiplePagesByEpisodeIdAndPrefersQueryDuration()
    {
        var list = await Service.ReadEpisodesAsync(new Gateway(), "91", default);
        Assert.Empty(list.Warning);
        Assert.Equal(2, list.Rows.Length);
        Assert.Equal("9901", list.Rows[0].VideoId);
        Assert.Equal("01:56", list.Rows[0].Duration);
        Assert.Equal("00:55", list.Rows[1].Duration);
        Assert.False(list.Rows[0].Abnormal);
        Assert.True(list.Rows[1].Abnormal);
        Assert.Equal("视频重复", list.Rows[1].Reason);
    }

    [Theory]
    [InlineData("episodes")]
    [InlineData("episodeInfo")]
    public async Task PreservesAvailableDataWhenOneEndpointFails(string failing)
    {
        var list = await Service.ReadEpisodesAsync(new Gateway(failing), "91", default);
        Assert.NotEmpty(list.Warning);
        Assert.Equal(2, list.Rows.Length);
        Assert.Equal("是", list.Rows[0].Uploaded);
        if (failing == "episodeInfo") Assert.Empty(list.Rows[0].VideoId);
        else Assert.Empty(list.Rows[0].Status);
    }

    [Fact]
    public async Task CancellationDoesNotRetryThroughFallback()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service.ReadEpisodesAsync(new Gateway(), "91", new CancellationToken(true)));
    }

    private sealed class Gateway(string? failing = null) : IKuaishouKdjGateway
    {
        public Task<string> PostJsonAsync(string url, string body, CancellationToken ct)
        {
            if (failing != null && url.EndsWith(failing)) throw new HttpRequestException("模拟失败");
            using var request = JsonDocument.Parse(body);
            if (url.EndsWith("/query/detail/base"))
                return Task.FromResult("""{"result":1,"data":{"contentBaseInfoVO":{"seriesId":91,"episodeTypeDesc":"漫剧","seriesDesc":"测试","isFinished":1,"seriesRevenueList":[{"desc":"iaa"}],"seriesPromotionList":[{"desc":"分账"}]}}}""");
            if (url.EndsWith("/query/detail/episodes"))
            {
                int page = request.RootElement.GetProperty("pageQueryParam").GetProperty("pageIndex").GetInt32();
                Assert.InRange(page, 1, 2);
                return Task.FromResult(JsonSerializer.Serialize(new { result = 1, data = new { totalCount = 2, data = new[]
                {
                    new { episodeId = 100 + page, episodeSeqNo = page, episodeName = "剧集", videoUrl = "sample",
                        videoDuration = page == 1 ? 0 : 55000, auditStatusDesc = "审核中", auditReason = page == 2 ? "视频重复" : "" }
                } } }));
            }
            Assert.EndsWith("/manage/info/episodeInfo", url);
            return Task.FromResult("""{"result":1,"data":{"seriesId":91,"episodeInfoList":[{"episodeId":102,"episodeSeqNo":2,"videoResourceId":9902,"videoDuration":3000},{"episodeId":101,"episodeSeqNo":1,"videoResourceId":9901,"videoDuration":116000}]}}""");
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
