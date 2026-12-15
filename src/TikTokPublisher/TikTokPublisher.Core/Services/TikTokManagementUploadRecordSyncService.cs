using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;

namespace TikTokPublisher.Core.Services;

public sealed record TikTokManagementUploadRecordSyncResult(bool Ok, string Message);
public sealed record TikTokManagementDuplicateCheckResult(
    bool Ok,
    string Message,
    IReadOnlySet<string> Duplicates);

/// <summary>同步 TikTok 上传记录到短剧管理系统；接口契约对齐 Python management_upload_record_sync_service。</summary>
public static partial class TikTokManagementUploadRecordSyncService
{
    private const string Platform = "tt";
    internal const string AccountDedupScope = "tiktok_username";
    private const string MissingLoginUsernameMessage = "缺少 TikTok 登录用户名，请在该账号的「发布配置」中填写登录邮箱或用户名";
    private static readonly object PendingFileLock = new();
    private static readonly SemaphoreSlim PendingSyncGate = new(1, 1);
    private static CancellationTokenSource? _retryStop;
    private static Task? _retryWorker;
    private static readonly HttpClient Http = LicenseServerTrust.CreateHttpClient(TimeSpan.FromSeconds(20));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static async Task<TikTokManagementUploadRecordSyncResult> SyncUploadRecordAsync(
        QueueProjectItem item,
        TikTokAccountProfile? account,
        CancellationToken ct)
    {
        var target = ReadUploadSyncTarget();
        if (target.BaseUrl.Length == 0 || target.Account.Length == 0)
            return new(false, "管理系统或授权账号未配置，无法保存待同步记录");

        var record = FinalizeRecord(BuildRecordForSync(item, account), account);
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["records"] = new[] { record },
        }, JsonOptions);
        var directory = PendingDirectory(target);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{record["sync_key"]}.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, payload, ct).ConfigureAwait(false);
            lock (PendingFileLock)
                File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        if (!target.CanSend)
            return new(false, "已保存待同步记录，登录后自动补传");
        if (!await PendingSyncGate.WaitAsync(0, ct).ConfigureAwait(false))
            return new(false, "已保存待同步记录，将自动补传");

        try
        {
            return await SendPendingAsync(target, path, ct).ConfigureAwait(false);
        }
        finally
        {
            PendingSyncGate.Release();
        }
    }

    public static void StartPendingRetries(Action<string> log)
    {
        lock (PendingFileLock)
        {
            if (_retryWorker != null) return;
            var stop = _retryStop = new CancellationTokenSource();
            _retryWorker = Task.Run(() => RetryPendingUploadsAsync(log, stop.Token));
        }
    }

    public static async Task StopPendingRetriesAsync()
    {
        CancellationTokenSource? stop;
        Task? worker;
        lock (PendingFileLock)
        {
            stop = _retryStop;
            worker = _retryWorker;
            _retryStop = null;
            _retryWorker = null;
        }
        if (stop == null || worker == null) return;
        stop.Cancel();
        try { await worker.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Dispose(); }
    }

    private static async Task RetryPendingUploadsAsync(Action<string> log, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                var target = ReadUploadSyncTarget();
                if (!target.CanSend)
                    continue;
                var directory = PendingDirectory(target);
                if (!Directory.Exists(directory))
                    continue;
                if (!await PendingSyncGate.WaitAsync(0).ConfigureAwait(false))
                    continue;
                try
                {
                    foreach (var path in Directory.EnumerateFiles(directory, "*.json")
                                 .OrderBy(File.GetLastWriteTimeUtc).Take(10))
                    {
                        var result = await SendPendingAsync(target, path, ct).ConfigureAwait(false);
                        if (!result.Ok)
                            break;
                        log($"管理系统待同步记录已补传：{result.Message}");
                    }
                }
                finally
                {
                    PendingSyncGate.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log($"补传管理系统记录失败：{ex.Message}");
            }
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private sealed record UploadSyncTarget(string BaseUrl, string Account, string MachineId, string Token)
    {
        public bool CanSend => BaseUrl.Length > 0 && Account.Length > 0 && MachineId.Length > 0 && Token.Length > 0;
    }

    private static UploadSyncTarget ReadUploadSyncTarget()
    {
        var settings = ClientSettingsStore.Load();
        var state = LicenseStore.Load();
        return new(
            FirstNonEmpty(CleanBaseUrl(state.ServerUrl), CleanBaseUrl(settings.AuthServerUrl)),
            FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey),
            (state.MachineId ?? "").Trim(),
            (state.Token ?? "").Trim());
    }

    private static string PendingDirectory(UploadSyncTarget target)
    {
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{target.BaseUrl}\n{target.Account}")));
        return Path.Combine(AppPaths.DataRoot, "management-upload-pending", scope);
    }

    private static async Task<TikTokManagementUploadRecordSyncResult> SendPendingAsync(
        UploadSyncTarget target, string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return new(true, "记录已同步");
        var payload = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{target.BaseUrl}/client-api/upload-records/batch");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-TT-Account", target.Account);
        request.Headers.TryAddWithoutValidation("X-TT-Machine-Id", target.MachineId);
        request.Headers.TryAddWithoutValidation("X-TT-Token", target.Token);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        try
        {
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var result = InterpretResponse((int)response.StatusCode, SafeJson(body));
            if (result.Ok)
            {
                lock (PendingFileLock)
                {
                    if (File.Exists(path) && File.ReadAllText(path) == payload)
                        File.Delete(path);
                }
            }
            return result;
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested)
                throw;
            return new(false, $"连接管理系统超时：{ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new(false, $"连接管理系统失败：{ex.Message}");
        }
    }

    public static async Task<TikTokManagementDuplicateCheckResult> CheckDuplicateOriginalNamesAsync(
        IEnumerable<string> originalNames,
        TikTokAccountProfile? account,
        CancellationToken ct,
        bool normalizeTitles = false)
    {
        var names = originalNames
            .Select(name => (name ?? "").Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (names.Length == 0)
            return new(true, "", new HashSet<string>(StringComparer.Ordinal));

        ct.ThrowIfCancellationRequested();
        var payload = BuildDuplicateCheckPayload(names, account, normalizeTitles);
        if (payload["tiktok_username"] is "")
            return new(false, MissingLoginUsernameMessage, new HashSet<string>(StringComparer.Ordinal));

        return await SendDuplicateCheckAsync(payload, ct).ConfigureAwait(false);
    }

    public static Task<TikTokManagementDuplicateCheckResult> CheckKuaishouOriginalNamesAsync(
        IReadOnlyList<string> originalNames, CancellationToken ct)
    {
        var payload = BuildKuaishouDuplicateCheckPayload(originalNames);
        if (((string[])payload["original_names"]!).Length == 0)
            return Task.FromResult(new TikTokManagementDuplicateCheckResult(true, "", new HashSet<string>(StringComparer.Ordinal)));

        ct.ThrowIfCancellationRequested();
        return SendDuplicateCheckAsync(payload, ct);
    }

    internal static Dictionary<string, object?> BuildKuaishouDuplicateCheckPayload(IReadOnlyList<string> originalNames) =>
        new()
        {
            ["platform"] = "kuaishou",
            ["dedupe_scope"] = "software_user",
            ["original_names"] = originalNames.Select(name => (name ?? "").Trim())
                .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
        };

    private static async Task<TikTokManagementDuplicateCheckResult> SendDuplicateCheckAsync(
        Dictionary<string, object?> payload, CancellationToken ct)
    {
        var settings = ClientSettingsStore.Load();
        var state = LicenseStore.Load();
        var baseUrl = CleanBaseUrl(state.ServerUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            baseUrl = CleanBaseUrl(settings.AuthServerUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new(false, "管理系统地址未配置", new HashSet<string>(StringComparer.Ordinal));

        var accountName = FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey);
        var machineId = (state.MachineId ?? "").Trim();
        var token = (state.Token ?? "").Trim();
        if (string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(token))
            return new(false, "软件未登录或登录态不完整", new HashSet<string>(StringComparer.Ordinal));

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/client-api/upload-records/check-duplicates");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-TT-Account", accountName);
        request.Headers.TryAddWithoutValidation("X-TT-Machine-Id", machineId);
        request.Headers.TryAddWithoutValidation("X-TT-Token", token);
        request.Content = JsonContent(payload);

        try
        {
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return InterpretDuplicateResponse((int)response.StatusCode, SafeJson(body));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new(false, $"连接管理系统失败：{ex.Message}", new HashSet<string>(StringComparer.Ordinal));
        }
    }

    public static async Task<TikTokManagementDuplicateCheckResult> CheckDuplicateNewNamesAsync(
        IEnumerable<string> newNames,
        TikTokAccountProfile? account,
        CancellationToken ct)
    {
        var names = newNames
            .Select(name => (name ?? "").Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (names.Length == 0)
            return new(true, "", new HashSet<string>(StringComparer.Ordinal));

        var payload = BuildNewTitleDuplicateCheckPayload(names, account);
        if (payload["tiktok_username"] is "")
            return new(false, MissingLoginUsernameMessage, new HashSet<string>(StringComparer.Ordinal));

        var settings = ClientSettingsStore.Load();
        var state = LicenseStore.Load();
        var baseUrl = CleanBaseUrl(state.ServerUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            baseUrl = CleanBaseUrl(settings.AuthServerUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new(false, "管理系统地址未配置", new HashSet<string>(StringComparer.Ordinal));

        var accountName = FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey);
        var machineId = (state.MachineId ?? "").Trim();
        var token = (state.Token ?? "").Trim();
        if (string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(token))
            return new(false, "软件未登录或登录态不完整", new HashSet<string>(StringComparer.Ordinal));

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/client-api/upload-records/check-duplicates");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-TT-Account", accountName);
        request.Headers.TryAddWithoutValidation("X-TT-Machine-Id", machineId);
        request.Headers.TryAddWithoutValidation("X-TT-Token", token);
        request.Content = JsonContent(payload);

        try
        {
            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return InterpretDuplicateResponse((int)response.StatusCode, SafeJson(body));
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested)
                throw;
            return new(false, $"连接管理系统超时：{ex.Message}", new HashSet<string>(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new(false, $"连接管理系统失败：{ex.Message}", new HashSet<string>(StringComparer.Ordinal));
        }
    }

    internal static Dictionary<string, object?> BuildRecordForSync(QueueProjectItem item, TikTokAccountProfile? account)
    {
        var originalName = (item.OriginalTitle ?? "").Trim();
        var newName = FirstNonEmpty(item.NewTitle, originalName);
        var projectDir = (item.ProjectDir ?? "").Trim();
        var uploadState = item.StepStates.GetValueOrDefault(QueueStepKeys.UploadSeries, "");
        var uploadStatus = uploadState switch
        {
            QueueStepStatus.Completed => "成功",
            QueueStepStatus.Failed => "失败",
            _ => FirstNonEmpty(item.StatusText, uploadState, "-"),
        };
        var queuedAt = (item.QueuedAt ?? "").Trim();
        var now = DateTime.Now;
        var recordTime = string.IsNullOrWhiteSpace(queuedAt)
            ? now.ToString("yyyy-MM-dd HH:mm:ss")
            : queuedAt;
        var date = queuedAt.Length >= 10 ? queuedAt[..10] : now.ToString("yyyy-MM-dd");

        var profileName = FirstNonEmpty(item.AccountProfileName, account?.DisplayName, account?.Name);
        var tiktokUsername = account?.ResolveTikTokAccountName() ?? "";
        var uploaderDisplay = FirstNonEmpty(profileName, tiktokUsername);

        var record = new Dictionary<string, object?>
        {
            ["platform"] = Platform,
            ["record_time"] = recordTime,
            ["date"] = date,
            ["upload_status"] = uploadStatus,
            ["step_label"] = "上传剧集",
            ["project_name"] = string.IsNullOrWhiteSpace(projectDir) ? newName : Path.GetFileName(projectDir),
            ["project_path"] = projectDir,
            ["original_name"] = originalName,
            ["new_name"] = newName,
            ["remark"] = (item.Remark ?? "").Trim(),
            ["episodes"] = item.EpisodeCount.ToString(),
            ["source_series_id"] = TikTokTodayUploadCountService.ReadProjectBookId(projectDir),
            ["series_id"] = ResolveSeriesId(projectDir),
            ["uploader_display"] = uploaderDisplay,
            ["account_profile_name"] = profileName,
            ["tiktok_username"] = tiktokUsername,
            ["tiktok_account_username"] = tiktokUsername,
            ["tiktok_login_email"] = tiktokUsername,
            ["tiktok_account"] = tiktokUsername,
            ["device_name"] = Dns.GetHostName(),
        };
        if (!string.IsNullOrWhiteSpace(item.LastError))
            record["failure_reason"] = item.LastError.Trim();
        return record;
    }

    internal static Dictionary<string, object?> BuildDuplicateCheckPayload(
        IEnumerable<string> originalNames,
        TikTokAccountProfile? account,
        bool normalizeTitles = false)
    {
        var names = originalNames
            .Select(name => (name ?? "").Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var username = account?.ResolveTikTokAccountName() ?? "";
        var payload = new Dictionary<string, object?>
        {
            ["original_names"] = names,
            ["platform"] = Platform,
            ["dedupe_scope"] = AccountDedupScope,
            ["tiktok_username"] = username,
            ["tiktok_account_username"] = username,
        };
        if (normalizeTitles)
            payload["normalize_original_names"] = true;

        return payload;
    }

    internal static Dictionary<string, object?> BuildNewTitleDuplicateCheckPayload(
        IEnumerable<string> newNames,
        TikTokAccountProfile? account)
    {
        var names = newNames
            .Select(name => (name ?? "").Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var username = account?.ResolveTikTokAccountName() ?? "";
        return new Dictionary<string, object?>
        {
            ["new_names"] = names,
            ["platform"] = Platform,
            ["dedupe_scope"] = AccountDedupScope,
            ["tiktok_username"] = username,
            ["tiktok_account_username"] = username,
        };
    }

    private static Dictionary<string, object?> FinalizeRecord(
        Dictionary<string, object?> record,
        TikTokAccountProfile? account)
    {
        var finalized = new Dictionary<string, object?>(record, StringComparer.Ordinal)
        {
            ["platform"] = Platform,
            ["raw"] = new Dictionary<string, object?>(record, StringComparer.Ordinal),
        };
        if (!string.IsNullOrWhiteSpace(account?.Id) && !finalized.ContainsKey("account_profile_id"))
            finalized["account_profile_id"] = account.Id.Trim();
        finalized["sync_key"] = SyncKey(finalized);
        return finalized;
    }

    private static string SyncKey(IReadOnlyDictionary<string, object?> payload)
    {
        var stable = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["platform"] = payload.GetValueOrDefault("platform"),
            ["project_path"] = payload.GetValueOrDefault("project_path"),
            ["original_name"] = payload.GetValueOrDefault("original_name"),
            ["new_name"] = payload.GetValueOrDefault("new_name"),
            ["series_id"] = payload.GetValueOrDefault("series_id"),
        };
        if (string.IsNullOrWhiteSpace(stable["project_path"]?.ToString()) &&
            string.IsNullOrWhiteSpace(stable["series_id"]?.ToString()))
        {
            stable["record_time"] = payload.GetValueOrDefault("record_time");
        }

        var text = JsonSerializer.Serialize(stable, JsonOptions);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static TikTokManagementUploadRecordSyncResult InterpretResponse(int status, JsonNode? parsed)
    {
        if (parsed is JsonObject obj && TryGetBoolean(obj, "ok") is not false && status is >= 200 and < 300)
        {
            var data = obj["data"] as JsonObject;
            return new(true,
                $"成功（新增 {GetInt(data, "created")}，更新 {GetInt(data, "updated")}，失败 {GetInt(data, "failed")}）");
        }

        var message = parsed is JsonObject errorObject
            ? FirstNonEmpty(errorObject["error"]?.ToString(), errorObject["message"]?.ToString())
            : parsed?.ToString() ?? "";
        if (status == 401)
            return new(false, FirstNonEmpty(message, "TT 登录态失效，请在「系统设置 → 软件授权」重新登录 TT 账号"));
        return new(false, FirstNonEmpty(message, $"管理系统返回错误：HTTP {status}"));
    }

    private static TikTokManagementDuplicateCheckResult InterpretDuplicateResponse(int status, JsonNode? parsed)
    {
        if (status >= 400)
        {
            var message = parsed is JsonObject errorObject
                ? FirstNonEmpty(errorObject["error"]?.ToString(), errorObject["message"]?.ToString())
                : parsed?.ToString() ?? "";
            return new(false, FirstNonEmpty(message, $"管理系统返回错误：HTTP {status}"), new HashSet<string>(StringComparer.Ordinal));
        }

        if (parsed is not JsonObject obj || TryGetBoolean(obj, "ok") is false)
        {
            var message = parsed is JsonObject errorObject
                ? FirstNonEmpty(errorObject["error"]?.ToString(), errorObject["message"]?.ToString())
                : parsed?.ToString() ?? "";
            return new(false, FirstNonEmpty(message, "管理系统查重失败"), new HashSet<string>(StringComparer.Ordinal));
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        if (obj["data"] is JsonObject data && data["duplicates"] is JsonArray duplicates)
        {
            foreach (var node in duplicates)
                AddDuplicateName(set, node);
        }

        return new(true, "", set);
    }

    private static void AddDuplicateName(ISet<string> set, JsonNode? node)
    {
        if (node is null)
            return;
        if (node is JsonObject obj)
        {
            foreach (var key in new[] { "new_name", "original_name", "name", "title" })
            {
                var text = ReadDuplicateText(obj[key]);
                if (text.Length > 0)
                    set.Add(text);
            }

            return;
        }

        var value = (node.ToString() ?? "").Trim();
        if (value.Length > 0)
            set.Add(value);
    }

    private static string ReadDuplicateText(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            try
            {
                return (value.GetValue<string>() ?? "").Trim();
            }
            catch
            {
                return (value.ToString() ?? "").Trim();
            }
        }

        return (node?.ToString() ?? "").Trim();
    }

    private static string ResolveSeriesId(string projectDir)
    {
        if (string.IsNullOrWhiteSpace(projectDir)) return "";
        var statePath = Path.Combine(projectDir, "tiktok-upload-state.json");
        if (!File.Exists(statePath)) return "";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
            if (doc.RootElement.TryGetProperty("platform_series_lookup", out var lookup) &&
                lookup.ValueKind == JsonValueKind.Object &&
                lookup.TryGetProperty("series_id", out var seriesId))
            {
                return seriesId.ToString().Trim();
            }
        }
        catch
        {
            return "";
        }

        return "";
    }

    private static JsonNode? SafeJson(string body)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch
        {
            return JsonValue.Create(body ?? "");
        }
    }

    private static bool? TryGetBoolean(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        try { return node.GetValue<bool>(); }
        catch { return null; }
    }

    private static int GetInt(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return 0;
        try { return node.GetValue<int>(); }
        catch { return int.TryParse(node.ToString(), out var value) ? value : 0; }
    }

    private static string CleanBaseUrl(string? value) => (value ?? "").Trim().TrimEnd('/');

    private static StringContent JsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            var trimmed = (value ?? "").Trim();
            if (trimmed.Length > 0) return trimmed;
        }

        return "";
    }
}
