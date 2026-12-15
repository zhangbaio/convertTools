namespace PlatformPublisher.Iqiyi.Publishing;

public sealed partial class IqiyiQueue
{
    private static readonly IqiyiStep[] OrderedSteps =
        [IqiyiStep.Precheck, IqiyiStep.AiText, IqiyiStep.AiPoster, IqiyiStep.Form, IqiyiStep.Package];

    public async Task RunAsync(IReadOnlySet<Guid> ids, IqiyiStep requested, bool force, string? fallbackDirectory,
        IProgress<string>? progress, Action<IqiyiQueueItem>? itemChanged, CancellationToken cancellationToken)
    {
        var steps = OrderedSteps.Where(step => (requested & step) != 0).ToArray();
        if (steps.Length == 0)
            throw new InvalidOperationException("请至少勾选一个执行步骤。");
        using var lease = store.TryAcquireQueue()
            ?? throw new InvalidOperationException("另一个爱奇艺工作区正在执行队列。");
        RecoverInterrupted();
        foreach (var item in store.LoadQueue().Where(item => ids.Contains(item.Id)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RunItemAsync(item.Id, steps, force, fallbackDirectory, progress, itemChanged, cancellationToken);
        }
    }

    private async Task RunItemAsync(Guid id, IReadOnlyList<IqiyiStep> steps, bool force, string? fallbackDirectory,
        IProgress<string>? progress, Action<IqiyiQueueItem>? notify, CancellationToken ct)
    {
        var started = store.TryUpdateTask(id, current => current with
        {
            Status = IqiyiQueueStatus.Preparing,
            Steps = current.StepResults,
            PreparedForm = current.PreparedForm ?? (current.Receipt is not null ? new(current.Fields, current.Materials) : null),
            RunningStep = null
        });
        if (started is null)
            return;
        var item = started;
        var activeStep = steps[0];
        try
        {
            RequireActiveAccount(item.AccountId);
            foreach (var step in steps)
            {
                ct.ThrowIfCancellationRequested();
                activeStep = step;
                if (!force && HasReusableResult(item, step))
                    continue;

                var label = StepName(step);
                var priorPoster = item.AiPoster;
                Save(current =>
                {
                    var reset = ResetFrom(current, step);
                    if (current.Receipt is not null || (step != IqiyiStep.Package && current.OutputDirectory is not null)
                        || step is IqiyiStep.AiText or IqiyiStep.AiPoster)
                        reset = reset with { PackageId = Guid.NewGuid() };
                    return reset with
                    {
                        Status = step == IqiyiStep.Precheck ? IqiyiQueueStatus.Checking
                            : step == IqiyiStep.Package ? IqiyiQueueStatus.Exporting : IqiyiQueueStatus.Preparing,
                        RunningStep = step,
                        Message = $"正在{label}",
                        Steps = reset.StepResults.Set(step, new(IqiyiStepStatus.Running))
                    };
                });
                progress?.Report($"「{item.Fields.Title}」正在{label}…");
                switch (step)
                {
                    case IqiyiStep.Precheck:
                        var report = await importer.ImportAsync(item.ProjectDirectory, item.VideoDirectory, progress, ct);
                        var errors = report.Errors.Concat(
                            IqiyiPackageExporter.ValidateMaterials(item.Materials, item.Fields.DramaType)).ToArray();
                        Save(current => current with { Report = report with { Errors = errors }, EpisodeCount = report.EpisodeCount });
                        if (errors.Length != 0)
                            throw new InvalidOperationException(string.Join("；", errors));
                        break;
                    case IqiyiStep.Form:
                        RequireReview();
                        RequirePrecheck();
                        var form = IqiyiPackageExporter.PrepareForm(item.Fields, item.Materials);
                        Save(current => current with { PreparedForm = form });
                        break;
                    case IqiyiStep.Package:
                        RequireReview();
                        var project = RequirePrecheck();
                        if (item.StepResults.Form.Status != IqiyiStepStatus.Done || item.PreparedForm is not { } prepared)
                            throw new InvalidOperationException("缺少已生成的发布表单，请勾选「生成表单」。");
                        var output = ResolveOutput(item, fallbackDirectory);
                        Save(current => current with { OutputDirectory = output });
                        var receipt = IqiyiPackageExporter.FindCompletedPackage(item) ??
                            await exporter.ExportAsync(project, prepared.Fields, prepared.Materials, output, progress, ct, item.PackageId);
                        Save(current => CompletePackage(current, receipt));
                        continue;
                    case IqiyiStep.AiText:
                        var textWorker = RequireAi();
                        var text = await textWorker.GenerateTextAsync(item, ReadAiSnapshot(), ct);
                        Save(current => current with { AiText = text });
                        break;
                    case IqiyiStep.AiPoster:
                        if (item.AiText?.Review == IqiyiReviewStatus.Pending)
                            throw new InvalidOperationException("请先打开单剧表单确认 AI 文本，再生成海报。");
                        var posterWorker = RequireAi();
                        var posters = await posterWorker.GeneratePostersAsync(item with { AiPoster = priorPoster },
                            ReadAiSnapshot(), store.AiOutputRoot(item), progress, ct);
                        Save(current => current with { AiPoster = posters });
                        break;
                }
                Save(current => current with
                {
                    Steps = current.StepResults.Set(step, new(IqiyiStepStatus.Done)),
                    RunningStep = null
                });
            }
            Save(current => current with
            {
                RunningStep = null,
                Status = current.Receipt is not null ? IqiyiQueueStatus.Ready :
                    current.HasAiReview ? IqiyiQueueStatus.NeedsAttention : IqiyiQueueStatus.Pending,
                Message = current.Receipt is not null ? "资料包已生成，待后台上传" :
                    current.HasAiReview ? "请打开单剧表单确认 AI 结果" : "所选步骤已完成"
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Save(current => Stop(current, current.RunningStep, "已停止，可继续执行"));
            throw;
        }
        catch (Exception ex)
        {
            Save(current => current with
            {
                Status = IqiyiQueueStatus.NeedsAttention, RunningStep = null, Message = ex.Message,
                Steps = current.StepResults.Set(activeStep, new(IqiyiStepStatus.Attention, ex.Message))
            });
        }

        IqiyiSeriesProject RequirePrecheck()
        {
            if (item.StepResults.Precheck.Status == IqiyiStepStatus.Done && item.Report is { } report &&
                IqiyiProjectImporter.IsCurrent(report, item.VideoDirectory))
                return report;
            if (item.StepResults.Precheck.Status == IqiyiStepStatus.Done)
                Save(current => ResetFrom(current, IqiyiStep.Precheck) with { PackageId = Guid.NewGuid() });
            throw new InvalidOperationException("分集预检结果缺失或素材已变化，请勾选「分集预检」。");
        }

        void RequireReview()
        {
            if (item.HasAiReview)
                throw new InvalidOperationException("存在待确认的 AI 文本或海报，请先在单剧表单中应用或弃用。");
        }

        IIqiyiAiGenerator RequireAi() => ai ?? throw new InvalidOperationException("此工作区未配置 AI 生成服务。");

        IqiyiAiSnapshot ReadAiSnapshot()
        {
            if (item.Ai is null)
                Save(current => current with { Ai = CaptureAi(current.Preset?.Ai) });
            return item.Ai!;
        }

        void Save(Func<IqiyiQueueItem, IqiyiQueueItem> update)
        {
            item = store.UpdateTask(id, update);
            notify?.Invoke(item);
        }
    }

    private void RecoverInterrupted()
    {
        foreach (var item in store.LoadQueue().Where(item => item.IsRunning))
        {
            store.UpdateTask(item.Id, current =>
            {
                if (IqiyiPackageExporter.FindCompletedPackage(current) is { } receipt)
                    return CompletePackage(current, receipt) with
                    {
                        Status = IqiyiQueueStatus.Ready, Message = "已恢复资料包，待后台上传"
                    };
                var running = current.RunningStep ?? (current.Status switch
                {
                    IqiyiQueueStatus.Checking when current.Steps is null => IqiyiStep.Precheck,
                    IqiyiQueueStatus.Exporting when current.Steps is null => IqiyiStep.Package,
                    _ => (IqiyiStep?)null
                });
                return Stop(current, running, "上次执行中断，可继续执行");
            });
        }
    }

    private static bool HasReusableResult(IqiyiQueueItem item, IqiyiStep step) =>
        item.StepResults.Get(step).Status == IqiyiStepStatus.Done && (step switch
        {
            IqiyiStep.Precheck => item.Report is { } report && IqiyiProjectImporter.IsCurrent(report, item.VideoDirectory),
            IqiyiStep.Form => item.PreparedForm is not null && item.Report is { } report &&
                IqiyiProjectImporter.IsCurrent(report, item.VideoDirectory),
            IqiyiStep.Package => item.Receipt is not null && IqiyiPackageExporter.FindCompletedPackage(item) is not null,
            IqiyiStep.AiText => item.AiText is not null,
            IqiyiStep.AiPoster => item.AiPoster is { } poster && poster.Title == item.Fields.Title &&
                File.Exists(poster.Portrait) && File.Exists(poster.Landscape),
            _ => false
        });

    private static IqiyiQueueItem ResetFrom(IqiyiQueueItem item, IqiyiStep first)
    {
        var steps = item.StepResults;
        var invalidated = first switch
        {
            IqiyiStep.Precheck => IqiyiStep.All,
            IqiyiStep.AiText => IqiyiStep.AiText | IqiyiStep.AiPoster | IqiyiStep.Form | IqiyiStep.Package,
            IqiyiStep.AiPoster => IqiyiStep.AiPoster | IqiyiStep.Form | IqiyiStep.Package,
            IqiyiStep.Form => IqiyiStep.Form | IqiyiStep.Package,
            _ => IqiyiStep.Package
        };
        foreach (var step in OrderedSteps.Where(step => (invalidated & step) != 0))
            steps = steps.Set(step, new());
        return item with
        {
            Steps = steps, Receipt = null,
            Report = first == IqiyiStep.Precheck ? null : item.Report,
            PreparedForm = first == IqiyiStep.Package ? item.PreparedForm : null,
            AiText = invalidated.HasFlag(IqiyiStep.AiText) ? null : item.AiText,
            AiPoster = invalidated.HasFlag(IqiyiStep.AiPoster) ? null : item.AiPoster,
            Materials = invalidated.HasFlag(IqiyiStep.AiPoster) ? RestoreSourcePoster(item.Materials, item.AiPoster) : item.Materials
        };
    }

    private static IqiyiQueueItem Stop(IqiyiQueueItem item, IqiyiStep? step, string message) => item with
    {
        Status = IqiyiQueueStatus.Stopped, RunningStep = null, Message = message,
        Steps = step is { } active ? item.StepResults.Set(active, new(IqiyiStepStatus.Stopped, message)) : item.StepResults
    };

    private static IqiyiQueueItem CompletePackage(IqiyiQueueItem item, IqiyiPackageReceipt receipt)
    {
        // Legacy exports committed the package without separate step records.
        var steps = item.Steps is null
            ? new IqiyiTaskSteps(new(IqiyiStepStatus.Done), new(IqiyiStepStatus.Done), new(IqiyiStepStatus.Done))
            : item.StepResults.Set(IqiyiStep.Package, new(IqiyiStepStatus.Done));
        return item with
        {
            RunningStep = null, Receipt = receipt with { AccountId = item.AccountId }, Steps = steps,
            PreparedForm = item.PreparedForm ?? new(item.Fields, item.Materials)
        };
    }

    private static string ResolveOutput(IqiyiQueueItem item, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(item.OutputDirectory))
            return item.OutputDirectory;
        var root = string.IsNullOrWhiteSpace(item.ConfiguredOutputRoot) ? fallback : item.ConfiguredOutputRoot;
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("请配置存在的资料包输出目录。");
        var output = Path.GetFullPath(root);
        return item.AccountId is { } id
            ? Directory.CreateDirectory(Path.Combine(output, $"账号-{id:N}")).FullName
            : output;
    }

    private static string StepName(IqiyiStep step) => step switch
    {
        IqiyiStep.Precheck => "分集预检",
        IqiyiStep.Form => "生成表单",
        IqiyiStep.Package => "导出资料包",
        IqiyiStep.AiText => "生成 AI 文本",
        IqiyiStep.AiPoster => "生成 AI 海报",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };
}
