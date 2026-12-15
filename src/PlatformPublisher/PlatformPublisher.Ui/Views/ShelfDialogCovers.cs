using Avalonia.Controls;
using Avalonia.Media.Imaging;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

internal sealed class ShelfDialogCovers(Func<Uri, CancellationToken, Task<Bitmap>> thumbnail, CancellationToken token) : IDisposable
{
    private readonly Dictionary<string, Task<Bitmap>> _covers = new();

    internal async void Load(Image image, KuaishouOnlineSeries? row)
    {
        ToolTip.SetTip(image, null);
        image.Tag = row;
        image.Source = null;
        if (token.IsCancellationRequested || row == null ||
            !Uri.TryCreate(row.Cover, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns) return;
        if (!_covers.TryGetValue(row.Cover, out var task)) _covers[row.Cover] = task = thumbnail(uri, token);
        try
        {
            var bitmap = await task;
            if (!token.IsCancellationRequested && ReferenceEquals(image.Tag, row)) image.Source = bitmap;
        }
        catch (Exception) when (task.IsCanceled || task.IsFaulted)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(image.Tag, row)) ToolTip.SetTip(image, "封面加载失败");
        }
    }

    private static async Task ReleaseAsync(Task<Bitmap> task)
    {
        try { (await task).Dispose(); }
        catch when (!task.IsCompletedSuccessfully) { }
    }

    public void Dispose()
    {
        foreach (var task in _covers.Values) _ = ReleaseAsync(task);
        _covers.Clear();
    }
}
