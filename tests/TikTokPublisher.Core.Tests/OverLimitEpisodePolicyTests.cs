using System.Text.Json;
using FluentAssertions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class OverLimitEpisodePolicyTests
{
    [Fact]
    public void Episode_bounds_default_for_existing_settings_and_round_trip_through_platform_settings()
    {
        var raw = new System.Text.Json.Nodes.JsonObject { ["tiktok_minimum_episode_count"] = 18 };
        var settings = ClientSettingsPolicy.Decode(raw);
        OverLimitEpisodePolicy.ResolveEpisodeBounds(settings).Should().Be((30, 300));

        settings.PublishMinimumEpisodeCount = 42;
        settings.PublishMaximumEpisodeCount = 165;
        ClientSettingsPolicy.Merge(raw, settings.Clone());
        var saved = ClientSettingsPolicy.Decode(raw);

        using var scope = ClientSettingsStore.UseSettingsForTests(() => saved);
        OverLimitEpisodePolicy.ResolveEpisodeBounds().Should().Be((42, 165));
        var options = TikTokMaterialValidationService.Options.FromSettings(saved);
        (options.MinimumEpisodeCount, options.MaximumEpisodeCount).Should().Be((42, 165));
    }

    [Fact]
    public void Legacy_projects_with_recorded_truncation_still_resolve_only_the_kept_episodes()
    {
        var projectDir = Path.Combine(Path.GetTempPath(), "over-limit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(projectDir);
        try
        {
            foreach (var episode in new[] { 1, 2, 3, 4 })
                File.WriteAllBytes(Path.Combine(projectDir, $"第{episode}集.mp4"), [1, 2, 3]);
            File.WriteAllText(
                Path.Combine(projectDir, "shortdrama-project.json"),
                JsonSerializer.Serialize(new
                {
                    episodeCount = 2,
                    originalEpisodeCount = 4,
                    truncatedForTikTokUpload = true,
                    downloadEpisodeLimit = 2,
                }));
            File.WriteAllText(
                Path.Combine(projectDir, ".weixin-channel-download-state.json"),
                JsonSerializer.Serialize(new
                {
                    ok = true,
                    video_count = 4,
                    episodes = "all",
                    failures = Array.Empty<string>(),
                }));

            OverLimitEpisodePolicy.TryReadKeepCount(projectDir, out var keep).Should().BeTrue();
            keep.Should().Be(2);
            ProjectWorkspaceService.ResolveSourceEpisodeCount(projectDir).Should().Be(2);
            ProjectVideoResolver.ResolveSourceVideos(projectDir).Should().HaveCount(2);
            ProjectVideoResolver.ResolveSourceVideos(projectDir, applyOverLimitSlice: false).Should().HaveCount(4);
        }
        finally
        {
            if (Directory.Exists(projectDir))
                Directory.Delete(projectDir, recursive: true);
        }
    }
}
