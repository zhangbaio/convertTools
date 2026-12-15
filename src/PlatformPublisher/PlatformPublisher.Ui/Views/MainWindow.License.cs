using Avalonia.Threading;
using PlatformPublisher.Desktop.ViewModels;
using PublisherShared.Licensing;

namespace PlatformPublisher.Desktop.Views;

public partial class MainWindow
{
    private DispatcherTimer? _licenseVerifyTimer;
    private bool _licenseVerifyRunning;

    public void StartYunfanLicenseVerifyTimer()
    {
        LicenseQueueAccess.Enable();
        _licenseVerifyTimer?.Stop();
        _licenseVerifyTimer = new DispatcherTimer
        {
            Interval = LicenseAuthService.OnlineVerificationInterval,
        };
        _licenseVerifyTimer.Tick += OnYunfanLicenseVerifyTimerTick;
        _licenseVerifyTimer.Start();
    }

    public void StopYunfanLicenseVerifyTimer()
    {
        if (_licenseVerifyTimer is null)
            return;
        _licenseVerifyTimer.Tick -= OnYunfanLicenseVerifyTimerTick;
        _licenseVerifyTimer.Stop();
        _licenseVerifyTimer = null;
    }

    private async void OnYunfanLicenseVerifyTimerTick(object? sender, EventArgs e)
    {
        if (_licenseVerifyRunning)
            return;

        _licenseVerifyRunning = true;
        try
        {
            var previousToken = LicenseStore.Load().Token;
            LicenseState? state;
            try
            {
                state = await LicenseQueueAccess.VerifyOnlineAsync(force: true);
                if (_licenseVerifyTimer is { } activeTimer)
                    activeTimer.Interval = LicenseAuthService.OnlineVerificationInterval;
            }
            catch (LicenseNetworkException)
            {
                if (_licenseVerifyTimer is { } recoveryTimer)
                    recoveryTimer.Interval = LicenseQueueAccess.RecoveryInterval;
                if (DataContext is MainWindowViewModel waiting)
                    waiting.StatusMessage = "授权服务暂时无法连接，等待联网复验后继续上传。";
                return;
            }
            catch (LicenseServiceException)
            {
                state = null;
            }
            var current = LicenseStore.Load();
            if (current.IsActivated() && current.Token != (state?.Token ?? previousToken))
                return;
            if (state is not null && TikTokPublisher.Core.Services.ClientWorkspace.Matches(state))
            {
                YunfanLicenseGate.SaveVerifiedState(state);
                if (DataContext is MainWindowViewModel viewModel)
                    viewModel.PublishActivityNotice("软件授权联网校验通过");
                return;
            }

            StopYunfanLicenseVerifyTimer();
            if (DataContext is MainWindowViewModel failed)
                failed.StatusMessage = "软件授权联网校验失败，软件即将退出。";
            Close();
        }
        finally
        {
            _licenseVerifyRunning = false;
        }
    }
}
