using PublisherShared.Scheduling;
using FluentAssertions;
using TikTokPublisher.Core.Queue;

namespace TikTokPublisher.Core.Tests;

public sealed class QueueProjectSlotCoordinatorTests
{
    private readonly object _runnerA = new();
    private readonly object _runnerB = new();

    [Fact]
    public void AccountOrder_FirstAccountUsesAllSlotsWhileItHasWaitingDramas()
    {
        var slots = new QueueProjectSlotCoordinator();
        slots.Configure(4, QueueProjectSlotCoordinator.AccountOrderMode);
        slots.SetDemand(_runnerA, [new QueueProjectSlotDemand("A", 0, 5)]);
        slots.SetDemand(_runnerB, [new QueueProjectSlotDemand("B", 1, 5)]);

        slots.TryAcquire("B", 1).Should().BeFalse();
        for (var i = 0; i < 4; i++)
            slots.TryAcquire("A", 0).Should().BeTrue();
        slots.TryAcquire("A", 0).Should().BeFalse();

        slots.Release("A");
        slots.SetDemand(_runnerA, [new QueueProjectSlotDemand("A", 0, 1)]);
        slots.TryAcquire("B", 1).Should().BeFalse();
        slots.TryAcquire("A", 0).Should().BeTrue();
    }

    [Fact]
    public void AccountOrder_NextAccountGetsSlotsTheFirstCannotUse()
    {
        var slots = new QueueProjectSlotCoordinator();
        slots.Configure(4, QueueProjectSlotCoordinator.AccountOrderMode);
        slots.SetDemand(_runnerA, [new QueueProjectSlotDemand("A", 0, 2)]);
        slots.SetDemand(_runnerB, [new QueueProjectSlotDemand("B", 1, 5)]);
        slots.TryAcquire("A", 0).Should().BeTrue();
        slots.TryAcquire("A", 0).Should().BeTrue();

        slots.SetDemand(_runnerA, []);
        slots.TryAcquire("B", 1).Should().BeTrue();
        slots.TryAcquire("B", 1).Should().BeTrue();
        slots.TryAcquire("B", 1).Should().BeFalse();
        slots.ActiveCount.Should().Be(4);
    }

    [Fact]
    public void AccountOrder_EarlierAccountAtItsProjectConcurrencyDoesNotBlockLaterAccount()
    {
        var slots = new QueueProjectSlotCoordinator();
        slots.Configure(4, QueueProjectSlotCoordinator.AccountOrderMode);
        slots.SetDemand(_runnerA, [new QueueProjectSlotDemand("A", 0, 2)]);
        slots.SetDemand(_runnerB, [new QueueProjectSlotDemand("B", 1, 5)]);

        slots.TryAcquire("A", 0).Should().BeTrue();
        slots.TryAcquire("A", 0).Should().BeTrue();
        slots.TryAcquire("B", 1).Should().BeFalse();
        slots.SetDemand(_runnerA, []);
        slots.TryAcquire("B", 1).Should().BeTrue();
    }

    [Fact]
    public void RoundRobin_GivesSlotToAccountHoldingFewer()
    {
        var slots = new QueueProjectSlotCoordinator();
        slots.Configure(4, QueueProjectSlotCoordinator.RoundRobinMode);
        slots.SetDemand(_runnerA, [new QueueProjectSlotDemand("A", 0, 5)]);
        slots.SetDemand(_runnerB, [new QueueProjectSlotDemand("B", 1, 5)]);

        slots.TryAcquire("A", 0).Should().BeTrue();
        slots.TryAcquire("A", 0).Should().BeFalse();
        slots.TryAcquire("B", 1).Should().BeTrue();
        slots.TryAcquire("A", 0).Should().BeTrue();
    }

    [Fact]
    public void ServerDispatchMode_FillFirstUsesAccountOrderAndBlankUsesRoundRobin()
    {
        QueueProjectSlotCoordinator.SlotModeForServer("fill_first")
            .Should().Be(QueueProjectSlotCoordinator.AccountOrderMode);
        QueueProjectSlotCoordinator.ServerUsesRoundRobin("fill_first").Should().BeFalse();
        QueueProjectSlotCoordinator.SlotModeForServer("")
            .Should().Be(QueueProjectSlotCoordinator.RoundRobinMode);
        QueueProjectSlotCoordinator.SlotModeForServer("round_robin")
            .Should().Be(QueueProjectSlotCoordinator.RoundRobinMode);
        QueueProjectSlotCoordinator.NormalizeServerDispatchMode("unknown").Should().Be("");
    }

    [Fact]
    public void ClearDemand_StopsBlockingOtherAccounts()
    {
        var slots = new QueueProjectSlotCoordinator();
        slots.Configure(2, QueueProjectSlotCoordinator.AccountOrderMode);
        slots.SetDemand(_runnerA, [new QueueProjectSlotDemand("A", 0, 3)]);
        slots.TryAcquire("B", 1).Should().BeFalse();

        slots.ClearDemand(_runnerA);
        slots.TryAcquire("B", 1).Should().BeTrue();
    }

    [Fact]
    public void A_project_using_its_slot_for_dedup_does_not_take_the_ready_projects_upload_slot()
    {
        var projects = new QueueProjectSlotCoordinator();
        projects.Configure(2, QueueProjectSlotCoordinator.RoundRobinMode);
        var uploads = new UploadSlotCoordinator();
        uploads.Configure(1);

        projects.TryAcquire("dedup-account", 0).Should().BeTrue();
        projects.TryAcquire("ready-account", 1).Should().BeTrue();
        uploads.SetReady(_runnerA, [new UploadReadyDemand("ready-account", 1)]);

        uploads.TryAcquire("ready-account").Should().BeTrue();
        projects.ActiveFor("dedup-account").Should().Be(1);
        uploads.ActiveFor("dedup-account").Should().Be(0);
    }

    [Fact]
    public void Ready_upload_has_first_claim_on_the_next_project_slot_across_accounts()
    {
        var projects = new QueueProjectSlotCoordinator();
        projects.Configure(1, QueueProjectSlotCoordinator.AccountOrderMode);
        var uploads = new UploadSlotCoordinator();
        uploads.Configure(1);
        projects.SetDemand(_runnerA, [new("prepare", 0, 2)]);
        projects.TryAcquire("prepare", 0, uploads).Should().BeTrue();
        projects.SetDemand(_runnerB, [new("upload", 1, 1, ReadyToUpload: true)]);

        projects.TryAcquireForUpload("upload", 1, uploads).Should().Be(UploadAdmission.WaitingForProjectSlot);
        projects.ActiveFor("prepare").Should().Be(1);
        uploads.ActiveCount.Should().Be(0);

        projects.Release("prepare");
        projects.TryAcquire("prepare", 0, uploads).Should().BeFalse();
        projects.TryAcquireForUpload("upload", 1, uploads).Should().Be(UploadAdmission.Acquired);
        uploads.ActiveFor("upload").Should().Be(1);
        projects.ActiveFor("upload").Should().Be(1);
    }

    [Fact]
    public void Full_upload_slots_do_not_block_preparation()
    {
        var projects = new QueueProjectSlotCoordinator();
        projects.Configure(2, QueueProjectSlotCoordinator.AccountOrderMode);
        var uploads = new UploadSlotCoordinator();
        uploads.Configure(1);
        projects.TryAcquireForUpload("already-uploading", 0, uploads).Should().Be(UploadAdmission.Acquired);
        projects.SetDemand(_runnerB, [new("ready", 1, 1, ReadyToUpload: true)]);
        projects.SetDemand(_runnerA, [new("prepare", 2, 1)]);

        projects.TryAcquireForUpload("ready", 1, uploads).Should().Be(UploadAdmission.WaitingForUploadSlot);
        projects.TryAcquire("prepare", 2, uploads).Should().BeTrue();
    }

    [Fact]
    public void UploadSlots_SameAccountFillsRemainingCapacityBeforeAnotherBrowser()
    {
        var uploads = new UploadSlotCoordinator();
        uploads.Configure(2);
        uploads.SetReady(_runnerA, [new UploadReadyDemand("A", 2)]);
        uploads.TryAcquire("A").Should().BeTrue();
        uploads.SetReady(_runnerA, [new UploadReadyDemand("A", 1)]);
        uploads.TryAcquire("B").Should().BeFalse();
        uploads.TryAcquire("A").Should().BeTrue();
        uploads.TryAcquire("B").Should().BeFalse();

        uploads.Release("A");
        uploads.SetReady(_runnerA, []);
        uploads.TryAcquire("B").Should().BeTrue();
    }

    [Fact]
    public void UploadSlots_DoesNotHoldASlotForAnAccountThatIsNotReady()
    {
        var uploads = new UploadSlotCoordinator();
        uploads.Configure(2);
        uploads.SetReady(_runnerA, [new UploadReadyDemand("A", 1)]);
        uploads.TryAcquire("A").Should().BeTrue();
        uploads.SetReady(_runnerA, []);
        uploads.TryAcquire("B").Should().BeTrue();
    }
}
