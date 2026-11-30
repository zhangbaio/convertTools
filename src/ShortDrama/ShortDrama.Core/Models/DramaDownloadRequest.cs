namespace ShortDrama.Core.Models;

public enum ExistingVideoPolicy
{
    ReuseValid,
    ReplaceInvalid,
    ReplaceAll,
}

public sealed record DramaDownloadRequest(
    string ProjectDir,
    string OutputDir,
    string DisplayName,
    string? BookId,
    string Episodes,
    string Quality,
    int Concurrent,
    string EpisodeNumberMode = "source",
    ExistingVideoPolicy ExistingVideoPolicy = ExistingVideoPolicy.ReuseValid,
    string? MetadataDirectory = null,
    int ExpectedEpisodeTotal = 0)
{
    public DramaDownloadResume? Resume { get; init; }
}

public sealed record DramaDownloadResult(
    bool Ok,
    string OutputDir,
    int VideoCount,
    string? Message = null)
{
    public DramaDownloadRateLimit? RateLimit { get; init; }
    public DramaDownloadResume? Resume { get; init; }
}

public sealed record DramaDownloadResume(string BookId, IReadOnlySet<int> CompletedReplacements);

public sealed record DramaDownloadRateLimit(DateTimeOffset RetryAt, string Message, int HttpStatus);

public sealed class DramaDownloadRateLimitException(
    DramaDownloadRateLimit limit,
    DramaDownloadResume? resume = null,
    int? videoCount = null) : InvalidOperationException(limit.Message)
{
    public DramaDownloadRateLimit Limit { get; } = limit;
    public DramaDownloadResume? Resume { get; } = resume;
    public int? VideoCount { get; } = videoCount;
}
