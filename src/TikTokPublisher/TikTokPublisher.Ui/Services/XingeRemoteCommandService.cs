using TikTokPublisher.Core.Queue;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Views;

namespace TikTokPublisher.Ui.Services;

public sealed record XingeRemoteRegistrationSnapshot(
    string WorkspacePath,
    string ActiveAccountProfileId,
    string DramaSource,
    IReadOnlyList<XingeRemoteAccountSnapshot> AccountProfiles,
    IReadOnlyList<XingeTikTokProcessedFact>? ProcessedSeries = null,
    bool DispatchSyncing = false);

public sealed record XingeRemoteUploadedDrama(string SeriesId, string Title, string CompletedAt);

public sealed record XingeRemoteAccountSnapshot(
    string Id,
    string Name,
    bool AuthReady,
    bool IsCurrent,
    IReadOnlyList<XingeRemoteUploadedDrama>? UploadedToday = null,
    bool QueueRunning = false,
    string DramaMarket = "",
    string DramaSource = "",
    TikTokRetryQueueState? RetryState = null,
    XingeLocalQueueSnapshot? LocalQueue = null);

public sealed record XingeLocalRunningDrama(long AssignmentId, string SeriesId, string Title, bool UploadUnconfirmed = false);
public sealed record XingeLocalQueueSnapshot(IReadOnlyList<XingeLocalRunningDrama> Inflight, IReadOnlyList<long> StoppedAssignmentIds);

public sealed class XingeRemoteCommandService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private static readonly TimeSpan RegistrationInterval = TimeSpan.FromSeconds(30);

    private readonly object _restartPauseLock = new();
    private long _registrationRevision;

    private readonly SemaphoreSlim _registrationWake = new(0, 1);

    public void RequestAccountRosterSync()
    {
        Interlocked.Increment(ref _registrationRevision);
        if (_registrationWake.CurrentCount == 0)
        {
            try { _registrationWake.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    private readonly SemaphoreSlim _registrationGate = new(1, 1);
    private readonly object _sync = new();
    private readonly object _quotaFullLock = new();
    private Dictionary<string, (DateTimeOffset Until, int? Uploaded, int? Limit)> _quotaFullUntil = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _supportsLocalQueueSnapshots;
    public bool SupportsLocalQueueSnapshots => _supportsLocalQueueSnapshots;
    public event Action? QuotaFullAccountsChanged;
    private CancellationTokenSource? _cts;
    private Task? _worker;

    public event Action<string>? StatusChanged;

    // 这部剧的本地项目还在时，轮询到的命令直接续跑，不再弹出新派单确认。
    public Func<long, bool>? AssignmentAlreadyLocal { get; set; }
    public Func<long, bool>? AssignmentVerifiedMissing { get; set; }

    public Func<IReadOnlyList<long>>? LocalStoppedAssignmentIds { get; set; }
    internal Func<string, bool>? IsLocalDailyLimitReached { get; set; }

    public Func<TikTokRemoteCommand, CancellationToken, Task<TikTokRemoteCommand>>? PrepareConfirmedUploadAsync { get; set; }
    public Func<IDisposable>? BeginDispatchImportBatch { get; set; }
    private const int ConfirmedLookupConcurrency = 3;

    public void Restart(
        Func<TikTokRemoteCommand, Task<TikTokRemoteCommandResult>> executeAsync,
        Func<CancellationToken, Task<XingeRemoteRegistrationSnapshot>> presenceProvider,
        Func<bool, CancellationToken, Task<XingeRemoteRegistrationSnapshot>> snapshotProvider,
        Action<string>? log = null,
        Func<IReadOnlyList<XingeOpenAutoPublishAssignment>, Task>? recoverAsync = null,
        Action? onIdle = null)
    {
        Stop();

        var config = XingeRemoteConfig.FromCurrentLogin();
        if (config is null)
        {
            var state = LicenseStore.Load();
            Notify(state.IsActivated() && !state.IsExpired()
                ? "当前登录后台未启用 XINGE 监听"
                : "请先登录软件，登录 XINGE 后会自动连接");
            return;
        }

        Notify(config.NeedsProvisioning ? "XINGE 正在注册本机..." : "XINGE 正在连接...");
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _cts = cts;
            _worker = Task.Run(() => RunAsync(config, executeAsync, presenceProvider, snapshotProvider, log, recoverAsync, onIdle, cts.Token));
        }
    }

    public void ReportDailySeriesLimit(string? accountProfileId)
    {
        var accountId = accountProfileId?.Trim() ?? "";
        if (accountId.Length == 0)
            return;
        _ = Task.Run(() => ReportDailySeriesLimitAsync(accountId));
    }

    private async Task ReportDailySeriesLimitAsync(string accountId)
    {
        try
        {
            var config = XingeRemoteConfig.FromCurrentLogin();
            if (config is null || !config.HasClientCredentials)
                return;
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
            await SendAsync<XingeApiEnvelope<JsonElement>>(
                http,
                config,
                HttpMethod.Post,
                "/client-api/tiktok/auto-publish/daily-limit",
                new
                {
                    client_id = config.ClientId,
                    client_token = config.ClientToken,
                    account_profile_id = accountId,
                    detail = "TikTok 今日创建剧集已达上限",
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Notify($"通知 XINGE 停止当天分发失败：{ex.Message}");
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? worker;
        lock (_sync)
        {
            cts = _cts;
            worker = _worker;
            _cts = null;
            _worker = null;
        }

        try { cts?.Cancel(); }
        catch { }
        XingeRuntimeConnection.ClearAutomatic();
        lock (_quotaFullLock)
            _quotaFullUntil.Clear();
        _supportsLocalQueueSnapshots = false;
        QuotaFullAccountsChanged?.Invoke();
        if (cts is null)
            return;

        if (worker is null)
        {
            cts.Dispose();
            return;
        }

        _ = worker.ContinueWith(
            _ => cts.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunAsync(
        XingeRemoteConfig config,
        Func<TikTokRemoteCommand, Task<TikTokRemoteCommandResult>> executeAsync,
        Func<CancellationToken, Task<XingeRemoteRegistrationSnapshot>> presenceProvider,
        Func<bool, CancellationToken, Task<XingeRemoteRegistrationSnapshot>> snapshotProvider,
        Action<string>? log,
        Func<IReadOnlyList<XingeOpenAutoPublishAssignment>, Task>? recoverAsync,
        Action? onIdle,
        CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25) };
        var lastRegisteredAt = DateTimeOffset.MinValue;
        var registeredRevision = -1L;
        var startupReady = false;
        var sentProcessedSeries = new HashSet<XingeTikTokProcessedFact>();
        XingeRemoteDelivery? replay = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!config.IsCurrentLogin)
                    return;
                if (config.NeedsProvisioning)
                    await ProvisionForLoginAsync(config, ct).ConfigureAwait(false);

                await FlushDeletedAssignmentsAsync(http, config, log, ct).ConfigureAwait(false);
                var registrationRevision = Interlocked.Read(ref _registrationRevision);
                if ((replay is null || config.DispatchPauseDate.Length > 0) &&
                    (registrationRevision != registeredRevision || DateTimeOffset.UtcNow - lastRegisteredAt >= RegistrationInterval))
                {
                    XingeRemoteRegistrationSnapshot snapshot;
                    if (!startupReady)
                    {
                        var presence = await presenceProvider(ct).ConfigureAwait(false);
                        snapshot = await RegisterStartupAsync(presence, async token =>
                        {
                            var full = await snapshotProvider(true, token).ConfigureAwait(false);
                            if (!await SyncProcessedSeriesAsync(http, config, full.ProcessedSeries, sentProcessedSeries, log, token).ConfigureAwait(false))
                                throw new InvalidOperationException("历史同步暂未完成，稍后重试");
                            return full;
                        }, async (pending, token) =>
                        {
                            await RegisterAsync(http, config, pending, presenceProvider, token).ConfigureAwait(false);
                            Notify($"XINGE 已在线：{pending.AccountProfiles.Count} 个账号，正在同步派单数据...");
                        }, RegistrationInterval, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        snapshot = await snapshotProvider(false, ct).ConfigureAwait(false);
                        await SyncProcessedSeriesAsync(http, config, snapshot.ProcessedSeries, sentProcessedSeries, log, ct).ConfigureAwait(false);
                    }

                    ct.ThrowIfCancellationRequested();
                    var quotaFull = await RegisterAsync(http, config, snapshot, presenceProvider, ct).ConfigureAwait(false);
                    startupReady = true;
                    ct.ThrowIfCancellationRequested();
                    RememberQuotaFullAccounts(quotaFull);
                    lastRegisteredAt = DateTimeOffset.UtcNow;
                    registeredRevision = registrationRevision;
                    Notify($"XINGE 已在线：{snapshot.AccountProfiles.Count} 个账号");
                    await FlushAutoPublishProgressAsync(log, ct).ConfigureAwait(false);
                    if (recoverAsync is not null)
                    {
                        if (!config.StoppedReclaimDone)
                        {
                            var stoppedIds = LocalStoppedAssignmentIds?.Invoke();
                            config.StoppedReclaimDone = stoppedIds is not { Count: > 0 }
                                || await ResumeStoppedAsync(http, config, stoppedIds, log, ct).ConfigureAwait(false);
                        }
                        if (config.StoppedReclaimDone)
                        {
                            var open = (await ListOpenAutoPublishAsync(http, config, ct).ConfigureAwait(false))
                                .Where(item => !XingeDeletedAssignmentOutbox.TikTok.Contains(config.ConnectionScope, item.Id)).ToArray();
                            await SyncRestartPausesAsync(http, config, open, ct).ConfigureAwait(false);
                            foreach (var forced in open.Where(item => item.Step == "force_resume_pending" &&
                                         item.MessageStatus == "sent" && item.Command.ValueKind == JsonValueKind.Object))
                            {
                                await HandleCommandAsync(http, config,
                                    new XingeRemoteMessage { ID = forced.MessageId, Payload = forced.Command },
                                    executeAsync, log, ct).ConfigureAwait(false);
                            }
                            await recoverAsync(open.Where(item => item.Step is not ("resume_paused_today" or "force_resume_pending") &&
                                !IsRestartPaused(config, item.Id)).ToArray()).ConfigureAwait(false);
                        }
                    }
                }

                if (await ConsumeConfirmAsync(http, config, executeAsync, log, ct).ConfigureAwait(false))
                {
                    onIdle?.Invoke();
                    continue;
                }

                var delivery = replay ?? await PollAsync(http, config, ct).ConfigureAwait(false);
                replay = null;
                if (delivery is not null)
                {
                    if (delivery.BatchId.Length > 0 && config.Confirm.DecisionTask is { } currentDecision)
                    {
                        // A published batch gets its own confirmation, populated before the prompt opens.
                        replay = delivery;
                        config.Confirm.ExpireIfDue(DateTimeOffset.Now);
                        await Task.WhenAny(Task.Delay(config.PollInterval, ct), currentDecision).ConfigureAwait(false);
                    }
                    else
                    {
                        replay = delivery; // Keep the claimed batch available if the receipt request is interrupted.
                        replay = await OfferDeliveryAsync(http, config, delivery, executeAsync, log, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                try
                {
                    onIdle?.Invoke();
                }
                catch (Exception ex)
                {
                    log?.Invoke($"自动派单调度失败：{ex.Message}");
                }

                config.Confirm.ExpireIfDue(DateTimeOffset.Now);
                var decision = config.Confirm.DecisionTask;
                if (decision is { IsCompleted: false })
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await Task.WhenAny(_registrationWake.WaitAsync(config.PollInterval, wait.Token), decision).ConfigureAwait(false);
                    wait.Cancel();
                }
                else if (decision is null)
                {
                    await _registrationWake.WaitAsync(config.PollInterval, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || !config.IsCurrentLogin)
            {
                break;
            }
            catch (XingeRemoteAuthenticationException)
            {
                try
                {
                    await ProvisionForLoginAsync(config, ct).ConfigureAwait(false);
                    lastRegisteredAt = DateTimeOffset.MinValue;
                    startupReady = false;
                    sentProcessedSeries.Clear();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || !config.IsCurrentLogin)
                {
                    break;
                }
                catch (Exception ex)
                {
                    var text = $"XINGE 重新登录失败：{ex.Message}";
                    Notify(text);
                    log?.Invoke(text);
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                var text = $"XINGE 远程错误：{ex.Message}";
                Notify(text);
                log?.Invoke(text);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task<XingeRemoteDelivery?> OfferDeliveryAsync(
        HttpClient http,
        XingeRemoteConfig config,
        XingeRemoteDelivery delivery,
        Func<TikTokRemoteCommand, Task<TikTokRemoteCommandResult>> executeAsync,
        Action<string>? log,
        CancellationToken ct)
    {
        var items = new List<DispatchConfirmItem>();
        var deferred = new List<XingeRemoteMessage>();
        using var importBatch = delivery.BatchId.Length > 0 ? BeginDispatchImportBatch?.Invoke() : null;
        foreach (var message in delivery.Messages)
        {
            if (!TryReadConfirmItem(message, out var item, out var accountId))
            {
                await HandleCommandAsync(http, config, message, executeAsync, log, ct).ConfigureAwait(false);
                continue;
            }

            var forced = IsForcedResume(message);
            if (!forced && IsRestartPaused(config, item.AssignmentId))
                continue;
            if (IsAccountQuotaFull(accountId))
            {
                await SkipQuotaBlockedCommandAsync(http, config, message, forced, log, ct).ConfigureAwait(false);
                continue;
            }
            if (!forced && delivery.BatchId.Length == 0 && AssignmentAlreadyLocal?.Invoke(item.AssignmentId) == true)
            {
                log?.Invoke($"派单 {item.Title} 的本地项目还在，直接续跑，不再当作新派单。");
                await HandleCommandAsync(http, config, message, executeAsync, log, ct).ConfigureAwait(false);
                continue;
            }
            if (forced)
            {
                await HandleCommandAsync(http, config, message, executeAsync, log, ct).ConfigureAwait(false);
                continue;
            }
            if (config.DispatchPauseDate.Length > 0)
            {
                deferred.Add(message);
                continue;
            }

            var receipt = await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
                $"/client-api/tiktok/auto-publish/assignments/{item.AssignmentId}/progress",
                new { status = "awaiting_confirmation" }, ct).ConfigureAwait(false);
            if (!receipt.Ok || !receipt.CanStart)
            {
                log?.Invoke($"XINGE 派单 {item.AssignmentId} 的预留已失效。");
                continue;
            }
            log?.Invoke($"收到 XINGE 派单 {item.AssignmentId}，等待确认。");
            items.Add(item);
        }

        if (items.Count > 0)
        {
            config.Confirm.ExpireIfDue(DateTimeOffset.Now);
            var offer = config.Confirm.Offer(items, DateTimeOffset.Now, out var session);
            var ids = items.Select(item => item.MessageId).ToHashSet();
            foreach (var message in delivery.Messages.Where(message => ids.Contains(message.ID)))
            {
                if (offer == DispatchConfirmOffer.PendingDecision)
                    deferred.Add(message);
                else
                    config.HeldConfirmMessages[message.ID] = message;
            }

            if (offer == DispatchConfirmOffer.Opened && session is not null)
            {
                var dismissOnStop = ct.Register(() => session.Decision.TrySetResult(DispatchConfirmDecision.Dismissed));
                _ = session.Decision.Task.ContinueWith(_ => dismissOnStop.Dispose(), TaskScheduler.Default);
                XingeDispatchConfirmPrompt.Show(session);
            }
        }

        if (deferred.Count == 0)
            return null;
        if (config.DispatchPauseDate.Length > 0)
            await Task.Delay(config.PollInterval, ct).ConfigureAwait(false);
        return new XingeRemoteDelivery(delivery.BatchId, deferred);
    }

    private async Task SkipQuotaBlockedCommandAsync(
        HttpClient http, XingeRemoteConfig config, XingeRemoteMessage message, bool forced,
        Action<string>? log, CancellationToken ct)
    {
        log?.Invoke($"账号今日上传已达上限，跳过 TikTok 自动派单 {message.ID}。");
        var result = forced
            ? TikTokRemoteCommandResult.Failed("tiktok_upload_series", "账号今日上传已达上限")
            : TikTokRemoteCommandResult.Success("tiktok_upload_series", "账号今日上传已达上限，已跳过");
        await CompleteAsync(http, config, message.ID, result, ct).ConfigureAwait(false);
    }

    internal static async Task<XingeRemoteRegistrationSnapshot> RegisterStartupAsync(
        XingeRemoteRegistrationSnapshot presence,
        Func<CancellationToken, Task<XingeRemoteRegistrationSnapshot>> loadFullSnapshot,
        Func<XingeRemoteRegistrationSnapshot, CancellationToken, Task> registerPresence,
        TimeSpan heartbeatInterval,
        CancellationToken ct)
    {
        var pending = presence with
        {
            AccountProfiles = presence.AccountProfiles.Select(account => account with
            {
                UploadedToday = null,
            }).ToArray(),
            ProcessedSeries = null,
            DispatchSyncing = true,
        };
        await registerPresence(pending, ct).ConfigureAwait(false);

        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var full = loadFullSnapshot(startup.Token);
        try
        {
            while (true)
            {
                try
                {
                    return await full.WaitAsync(heartbeatInterval, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    if (full.IsCompleted)
                        return await full.ConfigureAwait(false);
                    await registerPresence(pending, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            startup.Cancel();
            await ((Task)full).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public bool IsAccountQuotaFull(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return false;
        if (IsLocalDailyLimitReached?.Invoke(accountId.Trim()) == true)
            return true;
        var now = DateTimeOffset.UtcNow;
        lock (_quotaFullLock)
        {
            return _quotaFullUntil.TryGetValue(accountId.Trim(), out var until)
                   && XingeQuotaFull.IsHeld(until.Until, now);
        }
    }

    public HashSet<string> QuotaFullAccountIds()
    {
        var now = DateTimeOffset.UtcNow;
        var full = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_quotaFullLock)
        {
            foreach (var pair in _quotaFullUntil)
            {
                if (XingeQuotaFull.IsHeld(pair.Value.Until, now))
                    full.Add(pair.Key);
            }
        }

        return full;
    }

    public string QuotaReachedText(string accountId)
    {
        lock (_quotaFullLock)
        {
            if (!_quotaFullUntil.TryGetValue(accountId, out var quota) ||
                !XingeQuotaFull.IsHeld(quota.Until, DateTimeOffset.UtcNow))
                return "";
            return quota.Uploaded is { } uploaded && quota.Limit is > 0
                ? $"已达上限 {uploaded}/{quota.Limit}"
                : "已达上限";
        }
    }

    private void RememberQuotaFullAccounts(List<XingeQuotaFullAccount>? accounts)
    {
        if (accounts is null)
            return;
        var next = new Dictionary<string, (DateTimeOffset Until, int? Uploaded, int? Limit)>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            var id = account.Id?.Trim() ?? "";
            if (id.Length == 0)
                continue;
            if (!DateTimeOffset.TryParse(account.Until, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var until))
                continue;
            next[id] = (until, account.Uploaded, account.Limit);
        }

        lock (_quotaFullLock)
        {
            var changed = _quotaFullUntil.Count != next.Count || next.Any(pair =>
                !_quotaFullUntil.TryGetValue(pair.Key, out var previous) || previous != pair.Value);
            if (!changed)
                return;
            _quotaFullUntil = next;
        }
        QuotaFullAccountsChanged?.Invoke();
    }

    private async Task<List<XingeQuotaFullAccount>?> RegisterAsync(
        HttpClient http,
        XingeRemoteConfig config,
        XingeRemoteRegistrationSnapshot snapshot,
        Func<CancellationToken, Task<XingeRemoteRegistrationSnapshot>> presenceProvider,
        CancellationToken ct)
    {
        await _registrationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var present = await presenceProvider(ct).ConfigureAwait(false);
            var captured = snapshot.AccountProfiles.ToDictionary(account => account.Id, StringComparer.Ordinal);
            var profiles = present.AccountProfiles
                .Where(account => captured.ContainsKey(account.Id))
                .Select(account => captured[account.Id] with { AuthReady = account.AuthReady })
                .ToArray();
            var version = typeof(XingeRemoteCommandService).Assembly.GetName().Version?.ToString() ?? "unknown";
            var machineId = XingeRuntimeConnection.ResolveMachineId(config.SoftwareSession);
            var body = new
            {
                client_id = config.ClientId,
                client_token = config.ClientToken,
                machine_id = machineId,
                device_name = XingeRuntimeConnection.ComputerName,
                app_version = $"TikTokPublisher/{version}",
                workspace_path = snapshot.WorkspacePath,
                active_account_profile_id = snapshot.ActiveAccountProfileId,
                drama_source = snapshot.DramaSource,
                dramabox_server_media = true,
                tiktok_client_configured_download = true,
                project_slot_capacity = ClientSettingsStore.Load().TiktokGlobalProjectConcurrency,
                xinge_managed_dispatch = true,
                tiktok_dispatch_syncing = snapshot.DispatchSyncing,
                tiktok_retry_state_supported = true,
                tiktok_account_roster_complete = profiles.Length == present.AccountProfiles.Count,
                account_profiles = profiles.Select(account =>
                {
                    var profile = new Dictionary<string, object?>
                    {
                        ["id"] = account.Id,
                        ["name"] = account.Name,
                        ["auth_ready"] = account.AuthReady,
                        ["is_current"] = account.IsCurrent,
                        ["queue_running"] = account.QueueRunning,
                        ["drama_market"] = TikTokPublisher.Core.Models.TikTokAccountProfile.NormalizeDramaMarket(account.DramaMarket),
                        ["drama_source"] = string.IsNullOrWhiteSpace(account.DramaSource) ? snapshot.DramaSource : account.DramaSource,
                    };
                    if (account.LocalQueue is { } local)
                    {
                        profile["tiktok_local_queue"] = new
                        {
                            inflight = local.Inflight.Select(item => new
                            {
                                assignment_id = item.AssignmentId,
                                series_id = item.SeriesId,
                                title = item.Title,
                                upload_unconfirmed = item.UploadUnconfirmed,
                            }),
                            stopped_assignment_ids = local.StoppedAssignmentIds,
                        };
                    }
                    if (account.RetryState is { } retryState)
                    {
                        profile["tiktok_retry_pending"] = retryState.Pending;
                        profile["tiktok_retry_running"] = retryState.Running;
                    }
                    if (account.UploadedToday is not null)
                    {
                        profile["uploaded_today"] = account.UploadedToday.Select(item => new
                        {
                            series_id = item.SeriesId,
                            title = item.Title,
                            completed_at = item.CompletedAt,
                        }).ToArray();
                    }
                    return profile;
                }).ToArray(),
            };

            var envelope = await SendAsync<XingeApiEnvelope<JsonElement>>(
                http,
                config,
                HttpMethod.Post,
                "/client-api/remote/register",
                body,
                ct).ConfigureAwait(false);

            if (!envelope.Ok)
                throw new InvalidOperationException(FirstNonEmpty(envelope.Message, "register failed"));
            RememberDispatchPause(config, envelope);
            ClientSettingsStore.RememberServerDispatchMode(envelope.DispatchMode);
            _supportsLocalQueueSnapshots = envelope.TikTokLocalQueueSupported;
            return envelope.QuotaFullAccounts;
            }
        finally
        {
            _registrationGate.Release();
        }
    }

    private static async Task<XingeRemoteDelivery?> PollAsync(
        HttpClient http,
        XingeRemoteConfig config,
        CancellationToken ct)
    {
        var envelope = await SendAsync<XingeApiEnvelope<XingeRemoteMessage>>(
            http,
            config,
            HttpMethod.Get,
            "/client-api/remote/poll?tiktok_batch=1",
            null,
            ct).ConfigureAwait(false);

        if (!envelope.Ok)
            throw new InvalidOperationException(FirstNonEmpty(envelope.Message, "poll failed"));

        if (!string.IsNullOrWhiteSpace(envelope.DispatchBatchId) && envelope.Batch is { Count: > 0 } batch)
            return new XingeRemoteDelivery(envelope.DispatchBatchId, batch);
        return envelope.Data is { } message ? new XingeRemoteDelivery("", [message]) : null;
    }

    private static void RememberDispatchPause(XingeRemoteConfig config, XingeApiEnvelope<JsonElement> envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.DispatchPauseDate) && string.IsNullOrWhiteSpace(envelope.BusinessDate))
            return;
        var date = string.IsNullOrWhiteSpace(envelope.BusinessDate) ? envelope.DispatchPauseDate : envelope.BusinessDate;
        config.DispatchPauseDate = envelope.DispatchPaused ? date : "";
    }

    private static int ReadConfirmSeconds(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("confirm_seconds", out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        return int.TryParse(value.ToString(), out var parsed) ? parsed : 0;
    }

    private static bool TryReadConfirmItem(XingeRemoteMessage message, out DispatchConfirmItem item, out string accountId)
    {
        item = new DispatchConfirmItem();
        accountId = "";
        var commandText = message.Payload.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? message.Payload.GetRawText()
            : "";
        var command = TikTokRemoteCommandParser.Parse(commandText)
                      ?? TikTokRemoteCommandParser.Parse(message.ContentText);
        if (command is null || !command.IsAutoPublishAssignment)
            return false;
        accountId = command.AccountProfileId ?? "";
        item = new DispatchConfirmItem
        {
            MessageId = message.ID,
            AssignmentId = command.AutoPublishAssignmentId,
            AccountName = command.AccountProfileName ?? "",
            ConfirmSeconds = ReadConfirmSeconds(message.Payload),
            Title = command.Titles?.FirstOrDefault(title => !string.IsNullOrWhiteSpace(title))
                    ?? command.Series?.Select(spec => spec.Title).FirstOrDefault(title => !string.IsNullOrWhiteSpace(title))
                    ?? "",
        };
        return true;
    }

    private async Task<bool> ConsumeConfirmAsync(
        HttpClient http,
        XingeRemoteConfig config,
        Func<TikTokRemoteCommand, Task<TikTokRemoteCommandResult>> executeAsync,
        Action<string>? log,
        CancellationToken ct)
    {
        if (!config.Confirm.TryConsume(out var decision, out var items))
            return false;
        switch (decision)
        {
            case DispatchConfirmDecision.RejectOnce:
                await DeclineOnceAsync(http, config, items, log, ct).ConfigureAwait(false);
                foreach (var item in items)
                    config.HeldConfirmMessages.Remove(item.MessageId);
                break;
            case DispatchConfirmDecision.Dismissed:
                if (!ct.IsCancellationRequested)
                    await DeclineOnceAsync(http, config, items, log, ct, dismissed: true).ConfigureAwait(false);
                foreach (var item in items)
                    config.HeldConfirmMessages.Remove(item.MessageId);
                break;
            default:
                using (BeginDispatchImportBatch?.Invoke())
                {
                    var messages = items.Select(item => item.MessageId).Distinct()
                        .Where(config.HeldConfirmMessages.ContainsKey)
                        .Select(id => config.HeldConfirmMessages[id]).ToArray();
                    var commands = messages.Select(ParseRemoteMessage).ToArray();
                    if (messages.Length > 1 && PrepareConfirmedUploadAsync is { } prepare)
                    {
                        Notify($"已确认 {messages.Length} 部派单，正在匹配剧集…");
                        await Parallel.ForEachAsync(Enumerable.Range(0, messages.Length), new ParallelOptions
                        {
                            MaxDegreeOfParallelism = ConfirmedLookupConcurrency,
                            CancellationToken = ct,
                        }, async (index, token) =>
                        {
                            if (commands[index] is not { IsUploadCommand: true, IsAutoPublishAssignment: true } command ||
                                IsAccountQuotaFull(command.AccountProfileId))
                                return;
                            try
                            {
                                commands[index] = await prepare(command, token).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (!token.IsCancellationRequested)
                            {
                                log?.Invoke($"派单 {command.AutoPublishAssignmentId} 预匹配失败，入队时将重新匹配：{ex.Message}");
                            }
                        }).ConfigureAwait(false);
                    }
                    var queued = 0;
                    for (var index = 0; index < messages.Length; index++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var message = messages[index];
                        try
                        {
                            if (await HandleCommandAsync(http, config, message, executeAsync, log, ct, commands[index])
                                    .ConfigureAwait(false))
                                queued++;
                        }
                        catch (Exception ex) when (ex is not XingeRemoteAuthenticationException && !ct.IsCancellationRequested)
                        {
                            // Reservations without a receipt follow the normal server retry/recovery path.
                            log?.Invoke($"派单命令 {message.ID} 处理失败，等待恢复：{ex.Message}");
                        }
                        finally
                        {
                            config.HeldConfirmMessages.Remove(message.ID);
                        }
                    }
                    if (messages.Length > 1)
                    {
                        var summary = $"本批派单入队 {queued}/{messages.Length} 部。";
                        if (queued < messages.Length)
                            summary += $" {messages.Length - queued} 部未入队，详见运行日志。";
                        Notify(summary);
                        log?.Invoke(summary);
                    }
                }
                break;
        }
        return true;
    }

    private async Task DeclineOnceAsync(
        HttpClient http,
        XingeRemoteConfig config,
        IReadOnlyList<DispatchConfirmItem> items,
        Action<string>? log,
        CancellationToken ct,
        bool dismissed = false)
    {
        var ids = items.Select(item => item.AssignmentId).Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0)
            return;
        try
        {
            // The server handles at most 200 explicit assignment IDs per request.
            foreach (var chunk in ids.Chunk(200))
            {
                var response = await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
                    "/client-api/tiktok/auto-publish/decline",
                    new { client_id = config.ClientId, client_token = config.ClientToken, assignment_ids = chunk, current_batch_only = true, dismissed }, ct).ConfigureAwait(false);
                if (!response.Ok)
                    throw new InvalidOperationException(FirstNonEmpty(response.Message, "拒绝派单失败"));
            }
            log?.Invoke(dismissed ? $"已向 XINGE 回报关闭确认窗口（{ids.Length} 部）。" : $"已拒绝本次 TikTok 派单 {ids.Length} 部。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"拒绝本次 TikTok 派单失败：{ex.Message}");
        }
    }

    private async Task<bool> HandleCommandAsync(
        HttpClient http,
        XingeRemoteConfig config,
        XingeRemoteMessage message,
        Func<TikTokRemoteCommand, Task<TikTokRemoteCommandResult>> executeAsync,
        Action<string>? log,
        CancellationToken ct,
        TikTokRemoteCommand? preparedCommand = null)
    {
        TikTokRemoteCommandResult result;
        var command = preparedCommand ?? ParseRemoteMessage(message);
        if (command is { IsAutoPublishAssignment: true } &&
            XingeDeletedAssignmentOutbox.TikTok.Contains(config.ConnectionScope, command.AutoPublishAssignmentId))
            return false;

        var forceDate = ForcedResumeDate(message);
        var forcedResume = forceDate.Length > 0;
        if (command is { IsAutoPublishAssignment: true } && IsAccountQuotaFull(command.AccountProfileId))
        {
            await SkipQuotaBlockedCommandAsync(http, config, message, forcedResume, log, ct).ConfigureAwait(false);
            return false;
        }
        if (command is { IsAutoPublishAssignment: true } &&
            (forcedResume || AssignmentAlreadyLocal?.Invoke(command.AutoPublishAssignmentId) != true))
        {
            var start = await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
                $"/client-api/tiktok/auto-publish/assignments/{command.AutoPublishAssignmentId}/start",
                new { force_resume_business_date = forceDate }, ct).ConfigureAwait(false);
            if (!start.Ok || !start.CanStart)
            {
                log?.Invoke($"XINGE 已停止派单 {command.AutoPublishAssignmentId}，跳过执行。");
                return false;
            }
        }

        if (forcedResume && command is not null)
        {
            UpdateRestartPauses(config, forceDate, ids => ids.Remove(command.AutoPublishAssignmentId));
            var queueOptions = command.QueueOptions?.ToDictionary(pair => pair.Key, pair => pair.Value)
                ?? new Dictionary<string, object?>();
            queueOptions["force_rerun_completed_steps"] = false;
            command = command with { QueueOptions = queueOptions };
            log?.Invoke($"XINGE 强制续跑派单 {command.AutoPublishAssignmentId}。");
        }

        if (command is null)
        {
            result = TikTokRemoteCommandResult.Failed("unknown", "XINGE 远程命令解析失败");
        }
        else
        {
            config.RequireCurrentLogin(ct);
            result = await executeAsync(command with { XingeConnectionScope = XingeRuntimeConnection.ScopeForClient(config.BaseUrl, config.ClientId) }).ConfigureAwait(false);
        }

        if (command is { IsAutoPublishAssignment: true } && result.Status == "failed" &&
            AssignmentVerifiedMissing?.Invoke(command.AutoPublishAssignmentId) == true)
        {
            await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
                $"/client-api/tiktok/auto-publish/assignments/{command.AutoPublishAssignmentId}/progress",
                new { status = "import_not_queued", detail = result.SummaryText }, ct).ConfigureAwait(false);
        }

        try
        {
            await CompleteAsync(http, config, message.ID, result, ct).ConfigureAwait(false);
        }
        catch (XingeRemoteAuthenticationException)
        {
            await ProvisionForLoginAsync(config, ct).ConfigureAwait(false);
            await CompleteAsync(http, config, message.ID, result, ct).ConfigureAwait(false);
        }
        log?.Invoke($"XINGE 远程命令完成：{result.SummaryText}");
        if (string.Equals(result.Status, "failed", StringComparison.OrdinalIgnoreCase) &&
            (result.SummaryText ?? "").Contains("当前已有 TikTok 队列在执行", StringComparison.Ordinal))
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        return result.Status == "accepted";
    }

    public async Task<bool> TryStartRecoveredAssignmentAsync(long assignmentId, string connectionScope, string accountId)
    {
        if (IsAccountQuotaFull(accountId))
            return false;
        var config = XingeRemoteConfig.FromCurrentLogin();
        if (config is null || !config.HasClientCredentials || XingeRuntimeConnection.ScopeForClient(config.BaseUrl, config.ClientId) != connectionScope)
            return false;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var response = await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
            $"/client-api/tiktok/auto-publish/assignments/{assignmentId}/start", new { }, CancellationToken.None).ConfigureAwait(false);
        return response.Ok && response.CanStart;
    }

    private static TikTokRemoteCommand? ParseRemoteMessage(XingeRemoteMessage message)
    {
        var commandText = message.Payload.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? message.Payload.GetRawText()
            : "";
        return TikTokRemoteCommandParser.Parse(commandText)
               ?? TikTokRemoteCommandParser.Parse(message.ContentText);
    }

    private async Task<bool> ResumeStoppedAsync(
        HttpClient http,
        XingeRemoteConfig config,
        IReadOnlyList<long> assignmentIds,
        Action<string>? log,
        CancellationToken ct)
    {
        var ids = assignmentIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0)
            return true;
        try
        {
            await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
                "/client-api/tiktok/auto-publish/resume-stopped",
                new { client_id = config.ClientId, client_token = config.ClientToken, assignment_ids = ids }, ct).ConfigureAwait(false);
            log?.Invoke($"已把 {ids.Length} 部手动停止的剧占回，重启后继续执行，不会另派新剧。");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"占回手动停止的剧失败：{ex.Message}");
            return false;
        }
    }

    private static async Task<IReadOnlyList<XingeOpenAutoPublishAssignment>> ListOpenAutoPublishAsync(
        HttpClient http,
        XingeRemoteConfig config,
        CancellationToken ct)
    {
        var envelope = await SendAsync<XingeApiEnvelope<XingeOpenAutoPublishList>>(
            http,
            config,
            HttpMethod.Get,
            "/client-api/tiktok/auto-publish/open",
            null,
            ct).ConfigureAwait(false);
        if (!envelope.Ok)
            throw new InvalidOperationException(FirstNonEmpty(envelope.Message, "open assignments failed"));
        config.BusinessDate = envelope.BusinessDate;
        var items = envelope.Data?.Items ?? [];
        foreach (var item in items)
            item.BusinessDate = config.BusinessDate;
        return items;
    }

    public void PauseRestartAssignments(string businessDate, IEnumerable<long> assignmentIds)
    {
        var config = XingeRemoteConfig.FromCurrentLogin();
        if (config is not null)
            UpdateRestartPauses(config, businessDate, ids => ids.UnionWith(assignmentIds));
    }

    private static bool IsForcedResume(XingeRemoteMessage message) => ForcedResumeDate(message).Length > 0;

    private static string ForcedResumeDate(XingeRemoteMessage message) =>
        message.Payload.ValueKind == JsonValueKind.Object &&
        message.Payload.TryGetProperty("force_resume_business_date", out var date) &&
        date.ValueKind == JsonValueKind.String ? date.GetString() ?? "" : "";

    private static string? RestartPausePath(XingeRemoteConfig config, string day)
    {
        if (!config.HasClientCredentials ||
            !DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _))
            return null;
        var scope = XingeRuntimeConnection.ScopeForClient(config.BaseUrl, config.ClientId);
        return Path.Combine(AppPaths.DataRoot, "xinge-restart-pauses", $"{scope}-{day}.json");
    }

    private bool IsRestartPaused(XingeRemoteConfig config, long id)
    {
        var path = RestartPausePath(config, config.BusinessDate);
        lock (_restartPauseLock)
            return path is not null && ReadRestartPauses(path).Contains(id);
    }

    private static HashSet<long> ReadRestartPauses(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<HashSet<long>>(File.ReadAllText(path)) ?? [] : [];

    private void UpdateRestartPauses(XingeRemoteConfig config, string day, Action<HashSet<long>> update)
    {
        var path = RestartPausePath(config, day);
        if (path is null)
            return;
        lock (_restartPauseLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var ids = ReadRestartPauses(path);
            update(ids);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(ids));
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                File.Delete(tmp);
            }
        }
    }

    private async Task SyncRestartPausesAsync(HttpClient http, XingeRemoteConfig config,
        IReadOnlyList<XingeOpenAutoPublishAssignment> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            if (item.Step is "resume_paused_today" or "force_resume_pending" || !IsRestartPaused(config, item.Id))
                continue;
            await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
                $"/client-api/tiktok/auto-publish/assignments/{item.Id}/progress",
                new { status = "pause_resume_today" }, ct).ConfigureAwait(false);
        }
    }

    private static async Task FlushAutoPublishProgressAsync(Action<string>? log, CancellationToken ct)
    {
        try
        {
            await XingeAutoPublishProgressReporter.Shared.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"XINGE 自动上新进度补发失败：{ex.Message}");
        }

        try
        {
            await XingeUploadTaskReporter.Shared.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"XINGE 上传任务补发失败：{ex.Message}");
        }
    }

    private static async Task FlushDeletedAssignmentsAsync(HttpClient http, XingeRemoteConfig config, Action<string>? log, CancellationToken ct)
    {
        try
        {
            config.RequireCurrentLogin(ct);
            var connection = new XingeConnectionCredentials(config.BaseUrl, config.ClientId, config.ClientToken, config.ConnectionScope);
            await XingeDeletedAssignmentOutbox.TikTok.FlushAsync(http, connection,
                (entry, _) => Task.FromResult(Directory.Exists(entry.Workspace) &&
                    WorkspaceQueueDatabase.LoadDeletedProjectDirs(entry.Workspace).Contains(entry.LocalKey)), log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"XINGE 删除派单回报暂未完成：{ex.Message}");
        }
    }

    private static async Task ProvisionForLoginAsync(XingeRemoteConfig config, CancellationToken ct)
    {
        var session = config.RequireCurrentLogin(ct);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        var credentials = await new XingeRemoteAccountService(http)
            .ProvisionFromSoftwareSessionAsync(session, config.ClientName, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (XingeRuntimeConnection.Accept(session, credentials) is null)
            throw new OperationCanceledException("软件登录已变化");
        config.ApplyCredentials(credentials);
    }

    private static async Task<bool> SyncProcessedSeriesAsync(
        HttpClient http,
        XingeRemoteConfig config,
        IReadOnlyList<XingeTikTokProcessedFact>? facts,
        HashSet<XingeTikTokProcessedFact> sent,
        Action<string>? log,
        CancellationToken ct)
    {
        if (facts is null)
            return true;
        foreach (var batch in facts.Where(fact => !sent.Contains(fact)).Chunk(100))
        {
            try
            {
                var envelope = await SendAsync<XingeApiEnvelope<JsonElement>>(http, config, HttpMethod.Post,
                    "/client-api/tiktok/processed-series", new { items = batch }, ct).ConfigureAwait(false);
                if (!envelope.Ok)
                    throw new InvalidOperationException("历史同步失败");
                sent.UnionWith(batch);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or HttpRequestException or OperationCanceledException)
            {
                log?.Invoke("XINGE 上传和归档历史暂未同步，下次连接将重试。");
                return false;
            }
        }
        return true;
    }

    private static async Task CompleteAsync(
        HttpClient http,
        XingeRemoteConfig config,
        long messageID,
        TikTokRemoteCommandResult result,
        CancellationToken ct)
    {
        var status = (result.Status ?? "").Trim().ToLowerInvariant() switch
        {
            "failed" => "failed",
            "accepted" => "accepted",
            "success" => "success",
            "duplicate_skipped" => "duplicate_skipped",
            _ => "failed",
        };
        var body = new
        {
            client_id = config.ClientId,
            client_token = config.ClientToken,
            status,
            result = new Dictionary<string, object?>
            {
                ["status"] = result.Status,
                ["command"] = result.Command,
                ["summary_text"] = result.SummaryText,
                ["reply_message_type"] = result.ReplyMessageType,
                ["reply_content"] = result.ReplyContent,
                ["completed_at"] = DateTimeOffset.Now.ToString("O"),
                ["processed_series"] = result.ProcessedSeries,
            },
        };

        var envelope = await SendAsync<XingeApiEnvelope<JsonElement>>(
            http,
            config,
            HttpMethod.Post,
            $"/client-api/remote/messages/{messageID}/complete",
            body,
            ct).ConfigureAwait(false);

        if (!envelope.Ok)
            throw new InvalidOperationException(FirstNonEmpty(envelope.Message, "complete failed"));
    }

    private static async Task<T> SendAsync<T>(
        HttpClient http,
        XingeRemoteConfig config,
        HttpMethod method,
        string path,
        object? body,
        CancellationToken ct)
    {
        config.RequireCurrentLogin(ct);
        using var request = new HttpRequestMessage(method, config.BaseUrl + path);
        request.Headers.TryAddWithoutValidation("X-Remote-Client-ID", config.ClientId);
        request.Headers.TryAddWithoutValidation("X-Remote-Client-Token", config.ClientToken);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var preview = text.Length > 240 ? text[..240] : text;
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new XingeRemoteAuthenticationException($"HTTP {(int)response.StatusCode}: {preview}");
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {preview}");
        }

        var parsed = JsonSerializer.Deserialize<T>(text, JsonOptions);
        return parsed ?? throw new InvalidOperationException("empty response");
    }

    private void Notify(string message) => StatusChanged?.Invoke(message);

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim() ?? "")
            .FirstOrDefault(value => value.Length > 0) ?? "";

    private sealed class XingeRemoteConfig
    {
        private XingeRemoteConfig(XingeSoftwareSession session)
        {
            SoftwareSession = session;
            var credentials = XingeRuntimeConnection.ForSession(session);
            ClientId = credentials?.ClientId ?? "";
            ClientToken = credentials?.ClientToken ?? "";
        }

        public XingeSoftwareSession SoftwareSession { get; }
        public bool IsCurrentLogin => MatchesLogin(XingeRuntimeConnection.ReadDispatchSession());

        private bool MatchesLogin(XingeSoftwareSession? login) =>
            login?.DispatchIdentity == SoftwareSession.DispatchIdentity;

        public XingeSoftwareSession RequireCurrentLogin(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var login = XingeRuntimeConnection.ReadDispatchSession();
            return login is not null && MatchesLogin(login)
                ? login : throw new OperationCanceledException("软件登录已变化");
        }
        public DispatchConfirmCoordinator Confirm { get; } = new();
        public string BusinessDate { get; set; } = "";
        public Dictionary<long, XingeRemoteMessage> HeldConfirmMessages { get; } = new();
        public bool StoppedReclaimDone { get; set; }
        public string DispatchPauseDate { get; set; } = "";
        public string BaseUrl => SoftwareSession.BaseUrl;
        public string ConnectionScope => XingeRuntimeConnection.ScopeForClient(BaseUrl, ClientId);
        public string ClientId { get; private set; }
        public string ClientToken { get; private set; }
        public string ClientName => "TikTokPublisher";
        public TimeSpan PollInterval => TimeSpan.FromSeconds(ClientSettingsDefaults.XingePollIntervalSeconds);
        public bool NeedsProvisioning => !HasClientCredentials;
        public bool HasClientCredentials => ClientId.Length > 0 && ClientToken.Length > 0;

        public static XingeRemoteConfig? FromCurrentLogin()
        {
            var session = XingeRuntimeConnection.ReadDispatchSession();
            return session is null ? null : new XingeRemoteConfig(session);
        }

        public void ApplyCredentials(XingeRemoteClientCredentials credentials)
        {
            ClientId = credentials.ClientId;
            ClientToken = credentials.ClientToken;
        }
    }

    private sealed class XingeRemoteAuthenticationException(string message) : Exception(message);

    public sealed class XingeOpenAutoPublishAssignment
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "";

        [JsonPropertyName("series_id")]
        public string SeriesId { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("account_profile_id")]
        public string AccountProfileId { get; set; } = "";

        [JsonPropertyName("account_profile_name")]
        public string AccountProfileName { get; set; } = "";

        [JsonPropertyName("enabled_steps")]
        public List<string> EnabledSteps { get; set; } = [];

        [JsonPropertyName("queue_options")]
        public Dictionary<string, JsonElement>? QueueOptions { get; set; }

        [JsonPropertyName("command")]
        public JsonElement Command { get; set; }

        [JsonPropertyName("step")]
        public string Step { get; set; } = "";

        public string BusinessDate { get; set; } = "";

        [JsonPropertyName("message_id")]
        public long MessageId { get; set; }

        [JsonPropertyName("message_status")]
        public string MessageStatus { get; set; } = "";

        public TikTokRemoteCommand? ReadCommand()
        {
            if (Command.ValueKind != JsonValueKind.Object)
                return null;
            return TikTokRemoteCommandParser.Parse(Command.GetRawText());
        }

        public IReadOnlyDictionary<string, object?>? ReadQueueOptions()
        {
            if (QueueOptions is not { Count: > 0 })
                return null;
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in QueueOptions)
            {
                map[key] = value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number when value.TryGetInt64(out var number) => number,
                    _ => value.GetRawText(),
                };
            }

            return map;
        }
    }

    private sealed class XingeOpenAutoPublishList
    {
        [JsonPropertyName("items")]
        public List<XingeOpenAutoPublishAssignment> Items { get; set; } = [];
    }

    private sealed class XingeApiEnvelope<T>
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("message")]
        public string Message { get; set; } = "";

        [JsonPropertyName("data")]
        public T? Data { get; set; }

        [JsonPropertyName("dispatch_batch_id")]
        public string DispatchBatchId { get; set; } = "";

        [JsonPropertyName("batch")]
        public List<XingeRemoteMessage>? Batch { get; set; }

        [JsonPropertyName("tiktok_local_queue_supported")]
        public bool TikTokLocalQueueSupported { get; set; }

        [JsonPropertyName("quota_full_accounts")]
        public List<XingeQuotaFullAccount>? QuotaFullAccounts { get; set; }

        [JsonPropertyName("can_start")]
        public bool CanStart { get; set; }

        [JsonPropertyName("dispatch_paused")]
        public bool DispatchPaused { get; set; }

        [JsonPropertyName("dispatch_pause_date")]
        public string DispatchPauseDate { get; set; } = "";

        [JsonPropertyName("business_date")]
        public string BusinessDate { get; set; } = "";

        [JsonPropertyName("dispatch_mode")]
        public string DispatchMode { get; set; } = "";
    }

    private sealed class XingeQuotaFullAccount
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("until")]
        public string Until { get; set; } = "";

        [JsonPropertyName("uploaded")]
        public int? Uploaded { get; set; }

        [JsonPropertyName("limit")]
        public int? Limit { get; set; }
    }

    private sealed record XingeRemoteDelivery(string BatchId, IReadOnlyList<XingeRemoteMessage> Messages);

    private sealed class XingeRemoteMessage
    {
        [JsonPropertyName("id")]
        public long ID { get; set; }

        [JsonPropertyName("message_type")]
        public string MessageType { get; set; } = "";

        [JsonPropertyName("content_text")]
        public string ContentText { get; set; } = "";

        [JsonPropertyName("payload")]
        public JsonElement Payload { get; set; }
    }
}
