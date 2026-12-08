using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public partial class DelistedProofExportDialog : Window
{
    private readonly TikTokAccountProfile _account;
    private readonly ObservableCollection<ExportRow> _rows = [];
    private IReadOnlyList<TikTokDelistedSeries>? _catalog;
    private CancellationTokenSource? _operation;
    private string? _lastExportDirectory;
    private DelistedProofExportFormat _lastExportFormat;

    public DelistedProofExportDialog(TikTokAccountProfile account)
    {
        _account = account;
        InitializeComponent();
        PngOption.IsVisible = OperatingSystem.IsWindows();
        PreviewButton.IsVisible = OperatingSystem.IsWindows();
        AccountLabel.Text = $"账号  {account.DisplayName}";
        SeriesList.ItemsSource = _rows;
        StatusLabel.Text = "获取已下架剧集，或粘贴剧名后加入清单。";
        UpdateButtons();
    }

    private async void OnFetch(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        StatusLabel.Text = "正在通过接口读取当前账号的已下架剧集…";
        var catalog = await TikTokSeriesCatalogSyncService.ListDelistedAsync(_account, ct);
        _catalog = catalog;
        var byId = catalog.ToDictionary(row => row.SeriesId, StringComparer.Ordinal);
        foreach (var row in _rows.Where(row => row.Series.SeriesId is not null).ToArray())
        {
            if (!byId.TryGetValue(row.Series.SeriesId!, out var current))
                _rows.Remove(row);
            else if (!string.Equals(row.Title, current.Title, StringComparison.Ordinal))
                _rows[_rows.IndexOf(row)] = new ExportRow(new DelistedProofTitle(current.Title, current.SeriesId))
                {
                    IsChecked = row.IsChecked,
                };
        }

        var byTitle = catalog.ToLookup(row => row.Title, StringComparer.Ordinal);
        foreach (var manual in _rows.Where(row => row.Series.SeriesId is null && byTitle[row.Title].Count() > 1))
        {
            manual.IsChecked = false;
            manual.Status = "平台有同名剧集，请按 ID 勾选";
        }

        foreach (var series in catalog)
        {
            var existing = _rows.FirstOrDefault(row => row.Series.SeriesId == series.SeriesId);
            if (existing is not null)
                continue;

            var manual = byTitle[series.Title].Count() == 1
                ? _rows.FirstOrDefault(row => row.Series.SeriesId is null && row.Title == series.Title)
                : null;
            var entry = new ExportRow(new DelistedProofTitle(series.Title, series.SeriesId));
            if (manual is null)
                _rows.Add(entry);
            else
            {
                entry.IsChecked = manual.IsChecked;
                _rows[_rows.IndexOf(manual)] = entry;
            }
        }

        StatusLabel.Text = $"接口返回 {catalog.Count} 部已下架剧集，清单共 {_rows.Count} 部。";
    });

    private async void OnPaste(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var titles = DelistedProofExportService.ParsePastedTitles(PasteBox.Text);
        if (titles.Count == 0)
        {
            StatusLabel.Text = "请先粘贴剧名，每行一部。";
            return;
        }

        string? lookupError = null;
        if (_catalog is null && AutoLookup.IsChecked == true)
        {
            StatusLabel.Text = "正在与当前账号的已下架剧集核对…";
            try
            {
                _catalog = await TikTokSeriesCatalogSyncService.ListDelistedAsync(_account, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lookupError = ex.Message;
            }
        }

        var byTitle = (_catalog ?? []).ToLookup(row => row.Title, StringComparer.Ordinal);
        var matches = new List<DelistedProofTitle>();
        var unmatched = new List<string>();
        var skipped = new List<string>();
        foreach (var title in titles)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = byTitle[title].ToArray();
            if (candidates.Length == 0)
            {
                unmatched.Add(title);
                continue;
            }

            var candidate = candidates.Length == 1 ? candidates[0] : await ChooseSeriesAsync(title, candidates);
            if (candidate is null)
                skipped.Add(title);
            else
                matches.Add(new DelistedProofTitle(candidate.Title, candidate.SeriesId));
        }

        if (unmatched.Count > 0)
        {
            var accepted = await ConfirmManualAsync(unmatched, lookupError);
            if (accepted)
                matches.AddRange(unmatched.Select(title => new DelistedProofTitle(title)));
            else
                skipped.AddRange(unmatched);
        }

        ct.ThrowIfCancellationRequested();
        foreach (var match in matches)
            AddOrSelect(match);
        PasteBox.Text = string.Join(Environment.NewLine, skipped);
        StatusLabel.Text = $"已勾选本次加入的 {matches.Count} 部，清单共 {_rows.Count} 部。";
        if (skipped.Count > 0)
            StatusLabel.Text += $" {skipped.Count} 部未加入，剧名已保留在输入框。";
    });

    private void AddOrSelect(DelistedProofTitle series)
    {
        var exact = _rows.FirstOrDefault(row => series.SeriesId is not null
            ? row.Series.SeriesId == series.SeriesId : row.Series == series);
        if (exact is not null)
        {
            exact.IsChecked = true;
            return;
        }

        if (series.SeriesId is not null)
        {
            var manual = _rows.FirstOrDefault(row => row.Series.SeriesId is null && row.Title == series.Title);
            if (manual is not null)
                _rows.Remove(manual);
        }
        _rows.Add(new ExportRow(series));
    }

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
            row.IsChecked = true;
    }

    private void OnDeselectAll(object? sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
            row.IsChecked = false;
    }

    private void OnRemove(object? sender, RoutedEventArgs e)
    {
        if (CurrentRow() is { } row)
            _rows.Remove(row);
        UpdateButtons();
    }

    private async void OnEdit(object? sender, RoutedEventArgs e)
    {
        if (CurrentRow() is not { } row)
            return;
        if (row.Series.SeriesId is not null)
        {
            StatusLabel.Text = "接口获取的剧名使用平台原文。可在输入框加入其他手工剧名。";
            return;
        }

        var input = new TextBox { Text = row.Title, MinWidth = 350 };
        var title = await ShowChoiceAsync<string>("编辑手工剧名", input, "保存", () => input.Text?.Trim());
        if (string.IsNullOrWhiteSpace(title) || title == row.Title)
            return;
        if (_rows.Any(other => other.Title == title))
        {
            StatusLabel.Text = "清单中已有同名剧集。";
            return;
        }
        var replacement = new ExportRow(new DelistedProofTitle(title)) { IsChecked = row.IsChecked };
        _rows[_rows.IndexOf(row)] = replacement;
        SeriesList.SelectedItem = replacement;
        UpdateButtons();
    }

    private async void OnPreview(object? sender, RoutedEventArgs e)
    {
        if (CurrentRow() is not { } row)
            return;
        await RunAsync(async ct =>
        {
            StatusLabel.Text = $"正在生成预览 · {row.Title}";
            var temp = Directory.CreateTempSubdirectory("tiktok-proof-preview-");
            var images = new List<Bitmap>();
            try
            {
                var pages = await Task.Run(() => CreateService().RenderPreviewAsync(row.Series, temp.FullName, ct), ct);
                ct.ThrowIfCancellationRequested();
                var stack = new StackPanel { Spacing = 12 };
                foreach (var page in pages)
                {
                    var bitmap = new Bitmap(page);
                    images.Add(bitmap);
                    stack.Children.Add(new Image { Source = bitmap, MaxWidth = 690, Stretch = Stretch.Uniform });
                }
                var preview = new Window
                {
                    Title = $"证明材料预览 · {row.Title}",
                    Width = 780,
                    Height = 720,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new ScrollViewer { Content = stack, Padding = new Thickness(12) },
                };
                await preview.ShowDialog(this);
                StatusLabel.Text = $"已预览 · {row.Title}";
            }
            finally
            {
                foreach (var image in images)
                    image.Dispose();
                try { temp.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        });
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择证明材料导出文件夹" });
        ct.ThrowIfCancellationRequested();
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            OutputDirectory.Text = path;
    });

    private async void OnExport(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (string.IsNullOrWhiteSpace(OutputDirectory.Text))
            throw new InvalidOperationException("请选择导出文件夹。");
        var directory = Path.GetFullPath(OutputDirectory.Text.Trim());
        var format = OutputFormat.SelectedIndex == 1 ? DelistedProofExportFormat.Png : DelistedProofExportFormat.Pdf;
        await ExportAsync(_rows.Where(row => row.IsChecked).ToArray(), directory, format, ct);
    });

    private async void OnRetry(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_lastExportDirectory is not null)
            await ExportAsync(_rows.Where(row => row.Failed).ToArray(), _lastExportDirectory, _lastExportFormat, ct);
    });

    private async Task ExportAsync(ExportRow[] rows, string directory, DelistedProofExportFormat format, CancellationToken ct)
    {
        if (rows.Length == 0)
        {
            StatusLabel.Text = "请先勾选要导出的剧集。";
            return;
        }

        StatusLabel.Text = "正在检查账号的证明材料配置…";
        var service = await Task.Run(CreateService, ct);
        Directory.CreateDirectory(directory);
        if (!string.Equals(_lastExportDirectory, directory, StringComparison.OrdinalIgnoreCase) || _lastExportFormat != format)
        {
            foreach (var row in _rows)
                row.ResetResult();
        }
        _lastExportDirectory = directory;
        _lastExportFormat = format;
        var succeeded = 0;
        var skipped = 0;
        var failed = 0;
        try
        {
            for (var index = 0; index < rows.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var row = rows[index];
                StatusLabel.Text = $"正在导出 {index + 1}/{rows.Length} · {row.Title}";
                try
                {
                    var result = await Task.Run(() => service.ExportAsync(row.Series, directory, format, ct), ct);
                    row.Failed = false;
                    row.Status = result.Skipped ? "已有成品，已跳过" : "已导出";
                    if (result.Skipped) skipped++;
                    else succeeded++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    row.Failed = true;
                    row.Status = $"失败 · {ex.Message}";
                    failed++;
                }
            }
            StatusLabel.Text = $"导出结束 · 成功 {succeeded}，跳过 {skipped}，失败 {failed}。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusLabel.Text = $"已取消 · 成功 {succeeded}，跳过 {skipped}，失败 {failed}，待处理 {rows.Length - succeeded - skipped - failed}。";
        }
    }

    private DelistedProofExportService CreateService() => new(_account, ClientSettingsStore.Load());

    private void OnOpenOutput(object? sender, RoutedEventArgs e)
    {
        if (_lastExportDirectory is null)
            return;
        try { Process.Start(new ProcessStartInfo(_lastExportDirectory) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { StatusLabel.Text = $"无法打开导出目录 · {ex.Message}"; }
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        if (_operation is null) Close();
        else _operation.Cancel();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_operation is not null)
        {
            e.Cancel = true;
            _operation.Cancel();
        }
        base.OnClosing(e);
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_operation is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        UpdateButtons();
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { StatusLabel.Text = "已取消操作。"; }
        catch (Exception ex) { StatusLabel.Text = ex.Message; }
        finally
        {
            _operation = null;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        var ready = _operation is null;
        ExportControls.IsEnabled = ready;
        ExportButton.IsEnabled = ready && _rows.Count > 0;
        RetryButton.IsEnabled = ready && _rows.Any(row => row.Failed);
        OpenOutputButton.IsEnabled = ready && _lastExportDirectory is not null;
        CancelButton.Content = ready ? "关闭" : "取消操作";
    }

    private ExportRow? CurrentRow()
    {
        if (SeriesList.SelectedItem is ExportRow row)
            return row;
        StatusLabel.Text = "请先在清单中点选一部剧。";
        return null;
    }

    private Task<TikTokDelistedSeries?> ChooseSeriesAsync(string title, IReadOnlyList<TikTokDelistedSeries> candidates)
    {
        var picker = new ComboBox { ItemsSource = candidates.Select(row => $"ID · {row.SeriesId}").ToArray() };
        var content = new StackPanel { Spacing = 10, Children =
        {
            new TextBlock { Text = $"「{title}」对应多部已下架剧集，请选择剧集 ID。", TextWrapping = TextWrapping.Wrap },
            picker,
        } };
        return ShowChoiceAsync<TikTokDelistedSeries>("选择同名剧集", content, "加入",
            () => picker.SelectedIndex >= 0 ? candidates[picker.SelectedIndex] : null);
    }

    private async Task<bool> ConfirmManualAsync(IReadOnlyList<string> titles, string? lookupError)
    {
        var heading = lookupError is not null
            ? $"接口核对未完成 · {lookupError}\n\n以下 {titles.Count} 部可按原文手工加入。"
            : _catalog is null
                ? $"以下 {titles.Count} 部将按粘贴的剧名手工加入，平台状态未核实。"
                : $"以下 {titles.Count} 部未匹配到已下架剧集，按原文手工加入？";
        var content = new StackPanel { Spacing = 10, Children =
        {
            new TextBlock { Text = heading, TextWrapping = TextWrapping.Wrap },
            new ScrollViewer { MaxHeight = 180, Content = new TextBlock { Text = string.Join("\n", titles), TextWrapping = TextWrapping.Wrap } },
        } };
        return await ShowChoiceAsync<string>("确认手工剧名", content, "手工加入", () => "yes") is not null;
    }

    private async Task<T?> ShowChoiceAsync<T>(string title, Control content, string acceptText, Func<T?> select) where T : class
    {
        var dialog = new Window
        {
            Title = title, Width = 540, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var accept = new Button { Content = acceptText };
        accept.Click += (_, _) => { if (select() is { } result) dialog.Close(result); };
        var cancel = new Button { Content = "取消" };
        cancel.Click += (_, _) => dialog.Close(null);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 14, Children = { content, buttons } };
        return await dialog.ShowDialog<T?>(this);
    }

    private sealed class ExportRow(DelistedProofTitle series) : ObservableObject
    {
        private bool _isChecked = true;
        private string _status = "待导出";
        public DelistedProofTitle Series { get; } = series;
        public string Title => Series.Title;
        public string Source => Series.SeriesId is { } id ? $"已下架 · ID {id}" : "手工录入 · 平台状态未核实";
        public bool Failed { get; set; }
        public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }
        public string Status { get => _status; set => SetProperty(ref _status, value); }

        public void ResetResult()
        {
            Failed = false;
            Status = "待导出";
        }
    }
}
