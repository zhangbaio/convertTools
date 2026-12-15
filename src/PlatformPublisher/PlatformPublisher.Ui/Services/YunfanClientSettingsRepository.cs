using System.Text.Json.Nodes;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

public sealed class YunfanClientSettingsRepository : IClientSettingsRepository
{
    private readonly JsonSettingStore _documents;

    private static readonly object SharedGate = new();
    private static YunfanClientSettingsRepository? _shared;

    public static YunfanClientSettingsRepository Shared
    {
        get
        {
            lock (SharedGate)
            {
                var path = Path.GetFullPath(PlatformPublisherPaths.SettingsDatabasePath);
                if (_shared?.DatabasePath != path)
                    _shared = new(new PlatformDatabase(path));
                return _shared;
            }
        }
    }

    public YunfanClientSettingsRepository(PlatformDatabase database)
    {
        DatabasePath = database.Path;
        _documents = new JsonSettingStore(database);
    }

    public string DatabasePath { get; }

    public string WorkspaceDatabasePath(string? workspacePath) => "";

    public ClientSettings Load() => ClientSettingsPolicy.Decode(
        _documents.TryLoad<JsonObject>(ClientSettingsPolicy.SettingsKey, out var raw) ? raw : null);

    public void Save(ClientSettings settings) =>
        _documents.UpdateObject(ClientSettingsPolicy.SettingsKey, raw => ClientSettingsPolicy.Merge(raw, settings));

    public void Update(Action<ClientSettings> update) => _documents.UpdateObject(ClientSettingsPolicy.SettingsKey, raw =>
    {
        var settings = ClientSettingsPolicy.Decode(raw);
        update(settings);
        ClientSettingsPolicy.Merge(raw, settings);
    });
}
