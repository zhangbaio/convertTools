using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using ShortDrama.Core.Models;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static void ThrowIfPlayletAuthorizationFailed(string? reason, string projectName)
    {
        if (!ShortDrama.Infrastructure.Automation.PlayletDramaClient.IsAuthorizationFailure(reason)) return;
        var message = $"《{projectName}》下载失败：{reason}";
        Avalonia.Threading.Dispatcher.UIThread.Post(() => TikTokPublisher.Ui.Views.InfoDialog.ShowNotice(
            "红果短剧下载器授权检查失败", message + "\n已停止本剧下载。请在下载设置中测试连接，恢复后重试原任务。"));
        throw new InvalidOperationException(message);
    }

    private async Task ValidateKuaishouDownloadAsync(PublishJob job, PublishJobRowViewModel? row,
        bool allowDownload, CancellationToken ct)
    {
        var dirs = KuaishouArtifactColumnStatusReader.ResolveDirectories(job.ProjectDirectory);
        void Log(string text) => AppendActivityLog(text, job.ProjectName);

        async Task RepairAsync(int[] episodes, CancellationToken token)
        {
            await UpdateStepStateAsync(job, row, "download", "下载剧集", PublishJobStepStatus.Running,
                $"补下载 {episodes.Length} 集");
            var existing = KuaishouDownloadCheck.Inspect(job).Files;
            var destination = existing.Count == 0 ? dirs.SourceDirectory : Path.GetDirectoryName(existing.Values.First())!;
            var staging = Directory.CreateTempSubdirectory("kuaishou-download-");
            try
            {
                var result = await _dramaDownloader.RedownloadEpisodesAsync(
                    dirs.SourceDirectory, staging.FullName, episodes, new Progress<string>(Log), token);
                token.ThrowIfCancellationRequested();
                if (result.RateLimit is { } limit)
                    throw new DramaDownloadRateLimitException(limit);
                if (!result.Ok)
                {
                    ThrowIfPlayletAuthorizationFailed(result.Message, job.ProjectName);
                    Log(result.Message ?? "补下载未完成。");
                }
                foreach (var number in episodes)
                {
                    token.ThrowIfCancellationRequested();
                    var file = Path.Combine(staging.FullName, $"第{number}集.mp4");
                    if (!File.Exists(file) || !await _dramaDownloader.HasFfmpegSupportedVideoAsync(file, token))
                        continue;
                    var target = existing.GetValueOrDefault(number) ?? Path.Combine(destination, Path.GetFileName(file));
                    var temporary = target + "." + Guid.NewGuid().ToString("N") + ".part";
                    try
                    {
                        File.Copy(file, temporary);
                        token.ThrowIfCancellationRequested();
                        File.Move(temporary, target, overwrite: true);
                    }
                    finally { File.Delete(temporary); }
                }
            }
            finally
            {
                try { staging.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log("补下载临时文件清理失败：" + ex.Message);
                }
            }
        }

        try
        {
            if (allowDownload)
                await UpdateStepStateAsync(job, row, "download", "下载剧集", PublishJobStepStatus.Running, "正在校验分集");
            var canRepair = allowDownload && !KuaishouDownloadPolicy.ShouldSkip(job.ProjectDirectory);
            await KuaishouDownloadCheck.ValidateAsync(job, _dramaDownloader.HasFfmpegSupportedVideoAsync,
                canRepair ? RepairAsync : null, Log, ct);
            if (allowDownload)
                await UpdateStepStateAsync(job, row, "download", "下载剧集", PublishJobStepStatus.Succeeded, "完整性校验通过");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            job.Status = PublishJobStatus.Failed;
            job.StatusMessage = ex.Message;
            await UpdateStepStateAsync(job, row, "download", "下载剧集", PublishJobStepStatus.Failed, ex.Message);
            Log($"下载完整性校验失败：{ex.Message}");
            throw;
        }
    }
}
