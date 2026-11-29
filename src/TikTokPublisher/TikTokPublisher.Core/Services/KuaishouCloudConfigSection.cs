namespace TikTokPublisher.Core.Services;

public sealed record KuaishouCloudConfigExport(byte[] Data, int AccountCount);

public sealed record KuaishouCloudConfigRestore(string Summary, Func<string> Apply);

public interface IKuaishouCloudConfigSection
{
    KuaishouCloudConfigExport? Export();
    KuaishouCloudConfigRestore PrepareRestore(byte[] data);
}

public sealed record CloudConfigRestorePreparation(
    bool Ok, string Message, string Summary, Func<Task<TikTokConfigSyncResult>>? Apply = null);
