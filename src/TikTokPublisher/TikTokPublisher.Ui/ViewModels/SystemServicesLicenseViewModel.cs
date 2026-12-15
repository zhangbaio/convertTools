using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TikTokPublisher.Core.Licensing;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Updating;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class SystemServicesViewModel
{
    [ObservableProperty] private string _authorizationAccount = "未登录";
    [ObservableProperty] private string _authorizationStatus = "未登录";
    [ObservableProperty] private string _authorizationDevice = "—";
    [ObservableProperty] private string _authorizationLastVerified = "—";
    [ObservableProperty] private string _authorizationExpiresAt = "—";
    [ObservableProperty] private bool _authorizationActive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AuthorizationLoginLabel))]
    private bool _hasAuthorizationSession;

    public string AuthorizationLoginLabel => HasAuthorizationSession ? "更换账号" : "登录";
    public string ClientVersion => ClientUpdateRuntime.CurrentVersion;
    public Func<Task<string>>? VerifyAuthorizationAsync { private get; set; }

    public void RefreshLicenseSummaryDisplay() => UpdateLicenseDisplay(LicenseStore.Load());

    internal void UpdateLicenseDisplay(LicenseState state)
    {
        HasAuthorizationSession = state.IsActivated();
        AuthorizationActive = HasAuthorizationSession && !state.IsExpired();
        CloudConfigSyncEnabled = HasAuthorizationSession;
        AuthorizationStatus = AuthorizationActive ? "已登录" : HasAuthorizationSession ? "已到期" : "未登录";
        AuthorizationAccount = HasAuthorizationSession
            ? FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKeyMasked, "授权账号")
            : "未登录";
        AuthorizationDevice = HasAuthorizationSession ? MaskDevice(state.MachineId) : "—";
        AuthorizationExpiresAt = HasAuthorizationSession && DateTimeOffset.TryParse(state.ExpiresAt, out var expiresAt)
            ? expiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "—";
        AuthorizationLastVerified = HasAuthorizationSession && DateTimeOffset.TryParse(state.LastVerifiedAt, out var verifiedAt)
            ? verifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "—";
    }

    private static string MaskDevice(string? machineId)
    {
        var value = machineId?.Trim() ?? "";
        if (value.Length == 0) return "—";
        if (value.Length <= 4) return "••••";
        if (value.Length <= 12) return value[..2] + "…";
        return value[..8] + "…" + value[^4..];
    }

    [RelayCommand]
    private async Task RefreshAuthorizationAsync()
    {
        if (IsBusy || VerifyAuthorizationAsync is not { } verify)
            return;
        if (!AuthorizationActive)
        {
            LoginStatus = HasAuthorizationSession ? "授权已到期，请重新登录。" : "请先登录软件授权账号。";
            return;
        }

        IsBusy = true;
        LoginStatus = "正在刷新授权状态…";
        try
        {
            LoginStatus = await verify();
        }
        catch (LicenseNetworkException)
        {
            LoginStatus = "联网失败，请稍后再试。";
        }
        catch (LicenseServiceException)
        {
            LoginStatus = "无法刷新授权状态，请重新登录。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LoginStatus = "无法读取或保存本机授权状态，请稍后再试。";
        }
        finally
        {
            RefreshLicenseSummaryDisplay();
            IsBusy = false;
        }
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
        Load();

        LoginStatus = "登录成功";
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
            LoginPassword = "";
            LoginAccount = "";
            LoginStatus = "已退出登录";
            RefreshLicenseSummaryDisplay();
            StatusRequested?.Invoke("已退出授权登录");
        }
        catch (Exception ex)
        {
            LoginStatus = ex is LicenseNetworkException ? "联网失败，请稍后再试。" : "退出登录失败，请稍后再试。";
            StatusRequested?.Invoke(LoginStatus);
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
