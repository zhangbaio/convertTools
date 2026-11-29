using System.Text;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Persistence;
using PlatformPublisher.Weixin.Publishing;
using ShortDrama.Core.Posters;
using TikTokPublisher.Core.Models;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

public sealed class WeixinSeriesAiSettingsTests
{
    [Fact]
    public void AccountConfigurationKeepsSecretsAndPromptsIsolatedAndKeysBoundToTheirEndpoint()
    {
        var directory = Directory.CreateTempSubdirectory("weixin-series-ai-");
        try
        {
            var database = new PlatformDatabase(Path.Combine(directory.FullName, "app.db"));
            var blobs = new SecureBlobStore(database);
            var accounts = new AccountJsonSettingStore(database);
            var service = new WeixinSeriesAiSettings(blobs, new TestProtector(), database, accounts);
            const string secret = "synthetic-account-key";
            var options = new WeixinSeriesAiOptions
            {
                TextPrompt = "甲账号提示词",
                TextKeys = new() { ["https://model.example/v1"] = secret },
                ImageKeys = new() { ["https://image.example/v1"] = "synthetic-image-key" },
            };
            service.SaveAccountConfiguration("first", options, new() { [WeixinSeriesFields.Producer] = "甲公司" });

            var first = service.Load("first");
            var second = service.Load("second");
            var global = new ClientSettings
            {
                AiTextEndpoint = "https://model.example/v1/",
                AiTextApiKey = "machine-key",
                ImageModelEndpoint = "https://image.example/v1",
                ImageProvider = "doubao",
                DoubaoImageRatio = "9:16",
            };
            Assert.Equal(secret, WeixinSeriesAiSettings.ApplyText(global, first).AiTextApiKey);
            Assert.Equal("machine-key", WeixinSeriesAiSettings.ApplyText(global, second).AiTextApiKey);
            global.AiTextEndpoint = "https://other.example/v1";
            Assert.Equal("machine-key", WeixinSeriesAiSettings.ApplyText(global, first).AiTextApiKey);
            var image = WeixinSeriesAiSettings.ApplyImage(global, first);
            Assert.Equal("synthetic-image-key", image.ImageModelApiKey);
            Assert.Equal("3:4", image.DoubaoImageRatio);
            Assert.Equal(PosterGenerationTemplates.EraseMode, image.PosterMode);
            Assert.Equal("9:16", global.DoubaoImageRatio);
            Assert.Equal("甲账号提示词", first.TextPrompt);
            Assert.Empty(second.TextPrompt);
            Assert.Equal("甲公司", new WeixinSeriesPresetStore(accounts).LoadAccountForm("first")[WeixinSeriesFields.Producer]);
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(blobs.Load("weixin.series-ai.account.first", "first")!));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private sealed class TestProtector : IDataProtector
    {
        public byte[] Protect(byte[] value) => value.Select(item => (byte)(item ^ 0xD3)).ToArray();
        public byte[] Unprotect(byte[] value) => Protect(value);
    }
}
