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

    private static Border Badge(string text)
    {
        var (ink, fill) = text switch
        {
            "已上架" or "审核通过" => ("#087652", "#E5F8F0"),
            "审核未通过" => ("#C92C34", "#FFF0EF"),
            "审核中" or "待上架" => ("#A4570A", "#FFF5DE"),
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
            Cell(2, Badge(row.Sale));
            Cell(3, Badge(row.Audit));
            var reason = Label(row.DisplayReason, "#61728B");
            reason.TextWrapping = TextWrapping.Wrap;
            reason.MaxLines = 2;
            ToolTip.SetTip(reason, new TextBlock { Text = row.DisplayReason, MaxWidth = 460, TextWrapping = TextWrapping.Wrap });
            Cell(4, new Border { Child = reason, BorderThickness = new(row.Reason.Length > 0 ? 2 : 0,0,0,0),
                BorderBrush = Brush.Parse("#E25152"), Margin = new(8,16), Padding = new(8,0,0,0) });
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

    private async Task DetailsAsync(Row row, CancellationToken ct)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var service = _service!;
        var dialog = new Window { Title = "快手线上剧集详情", Width = 730, Height = 540, MinWidth = 480,
            MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ApplyDialogStyles(dialog);
        var basic = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(12) };
        var episodes = new ListBox { Margin = new(8) };
        var audit = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(12),
            Text = $"{row.Audit}\n\n{row.DisplayReason}\n\n{(row.Rejected ? row.Plan : "")}" };
        var tabs = new TabControl();
        foreach (var (title, text) in new (string, Control)[] { ("基本信息", basic), ("分集信息", episodes), ("审核信息", audit) })
            tabs.Items.Add(new TabItem { Header = title, Content = text == episodes ? episodes : new ScrollViewer { Content = text } });
        var refresh = new Button { Classes = { "contentAction", "compactAction", "onlineAction" }, Content = "刷新详情" };
        var shelf = new Button { Classes = { "repairAction", "compactAction", "onlineAction" }, Content = "上架", IsEnabled = row.CanShelf && CanWrite };
        var fix = new Button { Classes = { "repairAction", "compactAction", "onlineAction" }, Content = "过审修复", IsEnabled = row.Rejected && CanWrite };
        var video = new Button { Classes = { "contentAction", "compactAction", "onlineAction" }, Content = "补传所选集", IsVisible = CanWrite && row.Rejected && row.Editable, IsEnabled = false };
        episodes.SelectionChanged += (_, _) => video.IsEnabled = episodes.SelectedItem is KuaishouOnlineEpisode;
        video.Click += (_, _) => dialog.Close("video");
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { refresh, video, shelf, fix } };
        DockPanel.SetDock(footer, Dock.Bottom);
        dialog.Content = new DockPanel { Margin = new(18), Children = { footer, tabs } };
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task ReadAsync()
        {
            refresh.IsEnabled = false;
            var header = $"{row.Title}  ·  ID {row.Id}\n{service.Account}  ·  {row.Category}  ·  {row.Sale}  ·  {row.Created}\n\n";
            basic.Text = header + "正在读取资料…";
            episodes.ItemsSource = new[] { "正在获取分集…" };
            try
            {
                if (row.Rejected)
                {
                    var fresh = await service.WithReasonsAsync([row with { Reason = "" }], life.Token);
                    life.Token.ThrowIfCancellationRequested();
                    row = fresh[0];
                    audit.Text = $"{row.Audit}\n\n{row.DisplayReason}\n\n{row.Plan}";
                    ApplyReasons(fresh);
                }
                var data = await service.DetailsAsync(row.Id, life.Token);
                basic.Text = header + $"共 {data.Episodes.Count} 集\n\n{data.Description}";
                episodes.ItemsSource = data.Episodes;
            }
            catch (Exception ex) { if (row.Rejected && row.Reason.Length == 0) audit.Text = ex.Message; basic.Text = header + ex.Message; episodes.ItemsSource = new[] { ex.Message }; }
            finally { refresh.IsEnabled = true; }
        }
        refresh.Click += async (_, _) => await ReadAsync();
        shelf.Click += (_, _) => dialog.Close("shelf");
        fix.Click += (_, _) => dialog.Close("repair");
        dialog.Opened += async (_, _) => await ReadAsync();
        var action = await dialog.ShowDialog<string?>(owner);
        life.Cancel();
        ct.ThrowIfCancellationRequested();
        if (action == "video" && episodes.SelectedItem is KuaishouOnlineEpisode episode)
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
        if (action == "shelf") await ShelfAsync([row], false, ct);
        if (action == "repair") await RepairAsync([row], false, ct);
    }
}
