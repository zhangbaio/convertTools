using PublisherShared.Scheduling;
using PublisherShared.Licensing;
using System.Diagnostics;
using System.Reflection;
using FluentAssertions;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using TikTokPublisher.Core.Archive;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Core.Tests;

[Collection("Account AI data root")]
public sealed class QueueWorkerRunnerTests : IDisposable
{
    private static readonly Lazy<byte[]> TinyMp4Bytes = new(CreateTinyMp4Bytes);

    // 测试队列使用隔离的客户端设置。
    private readonly IDisposable _settingsScope = ClientSettingsStore.UseSettingsForTests(
        () => new ClientSettings { PublishMinimumEpisodeCount = 1 });
    private readonly string _previousLicenseDirectory = LicenseStore.StateDirectory;
    private readonly DirectoryInfo _testLicenseDirectory = Directory.CreateTempSubdirectory("queue-runner-license-");

    public QueueWorkerRunnerTests() => LicenseStore.UseStateDirectory(_testLicenseDirectory.FullName);

    public void Dispose()
    {
        LicenseStore.UseStateDirectory(_previousLicenseDirectory);
        _testLicenseDirectory.Delete(recursive: true);
        _settingsScope.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DramaBox_rate_limit_yields_the_slot_and_keeps_only_the_download_step_failed_when_exhausted(bool exhaust)
    {
        using var settings = ClientSettingsStore.UseSettingsForTests(() => new ClientSettings
        {
            DramaSourceChain = "dramabox",
            TiktokGlobalProjectConcurrency = 1,
        });
        var workspace = Directory.CreateTempSubdirectory("queue-source-cooldown-");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var account = CreateCommandAccount(workspace.FullName);
            var limited = CreateReadyToUploadItem(1, account, workspace.FullName);
            var other = CreateReadyToUploadItem(2, account, workspace.FullName);
            limited.QueuedAt = "2026-11-30T09:00:00";
            other.QueuedAt = "2026-11-30T09:01:00";
            foreach (var item in new[] { limited, other })
            {
                item.EpisodeCount = 2;
                item.StepStates[QueueStepKeys.Download] = QueueStepStatus.Pending;
                item.StepStates[QueueStepKeys.VideoDedup] = QueueStepStatus.Pending;
                WriteDownloadSourceMaterials(item.ProjectDir);
                File.WriteAllText(Path.Combine(item.ProjectDir, "shortdrama-project.json"),
                    """{"bookId":"dramabox:book","episodeCount":2}""");
            }
            var downloadCalls = new List<DramaDownloadRequest>();
            var resume = new DramaDownloadResume("dramabox:book", new HashSet<int> { 1 });
            var attempts = 0;
            var downloader = new CallbackDownloader(request =>
            {
                downloadCalls.Add(request);
                if (request.ProjectDir == limited.ProjectDir && (++attempts == 1 || exhaust))
                    return new DramaDownloadResult(false, request.OutputDir, 1, "签名限流")
                    {
                        RateLimit = new DramaDownloadRateLimit(
                            DateTimeOffset.UtcNow.AddMilliseconds(attempts == 1 ? 1500 : 450), "签名限流", 429),
                        Resume = resume,
                    };

                File.WriteAllBytes(Path.Combine(request.OutputDir, "episode-2.mp4"), TinyMp4Bytes.Value);
                return new DramaDownloadResult(true, request.OutputDir, 2);
            });
            var runner = new QueueWorkerRunner((_, _, _, _) => Task.FromResult(""),
                sharedProjectSlots: new QueueProjectSlotCoordinator(), dramaDownloader: downloader);
            var summary = await runner.RunAsync(workspace.FullName, [limited, other],
                new QueueRunOptions { EnabledSteps = [QueueStepKeys.Download], ProjectConcurrency = 1 },
                new ImmediatePublishHost(), CreateAccountStore(account), FinalAction.None, null, null, cts.Token);

            Assert.Equal(limited.ProjectDir, downloadCalls[0].ProjectDir);
            Assert.Equal(other.ProjectDir, downloadCalls[1].ProjectDir);
            Assert.Equal(resume, downloadCalls[2].Resume);
            Assert.Equal(exhaust ? 4 : 2, attempts);
            Assert.Equal(exhaust ? 1 : 0, summary.FailedCount);
            Assert.Equal(QueueStepStatus.Completed, other.StepStates[QueueStepKeys.Download]);
            Assert.Equal(exhaust ? QueueStepStatus.Failed : QueueStepStatus.Completed,
                limited.StepStates[QueueStepKeys.Download]);
            Assert.Equal(QueueStepStatus.Pending, limited.StepStates[QueueStepKeys.VideoDedup]);
            Assert.Equal(QueueStepStatus.Pending, limited.StepStates[QueueStepKeys.UploadSeries]);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Automatic_queue_skips_preparation_for_quota_limited_account_only()
    {
        using var settings = ClientSettingsStore.UseSettingsForTests(() => new ClientSettings
        {
            DramaSourceChain = "dramabox",
        });
        var workspace = Directory.CreateTempSubdirectory("queue-auto-quota-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var fullAccount = CreateCommandAccount(workspace.FullName);
            var availableAccount = new TikTokAccountProfile { Id = "available", Name = "available" };
            var held = CreateReadyToUploadItem(1, fullAccount, workspace.FullName);
            var ready = CreateReadyToUploadItem(2, availableAccount, workspace.FullName);
            foreach (var item in new[] { held, ready })
            {
                item.EpisodeCount = 2;
                item.StepStates[QueueStepKeys.Download] = QueueStepStatus.Pending;
                WriteDownloadSourceMaterials(item.ProjectDir);
                File.WriteAllText(Path.Combine(item.ProjectDir, "shortdrama-project.json"),
                    """{"bookId":"dramabox:book","episodeCount":2}""");
            }

            var calls = new List<string>();
            var downloader = new CallbackDownloader(request =>
            {
                calls.Add(request.ProjectDir);
                File.WriteAllBytes(Path.Combine(request.OutputDir, "episode-2.mp4"), TinyMp4Bytes.Value);
                return new DramaDownloadResult(true, request.OutputDir, 2);
            });
            var runner = new QueueWorkerRunner((_, _, _, _) => Task.FromResult(""), dramaDownloader: downloader)
            {
                IsUploadQuotaFull = accountId => accountId == fullAccount.Id,
            };
            await runner.RunAsync(workspace.FullName, [held, ready],
                new QueueRunOptions { EnabledSteps = [QueueStepKeys.Download], IsXingeAutoPublish = true },
                new ImmediatePublishHost(), CreateAccountStore([fullAccount, availableAccount], fullAccount.Id),
                FinalAction.None, null, null, timeout.Token);

            Assert.Equal(new[] { ready.ProjectDir }, calls);
            Assert.Equal(QueueStepStatus.Pending, held.StepStates[QueueStepKeys.Download]);
            Assert.Equal(QueueStepStatus.Completed, ready.StepStates[QueueStepKeys.Download]);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private sealed class CallbackDownloader(Func<DramaDownloadRequest, DramaDownloadResult> download) : IDramaDownloader
    {
        public Task<DramaDownloadResult> DownloadAsync(DramaDownloadRequest request,
            IProgress<string>? progress, CancellationToken cancellationToken) =>
            Task.FromResult(download(request));
    }

    private sealed class AsyncCallbackDownloader(
        Func<DramaDownloadRequest, CancellationToken, Task<DramaDownloadResult>> download) : IDramaDownloader
    {
        public Task<DramaDownloadResult> DownloadAsync(DramaDownloadRequest request,
            IProgress<string>? progress, CancellationToken cancellationToken) =>
            download(request, cancellationToken);
    }

    [Fact]
    public async Task Queue_command_stops_one_workspace_and_runs_the_remaining_steps_on_resume()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var account = CreateCommandAccount(directory.FullName);
            var store = CreateAccountStore(account);
            var item = CreateCommandProject(directory.FullName, account);
            using var http = new HttpClient();
            var runner = CreateCommandRunner(http, directory.FullName);
            var execution = new QueueExecutionUseCase(runner);
            var target = new WorkspaceQueueTarget(directory.FullName + Path.DirectorySeparatorChar,
                "test", account.Id, [item.ProjectDir]);
            var host = new BlockingPublishHost();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            var first = ExecuteCommandAsync(execution, target, store, host, [item], timeout.Token);
            await host.WaitForPublishCountAsync(1).WaitAsync(timeout.Token);

            execution.IsActive(directory.FullName).Should().BeTrue();
            execution.TryReserveWorkspaceForDeletion(directory.FullName).Should().BeNull();
            execution.TryStopWorkspace(directory.FullName, "another-account", () => { }).Should().BeFalse();
            execution.TryStopWorkspace(directory.FullName, account.Id, () => { }).Should().BeTrue();

            var stopped = await first.WaitAsync(timeout.Token);
            stopped!.Stopped.Should().BeTrue();
            execution.IsBusy(directory.FullName).Should().BeFalse();
            var persisted = WorkspaceQueueDatabase.Load(directory.FullName).Items.Should().ContainSingle().Which;
            persisted.StepStates[QueueStepRegistry.Download].Should().Be(QueueStepStatus.Completed);
            persisted.StepStates[QueueStepRegistry.UploadSeries].Should().NotBe(QueueStepStatus.Completed);

            var resumeHost = new ImmediatePublishHost();
            var resumed = await ExecuteCommandAsync(execution, target, store, resumeHost, null, timeout.Token);
            resumed!.SuccessCount.Should().Be(1);
            resumeHost.PublishedProjectDirs.Should().Equal(item.ProjectDir);
            var completed = WorkspaceQueueDatabase.Load(directory.FullName).Items.Should().ContainSingle().Which;
            completed.StepStates[QueueStepRegistry.Download].Should().Be(QueueStepStatus.Completed);
            completed.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("api", null, FinalAction.Publish)]
    [InlineData("playwright", null, FinalAction.Publish)]
    [InlineData("api", FinalAction.Draft, FinalAction.Draft)]
    [InlineData("playwright", FinalAction.None, FinalAction.None)]
    public async Task Queue_command_uses_system_submit_unless_the_caller_explicitly_overrides_it(
        string uploadStrategy, FinalAction? actionOverride, FinalAction expectedAction)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var account = CreateCommandAccount(directory.FullName);
            account.TiktokUploadStrategy = uploadStrategy;
            account.TiktokSubmitEnabled = false;
            account.TiktokSubmitAction = "save";
            var store = CreateAccountStore(account);
            var item = CreateCommandProject(directory.FullName, account);
            using var http = new HttpClient();
            var execution = new QueueExecutionUseCase(CreateCommandRunner(http, directory.FullName));
            var target = new WorkspaceQueueTarget(
                directory.FullName, "test", account.Id, [item.ProjectDir], FinalActionOverride: actionOverride);
            var host = new ImmediatePublishHost();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            var summary = await ExecuteCommandAsync(execution, target, store, host, [item], timeout.Token);

            summary!.SuccessCount.Should().Be(1);
            host.PublishedActions.Should().Equal(expectedAction);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Queue_command_retry_keeps_completed_steps_and_ignores_unowned_or_deleted_paths()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var account = CreateCommandAccount(directory.FullName);
            var store = CreateAccountStore(account);
            var item = CreateCommandProject(directory.FullName, account);
            var deleted = CreateCommandProject(directory.FullName, account);
            WorkspaceQueueService.CommitProjectDeletion(directory.FullName, deleted.ProjectDir);
            using var http = new HttpClient();
            var runner = CreateCommandRunner(http, directory.FullName);
            var execution = new QueueExecutionUseCase(runner);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var target = new WorkspaceQueueTarget(directory.FullName, "test", account.Id, [item.ProjectDir]);

            var failed = await ExecuteCommandAsync(execution, target, store, new FirstUploadFailsHost(false), [item], timeout.Token);
            failed!.FailedCount.Should().Be(1);
            var retryHost = new ImmediatePublishHost();
            var retry = await new QueueRetryUseCase(execution, runner).ExecuteAsync(account.Id, store,
                [new(item.ProjectDir), new(deleted.ProjectDir), new(Path.GetTempPath())], _ => false,
                async retryTarget => (await ExecuteCommandAsync(execution, retryTarget, store, retryHost, null, timeout.Token,
                    forceRerun: true))?.SuccessCount == 1,
                (_, prepared) =>
                {
                    var candidate = prepared.AllItems.Should().ContainSingle().Which;
                    candidate.StepStates[QueueStepRegistry.Download].Should().Be(QueueStepStatus.Completed);
                    candidate.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Failed);
                }, failedOnly: true);

            retry.Accepted.Should().BeTrue(retry.Message);
            retryHost.PublishedProjectDirs.Should().Equal(item.ProjectDir);
            Directory.Exists(deleted.ProjectDir).Should().BeTrue();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Manual_failed_retry_does_not_start_a_healthy_queued_project()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var account = CreateCommandAccount(directory.FullName);
            var store = CreateAccountStore(account);
            var item = CreateCommandProject(directory.FullName, account);
            WorkspaceQueueDatabase.Save(directory.FullName, [item]);
            using var http = new HttpClient();
            var runner = CreateCommandRunner(http, directory.FullName);
            var retry = await new QueueRetryUseCase(new QueueExecutionUseCase(runner), runner).ExecuteAsync(
                account.Id, store, [new(item.ProjectDir)], _ => false,
                _ => throw new Xunit.Sdk.XunitException("Healthy project was retried."),
                (_, _) => throw new Xunit.Sdk.XunitException("Healthy project was prepared."),
                failedOnly: true);

            retry.Accepted.Should().BeFalse();
            retry.Message.Should().Contain("没有符合条件的失败项目");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Queue_command_rejects_a_foreign_workspace_and_does_not_open_a_session()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var owned = directory.CreateSubdirectory("owned");
            var foreign = directory.CreateSubdirectory("foreign");
            var account = CreateCommandAccount(owned.FullName);
            var store = CreateAccountStore(account);
            using var http = new HttpClient();
            var execution = new QueueExecutionUseCase(CreateCommandRunner(http, directory.FullName));
            var invoked = false;
            Func<Task> command = () => execution.InSessionAsync([new(foreign.FullName, "wrong", account.Id)], store,
                (_, _) => Task.FromResult(invoked = true), CancellationToken.None);

            await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("*配置不一致*");
            invoked.Should().BeFalse();
            execution.IsBusy(foreign.FullName).Should().BeFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Queue_command_batch_skips_unchecked_work_and_can_cancel_one_preparation()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var idleDirectory = directory.CreateSubdirectory("idle").FullName;
            var otherDirectory = directory.CreateSubdirectory("other").FullName;
            var idle = CreateCommandAccount(idleDirectory);
            var other = new TikTokAccountProfile { Id = "other", Name = "other", TiktokUploadProfilePath = otherDirectory };
            var store = CreateAccountStore([idle, other], idle.Id);
            var uncheckedItem = CreateCommandProject(idleDirectory, idle);
            uncheckedItem.Enabled = false;
            using var http = new HttpClient();
            var execution = new QueueExecutionUseCase(CreateCommandRunner(http, directory.FullName));
            var targets = new WorkspaceQueueTarget[] { new(idleDirectory, "idle", idle.Id), new(otherDirectory, "other", other.Id) };
            var options = new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] };

            await execution.InSessionAsync(targets, store, async (batch, ct) =>
            {
                var idlePlan = await execution.PrepareAsync(batch[0], options, store, [uncheckedItem], ct, skipIdleWorkspace: true);
                idlePlan.Should().BeNull();
                execution.TryStopWorkspace(otherDirectory, other.Id, () => { }).Should().BeTrue();
                Func<Task> prepare = () => execution.PrepareAsync(batch[1], options, store, null, ct, skipIdleWorkspace: true);
                await prepare.Should().ThrowAsync<OperationCanceledException>();
                ct.IsCancellationRequested.Should().BeFalse();
                return true;
            }, CancellationToken.None);

            execution.IsBusy(otherDirectory).Should().BeFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Exit_cancels_all_workspaces_and_waits_for_terminal_persistence()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var first = CreateCommandAccount(directory.CreateSubdirectory("first").FullName);
            var second = new TikTokAccountProfile
            {
                Id = "second", Name = "second", TiktokUploadProfilePath = directory.CreateSubdirectory("second").FullName,
            };
            var store = CreateAccountStore([first, second], first.Id);
            var targets = new WorkspaceQueueTarget[]
            {
                new(first.TiktokUploadProfilePath, "first", first.Id),
                new(second.TiktokUploadProfilePath, "second", second.Id),
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var http = new HttpClient();
            var execution = new QueueExecutionUseCase(CreateCommandRunner(http, directory.FullName));
            using var persistence = new QueueStatePersistService(TimeSpan.Zero);
            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var batch = execution.InSessionAsync(targets, store, async (workspaces, token) =>
            {
                using var registration = token.Register(() => stopping.TrySetResult());
                running.TrySetResult();
                await finish.Task.WaitAsync(timeout.Token);
                foreach (var workspace in workspaces)
                {
                    var item = CreateCommandProject(workspace.Target.WorkspaceRoot, workspace.Account);
                    item.StatusText = QueueStepStatus.Stopped;
                    persistence.Enqueue(workspace.Target.WorkspaceRoot, [item], new QueueRunOptions());
                }
                await persistence.FlushForExitAsync();
                return token.IsCancellationRequested;
            }, timeout.Token);

            try
            {
                await running.Task.WaitAsync(timeout.Token);
                var exit = execution.StopForExitAsync();
                await stopping.Task.WaitAsync(timeout.Token);
                exit.IsCompleted.Should().BeFalse();
                Func<Task> startAgain = () => execution.InSessionAsync([targets[0]], store,
                    (_, _) => Task.FromResult(true), timeout.Token);
                await startAgain.Should().ThrowAsync<OperationCanceledException>();
                finish.TrySetResult();
                await exit.WaitAsync(timeout.Token);
                (await batch).Should().BeTrue();
                foreach (var target in targets)
                    WorkspaceQueueDatabase.Load(target.WorkspaceRoot).Items.Single().StatusText.Should().Be(QueueStepStatus.Stopped);
            }
            finally
            {
                finish.TrySetResult();
                await batch;
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task Checked_queue_requires_contract_only_for_pending_upload(
        bool selectUpload, bool uploadCompleted, bool contractAvailable)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var account = CreateCommandAccount(directory.FullName);
            account.TiktokUploadStrategy = TikTokUploadChannels.Api;
            account.TiktokStorageStatePath = Path.Combine(directory.FullName, "auth.json");
            File.WriteAllText(account.TiktokStorageStatePath, "{}");
            var store = CreateAccountStore(account);
            var item = CreateCommandProject(directory.FullName, account);
            item.StepStates[QueueStepRegistry.UploadSeries] = uploadCompleted
                ? QueueStepStatus.Completed
                : QueueStepStatus.Pending;
            var options = new QueueRunOptions
            {
                EnabledSteps = selectUpload
                    ? [QueueStepRegistry.Download, QueueStepRegistry.UploadSeries]
                    : [QueueStepRegistry.Download],
            };
            var target = new WorkspaceQueueTarget(directory.FullName, "test", account.Id);
            var preparation = new PreparedQueueExecution(new QueueExecutionTarget(target, account),
                options, [item], [item], [], 1, null);
            var lookups = 0;
            Func<Task> validate = () => CheckedQueueConfiguration.ValidateAsync(preparation, store, (profile, _) =>
            {
                profile.Should().BeSameAs(account);
                lookups++;
                if (contractAvailable)
                    TikTokLicenseContractLookup.TryApply(profile, "CT123");
                return Task.FromResult(contractAvailable ? null : "缺少合同 ID");
            }, CancellationToken.None);

            if (selectUpload && !uploadCompleted && !contractAvailable)
                (await validate.Should().ThrowAsync<CheckedQueueConfigurationException>())
                    .WithMessage("*缺少合同 ID*");
            else
                await validate.Should().NotThrowAsync();

            lookups.Should().Be(selectUpload && !uploadCompleted ? 1 : 0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Checked_queue_reports_missing_configuration_for_the_project_account()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var workspaceAccount = CreateCommandAccount(directory.FullName);
            var projectAccount = new TikTokAccountProfile
            {
                Id = "project-account",
                Name = "项目账号",
                TiktokUploadStrategy = TikTokUploadChannels.Api,
                TiktokStorageStatePath = Path.Combine(directory.FullName, "missing-auth.json"),
                TiktokCustomPublishAccountsEnabled = true,
            };
            var store = CreateAccountStore([workspaceAccount, projectAccount], workspaceAccount.Id);
            var item = CreateCommandProject(directory.FullName, projectAccount);
            item.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.Pending;
            var options = new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] };
            var target = new WorkspaceQueueTarget(directory.FullName, "test", workspaceAccount.Id);
            var preparation = new PreparedQueueExecution(new QueueExecutionTarget(target, workspaceAccount),
                options, [item], [item], [], 1, null);

            Func<Task> validate = () => CheckedQueueConfiguration.ValidateAsync(preparation, store,
                (_, _) => throw new InvalidOperationException("No contract request is expected without login."), CancellationToken.None);

            var exception = (await validate.Should().ThrowAsync<CheckedQueueConfigurationException>()).Which;
            exception.Message.Should().Contain("项目账号").And.Contain("登录状态")
                .And.Contain("合同 ID").And.Contain("获取已创建账号");
            item.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Pending);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static TikTokAccountProfile CreateCommandAccount(string root) => new()
    {
        Id = "command-test", Name = "test", TiktokUploadProfilePath = root,
        TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
    };

    private static WorkspaceQueueOrchestrator CreateCommandRunner(HttpClient http, string directory) =>
        new(new XingeUploadTaskReporter(http, Path.Combine(directory, "outbox.json"), () => null));

    private static QueueProjectItem CreateCommandProject(string workspace, TikTokAccountProfile account)
    {
        var item = CreateReadyToUploadItem(1, account, workspace);
        File.WriteAllText(Path.Combine(item.ProjectDir, "短剧信息.txt"), $"原剧名：{item.OriginalTitle}\n新剧名：{item.NewTitle}\n集数：1");
        WriteDownloadSourceMaterials(item.ProjectDir);
        return item;
    }

    private static Task<QueueWorkerSummary?> ExecuteCommandAsync(QueueExecutionUseCase useCase, WorkspaceQueueTarget target,
        AccountStore accounts, IQueuePublishHost host, IReadOnlyList<QueueProjectItem>? snapshot, CancellationToken ct,
        bool forceRerun = false) =>
        useCase.InSessionAsync([target], accounts, async (targets, token) =>
        {
            var prepared = await useCase.PrepareAsync(targets.Single(),
                new QueueRunOptions
                {
                    EnabledSteps = [QueueStepRegistry.Download, QueueStepRegistry.UploadSeries],
                    ForceRerunCompletedSteps = forceRerun,
                }, accounts, snapshot, token);
            var summary = await useCase.StartPreparedAsync(prepared!, accounts, host, fallbackFinalAction: null, _ => { },
                (root, items) => WorkspaceQueueService.SaveRunOptions(root, items, prepared!.Options), token);
            WorkspaceQueueService.SaveRunOptions(prepared!.Execution.Target.WorkspaceRoot, prepared.Items, prepared.Options);
            return summary;
        }, ct);

    [Fact]
    public void ValidateRunSelection_Uses_Validation_For_Legacy_Repair_With_No_Validation_Record()
    {
        var projectDir = Path.Combine(Path.GetTempPath(), $"tiktok-stale-repair-{Guid.NewGuid():N}");
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "episode-1.avi"), [1]);

        try
        {
            var item = new QueueProjectItem
            {
                ProjectDir = projectDir,
                Enabled = true,
                StepStates = new Dictionary<string, string>
                {
                    [QueueStepRegistry.SmallVideoRepair] = QueueStepStatus.Completed,
                },
            };
            var options = new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.SmallVideoRepair],
            };

            QueueWorkerRunner.ValidateRunSelection([item], options, new AccountStore()).Should().Be(1);
            options.OrderedEnabledSteps().Should().Equal(QueueStepRegistry.MaterialValidate);
            item.StepStates[QueueStepRegistry.SmallVideoRepair].Should().Be(QueueStepStatus.Completed);
        }
        finally
        {
            try { Directory.Delete(projectDir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void ValidateRunSelection_Distinguishes_Completed_Checked_Projects()
    {
        var checkedItem = new QueueProjectItem
        {
            ProjectDir = Path.Combine(Path.GetTempPath(), "completed-checked-project"),
            Enabled = true,
            StepStates =
            {
                [QueueStepRegistry.VideoDedup] = QueueStepStatus.Completed,
                [QueueStepRegistry.UploadSeries] = QueueStepStatus.Completed,
            },
        };
        var uncheckedItem = new QueueProjectItem
        {
            ProjectDir = Path.Combine(Path.GetTempPath(), "unchecked-project"),
            Enabled = false,
        };
        var options = new QueueRunOptions
        {
            EnabledSteps = [QueueStepRegistry.VideoDedup, QueueStepRegistry.UploadSeries],
        };
        var accounts = new AccountStore();

        var action = () => QueueWorkerRunner.ValidateRunSelection(
            [checkedItem, uncheckedItem], options, accounts, [checkedItem.ProjectDir]);
        action.Should().ThrowExactly<QueueSelectedStepsCompletedException>();

        var withMissingProject = () => QueueWorkerRunner.ValidateRunSelection(
            [checkedItem, uncheckedItem], options, accounts,
            [checkedItem.ProjectDir, Path.Combine(Path.GetTempPath(), "missing-checked-project")]);
        withMissingProject.Should().ThrowExactly<InvalidOperationException>()
            .WithMessage("*未匹配到可执行的队列项目*");

        options.ForceRerunCompletedSteps = true;
        action().Should().Be(1);
        options.ForceRerunCompletedSteps = false;

        checkedItem.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.Skipped;
        action.Should().ThrowExactly<InvalidOperationException>();

        checkedItem.StepStates[QueueStepRegistry.UploadSeries] = QueueStepStatus.Failed;
        action().Should().Be(1);
    }

    [Fact]
    public void ValidateRunSelection_Reruns_Completed_Validation_When_File_State_Is_Not_Current()
    {
        var projectDir = Path.Combine(Path.GetTempPath(), $"tiktok-stale-validation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "episode-1.avi"), [1]);

        try
        {
            var item = new QueueProjectItem
            {
                ProjectDir = projectDir,
                Enabled = true,
                StepStates = new Dictionary<string, string>
                {
                    [QueueStepRegistry.MaterialValidate] = QueueStepStatus.Completed,
                },
            };
            var options = new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.MaterialValidate],
            };

            QueueWorkerRunner.ValidateRunSelection([item], options, new AccountStore(), [projectDir]).Should().Be(1);
        }
        finally
        {
            try { Directory.Delete(projectDir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void ValidateRunSelection_loads_client_settings_once_per_pass()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tiktok-settings-once-{Guid.NewGuid():N}");
        try
        {
            var items = Enumerable.Range(1, 4)
                .Select(index =>
                {
                    var projectDir = Path.Combine(root, $"project-{index}");
                    Directory.CreateDirectory(projectDir);
                    return new QueueProjectItem
                    {
                        ProjectDir = projectDir,
                        Enabled = true,
                        StepStates = new Dictionary<string, string>
                        {
                            [QueueStepRegistry.GeneratePoster] = QueueStepStatus.Completed,
                            [QueueStepRegistry.GenerateProjectImages] = QueueStepStatus.Completed,
                        },
                    };
                })
                .ToArray();
            var options = new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.GeneratePoster, QueueStepRegistry.GenerateProjectImages],
            };
            var loads = 0;

            QueueWorkerRunner.ValidateRunSelection(
                items,
                options,
                new AccountStore(),
                projectDirFilter: null,
                settingsLoader: () =>
                {
                    loads++;
                    return new ClientSettings();
                });

            loads.Should().Be(1);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(30, 29, false, false)]
    [InlineData(30, 29, false, true)]
    [InlineData(30, 30, false, false)]
    [InlineData(32, 31, false, false)]
    [InlineData(32, 27, true, false)]
    [InlineData(32, 27, true, true)]
    public async Task Queue_enforces_the_configured_minimum_for_new_dedup_and_upload(
        int minimum, int plannedCount, bool alreadyDeduplicated, bool includeUpload)
    {
        using var settings = ClientSettingsStore.UseSettingsForTests(
            () => minimum == TikTokAccountProfile.DefaultMinimumEpisodeCount
                ? new ClientSettings()
                : new ClientSettings { PublishMinimumEpisodeCount = minimum });
        var workspace = Directory.CreateTempSubdirectory("tiktok-dedup-count-");
        var previousDataRoot = AppPaths.DataRootOverride;
        var previousProbe = VideoDedupService.ProbeForTests;
        var previousEncoder = VideoDedupService.EncoderForTests;
        var previousRunProcess = VideoDedupService.RunProcessForTests;
        try
        {
            AppPaths.DataRootOverride = Path.Combine(workspace.FullName, "app-data");
            var account = CreateCommandAccount(workspace.FullName);
            VideoDedupTemplateCatalog.OpenDefault().SaveAccountConfiguration(
                VideoDedupTemplateAccount.ForTikTok(account),
                VideoDedupTemplateCatalog.FollowDefaultId,
                preset: new VideoDedupPreset { MinimumDurationSeconds = 30, MaximumDurationSeconds = 30 });
            var item = CreateCommandProject(workspace.FullName, account);
            var sourceCount = alreadyDeduplicated ? plannedCount : plannedCount * 2;
            for (var index = 2; index <= sourceCount; index++)
                await File.WriteAllBytesAsync(Path.Combine(item.ProjectDir, $"episode-{index}.mp4"), TinyMp4Bytes.Value);
            item.EpisodeCount = sourceCount;
            item.StepStates[QueueStepRegistry.VideoDedup] =
                alreadyDeduplicated ? QueueStepStatus.Completed : QueueStepStatus.Pending;
            item.StepStates[QueueStepRegistry.RewriteInfo] = QueueStepStatus.Pending;
            item.StepStates[QueueStepRegistry.MaterialValidate] = QueueStepStatus.Pending;
            var encoded = 0;
            VideoDedupService.ProbeForTests = (_, _) =>
                Task.FromResult(new VideoDedupProbe(15, 1080, 1920, true));
            VideoDedupService.EncoderForTests = "libx264";
            VideoDedupService.RunProcessForTests = (arguments, _) =>
            {
                Interlocked.Increment(ref encoded);
                File.WriteAllBytes(arguments[^1], TinyMp4Bytes.Value);
                return Task.CompletedTask;
            };

            var host = new ImmediatePublishHost();
            var options = new QueueRunOptions
            {
                EnabledSteps = includeUpload
                    ? [QueueStepRegistry.VideoDedup, QueueStepRegistry.RewriteInfo, QueueStepRegistry.MaterialValidate, QueueStepRegistry.UploadSeries]
                    : [QueueStepRegistry.VideoDedup],
            };

            var summary = await new QueueWorkerRunner().RunAsync(
                workspace.FullName, [item], options, host, CreateAccountStore(account), FinalAction.None,
                onProgress: null, onPersist: null, CancellationToken.None);

            var dedupRejected = !alreadyDeduplicated && plannedCount < minimum;
            var uploadRejected = includeUpload && alreadyDeduplicated && plannedCount < minimum;
            encoded.Should().Be(!alreadyDeduplicated && !dedupRejected ? plannedCount : 0);
            item.StepStates[QueueStepRegistry.VideoDedup].Should().Be(
                dedupRejected ? QueueStepStatus.Failed : QueueStepStatus.Completed);
            item.StepStates[QueueStepRegistry.RewriteInfo].Should().Be(QueueStepStatus.Pending);
            item.StepStates[QueueStepRegistry.MaterialValidate].Should().Be(
                uploadRejected ? QueueStepStatus.Failed : QueueStepStatus.Pending);
            summary.FailedCount.Should().Be(dedupRejected || uploadRejected ? 1 : 0);
            if (dedupRejected)
                item.LastError.Should().Contain($"预计去重后 {plannedCount} 集，低于平台配置的最小集数 {minimum}，未开始编码。");
            if (uploadRejected)
                item.LastError.Should().Contain($"实际视频 {plannedCount} 集，低于平台配置的最小集数 {minimum}");
            host.PublishedProjectDirs.Should().BeEmpty();
            Directory.GetFiles(item.ProjectDir, "*.mp4").Should().HaveCount(sourceCount);
        }
        finally
        {
            VideoDedupService.ProbeForTests = previousProbe;
            VideoDedupService.EncoderForTests = previousEncoder;
            VideoDedupService.RunProcessForTests = previousRunProcess;
            AppPaths.DataRootOverride = previousDataRoot;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            workspace.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_deletes_project_videos_when_automatically_archiving_a_successful_upload()
    {
        var workspace = Directory.CreateTempSubdirectory("tiktok-auto-archive-");
        try
        {
            var account = CreateCommandAccount(workspace.FullName);
            var item = CreateCommandProject(workspace.FullName, account);
            var options = new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                AutoArchiveAfterUpload = true,
            };

            await new QueueWorkerRunner().RunAsync(
                workspace.FullName, new List<QueueProjectItem> { item }, options,
                new ImmediatePublishHost(), CreateAccountStore(account),
                FinalAction.None, onProgress: null, onPersist: null, CancellationToken.None);

            item.Archived.Should().BeTrue();
            var archiveRoot = account.ResolveArchiveRootPath(workspace.FullName);
            TikTokArchivedProjectService.List(workspace.FullName, archiveRoot).Should().ContainSingle();
            Directory.EnumerateFiles(archiveRoot, "*.mp4", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            workspace.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_uploads_all_projects_when_preupload_steps_complete_synchronously()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-test",
            Name = "test",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var items = Enumerable.Range(1, 7)
            .Select(index => CreateReadyToUploadItem(index, account))
            .ToList();
        foreach (var item in items)
        {
            WriteDownloadSourceMaterials(item.ProjectDir);
            File.WriteAllText(Path.Combine(item.ProjectDir, "shortdrama-project.json"), """{"episodeCount":1}""");
        }
        var host = new ImmediatePublishHost();
        var options = new QueueRunOptions
        {
            EnabledSteps = [QueueStepRegistry.Download, QueueStepRegistry.UploadSeries],
            ProjectConcurrency = 4,
        };
        var progressMessages = new List<string>();

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-test"),
            items,
            options,
            host,
            store,
            FinalAction.None,
            onProgress: progress =>
            {
                lock (progressMessages)
                    progressMessages.Add($"{progress.Item?.OriginalTitle}: {progress.StepKey}: {progress.Message}");
            },
            onPersist: null,
            CancellationToken.None);

        var progressText = string.Join(Environment.NewLine, progressMessages);
        summary.TotalCount.Should().Be(7);
        summary.SuccessCount.Should().Be(7, progressText);
        summary.FailedCount.Should().Be(0, progressText);
        host.PublishedProjectDirs.Should().HaveCount(7, progressText);
        items.Should().OnlyContain(item =>
            item.StepStates.GetValueOrDefault(QueueStepRegistry.UploadSeries) == QueueStepStatus.Completed);
    }

    [Fact]
    public async Task StartPreUploadPipeline_returns_before_a_synchronous_pipeline_prefix_completes()
    {
        using var pipelineEntered = new ManualResetEventSlim(false);
        using var releasePipeline = new ManualResetEventSlim(false);
        using var schedulerReturned = new ManualResetEventSlim(false);
        Task? pipelineTask = null;

        var schedulerTask = Task.Run(() =>
        {
            pipelineTask = QueueWorkerRunner.StartPreUploadPipeline(
                () =>
                {
                    pipelineEntered.Set();
                    releasePipeline.Wait(TimeSpan.FromSeconds(5));
                    return Task.CompletedTask;
                },
                CancellationToken.None);
            schedulerReturned.Set();
        });

        var returnedWithoutBlocking = schedulerReturned.Wait(TimeSpan.FromSeconds(2));
        var pipelineStarted = pipelineEntered.Wait(TimeSpan.FromSeconds(2));
        releasePipeline.Set();

        await schedulerTask.WaitAsync(TimeSpan.FromSeconds(5));
        await pipelineTask!.WaitAsync(TimeSpan.FromSeconds(5));

        returnedWithoutBlocking.Should().BeTrue(
            "the scheduler must be able to fill the remaining project concurrency slots");
        pipelineStarted.Should().BeTrue();
    }

    [Fact]
    public async Task RunAsync_rejects_empty_or_all_whitespace_explicit_project_filter()
    {
        var account = new TikTokAccountProfile { Id = "acct-filter-empty", Name = "filter-empty" };
        var store = CreateAccountStore(account);
        var item = CreateReadyToUploadItem(1, account);
        var host = new ImmediatePublishHost();
        var options = new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] };
        IReadOnlyCollection<string>[] invalidFilters =
        [
            Array.Empty<string>(),
            ["", "   "],
        ];

        foreach (var filter in invalidFilters)
        {
            var action = () => new QueueWorkerRunner().RunAsync(
                Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-empty-filter-test"),
                [item],
                options,
                host,
                store,
                FinalAction.None,
                onProgress: null,
                onPersist: null,
                CancellationToken.None,
                projectDirFilter: filter);

            await action.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*项目筛选*");
        }

        host.PublishedProjectDirs.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_rejects_explicit_project_filter_with_zero_candidates()
    {
        var account = new TikTokAccountProfile { Id = "acct-filter-miss", Name = "filter-miss" };
        var store = CreateAccountStore(account);
        var item = CreateReadyToUploadItem(1, account);
        var host = new ImmediatePublishHost();
        var nonMatchingProjectDir = Path.Combine(Path.GetTempPath(), $"tiktok-filter-miss-{Guid.NewGuid():N}");

        var action = () => new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-missing-filter-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None,
            projectDirFilter: [nonMatchingProjectDir]);

        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*未匹配到可执行的队列项目*");
        host.PublishedProjectDirs.Should().BeEmpty();
    }

    [Fact]
    public async Task Automatic_queue_retries_a_failed_upload_before_starting_the_next_drama()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-automatic-retry",
            Name = "automatic-retry",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var first = CreateReadyToUploadItem(1, account);
        var next = CreateReadyToUploadItem(2, account);
        var host = new FirstUploadFailsHost(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var summary = await CreateRunnerWithSerialUploads().RunAsync(
            Path.GetDirectoryName(first.ProjectDir)!,
            [first, next],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
                PrioritizeFailedProjects = true,
            },
            host, CreateAccountStore(account), FinalAction.None, null, null, timeout.Token,
            projectDirFilter: [first.ProjectDir, next.ProjectDir]);

        host.PublishedProjectDirs.Should().Equal(first.ProjectDir, first.ProjectDir, next.ProjectDir);
        first.AutomaticRetryAttempts.Should().Be(1);
        QueueProjectItem.FromPayload(first.ToPayload()).AutomaticRetryAttempts.Should().Be(1);
        summary.SuccessCount.Should().Be(2);
        summary.FailedCount.Should().Be(0);
    }

    [Fact]
    public async Task RunAsync_executes_only_filtered_projects_in_filter_order()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-filter-order",
            Name = "filter-order",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var first = CreateReadyToUploadItem(1, account);
        var skipped = CreateReadyToUploadItem(2, account);
        var last = CreateReadyToUploadItem(3, account);
        var host = new ImmediatePublishHost();

        var summary = await CreateRunnerWithSerialUploads().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-filter-order-test"),
            [first, skipped, last],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
            },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None,
            projectDirFilter: [last.ProjectDir, first.ProjectDir]);

        summary.TotalCount.Should().Be(2);
        host.PublishedProjectDirs.Should().Equal(last.ProjectDir, first.ProjectDir);
        skipped.StepStates.GetValueOrDefault(QueueStepRegistry.UploadSeries)
            .Should().NotBe(QueueStepStatus.Completed);
    }

    [Fact]
    public async Task RunAsync_allows_null_filter_when_no_project_needs_work()
    {
        var account = new TikTokAccountProfile { Id = "acct-filter-null", Name = "filter-null" };
        var store = CreateAccountStore(account);
        var completed = CreateCompletedItem(1, account);
        var host = new ImmediatePublishHost();

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-null-filter-test"),
            [completed],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None,
            projectDirFilter: null);

        summary.TotalCount.Should().Be(0);
        host.PublishedProjectDirs.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_copyright_proof_completion_edits_project_when_historical_upload_is_completed()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-copyright-proof-completion",
            Name = "copyright-proof-completion",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var completed = CreateCompletedItem(1, account);
        const string historicalUploadTime = "2026-01-02T03:04:05+08:00";
        completed.UploadCompletedAt = historicalUploadTime;
        var host = new ImmediatePublishHost();
        var options = new QueueRunOptions();
        options.ConfigureForCopyrightProofCompletion();
        options.EnabledSteps = [QueueStepRegistry.UploadSeries];
        var progress = new List<string>();

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-copyright-proof-completion-test"),
            [completed],
            options,
            host,
            store,
            FinalAction.None,
            onProgress: update => progress.Add(update.Message),
            onPersist: null,
            CancellationToken.None);

        var progressText = string.Join(Environment.NewLine, progress);
        summary.TotalCount.Should().Be(1);
        summary.SuccessCount.Should().Be(1, progressText);
        summary.FailedCount.Should().Be(0, progressText);
        host.BrowserReadyCalls.Should().Be(1, progressText);
        host.PublishedProjectDirs.Should().Equal([completed.ProjectDir], progressText);
        completed.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
        completed.UploadCompletedAt.Should().Be(
            historicalUploadTime,
            "editing copyright proof is not a new series upload");
    }

    [Fact]
    public async Task RunAsync_rejects_matching_filter_when_no_selected_step_needs_work()
    {
        var account = new TikTokAccountProfile { Id = "acct-filter-complete", Name = "filter-complete" };
        var store = CreateAccountStore(account);
        var completed = CreateCompletedItem(1, account);
        var host = new ImmediatePublishHost();

        var action = () => new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-complete-filter-test"),
            [completed],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None,
            projectDirFilter: [completed.ProjectDir]);

        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*未匹配到可执行的队列项目*");
        host.PublishedProjectDirs.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_skips_failed_upload_and_continues_same_account_queue(bool throwException)
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-skip-failure",
            Name = "skip-failure",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var failedItem = CreateReadyToUploadItem(1, account);
        var nextItem = CreateReadyToUploadItem(2, account);
        failedItem.QueuedAt = "2026-01-01T00:00:00";
        nextItem.QueuedAt = "2026-01-01T00:00:01";
        var items = new List<QueueProjectItem> { failedItem, nextItem };
        var host = new FirstUploadFailsHost(throwException);
        var runner = CreateRunnerWithSerialUploads();
        var progressMessages = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var summary = await runner.RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-skip-upload-failure-test"),
            items,
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 2,
            },
            host,
            store,
            FinalAction.None,
            onProgress: progress => progressMessages.Add(progress.Message),
            onPersist: null,
            cts.Token);

        summary.Stopped.Should().BeFalse();
        summary.SuccessCount.Should().Be(1);
        summary.FailedCount.Should().Be(1);
        host.PublishedProjectDirs.Should().Equal(failedItem.ProjectDir, nextItem.ProjectDir);
        failedItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(
            throwException ? QueueStepStatus.UploadConfirmationRequired : QueueStepStatus.Failed);
        failedItem.LastError.Should().Contain("TimeoutException");
        nextItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
        runner.ManualIntervention.HasPending.Should().BeFalse();
        var expectedLog = throwException ? "上传结果待核对" : "已跳过当前项目并继续后续队列";
        progressMessages.Should().Contain(message => message.Contains(expectedLog, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_still_stops_queue_for_explicit_daily_limit_result()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-daily-limit",
            Name = "daily-limit",
            TiktokAccountNickname = "账号2",
            TiktokLoginEmail = "2720937754@qq.com",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var firstItem = CreateReadyToUploadItem(1, account);
        var nextItem = CreateReadyToUploadItem(2, account);
        firstItem.QueuedAt = "2026-01-01T00:00:00";
        nextItem.QueuedAt = "2026-01-01T00:00:01";
        var host = new DailyLimitPublishHost();
        var progressMessages = new List<string>();

        var summary = await CreateRunnerWithSerialUploads().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-daily-limit-test"),
            [firstItem, nextItem],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 2,
            },
            host,
            store,
            FinalAction.None,
            onProgress: progress => progressMessages.Add(progress.Message),
            onPersist: null,
            CancellationToken.None);

        summary.Stopped.Should().BeTrue();
        summary.SuccessCount.Should().Be(0);
        summary.FailedCount.Should().Be(1);
        host.PublishedProjectDirs.Should().Equal(firstItem.ProjectDir);
        firstItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.UploadDailyLimit);
        progressMessages.Should().Contain(message =>
            message.Contains("账号「账号2（2720937754@qq.com）」已达单日创建剧集上限", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Confirmed_platform_limit_only_stops_new_uploads_for_the_affected_account()
    {
        var limited = new TikTokAccountProfile { Id = "limited-account", Name = "Limited" };
        var other = new TikTokAccountProfile { Id = "other-account", Name = "Other" };
        var first = CreateReadyToUploadItem(1, limited);
        var next = CreateReadyToUploadItem(2, limited);
        var unaffected = CreateReadyToUploadItem(3, other);
        first.QueuedAt = "2026-01-01T00:00:00";
        next.QueuedAt = "2026-01-01T00:00:01";
        unaffected.QueuedAt = "2026-01-01T00:00:02";
        var confirmations = new List<string?>();
        var host = new ImmediatePublishHost(publishAsync: (item, _, _) =>
            Task.FromResult(item.ProjectDir == first.ProjectDir
                ? PublishResult.PlatformDailyLimit("平台确认单日创建剧集上限")
                : PublishResult.Success()));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var summary = await CreateRunnerWithSerialUploads().RunAsync(
            Path.Combine(Path.GetTempPath(), "queue-platform-limit-account-isolation"),
            [first, next, unaffected],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host, CreateAccountStore([limited, other], limited.Id), FinalAction.None,
            progress =>
            {
                if (progress.PlatformDailyLimitAccountId is not null)
                    confirmations.Add(progress.PlatformDailyLimitAccountId);
            }, null, timeout.Token);
        host.PublishedProjectDirs.Should().BeEquivalentTo([first.ProjectDir, unaffected.ProjectDir]);
        confirmations.Should().Equal(limited.Id);
        summary.SuccessCount.Should().Be(1);
        next.UploadSeriesStatus.Should().Be(QueueStepStatus.UploadDailyLimit);
    }

    [Fact]
    public async Task Platform_daily_limit_stops_admission_before_the_reporter_finishes_and_drains_active_uploads()
    {
        var root = Directory.CreateTempSubdirectory("queue-web-limit-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLimited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<QueueWorkerSummary>? run = null;
        try
        {
            var account = CreateCommandAccount(root.FullName);
            var limited = CreateReadyToUploadItem(1, account, root.FullName);
            var active = CreateReadyToUploadItem(2, account, root.FullName);
            var waiting = CreateReadyToUploadItem(3, account, root.FullName);
            var slots = new UploadSlotCoordinator();
            slots.Configure(2);
            var host = new ImmediatePublishHost(publishAsync: async (item, options, ct) =>
            {
                if (item.ProjectDir == limited.ProjectDir)
                {
                    await secondStarted.Task.WaitAsync(ct);
                    options.NotifyPlatformDailyLimit!();
                    // The browser can still be capturing the failure snapshot.
                    await finishLimited.Task.WaitAsync(ct);
                    return PublishResult.PlatformDailyLimit("TikTok 单日创建剧集上限：提交被拒绝", uploadConfirmationPending: true);
                }

                if (item.ProjectDir == active.ProjectDir)
                {
                    secondStarted.TrySetResult();
                    await finishSecond.Task.WaitAsync(ct);
                }

                return PublishResult.Success();
            });

            run = new QueueWorkerRunner(sharedUploadSlots: slots).RunAsync(root.FullName, [limited, active, waiting],
                new() { EnabledSteps = [QueueStepKeys.UploadSeries], ProjectConcurrency = 3 }, host,
                CreateAccountStore(account), FinalAction.Publish, null,
                items =>
                {
                    if (items.Any(item => item.ProjectDir == waiting.ProjectDir && item.StatusText == QueueStepStatus.Stopped))
                        waitingStopped.TrySetResult();
                    if (items.Any(item => item.ProjectDir == active.ProjectDir && item.UploadSeriesStatus == QueueStepStatus.Completed))
                        secondCompleted.TrySetResult();
                }, timeout.Token, projectDirFilter: [limited.ProjectDir, active.ProjectDir, waiting.ProjectDir]);

            await waitingStopped.Task.WaitAsync(timeout.Token);
            finishSecond.TrySetResult();
            await secondCompleted.Task.WaitAsync(timeout.Token);
            finishLimited.TrySetResult();

            var summary = await run;
            summary.Stopped.Should().BeTrue();
            summary.SuccessCount.Should().Be(1);
            host.PublishedProjectDirs.Should().BeEquivalentTo([limited.ProjectDir, active.ProjectDir]);
            limited.UploadSeriesStatus.Should().Be(QueueStepStatus.UploadDailyLimit);
            limited.UploadConfirmationPending.Should().BeTrue();
        }
        finally
        {
            finishSecond.TrySetResult();
            finishLimited.TrySetResult();
            if (run is not null)
                await run.WaitAsync(TimeSpan.FromSeconds(20));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_copyright_proof_completion_ignores_stop_result_and_continues_queue()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof-continue",
            Name = "proof-continue",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var firstItem = CreateReadyToUploadItem(1, account);
        var nextItem = CreateReadyToUploadItem(2, account);
        firstItem.QueuedAt = "2026-01-01T00:00:00";
        nextItem.QueuedAt = "2026-01-01T00:00:01";
        var host = new DailyLimitPublishHost();
        var options = new QueueRunOptions { ProjectConcurrency = 2 };
        options.ConfigureForCopyrightProofCompletion();
        options.EnabledSteps = [QueueStepRegistry.UploadSeries];
        var progressMessages = new List<string>();

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-proof-continue-test"),
            [firstItem, nextItem],
            options,
            host,
            store,
            FinalAction.None,
            onProgress: progress => progressMessages.Add(progress.Message),
            onPersist: null,
            CancellationToken.None);

        summary.Stopped.Should().BeFalse();
        summary.SuccessCount.Should().Be(0);
        summary.FailedCount.Should().Be(2);
        host.PublishedProjectDirs.Should().Equal(firstItem.ProjectDir, nextItem.ProjectDir);
        firstItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Failed);
        nextItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Failed);
        progressMessages.Should().Contain(message =>
            message.Contains("已忽略停止整个队列标记", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_skips_unexpected_upload_pipeline_fault_and_continues_queue()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-pipeline-fault",
            Name = "pipeline-fault",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var failedItem = CreateReadyToUploadItem(1, account);
        var nextItem = CreateReadyToUploadItem(2, account);
        failedItem.QueuedAt = "2026-01-01T00:00:00";
        nextItem.QueuedAt = "2026-01-01T00:00:01";
        var host = new ImmediatePublishHost();
        var injectFault = true;

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-pipeline-fault-test"),
            [failedItem, nextItem],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 2,
            },
            host,
            store,
            FinalAction.None,
            onProgress: progress =>
            {
                if (injectFault &&
                    ReferenceEquals(progress.Item, failedItem) &&
                    progress.Message.Contains("准备内置浏览器", StringComparison.Ordinal))
                {
                    injectFault = false;
                    throw new InvalidOperationException("unexpected upload pipeline fault");
                }
            },
            onPersist: null,
            CancellationToken.None);

        summary.Stopped.Should().BeFalse();
        summary.SuccessCount.Should().Be(1);
        summary.FailedCount.Should().Be(1);
        failedItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Failed);
        failedItem.LastError.Should().Contain("unexpected upload pipeline fault");
        nextItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
        host.PublishedProjectDirs.Should().Equal(nextItem.ProjectDir);
    }

    [Fact]
    public async Task RunAsync_upload_only_does_not_prepare_unchecked_proof_before_browser()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof",
            Name = "proof",
            TiktokCopyrightMaterialTypes = ["production_agreement"],
        };
        var store = CreateAccountStore(account);
        var item = CreateReadyToUploadItem(1, account);
        item.StepStates[QueueStepRegistry.GenerateProofMaterial] = QueueStepStatus.Pending;
        var host = new ImmediatePublishHost();
        var ensureCalls = 0;
        string? ensuredPath = null;
        QueueProofMaterialPrerequisite ensure = (project, _, _, _) =>
        {
            ensureCalls++;
            var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(project.ProjectDir);
            ensuredPath = TikTokProofMaterialService.GetPdfPath(workflow);
            File.WriteAllBytes(ensuredPath, "%PDF-1.7\nproof"u8.ToArray());
            return Task.FromResult(ensuredPath);
        };
        var progress = new List<string>();

        var summary = await new QueueWorkerRunner(ensure).RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-proof-dependency-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: update => progress.Add(update.Message),
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1, string.Join(Environment.NewLine, progress));
        summary.FailedCount.Should().Be(0);
        ensureCalls.Should().Be(0);
        ensuredPath.Should().BeNull();
        item.StepStates[QueueStepRegistry.GenerateProofMaterial].Should().Be(QueueStepStatus.Pending);
        item.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
        host.BrowserReadyCalls.Should().Be(1);
        progress.Should().NotContain(message => message.Contains("上传前检查当前项目证明材料", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_reuses_completed_proof_without_invoking_generator()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof-completed",
            Name = "proof-completed",
            TiktokCopyrightMaterialTypes = ["production_agreement"],
        };
        var store = CreateAccountStore(account);
        var item = CreateReadyToUploadItem(1, account);
        var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(item.ProjectDir);
        var proofPath = TikTokProofMaterialService.GetPdfPath(workflow);
        File.WriteAllBytes(proofPath, "%PDF-1.7\nproof"u8.ToArray());
        SaveCurrentProofCheckpoint(
            item,
            account,
            [QueueStepRegistry.GenerateProofMaterial, QueueStepRegistry.UploadSeries]);
        var host = new ImmediatePublishHost();
        var ensureCalls = 0;
        QueueProofMaterialPrerequisite ensure = (_, _, _, _) =>
        {
            ensureCalls++;
            return Task.FromException<string>(
                new InvalidOperationException("completed proof must not be regenerated"));
        };
        var progress = new List<string>();

        var summary = await new QueueWorkerRunner(ensure).RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-completed-proof-test"),
            [item],
            new QueueRunOptions
            {
                EnabledSteps =
                [
                    QueueStepRegistry.GenerateProofMaterial,
                    QueueStepRegistry.UploadSeries,
                ],
            },
            host,
            store,
            FinalAction.None,
            onProgress: update => progress.Add(update.Message),
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1, string.Join(Environment.NewLine, progress));
        summary.FailedCount.Should().Be(0);
        ensureCalls.Should().Be(0);
        item.StepStates[QueueStepRegistry.GenerateProofMaterial].Should().Be(QueueStepStatus.Completed);
        item.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
        host.BrowserReadyCalls.Should().Be(1);
        progress.Should().Contain(message =>
            message.Contains("证明材料 已完成，跳过", StringComparison.Ordinal));
        progress.Should().Contain(message =>
            message.Contains("仅校验现有文件", StringComparison.Ordinal));
    }

    [Fact]
    public void Completed_proof_runs_again_before_validation_when_agreement_pdf_is_missing()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof-missing-local-file",
            Name = "proof-missing-local-file",
            TiktokCopyrightMaterialTypes = ["production_agreement"],
        };
        var item = CreateReadyToUploadItem(1, account);
        var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(item.ProjectDir);
        var proofPath = TikTokProofMaterialService.GetPdfPath(workflow);
        if (File.Exists(proofPath)) File.Delete(proofPath);
        var options = new QueueRunOptions
        {
            EnabledSteps =
            [
                QueueStepRegistry.GenerateProofMaterial,
                QueueStepRegistry.MaterialValidate,
                QueueStepRegistry.UploadSeries,
            ],
        };

        QueueWorkerRunner.ShouldRunStep(
                item,
                QueueStepRegistry.GenerateProofMaterial,
                options,
                account)
            .Should().BeTrue("合作协议 PDF 不在时，不能把已完成的证明材料留到校验之后再补");
    }

    [Fact]
    public void Completed_proof_runs_again_when_agreement_was_not_part_of_the_saved_checkpoint()
    {
        var previousAccount = new TikTokAccountProfile
        {
            Id = "acct-proof-before-agreement",
            Name = "proof-before-agreement",
            TiktokCopyrightMaterialTypes =
            [
                TikTokPublishConstants.AiGenerationScreenshotsMaterialType,
                TikTokPublishConstants.EditingProjectFilesMaterialType,
            ],
        };
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof-before-agreement",
            Name = "proof-before-agreement",
            TiktokCopyrightMaterialTypes = [TikTokPublishConstants.ProductionAgreementMaterialType],
        };
        var item = CreateReadyToUploadItem(1, account);
        SaveCurrentProofCheckpoint(
            item,
            previousAccount,
            [QueueStepRegistry.GenerateProofMaterial, QueueStepRegistry.UploadSeries]);
        var proofPath = TikTokProofMaterialService.GetPdfPath(
            ProjectWorkspaceService.EnsureWorkflowProjectDir(item.ProjectDir));
        if (File.Exists(proofPath)) File.Delete(proofPath);
        var options = new QueueRunOptions
        {
            EnabledSteps =
            [
                QueueStepRegistry.GenerateProofMaterial,
                QueueStepRegistry.MaterialValidate,
                QueueStepRegistry.UploadSeries,
            ],
        };

        QueueWorkerRunner.ShouldRunStep(
                item,
                QueueStepRegistry.GenerateProofMaterial,
                options,
                account)
            .Should().BeTrue("后来勾上合作协议时，旧断点不能再挡住证明材料步骤");
    }

    [Fact]
    public void Completed_proof_runs_again_when_newly_selected_source_files_are_missing()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof-source-files-added",
            Name = "proof-source-files-added",
            TiktokCopyrightMaterialTypes =
            [
                TikTokPublishConstants.ProductionAgreementMaterialType,
                TikTokPublishConstants.SourceFileInformationMaterialType,
            ],
        };
        var item = CreateReadyToUploadItem(1, account);
        var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(item.ProjectDir);
        File.WriteAllBytes(
            TikTokProofMaterialService.GetPdfPath(workflow),
            "%PDF-1.7\nexisting-agreement"u8.ToArray());
        SaveCurrentProofCheckpoint(
            item,
            account,
            [QueueStepRegistry.GenerateProofMaterial, QueueStepRegistry.UploadSeries]);
        var options = new QueueRunOptions
        {
            EnabledSteps =
            [
                QueueStepRegistry.GenerateProofMaterial,
                QueueStepRegistry.UploadSeries,
            ],
        };

        QueueWorkerRunner.ShouldRunStep(
                item,
                QueueStepRegistry.GenerateProofMaterial,
                options,
                account)
            .Should().BeTrue("新增勾选的原始文件材料缺失时要重新生成证明材料");
    }

    [Fact]
    public async Task RunAsync_does_not_require_agreement_pdf_for_auxiliary_material_only_account()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-auxiliary-proof-only",
            Name = "auxiliary-proof-only",
            TiktokCopyrightMaterialTypes =
            [
                "ai_generation_screenshots",
                "editing_project_files",
            ],
        };
        var store = CreateAccountStore(account);
        var item = CreateReadyToUploadItem(1, account);
        var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(item.ProjectDir);
        var proofPath = TikTokProofMaterialService.GetPdfPath(workflow);
        if (File.Exists(proofPath)) File.Delete(proofPath);
        var host = new ImmediatePublishHost();
        var ensureCalls = 0;
        QueueProofMaterialPrerequisite ensure = (_, _, _, _) =>
        {
            ensureCalls++;
            return Task.FromResult(string.Empty);
        };
        var progress = new List<string>();

        var summary = await new QueueWorkerRunner(ensure).RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-auxiliary-proof-only-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: update => progress.Add(update.Message),
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1, string.Join(Environment.NewLine, progress));
        summary.FailedCount.Should().Be(0);
        ensureCalls.Should().Be(0, "未启用生成证明材料时上传步骤不得隐式生成辅助材料");
        File.Exists(proofPath).Should().BeFalse("未选择合作协议时不应强制生成证明材料.pdf");
        host.BrowserReadyCalls.Should().Be(1);
        progress.Should().NotContain(message =>
            message.Contains("本机文件缺失或无效，已自动转为重新生成", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_force_rerun_does_not_regenerate_unchecked_proof()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof-force-rerun",
            Name = "proof-force-rerun",
            TiktokCopyrightMaterialTypes = ["production_agreement"],
        };
        var store = CreateAccountStore(account);
        var item = CreateReadyToUploadItem(1, account);
        var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(item.ProjectDir);
        var proofPath = TikTokProofMaterialService.GetPdfPath(workflow);
        File.WriteAllBytes(proofPath, "%PDF-1.7\nold-proof"u8.ToArray());
        var host = new ImmediatePublishHost();
        var ensureCalls = 0;
        QueueProofMaterialPrerequisite ensure = (_, _, _, _) =>
        {
            ensureCalls++;
            File.WriteAllBytes(proofPath, "%PDF-1.7\nregenerated-proof"u8.ToArray());
            return Task.FromResult(proofPath);
        };

        var summary = await new QueueWorkerRunner(ensure).RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-force-proof-test"),
            [item],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ForceRerunCompletedSteps = true,
            },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1);
        summary.FailedCount.Should().Be(0);
        ensureCalls.Should().Be(0);
        item.StepStates[QueueStepRegistry.GenerateProofMaterial].Should().Be(QueueStepStatus.Completed);
        item.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
        host.BrowserReadyCalls.Should().Be(1);
    }

    [Fact]
    public async Task RunAsync_upload_only_ignores_unchecked_proof_generator_failure()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-proof-failure",
            Name = "proof-failure",
            TiktokCopyrightMaterialTypes = ["production_agreement"],
        };
        var store = CreateAccountStore(account);
        var item = CreateReadyToUploadItem(1, account);
        item.StepStates[QueueStepRegistry.GenerateProofMaterial] = QueueStepStatus.Pending;
        var host = new ImmediatePublishHost();
        QueueProofMaterialPrerequisite ensure = (_, _, _, _) =>
            Task.FromException<string>(new InvalidOperationException("PDF renderer unavailable"));

        var summary = await new QueueWorkerRunner(ensure).RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-proof-failure-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1);
        summary.FailedCount.Should().Be(0);
        host.BrowserReadyCalls.Should().Be(1);
        host.PublishedProjectDirs.Should().ContainSingle();
        item.StepStates[QueueStepRegistry.GenerateProofMaterial].Should().Be(QueueStepStatus.Pending);
        item.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
    }

    [Fact]
    public async Task RunAsync_repairs_stale_account_id_by_profile_name_instead_of_active_account()
    {
        var activeAccount = new TikTokAccountProfile
        {
            Id = "acct-active",
            Name = "账号1",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var targetAccount = new TikTokAccountProfile
        {
            Id = "acct-current-3",
            Name = "账号3",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore([activeAccount, targetAccount], activeAccount.Id);
        var item = CreateReadyToUploadItem(1, targetAccount);
        item.AccountProfileId = "acct-deleted-3";
        item.AccountProfileName = targetAccount.Name;
        var host = new ImmediatePublishHost();

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-stale-account-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1);
        summary.FailedCount.Should().Be(0);
        host.PublishedAccountIds.Should().Equal(targetAccount.Id);
        item.AccountProfileId.Should().Be(targetAccount.Id);
        item.AccountProfileName.Should().Be(targetAccount.DisplayName);
    }

    [Fact]
    public async Task RunAsync_repairs_reused_default_id_by_saved_profile_name_after_account_reset()
    {
        var resetDefaultAccount = new TikTokAccountProfile
        {
            Id = "default",
            Name = "重置后默认账号",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var configuredAccount = new TikTokAccountProfile
        {
            Id = "acct-new-company",
            Name = "武汉斑铬科技有限公司",
            TiktokCopyrightMaterialTypes = ["production_agreement"],
            TiktokProofCopyrightCompanyName = "武汉斑铬科技有限公司",
            TiktokProofDeclarantCompanyName = "湖北斑派科技有限公司",
            TiktokProofSealPath = @"C:\proof\seal.png",
        };
        var store = CreateAccountStore(
            [resetDefaultAccount, configuredAccount],
            resetDefaultAccount.Id);
        var item = CreateReadyToUploadItem(1, configuredAccount);
        item.StepStates[QueueStepRegistry.GenerateProofMaterial] = QueueStepStatus.Pending;
        item.AccountProfileId = "default";
        item.AccountProfileName = configuredAccount.DisplayName;
        var host = new ImmediatePublishHost();
        TikTokAccountProfile? proofAccount = null;
        QueueProofMaterialPrerequisite ensure = (project, account, _, _) =>
        {
            proofAccount = account;
            var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(project.ProjectDir);
            var proofPath = TikTokProofMaterialService.GetPdfPath(workflow);
            File.WriteAllBytes(proofPath, "%PDF-1.7\nproof"u8.ToArray());
            return Task.FromResult(proofPath);
        };

        var summary = await new QueueWorkerRunner(ensure).RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-reset-default-account-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1);
        summary.FailedCount.Should().Be(0);
        proofAccount.Should().BeNull("未启用生成证明材料步骤时不得隐式调用证明材料生成器");
        host.PublishedAccountIds.Should().Equal(configuredAccount.Id);
        item.AccountProfileId.Should().Be(configuredAccount.Id);
        item.AccountProfileName.Should().Be(configuredAccount.DisplayName);
    }

    [Fact]
    public async Task RunAsync_keeps_stable_account_id_when_saved_name_points_to_another_account()
    {
        var idAccount = new TikTokAccountProfile
        {
            Id = "acct-stable",
            Name = "已改名账号",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var nameAccount = new TikTokAccountProfile
        {
            Id = "acct-other",
            Name = "旧账号名",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore([idAccount, nameAccount], idAccount.Id);
        var item = CreateReadyToUploadItem(1, idAccount);
        item.AccountProfileName = nameAccount.DisplayName;
        var host = new ImmediatePublishHost();

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-stable-account-id-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(1);
        host.PublishedAccountIds.Should().Equal(idAccount.Id);
        item.AccountProfileId.Should().Be(idAccount.Id);
        item.AccountProfileName.Should().Be(idAccount.DisplayName);
    }

    [Fact]
    public async Task RunAsync_fails_stale_account_binding_instead_of_falling_back_to_active_account()
    {
        var activeAccount = new TikTokAccountProfile
        {
            Id = "acct-active",
            Name = "账号1",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(activeAccount);
        var item = CreateReadyToUploadItem(1, activeAccount);
        item.AccountProfileId = "acct-deleted-3";
        item.AccountProfileName = "账号3";
        var host = new ImmediatePublishHost();

        var summary = await new QueueWorkerRunner().RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-missing-account-test"),
            [item],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None);

        summary.SuccessCount.Should().Be(0);
        summary.FailedCount.Should().Be(1);
        host.PublishedProjectDirs.Should().BeEmpty();
        item.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Failed);
        item.LastError.Should().Contain("避免误用当前账号");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("简介.txt", true)]
    [InlineData("海报原图.png", true)]
    [InlineData("2.mp4", true)]
    public void Completed_download_runs_again_only_when_required_artifacts_are_missing(string missingFile, bool shouldRun)
    {
        var project = Directory.CreateTempSubdirectory("tiktok-download-artifacts-");
        try
        {
            File.WriteAllText(Path.Combine(project.FullName, "shortdrama-project.json"), """{"title":"Family Inheritance","episodeCount":2}""");
            WriteDownloadSourceMaterials(project.FullName);
            File.WriteAllBytes(Path.Combine(project.FullName, "1.mp4"), [1]);
            File.WriteAllBytes(Path.Combine(project.FullName, "2.mp4"), [1]);
            if (missingFile.Length > 0)
                File.Delete(Path.Combine(project.FullName, missingFile));

            var item = new QueueProjectItem { ProjectDir = project.FullName, OriginalTitle = "Family Inheritance", EpisodeCount = 2 };
            item.StepStates[QueueStepRegistry.Download] = QueueStepStatus.Completed;
            var options = new QueueRunOptions { EnabledSteps = [QueueStepRegistry.Download] };

            QueueWorkerRunner.ShouldRunStep(item, QueueStepRegistry.Download, options).Should().Be(shouldRun);
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(QueueStepRegistry.UploadSeries)]
    [InlineData(QueueStepKeys.DeleteSourceVideos)]
    public void Completed_download_keeps_historical_status_after_upload_or_source_cleanup(string completedStep)
    {
        var project = Directory.CreateTempSubdirectory("tiktok-historical-download-");
        try
        {
            var item = new QueueProjectItem { ProjectDir = project.FullName, EpisodeCount = 2 };
            item.StepStates[QueueStepRegistry.Download] = QueueStepStatus.Completed;
            item.StepStates[completedStep] = QueueStepStatus.Completed;
            var options = new QueueRunOptions { EnabledSteps = [QueueStepRegistry.Download] };

            QueueWorkerRunner.ShouldRunStep(item, QueueStepRegistry.Download, options).Should().BeFalse();
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_fails_before_browser_when_source_episode_count_is_incomplete()
    {
        var workspace = Path.Combine(Path.GetTempPath(), $"tiktok-queue-runner-episode-check-{Guid.NewGuid():N}");
        var projectDir = Path.Combine(workspace, "source");
        Directory.CreateDirectory(projectDir);

        try
        {
            for (var episode = 1; episode <= 99; episode++)
                File.WriteAllBytes(Path.Combine(projectDir, $"show-第{episode}集.mp4"), [1]);

            var account = new TikTokAccountProfile
            {
                Id = "acct-test",
                Name = "test",
                TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
            };
            var store = CreateAccountStore(account);
            var item = CreateReadyToUploadItem(1, account);
            item.ProjectDir = projectDir;
            item.EpisodeCount = 100;
            var host = new ImmediatePublishHost();
            var progressMessages = new List<string>();

            var summary = await new QueueWorkerRunner().RunAsync(
                workspace,
                [item],
                new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
                host,
                store,
                FinalAction.None,
                onProgress: progress => progressMessages.Add(progress.Message),
                onPersist: null,
                CancellationToken.None);

            summary.SuccessCount.Should().Be(0);
            summary.FailedCount.Should().Be(1);
            host.BrowserReadyCalls.Should().Be(0);
            host.PublishedProjectDirs.Should().BeEmpty();
            item.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Failed);
            string.Join(Environment.NewLine, progressMessages).Should().Contain("第 100 集");
        }
        finally
        {
            try
            {
                if (Directory.Exists(workspace))
                    Directory.Delete(workspace, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task RunAsync_appends_existing_completed_project_while_queue_is_running()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-test",
            Name = "test",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var runningItem = CreateReadyToUploadItem(1, account);
        var completedItem = CreateCompletedItem(2, account);
        var appendItem = CreateReadyToUploadItem(2, account);
        appendItem.ProjectDir = completedItem.ProjectDir;
        appendItem.DisplayName = completedItem.DisplayName;
        appendItem.OriginalTitle = completedItem.OriginalTitle;
        appendItem.NewTitle = completedItem.NewTitle;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var host = new BlockingPublishHost();
        var runner = new QueueWorkerRunner();
        var runTask = runner.RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-append-existing-test"),
            [runningItem, completedItem],
            new QueueRunOptions { EnabledSteps = [QueueStepRegistry.UploadSeries] },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            cts.Token,
            projectDirFilter: [runningItem.ProjectDir]);

        await host.WaitForPublishCountAsync(1).WaitAsync(cts.Token);
        runner.AddItems([appendItem]).Should().Be(1);

        host.ReleaseNext();
        await host.WaitForPublishCountAsync(2).WaitAsync(cts.Token);
        host.ReleaseNext();

        var summary = await runTask.WaitAsync(cts.Token);

        summary.FailedCount.Should().Be(0);
        host.PublishedProjectDirs.Should().Equal(runningItem.ProjectDir, completedItem.ProjectDir);
        completedItem.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Completed);
    }

    [Fact]
    public async Task ShowItems_puts_a_later_drama_on_the_list_without_starting_it()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-test",
            Name = "test",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var runningItem = CreateReadyToUploadItem(1, account);
        var waitingItem = CreateReadyToUploadItem(2, account);
        List<QueueProjectItem>? persisted = null;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var host = new BlockingPublishHost();
        var runner = new QueueWorkerRunner();
        var runTask = runner.RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-show-items-test"),
            [runningItem],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
            },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: items => persisted = items.ToList(),
            cts.Token);

        await host.WaitForPublishCountAsync(1).WaitAsync(cts.Token);
        runner.ShowItems([waitingItem]).Should().Be(1);
        var shownAt = DateTime.UtcNow;
        while (persisted?.Count != 2)
        {
            if (DateTime.UtcNow - shownAt > TimeSpan.FromSeconds(5))
                break;
            await Task.Delay(50, cts.Token);
        }
        persisted.Should().NotBeNull();
        persisted!.Count.Should().Be(2);
        persisted!.Should().Contain(item => item.ProjectDir == waitingItem.ProjectDir && item.Enabled);
        host.PublishedProjectDirs.Should().Equal(runningItem.ProjectDir);

        host.ReleaseNext();
        var summary = await runTask.WaitAsync(cts.Token);
        summary.SuccessCount.Should().Be(1);
        host.PublishedProjectDirs.Should().Equal(runningItem.ProjectDir);
    }

    [Fact]
    public async Task RunAsync_preserves_fifo_when_multiple_batches_are_appended_to_the_queue_tail()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-test",
            Name = "test",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var original = CreateReadyToUploadItem(1, account);
        var firstBatch = new[]
        {
            CreateReadyToUploadItem(2, account),
            CreateReadyToUploadItem(3, account),
        };
        var secondBatch = new[]
        {
            CreateReadyToUploadItem(4, account),
            CreateReadyToUploadItem(5, account),
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var host = new BlockingPublishHost();
        var runner = CreateRunnerWithSerialUploads();
        var runTask = runner.RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-append-batches-test"),
            [original],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
            },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            cts.Token);

        await host.WaitForPublishCountAsync(1).WaitAsync(cts.Token);
        runner.AddItems(firstBatch).Should().Be(2);
        runner.AddItems(secondBatch).Should().Be(2);

        for (var expectedCount = 2; expectedCount <= 5; expectedCount++)
        {
            host.ReleaseNext();
            await host.WaitForPublishCountAsync(expectedCount).WaitAsync(cts.Token);
        }
        host.ReleaseNext();

        var summary = await runTask.WaitAsync(cts.Token);

        summary.TotalCount.Should().Be(5);
        summary.SuccessCount.Should().Be(5);
        summary.FailedCount.Should().Be(0);
        host.PublishedProjectDirs.Should().Equal(
            original.ProjectDir,
            firstBatch[0].ProjectDir,
            firstBatch[1].ProjectDir,
            secondBatch[0].ProjectDir,
            secondBatch[1].ProjectDir);
    }

    [Fact]
    public void FailedRetryProjectDirsBefore_puts_same_account_failures_ahead_of_the_new_drama()
    {
        var failedEarlier = new QueueProjectItem
        {
            ProjectDir = @"E:\tiktok\failed-early",
            AccountProfileId = "acct",
            QueuedAt = "2026-11-03T09:00:00",
            StatusText = QueueStepStatus.Failed,
        };
        failedEarlier.StepStates[QueueStepKeys.Download] = QueueStepStatus.Failed;
        var failedLater = new QueueProjectItem
        {
            ProjectDir = @"E:\tiktok\failed-late",
            AccountProfileId = "acct",
            QueuedAt = "2026-11-03T10:00:00",
            StatusText = QueueStepStatus.Failed,
        };
        failedLater.StepStates[QueueStepKeys.Download] = QueueStepStatus.Failed;
        var otherAccount = new QueueProjectItem
        {
            ProjectDir = @"E:\tiktok\other",
            AccountProfileId = "other",
            QueuedAt = "2026-11-03T08:00:00",
            StatusText = QueueStepStatus.Failed,
        };
        otherAccount.StepStates[QueueStepKeys.Download] = QueueStepStatus.Failed;
        var uploaded = new QueueProjectItem
        {
            ProjectDir = @"E:\tiktok\uploaded",
            AccountProfileId = "acct",
            QueuedAt = "2026-11-03T07:00:00",
            StatusText = QueueStepStatus.Failed,
        };
        uploaded.StepStates[QueueStepKeys.Download] = QueueStepStatus.Failed;
        uploaded.StepStates[QueueStepKeys.UploadSeries] = QueueStepStatus.Completed;
        var pending = new QueueProjectItem
        {
            ProjectDir = @"E:\tiktok\pending",
            AccountProfileId = "acct",
            QueuedAt = "2026-11-03T06:00:00",
            StatusText = QueueStepStatus.Pending,
        };

        var dirs = QueueWorkerRunner.FailedRetryProjectDirsBefore(
            [failedLater, pending, otherAccount, uploaded, failedEarlier],
            "acct",
            [@"E:\tiktok\new-drama"]);

        dirs.Should().Equal(@"E:\tiktok\failed-early", @"E:\tiktok\failed-late");
    }

    [Fact]
    public void DisableEnabledProjectsExcept_clears_manual_selection_and_keeps_the_dispatch()
    {
        var manual = new QueueProjectItem { ProjectDir = @"E:\tiktok\manual", Enabled = true };
        var another = new QueueProjectItem { ProjectDir = @"E:\tiktok\another", Enabled = true };
        var dispatched = new QueueProjectItem { ProjectDir = @"E:\tiktok\dispatched", Enabled = true };
        var alreadyOff = new QueueProjectItem { ProjectDir = @"E:\tiktok\off", Enabled = false };

        var cleared = QueueWorkerRunner.DisableEnabledProjectsExcept(
            [manual, another, dispatched, alreadyOff],
            [dispatched.ProjectDir]);

        cleared.Should().Be(2);
        manual.Enabled.Should().BeFalse();
        another.Enabled.Should().BeFalse();
        dispatched.Enabled.Should().BeTrue();
        alreadyOff.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Queues_share_the_global_limit_and_ignore_old_workspace_concurrency()
    {
        using var settings = ClientSettingsStore.UseSettingsForTests(() => new ClientSettings
        {
            DramaSourceChain = "dramabox",
            TiktokGlobalProjectConcurrency = 4,
            DramaDownloadMaxParallelProjects = 4,
        });
        var root = Directory.CreateTempSubdirectory("queue-global-concurrency-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allSlotsUsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var firstCount = 0;
        var exceeded = false;
        Task<QueueWorkerSummary>? firstRun = null;
        Task<QueueWorkerSummary>? secondRun = null;
        try
        {
            var first = CreateCommandAccount(root.CreateSubdirectory("first").FullName);
            var second = CreateCommandAccount(root.CreateSubdirectory("second").FullName);
            first.Id = "global-first";
            second.Id = "global-second";
            var store = CreateAccountStore([first, second], first.Id);
            var projects = new QueueProjectSlotCoordinator();
            var downloader = new AsyncCallbackDownloader(async (request, ct) =>
            {
                if (request.ProjectDir.StartsWith(first.ResolveWorkspacePath(), StringComparison.OrdinalIgnoreCase) &&
                    Interlocked.Increment(ref firstCount) == 2)
                    firstStarted.TrySetResult();
                var count = Interlocked.Increment(ref active);
                if (count == 4) allSlotsUsed.TrySetResult();
                if (count > 4) Volatile.Write(ref exceeded, true);
                try
                {
                    await release.Task.WaitAsync(ct);
                    File.WriteAllBytes(Path.Combine(request.OutputDir, "episode-2.mp4"), TinyMp4Bytes.Value);
                    return new DramaDownloadResult(true, request.OutputDir, 2);
                }
                finally { Interlocked.Decrement(ref active); }
            });

            Task<QueueWorkerSummary> Run(TikTokAccountProfile account, int count, int legacyLimit)
            {
                var workspace = account.ResolveWorkspacePath();
                var items = Enumerable.Range(1, count).Select(index =>
                {
                    var item = CreateReadyToUploadItem(index, account, workspace);
                    item.EpisodeCount = 2;
                    item.StepStates[QueueStepKeys.Download] = QueueStepStatus.Pending;
                    item.StepStates[QueueStepKeys.VideoDedup] = QueueStepStatus.Pending;
                    WriteDownloadSourceMaterials(item.ProjectDir);
                    File.WriteAllText(Path.Combine(item.ProjectDir, "shortdrama-project.json"),
                        """{"bookId":"dramabox:book","episodeCount":2}""");
                    return item;
                }).ToArray();
                return new QueueWorkerRunner((_, _, _, _) => Task.FromResult(""),
                    sharedProjectSlots: projects, dramaDownloader: downloader)
                    .RunAsync(workspace, items,
                        new QueueRunOptions { EnabledSteps = [QueueStepKeys.Download], ProjectConcurrency = legacyLimit },
                        new ImmediatePublishHost(), store, FinalAction.None, null, null, timeout.Token);
            }

            firstRun = Run(first, 2, 1);
            await firstStarted.Task.WaitAsync(timeout.Token);
            secondRun = Run(second, 3, 8);
            await allSlotsUsed.Task.WaitAsync(timeout.Token);
            projects.ActiveCount.Should().Be(4);
            projects.ActiveFor(first.Id).Should().Be(2);

            release.TrySetResult();
            (await firstRun.WaitAsync(timeout.Token)).SuccessCount.Should().Be(2);
            (await secondRun.WaitAsync(timeout.Token)).SuccessCount.Should().Be(3);
            Volatile.Read(ref exceeded).Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
            if (firstRun is not null)
                await ((Task)firstRun).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (secondRun is not null)
                await ((Task)secondRun).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Ready_upload_passes_preparation_in_an_earlier_account_when_the_project_slot_is_released()
    {
        using var settings = ClientSettingsStore.UseSettingsForTests(() => new ClientSettings
        {
            PublishMinimumEpisodeCount = 1,
            ServerDispatchMode = QueueProjectSlotCoordinator.ServerFillFirstMode,
            TiktokGlobalProjectConcurrency = 1,
            TiktokUploadConcurrency = 1,
        });
        var root = Directory.CreateTempSubdirectory("queue-upload-priority-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var first = CreateCommandAccount(root.CreateSubdirectory("first").FullName);
        var second = CreateCommandAccount(root.CreateSubdirectory("second").FullName);
        first.Id = "preparation-account";
        second.Id = "ready-upload-account";
        var store = CreateAccountStore([first, second], first.Id);
        var projects = new QueueProjectSlotCoordinator();
        projects.Configure(1, QueueProjectSlotCoordinator.AccountOrderMode);
        var uploads = new UploadSlotCoordinator();
        uploads.Configure(1);
        var preparing = CreateReadyToUploadItem(1, first, first.ResolveWorkspacePath());
        preparing.StepStates[QueueStepKeys.MaterialValidate] = QueueStepStatus.Pending;
        var ready = CreateReadyToUploadItem(2, second, second.ResolveWorkspacePath());
        var host = new BlockingPublishHost();
        var preparationWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        projects.TryAcquire("already-running", 0).Should().BeTrue();

        var prepareRun = new QueueWorkerRunner(uploads, projects).RunAsync(
            first.ResolveWorkspacePath(), [preparing],
            new() { EnabledSteps = [QueueStepKeys.MaterialValidate] }, host, store, FinalAction.None,
            progress =>
            {
                if (progress.Item == preparing && progress.Message.Contains("等待全局剧集名额", StringComparison.Ordinal))
                    preparationWaiting.TrySetResult();
                if (progress.Item == preparing && progress.Item.StepStates[QueueStepKeys.MaterialValidate] == QueueStepStatus.Running)
                    preparationStarted.TrySetResult();
            }, null, timeout.Token);
        Task<QueueWorkerSummary>? uploadRun = null;
        try
        {
            await preparationWaiting.Task.WaitAsync(timeout.Token);
            uploadRun = new QueueWorkerRunner(uploads, projects).RunAsync(
                second.ResolveWorkspacePath(), [ready],
                new() { EnabledSteps = [QueueStepKeys.VideoDedup, QueueStepKeys.UploadSeries] },
                host, store, FinalAction.None,
                progress =>
                {
                    if (progress.Item?.UploadSeriesStatus == QueueStepStatus.WaitingUploadProjectSlot)
                        uploadWaiting.TrySetResult();
                }, null, timeout.Token);
            await uploadWaiting.Task.WaitAsync(timeout.Token);
            projects.ActiveFor("already-running").Should().Be(1);
            preparationStarted.Task.IsCompleted.Should().BeFalse();
            projects.Release("already-running");

            await host.WaitForPublishCountAsync(1).WaitAsync(timeout.Token);
            host.PublishedProjectDirs.Should().Equal(ready.ProjectDir);
            preparationStarted.Task.IsCompleted.Should().BeFalse();
            host.ReleaseNext();
            (await uploadRun.WaitAsync(timeout.Token)).SuccessCount.Should().Be(1);
        }
        finally
        {
            timeout.Cancel();
            projects.Release("already-running");
            await prepareRun;
            if (uploadRun is not null)
                await uploadRun;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LicenseRejectionStopsTheQueueWithoutOpeningManualIntervention()
    {
        var root = Directory.CreateTempSubdirectory("queue-rejected-license-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var account = CreateCommandAccount(root.FullName);
            var item = CreateReadyToUploadItem(1, account, root.FullName);
            var host = new ImmediatePublishHost(_ => throw new PublisherShared.Licensing.LicenseRejectedException("设备授权已撤销"));
            var runner = new QueueWorkerRunner();
            var summary = await runner.RunAsync(root.FullName, [item], new() { EnabledSteps = [QueueStepKeys.UploadSeries] }, host,
                CreateAccountStore(account), FinalAction.Publish, null, null, timeout.Token);
            summary.Stopped.Should().BeTrue();
            runner.ManualIntervention.HasPending.Should().BeFalse();
            item.UploadSeriesStatus.Should().Be(QueueStepStatus.Stopped);
            item.UploadConfirmationPending.Should().BeTrue();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Unconfirmed_upload_remains_pending_and_the_next_attempt_requests_platform_verification()
    {
        var root = Directory.CreateTempSubdirectory("queue-verify-upload-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var account = CreateCommandAccount(root.FullName);
            var item = CreateReadyToUploadItem(1, account, root.FullName);
            var options = new QueueRunOptions { EnabledSteps = [QueueStepKeys.UploadSeries] };
            var host = new ImmediatePublishHost(attempt =>
            {
                attempt.VerifyPreviousUpload.Should().BeFalse();
                return PublishResult.AwaitingUploadConfirmation("提交后连接中断");
            });
            await new QueueWorkerRunner().RunAsync(root.FullName, [item], options, host,
                CreateAccountStore(account), FinalAction.Publish, null, null, timeout.Token);
            item.UploadConfirmationPending.Should().BeTrue();
            item.UploadSeriesStatus.Should().Be(QueueStepStatus.UploadConfirmationRequired);

            var retry = new ImmediatePublishHost(attempt =>
            {
                attempt.VerifyPreviousUpload.Should().BeTrue();
                return PublishResult.Success("平台确认已提交");
            });
            await new QueueWorkerRunner().RunAsync(root.FullName, [item], options, retry,
                CreateAccountStore(account), FinalAction.Publish, null, null, timeout.Token);
            item.UploadConfirmationPending.Should().BeFalse();
            item.UploadSeriesStatus.Should().Be(QueueStepStatus.Completed);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Checked_queue_can_resume_a_draft_at_the_creation_limit()
    {
        var root = Directory.CreateTempSubdirectory("queue-draft-quota-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var account = CreateCommandAccount(root.FullName);
            var item = CreateReadyToUploadItem(1, account, root.FullName);
            var store = CreateAccountStore(account);
            var options = new QueueRunOptions
            {
                EnabledSteps = [QueueStepKeys.UploadSeries],
                ReviewPlatformBeforeUpload = true,
            };
            var quotaChecks = 0;
            QueueWorkerRunner CreateRunner() => new()
            {
                IsUploadQuotaFull = _ => { quotaChecks++; return true; },
            };

            var initial = new ImmediatePublishHost(attempt =>
            {
                attempt.IsSeriesCreationQuotaFull.Should().NotBeNull();
                return PublishResult.PlatformDailyLimit("TikTok 单日创建剧集上限：提交受限", uploadConfirmationPending: true);
            });
            var stopped = await CreateRunner().RunAsync(root.FullName, [item], options, initial,
                store, FinalAction.Publish, null, null, timeout.Token);
            stopped.Stopped.Should().BeTrue();
            item.UploadConfirmationPending.Should().BeTrue();
            item.UploadSeriesStatus.Should().Be(QueueStepStatus.UploadDailyLimit);
            quotaChecks.Should().Be(0);

            var resume = new ImmediatePublishHost(attempt =>
            {
                attempt.VerifyPreviousUpload.Should().BeTrue();
                return PublishResult.ConfirmedAlreadySubmitted();
            });
            var completed = await CreateRunner().RunAsync(root.FullName, [item], options, resume,
                store, FinalAction.Publish, null, null, timeout.Token);
            completed.Stopped.Should().BeFalse();
            item.UploadSeriesStatus.Should().Be(QueueStepStatus.Completed);
            item.UploadConfirmationPending.Should().BeFalse();
            item.UploadCompletedAt.Should().BeNullOrEmpty();
            quotaChecks.Should().Be(0);

            var newItem = CreateReadyToUploadItem(2, account, root.FullName);
            var create = new ImmediatePublishHost(attempt =>
                attempt.IsSeriesCreationQuotaFull!() ? PublishResult.BlockedByCreationQuota() : PublishResult.Success());
            var deferred = await CreateRunner().RunAsync(root.FullName, [newItem], options, create,
                store, FinalAction.Publish, null, null, timeout.Token);
            deferred.Stopped.Should().BeFalse();
            newItem.UploadSeriesStatus.Should().Be(QueueStepStatus.UploadDailyLimit);
            newItem.UploadConfirmationPending.Should().BeFalse();
            quotaChecks.Should().Be(1);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_waiting_status_is_only_persisted_when_a_slot_is_unavailable(bool slotOccupied)
    {
        var directory = Directory.CreateTempSubdirectory();
        var slots = new UploadSlotCoordinator();
        slots.Configure(1);
        var account = CreateCommandAccount(directory.FullName);
        var item = CreateReadyToUploadItem(1, account, directory.FullName);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checking = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var persisted = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var held = slotOccupied;
        if (held)
            slots.TryAcquire(account.Id).Should().BeTrue();

        var run = new QueueWorkerRunner(sharedUploadSlots: slots).RunAsync(
            directory.FullName, [item], new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
            },
            new ImmediatePublishHost(), CreateAccountStore(account), FinalAction.None,
            onProgress: progress =>
            {
                if (progress.Item != item)
                    return;
                if (progress.Item.UploadSeriesStatus == QueueStepStatus.WaitingUploadSlot)
                    queued.TrySetResult();
                if (progress.Message.Contains("开始上传前检查", StringComparison.Ordinal))
                    checking.TrySetResult(progress.Item.UploadSeriesStatus);
            },
            onPersist: snapshot =>
            {
                foreach (var project in snapshot)
                    persisted.Enqueue(project.UploadSeriesStatus);
            },
            timeout.Token);

        try
        {
            if (held)
            {
                await queued.Task.WaitAsync(timeout.Token);
                checking.Task.IsCompleted.Should().BeFalse();
                slots.Release(account.Id);
                held = false;
            }

            (await checking.Task.WaitAsync(timeout.Token)).Should().Be(QueueStepStatus.Running);
            var result = await run.WaitAsync(timeout.Token);
            result.SuccessCount.Should().Be(1);
            persisted.Contains(QueueStepStatus.WaitingUploadSlot).Should().Be(slotOccupied);
            persisted.Should().ContainInOrder(QueueStepStatus.Running, QueueStepStatus.Completed);
        }
        finally
        {
            if (held)
                slots.Release(account.Id);
            timeout.Cancel();
            await run;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_skips_unchecked_pending_projects_and_runs_the_appended_dispatch()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-uncheck",
            Name = "uncheck",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var running = CreateReadyToUploadItem(1, account);
        var waiting = CreateReadyToUploadItem(2, account);
        var dispatched = CreateReadyToUploadItem(3, account);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var host = new BlockingPublishHost();
        var runner = CreateRunnerWithSerialUploads();
        var runTask = runner.RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-uncheck-before-dispatch-test"),
            new List<QueueProjectItem> { running, waiting },
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
            },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            cts.Token);

        await host.WaitForPublishCountAsync(1).WaitAsync(cts.Token);
        runner.UncheckExcept([dispatched.ProjectDir]).Should().Be(2);
        running.Enabled.Should().BeFalse();
        waiting.Enabled.Should().BeFalse();
        runner.AddItems([dispatched]).Should().Be(1);

        host.ReleaseNext();
        await host.WaitForPublishCountAsync(2).WaitAsync(cts.Token);
        host.ReleaseNext();

        var summary = await runTask.WaitAsync(cts.Token);
        summary.FailedCount.Should().Be(0);
        host.PublishedProjectDirs.Should().HaveCount(2);
        host.PublishedProjectDirs.Should().Contain(dispatched.ProjectDir);
        var skipped = host.PublishedProjectDirs.Contains(running.ProjectDir) ? waiting : running;
        host.PublishedProjectDirs.Should().Contain(skipped == waiting ? running.ProjectDir : waiting.ProjectDir);
        skipped.StepStates[QueueStepRegistry.UploadSeries].Should().NotBe(QueueStepStatus.Completed);
    }

    [Fact]
    public async Task AddItems_returns_zero_after_the_runner_has_closed_its_queue_tail()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-test",
            Name = "test",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var original = CreateReadyToUploadItem(1, account);
        var lateItem = CreateReadyToUploadItem(2, account);
        var host = new ImmediatePublishHost();
        var runner = new QueueWorkerRunner();

        var summary = await runner.RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-closed-tail-test"),
            [original],
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
            },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: null,
            CancellationToken.None);

        runner.AddItems([lateItem]).Should().Be(0);
        summary.TotalCount.Should().Be(1);
        summary.SuccessCount.Should().Be(1);
        host.PublishedProjectDirs.Should().Equal(original.ProjectDir);
    }

    [Fact]
    public async Task RunAsync_keeps_an_accepted_tail_item_retryable_when_the_queue_is_cancelled()
    {
        var account = new TikTokAccountProfile
        {
            Id = "acct-test",
            Name = "test",
            TiktokCopyrightMaterialTypes = ["work_registration_certificate"],
        };
        var store = CreateAccountStore(account);
        var original = CreateReadyToUploadItem(1, account);
        var appended = CreateReadyToUploadItem(2, account);
        var rejectedAfterStop = CreateReadyToUploadItem(3, account);
        var items = new List<QueueProjectItem> { original };
        IReadOnlyList<QueueProjectItem> lastPersisted = [];

        using var queueCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var host = new BlockingPublishHost();
        var runner = new QueueWorkerRunner();
        var runTask = runner.RunAsync(
            Path.Combine(Path.GetTempPath(), "tiktok-queue-runner-cancel-appended-tail-test"),
            items,
            new QueueRunOptions
            {
                EnabledSteps = [QueueStepRegistry.UploadSeries],
                ProjectConcurrency = 1,
            },
            host,
            store,
            FinalAction.None,
            onProgress: null,
            onPersist: snapshot => lastPersisted = snapshot
                .Select(item => QueueProjectItem.FromPayload(item.ToPayload()))
                .ToList(),
            queueCts.Token);

        await host.WaitForPublishCountAsync(1).WaitAsync(timeoutCts.Token);
        runner.AddItems([appended]).Should().Be(1);

        queueCts.Cancel();
        var summary = await runTask.WaitAsync(timeoutCts.Token);

        summary.Stopped.Should().BeTrue();
        runner.AddItems([rejectedAfterStop]).Should().Be(0);

        var retained = items.Should().ContainSingle(item =>
            string.Equals(item.ProjectDir, appended.ProjectDir, StringComparison.OrdinalIgnoreCase)).Subject;
        retained.StatusText.Should().Be(QueueStepStatus.Stopped);
        retained.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Pending);

        var persisted = lastPersisted.Should().ContainSingle(item =>
            string.Equals(item.ProjectDir, appended.ProjectDir, StringComparison.OrdinalIgnoreCase)).Subject;
        persisted.StatusText.Should().Be(QueueStepStatus.Stopped);
        persisted.StepStates[QueueStepRegistry.UploadSeries].Should().Be(QueueStepStatus.Pending);
    }

    private static void SaveCurrentProofCheckpoint(
        QueueProjectItem item,
        TikTokAccountProfile account,
        IReadOnlyList<string> enabledSteps)
    {
        item.ProofMaterialStatementDate = "2026-11-06";
        var settings = ClientSettingsStore.Load();
        var workflow = ProjectWorkspaceService.EnsureWorkflowProjectDir(item.ProjectDir);
        var pdfPath = TikTokProofMaterialService.GetPdfPath(workflow);
        var request = TikTokProofMaterialService.CreateQueueRequest(
            item,
            settings,
            account,
            workflow,
            new DateOnly(2026, 11, 6));
        if (request.GenerateProductionAgreement && !File.Exists(pdfPath))
            File.WriteAllBytes(pdfPath, "%PDF-1.7\nproof"u8.ToArray());
        var selection = TikTokSourceFileInfoPackageSelection.FromEnabledSteps(
            enabledSteps,
            request.IncludeSourceInfoRoleVector,
            request.IncludeSourceInfoRoleSceneScreenshot);
        TikTokProofMaterialService.SaveState(
            ProjectWorkspaceService.LoadContext(item.ProjectDir),
            request,
            TikTokProofMaterialService.ComputeComponentFingerprints(request, selection),
            new TikTokProofMaterialResult(
                request.GenerateProductionAgreement ? pdfPath : string.Empty,
                null,
                "WPS",
                new TikTokProofMaterialReplacementCounts(0, 0, 0, 0, 0)),
            coreCompleted: true,
            sourceFileScreenshotsCompleted: true,
            aiGenerationScreenshotsCompleted: true,
            editingProjectFilesCompleted: true);
    }

    private static QueueProjectItem CreateReadyToUploadItem(int index, TikTokAccountProfile account, string? workspace = null)
    {
        var projectDir = Path.Combine(workspace ?? Path.GetTempPath(), $"tiktok-ready-upload-{Guid.NewGuid():N}-{index}");
        Directory.CreateDirectory(projectDir);
        var videoPath = Path.Combine(projectDir, "episode-1.mp4");
        File.WriteAllBytes(videoPath, TinyMp4Bytes.Value);

        var item = new QueueProjectItem
        {
            ProjectDir = projectDir,
            OriginalTitle = $"original-{index}",
            NewTitle = $"title-{index}",
            EpisodeCount = 1,
            PrimaryVideoPath = videoPath,
            AccountProfileId = account.Id,
            AccountProfileName = account.DisplayName,
            Enabled = true,
            StatusText = QueueStepStatus.Completed,
        };
        item.NormalizeStepStates();
        foreach (var step in QueueStepRegistry.All)
            item.StepStates[step.Key] = step.Key == QueueStepRegistry.UploadSeries
                ? QueueStepStatus.Pending
                : QueueStepStatus.Completed;
        return item;
    }

    private static void WriteDownloadSourceMaterials(string projectDir)
    {
        File.WriteAllText(Path.Combine(projectDir, "简介.txt"), "A family inheritance dispute brings estranged siblings together.");
        File.WriteAllBytes(Path.Combine(projectDir, "海报原图.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
    }

    private static byte[] CreateTinyMp4Bytes()
    {
        var ffmpeg = ResolveFfmpegForTests();
        var binDir = Path.GetDirectoryName(ffmpeg);
        if (!string.IsNullOrWhiteSpace(binDir))
            PrependPath(binDir);

        var dir = Path.Combine(Path.GetTempPath(), $"tiktok-runner-video-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var output = Path.Combine(dir, "tiny.mp4");
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[]
                 {
                     "-y",
                     "-f", "lavfi",
                     "-i", "color=c=black:s=1080x1920:r=1:d=16",
                     "-an",
                     "-c:v", "libx264",
                     "-pix_fmt", "yuv420p",
                     output,
                 })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start ffmpeg for queue runner tests.");
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(output))
            throw new InvalidOperationException($"ffmpeg failed to create test video: {stderr}");

        var minSize = 5L * 1024 * 1024 + 4096;
        var info = new FileInfo(output);
        if (info.Length < minSize)
        {
            using var stream = new FileStream(output, FileMode.Append, FileAccess.Write, FileShare.None);
            stream.SetLength(minSize);
        }

        return File.ReadAllBytes(output);
    }

    private static string ResolveFfmpegForTests()
    {
        var root = FindRepositoryRoot();
        var bundled = Path.Combine(root, "packaging", "dependencies", "tools", "win-x64", "ffmpeg", "ffmpeg.exe");
        return File.Exists(bundled) ? bundled : "ffmpeg";
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "convertTools.sln")) ||
                Directory.Exists(Path.Combine(current.FullName, ".git")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return Directory.GetCurrentDirectory();
    }

    private static void PrependPath(string dir)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var parts = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => string.Equals(Path.GetFullPath(part), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)))
            return;

        Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + path);
    }

    private static QueueProjectItem CreateCompletedItem(int index, TikTokAccountProfile account)
    {
        var item = CreateReadyToUploadItem(index, account);
        item.StatusText = QueueStepStatus.Completed;
        item.UploadCompletedAt = DateTimeOffset.Now.ToString("o");
        foreach (var step in QueueStepRegistry.All)
            item.StepStates[step.Key] = QueueStepStatus.Completed;
        return item;
    }

    private static QueueWorkerRunner CreateRunnerWithSerialUploads()
    {
        var uploadSlots = new UploadSlotCoordinator();
        uploadSlots.Configure(1);
        return new QueueWorkerRunner(sharedUploadSlots: uploadSlots);
    }

    private static AccountStore CreateAccountStore(TikTokAccountProfile account) =>
        CreateAccountStore([account], account.Id);

    private static AccountStore CreateAccountStore(
        IEnumerable<TikTokAccountProfile> profiles,
        string activeAccountId)
    {
        var store = new AccountStore();
        var accountsField = typeof(AccountStore).GetField("_accounts", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("AccountStore account field not found.");
        var activeField = typeof(AccountStore).GetField("_activeAccountId", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("AccountStore active account field not found.");
        var accounts = (List<TikTokAccountProfile>)accountsField.GetValue(store)!;
        accounts.AddRange(profiles);
        activeField.SetValue(store, activeAccountId);
        return store;
    }

    private sealed class ImmediatePublishHost(
        Func<QueueRunOptions, PublishResult>? publish = null,
        Func<QueueProjectItem, QueueRunOptions, CancellationToken, Task<PublishResult>>? publishAsync = null) : IQueuePublishHost
    {
        public List<string> PublishedProjectDirs { get; } = new();
        public List<string> PublishedAccountIds { get; } = new();
        public List<FinalAction> PublishedActions { get; } = new();
        public int BrowserReadyCalls { get; private set; }

        public Task<QueueBrowserReadyResult> EnsureAccountBrowserReadyAsync(
            TikTokAccountProfile account,
            Action<string>? log,
            CancellationToken ct)
        {
            BrowserReadyCalls++;
            return Task.FromResult(QueueBrowserReadyResult.Ready());
        }

        public Task<PublishResult> PublishProjectAsync(
            TikTokAccountProfile account,
            QueueProjectItem project,
            FinalAction finalAction,
            QueueRunOptions options,
            Action<string> log,
            CancellationToken ct)
        {
            lock (PublishedProjectDirs)
            {
                PublishedProjectDirs.Add(project.ProjectDir);
                PublishedAccountIds.Add(account.Id);
                PublishedActions.Add(finalAction);
            }
            return publishAsync?.Invoke(project, options, ct) ??
                   Task.FromResult(publish?.Invoke(options) ?? PublishResult.Success("ok"));
        }
    }

    private sealed class FirstUploadFailsHost : IQueuePublishHost
    {
        private readonly bool _throwException;
        private int _publishAttempts;

        public FirstUploadFailsHost(bool throwException)
        {
            _throwException = throwException;
        }

        public List<string> PublishedProjectDirs { get; } = new();

        public Task<QueueBrowserReadyResult> EnsureAccountBrowserReadyAsync(
            TikTokAccountProfile account,
            Action<string>? log,
            CancellationToken ct) =>
            Task.FromResult(QueueBrowserReadyResult.Ready());

        public Task<PublishResult> PublishProjectAsync(
            TikTokAccountProfile account,
            QueueProjectItem project,
            FinalAction finalAction,
            QueueRunOptions options,
            Action<string> log,
            CancellationToken ct)
        {
            PublishedProjectDirs.Add(project.ProjectDir);
            if (Interlocked.Increment(ref _publishAttempts) != 1)
                return Task.FromResult(PublishResult.Success("ok"));

            const string message = "TimeoutException: Timeout 10000ms exceeded.";
            return _throwException
                ? Task.FromException<PublishResult>(new TimeoutException(message))
                : Task.FromResult(PublishResult.Fail(message));
        }
    }

    private sealed class DailyLimitPublishHost : IQueuePublishHost
    {
        public List<string> PublishedProjectDirs { get; } = new();

        public Task<QueueBrowserReadyResult> EnsureAccountBrowserReadyAsync(
            TikTokAccountProfile account,
            Action<string>? log,
            CancellationToken ct) =>
            Task.FromResult(QueueBrowserReadyResult.Ready());

        public Task<PublishResult> PublishProjectAsync(
            TikTokAccountProfile account,
            QueueProjectItem project,
            FinalAction finalAction,
            QueueRunOptions options,
            Action<string> log,
            CancellationToken ct)
        {
            PublishedProjectDirs.Add(project.ProjectDir);
            return Task.FromResult(PublishResult.PlatformDailyLimit("TikTok 单日创建剧集上限：今日额度已用完"));
        }
    }

    private sealed class BlockingPublishHost : IQueuePublishHost
    {
        private readonly object _lock = new();
        private readonly Queue<TaskCompletionSource> _releaseQueue = new();
        private readonly List<(int Count, TaskCompletionSource Source)> _waiters = new();

        public List<string> PublishedProjectDirs { get; } = new();

        public Task<QueueBrowserReadyResult> EnsureAccountBrowserReadyAsync(
            TikTokAccountProfile account,
            Action<string>? log,
            CancellationToken ct) =>
            Task.FromResult(QueueBrowserReadyResult.Ready());

        public async Task<PublishResult> PublishProjectAsync(
            TikTokAccountProfile account,
            QueueProjectItem project,
            FinalAction finalAction,
            QueueRunOptions options,
            Action<string> log,
            CancellationToken ct)
        {
            TaskCompletionSource release;
            lock (_lock)
            {
                PublishedProjectDirs.Add(project.ProjectDir);
                release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _releaseQueue.Enqueue(release);
                CompleteSatisfiedWaiters();
            }

            await release.Task.WaitAsync(ct);
            return PublishResult.Success("ok");
        }

        public Task WaitForPublishCountAsync(int count)
        {
            lock (_lock)
            {
                if (PublishedProjectDirs.Count >= count)
                    return Task.CompletedTask;

                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, source));
                return source.Task;
            }
        }

        public void ReleaseNext()
        {
            TaskCompletionSource? release = null;
            lock (_lock)
            {
                if (_releaseQueue.Count > 0)
                    release = _releaseQueue.Dequeue();
            }

            release?.SetResult();
        }

        private void CompleteSatisfiedWaiters()
        {
            for (var index = _waiters.Count - 1; index >= 0; index--)
            {
                var (count, source) = _waiters[index];
                if (PublishedProjectDirs.Count < count)
                    continue;

                _waiters.RemoveAt(index);
                source.SetResult();
            }
        }
    }
}
