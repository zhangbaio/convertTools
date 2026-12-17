using System.Text.Json;
using System.Text.Json.Nodes;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;
using Config = PlatformPublisher.Kuaishou.Publishing.KuaishouPersonalConfig;
using Snapshot = PlatformPublisher.Desktop.Services.KuaishouCloudLoginState.Snapshot;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer
{
    private static KuaishouAccountAiOptions RestoredAi(KuaishouAccountAiOptions localAi, KuaishouAccountAiOptions incoming,
        Snapshot? snapshot, bool restoreKeys, PlatformAiKeyConfiguration? platformAi)
    {
        var restored = MergeAi(RestoreAi(incoming), localAi)!;
        return restored with
        {
            TextKeys = localAi.TextKeys,
            ImageKeys = localAi.ImageKeys,
            BackupTextKeys = RestoreBackupKeys(localAi.TextKeys, localAi.BackupTextKeys,
                restoreKeys ? snapshot?.TextKeys : null, restored.TextPresets.Select(p => p.Endpoint), platformAi),
            BackupImageKeys = RestoreBackupKeys(localAi.ImageKeys, localAi.BackupImageKeys,
                restoreKeys ? snapshot?.ImageKeys : null, restored.ImagePresets.Select(p => p.Endpoint), platformAi)
        };
    }

    private static bool Equivalent<T>(T a, T b) =>
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(a), JsonSerializer.SerializeToNode(b));

    private static bool SensitiveField(string key) => key is nameof(Config.RealName) or nameof(Config.Username) or nameof(Config.DirectorInfoJson)
                        or nameof(Config.ScreenwriterInfoJson) || key.EndsWith("Prompt", StringComparison.Ordinal);

    private static string Display(JsonNode? value)
    {
        if (value == null) return "未设置";
        if (value is JsonValue scalar && scalar.TryGetValue<bool>(out var enabled)) return enabled ? "开启" : "关闭";
        return string.IsNullOrWhiteSpace(value.ToString()) ? "未设置" : value.ToString();
    }

    private static string FieldName(string key) => key switch
    {
        nameof(Config.CommitmentRecipientCompanyName) => "承诺函接收方",
        nameof(Config.RealName) => "实名",
        nameof(Config.Gender) => "性别",
        nameof(Config.NativeProducerName) => "原生制片人",
        nameof(Config.NativeProducerGender) => "制片人性别",
        nameof(Config.SubmitPreCheckWaitSeconds) => "提交前等待秒数",
        nameof(Config.RevenueShareHeadless) => "分账无头模式",
        nameof(Config.Headless) => "浏览器无头模式",
        nameof(Config.KeepBrowserOpenOnFailure) => "失败保留浏览器",
        nameof(Config.KuaishouNickname) => "快手昵称",
        nameof(Config.KuaishouId) => "快手ID",
        nameof(Config.Username) => "用户名",
        nameof(Config.Category) => "分类",
        nameof(Config.CategoryLevel1) => "一级分类",
        nameof(Config.CategoryLevel2) => "二级分类",
        nameof(Config.CategoryLevel3) => "三级分类",
        nameof(Config.ProductMethod) => "制作方式",
        nameof(Config.SeriesContentType) => "内容类型",
        nameof(Config.ProductionCost) => "制作成本",
        nameof(Config.AverageEpisodeMinutes) => "平均单集时长",
        nameof(Config.BroadcastDate) => "播出日期",
        nameof(Config.SaleType) => "售卖类型",
        nameof(Config.FreeEpisodeCount) => "免费集数",
        nameof(Config.UnlockEpisodeCount) => "解锁集数",
        nameof(Config.EpisodePrice) => "单集价格",
        nameof(Config.SeriesPrice) => "全剧价格",
        nameof(Config.Actors) => "演员",
        nameof(Config.Directors) => "导演",
        nameof(Config.DirectorInfoJson) => "导演信息",
        nameof(Config.Screenwriters) => "编剧",
        nameof(Config.ScreenwriterInfoJson) => "编剧信息",
        nameof(Config.ProductionOrganization) => "制作机构",
        nameof(Config.PersonalProductionOrganization) => "个人版制作机构",
        nameof(Config.AudienceGender) => "受众性别",
        nameof(Config.PlotLabels) => "剧情标签",
        nameof(Config.TagLabels) => "标签",
        nameof(Config.HasCopyrightProof) => "版权证明",
        nameof(Config.CopyrightValidStartTime) => "版权开始日期",
        nameof(Config.CopyrightValidEndTime) => "版权结束日期",
        nameof(Config.HasSubAuthorizationRight) => "转授权",
        nameof(Config.FullSceneDisplay) => "全场景展示",
        nameof(Config.RevenueShareFullSceneDisplay) => "分账全场景展示",
        nameof(Config.UploadPortal) => "上传入口",
        nameof(Config.UploadTransport) => "上传方式",
        nameof(Config.VideoMetadataEnabled) => "视频元数据",
        nameof(Config.BroadcastTimeMode) => "播出时间模式",
        nameof(Config.SpecialTheme) => "特殊题材",
        nameof(Config.UploadTimeoutMinutes) => "上传超时分钟数",
        nameof(Config.RunMode) => "运行模式",
        nameof(Config.ForceRerun) => "强制重跑",
        nameof(Config.StepCreateSeries) => "创建剧集",
        nameof(Config.StepUploadImages) => "上传图片",
        nameof(Config.StepUploadVideos) => "上传视频",
        nameof(Config.StepUploadVideosOss) => "上传视频到OSS",
        nameof(Config.StepSubmitSeries) => "提交剧集",
        nameof(Config.StepOnlineSeries) => "上架剧集",
        nameof(Config.StepDistributionSeries) => "分销剧集",
        nameof(Config.StepDeleteOssVideos) => "删除OSS视频",
        nameof(Config.ProjectImageTemplateId) => "工程图模板",
        nameof(Config.UploadProjectImageTemplateId) => "上传工程图模板",
        nameof(Config.PersonalProjectImageTemplateId) => "个人版工程图模板",
        nameof(Config.EnterpriseProjectImageTemplateId) => "企业版工程图模板",
        nameof(Config.PrepareDownload) => "下载",
        nameof(Config.PrepareRewriteInfo) => "改写",
        nameof(Config.PrepareGeneratePoster) => "生成海报",
        nameof(Config.PrepareGenerateGuaranteeLetter) => "生成承诺函",
        nameof(Config.PrepareGenerateProjectImages) => "生成工程图",
        nameof(Config.PrepareAutoFillInfo) => "补字段",
        nameof(Config.PrepareForceRerunCompletedSteps) => "准备阶段强制重跑",
        nameof(Config.AutoOnlineEnabled) => "自动上架",
        nameof(Config.ScheduledShelfEnabled) => "定时上架",
        nameof(Config.ScheduledShelfMode) => "上架模式",
        nameof(Config.ScheduledShelfIntervalHours) => "上架间隔小时数",
        nameof(Config.ScheduledShelfDailyTime) => "每日上架时间",
        nameof(Config.ScheduledShelfOnlyWhenIdle) => "仅空闲时上架",
        nameof(Config.ScheduledShelfMaxItemsPerRound) => "每轮上架上限",
        nameof(Config.AutoOnlineIntervalMinutes) => "自动上架间隔分钟数",
        nameof(Config.AutoOnlineMaxItemsPerRound) => "自动上架每轮上限",
        nameof(Config.AutoOnlineMaxWaitDays) => "最长等待天数",
        nameof(Config.AutoOnlineOnlyWhenIdle) => "仅空闲时自动上架",
        nameof(Config.DistributionEnabled) => "启用分销",
        nameof(Config.DistributionMode) => "分销模式",
        nameof(Config.DistributionDefaultRatePercent) => "默认分销比例",
        nameof(Config.DistributionSubmitEnabled) => "提交分销",
        nameof(Config.DistributionAllowJuxing) => "允许聚星",
        nameof(Config.DistributionAllowOnlineTime) => "允许上线时间",
        nameof(Config.DistributionAllowOnlineTimeText) => "分销上线时间",
        nameof(Config.OnlineAutoDistributionEnabled) => "上线后自动分销",
        nameof(Config.OnlineCleanupEnabled) => "自动清理",
        nameof(Config.OnlineKeepOnlineDays) => "保留上线天数",
        nameof(Config.OnlineKeepRejectedDays) => "保留驳回天数",
        nameof(Config.OnlineKeepInvalidDays) => "保留无效天数",
        nameof(Config.OnlineKeepManualOnlineDays) => "保留手动上线天数",
        nameof(Config.OnlineNotifyEnabled) => "上线通知",
        nameof(Config.OnlineNotifyRejectedEnabled) => "驳回通知",
        nameof(Config.OnlineNotifyRejectedOnce) => "仅通知一次",
        nameof(Config.OnlineShowResultDialog) => "上线结果弹窗",
        nameof(Config.OnlineNoticeConditions) => "上线通知条件",
        nameof(Config.SettlementFullInfoSystemPrompt) => "分账系统提示词",
        nameof(Config.SettlementFullInfoBatchPrompt) => "分账批量提示词",
        nameof(Config.SettlementFullInfoRetryPrompt) => "分账重试提示词",
        _ => key
    };

    private CloudRestorePreview CompareAccounts(ChangePlan[] plan, KuaishouRestoreOptions options,
        IReadOnlyDictionary<string, Snapshot>? snapshots, IReadOnlyList<CloudDirectoryConflict> directories,
        IReadOnlyList<CloudCommitmentChoice> choices, IReadOnlyDictionary<string, string> files, KuaishouDownloadBackup? download)
    {
        var rows = new List<CloudAccountChange>();
        var catalog = options.PublishSettings ? templates.Load() : null;
        var platformAi = options.PublishSettings && options.RestoreAiKeys && snapshots != null
            ? PlatformAiDefaults.Load(PlatformAiTarget.Kuaishou) : null;
        foreach (var item in plan.Where(item => item.Kind != Change.Skip))
        {
            var source = item.Source;
            var target = item.Destination;
            var id = target?.Id ?? item.NewId ?? source.Id;
            var snapshot = snapshots?.GetValueOrDefault(source.Id);
            var fields = new List<CloudFieldChange>();
            void Changed(string key, string label, bool present = true) =>
                fields.Add(new(key, label, present ? "已设置" : "未设置", present ? "将更新" : "将新增"));
            if (options.PublishSettings)
            {
                var local = target == null ? new Config() : ReadConfig(target);
                var baseline = target == null ? new Dictionary<string, string>() : Baseline(id, source);
                var before = ConfigFields(local);
                var after = ConfigFields(MergeConfig(local, source.Config));
                foreach (var key in PortableFields)
                {
                    if (!ProvidedConfigField(key, source.Config[key]) || JsonNode.DeepEquals(before[key], after[key])) continue;
                    var warning = baseline.TryGetValue(key, out var last) && last != Digest(before[key])
                        ? last == Digest(after[key]) ? "仅本机修改" : "双方已修改" : null;
                    if (SensitiveField(key))
                        Changed(key, FieldName(key), !string.IsNullOrWhiteSpace(before[key]?.ToString()));
                    else
                        fields.Add(new(key, FieldName(key), Display(before[key]), Display(after[key])));
                    if (warning != null) fields[^1] = fields[^1] with { Warning = warning };
                }
                if (target?.KuaishouRemovedFromWorkspace == true || target != null && !Same(target.KuaishouAccountEdition, source.Edition))
                    Changed("profile", "恢复账号档案");
                if ((!item.Explicit || source.Edition == "personal") && !string.IsNullOrWhiteSpace(source.PersonalAccount)
                    && source.PersonalAccount != target?.KuaishouPersonalAccount)
                    Changed("personal", "个人版账号");
                if ((!item.Explicit || source.Edition == "enterprise") && !string.IsNullOrWhiteSpace(source.EnterpriseAccount)
                    && source.EnterpriseAccount != target?.KuaishouEnterpriseAccount)
                    Changed("enterprise", "企业版账号");
                if (source.CommitmentPdf is { } pdf &&
                    (files.ContainsKey(pdf.Sha256) || choices.Any(c => c.AccountId == source.Id && c.UseCloud)) &&
                    ReadPdfHash(local.CommitmentPdfPath) != pdf.Sha256 &&
                    !choices.Any(c => c.AccountId == source.Id && !c.UseCloud))
                    Changed("pdf", "承诺函 PDF", File.Exists(local.CommitmentPdfPath));
                if (snapshot?.Template != null && !SameAsset(local.CommitmentTemplateDocxPath, snapshot.Template))
                    Changed("template", "承诺函模板", File.Exists(local.CommitmentTemplateDocxPath));
                if (snapshot?.Seal != null && !SameAsset(local.CommitmentSealPath, snapshot.Seal))
                    Changed("seal", "印章", File.Exists(local.CommitmentSealPath));
                if (snapshot?.ImageTemplate is { } images && !SameImages(local, source.Edition, images))
                    Changed("images", "工程图模板文件", Directory.Exists(local.RestoredProjectImageRoot));
                if (source.Ai != null)
                {
                    var existing = aiStore.Load(id);
                    var next = RestoredAi(existing, source.Ai, snapshot, options.RestoreAiKeys, platformAi);
                    if (!Equivalent(PortableAi(existing), PortableAi(next))) Changed("ai", "AI 预设与提示词", aiStore.HasSettings(id));
                    if (!Equivalent(existing.BackupTextKeys, next.BackupTextKeys) || !Equivalent(existing.BackupImageKeys, next.BackupImageKeys))
                        Changed("keys", "AI 密钥");
                }
                if (snapshot?.Missing?.Contains("视频去重") != true)
                {
                    var binding = VideoDedupTemplateAccount.ForKuaishou(id);
                    var enabled = _settings.TryLoad<bool>(id, KuaishouVideoDedup.EnabledKey, out var on) && on;
                    var preset = catalog!.SelectedTemplateId(binding) == null ? null : catalog.DefaultFor(binding);
                    if (enabled != source.DedupEnabled)
                        fields.Add(new("dedupEnabled", "视频去重", enabled ? "开启" : "关闭", source.DedupEnabled ? "开启" : "关闭"));
                    if (preset?.Preset.Fingerprint() != source.Dedup?.Preset.Fingerprint())
                        fields.Add(new("dedup", "视频去重模板", preset?.Name ?? "默认", source.Dedup?.Name ?? "默认"));
                }
            }
            if (options.RestoreDirectories)
                foreach (var directory in directories.Where(d => d.AccountId == source.Id && !d.KeepLocal &&
                    !CloudDirectoryConflict.PathsMatch(d.Local, d.Selected)))
                    fields.Add(new(directory.IsArchive ? "archive" : "work", directory.IsArchive ? "归档目录" : "工作目录",
                        directory.Local.Length == 0 ? "未设置" : directory.Local, directory.Selected));
            if (snapshot != null && (target == null || !string.IsNullOrWhiteSpace(item.TargetPlatformId))
                && KuaishouAccountEdition.TryGetPlatform(source.Edition, out var platform))
            {
                if (options.Credentials && snapshot.Phone != null && snapshot.Password != null)
                {
                    var saved = credentials.Load(id, platform);
                    if (saved.LoginPhone != snapshot.Phone || saved.LoginPassword != snapshot.Password)
                        Changed("credentials", "登录手机号和密码", !string.IsNullOrEmpty(saved.LoginPhone));
                }
                if (options.Sessions && snapshot.State.Length > 0 && KuaishouCloudLoginState.Filter(snapshot.State) is { } state)
                {
                    var previous = target == null ? null : KuaishouCloudLoginState.Read(AuthStatePath(target, source.Edition));
                    if (previous == null || options.ReplaceLocalSessions && SessionDigest(previous) != SessionDigest(state))
                        Changed("session", "登录状态", previous != null);
                }
            }
            if (target == null && (options.PublishSettings || fields.Count > 0)) Changed("profile", "新增账号档案", false);
            if (fields.Count > 0)
                rows.Add(new(source.Id, CloudProfileName(source), source.Edition, target == null, fields));
        }
        var global = download != null && downloadSettings != null && options.RestoreDownload &&
            (download != KuaishouDownloadBackup.Capture(downloadSettings.Load()) || !string.IsNullOrWhiteSpace(options.DownloadDeviceId));
        return new(plan.Length, plan.Count(item => item.Kind == Change.Skip), rows, global);
    }

    private static bool SameAsset(string path, byte[] data)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return file.Length == data.Length && System.Security.Cryptography.SHA256.HashData(file)
            .AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(data));
    }

    private bool SameImages(Config config, string edition, Dictionary<string, byte[]> images)
    {
        try
        {
            var local = ReadImageTemplate(config, edition, workspaceSettings?.Load().TiktokProjectImageTemplateRoot);
            return local != null && local.Count == images.Count &&
                images.All(pair => local.TryGetValue(pair.Key, out var value) && value.AsSpan().SequenceEqual(pair.Value));
        }
        catch (Exception ex) when (OptionalFieldError(ex)) { return false; }
    }
}
