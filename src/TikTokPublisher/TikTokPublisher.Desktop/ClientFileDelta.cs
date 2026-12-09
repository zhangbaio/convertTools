using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TikTokPublisher.Core.Updating;
using Velopack;
using Velopack.Locators;

namespace TikTokPublisher.Desktop;

internal static class ClientFileDelta
{
    private const string PackageId = "TikTok.ShortDramaAssistant";
    private const long MaxPackageSize = 4L * 1024 * 1024 * 1024;
    private static readonly Regex VersionPattern = new(@"^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed record Asset(string FileName, long Size, string SHA256);
    internal sealed record Manifest(string Version, string BaseVersion, string BaseFeedUrl, Asset Base,
        long PatchSize, string PatchSHA256, string[] Removed);

    public static async Task<ClientUpdateCheckResult> CheckAsync(Uri manifestUri, Func<bool> hasActiveTasks,
        Action saveBeforeRestart, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var response = await http.GetAsync(manifestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var data = new MemoryStream();
        await CopyBoundedAsync(stream, data, 1024 * 1024, cancellationToken).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<Manifest>(data.ToArray(), JsonOptions)
            ?? throw new InvalidDataException("文件差分清单为空。");
        Validate(manifestUri, manifest);
        var locator = VelopackLocator.CreateDefaultForPlatform();
        var manager = new UpdateManager(manifest.BaseFeedUrl, locator: locator);
        var current = manager.CurrentVersion?.ToString() ?? "";
        if (!manager.IsInstalled)
            return new ClientUpdateCheckResult(current, true, null);
        if (!ClientUpdateFeed.IsNewerVersion(current, manifest.Version))
            return new ClientUpdateCheckResult(current, false, null);

        var packageDir = locator.PackagesDir ?? throw new InvalidOperationException("找不到更新包目录。");
        var resultPath = Path.Combine(packageDir, FullName(manifest.Version));
        return new ClientUpdateCheckResult(current, false, new ClientUpdatePlan(manifest.Version,
            File.Exists(resultPath),
            (progress, token) => DownloadAsync(manifestUri, manifest, packageDir, resultPath, progress, token),
            () =>
            {
                if (hasActiveTasks() || !File.Exists(resultPath))
                    return false;
                var target = VelopackAsset.FromNupkgNoChecksum(resultPath);
                if (target.PackageId != PackageId || target.Version.ToString() != manifest.Version)
                    return false;
                saveBeforeRestart();
                manager.ApplyUpdatesAndRestart(target);
                return true;
            }));
    }

    private static void Validate(Uri manifestUri, Manifest m)
    {
        if (!VersionPattern.IsMatch(m.Version ?? "") || !VersionPattern.IsMatch(m.BaseVersion ?? "") ||
            !ClientUpdateFeed.IsNewerVersion(m.BaseVersion, m.Version) ||
            !Uri.TryCreate(m.BaseFeedUrl, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme != Uri.UriSchemeHttps || baseUri.Authority != manifestUri.Authority ||
            baseUri.UserInfo.Length != 0 || baseUri.Query.Length != 0 || baseUri.Fragment.Length != 0 ||
            !baseUri.AbsolutePath.EndsWith('/') ||
            m.Base is null || m.Base.FileName != FullName(m.BaseVersion) ||
            !ValidAsset(m.Base.Size, m.Base.SHA256) || !ValidAsset(m.PatchSize, m.PatchSHA256) ||
            m.Removed is null || m.Removed.Any(path => !IsAppPath(path)))
            throw new InvalidDataException("文件差分清单无效。");
    }

    private static bool ValidAsset(long size, string? digest) =>
        size is > 0 and <= MaxPackageSize && digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    private static string FullName(string version) => $"{PackageId}-{version}-full.nupkg";

    private static bool IsAppPath(string? path) =>
        path is not null && path.StartsWith("lib/app/", StringComparison.Ordinal) &&
        !path.Equals("lib/app/sq.version", StringComparison.OrdinalIgnoreCase) &&
        !path.Equals("lib/app/Squirrel.exe", StringComparison.OrdinalIgnoreCase) &&
        !path.Equals("lib/app/TikTok.ShortDramaAssistant_ExecutionStub.exe", StringComparison.OrdinalIgnoreCase) &&
        path.Split('/').All(part => part.Length > 0 && part is not "." and not ".." &&
            !part.EndsWith('.') && !part.EndsWith(' ') &&
            part.All(c => c >= ' ' && c is not ('\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')));

    private static async Task DownloadAsync(Uri manifestUri, Manifest manifest, string packageDir,
        string result, Action<int> progress, CancellationToken token)
    {
        Directory.CreateDirectory(packageDir);
        // Velopack may clean its packages directory after applying an update.
        var cacheDir = Path.Combine(Path.GetDirectoryName(packageDir)!, "file-delta-cache");
        Directory.CreateDirectory(cacheDir);
        var cached = Path.Combine(cacheDir, manifest.Base.FileName);
        var directory = Path.Combine(cacheDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            if (!await MatchesAsync(cached, manifest.Base.Size, manifest.Base.SHA256, token).ConfigureAwait(false))
            {
                var installed = Path.Combine(packageDir, manifest.Base.FileName);
                var incoming = Path.Combine(directory, "base.nupkg");
                if (await MatchesAsync(installed, manifest.Base.Size, manifest.Base.SHA256, token).ConfigureAwait(false))
                    File.Copy(installed, incoming);
                else
                    await FetchAsync(http, new Uri(new Uri(manifest.BaseFeedUrl), manifest.Base.FileName), incoming,
                        manifest.Base.Size, manifest.Base.SHA256, token).ConfigureAwait(false);
                File.Move(incoming, cached, true);
            }
            progress(35);
            var patch = Path.Combine(directory, "patch.zip");
            await FetchAsync(http, new Uri(manifestUri, "file-delta.zip"), patch,
                manifest.PatchSize, manifest.PatchSHA256, token).ConfigureAwait(false);
            progress(70);
            var pending = Path.Combine(directory, FullName(manifest.Version));
            await AssembleAsync(cached, patch, pending, manifest, token).ConfigureAwait(false);
            var assembled = VelopackAsset.FromNupkgNoChecksum(pending);
            if (assembled.PackageId != PackageId || assembled.Version.ToString() != manifest.Version)
                throw new InvalidDataException("合成包版本不符。");
            File.Move(pending, result, true);
            progress(100);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static async Task FetchAsync(HttpClient http, Uri uri, string path, long size, string hash, CancellationToken token)
    {
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
        await using (var output = File.Create(path))
            await CopyBoundedAsync(source, output, size, token).ConfigureAwait(false);
        if (!await MatchesAsync(path, size, hash, token).ConfigureAwait(false))
            throw new InvalidDataException("更新文件大小或 SHA256 不匹配。");
    }

    private static async Task<bool> MatchesAsync(string path, long size, string hash, CancellationToken token)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != size)
            return false;
        await using var file = File.OpenRead(path);
        var actual = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
        return Convert.ToHexString(actual).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyBoundedAsync(Stream input, Stream output, long max, CancellationToken token)
    {
        var buffer = new byte[128 * 1024];
        int read;
        long total = 0;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            total += read;
            if (total > max)
                throw new InvalidDataException("更新文件超出声明的大小。");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }

    private static async Task AssembleAsync(string basePath, string patchPath, string target, Manifest manifest, CancellationToken token)
    {
        using var baseline = ZipFile.OpenRead(basePath);
        using var patch = ZipFile.OpenRead(patchPath);
        using var output = ZipFile.Open(target, ZipArchiveMode.Create);
        var removed = manifest.Removed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in patch.Entries)
        {
            if (!IsAppPath(entry.FullName) || removed.Contains(entry.FullName) || !changed.TryAdd(entry.FullName, entry) ||
                entry.Length > (16L << 30) - expanded)
                throw new InvalidDataException("差分包含无效文件。");
            expanded += entry.Length;
        }
        foreach (var entry in baseline.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/') || removed.Contains(entry.FullName) || changed.ContainsKey(entry.FullName))
                continue;
            if (entry.FullName is "lib/app/sq.version" or (PackageId + ".nuspec"))
            {
                using var source = entry.Open();
                var metadata = XDocument.Load(source);
                var version = metadata.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata")?
                    .Elements().Single(e => e.Name.LocalName == "version")
                    ?? throw new InvalidDataException("基准安装包缺少版本信息。");
                version.Value = manifest.Version;
                using var destination = output.CreateEntry(entry.FullName).Open();
                metadata.Save(destination);
            }
            else
            {
                await CopyEntryAsync(entry, output, token).ConfigureAwait(false);
            }
        }
        foreach (var entry in changed.Values)
            await CopyEntryAsync(entry, output, token).ConfigureAwait(false);
    }

    private static async Task CopyEntryAsync(ZipArchiveEntry source, ZipArchive target, CancellationToken token)
    {
        using var input = source.Open();
        using var output = target.CreateEntry(source.FullName, CompressionLevel.Fastest).Open();
        await CopyBoundedAsync(input, output, source.Length, token).ConfigureAwait(false);
    }
}
