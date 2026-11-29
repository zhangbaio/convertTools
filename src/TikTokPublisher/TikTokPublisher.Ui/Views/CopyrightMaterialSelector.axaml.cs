using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Interactivity;
using Avalonia.Media;
using TikTokPublisher.Core.Publishing;

namespace TikTokPublisher.Ui.Views;

public partial class CopyrightMaterialSelector : UserControl
{
    private bool _isLoading;

    public CopyrightMaterialSelector()
    {
        InitializeComponent();
        UpdateMinimumStatus();
    }

    public string RoleReferenceMode =>
        (RoleReferenceModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "local";

    public bool RoleReferenceFallback => RoleReferenceFallbackBox.IsChecked == true;

    public void LoadRoleReferenceSettings(string? mode, bool fallback)
    {
        RoleReferenceSettingsPanel.IsVisible = true;
        RoleReferenceModeBox.SelectedIndex = string.Equals(mode, "ai_full_review", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        RoleReferenceFallbackBox.IsChecked = fallback;
        RoleReferenceFallbackBox.IsVisible = RoleReferenceMode == "ai_full_review";
    }

    private void OnRoleReferenceModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (RoleReferenceFallbackBox is { } fallback)
            fallback.IsVisible = RoleReferenceMode == "ai_full_review";
    }

    public bool UploadAiScriptOutlineWithScreenshots
    {
        get => AiScreenshotsMaterialBox.IsChecked == true &&
               UploadAiScriptOutlineWithScreenshotsBox.IsChecked == true;
        set => UploadAiScriptOutlineWithScreenshotsBox.IsChecked = value;
    }

    public bool UploadSourceInfoRoleSceneScreenshot
    {
        get => SourceInfoMaterialBox.IsChecked == true &&
               UploadSourceInfoRoleSceneScreenshotBox.IsChecked == true;
        set => UploadSourceInfoRoleSceneScreenshotBox.IsChecked = value;
    }

    public bool UploadSourceInfoRoleVector
    {
        get => SourceInfoMaterialBox.IsChecked == true &&
               UploadSourceInfoRoleVectorBox.IsChecked == true;
        set => UploadSourceInfoRoleVectorBox.IsChecked = value;
    }

    public void Load(
        IEnumerable<string>? values,
        bool uploadAiScriptOutlineWithScreenshots,
        bool uploadSourceInfoRoleVector,
        bool uploadSourceInfoRoleSceneScreenshot)
    {
        _isLoading = true;
        try
        {
            var selected = new HashSet<string>(
                TikTokPublishConstants.NormalizeAccountCopyrightMaterialTypes(values),
                StringComparer.Ordinal);
            ProductionAgreementMaterialBox.IsChecked = selected.Contains("production_agreement");
            FilingLicenseMaterialBox.IsChecked = selected.Contains("filing_or_distribution_license");
            AiScreenshotsMaterialBox.IsChecked = selected.Contains("ai_generation_screenshots");
            EditingProjectMaterialBox.IsChecked = selected.Contains("editing_project_files");
            SourceInfoMaterialBox.IsChecked = selected.Contains("source_file_information");
            UploadAiScriptOutlineWithScreenshotsBox.IsChecked =
                AiScreenshotsMaterialBox.IsChecked == true && uploadAiScriptOutlineWithScreenshots;
            UploadSourceInfoRoleVectorBox.IsChecked =
                SourceInfoMaterialBox.IsChecked == true && uploadSourceInfoRoleVector;
            UploadSourceInfoRoleSceneScreenshotBox.IsChecked =
                SourceInfoMaterialBox.IsChecked == true && uploadSourceInfoRoleSceneScreenshot;
        }
        finally
        {
            _isLoading = false;
            UpdateMinimumStatus();
        }
    }

    public void Clear()
    {
        _isLoading = true;
        try
        {
            ProductionAgreementMaterialBox.IsChecked = false;
            FilingLicenseMaterialBox.IsChecked = false;
            AiScreenshotsMaterialBox.IsChecked = false;
            EditingProjectMaterialBox.IsChecked = false;
            SourceInfoMaterialBox.IsChecked = false;
            UploadAiScriptOutlineWithScreenshotsBox.IsChecked = false;
            UploadSourceInfoRoleVectorBox.IsChecked = false;
            UploadSourceInfoRoleSceneScreenshotBox.IsChecked = false;
        }
        finally
        {
            _isLoading = false;
            UpdateMinimumStatus();
        }
    }

    public List<string> GetSelectedMaterialTypes()
    {
        var result = new List<string>();
        if (ProductionAgreementMaterialBox.IsChecked == true) result.Add("production_agreement");
        if (FilingLicenseMaterialBox.IsChecked == true) result.Add("filing_or_distribution_license");
        if (AiScreenshotsMaterialBox.IsChecked == true) result.Add("ai_generation_screenshots");
        if (EditingProjectMaterialBox.IsChecked == true) result.Add("editing_project_files");
        if (SourceInfoMaterialBox.IsChecked == true) result.Add("source_file_information");
        return result;
    }

    public event Action<string, IBrush?>? MinimumStatusChanged;

    public void UseExternalOverview()
    {
        MaterialOverview.IsVisible = false;
        UpdateMinimumStatus();
    }

    private void OnSelectMinimumStandardClick(object? sender, RoutedEventArgs e) => SelectMinimumStandard();

    public void SelectMinimumStandard()
    {
        _isLoading = true;
        try
        {
            ProductionAgreementMaterialBox.IsChecked = true;
            FilingLicenseMaterialBox.IsChecked = false;
            AiScreenshotsMaterialBox.IsChecked = false;
            EditingProjectMaterialBox.IsChecked = false;
            SourceInfoMaterialBox.IsChecked = false;
            UploadAiScriptOutlineWithScreenshotsBox.IsChecked = false;
            UploadSourceInfoRoleVectorBox.IsChecked = false;
            UploadSourceInfoRoleSceneScreenshotBox.IsChecked = false;
        }
        finally
        {
            _isLoading = false;
            UpdateMinimumStatus();
        }
    }

    private IStorageProvider? Storage => TopLevel.GetTopLevel(this)?.StorageProvider;

    private void OnMaterialFormSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        if (width <= 0)
            return;

        MaterialForm.Width = Math.Min(width, MaterialForm.MaxWidth);
        var columns = width < 580 ? 1 : 2;
        AgreementPeopleRow.Columns = columns;
        RoleVectorPeopleRow.Columns = columns;
    }

    private async void OnBrowseProofSealClick(object? sender, RoutedEventArgs e)
    {
        if (Storage is null) return;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择公司印章图片",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("印章图片")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"],
                },
            ],
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            ProofSealPathBox.Text = path;
    }

    private void OnMaterialSelectionChanged(object? sender, RoutedEventArgs e)
    {
        if (_isLoading)
            return;

        UpdateMinimumStatus();
    }

    private void UpdateMinimumStatus()
    {
        var selected = GetSelectedMaterialTypes();
        var coreCount = selected.Count(TikTokPublishConstants.CoreCopyrightMaterialTypes.Contains);
        var auxiliaryCount = selected.Count(TikTokPublishConstants.AuxiliaryCopyrightMaterialTypes.Contains);

        var status = coreCount > 0 ? $"✓ 已满足最低标准：已选择 {coreCount} 项核心材料"
            : auxiliaryCount >= 2 ? $"✓ 已满足最低标准：已选择 {auxiliaryCount} 项辅助材料"
            : auxiliaryCount == 1 ? "尚未满足最低标准：还需选择 1 项辅助材料"
            : "尚未满足最低标准：请选择 1 项核心材料或 2 项辅助材料";
        MinimumStatusText.Text = status;
        MinimumStatusText.Foreground = Brush.Parse(coreCount > 0 || auxiliaryCount >= 2 ? "#16803C" : "#C2410C");
        MinimumStatusChanged?.Invoke(status, MinimumStatusText.Foreground);
    }
}
