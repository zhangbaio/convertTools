using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Archive;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal Task<ManagementSeriesCollection> ReadKuaishouManagementSeriesAsync(CancellationToken ct)
    {
        var targets = _globalAccounts.Where(account => !account.KuaishouRemovedFromWorkspace)
            .Select(account => (Account: account, Platform: KuaishouAccountEdition.TryGetPlatform(
                account.KuaishouAccountEdition, out var platform) ? (PublishPlatform?)platform : null))
            .Where(target => target.Platform.HasValue)
            .Select(target => CreateArchiveTarget(target.Account, target.Platform!.Value,
                ResolveKuaishouWorkRoot(target.Account, target.Platform.Value))).ToArray();
        var queue = _jobs.Where(job => job.Kind == PublishJobKind.Series &&
                job.StepStates.GetValueOrDefault("weixin-upload")?.Status == PublishJobStepStatus.Succeeded)
            .Select(job => (job.AccountId, job.Platform, job.DramaTitle, job.ProjectName, job.ProjectDirectory,
                Time: job.LastCompletedAt ?? job.UpdatedAt)).ToArray();

        return Task.Run(() =>
        {
            var records = new List<ManagementSeriesRecord>();
            var issues = new List<string>();
            var archives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                try { archives[target.Job.AccountId] = ReadArchiveRoot(target); }
                catch (Exception ex) { issues.Add($"快手 · {target.Account.Name}：归档目录读取失败，{ex.Message}"); }
            }
            var history = new Dictionary<string, IReadOnlyList<KuaishouUploadRecord>>();
            foreach (var edition in new[] { "personal", "enterprise" })
            {
                try
                {
                    KuaishouTodayUploadCounter.EnsureStore();
                    history[edition] = KuaishouUploadRecordStore.List(edition);
                }
                catch (Exception ex) { issues.Add($"快手 {edition}：历史上传记录读取失败，{ex.Message}"); }
            }
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                var account = target.Account;
                var platform = target.Job.Platform;
                var edition = platform == PublishPlatform.KuaishouEnterpriseRevenue ? "enterprise" : "personal";
                foreach (var entry in history.GetValueOrDefault(edition) ?? [])
                {
                    if (entry.Status == "成功" && SameAccount(entry.AccountId))
                        Add(entry.OriginalTitle, entry.NewTitle, entry.EpisodeCount,
                            TikTokTodayUploadCountService.ReadProjectBookId(entry.ProjectDirectory),
                            entry.RecordedAt.ToString("O"), true);
                }
                foreach (var item in queue.Where(item => item.Platform == platform && SameAccount(item.AccountId)))
                {
                    var artifacts = ReadArtifacts(item.ProjectDirectory);
                    Add(artifacts?.OriginalTitle ?? item.DramaTitle, artifacts?.NewTitle ?? item.ProjectName,
                        artifacts?.EpisodeCount ?? 0, TikTokTodayUploadCountService.ReadProjectBookId(item.ProjectDirectory),
                        item.Time.ToString("O"), true);
                }
                if (!archives.TryGetValue(account.Id, out var archiveRoot) || !Directory.Exists(archiveRoot))
                    continue;
                try
                {
                    var shared = archives.Any(other => !SameAccount(other.Key) &&
                        string.Equals(other.Value, archiveRoot, StringComparison.OrdinalIgnoreCase));
                    var workspace = Directory.Exists(target.Job.ProjectDirectory) ? target.Job.ProjectDirectory : archiveRoot;
                    foreach (var item in TikTokArchivedProjectService.ListBySource(workspace, archiveRoot, "kuaishou_" + edition))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!TikTokArchivedProjectService.MatchesAccount(item, account.Id, account.Name, !shared))
                            continue;
                        var converted = TikTokArchivedProjectService.ToQueueItemForSync(item);
                        // Older manual archives copied LastCompletedAt even after a failed run.
                        var artifactStatus = ReadArtifacts(item.ArchivedWorkflowDir)?.UploadStatus;
                        var uploaded = artifactStatus == "已完成";
                        var archiveStatus = artifactStatus is "失败" or "已保存草稿" or "待提审" ? artifactStatus : "";
                        Add(item.OriginalTitle, item.NewTitle, converted.EpisodeCount,
                            TikTokTodayUploadCountService.ReadProjectBookId(item.ArchivedSourceDir),
                            uploaded && !string.IsNullOrWhiteSpace(item.UploadCompletedAt) ? item.UploadCompletedAt : item.ArchivedAt,
                            uploaded, archiveStatus);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    issues.Add($"快手 · {account.Name}：读取归档失败，{ex.Message}");
                }

                bool SameAccount(string id) => string.Equals(account.Id, id, StringComparison.OrdinalIgnoreCase);
                void Add(string original, string title, int count, string source, string time, bool uploaded, string archiveStatus = "") =>
                    records.Add(new("kuaishou", account.Id, account.Name, "", edition, original, title, count, source, time, uploaded,
                        archiveStatus));

                KuaishouArtifactColumnStatus? ReadArtifacts(string directory)
                {
                    if (!Directory.Exists(directory)) return null;
                    try { return KuaishouArtifactColumnStatusReader.Read(directory, edition == "enterprise"); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                    {
                        issues.Add($"快手 · {account.Name}：读取项目上传状态失败，{ex.Message}");
                        return null;
                    }
                }
            }
            return new ManagementSeriesCollection(records, issues);
        }, ct);
    }
}
