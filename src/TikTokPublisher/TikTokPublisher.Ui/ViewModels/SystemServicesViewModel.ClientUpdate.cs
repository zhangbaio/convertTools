using TikTokPublisher.Core.Updating;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class SystemServicesViewModel
{
    private readonly object _clientUpdateGate = new();
    private ClientUpdateInteraction? _clientUpdateInteraction;
    private bool _startupUpdateChecked;
    private bool _clientUpdatesClosed;

    public Task CheckClientUpdateOnStartupAsync(Func<ClientUpdateViewModel, Task> showDialog) =>
        ClientUpdateRuntime.WindowsChannelAvailable ? CheckClientUpdateAsync(showDialog, automatic: true) : Task.CompletedTask;

    public Task CheckClientUpdateManuallyAsync(Func<ClientUpdateViewModel, Task> showDialog) =>
        CheckClientUpdateAsync(showDialog, automatic: false);

    public void CancelClientUpdateChecks()
    {
        lock (_clientUpdateGate)
        {
            _clientUpdatesClosed = true;
            _clientUpdateInteraction?.Cancellation.Cancel();
        }
    }

    private Task CheckClientUpdateAsync(Func<ClientUpdateViewModel, Task> showDialog, bool automatic)
    {
        ClientUpdateInteraction interaction;
        lock (_clientUpdateGate)
        {
            if (_clientUpdatesClosed)
                return Task.CompletedTask;
            if (automatic && _startupUpdateChecked)
                return Task.CompletedTask;

            _startupUpdateChecked |= automatic;
            if (_clientUpdateInteraction is { } pending)
            {
                if (!automatic)
                    pending.ManualPresenter = showDialog;
                return pending.Completion.Task;
            }

            interaction = new();
            if (!automatic)
                interaction.ManualPresenter = showDialog;
            _clientUpdateInteraction = interaction;
        }

        _ = CheckAndPresentClientUpdateAsync(interaction, new ClientUpdateViewModel(AuthServerUrl), showDialog);
        return interaction.Completion.Task;
    }

    private async Task CheckAndPresentClientUpdateAsync(ClientUpdateInteraction interaction,
        ClientUpdateViewModel model, Func<ClientUpdateViewModel, Task> showDialog)
    {
        try
        {
            await model.CheckAsync(interaction.Cancellation.Token);
            Func<ClientUpdateViewModel, Task>? presenter;
            lock (_clientUpdateGate)
            {
                presenter = _clientUpdatesClosed ? null : interaction.ManualPresenter ??
                    (model.Stage == ClientUpdateStage.UpdateAvailable ? showDialog : null);
                if (presenter is null)
                    _clientUpdateInteraction = null;
            }

            if (presenter is not null)
                await presenter(model);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("客户端更新弹窗无法显示：{0}", ex.Message);
        }
        finally
        {
            lock (_clientUpdateGate)
            {
                if (ReferenceEquals(_clientUpdateInteraction, interaction))
                    _clientUpdateInteraction = null;
            }

            interaction.Cancellation.Dispose();
            interaction.Completion.TrySetResult();
        }
    }

    private sealed class ClientUpdateInteraction
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<ClientUpdateViewModel, Task>? ManualPresenter { get; set; }
    }
}
