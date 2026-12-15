using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using PublisherShared.Licensing;
using PublisherShared.Scheduling;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public sealed class WorkspaceSwitchService
{
    private static readonly ConditionalWeakTable<Window, WorkspaceSwitchService> Hosts = new();
    private readonly Func<bool> _busy;
    private readonly Func<Task<bool>> _stop;
    private readonly Func<Task> _open;
    private static bool _switching;

    private WorkspaceSwitchService(Func<bool> busy, Func<Task<bool>> stop, Func<Task> open) =>
        (_busy, _stop, _open) = (busy, stop, open);

    public static void Bind(Window owner, Func<bool> busy, Func<Task<bool>> stop, Func<Task> open) =>
        Hosts.Add(owner, new(busy, stop, open));

    public static async Task SwitchAsync(Window owner, LicenseState next)
    {
        if (_switching || !Hosts.TryGetValue(owner, out var host) ||
            Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow != owner)
        {
            await ClientWorkspace.RevokeUnusedAsync(next);
            return;
        }

        _switching = true;
        var switched = false;
        var mode = desktop.ShutdownMode;
        var size = owner.Bounds.Size;
        var position = owner.Position;
        var state = owner.WindowState;
        Window? progress = null;
        try
        {
            if (host._busy() && !await ConfirmDialog.ShowAsync(owner, "切换账号",
                "当前有任务正在运行。切换账号将停止任务并保存进度，是否继续？", 480, 205, "确认切换"))
                return;

            async Task<bool> StopAsync()
            {
                if (desktop.MainWindow != owner || !owner.IsVisible) return false;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                progress = new Window
                {
                    Title = "切换账号", Width = 340, Height = 100, CanResize = false,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = new TextBlock { Text = "正在切换账号，请稍候…", Margin = new Thickness(24) }
                };
                progress.Closing += (_, args) => args.Cancel = _switching;
                progress.Show();
                return await host._stop();
            }

            async Task OpenAsync()
            {
                MediaProcessGroup.BeginWorkspace();
                await host._open();
            }

            switched = await ClientWorkspace.SwitchAsync(next, WorkspaceDialogs.ConfirmMigrationAsync, StopAsync, OpenAsync);
            if (switched && desktop.MainWindow is { } window)
            {
                if (state == WindowState.Normal)
                {
                    window.WindowState = WindowState.Normal;
                    window.Width = size.Width;
                    window.Height = size.Height;
                    window.Position = position;
                }
                else window.WindowState = state;
                desktop.ShutdownMode = mode;
                if (progress?.Content is TextBlock message)
                {
                    message.Text = "账号切换成功";
                    progress.Activate();
                    await Task.Delay(600);
                }
                if (window.IsVisible) window.Activate();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("工作区切换失败：{0}", ex.GetType().Name);
            if (switched) return;
            if (desktop.MainWindow is { IsVisible: true } current)
                await InfoDialog.ShowAsync(current, "切换失败，已保留原账号。请检查工作区目录和授权状态。", "切换账号");
            else
            {
                if (progress != null)
                    await InfoDialog.ShowAsync(progress, "无法加载工作区，请重新打开客户端。", "切换账号");
                desktop.Shutdown();
            }
        }
        finally
        {
            _switching = false;
            desktop.ShutdownMode = mode;
            progress?.Close();
            if (!switched) await ClientWorkspace.RevokeUnusedAsync(next);
        }
    }
}
