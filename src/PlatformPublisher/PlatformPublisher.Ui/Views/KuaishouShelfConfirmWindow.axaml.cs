using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouShelfConfirmWindow : Window
{
    private readonly Dictionary<string, Task<Bitmap>> _covers = new();
    private Func<Uri, CancellationToken, Task<Bitmap>>? _thumbnail;
    private CancellationToken _token;

    public KuaishouShelfConfirmWindow() => InitializeComponent();

    internal async Task<bool> ConfirmAsync(Window owner, KuaishouShelfPreview plan,
        Func<Uri, CancellationToken, Task<Bitmap>> thumbnail, CancellationToken ct)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _token = life.Token;
        _thumbnail = thumbnail;
        var edition = plan.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";
        Account.Text = $"{plan.Identity.Nickname}（UID {plan.Identity.UserId}） · {edition} · 新平台";
        Scope.Text = plan.All ? "当前账号全部可上架剧集，忽略页面筛选和勾选" : "仅限本次选择的剧集";
        Count.Text = $"拟上架 {plan.Targets.Length} 部";
        Targets.ItemsSource = plan.Targets;
        Empty.IsVisible = plan.Targets.Length == 0;
        Confirm.IsEnabled = !Empty.IsVisible;
        Skipped.IsVisible = plan.Skipped.Length > 0;
        Skipped.Header = $"跳过 {plan.Skipped.Length} 部 · 查看原因";
        Reasons.Text = string.Join("\n", plan.Skipped.Select(x => $"《{x.Row.Title}》  ID {x.Row.Id}   ·   {x.Message}"));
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
            foreach (var task in _covers.Values) _ = ReleaseAsync(task);
        }
    }

    private async void CoverChanged(object? sender, EventArgs e)
    {
        if (sender is not Image image) return;
        image.Source = null;
        if (_thumbnail == null || _token.IsCancellationRequested || image.DataContext is not KuaishouOnlineSeries row ||
            !Uri.TryCreate(row.Cover, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns) return;
        if (!_covers.TryGetValue(row.Cover, out var task)) _covers[row.Cover] = task = _thumbnail(uri, _token);
        try
        {
            var bitmap = await task;
            if (!_token.IsCancellationRequested && ReferenceEquals(image.DataContext, row)) image.Source = bitmap;
        }
        catch (Exception) when (task.IsCanceled || task.IsFaulted)
        {
            if (!_token.IsCancellationRequested) ToolTip.SetTip(image, "封面加载失败");
        }
    }

    private static async Task ReleaseAsync(Task<Bitmap> task)
    {
        try { (await task).Dispose(); }
        catch when (!task.IsCompletedSuccessfully) { }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close(false);
    private void Accept(object? sender, RoutedEventArgs e) => Close(true);
}
