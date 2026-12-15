using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed record KuaishouNativeCoverKeys(string Series, string Poster, string Episode);

internal static class KuaishouNativeCovers
{
    public static async Task<KuaishouNativeCoverKeys> UploadAsync(KuaishouNativeDraftClient client,
        KuaishouPersonalProjectData data, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("kuaishou-native-cover-");
        try
        {
            var series = Path.Combine(directory.FullName, "短剧封面.jpg");
            var poster = Path.Combine(directory.FullName, "宣传海报.jpg");
            var episode = Path.Combine(directory.FullName, "共享单集封面.jpg");
            var posterSource = FindProjectCover(data.WorkflowDirectory, "快手宣传海报") ?? data.VerticalCoverPath;
            var episodeSource = FindProjectCover(data.WorkflowDirectory, "快手共享单集封面") ?? data.VerticalCoverPath;
            await KuaishouPersonalPreparationService.EnsureCoverAsync(data.HorizontalCoverPath, series,
                672, 420, overwrite: false, cancellationToken);
            await CreateSquarePosterAsync(posterSource, poster, cancellationToken);
            await KuaishouPersonalPreparationService.EnsureCoverAsync(episodeSource, episode,
                900, 1200, overwrite: false, cancellationToken);

            const int imageLimit = 5 * 1024 * 1024;
            const int episodeLimit = 10 * 1024 * 1024;
            return new(
                await client.UploadImageAsync(series, "整剧封面", imageLimit, cancellationToken),
                await client.UploadImageAsync(poster, "宣传海报", imageLimit, cancellationToken),
                await client.UploadImageAsync(episode, "共享单集封面", episodeLimit, cancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static async Task CreateSquarePosterAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var size = new Size(672, 672);
        using var source = await Image.LoadAsync(sourcePath, cancellationToken);
        if (source.Width == source.Height)
        {
            source.Mutate(context => context.Resize(size));
            await source.SaveAsJpegAsync(outputPath, new JpegEncoder { Quality = 92 }, cancellationToken);
            return;
        }

        using var backdrop = source.Clone(context => context.Resize(new ResizeOptions
        {
            Size = size, Mode = ResizeMode.Crop,
        }).GaussianBlur(24));
        source.Mutate(context => context.Resize(new ResizeOptions { Size = size, Mode = ResizeMode.Max }));
        var position = new Point((size.Width - source.Width) / 2, (size.Height - source.Height) / 2);
        backdrop.Mutate(context => context.DrawImage(source, position, 1f));
        await backdrop.SaveAsJpegAsync(outputPath, new JpegEncoder { Quality = 92 }, cancellationToken);
    }

    private static string? FindProjectCover(string workflow, string name) =>
        new[] { ".jpg", ".png", ".jpeg" }.Select(extension => Path.Combine(workflow, name + extension)).FirstOrDefault(File.Exists);
}
