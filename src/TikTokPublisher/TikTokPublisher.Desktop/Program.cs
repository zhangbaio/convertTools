using Avalonia;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;
using Velopack;

namespace TikTokPublisher.Desktop;

internal static class Program
{
    internal static System.Threading.Channels.ChannelReader<Guid>? LedgerOpenRequests { get; private set; }
    private const string ResetHgnewCredentialsArg = "--reset-hgnew-credentials";
    private const string ResetInstallerDataSecretsArg = "--reset-installer-data-secrets";
    private const string RegisterLedgerProtocolArg = "--register-ledger-protocol";

    [STAThread]
    public static int Main(string[] args)
    {
        var result = Run(args);
        if (result == 0) ClientWorkspace.CompleteExit();
        return result;
    }

    private static int Run(string[] args)
    {
        try
        {
            VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
            if (OperatingSystem.IsWindows() && args is [RegisterLedgerProtocolArg])
            {
                LedgerDesktopActivation.RegisterProtocol();
                return 0;
            }
            if (Array.Exists(args, IsResetInstallerDataSecretsArg))
            {
                ClientSettingsStore.ResetInstallerDataSecrets();
                return 0;
            }

            AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            {
                if (eventArgs.ExceptionObject is Exception exception)
                    StartupFailureReporter.Report(exception, "AppDomain.UnhandledException", showMessage: false);
            };
            TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
            {
                StartupFailureReporter.Report(eventArgs.Exception, "TaskScheduler.UnobservedTaskException", showMessage: false);
                eventArgs.SetObserved();
            };

            LicenseStore.UseStateDirectory(AppPaths.DataRoot);
            LicenseStore.MigrateMacStateOnStartup();
            if (OperatingSystem.IsWindows())
            {
                if (!LedgerDesktopActivation.TryParse(args, out var ticket))
                    return 1;
                using var activation = new LedgerDesktopActivation(ticket);
                if (!activation.IsPrimary)
                {
                    if (activation.DeliveryFailed)
                        StartupFailureReporter.Report(new IOException("无法联系正在运行的 TikTok 客户端，请关闭后重试。"),
                            "TikTok 客户端唤起", showMessage: true);
                    return activation.DeliveryFailed ? 1 : 0;
                }
                LedgerOpenRequests = activation.Requests;
                LedgerDesktopActivation.RegisterForVelopack();
                return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            StartupFailureReporter.Report(ex, "Program.Main", showMessage: true);
            return 1;
        }
    }

    private static bool IsResetInstallerDataSecretsArg(string arg) =>
        string.Equals(arg, ResetInstallerDataSecretsArg, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, ResetHgnewCredentialsArg, StringComparison.OrdinalIgnoreCase);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
