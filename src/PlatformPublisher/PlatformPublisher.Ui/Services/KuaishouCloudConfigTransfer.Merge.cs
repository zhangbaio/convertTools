using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlatformPublisher.Kuaishou.Publishing;
using Snapshot = PlatformPublisher.Desktop.Services.KuaishouCloudLoginState.Snapshot;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer
{
    private static bool OptionalFieldError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidDataException or InvalidOperationException or JsonException or CryptographicException or
        ArgumentException or NotSupportedException or FormatException or System.ComponentModel.Win32Exception;

    private static Snapshot TrimLargeAssets(Snapshot value, List<string> missing)
    {
        while (JsonSerializer.SerializeToUtf8Bytes(value, WireJson).Length > (4 << 20) - 2048)
        {
            var image = value.ImageTemplate?.Values.Sum(b => (long)b.Length) ?? 0;
            var template = value.Template?.Length ?? 0;
            var seal = value.Seal?.Length ?? 0;
            if (image > 0 && image >= template && image >= seal)
            {
                value = value with { ImageTemplate = null };
                missing.Add("工程图模板过大");
            }
            else if (template > 0 && template >= seal)
            {
                value = value with { Template = null };
                missing.Add("承诺函模板过大");
            }
            else if (seal > 0)
            {
                value = value with { Seal = null };
                missing.Add("印章过大");
            }
            else break;
        }
        return value;
    }

    // An explicit blank selects automatic generation. Old backups omit this field.
    private static bool ProvidedConfigField(string name, JsonNode? value) =>
        name == nameof(KuaishouPersonalConfig.PersonalProductionOrganization) ? value != null : Provided(value);

    private static bool Provided(JsonNode? node) => node != null &&
        !(node is JsonValue value && value.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text));

    private static string? Prefer(string? next, string? previous) => string.IsNullOrWhiteSpace(next) ? previous : next;

    private static KuaishouAccountAiOptions? MergeAi(KuaishouAccountAiOptions? next, KuaishouAccountAiOptions? previous)
    {
        if (next == null) return previous;
        if (previous == null) return next;
        return next with
        {
            PublishPrompt = Prefer(next.PublishPrompt, previous.PublishPrompt) ?? "",
            PosterMode = Prefer(next.PosterMode, previous.PosterMode) ?? "",
            VerticalDirectPrompt = Prefer(next.VerticalDirectPrompt, previous.VerticalDirectPrompt) ?? "",
            HorizontalDirectPrompt = Prefer(next.HorizontalDirectPrompt, previous.HorizontalDirectPrompt) ?? "",
            VerticalErasePrompt = Prefer(next.VerticalErasePrompt, previous.VerticalErasePrompt) ?? "",
            HorizontalErasePrompt = Prefer(next.HorizontalErasePrompt, previous.HorizontalErasePrompt) ?? "",
            TextPresetId = Prefer(next.TextPresetId, previous.TextPresetId) ?? "",
            ImagePresetId = Prefer(next.ImagePresetId, previous.ImagePresetId) ?? "",
            TextPresets = next.TextPresets.Concat(previous.TextPresets).DistinctBy(p => p.Id).ToArray(),
            ImagePresets = next.ImagePresets.Concat(previous.ImagePresets).DistinctBy(p => p.Id).ToArray()
        };
    }

    private static (Package Package, Dictionary<string, Snapshot> Saved) ReadPrevious(byte[] previous, byte[]? previousKey)
    {
        var old = JsonSerializer.Deserialize<Package>(previous, WireJson);
        if (old?.Accounts is not { Length: > 0 } || old.Version is not (Version or 2) ||
            old.Accounts.Any(a => a == null || !ValidAccountId(a.Id) || a.Config == null) ||
            old.Accounts.DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase).Count() != old.Accounts.Length)
            throw new InvalidDataException("原云端配置版本或账号清单无效，已停止上传。");
        var saved = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
        if (old.Version == 2)
        {
            if (previousKey == null || old.LoginStates == null || old.WrappedKey?.Length != 60)
                throw new InvalidDataException("云端加密资料不完整，已停止上传。");
            KuaishouCloudLoginState.Validate(old.LoginStates, old.Accounts.Length);
            foreach (var item in KuaishouCloudLoginState.Unlock(old.LoginStates, previousKey, HeaderHash(old)))
            {
                if (!saved.TryAdd(item.AccountId, item))
                    throw new InvalidDataException("云端登录档案重复，已停止上传。");
            }
            if (saved.Count != old.Accounts.Length)
                throw new InvalidDataException("云端加密资料与账号数量不一致，已停止上传。");
        }
        else if (old.LoginStates != null)
            throw new InvalidDataException("旧版口令备份无法自动合并，请先用原口令恢复并保留本地备份。");
        foreach (var account in old.Accounts)
        {
            if (old.Version == 2 && (!saved.TryGetValue(account.Id, out var state) ||
                state.Edition != account.Edition || !Same(state.PlatformId, CloudPlatformId(account))))
                throw new InvalidDataException("原云端凭据与账号不匹配，已停止上传。");
        }
        return (old, saved);
    }

    // The server stores a single encrypted section. Rebuild its authenticated header and
    // encrypted account list together, including the accounts omitted from this upload.
    private static byte[] MergeUpload(List<CloudAccount> incoming, List<Snapshot> secrets,
        byte[]? previous, byte[]? previousKey, IReadOnlySet<string> excluded, byte[] key, byte[] envelope, IReadOnlySet<string>? failedPdfs)
    {
        var updates = incoming.Where(a => !excluded.Contains(a.Id)).ToList();
        if (updates.Count == 0) throw new InvalidDataException("没有可上传的快手账号。");
        var states = secrets.Where(s => !excluded.Contains(s.AccountId))
            .ToDictionary(s => s.AccountId, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < updates.Count; i++)
        {
            var entry = updates[i];
            if (entry.CommitmentPdf is not { } pdf || failedPdfs?.Contains(pdf.Sha256) != true) continue;
            updates[i] = entry with { CommitmentPdf = null };
            var snapshot = states[entry.Id];
            states[entry.Id] = snapshot with { Missing = [.. snapshot.Missing ?? [], "承诺函 PDF 未能上传"] };
        }
        var download = secrets.FirstOrDefault()?.Download;
        if (previous != null)
        {
            var (old, saved) = ReadPrevious(previous, previousKey);
            download ??= saved.Values.FirstOrDefault(item => item.Download != null)?.Download;
            var local = updates.ToArray();
            foreach (var prior in old.Accounts)
            {
                saved.TryGetValue(prior.Id, out var secret);
                var match = local.FirstOrDefault(a => Same(a.Id, prior.Id));
                var uid = PlatformIdentity(prior);
                var profile = ProfileIdentity(prior);
                if (match == null && !excluded.Contains(prior.Id) && !string.IsNullOrEmpty(uid.Id) &&
                    old.Accounts.Count(a => ProfileIdentity(a) == profile) == 1 &&
                    local.Count(a => ProfileIdentity(a) == profile) == 1)
                {
                    var candidate = local.First(a => ProfileIdentity(a) == profile);
                    if (!old.Accounts.Any(a => Same(a.Id, candidate.Id))) match = candidate;
                }
                if (match == null)
                {
                    updates.Add(prior);
                    states.Add(prior.Id, secret ?? new Snapshot(prior.Id, prior.Edition, CloudPlatformId(prior), []));
                    continue;
                }
                var next = states[match.Id];
                if (string.IsNullOrEmpty(match.Edition) && !string.IsNullOrEmpty(prior.Edition) ||
                    string.IsNullOrWhiteSpace(CloudPlatformId(match)) && !string.IsNullOrWhiteSpace(uid.Id))
                {
                    // Do not replace a known identity with an incomplete local profile.
                    updates[updates.IndexOf(match)] = prior;
                    states[match.Id] = secret ?? new Snapshot(prior.Id, prior.Edition, CloudPlatformId(prior), []);
                    continue;
                }
                if (PlatformIdentity(match) != uid) continue;
                var config = (JsonObject)prior.Config.DeepClone();
                foreach (var field in match.Config)
                    if (ProvidedConfigField(field.Key, field.Value)) config[field.Key] = field.Value!.DeepClone();
                var ai = MergeAi(match.Ai, prior.Ai);
                var missingDedup = next.Missing?.Contains("视频去重") == true;
                updates[updates.IndexOf(match)] = match with
                {
                    Config = config, Ai = ai, CommitmentPdf = match.CommitmentPdf ?? prior.CommitmentPdf,
                    DedupEnabled = missingDedup ? prior.DedupEnabled : match.DedupEnabled,
                    Dedup = missingDedup ? prior.Dedup : match.Dedup,
                    PersonalAccount = Prefer(match.PersonalAccount, prior.PersonalAccount) ?? "",
                    EnterpriseAccount = Prefer(match.EnterpriseAccount, prior.EnterpriseAccount) ?? "",
                    WorkDirectory = Prefer(match.WorkDirectory, prior.WorkDirectory),
                    ArchiveDirectory = Prefer(match.ArchiveDirectory, prior.ArchiveDirectory)
                };
                if (secret == null) continue;
                states[match.Id] = next with
                {
                    State = next.State.Length == 0 ? secret.State : next.State,
                    Phone = next.Phone ?? secret.Phone, Password = next.Password ?? secret.Password,
                    Template = next.Template ?? secret.Template, Seal = next.Seal ?? secret.Seal,
                    ImageTemplate = next.ImageTemplate ?? secret.ImageTemplate,
                    TextKeys = MergeKeys(secret.TextKeys ?? new(), next.TextKeys, ai?.TextPresets.Select(p => p.Endpoint) ?? []),
                    ImageKeys = MergeKeys(secret.ImageKeys ?? new(), next.ImageKeys, ai?.ImagePresets.Select(p => p.Endpoint) ?? []),
                    Missing = missingDedup ? next.Missing?.Where(m => m != "视频去重").ToArray() : next.Missing
                };
            }
        }
        var combined = updates.Select((a, i) => states[a.Id] with { Download = i == 0 ? download : null }).ToArray();
        var header = new Package(2, updates.ToArray()) { WrappedKey = envelope };
        var encrypted = KuaishouCloudLoginState.Protect(combined, key, RandomNumberGenerator.GetBytes(16), HeaderHash(header));
        return JsonSerializer.SerializeToUtf8Bytes(header with { LoginStates = encrypted }, WireJson);
    }
}
