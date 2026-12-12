using Avalonia.Controls;
using Avalonia.Interactivity;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouCookieExportDialog : Window
{
    private Func<KuaishouOperatorPortal, CancellationToken, Task<string>> _read = null!;
    private Func<KuaishouOperatorPortal, Task> _login = null!;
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

    internal static Task ShowAsync(Window owner, string accountName, string edition, KuaishouOperatorPortal portal,
        Func<KuaishouOperatorPortal, CancellationToken, Task<string>> read, Func<KuaishouOperatorPortal, Task> login)
    {
        var dialog = new KuaishouCookieExportDialog { _read = read, _login = login };
        dialog.AccountText.Text = $"账号「{accountName}」 · {edition}";
        dialog.PortalChoice.SelectedIndex = portal == KuaishouOperatorPortal.Native ? 1 : 0;
        return dialog.ShowDialog(owner);
    }

    private KuaishouOperatorPortal Portal =>
        PortalChoice.SelectedIndex == 1 ? KuaishouOperatorPortal.Native : KuaishouOperatorPortal.Legacy;

    private async void OnLoginClick(object? sender, RoutedEventArgs e)
    {
        await _login(Portal);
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
            var header = await _read(Portal, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(header);
            if (!_closed)
                StatusText.Text = "已复制，可粘贴到 SDPwh 的「认证 Cookie」。";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_closed)
                StatusText.Text = "复制失败。请确认所选平台和账号配置，或扫码登录后重试。";
        }
        finally
        {
            _operation = null;
            if (!_closed)
                SetCopyControlsEnabled(true);
        }
    }

    private void SetCopyControlsEnabled(bool enabled) =>
        PortalChoice.IsEnabled = LoginButton.IsEnabled = CopyButton.IsEnabled = enabled;
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
