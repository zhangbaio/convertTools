using System.Diagnostics;
using PublisherShared.Scheduling;

namespace TikTokPublisher.Core.Tests;

public sealed class MediaProcessGroupTests
{
    [Fact]
    public async Task ShutdownConfirmsOwnedProcessExitWithoutTouchingOtherProcesses()
    {
        var group = new MediaProcessGroup();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var owned = CreateWaitingProcess();
        using var unrelated = CreateWaitingProcess();
        Assert.True(unrelated.Start());
        try
        {
            Task exit;
            await using (var run = group.Start(owned, timeout.Token))
            {
                exit = group.StopAsync();
                await owned.WaitForExitAsync(timeout.Token);
                Assert.False(exit.IsCompleted);
                Assert.False(unrelated.HasExited);

                using var late = CreateWaitingProcess();
                Assert.Throws<OperationCanceledException>(() => group.Start(late, CancellationToken.None));
            }

            await exit.WaitAsync(timeout.Token);
            Assert.True(owned.HasExited);
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            if (!unrelated.HasExited)
                unrelated.Kill();
            await unrelated.WaitForExitAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CancellationWaitsUntilTheProcessHasExited()
    {
        var group = new MediaProcessGroup();
        using var cancellation = new CancellationTokenSource();
        using var owned = CreateWaitingProcess();
        await using (group.Start(owned, cancellation.Token))
        {
            await cancellation.CancelAsync();
        }

        Assert.True(owned.HasExited);
    }

    private static Process CreateWaitingProcess()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"))
            : new ProcessStartInfo("/bin/sleep");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        if (OperatingSystem.IsWindows())
        {
            foreach (var arg in new[] { "-n", "60", "127.0.0.1" })
                start.ArgumentList.Add(arg);
        }
        else
        {
            start.ArgumentList.Add("60");
        }

        return new Process { StartInfo = start };
    }
}
