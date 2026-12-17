using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Services;
using Config = PlatformPublisher.Kuaishou.Publishing.KuaishouPersonalConfig;
using Snapshot = PlatformPublisher.Desktop.Services.KuaishouCloudLoginState.Snapshot;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer
{
    private static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static string BaselineKey(CloudAccount account) =>
        "ks.cloud.sync.v1." + Digest(new { ClientWorkspace.Id, account.Edition, Uid = PlatformIdentity(account).Id });

    private Dictionary<string, string> Baseline(string id, CloudAccount account) =>
        _settings.TryLoad<Dictionary<string, string>>(id, BaselineKey(account), out var values) && values != null ? values : new();

    private static string? SessionDigest(byte[] state)
    {
        if (KuaishouCloudLoginState.Filter(state) is not { } data) return null;
        var root = JsonNode.Parse(data)!;
        // Ignore bookkeeping and cookie order, retain expiry, domain, path and actual authentication data.
        var cookies = root["cookies"]!.AsArray().Select(cookie => cookie!.AsObject()
            .Where(p => p.Key is not ("creationTime" or "lastAccessed" or "lastAccessTime"))
            .OrderBy(p => p.Key).ToDictionary(p => p.Key, p => p.Value)).Select(item => Digest(item)).Order().ToArray();
        return Digest(new { cookies, origins = root["origins"] });
    }

    private static Dictionary<string, string> Fingerprints(CloudAccount a, Snapshot s)
    {
        var values = new Dictionary<string, string> { ["name"] = Digest(a.Name) };
        foreach (var field in PortableFields)
            if (ProvidedConfigField(field, a.Config[field])) values[field] = Digest(a.Config[field]);
        void Add(string key, object? value)
        {
            if (value != null && !(value is string text && string.IsNullOrWhiteSpace(text))) values[key] = Digest(value);
        }
        Add("personal", a.PersonalAccount);
        Add("enterprise", a.EnterpriseAccount);
        Add("work", a.WorkDirectory);
        Add("archive", a.ArchiveDirectory);
        Add("pdf", a.CommitmentPdf?.Sha256);
        Add("ai", a.Ai);
        if (s.Missing?.Contains("视频去重") != true)
        {
            Add("dedupEnabled", a.DedupEnabled);
            Add("dedup", a.Dedup?.Preset.Fingerprint());
        }
        if (s.Phone != null && s.Password != null) Add("credentials", new { s.Phone, s.Password });
        if (SessionDigest(s.State) is { } session) values["session"] = session;
        if (s.TextKeys?.Count > 0 || s.ImageKeys?.Count > 0)
            Add("keys", new { Text = s.TextKeys?.OrderBy(x => x.Key).ToArray() ?? [], Image = s.ImageKeys?.OrderBy(x => x.Key).ToArray() ?? [] });
        Add("template", s.Template);
        Add("seal", s.Seal);
        Add("images", s.ImageTemplate?.OrderBy(x => x.Key).ToArray());
        return values;
    }

    private static string UploadLabel(string key) => key switch
    {
        "name" => "账号名称", "personal" => "个人版账号", "enterprise" => "企业版账号",
        "work" => "工作目录", "archive" => "归档目录", "pdf" => "承诺函 PDF", "ai" => "AI 预设与提示词",
        "dedupEnabled" => "视频去重", "dedup" => "视频去重模板", "credentials" => "登录手机号和密码",
        "session" => "登录状态", "keys" => "AI 密钥", "template" => "承诺函模板", "seal" => "印章",
        "images" => "工程图模板文件", _ => FieldName(key)
    };

    private static string UploadDisplay(CloudAccount a, string key, bool local) => key switch
    {
        "name" => a.Name, "work" => a.WorkDirectory ?? "", "archive" => a.ArchiveDirectory ?? "",
        "dedupEnabled" => a.DedupEnabled ? "开启" : "关闭", "dedup" => a.Dedup?.Name ?? "默认",
        _ when PortableFields.Contains(key) && !SensitiveField(key) => Display(a.Config[key]),
        _ => local ? "有可上传内容" : "已设置"
    };

    private sealed record UploadMatch(CloudAccount Local, Snapshot Data, CloudAccount? Prior, Snapshot Saved,
        Dictionary<string, string> LocalHashes, Dictionary<string, string> CloudHashes, Dictionary<string, string> Base);

    private KuaishouUploadReview ReviewUpload(List<CloudAccount> incoming, List<Snapshot> secrets,
        byte[]? previous, byte[]? previousKey, IReadOnlySet<string> reserved)
    {
        var workspace = ClientWorkspace.Id;
        var options = new KuaishouRestoreOptions();
        var old = new Package(2, []);
        var saved = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
        if (previous != null) (old, saved) = ReadPrevious(previous, previousKey);
        var localDownload = secrets.FirstOrDefault()?.Download;
        var cloudDownload = saved.Values.FirstOrDefault(s => s.Download != null)?.Download;
        var matches = new List<UploadMatch>();
        var blocked = new List<string>();
        var rows = new List<CloudAccountChange>();
        foreach (var local in incoming)
        {
            var data = secrets.Single(s => s.AccountId == local.Id);
            var prior = old.Accounts.SingleOrDefault(a => Same(a.Id, local.Id));
            if (prior == null && !string.IsNullOrWhiteSpace(CloudPlatformId(local)))
            {
                var candidates = old.Accounts.Where(a => ProfileIdentity(a) == ProfileIdentity(local)).ToArray();
                if (candidates.Length > 0 && (candidates.Length != 1 || reserved.Contains(candidates[0].Id) ||
                    incoming.Count(a => ProfileIdentity(a) == ProfileIdentity(local)) != 1 ||
                    incoming.Any(a => Same(a.Id, candidates[0].Id))))
                {
                    blocked.Add(CloudProfileName(local) + " · 有多个匹配档案，请核对身份");
                    continue;
                }
                prior = candidates.SingleOrDefault();
            }
            var replacing = prior != null && PlatformIdentity(local) != PlatformIdentity(prior);
            if (replacing)
            {
                var uid = CloudPlatformId(local);
                var reason = !Same(local.Id, prior!.Id) || prior.Edition != local.Edition ||
                    !KuaishouAccountEdition.TryGetPlatform(local.Edition, out _) ? "档案或分账版本不一致" :
                    KuaishouOperatorIdentity.FromConfiguration(uid, null).UserId.Length == 0 ? "本机快手 ID 无效" :
                    data.State.Length == 0 ? "快手 ID 已变化，请先登录本机快手账号" :
                    old.Accounts.Any(a => !Same(a.Id, prior.Id) && ProfileIdentity(a) == ProfileIdentity(local)) ||
                    incoming.Count(a => ProfileIdentity(a) == ProfileIdentity(local)) > 1 ? "新身份已用于其他同名档案，请核对" : null;
                if (reason != null)
                {
                    blocked.Add(CloudProfileName(local) + " · " + reason);
                    continue;
                }
            }
            var target = prior ?? local;
            var secret = saved.GetValueOrDefault(target.Id) ?? new Snapshot(target.Id, target.Edition, CloudPlatformId(target), []);
            var before = prior == null ? new Dictionary<string, string>() : Fingerprints(prior, secret);
            var current = Fingerprints(local, data);
            var baseline = prior == null ? new Dictionary<string, string>() : Baseline(local.Id, target);
            matches.Add(new(local, data, prior, secret, current, before, baseline));
            if (replacing)
            {
                var oldUid = CloudPlatformId(target);
                rows.Add(new(local.Id, CloudProfileName(local), local.Edition, false,
                    [new("identity", "快手 ID", "尾号 " + IdTail(CloudPlatformId(local)!),
                        string.IsNullOrWhiteSpace(oldUid) ? "未设置" : "尾号 " + IdTail(oldUid), "身份变更")]));
                continue;
            }
            var changes = new List<CloudFieldChange>();
            if (prior == null) changes.Add(new("profile", "新增账号档案", "本机已有", "未建立"));
            foreach (var (key, hash) in current)
            {
                if (prior == null && key == "name") continue;
                var remote = before.GetValueOrDefault(key);
                if (remote == hash || prior != null && baseline.GetValueOrDefault(key) == hash) continue;
                if (prior != null && (key == "work" && CloudDirectoryConflict.PathsMatch(local.WorkDirectory!, prior.WorkDirectory ?? "") ||
                    key == "archive" && CloudDirectoryConflict.PathsMatch(local.ArchiveDirectory!, prior.ArchiveDirectory ?? ""))) continue;
                string? warning = null;
                if (prior != null && !baseline.ContainsKey(key))
                    warning = "首次比较";
                else if (prior != null && baseline[key] != remote) warning = "双方已修改";
                changes.Add(new(key, UploadLabel(key), UploadDisplay(local, key, true),
                    prior == null || remote == null ? "未设置" : UploadDisplay(prior, key, false), warning));
            }
            if (changes.Count > 0) rows.Add(new(local.Id, CloudProfileName(local), local.Edition, prior == null, changes));
        }

        var global = localDownload != null && localDownload != cloudDownload;
        options.Preview = () => new(incoming.Count, blocked.Count, rows.Select(row => row with
            { Fields = row.Fields.Where(f => options.RestoreDirectories || f.Key is not ("work" or "archive")).ToArray() })
            .Where(row => row.Fields.Count > 0).ToArray(), global);

        // The reviewed selection is only known after the dialog closes. Capture each
        // field independently so unrelated heartbeats cannot invalidate this upload.
        var snapshots = new Dictionary<string, UploadAccountSnapshot>();
        var byId = rows.ToDictionary(row => row.Id);
        foreach (var m in matches)
        {
            var identity = Digest(new { m.Local.Id, m.Local.Edition, Uid = CloudPlatformId(m.Local),
                Target = m.Prior?.Id, PriorUid = m.Prior == null ? null : CloudPlatformId(m.Prior) });
            var fields = new Dictionary<string, (string Label, string Hash)>();
            if (byId.TryGetValue(m.Local.Id, out var row))
            {
                foreach (var field in row.Fields)
                {
                    // Identity replacement uses the freshly exported session, verified
                    // online against this exact UID and edition before building the backup.
                    var hash = field.Key switch
                    {
                        "identity" or "profile" => Digest(new { m.Local.Name, Nickname = m.Local.Config[nameof(Config.KuaishouNickname)] }),
                        "keys" => Digest(new { Keys = m.LocalHashes[field.Key],
                            Text = m.Local.Ai?.TextPresets.Select(p => p.Endpoint).Order(StringComparer.Ordinal),
                            Image = m.Local.Ai?.ImagePresets.Select(p => p.Endpoint).Order(StringComparer.Ordinal) }),
                        _ => m.LocalHashes[field.Key]
                    };
                    fields[field.Key] = (field.Label, Digest(new { hash, field.Warning }));
                }
            }
            snapshots[m.Local.Id] = new(CloudProfileName(m.Local), identity, fields);
        }
        var verified = new HashSet<string>();
        async Task VerifyIdentityChanges(CancellationToken ct)
        {
            verified.Clear();
            foreach (var m in matches.Where(m => options.Selection?.GetValueOrDefault(m.Local.Id)?.Contains("identity") == true))
            {
                if (m.Prior == null || !Same(m.Prior.Id, m.Local.Id) || m.Prior.Edition != m.Local.Edition ||
                    !KuaishouAccountEdition.TryGetPlatform(m.Local.Edition, out var platform))
                    throw new InvalidDataException("原档案或版本已变化，请重新预览。");
                var state = System.Text.Encoding.UTF8.GetString(m.Data.State);
                string? uid;
                try
                {
                    uid = verifyUploadUid != null ? await verifyUploadUid(state, platform, ct).ConfigureAwait(false) :
                        (await KuaishouApiSession.ReadOperatorIdentityAsync(state, new Config().EntryUrl, ct, platform)
                            .ConfigureAwait(false))?.UserId;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidDataException($"「{CloudProfileName(m.Local)}」无法核验快手身份，原档案未更新。");
                }
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(uid) || !Same(uid, CloudPlatformId(m.Local)))
                    throw new InvalidDataException($"「{CloudProfileName(m.Local)}」登录身份或版本不一致，请重新登录后再上传。");
                verified.Add(m.Local.Id);
            }
        }

        byte[] Build(byte[] key, byte[] envelope)
        {
            if (workspace != ClientWorkspace.Id || options.Selection == null)
                throw new InvalidOperationException("工作区已切换或未确认上传。");
            var visible = options.Preview().Accounts.ToDictionary(row => row.Id);
            var accounts = old.Accounts.ToList();
            foreach (var (id, keys) in options.Selection)
            {
                if (keys.Count == 0) continue;
                if (!visible.TryGetValue(id, out var row) || keys.Any(k => !row.Fields.Any(f => f.Key == k)) ||
                    row.Added && !keys.Contains("profile"))
                    throw new InvalidOperationException("所选配置已变化，请重新预览。");
                var match = matches.Single(m => m.Local.Id == id);
                if (keys.Contains("identity") && !verified.Remove(id))
                    throw new InvalidDataException("更新快手 ID 前必须重新核验登录身份。");
                var (account, state) = ApplyUploadFields(match, keys);
                if (match.Prior == null) accounts.Add(account);
                else accounts[accounts.IndexOf(match.Prior)] = account;
                saved[account.Id] = state;
            }
            if (accounts.Count == 0) throw new InvalidOperationException("请先选择要上传的账号。");
            var download = options.RestoreDownload && global ? localDownload : cloudDownload;
            var combined = accounts.Select((a, i) => (saved.GetValueOrDefault(a.Id) ??
                new Snapshot(a.Id, a.Edition, CloudPlatformId(a), [])) with { Download = i == 0 ? download : null }).ToArray();
            var header = new Package(2, accounts.ToArray()) { WrappedKey = envelope };
            var encrypted = KuaishouCloudLoginState.Protect(combined, key, RandomNumberGenerator.GetBytes(16), HeaderHash(header));
            return JsonSerializer.SerializeToUtf8Bytes(header with { LoginStates = encrypted }, WireJson);
        }

        void SaveBaseline()
        {
            if (workspace != ClientWorkspace.Id) throw new InvalidOperationException("工作区已切换。");
            foreach (var m in matches)
            {
                var selected = options.Selection?.GetValueOrDefault(m.Local.Id);
                if (selected == null || selected.Count == 0) continue;
                if (m.Prior == null && !selected.Contains("profile")) continue;
                var replacing = m.Prior != null && PlatformIdentity(m.Prior) != PlatformIdentity(m.Local);
                if (replacing && selected?.Contains("identity") != true) continue;
                var values = replacing ? new Dictionary<string, string>() : new Dictionary<string, string>(m.Base);
                foreach (var (key, hash) in m.LocalHashes)
                    if (replacing ? key is nameof(Config.KuaishouId) or nameof(Config.KuaishouNickname) or "session" :
                        selected?.Contains(key) == true || hash == m.CloudHashes.GetValueOrDefault(key) ||
                        m.Prior == null && key == "name") values[key] = hash;
                if (values.Count > 0) _settings.Save(m.Local.Id, BaselineKey(m.Local), values);
            }
        }
        return new(options, Digest(workspace), Build, SaveBaseline, blocked)
        {
            Snapshots = snapshots,
            DownloadStamp = Digest(new { localDownload, global }),
            VerifyIdentityChanges = VerifyIdentityChanges
        };
    }

    private static (CloudAccount Account, Snapshot State) ApplyUploadFields(UploadMatch m, HashSet<string> keys)
    {
        var a = m.Local;
        var s = m.Data;
        if (keys.Contains("identity"))
        {
            var original = m.Prior ?? throw new InvalidDataException("原云端档案不存在。");
            var updated = (JsonObject)original.Config.DeepClone();
            updated[nameof(Config.KuaishouId)] = CloudPlatformId(a);
            updated[nameof(Config.KuaishouNickname)] = a.Config[nameof(Config.KuaishouNickname)]?.DeepClone();
            updated.Remove(nameof(Config.Username));
            // Replace the authenticated identity as one unit. Never inherit a different UID's credentials.
            return (original with { Config = updated, Name = a.Name, PersonalAccount = "", EnterpriseAccount = "" },
                m.Saved with { PlatformId = CloudPlatformId(a), State = s.State, Phone = null, Password = null });
        }
        var prior = m.Prior ?? new CloudAccount(a.Id, a.Name, a.Edition, "", "", new(), null, false, null, null, null, null);
        var config = (JsonObject)prior.Config.DeepClone();
        foreach (var field in PortableFields)
            if (keys.Contains(field) || m.Prior == null && field is nameof(Config.KuaishouId) or nameof(Config.KuaishouNickname))
                config[field] = a.Config[field]?.DeepClone();
        var account = prior with
        {
            Config = config,
            Name = keys.Contains("name") ? a.Name : prior.Name,
            WorkDirectory = keys.Contains("work") ? a.WorkDirectory : prior.WorkDirectory,
            ArchiveDirectory = keys.Contains("archive") ? a.ArchiveDirectory : prior.ArchiveDirectory,
            PersonalAccount = keys.Contains("personal") ? a.PersonalAccount : prior.PersonalAccount,
            EnterpriseAccount = keys.Contains("enterprise") ? a.EnterpriseAccount : prior.EnterpriseAccount,
            Ai = keys.Contains("ai") ? MergeAi(a.Ai, prior.Ai) : prior.Ai,
            Dedup = keys.Contains("dedup") ? a.Dedup : prior.Dedup,
            DedupEnabled = keys.Contains("dedupEnabled") ? a.DedupEnabled : prior.DedupEnabled,
            CommitmentPdf = keys.Contains("pdf") ? a.CommitmentPdf : prior.CommitmentPdf
        };
        var previous = m.Saved;
        var state = previous with
        {
            State = keys.Contains("session") ? s.State : previous.State,
            Phone = keys.Contains("credentials") ? s.Phone : previous.Phone,
            Password = keys.Contains("credentials") ? s.Password : previous.Password,
            Template = keys.Contains("template") ? s.Template : previous.Template,
            Seal = keys.Contains("seal") ? s.Seal : previous.Seal,
            ImageTemplate = keys.Contains("images") ? s.ImageTemplate : previous.ImageTemplate,
            TextKeys = keys.Contains("keys") ? MergeKeys(previous.TextKeys ?? new(), s.TextKeys,
                a.Ai?.TextPresets.Select(p => p.Endpoint) ?? []) : previous.TextKeys,
            ImageKeys = keys.Contains("keys") ? MergeKeys(previous.ImageKeys ?? new(), s.ImageKeys,
                a.Ai?.ImagePresets.Select(p => p.Endpoint) ?? []) : previous.ImageKeys,
            Missing = m.Prior == null ? s.Missing : keys.Contains("dedupEnabled") || keys.Contains("dedup")
                ? previous.Missing?.Where(x => x != "视频去重").ToArray() : previous.Missing
        };
        return (account, state);
    }
}
