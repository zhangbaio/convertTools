using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Core.Services;

public static class PublisherConfigTransfer
{
    private const int Version = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static void ExportTo(string zipPath, bool includeRunData, bool deduplicateSeals = false)
    {
        var accounts = ReadAccounts(AppPaths.AccountsFile);
        var activeId = ReadActiveAccountId(AppPaths.ActiveAccountFile);
        var manifest = new ConfigManifest
        {
            Version = Version,
            ExportedAt = DateTimeOffset.Now.ToString("O"),
            ActiveAccountId = activeId,
            Scope = includeRunData ? "data" : "config",
        };

        var tempRoot = Path.Combine(Path.GetTempPath(), "tiktok-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dedupCatalog = VideoDedupTemplateCatalog.OpenDefault();
            var dedup = dedupCatalog.Load();
            manifest.DedupTemplates = dedup.Templates.Where(VideoDedupTemplateCatalog.NeedsBackup).ToArray();
            if (File.Exists(AppPaths.AccountsFile))
            {
                var destination = Path.Combine(tempRoot, "accounts.json");
                manifest.DedupTemplateSelections = dedupCatalog.CaptureAccountSelections(accounts, dedup);
                var accountJson = JsonNode.Parse(File.ReadAllText(AppPaths.AccountsFile))!.AsArray();
                var dedupSelectionsBackedUp = accounts.Any(account =>
                    !string.IsNullOrWhiteSpace(account.VideoDedupTemplateId) || account.VideoDedupPreset is not null);
                foreach (var account in accountJson.OfType<JsonObject>())
                {
                    var retiredKeys = account.Select(property => property.Key).Where(key =>
                        string.Equals(key, "tiktokProjectConcurrency", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(key, "tiktok_project_concurrency", StringComparison.OrdinalIgnoreCase) ||
                        (dedupSelectionsBackedUp && IsLegacyDedupSetting(key))).ToArray();
                    foreach (var key in retiredKeys) account.Remove(key);
                }
                File.WriteAllText(destination, accountJson.ToJsonString(JsonOptions));
            }
            if (File.Exists(AppPaths.ActiveAccountFile))
                File.Copy(AppPaths.ActiveAccountFile, Path.Combine(tempRoot, "active-account.json"), overwrite: true);
            if (includeRunData)
            {
                CopyFile(TikTokExcelExportService.ResolveReportPath(), SharedReportPath(tempRoot), out var hasSharedExcel);
                manifest.HasSharedExcel = hasSharedExcel;
                if (File.Exists(AppPaths.AppDatabaseFile))
                {
                    var backupPath = Path.Combine(tempRoot, "app.db");
                    BackupSqlite(AppPaths.AppDatabaseFile, backupPath);
                    SanitizeSettingsDatabase(backupPath);
                    manifest.HasAppDatabase = true;
                }
            }
            else
            {
                var settings = ReadAppSettings(AppPaths.AppDatabaseFile);
                if (settings.Count > 0)
                {
                    File.WriteAllText(
                        Path.Combine(tempRoot, "app-settings.json"),
                        JsonSerializer.Serialize(settings, JsonOptions));
                    manifest.HasAppSettings = true;
                }
            }

            var sealOwners = new Dictionary<string, string>();
            foreach (var account in accounts)
            {
                var entry = new ConfigAccountEntry
                {
                    Id = account.Id,
                    Name = account.DisplayName,
                    Workspace = ConfiguredWorkspace(account),
                    Seal = SafeFullPath(account.TiktokProofSealPath),
                    ProofTemplate = SafeFullPath(account.TiktokProofTemplateDocxPath),
                    Archive = SafeFullPath(account.TiktokArchiveRootDir),
                };
                if (includeRunData)
                    CopyProfile(account, tempRoot, entry);
                else
                    CopyLoginState(account, tempRoot, entry);
                var sealCopy = Path.Combine(tempRoot, "seals", account.Id, Path.GetFileName(entry.Seal));
                CopyFile(entry.Seal, sealCopy, out var hasSeal);
                entry.HasSeal = hasSeal;
                if (hasSeal && deduplicateSeals)
                {
                    string hash;
                    using (var sealStream = File.OpenRead(sealCopy))
                        hash = Convert.ToHexString(SHA256.HashData(sealStream));
                    if (sealOwners.TryGetValue(hash, out var ownerId))
                    {
                        entry.SealOwnerAccountId = ownerId;
                        File.Delete(sealCopy);
                    }
                    else
                    {
                        sealOwners.Add(hash, account.Id);
                    }
                }
                CopyFile(
                    entry.ProofTemplate,
                    Path.Combine(tempRoot, "proof-templates", account.Id, Path.GetFileName(entry.ProofTemplate)),
                    out var hasProofTemplate);
                entry.HasProofTemplate = hasProofTemplate;
                if (includeRunData)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Workspace) &&
                        File.Exists(WorkspaceDatabaseLocation.Resolve(entry.Workspace).Path))
                    {
                        var exported = Path.Combine(tempRoot, "queues", account.Id, "queue.db");
                        WorkspaceDatabaseMigration.BackupWorkspace(entry.Workspace, exported);
                        entry.HasQueueDatabase = true;
                        manifest.QueueProjectCount += CountRows(exported, "SELECT COUNT(*) FROM upload_projects");
                        manifest.ArchiveRecordCount += CountRows(exported, "SELECT COUNT(*) FROM archive_projects");
                    }
                }

                manifest.Accounts.Add(entry);
            }

            File.WriteAllText(Path.Combine(tempRoot, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOptions));
            CreateZip(tempRoot, zipPath);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    public static ConfigPackageInfo Inspect(string zipPath)
    {
        var manifest = ReadManifest(zipPath);
        var ending = manifest.IncludesRunData
            ? "可以选择只导入配置，或连运行数据一起导入。连数据导入会先把本机主库和队列库备份为 .bak。软件授权不会改变。"
            : "这份包只有配置。导入后按账号 ID 或名称覆盖已有账号，并合并系统设置。本机队列、Excel 和上传记录不会改变。软件授权不会改变。";
        return new ConfigPackageInfo(BuildSummary(manifest, ending, packageContents: true), manifest.IncludesRunData);
    }

    public static IReadOnlyList<CloudDirectoryConflict> CompareCloudDirectories(byte[] package, string sourceDevice)
    {
        using var zip = new ZipArchive(new MemoryStream(package, writable: false), ZipArchiveMode.Read);
        var entry = zip.GetEntry("accounts.json");
        if (entry is null) return [];
        if (entry.Length > 8 << 20) throw new InvalidDataException("云端账号配置过大。");
        using var stream = entry.Open();
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("云端账号清单无效。");
        var local = ReadAccounts(AppPaths.AccountsFile);
        var differences = new List<CloudDirectoryConflict>();
        foreach (var raw in document.RootElement.EnumerateArray())
        {
            var account = raw.Deserialize<TikTokAccountProfile>(JsonOptions) ??
                throw new InvalidDataException("云端账号清单无效。");
            var existing = local.FirstOrDefault(item => item.Id == account.Id ||
                string.Equals(item.Name, account.Name, StringComparison.OrdinalIgnoreCase));
            var work = WorkPath(account);
            if (raw.TryGetProperty("tiktokUploadProfilePath", out _) || raw.TryGetProperty("lastWorkspace", out _))
                differences.Add(new(account.Id, $"TikTok · {account.Name}", WorkPath(existing), work, localAccountId: existing?.Id) { SourceDevice = sourceDevice });
        }
        return differences;
    }

    private static string WorkPath(TikTokAccountProfile? account) =>
        !string.IsNullOrWhiteSpace(account?.TiktokUploadProfilePath) ? account.TiktokUploadProfilePath : account?.LastWorkspace ?? "";

    public static string ImportFrom(string zipPath, bool includeRunData, IReadOnlyList<CloudDirectoryConflict>? cloudDirectories = null)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "tiktok-config-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            ExtractZip(zipPath, tempRoot);
            var manifest = ReadManifestFile(Path.Combine(tempRoot, "manifest.json"));
            var importedAccounts = ReadAccounts(Path.Combine(tempRoot, "accounts.json"));
            var current = ReadAccounts(AppPaths.AccountsFile);
            if (ClientWorkspace.Active)
            {
                foreach (var profile in importedAccounts)
                {
                    if (string.IsNullOrWhiteSpace(profile.Id) || profile.Id is "." or ".." ||
                        profile.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || profile.Id.Contains('/') || profile.Id.Contains('\\'))
                        throw new InvalidDataException("配置包账号 ID 无效。");
                    if (cloudDirectories == null)
                    {
                        ClientWorkspace.CheckDirectory(profile.LastWorkspace);
                        ClientWorkspace.CheckDirectory(profile.TiktokUploadProfilePath);
                        ClientWorkspace.CheckDirectory(profile.TiktokArchiveRootDir);
                    }
                    profile.TiktokProofSealPath = profile.TiktokProofTemplateDocxPath = "";
                    profile.LastDownloadWorkspace = profile.TiktokExcelReportPath = "";
                }
            }
            if (cloudDirectories is not null)
            {
                foreach (var account in importedAccounts)
                {
                    var existing = current.FirstOrDefault(item => item.Id == account.Id ||
                        string.Equals(item.Name, account.Name, StringComparison.OrdinalIgnoreCase));
                    var workspace = WorkPath(existing);
                    var useSelectedWorkspace = false;
                    foreach (var choice in cloudDirectories.Where(item => item.AccountId == account.Id))
                    {
                        if (!CloudDirectoryConflict.PathsMatch(workspace, choice.Local))
                            throw new InvalidOperationException("本机目录已变更，请重新下载并确认。");
                        if (!choice.KeepLocal)
                        {
                            choice.PrepareSelectedDirectory();
                            workspace = choice.Selected;
                            useSelectedWorkspace = true;
                        }
                    }
                    account.TiktokUploadProfilePath = useSelectedWorkspace ? workspace : existing?.TiktokUploadProfilePath ?? "";
                    account.LastWorkspace = useSelectedWorkspace ? workspace : existing?.LastWorkspace ?? "";
                    account.TiktokArchiveRootDir = existing?.TiktokArchiveRootDir ?? "";
                }
            }
            var applyData = includeRunData && manifest.IncludesRunData;
            var notes = new List<string>();
            if (applyData)
            {
                if (manifest.HasAppDatabase)
                {
                    var databasePath = Path.Combine(tempRoot, "app.db");
                    SanitizeSettingsDatabase(databasePath);
                    RestoreAppDatabase(databasePath);
                }
                if (manifest.HasSharedExcel)
                    CopyFile(SharedReportPath(tempRoot), TikTokExcelExportService.ResolveReportPath(), out _);
            }
            else
            {
                RestoreSettingsOnly(tempRoot, preserveKuaishou: cloudDirectories is not null);
            }

            foreach (var account in importedAccounts)
            {
                var entry = manifest.Accounts.FirstOrDefault(item => item.Id == account.Id);
                RestoreProfile(tempRoot, account);
                RestoreSeal(tempRoot, account, entry, notes);
                RestoreProofTemplate(tempRoot, account, entry, notes);
                if (applyData)
                {
                    if (!manifest.HasSharedExcel)
                        RestoreExcel(tempRoot, account, entry, notes);
                    RestoreQueue(tempRoot, account, entry, notes);
                }
                var index = current.FindIndex(item =>
                    item.Id == account.Id ||
                    string.Equals(item.Name, account.Name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                    current[index] = account;
                else
                    current.Add(account);
            }

            AccountStore.SaveAccounts(current);
            if (manifest.DedupTemplateSelections is not null || manifest.DedupTemplates is not null)
            {
                try
                {
                    VideoDedupTemplateCatalog.OpenDefault().ImportAccountSelections(
                        manifest.DedupTemplateSelections, importedAccounts, manifest.DedupTemplates);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    notes.Add($"账号已导入，视频去重配置未更新：{ex.Message}");
                }
            }
            var activeId = manifest.ActiveAccountId;
            if (current.All(item => item.Id != activeId))
                activeId = current.FirstOrDefault()?.Id ?? "";
            File.WriteAllText(
                AppPaths.ActiveAccountFile,
                JsonSerializer.Serialize(new ActiveAccountPointer { ActiveAccountId = activeId }, JsonOptions));

            var ending = applyData
                ? "导入完成。运行数据已覆盖，原主库和队列库已备份为 .bak。软件授权未改变。"
                : "导入完成。只更新了配置、登录态和系统设置。本机队列、Excel 和上传记录未改变。软件授权未改变。";
            var summary = BuildSummary(manifest, ending, packageContents: applyData);
            if (notes.Count > 0)
                summary += Environment.NewLine + string.Join(Environment.NewLine, notes);
            return summary;
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static void RestoreSettingsOnly(string tempRoot, bool preserveKuaishou)
    {
        var settingsFile = Path.Combine(tempRoot, "app-settings.json");
        if (File.Exists(settingsFile))
        {
            var rows = JsonSerializer.Deserialize<List<AppSettingRow>>(File.ReadAllText(settingsFile), JsonOptions) ?? [];
            UpsertAppSettings(rows, preserveKuaishou);
            return;
        }

        var database = Path.Combine(tempRoot, "app.db");
        if (File.Exists(database))
            UpsertAppSettings(ReadAppSettings(database), preserveKuaishou);
    }

    private static void RestoreAppDatabase(string extractedDb)
    {
        if (!File.Exists(extractedDb))
            return;
        Directory.CreateDirectory(AppPaths.DataRoot);
        if (File.Exists(AppPaths.AppDatabaseFile))
            BackupSqlite(AppPaths.AppDatabaseFile, AppPaths.AppDatabaseFile + ".bak");
        BackupSqlite(extractedDb, AppPaths.AppDatabaseFile);
    }

    private static void RestoreProfile(string tempRoot, TikTokAccountProfile account)
    {
        var source = Path.Combine(tempRoot, "profiles", account.Id);
        account.ProfileDir = AppPaths.ProfileDirFor(account.Id);
        account.TiktokStorageStatePath = AppPaths.DefaultStorageStatePath(account.Id);
        if (!Directory.Exists(source))
            return;
        CopyDirectory(source, account.ProfileDir);
    }

    private static void RestoreSeal(string tempRoot, TikTokAccountProfile account, ConfigAccountEntry? entry, List<string> notes)
    {
        var ownerId = entry?.SealOwnerAccountId;
        if (ownerId is not null &&
            (string.IsNullOrWhiteSpace(ownerId) || ownerId.EndsWith('.') || ownerId.EndsWith(' ') ||
             ownerId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidOperationException("配置包包含无效印章引用");
        var sealDir = Path.Combine(tempRoot, "seals", ownerId ?? account.Id);
        var source = Directory.Exists(sealDir)
            ? Directory.EnumerateFiles(sealDir).FirstOrDefault()
            : null;
        if (string.IsNullOrWhiteSpace(source))
            return;
        var original = entry?.Seal ?? "";
        var parent = string.IsNullOrWhiteSpace(original) ? "" : Path.GetDirectoryName(original);
        string dest;
        if (!ClientWorkspace.Active && !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            dest = original;
        else
        {
            dest = Path.Combine(account.ProfileDir, Path.GetFileName(string.IsNullOrEmpty(original) ? source : original));
            if (!string.IsNullOrWhiteSpace(original))
                notes.Add($"「{account.DisplayName}」印章原目录不存在，已改存到账号目录。");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(source, dest, overwrite: true);
        account.TiktokProofSealPath = dest;
    }

    private static void RestoreProofTemplate(string tempRoot, TikTokAccountProfile account, ConfigAccountEntry? entry, List<string> notes)
    {
        var source = Directory.Exists(Path.Combine(tempRoot, "proof-templates", account.Id))
            ? Directory.EnumerateFiles(Path.Combine(tempRoot, "proof-templates", account.Id)).FirstOrDefault()
            : null;
        if (string.IsNullOrWhiteSpace(source))
            return;
        var original = entry?.ProofTemplate ?? "";
        var parent = string.IsNullOrWhiteSpace(original) ? "" : Path.GetDirectoryName(original);
        string dest;
        if (!ClientWorkspace.Active && !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            dest = original;
        else
        {
            dest = Path.Combine(account.ProfileDir, Path.GetFileName(source));
            if (!string.IsNullOrWhiteSpace(original))
                notes.Add($"「{account.DisplayName}」证明材料模板原目录不存在，已改存到账号目录。");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(source, dest, overwrite: true);
        account.TiktokProofTemplateDocxPath = dest;
    }

    private static string SharedReportPath(string packageRoot) =>
        Path.Combine(packageRoot, "excel", "tiktok_upload_records.xlsx");

    private static void RestoreExcel(string tempRoot, TikTokAccountProfile account, ConfigAccountEntry? entry, List<string> notes)
    {
        var source = Directory.Exists(Path.Combine(tempRoot, "excel", account.Id))
            ? Directory.EnumerateFiles(Path.Combine(tempRoot, "excel", account.Id)).FirstOrDefault()
            : null;
        if (string.IsNullOrWhiteSpace(source))
            return;
        var original = entry?.Excel ?? "";
        var parent = string.IsNullOrWhiteSpace(original) ? "" : Path.GetDirectoryName(original);
        var workspace = ConfiguredWorkspace(account);
        string dest;
        if (!ClientWorkspace.Active && !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            dest = original;
        else if (!string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace))
        {
            dest = Path.Combine(workspace, Path.GetFileName(source));
            notes.Add($"「{account.DisplayName}」Excel 原目录不存在，已改存到工作目录。");
        }
        else
        {
            dest = Path.Combine(AppPaths.DataRoot, "reports", account.Id, Path.GetFileName(source));
            notes.Add($"「{account.DisplayName}」Excel 原目录不存在，已改存到报告目录。");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(source, dest, overwrite: true);
    }

    private static void RestoreQueue(string tempRoot, TikTokAccountProfile account, ConfigAccountEntry? entry, List<string> notes)
    {
        var source = Path.Combine(tempRoot, "queues", account.Id, "queue.db");
        if (!File.Exists(source))
            return;
        var workspace = ConfiguredWorkspace(account);
        if (!string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace))
        {
            var location = WorkspaceDatabaseLocation.Resolve(workspace);
            if (location.IsInMainDatabase)
            {
                WorkspaceDatabaseMigration.RestoreWorkspace(workspace, location, source);
                return;
            }
            if (File.Exists(location.Path))
                BackupSqlite(location.Path, location.Path + ".bak");
            BackupSqlite(source, location.Path);
            return;
        }

        var holding = Path.Combine(AppPaths.DataRoot, "import-holding", account.Id, WorkspaceQueuePaths.QueueDatabaseFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(holding)!);
        BackupSqlite(source, holding);
        notes.Add($"「{account.DisplayName}」工作目录不存在：{workspace}。队列库已暂存到 {holding}");
    }

    private static void CopyLoginState(TikTokAccountProfile account, string tempRoot, ConfigAccountEntry entry)
    {
        var profileDir = string.IsNullOrWhiteSpace(account.ProfileDir)
            ? AppPaths.ProfileDirFor(account.Id)
            : account.ProfileDir;
        var dest = Path.Combine(tempRoot, "profiles", account.Id, "tiktok_auth_state.json");
        foreach (var source in new[] { Path.Combine(profileDir, "tiktok_auth_state.json"), account.TiktokStorageStatePath })
        {
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                continue;
            if (!TryCopyShared(source, dest))
                continue;
            entry.HasLoginState = true;
            return;
        }
    }

    private static void CopyProfile(TikTokAccountProfile account, string tempRoot, ConfigAccountEntry entry)
    {
        var profileDir = string.IsNullOrWhiteSpace(account.ProfileDir)
            ? AppPaths.ProfileDirFor(account.Id)
            : account.ProfileDir;
        if (Directory.Exists(profileDir))
        {
            CopyDirectory(profileDir, Path.Combine(tempRoot, "profiles", account.Id));
            entry.HasLoginState = File.Exists(Path.Combine(profileDir, "tiktok_auth_state.json"))
                                  || File.Exists(account.TiktokStorageStatePath);
        }

        if (!string.IsNullOrWhiteSpace(account.TiktokStorageStatePath) &&
            File.Exists(account.TiktokStorageStatePath) &&
            !IsUnder(account.TiktokStorageStatePath, profileDir) &&
            TryCopyShared(
                account.TiktokStorageStatePath,
                Path.Combine(tempRoot, "profiles", account.Id, "tiktok_auth_state.json")))
        {
            entry.HasLoginState = true;
        }
    }

    private static string BuildSummary(ConfigManifest manifest, string ending, bool packageContents)
    {
        var loginCount = manifest.Accounts.Count(item => item.HasLoginState);
        var sealCount = manifest.Accounts.Count(item => item.HasSeal);
        var lines = new List<string>
        {
            $"范围：{(manifest.IncludesRunData ? "配置和运行数据" : "仅配置")}",
            $"账号 {manifest.Accounts.Count} 个",
            $"系统设置：{(manifest.HasAppSettings || manifest.HasAppDatabase ? "有" : "无")}",
            $"TikTok 登录态 {loginCount} 个",
            $"印章 {sealCount} 个",
            $"证明材料模板 {manifest.Accounts.Count(item => item.HasProofTemplate)} 个",
        };
        if (packageContents && manifest.IncludesRunData)
        {
            lines.Add($"队列项目 {manifest.QueueProjectCount} 条");
            lines.Add($"归档记录 {manifest.ArchiveRecordCount} 条");
            lines.Add($"Excel 文件 {manifest.Accounts.Count(item => item.HasExcel) + (manifest.HasSharedExcel ? 1 : 0)} 个");
            lines.Add($"主数据库：{(manifest.HasAppDatabase ? "有" : "无")}");
        }

        lines.Add(ending);
        return string.Join(Environment.NewLine, lines);
    }

    private static ConfigManifest ReadManifest(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry("manifest.json") ?? throw new InvalidOperationException("配置包缺少 manifest.json");
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<ConfigManifest>(stream, JsonOptions)
               ?? throw new InvalidOperationException("配置包无法读取");
    }

    private static ConfigManifest ReadManifestFile(string path)
    {
        return JsonSerializer.Deserialize<ConfigManifest>(File.ReadAllText(path), JsonOptions)
               ?? throw new InvalidOperationException("配置包无法读取");
    }

    private static void ExtractZip(string zipPath, string tempRoot)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            var dest = SafeCombine(tempRoot, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
        }
    }

    private static bool IsLegacyDedupSetting(string key) =>
        key.Equals("videoDedupTemplateId", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("videoDedupPreset", StringComparison.OrdinalIgnoreCase);

    private static List<TikTokAccountProfile> ReadAccounts(string path)
    {
        if (!File.Exists(path))
            return [];
        return JsonSerializer.Deserialize<List<TikTokAccountProfile>>(File.ReadAllText(path), JsonOptions) ?? [];
    }

    private static string ReadActiveAccountId(string path)
    {
        if (!File.Exists(path))
            return "";
        return JsonSerializer.Deserialize<ActiveAccountPointer>(File.ReadAllText(path), JsonOptions)?.ActiveAccountId ?? "";
    }

    private static string ConfiguredWorkspace(TikTokAccountProfile account)
    {
        foreach (var candidate in new[] { account.TiktokUploadProfilePath, account.LastWorkspace })
        {
            var path = SafeFullPath(candidate);
            if (path.Length > 0)
                return path;
        }

        return "";
    }

    private static string SanitizeSettingsRow(string key, string json)
    {
        if (key != ClientSettingsStore.SettingsKey || JsonNode.Parse(json) is not JsonObject settings)
            return json;

        ClientSettingsStore.RemoveRetiredCommandSettings(settings);
        SanitizeAuthorizationSettings(settings);
        return settings.ToJsonString();
    }

    internal static void SanitizeAuthorizationSettings(JsonObject settings)
    {
        var authKeys = settings.Select(pair => pair.Key).Where(key => key.StartsWith("auth_", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("AuthServerUrl", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("AuthPassword", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("AuthAccount", StringComparison.OrdinalIgnoreCase)).ToArray();
        var serverKey = authKeys.FirstOrDefault(key => key.Replace("_", "").Equals("AuthServerUrl", StringComparison.OrdinalIgnoreCase));
        if (serverKey is null || settings[serverKey] is JsonValue origin &&
            origin.TryGetValue<string>(out var address) && LicenseServerTrust.IsTrustedOrigin(address))
            return;
        foreach (var key in authKeys)
            settings.Remove(key);
        settings[serverKey] = LicenseServerTrust.ProductionOrigin;
    }

    private static void SanitizeSettingsDatabase(string databasePath)
    {
        if (!File.Exists(databasePath))
            return;

        using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value_json FROM app_settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", ClientSettingsStore.SettingsKey);
        if (command.ExecuteScalar() is not string existing)
            return;

        var sanitized = SanitizeSettingsRow(ClientSettingsStore.SettingsKey, existing);
        if (sanitized == existing)
            return;

        command.CommandText = "UPDATE app_settings SET value_json = $value WHERE key = $key";
        command.Parameters.AddWithValue("$value", sanitized);
        command.ExecuteNonQuery();
    }

    private static List<AppSettingRow> ReadAppSettings(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            return [];
        var rows = new List<AppSettingRow>();
        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False;Default Timeout=30");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value_json, updated_at FROM app_settings";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (IsLocalOnlySetting(key))
                continue;
            rows.Add(new AppSettingRow
            {
                Key = key,
                ValueJson = SanitizeSettingsRow(key, reader.GetString(1)),
                UpdatedAt = reader.GetString(2),
            });
        }

        return rows;
    }

    private static void UpsertAppSettings(IReadOnlyList<AppSettingRow> rows, bool preserveKuaishou)
    {
        if (rows.Count == 0)
            return;
        AppDatabaseInitializer.EnsureInitialized(AppPaths.AppDatabaseFile);
        using var connection = AppDatabaseInitializer.OpenConnection(AppPaths.AppDatabaseFile);
        var localProjectImageRoot = ClientSettingsStore.Load().TiktokProjectImageTemplateRoot;
        var localSettingsRow = preserveKuaishou
            ? ReadAppSettings(AppPaths.AppDatabaseFile).FirstOrDefault(row => row.Key == ClientSettingsStore.SettingsKey)
            : null;
        var localSettings = localSettingsRow is null ? null : JsonNode.Parse(localSettingsRow.ValueJson) as JsonObject;
        static bool KuaishouField(string key) => key.StartsWith("kuaishou_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("kuaishou.", StringComparison.OrdinalIgnoreCase);
        using var tx = connection.BeginTransaction();
        foreach (var row in rows)
        {
            if (IsLocalOnlySetting(row.Key) ||
                (preserveKuaishou && KuaishouField(row.Key)))
                continue;
            var json = SanitizeSettingsRow(row.Key, row.ValueJson);
            if (row.Key == ClientSettingsStore.SettingsKey && JsonNode.Parse(json) is JsonObject clientSettings)
            {
                clientSettings["tiktok_project_image_template_root"] = localProjectImageRoot;
                if (preserveKuaishou)
                {
                    foreach (var key in clientSettings.Select(item => item.Key).Where(KuaishouField).ToArray())
                        clientSettings.Remove(key);
                    if (localSettings is not null)
                        foreach (var item in localSettings.Where(item => KuaishouField(item.Key)))
                            clientSettings[item.Key] = item.Value?.DeepClone();
                }
                json = clientSettings.ToJsonString();
            }

            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText =
                """
                INSERT INTO app_settings (key, value_json, updated_at)
                VALUES ($key, $value, $updated)
                ON CONFLICT(key) DO UPDATE SET
                    value_json = excluded.value_json,
                    updated_at = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$key", row.Key);
            command.Parameters.AddWithValue("$value", json);
            command.Parameters.AddWithValue("$updated", row.UpdatedAt);
            command.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void BackupSqlite(string sourcePath, string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        using var source = new SqliteConnection($"Data Source={sourcePath};Mode=ReadOnly;Pooling=False");
        source.Open();
        using var destination = new SqliteConnection($"Data Source={destinationPath};Pooling=False");
        destination.Open();
        source.BackupDatabase(destination);
        try
        {
            using var checkpoint = destination.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
        }

        destination.Close();
        source.Close();
        SqliteConnection.ClearPool(destination);
        SqliteConnection.ClearPool(source);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = destinationPath + suffix;
            if (!File.Exists(sidecar))
                continue;
            try
            {
                File.Delete(sidecar);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void CreateZip(string sourceDir, string zipPath)
    {
        if (File.Exists(zipPath))
            File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var entryName = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var input = OpenForZip(file);
            using var output = entry.Open();
            input.CopyTo(output);
        }
    }

    private static FileStream OpenForZip(string path)
    {
        IOException? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (IOException ex)
            {
                last = ex;
                Thread.Sleep(200);
            }
        }

        throw last!;
    }

    private static int CountRows(string databasePath, string sql)
    {
        try
        {
            using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt32(command.ExecuteScalar());
        }
        catch
        {
            return 0;
        }
    }

    private static void CopyFile(string source, string destination, out bool copied)
    {
        copied = false;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
            return;
        copied = TryCopyShared(source, destination);
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (IsCachePath(relative))
                continue;
            TryCopyShared(file, Path.Combine(destination, relative));
        }
    }

    private static bool TryCopyShared(string source, string destination)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read);
            input.CopyTo(output);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsCachePath(string relative)
    {
        var names = new[]
        {
            "Cache", "Code Cache", "GPUCache", "ShaderCache", "GrShaderCache", "Service Worker",
            "BrowserMetrics", "Crashpad", "DawnGraphiteCache", "DawnWebGPUCache",
        };
        return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => names.Contains(part, StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsUnder(string path, string root)
    {
        var full = SafeFullPath(path);
        var rootFull = SafeFullPath(root);
        return full.Length > 0 && rootFull.Length > 0 &&
               full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeFullPath(string? path)
    {
        var text = (path ?? "").Trim();
        if (text.Length == 0)
            return "";
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(text));
        }
        catch
        {
            return "";
        }
    }

    private static string SafeCombine(string root, string entryName)
    {
        var dest = Path.GetFullPath(Path.Combine(root, entryName.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        if (!dest.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("配置包包含无效路径");
        return dest;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 临时目录删不掉不影响导入导出结果。
        }
    }

    private sealed class ConfigManifest
    {
        public int Version { get; set; }
        public string ExportedAt { get; set; } = "";
        public string ActiveAccountId { get; set; } = "";
        public string Scope { get; set; } = "";
        public bool HasAppDatabase { get; set; }
        public bool HasAppSettings { get; set; }
        public bool HasSharedExcel { get; set; }
        public Dictionary<string, VideoDedupTemplateEntry>? DedupTemplateSelections { get; set; }
        public VideoDedupTemplateEntry[]? DedupTemplates { get; set; }

        [JsonIgnore]
        public bool IncludesRunData =>
            string.Equals(Scope, "data", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(Scope) &&
                (HasAppDatabase || HasSharedExcel || Accounts.Any(item => item.HasExcel || item.HasQueueDatabase)));
        public int QueueProjectCount { get; set; }
        public int ArchiveRecordCount { get; set; }
        public List<ConfigAccountEntry> Accounts { get; set; } = [];
    }

    private sealed class ConfigAccountEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Workspace { get; set; } = "";
        public string Excel { get; set; } = "";
        public string Seal { get; set; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SealOwnerAccountId { get; set; }
        public string ProofTemplate { get; set; } = "";
        public string Archive { get; set; } = "";
        public bool HasQueueDatabase { get; set; }
        public bool HasExcel { get; set; }
        public bool HasSeal { get; set; }
        public bool HasProofTemplate { get; set; }
        public bool HasLoginState { get; set; }
    }

    private sealed class ActiveAccountPointer
    {
        public string ActiveAccountId { get; set; } = "";
    }

    private static bool IsLocalOnlySetting(string key) =>
        key.StartsWith(WorkspaceDatabaseLocation.SettingsPrefix, StringComparison.Ordinal) ||
        string.Equals(key, AppSettingStore.TikTokPlatformDailyLimitsKey, StringComparison.Ordinal);

    private sealed class AppSettingRow
    {
        public string Key { get; set; } = "";
        public string ValueJson { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
    }
}

public sealed record ConfigPackageInfo(string Summary, bool IncludesRunData);
