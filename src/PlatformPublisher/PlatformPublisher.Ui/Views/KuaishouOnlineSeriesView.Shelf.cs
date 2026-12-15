using Avalonia.Controls;
using Avalonia.Interactivity;
using PlatformPublisher.Kuaishou.Publishing;
using Row = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouOnlineSeriesView
{
    private async void Shelf(object? sender, RoutedEventArgs e) =>
        await RunAsync(ct => ShelfAsync(sender == AllShelf ? null : _all.Where(x => _selected.Contains(x.Id)).ToArray(), ct));

    private async Task ShelfAsync(Row[]? selected, CancellationToken ct)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _service is not { } service || !CanWrite) return;
        Status.Text = selected == null ? "正在核对当前账号全部可上架剧集，忽略页面筛选…" : "正在核对所选剧集…";
        KuaishouShelfPreview plan;
        while (true)
        {
            plan = await service.PreviewShelfAsync(selected, ct);
            ct.ThrowIfCancellationRequested();
            Status.Text = $"拟上架 {plan.Targets.Length} 部，自动跳过 {plan.Skipped.Length} 部。";
            var dialog = new KuaishouShelfConfirmWindow();
            var confirmed = await dialog.ConfirmAsync(owner, plan,
                (uri, token) => LoadDetailImageAsync(uri, false, token), ct);
            ct.ThrowIfCancellationRequested();
            if (dialog.ReleaseRequested is { } saved)
            {
                await service.ReleaseSkipAsync(plan, saved, ct);
                ct.ThrowIfCancellationRequested();
                _state?.ShelfReport?.Released.Add(saved);
                InvalidateCurrent();
                Status.Text = "已解除跳过，正在重新核对上架名单…";
                continue;
            }
            if (confirmed && plan.Targets.Length > 0) break;
            Status.Text = plan.Targets.Length == 0 ? $"暂无可上架剧集，自动跳过 {plan.Skipped.Length} 部。" : "已取消上架。";
            if (_state?.Invalid == true) Refresh(null, new RoutedEventArgs());
            return;
        }

        InvalidateCurrent();
        _results.Clear();
        var report = new KuaishouShelfReport(plan, DateTimeOffset.Now);
        _state!.ShelfReport = report;
        var results = report.Items;
        Status.Text = "正在复核发布账号…";
        try
        {
            await service.ExecuteShelfAsync(plan, result =>
            {
                results.Add(result);
                if (!ct.IsCancellationRequested)
                    Status.Text = $"正在上架 {results.Count - plan.Skipped.Length}/{plan.Targets.Length} · {result.Row.Title}";
            }, ct);
        }
        finally
        {
            if (_operation?.Token == ct)
            {
                var online = results.Where(x => x.Decision == ShelfDecision.Online).Select(x => x.Row.Id).ToHashSet();
                if (online.Count > 0)
                {
                    _all = _all.Select(x => online.Contains(x.Id) ? x with { Sale = "已上架", ShelfStatus = KuaishouNativeShelfApiClient.Online, CanShelf = false, ShelfBlock = "已上架" } : x).ToArray();
                    SaveChanges();
                    RenderAt(Scroller.Offset);
                }
                if (!ct.IsCancellationRequested) Refresh(null, new RoutedEventArgs());
            }
        }
        ct.ThrowIfCancellationRequested();
        int Count(ShelfDecision decision) => results.Count(x => x.Decision == decision);
        var summary = $"已上架 {Count(ShelfDecision.Online)} 部，待确认 {Count(ShelfDecision.Pending)} 部，" +
            $"已跳过 {Count(ShelfDecision.Skipped)} 部，失败 {Count(ShelfDecision.Failed)} 部。";
        Status.Text = summary;
        await ShowShelfReportAsync(report, ct);
    }

    private async Task ShowShelfReportAsync(KuaishouShelfReport report, CancellationToken ct)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _service is not { } service) return;
        var window = new KuaishouShelfResultWindow();
        if (await window.ShowResultsAsync(owner, report, service,
            (uri, token) => LoadDetailImageAsync(uri, false, token), ct))
        {
            ct.ThrowIfCancellationRequested();
            InvalidateCurrent();
            if (_state?.Sync == null) Refresh(null, new RoutedEventArgs());
        }
    }
}
