using System.Text.Json;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services.VideoDedup;
using Ai = TikTokPublisher.Core.Services.TikTokAccountAiSettings;

namespace TikTokPublisher.Core.Services;

public sealed class TikTokWorkspaceTransfer : IWorkspaceAccountTransfer
{
    private sealed record Entry(TikTokAccountProfile Profile, TikTokAiTextPreset Text, TikTokAiImagePreset Image,
        Ai.Keys? Keys, string? Password, byte[]? Login, Asset? Seal, Asset? Template, Asset? Copyright);
    private sealed record Asset(string Extension, byte[] Bytes);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static List<TikTokAccountProfile> Read() => File.Exists(AppPaths.AccountsFile)
        ? JsonSerializer.Deserialize<List<TikTokAccountProfile>>(File.ReadAllBytes(AppPaths.AccountsFile), Json)
            ?? throw new InvalidDataException("无法读取本地 TikTok 账号。") : [];

    public WorkspaceAccountChoice[] ListLocal() =>
        Read().Select(x => new WorkspaceAccountChoice(x.Id, x.DisplayName)).ToArray();

    private static void ClearMachineFields(TikTokAccountProfile profile)
    {
        profile.TiktokProtectedLoginPassword = null;
        profile.LegacyLoginPassword = "";
        profile.TiktokLastLoginAt = profile.TiktokLastLoginEmail = "";
        profile.ProfileDir = profile.TiktokStorageStatePath = profile.LastWorkspace = profile.LastDownloadWorkspace = "";
        profile.TiktokArchiveRootDir = profile.TiktokUploadProfilePath = profile.TiktokExcelReportPath = "";
        profile.TiktokProofTemplateDocxPath = profile.TiktokProofSealPath = profile.TiktokCopyrightMaterialFilePath = "";
        profile.TiktokExternalBrowserCdpEndpoint = "";
        profile.TiktokSeriesUrl = new TikTokAccountProfile().TiktokSeriesUrl;
        profile.VideoDedupTemplateId = "";
    }

    private static byte[]? ReadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException($"文件缺失或超过 16 MB · {Path.GetFileName(path)}");
        return File.ReadAllBytes(path);
    }

    private static Asset? Capture(string path) =>
        ReadFile(path) is { } bytes ? new(Path.GetExtension(path).ToLowerInvariant(), bytes) : null;

    private static string Restore(Asset? file, string directory, string name, string fallback)
    {
        if (file == null) return fallback;
        if (file.Extension is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".docx" or ".pdf") ||
            file.Bytes.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("不支持的证明材料格式。");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + file.Extension);
        File.WriteAllBytes(path, file.Bytes);
        return path;
    }

    public WorkspacePackage ExportSelected(IReadOnlySet<string> ids, bool secrets)
    {
        var defaults = ClientSettingsStore.Load();
        var templates = VideoDedupTemplateCatalog.OpenDefault();
        return new("TikTok", Read().Where(x => ids.Contains(x.Id)).Select(profile =>
        {
            var ai = Ai.Apply(defaults, profile);
            var auth = profile.TiktokStorageStatePath;
            var entry = new Entry(profile, Ai.DefaultText(ai), Ai.DefaultImage(ai), secrets ?
                new(new(ai.AiTextEndpoint, ai.AiTextApiKey), new(ai.ImageModelEndpoint, ai.ImageModelApiKey)) : null,
                secrets ? profile.TiktokLoginPassword : null, secrets && File.Exists(auth) ? ReadFile(auth) : null,
                Capture(profile.TiktokProofSealPath), Capture(profile.TiktokProofTemplateDocxPath),
                Capture(profile.TiktokCopyrightMaterialFilePath));
            profile.AiOptions ??= TikTokAccountAiOptions.FromSettings(ai);
            profile.VideoDedupPreset = templates.CaptureRunPreset(VideoDedupTemplateAccount.ForTikTok(profile), null);
            profile.TiktokLoginEmail = profile.ResolveTikTokAccountName();
            if (!secrets) profile.TiktokProxyPassword = "";
            ClearMachineFields(profile);
            return new WorkspaceAccountData(profile.Id, profile.DisplayName, JsonSerializer.SerializeToUtf8Bytes(entry, Json));
        }).ToArray()) { ContainsSecrets = secrets };
    }

    private static Entry Parse(WorkspaceAccountData item)
    {
        var entry = JsonSerializer.Deserialize<Entry>(item.Data, Json);
        if (entry?.Profile == null || entry.Profile.Id != item.Id || string.IsNullOrWhiteSpace(entry.Profile.Name))
            throw new InvalidDataException("无效的 TikTok 档案。");
        return entry;
    }

    private static TikTokAccountProfile? Find(List<TikTokAccountProfile> local, TikTokAccountProfile profile)
    {
        var email = profile.ResolveTikTokAccountName().Trim();
        return local.SingleOrDefault(x => email.Length > 0
            ? x.ResolveTikTokAccountName().Trim().Equals(email, StringComparison.OrdinalIgnoreCase)
            : x.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase));
    }

    public WorkspaceAccountChoice[] Preview(WorkspacePackage package)
    {
        var local = Read();
        return package.Accounts.Select(x => new WorkspaceAccountChoice(x.Id, x.Name, Find(local, Parse(x).Profile) != null)).ToArray();
    }

    public Task<string> ImportAsync(WorkspacePackage package, IReadOnlySet<string> ids, string root, bool overwrite,
        bool secrets, CancellationToken ct)
    {
        ClientWorkspace.CheckCurrent();
        secrets &= package.ContainsSecrets;
        var local = Read();
        if (File.Exists(AppPaths.AccountsFile + ".sync-quarantine"))
            throw new InvalidOperationException("账号档案正在隔离，请先完成账号恢复。");
        var parent = Directory.CreateDirectory(Path.Combine(ClientWorkspace.WorkRoot(root), "TikTok")).FullName;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = Ai.Load().AccountKeys;
        var count = 0;
        var selected = package.Accounts.Where(x => ids.Contains(x.Id)).Select(Parse).ToArray();
        foreach (var entry in selected)
        {
            ct.ThrowIfCancellationRequested();
            var profile = entry.Profile;
            var old = Find(local, profile);
            if (old != null && !overwrite) continue;
            ClearMachineFields(profile);
            profile.Id = old?.Id ?? AccountStore.CreateAccountId();
            profile.ProfileDir = AppPaths.ProfileDirFor(profile.Id);
            profile.TiktokStorageStatePath = old?.TiktokStorageStatePath ?? AppPaths.DefaultStorageStatePath(profile.Id);
            var work = old?.TiktokUploadProfilePath;
            if (string.IsNullOrWhiteSpace(work) || !Directory.Exists(work))
                work = TikTokAccountBatchImporter.FindAvailablePath(parent, profile.DisplayName, names);
            names.Add(work);
            profile.LastWorkspace = profile.TiktokUploadProfilePath = Directory.CreateDirectory(work).FullName;
            profile.TiktokArchiveRootDir = !string.IsNullOrWhiteSpace(old?.TiktokArchiveRootDir)
                ? old.TiktokArchiveRootDir : Directory.CreateDirectory(Path.Combine(work, "archive")).FullName;
            profile.TiktokArchiveRootConfigMigrated = profile.TiktokProofAccountConfigMigrated = true;
            var assets = Path.Combine(profile.ProfileDir, "materials", Guid.NewGuid().ToString("N"));
            profile.TiktokProofSealPath = Restore(entry.Seal, assets, "seal", old?.TiktokProofSealPath ?? "");
            profile.TiktokProofTemplateDocxPath = Restore(entry.Template, assets, "template", old?.TiktokProofTemplateDocxPath ?? "");
            profile.TiktokCopyrightMaterialFilePath = Restore(entry.Copyright, assets, "copyright", old?.TiktokCopyrightMaterialFilePath ?? "");
            if (secrets && entry.Login is { Length: > 0 } bytes)
            {
                using var login = JsonDocument.Parse(bytes);
                if (login.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("登录状态无效。");
                Directory.CreateDirectory(assets);
                profile.TiktokStorageStatePath = Path.Combine(assets, "login.json");
                File.WriteAllBytes(profile.TiktokStorageStatePath, bytes);
            }
            if (!secrets)
            {
                profile.TiktokProxyPassword = "";
                if (old != null)
                {
                    profile.TiktokProxyEnabled = old.TiktokProxyEnabled;
                    profile.TiktokProxyType = old.TiktokProxyType;
                    profile.TiktokProxyHost = old.TiktokProxyHost;
                    profile.TiktokProxyPort = old.TiktokProxyPort;
                    profile.TiktokProxyUsername = old.TiktokProxyUsername;
                    profile.TiktokProxyPassword = old.TiktokProxyPassword;
                }
            }
            var password = secrets && !string.IsNullOrEmpty(entry.Password)
                ? entry.Password : old?.TiktokLoginPassword ?? "";
            if (OperatingSystem.IsWindows()) profile.SetProtectedLoginPassword(password);
            else profile.TiktokLoginPassword = password;
            var text = entry.Text with { Id = "import-text-" + profile.Id, Name = profile.DisplayName + " · 文本" };
            var image = entry.Image with { Id = "import-image-" + profile.Id, Name = profile.DisplayName + " · 图片" };
            if (profile.AiOptions != null)
                profile.AiOptions = profile.AiOptions with { TextPresetId = text.Id, ImagePresetId = image.Id };
            Ai.Save(profile.Id, secrets && entry.Keys != null ? entry.Keys : keys.GetValueOrDefault(profile.Id) ?? new(), [text], [image]);
            if (profile.VideoDedupPreset != null)
                VideoDedupTemplateCatalog.OpenDefault().SaveAccountConfiguration(VideoDedupTemplateAccount.ForTikTok(profile),
                    null, profile.DisplayName, profile.VideoDedupPreset);
            if (old == null) local.Add(profile);
            else local[local.IndexOf(old)] = profile;
            count++;
        }
        ClientWorkspace.CheckCurrent();
        if (count > 0) AccountStore.SaveAccounts(local);
        return Task.FromResult($"TikTok 已导入 {count} 个账号，跳过 {selected.Length - count} 个。");
    }
}
