using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Ui.Views;
using Row = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouOnlineSeriesView
{
    private static readonly HttpClient Covers = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 5_000_000
    };
    private static readonly SemaphoreSlim Slots = new(5);
    private CancellationTokenSource? _images;
    private readonly Dictionary<string, Bitmap> _cache = new();

    private static TextBlock Label(string text, string color = "#223751") => new()
    {
        Text = text, Foreground = Brush.Parse(color), VerticalAlignment = VerticalAlignment.Center,
        FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis
    };

    internal static Border Badge(string text)
    {
        var (ink, fill) = text switch
        {
            "已上架" or "审核通过" or "发布成功" => ("#087652", "#E5F8F0"),
            "审核未通过" => ("#C92C34", "#FFF0EF"),
            "审核中" or "上架中" => ("#A4570A", "#FFF5DE"),
            _ => ("#4B5E77", "#EDF2F8")
        };
        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new(14), Padding = new(9, 4), Background = Brush.Parse(fill), Child = Label(text, ink)
        };
    }

    private void ClearImages()
    {
        _images?.Cancel();
        _images?.Dispose();
        _images = null;
        Rows.Children.Clear();
        foreach (var image in _cache.Values) image.Dispose();
        _cache.Clear();
    }

    private void DrawRows()
    {
        if (_cache.Count > 150) ClearImages();
        _images?.Cancel();
        _images?.Dispose();
        _images = new();
        Rows.Children.Clear();
        foreach (var row in _current)
        {
            var grid = new Grid { ColumnDefinitions = new("44,2.6*,90,106,2.2*,80,108,70"), Height = 76 };
            void Cell(int column, Control control)
            {
                Grid.SetColumn(control, column);
                grid.Children.Add(control);
            }
            var check = new CheckBox { IsChecked = _selected.Contains(row.Id), HorizontalAlignment = HorizontalAlignment.Center };
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true) _selected.Add(row.Id);
                else _selected.Remove(row.Id);
                Counts();
            };
            Cell(0, check);
            var cover = new Image { Stretch = Stretch.UniformToFill };
            _ = LoadCoverAsync(cover, row.Cover, _images.Token);
            var title = Label(row.Title);
            title.FontWeight = FontWeight.SemiBold;
            ToolTip.SetTip(title, row.Title);
            Cell(1, new DockPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Border { Width = 80, Height = 46, Background = Brush.Parse("#EDF2F8"), Margin = new(0,0,10,0),
                        CornerRadius = new(6), ClipToBounds = true, Child = cover },
                    new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4,
                        Children = { title, Label("ID  " + row.Id, "#63748B") } }
                }
            });
            var sale = Badge(row.Sale);
            if (row.ShelfBlock.StartsWith("自动跳过", StringComparison.Ordinal))
                ToolTip.SetTip(sale, row.ShelfBlock);
            Cell(2, sale);
            Cell(3, Badge(row.Audit));
            Cell(4, ReasonCell(row.DisplayReason, row.Reason));

            var category = Label(row.Category);
            category.HorizontalAlignment = HorizontalAlignment.Center;
            Cell(5, category);
            var date = Label(row.Created.Replace(' ', '\n'));
            date.TextAlignment = TextAlignment.Center;
            Cell(6, date);
            var details = new Button { Classes = { "secondaryAction", "compactAction", "onlineAction" }, Content = "详情", HorizontalAlignment = HorizontalAlignment.Center };
            details.Click += async (_, _) => await RunAsync(ct => DetailsAsync(row, ct));
            Cell(7, details);
            Rows.Children.Add(new Border { Child = grid, BorderBrush = Brush.Parse("#DFE7F2"), BorderThickness = new(0,0,0,1) });
        }
    }

    internal static Border ReasonCell(string display, string fullText)
    {
        var reason = Label(display, "#526581");
        reason.TextWrapping = TextWrapping.Wrap;
        reason.MaxLines = 2;
        reason.LineHeight = 19;
        var reasonCell = new Border
        {
            Child = reason, Margin = new(8, 0), Padding = new(8, 0, 0, 0),
            Height = 40, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true,
            BorderThickness = new(2, 0, 0, 0), Background = Brushes.Transparent,
            BorderBrush = fullText.Length > 0 ? Brush.Parse("#E25152") : Brushes.Transparent
        };
        if (fullText.Length > 0)
        {
            ToolTip.SetTip(reasonCell, new ToolTip
            {
                Background = Brushes.Black, BorderThickness = new(0), Padding = new(12, 8),
                Content = new TextBlock
                {
                    Text = fullText, MaxWidth = 420, TextWrapping = TextWrapping.Wrap,
                    LineHeight = 21, FontSize = 14, Foreground = Brushes.White
                }
            });
            ToolTip.SetShowDelay(reasonCell, 250);
        }
        return reasonCell;
    }

    private async Task<Bitmap> ReadThumbnailAsync(Uri uri, CancellationToken ct)
    {
        var disk = _disk;
        var state = _state;
        var key = KuaishouOnlineCache.CoverKey(uri.AbsoluteUri);
        if (disk != null && state != null)
        {
            try
            {
                var cached = await disk.ReadAsync(state.Scope, key, ct);
                if (cached != null) return await Task.Run(() => new Bitmap(new MemoryStream(cached)), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.TraceWarning($"读取缓存封面失败 · {ex.GetType().Name}");
            }
        }
        var bytes = await Covers.GetByteArrayAsync(uri, ct);
        var bitmap = await Task.Run(() => Bitmap.DecodeToWidth(new MemoryStream(bytes), 180), ct);
        if (!ct.IsCancellationRequested && disk != null && state != null)
        {
            try
            {
                var thumbnail = await Task.Run(() =>
                {
                    using var stream = new MemoryStream();
                    bitmap.Save(stream);
                    return stream.ToArray();
                }, ct);
                await disk.SaveCoverAsync(state.Scope, key, thumbnail, ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!ct.IsCancellationRequested) System.Diagnostics.Trace.TraceWarning($"保存缓存封面失败 · {ex.GetType().Name}");
            }
        }
        return bitmap;
    }

    private async Task LoadCoverAsync(Image image, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns) return;
        if (_cache.TryGetValue(url, out var cached)) { image.Source = cached; return; }
        try
        {
            await Slots.WaitAsync(ct);
            try
            {
                var bitmap = await ReadThumbnailAsync(uri, ct);
                if (ct.IsCancellationRequested) { bitmap.Dispose(); return; }
                if (!_cache.TryAdd(url, bitmap)) bitmap.Dispose();
                image.Source = _cache[url];
            }
            finally { Slots.Release(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested) ToolTip.SetTip(image, "封面加载失败");
        }
    }

    private async Task<Bitmap> LoadDetailImageAsync(Uri uri, bool fullSize, CancellationToken ct)
    {
        await Slots.WaitAsync(ct);
        try
        {
            if (!fullSize) return await ReadThumbnailAsync(uri, ct);
            var bytes = await Covers.GetByteArrayAsync(uri, ct);
            return await Task.Run(() => new Bitmap(new MemoryStream(bytes)), ct);
        }
        finally { Slots.Release(); }
    }

    private async Task DetailsAsync(Row row, CancellationToken ct)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var service = _service!;
        var dialog = new KuaishouSeriesDetailWindow(service, row, CanWrite, LoadDetailImageAsync, ct);
        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
        {
            dialog.Width = Math.Min(dialog.Width, screen.WorkingArea.Width / screen.Scaling * 0.94);
            dialog.Height = Math.Min(dialog.Height, screen.WorkingArea.Height / screen.Scaling * 0.94);
        }

        var action = await dialog.ShowDialog<string?>(owner);
        ct.ThrowIfCancellationRequested();
        if (dialog.Series != row)
        {
            row = dialog.Series;
            var offset = Scroller.Offset;
            _all = _all.Select(item => item.Id == row.Id ? row : item).ToArray();
            PersistReasons();
            RenderAt(offset);
        }
        if (action == "video" && dialog.Selection is KuaishouOnlineEpisode episode)
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择修正后的分集视频", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("MP4 视频") { Patterns = ["*.mp4"] }]
            });
            if (files.SingleOrDefault()?.TryGetLocalPath() is not string path ||
                !await ConfirmDialog.ShowAsync(owner, "确认替换分集视频",
                    $"「{service.Account}」《{row.Title}》 ID {row.Id}\n{episode.Label}\n将替换为 {Path.GetFileName(path)}，保存后需在新平台提审。"))
                return;
            ct.ThrowIfCancellationRequested();
            Status.Text = "正在准备补传…";
            InvalidateCurrent();
            await service.ReplaceEpisodeAsync(row, episode, path, new Progress<string>(message =>
            {
                if (_operation?.Token == ct) Status.Text = message;
            }), ct);
            ct.ThrowIfCancellationRequested();
            Refresh(null, new RoutedEventArgs());
            Status.Text = $"《{row.Title}》分集 {episode.Id} 已保存并核对，请在新平台提审。";
        }
        if (action == "shelf") await ShelfAsync([row], ct);
        if (action == "repair") await RepairAsync([row], false, ct);
    }
}
