using System.Globalization;
using System.Text.Json;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

public static class TikTokAccountAnalyticsLogic
{
    public static readonly DateOnly EarliestDate = new(2026, 3, 1);
    // The v2 daily endpoint returns only the last 60 days of a longer requested window.
    public const int MaxWindowDays = 60;

    public static DateOnly NextDailyStart(DateOnly? latestStored, DateOnly today)
    {
        var earliest = EarliestDate > today ? today : EarliestDate;
        if (latestStored is null)
            return earliest;

        var start = latestStored.Value;
        if (start < earliest) start = earliest;
        if (start > today) start = today;
        return start;
    }

    public static IEnumerable<(DateOnly Start, DateOnly End)> Windows(DateOnly start, DateOnly end)
    {
        if (end < start) yield break;
        var cursor = start;
        while (cursor <= end)
        {
            var windowEnd = cursor.AddDays(MaxWindowDays - 1);
            if (windowEnd > end) windowEnd = end;
            yield return (cursor, windowEnd);
            cursor = windowEnd.AddDays(1);
        }
    }

    public static IEnumerable<(DateOnly Start, DateOnly End)> DailySyncWindows(
        IReadOnlyList<TikTokAccountDailyStat> cached, DateOnly today)
    {
        var covered = cached.Where(row => row.HasValidViews).Select(row => row.Date).ToHashSet();
        var latest = cached.Select(row => (DateOnly?)row.Date).Max();
        var incrementalStart = NextDailyStart(latest, today);
        var earliest = NextDailyStart(null, today);
        var pending = Enumerable.Range(0, today.DayNumber - earliest.DayNumber + 1)
            .Select(earliest.AddDays)
            .Where(date => date >= incrementalStart || !covered.Contains(date))
            .ToArray();

        for (var index = 0; index < pending.Length;)
        {
            var start = pending[index++];
            var end = start;
            while (index < pending.Length && pending[index].DayNumber - start.DayNumber < MaxWindowDays)
                end = pending[index++];
            yield return (start, end);
        }
    }

    public static IReadOnlyList<TikTokAccountDailyStat> ParseDailyStats(string json, DateOnly requestedStart, DateOnly requestedEnd)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        EnsureSuccess(root);
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("dailyRows", out var rows))
            throw new InvalidOperationException("剧集表现没有返回每日播放记录。");

        var parsed = new Dictionary<DateOnly, TikTokAccountDailyStat>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!DateOnly.TryParse(ReadString(row, "eventDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;
            if (date < requestedStart || date > requestedEnd) continue;
            var metrics = row.TryGetProperty("metrics", out var node) ? node : row;
            var reported = TryReadLong(metrics, "innerfeedVv", out var validViews) && validViews >= 0;
            var totalReported = TryReadLong(metrics, "vv", out var totalViews) && totalViews >= 0;
            parsed[date] = new TikTokAccountDailyStat(date, totalReported ? totalViews : 0, reported ? validViews : 0)
            {
                TotalViewsReported = totalReported,
                ValidViewsReported = reported,
            };
        }

        var latest = ReadDate(data, "latestEventDate");
        if (latest == DateOnly.MinValue && parsed.Count > 0)
            latest = parsed.Keys.Max();
        var last = requestedEnd < latest ? requestedEnd : latest;
        if (last < requestedStart) return [];

        var result = new List<TikTokAccountDailyStat>();
        for (var date = requestedStart; date <= last; date = date.AddDays(1))
            result.Add(parsed.GetValueOrDefault(date) ?? new TikTokAccountDailyStat(date, 0, 0)
            {
                TotalViewsReported = false,
                ValidViewsReported = false,
            });
        return result;
    }

    public static (IReadOnlyList<TikTokSeriesSnapshot> Items, long Total) ParseSeriesPage(string json, DateOnly snapshotDate)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        EnsureSuccess(root);
        var data = root.GetProperty("data");
        var total = ReadLong(data, "total");
        var items = new List<TikTokSeriesSnapshot>();
        if (!data.TryGetProperty("contractBlocks", out var blocks))
            return (items, total);

        foreach (var block in blocks.EnumerateArray())
        {
            var info = block.TryGetProperty("contractInfo", out var infoNode) ? infoNode : default;
            var metrics = block.TryGetProperty("aggregatedMetrics", out var metricNode) ? metricNode : default;
            var seriesId = ReadString(block, "contractID");
            if (string.IsNullOrWhiteSpace(seriesId)) continue;
            var published = ReadUnixDate(info.ValueKind == JsonValueKind.Undefined ? default : info, "publishTimeSec");
            items.Add(new TikTokSeriesSnapshot(
                seriesId,
                ReadString(info.ValueKind == JsonValueKind.Undefined ? default : info, "contractTitle"),
                snapshotDate,
                published,
                ReadLong(metrics.ValueKind == JsonValueKind.Undefined ? default : metrics, "innerfeedVv"),
                (int)Math.Min(int.MaxValue, ReadLong(metrics.ValueKind == JsonValueKind.Undefined ? default : metrics, "avgPlayDurationPerUser")),
                ReadLong(metrics.ValueKind == JsonValueKind.Undefined ? default : metrics, "favouriteCnt"),
                ReadLong(metrics.ValueKind == JsonValueKind.Undefined ? default : metrics, "commentCnt"),
                ReadLong(metrics.ValueKind == JsonValueKind.Undefined ? default : metrics, "likeCnt")));
        }

        return (items, total);
    }

    public static TikTokAccountRevenue ParseRevenue(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        EnsureSuccess(root);
        if (!TryReadLong(root, "code", out var code) || code != 0 ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("totalBalance", out var balance) || balance.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("收益接口未返回有效的账户收益汇总。");
        var companies = new List<string>();
        if (data.TryGetProperty("enterprises", out var enterprises) && enterprises.ValueKind == JsonValueKind.Array)
        {
            foreach (var enterprise in enterprises.EnumerateArray())
            {
                var name = ReadString(enterprise, "name");
                if (!string.IsNullOrWhiteSpace(name)) companies.Add(name);
            }
        }

        return new TikTokAccountRevenue(
            ReadMoney(balance, "totalAmount"),
            ReadMoney(balance, "pendingSettlementAmount"),
            ReadMoney(balance, "paymentProcessingAmount"),
            ReadMoney(balance, "paidAmount"),
            ReadCurrency(balance),
            string.Join("、", companies));
    }

    public static IReadOnlyList<TikTokSeriesGrowthPoint> BuildGrowth(IReadOnlyList<TikTokSeriesSnapshot> snapshots) =>
        BuildGrowth(snapshots, snapshot => snapshot.ValidViews);

    public static IReadOnlyList<TikTokSeriesGrowthPoint> BuildGrowth(
        IReadOnlyList<TikTokSeriesSnapshot> snapshots,
        Func<TikTokSeriesSnapshot, long> value)
    {
        var ordered = snapshots
            .GroupBy(item => item.SnapshotDate)
            .Select(group => group.OrderByDescending(value).First())
            .OrderBy(item => item.SnapshotDate)
            .ToList();
        var points = new List<TikTokSeriesGrowthPoint>();
        for (var index = 1; index < ordered.Count; index++)
        {
            var previous = ordered[index - 1];
            var current = ordered[index];
            var span = current.SnapshotDate.DayNumber - previous.SnapshotDate.DayNumber;
            if (span <= 0) continue;
            points.Add(new TikTokSeriesGrowthPoint(
                previous.SnapshotDate,
                current.SnapshotDate,
                value(current) - value(previous),
                span));
        }

        return points;
    }

    public static IReadOnlyList<TikTokAccountMonthlyStat> SumByMonth(IEnumerable<TikTokAccountDailyStat> rows) =>
        rows.Where(row => row.HasValidViews)
            .GroupBy(row => new DateOnly(row.Date.Year, row.Date.Month, 1))
            .OrderBy(group => group.Key)
            .Select(group => new TikTokAccountMonthlyStat(
                group.Key, group.Sum(row => row.ValidViews), group.Count(), group.Max(row => row.Date)))
            .ToList();

    private static void EnsureSuccess(JsonElement root)
    {
        if (root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
        {
            var message = root.TryGetProperty("message", out var text) ? text.GetString() : "未知错误";
            throw new InvalidOperationException($"TikTok 返回错误：{message}");
        }
    }

    private static string ReadMoney(JsonElement balance, string name)
    {
        balance.TryGetProperty(name, out var money);
        if (money.ValueKind == JsonValueKind.Object && money.TryGetProperty("amount", out var amount))
            money = amount;
        var text = money.ValueKind is JsonValueKind.String or JsonValueKind.Number ? money.ToString() : "";
        if (decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out _))
            return text;
        throw new InvalidOperationException($"收益接口字段 {name} 缺失或金额无效，已保留上次金额。");
    }

    private static string ReadCurrency(JsonElement balance)
    {
        if (balance.ValueKind == JsonValueKind.Object &&
            balance.TryGetProperty("totalAmount", out var money) &&
            money.ValueKind == JsonValueKind.Object &&
            money.TryGetProperty("currency", out var currency) &&
            currency.ValueKind == JsonValueKind.String)
            return currency.GetString() ?? "USD";
        return "USD";
    }

    private static DateOnly? ReadUnixDate(JsonElement element, string name)
    {
        var seconds = ReadLong(element, name);
        if (seconds <= 0) return null;
        try
        {
            return DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateOnly ReadDate(JsonElement element, string name) =>
        DateOnly.TryParse(ReadString(element, name), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : DateOnly.MinValue;

    private static string ReadString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.ToString(),
            _ => ""
        };
    }

    private static long ReadLong(JsonElement element, string name) =>
        TryReadLong(element, name, out var value) ? value : 0;

    private static bool TryReadLong(JsonElement element, string name, out long result)
    {
        result = 0;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out result),
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result),
            _ => false,
        };
    }
}
