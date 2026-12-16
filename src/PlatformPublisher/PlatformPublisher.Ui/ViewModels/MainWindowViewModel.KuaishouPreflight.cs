using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async Task ShowKuaishouPreflightIssuesAsync(string account, IReadOnlyList<string> issues)
    {
        var message = $"账号「{account}」的队列尚未启动。请补全以下配置后重新执行：\n\n" +
            string.Join("\n", issues.Distinct().Select(issue => $"• {issue}"));
        StatusMessage = message;
        AppendActivityLog(message);
        if ((Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is { } owner)
            await InfoDialog.ShowAsync(owner, message, "快手队列配置检查", 600, 360);
    }

    internal static bool IsPreparedKuaishouStep(PublishJob? job, KuaishouArtifactColumnStatus? artifacts,
        string key, string artifactKey) =>
        artifactKey == "download" && job?.KuaishouExpectedEpisodes is not null
            ? KuaishouDownloadCheck.Inspect(job).Complete
            : KuaishouArtifactDone(artifacts, artifactKey) ||
        (artifactKey != "download" && job?.StepStates.TryGetValue(key, out var state) == true &&
            state.Status == PublishJobStepStatus.Succeeded);

    private IReadOnlyList<string> CheckKuaishouQueueConfiguration(KuaishouPipelineRequest request,
        KuaishouPersonalConfig config, IReadOnlyList<string> targets, PublishJob[] jobs, CancellationToken ct)
    {
        bool download = false, text = false, poster = false, upload = false, form = false, missingCommitment = false;
        var nativeUpload = false;
        var enterprise = request.Platform == PublishPlatform.KuaishouEnterpriseRevenue;
        var jobsByDir = jobs.ToLookup(j => Path.GetFullPath(j.ProjectDirectory), StringComparer.OrdinalIgnoreCase);
        foreach (var directory in targets)
        {
            ct.ThrowIfCancellationRequested();
            var job = jobsByDir[directory].FirstOrDefault();
            var artifacts = request.Force ? null : KuaishouArtifactColumnStatusReader.Read(directory, enterprise);
            bool Pending(string key, string artifactKey) => request.Force || !IsPreparedKuaishouStep(job, artifacts, key, artifactKey);
            download |= request.Download && Pending("download", "download") && !KuaishouDownloadPolicy.ShouldSkip(directory);
            text |= request.Rewrite && Pending("rewrite", "rewrite_info") || request.AutoFill && Pending("auto-fill-info", "auto_fill_info");
            poster |= request.Poster && Pending("poster-rename", "generate_poster");
            if (request.Upload)
            {
                var completed = job?.StepStates.TryGetValue("weixin-upload", out var state) == true &&
                    state.Status == PublishJobStepStatus.Succeeded;
                if (request.RunVideoDedup)
                    completed = KuaishouAutoArchivePolicy.UploadCompleted(completed || artifacts?.HasSubmittedDedupBatch == true,
                        artifacts?.UploadStatus);
                if (!request.Force && completed && !WasKuaishouUploadStoppedBeforeReview(directory, request.Platform)) continue;
                upload = true;
                nativeUpload |= _kuaishouUploadService.UsesNativeDraft(request.Platform, directory, config);
                var workflow = KuaishouArtifactColumnStatusReader.ResolveDirectories(directory).WorkflowDirectory;
                var saved = new KuaishouPersonalUploadStateStore().Load(workflow, request.Platform);
                if (request.Force || !saved.FirstPageCompleted || string.IsNullOrWhiteSpace(saved.MiniSeriesId))
                {
                    form = true;
                    missingCommitment |= !File.Exists(KuaishouPersonalProjectDataService.ResolveCommitmentPdf(workflow, config)) &&
                        !File.Exists(config.CommitmentTemplateDocxPath);
                }
            }
        }

        var issues = new List<string>();
        if (text || poster)
        {
            var settings = KuaishouAccountAiSettings.Load(request.AccountId, AccountAiStore);
            issues.AddRange(CheckKuaishouAiConfiguration(settings, text, poster));
        }
        if (download)
        {
            var settings = _dramaSettings.LoadClientSettings().Clone();
            if (request.DramaSourceChain is { } chain)
                settings.DramaSourceChain = chain;
            var source = DramaSourceConfigurationValidator.Check(settings);
            if (!source.IsConfigured) issues.Add(source.Message);
        }
        if (upload)
        {
            issues.AddRange(KuaishouConfigurationValidator.Validate(config).Select(issue => "快手 → 发布配置：" + issue));
            var needsApiSession = nativeUpload || KuaishouUploadTransport.IsApi(config.UploadTransport);
            var needsIdentity = form || needsApiSession;
            if (missingCommitment)
                issues.Add("上传资料：项目缺少承诺函，请在快手 → 发布配置选择有效的承诺函 PDF 或 Word 模板。");
            if (needsIdentity && string.IsNullOrWhiteSpace(config.KuaishouNickname))
                issues.Add("快手 → 发布配置 → 账号与上传：缺少快手昵称。");
            if (needsIdentity && !enterprise && string.IsNullOrWhiteSpace(config.Username) && string.IsNullOrWhiteSpace(config.RealName))
                issues.Add("快手 → 发布配置 → 播出与人员：缺少制片人姓名。");
        }
        return issues;
    }

    private KuaishouQueueSessionManager CreateQueueSession(KuaishouPipelineRequest request, CancellationToken stop)
    {
        var account = new PublishJob
        {
            Platform = request.Platform, AccountId = request.AccountId, AccountName = request.AccountName,
            ConfigPath = request.ConfigPath,
        };
        var edition = KsSettleEdition(request.Platform);
        void Report(string message)
        {
            var line = $"「{request.AccountName}」{message}";
            AppendActivityLog(line);
            if (IsViewingKuaishouRun(request)) SetStatusMessage(line);
        }

        KuaishouDispatchLoginCache.Snapshot? current = null;
        var login = new KuaishouQueueLogin(account, _kuaishouSessionService, Report,
            result => current = KsSettleLogins.ConfirmLogin(account.AccountId, edition, result),
            path => current = KsSettleLogins.Capture(account.AccountId, edition, path));
        return new(login, stop, () =>
        {
            if (current is { } snapshot) KsSettleLogins.RejectQueueSession(snapshot);
        });
    }

    internal static IReadOnlyList<string> CheckKuaishouAiConfiguration(ClientSettings settings, bool text, bool poster)
    {
        var issues = new List<string>();
        if (poster)
        {
            var image = CreateKuaishouPosterSettings(settings);
            CheckModel("生成海报", "AI 图片", image.ImageModelEndpoint, image.ImageModelId, image.ImageModelApiKey);
            text |= !image.EraseMode && image.TitleVerifyEnabled;
        }
        if (text)
            CheckModel("改写、补齐字段或海报标题校验", "AI 文本", settings.AiTextEndpoint, settings.AiTextModel, settings.AiTextApiKey);
        return issues;

        void CheckModel(string step, string section, string endpoint, string model, string key)
        {
            var missing = new List<string>();
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                missing.Add("有效接口地址");
            if (string.IsNullOrWhiteSpace(model)) missing.Add("模型名称");
            if (string.IsNullOrWhiteSpace(key)) missing.Add("API Key");
            if (missing.Count > 0)
                issues.Add($"{step}：缺少{string.Join("、", missing)}。请在快手 → 发布配置 → AI 生成 → {section}中补全模型信息。默认 Key 在系统设置 → 平台配置中填写，也可配置账号专用 Key。");
        }
    }
}
