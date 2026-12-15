using System.Text.Json;
using PlatformPublisher.Kuaishou.Analytics;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouCoreDataPlayTests
{
    private static readonly DateOnly Start = new(2026, 12, 8);
    private static readonly DateOnly End = new(2026, 12, 10);

    [Fact]
    public async Task RequestsHistoricalCoreDataAndReturnsOnlyDailyVideoPlayCounts()
    {
        using var cancellation = new CancellationTokenSource();
        var gateway = new Gateway("""
            {"result":1,"data":{"totalCount":6,"mappingMap":{"displayPlayCnt":"视频-播放量"},"coreDataList":[
              {"reportDateHour":"2026-12-09 00:00","displayPlayCnt":18597},
              {"reportDateHour":"2026-12-08 00:00","displayPlayCnt":0},
              {"reportDateHour":"2026-12-09 09:00","displayPlayCnt":850},
              {"reportDateHour":"2026-12-10 00:00","displayPlayCnt":null,"displayLikeCnt":8},
              {"reportDateHour":"2026-12-07 00:00","displayPlayCnt":381},
              {"reportDateHour":"2026-12-11 00:00","displayPlayCnt":123}
            ]}}
            """);

        var result = await KuaishouWorksPlayApi.CollectAsync(gateway, Start, End, cancellation.Token);

        Assert.Equal("https://kdj.kuaishou.com/rest/ad/native/series/reportdata/getCoreData", gateway.Url);
        Assert.Equal(cancellation.Token, gateway.Token);
        using var request = JsonDocument.Parse(Assert.IsType<string>(gateway.Body));
        Assert.Equal(1, request.RootElement.GetProperty("source").GetInt32());
        Assert.Equal("2026-12-08", request.RootElement.GetProperty("startDate").GetString());
        Assert.Equal("2026-12-10", request.RootElement.GetProperty("endDate").GetString());
        Assert.Equal("displayPlayCnt", Assert.Single(request.RootElement.GetProperty("selectColumns").EnumerateArray()).GetString());
        Assert.Equal(2, result.Count);
        Assert.Equal(0, result[Start]);
        Assert.Equal(18597, result[Start.AddDays(1)]);
        Assert.False(result.ContainsKey(End));
    }

    [Fact]
    public async Task EmptyRowsAreReportedAsUnavailable()
    {
        var gateway = new Gateway("""{"result":1,"data":{"coreDataList":[]}}""");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouWorksPlayApi.CollectAsync(gateway, Start, End, CancellationToken.None));
        Assert.Contains("暂无每日播放量", error.Message);
    }

    [Fact]
    public async Task ConflictingValuesForOneDayAreRejected()
    {
        var gateway = new Gateway("""
            {"result":1,"data":{"coreDataList":[
              {"reportDate":"2026-12-08","displayPlayCnt":10},
              {"reportDateHour":"2026-12-08 00:00","displayPlayCnt":15}
            ]}}
            """);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouWorksPlayApi.CollectAsync(gateway, Start, End, CancellationToken.None));
        Assert.Contains("多条不同", error.Message);
    }

    private sealed class Gateway(string response) : IKuaishouKdjGateway
    {
        public string? Url { get; private set; }
        public string? Body { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task<string> PostJsonAsync(string url, string body, CancellationToken cancellationToken)
        {
            Url = url;
            Body = body;
            Token = cancellationToken;
            return Task.FromResult(response);
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
