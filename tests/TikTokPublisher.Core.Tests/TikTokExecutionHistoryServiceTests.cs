using FluentAssertions;
using Microsoft.Data.Sqlite;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class TikTokExecutionHistoryServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _databasePath;

    public TikTokExecutionHistoryServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "tiktok-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _databasePath = Path.Combine(_tempRoot, "app.db");
        AppDatabaseInitializer.EnsureInitialized(_databasePath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // ignore
        }
    }

    [Fact]
    public void PruneOldEvents_removes_expired_normal_events()
    {
        InsertEvent("old", "2026-07-01T23:59:59");
        InsertEvent("before-cutoff", "2026-07-02T11:59:59");
        InsertEvent("at-cutoff", "2026-07-02T12:00:00");
        InsertEvent("new", "2026-07-05T11:00:00");

        var deleted = TikTokExecutionHistoryService.PruneOldEvents(
            databasePath: _databasePath,
            now: new DateTime(2026, 7, 5, 12, 0, 0));

        deleted.Should().Be(2);
        ReadEventIds().Should().Equal("at-cutoff", "new");
    }

    [Fact]
    public void PruneOldEventsIfDue_prunes_at_most_once_per_interval()
    {
        var start = new DateTime(2026, 10, 19, 4, 0, 0, DateTimeKind.Utc);
        InsertEvent("first-expired", "2025-01-01T00:00:00");

        TikTokExecutionHistoryService.PruneOldEventsIfDue(_databasePath, start).Should().BeTrue();
        ReadEventIds().Should().BeEmpty();

        InsertEvent("second-expired", "2025-01-01T00:00:00");
        TikTokExecutionHistoryService.PruneOldEventsIfDue(_databasePath, start.AddMinutes(30)).Should().BeFalse();
        ReadEventIds().Should().Equal("second-expired");

        TikTokExecutionHistoryService.PruneOldEventsIfDue(
                _databasePath,
                start + TikTokExecutionHistoryService.PruneInterval)
            .Should().BeTrue();
        ReadEventIds().Should().BeEmpty();
    }

    [Fact]
    public void PruneOldEvents_keeps_failures_for_thirty_days()
    {
        InsertEvent("expired-failure", "2026-06-04T12:00:00", ProjectPayload("queue_progress", "失败", "too old"));
        InsertEvent("kept-failure", "2026-06-06T12:00:00", ProjectPayload("queue_progress", "失败", "still relevant"));

        var deleted = TikTokExecutionHistoryService.PruneOldEvents(
            databasePath: _databasePath,
            now: new DateTime(2026, 7, 5, 12, 0, 0));

        deleted.Should().Be(1);
        ReadEventIds().Should().Equal("kept-failure");
    }

    [Fact]
    public void LoadRecentProjectEvents_returns_failures_for_the_project_directory()
    {
        var now = DateTime.Now;
        InsertEvent(
            "matched",
            now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ss"),
            ProjectPayload("queue_progress", "失败", "简介与历史/原简介过于相似", message: "改写信息 失败：简介与历史/原简介过于相似"));
        InsertEvent(
            "other",
            now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ss"),
            ProjectPayload("queue_progress", "失败", "别的项目", projectDir: @"E:\tiktok\other"));

        var events = TikTokExecutionHistoryService.LoadRecentProjectEvents(
            @"E:\tiktok\demo",
            databasePath: _databasePath);

        events.Should().ContainSingle();
        events[0].Message.Should().Contain("简介与历史/原简介过于相似");
        events[0].ProjectTitle.Should().Be("demo");
    }

    [Fact]
    public void LoadRecentProjectEvents_prioritizes_real_failures_over_newer_progress()
    {
        var now = DateTime.Now;
        InsertEvent("failure", now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ss"),
            ProjectPayload("queue_progress", "失败", "HTTP 500", message: "上传步骤已结束"));
        InsertEvent("progress", now.ToString("yyyy-MM-ddTHH:mm:ss"),
            ProjectPayload("project_started", "执行中", "", message: "普通进度"));

        var entry = TikTokExecutionHistoryService.LoadRecentProjectEvents(
            @"E:\tiktok\demo", limit: 1, databasePath: _databasePath).Should().ContainSingle().Which;

        entry.Failed.Should().BeTrue();
        entry.Message.Should().Be("HTTP 500");
    }

    [Fact]
    public void LoadRecentProjectEvents_restores_series_retry_diagnostics_for_the_selected_account()
    {
        const string projectDir = @"E:\tiktok\demo";
        var diagnostic = QueueStepLogFilters.SeriesRequestDiagnosticPrefix + " 读取草稿，GET，重试（1/3）。";
        AppendProgress("account-1", diagnostic);
        AppendProgress("account-2", diagnostic);
        AppendProgress("account-1", "普通进度");

        ReadEventIds().Should().HaveCount(2);

        var restored = TikTokExecutionHistoryService.LoadRecentProjectEvents(
            projectDir, databasePath: _databasePath, accountProfileId: "account-1");

        var entry = restored.Should().ContainSingle().Which;
        entry.Message.Should().Be(diagnostic);
        entry.Failed.Should().BeFalse();

        void AppendProgress(string accountId, string message) => TikTokExecutionHistoryService.AppendEvent(
            "queue_progress", "执行中", @"E:\tiktok",
            new QueueProjectItem { ProjectDir = projectDir, OriginalTitle = "demo", AccountProfileId = accountId },
            QueueStepRegistry.UploadSeries, message, databasePath: _databasePath);
    }

    [Fact]
    public void EnsureStorageOptimized_migrates_latest_snapshot_and_removes_redundant_progress()
    {
        InsertEvent("progress-1", "2026-07-05T10:00:00", ProjectPayload("queue_progress", "执行中", ""));
        InsertEvent("progress-2", "2026-07-05T10:01:00", ProjectPayload("queue_progress", "已完成", ""));
        InsertEvent("failed", "2026-07-05T10:02:00", ProjectPayload("queue_progress", "失败", "network error"));
        InsertEvent("finished", "2026-07-05T10:03:00", "{\"event_type\":\"run_finished\"}");

        TikTokExecutionHistoryService.EnsureStorageOptimized(_databasePath);

        ReadScalar("SELECT COUNT(*) FROM upload_project_snapshots").Should().Be(1);
        ReadScalar("SELECT COUNT(*) FROM upload_task_events").Should().Be(2);
        ReadEventIds().Should().Equal("failed", "finished");
        ReadScalar("SELECT COUNT(*) FROM app_migrations WHERE migration_key = 'upload-history-snapshots-v1'").Should().Be(1);
    }

    [Fact]
    public void PersistDeletionSnapshot_preserves_project_and_account_for_recovery()
    {
        var item = new TikTokPublisher.Core.Queue.QueueProjectItem
        {
            ProjectDir = @"E:\tiktok\archive\workflow\_诡异游戏里我反成大反派",
            OriginalTitle = "怪谈玩家，但画风不对",
            NewTitle = "诡异游戏里我反成大反派",
            EpisodeCount = 50,
            UploadCompletedAt = "2026-07-04T17:25:09",
        };
        var account = new TikTokPublisher.Core.Models.TikTokAccountProfile
        {
            Id = "account-1",
            Name = "1544722162@qq.com",
        };

        TikTokExecutionHistoryService.PersistDeletionSnapshot(
            @"E:\tiktok",
            item,
            account,
            _databasePath);

        var snapshot = TikTokExecutionHistoryService
            .LoadProjectSnapshots(_databasePath)
            .Should()
            .ContainSingle()
            .Subject;
        snapshot.Workspace.Should().Be(@"E:\tiktok");
        snapshot.Item.OriginalTitle.Should().Be("怪谈玩家，但画风不对");
        snapshot.Item.NewTitle.Should().Be("诡异游戏里我反成大反派");
        snapshot.Item.AccountProfileId.Should().Be("account-1");
        snapshot.Item.AccountProfileName.Should().Be("1544722162@qq.com");
        ReadScalar("SELECT COUNT(*) FROM upload_task_events").Should().Be(1);
    }

    [Fact]
    public void CopyrightProofCompletion_does_not_backfill_upload_completed_time()
    {
        InsertEvent(
            "proof-completed",
            "2026-07-05T10:00:00",
            ProjectPayload(
                "queue_progress",
                "已完成",
                "",
                TikTokPublisher.Core.Queue.QueueRunOptions.CopyrightProofOnlyEntryMode));

        TikTokExecutionHistoryService.EnsureStorageOptimized(_databasePath);

        var snapshot = TikTokExecutionHistoryService
            .LoadProjectSnapshots(_databasePath)
            .Should()
            .ContainSingle()
            .Subject;
        snapshot.Item.UploadCompletedAt.Should().BeEmpty();
    }

    private void InsertEvent(string eventId, string createdAt, string payloadJson = "{}")
    {
        using var conn = new SqliteConnection($"Data Source={_databasePath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO upload_task_events(event_id, payload_json, created_at)
            VALUES($event_id, $payload_json, $created_at)
            """;
        cmd.Parameters.AddWithValue("$event_id", eventId);
        cmd.Parameters.AddWithValue("$payload_json", payloadJson);
        cmd.Parameters.AddWithValue("$created_at", createdAt);
        cmd.ExecuteNonQuery();
    }

    private IReadOnlyList<string> ReadEventIds()
    {
        using var conn = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT event_id FROM upload_task_events ORDER BY created_at ASC";

        var ids = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private long ReadScalar(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_databasePath};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string ProjectPayload(
        string eventType,
        string status,
        string error,
        string uploadEntryMode = "",
        string? message = null,
        string? projectDir = null)
    {
        var dir = (projectDir ?? @"E:\tiktok\demo").Replace("\\", "\\\\");
        var text = message ?? error;
        return $$"""
        {
          "event_type": "{{eventType}}",
          "status": "{{status}}",
          "timestamp": "2026-07-05T10:00:00",
          "workspace": "E:\\tiktok",
          "project_dir": "{{dir}}",
          "original_title": "demo",
          "account_profile_id": "account-1",
          "status_text": "{{status}}",
          "last_error": "{{error}}",
          "error": "{{error}}",
          "message": "{{text}}",
          "step_key": "upload_series",
          "metadata": { "upload_entry_mode": "{{uploadEntryMode}}" },
          "step_states": { "upload_series": "{{status}}" }
        }
        """;
    }
}
