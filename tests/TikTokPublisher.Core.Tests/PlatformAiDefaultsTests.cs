using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

[Collection("Account AI data root")]
public sealed class PlatformAiDefaultsTests
{
    [Fact]
    public void Platform_default_matches_text_and_image_on_the_same_origin()
    {
        var keys = new PlatformAiKeyConfiguration(
            PlatformAiServiceKey.Create("https://MODEL.example.test:443/v3", "platform-key"),
            PlatformAiServiceKey.Create("https://images.example.test/v1", "secondary-key"));

        Assert.Equal("platform-key", keys.Resolve("https://model.example.test/images"));
        Assert.Equal("secondary-key", keys.Resolve("https://images.example.test/v4/image"));
        Assert.Empty(keys.Resolve("http://model.example.test"));
        Assert.Empty(keys.Resolve("https://model.example.test:444"));
        Assert.Empty(keys.Resolve("https://model.example.test.other.test"));
        Assert.Empty(keys.Resolve("https://user@model.example.test"));
    }

    [Fact]
    public void TikTok_accounts_inherit_the_default_with_an_endpoint_bound_override()
    {
        var previousRoot = AppPaths.DataRootOverride;
        var root = Directory.CreateTempSubdirectory("platform-ai-defaults-");
        AppPaths.DataRootOverride = root.FullName;
        try
        {
            var defaults = new ClientSettings
            {
                AiTextEndpoint = "https://model.example.test/v3",
                ImageModelEndpoint = "https://model.example.test/images",
                AiTextApiKey = "legacy",
            };
            var store = new MemoryDefaults();
            using var scope = PlatformAiDefaults.UseStoreForTests(store);
            store.Save(PlatformAiTarget.Kuaishou,
                new(PlatformAiServiceKey.Create(defaults.AiTextEndpoint, "kuaishou")));
            Assert.Equal("legacy", TikTokAccountAiSettings.Apply(defaults, null).AiTextApiKey);

            store.Save(PlatformAiTarget.TikTok,
                new(PlatformAiServiceKey.Create(defaults.AiTextEndpoint, "tiktok")));
            var account = new TikTokAccountProfile
            {
                Id = "has-override",
                AiOptions = TikTokAccountAiOptions.FromSettings(defaults),
            };
            TikTokAccountAiSettings.Save(account.Id, new(new(defaults.AiTextEndpoint, "own-key")), [], []);
            Assert.Equal("own-key", TikTokAccountAiSettings.Apply(defaults, account).AiTextApiKey);
            Assert.Equal("tiktok", TikTokAccountAiSettings.Apply(defaults, account).ImageModelApiKey);
            Assert.Equal("tiktok", TikTokAccountAiSettings.Apply(defaults, new TikTokAccountProfile()).AiTextApiKey);

            TikTokAccountAiSettings.Save(account.Id, new(new(defaults.AiTextEndpoint, "")), [], []);
            Assert.Equal("tiktok", TikTokAccountAiSettings.Apply(defaults, account).AiTextApiKey);
            store.Save(PlatformAiTarget.TikTok, new());
            Assert.Empty(TikTokAccountAiSettings.Apply(defaults, account).AiTextApiKey);
            Assert.Empty(TikTokAccountAiSettings.Apply(defaults, null).AiTextApiKey);
        }
        finally
        {
            AppPaths.DataRootOverride = previousRoot;
            root.Delete(recursive: true);
        }
    }

    private sealed class MemoryDefaults : IPlatformAiDefaultsStore
    {
        private readonly Dictionary<PlatformAiTarget, PlatformAiKeyConfiguration> _settings = [];

        public PlatformAiKeyConfiguration? Load(PlatformAiTarget platform) => _settings.GetValueOrDefault(platform);

        public void Save(PlatformAiTarget platform, PlatformAiKeyConfiguration settings) => _settings[platform] = settings;
    }
}
