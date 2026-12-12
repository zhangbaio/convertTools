using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Iqiyi.Publishing;

namespace PlatformPublisher.Desktop.Views;

public partial class IqiyiTaskEditorWindow : Window
{
    private readonly IqiyiWorkspaceViewModel _workspace;
    private readonly IqiyiQueueItem _item;
    private readonly IqiyiOptionsViewModel _options = new();
    private IqiyiReviewStatus? _textReview;
    private IqiyiReviewStatus? _posterReview;

    public IqiyiTaskEditorWindow(IqiyiQueueItem item, IqiyiWorkspaceViewModel workspace)
    {
        _workspace = workspace;
        _item = item;
        InitializeComponent();
        SourceLabel.Text = item.ProjectDirectory;
        VideoFolder.Text = item.VideoDirectory;
        SeriesTitle.Text = item.Fields.Title;
        Synopsis.Text = item.Fields.Synopsis;
        Recommendation.Text = item.Fields.Recommendation;
        Category.Text = item.Fields.CategoryOrAudience;
        Tags.Text = item.Fields.Tags;
        _options.Load(item.Fields.DramaType, item.Fields.Rights, item.Materials);
        OptionsView.DataContext = _options;
        if (item.Report is { } report)
        {
            Preview.IsExpanded = report.Errors.Count > 0;
            EpisodeList.ItemsSource = report.Episodes;
            Validation.Text = string.Join(Environment.NewLine, report.Errors.Concat(report.Warnings));
        }
        else
            Validation.Text = "请在队列勾选本剧并运行预检。";
        Status.Text = item.Message;
        LoadAiPreviews(item);
        Closed += (_, _) =>
        {
            (AiPortraitPreview.Source as IDisposable)?.Dispose();
            (AiLandscapePreview.Source as IDisposable)?.Dispose();
        };
    }

    private void OnSaveClick(object? sender, RoutedEventArgs args)
    {
        try
        {
            var title = Clean(SeriesTitle);
            if (title.Length == 0)
                throw new InvalidOperationException("请填写剧名。");
            var fields = new IqiyiSeriesFields(title, Clean(Synopsis), Clean(Recommendation), _options.DramaType,
                Clean(Category), Clean(Tags), _options.ReadRights());
            var materials = _options.ReadMaterials();
            string Absolute(string path) => path.Length == 0 ? "" : Path.GetFullPath(path, _item.ProjectDirectory);
            materials = new(Absolute(materials.PortraitPoster), Absolute(materials.LandscapePoster),
                Absolute(materials.StampImage), Absolute(materials.CopyrightDocument), Absolute(materials.ProjectImage),
                Absolute(materials.Trailer));
            _workspace.SaveForm(_item, fields, materials, Absolute(Clean(VideoFolder)), _textReview, _posterReview);
            Close();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void OnVideoFolderClick(object? sender, RoutedEventArgs args)
    {
        try
        {
            var folder = await StorageProvider.TryGetFolderFromPathAsync(_item.Report?.VideoDirectory ?? _item.ProjectDirectory);
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择剧集分集目录", SuggestedStartLocation = folder
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
                VideoFolder.Text = path;
        }
        catch (Exception ex) { Status.Text = $"无法选择分集目录：{ex.Message}"; }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs args) => Close();

    private void LoadAiPreviews(IqiyiQueueItem item)
    {
        if (item.AiText is { Review: IqiyiReviewStatus.Pending } text)
        {
            AiTextReviewPanel.IsVisible = true;
            AiTextPreview.Text = $"{text.Title}\n{text.Description}\n推荐语：{text.Recommendation}" +
                (text.SingleCode.Length == 0 ? "" : $"\n分类或受众：{text.SingleCode}") +
                (text.TagCodes.Count == 0 ? "" : $"\n标签：{string.Join("、", text.TagCodes)}");
        }
        if (item.AiPoster is { Review: IqiyiReviewStatus.Pending } posters)
        {
            AiPosterReviewPanel.IsVisible = true;
            PosterTitlePreview.Text = $"海报标题 · {posters.Title}";
            try
            {
                AiPortraitPreview.Source = new Bitmap(posters.Portrait);
                AiLandscapePreview.Source = new Bitmap(posters.Landscape);
            }
            catch (Exception)
            {
                PosterTitlePreview.Text += " · 预览文件无法读取，请弃用后重新生成。";
                ApplyAiPosterButton.IsEnabled = false;
            }
        }
    }

    private void OnApplyAiTextClick(object? sender, RoutedEventArgs args)
    {
        if (_item.AiText is not { } text)
            return;
        SeriesTitle.Text = text.Title;
        Synopsis.Text = text.Description;
        Recommendation.Text = text.Recommendation;
        if (text.SingleCode.Length > 0)
            Category.Text = text.SingleCode;
        if (text.TagCodes.Count > 0)
            Tags.Text = string.Join("、", text.TagCodes);
        _textReview = IqiyiReviewStatus.Applied;
        Status.Text = "已载入 AI 文本，保存表单后生效。";
    }

    private void OnDiscardAiTextClick(object? sender, RoutedEventArgs args)
    {
        if (_textReview == IqiyiReviewStatus.Applied)
        {
            SeriesTitle.Text = _item.Fields.Title;
            Synopsis.Text = _item.Fields.Synopsis;
            Recommendation.Text = _item.Fields.Recommendation;
            Category.Text = _item.Fields.CategoryOrAudience;
            Tags.Text = _item.Fields.Tags;
        }
        _textReview = IqiyiReviewStatus.Discarded;
        Status.Text = "保存表单后弃用本次 AI 文本。";
    }

    private void OnApplyAiPosterClick(object? sender, RoutedEventArgs args)
    {
        if (_item.AiPoster is not { } poster)
            return;
        _options.PortraitPoster = poster.Portrait;
        _options.LandscapePoster = poster.Landscape;
        _posterReview = IqiyiReviewStatus.Applied;
        Status.Text = "已载入 AI 海报，保存表单后生效。";
    }

    private void OnDiscardAiPosterClick(object? sender, RoutedEventArgs args)
    {
        if (_posterReview == IqiyiReviewStatus.Applied)
        {
            _options.PortraitPoster = _item.Materials.PortraitPoster;
            _options.LandscapePoster = _item.Materials.LandscapePoster;
        }
        _posterReview = IqiyiReviewStatus.Discarded;
        Status.Text = "保存表单后弃用本次 AI 海报。";
    }

    private static string Clean(TextBox box) => box.Text?.Trim() ?? "";
}
