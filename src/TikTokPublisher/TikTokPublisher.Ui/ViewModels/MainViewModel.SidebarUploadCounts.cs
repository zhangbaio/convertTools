using Avalonia.Threading;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class MainViewModel
{
    private DateTime _sidebarUploadDate = DateTime.Today;
    private bool _sidebarUploadRefreshScheduled;
    private bool _sidebarUploadRefreshRunning;
    private bool _sidebarUploadRefreshRequested;

    internal void RefreshSidebarTodayUploadCounts()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshSidebarTodayUploadCounts);
            return;
        }

        if (_sidebarUploadDate != DateTime.Today)
        {
            _sidebarUploadDate = DateTime.Today;
            foreach (var account in Accounts)
                account.TodayUploadCount = 0;
            TodayUploadCount = 0;
        }

        _sidebarUploadRefreshRequested = true;
        if (_sidebarUploadRefreshScheduled || _sidebarUploadRefreshRunning)
            return;

        _sidebarUploadRefreshScheduled = true;
        DispatcherTimer.RunOnce(RefreshSidebarUploadCountsInBackground, TimeSpan.FromMilliseconds(650));
    }

    private async void RefreshSidebarUploadCountsInBackground()
    {
        _sidebarUploadRefreshScheduled = false;
        _sidebarUploadRefreshRequested = false;
        _sidebarUploadRefreshRunning = true;
        var now = DateTimeOffset.Now;
        var accounts = Accounts.Where(account => account != SelectedAccount)
            .Select(account => (Account: account, Paths: new TikTokAccountProfile
            {
                TiktokUploadProfilePath = account.Model.TiktokUploadProfilePath,
                LastWorkspace = account.Model.LastWorkspace,
                TiktokArchiveRootDir = account.Model.TiktokArchiveRootDir,
            })).ToArray();

        try
        {
            var counts = await Task.Run(() =>
            {
                var byWorkspace = new Dictionary<string, IReadOnlyList<QueueProjectItem>>(StringComparer.OrdinalIgnoreCase);
                var inputs = new List<TikTokTodayUploadCountInput>();
                foreach (var (account, paths) in accounts)
                {
                    var workspace = paths.ResolveWorkspacePath();
                    IReadOnlyList<QueueProjectItem> items = [];
                    if (!string.IsNullOrEmpty(workspace) && !byWorkspace.TryGetValue(workspace, out items!))
                    {
                        lock (_workspaceQueueSnapshotsLock)
                        {
                            if (_workspaceQueueSnapshots.TryGetValue(NormalizeWorkspaceRootKey(workspace), out var cached))
                                items = cached.Items;
                        }

                        items ??= WorkspaceQueueService.LoadCompletedUploadItems(workspace);
                        byWorkspace.Add(workspace, items);
                    }

                    inputs.Add(new(account.Id, workspace, paths.ResolveArchiveRootPath(workspace), items));
                }

                return TikTokTodayUploadCountService.CountTodayUploadsByAccount(inputs, now);
            });

            if (now.LocalDateTime.Date == DateTime.Today)
            {
                foreach (var (account, paths) in accounts)
                {
                    if (account != SelectedAccount && Accounts.Contains(account) &&
                        paths.TiktokUploadProfilePath == account.Model.TiktokUploadProfilePath &&
                        paths.LastWorkspace == account.Model.LastWorkspace &&
                        paths.TiktokArchiveRootDir == account.Model.TiktokArchiveRootDir &&
                        counts.TryGetValue(account.Id, out var count))
                        account.TodayUploadCount = count;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Keep the last displayed counts if a workspace is temporarily unavailable.
        }
        finally
        {
            _sidebarUploadRefreshRunning = false;
            if (_sidebarUploadRefreshRequested)
                RefreshSidebarTodayUploadCounts();
        }
    }
}
