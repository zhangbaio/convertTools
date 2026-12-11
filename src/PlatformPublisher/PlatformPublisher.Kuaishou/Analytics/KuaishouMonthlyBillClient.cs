using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Kuaishou.Analytics;

public sealed class KuaishouMonthlyBillClient
{
    private const string Origin = "https://spacestation-icp.kuaishou.com";
    private const string AppKey = "aPJMRnQyNXZK";
    private const string Channel = "sa_commercial_playlet";
    private const string Scene = "sc_commercial_playlet_month";
    private const string Page = Origin + "/app/" + AppKey + "/env/online/page/monthlybill?channel=" + Channel;
    private const string FlowApi = Origin + "/api/runtime/" + AppKey + "/env/online/executeFlow";
    private const string SupplierFlow = "0XcYXionjp0LfRfB";
    private const string BillListFlow = "ftT60cT2EAlGk4GV";
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    public async Task<KuaishouMonthlyBill> CollectAsync(AnalyticsAccount account, DateOnly start, DateOnly end,
        CancellationToken ct)
    {
        var authPath = KuaishouPersonalConfig.ReadAuthStatePath(new PublishJob
        {
            AccountId = account.Id, Platform = account.Platform, ConfigPath = account.ConfigPath,
            AccountName = account.Name, ProjectDirectory = account.SessionDirectory,
        });
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = KuaishouAuthCookies.Load(authPath) });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await CollectAsync(client, start, end, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("快手月结账单查询超时。", ex);
        }
    }

    internal static async Task<KuaishouMonthlyBill> CollectAsync(HttpClient client, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var organizations = await QueryAsync(client, SupplierFlow, new { appCode = Channel }, ct);
        if (organizations.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("快手结算主体列表格式异常。");
        var suppliers = organizations.EnumerateArray()
            .Select(row => (Id: Text(row, "supplier"), Name: Text(row, "supplierName")))
            .Where(row => row.Id.Length > 0).DistinctBy(row => row.Id).ToArray();
        if (suppliers.Length == 0)
            throw new InvalidOperationException("当前账号没有可查询的结算主体，请检查财务权限。");
        if (suppliers.Length != 1)
            throw new InvalidOperationException("当前账号关联多个结算主体，无法确定账单归属。");
        var supplier = suppliers[0];
        var bills = new Dictionary<string, (decimal Amount, string Status)>(StringComparer.Ordinal);
        const int pageSize = 20;
        int? expectedTotal = null;
        for (var page = 1; ; page++)
        {
            var data = await QueryAsync(client, BillListFlow, new
            {
                appCode = supplier.Id,
                sceneCode = Scene,
                settlementStatusCode = "all",
                pageInfo = new { pageNum = page, pageSize },
            }, ct);

            if (Property(data, "settlementList") is not { ValueKind: JsonValueKind.Array } rows ||
                !int.TryParse(Text(Property(data, "pageInfo"), "total"), out var total) || total < 0 ||
                Text(Property(data, "pageInfo"), "pageNum") != page.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException("快手月结账单分页响应不完整。");
            expectedTotal ??= total;
            var remaining = total - (long)(page - 1) * pageSize;
            if (total != expectedTotal || rows.GetArrayLength() != Math.Min(pageSize, remaining))
                throw new InvalidOperationException("快手月结账单分页发生变化，请重新更新。");
            foreach (var row in rows.EnumerateArray())
            {
                if (Text(row, "appCode") != supplier.Id || Text(row, "sceneCode") != Scene)
                    throw new InvalidOperationException("快手月结账单与当前结算主体或账单类型不符。");
                if (BillDate(row, "settlementDateFrom") != start || BillDate(row, "settlementDateTo") != end)
                    continue;

                var status = Text(row, "settlementStatusCode") switch
                {
                    "ToBeConfirmed" => "待确认", "Confirm" => "发票待上传", "Review" => "审核中",
                    "Payment" => "支付中", "Appropriation" => "已打款", "Finish" => "已完成",
                    "Cancel" or "GiveUp" or "Refuse" => "",
                    _ => throw new InvalidOperationException("快手月结账单返回了未知状态。"),
                };
                if (status.Length == 0)
                    continue;
                if (Text(row, "settlementNo") is not { Length: > 0 } number ||
                    !decimal.TryParse(Text(row, "invoiceAmount"), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
                    throw new InvalidOperationException("快手月结账单缺少编号或金额。");
                if (!bills.TryAdd(number, (amount, status)) && bills[number] != (amount, status))
                    throw new InvalidOperationException("同一张快手账单返回了不同金额或状态，请重新更新。");
            }
            if ((long)page * pageSize >= total)
                break;
        }

        var amountTotal = decimal.Round(bills.Values.Sum(bill => bill.Amount), 2, MidpointRounding.AwayFromZero);
        return new(start, supplier.Id, supplier.Name, bills.Count == 0 ? null : amountTotal,
            string.Join("、", bills.Values.Select(bill => bill.Status).Distinct()), DateTimeOffset.Now);
    }

    private static async Task<JsonElement> QueryAsync(HttpClient client, string flow, object parameters, CancellationToken ct)
    {
        var result = await SendAsync();
        if (Text(result, "code") == "109")
        {
            const string sid = "kuaishou.kaleido.gateway.spacestation";
            var callback = Origin + "/rest/infra/sts?followUrl=" + Uri.EscapeDataString(Page);
            var query = $"sid={sid}&callback={Uri.EscapeDataString(callback)}";
            var loginPage = "https://passport.kuaishou.com/pc/account/login?" + query;
            using var response = await client.GetAsync(
                "https://id.kuaishou.com/pass/kuaishou/login/passToken?" + query + "&__loginPage=" + Uri.EscapeDataString(loginPage), ct);
            result = await SendAsync();
        }
        if (Text(result, "code") == "109")
            throw new InvalidOperationException("快手结算登录态无效，请重新扫码登录。");
        var outputs = Property(Property(result, "data"), "outputs");
        if (Text(result, "code") != "0" || Text(outputs, "code") is not ("0" or "") ||
            Property(outputs, "data").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new InvalidOperationException("快手未返回可用的月结账单数据，请检查结算权限后重试。");
        return Property(outputs, "data");

        async Task<JsonElement> SendAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, FlowApi)
            {
                Content = JsonContent.Create(new { flowId = flow, @params = parameters }),
            };
            request.Headers.Referrer = new Uri(Page);
            request.Headers.TryAddWithoutValidation("Origin", Origin);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException("快手结算平台拒绝访问，请检查登录状态及财务权限。");
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return body.RootElement.Clone();
        }
    }

    private static DateOnly BillDate(JsonElement row, string key)
    {
        var raw = Text(row, key);
        if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
            return DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToOffset(ChinaOffset).Date);
        if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        throw new InvalidOperationException("快手月结账单周期格式异常。");
    }

    private static JsonElement Property(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var item) ? item : default;

    private static string Text(JsonElement row, string key) => Property(row, key).ToString().Trim();
}
