using PublisherShared.Scheduling;
namespace TikTokPublisher.Core.Queue;

/// <summary>
/// 一台电脑上的自动派单执行顺序。剧先全部进入各账号队列，再按服务端分发模式启动勾选队列。
/// 按账号分发时，按账号顺序启动多个工作目录队列，由共享剧集名额优先满足前面账号的需求。
/// 轮流分发时，同时启动的账号数不超过全局同时运行数量，每个账号先只跑 1 部。
/// </summary>
public sealed class TikTokDispatchQueueScheduler
{
    private readonly object _lock = new();
    private readonly List<Account> _accounts = [];

    private int _importsInProgress;

    public IDisposable BeginImportBatch()
    {
        lock (_lock)
            _importsInProgress++;
        return new ImportBatch(this);
    }

    public bool IsImportingBatch
    {
        get
        {
            lock (_lock)
                return _importsInProgress != 0;
        }
    }

    public IReadOnlyList<(string Workspace, string AccountId)> WaitingAccounts()
    {
        lock (_lock)
            return _accounts.Where(account => account.Pending.Count > 0 || account.Running.Count > 0)
                .Select(account => (account.Workspace, account.AccountId))
                .ToArray();
    }

    public IReadOnlySet<string> PendingProjectDirs(string workspace)
    {
        var root = Normalize(workspace);
        lock (_lock)
        {
            var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, root, StringComparison.OrdinalIgnoreCase));
            return new HashSet<string>(account?.Pending ?? [], StringComparer.OrdinalIgnoreCase);
        }
    }

    private sealed class ImportBatch(TikTokDispatchQueueScheduler scheduler) : IDisposable
    {
        private TikTokDispatchQueueScheduler? _scheduler = scheduler;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _scheduler, null);
            if (owner is null)
                return;
            lock (owner._lock)
                owner._importsInProgress--;
        }
    }

    public void Note(string workspace, string? accountId, int accountOrder, IEnumerable<string> projectDirs, bool retry = false)
    {
        var root = Normalize(workspace);
        if (root.Length == 0)
            return;
        var id = (accountId ?? "").Trim();
        lock (_lock)
        {
            var account = FindOrAdd(root, id, accountOrder);
            foreach (var dir in projectDirs)
            {
                var full = Normalize(dir);
                if (full.Length == 0 || account.Running.Contains(full))
                    continue;
                if (retry)
                    account.Retries.Add(full);
                if (!account.Pending.Contains(full, StringComparer.OrdinalIgnoreCase))
                    account.Pending.Add(full);
            }
        }
    }

    public IReadOnlyDictionary<string, bool> RetryProjects(string workspace)
    {
        var root = Normalize(workspace);
        lock (_lock)
        {
            var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, root, StringComparison.OrdinalIgnoreCase));
            return account is null
                ? new Dictionary<string, bool>()
                : account.Retries.ToDictionary(dir => dir, dir => account.Running.Contains(dir, StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);
        }
    }

    public void KeepPendingRetries(string workspace, IReadOnlySet<string> eligible)
    {
        var root = Normalize(workspace);
        lock (_lock)
        {
            var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, root, StringComparison.OrdinalIgnoreCase));
            if (account is null)
                return;
            account.Pending.RemoveAll(dir => account.Retries.Contains(dir) && !eligible.Contains(dir));
            account.Retries.RemoveWhere(dir => !account.Pending.Contains(dir) && !account.Running.Contains(dir));
        }
    }

    public IReadOnlyList<TikTokDispatchStart> Take(int globalConcurrency, bool roundRobin,
        Func<string, bool>? isBusy = null, IReadOnlySet<string>? coolingWorkspaces = null,
        IReadOnlySet<string>? uploadReadyDirs = null)
    {
        lock (_lock)
        {
            if (_importsInProgress != 0)
                return [];

            var limit = QueueProjectSlotCoordinator.NormalizeCapacity(globalConcurrency);
            var running = _accounts.Count(account => account.IsRunning && coolingWorkspaces?.Contains(account.Workspace) != true);
            var room = limit - running;
            // 多登记一个已就绪账号，让它能在全局名额释放前排队。实际执行仍由共享名额控制。
            var canRegisterReadyQueue = uploadReadyDirs is { Count: > 0 } &&
                !_accounts.Any(account => account.IsRunning && account.PriorityRegistration);

            var starts = new List<TikTokDispatchStart>();
            while (room > 0 || canRegisterReadyQueue)
            {
                var priorityOnly = room <= 0;
                var next = _accounts
                    .Where(account => !account.IsRunning && account.Pending.Count > 0 && isBusy?.Invoke(account.Workspace) != true)
                    .Select(account => (Account: account,
                        Ready: uploadReadyDirs is null ? [] : account.Pending.Where(uploadReadyDirs.Contains).ToArray()))
                    .Where(candidate => !priorityOnly || candidate.Ready.Length > 0)
                    .OrderByDescending(candidate => candidate.Ready.Length > 0)
                    .ThenBy(candidate => roundRobin ? candidate.Account.Started : 0)
                    .ThenBy(candidate => candidate.Account.Order)
                    .ThenBy(candidate => candidate.Account.AccountId, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (next.Account is not { } account)
                    break;

                var retries = account.Pending.Where(account.Retries.Contains).ToList();
                IReadOnlyList<string> candidates = next.Ready.Length > 0 ? next.Ready :
                    retries.Count > 0 ? retries : account.Pending;
                var singleDrama = roundRobin || priorityOnly;
                var dirs = singleDrama ? new List<string> { candidates[0] } : candidates.ToList();
                foreach (var dir in dirs)
                    account.Pending.Remove(dir);
                account.Running.AddRange(dirs);
                account.IsRunning = true;
                account.PriorityRegistration = priorityOnly;
                account.Started++;
                starts.Add(new TikTokDispatchStart(account.Workspace, account.AccountId, dirs, singleDrama));
                if (priorityOnly)
                    canRegisterReadyQueue = false;
                room--;
            }

            return starts;
        }
    }

    public void DropPending(string workspace, IEnumerable<string> projectDirs)
    {
        var root = Normalize(workspace);
        var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in projectDirs)
        {
            var full = Normalize(dir);
            if (full.Length > 0)
                drop.Add(full);
        }

        if (root.Length == 0 || drop.Count == 0)
            return;

        lock (_lock)
        {
            var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, root, StringComparison.OrdinalIgnoreCase));
            if (account is not null)
            {
                account.Pending.RemoveAll(drop.Contains);
                account.Retries.RemoveWhere(dir => drop.Contains(dir) && !account.Running.Contains(dir));
            }
        }
    }

    public void ClearPending(string workspace)
    {
        var root = Normalize(workspace);
        if (root.Length == 0)
            return;

        lock (_lock)
        {
            var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, root, StringComparison.OrdinalIgnoreCase));
            if (account is not null)
            {
                account.Retries.ExceptWith(account.Pending);
                account.Pending.Clear();
            }
        }
    }

    public void Complete(string workspace)
    {
        var root = Normalize(workspace);
        lock (_lock)
        {
            var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, root, StringComparison.OrdinalIgnoreCase));
            if (account is null || !account.IsRunning)
                return;
            account.IsRunning = false;
            account.Retries.ExceptWith(account.Running);
            account.Running.Clear();
        }
    }

    public void Restore(string workspace, IReadOnlyList<string> projectDirs)
    {
        var root = Normalize(workspace);
        lock (_lock)
        {
            var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, root, StringComparison.OrdinalIgnoreCase));
            if (account is null)
                return;
            account.IsRunning = false;
            if (account.Started > 0)
                account.Started--;
            foreach (var dir in projectDirs.Reverse())
            {
                var full = Normalize(dir);
                account.Running.Remove(full);
                if (full.Length > 0 && !account.Pending.Contains(full))
                    account.Pending.Insert(0, full);
            }
            account.Running.Clear();
        }
    }

    private Account FindOrAdd(string workspace, string accountId, int accountOrder)
    {
        var account = _accounts.FirstOrDefault(item => string.Equals(item.Workspace, workspace, StringComparison.OrdinalIgnoreCase));
        if (account is not null)
        {
            if (accountOrder < account.Order)
                account.Order = accountOrder;
            if (account.AccountId.Length == 0)
                account.AccountId = accountId;
            return account;
        }

        account = new Account(workspace, accountId, accountOrder);
        _accounts.Add(account);
        return account;
    }

    private static string Normalize(string? path)
    {
        var text = (path ?? "").Trim();
        if (text.Length == 0)
            return "";
        try
        {
            return Path.GetFullPath(text);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return text;
        }
    }

    private sealed class Account(string workspace, string accountId, int order)
    {
        public string Workspace { get; } = workspace;
        public string AccountId { get; set; } = accountId;
        public int Order { get; set; } = order;
        public int Started { get; set; }
        public bool IsRunning { get; set; }
        public bool PriorityRegistration { get; set; }
        public List<string> Pending { get; } = [];
        public List<string> Running { get; } = [];
        public HashSet<string> Retries { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}

public sealed record TikTokDispatchStart(
    string Workspace,
    string AccountId,
    IReadOnlyList<string> ProjectDirs,
    bool SingleDrama);
