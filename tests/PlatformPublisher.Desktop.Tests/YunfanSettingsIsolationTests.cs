using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class YunfanSettingsIsolationTests
{
    [Fact]
    public async Task Unified_platform_settings_save_each_platforms_project_limit()
    {
        using var dir = new TemporaryDirectory();
        var tikTok = new TikTokClientSettingsRepository(Path.Combine(dir.Path, "tiktok.db"));
        var kuaishou = new YunfanClientSettingsRepository(new PlatformDatabase(Path.Combine(dir.Path, "yunfan.db")));
        tikTok.Update(settings =>
        {
            settings.TiktokGlobalProjectConcurrency = 3;
            settings.TiktokUploadConcurrency = 5;
        });
        kuaishou.Update(settings =>
        {
            settings.KuaishouGlobalProjectConcurrency = 7;
            settings.TiktokUploadConcurrency = 6;
        });
        var settingsPage = new SystemSettingsViewModel(settingsRepository: tikTok, kuaishouConcurrencyRepository: kuaishou);
        settingsPage.Load();
        var concurrency = settingsPage.ProjectConcurrencySettings;
        Assert.Equal(3m, concurrency.TikTokProjectConcurrency);
        Assert.Equal(7m, concurrency.KuaishouProjectConcurrency);

        concurrency.TikTokProjectConcurrency = 2.5m;
        concurrency.KuaishouProjectConcurrency = 8;
        await settingsPage.SaveSettingsCommand.ExecuteAsync(true);
        Assert.False(settingsPage.LastSaveSucceeded);
        Assert.Equal(3, tikTok.Load().TiktokGlobalProjectConcurrency);
        Assert.Equal(7, kuaishou.Load().KuaishouGlobalProjectConcurrency);

        concurrency.TikTokProjectConcurrency = 4;
        await settingsPage.SaveSettingsCommand.ExecuteAsync(true);
        Assert.True(settingsPage.LastSaveSucceeded);
        settingsPage.Load();
        Assert.Equal(4m, concurrency.TikTokProjectConcurrency);
        Assert.Equal(8m, concurrency.KuaishouProjectConcurrency);
        Assert.Equal(5, tikTok.Load().TiktokUploadConcurrency);
        Assert.Equal(6, kuaishou.Load().TiktokUploadConcurrency);
    }

    [Fact]
    public async Task Yunfan_reads_old_settings_and_updates_runtime_fields_without_initializing_TikTok_tables()
    {
        using var dir = new TemporaryDirectory();
        var database = new PlatformDatabase(Path.Combine(dir.Path, "yunfan.db"));
        using (var connection = database.Open())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE app_settings(key TEXT PRIMARY KEY, value_json TEXT NOT NULL, updated_at TEXT NOT NULL);
                INSERT INTO app_settings VALUES ('client_settings',
                    '{"drama_source_chain":"playlet","future_setting":17,"auth_account":"yunfan-user"}', '2026-01-01');
                """;
            command.ExecuteNonQuery();
        }
        var first = new YunfanClientSettingsRepository(database);
        var second = new YunfanClientSettingsRepository(new PlatformDatabase(database.Path));

        Assert.Equal("playlet", first.Load().DramaSourceChain);
        await Task.WhenAll(Task.Run(() => first.PatchPikachuRuntimeFields(null, "local-device")),
            Task.Run(() => second.PatchHongguoAppPlaybackIdentity("device", "install")));

        var settings = first.Load();
        Assert.Equal("yunfan-user", settings.AuthAccount);
        Assert.Equal("LOCAL-DEVICE", settings.PikachuDeviceId);
        Assert.Equal("install", settings.HongguoAppInstallId);

        using var verification = database.Open(readOnly: true);
        using var verify = verification.CreateCommand();
        verify.CommandText = "SELECT value_json FROM app_settings WHERE key='client_settings'";
        Assert.Equal(17, JsonNode.Parse((string)verify.ExecuteScalar()!)!["future_setting"]!.GetValue<int>());
        verify.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('upload_task_events','upload_project_snapshots','ai_rewrite_history')";
        Assert.Equal(0L, verify.ExecuteScalar());
    }

    [Fact]
    public void Separate_download_queue_repositories_keep_the_same_setting_key_in_separate_databases()
    {
        using var dir = new TemporaryDirectory();
        var yunfan = new YunfanDramaDownloadQueueRepository(new PlatformDatabase(Path.Combine(dir.Path, "yunfan.db")));
        var tikTok = new TikTokDramaDownloadQueueRepository(Path.Combine(dir.Path, "tiktok.db"));
        yunfan.Save(new DramaDownloadQueueState { QueueItems = [new DramaDownloadQueueItem { Title = "云帆任务" }] });
        tikTok.Save(new DramaDownloadQueueState { QueueItems = [new DramaDownloadQueueItem { Title = "TikTok任务" }] });

        Assert.Equal("云帆任务", Assert.Single(yunfan.Load().QueueItems).Title);
        Assert.Equal("TikTok任务", Assert.Single(tikTok.Load().QueueItems).Title);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
        public string Path => _directory.FullName;

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            _directory.Delete(recursive: true);
        }
    }
}
