using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Publishing;
using PlatformPublisher.Common.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;
using AccountStore = ChannelsPublisher.Core.Services.AccountStore;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouCheckedQueueLoginTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task UploadWithoutDedupUsesOriginalsAndContinuesAfterLoginFailure(bool? remoteVideoDedup)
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
                    [PublishPlatform.KuaishouEnterpriseRevenue, "", "", "", false, false, false, false, false,
                        true, false, 1, "企业版", false, null, remoteVideoDedup])!;
                var run = (Task<(int Succeeded, int Failed, string Error)>)vmType
                    .GetMethod("RunKuaishouCheckedProjectsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(vm, [new[] { first.ProjectDirectory, second.ProjectDirectory }, "test", request, timeout.Token])!;
                var result = await run.WaitAsync(timeout.Token);

                Assert.Equal((1, 1, KuaishouPassTokenLogin.Message), result);
                Assert.Equal(new[] { (first.Id, true), (second.Id, true) }, adapter.Attempts);
                var saved = await jobs.LoadAsync(PublishJobScope.Kuaishou, timeout.Token);
                var failed = saved.Single(job => job.Id == first.Id);
                Assert.Equal(PublishJobStepStatus.Failed, failed.StepStates["weixin-upload"].Status);
                Assert.Equal(KuaishouPassTokenLogin.Message, failed.StepStates["weixin-upload"].Message);
                Assert.Equal(PublishJobStepStatus.Succeeded, failed.StepStates["download"].Status);
                Assert.Equal("原下载结果", failed.StepStates["download"].Message);
                Assert.Equal(PublishJobStepStatus.Succeeded, saved.Single(job => job.Id == second.Id).StepStates["weixin-upload"].Status);
                Assert.All(saved, job => Assert.True(job.IsChecked));
            }
            finally
            {
                vm.Shutdown();
            }

            PublishJob NewJob(string name) => new()
            {
                Platform = PublishPlatform.KuaishouEnterpriseRevenue,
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
