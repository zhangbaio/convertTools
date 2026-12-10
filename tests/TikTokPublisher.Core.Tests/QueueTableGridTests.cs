using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using TikTokPublisher.Ui.Views;
using Xunit;

namespace TikTokPublisher.Core.Tests;

public class QueueTableGridTests
{
    [Fact]
    public void Column_widths_update_existing_and_new_rows_with_the_same_layout_slot()
    {
        var table = new StackPanel();
        var header = CreateRow();
        var existingRow = CreateRow();
        table.Children.Add(header);
        table.Children.Add(existingRow);

        double[] widths = [40, 80, 60];
        QueueTableGrid.SetColumnWidths(header, widths);
        QueueTableGrid.SetColumnWidths(existingRow, widths);
        Layout();
        Assert.Equal(new Rect(120, 0, 60, 16), header.Children[2].Bounds);
        Assert.Equal(header.Children[2].Bounds, existingRow.Children[2].Bounds);

        widths = [40, 180.25, 60];
        QueueTableGrid.SetColumnWidths(header, widths);
        QueueTableGrid.SetColumnWidths(existingRow, widths);
        Layout();
        Assert.Equal(180.25, header.ColumnDefinitions[1].Width.Value);
        Assert.InRange(header.Children[2].Bounds.X, 220, 221);
        Assert.Equal(header.Children[2].Bounds, existingRow.Children[2].Bounds);

        var newRow = CreateRow();
        QueueTableGrid.SetColumnWidths(newRow, widths);
        table.Children.Add(newRow);
        Layout();
        Assert.Equal(header.Children[2].Bounds, newRow.Children[2].Bounds);
        Assert.Equal(header.ColumnDefinitions[1].Width, newRow.ColumnDefinitions[1].Width);

        void Layout()
        {
            var size = new Size(400, 120);
            table.InvalidateMeasure();
            table.Measure(size);
            table.Arrange(new Rect(size));
        }
    }

    private static QueueTableGrid CreateRow()
    {
        var row = new QueueTableGrid
        {
            ColumnDefinitions = new ColumnDefinitions("40,80,60"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        for (var column = 0; column < row.ColumnDefinitions.Count; column++)
        {
            var cell = new Border { Height = 16 };
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }
        return row;
    }
}
