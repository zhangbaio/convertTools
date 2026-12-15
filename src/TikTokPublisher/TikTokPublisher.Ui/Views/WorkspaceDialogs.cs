using Avalonia.Controls;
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
            Title = "首次使用独立工作区", Width = 560, Height = 265, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        bool? choice = null;
        Button Option(string title, bool adopt)
        {
            var button = new Button { Content = title, Classes = { adopt ? "primaryAction" : "secondaryAction" } };
            button.Click += (_, _) => { choice = adopt; dialog.Close(); };
            return button;
        }
        dialog.Content = new StackPanel
        {
            Margin = new(24), Spacing = 16,
            Children =
            {
                new TextBlock { Text = $"为「{account}」设置本机工作区", FontSize = 19, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "检测到旧版业务数据。沿用时会先备份主库和账号清单，再将原目录绑定到此账号。视频和工作目录保持原位。选择空白工作区会保留旧文件，但不再自动导入。其他软件账号将使用独立目录。", TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10, Children = { Option("创建空白工作区", false), Option("备份并沿用旧数据", true) } }
            }
        };
        dialog.Closed += (_, _) => completion.TrySetResult(choice);
        dialog.Show();
        return completion.Task;
    }

    public static async Task ExitAsync(Window? owner, bool switchAccount)
    {
        if (owner == null || ClientWorkspace.ExitRequested) return;
        var title = switchAccount ? "更换工作区账号" : "退出登录";
        if (!await ConfirmDialog.ShowAsync(owner, title, "将停止当前工作区的后台任务并保存进度。" +
            (switchAccount ? "客户端将自动重启，请登录另一个软件账号。" : "客户端将关闭，本地数据会保留。"),
            490, 205, switchAccount ? "重启并更换账号" : "退出登录")) return;
        ClientWorkspace.RequestExit(switchAccount);
        owner.Close();
    }
}
