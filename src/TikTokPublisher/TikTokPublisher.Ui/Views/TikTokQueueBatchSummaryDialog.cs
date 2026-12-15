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
        Width = 480;
        MaxHeight = 320;
        SizeToContent = SizeToContent.Height;
        CanResize = false;

        // The confirmation preview separates its count summary from the detailed lines with a blank line.
        var sections = failureDetails is null ? summary.Split("\n\n", 2, StringSplitOptions.None) : [summary];
        var details = failureDetails is null
            ? sections.ElementAtOrDefault(1)
            : string.Join("\n\n", failureDetails);
        var text = new TextBlock
        {
            Text = sections[0],
            TextWrapping = TextWrapping.Wrap,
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
            Margin = new Avalonia.Thickness(0, 12, 0, 0),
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
        if (string.IsNullOrWhiteSpace(details))
        {
            root.Children.Add(text);
        }
        else
        {
            text.FontWeight = FontWeight.SemiBold;
            text.Margin = new Avalonia.Thickness(0, 0, 0, 8);
            DockPanel.SetDock(text, Dock.Top);
            root.Children.Add(text);
            root.Children.Add(new ScrollViewer
            {
                MaxHeight = 200,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap },
            });
        }
        Content = root;
    }
}
