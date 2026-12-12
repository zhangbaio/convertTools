using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlatformPublisher.Iqiyi.Publishing;

public sealed class IqiyiPackageExporter
{
    private static readonly JsonSerializerOptions ManifestOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private static readonly string[] Images = [".png", ".jpg", ".jpeg", ".webp"];

    public async Task<IqiyiPackageReceipt> ExportAsync(IqiyiSeriesProject project, IqiyiSeriesFields fields,
        IqiyiMaterials materials, string destination, IProgress<string>? progress, CancellationToken cancellationToken,
        Guid? packageId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (project.Errors.Count > 0 || project.Episodes.Count == 0)
            throw new InvalidOperationException("请处理分集预检错误后重新导入。");
        ValidateFields(fields);

        foreach (var episode in project.Episodes)
            CheckEpisode(episode);
        var assets = ResolveAssets(materials, fields.DramaType, out var materialErrors);
        if (materialErrors.Count > 0)
            throw new InvalidOperationException(string.Join("；", materialErrors));

        var parent = Path.GetFullPath(destination);
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException("找不到资料包输出目录。");
        var now = DateTimeOffset.Now;
        var name = packageId is { } id ? PackageName(id) : $"爱奇艺资料_{now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
        var staging = Path.Combine(parent, $".{name}.{Guid.NewGuid():N}.tmp");
        var output = Path.Combine(parent, name);
        Directory.CreateDirectory(staging);
        try
        {
            var episodeEntries = new List<PackageEpisode>();
            foreach (var episode in project.Episodes)
            {
                progress?.Report($"正在复制第 {episode.Number} 集…");
                var relative = $"videos/第{episode.Number:D4}集{Path.GetExtension(episode.Path).ToLowerInvariant()}";
                await CopyAsync(episode.Path, staging, relative, cancellationToken);
                CheckEpisode(episode);
                episodeEntries.Add(new(episode.Number, relative, episode.Size, episode.Seconds));
            }
            var assetEntries = new Dictionary<string, string>();
            foreach (var asset in assets)
            {
                var relative = $"materials/{asset.Label}{Path.GetExtension(asset.Path).ToLowerInvariant()}";
                await CopyAsync(asset.Path, staging, relative, cancellationToken);
                assetEntries.Add(asset.Key, relative);
            }

            var manifest = new { schemaVersion = 1, packageId, fields, episodes = episodeEntries, materials = assetEntries };
            await using (var stream = File.Create(Path.Combine(staging, "爱奇艺发布表单.json")))
                await JsonSerializer.SerializeAsync(stream, manifest, ManifestOptions, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(staging, "发布信息.txt"),
                FormatForm(fields, episodeEntries.Count, assetEntries), Encoding.UTF8, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, output);
            return new(fields.Title, fields.DramaType, episodeEntries.Count, output, now);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    internal static IqiyiPackageReceipt? FindCompletedPackage(IqiyiQueueItem item)
    {
        if (item.OutputDirectory is not { } parent)
            return null;
        var output = Path.Combine(parent, PackageName(item.PackageId));
        var path = Path.Combine(output, "爱奇艺发布表单.json");
        if (!File.Exists(path) || !File.Exists(Path.Combine(output, "发布信息.txt")))
            return null;
        try
        {
            using var stream = File.OpenRead(path);
            using var manifest = JsonDocument.Parse(stream);
            var root = manifest.RootElement;
            if (root.TryGetProperty("packageId", out var id) && id.ValueKind == JsonValueKind.String &&
                id.TryGetGuid(out var value) && value == item.PackageId &&
                root.TryGetProperty("episodes", out var episodes) && episodes.ValueKind == JsonValueKind.Array &&
                episodes.GetArrayLength() > 0 &&
                episodes.EnumerateArray().All(episode => PackageFileExists(output, episode)) &&
                root.TryGetProperty("materials", out var materials) && materials.ValueKind == JsonValueKind.Object &&
                materials.EnumerateObject().All(asset => ResolvePackageFile(output, asset.Value.GetString()) is { } file && File.Exists(file)))
                return new(item.Fields.Title, item.Fields.DramaType, episodes.GetArrayLength(), output,
                    File.GetCreationTimeUtc(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
        return null;
    }

    private static string PackageName(Guid id) => $"爱奇艺资料_{id:N}";

    internal static IqiyiPreparedForm PrepareForm(IqiyiSeriesFields fields, IqiyiMaterials materials)
    {
        ValidateFields(fields);
        var errors = ValidateMaterials(materials, fields.DramaType);
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("；", errors));
        return new(fields, materials);
    }

    private static void ValidateFields(IqiyiSeriesFields fields)
    {
        if (string.IsNullOrWhiteSpace(fields.Title) || string.IsNullOrWhiteSpace(fields.Synopsis))
            throw new InvalidOperationException("请填写剧名及简介。");
        if (!Enum.IsDefined(fields.DramaType) || fields.Rights.AuthorizationYears is <= 0)
            throw new InvalidOperationException("请核对剧集类型和授权年限。");
    }

    private static bool PackageFileExists(string directory, JsonElement episode) =>
        episode.TryGetProperty("file", out var file) && ResolvePackageFile(directory, file.GetString()) is { } path &&
        File.Exists(path) && episode.TryGetProperty("bytes", out var bytes) && bytes.TryGetInt64(out var length) &&
        new FileInfo(path).Length == length;

    private static string? ResolvePackageFile(string directory, string? file)
    {
        // Generated manifests use a single relative folder and filename.
        var parts = file?.Split('/');
        return parts is [("videos" or "materials"), var name] && name != "." && name != ".." &&
            name.Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? Path.Combine(directory, parts[0], name)
            : null;
    }

    internal static IReadOnlyList<string> ValidateMaterials(IqiyiMaterials materials, IqiyiDramaType dramaType)
    {
        ResolveAssets(materials, dramaType, out var errors);
        return errors;
    }

    private static IReadOnlyList<Asset> ResolveAssets(IqiyiMaterials materials, IqiyiDramaType dramaType,
        out IReadOnlyList<string> errors)
    {
        var assets = new List<Asset>();
        var issues = new List<string>();
        Add("portraitPoster", "竖版海报", materials.PortraitPoster, Images);
        Add("landscapePoster", "横版海报", materials.LandscapePoster, Images);
        Add("stampImage", "公章图片", materials.StampImage, Images);
        Add("copyrightDocument", "版权材料", materials.CopyrightDocument, [.. Images, ".pdf"]);
        Add("projectImage", "工程图", materials.ProjectImage, Images);
        if (dramaType == IqiyiDramaType.ShortDrama)
            Add("trailer", "预告或花絮", materials.Trailer, [".mp4", ".mov", ".m4v", ".mkv", ".avi", ".flv", ".wmv", ".webm"]);
        errors = issues;
        return assets;

        void Add(string key, string label, string path, IReadOnlyList<string> extensions)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            var file = new FileInfo(path.Trim());
            if (!file.Exists || file.Length == 0 || !extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
                issues.Add($"{label}文件不存在、为空或格式无法识别。");
            else
                assets.Add(new(key, label, file.FullName));
        }
    }

    private static void CheckEpisode(IqiyiEpisode episode)
    {
        var file = new FileInfo(episode.Path);
        if (!file.Exists || file.Length != episode.Size || file.LastWriteTimeUtc != episode.LastWriteUtc)
            throw new InvalidOperationException($"第 {episode.Number} 集文件已变化，请重新导入和预检。");
    }

    private static async Task CopyAsync(string source, string directory, string relative, CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await input.CopyToAsync(output, cancellationToken);
    }

    private static string FormatForm(IqiyiSeriesFields fields, int count, IReadOnlyDictionary<string, string> assets) => $"""
        请在爱奇艺创作者后台选择对应品类，按后台提示填写和上传。

        剧名：{fields.Title}
        类型：{(fields.DramaType == IqiyiDramaType.ShortDrama ? "短剧" : "漫剧")}
        集数：{count}
        分类 / 受众：{fields.CategoryOrAudience}
        标签：{fields.Tags}
        推荐语：{fields.Recommendation}

        简介
        {fields.Synopsis}

        版权方：{fields.Rights.CopyrightOwner}
        声明人：{fields.Rights.Declarant}
        制作方：{fields.Rights.Producer}
        授权期限（年）：{fields.Rights.AuthorizationYears}
        授权地域：{fields.Rights.Territory}
        小程序投流：{(fields.Rights.MiniProgram ? "已勾选" : "未勾选")}
        快手自建站：{(fields.Rights.KuaishouSite ? "已勾选" : "未勾选")}

        分集视频位于 videos/，按集号命名。
        {string.Join(Environment.NewLine, assets.Values)}
        """;

    private sealed record Asset(string Key, string Label, string Path);
    private sealed record PackageEpisode(int Number, string File, long Bytes, double? Seconds);
}
