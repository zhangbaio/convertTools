using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouCookieExportDialog : Window
{
    private Func<CancellationToken, Task<string>> _read = null!;
    private Func<Task> _login = null!;
    private CancellationTokenSource? _operation;
    private bool _closed;

    public KuaishouCookieExportDialog()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            _closed = true;
            _operation?.Cancel();
        };
    }

    internal static Task ShowAsync(Window owner, string accountName, string edition,
        Func<CancellationToken, Task<string>> read, Func<Task> login)
    {
        var dialog = new KuaishouCookieExportDialog { _read = read, _login = login };
        dialog.AccountText.Text = $"账号「{accountName}」 · {edition}";
        return dialog.ShowDialog(owner);
    }

    private async void OnLoginClick(object? sender, RoutedEventArgs e)
    {
        await _login();
        if (!_closed)
            StatusText.Text = "请在快手窗口完成扫码，确认登录态已保存后点「复制 Cookie」。";
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null)
            return;
        if (Clipboard is not { } clipboard)
        {
            StatusText.Text = "剪贴板不可用。";
            return;
        }

        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetCopyControlsEnabled(false);
        StatusText.Text = "正在核对当前账号的登录态…";
        try
        {
            var header = await _read(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(header);
            if (!_closed)
                StatusText.Text = "已复制。";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_closed)
                StatusText.Text = "复制失败。请核对账号配置，或扫码登录后重试。";
        }
        finally
        {
            _operation = null;
            if (!_closed)
                SetCopyControlsEnabled(true);
        }
    }

    private void SetCopyControlsEnabled(bool enabled) =>
        LoginButton.IsEnabled = CopyButton.IsEnabled = enabled;
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
