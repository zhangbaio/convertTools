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
        var plan = await service.PreviewShelfAsync(selected, ct);
        ct.ThrowIfCancellationRequested();
        Status.Text = $"拟上架 {plan.Targets.Length} 部，跳过 {plan.Skipped.Length} 部。";
        var confirmed = await new KuaishouShelfConfirmWindow().ConfirmAsync(owner, plan,
            (uri, token) => LoadDetailImageAsync(uri, false, token), ct);
        ct.ThrowIfCancellationRequested();
        if (!confirmed || plan.Targets.Length == 0)
        {
            Status.Text = plan.Targets.Length == 0 ? "当前没有可上架的剧集。" : "已取消上架。";
            return;
        }

        InvalidateCurrent();
        var results = new List<ShelfDetail>(plan.Skipped);
        var report = _results;
        report.Clear();
        var account = $"{plan.Identity.Nickname}（{plan.Identity.UserId}）";
        void Record(ShelfDetail detail)
        {
            var label = detail.Decision switch
            {
                ShelfDecision.Online => "已上架",
                ShelfDecision.Pending => "待确认",
                ShelfDecision.Skipped => "已跳过",
                _ => "上架失败"
            };
            report.Add([account, detail.Row.Id, detail.Row.Title,
                label == detail.Message ? label : $"{label} · {detail.Message}"]);
        }
        foreach (var skipped in plan.Skipped) Record(skipped);
        Status.Text = "正在复核发布账号…";
        try
        {
            await service.ExecuteShelfAsync(plan, result =>
            {
                results.Add(result);
                Record(result);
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
                    _all = _all.Select(x => online.Contains(x.Id) ? x with { Sale = "已上架", CanShelf = false, ShelfBlock = "已上架" } : x).ToArray();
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
        await ShowResultsAsync("上架结果", summary, report.ToArray(), false);
    }
}
