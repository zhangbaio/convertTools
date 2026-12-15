using System.Globalization;
using System.Text.Json;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed class KuaishouNativeDraftState
{
    public string AccountId { get; set; } = "";
    public string Title { get; set; } = "";
    public string CoverKey { get; set; } = "";
    public string PosterKey { get; set; } = "";
    public string EpisodeCoverKey { get; set; } = "";
    public bool CreationPending { get; set; }
    public List<string> Videos { get; set; } = [];
    public Dictionary<int, long> FinishedResources { get; set; } = [];
    public Dictionary<int, KuaishouNativeUploadCheckpoint> PendingUploads { get; set; } = [];
    public KuaishouNativeSaleDraft? Sale { get; set; }
    public KuaishouNativeReplacement? Replacement { get; set; }
}

public sealed record KuaishouNativeReplacement(string OriginalTitle, string OriginalCoverKey, string OriginalPosterKey,
    Dictionary<int, KuaishouNativeOriginalEpisode> Episodes, JsonElement BaseFields)
{
    public bool EpisodeWriteStarted { get; set; }
}

public sealed record KuaishouNativeOriginalEpisode(long Id, long ResourceId);

public sealed record KuaishouNativeUploadCheckpoint(long ResourceId, byte[] ProtectedTicket, bool TransferCompleted);

public sealed record KuaishouNativeSaleDraft(string VersionName, int SaleType, int UnlockStart,
    int AdUnlockCount, int SeriesPriceCents, int EpisodePriceCents)
{
    internal static KuaishouNativeSaleDraft FromConfig(KuaishouPersonalConfig config, int episodeCount)
    {
        if (config.FreeEpisodeCount < 0 || config.FreeEpisodeCount >= episodeCount)
            throw new InvalidOperationException($"当前共 {episodeCount} 集，前 N 集免费需介于 0 和 {episodeCount - 1} 之间。");
        if (config.UnlockEpisodeCount < 1 || config.UnlockEpisodeCount > episodeCount - config.FreeEpisodeCount)
            throw new InvalidOperationException("观看一次广告解锁的集数需介于 1 和收费集数之间。");

        return new("默认版本", 3, config.FreeEpisodeCount + 1, config.UnlockEpisodeCount, 0, 0);
    }

    public string Describe() => $"自然流量版本「{VersionName}」，分账，从第 {UnlockStart} 集开始" + (SaleType == 3
        ? $"看广告解锁，每次解锁 {AdUnlockCount} 集。"
        : $"付费解锁，整剧 ¥{SeriesPriceCents / 100m:0.00}" +
          (SaleType == 2 ? $"，单集 ¥{EpisodePriceCents / 100m:0.00}。" : "。"));
}

internal sealed partial class KuaishouNativeDraftUpload(
    KuaishouPersonalProjectDataService projectData,
    KuaishouPersonalUploadStateStore stateStore,
    KuaishouCommitmentService commitmentService,
    Func<string, KuaishouPublishInfoAiSettings>? readAiSettings,
    Func<TimeSpan, CancellationToken, Task>? delayVideoRetry = null,
    KuaishouOnlineQueueStore? onlineQueue = null)
{
    private const int CoverLimit = 5 * 1024 * 1024;
    private const int EpisodeCoverLimit = 10 * 1024 * 1024;
    internal const string SaleSubmissionPending = "native_sale_submitting";
    public const string ReplacementDraftReady = "native_replace_draft_saved";

    internal static bool ShouldUse(PublishPlatform platform, KuaishouPersonalConfig config, KuaishouPersonalUploadState state) =>
        (platform is PublishPlatform.KuaishouEnterpriseRevenue or PublishPlatform.KuaishouPersonalRevenue) &&
        (state.NativeDraft is not null ||
            config.ResolveUploadPortal() == KuaishouOperatorPortal.Native &&
            string.IsNullOrWhiteSpace(state.MiniSeriesId) && !state.FirstPageCompleted &&
            !state.EpisodeInfoCompleted && !state.VideosUploaded && !state.ReviewSubmitted &&
            !state.ReplaceExistingVideos && !state.IsReviewResultPending);

    public async Task RunAsync(PublishJob job, KuaishouPersonalConfig config, IProgress<string>? progress, CancellationToken ct,
        KuaishouQueueSessionManager? queue = null)
    {
        if (string.IsNullOrWhiteSpace(job.AccountId))
            throw new InvalidOperationException("请先选择快手分账账号。");
        using var session = KuaishouApiSession.Open(config.SessionAuthStatePath, KuaishouNativeDraftClient.EntryUrl);
        session.QueueSession = queue;
        var (data, lease) = await projectData.OpenForUploadAsync(job, config, ct, progress);
        await using var videoLease = lease;
        var state = stateStore.Load(data.WorkflowDirectory, job.Platform);
        if (!ShouldUse(job.Platform, config, state))
            throw new InvalidOperationException("该项目应使用旧平台，请重新执行队列。");
        if (state.NativeDraft is null)
            data = data with { CommitmentPdfPath = await commitmentService.ResolveAsync(data, config, ct) };
        await ExecuteAsync(session, job, config, data, state, progress, ct);
    }

    internal async Task ExecuteAsync(IKuaishouKdjGateway gateway, PublishJob job, KuaishouPersonalConfig config,
        KuaishouPersonalProjectData data, KuaishouPersonalUploadState state, IProgress<string>? progress, CancellationToken ct)
    {
        var client = new KuaishouNativeDraftClient(gateway, delayVideoRetry);
        var title = data.Title.Trim();
        var intro = data.Intro.Trim();
        if (title.Length is < 1 or > 20)
            throw new InvalidOperationException($"新版漫剧标题需要 1 到 20 个字，当前 {title.Length} 个字。");
        if ((state.NativeDraft is null || state.NativeDraft.Replacement is not null) && (intro.Length is < 1 or > 200))
            throw new InvalidOperationException($"新版漫剧简介需要 1 到 200 个字，当前 {intro.Length} 个字。请修改项目的短剧信息。");
        if (data.VideoPaths.Count == 0)
            throw new InvalidOperationException("项目没有可上传的分集视频。");
        var native = state.NativeDraft;
        var videos = Fingerprints(data.VideoPaths);
        if (native is not null && (!string.Equals(native.AccountId, job.AccountId, StringComparison.OrdinalIgnoreCase) ||
            native.Title != title || !native.Videos.SequenceEqual(videos)))
            throw new InvalidOperationException("当前账号、剧名或分集文件与新版草稿绑定不符。请恢复原账号和原视频后续传。");

        var queue = (gateway as KuaishouApiSession)?.QueueSession;
        if (queue is null)
            await client.CheckAccountAsync(config, job.Platform, ct);
        if (await ReconcileReviewAsync(client, stateStore, job, data.WorkflowDirectory, state, ct))
        {
            onlineQueue?.Register(job, data, state, config);
            progress?.Report($"快手新版短剧 {state.MiniSeriesId} 已确认提审。");
            return;
        }

        if (state.CurrentStage == SaleSubmissionPending)
            throw new InvalidOperationException("快手尚未确认上次新版提审结果。请在新版短剧列表核对审核与售卖版本状态。");

        var sale = KuaishouNativeSaleDraft.FromConfig(config, data.VideoPaths.Count);
        var checkingPreviousCreation = native?.CreationPending == true;
        Task SaveAsync(CancellationToken token) => stateStore.SaveAsync(data.WorkflowDirectory, state, token, job.Platform);
        try
        {
            if (native is null)
            {
                KuaishouDailyUploadLimit.ThrowIfNoted(job.AccountId);
                if ((await client.FindByTitleAsync(title, ct)).Count != 0)
                    throw new InvalidOperationException($"新版已有同名短剧《{title}》，请在快手核对后再创建。");

                var input = await PrepareBaseAsync(gateway, client, job, config, data, progress, ct);
                native = new KuaishouNativeDraftState
                {
                    AccountId = job.AccountId, Title = title, Videos = videos,
                    CoverKey = input.Covers.Series, PosterKey = input.Covers.Poster, EpisodeCoverKey = input.Covers.Episode,
                    CreationPending = true,
                };
                state.BindVideoBatch(string.IsNullOrEmpty(data.VideoBatchIdentity) ? null : new(data.VideoBatchIdentity, data.VideoPaths));
                state.NativeDraft = native;
                state.VideoBatchEpisodeCount = videos.Count;
                state.Status = "running";
                state.CurrentStage = "native_create_pending";
                state.LastError = "";
                await SaveAsync(ct);
                var created = await CreateDraftAsync(client, queue, native, input.Fields, ct);
                state.MiniSeriesId = created.ToString(CultureInfo.InvariantCulture);
                native.CreationPending = false;
                state.FirstPageCompleted = true;
                state.CurrentStage = "native_draft_saved";
                await SaveAsync(CancellationToken.None);
            }
            else if (native.CreationPending)
            {
                var matches = await client.FindByTitleAsync(title, ct);
                if (matches.Count == 0)
                {
                    KuaishouDailyUploadLimit.ThrowIfNoted(job.AccountId);
                    if (KuaishouDailyUploadLimit.Matches(state.LastError))
                    {
                        if (state.UpdatedAt.LocalDateTime.Date == DateTime.Today)
                            throw new KuaishouDailyUploadLimitException();
                        throw new InvalidOperationException("上次创建草稿因快手单日上传限额被拒绝，本次未查到同名短剧。请核对平台记录后再处理。");
                    }
                    throw new InvalidOperationException("本次未查到同名短剧，上次创建结果待确认。请在新版短剧列表核对，避免再次创建。");
                }
                if (matches.Count > 1)
                    throw new InvalidOperationException("查到多部同名短剧，无法确认上次创建的草稿。请在新版短剧列表核对。");
                await client.CheckDraftAsync(matches[0], native, ct);
                state.MiniSeriesId = matches[0].ToString(CultureInfo.InvariantCulture);
                native.CreationPending = false;
                state.FirstPageCompleted = true;
                await SaveAsync(CancellationToken.None);
            }

            var id = ParseId(state.MiniSeriesId);
            if (native.Replacement is not null)
            {
                // Check the original episode bindings before changing any draft metadata.
                _ = BuildResumeLayout(await client.ReadEpisodesAsync(id, ct), native, videos.Count);
                await ApplyReplacementBaseAsync(client, id, native, ct);
            }
            await client.CheckDraftAsync(id, native, ct);
            if (native.Replacement is not null && !state.FirstPageCompleted)
            {
                state.FirstPageCompleted = true;
                state.CurrentStage = "native_replace_base_saved";
                await SaveAsync(CancellationToken.None);
            }
            var episodes = await client.ReadEpisodesAsync(id, ct);
            if (state.EpisodeInfoCompleted)
                CheckLayout(episodes, videos.Count);

            var layout = BuildResumeLayout(episodes, native, videos.Count);
            var unattached = layout.Where(row => row.ResourceId == 0).ToArray();
            var toAttach = unattached.Where(row => native.FinishedResources.ContainsKey(row.Number)).Select(row => row.Number).ToArray();
            var toResume = unattached.Where(row => native.PendingUploads.ContainsKey(row.Number)).Select(row => row.Number).ToArray();
            var toUpload = unattached.Where(row => !native.FinishedResources.ContainsKey(row.Number) &&
                !native.PendingUploads.ContainsKey(row.Number)).Select(row => row.Number).ToArray();
            state.Status = "running";
            state.CurrentStage = "native_episode_upload";
            state.LastError = "";
            await SaveAsync(ct);
            progress?.Report($"新版漫剧草稿 {id}：线上已有 {episodes.Count}/{videos.Count} 集，" +
                $"视频已匹配 {layout.Length - unattached.Length} 集，待挂接 {DescribeEpisodes(toAttach)}，" +
                $"待续传 {DescribeEpisodes(toResume)}，待新上传 {DescribeEpisodes(toUpload)}。");
            for (var index = 0; index < layout.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var row = layout[index];
                if (row.ResourceId > 0)
                    continue;

                if (!native.FinishedResources.TryGetValue(row.Number, out var resource))
                {
                    var saved = native.PendingUploads.GetValueOrDefault(row.Number);
                    var pending = saved is null ? null : stateStore.OpenVideoCheckpoint(saved);
                    resource = await client.UploadEpisodeAsync(id, data.VideoPaths[index], row.Number, videos.Count, pending,
                        async checkpoint =>
                        {
                            native.PendingUploads[row.Number] = stateStore.ProtectVideoCheckpoint(checkpoint);
                            await SaveAsync(CancellationToken.None);
                        }, progress, ct);
                    native.FinishedResources[row.Number] = resource;
                    native.PendingUploads.Remove(row.Number);
                    await SaveAsync(CancellationToken.None);
                    progress?.Report($"新版漫剧草稿 {id}：第 {row.Number}/{videos.Count} 集视频已上传并记录。");
                }
                else
                {
                    progress?.Report($"新版漫剧草稿 {id}：第 {row.Number}/{videos.Count} 集沿用已上传的视频。");
                }
                layout[index] = row with { ResourceId = resource };
            }

            var replacing = native.Replacement is not null;
            if (replacing ? !MatchesSavedLayout(episodes, layout, verifyTitles: true)
                : episodes.Count != layout.Length || episodes.Any(row => row.ResourceId == 0))
            {
                if (native.Replacement is { Episodes.Count: 0, EpisodeWriteStarted: false } empty)
                {
                    empty.EpisodeWriteStarted = true;
                    await SaveAsync(ct);
                }
                episodes = await SaveAndConfirmEpisodesAsync(client, id, layout, episodes.Count != 0, progress, ct, replacing);
            }

            state.EpisodeInfoCompleted = true;
            state.CurrentStage = "native_episode_saved";
            await SaveAsync(CancellationToken.None);
            await WaitForPreviewsAsync(client, id, episodes, ct);
            state.VideosUploaded = true;
            state.Status = "draft_saved";
            native.Sale = sale;
            state.CurrentStage = "native_sale_ready";
            await SaveAsync(CancellationToken.None);
            await client.CheckCanCreateSaleAsync(id, native, ct);
            progress?.Report($"正在通过新版接口创建售卖版本并提审。{sale.Describe()}");
            state.CurrentStage = SaleSubmissionPending;
            await SaveAsync(ct);
            var rejected = await SubmitSaleAsync(client, queue, id, native, sale, ct);
            if (rejected is not null)
            {
                state.CurrentStage = "native_sale_ready";
                await SaveAsync(CancellationToken.None);
                if (KuaishouDailyUploadLimit.Matches(rejected))
                    throw new KuaishouDailyUploadLimitException();
                throw new InvalidOperationException($"快手新版提交售卖审核失败：{rejected}");
            }

            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (await ReconcileReviewAsync(client, stateStore, job, data.WorkflowDirectory, state, ct))
                {
                    onlineQueue?.Register(job, data, state, config);
                    progress?.Report($"快手新版短剧 {id} 已确认提审。");
                    return;
                }
                if (attempt < 4)
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            throw new InvalidOperationException("快手已接收新版提审请求，审核状态尚未确认。请稍后重试以同步结果。");
        }
        catch (Exception ex)
        {
            if (KuaishouDailyUploadLimit.Is(ex))
                KuaishouDailyUploadLimit.TryNote(job.AccountId);
            if (state.NativeDraft is not null && !(checkingPreviousCreation && state.NativeDraft.CreationPending))
            {
                state.Status = ex is OperationCanceledException ? "stopped" : "failed";
                state.LastError = ex is OperationCanceledException ? "" : ex.Message;
                await SaveAsync(CancellationToken.None);
            }
            throw;
        }
    }

    internal static async Task<long> CreateDraftAsync(KuaishouNativeDraftClient client,
        KuaishouQueueSessionManager? queue, KuaishouNativeDraftState draft, object fields, CancellationToken ct)
    {
        if (queue is null) return await client.CreateAsync(fields, ct);
        return await queue.RunAsync(async retry =>
        {
            if (retry)
            {
                var matches = await client.FindByTitleAsync(draft.Title, ct);
                if (matches.Count > 1)
                    throw new InvalidOperationException("存在多部同名短剧，请核对上次创建的草稿。");
                if (matches.Count == 1)
                {
                    await client.CheckDraftAsync(matches[0], draft, ct);
                    return matches[0];
                }
                KuaishouDailyUploadLimit.ThrowIfNoted(KuaishouDailyUploadLimit.CurrentAccountId);
            }
            return await client.CreateAsync(fields, ct);
        }, ct);
    }

    internal static async Task<string?> SubmitSaleAsync(KuaishouNativeDraftClient client,
        KuaishouQueueSessionManager? queue, long id, KuaishouNativeDraftState draft,
        KuaishouNativeSaleDraft sale, CancellationToken ct)
    {
        if (queue is null) return await client.SubmitSaleAsync(id, sale, ct);
        return await queue.RunAsync(async retry =>
        {
            if (retry)
            {
                if (await client.IsReviewSubmittedAsync(id, draft, ct)) return null;
                await client.CheckCanCreateSaleAsync(id, draft, ct);
            }
            return await client.SubmitSaleAsync(id, sale, ct);
        }, ct);
    }

    internal static async Task<bool> ReconcileReviewAsync(KuaishouNativeDraftClient client,
        KuaishouPersonalUploadStateStore store, PublishJob job, string workflow, KuaishouPersonalUploadState state, CancellationToken ct)
    {
        if (state.NativeDraft is not { } draft || !state.VideosUploaded ||
            (draft.Sale is null && draft.Replacement is null) ||
            !string.Equals(draft.AccountId, job.AccountId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (state.ReviewSubmitted)
            return true;

        var id = ParseId(state.MiniSeriesId);
        if (!await client.IsReviewSubmittedAsync(id, draft, ct))
            return false;

        state.Status = "completed";
        state.CurrentStage = "review_submitted";
        state.LastError = "";
        state.ReviewSubmitted = true;
        state.SubmittedAt = DateTimeOffset.Now;
        await store.SaveAsync(workflow, state, CancellationToken.None, job.Platform);
        return true;
    }

    internal async Task<(object Fields, KuaishouNativeCoverKeys Covers)> PrepareBaseAsync(
        IKuaishouKdjGateway gateway, KuaishouNativeDraftClient client, PublishJob job, KuaishouPersonalConfig config,
        KuaishouPersonalProjectData data, IProgress<string>? progress, CancellationToken ct)
    {
        if (data.ProjectImagePaths.Count != 4)
            throw new InvalidOperationException("请准备 4 张快手工程图和承诺函。");
        var enterprise = job.Platform == PublishPlatform.KuaishouEnterpriseRevenue;
        var size = await KuaishouPersonalFirstPageService.ProbeVideoSizeAsync(data.VideoPaths[0], ct);
        var form = KuaishouPersonalFormResolver.Resolve(config, size.Width, size.Height);
        var producer = ResolveProducer(data.WorkflowDirectory, config, enterprise);
        var (director, writer) = KuaishouPersonalFormResolver.ResolveCrew(config, form, enterprise);
        var audience = KuaishouSeriesDraftClient.ReadAudienceGender(data.WorkflowDirectory, enterprise) ??
            throw new InvalidOperationException("缺少有效的剧集受众，请先执行 AI 改写或补字段。");
        var catalog = await KuaishouClassificationCatalog.LoadAsync(gateway, ct);
        var (tags, plots) = await KuaishouClassificationRepair.ResolveAsync(
            Path.Combine(data.WorkflowDirectory, enterprise ? "kuaishou-enterprise-auto-fill.json" : "kuaishou-auto-fill.json"),
            data.Title, data.Intro, catalog,
            KuaishouClassificationRepair.ForAccount(readAiSettings, job.AccountId), progress, ct);
        progress?.Report($"{job.Platform.DisplayName()}新版署名：导演 {director.Name} / {director.Gender}，编剧 {writer.Name} / {writer.Gender}。");
        var org = ResolveProductionOrganization(config, form, enterprise);
        if (org.Length == 0 || !DateTime.TryParse(form.BroadcastDate, out var broadcastDate) ||
            !double.TryParse(form.ProductionCost, out var cost))
            throw new InvalidOperationException("请补齐制作机构、播出日期及制作成本。");
        var directorInfo = new { name = director.Name, gender = MapGender(director.Gender, "导演") };
        var writerInfo = new { name = writer.Name, gender = MapGender(writer.Gender, "编剧") };

        var covers = await KuaishouNativeCovers.UploadAsync(client, data, ct);
        var projects = new List<string>();
        foreach (var image in data.ProjectImagePaths)
            projects.Add(await client.UploadImageAsync(image, "工程图", CoverLimit, ct));
        var letter = await client.UploadImageAsync(data.CommitmentPdfPath, "承诺函", EpisodeCoverLimit, ct);
        return (new
        {
            seriesContentType = 2,
            miniSeriesTitle = data.Title.Trim(),
            description = data.Intro.Trim(),
            coverImgKey = covers.Series,
            posterImgKey = covers.Poster,
            miniSeriesTagIdList = tags,
            plotList = plots,
            audienceGender = audience,
            productMethod = KuaishouSeriesDraft.ProductMethodCode(form.ComicMethodLabel, 2),
            authorDeclaration = KuaishouSeriesDraft.ChoiceCode(KuaishouFormChoices.AuthorDeclarations, form.AuthorDeclarationLabel, "1", "作者声明"),
            updateEnd = form.Finished,
            allSceneShowFlag = config.RevenueShareFullSceneDisplay,
            profileSceneShowFlag = config.RevenueShareFullSceneDisplay,
            searchSceneShowFlag = config.RevenueShareFullSceneDisplay,
            rankSceneShowFlag = config.RevenueShareFullSceneDisplay,
            hasSeriesCollection = false,
            copyrightProofType = 1,
            copyrightProofMaterialInfoList = new[]
            {
                new
                {
                    materialType = KuaishouSeriesDraft.OnsiteProjectMaterialType,
                    fileKeyList = projects,
                    commitmentLetterKeyList = new[] { letter },
                },
            },
            hasFilingNo = false,
            productionForm = MapProductionForm(form.ProductionForm),
            productionDate = form.ProductionDate,
            productionCost = cost,
            episodeAvgTime = form.AverageDurationMinutes,
            productionOrg = org,
            revolutionHistorySpecialTheme = false,
            actorList = Array.Empty<object>(),
            directorInfoList = new[] { directorInfo },
            screenwriterInfoList = new[] { writerInfo },
            producerInfo = new { name = producer.Name, gender = producer.Gender },
            displayInfoList = new[]
            {
                new
                {
                    displayPlatform = form.BroadcastPlatform, displayChannel = form.BroadcastChannel,
                    displayDate = KuaishouSeriesDraft.ChinaMidnightUnixMilliseconds(broadcastDate),
                },
            },
        }, covers);
    }

    internal static string ResolveProductionOrganization(KuaishouPersonalConfig config,
        KuaishouPersonalFormResolver.Resolved form, bool enterprise)
    {
        if (enterprise)
            return string.IsNullOrWhiteSpace(config.ProductionOrganization)
                ? config.CommitmentRecipientCompanyName.Trim() : config.ProductionOrganization.Trim();

        if (string.IsNullOrWhiteSpace(config.KuaishouNickname) ||
            string.IsNullOrWhiteSpace(config.AdvertiserId) && string.IsNullOrWhiteSpace(config.KuaishouId))
            throw new InvalidOperationException("请核对个人版快手昵称，再登录或导入 Cookie 以绑定账号。");
        return form.ProductionOrg;
    }

    internal static (string Name, string Gender) ResolveProducer(string workflow, KuaishouPersonalConfig config, bool enterprise = true)
    {
        if (enterprise)
        {
            var (name, gender) = KuaishouPersonalFormResolver.ResolveEnterpriseProducer(workflow, config);
            if (name.Length == 0)
                throw new InvalidOperationException("请在企业版「发布配置 → 播出与人员」填写制片人姓名和性别，或在项目「短剧信息.txt」填写制片人资料。");
            return (name, MapGender(gender, "制片人"));
        }

        var form = KuaishouPersonalFormResolver.Resolve(config);
        if (form.CreditName.Length == 0)
            throw new InvalidOperationException("请在个人版「发布配置 → 播出与人员」填写制片人姓名。");
        return (form.CreditName, MapGender(form.Gender, "制片人"));
    }

    internal static string MapProductionForm(string productionForm) => productionForm switch
    {
        "横屏" => "horizontal",
        "竖屏" => "vertical",
        _ => throw new InvalidOperationException($"无法识别快手制片形式“{productionForm}”。"),
    };

    internal static string MapGender(string? gender, string label) => gender?.Trim().ToLowerInvariant() switch
    {
        "男" or "male" => "male",
        "女" or "female" => "female",
        _ => throw new InvalidOperationException($"请为{label}填写有效的性别（男或女）。"),
    };

    private static List<string> Fingerprints(IReadOnlyList<string> paths) => paths.Select(path =>
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length <= 0 || file.Length > 1_500_000_000)
            throw new InvalidOperationException($"视频文件为空、不存在或超过 1.5 GB：{file.Name}。");
        return $"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
    }).ToList();

    internal static long ParseId(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new InvalidOperationException("项目缺少有效的新版短剧 ID。");

    private static KuaishouNativeEpisode[] BuildResumeLayout(
        IReadOnlyList<KuaishouNativeEpisode> episodes, KuaishouNativeDraftState native, int expected)
    {
        var byNumber = new Dictionary<int, KuaishouNativeEpisode>();
        var ids = new HashSet<long>();
        foreach (var row in episodes)
        {
            if (row.Number < 1 || row.Number > expected)
                throw new InvalidOperationException($"快手草稿返回集号 {row.Number}，超出本地 1–{expected} 集范围。");
            if (!byNumber.TryAdd(row.Number, row))
                throw new InvalidOperationException($"快手草稿的第 {row.Number} 集重复，已暂停续传。");
            if (!ids.Add(row.Id))
                throw new InvalidOperationException($"快手草稿的第 {row.Number} 集与其他分集共用分集 ID，已暂停续传。");
            if (native.Replacement is { } replacement)
            {
                if (replacement.Episodes.Count == 0)
                {
                    if (!replacement.EpisodeWriteStarted || row.ResourceId <= 0 ||
                        native.FinishedResources.GetValueOrDefault(row.Number) != row.ResourceId)
                        throw new InvalidOperationException($"原空草稿第 {row.Number} 集出现未绑定的视频，已暂停替换。");
                }
                else
                {
                    if (!replacement.Episodes.TryGetValue(row.Number, out var original) || original.Id != row.Id)
                        throw new InvalidOperationException($"第 {row.Number} 集的分集 ID 已改变，已暂停替换。");
                    if (row.ResourceId == original.ResourceId)
                    {
                        byNumber[row.Number] = row with
                        { Title = $"{native.Title} 第{row.Number}集", CoverKey = native.EpisodeCoverKey, ResourceId = 0 };
                        continue;
                    }
                    if (row.ResourceId == 0)
                        throw new InvalidOperationException($"第 {row.Number} 集的视频绑定已改变，已暂停替换。");
                }
                byNumber[row.Number] = row with
                {
                    Title = $"{native.Title} 第{row.Number}集",
                    CoverKey = native.EpisodeCoverKey,
                };
            }
            if (row.ResourceId == 0 || native.FinishedResources.GetValueOrDefault(row.Number) == row.ResourceId)
                continue;
            if (!native.PendingUploads.TryGetValue(row.Number, out var pending) ||
                !pending.TransferCompleted || pending.ResourceId != row.ResourceId)
                throw new InvalidOperationException($"第 {row.Number} 集线上视频与本地上传记录不符，已暂停补传。");

            byNumber[row.Number] = byNumber[row.Number] with { ResourceId = 0 };
        }

        if (native.Replacement is { Episodes.Count: > 0 })
            CheckLayout(episodes, expected);

        return Enumerable.Range(1, expected).Select(number => byNumber.TryGetValue(number, out var row)
            ? row
            : new KuaishouNativeEpisode(number, 0, $"{native.Title} 第{number}集", native.EpisodeCoverKey, 0, false)).ToArray();
    }

    private static string DescribeEpisodes(int[] numbers) =>
        numbers.Length == 0 ? "0 集" : $"{numbers.Length} 集（集号 {string.Join("、", numbers)}）";

    internal static async Task<IReadOnlyList<KuaishouNativeEpisode>> SaveAndConfirmEpisodesAsync(
        KuaishouNativeDraftClient client, long id, IReadOnlyList<KuaishouNativeEpisode> layout, bool update,
        IProgress<string>? progress, CancellationToken ct, bool verifyTitles = false)
    {
        try
        {
            await client.SaveEpisodesAsync(id, layout, update, ct);
        }
        catch (InvalidOperationException saveError) when (!ct.IsCancellationRequested && saveError is not KuaishouDailyUploadLimitException)
        {
            // A failed response can still leave some or all rows saved. Read back before any retry.
            IReadOnlyList<KuaishouNativeEpisode> current;
            try
            {
                current = await client.ReadEpisodesAsync(id, ct);
            }
            catch (InvalidOperationException readError) when (!ct.IsCancellationRequested && readError is not KuaishouDailyUploadLimitException)
            {
                throw new InvalidOperationException($"{saveError.Message}。回读分集也失败，下次执行将先核对草稿。",
                    new AggregateException(saveError, readError));
            }

            if (!MatchesSavedLayout(current, layout, verifyTitles))
            {
                progress?.Report($"新版漫剧草稿 {id}：保存报错后读到 {current.Count}/{layout.Count} 条线上分集，下次执行将先核对草稿。");
                throw;
            }
            progress?.Report($"新版漫剧草稿 {id}：保存接口报错，回读已确认完整的 {layout.Count} 集。");
            return current;
        }

        var saved = await client.ReadEpisodesAsync(id, ct);
        if (!MatchesSavedLayout(saved, layout, verifyTitles))
            throw new InvalidOperationException($"快手未确认完整分集已写入草稿（线上 {saved.Count}/{layout.Count} 集，或分集绑定不一致），可重新执行对账。");
        return saved;
    }

    private static bool MatchesSavedLayout(IReadOnlyList<KuaishouNativeEpisode> saved, IReadOnlyList<KuaishouNativeEpisode> expected,
        bool verifyTitles = false) =>
        saved.Count == expected.Count && saved.Select(row => row.Id).Distinct().Count() == expected.Count &&
        saved.Zip(expected).All(pair => pair.First.Number == pair.Second.Number &&
            (pair.Second.Id == 0 || pair.First.Id == pair.Second.Id) &&
            pair.First.ResourceId == pair.Second.ResourceId && pair.First.CoverKey == pair.Second.CoverKey &&
            (!verifyTitles || pair.First.Title == pair.Second.Title));

    internal static void CheckLayout(IReadOnlyList<KuaishouNativeEpisode> episodes, int expected)
    {
        if (episodes.Count != expected || !episodes.Select(row => row.Number).SequenceEqual(Enumerable.Range(1, expected)) ||
            episodes.Select(row => row.Id).Distinct().Count() != expected)
            throw new InvalidOperationException($"快手草稿的分集顺序或数量与本地 {expected} 集不一致。");
    }

    private static async Task WaitForPreviewsAsync(KuaishouNativeDraftClient client, long id, IReadOnlyList<KuaishouNativeEpisode> rows, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (rows.All(row => row.HasPreview))
                return;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            var current = await client.ReadEpisodesAsync(id, ct);
            CheckLayout(current, rows.Count);
            if (!current.Select(row => row.ResourceId).SequenceEqual(rows.Select(row => row.ResourceId)))
                throw new InvalidOperationException("平台草稿分集已被修改，请重新检查草稿。");
            rows = current;
        }
        throw new InvalidOperationException("平台分集仍在处理中。可稍后重新执行，已保存的分集会跳过。");
    }
}
