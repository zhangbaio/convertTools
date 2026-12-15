using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using ShortDrama.Infrastructure;
using ShortDrama.Infrastructure.Process;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouVideoMetadataTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly KuaishouPersonalProjectDataService _service = new(null!);
    private readonly PublishJob _job;
    private readonly KuaishouPersonalConfig _enabled = new() { VideoMetadataEnabled = true };

    public KuaishouVideoMetadataTests()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "短剧信息.txt"), "原剧名：旧名字\n新剧名：新剧名");
        _job = new PublishJob
        {
            AccountId = "sample", ProjectDirectory = _root.FullName,
            Platform = PublishPlatform.KuaishouPersonalRevenue, UseOriginalUploadVideos = true
        };
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData("mov")]
    [InlineData("mkv")]
    [InlineData("avi")]
    public async Task UpdatesInPlaceOnlyWhenEnabledAndReusesValidatedEpisodes(string extension)
    {
        var path = Path.Combine(_root.FullName, $"第1集.{extension}");
        await SampleAsync(path);
        var original = File.ReadAllBytes(path);
        await OpenAsync(new KuaishouPersonalConfig());
        await _service.ResolveForUploadAsync(_job, _enabled, CancellationToken.None);
        Assert.Equal(original, File.ReadAllBytes(path));

        var streams = await StreamHashesAsync(path);
        await OpenAsync(_enabled);
        await AssertTagsAsync(path, "新剧名 第1集");
        Assert.Equal(streams, await StreamHashesAsync(path));
        var modified = File.GetLastWriteTimeUtc(path);
        await OpenAsync(_enabled);
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task RotationAndBothAudioTracksSurviveRemux()
    {
        var input = Path.Combine(_root.FullName, "source.mp4");
        var path = Path.Combine(_root.FullName, "第1集.mp4");
        await SampleAsync(input);
        await RunAsync("ffmpeg", "-v", "error", "-display_rotation:v:0", "90", "-i", input,
            "-map", "0:v", "-map", "0:a", "-map", "0:a", "-c", "copy",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=zho", path);
        File.Delete(input);
        var hashes = await StreamHashesAsync(path);
        await OpenAsync(_enabled);
        var info = await RunAsync("ffprobe", "-v", "error", "-show_entries",
            "stream_tags=language:stream_side_data=rotation", "-of", "compact", path);
        Assert.Contains("rotation=90", info);
        Assert.Contains("language=eng", info);
        Assert.Contains("language=zho", info);
        Assert.Equal(hashes, await StreamHashesAsync(path));
    }

    [Fact]
    public async Task FormUsesOnlyTheSelectedDedupBatchAndProtectsPendingDrafts()
    {
        _job.Platform = PublishPlatform.KuaishouEnterpriseRevenue;
        _job.UseOriginalUploadVideos = false;
        var original = Path.Combine(_root.FullName, "第1集.mp4");
        await SampleAsync(original);
        var videos = _root.CreateSubdirectory("videos");
        var output = Path.Combine(videos.FullName, "第1集.mp4");
        File.Copy(original, output);
        var originalBytes = File.ReadAllBytes(original);
        var id = new string('B', 64);
        var manifest = new KuaishouSettlementEpisodeVideoService.DedupManifest(id,
            KuaishouSettlementEpisodeVideoService.BatchAccountKey(_job.AccountId), ["第1集.mp4"]);
        File.WriteAllText(Path.Combine(videos.FullName, ".validated.json"), JsonSerializer.Serialize(manifest));
        _job.PreparedUploadVideos = new PublishVideoBatch(id, [output]);
        await _service.PrepareFormVideosAsync(_job, _enabled, CancellationToken.None, null);
        await AssertTagsAsync(output, "新剧名 第1集");
        Assert.Equal(originalBytes, File.ReadAllBytes(original));
        var time = File.GetLastWriteTimeUtc(output);
        await OpenAsync(_enabled);
        Assert.Equal(time, File.GetLastWriteTimeUtc(output));
        await new KuaishouPersonalUploadStateStore().SaveAsync(_root.FullName,
            new KuaishouPersonalUploadState { NativeDraft = new() { CreationPending = true } }, default, _job.Platform);
        File.WriteAllText(Path.Combine(_root.FullName, "短剧信息.txt"), "新剧名：变更后");
        await OpenAsync(_enabled);
        Assert.Equal(time, File.GetLastWriteTimeUtc(output));
        await AssertTagsAsync(output, "新剧名 第1集");
    }

    [Fact]
    public async Task FailureKeepsSourceAndRetryResumesAtFailedEpisode()
    {
        var first = Path.Combine(_root.FullName, "第1集.mp4");
        var second = Path.Combine(_root.FullName, "第2集.mp4");
        await SampleAsync(first);
        File.WriteAllText(second, "broken");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(_enabled));
        Assert.Contains("第2集", error.Message);
        Assert.Equal("broken", File.ReadAllText(second));
        var time = File.GetLastWriteTimeUtc(first);
        await SampleAsync(second);
        var restarted = new KuaishouPersonalProjectDataService(null!);
        await restarted.PrepareFormVideosAsync(_job, _enabled, default, null);
        Assert.Equal(time, File.GetLastWriteTimeUtc(first));
        await AssertTagsAsync(second, "新剧名 第2集");
        File.WriteAllText(Path.Combine(_root.FullName, "短剧信息.txt"), "新剧名：修改后");
        await OpenAsync(_enabled);
        await AssertTagsAsync(first, "修改后 第1集");
        Assert.Empty(_root.GetFiles("*.tmp"));
    }

    [Fact]
    public async Task CancellationReleasesLockAndLegacyDraftRetainsOriginal()
    {
        var path = Path.Combine(_root.FullName, "第1集.mp4");
        await SampleAsync(path);
        var original = File.ReadAllBytes(path);
        using var cancel = new CancellationTokenSource();
        var interrupted = new KuaishouPersonalProjectDataService(null!, runWithVideoSlot: (process, ct) =>
        {
            cancel.Cancel();
            return process();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            interrupted.PrepareFormVideosAsync(_job, _enabled, cancel.Token, null));
        Assert.Empty(_root.GetFiles("*.tmp"));
        await new KuaishouPersonalUploadStateStore().SaveAsync(_root.FullName,
            new KuaishouPersonalUploadState { MiniSeriesId = "123" }, default, _job.Platform);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await OpenAsync(_enabled, timeout.Token);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    private async Task OpenAsync(KuaishouPersonalConfig config, CancellationToken ct = default)
    {
        var (_, lease) = await _service.OpenForUploadAsync(_job, config, ct);
        await lease.DisposeAsync();
    }

    private static async Task AssertTagsAsync(string path, string title)
    {
        var json = await RunAsync("ffprobe", "-v", "error", "-show_entries", "format_tags:stream_tags", "-of", "json", path);
        using var info = JsonDocument.Parse(json);
        var tags = info.RootElement.GetProperty("format").GetProperty("tags");
        Assert.Equal(title, tags.GetProperty("title").GetString());
        Assert.True(tags.TryGetProperty("creation_time", out _) || tags.TryGetProperty("date", out _));
        Assert.DoesNotContain("old-description", json);
    }

    private static Task<string> SampleAsync(string path) => RunAsync("ffmpeg", "-v", "error", "-y",
        "-f", "lavfi", "-i", "testsrc2=s=128x72:d=0.5", "-f", "lavfi", "-i", "sine=duration=0.5",
        "-c:v", "mpeg4", "-c:a", "aac", "-metadata", "title=old", "-metadata", "artist=old-description",
        "-metadata", "comment=old-description", "-metadata:s:v:0", "title=old-description", path);

    private static Task<string> StreamHashesAsync(string path) => RunAsync("ffmpeg", "-v", "error", "-i", path,
        "-map", "0", "-c", "copy", "-f", "streamhash", "-");

    private static async Task<string> RunAsync(string tool, params string[] arguments)
    {
        var result = await new ExternalProcessRunner().RunAsync(BundledToolResolver.TryResolveBinary(tool) ?? tool,
            arguments, null, CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.StandardError);
        return result.StandardOutput;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
