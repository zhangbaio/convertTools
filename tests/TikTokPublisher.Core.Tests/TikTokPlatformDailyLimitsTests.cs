using TikTokPublisher.Ui.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class TikTokPlatformDailyLimitsTests
{
    [Fact]
    public void Confirmed_limit_survives_restart_and_expires_for_only_the_affected_account()
    {
        var fixture = Directory.CreateTempSubdirectory("tiktok-platform-limit-");
        try
        {
            var path = Path.Combine(fixture.FullName, "app.db");
            var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero).ToLocalTime();
            var reset = now.AddHours(2);
            var current = new TikTokPlatformDailyLimits(path);
            Assert.False(current.IsReached("affected", now));
            Assert.True(current.Record("affected", now, reset));
            Assert.False(current.Record("affected", now.AddMinutes(20)));

            var restored = new TikTokPlatformDailyLimits(path);
            Assert.True(restored.IsReached("affected", reset.AddSeconds(-1)));
            Assert.False(restored.IsReached("unaffected", now));
            Assert.False(restored.IsReached("affected", reset));

            Assert.True(restored.Record("fallback", now));
            var nextDay = new DateTimeOffset(now.LocalDateTime.Date.AddDays(1));
            Assert.False(new TikTokPlatformDailyLimits(path).IsReached("fallback", nextDay));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            fixture.Delete(recursive: true);
        }
    }
}
