using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Row = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouOnlineSeriesView
{
    private async void Repair(object? sender, RoutedEventArgs e)
    {
        var all = sender == AllFix;
        await RunAsync(ct => RepairAsync(_all.Where(x => x.Rejected && (all || _selected.Contains(x.Id))).ToArray(), all, ct));
    }

    private async Task RepairAsync(Row[] targets, bool all, CancellationToken ct)
    {
        var service = _service!;
        if (targets.Any(x => x.Reason.Length == 0))
        {
            Status.Text = "正在读取审核原因…";
            targets = await service.WithReasonsAsync(targets, ct);
            ct.ThrowIfCancellationRequested();
            ApplyReasons(targets);
            Status.Text = $"已核对 {targets.Length} 部剧集，{targets.Count(x => x.Reason.Length == 0)} 部未取得原因。";
        }
        int count = targets.Count(x => x.CanRepair);
        var plan = targets.Select(row => new[] { service.Account, row.Id, row.Title,
            (row.CanRepair ? "拟执行" : "需人工处理") + $" · {row.Plan}    {row.DisplayReason}" }).ToArray();
        var message = $"「{service.Account}」 · 新平台 · {(all ? "全部修复将忽略页面筛选" : "仅处理所选剧集")}\n" +
            $"审核未通过 {targets.Length} 部，尝试修复 {count} 部，人工处理 {targets.Length - count} 部。\n" +
            "开始后将直接保存可编辑的线上资料，AI 生成可能产生费用。保存后请在新平台核对并提审。";
        if (!await ShowResultsAsync("快手过审修复", message, plan, count > 0)) return;
        ct.ThrowIfCancellationRequested();
        InvalidateCurrent();
        _state!.ShelfReport = null;
        _results.Clear();
        Status.Text = "正在核对线上资料…";
        await service.RepairAsync(targets, (row, result) =>
        {
            ct.ThrowIfCancellationRequested();
            _results.Add([service.Account, row.Id, row.Title, result]);
            Status.Text = $"已处理 {_results.Count}/{targets.Length} · {row.Title} · {result}";
        }, ct);
        ct.ThrowIfCancellationRequested();
        var completed = _results.ToArray();
        Refresh(null, new RoutedEventArgs());
        Status.Text = $"已处理 {completed.Length}/{targets.Length} 部，请核对操作结果。";
        await ShowResultsAsync("修复结果", Status.Text, completed, false);
    }

    private async void ShowReport(object? sender, RoutedEventArgs e)
    {
        if (_state?.ShelfReport is { } report)
            await RunAsync(ct => ShowShelfReportAsync(report, ct));
        else if (_state != null)
            await ShowResultsAsync("操作结果", $"共 {_results.Count} 条记录", _results.ToArray(), false);
    }

    private async Task<bool> ShowResultsAsync(string title, string message, string[][] lines, bool confirm)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;
        var window = new Window { Title = title, Width = 800, Height = 560, MinWidth = 480, MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ApplyDialogStyles(window);
        var header = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new(0,0,0,14) };
        var save = new Button { Classes = { "fileAction", "compactAction", "onlineAction" }, Content = "导出 CSV" };
        var close = new Button { Classes = { "neutralAction", "compactAction", "onlineAction" }, Content = "关闭" };
        var start = new Button { Classes = { "primaryAction", "compactAction", "onlineAction" }, Content = "开始修复并保存", IsVisible = confirm };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0,12,0,0),
            HorizontalAlignment = HorizontalAlignment.Right, Children = { save, close, start } };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        var content = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap,
            Text = string.Join("\n\n", lines.Select(line => $"《{line[2]}》  ID {line[1]}\n{line[3]}")) };
        window.Content = new DockPanel { Margin = new(18), Children = { header, footer, new ScrollViewer { Content = content } } };
        start.Click += (_, _) => window.Close(true);
        close.Click += (_, _) => window.Close(false);
        save.Click += async (_, _) =>
        {
            try
            {
                var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    SuggestedFileName = $"快手{title}-{DateTime.Now:yyyyMMdd-HHmmss}.csv", DefaultExtension = "csv"
                });
                if (file == null) return;
                await using var stream = await file.OpenWriteAsync();
                if (stream.CanSeek) stream.SetLength(0);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
                await writer.WriteLineAsync("账号,剧集ID,原剧名,操作与结果");
                foreach (var line in lines) await writer.WriteLineAsync(string.Join(",", line.Select(Csv)));
                save.Content = "已导出";
            }
            catch (Exception ex) { header.Text = message + "\n导出失败 · " + ex.Message; }
        };
        return await window.ShowDialog<bool>(owner);
    }

    private static string Csv(string value)
    {
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
