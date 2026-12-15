using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouProjectQueueTests
{
    [Theory]
    [InlineData(0, 4)]
    [InlineData(-2, 4)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(5, 5)]
    [InlineData(6, 6)]
    [InlineData(12, 12)]
    [InlineData(13, 12)]
    public void NormalizeParallelism_UsesGlobalProjectRange(int configured, int expected) =>
        Assert.Equal(expected, KuaishouProjectQueue.NormalizeParallelism(configured));

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    public async Task RunAsync_OverlapsProjectsUpToParallelism(int capacity)
    {
        var active = 0;
        var max = 0;
        var overlap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = KuaishouProjectQueue.RunAsync(capacity, capacity, async (_, _) =>
        {
            var now = Interlocked.Increment(ref active);
            UpdateMax(ref max, now);
            if (Volatile.Read(ref active) >= capacity)
                overlap.TrySetResult();
            try
            {
                await overlap.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await release.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }, CancellationToken.None);

        await overlap.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(capacity, Volatile.Read(ref max));
        release.TrySetResult();
        await run;
    }

    [Fact]
    public async Task RunAsync_StartsFromTheTopOfTheList()
    {
        var started = new int[6];
        var count = 0;
        await KuaishouProjectQueue.RunAsync(6, 3, async (index, _) =>
        {
            started[index] = Interlocked.Increment(ref count);
            await Task.Delay(40);
        }, CancellationToken.None);

        Assert.All(started, value => Assert.NotEqual(0, value));
        Assert.True(started.Take(3).Max() < started.Skip(3).Min());
    }

    [Fact]
    public async Task RunAsync_ParallelismOneRunsProjectsOneAfterAnother()
    {
        var active = 0;
        var max = 0;
        await KuaishouProjectQueue.RunAsync(3, 1, async (_, _) =>
        {
            var now = Interlocked.Increment(ref active);
            UpdateMax(ref max, now);
            await Task.Delay(20);
            Interlocked.Decrement(ref active);
        }, CancellationToken.None);

        Assert.Equal(1, max);
    }

    [Fact]
    public async Task RunAsync_CancellationDoesNotStartProjectsStillWaiting()
    {
        using var cts = new CancellationTokenSource();
        var started = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KuaishouProjectQueue.RunAsync(3, 1, async (index, token) =>
            {
                Interlocked.Increment(ref started);
                if (index == 0)
                {
                    cts.Cancel();
                    await Task.Delay(Timeout.Infinite, token);
                }
            }, cts.Token));

        Assert.Equal(1, started);
    }

    [Fact]
    public async Task UploadSlot_AllowsOnlyOneUploadAtATime()
    {
        var slot = new KuaishouUploadSlot();
        var active = 0;
        var max = 0;
        var firstHolding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = 0;

        var first = Task.Run(async () =>
        {
            using var lease = await slot.AcquireAsync(CancellationToken.None);
            var now = Interlocked.Increment(ref active);
            UpdateMax(ref max, now);
            firstHolding.TrySetResult();
            await releaseFirst.Task;
            Interlocked.Decrement(ref active);
        });

        await firstHolding.Task;
        var second = Task.Run(async () =>
        {
            using var lease = await slot.AcquireAsync(CancellationToken.None);
            Interlocked.Exchange(ref secondEntered, 1);
            var now = Interlocked.Increment(ref active);
            UpdateMax(ref max, now);
            Interlocked.Decrement(ref active);
        });

        await Task.Delay(80);
        Assert.Equal(0, Volatile.Read(ref secondEntered));
        releaseFirst.TrySetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, max);
        Assert.Equal(1, secondEntered);
    }

    [Fact]
    public async Task UploadSlot_TellsTheWaiterWhoHoldsTheBrowser()
    {
        var slot = new KuaishouUploadSlot();
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first = await slot.AcquireAsync(CancellationToken.None, "越界的单身夜");
        var second = slot.AcquireAsync(
            CancellationToken.None,
            "乡厨百味",
            holder =>
            {
                seen.TrySetResult(holder);
                return Task.CompletedTask;
            });

        Assert.Equal("越界的单身夜", await seen.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(second.IsCompleted);

        first.Dispose();
        using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static void UpdateMax(ref int target, int value)
    {
        int observed;
        do
        {
            observed = Volatile.Read(ref target);
            if (value <= observed)
                return;
        }
        while (Interlocked.CompareExchange(ref target, value, observed) != observed);
    }
}
