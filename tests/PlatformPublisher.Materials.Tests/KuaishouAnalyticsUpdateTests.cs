using Microsoft.Data.Sqlite;
using PlatformPublisher.Analytics.Models;
using PlatformPublisher.Analytics.Services;
using PlatformPublisher.Analytics.Storage;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.ViewModels;
using Xunit;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouAnalyticsUpdateTests
{
    [Fact]
    public async Task DifferentAccountsCanUpdateTogetherAndEachButtonTracksItsOwnRun()
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        var first = fixture.Row("first");
        var second = fixture.Row("second");
        var firstRun = first.UpdateCommand.ExecuteAsync(first.Key);

        Assert.Equal("更新中…", first.UpdateText);
        Assert.False(first.UpdateCommand.CanExecute(first.Key));
        Assert.True(second.UpdateCommand.CanExecute(second.Key));
        Assert.False(vm.UpdateAllCommand.CanExecute(null));
        await first.UpdateCommand.ExecuteAsync(first.Key);
        Assert.Equal(new[] { "first" }, fixture.Requests);

        var secondRun = second.UpdateCommand.ExecuteAsync(second.Key);
        Assert.Equal(new[] { "first", "second" }, fixture.Requests);
        Assert.Equal("更新中…", second.UpdateText);

        fixture.Finish("first", 25);
        await firstRun.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.IsBusy);
        Assert.Equal("更新", fixture.Row("first").UpdateText);
        Assert.Equal("25", fixture.Row("first").LatestText);
        Assert.True(first.UpdateCommand.CanExecute(first.Key));
        Assert.Equal("更新中…", fixture.Row("second").UpdateText);
        Assert.False(second.UpdateCommand.CanExecute(second.Key));

        fixture.Finish("second", 42);
        await secondRun.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsBusy);
        Assert.True(vm.UpdateAllCommand.CanExecute(null));
        Assert.Equal("25", fixture.Row("first").LatestText);
        Assert.Equal("42", fixture.Row("second").LatestText);
    }

    [Fact]
    public async Task FailedPlayRequestStaysOnItsOwnRowUntilSuccessfulRetry()
    {
        using var fixture = new Fixture();
        var row = fixture.Row("first");
        var run = row.UpdateCommand.ExecuteAsync(row.Key);
        fixture.Fail("first");
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.ViewModel.ShowSevenDaysCommand.Execute(null);
        Assert.Contains("测试失败", fixture.Row("first").UpdateError);
        Assert.Empty(fixture.Row("second").UpdateError);
        var retry = row.UpdateCommand.ExecuteAsync(row.Key);
        fixture.Finish("first", 9);
        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(fixture.Row("first").UpdateError);
    }

    [Fact]
    public async Task StopCancelsAllActiveAccountUpdatesAndRestoresTheirButtons()
    {
        using var fixture = new Fixture();
        var vm = fixture.ViewModel;
        var first = fixture.Row("first");
        var second = fixture.Row("second");
        var firstRun = first.UpdateCommand.ExecuteAsync(first.Key);
        var secondRun = second.UpdateCommand.ExecuteAsync(second.Key);

        Assert.True(vm.StopCommand.CanExecute(null));
        vm.StopCommand.Execute(null);
        Assert.All(fixture.Tokens, token => Assert.True(token.IsCancellationRequested));
        Assert.False(second.UpdateCommand.CanExecute(second.Key));
        fixture.Finish("first", 5);
        await firstRun.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Finish("second", 7);
        await secondRun.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(vm.IsBusy);
        Assert.False(vm.StopCommand.CanExecute(null));
        Assert.All(vm.Cards, card =>
        {
            Assert.Equal("更新", card.UpdateText);
            Assert.True(card.UpdateCommand.CanExecute(card.Key));
            Assert.Equal("0", card.LatestText);
        });
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ks-analytics-updates-");
        private readonly AnalyticsAccount[] _accounts =
        [
            new("first", PublishPlatform.KuaishouPersonalRevenue, "first", ""),
            new("second", PublishPlatform.KuaishouEnterpriseRevenue, "second", ""),
        ];
        private readonly Dictionary<string, TaskCompletionSource<IReadOnlyDictionary<DateOnly, long>>> _pending = new();
        private readonly DateOnly _today = DateOnly.FromDateTime(DateTime.Now);

        public AnalyticsViewModel ViewModel { get; }
        public List<string> Requests { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];

        public Fixture()
        {
            var repository = new AnalyticsRepository(Path.Combine(_root.FullName, "analytics.db"));
            var now = DateTimeOffset.Now;
            foreach (var account in _accounts)
            {
                for (var day = KuaishouPlayWindow.CacheStart(_today); day < _today; day = day.AddDays(1))
                {
                    repository.UpsertDaily(new DailyAnalyticsRecord
                    {
                        Platform = account.Platform, AccountId = account.Id, MetricDate = day,
                        Status = AnalyticsRecordStatus.Success, CollectedAt = now, SeriesViewsTotal = 0,
                    });
                }
                KuaishouMonthlyBillCache.Save(repository, account, new(KuaishouPlayWindow.PreviousMonth(_today).Start,
                    account.Id, "", 0, "", now));
            }

            ViewModel = new AnalyticsViewModel(repository, new(), (account, _, _, token) =>
            {
                var pending = new TaskCompletionSource<IReadOnlyDictionary<DateOnly, long>>(TaskCreationOptions.RunContinuationsAsynchronously);
                Requests.Add(account.Id);
                Tokens.Add(token);
                _pending.Add(account.Id, pending);
                return pending.Task;
            }, (account, month, _, _) =>
                Task.FromResult(new KuaishouMonthlyBill(month, account.Id, "", 0, "", now)));
            ViewModel.Bind(() => _accounts);
            ViewModel.RefreshAccountNames();
        }

        public KuaishouPlayCardViewModel Row(string accountId) => ViewModel.Cards.Single(card => card.Title == accountId);

        public void Fail(string accountId)
        {
            var pending = _pending[accountId];
            _pending.Remove(accountId);
            pending.SetException(new InvalidOperationException("测试失败"));
        }

        public void Finish(string accountId, long plays) =>
            _pending[accountId].SetResult(new Dictionary<DateOnly, long> { [_today.AddDays(-1)] = plays });

        public void Dispose()
        {
            if (ViewModel.StopCommand.CanExecute(null))
                ViewModel.StopCommand.Execute(null);
            ViewModel.Bind(() => []);
            SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }
}
