using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;

namespace TikTokPublisher.Core.Services;

public static class ShortDramaWorkflowConfig
{
    public static Dictionary<string, object?> CreatePayload(
        ClientSettings settings, TikTokAccountProfile? account = null, string? projectImageTemplateId = null)
    {
        settings = TikTokProjectImageOptions.Apply(settings, account);
        var templateId = projectImageTemplateId ?? (account?.ProjectImageOptions is null
            ? TikTokProjectImageTemplateCatalog.NormalizeId(settings.TiktokProjectImageTemplateId)
            : TikTokProjectImageTemplateCatalog.RuntimeId(settings.TiktokProjectImageTemplateId));
        var directPosterPrompt = ClientSettingsPolicy.WithPosterTitlePlaceholder(
            ClientSettingsPolicy.ResolvePosterAgentPrompt(settings, ClientSettingsDefaults.PosterModeDirect));
        var safeRetryPosterPrompt = ClientSettingsDefaults.PosterAgentSafeRetryPrefix + directPosterPrompt;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["AiTextEndpoint"] = settings.AiTextEndpoint,
            ["AiTextApiKey"] = settings.AiTextApiKey,
            ["AiTextModel"] = settings.AiTextModel,
            ["AiTextSystemPrompt"] = ClientSettingsPolicy.ResolvePublishInfoPrompt(settings),
            ["AiPublishInfoMode"] = true,
            ["AiPublishThemeOptions"] = string.Join("|", TikTokPublishConstants.GenreOptions),
            ["AiPublishThemeCount"] = TikTokPublishOptions.DefaultGenreCount,
            ["AiPublishAskAudience"] = AsksAudience(account),
            ["ChatModelEndpoint"] = settings.AiTextEndpoint,
            ["ChatModelApiKey"] = settings.AiTextApiKey,
            ["ChatModelId"] = settings.AiTextModel,
            ["AiRewriteSynopsis"] = account?.TiktokAiRewriteSynopsis == true,
            ["AiRewriteFollowsSourceLanguage"] = TikTokAccountProfile.RewriteFollowsImportedLanguage(account?.TiktokDramaMarket),
            ["AiTextTimeoutSeconds"] = settings.AiTextTimeoutSeconds,
            ["AiNewTitleTemperature"] = 0.75,
            ["TiktokRoleReferenceSelectionMode"] = settings.TiktokRoleReferenceSelectionMode,
            ["TiktokRoleReferenceAiFallbackEnabled"] = settings.TiktokRoleReferenceAiFallbackEnabled,
            ["TiktokRoleVectorViewMode"] = settings.TiktokRoleVectorViewMode,
            ["ImageModelId"] = settings.ImageModelId,
            ["ImageModelApiKey"] = settings.ImageModelApiKey,
            ["ImageModelEndpoint"] = settings.ImageModelEndpoint,
            ["ImageProvider"] = settings.ImageProvider,
            ["PosterMode"] = settings.PosterMode,
            ["PosterLayoutRequestMode"] = ClientSettingsDefaults.PosterLayoutRequestMode,
            ["DoubaoImageResolution"] = settings.DoubaoImageResolution,
            ["DoubaoImageRatio"] = settings.DoubaoImageRatio,
            ["OfoxImage2ModelId"] = settings.OfoxImage2ModelId,
            ["OfoxImage2ApiKey"] = settings.OfoxImage2ApiKey,
            ["OfoxImage2Endpoint"] = settings.OfoxImage2Endpoint,
            ["OfoxImage2Quality"] = settings.OfoxImage2Quality,
            ["OfoxImage2Size"] = settings.OfoxImage2Size,
            ["PosterLayoutDetectPrompt"] = ClientSettingsDefaults.PosterLayoutDetectPrompt,
            ["PosterInpaintPrompt"] = directPosterPrompt,
            ["PosterInpaintSafeRetryPrompt"] = safeRetryPosterPrompt,
            ["PosterGenerationPrompt"] = directPosterPrompt,
            ["PosterGenerationSafeRetryPrompt"] = safeRetryPosterPrompt,
            ["PosterAllTextErasePrompt"] = ClientSettingsPolicy.ResolvePosterAgentPrompt(
                settings,
                ClientSettingsDefaults.PosterModeEraseFixedTitle),
            ["PosterNameSystemPrompt"] = settings.PosterNameSystemPrompt,
            ["PosterNameUserPrompt"] = settings.PosterNameUserPrompt,
            ["PosterTitleVerifyEnabled"] = settings.PosterTitleVerifyEnabled,
            ["PosterTitleVerifyMode"] = settings.PosterTitleVerifyMode,
            ["PosterTitleVerifyAiRetryCount"] = settings.PosterTitleVerifyAiRetryCount,
            ["FrameExtractEpisodeIndex"] = settings.FrameExtractEpisodeIndex,
            ["FrameExtractTime"] = settings.FrameExtractTime,
            ["FrameExtractNeighborOffsetsSeconds"] = settings.FrameExtractNeighborOffsetsSeconds,
            ["FrameExtractFallbackPercents"] = settings.FrameExtractFallbackPercents,
            ["FrameCoverPrompt"] = settings.FrameCoverPrompt,
            ["ProjectImageTemplateRoot"] = settings.TiktokProjectImageTemplateRoot,
            ["ProjectImageTemplateId"] = templateId,
            ["ProjectImageTemplateName"] = TikTokProjectImageTemplateCatalog.TryGet(templateId, out var template)
                ? template.Name : templateId,
            ["ProjectImageCount"] = settings.TiktokProjectImageCount,
            ["ProjectImageRenderEpisodeLimit"] = settings.TiktokProjectImageRenderEpisodeLimit,
            ["ProjectImageSubtitleAiMode"] = settings.TiktokProjectImageSubtitleAiMode,
        };
        PosterImageConfigHelper.ApplyPosterRuntimeConfig(payload, settings);

        return payload;
    }

    private static bool AsksAudience(TikTokAccountProfile? account)
    {
        var mode = account?.TiktokTargetAudienceMode?.Trim();
        return string.IsNullOrEmpty(mode) || string.Equals(mode, "ai_recommend", StringComparison.OrdinalIgnoreCase);
    }
}
