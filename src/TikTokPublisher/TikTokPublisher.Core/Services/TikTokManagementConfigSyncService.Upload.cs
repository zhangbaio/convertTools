using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace TikTokPublisher.Core.Services;

public sealed partial class TikTokManagementConfigSyncService
{
    private async Task<TikTokConfigSyncResult> UploadMergedAsync(TikTokConfigUploadPackage package, byte[] tiktok, CancellationToken ct)
    {
        void CheckScope()
        {
            ct.ThrowIfCancellationRequested();
            if (package.AccountScope != CurrentScope())
                throw new InvalidDataException("软件账号已切换，请重新选择上传配置。");
        }
        if (!package.Accounts.Any(a => a.Problem == null))
            return new(false, "没有可上传的快手账号，云端备份未变更。");

        CheckScope();
        var meta = await FetchPlatformMetaAsync(true, ct).ConfigureAwait(false);
        if (!meta.Ok) return new(false, "读取原云端备份失败，已停止上传。" + meta.Message);
        if (package.ExpectedKuaishouRevision is { } previewRevision && previewRevision != (meta.Meta?.Revision ?? 0))
            return new(false, "快手云端备份在确认期间已更新，请重新预览。");
        byte[]? previous = null;
        byte[]? envelope = null;
        if (meta.Meta is { } revision)
        {
            CheckScope();
            using var get = CreateRequest(HttpMethod.Get, CombinedConfigRoute + "?platform=kuaishou");
            using var download = await _http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!download.IsSuccessStatusCode || !MatchesMeta(download, "X-KS-Config-", revision) ||
                !string.Equals(revision.OwnerId, ReadHeader(download, ConfigOwnerHeader), StringComparison.Ordinal))
                return new(false, "无法核对原云端备份，已停止上传。请重新检测。");
            await using var stream = await download.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var body = await ReadBoundedAsync(stream, CombinedLimit, ct).ConfigureAwait(false);
            previous = (await ReadCombinedConfigAsync(body, null, revision, ct).ConfigureAwait(false)).Kuaishou
                ?? throw new InvalidDataException("原快手备份分区缺失。");
            using var doc = JsonDocument.Parse(previous);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("原快手备份格式无效。");
            if (doc.RootElement.TryGetProperty("wrappedKey", out var wrapped))
            {
                if (wrapped.ValueKind != JsonValueKind.String || !wrapped.TryGetBytesFromBase64(out envelope) || envelope.Length != 60)
                    throw new InvalidDataException("原备份密钥格式无效。");
            }
        }

        var failedPdfs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in package.KuaishouPDFs)
        {
            CheckScope();
            try { await UploadKuaishouPDFsAsync([file], ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidDataException)
            {
                failedPdfs.Add(file.Sha256);
            }
        }
        var excluded = package.Accounts.Where(a => a.Problem != null).Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var count = package.Accounts.Count(a => a.Problem == null);
        if (count == 0) return new(false, "全部账号已跳过，未提交配置。");

        CheckScope();
        var issued = await KuaishouKeyAsync(null, ct).ConfigureAwait(false);
        byte[]? oldKey = null;
        var key = issued[..32];
        byte[] section;
        try
        {
            CheckScope();
            if (envelope != null) oldKey = await KuaishouKeyAsync(envelope, ct).ConfigureAwait(false);
            CheckScope();
            section = package.MergeBackup!(previous, oldKey, excluded, key, issued[32..], failedPdfs);
        }
        finally
        {
            if (oldKey != null) CryptographicOperations.ZeroMemory(oldKey);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(issued);
        }
        var bytes = BuildCombinedConfig(tiktok, section);
        CheckScope();
        var latest = await FetchPlatformMetaAsync(true, ct).ConfigureAwait(false);
        if (!latest.Ok || latest.Meta?.Revision != meta.Meta?.Revision || latest.Meta?.Sha256 != meta.Meta?.Sha256 ||
            latest.Meta?.OwnerId != meta.Meta?.OwnerId)
            return new(false, "云端备份已变化或无法核对，未提交。请重新检测。");
        CheckScope();
        using var request = CreateRequest(HttpMethod.Put, CombinedConfigRoute);
        request.Headers.TryAddWithoutValidation("X-KS-Config-Expected-Revision",
            (meta.Meta?.Revision ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var parsed = SafeJson(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return response.IsSuccessStatusCode && ReadOk(parsed) is true
            ? new(true, $"配置上传成功，共上传 {count} 个快手账号。")
            : new(false, $"上传配置失败：{ReadFailureMessage(response.StatusCode, parsed)}");
    }
}
