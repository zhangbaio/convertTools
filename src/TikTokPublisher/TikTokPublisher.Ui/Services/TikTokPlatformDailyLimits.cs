using System.Diagnostics;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Services;

internal sealed class TikTokPlatformDailyLimits
{
    private readonly object _gate = new();
    private readonly string _databasePath;
    private readonly Dictionary<string, DateTimeOffset> _limits = new(StringComparer.OrdinalIgnoreCase);

    public TikTokPlatformDailyLimits(string databasePath)
    {
        _databasePath = databasePath;
        try
        {
            if (AppSettingStore.TryLoadJson<Dictionary<string, DateTimeOffset>>(
                    AppSettingStore.TikTokPlatformDailyLimitsKey, out var saved, databasePath) && saved is not null)
                foreach (var (accountId, until) in saved)
                    _limits[accountId] = until;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Trace.TraceWarning($"读取 TikTok 平台限额失败：{ex.Message}");
        }
    }

    public bool IsReached(string accountId, DateTimeOffset now)
    {
        lock (_gate)
            return _limits.TryGetValue(accountId, out var until) && until > now;
    }

    public DateTimeOffset? NextReset(DateTimeOffset now)
    {
        lock (_gate)
            return _limits.Values.Where(until => until > now).Select(until => (DateTimeOffset?)until).Min();
    }

    public bool Record(string accountId, DateTimeOffset now, DateTimeOffset? platformResetAt = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(accountId) || IsReached(accountId, now))
                return false;
            foreach (var expired in _limits.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                _limits.Remove(expired);
            _limits[accountId] = platformResetAt is { } reset && reset > now
                ? reset
                : new DateTimeOffset(now.LocalDateTime.Date.AddDays(1));
            try { AppSettingStore.SaveJson(AppSettingStore.TikTokPlatformDailyLimitsKey, _limits, _databasePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Trace.TraceWarning($"保存 TikTok 平台限额失败：{ex.Message}");
            }
            return true;
        }
    }
}
