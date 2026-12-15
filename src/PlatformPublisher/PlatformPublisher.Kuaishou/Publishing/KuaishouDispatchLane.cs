namespace PlatformPublisher.Kuaishou.Publishing;

/// <summary>
/// 为同一个快手分账账号排队，调用方按快手全局并发配置安排执行，并在开工前申请共享项目名额。
/// </summary>
public sealed class KuaishouDispatchLane<T>
{
    private readonly Queue<T> _pending = new();
    private int _running;

    public int Running => _running;
    public int Pending => _pending.Count;
    public bool Idle => _running == 0 && _pending.Count == 0;

    public IReadOnlyList<T> Enqueue(T item, int parallelism)
    {
        _pending.Enqueue(item);
        return Take(parallelism);
    }

    public IReadOnlyList<T> Completed(int parallelism, bool stopStarting)
    {
        if (_running > 0)
            _running--;
        if (stopStarting)
            _pending.Clear();
        return stopStarting ? [] : Take(parallelism);
    }

    private IReadOnlyList<T> Take(int parallelism)
    {
        var limit = KuaishouProjectQueue.NormalizeParallelism(parallelism);
        var started = new List<T>();
        while (_running < limit && _pending.Count > 0)
        {
            started.Add(_pending.Dequeue());
            _running++;
        }

        return started;
    }
}
