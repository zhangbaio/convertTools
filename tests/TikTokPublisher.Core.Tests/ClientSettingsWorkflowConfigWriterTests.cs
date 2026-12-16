using System.Text.Json;
using FluentAssertions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class ClientSettingsWorkflowConfigWriterTests
{
    [Theory]
    [InlineData("low")]
    [InlineData("high")]
    [InlineData("medium")]
    public void WriteTempConfig_uses_fixed_title_temperature_for_existing_account_settings(string savedRandomness)
    {
        var oldJson = JsonSerializer.Serialize(new { tiktokAiNewTitleRandomness = savedRandomness });
        var account = JsonSerializer.Deserialize<TikTokAccountProfile>(
            oldJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(savedRandomness, account.TiktokAiNewTitleRandomness);

        var path = ClientSettingsWorkflowConfigWriter.WriteTempConfig(new ClientSettings(), account);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(0.75, document.RootElement.GetProperty("AiNewTitleTemperature").GetDouble());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task WriteTempConfig_creates_unique_files_without_cross_account_overwrites()
    {
        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 64)
            .Select(index => Task.Run(() =>
            {
                gate.Wait();
                var settings = new ClientSettings
                {
                    AiTextModel = $"model-{index}",
                    TiktokRoleReferenceSelectionMode = index % 2 == 0 ? "local" : "ai_full_review",
                    TiktokRoleReferenceAiFallbackEnabled = index % 3 != 0,
                    TiktokRoleVectorViewMode = index % 2 == 0 ? "multi_angle" : "single",
                    PosterTitleVerifyAiRetryCount = index % 4,
                    FrameExtractEpisodeIndex = index + 1,
                    FrameExtractTime = index + 1.5,
                    FrameExtractNeighborOffsetsSeconds = $"{index + 1},{index + 2}",
                    FrameExtractFallbackPercents = $"{index + 10},{index + 20}",
                };
                var account = new TikTokAccountProfile
                {
                    Id = $"account-{index}",
                    TiktokAiRewriteSynopsis = index % 2 == 0,
                };
                var path = ClientSettingsWorkflowConfigWriter.WriteTempConfig(settings, account);
                return (Index: index, Path: path);
            }))
            .ToArray();

        gate.Set();
        var results = await Task.WhenAll(tasks);

        try
        {
            results.Select(result => result.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Should().HaveCount(results.Length);

            foreach (var result in results)
            {
                using var document = JsonDocument.Parse(File.ReadAllText(result.Path));
                document.RootElement.GetProperty("AiTextModel").GetString().Should().Be($"model-{result.Index}");
                document.RootElement.GetProperty("TiktokRoleReferenceSelectionMode").GetString()
                    .Should().Be(result.Index % 2 == 0 ? "local" : "ai_full_review");
                document.RootElement.GetProperty("TiktokRoleReferenceAiFallbackEnabled").GetBoolean()
                    .Should().Be(result.Index % 3 != 0);
                document.RootElement.GetProperty("TiktokRoleVectorViewMode").GetString()
                    .Should().Be(result.Index % 2 == 0 ? "multi_angle" : "single");
                document.RootElement.GetProperty("AiRewriteSynopsis").GetBoolean().Should().Be(result.Index % 2 == 0);
                document.RootElement.GetProperty("PosterTitleVerifyAiRetryCount").GetInt32()
                    .Should().Be(result.Index % 4);
                document.RootElement.GetProperty("FrameExtractEpisodeIndex").GetInt32().Should().Be(result.Index + 1);
                document.RootElement.GetProperty("FrameExtractTime").GetDouble().Should().Be(result.Index + 1.5);
                document.RootElement.GetProperty("FrameExtractNeighborOffsetsSeconds").GetString()
                    .Should().Be($"{result.Index + 1},{result.Index + 2}");
                document.RootElement.GetProperty("FrameExtractFallbackPercents").GetString()
                    .Should().Be($"{result.Index + 10},{result.Index + 20}");
                document.RootElement.GetProperty("PosterLayoutRequestMode").GetString()
                    .Should().Be(ClientSettingsDefaults.PosterLayoutRequestMode);
            }
        }
        finally
        {
            foreach (var result in results)
            {
                try { File.Delete(result.Path); }
                catch { /* best-effort test cleanup */ }
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void WriteTempConfig_writes_single_publish_info_prompt_with_system_genre_count(int legacyGenreCount)
    {
        var path = ClientSettingsWorkflowConfigWriter.WriteTempConfig(
            new ClientSettings { AiPublishInfoPrompt = "合并提示词" },
            new TikTokAccountProfile { TiktokGenreCount = legacyGenreCount, TiktokTargetAudienceMode = "female" });
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            root.GetProperty("AiTextSystemPrompt").GetString().Should().Be("合并提示词");
            root.GetProperty("AiPublishInfoMode").GetBoolean().Should().BeTrue();
            root.GetProperty("AiPublishThemeCount").GetInt32().Should().Be(3);
            root.GetProperty("AiPublishAskAudience").GetBoolean().Should().BeFalse();
            root.GetProperty("AiPublishThemeOptions").GetString().Should().Contain("|");
            root.TryGetProperty("AiTextBatchPrompt", out _).Should().BeFalse();
            root.TryGetProperty("AiTextRetryPrompt", out _).Should().BeFalse();
            root.TryGetProperty("AiSynopsisTemperature", out _).Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolvePublishInfoPrompt_migrates_only_a_customized_legacy_prompt()
    {
        ClientSettingsStore.ResolvePublishInfoPrompt(new ClientSettings())
            .Should().Be(ClientSettingsDefaults.AiPublishInfoPrompt);
        ClientSettingsStore.ResolvePublishInfoPrompt(new ClientSettings { AiFullInfoSystemPrompt = "我改过的提示词" })
            .Should().Be("我改过的提示词");
        ClientSettingsStore.ResolvePublishInfoPrompt(new ClientSettings
            {
                AiPublishInfoPrompt = "新提示词",
                AiFullInfoSystemPrompt = "我改过的提示词",
            })
            .Should().Be("新提示词");
    }

    [Fact]
    public void WriteTempConfig_maps_single_poster_agent_prompt_to_workflow_prompts()
    {
        var path = ClientSettingsWorkflowConfigWriter.WriteTempConfig(new ClientSettings
        {
            PosterAgentDirectPrompt = "重新设计海报",
            PosterAgentErasePrompt = "只清除文字",
            PosterLayoutDetectPrompt = "旧布局提示",
        });
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            const string direct = "重新设计海报\n海报标题：{title}";
            root.GetProperty("PosterGenerationPrompt").GetString().Should().Be(direct);
            root.GetProperty("PosterInpaintPrompt").GetString().Should().Be(direct);
            root.GetProperty("PosterGenerationSafeRetryPrompt").GetString()
                .Should().Be(ClientSettingsDefaults.PosterAgentSafeRetryPrefix + direct);
            root.GetProperty("PosterInpaintSafeRetryPrompt").GetString()
                .Should().Be(ClientSettingsDefaults.PosterAgentSafeRetryPrefix + direct);
            root.GetProperty("PosterAllTextErasePrompt").GetString().Should().Be("只清除文字");
            root.GetProperty("PosterLayoutDetectPrompt").GetString()
                .Should().Be(ClientSettingsDefaults.PosterLayoutDetectPrompt);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WriteTempConfig_keeps_title_placeholder_in_default_poster_prompt()
    {
        var path = ClientSettingsWorkflowConfigWriter.WriteTempConfig(new ClientSettings());
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            root.GetProperty("PosterGenerationPrompt").GetString()
                .Should().Be(ClientSettingsDefaults.PosterAgentDirectPrompt);
            root.GetProperty("PosterAllTextErasePrompt").GetString()
                .Should().Be(ClientSettingsDefaults.PosterAgentErasePrompt);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ResolveKuaishouPublishInfoPrompt_uses_default_until_customized()
    {
        ClientSettingsStore.ResolveKuaishouPublishInfoPrompt(new ClientSettings())
            .Should().Be(ClientSettingsDefaults.KuaishouPublishInfoPrompt);
        ClientSettingsStore.ResolveKuaishouPublishInfoPrompt(new ClientSettings { AiFullInfoSystemPrompt = "我改过的快手提示词" })
            .Should().Be("我改过的快手提示词");
        ClientSettingsStore.ResolveKuaishouPublishInfoPrompt(new ClientSettings
            {
                KuaishouPublishInfoPrompt = "新的快手提示词",
                AiFullInfoSystemPrompt = "我改过的快手提示词",
            })
            .Should().Be("新的快手提示词");
        ClientSettingsStore.ResolveKuaishouPublishInfoPrompt(new ClientSettings
            {
                KuaishouPublishInfoPrompt = ClientSettingsDefaults.KuaishouPublishInfoPromptPrevious,
            })
            .Should().Be(ClientSettingsDefaults.KuaishouPublishInfoPrompt);
        ClientSettingsStore.ResolveKuaishouPublishInfoPrompt(new ClientSettings
            {
                KuaishouPublishInfoPrompt = ClientSettingsDefaults.KuaishouPublishInfoPromptBeforeStrictValidation
                    .Replace("\r\n", "\n", StringComparison.Ordinal),
            })
            .Should().Be(ClientSettingsDefaults.KuaishouPublishInfoPrompt);
        var previous = ClientSettingsDefaults.KuaishouPublishInfoPrompt
            .Replace("不得与原剧名相同，可与新剧名相同。", "不得与原剧名或新剧名相同。", StringComparison.Ordinal)
            .ReplaceLineEndings("\r\n");
        ClientSettingsStore.ResolveKuaishouPublishInfoPrompt(new ClientSettings
            {
                KuaishouPublishInfoPrompt = previous,
            })
            .Should().Be(ClientSettingsDefaults.KuaishouPublishInfoPrompt);
    }

    [Fact]
    public void WriteTempConfig_forces_standard_poster_layout_mode()
    {
        var path = ClientSettingsWorkflowConfigWriter.WriteTempConfig(new ClientSettings
        {
            PosterLayoutRequestMode = "FAST",
        });
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            document.RootElement.GetProperty("PosterLayoutRequestMode").GetString()
                .Should().Be(ClientSettingsDefaults.PosterLayoutRequestMode);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
