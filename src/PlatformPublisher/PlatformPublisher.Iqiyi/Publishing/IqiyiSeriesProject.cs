namespace PlatformPublisher.Iqiyi.Publishing;

public enum IqiyiDramaType
{
    ShortDrama,
    ComicDrama
}

public sealed record IqiyiSeriesFields(
    string Title,
    string Synopsis,
    string Recommendation,
    IqiyiDramaType DramaType,
    string CategoryOrAudience,
    string Tags,
    IqiyiRights Rights);

public sealed record IqiyiRights(
    string CopyrightOwner = "",
    string Declarant = "",
    string Producer = "",
    int? AuthorizationYears = null,
    string Territory = "",
    bool MiniProgram = false,
    bool KuaishouSite = false);

public sealed record IqiyiMaterials(
    string PortraitPoster = "",
    string LandscapePoster = "",
    string StampImage = "",
    string CopyrightDocument = "",
    string ProjectImage = "",
    string Trailer = "");

public sealed record IqiyiEpisode(int Number, string Path, long Size, DateTime LastWriteUtc, double? Seconds)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Duration => Seconds is { } seconds ? TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss") : "未读取";
}

public sealed record IqiyiSeriesProject(
    string Directory,
    string VideoDirectory,
    string Title,
    string Synopsis,
    string Recommendation,
    string Tags,
    string Producer,
    int EpisodeCount,
    string PosterPath,
    IReadOnlyList<IqiyiEpisode> Episodes,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    string OriginalTitle = "",
    DateTime? InfoLastWriteUtc = null);

public sealed record IqiyiSeriesPreset(
    Guid Id, string Name, IqiyiDramaType DramaType, IqiyiRights Rights, string StampImage,
    string? ProjectRoot = null, string? OutputRoot = null, IqiyiMaterials? Materials = null, Guid? AccountId = null,
    IqiyiAiOptions? Ai = null);

public sealed record IqiyiPackageReceipt(
    string Title, IqiyiDramaType DramaType, int EpisodeCount, string PackagePath, DateTimeOffset CreatedAt, Guid? AccountId = null)
{
    public string Summary => $"{CreatedAt.LocalDateTime:g} · {EpisodeCount} 集 · 资料包已生成";
}
