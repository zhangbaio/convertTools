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
    public void OFox_default_also_requires_the_fast_accounts_key()
    {
        var defaults = MakeDefaults();
        defaults.ImageProvider = "ofox_image2";
        defaults.OfoxImage2Endpoint = "https://ofox.example/v1";
        var empty = KuaishouAccountAiSettings.Apply(defaults, new());
        Assert.Empty(empty.OfoxImage2ApiKey);
        Assert.Empty(empty.ImageModelApiKey);

        var configured = KuaishouAccountAiSettings.Apply(defaults, new()
        {
            ImageKeys = { [defaults.OfoxImage2Endpoint] = "fast-ofox-key" },
        });
        Assert.Equal("fast-ofox-key", configured.OfoxImage2ApiKey);
        Assert.Empty(configured.ImageModelApiKey);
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
            ImagePresets = [new("a", "图片 A", customImage, "image-a", "ofox_image2", "1024x1536", "high")],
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
            ImagePresets = [new("a", "图片 B", customImage + "/other", "image-b", "ofox_image2", "auto", "medium")],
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
        Assert.Equal("private-image-key-a", settingsA.OfoxImage2ApiKey);
        Assert.Equal("text-b", settingsB.AiTextModel);
        Assert.Empty(settingsB.AiTextApiKey);
        Assert.Empty(settingsB.OfoxImage2ApiKey);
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
