using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TikTokPublisher.Core.Remote;

namespace TikTokPublisher.Ui.Views;

public static class XingeDispatchConfirmPrompt
{
    public static void Show(DispatchConfirmSession session, CancellationToken cancellationToken = default)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (cancellationToken.IsCancellationRequested || session.Decision.Task.IsCompleted)
                return;
            var window = new XingeDispatchConfirmWindow(session, cancellationToken);
            window.Show();
        });
    }
}

public sealed class XingeDispatchConfirmWindow : Window
{
    private readonly DispatchConfirmSession _session;
    private readonly TextBlock _body;
    private readonly StackPanel _accounts = new() { Spacing = 8 };
    private readonly bool _selectAccounts;
    private int _renderedCount;
    private readonly TextBlock _countdown;
    private readonly DispatcherTimer _timer;
    private readonly CancellationToken _cancellationToken;
    private bool _decided;

    public XingeDispatchConfirmWindow(DispatchConfirmSession session, CancellationToken cancellationToken = default)
    {
        _session = session;
        _selectAccounts = session.Snapshot().Any(i => i.AccountProfileId.Length > 0);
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
        var rejectOnce = new Button { Content = _selectAccounts ? "全部拒绝" : "拒绝本次", MinWidth = 110 };
        var execute = new Button { Content = _selectAccounts ? "确认选择" : "立即执行", MinWidth = 110 };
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

        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new ScrollViewer { MaxHeight = 360, Content = _selectAccounts ? _accounts : _body },
                _countdown,
                buttons,
            },
        };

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

    private void Refresh()
    {
        if (_selectAccounts)
        {
            var items = _session.Snapshot();
            if (items.Count != _renderedCount)
            {
                _renderedCount = items.Count;
                _accounts.Children.Clear();
                var groups = items.GroupBy(i => (i.AccountProfileId, i.Edition)).ToList();
                _accounts.Children.Add(new TextBlock { Text = $"共 {groups.Count} 个账号，{items.Count} 部剧。勾选执行，未勾选的账号拒绝本次派单。", TextWrapping = TextWrapping.Wrap });
                foreach (var group in groups)
                {
                    var item = group.First();
                    var id = item.AccountProfileId;
                    var suffix = groups.Count(g => g.First().AccountName == item.AccountName) > 1
                        ? $" · 档案尾号 {id[Math.Max(0, id.Length - 6)..]}" : "";
                    var check = new CheckBox
                    {
                        Content = $"{item.AccountName} · {DispatchConfirmSession.EditionLabel(item.Edition)}{suffix}（{group.Count()} 部）",
                        IsChecked = _session.IsSelected(item),
                        IsEnabled = id.Length > 0
                    };
                    check.IsCheckedChanged += (_, _) => _session.SetAccountSelected(item, check.IsChecked == true);
                    _accounts.Children.Add(check);
                    foreach (var entry in group)
                        _accounts.Children.Add(new TextBlock { Text = "· " + entry.Title, Margin = new Avalonia.Thickness(30, 0, 0, 0), TextWrapping = TextWrapping.Wrap });
                }
            }
        }
        else _body.Text = _session.BodyText();
        var left = _session.RemainingSeconds(DateTimeOffset.Now);
        _countdown.Text = _selectAccounts ? $"{left} 秒后按勾选结果处理" :
            left <= 0 ? "即将自动执行" : $"{left} 秒后自动执行";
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
