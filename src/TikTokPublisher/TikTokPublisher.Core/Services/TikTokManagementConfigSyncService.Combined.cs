using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace TikTokPublisher.Core.Services;

public sealed partial class TikTokManagementConfigSyncService
{
    private const string CombinedConfigRoute = "/client-api/config-backup";
    private const string ConfigOwnerHeader = "X-Xinge-Config-Owner-Id";
    private const string KuaishouPDFRoute = CombinedConfigRoute + "/kuaishou-pdf/";
    private const int TikTokSectionLimit = 64 << 20;
    private const int KuaishouSectionLimit = 8 << 20;
    private const int CombinedLimit = TikTokSectionLimit + KuaishouSectionLimit + (1 << 20);

    internal async Task<byte[]> WorkspaceKeyAsync(byte[]? envelope, CancellationToken ct)
    {
        if (DescribeAuthError() is { } error) throw new InvalidOperationException(error);
        var scope = CurrentScope();
        var key = await KuaishouKeyAsync(envelope, ct).ConfigureAwait(false);
        try
        {
            if (scope != CurrentScope()) throw new InvalidOperationException("软件账号已切换，请重新操作。");
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private async Task<byte[]> KuaishouKeyAsync(byte[]? envelope, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Post, CombinedConfigRoute + "/kuaishou-key");
        request.Content = new ByteArrayContent(envelope ?? []);
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            throw new InvalidDataException("当前管理系统尚未支持账号免口令备份，请先升级 XINGE 服务端。");
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/octet-stream")
            throw new InvalidDataException("当前软件账号无法获取账号备份密钥，请核对登录账号和服务端版本。");
        var size = envelope is null ? 92 : 32;
        var bytes = new byte[size];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
                throw new InvalidDataException("快手备份密钥响应长度异常。");
            return bytes;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    public async Task<TikTokConfigMetaResult> FetchPlatformMetaAsync(bool kuaishou, CancellationToken ct = default)
    {
        if (!kuaishou) return await FetchMetaAsync(ct).ConfigureAwait(false);
        var error = DescribeAuthError();
        if (error is not null) return new(false, false, null, error);
        using var request = CreateRequest(HttpMethod.Get, CombinedConfigRoute + "/meta?platform=kuaishou");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var parsed = SafeJson(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!response.IsSuccessStatusCode || ReadOk(parsed) is not true || parsed?["data"] is not JsonObject data)
            return new(false, false, null, ReadFailureMessage(response.StatusCode, parsed));
        if (data["kuaishou"] is not (null or JsonObject))
            return new(false, false, null, "快手云端备份信息格式无效。");
        return data["kuaishou"] is JsonObject value
            ? new(true, true, ReadKuaishouMeta(value, response), "")
            : new(true, false, null, "");
    }

    public Task<CloudConfigRestorePreparation> PrepareRestoreAsync(CancellationToken ct = default) =>
        PrepareRestoreAsync(kuaishouOnly: false, ct);

    public async Task<CloudConfigRestorePreparation> PrepareRestoreAsync(bool kuaishouOnly, CancellationToken ct = default)
    {
        if (_kuaishou is null && kuaishouOnly)
            return new(false, "快手配置暂不可用。", "");
        if (_kuaishou is null)
            return await PrepareLegacyRestoreAsync(ct).ConfigureAwait(false);
        var authError = DescribeAuthError();
        if (authError is not null)
            return new(false, authError, "");
        try
        {
            var scope = CurrentScope();
            var workspace = ClientWorkspace.Id;
            bool SameRestoreScope() => workspace == ClientWorkspace.Id && scope == CurrentScope();
            var query = kuaishouOnly ? "?platform=kuaishou" : "";
            using var metaRequest = CreateRequest(HttpMethod.Get, CombinedConfigRoute + "/meta" + query);
            using var metaResponse = await _http.SendAsync(metaRequest, ct).ConfigureAwait(false);
            if (metaResponse.StatusCode == HttpStatusCode.NotFound && !kuaishouOnly)
                return await PrepareLegacyRestoreAsync(ct).ConfigureAwait(false);
            var parsed = SafeJson(await metaResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!metaResponse.IsSuccessStatusCode || ReadOk(parsed) is not true || parsed?["data"] is not JsonObject data)
                return new(false, $"读取云端配置失败：{ReadFailureMessage(metaResponse.StatusCode, parsed)}", "");
            var tiktok = data["tiktok"] is JsonObject tt ? ReadMeta(tt) : null;
            var kuaishou = data["kuaishou"] is JsonObject ks ? ReadKuaishouMeta(ks, metaResponse) : null;
            if (kuaishouOnly && kuaishou is null)
                return new(false, "暂无快手云端备份。", "");
            if (tiktok is null && kuaishou is null)
                return new(false, "云端还没有配置", "");
            if (!SameRestoreScope())
                return new(false, "软件登录账号已切换，请重新下载配置。", "");

            using var downloadRequest = CreateRequest(HttpMethod.Get, CombinedConfigRoute + query);
            using var download = await _http.SendAsync(downloadRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!download.IsSuccessStatusCode)
                return new(false, $"下载配置失败：管理系统返回 HTTP {(int)download.StatusCode}", "");
            if (kuaishou is not null && !string.Equals(kuaishou.OwnerId, ReadHeader(download, ConfigOwnerHeader), StringComparison.Ordinal))
                return new(false, "快手备份归属已变化，请用当前 XINGE 用户重新下载配置。", "");
            if (!MatchesMeta(download, "X-TT-Config-", tiktok) || !MatchesMeta(download, "X-KS-Config-", kuaishou))
                return new(false, "云端配置已更新，请重新下载并确认。", "");
            await using var content = await download.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var body = await ReadBoundedAsync(content, CombinedLimit, ct).ConfigureAwait(false);
            var parts = await ReadCombinedConfigAsync(body, tiktok, kuaishou, ct).ConfigureAwait(false);
            if (!SameRestoreScope())
                return new(false, "软件登录账号已切换，请重新下载配置。", "");
            if (kuaishouOnly)
            {
                tiktok = null;
                parts.TikTok = null;
            }
            var initialPlan = parts.Kuaishou is null ? null :
                await _kuaishou.PrepareRestoreAsync(parts.Kuaishou, DownloadKuaishouPDFAsync, ct).ConfigureAwait(false);
            return await BuildPreparationAsync(initialPlan).ConfigureAwait(false);

            async Task<CloudConfigRestorePreparation> BuildPreparationAsync(KuaishouCloudConfigRestore? ksPlan)
            {
                if (!SameRestoreScope())
                    return new(false, "软件登录账号已切换，请重新下载配置。", "");
                var unlockLogins = ksPlan?.UnlockLoginStates;
                if (ksPlan?.WrappedKey is { } wrapped)
                {
                    if (wrapped.Length != 60 || ksPlan.UnlockForAccount is null)
                        throw new InvalidDataException("快手备份密钥信息不完整。");
                    var key = await KuaishouKeyAsync(wrapped, ct).ConfigureAwait(false);
                    try { ksPlan.UnlockForAccount(key); }
                    finally { CryptographicOperations.ZeroMemory(key); }
                }
                var loginsUnlocked = unlockLogins is null;
                var ttDirectories = parts.TikTok is null ? [] : PublisherConfigTransfer.CompareCloudDirectories(parts.TikTok, tiktok?.SourceDeviceName ?? "");
                foreach (var directory in ksPlan?.Directories ?? [])
                    directory.SourceDevice = kuaishou?.SourceDeviceName ?? "";
                var summary = string.Join(Environment.NewLine + Environment.NewLine,
                    new[] {
                        tiktok is null ? "" : "TikTok" + Environment.NewLine + tiktok.BuildConfirmationText(),
                        kuaishou is null || ksPlan is null ? "" :
                            $"快手配置 · 云端版本 {kuaishou.Revision} · {kuaishou.SourceDeviceName} {kuaishou.UpdatedAt}"
                            + Environment.NewLine + ksPlan.Summary + ksPlan.MissingSummary?.Invoke()
                    }.Where(text => text.Length > 0));
                return new(true, "", summary,
                    async () =>
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!SameRestoreScope())
                            return new(false, "软件登录账号已切换，请重新下载配置。");
                        if (!loginsUnlocked && ksPlan?.Options.HasLoginSelection == true)
                            return new(false, "请先输入快手登录状态的备份口令。");
                        if (ksPlan?.Options.PublishSettings == true && ksPlan.PrepareSelectedPDFs is { } prepare)
                            await prepare(ct).ConfigureAwait(false);
                        if (!SameRestoreScope()) return new(false, "软件登录账号已切换，请重新下载配置。");
                        if (kuaishou is not null && ksPlan is not null)
                        {
                            var latest = await FetchPlatformMetaAsync(true, ct).ConfigureAwait(false);
                            if (latest.Meta is { } latestMeta &&
                                !string.Equals(latestMeta.OwnerId, kuaishou.OwnerId, StringComparison.Ordinal))
                                return new(false, "快手备份归属已变化，请用当前 XINGE 用户重新下载配置。");
                            if (!latest.Ok || !latest.Exists || latest.Meta is not { } current ||
                                current.Revision != kuaishou.Revision ||
                                !string.Equals(current.Sha256, kuaishou.Sha256, StringComparison.OrdinalIgnoreCase))
                                return new(false, "快手云端备份已变更或无法核验，请重新下载并确认。");
                        }
                        var result = await Task.Run(() => SameRestoreScope()
                            ? ApplyCombinedRestore(parts.TikTok, ksPlan, ttDirectories)
                            : new TikTokConfigSyncResult(false, "软件登录账号已切换，请重新下载配置。"), ct).ConfigureAwait(false);
                        if (result.Ok && ksPlan?.CheckRestored is { } check)
                        {
                            try { result = result with { Message = result.Message + Environment.NewLine + await check(ct).ConfigureAwait(false) }; }
                            catch (Exception) { result = result with { Message = result.Message + " 恢复已完成，上传条件检查未完成。" }; }
                        }
                        return result;
                    })
                {
                    Directories = [.. ttDirectories, .. (ksPlan?.Directories ?? [])],
                    Issues = ksPlan?.Issues ?? [],
                    KuaishouOptions = ksPlan?.Options,
                    Conflicts = ksPlan?.Conflicts ?? [],
                    ReviewAccounts = ksPlan?.ReviewAccounts is { } review ? async (choices, includeMatched) =>
                    {
                        if (!SameRestoreScope()) return new(false, "软件登录账号已切换，请重新下载配置。", "");
                        return await BuildPreparationAsync(await review(choices, includeMatched, ct).ConfigureAwait(false)).ConfigureAwait(false);
                    } : null,
                    Commitments = ksPlan?.Commitments ?? [],
                    UnlockKuaishouLoginStates = unlockLogins is null ? null : (passphrase, replace) =>
                    {
                        var error = unlockLogins(passphrase, replace);
                        loginsUnlocked = error is null;
                        return error;
                    }
                };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, "下载配置超时", "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or UriFormatException)
        {
            return new(false, $"下载配置失败：{ex.Message}", "");
        }
    }

    private async Task<int> UploadKuaishouPDFsAsync(IReadOnlyList<KuaishouCloudConfigPdf> files, CancellationToken ct)
    {
        var count = 0;
        foreach (var file in files)
        {
            var route = KuaishouPDFRoute + file.Sha256;
            using var check = CreateRequest(HttpMethod.Head, route);
            using var existing = await _http.SendAsync(check, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (existing.StatusCode == HttpStatusCode.OK) continue;
            if (existing.StatusCode != HttpStatusCode.NotFound)
                throw new IOException($"检查承诺函 PDF 失败（HTTP {(int)existing.StatusCode}）");
            byte[] data;
            try
            {
                await using var stream = File.OpenRead(file.LocalPath);
                data = await ReadBoundedAsync(stream, KuaishouCloudConfigPdf.MaxBytes, ct).ConfigureAwait(false);
                ValidateKuaishouPDF(data, file.Sha256);
            }
            catch (IOException ex) { throw new InvalidDataException("本地承诺函 PDF 读取或校验失败。", ex); }
            using var request = CreateRequest(HttpMethod.Put, route);
            request.Content = new ByteArrayContent(data);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is 400 or 413 or 415 or 422)
                throw new InvalidDataException("云端未接受该承诺函 PDF。");
            if (!response.IsSuccessStatusCode)
                throw new IOException($"上传承诺函 PDF「{file.FileName}」失败（HTTP {(int)response.StatusCode}）");
            count++;
        }
        return count;
    }

    private async Task<byte[]> DownloadKuaishouPDFAsync(string hash, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Get, KuaishouPDFRoute + hash);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"下载承诺函 PDF 失败（HTTP {(int)response.StatusCode}）");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var data = await ReadBoundedAsync(stream, KuaishouCloudConfigPdf.MaxBytes, ct).ConfigureAwait(false);
        ValidateKuaishouPDF(data, hash);
        return data;
    }

    private static void ValidateKuaishouPDF(byte[] data, string hash)
    {
        if (!data.AsSpan().StartsWith("%PDF-"u8) ||
            !Convert.ToHexString(SHA256.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("承诺函 PDF 内容与配置校验值不一致，请重新同步。");
    }

    private async Task<CloudConfigRestorePreparation> PrepareLegacyRestoreAsync(CancellationToken ct)
    {
        var result = await FetchMetaAsync(ct).ConfigureAwait(false);
        if (!result.Ok || !result.Exists || result.Meta is not { } meta)
            return new(false, result.Message, "");
        try
        {
            using var request = CreateRequest(HttpMethod.Get, "/client-api/tt/config");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || !MatchesMeta(response, "X-TT-Config-", meta))
                return new(false, "下载配置失败，或云端版本已更新。", "");
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, TikTokSectionLimit, ct).ConfigureAwait(false);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(meta.Sha256, StringComparison.OrdinalIgnoreCase))
                return new(false, "下载的配置包校验失败。", "");
            var directories = PublisherConfigTransfer.CompareCloudDirectories(bytes, meta.SourceDeviceName);
            return new(true, "", meta.BuildConfirmationText(), () => Task.Run(() => ApplyCombinedRestore(bytes, null, directories), ct))
            {
                Directories = directories
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or HttpRequestException or System.Text.Json.JsonException)
        {
            return new(false, $"下载配置失败：{ex.Message}", "");
        }
    }

    private static byte[] BuildCombinedConfig(byte[] tiktok, byte[] kuaishou)
    {
        if (tiktok.Length > TikTokSectionLimit || kuaishou.Length > KuaishouSectionLimit)
            throw new InvalidDataException("配置包过大");
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (tiktok.Length > 0)
            {
                using var tt = zip.CreateEntry("tiktok.zip", CompressionLevel.NoCompression).Open();
                tt.Write(tiktok);
            }
            using var ks = zip.CreateEntry("kuaishou.json", CompressionLevel.NoCompression).Open();
            ks.Write(kuaishou);
        }
        return output.ToArray();
    }

    private static TikTokConfigPackageMeta ReadKuaishouMeta(JsonObject data, HttpResponseMessage response)
    {
        var owner = ReadHeader(response, ConfigOwnerHeader);
        if (owner.Length != 0 && (!long.TryParse(owner, out var userId) || userId <= 0))
            throw new InvalidDataException("快手云端备份归属无效。");
        return ReadMeta(data) with { OwnerId = owner };
    }

    private static bool MatchesMeta(HttpResponseMessage response, string prefix, TikTokConfigPackageMeta? meta)
    {
        var revision = ReadHeader(response, prefix + "Revision");
        var sha = ReadHeader(response, prefix + "Sha256");
        return meta is null ? revision.Length == 0 && sha.Length == 0 :
            revision == meta.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
            sha.Equals(meta.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(byte[]? TikTok, byte[]? Kuaishou)> ReadCombinedConfigAsync(
        byte[] body, TikTokConfigPackageMeta? tiktok, TikTokConfigPackageMeta? kuaishou, CancellationToken ct)
    {
        using var zip = new ZipArchive(new MemoryStream(body, writable: false), ZipArchiveMode.Read);
        if (zip.Entries.Count != (tiktok is null ? 0 : 1) + (kuaishou is null ? 0 : 1))
            throw new InvalidDataException("云端配置包分区不完整。");
        return (await ReadSectionAsync(zip, "tiktok.zip", tiktok, TikTokSectionLimit, ct).ConfigureAwait(false),
            await ReadSectionAsync(zip, "kuaishou.json", kuaishou, KuaishouSectionLimit, ct).ConfigureAwait(false));
    }

    private static async Task<byte[]?> ReadSectionAsync(ZipArchive zip, string name, TikTokConfigPackageMeta? meta,
        int limit, CancellationToken ct)
    {
        if (meta is null) return null;
        var entry = zip.GetEntry(name);
        if (entry is null || entry.Length > limit)
            throw new InvalidDataException("云端配置包分区无效。");
        await using var stream = entry.Open();
        var bytes = await ReadBoundedAsync(stream, limit, ct).ConfigureAwait(false);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(meta.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载的配置包校验失败。");
        return bytes;
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > limit)
                throw new InvalidDataException("下载的配置包过大。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static TikTokConfigSyncResult ApplyCombinedRestore(byte[]? tiktok, KuaishouCloudConfigRestore? kuaishou,
        IReadOnlyList<CloudDirectoryConflict> directories)
    {
        var messages = new List<string>();
        var changed = false;
        var ok = true;
        if (tiktok is not null)
        {
            var tempPath = Path.Combine(Path.GetTempPath(), "tiktok-config-download-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                File.WriteAllBytes(tempPath, tiktok);
                messages.Add(PublisherConfigTransfer.ImportFrom(tempPath, includeRunData: false, cloudDirectories: directories));
                changed = true;
            }
            catch (Exception ex)
            {
                messages.Add($"恢复 TikTok 配置失败：{ex.Message}");
                ok = false;
            }
            finally { TryDelete(tempPath); }
        }
        if (kuaishou is not null)
        {
            try
            {
                messages.Add(kuaishou.Apply());
                var options = kuaishou.Options;
                if (options.Failures.Count > 0) ok = false;
                changed |= options.Selection == null || options.RestoreDownload ||
                    options.Selection.Any(pair => pair.Value.Count > 0 && !options.Failures.ContainsKey(pair.Key));
            }
            catch (Exception ex)
            {
                messages.Add($"恢复快手配置失败：{ex.Message}");
                ok = false;
            }
        }
        return new(ok, string.Join(Environment.NewLine, messages), changed);
    }
}
