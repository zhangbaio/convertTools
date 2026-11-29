using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TikTokPublisher.Ui.Services.TikTok;

public static partial class TikTokApiUploadService
{
    /// <summary>Records a committed video before attempting to attach it to the draft.</summary>
    internal sealed class EpisodeUploadCheckpoint
    {
        private readonly string _directory;

        public EpisodeUploadCheckpoint(string workflowDirectory, string accountId, string site, string seriesId)
        {
            var scope = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { accountId, site, seriesId }))));
            _directory = Path.Combine(Path.GetFullPath(workflowDirectory), ".tiktok-episode-upload", scope);
        }

        public sealed record SourceStamp(string Path, long Length, long ModifiedUtcTicks)
        {
            public static SourceStamp? Read(string path)
            {
                var info = new FileInfo(path);
                return info.Exists ? new(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks) : null;
            }
        }

        private sealed record Entry(SourceStamp Source, CommittedVideo Video);

        public CommittedVideo? Load(int episode, SourceStamp? source)
        {
            if (source is null)
                return null;
            try
            {
                using var stream = File.OpenRead(GetPath(episode));
                var saved = JsonSerializer.Deserialize<Entry>(stream);
                return saved is not null && saved.Source == source && saved.Video is { } video && !string.IsNullOrWhiteSpace(video.Vid)
                    ? video
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        public void Save(int episode, SourceStamp? source, CommittedVideo video)
        {
            if (source is null || SourceStamp.Read(source.Path) != source)
                return;

            Directory.CreateDirectory(_directory);
            var target = GetPath(episode);
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new Entry(source, video)));
                File.Move(temporary, target, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        private string GetPath(int episode) => Path.Combine(_directory, $"episode-{episode}.json");
    }
}
