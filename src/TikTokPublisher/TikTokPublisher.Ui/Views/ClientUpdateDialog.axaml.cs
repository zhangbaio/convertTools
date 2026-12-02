using Avalonia.Controls;
using Avalonia.Interactivity;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

public partial class ClientUpdateDialog : Window
{
    private readonly CancellationTokenSource _lifetime = new();
    private Task _operation = Task.CompletedTask;

    public ClientUpdateDialog() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is ClientUpdateViewModel model)
            _operation = model.CheckAsync(_lifetime.Token);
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
