using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

public sealed record TikTokConfigPackageMeta(
    int Revision,
    string UpdatedAt,
    string SourceMachineId,
    string SourceDeviceName,
    string Sha256,
    int AccountCount,
    bool HasAppSettings,
    int LoginStateCount,
    int SealCount)
{
    internal string OwnerId { get; init; } = "";

    public string BuildConfirmationText()
    {
        var settings = HasAppSettings ? "有" : "无";
        return string.Join(
            Environment.NewLine,
            "将下载该登录账号在云端的配置，并按账号合并到本机。",
            $"来源设备：{Display(SourceDeviceName)}",
            $"更新时间：{Display(UpdatedAt)}",
            $"版本：{Revision}",
            $"账号 {AccountCount} 个",
            $"系统设置：{settings}",
            $"TikTok 登录态 {LoginStateCount} 个",
            $"印章 {SealCount} 个",
            "不会删除本机多出来的账号，也不会覆盖队列、运行记录和软件授权。",
            "可统一选择上传工作目录，归档目录沿用本机设置。");
    }

    private static string Display(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "未知" : value.Trim();
}

public sealed record TikTokConfigMetaResult(
    bool Ok,
    bool Exists,
    TikTokConfigPackageMeta? Meta,
    string Message);

public sealed record TikTokConfigSyncResult(bool Ok, string Message, bool ConfigChanged = false);

public sealed class TikTokConfigUploadPackage : IDisposable
{
    internal TikTokConfigUploadPackage(bool ok, string summary, string message, string? packagePath, byte[]? kuaishou = null)
    {
        Ok = ok;
        Summary = summary;
        Message = message;
        PackagePath = packagePath;
        Kuaishou = kuaishou;
    }

    public string? UploadScope => AccountScope == null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AccountScope)));
    public IReadOnlyList<CloudUploadRow> Accounts { get; internal set; } = [];
    public int? ExpectedKuaishouRevision { get; set; }
    internal Func<byte[]?, byte[]?, KuaishouUploadReview>? ReviewUpload { get; set; }
    internal KuaishouUploadReview? Reviewed { get; set; }
    internal TikTokConfigPackageMeta? ReviewedMeta { get; set; }
    internal MergeKuaishouBackup? MergeBackup { get; set; }
    public bool Ok { get; }
    public string Summary { get; }
    public string Message { get; }
    internal string? PackagePath { get; }
    internal byte[]? Kuaishou { get; }
    internal IReadOnlyList<KuaishouCloudConfigPdf> KuaishouPDFs { get; init; } = [];
    internal Func<byte[], byte[], byte[]>? ProtectForAccount { get; set; }
    internal string? AccountScope { get; init; }
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ProtectForAccount = null;
        MergeBackup = null;
        ReviewUpload = null;
        Reviewed = null;
        if (string.IsNullOrWhiteSpace(PackagePath))
            return;
        try
        {
            if (File.Exists(PackagePath))
                File.Delete(PackagePath);
        }
        catch (IOException)
        {
            // 临时包删不掉不影响上传结果。
        }
    }
}

/// <summary>把当前客户端的配置包上传到管理系统，或从同一登录账号下载并合并。</summary>
public sealed partial class TikTokManagementConfigSyncService
{
    private static readonly HttpClient SharedHttp = LicenseServerTrust.CreateHttpClient(TimeSpan.FromMinutes(2));

    private readonly HttpClient _http;
    private readonly Func<ClientSettings> _settingsProvider;
    private readonly Func<LicenseState> _stateProvider;
    private readonly Func<string> _deviceNameProvider;
    private readonly IKuaishouCloudConfigSection? _kuaishou;

    public TikTokManagementConfigSyncService(IKuaishouCloudConfigSection? kuaishou = null)
        : this(
            SharedHttp,
            static () => ClientSettingsStore.Load(),
            LicenseStore.Load,
            static () => LicenseAuthService.DeviceName, kuaishou)
    {
    }

    internal TikTokManagementConfigSyncService(
        HttpClient http,
        Func<ClientSettings> settingsProvider,
        Func<LicenseState> stateProvider,
        Func<string>? deviceNameProvider = null,
        IKuaishouCloudConfigSection? kuaishou = null)
    {
        _http = http;
        _settingsProvider = settingsProvider;
        _stateProvider = stateProvider;
        _deviceNameProvider = deviceNameProvider ?? (static () => XingeRuntimeConnection.ComputerName);
        _kuaishou = kuaishou;
    }

    public TikTokConfigUploadPackage PrepareUpload() => PrepareUpload(kuaishouOnly: false);

    public TikTokConfigUploadPackage PrepareUpload(bool kuaishouOnly, IReadOnlySet<string>? selection = null, bool includeKuaishouDirectories = false)
    {
        var authError = DescribeAuthError();
        if (authError is not null)
            return new TikTokConfigUploadPackage(false, "", authError, null);

        var packagePath = Path.Combine(
            Path.GetTempPath(),
            "tiktok-config-upload-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            if (kuaishouOnly)
            {
                var ks = _kuaishou?.ExportCloudSelected(selection, includeKuaishouDirectories);
                if (ks is null) return new(false, "", "本机没有可上传的快手账号配置。", null);
                return new(true, $"当前工作区共 {ks.AccountCount} 个快手账号（{ks.EditionSummary}）。" +
                    $"\n登录态 {ks.LoginStateCount} 份，登录账号及密码 {ks.CredentialCount} 份，承诺函 PDF {ks.PDFs.Count} 份。" +
                    "\n\n登录信息和密钥将加密保存。缺少配置的账号也会上传，下载时会提示补充。", "", null, ks.Data)
                {
                    Accounts = ks.Rows,
                    MergeBackup = ks.MergeBackup,
                    ReviewUpload = ks.ReviewUpload,
                    KuaishouPDFs = ks.PDFs,
                    AccountScope = CurrentScope(),
                    ProtectForAccount = ks.ProtectForAccount
                };
            }
            PublisherConfigTransfer.ExportTo(packagePath, includeRunData: false, deduplicateSeals: true);
            var info = PublisherConfigTransfer.Inspect(packagePath);
            var kuaishou = _kuaishou?.ExportCloudSelected(null, includeKuaishouDirectories);
            var summary = info.Summary;
            if (kuaishou is not null)
                summary += Environment.NewLine + kuaishou.Summary + "恢复时可确认目录差异。";
            else if (_kuaishou is not null)
                summary += Environment.NewLine + "本机没有已配置快手分账版本的账号，云端快手备份继续保留。";
            summary += Environment.NewLine + "本次上传会更新包含在配置包内的平台备份。";
            if (kuaishou is { PDFs.Count: > 0 })
                summary += Environment.NewLine + $"快手承诺函 PDF {kuaishou.PDFs.Count} 份，云端已有的文件会跳过。";
            return new TikTokConfigUploadPackage(true, summary, "", packagePath, kuaishou?.Data)
            {
                Accounts = kuaishou?.Rows ?? [],
                MergeBackup = kuaishou?.MergeBackup,
                KuaishouPDFs = kuaishou?.PDFs ?? [],
                AccountScope = CurrentScope(),
                ProtectForAccount = kuaishou?.ProtectForAccount
            };
        }
        catch (Exception ex)
        {
            TryDelete(packagePath);
            return new TikTokConfigUploadPackage(false, "", $"导出配置失败：{ex.Message}", null);
        }
    }

    public async Task<TikTokConfigSyncResult> UploadAsync(
        TikTokConfigUploadPackage package,
        CancellationToken ct = default)
    {
        if (!package.Ok || (string.IsNullOrWhiteSpace(package.PackagePath) && package.Kuaishou is null))
            return new(false, string.IsNullOrWhiteSpace(package.Message) ? "没有可上传的配置包" : package.Message);
        if (package.AccountScope is not null && package.AccountScope != CurrentScope())
            return new(false, "软件登录账号已切换，请重新选择上传配置。");

        var authError = DescribeAuthError();
        if (authError is not null)
            return new(false, authError);

        try
        {
            var bytes = package.PackagePath is { } path ? await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false) : [];
            if (package.MergeBackup != null)
                return await UploadMergedAsync(package, bytes, ct).ConfigureAwait(false);
            var route = package.Kuaishou is null ? "/client-api/tt/config" : CombinedConfigRoute;
            var uploaded = 0;
            if (package.Kuaishou is not null)
            {
                var section = package.Kuaishou;
                if (package.ProtectForAccount is { } protect)
                {
                    var issued = await KuaishouKeyAsync(null, ct).ConfigureAwait(false);
                    var key = issued[..32];
                    try { section = protect(key, issued[32..]); }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(key);
                        CryptographicOperations.ZeroMemory(issued);
                    }
                }
                if (section.Length > KuaishouSectionLimit)
                    throw new InvalidDataException("快手配置超过 8 MB，请检查模板和印章文件大小。");
                bytes = BuildCombinedConfig(bytes, section);
                uploaded = await UploadKuaishouPDFsAsync(package.KuaishouPDFs, ct).ConfigureAwait(false);
            }
            if (package.AccountScope is not null && package.AccountScope != CurrentScope())
                return new(false, "软件登录账号已切换，请重新选择上传配置。");
            using var request = CreateRequest(HttpMethod.Put, route);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = SafeJson(body);
            if (response.IsSuccessStatusCode && ReadOk(parsed) is true)
                return new(true, package.KuaishouPDFs.Count == 0 ? "配置已上传到云端" :
                    $"配置已上传到云端。承诺函 PDF 上传 {uploaded} 份，复用 {package.KuaishouPDFs.Count - uploaded} 份。");

            if (package.Kuaishou is not null && response.StatusCode == HttpStatusCode.NotFound)
                return new(false, "管理系统版本尚未支持快手云配置，请升级后重新上传。");
            return new(false, $"上传配置失败：{ReadFailureMessage(response.StatusCode, parsed)}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, "上传配置超时");
        }
        catch (Exception ex) when (ex is CryptographicException or System.Text.Json.JsonException or FormatException)
        {
            return new(false, "无法验证云端备份，未提交配置。请核对软件账号和备份版本。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(false, $"上传配置失败：{ex.Message}");
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException)
        {
            return new(false, $"管理系统地址无效：{ex.Message}");
        }
    }

    public async Task<TikTokConfigMetaResult> FetchMetaAsync(CancellationToken ct = default)
    {
        var authError = DescribeAuthError();
        if (authError is not null)
            return new(false, false, null, authError);

        try
        {
            using var request = CreateRequest(HttpMethod.Get, "/client-api/tt/config/meta");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = SafeJson(body);
            if (!response.IsSuccessStatusCode || ReadOk(parsed) is not true)
                return new(false, false, null, $"读取云端配置失败：{ReadFailureMessage(response.StatusCode, parsed)}");

            if (parsed?["data"] is null || parsed["data"] is JsonValue)
                return new(true, false, null, "云端还没有配置");

            if (parsed["data"] is not JsonObject data)
                return new(false, false, null, "读取云端配置失败：管理系统响应格式无效");

            return new(true, true, ReadMeta(data), "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, false, null, "读取云端配置超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new(false, false, null, $"读取云端配置失败：{ex.Message}");
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException)
        {
            return new(false, false, null, $"管理系统地址无效：{ex.Message}");
        }
    }

    public async Task<TikTokConfigSyncResult> DownloadAndImportAsync(
        TikTokConfigPackageMeta meta,
        CancellationToken ct = default)
    {
        var authError = DescribeAuthError();
        if (authError is not null)
            return new(false, authError);

        var packagePath = Path.Combine(
            Path.GetTempPath(),
            "tiktok-config-download-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            using var request = CreateRequest(HttpMethod.Get, "/client-api/tt/config");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new(false, $"下载配置失败：{ReadFailureMessage(response.StatusCode, SafeJson(errorBody))}");
            }

            var revisionHeader = ReadHeader(response, "X-TT-Config-Revision");
            var shaHeader = ReadHeader(response, "X-TT-Config-Sha256");
            if (!string.Equals(revisionHeader, meta.Revision.ToString(), StringComparison.Ordinal)
                || !string.Equals(shaHeader, meta.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new(false, "云端配置已更新，请重新确认后再下载。");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actualSha, meta.Sha256, StringComparison.OrdinalIgnoreCase))
                return new(false, "下载的配置包校验失败");

            await File.WriteAllBytesAsync(packagePath, bytes, ct).ConfigureAwait(false);
            var directories = PublisherConfigTransfer.CompareCloudDirectories(bytes, meta.SourceDeviceName);
            var imported = PublisherConfigTransfer.ImportFrom(packagePath, includeRunData: false, cloudDirectories: directories);
            var message = imported
                + Environment.NewLine
                + "已保留本机工作和归档目录，新增账号可在发布配置里重新选择目录。";
            return new(true, message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, "下载配置超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            return new(false, $"下载配置失败：{ex.Message}");
        }
        finally
        {
            TryDelete(packagePath);
        }
    }

    private string CurrentScope()
    {
        var state = _stateProvider();
        ClientWorkspace.CheckCurrent(state);
        return ResolveBaseUrl(_settingsProvider(), state) + "\n" +
            FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey) + "\n" + state.MachineId;
    }

    private string? DescribeAuthError()
    {
        var settings = _settingsProvider();
        var state = _stateProvider();
        if (string.IsNullOrWhiteSpace(ResolveBaseUrl(settings, state)))
            return "管理系统地址未配置，无法同步配置";
        if (string.IsNullOrWhiteSpace(state.MachineId) || string.IsNullOrWhiteSpace(state.Token))
            return "软件未登录，无法同步配置";
        return null;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var settings = _settingsProvider();
        var state = _stateProvider();
        ClientWorkspace.CheckCurrent(state);
        var baseUrl = ResolveBaseUrl(settings, state);
        var request = new HttpRequestMessage(method, $"{baseUrl}{path}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(
            "X-TT-Account",
            FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey));
        request.Headers.TryAddWithoutValidation("X-TT-Machine-Id", (state.MachineId ?? "").Trim());
        request.Headers.TryAddWithoutValidation("X-TT-Token", (state.Token ?? "").Trim());
        request.Headers.TryAddWithoutValidation("X-TT-Device-Name", (_deviceNameProvider() ?? "").Trim());
        return request;
    }

    private static TikTokConfigPackageMeta ReadMeta(JsonObject data)
    {
        var summary = data["summary"] as JsonObject;
        return new TikTokConfigPackageMeta(
            ReadInt(data["revision"]),
            ReadString(data["updated_at"]),
            ReadString(data["source_machine_id"]),
            ReadString(data["source_device_name"]),
            ReadString(data["sha256"]),
            ReadInt(summary?["account_count"]),
            ReadBool(summary?["has_app_settings"]),
            ReadInt(summary?["login_state_count"]),
            ReadInt(summary?["seal_count"]));
    }

    private static string ResolveBaseUrl(ClientSettings settings, LicenseState state)
    {
        var baseUrl = CleanBaseUrl(state.ServerUrl);
        return string.IsNullOrWhiteSpace(baseUrl)
            ? CleanBaseUrl(settings.AuthServerUrl)
            : baseUrl;
    }

    private static string CleanBaseUrl(string? value) => (value ?? "").Trim().TrimEnd('/');

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => (value ?? "").Trim())
            .FirstOrDefault(value => value.Length > 0) ?? "";

    private static JsonNode? SafeJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonNode.Parse(body); }
        catch { return null; }
    }

    private static bool? ReadOk(JsonNode? parsed)
    {
        if (parsed?["ok"] is not JsonValue value) return null;
        return value.TryGetValue<bool>(out var result) ? result : null;
    }

    private static string ReadFailureMessage(HttpStatusCode status, JsonNode? parsed)
    {
        var message = ReadMessage(parsed);
        return string.IsNullOrWhiteSpace(message) ? $"管理系统返回 HTTP {(int)status}" : message;
    }

    private static string ReadMessage(JsonNode? parsed)
    {
        foreach (var key in new[] { "message", "error" })
        {
            if (parsed?[key] is JsonValue value
                && value.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }

        return "";
    }

    private static string ReadHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
            ? values.FirstOrDefault()?.Trim() ?? ""
            : "";

    private static string ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "";

    private static int ReadInt(JsonNode? node)
    {
        if (node is not JsonValue value)
            return 0;
        if (value.TryGetValue<int>(out var number))
            return number;
        return value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed) ? parsed : 0;
    }

    private static bool ReadBool(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result) && result;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // 临时包删不掉不影响结果。
        }
    }
}
