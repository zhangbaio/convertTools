using System.Reflection;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Persistence;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

[CollectionDefinition("Shared AI presets data root", DisableParallelization = true)]
public sealed class SharedAiPresetsDataRootCollection { }

[Collection("Shared AI presets data root")]
public sealed class SharedAiPresetsIntegrationTests
{
    [Fact]
    public void Kuaishou_and_TikTok_share_model_parameters_but_use_independent_keys()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temporary = Directory.CreateTempSubdirectory("shared-publisher-ai-");
        var overrideProperty = typeof(AppPaths).GetProperty("DataRootOverride",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = overrideProperty.GetValue(null);
        var previousKeys = PlatformAiDefaults.Store;
        overrideProperty.SetValue(null, temporary.FullName);
        try
        {
            var implementation = typeof(KuaishouAccountAiEditor).Assembly
                .GetType("PlatformPublisher.Desktop.Services.KuaishouAccountAiSettings", throwOnError: true)!;
            var apply = implementation.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic)!;
            var defaults = new ClientSettings { ImageModelApiKey = "legacy-image-key", AiTextApiKey = "legacy-text-key" };
            var text = SharedAiPresetStore.Save(new("", SharedAiPresetKind.Text, "共用文本",
                "https://shared-text.example.test/v3", "shared-doubao"), "text-key");
            var image = SharedAiPresetStore.Save(new("", SharedAiPresetKind.Image, "共用图片",
                "https://shared-image.example.test/v3", "shared-seedream", Ratio: "3:4"), "image-key");
            var kuaishouAccount = new KuaishouAccountAiOptions
            {
                TextPresetId = text.Id,
                ImagePresetId = image.Id,
                PublishPrompt = "快手账号提示词",
            };
            var tikTokAccount = new TikTokAccountProfile
            {
                Id = "different-account",
                AiOptions = TikTokAccountAiOptions.FromSettings(defaults) with
                {
                    TextPresetId = text.Id, ImagePresetId = image.Id, PublishPrompt = "TikTok 账号提示词",
                },
            };
            var kuaishou = (ClientSettings)apply.Invoke(null, [defaults, kuaishouAccount])!;
            var tikTok = TikTokAccountAiSettings.Apply(defaults, tikTokAccount);
            Assert.Equal(tikTok.AiTextModel, kuaishou.AiTextModel);
            Assert.Empty(kuaishou.AiTextApiKey);
            Assert.Equal(tikTok.ImageModelId, kuaishou.ImageModelId);
            Assert.Empty(kuaishou.ImageModelApiKey);
            Assert.Empty(tikTok.AiTextApiKey);
            Assert.Empty(tikTok.ImageModelApiKey);
            Assert.Equal("doubao", kuaishou.ImageProvider);
            Assert.Equal("快手账号提示词", kuaishou.KuaishouPublishInfoPrompt);
            Assert.Equal("TikTok 账号提示词", tikTok.AiPublishInfoPrompt);

            var blobs = new SecureBlobStore(new PlatformDatabase(Path.Combine(temporary.FullName, "platform.db")));
            var platformKeys = new PlatformAiDefaultsStore(blobs, new WindowsDataProtector());
            PlatformAiDefaults.Store = platformKeys;
            platformKeys.Save(PlatformAiTarget.TikTok, new(
                PlatformAiServiceKey.Create(text.Endpoint, "tiktok-text-key"),
                PlatformAiServiceKey.Create(image.Endpoint, "tiktok-image-key")));
            platformKeys.Save(PlatformAiTarget.Kuaishou, new(
                PlatformAiServiceKey.Create(text.Endpoint, "fast-default-text-key"),
                PlatformAiServiceKey.Create(image.Endpoint, "fast-default-image-key")));
            var defaultsForFast = (ClientSettings)apply.Invoke(null, [defaults, kuaishouAccount])!;
            Assert.Equal("fast-default-text-key", defaultsForFast.AiTextApiKey);
            Assert.Equal("fast-default-image-key", defaultsForFast.ImageModelApiKey);

            kuaishouAccount.TextKeys[text.Endpoint] = "fast-text-key";
            kuaishouAccount.ImageKeys[image.Endpoint] = "fast-image-key";
            SharedAiPresetStore.Save(text, "rotated-text-key");
            SharedAiPresetStore.Save(image, "rotated-image-key");
            var refreshed = (ClientSettings)apply.Invoke(null, [defaults, kuaishouAccount])!;
            Assert.Equal("fast-text-key", refreshed.AiTextApiKey);
            Assert.Equal("fast-image-key", refreshed.ImageModelApiKey);
            var refreshedTikTok = TikTokAccountAiSettings.Apply(defaults, tikTokAccount);
            Assert.Equal("tiktok-text-key", refreshedTikTok.AiTextApiKey);
            Assert.Equal("tiktok-image-key", refreshedTikTok.ImageModelApiKey);
            platformKeys.Save(PlatformAiTarget.Kuaishou, new());
            Assert.Equal("tiktok-text-key", TikTokAccountAiSettings.Apply(defaults, tikTokAccount).AiTextApiKey);
            var legacy = (ClientSettings)apply.Invoke(null, [defaults, new KuaishouAccountAiOptions()])!;
            Assert.Empty(legacy.AiTextApiKey);
            Assert.Empty(legacy.ImageModelApiKey);
            Assert.Equal("legacy-text-key", defaults.AiTextApiKey);
            Assert.Equal("legacy-image-key", defaults.ImageModelApiKey);
        }
        finally
        {
            PlatformAiDefaults.Store = previousKeys;
            overrideProperty.SetValue(null, previous);
            temporary.Delete(recursive: true);
        }
    }
}
