using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.Views;

internal sealed partial class KuaishouReleaseDispatchDialog : Window
{
    private readonly KuaishouReleaseDispatcher _dispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, (CheckBox Check, TextBlock Status, Button Resume)> _rows = new();

    internal KuaishouReleaseDispatchDialog(KuaishouReleaseDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        InitializeComponent();
        var options = dispatcher.State.Options;
        var sources = new[] { "playlet", "hongguoapp", "hghigh" }
            .Select(id => new KuaishouFormChoice(VisibleDramaSource.Label(id), id)).ToArray();
        SourceBox.ItemsSource = sources;
        SourceBox.SelectedItem = sources.FirstOrDefault(source => source.Value == options.Source) ?? sources[0];
        AiBox.IsChecked = options.Ai;
        MangaBox.IsChecked = options.Manga;
        MinimumEpisodes.Text = options.Filters.MinimumEpisodes?.ToString();
        MaximumEpisodes.Text = options.Filters.MaximumEpisodes?.ToString();
        MinimumPlays.Text = options.Filters.MinimumPlays?.ToString();
        MinimumFavorites.Text = options.Filters.MinimumFavorites?.ToString();
        IncludeCategories.Text = options.Filters.IncludeCategories;
        ExcludeCategories.Text = options.Filters.ExcludeCategories;
        ExcludeAuthors.Text = options.Filters.ExcludeAuthors;
        ExcludeKeywords.Text = options.Filters.ExcludeKeywords;
        RefreshSeconds.Text = options.RefreshSeconds.ToString();
        FailureLimit.Text = options.FailureLimit.ToString();
        RunBox.IsChecked = options.RunAfterImport;
        foreach (var account in dispatcher.Accounts(options.RunAfterImport))
        {
            var edition = account.Platform == PublishPlatform.KuaishouEnterpriseRevenue ? "企业版" : "个人版";
            var check = new CheckBox { Content = $"{account.Name} · {edition}", IsChecked = options.AccountIds.Contains(account.Id) };
            var status = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            var resume = new Button { Content = "恢复分发" };
            resume.Click += (_, _) => Apply(() => _dispatcher.ResumeAccount(account.Id));
            var row = new Grid { ColumnDefinitions = new("*,*,Auto"), ColumnSpacing = 8 };
            Grid.SetColumn(status, 1);
            Grid.SetColumn(resume, 2);
            row.Children.Add(check);
            row.Children.Add(status);
            row.Children.Add(resume);
            AccountRows.Children.Add(row);
            _rows.Add(account.Id, (check, status, resume));
        }

        dispatcher.Changed += RefreshStatus;
        Closed += (_, _) =>
        {
            dispatcher.Changed -= RefreshStatus;
            _lifetime.Cancel();
        };
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var state = _dispatcher.State;
        SummaryText.Text = _dispatcher.Summary;
        PauseButton.IsEnabled = state.Enabled;
        foreach (var account in _dispatcher.Accounts(RunBox.IsChecked == true))
        {
            if (!_rows.TryGetValue(account.Id, out var row)) continue;
            var failures = state.Failures.GetValueOrDefault(account.Id);
            var active = state.Assignments.Values.FirstOrDefault(item => item.AccountId == account.Id && item.IsActive);
            var paused = state.IsPaused(account.Id);
            var status = paused ? "已暂停分发" : account.Issue.Length > 0 ? account.Issue :
                active is not null ? active.Detail : "空闲";
            row.Status.Text = $"{status} · 今日已传 {account.TodayUploads?.ToString() ?? "—"} 部" +
                (failures is null ? "" : $" · 连续上传失败 {failures.Count}/{state.Options.FailureLimit} 部");
            ToolTip.SetTip(row.Status, paused ? failures?.RecentFailure : active?.Detail);
            row.Resume.IsVisible = paused || active is { RetryAfter: not null } ||
                active?.Stage == KuaishouReleaseStage.Running && account.Issue != "正在执行队列";
        }
        HistoryText.Text = string.Join("\n", state.Assignments.Values
            .Where(item => item.AccountId.Length > 0).Reverse().Take(10)
            .Select(item => $"{item.AccountName} · 《{item.Release.Drama.Title}》 · {item.Detail}"));
    }

    private void ExecutionMode_Changed(object? sender, RoutedEventArgs e)
    {
        if (_rows.Count > 0) RefreshStatus();
    }

    private void SelectAvailable_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var account in _dispatcher.Accounts(RunBox.IsChecked == true))
            if (_rows.TryGetValue(account.Id, out var row))
                row.Check.IsChecked = account.Issue.Length == 0 && !_dispatcher.State.IsPaused(account.Id);
    }

    private async void Preview_Click(object? sender, RoutedEventArgs e)
    {
        PreviewButton.IsEnabled = false;
        try
        {
            PreviewText.Text = "正在读取上新并核对账号…";
            PreviewText.Text = await _dispatcher.PreviewAsync(ReadOptions(), _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { PreviewText.Text = ex.Message; }
        finally { PreviewButton.IsEnabled = true; }
    }

    private void Pause_Click(object? sender, RoutedEventArgs e) => Apply(_dispatcher.Pause);
    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveOptionsAsync(_dispatcher.State.Enabled);
    private async void Enable_Click(object? sender, RoutedEventArgs e) => await SaveOptionsAsync(enabled: true);

    private async Task SaveOptionsAsync(bool enabled)
    {
        try
        {
            var options = ReadOptions();
            if (enabled && options.RunAfterImport && (!_dispatcher.State.Enabled || !_dispatcher.State.Options.RunAfterImport) &&
                !await ConfirmDialog.ShowAsync(this, "启用自动分发",
                    "新剧入队后将自动执行快手上传，并按账号的发布配置保存草稿或提交审核。", confirmText: "启用"))
                return;
            Apply(() => _dispatcher.Configure(options, enabled));
        }
        catch (Exception ex) { FeedbackText.Text = ex.Message; }
    }

    private KuaishouReleaseOptions ReadOptions() => new(
        ((KuaishouFormChoice)SourceBox.SelectedItem!).Value, AiBox.IsChecked == true, MangaBox.IsChecked == true,
        _rows.Where(pair => pair.Value.Check.IsChecked == true).Select(pair => pair.Key).ToArray(),
        new(ReadNumber(MinimumEpisodes, "最小总集数"), ReadNumber(MaximumEpisodes, "最大总集数"),
            ReadNumber(MinimumPlays, "最低播放量"), ReadNumber(MinimumFavorites, "最低收藏量"),
            IncludeCategories.Text ?? "", ExcludeCategories.Text ?? "", ExcludeAuthors.Text ?? "", ExcludeKeywords.Text ?? ""),
        ReadNumber(RefreshSeconds, "刷新间隔") ?? 120, RunBox.IsChecked == true,
        ReadNumber(FailureLimit, "连续上传失败上限") ?? 5);

    private static int? ReadNumber(TextBox box, string label)
    {
        if (string.IsNullOrWhiteSpace(box.Text)) return null;
        if (int.TryParse(box.Text, out var value) && value > 0) return value;
        throw new ArgumentException($"{label}请输入正整数。");
    }

    private void Apply(Action action)
    {
        try
        {
            action();
            FeedbackText.Text = "";
            RefreshStatus();
        }
        catch (Exception ex) { FeedbackText.Text = ex.Message; }
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
