using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

public sealed class QueueAccountActivityTests
{
    [Fact]
    public void Full_quota_badge_overrides_waiting_state_until_the_next_business_day()
    {
        var account = new AccountItemViewModel(new TikTokAccountProfile())
        {
            QueueActivity = WorkspaceQueueActivity.WaitingForProjectSlot,
            TodayUploadCount = 5,
            QuotaReachedText = "已达上限 5/5",
        };

        Assert.True(account.HasQueueActivity);
        Assert.True(account.IsQuotaReached);
        Assert.Equal("已达上限 5/5", account.QueueActivityText);
        var notices = new List<string?>();
        account.PropertyChanged += (_, args) => notices.Add(args.PropertyName);

        account.QuotaReachedText = "";
        Assert.False(account.IsQuotaReached);
        Assert.Contains(nameof(AccountItemViewModel.IsQuotaReached), notices);
        Assert.Equal("等名额", account.QueueActivityText);
    }

    [Fact]
    public void Waiting_requires_all_runnable_projects_to_be_blocked_and_none_active()
    {
        var first = new QueueProjectItem { Enabled = true };
        var second = new QueueProjectItem { Enabled = true };
        var uncheckedProject = new QueueProjectItem { Enabled = false };
        var pending = new[] { first, second, uncheckedProject };
        var blocked = new HashSet<QueueProjectItem> { first };

        Assert.False(QueueWorkerRunner.IsQueueWaitingForProjectSlot(false, pending, blocked));
        blocked.Add(second);
        Assert.True(QueueWorkerRunner.IsQueueWaitingForProjectSlot(false, pending, blocked));
        Assert.False(QueueWorkerRunner.IsQueueWaitingForProjectSlot(true, pending, blocked));
        Assert.False(QueueWorkerRunner.IsQueueWaitingForProjectSlot(false, [uncheckedProject], blocked));
        Assert.False(QueueWorkerRunner.IsQueueWaitingForProjectSlot(false, [], blocked));
    }

    [Theory]
    [InlineData(WorkspaceQueueActivity.WaitingForProjectSlot, "等名额")]
    [InlineData(WorkspaceQueueActivity.Running, "执行中")]
    [InlineData(WorkspaceQueueActivity.ManualIntervention, "待处理")]
    public void Account_badge_displays_activity_and_clears_when_the_queue_finishes(
        WorkspaceQueueActivity activity, string label)
    {
        var account = new AccountItemViewModel(new TikTokAccountProfile());
        var notices = new List<string?>();
        account.PropertyChanged += (_, args) => notices.Add(args.PropertyName);

        account.QueueActivity = activity;

        Assert.True(account.HasQueueActivity);
        Assert.Equal(label, account.QueueActivityText);
        Assert.Contains(nameof(AccountItemViewModel.HasQueueActivity), notices);
        Assert.Contains(nameof(AccountItemViewModel.QueueActivityText), notices);
        Assert.Contains(nameof(AccountItemViewModel.QueueActivityBrush), notices);

        account.QueueActivity = WorkspaceQueueActivity.Idle;

        Assert.False(account.HasQueueActivity);
        Assert.Empty(account.QueueActivityText);
    }
}
