using PlatformPublisher.Common.Models;
using ShortDrama.Core.Interfaces;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed record KuaishouPersonalActor(string Name, string Gender, string Role);

public sealed record KuaishouPersonalProjectData(
    string SourceDirectory,
    string WorkflowDirectory,
    string Title,
    string Intro,
    string ShortTitle,
    IReadOnlyList<string> Tags,
    string HorizontalCoverPath,
    string VerticalCoverPath,
    string CommitmentPdfPath,
    IReadOnlyList<string> ProjectImagePaths,
    IReadOnlyList<string> VideoPaths,
    IReadOnlyList<KuaishouPersonalActor> Actors)
{
    public string VideoBatchIdentity { get; init; } = string.Empty;
}

public sealed class KuaishouPersonalProjectDataService
{
    private readonly IProjectScanner _projectScanner;
    private readonly KuaishouPersonalUploadStateStore _uploadStates;
    private readonly Func<int, string>? _validateUploadEpisodeCount;
    private readonly KuaishouVideoMetadataService _metadata;

    public KuaishouPersonalProjectDataService(
        IProjectScanner projectScanner,
        KuaishouPersonalUploadStateStore? uploadStates = null,
        Func<int, string>? validateUploadEpisodeCount = null,
        Func<Func<Task>, CancellationToken, Task>? runWithVideoSlot = null)
    {
        _projectScanner = projectScanner;
        _uploadStates = uploadStates ?? new KuaishouPersonalUploadStateStore();
        _validateUploadEpisodeCount = validateUploadEpisodeCount;
        _metadata = new KuaishouVideoMetadataService(runWithVideoSlot);
    }

    public async Task<KuaishouPersonalProjectData> ResolveForUploadAsync(
        PublishJob job, KuaishouPersonalConfig config, CancellationToken cancellationToken)
    {
        // Previewing a draft replacement must not rewrite the selected files.
        var (data, lease) = await OpenForUploadAsync(job, config, cancellationToken, preview: true);
        await lease.DisposeAsync();
        return data;
    }

    internal async Task<KuaishouPersonalProjectData> PrepareFormVideosAsync(
        PublishJob job, KuaishouPersonalConfig config, CancellationToken cancellationToken, IProgress<string>? progress)
    {
        var (data, lease) = await OpenForUploadAsync(job, config, cancellationToken, progress);
        await lease.DisposeAsync();
        return data;
    }

    internal async Task<(KuaishouPersonalProjectData Data, FileStream Lease)> OpenForUploadAsync(
        PublishJob job, KuaishouPersonalConfig config, CancellationToken cancellationToken,
        IProgress<string>? progress = null, bool preview = false)
    {
        var data = await ResolveAsync(job.ProjectDirectory, config, cancellationToken, readVideos: false);
        var lease = await KuaishouSettlementEpisodeVideoService.AcquireOutputLockAsync(data.WorkflowDirectory, cancellationToken);
        try
        {
            var upload = _uploadStates.Load(data.WorkflowDirectory, job.Platform);
            var bound = upload.HasBoundDedupBatch();
            var label = job.Platform.DisplayName();
            if (job.UseOriginalUploadVideos && !bound)
            {
                data = await ResolveAsync(job.ProjectDirectory, config, cancellationToken, prepareVideos: false);
                if (data.VideoPaths.Count == 0)
                    throw new InvalidOperationException("未找到可上传的原片，请重新下载或导入剧集。");
                for (var index = 0; index < data.VideoPaths.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var file = new FileInfo(data.VideoPaths[index]);
                    if (!file.Exists || file.Length == 0)
                        throw new InvalidOperationException($"第 {index + 1} 集原片缺失或为空：{file.Name}。");
                }
                progress?.Report($"{label}：本次使用原片，共 {data.VideoPaths.Count} 集。");
            }
            else
            {
                var batch = bound
                    ? KuaishouSettlementEpisodeVideoService.ReadBoundDedupBatch(data.WorkflowDirectory, job.AccountId, upload.VideoBatchIdentity)
                    : KuaishouSettlementEpisodeVideoService.ReadCurrentDedupBatch(data.WorkflowDirectory, job.AccountId);
                if (job.PreparedUploadVideos is { } expected && expected.Identity != batch?.Identity)
                    throw new InvalidOperationException("去重成片批次已变更，请确认最新成片后重新执行上传。");
                if (batch is null)
                    data = await ResolveAsync(job.ProjectDirectory, config, cancellationToken);
                else
                {
                    if (bound)
                        upload.BindVideoBatch(batch);
                    data = data with { VideoPaths = batch.Paths, VideoBatchIdentity = batch.Identity };
                    var source = bound ? "沿用草稿绑定的去重批次" : "本次使用已校验去重成片";
                    progress?.Report($"{label}：{source}，共 {batch.Paths.Count} 集。");
                }
            }
            EnsureUploadEpisodeCount(data.VideoPaths.Count);
            if (!preview && config.VideoMetadataEnabled && data.VideoPaths.Count > 0)
            {
                // Native drafts bind file names, lengths and write times before a series ID is available.
                if (upload.NativeDraft is not null || !string.IsNullOrWhiteSpace(upload.MiniSeriesId) ||
                    upload.FirstPageCompleted || upload.EpisodeInfoCompleted || upload.VideosUploaded ||
                    upload.ReviewSubmitted || upload.IsReviewResultPending || upload.CurrentStage == "state_load")
                    progress?.Report("已有快手上传记录，沿用原分集文件，跳过元数据修改。");
                else
                    await _metadata.UpdateAsync(data, job.AccountId, progress, cancellationToken);
            }
            return (data, lease);
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }

    private void EnsureUploadEpisodeCount(int count)
    {
        if (count > 0 && _validateUploadEpisodeCount?.Invoke(count) is { Length: > 0 } episodeError)
            throw new InvalidOperationException(episodeError);
    }

    public async Task<KuaishouPersonalProjectData> ResolveAsync(
        string projectDirectory,
        KuaishouPersonalConfig config,
        CancellationToken cancellationToken,
        bool prepareVideos = true,
        bool readVideos = true)
    {
        var selected = Path.GetFullPath(projectDirectory);
        var source = selected;
        var workflow = selected;
        // 源目录自己也有短剧信息.txt。不能因此把它当成 workflow，否则工程图和
        // kuaishou-auto-fill.json 里的短剧分类都会读空。
        ApplyWorkspaceMetadata(selected, ref source, ref workflow);
        if (!File.Exists(Path.Combine(selected, "短剧信息.txt")) &&
            !File.Exists(Path.Combine(workflow, "短剧信息.txt")))
        {
            var root = Directory.GetParent(selected)?.FullName
                       ?? throw new InvalidOperationException("无法确定快手个人版项目根目录。");
            var scan = await _projectScanner.ScanAsync(root, null, cancellationToken);
            var project = scan.Projects.FirstOrDefault(item =>
                string.Equals(Path.GetFullPath(item.SourceProjectDir), selected, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(item.WorkflowProjectDir) &&
                 string.Equals(Path.GetFullPath(item.WorkflowProjectDir), selected, StringComparison.OrdinalIgnoreCase)))
                          ?? throw new InvalidOperationException("扫描结果中未找到当前项目。");
            source = Path.GetFullPath(project.SourceProjectDir);
            workflow = !string.IsNullOrWhiteSpace(project.WorkflowProjectDir)
                ? Path.GetFullPath(project.WorkflowProjectDir)
                : throw new InvalidOperationException("项目尚未生成 workflow 目录，请先执行素材准备步骤。");
        }

        var info = ParseInfo(Path.Combine(workflow, "短剧信息.txt"));
        var title = First(info.GetValueOrDefault("新剧名"), info.GetValueOrDefault("剧名"), info.GetValueOrDefault("原剧名"), Path.GetFileName(workflow).TrimStart('_'));
        var intro = KuaishouPublishInfoService.PublishSynopsis(info, KuaishouPublishInfoService.SourceSynopsis(info, source));
        IReadOnlyList<string> ReadVideos(string directory) => prepareVideos
            ? KuaishouSettlementEpisodeVideoService.Prepare(directory, workflow, title)
            : KuaishouSettlementEpisodeVideoService.ReadSource(directory, workflow);
        var videos = readVideos ? ReadVideos(source) : [];
        if (readVideos && videos.Count == 0)
        {
            var preparedSource = ReadPreparedSourceDirectory(workflow);
            if (!string.IsNullOrWhiteSpace(preparedSource))
                videos = ReadVideos(preparedSource);
        }
        var horizontalCover = FindFirst(workflow, "快手横屏封面.*", "横屏封面.*", "海报图片.*");
        var verticalCover = FindFirst(workflow, "快手竖屏海报.*", "竖屏封面.*", "海报图片.*");
        var projectImages = Directory.EnumerateFiles(workflow, "工程图_*.png", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
        var commitment = ResolveCommitmentPdf(workflow, config);
        return new KuaishouPersonalProjectData(
            source,
            workflow,
            title.Length > 30 ? title[..30] : title,
            intro,
            First(info.GetValueOrDefault("短标题"), title),
            Split(info.GetValueOrDefault("标签")).Take(5).ToArray(),
            horizontalCover,
            verticalCover,
            commitment,
            projectImages,
            videos,
            KuaishouPersonalFormResolver.ResolveActors(config.ActorInfoJson));
    }

    private static void ApplyWorkspaceMetadata(string selected, ref string source, ref string workflow)
    {
        var metadataPath = Path.Combine(selected, "shortdrama-project.json");
        if (!File.Exists(metadataPath)) return;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metadataPath));
            var root = document.RootElement;
            var metaSource = ReadJsonString(root, "sourceProjectDir");
            var metaWorkflow = ReadJsonString(root, "workflowProjectDir");
            if (string.IsNullOrWhiteSpace(metaWorkflow))
            {
                var name = ReadJsonString(root, "workflowDirName");
                var workspace = Directory.GetParent(selected)?.FullName;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(workspace))
                {
                    var named = Path.Combine(workspace, "workflow", name);
                    if (Directory.Exists(named)) metaWorkflow = named;
                }
            }

            if (!string.IsNullOrWhiteSpace(metaSource) && Directory.Exists(metaSource))
                source = Path.GetFullPath(metaSource);
            if (!string.IsNullOrWhiteSpace(metaWorkflow) && Directory.Exists(metaWorkflow))
                workflow = Path.GetFullPath(metaWorkflow);
        }
        catch (System.Text.Json.JsonException)
        {
        }
    }

    private static string ReadJsonString(System.Text.Json.JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static string ReadPreparedSourceDirectory(string workflowDirectory)
    {
        var path = Path.Combine(workflowDirectory, ".kuaishou-personal-prepare-state.json");
        if (!File.Exists(path)) return string.Empty;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("source_project_dir", out var source)) return string.Empty;
            var value = source.GetString()?.Trim() ?? string.Empty;
            return Directory.Exists(value) ? value : string.Empty;
        }
        catch (System.Text.Json.JsonException)
        {
            return string.Empty;
        }
    }

    internal static Dictionary<string, string> ParseInfo(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;
        foreach (var line in File.ReadLines(path))
        {
            var index = line.IndexOfAny([':', '：']);
            if (index > 0) result[line[..index].Trim()] = line[(index + 1)..].Trim();
        }
        return result;
    }

    public static string ResolveCommitmentPdf(string workflow, KuaishouPersonalConfig config)
    {
        var existing = Directory.Exists(workflow) ? FindFirst(workflow, "*承诺函*.pdf") : "";
        return string.IsNullOrWhiteSpace(existing) ? config.CommitmentPdfPath : existing;
    }

    private static string FindFirst(string directory, params string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            var path = Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (path is not null) return path;
        }
        return string.Empty;
    }

    private static IEnumerable<string> Split(string? value) =>
        (value ?? string.Empty).Split([' ', ',', '，', '、', ';', '；', '|', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IReadOnlyList<KuaishouPersonalActor> ParseActors(string? value)
    {
        var actors = new List<KuaishouPersonalActor>();
        foreach (var item in (value ?? string.Empty).Split([';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = item.Split([':', '：'], StringSplitOptions.TrimEntries);
            if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) continue;
            actors.Add(new KuaishouPersonalActor(parts[0], parts.ElementAtOrDefault(1) ?? "男", parts.ElementAtOrDefault(2) ?? "演员"));
        }
        return actors;
    }

    private static string First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
}
