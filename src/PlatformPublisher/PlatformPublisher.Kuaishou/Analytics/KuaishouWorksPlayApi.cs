using System.Globalization;
using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Kuaishou.Analytics;

public static class KuaishouWorksPlayApi
{
    private const string CoreDataPage = KuaishouApiSession.Origin + "/page/data/core-data";
    private const string CoreDataEndpoint = KuaishouApiSession.Origin + "/rest/ad/native/series/reportdata/getCoreData";
    private const string PlayCountColumn = "displayPlayCnt";
    private const string DateFormat = "yyyy-MM-dd";
    private static readonly string[] DailyTimestampFormats = ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"];

    public static async Task<IReadOnlyDictionary<DateOnly, long>> CollectAsync(
        string authStatePath, DateOnly start, DateOnly end, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var session = KuaishouApiSession.Open(authStatePath, CoreDataPage);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await CollectAsync(session, start, end, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("快手核心数据总览接口请求超时。", ex);
        }
    }

    internal static async Task<IReadOnlyDictionary<DateOnly, long>> CollectAsync(
        IKuaishouKdjGateway gateway, DateOnly start, DateOnly end, CancellationToken cancellationToken)
    {
        if (start > end)
            throw new ArgumentOutOfRangeException(nameof(end), "结束日期不能早于开始日期。");

        var body = JsonSerializer.Serialize(new
        {
            source = 1,
            startDate = start.ToString(DateFormat, CultureInfo.InvariantCulture),
            endDate = end.ToString(DateFormat, CultureInfo.InvariantCulture),
            selectColumns = new[] { PlayCountColumn },
        });
        var json = await gateway.PostJsonAsync(CoreDataEndpoint, body, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("coreDataList", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("快手核心数据总览接口未返回每日播放量。");

        var plays = new Dictionary<DateOnly, long>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !TryReadDay(row, out var date) ||
                date < start || date > end || !row.TryGetProperty(PlayCountColumn, out var raw) ||
                !long.TryParse(raw.ToString(), NumberStyles.Integer | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out var count) || count < 0)
                continue;

            if (!plays.TryAdd(date, count) && plays[date] != count)
                throw new InvalidOperationException($"快手核心数据总览对 {date:yyyy-MM-dd} 返回了多条不同的每日播放量。");
        }

        if (plays.Count == 0)
            throw new InvalidOperationException($"快手核心数据总览在 {start:yyyy-MM-dd} 至 {end:yyyy-MM-dd} 暂无每日播放量。");

        return plays;
    }

    private static bool TryReadDay(JsonElement row, out DateOnly date)
    {
        date = default;
        if (row.TryGetProperty("reportDateHour", out var timestamp) && timestamp.ValueKind != JsonValueKind.Null)
        {
            if (!DateTime.TryParseExact(timestamp.ToString(), DailyTimestampFormats,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) || time.TimeOfDay != TimeSpan.Zero)
                return false;

            date = DateOnly.FromDateTime(time);
            return true;
        }

        return row.TryGetProperty("reportDate", out var day) &&
            DateOnly.TryParseExact(day.ToString(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
