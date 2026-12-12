using CommunityToolkit.Mvvm.ComponentModel;
using PlatformPublisher.Iqiyi.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class IqiyiWorkspaceViewModel
{
    private IReadOnlyList<IqiyiAccount> _accounts = [];
    private IqiyiAccountScope _scope = IqiyiAccountScope.Unassigned;
    private bool _refreshingAccounts;

    [ObservableProperty] private IReadOnlyList<IqiyiAccountScope> _accountChoices = [];
    [ObservableProperty] private IqiyiAccountScope? _selectedAccountScope;
    [ObservableProperty] private string _accountSearch = "";
    [ObservableProperty] private bool _accountsExpanded = true;

    public IqiyiAccount? ActiveAccount => _scope.Account;
    public bool HasActiveAccount => ActiveAccount is not null;
    public bool CanConfigure => !_scope.IsAll;
    public bool CanImport => CanConfigure && ActiveAccount?.IsEnabled != false;
    public string AccountContext => _scope.IsAll ? "在左侧选择账号后编辑其发布配置。" : $"配置范围 · {_scope.Title}";
    public string? ImportStartDirectory => ActiveAccount is { } account && !string.IsNullOrWhiteSpace(account.ProjectRoot)
        ? account.ProjectRoot : QueuePreset?.ProjectRoot;

    public IReadOnlyList<IqiyiAccountScope> ReassignmentTargets => new[] { IqiyiAccountScope.Unassigned }
        .Concat(_accounts.Where(account => account.IsEnabled).Select(account => new IqiyiAccountScope(account))).ToArray();

    public void SaveAccount(IqiyiAccount account) => Change(() =>
    {
        store.SaveAccount(account);
        SwitchToAccount(account.Id);
        Status = $"已保存账号「{account.Name}」。";
    });

    public void ToggleAccount(IqiyiAccount account) => Change(() =>
    {
        store.SetAccountEnabled(account.Id, !account.IsEnabled);
        SwitchToAccount(account.Id);
        Status = account.IsEnabled ? $"已停用「{account.Name}」。" : $"已启用「{account.Name}」。";
    });

    public void MoveTasks(IReadOnlySet<Guid> ids, IqiyiAccountScope target) => Change(() =>
    {
        queue.Reassign(ids, target.Account?.Id);
        ReloadQueue();
        Status = $"已将勾选任务分配到「{target.Title}」。";
    });

    partial void OnAccountSearchChanged(string value) => BindAccountChoices();

    partial void OnSelectedAccountScopeChanged(IqiyiAccountScope? value)
    {
        if (_refreshingAccounts || value is null || value == _scope)
            return;
        _scope = value;
        RefreshAccountContext();
    }

    private bool InScope(Guid? accountId) => _scope.IsAll || accountId == ActiveAccount?.Id;

    private string AccountName(Guid? accountId) => accountId is { } id
        ? _accounts.FirstOrDefault(account => account.Id == id)?.Name ?? "账号不可用"
        : "未分配";

    private void RefreshAccounts()
    {
        _accounts = store.LoadAccounts();
        if (ActiveAccount is { } previous)
            _scope = _accounts.FirstOrDefault(account => account.Id == previous.Id) is { } found
                ? new(found) : IqiyiAccountScope.Unassigned;
        BindAccountChoices();
        NotifyAccountContext();
    }

    private void SwitchToAccount(Guid id)
    {
        _accounts = store.LoadAccounts();
        _scope = new(_accounts.Single(account => account.Id == id));
        BindAccountChoices();
        RefreshAccountContext();
    }

    private void RefreshAccountContext()
    {
        _editingPresetId = null;
        QueuePreset = null;
        NotifyAccountContext();
        RefreshPresets();
        EditPreset(QueuePreset);
        ReloadQueue();
    }

    private void NotifyAccountContext()
    {
        OnPropertyChanged(nameof(ActiveAccount));
        OnPropertyChanged(nameof(HasActiveAccount));
        OnPropertyChanged(nameof(CanConfigure));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(AccountContext));
    }

    private void BindAccountChoices()
    {
        var query = AccountSearch.Trim();
        _refreshingAccounts = true;
        try
        {
            AccountChoices = new[] { IqiyiAccountScope.All, IqiyiAccountScope.Unassigned }
                .Concat(_accounts.Where(account => account.Id == ActiveAccount?.Id ||
                    account.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    account.PlatformId.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Select(account => new IqiyiAccountScope(account))).ToArray();
            SelectedAccountScope = AccountChoices.FirstOrDefault(scope => scope == _scope);
        }
        finally { _refreshingAccounts = false; }
    }
}

public sealed record IqiyiAccountScope(IqiyiAccount? Account, bool IsAll = false)
{
    public static IqiyiAccountScope All { get; } = new(null, true);
    public static IqiyiAccountScope Unassigned { get; } = new(Account: null);
    public string Title => IsAll ? "全部账号" : Account?.Name ?? "未分配";
    public string Subtitle => Account is { IsEnabled: false } ? "已停用" : Account?.PlatformId ?? "";
    public bool HasSubtitle => Subtitle.Length > 0;
}
