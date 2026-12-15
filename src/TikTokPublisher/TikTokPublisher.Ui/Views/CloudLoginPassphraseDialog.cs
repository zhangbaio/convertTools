using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TikTokPublisher.Ui.Views;

internal sealed class CloudLoginPassphraseDialog : Window
{
    private CloudLoginPassphraseDialog(Func<string, bool, string?> submit, bool restoreSessions)
    {
        Title = "恢复旧版快手登录信息";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var explanation = new TextBlock
        {
            Text = "此备份由旧版软件加密。可输入原口令，或在原电脑用新版重新上传后免口令恢复。",
            TextWrapping = TextWrapping.Wrap,
        };
        var password = PasswordBox("备份口令");
        var fields = new StackPanel { Spacing = 10, Children = { explanation, password } };
        var replace = new CheckBox { Content = "用云端登录状态替换本机已有登录状态" };
        if (restoreSessions)
        {
            fields.Children.Add(replace);
        }

        var status = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        fields.Children.Add(status);
        var ok = new Button { Content = "解密并继续", IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        ok.Click += async (_, _) =>
        {
            var secret = password.Text ?? "";
            if (string.IsNullOrWhiteSpace(secret))
            {
                status.Text = "请输入原备份口令。";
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

    public static async Task<bool> ShowAsync(Window? owner, Func<string, bool, string?> submit, bool restoreSessions = true)
    {
        var dialog = new CloudLoginPassphraseDialog(submit, restoreSessions);
        return await dialog.ShowDialog<bool>(owner ?? new Window());
    }

    private static TextBox PasswordBox(string label)
    {
        var box = new TextBox { Watermark = label, PasswordChar = '●', MaxLength = 256 };
        AutomationProperties.SetName(box, label);
        return box;
    }
}
