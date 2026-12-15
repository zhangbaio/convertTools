using Avalonia;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Row = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouOnlineSeriesView
{
    private sealed class Listing(KuaishouOnlineScope scope)
    {
        internal readonly KuaishouOnlineScope Scope = scope;
        internal readonly CancellationTokenSource Lifetime = new();
        internal CancellationTokenSource? Sync;
        internal KuaishouOnlineSnapshot? Snapshot;
        internal readonly List<Row> Partial = [];
        internal bool Invalid, DiskChecked;
        internal string Message = "";
        internal int Page = 1, Size = 10;
        internal string Keyword = "", Sale = "全部", Audit = "全部";
        internal Vector Offset;
        internal string[] Selection = [];
        internal readonly List<string[]> Results = [];
        internal KuaishouShelfReport? ShelfReport;
        internal bool HasReport => Results.Count > 0 || ShelfReport?.Items.Count > 0;

        internal void Stop()
        {
            Lifetime.Cancel();
            Lifetime.Dispose();
        }
    }

    private readonly Dictionary<KuaishouOnlineScope, Listing> _listings = [];
    private KuaishouOnlineCache? _disk;
    private Listing? _state;
    private bool _restoring;
    private bool CanWrite => _state is { Snapshot: not null, Sync: null };
    internal void UseCache(PlatformDatabase database) => _disk = new(database);

    internal void ReleaseCache()
    {
        Bind(null);
        foreach (var listing in _listings.Values) listing.Stop();
        _listings.Clear();
        _disk = null;
    }

    internal async Task RemoveAsync(string accountId)
    {
        foreach (var key in _listings.Keys.Where(k => k.AccountId == accountId).ToArray())
        {
            _listings[key].Stop();
            _listings.Remove(key);
        }
        try { if (_disk != null) await _disk.RemoveAsync(accountId); }
        catch (Exception ex) { Status.Text = $"清理本地剧集缓存失败 · {ex.Message}"; }
    }

    internal void Invalidate(string accountId)
    {
        foreach (var listing in _listings.Values.Where(x => x.Scope.AccountId == accountId))
            listing.Invalid = true;
        if (_state?.Scope.AccountId == accountId && _operation == null)
            Refresh(null, new RoutedEventArgs());
    }

    private void InvalidateCurrent()
    {
        if (_state != null) _state.Invalid = true;
    }

    internal void Bind(Func<KuaishouOnlineSeriesService>? factory)
    {
        if (_state is { } old)
        {
            old.Page = _page;
            old.Size = PageSize.SelectedItem as int? ?? 10;
            old.Keyword = Keyword.Text ?? "";
            old.Sale = Sale.SelectedItem as string ?? "全部";
            old.Audit = Audit.SelectedItem as string ?? "全部";
            old.Offset = Scroller.Offset;
            old.Selection = _selected.ToArray();
        }
        _reasonLoad?.Cancel();
        _operation?.Cancel();
        _operation = null;
        _state = null;
        _service = null;
        _all = [];
        _current = [];
        _selected.Clear();
        ClearImages();
        Status.Text = AccountName.Text = "";
        Report.IsVisible = false;
        Busy(false);
        if (factory == null) return;
        try
        {
            var service = factory();
            _service = service;
            var key = service.Scope;
            if (!_listings.TryGetValue(key, out var state)) _listings[key] = state = new(key);
            _state = state;
            AccountName.Text = service.Account;
            _all = state.Snapshot?.Rows ?? state.Partial.ToArray();
            _page = state.Page;
            _restoring = true;
            PageSize.SelectedItem = state.Size;
            _restoring = false;
            Keyword.Text = state.Keyword;
            SetFilters(false);
            Sale.SelectedItem = state.Sale;
            Audit.SelectedItem = state.Audit;
            _selected.UnionWith(state.Selection);
            Report.IsVisible = state.HasReport;
            RenderAt(state.Offset);
            Status.Text = state.Message;
            Busy(false);
            if (state.Sync == null && (state.Invalid || state.Snapshot?.Fresh(DateTimeOffset.UtcNow) != true))
                Refresh(null, new RoutedEventArgs());
        }
        catch (Exception ex)
        {
            _restoring = false;
            Reset(null, new RoutedEventArgs());
            Empty.Text = Status.Text = ex.Message;
        }
    }

    private void RenderAt(Vector offset)
    {
        Render();
        var page = _current;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(page, _current)) Scroller.Offset = offset;
        }, DispatcherPriority.Loaded);
    }

    private void Cancel(object? sender, RoutedEventArgs e)
    {
        if (_operation != null) _operation.Cancel();
        else _state?.Sync?.Cancel();
    }

    private async void Refresh(object? sender, RoutedEventArgs e)
    {
        if (_state is not { Sync: null } state || _service is not { } service) return;
        using var sync = CancellationTokenSource.CreateLinkedTokenSource(state.Lifetime.Token);
        var ct = sync.Token;
        state.Sync = sync;
        state.Invalid = false;
        state.Partial.Clear();
        Busy(_operation != null);
        var disk = _disk;

        void Show(string message, bool render = false)
        {
            state.Message = message;
            if (state != _state) return;
            if (render)
            {
                _all = state.Snapshot?.Rows ?? state.Partial.ToArray();
                SetFilters(true);
                RenderAt(Scroller.Offset);
            }
            Status.Text = message;
            if (_all.Count == 0 && state.Snapshot == null)
            {
                Heading.Text = "线上剧集列表";
                Empty.Text = message;
            }
        }

        try
        {
            Show(state.Snapshot == null ? "正在读取线上剧集…" : "正在后台同步…", state.Snapshot == null);
            if (!state.DiskChecked && disk != null)
            {
                state.DiskChecked = true;
                try { state.Snapshot = await disk.LoadAsync(state.Scope, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    System.Diagnostics.Trace.TraceWarning($"线上剧集缓存读取失败 · {ex.Message}");
                }
                ct.ThrowIfCancellationRequested();
                if (state.Snapshot != null)
                    Show($"本地缓存 · {state.Snapshot.Synced.LocalDateTime:MM-dd HH:mm} · 正在后台同步…", true);
            }
            var records = await service.ListAsync((page, total) =>
            {
                ct.ThrowIfCancellationRequested();
                state.Partial.AddRange(page);
                var count = state.Partial.Count;
                var progress = total > 0 ? $"{count}/{total}" : $"{count}";
                Show($"正在后台同步 · 已读取 {progress} 部剧集", state.Snapshot == null &&
                    (count == page.Length || count % 100 == 0));
            }, ct);
            ct.ThrowIfCancellationRequested();
            state.Snapshot = new(DateTimeOffset.UtcNow, records.ToArray());
            state.Partial.Clear();
            Show("", true);
            Persist(state);
        }
        catch (Exception ex)
        {
            var message = ct.IsCancellationRequested ? "已停止同步" : $"同步失败 · {ex.Message}";
            var hint = state.Snapshot != null ? $"显示缓存 · {state.Snapshot.Synced.LocalDateTime:MM-dd HH:mm} · "
                : state.Partial.Count > 0 ? "仅显示已读取的部分剧集 · " : "";
            Show(hint + message, state.Snapshot == null && state.Partial.Count > 0);
        }
        finally
        {
            state.Sync = null;
            if (state == _state)
            {
                Busy(_operation != null);
                if (state.Invalid && !ct.IsCancellationRequested && _operation == null)
                    Refresh(null, new RoutedEventArgs());
            }
        }
    }

    private void PersistReasons()
    {
        if (_state?.Snapshot != null) SaveChanges();
    }

    private void SaveChanges()
    {
        if (_state is not { Snapshot: { } snapshot } state) return;
        state.Snapshot = snapshot with { Rows = _all.ToArray() };
        Persist(state);
    }

    private async void Persist(Listing state)
    {
        if (_disk == null || state.Snapshot == null || state.Lifetime.IsCancellationRequested) return;
        try { await _disk.SaveAsync(state.Scope, state.Snapshot, state.Lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_state == state) Status.Text = $"本次仅保留内存缓存 · {ex.Message}";
        }
    }
}
