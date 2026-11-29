using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace TikTokPublisher.Ui.Views;

internal sealed class TikTokQueueBatchSummaryDialog : Window
{
    public TikTokQueueBatchSummaryDialog(string title, string summary, string primaryLabel,
        string? secondaryLabel, string? cancelLabel, IReadOnlyList<string>? failureDetails = null)
    {
        Title = title;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (failureDetails is null)
        {
            Width = 600;
            Height = 360;
            MinWidth = 420;
            MinHeight = 240;
        }
        else
        {
            Width = 480;
            MaxHeight = 320;
            SizeToContent = SizeToContent.Height;
            CanResize = false;
        }
        var text = new TextBlock
        {
            Text = summary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(0, 0, 0, 16),
        };
        var primary = new Button
        {
            Content = primaryLabel,
            MinWidth = 108,
            IsDefault = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Classes = { "primaryAction" },
        };
        primary.Click += (_, _) => Close(true);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(primary);
        if (secondaryLabel is not null)
        {
            var secondary = new Button { Content = secondaryLabel };
            secondary.Click += (_, _) => Close(false);
            buttons.Children.Add(secondary);
        }
        if (cancelLabel is not null)
        {
            var cancel = new Button { Content = cancelLabel, IsCancel = true };
            cancel.Click += (_, _) => Close(null);
            buttons.Children.Add(cancel);
        }
        var root = new DockPanel { Margin = new Avalonia.Thickness(16) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        if (failureDetails is null)
        {
            root.Children.Add(new ScrollViewer { Content = text });
        }
        else
        {
            text.FontWeight = FontWeight.SemiBold;
            text.Margin = new Avalonia.Thickness(0, 0, 0, 8);
            DockPanel.SetDock(text, Dock.Top);
            root.Children.Add(text);
            buttons.Margin = new Avalonia.Thickness(0, 10, 0, 0);
            root.Children.Add(new ScrollViewer
            {
                MaxHeight = 200,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = string.Join("\n\n", failureDetails), TextWrapping = TextWrapping.Wrap },
            });
        }
        Content = root;
    }
}
