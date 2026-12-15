using Avalonia.Controls;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal KuaishouOnlineSeriesService OnlineSeriesFor(string accountId)
    {
        if (!IsKuaishouPlatform || ResolveOperatorPlatformJob() is not { } job ||
            string.IsNullOrWhiteSpace(accountId) || job.AccountId != accountId)
            throw new InvalidOperationException("请先在左侧选择快手账号。");
        return new(KuaishouPersonalConfig.Load(job), job.Platform, () =>
        {
            var ai = Services.KuaishouAccountAiSettings.Load(accountId, AccountAiStore);
            return (new KuaishouPublishInfoAiSettings(ai.AiTextEndpoint, ai.AiTextApiKey, ai.AiTextModel,
                ai.AiTextTimeoutSeconds, "根据审核意见纠正剧名和简介，保留人物和故事事实，不编造剧情。仅返回 JSON 对象，title 为 2 到 12 字剧名，description 为 100 到 200 字简介。"),
                CreateKuaishouPosterSettings(ai));
        });
    }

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
