namespace TikTokPublisher.Core.Services;

public sealed record KuaishouCloudConfigPdf(string Sha256, string FileName, string LocalPath)
{
    public const int MaxBytes = 8 << 20;
}

public sealed record KuaishouCloudConfigExport(byte[] Data, int AccountCount)
{
    public IReadOnlyList<KuaishouCloudConfigPdf> PDFs { get; init; } = [];
}

public sealed record KuaishouCloudConfigRestore(string Summary, Func<string> Apply);

public interface IKuaishouCloudConfigSection
{
    KuaishouCloudConfigExport? Export();
    KuaishouCloudConfigRestore PrepareRestore(byte[] data);
    Task<KuaishouCloudConfigRestore> PrepareRestoreAsync(byte[] data,
        Func<string, CancellationToken, Task<byte[]>> downloadPdf, CancellationToken ct) =>
        Task.FromResult(PrepareRestore(data));
}

public sealed record CloudConfigRestorePreparation(
    bool Ok, string Message, string Summary, Func<Task<TikTokConfigSyncResult>>? Apply = null);
