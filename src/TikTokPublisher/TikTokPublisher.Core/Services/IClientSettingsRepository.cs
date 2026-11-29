using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

/// <summary>Supplies the host's settings to reusable views and download adapters.</summary>
public interface IClientSettingsRepository
{
    string DatabasePath { get; }
    string WorkspaceDatabasePath(string? workspacePath);
    ClientSettings Load();
    void Save(ClientSettings settings);
    void Update(Action<ClientSettings> update);
}

public sealed class TikTokClientSettingsRepository(string? databasePath = null) : IClientSettingsRepository
{
    private readonly string? _databasePath = string.IsNullOrWhiteSpace(databasePath) ? null : Path.GetFullPath(databasePath);

    public string DatabasePath => _databasePath ?? ClientSettingsStore.MainDatabasePath;
    public string WorkspaceDatabasePath(string? workspacePath) => ClientSettingsStore.WorkspaceDatabasePath(workspacePath);
    public ClientSettings Load() => ClientSettingsStore.Load(_databasePath);
    public void Save(ClientSettings settings) => ClientSettingsStore.Save(settings, _databasePath);

    public void Update(Action<ClientSettings> update) => ClientSettingsStore.Update(update, _databasePath);
}

public static class ClientSettingsRepositoryExtensions
{
    public static void PatchPikachuRuntimeFields(this IClientSettingsRepository repository, string? fanqieCookie, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(fanqieCookie) && string.IsNullOrWhiteSpace(deviceId))
            return;
        repository.Update(settings =>
        {
            if (!string.IsNullOrWhiteSpace(fanqieCookie))
                settings.PikachuFanqieCookie = ClientSettingsPolicy.NormalizePikachuFanqieCookie(fanqieCookie);
            if (!string.IsNullOrWhiteSpace(deviceId))
                settings.PikachuDeviceId = deviceId.Trim().ToUpperInvariant();
        });
    }

    public static void PatchHongguoAppPlaybackIdentity(this IClientSettingsRepository repository, string deviceId, string installId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(installId))
            return;
        repository.Update(settings =>
        {
            settings.HongguoAppDeviceId = deviceId.Trim();
            settings.HongguoAppInstallId = installId.Trim();
        });
    }
}
