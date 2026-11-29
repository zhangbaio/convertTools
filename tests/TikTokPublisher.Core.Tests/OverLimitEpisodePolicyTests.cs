using System.Text.Json;
using FluentAssertions;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class OverLimitEpisodePolicyTests
{
    [Fact]
    public void Episode_bounds_use_defaults_for_legacy_accounts_and_keep_account_overrides_independent()
    {
        var legacy = JsonSerializer.Deserialize<TikTokAccountProfile>("{}")!;
        var configured = new TikTokAccountProfile { TiktokMinimumEpisodeCount = 42, TiktokMaximumEpisodeCount = 165 };
        var saved = JsonSerializer.Deserialize<TikTokAccountProfile>(JsonSerializer.Serialize(configured))!;

        OverLimitEpisodePolicy.ResolveEpisodeBounds(null).Should().Be((30, 300));
        OverLimitEpisodePolicy.ResolveEpisodeBounds(legacy).Should().Be((30, 300));
        OverLimitEpisodePolicy.ResolveEpisodeBounds(saved).Should().Be((42, 165));
        var options = TikTokMaterialValidationService.Options.FromAccount(saved);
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
