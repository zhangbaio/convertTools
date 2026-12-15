using System.Text.Json;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed partial class KuaishouOnlineSeriesService
{
    public async Task ReplaceEpisodeAsync(KuaishouOnlineSeries series, KuaishouOnlineEpisode episode, string path,
        IProgress<string> progress, CancellationToken ct)
    {
        if (!series.Rejected || !series.Editable || !long.TryParse(episode.Id, out var episodeId) || episodeId <= 0 ||
            !long.TryParse(episode.VideoId, out var videoId) || videoId <= 0 ||
            !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) || new FileInfo(path).Length == 0)
            throw new InvalidOperationException("请核对可编辑剧集、原视频 ID 及修正后的 MP4。");

        using var gateway = await Shelf.OpenAsync(ct);
        var client = new KuaishouNativeDraftClient(gateway);
        var id = long.Parse(series.Id);
        async Task<KuaishouNativeEpisode[]> ReadAsync()
        {
            var data = await PostAsync(gateway, KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath,
                JsonSerializer.Serialize(new { seriesIdList = new[] { id }, pageQueryParam = new { pageIndex = 1, pageSize = 5 } }), ct);
            var current = Field(data, "data").EnumerateArray().Select(Parse).Single(x => x.Id == series.Id);
            current = await ReadReasonAsync(gateway, current, ct);
            if (current.Reason.Length == 0 || !current.Rejected || !current.Editable || current.Title != series.Title || current.Reason != series.Reason)
                throw new InvalidOperationException("剧集状态已变化，请刷新。");
            var episodes = (await client.ReadEpisodesAsync(id, ct)).ToArray();
            KuaishouNativeDraftUpload.CheckLayout(episodes, episodes.Length);
            if (episodes.Any(x => x.ResourceId <= 0 || x.CoverKey.Length == 0 || x.Title.Length == 0))
                throw new InvalidOperationException("分集资料不完整，为保留原有内容已停止补传。");
            return episodes;
        }

        var layout = await ReadAsync();
        var index = Array.FindIndex(layout, x => x.Id == episodeId && x.ResourceId == videoId);
        if (index < 0) throw new InvalidOperationException("原视频已变化，请刷新详情。");
        var resource = await client.UploadEpisodeAsync(id, path, layout[index].Number, layout.Length, null,
            _ => Task.CompletedTask, progress, ct);
        if (!layout.SequenceEqual(await ReadAsync()))
            throw new InvalidOperationException("上传期间分集信息已变化，未写入。");
        layout[index] = layout[index] with { ResourceId = resource };
        await KuaishouNativeDraftUpload.SaveAndConfirmEpisodesAsync(client, id, layout, true, progress, ct, true);
    }
}
