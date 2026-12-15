using PlatformPublisher.Desktop.Services;
using PublisherShared.Licensing.Ui;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Desktop.Views;
using TikTokPublisher.Ui.Views;

namespace TikTokPublisher.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (OperatingSystem.IsMacOS())
            MacDockIcon.Apply();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await StartWithLicenseGateAsync(desktop);
                }
                catch (Exception ex)
                {
                    StartupFailureReporter.Report(ex, "App.StartWithLicenseGateAsync", showMessage: true);
                    desktop.Shutdown();
                }
            });
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task StartWithLicenseGateAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        ClientWorkspace.ReserveLegacyOwner(LicenseStore.Load());
        if (!await EnsureLicenseBeforeMainWindowAsync())
        {
            desktop.Shutdown();
            return;
        }

        desktop.ShutdownRequested += (_, args) =>
        {
            if (desktop.MainWindow is not MainWindow mainWindow || mainWindow.IsExitReady) return;
            args.Cancel = true;
            mainWindow.RequestExit();
        };
        await OpenWorkspaceAsync(desktop);
    }

    private static async Task OpenWorkspaceAsync(IClassicDesktopStyleApplicationLifetime desktop, bool switching = false)
    {
        PlatformAiDefaultsStore.ConfigureForDesktop();
        if (switching) LicenseGate.SaveVerifiedState(LicenseStore.Load());
        await Task.Run(TikTokUnifiedPublishPromptMigration.ApplyOnce);
        var mainWindow = new MainWindow();
        WorkspaceSwitchService.Bind(mainWindow, () => mainWindow.HasWorkspaceTasks,
            mainWindow.StopForSwitchAsync, () => OpenWorkspaceAsync(desktop, true));
        desktop.MainWindow = mainWindow;
        if (!switching) desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        mainWindow.Show();
        if (Program.LedgerOpenRequests is { } requests)
        {
            var stop = new CancellationTokenSource();
            mainWindow.Closed += (_, _) => stop.Cancel();
            _ = HandleLedgerOpenRequestsAsync(mainWindow, requests, stop);
        }
        mainWindow.StartLicenseVerifyTimer();
        if (!switching) _ = mainWindow.CheckClientUpdateOnStartupAsync();
    }

    private static async Task HandleLedgerOpenRequestsAsync(MainWindow window,
        System.Threading.Channels.ChannelReader<Guid> requests, CancellationTokenSource stop)
    {
        try
        {
            await foreach (var ticket in requests.ReadAllAsync(stop.Token))
                await window.OpenFromLedgerAsync(ticket, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            stop.Dispose();
        }
    }

    private static async Task<bool> EnsureLicenseBeforeMainWindowAsync()
    {
        if (LicenseGate.GetStartupAction() == LicenseStartupAction.PromptLogin)
            return await PromptLicenseLoginAsync("首次使用或本机尚未登录，请联网登录并获取授权后继续使用。");

        var state = await LicenseGate.VerifyAsync(forceVerify: true);
        if (state is not null)
        {
            if (!await ClientWorkspace.SelectAsync(state, WorkspaceDialogs.ConfirmMigrationAsync)) return false;
            LicenseGate.SaveVerifiedState(state);
            return true;
        }

        return await PromptLicenseLoginAsync("软件授权联网校验失败，请重新登录后继续使用。");
    }

    private static async Task<bool> PromptLicenseLoginAsync(string message)
    {
        var login = LicenseGate.GetLoginDefaults();
        var result = await LicenseLoginDialog.ShowStandaloneAsync(
            login.ServerUrl,
            login.Account,
            login.Password,
            message,
            showServerSettings: true);
        if (result is null)
            return false;

        if (!await ClientWorkspace.SelectAsync(result.State, WorkspaceDialogs.ConfirmMigrationAsync)) return false;
        LicenseGate.SaveLoginResult(result);
        return true;
    }
}
