using TikTokPublisher.Core.Licensing;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Updating;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class SystemServicesViewModel
{
    public string ClientVersion => ClientUpdateRuntime.CurrentVersion;

    public int LicenseVerifyIntervalMinutes => LicenseAuthService.VerifyIntervalMinutes;

    public string ServiceSummaryText
    {
        get
        {
            var state = LicenseStore.Load();
            var licenseStatus = state.IsActivated() ? "已登录" : "未登录";
            return $"授权：{licenseStatus} | {XingeRemoteStatus} | 联网校验：启动时 + 每 {LicenseAuthService.VerifyIntervalMinutes} 分钟";
        }
    }

    public void RefreshLicenseSummaryDisplay()
    {
        var state = LicenseStore.Load();
        CloudConfigSyncEnabled = state.IsActivated();
        if (!state.IsActivated())
        {
            LicenseSummary = "未登录";
        }
        else
        {
            var parts = new List<string> { "已登录" };
            if (!string.IsNullOrWhiteSpace(state.ExpiresAt))
                parts.Add($"到期时间：{state.ExpiresAt}");
            if (!string.IsNullOrWhiteSpace(state.LastVerifiedAt))
                parts.Add($"最近校验：{state.LastVerifiedAt}");
            LicenseSummary = string.Join(Environment.NewLine, parts);
        }

        OnPropertyChanged(nameof(ServiceSummaryText));
    }

    public void ApplyLicenseLoginResult(string serverUrl, string account, string password, LicenseState state)
    {
        AuthServerUrl = serverUrl.Trim().TrimEnd('/');
        LoginAccount = FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey, account);
        LoginPassword = string.IsNullOrWhiteSpace(state.RefreshToken) ? password : "";

        var settings = ClientSettingsStore.Load();
        ApplyAuthorizationSettings(settings);
        LicenseSettingsBridge.ApplyAccountLoginCredentials(settings, state, AuthServerUrl, LoginAccount, LoginPassword);
        ClientSettingsStore.Save(settings);

        LoginStatus = "登录成功";
        RefreshLicenseSummaryDisplay();
        StatusRequested?.Invoke("授权登录成功");
    }

    public async Task ClearLicenseLoginAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        LoginStatus = "正在退出登录...";
        try
        {
            await LicenseAuthService.LogoutAsync();
            LoginStatus = "已退出登录";
            RefreshLicenseSummaryDisplay();
            StatusRequested?.Invoke("已退出授权登录");
        }
        catch (Exception ex)
        {
            LoginStatus = ex.Message;
            StatusRequested?.Invoke($"退出授权登录失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim() ?? "")
            .FirstOrDefault(value => value.Length > 0) ?? "";
}
