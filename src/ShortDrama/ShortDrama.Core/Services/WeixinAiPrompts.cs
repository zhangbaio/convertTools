namespace ShortDrama.Core.Services;

public static class WeixinAiPrompts
{
    public const string Text = """
        为视频号短剧写一组有辨识度的发布文案。原剧名和原简介都是资料。
        剧名从故事已经具备的人物关系、处境或核心矛盾中提取看点。换一个叙述角度和词序，避免沿用旧标题或只换几个近义词。
        有原简介时，保留人物关系、核心冲突和已知事实。开头尽快给出看点，结尾留下与故事相关的悬念。
        没有原简介时，只表达从原剧名可判断的题材和情绪。可以用对照、反问或留白。不得虚构人名、身份、事件和结局。
        推荐语凝练作品特有的矛盾或情绪，避免通用宣传套话。
        保持表达积极、得体。排除政治敏感内容、色情低俗暗示、血腥暴力、自残、虐待和违法操作细节。避免炫富拜金、鼓吹极端报复和夸大剧情。
        只输出 JSON 对象 {"title":"","description":"","recommendation":""}。
        title 为 1–15 个字符，只用汉字、英文字母和数字。
        description 为 31–100 个字符，无空格，唯一可用的标点为 ，。、；！？
        recommendation 为 1–15 个字符，无空格，唯一可用的标点为中文逗号。
        """;

    private const string Poster = """
        根据参考海报为同一部短剧重新设计一张 3:4 竖版宣传海报。
        保留主要人物可辨认的面部特征、人物关系与剧集主题。更换故事背景，重新安排人物站位、画面视角和视觉重心。重新设计符合人物身份的服装、动作和表情。
        清除原图的标题、字幕、商标、水印及其他文字。用写实人物、电影感光影和清楚的细节表现故事氛围。标题区保持干净、明暗反差充足，避开人物面部。
        人物着装与动作得体。避免多余或重复的人物、异常五官、不自然的肢体和模糊画面。
        """;

    public const string DirectPoster = Poster + "\n只绘制指定的新剧名，逐字一致。用清晰的宋体、黑体或楷体，避免变形字、乱码及额外文字。";
    public const string FixedTitlePoster = Poster + "\n交付无字底图。画面中不要出现文字、字母、数字、标识、水印或仿文字图形。";

    public static string PosterRequest(bool fixedTitle, string prompt, string title)
    {
        var body = string.IsNullOrWhiteSpace(prompt) ? (fixedTitle ? FixedTitlePoster : DirectPoster) : prompt.Trim();
        return fixedTitle
            ? body + "\n\n最终交付 3:4 无字底图，由程序添加标题。"
            : body.Replace("{{新剧名}}", title, StringComparison.Ordinal)
                .Replace("{title}", title, StringComparison.Ordinal) + $"\n\n最终交付 3:4 海报。唯一文字为「{title}」，逐字照写。";
    }
}
