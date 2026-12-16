using Avalonia.Media;

namespace PlatformPublisher.Desktop.Services;

internal sealed record KuaishouUidBadge(string Text, string Hint, IBrush Background, IBrush Foreground, bool ShowFullId)
{
    private static readonly (IBrush Background, IBrush Foreground)[] Palette =
    [
        (Brush.Parse("#DBEAFE"), Brush.Parse("#1D4ED8")),
        (Brush.Parse("#EDE9FE"), Brush.Parse("#6D28D9")),
        (Brush.Parse("#FFEDD5"), Brush.Parse("#C2410C")),
        (Brush.Parse("#CCFBF1"), Brush.Parse("#0F766E"))
    ];

    internal static readonly KuaishouUidBadge Empty = new("", "", Brushes.Transparent, Brushes.Transparent, false);
    public bool Visible => Text.Length != 0;

    private static (IBrush Background, IBrush Foreground) ExtraColors(int index)
    {
        var hue = (338 + index * 137.508) % 360;
        return (new SolidColorBrush(HslColor.ToRgb(hue, 0.85, 0.93, 1)),
            new SolidColorBrush(HslColor.ToRgb(hue, 0.80, 0.24, 1)));
    }

    private static string Tail(string id) => id[^Math.Min(4, id.Length)..];

    internal static Dictionary<string, KuaishouUidBadge> ForNamesakes(IEnumerable<string> userIds)
    {
        var result = new Dictionary<string, KuaishouUidBadge>(StringComparer.Ordinal);
        var ids = userIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)
            .OrderByDescending(Tail, StringComparer.Ordinal).ThenBy(id => id, StringComparer.Ordinal).ToArray();
        if (ids.Length < 2) return result;

        var tails = ids.ToLookup(Tail, StringComparer.Ordinal);
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            var tail = Tail(id);
            var colors = i < Palette.Length ? Palette[i] : ExtraColors(i - Palette.Length);
            result.Add(id, new(tail, $"快手 UID：{id}", colors.Background, colors.Foreground, tails[tail].Count() > 1));
        }
        return result;
    }
}
