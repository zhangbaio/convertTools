using CommunityToolkit.Mvvm.ComponentModel;
using TikTokPublisher.Core.Updating;

namespace TikTokPublisher.Ui.ViewModels;

public enum ClientUpdateStage
{
    Checking,
    Information,
    CheckFailed,
    UpdateAvailable,
    Downloading,
    DownloadFailed,
    WaitingForTasks,
    Applying,
    ApplyFailed,
}

public sealed partial class ClientUpdateViewModel(string serverUrl) : ViewModelBase
{
    private ClientUpdatePlan? _update;
    private bool _downloaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPrimaryAction), nameof(PrimaryActionLabel), nameof(DismissLabel),
        nameof(ShowDownloadProgress), nameof(CanDismiss))]
    private ClientUpdateStage _stage = ClientUpdateStage.Checking;

    [ObservableProperty] private string _message = "正在检查更新…";
    [ObservableProperty] private string _versionSummary = "";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DownloadProgressText))]
    private int _downloadProgress;

    public bool ShowPrimaryAction => Stage is ClientUpdateStage.UpdateAvailable or ClientUpdateStage.CheckFailed
        or ClientUpdateStage.DownloadFailed or ClientUpdateStage.ApplyFailed;
    public string PrimaryActionLabel => Stage == ClientUpdateStage.UpdateAvailable ? "立即升级" : "重试";
    public bool ShowDownloadProgress => Stage == ClientUpdateStage.Downloading;
    public string DownloadProgressText => $"{DownloadProgress}%";
    public bool CanDismiss => Stage != ClientUpdateStage.Applying;
    public string DismissLabel => Stage switch
    {
        ClientUpdateStage.UpdateAvailable => "稍后升级",
        ClientUpdateStage.Downloading => "取消下载",
        ClientUpdateStage.Information => "确定",
        _ => "关闭",
    };

    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        _update = null;
        _downloaded = false;
        Message = "正在检查更新…";
        VersionSummary = $"当前版本 {ClientUpdateRuntime.CurrentVersion}";
        Notes = "";
        Stage = ClientUpdateStage.Checking;

        if (!ClientUpdateRuntime.WindowsChannelAvailable)
        {
            SetInformation("当前自动更新渠道仅提供 Windows 版本。macOS 源码版请拉取最新代码，重新构建并启动助手。");
            return;
        }

        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            SetInformation("请先填写授权服务器地址。");
            return;
        }

        try
        {
            var offer = await ClientUpdateFeed.FetchAsync(serverUrl, cancellationToken);
            if (offer is null)
            {
                SetInformation("管理系统还没有发布可升级的版本。");
                return;
            }

            var result = ClientUpdateRuntime.CheckAsync is { } check
                ? await check(offer.FeedUrl, cancellationToken)
                : new ClientUpdateCheckResult("", true, null);

            if (!string.IsNullOrWhiteSpace(result.CurrentVersion))
                VersionSummary = $"当前版本 {result.CurrentVersion}";

            if (result.NeedsInstaller)
            {
                SetInformation("当前安装方式需要先切换到自动更新版。请从管理端获取首次安装包。");
                return;
            }

            if (result.Update is not { } update)
            {
                SetInformation("已是最新版本。");
                return;
            }

            _update = update;
            _downloaded = update.IsDownloaded;
            VersionSummary = string.IsNullOrWhiteSpace(VersionSummary)
                ? $"新版本 {update.Version}"
                : $"{VersionSummary} → 新版本 {update.Version}";
            Notes = offer.Notes.Trim();
            Message = _downloaded ? "更新已下载，点击「立即升级」安装并重启。" : "发现新版本。更新完成后，客户端将重启。";
            Stage = ClientUpdateStage.UpdateAvailable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            Message = "无法检查更新，请检查网络后重试。";
            Stage = ClientUpdateStage.CheckFailed;
        }
    }

    public async Task ContinueAsync(CancellationToken cancellationToken = default)
    {
        if (Stage == ClientUpdateStage.CheckFailed)
        {
            await CheckAsync(cancellationToken);
            return;
        }

        if (!ShowPrimaryAction || _update is not { } update || cancellationToken.IsCancellationRequested)
            return;

        if (!_downloaded)
        {
            DownloadProgress = 0;
            Message = "正在下载更新…";
            Stage = ClientUpdateStage.Downloading;
            IProgress<int> progress = new Progress<int>(value =>
            {
                if (Stage == ClientUpdateStage.Downloading)
                    DownloadProgress = Math.Clamp(value, 0, 100);
            });
            try
            {
                await update.DownloadAsync(progress.Report, cancellationToken);
                _downloaded = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                Message = "下载更新失败，请检查网络后重试。";
                Stage = ClientUpdateStage.DownloadFailed;
                return;
            }
        }

        if (cancellationToken.IsCancellationRequested)
            return;

        Message = "正在应用更新，客户端即将重启…";
        Stage = ClientUpdateStage.Applying;
        try
        {
            if (update.TryApply())
                return;

            Message = "更新已下载。请在任务结束后，再点「检查更新 → 立即升级」。";
            Stage = ClientUpdateStage.WaitingForTasks;
        }
        catch
        {
            Message = "暂时无法应用更新，请稍等后重试。";
            Stage = ClientUpdateStage.ApplyFailed;
        }
    }

    private void SetInformation(string message)
    {
        Message = message;
        Stage = ClientUpdateStage.Information;
    }
}
