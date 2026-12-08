using System.Text.Json;
using System.Text.RegularExpressions;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Services;

public sealed record DelistedProofTitle(string Title, string? SeriesId = null);
public enum DelistedProofExportFormat { Pdf, Png }
public sealed record DelistedProofExportResult(string Directory, bool Skipped);

public sealed class DelistedProofExportService
{
    private const string ManifestName = ".proof-export.json";
    private readonly string _accountId;
    private readonly string _site;
    private readonly TikTokProofMaterialRequest _agreement;

    public DelistedProofExportService(TikTokAccountProfile account, ClientSettings settings)
    {
        _accountId = account.Id;
        _site = TikTokApiSites.Normalize(account.TiktokApiSite);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(account.TiktokProofCopyrightCompanyName))
            missing.Add("致贵方名称");
        if (string.IsNullOrWhiteSpace(TikTokProofMaterialService.ResolveDeclarantCompanyName(account, settings)))
            missing.Add("本公司 / 声明人");
        if (missing.Count > 0)
            throw new InvalidOperationException("请在「发布配置 → 上传材料 → 合作协议」补全：" + string.Join("、", missing));

        _agreement = TikTokProofMaterialService.CreateAgreementRequest(account, settings, "", "预览",
            TikTokProofMaterialService.GetChinaToday()) with { KeepIntermediateDocx = false };
        var probe = new TikTokProofMaterialDocumentBuilder().CreateTemporaryDocx(_agreement);
        TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(probe.WorkingDirectory);
    }

    public static IReadOnlyList<string> ParsePastedTitles(string? input) =>
        (input ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(title => title.Trim()).Where(title => title.Length > 0)
        .Distinct(StringComparer.Ordinal).ToArray();

    public async Task<IReadOnlyList<string>> RenderPreviewAsync(DelistedProofTitle series, string directory, CancellationToken ct)
    {
        var pdf = await GeneratePdfAsync(series, directory, ct).ConfigureAwait(false);
        var pages = await WindowsProofPdfImageRenderer.RenderAsync(pdf, directory, ct).ConfigureAwait(false);
        return pages.Select(page => Path.Combine(directory, page)).ToArray();
    }

    public async Task<DelistedProofExportResult> ExportAsync(DelistedProofTitle series, string directory,
        DelistedProofExportFormat format, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(directory);
        var name = DirectoryName(series);
        // An existing proof can be reused on later days when its agreement configuration still matches.
        var fingerprint = TikTokProofMaterialService.ComputeFingerprint(_agreement with { StatementDate = DateOnly.MinValue });
        var identity = new ExportIdentity(_accountId, _site, series.Title, series.SeriesId, format, fingerprint);
        var destination = ResolveDestination(root, name, identity);
        if (destination.Skipped)
            return destination;

        var staging = Path.Combine(root, ".proof-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var pdf = await GeneratePdfAsync(series, staging, ct).ConfigureAwait(false);
            IReadOnlyList<string> files = [TikTokProofMaterialService.ProofPdfFileName];
            if (format == DelistedProofExportFormat.Png)
            {
                files = await WindowsProofPdfImageRenderer.RenderAsync(pdf, staging, ct).ConfigureAwait(false);
                File.Delete(pdf);
            }

            await File.WriteAllTextAsync(Path.Combine(staging, ManifestName),
                JsonSerializer.Serialize(new ExportManifest(identity, files)), ct).ConfigureAwait(false);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                destination = ResolveDestination(root, name, identity);
                if (destination.Skipped)
                    return destination;
                try
                {
                    Directory.Move(staging, destination.Directory);
                    return destination;
                }
                catch (IOException) when (Path.Exists(destination.Directory))
                {
                    // Another export created this directory while the document was rendering.
                }
            }
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(staging);
        }
    }

    private async Task<string> GeneratePdfAsync(DelistedProofTitle series, string directory, CancellationToken ct)
    {
        var request = _agreement with
        {
            DramaTitle = series.Title,
            OutputPdfPath = TikTokProofMaterialService.GetPdfPath(directory),
        };
        var result = await new TikTokProofMaterialService().GenerateAsync(request, cancellationToken: ct).ConfigureAwait(false);
        return result.PdfPath;
    }

    private static DelistedProofExportResult ResolveDestination(string root, string name, ExportIdentity identity)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, name + "*"))
        {
            if (IsMatchingOutput(directory, name, identity))
                return new(directory, true);
        }

        var path = Path.Combine(root, name);
        for (var suffix = 2; Path.Exists(path); suffix++)
            path = Path.Combine(root, $"{name}_{suffix}");
        return new(path, false);
    }

    private static bool IsMatchingOutput(string directory, string name, ExportIdentity identity)
    {
        var leaf = Path.GetFileName(directory);
        if (!leaf.Equals(name, StringComparison.OrdinalIgnoreCase) &&
            !(leaf.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase) &&
              int.TryParse(leaf.AsSpan(name.Length + 1), out var suffix) && suffix >= 2))
            return false;

        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                return false;

            var path = Path.Combine(directory, ManifestName);
            if (!File.Exists(path))
                return false;

            var manifest = JsonSerializer.Deserialize<ExportManifest>(File.ReadAllText(path));
            return manifest is not null && manifest.Identity == identity && manifest.Files is { Count: > 0 } &&
                manifest.Files.All(file =>
                {
                    if (string.IsNullOrEmpty(file) || file != Path.GetFileName(file))
                        return false;
                    var info = new FileInfo(Path.Combine(directory, file));
                    return info.Exists && info.Length > 0;
                });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    internal static string DirectoryName(DelistedProofTitle series)
    {
        var title = SafePart(series.Title, 96);
        if (string.IsNullOrWhiteSpace(title))
            title = "剧集";
        if (Regex.IsMatch(title.Split('.')[0], @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]|CONIN\$|CONOUT\$)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            title = "_" + title;
        return string.IsNullOrEmpty(series.SeriesId) ? title : $"{title}_{SafePart(series.SeriesId, 48)}";
    }

    private static string SafePart(string input, int maxLength)
    {
        const string windowsInvalid = "<>:\"/\\|?*";
        var safe = new string(input.Select(character =>
            char.IsControl(character) || windowsInvalid.Contains(character) ? '_' : character).ToArray());
        if (safe.Length > maxLength)
            safe = safe[..(char.IsHighSurrogate(safe[maxLength - 1]) ? maxLength - 1 : maxLength)];
        return safe.Trim().TrimEnd('.', ' ');
    }

    private sealed record ExportIdentity(string AccountId, string Site, string Title, string? SeriesId,
        DelistedProofExportFormat Format, string AgreementFingerprint);
    private sealed record ExportManifest(ExportIdentity Identity, IReadOnlyList<string> Files);
}
