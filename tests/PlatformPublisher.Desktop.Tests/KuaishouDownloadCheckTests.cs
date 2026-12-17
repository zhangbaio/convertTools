using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouDownloadCheckTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ks-episodes-");

    private PublishJob NewJob(PublishPlatform platform, string selection = "all")
    {
        File.WriteAllText(Path.Combine(_root.FullName, "shortdrama-project.json"),
            JsonSerializer.Serialize(new { episodeCount = 46, episodes = selection, bookId = "test" }));
        var job = new PublishJob { Platform = platform, ProjectDirectory = _root.FullName };
        KuaishouDownloadCheck.Initialize(job);
        return JsonSerializer.Deserialize<PublishJob>(JsonSerializer.Serialize(job))!;
    }

    private void WriteEpisode(int number) =>
        File.WriteAllBytes(Path.Combine(_root.FullName, $"第{number}集.mp4"), [1]);

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue)]
    public async Task Resume_uses_saved_total_and_repairs_only_missing_or_invalid_episodes(PublishPlatform platform)
    {
        var job = NewJob(platform);
        for (var i = 1; i <= 30; i++)
            if (i != 26) WriteEpisode(i);
        File.WriteAllText(Path.Combine(_root.FullName, "shortdrama-project.json"), """{"episodeCount":29}""");
        var artifacts = KuaishouArtifactColumnStatusReader.Read(_root.FullName, false);
        Assert.False(MainWindowViewModel.IsPreparedKuaishouStep(job, artifacts, "download", "download"));
        Assert.Equal(17, KuaishouDownloadCheck.Inspect(job).Missing.Length);
        var attempts = 0;
        await KuaishouDownloadCheck.ValidateAsync(job,
            (path, _) => Task.FromResult(attempts > 0 || Path.GetFileName(path) != "第5集.mp4"),
            (numbers, _) =>
            {
                attempts++;
                Assert.Equal(new[] { 5, 26 }.Concat(Enumerable.Range(31, 16)), numbers);
                foreach (var n in numbers) WriteEpisode(n);
                return Task.CompletedTask;
            }, _ => { }, CancellationToken.None);
        Assert.Equal(1, attempts);
        Assert.True(KuaishouDownloadCheck.Inspect(job).Complete);
        File.Delete(Path.Combine(_root.FullName, "第46集.mp4"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouDownloadCheck.ValidateAsync(job, (_, _) => Task.FromResult(true), null, _ => { }, CancellationToken.None));
        Assert.Contains("第46集", error.Message);
    }

    [Fact]
    public async Task Authorization_failure_stops_repairs_without_losing_the_original_error()
    {
        var job = NewJob(PublishPlatform.KuaishouPersonalRevenue);
        var calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouDownloadCheck.ValidateAsync(job, (_, _) => Task.FromResult(true), (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("红果短剧下载器视频解析失败：授权过期/版本过低");
            }, _ => { }, CancellationToken.None));
        Assert.Equal(1, calls);
        Assert.Contains("授权过期", error.Message);
    }

    [Fact]
    public async Task Explicit_selection_retries_three_times_and_rechecks_after_each_attempt()
    {
        var job = NewJob(PublishPlatform.KuaishouEnterpriseRevenue, "2-3,6");
        WriteEpisode(2);
        var calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouDownloadCheck.ValidateAsync(job, (_, _) => Task.FromResult(true), (numbers, _) =>
            {
                Assert.Equal(calls++ == 0 ? new[] { 3, 6 } : new[] { 6 }, numbers);
                WriteEpisode(3);
                return Task.CompletedTask;
            }, _ => { }, CancellationToken.None));
        Assert.Contains("第6集", error.Message);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Cancellation_stops_repair_and_old_jobs_keep_the_legacy_rule()
    {
        var job = NewJob(PublishPlatform.KuaishouPersonalRevenue);
        WriteEpisode(1);
        var old = JsonSerializer.Deserialize<PublishJob>("{}")!;
        Assert.Null(old.KuaishouExpectedEpisodes);
        Assert.True(MainWindowViewModel.IsPreparedKuaishouStep(old,
            KuaishouArtifactColumnStatusReader.Read(_root.FullName, false), "download", "download"));
        using var stop = new CancellationTokenSource();
        var attempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KuaishouDownloadCheck.ValidateAsync(job, (_, _) => Task.FromResult(true), (_, _) =>
            {
                attempts++;
                stop.Cancel();
                return Task.CompletedTask;
            }, _ => { }, stop.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Duplicate_empty_and_unfinished_episodes_do_not_satisfy_the_plan()
    {
        var job = NewJob(PublishPlatform.KuaishouPersonalRevenue, "1-3");
        WriteEpisode(1);
        File.WriteAllBytes(Path.Combine(_root.FullName, "第2集.mp4"), []);
        File.WriteAllBytes(Path.Combine(_root.FullName, "第3集.mp4.part"), [1]);
        Assert.Equal(new[] { 2, 3 }, KuaishouDownloadCheck.Inspect(job).Missing);
        File.WriteAllBytes(Path.Combine(_root.FullName, "第1集副本.mp4"), [1]);
        Assert.Contains("集号重复", KuaishouDownloadCheck.Inspect(job).Error);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
