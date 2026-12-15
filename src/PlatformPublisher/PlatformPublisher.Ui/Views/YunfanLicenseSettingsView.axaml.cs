using TikTokPublisher.Core.Services;
using PublisherShared.Licensing.Ui;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.Services;
using PublisherShared.Licensing;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.Views;

public partial class YunfanLicenseSettingsView : UserControl
{
    public YunfanLicenseSettingsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Refresh();
    }

    private void Refresh()
    {
        var defaults = YunfanLicenseGate.GetLoginDefaults();
        ServerUrlBox.Text = defaults.ServerUrl;
        VerifyIntervalText.Text = $"启动时 + 每 {LicenseAuthService.VerifyIntervalMinutes} 分钟（系统固定）";
        var state = LicenseStore.Load();
        if (!state.IsActivated())
        {
            LicenseSummaryText.Text = "未登录";
            return;
        }

        var lines = new List<string> { "已登录" };
        if (!string.IsNullOrWhiteSpace(state.AccountUsername))
            lines.Add($"账号：{state.AccountUsername}");
        if (!string.IsNullOrWhiteSpace(state.ExpiresAt))
            lines.Add($"到期时间：{state.ExpiresAt}");
        if (!string.IsNullOrWhiteSpace(state.LastVerifiedAt))
            lines.Add($"最近校验：{state.LastVerifiedAt}");
        LicenseSummaryText.Text = string.Join(Environment.NewLine, lines);
    }

    private async void OnLoginClick(object? sender, RoutedEventArgs e)
    {
        if (ClientWorkspace.Active)
        {
            await WorkspaceDialogs.ExitAsync(TopLevel.GetTopLevel(this) as Window, true);
            return;
        }
        var owner = TopLevel.GetTopLevel(this) as Window;
        var defaults = YunfanLicenseGate.GetLoginDefaults();
        var server = ServerUrlBox.Text?.Trim() ?? "";
        var result = await LicenseLoginDialog.ShowAsync(
            owner,
            server,
            defaults.Account,
            string.Equals(server, defaults.ServerUrl, StringComparison.OrdinalIgnoreCase) ? defaults.Password : "",
            "请输入云帆授权账号。登录成功后保存在本机，并用于启动和定时联网校验。");
        if (result is null)
            return;

        YunfanLicenseGate.SaveLoginResult(result);
        LicenseStatusText.Text = "登录成功";
        Refresh();
    }

    private async void OnLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (ClientWorkspace.Active)
        {
            await WorkspaceDialogs.ExitAsync(TopLevel.GetTopLevel(this) as Window, false);
            return;
        }
        var owner = TopLevel.GetTopLevel(this) as Window;
        var confirmed = await ConfirmDialog.ShowAsync(owner, "确认清除", "确认清除本机云帆软件授权登录？");
        if (!confirmed)
            return;

        LicenseStatusText.Text = "正在退出登录...";
        try
        {
            await LicenseAuthService.LogoutAsync();
            LicenseStatusText.Text = "已退出登录。下次启动需要重新登录。";
        }
        catch (Exception ex)
        {
            LicenseStore.Clear();
            LicenseStatusText.Text = ex.Message;
        }

        Refresh();
    }

    private void OnSaveServerClick(object? sender, RoutedEventArgs e)
    {
        if (!LicenseServerTrust.TryNormalizeServer(ServerUrlBox.Text, out var server))
        {
            LicenseStatusText.Text = "请输入有效的 HTTPS 服务器地址，可带端口。";
            return;
        }
        var settings = YunfanClientSettingsRepository.Shared.Load();
        if (!string.Equals(settings.AuthServerUrl, server, StringComparison.OrdinalIgnoreCase))
            settings.AuthPassword = "";
        settings.AuthServerUrl = server;
        YunfanClientSettingsRepository.Shared.Save(settings);
        LicenseStatusText.Text = "服务器地址已保存，切换服务器后请重新登录。";
        Refresh();
    }
}
