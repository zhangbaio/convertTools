using Avalonia;

namespace PlatformPublisher.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (BuildAvaloniaApp().StartWithClassicDesktopLifetime(args) == 0)
            TikTokPublisher.Core.Services.ClientWorkspace.CompleteExit();
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
