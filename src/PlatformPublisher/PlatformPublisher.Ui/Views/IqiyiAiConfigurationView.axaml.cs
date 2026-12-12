using Avalonia.Controls;
using Avalonia.Interactivity;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Iqiyi.Publishing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.Views;

public partial class IqiyiAiConfigurationView : UserControl
{
    public IqiyiAiConfigurationView()
    {
        InitializeComponent();
        DirectMode.GroupName = FixedTitleMode.GroupName = $"iqiyi-poster-{Guid.NewGuid():N}";
        TextModelPicker.DropDownOpened += (_, _) => RefreshModelList(image: false);
        ImageModelPicker.DropDownOpened += (_, _) => RefreshModelList(image: true);
    }

    private void RefreshModelList(bool image)
    {
        if (DataContext is IqiyiAiEditorViewModel vm)
            vm.RefreshChoices(image, (image ? vm.SelectedImage : vm.SelectedText)?.Id ?? "");
    }

    private void OnResetClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not IqiyiAiEditorViewModel vm || sender is not Button { Tag: string field })
            return;
        switch (field)
        {
            case "text": vm.TextPrompt = IqiyiAiDefaults.TextPrompt; break;
            case "portrait": vm.PortraitPrompt = IqiyiAiDefaults.PortraitPrompt; break;
            case "landscape": vm.LandscapePrompt = IqiyiAiDefaults.LandscapePrompt; break;
        }
    }

    private async void OnModelClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string action } || DataContext is not IqiyiAiEditorViewModel vm ||
            TopLevel.GetTopLevel(this) is not Window owner)
            return;
        try
        {
            var store = PlatformAiDefaults.Store ?? throw new InvalidOperationException("当前工作区无法保存共享模型。");
            var image = action.StartsWith("image-", StringComparison.Ordinal);
            var create = action.EndsWith("-new", StringComparison.Ordinal);
            var current = (image ? vm.SelectedImage : vm.SelectedText)?.Id;
            var id = await PlatformAiDefaultKeyEditor.EditFromWorkspaceAsync(owner, store,
                () => ClientSettingsStore.Load(), () => YunfanClientSettingsRepository.Shared.Load(), image, create, current);
            if (id is not null)
                vm.RefreshChoices(image, create ? id : current ?? "");
        }
        catch (Exception ex) { vm.Status = ex.Message; }
    }
}
