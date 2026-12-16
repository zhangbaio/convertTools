using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using ShortDrama.Core.Models;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouReleaseDispatchTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void BusinessDayPoolRetainsEligibleDramasAndRefreshesOrdering()
    {
        var state = NewState();
        var existing = Enumerable.Range(1, 7).Select(i => Drama(i.ToString(), Started.AddMinutes(-i), 40)).ToArray();
        var excluded = Drama("short", Started.AddMinutes(-1), 29);
        state.RecordRefresh([excluded, .. existing.Reverse()], Started);

        Assert.Equal(new[] { "1", "2", "3", "4", "5", "6", "7" }, PendingIds(state));
        var newDrama = Drama("next", Started.AddMinutes(1), 30);
        var duplicate = newDrama with { Kind = "mj" };
        var lateHistory = Drama("history", Started.AddMinutes(-20), 40);
        state.RecordRefresh([duplicate, .. existing, newDrama, lateHistory], Started.AddMinutes(2));

        Assert.Equal(new[] { "next", "1", "2", "3", "4", "5", "6", "7", "history" }, PendingIds(state));
        Assert.Single(state.Assignments.Values, item => item.Release.Drama.BookId == "next");
    }

    [Fact]
    public void PendingDramasAreReevaluatedAfterChangesAndPersistThroughRestart()
    {
        var state = NewState();
        state.RecordRefresh([Drama("baseline", Started.AddDays(-1), 40)], Started);
        state.RecordRefresh([Drama("next", Started.AddMinutes(1), 20)], Started.AddMinutes(2));
        Assert.Empty(state.Pending());

        var restored = JsonSerializer.Deserialize<KuaishouReleaseState>(JsonSerializer.Serialize(state))!;
        restored.Options = restored.Options with { Filters = restored.Options.Filters with { MinimumEpisodes = 20 } };
        Assert.Equal(new[] { "next" }, PendingIds(restored));
        restored.RecordRefresh([Drama("next", Started.AddMinutes(1), 20)], Started.AddMinutes(3));
        Assert.Single(restored.Pending());
    }

    [Fact]
    public void FailureLimitCountsOnlyDistinctTerminalUploadFailuresPerAccount()
    {
        var state = NewState();
        void Finish(string id, string account, KuaishouReleaseResult outcome)
        {
            var item = new KuaishouReleaseAssignment(Drama(id, Started, 40), Started)
                { Stage = KuaishouReleaseStage.Running, AccountId = account };
            state.Finish(item, outcome, "测试结果");
            state.Finish(item, outcome, "重复通知");
        }

        Finish("download", "A", KuaishouReleaseResult.Failed);
        Finish("waiting", "A", KuaishouReleaseResult.Pending);
        Assert.False(state.Failures.ContainsKey("A"));
        for (var i = 0; i < 4; i++) Finish(i.ToString(), "A", KuaishouReleaseResult.UploadFailed);
        Finish("success", "A", KuaishouReleaseResult.Uploaded);
        Assert.Equal(4, state.Failures["A"].Count);
        Finish("upload5", "A", KuaishouReleaseResult.UploadFailed);
        Finish("other", "B", KuaishouReleaseResult.UploadFailed);

        var restored = JsonSerializer.Deserialize<KuaishouReleaseState>(JsonSerializer.Serialize(state))!;
        Assert.True(restored.IsPaused("A"));
        Assert.Equal(5, restored.Failures["A"].Count);
        Assert.False(restored.IsPaused("B"));
        Assert.Equal(1, restored.Failures["B"].Count);
        restored.Failures.Remove("A");
        Assert.False(restored.IsPaused("A"));
    }

    [Theory]
    [InlineData(30, 500, 20, "都市", "甲作者", "简介", "Eligible")]
    [InlineData(200, 500, 20, "奇幻", "甲作者", "简介", "Eligible")]
    [InlineData(29, 500, 20, "都市", "甲作者", "简介", "Excluded")]
    [InlineData(201, 500, 20, "都市", "甲作者", "简介", "Excluded")]
    [InlineData(40, 499, 20, "都市", "甲作者", "简介", "Excluded")]
    [InlineData(40, 500, 19, "都市", "甲作者", "简介", "Excluded")]
    [InlineData(40, 500, 20, "都市，悬疑", "甲作者", "简介", "Excluded")]
    [InlineData(40, 500, 20, "都市", "某禁止作者", "简介", "Excluded")]
    [InlineData(40, 500, 20, "都市", "甲作者", "有排除题材", "Excluded")]
    [InlineData(40, 0, 20, "都市", "甲作者", "简介", "MissingData")]
    public void FiltersCombineBoundsInclusionAndExclusion(int episodes, int plays, int favorites, string categories,
        string author, string intro, string expected)
    {
        var filters = new KuaishouReleaseFilters(30, 200, 500, 20, "都市、奇幻", "悬疑", "禁止作者", "排除题材");
        Assert.Equal(expected, filters.Evaluate(new("book", "剧名", categories, episodes, intro, "",
            author, FavoriteCount: favorites, PlayCount: plays)).ToString());
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(2, 1)]
    public void SharedSlotsReserveNewestForSecondAccount(int pending, int expected)
    {
        var dramas = Enumerable.Range(1, 8).Select(i => Drama(i.ToString(), Started.AddMinutes(i), 40));
        var plan = KuaishouReleasePlanner.Plan(NewState().Options,
            [new("A", 5, 2, pending), new("B", 5, 0, 0)], dramas, 4 - pending);
        Assert.Equal(expected, plan.Count(item => item.AccountId == "A"));
        Assert.Equal("8", Assert.Single(plan, item => item.AccountId == "B").Release.Drama.BookId);
        Assert.Equal(plan.Count, plan.Select(item => item.Release.Key).Distinct().Count());
    }

    [Fact]
    public void RoundRobinHonorsBatchAndRating()
    {
        var options = NewState().Options with { RoundRobin = true, BatchSize = 2, Strategy = "rating" };
        var dramas = Enumerable.Range(1, 5).Select(i => Drama(i.ToString(), Started, 40))
            .Select(item => item with { Drama = item.Drama with { Rating = decimal.Parse(item.Drama.BookId) } });
        var accounts = new ReleaseCapacity[] { new("A", 5, 0, 0), new("B", 5, 0, 0) };
        var plan = KuaishouReleasePlanner.Plan(options, accounts, dramas, 5);
        Assert.Equal(new[] { "A", "B", "A", "B" }, plan.Select(item => item.AccountId));
        Assert.Equal(new[] { "5", "4", "3", "2" }, plan.Select(item => item.Release.Drama.BookId));
        Assert.Empty(KuaishouReleasePlanner.Plan(options, accounts, dramas, 0));
    }

    [Fact]
    public void ExpiredLoginReleasesOnlyUnstartedWork()
    {
        var state = NewState();
        state.RecordRefresh([Drama("1", Started, 42), Drama("2", Started, 40), Drama("3", Started, 41)], Started);
        var items = state.Pending().ToArray();
        foreach (var item in items)
        {
            item.AccountId = "A";
            item.Stage = KuaishouReleaseStage.Reserved;
        }
        items[1].Project = "existing";
        items[1].Stage = KuaishouReleaseStage.Queued;
        items[2].Stage = KuaishouReleaseStage.Running;
        Assert.True(state.ReleaseUnstarted(new HashSet<string> { "A" }));
        Assert.Equal(KuaishouReleaseStage.Pending, items[0].Stage);
        Assert.Equal(KuaishouReleaseStage.WaitingLogin, items[1].Stage);
        Assert.Equal(KuaishouReleaseStage.Running, items[2].Stage);
        Assert.False(state.ReleaseUnstarted(new HashSet<string> { "A" }));
    }

    [Fact]
    public void BusinessDayResetsFailuresAndFiltersRatings()
    {
        var state = NewState();
        var now = new DateTimeOffset(2026, 12, 10, 7, 59, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 10)));
        state.BeginDay(now);
        state.Failures["A"] = new(5, true, "测试");
        state.BeginDay(now.AddSeconds(30));
        Assert.True(state.IsPaused("A"));
        state.BeginDay(now.AddMinutes(1));
        Assert.False(state.IsPaused("A"));
        var filters = state.Options.Filters with { MinimumRating = 8, MaximumRating = 9 };
        var drama = Drama("1", Started, 40).Drama;
        Assert.Equal(KuaishouReleaseMatch.MissingData, filters.Evaluate(drama));
        Assert.Equal(KuaishouReleaseMatch.Eligible, filters.Evaluate(drama with { Rating = 8.5m }));
        Assert.Equal(KuaishouReleaseMatch.Excluded, filters.Evaluate(drama with { Rating = 9.5m }));
    }

    private static KuaishouReleaseState NewState() => new()
    {
        Options = new("playlet", true, true, ["A", "B", "C", "D"],
            KuaishouReleaseFilters.Empty with { MinimumEpisodes = 30, MaximumEpisodes = 200 }, FailureLimit: 5)
    };

    [Fact]
    public void AccountOrderContinuesAfterTheLastAssignmentAcrossRestart()
    {
        var state = NewState();
        state.LastAccount = "B";
        var restored = JsonSerializer.Deserialize<KuaishouReleaseState>(JsonSerializer.Serialize(state))!;
        Assert.Equal(new[] { "C", "D", "A", "B" }, restored.AccountOrder(restored.Options.AccountIds));
        Assert.Equal(new[] { "A", "D" }, restored.AccountOrder(["A", "D"]));
    }

    private static KuaishouRelease Drama(string id, DateTimeOffset time, int episodes) =>
        new("playlet", "aiju", new(id, $"剧{id}", "都市", episodes, "简介", "", PublishTime: time.ToString("O")), 0);

    private static string[] PendingIds(KuaishouReleaseState state) =>
        state.Pending().Select(item => item.Release.Drama.BookId).ToArray();
}
