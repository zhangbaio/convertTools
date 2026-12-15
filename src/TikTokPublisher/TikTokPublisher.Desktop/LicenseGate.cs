using TikTokPublisher.Core.Licensing;
using PublisherShared.Licensing.Ui;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Views;

namespace TikTokPublisher.Desktop;

internal sealed record LicenseLoginDefaults(string ServerUrl, string Account, string Password);

internal static class LicenseGate
{
    public static LicenseStartupAction GetStartupAction() =>
        LicenseStartupPolicy.Decide(LicenseStore.Load());

    public static Task<LicenseState?> VerifyAsync(bool forceVerify) => Task.Run<LicenseState?>(() =>
    {
        var state = LicenseStore.Load();
        if (!state.IsActivated() || !LicenseAuthService.IsAllowedOnThisMachine(state) || state.IsExpired())
            return null;
        if (!forceVerify && !LicenseAuthService.ShouldVerify(state))
            return state;

        try
        {
            return LicenseAuthService.VerifyState(state, state.ServerUrl);
        }
        catch (LicenseServiceException)
        {
            return null;
        }
    });

    public static LicenseLoginDefaults GetLoginDefaults()
    {
        var state = LicenseStore.Load();
        if (!ClientWorkspace.Active)
            return new(LicenseServerTrust.LoginAddress(state.ServerUrl, state), state.AccountUsername, "");
        var settings = ClientSettingsStore.Load();
        var serverUrl = LicenseServerTrust.LoginAddress(settings.AuthServerUrl, state);
        var account = FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey, settings.AuthAccount);
        return new LicenseLoginDefaults(serverUrl, account, LicenseSettingsBridge.ResolveSavedPassword(settings));
    }

    public static void SaveLoginResult(LicenseLoginDialogResult result)
    {
        var settings = ClientSettingsStore.Load();
        LicenseSettingsBridge.ApplyAccountLoginCredentials(
            settings,
            result.State,
            result.ServerUrl,
            result.Account,
            result.Password);
        ClientSettingsStore.Save(settings);
    }

    public static void SaveVerifiedState(LicenseState state)
    {
        var settings = ClientSettingsStore.Load();
        LicenseSettingsBridge.ApplyAccountLoginCredentials(settings, state);
        ClientSettingsStore.Save(settings);
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim() ?? "")
            .FirstOrDefault(value => value.Length > 0) ?? "";
}
