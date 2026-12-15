using Avalonia.Controls;
using Avalonia.Interactivity;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

public partial class ClientUpdateDialog : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private Task _operation = Task.CompletedTask;

    public ClientUpdateDialog() => InitializeComponent();

    public static Task ShowAsync(Window owner, ClientUpdateViewModel model)
    {
        if (!owner.IsVisible)
            return Task.CompletedTask;

        var dialog = new ClientUpdateDialog { DataContext = model };
        return dialog.ShowDialog(owner);
    }

    private void OnPrimaryActionClick(object? sender, RoutedEventArgs e)
    {
        if (_operation.IsCompleted && DataContext is ClientUpdateViewModel model)
            _operation = model.ContinueAsync(_lifetime.Token);
    }

    private void OnDismissClick(object? sender, RoutedEventArgs e) => Close();

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _lifetime.Cancel();
        try
        {
            await _operation;
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}
