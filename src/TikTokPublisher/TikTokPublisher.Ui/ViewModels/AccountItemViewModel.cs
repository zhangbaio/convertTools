using Avalonia.Media;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class AccountItemViewModel : ViewModelBase
{
    private static readonly IBrush QueueRunningBrush = Brush.Parse("#117046");
    private static readonly IBrush QueueWaitingBrush = Brush.Parse("#955800");
    private static readonly IBrush QueueAttentionBrush = Brush.Parse("#B52934");

    public TikTokAccountProfile Model { get; private set; }

    public AccountItemViewModel(TikTokAccountProfile model)
    {
        Model = model;
        _name = model.Name;
        _status = model.Status;
    }

    [ObservableProperty] private string _name;
    [ObservableProperty] private AccountStatus _status;
    [ObservableProperty] private int _todayUploadCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQueueActivity), nameof(QueueActivityText), nameof(QueueActivityBrush))]
    private WorkspaceQueueActivity _queueActivity;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQuotaReached), nameof(HasQueueActivity), nameof(QueueActivityText), nameof(QueueActivityBrush))]
    private string _quotaReachedText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasXingeQuotaReached))]
    private string _xingeQuotaReachedText = "";

    public bool IsQuotaReached => QuotaReachedText.Length > 0;
    public bool HasXingeQuotaReached => XingeQuotaReachedText.Length > 0;

    public bool HasQueueActivity => IsQuotaReached || QueueActivity != WorkspaceQueueActivity.Idle;

    public string QueueActivityText => IsQuotaReached
        ? QueueActivity == WorkspaceQueueActivity.Running ? $"{QuotaReachedText} · 执行中" : QuotaReachedText
        : ActivityText;

    private string ActivityText => QueueActivity switch
    {
        WorkspaceQueueActivity.Running => "执行中",
        WorkspaceQueueActivity.WaitingForProjectSlot => "等名额",
        WorkspaceQueueActivity.WaitingForReadyUploadProjectSlot => "等项目名额",
        WorkspaceQueueActivity.WaitingForUploadSlot => "等上传槽位",
        WorkspaceQueueActivity.WaitingForDownloadRateLimit => "等片源",
        WorkspaceQueueActivity.ManualIntervention => "待处理",
        _ => "",
    };

    public IBrush QueueActivityBrush => IsQuotaReached ? QueueRunningBrush : QueueActivity switch
    {
        WorkspaceQueueActivity.Running => QueueRunningBrush,
        WorkspaceQueueActivity.WaitingForProjectSlot or WorkspaceQueueActivity.WaitingForDownloadRateLimit or
            WorkspaceQueueActivity.WaitingForReadyUploadProjectSlot or WorkspaceQueueActivity.WaitingForUploadSlot => QueueWaitingBrush,
        WorkspaceQueueActivity.ManualIntervention => QueueAttentionBrush,
        _ => Brushes.Transparent,
    };

    public string Id => Model.Id;
    public string DisplayName => Model.DisplayName;
    public string SidebarNickname =>
        new[] { Model.TiktokAccountNickname, Name }.Select(value => (value ?? "").Trim())
            .FirstOrDefault(value => value.Length > 0 && !value.Contains('@') &&
                                     !string.Equals(value, LoginEmail, StringComparison.OrdinalIgnoreCase))
        ?? "未命名账号";

    public string LoginEmail =>
        Model.ResolveTikTokAccountName();

    public string Subtitle =>
        !string.IsNullOrWhiteSpace(LoginEmail) ? LoginEmail : Id;

    public string StatusText => Status switch
    {
        AccountStatus.Online => "在线",
        AccountStatus.LoggingIn => "登录中",
        _ => "离线",
    };

    partial void OnNameChanged(string value)
    {
        Model.Name = value;
        OnPropertyChanged(nameof(SidebarNickname));
    }

    partial void OnStatusChanged(AccountStatus value)
    {
        Model.Status = value;
        OnPropertyChanged(nameof(StatusText));
    }

    internal void ReplaceProfile(TikTokAccountProfile profile)
    {
        profile.Status = Status;
        Model = profile;
        RefreshFromModel();
    }

    public void RefreshFromModel()
    {
        Name = Model.Name;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(SidebarNickname));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(LoginEmail));
        OnPropertyChanged(nameof(StatusText));
    }
}
