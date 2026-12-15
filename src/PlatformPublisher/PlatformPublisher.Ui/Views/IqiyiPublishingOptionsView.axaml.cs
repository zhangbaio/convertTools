using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PlatformPublisher.Desktop.ViewModels;

namespace PlatformPublisher.Desktop.Views;

public partial class IqiyiPublishingOptionsView : UserControl
{
    public IqiyiPublishingOptionsView() => InitializeComponent();

    private async void OnMaterialClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string key } ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage ||
            DataContext is not IqiyiOptionsViewModel options)
            return;
        try
        {
            MaterialError.IsVisible = false;
            var imagePatterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.webp" };
            var patterns = key switch
            {
                "Trailer" => ["*.mp4", "*.mov", "*.m4v", "*.mkv", "*.avi", "*.flv", "*.wmv", "*.webm"],
                "Copyright" => [.. imagePatterns, "*.pdf"],
                _ => imagePatterns
            };
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择发布材料",
                FileTypeFilter = [new FilePickerFileType("发布材料") { Patterns = patterns }]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path)
                return;
            switch (key)
            {
                case "Portrait": options.PortraitPoster = path; break;
                case "Landscape": options.LandscapePoster = path; break;
                case "Stamp": options.StampImage = path; break;
                case "Copyright": options.CopyrightDocument = path; break;
                case "Project": options.ProjectImage = path; break;
                case "Trailer": options.Trailer = path; break;
            }
        }
        catch (Exception ex)
        {
            MaterialError.Text = $"无法选择材料：{ex.Message}";
            MaterialError.IsVisible = true;
        }
    }
}
