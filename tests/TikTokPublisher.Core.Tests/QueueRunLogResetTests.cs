using FluentAssertions;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Services;
using TikTokPublisher.Ui.ViewModels;
using TikTokPublisher.Ui.Views;

namespace TikTokPublisher.Core.Tests;

public sealed class QueueRunLogResetTests
{
    [Fact]
    public void Queue_detail_disappears_at_idle_and_late_progress_does_not_restore_it()
    {
        var progress = new QueueWorkerProgress
        {
            WorkspaceRoot = @"E:\queue",
            Item = new QueueProjectItem(),
            StepKey = QueueStepKeys.VideoDedup,
            Message = "第 33/76 集去重完成",
        };

        var running = MainViewModel.ResolveQueueDetailStatus("", workspaceRunning: true, progress);
        running.Should().Be(progress.Message);
        MainViewModel.ResolveQueueDetailStatus(running, workspaceRunning: true, progress: null).Should().Be(running);
        var stopped = MainViewModel.ResolveQueueDetailStatus(running, workspaceRunning: false, progress: null);
        stopped.Should().BeEmpty();
        MainViewModel.ResolveQueueDetailStatus(stopped, workspaceRunning: false, progress).Should().BeEmpty();
    }

    [Fact]
    public void Queue_detail_and_upload_can_share_the_footer_until_the_queue_summary_arrives()
    {
        const string detail = "正在去重";
        var upload = new QueueWorkerProgress
        {
            WorkspaceRoot = @"E:\queue",
            Item = new QueueProjectItem(),
            StepKey = QueueStepKeys.UploadSeries,
            Message = "正在上传",
        };
        var summary = new QueueWorkerProgress { WorkspaceRoot = upload.WorkspaceRoot, Message = "队列完成" };

        MainViewModel.ResolveQueueDetailStatus(detail, workspaceRunning: true, upload).Should().Be(detail);
        MainViewModel.ResolveQueueDetailStatus(detail, workspaceRunning: true, summary).Should().BeEmpty();
    }

    [Fact]
    public void Starting_another_run_in_the_same_workspace_rejects_late_detail_and_summary_from_the_previous_batch()
    {
        const string workspace = @"E:\queue";
        var item = new QueueProjectItem { ProjectDir = Path.Combine(workspace, "project") };
        var current = new QueueWorkerProgress
        {
            WorkspaceRoot = workspace,
            BatchId = "current-run",
            Item = item,
            StepKey = QueueStepKeys.VideoDedup,
            Message = "本轮正在去重",
        };
        var previous = new QueueWorkerProgress
        {
            WorkspaceRoot = workspace,
            BatchId = "previous-run",
            Item = item,
            StepKey = QueueStepKeys.VideoDedup,
            Message = "上一轮去重完成",
        };
        var previousSummary = new QueueWorkerProgress
        {
            WorkspaceRoot = workspace,
            BatchId = previous.BatchId,
            Message = "上一轮队列已停止",
        };
        var buffer = new QueueProgressBatchBuffer();
        buffer.Enqueue(current);
        buffer.Enqueue(previous);
        buffer.Enqueue(previousSummary);

        var pending = buffer.Drain();
        pending.Should().Equal(current, previous, previousSummary);
        MainViewModel.ProgressForQueueBatch(current, current.BatchId).Should().BeSameAs(current);
        MainViewModel.ProgressForQueueBatch(previous, current.BatchId).Should().BeNull();
        MainViewModel.ProgressForQueueBatch(previousSummary, current.BatchId).Should().BeNull();
        MainViewModel.ProgressForQueueBatch(previous, batchId: null).Should().BeNull();

        var detail = "";
        foreach (var progress in pending)
        {
            detail = MainViewModel.ResolveQueueDetailStatus(detail, workspaceRunning: true,
                MainViewModel.ProgressForQueueBatch(progress, current.BatchId));
        }
        detail.Should().Be(current.Message);
    }

    [Fact]
    public void Account_scope_and_project_reset_keep_other_accounts_with_the_same_project_title()
    {
        var logs = new LogService();
        logs.Append("[10:00:00] INFO [同名剧] 甲账号进度", "a");
        logs.Append("[10:00:01] INFO [同名剧] 乙账号进度", "b");

        logs.SetAccountScope("a");
        logs.BuildCopyText().Should().Contain("甲账号进度").And.NotContain("乙账号进度");
        logs.ClearProjectEntries([new QueueProjectItem { OriginalTitle = "同名剧" }], accountId: "a")
            .Should().Be(1);
        logs.BuildCopyText().Should().BeEmpty();

        logs.SetAccountScope(null);
        logs.BuildCopyText().Should().Contain("乙账号进度").And.NotContain("甲账号进度");
    }

    [Fact]
    public void New_standalone_run_clears_the_previous_log_view()
    {
        var logs = new LogService();
        logs.Append("[10:00:00] ERROR [旧项目] 上一轮失败");
        logs.Append("[10:00:01] SUCCESS [旧项目] 上一轮结束");

        var shouldClear = TikTokQueueView.ShouldClearAllLogsForNewRun(
            anotherQueueIsRunning: false,
            preserveProjectLogsSince: null);
        var removed = shouldClear ? logs.ClearAllEntries() : 0;

        shouldClear.Should().BeTrue();
        removed.Should().Be(1);
        logs.BuildCopyText().Should().Contain("上一轮失败");
        logs.BuildCopyText().Should().NotContain("上一轮结束");

        logs.ClearProjectEntries([new QueueProjectItem { OriginalTitle = "旧项目", ProjectDir = @"E:\old" }])
            .Should().Be(1);
        logs.RenderedEntries.Should().BeEmpty();
    }

    [Fact]
    public void Overflow_keeps_an_older_error_and_drops_progress()
    {
        var logs = new LogService();
        var item = new QueueProjectItem { ProjectDir = @"E:\demo\甲", OriginalTitle = "甲" };
        logs.UpdateSnapshot([new QueueProjectRowViewModel(item)], @"E:\demo", false);
        logs.Append("[10:00:00] ERROR [甲] 下载失败");
        for (var index = 0; index < 5000; index++)
            logs.Append($"[10:00:01] INFO [乙] 进度 {index}");

        logs.SelectedProjectPath = item.ProjectDir;
        logs.BuildCopyText().Should().Contain("下载失败");
        logs.BuildCopyText().Should().NotContain("进度");
    }

    [Fact]
    public void Selected_failed_project_shows_its_saved_reason_without_live_logs()
    {
        var logs = new LogService();
        var item = new QueueProjectItem
        {
            ProjectDir = @"E:\tiktok2\烬九州：第三十一季",
            OriginalTitle = "烬九州：第三十一季",
            NewTitle = "烬九州：第三十一季",
            LastError = "简介与历史/原简介过于相似",
            StatusText = QueueStepStatus.Failed,
            CurrentStep = QueueStepKeys.RewriteInfo,
        };
        item.StepStates[QueueStepKeys.RewriteInfo] = QueueStepStatus.Failed;
        logs.UpdateSnapshot([new QueueProjectRowViewModel(item)], @"E:\tiktok2", false);
        logs.SelectedProjectPath = item.ProjectDir;

        logs.BuildCopyText().Should().Contain("队列保存的失败原因：简介与历史/原简介过于相似");
        logs.ProblemsOnly = true;
        logs.RenderedEntries.Should().ContainSingle().Which.Level.Should().Be("error");
    }

    [Fact]
    public async Task Selecting_a_failed_project_restores_its_saved_error_for_the_right_account()
    {
        var root = Directory.CreateTempSubdirectory("project-failure-log-");
        try
        {
            var projectDir = Path.Combine(root.FullName, "project");
            var databasePath = Path.Combine(root.FullName, "app.db");
            var item = new QueueProjectItem
            {
                ProjectDir = projectDir,
                AccountProfileId = "a",
                OriginalTitle = "原剧",
                NewTitle = "新剧",
                StatusText = QueueStepStatus.Failed,
                LastError = "HTTP 500",
            };
            TikTokExecutionHistoryService.AppendEvent(
                "queue_progress", "失败", root.FullName, item, QueueStepKeys.UploadSeries,
                message: "上传失败：HTTP 500", error: "HTTP 500", databasePath: databasePath);
            var otherAccountItem = new QueueProjectItem { ProjectDir = projectDir, AccountProfileId = "b", OriginalTitle = "原剧" };
            TikTokExecutionHistoryService.AppendEvent(
                "queue_progress", "失败", root.FullName, otherAccountItem, QueueStepKeys.UploadSeries,
                error: "其他账号失败", databasePath: databasePath);
            var logs = new LogService();
            logs.SetAccountScope("a");
            logs.UpdateSnapshot([new QueueProjectRowViewModel(item)], root.FullName, false);
            var project = logs.Projects.Single(entry => entry.ProjectPath == projectDir);
            logs.SelectedProjectPath = project.ProjectPath;

            await logs.RestoreProjectHistoryAsync(project, databasePath);

            logs.RenderedEntries.Should().ContainSingle().Which.Level.Should().Be("error");
            logs.BuildCopyText().Should().Contain("上传失败：HTTP 500")
                .And.NotContain("其他账号失败").And.NotContain("队列保存的失败原因");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Structured_path_and_renamed_project_aliases_keep_same_account_logs_separate()
    {
        var logs = new LogService();
        var first = new QueueProjectItem { ProjectDir = @"E:\demo\one", OriginalTitle = "原剧", NewTitle = "新剧", AccountProfileId = "a" };
        var other = new QueueProjectItem { ProjectDir = @"E:\demo\two", NewTitle = "另一剧", AccountProfileId = "a" };
        logs.SetAccountScope("a");
        logs.Append("[10:00:00] ERROR [原剧] 早期失败", "a");
        logs.UpdateSnapshot([new QueueProjectRowViewModel(first), new QueueProjectRowViewModel(other)], @"E:\demo", false);
        logs.Append("[10:01:00] INFO [新剧] 另一项目进度", "a", other.ProjectDir);
        logs.SelectedProjectPath = first.ProjectDir + Path.DirectorySeparatorChar;

        logs.BuildCopyText().Should().Contain("早期失败").And.NotContain("另一项目进度");
    }

    [Fact]
    public void Selected_project_shows_only_logs_generated_for_that_project()
    {
        var logs = new LogService();
        var item = new QueueProjectItem
        {
            ProjectDir = @"E:\7.7\7.7\demo",
            OriginalTitle = "หาบหกล้มที่ถูกซ่อนอยู่ในตำนาน",
            NewTitle = "หาบหกล้มที่ถูกซ่อนอยู่ในตำนาน",
            StatusText = QueueStepStatus.Completed,
        };
        logs.UpdateSnapshot([new QueueProjectRowViewModel(item)], @"E:\7.7\7.7", false);
        logs.Append("[10:00:00] INFO [หาบหกล้มที่ถูกซ่อนอยู่ในตำนาน] 本轮开始下载");
        logs.Append("[10:00:01] INFO [其他项目] 另一部剧的日志");
        logs.SelectedProjectPath = item.ProjectDir;

        logs.BuildCopyText().Should().Contain("本轮开始下载");
        logs.BuildCopyText().Should().NotContain("另一部剧的日志");
        logs.BuildCopyText().Should().NotContain("失败记录");
    }

    [Fact]
    public void Parallel_or_preparation_run_keeps_unrelated_visible_logs()
    {
        TikTokQueueView.ShouldClearAllLogsForNewRun(
                anotherQueueIsRunning: true,
                preserveProjectLogsSince: null)
            .Should().BeFalse();
        TikTokQueueView.ShouldClearAllLogsForNewRun(
                anotherQueueIsRunning: false,
                preserveProjectLogsSince: DateTime.Now)
            .Should().BeFalse();
    }
}
