using PublisherShared.Scheduling;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Queue;

internal static class QueueStepExecutionGraph
{
    private static readonly HashSet<string> ParallelGenerationSteps =
    [
        QueueStepRegistry.GenerateEpisodeScript,
        QueueStepRegistry.GenerateAiDramaMaterials,
        QueueStepRegistry.GenerateAiScriptOutline,
        QueueStepRegistry.GenerateRoleVector,
        QueueStepRegistry.GenerateProjectImages,
        QueueStepRegistry.GenerateProofMaterial,
    ];

    public static bool IsParallelGenerationStep(string stepKey) =>
        ParallelGenerationSteps.Contains(stepKey);

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildDependencies(
        IEnumerable<string> enabledSteps)
    {
        var selected = enabledSteps
            .Where(IsParallelGenerationStep)
            .ToHashSet(StringComparer.Ordinal);
        var result = selected.ToDictionary(
            step => step,
            _ => (IReadOnlyList<string>)Array.Empty<string>(),
            StringComparer.Ordinal);

        SetDependencies(QueueStepRegistry.GenerateRoleVector,
            QueueStepRegistry.GenerateAiDramaMaterials);
        SetDependencies(QueueStepRegistry.GenerateProjectImages,
            QueueStepRegistry.GenerateAiDramaMaterials,
            QueueStepRegistry.GenerateRoleVector);
        SetDependencies(QueueStepRegistry.GenerateProofMaterial,
            QueueStepRegistry.GenerateEpisodeScript,
            QueueStepRegistry.GenerateAiDramaMaterials,
            QueueStepRegistry.GenerateAiScriptOutline,
            QueueStepRegistry.GenerateRoleVector,
            QueueStepRegistry.GenerateProjectImages);
        return result;

        void SetDependencies(string step, params string[] dependencies)
        {
            if (!selected.Contains(step)) return;
            result[step] = dependencies.Where(selected.Contains).ToArray();
        }
    }
}

internal static class QueueStepResourceScheduler
{
    public static async Task RunAsync(
        string stepKey,
        Func<Task> action,
        Action<string>? log,
        CancellationToken ct)
    {
        var resource = ResolveResource(stepKey);
        if (resource is null)
        {
            await action().ConfigureAwait(false);
            return;
        }
        await QueueWorkloadResourceScheduler.RunAsync(resource.Value, action, log, ct)
            .ConfigureAwait(false);
    }

    private static QueueWorkloadResource? ResolveResource(string stepKey) => stepKey switch
    {
        QueueStepRegistry.GenerateRoleVector or
            QueueStepRegistry.GenerateProjectImages =>
            QueueWorkloadResource.Visual,
        QueueStepRegistry.GeneratePoster =>
            QueueWorkloadResource.ImageGeneration,
        _ => null,
    };
}

internal enum QueueWorkloadResource
{
    AiText,
    Asr,
    Ffmpeg,
    ImageGeneration,
    Visual,
    Document,
}

internal static class QueueWorkloadResourceScheduler
{
    private static readonly object ConfigurationLock = new();
    private static readonly object ThrottleLock = new();
    private static int _projectLimit = QueueProjectSlotCoordinator.DefaultCapacity;
    private static TaskCompletionSource _configurationChanged = CreateSignal();
    private static readonly IReadOnlyDictionary<QueueWorkloadResource, ConcurrencyGate> Gates =
        new Dictionary<QueueWorkloadResource, ConcurrencyGate>
        {
            [QueueWorkloadResource.AiText] = new(() => _projectLimit),
            [QueueWorkloadResource.ImageGeneration] = new(() => _projectLimit),
            [QueueWorkloadResource.Visual] = new(() => _projectLimit),
            [QueueWorkloadResource.Asr] = new(2),
            [QueueWorkloadResource.Ffmpeg] = new(2),
            [QueueWorkloadResource.Document] = new(2),
        };
    private static readonly Dictionary<QueueWorkloadResource, (int Failures, DateTimeOffset BlockedUntil)>
        ThrottleStates = new();

    public static void Configure(ClientSettings settings)
    {
        var projectLimit = QueueProjectSlotCoordinator.NormalizeCapacity(settings.TiktokGlobalProjectConcurrency);
        lock (ConfigurationLock)
        {
            var changed = projectLimit != _projectLimit;
            _projectLimit = projectLimit;
            changed |= Gates[QueueWorkloadResource.Asr].SetLimit(Math.Clamp(settings.TiktokAsrConcurrency, 1, 8));
            changed |= Gates[QueueWorkloadResource.Document].SetLimit(Math.Clamp(settings.TiktokDocumentConcurrency, 1, 8));
            if (changed)
            {
                var previous = _configurationChanged;
                _configurationChanged = CreateSignal();
                previous.SetResult();
            }
        }
    }

    public static ConcurrencyGate CreateProjectGate(int accountLimit) =>
        new(() => Math.Min(Math.Max(1, accountLimit), _projectLimit));

    public static async Task RunAsync(
        QueueWorkloadResource resource,
        Func<Task> action,
        Action<string>? log,
        CancellationToken ct)
    {
        await WaitForThrottleBackoffAsync(resource, log, ct).ConfigureAwait(false);
        var gate = Gates[resource];
        var waited = !gate.TryAcquire(ct);
        var waitStarted = DateTimeOffset.UtcNow;
        if (waited)
        {
            log?.Invoke($"等待全局{LabelOf(resource)}并发槽…");
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            if (waited)
            {
                var duration = DateTimeOffset.UtcNow - waitStarted;
                log?.Invoke($"已获得全局{LabelOf(resource)}并发槽，等待 {duration.TotalSeconds:0.00} 秒。");
            }

            await action().ConfigureAwait(false);
            RegisterSuccess(resource);
        }
        catch (Exception ex) when (IsThrottleFailure(ex))
        {
            RegisterThrottleFailure(resource, log);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<T> RunAsync<T>(
        QueueWorkloadResource resource,
        Func<Task<T>> action,
        Action<string>? log,
        CancellationToken ct)
    {
        T? result = default;
        await RunAsync(
            resource,
            async () =>
            {
                result = await action().ConfigureAwait(false);
            },
            log,
            ct).ConfigureAwait(false);
        return result!;
    }

    private static string LabelOf(QueueWorkloadResource resource) => resource switch
    {
        QueueWorkloadResource.AiText => "AI 文本",
        QueueWorkloadResource.Asr => "ASR",
        QueueWorkloadResource.Ffmpeg => "FFmpeg",
        QueueWorkloadResource.ImageGeneration => "AI 图片",
        QueueWorkloadResource.Visual => "视觉处理",
        QueueWorkloadResource.Document => "文档处理",
        _ => resource.ToString(),
    };

    private static TaskCompletionSource CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal sealed class ConcurrencyGate
    {
        private readonly Func<int> _getLimit;
        private TaskCompletionSource _released = CreateSignal();
        private int _active;
        private int _limit;

        public ConcurrencyGate(int limit)
        {
            _limit = limit;
            _getLimit = () => _limit;
        }

        public ConcurrencyGate(Func<int> getLimit) => _getLimit = getLimit;

        internal bool SetLimit(int limit)
        {
            if (limit == _limit)
                return false;
            _limit = limit;
            return true;
        }

        public bool TryAcquire(CancellationToken ct)
        {
            lock (ConfigurationLock)
            {
                ct.ThrowIfCancellationRequested();
                if (_active >= _getLimit())
                    return false;
                _active++;
                return true;
            }
        }

        public async Task WaitAsync(CancellationToken ct)
        {
            while (true)
            {
                Task changed;
                lock (ConfigurationLock)
                {
                    if (TryAcquire(ct))
                        return;

                    changed = Task.WhenAny(_released.Task, _configurationChanged.Task);
                }
                await changed.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public void Release()
        {
            lock (ConfigurationLock)
            {
                _active--;
                var previous = _released;
                _released = CreateSignal();
                previous.SetResult();
            }
        }
    }

    private static async Task WaitForThrottleBackoffAsync(
        QueueWorkloadResource resource,
        Action<string>? log,
        CancellationToken ct)
    {
        TimeSpan delay;
        lock (ThrottleLock)
        {
            delay = ThrottleStates.TryGetValue(resource, out var state)
                ? state.BlockedUntil - DateTimeOffset.UtcNow
                : TimeSpan.Zero;
        }
        if (delay <= TimeSpan.Zero) return;
        log?.Invoke($"全局{LabelOf(resource)}检测到限流，退避 {Math.Ceiling(delay.TotalSeconds)} 秒…");
        await Task.Delay(delay, ct).ConfigureAwait(false);
    }

    private static void RegisterThrottleFailure(QueueWorkloadResource resource, Action<string>? log)
    {
        lock (ThrottleLock)
        {
            var failures = ThrottleStates.TryGetValue(resource, out var state)
                ? Math.Min(state.Failures + 1, 5)
                : 1;
            var seconds = Math.Min(30, 1 << failures);
            ThrottleStates[resource] = (failures, DateTimeOffset.UtcNow.AddSeconds(seconds));
            log?.Invoke($"全局{LabelOf(resource)}触发限流，后续任务退避 {seconds} 秒。");
        }
    }

    private static void RegisterSuccess(QueueWorkloadResource resource)
    {
        lock (ThrottleLock)
        {
            if (!ThrottleStates.TryGetValue(resource, out var state)) return;
            var failures = Math.Max(0, state.Failures - 1);
            if (failures == 0)
                ThrottleStates.Remove(resource);
            else
                ThrottleStates[resource] = (failures, state.BlockedUntil);
        }
    }

    private static bool IsThrottleFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message ?? "";
            if (message.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("限流", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("too many requests", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
