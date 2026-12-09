using System.Text.Json;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class ManagementSeriesSyncTests
{
    [Fact]
    public async Task Existing_records_are_skipped_and_failures_do_not_stop_other_accounts()
    {
        var existing = Record("tt", "first", "existing");
        var denied = Record("tt", "first", "check-failed");
        var submitFailed = Record("tt", "first", "write-failed");
        var archive = Record("kuaishou", "second", "archive") with { Uploaded = false };
        var later = Record("kuaishou", "second", "later");
        var writes = new List<string>();

        Task<JsonDocument> Request(string path, Dictionary<string, object?> payload, CancellationToken ct)
        {
            if (path.EndsWith("check-duplicates", StringComparison.Ordinal))
            {
                var title = ((string[])payload["original_names"]!)[0];
                if (title == "check-failed") throw new HttpRequestException("测试账号读取失败");
                var account = payload["platform"] as string == "tt" ? "first@example.test" : "second";
                Assert.Equal(account, payload["tiktok_username"]);
                return Task.FromResult(JsonDocument.Parse(title == "existing"
                    ? """{"ok":true,"data":{"duplicates":["existing"]}}"""
                    : """{"ok":true,"data":{"duplicates":[]}}"""));
            }
            var record = ((Dictionary<string, object?>[])payload["records"]!)[0];
            var submitted = Assert.IsType<string>(record["original_name"]);
            writes.Add(submitted);
            if (submitted == "archive") Assert.Equal("归档待核对", record["upload_status"]);
            return Task.FromResult(JsonDocument.Parse(submitted == "write-failed"
                ? """{"ok":false,"message":"测试拒绝"}"""
                : """{"ok":true,"data":{"created":1,"updated":0,"failed":0}}"""));
        }

        var result = await TikTokManagementUploadRecordSyncService.SyncMissingSeriesAsync(
            [existing, denied, submitFailed, archive, later], Request, null, CancellationToken.None);
        Assert.Equal(2, result.Added);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(new[] { denied, submitFailed }, result.Failed);
        Assert.Equal(new[] { "write-failed", "later", "archive" }, writes);
    }

    [Fact]
    public async Task Same_title_with_a_different_series_id_is_left_for_review()
    {
        var record = Record("tt", "first", "existing-title") with { SourceId = "another-series" };
        var result = await TikTokManagementUploadRecordSyncService.SyncMissingSeriesAsync([record],
            (path, _, _) =>
            {
                Assert.EndsWith("/check-duplicates", path);
                return Task.FromResult(JsonDocument.Parse(
                    """{"ok":true,"data":{"duplicates":["existing-title"],"series_matches":[false]}}"""));
            }, null, CancellationToken.None);
        Assert.Equal(0, result.Added);
        Assert.Equal(record, Assert.Single(result.Failed));
        Assert.Contains("待核对", Assert.Single(result.Issues));
    }

    [Fact]
    public void Duplicate_queue_archive_and_history_rows_preserve_the_known_upload()
    {
        var successful = Record("tt", "first", "original") with { SourceId = "abc" };
        var archive = successful with { SourceId = "", Uploaded = false };
        var anotherAccount = successful with { AccountId = "second" };
        Assert.Equal(new[] { successful, anotherAccount },
            ManagementSeriesSync.DistinctRecords([archive, successful, anotherAccount]));
        Assert.NotEqual(ManagementSeriesSync.Payload(successful)["sync_key"], ManagementSeriesSync.Payload(anotherAccount)["sync_key"]);
    }

    [Fact]
    public void TikTok_queue_exports_only_completed_uploads_of_the_owning_account()
    {
        var root = Directory.CreateTempSubdirectory("management-series-queue-");
        try
        {
            var accountId = Guid.NewGuid().ToString("N");
            var account = new TikTokAccountProfile { Id = accountId, TiktokUploadProfilePath = root.FullName };
            QueueProjectItem Row(string name, string status, bool pending = false, string? owner = null) => new()
            {
                ProjectDir = Path.Combine(root.FullName, name),
                OriginalTitle = name,
                AccountProfileId = owner ?? accountId,
                UploadConfirmationPending = pending,
                StepStates = new() { [QueueStepKeys.UploadSeries] = status },
            };
            WorkspaceQueueDatabase.Save(root.FullName,
            [
                Row("uploaded", QueueStepStatus.Completed),
                Row("pending", QueueStepStatus.Pending),
                Row("failed", QueueStepStatus.Failed),
                Row("unconfirmed", QueueStepStatus.Completed, pending: true),
                Row("other-account", QueueStepStatus.Completed, owner: "other"),
            ]);
            var result = ManagementSeriesSync.ReadTikTok([account], CancellationToken.None);
            Assert.Empty(result.Issues);
            Assert.Equal("uploaded", Assert.Single(result.Records).OriginalTitle);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static ManagementSeriesRecord Record(string platform, string account, string title) =>
        new(platform, account, account, account + "@example.test", "", title, title, 40, "", "2026-12-09T10:00:00+08:00", true);
}
