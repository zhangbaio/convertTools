using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TikTokPublisher.Core.Archive;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;

namespace TikTokPublisher.Core.Services;

public sealed record ManagementSeriesRecord(string Platform, string AccountId, string AccountName, string AccountLogin,
    string Edition, string OriginalTitle, string NewTitle, int Episodes, string SourceId, string RecordedAt, bool Uploaded,
    string ArchiveStatus = "");

public sealed record ManagementSeriesCollection(IReadOnlyList<ManagementSeriesRecord> Records, IReadOnlyList<string> Issues);

public sealed record ManagementSeriesSyncResult(int Added, int Skipped, IReadOnlyList<string> Issues,
    IReadOnlyList<ManagementSeriesRecord> Failed, IReadOnlyList<string> AccountSummaries);

public static class ManagementSeriesSync
{
    public static ManagementSeriesCollection ReadTikTok(IReadOnlyList<TikTokAccountProfile> accounts, CancellationToken ct)
    {
        var records = new List<ManagementSeriesRecord>();
        var issues = new List<string>();
        var history = TikTokExecutionHistoryService.ReadUploadCompletionStamps();
        foreach (var account in accounts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var workspace = account.ResolveWorkspacePath();
                var sharedWorkspace = !string.IsNullOrWhiteSpace(workspace) && accounts.Any(other => !SameAccount(other.Id) &&
                    string.Equals(workspace, other.ResolveWorkspacePath(), StringComparison.OrdinalIgnoreCase));
                foreach (var stamp in history.Where(item => SameAccount(item.AccountProfileId) ||
                    (!sharedWorkspace && string.IsNullOrWhiteSpace(item.AccountProfileId) &&
                     !string.IsNullOrWhiteSpace(workspace) && string.Equals(workspace, item.Workspace, StringComparison.OrdinalIgnoreCase))))
                    Add(stamp.OriginalTitle, stamp.NewTitle, stamp.EpisodeCount, stamp.SourceSeriesId, stamp.UploadCompletedAt, true);
                if (Directory.Exists(workspace))
                    foreach (var item in WorkspaceQueueDatabase.Load(workspace).Items)
                    {
                        if ((SameAccount(item.AccountProfileId) || !sharedWorkspace && string.IsNullOrWhiteSpace(item.AccountProfileId)) &&
                            item.IsUploadCompleted && !item.UploadConfirmationPending &&
                            WorkspaceQueueService.IsProjectInsideWorkspace(workspace, item.ProjectDir))
                            Add(item.OriginalTitle, item.NewTitle, item.EpisodeCount,
                                TikTokTodayUploadCountService.ReadProjectBookId(item.ProjectDir),
                                string.IsNullOrWhiteSpace(item.UploadCompletedAt) ? item.QueuedAt : item.UploadCompletedAt, true);
                    }
                var archiveRoot = account.ResolveArchiveRootPath(workspace);
                if (string.IsNullOrWhiteSpace(archiveRoot)) continue;
                var sharedArchive = accounts.Any(other => !SameAccount(other.Id) &&
                    string.Equals(archiveRoot, other.ResolveArchiveRootPath(other.ResolveWorkspacePath()), StringComparison.OrdinalIgnoreCase));
                foreach (var item in TikTokArchivedProjectService.ListForNewTitleCheck(
                             string.IsNullOrWhiteSpace(workspace) ? archiveRoot : workspace, archiveRoot))
                {
                    ct.ThrowIfCancellationRequested();
                    if (item.ArchiveSource.StartsWith("kuaishou", StringComparison.OrdinalIgnoreCase) ||
                        !TikTokArchivedProjectService.MatchesAccount(item, account.Id, account.DisplayName, !sharedArchive))
                        continue;
                    var converted = TikTokArchivedProjectService.ToQueueItemForSync(item);
                    var uploaded = !string.IsNullOrWhiteSpace(item.UploadCompletedAt);
                    Add(item.OriginalTitle, item.NewTitle, converted.EpisodeCount,
                        TikTokTodayUploadCountService.ReadProjectBookId(item.ArchivedSourceDir),
                        uploaded ? item.UploadCompletedAt : item.ArchivedAt, uploaded);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                issues.Add($"TikTok · {account.DisplayName}：读取记录失败，{ex.Message}");
            }

            bool SameAccount(string id) => string.Equals(id, account.Id, StringComparison.OrdinalIgnoreCase);
            void Add(string original, string title, int count, string source, string time, bool uploaded) =>
                records.Add(new("tt", account.Id, account.DisplayName, account.ResolveTikTokAccountName(), "",
                    original, title, count, source, time, uploaded));
        }
        return new(records, issues);
    }

    public static IEnumerable<ManagementSeriesRecord> DistinctRecords(IEnumerable<ManagementSeriesRecord> records)
    {
        foreach (var account in records.GroupBy(record => (record.Platform, record.AccountId, record.Edition)))
        {
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in account.OrderByDescending(item => item.Uploaded)
                         .ThenByDescending(item => DateTimeOffset.TryParse(item.RecordedAt, out var date) ? date : DateTimeOffset.MinValue)
                         .ThenByDescending(item => item.SourceId.Length))
            {
                var title = Original(record);
                var sourceId = record.SourceId.Trim();
                if (seenTitles.TryGetValue(title, out var previousId) && (sourceId.Length == 0 || previousId.Length == 0) ||
                    (sourceId.Length > 0 && !seenIds.Add(sourceId)))
                    continue;
                seenTitles[title] = sourceId;
                yield return record;
            }
        }
    }

    internal static string Original(ManagementSeriesRecord record) =>
        string.IsNullOrWhiteSpace(record.OriginalTitle) ? record.NewTitle.Trim() : record.OriginalTitle.Trim();

    internal static Dictionary<string, object?> Payload(ManagementSeriesRecord record)
    {
        var original = Original(record);
        var identity = JsonSerializer.Serialize(new[] { record.Platform, record.AccountId, record.Edition,
            record.SourceId.Length > 0 ? record.SourceId : original });
        return new()
        {
            ["platform"] = record.Platform,
            ["sync_key"] = "manual-series:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),
            ["account_profile_id"] = record.AccountId,
            ["account_profile_name"] = record.AccountName,
            ["uploader_display"] = record.AccountName,
            ["tiktok_username"] = record.AccountLogin,
            ["dedupe_scope"] = record.Platform == "tt" ? "tiktok_username" : "software_user",
            ["kuaishou_edition"] = record.Edition,
            ["source_series_id"] = record.SourceId,
            ["original_name"] = original,
            ["new_name"] = string.IsNullOrWhiteSpace(record.NewTitle) ? original : record.NewTitle,
            ["episodes"] = record.Episodes,
            ["record_time"] = record.RecordedAt,
            ["upload_status"] = record.Uploaded ? "成功" : string.IsNullOrWhiteSpace(record.ArchiveStatus) ? "归档待核对" : record.ArchiveStatus,
        };
    }
}
