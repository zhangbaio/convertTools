using PlatformPublisher.Iqiyi.Publishing;
using PlatformPublisher.Persistence;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure.Parsing;
using Xunit;

namespace PlatformPublisher.Iqiyi.Tests;

public sealed class IqiyiQueueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("iqiyi-queue-tests-").FullName;
    private PlatformDatabase OpenDatabase() => new(Path.Combine(_root, "app.db"));
    private IqiyiQueue OpenQueue(IExternalProcessRunner? runner = null) =>
        new(new IqiyiProjectImporter(new TxtProjectInfoParser(), runner ?? new ProbeRunner()),
            new IqiyiPackageExporter(), new IqiyiWorkspaceStore(OpenDatabase()));

    [Fact]
    public async Task BatchContinuesAfterMissingEpisodeAndRestoresResultsAndSnapshotsOnReopen()
    {
        var goodA = MakeProject("正常A", 1, 1);
        var bad = MakeProject("缺集剧", 2, 1);
        var goodB = MakeProject("正常B", 1, 1);
        var output = Directory.CreateDirectory(Path.Combine(_root, "输出")).FullName;
        var store = new IqiyiWorkspaceStore(OpenDatabase());
        var preset = new IqiyiSeriesPreset(Guid.NewGuid(), "首版方案", IqiyiDramaType.ShortDrama,
            new("原版权方"), "", OutputRoot: output);
        store.SavePreset(preset);
        store.SetDefaultPreset(preset.Id);
        var queue = OpenQueue();
        var imported = await queue.AddAsync([goodA, bad, goodB, goodA], preset, null, CancellationToken.None);
        Assert.Equal(3, imported.Added);
        Assert.Equal(1, imported.Duplicates);
        store.SavePreset(preset with { Rights = new("新版版权方") });

        var ids = queue.Load().Select(item => item.Id).ToHashSet();
        await queue.RunAsync(ids, IqiyiStep.All, false, null, null, null, CancellationToken.None);
        var reopened = OpenQueue();
        var results = reopened.Load();
        Assert.Equal(3, results.Count);
        Assert.Equal(2, results.Count(item => item.Status == IqiyiQueueStatus.Ready));
        var missing = Assert.Single(results, item => item.Status == IqiyiQueueStatus.NeedsAttention);
        Assert.Contains("缺少分集：2", missing.Message);
        Assert.All(results, item => Assert.Equal("原版权方", item.Preset!.Rights.CopyrightOwner));
        Assert.All(results.Where(item => item.Receipt is not null), item =>
            Assert.Contains("原版权方", File.ReadAllText(Path.Combine(item.Receipt!.PackagePath, "发布信息.txt"))));
        Assert.Equal(preset.Id, new IqiyiWorkspaceStore(OpenDatabase()).LoadDefaultPresetId());

        await reopened.RunAsync(ids, IqiyiStep.All, false, null, null, null, CancellationToken.None);
        Assert.Equal(2, Directory.GetDirectories(output).Length);
        reopened.Remove(ids);
        Assert.Empty(reopened.Load());
        Assert.Equal(2, new IqiyiWorkspaceStore(OpenDatabase()).LoadHistory().Count);
        Assert.True(File.Exists(Path.Combine(goodA, "videos", "EP01.mp4")));
    }

    [Fact]
    public async Task RechecksEditedTaskAndPreservesSeparatePerProjectForm()
    {
        var source = MakeProject("修复分集", 2, 1);
        var alternate = Directory.CreateDirectory(Path.Combine(source, "成片")).FullName;
        File.WriteAllBytes(Path.Combine(alternate, "EP01.mp4"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(alternate, "EP02.mp4"), [1, 2, 3]);
        var queue = OpenQueue();
        await queue.AddAsync([source], null, null, CancellationToken.None);
        var original = Assert.Single(queue.Load());
        var ids = new HashSet<Guid> { original.Id };
        await queue.RunAsync(ids, IqiyiStep.Precheck, false, null, null, null, CancellationToken.None);
        var failed = Assert.Single(queue.Load());
        Assert.Equal(IqiyiQueueStatus.NeedsAttention, failed.Status);

        queue.SaveForm(failed, failed.Fields with { Title = "新名称" }, failed.Materials, alternate);
        await queue.RunAsync(ids, IqiyiStep.Precheck, false, null, null, null, CancellationToken.None);
        var result = Assert.Single(OpenQueue().Load());
        Assert.Equal(IqiyiQueueStatus.Pending, result.Status);
        Assert.Equal("新名称", result.Fields.Title);
        Assert.Equal(2, result.Report!.Episodes.Count);
        Assert.Empty(result.Report.Errors);
    }

    [Fact]
    public async Task ApplyingPresetOnlyChangesSelectedTasksAndChecksRelativeMaterialPaths()
    {
        var first = MakeProject("选中", 1, 1);
        var second = MakeProject("未选中", 1, 1);
        var queue = OpenQueue();
        await queue.AddAsync([first, second], null, null, CancellationToken.None);
        var selected = Assert.Single(queue.Load(), item => item.ProjectDirectory == first);
        var paths = new IqiyiMaterials(LandscapePoster: "materials/cover.jpg");
        var preset = new IqiyiSeriesPreset(Guid.NewGuid(), "横版配置", IqiyiDramaType.ComicDrama, new("版权方"), "", Materials: paths);
        var ids = new HashSet<Guid> { selected.Id };
        queue.ApplyPreset(ids, preset);
        await queue.RunAsync(ids, IqiyiStep.Precheck, false, null, null, null, CancellationToken.None);

        var items = OpenQueue().Load();
        var updated = Assert.Single(items, item => item.Id == selected.Id);
        Assert.Equal(preset, updated.Preset);
        Assert.Equal(Path.Combine(first, "materials", "cover.jpg"), updated.Materials.LandscapePoster);
        Assert.Equal(IqiyiQueueStatus.NeedsAttention, updated.Status);
        Assert.Contains("横版海报", updated.Message);
        Assert.Null(Assert.Single(items, item => item.ProjectDirectory == second).Preset);
    }

    [Fact]
    public async Task ConcurrentWorkspaceCannotRecoverAnActiveRunAndCancellationIsPersisted()
    {
        var source = MakeProject("停止测试", 1, 1);
        var probe = new WaitingProbeRunner();
        var queue = OpenQueue(probe);
        await queue.AddAsync([source], null, null, CancellationToken.None);
        var ids = new HashSet<Guid> { Assert.Single(queue.Load()).Id };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = queue.RunAsync(ids, IqiyiStep.All, false, _root, null, null, ct.Token);
        try
        {
            await probe.Started.Task.WaitAsync(ct.Token);
            var other = OpenQueue();
            Assert.Equal(IqiyiQueueStatus.Checking, Assert.Single(other.Load()).Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.RunAsync(ids, IqiyiStep.All, false, _root, null, null, ct.Token));
        }
        finally { ct.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(IqiyiQueueStatus.Stopped, Assert.Single(OpenQueue().Load()).Status);
    }

    [Fact]
    public async Task RecoversPackageCommitAfterInterruptionBeforeQueueUpdate()
    {
        var source = MakeProject("恢复测试", 1, 1);
        var queue = OpenQueue();
        await queue.AddAsync([source], null, null, CancellationToken.None);
        var item = Assert.Single(queue.Load());
        var settings = new JsonSettingStore(OpenDatabase());
        settings.UpdateObject("iqiyi.series.queue", document =>
        {
            var entry = document["items"]![0]!;
            entry["status"] = (int)IqiyiQueueStatus.Exporting;
            entry["outputDirectory"] = _root;
        });
        var importer = new IqiyiProjectImporter(new TxtProjectInfoParser(), new ProbeRunner());
        var project = await importer.ImportAsync(source, null, null, CancellationToken.None);
        var receipt = await new IqiyiPackageExporter().ExportAsync(project, item.Fields, item.Materials, _root,
            null, CancellationToken.None, item.PackageId);

        var recovered = Assert.Single(OpenQueue().Load());
        Assert.Equal(IqiyiQueueStatus.Ready, recovered.Status);
        Assert.Equal(receipt.PackagePath, recovered.Receipt!.PackagePath);
        Assert.Single(new IqiyiWorkspaceStore(OpenDatabase()).LoadHistory());
    }

    [Fact]
    public async Task TwoAccountsQueueSameProjectWithIndependentPlansAndOutput()
    {
        var source = MakeProject("同一项目", 1, 1);
        var incomplete = MakeProject("缺集", 2, 1);
        var store = new IqiyiWorkspaceStore(OpenDatabase());
        var first = new IqiyiAccount(Guid.NewGuid(), "测试甲", "ID-A", OutputRoot: _root);
        var second = new IqiyiAccount(Guid.NewGuid(), "测试乙", "ID-B", OutputRoot: _root);
        store.SaveAccount(first);
        store.SaveAccount(second);
        SaveDefault(first, "甲版权方");
        SaveDefault(second, "乙版权方");

        var queue = OpenQueue();
        var imported = await queue.AddAsync([source, incomplete, source], null, null, default, first.Id);
        Assert.Equal(2, imported.Added);
        Assert.Equal(1, imported.Duplicates);
        Assert.Equal(1, (await queue.AddAsync([source], null, null, default, second.Id)).Added);
        var ids = queue.Load().Select(item => item.Id).ToHashSet();
        await queue.RunAsync(ids, IqiyiStep.All, false, null, null, null, default);

        store.SaveAccount(first with { Name = "已改名" });
        var reopened = OpenQueue().Load();
        var ready = reopened.Where(item => item.Receipt is not null).ToArray();
        Assert.Equal(2, ready.Length);
        Assert.All(ready, item =>
        {
            Assert.Equal(item.AccountId, item.Receipt!.AccountId);
            Assert.Contains($"账号-{item.AccountId:N}", item.Receipt.PackagePath);
            Assert.Contains(item.AccountId == first.Id ? "甲版权方" : "乙版权方",
                File.ReadAllText(Path.Combine(item.Receipt.PackagePath, "发布信息.txt")));
        });
        var failed = Assert.Single(reopened, item => item.Status == IqiyiQueueStatus.NeedsAttention);
        Assert.Equal(first.Id, failed.AccountId);
        Assert.Equal(IqiyiStepStatus.Attention, failed.StepResults.Precheck.Status);
        Assert.Equal(IqiyiStepStatus.Pending, failed.StepResults.Form.Status);
        Assert.Equal(IqiyiStepStatus.Pending, failed.StepResults.Package.Status);
        Assert.NotNull(store.LoadDefaultPresetId(first.Id));
        Assert.Equal("已改名", store.LoadAccounts().Single(account => account.Id == first.Id).Name);

        void SaveDefault(IqiyiAccount account, string owner)
        {
            var preset = new IqiyiSeriesPreset(Guid.NewGuid(), "默认", IqiyiDramaType.ShortDrama, new(owner), "", AccountId: account.Id);
            store.SavePreset(preset);
            store.SetDefaultPreset(preset.Id, account.Id);
        }
    }

    [Fact]
    public async Task StepsRespectSelectionAndCacheAndForceInvalidatesDownstream()
    {
        var source = MakeProject("逐步执行", 1, 1);
        var runner = new ProbeRunner();
        var queue = OpenQueue(runner);
        await queue.AddAsync([source], null, null, default);
        var id = Assert.Single(queue.Load()).Id;
        var ids = new HashSet<Guid> { id };

        await Run(IqiyiStep.Package);
        var blocked = Assert.Single(queue.Load());
        Assert.Equal(IqiyiStepStatus.Attention, blocked.StepResults.Package.Status);
        Assert.Contains("分集预检", blocked.Message);
        Assert.Equal(0, runner.Calls);

        await Run(IqiyiStep.Precheck | IqiyiStep.Form);
        var readyForm = Assert.Single(OpenQueue().Load());
        Assert.NotNull(readyForm.PreparedForm);
        Assert.Equal(IqiyiStepStatus.Done, readyForm.StepResults.Form.Status);
        Assert.Null(readyForm.Receipt);

        await Run(IqiyiStep.Package);
        var exported = Assert.Single(queue.Load());
        Assert.NotNull(exported.Receipt);
        Assert.Equal(1, runner.Calls);

        await Run(IqiyiStep.Form, force: true);
        var changed = Assert.Single(queue.Load());
        Assert.Equal(IqiyiStepStatus.Done, changed.StepResults.Precheck.Status);
        Assert.Equal(IqiyiStepStatus.Done, changed.StepResults.Form.Status);
        Assert.Equal(IqiyiStepStatus.Pending, changed.StepResults.Package.Status);
        Assert.Null(changed.Receipt);
        Assert.True(Directory.Exists(exported.Receipt!.PackagePath));
        Assert.Equal(1, runner.Calls);

        File.AppendAllText(Path.Combine(source, "videos", "EP01.mp4"), "changed");
        await Run(IqiyiStep.Package);
        var stale = Assert.Single(queue.Load());
        Assert.Equal(IqiyiStepStatus.Pending, stale.StepResults.Precheck.Status);
        Assert.Equal(IqiyiStepStatus.Attention, stale.StepResults.Package.Status);
        Assert.Contains("素材已变化", stale.Message);

        Task Run(IqiyiStep steps, bool force = false) => queue.RunAsync(ids, steps, force, _root, null, null, default);
    }

    [Fact]
    public async Task LegacyTaskCanMoveButDuplicateTargetAndDisabledAccountAreRejected()
    {
        var source = MakeProject("旧任务", 1, 1);
        var store = new IqiyiWorkspaceStore(OpenDatabase());
        var account = new IqiyiAccount(Guid.NewGuid(), "目标");
        store.SaveAccount(account);
        var queue = OpenQueue();
        await queue.AddAsync([source], null, null, default);
        var legacy = Assert.Single(queue.Load());
        var ids = new HashSet<Guid> { legacy.Id };
        await queue.RunAsync(ids, IqiyiStep.All, false, _root, null, null, default);
        new JsonSettingStore(OpenDatabase()).UpdateObject("iqiyi.series.queue", document =>
        {
            var task = document["items"]![0]!.AsObject();
            task.Remove("accountId");
            task.Remove("steps");
            task.Remove("preparedForm");
        });
        legacy = Assert.Single(queue.Load());
        Assert.Null(legacy.AccountId);
        Assert.Equal(IqiyiStepStatus.Done, legacy.StepResults.Package.Status);

        await queue.AddAsync([source], null, null, default, account.Id);
        Assert.Throws<InvalidOperationException>(() => queue.Reassign(ids, account.Id));
        Assert.Null(queue.Load().Single(item => item.Id == legacy.Id).AccountId);
        queue.Remove(new HashSet<Guid> { queue.Load().Single(item => item.AccountId == account.Id).Id });
        queue.Reassign(ids, account.Id);
        Assert.Equal(account.Id, Assert.Single(queue.Load()).AccountId);
        Assert.Null(Assert.Single(store.LoadHistory()).AccountId);
        Assert.Equal(legacy.Fields, Assert.Single(queue.Load()).Fields);
        store.SetAccountEnabled(account.Id, false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.AddAsync([source], null, null, default, account.Id));
    }

    [Fact]
    public async Task StoppingAfterFormPreservesCompletedStepsAndResumesAtExport()
    {
        var source = MakeProject("断点测试", 1, 1);
        var runner = new ProbeRunner();
        var queue = OpenQueue(runner);
        await queue.AddAsync([source], null, null, default);
        var ids = new HashSet<Guid> { Assert.Single(queue.Load()).Id };
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.RunAsync(ids, IqiyiStep.All, false, _root,
            null, item =>
            {
                if (item.StepResults.Form.Status == IqiyiStepStatus.Done)
                    stop.Cancel();
            }, stop.Token));

        var reopened = OpenQueue(runner);
        var stopped = Assert.Single(reopened.Load());
        Assert.Equal(IqiyiQueueStatus.Stopped, stopped.Status);
        Assert.Equal(IqiyiStepStatus.Done, stopped.StepResults.Precheck.Status);
        Assert.Equal(IqiyiStepStatus.Done, stopped.StepResults.Form.Status);
        Assert.Equal(IqiyiStepStatus.Pending, stopped.StepResults.Package.Status);
        await reopened.RunAsync(ids, IqiyiStep.All, false, _root, null, null, default);
        Assert.Equal(IqiyiStepStatus.Done, Assert.Single(reopened.Load()).StepResults.Package.Status);
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task ReassigningBetweenAccountsUsesTheDestinationAuthorization()
    {
        var source = MakeProject("改属", 1, 1);
        var store = new IqiyiWorkspaceStore(OpenDatabase());
        var accountA = new IqiyiAccount(Guid.NewGuid(), "账号 A", OutputRoot: _root);
        var accountB = new IqiyiAccount(Guid.NewGuid(), "账号 B", OutputRoot: _root);
        store.SaveAccount(accountA);
        store.SaveAccount(accountB);
        var sourcePreset = new IqiyiSeriesPreset(Guid.NewGuid(), "甲方案", IqiyiDramaType.ShortDrama, new("授权方 A"),
            "账号甲公章.png", Materials: new(LandscapePoster: "账号甲默认横版.png", CopyrightDocument: "账号甲版权.pdf"),
            AccountId: accountA.Id);
        var targetPreset = new IqiyiSeriesPreset(Guid.NewGuid(), "乙方案", IqiyiDramaType.ComicDrama, new("授权方 B"), "",
            AccountId: accountB.Id);
        store.SavePreset(sourcePreset);
        store.SavePreset(targetPreset);
        store.SetDefaultPreset(sourcePreset.Id, accountA.Id);
        store.SetDefaultPreset(targetPreset.Id, accountB.Id);
        var queue = OpenQueue();
        await queue.AddAsync([source], null, null, default, accountA.Id);
        var original = Assert.Single(queue.Load());

        queue.Reassign(new HashSet<Guid> { original.Id }, accountB.Id);
        var moved = Assert.Single(OpenQueue().Load());
        Assert.Equal(accountB.Id, moved.AccountId);
        Assert.Equal(targetPreset.Id, moved.Preset!.Id);
        Assert.Equal("授权方 B", moved.Fields.Rights.CopyrightOwner);
        Assert.Equal(original.Fields.Title, moved.Fields.Title);
        Assert.Empty(moved.Materials.StampImage);
        Assert.Empty(moved.Materials.CopyrightDocument);
        Assert.Empty(moved.Materials.LandscapePoster);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string MakeProject(string title, int expected, params int[] episodes)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, title)).FullName;
        var videos = Directory.CreateDirectory(Path.Combine(directory, "videos")).FullName;
        File.WriteAllText(Path.Combine(directory, "短剧信息.txt"), $"原剧名：{title}\n集数：{expected}\n制作公司：测试公司\n简介：测试");
        foreach (var number in episodes)
            File.WriteAllBytes(Path.Combine(videos, $"EP{number:D2}.mp4"), [1, 2, 3]);
        return directory;
    }

    private sealed class ProbeRunner : IExternalProcessRunner
    {
        public int Calls { get; private set; }

        public Task<ExternalProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? workingDirectory, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ExternalProcessResult(0, "codec_type=video\nduration=90.5\n", ""));
        }
    }

    private sealed class WaitingProbeRunner : IExternalProcessRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ExternalProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? workingDirectory, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
