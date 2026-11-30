using PublisherShared.Scheduling;
using TikTokPublisher.Core.Queue;
using Xunit;

namespace TikTokPublisher.Core.Tests;

public class TikTokDispatchQueueSchedulerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DispatchBatchMakesAllAccountsVisibleBeforeTakingAnyStart(bool roundRobin)
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        var root = Path.Combine(Path.GetTempPath(), "tiktok-batch-test");
        var accounts = new[] { "a", "b", "c", "d" };

        using (scheduler.BeginImportBatch())
        {
            foreach (var (account, order) in accounts.Select((account, index) => (account, index)))
            {
                var workspace = Path.Combine(root, account);
                var dirs = Enumerable.Range(1, 5).Select(index => Path.Combine(workspace, $"drama-{index}")).ToArray();
                scheduler.Note(workspace, account, order, dirs);
                Assert.Equal(5, scheduler.PendingProjectDirs(workspace).Count);
                Assert.Empty(scheduler.Take(1, roundRobin));
            }
            Assert.Equal(accounts, scheduler.WaitingAccounts().Select(item => item.AccountId));
        }

        var first = Assert.Single(scheduler.Take(1, roundRobin));
        Assert.Equal("a", first.AccountId);
        Assert.Equal(roundRobin ? 1 : 5, first.ProjectDirs.Count);
        Assert.Empty(scheduler.Take(1, roundRobin));
        Assert.All(accounts.Skip(1), account => Assert.Equal(5, scheduler.PendingProjectDirs(Path.Combine(root, account)).Count));
        scheduler.ClearPending(first.Workspace);
        scheduler.Complete(first.Workspace);
        Assert.Equal(new[] { "b", "c", "d" }, scheduler.WaitingAccounts().Select(item => item.AccountId));
        Assert.Equal("b", Assert.Single(scheduler.Take(1, roundRobin)).AccountId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Existing_failures_get_the_next_slot_without_blocking_another_account(bool roundRobin)
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        var a = Path.Combine(Path.GetTempPath(), "retry-account-a");
        var b = Path.Combine(Path.GetTempPath(), "retry-account-b");
        var fresh = Path.Combine(a, "fresh");
        var failed = Path.Combine(a, "failed");
        var other = Path.Combine(b, "fresh");

        scheduler.Note(a, "a", 0, [fresh, failed]);
        scheduler.Note(a, "a", 0, [failed], retry: true);
        scheduler.Note(b, "b", 1, [other]);
        Assert.False(scheduler.RetryProjects(a)[failed]);

        var starts = scheduler.Take(2, roundRobin);
        Assert.Equal(failed, Assert.Single(starts[0].ProjectDirs));
        Assert.Equal(other, Assert.Single(starts[1].ProjectDirs));
        Assert.True(scheduler.RetryProjects(a)[failed]);
        scheduler.Complete(a);
        Assert.Empty(scheduler.RetryProjects(a));
        Assert.Equal(fresh, Assert.Single(Assert.Single(scheduler.Take(2, roundRobin)).ProjectDirs));
    }

    [Fact]
    public void Ready_account_can_register_while_a_preparing_account_is_still_running()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        var root = Path.Combine(Path.GetTempPath(), "dispatch-upload-priority");
        var first = Path.Combine(root, "first");
        var second = Path.Combine(root, "second");
        var third = Path.Combine(root, "third");
        var ready = Path.Combine(third, "ready");
        scheduler.Note(first, "first", 0, [Path.Combine(first, "current")]);
        Assert.Equal("first", Assert.Single(scheduler.Take(1, roundRobin: false)).AccountId);
        scheduler.Note(second, "second", 1, [Path.Combine(second, "needs-preparation")]);
        scheduler.Note(third, "third", 2, [Path.Combine(third, "needs-preparation"), ready]);

        var priority = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ready };
        var next = Assert.Single(scheduler.Take(1, roundRobin: false, uploadReadyDirs: priority));
        Assert.Equal("third", next.AccountId);
        Assert.Equal(ready, Assert.Single(next.ProjectDirs));
        Assert.True(next.SingleDrama);
        Assert.Empty(scheduler.Take(1, roundRobin: false, uploadReadyDirs: priority));
        Assert.NotEmpty(scheduler.PendingProjectDirs(third));
    }

    [Fact]
    public void AccountOrderStartsSeveralQueuesInAccountOrderAndReusesFreedCapacity()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        scheduler.Note(@"D:\a", "a", 0, [@"D:\a\1", @"D:\a\2"]);
        scheduler.Note(@"D:\b", "b", 1, [@"D:\b\1"]);
        scheduler.Note(@"D:\c", "c", 2, [@"D:\c\1"]);

        var first = scheduler.Take(2, roundRobin: false);
        Assert.Equal(new[] { "a", "b" }, first.Select(start => start.AccountId));
        Assert.Equal(2, first[0].ProjectDirs.Count);
        Assert.Empty(scheduler.Take(2, roundRobin: false));

        scheduler.Complete(first[1].Workspace);
        Assert.Equal("c", Assert.Single(scheduler.Take(2, roundRobin: false)).AccountId);
    }

    [Fact]
    public void AccountOrderCanStartAnotherAccountWhileTheFirstUsesOneGlobalSlot()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        var slots = new QueueProjectSlotCoordinator();
        slots.Configure(4, QueueProjectSlotCoordinator.AccountOrderMode);
        scheduler.Note(@"D:\a", "a", 0, [@"D:\a\1"]);
        Assert.Equal("a", Assert.Single(scheduler.Take(4, roundRobin: false)).AccountId);
        Assert.True(slots.TryAcquire("a", 0));

        scheduler.Note(@"D:\b", "b", 1, [@"D:\b\1", @"D:\b\2", @"D:\b\3", @"D:\b\4", @"D:\b\5"]);
        var second = Assert.Single(scheduler.Take(4, roundRobin: false));
        Assert.Equal("b", second.AccountId);
        Assert.Equal(5, second.ProjectDirs.Count);

        Assert.True(slots.TryAcquire("b", 1));
        Assert.True(slots.TryAcquire("b", 1));
        Assert.True(slots.TryAcquire("b", 1));
        Assert.False(slots.TryAcquire("b", 1));
        Assert.Equal(1, slots.ActiveFor("a"));
        Assert.Equal(4, slots.ActiveCount);
    }

    [Fact]
    public void AnotherAccountStartsWhenTheRunningWorkspaceIsCoolingDown()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        scheduler.Note(@"D:\a", "a", 0, [@"D:\a\1", @"D:\a\2"]);
        scheduler.Note(@"D:\b", "b", 1, [@"D:\b\1"]);

        var first = Assert.Single(scheduler.Take(1, roundRobin: true));
        Assert.Empty(scheduler.Take(1, roundRobin: true));

        var cooling = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first.Workspace };
        Assert.Equal("b", Assert.Single(scheduler.Take(1, roundRobin: true, coolingWorkspaces: cooling)).AccountId);
        Assert.Single(scheduler.PendingProjectDirs(first.Workspace));
    }

    [Fact]
    public void RoundRobinKeepsOneDramaOnEachStartedAccount()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        scheduler.Note(@"D:\a", "a", 0, [@"D:\a\1", @"D:\a\2"]);
        scheduler.Note(@"D:\b", "b", 1, [@"D:\b\1", @"D:\b\2"]);
        scheduler.Note(@"D:\c", "c", 2, [@"D:\c\1"]);

        var first = scheduler.Take(2, roundRobin: true);
        Assert.Equal(2, first.Count);
        Assert.All(first, start => Assert.Single(start.ProjectDirs));
        Assert.Equal("a", first[0].AccountId);
        Assert.Equal("b", first[1].AccountId);

        scheduler.Complete(first[0].Workspace);
        var second = scheduler.Take(2, roundRobin: true);
        Assert.Equal("c", second[0].AccountId);
        Assert.Single(second[0].ProjectDirs);
    }

    [Fact]
    public void DropPendingRemovesDramasAlreadyHandedToTheRunningQueue()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        scheduler.Note(@"D:\a", "a", 0, [@"D:\a\1", @"D:\a\2", @"D:\a\3"]);

        scheduler.DropPending(@"D:\a", [@"D:\a\2", @"D:\a\3"]);
        var started = scheduler.Take(4, roundRobin: false);
        Assert.Single(started);
        Assert.Equal(new[] { Path.GetFullPath(@"D:\a\1") }, started[0].ProjectDirs.Select(Path.GetFullPath));
    }

    [Fact]
    public void ClearPendingStopsTheRestFromStartingAfterManualStop()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        scheduler.Note(@"D:\a", "a", 0, [@"D:\a\1", @"D:\a\2"]);
        var started = scheduler.Take(4, roundRobin: true);
        Assert.Single(started[0].ProjectDirs);

        scheduler.ClearPending(@"D:\a");
        scheduler.Complete(started[0].Workspace);
        Assert.Empty(scheduler.Take(4, roundRobin: true));
    }

    [Fact]
    public void BusyAccountIsSkippedSoTheNextOneCanStart()
    {
        var scheduler = new TikTokDispatchQueueScheduler();
        scheduler.Note(@"D:\a", "a", 0, [@"D:\a\1"]);
        scheduler.Note(@"D:\b", "b", 1, [@"D:\b\1"]);

        var started = scheduler.Take(4, roundRobin: false, workspace => workspace.EndsWith("a", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("b", started[0].AccountId);

        scheduler.Restore(started[0].Workspace, started[0].ProjectDirs);
        var again = scheduler.Take(4, roundRobin: false);
        Assert.Equal("a", again[0].AccountId);
    }
}
