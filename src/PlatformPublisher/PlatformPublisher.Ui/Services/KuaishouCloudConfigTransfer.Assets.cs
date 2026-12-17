using System.Security.Cryptography;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using ShortDrama.Infrastructure.Imaging;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer
{
    private static Dictionary<string, string> CaptureKeys(Dictionary<string, string> accountKeys,
        Dictionary<string, string>? backup, IEnumerable<string> endpoints, string? activeEndpoint,
        PlatformAiKeyConfiguration? platform, PlatformAiModelPreset? selected)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints)
        {
            var id = KuaishouAccountAiOptions.EndpointKey(endpoint);
            var key = KuaishouAccountAiSettings.ResolveKey(accountKeys, backup, endpoint,
                id == KuaishouAccountAiOptions.EndpointKey(activeEndpoint) ? platform : null, selected);
            if (id.Length > 0 && !string.IsNullOrWhiteSpace(key)) keys[id] = key;
        }
        return keys;
    }

    internal static Dictionary<string, string>? RestoreBackupKeys(Dictionary<string, string> overrides,
        Dictionary<string, string>? previous, Dictionary<string, string>? incoming, IEnumerable<string> endpoints,
        PlatformAiKeyConfiguration? platform)
    {
        if (incoming == null) return previous;
        var keys = MergeKeys(previous ?? new(), incoming, endpoints);
        foreach (var endpoint in keys.Keys.ToArray())
            if (!string.IsNullOrWhiteSpace(overrides.GetValueOrDefault(endpoint)) ||
                !string.IsNullOrWhiteSpace(platform?.Resolve(endpoint)))
                keys.Remove(endpoint);
        return keys.Count == 0 ? null : keys;
    }

    private static Dictionary<string, string> MergeKeys(Dictionary<string, string> local,
        Dictionary<string, string>? incoming, IEnumerable<string> endpoints)
    {
        var result = new Dictionary<string, string>(local, StringComparer.Ordinal);
        if (incoming is null) return result;
        foreach (var endpoint in endpoints)
        {
            var id = KuaishouAccountAiOptions.EndpointKey(endpoint);
            if (id.Length > 0 && incoming.TryGetValue(id, out var key) && !string.IsNullOrWhiteSpace(key))
                result[id] = key;
        }
        return result;
    }

    private static byte[]? ReadAsset(string path, bool template)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > 4 * 1024 * 1024)
            throw new InvalidDataException($"承诺函附件「{file.Name}」不存在或超过 4 MB。");
        var bytes = File.ReadAllBytes(path);
        _ = AssetExtension(bytes, template);
        return bytes;
    }

    private static string AssetExtension(byte[] bytes, bool template)
    {
        if (template && bytes.AsSpan().StartsWith("PK\x03\x04"u8))
        {
            using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(bytes, false));
            if (archive.GetEntry("word/document.xml") is not null) return ".docx";
        }
        if (!template && bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
        if (!template && bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 })) return ".jpg";
        throw new InvalidDataException("承诺函模板需为 DOCX，印章需为 PNG 或 JPEG。");
    }

    private string RestoreAsset(byte[] bytes, bool template)
    {
        var directory = Path.Combine(Path.GetDirectoryName(database.Path)!, "cloud-commitment-assets");
        var hash = SHA256.HashData(bytes);
        var path = Path.Combine(directory, Convert.ToHexString(hash) + AssetExtension(bytes, template));
        if (File.Exists(path) && SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(hash)) return path;
        Directory.CreateDirectory(directory);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(pending, bytes);
            File.Move(pending, path, overwrite: true);
            return path;
        }
        finally { File.Delete(pending); }
    }

    private static string ImageTemplateId(KuaishouPersonalConfig config, string edition)
    {
        var id = edition == "enterprise" ? config.EnterpriseProjectImageTemplateId : config.PersonalProjectImageTemplateId;
        return TikTokProjectImageTemplateCatalog.RuntimeId(string.IsNullOrWhiteSpace(id) ? config.ProjectImageTemplateId : id);
    }

    private static Dictionary<string, byte[]>? ReadImageTemplate(KuaishouPersonalConfig config, string edition, string? root)
    {
        if (Directory.Exists(config.RestoredProjectImageRoot)) root = config.RestoredProjectImageRoot;
        if (string.IsNullOrWhiteSpace(root)) return null;
        if (File.Exists(root)) root = Path.GetDirectoryName(root);
        if (!Directory.Exists(root)) return null;
        var id = ImageTemplateId(config, edition);
        var directory = ProjectImageTemplateCatalog.Discover(root).FirstOrDefault(t => t.Id == id)?.TemplateDirectory;
        if (directory is null) return null;
        var manifest = ProjectImageTemplateManifest.Load(directory);
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        foreach (var name in manifest.Templates.Select(t => t.File).Prepend("template.json").Distinct())
        {
            ValidateTemplateName(name);
            var file = new FileInfo(Path.Combine(directory, name));
            if (!file.Exists || file.LinkTarget is not null || (size += file.Length) > 4 * 1024 * 1024)
                throw new InvalidDataException("自定义工程图模板缺少文件、包含链接或超过 4 MB。");
            result.Add(name, File.ReadAllBytes(file.FullName));
        }
        return result;
    }

    private static void ValidateTemplateName(string name)
    {
        if (name == "template.json") return;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\', ':']) >= 0 ||
            name != Path.GetFileName(name) || Path.GetExtension(name).ToLowerInvariant() is not (".png" or ".jpeg" or ".jpg" or ".webp"))
            throw new InvalidDataException("工程图模板图片名称无效。");
    }

    private string RestoreImageTemplate(Dictionary<string, byte[]> files, string expectedId)
    {
        if (!files.ContainsKey("template.json")) throw new InvalidDataException("工程图模板缺少清单。");
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(files)));
        var root = Path.Combine(Path.GetDirectoryName(database.Path)!, "cloud-project-images", hash);
        Directory.CreateDirectory(root);
        foreach (var (name, bytes) in files)
        {
            ValidateTemplateName(name);
            var path = Path.Combine(root, name);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) continue;
            var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(pending, bytes);
                File.Move(pending, path, true);
            }
            finally { File.Delete(pending); }
        }
        var template = ProjectImageTemplateManifest.Load(root);
        if (template.Id != expectedId || template.Templates.Count == 0 ||
            template.Templates.Any(page => !files.ContainsKey(page.File)))
            throw new InvalidDataException("工程图模板与所选配置不匹配。");
        return root;
    }

    private async Task<string> CheckRestoredAsync(ChangePlan[] accounts, KuaishouRestoreOptions options,
        IReadOnlyDictionary<string, KuaishouCloudLoginState.Snapshot>? restored, CancellationToken ct, bool verifyOnline, List<CloudRestoreIssue> results)
    {
        results.Clear();
        var local = ReadAccounts().ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>();
        if (downloadSettings is not null)
        {
            var source = DramaSourceConfigurationValidator.Check(downloadSettings.Load());
            if (!source.IsConfigured) lines.Add(source.Message);
        }
        var templates = ProjectImageTemplateCatalog.DiscoverDefaultRoots()
            .SelectMany(root => ProjectImageTemplateCatalog.Discover(root)).Select(t => t.Id).ToHashSet();
        foreach (var change in accounts)
        {
            ct.ThrowIfCancellationRequested();
            if (!local.TryGetValue(change.Destination?.Id ?? change.NewId ?? change.Source.Id, out var account)) continue;
            var edition = change.Source.Edition;
            if (!KuaishouAccountEdition.TryGetPlatform(edition, out var platform))
            {
                results.Add(new(account.Id, account.Name, edition, "请选择账号类型", false, false));
                lines.Add($"{account.Name} · 请选择账号类型");
                continue;
            }
            var config = ReadConfig(account);
            var enterprise = platform == PublishPlatform.KuaishouEnterpriseRevenue;
            var issues = new List<string>();
            if (!Directory.Exists(WorkPath(account, edition))) issues.Add("工作目录不可用");
            var archive = ArchivePath(account, edition);
            if (archive.Length > 0 && !Directory.Exists(archive)) issues.Add("归档目录不可用");
            var missing = restored?.GetValueOrDefault(change.Source.Id)?.Missing ?? [];
            var needsPdf = ReadPdfHash(config.CommitmentPdfPath) == null && !File.Exists(config.CommitmentTemplateDocxPath);
            if (needsPdf)
                issues.Add(missing.FirstOrDefault(m => m.StartsWith("承诺函")) ?? "缺少承诺函");
            if (missing.Contains("印章") && !File.Exists(config.CommitmentSealPath)) issues.Add("缺少印章");
            if (missing.Contains("视频去重")) issues.Add("请检查视频去重配置");
            var templateId = ImageTemplateId(config, edition);
            if (!templates.Contains(templateId) && !ProjectImageTemplateCatalog.Discover(config.RestoredProjectImageRoot).Any(t => t.Id == templateId))
                issues.Add("请检查工程图模板");
            if (enterprise ? config.NativeProducerCredit.Name.Length == 0 :
                string.IsNullOrWhiteSpace(config.Username) && string.IsNullOrWhiteSpace(config.RealName))
                issues.Add("缺少制片人");
            if (string.IsNullOrWhiteSpace(config.KuaishouNickname)) issues.Add("缺少快手昵称");
            if (enterprise && KuaishouPersonalFormResolver.ReadConfiguredCrewMember(config.DirectorInfoJson, "男").Name.Length == 0)
                issues.Add("缺少导演");
            if (enterprise && KuaishouPersonalFormResolver.ReadConfiguredCrewMember(config.ScreenwriterInfoJson, "女").Name.Length == 0)
                issues.Add("缺少编剧");
            try
            {
                var settings = KuaishouAccountAiSettings.Load(account.Id, aiStore);
                if (ViewModels.MainWindowViewModel.CheckKuaishouAiConfiguration(settings, true, true).Count > 0)
                    issues.Add("请检查 AI 模型和密钥");
            }
            catch (InvalidOperationException) { issues.Add("请重新选择 AI 预设"); }
            var checkLogin = verifyOnline && (options.Includes(change.Source.Id, "session") ||
                options.Includes(change.Source.Id, "credentials"));
            if (!checkLogin)
            {
                if (KuaishouCloudLoginState.Read(AuthStatePath(account, edition)) is null)
                {
                    var saved = credentials.Load(account.Id, platform);
                    issues.Add(string.IsNullOrWhiteSpace(saved.LoginPhone) || string.IsNullOrEmpty(saved.LoginPassword)
                        ? "请登录快手" : "已保存账号密码，登录态待更新");
                }
            }
            else
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    using var session = KuaishouApiSession.Open(AuthStatePath(account, edition));
                    await new KuaishouNativeDraftClient(session).CheckAccountAsync(config, platform, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (KuaishouQueueSessionManager.IsExpired(ex))
                {
                    var saved = credentials.Load(account.Id, platform);
                    if (!options.Credentials || !options.Includes(change.Source.Id, "credentials") || change.Destination is not null && string.IsNullOrWhiteSpace(change.TargetPlatformId) ||
                        restored?.GetValueOrDefault(change.Source.Id)?.Phone is null ||
                        string.IsNullOrWhiteSpace(saved.LoginPhone) || string.IsNullOrEmpty(saved.LoginPassword))
                        issues.Add("请扫码登录");
                    else
                    {
                        try
                        {
                            var job = new PublishJob { AccountId = account.Id, AccountName = account.Name, Platform = platform };
                            await KuaishouPasswordLogin.SignInAsync(job, config.ResolveUploadPortal(), saved.LoginPhone,
                                saved.LoginPassword, timeout.Token).ConfigureAwait(false);
                        }
                        catch (Exception) when (!ct.IsCancellationRequested) { issues.Add("请重新登录或完成安全验证"); }
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested) { issues.Add("登录状态待核实"); }
            }
            if (!checkLogin && issues.Count == 0) continue;
            var label = string.IsNullOrWhiteSpace(config.KuaishouNickname) ? account.Name : config.KuaishouNickname;
            if (issues.Count > 0)
                results.Add(new(account.Id, label, edition, string.Join("，", issues),
                    issues.Any(issue => issue.Contains("登录") || issue.Contains("扫码")), needsPdf));
            lines.Add($"{label} · " + (issues.Count == 0 ? "上传配置检查通过" : string.Join("，", issues)));
        }
        if (!verifyOnline) lines.Insert(0, "本机配置检查（未联网验证快手登录态）" + (lines.Count == 0 ? "通过。" : ""));
        return string.Join(Environment.NewLine, lines);
    }
}
