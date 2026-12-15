using System.Text.Json;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Queue;

namespace TikTokPublisher.Core.Services;

/// <summary>账号档案读写（JSON + 独立 profiles 目录）。</summary>
public sealed class AccountStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly List<TikTokAccountProfile> _accounts = new();
    private string _activeAccountId = "";
    private readonly object _activePointerWriteLock = new();
    private int _activePointerVersion;
    private int _savedActivePointerVersion;
    private static string AccountSnapshotQuarantineFile =>
        AppPaths.AccountsFile + ".sync-quarantine";

    private int _generation;

    public IReadOnlyList<TikTokAccountProfile> Accounts => _accounts;
    public string ActiveAccountId => _activeAccountId;
    public int Generation => Volatile.Read(ref _generation);
    public bool CanSyncAccountSnapshot { get; private set; } = true;

    public event Action? AccountsChanged;

    public TikTokAccountProfile? ActiveAccount =>
        _accounts.FirstOrDefault(a => a.Id == _activeAccountId) ?? _accounts.FirstOrDefault();

    public void Load()
    {
        // Reload uses the imported/on-disk selection, including when a local write is pending.
        lock (_activePointerWriteLock)
            _savedActivePointerVersion = Interlocked.Increment(ref _activePointerVersion);

        _accounts.Clear();
        _activeAccountId = "";
        CanSyncAccountSnapshot = !File.Exists(AccountSnapshotQuarantineFile);
        Directory.CreateDirectory(AppPaths.DataRoot);

        try
        {
            if (File.Exists(AppPaths.AccountsFile))
            {
                var list = JsonSerializer.Deserialize<List<TikTokAccountProfile>>(File.ReadAllText(AppPaths.AccountsFile), JsonOptions);
                if (list != null) _accounts.AddRange(list.Where(a => !string.IsNullOrWhiteSpace(a.Id)));
            }
        }
        catch
        {
            // 损坏档案从空列表恢复
            CanSyncAccountSnapshot = false;
            try
            {
                File.WriteAllText(AccountSnapshotQuarantineFile, DateTimeOffset.UtcNow.ToString("O"));
            }
            catch
            {
                // 文件隔离标记失败时仍保留当前进程内的保护。
            }
        }

        try
        {
            if (File.Exists(AppPaths.ActiveAccountFile))
            {
                var active = JsonSerializer.Deserialize<ActiveAccountPointer>(
                    File.ReadAllText(AppPaths.ActiveAccountFile), JsonOptions);
                _activeAccountId = (active?.ActiveAccountId ?? "").Trim();
            }
        }
        catch
        {
            // 忽略
        }

        if (_accounts.Count == 0 && ClientWorkspace.Root == null)
        {
            // 账号数据被安装器重置后，工作目录里的旧队列仍会保留原账号 ID。
            // 固定复用 "default" 会让旧项目静默绑定到一个全新的空账号。
            var defaultAccount = CreateProfileSkeleton(CreateAccountId(), "默认账号");
            _accounts.Add(defaultAccount);
        }

        if (string.IsNullOrWhiteSpace(_activeAccountId)
            || _accounts.All(a => a.Id != _activeAccountId))
            _activeAccountId = _accounts.FirstOrDefault()?.Id ?? "";

        var migratedProofConfig = MigrateLegacyProofMaterialConfig(_accounts);
        var migratedArchiveConfig = MigrateLegacyArchiveRootConfig(_accounts);
        foreach (var account in _accounts)
        {
            NormalizeProfileDefaults(account);
            EnsureProfileDirs(account);
            ClientWorkspace.RegisterDirectories(account.TiktokUploadProfilePath, account.LastWorkspace, account.TiktokArchiveRootDir);
        }

        if ((!File.Exists(AppPaths.AccountsFile) || migratedProofConfig || migratedArchiveConfig) &&
            _accounts.Count > 0)
            SaveAccounts();
        BumpGeneration();
    }

    /// <summary>用同步结果替换全部账号，并保留仍存在的账号的内存状态。</summary>
    public void ReplaceAll(IReadOnlyList<TikTokAccountProfile> accounts)
    {
        var selected = _activeAccountId;
        _accounts.Clear();
        foreach (var account in accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Id))
                continue;
            NormalizeProfileDefaults(account);
            EnsureProfileDirs(account);
            _accounts.Add(account);
        }

        if (_accounts.Count == 0 && ClientWorkspace.Root == null)
            _accounts.Add(CreateProfileSkeleton(CreateAccountId(), "默认账号"));

        if (string.IsNullOrWhiteSpace(selected) || _accounts.All(account => account.Id != selected))
            _activeAccountId = _accounts.FirstOrDefault()?.Id ?? "";
        else
            _activeAccountId = selected;

        SaveAccounts();
        SaveActivePointer();
        NotifyAccountsChanged();
    }

    public TikTokAccountProfile Add(string name)
    {
        var id = CreateAccountId();
        var account = CreateProfileSkeleton(id, string.IsNullOrWhiteSpace(name) ? id : name.Trim());
        _accounts.Add(account);
        SaveAccounts();
        NotifyAccountsChanged();
        return account;
    }

    internal void AppendImportedAccounts(IReadOnlyList<TikTokAccountProfile> accounts)
    {
        if (!CanSyncAccountSnapshot)
            throw new InvalidOperationException("账号档案正在隔离，请先完成账号恢复。");
        SaveAccounts([.. _accounts, .. accounts]);
        _accounts.AddRange(accounts);
        NotifyAccountsChanged();
    }

    public IReadOnlyList<TikTokAccountProfile> FindLedgerAccounts(string email) =>
        _accounts.Where(account =>
            TikTokApiSites.Origin(account.TiktokApiSite) == TikTokApiSites.DomesticOrigin &&
            string.Equals(account.ResolveTikTokAccountName(), email.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();

    public TikTokAccountProfile ImportLedgerAccount(TikTokLedgerOpenAccount source)
    {
        var email = source.Email.Trim();
        if (email.Length == 0 || FindLedgerAccounts(email).Count != 0)
            throw new InvalidOperationException("注册邮箱为空或已存在，请重新选择台账账号。");

        var nickname = string.IsNullOrWhiteSpace(source.CompanyNameZh) ? email : source.CompanyNameZh.Trim();
        var profile = CreateProfileSkeleton(CreateAccountId(), nickname);
        profile.TiktokAccountNickname = nickname;
        profile.TiktokLoginEmail = email;
        AppendImportedAccounts([profile]);
        return profile;
    }

    public void FillLedgerLoginPassword(TikTokAccountProfile profile, TikTokLedgerOpenAccount source)
    {
        if (OperatingSystem.IsWindows() && string.IsNullOrEmpty(profile.TiktokLoginPassword) &&
            !string.IsNullOrEmpty(source.Password) &&
            string.Equals(profile.ResolveTikTokAccountName(), source.Email.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            profile.SetProtectedLoginPassword(source.Password);
            Update(profile);
        }
    }

    public int? MoveRelativeTo(string accountId, string targetId, bool after)
    {
        var source = _accounts.FindIndex(account => account.Id == accountId);
        var target = _accounts.FindIndex(account => account.Id == targetId);
        if (source < 0 || target < 0 || source == target)
            return null;

        var destination = target + (after ? 1 : 0);
        if (source < destination)
            destination--;
        if (source == destination)
            return null;

        var reordered = new List<TikTokAccountProfile>(_accounts);
        var account = reordered[source];
        reordered.RemoveAt(source);
        reordered.Insert(destination, account);
        SaveAccounts(reordered);
        _accounts.Clear();
        _accounts.AddRange(reordered);
        NotifyAccountsChanged();
        return destination;
    }

    internal static string CreateAccountId() =>
        "acct-" + Guid.NewGuid().ToString("N")[..8];

    public void Remove(TikTokAccountProfile account)
    {
        _accounts.Remove(account);
        if (_activeAccountId == account.Id)
            _activeAccountId = _accounts.FirstOrDefault()?.Id ?? "";
        SaveAccounts();
        SaveActivePointer();

        try
        {
            if (Directory.Exists(account.ProfileDir))
                Directory.Delete(account.ProfileDir, recursive: true);
        }
        catch
        {
            // 浏览器占用时会失败，不影响档案删除
        }

        NotifyAccountsChanged();
    }

    public void Update(TikTokAccountProfile account)
    {
        NormalizeProfileDefaults(account);
        account.UpdatedAt = DateTimeOffset.Now.ToString("o");
        EnsureProfileDirs(account);
        SaveAccounts();
        NotifyAccountsChanged();
    }

    public bool Rename(string accountId, string newName)
    {
        var name = (newName ?? "").Trim();
        if (string.IsNullOrEmpty(name)) return false;
        var account = _accounts.FirstOrDefault(a => a.Id == accountId);
        if (account is null) return false;
        account.Name = name;
        account.UpdatedAt = DateTimeOffset.Now.ToString("o");
        SaveAccounts();
        NotifyAccountsChanged();
        return true;
    }

    public void SetActive(string accountId, bool deferPersistence = false)
    {
        if (_accounts.All(a => a.Id != accountId)) return;
        _activeAccountId = accountId;
        if (!deferPersistence)
        {
            SaveActivePointer();
            return;
        }

        var version = Interlocked.Increment(ref _activePointerVersion);
        _ = PersistActivePointerAsync(accountId, version);
    }

    public TikTokAccountProfile? FindByNameOrId(string nameOrId)
    {
        var key = (nameOrId ?? "").Trim();
        if (string.IsNullOrEmpty(key)) return null;
        return _accounts.FirstOrDefault(a => a.Id == key)
               ?? _accounts.FirstOrDefault(a => string.Equals(a.Name, key, StringComparison.OrdinalIgnoreCase))
               ?? _accounts.FirstOrDefault(a => string.Equals(a.DisplayName, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>用户确认已修复账号文件后，解除快照同步隔离。</summary>
    public bool ConfirmAccountSnapshotRecovery()
    {
        if (!File.Exists(AccountSnapshotQuarantineFile))
            return false;
        File.Delete(AccountSnapshotQuarantineFile);
        CanSyncAccountSnapshot = true;
        NotifyAccountsChanged();
        return true;
    }

    private void SaveAccounts() => SaveAccounts(_accounts);

    internal static void SaveAccounts(IReadOnlyList<TikTokAccountProfile> accounts)
    {
        Directory.CreateDirectory(AppPaths.DataRoot);
        var path = AppPaths.AccountsFile;
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(accounts, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private void BumpGeneration() => Interlocked.Increment(ref _generation);

    private void NotifyAccountsChanged()
    {
        BumpGeneration();
        foreach (var handler in AccountsChanged?.GetInvocationList().Cast<Action>() ?? [])
        {
            try { handler(); }
            catch { /* 同步观察者不得破坏本地账号保存。 */ }
        }
    }

    private void SaveActivePointer()
    {
        var version = Interlocked.Increment(ref _activePointerVersion);
        WriteActivePointer(_activeAccountId, version);
    }

    public void FlushActivePointer() =>
        WriteActivePointer(_activeAccountId, Volatile.Read(ref _activePointerVersion));

    private async Task PersistActivePointerAsync(string accountId, int version)
    {
        await Task.Delay(150).ConfigureAwait(false);
        try
        {
            WriteActivePointer(accountId, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("保存当前账号失败：{0}", ex.Message);
        }
    }

    private void WriteActivePointer(string accountId, int version)
    {
        lock (_activePointerWriteLock)
        {
            if (version != Volatile.Read(ref _activePointerVersion) || version == _savedActivePointerVersion)
                return;

            Directory.CreateDirectory(AppPaths.DataRoot);
            var payload = new ActiveAccountPointer { ActiveAccountId = accountId };
            File.WriteAllText(AppPaths.ActiveAccountFile, JsonSerializer.Serialize(payload, JsonOptions));
            _savedActivePointerVersion = version;
        }
    }

    internal static TikTokAccountProfile CreateProfileSkeleton(string id, string name)
    {
        var now = DateTimeOffset.Now.ToString("o");
        return new TikTokAccountProfile
        {
            Id = id,
            Name = name,
            CreatedAt = now,
            UpdatedAt = now,
            ProfileDir = AppPaths.ProfileDirFor(id),
            TiktokStorageStatePath = AppPaths.DefaultStorageStatePath(id),
            TiktokLoginBrowserMode = "embedded",
            TiktokSeriesUrl = TikTokUrls.DefaultSeriesDraftUrl,
            TiktokContractIdMode = TikTokPublishConstants.ContractIdModeManual,
            TiktokUploadBrowserMode = "playwright",
            TiktokPlaywrightUploadHeadless = true,
            TiktokUploadStrategy = "api",
            TiktokPaidEnabled = true,
            TiktokPaidRatioEnabled = true,
            TiktokExpectedFullPriceMode = "manual",
            TiktokExpectedFullPriceValue = TikTokAccountProfile.DefaultExpectedPriceUsd,
            TiktokArchiveRootConfigMigrated = true,
            TiktokProofAccountConfigMigrated = true,
            TiktokCopyrightMaterialTypes =
            [
                TikTokPublishConstants.ProductionAgreementMaterialType,
                TikTokPublishConstants.AiGenerationScreenshotsMaterialType,
                TikTokPublishConstants.EditingProjectFilesMaterialType,
            ],
            TiktokQueueEnabledSteps = QueueStepRegistry.DefaultEnabledSteps.ToList(),
        };
    }

    private static void EnsureProfileDirs(TikTokAccountProfile account)
    {
        if (string.IsNullOrWhiteSpace(account.ProfileDir))
            account.ProfileDir = AppPaths.ProfileDirFor(account.Id);
        Directory.CreateDirectory(account.ProfileDir);
        if (string.IsNullOrWhiteSpace(account.TiktokStorageStatePath))
            account.TiktokStorageStatePath = AppPaths.DefaultStorageStatePath(account.Id);
    }

    private static void NormalizeProfileDefaults(TikTokAccountProfile account)
    {
        account.TiktokSubmitAction = NormalizeSubmitAction(account.TiktokSubmitAction, account.TiktokSubmitEnabled);
        account.TiktokSubmitEnabled = string.Equals(account.TiktokSubmitAction, "submit", StringComparison.Ordinal);
        account.TiktokLoginBrowserMode = NormalizeLoginBrowserMode(account.TiktokLoginBrowserMode);
        account.TiktokTargetAudienceMode = NormalizeTargetAudience(account.TiktokTargetAudienceMode);
        account.TiktokGenreCount = TikTokPublishOptions.NormalizeGenreCount(account.TiktokGenreCount);
        account.TiktokUploadBrowserMode = NormalizeUploadBrowserMode(account.TiktokUploadBrowserMode);
        var upload = TikTokUploadChannels.Resolve(account.TiktokUploadStrategy, account.TiktokPlaywrightVideoDelivery);
        account.TiktokUploadStrategy = upload.Channel;
        account.TiktokPlaywrightVideoDelivery = upload.Delivery;
        account.TiktokContractIdMode = TikTokPublishConstants.ContractIdModeManual;
        account.TiktokDramaMarket = TikTokAccountProfile.NormalizeDramaMarket(account.TiktokDramaMarket);
        account.TiktokSourceLanguage = TikTokAccountProfile.NormalizeStoredSourceLanguage(
            account.TiktokSourceLanguage,
            account.TiktokDramaMarket);
        account.TiktokRewriteFollowsSourceLanguage =
            TikTokAccountProfile.RewriteFollowsImportedLanguage(account.TiktokDramaMarket);
        (account.TiktokMinimumEpisodeCount, account.TiktokMaximumEpisodeCount) =
            TikTokAccountProfile.NormalizeEpisodeCountBounds(
                account.TiktokMinimumEpisodeCount, account.TiktokMaximumEpisodeCount);
        if (account.TiktokProfilePreviewEpisodes <= 0) account.TiktokProfilePreviewEpisodes = 3;
        if (account.TiktokFreePreviewEpisodes <= 0) account.TiktokFreePreviewEpisodes = 3;
        account.TiktokProofCopyrightCompanyName = (account.TiktokProofCopyrightCompanyName ?? "").Trim();
        account.TiktokProofDeclarantCompanyName = (account.TiktokProofDeclarantCompanyName ?? "").Trim();
        account.TiktokTimestampApplicantName = (account.TiktokTimestampApplicantName ?? "").Trim();
        account.TiktokProofSealPath = (account.TiktokProofSealPath ?? "").Trim();
        account.TiktokProofTemplateDocxPath = (account.TiktokProofTemplateDocxPath ?? "").Trim();
        account.TiktokProofTemplateLanguage = TikTokProofMaterialTemplateProvider.NormalizeAccountLanguage(
            account.TiktokProofTemplateLanguage);
        account.TiktokArchiveRootDir = (account.TiktokArchiveRootDir ?? "").Trim();
        account.TiktokCopyrightMaterialTypes = TikTokPublishConstants
            .NormalizeAccountCopyrightMaterialTypes(account.TiktokCopyrightMaterialTypes)
            .ToList();
        account.TiktokAiNewTitleRandomness = ClientSettingsDefaults.NormalizeAiNewTitleRandomness(
            account.TiktokAiNewTitleRandomness);
        account.TiktokAiSynopsisRandomness = ClientSettingsDefaults.NormalizeAiNewTitleRandomness(
            account.TiktokAiSynopsisRandomness);
    }

    private static bool MigrateLegacyProofMaterialConfig(IEnumerable<TikTokAccountProfile> accounts)
    {
        var pending = accounts.Where(account => !account.TiktokProofAccountConfigMigrated).ToArray();
        if (pending.Length == 0)
            return false;

        ClientSettings legacySettings;
        try
        {
            legacySettings = ClientSettingsStore.Load();
        }
        catch
        {
            // Retry the migration on the next load. A transient settings-database error
            // must not permanently mark legacy values as migrated.
            return false;
        }

        return ApplyLegacyProofMaterialConfig(pending, legacySettings);
    }

    internal static bool ApplyLegacyProofMaterialConfig(
        IEnumerable<TikTokAccountProfile> accounts,
        ClientSettings legacySettings)
    {
        var pending = accounts.Where(account => !account.TiktokProofAccountConfigMigrated).ToArray();
        if (pending.Length == 0)
            return false;

        foreach (var account in pending)
        {
            if (string.IsNullOrWhiteSpace(account.TiktokProofDeclarantCompanyName))
                account.TiktokProofDeclarantCompanyName = legacySettings.TiktokProofDeclarantCompanyName;
            if (string.IsNullOrWhiteSpace(account.TiktokProofSealPath))
                account.TiktokProofSealPath = legacySettings.TiktokProofSealPath;
            account.TiktokProofAccountConfigMigrated = true;
        }

        return true;
    }

    private static bool MigrateLegacyArchiveRootConfig(IEnumerable<TikTokAccountProfile> accounts)
    {
        var pending = accounts.Where(account => !account.TiktokArchiveRootConfigMigrated).ToArray();
        if (pending.Length == 0)
            return false;

        ClientSettings legacySettings;
        try
        {
            legacySettings = ClientSettingsStore.Load();
        }
        catch
        {
            return false;
        }

        return ApplyLegacyArchiveRootConfig(pending, legacySettings);
    }

    internal static bool ApplyLegacyArchiveRootConfig(
        IEnumerable<TikTokAccountProfile> accounts,
        ClientSettings legacySettings)
    {
        var pending = accounts.Where(account => !account.TiktokArchiveRootConfigMigrated).ToArray();
        if (pending.Length == 0)
            return false;

        var legacyRoot = (legacySettings.ArchiveRootDir ?? "").Trim();
        foreach (var account in pending)
        {
            if (string.IsNullOrWhiteSpace(account.TiktokArchiveRootDir))
                account.TiktokArchiveRootDir = legacyRoot;
            account.TiktokArchiveRootConfigMigrated = true;
        }

        return true;
    }

    private static string NormalizeSubmitAction(string? value, bool? legacyEnabled = null)
    {
        var action = (value ?? "").Trim().ToLowerInvariant();
        return action switch
        {
            "none" => "none",
            "submit" => "submit",
            "save" => "save",
            _ => legacyEnabled.HasValue && !legacyEnabled.Value ? "none" : "submit",
        };
    }

    private static string NormalizeTargetAudience(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        return normalized is "female" or "male" or "ai_recommend"
            ? normalized
            : "ai_recommend";
    }

    private static string NormalizeLoginBrowserMode(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        return normalized is "embedded" or "cdp"
            ? normalized
            : "embedded";
    }

    private static string NormalizeUploadBrowserMode(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        return normalized is "embedded" or "playwright"
            ? normalized
            : "playwright";
    }

    private sealed class ActiveAccountPointer
    {
        public string ActiveAccountId { get; set; } = "";
    }
}
