using System.Reflection;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Ui.ViewModels;
using Xunit;

namespace TikTokPublisher.Core.Tests;

public sealed class DramaSearchAuthorExclusionTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        "drama-search-author-exclusion-" + Guid.NewGuid().ToString("N") + ".db");

    [Fact]
    public async Task Author_exclusion_keeps_result_visible_but_blocks_queue_import()
    {
        var viewModel = new DramaDownloadViewModel(_databasePath)
        {
            AuthorExclude = "河马",
            SearchKeyword = "我有六个黄毛爹"
        };
        var item = new DramaSearchItem
        {
            BookId = "hghigh:target",
            Title = "我有六个黄毛爹",
            Author = "河马剧场",
            EpisodeTotal = 72,
            Selected = true,
        };

        var visible = Invoke<IReadOnlyList<DramaSearchItem>>(
            viewModel,
            "ApplySearchFilters",
            (object)new[] { item });
        Assert.Same(item, Assert.Single(visible));
        var row = new DramaSearchRowViewModel(item);
        viewModel.SearchResults.Add(row);
        viewModel.TikTokQueueTargetRequested += () => throw new InvalidOperationException("Excluded items must not reach target selection");
        var exclusionShown = false;
        viewModel.ShowQueueBatchFailureAsync = (_, _, _) =>
        {
            exclusionShown = true;
            return Task.FromResult(false);
        };

        await viewModel.AddSelectedToTikTokQueueCommand.ExecuteAsync(null);

        Assert.True(exclusionShown);
        Assert.Same(row, Assert.Single(viewModel.SearchResults));
    }

    private static T Invoke<T>(object target, string methodName, params object[] arguments)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new MissingMethodException(target.GetType().FullName, methodName);
        return (T)(method.Invoke(target, arguments) ?? throw new InvalidOperationException($"{methodName} returned null"));
    }

    public void Dispose()
    {
        if (File.Exists(_databasePath)) File.Delete(_databasePath);
    }
}
