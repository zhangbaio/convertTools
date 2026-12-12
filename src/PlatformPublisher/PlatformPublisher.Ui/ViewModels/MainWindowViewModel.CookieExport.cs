using Avalonia.Controls;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal Task ShowKuaishouCookieExportAsync(Window owner)
    {
        if (!IsKuaishouPlatform || ResolveOperatorPlatformJob() is not { } job || string.IsNullOrWhiteSpace(job.AccountId))
            throw new InvalidOperationException("请先选择要提取 Cookie 的快手账号。");

        var portal = KuaishouPersonalConfig.Load(job).ResolveUploadPortal();
        var accountName = string.IsNullOrWhiteSpace(job.AccountName) ? job.ProjectName : job.AccountName;
        var edition = job.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";
        return KuaishouCookieExportDialog.ShowAsync(owner, accountName, edition, portal,
            (selected, ct) => KuaishouCookieExport.ReadAsync(job, selected, ct),
            selected => OpenKuaishouManagementPlatformAsync(job, selected));
    }
}
