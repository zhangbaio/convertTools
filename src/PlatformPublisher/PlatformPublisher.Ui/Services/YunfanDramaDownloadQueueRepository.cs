using System.Text.Json;
using System.Text.Json.Nodes;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Drama;

namespace PlatformPublisher.Desktop.Services;

public sealed class YunfanDramaDownloadQueueRepository(PlatformDatabase database) : IDramaDownloadQueueRepository
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly JsonSettingStore _store = new(database);

    public DramaDownloadQueueState Load()
    {
        var state = _store.Load(DramaDownloadQueueState.SettingKey, () => new DramaDownloadQueueState());
        DramaDownloadQueueStore.Normalize(state);
        return state;
    }

    public void Save(DramaDownloadQueueState state)
    {
        DramaDownloadQueueStore.Normalize(state);
        var document = JsonSerializer.SerializeToNode(state, Options)!.AsObject();
        _store.UpdateObject(DramaDownloadQueueState.SettingKey, raw =>
        {
            raw.Clear();
            foreach (var field in document)
                raw[field.Key] = field.Value?.DeepClone();
        });
    }
}
