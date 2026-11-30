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
    public const int VerifyIntervalHours = 1;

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

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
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
               || DateTimeOffset.Now >= verified.AddHours(VerifyIntervalHours);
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
        bool forceVerify = false,
        string? account = null,
        string? password = null)
    {
        var state = LicenseStore.Load();
        if (!state.IsActivated() || !IsAllowedOnThisMachine(state) || state.IsExpired())
            return null;

        if (!forceVerify && (!verifyIfDue || !ShouldVerify(state)))
            return state;

        try
        {
            return VerifyStateWithCredentials(state, serverUrl, account, password);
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

    public static async Task<LicenseState> LoginAsync(
        string serverUrl,
        string account,
        string password,
        CancellationToken ct = default)
    {
        var previousState = LicenseStore.Load();
        var baseUrl = CleanBaseUrl(serverUrl);
        var machineId = MachineFingerprintHelper.GetMachineFingerprint();
        var state = await LoginCoreAsync(baseUrl, account, password, machineId, ct);
        if (previousState.IsActivated() && !IsSameLoginScope(previousState, state))
            await LogoutStateAsync(previousState, ct);
        LicenseStore.Save(state);
        return state;
    }

    public static async Task<LicenseState> LoginWithLicenseCodeAsync(
        string serverUrl,
        string account,
        string password,
        string licenseCode,
        CancellationToken ct = default)
    {
        var code = (licenseCode ?? "").Trim();
        if (code.Length == 0)
            throw new LicenseServiceException("请输入授权码");

        var previousState = LicenseStore.Load();
        var baseUrl = CleanBaseUrl(serverUrl);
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
    }

    public static LicenseState VerifyRegistrationLicense(
        LicenseState state,
        string? serverUrl,
        string? account,
        string? password,
        CancellationToken ct = default)
    {
        var verified = VerifyStateWithCredentials(state, serverUrl, account, password, ct);
        VerifyBoundLicense(verified, ct);
        LicenseStore.Save(verified);
        return verified;
    }

    public static LicenseState VerifyState(LicenseState state, string? serverUrl, CancellationToken ct = default) =>
        VerifyStateWithCredentials(state, serverUrl, account: null, password: null, ct);

    public static LicenseState VerifyStateWithCredentials(
        LicenseState state,
        string? serverUrl,
        string? account,
        string? password,
        CancellationToken ct = default)
    {
        var baseUrl = CleanBaseUrl(FirstNonEmpty(serverUrl, state.ServerUrl));
        if (baseUrl.Length == 0)
            throw new LicenseServiceException("未配置授权服务地址");
        if (!state.IsActivated())
            throw new LicenseServiceException("当前没有可校验的登录信息");

        var machineId = string.IsNullOrWhiteSpace(state.MachineId)
            ? MachineFingerprintHelper.GetMachineFingerprint()
            : state.MachineId.Trim();
        var loginAccount = FirstNonEmpty(account, state.AccountUsername, state.Email, state.LicenseKey);

        if (!string.IsNullOrWhiteSpace(loginAccount) && !string.IsNullOrEmpty(password))
        {
            LicenseState? loginState = null;
            try
            {
                loginState = LoginCoreAsync(baseUrl, loginAccount, password!, machineId, ct)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (LicenseNetworkException)
            {
                throw;
            }
            catch (LicenseServiceException)
            {
                // Python 逻辑：保存态已激活时，账号密码登录失败后降级为 token 校验。
            }
            if (loginState is not null)
            {
                loginState.BoundLicenseKey = state.BoundLicenseKey;
                loginState.BoundLicenseToken = state.BoundLicenseToken;
                loginState.BoundLicenseExpiresAt = state.BoundLicenseExpiresAt;
                return ApplyVerification(state, loginState);
            }
        }

        try
        {
            var verified = VerifyByToken(state, baseUrl, machineId, ct);
            return ApplyVerification(state, verified);
        }
        catch (LicenseRejectedException)
        {
            LicenseStore.TryApplyVerification(state, updated: null);
            throw;
        }
    }

    private static LicenseState ApplyVerification(LicenseState previous, LicenseState verified)
    {
        if (!LicenseStore.TryApplyVerification(previous, verified))
            throw new LicenseServiceException("软件登录已变化，请重新校验");
        return verified;
    }

    public static async Task LogoutAsync(CancellationToken ct = default)
    {
        var state = LicenseStore.Load();
        if (state.IsActivated())
            await LogoutStateAsync(state, ct);
        LicenseStore.Clear();
    }

    private static async Task LogoutStateAsync(LicenseState state, CancellationToken ct)
    {
        var baseUrl = CleanBaseUrl(state.ServerUrl);
        if (baseUrl.Length == 0)
            throw new LicenseServiceException("旧登录缺少授权服务地址，无法安全退出");

        try
        {
            var payload = await PostJsonAsync(
                AccountEndpoint(baseUrl, "logout"),
                new Dictionary<string, object?>
                {
                    ["machine_id"] = state.MachineId.Trim(),
                    ["token"] = state.Token.Trim(),
                },
                ct);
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
        CancellationToken ct)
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
            },
            ct);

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

        var baseUrl = CleanBaseUrl(state.ServerUrl);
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

    private static LicenseState BuildState(
        Dictionary<string, JsonElement> payload,
        string machineId,
        string serverUrl,
        LicenseState? current = null)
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
            AppVersion);
        return new LicenseState
        {
            LicenseKey = claims.Subject,
            LicenseKeyMasked = ReadString(payload, "license_key_masked") ?? LicenseStore.MaskLicenseKey(claims.Subject),
            AccountUsername = claims.Subject,
            Email = claims.Email,
            MachineId = claims.MachineId,
            Token = token,
            AuthorizationTicket = ticket,
            ActivatedAt = ReadString(payload, "activated_at") ?? baseState.ActivatedAt ?? now,
            LastVerifiedAt = claims.VerifiedAt,
            ExpiresAt = claims.AccountExpiresAt,
            Edition = claims.Edition,
            Licensee = claims.Licensee,
            ServerUrl = serverUrl,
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
        CancellationToken ct)
    {
        for (var attempt = 1; attempt <= NetworkRetryAttempts; attempt++)
        {
            try
            {
                using var response = await Http.PostAsJsonAsync(url, body, ct);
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
