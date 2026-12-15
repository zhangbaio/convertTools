using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TikTokPublisher.Ui.Views;

public sealed class ConfirmDialog : Window
{
    private bool? _accepted;

    private ConfirmDialog(string title, string message, double width, double height, string confirmText, string cancelText,
        string? discardText = null, Func<Window, Task<string?>>? editDetails = null, Func<Window, Task<string?>>? editCommitments = null,
        Control? options = null, Func<string?>? validate = null)
    {
        Title = title;
        Width = width;
        Height = height;
        CanResize = true;
        MinWidth = Math.Min(width, discardText is null ? 280 : 360);
        MinHeight = Math.Min(height, 140);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var body = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        var ok = new Button { Content = confirmText, MinWidth = 88 };
        var cancel = new Button { Content = cancelText, MinWidth = 88 };
        ok.Click += async (_, _) =>
        {
            if (validate?.Invoke() is { } error)
            {
                await InfoDialog.ShowAsync(this, error, "请检查恢复设置", 460, 180);
                return;
            }
            _accepted = true;
            Close();
        };
        cancel.Click += (_, _) => Close();
        buttons.Children.Add(ok);
        if (editDetails is not null)
        {
            var edit = new Button { Content = "目录差异…" };
            edit.Click += async (_, _) =>
            {
                var updated = await editDetails(this);
                if (updated is not null) body.Text = updated;
            };
            buttons.Children.Add(edit);
        }
        if (editCommitments is not null)
        {
            var edit = new Button { Content = "承诺函差异…" };
            edit.Click += async (_, _) =>
            {
                var updated = await editCommitments(this);
                if (updated is not null) body.Text = updated;
            };
            buttons.Children.Add(edit);
        }
        if (discardText is not null)
        {
            var discard = new Button { Content = discardText, MinWidth = 88 };
            discard.Click += (_, _) =>
            {
                _accepted = false;
                Close();
            };
            buttons.Children.Add(discard);
        }
        buttons.Children.Add(cancel);
        Content = MessageDialogLayout.Create(options is null ? body :
            new StackPanel { Spacing = 12, Children = { options, body } }, buttons);
    }

    public static async Task<bool> ShowAsync(
        Window? owner,
        string title,
        string message,
        double width = 420,
        double height = 170,
        string confirmText = "确定",
        string cancelText = "取消",
        Func<Window, Task<string?>>? editDetails = null,
        Func<Window, Task<string?>>? editCommitments = null, Control? options = null, Func<string?>? validate = null)
    {
        var dialog = new ConfirmDialog(title, message, width, height, confirmText, cancelText, editDetails: editDetails, editCommitments: editCommitments, options: options, validate: validate);
        if (owner is not null)
            await dialog.ShowDialog(owner);
        else
            await dialog.ShowDialog(new Window());
        return dialog._accepted == true;
    }

    public static Task<bool?> ShowSaveChangesAsync(Window owner, string title, string message) =>
        ShowChoiceAsync(owner, title, message, "保存", "放弃修改");

    public static async Task<bool?> ShowChoiceAsync(
        Window owner, string title, string message, string confirmText, string alternateText)
    {
        var dialog = new ConfirmDialog(title, message, 500, 190, confirmText, "取消", alternateText);
        await dialog.ShowDialog(owner);
        return dialog._accepted;
    }
}
