using Microsoft.Playwright;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouManagementLoginTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedirectDuringProbeOrSnapshotIsRetriedOnNextPoll(bool duringProbe)
    {
        var redirect = new PlaywrightException("Execution context was destroyed, most likely because of a navigation");
        var first = true;
        var saves = 0;
        Task<bool> Probe() => first && duringProbe ? Task.FromException<bool>(redirect) : Task.FromResult(true);
        Task Save()
        {
            if (first) return Task.FromException(redirect);
            saves++;
            return Task.CompletedTask;
        }

        Assert.False(await KuaishouPersonalSessionService.TrySaveManagementLoginAsync(Probe, Save, () => false));
        first = false;
        Assert.True(await KuaishouPersonalSessionService.TrySaveManagementLoginAsync(Probe, Save, () => false));
        Assert.Equal(1, saves);
    }

    [Fact]
    public async Task LoginPageDoesNotSaveAndRealFailuresPropagate()
    {
        Assert.False(await KuaishouPersonalSessionService.TrySaveManagementLoginAsync(
            () => Task.FromResult(false), () => throw new InvalidOperationException(), () => false));
        await Assert.ThrowsAsync<PlaywrightException>(() => KuaishouPersonalSessionService.TrySaveManagementLoginAsync(
            () => throw new PlaywrightException("Connection refused"), () => Task.CompletedTask, () => false));
        await Assert.ThrowsAsync<IOException>(() => KuaishouPersonalSessionService.TrySaveManagementLoginAsync(
            () => Task.FromResult(true), () => throw new IOException("Disk full"), () => false));
    }
}
