namespace TikTokPublisher.Core.Services;

public sealed record KuaishouCloudConfigPdf(string Sha256, string FileName, string LocalPath)
{
    public const int MaxBytes = 8 << 20;
}

public sealed record CloudUploadRow(string Id, string Name, string Edition, string? PdfHash,
    string Details, string? Problem = null, bool PdfProblem = false, bool Login = false);

public delegate byte[] MergeKuaishouBackup(byte[]? previous, byte[]? previousKey,
    IReadOnlySet<string> excluded, byte[] key, byte[] envelope, IReadOnlySet<string>? failedPdfs = null);

public sealed record KuaishouCloudConfigExport(byte[] Data, int AccountCount)
{
    public IReadOnlyList<CloudUploadRow> Rows { get; init; } = [];
    public Func<byte[]?, byte[]?, KuaishouUploadReview>? ReviewUpload { get; init; }
    public MergeKuaishouBackup? MergeBackup { get; init; }
    public IReadOnlyList<KuaishouCloudConfigPdf> PDFs { get; init; } = [];
    public int LoginStateCount { get; init; }
    public int CredentialCount { get; init; }
    public int PersonalCount { get; init; }
    public int UnconfiguredCount { get; init; }
    public string EditionSummary => $"个人版 {PersonalCount} 个，企业版 {AccountCount - PersonalCount - UnconfiguredCount} 个" +
        (UnconfiguredCount > 0 ? $"，未设置类型 {UnconfiguredCount} 个" : "");
    public string Summary => $"快手账号 {AccountCount} 个（{EditionSummary}），登录状态 {LoginStateCount} 份，登录账号及密码 {CredentialCount} 份。";
    public Func<string, byte[]>? ProtectLoginStates { get; init; }
    public Func<byte[], byte[], byte[]>? ProtectForAccount { get; init; }
    public string Readiness { get; init; } = "";
}

public sealed record KuaishouUploadReview(KuaishouRestoreOptions Options, string Stamp,
    Func<byte[], byte[], byte[]> Build, Action SaveBaseline, IReadOnlyList<string> Blocked)
{
    public Func<CancellationToken, Task>? VerifyIdentityChanges { get; init; }
    public IReadOnlyDictionary<string, UploadAccountSnapshot>? Snapshots { get; init; }
    public string? DownloadStamp { get; init; }

    public string? ValidateSelection(KuaishouUploadReview fresh)
    {
        if (Options.Selection == null) return "尚未确认上传内容，请重新预览。";
        if (Stamp != fresh.Stamp) return "工作区或备份范围已变化，请重新预览。";
        if (Options.RestoreDownload && DownloadStamp != fresh.DownloadStamp)
            return "本土剧下载设置已变化，请重新预览。";
        if (Snapshots == null && fresh.Snapshots == null) return null;
        if (Snapshots == null || fresh.Snapshots == null) return "无法核对上传档案，请重新预览。";

        foreach (var (id, keys) in Options.Selection)
        {
            if (keys.Count == 0) continue;
            if (!Snapshots.TryGetValue(id, out var original)) return "所选账号不在原预览中，请重新预览。";
            if (!fresh.Snapshots.TryGetValue(id, out var current))
                return $"「{original.Name}」档案不可用，请检查登录状态和身份冲突后重新预览。";
            if (original.Identity != current.Identity)
                return $"「{original.Name}」快手 ID、分账版本或目标档案已变化，请重新预览。";
            foreach (var key in keys)
            {
                if (!original.Fields.TryGetValue(key, out var field))
                    return $"「{original.Name}」所选配置不在原预览中，请重新预览。";
                if (!current.Fields.TryGetValue(key, out var next) || field.Hash != next.Hash)
                    return $"「{original.Name}」的「{field.Label}」已变化，请重新预览。";
            }
        }
        return null;
    }
}

public sealed record UploadAccountSnapshot(string Name, string Identity,
    IReadOnlyDictionary<string, (string Label, string Hash)> Fields);

public sealed record CloudFieldChange(string Key, string Label, string Local, string Incoming, string? Warning = null);
public sealed record CloudAccountChange(string Id, string Name, string Edition, bool Added, IReadOnlyList<CloudFieldChange> Fields);
public sealed record CloudRestorePreview(int Total, int Skipped, IReadOnlyList<CloudAccountChange> Accounts, bool DownloadChanged);

public sealed class KuaishouRestoreOptions
{
    public Func<CloudRestorePreview>? Preview { get; set; }
    public IReadOnlyDictionary<string, HashSet<string>>? Selection { get; set; }
    public Dictionary<string, string> Failures { get; } = new();
    public bool Includes(string accountId, string key) =>
        Selection == null || Selection.TryGetValue(accountId, out var fields) && fields.Contains(key);

    public bool RestoreDirectories { get; set; }
    public bool PublishSettings { get; set; } = true;
    public bool Credentials { get; set; } = true;
    public bool Sessions { get; set; } = true;
    public bool HasLoginSelection => Credentials || Sessions;
    public bool ReplaceLocalSessions { get; set; }
    public bool RestoreDownload { get; set; }
    public string? DownloadDeviceLabel { get; set; }
    public string DownloadDeviceId { get; set; } = "";
    public bool HasDownload { get; set; }
    public bool HasAiKeys { get; set; }
    public bool RestoreAiKeys { get; set; } = true;
}

public sealed record CloudRestoreIssue(string Id, string Name, string Edition, string Details, bool Login, bool Pdf);

public sealed record KuaishouCloudConfigRestore(string Summary, Func<string> Apply)
{
    public IReadOnlyList<KuaishouRestoreConflict> Conflicts { get; init; } = [];
    public Func<IReadOnlyDictionary<string, KuaishouRestoreChoice>, bool, CancellationToken, Task<KuaishouCloudConfigRestore>>? ReviewAccounts { get; init; }
    public IReadOnlyList<CloudDirectoryConflict> Directories { get; init; } = [];
    public IReadOnlyList<CloudCommitmentChoice> Commitments { get; init; } = [];
    public Func<CancellationToken, Task>? PrepareSelectedPDFs { get; init; }
    public KuaishouRestoreOptions Options { get; init; } = new();
    public Func<string, bool, string?>? UnlockLoginStates { get; init; }
    public byte[]? WrappedKey { get; init; }
    public Action<byte[]>? UnlockForAccount { get; init; }
    public Func<string>? MissingSummary { get; init; }
    public IReadOnlyList<CloudRestoreIssue> Issues { get; init; } = [];
    public Func<CancellationToken, Task<string>>? CheckRestored { get; init; }
}

public sealed record KuaishouRestoreTarget(string Id, string Name);
public sealed record KuaishouRestoreConflict(string AccountId, string Account, string Reason,
    bool CanCreate, IReadOnlyList<KuaishouRestoreTarget> Targets);
public sealed record KuaishouRestoreChoice(bool Create, string? TargetId = null);

public sealed record CloudCommitmentChoice(string AccountId, string Account, string LocalPath, string CloudFile)
{
    public bool UseCloud { get; set; }
}

public sealed class CloudDirectoryConflict(string accountId, string account, string local, string cloud,
    bool isKuaishou = false, string? localAccountId = null)
{
    public bool IsArchive { get; init; }
    public bool IsKuaishou => isKuaishou;
    public string? Nickname { get; init; }
    public string? KuaishouId { get; init; }
    public string? LocalWorkspace { get; init; }
    public bool UsesSharedRoot => _sharedRoot is not null;
    public string? KuaishouImportRoot { get; private set; }
    public string AccountId { get; } = accountId;
    public string Account { get; } = account;
    public string Local { get; } = local;
    public bool LocalExists { get; } = Directory.Exists(local);
    public string Cloud { get; } = cloud;
    public string SourceDevice { get; set; } = "";
    public string Selected { get; private set; } = local;
    private string? _sharedRoot;
    public bool KeepLocal { get; private set; } = true;

    public bool CanUseCloud => Cloud.Length > 0 && IsUsable(Cloud);

    public CloudDirectoryConflict CopyForEditing() => (CloudDirectoryConflict)MemberwiseClone();

    public void ApplySelection(CloudDirectoryConflict edited)
    {
        if (edited.IsArchive != IsArchive || edited.AccountId != AccountId || edited.Local != Local || edited.Cloud != Cloud)
            throw new InvalidOperationException("目录选项与账号不匹配。");
        Selected = edited.Selected;
        KeepLocal = edited.KeepLocal;
        _sharedRoot = edited._sharedRoot;
        KuaishouImportRoot = edited.KuaishouImportRoot;
    }

    public void RetainLocal()
    {
        Selected = Local;
        KuaishouImportRoot = null;
        _sharedRoot = null;
        KeepLocal = true;
    }

    public void Select(string path)
    {
        if (path != Local && !IsUsable(path))
            throw new InvalidOperationException("所选目录在本机不可用。");
        _sharedRoot = null;
        KeepLocal = false;
        KuaishouImportRoot = null;
        Selected = path;
    }

    public void SelectSharedRoot(string root)
    {
        if (isKuaishou)
        {
            SelectKuaishouRoot([this], root);
            return;
        }
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            throw new InvalidOperationException("所选根目录在本机不可用。");
        // Cloud account IDs are not necessarily safe or unique as case-insensitive directory names.
        var id = System.Text.Encoding.UTF8.GetBytes(localAccountId ?? AccountId);
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(id))[..20].ToLowerInvariant();
        Selected = Path.Combine(ClientWorkspace.WorkRoot(root), "TikTok", key);
        if (IsArchive) Selected = Path.Combine(Selected, "archive");
        _sharedRoot = root;
        KeepLocal = false;
    }

    public static void SelectKuaishouRoot(IEnumerable<CloudDirectoryConflict> choices, string root, bool missingOnly = false)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            throw new InvalidOperationException("所选根目录在本机不可用。");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var importRoot = root;
        if (ClientWorkspace.Active) root = Directory.CreateDirectory(Path.Combine(ClientWorkspace.WorkRoot(root), "快手")).FullName;
        var used = Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in choices.Where(c => c.IsKuaishou).GroupBy(c => c.AccountId, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var work = group.FirstOrDefault(c => !c.IsArchive) ?? group.First();
            var local = work.LocalWorkspace ?? work.Local;
            if (missingOnly && Directory.Exists(local)) continue;
            var name = FolderName(work.Nickname, work.Account, work.KuaishouId, group.Key);
            var suffix = FolderName(work.KuaishouId, group.Key);
            if (suffix.Length > 6) suffix = suffix[^6..];
            var folder = name;
            if (Directory.Exists(local) && PathsMatch(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(local)) ?? "", root)
                && claimed.Add(Path.GetFileName(Path.TrimEndingDirectorySeparator(local))))
                folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(local));
            else if (!used.Add(folder))
            {
                folder = $"{name}-{suffix}";
                for (var index = 2; !used.Add(folder); index++)
                    folder = $"{name}-{suffix}-{index}";
            }
            var workspace = Path.Combine(root, folder);
            foreach (var item in group)
            {
                item.Selected = item.IsArchive ? Path.Combine(workspace, "archive") : workspace;
                item._sharedRoot = root;
                item.KuaishouImportRoot = importRoot;
                item.KeepLocal = false;
            }
        }
    }

    public static string FolderName(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var name = new string(candidate.Trim().Normalize().Select(ch =>
                char.IsControl(ch) || "<>:\"/\\|?*".Contains(ch) ? '_' : ch).ToArray());
            if (name.Length > 80) name = name[..(char.IsHighSurrogate(name[79]) ? 79 : 80)];
            name = name.TrimEnd(' ', '.');
            if (name.Length == 0) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                name = "_" + name;
            return name;
        }
        return "快手账号";
    }

    public void PrepareSelectedDirectory()
    {
        if (!KeepLocal) ClientWorkspace.CheckDirectory(Selected);
        if (_sharedRoot is null)
        {
            if (!KeepLocal && !IsUsable(Selected))
                throw new InvalidOperationException("所选目录在本机不可用。");
            return;
        }
        if (!Directory.Exists(_sharedRoot))
            throw new InvalidOperationException("所选根目录在本机不可用。");
        if (isKuaishou)
        {
            var work = IsArchive ? Path.GetDirectoryName(Selected)! : Selected;
            if (!PathsMatch(Path.GetDirectoryName(Path.GetFullPath(work)) ?? "", _sharedRoot))
                throw new InvalidOperationException("工作目录必须在选择的根目录下。");
            foreach (var path in new[] { work, Path.Combine(work, "archive") })
            {
                if (new DirectoryInfo(path).LinkTarget is not null ||
                    Directory.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException($"账号目录包含链接，请重新选择根目录：{path}");
                Directory.CreateDirectory(path);
                using var probe = new FileStream(Path.Combine(path, $".write-{Guid.NewGuid():N}"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            return;
        }
        Directory.CreateDirectory(Selected);
    }

    public static bool PathsMatch(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return a.Length == b.Length;
        return string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool IsUsable(string path) =>
        path.Length == 0 || (Path.IsPathFullyQualified(path) && Directory.Exists(path));
}

public interface IKuaishouCloudConfigSection
{
    KuaishouCloudConfigExport? Export();
    KuaishouCloudConfigExport? ExportSelected(IReadOnlySet<string>? selection) => Export();
    KuaishouCloudConfigExport? ExportCloudSelected(IReadOnlySet<string>? selection, bool includeDirectories) => ExportSelected(selection);
    KuaishouCloudConfigRestore PrepareRestore(byte[] data);
    Task<KuaishouCloudConfigRestore> PrepareRestoreAsync(byte[] data,
        Func<string, CancellationToken, Task<byte[]>> downloadPdf, CancellationToken ct) =>
        Task.FromResult(PrepareRestore(data));
}

public sealed record CloudConfigRestorePreparation(
    bool Ok, string Message, string Summary, Func<Task<TikTokConfigSyncResult>>? Apply = null)
{
    public IReadOnlyList<KuaishouRestoreConflict> Conflicts { get; init; } = [];
    public Func<IReadOnlyDictionary<string, KuaishouRestoreChoice>, bool, Task<CloudConfigRestorePreparation>>? ReviewAccounts { get; init; }
    public IReadOnlyList<CloudDirectoryConflict> Directories { get; init; } = [];
    public IReadOnlyList<CloudCommitmentChoice> Commitments { get; init; } = [];
    public IReadOnlyList<CloudRestoreIssue> Issues { get; init; } = [];
    public KuaishouRestoreOptions? KuaishouOptions { get; init; }
    public Func<string, bool, string?>? UnlockKuaishouLoginStates { get; init; }
}
