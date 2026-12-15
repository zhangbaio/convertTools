using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record KuaishouQueueWork(string Directory, PublishJob? Job, PublishJobRowViewModel? Row);

    private sealed record KuaishouManualRun(
        KuaishouLiveProjectQueue<KuaishouQueueWork> Queue,
        KuaishouPipelineRequest Request,
        KuaishouPersonalConfig Config,
        CancellationToken CancellationToken);

    private readonly Dictionary<string, KuaishouManualRun> _kuaishouManualRuns = new(StringComparer.OrdinalIgnoreCase);

    private async Task<string> AppendImportedKuaishouProjectsAsync(
        string accountId, string accountName, PublishPlatform platform, List<PublishJob> jobs)
    {
        var label = $"账号「{accountName}」";
        if (jobs.Count == 0)
            return $"{label}没有新增任务，已跳过已有项目。";

        var waiting = $"{label}已加入任务列表 {jobs.Count} 部，等待下次执行。";
        var key = KuaishouRunKey(accountId, platform);
        KuaishouManualRun? run;
        lock (_kuaishouRunGate)
            _kuaishouManualRuns.TryGetValue(key, out run);

        if (IsKuaishouDailyUploadLimited(accountId))
            return $"{label}已入队 {jobs.Count} 部，等待额度恢复。";
        if (run is null || run.CancellationToken.IsCancellationRequested)
            return waiting;

        var directories = jobs.Select(job => job.ProjectDirectory).ToArray();
        IReadOnlyList<string> issues;
        try
        {
            issues = await Task.Run(() => CheckKuaishouQueueConfiguration(
                run.Request, run.Config, directories, jobs.ToArray(), run.CancellationToken), run.CancellationToken);
        }
        catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
        {
            return waiting;
        }
        catch (Exception ex)
        {
            issues = [ex.Message];
        }

        if (issues.Count > 0)
            return $"{waiting}\n需检查：{string.Join("；", issues.Distinct())}";
        if (IsKuaishouDailyUploadLimited(accountId))
            return $"{label}已入队 {jobs.Count} 部，等待额度恢复。";

        var work = jobs.Select(job => new KuaishouQueueWork(
            Path.GetFullPath(job.ProjectDirectory), job, RowForJob(job))).ToArray();
        var accepted = run.Queue.TryAppend(work);
        if (accepted.Count == 0)
            return waiting;

        StoreKuaishouLogProjects(accepted.Select(item => item.Directory).ToArray(), key, "waiting", replace: false);
        var appended = $"{label}已追加 {accepted.Count} 部到本轮队尾。";
        return accepted.Count == jobs.Count
            ? appended
            : $"{appended} 其余 {jobs.Count - accepted.Count} 部已保存在任务列表。";
    }
}
