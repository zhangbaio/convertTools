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

        var settings = ClientSettingsStore.Load();
        var sameServer = string.Equals(settings.AuthServerUrl.Trim().TrimEnd('/'), state.ServerUrl.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var sameAccount = new[] { state.AccountUsername, state.Email, state.LicenseKey }
            .Any(value => string.Equals(value, settings.AuthAccount.Trim(), StringComparison.OrdinalIgnoreCase));
        try
        {
            return LicenseAuthService.VerifyStateWithCredentials(state, state.ServerUrl,
                sameServer && sameAccount ? settings.AuthAccount : null,
                sameServer && sameAccount ? settings.AuthPassword : null);
        }
        catch (LicenseServiceException)
        {
            return null;
        }
    });

    public static LicenseLoginDefaults GetLoginDefaults()
    {
        var settings = ClientSettingsStore.Load();
        var state = LicenseStore.Load();
        var serverUrl = FirstNonEmpty(settings.AuthServerUrl, state.ServerUrl);
        var account = FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey, settings.AuthAccount);
        return new LicenseLoginDefaults(serverUrl, account, settings.AuthPassword);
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
