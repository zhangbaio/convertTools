using Avalonia.Controls;
using PublisherShared.Licensing.Ui;
using Avalonia.Layout;
using Avalonia.Media;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public static class WorkspaceDialogs
{
    public static Task<bool?> ConfirmMigrationAsync(string account)
    {
        var completion = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new Window
        {
            Title = "设置本机工作区", Width = 560, Height = 300, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        bool? choice = null;
        Button Option(string title, bool adopt)
        {
            var button = new Button { Content = title, Classes = { adopt ? "primaryAction" : "secondaryAction" } };
            button.Click += async (_, _) =>
            {
                if (!adopt && !await ConfirmDialog.ShowAsync(dialog, "创建空白工作区",
                        "空白工作区不会载入旧目录里的平台登录态。登录文件仍留在原处。",
                        480, 190, "创建空白工作区", "返回"))
                    return;
                choice = adopt;
                dialog.Close();
            };
            return button;
        }
        dialog.Content = new StackPanel
        {
            Margin = new(24), Spacing = 16,
            Children =
            {
                new TextBlock { Text = $"为「{account}」设置本机工作区", FontSize = 19, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "检测到旧版业务数据。沿用时会先备份主库和账号清单，再将原目录绑定到此账号。视频、工作目录和已有登录态都保持原位。创建空白工作区不会载入这些登录态，旧文件仍留在原处。其他软件账号将使用独立目录。", TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10, Children = { Option("创建空白工作区", false), Option("备份并沿用旧数据", true) } }
            }
        };
        dialog.Closed += (_, _) => completion.TrySetResult(choice);
        dialog.Show();
        return completion.Task;
    }

    public static async Task<LicenseLoginDialogResult?> SwitchAsync(Window? owner, string server, string account)
    {
        if (owner == null || ClientWorkspace.ExitRequested) return null;
        var result = await LicenseLoginDialog.ShowAsync(owner, server, account, "",
            "请输入软件账号和密码。登录当前账号将直接刷新授权。", saveImmediately: ClientWorkspace.Matches);
        if (result == null || ClientWorkspace.Matches(result.State)) return result;

        await WorkspaceSwitchService.SwitchAsync(owner, result.State);
        return null;
    }

    public static async Task LogoutAsync(Window? owner)
    {
        if (owner == null || ClientWorkspace.ExitRequested) return;
        if (!await ConfirmDialog.ShowAsync(owner, "退出登录",
            "将停止当前工作区的后台任务并保存进度。客户端将关闭，本地数据会保留。",
            490, 205, "退出登录")) return;
        ClientWorkspace.RequestExit(false);
        owner.Close();
    }
}
