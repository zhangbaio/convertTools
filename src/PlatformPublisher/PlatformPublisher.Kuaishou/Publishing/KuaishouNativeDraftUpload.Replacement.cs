using System.Globalization;
using System.Text.Json;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed partial class KuaishouNativeDraftUpload
{
    internal static async Task<KuaishouDraftReplacePreview> PreviewReplacementAsync(PublishJob job,
        KuaishouPersonalConfig config, KuaishouPersonalProjectData data, KuaishouPersonalUploadState state,
        string seriesId, CancellationToken ct)
    {
        var id = ParseId(seriesId);
        using var gateway = KuaishouApiSession.Open(config.SessionAuthStatePath, KuaishouNativeDraftClient.EntryUrl);
        var client = new KuaishouNativeDraftClient(gateway);
        await client.CheckAccountAsync(config, job.Platform, ct);
        await CheckReplacementBindingAsync(client, job, state, ct);
        var original = await client.ReadReplaceTargetAsync(id, ct);
        var episodes = await ReadReplacementEpisodesAsync(client, id, data.VideoPaths.Count, ct);
        return new(id.ToString(CultureInfo.InvariantCulture), original.Title, data.Title, data.VideoPaths.Count)
        {
            Portal = KuaishouOperatorPortal.Native,
            PlatformEpisodeCount = episodes.Count,
            RebindingUncreatedDraft = state.NativeDraft is not null,
        };
    }

    internal async Task ReplaceAsync(PublishJob job, KuaishouPersonalConfig config,
        string seriesId, string platformTitle, int? verifiedEpisodeCount, IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job.AccountId))
            throw new InvalidOperationException("请先选择快手分账账号。");
        var id = ParseId(seriesId);
        using var gateway = KuaishouApiSession.Open(config.SessionAuthStatePath, KuaishouNativeDraftClient.EntryUrl);
        var client = new KuaishouNativeDraftClient(gateway);
        var (data, lease) = await projectData.OpenForUploadAsync(job, config, ct, progress);
        await using var videoLease = lease;
        var state = stateStore.Load(data.WorkflowDirectory, job.Platform);
        if (!ShouldUse(job.Platform, config, state))
            throw new InvalidOperationException("本地项目已绑定草稿或已有上传进度，请在任务队列继续执行。");
        if (data.VideoPaths.Count == 0)
            throw new InvalidOperationException("项目没有可上传的分集视频。");
        if (data.Title.Trim().Length is < 1 or > 20 || data.Intro.Trim().Length is < 1 or > 200)
            throw new InvalidOperationException("新版漫剧标题需为 1 到 20 字，简介需为 1 到 200 字。");

        var videos = Fingerprints(data.VideoPaths);
        await client.CheckAccountAsync(config, job.Platform, ct);
        await CheckReplacementBindingAsync(client, job, state, ct);
        var original = await client.ReadReplaceTargetAsync(id, ct);
        if (!string.Equals(platformTitle.Trim(), original.Title, StringComparison.Ordinal))
            throw new InvalidOperationException("目标草稿的标题已变更，请重新预览并确认。");
        var episodes = await ReadReplacementEpisodesAsync(client, id, videos.Count, ct);
        if (verifiedEpisodeCount is { } count && count != episodes.Count)
            throw new InvalidOperationException("目标草稿的分集已变更，请重新预览并确认。");
        data = data with { CommitmentPdfPath = await commitmentService.ResolveAsync(data, config, ct) };
        var input = await PrepareBaseAsync(gateway, client, job, config, data, progress, ct);
        if (state.NativeDraft is not null)
            await CheckReplacementBindingAsync(client, job, state, ct);

        state.BindVideoBatch(string.IsNullOrEmpty(data.VideoBatchIdentity) ? null : new(data.VideoBatchIdentity, data.VideoPaths));
        state.MiniSeriesId = id.ToString(CultureInfo.InvariantCulture);
        state.ReplaceExistingVideos = true;
        state.SkipTodayUploadCount = true;
        state.VideoBatchEpisodeCount = videos.Count;
        state.NativeDraft = new()
        {
            AccountId = job.AccountId,
            Title = data.Title.Trim(),
            CoverKey = input.Covers.Series,
            PosterKey = input.Covers.Poster,
            EpisodeCoverKey = input.Covers.Episode,
            Videos = videos,
            Replacement = new(original.Title, original.CoverKey, original.PosterKey,
                episodes.ToDictionary(row => row.Number, row => new KuaishouNativeOriginalEpisode(row.Id, row.ResourceId)),
                JsonSerializer.SerializeToElement(input.Fields))
        };
        state.Status = "running";
        state.CurrentStage = "native_replace_pending";
        state.LastError = "";
        await stateStore.SaveAsync(data.WorkflowDirectory, state, ct, job.Platform);
        progress?.Report($"在快手新平台用《{data.Title}》替换《{original.Title}》（{seriesId}），原草稿 {episodes.Count} 集，本地 {videos.Count} 集。");
        await ExecuteAsync(gateway, job, config, data, state, progress, ct);
    }

    internal static async Task CheckReplacementBindingAsync(KuaishouNativeDraftClient client, PublishJob job,
        KuaishouPersonalUploadState state, CancellationToken ct)
    {
        if (state.NativeDraft is not { } old)
            return;
        if (!old.CreationPending || old.Replacement is not null || old.Title.Length == 0 ||
            !string.Equals(old.AccountId, job.AccountId, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(state.MiniSeriesId) || state.FirstPageCompleted || state.EpisodeInfoCompleted ||
            state.VideosUploaded || state.ReviewSubmitted || old.FinishedResources.Count != 0 || old.PendingUploads.Count != 0 ||
            state.CurrentStage != "native_create_pending" || !KuaishouDailyUploadLimit.Matches(state.LastError))
            throw new InvalidOperationException("该项目已有新版草稿或创建结果待确认，请核对原草稿后在任务队列继续上传。");
        if ((await client.FindByTitleAsync(old.Title, ct)).Count != 0)
            throw new InvalidOperationException($"快手新版已找到《{old.Title}》的同名短剧，请核对上次创建结果。");
    }

    internal static async Task ApplyReplacementBaseAsync(KuaishouNativeDraftClient client, long id,
        KuaishouNativeDraftState draft, CancellationToken ct)
    {
        var replacement = draft.Replacement ?? throw new InvalidOperationException("缺少新版草稿替换记录。");
        var current = await client.ReadReplaceTargetAsync(id, ct);
        bool IsUpdated(KuaishouNativeReplaceTarget target) =>
            target.Title == draft.Title && target.CoverKey == draft.CoverKey && target.PosterKey == draft.PosterKey;
        if (IsUpdated(current))
            return;
        if (current != new KuaishouNativeReplaceTarget(replacement.OriginalTitle, replacement.OriginalCoverKey, replacement.OriginalPosterKey))
            throw new InvalidOperationException($"快手新版草稿 {id} 的标题或封面已改变，已暂停替换。");

        await client.UpdateBaseAsync(id, replacement.BaseFields, ct);
        if (!IsUpdated(await client.ReadReplaceTargetAsync(id, ct)))
            throw new InvalidOperationException($"快手尚未确认草稿 {id} 的基本信息更新，请继续执行以核对结果。");
    }

    private static async Task<IReadOnlyList<KuaishouNativeEpisode>> ReadReplacementEpisodesAsync(
        KuaishouNativeDraftClient client, long id, int expected, CancellationToken ct)
    {
        var episodes = await client.ReadEpisodesAsync(id, ct);
        if (episodes.Count == 0)
            return episodes;
        var reason = KuaishouDraftReplace.EpisodeCountMessage(episodes.Count, expected, id.ToString());
        if (reason.Length > 0)
            throw new InvalidOperationException(reason);
        CheckLayout(episodes, expected);
        return episodes;
    }
}
