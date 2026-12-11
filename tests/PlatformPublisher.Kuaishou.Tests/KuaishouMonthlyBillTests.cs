using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Analytics.Storage;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Analytics;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouMonthlyBillTests
{
    private static readonly DateOnly Start = new(2026, 11, 1);
    private static readonly DateOnly End = new(2026, 11, 30);
    private const PublishPlatform Enterprise = PublishPlatform.KuaishouEnterpriseRevenue;
    private const PublishPlatform Personal = PublishPlatform.KuaishouPersonalRevenue;

    [Fact]
    public async Task Reads_all_pages_and_deduplicates_by_bill_number()
    {
        var older = Enumerable.Range(1, 17).Select(i => Bill($"older-{i}", "99.00", "Finish",
            new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31)));
        var first = older.Concat(new[]
        {
            Bill("A", "1669.840000", "ToBeConfirmed"), Bill("B", "10.000000", "Finish"),
            Bill("void", "900.00", "Cancel"),
        }).ToArray();
        var handler = new BillHandler(
            Supply(1), Page(1, 22, first), Page(2, 22, [Bill("B", "10.000000", "Finish"), Bill("C", "0", "Finish")]));
        using var client = new HttpClient(handler);

        var result = await KuaishouMonthlyBillClient.CollectAsync(client, Enterprise, Start, End, CancellationToken.None);

        Assert.Equal(1679.84m, result.Amount);
        Assert.Equal("待确认、已完成", result.Status);
        Assert.Equal("supplier-1", result.SupplierId);
        var requested = handler.Payloads.Skip(1).Select(payload => payload.GetProperty("params")).ToArray();
        Assert.All(requested, item =>
        {
            Assert.Equal("all", item.GetProperty("settlementStatusCode").GetString());
            Assert.Equal("sc_commercial_playlet_month", item.GetProperty("sceneCode").GetString());
        });
        Assert.Equal(new[] { 1, 2 }, requested.Select(item => item.GetProperty("pageInfo").GetProperty("pageNum").GetInt32()));
    }

    [Fact]
    public async Task Refreshes_settlement_session_on_login_required_and_keeps_real_zero()
    {
        var handler = new BillHandler(new { code = 109 }, new { code = 0 }, Supply(1), Page(1, 1, [Bill("zero", "0", "Finish")]));
        using var client = new HttpClient(handler);
        var result = await KuaishouMonthlyBillClient.CollectAsync(client, Enterprise, Start, End, CancellationToken.None);
        Assert.Equal(0m, result.Amount);
        Assert.Equal(("id.kuaishou.com", HttpMethod.Get), handler.Requests[1]);
    }

    [Fact]
    public async Task Valid_empty_page_has_no_amount_but_ambiguous_supplier_is_an_error()
    {
        using var empty = new HttpClient(new BillHandler(Supply(1), Page(1, 0, [])));
        Assert.Null((await KuaishouMonthlyBillClient.CollectAsync(empty, Enterprise, Start, End, CancellationToken.None)).Amount);
        using var ambiguous = new HttpClient(new BillHandler(Supply(2)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouMonthlyBillClient.CollectAsync(ambiguous, Enterprise, Start, End, CancellationToken.None));
    }

    [Fact]
    public async Task Personal_bill_uses_the_identity_resolved_by_the_signed_in_session()
    {
        var handler = new BillHandler(Envelope("1000000001"),
            Page(1, 1, [Bill("personal-bill", "758.180000", "Review", supplier: "1000000001", scene: "sc_commercial_playlet_person")]));
        using var client = new HttpClient(handler);

        var bill = await KuaishouMonthlyBillClient.CollectAsync(client, Personal, Start, End, CancellationToken.None);

        Assert.Equal(758.18m, bill.Amount);
        Assert.Equal("审核中", bill.Status);
        Assert.Equal("1000000001", bill.SupplierId);
        Assert.Equal("3Lghe6b1mAS8vmX9", handler.Payloads[0].GetProperty("flowId").GetString());
        var identityParams = handler.Payloads[0].GetProperty("params");
        Assert.Equal("monthlySettlement", identityParams.GetProperty("type").GetString());
        Assert.False(identityParams.TryGetProperty("supplier", out _));
        var query = handler.Payloads[1].GetProperty("params");
        Assert.Equal("1000000001", query.GetProperty("appCode").GetString());
        Assert.Equal("sc_commercial_playlet_person", query.GetProperty("sceneCode").GetString());
    }

    [Fact]
    public async Task Personal_query_rejects_a_bill_for_a_different_identity()
    {
        using var client = new HttpClient(new BillHandler(Envelope("1000000001"),
            Page(1, 1, [Bill("other-bill", "10.00", "Finish", supplier: "1000000002", scene: "sc_commercial_playlet_person")])));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouMonthlyBillClient.CollectAsync(client, Personal, Start, End, CancellationToken.None));
    }

    [Fact]
    public void Cache_is_scoped_to_the_account_edition_and_month()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var repository = new AnalyticsRepository(Path.Combine(folder.FullName, "stats.db"));
            var account = new AnalyticsAccount("account", PublishPlatform.KuaishouPersonalRevenue, "测试账号", "");
            var bill = new KuaishouMonthlyBill(Start, "supplier-1", "测试主体", 1669.84m, "待确认", DateTimeOffset.Now);
            KuaishouMonthlyBillCache.Save(repository, account, bill);
            Assert.Equal(bill, KuaishouMonthlyBillCache.Load(repository, account, Start));
            Assert.Null(KuaishouMonthlyBillCache.Load(repository, account, Start.AddMonths(1)));
            Assert.Null(KuaishouMonthlyBillCache.Load(repository, account with { Platform = PublishPlatform.KuaishouEnterpriseRevenue }, Start));
            Assert.Null(KuaishouMonthlyBillCache.Load(repository, account with { Id = "other" }, Start));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static object Supply(int count) => Envelope(Enumerable.Range(1, count)
        .Select(i => new { supplier = $"supplier-{i}", supplierName = $"主体 {i}" }).ToArray());

    private static object Page(int page, int total, object[] rows) =>
        Envelope(new { settlementList = rows, pageInfo = new { pageNum = page, pageSize = 20, total } });

    private static object Envelope(object payload) => new { code = 0, data = new { outputs = new { code = 0, data = payload } } };

    private static object Bill(string id, string amount, string status, DateOnly? start = null, DateOnly? end = null,
        string supplier = "supplier-1", string scene = "sc_commercial_playlet_month") => new
    {
        appCode = supplier, sceneCode = scene, settlementNo = id, invoiceAmount = amount,
        settlementStatusCode = status,
        settlementDateFrom = Epoch(start ?? Start), settlementDateTo = Epoch(end ?? End),
    };

    private static long Epoch(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();

    private sealed class BillHandler(params object[] responses) : HttpMessageHandler
    {
        private readonly Queue<object> _responses = new(responses);
        public List<(string Host, HttpMethod Method)> Requests { get; } = [];
        public List<JsonElement> Payloads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.Host, request.Method));
            if (request.Content is { } content)
            {
                using var json = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
                Payloads.Add(json.RootElement.Clone());
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(_responses.Dequeue()) };
        }
    }
}
