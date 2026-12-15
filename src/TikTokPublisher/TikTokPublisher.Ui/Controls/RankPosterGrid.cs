using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace TikTokPublisher.Ui.Controls;

public sealed class RankPosterGrid : UniformGrid
{
    private const int MaximumColumns = 6;
    private const double MinimumCardWidth = 148;

    protected override Size MeasureOverride(Size availableSize)
    {
        SetCurrentValue(ColumnsProperty, ColumnsForWidth(availableSize.Width, ColumnSpacing));
        return base.MeasureOverride(availableSize);
    }

    internal static int ColumnsForWidth(double width, double spacing)
    {
        if (!double.IsFinite(width))
            return MaximumColumns;

        return Math.Clamp((int)((width + spacing) / (MinimumCardWidth + spacing)), 1, MaximumColumns);
    }
}

public sealed class RankPosterCover : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (!double.IsFinite(availableSize.Width))
            return base.MeasureOverride(availableSize);

        var size = new Size(availableSize.Width, availableSize.Width * 1.5);
        base.MeasureOverride(size);
        return size;
    }
}
