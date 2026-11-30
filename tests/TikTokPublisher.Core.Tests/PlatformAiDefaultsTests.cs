using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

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
        Assert.Empty(keys.Resolve("https://images.example.test/v4/image"));
        var onlyLegacyKey = keys with { Primary = null };
        Assert.Equal("secondary-key", onlyLegacyKey.Resolve("https://images.example.test/v4/image"));
        Assert.Empty(keys.Resolve("http://model.example.test"));
        Assert.Empty(keys.Resolve("https://model.example.test:444"));
        Assert.Empty(keys.Resolve("https://model.example.test.other.test"));
        Assert.Empty(keys.Resolve("https://user@model.example.test"));
    }

    [Fact]
    public async Task Editing_the_system_defaults_saves_one_key_per_address_for_both_platforms()
    {
        var previousRoot = AppPaths.DataRootOverride;
        var root = Directory.CreateTempSubdirectory("save-shared-ai-models-");
        AppPaths.DataRootOverride = root.FullName;
        try
        {
            var tikTok = new TikTokClientSettingsRepository(Path.Combine(root.FullName, "tiktok.db"));
            var kuaishou = new TikTokClientSettingsRepository(Path.Combine(root.FullName, "kuaishou.db"));
            var store = new MemoryDefaults();
            var vm = new SystemSettingsViewModel(settingsRepository: tikTok,
                kuaishouConcurrencyRepository: kuaishou, platformAiDefaultsStore: store);
            vm.Load();
            var editor = Assert.IsType<PlatformAiKeySettingsViewModel>(vm.PlatformAiKeys);
            Assert.Equal("系统默认", editor.SelectedTextPreset!.Name);
            Assert.Equal("系统默认", editor.SelectedImagePreset!.Name);

            var original = editor.SelectedTextPreset;
            var text = new SharedPlatformAiPreset(original.Model with
            {
                Endpoint = "https://shared.example.test/v1", Model = "shared-text",
            });
            var image = editor.SelectedImagePreset with
            {
                Model = editor.SelectedImagePreset.Model with
                {
                    Endpoint = "https://shared.example.test/images", Model = "shared-image",
                    Size = "9:16",
                },
            };
            editor.EditPreset(image: false, text);
            editor.EditPreset(image: true, image);
            editor.SetServiceKey(text.Model.Endpoint, "shared-key");
            Assert.Equal("shared-key", editor.FindServiceKey(image.Model.Endpoint));
            Assert.Null(store.LoadShared());
            await vm.SaveSettingsCommand.ExecuteAsync(true);

            Assert.True(vm.LastSaveSucceeded);
            var saved = Assert.IsType<SharedPlatformAiModels>(store.LoadShared());
            Assert.Single(saved.TextPresets);
            Assert.Single(saved.ImagePresets);
            var tt = saved.ForPlatform(PlatformAiTarget.TikTok);
            var ks = saved.ForPlatform(PlatformAiTarget.Kuaishou);
            Assert.Equal("shared-text", tt.FindText(null)!.Model);
            Assert.Equal("shared-text", ks.FindText(null)!.Model);
            Assert.Equal("shared-image", ks.FindDoubaoImage(null)!.Model);
            Assert.Single(saved.ServiceKeys!);
            Assert.Equal("shared-key", tt.Resolve(image.Model.Endpoint, tt.FindDoubaoImage(null)));
            Assert.Equal("shared-key", ks.Resolve(image.Model.Endpoint, ks.FindDoubaoImage(null)));
            Assert.Empty(ks.Resolve("https://foreign.example.test/v1"));

            using var scope = PlatformAiDefaults.UseStoreForTests(store);
            var inherited = TikTokAccountAiSettings.Apply(tikTok.Load(), null);
            Assert.Equal("shared-text", inherited.AiTextModel);
            Assert.Equal("shared-key", inherited.AiTextApiKey);
            Assert.Equal("shared-image", inherited.ImageModelId);
            Assert.Equal("shared-key", inherited.ImageModelApiKey);
            Assert.Equal("9:16", inherited.DoubaoImageRatio);

            editor.SetServiceKey(image.Model.Endpoint, "");
            await vm.SaveSettingsCommand.ExecuteAsync(true);
            Assert.True(vm.LastSaveSucceeded);
            Assert.Empty(store.LoadShared()!.ServiceKeys!);
            Assert.Empty(store.Load(PlatformAiTarget.TikTok)!.Resolve(text.Model.Endpoint));
            Assert.Empty(store.Load(PlatformAiTarget.Kuaishou)!.Resolve(text.Model.Endpoint));
        }
        finally
        {
            AppPaths.DataRootOverride = previousRoot;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Saving_platform_settings_can_persist_a_legacy_key_without_editing_the_presets()
    {
        var previousRoot = AppPaths.DataRootOverride;
        var root = Directory.CreateTempSubdirectory("save-legacy-platform-key-");
        AppPaths.DataRootOverride = root.FullName;
        try
        {
            var tikTok = new ClientSettings { AiTextApiKey = "fixture-imported-key" };
            var store = new MemoryDefaults();
            var editor = new PlatformAiKeySettingsViewModel(store, () => tikTok, () => new ClientSettings());
            editor.Load();

            Assert.Equal("fixture-imported-key", editor.FindServiceKey(editor.SelectedTextPreset!.Model.Endpoint));
            Assert.Null(store.LoadShared());
            editor.Save(Assert.IsType<SharedPlatformAiModels>(editor.PrepareSave()));
            Assert.Equal("fixture-imported-key", store.Load(PlatformAiTarget.Kuaishou)!.Resolve(tikTok.AiTextEndpoint));
            Assert.Null(editor.PrepareSave());
        }
        finally
        {
            AppPaths.DataRootOverride = previousRoot;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Migration_merges_equal_presets_keeps_aliases_and_requires_a_choice_for_conflicting_defaults()
    {
        var shared = new PlatformAiModelPreset("platform-ai:tt", "Text A", "https://text.example.test/v1", "text");
        var same = shared with { Id = "platform-ai:ks", Name = "Text B", ApiKey = "fast-key" };
        var different = shared with { Id = "platform-ai:ks-other", Model = "different" };
        var openAi = new PlatformAiModelPreset("platform-ai:ks-openai", "OpenAI", "https://image.example.test/v1",
            "image2", Provider: "ofox_image2", Size: "auto", Quality: "medium");
        var tikTok = new PlatformAiKeyConfiguration
        {
            TextPresets = [shared with { ApiKey = "tiktok-key" }], DefaultTextPresetId = shared.Id,
        };
        var kuaishou = new PlatformAiKeyConfiguration
        {
            TextPresets = [same, different], DefaultTextPresetId = different.Id,
            ImagePresets = [openAi], DefaultImagePresetId = openAi.Id,
        };

        var legacy = new SharedAiPreset("shared-ai:legacy", SharedAiPresetKind.Text,
            "Legacy shared", shared.Endpoint, shared.Model);
        var migrated = SharedPlatformAiModels.FromLegacy(new(), tikTok, new(), kuaishou, [legacy]);
        Assert.Empty(migrated.DefaultTextPresetId);
        Assert.Equal(SharedPlatformAiModels.SystemImageId, migrated.DefaultImagePresetId);
        Assert.Single(migrated.TextPresets.Where(item => item.Model.Model == "text"));
        var tt = migrated.ForPlatform(PlatformAiTarget.TikTok);
        var ks = migrated.ForPlatform(PlatformAiTarget.Kuaishou);
        Assert.Equal(tt.FindText(shared.Id)!.Id, ks.FindText(same.Id)!.Id);
        Assert.Equal(tt.FindText(legacy.Id)!.Id, ks.FindText(legacy.Id)!.Id);
        Assert.Equal("tiktok-key", tt.Resolve(shared.Endpoint));
        Assert.Equal("tiktok-key", ks.Resolve(same.Endpoint));
        Assert.Single(migrated.ServiceKeys!);
        Assert.Null(tt.FindDoubaoImage(openAi.Id));
        Assert.Null(ks.FindDoubaoImage(openAi.Id));
        Assert.True(tt.IsRetiredImagePreset(openAi.Id));
        Assert.True(ks.IsRetiredImagePreset(openAi.Id));
    }

    [Fact]
    public void Previously_selected_openai_catalog_preset_falls_back_to_the_retained_doubao_model()
    {
        var text = new PlatformAiModelPreset(SharedPlatformAiModels.SystemTextId, "系统默认",
            "https://text.example.test/v1", "text");
        var image = new PlatformAiModelPreset(SharedPlatformAiModels.SystemImageId, "系统默认",
            "https://doubao.example.test/v3", "doubao");
        var retired = new PlatformAiModelPreset("platform-ai:old-openai", "旧模型",
            "https://openai.example.test/v1", "image2", Provider: "openai_image2");
        var catalog = new SharedPlatformAiModels([new(text)],
            [new(image), new(retired) { TikTokLegacyIds = ["platform-ai:old-image-alias"] }],
            text.Id, retired.Id)
        {
            ServiceKeys = [
                PlatformAiServiceKey.Create(image.Endpoint, "doubao-key")!,
                PlatformAiServiceKey.Create(retired.Endpoint, "old-openai-key")!,
            ],
        };
        var previousRoot = AppPaths.DataRootOverride;
        var root = Directory.CreateTempSubdirectory("retired-image-model-");
        AppPaths.DataRootOverride = root.FullName;
        try
        {
            var store = new MemoryDefaults();
            store.SaveShared(catalog);
            using var scope = PlatformAiDefaults.UseStoreForTests(store);
            var defaults = new ClientSettings();
            var account = new TikTokAccountProfile
            {
                Id = "retired-image-account",
                AiOptions = TikTokAccountAiOptions.FromSettings(defaults) with { ImagePresetId = "platform-ai:old-image-alias" },
            };

            var effective = TikTokAccountAiSettings.Apply(defaults, account);
            Assert.Single(catalog.UseDoubaoImages().ImagePresets);
            Assert.Equal("doubao", effective.ImageProvider);
            Assert.Equal(image.Endpoint, effective.ImageModelEndpoint);
            Assert.Equal("doubao-key", effective.ImageModelApiKey);
            Assert.Empty(effective.OfoxImage2ApiKey);
        }
        finally
        {
            AppPaths.DataRootOverride = previousRoot;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Older_catalog_combines_single_keys_and_leaves_distinct_service_addresses_independent()
    {
        var text = new PlatformAiModelPreset(SharedPlatformAiModels.SystemTextId, "系统默认",
            "https://shared.example.test/v1", "text");
        var image = new PlatformAiModelPreset(SharedPlatformAiModels.SystemImageId, "系统默认",
            "https://image.example.test/v1", "image");
        var older = new SharedPlatformAiModels(
            [new(text) { TikTokKey = "old-tiktok-key" }], [new(image) { KuaishouKey = "old-fast-key" }],
            text.Id, image.Id);

        var upgraded = older.UseSharedKeys();
        Assert.Equal(2, upgraded.ServiceKeys!.Length);
        Assert.Null(Assert.Single(upgraded.TextPresets).TikTokKey);
        Assert.Null(Assert.Single(upgraded.ImagePresets).KuaishouKey);
        Assert.Equal("old-tiktok-key", upgraded.ForPlatform(PlatformAiTarget.Kuaishou).Resolve(text.Endpoint));
        Assert.Equal("old-fast-key", upgraded.ForPlatform(PlatformAiTarget.TikTok).Resolve(image.Endpoint));
        Assert.Empty(upgraded.ForPlatform(PlatformAiTarget.TikTok).Resolve("http://shared.example.test/v1"));
    }

    [Fact]
    public void Saving_account_keys_encrypts_new_entries_and_migrates_existing_keys()
    {
        var oldStore = PlatformAiDefaults.Store;
        var oldRoot = AppPaths.DataRootOverride;
        var root = Directory.CreateTempSubdirectory("protected-tiktok-account-keys-");
        PlatformAiDefaults.Store = new MemoryDefaults();
        AppPaths.DataRootOverride = root.FullName;
        try
        {
            var path = Path.Combine(root.FullName, "account-ai-local.json");
            var legacy = new TikTokAccountAiSettings.Keys(new("https://example.test/v1", "legacy-account-key"));
            var edited = new TikTokAccountAiSettings.Keys(Image: new("https://image.example.test/v1", "new-account-key"));
            var oldLibrary = new TikTokAccountAiSettings.Library { AccountKeys = { ["legacy"] = legacy } };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(oldLibrary));

            TikTokAccountAiSettings.Save("edited", edited, [], []);

            Assert.DoesNotContain("legacy-account-key", File.ReadAllText(path));
            Assert.DoesNotContain("new-account-key", File.ReadAllText(path));
            var loaded = TikTokAccountAiSettings.Load();
            Assert.Equal(legacy, loaded.AccountKeys["legacy"]);
            Assert.Equal(edited, loaded.AccountKeys["edited"]);
        }
        finally
        {
            AppPaths.DataRootOverride = oldRoot;
            PlatformAiDefaults.Store = oldStore;
            root.Delete(recursive: true);
        }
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

    private sealed class MemoryDefaults : IPlatformAiDefaultsStore, ITikTokAiKeyProtector
    {
        private readonly Dictionary<PlatformAiTarget, PlatformAiKeyConfiguration> _settings = [];

        private SharedPlatformAiModels? _shared;

        public PlatformAiKeyConfiguration? Load(PlatformAiTarget platform) => _shared?.ForPlatform(platform) ?? _settings.GetValueOrDefault(platform);

        public SharedPlatformAiModels? LoadShared() => _shared;

        public void SaveShared(SharedPlatformAiModels settings) => _shared = settings;

        public void Save(PlatformAiTarget platform, PlatformAiKeyConfiguration settings) => _settings[platform] = settings;

        public byte[] Protect(byte[] data) => data.Select(value => (byte)(value ^ 0xA5)).ToArray();
        public byte[] Unprotect(byte[] data) => Protect(data);
    }
}
