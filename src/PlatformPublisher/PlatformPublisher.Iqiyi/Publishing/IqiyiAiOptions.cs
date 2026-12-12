namespace PlatformPublisher.Iqiyi.Publishing;

public enum IqiyiPosterMode { Direct, FixedTitle }

public sealed record IqiyiAiOptions(
    string TextModelId = "",
    string ImageModelId = "",
    IqiyiPosterMode PosterMode = IqiyiPosterMode.Direct,
    string TextPrompt = "",
    string PortraitPrompt = "",
    string LandscapePrompt = "",
    string CategoryOptions = "",
    string AudienceOptions = "",
    string TagOptions = "");

public sealed record IqiyiAiModel(string Id, string Name, string Endpoint, string Model, int TimeoutSeconds = 60);

public sealed record IqiyiAiSnapshot(IqiyiAiOptions Options, IqiyiAiModel? TextModel = null, IqiyiAiModel? ImageModel = null)
{
    public static IqiyiAiSnapshot Create(IqiyiAiOptions? options, IqiyiAiModel? text = null, IqiyiAiModel? image = null)
    {
        options ??= new();
        return new(options with
        {
            TextPrompt = Effective(options.TextPrompt, IqiyiAiDefaults.TextPrompt),
            PortraitPrompt = Effective(options.PortraitPrompt, IqiyiAiDefaults.PortraitPrompt),
            LandscapePrompt = Effective(options.LandscapePrompt, IqiyiAiDefaults.LandscapePrompt)
        }, text, image);
    }

    private static string Effective(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}

public static class IqiyiAiDefaults
{
    public const string TextPrompt = """
        根据原剧名和原简介撰写爱奇艺发布信息。保留人物关系、身份与剧情因果，使用自然、克制的书面表达，避免编造情节和人物。
        title 是发布剧名，description 是简介，recommendation 是一句简洁的推荐语。
        短剧从输入的分类候选选一项，漫剧从受众候选选一项，将代码填入 singleCode。
        从标签候选选择 1–5 个有剧情依据且不重复的代码，填入 tagCodes。相应候选为空时，返回空字符串或空数组。
        仅返回 JSON 对象，字段为 title、description、recommendation、singleCode、tagCodes。
        """;

    public const string PortraitPrompt = """
        参考输入海报重构 3:4 竖版短剧宣传海报。保留主要人物的可辨识特征、人物关系与剧情主题。
        重新设计背景、构图、服装、动作或表情。使用电影感光影、清晰细节和与故事相符的场景。
        清理旧标题、字幕与装饰文字，保留所需署名和权利标识。根据生成模式处理新标题，字形清晰、用字准确。
        """;

    public const string LandscapePrompt = """
        将提供的 3:4 竖版海报扩展为 16:9 横版海报。原图等比置中，完整保留标题、人物、底部和边缘内容。
        在画面两侧续接背景，沿用原画面的场景、光影、色彩和景深，避免明显边界、黑白边与拼接痕迹。
        保持中央原画面完整，扩展区仅补充场景。
        """;
}

public enum IqiyiReviewStatus { Pending, Applied, Discarded }

public sealed record IqiyiAiTextDraft(string Title, string Description, string Recommendation,
    string SingleCode, IReadOnlyList<string> TagCodes, IqiyiReviewStatus Review = IqiyiReviewStatus.Pending);

public sealed record IqiyiAiPosterDraft(string Portrait, string Landscape, string SourcePoster,
    string Title, IqiyiReviewStatus Review = IqiyiReviewStatus.Pending);

public interface IIqiyiAiCatalog
{
    IqiyiAiModel? Find(string? id, bool image);
    string ResolveKey(IqiyiAiModel model, bool image);
}

public interface IIqiyiAiGenerator
{
    IqiyiAiSnapshot Capture(IqiyiAiOptions? options);
    Task<IqiyiAiTextDraft> GenerateTextAsync(IqiyiQueueItem item, IqiyiAiSnapshot settings, CancellationToken ct);
    Task<IqiyiAiPosterDraft> GeneratePostersAsync(IqiyiQueueItem item, IqiyiAiSnapshot settings, string outputRoot,
        IProgress<string>? progress, CancellationToken ct);
}
