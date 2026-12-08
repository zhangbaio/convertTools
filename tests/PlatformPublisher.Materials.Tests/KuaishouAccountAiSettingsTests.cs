using System.Text;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using Xunit;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouAccountAiSettingsTests
{
    [Fact]
    public void Platform_presets_support_distinct_text_and_image_services_and_account_key_precedence()
    {
        var text = new PlatformAiModelPreset("platform-ai:text", "文本", "https://text.example.test/v1", "platform-text",
            Timeout: 55, ApiKey: "platform-text-key");
        var image = new PlatformAiModelPreset("platform-ai:image", "图片", "https://image.example.test/v1", "platform-image",
            Size: "9:16", Quality: "2K", ApiKey: "platform-image-key");
        var platform = new PlatformAiKeyConfiguration
        {
            TextPresets = [text],
            ImagePresets = [image],
            DefaultTextPresetId = text.Id,
            DefaultImagePresetId = image.Id,
        };
        var settings = KuaishouAccountAiSettings.Apply(MakeDefaults(),
            new() { ImageKeys = { [image.Endpoint] = "account-image-key" } }, platform);

        Assert.Equal("platform-text", settings.AiTextModel);
        Assert.Equal(55, settings.AiTextTimeoutSeconds);
        Assert.Equal("platform-text-key", settings.AiTextApiKey);
        Assert.Equal("doubao", settings.ImageProvider);
        Assert.Equal("9:16", settings.DoubaoImageRatio);
        Assert.Equal("2K", settings.DoubaoImageResolution);
        Assert.Equal("account-image-key", settings.ImageModelApiKey);
    }

    [Fact]
    public void Queue_preflight_requires_fast_account_keys_for_AI_steps_only()
    {
        var defaults = MakeDefaults();
        var ai = KuaishouAccountAiSettings.Apply(defaults, new());
        var issues = MainWindowViewModel.CheckKuaishouAiConfiguration(ai, true, true);
        Assert.Equal(2, issues.Count);
        Assert.Contains(issues, issue => issue.Contains("AI 文本") && issue.Contains("API Key"));
        Assert.Contains(issues, issue => issue.Contains("AI 图片") && issue.Contains("API Key"));
        Assert.Empty(MainWindowViewModel.CheckKuaishouAiConfiguration(ai, false, false));

        var own = KuaishouAccountAiSettings.Apply(defaults, new()
        {
            TextKeys = { [defaults.AiTextEndpoint] = "own-text-key" },
            ImageKeys = { [defaults.ImageModelEndpoint] = "own-image-key" },
        });
        Assert.Empty(MainWindowViewModel.CheckKuaishouAiConfiguration(own, true, true));
        Assert.Equal("own-text-key", own.AiTextApiKey);
        Assert.Equal("own-image-key", own.ImageModelApiKey);
    }

    [Fact]
    public void Poster_text_requirement_depends_on_title_verification_and_poster_mode()
    {
        var ai = MakeDefaults();
        ai.PosterTitleVerifyEnabled = true;
        ai.AiTextApiKey = "";
        Assert.Empty(MainWindowViewModel.CheckKuaishouAiConfiguration(ai, false, true));
        ai.PosterMode = ClientSettingsDefaults.PosterModeDirect;
        Assert.Single(MainWindowViewModel.CheckKuaishouAiConfiguration(ai, false, true));
        ai.PosterTitleVerifyEnabled = false;
        Assert.Empty(MainWindowViewModel.CheckKuaishouAiConfiguration(ai, false, true));
    }

    [Fact]
    public void Preflight_and_runner_share_the_completed_step_decision()
    {
        var job = new PublishJob();
        job.StepStates["rewrite"] = new() { Status = PublishJobStepStatus.Succeeded };
        job.StepStates["download"] = new() { Status = PublishJobStepStatus.Succeeded };
        Assert.True(MainWindowViewModel.IsPreparedKuaishouStep(job, null, "rewrite", "rewrite_info"));
        Assert.False(MainWindowViewModel.IsPreparedKuaishouStep(job, null, "download", "download"));
        Assert.False(MainWindowViewModel.IsPreparedKuaishouStep(job, null, "auto-fill-info", "auto_fill_info"));
    }

    [Fact]
    public void Retrying_failed_publish_info_preserves_completed_download_with_episodes()
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-resume-");
        try
        {
            var project = root.CreateSubdirectory("source");
            File.WriteAllText(Path.Combine(project.FullName, ".weixin-channel-download-state.json"),
                """{"ok":true,"episode_mappings":[{"episode":1}]}""");
            var video = Path.Combine(project.FullName, "1.mp4");
            File.WriteAllBytes(video, [1, 2, 3]);
            var job = new PublishJob();
            job.StepStates["download"] = new() { Status = PublishJobStepStatus.Succeeded };
            job.StepStates["rewrite"] = new() { Status = PublishJobStepStatus.Failed };
            job.StepStates["auto-fill-info"] = new() { Status = PublishJobStepStatus.Failed };
            var artifacts = KuaishouArtifactColumnStatusReader.Read(project.FullName, enterprise: true);

            Assert.True(MainWindowViewModel.IsPreparedKuaishouStep(job, artifacts, "download", "download"));
            Assert.False(MainWindowViewModel.IsPreparedKuaishouStep(job, artifacts, "rewrite", "rewrite_info"));
            Assert.False(MainWindowViewModel.IsPreparedKuaishouStep(job, artifacts, "auto-fill-info", "auto_fill_info"));
            File.Delete(video);
            Assert.False(MainWindowViewModel.IsPreparedKuaishouStep(job,
                KuaishouArtifactColumnStatusReader.Read(project.FullName, enterprise: true), "download", "download"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExistingAccountsInheritModelParametersAndPromptsWithoutKeys()
    {
        var defaults = MakeDefaults();
        var settings = KuaishouAccountAiSettings.Apply(defaults, new());

        Assert.Equal(defaults.AiTextModel, settings.AiTextModel);
        Assert.Empty(settings.AiTextApiKey);
        Assert.Empty(settings.ImageModelApiKey);
        Assert.Empty(settings.OfoxImage2ApiKey);
        Assert.Equal("system-text-key", defaults.AiTextApiKey);
        Assert.Equal("system-image-key", defaults.ImageModelApiKey);
        Assert.Equal("system-ofox-key", defaults.OfoxImage2ApiKey);
        Assert.Equal(defaults.PosterMode, settings.PosterMode);
        Assert.Equal(defaults.KuaishouPublishInfoPrompt, ClientSettingsPolicy.ResolveKuaishouPublishInfoPrompt(settings));
        Assert.Equal(defaults.KuaishouPosterHorizontalErasePrompt,
            ClientSettingsPolicy.ResolveKuaishouPosterPrompt(settings, true, settings.PosterMode));
    }

    [Fact]
    public void Retired_account_image_preset_uses_the_doubao_default_and_its_matching_key()
    {
        var defaults = MakeDefaults();
        defaults.ImageProvider = "ofox_image2";
        const string oldEndpoint = "https://ofox.example/v1";
        var options = new KuaishouAccountAiOptions()
        {
            ImagePresetId = "old-openai",
            ImagePresets = [new("old-openai", "旧图片", oldEndpoint, "image2", "ofox_image2", "auto", "medium")],
            ImageKeys = { [oldEndpoint] = "old-image-key", [defaults.ImageModelEndpoint] = "doubao-key" },
        };

        var result = KuaishouAccountAiSettings.Apply(defaults, options);

        Assert.Equal("doubao", result.ImageProvider);
        Assert.Equal(defaults.ImageModelEndpoint, result.ImageModelEndpoint);
        Assert.Equal(defaults.ImageModelId, result.ImageModelId);
        Assert.Equal("doubao-key", result.ImageModelApiKey);
        Assert.Empty(result.OfoxImage2ApiKey);
    }

    [Fact]
    public void QueuePreflightInheritsLegacySystemKeyBeforeCatalogIsSaved()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var encryptionKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var defaults = MakeDefaults();
        defaults.ImageModelEndpoint = "https://system.example/images";
        var legacyTikTok = defaults.Clone();
        legacyTikTok.AiTextApiKey = "fixture-legacy-system-key";
        legacyTikTok.ImageModelApiKey = "";
        var store = new PlatformAiDefaultsStore(new MemoryBlobs(), OperatingSystem.IsMacOS()
            ? new MacKeychainDataProtector(_ => encryptionKey.ToArray()) : new WindowsDataProtector(),
            () => legacyTikTok, () => defaults);

        var platform = store.Load(PlatformAiTarget.Kuaishou);
        var effective = KuaishouAccountAiSettings.Apply(defaults, new(), platform);
        Assert.Null(store.LoadShared());
        Assert.Equal("fixture-legacy-system-key", effective.AiTextApiKey);
        Assert.Equal("fixture-legacy-system-key", effective.ImageModelApiKey);
        Assert.Empty(MainWindowViewModel.CheckKuaishouAiConfiguration(effective, text: true, poster: true));
        Assert.Empty(platform!.Resolve("https://other-service.example/v1"));

        var catalog = SharedPlatformAiModels.FromLegacy(legacyTikTok, null, defaults, null);
        store.SaveShared(catalog with { ServiceKeys = [] });
        effective = KuaishouAccountAiSettings.Apply(defaults, new(), store.Load(PlatformAiTarget.Kuaishou));
        Assert.Empty(effective.AiTextApiKey);
        Assert.Empty(effective.ImageModelApiKey);
    }

    [Fact]
    public void LegacyPlatformKeysStaySeparateUntilTheSharedCatalogIsSaved()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var encryptionKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var defaults = MakeDefaults();
        var store = new PlatformAiDefaultsStore(new MemoryBlobs(), OperatingSystem.IsMacOS()
            ? new MacKeychainDataProtector(_ => encryptionKey.ToArray()) : new WindowsDataProtector());
        var tikTok = new PlatformAiKeyConfiguration(
            PlatformAiServiceKey.Create(defaults.AiTextEndpoint, "fixture-tiktok-key"));
        var kuaishou = new PlatformAiKeyConfiguration(
            PlatformAiServiceKey.Create(defaults.AiTextEndpoint, "fixture-kuaishou-key"))
        {
            TextPresets =
            [
                new("platform-ai:kuaishou-text", "快手文本", defaults.AiTextEndpoint, defaults.AiTextModel,
                    ApiKey: "fixture-kuaishou-preset-key"),
            ],
        };
        store.Save(PlatformAiTarget.TikTok, tikTok);
        store.Save(PlatformAiTarget.Kuaishou, kuaishou);

        Assert.Null(store.LoadShared());
        Assert.Equal("fixture-tiktok-key", store.Load(PlatformAiTarget.TikTok)!.Resolve(defaults.AiTextEndpoint));
        var runtime = store.Load(PlatformAiTarget.Kuaishou)!;
        Assert.Equal("fixture-kuaishou-key", KuaishouAccountAiSettings.Apply(defaults, new(), runtime).AiTextApiKey);
        Assert.Equal("fixture-kuaishou-preset-key", runtime.Resolve(defaults.AiTextEndpoint,
            runtime.FindText("platform-ai:kuaishou-text")));

        var catalog = SharedPlatformAiModels.FromLegacy(defaults, tikTok, defaults, kuaishou);
        store.SaveShared(catalog with
        {
            ServiceKeys = [PlatformAiServiceKey.Create(defaults.AiTextEndpoint, "fixture-confirmed-shared-key")!],
        });
        Assert.Equal("fixture-confirmed-shared-key", store.Load(PlatformAiTarget.TikTok)!.Resolve(defaults.AiTextEndpoint));
        Assert.Equal("fixture-confirmed-shared-key", store.Load(PlatformAiTarget.Kuaishou)!.Resolve(defaults.AiTextEndpoint));
    }

    [Fact]
    public void Shared_catalog_encrypts_one_key_for_both_platforms()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var blobs = new MemoryBlobs();
        var encryptionKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var store = new PlatformAiDefaultsStore(blobs, OperatingSystem.IsMacOS()
            ? new MacKeychainDataProtector(_ => encryptionKey.ToArray()) : new WindowsDataProtector());
        var model = new PlatformAiModelPreset(SharedPlatformAiModels.SystemTextId, "系统默认",
            "https://shared.example.test/v1", "shared-text");
        var image = new PlatformAiModelPreset(SharedPlatformAiModels.SystemImageId, "系统默认",
            "https://shared.example.test/images", "shared-image");
        store.SaveShared(new([new(model)], [new(image)], model.Id, image.Id)
        {
            ServiceKeys = [PlatformAiServiceKey.Create(model.Endpoint, "test-only-shared-key")!],
        });

        const string identity = "platform.ai.models.shared";
        var encrypted = Assert.IsType<byte[]>(blobs.Load(identity, identity));
        var content = Encoding.UTF8.GetString(encrypted);
        Assert.DoesNotContain("test-only-shared-key", content);
        Assert.False(blobs.Contains("platform.ai.defaults.tiktok"));
        Assert.False(blobs.Contains("platform.ai.defaults.kuaishou"));

        var tikTok = store.Load(PlatformAiTarget.TikTok)!;
        var kuaishou = store.Load(PlatformAiTarget.Kuaishou)!;
        var applied = KuaishouAccountAiSettings.Apply(MakeDefaults(), new(), kuaishou);
        Assert.Equal(tikTok.FindText(null)!.Model, applied.AiTextModel);
        Assert.Equal(tikTok.FindDoubaoImage(null)!.Model, applied.ImageModelId);
        Assert.Equal("test-only-shared-key", tikTok.Resolve(model.Endpoint));
        Assert.Equal("test-only-shared-key", applied.AiTextApiKey);
        Assert.Equal("test-only-shared-key", applied.ImageModelApiKey);
    }

    [Fact]
    public void AccountPresetsAndKeysAreIsolatedAndOnlyUsedAtTheirConfiguredAddresses()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var blobs = new MemoryBlobs();
        var testKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var store = new KuaishouAccountAiStore(blobs, OperatingSystem.IsMacOS()
            ? new MacKeychainDataProtector(_ => testKey.ToArray()) : new WindowsDataProtector());
        var defaults = MakeDefaults();
        const string customText = "https://test.example/v1";
        const string customImage = "https://images.example/v1";
        var a = new KuaishouAccountAiOptions
        {
            TextPresetId = "a",
            TextPresets = [new("a", "文本 A", customText + "/", "text-a", 46)],
            TextKeys = { [customText] = "private-text-key-a" },
            ImagePresetId = "a",
            ImagePresets = [new("a", "图片 A", customImage, "image-a", "doubao", "9:16", "2K")],
            ImageKeys = { [customImage] = "private-image-key-a" },
            PublishPrompt = "账号 A 发布提示词",
            PosterMode = ClientSettingsDefaults.PosterModeDirect,
            VerticalDirectPrompt = "竖屏 A",
            HorizontalDirectPrompt = "横屏 A",
            HorizontalErasePrompt = "横屏去字 A",
        };
        var b = a with
        {
            TextPresets = [new("a", "文本 B", customText + "/other", "text-b", 62)],
            ImagePresets = [new("a", "图片 B", customImage + "/other", "image-b", "doubao", "3:4", "2K")],
            PosterMode = ClientSettingsDefaults.PosterModeEraseFixedTitle,
            HorizontalErasePrompt = "横屏去字 B",
        };
        store.Save("account-a", a);
        store.Save("account-b", b);

        Assert.DoesNotContain("private-text-key-a", Encoding.UTF8.GetString(blobs.Load("kuaishou.ai.account.account-a", "account-a")!));
        var settingsA = KuaishouAccountAiSettings.Apply(defaults, store.Load("account-a"));
        var settingsB = KuaishouAccountAiSettings.Apply(defaults, store.Load("account-b"));
        Assert.Equal("text-a", settingsA.AiTextModel);
        Assert.Equal(46, settingsA.AiTextTimeoutSeconds);
        Assert.Equal("private-text-key-a", settingsA.AiTextApiKey);
        Assert.Equal("private-image-key-a", settingsA.ImageModelApiKey);
        Assert.Equal("text-b", settingsB.AiTextModel);
        Assert.Empty(settingsB.AiTextApiKey);
        Assert.Empty(settingsB.ImageModelApiKey);
        Assert.Equal("账号 A 发布提示词", ClientSettingsPolicy.ResolveKuaishouPublishInfoPrompt(settingsA));
        Assert.Equal("竖屏 A", ClientSettingsPolicy.ResolveKuaishouPosterPrompt(settingsA, false, settingsA.PosterMode));
        Assert.Equal("横屏 A", ClientSettingsPolicy.ResolveKuaishouPosterPrompt(settingsA, true, settingsA.PosterMode));
        Assert.Equal("横屏去字 B", ClientSettingsPolicy.ResolveKuaishouPosterPrompt(settingsB, true, settingsB.PosterMode));
        Assert.Empty(store.Load("other-account").TextPresets);
        Assert.Equal("system-text", defaults.AiTextModel);
    }

    private static ClientSettings MakeDefaults() => new()
    {
        AiTextEndpoint = "https://system.example/v1",
        AiTextModel = "system-text",
        AiTextApiKey = "system-text-key",
        ImageProvider = "doubao",
        ImageModelEndpoint = "https://image-system.example/v1",
        ImageModelApiKey = "system-image-key",
        OfoxImage2ApiKey = "system-ofox-key",
        KuaishouPublishInfoPrompt = "本机发布信息提示词",
        PosterMode = ClientSettingsDefaults.PosterModeEraseFixedTitle,
        KuaishouPosterHorizontalErasePrompt = "本机横屏去字提示词",
    };

    private sealed class MemoryBlobs : ISecureBlobStore
    {
        private readonly Dictionary<string, (string Identity, byte[] Value)> _entries = [];
        public bool Contains(string key) => _entries.ContainsKey(key);
        public byte[]? Load(string key, string identity) =>
            _entries.TryGetValue(key, out var item) && item.Identity == identity ? item.Value : null;
        public void Save(string key, string identity, byte[] encryptedBlob, string encryptionKind = "dpapi-current-user") =>
            _entries[key] = (identity, encryptedBlob);
        public void Delete(string key) => _entries.Remove(key);
    }
}
