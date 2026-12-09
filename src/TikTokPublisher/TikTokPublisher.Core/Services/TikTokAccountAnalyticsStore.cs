using Microsoft.Data.Sqlite;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

public sealed class TikTokAccountAnalyticsStore
{
    private readonly string _databasePath;

    public TikTokAccountAnalyticsStore(string? databasePath = null)
    {
        _databasePath = string.IsNullOrWhiteSpace(databasePath) ? AppPaths.AnalyticsDatabaseFile : databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        using var conn = Open();
        Execute(conn, """
            CREATE TABLE IF NOT EXISTS account_daily_stats (
                account_id TEXT NOT NULL,
                event_date TEXT NOT NULL,
                total_views INTEGER NOT NULL,
                valid_views INTEGER NOT NULL,
                fetched_at TEXT NOT NULL,
                valid_views_reported INTEGER,
                PRIMARY KEY (account_id, event_date)
            );
            CREATE TABLE IF NOT EXISTS series_snapshots (
                account_id TEXT NOT NULL,
                series_id TEXT NOT NULL,
                snapshot_date TEXT NOT NULL,
                title TEXT NOT NULL,
                published_on TEXT NOT NULL,
                valid_views INTEGER NOT NULL,
                avg_watch_seconds INTEGER NOT NULL,
                favorites INTEGER NOT NULL,
                comments INTEGER NOT NULL,
                likes INTEGER NOT NULL,
                fetched_at TEXT NOT NULL,
                PRIMARY KEY (account_id, series_id, snapshot_date)
            );
            CREATE TABLE IF NOT EXISTS series_catalog_sync (
                account_id TEXT NOT NULL,
                site TEXT NOT NULL,
                requested_at_ms INTEGER NOT NULL,
                fetched_at_ms INTEGER NOT NULL,
                PRIMARY KEY (account_id, site)
            );
            CREATE TABLE IF NOT EXISTS series_catalog (
                account_id TEXT NOT NULL,
                site TEXT NOT NULL,
                series_id TEXT NOT NULL,
                presentation_status INTEGER NOT NULL,
                publish_time INTEGER,
                PRIMARY KEY (account_id, site, series_id)
            );
            CREATE TABLE IF NOT EXISTS analytics_meta (
                key TEXT NOT NULL PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS account_revenue (
                account_id TEXT NOT NULL PRIMARY KEY,
                total_amount TEXT NOT NULL,
                pending_amount TEXT NOT NULL,
                paying_amount TEXT NOT NULL,
                completed_amount TEXT NOT NULL,
                currency TEXT NOT NULL,
                company_name TEXT NOT NULL,
                fetched_at TEXT NOT NULL
            );
            """);
        EnsureDailyCoverageColumn(conn);
    }

    private static void EnsureDailyCoverageColumn(SqliteConnection conn)
    {
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('account_daily_stats') WHERE name = 'valid_views_reported'";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            cmd.CommandText = "ALTER TABLE account_daily_stats ADD COLUMN valid_views_reported INTEGER";
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal void ReplaceSeriesCatalog(string accountId, string site, IReadOnlyCollection<TikTokSeriesCatalogEntry> entries,
        DateTimeOffset requestedAt, DateTimeOffset fetchedAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var sync = conn.CreateCommand();
        sync.Transaction = tx;
        sync.CommandText = """
            INSERT INTO series_catalog_sync (account_id, site, requested_at_ms, fetched_at_ms)
            VALUES ($id, $site, $requested, $at)
            ON CONFLICT(account_id, site) DO UPDATE SET
                requested_at_ms = excluded.requested_at_ms,
                fetched_at_ms = excluded.fetched_at_ms
            WHERE excluded.requested_at_ms >= series_catalog_sync.requested_at_ms
            """;
        sync.Parameters.AddWithValue("$id", accountId);
        sync.Parameters.AddWithValue("$site", site);
        sync.Parameters.AddWithValue("$requested", requestedAt.ToUnixTimeMilliseconds());
        sync.Parameters.AddWithValue("$at", fetchedAt.ToUnixTimeMilliseconds());
        if (sync.ExecuteNonQuery() == 0)
            return;

        using var remove = conn.CreateCommand();
        remove.Transaction = tx;
        remove.CommandText = "DELETE FROM series_catalog WHERE account_id = $id AND site = $site";
        remove.Parameters.AddWithValue("$id", accountId);
        remove.Parameters.AddWithValue("$site", site);
        remove.ExecuteNonQuery();

        using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO series_catalog (account_id, site, series_id, presentation_status, publish_time)
            VALUES ($id, $site, $series, $status, $published)
            """;
        insert.Parameters.AddWithValue("$id", accountId);
        insert.Parameters.AddWithValue("$site", site);
        var series = insert.Parameters.Add("$series", SqliteType.Text);
        var status = insert.Parameters.Add("$status", SqliteType.Integer);
        var published = insert.Parameters.Add("$published", SqliteType.Integer);
        foreach (var item in entries)
        {
            ct.ThrowIfCancellationRequested();
            series.Value = item.SeriesId;
            status.Value = item.Status;
            published.Value = item.PublishTime is { } time ? time : DBNull.Value;
            insert.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public TikTokSeriesCatalogSummary? GetCatalogSummary(string accountId, string? site, DateOnly beijingDay)
    {
        var start = new DateTimeOffset(beijingDay.ToDateTime(TimeOnly.MinValue), TikTokSeriesCatalogSyncService.BeijingOffset);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.fetched_at_ms, COUNT(c.series_id),
                COUNT(CASE WHEN c.publish_time >= $start AND c.publish_time < $end THEN 1 END)
            FROM series_catalog_sync s
            LEFT JOIN series_catalog c ON c.account_id = s.account_id AND c.site = s.site
                                      AND c.presentation_status = $published
            WHERE s.account_id = $id AND s.site = $site
            GROUP BY s.account_id, s.site, s.fetched_at_ms
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        cmd.Parameters.AddWithValue("$site", TikTokApiSites.Normalize(site));
        cmd.Parameters.AddWithValue("$published", TikTokSeriesCatalogSyncService.PublishedStatus);
        cmd.Parameters.AddWithValue("$start", start.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$end", start.AddDays(1).ToUnixTimeSeconds());
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? new TikTokSeriesCatalogSummary(reader.GetInt32(1), reader.GetInt32(2),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)))
            : null;
    }

    public bool HasSeriesSnapshot(string accountId, DateOnly date)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM series_snapshots
            WHERE account_id = $id AND snapshot_date = $date
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        cmd.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd"));
        return cmd.ExecuteScalar() is not null;
    }

    public DateOnly? GetMarkerDate(string key)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM analytics_meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        var value = cmd.ExecuteScalar() as string;
        return DateOnly.TryParse(value, out var date) ? date : null;
    }

    public void SetMarkerDate(string key, DateOnly date)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO analytics_meta (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", date.ToString("yyyy-MM-dd"));
        cmd.ExecuteNonQuery();
    }

    public DateOnly? LatestDailyDate(string accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(event_date) FROM account_daily_stats WHERE account_id = $id";
        cmd.Parameters.AddWithValue("$id", accountId);
        var value = cmd.ExecuteScalar() as string;
        return DateOnly.TryParse(value, out var date) ? date : null;
    }

    public void UpsertDaily(string accountId, IEnumerable<TikTokAccountDailyStat> rows, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var now = DateTimeOffset.Now.ToString("O");
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO account_daily_stats (account_id, event_date, total_views, valid_views, fetched_at, valid_views_reported)
                VALUES ($id, $date, $total, $valid, $at, $reported)
                ON CONFLICT(account_id, event_date) DO UPDATE SET
                    total_views = CASE WHEN $totalReported = 1 THEN excluded.total_views ELSE account_daily_stats.total_views END,
                    valid_views = excluded.valid_views,
                    fetched_at = excluded.fetched_at,
                    valid_views_reported = excluded.valid_views_reported
                WHERE excluded.valid_views_reported = 1
                   OR COALESCE(account_daily_stats.valid_views_reported, account_daily_stats.valid_views > 0) = 0
                """;
            cmd.Parameters.AddWithValue("$id", accountId);
            cmd.Parameters.AddWithValue("$date", row.Date.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$total", row.TotalViews);
            cmd.Parameters.AddWithValue("$totalReported", row.TotalViewsReported);
            cmd.Parameters.AddWithValue("$valid", row.ValidViews);
            cmd.Parameters.AddWithValue("$at", now);
            cmd.Parameters.AddWithValue("$reported", (object?)row.ValidViewsReported ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public IReadOnlyList<TikTokAccountDailyStat> ListDaily(string accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT event_date, total_views, valid_views, fetched_at, valid_views_reported
            FROM account_daily_stats
            WHERE account_id = $id
            ORDER BY event_date
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        using var reader = cmd.ExecuteReader();
        var rows = new List<TikTokAccountDailyStat>();
        while (reader.Read())
        {
            rows.Add(new TikTokAccountDailyStat(
                DateOnly.Parse(reader.GetString(0)),
                reader.GetInt64(1),
                reader.GetInt64(2))
            {
                FetchedAt = DateTimeOffset.TryParse(reader.GetString(3), out var fetchedAt) ? fetchedAt : null,
                ValidViewsReported = reader.IsDBNull(4) ? null : reader.GetBoolean(4),
            });
        }

        return rows;
    }

    public void UpsertSeries(string accountId, IEnumerable<TikTokSeriesSnapshot> rows)
    {
        var now = DateTimeOffset.Now.ToString("O");
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        foreach (var row in rows)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO series_snapshots (
                    account_id, series_id, snapshot_date, title, published_on,
                    valid_views, avg_watch_seconds, favorites, comments, likes, fetched_at)
                VALUES ($id, $series, $date, $title, $published, $views, $watch, $fav, $comments, $likes, $at)
                ON CONFLICT(account_id, series_id, snapshot_date) DO UPDATE SET
                    title = excluded.title,
                    published_on = excluded.published_on,
                    valid_views = excluded.valid_views,
                    avg_watch_seconds = excluded.avg_watch_seconds,
                    favorites = excluded.favorites,
                    comments = excluded.comments,
                    likes = excluded.likes,
                    fetched_at = excluded.fetched_at
                """;
            cmd.Parameters.AddWithValue("$id", accountId);
            cmd.Parameters.AddWithValue("$series", row.SeriesId);
            cmd.Parameters.AddWithValue("$date", row.SnapshotDate.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$title", row.Title);
            cmd.Parameters.AddWithValue("$published", row.PublishedOn?.ToString("yyyy-MM-dd") ?? "");
            cmd.Parameters.AddWithValue("$views", row.ValidViews);
            cmd.Parameters.AddWithValue("$watch", row.AverageWatchSeconds);
            cmd.Parameters.AddWithValue("$fav", row.Favorites);
            cmd.Parameters.AddWithValue("$comments", row.Comments);
            cmd.Parameters.AddWithValue("$likes", row.Likes);
            cmd.Parameters.AddWithValue("$at", now);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public IReadOnlyList<(TikTokSeriesSnapshot Latest, DateOnly? PreviousDate, long? PreviousViews)> ListLatestSeriesWithPrevious(string accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.series_id, s.title, s.snapshot_date, s.published_on, s.valid_views, s.avg_watch_seconds,
                   s.favorites, s.comments, s.likes, p.snapshot_date, p.valid_views
            FROM series_snapshots s
            LEFT JOIN series_snapshots p
              ON p.account_id = s.account_id
             AND p.series_id = s.series_id
             AND p.snapshot_date = (
                SELECT MAX(snapshot_date) FROM series_snapshots
                WHERE account_id = s.account_id AND series_id = s.series_id AND snapshot_date < s.snapshot_date)
            WHERE s.account_id = $id
              AND s.snapshot_date = (SELECT MAX(snapshot_date) FROM series_snapshots WHERE account_id = $id)
            ORDER BY s.valid_views DESC
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        using var reader = cmd.ExecuteReader();
        var rows = new List<(TikTokSeriesSnapshot, DateOnly?, long?)>();
        while (reader.Read())
        {
            var publishedText = reader.GetString(3);
            var latest = new TikTokSeriesSnapshot(
                reader.GetString(0),
                reader.GetString(1),
                DateOnly.Parse(reader.GetString(2)),
                DateOnly.TryParse(publishedText, out var published) ? published : null,
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8));
            DateOnly? previousDate = reader.IsDBNull(9) ? null : DateOnly.Parse(reader.GetString(9));
            long? previousViews = reader.IsDBNull(10) ? null : reader.GetInt64(10);
            rows.Add((latest, previousDate, previousViews));
        }

        return rows;
    }

    public IReadOnlyList<(TikTokSeriesSnapshot Latest, DateOnly? ListedOn)> ListLatestSeriesListing(string accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.series_id, s.title, s.snapshot_date, s.published_on, s.valid_views, s.avg_watch_seconds,
                   s.favorites, s.comments, s.likes,
                   (SELECT MIN(h.snapshot_date) FROM series_snapshots h
                     WHERE h.account_id = s.account_id AND h.series_id = s.series_id),
                   (SELECT MIN(snapshot_date) FROM series_snapshots WHERE account_id = $id)
            FROM series_snapshots s
            WHERE s.account_id = $id
              AND s.snapshot_date = (SELECT MAX(snapshot_date) FROM series_snapshots WHERE account_id = $id)
            ORDER BY s.valid_views DESC
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        using var reader = cmd.ExecuteReader();
        var rows = new List<(TikTokSeriesSnapshot, DateOnly?)>();
        while (reader.Read())
        {
            var publishedText = reader.GetString(3);
            var latest = new TikTokSeriesSnapshot(
                reader.GetString(0),
                reader.GetString(1),
                DateOnly.Parse(reader.GetString(2)),
                DateOnly.TryParse(publishedText, out var published) ? published : null,
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8));
            var firstSeen = DateOnly.Parse(reader.GetString(9));
            var catalogStart = DateOnly.Parse(reader.GetString(10));
            rows.Add((latest, firstSeen == catalogStart ? null : firstSeen));
        }

        return rows;
    }

    public (int Listed, int AddedToday) GetListingCounts(string accountId, DateOnly today)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH bounds AS (
                SELECT MIN(snapshot_date) AS first_day, MAX(snapshot_date) AS latest_day
                FROM series_snapshots WHERE account_id = $id
            ),
            seen AS (
                SELECT series_id, MIN(snapshot_date) AS first_seen
                FROM series_snapshots WHERE account_id = $id
                GROUP BY series_id
            )
            SELECT
                (SELECT COUNT(*) FROM series_snapshots s, bounds b
                  WHERE s.account_id = $id AND b.latest_day IS NOT NULL AND s.snapshot_date = b.latest_day),
                (SELECT COUNT(*) FROM seen, bounds b
                  WHERE seen.first_seen = $today
                    AND b.first_day IS NOT NULL
                    AND b.first_day <> $today
                    AND EXISTS (
                        SELECT 1 FROM series_snapshots s
                        WHERE s.account_id = $id AND s.series_id = seen.series_id AND s.snapshot_date = b.latest_day))
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        cmd.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd"));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return (0, 0);
        return (Convert.ToInt32(reader.GetInt64(0)), Convert.ToInt32(reader.GetInt64(1)));
    }

    public IReadOnlyList<TikTokSeriesSnapshot> ListLatestSeries(string accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT series_id, title, snapshot_date, published_on, valid_views, avg_watch_seconds, favorites, comments, likes
            FROM series_snapshots
            WHERE account_id = $id
              AND snapshot_date = (SELECT MAX(snapshot_date) FROM series_snapshots WHERE account_id = $id)
            ORDER BY valid_views DESC
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        return ReadSeries(cmd);
    }

    public IReadOnlyList<TikTokSeriesSnapshot> ListSeriesHistory(string accountId, string seriesId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT series_id, title, snapshot_date, published_on, valid_views, avg_watch_seconds, favorites, comments, likes
            FROM series_snapshots
            WHERE account_id = $id AND series_id = $series
            ORDER BY snapshot_date
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        cmd.Parameters.AddWithValue("$series", seriesId);
        return ReadSeries(cmd);
    }

    public void UpsertRevenue(string accountId, TikTokAccountRevenue revenue, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO account_revenue (
                account_id, total_amount, pending_amount, paying_amount, completed_amount, currency, company_name, fetched_at)
            VALUES ($id, $total, $pending, $paying, $completed, $currency, $company, $at)
            ON CONFLICT(account_id) DO UPDATE SET
                total_amount = excluded.total_amount,
                pending_amount = excluded.pending_amount,
                paying_amount = excluded.paying_amount,
                completed_amount = excluded.completed_amount,
                currency = excluded.currency,
                company_name = excluded.company_name,
                fetched_at = excluded.fetched_at
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        cmd.Parameters.AddWithValue("$total", revenue.TotalAmount);
        cmd.Parameters.AddWithValue("$pending", revenue.PendingAmount);
        cmd.Parameters.AddWithValue("$paying", revenue.PayingAmount);
        cmd.Parameters.AddWithValue("$completed", revenue.CompletedAmount);
        cmd.Parameters.AddWithValue("$currency", revenue.Currency);
        cmd.Parameters.AddWithValue("$company", revenue.CompanyName);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.Now.ToString("O"));
        ct.ThrowIfCancellationRequested();
        cmd.ExecuteNonQuery();
    }

    public TikTokAccountRevenue? GetRevenue(string accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT total_amount, pending_amount, paying_amount, completed_amount, currency, company_name, fetched_at
            FROM account_revenue WHERE account_id = $id
            """;
        cmd.Parameters.AddWithValue("$id", accountId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new TikTokAccountRevenue(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5))
        {
            FetchedAt = DateTimeOffset.TryParse(reader.GetString(6), out var time) ? time : null,
        };
    }

    private static List<TikTokSeriesSnapshot> ReadSeries(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var rows = new List<TikTokSeriesSnapshot>();
        while (reader.Read())
        {
            var publishedText = reader.GetString(3);
            rows.Add(new TikTokSeriesSnapshot(
                reader.GetString(0),
                reader.GetString(1),
                DateOnly.Parse(reader.GetString(2)),
                DateOnly.TryParse(publishedText, out var published) ? published : null,
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8)));
        }

        return rows;
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={_databasePath};Default Timeout=30");
        conn.Open();
        return conn;
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
