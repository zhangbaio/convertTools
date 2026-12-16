using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Persistence;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed class KuaishouPersonalConfig
{
    public string VideoDedupTemplateId { get; set; } = string.Empty;
    private static readonly SemaphoreSlim ConfigWrites = new(1, 1);
    private static AccountJsonSettingStore? DatabaseStore;
    private static KuaishouCredentialStore? CredentialStore;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
    [JsonIgnore] public string EntryUrl => "https://kdj.kuaishou.com/home/content/content-management";
    public string ApiBaseUrl { get; set; } = "https://ad.e.kuaishou.com";
    public string AppName { get; set; } = string.Empty;
    public string AppId { get; set; } = string.Empty;
    [JsonIgnore] public string AppSecret { get; set; } = string.Empty;
    public string AuthorizeBaseUrl { get; set; } = "https://developers.e.kuaishou.com/tools/authorize";
    public string AuthorizeRedirectUri { get; set; } = "https://e.kuaishou.com";
    public string AuthorizeScope { get; set; } = "[\"ad_series\"]";
    public string AuthorizeState { get; set; } = "abc";
    public string AuthorizeOauthType { get; set; } = "series";
    [JsonIgnore] public string AuthCode { get; set; } = string.Empty;
    [JsonIgnore] public string AccessToken { get; set; } = string.Empty;
    public string AccessTokenExpiresAt { get; set; } = string.Empty;
    [JsonIgnore] public string RefreshToken { get; set; } = string.Empty;
    public string RefreshTokenExpiresAt { get; set; } = string.Empty;
    public string TokenHeader { get; set; } = "Access-Token";
    public bool RemoteTokenEnabled { get; set; }
    public string AdvertiserId { get; set; } = string.Empty;
    public string AuthStatePath { get; set; } = string.Empty;
    [JsonIgnore] public string SessionAuthStatePath => _restoredAuthStatePath ?? AuthStatePath;
    private string? _restoredAuthStatePath;
    public string BrowserProfileDirectory { get; set; } = string.Empty;
    public bool Headless { get; set; }
    public bool KeepBrowserOpenOnFailure { get; set; }
    public string CommitmentPdfPath { get; set; } = string.Empty;
    public string CommitmentTemplateDocxPath { get; set; } = string.Empty;
    public string CommitmentSealPath { get; set; } = string.Empty;
    internal const string DefaultRecipient = "北京晨创科技有限公司";
    public string CommitmentRecipientCompanyName { get; set; } = DefaultRecipient;

    // null denotes a pre-migration account. Empty means the user selected automatic generation.
    public string? PersonalProductionOrganization { get; set; }

    public string RealName { get; set; } = string.Empty;
    public string Gender { get; set; } = "男";
    public string KuaishouNickname { get; set; } = string.Empty;
    public string KuaishouId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string LastWorkspace { get; set; } = string.Empty;
    public string ArchiveRootDirectory { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string CategoryLevel1 { get; set; } = "不限制";
    public string CategoryLevel2 { get; set; } = string.Empty;
    public string CategoryLevel3 { get; set; } = string.Empty;
    [JsonIgnore] public string ContentType => "漫剧";
    [JsonIgnore] public string ProductionMethod => "AIGC剧";
    public string ProductMethod { get; set; } = "1";
    public string SeriesContentType { get; set; } = "1";
    [JsonIgnore] public string ProductionForm => "auto";
    public const int DefaultProductionCost = 10;
    public string ProductionCost { get; set; } = DefaultProductionCost.ToString();
    public string AverageEpisodeMinutes { get; set; } = "1";
    [JsonIgnore] public string BroadcastPlatform => "快手";
    [JsonIgnore] public string BroadcastChannel => "小屏APP";
    public string BroadcastDate { get; set; } = DateTime.Today.ToString("yyyy-MM-dd");
    public string SaleType { get; set; } = "观看广告解锁";
    public int FreeEpisodeCount { get; set; } = 3;
    public int UnlockEpisodeCount { get; set; } = 1;
    public string EpisodePrice { get; set; } = "0.11";
    public string SeriesPrice { get; set; } = "1";
    public string Actors { get; set; } = "演员A:男:男主;演员B:女:女主";
    [JsonIgnore] public string ActorInfoJson => """[{"name":"","gender":"男","role":""},{"name":"","gender":"女","role":""}]""";
    internal const string DefaultActorLibraryText =
        "顾承宇|男|陆沉,顾言,沈砚\n陆景深|男|周临川,霍景川,程砚\n沈墨川|男|林修远,裴知珩,韩屿\n周叙白|男|陆执,顾廷川,谢临舟\n林砚舟|男|傅景川,商砚,纪承安\n苏晚晴|女|苏念,温晚,顾安宁\n沈清禾|女|许初夏,林清禾,宋雨桐\n温知意|女|江念初,沈知微,陆星晚\n宋雨桐|女|苏清妍,顾星辞,许念安\n江念初|女|林晚乔,温予柔,沈听雪";
    public string Directors { get; set; } = string.Empty;
    public string DirectorInfoJson { get; set; } = "[{\"name\":\"\",\"gender\":\"男\"}]";
    public string Screenwriters { get; set; } = string.Empty;
    public string ScreenwriterInfoJson { get; set; } = "[{\"name\":\"\",\"gender\":\"男\"}]";
    public string ProductionOrganization { get; set; } = string.Empty;
    public string AudienceGender { get; set; } = "男频";
    public string PlotLabels { get; set; } = string.Empty;
    public string TagLabels { get; set; } = string.Empty;
    [JsonIgnore] public string AuthorDeclaration => "1";
    public string MaterialTitleTemplate { get; set; } = "{新剧名}{排名}-{素材ID}";
    public string MaterialType { get; set; } = "高光";
    public string MaterialAuthorDeclaration { get; set; } = "含AI生成内容";
    public string MaterialCoverMode { get; set; } = "adx";
    public string MaterialCoverPath { get; set; } = string.Empty;
    public bool HasCopyrightProof { get; set; } = true;
    [JsonIgnore] public string CopyrightProofType => "自有版权";
    public string CopyrightValidStartTime { get; set; } = string.Empty;
    public string CopyrightValidEndTime { get; set; } = string.Empty;
    public bool HasSubAuthorizationRight { get; set; } = true;
    public bool FullSceneDisplay { get; set; }
    public bool RevenueShareFullSceneDisplay { get; set; }
    public bool RevenueShareHeadless { get; set; }
    public string UploadTransport { get; set; } = "api";
    public bool VideoMetadataEnabled { get; set; }
    public KuaishouOperatorPortal? UploadPortal { get; set; }
    public string LoginPhone { get; set; } = "";
    [JsonIgnore] public string LoginPassword { get; set; } = "";

    internal void SetLoginCredentials(string? phone, string? password)
    {
        var number = KuaishouPasswordLogin.NormalizePhone(phone);
        if (number.Length == 0)
            LoginPassword = "";
        else if (!string.IsNullOrEmpty(password) || number != KuaishouPasswordLogin.NormalizePhone(LoginPhone))
            LoginPassword = password ?? "";
        LoginPhone = phone?.Trim() ?? "";
    }

    public KuaishouOperatorPortal ResolveUploadPortal() => UploadPortal == KuaishouOperatorPortal.Legacy
        ? KuaishouOperatorPortal.Legacy : KuaishouOperatorPortal.Native;
    public string? NativeProducerName { get; set; }
    public string NativeProducerGender { get; set; } = string.Empty;
    [JsonIgnore] public (string Name, string Gender) NativeProducerCredit =>
        NativeProducerName is { } producer
            ? (producer.Trim(), NativeProducerGender)
            : (!string.IsNullOrWhiteSpace(Username) ? Username.Trim() : RealName?.Trim() ?? "", Gender);
    public string BroadcastTimeMode { get; set; } = "today";
    public string SpecialTheme { get; set; } = string.Empty;
    [JsonIgnore] public bool Finished => true;
    [JsonIgnore] public bool HasRecordNumber => false;
    [JsonIgnore] public bool SmallAmountUnlock => false;
    public int AuthorBackfillConcurrent { get; set; } = 8;
    public string FormOptionsJson { get; set; } = string.Empty;
    public string DefaultFieldsJson { get; set; } = string.Empty;
    public bool AuditRecordIncludeDate { get; set; }
    public bool AuditRecordOnlyReviewing { get; set; } = true;
    public bool AuditRecordHeadless { get; set; } = true;
    public int AuditRecordPages { get; set; } = 1;
    public string SettlementFullInfoSystemPrompt { get; set; } = string.Empty;
    public string SettlementFullInfoBatchPrompt { get; set; } = string.Empty;
    public string SettlementFullInfoRetryPrompt { get; set; } = string.Empty;
    public int UploadTimeoutMinutes { get; set; } = 60;
    public bool ForceRerun { get; set; }
    public string RunMode { get; set; } = "auto";
    [JsonIgnore] public int LoginTimeoutSeconds => 300;
    public int SubmitPreCheckWaitSeconds { get; set; }
    public int SubmitReadyCheckIntervalSeconds { get; set; } = 30;
    public int SubmitReadyCheckMax { get; set; } = 3;
    public int SubmitRetryIntervalSeconds { get; set; } = 30;
    public int SubmitRetryMax { get; set; } = 3;
    public string VideoStorageProvider { get; set; } = "aliyun_oss";
    public int PublicStorageUploadConcurrency { get; set; } = 2;
    public int PublicStorageUploadRetryCount { get; set; } = 5;
    public string ProjectImageTemplateId { get; set; } = "image-template-project-image-10";
    public string UploadProjectImageTemplateId { get; set; } = "image-template-project-image-10";
    public string PersonalProjectImageTemplateId { get; set; } = "image-template-project-image-10";
    public string EnterpriseProjectImageTemplateId { get; set; } = "image-template-project-image-10";
    public string RestoredProjectImageRoot { get; set; } = "";
    public string DistributionAllowOnlineTimeText { get; set; } = "0";
    public bool PrepareDownload { get; set; }
    public bool PrepareRewriteInfo { get; set; }
    public bool PrepareGeneratePoster { get; set; } = true;
    public bool PrepareGenerateGuaranteeLetter { get; set; } = true;
    public bool PrepareGenerateProjectImages { get; set; } = true;
    public bool PrepareAutoFillInfo { get; set; } = true;
    public bool PrepareForceRerunCompletedSteps { get; set; }
    public string SeriesCreatePath { get; set; } = "/rest/openapi/gw/dsp/series/material/createBaseInfo";
    public string SeriesBaseInfoPath { get; set; } = "/rest/openapi/gw/dsp/series/material/seriesBaseInfo";
    public string EpisodeUploadPath { get; set; } = "/rest/openapi/gw/dsp/series/material/uploadEpisodeVideoByUrl";
    public string EpisodeCoverUpdatePath { get; set; } = "/rest/openapi/gw/dsp/series/material/updateBaseInfo";
    public string SeriesSubmitPath { get; set; } = "/rest/openapi/gw/dsp/series/material/submit";
    public string MaterialUploadPath { get; set; } = "/rest/openapi/gw/dsp/series/material/uploadImg";
    public string EpisodeFileFieldName { get; set; } = "file";
    public bool StepCreateSeries { get; set; } = true;
    public bool StepUploadImages { get; set; }
    public bool StepUploadVideos { get; set; } = true;
    public bool StepUploadVideosOss { get; set; } = true;
    public bool StepSubmitSeries { get; set; }
    public bool StepOnlineSeries { get; set; }
    public bool StepDistributionSeries { get; set; }
    public bool StepDeleteOssVideos { get; set; }
    public bool DistributionEnabled { get; set; }
    public string DistributionApiPath { get; set; } = "/rest/openapi/gw/dsp/series/distribution/supplier/create/config";
    public string DistributionMode { get; set; } = "browser";
    public int DistributionDefaultRatePercent { get; set; } = 92;
    public string DistributionDistributorAccountsJson { get; set; } = string.Empty;
    public bool DistributionSubmitEnabled { get; set; } = true;
    public bool DistributionAllowJuxing { get; set; } = true;
    public bool DistributionAllowOnlineTime { get; set; }
    public bool DistributionHeadlessEnabled { get; set; }
    public int DistributionLoginTimeoutSeconds { get; set; } = 300;
    public bool DistributionManualInterventionEnabled { get; set; }
    public bool DistributionLoginNotifyEnabled { get; set; } = true;
    public bool AutoOnlineEnabled { get; set; } = true;
    public bool ScheduledShelfEnabled { get; set; }
    public string ScheduledShelfMode { get; set; } = "interval";
    public int ScheduledShelfIntervalHours { get; set; } = 1;
    public string ScheduledShelfDailyTime { get; set; } = "10:00";
    public bool ScheduledShelfOnlyWhenIdle { get; set; } = true;
    public int ScheduledShelfMaxItemsPerRound { get; set; } = 50;
    public int AutoOnlineIntervalMinutes { get; set; } = 30;
    public int AutoOnlineMaxItemsPerRound { get; set; } = 30;
    public int AutoOnlineMaxWaitDays { get; set; } = 14;
    public bool AutoOnlineOnlyWhenIdle { get; set; }
    public bool OnlineAutoDistributionEnabled { get; set; } = true;
    public bool OnlineCleanupEnabled { get; set; } = true;
    public int OnlineKeepOnlineDays { get; set; } = 7;
    public int OnlineKeepRejectedDays { get; set; } = 30;
    public int OnlineKeepInvalidDays { get; set; } = 7;
    public int OnlineKeepManualOnlineDays { get; set; } = 3;
    public bool OnlineNotifyEnabled { get; set; } = true;
    public bool OnlineNotifyRejectedEnabled { get; set; } = true;
    public bool OnlineNotifyRejectedOnce { get; set; } = true;
    public bool OnlineShowResultDialog { get; set; }
    public string OnlineNoticeConditions { get; set; } = "[\"online_success\",\"audit_rejected\"]";
    public string OnlineOfflinePath { get; set; } = "/rest/openapi/gw/dsp/series/material/onlineOfflineManage";
    public bool OssCleanupEnabled { get; set; } = true;
    public bool OssCleanupDeleteOnProjectDelete { get; set; } = true;
    public int OssCleanupIntervalMinutes { get; set; } = 60;
    public int OssCleanupMaxAttempts { get; set; } = 5;
    public int OssCleanupRetentionHours { get; set; } = 24;
    public bool LegacyImportCompleted { get; set; }
    private string _storageConfigPath = "";
    [JsonIgnore] public string StorageAccountId { get; private set; } = string.Empty;
    [JsonIgnore] public PublishPlatform StoragePlatform { get; private set; } = PublishPlatform.KuaishouPersonalRevenue;

    internal static PlatformDatabase? ShelfDatabase { get; private set; }

    public static void ConfigureDatabase(AccountJsonSettingStore store, KuaishouCredentialStore credentialStore, PlatformDatabase? database = null)
    {
        ShelfDatabase = database;
        DatabaseStore = store;
        CredentialStore = credentialStore;
    }

    public static (string ArchiveRoot, string Nickname) ReadUploadCountSettings(PublishJob job)
    {
        var config = LoadSharedConfig(job);
        ApplyLegacySettings(config, job.Platform);
        return (config.ArchiveRootDirectory, config.KuaishouNickname);
    }

    [JsonIgnore] public string CredentialWarning { get; private set; } = "";

    public static KuaishouPersonalConfig Load(PublishJob job) => Load(job, forEditing: false);

    public static KuaishouPersonalConfig Load(PublishJob job, bool forEditing)
    {
        var platform = job.Platform == PublishPlatform.KuaishouEnterpriseRevenue
            ? PublishPlatform.KuaishouEnterpriseRevenue
            : PublishPlatform.KuaishouPersonalRevenue;
        var accountRoot = AccountRoot(job.AccountId);
        Directory.CreateDirectory(accountRoot);
        KuaishouPersonalConfig config;
        ConfigWrites.Wait();
        try
        {
            config = LoadSharedConfig(job);
            ApplyLegacySettings(config, platform);
            if (DatabaseStore is not null && !string.IsNullOrWhiteSpace(job.AccountId))
            {
                DatabaseStore.Save(job.AccountId, PersonalDatabaseKey, config);
                DatabaseStore.Save(job.AccountId, EnterpriseDatabaseKey, config);
            }
        }
        finally { ConfigWrites.Release(); }
        config._storageConfigPath = job.ConfigPath;
        config.StorageAccountId = job.AccountId;
        config.StoragePlatform = platform;
        if (CredentialStore is not null && !string.IsNullOrWhiteSpace(job.AccountId))
        {
            KuaishouCredentials credentials;
            try { credentials = LoadSharedCredentials(job.AccountId); }
            catch (InvalidOperationException ex) when (forEditing && OperatingSystem.IsMacOS() &&
                ex.InnerException is System.Security.Cryptography.CryptographicException)
            {
                config.CredentialWarning = "本机无法解密此账号原有的快手凭据。请检查钥匙串，或重新授权后保存。";
                credentials = new("", "", "", "");
            }
            config.AppSecret = credentials.AppSecret;
            config.AuthCode = credentials.AuthCode;
            config.AccessToken = credentials.AccessToken;
            config.RefreshToken = credentials.RefreshToken;
            if (string.IsNullOrWhiteSpace(config.LoginPhone))
                config.LoginPhone = credentials.LoginPhone;
            if (KuaishouPasswordLogin.NormalizePhone(config.LoginPhone) == KuaishouPasswordLogin.NormalizePhone(credentials.LoginPhone))
                config.LoginPassword = credentials.LoginPassword;
        }

        config.AuthStatePath = ResolveAuthStatePath(config, accountRoot, platform);
        config._restoredAuthStatePath = ReadRestoredAuthStatePath(DatabaseStore, job.AccountId, platform);
        config.BrowserProfileDirectory = Resolve(config.BrowserProfileDirectory, accountRoot, "browser-profile");
        if (!string.IsNullOrWhiteSpace(config.CommitmentPdfPath) && !IsForeignWindowsPath(config.CommitmentPdfPath))
            config.CommitmentPdfPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(config.CommitmentPdfPath));
        Directory.CreateDirectory(Path.GetDirectoryName(config.SessionAuthStatePath)!);
        Directory.CreateDirectory(config.BrowserProfileDirectory);
        return config;
    }

    public static string ReadAuthStatePath(PublishJob job, AccountJsonSettingStore? store = null)
    {
        if (ReadRestoredAuthStatePath(store ?? DatabaseStore, job.AccountId, job.Platform) is { } path)
            return path;
        var config = LoadSharedConfig(job, store);
        ApplyLegacySettings(config, job.Platform);
        return ResolveAuthStatePath(config, AccountRoot(job.AccountId), job.Platform);
    }

    public static void SaveRestoredAuthStatePath(SqliteTransaction transaction, string accountId, PublishPlatform platform, string path) =>
        AccountJsonSettingStore.SaveInTransaction(transaction, accountId, RestoredAuthStateKey(platform), path);

    private static string? ReadRestoredAuthStatePath(AccountJsonSettingStore? store, string accountId, PublishPlatform platform) =>
        !string.IsNullOrWhiteSpace(accountId) && store?.TryLoad<string>(accountId, RestoredAuthStateKey(platform), out var path) == true
            && !string.IsNullOrWhiteSpace(path) ? path : null;

    private static string RestoredAuthStateKey(PublishPlatform platform) =>
        platform == PublishPlatform.KuaishouEnterpriseRevenue ? "kuaishou.enterprise.restored-auth" : "kuaishou.personal.restored-auth";

    private static string AccountRoot(string? accountId) => Path.Combine(
        PlatformPublisherPaths.DataRoot, "kuaishou-personal", "accounts",
        string.IsNullOrWhiteSpace(accountId) ? "default" : Safe(accountId));

    internal static string DefaultStatePath(PublishJob job) =>
        ResolveAuthStatePath(new KuaishouPersonalConfig(), AccountRoot(job.AccountId), job.Platform);

    internal static IEnumerable<string> HistoricalAuthStatePaths(PublishJob job, string dataRoot)
    {
        var account = string.IsNullOrWhiteSpace(job.AccountId) ? "default" : Safe(job.AccountId);
        var file = job.Platform == PublishPlatform.KuaishouEnterpriseRevenue
            ? "kuaishou_enterprise_kdj_auth_state.json"
            : "kuaishou_personal_kdj_auth_state.json";
        foreach (var edition in new[] { "kuaishou-personal", "kuaishou-enterprise" })
            yield return Path.Combine(dataRoot, edition, "accounts", account, file);
    }

    private static string ResolveAuthStatePath(KuaishouPersonalConfig config, string accountRoot, PublishPlatform platform) =>
        Resolve(config.AuthStatePath, accountRoot, platform == PublishPlatform.KuaishouEnterpriseRevenue
            ? "kuaishou_enterprise_kdj_auth_state.json"
            : "kuaishou_personal_kdj_auth_state.json");

    public static string DefaultConfigPath(string? accountId, PublishPlatform platform = PublishPlatform.KuaishouPersonalRevenue)
    {
        var accountKey = string.IsNullOrWhiteSpace(accountId) ? "default" : Safe(accountId);
        return Path.Combine(
            PlatformPublisherPaths.DataRoot,
            platform == PublishPlatform.KuaishouEnterpriseRevenue ? "kuaishou-enterprise" : "kuaishou-personal",
            "accounts",
            accountKey,
            platform == PublishPlatform.KuaishouEnterpriseRevenue ? "kuaishou-enterprise-config.json" : "kuaishou-personal-config.json");
    }

    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        var accountId = string.IsNullOrWhiteSpace(StorageAccountId)
            ? Path.GetFileName(Path.GetDirectoryName(fullPath)) ?? ""
            : StorageAccountId;
        await ConfigWrites.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(accountId))
                PreserveStoredIdentity(LoadSharedConfig(new PublishJob
                {
                    AccountId = accountId, ConfigPath = fullPath, Platform = StoragePlatform,
                }));
            await WriteConfigAsync(fullPath, accountId, cancellationToken).ConfigureAwait(false);
        }
        finally { ConfigWrites.Release(); }
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            var credentials = new KuaishouCredentials(AppSecret, AuthCode, AccessToken, RefreshToken)
            {
                LoginPhone = LoginPhone,
                LoginPassword = LoginPassword,
            };
            if (CredentialWarning.Length == 0 || HasCredentials(credentials))
            {
                CredentialStore?.Save(accountId, PublishPlatform.KuaishouPersonalRevenue, credentials);
                CredentialStore?.Save(accountId, PublishPlatform.KuaishouEnterpriseRevenue, credentials);
                CredentialWarning = "";
            }
        }
    }

    private void PreserveStoredIdentity(KuaishouPersonalConfig stored)
    {
        if (!string.IsNullOrWhiteSpace(stored.KuaishouId))
            KuaishouId = stored.KuaishouId;
        if (!string.IsNullOrWhiteSpace(stored.AdvertiserId))
            AdvertiserId = stored.AdvertiserId;
    }

    private async Task WriteConfigAsync(string path, string accountId, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(this, JsonOptions), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(pending, path, true);
        }
        finally { File.Delete(pending); }
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            DatabaseStore?.Save(accountId, PersonalDatabaseKey, this);
            DatabaseStore?.Save(accountId, EnterpriseDatabaseKey, this);
        }
    }

    public async Task CompleteIdentityAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(KuaishouId) || string.IsNullOrWhiteSpace(StorageAccountId) ||
            string.IsNullOrWhiteSpace(KuaishouNickname) || !File.Exists(SessionAuthStatePath))
            return;
        var state = await File.ReadAllTextAsync(SessionAuthStatePath, ct).ConfigureAwait(false);
        var verified = await KuaishouApiSession.ReadOperatorIdentityAsync(state, EntryUrl, ct, StoragePlatform)
            .ConfigureAwait(false);
        if (verified is null || !verified.Matches(new("", KuaishouNickname.Trim())))
            throw new InvalidOperationException("未能核对当前快手账号和分账类型，请重新登录或导入 Cookie。");
        var job = new PublishJob
        {
            AccountId = StorageAccountId, ConfigPath = _storageConfigPath, Platform = StoragePlatform,
        };
        await BindIdentityAsync(job, verified, ct).ConfigureAwait(false);
        KuaishouId = verified.UserId;
        if (string.IsNullOrWhiteSpace(AdvertiserId)) AdvertiserId = verified.UserId;
    }

    internal static async Task BindIdentityAsync(PublishJob job, KuaishouOperatorIdentity verified, CancellationToken ct,
        string? nicknameAtLogin = null, string? enteredNickname = null, bool refreshNickname = false,
        string? replaceUid = null, string? expectedUid = null)
    {
        var id = KuaishouOperatorIdentity.FromConfiguration(verified.UserId, null).UserId;
        if (id.Length == 0 || string.IsNullOrWhiteSpace(job.AccountId))
            throw new InvalidOperationException("未能确认快手账号身份，请重新登录。");

        await ConfigWrites.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var config = LoadSharedConfig(job);
            if (expectedUid is not null && (config.KuaishouId ?? "") != expectedUid)
                throw new KuaishouLoginValidationException("确认期间快手 UID 已改变，未替换原档案。");
            // Only the confirmed manual flow can replace a binding, and only the one shown to the user.
            if (replaceUid is not null)
            {
                if (replaceUid != config.KuaishouId || replaceUid.Length == 0)
                    throw new KuaishouLoginValidationException("账号绑定已变化，请重新核对。");
                config.KuaishouId = config.AdvertiserId = "";
                config.LoginPhone = config.LoginPassword = "";
            }
            if (nicknameAtLogin is not null && config.KuaishouNickname != nicknameAtLogin)
                throw new KuaishouLoginValidationException("登录期间账号昵称已变更，请重新登录。");
            var nickname = string.IsNullOrWhiteSpace(enteredNickname) ? config.KuaishouNickname : enteredNickname;
            var expected = KuaishouOperatorIdentity.FromConfiguration(config.KuaishouId,
                string.IsNullOrWhiteSpace(nickname) ? job.AccountName : nickname);
            var manualBinding = expectedUid is not null && string.IsNullOrWhiteSpace(config.KuaishouId);
            if (!manualBinding && (!verified.Matches(expected) ||
                (!string.IsNullOrWhiteSpace(config.KuaishouId) && expected.UserId.Length == 0)))
                throw new InvalidOperationException("快手身份与当前档案不匹配，请核对登录账号。");

            if (!string.IsNullOrWhiteSpace(config.KuaishouId) && !string.IsNullOrWhiteSpace(config.AdvertiserId)
                && !string.IsNullOrWhiteSpace(config.KuaishouNickname)
                && (!refreshNickname || config.KuaishouNickname == verified.Nickname))
                return;

            if (string.IsNullOrWhiteSpace(config.KuaishouId)) config.KuaishouId = id;
            if (string.IsNullOrWhiteSpace(config.AdvertiserId)) config.AdvertiserId = id;
            if (KuaishouOperatorIdentity.UsableName(verified.Nickname, id) &&
                (refreshNickname || string.IsNullOrWhiteSpace(config.KuaishouNickname)))
                config.KuaishouNickname = verified.Nickname;
            else if (replaceUid != null || !KuaishouOperatorIdentity.UsableName(config.KuaishouNickname, id))
                config.KuaishouNickname = "";
            var path = SharedConfigFiles(job).FirstOrDefault(File.Exists);
            path ??= string.IsNullOrWhiteSpace(job.ConfigPath) ? DefaultConfigPath(job.AccountId, job.Platform) : job.ConfigPath;
            if (replaceUid != null && CredentialStore != null && ShelfDatabase == null)
                throw new InvalidOperationException("无法安全更新旧登录凭据，请保存为新账号。");
            if (refreshNickname && ShelfDatabase is { } database)
                await config.WriteScanConfigAsync(Path.GetFullPath(path), job.AccountId, database, replaceUid != null, ct).ConfigureAwait(false);
            else
                await config.WriteConfigAsync(Path.GetFullPath(path), job.AccountId, ct).ConfigureAwait(false);
        }
        finally { ConfigWrites.Release(); }
    }

    internal static async Task<bool> RepairNicknameAsync(PublishJob job, KuaishouOperatorIdentity profile,
        string statePath, DateTime stamp, CancellationToken ct)
    {
        if (!KuaishouOperatorIdentity.UsableName(profile.Nickname, profile.UserId) ||
            KuaishouOperatorIdentity.FromConfiguration(profile.UserId, null).UserId.Length == 0) return false;
        await ConfigWrites.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var config = LoadSharedConfig(job);
            if (config.KuaishouId?.Trim() != profile.UserId ||
                KuaishouOperatorIdentity.UsableName(config.KuaishouNickname, profile.UserId) ||
                ReadAuthStatePath(job) != statePath || !File.Exists(statePath) || File.GetLastWriteTimeUtc(statePath) != stamp)
                return false;
            config.KuaishouNickname = profile.Nickname.Trim();
            var path = SharedConfigFiles(job).FirstOrDefault(File.Exists) ??
                (string.IsNullOrWhiteSpace(job.ConfigPath) ? DefaultConfigPath(job.AccountId, job.Platform) : job.ConfigPath);
            if (ShelfDatabase is { } database)
                await config.WriteScanConfigAsync(Path.GetFullPath(path), job.AccountId, database, false, ct).ConfigureAwait(false);
            else
                await config.WriteConfigAsync(Path.GetFullPath(path), job.AccountId, ct).ConfigureAwait(false);
            return true;
        }
        finally { ConfigWrites.Release(); }
    }

    private async Task WriteScanConfigAsync(string path, string accountId, PlatformDatabase database, bool replace, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var rollback = pending + ".original";
        await database.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(this, JsonOptions), ct).ConfigureAwait(false);
            using var connection = database.Open();
            using var transaction = connection.BeginTransaction();
            SaveSyncedConfig(transaction, accountId, this, this);
            if (replace && CredentialStore is { } store)
            {
                var empty = new KuaishouCredentials("", "", "", "");
                store.SaveInTransaction(transaction, accountId, PublishPlatform.KuaishouPersonalRevenue, empty);
                store.SaveInTransaction(transaction, accountId, PublishPlatform.KuaishouEnterpriseRevenue, empty);
            }
            ct.ThrowIfCancellationRequested();
            var existed = File.Exists(path);
            if (existed) File.Replace(pending, path, rollback);
            else File.Move(pending, path);
            try { transaction.Commit(); }
            catch
            {
                if (existed) File.Move(rollback, path, true);
                else File.Delete(path);
                throw;
            }
            try { File.Delete(rollback); } catch (IOException) { }
        }
        finally
        {
            database.WriteGate.Release();
            File.Delete(pending);
        }
    }

    private const string PersonalDatabaseKey = "kuaishou.personal.config";
    private const string EnterpriseDatabaseKey = "kuaishou.enterprise.config";

    public static KuaishouPersonalConfig ReadPortableConfigSource(PublishJob job, AccountJsonSettingStore? store = null) =>
        LoadSharedConfig(job, store);

    public static void SaveSyncedConfig(SqliteTransaction transaction, string accountId,
        KuaishouPersonalConfig personal, KuaishouPersonalConfig enterprise)
    {
        AccountJsonSettingStore.SaveInTransaction(transaction, accountId, PersonalDatabaseKey, personal);
        AccountJsonSettingStore.SaveInTransaction(transaction, accountId, EnterpriseDatabaseKey, enterprise);
    }

    public static KuaishouPersonalConfig? ReadEditionSettings(AccountJsonSettingStore store, string accountId, PublishPlatform platform) =>
        ReadStoredConfig(store, accountId, platform == PublishPlatform.KuaishouEnterpriseRevenue ? EnterpriseDatabaseKey : PersonalDatabaseKey);

    private static KuaishouPersonalConfig LoadSharedConfig(PublishJob job, AccountJsonSettingStore? store = null)
    {
        store ??= DatabaseStore;
        var personalStored = ReadStoredConfig(store, job.AccountId, PersonalDatabaseKey);
        var enterpriseStored = ReadStoredConfig(store, job.AccountId, EnterpriseDatabaseKey);
        if (LooksConfigured(personalStored)) return personalStored!;
        if (LooksConfigured(enterpriseStored)) return enterpriseStored!;

        foreach (var path in SharedConfigFiles(job))
        {
            var fromFile = ReadConfigFile(path);
            if (fromFile is not null) return fromFile;
        }

        return personalStored ?? enterpriseStored ?? new KuaishouPersonalConfig();
    }

    private static KuaishouPersonalConfig? ReadStoredConfig(AccountJsonSettingStore? store, string? accountId, string databaseKey)
    {
        if (!string.IsNullOrWhiteSpace(accountId) && store?.TryLoad<KuaishouPersonalConfig>(accountId, databaseKey, out var stored) == true)
            return stored;
        return null;
    }

    private static IEnumerable<string> SharedConfigFiles(PublishJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.ConfigPath))
            yield return job.ConfigPath;
        yield return DefaultConfigPath(job.AccountId, PublishPlatform.KuaishouPersonalRevenue);
        yield return DefaultConfigPath(job.AccountId, PublishPlatform.KuaishouEnterpriseRevenue);
    }

    private static KuaishouPersonalConfig? ReadConfigFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<KuaishouPersonalConfig>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"快手分账配置文件格式错误：{ex.Message}", ex);
        }
    }

    private static bool LooksConfigured(KuaishouPersonalConfig? config) =>
        config is not null && (
            config.LegacyImportCompleted || config.VideoMetadataEnabled ||
            config.PersonalProductionOrganization != null ||
            !string.IsNullOrWhiteSpace(config.KuaishouNickname) ||
            !string.IsNullOrWhiteSpace(config.AdvertiserId) ||
            !string.IsNullOrWhiteSpace(config.KuaishouId) ||
            !string.IsNullOrWhiteSpace(config.Username) ||
            !string.IsNullOrWhiteSpace(config.RealName) ||
            !string.IsNullOrWhiteSpace(config.CommitmentPdfPath) ||
            !string.IsNullOrWhiteSpace(config.AppId) ||
            !string.IsNullOrWhiteSpace(config.AccessToken));

    private static KuaishouCredentials LoadSharedCredentials(string accountId)
    {
        var personal = CredentialStore!.Load(accountId, PublishPlatform.KuaishouPersonalRevenue);
        if (HasCredentials(personal)) return personal;
        var enterprise = CredentialStore.Load(accountId, PublishPlatform.KuaishouEnterpriseRevenue);
        return HasCredentials(enterprise) ? enterprise : personal;
    }

    private static bool HasCredentials(KuaishouCredentials credentials) =>
        !string.IsNullOrWhiteSpace(credentials.AppSecret) ||
        !string.IsNullOrWhiteSpace(credentials.AuthCode) ||
        !string.IsNullOrWhiteSpace(credentials.AccessToken) ||
        !string.IsNullOrWhiteSpace(credentials.RefreshToken) ||
        !string.IsNullOrWhiteSpace(credentials.LoginPhone) ||
        !string.IsNullOrWhiteSpace(credentials.LoginPassword);

    private static void ApplyLegacySettings(KuaishouPersonalConfig config, PublishPlatform platform)
    {
        if (config.LegacyImportCompleted) return;
        var path = KuaishouLegacyConfigImporter.DefaultSettingsPath;
        if (!File.Exists(path)) return;
        try
        {
            KuaishouLegacyConfigImporter.Import(path, config, platform);
        }
        catch (Exception)
        {
        }
    }

    public static bool IsForeignWindowsPath(string? value) =>
        OperatingSystem.IsMacOS() && !string.IsNullOrWhiteSpace(value) &&
        ((value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':') ||
         value.StartsWith(@"\\", StringComparison.Ordinal));

    private static string Resolve(string value, string root, string fallback)
    {
        if (OperatingSystem.IsMacOS() && !string.IsNullOrWhiteSpace(value) && !IsForeignWindowsPath(value) && !Path.IsPathRooted(value))
            value = value.Replace('\\', '/');
        return Path.GetFullPath(string.IsNullOrWhiteSpace(value) || IsForeignWindowsPath(value)
            ? Path.Combine(root, fallback)
            : Path.IsPathRooted(value) ? value : Path.Combine(root, value));
    }

    private static string Safe(string value)
    {
        foreach (var ch in Path.GetInvalidFileNameChars()) value = value.Replace(ch, '_');
        return value;
    }
}
