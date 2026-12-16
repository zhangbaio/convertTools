using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private KuaishouReleaseDispatcher? _releaseDispatcher;

    internal KuaishouReleaseDispatcher UseKuaishouReleaseDispatcher(IJsonSettingStore store) =>
        _releaseDispatcher ??= new(this, store);

    internal ClientSettings CaptureReleaseSourceSettings(string source)
    {
        var settings = _dramaSettings.LoadClientSettings().Clone();
        settings.DramaSourceChain = source;
        return settings;
    }

    internal IReadOnlyList<KuaishouReleaseAccount> ReleaseAccounts(bool runAfterImport)
    {
        var accounts = new List<KuaishouReleaseAccount>();
        foreach (var account in _globalAccounts)
        {
            if (account.KuaishouRemovedFromWorkspace ||
                !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform))
                continue;

            var workspace = KuaishouAccountDirectories.WorkRoot(account, platform);
            var configJob = new PublishJob
            {
                AccountId = account.Id,
                Platform = platform,
                ConfigPath = ResolveGlobalConfigPath(account, platform)
            };
            if (!Directory.Exists(workspace))
            {
                try
                {
                    var legacyWorkspace = KuaishouPersonalConfig.ReadPortableConfigSource(configJob).LastWorkspace;
                    if (Directory.Exists(legacyWorkspace))
                        workspace = legacyWorkspace;
                }
                catch (Exception)
                {
                    // The missing-workspace message also covers unavailable legacy configuration.
                }
            }
            var issue = ReleaseAccountIssue(account.Id, platform, workspace);
            if (issue.Length == 0 && runAfterImport)
            {
                try
                {
                    var path = KuaishouPersonalConfig.ReadAuthStatePath(configJob);
                    if (!File.Exists(path) || KsSettleLogins.Read(account.Id, KsSettleEdition(platform), path) == KuaishouDispatchLoginState.Expired)
                        issue = "请先扫码登录";
                }
                catch (Exception ex)
                {
                    issue = $"登录配置读取失败：{ex.Message}";
                }
            }
            accounts.Add(new(account.Id, account.Name, platform, workspace, issue,
                GetKuaishouTodayUploadCount(platform, account.Id)));
        }
        return accounts;
    }

    private string ReleaseAccountIssue(string accountId, PublishPlatform platform, string workspace)
    {
        if (_shuttingDown || !ClientFeaturePermissions.Allows("kuaishou")) return "快手工作区不可用";
        if (!Directory.Exists(workspace)) return "请先设置上传工作目录";
        if (IsKuaishouDailyUploadLimited(accountId)) return "已达今日上传上限";
        if (IsKuaishouPublishRunning(accountId, PublishPlatform.KuaishouPersonalRevenue) ||
            IsKuaishouPublishRunning(accountId, PublishPlatform.KuaishouEnterpriseRevenue))
            return "正在执行队列";
        var key = KuaishouRunKey(accountId, platform);
        lock (_ksSettleLaneGate)
            if (_ksSettleLanes.ContainsKey(key)) return "正在执行派单";
        if (string.Equals(key, _ksSettleDeletionKey, StringComparison.OrdinalIgnoreCase)) return "正在删除项目";
        return "";
    }

    internal HashSet<string> ReleaseQueuedTitles() => _jobs.Where(job => job.Kind == PublishJobKind.Series &&
            job.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
        .SelectMany(job => new[] { job.ProjectName?.Trim(), job.DramaTitle?.Trim() })
        .OfType<string>().Where(title => title.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal IEnumerable<(string Title, DateTimeOffset Added)> RecentReleaseTitles(DateTime since)
    {
        foreach (var job in _jobs.Where(job => job.Kind == PublishJobKind.Series && job.CreatedAt.LocalDateTime >= since &&
                     job.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue))
        {
            yield return (job.ProjectName.Trim(), job.CreatedAt);
            yield return (job.DramaTitle.Trim(), job.CreatedAt);
        }
        foreach (var row in _kuaishouArchivedRows)
        {
            if (row.ArchivedAt is not { } archived || archived.LocalDateTime < since) continue;
            yield return (row.OriginalTitle.Trim(), archived);
            yield return (row.NewTitle.Trim(), archived);
        }
    }

    internal async Task<PublishJob> AddReleaseProjectAsync(KuaishouReleaseAssignment item)
    {
        var platform = (PublishPlatform)item.Platform;
        var account = _globalAccounts.FirstOrDefault(value => value.Id == item.AccountId);
        if (account is null || !KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var edition) ||
            edition != platform)
            throw new InvalidOperationException("账号或分账版本已变更，请检查分发配置。");

        var existing = ReleaseJob(item);
        if (existing is not null) return existing;

        List<PublishJob> added = [];
        await AddImportedProjectJobsAsync([item.Project], account.Id, account.Name, account.ProfileDir, platform,
            ResolveGlobalConfigPath(account, platform), batchJobs: added, checkNewJobs: true);
        return added.FirstOrDefault() ?? throw new InvalidOperationException("项目未加入快手队列。");
    }

    private PublishJob? ReleaseJob(KuaishouReleaseAssignment item) => _jobs.FirstOrDefault(job =>
        job.Platform == (PublishPlatform)item.Platform && job.AccountId == item.AccountId &&
        (item.JobId.Length > 0 ? job.Id == item.JobId :
            string.Equals(job.ProjectDirectory, item.Project, StringComparison.OrdinalIgnoreCase)));

    internal (KuaishouReleaseResult Result, string Detail) ReadReleaseResult(KuaishouReleaseAssignment item)
    {
        var job = ReleaseJob(item);
        if (job is null) return (KuaishouReleaseResult.Finished, "项目已从队列移除");
        var upload = job.StepStates.GetValueOrDefault("weixin-upload");
        if (upload?.Status == PublishJobStepStatus.Succeeded)
            return (KuaishouReleaseResult.Uploaded, "上传成功");
        if (IsKuaishouPublishRunning(job.AccountId, job.Platform))
            return (KuaishouReleaseResult.Pending, "");
        if (upload?.Status == PublishJobStepStatus.Failed)
        {
            var error = new InvalidOperationException(upload.Message);
            if (KuaishouDailyUploadLimit.Is(error) || IsKuaishouLoginFailure(error) ||
                upload.Message.Contains("会话的账号与发布配置不符", StringComparison.Ordinal))
                return (KuaishouReleaseResult.Pending, upload.Message);
            return (KuaishouReleaseResult.UploadFailed, upload.Message);
        }
        if (job.Status == PublishJobStatus.Failed)
            return (KuaishouReleaseResult.Failed, job.StatusMessage);
        if (job.Status == PublishJobStatus.Succeeded)
            return (KuaishouReleaseResult.Finished, job.StatusMessage);
        return (KuaishouReleaseResult.Pending, job.StatusMessage);
    }

    internal async Task<(bool Started, string Detail)> RunReleaseProjectsAsync(IReadOnlyList<KuaishouReleaseAssignment> items,
        Action markStarted)
    {
        var item = items[0];
        var jobs = items.Select(ReleaseJob).OfType<PublishJob>().ToArray();
        if (jobs.Length != items.Count)
            return (false, "自动分发项目已移除");
        var job = jobs[0];
        var issue = ReleaseAccountIssue(job.AccountId, job.Platform, item.Workspace);
        if (issue.Length > 0) return (false, issue);
        var key = KuaishouRunKey(job.AccountId, job.Platform);
        using var cancellation = new CancellationTokenSource();
        lock (_kuaishouRunGate)
        {
            if (_shuttingDown || !_kuaishouAccountRuns.TryAdd(key, cancellation))
                return (false, "账号正在执行队列");
        }

        NotifyCommands();
        NotifyKuaishouAccountRunChanged(job.AccountId);
        try
        {
            var config = KuaishouPersonalConfig.Load(job);
            var account = _globalAccounts.First(value => value.Id == job.AccountId);
            var steps = item.Steps ?? DefaultKsSettleDispatchSteps;
            var request = CreateDispatchPipelineRequest(account, job.Platform, steps, item.Force, false)
                with { DramaSourceChain = item.Release.Source, Force = item.Force };
            var targets = jobs.Select(target => target.ProjectDirectory).ToArray();
            var checks = await Task.Run(() => CheckKuaishouQueueConfiguration(request, config, targets, jobs, cancellation.Token),
                cancellation.Token);
            if (checks.Count > 0)
                return (false, string.Join("；", checks));

            if (_releaseDispatcher?.State.Enabled != true ||
                !_releaseDispatcher.State.Options.AccountIds.Contains(job.AccountId))
                return (false, "该账号已暂停本机分发");
            markStarted();
            PrepareKuaishouLogProjects(targets, key);
            var auth = KsSettleLogins.Capture(job.AccountId, KsSettleEdition(job.Platform),
                KuaishouPersonalConfig.ReadAuthStatePath(job));
            request = request with { OnLoginFailure = () => KsSettleLogins.Observe(auth, KuaishouDispatchLoginState.Expired) };
            var outcome = await RunKuaishouCheckedProjectsAsync(targets, key, request, KuaishouMachineGate.Shared,
                cancellation.Token);
            return (true, outcome.Error);
        }
        catch (OperationCanceledException)
        {
            return (true, "已停止，可在账号队列继续执行");
        }
        finally
        {
            lock (_kuaishouRunGate)
                _kuaishouAccountRuns.Remove(key);
            NotifyCommands();
            NotifyKuaishouAccountRunChanged(job.AccountId);
            NotifyKuaishouLogProjectsChanged();
        }
    }
}
