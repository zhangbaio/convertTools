using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Publishing;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using PublisherShared.Scheduling;
using TikTokPublisher.Ui.ViewModels;
using Xunit;
using AccountStore = ChannelsPublisher.Core.Services.AccountStore;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouCheckedQueueLoginTests
{
    [Theory]
    [InlineData(KuaishouAccountEdition.Personal, PublishPlatform.KuaishouPersonalRevenue, false, false)]
    [InlineData(KuaishouAccountEdition.Enterprise, PublishPlatform.KuaishouEnterpriseRevenue, false, false)]
    [InlineData(KuaishouAccountEdition.Enterprise, PublishPlatform.KuaishouEnterpriseRevenue, true, false)]
    [InlineData(KuaishouAccountEdition.Enterprise, PublishPlatform.KuaishouEnterpriseRevenue, false, true)]
    [InlineData(KuaishouAccountEdition.Enterprise, PublishPlatform.KuaishouEnterpriseRevenue, true, true)]
    public async Task DownloadImportChecksOnlyNewJobsAndPersistsTheSelection(
        string edition, PublishPlatform platform, bool quotaReached, bool running)
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-import-selection-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var database = new PlatformDatabase(Path.Combine(root.FullName, "app.db"));
            var jobs = new PublishJobStore(database, Path.Combine(root.FullName, "jobs.json"));
            var accounts = new AccountStore(database, Path.Combine(root.FullName, "accounts.json"));
            var account = new ChannelsPublisher.Core.Models.PublishAccount
            {
                Id = Guid.NewGuid().ToString("N"), Name = "测试账号", KuaishouAccountEdition = edition,
            };
            var existingPath = root.CreateSubdirectory("已有剧集").FullName;
            var newPath = root.CreateSubdirectory("新剧集").FullName;
            await jobs.SaveAsync([new PublishJob
            {
                Platform = platform, Kind = PublishJobKind.Series, AccountId = account.Id,
                ProjectDirectory = existingPath, ProjectName = "已有剧集", IsChecked = false,
                CreatedAt = DateTimeOffset.Now.AddDays(-1),
            }], PublishJobScope.Kuaishou, timeout.Token);

            using var shared = new ServiceCollection().AddSingleton(database).AddSingleton(accounts)
                .AddSingleton(jobs).BuildServiceProvider();
            var servicesType = typeof(MainWindowViewModel).Assembly.GetType("PlatformPublisher.Desktop.Services.PlatformPublisherServices")!;
            using var services = (ServiceProvider)servicesType.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [true, shared])!;
            var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(services,
                new PlatformPublishCoordinator([]), PublishJobScope.Kuaishou);
            try
            {
                await vm.Initialization.WaitAsync(timeout.Token);
                vm.UseGlobalAccounts([account], null);
                if (quotaReached && !running)
                    KuaishouDailyUploadLimit.TryNote(account.Id);

                var gate = new KuaishouMachineGate(() => (1, QueueProjectSlotCoordinator.RoundRobinMode, 1, 1));
                using var blocker = running ? await gate.AcquireProjectAsync(account.Id, 0, timeout.Token) : null;
                Task<(int Succeeded, int Failed, string Error)>? run = null;
                if (running)
                {
                    var vmType = typeof(MainWindowViewModel);
                    var requestType = vmType.GetNestedType("KuaishouPipelineRequest", BindingFlags.NonPublic)!;
                    var runRequest = Activator.CreateInstance(requestType,
                        [platform, account.Id, account.Name, "", false, false, false, false, false,
                            false, true, edition, false, null, null])!;
                    run = (Task<(int Succeeded, int Failed, string Error)>)vmType
                        .GetMethod("RunKuaishouCheckedProjectsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(vm, [new[] { existingPath }, $"{account.Id}|{(int)platform}", runRequest,
                            gate, timeout.Token, new KuaishouPersonalConfig()])!;
                    Assert.False(run.IsCompleted);
                }
                var outcomes = new List<(int Count, string Message)>();
                var request = new TikTokQueueImportRequest(
                    new(account.Id, account.Name, root.FullName, DramaQueuePlatforms.Kuaishou, "快手"),
                    [existingPath, newPath])
                {
                    ReportOutcome = (count, message) => outcomes.Add((count, message)),
                };

                Assert.Equal(1, await vm.ImportDownloadedProjectsAsync(request).WaitAsync(timeout.Token));
                var outcome = Assert.Single(outcomes);
                Assert.Equal(1, outcome.Count);
                var expectedMessage = running ? "本轮队尾" : quotaReached ? "等待额度恢复" : "等待下次执行";
                Assert.Contains(expectedMessage, outcome.Message);
                Assert.Equal(0, await vm.ImportDownloadedProjectsAsync(request).WaitAsync(timeout.Token));
                Assert.Equal(0, outcomes[1].Count);
                Assert.Contains("已跳过已有项目", outcomes[1].Message);
                var saved = await jobs.LoadAsync(PublishJobScope.Kuaishou, timeout.Token);
                Assert.Equal(2, saved.Count);
                Assert.True(saved.Single(job => job.ProjectDirectory == newPath).IsChecked);
                Assert.False(saved.Single(job => job.ProjectDirectory == existingPath).IsChecked);
                if (run is not null)
                {
                    if (quotaReached)
                        KuaishouDailyUploadLimit.TryNote(account.Id);
                    blocker!.Dispose();
                    var runResult = await run.WaitAsync(timeout.Token);
                    Assert.Equal((quotaReached ? 0 : 2, 0), (runResult.Succeeded, runResult.Failed));
                }
            }
            finally
            {
                vm.Shutdown();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task UploadWithoutDedupUsesOriginalsAndPausesTheKnownAccountAfterLoginFailure(bool? remoteVideoDedup, bool knownAccount)
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-checked-login-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var database = new PlatformDatabase(Path.Combine(root.FullName, "app.db"));
            var jobs = new PublishJobStore(database, Path.Combine(root.FullName, "jobs.json"));
            var accounts = new AccountStore(database, Path.Combine(root.FullName, "accounts.json"));
            var first = NewJob("第一部");
            var second = NewJob("第二部");
            await jobs.SaveAsync([first, second], PublishJobScope.Kuaishou, timeout.Token);

            using var shared = new ServiceCollection().AddSingleton(database).AddSingleton(accounts)
                .AddSingleton(jobs).BuildServiceProvider();
            var vmType = typeof(MainWindowViewModel);
            var servicesType = vmType.Assembly.GetType("PlatformPublisher.Desktop.Services.PlatformPublisherServices")!;
            using var services = (ServiceProvider)servicesType.GetMethod("Build", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [true, shared])!;
            var adapter = new LoginFailureAdapter(first.Id);
            var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(services,
                new PlatformPublishCoordinator([adapter]), PublishJobScope.Kuaishou);
            try
            {
                await vm.Initialization.WaitAsync(timeout.Token);
                var requestType = vmType.GetNestedType("KuaishouPipelineRequest", BindingFlags.NonPublic)!;
                var request = Activator.CreateInstance(requestType,
                    [PublishPlatform.KuaishouEnterpriseRevenue, knownAccount ? "test-account" : "", "", "", false, false, false, false, false,
                        true, false, "企业版", false, null, remoteVideoDedup])!;
                var verified = 0;
                var session = new KuaishouQueueSessionManager(_ =>
                {
                    verified++;
                    return Task.CompletedTask;
                }, _ => throw new InvalidOperationException("初始校验应通过"), timeout.Token);
                requestType.GetProperty("Session")!.SetValue(request, session);
                var gate = new KuaishouMachineGate(() => (1, QueueProjectSlotCoordinator.RoundRobinMode, 2, 3));
                var run = (Task<(int Succeeded, int Failed, string Error)>)vmType
                    .GetMethod("RunKuaishouCheckedProjectsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(vm, [new[] { first.ProjectDirectory, second.ProjectDirectory }, "test", request, gate, timeout.Token, null])!;
                var result = await run.WaitAsync(timeout.Token);
                Assert.Equal(1, verified);

                var saved = await jobs.LoadAsync(PublishJobScope.Kuaishou, timeout.Token);
                var failed = saved.Single(job => job.Id == first.Id);
                if (knownAccount)
                {
                    Assert.Equal((0, 0), (result.Succeeded, result.Failed));
                    Assert.Contains("扫码", result.Error);
                    Assert.Equal(new[] { (first.Id, true) }, adapter.Attempts);
                    Assert.Equal(PublishJobStatus.Blocked, failed.Status);
                    Assert.Equal(PublishJobStepStatus.Pending, failed.StepStates["weixin-upload"].Status);
                    Assert.Equal(result.Error, failed.StepStates["weixin-upload"].Message);
                    Assert.Equal(PublishJobStepStatus.Pending, saved.Single(job => job.Id == second.Id).StepStates["weixin-upload"].Status);
                }
                else
                {
                    Assert.Equal((1, 1, KuaishouPassTokenLogin.Message), result);
                    Assert.Equal(new[] { (first.Id, true), (second.Id, true) }, adapter.Attempts);
                    Assert.Equal(PublishJobStepStatus.Failed, failed.StepStates["weixin-upload"].Status);
                    Assert.Equal(KuaishouPassTokenLogin.Message, failed.StepStates["weixin-upload"].Message);
                    Assert.Equal(PublishJobStepStatus.Succeeded, saved.Single(job => job.Id == second.Id).StepStates["weixin-upload"].Status);
                }
                Assert.Equal(PublishJobStepStatus.Succeeded, failed.StepStates["download"].Status);
                Assert.Equal("原下载结果", failed.StepStates["download"].Message);
                Assert.All(saved, job => Assert.True(job.IsChecked));
            }
            finally
            {
                vm.Shutdown();
            }

            PublishJob NewJob(string name) => new()
            {
                Platform = PublishPlatform.KuaishouEnterpriseRevenue,
                AccountId = knownAccount ? "test-account" : "",
                ProjectName = name,
                ProjectDirectory = root.CreateSubdirectory(name).FullName,
                IsChecked = true,
                StepStates = new()
                {
                    ["download"] = new() { Key = "download", Status = PublishJobStepStatus.Succeeded, Message = "原下载结果" },
                },
            };
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private sealed class LoginFailureAdapter(string firstJobId) : IPlatformPublishAdapter
    {
        public PublishPlatform Platform => PublishPlatform.KuaishouEnterpriseRevenue;
        public bool IsAvailable => true;
        public string AvailabilityMessage => "";
        public List<(string Id, bool UsesOriginals)> Attempts { get; } = [];

        public Task RunAsync(PublishJob job, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            Attempts.Add((job.Id, job.UseOriginalUploadVideos));
            return job.Id == firstJobId
                ? Task.FromException(new InvalidOperationException(KuaishouPassTokenLogin.Message))
                : Task.CompletedTask;
        }

        public Task OpenLoginAsync(PublishJob job, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
