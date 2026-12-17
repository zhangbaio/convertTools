using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using WorkspaceViewModel = PlatformPublisher.Desktop.ViewModels.MainWindowViewModel;
using ChannelsAccount = ChannelsPublisher.Core.Models.PublishAccount;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Services;
using TikTokPublisher.Ui.Views;
using AccountStore = ChannelsPublisher.Core.Services.AccountStore;

namespace PlatformPublisher.Desktop.Views;

public partial class KuaishouPersonalConfigDialog : UserControl
{
    private KuaishouPersonalConfig _config = new();
    private string _commitmentPdfPath = "";
    private PublishPlatform _platform = PublishPlatform.KuaishouPersonalRevenue;
    private ChannelsAccount? _account;
    private readonly Dictionary<PublishPlatform, (string Workspace, string Archive)> _directoryDrafts = new();
    private PublishPlatform? _directoryPlatform;
    private readonly Control[] _editableFields;
    private string[] _cleanValues = [];
    private bool _legacyImportPending;
    private bool _usesWorkspaceNavigation;
    private bool _saving;
    private bool _importing;
    private CancellationTokenSource? _login;
    internal WorkspaceViewModel? LoginHost { get; set; }
    public event Func<string, PublishPlatform, string, Task>? ConfigSaved;
    public event Func<ChannelsAccount, string, Task<bool>>? ConfirmAccountEdition;
    public event Func<ChannelsAccount, string, Task>? AccountEditionApplied;
    public event Action<IReadOnlyList<ChannelsAccount>>? AccountsImported;
    private AccountStore? _accountStore;

    public KuaishouPersonalConfigDialog()
    {
        DataContext = this;
        InitializeComponent();
        DetachedFromVisualTree += (_, _) => CancelLogin();
        LoginPhoneBox.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty)
                ResetLoginPassword();
        };
        PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty && !IsVisible)
                ShowLoginPassword(false);
        };
        NicknameBox.TextChanged += (_, _) => UpdateOrganizationPreview();
        PersonalOrganizationBox.TextChanged += (_, _) => UpdateOrganizationPreview();
        _editableFields = ConfigurationTabs.Items.OfType<TabItem>()
            .SelectMany(tab => tab.GetLogicalDescendants())
            .OfType<Control>()
            .Where(control => control.Name is not null &&
                (control is TextBox { IsReadOnly: false } or ComboBox or ToggleButton))
            .ToArray();
        LoadValues();
        AiEditor.LoadAccount(null);
        CaptureClean();
        UpdateLoginStatus();
    }

    public void UseAccountStore(AccountStore accountStore) => _accountStore = accountStore;

    internal void UseAccountAiStore(KuaishouAccountAiStore store) => AiEditor.Store = store;

    internal void UseWorkspaceNavigation()
    {
        _usesWorkspaceNavigation = true;
        foreach (var tab in ConfigurationTabs.Items.OfType<TabItem>())
            tab.IsVisible = false;
    }

    public void SelectWorkspacePage(bool shelf) => ConfigurationTabs.SelectedIndex = shelf ? 1 : 0;

    private async void CopyPublishConfig_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button button)
            return;
        button.IsEnabled = false;
        try
        {
            if (_account is null)
                throw new InvalidOperationException("请先选择快手账号。");
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.Clipboard is not { } clipboard)
                throw new InvalidOperationException("剪贴板不可用，请稍后重试。");

            ShowLoginPassword(false);
            using var screenshot = PublishFormScreenshot.Capture(PublishForm, topLevel.RenderScaling, expandMultilineFields: true);
            await clipboard.SetBitmapAsync(screenshot);
            await clipboard.FlushAsync();
            ValidationText.Foreground = Avalonia.Media.Brushes.ForestGreen;
            ValidationText.Text = "已复制发布配置长图，可以直接粘贴。";
        }
        catch (Exception ex)
        {
            ValidationText.Foreground = Avalonia.Media.Brushes.Red;
            ValidationText.Text = $"复制配置截图失败：{ex.Message}";
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    public async Task<bool> TryLeaveAsync(Window owner)
    {
        if (_saving || _importing) return false;
        CancelLogin();
        if (StandaloneDedupHost.Content is KuaishouVideoDedupView dedup && !await dedup.TryLeaveAsync(owner))
            return false;
        if (!HasUnsavedChanges()) return true;
        var save = await ConfirmDialog.ShowSaveChangesAsync(owner, "保存快手分账配置",
            $"「{_account?.Name ?? "当前账号"}」的快手分账配置已修改，是否保存？");
        if (save is null) return false;
        if (save == false)
        {
            LoadAccount(_account, _platform);
            return true;
        }
        return await SaveCurrentAsync();
    }

    public void LoadAccount(ChannelsAccount? account, PublishPlatform platform)
    {
        CancelLogin();
        _account = account;
        _platform = platform is PublishPlatform.KuaishouEnterpriseRevenue
            ? PublishPlatform.KuaishouEnterpriseRevenue
            : PublishPlatform.KuaishouPersonalRevenue;
        _config = LoadStoredConfig();
        ValidationText.Text = _config.CredentialWarning;
        if (!_usesWorkspaceNavigation)
        {
            var dedup = StandaloneDedupHost.Content as KuaishouVideoDedupView ?? new KuaishouVideoDedupView();
            dedup.LoadAccount(account?.Id, account?.Name);
            StandaloneDedupHost.Content = dedup;
        }
        LoadValues();
        AiEditor.LoadAccount(account?.Id);
        CaptureClean();
        UpdateLoginStatus();
    }

    internal void RefreshScanIdentity()
    {
        if (_account == null || _saving || _importing) return;
        var stored = LoadStoredConfig();
        var clean = !HasUnsavedChanges();
        if (clean || NicknameBox.Text == _config.KuaishouNickname)
            NicknameBox.Text = stored.KuaishouNickname;
        var resetCredentials = clean || !string.IsNullOrWhiteSpace(_config.KuaishouId) && stored.KuaishouId != _config.KuaishouId;
        if (resetCredentials)
        {
            LoginPhoneBox.Text = stored.LoginPhone;
            AccessTokenBox.Text = stored.AccessToken;
        }
        _config = stored;
        UpdateOrganizationPreview();
        if (resetCredentials) ResetLoginPassword();
        UpdateLoginStatus();
        if (clean) CaptureClean();
    }

    internal void ShowUploadIssue(string message, bool pdf)
    {
        ValidationText.Foreground = Avalonia.Media.Brushes.DarkOrange;
        ValidationText.Text = pdf ? $"{message} · {CommitmentPdfBox.Text}" : message;
        Control? field = pdf ? CommitmentPdfBox : message.Contains("凭据") ? LoginPhoneBox :
            message.Contains("工程图") ? PersonalTemplateBox : null;
        if (field == null) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            field.Focus();
            field.BringIntoView();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void LoadValues()
    {
        _directoryPlatform = null;
        _directoryDrafts.Clear();
        var edition = _account?.KuaishouAccountEdition ?? "";
        EditionPersonalBox.IsChecked = string.Equals(edition, "personal", StringComparison.OrdinalIgnoreCase);
        EditionEnterpriseBox.IsChecked = string.Equals(edition, "enterprise", StringComparison.OrdinalIgnoreCase);
        LoadDirectoryValues(SelectedDirectoryPlatform());
        ApiBaseUrlBox.Text = _config.ApiBaseUrl;
        NicknameBox.Text = _config.KuaishouNickname;
        AccessTokenBox.Text = _config.AccessToken;
        TokenHeaderBox.Text = _config.TokenHeader;

        CommitmentRecipientBox.Text = _config.CommitmentRecipientCompanyName;
        PersonalOrganizationBox.Text = KuaishouPersonalFormResolver.PersonalOrganizationSetting(_config);
        UpdateOrganizationPreview();

        AverageDurationBox.Text = _config.AverageEpisodeMinutes;
        ProductionCostBox.Text = FirstNonEmpty(_config.ProductionCost, KuaishouPersonalConfig.DefaultProductionCost.ToString());
        RevenueShareFullSceneBox.SelectedIndex = _config.RevenueShareFullSceneDisplay ? 1 : 0;
        FillChoice(SaleTypeBox, KuaishouFormChoices.SaleTypes, NormalizeSaleType(_config.SaleType), "3");
        FreeEpisodeCountBox.Text = _config.FreeEpisodeCount.ToString();
        UnlockEpisodeCountBox.Text = _config.UnlockEpisodeCount.ToString();
        EpisodePriceBox.Text = _config.EpisodePrice;
        SeriesPriceBox.Text = _config.SeriesPrice;
        UpdateSaleTypeRows();

        var broadcastMode = string.IsNullOrWhiteSpace(_config.BroadcastTimeMode) ? "today" : _config.BroadcastTimeMode.Trim();
        var fixedDate = !string.Equals(broadcastMode, "today", StringComparison.OrdinalIgnoreCase);
        FillChoice(BroadcastTimeModeBox, KuaishouFormChoices.BroadcastTimeModes, fixedDate ? "fixed" : "today", "today");
        BroadcastDateBox.Text = fixedDate ? broadcastMode : _config.BroadcastDate;
        BroadcastDateField.IsVisible = fixedDate;

        SeriesBaseInfoPathBox.Text = _config.SeriesBaseInfoPath;
        OnlineOfflinePathBox.Text = _config.OnlineOfflinePath;
        FillChoice(SubmitPreCheckBox, KuaishouFormChoices.SubmitPreWaits, _config.SubmitPreCheckWaitSeconds.ToString(), "0");

        FillTemplate(PersonalTemplateBox, FirstNonEmpty(
            _platform == PublishPlatform.KuaishouEnterpriseRevenue
                ? _config.EnterpriseProjectImageTemplateId : _config.PersonalProjectImageTemplateId,
            _config.ProjectImageTemplateId), _config.RestoredProjectImageRoot);

        ScheduledShelfBox.IsChecked = _config.ScheduledShelfEnabled;
        FillChoice(ScheduledShelfModeBox, KuaishouFormChoices.ScheduledShelfModes, _config.ScheduledShelfMode, "interval");
        ScheduledShelfIntervalBox.Text = _config.ScheduledShelfIntervalHours.ToString();
        ScheduledShelfDailyBox.Text = KuaishouScheduledShelfSchedule.NormalizeClock(_config.ScheduledShelfDailyTime);
        ScheduledShelfOnlyWhenIdleBox.IsChecked = _config.ScheduledShelfOnlyWhenIdle;
        ScheduledShelfMaxBox.Text = _config.ScheduledShelfMaxItemsPerRound.ToString();
        UpdateScheduledShelfModeRows();

        AutoOnlineBox.IsChecked = _config.AutoOnlineEnabled;
        AutoOnlineIntervalBox.Text = _config.AutoOnlineIntervalMinutes.ToString();
        AutoOnlineMaxItemsBox.Text = _config.AutoOnlineMaxItemsPerRound.ToString();

        var enterprise = _platform == PublishPlatform.KuaishouEnterpriseRevenue;
        RandomizeCrewButton.IsEnabled = _account is not null;
        var (creditName, creditGender) = enterprise
            ? _config.NativeProducerCredit : (FirstNonEmpty(_config.Username, _config.RealName), _config.Gender);
        UsernameBox.Watermark = enterprise ? "用于新版企业漫剧的制片人署名" : "用于人员署名和承诺函";
        UsernameBox.Text = creditName;
        var producerGender = creditGender?.Trim().ToLowerInvariant() is "女" or "female" ? "女" : "男";
        FillChoice(GenderBox, KuaishouFormChoices.Genders, producerGender, "男");
        DirectorNameBox.Watermark = enterprise ? "请输入导演姓名" : "留空时沿用制片人";
        ScreenwriterNameBox.Watermark = enterprise ? "请输入编剧姓名" : "留空时沿用制片人";
        var director = KuaishouPersonalFormResolver.ReadConfiguredCrewMember(_config.DirectorInfoJson, "男");
        var screenwriter = KuaishouPersonalFormResolver.ReadConfiguredCrewMember(_config.ScreenwriterInfoJson, "女");
        DirectorNameBox.Text = director.Name;
        ScreenwriterNameBox.Text = screenwriter.Name;
        FillChoice(DirectorGenderBox, KuaishouFormChoices.Genders, director.Gender, "男");
        FillChoice(ScreenwriterGenderBox, KuaishouFormChoices.Genders, screenwriter.Gender, "女");
        SetCommitmentPdf(_config.CommitmentPdfPath);
        UploadPortalBox.SelectedIndex = _config.ResolveUploadPortal() == KuaishouOperatorPortal.Native ? 1 : 0;
        VideoMetadataBox.IsChecked = _config.VideoMetadataEnabled;
        LoginPhoneBox.Text = _config.LoginPhone;
        ResetLoginPassword();
        var uploadTransports = KuaishouFormChoices.UploadTransports;
        var transport = KuaishouFormChoices.CanonicalValue(uploadTransports, _config.UploadTransport, KuaishouUploadTransport.Api);
        FillChoice(UploadTransportBox, uploadTransports,
            KuaishouUploadTransport.IsApi(transport) ? KuaishouUploadTransport.Api : KuaishouUploadTransport.Playwright,
            KuaishouUploadTransport.Api);
        FillChoice(RevenueShareBrowserModeBox, KuaishouFormChoices.BrowserModes, _config.RevenueShareHeadless ? "true" : "false", "false");
        KeepBrowserBox.IsChecked = _config.KeepBrowserOpenOnFailure;
        UpdateSubmissionOptions();

    }

    private void RandomizeCrew_Click(object? sender, RoutedEventArgs e)
    {
        if (_account is null || _saving || _importing) return;

        var (director, screenwriter, producer) = KuaishouCrewSuggestions.Draw(
            DirectorNameBox.Text, ScreenwriterNameBox.Text, UsernameBox.Text);
        DirectorNameBox.Text = director.Name;
        ScreenwriterNameBox.Text = screenwriter.Name;
        UsernameBox.Text = producer.Name;
        var genders = KuaishouFormChoices.Genders;
        FillChoice(DirectorGenderBox, genders, director.Gender, "男");
        FillChoice(ScreenwriterGenderBox, genders, screenwriter.Gender, "女");
        FillChoice(GenderBox, genders, producer.Gender, "男");
        FixedCommitmentCrewNotice.IsVisible = _platform == PublishPlatform.KuaishouPersonalRevenue &&
            !string.IsNullOrWhiteSpace(_commitmentPdfPath);
    }

    private async void PickCommitmentPdf_Click(object? sender, RoutedEventArgs e)
    {
        var files = await Files.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择承诺函 PDF",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("PDF 文件") { Patterns = ["*.pdf"] }],
        });
        if (files.Count > 0) SetCommitmentPdf(files[0].Path.LocalPath);
    }

    private void SetCommitmentPdf(string? path)
    {
        _commitmentPdfPath = path?.Trim() ?? "";
        var configured = _commitmentPdfPath.Length > 0;
        CommitmentPdfBox.Text = Path.GetFileName(_commitmentPdfPath.Replace('\\', '/'));
        ToolTip.SetTip(CommitmentPdfBox, configured ? _commitmentPdfPath : null);
        ClearCommitmentPdf.IsEnabled = configured;
        OpenCommitmentFolder.IsEnabled = configured;
        CommitmentPdfWarning.IsVisible = configured && !File.Exists(_commitmentPdfPath);
    }

    private void ClearCommitmentPdf_Click(object? sender, RoutedEventArgs e) => SetCommitmentPdf(null);

    private async void OpenCommitmentFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (_commitmentPdfPath.Length == 0 || TopLevel.GetTopLevel(this) is not { } host) return;
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(_commitmentPdfPath));
            if (!Directory.Exists(folder) || !await host.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder)))
                ValidationText.Text = "无法打开承诺函所在目录，请检查文件路径。";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or
            NotSupportedException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ValidationText.Text = "无法打开承诺函所在目录，请检查文件路径和访问权限。";
        }
    }

    private async void ImportLegacy_Click(object? sender, RoutedEventArgs e)
    {
        if (_importing || _saving) return;
        var path = KuaishouLegacyConfigImporter.DefaultSettingsPath;
        if (!File.Exists(path))
        {
            var files = await Files.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择旧版短剧助手 settings.json",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("JSON 配置") { Patterns = ["*.json"] }],
            });
            if (files.Count == 0) return;
            path = files[0].Path.LocalPath;
        }

        try
        {
            var beforeImport = JsonSerializer.Serialize(_config);
            var oldWorkspace = _config.LastWorkspace;
            var oldArchive = _config.ArchiveRootDirectory;
            var result = KuaishouLegacyConfigImporter.Import(path, _config, _platform);
            _legacyImportPending |= beforeImport != JsonSerializer.Serialize(_config);
            LoadValues();
            if (oldWorkspace != _config.LastWorkspace)
                WorkDirectoryBox.Text = _config.LastWorkspace;
            if (oldArchive != _config.ArchiveRootDirectory)
                ArchiveDirectoryBox.Text = _config.ArchiveRootDirectory;
            ValidationText.Foreground = Avalonia.Media.Brushes.ForestGreen;
            ValidationText.Text = $"已从旧版配置导入 {result.ImportedFields} 个字段，其中 {result.ImportedSensitiveFields} 个凭据字段将在保存时加密。";
        }
        catch (Exception ex)
        {
            ValidationText.Foreground = Avalonia.Media.Brushes.Red;
            ValidationText.Text = "旧版配置导入失败：" + ex.Message;
        }
    }

    private async void ImportExportedSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (_importing || _saving) return;
        if (_accountStore is null)
        {
            ValidationText.Text = "账号库尚未就绪，不能导入配置。";
            return;
        }
        if (HasUnsavedChanges())
        {
            ValidationText.Text = "请先保存或放弃当前修改，再导入微信工具配置。";
            return;
        }

        var enabled = ConfigurationTabs.IsEnabled;
        _importing = true;
        UpdateImportControls();
        try
        {
            var files = await Files.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择微信工具导出的快手分账配置",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("微信工具配置") { Patterns = ["*.json", "*.zip"] }],
            });
            if (files.Count == 0) return;

            var owner = TopLevel.GetTopLevel(this) as Window;
            ValidationText.Foreground = Avalonia.Media.Brushes.SlateGray;
            ValidationText.Text = "导入中…正在读取备份";
            ImportProgress.IsVisible = true;
            var path = files[0].Path.LocalPath;
            using var package = await Task.Run(() => KuaishouSettingsExportPackage.Open(path));
            var importer = new KuaishouExportedSettingsImporter(_accountStore);
            var preview = await importer.PreviewAsync(package);
            if (preview.Accounts.Count == 0)
            {
                ValidationText.Foreground = Avalonia.Media.Brushes.Red;
                ValidationText.Text = importer.Describe(preview);
                return;
            }

            ImportProgress.IsVisible = false;
            ValidationText.Text = "等待确认导入";
            var confirmed = await ConfirmDialog.ShowAsync(owner, "导入微信工具配置", importer.Describe(preview), 680, 460);
            if (!confirmed)
            {
                ValidationText.Text = "已取消导入";
                return;
            }

            ValidationText.Text = "导入中…正在写入账号配置和上传记录";
            ImportProgress.IsVisible = true;
            var result = await importer.ApplyAsync(package);
            AccountsImported?.Invoke(result.Accounts);
            LoadAccount(_account, _platform);
            ValidationText.Foreground = Avalonia.Media.Brushes.ForestGreen;
            ValidationText.Text = $"已导入快手分账配置：新建 {result.Created} 个，更新 {result.Updated} 个，登录态 {result.AuthFiles} 份，附件 {result.Assets} 个。上传记录新导入 {result.ImportedUploads} 部，合并 {result.MergedUploads} 部，跳过重复 {result.SkippedUploads} 部，无法归类 {result.UnmatchedUploads} 部。";
            if (result.MissingPaths.Count > 0)
                ValidationText.Text += $" 有 {result.MissingPaths.Count} 个路径在这台电脑上不存在。";
        }
        catch (Exception ex)
        {
            ValidationText.Foreground = Avalonia.Media.Brushes.Red;
            ValidationText.Text = "导入微信工具配置失败：" + ex.Message;
        }
        finally
        {
            _importing = false;
            ImportProgress.IsVisible = false;
            UpdateImportControls();
            ConfigurationTabs.IsEnabled = enabled;
        }
    }

    private void UpdateImportControls()
    {
        ConfigurationTabs.IsEnabled = ImportConfigButton.IsEnabled =
            SaveConfigButton.IsEnabled = !_importing && _login is null;
    }

    private PublishPlatform SelectedDirectoryPlatform() =>
        SelectedEdition() switch
        {
            "personal" => PublishPlatform.KuaishouPersonalRevenue,
            "enterprise" => PublishPlatform.KuaishouEnterpriseRevenue,
            _ => _platform,
        };

    private void UpdateOrganizationPreview()
    {
        var personal = SelectedDirectoryPlatform() == PublishPlatform.KuaishouPersonalRevenue;
        CommitmentRecipientBox.IsVisible = !personal;
        PersonalOrganizationBox.IsVisible = OrganizationPreview.IsVisible = personal;
        if (!personal) return;
        var value = KuaishouPersonalFormResolver.ResolvePersonalOrganization(
            _config, PersonalOrganizationBox.Text, NicknameBox.Text);
        OrganizationPreview.Text = value.Length > 0 ? $"实际使用：{value}" : "请填写制作机构，或补齐快手昵称并登录绑定 ID。";
    }

    private void LoadDirectoryValues(PublishPlatform platform)
    {
        _directoryPlatform = platform;
        if (!_directoryDrafts.TryGetValue(platform, out var paths))
            paths = ReadDirectoryValues(platform);
        WorkDirectoryBox.Text = paths.Workspace;
        ArchiveDirectoryBox.Text = paths.Archive;
    }

    private (string Workspace, string Archive) ReadDirectoryValues(PublishPlatform platform)
    {
        var work = KuaishouAccountDirectories.WorkRoot(_account, platform);
        if (work.Length == 0 && _account is not null && platform == _platform)
            work = _config.LastWorkspace?.Trim() ?? "";
        return (work, KuaishouAccountDirectories.ArchiveSetting(_account, platform, _config.ArchiveRootDirectory));
    }

    private void EditionBox_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } || _directoryPlatform is not { } current)
            return;
        var selected = ReferenceEquals(sender, EditionEnterpriseBox)
            ? PublishPlatform.KuaishouEnterpriseRevenue
            : PublishPlatform.KuaishouPersonalRevenue;
        if (selected == current)
            return;
        _directoryDrafts[current] = (WorkDirectoryBox.Text ?? "", ArchiveDirectoryBox.Text ?? "");
        LoadDirectoryValues(selected);
        UpdateOrganizationPreview();
    }

    private async void BrowseWorkDirectory_Click(object? sender, RoutedEventArgs e) =>
        await BrowseDirectoryAsync(WorkDirectoryBox, "选择上传工作目录");

    private async void BrowseArchiveDirectory_Click(object? sender, RoutedEventArgs e) =>
        await BrowseDirectoryAsync(ArchiveDirectoryBox, "选择归档目录");

    private async Task BrowseDirectoryAsync(TextBox target, string title)
    {
        var account = _account;
        var platform = _directoryPlatform;
        var folders = await Files.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        if (folders.Count > 0 && ReferenceEquals(account, _account) && platform == _directoryPlatform &&
            folders[0].TryGetLocalPath() is { } path)
            target.Text = path;
    }

    private static string NormalizeDirectory(string? value, string label)
    {
        var path = Environment.ExpandEnvironmentVariables(value?.Trim() ?? "");
        if (path.Length == 0)
            return "";
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException($"{label}请输入完整路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private (string Workspace, string Archive) ReadAndValidateDirectories(PublishPlatform platform)
    {
        var workspace = NormalizeDirectory(WorkDirectoryBox.Text, "上传工作目录");
        var archive = NormalizeDirectory(ArchiveDirectoryBox.Text, "归档目录");
        ClientWorkspace.CheckDirectory(workspace);
        ClientWorkspace.CheckDirectory(archive);
        var stored = ReadDirectoryValues(platform);
        if (workspace.Length > 0 && !Directory.Exists(workspace) &&
            !string.Equals(workspace, Path.TrimEndingDirectorySeparator(stored.Workspace), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("上传工作目录不存在。");
        if (archive.Length > 0 && File.Exists(archive))
            throw new ArgumentException("归档目录必须是文件夹。");
        ClientWorkspace.RegisterDirectories(workspace, archive);
        return (workspace, archive);
    }

    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveCurrentAsync();

    private bool ApplyToConfig()
    {
        if (!int.TryParse(FreeEpisodeCountBox.Text, out var free) || free < 0 ||
            !int.TryParse(UnlockEpisodeCountBox.Text, out var unlock) || unlock < 1)
        {
            ValidationText.Text = "前 N 集免费需为非负整数，观看一次广告解锁集数需为正整数。";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(_commitmentPdfPath) &&
            (!File.Exists(_commitmentPdfPath) || !string.Equals(Path.GetExtension(_commitmentPdfPath), ".pdf", StringComparison.OrdinalIgnoreCase)))
        {
            ValidationText.Text = "承诺函必须是存在的 PDF 文件。";
            return false;
        }

        _config.ApiBaseUrl = ApiBaseUrlBox.Text?.Trim() ?? string.Empty;
        _config.KuaishouNickname = NicknameBox.Text?.Trim() ?? string.Empty;
        _config.AccessToken = AccessTokenBox.Text ?? string.Empty;
        _config.TokenHeader = TokenHeaderBox.Text?.Trim() ?? "Access-Token";

        if (SelectedDirectoryPlatform() == PublishPlatform.KuaishouPersonalRevenue)
            _config.PersonalProductionOrganization = PersonalOrganizationBox.Text?.Trim() ?? "";
        else
            _config.CommitmentRecipientCompanyName = CommitmentRecipientBox.Text?.Trim() ?? "";

        _config.AverageEpisodeMinutes = AverageDurationBox.Text?.Trim() ?? string.Empty;
        _config.ProductionCost = FirstNonEmpty(ProductionCostBox.Text, KuaishouPersonalConfig.DefaultProductionCost.ToString());
        _config.RevenueShareFullSceneDisplay = RevenueShareFullSceneBox.SelectedIndex == 1;
        _config.SaleType = ChoiceValue(SaleTypeBox, "3");
        _config.FreeEpisodeCount = free;
        _config.UnlockEpisodeCount = unlock;
        _config.EpisodePrice = EpisodePriceBox.Text?.Trim() ?? string.Empty;
        _config.SeriesPrice = SeriesPriceBox.Text?.Trim() ?? string.Empty;

        var timeMode = ChoiceValue(BroadcastTimeModeBox, "today");
        _config.BroadcastTimeMode = timeMode == "fixed"
            ? (BroadcastDateBox.Text?.Trim() ?? string.Empty)
            : "today";
        if (timeMode == "fixed" && !string.IsNullOrWhiteSpace(BroadcastDateBox.Text))
            _config.BroadcastDate = BroadcastDateBox.Text.Trim();

        _config.SeriesBaseInfoPath = SeriesBaseInfoPathBox.Text?.Trim() ?? string.Empty;
        _config.OnlineOfflinePath = OnlineOfflinePathBox.Text?.Trim() ?? string.Empty;
        _config.SubmitPreCheckWaitSeconds = int.TryParse(ChoiceValue(SubmitPreCheckBox, "0"), out var preWait) ? preWait : 0;

        var settlementTemplate = TemplateValue(PersonalTemplateBox);
        _config.PersonalProjectImageTemplateId = settlementTemplate;
        _config.EnterpriseProjectImageTemplateId = settlementTemplate;
        _config.ProjectImageTemplateId = settlementTemplate;

        _config.ScheduledShelfEnabled = ScheduledShelfBox.IsChecked == true;
        _config.ScheduledShelfMode = ChoiceValue(ScheduledShelfModeBox, "interval");
        _config.ScheduledShelfIntervalHours = Math.Clamp(Positive(ScheduledShelfIntervalBox.Text, 1), 1, 24);
        _config.ScheduledShelfDailyTime = KuaishouScheduledShelfSchedule.NormalizeClock(ScheduledShelfDailyBox.Text);
        _config.ScheduledShelfOnlyWhenIdle = ScheduledShelfOnlyWhenIdleBox.IsChecked == true;
        _config.ScheduledShelfMaxItemsPerRound = Math.Clamp(Positive(ScheduledShelfMaxBox.Text, 50), 1, 200);
        _config.AutoOnlineEnabled = AutoOnlineBox.IsChecked == true;
        _config.AutoOnlineIntervalMinutes = Positive(AutoOnlineIntervalBox.Text, 30);
        _config.AutoOnlineMaxItemsPerRound = Positive(AutoOnlineMaxItemsBox.Text, 30);

        var creditName = UsernameBox.Text?.Trim() ?? string.Empty;
        var creditGender = ChoiceValue(GenderBox, "男");
        if (_platform == PublishPlatform.KuaishouEnterpriseRevenue)
        {
            _config.NativeProducerName = creditName;
            _config.NativeProducerGender = creditGender;
        }
        else
        {
            _config.Username = creditName;
            _config.RealName = creditName;
            _config.Gender = creditGender;
        }
        _config.DirectorInfoJson = SaveCrewMember(_config.DirectorInfoJson, DirectorNameBox, DirectorGenderBox, "男");
        _config.ScreenwriterInfoJson = SaveCrewMember(_config.ScreenwriterInfoJson, ScreenwriterNameBox, ScreenwriterGenderBox, "女");
        _config.CommitmentPdfPath = _commitmentPdfPath;
        _config.UploadPortal = UploadPortalBox.SelectedIndex == 1 ? KuaishouOperatorPortal.Native : KuaishouOperatorPortal.Legacy;
        _config.VideoMetadataEnabled = VideoMetadataBox.IsChecked == true;
        _config.UploadTransport = ChoiceValue(UploadTransportBox, KuaishouUploadTransport.Api);
        _config.RevenueShareHeadless = ChoiceValue(RevenueShareBrowserModeBox, "false") == "true";
        _config.Headless = _config.RevenueShareHeadless;
        _config.KeepBrowserOpenOnFailure = KeepBrowserBox.IsChecked == true;

        return true;
    }

    private void SaleTypeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateSaleTypeRows();

    private void PublishViewport_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (PublishForm is null || e.NewSize.Width <= 0)
            return;

        var width = Math.Min(e.NewSize.Width, PublishForm.MaxWidth);
        PublishForm.Width = width;
        var compactColumns = width switch
        {
            >= 720 => 3,
            >= 480 => 2,
            _ => 1,
        };
        var standardColumns = width < 580 ? 1 : 2;
        foreach (var grid in PublishForm.GetLogicalDescendants().OfType<UniformGrid>())
            grid.Columns = grid.Classes.Contains("compactPublishFields") ? compactColumns : standardColumns;
    }

    private void UploadTransportBox_SelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        UpdateSubmissionOptions();

    private void UpdateSubmissionOptions()
    {
        if (PageUploadOptions is null || LegacyOnlineOptions is null || SubmitPreCheckOptions is null)
            return;

        var pageUpload = ChoiceValue(UploadTransportBox, KuaishouUploadTransport.Api) == KuaishouUploadTransport.Playwright;
        PageUploadOptions.IsVisible = pageUpload;
        LegacyOnlineOptions.IsVisible = pageUpload;
        SubmitPreCheckOptions.IsVisible = pageUpload;
    }

    private void UpdateSaleTypeRows()
    {
        if (SeriesPriceField is null)
            return;

        var code = KuaishouFormChoices.SaleTypeCode(ChoiceValue(SaleTypeBox, "3"));
        EpisodePriceField.IsVisible = code == 2;
        SeriesPriceField.IsVisible = code is 0 or 2;
    }

    private void BroadcastTimeModeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (BroadcastDateField is null || BroadcastTimeModeBox is null) return;
        BroadcastDateField.IsVisible = ChoiceValue(BroadcastTimeModeBox, "today") == "fixed";
    }

    private void ScheduledShelfModeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        UpdateScheduledShelfModeRows();

    private void UpdateScheduledShelfModeRows()
    {
        if (ScheduledShelfModeBox is null) return;
        var daily = ChoiceValue(ScheduledShelfModeBox, "interval") == "daily";
        ScheduledShelfIntervalLabel.IsVisible = !daily;
        ScheduledShelfIntervalBox.IsVisible = !daily;
        ScheduledShelfDailyLabel.IsVisible = daily;
        ScheduledShelfDailyBox.IsVisible = daily;
    }

    private static string SaveCrewMember(string existingJson, TextBox nameBox, ComboBox genderBox, string defaultGender)
    {
        var name = nameBox.Text?.Trim() ?? "";
        var gender = ChoiceValue(genderBox, defaultGender);
        if ((name, gender) == KuaishouPersonalFormResolver.ReadConfiguredCrewMember(existingJson, defaultGender))
            return existingJson;
        return name.Length == 0 ? "[]" : JsonSerializer.Serialize(new[] { new { name, gender } });
    }

    private static void FillChoice(ComboBox box, IReadOnlyList<KuaishouFormChoice> choices, string? raw, string fallback)
    {
        var value = KuaishouFormChoices.CanonicalValue(choices, raw, fallback);
        var items = choices.ToList();
        if (items.All(choice => !string.Equals(choice.Value, value, StringComparison.OrdinalIgnoreCase)))
            items.Add(new KuaishouFormChoice(string.IsNullOrWhiteSpace(raw) ? value : raw!.Trim(), value));
        box.ItemsSource = items;
        box.SelectedItem = items.First(choice => string.Equals(choice.Value, value, StringComparison.OrdinalIgnoreCase));
    }

    private static string ChoiceValue(ComboBox box, string fallback) =>
        box.SelectedItem is KuaishouFormChoice choice && !string.IsNullOrWhiteSpace(choice.Value)
            ? choice.Value
            : fallback;

    private static void FillTemplate(ComboBox box, string? templateId, string? restoredRoot)
    {
        var options = TikTokProjectImageTemplateCatalog.ListOptions(restoredRoot)
            .Select(option => new KuaishouFormChoice(option.SelectionLabel, option.Id))
            .ToList();
        var value = options.Any(option => option.Value == templateId)
            ? templateId : TikTokProjectImageTemplateCatalog.NormalizeId(templateId);
        box.ItemsSource = options;
        box.SelectedItem = options.First(option => string.Equals(option.Value, value, StringComparison.OrdinalIgnoreCase));
    }

    private static string TemplateValue(ComboBox box) =>
        box.SelectedItem is KuaishouFormChoice choice ? choice.Value : string.Empty;

    private static string NormalizeSaleType(string? raw)
    {
        var text = raw?.Trim() ?? "";
        if (text.Contains("广告", StringComparison.Ordinal)) return "3";
        if (text.Contains("单集", StringComparison.Ordinal)) return "2";
        if (text.Contains("全剧", StringComparison.Ordinal)) return "0";
        return text;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static int Positive(string? value, int fallback) =>
        int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private async Task<bool> SaveCurrentAsync()
    {
        if (_saving || _importing) return false;
        _saving = true;
        var enabled = IsEnabled;
        IsEnabled = false;
        try { return await SaveAccountAsync(); }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            ValidationText.Foreground = Avalonia.Media.Brushes.Red;
            ValidationText.Text = "快手凭据保存失败：" + ex.Message;
            return false;
        }
        finally
        {
            IsEnabled = enabled;
            _saving = false;
        }
    }

    private async Task<bool> SaveAccountAsync()
    {
        if (_account is null)
        {
            ValidationText.Text = "请先在左侧选择账号。";
            return false;
        }
        if (!ApplyToConfig()) return false;
        var directoryPlatform = SelectedDirectoryPlatform();
        (string Workspace, string Archive) directories;
        try { directories = ReadAndValidateDirectories(directoryPlatform); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            ValidationText.Foreground = Avalonia.Media.Brushes.Red;
            ValidationText.Text = ex.Message;
            return false;
        }
        var accountId = _account.Id;
        var aiOptions = AiEditor.PendingOptions();
        var edition = SelectedEdition();
        var editionChanged = !string.Equals(edition, _account.KuaishouAccountEdition ?? "", StringComparison.OrdinalIgnoreCase);
        if (editionChanged)
        {
            if (string.IsNullOrWhiteSpace(edition))
            {
                ValidationText.Foreground = Avalonia.Media.Brushes.Red;
                ValidationText.Text = "请选择账号类型。";
                return false;
            }
            if (ConfirmAccountEdition is null || !await ConfirmAccountEdition(_account, edition))
            {
                ValidationText.Foreground = Avalonia.Media.Brushes.Red;
                ValidationText.Text = "账号类型未保存。";
                return false;
            }
        }
        var issues = KuaishouConfigurationValidator.Validate(_config);
        if (issues.Count > 0)
        {
            ValidationText.Foreground = Avalonia.Media.Brushes.Red;
            ValidationText.Text = string.Join("；", issues);
            return false;
        }
        var path = ResolveConfigPath(createDefault: true);
        _config.SetLoginCredentials(LoginPhoneBox.Text, LoginPasswordBox.Text);
        await _config.SaveAsync(path);
        ResetLoginPassword();
        if (aiOptions is not null)
        {
            try { AiEditor.Save(accountId, aiOptions); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or
                System.Security.Cryptography.CryptographicException or Microsoft.Data.Sqlite.SqliteException)
            {
                ValidationText.Foreground = Avalonia.Media.Brushes.Red;
                ValidationText.Text = "发布配置已写入，AI 配置保存失败。请重试保存。";
                return false;
            }
        }
        var previous = KuaishouAccountDirectories.SavedPaths(_account, directoryPlatform);
        KuaishouAccountDirectories.SetPaths(_account, directoryPlatform, directories.Workspace, directories.Archive);
        try { _accountStore?.Update(_account); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            KuaishouAccountDirectories.SetPaths(_account, directoryPlatform, previous.Workspace, previous.Archive);
            ValidationText.Foreground = Avalonia.Media.Brushes.Red;
            ValidationText.Text = $"目录保存失败：{ex.Message}";
            return false;
        }
        _directoryDrafts.Clear();
        LoadDirectoryValues(directoryPlatform);
        CaptureClean();
        ValidationText.Foreground = Avalonia.Media.Brushes.ForestGreen;
        ValidationText.Text = "已保存。";
        if (ConfigSaved is not null) await ConfigSaved(_account.Id, directoryPlatform, path);
        if (editionChanged && AccountEditionApplied is not null)
            await AccountEditionApplied(_account, edition);
        return true;
    }

    private KuaishouPersonalConfig LoadStoredConfig()
    {
        if (_account is null) return new KuaishouPersonalConfig();
        var path = ResolveConfigPath(createDefault: false);
        return KuaishouPersonalConfig.Load(new PublishJob
        {
            Platform = _platform,
            AccountId = _account.Id,
            ConfigPath = !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : string.Empty,
        }, forEditing: true);
    }

    private string ResolveConfigPath(bool createDefault)
    {
        if (_account is null)
            return string.Empty;
        var path = KuaishouAccountConfig.ResolvePath(_account);
        return createDefault && path.Length == 0 ? KuaishouPersonalConfig.DefaultConfigPath(_account.Id) : path;
    }

    public string? AccountId => _account?.Id;
    public PublishPlatform CurrentPlatform => _platform;

    private string SelectedEdition() =>
        EditionEnterpriseBox.IsChecked == true ? "enterprise"
        : EditionPersonalBox.IsChecked == true ? "personal"
        : "";

    // Compare the editable values as loaded. Validation and legacy value normalization belong to saving.
    private bool HasUnsavedChanges() =>
        _legacyImportPending || AiEditor.HasChanges || !CaptureFormValues().SequenceEqual(_cleanValues);

    private void CaptureClean()
    {
        _cleanValues = CaptureFormValues().ToArray();
        AiEditor.CaptureClean();
        _legacyImportPending = false;
        FixedCommitmentCrewNotice.IsVisible = false;
    }

    private IEnumerable<string> CaptureFormValues() => _editableFields.Select(control => control switch
    {
        TextBox text => text.Text ?? "",
        ComboBox { SelectedItem: KuaishouFormChoice choice } => choice.Value,
        ToggleButton toggle => toggle.IsChecked == true ? "true" : "false",
        _ => "",
    }).Append(_commitmentPdfPath);

    private void ToggleLoginPassword_Click(object? sender, RoutedEventArgs e) =>
        ShowLoginPassword(!LoginPasswordBox.RevealPassword);

    private void ShowLoginPassword(bool reveal)
    {
        LoginPasswordBox.RevealPassword = reveal;
        RevealLoginPasswordButton.Content = reveal ? "隐藏" : "显示";
        Avalonia.Automation.AutomationProperties.SetName(RevealLoginPasswordButton, reveal ? "隐藏密码" : "显示密码");
    }

    private void ResetLoginPassword()
    {
        ShowLoginPassword(false);
        var samePhone = KuaishouPasswordLogin.NormalizePhone(LoginPhoneBox.Text) ==
            KuaishouPasswordLogin.NormalizePhone(_config.LoginPhone);
        LoginPasswordBox.Text = samePhone ? _config.LoginPassword : "";
    }

    private void CancelLogin()
    {
        if (_login is not { } login) return;
        _login = null;
        login.Cancel();
        UpdateImportControls();
        UpdateLoginStatus();
    }

    private async void LoginKuaishou_Click(object? sender, RoutedEventArgs e)
    {
        if (_saving || _importing || _login is not null || _account is not { } account || LoginHost is not { } host)
            return;
        if (!KuaishouAccountEdition.TryGetPlatform(SelectedEdition(), out var platform) ||
            platform != _platform || !string.Equals(SelectedEdition(), account.KuaishouAccountEdition, StringComparison.OrdinalIgnoreCase))
        {
            LoginStatusText.Text = "请先选择并保存账号类型。";
            return;
        }
        if (host.IsKuaishouPublishRunning(account.Id, platform))
        {
            LoginStatusText.Text = "当前账号正在上传，请在上传结束后登录。";
            return;
        }
        var phone = LoginPhoneBox.Text?.Trim() ?? "";
        var password = LoginPasswordBox.Text ?? "";
        var nickname = NicknameBox.Text?.Trim();
        var portal = UploadPortalBox.SelectedIndex == 1 ? KuaishouOperatorPortal.Native : KuaishouOperatorPortal.Legacy;
        var job = new PublishJob
        {
            AccountId = account.Id, AccountName = account.Name, Platform = platform,
            ConfigPath = ResolveConfigPath(createDefault: false),
        };
        using var login = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        _login = login;
        UpdateImportControls();
        LoginKuaishouButton.Content = "登录中…";
        LoginStatusText.Text = "正在登录并核对快手账号…";
        try
        {
            var result = await Task.Run(() => KuaishouPasswordLogin.SignInAsync(job, portal, phone, password, login.Token, nickname),
                login.Token);
            host.KsSettleLogins.ConfirmLogin(job.AccountId, WorkspaceViewModel.KsSettleEdition(platform), result);
            if (_login != login) return;
            var company = result.Company.Length == 0 ? "" : $" · {result.Company}";
            LoginStatusText.Text = $"登录成功，已保存登录态。{result.Nickname} · {KuaishouAccountEdition.Label(SelectedEdition())}{company}";
            LoginKuaishouButton.Content = "重新登录";
        }
        catch (KuaishouVerificationRequiredException)
        {
            if (_login != login) return;
            LoginStatusText.Text = "请在快手窗口中完成安全验证。";
            await host.OpenKuaishouManagementPlatformAsync(job, portal, nickname);
        }
        catch (Exception ex)
        {
            if (_login != login) return;
            LoginStatusText.Text = ex switch
            {
                OperationCanceledException => "登录超时或已取消，请重试。",
                HttpRequestException => "连接快手失败，请检查网络后重试。",
                KuaishouLoginValidationException => ex.Message,
                _ => "登录失败，请核对账号、密码和分账类型，或在快手平台扫码登录。",
            };
        }
        finally
        {
            if (_login == login)
            {
                _login = null;
                UpdateImportControls();
                if (Equals(LoginKuaishouButton.Content, "登录中…"))
                    LoginKuaishouButton.Content = "登录快手";
            }
        }
    }

    private void UpdateLoginStatus()
    {
        LoginKuaishouButton.Content = "登录快手";
        LoginKuaishouButton.IsEnabled = _account is not null;
        LoginStatusText.Text = _account is null ? "请选择发布账号" : File.Exists(_config.SessionAuthStatePath)
            ? "检测到本地快手登录态文件（有效性待验证）"
            : "没有本地快手登录态文件";
    }

    private IStorageProvider Files =>
        TopLevel.GetTopLevel(this)?.StorageProvider
        ?? throw new InvalidOperationException("当前页面无法选择文件。");
}
