namespace TikTokPublisher.Core.Services;

public sealed record ClientStartupPage(string Tag, string Label)
{
    public const string DefaultTag = "queue";

    public static IReadOnlyList<ClientStartupPage> Options { get; } = Array.AsReadOnly<ClientStartupPage>(
    [
        new("download", "下载"),
        new("material-clip", "剪辑"),
        new(DefaultTag, "TikTok"),
        new("kuaishou", "快手"),
        new("weixin", "视频号"),
        new("analytics", "统计"),
        new("settings", "设置"),
    ]);

    public static ClientStartupPage FromTag(string? tag) =>
        Options.FirstOrDefault(page => string.Equals(page.Tag, tag?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? Options.Single(page => page.Tag == DefaultTag);

    public static string Resolve(string? preferredTag, Func<string, bool> isAllowed)
    {
        var tag = FromTag(preferredTag).Tag;
        if (isAllowed(tag))
            return tag;
        return isAllowed(DefaultTag) ? DefaultTag : "settings";
    }
}
