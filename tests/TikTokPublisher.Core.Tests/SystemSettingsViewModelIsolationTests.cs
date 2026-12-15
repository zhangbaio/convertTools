using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Ui.ViewModels;
using Microsoft.Data.Sqlite;

namespace TikTokPublisher.Core.Tests;

public sealed class SystemSettingsViewModelIsolationTests
{
    [Fact]
    public void CustomDatabasePathIsUsedForLoadAndSave()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "platform-settings-tests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(tempRoot, "platform-settings.db");
        try
        {
            var viewModel = new SystemSettingsViewModel(databasePath);
            viewModel.Load();
            viewModel.AiTextEndpoint = "https://platform-settings.example/v1";
            viewModel.AiTextModel = "platform-model";

            viewModel.SaveSettingsCommand.Execute(null);

            var saved = ClientSettingsStore.Load(databasePath);
            Assert.Equal("https://platform-settings.example/v1", saved.AiTextEndpoint);
            Assert.Equal("platform-model", saved.AiTextModel);
            Assert.Equal(Path.GetFullPath(databasePath), viewModel.MainDatabasePath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SavingSystemSettingsPreservesStoredAsrOptions()
    {
        var tempRoot = Directory.CreateTempSubdirectory("system-settings-asr-");
        var databasePath = Path.Combine(tempRoot.FullName, "settings.db");
        var original = new ClientSettings
        {
            TiktokAsrLocalModelDir = Path.Combine(tempRoot.FullName, "models"),
            TiktokAsrLocalVadPath = Path.Combine(tempRoot.FullName, "silero_vad.onnx"),
            TiktokAsrLanguage = "en",
            TiktokAsrConcurrency = 3,
            TiktokAsrAppId = "stored-app-id",
            TiktokAsrAccessToken = "stored-token",
        };
        try
        {
            ClientSettingsStore.Save(original, databasePath);
            var settings = new SystemSettingsViewModel(databasePath);
            settings.Load();
            settings.AiTextModel = "updated-model";
            settings.SaveSettingsCommand.Execute(null);

            var saved = ClientSettingsStore.Load(databasePath);
            Assert.Equal("updated-model", saved.AiTextModel);
            Assert.Equal(original.TiktokAsrLocalModelDir, saved.TiktokAsrLocalModelDir);
            Assert.Equal(original.TiktokAsrLocalVadPath, saved.TiktokAsrLocalVadPath);
            Assert.Equal(original.TiktokAsrLanguage, saved.TiktokAsrLanguage);
            Assert.Equal(original.TiktokAsrConcurrency, saved.TiktokAsrConcurrency);
            Assert.Equal(original.TiktokAsrAppId, saved.TiktokAsrAppId);
            Assert.Equal(original.TiktokAsrAccessToken, saved.TiktokAsrAccessToken);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GeneralSettingsSaveCommitsProjectConcurrencyAndBusinessSettingsTogether()
    {
        var tempRoot = Directory.CreateTempSubdirectory("general-settings-");
        var databasePath = Path.Combine(tempRoot.FullName, "settings.db");
        try
        {
            ClientSettingsStore.Update(settings =>
            {
                settings.TiktokGlobalProjectConcurrency = 3;
                settings.TiktokProofKeepDocx = false;
            }, databasePath);

            var viewModel = new SystemSettingsViewModel(databasePath);
            viewModel.Load();
            viewModel.TiktokProofKeepDocx = true;
            Assert.True(viewModel.DramaDownloadCheckKuaishou);
            Assert.False(viewModel.DramaDownloadCheckTikTok);
            viewModel.DramaDownloadCheckKuaishou = false;
            viewModel.DramaDownloadCheckTikTok = true;
            viewModel.ProjectConcurrencySettings.TikTokProjectConcurrency = 2.5m;
            ClientSettings? applied = null;
            viewModel.ProjectConcurrencySettings.TikTokLimitSaved += settings => applied = settings;

            await viewModel.SaveSettingsCommand.ExecuteAsync(true);

            Assert.False(viewModel.LastSaveSucceeded);
            Assert.Contains("项目并发", viewModel.SaveMessage);
            Assert.Null(applied);
            var saved = ClientSettingsStore.Load(databasePath);
            Assert.Equal(3, saved.TiktokGlobalProjectConcurrency);
            Assert.False(saved.TiktokProofKeepDocx);
            Assert.True(saved.DramaDownloadCheckKuaishou);
            Assert.False(saved.DramaDownloadCheckTikTok);

            viewModel.ProjectConcurrencySettings.TikTokProjectConcurrency = 4;
            await viewModel.SaveSettingsCommand.ExecuteAsync(true);

            Assert.True(viewModel.LastSaveSucceeded);
            saved = ClientSettingsStore.Load(databasePath);
            Assert.Equal(4, saved.TiktokGlobalProjectConcurrency);
            Assert.True(saved.TiktokProofKeepDocx);
            Assert.False(saved.DramaDownloadCheckKuaishou);
            Assert.True(saved.DramaDownloadCheckTikTok);
            Assert.NotNull(applied);
            Assert.Equal(4, applied.TiktokGlobalProjectConcurrency);
            Assert.True(applied.TiktokProofKeepDocx);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void DefaultConstructorKeepsTikTokDatabasePath()
    {
        var viewModel = new SystemSettingsViewModel();

        Assert.Equal(ClientSettingsStore.MainDatabasePath, viewModel.MainDatabasePath);
    }

    [Fact]
    public void HongguoEditionSharesCredentialsButKeepsDeviceAndExeProfilesSeparate()
    {
        var viewModel = new SystemSettingsViewModel
        {
            HghighAccount = "shared@example.test",
            HghighPassword = "shared-password",
            HghighDeviceId = "high-device",
            HghighClientExe = "high.exe",
            HghighClientVersion = "2.1.6",
            HghighStandardDeviceId = "standard-device",
            HghighStandardClientExe = "standard.exe",
            HghighStandardClientVersion = "2.2.1",
            HghighEdition = "standard"
        };

        Assert.Equal("standard-device", viewModel.HghighActiveDeviceId);
        Assert.Equal("standard.exe", viewModel.HghighActiveClientExe);
        Assert.Equal("2.2.1", viewModel.HghighActiveClientVersion);

        viewModel.HghighEdition = "high";
        Assert.Equal("2.1.6", viewModel.HghighActiveClientVersion);
        viewModel.HghighActiveClientVersion = "";
        viewModel.HghighEdition = "standard";

        var settings = viewModel.ToSettings();
        Assert.Equal("shared@example.test", settings.HghighAccount);
        Assert.Equal("shared-password", settings.HghighPassword);
        Assert.Equal("high-device", settings.HghighDeviceId);
        Assert.Equal("standard-device", settings.HghighStandardDeviceId);
        Assert.Equal("2.1.6", settings.HghighClientVersion);
        Assert.Equal("2.2.1", settings.HghighStandardClientVersion);
        Assert.Equal("standard", settings.HghighEdition);
    }
}
