using System.Threading.Channels;

namespace PlatformPublisher.Kuaishou.Publishing;

/// <summary>One manual run. Admission closes atomically when the last accepted project finishes.</summary>
public sealed class KuaishouLiveProjectQueue<T>
{
    private readonly Channel<(T Project, int Index, bool Appended)> _channel = Channel.CreateUnbounded<(T, int, bool)>();
    private readonly object _gate = new();
    private readonly HashSet<string> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<T, string> _projectKey;
    private readonly CancellationToken _cancellationToken;
    private int _remaining;
    private bool _closed;

    public KuaishouLiveProjectQueue(IEnumerable<T> projects, Func<T, string> projectKey, CancellationToken cancellationToken)
    {
        _projectKey = projectKey;
        _cancellationToken = cancellationToken;
        Enqueue(projects, appended: false);
        if (_remaining == 0)
            Close();
    }

    public int ProjectCount
    {
        get { lock (_gate) return _projects.Count; }
    }

    public IReadOnlyList<T> TryAppend(IEnumerable<T> projects)
    {
        lock (_gate)
            return _closed || _cancellationToken.IsCancellationRequested ? [] : Enqueue(projects, appended: true);
    }

    public void StopAccepting()
    {
        lock (_gate)
            Close();
    }

    public async Task RunAsync(int parallelism, Func<T, int, bool, CancellationToken, Task> execute)
    {
        async Task WorkAsync()
        {
            await foreach (var (project, index, appended) in _channel.Reader.ReadAllAsync(_cancellationToken))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await execute(project, index, appended, _cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (--_remaining == 0)
                            Close();
                    }
                }
            }
        }

        try
        {
            var workers = Enumerable.Range(0, KuaishouProjectQueue.NormalizeParallelism(parallelism))
                .Select(_ => Task.Run(WorkAsync)).ToArray();
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            StopAccepting();
        }
    }

    private IReadOnlyList<T> Enqueue(IEnumerable<T> projects, bool appended)
    {
        var accepted = new List<T>();
        foreach (var project in projects)
        {
            if (!_projects.Add(_projectKey(project)))
                continue;
            _remaining++;
            _channel.Writer.TryWrite((project, _projects.Count - 1, appended));
            accepted.Add(project);
        }
        return accepted;
    }

    private void Close()
    {
        _closed = true;
        _channel.Writer.TryComplete();
    }
}
