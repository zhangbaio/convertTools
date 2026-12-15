using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Controls;
using TikTokPublisher.Ui.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

public partial class TikTokAccountAnalyticsView : UserControl
{
    private static readonly Color[] Palette =
    [
        Color.Parse("#2563EB"),
        Color.Parse("#DC2626"),
        Color.Parse("#059669"),
        Color.Parse("#D97706"),
        Color.Parse("#7C3AED"),
        Color.Parse("#0891B2"),
        Color.Parse("#BE185D"),
        Color.Parse("#4B5563"),
        Color.Parse("#0F766E"),
        Color.Parse("#C2410C"),
        Color.Parse("#4338CA"),
        Color.Parse("#A16207"),
    ];

    private static readonly (int Days, string Label)[] DailyRanges =
    [
        (7, "7天"),
        (30, "30天"),
        (90, "90天"),
        (0, "全部"),
    ];

    private IReadOnlyList<AccountItemViewModel> _accounts = [];
    private Action<string>? _log;
    private bool _enabled;
    private TikTokAccountAnalyticsStore? _store;
    private readonly Dictionary<string, CancellationTokenSource> _runningSyncs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _accountUpdateButtons = new(StringComparer.Ordinal);
    private int _dailyRangeDays = 30;
    private string? _trendAccountId;
    private bool _updatingMonthlyAccounts;
    private int _fullSyncCount;
    private DispatcherTimer? _morningTimer;
    private bool _viewReady;
    private DateOnly _listingDate;
    private Dictionary<string, ListingDisplay> _listings = new(StringComparer.Ordinal);
    private const int MorningSyncHour = 8;
    private const string MorningSyncMarker = "morning_series_catalog_sync";

    private sealed record ListingDisplay(int Listed, int? AddedToday, DateTimeOffset? FetchedAt);
    private sealed record MonthlyAccountChoice(string? Id, string Name)
    {
        public override string ToString() => Name;
    }

    public TikTokAccountAnalyticsView()
    {
        InitializeComponent();
        MonthlyChart.HoverTextChanged += text => MonthlyHoverText.Text = text ?? "";
        DailyChart.HoverTextChanged += text => DailyHoverText.Text = text ?? "";
        BuildDailyRangeButtons();
    }

    public void Bind(IReadOnlyList<AccountItemViewModel> accounts, Action<string>? log)
    {
        _accounts = accounts;
        _log = log;
    }

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled)
            return;

        _enabled = enabled;
        if (!enabled)
        {
            StopMorningTimer();
            CancelRunningSyncs();
            return;
        }

        _store ??= new TikTokAccountAnalyticsStore();
        RefreshOverview();
        EnsureMorningTimer();
    }

    public void Activate()
    {
        if (!_enabled || _store is null) return;
        if (_viewReady)
        {
            BuildCharts();
            return;
        }
        StatusText.Text = "正在加载统计";
        Dispatcher.UIThread.Post(LoadVisiblePage, DispatcherPriority.Background);
    }

    private void LoadVisiblePage()
    {
        if (!_enabled || _viewReady || _store is null) return;
        _viewReady = true;
        RefreshOverview();
        StatusText.Text = "显示全部账号。今日新增上架按北京时间统计。";
    }

    private void RefreshOverview()
    {
        if (!_viewReady || _store is null) return;
        _listingDate = TikTokSeriesCatalogSyncService.BeijingDate(DateTimeOffset.UtcNow);
        _listings = _accounts.ToDictionary(account => account.Id, account =>
        {
            var catalog = _store.GetCatalogSummary(account.Id, account.Model.TiktokApiSite, _listingDate);
            if (catalog is null)
                return new ListingDisplay(_store.GetListingCounts(account.Id, _listingDate).Listed, null, null);
            var current = TikTokSeriesCatalogSyncService.BeijingDate(catalog.FetchedAt) == _listingDate;
            return new ListingDisplay(catalog.Listed, current ? catalog.AddedToday : null, catalog.FetchedAt);
        }, StringComparer.Ordinal);
        var updated = _listings.Values.Count(item => item.AddedToday.HasValue);
        var latest = _listings.Values.Select(item => item.FetchedAt).DefaultIfEmpty().Max();
        ListingFetchedText.Text = $"今日上架统计 · 已更新 {updated}/{_listings.Count} 个账号 · {FormatListingFetchedAt(latest)}";
        BuildRevenueCards();
        BuildCharts();
    }

    private void EnsureMorningTimer()
    {
        if (!_enabled || _morningTimer is not null) return;
        _morningTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _morningTimer.Tick += (_, _) =>
        {
            if (_viewReady && _listingDate != TikTokSeriesCatalogSyncService.BeijingDate(DateTimeOffset.UtcNow))
                RefreshOverview();
            _ = CheckMorningSyncAsync();
        };
        _morningTimer.Start();
        _ = CheckMorningSyncAsync();
    }

    private void StopMorningTimer()
    {
        if (_morningTimer is null)
            return;

        _morningTimer.Stop();
        _morningTimer = null;
    }

    private void CancelRunningSyncs()
    {
        foreach (var cts in _runningSyncs.Values.Distinct())
            cts.Cancel();
    }

    private async Task CheckMorningSyncAsync()
    {
        if (!_enabled || _store is null || _accounts.Count == 0 || _runningSyncs.Count > 0) return;
        var now = DateTimeOffset.UtcNow.ToOffset(TikTokSeriesCatalogSyncService.BeijingOffset);
        if (now.Hour < MorningSyncHour) return;
        var today = DateOnly.FromDateTime(now.DateTime);
        if (_store.GetMarkerDate(MorningSyncMarker) == today) return;
        if (_accounts.All(account => _store.HasSeriesSnapshot(account.Id, today) &&
            _store.GetCatalogSummary(account.Id, account.Model.TiktokApiSite, today) is { } catalog &&
            TikTokSeriesCatalogSyncService.BeijingDate(catalog.FetchedAt) == today))
        {
            _store.SetMarkerDate(MorningSyncMarker, today);
            return;
        }

        _store.SetMarkerDate(MorningSyncMarker, today);
        _log?.Invoke("08:00 自动更新全部账号的剧集数据");
        await SyncAccountsAsync(_accounts.ToList());
    }

    private void BuildDailyRangeButtons()
    {
        DailyRangePanel.Children.Clear();
        foreach (var range in DailyRanges)
        {
            var days = range.Days;
            var button = new Button
            {
                Content = range.Label,
                Padding = new Avalonia.Thickness(8, 2),
                FontSize = 12,
            };
            button.Click += (_, _) =>
            {
                _dailyRangeDays = days;
                BuildCharts();
            };
            DailyRangePanel.Children.Add(button);
        }
    }

    private async void OnRefreshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        await SyncAccountsAsync(_accounts.ToList());

    private async Task SyncAccountsAsync(IReadOnlyList<AccountItemViewModel> accounts)
    {
        if (!_enabled || _store is null || accounts.Count == 0) return;
        var pending = accounts.Where(account => !_runningSyncs.ContainsKey(account.Id)).ToList();
        if (pending.Count == 0) return;

        var single = pending.Count == 1 && accounts.Count == 1;
        var cts = new CancellationTokenSource();
        foreach (var account in pending)
            _runningSyncs[account.Id] = cts;
        if (!single)
            _fullSyncCount++;
        ApplySyncButtons();
        ErrorText.Text = "";
        var failures = new List<string>();
        try
        {
            var revenueFailures = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var account in pending)
            {
                cts.Token.ThrowIfCancellationRequested();
                StatusText.Text = $"正在通过接口更新 {account.DisplayName} 的账户收益";
                try
                {
                    await TikTokAccountAnalyticsSyncService.SyncRevenueAsync(account.Model, _store, cts.Token);
                    BuildRevenueCards();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var message = $"[{account.DisplayName}] 账户收益更新失败，已保留原缓存：{ex.Message}";
                    revenueFailures[account.Id] = message;
                    _log?.Invoke(message);
                }
            }

            foreach (var account in pending)
            {
                cts.Token.ThrowIfCancellationRequested();
                var displayName = account.DisplayName;
                await Dispatcher.UIThread.InvokeAsync(() => StatusText.Text = $"正在更新 {displayName}");
                revenueFailures.TryGetValue(account.Id, out var revenueFailure);
                try
                {
                    await TikTokAccountAnalyticsSyncService.SyncPlaybackAndCatalogAsync(
                        account.Model,
                        _store,
                        message => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            StatusText.Text = message;
                            _log?.Invoke(message);
                        }),
                        cts.Token,
                        () => Dispatcher.UIThread.Post(RefreshOverview));
                    if (revenueFailure is not null)
                        failures.Add(revenueFailure);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures.Add(revenueFailure is null ? ex.Message : $"{revenueFailure}\n{ex.Message}");
                    var message = ex.Message;
                    await Dispatcher.UIThread.InvokeAsync(() => _log?.Invoke(message));
                }

                await Dispatcher.UIThread.InvokeAsync(RefreshOverview);
            }

            var finishedAt = DateTime.Now.ToString("HH:mm");
            var status = failures.Count == 0
                ? single ? $"{pending[0].DisplayName} 已更新 {finishedAt}" : $"全部账号已更新 {finishedAt}"
                : single ? $"{pending[0].DisplayName} 更新失败" : $"已更新，{failures.Count} 个账号更新有错误";
            var error = string.Join("\n", failures);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                StatusText.Text = status;
                ErrorText.Text = error;
            });
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                RefreshOverview();
                StatusText.Text = "已停止更新";
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var account in pending)
                    _runningSyncs.Remove(account.Id);
                if (!single)
                    _fullSyncCount = Math.Max(0, _fullSyncCount - 1);
                ApplySyncButtons();
            });
            cts.Dispose();
        }
    }

    private void ApplySyncButtons()
    {
        RefreshButton.IsEnabled = _fullSyncCount == 0;
        StopButton.IsEnabled = _runningSyncs.Count > 0;
        foreach (var (accountId, button) in _accountUpdateButtons)
            button.IsEnabled = !_runningSyncs.ContainsKey(accountId);
    }

    private void OnStopClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        CancelRunningSyncs();

    private void BuildRevenueCards()
    {
        RevenuePanel.Children.Clear();
        _accountUpdateButtons.Clear();
        RevenuePanel.Children.Add(new Border
        {
            Background = Brush.Parse("#F1F5F9"),
            Padding = new Thickness(8, 6),
            Child = CreateRevenueRow(["账号 / 公司", "总收入", "待结算", "已完成", "已上架", "今日新增"], header: true),
        });
        foreach (var account in _accounts)
        {
            var revenue = _store!.GetRevenue(account.Id);
            var listing = _listings[account.Id];
            var title = string.IsNullOrWhiteSpace(revenue?.CompanyName) ? account.DisplayName : $"{account.DisplayName} · {revenue.CompanyName}";
            var row = CreateRevenueRow([
                title,
                FormatMoney(revenue?.TotalAmount, revenue?.Currency),
                FormatMoney(revenue?.PendingAmount, revenue?.Currency),
                FormatMoney(revenue?.CompletedAmount, revenue?.Currency),
                FormatCount(listing.Listed),
                listing.AddedToday is { } added ? FormatCount(added) : "—",
            ]);
            var revenueFetched = revenue?.FetchedAt is { } time
                ? $"收益接口最近拉取 {time.ToOffset(TikTokSeriesCatalogSyncService.BeijingOffset):yyyy-MM-dd HH:mm}（北京时间）"
                : "尚无收益接口数据";
            for (var column = 1; column <= 3; column++)
            {
                var cell = (TextBlock)row.Children[column];
                ToolTip.SetTip(cell, $"{cell.Text}\n{revenueFetched}");
            }
            ToolTip.SetTip(row.Children[5], FormatListingFetchedAt(listing.FetchedAt));
            var update = new Button { Content = "更新", VerticalAlignment = VerticalAlignment.Center };
            update.Click += (_, _) => _ = SyncAccountsAsync([account]);
            Grid.SetColumn(update, 6);
            row.Children.Add(update);
            _accountUpdateButtons[account.Id] = update;
            RevenuePanel.Children.Add(new Border
            {
                Background = Brushes.White,
                BorderBrush = Brush.Parse("#E2E8F0"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8, 4),
                Child = row,
            });
        }

        ApplySyncButtons();
    }

    private static Grid CreateRevenueRow(string[] values, bool header = false)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,*,*,*,*,*,72"), ColumnSpacing = 8 };
        for (var index = 0; index < values.Length; index++)
        {
            var text = new TextBlock
            {
                Text = values[index],
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = header ? FontWeight.SemiBold : FontWeight.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(text, text.Text);
            Grid.SetColumn(text, index);
            row.Children.Add(text);
        }
        return row;
    }

    private void BuildCharts()
    {
        if (_store is null) return;
        var loaded = LoadPlaybackRows(_store);
        var lastFetched = loaded.SelectMany(item => item.rows).Select(row => row.FetchedAt).Max();
        LastFetchedText.Text = lastFetched is { } time ? $"播放数据最近拉取 · {time.ToLocalTime():yyyy-MM-dd HH:mm}" : "播放数据最近拉取 · 暂无记录";
        var today = TikTokSeriesCatalogSyncService.BeijingDate(DateTimeOffset.UtcNow);
        var start = _dailyRangeDays <= 0 ? DateOnly.MinValue : today.AddDays(-(_dailyRangeDays - 1));
        var dates = loaded.SelectMany(item => item.rows.Select(row => row.Date))
            .Where(date => date >= start)
            .Distinct()
            .OrderBy(date => date)
            .ToList();
        var daily = new List<AnalyticsChartSeries>();
        for (var index = 0; index < loaded.Count; index++)
        {
            var (account, rows) = loaded[index];
            var color = Palette[index % Palette.Length];
            var byDate = rows.ToDictionary(row => row.Date);
            daily.Add(new AnalyticsChartSeries(
                account.DisplayName,
                color,
                dates.Select(date => AnalyticsChartPoint.ForPlayback(
                    date.ToString("MM-dd"),
                    byDate.TryGetValue(date, out var row) && row.HasValidViews ? row.ValidViews : double.NaN,
                    date.ToString("yyyy-MM-dd"))).ToList()));
        }

        var accounts = loaded.Select((item, index) => new AnalyticsAccountSeries(item.account.Id, daily[index])).ToArray();
        var selected = Array.FindIndex(accounts, item => item.Key == _trendAccountId);
        if (selected < 0)
            _trendAccountId = null;
        var compare = CompareToggle.IsChecked == true;
        ChartScopeText.Text = compare ? "全部账号 · 悬停查看各账号数据" : selected < 0 ? "全部账号" : daily[selected].Name;
        DailyHoverText.Text = "";
        DailyChart.Series = compare ? daily : selected < 0 ? [AnalyticsDashboardSummary.Aggregate(accounts, "全部账号")] : [daily[selected]];
        BuildMonthlyChart(loaded);
        var refreshed = _listings.Values.Where(item => item.AddedToday.HasValue).ToArray();
        DashboardSummary.Update(accounts,
            ("已上架", FormatCount(_listings.Values.Sum(item => (long)item.Listed))),
            ("今日新增上架", refreshed.Length == 0 ? "—" : FormatCount(refreshed.Sum(item => (long)item.AddedToday!.Value))));
        AccountRanking.Update(accounts, compare ? null : _trendAccountId, key =>
        {
            _trendAccountId = key;
            var showAllAccounts = key is null;
            if (CompareToggle.IsChecked != showAllAccounts)
                CompareToggle.IsChecked = showAllAccounts;
            else
                BuildCharts();
        });
    }

    private void OnCompareToggleChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => BuildCharts();

    private List<(AccountItemViewModel account, IReadOnlyList<TikTokAccountDailyStat> rows)> LoadPlaybackRows(
        TikTokAccountAnalyticsStore store) =>
        _accounts.Select(account => (account, rows: store.ListDaily(account.Id))).ToList();

    private void OnMonthlyAccountChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_updatingMonthlyAccounts && _viewReady && _store is { } store)
            BuildMonthlyChart(LoadPlaybackRows(store));
    }

    private void BuildMonthlyChart(IReadOnlyList<(AccountItemViewModel account, IReadOnlyList<TikTokAccountDailyStat> rows)> loaded)
    {
        RefreshMonthlyAccountChoices();
        var today = TikTokSeriesCatalogSyncService.BeijingDate(DateTimeOffset.UtcNow);
        var start = TikTokAccountAnalyticsLogic.NextDailyStart(null, today);
        var months = Enumerable.Range(0, (today.Year - start.Year) * 12 + today.Month - start.Month + 1)
            .Select(offset => new DateOnly(start.Year, start.Month, 1).AddMonths(offset)).ToArray();
        var selectedId = (MonthlyAccountPicker.SelectedItem as MonthlyAccountChoice)?.Id;
        var series = new List<AnalyticsChartSeries>();
        DateTimeOffset? fetchedAt = null;
        for (var index = 0; index < loaded.Count; index++)
        {
            var (account, rows) = loaded[index];
            if (selectedId is not null && account.Id != selectedId)
                continue;

            var latest = rows.Where(row => row.HasValidViews).Select(row => row.FetchedAt).Max();
            if (latest is not null && (fetchedAt is null || latest > fetchedAt))
                fetchedAt = latest;

            series.Add(new AnalyticsChartSeries(
                account.DisplayName, Palette[index % Palette.Length], BuildMonthlyPoints(months, rows)));
        }

        MonthlyHoverText.Text = "";
        MonthlyFetchedText.Text = fetchedAt is { } at
            ? $"月度播放数据最近拉取 · {at.ToOffset(TikTokSeriesCatalogSyncService.BeijingOffset):yyyy-MM-dd HH:mm}（北京时间）"
            : "";
        MonthlyChart.Series = series;
    }

    private void RefreshMonthlyAccountChoices()
    {
        var choices = _accounts.Select(account => new MonthlyAccountChoice(account.Id, account.DisplayName))
            .Prepend(new MonthlyAccountChoice(null, "全部账号")).ToArray();
        if (MonthlyAccountPicker.ItemsSource is IEnumerable<MonthlyAccountChoice> previous && choices.SequenceEqual(previous))
            return;

        var selectedId = (MonthlyAccountPicker.SelectedItem as MonthlyAccountChoice)?.Id;
        _updatingMonthlyAccounts = true;
        try
        {
            MonthlyAccountPicker.ItemsSource = choices;
            MonthlyAccountPicker.SelectedItem = choices.FirstOrDefault(choice => choice.Id == selectedId) ?? choices[0];
        }
        finally
        {
            _updatingMonthlyAccounts = false;
        }
    }

    internal static AnalyticsChartPoint[] BuildMonthlyPoints(
        IReadOnlyList<DateOnly> months, IReadOnlyList<TikTokAccountDailyStat> rows)
    {
        var byMonth = TikTokAccountAnalyticsLogic.SumByMonth(rows).ToDictionary(stat => stat.Month);
        return months.Select(month =>
        {
            var label = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (!byMonth.TryGetValue(month, out var stat))
                return new AnalyticsChartPoint(label, double.NaN, "");

            var point = AnalyticsChartPoint.ForPlayback(label, stat.ValidViews, label);
            var coverage = stat.IsPartial ? $"，部分数据 · {stat.CoveredDays} 天" : "";
            return point with { ToolTip = $"{point.ToolTip}（截至 {stat.LatestDate:MM-dd}{coverage}）" };
        }).ToArray();
    }

    private static string FormatListingFetchedAt(DateTimeOffset? fetchedAt) =>
        fetchedAt is { } time
            ? $"最近拉取 {time.ToOffset(TikTokSeriesCatalogSyncService.BeijingOffset):yyyy-MM-dd HH:mm}（北京时间）"
            : "尚未拉取上架数据";

    private static string FormatCount(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string FormatMoney(string? amount, string? currency)
    {
        if (string.IsNullOrWhiteSpace(amount)) return "-";
        var prefix = string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : "";
        return decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? prefix + number.ToString("#,##0.00", CultureInfo.InvariantCulture)
            : prefix + amount;
    }
}
