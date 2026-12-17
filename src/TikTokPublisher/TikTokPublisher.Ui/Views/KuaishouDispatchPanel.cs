using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using TikTokPublisher.Core.Remote;

namespace TikTokPublisher.Ui.Views;

internal sealed class KuaishouDispatchPanel : Grid, IDisposable
{
    private readonly DispatchConfirmSession _session;
    private readonly Func<string, CancellationToken, Task<byte[]?>>? _avatar;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, Task<Bitmap?>> _images = new();
    private readonly Dictionary<(string, string), AccountCard> _groups = new();
    private readonly TextBlock _total = new() { FontSize = 16, FontWeight = FontWeight.Bold };
    private readonly TextBlock _selected = new();
    private readonly CheckBox _all = new() { Content = "全选账号" };
    private readonly TextBlock _timer = new() { FontWeight = FontWeight.SemiBold };
    private readonly ProgressBar _bar = new() { Height = 4, MinHeight = 4 };
    private readonly Button _execute = new() { Classes = { "primaryAction" }, MinWidth = 115 };
    private readonly StackPanel _cards = new() { Spacing = 10, Margin = new Thickness(0, 0, 10, 0) };
    private int _lastSeconds = -1;
    private int _count;
    private bool _updating;

    internal KuaishouDispatchPanel(DispatchConfirmSession session,
        Func<string, CancellationToken, Task<byte[]?>>? avatar, Action<DispatchConfirmDecision> decide)
    {
        _session = session;
        _avatar = avatar;
        RowDefinitions = new("Auto,Auto,Auto,*,Auto");
        RowSpacing = 9;
        _bar.Maximum = session.Countdown.TotalSeconds;
        var pause = new Button { Content = "今日不再接收" };
        var reject = new Button { Content = "全部拒绝" };
        pause.Click += (_, _) => decide(DispatchConfirmDecision.PauseToday);
        reject.Click += (_, _) => decide(DispatchConfirmDecision.RejectOnce);
        _execute.Click += (_, _) => decide(DispatchConfirmDecision.Execute);
        _all.IsCheckedChanged += (_, _) =>
        {
            if (_updating) return;
            _updating = true;
            foreach (var group in _groups.Values)
                if (group.Check.IsEnabled) group.Check.IsChecked = _all.IsChecked == true;
            _updating = false;
            UpdateSummary();
        };
        AddRow(0, Ends(_total, _timer));
        AddRow(1, _bar);
        AddRow(2, Ends(_all, _selected));
        AddRow(3, new ScrollViewer { Content = _cards, MaxHeight = 510 });
        AddRow(4, Ends(pause, new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Children = { reject, _execute }
        }));
    }

    private void AddRow(int index, Control child)
    {
        SetRow(child, index);
        Children.Add(child);
    }

    private static Grid Ends(Control left, Control right)
    {
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(right, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { left, right } };
    }

    internal void Refresh(int seconds)
    {
        var items = _session.Snapshot();
        if (items.Count != _count)
        {
            foreach (var item in items.Skip(_count))
            {
                var key = (item.AccountProfileId, item.Edition);
                if (!_groups.TryGetValue(key, out var group))
                    _groups[key] = group = CreateGroup(item);
                group.List.Children.Add(Drama(item));
                group.Count.Text = $"{group.List.Children.Count} 部";
            }
            _count = items.Count;
            _total.Text = $"{_groups.Count} 个账号 · {_count} 部剧" +
                (items.All(i => i.Episodes > 0) ? $" · {items.Sum(i => (long)i.Episodes)} 集" : "");
            UpdateSummary();
        }
        if (_lastSeconds == seconds) return;
        _lastSeconds = seconds;
        _timer.Text = $"{seconds} 秒后按勾选结果处理";
        _bar.Value = seconds;
        _bar.Foreground = _timer.Foreground = Brush.Parse(seconds <= 5 ? "#BE2727" : seconds <= 10 ? "#A55309" : "#086BC4");
    }

    private void UpdateSummary()
    {
        var selected = _groups.Values.Where(group => group.Check.IsChecked == true).ToArray();
        var count = selected.Sum(group => group.List.Children.Count);
        _selected.Text = $"已选 {selected.Length} 个账号 · {count} 部";
        _execute.Content = $"确认执行 {count} 部";
        _execute.IsEnabled = count > 0;
        _updating = true;
        _all.IsChecked = selected.Length == _groups.Count ? true : count == 0 ? false : null;
        _updating = false;
    }

    private AccountCard CreateGroup(DispatchConfirmItem item)
    {
        var name = string.IsNullOrWhiteSpace(item.AccountName) ? "未命名账号" : item.AccountName;
        var uid = item.AccountUid;
        var suffix = uid.Length >= 4 ? "UID " + uid[^4..] : "档案尾号 " + item.AccountProfileId[Math.Max(0, item.AccountProfileId.Length - 6)..];
        var check = new CheckBox { IsChecked = _session.IsSelected(item), IsEnabled = item.AccountProfileId.Length > 0 };
        var avatar = Picture(uid, true, System.Globalization.StringInfo.GetNextTextElement(name));
        var details = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var edition = DispatchConfirmSession.EditionLabel(item.Edition);
        if (edition.Length > 0)
            details.Children.Add(Chip(edition, edition == "企业版" ? "#7140B8" : "#1264BC", edition == "企业版" ? "#EFE8FF" : "#DDEEFF"));
        details.Children.Add(new TextBlock { Text = suffix, Foreground = Brush.Parse("#526880"), VerticalAlignment = VerticalAlignment.Center });
        var identity = new StackPanel
        {
            Spacing = 3, Children =
            {
                new TextBlock { Text = name, FontSize = 17, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis },
                details
            }
        };
        var count = new TextBlock { FontWeight = FontWeight.SemiBold };
        var list = new StackPanel { Spacing = 8, Margin = new Thickness(44, 10, 14, 12) };
        var fold = new Button { Content = "收起" };
        fold.Click += (_, _) =>
        {
            list.IsVisible = !list.IsVisible;
            fold.Content = list.IsVisible ? "收起" : "展开";
        };
        var row = new Grid { ColumnDefinitions = new("Auto,Auto,*,Auto,Auto"), ColumnSpacing = 10 };
        foreach (var control in new Control[] { check, avatar, identity, count, fold })
        {
            SetColumn(control, row.Children.Count);
            control.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(control);
        }
        var header = new Border { Padding = new Thickness(12, 9), Child = row };
        var card = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), ClipToBounds = true,
            Child = new StackPanel { Children = { header, list } }
        };
        void Paint()
        {
            var active = check.IsChecked == true;
            header.Background = Brush.Parse(active ? "#EAF4FF" : "#F1F3F6");
            card.BorderBrush = Brush.Parse(active ? "#8FC2F3" : "#D7DFE8");
            list.Opacity = active ? 1 : 0.65;
        }
        check.IsCheckedChanged += (_, _) =>
        {
            _session.SetAccountSelected(item, check.IsChecked == true);
            Paint();
            if (!_updating) UpdateSummary();
        };
        header.Tapped += (_, e) =>
        {
            if (check.IsEnabled && e.Source is Visual source &&
                !source.GetSelfAndVisualAncestors().OfType<Button>().Any())
                check.IsChecked = check.IsChecked != true;
        };
        Paint();
        _cards.Children.Add(card);
        return new(check, list, count);
    }

    private Control Drama(DispatchConfirmItem item)
    {
        var meta = new WrapPanel { ItemSpacing = 9, LineSpacing = 4 };
        if (item.Episodes > 0) meta.Children.Add(Chip($"{item.Episodes} 集", "#075FB5", "#E6F1FF"));
        if (item.FirstSeen is { } date)
            meta.Children.Add(new TextBlock { Text = $"首次发现 {date:MM-dd}", Foreground = Brush.Parse("#5B7088"), VerticalAlignment = VerticalAlignment.Center });
        if (item.Backfill is { } old)
            meta.Children.Add(old ? Chip("历史补派", "#934400", "#FFF0DC") : Chip("今日新剧", "#087451", "#DDF7E9"));
        var title = string.IsNullOrWhiteSpace(item.Title) ? "未命名剧集" : item.Title;
        var info = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 6, Children =
            {
                new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, MaxLines = 2,
                    TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis },
                meta
            }
        };
        SetColumn(info, 1);
        return new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Children = { Picture(item.CoverUrl, false, "剧"), info } };
    }

    private static Border Chip(string label, string ink, string fill) => new()
    {
        Background = Brush.Parse(fill), CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2),
        Child = new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse(ink) }
    };

    private Border Picture(string key, bool avatar, string fallback)
    {
        var box = new Border
        {
            Width = avatar ? 48 : 54, Height = avatar ? 48 : 72, CornerRadius = new CornerRadius(avatar ? 24 : 5),
            ClipToBounds = true, Background = Brush.Parse("#DDE8F5"),
            Child = new TextBlock { Text = fallback, FontSize = 18, Foreground = Brush.Parse("#415B77"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        if (key.Length > 0) _ = FillAsync(box, key, avatar);
        return box;
    }

    private async Task FillAsync(Border box, string key, bool avatar)
    {
        var id = (avatar ? "avatar:" : "cover:") + key;
        if (!_images.TryGetValue(id, out var task))
            _images[id] = task = ReadImageAsync(key, avatar, _stop.Token);
        var bitmap = await task;
        if (bitmap is null || _stop.IsCancellationRequested) return;
        box.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        if (!avatar)
        {
            var preview = new Flyout
            {
                Content = new Image { Source = bitmap, Width = 240, Height = 320, Stretch = Stretch.Uniform }
            };
            box.Tapped += (_, _) => preview.ShowAt(box);
        }
    }

    private static readonly HttpClient Covers = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        MaxResponseContentBufferSize = 4 * 1024 * 1024, Timeout = TimeSpan.FromSeconds(6)
    };
    private static readonly SemaphoreSlim Slots = new(4);

    private async Task<Bitmap?> ReadImageAsync(string key, bool avatar, CancellationToken ct)
    {
        try
        {
            return await Task.Run(async () =>
            {
                await Slots.WaitAsync(ct);
                try
                {
                    byte[]? bytes;
                    if (avatar && _avatar != null)
                        bytes = await _avatar(key, ct);
                    else
                    {
                        if (avatar || !Uri.TryCreate(key.StartsWith("//") ? "https:" + key : key, UriKind.Absolute, out var uri)
                            || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length > 0 ||
                            !new[] { ".byteimg.com", ".fqnovelpic.com", ".fqnovel.com", ".zjcdn.com", ".snssdk.com" }
                                .Any(domain => uri.IdnHost.EndsWith(domain, StringComparison.OrdinalIgnoreCase))) return null;
                        bytes = await Covers.GetByteArrayAsync(uri, ct);
                    }
                    if (bytes is null || ct.IsCancellationRequested) return null;
                    using var input = new MemoryStream(bytes);
                    return Bitmap.DecodeToWidth(input, avatar ? 96 : 432);
                }
                finally { Slots.Release(); }
            }, ct);
        }
        catch (Exception) { return null; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var task in _images.Values)
            _ = task.ContinueWith(completed => completed.Result?.Dispose(), TaskScheduler.Default);
        _stop.Dispose();
    }

    private sealed record AccountCard(CheckBox Check, StackPanel List, TextBlock Count);
}
