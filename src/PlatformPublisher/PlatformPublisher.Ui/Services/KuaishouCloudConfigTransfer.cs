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
    IClientSettingsRepository? workspaceSettings = null) : IKuaishouCloudConfigSection, IWorkspaceAccountTransfer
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
        nameof(Config.ProductionOrganization), nameof(Config.AudienceGender),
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

    public KuaishouCloudConfigExport? ExportSelected(IReadOnlySet<string>? selection) => ExportCore(selection, null, true);

    private KuaishouCloudConfigExport? ExportCore(IReadOnlySet<string>? selection,
        List<LocalEntry>? local, bool secrets)
    {
        var roster = ReadAccounts();
        var accounts = roster
            .Where(account => selection == null || selection.Contains(account.Id))
            .Where(account => !account.KuaishouRemovedFromWorkspace && KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out _))
            .ToArray();
        if (accounts.Length == 0)
            return null;
        var catalog = templates.Load();
        var rows = new List<CloudUploadRow>();
        var entries = new List<CloudAccount>();
        var logins = new List<KuaishouCloudLoginState.Snapshot>();
        var privateData = new List<KuaishouCloudLoginState.Snapshot>();
        var platformAi = PlatformAiDefaults.Load(PlatformAiTarget.Kuaishou);
        var defaults = workspaceSettings?.Load();
        var download = downloadSettings is null ? null : KuaishouDownloadBackup.Capture(downloadSettings.Load());
        var warnings = new List<string>();
        var pdfs = new Dictionary<string, KuaishouCloudConfigPdf>(StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            var checkingPdf = false;
            try
            {
                if (!ValidAccountId(account.Id))
                    throw new InvalidOperationException("快手账号档案标识无效，请检查账号配置。");
                var config = ReadConfig(account);
                var edition = account.KuaishouAccountEdition.Trim().ToLowerInvariant();
                var state = secrets ? KuaishouCloudLoginState.Read(AuthStatePath(account, edition)) : null;
                KuaishouAccountEdition.TryGetPlatform(edition, out var platform);
                var saved = credentials.Load(account.Id, platform);
                if (string.IsNullOrWhiteSpace(saved.LoginPhone))
                    saved = credentials.Load(account.Id, KuaishouAccountEdition.Other(platform));
                var hasCredentials = secrets && !string.IsNullOrWhiteSpace(saved.LoginPhone) && !string.IsNullOrEmpty(saved.LoginPassword)
                    && (string.IsNullOrWhiteSpace(config.LoginPhone) ||
                        KuaishouPasswordLogin.NormalizePhone(config.LoginPhone) == KuaishouPasswordLogin.NormalizePhone(saved.LoginPhone));
                PdfReference? commitment = null;
                if (!string.IsNullOrWhiteSpace(config.CommitmentPdfPath))
                {
                    var path = config.CommitmentPdfPath;
                    checkingPdf = true;
                    var file = new FileInfo(path);
                    if (file.Length > KuaishouCloudConfigPdf.MaxBytes)
                        throw new InvalidDataException($"固定承诺函 PDF 为 {file.Length / 1048576d:F2} MB，超过 8 MB 限制");
                    var sha = ReadPdfHash(path) ?? throw new InvalidDataException("固定承诺函 PDF 格式无效或无法读取");
                    commitment = new PdfReference(sha, Path.GetFileName(path));
                    checkingPdf = false;
                }
                var ai = CaptureAi(aiStore.Load(account.Id), platformAi, defaults);
                var template = commitment is null ? ReadAsset(config.CommitmentTemplateDocxPath, true) : null;
                var seal = template is null ? null : ReadAsset(config.CommitmentSealPath, false);
                var accountSecrets = new KuaishouCloudLoginState.Snapshot(account.Id, edition, config.KuaishouId,
                    state ?? [], hasCredentials ? saved.LoginPhone : null, hasCredentials ? saved.LoginPassword : null)
                {
                    TextKeys = ai.TextKeys, ImageKeys = ai.ImageKeys, Template = template, Seal = seal,
                    Download = privateData.Count == 0 ? download : null,
                    ImageTemplate = ReadImageTemplate(config, edition, defaults?.TiktokProjectImageTemplateRoot),
                };
                if (local == null && JsonSerializer.SerializeToUtf8Bytes(accountSecrets, WireJson).Length > (4 << 20) - 2)
                    throw new InvalidDataException("单个账号加密资料超过 4 MB，请缩小模板或印章");
                if (local != null)
                    local.Add(new LocalEntry(accountSecrets with
                    {
                        // A local package can be imported one account at a time.
                        Download = secrets ? download : null, TextKeys = secrets ? ai.TextKeys : null, ImageKeys = secrets ? ai.ImageKeys : null
                    }, commitment == null ? null : File.ReadAllBytes(config.CommitmentPdfPath)));
                var missing = new List<string>();
                if (state is null && !hasCredentials) missing.Add("登录信息");
                if (commitment is null && template is null) missing.Add("承诺函");
                if (ai.TextKeys.Count == 0 || ai.ImageKeys.Count == 0) missing.Add("AI 密钥");
                var key = VideoDedupTemplateAccount.ForKuaishou(account.Id);
                entries.Add(new CloudAccount(
                    account.Id, account.Name, edition,
                    account.KuaishouPersonalAccount, account.KuaishouEnterpriseAccount,
                    ConfigFields(config),
                    aiStore.HasSettings(account.Id) || platformAi is not null || defaults is not null ? PortableAi(ai) : null,
                    _settings.TryLoad<bool>(account.Id, KuaishouVideoDedup.EnabledKey, out var enabled) && enabled,
                    catalog.SelectedTemplateId(key) is null ? null : catalog.DefaultFor(key), commitment,
                    KuaishouAccountDirectories.WorkRoot(account, platform),
                    KuaishouAccountDirectories.ArchiveSetting(account, platform, config.ArchiveRootDirectory)));
                if (state is not null || hasCredentials)
                    logins.Add(new(account.Id, edition, config.KuaishouId, state ?? [],
                        hasCredentials ? saved.LoginPhone : null, hasCredentials ? saved.LoginPassword : null));
                privateData.Add(accountSecrets);
                if (missing.Count > 0) warnings.Add($"{account.Name} 缺少{string.Join("、", missing)}");
                if (commitment != null)
                    pdfs.TryAdd(commitment.Sha256, new(commitment.Sha256, commitment.FileName, config.CommitmentPdfPath));
                var display = string.IsNullOrWhiteSpace(config.KuaishouNickname) ? account.Name : config.KuaishouNickname.Trim();
                rows.Add(new(account.Id, display, edition, commitment?.Sha256,
                    (commitment != null ? "固定 PDF" : template != null ? "承诺函模板" : "无承诺函") +
                    (state == null ? " · 无本地登录态" : " · 含登录态") +
                    (hasCredentials ? " · 含登录密码" : "") +
                    (missing.Contains("AI 密钥") ? " · 缺少 AI 密钥" : "")));
            }
            catch (Exception ex) when (local == null && ex is IOException or UnauthorizedAccessException or
                InvalidDataException or InvalidOperationException or JsonException or CryptographicException or ArgumentException or NotSupportedException)
            {
                var reason = ex switch
                {
                    FileNotFoundException or DirectoryNotFoundException => checkingPdf ? "固定承诺函 PDF 不存在" : "配置附件不存在",
                    UnauthorizedAccessException => "没有读取文件的权限",
                    InvalidDataException => ex.Message,
                    CryptographicException => "账号凭据解密失败",
                    InvalidOperationException when ex.Message.Contains("解密") => "账号凭据解密失败",
                    JsonException or InvalidOperationException { InnerException: JsonException } => "账号配置格式损坏",
                    _ => "无法读取账号配置或附件，请检查发布配置"
                };
                rows.Add(new(account.Id, account.Name, account.KuaishouAccountEdition, null, "", reason, checkingPdf));
            }
        }
        if (local == null && rows.Any(r => r.Problem != null))
            warnings.Add($"自动跳过 {rows.Count(r => r.Problem != null)} 个异常账号。");
        var reserved = roster.Select(a => a.Id).Except(entries.Select(a => a.Id), StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var package = new Package(Version, entries.ToArray());
        return new KuaishouCloudConfigExport(JsonSerializer.SerializeToUtf8Bytes(package, WireJson), entries.Count)
        {
            Rows = rows,
            MergeBackup = (previous, previousKey, excluded, key, envelope) =>
                MergeUpload(entries, privateData, previous, previousKey, reserved.Union(excluded).ToHashSet(StringComparer.OrdinalIgnoreCase), key, envelope),
            PDFs = pdfs.Values.ToArray(),
            PersonalCount = entries.Count(item => item.Edition == "personal"),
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
        Dictionary<string, KuaishouCloudLoginState.Snapshot>? localAssets)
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
                entry.Edition is not ("personal" or "enterprise") || entry.Config is null)
                throw new JsonException("快手配置包包含无效或重复的账号。");
            _ = MergeConfig(new Config(), entry.Config);
            if (entry.CommitmentPdf is { } pdf && !ValidPdfHash(pdf.Sha256))
                throw new JsonException("承诺函 PDF 校验值无效。");
            if (entry.Ai is not null) _ = PortableAi(entry.Ai);
        }
        var backup = package.LoginStates;
        if (backup is not null)
            KuaishouCloudLoginState.Validate(backup, package.Accounts.Length);
        var plan = Plan(package.Accounts);
        var options = new KuaishouRestoreOptions
        {
            Sessions = (backup?.SessionCount ?? backup?.Count ?? 0) > 0,
            Credentials = backup?.CredentialCount > 0,
        };
        Dictionary<string, KuaishouCloudLoginState.Snapshot>? unlocked = localAssets;
        var download = localAssets?.Values.FirstOrDefault()?.Download;
        options.HasDownload = options.RestoreDownload = download is not null && downloadSettings is not null;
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
                options.HasDownload = options.RestoreDownload = download is not null && downloadSettings is not null;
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
            var name = source.Config[nameof(Config.KuaishouNickname)]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(name)) name = source.Name.Trim();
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
                var cache = Path.Combine(Path.GetDirectoryName(database.Path)!, "cloud-commitment-pdfs", hash + ".pdf");
                var local = localPDFs.Values.FirstOrDefault(item => item.Hash == hash).Path;
                if (local is null && ReadPdfHash(cache) == hash) local = cache;
                if (local is null)
                {
                    var bytes = await downloadPdf(hash, cancellation).ConfigureAwait(false);
                    if (bytes.Length > KuaishouCloudConfigPdf.MaxBytes || !bytes.AsSpan().StartsWith("%PDF-"u8) ||
                        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != hash)
                        throw new InvalidDataException("承诺函 PDF 下载校验失败。");
                    Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                    var temp = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(temp, bytes, cancellation).ConfigureAwait(false);
                        File.Move(temp, cache, overwrite: true);
                    }
                    finally { File.Delete(temp); }
                    local = cache;
                    downloaded++;
                }
                files[hash] = local;
            }
        }
        await PreparePDFs(fallback, ct).ConfigureAwait(false);
        string[] SelectedAccounts() => [.. fallback.Select(item => item.Source.Id), .. choices.Where(item => item.UseCloud).Select(item => item.AccountId)];
        var preview = new List<string> { $"快手配置新增 {plan.Count(item => item.Kind == Change.Add)} 个，更新 {plan.Count(item => item.Kind == Change.Update)} 个。" };
        foreach (var item in plan)
        {
            var edition = KuaishouAccountEdition.Label(item.Source.Edition);
            var result = item.Kind switch
            {
                Change.Add when item.DuplicateName => "同名账号会另建独立档案",
                Change.Add => "新增",
                Change.Update => $"更新本机账号「{item.Destination!.Name}」",
                _ => "身份冲突，跳过"
            };
            preview.Add($"{item.Source.Name}（{edition}） · {result}");
        }
        preview.Add("选择根目录后将按快手昵称创建工作目录和归档目录。");
        preview.Add(backup is null
            ? "云端备份没有快手登录状态，继续沿用本机登录。"
            : $"云端有 {backup.SessionCount ?? backup.Count} 份快手登录状态、{backup.CredentialCount} 份登录账号及密码。" +
                (package.Version == Version ? "旧版加密登录信息需要原备份口令。" : ""));
        preview.Add($"承诺函 PDF 保留本机 {localPDFs.Count(item => item.Value.Hash is not null)} 个账号，云端补齐 {fallback.Length} 个账号，需要选择 {eligible.Length - fallback.Length - localPDFs.Count(item => item.Value.Hash is not null)} 个账号。");
        var matchingLocal = eligible.Where(item => item.Source.CommitmentPdf is { } pdf &&
                localPDFs[item.Source.Id].Hash == pdf.Sha256)
            .Select(item => item.Source.CommitmentPdf!.Sha256).ToHashSet(StringComparer.Ordinal);
        string TransferSummary() => $"承诺函 PDF 下载 {downloaded} 份，复用 {matchingLocal.Union(files.Keys).Count() - downloaded} 份。";
        if (files.Count > 0 || matchingLocal.Count > 0)
            preview.Add(TransferSummary());
        foreach (var item in plan.Where(item => item.Kind != Change.Skip && item.Source.CommitmentPdf is null))
            if (localPDFs[item.Source.Id].Hash is null)
                preview.Add($"「{item.Source.Name}」的云配置没有承诺函 PDF，需要时请在本机选择。");
        return new KuaishouCloudConfigRestore(string.Join(Environment.NewLine, preview), () =>
        {
            if (!options.PublishSettings && !options.HasLoginSelection && !options.RestoreDownload && directories.All(choice => choice.KeepLocal))
                return "已跳过快手配置恢复。";
            if (package.Version == 2 && unlocked is null) throw new InvalidOperationException("请先使用软件账号解密快手配置。");
            if (backup is not null && options.HasLoginSelection && unlocked is null)
                throw new InvalidOperationException("请先输入快手登录状态的备份口令。");
            var result = Apply(package.Accounts, plan, files, directories, SelectedAccounts(), unlocked, options.ReplaceLocalSessions, options)
                + (options.PublishSettings ? " " + TransferSummary() : "");
            if (options.RestoreDownload && download is not null && downloadSettings is not null)
            {
                try { downloadSettings.Update(settings => download.Apply(settings, options.DownloadDeviceId)); }
                catch (Exception) { result += " 下载链路保存失败，请在系统设置中检查。"; }
            }
            return result;
        })
        {
            Options = options,
            WrappedKey = package.WrappedKey,
            UnlockForAccount = package.Version == 2 ? UnlockForAccount : null,
            UnlockLoginStates = backup is not null && package.Version == Version ? UnlockLoginStates : null,
            CheckRestored = token => CheckRestoredAsync(eligible, options, unlocked, token, verifyOnline: localAssets is null),
            Directories = directories,
            Commitments = choices,
            PrepareSelectedPDFs = token => PreparePDFs(eligible.Where(item => choices.Any(choice => choice.UseCloud && choice.AccountId == item.Source.Id)), token)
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

    private string Apply(CloudAccount[] source, ChangePlan[] reviewed, IReadOnlyDictionary<string, string> files,
        IReadOnlyList<CloudDirectoryConflict> directories, IReadOnlyCollection<string> useCloudPDF,
        IReadOnlyDictionary<string, KuaishouCloudLoginState.Snapshot>? logins, bool replaceLocalLogins,
        KuaishouRestoreOptions options)
    {
        database.WriteGate.Wait();
        var stagedLogins = new Dictionary<string, (PublishPlatform Platform, string Path)>(StringComparer.OrdinalIgnoreCase);
        var committed = false;
        try
        {
            var current = Plan(source);
            if (!current.Select(MatchIdentity).SequenceEqual(reviewed.Select(MatchIdentity)))
                throw new InvalidOperationException("本机快手账号已变更，请重新下载并确认。");
            var selected = current.Where(item => item.Kind != Change.Skip &&
                (options.PublishSettings || directories.Any(choice => choice.AccountId == item.Source.Id && !choice.KeepLocal) ||
                 logins is not null && logins.TryGetValue(item.Source.Id, out var snapshot) &&
                 (options.Sessions && snapshot.State.Length > 0 || options.Credentials && snapshot.Phone is not null))).ToArray();
            if (selected.Length == 0)
                return $"快手配置已检查，跳过 {current.Length} 个身份冲突或未选中恢复内容的账号。";
            // Read local settings before starting the write transaction so existing per-machine fields and keys survive.
            if (options.PublishSettings && files.Any(file => ReadPdfHash(file.Value) != file.Key))
                throw new InvalidOperationException("本机承诺函 PDF 已变更，请重新下载配置。");
            var updates = selected.Select(item => PrepareUpdate(item, files, directories, useCloudPDF, options,
                logins?.GetValueOrDefault(item.Source.Id))).ToArray();
            var keptLogins = 0;
            var expiredLogins = 0;
            var restoredCredentials = new List<(string Id, PublishPlatform Platform, KuaishouCredentials Value)>();
            foreach (var item in updates)
            {
                if (logins is null || !logins.TryGetValue(item.Source.Id, out var state))
                    continue;
                if (options.Credentials && state.Phone is { } phone && state.Password is { } password)
                {
                    foreach (var version in new[] { PublishPlatform.KuaishouPersonalRevenue, PublishPlatform.KuaishouEnterpriseRevenue })
                    {
                        var local = credentials.Load(item.Account.Id, version);
                        restoredCredentials.Add((item.Account.Id, version, local with { LoginPhone = phone, LoginPassword = password }));
                    }
                    // Load the phone from the protected credential store on this machine.
                    item.Personal.LoginPhone = item.Enterprise.LoginPhone = "";
                }
                if (!options.Sessions || state.State.Length == 0)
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

            using var connection = database.Open();
            using var transaction = connection.BeginTransaction();
            foreach (var saved in restoredCredentials)
                credentials.SaveInTransaction(transaction, saved.Id, saved.Platform, saved.Value);
            var bindings = new Dictionary<string, VideoDedupTemplateEntry?>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in updates)
            {
                var accountId = item.Account.Id;
                AccountStore.SaveInTransaction(transaction, item.Account);
                Config.SaveSyncedConfig(transaction, accountId, item.Personal, item.Enterprise);
                if (item.Ai is not null)
                    aiStore.SaveInTransaction(transaction, accountId, item.Ai);
                if (options.PublishSettings)
                {
                    AccountJsonSettingStore.SaveInTransaction(transaction, accountId, KuaishouVideoDedup.EnabledKey, item.Source.DedupEnabled);
                    bindings[accountId] = item.Source.Dedup;
                }
                if (stagedLogins.TryGetValue(accountId, out var login))
                    Config.SaveRestoredAuthStatePath(transaction, accountId, login.Platform, login.Path);
            }
            void Commit()
            {
                transaction.Commit();
                committed = true;
            }
            if (options.PublishSettings) templates.ImportKuaishouCloudSelections(bindings, Commit);
            else Commit();
            var summary = $"快手配置已恢复，新增 {selected.Count(item => item.Kind == Change.Add)} 个，"
                + $"更新 {selected.Count(item => item.Kind == Change.Update)} 个，跳过 {current.Length - updates.Length} 个。";
            if (options.Credentials) summary += $" 登录账号及密码恢复 {restoredCredentials.Count / 2} 份。";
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
    }

    private PendingUpdate PrepareUpdate(ChangePlan item, IReadOnlyDictionary<string, string> files,
        IReadOnlyList<CloudDirectoryConflict> directories, IReadOnlyCollection<string> useCloudPDF,
        KuaishouRestoreOptions options, KuaishouCloudLoginState.Snapshot? snapshot)
    {
        var publishSettings = options.PublishSettings;
        var source = item.Source;
        var account = item.Destination ?? new Account
        {
            Id = source.Id, Name = source.Name, ProfileDir = ChannelsPublisher.Core.Services.AppPaths.ProfileDirFor(source.Id)
        };
        var existing = item.Destination is not null ? ReadConfig(account) : new Config();
        var personal = Config.ReadEditionSettings(_settings, account.Id, PublishPlatform.KuaishouPersonalRevenue) ?? existing;
        var enterprise = Config.ReadEditionSettings(_settings, account.Id, PublishPlatform.KuaishouEnterpriseRevenue) ?? existing;
        if (publishSettings)
        {
            personal = MergeConfig(personal, source.Config);
            enterprise = MergeConfig(enterprise, source.Config);
        }
        else
        {
            foreach (var config in new[] { personal, enterprise })
            {
                if (string.IsNullOrWhiteSpace(config.KuaishouId)) config.KuaishouId = CloudPlatformId(source) ?? "";
                if (string.IsNullOrWhiteSpace(config.KuaishouNickname))
                    config.KuaishouNickname = source.Config[nameof(Config.KuaishouNickname)]?.GetValue<string>() ?? source.Name;
            }
        }
        if (publishSettings && source.CommitmentPdf is { } pdf && useCloudPDF.Contains(source.Id))
        {
            personal.CommitmentPdfPath = enterprise.CommitmentPdfPath = files[pdf.Sha256];
        }
        if (publishSettings && snapshot?.Template is { } docx)
        {
            personal.CommitmentTemplateDocxPath = enterprise.CommitmentTemplateDocxPath = RestoreAsset(docx, true);
            personal.CommitmentSealPath = enterprise.CommitmentSealPath =
                snapshot.Seal is null ? "" : RestoreAsset(snapshot.Seal, false);
        }
        if (publishSettings && snapshot?.ImageTemplate is { } images)
            personal.RestoredProjectImageRoot = enterprise.RestoredProjectImageRoot =
                RestoreImageTemplate(images, ImageTemplateId(personal, source.Edition));
        account.KuaishouAccountEdition = source.Edition;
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
        account.KuaishouRemovedFromWorkspace = false;
        if (publishSettings && !string.IsNullOrWhiteSpace(source.PersonalAccount)) account.KuaishouPersonalAccount = source.PersonalAccount;
        if (publishSettings && !string.IsNullOrWhiteSpace(source.EnterpriseAccount)) account.KuaishouEnterpriseAccount = source.EnterpriseAccount;
        KuaishouAccountAiOptions? ai = null;
        if (publishSettings && source.Ai is not null)
        {
            var localAi = aiStore.Load(account.Id);
            var restored = RestoreAi(source.Ai);
            ai = restored with
            {
                TextKeys = MergeKeys(localAi.TextKeys, options.RestoreAiKeys ? snapshot?.TextKeys : null,
                    restored.TextPresets.Select(p => p.Endpoint)),
                ImageKeys = MergeKeys(localAi.ImageKeys, options.RestoreAiKeys ? snapshot?.ImageKeys : null,
                    restored.ImagePresets.Select(p => p.Endpoint))
            };
        }
        return new PendingUpdate(source, account, personal, enterprise, ai);
    }

    private ChangePlan[] Plan(CloudAccount[] source)
    {
        var local = ReadAccounts()
            .Select(account => (Account: account, PlatformId: KuaishouAccountEdition.TryGetPlatform(account.KuaishouAccountEdition, out _) ? ReadConfig(account).KuaishouId : ""))
            .ToArray();
        var result = new List<ChangePlan>();
        var duplicatedPlatformIds = source
            .Where(entry => !string.IsNullOrWhiteSpace(CloudPlatformId(entry)))
            .GroupBy(PlatformIdentity)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        foreach (var entry in source)
        {
            var byId = local.FirstOrDefault(item => Same(item.Account.Id, entry.Id));
            var platformId = CloudPlatformId(entry);
            var byPlatform = string.IsNullOrWhiteSpace(platformId) ? [] :
                local.Where(item => Same(item.Account.KuaishouAccountEdition, entry.Edition) && Same(item.PlatformId, platformId)).ToArray();
            if (duplicatedPlatformIds.Contains(PlatformIdentity(entry)) || byPlatform.Length > 1 || byId.Account is not null &&
                ((!string.IsNullOrWhiteSpace(byId.Account.KuaishouAccountEdition) && !Same(byId.Account.KuaishouAccountEdition, entry.Edition)) ||
                 (!string.IsNullOrWhiteSpace(byId.PlatformId) && !string.IsNullOrWhiteSpace(platformId) && !Same(byId.PlatformId, platformId)) ||
                 (byPlatform.Length == 1 && !Same(byPlatform[0].Account.Id, byId.Account.Id))))
            {
                result.Add(new ChangePlan(entry, Change.Skip, null));
                continue;
            }
            var chosen = byId.Account ?? (byPlatform.Length == 1 ? byPlatform[0].Account : null);
            result.Add(chosen is null ? new ChangePlan(entry, Change.Add, null, local.Any(item => Same(item.Account.Name, entry.Name))) :
                new ChangePlan(entry, Change.Update, chosen));
        }
        var duplicates = result.Where(item => item.Kind != Change.Skip)
            .GroupBy(item => item.Destination?.Id ?? item.Source.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return result.Select(item => duplicates.Contains(item.Destination?.Id ?? item.Source.Id)
            ? item with { Kind = Change.Skip, Destination = null } : item).ToArray();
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
            if (incoming.TryGetPropertyValue(name, out var value) && value is not null &&
                (name != nameof(Config.KuaishouId) || !string.IsNullOrWhiteSpace(value.GetValue<string>())))
                snapshot[name] = value.DeepClone();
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
            ImageKeys = new(StringComparer.Ordinal)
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
            TextKeys = CaptureKeys(config.TextKeys, portable.TextPresets.Select(p => p.Endpoint), platform, text),
            ImageKeys = CaptureKeys(config.ImageKeys, portable.ImagePresets.Select(p => p.Endpoint), platform, image),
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
    private static (string Edition, string? Id) PlatformIdentity(CloudAccount entry) =>
        (entry.Edition, CloudPlatformId(entry)?.Trim().ToUpperInvariant());
    private static (string, string?, Change, bool) MatchIdentity(ChangePlan item) =>
        (item.Source.Id, item.Destination?.Id, item.Kind, item.DuplicateName);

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
    private sealed record ChangePlan(CloudAccount Source, Change Kind, Account? Destination, bool DuplicateName = false);
    private sealed record PendingUpdate(CloudAccount Source, Account Account, Config Personal, Config Enterprise, KuaishouAccountAiOptions? Ai);
}
