using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

internal sealed class KuaishouShelfReport(KuaishouShelfPreview plan, DateTimeOffset started)
{
    internal KuaishouShelfPreview Plan => plan;
    internal List<ShelfDetail> Items { get; } = new(plan.Skipped);
    internal HashSet<SavedShelfSkip> Released { get; } = [];
    internal string Time => started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    internal string Account => $"{plan.Identity.Nickname}（UID {plan.Identity.UserId}） · " +
        (plan.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版") + " · 新平台";
    internal string Scope => plan.All ? "当前账号全部可上架剧集" : plan.Targets.Length + plan.Skipped.Length == 1
        ? "单部剧集" : "本次勾选的剧集";
    internal int Remaining => plan.Targets.Length + plan.Skipped.Length - Items.Count;
}

public partial class KuaishouShelfResultWindow : Window
{
    private sealed record StatusStyle(ShelfDecision Decision, string Name, string Ink, string Fill);
    private static readonly StatusStyle[] StylesByDecision =
    [
        new(ShelfDecision.Online, "已上架", "#087652", "#E5F8F0"),
        new(ShelfDecision.Pending, "待确认", "#A4570A", "#FFF5DE"),
        new(ShelfDecision.Skipped, "自动跳过", "#465E7B", "#EDF2F8"),
        new(ShelfDecision.Failed, "上架失败", "#C92C34", "#FFF0EF")
    ];

    private KuaishouShelfReport _report = null!;
    private KuaishouOnlineSeriesService _service = null!;
    private ShelfDialogCovers _covers = null!;
    private CancellationToken _token;
    private ShelfDecision? _filter;
    private string _columns = "";
    private bool _changed;
    private bool _releasing;

    public KuaishouShelfResultWindow()
    {
        InitializeComponent();
        Closing += (_, e) => e.Cancel = _releasing && !_token.IsCancellationRequested;
    }

    internal async Task<bool> ShowResultsAsync(Window owner, KuaishouShelfReport report,
        KuaishouOnlineSeriesService service, Func<Uri, CancellationToken, Task<Bitmap>> thumbnail, CancellationToken ct)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _token = life.Token;
        _report = report;
        _service = service;
        _covers = new(thumbnail, _token);
        Account.Text = report.Account;
        Scope.Text = report.Scope;
        Executed.Text = report.Time;
        Subtitle.Text = report.Remaining > 0 ? $"本次操作未完成，还有 {report.Remaining} 部未处理。" :
            report.Items.Any(x => x.Decision == ShelfDecision.Pending) ? "部分剧集仍待确认，请稍后刷新售卖状态。" :
            report.Items.All(x => x.Decision == ShelfDecision.Skipped) ? "本次剧集均已跳过，请查看下方原因。" :
            report.Items.Any(x => x.Decision == ShelfDecision.Failed) ? "部分剧集未能上架，请核对失败原因。" :
            "本次上架处理已完成。";
        ActionHeading.IsVisible = report.Items.Any(x => x.Saved != null);
        _columns = ActionHeading.IsVisible ? "1.1*,94,*,98" : "1.1*,94,*,0";
        Headings.ColumnDefinitions = new(_columns);
        Details.ItemTemplate = new FuncDataTemplate<ShelfDetail>((entry, _) => entry == null ? new Border() : BuildRow(entry));
        foreach (var style in StylesByDecision)
        {
            var button = new Button
            {
                Content = $"{style.Name}  {report.Items.Count(x => x.Decision == style.Decision)} 部",
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold,
                Background = Brush.Parse(style.Fill), Foreground = Brush.Parse(style.Ink),
                BorderThickness = new(2), Padding = new(4, 6), Margin = new(4, 0), CornerRadius = new(7),
                MinHeight = 42, Tag = style
            };
            button.Click += (_, _) =>
            {
                _filter = _filter == style.Decision ? null : style.Decision;
                Filter();
            };
            Filters.Children.Add(button);
        }
        Filter();
        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
        {
            Width = Math.Min(Width, screen.WorkingArea.Width / screen.Scaling * 0.94);
            Height = Math.Min(Height, screen.WorkingArea.Height / screen.Scaling * 0.94);
        }
        try { await ShowDialog(owner); }
        finally { life.Cancel(); _covers.Dispose(); }
        return _changed;
    }

    private void Filter()
    {
        foreach (var button in Filters.Children.OfType<Button>())
            if (button.Tag is StatusStyle style)
                button.BorderBrush = _filter == style.Decision ? Brush.Parse(style.Ink) : Brushes.Transparent;
        var list = _report.Items.Where(x => _filter == null || x.Decision == _filter)
            .OrderBy(x => x.Decision switch
            {
                ShelfDecision.Failed => 0, ShelfDecision.Pending => 1, ShelfDecision.Online => 2, _ => 3
            }).ToArray();
        Details.ItemsSource = list;
        Empty.IsVisible = list.Length == 0;
        Count.Text = _filter == null ? $"共 {list.Length} 部" : $"显示 {list.Length} / {_report.Items.Count} 部";
        if (list.Length > 0) Details.ScrollIntoView(0);
    }

    private static StatusStyle StyleFor(ShelfDetail detail) => StylesByDecision.Single(x => x.Decision == detail.Decision);

    internal static string Explanation(ShelfDetail detail)
    {
        if (detail.Decision == ShelfDecision.Online) return "上架成功";
        var text = detail.Message;
        foreach (var prefix in new[] { "已跳过 · ", "自动跳过 · ", "上架失败 · ", "待确认 · " })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text[prefix.Length..];
        return text;
    }

    private Control BuildRow(ShelfDetail detail)
    {
        var row = detail.Row;
        var style = StyleFor(detail);
        var grid = new Grid { ColumnDefinitions = new(_columns), Height = 76 };
        void Add(Control cell)
        {
            Grid.SetColumn(cell, grid.Children.Count);
            grid.Children.Add(cell);
        }
        var image = new Image { Stretch = Stretch.UniformToFill };
        _covers.Load(image, row);
        var title = new TextBlock { Text = row.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(title, row.Title);
        Add(new DockPanel
        {
            Margin = new(10,0,4,0), VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Border { Child = image, Width = 78, Height = 44, ClipToBounds = true, CornerRadius = new(5),
                    Background = Brush.Parse("#EDF2F8"), Margin = new(0,0,9,0) },
                new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
                    Children = { title, new TextBlock { Text = "ID  " + row.Id, Classes = { "muted" }, TextTrimming = TextTrimming.CharacterEllipsis } } }
            }
        });
        Add(new Border
        {
            Background = Brush.Parse(style.Fill), Padding = new(9,4), CornerRadius = new(14),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock { Text = style.Name, Foreground = Brush.Parse(style.Ink), FontWeight = FontWeight.SemiBold, FontSize = 13 }
        });
        var message = Explanation(detail);
        var reason = KuaishouOnlineSeriesView.ReasonCell(message, message);
        reason.BorderThickness = new(0);
        reason.Padding = new(2,0);
        Add(reason);
        if (detail.Saved is { } entry)
        {
            var button = new Button { Classes = { "secondaryAction", "compactAction", "onlineAction" },
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            UpdateRelease(button, entry);
            ToolTip.SetTip(button, "解除后恢复正常核验，本次不会直接上架。");
            button.Click += async (_, _) =>
            {
                if (_releasing) return;
                _releasing = true;
                Filters.IsEnabled = false;
                button.IsEnabled = false;
                try
                {
                    await _service.ReleaseSkipAsync(_report.Plan, entry, _token);
                    _report.Released.Add(entry);
                    _changed = true;
                    Hint.Text = "已解除跳过，后续上架时将重新核验。";
                }
                catch (Exception ex) { Hint.Text = $"解除失败 · {ex.Message}"; }
                finally
                {
                    _releasing = false;
                    Filters.IsEnabled = true;
                    UpdateRelease(button, entry);
                }
            };
            Add(button);
        }
        return new Border { Child = grid, BorderBrush = Brush.Parse("#DFE7F2"), BorderThickness = new(0,0,0,1) };
    }

    private void UpdateRelease(Button button, SavedShelfSkip entry)
    {
        var released = _report.Released.Contains(entry);
        button.Content = released ? "已解除" : "解除跳过";
        button.IsEnabled = !released;
    }

    private void CloseClick(object? sender, RoutedEventArgs e) => Close();
}
