using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Queue;

public sealed class CheckedQueueConfigurationException(string message) : InvalidOperationException(message);

public static class CheckedQueueConfiguration
{
    public static async Task ValidateAsync(
        PreparedQueueExecution preparation,
        AccountStore accounts,
        Func<TikTokAccountProfile, CancellationToken, Task<string?>> ensureContract,
        CancellationToken ct)
    {
        var options = preparation.Options;
        var checkUpload = options.IsStepEnabled(QueueStepRegistry.UploadSeries);
        var checkProof = options.IsStepEnabled(QueueStepRegistry.GenerateProofMaterial);
        if (!checkUpload && !checkProof)
            return;

        var settings = new Lazy<ClientSettings>(() => ClientSettingsStore.Load());
        var issues = new List<string>();
        foreach (var group in preparation.SelectedItems.GroupBy(item => QueueAccountBindingResolver.Resolve(accounts, item)))
        {
            ct.ThrowIfCancellationRequested();
            var account = group.Key;
            var needsUpload = checkUpload && group.Any(item =>
                QueueWorkerRunner.ShouldRunStep(item, QueueStepRegistry.UploadSeries, options, account, settings));
            var needsProof = checkProof && group.Any(item =>
                QueueWorkerRunner.ShouldRunStep(item, QueueStepRegistry.GenerateProofMaterial, options, account, settings));
            if (!needsUpload && !needsProof)
                continue;

            if (account is null)
            {
                issues.Add("以下项目的绑定账号不可用，请检查账号配置。\n" +
                           string.Join("、", group.Select(item => item.DisplayName)));
                continue;
            }

            var accountIssues = new List<string>();
            if (needsUpload)
            {
                AddIssue(() => TikTokPublishConstants.ValidatePublishConfiguration(account), accountIssues);
                AddIssue(() => TikTokPublishConstants.ValidateCopyrightMaterialTypes(account.TiktokCopyrightMaterialTypes), accountIssues);

                var api = TikTokUploadChannels.IsApi(account.TiktokUploadStrategy);
                var hasAuth = File.Exists(EmbeddedBrowserLoginHelper.ResolveAuthPath(account));
                if (api && !hasAuth)
                    accountIssues.Add("缺少已保存的登录状态，请先登录 TikTok 账号。");
                if (!api && string.IsNullOrWhiteSpace(account.TiktokLoginEmail))
                    accountIssues.Add("请在「发布配置 → 账号登录」填写 TikTok 用户名。");
                if (!api && !hasAuth && string.IsNullOrWhiteSpace(account.TiktokLoginPassword))
                    accountIssues.Add("请先登录 TikTok，或填写密码供浏览器自动登录。");

                if (string.IsNullOrWhiteSpace(account.TiktokContractId))
                {
                    var contractIssue = hasAuth
                        ? await ensureContract(account, ct).ConfigureAwait(false)
                        : "缺少合同 ID，请在「发布配置 → 剧集与版权」补全。";
                    if (!string.IsNullOrWhiteSpace(contractIssue))
                        accountIssues.Add(contractIssue);
                }

                if (!api || (!options.IsCopyrightProofOnlyRun() && TikTokUploadPrerequisiteService.PaidUploadPossible(account)))
                    AddIssue(() => TikTokUploadPrerequisiteService.EnsureCommercialConfigValid(account), accountIssues);
            }

            if (needsProof && TikTokPublishConstants.RequiresGeneratedProofMaterial(account.TiktokCopyrightMaterialTypes))
            {
                if (string.IsNullOrWhiteSpace(account.TiktokProofCopyrightCompanyName))
                    accountIssues.Add("请在「上传材料 → 合作协议」填写致贵方名称。");
                if (string.IsNullOrWhiteSpace(TikTokProofMaterialService.ResolveDeclarantCompanyName(account, settings.Value)))
                    accountIssues.Add("请在「上传材料 → 合作协议」填写本公司 / 声明人。");
            }

            if (accountIssues.Count > 0)
                issues.Add($"账号「{account.DisplayName}」\n" + string.Join("\n", accountIssues.Select(issue => $"• {issue}")));
        }

        ct.ThrowIfCancellationRequested();
        if (issues.Count > 0)
            throw new CheckedQueueConfigurationException(string.Join("\n\n", issues));
    }

    private static void AddIssue(Action validate, List<string> issues)
    {
        try
        {
            validate();
        }
        catch (InvalidOperationException ex)
        {
            issues.Add(ex.Message);
        }
    }
}
