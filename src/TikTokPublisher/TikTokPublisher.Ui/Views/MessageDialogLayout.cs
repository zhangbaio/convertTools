using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace TikTokPublisher.Ui.Views;

internal static class MessageDialogLayout
{
    internal static Grid Create(Control message, Control actions)
    {
        var root = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(Scroll(message));
        actions.Margin = new Thickness(0, 12, 0, 0);
        Grid.SetRow(actions, 1);
        root.Children.Add(actions);
        return root;
    }

    internal static ScrollViewer Scroll(Control message) => new()
    {
        Content = message,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
}
