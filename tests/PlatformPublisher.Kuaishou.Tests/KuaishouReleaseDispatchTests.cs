using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using ShortDrama.Core.Models;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouReleaseDispatchTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(8));
    private static readonly string[] Feeds = ["playlet|aiju", "playlet|mj"];

    [Fact]
    public void FirstRefreshKeepsOnlyTheNewestEligibleDramasAndLaterRefreshDoesNotBackfill()
    {
        var state = NewState();
        var existing = Enumerable.Range(1, 7).Select(i => Drama(i.ToString(), Started.AddMinutes(-i), 40)).ToArray();
        var excluded = Drama("short", Started.AddMinutes(-1), 29);
        state.RecordRefresh([excluded, .. existing.Reverse()], Feeds, Started, 4, new HashSet<string> { "剧1" });

        Assert.Equal(new[] { "2", "3", "4", "5" }, PendingIds(state));
        var newDrama = Drama("next", Started.AddMinutes(1), 30);
        var duplicate = newDrama with { Kind = "mj" };
        var lateHistory = Drama("history", Started.AddMinutes(-20), 40);
        state.RecordRefresh([duplicate, .. existing, newDrama, lateHistory], Feeds, Started.AddMinutes(2), 4);

        Assert.Equal(new[] { "next", "2", "3", "4", "5" }, PendingIds(state));
        Assert.Single(state.Assignments.Values, item => item.Release.Drama.BookId == "next");
    }

    [Fact]
    public void PendingDramasAreReevaluatedAfterChangesAndPersistThroughRestart()
    {
        var state = NewState();
        state.RecordRefresh([Drama("baseline", Started, 40)], Feeds, Started, 0);
        state.RecordRefresh([Drama("next", Started.AddMinutes(1), 20)], Feeds, Started.AddMinutes(2), 4);
        Assert.Empty(state.Pending());

        var restored = JsonSerializer.Deserialize<KuaishouReleaseState>(JsonSerializer.Serialize(state))!;
        restored.Options = restored.Options with { Filters = restored.Options.Filters with { MinimumEpisodes = 20 } };
        Assert.Equal(new[] { "next" }, PendingIds(restored));
        restored.RecordRefresh([Drama("next", Started.AddMinutes(1), 20)], Feeds, Started.AddMinutes(3), 4);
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
        Assert.False(state.Failures.ContainsKey("A"));
        for (var i = 0; i < 5; i++) Finish($"upload{i}", "A", KuaishouReleaseResult.UploadFailed);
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

    private static KuaishouReleaseState NewState() => new()
    {
        Options = new("playlet", true, true, ["A", "B", "C", "D"],
            KuaishouReleaseFilters.Empty with { MinimumEpisodes = 30, MaximumEpisodes = 200 })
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
