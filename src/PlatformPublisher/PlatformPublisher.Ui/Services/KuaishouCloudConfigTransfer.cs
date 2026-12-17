using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;
using Account = ChannelsPublisher.Core.Models.PublishAccount;
using AccountStore = ChannelsPublisher.Core.Services.AccountStore;
using Config = PlatformPublisher.Kuaishou.Publishing.KuaishouPersonalConfig;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer(
    PlatformDatabase database,
    KuaishouAccountAiStore aiStore,
    VideoDedupTemplateCatalog templates,
    KuaishouCredentialStore credentials,
    IClientSettingsRepository? downloadSettings = null,
    IClientSettingsRepository? workspaceSettings = null,
    Func<string, string, string, bool>? sessionExpired = null,
    Func<string, PublishPlatform, CancellationToken, Task<string?>>? verifyUploadUid = null) : IKuaishouCloudConfigSection, IWorkspaceAccountTransfer
{
    private const int Version = 1;
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private readonly AccountJsonSettingStore _settings = new(database);

    // Only these publish-form fields are included in the unencrypted configuration.
    private static readonly string[] PortableFields =
    [
        nameof(Config.CommitmentRecipientCompanyName), nameof(Config.RealName), nameof(Config.Gender),
        nameof(Config.NativeProducerName), nameof(Config.NativeProducerGender),
        nameof(Config.SubmitPreCheckWaitSeconds), nameof(Config.RevenueShareHeadless), nameof(Config.Headless),
        nameof(Config.KeepBrowserOpenOnFailure),
        nameof(Config.KuaishouNickname), nameof(Config.KuaishouId), nameof(Config.Username),
        nameof(Config.Category), nameof(Config.CategoryLevel1), nameof(Config.CategoryLevel2), nameof(Config.CategoryLevel3),
        nameof(Config.ProductMethod), nameof(Config.SeriesContentType),
        nameof(Config.ProductionCost), nameof(Config.AverageEpisodeMinutes), nameof(Config.BroadcastDate),
        nameof(Config.SaleType), nameof(Config.FreeEpisodeCount), nameof(Config.UnlockEpisodeCount),
        nameof(Config.EpisodePrice), nameof(Config.SeriesPrice), nameof(Config.Actors), nameof(Config.Directors),
        nameof(Config.DirectorInfoJson), nameof(Config.Screenwriters), nameof(Config.ScreenwriterInfoJson),
        nameof(Config.ProductionOrganization), nameof(Config.PersonalProductionOrganization), nameof(Config.AudienceGender),
        nameof(Config.PlotLabels), nameof(Config.TagLabels), nameof(Config.HasCopyrightProof),
        nameof(Config.CopyrightValidStartTime), nameof(Config.CopyrightValidEndTime), nameof(Config.HasSubAuthorizationRight),
        nameof(Config.FullSceneDisplay), nameof(Config.RevenueShareFullSceneDisplay), nameof(Config.UploadPortal), nameof(Config.UploadTransport),
        nameof(Config.VideoMetadataEnabled), nameof(Config.BroadcastTimeMode), nameof(Config.SpecialTheme),
        nameof(Config.UploadTimeoutMinutes), nameof(Config.RunMode), nameof(Config.ForceRerun),
        nameof(Config.StepCreateSeries), nameof(Config.StepUploadImages), nameof(Config.StepUploadVideos),
        nameof(Config.StepUploadVideosOss), nameof(Config.StepSubmitSeries), nameof(Config.StepOnlineSeries),
        nameof(Config.StepDistributionSeries), nameof(Config.StepDeleteOssVideos),
        nameof(Config.ProjectImageTemplateId), nameof(Config.UploadProjectImageTemplateId),
        nameof(Config.PersonalProjectImageTemplateId), nameof(Config.EnterpriseProjectImageTemplateId),
        nameof(Config.PrepareDownload), nameof(Config.PrepareRewriteInfo), nameof(Config.PrepareGeneratePoster),
        nameof(Config.PrepareGenerateGuaranteeLetter), nameof(Config.PrepareGenerateProjectImages),
        nameof(Config.PrepareAutoFillInfo), nameof(Config.PrepareForceRerunCompletedSteps),
        nameof(Config.AutoOnlineEnabled), nameof(Config.ScheduledShelfEnabled), nameof(Config.ScheduledShelfMode),
        nameof(Config.ScheduledShelfIntervalHours), nameof(Config.ScheduledShelfDailyTime),
        nameof(Config.ScheduledShelfOnlyWhenIdle), nameof(Config.ScheduledShelfMaxItemsPerRound),
        nameof(Config.AutoOnlineIntervalMinutes), nameof(Config.AutoOnlineMaxItemsPerRound),
        nameof(Config.AutoOnlineMaxWaitDays), nameof(Config.AutoOnlineOnlyWhenIdle),
        nameof(Config.DistributionEnabled), nameof(Config.DistributionMode), nameof(Config.DistributionDefaultRatePercent),
        nameof(Config.DistributionSubmitEnabled), nameof(Config.DistributionAllowJuxing),
        nameof(Config.DistributionAllowOnlineTime), nameof(Config.DistributionAllowOnlineTimeText),
        nameof(Config.OnlineAutoDistributionEnabled), nameof(Config.OnlineCleanupEnabled),
        nameof(Config.OnlineKeepOnlineDays), nameof(Config.OnlineKeepRejectedDays), nameof(Config.OnlineKeepInvalidDays),
        nameof(Config.OnlineKeepManualOnlineDays), nameof(Config.OnlineNotifyEnabled),
        nameof(Config.OnlineNotifyRejectedEnabled), nameof(Config.OnlineNotifyRejectedOnce),
        nameof(Config.OnlineShowResultDialog), nameof(Config.OnlineNoticeConditions),
        nameof(Config.SettlementFullInfoSystemPrompt), nameof(Config.SettlementFullInfoBatchPrompt), nameof(Config.SettlementFullInfoRetryPrompt),
    ];

    public KuaishouCloudConfigExport? Export() => ExportCore(null, null, true);

    public KuaishouCloudConfigExport? ExportSelected(IReadOnlySet<string>? selection) => ExportCloudSelected(selection, false);

    public KuaishouCloudConfigExport? ExportCloudSelected(IReadOnlySet<string>? selection, bool includeDirectories) =>
        ExportCore(selection, null, true, includeDirectories);

    private KuaishouCloudConfigExport? ExportCore(IReadOnlySet<string>? selection,
        List<LocalEntry>? local, bool secrets, bool includeDirectories = false)
    {
        var roster = ReadAccounts();
        var accounts = roster
            .Where(account => selection == null || selection.Contains(account.Id))
            .Where(account => !account.KuaishouRemovedFromWorkspace &&
                (KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out _) ||
                 local == null && !account.IsWeixinWorkspaceAccount && string.IsNullOrWhiteSpace(account.KuaishouAccountEdition)))
            .ToArray();
        if (accounts.Length == 0)
            return null;
        var rows = new List<CloudUploadRow>();
        var entries = new List<CloudAccount>();
        var logins = new List<KuaishouCloudLoginState.Snapshot>();
        var privateData = new List<KuaishouCloudLoginState.Snapshot>();
        var warnings = new List<string>();
        var pdfs = new Dictionary<string, KuaishouCloudConfigPdf>(StringComparer.Ordinal);
        var cloud = local == null;
        var missing = new List<string>();
        T Field<T>(string label, Func<T> read, T fallback)
        {
            try { return read(); }
            catch (Exception ex) when (cloud && OptionalFieldError(ex))
            {
                missing.Add(label);
                return fallback;
            }
        }

        var catalog = Field("视频去重", () => templates.Load(), null);
        var platformAi = Field("AI 预设", () => PlatformAiDefaults.Load(PlatformAiTarget.Kuaishou), null);
        var defaults = Field("平台默认值", () => workspaceSettings?.Load(), null);
        var download = Field("下载配置", () => downloadSettings is null ? null : KuaishouDownloadBackup.Capture(downloadSettings.Load()), null);
        var common = missing.ToArray();
        foreach (var account in accounts)
        {
            missing.Clear();
            missing.AddRange(common);
            if (!ValidAccountId(account.Id))
                throw new InvalidOperationException("快手账号档案标识无效，请检查账号配置。");
            var edition = account.KuaishouAccountEdition?.Trim().ToLowerInvariant() ?? "";
            var configured = KuaishouAccountEdition.TryGetPlatform(edition, out var platform);
            if (!configured) missing.Add("账号类型");
            var source = Field("发布配置", () => ReadConfig(account), null);
            var config = source ?? new Config();
            var state = secrets && configured ? Field("登录态", () =>
            {
                var path = AuthStatePath(account, edition);
                return cloud && sessionExpired?.Invoke(account.Id, edition, path) == true ? null : KuaishouCloudLoginState.Read(path);
            }, null) : null;
            var saved = configured ? Field("登录凭据", () => credentials.Load(account.Id, platform), null) : null;
            if (saved != null && string.IsNullOrWhiteSpace(saved.LoginPhone))
                saved = Field("登录凭据", () => credentials.Load(account.Id, KuaishouAccountEdition.Other(platform)), null);
            var hasCredentials = secrets && saved != null && !string.IsNullOrWhiteSpace(saved.LoginPhone) && !string.IsNullOrEmpty(saved.LoginPassword)
                && (string.IsNullOrWhiteSpace(config.LoginPhone) ||
                    KuaishouPasswordLogin.NormalizePhone(config.LoginPhone) == KuaishouPasswordLogin.NormalizePhone(saved.LoginPhone));
            PdfReference? commitment = null;
            if (!string.IsNullOrWhiteSpace(config.CommitmentPdfPath))
            {
                var path = config.CommitmentPdfPath;
                var sha = ReadPdfHash(path);
                if (sha != null)
                {
                    commitment = new PdfReference(sha, Path.GetFileName(path));
                    pdfs.TryAdd(sha, new(sha, commitment.FileName, path));
                }
                else if (!cloud) throw new InvalidDataException($"账号「{account.Name}」的固定承诺函 PDF 不可用或超过 8 MB。");
                else missing.Add(Field("承诺函不可读", () => File.Exists(path) && new FileInfo(path).Length > KuaishouCloudConfigPdf.MaxBytes
                    ? "承诺函超过 8 MB" : "承诺函缺失或格式无效", "承诺函不可读"));
            }
            var ai = Field("AI 配置", () => CaptureAi(aiStore.Load(account.Id), platformAi, defaults), null);
            var template = commitment == null ? Field("承诺函模板", () => ReadAsset(config.CommitmentTemplateDocxPath, true), null) : null;
            var seal = template != null || cloud ? Field("印章", () => ReadAsset(config.CommitmentSealPath, false), null) : null;
            var images = Field("工程图模板", () => ReadImageTemplate(config, edition, defaults?.TiktokProjectImageTemplateRoot), null);
            var key = VideoDedupTemplateAccount.ForKuaishou(account.Id);
            var enabled = Field("视频去重", () => _settings.TryLoad<bool>(account.Id, KuaishouVideoDedup.EnabledKey, out var on) && on, false);
            var dedup = Field("视频去重", () => catalog?.SelectedTemplateId(key) is null ? null : catalog.DefaultFor(key), null);
            var work = includeDirectories ? Field("工作目录", () => KuaishouAccountDirectories.WorkRoot(account, platform), null) : null;
            var archive = includeDirectories
                ? Field("归档目录", () => KuaishouAccountDirectories.ArchiveSetting(account, platform, config.ArchiveRootDirectory), null)
                : null;
            var portable = ai == null ? null : Field("AI 配置", () => aiStore.HasSettings(account.Id) || platformAi != null || defaults != null
                ? PortableAi(ai) : null, null);
            var accountSecrets = new KuaishouCloudLoginState.Snapshot(account.Id, edition, config.KuaishouId,
                state ?? [], hasCredentials ? saved!.LoginPhone : null, hasCredentials ? saved!.LoginPassword : null)
            {
                TextKeys = ai?.TextKeys, ImageKeys = ai?.ImageKeys, Template = template, Seal = seal,
                Download = privateData.Count == 0 ? download : null, ImageTemplate = images
            };
            if (cloud)
            {
                accountSecrets = TrimLargeAssets(accountSecrets, missing);
                if (missing.Count != 0) accountSecrets = accountSecrets with { Missing = missing.Distinct().ToArray() };
            }
            if (local != null)
                local.Add(new LocalEntry(accountSecrets with
                {
                    // A local package can be imported one account at a time.
                    Download = secrets ? download : null, TextKeys = secrets ? ai?.TextKeys : null, ImageKeys = secrets ? ai?.ImageKeys : null
                }, commitment == null ? null : File.ReadAllBytes(config.CommitmentPdfPath)));
            var name = string.IsNullOrWhiteSpace(account.Name) ? account.Id : account.Name;
            entries.Add(new CloudAccount(account.Id, name, edition, account.KuaishouPersonalAccount,
                account.KuaishouEnterpriseAccount, source == null ? new JsonObject { [nameof(Config.KuaishouId)] = config.KuaishouId } : ConfigFields(config),
                portable, enabled, dedup, commitment, work, archive));
            if (state != null || hasCredentials)
                logins.Add(new(account.Id, edition, config.KuaishouId, state ?? [],
                    hasCredentials ? saved!.LoginPhone : null, hasCredentials ? saved!.LoginPassword : null));
            privateData.Add(accountSecrets);
            if (state == null && !hasCredentials) missing.Add("登录信息");
            if (commitment == null && template == null) missing.Add("承诺函");
            if (ai == null || ai.TextKeys.Count == 0 || ai.ImageKeys.Count == 0) missing.Add("AI 密钥");
            if (missing.Count > 0) warnings.Add($"{name} 缺少{string.Join("、", missing)}");
            rows.Add(new(account.Id, string.IsNullOrWhiteSpace(config.KuaishouNickname) ? name : config.KuaishouNickname.Trim(),
                edition, commitment?.Sha256, string.Join("、", missing)));
        }
        var reserved = roster.Select(a => a.Id).Except(entries.Select(a => a.Id), StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var package = new Package(Version, entries.ToArray());
        return new KuaishouCloudConfigExport(JsonSerializer.SerializeToUtf8Bytes(package, WireJson), entries.Count)
        {
            Rows = rows,
            ReviewUpload = (previous, previousKey) => ReviewUpload(entries, privateData, previous, previousKey, reserved),
            MergeBackup = (previous, previousKey, excluded, key, envelope, failedPdfs) =>
                MergeUpload(entries, privateData, previous, previousKey, reserved.Union(excluded).ToHashSet(StringComparer.OrdinalIgnoreCase), key, envelope, failedPdfs),
            PDFs = pdfs.Values.ToArray(),
            PersonalCount = entries.Count(item => item.Edition == "personal"),
            UnconfiguredCount = entries.Count(item => item.Edition == ""),
            LoginStateCount = logins.Count(item => item.State.Length > 0),
            CredentialCount = logins.Count(item => item.Phone is not null),
            Readiness = "\n使用软件账号加密保护登录信息、所选模型密钥、模板和下载配置。" +
                (warnings.Count == 0 ? "" : "\n" + string.Join("\n", warnings)),
            ProtectForAccount = (key, envelope) =>
            {
                var header = package with { Version = 2, WrappedKey = envelope };
                var secret = KuaishouCloudLoginState.Protect(privateData, key, RandomNumberGenerator.GetBytes(16), HeaderHash(header));
                return JsonSerializer.SerializeToUtf8Bytes(header with { LoginStates = secret }, WireJson);
            },
            ProtectLoginStates = logins.Count == 0 ? null : passphrase => JsonSerializer.SerializeToUtf8Bytes(
                package with { LoginStates = KuaishouCloudLoginState.Protect(logins, passphrase) }, WireJson)
        };
    }

    public KuaishouCloudConfigRestore PrepareRestore(byte[] data) =>
        PrepareRestoreAsync(data, (_, _) => Task.FromException<byte[]>(new IOException("需要从云端下载承诺函 PDF。")), CancellationToken.None)
            .GetAwaiter().GetResult();

    public Task<KuaishouCloudConfigRestore> PrepareRestoreAsync(byte[] data,
        Func<string, CancellationToken, Task<byte[]>> downloadPdf, CancellationToken ct) =>
        PrepareCoreAsync(data, downloadPdf, ct, null);

    private async Task<KuaishouCloudConfigRestore> PrepareCoreAsync(byte[] data,
        Func<string, CancellationToken, Task<byte[]>> downloadPdf, CancellationToken ct,
        Dictionary<string, KuaishouCloudLoginState.Snapshot>? localAssets,
        IReadOnlyDictionary<string, ResolvedChoice>? selections = null, bool includeMatched = true)
    {
        var package = JsonSerializer.Deserialize<Package>(data, WireJson) ?? throw new JsonException("快手配置包为空。");
        if (package.Version is not (Version or 2) || package.Accounts is not { Length: > 0 } ||
            (package.Version == 2 && (package.WrappedKey is not { Length: 60 } || package.LoginStates is null)) ||
            (package.Version == Version && package.WrappedKey is not null))
            throw new JsonException("快手配置包版本或账号清单无效。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in package.Accounts)
        {
            if (entry is null || !ValidAccountId(entry.Id) ||
                string.IsNullOrWhiteSpace(entry.Name) || !ids.Add(entry.Id) ||
                entry.Edition is not ("personal" or "enterprise" or "") || entry.Config is null)
                throw new JsonException("快手配置包包含无效或重复的账号。");
            _ = MergeConfig(new Config(), entry.Config);
            if (entry.CommitmentPdf is { } pdf && !ValidPdfHash(pdf.Sha256))
                throw new JsonException("承诺函 PDF 校验值无效。");
            if (entry.Ai is not null) _ = PortableAi(entry.Ai);
        }
        var backup = package.LoginStates;
        if (backup is not null)
            KuaishouCloudLoginState.Validate(backup, package.Accounts.Length);
        var workspace = ClientWorkspace.Id;
        var plan = Plan(package.Accounts, selections, includeMatched, cloud: localAssets is null);
        var conflicts = plan.Where(item => item.Conflict is not null).Select(item => item.Conflict!).ToArray();
        var options = new KuaishouRestoreOptions
        {
            RestoreDirectories = localAssets is not null,
            Sessions = (backup?.SessionCount ?? backup?.Count ?? 0) > 0,
            Credentials = backup?.CredentialCount > 0,
        };
        Dictionary<string, KuaishouCloudLoginState.Snapshot>? unlocked = localAssets;
        var download = localAssets?.Values.FirstOrDefault()?.Download;
        options.HasDownload = options.RestoreDownload = includeMatched && download is not null && downloadSettings is not null;
        string? AcceptSnapshots(KuaishouCloudLoginState.Snapshot[] snapshots, bool replace)
        {
            var accounts = package.Accounts.ToDictionary(account => account.Id, StringComparer.OrdinalIgnoreCase);
            var states = new Dictionary<string, KuaishouCloudLoginState.Snapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in snapshots)
            {
                if (snapshot?.AccountId is not { } id || !accounts.TryGetValue(id, out var account) ||
                    snapshot.Edition != account.Edition || !Same(snapshot.PlatformId, CloudPlatformId(account)) ||
                    snapshot.State is null || (snapshot.Phone is null) != (snapshot.Password is null) ||
                    (snapshot.Phone is not null && (string.IsNullOrWhiteSpace(snapshot.Phone) || string.IsNullOrEmpty(snapshot.Password))) ||
                    !states.TryAdd(id, snapshot))
                    return "快手登录状态与备份账号不匹配。";
            }
            if (states.Values.Count(item => item.Phone is not null) != backup!.CredentialCount ||
                states.Values.Count(item => item.State.Length > 0) != (backup.SessionCount ?? backup.Count))
                return "快手登录备份数量与清单不一致。";
            unlocked = states;
            options.ReplaceLocalSessions = replace;
            return null;
        }

        void UnlockForAccount(byte[] key)
        {
            try
            {
                var snapshots = KuaishouCloudLoginState.Unlock(backup!, key, HeaderHash(package));
                if (AcceptSnapshots(snapshots, false) is { } error) throw new InvalidDataException(error);
                download = snapshots.FirstOrDefault()?.Download;
                options.HasDownload = options.RestoreDownload = includeMatched && download is not null && downloadSettings is not null;
                if (download is not null && downloadSettings is not null)
                    options.DownloadDeviceLabel = download.MissingDeviceLabel(downloadSettings.Load());
                options.HasAiKeys = snapshots.Any(s => s.TextKeys?.Count > 0 || s.ImageKeys?.Count > 0);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidDataException("快手备份与当前账号不匹配或内容已损坏。", ex);
            }
        }

        string? UnlockLoginStates(string passphrase, bool replace)
        {
            unlocked = null;
            try
            {
                return AcceptSnapshots(KuaishouCloudLoginState.Unlock(backup!, passphrase), replace);
            }
            catch (CryptographicException)
            {
                return "备份口令不正确，或登录状态备份已损坏。";
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return "快手登录状态备份格式不正确。";
            }
        }

        var directories = new List<CloudDirectoryConflict>();
        foreach (var item in plan.Where(item => item.Kind != Change.Skip))
        {
            var source = item.Source;
            if (source.Edition == "") continue;
            var name = CloudProfileName(source);
            var account = $"快手 · {name}（{KuaishouAccountEdition.Label(source.Edition)}）";
            var local = WorkPath(item.Destination, source.Edition);
            directories.Add(new(source.Id, account + " · 工作目录", local, source.WorkDirectory ?? "", true, item.Destination?.Id)
                { Nickname = name, KuaishouId = CloudPlatformId(source), LocalWorkspace = local });
            directories.Add(new(source.Id, account + " · 归档目录", ArchivePath(item.Destination, source.Edition),
                source.ArchiveDirectory ?? "", true, item.Destination?.Id)
                { IsArchive = true, Nickname = name, KuaishouId = CloudPlatformId(source), LocalWorkspace = local });
        }
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var downloaded = 0;
        var eligible = plan.Where(item => item.Kind != Change.Skip).ToArray();
        var localPDFs = eligible.ToDictionary(item => item.Source.Id, item =>
        {
            var path = item.Destination is null ? "" : ReadConfig(item.Destination).CommitmentPdfPath;
            return (Path: path, Hash: ReadPdfHash(path));
        });
        var fallback = eligible.Where(item => item.Source.CommitmentPdf is not null && localPDFs[item.Source.Id].Hash is null).ToArray();
        var choices = eligible.Where(item => item.Source.CommitmentPdf is { } pdf &&
                localPDFs[item.Source.Id].Hash is { } hash && pdf.Sha256 != hash)
            .Select(item => new CloudCommitmentChoice(item.Source.Id,
                $"{item.Source.Name}（{KuaishouAccountEdition.Label(item.Source.Edition)}）",
                localPDFs[item.Source.Id].Path, item.Source.CommitmentPdf!.FileName)).ToArray();

        async Task PreparePDFs(IEnumerable<ChangePlan> selected, CancellationToken cancellation)
        {
            foreach (var hash in selected.Select(item => item.Source.CommitmentPdf!.Sha256).Distinct(StringComparer.Ordinal))
            {
                cancellation.ThrowIfCancellationRequested();
                if (files.ContainsKey(hash)) continue;
                var basePath = Path.GetDirectoryName(database.Path)!;
                var local = localPDFs.Values.FirstOrDefault(item => item.Hash == hash).Path;
                try
                {
                    var legacy = Path.Combine(basePath, "cloud-commitment-pdfs", hash + ".pdf");
                    if (local is null && ReadPdfHash(legacy) == hash) local = legacy;
                    if (local is null)
                    {
                        var cache = PdfDestination(basePath, ["pdf"], hash[..16], hash);
                        if (File.Exists(cache) && ReadPdfHash(cache) == hash)
                        {
                            files[hash] = cache;
                            continue;
                        }
                        var bytes = await downloadPdf(hash, cancellation).ConfigureAwait(false);
                        if (bytes.Length > KuaishouCloudConfigPdf.MaxBytes || !bytes.AsSpan().StartsWith("%PDF-"u8) ||
                            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != hash)
                            throw new InvalidDataException("承诺函 PDF 下载校验失败。");
                        var temp = Path.Combine(Path.GetDirectoryName(cache)!, Path.GetRandomFileName());
                        try
                        {
                            await File.WriteAllBytesAsync(temp, bytes, cancellation).ConfigureAwait(false);
                            File.Move(temp, cache);
                        }
                        finally { File.Delete(temp); }
                        local = cache;
                        downloaded++;
                    }
                }
                catch (Exception ex) when (localAssets == null && !cancellation.IsCancellationRequested &&
                    (OptionalFieldError(ex) || ex is HttpRequestException or TimeoutException or OperationCanceledException))
                {
                    // A missing or invalid PDF must not discard the rest of this account.
                    continue;
                }
                files[hash] = local;
            }
        }
        await PreparePDFs(fallback, ct).ConfigureAwait(false);
        string[] SelectedAccounts() => eligible.Where(item => item.Source.CommitmentPdf is { } pdf &&
            files.ContainsKey(pdf.Sha256) && (localPDFs[item.Source.Id].Hash == null ||
                choices.Any(c => c.UseCloud && c.AccountId == item.Source.Id))).Select(item => item.Source.Id).ToArray();
        var preview = new List<string> { $"快手配置新增 {plan.Count(item => item.Kind == Change.Add)} 个，更新 {plan.Count(item => item.Kind == Change.Update)} 个。" };
        foreach (var item in plan)
        {
            var edition = KuaishouAccountEdition.Label(item.Source.Edition);
            var result = item.Kind switch
            {
                Change.Add when item.Explicit => "另建独立档案",
                Change.Add when item.DuplicateName => "同名账号会另建独立档案",
                Change.Add => "新增",
                Change.Update when item.Explicit => $"绑定并更新本机账号「{item.Destination!.Name}」",
                Change.Update => $"更新本机账号「{item.Destination!.Name}」",
                _ when item.Conflict is { } conflict => $"身份冲突，跳过 · {conflict.Reason}",
                _ => "本次未选中，跳过"
            };
            preview.Add($"{item.Source.Name}（{edition}） · {result}");
        }
        preview.Add(backup is null
            ? "云端备份没有快手登录状态，继续沿用本机登录。"
            : $"云端有 {backup.SessionCount ?? backup.Count} 份快手登录状态、{backup.CredentialCount} 份登录账号及密码。" +
                (package.Version == Version ? "旧版加密登录信息需要原备份口令。" : ""));
        preview.Add($"承诺函 PDF 保留本机 {localPDFs.Count(item => item.Value.Hash is not null)} 个账号，云端可补齐 {SelectedAccounts().Length} 个账号。");
        var matchingLocal = eligible.Where(item => item.Source.CommitmentPdf is { } pdf &&
                localPDFs[item.Source.Id].Hash == pdf.Sha256)
            .Select(item => item.Source.CommitmentPdf!.Sha256).ToHashSet(StringComparer.Ordinal);
        string TransferSummary() => $"承诺函 PDF 下载 {downloaded} 份，复用 {matchingLocal.Union(files.Keys).Count() - downloaded} 份。";
        if (files.Count > 0 || matchingLocal.Count > 0)
            preview.Add(TransferSummary());
        var issues = new List<CloudRestoreIssue>();
        var applied = new List<ChangePlan>();
        options.Preview = () => CompareAccounts(plan, options, unlocked, directories, choices, files, download);
        string MissingSummary()
        {
            var lines = new List<string>();
            foreach (var item in eligible)
            {
                var source = item.Source;
                var snapshot = unlocked?.GetValueOrDefault(source.Id);
                var gaps = new List<string>();
                if (localPDFs[source.Id].Hash == null && snapshot?.Template == null &&
                    (source.CommitmentPdf == null || !files.ContainsKey(source.CommitmentPdf.Sha256)))
                    gaps.Add(source.CommitmentPdf != null ? "承诺函 PDF 下载失败" :
                        snapshot?.Missing?.FirstOrDefault(m => m.StartsWith("承诺函")) ?? "缺少承诺函");
                if (snapshot?.State is not { Length: > 0 } && (backup == null || unlocked != null))
                    gaps.Add("无云端登录态");
                if (snapshot?.Missing is { } missing)
                    gaps.AddRange(missing.Where(m => !m.StartsWith("承诺函") && m != "登录态"));
                if (gaps.Count > 0) lines.Add($"「{source.Name}」 · {string.Join("，", gaps.Distinct())}");
            }
            return lines.Count == 0 ? "" : $"\n\n{lines.Count} 个账号有缺项，可继续同步，已有本地资料会保留。\n" +
                string.Join("\n", lines);
        }
        return new KuaishouCloudConfigRestore(string.Join(Environment.NewLine, preview), () =>
        {
            IReadOnlyList<CloudDirectoryConflict> selectedDirectories = options.RestoreDirectories ? directories : [];
            if (!options.PublishSettings && !options.HasLoginSelection && !options.RestoreDownload && selectedDirectories.All(choice => choice.KeepLocal))
                return "已跳过快手配置恢复。";
            if (package.Version == 2 && unlocked is null) throw new InvalidOperationException("请先使用软件账号解密快手配置。");
            if (backup is not null && options.HasLoginSelection && unlocked is null)
                throw new InvalidOperationException("请先输入快手登录状态的备份口令。");
            applied.Clear();
            issues.Clear();
            options.Failures.Clear();
            var selectedPdfs = SelectedAccounts();
            string Save(string? onlyId) => Apply(package.Accounts, plan, selections, includeMatched, files, selectedDirectories,
                selectedPdfs, unlocked, options.ReplaceLocalSessions, options, localAssets is null, workspace, onlyId);
            string result;
            if (options.Selection == null)
            {
                result = Save(null);
                applied.AddRange(eligible);
            }
            else
            {
                var chosen = eligible.Where(item => options.Selection.TryGetValue(item.Source.Id, out var keys) && keys.Count > 0).ToArray();
                foreach (var item in chosen)
                {
                    try
                    {
                        if (options.Includes(item.Source.Id, "pdf") && !selectedPdfs.Contains(item.Source.Id))
                            throw new InvalidDataException("承诺函 PDF 未能下载，请重试。");
                        Save(item.Source.Id);
                        applied.Add(item);
                    }
                    catch (Exception ex) when (OptionalFieldError(ex) || ex is Microsoft.Data.Sqlite.SqliteException)
                    {
                        options.Failures[item.Source.Id] = CloudProfileName(item.Source);
                    }
                }
                result = $"快手配置新增 {applied.Count(item => item.Kind == Change.Add)} 个，更新 {applied.Count(item => item.Kind == Change.Update)} 个，" +
                    $"跳过 {plan.Length - chosen.Length} 个，失败 {options.Failures.Count} 个。";
                if (options.Failures.Count > 0) result += "\n失败账号：" + string.Join("、", options.Failures.Values);
            }
            if (options.PublishSettings && options.Selection == null) result += " " + TransferSummary();
            if (options.RestoreDownload && download is not null && downloadSettings is not null)
            {
                try { downloadSettings.Update(settings => download.Apply(settings, options.DownloadDeviceId)); }
                catch (Exception) { result += " 下载链路保存失败，请在系统设置中检查。"; }
            }
            return result;
        })
        {
            Conflicts = conflicts,
            ReviewAccounts = selections is not null || conflicts.Length == 0 ? null : (choices, include, token) =>
            {
                if (choices.Keys.Any(id => !conflicts.Any(item => Same(item.AccountId, id))))
                    throw new InvalidOperationException("账号处理选项已失效，请重新下载并确认。");
                var resolved = choices.ToDictionary(pair => pair.Key, pair => new ResolvedChoice(pair.Value,
                    pair.Value.Create ? "acct-" + Guid.NewGuid().ToString("N") : null), StringComparer.OrdinalIgnoreCase);
                return PrepareCoreAsync(data, downloadPdf, token, localAssets, resolved, include);
            },
            Options = options,
            WrappedKey = package.WrappedKey,
            UnlockForAccount = package.Version == 2 ? UnlockForAccount : null,
            UnlockLoginStates = backup is not null && package.Version == Version ? UnlockLoginStates : null,
            MissingSummary = MissingSummary,
            Issues = issues,
            CheckRestored = token => CheckRestoredAsync(applied.ToArray(), options, unlocked, token, verifyOnline: localAssets is null, issues),
            Directories = directories,
            Commitments = choices,
            PrepareSelectedPDFs = token => PreparePDFs(eligible.Where(item => options.Includes(item.Source.Id, "pdf") && choices.Any(choice => choice.UseCloud && choice.AccountId == item.Source.Id)), token)
        };
    }

    private static string WorkPath(Account? account, string edition)
    {
        KuaishouAccountEdition.TryGetPlatform(edition, out var platform);
        return KuaishouAccountDirectories.WorkRoot(account, platform);
    }

    private string ArchivePath(Account? account, string edition)
    {
        if (account is null) return "";
        KuaishouAccountEdition.TryGetPlatform(edition, out var platform);
        return KuaishouAccountDirectories.ArchiveSetting(account, platform, ReadConfig(account).ArchiveRootDirectory);
    }

    private static bool ValidPdfHash(string? hash) => hash is { Length: 64 } &&
        hash.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string? ReadPdfHash(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> prefix = stackalloc byte[5];
            if (stream.Length > KuaishouCloudConfigPdf.MaxBytes || stream.Read(prefix) != prefix.Length ||
                !prefix.SequenceEqual("%PDF-"u8)) return null;
            stream.Position = 0;
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string Apply(CloudAccount[] source, ChangePlan[] reviewed, IReadOnlyDictionary<string, ResolvedChoice>? selections, bool includeMatched,
        IReadOnlyDictionary<string, string> files,
        IReadOnlyList<CloudDirectoryConflict> directories, IReadOnlyCollection<string> useCloudPDF,
        IReadOnlyDictionary<string, KuaishouCloudLoginState.Snapshot>? logins, bool replaceLocalLogins,
        KuaishouRestoreOptions options, bool verifyCloudIdentity, string? workspace, string? onlyId)
    {
        database.WriteGate.Wait();
        var stagedLogins = new Dictionary<string, (PublishPlatform Platform, string Path)>(StringComparer.OrdinalIgnoreCase);
        var committed = false;
        try
        {
            CheckRestoreWorkspace();
            var current = Plan(source, selections, includeMatched, cloud: verifyCloudIdentity);
            if (onlyId != null)
            {
                current = current.Where(item => item.Source.Id == onlyId).ToArray();
                reviewed = reviewed.Where(item => item.Source.Id == onlyId).ToArray();
                directories = directories.Where(d => d.AccountId == onlyId && options.Includes(onlyId, d.IsArchive ? "archive" : "work")).ToArray();
            }
            if (!current.Select(MatchIdentity).SequenceEqual(reviewed.Select(MatchIdentity)))
                throw new InvalidOperationException("本机快手账号已变更，请重新下载并确认。");
            var selected = current.Where(item => item.Kind != Change.Skip &&
                (options.PublishSettings || directories.Any(choice => choice.AccountId == item.Source.Id && !choice.KeepLocal) ||
                 logins is not null && logins.TryGetValue(item.Source.Id, out var snapshot) &&
                 (options.Sessions && snapshot.State.Length > 0 || options.Credentials && snapshot.Phone is not null))).ToArray();
            if (selected.Length == 0)
                return $"快手配置已检查，跳过 {current.Length} 个身份冲突或未选中恢复内容的账号。";
            if (directories.Count > 0)
                ValidateRestoreDirectories(selected, directories);
            // Read local settings before starting the write transaction so existing per-machine fields and keys survive.
            if (!verifyCloudIdentity && options.PublishSettings && files.Any(file => ReadPdfHash(file.Value) != file.Key))
                throw new InvalidOperationException("本机承诺函 PDF 已变更，请重新下载配置。");
            var platformAi = options.PublishSettings && options.RestoreAiKeys && logins != null
                ? PlatformAiDefaults.Load(PlatformAiTarget.Kuaishou) : null;
            var updates = selected.Select(item => PrepareUpdate(item, files, directories, useCloudPDF, options, platformAi,
                logins?.GetValueOrDefault(item.Source.Id))).ToArray();
            var keptLogins = 0;
            var expiredLogins = 0;
            var unverifiedLogins = 0;
            var restoredCredentials = new List<(string Id, PublishPlatform Platform, KuaishouCredentials Value)>();
            for (var index = 0; index < updates.Length; index++)
            {
                var item = updates[index];
                if (logins is null || !logins.TryGetValue(item.Source.Id, out var state))
                    continue;
                if (item.Source.Edition == "") continue;
                if (verifyCloudIdentity && selected[index].Destination is not null &&
                    string.IsNullOrWhiteSpace(selected[index].TargetPlatformId) &&
                    (options.Sessions && state.State.Length > 0 || options.Credentials && state.Phone is not null))
                {
                    unverifiedLogins++;
                    continue;
                }
                if (options.Credentials && options.Includes(item.Source.Id, "credentials") && state.Phone is { } phone && state.Password is { } password)
                {
                    KuaishouAccountEdition.TryGetPlatform(item.Source.Edition, out var editionPlatform);
                    var versions = selections?.ContainsKey(item.Source.Id) == true
                        ? new[] { editionPlatform }
                        : new[] { PublishPlatform.KuaishouPersonalRevenue, PublishPlatform.KuaishouEnterpriseRevenue };
                    foreach (var version in versions)
                    {
                        var local = credentials.Load(item.Account.Id, version);
                        restoredCredentials.Add((item.Account.Id, version, local with { LoginPhone = phone, LoginPassword = password }));
                    }
                    // Load the phone from the protected credential store on this machine.
                    item.Personal.LoginPhone = item.Enterprise.LoginPhone = "";
                }
                if (!options.Sessions || !options.Includes(item.Source.Id, "session") || state.State.Length == 0)
                    continue;
                if (KuaishouCloudLoginState.Filter(state.State) is not { } snapshot)
                {
                    expiredLogins++;
                    continue;
                }

                var edition = item.Source.Edition;
                var existing = KuaishouCloudLoginState.Read(AuthStatePath(item.Account, edition));
                if (existing is not null && (!replaceLocalLogins || existing.AsSpan().SequenceEqual(snapshot)))
                {
                    keptLogins++;
                    continue;
                }

                KuaishouAccountEdition.TryGetPlatform(edition, out var platform);
                var accountId = item.Account.Id;
                var path = KuaishouCloudLoginState.Stage(database.Path, accountId, edition, snapshot);
                stagedLogins.Add(accountId, (platform, path));
            }

            // Only record values confirmed for this restore. Roll back the baseline with its account.
            Dictionary<string, string>? baseline = null;
            if (onlyId != null && verifyCloudIdentity && options.Selection != null)
            {
                var update = updates.Single();
                var sourceAccount = update.Source;
                baseline = Baseline(update.Account.Id, sourceAccount);
                var snapshot = logins?.GetValueOrDefault(onlyId) ?? new KuaishouCloudLoginState.Snapshot(
                    onlyId, sourceAccount.Edition, CloudPlatformId(sourceAccount), []);
                foreach (var (key, hash) in Fingerprints(sourceAccount, snapshot))
                    if (options.Includes(onlyId, key) && key is not ("work" or "archive" or "keys" or "ai") &&
                        (key != "session" || stagedLogins.ContainsKey(update.Account.Id)))
                        baseline[key] = hash;
            }
            using var connection = database.Open();
            using var transaction = connection.BeginTransaction();
            foreach (var saved in restoredCredentials)
                credentials.SaveInTransaction(transaction, saved.Id, saved.Platform, saved.Value);
            var bindings = new Dictionary<string, VideoDedupTemplateEntry?>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in updates)
            {
                var accountId = item.Account.Id;
                AccountStore.SaveInTransaction(transaction, item.Account);
                if (baseline != null)
                    AccountJsonSettingStore.SaveInTransaction(transaction, accountId, BaselineKey(item.Source), baseline);
                if (options.Selection == null || options.Selection[item.Source.Id].Any(key =>
                    key is "profile" or "credentials" or "pdf" or "template" or "seal" or "images" || PortableFields.Contains(key)))
                    Config.SaveSyncedConfig(transaction, accountId, item.Personal, item.Enterprise);
                if (item.Ai is not null)
                    aiStore.SaveInTransaction(transaction, accountId, item.Ai);
                if (options.PublishSettings && logins?.GetValueOrDefault(item.Source.Id)?.Missing?.Contains("视频去重") != true)
                {
                    if (options.Includes(item.Source.Id, "dedupEnabled"))
                        AccountJsonSettingStore.SaveInTransaction(transaction, accountId, KuaishouVideoDedup.EnabledKey, item.Source.DedupEnabled);
                    if (options.Includes(item.Source.Id, "dedup")) bindings[accountId] = item.Source.Dedup;
                }
                if (stagedLogins.TryGetValue(accountId, out var login))
                    Config.SaveRestoredAuthStatePath(transaction, accountId, login.Platform, login.Path);
            }
            void Commit()
            {
                CheckRestoreWorkspace();
                transaction.Commit();
                committed = true;
            }
            if (bindings.Count > 0) templates.ImportKuaishouCloudSelections(bindings, Commit);
            else Commit();
            var summary = $"快手配置已恢复，新增 {selected.Count(item => item.Kind == Change.Add)} 个，"
                + $"更新 {selected.Count(item => item.Kind == Change.Update)} 个，跳过 {current.Length - updates.Length} 个。";
            if (options.Credentials) summary += $" 登录账号及密码恢复 {restoredCredentials.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()} 份。";
            if (unverifiedLogins > 0) summary += $" 有 {unverifiedLogins} 个本机档案缺少已确认的快手 ID，已跳过登录信息。";
            return !options.Sessions ? summary : summary +
                $" 登录状态恢复 {stagedLogins.Count} 份，沿用本机 {keptLogins} 份，已失效或无法读取 {expiredLogins} 份。";
        }
        finally
        {
            if (!committed)
                foreach (var login in stagedLogins.Values)
                    KuaishouCloudLoginState.DeleteStaged(login.Path);
            database.WriteGate.Release();
        }

        void CheckRestoreWorkspace()
        {
            if (!verifyCloudIdentity) return;
            if (ClientWorkspace.Id != workspace)
                throw new InvalidOperationException("XINGE 登录用户或工作区已变化，请重新下载并确认。");
            ClientWorkspace.CheckCurrent();
        }
    }

    private PendingUpdate PrepareUpdate(ChangePlan item, IReadOnlyDictionary<string, string> files,
        IReadOnlyList<CloudDirectoryConflict> directories, IReadOnlyCollection<string> useCloudPDF,
        KuaishouRestoreOptions options, PlatformAiKeyConfiguration? platformAi, KuaishouCloudLoginState.Snapshot? snapshot)
    {
        var publishSettings = options.PublishSettings;
        var source = item.Source;
        bool Include(string key) => options.Includes(source.Id, key);
        var accountId = item.NewId ?? source.Id;
        var account = item.Destination ?? new Account
        {
            Id = accountId, Name = source.Name, ProfileDir = ChannelsPublisher.Core.Services.AppPaths.ProfileDirFor(accountId)
        };
        var existing = item.Destination is not null ? ReadConfig(account) : new Config();
        var personal = Config.ReadEditionSettings(_settings, account.Id, PublishPlatform.KuaishouPersonalRevenue)
            ?? (item.Explicit && source.Edition != "personal" ? new Config() : existing);
        var enterprise = Config.ReadEditionSettings(_settings, account.Id, PublishPlatform.KuaishouEnterpriseRevenue)
            ?? (item.Explicit && source.Edition != "enterprise" ? new Config() : existing);
        var restorePersonal = !item.Explicit || source.Edition == "personal";
        var restoreEnterprise = !item.Explicit || source.Edition == "enterprise";
        // LoadSharedConfig reads the personal copy first, even for an enterprise job.
        // Only mirror portable settings when that copy belongs to the verified target.
        var syncPersonalMirror = item.Explicit && source.Edition == "enterprise" &&
            !string.IsNullOrWhiteSpace(item.TargetPlatformId) && Same(personal.KuaishouId, item.TargetPlatformId);
        if (item.Explicit && !string.IsNullOrWhiteSpace(item.TargetPlatformId))
        {
            var editionId = source.Edition == "personal" ? personal.KuaishouId : enterprise.KuaishouId;
            if (!string.IsNullOrWhiteSpace(editionId) && !Same(editionId, item.TargetPlatformId))
                throw new InvalidOperationException("本机分账配置与已确认的快手 ID 不一致，请先核对账号。");
        }
        if (publishSettings)
        {
            var incoming = source.Config;
            if (options.Selection != null)
            {
                incoming = (JsonObject)source.Config.DeepClone();
                foreach (var key in PortableFields)
                    if (!Include(key) && !(item.Kind == Change.Add && key is nameof(Config.KuaishouId) or nameof(Config.KuaishouNickname)))
                        incoming.Remove(key);
            }
            if (restorePersonal || syncPersonalMirror) personal = MergeConfig(personal, incoming);
            if (restoreEnterprise) enterprise = MergeConfig(enterprise, incoming);
        }
        else if (options.Selection == null || item.Destination == null)
        {
            foreach (var config in item.Explicit
                ? new[] { source.Edition == "personal" ? personal : enterprise }
                : new[] { personal, enterprise })
            {
                if (string.IsNullOrWhiteSpace(config.KuaishouId)) config.KuaishouId = CloudPlatformId(source) ?? "";
                if (string.IsNullOrWhiteSpace(config.KuaishouNickname))
                    config.KuaishouNickname = source.Config[nameof(Config.KuaishouNickname)]?.GetValue<string>() ?? source.Name;
            }
        }
        if (publishSettings)
        {
            string? pdfPath = null;
            if (Include("pdf") && source.CommitmentPdf is { } pdf && useCloudPDF.Contains(source.Id) &&
                files.TryGetValue(pdf.Sha256, out var available) && ReadPdfHash(available) == pdf.Sha256)
            {
                var work = directories.FirstOrDefault(d => !d.IsArchive && d.AccountId == source.Id);
                pdfPath = work?.KuaishouImportRoot is { } root
                    ? CopyCommitmentPdf(root, work.Nickname, work.KuaishouId, account.Id, available, pdf.Sha256)
                    : available;
            }
            string? RestoreOptional(Func<string> restore)
            {
                try { return restore(); }
                catch (Exception ex) when (options.Selection == null && OptionalFieldError(ex)) { return null; }
            }
            var templatePath = Include("template") && snapshot?.Template is { } docx ? RestoreOptional(() => RestoreAsset(docx, true)) : null;
            var sealPath = Include("seal") && snapshot?.Seal is { } seal ? RestoreOptional(() => RestoreAsset(seal, false)) : null;
            var imageRoot = Include("images") && snapshot?.ImageTemplate is { } images
                ? RestoreOptional(() => RestoreImageTemplate(images, ImageTemplateId(source.Edition == "personal" ? personal : enterprise, source.Edition)))
                : null;
            foreach (var config in item.Explicit && !syncPersonalMirror
                ? new[] { source.Edition == "personal" ? personal : enterprise }
                : new[] { personal, enterprise })
            {
                if (pdfPath is not null) config.CommitmentPdfPath = pdfPath;
                if (templatePath is not null) config.CommitmentTemplateDocxPath = templatePath;
                if (sealPath is not null) config.CommitmentSealPath = sealPath;
                if (imageRoot is not null) config.RestoredProjectImageRoot = imageRoot;
            }
        }
        if (item.Destination == null || Include("profile"))
        {
            account.KuaishouAccountEdition = source.Edition;
            account.KuaishouRemovedFromWorkspace = false;
        }
        foreach (var choice in directories.Where(choice => choice.AccountId == source.Id))
        {
            var current = choice.IsArchive ? ArchivePath(item.Destination, source.Edition) : WorkPath(item.Destination, source.Edition);
            if (!CloudDirectoryConflict.PathsMatch(current, choice.Local))
                throw new InvalidOperationException("本机目录已变更，请重新下载并确认。");
            if (choice.KeepLocal) continue;
            choice.PrepareSelectedDirectory();
            if (choice.IsArchive)
            {
                if (source.Edition == "enterprise") account.KuaishouEnterpriseArchiveRootDirectory = choice.Selected;
                else account.KuaishouPersonalArchiveRootDirectory = choice.Selected;
            }
            else if (source.Edition == "enterprise")
                account.KuaishouEnterpriseWorkRootDirectory = choice.Selected;
            else
                account.KuaishouPersonalWorkRootDirectory = choice.Selected;
        }
        if (publishSettings && Include("personal") && restorePersonal && !string.IsNullOrWhiteSpace(source.PersonalAccount)) account.KuaishouPersonalAccount = source.PersonalAccount;
        if (publishSettings && Include("enterprise") && restoreEnterprise && !string.IsNullOrWhiteSpace(source.EnterpriseAccount)) account.KuaishouEnterpriseAccount = source.EnterpriseAccount;
        KuaishouAccountAiOptions? ai = null;
        if (publishSettings && source.Ai is not null && (Include("ai") || Include("keys")))
        {
            var localAi = aiStore.Load(account.Id);
            var restored = RestoredAi(localAi, source.Ai, snapshot, options.RestoreAiKeys && Include("keys"), platformAi);
            ai = Include("ai") ? restored : localAi with
            {
                BackupTextKeys = restored.BackupTextKeys,
                BackupImageKeys = restored.BackupImageKeys
            };
        }
        return new PendingUpdate(source, account, personal, enterprise, ai);
    }

    private ChangePlan[] Plan(CloudAccount[] source, IReadOnlyDictionary<string, ResolvedChoice>? selections = null,
        bool includeMatched = true, bool cloud = false)
    {
        var local = ReadAccounts()
            .Select(account =>
            {
                var config = KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out _) ? ReadConfig(account) : new Config();
                return (Account: account, PlatformId: config.KuaishouId,
                    Name: ProfileName(config.KuaishouNickname, config.KuaishouId, account.Name));
            })
            .ToArray();
        var result = new List<ChangePlan>();
        var duplicatedPlatformIds = source.Where(entry => !string.IsNullOrWhiteSpace(CloudPlatformId(entry)))
            .GroupBy(ProfileIdentity)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        foreach (var entry in source)
        {
            var byId = local.FirstOrDefault(item => Same(item.Account.Id, entry.Id));
            var platformId = CloudPlatformId(entry);
            var byPlatform = string.IsNullOrWhiteSpace(platformId) ? [] :
                local.Where(item => Same(item.Account.KuaishouAccountEdition, entry.Edition) && Same(item.PlatformId, platformId)).ToArray();
            var name = CloudProfileName(entry);
            var byName = byPlatform.Where(item => Same(item.Name, name)).ToArray();
            var reasons = new List<string>();
            if (duplicatedPlatformIds.Contains(ProfileIdentity(entry)))
                reasons.Add(cloud ? "当前 XINGE 用户的备份内有多条配置使用同一快手 ID、版本和昵称" : "导入文件内有多条配置使用同一快手 ID、版本和昵称");
            if (byId.Account is null && byName.Length > 1) reasons.Add("本机有多个档案使用同一快手 ID、版本和昵称");
            if (byId.Account is { } match)
            {
                if (!string.IsNullOrWhiteSpace(match.KuaishouAccountEdition) && !Same(match.KuaishouAccountEdition, entry.Edition))
                    reasons.Add($"档案编号与本机「{match.Name}」相同，但个人版／企业版不同");
                if (!string.IsNullOrWhiteSpace(byId.PlatformId) && !string.IsNullOrWhiteSpace(platformId) && !Same(byId.PlatformId, platformId))
                    reasons.Add($"档案编号与本机「{match.Name}」相同，但快手 ID 不同（云端尾号 {IdTail(platformId)}，本机尾号 {IdTail(byId.PlatformId)}）");
                if (string.IsNullOrWhiteSpace(byId.PlatformId) != string.IsNullOrWhiteSpace(platformId))
                    reasons.Add($"档案编号与本机「{match.Name}」相同，但一方缺少快手 ID，无法确认是同一账号");
                if (reasons.Count > 0 && byPlatform.Length == 1 && !Same(byPlatform[0].Account.Id, match.Id))
                    reasons.Add($"档案编号匹配「{match.Name}」，快手身份匹配另一个档案「{byPlatform[0].Account.Name}」");
            }
            if (reasons.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(platformId)) reasons.Add("云端缺少快手 ID，无法确认身份");
                var conflict = new KuaishouRestoreConflict(entry.Id, $"{name}（{KuaishouAccountEdition.Label(entry.Edition)}）",
                    string.Join("；", reasons), !string.IsNullOrWhiteSpace(platformId) && byName.Length == 0,
                    byPlatform.Select(item => new KuaishouRestoreTarget(item.Account.Id, item.Name)).ToArray());
                result.Add(new ChangePlan(entry, Change.Skip, null, Conflict: conflict));
                continue;
            }
            var chosen = byId.Account ?? (byName.Length == 1 ? byName[0].Account : null);
            result.Add(chosen is null ? new ChangePlan(entry, Change.Add, null, local.Any(item => Same(item.Name, name))) :
                new ChangePlan(entry, Change.Update, chosen, TargetPlatformId: ReadConfig(chosen).KuaishouId));
        }

        var repeatedTargets = result.Where(item => item.Kind != Change.Skip)
            .GroupBy(item => item.Destination?.Id ?? item.Source.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < result.Count; index++)
        {
            var item = result[index];
            if (item.Kind == Change.Skip || !repeatedTargets.Contains(item.Destination?.Id ?? item.Source.Id)) continue;
            var exact = item.Destination is { } target && Same(target.KuaishouAccountEdition, item.Source.Edition) &&
                !string.IsNullOrWhiteSpace(item.TargetPlatformId) && Same(item.TargetPlatformId, CloudPlatformId(item.Source));
            result[index] = item with { Kind = Change.Skip, Destination = null, Conflict = new KuaishouRestoreConflict(
                item.Source.Id, $"{item.Source.Name}（{KuaishouAccountEdition.Label(item.Source.Edition)}）",
                "多条云端配置指向同一个本机档案", false,
                exact ? [new KuaishouRestoreTarget(item.Destination!.Id, item.Destination.Name)] : []) };
        }

        if (selections is null) return result.ToArray();
        for (var index = 0; index < result.Count; index++)
        {
            var item = result[index];
            if (!selections.TryGetValue(item.Source.Id, out var selected))
            {
                if (!includeMatched && item.Kind != Change.Skip)
                    result[index] = item with { Kind = Change.Skip, Destination = null };
                continue;
            }
            var conflict = item.Conflict;
            if (conflict is null)
                throw new InvalidOperationException($"「{item.Source.Name}」的冲突已变化，请重新下载并确认。");
            if (selected.Choice.Create && conflict.CanCreate && selected.NewId is { } id &&
                !local.Any(existing => Same(existing.Account.Id, id)))
            {
                result[index] = item with { Kind = Change.Add, NewId = id, Conflict = null, Explicit = true };
            }
            else if (!selected.Choice.Create && conflict.Targets.Any(target => Same(target.Id, selected.Choice.TargetId)))
            {
                var target = local.Single(existing => Same(existing.Account.Id, selected.Choice.TargetId));
                result[index] = item with { Kind = Change.Update, Destination = target.Account, Conflict = null,
                    Explicit = true, TargetPlatformId = target.PlatformId };
            }
            else throw new InvalidOperationException($"「{item.Source.Name}」的选择与当前账号身份不匹配，请重新下载并确认。");
        }
        var restoring = result.Where(item => item.Kind != Change.Skip).ToArray();
        if (restoring.GroupBy(item => item.Destination?.Id ?? item.NewId ?? item.Source.Id, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1) ||
            restoring.Where(item => !string.IsNullOrWhiteSpace(CloudPlatformId(item.Source)))
                .GroupBy(item => ProfileIdentity(item.Source)).Any(group => group.Count() > 1))
            throw new InvalidOperationException("同一快手 ID、版本和昵称，或同一本机档案，只能选择一条云端配置。");
        return result.ToArray();
    }

    private void ValidateRestoreDirectories(ChangePlan[] selected, IReadOnlyList<CloudDirectoryConflict> directories)
    {
        var owned = ReadAccounts().SelectMany(account => new[] { "personal", "enterprise" }
            .SelectMany(edition => new[] { WorkPath(account, edition), ArchivePath(account, edition) })
            .Where(Path.IsPathFullyQualified)
            .Select(path => (AccountId: account.Id, Path: path))).ToArray();
        var destinations = new List<(string AccountId, string Path)>();
        foreach (var item in selected)
        {
            var accountId = item.Destination?.Id ?? item.NewId ?? item.Source.Id;
            var choices = directories.Where(choice => Same(choice.AccountId, item.Source.Id)).ToArray();
            foreach (var choice in choices)
            {
                var local = choice.IsArchive ? ArchivePath(item.Destination, item.Source.Edition) : WorkPath(item.Destination, item.Source.Edition);
                if (!CloudDirectoryConflict.PathsMatch(local, choice.Local) ||
                    item.Explicit && Directory.Exists(local) != choice.LocalExists)
                    throw new InvalidOperationException("本机目录已变更，请重新下载并确认。");
                if (string.IsNullOrWhiteSpace(choice.Selected)) continue;
                if (item.Explicit && Path.IsPathFullyQualified(choice.Selected))
                    for (var directory = new DirectoryInfo(choice.Selected); directory is not null; directory = directory.Parent)
                        if (directory.LinkTarget is not null || directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            throw new InvalidOperationException($"「{item.Source.Name}」的目录包含链接，请重新选择。");
                if (choice.KeepLocal) continue;
                if (item.Explicit && item.Kind == Change.Add &&
                    (File.Exists(choice.Selected) || Directory.Exists(choice.Selected) &&
                     (choice.UsesSharedRoot || Directory.EnumerateFileSystemEntries(choice.Selected).Any())))
                    throw new InvalidOperationException($"「{item.Source.Name}」的新档案目录已被占用，请重新选择。");
                if ((item.Explicit || !CloudDirectoryConflict.PathsMatch(choice.Selected, local)) &&
                    owned.Concat(destinations).Any(entry => !Same(entry.AccountId, accountId) && Overlap(entry.Path, choice.Selected)))
                    throw new InvalidOperationException($"「{item.Source.Name}」的目录已分配给其他账号，请重新选择。");
                destinations.Add((accountId, choice.Selected));
            }
        }

        static bool Overlap(string a, string b)
        {
            static string DirectoryPrefix(string path)
            {
                var fullPath = Path.GetFullPath(path);
                return Path.EndsInDirectorySeparator(fullPath) ? fullPath : fullPath + Path.DirectorySeparatorChar;
            }
            var first = DirectoryPrefix(a);
            var second = DirectoryPrefix(b);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return first.StartsWith(second, comparison) || second.StartsWith(first, comparison);
        }
    }

    private IReadOnlyList<Account> ReadAccounts()
    {
        var accounts = new AccountStore(database, legacyPath: "");
        accounts.Load();
        return accounts.Accounts;
    }

    private string AuthStatePath(Account account, string edition)
    {
        KuaishouAccountEdition.TryGetPlatform(edition, out var platform);
        var personal = account.KuaishouPersonalConfigPath;
        var enterprise = account.KuaishouEnterpriseConfigPath;
        return Config.ReadAuthStatePath(new PublishJob
        {
            AccountId = account.Id,
            Platform = platform,
            ConfigPath = File.Exists(personal) ? personal : File.Exists(enterprise) ? enterprise :
                string.IsNullOrWhiteSpace(personal) ? enterprise : personal
        }, _settings);
    }

    private Config ReadConfig(Account account)
    {
        KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out var platform);
        if (platform is not (PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue))
            platform = PublishPlatform.KuaishouPersonalRevenue;
        return Config.ReadPortableConfigSource(new PublishJob
        {
            AccountId = account.Id, Platform = platform,
            ConfigPath = platform == PublishPlatform.KuaishouEnterpriseRevenue
                ? account.KuaishouEnterpriseConfigPath : account.KuaishouPersonalConfigPath
        }, _settings);
    }

    private static JsonObject ConfigFields(Config config)
    {
        var snapshot = JsonSerializer.SerializeToNode(config)!.AsObject();
        var result = new JsonObject();
        foreach (var name in PortableFields)
            result[name] = snapshot[name]?.DeepClone();
        return result;
    }

    private static Config MergeConfig(Config local, JsonObject incoming)
    {
        var snapshot = JsonSerializer.SerializeToNode(local)!.AsObject();
        foreach (var name in PortableFields)
            if (incoming.TryGetPropertyValue(name, out var value) && ProvidedConfigField(name, value))
                snapshot[name] = value!.DeepClone();
        var result = snapshot.Deserialize<Config>() ?? throw new JsonException("快手发布配置无效。");
        result.LegacyImportCompleted = true;
        return result;
    }

    private static KuaishouAccountAiOptions PortableAi(KuaishouAccountAiOptions config)
    {
        var text = (config.TextPresets ?? []).Where(preset => preset is not null && SafeEndpoint(preset.Endpoint)).ToArray();
        var image = (config.ImagePresets ?? []).Where(preset => preset is not null && SafeEndpoint(preset.Endpoint)).ToArray();
        return config with
        {
            TextPresets = text,
            ImagePresets = image,
            TextPresetId = text.Any(preset => preset.Id == config.TextPresetId) ? config.TextPresetId : "",
            ImagePresetId = image.Any(preset => preset.Id == config.ImagePresetId) ? config.ImagePresetId : "",
            TextKeys = new(StringComparer.Ordinal),
            ImageKeys = new(StringComparer.Ordinal),
            BackupTextKeys = null, BackupImageKeys = null
        };
    }

    private static KuaishouAccountAiOptions CaptureAi(KuaishouAccountAiOptions config, PlatformAiKeyConfiguration? platform,
        TikTokPublisher.Core.Models.ClientSettings? defaults)
    {
        var portable = CaptureShared(config);
        var text = platform?.FindText(config.TextPresetId);
        var image = platform?.FindDoubaoImage(config.ImagePresetId);
        if (text is null && defaults is not null && portable.TextPresetId.Length == 0 && SafeEndpoint(defaults.AiTextEndpoint))
            text = new("default-text", "默认文本模型", defaults.AiTextEndpoint, defaults.AiTextModel, defaults.AiTextTimeoutSeconds);
        if (image is null && defaults is not null && portable.ImagePresetId.Length == 0 && SafeEndpoint(defaults.ImageModelEndpoint))
            image = new("default-image", "默认图片模型", defaults.ImageModelEndpoint, defaults.ImageModelId,
                Size: defaults.DoubaoImageRatio, Quality: defaults.DoubaoImageResolution);
        if (text is not null && SafeEndpoint(text.Endpoint))
        {
            var preset = KuaishouAccountAiSettings.PlatformText(text) with { Id = "cloud-" + text.Id };
            portable = portable with { TextPresetId = preset.Id, TextPresets = [.. portable.TextPresets.Where(p => p.Id != preset.Id), preset] };
        }
        if (image is not null && SafeEndpoint(image.Endpoint))
        {
            var preset = KuaishouAccountAiSettings.PlatformImage(image) with { Id = "cloud-" + image.Id };
            portable = portable with { ImagePresetId = preset.Id, ImagePresets = [.. portable.ImagePresets.Where(p => p.Id != preset.Id), preset] };
        }
        return portable with
        {
            TextKeys = CaptureKeys(config.TextKeys, config.BackupTextKeys, portable.TextPresets.Select(p => p.Endpoint),
                portable.TextPresets.FirstOrDefault(p => p.Id == portable.TextPresetId)?.Endpoint, platform, text),
            ImageKeys = CaptureKeys(config.ImageKeys, config.BackupImageKeys, portable.ImagePresets.Select(p => p.Endpoint),
                portable.ImagePresets.FirstOrDefault(p => p.Id == portable.ImagePresetId)?.Endpoint, platform, image),
        };
    }

    private static KuaishouAccountAiOptions CaptureShared(KuaishouAccountAiOptions config)
    {
        if (!SharedAiPresetStore.IsShared(config.TextPresetId) && !SharedAiPresetStore.IsShared(config.ImagePresetId))
            return PortableAi(config);
        var shared = SharedAiPresetStore.List();
        var text = shared.FirstOrDefault(preset => preset.Kind == SharedAiPresetKind.Text && preset.Id == config.TextPresetId);
        var image = shared.FirstOrDefault(preset => preset.Kind == SharedAiPresetKind.Image && preset.Id == config.ImagePresetId);
        return PortableAi(config with
        {
            TextPresets = text is null ? config.TextPresets :
                [.. config.TextPresets.Where(preset => preset.Id != text.Id), SharedText(text)],
            ImagePresets = image is null ? config.ImagePresets :
                [.. config.ImagePresets.Where(preset => preset.Id != image.Id), SharedImage(image)]
        });
    }

    private static KuaishouAccountAiOptions RestoreAi(KuaishouAccountAiOptions config)
    {
        var portable = PortableAi(config);
        if (!portable.TextPresets.Any(preset => SharedAiPresetStore.IsShared(preset.Id)) &&
            !portable.ImagePresets.Any(preset => SharedAiPresetStore.IsShared(preset.Id)))
            return portable;
        var shared = SharedAiPresetStore.List();
        var text = portable.TextPresets.Select(preset => SharedAiPresetStore.IsShared(preset.Id) &&
            !shared.Any(local => local.Kind == SharedAiPresetKind.Text && SharedText(local) == preset)
                ? preset with { Id = "cloud-" + preset.Id } : preset).ToArray();
        var image = portable.ImagePresets.Select(preset => SharedAiPresetStore.IsShared(preset.Id) &&
            !shared.Any(local => local.Kind == SharedAiPresetKind.Image && SharedImage(local) == preset)
                ? preset with { Id = "cloud-" + preset.Id } : preset).ToArray();
        return portable with
        {
            TextPresetId = ImportedPresetId(portable.TextPresetId, text.Select(preset => preset.Id)),
            ImagePresetId = ImportedPresetId(portable.ImagePresetId, image.Select(preset => preset.Id)),
            TextPresets = text,
            ImagePresets = image
        };
    }

    private static string ImportedPresetId(string id, IEnumerable<string> localIds) =>
        SharedAiPresetStore.IsShared(id) && !localIds.Contains(id) ? "cloud-" + id : id;

    private static KuaishouTextPreset SharedText(SharedAiPreset preset) =>
        new(preset.Id, preset.Name, preset.Endpoint, preset.Model, preset.Timeout);

    private static KuaishouImagePreset SharedImage(SharedAiPreset preset) =>
        new(preset.Id, preset.Name, preset.Endpoint, preset.Model, "doubao", preset.Ratio, "2K");

    private static bool SafeEndpoint(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static bool ValidAccountId(string? id) =>
        id is { Length: >= 1 and <= 128 } && id.All(charOrMark => char.IsAsciiLetterOrDigit(charOrMark) || charOrMark is '-' or '_');

    private static bool Same(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
    private static string? CloudPlatformId(CloudAccount entry) => entry.Config[nameof(Config.KuaishouId)]?.GetValue<string>();
    private static string IdTail(string id) => id.Trim() is { Length: > 4 } trimmed ? trimmed[^4..] : id.Trim();
    private static (string Edition, string? Id) PlatformIdentity(CloudAccount entry) =>
        (entry.Edition, CloudPlatformId(entry)?.Trim().ToUpperInvariant());
    private static ((string Edition, string? Id) Platform, string Name) ProfileIdentity(CloudAccount entry) =>
        (PlatformIdentity(entry), CloudProfileName(entry).ToUpperInvariant());
    private static string CloudProfileName(CloudAccount entry) =>
        ProfileName(entry.Config[nameof(Config.KuaishouNickname)]?.GetValue<string>(), CloudPlatformId(entry), entry.Name);
    private static string ProfileName(string? nickname, string? uid, string fallback) =>
        KuaishouOperatorIdentity.UsableName(nickname, uid) ? nickname!.Trim() : fallback.Trim();
    private static (string, string?, Change, string?, string?, string?) MatchIdentity(ChangePlan item) =>
        (item.Source.Id, item.Destination?.Id ?? item.NewId, item.Kind,
            item.Destination?.KuaishouAccountEdition, item.TargetPlatformId, item.Conflict?.Reason);

    private enum Change { Add, Update, Skip }
    private sealed record Package(int Version, CloudAccount[] Accounts)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public byte[]? WrappedKey { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public KuaishouCloudLoginState.ProtectedBackup? LoginStates { get; init; }
    }
    private static byte[] HeaderHash(Package package) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(package with { LoginStates = null }, WireJson));
    private sealed record PdfReference(string Sha256, string FileName);
    private sealed record CloudAccount(string Id, string Name, string Edition, string PersonalAccount, string EnterpriseAccount,
        JsonObject Config, KuaishouAccountAiOptions? Ai, bool DedupEnabled, VideoDedupTemplateEntry? Dedup, PdfReference? CommitmentPdf,
        string? WorkDirectory, string? ArchiveDirectory);
    private sealed record ResolvedChoice(KuaishouRestoreChoice Choice, string? NewId);
    private sealed record ChangePlan(CloudAccount Source, Change Kind, Account? Destination, bool DuplicateName = false,
        KuaishouRestoreConflict? Conflict = null, string? NewId = null, bool Explicit = false, string? TargetPlatformId = null);
    private sealed record PendingUpdate(CloudAccount Source, Account Account, Config Personal, Config Enterprise, KuaishouAccountAiOptions? Ai);
}
