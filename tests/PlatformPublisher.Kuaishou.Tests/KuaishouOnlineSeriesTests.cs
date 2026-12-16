using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouOnlineSeriesTests
{
    [Theory]
    [InlineData("", "上架中")]
    [InlineData("平台处理中", "平台处理中")]
    public void Uses_native_status_description_with_fallback(string description, string expected)
    {
        var row = KuaishouOnlineSeriesService.Parse(JsonSerializer.SerializeToElement(new
        {
            seriesId = 77, seriesStatus = 3, seriesStatusDesc = description, seriesAuditStatus = 4, canOnlineOffline = true
        }));
        Assert.Equal(expected, row.Sale);
        Assert.False(row.CanShelf);
        Assert.Equal("上架中", row.ShelfBlock);
    }

    [Fact]
    public void LegacyIsRejectedBeforeOpeningASession()
    {
        var config = new KuaishouPersonalConfig { UploadPortal = KuaishouOperatorPortal.Legacy };
        Assert.Throws<InvalidOperationException>(() => new KuaishouOnlineSeriesService(config,
            PublishPlatform.KuaishouEnterpriseRevenue, () => throw new NotSupportedException()));
    }

    [Fact]
    public async Task NewPlatformReadsAllPagesAndRejectsRepeatedPages()
    {
        var firstShown = false;
        var rows = await KuaishouOnlineSeriesService.ReadAsync(new Gateway(page =>
        {
            if (page == 2) Assert.True(firstShown);
            return page;
        }), null, default, (batch, total) =>
        {
            Assert.Equal(2, total);
            Assert.Single(batch);
            if (batch[0].Id == "1") firstShown = true;
        });
        Assert.Equal(["1", "2"], rows.Select(row => row.Id));
        Assert.All(rows, row => Assert.True(row.CanShelf));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouOnlineSeriesService.ReadAsync(new Gateway(_ => 1), null, default));
    }

    [Fact]
    public async Task CancelBeforeSecondPage()
    {
        using var source = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KuaishouOnlineSeriesService.ReadAsync(new Gateway(page =>
            {
                Assert.Equal(1, page);
                source.Cancel();
                return page;
            }), null, source.Token));
    }

    [Theory]
    [InlineData(4, 2, true, 0, true)]
    [InlineData(4, 3, true, 0, false)]
    [InlineData(4, 1, true, 0, false)]
    [InlineData(4, 2, false, 0, false)]
    [InlineData(4, 2, true, 100, false)]
    [InlineData(5, 2, true, 0, false)]
    [InlineData(3, 2, true, 0, false)]
    public void EligibilityMatchesNativeShelf(int audit, int sale, bool allowed, int scheduled, bool expected)
    {
        var row = KuaishouOnlineSeriesService.Parse(JsonSerializer.SerializeToElement(new
        {
            seriesId = 77, seriesAuditStatus = audit, seriesStatus = sale,
            canOnlineOffline = allowed, scheduleOnlineTime = scheduled
        }));
        Assert.Equal(expected, row.CanShelf);
        Assert.Equal(audit == 5, row.Rejected);
    }

    [Theory]
    [InlineData("剧名与简介需修改", true, true)]
    [InlineData("制作机构未填写", false, false)]
    [InlineData("承诺函未盖章", true, true)]
    [InlineData("单集封面审核未通过", true, false)]
    [InlineData("审核超时", true, false)]
    [InlineData("其他", true, false)]
    public void RepairRequiresEditableSeriesAndKnownReason(string reason, bool editable, bool expected)
    {
        var row = KuaishouOnlineSeriesService.Parse(JsonSerializer.SerializeToElement(new
        {
            seriesId = 77, seriesName = "剧名", seriesAuditStatus = 5, canEdit = editable,
            checkReasonDisplayInfo = new { rejectReason = reason }
        }));
        Assert.Equal(expected, row.CanRepair);
        Assert.Equal(reason, row.Reason);
        Assert.Throws<InvalidOperationException>(() => KuaishouOnlineSeriesService.EditableFields(
            JsonSerializer.SerializeToElement(new { seriesId = 78 }), row));
    }

    [Theory]
    [InlineData(false, false, "资料已保存", 1)]
    [InlineData(true, false, "未保存", 0)]
    [InlineData(false, true, "保存结果待核对", 1)]
    public async Task RepairChecksFreshStatusAndReadsBackWithoutCreatingSale(bool changed, bool lost, string outcome, int writes)
    {
        var service = new KuaishouOnlineSeriesService(new KuaishouPersonalConfig { ProductionOrganization = "新机构" },
            PublishPlatform.KuaishouEnterpriseRevenue, () => throw new NotSupportedException());
        var gateway = new RepairGateway(changed, lost);
        var row = KuaishouOnlineSeriesService.Parse(gateway.Series);
        var results = new List<string>();
        await service.RepairAsync(gateway, [row, row], (_, message) => results.Add(message), default);
        Assert.StartsWith(outcome, Assert.Single(results));
        Assert.Equal(writes, gateway.Writes);
    }

    [Theory]
    [InlineData(" 新机构 ", "新机构")]
    [InlineData("  ", "阳光剧场+12345")]
    public async Task PersonalRepairUsesResolvedOrganization(string manual, string expected)
    {
        var config = new KuaishouPersonalConfig
        {
            PersonalProductionOrganization = manual, KuaishouNickname = "阳光剧场", KuaishouId = "12345"
        };
        var service = new KuaishouOnlineSeriesService(config, PublishPlatform.KuaishouPersonalRevenue,
            () => throw new NotSupportedException());
        var gateway = new RepairGateway(false, false, expected);
        await service.RepairAsync(gateway, [KuaishouOnlineSeriesService.Parse(gateway.Series)], (_, _) => { }, default);
        Assert.Equal(1, gateway.Writes);
    }

    private sealed class RepairGateway(bool changed, bool lost, string organization = "新机构") : IKuaishouKdjGateway
    {
        public int Writes { get; private set; }
        public JsonElement Series => JsonSerializer.SerializeToElement(new
        {
            seriesId = 22, seriesName = "示例", seriesAuditStatus = 5, canEdit = true, rejectReason = "制作机构需核对"
        });

        public Task<string> PostJsonAsync(string url, string body, CancellationToken ct)
        {
            object data;
            if (url.EndsWith("/info/baseInfo"))
                data = new
                {
                    seriesId = 22, miniSeriesTitle = "示例", seriesContentType = 2, coverImgKey = "original",
                    productionOrg = Writes == 0 || lost ? "原机构" : organization, hasFilingNo = false,
                    copyrightProofMaterialInfoList = new[] { new { materialType = 4 } },
                    miniSeriesTagIdList = new[] { 2 }, directorInfoList = Array.Empty<object>(), displayInfoList = Array.Empty<object>()
                };
            else if (url.EndsWith("/query/list"))
                data = new { data = new[] { changed ? JsonSerializer.SerializeToElement(new { seriesId = 22, seriesAuditStatus = 4 }) : Series } };
            else
            {
                Assert.EndsWith("/update/baseInfo", url);
                using var json = JsonDocument.Parse(body);
                Assert.Equal(organization, json.RootElement.GetProperty("productionOrg").GetString());
                Assert.Equal("original", json.RootElement.GetProperty("coverImgKey").GetString());
                Writes++;
                data = new { };
            }
            return Task.FromResult(JsonSerializer.Serialize(new { result = 1, data }));
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Gateway(Func<int, int> next) : IKuaishouKdjGateway
    {
        public Task<string> PostJsonAsync(string url, string body, CancellationToken ct)
        {
            Assert.EndsWith("/native/series/content/query/list", url);
            using var request = JsonDocument.Parse(body);
            int id = next(request.RootElement.GetProperty("pageQueryParam").GetProperty("pageIndex").GetInt32());
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                result = 1, data = new { totalCount = 2, data = new[] { new
                {
                    seriesId = id, seriesName = "示例", seriesAuditStatus = 4, seriesStatus = 2, canOnlineOffline = true
                } } }
            }));
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
