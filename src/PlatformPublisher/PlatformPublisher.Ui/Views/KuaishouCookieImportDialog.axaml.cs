using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouCookieImportDialog : Window
{
    private static readonly IBrush WarningBrush = Brush.Parse("#B45309");
    private Func<KuaishouCookieImport.VerifiedAccount, MainWindowViewModel.CookieImportPlan> _prepare = null!;
    private Func<CancellationToken, Task>? _save;
    private bool _busy;

    public KuaishouCookieImportDialog()
    {
        InitializeComponent();
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        Closed += (_, _) =>
        {
            _save = null;
            CookieInput.Clear();
        };
    }

    internal static Task<bool> ShowAsync(Window owner, string target,
        Func<KuaishouCookieImport.VerifiedAccount, MainWindowViewModel.CookieImportPlan> prepare)
    {
        var dialog = new KuaishouCookieImportDialog { _prepare = prepare };
        dialog.TargetText.Text = target;
        return dialog.ShowDialog<bool>(owner);
    }

    private void ShowStatus(string text, bool warning = false)
    {
        ImportStatus.Text = text;
        if (warning) ImportStatus.Foreground = WarningBrush;
        else ImportStatus.ClearValue(TextBlock.ForegroundProperty);
    }

    private void OnInputChanged(object? sender, TextChangedEventArgs e)
    {
        ResetPreview();
        ShowStatus("");
        UpdateControls();
    }

    private void ResetPreview()
    {
        _save = null;
        Preview.IsVisible = false;
    }

    private async void OnVerifyClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || string.IsNullOrWhiteSpace(CookieInput.Text))
            return;
        ResetPreview();
        _busy = true;
        UpdateControls();
        ShowStatus("正在验证登录态…");
        try
        {
            var verified = await KuaishouCookieImport.VerifyAsync(CookieInput.Text, UserAgentInput.Text, CancellationToken.None);
            var enterprise = verified.Platform == PublishPlatform.KuaishouEnterpriseRevenue;
            NicknameText.Text = $"昵称：{verified.Nickname}（快手 ID：{verified.UserId}）";
            EditionText.Text = enterprise ? "账号类型：企业版" : "账号类型：个人版";
            CompanyText.IsVisible = enterprise;
            CompanyText.Text = $"公司：{(verified.Company.Length == 0 ? "平台未返回" : verified.Company)}";
            Preview.IsVisible = true;
            var prepared = _prepare(verified);
            _save = prepared.Save;
            ShowStatus(prepared.Message, prepared.Warning);
        }
        catch (InvalidOperationException ex)
        {
            ShowStatus(ex.Message, true);
        }
        catch (Exception)
        {
            ShowStatus("暂时无法验证登录态，请稍后重试。", true);
        }
        finally
        {
            _busy = false;
            UpdateControls();
        }
    }

    private async void OnImportClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _save is not { } save)
            return;
        _busy = true;
        UpdateControls();
        ShowStatus("正在保存登录态…");
        try
        {
            await save(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _save = null;
            _busy = false;
            ShowStatus(ex is InvalidOperationException ? ex.Message : "登录态保存失败，请重新验证后重试。", true);
            UpdateControls();
            return;
        }
        _busy = false;
        Close(true);
    }

    private void UpdateControls()
    {
        CookieInput.IsEnabled = !_busy;
        UserAgentInput.IsEnabled = !_busy;
        VerifyButton.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(CookieInput.Text);
        ImportButton.IsEnabled = !_busy && _save is not null;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (!_busy) Close(false);
    }
}
