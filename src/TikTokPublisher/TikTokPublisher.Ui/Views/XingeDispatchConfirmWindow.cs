using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TikTokPublisher.Core.Remote;

namespace TikTokPublisher.Ui.Views;

public static class XingeDispatchConfirmPrompt
{
    public static void Show(DispatchConfirmSession session, CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<byte[]?>>? avatar = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (cancellationToken.IsCancellationRequested || session.Decision.Task.IsCompleted)
                return;
            var window = new XingeDispatchConfirmWindow(session, cancellationToken, avatar);
            window.Show();
        });
    }
}

public sealed class XingeDispatchConfirmWindow : Window
{
    private readonly DispatchConfirmSession _session;
    private readonly TextBlock _body;
    private readonly KuaishouDispatchPanel? _panel;
    private readonly TextBlock _countdown;
    private readonly DispatcherTimer _timer;
    private readonly CancellationToken _cancellationToken;
    private bool _decided;

    public XingeDispatchConfirmWindow(DispatchConfirmSession session, CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<byte[]?>>? avatar = null)
    {
        _session = session;
        var selectAccounts = session.Snapshot().Any(i => i.AccountProfileId.Length > 0);
        _cancellationToken = cancellationToken;
        Title = "XINGE 派单";
        Topmost = true;
        CanResize = false;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Padding = new Avalonia.Thickness(20);

        _body = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _countdown = new TextBlock { FontSize = 16, Margin = new Avalonia.Thickness(0, 12, 0, 12) };
        if (selectAccounts)
        {
            Title = "快手派单确认";
            CanResize = true;
            Width = 680;
            MinWidth = 490;
            MaxHeight = 720;
            Padding = new Avalonia.Thickness(16);
            _panel = new KuaishouDispatchPanel(session, avatar, Decide);
            Content = _panel;
            Closed += (_, _) => _panel.Dispose();
        }

        else
        {
            Content = BuildSimplePrompt();
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) =>
        {
            if (_cancellationToken.IsCancellationRequested)
            {
                _decided = true;
                Close();
                return;
            }
            Refresh();
            if (!_decided && _session.IsExpired(DateTimeOffset.Now))
                Decide(DispatchConfirmDecision.Execute);
        };
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Closing += (_, _) =>
        {
            if (_decided)
                return;
            _decided = true;
            _session.Decision.TrySetResult(DispatchConfirmDecision.Dismissed);
        };
        Refresh();
    }

    private Control BuildSimplePrompt()
    {
        var rejectOnce = new Button { Content = "拒绝本次", MinWidth = 110 };
        var execute = new Button { Content = "立即执行", MinWidth = 110 };
        rejectOnce.Click += (_, _) => Decide(DispatchConfirmDecision.RejectOnce);
        execute.Click += (_, _) => Decide(DispatchConfirmDecision.Execute);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(rejectOnce);
        buttons.Children.Add(execute);

        return new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new ScrollViewer { MaxHeight = 360, Content = _body },
                _countdown,
                buttons,
            },
        };
    }

    private void Refresh()
    {
        var left = _session.RemainingSeconds(DateTimeOffset.Now);
        if (_panel is not null)
            _panel.Refresh(left);
        else
        {
            _body.Text = _session.BodyText();
            _countdown.Text = left <= 0 ? "即将自动执行" : $"{left} 秒后自动执行";
        }
    }

    private void Decide(DispatchConfirmDecision decision)
    {
        if (_decided)
            return;
        _decided = true;
        if (!_cancellationToken.IsCancellationRequested)
            _session.Decision.TrySetResult(decision);
        Close();
    }
}
