using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Archive;

public sealed record ArchivedProjectItem(
    string ProjectKey,
    string DisplayName,
    string OriginalTitle,
    string NewTitle,
    string ArchivedAt,
    string QueuedAt,
    string MetadataPath,
    string ArchiveProjectDir,
    string ArchiveSource,
    string ArchivedSourceDir,
    string ArchivedWorkflowDir,
    string AccountProfileId = "",
    string AccountProfileName = "",
    string UploadCompletedAt = "",
    string SourceProjectDir = "",
    string WorkflowProjectDir = "");

public static partial class TikTokArchivedProjectService
{
    public static bool MatchesAccount(ArchivedProjectItem item, string accountId, string accountName, bool allowUnassigned)
    {
        if (!string.IsNullOrWhiteSpace(item.AccountProfileId))
            return string.Equals(item.AccountProfileId, accountId, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(item.AccountProfileName))
            return string.Equals(item.AccountProfileName, accountName, StringComparison.OrdinalIgnoreCase);
        return allowUnassigned;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".avi", ".flv", ".wmv", ".webm",
        ".aria2", ".part", ".partial", ".download", ".crdownload", ".tmp",
    };

    private static readonly HashSet<string> PreservableVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".avi", ".flv", ".wmv", ".webm",
    };

    private static readonly string[] WorkflowVideoDirs = { "videos", "tiktok_upload_videos" };
    private static readonly string[] OriginalTitleKeys = { "原剧名", "原剧名称", "原始剧名", "原剧名名称", "剧名", "标题" };
    private static readonly string[] NewTitleKeys = { "新剧名", "新剧名称", "剧名", "标题" };

    public static string ResolveArchiveRoot(string workspaceRoot, string? archiveRootDir = null)
    {
        var custom = (archiveRootDir ?? "").Trim();
        if (custom.Length > 0)
            return Path.GetFullPath(custom);
        return Path.Combine(Path.GetFullPath(workspaceRoot), "archive");
    }

    public static string ResolveArchiveRootForDisplay(string workspaceRoot, string? archiveRootDir = null) =>
        ResolveArchiveRoot(workspaceRoot, archiveRootDir);

    public static IReadOnlyList<ArchivedProjectItem> List(string workspaceRoot, string? archiveRootDir = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return Array.Empty<ArchivedProjectItem>();

        var archiveRoot = ResolveArchiveRoot(workspaceRoot, archiveRootDir);
        var fileItems = new List<ArchivedProjectItem>();
        if (Directory.Exists(archiveRoot))
        {
            fileItems.AddRange(ListMetaLayout(archiveRoot, archiveSource: null));
            fileItems.AddRange(ListLegacyProjectLayout(archiveRoot, fileItems));
        }

        // The archive index is shared by a workspace, while archive roots are now
        // account-specific. Never merge records from another account's archive root
        // into the directory currently being viewed.
        var databaseItems = LoadArchiveProjectsFromDatabase(workspaceRoot)
            .Where(item => ItemBelongsToArchiveRoot(item, archiveRoot))
            .ToArray();
        if (fileItems.Count > 0)
        {
            var merged = MergeArchiveItems(fileItems, databaseItems);
            var sorted = SortItems(BackfillQueuedAtFromQueueState(workspaceRoot, merged));
            SaveArchiveProjectsToDatabase(workspaceRoot, sorted);
            return sorted;
        }

        return SortItems(BackfillQueuedAtFromQueueState(workspaceRoot, databaseItems));
    }

    /// <summary>
    /// 只读归档索引，供今日上传计数使用。不扫描归档目录，也不回写数据库。
    /// </summary>
    public static IReadOnlyList<ArchivedProjectItem> ListStored(string workspaceRoot, string? archiveRootDir = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return Array.Empty<ArchivedProjectItem>();

        var archiveRoot = ResolveArchiveRoot(workspaceRoot, archiveRootDir);
        try
        {
            return LoadArchiveProjectsFromDatabase(workspaceRoot)
                .Where(item => ItemBelongsToArchiveRoot(item, archiveRoot))
                .ToArray();
        }
        catch
        {
            return Array.Empty<ArchivedProjectItem>();
        }
    }

    /// <summary>
    /// 只读取归档剧名，不回写归档索引。目录里的条目优先，读不到数据库时仍返回文件结果。
    /// </summary>
    public static IReadOnlyList<ArchivedProjectItem> ListForNewTitleCheck(string workspaceRoot, string? archiveRootDir = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return Array.Empty<ArchivedProjectItem>();

        var archiveRoot = ResolveArchiveRoot(workspaceRoot, archiveRootDir);
        var fileItems = new List<ArchivedProjectItem>();
        if (Directory.Exists(archiveRoot))
        {
            fileItems.AddRange(ListMetaLayout(archiveRoot, archiveSource: null));
            fileItems.AddRange(ListLegacyProjectLayout(archiveRoot, fileItems));
        }

        IReadOnlyList<ArchivedProjectItem> databaseItems;
        try
        {
            databaseItems = LoadArchiveProjectsFromDatabase(workspaceRoot)
                .Where(item => ItemBelongsToArchiveRoot(item, archiveRoot))
                .ToArray();
        }
        catch
        {
            databaseItems = Array.Empty<ArchivedProjectItem>();
        }

        if (fileItems.Count == 0)
            return databaseItems;

        return MergeArchiveItems(fileItems, databaseItems);
    }

    public static IReadOnlyList<ArchivedProjectItem> ListBySource(
        string workspaceRoot,
        string? archiveRootDir,
        string archiveSource)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(archiveSource))
            return Array.Empty<ArchivedProjectItem>();
        var archiveRoot = ResolveArchiveRoot(workspaceRoot, archiveRootDir);
        if (!Directory.Exists(archiveRoot))
            return Array.Empty<ArchivedProjectItem>();
        return ListMetaLayout(archiveRoot, archiveSource)
            .OrderByDescending(item => item.ArchivedAt, StringComparer.Ordinal)
            .ToArray();
    }

    public static async Task ArchiveQueueProjectAsync(
        string workspaceRoot,
        string projectDir,
        string? archiveRootDir = null,
        IEnumerable<int>? preserveWorkflowEpisodes = null,
        bool deleteSourceVideos = true,
        bool deleteWorkflowVideos = true,
        bool deleteMaterialVideos = true,
        string source = "tiktok",
        TikTokAccountProfile? account = null,
        string? queuedAt = null,
        string? uploadCompletedAt = null,
        CancellationToken ct = default,
        bool useQueueState = true)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            throw new DirectoryNotFoundException($"工作目录不存在：{workspaceRoot}");
        ct.ThrowIfCancellationRequested();
        var archiveRoot = ResolveArchiveRoot(workspaceRoot, archiveRootDir);
        if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir))
        {
            if (useQueueState && !string.IsNullOrWhiteSpace(queuedAt) &&
                HasCompletedArchive(workspaceRoot, archiveRoot, projectDir, account, source, queuedAt))
            {
                SaveArchiveProjectsToDatabase(workspaceRoot, List(workspaceRoot, archiveRootDir));
                WorkspaceQueueService.CommitProjectDeletion(workspaceRoot, projectDir);
                return;
            }
            throw new DirectoryNotFoundException($"项目目录不存在：{projectDir}");
        }

        var context = ProjectWorkspaceService.LoadContext(projectDir);
        var sourceProjectDir = Path.GetFullPath(context.SourceProjectDir);
        var workflowProjectDir = Path.GetFullPath(context.WorkflowProjectDir);
        var queueProject = useQueueState ? ResolveQueueProjectFromState(
            workspaceRoot,
            sourceProjectDir,
            workflowProjectDir,
            projectDir) : null;
        var queuedAtValue = FirstNonEmpty(
            queuedAt,
            queueProject?.QueuedAt,
            useQueueState ? ResolveQueuedAtFromQueueState(workspaceRoot, sourceProjectDir, workflowProjectDir, projectDir) : null);
        var uploadCompletedAtValue = FirstNonEmpty(
            uploadCompletedAt,
            queueProject?.UploadCompletedAt,
            useQueueState ? ResolveUploadCompletedAtFromQueueState(workspaceRoot, sourceProjectDir, workflowProjectDir, projectDir) : null);
        var queueOriginalTitle = queueProject?.OriginalTitle ?? "";
        var queueNewTitle = queueProject?.NewTitle ?? "";
        var sourceRoot = Path.Combine(archiveRoot, "source");
        var workflowRoot = Path.Combine(archiveRoot, "workflow");
        var metaRoot = Path.Combine(archiveRoot, "meta");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(workflowRoot);
        Directory.CreateDirectory(metaRoot);

        var projectKey = Path.GetFileName(sourceProjectDir);
        string archivedSourceDir = "";
        string archivedWorkflowDir = "";
        var preserveEpisodes = (preserveWorkflowEpisodes ?? Array.Empty<int>())
            .Where(value => value > 0)
            .ToHashSet();
        var deletedSourceVideoCount = 0;
        var deletedWorkflowVideoCount = 0;
        var deletedMaterialVideoCount = 0;
        var deletedMaterialClipVideoCount = 0;
        var deletedSystemHighlightVideoCount = 0;
        var preservedVideoCount = 0;
        var sourceVideosPrunedBeforeMove = false;
        var sourceMaterialPrunedBeforeMove = false;
        var workflowVideosPrunedBeforeMove = false;
        var workflowMaterialPrunedBeforeMove = false;

        if (Directory.Exists(sourceProjectDir))
        {
            archivedSourceDir = BuildArchiveTargetDir(sourceRoot, Path.GetFileName(sourceProjectDir));
            var sourceCrossVolume = IsCrossVolumeMove(sourceProjectDir, archivedSourceDir);
            if (sourceCrossVolume && deleteSourceVideos)
            {
                deletedSourceVideoCount = DeleteVideoFilesRecursive(sourceProjectDir);
                sourceVideosPrunedBeforeMove = true;
            }

            if (sourceCrossVolume && deleteMaterialVideos)
            {
                deletedMaterialClipVideoCount += DeleteMaterialClipVideoFiles(sourceProjectDir);
                deletedSystemHighlightVideoCount += DeleteSystemHighlightVideoFiles(sourceProjectDir);
                sourceMaterialPrunedBeforeMove = true;
            }

            MoveDirectory(sourceProjectDir, archivedSourceDir);
        }

        if (Directory.Exists(workflowProjectDir) &&
            !string.Equals(workflowProjectDir, sourceProjectDir, StringComparison.OrdinalIgnoreCase))
        {
            archivedWorkflowDir = BuildArchiveTargetDir(workflowRoot, Path.GetFileName(workflowProjectDir));
            var workflowCrossVolume = IsCrossVolumeMove(workflowProjectDir, archivedWorkflowDir);
            if (workflowCrossVolume && deleteWorkflowVideos)
            {
                (deletedWorkflowVideoCount, preservedVideoCount) =
                    DeleteWorkflowVideoFiles(workflowProjectDir, preserveEpisodes);
                workflowVideosPrunedBeforeMove = true;
            }

            if (workflowCrossVolume && deleteMaterialVideos)
            {
                deletedMaterialVideoCount = DeleteMaterialVideoFiles(workflowProjectDir);
                deletedMaterialClipVideoCount += DeleteMaterialClipVideoFiles(workflowProjectDir);
                deletedSystemHighlightVideoCount += DeleteSystemHighlightVideoFiles(workflowProjectDir);
                workflowMaterialPrunedBeforeMove = true;
            }

            MoveDirectory(workflowProjectDir, archivedWorkflowDir);
        }

        if (deleteSourceVideos &&
            !sourceVideosPrunedBeforeMove &&
            !string.IsNullOrWhiteSpace(archivedSourceDir) &&
            Directory.Exists(archivedSourceDir))
        {
            deletedSourceVideoCount = DeleteVideoFilesRecursive(archivedSourceDir);
        }

        if (!string.IsNullOrWhiteSpace(archivedWorkflowDir) && Directory.Exists(archivedWorkflowDir))
        {
            if (deleteWorkflowVideos && !workflowVideosPrunedBeforeMove)
            {
                (deletedWorkflowVideoCount, preservedVideoCount) =
                    DeleteWorkflowVideoFiles(archivedWorkflowDir, preserveEpisodes);
            }

            if (deleteMaterialVideos && !workflowMaterialPrunedBeforeMove)
            {
                deletedMaterialVideoCount = DeleteMaterialVideoFiles(archivedWorkflowDir);
                deletedMaterialClipVideoCount += DeleteMaterialClipVideoFiles(archivedWorkflowDir);
                deletedSystemHighlightVideoCount += DeleteSystemHighlightVideoFiles(archivedWorkflowDir);
            }
        }

        if (deleteMaterialVideos &&
            !sourceMaterialPrunedBeforeMove &&
            !string.IsNullOrWhiteSpace(archivedSourceDir) &&
            Directory.Exists(archivedSourceDir))
        {
            deletedMaterialClipVideoCount += DeleteMaterialClipVideoFiles(archivedSourceDir);
            deletedSystemHighlightVideoCount += DeleteSystemHighlightVideoFiles(archivedSourceDir);
        }

        // Once directory moves have started, archive finalization is non-cancellable:
        // cancelling between the move and metadata write would leave real files in the
        // archive tree with no discoverable index entry.
        var sourceInfo = ReadInfo(archivedSourceDir);
        var workflowInfo = ReadInfo(archivedWorkflowDir);
        var originalTitle = FirstNonEmpty(
            queueOriginalTitle,
            Pick(sourceInfo, OriginalTitleKeys),
            Pick(workflowInfo, OriginalTitleKeys),
            projectKey);
        var newTitle = FirstNonEmpty(
            queueNewTitle,
            Pick(workflowInfo, NewTitleKeys),
            Pick(sourceInfo, NewTitleKeys),
            Path.GetFileName(workflowProjectDir).TrimStart('_'),
            projectKey);
        var metadataPath = BuildArchiveMetadataPath(metaRoot, projectKey);
        var accountProfileId = (account?.Id ?? "").Trim();
        var accountProfileName = FirstNonEmpty(account?.DisplayName, account?.Name);
        var metadata = new Dictionary<string, object?>
        {
            ["projectKey"] = projectKey,
            ["displayName"] = projectKey,
            ["originalTitle"] = originalTitle,
            ["newTitle"] = newTitle,
            ["accountProfileId"] = accountProfileId,
            ["account_profile_id"] = accountProfileId,
            ["accountProfileName"] = accountProfileName,
            ["account_profile_name"] = accountProfileName,
            ["archiveSource"] = source.Trim(),
            ["archivedAt"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            ["queuedAt"] = queuedAtValue,
            ["queued_at"] = queuedAtValue,
            ["uploadCompletedAt"] = uploadCompletedAtValue,
            ["upload_completed_at"] = uploadCompletedAtValue,
            ["workspaceRoot"] = Path.GetFullPath(workspaceRoot),
            ["workspaceRootAtArchive"] = Path.GetFullPath(workspaceRoot),
            ["archiveLayoutVersion"] = 2,
            ["sourceProjectDir"] = sourceProjectDir,
            ["workflowProjectDir"] = workflowProjectDir,
            ["archivedSourceDir"] = archivedSourceDir,
            ["archivedWorkflowDir"] = archivedWorkflowDir,
            ["deleteSourceVideos"] = deleteSourceVideos,
            ["deleteWorkflowVideos"] = deleteWorkflowVideos,
            ["deleteMaterialVideos"] = deleteMaterialVideos,
            ["deletedVideoFileCount"] =
                deletedSourceVideoCount + deletedWorkflowVideoCount + deletedMaterialVideoCount + deletedMaterialClipVideoCount + deletedSystemHighlightVideoCount,
            ["deletedSystemHighlightVideoFileCount"] = deletedSystemHighlightVideoCount,
            ["preservedVideoFileCount"] = preservedVideoCount,
            ["deletedSourceVideoFileCount"] = deletedSourceVideoCount,
            ["deletedWorkflowVideoFileCount"] = deletedWorkflowVideoCount,
            ["deletedMaterialVideoFileCount"] = deletedMaterialVideoCount,
            ["deletedMaterialClipVideoFileCount"] = deletedMaterialClipVideoCount,
            ["queueProjectState"] = queueProject?.ToPayload(),
        };
        await File.WriteAllTextAsync(
            metadataPath,
            JsonSerializer.Serialize(metadata, JsonOptions),
            Encoding.UTF8,
            CancellationToken.None).ConfigureAwait(false);

        if (useQueueState)
        {
            SaveArchiveProjectsToDatabase(workspaceRoot, List(workspaceRoot, archiveRootDir));
            // Remove only this queue entry and prevent a pending pre-archive snapshot from restoring it.
            WorkspaceQueueService.CommitProjectDeletion(workspaceRoot, queueProject?.ProjectDir ?? projectDir);
        }
    }

    private static bool HasCompletedArchive(string workspace, string archiveRoot, string projectDir,
        TikTokAccountProfile? account, string source, string queuedAt)
    {
        if (!WorkspaceQueueService.IsProjectInsideWorkspace(workspace, projectDir)) return false;
        var meta = Path.Combine(archiveRoot, "meta");
        if (!Directory.Exists(meta)) return false;
        bool SamePath(string left, string right) =>
            Path.IsPathFullyQualified(left) && Path.IsPathFullyQualified(right) &&
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        foreach (var file in Directory.EnumerateFiles(meta, "*.json"))
        {
            var payload = ReadJsonObject(file);
            if (!SamePath(ReadString(payload, "workspaceRoot"), workspace) ||
                ReadString(payload, "queuedAt") != queuedAt ||
                ReadString(payload, "archiveSource") != source ||
                ReadString(payload, "accountProfileId") != (account?.Id ?? "")) continue;
            var archivedSource = ReadString(payload, "archivedSourceDir");
            var archivedWorkflow = ReadString(payload, "archivedWorkflowDir");
            if ((archivedSource.Length > 0 && !(IsWithin(archivedSource, Path.Combine(archiveRoot, "source")) && Directory.Exists(archivedSource))) ||
                (archivedWorkflow.Length > 0 && !(IsWithin(archivedWorkflow, Path.Combine(archiveRoot, "workflow")) && Directory.Exists(archivedWorkflow))))
                continue;
            if ((archivedSource.Length > 0 && SamePath(ReadString(payload, "sourceProjectDir"), projectDir)) ||
                (archivedWorkflow.Length > 0 && SamePath(ReadString(payload, "workflowProjectDir"), projectDir)))
                return true;
        }
        return false;
    }

    public static void Restore(string workspaceRoot, string archiveProjectDir, string? archiveRootDir = null,
        bool useQueueState = true)
    {
        var archiveRoot = ResolveArchiveRoot(workspaceRoot, archiveRootDir);
        var archiveRef = useQueueState ? EnsureArchiveMetadataReference(workspaceRoot, archiveProjectDir) : archiveProjectDir;
        var (payload, metadataPath, archiveDir) = LoadArchiveReference(archiveRef, archiveRoot);
        var source = BuildRestoreComponent(
            payload,
            archiveRoot,
            archiveDir,
            workspaceRoot,
            isWorkflow: false);
        var workflow = BuildRestoreComponent(
            payload,
            archiveRoot,
            archiveDir,
            workspaceRoot,
            isWorkflow: true);
        var components = new[] { source, workflow }.Where(component => component.Expected).ToArray();
        if (components.Length == 0)
            throw new InvalidOperationException("归档元数据中没有可回退的 Source 或 Workflow 目录，已保留归档记录。");

        var overlappingComponents = components
            .Where(component =>
                component.ArchiveExists &&
                component.TargetExists)
            .Select(component => new
            {
                Component = component,
                TargetIsEmpty = IsDirectoryEmpty(component.TargetPath),
            })
            .ToArray();
        var conflicts = overlappingComponents
            .Where(item => !item.TargetIsEmpty)
            .Select(item =>
                $"{item.Component.Label} 归档目录和恢复目标同时存在：" +
                $"{item.Component.ArchivePath} -> {item.Component.TargetPath}")
            .ToArray();
        if (conflicts.Length > 0)
        {
            throw new InvalidOperationException(
                $"检测到目录冲突，未移动任何目录，已保留归档记录。{Environment.NewLine}" +
                string.Join(Environment.NewLine, conflicts));
        }

        var missing = components
            .Where(component => !component.ArchiveExists && !component.TargetExists)
            .Select(component => $"{component.Label} 目录在归档区和原工作区均不存在：{component.ArchivePath}")
            .ToArray();
        if (missing.Length > 0)
        {
            throw new DirectoryNotFoundException(
                $"归档目录缺失，未移动任何目录，已保留归档记录。{Environment.NewLine}" +
                string.Join(Environment.NewLine, missing));
        }

        // An interrupted/legacy restore can leave an empty target directory behind.
        // Removing it non-recursively is safe: if anything appears after the preflight,
        // Directory.Delete fails instead of overwriting user data.
        foreach (var item in overlappingComponents.Where(item => item.TargetIsEmpty))
        {
            Directory.Delete(item.Component.TargetPath, recursive: false);
        }

        foreach (var component in components.Where(component =>
                     Directory.Exists(component.ArchivePath) &&
                     !Directory.Exists(component.TargetPath)))
        {
            MoveDirectory(component.ArchivePath, component.TargetPath);
        }

        var restoredSource = Directory.Exists(source.TargetPath) ? source.TargetPath : null;
        var restoredWorkflow = Directory.Exists(workflow.TargetPath) ? workflow.TargetPath : null;

        UpdateRestoredMetadata(restoredSource, restoredWorkflow);
        if (useQueueState)
        {
            WorkspaceQueueService.ForgetDeletedProjects(workspaceRoot,
                new[] { restoredSource, restoredWorkflow }.OfType<string>());
            UpdateQueueStateForRestoredProject(workspaceRoot, restoredSource, payload);
        }
        CleanupArchiveReference(metadataPath, archiveDir);
        if (useQueueState)
            RemoveArchiveFromDatabase(workspaceRoot, metadataPath);
    }

    private static bool IsDirectoryEmpty(string path) =>
        !Directory.EnumerateFileSystemEntries(path).Any();

    public static Task DeleteAsync(
        string workspaceRoot,
        string archiveProjectDir,
        string? archiveRootDir = null,
        CancellationToken ct = default)
    {
        var archiveRoot = ResolveArchiveRoot(workspaceRoot, archiveRootDir);
        var archiveRef = EnsureArchiveMetadataReference(workspaceRoot, archiveProjectDir);
        var (payload, metadataPath, archiveDir) = LoadArchiveReference(archiveRef, archiveRoot);
        ct.ThrowIfCancellationRequested();

        foreach (var key in new[] { "archivedSourceDir", "archivedWorkflowDir" })
        {
            var path = ReadString(payload, key);
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                continue;
            if (!IsWithin(path, archiveRoot))
                throw new InvalidOperationException($"拒绝删除归档根目录外路径：{path}");
            Directory.Delete(path, recursive: true);
        }

        if (File.Exists(metadataPath))
        {
            File.Delete(metadataPath);
            PruneEmptyParent(metadataPath, archiveRoot);
        }
        else if (Directory.Exists(archiveDir) && IsWithin(archiveDir, archiveRoot))
        {
            Directory.Delete(archiveDir, recursive: true);
        }

        RemoveArchiveFromDatabase(workspaceRoot, metadataPath);
        return Task.CompletedTask;
    }

    public static QueueProjectItem ToQueueItemForSync(ArchivedProjectItem item)
    {
        var episodeCount = ResolveArchivedEpisodeCount(item);
        return new QueueProjectItem
        {
            ProjectDir = FirstNonEmpty(item.ArchivedWorkflowDir, item.ArchivedSourceDir, item.MetadataPath),
            DisplayName = item.DisplayName,
            OriginalTitle = item.OriginalTitle,
            NewTitle = item.NewTitle,
            AccountProfileId = item.AccountProfileId,
            AccountProfileName = item.AccountProfileName,
            EpisodeCount = Math.Max(1, episodeCount),
            QueuedAt = NormalizeTime(FirstNonEmpty(item.QueuedAt, item.ArchivedAt)),
            UploadCompletedAt = NormalizeTime(FirstNonEmpty(item.UploadCompletedAt, item.ArchivedAt)),
            StatusText = QueueStepStatus.Completed,
            StepStates = new Dictionary<string, string>
            {
                [QueueStepKeys.UploadSeries] = QueueStepStatus.Completed,
            },
        };
    }

    private static IReadOnlyList<ArchivedProjectItem> ListMetaLayout(string archiveRoot, string? archiveSource)
    {
        var metadataRoot = Path.Combine(archiveRoot, "meta");
        if (!Directory.Exists(metadataRoot))
            return Array.Empty<ArchivedProjectItem>();

        var items = new List<ArchivedProjectItem>();
        foreach (var metadataPath in Directory.EnumerateFiles(metadataRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            var payload = ReadJsonObject(metadataPath);
            var storedSource = ReadString(payload, "archiveSource");
            if (!MatchesArchiveSource(archiveSource, storedSource))
                continue;
            items.Add(BuildItemFromPayload(payload, metadataPath, metadataPath));
        }

        return items;
    }

    private static bool MatchesArchiveSource(string? requested, string stored)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return string.IsNullOrWhiteSpace(stored) ||
                   string.Equals(stored, "tiktok", StringComparison.OrdinalIgnoreCase);
        return string.Equals(stored, requested, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<ArchivedProjectItem> ListLegacyProjectLayout(
        string archiveRoot,
        IReadOnlyCollection<ArchivedProjectItem> existing)
    {
        var seen = existing
            .Select(item => PathKey(item.MetadataPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = new List<ArchivedProjectItem>();
        foreach (var dir in Directory.EnumerateDirectories(archiveRoot).OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, "source", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "workflow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "meta", StringComparison.OrdinalIgnoreCase))
                continue;

            var metadataPath = Path.Combine(dir, "archive-meta.json");
            if (!File.Exists(metadataPath) || seen.Contains(PathKey(metadataPath)))
                continue;
            var payload = ReadJsonObject(metadataPath);
            items.Add(BuildItemFromPayload(payload, metadataPath, dir));
        }

        return items;
    }

    private static ArchivedProjectItem BuildItemFromPayload(
        Dictionary<string, object?> payload,
        string metadataPath,
        string archiveProjectDir)
    {
        var projectKey = FirstNonEmpty(
            ReadString(payload, "projectKey"),
            ReadString(payload, "project_key"),
            ReadString(payload, "ProjectKey"),
            Path.GetFileNameWithoutExtension(metadataPath));
        var sourceDir = FirstNonEmpty(
            ReadString(payload, "archivedSourceDir"),
            ReadString(payload, "archived_source_dir"),
            Path.Combine(archiveProjectDir, "source"));
        var workflowDir = FirstNonEmpty(
            ReadString(payload, "archivedWorkflowDir"),
            ReadString(payload, "archived_workflow_dir"),
            Path.Combine(archiveProjectDir, "workflow"));
        if (File.Exists(archiveProjectDir))
            archiveProjectDir = metadataPath;
        var sourceInfo = ReadInfo(sourceDir);
        var workflowInfo = ReadInfo(workflowDir);
        var originalTitle = FirstNonEmpty(
            ReadString(payload, "originalTitle"),
            ReadString(payload, "original_title"),
            ReadString(payload, "SourceName"),
            Pick(sourceInfo, OriginalTitleKeys),
            Pick(workflowInfo, OriginalTitleKeys),
            projectKey);
        var newTitle = FirstNonEmpty(
            ReadString(payload, "newTitle"),
            ReadString(payload, "new_title"),
            ReadString(payload, "DisplayName"),
            Pick(workflowInfo, NewTitleKeys),
            Pick(sourceInfo, NewTitleKeys),
            projectKey);

        return new ArchivedProjectItem(
            ProjectKey: projectKey,
            DisplayName: FirstNonEmpty(
                ReadString(payload, "displayName"),
                ReadString(payload, "display_name"),
                ReadString(payload, "DisplayName"),
                projectKey),
            OriginalTitle: originalTitle,
            NewTitle: newTitle,
            ArchivedAt: FirstNonEmpty(
                ReadString(payload, "archivedAt"),
                ReadString(payload, "archived_at"),
                ReadString(payload, "ArchivedAt")),
            QueuedAt: FirstNonEmpty(
                ReadString(payload, "queuedAt"),
                ReadString(payload, "queued_at"),
                ReadString(payload, "QueuedAt")),
            MetadataPath: metadataPath,
            ArchiveProjectDir: archiveProjectDir,
            ArchiveSource: FirstNonEmpty(
                ReadString(payload, "archiveSource"),
                ReadString(payload, "archive_source"),
                "tiktok"),
            ArchivedSourceDir: Directory.Exists(sourceDir) ? Path.GetFullPath(sourceDir) : sourceDir,
            ArchivedWorkflowDir: Directory.Exists(workflowDir) ? Path.GetFullPath(workflowDir) : workflowDir,
            AccountProfileId: FirstNonEmpty(
                ReadString(payload, "accountProfileId"),
                ReadString(payload, "account_profile_id")),
            AccountProfileName: FirstNonEmpty(
                ReadString(payload, "accountProfileName"),
                ReadString(payload, "account_profile_name")),
            UploadCompletedAt: FirstNonEmpty(
                ReadString(payload, "uploadCompletedAt"),
                ReadString(payload, "upload_completed_at"),
                ReadString(payload, "UploadCompletedAt")),
            SourceProjectDir: FirstNonEmpty(
                ReadString(payload, "sourceProjectDir"),
                ReadString(payload, "source_project_dir"),
                ReadString(payload, "SourceProjectDir")),
            WorkflowProjectDir: FirstNonEmpty(
                ReadString(payload, "workflowProjectDir"),
                ReadString(payload, "workflow_project_dir"),
                ReadString(payload, "WorkflowProjectDir")));
    }

    private sealed record RestoreComponent(
        string Label,
        bool Expected,
        string ArchivePath,
        string TargetPath,
        bool ArchiveExists,
        bool TargetExists);

    private static RestoreComponent BuildRestoreComponent(
        IReadOnlyDictionary<string, object?> payload,
        string archiveRoot,
        string archiveDir,
        string workspaceRoot,
        bool isWorkflow)
    {
        var archivedPath = ResolveArchivedComponentPath(payload, archiveRoot, archiveDir, isWorkflow);
        var storedArchivedPath = isWorkflow
            ? ReadString(payload, "archivedWorkflowDir", "archived_workflow_dir")
            : ReadString(payload, "archivedSourceDir", "archived_source_dir");
        var legacyPath = Path.Combine(archiveDir, isWorkflow ? "workflow" : "source");
        var expected = !string.IsNullOrWhiteSpace(storedArchivedPath) ||
                       Directory.Exists(legacyPath) ||
                       Directory.Exists(archivedPath);
        var targetPath = ResolveRestoreTargetPath(payload, workspaceRoot, archivedPath, isWorkflow);
        return new RestoreComponent(
            isWorkflow ? "Workflow" : "Source",
            expected,
            archivedPath,
            targetPath,
            Directory.Exists(archivedPath),
            Directory.Exists(targetPath));
    }

    private static string ResolveArchivedComponentPath(
        IReadOnlyDictionary<string, object?> payload,
        string archiveRoot,
        string archiveDir,
        bool isWorkflow)
    {
        var storedPath = isWorkflow
            ? ReadString(payload, "archivedWorkflowDir", "archived_workflow_dir")
            : ReadString(payload, "archivedSourceDir", "archived_source_dir");
        var componentName = isWorkflow ? "workflow" : "source";
        var componentRoot = Path.Combine(archiveRoot, componentName);
        var projectKey = ReadString(payload, "projectKey", "project_key", "ProjectKey");
        var newTitle = ReadString(payload, "newTitle", "new_title");
        var legacyPath = Path.Combine(archiveDir, componentName);
        var legacyLayout = !string.Equals(
            Path.GetFileName(archiveDir),
            "meta",
            StringComparison.OrdinalIgnoreCase);
        var candidates = new List<string>();

        AddPathCandidate(candidates, storedPath);
        if (!string.IsNullOrWhiteSpace(storedPath))
            AddPathCandidate(candidates, Path.Combine(componentRoot, Path.GetFileName(storedPath)));
        if (legacyLayout)
            AddPathCandidate(candidates, legacyPath);
        if (isWorkflow)
        {
            if (!string.IsNullOrWhiteSpace(newTitle))
                AddPathCandidate(candidates, Path.Combine(componentRoot, "_" + newTitle.TrimStart('_')));
            if (!string.IsNullOrWhiteSpace(projectKey))
            {
                AddPathCandidate(candidates, Path.Combine(componentRoot, "_" + projectKey.TrimStart('_')));
                AddPathCandidate(candidates, Path.Combine(componentRoot, projectKey));
            }
        }
        else if (!string.IsNullOrWhiteSpace(projectKey))
        {
            AddPathCandidate(candidates, Path.Combine(componentRoot, projectKey));
        }

        var existing = candidates.FirstOrDefault(path => IsWithin(path, archiveRoot) && Directory.Exists(path));
        if (!string.IsNullOrWhiteSpace(existing))
            return Path.GetFullPath(existing);

        var safeStored = candidates.FirstOrDefault(path => IsWithin(path, archiveRoot));
        if (!string.IsNullOrWhiteSpace(safeStored))
            return Path.GetFullPath(safeStored);

        var fallbackName = isWorkflow
            ? FirstNonEmpty(
                string.IsNullOrWhiteSpace(newTitle) ? "" : "_" + newTitle.TrimStart('_'),
                string.IsNullOrWhiteSpace(projectKey) ? "" : "_" + projectKey.TrimStart('_'),
                "workflow")
            : FirstNonEmpty(projectKey, "source");
        return Path.Combine(componentRoot, SanitizeName(fallbackName));
    }

    private static string ResolveRestoreTargetPath(
        IReadOnlyDictionary<string, object?> payload,
        string workspaceRoot,
        string archivedPath,
        bool isWorkflow)
    {
        var workspace = Path.GetFullPath(workspaceRoot);
        var storedTarget = isWorkflow
            ? ReadString(payload, "workflowProjectDir", "workflow_project_dir", "WorkflowProjectDir")
            : ReadString(payload, "sourceProjectDir", "source_project_dir", "SourceProjectDir");
        if (!string.IsNullOrWhiteSpace(storedTarget) && Path.IsPathFullyQualified(storedTarget))
        {
            try
            {
                var fullStoredTarget = Path.GetFullPath(storedTarget);
                var archivedWorkspace = ResolveWorkspaceRootAtArchive(payload);
                if (!string.IsNullOrWhiteSpace(archivedWorkspace) &&
                    IsWithin(fullStoredTarget, archivedWorkspace))
                {
                    var relativeTarget = Path.GetRelativePath(archivedWorkspace, fullStoredTarget);
                    var rebasedTarget = Path.GetFullPath(relativeTarget, workspace);
                    if (IsWithin(rebasedTarget, workspace))
                        return rebasedTarget;
                }

                if (IsRestoreTargetInCurrentLayout(fullStoredTarget, workspace, isWorkflow))
                    return fullStoredTarget;
            }
            catch
            {
                // Fall through to a target rebased under the active workspace.
            }
        }

        var leaf = FirstNonEmpty(
            string.IsNullOrWhiteSpace(storedTarget) || !Path.IsPathFullyQualified(storedTarget)
                ? "" : Path.GetFileName(storedTarget),
            string.IsNullOrWhiteSpace(archivedPath) ? "" : Path.GetFileName(archivedPath),
            isWorkflow ? "workflow" : "source");
        return isWorkflow
            ? Path.Combine(workspace, "workflow", leaf)
            : Path.Combine(workspace, leaf);
    }

    private static string ResolveWorkspaceRootAtArchive(IReadOnlyDictionary<string, object?> payload)
    {
        var storedWorkspace = ReadString(
            payload,
            "workspaceRootAtArchive",
            "workspace_root_at_archive",
            "workspaceRoot",
            "workspace_root",
            "WorkspaceRootAtArchive");
        if (!string.IsNullOrWhiteSpace(storedWorkspace))
        {
            try
            {
                return Path.GetFullPath(storedWorkspace);
            }
            catch
            {
                // Legacy path inference below can still recover malformed metadata.
            }
        }

        var candidates = new List<string>();
        var sourceTarget = ReadString(
            payload,
            "sourceProjectDir",
            "source_project_dir",
            "SourceProjectDir");
        if (!string.IsNullOrWhiteSpace(sourceTarget))
        {
            try
            {
                var fullSource = Path.GetFullPath(sourceTarget);
                var sourceParent = Directory.GetParent(fullSource);
                var sourceWorkspace = string.Equals(
                        Path.GetFileName(Path.TrimEndingDirectorySeparator(fullSource)),
                        "_版权恢复",
                        StringComparison.OrdinalIgnoreCase)
                    ? sourceParent?.Parent?.FullName
                    : sourceParent?.FullName;
                AddPathCandidate(candidates, sourceWorkspace);
            }
            catch
            {
                // Try the workflow path below.
            }
        }

        var workflowTarget = ReadString(
            payload,
            "workflowProjectDir",
            "workflow_project_dir",
            "WorkflowProjectDir");
        if (!string.IsNullOrWhiteSpace(workflowTarget))
        {
            try
            {
                var workflowParent = Directory.GetParent(Path.GetFullPath(workflowTarget));
                if (workflowParent is not null &&
                    string.Equals(workflowParent.Name, "workflow", StringComparison.OrdinalIgnoreCase))
                {
                    AddPathCandidate(candidates, workflowParent.Parent?.FullName);
                }
            }
            catch
            {
                // Source inference above may already be sufficient.
            }
        }

        var distinctCandidates = candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToArray();
        return distinctCandidates.Length == 1
            ? distinctCandidates[0]
            : "";
    }

    private static bool IsRestoreTargetInCurrentLayout(
        string targetPath,
        string workspaceRoot,
        bool isWorkflow)
    {
        var expectedParent = isWorkflow
            ? Path.Combine(workspaceRoot, "workflow")
            : workspaceRoot;
        var actualParent = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        return !string.IsNullOrWhiteSpace(actualParent) &&
               string.Equals(
                   Path.TrimEndingDirectorySeparator(Path.GetFullPath(actualParent)),
                   Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedParent)),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static void AddPathCandidate(ICollection<string> candidates, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!candidates.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                candidates.Add(fullPath);
        }
        catch
        {
            // Invalid historical paths are ignored; later candidates can still recover the project.
        }
    }

    private static (Dictionary<string, object?> Payload, string MetadataPath, string ArchiveDir) LoadArchiveReference(
        string archiveRef,
        string archiveRoot)
    {
        var target = Path.GetFullPath(archiveRef);
        if (!File.Exists(target) && !Directory.Exists(target))
            throw new FileNotFoundException($"归档项目不存在：{target}", target);
        if (!IsWithin(target, archiveRoot))
            throw new InvalidOperationException($"只允许操作 archive 目录下的归档项目：{target}");

        var metadataPath = File.Exists(target)
            ? target
            : Path.Combine(target, "archive-meta.json");
        if (!File.Exists(metadataPath))
            throw new FileNotFoundException("未找到归档元数据", metadataPath);
        var archiveDir = File.Exists(target) ? Path.GetDirectoryName(metadataPath)! : target;
        return (ReadJsonObject(metadataPath), metadataPath, archiveDir);
    }

    private static string EnsureArchiveMetadataReference(string workspaceRoot, string archiveRef)
    {
        var reference = Path.GetFullPath(archiveRef);
        if (File.Exists(reference) || Directory.Exists(reference))
            return reference;

        var payload = FindArchivePayloadForReference(workspaceRoot, reference);
        if (payload.Count == 0)
            return reference;

        var metadataPath = FirstNonEmpty(
            ReadString(payload, "metadata_path", "metadataPath"),
            reference);
        metadataPath = Path.GetFullPath(metadataPath);
        Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
        File.WriteAllText(
            metadataPath,
            JsonSerializer.Serialize(ArchivePayloadToMetadata(payload, metadataPath), JsonOptions),
            Encoding.UTF8);
        return metadataPath;
    }

    private static Dictionary<string, object?> FindArchivePayloadForReference(string workspaceRoot, string archiveRef)
    {
        var location = WorkspaceDatabaseLocation.Resolve(workspaceRoot);
        var dbPath = location.Path;
        if (!File.Exists(dbPath)) return new Dictionary<string, object?>(StringComparer.Ordinal);
        WorkspaceQueueDatabase.EnsureDatabase(dbPath);
        var referenceKey = PathKey(archiveRef);
        var referenceStem = Path.GetFileNameWithoutExtension(archiveRef);

        using var conn = WorkspaceQueueDatabase.OpenConnection(dbPath, readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT archive_id, metadata_path, payload_json FROM archive_projects WHERE workspace_id = $workspace";
        cmd.Parameters.AddWithValue("$workspace", location.WorkspaceId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var archiveId = reader.IsDBNull(0) ? "" : reader.GetString(0);
            var metadataPath = reader.IsDBNull(1) ? "" : reader.GetString(1);
            var payload = ReadPayloadJson(reader.IsDBNull(2) ? "{}" : reader.GetString(2));
            var projectKey = ReadString(payload, "project_key", "projectKey");
            if (!string.IsNullOrWhiteSpace(metadataPath) && PathKey(metadataPath) == referenceKey)
                return payload;
            if (!string.IsNullOrWhiteSpace(referenceStem) &&
                (string.Equals(location.ArchiveKey(referenceStem), archiveId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(referenceStem, projectKey, StringComparison.OrdinalIgnoreCase)))
                return payload;
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal);
    }

    private static Dictionary<string, object?> ArchivePayloadToMetadata(
        IReadOnlyDictionary<string, object?> payload,
        string metadataPath)
    {
        var projectKey = FirstNonEmpty(
            ReadString(payload, "project_key", "projectKey"),
            Path.GetFileNameWithoutExtension(metadataPath));
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["projectKey"] = projectKey,
            ["displayName"] = FirstNonEmpty(ReadString(payload, "display_name", "displayName"), projectKey),
            ["originalTitle"] = ReadString(payload, "original_title", "originalTitle"),
            ["newTitle"] = ReadString(payload, "new_title", "newTitle"),
            ["archiveSource"] = FirstNonEmpty(ReadString(payload, "archive_source", "archiveSource"), "tiktok"),
            ["archivedAt"] = ReadString(payload, "archived_at", "archivedAt"),
            ["queuedAt"] = ReadString(payload, "queued_at", "queuedAt"),
            ["queued_at"] = ReadString(payload, "queued_at", "queuedAt"),
            ["uploadCompletedAt"] = ReadString(payload, "upload_completed_at", "uploadCompletedAt"),
            ["upload_completed_at"] = ReadString(payload, "upload_completed_at", "uploadCompletedAt"),
            ["sourceProjectDir"] = ReadString(payload, "source_project_dir", "sourceProjectDir"),
            ["workflowProjectDir"] = ReadString(payload, "workflow_project_dir", "workflowProjectDir"),
            ["archivedSourceDir"] = ReadString(payload, "archived_source_dir", "archivedSourceDir"),
            ["archivedWorkflowDir"] = ReadString(payload, "archived_workflow_dir", "archivedWorkflowDir"),
        };
    }

    private static void CleanupArchiveReference(string metadataPath, string archiveDir)
    {
        if (File.Exists(metadataPath))
            File.Delete(metadataPath);

        if (Directory.Exists(archiveDir) &&
            string.Equals(Path.GetFileName(archiveDir), "meta", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (Directory.Exists(archiveDir) && !Directory.EnumerateFileSystemEntries(archiveDir).Any())
            Directory.Delete(archiveDir);
    }

    private static void UpdateQueueStateForRestoredProject(
        string workspaceRoot,
        string? restoredSourceDir,
        IReadOnlyDictionary<string, object?> archivePayload)
    {
        if (string.IsNullOrWhiteSpace(restoredSourceDir) || !Directory.Exists(restoredSourceDir))
            return;

        var state = WorkspaceQueueDatabase.Load(workspaceRoot);
        var items = state.Items.ToList();
        var options = QueueRunOptions.FromDictionary(state.Options);
        var normalized = Path.GetFullPath(restoredSourceDir);
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var proofMaterialStatementDate = ResolveProofMaterialStatementDate(archivePayload);
        QueueProjectItem? restoredItem = null;
        var remaining = new List<QueueProjectItem>();

        foreach (var item in items)
        {
            var projectDir = item.ProjectDir;
            var itemPath = string.IsNullOrWhiteSpace(projectDir) ? "" : Path.GetFullPath(projectDir);
            if (restoredItem is null &&
                string.Equals(itemPath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                item.Archived = false;
                item.QueuedAt = timestamp;
                item.ProofMaterialStatementDate = proofMaterialStatementDate;
                restoredItem = item;
                continue;
            }

            remaining.Add(item);
        }

        if (restoredItem is null)
        {
            if (archivePayload.TryGetValue("queueProjectState", out var rawQueueState) &&
                rawQueueState is Dictionary<string, object?> queueState)
            {
                restoredItem = QueueProjectItem.FromPayload(queueState);
                restoredItem.ProjectDir = normalized;
                restoredItem.Archived = false;
                restoredItem.Enabled = false;
                restoredItem.QueuedAt = timestamp;
                restoredItem.ProofMaterialStatementDate = proofMaterialStatementDate;
            }
            else
            {
                var scanned = WorkspaceProjectScanner.BuildProject(normalized);
                restoredItem = new QueueProjectItem
                {
                    ProjectDir = scanned.ProjectDir,
                    DisplayName = scanned.DisplayName,
                    OriginalTitle = scanned.OriginalTitle,
                    NewTitle = scanned.NewTitle,
                    Description = scanned.Description,
                    GenreCategory = scanned.GenreCategory,
                    EpisodeCount = scanned.EpisodeCount,
                    VideoVertical = scanned.VideoVertical,
                    PrimaryVideoPath = scanned.PrimaryVideoPath,
                    CoverPath = scanned.CoverPath,
                    Archived = false,
                    Enabled = false,
                    QueuedAt = timestamp,
                    ProofMaterialStatementDate = proofMaterialStatementDate,
                };
            }
        }
        else
        {
            restoredItem.Archived = false;
            restoredItem.QueuedAt = timestamp;
            restoredItem.ProofMaterialStatementDate = proofMaterialStatementDate;
        }

        // The archive index is the authoritative snapshot of the titles at archive
        // time. Older/database-reconstructed archives may not contain queueProjectState,
        // while copied project metadata can be stale or contain the published-video
        // recovery placeholder. Do not let a fallback filesystem scan replace a title
        // that the archive itself still knows.
        var archivedDisplayName = ReadString(archivePayload, "displayName", "display_name");
        var archivedOriginalTitle = ReadString(archivePayload, "originalTitle", "original_title");
        var archivedNewTitle = ReadString(archivePayload, "newTitle", "new_title");
        if (!string.IsNullOrWhiteSpace(archivedDisplayName))
            restoredItem.DisplayName = archivedDisplayName;
        if (!string.IsNullOrWhiteSpace(archivedOriginalTitle))
            restoredItem.OriginalTitle = archivedOriginalTitle;
        if (!string.IsNullOrWhiteSpace(archivedNewTitle))
            restoredItem.NewTitle = archivedNewTitle;

        remaining.Add(restoredItem);

        WorkspaceQueueService.SaveRunOptions(workspaceRoot, remaining, options);
    }

    private static string ResolveProofMaterialStatementDate(
        IReadOnlyDictionary<string, object?> archivePayload)
    {
        var archivedAt = FirstNonEmpty(
            ReadString(archivePayload, "archivedAt"),
            ReadString(archivePayload, "archived_at"),
            ReadString(archivePayload, "ArchivedAt"));
        if (DateTimeOffset.TryParse(
                archivedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal,
                out var parsed))
            return DateOnly.FromDateTime(parsed.DateTime).ToString("yyyy-MM-dd");

        return "";
    }

    private static QueueProjectItem? ResolveQueueProjectFromState(string workspaceRoot, params string[] projectDirs)
    {
        try
        {
            var candidates = projectDirs
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (candidates.Count == 0)
                return null;

            return WorkspaceQueueDatabase.Load(workspaceRoot).Items.FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(item.ProjectDir) &&
                candidates.Contains(Path.GetFullPath(item.ProjectDir)));
        }
        catch
        {
            return null;
        }
    }

    private static void UpdateRestoredMetadata(string? restoredSourceDir, string? restoredWorkflowDir)
    {
        var updates = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sourceProjectDir"] = restoredSourceDir ?? "",
            ["workflowProjectDir"] = restoredWorkflowDir ?? "",
            ["workflowDirName"] = string.IsNullOrWhiteSpace(restoredWorkflowDir) ? "" : Path.GetFileName(restoredWorkflowDir),
        };

        foreach (var metadataPath in new[]
                 {
                     string.IsNullOrWhiteSpace(restoredSourceDir) ? "" : Path.Combine(restoredSourceDir, "shortdrama-project.json"),
                     string.IsNullOrWhiteSpace(restoredWorkflowDir) ? "" : Path.Combine(restoredWorkflowDir, "shortdrama-project.json"),
                 })
        {
            if (string.IsNullOrWhiteSpace(metadataPath) || !File.Exists(metadataPath)) continue;
            Dictionary<string, object?> payload;
            try
            {
                payload = JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(metadataPath), CompactJsonOptions)
                          ?? new Dictionary<string, object?>(StringComparer.Ordinal);
            }
            catch
            {
                payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            }

            foreach (var (key, value) in updates)
            {
                if (!string.IsNullOrWhiteSpace(value?.ToString()))
                    payload[key] = value;
            }

            File.WriteAllText(metadataPath, JsonSerializer.Serialize(payload, JsonOptions));
        }
    }

    private static IReadOnlyList<ArchivedProjectItem> BackfillQueuedAtFromQueueState(
        string workspaceRoot,
        IReadOnlyList<ArchivedProjectItem> items)
    {
        if (items.Count == 0 || items.All(item => !string.IsNullOrWhiteSpace(item.QueuedAt)))
            return items;

        var queuedAtByDir = LoadQueuedAtByProjectDir(workspaceRoot);
        if (queuedAtByDir.Count == 0)
            return items;

        var changed = false;
        var result = new List<ArchivedProjectItem>(items.Count);
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.QueuedAt))
            {
                result.Add(item);
                continue;
            }

            var queuedAt = ResolveArchivedQueuedAt(item, workspaceRoot, queuedAtByDir);
            if (string.IsNullOrWhiteSpace(queuedAt))
            {
                result.Add(item);
                continue;
            }

            result.Add(item with { QueuedAt = queuedAt });
            changed = true;
        }

        return changed ? result : items;
    }

    private static IReadOnlyDictionary<string, string> LoadQueuedAtByProjectDir(string workspaceRoot)
    {
        try
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in WorkspaceQueueDatabase.Load(workspaceRoot).Items)
            {
                if (string.IsNullOrWhiteSpace(item.ProjectDir) || string.IsNullOrWhiteSpace(item.QueuedAt))
                    continue;
                result.TryAdd(PathKey(item.ProjectDir), item.QueuedAt.Trim());
            }

            return result;
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string ResolveArchivedQueuedAt(
        ArchivedProjectItem item,
        string workspaceRoot,
        IReadOnlyDictionary<string, string> queuedAtByDir)
    {
        foreach (var candidate in EnumerateOriginalProjectDirCandidates(item, workspaceRoot))
        {
            if (queuedAtByDir.TryGetValue(PathKey(candidate), out var queuedAt))
                return queuedAt;
        }

        return "";
    }

    private static IEnumerable<string> EnumerateOriginalProjectDirCandidates(
        ArchivedProjectItem item,
        string workspaceRoot)
    {
        Dictionary<string, object?> payload = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(item.MetadataPath) && File.Exists(item.MetadataPath))
            payload = ReadJsonObject(item.MetadataPath);

        foreach (var value in new[]
                 {
                     item.SourceProjectDir,
                     item.WorkflowProjectDir,
                     ReadString(payload, "sourceProjectDir", "source_project_dir"),
                     ReadString(payload, "workflowProjectDir", "workflow_project_dir"),
                     item.ArchivedSourceDir,
                     item.ArchivedWorkflowDir,
                     string.IsNullOrWhiteSpace(item.ProjectKey) ? "" : Path.Combine(workspaceRoot, item.ProjectKey),
                     string.IsNullOrWhiteSpace(item.ProjectKey) ? "" : Path.Combine(workspaceRoot, "workflow", item.ProjectKey),
                     string.IsNullOrWhiteSpace(item.ProjectKey) ? "" : Path.Combine(workspaceRoot, "workflow", "_" + item.ProjectKey),
                 })
        {
            if (!string.IsNullOrWhiteSpace(value))
                yield return value;
        }
    }

    private static IReadOnlyList<ArchivedProjectItem> SortItems(IEnumerable<ArchivedProjectItem> items) =>
        items
            .OrderByDescending(item => ParseSortTime(item.ArchivedAt, item.MetadataPath))
            .ThenBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static IReadOnlyList<ArchivedProjectItem> MergeArchiveItems(
        IEnumerable<ArchivedProjectItem> fileItems,
        IEnumerable<ArchivedProjectItem> databaseItems)
    {
        var merged = new Dictionary<string, ArchivedProjectItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in databaseItems)
            merged[StableArchiveId(item)] = item;
        foreach (var item in fileItems)
            merged[StableArchiveId(item)] = item;
        return merged.Values.ToList();
    }

    private static DateTimeOffset ParseSortTime(string value, string metadataPath)
    {
        if (DateTimeOffset.TryParse(value, out var parsed))
            return parsed;
        try
        {
            if (File.Exists(metadataPath))
                return File.GetLastWriteTime(metadataPath);
        }
        catch { }

        return DateTimeOffset.MinValue;
    }

    private static Dictionary<string, string> ReadInfo(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        var path = Path.Combine(dir, "短剧信息.txt");
        return ProjectInfoTextHelper.ParseInfoFile(path);
    }

    private static string Pick(IReadOnlyDictionary<string, string> values, IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return "";
    }

    private static string BuildArchiveMetadataPath(string metaRoot, string projectKey)
    {
        var candidate = Path.Combine(metaRoot, $"{SanitizeName(projectKey)}.json");
        if (!File.Exists(candidate)) return candidate;
        var suffix = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(metaRoot, $"{SanitizeName(projectKey)}-{suffix}.json");
    }

    private static string BuildArchiveTargetDir(string parentRoot, string projectName)
    {
        var candidate = Path.Combine(parentRoot, SanitizeName(projectName));
        if (!Directory.Exists(candidate) && !File.Exists(candidate))
            return candidate;
        var suffix = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(parentRoot, $"{SanitizeName(projectName)}-{suffix}");
    }

    private static string SanitizeName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var result = new string((name ?? "").Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray())
            .Trim()
            .Trim('.');
        return string.IsNullOrWhiteSpace(result) ? "archived-project" : result;
    }

    private static void MoveDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationDir)!);
        if (Directory.Exists(destinationDir))
            throw new InvalidOperationException($"目标目录已存在：{destinationDir}");
        try
        {
            Directory.Move(sourceDir, destinationDir);
        }
        catch (IOException)
        {
            CopyDirectory(sourceDir, destinationDir);
            Directory.Delete(sourceDir, recursive: true);
        }
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: false);
        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destinationDir, Path.GetFileName(dir)));
    }

    private static int DeleteVideoFilesRecursive(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            if (!VideoExtensions.Contains(Path.GetExtension(file))) continue;
            File.Delete(file);
            deleted++;
        }

        return deleted;
    }

    private static (int Deleted, int Preserved) DeleteWorkflowVideoFiles(string dir, IReadOnlySet<int> preserveWorkflowEpisodes)
    {
        var deleted = 0;
        var preserved = 0;
        foreach (var relative in WorkflowVideoDirs)
        {
            var videoDir = Path.Combine(dir, relative);
            if (!Directory.Exists(videoDir)) continue;
            if (preserveWorkflowEpisodes.Count == 0 &&
                TryDeleteWholeDirectoryIfOnlyMatchingFiles(videoDir, IsVideoFile, out var wholeDirDeleted))
            {
                deleted += wholeDirDeleted;
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(videoDir, "*", SearchOption.AllDirectories))
            {
                var extension = Path.GetExtension(file);
                if (!VideoExtensions.Contains(extension)) continue;
                if (preserveWorkflowEpisodes.Count > 0 &&
                    PreservableVideoExtensions.Contains(extension) &&
                    preserveWorkflowEpisodes.Contains(ExtractEpisodeNumber(Path.GetFileNameWithoutExtension(file))))
                {
                    preserved++;
                    continue;
                }

                File.Delete(file);
                deleted++;
            }
            PruneEmptyDirectories(videoDir);
        }

        return (deleted, preserved);
    }

    private static int DeleteMaterialVideoFiles(string dir)
    {
        var materialDir = Path.Combine(dir, "material-videos");
        if (!Directory.Exists(materialDir))
            return 0;

        return TryDeleteWholeDirectoryIfOnlyMatchingFiles(materialDir, IsVideoFile, out var deleted)
            ? deleted
            : DeleteVideoFilesRecursive(materialDir);
    }

    private static int DeleteMaterialClipVideoFiles(string dir)
    {
        var deleted = 0;
        foreach (var name in new[] { "material-clip-output", "素材剪辑输出" })
            deleted += DeleteMaterialClipVideoFilesIn(Path.Combine(dir, name));
        return deleted;
    }

    private static int DeleteMaterialClipVideoFilesIn(string clipDir)
    {
        if (!Directory.Exists(clipDir)) return 0;
        if (!ContainsSubtitlesDirectory(clipDir) &&
            TryDeleteWholeDirectoryIfOnlyMatchingFiles(clipDir, IsVideoFile, out var wholeDirDeleted))
        {
            return wholeDirDeleted;
        }

        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(clipDir, "*", SearchOption.AllDirectories))
        {
            if (IsUnderSubtitlesDirectory(clipDir, file)) continue;
            if (!VideoExtensions.Contains(Path.GetExtension(file))) continue;
            File.Delete(file);
            deleted++;
        }

        return deleted;
    }

    private static int DeleteSystemHighlightVideoFiles(string dir)
    {
        var deleted = 0;
        foreach (var name in new[] { "系统高光", "已下载系统高光" })
        {
            var highlightDir = Path.Combine(dir, name);
            if (Directory.Exists(highlightDir))
                deleted += DeleteVideoFilesRecursive(highlightDir);
        }

        return deleted;
    }

    private static bool TryDeleteWholeDirectoryIfOnlyMatchingFiles(
        string dir,
        Func<string, bool> shouldDelete,
        out int deleted)
    {
        deleted = 0;
        if (!Directory.Exists(dir))
            return true;

        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
        if (files.Count == 0)
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }

        if (files.Any(file => !shouldDelete(file)))
            return false;

        deleted = files.Count;
        Directory.Delete(dir, recursive: true);
        return true;
    }

    private static bool IsVideoFile(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path));

    private static bool ContainsSubtitlesDirectory(string rootDir)
    {
        if (!Directory.Exists(rootDir))
            return false;

        return Directory.EnumerateDirectories(rootDir, "*", SearchOption.AllDirectories)
            .Any(dir => IsSubtitleDirectoryName(Path.GetFileName(dir)));
    }

    private static bool IsUnderSubtitlesDirectory(string rootDir, string filePath)
    {
        var relative = Path.GetRelativePath(rootDir, filePath);
        var parts = relative.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 &&
               parts.Take(parts.Length - 1)
                   .Any(IsSubtitleDirectoryName);
    }

    private static bool IsSubtitleDirectoryName(string name) =>
        string.Equals(name, "subtitles", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "字幕", StringComparison.Ordinal);

    private static int ExtractEpisodeNumber(string text)
    {
        var match = Regex.Match(text, @"\u7b2c\s*0*(\d+)\s*\u96c6");
        if (match.Success && int.TryParse(match.Groups[1].Value, out var episode))
            return episode;

        var digits = new string(text.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out episode) ? episode : 0;
    }

    private static bool IsCrossVolumeMove(string sourceDir, string destinationDir)
    {
        try
        {
            var sourceRoot = Path.GetPathRoot(Path.GetFullPath(sourceDir));
            var destinationRoot = Path.GetPathRoot(Path.GetFullPath(destinationDir));
            return !string.IsNullOrWhiteSpace(sourceRoot) &&
                   !string.IsNullOrWhiteSpace(destinationRoot) &&
                   !string.Equals(sourceRoot, destinationRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void PruneEmptyDirectories(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var child in Directory.EnumerateDirectories(dir))
            PruneEmptyDirectories(child);
        if (!Directory.EnumerateFileSystemEntries(dir).Any())
            Directory.Delete(dir);
    }

    private static void PruneEmptyParent(string path, string stopRoot)
    {
        var parent = Directory.GetParent(path);
        var root = Path.GetFullPath(stopRoot);
        while (parent is not null && IsWithin(parent.FullName, root))
        {
            if (Directory.EnumerateFileSystemEntries(parent.FullName).Any())
                break;
            var next = parent.Parent;
            Directory.Delete(parent.FullName);
            parent = next;
        }
    }

    private static bool IsWithin(string path, string parent)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object?> ReadJsonObject(string path)
    {
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, object?>(StringComparer.Ordinal);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? JsonElementToDictionary(doc.RootElement)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, object?> JsonElementToDictionary(JsonElement element)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
            result[prop.Name] = JsonElementToObject(prop.Value);
        return result;
    }

    private static object? JsonElementToObject(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var l) ? l : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Object => JsonElementToDictionary(value),
        JsonValueKind.Array => value.EnumerateArray().Select(JsonElementToObject).ToList(),
        _ => null,
    };

    private static string ReadString(IReadOnlyDictionary<string, object?> payload, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (payload.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value?.ToString()))
                return value!.ToString()!.Trim();
        }

        return "";
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            var text = (value ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        return "";
    }

    private static string NormalizeTime(string value)
    {
        if (DateTimeOffset.TryParse(value, out var parsed))
            return parsed.ToString("o");
        return value;
    }

    private static string ResolveQueuedAtFromQueueState(string workspaceRoot, params string[] projectDirs)
    {
        try
        {
            var candidates = projectDirs
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (candidates.Count == 0)
                return "";

            foreach (var item in WorkspaceQueueDatabase.Load(workspaceRoot).Items)
            {
                if (string.IsNullOrWhiteSpace(item.ProjectDir) || string.IsNullOrWhiteSpace(item.QueuedAt))
                    continue;
                if (candidates.Contains(Path.GetFullPath(item.ProjectDir)))
                    return item.QueuedAt.Trim();
            }
        }
        catch
        {
            return "";
        }

        return "";
    }

    private static string ResolveUploadCompletedAtFromQueueState(string workspaceRoot, params string[] projectDirs)
    {
        try
        {
            var candidates = projectDirs
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (candidates.Count == 0)
                return "";

            foreach (var item in WorkspaceQueueDatabase.Load(workspaceRoot).Items)
            {
                if (string.IsNullOrWhiteSpace(item.ProjectDir) || string.IsNullOrWhiteSpace(item.UploadCompletedAt))
                    continue;
                if (candidates.Contains(Path.GetFullPath(item.ProjectDir)))
                    return item.UploadCompletedAt.Trim();
            }
        }
        catch
        {
            return "";
        }

        return "";
    }

    private static (string OriginalTitle, string NewTitle) ResolveTitlesFromQueueState(
        string workspaceRoot,
        params string[] projectDirs)
    {
        try
        {
            var candidates = projectDirs
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (candidates.Count == 0)
                return ("", "");

            foreach (var item in WorkspaceQueueDatabase.Load(workspaceRoot).Items)
            {
                if (string.IsNullOrWhiteSpace(item.ProjectDir) ||
                    !candidates.Contains(Path.GetFullPath(item.ProjectDir)))
                {
                    continue;
                }

                return (item.OriginalTitle.Trim(), item.NewTitle.Trim());
            }
        }
        catch
        {
            // Archive metadata can still fall back to the project files and directory name.
        }

        return ("", "");
    }

    private static int ResolveArchivedEpisodeCount(ArchivedProjectItem item)
    {
        foreach (var root in new[] { item.ArchivedWorkflowDir, item.ArchivedSourceDir })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            var state = TikTokUploadStateStore.LoadState(root);
            foreach (var key in new[] { "episode_count", "total_episodes" })
            {
                if (state.TryGetValue(key, out var value) && value.TryGetInt32(out var count) && count > 0)
                    return count;
            }

            if (state.TryGetValue("episodes", out var episodes) && episodes.ValueKind == JsonValueKind.Array)
                return episodes.GetArrayLength();
        }

        return 1;
    }

    private static void SaveArchiveProjectsToDatabase(string workspaceRoot, IReadOnlyList<ArchivedProjectItem> items)
    {
        var location = WorkspaceDatabaseLocation.Resolve(workspaceRoot);
        var dbPath = location.Path;
        WorkspaceQueueDatabase.EnsureDatabase(dbPath);
        var now = DateTimeOffset.Now.ToString("o");
        using var conn = WorkspaceQueueDatabase.OpenConnection(dbPath);
        using var tx = conn.BeginTransaction();
        var seen = new List<string>();
        foreach (var item in items)
        {
            var archiveId = location.ArchiveKey(StableArchiveId(item));
            seen.Add(archiveId);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO archive_projects (
                    archive_id, workspace_id, account_profile_id, original_title, new_title, archive_source,
                    archived_at, archived_source_dir, archived_workflow_dir, metadata_path,
                    payload_json, created_at, updated_at
                ) VALUES (
                    $archive_id, $workspace_id, $account_profile_id, $original_title, $new_title, $archive_source,
                    $archived_at, $archived_source_dir, $archived_workflow_dir, $metadata_path,
                    $payload_json, $created_at, $updated_at
                )
                ON CONFLICT(archive_id) DO UPDATE SET
                    account_profile_id = excluded.account_profile_id,
                    original_title = excluded.original_title,
                    new_title = excluded.new_title,
                    archive_source = excluded.archive_source,
                    archived_at = excluded.archived_at,
                    archived_source_dir = excluded.archived_source_dir,
                    archived_workflow_dir = excluded.archived_workflow_dir,
                    metadata_path = excluded.metadata_path,
                    payload_json = excluded.payload_json,
                    updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$archive_id", archiveId);
            cmd.Parameters.AddWithValue("$workspace_id", location.WorkspaceId);
            cmd.Parameters.AddWithValue("$account_profile_id", item.AccountProfileId);
            cmd.Parameters.AddWithValue("$original_title", item.OriginalTitle);
            cmd.Parameters.AddWithValue("$new_title", item.NewTitle);
            cmd.Parameters.AddWithValue("$archive_source", item.ArchiveSource);
            cmd.Parameters.AddWithValue("$archived_at", item.ArchivedAt);
            cmd.Parameters.AddWithValue("$archived_source_dir", item.ArchivedSourceDir);
            cmd.Parameters.AddWithValue("$archived_workflow_dir", item.ArchivedWorkflowDir);
            cmd.Parameters.AddWithValue("$metadata_path", item.MetadataPath);
            cmd.Parameters.AddWithValue("$payload_json", JsonSerializer.Serialize(ToPayload(item), CompactJsonOptions));
            cmd.Parameters.AddWithValue("$created_at", string.IsNullOrWhiteSpace(item.ArchivedAt) ? now : item.ArchivedAt);
            cmd.Parameters.AddWithValue("$updated_at", now);
            cmd.ExecuteNonQuery();
        }

        // A shared workspace can expose several account archive roots. Listing one
        // root is only an upsert. Restore and delete remove specific records.
        if (!location.IsInMainDatabase)
        {
            using var deleteCmd = conn.CreateCommand();
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM archive_projects WHERE workspace_id = ''";
            if (seen.Count > 0)
            {
                var placeholders = string.Join(", ", seen.Select((_, i) => $"$id{i}"));
                deleteCmd.CommandText += $" AND archive_id NOT IN ({placeholders})";
                for (var i = 0; i < seen.Count; i++)
                    deleteCmd.Parameters.AddWithValue($"$id{i}", seen[i]);
            }
            deleteCmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static IReadOnlyList<ArchivedProjectItem> LoadArchiveProjectsFromDatabase(string workspaceRoot)
    {
        var location = WorkspaceDatabaseLocation.Resolve(workspaceRoot);
        var dbPath = location.Path;
        if (!File.Exists(dbPath)) return Array.Empty<ArchivedProjectItem>();
        WorkspaceQueueDatabase.EnsureDatabase(dbPath);
        var items = new List<ArchivedProjectItem>();
        using var conn = WorkspaceQueueDatabase.OpenConnection(dbPath, readOnly: true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT payload_json
            FROM archive_projects
            WHERE workspace_id = $workspace
            ORDER BY archived_at DESC, created_at DESC, archive_id ASC
            """;
        cmd.Parameters.AddWithValue("$workspace", location.WorkspaceId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var payload = ReadPayloadJson(reader.IsDBNull(0) ? "{}" : reader.GetString(0));
            var item = BuildItemFromPayload(
                payload,
                ReadString(payload, "metadata_path", "metadataPath"),
                ReadString(payload, "metadata_path", "metadataPath"));
            if (!string.IsNullOrWhiteSpace(item.MetadataPath))
                items.Add(item);
        }

        return SortItems(items);
    }

    private static void RemoveArchiveFromDatabase(string workspaceRoot, string metadataPath)
    {
        var location = WorkspaceDatabaseLocation.Resolve(workspaceRoot);
        var dbPath = location.Path;
        if (!File.Exists(dbPath)) return;
        WorkspaceQueueDatabase.EnsureDatabase(dbPath);
        using var conn = WorkspaceQueueDatabase.OpenConnection(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM archive_projects WHERE workspace_id = $workspace AND (metadata_path = $path OR archive_id = $id)";
        cmd.Parameters.AddWithValue("$workspace", location.WorkspaceId);
        cmd.Parameters.AddWithValue("$path", Path.GetFullPath(metadataPath));
        cmd.Parameters.AddWithValue("$id", location.ArchiveKey(StableArchiveId(Path.GetFullPath(metadataPath))));
        cmd.ExecuteNonQuery();
    }

    private static Dictionary<string, object?> ReadPayloadJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? JsonElementToDictionary(doc.RootElement)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, object?> ToPayload(ArchivedProjectItem item) => new(StringComparer.Ordinal)
    {
        ["project_key"] = item.ProjectKey,
        ["display_name"] = item.DisplayName,
        ["original_title"] = item.OriginalTitle,
        ["new_title"] = item.NewTitle,
        ["account_profile_id"] = item.AccountProfileId,
        ["account_profile_name"] = item.AccountProfileName,
        ["archived_at"] = item.ArchivedAt,
        ["queued_at"] = item.QueuedAt,
        ["upload_completed_at"] = item.UploadCompletedAt,
        ["metadata_path"] = item.MetadataPath,
        ["archive_source"] = item.ArchiveSource,
        ["archived_source_dir"] = item.ArchivedSourceDir,
        ["archived_workflow_dir"] = item.ArchivedWorkflowDir,
        ["source_project_dir"] = item.SourceProjectDir,
        ["workflow_project_dir"] = item.WorkflowProjectDir,
    };

    private static string StableArchiveId(ArchivedProjectItem item) =>
        StableArchiveId(FirstNonEmpty(item.MetadataPath, item.ProjectKey, item.ArchivedSourceDir, item.ArchivedWorkflowDir));

    private static string StableArchiveId(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value.Replace('\\', '/').ToLowerInvariant());
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string PathKey(string path)
    {
        try { return Path.GetFullPath(path).Replace('\\', '/').ToLowerInvariant(); }
        catch { return (path ?? "").Replace('\\', '/').ToLowerInvariant(); }
    }
}
