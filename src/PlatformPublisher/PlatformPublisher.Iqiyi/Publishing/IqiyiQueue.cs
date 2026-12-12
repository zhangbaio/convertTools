namespace PlatformPublisher.Iqiyi.Publishing;

public sealed partial class IqiyiQueue
{
    private readonly IqiyiProjectImporter importer;
    private readonly IqiyiPackageExporter exporter;
    private readonly IqiyiWorkspaceStore store;
    private readonly IIqiyiAiGenerator? ai;

    public IqiyiQueue(IqiyiProjectImporter importer, IqiyiPackageExporter exporter, IqiyiWorkspaceStore store,
        IIqiyiAiGenerator? ai = null)
    {
        this.importer = importer;
        this.exporter = exporter;
        this.store = store;
        this.ai = ai;
    }

    public IReadOnlyList<IqiyiQueueItem> Load()
    {
        var items = store.LoadQueue();
        if (items.Any(item => item.IsRunning))
        {
            using var lease = store.TryAcquireQueue();
            if (lease is not null)
            {
                RecoverInterrupted();
                items = store.LoadQueue();
            }
        }
        return items;
    }

    public async Task<IqiyiQueueImportResult> AddAsync(IEnumerable<string> directories, IqiyiSeriesPreset? preset,
        IProgress<string>? progress, CancellationToken cancellationToken, Guid? accountId = null)
    {
        var account = RequireActiveAccount(accountId);
        preset ??= LoadDefaultPreset(accountId);
        EnsurePresetScope(preset, accountId);
        var snapshot = CaptureAi(preset?.Ai);
        var candidates = new List<IqiyiQueueItem>();
        var errors = new List<string>();
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                progress?.Report($"正在读取项目 {Path.GetFileName(Path.TrimEndingDirectorySeparator(directory))}…");
                var project = await importer.ImportAsync(directory, null, null, cancellationToken, probeVideos: false);
                var rights = preset?.Rights ?? new IqiyiRights();
                if (string.IsNullOrWhiteSpace(rights.Producer))
                    rights = rights with { Producer = project.Producer };
                var fields = new IqiyiSeriesFields(project.Title, project.Synopsis, project.Recommendation,
                    preset?.DramaType ?? IqiyiDramaType.ShortDrama, "", project.Tags, rights);
                var materials = ResolveMaterials(preset, project.Directory);
                if (materials.PortraitPoster.Length == 0)
                    materials = materials with { PortraitPoster = project.PosterPath };
                candidates.Add(new(Guid.NewGuid(), project.Directory, null,
                    string.IsNullOrWhiteSpace(project.OriginalTitle) ? project.Title : project.OriginalTitle,
                    project.EpisodeCount, fields, materials, preset, Guid.NewGuid(), DateTimeOffset.Now,
                    AccountId: accountId, AccountOutputRoot: account?.OutputRoot, Ai: snapshot));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                errors.Add($"{directory} · {ex.Message}");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        RequireActiveAccount(accountId);
        var added = candidates.Count == 0 ? 0 : store.AddTasks(candidates);
        return new(added, candidates.Count - added, errors);
    }

    public void Remove(IReadOnlySet<Guid> ids) => store.RemoveTasks(ids);

    public void Reassign(IReadOnlySet<Guid> ids, Guid? accountId)
    {
        var account = RequireActiveAccount(accountId);
        var preset = LoadDefaultPreset(accountId);
        var snapshot = CaptureAi(preset?.Ai);
        store.UpdateTasks(ids, item =>
        {
            EnsureEditable(item);
            if (item.AccountId == accountId)
                return item;
            var moved = ClearAiForPlan(Invalidate(item, IqiyiStep.Package, "账号已调整，等待导出资料包"), snapshot) with
            {
                AccountId = accountId,
                AccountOutputRoot = account?.OutputRoot,
                Preset = null
            };
            if (item.AccountId is null && preset is null)
                return moved;

            var oldDefaults = ResolveMaterials(item.Preset, item.ProjectDirectory);
            var defaults = ResolveMaterials(preset, item.ProjectDirectory);
            return Invalidate(moved, IqiyiStep.Precheck, "账号已调整，请核对发布表单") with
            {
                Preset = preset,
                Fields = moved.Fields with
                {
                    DramaType = preset?.DramaType ?? moved.Fields.DramaType,
                    Rights = preset?.Rights ?? new()
                },
                Materials = moved.Materials with
                {
                    PortraitPoster = ReplaceDefault(defaults.PortraitPoster, moved.Materials.PortraitPoster, oldDefaults.PortraitPoster),
                    LandscapePoster = ReplaceDefault(defaults.LandscapePoster, moved.Materials.LandscapePoster, oldDefaults.LandscapePoster),
                    ProjectImage = ReplaceDefault(defaults.ProjectImage, moved.Materials.ProjectImage, oldDefaults.ProjectImage),
                    Trailer = ReplaceDefault(defaults.Trailer, moved.Materials.Trailer, oldDefaults.Trailer),
                    StampImage = defaults.StampImage,
                    CopyrightDocument = defaults.CopyrightDocument
                }
            };
        });

        static string ReplaceDefault(string value, string existing, string previous) =>
            value.Length > 0 || existing == previous ? value : existing;
    }

    private IqiyiSeriesPreset? LoadDefaultPreset(Guid? accountId) => store.LoadDefaultPresetId(accountId) is { } id
        ? store.LoadPresets().FirstOrDefault(item => item.Id == id && item.AccountId == accountId)
        : null;

    public void SaveForm(IqiyiQueueItem original, IqiyiSeriesFields fields, IqiyiMaterials materials,
        string? videoDirectory, IqiyiReviewStatus? textReview = null, IqiyiReviewStatus? posterReview = null)
    {
        var folder = string.IsNullOrWhiteSpace(videoDirectory) ? null : Path.GetFullPath(videoDirectory.Trim());
        store.UpdateTask(original.Id, item =>
        {
            EnsureEditable(item);
            if (item.PackageId != original.PackageId)
                throw new InvalidOperationException("任务表单已在其他窗口更新，请刷新后重新编辑。");
            if (fields == item.Fields && materials == item.Materials && folder == item.VideoDirectory &&
                textReview is null && posterReview is null)
                return item;
            if (posterReview == IqiyiReviewStatus.Applied && item.AiPoster is { } selectedPoster &&
                !string.Equals(selectedPoster.Title, fields.Title, StringComparison.Ordinal))
                throw new InvalidOperationException("发布剧名已变化，请重新生成海报或弃用当前 AI 海报。");
            var text = item.AiText is { } draftText && textReview is { } textChoice
                ? draftText with { Review = textChoice } : item.AiText;
            var poster = item.AiPoster is { } draftPoster && posterReview is { } posterChoice
                ? draftPoster with { Review = posterChoice } : item.AiPoster;
            var steps = item.StepResults;
            if (poster is not null && !string.Equals(poster.Title, fields.Title, StringComparison.Ordinal) &&
                !string.Equals(item.Fields.Title, fields.Title, StringComparison.Ordinal))
            {
                materials = RestoreSourcePoster(materials, poster);
                poster = null;
                steps = steps.Set(IqiyiStep.AiPoster, new());
            }
            var precheckAffected = folder != item.VideoDirectory || materials != item.Materials ||
                fields.DramaType != item.Fields.DramaType;
            return Invalidate(item with { Steps = steps }, precheckAffected ? IqiyiStep.Precheck : IqiyiStep.Form,
                "表单已更新，等待执行") with
            {
                Fields = fields,
                Materials = materials,
                VideoDirectory = folder,
                AiText = text,
                AiPoster = poster
            };
        });
    }

    public void ApplyPreset(IReadOnlySet<Guid> ids, IqiyiSeriesPreset preset)
    {
        var account = RequireActiveAccount(preset.AccountId);
        var snapshot = CaptureAi(preset.Ai);
        store.UpdateTasks(ids, item => ApplyPresetToItem(item, preset, account, snapshot));
    }

    private static IqiyiQueueItem ApplyPresetToItem(IqiyiQueueItem item, IqiyiSeriesPreset preset, IqiyiAccount? account,
        IqiyiAiSnapshot snapshot)
    {
        EnsureEditable(item);
        EnsurePresetScope(preset, item.AccountId);
        var oldMaterials = ResolveMaterials(item.Preset, item.ProjectDirectory);
        var defaults = ResolveMaterials(preset, item.ProjectDirectory);
        var materials = new IqiyiMaterials(
            Replace(item.Materials.PortraitPoster, oldMaterials.PortraitPoster, defaults.PortraitPoster),
            Replace(item.Materials.LandscapePoster, oldMaterials.LandscapePoster, defaults.LandscapePoster),
            Replace(item.Materials.StampImage, oldMaterials.StampImage, defaults.StampImage),
            Replace(item.Materials.CopyrightDocument, oldMaterials.CopyrightDocument, defaults.CopyrightDocument),
            Replace(item.Materials.ProjectImage, oldMaterials.ProjectImage, defaults.ProjectImage),
            Replace(item.Materials.Trailer, oldMaterials.Trailer, defaults.Trailer));
        return ClearAiForPlan(Invalidate(item, IqiyiStep.Precheck, "方案已更新，等待执行") with
        {
            Preset = preset,
            AccountOutputRoot = account?.OutputRoot,
            Materials = materials,
            Fields = item.Fields with { DramaType = preset.DramaType, Rights = preset.Rights }
        }, snapshot);

        static string Replace(string current, string previous, string next) =>
            current.Length == 0 || current == previous ? next : current;
    }

    private IqiyiAiSnapshot CaptureAi(IqiyiAiOptions? options) => ai?.Capture(options) ?? IqiyiAiSnapshot.Create(options);

    private static IqiyiQueueItem ClearAiForPlan(IqiyiQueueItem item, IqiyiAiSnapshot snapshot) => item with
    {
        Ai = snapshot, AiText = null, AiPoster = null,
        Steps = item.StepResults.Set(IqiyiStep.AiText, new()).Set(IqiyiStep.AiPoster, new()),
        Materials = RestoreSourcePoster(item.Materials, item.AiPoster)
    };

    private static IqiyiMaterials RestoreSourcePoster(IqiyiMaterials materials, IqiyiAiPosterDraft? poster) =>
        poster is null ? materials : materials with
        {
            PortraitPoster = materials.PortraitPoster == poster.Portrait ? poster.SourcePoster : materials.PortraitPoster,
            LandscapePoster = materials.LandscapePoster == poster.Landscape ? "" : materials.LandscapePoster
        };

    private static IqiyiQueueItem Invalidate(IqiyiQueueItem item, IqiyiStep first, string message) => ResetFrom(item, first) with
    {
        Status = IqiyiQueueStatus.Pending, Message = message, PackageId = Guid.NewGuid(), OutputDirectory = null
    };

    private IqiyiAccount? RequireActiveAccount(Guid? id) => id is null ? null :
        store.LoadAccounts().FirstOrDefault(account => account.Id == id && account.IsEnabled)
        ?? throw new InvalidOperationException("任务账号已停用或不存在，请启用后重试或调整账号。");

    private static void EnsurePresetScope(IqiyiSeriesPreset? preset, Guid? accountId)
    {
        if (preset is not null && preset.AccountId != accountId)
            throw new InvalidOperationException("发布方案和任务需属于同一账号。");
    }

    private static void EnsureEditable(IqiyiQueueItem item)
    {
        if (item.IsRunning)
            throw new InvalidOperationException("任务正在执行，请先停止。");
    }

    private static IqiyiMaterials ResolveMaterials(IqiyiSeriesPreset? preset, string projectDirectory)
    {
        var source = preset?.Materials ?? new IqiyiMaterials();
        string Resolve(string? value) => string.IsNullOrWhiteSpace(value) ? "" : Path.GetFullPath(value.Trim(), projectDirectory);
        return new(Resolve(source.PortraitPoster), Resolve(source.LandscapePoster),
            Resolve(string.IsNullOrWhiteSpace(source.StampImage) ? preset?.StampImage : source.StampImage),
            Resolve(source.CopyrightDocument), Resolve(source.ProjectImage), Resolve(source.Trailer));
    }
}
