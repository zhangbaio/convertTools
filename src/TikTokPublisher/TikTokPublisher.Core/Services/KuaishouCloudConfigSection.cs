namespace TikTokPublisher.Core.Services;

public sealed record KuaishouCloudConfigPdf(string Sha256, string FileName, string LocalPath)
{
    public const int MaxBytes = 8 << 20;
}

public sealed record KuaishouCloudConfigExport(byte[] Data, int AccountCount)
{
    public IReadOnlyList<KuaishouCloudConfigPdf> PDFs { get; init; } = [];
    public int LoginStateCount { get; init; }
    public Func<string, byte[]>? ProtectLoginStates { get; init; }
}

public sealed record KuaishouCloudConfigRestore(string Summary, Func<string> Apply)
{
    public IReadOnlyList<CloudDirectoryConflict> Directories { get; init; } = [];
    public IReadOnlyList<CloudCommitmentChoice> Commitments { get; init; } = [];
    public Func<CancellationToken, Task>? PrepareSelectedPDFs { get; init; }
    public Func<string, bool, string?>? UnlockLoginStates { get; init; }
}

public sealed record CloudCommitmentChoice(string AccountId, string Account, string LocalPath, string CloudFile)
{
    public bool UseCloud { get; set; }
}

public sealed class CloudDirectoryConflict(string accountId, string account, string local, string cloud,
    bool isKuaishou = false, string? localAccountId = null)
{
    public string AccountId { get; } = accountId;
    public string Account { get; } = account;
    public string Local { get; } = local;
    public string Cloud { get; } = cloud;
    public string SourceDevice { get; set; } = "";
    public string Selected { get; private set; } = local;
    private string? _sharedRoot;
    public bool KeepLocal { get; private set; } = true;

    public bool CanUseCloud => Cloud.Length > 0 && IsUsable(Cloud);

    public CloudDirectoryConflict CopyForEditing() => (CloudDirectoryConflict)MemberwiseClone();

    public void ApplySelection(CloudDirectoryConflict edited)
    {
        if (edited.AccountId != AccountId || edited.Local != Local || edited.Cloud != Cloud)
            throw new InvalidOperationException("目录选项与账号不匹配。");
        Selected = edited.Selected;
        KeepLocal = edited.KeepLocal;
        _sharedRoot = edited._sharedRoot;
    }

    public void RetainLocal()
    {
        Selected = Local;
        _sharedRoot = null;
        KeepLocal = true;
    }

    public void Select(string path)
    {
        if (path != Local && !IsUsable(path))
            throw new InvalidOperationException("所选目录在本机不可用。");
        _sharedRoot = null;
        KeepLocal = false;
        Selected = path;
    }

    public void SelectSharedRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            throw new InvalidOperationException("所选根目录在本机不可用。");
        // Cloud account IDs are not necessarily safe or unique as case-insensitive directory names.
        var id = System.Text.Encoding.UTF8.GetBytes(localAccountId ?? AccountId);
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(id))[..20].ToLowerInvariant();
        Selected = Path.Combine(root, isKuaishou ? "Kuaishou" : "TikTok", key);
        _sharedRoot = root;
        KeepLocal = false;
    }

    public void PrepareSelectedDirectory()
    {
        if (_sharedRoot is null)
        {
            if (!KeepLocal && !IsUsable(Selected))
                throw new InvalidOperationException("所选目录在本机不可用。");
            return;
        }
        if (!Directory.Exists(_sharedRoot))
            throw new InvalidOperationException("所选根目录在本机不可用。");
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
    KuaishouCloudConfigRestore PrepareRestore(byte[] data);
    Task<KuaishouCloudConfigRestore> PrepareRestoreAsync(byte[] data,
        Func<string, CancellationToken, Task<byte[]>> downloadPdf, CancellationToken ct) =>
        Task.FromResult(PrepareRestore(data));
}

public sealed record CloudConfigRestorePreparation(
    bool Ok, string Message, string Summary, Func<Task<TikTokConfigSyncResult>>? Apply = null)
{
    public IReadOnlyList<CloudDirectoryConflict> Directories { get; init; } = [];
    public IReadOnlyList<CloudCommitmentChoice> Commitments { get; init; } = [];
    public Func<string, bool, string?>? UnlockKuaishouLoginStates { get; init; }
}
