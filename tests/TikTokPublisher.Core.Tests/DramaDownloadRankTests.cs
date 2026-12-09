using FluentAssertions;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Ui.Controls;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

public sealed class DramaDownloadRankTests
{
    [Fact]
    public void CategoriesKeepSupportedBoardAndFallBackToRecommended()
    {
        var viewModel = new DramaDownloadViewModel();

        viewModel.RankTitle.Should().Be("红果推荐榜");
        viewModel.RankCategoryTabs.Select(tab => tab.Label).Should().Equal("全部", "漫剧", "真人剧", "AI剧");

        viewModel.RankCategory = "AI剧";
        viewModel.RankBoard = "预约榜";
        viewModel.RankCategory = "漫剧";

        viewModel.RankTitle.Should().Be("漫剧预约榜");
        viewModel.RankBoardTabs.Single(tab => tab.IsSelected).Label.Should().Be("预约榜");
        viewModel.RankCategoryTabs.Single(tab => tab.IsSelected).Label.Should().Be("漫剧");

        viewModel.RankCategory = "真人剧";

        viewModel.RankTitle.Should().Be("真人剧推荐榜");
        viewModel.RankBoardTabs.Should().NotContain(tab => tab.Label == "预约榜");
        viewModel.RankBoardTabs.Single(tab => tab.IsSelected).Label.Should().Be("推荐榜");
    }

    [Fact]
    public async Task ChangingRankTabHidesPreviousSelectionWhileAnotherQueryIsRunning()
    {
        var viewModel = new DramaDownloadViewModel { IsRankResultSet = true, IsSearching = true };
        viewModel.SearchResults.Add(new DramaSearchRowViewModel(new DramaSearchItem { BookId = "old" }) { Selected = true });
        viewModel.UpdateSelectedCount();

        viewModel.HasRankSelection.Should().BeTrue();
        await viewModel.SelectRankBoardCommand.ExecuteAsync("新剧榜");

        viewModel.RankTitle.Should().Be("红果新剧榜");
        viewModel.IsRankResultSet.Should().BeFalse();
        viewModel.HasRankSelection.Should().BeFalse();
        viewModel.CancelPendingRankLoad();
    }

    [Fact]
    public void ClearingSelectionHidesRankActions()
    {
        var viewModel = new DramaDownloadViewModel { IsRankResultSet = true };
        viewModel.SearchResults.Add(new DramaSearchRowViewModel(new DramaSearchItem { BookId = "book" }));

        viewModel.HasRankSelection.Should().BeFalse();
        viewModel.SelectAllResultsCommand.Execute(null);
        viewModel.HasRankSelection.Should().BeTrue();
        viewModel.ClearSelectionCommand.Execute(null);
        viewModel.HasRankSelection.Should().BeFalse();
    }

    [Theory]
    [InlineData(1200, 6)]
    [InlineData(938, 6)]
    [InlineData(937, 5)]
    [InlineData(630, 4)]
    [InlineData(310, 2)]
    [InlineData(120, 1)]
    public void PosterGridFitsAtMostSixColumns(double width, int columns)
    {
        RankPosterGrid.ColumnsForWidth(width, spacing: 10).Should().Be(columns);
    }
}
