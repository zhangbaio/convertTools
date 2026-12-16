using Avalonia.Media;

namespace PlatformPublisher.Desktop.Services;

internal sealed record KuaishouUploadCountBadge(string Text, string Hint, IBrush Foreground)
{
    private static readonly IBrush DarkGrey = Brush.Parse("#475569");

    internal static readonly KuaishouUploadCountBadge Unknown = new("—", "暂无今日上传统计", DarkGrey);
    private static readonly KuaishouUploadCountBadge Zero = new("0", "今日尚未上传", DarkGrey);

    internal static KuaishouUploadCountBadge Create(int? count, bool limited)
    {
        if (count is null) return Unknown;
        var text = count.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (count == 0 && !limited) return Zero;
        var hint = limited ? $"今日已上传 {text}，已达上传上限" : $"今日已上传 {text}";
        return new(text, hint, count == 0 ? DarkGrey : KuaishouLoginIcon.Online.Fill);
    }
}
