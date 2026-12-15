using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouOnlineCacheTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ks-cache-test-");
    private readonly PlatformDatabase _database;
    private readonly KuaishouOnlineScope _scope = new("first", PublishPlatform.KuaishouPersonalRevenue, "uid1");
    private readonly KuaishouOnlineSnapshot _snapshot = new(DateTimeOffset.UtcNow,
        [new("42", "示例", "", "已下架", "审核未通过", "剧名不合规", "漫剧", "", false, true)]);

    public KuaishouOnlineCacheTests()
    {
        _database = new PlatformDatabase(Path.Combine(_folder.FullName, "main.db"));
        PlatformDatabaseInitializer.EnsureMainDatabase(_database);
    }

    [Fact]
    public async Task RestartAndDeleteAreScopedByAccount()
    {
        var cache = new KuaishouOnlineCache(_database);
        var other = _scope with { AccountId = "second" };
        await cache.SaveAsync(_scope, _snapshot, default);
        var key = KuaishouOnlineCache.CoverKey("https://example.org/cover.png");
        await cache.SaveCoverAsync(_scope, key, [1, 2], default);
        cache = new(new PlatformDatabase(_database.Path));
        Assert.Equal(_snapshot.Rows[0], (await cache.LoadAsync(_scope, default))!.Rows[0]);
        Assert.Equal(new byte[] { 1, 2 }, await cache.ReadAsync(_scope, key, default));
        Assert.Null(await cache.LoadAsync(other, default));
        Assert.Null(await cache.LoadAsync(_scope with { UserId = "uid2" }, default));
        Assert.Null(await cache.LoadAsync(_scope with { Platform = PublishPlatform.KuaishouEnterpriseRevenue }, default));
        await cache.SaveAsync(other, _snapshot, default);
        await cache.RemoveAsync(_scope.AccountId);
        Assert.Null(await cache.LoadAsync(_scope, default));
        Assert.Null(await cache.ReadAsync(_scope, key, default));
        Assert.NotNull(await cache.LoadAsync(other, default));
    }

    [Fact]
    public async Task CancelledSavePreservesCompleteSnapshotAndRefreshCanClearReasons()
    {
        var cache = new KuaishouOnlineCache(_database);
        await cache.SaveAsync(_scope, _snapshot, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.SaveAsync(_scope, _snapshot with { Rows = [] }, new CancellationToken(true)));
        Assert.Single((await cache.LoadAsync(_scope, default))!.Rows);
        var updated = _snapshot.Rows[0] with { Audit = "审核通过", Reason = "" };
        await cache.SaveAsync(_scope, _snapshot with { Rows = [updated] }, default);
        Assert.Equal("—", (await cache.LoadAsync(_scope, default))!.Rows[0].DisplayReason);
    }

    [Fact]
    public void FreshnessUsesLastFullSyncAndExpiresAtTenMinutes()
    {
        Assert.True(_snapshot.Fresh(_snapshot.Synced.AddMinutes(9)));
        Assert.False(_snapshot.Fresh(_snapshot.Synced.AddMinutes(10)));
        Assert.False(_snapshot.Fresh(_snapshot.Synced.AddSeconds(-1)));
    }

    public void Dispose() => _folder.Delete(true);
}
