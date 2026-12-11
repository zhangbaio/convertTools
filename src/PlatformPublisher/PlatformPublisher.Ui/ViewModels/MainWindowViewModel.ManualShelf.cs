using Avalonia.Controls;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal Task ShowKuaishouManualShelfAsync(Window owner)
    {
        if (!IsKuaishouPlatform || ResolveOperatorPlatformJob() is not { } job || string.IsNullOrWhiteSpace(job.AccountId))
            throw new InvalidOperationException("请先选择要上架剧集的快手账号。");

        var config = KuaishouPersonalConfig.Load(job);
        var service = new KuaishouManualShelfService(config, job.Platform);
        return KuaishouManualShelfDialog.ShowAsync(owner,
            string.IsNullOrWhiteSpace(job.AccountName) ? job.ProjectName : job.AccountName, service);
    }
}
