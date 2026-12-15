using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouScanDialog : Window
{
    public KuaishouScanDialog() => InitializeComponent();

    internal sealed record Choice(bool Replace, int Index, bool Remember);

    internal async Task<Choice?> AskAsync(Window owner, string title, string details, string warning,
        string accept, CancellationToken token, string[]? targets = null, bool replace = false, bool reminder = false)
    {
        Heading.Text = title;
        Details.Text = details;
        Warning.Text = warning;
        Remember.IsVisible = reminder;
        Replace.IsVisible = replace;
        Accept.Content = accept;
        Targets.IsVisible = targets is { Length: > 0 };
        if (Targets.IsVisible)
        {
            Accounts.ItemsSource = targets;
            Accounts.SelectedIndex = targets!.Length == 1 ? 0 : -1;
            Accept.IsEnabled = Accounts.SelectedIndex >= 0;
            Accounts.SelectionChanged += (_, _) => Accept.IsEnabled = Accounts.SelectedIndex >= 0;
        }
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() => { if (IsVisible) Close(); }));
        return await ShowDialog<Choice?>(owner);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
    private void OnReplace(object? sender, RoutedEventArgs e) => Close(new Choice(true, -1, false));
    private void OnAccept(object? sender, RoutedEventArgs e) => Close(new Choice(false, Accounts.SelectedIndex, Remember.IsChecked == true));
}
