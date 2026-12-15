using CommunityToolkit.Mvvm.ComponentModel;
using PlatformPublisher.Iqiyi.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class IqiyiWorkspaceViewModel : ObservableObject
{
    private readonly IqiyiQueue queue;
    private readonly IqiyiWorkspaceStore store;
    private CancellationTokenSource? _cancellation;
    private Task _operation = Task.CompletedTask;
    private List<IqiyiQueueRow> _rows = [];
    private Guid? _editingPresetId;
    private bool _loaded;

    public IqiyiWorkspaceViewModel(IqiyiQueue queue, IqiyiWorkspaceStore store)
    {
        this.queue = queue;
        this.store = store;
    }

    [ObservableProperty] private IReadOnlyList<IqiyiQueueRow> _visibleRows = [];
    [ObservableProperty] private IqiyiQueueRow? _selectedRow;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private int _statusFilter;
    [ObservableProperty] private string _status = "导入项目后，可勾选执行预检和资料包导出。";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private IReadOnlyList<IqiyiSeriesPreset> _presets = [];
    [ObservableProperty] private IqiyiSeriesPreset? _selectedPreset;
    [ObservableProperty] private IqiyiSeriesPreset? _queuePreset;
    [ObservableProperty] private string _defaultPresetLabel = "默认方案 · 未设置";
    [ObservableProperty] private string _presetName = "";
    [ObservableProperty] private string _projectRoot = "";
    [ObservableProperty] private string _outputRoot = "";
    [ObservableProperty] private IReadOnlyList<IqiyiPackageReceipt> _history = [];
    [ObservableProperty] private IqiyiPackageReceipt? _selectedReceipt;
    [ObservableProperty] private bool _runPrecheck = true;
    [ObservableProperty] private bool _runForm = true;
    [ObservableProperty] private bool _runPackage = true;
    [ObservableProperty] private bool _runAiText;
    [ObservableProperty] private bool _runAiPoster;
    [ObservableProperty] private bool _forceRerun;

    public IqiyiOptionsViewModel Config { get; } = new();
    public IqiyiAiEditorViewModel AiConfig { get; } = new();
    public string SelectionSummary => $"已勾选 {CheckedIds().Count} 部 / 共 {_rows.Count(row => InScope(row.Item.AccountId))} 部";
    public IqiyiStep SelectedSteps => (RunPrecheck ? IqiyiStep.Precheck : IqiyiStep.None) |
        (RunForm ? IqiyiStep.Form : IqiyiStep.None) | (RunPackage ? IqiyiStep.Package : IqiyiStep.None) |
        (RunAiText ? IqiyiStep.AiText : IqiyiStep.None) | (RunAiPoster ? IqiyiStep.AiPoster : IqiyiStep.None);

    public void Load()
    {
        if (IsBusy)
            return;
        RefreshAccounts();
        RefreshPresets();
        ReloadQueue();
        var initial = QueuePreset;
        if (!_loaded)
            EditPreset(initial);
        _loaded = true;
    }

    public void ReloadQueue()
    {
        var checkedIds = _rows.Where(row => row.IsChecked).Select(row => row.Item.Id).ToHashSet();
        var selectedId = SelectedRow?.Item.Id;
        _rows = queue.Load().Select(item => new IqiyiQueueRow(item, AccountName(item.AccountId))
            { IsChecked = checkedIds.Contains(item.Id) }).ToList();
        foreach (var row in _rows)
            row.PropertyChanged += OnRowChanged;
        OnPropertyChanged(nameof(SelectionSummary));
        FilterRows(selectedId);
        var path = SelectedReceipt?.PackagePath;
        History = store.LoadHistory().Where(item => InScope(item.AccountId)).ToArray();
        SelectedReceipt = History.FirstOrDefault(item => item.PackagePath == path);
    }

    public Task AddAsync(IReadOnlyList<string> paths) => RunAsync(async (progress, ct) =>
    {
        if (!CanImport)
            throw new InvalidOperationException("请先选择一个已启用的账号或「未分配」。");
        var result = await queue.AddAsync(paths, QueuePreset, progress, ct, _scope.Account?.Id);
        ReloadQueue();
        Status = $"新增 {result.Added} 部，重复 {result.Duplicates} 部，导入失败 {result.Errors.Count} 部。";
        if (result.Errors.Count > 0)
            Status += " " + string.Join("；", result.Errors.Take(3));
    });

    public IReadOnlySet<Guid> CheckedIds(bool retryOnly = false) => _rows
        .Where(row => InScope(row.Item.AccountId) && row.IsChecked &&
            (!retryOnly || row.Item.Status is IqiyiQueueStatus.NeedsAttention or IqiyiQueueStatus.Stopped))
        .Select(row => row.Item.Id).ToHashSet();

    public bool NeedsOutputDirectory(IReadOnlySet<Guid> ids) => _rows.Any(row =>
        ids.Contains(row.Item.Id) && string.IsNullOrWhiteSpace(row.Item.OutputDirectory) &&
        string.IsNullOrWhiteSpace(row.Item.ConfiguredOutputRoot) && row.Item.Receipt is null);

    public Task ExecuteQueueAsync(IReadOnlySet<Guid> ids, IqiyiStep steps, bool force, string? destination) =>
        RunAsync(async (progress, ct) =>
        {
            try
            {
                await queue.RunAsync(ids, steps, force, destination, progress, UpdateRow, ct);
                var selection = _rows.Where(row => ids.Contains(row.Item.Id)).Select(row => row.Item).ToArray();
                var attention = selection.Count(item => item.Status == IqiyiQueueStatus.NeedsAttention);
                Status = steps.HasFlag(IqiyiStep.Package)
                    ? $"队列执行结束，{selection.Count(item => item.Receipt is not null)} 部已有资料包，{attention} 部需要处理。"
                    : $"所选步骤执行结束，{attention} 部需要处理。";
            }
            finally { ReloadQueue(); }
        });

    public void CheckVisible(bool value)
    {
        foreach (var row in VisibleRows)
            row.IsChecked = value;
    }

    public void Remove(IReadOnlySet<Guid> ids) => Change(() =>
    {
        queue.Remove(ids);
        ReloadQueue();
        Status = $"已移出 {ids.Count} 条任务。";
    });

    public void ApplyQueuePreset(IReadOnlySet<Guid> ids, IqiyiSeriesPreset preset) => Change(() =>
    {
        queue.ApplyPreset(ids, preset);
        ReloadQueue();
        Status = $"已为勾选任务应用「{preset.Name}」。";
    });

    public void SaveForm(IqiyiQueueItem original, IqiyiSeriesFields fields, IqiyiMaterials materials, string? videos,
        IqiyiReviewStatus? textReview = null, IqiyiReviewStatus? posterReview = null)
    {
        queue.SaveForm(original, fields, materials, videos, textReview, posterReview);
        ReloadQueue();
        Status = $"已保存「{fields.Title}」的发布表单。";
    }

    public void EditPreset(IqiyiSeriesPreset? preset)
    {
        _editingPresetId = preset?.Id;
        SelectedPreset = preset;
        PresetName = preset?.Name ?? "";
        ProjectRoot = preset?.ProjectRoot ?? "";
        OutputRoot = preset?.OutputRoot ?? "";
        var materials = preset?.Materials ?? new IqiyiMaterials(StampImage: preset?.StampImage ?? "");
        Config.Load(preset?.DramaType ?? IqiyiDramaType.ShortDrama, preset?.Rights ?? new(), materials);
        AiConfig.Load(preset?.Ai);
    }

    public void DiscardConfig() => Change(() =>
    {
        EditPreset(Presets.FirstOrDefault(item => item.Id == _editingPresetId));
        Status = "已放弃未保存的配置修改。";
    });

    public void SavePreset(bool copy) => Change(() =>
    {
        if (!CanConfigure)
            throw new InvalidOperationException("请先选择要管理发布方案的账号。");
        var name = PresetName.Trim();
        if (name.Length == 0)
            throw new InvalidOperationException("请填写方案名称。");
        var materials = Config.ReadMaterials();
        var preset = new IqiyiSeriesPreset(copy ? Guid.NewGuid() : _editingPresetId ?? Guid.NewGuid(),
            name, Config.DramaType, Config.ReadRights(), materials.StampImage,
            NormalizeFolder(ProjectRoot), NormalizeFolder(OutputRoot), materials, _scope.Account?.Id, AiConfig.Capture());
        store.SavePreset(preset);
        RefreshPresets();
        EditPreset(Presets.Single(item => item.Id == preset.Id));
        Status = $"已保存方案「{name}」。";
    });

    public void SetDefaultPreset() => Change(() =>
    {
        if (_editingPresetId is not { } id)
            throw new InvalidOperationException("请先保存发布方案。");
        store.SetDefaultPreset(id, _scope.Account?.Id);
        QueuePreset = Presets.FirstOrDefault(item => item.Id == id);
        RefreshPresets();
        Status = DefaultPresetLabel;
    });

    public void Cancel() => _cancellation?.Cancel();

    public async Task StopAsync()
    {
        Cancel();
        await _operation;
    }

    partial void OnSearchChanged(string value) => FilterRows();
    partial void OnStatusFilterChanged(int value) => FilterRows();

    private void UpdateRow(IqiyiQueueItem item)
    {
        var row = _rows.FirstOrDefault(row => row.Item.Id == item.Id);
        if (row is not null)
            row.Item = item;
        if (StatusFilter > 0 || Search.Trim().Length > 0)
            FilterRows();
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IqiyiQueueRow.IsChecked))
            OnPropertyChanged(nameof(SelectionSummary));
    }

    private void FilterRows(Guid? selected = null)
    {
        selected ??= SelectedRow?.Item.Id;
        var query = Search.Trim();
        VisibleRows = _rows.Where(row => InScope(row.Item.AccountId) && row.MatchesFilter(StatusFilter, query)).ToArray();
        SelectedRow = VisibleRows.FirstOrDefault(row => row.Item.Id == selected);
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private void RefreshPresets()
    {
        var queuePresetId = QueuePreset?.Id;
        var defaultId = CanConfigure ? store.LoadDefaultPresetId(_scope.Account?.Id) : null;
        Presets = CanConfigure ? store.LoadPresets().Where(preset => preset.AccountId == _scope.Account?.Id).ToArray() : [];
        var defaultPreset = Presets.FirstOrDefault(preset => preset.Id == defaultId);
        DefaultPresetLabel = $"默认方案 · {defaultPreset?.Name ?? "未设置"}";
        QueuePreset = Presets.FirstOrDefault(preset => preset.Id == queuePresetId) ?? defaultPreset;
        SelectedPreset = Presets.FirstOrDefault(preset => preset.Id == _editingPresetId);
    }

    private static string NormalizeFolder(string path) =>
        string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(path.Trim());

    private void Change(Action action)
    {
        if (IsBusy)
            return;
        try { action(); }
        catch (Exception ex) { Status = ex.Message; }
    }

    private Task RunAsync(Func<IProgress<string>, CancellationToken, Task> action)
    {
        if (IsBusy)
            return _operation;
        _operation = ExecuteAsync(action);
        return _operation;
    }

    private async Task ExecuteAsync(Func<IProgress<string>, CancellationToken, Task> action)
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        IsBusy = true;
        var progress = new Progress<string>(value =>
        {
            if (ReferenceEquals(_cancellation, cancellation))
                Status = value;
        });
        try { await action(progress, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Status = "操作已停止。"; }
        catch (Exception ex) { Status = ex.Message; }
        finally
        {
            _cancellation = null;
            IsBusy = false;
        }
    }
}

public sealed partial class IqiyiQueueRow(IqiyiQueueItem item, string accountName) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(TypeText))]
    [NotifyPropertyChangedFor(nameof(HasReceipt))]
    [NotifyPropertyChangedFor(nameof(Precheck))]
    [NotifyPropertyChangedFor(nameof(Form))]
    [NotifyPropertyChangedFor(nameof(Package))]
    [NotifyPropertyChangedFor(nameof(Text))]
    [NotifyPropertyChangedFor(nameof(Poster))]
    private IqiyiQueueItem _item = item;

    [ObservableProperty] private bool _isChecked;

    public string TypeText => Item.Fields.DramaType == IqiyiDramaType.ShortDrama ? "短剧" : "漫剧";
    public string AccountName { get; } = accountName;
    public IqiyiStepDisplay Precheck => new(Item.StepResults.Precheck);
    public IqiyiStepDisplay Form => new(Item.StepResults.Form);
    public IqiyiStepDisplay Package => new(Item.StepResults.Package);
    public IqiyiStepDisplay Text => new(Item.StepResults.Get(IqiyiStep.AiText), Item.AiText?.Review == IqiyiReviewStatus.Pending);
    public IqiyiStepDisplay Poster => new(Item.StepResults.Get(IqiyiStep.AiPoster), Item.AiPoster?.Review == IqiyiReviewStatus.Pending);
    public bool HasReceipt => Item.Receipt is not null;
    public string StatusText => Item.Status switch
    {
        IqiyiQueueStatus.Checking => "预检中",
        IqiyiQueueStatus.Preparing => "准备中",
        IqiyiQueueStatus.Exporting => "导出中",
        IqiyiQueueStatus.NeedsAttention => "待处理",
        IqiyiQueueStatus.Stopped => "已停止",
        IqiyiQueueStatus.Ready => "待后台上传",
        _ => Item.StepResults.Form.Status == IqiyiStepStatus.Done ? "待导出" :
            Item.StepResults.Precheck.Status == IqiyiStepStatus.Done ? "预检通过" : "待执行"
    };

    public bool MatchesFilter(int filter, string search)
    {
        var matchesStatus = filter switch
        {
            1 => Item.Status == IqiyiQueueStatus.Pending || Item.IsRunning,
            2 => Item.Status is IqiyiQueueStatus.NeedsAttention or IqiyiQueueStatus.Stopped,
            3 => Item.Status == IqiyiQueueStatus.Ready,
            _ => true
        };
        return matchesStatus && (search.Length == 0 ||
            new[] { Item.OriginalTitle, Item.Fields.Title, Item.Preset?.Name, AccountName, StatusText, Item.Message }
                .Any(value => value?.Contains(search, StringComparison.OrdinalIgnoreCase) == true));
    }
}

public sealed record IqiyiStepDisplay(IqiyiStepResult Result, bool AwaitingReview = false)
{
    public bool IsDone => Result.Status == IqiyiStepStatus.Done;
    public bool IsRunning => Result.Status == IqiyiStepStatus.Running;
    public bool NeedsAttention => Result.Status == IqiyiStepStatus.Attention || AwaitingReview;

    public string Text => AwaitingReview ? "待确认" : Result.Status switch
    {
        IqiyiStepStatus.Running => "进行中",
        IqiyiStepStatus.Done => "已完成",
        IqiyiStepStatus.Attention => "待处理",
        IqiyiStepStatus.Stopped => "已停止",
        _ => "待执行"
    };
}
