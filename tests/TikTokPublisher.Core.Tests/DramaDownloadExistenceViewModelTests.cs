using FluentAssertions;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

public sealed class DramaDownloadExistenceViewModelTests
{
    [Fact]
    public async Task RetryChecksOnlyTheSelectedTitleAndLeavesDownloadAvailable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = new TaskCompletionSource<DramaDownloadAllAccountsExistenceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string[]>();
        var messages = new List<string>();
        var viewModel = new DramaDownloadViewModel
        {
            CheckExistenceAsync = (titles, _, token) =>
            {
                calls.Add(titles.ToArray());
                return calls.Count == 1 ? Task.FromResult(Unavailable()) : request.Task.WaitAsync(token);
            },
        };
        viewModel.LogRequested += messages.Add;
        var row = AddRow(viewModel, "待重试剧");
        var other = AddRow(viewModel, "另一部剧");
        row.Selected = true;
        viewModel.UpdateTikTokQueueTarget(null);

        row.Existence.Text.Should().Be("查重待确认");
        row.Existence.Detail.Should().Contain("账号一 · TikTok 管理系统\n连接管理系统超时");
        row.RetryExistenceCommand.CanExecute(null).Should().BeTrue();
        var retry = row.RetryExistenceCommand.ExecuteAsync(null);

        row.Existence.Text.Should().Be("查重中");
        row.RetryExistenceCommand.CanExecute(null).Should().BeFalse();
        await viewModel.DownloadSelectedCommand.ExecuteAsync(null);
        messages.Should().Contain("请在下载页的「设置」中选择下载目录");

        request.SetResult(Available("待重试剧"));
        await retry.WaitAsync(timeout.Token);

        calls.Should().HaveCount(2);
        calls[0].Should().Equal("待重试剧", "另一部剧");
        calls[1].Should().Equal("待重试剧");
        row.Existence.Text.Should().Be("发现同名记录");
        row.Existence.Detail.Should().Contain("账号一 · 本地归档、TikTok 管理系统");
        row.Existence.CanRetry.Should().BeFalse();
        row.Selected.Should().BeTrue();
        other.Existence.Text.Should().Be("查重待确认");
    }

    [Fact]
    public async Task ASecondFailureCanBeRetriedAndShowsTheNewReason()
    {
        var attempts = 0;
        var viewModel = new DramaDownloadViewModel
        {
            CheckExistenceAsync = (_, _, _) => ++attempts == 1
                ? Task.FromResult(Unavailable())
                : Task.FromException<DramaDownloadAllAccountsExistenceResult>(new IOException("来源暂时不可用")),
        };
        var row = AddRow(viewModel, "待重试剧");
        viewModel.UpdateTikTokQueueTarget(null);

        await row.RetryExistenceCommand.ExecuteAsync(null);

        row.Existence.Text.Should().Be("查重待确认");
        row.Existence.Detail.Should().Contain("来源暂时不可用");
        row.RetryExistenceCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task ChangingAccountsCancelsRetryAndIgnoresItsLateResult()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lateResult = new TaskCompletionSource<DramaDownloadAllAccountsExistenceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var account = new TikTokAccountProfile { Id = "before" };
        var retryToken = CancellationToken.None;
        var viewModel = new DramaDownloadViewModel
        {
            CheckExistenceAsync = (_, _, token) =>
            {
                switch (++attempts)
                {
                    case 1:
                        return Task.FromResult(Unavailable());
                    case 2:
                        retryToken = token;
                        return lateResult.Task;
                    default:
                        return Task.FromResult(Available());
                }
            },
        };
        viewModel.ExistenceAccountsRequested += () => [account];
        var row = AddRow(viewModel, "待重试剧");
        viewModel.UpdateTikTokQueueTarget(null);
        var retry = row.RetryExistenceCommand.ExecuteAsync(null);

        account = new TikTokAccountProfile { Id = "after" };
        viewModel.UpdateTikTokQueueTarget(null);
        retryToken.IsCancellationRequested.Should().BeTrue();
        row.Existence.Text.Should().Be("未发现同名记录");
        lateResult.SetResult(Available("待重试剧"));
        await retry.WaitAsync(timeout.Token);

        row.Existence.Text.Should().Be("未发现同名记录");
    }

    [Fact]
    public void AConfirmedMatchTakesPrecedenceWhileFailedSourcesRemainVisible()
    {
        var result = new DramaDownloadTitleExistence(true, true, [new("账号一", true, false)],
            [new("账号二", "TikTok 管理系统", "连接管理系统超时")]);

        var status = DramaDownloadExistenceStatus.FromResult(result);

        status.Text.Should().Be("发现同名记录");
        status.Detail.Should().Contain("账号一 · 本地归档").And.Contain("账号二 · TikTok 管理系统\n连接管理系统超时");
        status.CanRetry.Should().BeFalse();
    }

    private static DramaSearchRowViewModel AddRow(DramaDownloadViewModel viewModel, string title)
    {
        var row = new DramaSearchRowViewModel(new DramaSearchItem { BookId = title, Title = title })
        {
            RetryExistenceRequested = viewModel.RetryRowExistenceAsync,
        };
        viewModel.SearchResults.Add(row);
        return row;
    }

    private static DramaDownloadAllAccountsExistenceResult Unavailable() =>
        new([new("账号一", new(true, "", false, "连接管理系统超时", new HashSet<string>(), new HashSet<string>()))],
            new HashSet<string>());

    private static DramaDownloadAllAccountsExistenceResult Available(params string[] titles)
    {
        var matches = titles.ToHashSet(StringComparer.Ordinal);
        return new([new("账号一", new(true, "", true, "", matches, matches))], new HashSet<string>());
    }
}
