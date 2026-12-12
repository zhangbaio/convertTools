using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Analytics.Services;
using PlatformPublisher.Analytics.Storage;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Analytics;
using TikTokPublisher.Ui.Controls;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class AnalyticsViewModel : ObservableObject
{
    private static readonly string[] Palette = ["#2563EB", "#DC2626", "#059669", "#D97706", "#7C3AED", "#0891B2", "#BE185D", "#4B5563"];
    private readonly AnalyticsRepository _repository;
    private readonly AnalyticsCollectionCoordinator _coordinator;
    private readonly Func<AnalyticsAccount, DateOnly, DateOnly, CancellationToken,
        Task<IReadOnlyDictionary<DateOnly, long>>> _collectPlays;
    private readonly Func<AnalyticsAccount, DateOnly, DateOnly, CancellationToken, Task<KuaishouMonthlyBill>> _collectBill;
    private readonly HashSet<string> _updatingAccounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _playErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateOnly Date, string? Error)> _billAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KuaishouMonthlyBill> _bills = new(StringComparer.OrdinalIgnoreCase);
    private Func<IReadOnlyList<AnalyticsAccount>> _accountProvider = () => [];
    private CancellationTokenSource? _cts;
    private DispatcherTimer? _dailyTimer;
    private IReadOnlyList<AnalyticsAccount> _accounts = [];
    private IReadOnlyList<DailyAnalyticsRecord> _records = [];

    public AnalyticsViewModel(AnalyticsRepository repository, AnalyticsCollectionCoordinator coordinator,
        KuaishouWorksPlayCollector collector, KuaishouMonthlyBillClient billClient)
        : this(repository, coordinator, collector.CollectAsync, billClient.CollectAsync)
    {
    }

    internal AnalyticsViewModel(AnalyticsRepository repository, AnalyticsCollectionCoordinator coordinator,
        Func<AnalyticsAccount, DateOnly, DateOnly, CancellationToken, Task<IReadOnlyDictionary<DateOnly, long>>> collectPlays,
        Func<AnalyticsAccount, DateOnly, DateOnly, CancellationToken, Task<KuaishouMonthlyBill>> collectBill)
    {
        _repository = repository;
        _coordinator = coordinator;
        _collectPlays = collectPlays;
        _collectBill = collectBill;
    }

    public ObservableCollection<KuaishouPlayCardViewModel> Cards { get; } = [];

    [ObservableProperty] private IReadOnlyList<AnalyticsChartSeries> _chartSeries = [];
    [ObservableProperty] private IReadOnlyList<AnalyticsAccountSeries> _overviewSeries = [];
    [ObservableProperty] private string _chartScope = "全部账号";
    [ObservableProperty] private bool _compareAccounts = true;
    [ObservableProperty] private string _lastCollectedText = "最近拉取 · 暂无记录";
    [ObservableProperty] private string _previousMonthRangeText = "";

    partial void OnCompareAccountsChanged(bool value) => Rebuild();

    public string SelectedKey => CompareAccounts ? string.Empty : _selectedKey;
    [ObservableProperty] private int _rangeDays = 30;
    [ObservableProperty] private string _statusMessage = "尚未加载播放量。";
    [ObservableProperty] private bool _isBusy;
    public string RangeTitle => RangeDays <= 7 ? "每日播放量 · 近7天" : "每日播放量 · 近30天";

    public void Bind(Func<IReadOnlyList<AnalyticsAccount>> accountProvider)
    {
        _accountProvider = accountProvider;
        _dailyTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _dailyTimer.Tick -= OnDailyTick;
        _dailyTimer.Tick += OnDailyTick;
        _dailyTimer.Start();
        _ = RefreshIfDueAsync();
    }

    public Task ActivateAsync()
    {
        LoadCached();
        if (!IsBusy)
        {
            StatusMessage = _accounts.Count == 0
                ? "还没有快手分账账号。"
                : "已显示本地保存的上个月及最近 30 天播放量。";
            _ = RefreshIfDueAsync();
        }
        return Task.CompletedTask;
    }

    internal void RefreshAccountNames()
    {
        _accounts = Accounts();
        Rebuild();
    }

    private void OnDailyTick(object? sender, EventArgs e) => _ = RefreshIfDueAsync();

    private async Task RefreshIfDueAsync()
    {
        if (IsBusy || !CollectionDue()) return;
        await CollectAsync(null, refreshRollingWindow: false);
    }

    private bool CollectionDue()
    {
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        var accounts = Accounts();
        if (accounts.Count == 0) return false;
        var records = ReadCachedDays(today);
        var month = KuaishouPlayWindow.PreviousMonth(today).Start;
        return accounts.Any(account => KuaishouPlayWindow.CollectionRanges(
            today, SuccessfulDays(records, account), now.Hour, refreshRollingWindow: false).Count > 0 ||
            BillDue(account, today, month));
    }

    [RelayCommand(CanExecute = nameof(CanUpdate))]
    private Task UpdateAll() => CollectAsync(null, refreshRollingWindow: true);

    [RelayCommand(CanExecute = nameof(CanUpdateAccount), AllowConcurrentExecutions = true)]
    private Task UpdateAccount(string? key) => CollectAsync(key, refreshRollingWindow: true);

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        _cts?.Cancel();
        NotifyUpdateState();
    }

    [RelayCommand]
    private void ShowSevenDays() => SetRange(7);

    [RelayCommand]
    private void ShowThirtyDays() => SetRange(30);

    [RelayCommand]
    private void SelectTab(string? key)
    {
        _selectedKey = key ?? string.Empty;
        var showAllAccounts = _selectedKey.Length == 0;
        if (CompareAccounts != showAllAccounts)
            CompareAccounts = showAllAccounts;
        else
            Rebuild();
    }

    private string _selectedKey = string.Empty;

    private bool CanUpdate() => !IsBusy;
    private bool CanUpdateAccount(string? key) =>
        !string.IsNullOrWhiteSpace(key) && !_updatingAccounts.Contains(key) && _cts?.IsCancellationRequested != true;
    private bool CanStop() => IsBusy && _cts?.IsCancellationRequested != true;

    private void NotifyUpdateState()
    {
        IsBusy = _updatingAccounts.Count > 0;
        foreach (var card in Cards)
            card.SetUpdating(_updatingAccounts.Contains(card.Key));
        UpdateAllCommand.NotifyCanExecuteChanged();
        UpdateAccountCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    partial void OnRangeDaysChanged(int value) => OnPropertyChanged(nameof(RangeTitle));

    private void SetRange(int days)
    {
        RangeDays = days;
        Rebuild();
    }

    private bool BillDue(AnalyticsAccount account, DateOnly today, DateOnly month)
    {
        var key = KuaishouPlayBoard.Key(account);
        return (!_billAttempts.TryGetValue(key, out var attempted) || attempted.Date != today) &&
            (KuaishouMonthlyBillCache.Load(_repository, account, month) is not { } cached ||
             DateOnly.FromDateTime(cached.CollectedAt.LocalDateTime) != today);
    }

    private async Task CollectAsync(string? onlyKey, bool refreshRollingWindow)
    {
        if (onlyKey is null ? !CanUpdate() : !CanUpdateAccount(onlyKey)) return;
        var accounts = Accounts().Where(account => onlyKey is null ||
            string.Equals(KuaishouPlayBoard.Key(account), onlyKey, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(KuaishouPlayBoard.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (accounts.Length == 0)
        {
            StatusMessage = "没有可更新的快手分账账号。";
            return;
        }

        var cancellation = _cts ??= new CancellationTokenSource();
        var token = cancellation.Token;
        var keys = accounts.Select(KuaishouPlayBoard.Key).ToArray();
        foreach (var key in keys)
            _updatingAccounts.Add(key);
        NotifyUpdateState();

        var scope = onlyKey is null ? "" : KuaishouPlayBoard.Label(accounts[0]) + " · ";
        var failures = new List<string>();
        var written = 0;
        var billsUpdated = 0;
        string summary;
        try
        {
            var now = DateTime.Now;
            var today = DateOnly.FromDateTime(now);
            var (monthStart, monthEnd) = KuaishouPlayWindow.PreviousMonth(today);
            var records = ReadCachedDays(today);
            foreach (var account in accounts)
            {
                token.ThrowIfCancellationRequested();
                var label = KuaishouPlayBoard.Label(account);
                var key = KuaishouPlayBoard.Key(account);
                var ranges = KuaishouPlayWindow.CollectionRanges(
                    today, SuccessfulDays(records, account), now.Hour, refreshRollingWindow);
                var playErrors = new List<string>();
                foreach (var (start, end) in ranges)
                {
                    token.ThrowIfCancellationRequested();
                    StatusMessage = "正在采集 " + label;
                    try
                    {
                        var plays = await _coordinator.RunExclusiveAsync(
                            key,
                            ct => _collectPlays(account, start, end, ct), token);
                        token.ThrowIfCancellationRequested();
                        written += KuaishouPlayStore.Save(_repository, account, plays, today);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        var reason = $"{start:MM-dd} 至 {end:MM-dd} 播放量更新失败，{ex.Message}";
                        playErrors.Add(reason);
                        failures.Add(label + " · " + reason);
                        StatusMessage = failures[^1];
                    }
                }
                if (playErrors.Count > 0)
                    _playErrors[key] = string.Join(Environment.NewLine, playErrors);
                else if (ranges.Count > 0)
                    _playErrors.Remove(key);
                token.ThrowIfCancellationRequested();
                var updateBill = refreshRollingWindow || BillDue(account, today, monthStart);
                if (updateBill)
                {
                    StatusMessage = "正在查询月结账单 " + label;
                    try
                    {
                        var bill = await _coordinator.RunExclusiveAsync(key,
                            ct => _collectBill(account, monthStart, monthEnd, ct), token);
                        token.ThrowIfCancellationRequested();
                        KuaishouMonthlyBillCache.Save(_repository, account, bill);
                        _billAttempts[key] = (today, null);
                        billsUpdated++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _billAttempts[key] = (today, ex.Message);
                        failures.Add($"{label}账单：{ex.Message}");
                    }
                }
                if (ranges.Count > 0 || updateBill) LoadCached();
            }
            LoadCached();
            summary = $"更新结束，写入 {written} 天播放量，核对 {billsUpdated} 个账号的月结账单。" +
                (failures.Count == 0 ? "" : $" {string.Join(" ", failures)}");
        }
        catch (OperationCanceledException)
        {
            LoadCached();
            summary = "已停止。已经写入的播放量仍保留。";
        }
        catch (Exception ex)
        {
            summary = $"更新失败：{ex.Message}";
        }
        finally
        {
            foreach (var key in keys)
                _updatingAccounts.Remove(key);
            if (_updatingAccounts.Count == 0)
            {
                _cts = null;
                cancellation.Dispose();
            }
            NotifyUpdateState();
        }

        var remaining = _updatingAccounts.Count;
        StatusMessage = remaining == 0 ? scope + summary
            : $"还有 {remaining} 个账号正在更新。{scope}{summary}";
    }

    private void LoadCached()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _accounts = Accounts();
        _bills.Clear();
        var month = KuaishouPlayWindow.PreviousMonth(today).Start;
        foreach (var account in _accounts)
            if (KuaishouMonthlyBillCache.Load(_repository, account, month) is { } bill)
                _bills[KuaishouPlayBoard.Key(account)] = bill;
        var ids = _accounts.Select(account => account.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _records = ReadCachedDays(today)
            .Where(record => ids.Contains(record.AccountId) &&
                             record.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
            .ToArray();
        if (!string.IsNullOrEmpty(_selectedKey) && _accounts.All(account => KuaishouPlayBoard.Key(account) != _selectedKey))
        {
            SelectTab(null);
            return;
        }
        Rebuild();
    }

    private void Rebuild()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var (monthStart, monthEnd) = KuaishouPlayWindow.PreviousMonth(today);
        PreviousMonthRangeText = $"{monthStart:yyyy-MM-dd} 至 {monthEnd:yyyy-MM-dd}";
        var board = KuaishouPlayBoard.Build(_accounts, _records, today, RangeDays, null);
        var billGroups = _bills.Where(item => item.Value.Month == monthStart)
            .GroupBy(item => item.Value.SupplierId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (
                Owner: group.Select(item => item.Key).OrderBy(key => key, StringComparer.Ordinal).First(),
                Latest: group.MaxBy(item => item.Value.CollectedAt).Value,
                Shared: group.Count() > 1), StringComparer.Ordinal);
        Replace(Cards, board.Cards.OrderByDescending(card => card.Key == SelectedKey).Select(card =>
        {
            _bills.TryGetValue(card.Key, out var bill);
            if (bill?.Month != monthStart) bill = null;
            _billAttempts.TryGetValue(card.Key, out var attempted);
            var hideSharedBill = false;
            var sharedSupplier = false;
            if (bill is not null)
            {
                var group = billGroups[bill.SupplierId];
                hideSharedBill = group.Owner != card.Key;
                sharedSupplier = group.Shared;
                bill = group.Latest;
            }
            var row = new KuaishouPlayCardViewModel(card, UpdateAccountCommand, bill, hideSharedBill, sharedSupplier,
                attempted.Date == today ? attempted.Error : null, PreviousMonthRangeText, _playErrors.GetValueOrDefault(card.Key));
            row.SetUpdating(_updatingAccounts.Contains(card.Key));
            return row;
        }));
        var accounts = board.Series.Select((item, index) => new AnalyticsAccountSeries(item.Key,
            new AnalyticsChartSeries(item.Name, Color.Parse(Palette[index % Palette.Length]),
                item.Points.Select(point => AnalyticsChartPoint.ForPlayback(
                    point.Date.ToString("MM-dd"),
                    point.Views is long views ? views : double.NaN,
                    point.Date.ToString("yyyy-MM-dd"))).ToArray())))
            .ToArray();
        var selected = accounts.FirstOrDefault(account => account.Key == _selectedKey);
        var latest = _records.Where(record => record.Status == AnalyticsRecordStatus.Success)
            .Select(record => (DateTimeOffset?)record.CollectedAt).Max();
        LastCollectedText = latest is { } time ? $"最近拉取 · {time.ToLocalTime():yyyy-MM-dd HH:mm}" : "最近拉取 · 暂无记录";
        ChartScope = CompareAccounts ? "全部账号 · 悬停查看各账号数据" : selected?.Series.Name ?? "全部账号";
        ChartSeries = CompareAccounts ? accounts.Select(account => account.Series).ToArray()
            : [selected?.Series ?? AnalyticsDashboardSummary.Aggregate(accounts, "全部账号")];
        OverviewSeries = accounts;
    }

    private IReadOnlyList<DailyAnalyticsRecord> ReadCachedDays(DateOnly today) =>
        _repository.ListDaily(KuaishouPlayWindow.CacheStart(today), KuaishouPlayWindow.End(today));

    private static IEnumerable<DateOnly> SuccessfulDays(IReadOnlyList<DailyAnalyticsRecord> records, AnalyticsAccount account) =>
        records.Where(record => record.AccountId.Equals(account.Id, StringComparison.OrdinalIgnoreCase) &&
                                record.Platform == account.Platform &&
                                record.Status == AnalyticsRecordStatus.Success &&
                                record.SeriesViewsTotal.HasValue)
            .Select(record => record.MetricDate);

    private IReadOnlyList<AnalyticsAccount> Accounts() => _accountProvider()
        .Where(account => account.Platform is PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue)
        .ToArray();

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values) target.Add(value);
    }
}

public sealed class KuaishouPlayCardViewModel : ObservableObject
{
    private string _updateText = "更新";

    public KuaishouPlayCardViewModel(KuaishouPlayCard card, IAsyncRelayCommand<string?> update,
        KuaishouMonthlyBill? bill, bool hideSharedBill, bool sharedSupplier, string? billError, string monthRange,
        string? playError = null)
    {
        Key = card.Key;
        Title = card.Name;
        Edition = card.Edition;
        TotalText = card.TotalText;
        CoverageText = card.CoverageText;
        LatestText = card.LatestText;
        UpdateError = string.Join(Environment.NewLine, new[] { playError, billError is null ? null : $"账单更新失败，{billError}" }
            .Where(message => !string.IsNullOrWhiteSpace(message)));
        BillText = hideSharedBill ? "共用结算主体" : bill is null ? (billError is null ? "待更新" : "更新失败") :
            bill.Amount is { } amount ? $"¥{amount:N2}" : "暂无账单";
        BillDetail = billError is not null ? (bill is null ? "" : "显示缓存") : bill?.Status ?? "";
        BillTooltip = string.Join(Environment.NewLine, new[] { bill?.SupplierName, bill?.Status,
            bill is null ? null : $"最近核对 {bill.CollectedAt.ToLocalTime():yyyy-MM-dd HH:mm}", billError }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        var (price, reason) = card.PricePerTenThousand(bill?.Amount, sharedSupplier);
        MonthlyPriceText = price is { } value ? $"¥{value:N2}" : "—";
        var views = card.HasCompleteMonth ? card.MonthViews : null;
        var attributableAmount = sharedSupplier ? null : bill?.Amount;
        MonthlyCopyText = string.Join(Environment.NewLine,
            $"昵称：{Title.ReplaceLineEndings(" ")}（{Edition}）",
            $"播放量：{views?.ToString(CultureInfo.InvariantCulture) ?? "—"}",
            $"金额：{attributableAmount?.ToString("F2", CultureInfo.InvariantCulture) ?? "—"}",
            $"万播：{price?.ToString("F2", CultureInfo.InvariantCulture) ?? "—"}");
        MonthlyPriceTooltip = price.HasValue
            ? $"{monthRange}\n账单金额 ¥{bill!.Amount:N2}（{bill.Status}）\n播放次数 {card.MonthViews:N0}\n单位为元／万次播放" +
              (billError is null ? "" : "\n账单金额来自上次成功查询")
            : reason ?? "";
        EditionBackground = card.Edition == "企业" ? "#FFF7ED" : "#EFF6FF";
        EditionForeground = card.Edition == "企业" ? "#C2410C" : "#1D4ED8";
        UpdateCommand = update;
    }

    public string Key { get; }
    public string Title { get; }
    public string Edition { get; }
    public string TotalText { get; }
    public string CoverageText { get; }
    public bool HasPartialMonth => CoverageText.Length > 0;
    public string LatestText { get; }
    public string UpdateError { get; }
    public bool HasUpdateError => UpdateError.Length > 0;
    public string BillText { get; }
    public string BillDetail { get; }
    public bool HasBillDetail => BillDetail.Length > 0;
    public string BillTooltip { get; }
    public string MonthlyPriceText { get; }
    public string MonthlyPriceTooltip { get; }
    public string MonthlyCopyText { get; }
    public string EditionBackground { get; }
    public string EditionForeground { get; }
    public IAsyncRelayCommand<string?> UpdateCommand { get; }
    public string UpdateText => _updateText;

    internal void SetUpdating(bool updating) =>
        SetProperty(ref _updateText, updating ? "更新中…" : "更新", nameof(UpdateText));
}
