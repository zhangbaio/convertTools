using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TikTokPublisher.Core.Drama;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class DramaRankTabViewModel(string label, ICommand selectCommand) : ObservableObject
{
    public string Label { get; } = label;
    public ICommand SelectCommand { get; } = selectCommand;

    [ObservableProperty] private bool _isSelected;
}

public sealed partial class DramaDownloadViewModel
{
    private CancellationTokenSource? _rankRequest;
    private bool _rankReloadPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RankTitle))]
    private string _rankCategory = "全部";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RankTitle))]
    private string _rankBoard = "推荐榜";

    [ObservableProperty] private string _rankPageText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRankSelection))]
    private bool _isRankResultSet;

    public IReadOnlyList<DramaRankTabViewModel> RankCategoryTabs { get; }

    [ObservableProperty] private IReadOnlyList<DramaRankTabViewModel> _rankBoardTabs = [];

    public string RankTitle => (RankCategory == "全部" ? "红果" : RankCategory) + RankBoard;
    public bool HasRankSelection => IsRankResultSet && HasSelectedResults;

    private void UpdateRankBoardTabs()
    {
        var options = ShortDramaDramaServices.RankBoardsFor(RankCategory);
        if (!options.Contains(RankBoard, StringComparer.Ordinal))
            RankBoard = options.FirstOrDefault() ?? "";

        RankBoardTabs = options.Select(label => new DramaRankTabViewModel(label, SelectRankBoardCommand)
        {
            IsSelected = label == RankBoard,
        }).ToArray();
    }

    partial void OnRankCategoryChanged(string value)
    {
        foreach (var tab in RankCategoryTabs)
            tab.IsSelected = tab.Label == value;

        UpdateRankBoardTabs();
    }

    partial void OnRankBoardChanged(string value)
    {
        foreach (var tab in RankBoardTabs)
            tab.IsSelected = tab.Label == value;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SelectRankCategoryAsync(string? label)
    {
        if (label is null || label == RankCategory || !RankCategoryTabs.Any(tab => tab.Label == label))
            return;

        RankCategory = label;
        await RefreshRankAsync();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SelectRankBoardAsync(string? label)
    {
        if (label is null || label == RankBoard || !RankBoardTabs.Any(tab => tab.Label == label))
            return;

        RankBoard = label;
        await RefreshRankAsync();
    }

    internal Task EnsureRankLoadedAsync() =>
        IsRankResultSet || _rankReloadPending ? Task.CompletedTask : RefreshRankAsync();

    internal void CancelPendingRankLoad()
    {
        if (_rankRequest is null)
            _rankReloadPending = false;
    }

    [RelayCommand]
    private Task RefreshRankAsync()
    {
        _rankReloadPending = true;
        IsRankResultSet = false;
        RankPageText = IsSearching && _rankRequest is null ? "等待当前查询完成…" : "加载中…";
        _rankRequest?.Cancel();
        return LoadPendingRankAsync();
    }

    partial void OnIsSearchingChanged(bool value)
    {
        if (!value && _rankReloadPending)
            Dispatcher.UIThread.Post(() => _ = LoadPendingRankAsync());
    }

    private async Task LoadPendingRankAsync()
    {
        if (IsSearching || !_rankReloadPending)
            return;

        IsSearching = true;
        try
        {
            while (_rankReloadPending)
            {
                _rankReloadPending = false;
                using var request = new CancellationTokenSource();
                _rankRequest = request;
                await LoadRankAsync(RankCategory, RankBoard, request.Token);
            }
        }
        finally
        {
            _rankRequest = null;
            IsSearching = false;
        }
    }

    private async Task LoadRankAsync(string category, string board, CancellationToken cancellationToken)
    {
        var label = $"榜单 · {category} · {board}";
        var offset = 0;
        try
        {
            using var chainHold = HoldActiveChain();
            CancelBackgroundNewRelease();
            _newReleaseActive = false;
            _dramaBoxNewActive = false;
            _allSearchResults.Clear();
            ApplyFilteredSearchResults(updateSearchPageText: false);
            IsRankResultSet = true;

            var block = ShortDramaDramaServices.RankBlockReason(category, board);
            if (block is not null)
            {
                RankPageText = block;
                LogRequested?.Invoke(block);
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var page = await ShortDramaDramaServices.GetRankPageAsync(category, board, offset, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var added = 0;
                foreach (var item in page.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.BookId) || !seen.Add(item.BookId))
                        continue;

                    item.Selected = false;
                    _allSearchResults.Add(item);
                    added++;
                }

                ApplyFilteredSearchResults(updateSearchPageText: false);
                var nextOffset = page.NextOffset > offset ? page.NextOffset : offset + Math.Max(page.Items.Count, 1);
                var hasMore = page.HasMore && added > 0 && nextOffset > offset;
                RankPageText = hasMore
                    ? $"已加载 {SearchResults.Count} 条 · 正在加载下一页…"
                    : $"已到最后 · {SearchResults.Count} 条";
                LogRequested?.Invoke($"{label}：本页 {page.Items.Count} 条，累计 {SearchResults.Count} 条");
                if (!hasMore)
                    break;

                offset = nextOffset;
            }
        }
        catch (Exception ex)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            RankPageText = offset == 0 ? "加载失败，请刷新重试" : "下一页加载失败，请刷新重试";
            LogRequested?.Invoke($"{label}失败：{ex.Message}");
        }
    }
}
