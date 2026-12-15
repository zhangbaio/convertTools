using System.Collections.Concurrent;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouLiveProjectQueueTests
{
    [Fact]
    public async Task AppendsAfterExistingWorkAndSkipsDuplicatesBeforeAndAfterCompletion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new KuaishouLiveProjectQueue<string>(["A", "B"], value => value, timeout.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<(string, int, bool)>();
        var run = queue.RunAsync(1, async (name, index, appended, ct) =>
        {
            seen.Add((name, index, appended));
            if (index != 0)
                return;

            started.TrySetResult();
            await release.Task.WaitAsync(ct);
        });

        try
        {
            await started.Task.WaitAsync(timeout.Token);
            Assert.Equal(new[] { "C", "D" }, queue.TryAppend(["a", "C", "c", "D"]));
            Assert.Equal(4, queue.ProjectCount);
        }
        finally
        {
            release.TrySetResult();
            await run.WaitAsync(timeout.Token);
        }

        Assert.Equal(new[] { ("A", 0, false), ("B", 1, false), ("C", 2, true), ("D", 3, true) }, seen);
        Assert.Empty(queue.TryAppend(["E"]));
    }

    [Fact]
    public async Task IdleWorkerStartsAppendedProjectWhileOriginalIsStillRunning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new KuaishouLiveProjectQueue<string>(["first"], value => value, timeout.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appendedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = queue.RunAsync(2, async (_, _, appended, ct) =>
        {
            if (appended)
            {
                appendedStarted.TrySetResult();
                return;
            }

            started.TrySetResult();
            await release.Task.WaitAsync(ct);
        });

        try
        {
            await started.Task.WaitAsync(timeout.Token);
            Assert.Single(queue.TryAppend(["second"]));
            await appendedStarted.Task.WaitAsync(timeout.Token);
            Assert.False(run.IsCompleted);
            queue.StopAccepting();
            Assert.Empty(queue.TryAppend(["third"]));
        }
        finally
        {
            release.TrySetResult();
            await run.WaitAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task CancellationClosesAdmissionAndDoesNotStartWaitingProjects()
    {
        using var cancellation = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new KuaishouLiveProjectQueue<string>(["active"], value => value, cancellation.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<string>();
        var run = queue.RunAsync(1, async (name, _, _, ct) =>
        {
            seen.Enqueue(name);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });

        try
        {
            await started.Task.WaitAsync(timeout.Token);
            Assert.Single(queue.TryAppend(["waiting"]));
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(timeout.Token));
        }

        Assert.Empty(queue.TryAppend(["after stop"]));
        Assert.Equal(new[] { "active" }, seen);
    }
}
