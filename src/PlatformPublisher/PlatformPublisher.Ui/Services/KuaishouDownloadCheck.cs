using System.Text.Json;
using System.Text.RegularExpressions;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using ShortDrama.Infrastructure.Automation;

namespace PlatformPublisher.Desktop.Services;

internal static class KuaishouDownloadCheck
{
    public static void Initialize(PublishJob job)
    {
        if (job.Kind != PublishJobKind.Series ||
            job.Platform is not (PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue))
            return;

        var directories = KuaishouArtifactColumnStatusReader.ResolveDirectories(job.ProjectDirectory);
        job.KuaishouExpectedEpisodes = ReadExpected(directories.SourceDirectory, directories.WorkflowDirectory);
    }

    private static int[] ReadExpected(string source, string workflow)
    {
        foreach (var directory in new[] { source, workflow })
        {
            var path = Path.Combine(directory, "shortdrama-project.json");
            if (!File.Exists(path)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var metadata = document.RootElement;
                if (metadata.ValueKind != JsonValueKind.Object) continue;
                var selection = metadata.TryGetProperty("episodes", out var selected) ? selected.ToString().Trim() : "";
                if (selection.Length > 0 && !selection.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Regex.IsMatch(selection, @"^[0-9 ,\-]+$") ||
                        Regex.Matches(selection, @"[0-9]+").Any(m => !int.TryParse(m.Value, out var n) || n is < 1 or > 10000))
                        return [];
                    return DramaSourceRouter.ParseEpisodeSelection(selection)?.Order().ToArray() ?? [];
                }

                foreach (var key in new[] { "expectedEpisodeTotal", "episodeCount", "episode_count", "totalEpisodes", "total_episodes" })
                    if (metadata.TryGetProperty(key, out var field) && int.TryParse(field.ToString(), out var count) && count > 0)
                        return count <= 10000 ? Enumerable.Range(1, count).ToArray() : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                continue;
            }
        }

        // A successful full-list lookup can supply the total for a title added before its count was known.
        var manifest = Path.Combine(source, ".weixin-channel-download-state.json");
        if (!File.Exists(manifest)) return [];
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("episodes", out var range) &&
                range.ToString().Equals("all", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("episode_mappings", out var mappings) && mappings.ValueKind == JsonValueKind.Array &&
                mappings.GetArrayLength() is > 0 and <= 10000)
                return Enumerable.Range(1, mappings.GetArrayLength()).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
        return [];
    }

    internal sealed record Inspection(Dictionary<int, string> Files, int[] Missing, string? Error)
    {
        public bool Complete => Error is null && Missing.Length == 0;
        public string Detail => Error ?? (Complete ? $"已完成 {Files.Count}/{Files.Count}" :
            $"缺少 {Missing.Length} 集：{KuaishouFailedEpisodeRepair.FormatEpisodes(Missing)}");
    }

    public static Inspection Inspect(int[] expected, IReadOnlyList<string> videos, bool local)
    {
        var files = new Dictionary<int, string>();
        if (expected.Length == 0)
            return new(files, [], "无法确认预期集数，请核对项目资料。");

        var numbers = videos.Select(path => KuaishouSettlementEpisodeVideoService.SettlementEpisode(
            Path.GetFileNameWithoutExtension(path))).ToArray();
        var unnumbered = local && numbers.All(number => number is null);
        for (var i = 0; i < videos.Count; i++)
        {
            var number = unnumbered ? i + 1 : numbers[i];
            if (number is null)
                return new(files, [], $"无法识别视频集号：{Path.GetFileName(videos[i])}");
            if (!files.TryAdd(number.Value, videos[i]))
                return new(files, [], $"集号重复：第{number}集。");
        }

        var missing = expected.Where(n => !files.TryGetValue(n, out var file) || new FileInfo(file).Length == 0).ToArray();
        var extra = files.Keys.Except(expected).Order().ToArray();
        if (extra.Length > 0)
            return new(files, missing, $"发现所选范围外的视频：{KuaishouFailedEpisodeRepair.FormatEpisodes(extra)}。");
        return new(files, missing, null);
    }

    public static Inspection Inspect(PublishJob job)
    {
        var dirs = KuaishouArtifactColumnStatusReader.ResolveDirectories(job.ProjectDirectory);
        return Inspect(job.KuaishouExpectedEpisodes!,
            KuaishouDownloadPolicy.ListVideosForPlaybackCheck(dirs.SourceDirectory, dirs.WorkflowDirectory),
            KuaishouDownloadPolicy.ShouldSkip(job.ProjectDirectory));
    }

    public static async Task ValidateAsync(PublishJob job, Func<string, CancellationToken, Task<bool>> playable,
        Func<int[], CancellationToken, Task>? repair, Action<string> log, CancellationToken ct)
    {
        if (job.KuaishouExpectedEpisodes is { Length: 0 })
            Initialize(job);
        var verified = new HashSet<(string Path, long Length, DateTime Written)>();
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var result = Inspect(job);
            if (result.Error is not null)
                throw new InvalidOperationException(result.Error);

            var pending = result.Missing.ToHashSet();
            foreach (var (number, path) in result.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (pending.Contains(number)) continue;
                var file = new FileInfo(path);
                var key = (path, file.Length, file.LastWriteTimeUtc);
                if (verified.Contains(key)) continue;
                if (await playable(path, ct))
                    verified.Add(key);
                else
                    pending.Add(number);
            }

            ct.ThrowIfCancellationRequested();
            if (pending.Count == 0)
            {
                log($"下载完整性校验通过，{result.Files.Count}/{job.KuaishouExpectedEpisodes!.Length} 集。");
                return;
            }

            var episodes = pending.Order().ToArray();
            var reason = $"缺失或无法播放 {episodes.Length} 集：{KuaishouFailedEpisodeRepair.FormatEpisodes(episodes)}。";
            if (repair is null || attempt == 3)
                throw new InvalidOperationException(reason + (repair is null ? "请补齐视频后重试。" : "已补下载 3 次，仍未通过校验。"));

            log($"{reason}开始第 {attempt + 1}/3 次补下载。");
            try
            {
                await repair(episodes, ct);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException
                && ex is not ShortDrama.Core.Models.DramaDownloadRateLimitException
                && !ShortDrama.Infrastructure.Automation.PlayletDramaClient.IsAuthorizationFailure(ex.Message))
            {
                log($"补下载失败：{ex.Message}");
            }
        }
    }
}
