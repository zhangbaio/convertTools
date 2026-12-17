using Avalonia.Threading;
using PublisherShared.Scheduling;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.Services;

public sealed class YunfanXingeDispatchService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static XingeDeletedAssignmentOutbox DeletedAssignments { get; } = new(
        Path.Combine(PlatformPublisherPaths.DataRoot, "xinge-kuaishou-deleted-assignments"),
        "/client-api/kuaishou/settlement/auto-publish/assignments");
    private static readonly HttpClient ReleaseHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    internal static string CurrentDeletionScope()
    {
        var config = RemoteConfig.From(YunfanClientSettingsRepository.Shared.Load());
        return config.ClientId.Length > 0 && config.BaseUrl.Length > 0 ? config.ConnectionScope : "";
    }

    private readonly MainWindowViewModel _viewModel;
    private readonly YunfanDramaSettingsProvider? _dramaSettings;
    private readonly CancellationTokenSource _cts = new();
    private readonly KuaishouDispatchQuota _dispatchQuota = new();
    private DispatchConfirmCoordinator _confirm = new();
    private readonly bool _followSoftwareLogin;
    private readonly object _softwareLoginGate = new();
    private string? _softwareDispatchIdentity;
    private CancellationTokenSource? _softwareDispatchCancellation;
    private volatile string? _quotaDispatchIdentity;
    private RemoteConfig? _softwareConfig;
    private RemoteConfig? _executingConfig;
    private readonly Dictionary<long, RemoteMessage> _heldConfirmMessages = new();
    private string _dispatchPauseDate = "";
    private readonly KuaishouAvatarCache _avatars = new(PlatformPublisherPaths.DataRoot);
    private IReadOnlyList<MainWindowViewModel.KsSettleRegistrationAccount> _registeredAccounts = [];
    private string _status = "";

    public event Action<string>? StatusChanged;
    internal event Action? QuotaFullAccountsChanged;

    public YunfanXingeDispatchService(MainWindowViewModel viewModel, YunfanDramaSettingsProvider? dramaSettings = null, bool followSoftwareLogin = false)
    {
        _viewModel = viewModel;
        _dramaSettings = dramaSettings;
        _followSoftwareLogin = followSoftwareLogin;
    }

    public void Start()
    {
        if (_followSoftwareLogin)
            LicenseStore.StateChanged += OnSoftwareLoginChanged;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private Task? _loop;

    public async Task StopAsync()
    {
        Stop();
        if (_loop == null) return;
        try { await _loop; }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
    }

    public void Stop()
    {
        LicenseStore.StateChanged -= OnSoftwareLoginChanged;
        _cts.Cancel();
        lock (_softwareLoginGate)
        {
            _softwareDispatchCancellation?.Cancel();
            _softwareDispatchCancellation?.Dispose();
            _softwareDispatchCancellation = null;
            _quotaDispatchIdentity = null;
        }
    }

    private void OnSoftwareLoginChanged() => RefreshSoftwareDispatchToken();

    private CancellationToken RefreshSoftwareDispatchToken()
    {
        var identity = XingeRuntimeConnection.ReadDispatchSession()?.DispatchIdentity;
        CancellationToken token;
        bool quotaChanged;
        lock (_softwareLoginGate)
        {
            if (_cts.IsCancellationRequested)
                return _cts.Token;
            if (_softwareDispatchCancellation is not null && _softwareDispatchIdentity == identity)
                return _softwareDispatchCancellation.Token;

            _softwareDispatchCancellation?.Cancel();
            _softwareDispatchCancellation?.Dispose();
            _softwareDispatchCancellation = new CancellationTokenSource();
            _softwareDispatchIdentity = identity;
            _quotaDispatchIdentity = null;
            quotaChanged = _dispatchQuota.Replace([]);
            token = _softwareDispatchCancellation.Token;
        }
        if (quotaChanged)
            QuotaFullAccountsChanged?.Invoke();
        return token;
    }

    public void ReportDailyUploadLimit(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return;
        _ = ReportDailyUploadLimitAsync(accountId.Trim(), _cts.Token);
    }

    private async Task ReportDailyUploadLimitAsync(string accountId, CancellationToken ct)
    {
        try
        {
            var settings = YunfanClientSettingsRepository.Shared.Load();
            var config = _executingConfig ?? ResolveConfig(settings);
            if ((!_followSoftwareLogin && !settings.XingeRemoteEnabled) || !config.IsReady || !config.IsCurrentLogin)
                return;
            using var login = _followSoftwareLogin
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, RefreshSoftwareDispatchToken()) : null;
            var requestToken = login?.Token ?? ct;
            if (config.NeedsProvisioning)
                await ProvisionAsync(config, requestToken).ConfigureAwait(false);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post,
                "/client-api/kuaishou/settlement/auto-publish/daily-limit",
                new
                {
                    client_id = config.ClientId,
                    client_token = config.ClientToken,
                    account_profile_id = accountId,
                    detail = KuaishouDailyUploadLimit.Detail,
                }, requestToken).ConfigureAwait(false);
            _viewModel.LogKsSettleDispatch("已通知 XINGE：该账号今日短剧上传已达上限，停止当天分发。");
        }
        catch (OperationCanceledException)
        {
            // 原连接已经结束。
        }
        catch (Exception ex)
        {
            _viewModel.LogKsSettleDispatch($"通知 XINGE 停止当天分发失败：{ex.Message}");
        }
    }

    private void Notify(string message)
    {
        if (string.Equals(_status, message, StringComparison.Ordinal))
            return;
        _status = message;
        StatusChanged?.Invoke(message);
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        var handling = false;
        var nextRegister = DateTimeOffset.MinValue;
        var registeredName = "";
        var registeredLoginRevision = -1;
        var refreshLoginsOnConnect = true;
        var registered = false;
        var registeredRosterRevision = -1;
        var lastSession = "";
        var nextUploadSync = DateTimeOffset.MinValue;
        RemoteMessage? replay = null;
        while (!stop.IsCancellationRequested)
        {
            using var login = _followSoftwareLogin
                ? CancellationTokenSource.CreateLinkedTokenSource(stop, RefreshSoftwareDispatchToken()) : null;
            var ct = login?.Token ?? stop;
            var settings = YunfanClientSettingsRepository.Shared.Load();
            var config = ResolveConfig(settings);
            var delay = config.PollInterval;
            try
            {
                var sessionKey = config.SoftwareSession?.SessionKey ?? "";
                if (sessionKey != lastSession)
                {
                    lastSession = sessionKey;
                    refreshLoginsOnConnect = true;
                    registered = false;
                    nextRegister = DateTimeOffset.MinValue;
                    nextUploadSync = DateTimeOffset.MinValue;
                    replay = null;
                    _confirm = new DispatchConfirmCoordinator();
                    _heldConfirmMessages.Clear();
                    _dispatchPauseDate = "";
                }
                if ((!_followSoftwareLogin && !settings.XingeRemoteEnabled) || !config.IsReady)
                {
                    refreshLoginsOnConnect |= registered;
                    registered = false;
                    delay = TimeSpan.FromSeconds(15);
                    if (_followSoftwareLogin)
                    {
                        var license = LicenseStore.Load();
                        Notify(license.IsActivated() && !license.IsExpired()
                            ? "管理系统已登录 · 手动模式" : "等待软件授权登录");
                    }
                    else
                    {
                        Notify(settings.XingeRemoteEnabled
                            ? "XINGE 未配置用户名/密码、客户端 ID/Token 或服务地址" : "XINGE 未启用");
                    }
                }
                else
                {
                    if (config.NeedsProvisioning)
                    {
                        Notify("XINGE 正在登录账号...");
                        await ProvisionAsync(config, ct).ConfigureAwait(false);
                        Notify("XINGE 账号已登录");
                    }
                    if (config.SoftwareSession is not null && config.UploadSince is null)
                        config.UploadSince = KuaishouUploadRecordStore.BeginSoftwareUploadScope(config.ConnectionScope, DateTimeOffset.Now);
                    if (!handling)
                        await FlushDeletedAssignmentsAsync(config, ct).ConfigureAwait(false);
                    if (DateTimeOffset.UtcNow >= nextUploadSync)
                    {
                        nextUploadSync = DateTimeOffset.UtcNow.AddSeconds(10);
                        try
                        {
                            await SyncSuccessfulUploadsAsync(http, config, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            _viewModel.LogKsSettleDispatch($"XINGE 快手上传记录同步失败，稍后重试：{ex.Message}");
                        }
                    }
                    var deviceName = XingeRuntimeConnection.ReadComputerAlias();
                    if (deviceName.Length == 0) deviceName = $"云帆-{Environment.MachineName}";
                    var loginRevision = _viewModel.KsSettleLogins.Revision;
                    var rosterRevision = _viewModel.KsSettleRosterRevision;
                    if (!handling && (refreshLoginsOnConnect || deviceName != registeredName || loginRevision != registeredLoginRevision ||
                        rosterRevision != registeredRosterRevision || DateTimeOffset.UtcNow >= nextRegister))
                    {
                        if (!_status.StartsWith("XINGE 已在线", StringComparison.Ordinal))
                            Notify("XINGE 正在连接...");
                        await _viewModel.Initialization.ConfigureAwait(false);
                        if (refreshLoginsOnConnect)
                        {
                            await Dispatcher.UIThread.InvokeAsync(_viewModel.RefreshKuaishouDispatchLogins,
                                DispatcherPriority.Default, ct);
                            refreshLoginsOnConnect = false;
                        }
                        await RegisterAsync(http, config, deviceName, ct).ConfigureAwait(false);
                        registered = true;
                        registeredName = deviceName;
                        registeredLoginRevision = loginRevision;
                        registeredRosterRevision = rosterRevision;
                        await FlushCompletedAssignmentsAsync(http, config, ct).ConfigureAwait(false);
                        await RecoverAsync(http, config, ct).ConfigureAwait(false);
                        Notify($"XINGE 已在线：{_viewModel.KsSettleRegistrationAccounts().Count} 个账号");
                        nextRegister = DateTimeOffset.UtcNow.AddSeconds(30);
                    }
                    if (!handling)
                    {
                        config.RequireCurrentLogin(ct);
                        if (await ConsumeConfirmAsync(http, config, ct).ConfigureAwait(false))
                            continue;
                        var message = replay ?? await PollAsync(http, config, ct).ConfigureAwait(false);
                        replay = null;
                        config.RequireCurrentLogin(ct);
                        if (message is not null && string.Equals(message.MessageType, "command", StringComparison.OrdinalIgnoreCase))
                        {
                            if (TryReadConfirmItem(message, out var item))
                            {
                                _viewModel.NoteKsSettleAssignmentReceived(item.AssignmentId);
                                RememberDispatchBusinessDay(message.Payload);
                                if (_viewModel.IsKuaishouDailyUploadLimited(ReadString(message.Payload, "account_profile_id")))
                            {
                                await CompleteAsync(http, config, message.Id, "failed", KuaishouDailyUploadLimit.Detail, KuaishouDailyUploadLimit.FailureKind, ct).ConfigureAwait(false);
                            }
                            else if (IsAccountQuotaFull(ReadString(message.Payload, "account_profile_id")))
                                {
                                    var title = item.Title;
                                    _viewModel.LogKsSettleDispatch($"账号今日上传已达上限，跳过快手分账自动派单：{title}");
                                    await CompleteAsync(http, config, message.Id, "success", "账号今日上传已达上限，已跳过", "", ct).ConfigureAwait(false);
                                }
                                else if (IsDispatchPaused)
                                {
                                    // 服务端可以手动恢复。这里不再次上报暂停，等下一次注册读到未暂停后再收这条剧。
                                    replay = message;
                                    _viewModel.LogKsSettleDispatch("今日不再接收仍在生效，这条派单先留着，等服务端恢复后再接收。");
                                    await Task.Delay(delay, ct).ConfigureAwait(false);
                                }
                                else
                                {
                                    var receipt = await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post,
                                        $"/client-api/kuaishou/settlement/auto-publish/assignments/{item.AssignmentId}/progress",
                                        new { status = "awaiting_confirmation" }, ct).ConfigureAwait(false);
                                    if (!receipt.Ok || !receipt.CanStart)
                                    {
                                        _viewModel.LogKsSettleDispatch($"快手派单 {item.AssignmentId} 的确认已失效。");
                                        continue;
                                    }
                                    _heldConfirmMessages[message.Id] = message;
                                    _confirm.ExpireIfDue(DateTimeOffset.Now);
                                    var offer = _confirm.Offer(item, DateTimeOffset.Now, out var session);
                                    if (offer == DispatchConfirmOffer.PendingDecision)
                                    {
                                        _heldConfirmMessages.Remove(message.Id);
                                        await ConsumeConfirmAsync(http, config, ct).ConfigureAwait(false);
                                        replay = message;
                                    }
                                    else if (offer == DispatchConfirmOffer.Opened && session is not null)
                                    {
                                        XingeDispatchConfirmPrompt.Show(session, ct, _avatars.ReadAsync);
                                    }
                                }
                            }
                            else
                            {
                                handling = true;
                                _executingConfig = config;
                                try
                                {
                                    await HandleAsync(http, config, message, ct).ConfigureAwait(false);
                                }
                                finally
                                {
                                    handling = false;
                                    _executingConfig = null;
                                }
                            }
                            continue;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || !config.IsCurrentLogin)
            {
                continue;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || !config.IsCurrentLogin)
                    continue;
                delay = TimeSpan.FromSeconds(10);
                refreshLoginsOnConnect |= registered;
                registered = false;
                Notify($"XINGE 快手分账连接失败：{ex.Message}");
                _viewModel.LogKsSettleDispatch($"XINGE 快手分账连接失败：{ex.Message}");
            }

            try
            {
                _confirm.ExpireIfDue(DateTimeOffset.Now);
                var decision = _confirm.DecisionTask;
                if (decision is { IsCompleted: false })
                    await Task.WhenAny(Task.Delay(delay, ct), decision).ConfigureAwait(false);
                else if (decision is null)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                continue;
            }
        }
    }

    private async Task HandleAsync(HttpClient http, RemoteConfig config, RemoteMessage message, CancellationToken ct)
    {
        var payload = message.Payload.ValueKind == JsonValueKind.Object
            ? message.Payload
            : default;
        var commandName = ReadString(payload, "command");
        RememberDispatchMode(ReadString(payload, "dispatch_mode"));
        RememberDispatchBusinessDay(payload);
        if (commandName is not ("ks_settlement_upload_series" or "ks_personal_upload_series"))
        {
            await CompleteAsync(http, config, message.Id, "failed", "云帆只执行快手分账命令", "", ct).ConfigureAwait(false);
            return;
        }

        var edition = commandName == "ks_personal_upload_series"
            ? "personal"
            : ReadString(payload, "edition");
        var accountId = ReadString(payload, "account_profile_id");
        if (_viewModel.IsKuaishouDailyUploadLimited(accountId))
        {
            await CompleteAsync(http, config, message.Id, "failed", KuaishouDailyUploadLimit.Detail, KuaishouDailyUploadLimit.FailureKind, ct).ConfigureAwait(false);
            return;
        }
        var assignmentId = ReadLong(payload, "auto_publish_assignment_id");
        if (assignmentId > 0 && DeletedAssignments.Contains(config.ConnectionScope, assignmentId))
            return;
        if (assignmentId > 0 && IsAccountQuotaFull(accountId))
        {
            var title = ReadTitles(payload).FirstOrDefault() ?? "";
            _viewModel.LogKsSettleDispatch($"账号今日上传已达上限，跳过快手分账自动派单：{title}");
            await CompleteAsync(http, config, message.Id, "success", "账号今日上传已达上限，已跳过", "", ct).ConfigureAwait(false);
            return;
        }
        var steps = ReadSteps(payload);
        if (assignmentId > 0)
        {
            if (steps.Count == 0 || steps.Contains("upload_series", StringComparer.OrdinalIgnoreCase))
            {
                var profile = _viewModel.KsSettleRegistrationAccounts().FirstOrDefault(account =>
                    string.Equals(account.Id, accountId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(account.Edition, edition, StringComparison.OrdinalIgnoreCase));
                if (profile is not null && _viewModel.KsSettleLogins.Read(profile.Id, profile.Edition, profile.AuthStatePath) ==
                    KuaishouDispatchLoginState.Expired)
                {
                    await CompleteAsync(http, config, message.Id, "failed", MainWindowViewModel.KsSettleLoginRequired, "account_login", ct).ConfigureAwait(false);
                    return;
                }
            }
            var start = await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post,
                $"/client-api/kuaishou/settlement/auto-publish/assignments/{assignmentId}/start",
                new { }, ct).ConfigureAwait(false);
            if (!start.Ok || !start.CanStart)
            {
                _viewModel.LogKsSettleDispatch($"XINGE 已停止派单 {assignmentId}，跳过执行。");
                return;
            }
        }
        var (assignedTitle, episodes) = ReadAssignedDrama(payload);
        var command = new MainWindowViewModel.KsSettleCommand(
            commandName,
            assignmentId,
            ReadString(payload, "auto_publish_progress_path"),
            accountId,
            edition,
            assignedTitle,
            steps,
            ReadQueueBool(payload, "force_rerun_completed_steps"),
            episodes, config.ConnectionScope, ReadString(payload, "series_id"));
        var result = await _viewModel.ExecuteKsSettlementCommandAsync(
            command,
            (status, step, detail, failure) => ReportAsync(http, config, command, status, step, detail, failure, ct),
            ct).ConfigureAwait(false);
        await CompleteAsync(http, config, message.Id, result.Status, result.Summary, result.FailureKind, ct).ConfigureAwait(false);
        if (result.FailureKind == "queue_busy" || (result.Summary ?? "").Contains("当前已有快手分账队列在执行", StringComparison.Ordinal))
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
    }

    private async Task RecoverAsync(HttpClient http, RemoteConfig config, CancellationToken ct)
    {
        var envelope = await SendAsync<Envelope<OpenList>>(http, config, HttpMethod.Get, "/client-api/kuaishou/settlement/auto-publish/open", null, ct)
            .ConfigureAwait(false);
        if (!envelope.Ok)
            return;
        var items = (envelope.Data?.Items ?? [])
            .Where(item => !DeletedAssignments.Contains(config.ConnectionScope, item.Id))
            .Select(item => new MainWindowViewModel.KsSettleOpenAssignment(
                item.Id, item.Status, item.SeriesId, item.Title, item.AccountProfileId, item.Edition, item.RecoveryCount))
            .ToArray();
        await _viewModel.RecoverKsSettleAssignmentsAsync(
            items,
            (id, status, step, detail) => ReportAsync(http, config, id, status, step, detail, status == "interrupted" ? "interrupted" : "", ct),
            ct, IsAccountQuotaFull).ConfigureAwait(false);
    }

    private static async Task SyncSuccessfulUploadsAsync(HttpClient http, RemoteConfig config, CancellationToken ct)
    {
        var destination = $"{config.BaseUrl}|{config.ClientId}";
        var pending = KuaishouUploadRecordStore.ListPendingUploads(destination, 50, since: config.UploadSince);
        if (pending.Count == 0)
            return;

        var records = pending.Select(item =>
        {
            var record = item.Record;
            var identity = JsonSerializer.Serialize(new[] { record.Edition, record.AccountId, item.ProjectKey, item.Timestamp });
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var seriesId = string.IsNullOrWhiteSpace(item.SourceSeriesId)
                ? TikTokTodayUploadCountService.ReadProjectBookId(record.ProjectDirectory)
                : item.SourceSeriesId;
            return new
            {
                platform = "kuaishou",
                sync_key = $"ks:{key}",
                record_time = record.RecordedAt.ToString("o"),
                upload_status = "success",
                project_name = string.IsNullOrWhiteSpace(record.ProjectName) ? item.ProjectKey : record.ProjectName,
                original_name = record.OriginalTitle,
                new_name = record.NewTitle,
                source_series_id = seriesId,
                episodes = record.EpisodeCount,
                account_profile_id = record.AccountId,
                kuaishou_edition = record.Edition,
                account_profile_name = record.Nickname,
            };
        }).ToArray();
        var response = await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post,
            "/client-api/upload-records/batch", new { records }, ct).ConfigureAwait(false);
        if (response.Ok)
        {
            KuaishouUploadRecordStore.MarkUploadsSynced(destination, pending);
            return;
        }
        if (response.Data.ValueKind == JsonValueKind.Object &&
            response.Data.TryGetProperty("failed_items", out var failures) &&
            failures.ValueKind == JsonValueKind.Array)
        {
            var failed = failures.EnumerateArray().Select(item => (int)ReadLong(item, "index")).ToHashSet();
            if (failed.Count > 0 && failed.All(index => index > 0 && index <= pending.Count))
                KuaishouUploadRecordStore.MarkUploadsSynced(destination, pending.Where((_, index) => !failed.Contains(index + 1)));
        }
        throw new InvalidOperationException("服务端未接收全部快手上传记录");
    }

    private async Task RegisterAsync(HttpClient http, RemoteConfig config, string deviceName, CancellationToken ct)
    {
        var version = typeof(YunfanXingeDispatchService).Assembly.GetName().Version?.ToString() ?? "unknown";
        var machineId = XingeRuntimeConnection.ResolveMachineId(config.SoftwareSession);
        var settings = YunfanClientSettingsRepository.Shared.Load();
        var dramaSource = _dramaSettings?.LoadClientSettings().DramaSourceChain ?? settings.DramaSourceChain ?? "";
        var roster = await Dispatcher.UIThread.InvokeAsync(_viewModel.ReadKsSettleRegistrationRoster,
            DispatcherPriority.Default, ct);
        var accounts = roster.Accounts;
        _registeredAccounts = accounts;
        var loginSnapshots = accounts.Select(account =>
            _viewModel.KsSettleLogins.Capture(account.Id, account.Edition, account.AuthStatePath)).ToArray();
        _viewModel.TrackKuaishouLogins(loginSnapshots, roster.Complete);
        var body = new
        {
            client_id = config.ClientId,
            client_token = config.ClientToken,
            machine_id = machineId,
            device_name = deviceName,
            app_version = $"Yunfan/{version}",
            xinge_managed_dispatch = true,
            ks_settle_video_dedup = true,
            ks_settle_account_roster_complete = roster.Complete,
            workspace_path = accounts.FirstOrDefault()?.Workspace ?? "",
            active_account_profile_id = accounts.FirstOrDefault()?.Id ?? "",
            drama_source = dramaSource,
            project_slot_capacity = QueueProjectSlotCoordinator.NormalizeCapacity(settings.KuaishouGlobalProjectConcurrency.GetValueOrDefault()),
            account_profiles = accounts.Select((account, index) =>
            {
                var snapshot = loginSnapshots[index];
                var state = snapshot.ReportState;
                var ready = state == "verified";
                var profile = new Dictionary<string, object?>
                {
                    ["id"] = account.Id,
                    ["name"] = account.Name,
                    ["auth_ready"] = ready,
                    ["kuaishou_login_state"] = state,
                    ["kuaishou_login_revision"] = snapshot.ReportRevision,
                    ["kuaishou_login_checked_at"] = snapshot.CheckedAt?.ToString("O"),
                    ["is_current"] = false,
                    ["queue_running"] = account.QueueRunning,
                    ["kuaishou_edition"] = account.Edition,
                    ["kuaishou_workspace"] = account.Workspace,
                    ["kuaishou_personal_ready"] = account.Edition == "personal",
                    ["kuaishou_personal_auth_ready"] = account.Edition == "personal" && ready,
                    ["kuaishou_personal_workspace"] = account.Edition == "personal" ? account.Workspace : "",
                };
                if (TryListTodayUploads(account, out var uploads))
                {
                    profile["uploaded_today"] = uploads.Where(item => config.UploadSince is not { } since ||
                        (DateTimeOffset.TryParse(item.CompletedAt, out var uploadedAt) && uploadedAt > since)).Select(item => new
                    {
                        series_id = "",
                        title = item.Title,
                        alias = item.Alias,
                        completed_at = item.CompletedAt,
                    }).ToArray();
                }
                return profile;
            }).ToArray(),
        };
        var envelope = await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post, "/client-api/remote/register", body, ct)
            .ConfigureAwait(false);
        if (!envelope.Ok)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(envelope.Message) ? "register failed" : envelope.Message);
        bool quotaChanged;
        lock (_softwareLoginGate)
        {
            config.RequireCurrentLogin(ct);
            _quotaDispatchIdentity = config.SoftwareSession?.DispatchIdentity;
            quotaChanged = _dispatchQuota.Replace(envelope.QuotaFullAccounts);
        }
        if (quotaChanged)
            QuotaFullAccountsChanged?.Invoke();
        RememberDispatchPause(envelope);
        RememberDispatchMode(envelope.DispatchMode);
    }

    private static bool TryListTodayUploads(
        MainWindowViewModel.KsSettleRegistrationAccount account,
        out IReadOnlyList<KuaishouTodayUploadCounter.TodayUpload> uploads)
    {
        uploads = [];
        try
        {
            var platform = string.Equals(account.Edition, "enterprise", StringComparison.OrdinalIgnoreCase)
                ? PublishPlatform.KuaishouEnterpriseRevenue
                : PublishPlatform.KuaishouPersonalRevenue;
            uploads = KuaishouTodayUploadCounter.ListToday(platform, account.Id);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsAccountQuotaFull(string? accountId) =>
        CanReadDispatchQuota() && _dispatchQuota.IsFull(accountId, DateTimeOffset.UtcNow);

    internal bool IsAccountQuotaFull(string accountId, PublishPlatform platform, DateTimeOffset now) =>
        CanReadDispatchQuota() && _dispatchQuota.IsFull(accountId, now, platform);

    private bool CanReadDispatchQuota() => !_followSoftwareLogin ||
        _quotaDispatchIdentity is { } identity && XingeRuntimeConnection.ReadDispatchSession()?.DispatchIdentity == identity;

    private static async Task<RemoteMessage?> PollAsync(HttpClient http, RemoteConfig config, CancellationToken ct)
    {
        var envelope = await SendAsync<Envelope<RemoteMessage>>(http, config, HttpMethod.Get, "/client-api/remote/poll", null, ct)
            .ConfigureAwait(false);
        if (!envelope.Ok)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(envelope.Message) ? "poll failed" : envelope.Message);
        return envelope.Data is { Id: > 0 } message ? message : null;
    }

    private async Task FlushDeletedAssignmentsAsync(RemoteConfig config, CancellationToken ct)
    {
        try
        {
            var connection = new XingeConnectionCredentials(config.BaseUrl, config.ClientId, config.ClientToken, config.ConnectionScope);
            await DeletedAssignments.FlushAsync(ReleaseHttp, connection, _viewModel.WasKsSettleDeletionCommittedAsync,
                _viewModel.LogKsSettleDispatch, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _viewModel.LogKsSettleDispatch($"XINGE 快手删除派单回报暂未完成：{ex.Message}");
        }
    }

    private async Task ReportAsync(
        HttpClient http,
        RemoteConfig config,
        MainWindowViewModel.KsSettleCommand command,
        string status,
        string step,
        string detail,
        string failureKind,
        CancellationToken ct)
    {
        if (command.AssignmentId <= 0)
            return;
        await ReportAsync(http, config, command.AssignmentId, status, step, detail, failureKind, ct).ConfigureAwait(false);
    }

    private async Task ReportAsync(
        HttpClient http,
        RemoteConfig config,
        long assignmentId,
        string status,
        string step,
        string detail,
        string failureKind,
        CancellationToken ct)
    {
        if (assignmentId <= 0)
            return;
        var path = $"/client-api/kuaishou/settlement/auto-publish/assignments/{assignmentId}/progress";
        var body = new
        {
            client_id = config.ClientId,
            client_token = config.ClientToken,
            status,
            step,
            detail,
            message = detail,
            failure_kind = failureKind,
        };
        string? receiptPath = null;
        if (status == "success")
        {
            try
            {
                var folder = CompletedReceiptDirectory(config);
                Directory.CreateDirectory(folder);
                receiptPath = Path.Combine(folder, $"{assignmentId}.json");
                var temporary = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, JsonSerializer.Serialize(new CompletedAssignment(assignmentId, step, detail)));
                    File.Move(temporary, receiptPath, overwrite: true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _viewModel.LogKsSettleDispatch($"保存快手派单 {assignmentId} 的完成回执失败：{ex.Message}");
            }
        }
        try
        {
            var response = await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post, path, body, ct).ConfigureAwait(false);
            if (!response.Ok)
                throw new InvalidOperationException(response.Message);
            if (status == "running" && step == "upload_series" && response.PlatformQuotaReached)
                throw new KuaishouDailyUploadLimitException();
            if (receiptPath is not null)
                File.Delete(receiptPath);
        }
        catch (Exception ex) when (ex is not KuaishouDailyUploadLimitException &&
            (ex is not OperationCanceledException || !ct.IsCancellationRequested || status == "success"))
        {
            _viewModel.LogKsSettleDispatch($"XINGE 快手派单 {assignmentId} 进度上报失败：{ex.Message}");
        }
    }

    private sealed record CompletedAssignment(long AssignmentId, string Step, string Detail);

    private static string CompletedReceiptDirectory(RemoteConfig config)
    {
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{config.BaseUrl}\n{config.ClientId}")));
        return Path.Combine(PlatformPublisherPaths.DataRoot, "xinge-kuaishou-completed", scope);
    }

    private async Task FlushCompletedAssignmentsAsync(HttpClient http, RemoteConfig config, CancellationToken ct)
    {
        var folder = CompletedReceiptDirectory(config);
        if (!Directory.Exists(folder))
            return;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var receipt = JsonSerializer.Deserialize<CompletedAssignment>(File.ReadAllText(path));
                if (receipt is { AssignmentId: > 0 })
                    await ReportAsync(http, config, receipt.AssignmentId, "success", receipt.Step, receipt.Detail, "", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _viewModel.LogKsSettleDispatch($"读取快手完成回执失败：{ex.Message}");
            }
        }
    }

    private bool IsDispatchPaused => _dispatchPauseDate.Length > 0;

    private void RememberDispatchPause(Envelope<JsonElement> envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.DispatchPauseDate) && string.IsNullOrWhiteSpace(envelope.BusinessDate))
            return;
        var date = string.IsNullOrWhiteSpace(envelope.BusinessDate) ? envelope.DispatchPauseDate : envelope.BusinessDate;
        _dispatchPauseDate = envelope.DispatchPaused ? date : "";
        if (DateOnly.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var day))
            KuaishouDailyUploadLimit.UpdateDispatchBusinessDay(day);
    }

    private static void RememberDispatchBusinessDay(JsonElement payload)
    {
        if (DateOnly.TryParseExact(ReadString(payload, "business_date"), "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var day))
            KuaishouDailyUploadLimit.UpdateDispatchBusinessDay(day, onlyAdvance: true);
    }

    private bool TryReadConfirmItem(RemoteMessage message, out DispatchConfirmItem item)
    {
        item = new DispatchConfirmItem();
        var payload = message.Payload.ValueKind == JsonValueKind.Object ? message.Payload : default;
        var commandName = ReadString(payload, "command");
        if (commandName is not ("ks_settlement_upload_series" or "ks_personal_upload_series"))
            return false;
        var assignmentId = ReadLong(payload, "auto_publish_assignment_id");
        if (assignmentId <= 0)
            return false;
        var profileId = ReadString(payload, "account_profile_id");
        var edition = commandName == "ks_personal_upload_series" ? "personal" : ReadString(payload, "edition");
        var profile = _registeredAccounts.FirstOrDefault(account => account.Id == profileId && account.Edition == edition);
        var (title, episodes) = ReadAssignedDrama(payload);
        var spec = payload.TryGetProperty("series", out var series) && series.ValueKind == JsonValueKind.Array
            ? series.EnumerateArray().FirstOrDefault(entry => entry.ValueKind == JsonValueKind.Object) : default;
        DateOnly? seen = DateOnly.TryParseExact(ReadString(spec, "first_seen_date"), "yyyy-MM-dd", out var date) ? date : null;
        bool? backfill = bool.TryParse(ReadString(spec, "is_backfill"), out var flag) ? flag : null;
        if (backfill is null && seen is { } first && DateOnly.TryParseExact(ReadString(payload, "business_date"), "yyyy-MM-dd", out var day))
            backfill = first < day;
        item = new DispatchConfirmItem
        {
            MessageId = message.Id,
            AssignmentId = assignmentId,
            AccountProfileId = profileId,
            AccountName = profile?.Name ?? ReadString(payload, "account_profile_name"),
            AccountUid = profile?.UserId ?? "",
            Edition = edition,
            Title = title,
            Episodes = episodes,
            CoverUrl = ReadString(spec, "cover_url"),
            FirstSeen = seen,
            Backfill = backfill,
            ConfirmSeconds = (int)ReadLong(payload, "confirm_seconds"),
        };
        return true;
    }

    private async Task<bool> ConsumeConfirmAsync(HttpClient http, RemoteConfig config, CancellationToken ct)
    {
        if (!_confirm.TryConsume(out var decision, out var items, out var uncheckedItems))
            return false;
        if (decision == DispatchConfirmDecision.PauseToday)
        {
            try
            {
                var result = await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post,
                    "/client-api/kuaishou/settlement/auto-publish/pause-day",
                    new { client_id = config.ClientId, client_token = config.ClientToken }, ct).ConfigureAwait(false);
                if (!result.Ok || !result.DispatchPaused)
                    throw new InvalidOperationException("服务端未确认暂停。");
                RememberDispatchPause(result);
                _viewModel.LogKsSettleDispatch("已暂停本机今日快手派单。");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _viewModel.LogKsSettleDispatch($"暂停快手派单失败，拒绝本批：{ex.Message}");
                await DeclineOnceAsync(http, config, items, ct).ConfigureAwait(false);
            }
            finally
            {
                foreach (var item in items)
                    _heldConfirmMessages.Remove(item.MessageId);
            }
            return true;
        }
        var rejected = decision == DispatchConfirmDecision.RejectOnce ? items : uncheckedItems;
        if (rejected.Count > 0)
        {
            await DeclineOnceAsync(http, config, rejected, ct).ConfigureAwait(false);
            foreach (var item in rejected)
                _heldConfirmMessages.Remove(item.MessageId);
        }
        if (decision != DispatchConfirmDecision.RejectOnce)
        {
            foreach (var item in items)
            {
                if (_heldConfirmMessages.Remove(item.MessageId, out var message))
                    await HandleAsync(http, config, message, ct).ConfigureAwait(false);
            }
        }
        return true;
    }

    private async Task DeclineOnceAsync(HttpClient http, RemoteConfig config, IReadOnlyList<DispatchConfirmItem> items, CancellationToken ct)
    {
        var ids = items.Select(item => item.AssignmentId).Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0)
            return;
        try
        {
            var result = await SendAsync<Envelope<JsonElement>>(http, config, HttpMethod.Post,
                "/client-api/kuaishou/settlement/auto-publish/decline",
                new { client_id = config.ClientId, client_token = config.ClientToken, assignment_ids = ids }, ct).ConfigureAwait(false);
            if (!result.Ok)
            {
                _viewModel.LogKsSettleDispatch("服务端未确认拒绝结果，请核对派单记录。");
                return;
            }
            _viewModel.LogKsSettleDispatch($"已拒绝本次快手分账派单 {ids.Length} 部，下次仍会提示。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _viewModel.LogKsSettleDispatch($"拒绝本次快手分账派单失败：{ex.Message}");
        }
    }

    private static async Task CompleteAsync(
        HttpClient http,
        RemoteConfig config,
        long messageId,
        string status,
        string summary,
        string failureKind,
        CancellationToken ct)
    {
        var normalized = (status ?? "").Trim().ToLowerInvariant() switch
        {
            "success" => "success",
            "accepted" => "accepted",
            _ => "failed",
        };
        var body = new
        {
            client_id = config.ClientId,
            client_token = config.ClientToken,
            status = normalized,
            result = new Dictionary<string, object?>
            {
                ["status"] = normalized,
                ["summary_text"] = summary,
                ["failure_kind"] = failureKind,
                ["completed_at"] = DateTimeOffset.Now.ToString("O"),
            },
        };
        var envelope = await SendAsync<Envelope<JsonElement>>(
            http, config, HttpMethod.Post, $"/client-api/remote/messages/{messageId}/complete", body, ct).ConfigureAwait(false);
        if (!envelope.Ok)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(envelope.Message) ? "complete failed" : envelope.Message);
    }

    private static void RememberDispatchMode(string? mode)
    {
        var canonical = QueueProjectSlotCoordinator.NormalizeServerDispatchMode(mode);
        if (canonical.Length > 0 && YunfanClientSettingsRepository.Shared.Load().ServerDispatchMode != canonical)
            YunfanClientSettingsRepository.Shared.Update(settings => settings.ServerDispatchMode = canonical);
    }

    private static async Task ProvisionAsync(RemoteConfig config, CancellationToken ct)
    {
        config.RequireCurrentLogin(ct);
        if (config.SoftwareSession is { } session)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var automatic = await new XingeRemoteAccountService(http)
                .ProvisionFromSoftwareSessionAsync(session, "云帆快手分账", ct, "kuaishou").ConfigureAwait(false);
            config.RequireCurrentLogin(ct);
            config.ClientId = automatic.ClientId;
            config.ClientToken = automatic.ClientToken;
            return;
        }
        var credentials = await XingeRemoteAccountService.ProvisionAsync(config.Settings, ct).ConfigureAwait(false);
        YunfanClientSettingsRepository.Shared.Update(persisted =>
        {
            persisted.XingeClientId = credentials.ClientId;
            persisted.XingeClientToken = credentials.ClientToken;
            persisted.XingeCredentialFingerprint = credentials.CredentialFingerprint;
            if (string.IsNullOrWhiteSpace(persisted.XingeClientName) ||
                persisted.XingeClientName.Contains("tiktok", StringComparison.OrdinalIgnoreCase))
                persisted.XingeClientName = "云帆";
        });
        config.ClientId = credentials.ClientId;
        config.ClientToken = credentials.ClientToken;
    }

    private RemoteConfig ResolveConfig(ClientSettings settings)
    {
        if (!_followSoftwareLogin) return RemoteConfig.From(settings);
        var session = XingeRuntimeConnection.ReadDispatchSession();
        if (session is null)
        {
            _softwareConfig = null;
            return RemoteConfig.FromSoftware(null);
        }
        if (_softwareConfig?.SoftwareSession?.SessionKey != session.SessionKey)
            _softwareConfig = RemoteConfig.FromSoftware(session);
        return _softwareConfig!;
    }

    private static async Task<T> SendAsync<T>(
        HttpClient http,
        RemoteConfig config,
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
            request.Content = JsonContent.Create(body, options: JsonOptions);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        config.RequireCurrentLogin(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {Trim(text)}");
        return JsonSerializer.Deserialize<T>(text, JsonOptions) ?? throw new InvalidOperationException("empty response");
    }

    private static string ReadString(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString()
            : "";

    private static long ReadLong(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        return long.TryParse(value.ToString(), out var parsed) ? parsed : 0;
    }

    private static (string Title, int Episodes) ReadAssignedDrama(JsonElement payload)
    {
        var title = ReadTitles(payload).FirstOrDefault() ?? "";
        if (payload.TryGetProperty("series", out var series) && series.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in series.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var name = ReadString(item, "title");
                var episodeCount = ReadLong(item, "episode_cnt");
                return (string.IsNullOrWhiteSpace(name) ? title : name, episodeCount is > 0 and <= int.MaxValue ? (int)episodeCount : 0);
            }
        }
        return (title, 0);
    }

    private static IReadOnlyList<string> ReadTitles(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("titles", out var value) || value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToArray();
    }

    private static bool ReadQueueBool(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("queue_options", out var options) || options.ValueKind != JsonValueKind.Object)
            return false;
        if (!options.TryGetProperty(name, out var value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetInt64(out var number) && number != 0,
            JsonValueKind.String => string.Equals(value.GetString(), "true", StringComparison.OrdinalIgnoreCase) || value.GetString() == "1",
            _ => false,
        };
    }

    private static IReadOnlyList<string> ReadSteps(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("enabled_steps", out var value) || value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return value.EnumerateArray()
            .Select(item => item.GetString() ?? "")
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToArray();
    }

    private static string Trim(string text) =>
        text.Length <= 180 ? text : text[..180];

    private sealed class RemoteConfig
    {
        public ClientSettings Settings { get; private set; } = new();
        public string BaseUrl { get; private set; } = "";
        public string ClientId { get; set; } = "";
        public string ClientToken { get; set; } = "";
        public XingeSoftwareSession? SoftwareSession { get; private set; }
        public DateTimeOffset? UploadSince { get; set; }
        public string ConnectionScope => XingeRuntimeConnection.ScopeForClient(BaseUrl, ClientId);
        public TimeSpan PollInterval { get; private set; } = TimeSpan.FromSeconds(3);
        public bool NeedsProvisioning => SoftwareSession is not null ? ClientId.Length == 0 || ClientToken.Length == 0 :
            XingeRemoteAccountService.NeedsProvisioning(Settings);
        public bool IsReady => BaseUrl.Length > 0 && (SoftwareSession is not null || ClientId.Length > 0 && ClientToken.Length > 0 || XingeRemoteAccountService.HasPasswordCredentials(Settings));
        public bool IsCurrentLogin => SoftwareSession is null ||
            XingeRuntimeConnection.ReadDispatchSession()?.DispatchIdentity == SoftwareSession.DispatchIdentity;

        public void RequireCurrentLogin(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentLogin)
                throw new OperationCanceledException("软件登录已变化");
        }

        public static RemoteConfig FromSoftware(XingeSoftwareSession? session) => new() { SoftwareSession = session, BaseUrl = session?.BaseUrl ?? "" };

        public static RemoteConfig From(ClientSettings settings)
        {
            var raw = string.IsNullOrWhiteSpace(settings.XingeServerUrl) ? settings.AuthServerUrl : settings.XingeServerUrl;
            var text = (raw ?? "").Trim().TrimEnd('/');
            if (text.Length > 0 && !text.Contains("://", StringComparison.Ordinal))
                text = "http://" + text;
            var seconds = Math.Clamp(settings.XingePollIntervalSeconds <= 0 ? 3 : settings.XingePollIntervalSeconds, 1, 60);
            return new RemoteConfig
            {
                Settings = settings,
                BaseUrl = text,
                ClientId = settings.XingeClientId?.Trim() ?? "",
                ClientToken = settings.XingeClientToken?.Trim() ?? "",
                PollInterval = TimeSpan.FromSeconds(seconds),
            };
        }
    }

    private sealed class Envelope<T>
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }
        [JsonPropertyName("message")]
        public string Message { get; set; } = "";
        [JsonPropertyName("data")]
        public T? Data { get; set; }

        [JsonPropertyName("quota_full_accounts")]
        public List<KuaishouDispatchQuota.Account>? QuotaFullAccounts { get; set; }

        [JsonPropertyName("can_start")]
        public bool CanStart { get; set; }
        [JsonPropertyName("platform_quota_reached")]
        public bool PlatformQuotaReached { get; set; }

        [JsonPropertyName("dispatch_paused")]
        public bool DispatchPaused { get; set; }

        [JsonPropertyName("dispatch_pause_date")]
        public string DispatchPauseDate { get; set; } = "";

        [JsonPropertyName("business_date")]
        public string BusinessDate { get; set; } = "";

        [JsonPropertyName("dispatch_mode")]
        public string DispatchMode { get; set; } = "";
    }

    private sealed class RemoteMessage
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }
        [JsonPropertyName("message_type")]
        public string MessageType { get; set; } = "";
        [JsonPropertyName("payload")]
        public JsonElement Payload { get; set; }
    }

    private sealed class OpenList
    {
        [JsonPropertyName("items")]
        public List<OpenItem> Items { get; set; } = [];
    }

    private sealed class OpenItem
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
        [JsonPropertyName("edition")]
        public string Edition { get; set; } = "";
        [JsonPropertyName("recovery_count")]
        public int RecoveryCount { get; set; }
    }
}
