using PlatformPublisher.Persistence;

namespace PlatformPublisher.Iqiyi.Publishing;

public sealed class IqiyiWorkspaceStore(PlatformDatabase database)
{
    private const string PresetsKey = "iqiyi.series.presets";
    private const string DefaultPresetKey = "iqiyi.series.default-preset";
    private const string HistoryKey = "iqiyi.series.package-history";
    private const string QueueKey = "iqiyi.series.queue";
    private const string AccountsKey = "iqiyi.series.accounts";
    private readonly JsonSettingStore _settings = new(database);

    public IReadOnlyList<IqiyiSeriesPreset> LoadPresets() =>
        _settings.Load<IqiyiSeriesPreset[]>(PresetsKey, () => []);

    public IReadOnlyList<IqiyiAccount> LoadAccounts() =>
        _settings.Load<IqiyiAccount[]>(AccountsKey, () => []);

    public void SaveAccount(IqiyiAccount account)
    {
        if (account.Id == Guid.Empty || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidOperationException("请填写账号名称。");
        _settings.Update(AccountsKey, () => Array.Empty<IqiyiAccount>(), values =>
        {
            if (values.Any(item => item.Id != account.Id &&
                (item.Name.Equals(account.Name, StringComparison.CurrentCultureIgnoreCase) ||
                 (account.PlatformId.Length > 0 && item.PlatformId.Equals(account.PlatformId, StringComparison.OrdinalIgnoreCase)))))
                throw new InvalidOperationException("已有相同账号名称或平台 ID。");
            var previous = values.FirstOrDefault(item => item.Id == account.Id);
            return values.Where(item => item.Id != account.Id)
                .Append(account with
                {
                    DefaultPresetId = previous?.DefaultPresetId,
                    IsEnabled = previous?.IsEnabled ?? account.IsEnabled
                })
                .OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
        });
    }

    public void SetAccountEnabled(Guid id, bool enabled) =>
        ChangeAccount(id, account => account with { IsEnabled = enabled });

    public Guid? LoadDefaultPresetId(Guid? accountId = null) => accountId is { } id
        ? LoadAccounts().FirstOrDefault(account => account.Id == id)?.DefaultPresetId
        : _settings.Load<Guid?>(DefaultPresetKey, () => null);

    public void SetDefaultPreset(Guid id, Guid? accountId = null)
    {
        if (!LoadPresets().Any(preset => preset.Id == id && preset.AccountId == accountId))
            throw new InvalidOperationException("请选择此账号保存的发布方案。");
        if (accountId is { } key)
            ChangeAccount(key, account => account with { DefaultPresetId = id });
        else
            _settings.Save(DefaultPresetKey, id);
    }

    public void SavePreset(IqiyiSeriesPreset preset) => _settings.Update(PresetsKey,
        () => Array.Empty<IqiyiSeriesPreset>(), values =>
        {
            if (values.Any(item => item.Id == preset.Id && item.AccountId != preset.AccountId))
                throw new InvalidOperationException("发布方案属于其他账号，请另存为新方案。");
            if (values.Any(item => item.Id != preset.Id && item.AccountId == preset.AccountId &&
                string.Equals(item.Name, preset.Name, StringComparison.CurrentCultureIgnoreCase)))
                throw new InvalidOperationException("已有同名方案，请使用其他名称。");
            return values.Where(item => item.Id != preset.Id).Append(preset)
                .OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
        });

    private void ChangeAccount(Guid id, Func<IqiyiAccount, IqiyiAccount> update) =>
        _settings.Update(AccountsKey, () => Array.Empty<IqiyiAccount>(), values =>
        {
            if (!values.Any(account => account.Id == id))
                throw new InvalidOperationException("找不到爱奇艺账号。");
            return values.Select(account => account.Id == id ? update(account) : account).ToArray();
        });

    public IReadOnlyList<IqiyiPackageReceipt> LoadHistory() => LoadQueueState().History
        .Concat(_settings.Load<IqiyiPackageReceipt[]>(HistoryKey, () => []))
        .OrderByDescending(item => item.CreatedAt).Take(100).ToArray();

    public IReadOnlyList<IqiyiQueueItem> LoadQueue() => LoadQueueState().Items;

    internal string AiOutputRoot(IqiyiQueueItem item) => Path.Combine(Path.GetDirectoryName(database.Path)!,
        "iqiyi-ai", item.AccountId?.ToString("N") ?? "unassigned", item.Id.ToString("N"));

    internal IDisposable? TryAcquireQueue()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(database.Path)!);
        try { return new FileStream(database.Path + ".iqiyi-queue.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    internal int AddTasks(IReadOnlyList<IqiyiQueueItem> candidates)
    {
        var added = 0;
        ChangeQueue(state =>
        {
            var items = state.Items.ToList();
            var directories = items.Select(TaskKey).ToHashSet();
            foreach (var candidate in candidates)
            {
                if (directories.Add(TaskKey(candidate)))
                {
                    items.Add(candidate);
                    added++;
                }
            }
            return state with { Items = items.ToArray() };
        });
        return added;
    }

    internal void RemoveTasks(IReadOnlySet<Guid> ids) => ChangeQueue(state =>
    {
        if (state.Items.Any(item => ids.Contains(item.Id) && item.IsRunning))
            throw new InvalidOperationException("有勾选任务正在执行，请先停止。");
        return state with { Items = state.Items.Where(item => !ids.Contains(item.Id)).ToArray() };
    });

    internal void UpdateTasks(IReadOnlySet<Guid> ids, Func<IqiyiQueueItem, IqiyiQueueItem> update) =>
        ChangeQueue(state =>
        {
            var items = state.Items.Select(item => ids.Contains(item.Id) ? update(item) : item).ToArray();
            if (items.Select(TaskKey).Distinct().Count() != items.Length)
                throw new InvalidOperationException("目标账号已有同一项目，无法重复分配。");
            return state with { Items = items };
        });

    private static (Guid?, string) TaskKey(IqiyiQueueItem item) =>
        (item.AccountId, OperatingSystem.IsWindows() ? item.ProjectDirectory.ToUpperInvariant() : item.ProjectDirectory);

    internal IqiyiQueueItem UpdateTask(Guid id, Func<IqiyiQueueItem, IqiyiQueueItem> update) =>
        TryUpdateTask(id, update) ?? throw new InvalidOperationException("任务已移出队列，请刷新后重试。");

    internal IqiyiQueueItem? TryUpdateTask(Guid id, Func<IqiyiQueueItem, IqiyiQueueItem> update)
    {
        IqiyiQueueItem? updated = null;
        ChangeQueue(state =>
        {
            var index = Array.FindIndex(state.Items, item => item.Id == id);
            if (index < 0)
                return state;
            var original = state.Items[index];
            updated = update(original);
            state.Items[index] = updated;
            return updated.Receipt is { } receipt && original.Receipt != receipt
                ? state with
                {
                    History = state.History.Where(item => item.PackagePath != receipt.PackagePath)
                        .Prepend(receipt).Take(100).ToArray()
                }
                : state;
        });
        return updated;
    }

    private QueueState LoadQueueState() => _settings.Load(QueueKey, EmptyQueue);
    private void ChangeQueue(Func<QueueState, QueueState> update) => _settings.Update(QueueKey, EmptyQueue, update);
    private static QueueState EmptyQueue() => new([], []);

    private sealed record QueueState(IqiyiQueueItem[] Items, IqiyiPackageReceipt[] History);
}
