using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PlatformPublisher.Desktop.ViewModels;

namespace PlatformPublisher.Desktop.Views;

public partial class AnalyticsView : Avalonia.Controls.UserControl
{
    private AnalyticsViewModel? _viewModel;

    public AnalyticsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_viewModel is not null)
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = DataContext as AnalyticsViewModel;
            if (_viewModel is not null)
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            RefreshOverview();
        };
        DailyChart.HoverTextChanged += text => HoverText.Text = text ?? string.Empty;
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && IsVisible && DataContext is AnalyticsViewModel vm)
                _ = vm.ActivateAsync();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AnalyticsViewModel.OverviewSeries))
            RefreshOverview();
    }

    private void RefreshOverview()
    {
        if (_viewModel is not { } vm) return;
        HoverText.Text = "";
        var count = vm.OverviewSeries.Count(account => account.Series.Points.Any(point => double.IsFinite(point.Value)));
        DashboardSummary.Update(vm.OverviewSeries, ("区间有数据账号", $"{count}/{vm.OverviewSeries.Count}"));
        AccountRanking.Update(vm.OverviewSeries, vm.SelectedKey, key => vm.SelectTabCommand.Execute(key));
    }

    private async void OnCopyAllAccountsClick(object? sender, RoutedEventArgs e)
    {
        var rows = _viewModel?.Cards;
        if (rows is null || rows.Count == 0)
        {
            CopyStatus.Text = "没有可复制的账号";
            return;
        }

        var text = string.Join(Environment.NewLine + Environment.NewLine, rows.Select(row => row.MonthlyCopyText));
        await CopyAsync(text, $"已复制 {rows.Count} 个账号");
    }

    private async void OnCopyAccountClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: KuaishouPlayCardViewModel row })
            await CopyAsync(row.MonthlyCopyText, $"已复制「{row.Title}」");
    }

    private async Task CopyAsync(string text, string successMessage)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            CopyStatus.Text = "剪贴板不可用";
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            CopyStatus.Text = successMessage;
        }
        catch (Exception)
        {
            CopyStatus.Text = "复制失败，请重试";
        }
    }
}
