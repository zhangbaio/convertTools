using TikTokPublisher.Core.Licensing;
using PublisherShared.Licensing.Ui;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.Services;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop;

internal static class YunfanLicenseGate
{
    public static void Configure()
    {
        LicenseAuthService.UseProduct("云帆多平台发布助手", "云帆多平台发布助手");
        LicenseAuthService.UseAccountApi("ks");
        LicenseStore.UseStateDirectory(PlatformPublisherPaths.DataRoot);
    }

    public static LicenseStartupAction GetStartupAction() =>
        LicenseStartupPolicy.Decide(LicenseStore.Load());

    public static Task<LicenseState?> VerifyAsync(bool forceVerify)
    {
        var server = ClientWorkspace.Active ? LoadSettings().AuthServerUrl : LicenseStore.Load().ServerUrl;
        return Task.Run(() => LicenseAuthService.LoadUsableState(
            server,
            verifyIfDue: true,
            forceVerify: forceVerify));
    }

    public static async Task<bool> EnsureBeforeMainWindowAsync()
    {
        ClientWorkspace.ReserveLegacyOwner(LicenseStore.Load());
        if (GetStartupAction() == LicenseStartupAction.PromptLogin)
            return await PromptLoginAsync("首次使用或本机尚未登录，请联网登录并获取授权后继续使用。");

        var state = await VerifyAsync(forceVerify: true);
        if (state is not null)
        {
            if (!await ClientWorkspace.SelectAsync(state, WorkspaceDialogs.ConfirmMigrationAsync)) return false;
            SaveVerifiedState(state);
            return true;
        }

        return await PromptLoginAsync("软件授权联网校验失败，请重新登录后继续使用。");
    }

    public static async Task<bool> PromptLoginAsync(string message)
    {
        var login = GetLoginDefaults();
        var result = await LicenseLoginDialog.ShowStandaloneAsync(
            login.ServerUrl,
            login.Account,
            login.Password,
            message);
        if (result is null)
            return false;

        if (!await ClientWorkspace.SelectAsync(result.State, WorkspaceDialogs.ConfirmMigrationAsync)) return false;
        SaveLoginResult(result);
        return true;
    }

    public static void SaveLoginResult(LicenseLoginDialogResult result)
    {
        var settings = LoadSettings();
        LicenseSettingsBridge.ApplyAccountLoginCredentials(
            settings,
            result.State,
            result.ServerUrl,
            result.Account,
            result.Password);
        SaveSettings(settings);
    }

    public static void SaveVerifiedState(LicenseState state)
    {
        var settings = LoadSettings();
        LicenseSettingsBridge.ApplyAccountLoginCredentials(settings, state);
        SaveSettings(settings);
    }

    public static (string ServerUrl, string Account, string Password) GetLoginDefaults()
    {
        var state = LicenseStore.Load();
        if (!ClientWorkspace.Active)
            return (LicenseServerTrust.LoginAddress(state.ServerUrl, state), state.AccountUsername, "");
        var settings = LoadSettings();
        var serverUrl = LicenseServerTrust.LoginAddress(settings.AuthServerUrl, state);
        var account = FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey, settings.AuthAccount);
        return (serverUrl, account, LicenseSettingsBridge.ResolveSavedPassword(settings));
    }

    private static ClientSettings LoadSettings() =>
        YunfanClientSettingsRepository.Shared.Load();

    private static void SaveSettings(ClientSettings settings) =>
        YunfanClientSettingsRepository.Shared.Save(settings);

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim() ?? "")
            .FirstOrDefault(value => value.Length > 0) ?? "";
}
