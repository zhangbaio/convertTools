using Avalonia.Threading;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Ui.Views;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Drama;
using ShortDrama.Infrastructure.Automation;
using ShortDrama.Core.Models;
using CoreSearchItem = ShortDrama.Core.Models.DramaSearchItem;

namespace PlatformPublisher.Desktop.Services;

internal sealed record KuaishouReleaseAccount(string Id, string Name, PublishPlatform Platform, string Workspace,
    string Issue, int? TodayUploads);

internal sealed class KuaishouReleaseDispatcher
{
    private const string SettingKey = "kuaishou.release_dispatch";
    private readonly MainWindowViewModel _host;
    private readonly IJsonSettingStore _store;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, Task> _workers = new(StringComparer.OrdinalIgnoreCase);
    private Task _tick = Task.CompletedTask;
    private DateTimeOffset _nextRefresh;
    private string _status = "";
    private bool _storageError;
    private CancellationTokenSource? _confirmation;
    public int Capacity => KuaishouMachineGate.Shared.ProjectCapacity;

    public KuaishouReleaseDispatcher(MainWindowViewModel host, IJsonSettingStore store)
    {
        _host = host;
        _store = store;
        State = store.Load(SettingKey, () => new KuaishouReleaseState());
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Wake();
        _host.KuaishouAccountRunChanged += OnAccountRunChanged;
        _timer.Start();
    }

    public KuaishouReleaseState State { get; }
    public event Action? Changed;

    public string Summary
    {
        get
        {
            var options = State.Options;
            var waiting = State.Assignments.Values.Count(item => item.Stage == KuaishouReleaseStage.Pending &&
                item.Release.Source == options.Source && options.Includes(item.Release.Kind) &&
                options.Filters.Evaluate(item.Release.Drama) == KuaishouReleaseMatch.MissingData);
            var refreshed = State.LastRefresh?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "尚未刷新";
            var state = State.Enabled && !_storageError ? "监听中" : "已暂停";
            return $"{state} · 最近刷新 {refreshed} · 待分发 {State.Pending().Count()} 部 · 待核对 {waiting} 部" +
                (_status.Length == 0 ? "" : $"\n{_status}");
        }
    }

    public IReadOnlyList<KuaishouReleaseAccount> Accounts(bool run) => _host.ReleaseAccounts(run);

    public void Configure(KuaishouReleaseOptions options, bool enabled)
    {
        Validate(options);
        _confirmation?.Cancel();
        State.Options = options;
        State.BeginDay(DateTimeOffset.Now);
        State.Enabled = enabled;
        foreach (var (accountId, failure) in State.Failures.ToArray())
            if (!failure.Paused && failure.Count >= options.FailureLimit)
                State.Failures[accountId] = failure with { Paused = true };
        _status = "";
        Save();
        _storageError = false;
        _nextRefresh = DateTimeOffset.MinValue;
        Wake();
    }

    public void Pause()
    {
        _confirmation?.Cancel();
        State.Enabled = false;
        Save();
    }

    public void ResumeAccount(string accountId)
    {
        if (_workers.TryGetValue(accountId, out var running) && !running.IsCompleted)
            throw new InvalidOperationException("该账号正在执行，请等当前任务结束。");
        ObserveResults();
        State.Failures.Remove(accountId);
        foreach (var item in State.Assignments.Values.Where(item => item.AccountId == accountId && item.IsActive))
        {
            if (item.Stage == KuaishouReleaseStage.Running)
                item.Stage = KuaishouReleaseStage.Queued;
            item.RetryAfter = null;
            item.Detail = "";
        }
        Save();
        Wake();
    }

    public async Task<string> PreviewAsync(KuaishouReleaseOptions options, CancellationToken cancellationToken)
    {
        Validate(options);
        var releases = await FetchAsync(options, cancellationToken);
        var preview = new KuaishouReleaseState
        {
            Options = options, LastAccount = State.LastAccount, LastRefresh = State.LastRefresh,
            Seen = new(State.Seen), Assignments = State.Assignments.ToDictionary(pair => pair.Key, pair => pair.Value with { }),
            RecentTitles = new(State.RecentTitles, StringComparer.OrdinalIgnoreCase), FailureDay = State.FailureDay,
            Failures = new(State.Failures)
        };
        preview.RecordRefresh(releases, DateTimeOffset.Now);
        var plan = await PlanAsync(preview, cancellationToken);
        var names = Accounts(options.RunAfterImport).ToDictionary(account => account.Id);
        var lines = plan.Select(item => $"{names[item.AccountId].Name}　《{item.Release.Drama.Title}》");
        var reasons = releases.Select(item => options.Filters.Inspect(item.Drama))
            .Where(filter => filter.Match != KuaishouReleaseMatch.Eligible)
            .GroupBy(filter => filter.Reason).Select(group => $"{group.Key} {group.Count()} 部");
        var skipped = names.Values.Where(account => options.AccountIds.Contains(account.Id) &&
                (account.Issue.Length > 0 || preview.IsPaused(account.Id)))
            .Select(account => $"{account.Name} · {(preview.IsPaused(account.Id) ? "今日失败已达上限" : account.Issue)}");
        return string.Join(Environment.NewLine, new[] {
            $"符合筛选 {preview.Pending().Count()} 部 · 电脑并发 {Capacity} · 预计分配 {plan.Count} 部"
        }.Concat(lines).Concat(reasons).Concat(skipped));
    }

    private async Task<List<ReleaseAllocation>> PlanAsync(KuaishouReleaseState state, CancellationToken ct)
    {
        var options = state.Options;
        var start = options.BusinessStart(DateTimeOffset.Now);
        var history = await Task.Run(() => KuaishouUploadRecordStore.List("personal")
            .Concat(KuaishouUploadRecordStore.List("enterprise")).Where(row => row.Status == "成功").ToArray(), ct);
        ct.ThrowIfCancellationRequested();
        var available = Available(options, state, planning: true).ToArray();
        var active = state.Assignments.Values.Where(item => item.IsActive).ToArray();
        var occupied = OccupiedSlots(active);
        var titles = _host.ReleaseQueuedTitles();
        var cutoff = start.AddDays(-30);
        foreach (var title in state.RecentTitles.Where(pair => pair.Value.LocalDateTime < cutoff).Select(pair => pair.Key).ToArray())
            state.RecentTitles.Remove(title);
        foreach (var (title, added) in _host.RecentReleaseTitles(cutoff))
            if (title.Length > 0 && added > state.RecentTitles.GetValueOrDefault(title))
                state.RecentTitles[title] = added;
        if (options.SkipManual) titles.UnionWith(state.RecentTitles.Keys);
        foreach (var record in history)
        {
            titles.Add(record.OriginalTitle.Trim());
            titles.Add(record.NewTitle.Trim());
        }
        foreach (var assignment in state.Assignments.Values.Where(item => item.IsActive || item.Uploaded))
            titles.Add(assignment.Release.Drama.Title.Trim());
        var capacities = new List<ReleaseCapacity>();
        foreach (var account in available)
        {
            var enterprise = account.Platform == PublishPlatform.KuaishouEnterpriseRevenue;
            var edition = enterprise ? "enterprise" : "personal";
            var uploaded = history.Where(row => row.AccountId == account.Id && row.Edition == edition &&
                    row.RecordedAt.LocalDateTime >= start)
                .Select(row => row.ProjectDirectory).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var own = state.Assignments.Values.Where(item => item.AccountId == account.Id && item.Platform == (int)account.Platform);
            foreach (var item in own.Where(item => item.Uploaded && item.FinishedAt?.LocalDateTime >= start))
                uploaded.Add(item.Project);
            var pending = own.Count(item => item.IsActive && !uploaded.Contains(item.Project));
            capacities.Add(new(account.Id, enterprise ? options.EnterpriseQuota : options.PersonalQuota, uploaded.Count, pending));
        }
        var candidates = state.Pending().Select(item => item.Release).Where(item => !titles.Contains(item.Drama.Title.Trim()));
        return KuaishouReleasePlanner.Plan(options, capacities, candidates, Capacity - occupied);
    }

    private int OccupiedSlots(KuaishouReleaseAssignment[] active)
    {
        var gate = KuaishouMachineGate.Shared;
        var localRunning = active.Where(item => item.Stage == KuaishouReleaseStage.Running &&
                _workers.ContainsKey(item.AccountId)).GroupBy(item => item.AccountId)
            .Sum(group => Math.Min(group.Count(), gate.ActiveFor(group.Key)));
        return active.Length + Math.Max(0, gate.ActiveProjects - localRunning);
    }

    private async Task ConfirmAsync(KuaishouReleaseOptions options, List<ReleaseAllocation> plan)
    {
        if (plan.Count == 0) return;
        var accounts = Available(options, State, planning: true).ToDictionary(account => account.Id);
        var session = new DispatchConfirmSession(DateTimeOffset.Now, options.ConfirmSeconds);
        long index = 0;
        foreach (var allocation in plan)
        {
            var account = accounts[allocation.AccountId];
            session.TryAdd(new DispatchConfirmItem
            {
                MessageId = ++index, AccountName = account.Name, Title = allocation.Release.Drama.Title,
                Edition = account.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "enterprise" : "personal"
            });
        }
        var businessDay = options.BusinessStart(DateTimeOffset.Now);
        using var confirm = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _confirmation = confirm;
        try
        {
            var window = new XingeDispatchConfirmWindow(session, confirm.Token) { Title = "快手本机分发确认" };
            window.Show();
            if (await session.Decision.Task.WaitAsync(confirm.Token) != DispatchConfirmDecision.Execute) return;
            ObserveResults();
            var current = await PlanAsync(State, confirm.Token);
            var latestAccounts = Available(options, State, planning: true).ToDictionary(account => account.Id);
            if (options.BusinessStart(DateTimeOffset.Now) != businessDay || !current.SequenceEqual(plan) ||
                plan.Any(item => !latestAccounts.TryGetValue(item.AccountId, out var latest) ||
                    accounts[item.AccountId].Workspace != latest.Workspace || accounts[item.AccountId].Platform != latest.Platform))
            {
                _status = "账号、任务或额度已变化，等待下一轮重新分配。";
                Changed?.Invoke();
                return;
            }
            foreach (var allocation in plan)
            {
                var account = accounts[allocation.AccountId];
                var item = State.Assignments[allocation.Release.Key];
                item.AccountId = account.Id;
                item.AccountName = account.Name;
                item.Platform = (int)account.Platform;
                item.Workspace = Path.GetFullPath(account.Workspace);
                item.Stage = KuaishouReleaseStage.Reserved;
                item.RunAfterImport = options.RunAfterImport;
                item.Steps = options.Steps;
                item.Force = options.Force;
                State.LastAccount = account.Id;
            }
            Save();
        }
        catch (OperationCanceledException) when (confirm.IsCancellationRequested) { }
        finally { _confirmation = null; }
    }

    public async Task StopForExitAsync()
    {
        _timer.Stop();
        _host.KuaishouAccountRunChanged -= OnAccountRunChanged;
        _lifetime.Cancel();
        await _tick;
        await Task.WhenAll(_workers.Values.ToArray());
        ObserveResults();
    }

    public void Stop()
    {
        _timer.Stop();
        _host.KuaishouAccountRunChanged -= OnAccountRunChanged;
        _lifetime.Cancel();
    }

    private void OnAccountRunChanged(string accountId)
    {
        Changed?.Invoke();
        Wake();
    }

    private void Wake()
    {
        if (!_lifetime.IsCancellationRequested && !_storageError && _tick.IsCompleted &&
            (State.Enabled || State.Assignments.Values.Any(item => item.IsActive)))
            _tick = TickAsync();
    }

    private async Task TickAsync()
    {
        await Task.Yield();
        try
        {
            foreach (var key in _workers.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
                _workers.Remove(key);
            State.BeginDay(DateTimeOffset.Now);
            ObserveResults();
            if (!State.Enabled) return;
            var now = DateTimeOffset.Now;
            var options = State.Options;
            var hasPendingWork = State.Assignments.Values.Any(item => item.Stage is
                KuaishouReleaseStage.Reserved or KuaishouReleaseStage.Queued or KuaishouReleaseStage.WaitingLogin);
            if (!hasPendingWork && now < _nextRefresh) return;
            var unavailable = Accounts(options.RunAfterImport)
                .Where(account => account.Issue == "请先扫码登录" || State.IsPaused(account.Id))
                .Select(account => account.Id).ToHashSet();
            foreach (var item in State.Assignments.Values.Where(item => item.IsActive))
                if (!options.AccountIds.Contains(item.AccountId)) unavailable.Add(item.AccountId);
            unavailable.ExceptWith(_workers.Keys);
            if (State.ReleaseUnstarted(unavailable)) Save();
            if (State.Assignments.Values.Any(item => item.Stage == KuaishouReleaseStage.WaitingLogin))
            {
                var slots = Capacity - OccupiedSlots(State.Assignments.Values.Where(item => item.IsActive).ToArray());
                var ready = Available(options, State).ToDictionary(account => account.Id);
                foreach (var item in State.Assignments.Values.Where(item => item.Stage == KuaishouReleaseStage.WaitingLogin))
                {
                    if (slots <= 0) break;
                    if (!ready.TryGetValue(item.AccountId, out var account) || (int)account.Platform != item.Platform) continue;
                    if (item.JobId.Length > 0 && _host.ReadReleaseResult(item).Result != KuaishouReleaseResult.Pending)
                    {
                        item.Stage = KuaishouReleaseStage.Completed;
                        Save();
                        continue;
                    }
                    item.Stage = item.JobId.Length == 0 ? KuaishouReleaseStage.Reserved : KuaishouReleaseStage.Queued;
                    slots--;
                    Save();
                }
            }
            if (now >= _nextRefresh)
            {
                _nextRefresh = now.AddSeconds(options.RefreshSeconds);
                try
                {
                    var releases = await FetchAsync(options, _lifetime.Token);
                    if (!State.Enabled || !ReferenceEquals(State.Options, options)) return;
                    State.RecordRefresh(releases, DateTimeOffset.Now);
                    _status = "";
                    Save();
                    var plan = await PlanAsync(State, _lifetime.Token);
                    if (!State.Enabled || !ReferenceEquals(State.Options, options)) return;
                    Save();
                    await ConfirmAsync(options, plan);
                    if (ReferenceEquals(State.Options, options))
                        _nextRefresh = DateTimeOffset.Now.AddSeconds(options.RefreshSeconds);
                }
                catch (Exception ex) when (!_storageError && !_lifetime.IsCancellationRequested)
                {
                    _status = $"读取上新失败：{ex.Message}";
                    Changed?.Invoke();
                }
            }
            if (_lifetime.IsCancellationRequested || !State.Enabled || !ReferenceEquals(State.Options, options)) return;

            if (!State.Assignments.Values.Any(item => item.Stage == KuaishouReleaseStage.Reserved ||
                (item.Stage == KuaishouReleaseStage.Queued && item.RunAfterImport))) return;
            var available = Available(options, State).ToArray();
            foreach (var account in available)
            {
                if (_workers.ContainsKey(account.Id)) continue;
                var work = State.Assignments.Values.Where(item => item.AccountId == account.Id &&
                    item.Platform == (int)account.Platform && !(item.RetryAfter > now) &&
                    (item.Stage == KuaishouReleaseStage.Reserved ||
                     item.Stage == KuaishouReleaseStage.Queued && item.RunAfterImport)).ToArray();
                if (work.Length > 0) _workers.Add(account.Id, ProcessBatchAsync(work));
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _status = $"自动分发：{ex.Message}";
            Changed?.Invoke();
        }
    }

    private IEnumerable<KuaishouReleaseAccount> Available(KuaishouReleaseOptions options, KuaishouReleaseState state, bool planning = false)
    {
        var selected = Accounts(options.RunAfterImport)
            .Where(account => options.AccountIds.Contains(account.Id) && account.Workspace.Length > 0).ToArray();
        var conflicts = selected.GroupBy(account => Path.TrimEndingDirectorySeparator(Path.GetFullPath(account.Workspace)),
                StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group).Select(account => account.Id).ToHashSet();
        foreach (var id in options.RoundRobin ? state.AccountOrder(options.AccountIds) : options.AccountIds.AsEnumerable())
        {
            var account = selected.FirstOrDefault(value => value.Id == id);
            if (account is null || conflicts.Contains(id) || state.IsPaused(id)) continue;
            if (account.Issue.Length == 0 || (planning && account.Issue == "正在执行队列" && _workers.ContainsKey(id)))
                yield return account;
        }
    }

    private async Task ProcessBatchAsync(KuaishouReleaseAssignment[] work)
    {
        await Task.Yield();
        try
        {
            foreach (var item in work)
            {
                if (!State.Enabled || _storageError || _lifetime.IsCancellationRequested) return;
                if (!State.Options.AccountIds.Contains(item.AccountId) || State.IsPaused(item.AccountId)) return;
                if (item.Stage == KuaishouReleaseStage.Reserved) await ProcessAsync(item);
            }
            var groups = work.Where(item => item.Stage == KuaishouReleaseStage.Queued && item.RunAfterImport)
                .GroupBy(item => (item.Release.Source, item.Force, Steps: string.Join(",", item.Steps ?? [])));
            foreach (var group in groups)
            {
                if (!State.Enabled || _storageError || _lifetime.IsCancellationRequested || State.IsPaused(work[0].AccountId)) return;
                if (!Available(State.Options, State).Any(account => account.Id == work[0].AccountId &&
                        (int)account.Platform == work[0].Platform)) return;
                var items = group.ToArray();
                var result = await _host.RunReleaseProjectsAsync(items, () =>
                {
                    foreach (var item in items)
                    {
                        item.Stage = KuaishouReleaseStage.Running;
                        item.Detail = "正在执行";
                    }
                    Save();
                });
                foreach (var item in items)
                {
                    if (!result.Started)
                    {
                        item.RetryAfter = DateTimeOffset.Now.AddSeconds(State.Options.RefreshSeconds);
                        if (++item.Attempts >= State.Options.MaxAttempts)
                            State.Finish(item, KuaishouReleaseResult.Failed, result.Detail);
                    }
                    if (result.Detail.Length > 0) item.Detail = result.Detail;
                }
                ObserveResults();
                if (result.Started && result.Detail.Length > 0 &&
                    Accounts(true).Any(account => account.Id == items[0].AccountId && account.Issue == "请先扫码登录"))
                {
                    foreach (var item in items.Where(item => item.IsActive))
                    {
                        item.Stage = KuaishouReleaseStage.WaitingLogin;
                        item.Detail = "登录失效，恢复登录后再执行";
                    }
                }
                Save();
            }
        }
        catch (Exception ex)
        {
            _status = $"分发队列异常：{ex.Message}";
            foreach (var item in work.Where(item => item.IsActive))
            {
                if (item.Stage != KuaishouReleaseStage.Running && ++item.Attempts >= State.Options.MaxAttempts)
                    State.Finish(item, KuaishouReleaseResult.Failed, ex.Message);
                item.RetryAfter = DateTimeOffset.Now.AddSeconds(State.Options.RefreshSeconds);
            }
            if (!_storageError)
            {
                try { Save(); }
                catch (Exception saveError) { _status = $"保存分发状态失败：{saveError.Message}"; }
            }
            Changed?.Invoke();
        }
    }

    private async Task ProcessAsync(KuaishouReleaseAssignment item)
    {
        try
        {
            if (item.Stage == KuaishouReleaseStage.Reserved)
            {
                if (item.Project.Length == 0 && _host.ReleaseQueuedTitles().Contains(item.Release.Drama.Title.Trim()))
                {
                    item.Stage = KuaishouReleaseStage.Skipped;
                    item.Detail = "已在快手队列";
                    Save();
                    return;
                }
                var current = Accounts(item.RunAfterImport).FirstOrDefault(account => account.Id == item.AccountId);
                if (current?.Issue == "请先扫码登录") return;
                if (current is null || (int)current.Platform != item.Platform || current.Workspace.Length == 0 ||
                    !string.Equals(Path.GetFullPath(current.Workspace), item.Workspace, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("账号工作目录已变更，请恢复原目录后重试入队。");

                if (item.Project.Length == 0 || !File.Exists(Path.Combine(item.Project, "shortdrama-project.json")))
                {
                    var settings = _host.CaptureReleaseSourceSettings(item.Release.Source);
                    var request = new DramaProjectBootstrapRequest(item.Workspace, item.Release.Drama, null,
                        Quality: settings.DramaDownloadDefaultQuality, Concurrent: settings.DramaDownloadConcurrent,
                        QueueEntryDramaType: item.Release.Kind, ExpectedEpisodeTotal: item.Release.Drama.EpisodeTotal);
                    await new DramaProjectBootstrapper().BootstrapAsync(request, _lifetime.Token, project =>
                    {
                        item.Project = project;
                        Save();
                    });
                }

                _lifetime.Token.ThrowIfCancellationRequested();
                if (!State.Enabled || !State.Options.AccountIds.Contains(item.AccountId)) return;
                var job = await _host.AddReleaseProjectAsync(item);
                item.JobId = job.Id;
                item.Stage = KuaishouReleaseStage.Queued;
                item.Detail = "已加入快手队列";
                Save();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (++item.Attempts >= State.Options.MaxAttempts)
                State.Finish(item, KuaishouReleaseResult.Failed, ex.Message);
            item.Detail = ex.Message;
            item.RetryAfter = DateTimeOffset.Now.AddSeconds(State.Options.RefreshSeconds);
            if (!_storageError)
            {
                try { Save(); }
                catch (Exception saveError) { _status = $"保存分发状态失败：{saveError.Message}"; }
            }
        }
    }

    private void ObserveResults()
    {
        var changed = false;
        foreach (var item in State.Assignments.Values.Where(item =>
                     item.Stage is KuaishouReleaseStage.Running or KuaishouReleaseStage.Queued))
        {
            var (result, detail) = _host.ReadReleaseResult(item);
            if (result != KuaishouReleaseResult.Pending)
            {
                State.Finish(item, result, detail);
                changed = true;
            }
            else if (detail.Length > 0 && item.Stage == KuaishouReleaseStage.Running &&
                (!_workers.TryGetValue(item.AccountId, out var worker) || worker.IsCompleted) && item.Detail != detail)
            {
                item.Detail = detail;
                changed = true;
            }
        }
        if (changed) Save();
    }

    private void Save()
    {
        try { _store.Save(SettingKey, State); }
        catch
        {
            _storageError = true;
            throw;
        }
        Changed?.Invoke();
    }

    private async Task<KuaishouRelease[]> FetchAsync(KuaishouReleaseOptions options, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var settings = _host.CaptureReleaseSourceSettings(options.Source);
        var status = DramaSourceConfigurationValidator.Check(settings);
        if (!status.IsConfigured) throw new InvalidOperationException(status.Message);
        using var hold = ShortDramaDramaServices.HoldSettings(settings);
        if (ShortDramaDramaServices.Search is not DramaSourceRouter router)
            throw new InvalidOperationException("上新数据源不可用。");
        var results = new List<KuaishouRelease>();
        try
        {
            if (options.Ai)
                Add(await router.GetAiTodayAsync(7, timeout.Token), "aiju");
            if (options.Manga)
                Add(await router.GetMangaTodayAsync(7, timeout.Token), "mj");
            return await SupplementMissingDataAsync(router, options, results, timeout.Token);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new TimeoutException("读取上新超时，下次刷新会重试。");
        }

        void Add(IEnumerable<CoreSearchItem> items, string kind)
        {
            foreach (var item in items.Where(item => !string.IsNullOrWhiteSpace(item.BookId) &&
                         !string.IsNullOrWhiteSpace(item.Title)))
                results.Add(new(options.Source, kind, item, results.Count));
        }
    }

    private static async Task<KuaishouRelease[]> SupplementMissingDataAsync(DramaSourceRouter router,
        KuaishouReleaseOptions options, List<KuaishouRelease> results, CancellationToken cancellationToken)
    {
        // A bounded supplemental search keeps one refresh from being consumed by incomplete listings.
        var missing = KuaishouReleaseState.Latest(results.Where(release =>
                options.Filters.Evaluate(release.Drama) == KuaishouReleaseMatch.MissingData))
            .DistinctBy(release => release.Key).Take(Math.Max(8, options.AccountIds.Length * 2)).ToArray();
        var details = new System.Collections.Concurrent.ConcurrentDictionary<string, CoreSearchItem>();
        await Parallel.ForEachAsync(missing, new ParallelOptions
        {
            MaxDegreeOfParallelism = 3,
            CancellationToken = cancellationToken
        }, async (release, token) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var response = await router.SearchAsync(release.Drama.Title, 1, timeout.Token);
                var detail = response.FirstOrDefault(item =>
                    string.Equals(item.BookId, release.Drama.BookId, StringComparison.OrdinalIgnoreCase));
                if (detail is not null) details[release.Key] = detail;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException) { }
        });
        return results.Select(release =>
        {
            if (!details.TryGetValue(release.Key, out var detail)) return release;
            var drama = release.Drama;
            return release with
            {
                Drama = drama with
                {
                    EpisodeTotal = drama.EpisodeTotal > 0 ? drama.EpisodeTotal : detail.EpisodeTotal,
                    PlayCount = drama.PlayCount > 0 ? drama.PlayCount : detail.PlayCount,
                    FavoriteCount = drama.FavoriteCount > 0 ? drama.FavoriteCount : detail.FavoriteCount,
                    Author = string.IsNullOrWhiteSpace(drama.Author) ? detail.Author : drama.Author,
                    Category = string.IsNullOrWhiteSpace(drama.Category) ? detail.Category : drama.Category,
                    Intro = string.IsNullOrWhiteSpace(drama.Intro) ? detail.Intro : drama.Intro,
                    Rating = drama.Rating ?? detail.Rating,
                }
            };
        }).ToArray();
    }

    private static void Validate(KuaishouReleaseOptions options)
    {
        if (options.Source is not ("playlet" or "hongguoapp" or "hghigh") || (!options.Ai && !options.Manga))
            throw new ArgumentException("请选择支持上新的数据源和至少一种题材。");
        if (options.AccountIds.Length == 0)
            throw new ArgumentException("请至少选择一个快手账号。");
        if (options.RefreshSeconds is < 15 or > 7200 || options.FailureLimit < 1)
            throw new ArgumentException("派单间隔最多 120 分钟，上传失败上限至少 1 部。");
        if (options.ConfirmSeconds is < 5 or > 600 || options.BatchSize is < 1 or > 20 ||
            options.EnterpriseQuota is < 1 or > 50 || options.PersonalQuota is < 1 or > 50 || options.MaxAttempts is < 1 or > 10)
            throw new ArgumentException("倒计时为 5–600 秒，每轮 1–20 部，日额度 1–50 部，失败上限至少 1 次。");
        if (options.Filters.MinimumRating > options.Filters.MaximumRating)
            throw new ArgumentException("最低评分不能大于最高评分。");
        if (options.RunAfterImport && options.Steps.Length == 0)
            throw new ArgumentException("请至少选择一个执行步骤。");
        if (options.Filters.MinimumEpisodes > options.Filters.MaximumEpisodes)
            throw new ArgumentException("最小集数不能大于最大集数。");
    }
}
