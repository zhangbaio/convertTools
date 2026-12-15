using Avalonia.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouManualShelfDialog : Window
{
    private Func<CancellationToken, Task<IReadOnlyList<KuaishouShelfTarget>>> _load = null!;
    private Func<IReadOnlyList<KuaishouShelfTarget>, IProgress<int>, CancellationToken,
        Task<IReadOnlyList<KuaishouShelfResult>>> _submit = null!;
    private KuaishouManualShelfRow[] _rows = [];
    private CancellationTokenSource? _operation;
    private bool _publishing;
    private bool _closed;
    private bool _updatingSelection;
    private string? _message;

    public KuaishouManualShelfDialog()
    {
        InitializeComponent();
        Opened += async (_, _) => await RefreshAsync();
        Closing += (_, e) => { if (_publishing) e.Cancel = true; };
        Closed += (_, _) =>
        {
            _closed = true;
            _operation?.Cancel();
        };
    }

    internal static Task ShowAsync(Window owner, string accountName, KuaishouManualShelfService service)
    {
        var dialog = new KuaishouManualShelfDialog { _load = service.ListAsync, _submit = service.SetOnlineAsync };
        var portal = service.Portal == KuaishouOperatorPortal.Native ? "新平台" : "旧平台";
        dialog.AccountText.Text = $"账号「{accountName}」 · {portal}";
        return dialog.ShowDialog(owner);
    }

    private async Task RefreshAsync()
    {
        if (_operation is not null)
            return;

        using var operation = new CancellationTokenSource();
        _operation = operation;
        _message = "正在获取可上架剧集…";
        _rows = [];
        SeriesList.ItemsSource = _rows;
        UpdateControls();
        try
        {
            var targets = await _load(operation.Token);
            if (_closed)
                return;
            _rows = targets.Select(target => new KuaishouManualShelfRow(target)).ToArray();
            foreach (var row in _rows)
                row.PropertyChanged += (_, _) =>
                {
                    if (_operation is null && !_updatingSelection)
                        UpdateControls();
                };
            SeriesList.ItemsSource = _rows;
            _message = _rows.Length == 0 ? "当前账号没有可上架剧集。" : null;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _message = $"获取列表失败。{ex.Message}";
        }
        finally
        {
            _operation = null;
            if (!_closed)
                UpdateControls();
        }
    }

    private void UpdateControls()
    {
        var ready = _operation is null;
        var selectable = _rows.Count(row => row.CanSelect);
        var selected = _rows.Count(row => row.CanSelect && row.IsSelected);
        RefreshButton.IsEnabled = ready;
        SelectAllButton.IsEnabled = ready && selected < selectable;
        ClearButton.IsEnabled = ready && selected > 0;
        SubmitButton.IsEnabled = ready && selected > 0;
        CloseButton.IsEnabled = !_publishing;
        SeriesList.IsEnabled = ready;
        var selection = $"已选 {selected} / {selectable} 部";
        StatusText.Text = _message is null ? selection : selectable > 0 ? $"{_message}  ·  {selection}" : _message;
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
    private void OnSelectAllClick(object? sender, RoutedEventArgs e) => SelectAll(true);
    private void OnClearClick(object? sender, RoutedEventArgs e) => SelectAll(false);

    private void SelectAll(bool selected)
    {
        _updatingSelection = true;
        foreach (var row in _rows.Where(row => row.CanSelect))
            row.IsSelected = selected;
        _updatingSelection = false;
        UpdateControls();
    }

    private async void OnSubmitClick(object? sender, RoutedEventArgs e)
    {
        var selected = _rows.Where(row => row.CanSelect && row.IsSelected).ToArray();
        if (_operation is not null || selected.Length == 0)
            return;

        using var operation = new CancellationTokenSource();
        _operation = operation;
        _publishing = true;
        _message = $"正在上架 0 / {selected.Length} 部…";
        UpdateControls();
        var progress = new Progress<int>(count =>
        {
            if (_publishing)
                StatusText.Text = $"正在上架 {count} / {selected.Length} 部…";
        });
        try
        {
            var results = await _submit(selected.Select(row => row.Target).ToArray(), progress, operation.Token);
            var byId = results.ToDictionary(result => result.Target.SeriesId, StringComparer.Ordinal);
            foreach (var row in selected)
            {
                var result = byId[row.Target.SeriesId];
                row.Result = result.Message;
                row.IsSelected = false;
                row.CanSelect = result.Outcome == KuaishouShelfOutcome.Failed;
            }
            _message = $"成功 {results.Count(result => result.Outcome == KuaishouShelfOutcome.Online)} 部，" +
                $"跳过 {results.Count(result => result.Outcome == KuaishouShelfOutcome.Skipped)} 部，" +
                $"失败 {results.Count(result => result.Outcome == KuaishouShelfOutcome.Failed)} 部。";
        }
        catch (Exception ex)
        {
            _message = $"上架失败。{ex.Message}";
        }
        finally
        {
            _publishing = false;
            _operation = null;
            if (!_closed)
                UpdateControls();
        }
    }
}

public sealed partial class KuaishouManualShelfRow(KuaishouShelfTarget target) : ObservableObject
{
    [ObservableProperty] private bool _isSelected = target.SkipReason.Length == 0;
    [ObservableProperty] private bool _canSelect = target.SkipReason.Length == 0;
    [ObservableProperty] private string _result = target.SkipReason;

    public KuaishouShelfTarget Target { get; } = target;
    public string Caption => $"{Target.Title}（{Target.SeriesId}）";
}
