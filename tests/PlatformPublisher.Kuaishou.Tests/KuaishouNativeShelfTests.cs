using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouNativeShelfTests
{
    [Fact]
    public void Queue_keeps_native_and_legacy_records_distinct_and_preserves_concurrent_registrations()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var storage = new AccountJsonSettingStore(new PlatformDatabase(Path.Combine(folder.FullName, "queue.db")));
            var queue = new KuaishouOnlineQueueStore(storage);
            var platform = PublishPlatform.KuaishouEnterpriseRevenue;
            var job = new PublishJob { AccountId = "account-a", Platform = platform };
            storage.Save(job.AccountId, "kuaishou.enterprise.online.queue", new[] { new { id = ":42", miniSeriesId = "42" } });

            var config = new KuaishouPersonalConfig { AutoOnlineEnabled = true };
            var state = new KuaishouPersonalUploadState
            {
                MiniSeriesId = "42", NativeDraft = new(), ReviewSubmitted = true, SubmittedAt = DateTimeOffset.UtcNow,
            };
            var native = queue.Register(job, "短剧", folder.FullName, folder.FullName, state, config)!;
            var lastUpdated = native.UpdatedAt;
            state.MiniSeriesId = "43";
            queue.Register(job, "另一部短剧", folder.FullName, folder.FullName, state, config);
            native.Status = "online";
            queue.SaveProcessed(job.AccountId, platform, native, lastUpdated);

            state.MiniSeriesId = "42";
            Assert.Equal("online", queue.Register(job, "短剧", folder.FullName, folder.FullName, state, config)!.Status);
            var records = queue.Load(job.AccountId, platform);
            Assert.Equal(3, records.Count);
            Assert.Contains(records, item => item.Id == ":42" && item.Portal == KuaishouOperatorPortal.Legacy);
            Assert.Contains(records, item => item.Id == "native:42" && item.Portal == KuaishouOperatorPortal.Native);
            Assert.Contains(records, item => item.Id == "native:43");
            Assert.Empty(queue.Load("account-b", platform));
            Assert.Empty(queue.Load(job.AccountId, PublishPlatform.KuaishouPersonalRevenue));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task Scheduled_round_uses_native_filters_and_skips_ineligible_rows()
    {
        var gateway = new ShelfGateway();
        gateway.Rows[42] = new(4, 2);
        gateway.Rows[43] = new(3, 2);
        gateway.Rows[44] = new(4, 2, Allowed: false);
        gateway.Rows[45] = new(4, 2, ScheduledAt: 1234567890);
        gateway.Rows[46] = new(4, 3);

        var result = await KuaishouScheduledShelfService.RunApiRoundAsync(gateway, true, 5, null, CancellationToken.None);

        Assert.Equal(new KuaishouScheduledShelfResult(1, 0, 3, 4), result);
        Assert.Equal(new long[] { 42 }, gateway.Writes);
        Assert.Equal(1, gateway.Rows[42].Status);
        Assert.All(gateway.ListFilters, filter =>
        {
            Assert.Equal(2, filter.GetProperty("seriesStatus").GetInt32());
            Assert.Equal(4, filter.GetProperty("seriesAuditStatus").GetInt32());
            Assert.Equal(20, filter.GetProperty("pageQueryParam").GetProperty("pageSize").GetInt32());
        });
    }

    [Fact]
    public async Task Manual_list_loads_all_pages_and_only_returns_eligible_series()
    {
        var gateway = new ShelfGateway { FilterAndPaginate = true };
        for (var id = 1; id <= 25; id++)
            gateway.Rows[id] = new(4, 2);
        gateway.Rows[26] = new(4, 3);
        gateway.Rows[27] = new(4, 2, ScheduledAt: 100);
        gateway.Rows[28] = new(4, 2, Allowed: false);
        gateway.Rows[29] = new(3, 2);
        gateway.Rows[30] = new(4, 1);

        var targets = await KuaishouManualShelfService.ListAsync(gateway, KuaishouOperatorPortal.Native, CancellationToken.None);

        Assert.Equal(Enumerable.Range(1, 25).Select(id => id.ToString()), targets.Select(row => row.SeriesId));
        Assert.Equal(2, gateway.ListFilters.Count);
        Assert.All(gateway.ListFilters, filter => Assert.Equal(2, filter.GetProperty("seriesStatus").GetInt32()));
        Assert.Empty(gateway.Writes);
    }

    [Fact]
    public async Task Manual_batch_skips_changed_status_and_continues_after_one_failure()
    {
        var gateway = new ShelfGateway { RefusedId = 43 };
        gateway.Rows[42] = new(4, 1);
        gateway.Rows[43] = new(4, 2);
        gateway.Rows[44] = new(4, 2);
        gateway.Rows[45] = new(4, 2, ScheduledAt: 100);
        var targets = new[] { new KuaishouShelfTarget("42", "甲"), new("43", "乙"), new("44", "丙"), new("45", "丁"), new("44", "丙") };

        var result = await KuaishouManualShelfService.SetOnlineAsync(gateway, KuaishouOperatorPortal.Native, targets, null, CancellationToken.None);

        Assert.Equal(new long[] { 43, 44 }, gateway.Writes);
        Assert.Equal(new[] { KuaishouShelfOutcome.Skipped, KuaishouShelfOutcome.Failed,
            KuaishouShelfOutcome.Online, KuaishouShelfOutcome.Skipped }, result.Select(row => row.Outcome));
    }

    [Fact]
    public async Task Legacy_manual_shelf_checks_permission_and_verifies_the_write()
    {
        var gateway = new ShelfGateway();
        gateway.Rows[42] = new(3, 2);
        gateway.Rows[43] = new(3, 2, Allowed: false);
        var targets = await KuaishouManualShelfService.ListAsync(gateway, KuaishouOperatorPortal.Legacy, CancellationToken.None);
        Assert.Equal("42", Assert.Single(targets).SeriesId);

        var results = await KuaishouManualShelfService.SetOnlineAsync(gateway, KuaishouOperatorPortal.Legacy, targets, null, CancellationToken.None);

        Assert.Equal(KuaishouShelfOutcome.Online, Assert.Single(results).Outcome);
        Assert.Equal(new long[] { 42 }, gateway.Writes);
    }

    [Theory]
    [InlineData(4, 3, true, 0, "audit_passed", false)]
    [InlineData(4, 1, true, 0, "online", false)]
    [InlineData(4, 2, true, 123456, "audit_passed", false)]
    [InlineData(4, 2, false, 0, "audit_passed", false)]
    [InlineData(4, 9, true, 0, "audit_passed", false)]
    [InlineData(3, 2, true, 0, "pending_audit", false)]
    [InlineData(5, 2, true, 0, "rejected", false)]
    public async Task Queue_checks_native_status_before_changing_it(int audit, int shelf, bool allowed,
        long schedule, string expectedStatus, bool write)
    {
        var gateway = new ShelfGateway();
        gateway.Rows[42] = new(audit, shelf, allowed, schedule);
        var item = new KuaishouOnlineQueueItem { MiniSeriesId = "42", Portal = KuaishouOperatorPortal.Native };
        var changed = await KuaishouOnlineQueueProcessor.ProcessNativeAsync(item, new(), new(gateway), CancellationToken.None);

        Assert.Equal(expectedStatus, item.Status);
        Assert.Equal(write, changed);
        Assert.Equal(write ? 1 : 0, gateway.Writes.Count);
    }

    [Fact]
    public async Task Lost_response_is_reconciled_without_a_second_write()
    {
        var gateway = new ShelfGateway { LoseWriteResponse = true };
        gateway.Rows[42] = new(4, 2);
        var client = new KuaishouNativeShelfApiClient(gateway);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.SetOnlineAsync(42, CancellationToken.None));
        Assert.False(await client.SetOnlineAsync(42, CancellationToken.None));
        Assert.Equal(new long[] { 42 }, gateway.Writes);
    }

    [Fact]
    public async Task Successful_response_requires_confirmed_online_status()
    {
        var gateway = new ShelfGateway { LeaveOffline = true };
        gateway.Rows[42] = new(4, 2);
        var item = new KuaishouOnlineQueueItem { MiniSeriesId = "42", Portal = KuaishouOperatorPortal.Native };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouOnlineQueueProcessor.ProcessNativeAsync(item, new(), new(gateway), CancellationToken.None));

        Assert.Equal("pending_audit", item.Status);
        Assert.Single(gateway.Writes);
    }

    [Fact]
    public async Task Preview_uses_fresh_pages_excludes_online_and_explains_skips_without_writing()
    {
        var gateway = new ShelfGateway { FilterAndPaginate = true };
        for (var id = 1; id <= 25; id++) gateway.Rows[id] = new(4, 2);
        gateway.Rows[26] = new(4, 3);
        gateway.Rows[27] = new(4, 2, ScheduledAt: 100);
        gateway.Rows[28] = new(4, 2, Allowed: false);
        gateway.Rows[29] = new(4, 1);
        var plan = await PreviewAsync(gateway);
        Assert.True(plan.All);
        Assert.Equal(25, plan.Targets.Length);
        Assert.Equal(2, plan.Skipped.Length);
        Assert.Contains(plan.Skipped, x => x.Message.Contains("预约"));
        Assert.Contains(plan.Skipped, x => x.Message.Contains("权限"));
        Assert.Equal(2, gateway.ListFilters.Count);
        Assert.All(gateway.ListFilters, filter => Assert.Equal(2, filter.GetProperty("seriesStatus").GetInt32()));
        Assert.Empty(gateway.Writes);
    }

    [Fact]
    public async Task Selection_handles_missing_and_duplicate_ids_and_rechecks_after_confirmation()
    {
        var gateway = new ShelfGateway { FilterAndPaginate = true };
        gateway.Rows[1] = new(4, 2);
        gateway.Rows[2] = new(4, 2);
        gateway.Rows[3] = new(4, 2);
        var original = (await PreviewAsync(gateway)).Targets;
        gateway.Rows.Remove(2);
        var plan = await PreviewAsync(gateway, [original[0], original[1], original[0]]);
        Assert.False(plan.All);
        var target = Assert.Single(plan.Targets);
        Assert.Equal("1", target.Id);
        Assert.Equal("2", Assert.Single(plan.Skipped).Row.Id);
        gateway.Rows[1] = new(4, 2, ScheduledAt: 120);
        var client = new KuaishouNativeShelfApiClient(gateway);
        var skipped = await client.SubmitConfirmedAsync("1", target, default);
        Assert.Equal(ShelfDecision.Skipped, skipped.Decision);
        Assert.Empty(gateway.Writes);
    }

    [Theory]
    [InlineData(true, false, false, "Pending")]
    [InlineData(true, true, false, "Pending")]
    [InlineData(false, true, false, "Online")]
    [InlineData(false, false, true, "Failed")]
    public async Task Manual_result_distinguishes_delayed_rejected_and_reconciled_writes(
        bool offline, bool lost, bool refused, string expected)
    {
        var gateway = new ShelfGateway { FilterAndPaginate = true, LeaveOffline = offline,
            LoseWriteResponse = lost, RefusedId = refused ? 77 : 0 };
        gateway.Rows[77] = new(4, 2);
        var target = Assert.Single((await PreviewAsync(gateway)).Targets);
        var user = Guid.NewGuid().ToString("N");
        var client = new KuaishouNativeShelfApiClient(gateway);
        var result = await client.SubmitConfirmedAsync(user, target, default);
        Assert.Equal(expected, result.Decision.ToString());
        if (result.Decision == ShelfDecision.Pending)
        {
            Assert.False(KuaishouNativeShelfApiClient.IsAwaitingConfirmation("other", "77"));
            Assert.Equal(ShelfDecision.Pending, (await client.SubmitConfirmedAsync(user, target, default)).Decision);
        }
        Assert.Single(gateway.Writes);
    }

    [Fact]
    public async Task Account_change_aborts_and_cancellation_preserves_confirmed_results()
    {
        var gateway = new ShelfGateway { FilterAndPaginate = true };
        gateway.Rows[81] = new(4, 2);
        gateway.Rows[82] = new(4, 2);
        var plan = await PreviewAsync(gateway);
        var results = new List<ShelfDetail>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => KuaishouOnlineSeriesService.ExecuteVerifiedAsync(
            gateway, new("2", "其他账号"), plan.Platform, plan, results.Add, default));
        Assert.Empty(gateway.Writes);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => KuaishouOnlineSeriesService.ExecuteVerifiedAsync(
            gateway, plan.Identity, plan.Platform, plan, result =>
            {
                results.Add(result);
                stop.Cancel();
            }, stop.Token));
        Assert.Equal(ShelfDecision.Online, Assert.Single(results).Decision);
        Assert.Equal(81, Assert.Single(gateway.Writes));
    }

    private static Task<KuaishouShelfPreview> PreviewAsync(ShelfGateway gateway, KuaishouOnlineSeries[]? selected = null) =>
        KuaishouOnlineSeriesService.PreviewShelfAsync(gateway, new("1", "测试账号"),
            PublishPlatform.KuaishouPersonalRevenue, selected, default);

    [Fact]
    public async Task Explicit_refusal_survives_restart_and_is_shared_by_all_native_shelf_entries()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var db = new PlatformDatabase(Path.Combine(root.FullName, "app.db"));
            PlatformDatabaseInitializer.EnsureMainDatabase(db);
            var scope = new KuaishouOnlineScope("local", PublishPlatform.KuaishouPersonalRevenue, "1");
            var gateway = new ShelfGateway { Store = new(db, scope), RefusedId = 50378859,
                FilterAndPaginate = true, Error = "短剧状态不可上架" };
            gateway.Rows[50378859] = new(4, 2);
            var initial = Assert.Single((await PreviewAsync(gateway)).Targets);
            var client = new KuaishouNativeShelfApiClient(gateway);
            var first = await client.SubmitConfirmedAsync("1", initial, default);
            Assert.Equal(ShelfDecision.Skipped, first.Decision);
            Assert.Contains("自动跳过", first.Message);
            Assert.Equal(initial.Id, first.Saved?.Id);

            gateway.Store = new(new PlatformDatabase(db.Path), scope);
            var preview = await PreviewAsync(gateway);
            Assert.Empty(preview.Targets);
            var entry = Assert.Single(preview.Skipped).Saved;
            Assert.NotNull(entry);
            Assert.Equal("短剧状态不可上架", entry.Reason);
            Assert.Empty((await PreviewAsync(gateway, [initial])).Targets);
            Assert.Contains("自动跳过", Assert.Single(await KuaishouManualShelfService.ListAsync(
                gateway, KuaishouOperatorPortal.Native, default)).SkipReason);
            var scheduled = await KuaishouScheduledShelfService.RunApiRoundAsync(gateway, true, 10, null, default);
            Assert.Equal(1, scheduled.Skipped);
            Assert.Equal(0, scheduled.Failed);
            var item = new KuaishouOnlineQueueItem { MiniSeriesId = initial.Id };
            Assert.False(await KuaishouOnlineQueueProcessor.ProcessNativeAsync(item, new(), client, default));
            Assert.Contains("自动跳过", item.LastError);
            Assert.Single(gateway.Writes);

            foreach (var other in new[] { scope with { AccountId = "other" }, scope with { UserId = "2" },
                         scope with { Platform = PublishPlatform.KuaishouEnterpriseRevenue } })
            {
                gateway.Store = new(db, other);
                Assert.Single((await PreviewAsync(gateway)).Targets);
            }
            gateway.Store = new(db, scope);
            await gateway.Store.ReleaseAsync(entry, default);
            Assert.Single((await PreviewAsync(gateway)).Targets);
            Assert.Single(gateway.Writes);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(4, 2, 101)]
    [InlineData(4, 1, 100)]
    [InlineData(2, 2, 100)]
    public async Task Changed_version_online_or_new_review_releases_skip(int audit, int sale, int version)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var db = new PlatformDatabase(Path.Combine(root.FullName, "app.db"));
            PlatformDatabaseInitializer.EnsureMainDatabase(db);
            var gateway = new ShelfGateway { Store = new(db, new("local", PublishPlatform.KuaishouPersonalRevenue, "1")),
                RefusedId = 42, FilterAndPaginate = true, Error = "平台不允许上架" };
            gateway.Rows[42] = new(4, 2);
            var scheduled = await KuaishouScheduledShelfService.RunApiRoundAsync(gateway, true, 5, null, default);
            Assert.Equal(1, scheduled.Skipped);
            Assert.Empty((await PreviewAsync(gateway)).Targets);
            gateway.Rows[42] = new(audit, sale);
            gateway.UpdateTime = version;
            await new KuaishouNativeShelfApiClient(gateway).ReadAsync(42, default);
            gateway.Rows[42] = new(4, 2);
            Assert.Single((await PreviewAsync(gateway)).Targets);
            Assert.Single(gateway.Writes);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("上架失败，请稍后重试")]
    [InlineData("登录失效")]
    [InlineData("网络超时")]
    [InlineData("本次不可上架，请稍后重试")]
    public void Temporary_errors_do_not_create_persistent_skips(string message) =>
        Assert.False(KuaishouShelfSkipStore.ExplicitRefusal(message));

    [Fact]
    public async Task In_progress_rows_are_neither_targets_nor_skips_even_when_platform_allows_changes()
    {
        var gateway = new ShelfGateway();
        for (var id = 1; id <= 8; id++) gateway.Rows[id] = new(4, 2, Allowed: false);
        gateway.Rows[48762532] = new(4, 3, Allowed: false);
        gateway.Rows[48252470] = new(4, 3, Allowed: true);
        var plan = await PreviewAsync(gateway);
        Assert.Empty(plan.Targets);
        Assert.Equal(8, plan.Skipped.Length);
        var selected = plan.Skipped[0].Row with { Id = "48252470" };
        var batch = await PreviewAsync(gateway, [selected]);
        Assert.Empty(batch.Skipped);
        Assert.Empty(batch.Targets);
        var result = await new KuaishouNativeShelfApiClient(gateway).SubmitConfirmedAsync("123", selected, default);
        Assert.Equal(ShelfDecision.Pending, result.Decision);
        Assert.Empty(gateway.Writes);
    }

    private sealed record ShelfRow(int Audit, int Status, bool Allowed = true, long ScheduledAt = 0);

    private sealed class ShelfGateway : IKuaishouKdjGateway
    {
        internal Dictionary<long, ShelfRow> Rows { get; } = [];
        internal List<long> Writes { get; } = [];
        internal List<JsonElement> ListFilters { get; } = [];
        internal bool LoseWriteResponse { get; init; }
        internal bool LeaveOffline { get; init; }
        internal bool FilterAndPaginate { get; init; }
        internal long RefusedId { get; init; }
        internal string Error { get; set; } = "上架失败，请稍后重试";
        internal KuaishouShelfSkipStore? Store { get; set; }
        KuaishouShelfSkipStore? IKuaishouKdjGateway.ShelfSkips => Store;
        internal long UpdateTime { get; set; } = 100;

        public Task<string> PostJsonAsync(string url, string body, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var request = JsonDocument.Parse(body);
            var payload = request.RootElement;
            if (url == KuaishouShelfApi.ListUrl)
            {
                var ids = payload.GetProperty("seriesIdList");
                var rows = Rows.Where(pair => ids.GetArrayLength() == 0 || pair.Key.ToString() == ids[0].GetString());
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    result = 1, data = new { data = rows.Select(pair => new
                    {
                        miniSeriesId = pair.Key, miniSeriesTitle = $"短剧 {pair.Key}", auditStatus = pair.Value.Audit,
                        sellingStatus = pair.Value.Status, canOnlineOffline = pair.Value.Allowed,
                    }) },
                }));
            }
            if (url.EndsWith(KuaishouNativeDraftClient.ListPath, StringComparison.Ordinal))
            {
                var rows = Rows.AsEnumerable();
                if (payload.TryGetProperty("seriesIdList", out var ids))
                    rows = rows.Where(pair => ids.EnumerateArray().Any(id => id.GetInt64() == pair.Key));
                else
                {
                    ListFilters.Add(payload.Clone());
                    if (FilterAndPaginate)
                    {
                        var status = payload.GetProperty("seriesStatus").GetInt32();
                        var audit = payload.GetProperty("seriesAuditStatus").GetInt32();
                        var page = payload.GetProperty("pageQueryParam");
                        var size = page.GetProperty("pageSize").GetInt32();
                        var index = page.GetProperty("pageIndex").GetInt32();
                        rows = rows.Where(pair => pair.Value.Status == status && pair.Value.Audit == audit)
                            .Skip((index - 1) * size).Take(size);
                    }
                }
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    result = 1,
                    data = new { data = rows.Select(pair => new
                    {
                        seriesId = pair.Key, seriesName = $"短剧 {pair.Key}", seriesAuditStatus = pair.Value.Audit,
                        seriesStatus = pair.Value.Status, canOnlineOffline = pair.Value.Allowed,
                        scheduleOnlineTime = pair.Value.ScheduledAt, updateTime = UpdateTime,
                    }) },
                }));
            }
            if (url != KuaishouShelfApi.OnlineOfflineUrl)
                Assert.EndsWith(KuaishouNativeShelfApiClient.ChangeStatusPath, url);
            Assert.True(payload.GetProperty("online").GetBoolean());
            var id = payload.GetProperty(url == KuaishouShelfApi.OnlineOfflineUrl ? "miniSeriesId" : "seriesId").GetInt64();
            Writes.Add(id);
            if (id == RefusedId)
                return Task.FromResult(JsonSerializer.Serialize(new { result = 0, message = Error }));
            if (!LeaveOffline)
                Rows[id] = Rows[id] with { Status = 1 };
            if (LoseWriteResponse)
                throw new HttpRequestException("上架响应丢失");
            return Task.FromResult("""{"result":1}""");
        }

        public Task<string> UploadFileAsync(string url, string path, string label, int byteLimit, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
