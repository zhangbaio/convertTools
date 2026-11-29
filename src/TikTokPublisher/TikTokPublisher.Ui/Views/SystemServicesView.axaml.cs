using PublisherShared.Licensing.Ui;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

public partial class SystemServicesView : UserControl
{
    private SystemServicesViewModel? _vm;

    public SystemServicesView() => InitializeComponent();

    public void Bind(SystemServicesViewModel vm)
    {
        if (_vm is not null)
            _vm.StatusRequested -= OnStatusRequested;

        _vm = vm;
        DataContext = vm;
        vm.StatusRequested += OnStatusRequested;
        vm.RefreshLicenseSummaryDisplay();
    }

    private async void OnStatusRequested(string message)
    {
        if (!message.Contains("授权配置已保存", StringComparison.Ordinal))
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        await InfoDialog.ShowSaveSuccessAsync(owner, "授权配置已保存成功。");
    }

    private async void OnLicenseLoginClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SystemServicesViewModel vm)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        var result = await LicenseLoginDialog.ShowAsync(
            owner,
            vm.AuthServerUrl,
            vm.LoginAccount,
            vm.LoginPassword,
            "请输入软件授权账号。登录成功后会保存到 C# 客户端独立的 license_state.bin，并用于启动和定时联网校验。");
        if (result is null)
            return;

        vm.ApplyLicenseLoginResult(result.ServerUrl, result.Account, result.Password, result.State);
    }

    private async void OnLicenseLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SystemServicesViewModel vm)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        var confirmed = await ConfirmDialog.ShowAsync(owner, "确认清除", "确认清除本机软件授权登录？");
        if (!confirmed)
            return;

        await vm.ClearLicenseLoginAsync();
    }

    private async void OnExportConfigClick(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (storage is null)
            return;
        var includeData = await ConfigScopeDialog.ShowAsync(
            owner,
            "导出配置",
            "仅配置：账号、系统设置、登录态和印章。工作目录、Excel、归档只记录路径。"
            + Environment.NewLine
            + "配置和数据：在配置之外，再带上 Excel 上传记录、队列库、归档记录和主库里的运行记录。"
            + Environment.NewLine
            + "视频、素材和软件授权不会导出。",
            "仅配置",
            "配置和数据");
        if (includeData is null)
            return;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出配置",
            SuggestedFileName = includeData.Value
                ? $"tiktok-publisher-full-{DateTime.Now:yyyyMMdd}.zip"
                : $"tiktok-publisher-config-{DateTime.Now:yyyyMMdd}.zip",
            FileTypeChoices = [new FilePickerFileType("配置包") { Patterns = ["*.zip"] }],
        });
        if (file is null)
            return;
        try
        {
            var path = file.Path.LocalPath;
            await Task.Run(() => PublisherConfigTransfer.ExportTo(path, includeData.Value));
            var title = includeData.Value ? "配置和数据已导出到" : "配置已导出到";
            await InfoDialog.ShowAsync(owner, $"{title}：{path}", "导出配置", 520, 180);
        }
        catch (Exception ex)
        {
            await InfoDialog.ShowAsync(owner, ex.Message, "导出配置失败", 520, 180);
        }
    }

    private async void OnImportConfigClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SystemServicesViewModel vm)
            return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (storage is null)
            return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入配置",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("配置包") { Patterns = ["*.zip"] }],
        });
        var file = files.FirstOrDefault();
        if (file is null)
            return;
        try
        {
            var path = file.Path.LocalPath;
            var info = await Task.Run(() => PublisherConfigTransfer.Inspect(path));
            bool includeData;
            if (!info.IncludesRunData)
            {
                var confirmed = await ConfirmDialog.ShowAsync(owner, "导入配置", info.Summary, 560, 320);
                if (!confirmed)
                    return;
                includeData = false;
            }
            else
            {
                var choice = await ConfigScopeDialog.ShowAsync(
                    owner,
                    "导入配置",
                    info.Summary,
                    "只导入配置",
                    "配置和数据都导入");
                if (choice is null)
                    return;
                includeData = choice.Value;
            }

            var result = await Task.Run(() => PublisherConfigTransfer.ImportFrom(path, includeData));
            vm.NotifyConfigImported();
            await InfoDialog.ShowAsync(owner, result, "导入配置", 560, 360);
        }
        catch (Exception ex)
        {
            await InfoDialog.ShowAsync(owner, ex.Message, "导入配置失败", 520, 200);
        }
    }

    private async void OnUploadCloudConfigClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SystemServicesViewModel vm || vm.IsBusy)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        vm.IsBusy = true;
        TikTokConfigUploadPackage? package = null;
        try
        {
            var section = vm.GetKuaishouCloudConfigAsync is { } getSection ? await getSection() : null;
            var service = new TikTokManagementConfigSyncService(section);
            package = await Task.Run(service.PrepareUpload);
            if (!package.Ok)
            {
                await InfoDialog.ShowAsync(owner, package.Message, "上传配置失败", 520, 180);
                return;
            }

            var confirmed = await ConfirmDialog.ShowAsync(owner, "上传配置到云端", package.Summary, 560, 340);
            if (!confirmed)
                return;

            var result = await service.UploadAsync(package);
            await InfoDialog.ShowAsync(
                owner,
                result.Message,
                result.Ok ? "上传配置" : "上传配置失败",
                560,
                result.Ok ? 180 : 220);
        }
        catch (Exception ex)
        {
            await InfoDialog.ShowAsync(owner, ex.Message, "上传配置失败", 520, 180);
        }
        finally
        {
            package?.Dispose();
            vm.IsBusy = false;
        }
    }

    private async void OnDownloadCloudConfigClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SystemServicesViewModel vm || vm.IsBusy)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        vm.IsBusy = true;
        try
        {
            var section = vm.GetKuaishouCloudConfigAsync is { } getSection ? await getSection() : null;
            var service = new TikTokManagementConfigSyncService(section);
            var preparation = await service.PrepareRestoreAsync();
            if (!preparation.Ok || preparation.Apply is not { } apply)
            {
                await InfoDialog.ShowAsync(
                    owner,
                    preparation.Message,
                    "从云端下载配置",
                    520,
                    180);
                return;
            }

            if (preparation.Directories.Count > 0 &&
                (owner is null || !await ConfirmCloudDirectoriesAsync(owner, preparation.Directories)))
                return;

            var confirmed = await ConfirmDialog.ShowAsync(
                owner,
                "从云端下载配置",
                preparation.Summary,
                560,
                380);
            if (!confirmed)
                return;

            var result = await apply();
            if (result.Ok || result.ConfigChanged)
                vm.NotifyConfigImported();
            await InfoDialog.ShowAsync(
                owner,
                result.Message,
                result.Ok ? "下载配置" : "下载配置失败",
                560,
                result.Ok ? 360 : 220);
        }
        catch (Exception ex)
        {
            await InfoDialog.ShowAsync(owner, ex.Message, "下载配置失败", 520, 200);
        }
        finally
        {
            vm.IsBusy = false;
        }
    }

    private static async Task<bool> ConfirmCloudDirectoriesAsync(Window owner, IReadOnlyList<CloudDirectoryConflict> differences)
    {
        var dialog = new Window
        {
            Title = "确认工作和归档目录",
            Width = 760,
            Height = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock
        {
            Text = "目录有差异，默认保留本机。选择云端目录只更新配置路径，剧集文件留在原处。",
            TextWrapping = TextWrapping.Wrap
        });
        foreach (var item in differences)
        {
            var detail = new StackPanel { Spacing = 5 };
            string Display(string path) => path.Length == 0 && item.Field == "归档目录" ? "跟随上传工作目录" :
                path.Length == 0 ? "未配置" : path;
            detail.Children.Add(new TextBlock { Text = $"{item.Account} · {item.Field}", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            detail.Children.Add(new TextBlock { Text = $"云端（{(item.SourceDevice.Length > 0 ? item.SourceDevice : "未知电脑")}）  {Display(item.Cloud)}", TextWrapping = TextWrapping.Wrap });
            detail.Children.Add(new TextBlock { Text = $"本机  {Display(item.Local)}", TextWrapping = TextWrapping.Wrap });
            var selection = new TextBlock { Text = "保留本机", TextWrapping = TextWrapping.Wrap };
            var keep = new Button { Content = "保留本机" };
            keep.Click += (_, _) => { item.Select(item.Local); selection.Text = "保留本机"; };
            var cloud = new Button { Content = item.CanUseCloud ? "使用云端" : "云端目录在本机不可用", IsEnabled = item.CanUseCloud };
            cloud.Click += async (_, _) =>
            {
                try { item.Select(item.Cloud); selection.Text = $"使用云端  {Display(item.Selected)}"; }
                catch (InvalidOperationException ex) { await InfoDialog.ShowAsync(dialog, ex.Message, "目录不可用", 420, 160); }
            };
            var browse = new Button { Content = "浏览本机目录…" };
            browse.Click += async (_, _) =>
            {
                try
                {
                    var folders = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = item.Field, AllowMultiple = false });
                    if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
                    item.Select(path);
                    selection.Text = $"使用所选目录  {path}";
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    await InfoDialog.ShowAsync(dialog, ex.Message, "目录不可用", 420, 160);
                }
            };
            detail.Children.Add(new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal, Children = { keep, cloud, browse } });
            detail.Children.Add(selection);
            body.Children.Add(new Border { Padding = new Thickness(10), BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Gray, Child = detail });
        }
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        var next = new Button { Content = "继续", IsDefault = true };
        next.Click += (_, _) => dialog.Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, next } };
        DockPanel.SetDock(buttons, Dock.Bottom);
        dialog.Content = new DockPanel { Margin = new Thickness(16), Children =
        {
            buttons, new ScrollViewer { Content = body, Margin = new Thickness(0, 0, 0, 12) }
        } };
        return await dialog.ShowDialog<bool>(owner);
    }
}
