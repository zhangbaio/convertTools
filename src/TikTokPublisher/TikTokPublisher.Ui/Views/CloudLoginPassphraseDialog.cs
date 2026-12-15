using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TikTokPublisher.Ui.Views;

internal sealed class CloudLoginPassphraseDialog : Window
{
    private CloudLoginPassphraseDialog(bool uploading, Func<string, bool, string?> submit, bool restoreSessions)
    {
        Title = uploading ? "设置快手备份口令" : "恢复快手登录信息";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var explanation = new TextBlock
        {
            Text = uploading
                ? "用至少 12 个字符的口令加密快手登录信息（含已保存的手机号、密码和登录状态）。恢复时需要此口令。"
                : "请输入上传这份快手备份时设置的口令。",
            TextWrapping = TextWrapping.Wrap,
        };
        var password = PasswordBox("备份口令");
        var fields = new StackPanel { Spacing = 10, Children = { explanation, password } };
        TextBox? confirmation = null;
        var replace = new CheckBox { Content = "用云端登录状态替换本机已有登录状态" };
        if (uploading)
        {
            confirmation = PasswordBox("再次输入备份口令");
            fields.Children.Add(confirmation);
        }
        else if (restoreSessions)
        {
            fields.Children.Add(replace);
        }

        var status = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        fields.Children.Add(status);
        var ok = new Button { Content = uploading ? "加密并继续" : "解密并继续", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        ok.Click += async (_, _) =>
        {
            var secret = password.Text ?? "";
            if (string.IsNullOrWhiteSpace(secret) || confirmation is not null && secret.Length < 12)
            {
                status.Text = uploading ? "备份口令至少需要 12 个字符。" : "请输入备份口令。";
                return;
            }
            if (confirmation is not null && secret != confirmation.Text)
            {
                status.Text = "两次输入的备份口令不一致。";
                return;
            }

            var replaceExisting = replace.IsChecked == true;
            ok.IsEnabled = cancel.IsEnabled = fields.IsEnabled = false;
            try
            {
                var error = await Task.Run(() => submit(secret, replaceExisting));
                if (!IsVisible)
                    return;
                status.Text = error ?? "";
                if (status.Text.Length == 0)
                {
                    password.Clear();
                    confirmation?.Clear();
                    Close(true);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                status.Text = ex.Message;
            }
            finally
            {
                ok.IsEnabled = cancel.IsEnabled = fields.IsEnabled = true;
            }
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, ok },
        };
        Content = new StackPanel { Margin = new Thickness(20), Spacing = 12, Children = { fields, buttons } };
        Opened += (_, _) => password.Focus();
    }

    public static async Task<bool> ShowAsync(Window? owner, bool uploading, Func<string, bool, string?> submit, bool restoreSessions = true)
    {
        var dialog = new CloudLoginPassphraseDialog(uploading, submit, restoreSessions);
        return await dialog.ShowDialog<bool>(owner ?? new Window());
    }

    private static TextBox PasswordBox(string label)
    {
        var box = new TextBox { Watermark = label, PasswordChar = '●', MaxLength = 256 };
        AutomationProperties.SetName(box, label);
        return box;
    }
}
