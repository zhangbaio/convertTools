namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class SystemServicesViewModel
{
    public Task CheckClientUpdateOnStartupAsync() => new ClientUpdateViewModel(AuthServerUrl).CheckAsync();
}
