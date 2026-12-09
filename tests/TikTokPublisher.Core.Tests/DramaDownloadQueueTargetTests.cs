using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;
using Xunit;

namespace TikTokPublisher.Core.Tests;

public sealed class DramaDownloadQueueTargetTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        "drama-download-target-" + Guid.NewGuid().ToString("N") + ".db");

    [Fact]
    public void VideoChannelTargetMessageDoesNotMentionTikTok()
    {
        var viewModel = new DramaDownloadViewModel(_databasePath);
        viewModel.ConfigureQueuePlatform("视频号");

        viewModel.UpdateTikTokQueueTarget(null);

        Assert.Equal("加入视频号队列", viewModel.AddToQueueButtonText);
        Assert.Contains("视频号上传工作目录", viewModel.TikTokQueueTargetText);
        Assert.DoesNotContain("TikTok", viewModel.TikTokQueueTargetText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TargetMessageShowsSelectedAccountAndItsWorkspace()
    {
        var viewModel = new DramaDownloadViewModel(_databasePath);
        viewModel.ConfigureQueuePlatform("视频号");

        viewModel.UpdateTikTokQueueTarget(new TikTokQueueImportTarget("account-1", "账号1", @"D:\账号1工作目录"));

        Assert.Equal(@"目标账号：账号1 · D:\账号1工作目录", viewModel.TikTokQueueTargetText);
    }

    [Theory]
    [InlineData(DramaQueuePlatforms.TikTok)]
    [InlineData(DramaQueuePlatforms.Kuaishou)]
    [InlineData(null)]
    public async Task QueueActionOpensPickerForItsPlatformOrAllPlatforms(string? platformKey)
    {
        var viewModel = new DramaDownloadViewModel(_databasePath);
        viewModel.ConfigurePlatformQueues([(DramaQueuePlatforms.TikTok, "TikTok"), (DramaQueuePlatforms.Kuaishou, "快手")]);
        var selectedDrama = new DramaSearchRowViewModel(new DramaSearchItem { Title = "测试短剧", Selected = true });
        viewModel.SearchResults.Add(selectedDrama);
        TikTokQueueImportTarget[] targets =
        [
            new("tiktok-1", "账号1", @"D:\TikTok1", DramaQueuePlatforms.TikTok, "TikTok"),
            new("tiktok-2", "账号2", @"D:\TikTok2", DramaQueuePlatforms.TikTok, "TikTok"),
            new("kuaishou-1", "账号1", @"D:\快手1", DramaQueuePlatforms.Kuaishou, "快手"),
            new("kuaishou-2", "账号2", @"D:\快手2", DramaQueuePlatforms.Kuaishou, "快手"),
        ];
        viewModel.TikTokQueueTargetsRequested += () => targets;
        viewModel.TikTokQueueTargetRequested += () => targets[0];
        viewModel.PlatformQueueTargetRequested += key => targets.Last(target => target.PlatformKey == key);
        var imported = false;
        viewModel.ImportToQueueRequested += _ =>
        {
            imported = true;
            return Task.CompletedTask;
        };
        var pickerOpened = false;
        viewModel.PickTikTokQueueTargetsAsync = (options, current, dramaCount, _) =>
        {
            pickerOpened = true;
            Assert.Equal(targets.Where(target => platformKey is null || target.PlatformKey == platformKey), options);
            Assert.Equal(platformKey is null ? "tiktok-1" : $"{platformKey}-2", current?.AccountProfileId);
            Assert.Equal(1, dramaCount);
            return Task.FromResult<IReadOnlyList<TikTokQueueImportTarget>?>(null);
        };

        if (platformKey is null)
            await viewModel.AddSelectedToMultipleTikTokQueuesCommand.ExecuteAsync(null);
        else
            await viewModel.PlatformQueueActions.Single(action => action.Key == platformKey).AddCommand.ExecuteAsync(platformKey);

        Assert.True(pickerOpened);
        Assert.False(imported);
        Assert.True(selectedDrama.Selected);
        Assert.Equal("加入队列时选择账号", viewModel.TikTokQueueTargetText);
    }

    [Fact]
    public async Task KuaishouQueueShowsAuthorExclusionBeforeOpeningAccountPicker()
    {
        var viewModel = new DramaDownloadViewModel(_databasePath) { AuthorExclude = "示例" };
        viewModel.ConfigurePlatformQueues([(DramaQueuePlatforms.Kuaishou, "快手")]);
        var selected = new DramaSearchRowViewModel(new DramaSearchItem
        {
            Title = "测试剧名", Author = "某示例文化", BookId = "playlet:123", Selected = true,
        });
        viewModel.SearchResults.Add(selected);
        viewModel.TikTokQueueTargetsRequested += () => throw new InvalidOperationException("Unexpected account lookup");
        var dialogs = 0;
        viewModel.ShowQueueBatchFailureAsync = (summary, details, canRetry) =>
        {
            dialogs++;
            Assert.Contains("作者排除", summary);
            Assert.Contains("快手", summary);
            var detail = Assert.Single(details);
            Assert.Contains("测试剧名", detail);
            Assert.Contains("某示例文化", detail);
            Assert.Contains("命中排除词「示例」", detail);
            Assert.False(canRetry);
            return Task.FromResult(false);
        };

        await viewModel.PlatformQueueActions.Single().AddCommand.ExecuteAsync(DramaQueuePlatforms.Kuaishou);

        Assert.Equal(1, dialogs);
        Assert.True(selected.Selected);
    }

    [Fact]
    public async Task BatchImportPreviewsAndAssignsFiveDramasAcrossOneHundredAccounts()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 100, dramaCount: 5);
        var imports = new List<TikTokQueueImportRequest>();
        batch.Page.ConfirmQueueBatchAsync = (preview, hasDuplicates) =>
        {
            Assert.Equal("将 5 部剧加入 100 个账号的队列，共 500 条任务。", preview.Split("\n\n", 2)[0]);
            Assert.False(hasDuplicates);
            Assert.All(batch.Targets, target => Assert.Empty(Directory.EnumerateFileSystemEntries(target.WorkspaceRoot)));
            return Task.FromResult<bool?>(true);
        };
        batch.Page.ImportToQueueRequested += request =>
        {
            imports.Add(request);
            return Task.CompletedTask;
        };
        var summaries = new List<string>();
        batch.Page.QueueBatchStatusRequested += summaries.Add;
        batch.Page.ShowQueueBatchFailureAsync = (_, _, _) => throw new InvalidOperationException("Unexpected failure dialog");

        await batch.RunAsync();

        Assert.Equal(100, imports.Count);
        Assert.Equal("已入队 500 条", Assert.Single(summaries));
        Assert.Equal(batch.Targets.Select(target => target.AccountProfileId), imports.Select(request => request.Target.AccountProfileId));
        Assert.All(imports, request =>
        {
            Assert.Equal(5, request.ProjectDirs.Count);
            Assert.All(request.ProjectDirs, path => Assert.Equal(request.Target.WorkspaceRoot, Directory.GetParent(path)?.FullName));
        });
        Assert.All(batch.Page.SearchResults, row => Assert.False(row.Selected));
    }

    [Fact]
    public async Task SuccessfulBatchWithAccountOutcomeReportsOnlyTheInlineSummary()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 1, dramaCount: 3);
        var summaries = new List<string>();
        var failurePrompts = 0;
        batch.Page.QueueBatchStatusRequested += summaries.Add;
        batch.Page.ImportToQueueRequested += request =>
        {
            request.ReportOutcome!(request.ProjectDirs.Count, "账号已加入任务列表，等待下次执行。");
            return Task.CompletedTask;
        };
        batch.Page.ShowQueueBatchFailureAsync = (_, _, _) =>
        {
            failurePrompts++;
            return Task.FromResult(false);
        };

        await batch.RunAsync();

        Assert.Equal(0, failurePrompts);
        Assert.Equal("已入队 3 条", Assert.Single(summaries));
        Assert.All(batch.Page.SearchResults, row => Assert.False(row.Selected));
    }

    [Fact]
    public async Task BatchImportRetryUsesOnlyUnwrittenProjects()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 2, dramaCount: 2);
        var calls = new List<TikTokQueueImportRequest>();
        var results = new List<string>();
        var summaries = new List<string>();
        batch.Page.QueueBatchStatusRequested += summaries.Add;
        batch.Page.ImportToQueueRequested += request =>
        {
            calls.Add(request);
            var paths = calls.Count == 2 ? request.ProjectDirs.Take(1).ToArray() : request.ProjectDirs;
            var written = WorkspaceQueueService.AddProjectsToQueue(
                request.Target.WorkspaceRoot, paths, request.Target.AccountProfileId, request.Target.AccountProfileName);
            if (calls.Count == 2)
                throw new QueueImportPartialException(written.Select(item => item.ProjectDir));
            return Task.CompletedTask;
        };
        batch.Page.ShowQueueBatchFailureAsync = (summary, errors, canRetry) =>
        {
            results.Add(summary);
            var error = Assert.Single(errors);
            Assert.Contains(batch.Targets[1].AccountProfileName, error);
            Assert.Contains("《集数测试剧 2》", error);
            return Task.FromResult(canRetry);
        };

        await batch.RunAsync();

        Assert.Equal(3, calls.Count);
        Assert.Equal(calls[1].Target, calls[2].Target);
        Assert.Equal(calls[1].ProjectDirs[1], Assert.Single(calls[2].ProjectDirs));
        Assert.Equal("已入队 3 条 · 跳过 0 条 · 失败 1 条", Assert.Single(results));
        Assert.Equal("已入队 4 条", summaries.Last());
        foreach (var target in batch.Targets)
        {
            var snapshot = WorkspaceQueueService.LoadPersistedSnapshot(target.WorkspaceRoot);
            Assert.Equal(2, snapshot.Items.Count);
            Assert.All(snapshot.Items, item => Assert.Equal(target.AccountProfileId, item.AccountProfileId));
        }
    }

    [Fact]
    public async Task BatchPreviewCountsExistingProjectsAndUnavailableDirectories()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 2, dramaCount: 2);
        var existing = batch.Page.SearchResults[0].Item;
        await ShortDramaDramaServices.BootstrapAsync(batch.Targets[0].WorkspaceRoot, existing,
            "all", "1080P", 1, "source", "", CancellationToken.None);
        Directory.Delete(batch.Targets[1].WorkspaceRoot);
        string? preview = null;
        string? result = null;
        var logs = new List<string>();
        bool? hasDuplicates = null;
        TikTokQueueImportRequest? imported = null;
        batch.Page.ConfirmQueueBatchAsync = (summary, duplicates) =>
        {
            preview = summary;
            hasDuplicates = duplicates;
            return Task.FromResult<bool?>(true);
        };
        batch.Page.ImportToQueueRequested += request =>
        {
            imported = request;
            return Task.CompletedTask;
        };
        batch.Page.QueueBatchStatusRequested += summary => result = summary;
        batch.Page.LogRequested += logs.Add;
        batch.Page.ShowQueueBatchFailureAsync = (_, _, _) => throw new InvalidOperationException("Unexpected failure dialog");

        await batch.RunAsync();

        Assert.True(hasDuplicates);
        Assert.Equal("已入队 1 条 · 跳过 3 条", result);
        Assert.Contains(logs, message => message.Contains("入队跳过", StringComparison.Ordinal) &&
            message.Contains("工作目录", StringComparison.Ordinal));
        Assert.Contains("可直接入队 1 条 · 已存在 1 条 · 账号目录异常 2 条", preview);
        Assert.NotNull(imported);
        Assert.Equal(batch.Targets[0], imported.Target);
        Assert.Contains("集数测试剧 2", Assert.Single(imported.ProjectDirs));
    }

    [Fact]
    public async Task StoppingBatchLeavesRemainingAccountsUnwritten()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 2, dramaCount: 1);
        var imports = new List<TikTokQueueImportRequest>();
        string? result = null;
        batch.Page.ImportToQueueRequested += request =>
        {
            imports.Add(request);
            batch.Page.AddSelectedToMultipleTikTokQueuesCancelCommand.Execute(null);
            return Task.CompletedTask;
        };
        batch.Page.QueueBatchStatusRequested += summary => result = summary;
        batch.Page.ShowQueueBatchFailureAsync = (_, _, _) => throw new InvalidOperationException("Unexpected failure dialog");

        await batch.RunAsync();

        Assert.Equal(batch.Targets[0], Assert.Single(imports).Target);
        Assert.Empty(Directory.EnumerateFileSystemEntries(batch.Targets[1].WorkspaceRoot));
        Assert.Contains("停止后未处理 1 条", result);
        Assert.True(Assert.Single(batch.Page.SearchResults).Selected);
    }

    [Fact]
    public async Task BatchWithAllExistingProjectsOnlyReportsSkippedCount()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 1, dramaCount: 1);
        var existing = Assert.Single(batch.Page.SearchResults).Item;
        await ShortDramaDramaServices.BootstrapAsync(batch.Targets[0].WorkspaceRoot, existing,
            "all", "1080P", 1, "source", "", CancellationToken.None);
        batch.Page.ImportToQueueRequested += _ => throw new InvalidOperationException("Unexpected import");
        batch.Page.ShowQueueBatchFailureAsync = (_, _, _) => throw new InvalidOperationException("Unexpected failure dialog");
        var summaries = new List<string>();
        batch.Page.QueueBatchStatusRequested += summaries.Add;

        await batch.RunAsync();

        Assert.Equal("已入队 0 条 · 跳过 1 条", Assert.Single(summaries));
    }

    [Fact]
    public async Task StoppingBatchStillReportsCompletedFailuresWithoutRetry()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 2, dramaCount: 1);
        batch.Page.ImportToQueueRequested += _ =>
        {
            batch.Page.AddSelectedToMultipleTikTokQueuesCancelCommand.Execute(null);
            throw new InvalidOperationException("模拟写入错误");
        };
        var results = new List<(string Summary, IReadOnlyList<string> Errors, bool CanRetry)>();
        batch.Page.ShowQueueBatchFailureAsync = (summary, errors, canRetry) =>
        {
            results.Add((summary, errors, canRetry));
            return Task.FromResult(true);
        };

        await batch.RunAsync();

        var result = Assert.Single(results);
        Assert.False(result.CanRetry);
        Assert.Contains("失败 1 条 · 停止后未处理 1 条", result.Summary);
        Assert.Contains("模拟写入错误", Assert.Single(result.Errors));
        Assert.Empty(Directory.EnumerateFileSystemEntries(batch.Targets[1].WorkspaceRoot));
    }

    [Fact]
    public async Task CancelingConfirmationLeavesProjectsAndSelectionIntact()
    {
        using var batch = new BatchFixture(_databasePath, accountCount: 2, dramaCount: 1);
        var called = false;
        batch.Page.ConfirmQueueBatchAsync = (_, _) =>
        {
            called = true;
            return Task.FromResult<bool?>(null);
        };
        batch.Page.ImportToQueueRequested += _ => throw new InvalidOperationException("Unexpected import");

        await batch.RunAsync();

        Assert.True(called);
        Assert.All(batch.Targets, target => Assert.Empty(Directory.EnumerateFileSystemEntries(target.WorkspaceRoot)));
        Assert.True(Assert.Single(batch.Page.SearchResults).Selected);
    }

    private sealed class BatchFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("multi-account-queue-");

        public BatchFixture(string databasePath, int accountCount, int dramaCount)
        {
            Page = new DramaDownloadViewModel(databasePath);
            Targets = Enumerable.Range(1, accountCount).Select(index => new TikTokQueueImportTarget(
                $"account-{index}", $"账号 {index}", _root.CreateSubdirectory($"account-{index}").FullName, DramaQueuePlatforms.TikTok)).ToArray();
            for (var index = 1; index <= dramaCount; index++)
            {
                Page.SearchResults.Add(new DramaSearchRowViewModel(new DramaSearchItem
                {
                    BookId = $"book-{index}",
                    Title = $"集数测试剧 {index}",
                    Selected = true,
                }));
            }
            Page.TikTokQueueTargetsRequested += () => Targets;
            Page.PickTikTokQueueTargetsAsync = (options, _, _, _) => Task.FromResult<IReadOnlyList<TikTokQueueImportTarget>?>(options);
            Page.ConfirmQueueBatchAsync = (_, _) => Task.FromResult<bool?>(true);
        }

        public DramaDownloadViewModel Page { get; }
        public TikTokQueueImportTarget[] Targets { get; }
        public Task RunAsync() => Page.AddSelectedToMultipleTikTokQueuesCommand.ExecuteAsync(null);

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }

    [Fact]
    public void DownloadPageChainsAreSeparateFromSystemChainsForBothMarkets()
    {
        ClientSettingsStore.Save(new ClientSettings
        {
            DramaSourceChain = "playlet",
            OverseasDramaSourceChain = "dramabox",
        }, _databasePath);

        var page = new DramaDownloadViewModel(_databasePath);
        page.LoadState();
        Assert.Equal("playlet", page.SelectedChain?.Id);
        page.UseAccountMarket(TikTokAccountProfile.DramaMarketOverseas);
        Assert.Equal("dramabox", page.SelectedChain?.Id);

        page.SelectedChain = page.ChainOptions.Single(chain => chain.Id == "foreign");
        page.UseAccountMarket(TikTokAccountProfile.DramaMarketLocal);
        page.SelectedChain = page.ChainOptions.Single(chain => chain.Id == "hongguoapp");
        var savedSystemSettings = ClientSettingsStore.Load(_databasePath);
        Assert.Equal("playlet", savedSystemSettings.DramaSourceChain);
        Assert.Equal("dramabox", savedSystemSettings.OverseasDramaSourceChain);

        savedSystemSettings.DramaSourceChain = "pikachu";
        savedSystemSettings.OverseasDramaSourceChain = "hongguoapp";
        savedSystemSettings.HongguoDownloadTimeoutSeconds = 77;
        ClientSettingsStore.Save(savedSystemSettings, _databasePath);
        page.ApplyClientSettings(ClientSettingsStore.Load(_databasePath));

        Assert.Equal("hongguoapp", page.SelectedChain?.Id);
        var runtime = page.CapturePageOperationSettings();
        Assert.Equal("hongguoapp", runtime.DramaSourceChain);
        Assert.Equal(77, runtime.HongguoDownloadTimeoutSeconds);
        Assert.Equal("pikachu", ClientSettingsStore.Load(_databasePath).DramaSourceChain);

        var restored = new DramaDownloadViewModel(_databasePath);
        restored.LoadState();
        Assert.Equal("hongguoapp", restored.SelectedChain?.Id);
        restored.UseAccountMarket(TikTokAccountProfile.DramaMarketOverseas);
        Assert.Equal("foreign", restored.SelectedChain?.Id);
        Assert.Equal("foreign", restored.CapturePageOperationSettings().DramaSourceChain);
        var systemQueueRoute = TikTokUploadTitleRoute.Capture(ClientSettingsStore.Load(_databasePath), new TikTokAccountProfile
        {
            Id = "upload-account",
            TiktokDramaMarket = TikTokAccountProfile.DramaMarketOverseas,
        });
        Assert.Equal("hongguoapp", systemQueueRoute.DramaSourceChain);
    }

    [Fact]
    public void ApplyingSystemSettingsBeforePageLoadDoesNotOverwriteSavedPageChainsOrQueue()
    {
        DramaDownloadQueueStore.Save(new DramaDownloadQueueState
        {
            LocalPageChain = "hongguoapp",
            OverseasPageChain = "foreign",
            QueueItems = [new DramaDownloadQueueItem { Title = "待下载的短剧", Status = "待下载" }],
        }, _databasePath);
        var settings = new ClientSettings
        {
            DramaSourceChain = "playlet",
            OverseasDramaSourceChain = "dramabox",
            DramaDownloadDefaultQuality = "720P",
        };
        ClientSettingsStore.Save(settings, _databasePath);

        var page = new DramaDownloadViewModel(_databasePath);
        page.ApplyClientSettings(settings);
        page.LoadState();

        Assert.Equal("hongguoapp", page.SelectedChain?.Id);
        Assert.Equal("待下载的短剧", Assert.Single(page.QueueRows).Title);
        page.UseAccountMarket(TikTokAccountProfile.DramaMarketOverseas);
        Assert.Equal("foreign", page.SelectedChain?.Id);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath)) File.Delete(_databasePath);
    }
}
