using Avalonia.Controls;
using Avalonia.Interactivity;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouCookieExportDialog : Window
{
    private Func<bool, CancellationToken, Task<KuaishouCookieExport.Result>> _read = null!;
    private Func<Task> _login = null!;
    private CancellationTokenSource? _operation;
    private bool _closed;
    private string _userAgent = "";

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
        Func<bool, CancellationToken, Task<KuaishouCookieExport.Result>> read, Func<Task> login)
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
            var include = PassTokenCheck.IsChecked == true;
            var result = await _read(include, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(result.Cookie);
            _userAgent = result.UserAgent;
            if (!_closed)
                StatusText.Text = (!result.PassToken
                    ? "已复制。此账号的登录态不含 passToken，导入后无法自动续期；请先点「扫码登录」再复制。"
                    : include ? "已复制，含 passToken，导入后可自动续期。" : "已复制，未包含 passToken。") +
                    (_userAgent.Length > 0 ? "\n导入时可再点「复制 User-Agent」一并填入，保持同一浏览器身份。" : "");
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

    private async void OnCopyUserAgentClick(object? sender, RoutedEventArgs e)
    {
        if (_userAgent.Length == 0 || Clipboard is not { } clipboard)
            return;
        await clipboard.SetTextAsync(_userAgent);
        if (!_closed)
            StatusText.Text = "已复制 User-Agent。";
    }

    private void SetCopyControlsEnabled(bool enabled)
    {
        LoginButton.IsEnabled = CopyButton.IsEnabled = PassTokenCheck.IsEnabled = enabled;
        UserAgentButton.IsEnabled = enabled && _userAgent.Length > 0;
    }
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
