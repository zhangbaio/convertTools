using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class KuaishouDramaSourceTests
{
    [Fact]
    public void Kuaishou_uses_the_saved_domestic_chain_when_TikTok_selects_an_overseas_account()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kuaishou-drama-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var yunfanDatabase = new PlatformDatabase(Path.Combine(directory, "yunfan.db"));
            var tikTokDatabase = Path.Combine(directory, "tiktok.db");
            var settings = new ClientSettings
            {
                DramaSourceChain = "playlet",
                OverseasDramaSourceChain = "dramabox",
            };
            var yunfanSettings = new YunfanClientSettingsRepository(yunfanDatabase);
            yunfanSettings.Save(settings.Clone());
            ClientSettingsStore.Save(settings.Clone(), tikTokDatabase);
            var kuaishou = new YunfanDramaSettingsProvider(yunfanSettings);
            var tikTok = new ClientSettingsDramaSettingsProvider(settings, tikTokDatabase);
            tikTok.Replace(VisibleDramaSource.SettingsFor(settings, TikTokAccountProfile.DramaMarketOverseas));

            Assert.Equal("dramabox", tikTok.Get().DramaSourceChain);
            Assert.Equal("playlet", kuaishou.Get().DramaSourceChain);
            Assert.Equal("playlet", DramaSourceConfigurationValidator.Check(kuaishou.LoadClientSettings()).Source);
            settings.DramaSourceChain = "hongguoapp";
            yunfanSettings.Save(settings);
            kuaishou.SavePikachuDeviceId("test-device");

            Assert.Equal("hongguoapp", kuaishou.Get().DramaSourceChain);
            Assert.Equal("dramabox", tikTok.Get().DramaSourceChain);
            Assert.Equal("TEST-DEVICE", yunfanSettings.Load().PikachuDeviceId);
            Assert.Equal("playlet", ClientSettingsStore.Load(tikTokDatabase).DramaSourceChain);
            Assert.Empty(ClientSettingsStore.Load(tikTokDatabase).PikachuDeviceId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Embedded_kuaishou_uses_the_selected_domestic_chain()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kuaishou-host-chain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var yunfanDatabase = new PlatformDatabase(Path.Combine(directory, "yunfan.db"));
            var tikTokDatabase = Path.Combine(directory, "tiktok.db");
            var yunfanSettings = new YunfanClientSettingsRepository(yunfanDatabase);
            yunfanSettings.Save(new ClientSettings
            {
                DramaSourceChain = "playlet",
                OverseasDramaSourceChain = "dramabox",
            });
            ClientSettingsStore.Save(new ClientSettings
            {
                DramaSourceChain = "hongguoapp",
                OverseasDramaSourceChain = "dramabox",
                HongguoAppDeviceId = "device-1",
            }, tikTokDatabase);
            var host = new TikTokClientSettingsRepository(tikTokDatabase);
            var kuaishou = new YunfanDramaSettingsProvider(host, pinDomesticChain: true);

            Assert.Equal("hongguoapp", kuaishou.Get().DramaSourceChain);
            Assert.Equal("hongguoapp", kuaishou.LoadClientSettings().DramaSourceChain);
            Assert.Equal("device-1", kuaishou.Get().HongguoAppDeviceId);
            Assert.Equal("playlet", yunfanSettings.Load().DramaSourceChain);

            kuaishou.SaveHongguoAppPlaybackIdentity("device-2", "install-2");
            Assert.Equal("device-2", ClientSettingsStore.Load(tikTokDatabase).HongguoAppDeviceId);
            Assert.Equal("install-2", ClientSettingsStore.Load(tikTokDatabase).HongguoAppInstallId);
            Assert.Empty(yunfanSettings.Load().HongguoAppDeviceId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}
