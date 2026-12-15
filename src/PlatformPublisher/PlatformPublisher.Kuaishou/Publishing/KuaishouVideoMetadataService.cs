using System.Globalization;
using System.Text.Json;
using PlatformPublisher.Persistence;
using ShortDrama.Infrastructure;
using ShortDrama.Infrastructure.Process;

namespace PlatformPublisher.Kuaishou.Publishing;

// The caller holds the workflow output lock through preparation and upload.
internal sealed class KuaishouVideoMetadataService(Func<Func<Task>, CancellationToken, Task>? runWithVideoSlot)
{
    private readonly ExternalProcessRunner _runner = new();
    private readonly ProjectStateDocumentStore _documents = new();
    private sealed record FileStamp(string Path, long Length, long Modified)
    {
        public static FileStamp Read(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"找不到有效的本地视频文件：{file.Name}");
            return new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        }
    }

    private sealed record Checkpoint(string Title, string Batch, DateTimeOffset Created, Dictionary<int, FileStamp> Completed);

    public async Task UpdateAsync(KuaishouPersonalProjectData data, string accountId,
        IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = "kuaishou_video_metadata_" + KuaishouSettlementEpisodeVideoService.BatchAccountKey(accountId);
        var checkpoint = _documents.Load<Checkpoint>(data.WorkflowDirectory, key);
        if (checkpoint?.Completed is null || checkpoint.Title != data.Title || checkpoint.Batch != data.VideoBatchIdentity)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            checkpoint = new(data.Title, data.VideoBatchIdentity, DateTimeOffset.FromUnixTimeSeconds(now), []);
        }

        var count = data.VideoPaths.Count;
        var updated = 0;
        for (var index = 0; index < count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var episode = index + 1;
            try
            {
                var source = FileStamp.Read(data.VideoPaths[index]);
                if (checkpoint.Completed.GetValueOrDefault(episode) == source)
                    continue;
                var title = $"{data.Title} 第{episode}集";
                progress?.Report($"正在修改视频元数据 {episode}/{count}，{title}");
                Task Rewrite() => RewriteAsync(source, title, checkpoint.Created, ct);
                if (runWithVideoSlot is null)
                    await Rewrite();
                else
                    await runWithVideoSlot(Rewrite, ct);
                checkpoint.Completed[episode] = FileStamp.Read(source.Path);
                _documents.Save(data.WorkflowDirectory, key, checkpoint);
                updated++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($"第{episode}集修改视频元数据失败：{ex.Message}", ex);
            }
        }
        progress?.Report($"视频元数据处理完成，共 {count} 集，更新 {updated} 集，复用 {count - updated} 集。");
    }

    private async Task RewriteAsync(FileStamp source, string title, DateTimeOffset created, CancellationToken ct)
    {
        var format = Path.GetExtension(source.Path).ToLowerInvariant() switch
        {
            ".mp4" => "mp4",
            ".mov" => "mov",
            ".mkv" => "matroska",
            ".avi" => "avi",
            _ => throw new InvalidOperationException("仅支持 MP4、MOV、MKV 和 AVI 文件。")
        };
        var before = await ProbeAsync(source.Path, ct);
        var temporary = Path.Combine(Path.GetDirectoryName(source.Path)!, $".ks-metadata-{Guid.NewGuid():N}.tmp");
        var time = created.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        List<string> arguments =
        [
            "-v", "error", "-nostdin", "-n", "-xerror", "-i", source.Path,
            "-map", "0", "-c", "copy", "-map_metadata", "-1", "-map_metadata:s", "-1", "-map_metadata:c", "-1",
            "-metadata", $"title={title}", "-metadata", $"creation_time={time}"
        ];
        // AVI stores the creation date in RIFF's ICRD field.
        if (format == "avi")
            arguments.AddRange(["-metadata", $"date={time}"]);
        foreach (var (index, language) in before.Languages)
            arguments.AddRange([$"-metadata:s:{index}", $"language={language}"]);
        arguments.AddRange(["-f", format, temporary]);
        try
        {
            await RunAsync("ffmpeg", arguments, ct);
            var after = await ProbeAsync(temporary, ct);
            if (after.Title != title || after.Created != created)
                throw new InvalidDataException("重封装后标题或创建时间校验失败。");
            if (!before.Streams.SequenceEqual(after.Streams) || Math.Abs(before.Duration - after.Duration) > 0.5)
                throw new InvalidDataException("重封装后音视频流或时长发生变化。");
            if (FileStamp.Read(source.Path) != source)
                throw new IOException("处理期间源文件已变化，请重新执行。");
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, source.Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private sealed record MediaInfo(string? Title, DateTimeOffset? Created, double Duration,
        IReadOnlyList<StreamInfo> Streams, Dictionary<int, string> Languages);

    private sealed record StreamInfo(string? Type, string? Codec, long Packets, string? Width, string? Height,
        string? Channels, string? SampleRate, string? Rotation);

    private async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct)
    {
        const string entries = "format=duration:format_tags=title,creation_time,date:" +
            "stream=index,codec_type,codec_name,width,height,channels,sample_rate,nb_read_packets:" +
            "stream_tags=language:stream_side_data=rotation";
        var json = await RunAsync("ffprobe", ["-v", "error", "-count_packets", "-show_entries", entries, "-of", "json", path], ct);
        using var document = JsonDocument.Parse(json);
        var format = document.RootElement.GetProperty("format");
        if (!double.TryParse(Field(format, "duration"), CultureInfo.InvariantCulture, out var duration) ||
            !double.IsFinite(duration) || duration <= 0)
            throw new InvalidDataException("视频时长无效。");
        format.TryGetProperty("tags", out var tags);
        var date = Field(tags, "creation_time") ?? Field(tags, "date");
        DateTimeOffset? created = DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var value) ? value : null;
        var streams = new List<StreamInfo>();
        var languages = new Dictionary<int, string>();
        foreach (var stream in document.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (stream.TryGetProperty("tags", out var streamTags) && Field(streamTags, "language") is { } language)
                languages[stream.GetProperty("index").GetInt32()] = language;
            var type = Field(stream, "codec_type");
            if (type is not ("video" or "audio"))
                continue;
            if (!long.TryParse(Field(stream, "nb_read_packets"), out var packets) || packets <= 0)
                throw new InvalidDataException("音视频流为空。");
            var rotation = stream.TryGetProperty("side_data_list", out var sideData)
                ? sideData.EnumerateArray().Select(item => Field(item, "rotation")).FirstOrDefault(angle => angle != null)
                : null;
            streams.Add(new(type, Field(stream, "codec_name"), packets, Field(stream, "width"), Field(stream, "height"),
                Field(stream, "channels"), Field(stream, "sample_rate"), rotation));
        }
        if (!streams.Any(stream => stream.Type == "video"))
            throw new InvalidDataException("文件没有视频流。");
        return new(Field(tags, "title"), created, duration, streams, languages);
    }

    private static string? Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) ? field.ToString() : null;

    private async Task<string> RunAsync(string tool, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var binary = BundledToolResolver.TryResolveBinary(tool) ?? throw new FileNotFoundException($"找不到 {tool}。");
        var result = await _runner.RunAsync(binary, arguments, null, ct);
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidDataException($"{tool} 处理失败，{result.StandardError.Trim()}");
        return result.StandardOutput;
    }
}
