using Row = PlatformPublisher.Kuaishou.Publishing.KuaishouOnlineSeries;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouOnlineSeriesView
{
    private CancellationTokenSource? _reasonLoad;

    private async void LoadPageReasons()
    {
        _reasonLoad?.Cancel();
        var page = _current;
        if (_service == null || !page.Any(x => x.Rejected && x.Reason.Length == 0)) return;
        using var source = new CancellationTokenSource();
        _reasonLoad = source;
        try
        {
            var updated = await _service.WithReasonsAsync(page, source.Token);
            if (!source.IsCancellationRequested)
                ApplyReasons(updated, missingOnly: true);
        }
        catch (Exception) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Status.Text = "读取拒审原因失败 · " + ex.Message;
            ApplyReasons(page.Select(x => x with { ReasonNotice = "读取失败，请刷新重试" }).ToArray(), missingOnly: true);
        }
        finally
        {
            if (_reasonLoad == source) _reasonLoad = null;
        }
    }

    private void ApplyReasons(Row[] rows, bool missingOnly = false)
    {
        var byId = rows.ToDictionary(x => x.Id);
        Row Update(Row row) => missingOnly && row.Reason.Length != 0 ? row : byId.GetValueOrDefault(row.Id, row);
        _all = _all.Select(Update).ToArray();
        _current = _current.Select(Update).ToArray();
        PersistReasons();
        DrawRows();
        Counts();
    }
}
