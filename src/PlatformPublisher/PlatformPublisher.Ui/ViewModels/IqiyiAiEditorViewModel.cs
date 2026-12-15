using CommunityToolkit.Mvvm.ComponentModel;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Iqiyi.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class IqiyiAiEditorViewModel : ObservableObject
{
    [ObservableProperty] private string _textPrompt = IqiyiAiDefaults.TextPrompt;
    [ObservableProperty] private string _portraitPrompt = IqiyiAiDefaults.PortraitPrompt;
    [ObservableProperty] private string _landscapePrompt = IqiyiAiDefaults.LandscapePrompt;
    [ObservableProperty] private string _categoryOptions = "";
    [ObservableProperty] private string _audienceOptions = "";
    [ObservableProperty] private string _tagOptions = "";
    [ObservableProperty] private IqiyiPosterMode _posterMode;
    [ObservableProperty] private IReadOnlyList<IqiyiModelChoice> _textChoices = [];
    [ObservableProperty] private IReadOnlyList<IqiyiModelChoice> _imageChoices = [];
    [ObservableProperty] private IqiyiModelChoice? _selectedText;
    [ObservableProperty] private IqiyiModelChoice? _selectedImage;
    [ObservableProperty] private string _status = "";

    public bool IsDirect
    {
        get => PosterMode == IqiyiPosterMode.Direct;
        set { if (value) PosterMode = IqiyiPosterMode.Direct; }
    }

    public bool IsFixedTitle
    {
        get => PosterMode == IqiyiPosterMode.FixedTitle;
        set { if (value) PosterMode = IqiyiPosterMode.FixedTitle; }
    }

    partial void OnPosterModeChanged(IqiyiPosterMode value)
    {
        OnPropertyChanged(nameof(IsDirect));
        OnPropertyChanged(nameof(IsFixedTitle));
    }

    public void Load(IqiyiAiOptions? options)
    {
        var effective = IqiyiAiSnapshot.Create(options).Options;
        TextPrompt = effective.TextPrompt;
        PortraitPrompt = effective.PortraitPrompt;
        LandscapePrompt = effective.LandscapePrompt;
        CategoryOptions = effective.CategoryOptions;
        AudienceOptions = effective.AudienceOptions;
        TagOptions = effective.TagOptions;
        PosterMode = effective.PosterMode;
        LoadChoices(effective.TextModelId, effective.ImageModelId);
    }

    public void RefreshChoices(bool image, string id) =>
        LoadChoices(image ? SelectedText?.Id ?? "" : id, image ? id : SelectedImage?.Id ?? "");

    public IqiyiAiOptions Capture()
    {
        IqiyiAiService.ParseOptions(CategoryOptions);
        IqiyiAiService.ParseOptions(AudienceOptions);
        IqiyiAiService.ParseOptions(TagOptions);
        return new(SelectedText?.Id ?? "", SelectedImage?.Id ?? "", PosterMode,
            Override(TextPrompt, IqiyiAiDefaults.TextPrompt), Override(PortraitPrompt, IqiyiAiDefaults.PortraitPrompt),
            Override(LandscapePrompt, IqiyiAiDefaults.LandscapePrompt), CategoryOptions.Trim(), AudienceOptions.Trim(), TagOptions.Trim());
    }

    private void LoadChoices(string textId, string imageId)
    {
        try
        {
            var catalog = IqiyiSharedAiCatalog.Load();
            TextChoices = BuildChoices(catalog.TextPresets.Select(item => new IqiyiModelChoice(item.Model.Id, item.Name)),
                textId, catalog.DefaultTextPresetId);
            ImageChoices = BuildChoices(catalog.ImagePresets.Select(item => new IqiyiModelChoice(item.Model.Id, item.Name)),
                imageId, catalog.DefaultImagePresetId);
            Status = "";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            TextChoices = BuildChoices([], textId, "");
            ImageChoices = BuildChoices([], imageId, "");
            Status = "暂时无法读取共享模型，已保留本方案的模型选择。";
        }
        SelectedText = TextChoices.First(item => item.Id == textId);
        SelectedImage = ImageChoices.First(item => item.Id == imageId);
    }

    private static IReadOnlyList<IqiyiModelChoice> BuildChoices(IEnumerable<IqiyiModelChoice> models,
        string active, string defaultId)
    {
        var entries = models.ToList();
        var defaultName = entries.FirstOrDefault(item => item.Id == defaultId)?.Name;
        entries.Insert(0, new("", defaultName is null ? "跟随系统默认" : $"跟随系统默认 · {defaultName}"));
        if (entries.All(item => item.Id != active))
            entries.Add(new(active, $"模型不可用 · {active}"));
        return entries;
    }

    private static string Override(string prompt, string defaultPrompt) =>
        string.Equals(prompt.Trim(), defaultPrompt, StringComparison.Ordinal) ? "" : prompt.Trim();
}

public sealed record IqiyiModelChoice(string Id, string Name);
