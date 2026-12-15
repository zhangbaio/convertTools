using System.Collections.ObjectModel;
using System.Collections.Specialized;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Ui.Common;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

public sealed class QueueAccountActivityTests
{
    [Fact]
    public void Xinge_quota_is_displayed_separately_from_platform_status_and_queue_activity()
    {
        var account = new AccountItemViewModel(new TikTokAccountProfile())
        {
            QueueActivity = WorkspaceQueueActivity.Running,
            XingeQuotaReachedText = "XINGE 派单额度已满 1/1",
        };
        Assert.True(account.HasXingeQuotaReached);
        Assert.False(account.IsQuotaReached);
        Assert.Equal("执行中", account.QueueActivityText);

        account.QuotaReachedText = "TikTok 已达上限";
        Assert.True(account.IsQuotaReached);
        Assert.Equal("TikTok 已达上限 · 执行中", account.QueueActivityText);
        Assert.Equal("XINGE 派单额度已满 1/1", account.XingeQuotaReachedText);
    }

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
    public void Replacing_account_profile_preserves_the_current_status_row()
    {
        var row = new AccountItemViewModel(new TikTokAccountProfile { Id = "account-a", Name = "Previous" })
        {
            Status = AccountStatus.Online,
            QueueActivity = WorkspaceQueueActivity.Running,
            QuotaReachedText = "已达上限",
            TodayUploadCount = 2,
        };
        var latest = new TikTokAccountProfile { Id = "account-a", Name = "Renamed" };
        row.ReplaceProfile(latest);

        Assert.Same(latest, row.Model);
        Assert.Equal("Renamed", row.Name);
        Assert.Equal(AccountStatus.Online, row.Status);
        Assert.Equal("已达上限 · 执行中", row.QueueActivityText);
        Assert.Equal(2, row.TodayUploadCount);
        row.QueueActivity = WorkspaceQueueActivity.Idle;
        Assert.Equal("已达上限", row.QueueActivityText);
    }

    [Fact]
    public void Refreshing_sidebar_membership_reuses_existing_rows_without_a_collection_reset()
    {
        var current = new AccountItemViewModel(new TikTokAccountProfile { Id = "current" })
        {
            QuotaReachedText = "已达上限",
        };
        var removed = new AccountItemViewModel(new TikTokAccountProfile { Id = "removed" });
        var added = new AccountItemViewModel(new TikTokAccountProfile { Id = "added" });
        var rows = new ObservableCollection<AccountItemViewModel> { current, removed };
        var changes = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, args) => changes.Add(args.Action);

        SidebarListState.UpdateRows(rows, [current, removed]);
        Assert.Empty(changes);

        SidebarListState.UpdateRows(rows, [current, added]);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add }, changes);
        Assert.Same(current, rows[0]);
        Assert.Equal("已达上限", rows[0].QueueActivityText);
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
