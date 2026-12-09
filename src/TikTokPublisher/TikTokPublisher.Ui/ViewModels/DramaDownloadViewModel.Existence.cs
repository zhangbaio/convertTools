using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.ViewModels;

public sealed record DramaDownloadExistenceStatus(
    string Text, string Detail, DramaExistenceTone Tone = DramaExistenceTone.Unknown, bool CanRetry = false)
{
    internal static readonly DramaDownloadExistenceStatus Checking = new("查重中", "正在核对 TikTok 账号的本地归档和管理系统。");
    internal static readonly DramaDownloadExistenceStatus Retrying = new("查重中", "正在重新核对这部剧。");

    internal static DramaDownloadExistenceStatus FromResult(DramaDownloadTitleExistence result)
    {
        if (!result.HasTitle)
            return new("无法查重", "缺少剧名。");
        if (!result.HasAccounts)
            return new("未配置 TikTok 账号", "配置 TikTok 账号后即可查重。");

        var details = new List<string>();
        var hasMatches = result.Matches.Count > 0;
        if (hasMatches)
        {
            details.Add("命中的账号和来源");
            foreach (var match in result.Matches)
            {
                var sources = match switch
                {
                    { InArchive: true, InManagement: true } => "本地归档、TikTok 管理系统",
                    { InArchive: true } => "本地归档",
                    _ => "TikTok 管理系统",
                };
                details.Add($"{match.AccountName ?? "归属未标记"} · {sources}");
            }
        }
        else
        {
            details.Add(result.Failures.Count > 0 ? "目前未发现同名记录。" : "查重完成，未发现同名记录。");
        }

        if (result.Failures.Count > 0)
        {
            details.Add("");
            details.Add("未核对的来源");
            foreach (var failure in result.Failures)
            {
                var reason = string.IsNullOrWhiteSpace(failure.Reason) ? "未返回失败原因" : failure.Reason;
                details.Add($"{failure.AccountName} · {failure.Source}\n{reason}");
            }
        }

        var detail = string.Join('\n', details);
        if (hasMatches)
            return new("发现同名记录", detail, DramaExistenceTone.Present);
        if (result.Failures.Count > 0)
            return new("查重待确认", detail, CanRetry: true);
        return new("未发现同名记录", detail, DramaExistenceTone.Absent);
    }

    internal static DramaDownloadExistenceStatus Failed(string reason) =>
        new("查重待确认", $"查重失败\n{reason}", CanRetry: true);
}

public sealed partial class DramaSearchRowViewModel
{
    private static readonly IBrush ExistencePresentBrush = new SolidColorBrush(Color.Parse("#B91C1C"));
    private static readonly IBrush ExistenceAbsentBrush = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush ExistenceUnknownBrush = new SolidColorBrush(Color.Parse("#526277"));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExistenceBrush))]
    [NotifyCanExecuteChangedFor(nameof(RetryExistenceCommand))]
    private DramaDownloadExistenceStatus _existence = DramaDownloadExistenceStatus.Checking;

    public IBrush ExistenceBrush => Existence.Tone switch
    {
        DramaExistenceTone.Present => ExistencePresentBrush,
        DramaExistenceTone.Absent => ExistenceAbsentBrush,
        _ => ExistenceUnknownBrush,
    };

    internal Func<DramaSearchRowViewModel, CancellationToken, Task>? RetryExistenceRequested { get; init; }

    private bool CanRetryExistence() => Existence.CanRetry && RetryExistenceRequested is not null;

    [RelayCommand(CanExecute = nameof(CanRetryExistence))]
    private Task RetryExistenceAsync(CancellationToken cancellationToken) =>
        RetryExistenceRequested?.Invoke(this, cancellationToken) ?? Task.CompletedTask;

    internal void ResetExistence()
    {
        Existence = DramaDownloadExistenceStatus.Checking;
        RetryExistenceCommand.Cancel();
    }
}

public sealed partial class DramaDownloadViewModel
{
    private CancellationTokenSource? _existenceCancellation;
    private string _existenceSignature = "";
    private readonly SemaphoreSlim _existenceRetryGate = new(1);

    internal Func<IReadOnlyList<string>, IReadOnlyList<TikTokAccountProfile>, CancellationToken,
        Task<DramaDownloadAllAccountsExistenceResult>> CheckExistenceAsync { get; init; } =
        DramaDownloadExistenceService.CheckAllAsync;

    private TikTokAccountProfile[] CaptureExistenceAccounts() =>
        (ExistenceAccountsRequested?.Invoke() ?? []).Select(account => new TikTokAccountProfile
        {
            Id = account.Id,
            Name = account.Name,
            TiktokAccountNickname = account.TiktokAccountNickname,
            TiktokLoginEmail = account.TiktokLoginEmail,
            TiktokLastLoginEmail = account.TiktokLastLoginEmail,
            TiktokUploadProfilePath = account.TiktokUploadProfilePath,
            LastWorkspace = account.LastWorkspace,
            TiktokArchiveRootDir = account.TiktokArchiveRootDir,
        }).ToArray();

    private void ScheduleExistenceCheck()
    {
        var titles = SearchResults.Select(row => row.Title).ToArray();
        if (titles.Length == 0)
        {
            _existenceCancellation?.Cancel();
            _existenceCancellation = null;
            _existenceSignature = "";
            return;
        }

        var accounts = CaptureExistenceAccounts();
        var accountSignature = string.Join('\n', accounts.Select(account =>
            string.Join('\u001f', account.Id, account.DisplayName, account.ResolveTikTokAccountName(),
                account.TiktokUploadProfilePath, account.LastWorkspace, account.TiktokArchiveRootDir)));
        var signature = string.Join('\n', titles) + "\u001e" + accountSignature;
        if (string.Equals(signature, _existenceSignature, StringComparison.Ordinal) &&
            (_existenceCancellation is not null || SearchResults.All(row => row.Existence != DramaDownloadExistenceStatus.Checking)))
            return;

        _existenceSignature = signature;
        _existenceCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _existenceCancellation = cancellation;
        foreach (var row in SearchResults)
            row.ResetExistence();
        _ = ApplyExistenceAsync(titles, accounts, cancellation);
    }

    private async Task ApplyExistenceAsync(
        IReadOnlyList<string> titles, IReadOnlyList<TikTokAccountProfile> accounts, CancellationTokenSource cancellation)
    {
        try
        {
            var result = await CheckExistenceAsync(titles, accounts, cancellation.Token);
            if (!ReferenceEquals(_existenceCancellation, cancellation))
                return;
            foreach (var row in SearchResults)
                row.Existence = DramaDownloadExistenceStatus.FromResult(result.DetailsFor(row.Title));
            LogExistenceFailures(result);
        }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested || !ReferenceEquals(_existenceCancellation, cancellation))
                return;
            foreach (var row in SearchResults)
                row.Existence = DramaDownloadExistenceStatus.Failed(ex.Message);
            LogRequested?.Invoke($"查重失败 · {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_existenceCancellation, cancellation))
                _existenceCancellation = null;
            cancellation.Dispose();
        }
    }

    internal async Task RetryRowExistenceAsync(DramaSearchRowViewModel row, CancellationToken cancellationToken)
    {
        if (!row.Existence.CanRetry || !SearchResults.Contains(row))
            return;

        var previous = row.Existence;
        var title = row.Title;
        row.Existence = DramaDownloadExistenceStatus.Retrying;
        try
        {
            await _existenceRetryGate.WaitAsync(cancellationToken);
            DramaDownloadAllAccountsExistenceResult result;
            try
            {
                result = await CheckExistenceAsync([title], CaptureExistenceAccounts(), cancellationToken);
            }
            finally
            {
                _existenceRetryGate.Release();
            }

            if (IsCurrentRetry())
            {
                row.Existence = DramaDownloadExistenceStatus.FromResult(result.DetailsFor(title));
                LogExistenceFailures(result);
            }
        }
        catch (Exception ex)
        {
            if (IsCurrentRetry())
            {
                row.Existence = DramaDownloadExistenceStatus.Failed(ex.Message);
                LogRequested?.Invoke($"「{title}」查重失败 · {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(row.Existence, DramaDownloadExistenceStatus.Retrying))
                row.Existence = previous;
        }

        bool IsCurrentRetry() =>
            !cancellationToken.IsCancellationRequested && SearchResults.Contains(row) &&
            ReferenceEquals(row.Existence, DramaDownloadExistenceStatus.Retrying) &&
            string.Equals(row.Title, title, StringComparison.Ordinal);
    }

    private void LogExistenceFailures(DramaDownloadAllAccountsExistenceResult result)
    {
        foreach (var (name, check) in result.Accounts)
        {
            if (!check.ArchiveChecked && check.ArchiveMessage.Length > 0)
                LogRequested?.Invoke($"「{name}」归档未核对 · {check.ArchiveMessage}");
            if (!check.ManagementChecked && check.ManagementMessage.Length > 0)
                LogRequested?.Invoke($"「{name}」管理系统未核对 · {check.ManagementMessage}");
        }
    }
}
