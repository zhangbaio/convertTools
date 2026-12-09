using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

public partial class DramaDownloadView : UserControl
{
    private Func<Window, Task>? _showKuaishouReleaseDispatch;

    public void BindKuaishouReleaseDispatch(Func<Window, Task> show)
    {
        _showKuaishouReleaseDispatch = show;
        AutoKuaishouDispatchButton.IsVisible = true;
    }

    private async void OnAutoKuaishouDispatchClick(object? sender, RoutedEventArgs e)
    {
        if (_showKuaishouReleaseDispatch is not { } show || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        AutoKuaishouDispatchButton.IsEnabled = false;
        try { await show(owner); }
        catch (Exception ex) { await InfoDialog.ShowAsync(owner, ex.Message, "自动分发新剧"); }
        finally { AutoKuaishouDispatchButton.IsEnabled = true; }
    }

    private DramaDownloadViewModel? _vm;
    private ScrollViewer? _rankListScroll;
    private ScrollViewer? _searchListScroll;
    private int _rankScrollAttachAttempts;
    private int _searchScrollAttachAttempts;

    public DramaDownloadView()
    {
        InitializeComponent();
    }

    public void Bind(DramaDownloadViewModel vm, Action<string> log)
    {
        _vm = vm;
        vm.LogRequested += log;
        vm.PickTikTokQueueTargetsAsync = PickTikTokQueueTargetsAsync;
        vm.ConfirmQueueBatchAsync = ConfirmQueueBatchAsync;
        vm.ShowQueueBatchFailureAsync = ShowQueueBatchFailureAsync;
        vm.LoadState();
        DataContext = vm;
        SyncComboFromVm();
        _searchScrollAttachAttempts = 0;
        AttachSearchListScroll();
    }

    private async Task<IReadOnlyList<TikTokQueueImportTarget>?> PickTikTokQueueTargetsAsync(
        IReadOnlyList<TikTokQueueImportTarget> targets,
        TikTokQueueImportTarget? currentTarget,
        int dramaCount,
        CancellationToken cancellationToken)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return null;
        var choices = await Task.Run(() => targets.Select(target =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DramaDownloadViewModel.CheckQueueAccountWorkspace(target);
        }).ToArray(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var dialog = new TikTokMultiAccountQueueDialog(choices, currentTarget, dramaCount);
        return await dialog.ShowDialog<IReadOnlyList<TikTokQueueImportTarget>?>(owner);
    }

    private async Task<bool?> ConfirmQueueBatchAsync(string summary, bool hasDuplicates)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return null;
        var dialog = new TikTokQueueBatchSummaryDialog("确认批量入队", summary,
            hasDuplicates ? "跳过已存在并入队" : "确认入队", hasDuplicates ? "仍然加入" : null, "取消");
        return await dialog.ShowDialog<bool?>(owner);
    }

    private async Task<bool> ShowQueueBatchFailureAsync(string summary, IReadOnlyList<string> errors, bool canRetry)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;
        var dialog = new TikTokQueueBatchSummaryDialog("批量入队失败", summary,
            canRetry ? "仅重试失败" : "关闭", secondaryLabel: null, cancelLabel: canRetry ? "关闭" : null,
            failureDetails: errors);
        return await dialog.ShowDialog<bool?>(owner) == true;
    }

    private void OnDownloadTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source is not TabControl || sender is not TabControl tabs)
            return;
        if (tabs.SelectedItem is not TabItem item)
            return;
        if (string.Equals(item.Header?.ToString(), "榜单", StringComparison.Ordinal))
        {
            _rankScrollAttachAttempts = 0;
            AttachRankListScroll();
        }
        else if (string.Equals(item.Header?.ToString(), "搜索", StringComparison.Ordinal))
        {
            _searchScrollAttachAttempts = 0;
            AttachSearchListScroll();
        }
    }

    private void AttachSearchListScroll()
    {
        var scroll = SearchResultList?.FindDescendantOfType<ScrollViewer>();
        if (scroll is null)
        {
            if (_searchScrollAttachAttempts++ > 8)
                return;
            Dispatcher.UIThread.Post(AttachSearchListScroll, DispatcherPriority.Loaded);
            return;
        }

        _searchScrollAttachAttempts = 0;
        if (ReferenceEquals(_searchListScroll, scroll))
            return;
        if (_searchListScroll is not null)
            _searchListScroll.ScrollChanged -= OnSearchListScrollChanged;
        _searchListScroll = scroll;
        _searchListScroll.ScrollChanged += OnSearchListScrollChanged;
    }

    private void OnSearchViewModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        _searchScrollAttachAttempts = 0;
        AttachSearchListScroll();
    }

    private void OnSearchListScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll)
            NotifySearchScroll(scroll);
    }

    private void OnSearchPosterScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll)
            NotifySearchScroll(scroll);
    }

    private void NotifySearchScroll(ScrollViewer scroll) =>
        _vm?.NotifyHongguoNewReleaseScroll(scroll.Offset.Y, scroll.Viewport.Height, scroll.Extent.Height);

    private void AttachRankListScroll()
    {
        var scroll = RankResultList?.FindDescendantOfType<ScrollViewer>();
        if (scroll is null)
        {
            if (_rankScrollAttachAttempts++ > 8)
                return;
            Dispatcher.UIThread.Post(AttachRankListScroll, DispatcherPriority.Loaded);
            return;
        }

        _rankScrollAttachAttempts = 0;
        if (ReferenceEquals(_rankListScroll, scroll))
            return;
        if (_rankListScroll is not null)
            _rankListScroll.ScrollChanged -= OnRankListScrollChanged;
        _rankListScroll = scroll;
        _rankListScroll.ScrollChanged += OnRankListScrollChanged;
        NotifyRankScroll(scroll);
    }

    private void OnRankListScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll)
            NotifyRankScroll(scroll);
    }

    private void OnRankPosterScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer scroll)
            NotifyRankScroll(scroll);
    }

    private void NotifyRankScroll(ScrollViewer scroll) =>
        _vm?.NotifyRankScroll(scroll.Offset.Y, scroll.Viewport.Height, scroll.Extent.Height);

    private void SyncComboFromVm()
    {
        if (_vm is null) return;
        foreach (var item in QualityCombo.Items.OfType<ComboBoxItem>())
        {
            var quality = item.Tag as string ?? item.Content?.ToString();
            if (string.Equals(quality, _vm.DefaultQuality, StringComparison.OrdinalIgnoreCase))
                QualityCombo.SelectedItem = item;
        }
        foreach (var item in EpisodeModeCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, _vm.EpisodeNumberMode, StringComparison.OrdinalIgnoreCase))
                EpisodeModeCombo.SelectedItem = item;
        }
    }

    private void OnQualityChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || QualityCombo.SelectedItem is not ComboBoxItem item) return;
        _vm.DefaultQuality = item.Tag as string ?? item.Content?.ToString() ?? "1080P";
    }

    private void OnEpisodeModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || EpisodeModeCombo.SelectedItem is not ComboBoxItem item) return;
        _vm.EpisodeNumberMode = item.Tag as string ?? "source";
    }

    private void OnApplyEpisodeFilterClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null)
            return;

        TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
        if (sender is Control control && control.Parent is Panel panel)
        {
            var boxes = panel.Children.OfType<NumericUpDown>().ToList();
            if (boxes.Count >= 2)
            {
                _vm.MinEpisodeFilter = ToEpisodeCount(boxes[0].Value);
                _vm.MaxEpisodeFilter = ToEpisodeCount(boxes[1].Value);
            }
        }

        _vm.ApplyEpisodeFilter();
    }

    private static int ToEpisodeCount(decimal? value) =>
        value is null ? 0 : (int)Math.Clamp(decimal.Round(value.Value, 0, MidpointRounding.AwayFromZero), 0, 10000);

    private async void OnPickDownloadDirClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择短剧下载目录",
            AllowMultiple = false,
        });
        var folder = folders.FirstOrDefault();
        if (folder is null) return;
        _vm.DownloadWorkspace = folder.Path.LocalPath;
        _vm.SaveState();
    }

    private void OnOpenQueueProjectFolderClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var row = (sender as Control)?.DataContext as DramaQueueRowViewModel;
        _vm?.OpenQueueProjectFolder(row);
    }

    private async void OnSaveSettingsClick(object? sender, RoutedEventArgs e)
    {
        _vm?.SaveState();
        var owner = TopLevel.GetTopLevel(this) as Window;
        await InfoDialog.ShowSaveSuccessAsync(owner, "当前页面配置已保存成功。");
    }
}
