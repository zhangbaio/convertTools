using Microsoft.Extensions.Logging.Abstractions;
using ShortDrama.Infrastructure.Files;
using ShortDrama.Infrastructure.Networking;
using ShortDrama.Infrastructure.Parsing;
using ShortDrama.Infrastructure.Process;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace PlatformPublisher.Iqiyi.Publishing;

public sealed partial class IqiyiAiService
{
    private const int PortraitWidth = 1200;
    private const int PortraitHeight = 1600;
    private const int LandscapeWidth = 1920;
    private const int LandscapeHeight = 1080;

    public async Task<IqiyiAiPosterDraft> GeneratePostersAsync(IqiyiQueueItem item, IqiyiAiSnapshot settings, string outputRoot,
        IProgress<string>? progress, CancellationToken ct)
    {
        var (model, key) = RequireModel(settings.ImageModel, image: true);
        var title = item.Fields.Title.Trim();
        if (title.Length == 0)
            throw new InvalidOperationException("请先确定发布剧名。");
        var source = SourcePoster(item);
        Directory.CreateDirectory(outputRoot);
        var name = Guid.NewGuid().ToString("N");
        var staging = Directory.CreateDirectory(Path.Combine(outputRoot, $".{name}.tmp")).FullName;
        var output = Path.Combine(outputRoot, name);
        const string portraitName = "爱奇艺竖版.jpg";
        const string landscapeName = "爱奇艺横版.jpg";
        try
        {
            using var defaultClient = client is null ? DefaultNetworkHttp.CreateClient(TimeSpan.FromMinutes(5)) : null;
            var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ImageProvider"] = "doubao", ["ImageModelId"] = model.Model, ["ImageModelApiKey"] = key,
                ["ImageModelEndpoint"] = model.Endpoint, ["ImageEditModelId"] = model.Model,
                ["ImageEditApiKey"] = key, ["ImageEditEndpoint"] = model.Endpoint, ["ImageEditPath"] = "/images/generations",
                ["ImageQuality"] = "2K"
            };
            var renamer = new PosterRenamer(new TxtProjectInfoParser(), new ExternalProcessRunner(),
                client ?? defaultClient!, NullLogger<PosterRenamer>.Instance, config);
            void Log(string message) => progress?.Report(message.Replace(key, "[API Key]", StringComparison.Ordinal));

            var fixedTitle = settings.Options.PosterMode == IqiyiPosterMode.FixedTitle;
            var portraitPrompt = settings.Options.PortraitPrompt.Replace("{title}", fixedTitle ? "" : title, StringComparison.Ordinal) +
                (fixedTitle ? "\n输出 3:4 无字底图，底部预留标题区。"
                    : $"\n输出 3:4 竖版海报，只写一次标题「{title}」，使用清晰字体，字形和用字必须正确。");
            progress?.Report("正在生成 3:4 竖版海报…");
            var bytes = await renamer.EditFullPosterAsync(source, portraitPrompt, portraitPrompt, "1776x2368", Log, ct);
            var artwork = Path.Combine(staging, "portrait-base.png");
            using (var image = Image.Load<Rgba32>(bytes))
            {
                if (image.Width >= image.Height)
                    throw new InvalidOperationException("模型未返回竖版画面。");
                image.Mutate(context => context.Resize(new ResizeOptions
                {
                    Size = new(PortraitWidth, PortraitHeight), Mode = ResizeMode.Crop
                }));
                await image.SaveAsPngAsync(artwork, ct);
            }
            var portrait = Path.Combine(staging, portraitName);
            if (fixedTitle)
                PosterRenamer.DrawLowerTitle(artwork, portrait, title);
            else
            {
                using var image = await Image.LoadAsync(artwork, ct);
                await image.SaveAsJpegAsync(portrait, new JpegEncoder { Quality = 95 }, ct);
            }

            progress?.Report("正在扩展 16:9 横版海报…");
            var landscape = Path.Combine(staging, landscapeName);
            var canvas = Path.Combine(staging, "outpaint-input.png");
            using var centered = await Image.LoadAsync<Rgba32>(portrait, ct);
            var centerWidth = LandscapeHeight * PortraitWidth / PortraitHeight;
            centered.Mutate(context => context.Resize(centerWidth, LandscapeHeight));
            var offset = new Point((LandscapeWidth - centerWidth) / 2, 0);
            using (var seed = new Image<Rgba32>(LandscapeWidth, LandscapeHeight, new Rgba32(128, 128, 128)))
            {
                seed.Mutate(context => context.DrawImage(centered, offset, 1f));
                await seed.SaveAsPngAsync(canvas, ct);
            }
            var landscapePrompt = settings.Options.LandscapePrompt.Replace("{title}", title, StringComparison.Ordinal) +
                "\n输出 16:9 横版，只补全两侧灰色区域，中央输入内容保持原样。";
            var extended = await renamer.EditFullPosterAsync(canvas, landscapePrompt, landscapePrompt, "2880x1620", Log, ct);
            using (var background = Image.Load<Rgba32>(extended))
            {
                if (background.Width <= background.Height)
                    throw new InvalidOperationException("模型未返回横版画面。");
                background.Mutate(context => context.Resize(LandscapeWidth, LandscapeHeight).DrawImage(centered, offset, 1f));
                await background.SaveAsJpegAsync(landscape, new JpegEncoder { Quality = 95 }, ct);
            }
            File.Delete(artwork);
            File.Delete(canvas);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, output);
            return new(Path.Combine(output, portraitName), Path.Combine(output, landscapeName), source, title);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("无法连接 AI 图片服务，请检查模型接口或网络。", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex.Message.Contains(key, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(ex.Message.Replace(key, "[API Key]", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static string SourcePoster(IqiyiQueueItem item)
    {
        var original = item.AiPoster is { } prior && item.Materials.PortraitPoster == prior.Portrait
            ? prior.SourcePoster : item.Materials.PortraitPoster;
        var paths = new[] { original, item.Report?.PosterPath }.Concat(
            new[] { "海报原图.png", "海报原图.jpg", "海报图片.png", "海报图片.jpg", "cover.jpg", "poster.jpg" }
                .Select(file => Path.Combine(item.ProjectDirectory, file)));
        return paths.FirstOrDefault(File.Exists) ??
            throw new FileNotFoundException("找不到海报原图，请在单剧表单中指定竖版海报素材。");
    }
}
