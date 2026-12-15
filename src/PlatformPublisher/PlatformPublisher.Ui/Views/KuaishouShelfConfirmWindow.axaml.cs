using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouShelfConfirmWindow : Window
{
    private ShelfDialogCovers? _covers;
    internal SavedShelfSkip? ReleaseRequested { get; private set; }

    public KuaishouShelfConfirmWindow() => InitializeComponent();

    internal async Task<bool> ConfirmAsync(Window owner, KuaishouShelfPreview plan,
        Func<Uri, CancellationToken, Task<Bitmap>> thumbnail, CancellationToken ct)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _covers = new(thumbnail, life.Token);
        var edition = plan.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";
        Account.Text = $"{plan.Identity.Nickname}（UID {plan.Identity.UserId}） · {edition} · 新平台";
        Scope.Text = plan.All ? "当前账号全部可上架剧集，忽略页面筛选和勾选" : "仅限本次选择的剧集";
        Count.Text = $"拟上架 {plan.Targets.Length} 部";
        Targets.ItemsSource = plan.Targets;
        Empty.IsVisible = plan.Targets.Length == 0;
        Confirm.IsEnabled = !Empty.IsVisible;
        Skipped.IsVisible = plan.Skipped.Length > 0;
        Skipped.Header = $"自动跳过 {plan.Skipped.Length} 部 · 查看原因";
        foreach (var item in plan.Skipped)
        {
            var line = new DockPanel();
            if (item.Saved is { } entry)
            {
                var release = new Button
                {
                    Content = "解除跳过", Classes = { "secondaryAction", "compactAction", "onlineAction" },
                    Margin = new Avalonia.Thickness(8, 0, 8, 0)
                };
                ToolTip.SetTip(release, "解除后重新核验，不会直接上架。下次定时检查也会恢复处理。");
                release.Click += (_, _) =>
                {
                    ReleaseRequested = entry;
                    Close(false);
                };
                DockPanel.SetDock(release, Dock.Right);
                line.Children.Add(release);
            }
            line.Children.Add(new SelectableTextBlock
            {
                Text = $"《{item.Row.Title}》  ID {item.Row.Id}   ·   {item.Message}",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, LineHeight = 22,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            Reasons.Children.Add(line);
        }
        Skipped.IsExpanded = Empty.IsVisible && Skipped.IsVisible;
        SizeChanged += (_, e) => ReasonsScroll.MaxHeight = Math.Clamp(e.NewSize.Height - 460, 64, 170);
        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
        {
            Width = Math.Min(Width, screen.WorkingArea.Width / screen.Scaling * 0.94);
            Height = Math.Min(Height, screen.WorkingArea.Height / screen.Scaling * 0.94);
        }
        try { return await ShowDialog<bool>(owner); }
        finally
        {
            life.Cancel();
            _covers.Dispose();
        }
    }

    private void CoverChanged(object? sender, EventArgs e)
    {
        if (sender is Image image) _covers?.Load(image, image.DataContext as KuaishouOnlineSeries);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
    private void Accept(object? sender, RoutedEventArgs e) => Close(true);
}
