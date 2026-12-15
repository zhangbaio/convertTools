using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Interactivity;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Ui.Views;
using Row = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouOnlineSeriesView : UserControl
{

    private KuaishouOnlineSeriesService? _service;
    private IReadOnlyList<Row> _all = [];
    private Row[] _current = [];
    private readonly HashSet<string> _selected = [];
    private int _page = 1;
    private CancellationTokenSource? _operation;
    private List<string[]> _results => _state!.Results;

    private static void ApplyDialogStyles(Window window)
    {
        var styles = new Uri("avares://PlatformPublisher.Ui/Views/KuaishouActionStyles.axaml");
        window.Styles.Add(new StyleInclude(styles) { Source = styles });
    }

    public KuaishouOnlineSeriesView()
    {
        InitializeComponent();
        PageSize.ItemsSource = new[] { 10, 20, 50, 100 };
        PageSize.SelectedIndex = 0;
        PageSize.SelectionChanged += (_, _) => { if (!_restoring) Search(null, new RoutedEventArgs()); };
        SetFilters(false);
        Render();
    }

    private void Busy(bool busy)
    {
        var syncing = _state?.Sync != null;
        Stop.IsVisible = busy || syncing;
        Reload.IsEnabled = !busy && !syncing && _service != null;
        Actions.IsEnabled = !busy && CanWrite;
        Rows.IsEnabled = !busy;
        SelectPage.IsEnabled = !busy;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_operation != null) return;
        using var source = new CancellationTokenSource();
        _operation = source;
        Busy(true);
        try { await action(source.Token); }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (_operation == source) Status.Text = "已停止。已发出的请求可能生效，请刷新核对。";
        }
        catch (Exception ex)
        {
            if (_operation == source) Status.Text = ex.Message;
        }
        finally
        {
            if (_operation == source)
            {
                _operation = null;
                Busy(false);
                Report.IsVisible = _state?.Results.Count > 0;
                if (_all.Count == 0) Empty.Text = _service == null ? "请检查账号和接口站点" : "暂无剧集";
            }
        }
    }

    private void SetFilters(bool keep)
    {
        void Set(ComboBox box, IEnumerable<string> choices)
        {
            var previous = keep ? box.SelectedItem as string : null;
            var options = choices.Prepend("全部").Distinct().ToArray();
            box.ItemsSource = options;
            box.SelectedIndex = Math.Max(0, Array.IndexOf(options, previous));
        }
        Set(Sale, new[] { "已上架", "已下架", "待上架" }.Concat(_all.Select(x => x.Sale)));
        Set(Audit, new[] { "待提交", "审核中", "审核通过", "审核未通过" }.Concat(_all.Select(x => x.Audit)));
    }

    private void Reset(object? sender, RoutedEventArgs e)
    {
        Keyword.Text = "";
        SetFilters(false);
        Search(sender, e);
    }

    private void SearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Search(sender, e);
    }

    private void Search(object? sender, RoutedEventArgs e)
    {
        _page = 1;
        _selected.Clear();
        Render();
    }

    private void Navigate(object? sender, RoutedEventArgs e)
    {
        _page = sender == Prev ? _page - 1 : sender == Next ? _page + 1 : (int)(JumpTo.Value ?? 1);
        Render();
    }

    private void Render()
    {
        var keyword = Keyword.Text?.Trim() ?? "";
        var filtered = _all.Where(x => (Sale.SelectedIndex <= 0 || x.Sale == Sale.SelectedItem as string)
            && (Audit.SelectedIndex <= 0 || x.Audit == Audit.SelectedItem as string)
            && (x.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase) || x.Id.Contains(keyword))).ToArray();
        _selected.IntersectWith(filtered.Select(x => x.Id));
        var size = PageSize.SelectedItem as int? ?? 10;
        int pages = Math.Max(1, (filtered.Length + size - 1) / size);
        _page = Math.Clamp(_page, 1, pages);
        _current = filtered.Skip((_page - 1) * size).Take(size).ToArray();
        Prev.IsEnabled = _page > 1;
        Next.IsEnabled = _page < pages;
        JumpTo.Maximum = pages;
        JumpTo.Value = _page;
        PageInfo.Text = $"第 {_page} / {pages} 页";
        var prefix = _state is { Snapshot: null } ? "已加载" : "共";
        Heading.Text = $"线上剧集列表    {prefix} {filtered.Length} 部";
        Total.Text = $"{prefix} {filtered.Length} 部剧集";
        Empty.IsVisible = filtered.Length == 0;
        Empty.Text = "暂无符合条件的剧集";
        LoadPageReasons();
        Scroller.Offset = default;
        DrawRows();
        Counts();
    }

    private void TogglePage(object? sender, RoutedEventArgs e)
    {
        foreach (var row in _current)
            if (SelectPage.IsChecked == true) _selected.Add(row.Id);
            else _selected.Remove(row.Id);
        DrawRows();
        Counts();
    }

    private void Counts()
    {
        var selected = _all.Where(x => _selected.Contains(x.Id)).ToArray();
        int count = _current.Count(x => _selected.Contains(x.Id));
        SelectPage.IsChecked = count == 0 ? false : count == _current.Length ? true : null;
        int shelf = selected.Count(x => x.CanShelf);
        int repair = selected.Count(x => x.Rejected);
        Summary.Text = $"已选 {selected.Length} 部，可上架 {shelf} 部，可修复 {selected.Count(x => x.CanRepair)} 部";
        BatchShelf.IsEnabled = shelf > 0;
        BatchFix.IsEnabled = repair > 0;
        AllShelf.IsEnabled = _all.Any(x => x.CanShelf);
        AllFix.IsEnabled = _all.Any(x => x.Rejected);
    }

    private async void Shelf(object? sender, RoutedEventArgs e) =>
        await RunAsync(ct => ShelfAsync(sender == AllShelf ? _all : _all.Where(x => _selected.Contains(x.Id)), sender == AllShelf, ct));

    private async Task ShelfAsync(IEnumerable<Row> source, bool all, CancellationToken ct)
    {
        var service = _service!;
        var list = source.ToArray();
        var targets = list.Where(x => x.CanShelf).Select(x => new KuaishouShelfTarget(x.Id, x.Title)).ToArray();
        if (targets.Length == 0 || TopLevel.GetTopLevel(this) is not Window owner ||
            !await ConfirmDialog.ShowAsync(owner, "确认上架", $"账号「{service.Account}」 · 新平台\n" +
                (all ? "全部上架将忽略页面筛选。\n" : "仅处理所选剧集。\n") +
                $"共 {list.Length} 部，将上架 {targets.Length} 部，跳过 {list.Length - targets.Length} 部。")) return;
        ct.ThrowIfCancellationRequested();
        InvalidateCurrent();
        _results.Clear();
        Status.Text = "正在核对上架状态…";
        var outcomes = await service.Shelf.SetOnlineAsync(targets, new Progress<int>(i =>
        {
            if (_operation?.Token == ct) Status.Text = $"正在上架 {i}/{targets.Length}";
        }), ct);
        ct.ThrowIfCancellationRequested();
        foreach (var result in outcomes)
            _results.Add([service.Account, result.Target.SeriesId, result.Target.Title, result.Message]);
        var online = outcomes.Where(x => x.Outcome == KuaishouShelfOutcome.Online).Select(x => x.Target.SeriesId).ToHashSet();
        _all = _all.Select(x => online.Contains(x.Id) ? x with { Sale = "已上架", CanShelf = false } : x).ToArray();
        SaveChanges();
        Refresh(null, new RoutedEventArgs());
        Status.Text = $"已上架 {outcomes.Count(x => x.Outcome == KuaishouShelfOutcome.Online)} 部，失败 {outcomes.Count(x => x.Outcome == KuaishouShelfOutcome.Failed)} 部。";
    }
}
