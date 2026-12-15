using Microsoft.Data.Sqlite;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Core.Tests;

public sealed class ClientStartupPageTests
{
    [Theory]
    [InlineData("download")]
    [InlineData("material-clip")]
    [InlineData("queue")]
    [InlineData("kuaishou")]
    [InlineData("weixin")]
    [InlineData("analytics")]
    [InlineData("settings")]
    public void OpensTheSelectedModuleWhenAllowed(string page)
    {
        Assert.Equal(page, ClientStartupPage.Resolve(page, _ => true));
    }

    [Fact]
    public void InvalidOrDeniedPagesFallBackToAnAllowedPage()
    {
        Assert.Equal("queue", ClientStartupPage.Resolve(null, _ => true));
        Assert.Equal("queue", ClientStartupPage.Resolve("unknown", _ => true));
        Assert.Equal("queue", ClientStartupPage.Resolve("analytics", page => page != "analytics"));
        Assert.Equal("settings", ClientStartupPage.Resolve("analytics", page => page == "settings"));
    }

    [Fact]
    public async Task StartupPageUsesTheSavedValueAfterReopeningSettings()
    {
        var folder = Directory.CreateTempSubdirectory("startup-page-");
        try
        {
            var repository = new TikTokClientSettingsRepository(Path.Combine(folder.FullName, "settings.db"));
            var settings = new SystemSettingsViewModel(settingsRepository: repository) { ShowStartupPageSetting = true };
            settings.Load();
            Assert.Equal("queue", settings.SelectedStartupPage.Tag);
            settings.SelectedStartupPage = ClientStartupPage.FromTag("kuaishou");
            Assert.Equal("queue", settings.ReadSavedStartupPage());

            await settings.SaveSettingsCommand.ExecuteAsync(null);

            var reopened = new SystemSettingsViewModel(settingsRepository: repository) { ShowStartupPageSetting = true };
            reopened.Load();
            Assert.Equal("kuaishou", reopened.SelectedStartupPage.Tag);
            Assert.Equal("kuaishou", reopened.ReadSavedStartupPage());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(recursive: true);
        }
    }
}
