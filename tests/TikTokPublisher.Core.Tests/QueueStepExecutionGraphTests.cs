using PublisherShared.Scheduling;
using FluentAssertions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;

namespace TikTokPublisher.Core.Tests;

[CollectionDefinition("Queue resource scheduler", DisableParallelization = true)]
public sealed class QueueResourceSchedulerCollection { }

[Collection("Queue resource scheduler")]
public sealed class QueueStepExecutionGraphTests
{
    [Fact]
    public void BuildDependencies_Models_Content_FanOut_And_Proof_Join()
    {
        var dependencies = QueueStepExecutionGraph.BuildDependencies(
        [
            QueueStepRegistry.GenerateEpisodeScript,
            QueueStepRegistry.GenerateAiDramaMaterials,
            QueueStepRegistry.GenerateAiScriptOutline,
            QueueStepRegistry.GenerateRoleVector,
            QueueStepRegistry.GenerateProofMaterial,
            QueueStepRegistry.GenerateTimestampCertificate,
        ]);

        dependencies[QueueStepRegistry.GenerateEpisodeScript].Should().BeEmpty();
        dependencies[QueueStepRegistry.GenerateAiDramaMaterials].Should().BeEmpty();
        dependencies[QueueStepRegistry.GenerateAiScriptOutline].Should().BeEmpty();
        dependencies.Should().NotContainKey(QueueStepRegistry.GenerateTimestampCertificate);
        dependencies[QueueStepRegistry.GenerateRoleVector]
            .Should().Equal(QueueStepRegistry.GenerateAiDramaMaterials);
        dependencies[QueueStepRegistry.GenerateProofMaterial].Should().Equal(
            QueueStepRegistry.GenerateEpisodeScript,
            QueueStepRegistry.GenerateAiDramaMaterials,
            QueueStepRegistry.GenerateAiScriptOutline,
            QueueStepRegistry.GenerateRoleVector);
    }

    [Fact]
    public async Task AiTextResourceScheduler_Limits_Concurrency_Across_Projects()
    {
        var running = 0;
        var maximum = 0;
        var tasks = Enumerable.Range(0, 9).Select(_ =>
            QueueWorkloadResourceScheduler.RunAsync(
                QueueWorkloadResource.AiText,
                async () =>
                {
                    var current = Interlocked.Increment(ref running);
                    UpdateMaximum(current);
                    try
                    {
                        await Task.Delay(40);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref running);
                    }
                },
                log: null,
                CancellationToken.None));

        await Task.WhenAll(tasks);

        maximum.Should().Be(QueueProjectSlotCoordinator.DefaultCapacity);

        void UpdateMaximum(int value)
        {
            var observed = Volatile.Read(ref maximum);
            while (value > observed)
            {
                var previous = Interlocked.CompareExchange(ref maximum, value, observed);
                if (previous == observed) return;
                observed = previous;
            }
        }
    }

    [Fact]
    public async Task ResourceScheduler_Applies_Configured_Global_Limit()
    {
        var settings = new ClientSettings { TiktokGlobalProjectConcurrency = 1 };
        QueueWorkloadResourceScheduler.Configure(settings);
        var running = 0;
        var maximum = 0;
        try
        {
            var tasks = Enumerable.Range(0, 4).Select(_ =>
                QueueWorkloadResourceScheduler.RunAsync(
                    QueueWorkloadResource.AiText,
                    async () =>
                    {
                        var current = Interlocked.Increment(ref running);
                        maximum = Math.Max(maximum, current);
                        try { await Task.Delay(25); }
                        finally { Interlocked.Decrement(ref running); }
                    },
                    log: null,
                    CancellationToken.None));
            await Task.WhenAll(tasks);
            maximum.Should().Be(1);
        }
        finally
        {
            QueueWorkloadResourceScheduler.Configure(new ClientSettings());
        }
    }

    [Fact]
    public async Task PosterStep_Uses_Global_Image_Generation_Limit()
    {
        QueueWorkloadResourceScheduler.Configure(new ClientSettings { TiktokGlobalProjectConcurrency = 1 });
        var running = 0;
        var maximum = 0;
        try
        {
            var tasks = Enumerable.Range(0, 4).Select(_ =>
                QueueStepResourceScheduler.RunAsync(
                    QueueStepRegistry.GeneratePoster,
                    async () =>
                    {
                        var current = Interlocked.Increment(ref running);
                        maximum = Math.Max(maximum, current);
                        try { await Task.Delay(25); }
                        finally { Interlocked.Decrement(ref running); }
                    },
                    log: null,
                    CancellationToken.None));
            await Task.WhenAll(tasks);
            maximum.Should().Be(1);
        }
        finally
        {
            QueueWorkloadResourceScheduler.Configure(new ClientSettings());
        }
    }

    [Fact]
    public async Task Reducing_Project_Concurrency_Preserves_Active_Resource_Slots()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        QueueWorkloadResourceScheduler.Configure(new ClientSettings { TiktokGlobalProjectConcurrency = 2 });
        var first = Run(() => firstRelease.Task.WaitAsync(timeout.Token));
        var second = Run(() => secondRelease.Task.WaitAsync(timeout.Token));
        var waiting = Run(() =>
        {
            waitingEntered.TrySetResult();
            return Task.CompletedTask;
        });

        try
        {
            QueueWorkloadResourceScheduler.Configure(new ClientSettings { TiktokGlobalProjectConcurrency = 1 });
            var subsequent = Run(() =>
            {
                waitingEntered.TrySetResult();
                return Task.CompletedTask;
            });

            waitingEntered.Task.IsCompleted.Should().BeFalse();
            firstRelease.SetResult();
            await first.WaitAsync(timeout.Token);
            waitingEntered.Task.IsCompleted.Should().BeFalse();
            secondRelease.SetResult();
            await Task.WhenAll(second, waiting, subsequent).WaitAsync(timeout.Token);
            waitingEntered.Task.IsCompletedSuccessfully.Should().BeTrue();
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
            QueueWorkloadResourceScheduler.Configure(new ClientSettings());
        }

        Task Run(Func<Task> action) => QueueWorkloadResourceScheduler.RunAsync(
            QueueWorkloadResource.Visual, action, log: null, timeout.Token);
    }

    [Fact]
    public void Project_Gate_Uses_The_Smaller_Of_Account_And_Global_Limits()
    {
        QueueWorkloadResourceScheduler.Configure(new ClientSettings { TiktokGlobalProjectConcurrency = 4 });
        var gate = QueueWorkloadResourceScheduler.CreateProjectGate(accountLimit: 2);
        try
        {
            gate.TryAcquire(CancellationToken.None).Should().BeTrue();
            gate.TryAcquire(CancellationToken.None).Should().BeTrue();
            gate.TryAcquire(CancellationToken.None).Should().BeFalse();

            QueueWorkloadResourceScheduler.Configure(new ClientSettings { TiktokGlobalProjectConcurrency = 1 });
            gate.Release();
            gate.TryAcquire(CancellationToken.None).Should().BeFalse();
            gate.Release();
            gate.TryAcquire(CancellationToken.None).Should().BeTrue();
            gate.Release();
        }
        finally
        {
            QueueWorkloadResourceScheduler.Configure(new ClientSettings());
        }
    }

    [Fact]
    public async Task GenericResourceScheduler_DelegatesToNonGenericGateWithoutRecursion()
    {
        var settings = new ClientSettings { TiktokGlobalProjectConcurrency = 2 };
        QueueWorkloadResourceScheduler.Configure(settings);
        try
        {
            var tasks = Enumerable.Range(1, 8)
                .Select(value => QueueWorkloadResourceScheduler.RunAsync(
                    QueueWorkloadResource.AiText,
                    async () =>
                    {
                        await Task.Delay(5);
                        return value * 10;
                    },
                    log: null,
                    CancellationToken.None))
                .ToArray();

            var results = await Task.WhenAll(tasks);

            results.Should().Equal(10, 20, 30, 40, 50, 60, 70, 80);
        }
        finally
        {
            QueueWorkloadResourceScheduler.Configure(new ClientSettings());
        }
    }
}
