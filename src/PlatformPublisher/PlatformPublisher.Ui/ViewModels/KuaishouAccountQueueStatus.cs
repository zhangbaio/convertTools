namespace PlatformPublisher.Desktop.ViewModels;

internal readonly record struct KuaishouAccountQueueStatus(bool IsRunning)
{
    public string Text => IsRunning ? "执行中" : "";

    public bool IsVisible => IsRunning;
}
