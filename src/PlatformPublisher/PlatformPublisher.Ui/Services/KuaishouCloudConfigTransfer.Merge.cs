using System.Security.Cryptography;
using System.Text.Json;
using TikTokPublisher.Core.Services;
using Snapshot = PlatformPublisher.Desktop.Services.KuaishouCloudLoginState.Snapshot;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer
{
    // The server stores a single encrypted section. Rebuild its authenticated header and
    // encrypted account list together, including the accounts omitted from this upload.
    private static byte[] MergeUpload(List<CloudAccount> incoming, List<Snapshot> secrets,
        byte[]? previous, byte[]? previousKey, IReadOnlySet<string> excluded, byte[] key, byte[] envelope)
    {
        var updates = incoming.Where(a => !excluded.Contains(a.Id)).ToList();
        if (updates.Count == 0) throw new InvalidDataException("没有可上传的快手账号。");
        var states = secrets.Where(s => !excluded.Contains(s.AccountId))
            .ToDictionary(s => s.AccountId, StringComparer.OrdinalIgnoreCase);
        var download = secrets.FirstOrDefault()?.Download;
        if (previous != null)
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
                    download ??= item.Download;
                }
                if (saved.Count != old.Accounts.Length)
                    throw new InvalidDataException("云端加密资料与账号数量不一致，已停止上传。");
            }
            else if (old.LoginStates != null)
                throw new InvalidDataException("旧版口令备份无法自动合并，请先用原口令恢复并保留本地备份。");

            var local = updates.ToArray();
            foreach (var prior in old.Accounts)
            {
                saved.TryGetValue(prior.Id, out var secret);
                if (old.Version == 2 && (secret == null || secret.Edition != prior.Edition ||
                    !Same(secret.PlatformId, CloudPlatformId(prior))))
                    throw new InvalidDataException("原云端凭据与账号不匹配，已停止上传。");
                var match = local.FirstOrDefault(a => Same(a.Id, prior.Id));
                var uid = PlatformIdentity(prior);
                if (match == null && !excluded.Contains(prior.Id) && !string.IsNullOrEmpty(uid.Id) &&
                    old.Accounts.Count(a => PlatformIdentity(a) == uid) == 1 &&
                    local.Count(a => PlatformIdentity(a) == uid) == 1)
                {
                    var candidate = local.First(a => PlatformIdentity(a) == uid);
                    if (!old.Accounts.Any(a => Same(a.Id, candidate.Id))) match = candidate;
                }
                if (match == null)
                {
                    updates.Add(prior);
                    states.Add(prior.Id, secret ?? new Snapshot(prior.Id, prior.Edition, CloudPlatformId(prior), []));
                    continue;
                }
                if (secret != null && PlatformIdentity(match) == uid)
                {
                    var next = states[match.Id];
                    states[match.Id] = next with
                    {
                        State = next.State.Length == 0 ? secret.State : next.State,
                        Phone = next.Phone ?? secret.Phone, Password = next.Password ?? secret.Password
                    };
                }
            }
        }
        var combined = updates.Select((a, i) => states[a.Id] with { Download = i == 0 ? download : null }).ToArray();
        var header = new Package(2, updates.ToArray()) { WrappedKey = envelope };
        var encrypted = KuaishouCloudLoginState.Protect(combined, key, RandomNumberGenerator.GetBytes(16), HeaderHash(header));
        return JsonSerializer.SerializeToUtf8Bytes(header with { LoginStates = encrypted }, WireJson);
    }
}
