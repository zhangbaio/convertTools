namespace PlatformPublisher.Desktop.ViewModels;

internal readonly record struct KuaishouAccountQueueStatus(bool IsRunning, bool IsQuotaReached)
{
    public string Text => (IsRunning, IsQuotaReached) switch
    {
        (true, true) => "已达上限 · 执行中",
        (true, false) => "执行中",
        (false, true) => "已达上限",
        _ => "",
    };

    public bool IsVisible => IsRunning || IsQuotaReached;
}
