using Avalonia.Threading;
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
        State.Options = options;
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
        var titles = _host.ReleaseQueuedTitles();
        var eligible = KuaishouReleaseState.Latest(releases)
            .DistinctBy(item => item.Key)
            .Where(item => State.Assignments.TryGetValue(item.Key, out var assignment)
                ? assignment.Stage == KuaishouReleaseStage.Pending
                : !State.Seen.Contains(item.Key) && (State.Baselines.Count == 0 || State.Baselines.TryGetValue(item.Feed, out var baseline) &&
                    item.MayBeNewSince(baseline)))
            .ToArray();
        var inspected = eligible.Select(item => (Item: item, Filter: titles.Contains(item.Drama.Title.Trim())
            ? (Match: KuaishouReleaseMatch.Excluded, Reason: "已在快手队列") : options.Filters.Inspect(item.Drama))).ToArray();
        var matches = inspected.Where(item => item.Filter.Match == KuaishouReleaseMatch.Eligible)
            .Select(item => item.Item).ToArray();
        var accounts = Available(options).Where(account =>
            !State.Assignments.Values.Any(item => item.AccountId == account.Id && item.IsActive)).ToArray();
        var lines = accounts.Zip(matches, (account, item) => $"{account.Name}　《{item.Drama.Title}》");
        var skipped = inspected.Where(item => item.Filter.Match != KuaishouReleaseMatch.Eligible)
            .GroupBy(item => item.Filter.Reason).Select(group => $"{group.Key} {group.Count()} 部").ToArray();
        return string.Join("\n", new[]
        {
            $"符合条件 {matches.Length} 部，筛选或重复跳过 {inspected.Count(item => item.Filter.Match == KuaishouReleaseMatch.Excluded)} 部，" +
            $"待核对 {inspected.Count(item => item.Filter.Match == KuaishouReleaseMatch.MissingData)} 部。",
            string.Join("，", skipped),
            accounts.Length == 0 || matches.Length == 0 ? "当前没有可分配组合。" : "预计分配",
        }.Concat(lines).Where(line => line.Length > 0));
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
            ObserveResults();
            if (!State.Enabled) return;
            var now = DateTimeOffset.Now;
            var options = State.Options;
            if (now >= _nextRefresh)
            {
                _nextRefresh = now.AddSeconds(options.RefreshSeconds);
                try
                {
                    var releases = await FetchAsync(options, _lifetime.Token);
                    if (!State.Enabled || !ReferenceEquals(State.Options, options)) return;
                    State.RecordRefresh(releases, Feeds(options), now, Available(options).Count(), _host.ReleaseQueuedTitles());
                    _status = "";
                    Save();
                }
                catch (Exception ex) when (!_storageError && !_lifetime.IsCancellationRequested)
                {
                    _status = $"读取上新失败：{ex.Message}";
                    Changed?.Invoke();
                }
            }
            if (_lifetime.IsCancellationRequested || !State.Enabled || !ReferenceEquals(State.Options, options)) return;

            var pending = new Queue<KuaishouReleaseAssignment>(State.Pending());
            var hasJobsToStart = State.Assignments.Values.Any(item => item.Stage == KuaishouReleaseStage.Reserved ||
                item.Stage == KuaishouReleaseStage.Queued && item.RunAfterImport);
            if (pending.Count == 0 && !hasJobsToStart) return;
            var available = Available(options).ToArray();
            foreach (var item in State.Assignments.Values.Where(item => item.IsActive).ToArray())
            {
                if (_workers.ContainsKey(item.AccountId) || item.RetryAfter > now ||
                    item.Stage == KuaishouReleaseStage.Running ||
                    item.Stage == KuaishouReleaseStage.Queued && !item.RunAfterImport)
                    continue;
                if (available.Any(account => account.Id == item.AccountId && (int)account.Platform == item.Platform))
                    StartWork(item);
            }

            var titles = _host.ReleaseQueuedTitles();
            foreach (var account in available)
            {
                if (_workers.ContainsKey(account.Id) ||
                    State.Assignments.Values.Any(item => item.AccountId == account.Id && item.IsActive))
                    continue;
                while (pending.TryDequeue(out var item))
                {
                    if (titles.Contains(item.Release.Drama.Title.Trim()))
                    {
                        item.Stage = KuaishouReleaseStage.Skipped;
                        item.Detail = "已在快手队列";
                        Save();
                        continue;
                    }
                    item.AccountId = account.Id;
                    item.AccountName = account.Name;
                    item.Platform = (int)account.Platform;
                    item.Workspace = Path.GetFullPath(account.Workspace);
                    item.Stage = KuaishouReleaseStage.Reserved;
                    item.RunAfterImport = options.RunAfterImport;
                    State.LastAccount = account.Id;
                    titles.Add(item.Release.Drama.Title.Trim());
                    Save();
                    StartWork(item);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _status = $"自动分发：{ex.Message}";
            Changed?.Invoke();
        }
    }

    private IEnumerable<KuaishouReleaseAccount> Available(KuaishouReleaseOptions options)
    {
        var selected = Accounts(options.RunAfterImport)
            .Where(account => options.AccountIds.Contains(account.Id) && account.Workspace.Length > 0).ToArray();
        var conflicts = selected.GroupBy(account => Path.TrimEndingDirectorySeparator(Path.GetFullPath(account.Workspace)),
                StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group).Select(account => account.Id).ToHashSet();
        foreach (var id in State.AccountOrder(options.AccountIds))
        {
            var account = selected.FirstOrDefault(value => value.Id == id);
            if (account is not null && account.Issue.Length == 0 && !conflicts.Contains(id) && !State.IsPaused(id))
                yield return account;
        }
    }

    private void StartWork(KuaishouReleaseAssignment item) => _workers.Add(item.AccountId, ProcessAsync(item));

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
                if (current is null || current.Workspace.Length == 0 ||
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
                var job = await _host.AddReleaseProjectAsync(item);
                item.JobId = job.Id;
                item.Stage = KuaishouReleaseStage.Queued;
                item.Detail = "已加入快手队列";
                Save();
            }

            if (!State.Enabled || !item.RunAfterImport || _lifetime.IsCancellationRequested) return;
            var result = await _host.RunReleaseProjectAsync(item, () =>
            {
                item.Stage = KuaishouReleaseStage.Running;
                item.Detail = "正在执行";
                Save();
            });
            if (!result.Started)
                item.RetryAfter = DateTimeOffset.Now.AddSeconds(State.Options.RefreshSeconds);
            item.Detail = result.Detail.Length == 0 ? item.Detail : result.Detail;
            Save();
            ObserveResults();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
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
                }
            };
        }).ToArray();
    }

    private static string[] Feeds(KuaishouReleaseOptions options) =>
        new[] { "aiju", "mj" }.Where(options.Includes).Select(kind => $"{options.Source}|{kind}").ToArray();

    private static void Validate(KuaishouReleaseOptions options)
    {
        if (options.Source is not ("playlet" or "hongguoapp" or "hghigh") || (!options.Ai && !options.Manga))
            throw new ArgumentException("请选择支持上新的数据源和至少一种题材。");
        if (options.AccountIds.Length == 0)
            throw new ArgumentException("请至少选择一个快手账号。");
        if (options.RefreshSeconds < 15 || options.FailureLimit < 1)
            throw new ArgumentException("刷新间隔至少 15 秒，上传失败上限至少 1 部。");
        if (options.Filters.MinimumEpisodes > options.Filters.MaximumEpisodes)
            throw new ArgumentException("最小集数不能大于最大集数。");
    }
}
