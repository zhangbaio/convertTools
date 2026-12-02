using TikTokPublisher.Core.Updating;
using Velopack;

namespace TikTokPublisher.Desktop;

internal static class ClientUpdateCoordinator
{
    public static void Bind(Func<bool> hasActiveTasks, Action saveBeforeRestart)
    {
        ClientUpdateRuntime.CheckAsync = async (feedUrl, cancellationToken) =>
        {
            var manager = new UpdateManager(feedUrl);
            var currentVersion = manager.CurrentVersion?.ToString() ?? "";
            if (!manager.IsInstalled)
                return new ClientUpdateCheckResult(currentVersion, true, null);

            var update = await manager.CheckForUpdatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            if (update is null)
                return new ClientUpdateCheckResult(currentVersion, false, null);

            var target = update.TargetFullRelease;
            return new ClientUpdateCheckResult(currentVersion, false, new ClientUpdatePlan(
                target.Version.ToString(),
                manager.UpdatePendingRestart?.FileName == target.FileName,
                (progress, token) => manager.DownloadUpdatesAsync(update, progress, token),
                () =>
                {
                    if (hasActiveTasks())
                        return false;

                    saveBeforeRestart();
                    manager.ApplyUpdatesAndRestart(target);
                    return true;
                }));
        };
    }
}
