using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace TikTokPublisher.Core.Services;

public sealed partial class TikTokManagementConfigSyncService
{
    public async Task<KuaishouUploadReview> ReviewKuaishouUploadAsync(TikTokConfigUploadPackage package,
        TikTokConfigPackageMeta? expected, CancellationToken ct = default)
    {
        if (package.ReviewUpload == null) throw new InvalidOperationException("当前配置不支持差异预览。");
        package.ExpectedKuaishouRevision = expected?.Revision ?? 0;
        package.ReviewedMeta = expected;
        package.Reviewed = null;
        var result = await UploadMergedAsync(package, [], ct, preview: true).ConfigureAwait(false);
        if (!result.Ok || package.Reviewed == null) throw new InvalidOperationException(result.Message);
        return package.Reviewed;
    }

    private async Task<TikTokConfigSyncResult> UploadMergedAsync(TikTokConfigUploadPackage package, byte[] tiktok,
        CancellationToken ct, bool preview = false)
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
        if ((preview || package.Reviewed != null) && (package.ReviewedMeta?.Sha256 != meta.Meta?.Sha256 ||
            package.ReviewedMeta?.OwnerId != meta.Meta?.OwnerId))
            return new(false, "云端备份或归属已变化，请重新预览。");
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

        KuaishouUploadReview? review = null;
        if (preview || package.Reviewed != null)
        {
            CheckScope();
            using var fresh = preview ? null : PrepareUpload(true, includeKuaishouDirectories: true);
            var source = fresh ?? package;
            if (source.AccountScope != package.AccountScope || source.ReviewUpload == null)
                return new(false, "本机工作区已变更，请重新预览。");
            var previousKey = envelope == null ? null : await KuaishouKeyAsync(envelope, ct).ConfigureAwait(false);
            try
            {
                CheckScope();
                review = await Task.Run(() => source.ReviewUpload(previous, previousKey), ct).ConfigureAwait(false);
            }
            finally { if (previousKey != null) CryptographicOperations.ZeroMemory(previousKey); }
            CheckScope();
            if (preview)
            {
                package.Reviewed = review;
                return new(true, "");
            }
            var confirmed = package.Reviewed!;
            if (review.Stamp != confirmed.Stamp || confirmed.Options.Selection == null)
                return new(false, "本机配置已变更或尚未确认，请重新预览。");
            review.Options.RestoreDirectories = confirmed.Options.RestoreDirectories;
            review.Options.RestoreDownload = confirmed.Options.RestoreDownload;
            review.Options.Selection = confirmed.Options.Selection;
            if (!review.Options.Selection.Values.Any(keys => keys.Count > 0) &&
                !(review.Options.RestoreDownload && review.Options.Preview!().DownloadChanged))
                return new(false, "没有选中变更，云端备份未修改。");
            if (review.VerifyIdentityChanges is { } verify)
            {
                await verify(ct).ConfigureAwait(false);
                CheckScope();
            }
        }

        var failedPdfs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in package.KuaishouPDFs)
        {
            CheckScope();
            if (review != null && !package.Accounts.Any(a => a.PdfHash == file.Sha256 && review.Options.Includes(a.Id, "pdf")))
                continue;
            try { await UploadKuaishouPDFsAsync([file], ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidDataException)
            {
                if (review != null) return new(false, "所选承诺函上传失败，未提交配置，请重新预览。");
                failedPdfs.Add(file.Sha256);
            }
        }
        var excluded = package.Accounts.Where(a => a.Problem != null).Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var count = package.Accounts.Count(a => a.Problem == null);
        if (review != null) count = review.Options.Selection!.Values.Count(keys => keys.Count > 0);
        if (count == 0 && review == null) return new(false, "全部账号已跳过，未提交配置。");

        CheckScope();
        var issued = await KuaishouKeyAsync(null, ct).ConfigureAwait(false);
        byte[]? oldKey = null;
        var key = issued[..32];
        byte[] section;
        try
        {
            CheckScope();
            if (review == null && envelope != null) oldKey = await KuaishouKeyAsync(envelope, ct).ConfigureAwait(false);
            CheckScope();
            section = review?.Build(key, issued[32..]) ?? package.MergeBackup!(previous, oldKey, excluded, key, issued[32..], failedPdfs);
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
        if (!response.IsSuccessStatusCode || ReadOk(parsed) is not true)
            return new(false, $"上传配置失败：{ReadFailureMessage(response.StatusCode, parsed)}");
        if (review != null)
        {
            try
            {
                if (package.AccountScope != CurrentScope()) throw new InvalidOperationException();
                review.SaveBaseline();
            }
            catch (Exception) { return new(true, "云端已更新，但本机同步记录未保存，下次请再次核对差异。"); }
        }
        return new(true, count == 0 ? "已更新全局下载设置。" : $"配置上传成功，共上传 {count} 个快手账号。");
    }
}
