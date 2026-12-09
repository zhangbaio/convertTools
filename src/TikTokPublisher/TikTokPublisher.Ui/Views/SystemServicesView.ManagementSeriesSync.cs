using Avalonia.Controls;
using Avalonia.Interactivity;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public partial class SystemServicesView
{
    private CancellationTokenSource? _managementSeriesSync;

    private void OnCancelManagementSeriesClick(object? sender, RoutedEventArgs args) => _managementSeriesSync?.Cancel();

    private async void OnSyncManagementSeriesClick(object? sender, RoutedEventArgs args)
    {
        if (_vm is not { IsBusy: false, ReadManagementSeriesAsync: { } read } vm ||
            TopLevel.GetTopLevel(this) is not Window owner)
            return;
        using var cancellation = new CancellationTokenSource();
        _managementSeriesSync = cancellation;
        vm.IsBusy = true;
        CancelManagementSeriesSync.IsVisible = true;
        void CancelOnClose(object? sender, EventArgs e) => cancellation.Cancel();
        owner.Closed += CancelOnClose;
        try
        {
            var destination = TikTokManagementUploadRecordSyncService.ManualSyncDestination;
            if (!vm.CloudConfigSyncEnabled || string.IsNullOrWhiteSpace(destination))
                throw new InvalidOperationException("请先登录软件授权账号，再同步剧集数据。");
            vm.ManagementSeriesSyncStatus = "正在读取全部 TikTok 和快手账号的本地记录…";
            var data = await read(cancellation.Token);
            var records = ManagementSeriesSync.DistinctRecords(data.Records).ToArray();
            var accounts = records.Select(record => (record.Platform, record.AccountId)).Distinct().Count();
            var detail = data.Issues.Count > 0 ? $"\n读取异常 {data.Issues.Count} 项。\n{string.Join("\n", data.Issues.Take(5))}" : "";
            if (records.Length == 0)
            {
                vm.ManagementSeriesSyncStatus = "没有可同步的剧集。";
                await InfoDialog.ShowAsync(owner, vm.ManagementSeriesSyncStatus + detail, "同步剧集数据");
                return;
            }

            if (!await ConfirmDialog.ShowAsync(owner, "同步剧集数据",
                    $"目标管理系统：{destination}\n扫描范围：本机全部快手和 TikTok 账号\n本次涉及 {accounts} 个账号，{records.Length} 部剧集。\n管理系统已有记录会跳过。{detail}",
                    600, 280, confirmText: "开始同步"))
            {
                vm.ManagementSeriesSyncStatus = "已取消同步。";
                return;
            }
            var progress = new Progress<string>(text => vm.ManagementSeriesSyncStatus = $"同步中 · {text}");
            while (records.Length > 0)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (TikTokManagementUploadRecordSyncService.ManualSyncDestination != destination)
                    throw new InvalidOperationException("管理系统地址已变更，请重新开始同步。");
                var result = await TikTokManagementUploadRecordSyncService.SyncMissingSeriesAsync(records, progress, cancellation.Token);
                var summary = $"新增 {result.Added} 部，已存在跳过 {result.Skipped} 部，失败或待核对 {result.Failed.Count} 部。";
                vm.ManagementSeriesSyncStatus = summary;
                var issues = data.Issues.Concat(result.Issues).ToArray();
                var display = summary + "\n\n" + string.Join("\n", result.AccountSummaries) +
                    (issues.Length == 0 ? "" : "\n\n" + string.Join("\n", issues.Take(10)));
                if (result.Failed.Count == 0)
                {
                    await InfoDialog.ShowAsync(owner, display, "同步剧集数据", 600, 330);
                    return;
                }
                if (!await ConfirmDialog.ShowAsync(owner, "同步剧集数据", display, 600, 380,
                        confirmText: "重试失败项", cancelText: "关闭"))
                    return;
                records = result.Failed.ToArray();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            vm.ManagementSeriesSyncStatus = "已停止同步。再次同步时会自动跳过已补录的剧集。";
        }
        catch (Exception ex)
        {
            vm.ManagementSeriesSyncStatus = ex.Message;
            await InfoDialog.ShowAsync(owner, ex.Message, "同步剧集数据");
        }
        finally
        {
            owner.Closed -= CancelOnClose;
            _managementSeriesSync = null;
            CancelManagementSeriesSync.IsVisible = false;
            vm.IsBusy = false;
        }
    }
}
