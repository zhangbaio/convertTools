using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure;

namespace PlatformPublisher.Iqiyi.Publishing;

public sealed partial class IqiyiProjectImporter(IProjectInfoParser parser, IExternalProcessRunner processRunner)
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".avi", ".flv", ".wmv", ".webm"
    };

    public async Task<IqiyiSeriesProject> ImportAsync(
        string projectDirectory, string? videoDirectory, IProgress<string>? progress, CancellationToken cancellationToken,
        bool probeVideos = true)
    {
        var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
        if (!Directory.Exists(project))
            throw new DirectoryNotFoundException("找不到剧集项目目录。");
        var videos = ResolveVideoDirectory(project, videoDirectory);
        var infoLastWrite = InfoWriteTime(project);

        var errors = new List<string>();
        var warnings = new List<string>();
        var episodes = new List<IqiyiEpisode>();
        ProjectInfo? info = null;
        PosterProjectInfo? metadata = null;
        try
        {
            info = await parser.ParseAsync(project, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            warnings.Add($"部分项目资料需要手工补充。{ex.Message}");
            try { metadata = await parser.ParsePosterAsync(project, cancellationToken); }
            catch (InvalidOperationException) { }
        }
        catch (FileNotFoundException)
        {
            warnings.Add("未找到短剧信息.txt，剧名取自目录，请补充简介。");
        }

        var ffprobe = probeVideos ? BundledToolResolver.TryResolveBinary("ffprobe") ?? "ffprobe" : "";
        var probeAvailable = probeVideos;
        var paths = EnumerateEpisodes(videos)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(path);
            var match = ChineseEpisode().Match(name);
            if (!match.Success)
                match = NumericEpisode().Match(name);
            if (!int.TryParse(match.Groups[1].Value, out var number) || number is < 1 or > 9999)
            {
                errors.Add($"无法识别集号：{Path.GetFileName(path)}。请使用「第01集」或「EP01」等命名。");
                continue;
            }

            var file = new FileInfo(path);
            var size = file.Length;
            var lastWrite = file.LastWriteTimeUtc;
            double? seconds = null;
            if (size == 0)
                errors.Add($"第 {number} 集是空文件。");
            else if (probeAvailable)
            {
                progress?.Report($"正在检查 {file.Name}…");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    var result = await processRunner.RunAsync(ffprobe,
                        ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_type:format=duration",
                            "-of", "default=noprint_wrappers=1", path], videos, timeout.Token);
                    var lines = result.StandardOutput.Split('\n', StringSplitOptions.TrimEntries);
                    var duration = lines.FirstOrDefault(line => line.StartsWith("duration=", StringComparison.Ordinal));
                    if (result.ExitCode == 0 && lines.Contains("codec_type=video")
                        && duration is not null && double.TryParse(duration.AsSpan("duration=".Length),
                            NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                        && double.IsFinite(parsed) && parsed is > 0 and < 8640000)
                        seconds = parsed;
                    else
                        errors.Add($"第 {number} 集无法读出有效视频轨和时长。");
                }
                catch (Win32Exception)
                {
                    probeAvailable = false;
                    warnings.Add("无法启动 ffprobe，已检查文件和集号。请在上传前核对视频能否播放。");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    errors.Add($"第 {number} 集媒体检查超时。");
                }
            }
            episodes.Add(new(number, path, size, lastWrite, seconds));
        }

        foreach (var duplicate in episodes.GroupBy(episode => episode.Number).Where(group => group.Count() > 1))
            errors.Add($"第 {duplicate.Key} 集有重复文件。");
        if (episodes.Count == 0)
            errors.Add("所选目录中没有可识别的分集视频。");
        var numbers = episodes.Select(episode => episode.Number).ToHashSet();
        var declaredCount = info is not null && File.Exists(info.SourceFilePath) ? info.EpisodeCount : 0;
        var expected = Math.Max(declaredCount, numbers.DefaultIfEmpty(0).Max());
        var missing = Enumerable.Range(1, Math.Min(expected, 9999)).Where(number => !numbers.Contains(number)).Take(13).ToArray();
        if (missing.Length > 0)
            errors.Add($"缺少分集：{string.Join("、", missing.Take(12))}{(missing.Length > 12 ? " 等" : "")}。");
        if (declaredCount > 0 && expected != declaredCount)
            errors.Add($"分集超出短剧信息声明的 {declaredCount} 集，请核对。");
        if (expected > 9999)
            errors.Add("项目声明的集数超出可识别范围。");

        var poster = new[] { "海报图片.jpg", "海报图片.png", "cover.jpg", "cover.png", "poster.jpg", "poster.png" }
            .Select(name => Path.Combine(project, name)).FirstOrDefault(File.Exists) ?? "";
        return new(project, videos, info?.Title ?? metadata?.Title ?? Path.GetFileName(project),
            info?.Synopsis ?? metadata?.Synopsis ?? "", info?.Tagline ?? metadata?.Tagline ?? "", info?.Tags ?? "",
            info?.CompanyName ?? "", expected, poster, episodes.OrderBy(episode => episode.Number).ToArray(), errors, warnings,
            info?.OriginalTitle ?? metadata?.OriginalTitle ?? "", infoLastWrite);
    }

    internal static bool IsCurrent(IqiyiSeriesProject report, string? videoDirectory)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (report.Errors.Count != 0 || report.Episodes.Count == 0 ||
                !string.Equals(report.VideoDirectory, ResolveVideoDirectory(report.Directory, videoDirectory), comparison) ||
                (report.InfoLastWriteUtc is { } checkedAt && checkedAt != InfoWriteTime(report.Directory)))
                return false;
            var files = EnumerateEpisodes(report.VideoDirectory).ToHashSet(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            return files.Count == report.Episodes.Count && report.Episodes.All(episode =>
            {
                if (!files.Contains(episode.Path))
                    return false;
                var file = new FileInfo(episode.Path);
                return file.Exists && file.Length == episode.Size && file.LastWriteTimeUtc == episode.LastWriteUtc;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IEnumerable<string> EnumerateEpisodes(string directory) => Directory.EnumerateFiles(directory)
        .Where(path => VideoExtensions.Contains(Path.GetExtension(path))
            && !TrailerName().IsMatch(Path.GetFileNameWithoutExtension(path)));

    private static string ResolveVideoDirectory(string project, string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
            return Path.GetFullPath(explicitDirectory);
        var expected = Path.Combine(project, "videos");
        return Directory.Exists(expected) ? expected : project;
    }

    private static DateTime InfoWriteTime(string directory)
    {
        var path = Path.Combine(directory, "短剧信息.txt");
        return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
    }

    [GeneratedRegex(@"第\s*(\d{1,4})\s*集", RegexOptions.CultureInvariant)]
    private static partial Regex ChineseEpisode();

    [GeneratedRegex(@"(?:^|[\s._-])(?:ep(?:isode)?[\s._-]*)?(\d{1,4})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumericEpisode();

    [GeneratedRegex(@"^(?:预告|花絮|trailer|teaser)$|(?:[\s._-](?:预告|花絮|trailer|teaser))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailerName();
}
