using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PlatformPublisher.Kuaishou.Publishing;
using Service = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeriesService;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouSeriesDetailWindow
{
    private const string Columns = "76,2.5*,104,3.5*,90,86";
    private readonly Dictionary<string, Task<Bitmap>> _images = [];
    private int _page = 1;

    private void SetupTable()
    {
        Headings.ColumnDefinitions = new(Columns);
        foreach (var label in new[] { "集数", "横版封面 / 标题（ID）", "审核状态", "审核错误信息", "已上传视频", "视频时长" })
        {
            var heading = Center(label);
            heading.FontWeight = FontWeight.SemiBold;
            Grid.SetColumn(heading, Headings.Children.Count);
            Headings.Children.Add(heading);
        }
        SizeBox.ItemsSource = new[] { 10, 20, 50, 100 };
        SizeBox.SelectedIndex = 0;
        SizeBox.SelectionChanged += (_, _) => Navigate(1);
        OnlyErrors.IsCheckedChanged += (_, _) => Navigate(1);
        Prev.Click += (_, _) => Navigate(_page - 1);
        Next.Click += (_, _) => Navigate(_page + 1);
        Jump.Click += (_, _) => Navigate((int)(PageNumber.Value ?? 1));
        RenderEpisodes();
    }

    private static TextBlock Center(string text) => new()
    {
        Text = text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13
    };

    private void Navigate(int page)
    {
        _page = page;
        Selection = null;
        RenderEpisodes();
        BodyScroll.Offset = default;
    }

    private async Task RefreshEpisodesAsync()
    {
        RetryEpisodes.IsEnabled = false;
        EpisodeHint.IsVisible = true;
        EpisodeHint.Text = "正在读取分集…";
        Selection = null;
        Video.IsEnabled = false;
        Body.IsEnabled = false;
        try
        {
            var episodes = await Service.ReadEpisodesAsync(await SessionAsync(), Series.Id, _ct);
            _ct.ThrowIfCancellationRequested();
            _episodes = episodes;
            RenderInfo();
            EpisodeHint.Text = episodes.Warning;
        }
        catch (Exception ex)
        {
            if (!_ct.IsCancellationRequested) EpisodeHint.Text = ex.Message;
        }
        finally
        {
            EpisodeHint.IsVisible = !string.IsNullOrEmpty(EpisodeHint.Text);
            RetryEpisodes.Content = EpisodeHint.IsVisible ? "重试分集" : "刷新分集";
            RetryEpisodes.IsEnabled = Body.IsEnabled = true;
            if (!_ct.IsCancellationRequested) RenderEpisodes();
        }
    }

    private KuaishouOnlineEpisode WithAudit(KuaishouOnlineEpisode episode)
    {
        if (_audit == null) return episode;
        var reasons = _audit.EpisodeReasons;
        var failure = reasons.GetValueOrDefault(episode.Id) ?? reasons.GetValueOrDefault("#" + episode.Number);
        return string.IsNullOrEmpty(failure) || failure == episode.Reason ? episode
            : episode with { Reason = episode.Reason.Length == 0 ? failure : episode.Reason + "；" + failure };
    }

    private void RenderEpisodes()
    {
        var rows = (_episodes?.Rows ?? []).Select(WithAudit)
            .Where(x => OnlyErrors.IsChecked != true || x.Abnormal).ToArray();
        var size = (int)(SizeBox.SelectedItem ?? 10);
        var pages = Math.Max(1, (rows.Length + size - 1) / size);
        _page = Math.Clamp(_page, 1, pages);
        PageNumber.Maximum = pages;
        PageNumber.Value = _page;
        Prev.IsEnabled = _page > 1;
        Next.IsEnabled = _page < pages;
        PageText.Text = $"第 {_page} / {pages} 页";
        Total.Text = $"共 {rows.Length} 集";
        Empty.IsVisible = rows.Length == 0;
        Empty.Text = _episodes == null ? "" : OnlyErrors.IsChecked == true ? "暂无异常分集" : "暂无分集";
        Body.Children.Clear();
        var visible = rows.Skip((_page - 1) * size).Take(size).ToArray();
        Selection = visible.FirstOrDefault(x => x.Id == Selection?.Id);
        foreach (var episode in visible) AddEpisode(episode);
        RenderHeader();
    }

    private void AddEpisode(KuaishouOnlineEpisode ep)
    {
        var grid = new Grid { ColumnDefinitions = new(Columns), Height = 70 };
        void Add(Control control)
        {
            Grid.SetColumn(control, grid.Children.Count);
            grid.Children.Add(control);
        }
        Add(Center($"第 {ep.Number} 集"));
        var cover = new Image { Width = 78, Height = 44, Stretch = Stretch.UniformToFill, ClipToBounds = true, Margin = new(0,0,10,0) };
        LoadImage(cover, ep.Cover);
        var title = new TextBlock { Text = Value(ep.Title), FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(title, ep.Title);
        Add(new DockPanel
        {
            Margin = new(4,0), VerticalAlignment = VerticalAlignment.Center,
            Children = { cover, new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
                Children = { title, new TextBlock { Text = "ID  " + ep.Id, Classes = { "note" }, TextTrimming = TextTrimming.CharacterEllipsis } } } }
        });
        Add(KuaishouOnlineSeriesView.Badge(Value(ep.Status)));
        Add(KuaishouOnlineSeriesView.ReasonCell(Value(ep.Reason), ep.Reason));
        Add(Center(ep.Uploaded));
        Add(Center(ep.Duration));
        var border = new Border { Child = grid, BorderBrush = Brush.Parse("#DFE7F2"), BorderThickness = new(0,0,0,1),
            Background = Selection?.Id == ep.Id ? Brush.Parse("#E5F1FF") : Brushes.Transparent };
        border.PointerPressed += (_, _) =>
        {
            foreach (var child in Body.Children.OfType<Border>()) child.Background = Brushes.Transparent;
            Selection = ep;
            border.Background = Brush.Parse("#E5F1FF");
            RenderHeader();
        };
        Body.Children.Add(border);
    }

    private async void LoadImage(Image image, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.IsLoopback ||
            uri.HostNameType != UriHostNameType.Dns || _ct.IsCancellationRequested) return;
        if (!_images.TryGetValue(url, out var task)) _images[url] = task = _loadImage(uri, false, _ct);
        try
        {
            var bitmap = await task;
            if (!_ct.IsCancellationRequested) image.Source = bitmap;
        }
        catch (Exception)
        {
            if (_images.GetValueOrDefault(url) == task) _images.Remove(url);
        }
    }

    private static async Task ReleaseImageAsync(Task<Bitmap> task)
    {
        try { (await task).Dispose(); }
        catch when (!task.IsCompletedSuccessfully) { }
    }

    private async Task PreviewAsync()
    {
        if (Poster.Source == null) return;
        var image = new Image { Source = Poster.Source, Stretch = Stretch.Uniform };
        var preview = new Window { Title = Series.Title, Width = Width * 0.8, Height = Height * 0.8,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = image, Background = Brushes.Black };
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        Bitmap? full = null;
        preview.Opened += async (_, _) =>
        {
            try
            {
                var bitmap = await _loadImage(new Uri(Series.Cover), true, life.Token);
                if (life.IsCancellationRequested) bitmap.Dispose();
                else image.Source = full = bitmap;
            }
            catch (Exception) { if (!life.IsCancellationRequested) preview.Title = Series.Title + " · 原图加载失败，显示缩略图"; }
        };
        try { await preview.ShowDialog(this); }
        finally { life.Cancel(); full?.Dispose(); }
    }
}
