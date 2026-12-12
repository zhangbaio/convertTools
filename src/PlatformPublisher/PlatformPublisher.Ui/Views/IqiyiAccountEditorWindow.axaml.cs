using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PlatformPublisher.Iqiyi.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class IqiyiAccountEditorWindow : Window
{
    private readonly IqiyiAccount _account;

    public IqiyiAccountEditorWindow(IqiyiAccount? account)
    {
        _account = account ?? new(Guid.NewGuid(), "");
        InitializeComponent();
        AccountNameInput.Text = _account.Name;
        PlatformIdInput.Text = _account.PlatformId;
        ProjectRootInput.Text = _account.ProjectRoot;
        OutputRootInput.Text = _account.OutputRoot;
    }

    private void OnSaveClick(object? sender, RoutedEventArgs args)
    {
        try
        {
            var name = Clean(AccountNameInput);
            if (name.Length == 0)
                throw new InvalidOperationException("请填写账号名称。");
            Close(_account with
            {
                Name = name, PlatformId = Clean(PlatformIdInput),
                ProjectRoot = Folder(ProjectRootInput), OutputRoot = Folder(OutputRootInput)
            });
        }
        catch (Exception ex) { ErrorText.Text = ex.Message; }
    }

    private async void OnFolderClick(object? sender, RoutedEventArgs args)
    {
        var target = sender is Button { Tag: "project" } ? ProjectRootInput : OutputRootInput;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择目录" });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
                target.Text = path;
        }
        catch (Exception ex) { ErrorText.Text = ex.Message; }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs args) => Close();

    private static string Clean(TextBox input) => input.Text?.Trim() ?? "";
    private static string Folder(TextBox input) => Clean(input) is { Length: > 0 } value ? Path.GetFullPath(value) : "";
}
