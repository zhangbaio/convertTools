using System.Runtime.CompilerServices;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

internal static class TestLocalState
{
    // Some view models read the default state during construction, before a test can bind a fixture.
    [ModuleInitializer]
    internal static void Isolate()
    {
        var root = Directory.CreateTempSubdirectory("tiktok-tests-");
        LicenseStore.UseStateDirectory(root.FullName);
        AppPaths.DataRootOverride = root.FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { root.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
}
