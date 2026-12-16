namespace ShortDrama.Core.Models;

public sealed record DramaSearchItem(
    string BookId,
    string Title,
    string Category,
    int EpisodeTotal,
    string Intro,
    string PosterUrl,
    string Author = "",
    string PublishTime = "",
    int FavoriteCount = 0,
    int PlayCount = 0)
{
    public decimal? Rating { get; init; }
}
