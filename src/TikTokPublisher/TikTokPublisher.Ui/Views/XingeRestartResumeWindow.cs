using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TikTokPublisher.Core.Remote;

namespace TikTokPublisher.Ui.Views;

public enum RestartResumeDecision { Dismiss, Execute, PauseToday }

public static class XingeRestartResumePrompt
{
    public static async Task<bool> ConfirmAsync(DispatchConfirmSession session) =>
        await ChooseAsync(session, allowPauseToday: false) == RestartResumeDecision.Execute;

    public static Task<RestartResumeDecision> ChooseAsync(DispatchConfirmSession session, bool allowPauseToday)
    {
        var done = new TaskCompletionSource<RestartResumeDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Open()
        {
            if (done.Task.IsCompleted)
                return;
            var window = new XingeRestartResumeWindow(session, done, allowPauseToday);
            window.Show();
        }

        if (Dispatcher.UIThread.CheckAccess())
            Open();
        else
            Dispatcher.UIThread.Post(Open);
        return done.Task;
    }
}

public sealed class XingeRestartResumeWindow : Window
{
    private readonly DispatchConfirmSession _session;
    private readonly TaskCompletionSource<RestartResumeDecision> _done;
    private readonly TextBlock _body;
    private readonly TextBlock _countdown;
    private readonly DispatcherTimer _timer;
    private bool _decided;

    public XingeRestartResumeWindow(DispatchConfirmSession session, TaskCompletionSource<RestartResumeDecision> done, bool allowPauseToday)
    {
        _session = session;
        _done = done;
        Title = "继续执行已下发剧集";
        Topmost = true;
        CanResize = false;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Padding = new Avalonia.Thickness(20);

        _body = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _countdown = new TextBlock { FontSize = 16, Margin = new Avalonia.Thickness(0, 12, 0, 12) };
        var execute = new Button { Content = "立即执行", MinWidth = 110 };
        var dismiss = new Button { Content = "暂不执行", MinWidth = 110 };
        execute.Click += (_, _) => Finish(RestartResumeDecision.Execute);
        dismiss.Click += (_, _) => Finish(RestartResumeDecision.Dismiss);
        var pause = new Button { Content = "今日不再执行", MinWidth = 110, IsVisible = allowPauseToday };
        pause.Click += (_, _) => Finish(RestartResumeDecision.PauseToday);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { dismiss, pause, execute },
        };

        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new ScrollViewer { MaxHeight = 360, Content = _body },
                _countdown,
                buttons,
            },
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) =>
        {
            Refresh();
            if (!_decided && _session.IsExpired(DateTimeOffset.Now))
                Finish(RestartResumeDecision.Execute);
        };
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Closing += (_, _) =>
        {
            if (_decided)
                return;
            _decided = true;
            _done.TrySetResult(RestartResumeDecision.Dismiss);
        };
        Refresh();
    }

    private void Refresh()
    {
        _body.Text = "客户端已重启。手动停止或上次退出时没跑完的剧，将在本机继续执行。"
            + Environment.NewLine
            + Environment.NewLine
            + _session.BodyText();
        var left = _session.RemainingSeconds(DateTimeOffset.Now);
        _countdown.Text = left <= 0 ? "即将自动执行" : $"{left} 秒后自动执行";
    }

    private void Finish(RestartResumeDecision decision)
    {
        if (_decided)
            return;
        _decided = true;
        _done.TrySetResult(decision);
        Close();
    }
}
