using System.Text.Json;
using PlatformPublisher.Analytics.Models;

namespace PlatformPublisher.Analytics.Storage;

public static class KuaishouMonthlyBillCache
{
    public static KuaishouMonthlyBill? Load(AnalyticsRepository repository, AnalyticsAccount account, DateOnly month)
    {
        if (repository.GetState(Key(account)) is not { } json)
            return null;
        try
        {
            var bill = JsonSerializer.Deserialize<KuaishouMonthlyBill>(json);
            return bill?.Month == month ? bill : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void Save(AnalyticsRepository repository, AnalyticsAccount account, KuaishouMonthlyBill bill) =>
        repository.SetState(Key(account), JsonSerializer.Serialize(bill));

    private static string Key(AnalyticsAccount account) => $"kuaishou.monthly-bill:{(int)account.Platform}:{account.Id}";
}
