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
    [InlineData(KuaishouAccountEdition.Personal, PublishPlatform.KuaishouPersonalRevenue)]
    [InlineData(KuaishouAccountEdition.Enterprise, PublishPlatform.KuaishouEnterpriseRevenue)]
    public async Task DownloadImportChecksOnlyNewJobsAndPersistsTheSelection(string edition, PublishPlatform platform)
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
                Id = "test-account", Name = "测试账号", KuaishouAccountEdition = edition,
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
                var request = new TikTokQueueImportRequest(
                    new(account.Id, account.Name, root.FullName, DramaQueuePlatforms.Kuaishou, "快手"),
                    [existingPath, newPath]);

                Assert.Equal(1, await vm.ImportDownloadedProjectsAsync(request).WaitAsync(timeout.Token));
                var saved = await jobs.LoadAsync(PublishJobScope.Kuaishou, timeout.Token);
                Assert.Equal(2, saved.Count);
                Assert.True(saved.Single(job => job.ProjectDirectory == newPath).IsChecked);
                Assert.False(saved.Single(job => job.ProjectDirectory == existingPath).IsChecked);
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
                var gate = new KuaishouMachineGate(() => (1, QueueProjectSlotCoordinator.RoundRobinMode, 2, 3));
                var run = (Task<(int Succeeded, int Failed, string Error)>)vmType
                    .GetMethod("RunKuaishouCheckedProjectsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(vm, [new[] { first.ProjectDirectory, second.ProjectDirectory }, "test", request, gate, timeout.Token])!;
                var result = await run.WaitAsync(timeout.Token);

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
