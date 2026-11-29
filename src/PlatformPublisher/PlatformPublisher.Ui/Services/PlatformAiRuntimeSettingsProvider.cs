using PlatformPublisher.Common.Services;
using TikTokPublisher.Core.Services.Asr;

namespace PlatformPublisher.Desktop.Services;

public sealed class PlatformAiRuntimeSettingsProvider : IAiRuntimeSettingsProvider
{
    public AiRuntimeSettings Load()
    {
        var settings = YunfanClientSettingsRepository.Shared.Load();
        var models = SherpaOnnxModelResolver.TryResolve(settings);
        return new AiRuntimeSettings(
            settings.AiTextEndpoint,
            settings.AiTextApiKey,
            settings.AiTextModel,
            settings.AiTextTimeoutSeconds,
            models is null ? string.Empty : Path.GetDirectoryName(models.ModelPath)!,
            models?.VadPath ?? string.Empty,
            settings.TiktokAsrAppId,
            settings.TiktokAsrAccessToken,
            settings.TiktokAsrLanguage)
        {
            AsrLocalModel = "paraformer",
        };
    }
}
