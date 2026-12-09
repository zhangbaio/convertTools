using Microsoft.Playwright;
using TikTokPublisher.Core.Abstractions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Services.TikTok;

namespace TikTokPublisher.Ui.Services;

/// <summary>
/// 内置 WebView2 剧集上传自动化：在可见的内置浏览器中导航，经 CDP 驱动 <see cref="TikTokBrowserActions"/> 填表上传。
/// </summary>
public sealed class EmbeddedBrowserPublishAutomation : IPublishAutomation, IAsyncDisposable
{
    public Func<TikTokAccountProfile, Task>? PersistAccount { get; set; }

    public Task<PublishResult> PublishAsync(
        TikTokAccountProfile account,
        PublishItem item,
        IEmbeddedBrowser browser,
        FinalAction finalAction,
        Action<string>? log,
        CancellationToken ct) =>
        PublishCoreAsync(account, item, browser, finalAction, log, uploadFilesPreflighted: false, ct);

    // QueueWorkerRunner always completes the upload-file preflight before invoking the UI host.
    // Keep this entry point internal so direct/scheduled callers cannot accidentally bypass it.
    internal Task<PublishResult> PublishPreflightedAsync(
        TikTokAccountProfile account,
        PublishItem item,
        IEmbeddedBrowser browser,
        FinalAction finalAction,
        Action<string>? log,
        CancellationToken ct,
        ClientSettings? settings) =>
        PublishCoreAsync(account, item, browser, finalAction, log, uploadFilesPreflighted: true, ct, settings);

    private async Task<PublishResult> PublishCoreAsync(
        TikTokAccountProfile account,
        PublishItem item,
        IEmbeddedBrowser browser,
        FinalAction finalAction,
        Action<string>? log,
        bool uploadFilesPreflighted,
        CancellationToken ct,
        ClientSettings? settings = null)
    {
        void L(string m) => log?.Invoke(m);

        var consistency = TikTokUploadEpisodeConsistencyService.ValidateBeforeUpload(item);
        if (!consistency.Ok)
            return PublishResult.FailAndSkipManualIntervention(consistency.Message);

        settings ??= ClientSettingsStore.Load();
        if (!uploadFilesPreflighted)
        {
            var preflight = await TikTokUploadFilePreflightService
                .ValidateAsync(item, L, ct)
                .ConfigureAwait(false);
            if (!preflight.Ok)
                return PublishResult.FailAndSkipManualIntervention(preflight.Message);
        }

        if (!File.Exists(item.VideoPath))
            return PublishResult.Fail($"视频不存在：{item.VideoPath}");

        var contractError = await TikTokLicenseContractAutofill
            .EnsureAsync(account, L, PersistAccount, ct)
            .ConfigureAwait(false);
        if (contractError.Status is not (
            TikTokLicenseContractLookupStatus.AlreadyConfigured
            or TikTokLicenseContractLookupStatus.Single))
        {
            return PublishResult.FailAndSkipManualIntervention(contractError.Message);
        }

        try
        {
            TikTokUploadPrerequisiteService.EnsureUploadPrerequisites(account, L);
        }
        catch (InvalidOperationException ex)
        {
            if (ex.Message.Contains("请先配置合同", StringComparison.Ordinal))
                return PublishResult.FailAndSkipManualIntervention(ex.Message);
            return PublishResult.Fail(ex.Message);
        }

        var targetUrl = TikTokApiSites.SeriesDraftUrl(account.TiktokApiSite);

        string workflowDir;
        TikTokPublishOptions options;
        try
        {
            // Queue uploads already validate or prepare proof material before acquiring a browser
            // slot. Do not run the generator again after that preflight. Direct/scheduled publish
            // entry points still keep the guard so they cannot bypass proof preparation.
            if (!uploadFilesPreflighted)
            {
                await TikTokProofMaterialService
                    .EnsureCurrentForUploadAsync(item, account, L, ct)
                    .ConfigureAwait(false);
            }
            workflowDir = TikTokUploadStateStore.ResolveWorkflowProjectDir(item.ProjectDir);
            options = TikTokPublishOptionsBuilder.FromAccount(
                account,
                workflowDir,
                L,
                item.EnabledQueueSteps);
            await TikTokNewTitleLanguageService.ApplyAsync(
                options,
                account,
                item.ProjectDir,
                item.Title,
                L,
                ct,
                originalTitle: item.OriginalTitle).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return PublishResult.FailAndSkipManualIntervention(ex.Message);
        }
        var projectPayload = TikTokProjectPayloadFactory.BuildFromPublishItem(item);
        var payload = TikTokPublishPayload.FromPublishItem(item);
        var recommendation = await TikTokPublishRecommendationService.BuildRecommendationAsync(
            projectPayload,
            settings,
            options,
            L,
            ct).ConfigureAwait(false);
        L($"TikTok 发布参数：标题={payload.Title}，总集数={payload.EpisodeCount}，" +
          $"目标观众={TikTokPublishRecommendationService.TargetAudienceDisplayText(recommendation.TargetAudience)}，" +
          $"题材={string.Join("、", recommendation.Genres)}");
        var coverPath = ResolveCoverPath(item, L);
        var hasWorkflow = !string.IsNullOrWhiteSpace(workflowDir);
        var uploadStepStartedRecorded = false;
        IPlaywright? pw = null;
        IBrowser? chromium = null;
        IPage? activePage = null;
        TikTokUploadBrowserPool.PageLease? sharedPage = null;
        CancellationTokenSource? accountStopCts = null;
        var outerCt = ct;
        CancellationTokenSource? dailyLimitCts = null;
        Task? dailyLimitWatcher = null;
        string? dailyLimitHit = null;
        var submissionStarted = false;

        void RecordUploadStepStarted()
        {
            if (!hasWorkflow || uploadStepStartedRecorded)
                return;
            TikTokUploadStateStore.MarkUploadStepStarted(workflowDir, payload.Title);
            uploadStepStartedRecorded = true;
        }

        async Task<string?> CaptureFailureSnapshotAsync(string failureText, bool recordPageDraft = true)
        {
            if (!hasWorkflow || activePage is null)
                return null;

            if (recordPageDraft && TikTokUploadStateStore.TryRecordPlatformSeriesFromUrl(
                    workflowDir,
                    activePage.Url,
                    payload.Title,
                    "failure_page_url"))
            {
                L($"TikTok 已记录当前草稿详情地址：{activePage.Url}");
            }

            var snapshot = await TikTokUploadFailureSnapshotService
                .CaptureAsync(activePage, workflowDir, failureText, payload.Title, account.DisplayName, L)
                .ConfigureAwait(false);
            return snapshot?.DirectoryPath;
        }

        async Task<PublishResult> HandleDailyLimitAsync(string message, string? seriesId = null)
        {
            item.NotifyPlatformDailyLimit?.Invoke();
            if (hasWorkflow && seriesId is not null)
                TikTokUploadStateStore.TryRecordPlatformSeriesFromUrl(workflowDir,
                    TikTokApiSites.SeriesDraftUrl(options.ApiSite, seriesId), payload.Title, "submit_limit_response");
            var snapshotDir = await CaptureFailureSnapshotAsync(message, recordPageDraft: seriesId is null).ConfigureAwait(false);
            if (hasWorkflow)
                TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, message, payload.Title, snapshotDir);
            var hasDraft = seriesId is not null ||
                           !string.IsNullOrWhiteSpace(ResolveSubmitRecoveryDraftUrl(activePage?.Url, workflowDir));
            return PublishResult.PlatformDailyLimit(message, uploadConfirmationPending: submissionStarted || hasDraft);
        }

        if (options.UseApiUpload)
        {
            L("上传方式：接口上传，不打开浏览器。");
            if (!item.RequiresPlatformReview)
                RecordUploadStepStarted();
            try
            {
                var apiResult = await TikTokApiUploadService.PublishWithSavedLoginAsync(
                        EmbeddedBrowserLoginHelper.ResolveAuthPath(account),
                        item,
                        payload,
                        options,
                        recommendation,
                        coverPath,
                        hasWorkflow ? workflowDir : null,
                        finalAction,
                        L,
                        ct,
                        account.Id)
                    .ConfigureAwait(false);
                if (hasWorkflow)
                {
                    if (apiResult.Ok)
                        TikTokUploadStateStore.MarkUploadStepCompleted(workflowDir, payload.Title);
                    else if (apiResult.StopQueue && apiResult.UploadConfirmationPending)
                        TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, apiResult.Message, payload.Title);
                }
                return apiResult;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TikTokApiUploadService.SeriesCreationQuotaBlockedException)
            {
                return PublishResult.BlockedByCreationQuota();
            }
            catch (TikTokDailyLimitException ex)
            {
                item.NotifyPlatformDailyLimit?.Invoke();
                if (hasWorkflow)
                    TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, ex.Message, payload.Title);
                return PublishResult.PlatformDailyLimit(ex.Message);
            }
            catch (Exception ex) when (ex is TikTokApiUploadService.SeriesCreationReviewException or
                                        TikTokApiUploadService.PreviousUploadReviewException)
            {
                if (hasWorkflow)
                    TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, ex.Message,
                        ex is TikTokApiUploadService.PreviousUploadReviewException ? null : payload.Title);
                return PublishResult.AwaitingUploadConfirmation(ex.Message);
            }
            catch (TikTokPlatformTemporaryException ex)
            {
                if (hasWorkflow)
                    TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, ex.Message, payload.Title);
                return PublishResult.Fail(ex.Message);
            }
            catch (Exception ex)
            {
                var failureText = $"{ex.GetType().Name}: {TikTokApiUploadService.DescribeTransportFailure(ex)}";
                if (hasWorkflow)
                    TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, failureText, payload.Title);
                return PublishResult.Fail(failureText);
            }
        }

        var useLaunch = string.Equals(
            (account.TiktokUploadBrowserMode ?? "").Trim(), "playwright", StringComparison.OrdinalIgnoreCase);
        // 上传和失败处理始终遵守账号设置，不自动切换为可见浏览器。
        var launchHeadless = account.TiktokPlaywrightUploadHeadless;
        if (useLaunch && launchHeadless && finalAction == FinalAction.Publish)
        {
            L("当前使用外部浏览器无头模式提交。提交后会校验原创管理状态，并保留无头设置，不自动打开可见浏览器。");
        }

        try
        {
            IPage page;
            if (useLaunch)
            {
                sharedPage = await TikTokUploadBrowserPool.Shared
                    .RentAsync(account, targetUrl, launchHeadless, L, outerCt)
                    .ConfigureAwait(false);
                page = sharedPage.Page;
                accountStopCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt, sharedPage.Stopped);
                ct = accountStopCts.Token;
            }
            else
            {
                (pw, chromium, page) = await EmbeddedBrowserAutomationBridge
                    .ConnectPageAsync(browser, targetUrl, L, ct)
                    .ConfigureAwait(false);
            }
            activePage = page;
            ct.ThrowIfCancellationRequested();

            // 清理上一轮失败遗留的「是否离开网站」弹窗/半填表单，确保从干净页面开始。
            await TikTokBrowserActions.ResetLeftoverPageStateAsync(page, L, ct).ConfigureAwait(false);

            if (IsLoginPage(page.Url) && !useLaunch)
            {
                var authPath = EmbeddedBrowserLoginHelper.ResolveAuthPath(account);
                if (await EmbeddedStorageStateImporter.TryImportAsync(page.Context, page, authPath, L, ct)
                    .ConfigureAwait(false))
                {
                    await page.GotoAsync(targetUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = 90000,
                    }).ConfigureAwait(false);
                    try { await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 15000 }).ConfigureAwait(false); }
                    catch { /* SPA */ }
                }
            }

            if (IsLoginPage(page.Url))
            {
                var loginMessage = useLaunch
                    ? "外部浏览器登录态失效，请在「浏览器」页用内置浏览器重新登录以刷新授权文件"
                    : "账号未登录（请先在内置浏览器完成 TikTok 登录）";
                if (!useLaunch)
                    return PublishResult.Fail(loginMessage);
                sharedPage?.StopAccount(loginMessage);
                return PublishResult.FailAndStopQueue(loginMessage);
            }

            L(options.UseBatchUpload
                ? "上传方式：网页上传，正片分批。"
                : "上传方式：网页上传，正片一次传完。");

            // 注意：此处不检测单日上限。刚连接时页面可能停留在上一个项目的残留页
            // （含旧的“已达上限”提示），会误判停队列。上限检测仅在导航到新建/编辑页后进行。

            var review = item.RequiresPlatformReview
                ? await TikTokApiUploadService.ReviewPreviousUploadAsync(page, payload.Title, workflowDir, L, ct)
                    .ConfigureAwait(false)
                : null;
            if (review?.Submitted == true)
            {
                if (hasWorkflow)
                    TikTokUploadStateStore.MarkUploadStepCompleted(workflowDir, payload.Title);
                return PublishResult.ConfirmedAlreadySubmitted();
            }

            var verifiedDraftUrl = review?.DraftId is { } draftId
                ? TikTokApiSites.SeriesDraftUrl(options.ApiSite, draftId)
                : null;
            var enteredEditFlow = false;
            if (!string.IsNullOrWhiteSpace(item.ReplaceDraftTarget))
            {
                L($"已选择新剧替换草稿，目标：{item.ReplaceDraftTarget.Trim()}");
                await TikTokEditFlowService.ReplaceExistingDraftAsync(
                    page,
                    verifiedDraftUrl ?? item.ReplaceDraftTarget,
                    payload,
                    options,
                    recommendation,
                    coverPath,
                    L,
                    ct).ConfigureAwait(false);
                enteredEditFlow = true;
            }
            else if (verifiedDraftUrl is not null)
            {
                if (hasWorkflow)
                    TikTokUploadStateStore.TryRecordPlatformSeriesFromUrl(workflowDir, verifiedDraftUrl, payload.Title, "edit_page_url");
                await TikTokEditFlowService.OpenEditPublishFlowAsync(
                    page, verifiedDraftUrl, payload, options, recommendation, coverPath, L, ct)
                    .ConfigureAwait(false);
                enteredEditFlow = true;
            }
            else if (item.ForceEditUpload && hasWorkflow)
            {
                L("已选择编辑剧集模式，查找平台上的同名剧集…");
                var editEntry = await TikTokEditFlowService.TryEnterExistingDraftFlowAsync(
                    page,
                    workflowDir,
                    payload,
                    options,
                    recommendation,
                    coverPath,
                    L,
                    ct,
                    allowPlatformSearch: true,
                    allowCreateFallback: false)
                    .ConfigureAwait(false);
                if (editEntry.AlreadyUploaded)
                {
                    TikTokUploadStateStore.MarkUploadStepCompleted(workflowDir, payload.Title);
                    L(editEntry.Message);
                    return PublishResult.Success(editEntry.Message);
                }

                enteredEditFlow = editEntry.Entered;
                if (!enteredEditFlow)
                    return PublishResult.Fail("未找到可编辑草稿，编辑剧集模式不会新建上传；如需新建请使用执行勾选队列");
            }
            else if (hasWorkflow && review is null)
            {
                var editEntry = await TikTokEditFlowService.TryEnterExistingDraftFlowAsync(
                    page,
                    workflowDir,
                    payload,
                    options,
                    recommendation,
                    coverPath,
                    L,
                    ct,
                    allowPlatformSearch: TikTokUploadStateStore.ShouldSearchPlatformForExistingDraft(workflowDir),
                    allowCreateFallback: true)
                    .ConfigureAwait(false);
                if (editEntry.AlreadyUploaded)
                {
                    TikTokUploadStateStore.MarkUploadStepCompleted(workflowDir, payload.Title);
                    L(editEntry.Message);
                    return PublishResult.Success(editEntry.Message);
                }

                enteredEditFlow = editEntry.Entered;
            }

            if (!enteredEditFlow)
            {
                if (item.IsSeriesCreationQuotaFull?.Invoke() == true)
                    return PublishResult.BlockedByCreationQuota();

                await NavigateToCreateDraftPageAsync(page, targetUrl, L, ct).ConfigureAwait(false);
                ThrowIfLoginRedirect(page, sharedPage);

                // The platform shows this limit as a short-lived toast immediately after the
                // local-upload action. Point-in-time checks can miss it while Playwright/CDP is
                // selecting files, so watch continuously after this run has entered a fresh
                // create page. Starting here (rather than on the leftover page) avoids treating
                // a previous project's stale toast as a limit hit for the current queue item.
                dailyLimitCts = accountStopCts is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(outerCt)
                    : CancellationTokenSource.CreateLinkedTokenSource(accountStopCts.Token);
                ct = dailyLimitCts.Token;
                dailyLimitWatcher = WatchDailyEpisodeLimitAsync(page, dailyLimitCts, text =>
                {
                    dailyLimitHit = text;
                    item.NotifyPlatformDailyLimit?.Invoke();
                    L($"检测到 TikTok 创建剧集上限提示：{text}");
                });
                RecordUploadStepStarted();

                await TikTokBrowserActions.FillCreateInitialFieldsAsync(page, payload, options, L, ct)
                    .ConfigureAwait(false);
                ThrowIfLoginRedirect(page, sharedPage);

                if (hasWorkflow)
                {
                    enteredEditFlow = await TikTokEditFlowService.MaybeRouteDuplicateToEditFlowAsync(
                            page, workflowDir, payload, options, recommendation, coverPath, L, ct)
                        .ConfigureAwait(false);
                    ThrowIfLoginRedirect(page, sharedPage);
                }

                if (!enteredEditFlow)
                {
                    await TikTokBrowserActions.UploadCoverAsync(page, coverPath, L, ct).ConfigureAwait(false);
                    ThrowIfLoginRedirect(page, sharedPage);

                    if (hasWorkflow)
                    {
                        enteredEditFlow = await TikTokEditFlowService.MaybeRouteDuplicateToEditFlowAsync(
                                page, workflowDir, payload, options, recommendation, coverPath, L, ct)
                            .ConfigureAwait(false);
                        ThrowIfLoginRedirect(page, sharedPage);
                    }
                }

                if (!enteredEditFlow)
                {
                    await TikTokBrowserActions.FillCreateRemainingFieldsAsync(
                            page, payload, options, recommendation, coverPath, coverAlreadyUploaded: true, L, ct)
                        .ConfigureAwait(false);
                }
            }

            if (hasWorkflow && TikTokUploadStateStore.TryRecordPlatformSeriesFromUrl(
                    workflowDir,
                    page.Url,
                    payload.Title,
                    enteredEditFlow ? "edit_page_url" : "create_page_url"))
            {
                L($"TikTok 已记录当前草稿详情地址：{page.Url}");
            }

            var dailyLimit = enteredEditFlow
                ? null
                : await TikTokBrowserActions.DetectDailyEpisodeLimitAsync(page).ConfigureAwait(false);
            if (dailyLimit is not null)
                return await HandleDailyLimitAsync($"TikTok 单日创建剧集上限：{dailyLimit}").ConfigureAwait(false);

            if (hasWorkflow)
                RecordUploadStepStarted();

            async Task EnsureApiSeriesReadyToSubmitAsync()
            {
                await PublisherShared.Licensing.LicenseQueueAccess.WaitBeforeUploadAsync(L, ct).ConfigureAwait(false);
                if (!options.UseApiUpload)
                    return;

                var uploadPaths = payload.UploadVideoPaths.Count > 0
                    ? payload.UploadVideoPaths
                    : payload.VideoPaths;
                await TikTokApiUploadService.EnsureReadyToSubmitAsync(page, uploadPaths, L, ct)
                    .ConfigureAwait(false);
            }

            PublishResult result;
            if (finalAction == FinalAction.Publish)
            {
                var submitTitles = TikTokBrowserActions.PayloadTitleCandidates(payload);
                var reopenDraftUrl = "";
                try
                {
                    await EnsureApiSeriesReadyToSubmitAsync().ConfigureAwait(false);
                    submissionStarted = true;
                    await TikTokBrowserActions.SubmitAsync(
                            page,
                            L,
                            ct,
                            submitTitles,
                            resubmitInPlaceOnDraft: false)
                        .ConfigureAwait(false);
                }
                catch (TikTokSubmitStillDraftException stillDraft)
                {
                    L($"提交后平台仍是草稿，按草稿编辑流程重新填写并补交一次：{stillDraft.DraftDetailUrl}");
                    await TikTokEditFlowService.OpenEditPublishFlowAsync(
                            page,
                            stillDraft.DraftDetailUrl,
                            payload,
                            options,
                            recommendation,
                            coverPath,
                            L,
                            ct)
                        .ConfigureAwait(false);
                    ThrowIfLoginRedirect(page, sharedPage);
                    await EnsureApiSeriesReadyToSubmitAsync().ConfigureAwait(false);
                    await TikTokBrowserActions.SubmitAsync(
                            page,
                            L,
                            ct,
                            submitTitles,
                            resubmitInPlaceOnDraft: false)
                        .ConfigureAwait(false);
                }
                // 页面上有一集一直没处理完或已经丢失时，提交按钮会一直不可用。
                // 重新打开已保存的草稿，编辑流程会按真实集号补传缺的集，再提交一次。
                catch (TikTokSubmitButtonDisabledException disabled) when (
                    !string.IsNullOrWhiteSpace(reopenDraftUrl = ResolveSubmitRecoveryDraftUrl(page.Url, hasWorkflow ? workflowDir : "")))
                {
                    L($"{disabled.Message} 重新打开草稿核对正片并补传后再提交一次：{reopenDraftUrl}");
                    await TikTokEditFlowService.OpenEditPublishFlowAsync(
                            page,
                            reopenDraftUrl,
                            payload,
                            options,
                            recommendation,
                            coverPath,
                            L,
                            ct)
                        .ConfigureAwait(false);
                    ThrowIfLoginRedirect(page, sharedPage);
                    await EnsureApiSeriesReadyToSubmitAsync().ConfigureAwait(false);
                    await TikTokBrowserActions.SubmitAsync(
                            page,
                            L,
                            ct,
                            submitTitles,
                            resubmitInPlaceOnDraft: false)
                        .ConfigureAwait(false);
                }
                result = PublishResult.Success("已提交 TikTok 表单");
            }
            else if (finalAction == FinalAction.Draft)
            {
                submissionStarted = true;
                await TikTokBrowserActions.SaveAsync(page, L, ct).ConfigureAwait(false);
                result = PublishResult.Success("已保存 TikTok 草稿");
            }
            else
            {
                L("表单已填写完成（未点保存/提交）");
                result = PublishResult.Success("已填表（只填不发）");
            }

            if (hasWorkflow)
                TikTokUploadStateStore.MarkUploadStepCompleted(workflowDir, payload.Title);
            return result;
        }
        catch (OperationCanceledException) when (sharedPage?.StopReason is { Length: > 0 } stopReason && !outerCt.IsCancellationRequested)
        {
            var snapshotDir = await CaptureFailureSnapshotAsync(stopReason).ConfigureAwait(false);
            if (hasWorkflow)
                TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, stopReason, payload.Title, snapshotDir);
            return PublishResult.FailAndStopQueue(stopReason);
        }
        catch (Exception ex) when (ex is not TikTokDailyLimitException && dailyLimitHit is not null && !outerCt.IsCancellationRequested)
        {
            return await HandleDailyLimitAsync($"TikTok 单日创建剧集上限：{dailyLimitHit}").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TikTokDailyLimitException ex)
        {
            return await HandleDailyLimitAsync(ex.Message, ex.SeriesId).ConfigureAwait(false);
        }
        catch (TikTokPlatformTemporaryException ex)
        {
            var message = ex.Message;
            L($"检测到 TikTok 平台临时提交异常：{ex.PlatformText}。当前项目未提交成功，请稍后重试。");
            var snapshotDir = await CaptureFailureSnapshotAsync(message).ConfigureAwait(false);
            if (hasWorkflow)
                TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, message, payload.Title, snapshotDir);
            return submissionStarted
                ? PublishResult.AwaitingUploadConfirmation(message)
                : PublishResult.Fail(message);
        }
        catch (TikTokApiUploadService.PreviousUploadReviewException ex)
        {
            return PublishResult.AwaitingUploadConfirmation(ex.Message);
        }
        catch (PublisherShared.Licensing.LicenseServiceException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (sharedPage?.StopReason is { Length: > 0 } accountStopReason)
            {
                var accountSnapshotDir = await CaptureFailureSnapshotAsync(accountStopReason).ConfigureAwait(false);
                if (hasWorkflow)
                    TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, accountStopReason, payload.Title, accountSnapshotDir);
                return PublishResult.FailAndStopQueue(accountStopReason);
            }

            var failureText = $"{ex.GetType().Name}: {TikTokApiUploadService.DescribeTransportFailure(ex)}";
            if (IsTikTokCrashFailure(failureText) ||
                (activePage is not null && await TikTokBrowserActions.LooksLikeTikTokCrashPageAsync(activePage).ConfigureAwait(false)))
            {
                var message = $"内置浏览器页面崩溃，已自动跳过当前项目：{failureText}";
                L(message);
                var snapshotDir = await CaptureFailureSnapshotAsync(message).ConfigureAwait(false);
                if (hasWorkflow)
                    TikTokUploadStateStore.MarkUploadStepFailed(workflowDir, message, payload.Title, snapshotDir);
                return submissionStarted
                    ? PublishResult.AwaitingUploadConfirmation(message)
                    : PublishResult.FailAndSkipManualIntervention(message);
            }

            var failureSnapshotDir = await CaptureFailureSnapshotAsync(failureText).ConfigureAwait(false);
            if (hasWorkflow)
                TikTokUploadStateStore.MarkUploadStepFailed(
                    workflowDir, failureText, payload.Title, failureSnapshotDir);
            return submissionStarted
                ? PublishResult.AwaitingUploadConfirmation(failureText)
                : PublishResult.Fail(failureText);
        }
        finally
        {
            try { dailyLimitCts?.Cancel(); } catch { /* watcher is already stopping */ }
            if (dailyLimitWatcher is not null)
            {
                try { await dailyLimitWatcher.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* normal watcher shutdown */ }
                catch (ObjectDisposedException) { /* linked CTS already released */ }
            }
            dailyLimitCts?.Dispose();
            accountStopCts?.Dispose();
            if (sharedPage is not null)
            {
                try { await sharedPage.DisposeAsync().ConfigureAwait(false); }
                catch { /* 浏览器已经关闭 */ }
            }
            else
            {
                try { await (chromium?.DisposeAsync() ?? ValueTask.CompletedTask).ConfigureAwait(false); }
                catch { /* disconnect CDP only */ }
                pw?.Dispose();
            }
        }
    }

    /// <summary>
    /// Continuously observes the visible TikTok toast/dialog containers while the current create
    /// flow is active. The limit toast can disappear before a file chooser/CDP upload call returns.
    /// </summary>
    private static async Task WatchDailyEpisodeLimitAsync(
        IPage page,
        CancellationTokenSource watcherCts,
        Action<string> onHit)
    {
        try
        {
            while (!watcherCts.IsCancellationRequested)
            {
                string? text = null;
                try
                {
                    text = await TikTokBrowserActions.DetectDailyEpisodeLimitAsync(page).ConfigureAwait(false);
                }
                catch
                {
                    // Navigation/CDP activity can make a single DOM read fail; keep observing.
                }

                if (text is not null)
                {
                    onHit(text);
                    watcherCts.Cancel();
                    return;
                }

                await Task.Delay(250, watcherCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal completion when the upload finishes or the queue is stopped.
        }
        catch (ObjectDisposedException)
        {
            // The owning publish flow has already completed.
        }
    }

    private static void ThrowIfLoginRedirect(IPage page, TikTokUploadBrowserPool.PageLease? sharedPage)
    {
        if (!IsLoginPage(page.Url))
            return;
        const string message = "账号未登录（TikTok 跳转到登录页）";
        sharedPage?.StopAccount(message);
        throw new InvalidOperationException(message);
    }

    private static bool IsTikTokCrashFailure(string? message)
    {
        var text = message ?? "";
        return TikTokBrowserActions.ContainsTikTokCrashMarker(text) ||
               text.Contains("TikTok 页面崩溃", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("TikTok 页面刷新后仍显示异常", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("页面异常", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("React 崩溃", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task NavigateToCreateDraftPageAsync(
        IPage page,
        string targetUrl,
        Action<string>? log,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        log?.Invoke("正在打开 TikTok 新建剧集页…");
        try
        {
            await page.GotoAsync(targetUrl, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 90000,
            }).ConfigureAwait(false);
        }
        catch (PlaywrightException ex) when (IsHttpResponseCodeFailure(ex.Message))
        {
            throw new InvalidOperationException(BuildAccessDeniedMessage(targetUrl), ex);
        }

        try { await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 15000 }).ConfigureAwait(false); }
        catch { /* SPA */ }
        await TikTokBrowserActions.DismissFloatingAssistantAsync(page, log).ConfigureAwait(false);
    }

    private static bool IsHttpResponseCodeFailure(string? message)
    {
        var value = message ?? "";
        return value.Contains("ERR_HTTP_RESPONSE_CODE_FAILURE", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("HTTP ERROR 403", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("403", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveSubmitRecoveryDraftUrl(string? pageUrl, string? workflowDir)
    {
        var fromPage = TikTokEditFlowService.DraftDetailUrlFromRow(pageUrl);
        if (!string.IsNullOrWhiteSpace(fromPage))
            return fromPage;
        return string.IsNullOrWhiteSpace(workflowDir)
            ? ""
            : TikTokUploadStateStore.LoadCachedEditDetailUrl(workflowDir);
    }

    private static string BuildAccessDeniedMessage(string url) =>
        $"TikTok Drama Center 拒绝访问：{url}。请先在「浏览器」页确认当前账号能打开 TikTok Drama Center；如果页面显示 403，请为该账号启用可用代理/静态 IP，或在新电脑上完成一次人工验证后再上传。";

    private static string ResolveCoverPath(PublishItem item, Action<string>? log = null)
    {
        if (!string.IsNullOrWhiteSpace(item.CoverPath) && File.Exists(item.CoverPath))
        {
            var workflow = !string.IsNullOrWhiteSpace(item.ProjectDir)
                ? TikTokUploadStateStore.ResolveWorkflowProjectDir(item.ProjectDir)
                : "";
            if (!string.IsNullOrWhiteSpace(workflow))
                return TikTokCoverService.EnsureTikTok3x4Cover(item.CoverPath, workflow, log);
            return Path.GetFullPath(item.CoverPath);
        }

        var workflowDir = !string.IsNullOrWhiteSpace(item.ProjectDir)
            ? TikTokUploadStateStore.ResolveWorkflowProjectDir(item.ProjectDir)
            : "";
        var poster = TikTokCoverService.ResolvePosterPath(workflowDir, item.ProjectDir);
        if (!string.IsNullOrWhiteSpace(poster) && !string.IsNullOrWhiteSpace(workflowDir))
            return TikTokCoverService.EnsureTikTok3x4Cover(poster, workflowDir, log);

        var stem = Path.Combine(Path.GetDirectoryName(item.VideoPath) ?? "", Path.GetFileNameWithoutExtension(item.VideoPath));
        foreach (var candidate in new[]
                 {
                     stem + ".cover.jpg",
                     stem + ".cover.png",
                     stem + ".jpg",
                     stem + ".png",
                 })
        {
            if (!File.Exists(candidate)) continue;
            if (!string.IsNullOrWhiteSpace(workflowDir))
                return TikTokCoverService.EnsureTikTok3x4Cover(candidate, workflowDir, log);
            return Path.GetFullPath(candidate);
        }

        if (!string.IsNullOrWhiteSpace(item.ProjectDir))
        {
            foreach (var name in new[] { "海报图片.png", "海报图片.jpg" })
            {
                foreach (var root in new[] { workflowDir, item.ProjectDir })
                {
                    if (string.IsNullOrWhiteSpace(root)) continue;
                    var path = Path.Combine(root, name);
                    if (!File.Exists(path)) continue;
                    var wf = string.IsNullOrWhiteSpace(workflowDir) ? root : workflowDir;
                    return TikTokCoverService.EnsureTikTok3x4Cover(path, wf, log);
                }
            }
        }

        throw new InvalidOperationException(
            "未找到封面文件。请在发布项中指定 CoverPath，或在项目目录放置 海报图片.png。");
    }

    private static bool IsLoginPage(string url)
    {
        return TikTokApiSites.IsLoginUrl(url);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
