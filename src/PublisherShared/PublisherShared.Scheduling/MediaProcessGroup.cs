using System.ComponentModel;
using System.Diagnostics;

namespace PublisherShared.Scheduling;

/// <summary>Tracks media tools owned by this client until their processes have exited.</summary>
public sealed class MediaProcessGroup
{
    public static MediaProcessGroup Shared { get; private set; } = new();

    public static void BeginWorkspace()
    {
        var previous = Shared;
        lock (previous._gate)
        {
            if (previous._running.Count != 0)
                throw new InvalidOperationException("仍有媒体任务运行，无法切换工作区。");
            previous._stopping = true;
            Shared = new();
        }
    }

    private readonly object _gate = new();
    private readonly HashSet<Run> _running = [];
    private bool _stopping;

    public Run Start(Process process, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_stopping)
                throw new OperationCanceledException("软件正在退出，已停止启动媒体进程。", cancellationToken);
            if (!process.Start())
                throw new InvalidOperationException($"无法启动进程：{process.StartInfo.FileName}");
            var run = new Run(this, process, cancellationToken);
            _running.Add(run);
            return run;
        }
    }

    public async Task StopAsync()
    {
        Run[] runs;
        lock (_gate)
        {
            _stopping = true;
            runs = _running.ToArray();
        }

        foreach (var run in runs)
            run.Stop();
        await Task.WhenAll(runs.Select(run => run.Completion)).ConfigureAwait(false);
    }

    public sealed class Run : IAsyncDisposable, IDisposable
    {
        private readonly MediaProcessGroup _owner;
        private readonly Process _process;
        private readonly CancellationTokenRegistration _cancellation;
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Run(MediaProcessGroup owner, Process process, CancellationToken cancellationToken)
        {
            _owner = owner;
            _process = process;
            _cancellation = cancellationToken.UnsafeRegister(static state => ((Run)state!).Stop(), this);
        }

        internal Task Completion => _finished.Task;

        internal void Stop()
        {
            lock (_owner._gate)
            {
                if (_finished.Task.IsCompleted)
                    return;
                try
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
                {
                    // The process may have exited while its tree was being terminated.
                    try { if (!_process.HasExited) _process.Kill(); }
                    catch (Exception retry) when (retry is InvalidOperationException or Win32Exception) { }
                }
            }
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync()
        {
            await _cancellation.DisposeAsync().ConfigureAwait(false);
            Stop();
            await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            lock (_owner._gate)
            {
                _owner._running.Remove(this);
                _finished.TrySetResult();
            }
        }
    }
}
