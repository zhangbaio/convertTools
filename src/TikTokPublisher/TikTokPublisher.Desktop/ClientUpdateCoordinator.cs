using TikTokPublisher.Core.Updating;
using Velopack;
using Velopack.Locators;

namespace TikTokPublisher.Desktop;

internal static class ClientUpdateCoordinator
{
    public static void Bind(Func<bool> hasActiveTasks, Action saveBeforeRestart)
    {
        if (!ClientUpdateRuntime.WindowsChannelAvailable) return;
        ClientUpdateRuntime.ReadInstalledVersion = () => VelopackLocator.CreateDefaultForPlatform().CurrentlyInstalledVersion?.ToString();
        ClientUpdateRuntime.CheckAsync = async (feedUrl, cancellationToken) =>
        {
            if (Uri.TryCreate(feedUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath.EndsWith("/file-delta.json", StringComparison.Ordinal))
                return await ClientFileDelta.CheckAsync(uri, hasActiveTasks, saveBeforeRestart, cancellationToken).ConfigureAwait(false);

            var manager = new UpdateManager(feedUrl);
            var currentVersion = ClientUpdateRuntime.CurrentVersion;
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
