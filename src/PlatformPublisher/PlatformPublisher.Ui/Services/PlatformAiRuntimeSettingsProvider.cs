using PlatformPublisher.Common.Services;
using TikTokPublisher.Core.Services.Asr;

namespace PlatformPublisher.Desktop.Services;

public sealed class PlatformAiRuntimeSettingsProvider(WeixinSeriesAiSettings? weixin = null) : IAiRuntimeSettingsProvider
{
    public AiRuntimeSettings Load() => LoadForAccount("");

    public AiRuntimeSettings LoadForAccount(string accountId)
    {
        var defaults = YunfanClientSettingsRepository.Shared.Load();
        var settings = weixin is not null && !string.IsNullOrWhiteSpace(accountId)
            ? WeixinSeriesAiSettings.ApplyText(defaults, weixin.Load(accountId)) : defaults;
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
