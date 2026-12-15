using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouLoginDiagnosticsDialog : Window
{
    private readonly StringBuilder _report = new();
    private readonly IReadOnlyList<PublishJob> _jobs;
    private CancellationTokenSource? _running;
    private bool _closed;

    public KuaishouLoginDiagnosticsDialog() : this([]) { }

    internal KuaishouLoginDiagnosticsDialog(IReadOnlyList<PublishJob> jobs)
    {
        InitializeComponent();
        _jobs = jobs;
        Scope.Items.Add($"当前工作区全部账号（{jobs.Count}）");
        for (int i = 0; i < jobs.Count; i++) Scope.Items.Add($"{i + 1}. {jobs[i].AccountName}");
        Scope.SelectedIndex = 0;
        Opened += async (_, _) => await RunAsync(false);
        Closed += (_, _) => { _closed = true; _running?.Cancel(); };
    }

    private async void OnLocal(object? sender, RoutedEventArgs e) => await RunAsync(false);
    private async void OnOnline(object? sender, RoutedEventArgs e) => await RunAsync(true);
    private void OnStop(object? sender, RoutedEventArgs e) => _running?.Cancel();
    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private async Task RunAsync(bool online)
    {
        if (_running is not null) return;
        if (_jobs.Count == 0)
        {
            Local.IsEnabled = Online.IsEnabled = false;
            Status.Text = KuaishouLoginDiagnostics.DescribeEmptyWorkspace();
            _report.Clear();
            _report.AppendLine(KuaishouLoginDiagnostics.EnvironmentReport()).AppendLine(Status.Text);
            Copy.IsEnabled = !_closed;
            return;
        }
        using var operation = new CancellationTokenSource();
        _running = operation;
        var token = operation.Token;
        Scope.IsEnabled = Local.IsEnabled = Online.IsEnabled = Copy.IsEnabled = false;
        Stop.IsEnabled = true;
        Rows.Children.Clear();
        _report.Clear();
        int selected = Scope.SelectedIndex - 1;
        int total = selected < 0 ? _jobs.Count : 1;
        int done = 0, passed = 0;
        Progress.Value = 0;
        Progress.Maximum = total;
        var mode = online ? "联网验证" : "本地检查";
        Status.Text = "正在检查客户端组件…";
        try
        {
            await using var diagnostics = new KuaishouLoginDiagnostics();
            _report.AppendLine($"快手登录态诊断 · {mode}").AppendLine(await Task.Run(KuaishouLoginDiagnostics.EnvironmentReport, token));
            for (int i = 0; i < _jobs.Count; i++)
            {
                if (selected >= 0 && selected != i) continue;
                token.ThrowIfCancellationRequested();
                var job = _jobs[i];
                Status.Text = $"{mode}  {done + 1} / {total}   {job.AccountName}";
                var result = await Task.Run(() => diagnostics.CheckAsync(job, online, token), token);
                token.ThrowIfCancellationRequested();
                var edition = job.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";
                var label = $"#{i + 1} {edition}";
                AddRow(label + " · " + job.AccountName, result);
                _report.AppendLine($"{label} | {result.File} | 接口 {result.Api} | 浏览器 {result.Browser} | {result.Advice}");
                if (result.Api == "在线" && result.Browser == "在线") passed++;
                Progress.Value = ++done;
            }
            if (online) _report.AppendLine("Chromium " + diagnostics.BrowserVersion);
            Status.Text = online ? $"已验证 {done} 个账号，两项检查均通过 {passed} 个，需查看 {done - passed} 个。"
                : $"已检查 {done} 个账号的本地文件。点击「联网验证」检查登录是否有效。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status.Text = $"已停止，完成 {done} / {total}。";
        }
        catch (Exception ex)
        {
            Status.Text = $"诊断中断，完成 {done} / {total} · {ex.GetType().Name}";
        }
        finally
        {
            _running = null;
            Stop.IsEnabled = false;
            Scope.IsEnabled = Local.IsEnabled = Online.IsEnabled = true;
            _report.AppendLine(Status.Text);
            Copy.IsEnabled = !_closed;
        }
    }

    private void AddRow(string label, KuaishouLoginDiagnostics.Result result)
    {
        var grid = new Grid { ColumnDefinitions = new("2*,1.6*,1.5*,3*"), RowDefinitions = new("Auto,Auto"),
            ColumnSpacing = 10, RowSpacing = 6 };
        void Cell(string text, int column, int row = 0)
        {
            var color = row == 1 ? "#61738C" : column is 1 or 2 && text != "未验证" && text != "—"
                ? text == "在线" ? "#087953" : "#B44A0B" : "#162B47";
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse(color),
                FontSize = row == 1 ? 12 : 14, FontWeight = column == 0 && row == 0 ? FontWeight.SemiBold : FontWeight.Normal };
            Grid.SetColumn(block, column);
            Grid.SetRow(block, row);
            if (row == 1) Grid.SetColumnSpan(block, 4);
            grid.Children.Add(block);
        }
        Cell(label, 0);
        Cell(result.Api, 1);
        Cell(result.Browser, 2);
        Cell(result.Advice, 3);
        Cell(result.File, 0, 1);
        Rows.Children.Add(new Border { Padding = new Thickness(14, 11), BorderBrush = Brush.Parse("#DFE8F3"),
            BorderThickness = new Thickness(0, 0, 0, 1), Child = grid });
    }

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard is null) { Status.Text = "剪贴板不可用。"; return; }
            await Clipboard.SetTextAsync(_report.ToString());
            Status.Text = "已复制脱敏报告。";
        }
        catch (Exception) { Status.Text = "复制失败，请检查剪贴板后重试。"; }
    }
}
