using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace PublisherShared.Licensing;

public class LicenseServiceException : Exception
{
    public LicenseServiceException(string message) : base(message) { }
}

public class LicenseNetworkException : LicenseServiceException
{
    public LicenseNetworkException(string message) : base(message) { }
}

public class LicenseRejectedException : LicenseServiceException
{
    public LicenseRejectedException(string message) : base(message) { }
}

public static class LicenseAuthService
{
    public static string AppName { get; private set; } = "TikTok 短剧上传助手";
    public static string AppVersion { get; private set; } = "0.1.0";
    public static string DeviceName { get; private set; } = "TikTok Uploader Desktop";
    public static TimeSpan OnlineVerificationInterval { get; } = TimeSpan.FromMinutes(10);
    public static int VerifyIntervalMinutes => (int)OnlineVerificationInterval.TotalMinutes;

    public static void UseProduct(string appName, string deviceName, string? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(appName))
            throw new ArgumentException("应用名不能为空。", nameof(appName));
        AppName = appName.Trim();
        if (!string.IsNullOrWhiteSpace(deviceName))
            DeviceName = deviceName.Trim();
        if (!string.IsNullOrWhiteSpace(appVersion))
            AppVersion = appVersion.Trim();
    }

    public static string AccountApiPrefix { get; private set; } = "tt";

    public static void UseAccountApi(string prefix)
    {
        var value = (prefix ?? "").Trim().Trim('/');
        if (value.Length == 0 || value.Contains('/'))
            throw new ArgumentException("授权接口前缀无效。", nameof(prefix));
        AccountApiPrefix = value;
    }
    public const int NetworkRetryAttempts = 3;

    private static readonly HttpClient Http = LicenseServerTrust.CreateHttpClient(TimeSpan.FromSeconds(20));
    private static readonly SemaphoreSlim SessionOperations = new(1, 1);
    private static readonly TimeSpan[] NetworkRetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
    ];

    public static bool ShouldVerify(LicenseState state)
    {
        if (string.IsNullOrWhiteSpace(state.LastVerifiedAt))
            return true;
        return !DateTimeOffset.TryParse(state.LastVerifiedAt, out var verified)
               || DateTimeOffset.Now >= verified.Add(OnlineVerificationInterval);
    }

    public static bool IsAllowedOnThisMachine(LicenseState state)
    {
        var machineId = MachineFingerprintHelper.GetMachineFingerprint();
        var legacy = MachineFingerprintHelper.GetMachineFingerprintLegacy();
        return string.Equals(state.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
               || string.Equals(state.MachineId, legacy, StringComparison.OrdinalIgnoreCase);
    }

    public static LicenseState? LoadUsableState(
        string? serverUrl,
        bool verifyIfDue = true,
        bool forceVerify = false)
    {
        var state = LicenseStore.Load();
        if (!state.IsActivated() || !IsAllowedOnThisMachine(state) || state.IsExpired() ||
            !LicenseServerTrust.MatchesSession(FirstNonEmpty(serverUrl, state.ServerUrl), state))
            return null;

        if (!forceVerify && (!verifyIfDue || !ShouldVerify(state)))
            return state;

        try
        {
            return VerifyState(state, serverUrl);
        }
        catch (LicenseNetworkException)
        {
            return null;
        }
        catch (LicenseServiceException)
        {
            return null;
        }
    }

    public static Task<LicenseState> LoginAsync(
        string serverUrl, string account, string password, CancellationToken ct = default) =>
        LoginAtSelectedServerAsync(LicenseServerTrust.RequireOrigin(serverUrl), account, password, ct);

    public static Task<LicenseState> LoginAtSelectedServerAsync(
        string serverUrl,
        string account,
        string password,
        CancellationToken ct = default,
        Func<LicenseState, bool>? saveImmediately = null) =>
        RunSessionOperationAsync(async () =>
    {
        var previousState = LicenseStore.Load();
        if (!LicenseServerTrust.TryNormalizeServer(serverUrl, out var baseUrl))
            throw new LicenseServiceException("请填写有效的 HTTPS 服务器地址。");
        var machineId = MachineFingerprintHelper.GetMachineFingerprint();
        using var client = LicenseServerTrust.CreateLoginClient(baseUrl);
        var state = await LoginCoreAsync(baseUrl, account, password, machineId, ct, client);
        state.CustomServerConfirmed = !LicenseServerTrust.IsTrustedOrigin(baseUrl);
        await ApplyVerifiedLoginAsync(previousState, state, saveImmediately, LogoutStateAsync, LicenseStore.Save, ct);
        return state;
    }, ct);

    internal static async Task ApplyVerifiedLoginAsync(LicenseState previous, LicenseState verified,
        Func<LicenseState, bool>? saveImmediately, Func<LicenseState, CancellationToken, Task> revoke,
        Action<LicenseState> save, CancellationToken ct)
    {
        // A different workspace must not replace the running session until shutdown succeeds.
        if (saveImmediately != null && !saveImmediately(verified)) return;
        if (previous.IsActivated() && !IsSameLoginScope(previous, verified))
            await revoke(previous, ct);
        save(verified);
    }

    public static Task<LicenseState> LoginWithLicenseCodeAsync(
        string serverUrl,
        string account,
        string password,
        string licenseCode,
        CancellationToken ct = default) =>
        RunSessionOperationAsync(async () =>
    {
        var code = (licenseCode ?? "").Trim();
        if (code.Length == 0)
            throw new LicenseServiceException("请输入授权码");

        var previousState = LicenseStore.Load();
        var baseUrl = LicenseServerTrust.RequireOrigin(serverUrl);
        var machineId = MachineFingerprintHelper.GetMachineFingerprint();
        var state = await LoginCoreAsync(baseUrl, account, password, machineId, ct);
        var proof = await ActivateLicenseCoreAsync(baseUrl, code, machineId, ct);
        state.BoundLicenseKey = code;
        state.BoundLicenseToken = proof.Token;
        state.BoundLicenseExpiresAt = proof.ExpiresAt;
        if (previousState.IsActivated() && !IsSameLoginScope(previousState, state))
            await LogoutStateAsync(previousState, ct);
        LicenseStore.Save(state);
        return state;
    }, ct);

    public static LicenseState VerifyRegistrationLicense(
        LicenseState state,
        string? serverUrl,
        CancellationToken ct = default) =>
        RunSessionOperationAsync(() =>
    {
        var verified = VerifyStateCore(state, serverUrl, ct);
        VerifyBoundLicense(verified, ct);
        return Task.FromResult(verified);
    }, ct).GetAwaiter().GetResult();

    public static LicenseState VerifyState(
        LicenseState state,
        string? serverUrl,
        CancellationToken ct = default) =>
        RunSessionOperationAsync(() => Task.FromResult(VerifyStateCore(state, serverUrl, ct)), ct)
            .GetAwaiter().GetResult();

    private static LicenseState VerifyStateCore(LicenseState expected, string? serverUrl, CancellationToken ct)
    {
        var state = LicenseStore.Load();
        if (!state.IsActivated() || !IsSameLoginScope(expected, state))
            throw new LicenseServiceException("软件登录已变化，请重新校验");
        if (!LicenseServerTrust.MatchesSession(FirstNonEmpty(serverUrl, state.ServerUrl), state))
            throw new LicenseServiceException("授权服务器已变更，请重新登录。");
        var baseUrl = CleanBaseUrl(state.ServerUrl);
        if (!state.IsActivated())
            throw new LicenseServiceException("当前没有可校验的登录信息");

        var machineId = string.IsNullOrWhiteSpace(state.MachineId)
            ? MachineFingerprintHelper.GetMachineFingerprint()
            : state.MachineId.Trim();
        try
        {
            var verified = ShouldRotateAccessToken(state, DateTimeOffset.UtcNow)
                ? RefreshState(state, baseUrl, machineId, ct)
                : VerifyByToken(state, baseUrl, machineId, ct);
            return ApplyVerification(state, verified);
        }
        catch (LicenseRejectedException)
        {
            LicenseStore.TryApplyVerification(state, updated: null);
            throw;
        }
    }

    internal static bool ShouldRotateAccessToken(LicenseState state, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(state.RefreshToken) &&
        (!string.IsNullOrWhiteSpace(state.RefreshRequestId) ||
         state.AccessExpiresAt <= now.AddMinutes(5).ToUnixTimeSeconds());

    private static LicenseState ApplyVerification(LicenseState previous, LicenseState verified)
    {
        if (!LicenseStore.TryApplyVerification(previous, verified))
            throw new LicenseServiceException("软件登录已变化，请重新校验");
        return verified;
    }

    public static Task LogoutAsync(CancellationToken ct = default) =>
        LogoutAsync(LicenseStore.Load, LogoutStateAsync, LicenseStore.Clear, ct);

    internal static Task LogoutAsync(
        Func<LicenseState> load, Func<LicenseState, CancellationToken, Task> revoke,
        Action clear, CancellationToken ct) =>
        RunSessionOperationAsync(async () =>
    {
        var state = load();
        if (state.IsActivated())
            await revoke(state, ct).ConfigureAwait(false);
        clear();
        return true;
    }, ct);

    internal static async Task<T> RunSessionOperationAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        await SessionOperations.WaitAsync(ct).ConfigureAwait(false);
        try { return await operation().ConfigureAwait(false); }
        finally { SessionOperations.Release(); }
    }

    public static async Task RevokeInactiveSessionAsync(LicenseState state, CancellationToken ct)
    {
        var active = LicenseStore.Load();
        if (state.IsActivated() && (!active.IsActivated() || !IsSameLoginScope(active, state)))
            await LogoutStateAsync(state, ct).ConfigureAwait(false);
    }

    private static async Task LogoutStateAsync(LicenseState state, CancellationToken ct)
    {
        if (!LicenseServerTrust.MatchesSession(state.ServerUrl, state))
            return;
        var baseUrl = CleanBaseUrl(state.ServerUrl);

        try
        {
            var body = string.IsNullOrWhiteSpace(state.RefreshToken)
                ? new Dictionary<string, object?>
                {
                    ["machine_id"] = state.MachineId.Trim(),
                    ["token"] = state.Token.Trim(),
                }
                : new Dictionary<string, object?>
                {
                    ["machine_id"] = state.MachineId.Trim(),
                    ["refresh_token"] = state.RefreshToken,
                    ["request_id"] = state.RefreshRequestId,
                };
            var payload = await PostJsonAsync(AccountEndpoint(baseUrl, "logout"), body, ct);
            EnsureSuccess(payload);
        }
        catch (LicenseRejectedException)
        {
            // An already revoked/expired token is an idempotent logged-out state.
        }
    }

    internal static bool IsSameLoginScope(LicenseState left, LicenseState right) =>
        string.Equals(CleanBaseUrl(left.ServerUrl), CleanBaseUrl(right.ServerUrl), StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.MachineId?.Trim(), right.MachineId?.Trim(), StringComparison.OrdinalIgnoreCase)
        && LoginIdentities(left).Any(leftValue =>
            LoginIdentities(right).Contains(leftValue, StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<string> LoginIdentities(LicenseState state) =>
        new[] { state.AccountUsername, state.Email, state.LicenseKey }
            .Select(value => value?.Trim() ?? "")
            .Where(value => value.Length > 0);

    private static async Task<LicenseState> LoginCoreAsync(
        string baseUrl,
        string account,
        string password,
        string machineId,
        CancellationToken ct, HttpClient? loginClient = null)
    {
        if (baseUrl.Length == 0)
            throw new LicenseServiceException("请先填写授权服务地址");
        if (string.IsNullOrWhiteSpace(account))
            throw new LicenseServiceException("请输入用户名或邮箱");
        if (string.IsNullOrEmpty(password))
            throw new LicenseServiceException("请输入密码");

        var payload = await PostJsonAsync(
            AccountEndpoint(baseUrl, "login"),
            new Dictionary<string, object?>
            {
                ["account"] = account.Trim(),
                ["password"] = password,
                ["machine_id"] = machineId,
                ["device_name"] = DeviceName,
                ["app_name"] = AppName,
                ["app_version"] = AppVersion,
                ["session_protocol"] = 2,
            },
            ct, loginClient);

        var result = EnsureSuccess(payload);
        return BuildState(result, machineId, baseUrl);
    }

    private static async Task<LicenseState> ActivateLicenseCoreAsync(
        string baseUrl,
        string licenseCode,
        string machineId,
        CancellationToken ct)
    {
        if (baseUrl.Length == 0)
            throw new LicenseServiceException("请先填写授权服务地址");

        var payload = await PostJsonAsync(
            $"{baseUrl}/license/activate",
            new Dictionary<string, object?>
            {
                ["license_key"] = licenseCode,
                ["machine_id"] = machineId,
                ["app_name"] = AppName,
                ["app_version"] = AppVersion,
            },
            ct);
        return BuildState(EnsureSuccess(payload), machineId, baseUrl);
    }

    private static void VerifyBoundLicense(LicenseState state, CancellationToken ct)
    {
        var code = (state.BoundLicenseKey ?? "").Trim();
        if (code.Length == 0)
            throw new LicenseRejectedException("缺少授权码，请重新登录");

        var baseUrl = LicenseServerTrust.RequireOrigin(state.ServerUrl);
        var machineId = (state.MachineId ?? "").Trim();
        var payload = PostJsonAsync(
            $"{baseUrl}/license/verify",
            new Dictionary<string, object?>
            {
                ["license_key"] = code,
                ["machine_id"] = machineId,
                ["token"] = state.BoundLicenseToken ?? "",
                ["app_name"] = AppName,
                ["app_version"] = AppVersion,
            },
            ct).GetAwaiter().GetResult();
        var result = EnsureSuccess(payload);
        var token = ReadString(result, "token") ?? state.BoundLicenseToken ?? "";
        var ticket = ReadString(result, "authorization_ticket")
                     ?? throw new LicenseRejectedException("授权服务器未返回签名票据");
        var claims = LicenseTicketVerifier.VerifyFresh(ticket, machineId, token, AppName, AppVersion);
        state.BoundLicenseToken = token;
        state.BoundLicenseExpiresAt = claims.AccountExpiresAt;
        if (new LicenseState { ExpiresAt = claims.AccountExpiresAt }.IsExpired())
            throw new LicenseRejectedException("授权码已过期");
    }

    private static LicenseState VerifyByToken(
        LicenseState state,
        string baseUrl,
        string machineId,
        CancellationToken ct)
    {
        var account = FirstNonEmpty(state.AccountUsername, state.LicenseKey);
        if (string.IsNullOrWhiteSpace(account))
            throw new LicenseServiceException("当前没有可校验的登录信息");

        var payload = PostJsonAsync(
            AccountEndpoint(baseUrl, "verify"),
            new Dictionary<string, object?>
            {
                ["account"] = account,
                ["machine_id"] = machineId,
                ["token"] = state.Token,
                ["device_name"] = DeviceName,
                ["app_name"] = AppName,
                ["app_version"] = AppVersion,
            },
            ct).GetAwaiter().GetResult();

        var result = EnsureSuccess(payload);
        return BuildState(result, machineId, baseUrl, state);
    }

    private static LicenseState RefreshState(LicenseState state, string baseUrl, string machineId, CancellationToken ct)
    {
        var pending = LicenseStore.PrepareRefresh(state, AppVersion);
        var payload = PostJsonAsync(
            AccountEndpoint(baseUrl, "refresh"),
            new Dictionary<string, object?>
            {
                ["refresh_token"] = pending.RefreshToken,
                ["request_id"] = pending.RefreshRequestId,
                ["machine_id"] = machineId,
                ["app_name"] = AppName,
                ["app_version"] = pending.RefreshAppVersion,
            }, ct).GetAwaiter().GetResult();
        var result = EnsureSuccess(payload);
        if (string.IsNullOrWhiteSpace(ReadString(result, "refresh_token")) ||
            string.Equals(ReadString(result, "refresh_token"), pending.RefreshToken, StringComparison.Ordinal))
            throw new LicenseRejectedException("授权服务器未返回更新后的刷新凭证");
        return BuildState(result, machineId, baseUrl, state, pending.RefreshAppVersion);
    }

    private static LicenseState BuildState(
        Dictionary<string, JsonElement> payload,
        string machineId,
        string serverUrl,
        LicenseState? current = null,
        string? ticketAppVersion = null)
    {
        var baseState = current ?? new LicenseState();
        var now = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        var token = ReadString(payload, "token") ?? baseState.Token;
        var ticket = ReadString(payload, "authorization_ticket")
                     ?? throw new LicenseRejectedException("授权服务器未返回签名票据");
        var claims = LicenseTicketVerifier.VerifyFresh(
            ticket,
            machineId,
            token,
            AppName,
            ticketAppVersion ?? AppVersion);
        return new LicenseState
        {
            LicenseKey = claims.Subject,
            LicenseKeyMasked = ReadString(payload, "license_key_masked") ?? LicenseStore.MaskLicenseKey(claims.Subject),
            AccountUsername = claims.Subject,
            Email = claims.Email,
            MachineId = claims.MachineId,
            Token = token,
            RefreshToken = ReadString(payload, "refresh_token") ?? baseState.RefreshToken,
            AccessExpiresAt = payload.TryGetValue("access_expires_at", out var expiry) &&
                expiry.ValueKind == JsonValueKind.Number && expiry.TryGetInt64(out var seconds) ? seconds : baseState.AccessExpiresAt,
            AuthorizationTicket = ticket,
            ActivatedAt = ReadString(payload, "activated_at") ?? baseState.ActivatedAt ?? now,
            LastVerifiedAt = claims.VerifiedAt,
            ExpiresAt = claims.AccountExpiresAt,
            Edition = claims.Edition,
            Licensee = claims.Licensee,
            ServerUrl = serverUrl,
            CustomServerConfirmed = baseState.CustomServerConfirmed,
            ServerKind = ReadString(payload, "server_kind") ?? "",
            XingeRemoteDispatch = payload.TryGetValue("xinge_remote_dispatch", out var dispatch) && dispatch.ValueKind == JsonValueKind.True,
            BoundLicenseKey = baseState.BoundLicenseKey,
            BoundLicenseToken = baseState.BoundLicenseToken,
            BoundLicenseExpiresAt = baseState.BoundLicenseExpiresAt,
        };
    }

    private static async Task<Dictionary<string, JsonElement>> PostJsonAsync(
        string url,
        Dictionary<string, object?> body,
        CancellationToken ct, HttpClient? loginClient = null)
    {
        for (var attempt = 1; attempt <= NetworkRetryAttempts; attempt++)
        {
            try
            {
                using var response = await (loginClient ?? Http).PostAsJsonAsync(url, body, ct);
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new LicenseServiceException("授权服务器返回跳转，已停止发送授权请求。");
                var raw = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    var message = $"授权服务返回错误：{StringifyError(raw)}";
                    if (IsTransientStatusCode(response.StatusCode))
                    {
                        if (attempt < NetworkRetryAttempts)
                        {
                            await DelayBeforeRetryAsync(attempt, ct);
                            continue;
                        }

                        throw new LicenseNetworkException($"{message}（已重试 {NetworkRetryAttempts} 次）");
                    }

                    if ((int)response.StatusCode is >= 400 and < 500)
                        throw new LicenseRejectedException(message);
                    throw new LicenseServiceException(message);
                }

                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new LicenseServiceException("授权服务返回格式错误");
                return doc.RootElement.EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
            }
            catch (LicenseNetworkException) when (attempt < NetworkRetryAttempts)
            {
                await DelayBeforeRetryAsync(attempt, ct);
            }
            catch (LicenseServiceException)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                if (attempt < NetworkRetryAttempts)
                {
                    await DelayBeforeRetryAsync(attempt, ct);
                    continue;
                }

                throw new LicenseNetworkException($"网络连接授权服务失败：{ex.Message}（已重试 {NetworkRetryAttempts} 次）");
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                if (attempt < NetworkRetryAttempts)
                {
                    await DelayBeforeRetryAsync(attempt, ct);
                    continue;
                }

                throw new LicenseNetworkException($"连接授权服务超时：{ex.Message}（已重试 {NetworkRetryAttempts} 次）");
            }
            catch (JsonException ex)
            {
                throw new LicenseServiceException($"授权服务返回了无法解析的 JSON：{ex.Message}");
            }
            catch (Exception ex) when (ex is UriFormatException or InvalidOperationException)
            {
                throw new LicenseNetworkException($"连接授权服务异常：{ex.Message}");
            }
        }

        throw new LicenseNetworkException($"连接授权服务失败（已重试 {NetworkRetryAttempts} 次）");
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    private static Task DelayBeforeRetryAsync(int failedAttempt, CancellationToken ct)
    {
        var index = Math.Clamp(failedAttempt - 1, 0, NetworkRetryDelays.Length - 1);
        return Task.Delay(NetworkRetryDelays[index], ct);
    }

    private static Dictionary<string, JsonElement> EnsureSuccess(Dictionary<string, JsonElement> data)
    {
        if (data.TryGetValue("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            throw new LicenseRejectedException(StringifyError(data));
        if (data.TryGetValue("success", out var success) && success.ValueKind == JsonValueKind.False)
            throw new LicenseRejectedException(StringifyError(data));

        foreach (var key in new[] { "data", "result", "license" })
        {
            if (data.TryGetValue(key, out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                return nested.EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
            }
        }

        return data;
    }

    private static string StringifyError(object raw)
    {
        if (raw is Dictionary<string, JsonElement> dict)
        {
            foreach (var key in new[] { "message", "error" })
            {
                if (dict.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString() ?? "";
            }
        }

        if (raw is string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0)
                return trimmed;
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var parsed = doc.RootElement.EnumerateObject()
                        .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
                    return StringifyError(parsed);
                }
            }
            catch
            {
                // Raw service text is still useful to show.
            }

            return trimmed;
        }

        return raw.ToString() ?? "授权服务返回错误";
    }

    private static string? ReadString(Dictionary<string, JsonElement> payload, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (payload.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }

        return null;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim() ?? "")
            .FirstOrDefault(value => value.Length > 0) ?? "";

    private static string CleanBaseUrl(string? serverUrl) =>
        (serverUrl ?? "").Trim().TrimEnd('/');

    private static string AccountEndpoint(string baseUrl, string action) =>
        $"{baseUrl}/{AccountApiPrefix}/account/{action}";
}
