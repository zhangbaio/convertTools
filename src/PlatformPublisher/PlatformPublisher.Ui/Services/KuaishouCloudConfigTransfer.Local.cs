using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Services;
using Config = PlatformPublisher.Kuaishou.Publishing.KuaishouPersonalConfig;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer
{
    private sealed record LocalEntry(KuaishouCloudLoginState.Snapshot Assets, byte[]? Pdf);
    private sealed record LocalAccount(CloudAccount Profile, LocalEntry Files);

    public WorkspaceAccountChoice[] ListLocal() => ReadAccounts().Where(x =>
            !x.KuaishouRemovedFromWorkspace && KuaishouAccountEdition.TryGetPlatform(x.KuaishouAccountEdition, out _))
        .Select(x => new WorkspaceAccountChoice(x.Id,
            $"{KuaishouAccountConfig.DisplayName(x, _settings)} · {KuaishouAccountEdition.Label(x.KuaishouAccountEdition)}")).ToArray();

    public WorkspacePackage ExportSelected(IReadOnlySet<string> ids, bool secrets)
    {
        var files = new List<LocalEntry>();
        var exported = ExportCore(ids, files, secrets) ?? throw new InvalidOperationException("请先选择快手账号。");
        var accounts = JsonSerializer.Deserialize<Package>(exported.Data, WireJson)!.Accounts;
        return new("快手", accounts.Select((entry, index) =>
        {
            var profile = entry with { WorkDirectory = null, ArchiveDirectory = null };
            var name = profile.Config[nameof(Config.KuaishouNickname)]?.GetValue<string>();
            return new WorkspaceAccountData(entry.Id, string.IsNullOrWhiteSpace(name) ? entry.Name : name,
                JsonSerializer.SerializeToUtf8Bytes(new LocalAccount(profile, files[index]), WireJson));
        }).ToArray()) { ContainsSecrets = secrets };
    }

    private static LocalAccount ParseLocal(WorkspaceAccountData data)
    {
        var entry = JsonSerializer.Deserialize<LocalAccount>(data.Data, WireJson);
        if (entry?.Profile == null || entry.Files?.Assets == null || data.Id != entry.Profile.Id ||
            !ValidAccountId(data.Id) || entry.Files.Assets.AccountId != data.Id ||
            entry.Files.Assets.Edition != entry.Profile.Edition ||
            !Same(entry.Files.Assets.PlatformId, CloudPlatformId(entry.Profile)))
            throw new InvalidDataException("快手配置文件与账号身份不匹配。");
        return entry;
    }

    public WorkspaceAccountChoice[] Preview(WorkspacePackage package)
    {
        var plans = Plan(package.Accounts.Select(x => ParseLocal(x).Profile).ToArray());
        return plans.Select((plan, i) => new WorkspaceAccountChoice(plan.Source.Id,
            package.Accounts[i].Name + " · " + KuaishouAccountEdition.Label(plan.Source.Edition), plan.Kind != Change.Add)).ToArray();
    }

    public async Task<string> ImportAsync(WorkspacePackage package, IReadOnlySet<string> ids, string root,
        bool overwrite, bool secrets, CancellationToken ct)
    {
        ClientWorkspace.CheckCurrent();
        secrets &= package.ContainsSecrets;
        var selected = package.Accounts.Where(x => ids.Contains(x.Id)).Select(ParseLocal).ToArray();
        var plans = Plan(selected.Select(x => x.Profile).ToArray());
        var files = new Dictionary<string, byte[]>();
        var snapshots = new Dictionary<string, KuaishouCloudLoginState.Snapshot>();
        var profiles = new List<CloudAccount>();
        foreach (var plan in plans)
        {
            if (plan.Kind == Change.Skip || plan.Kind == Change.Update && !overwrite) continue;
            var account = plan.Source;
            var assets = selected.Single(x => x.Profile.Id == account.Id).Files;
            if (account.CommitmentPdf is { } pdf)
                files[pdf.Sha256] = assets.Pdf ?? throw new InvalidDataException("缺少承诺函。");
            var saved = assets.Assets;
            // Apply filters expired cookies before staging and reports them without dropping credentials.
            snapshots.Add(account.Id, saved with
            {
                Download = secrets ? saved.Download : null, State = secrets ? saved.State : [],
                Phone = secrets ? saved.Phone : null,
                Password = secrets ? saved.Password : null, TextKeys = secrets ? saved.TextKeys : null,
                ImageKeys = secrets ? saved.ImageKeys : null
            });
            profiles.Add(account with { WorkDirectory = null, ArchiveDirectory = null });
        }
        if (profiles.Count == 0) return "没有需要导入的快手账号，已跳过重复或冲突项。";
        var restore = await PrepareCoreAsync(JsonSerializer.SerializeToUtf8Bytes(new Package(Version, profiles.ToArray()), WireJson),
            (hash, _) => Task.FromResult(files[hash]), ct, snapshots);
        restore.Options.Sessions = restore.Options.Credentials = restore.Options.RestoreAiKeys = secrets;
        restore.Options.ReplaceLocalSessions = secrets && overwrite;
        CloudDirectoryConflict.SelectKuaishouRoot(restore.Directories, root, missingOnly: true);
        foreach (var choice in restore.Commitments) choice.UseCloud = overwrite;
        if (restore.PrepareSelectedPDFs != null) await restore.PrepareSelectedPDFs(ct);
        ct.ThrowIfCancellationRequested();
        ClientWorkspace.CheckCurrent();
        var result = restore.Apply();
        if (restore.CheckRestored is null) return result;
        try
        {
            return result + Environment.NewLine + await restore.CheckRestored(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return result + " 导入后检查未完成，请核对发布配置和登录状态。";
        }
    }
}
