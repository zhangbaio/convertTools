using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Iqiyi.Publishing;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.Views;

public partial class IqiyiWorkspaceView : UserControl
{
    private static readonly Uri CreatorCenter = new("https://creator.iqiyi.com/");
    private IqiyiWorkspaceViewModel? ViewModel => DataContext as IqiyiWorkspaceViewModel;
    private TopLevel? Host => TopLevel.GetTopLevel(this);

    public IqiyiWorkspaceView() => InitializeComponent();

    public void Activate()
    {
        if (ViewModel is not { } vm)
            return;
        try { vm.Load(); }
        catch (Exception ex) { vm.Status = $"读取爱奇艺工作区失败：{ex.Message}"; }
    }

    private async void OnImportClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is not { } vm)
            return;
        var paths = await PickFoldersAsync("选择一个或多个短剧或漫剧项目", true, vm.ImportStartDirectory);
        if (paths.Count > 0)
            await vm.AddAsync(paths);
    }

    private async void OnExecuteClick(object? sender, RoutedEventArgs args) => await ExecuteCheckedAsync(false, false);
    private async void OnRetryClick(object? sender, RoutedEventArgs args) => await ExecuteCheckedAsync(true, false);
    private async void OnPrecheckClick(object? sender, RoutedEventArgs args) => await ExecuteCheckedAsync(false, true);

    private async Task ExecuteCheckedAsync(bool retryOnly, bool precheckOnly)
    {
        if (ViewModel is not { } vm)
            return;
        var ids = vm.CheckedIds(retryOnly);
        if (ids.Count == 0)
        {
            vm.Status = retryOnly ? "请勾选待处理或已停止的任务。" : "请先勾选要执行的任务。";
            return;
        }
        var steps = precheckOnly ? IqiyiStep.Precheck : vm.SelectedSteps;
        if (steps == IqiyiStep.None)
        {
            vm.Status = "请勾选要执行的步骤。";
            return;
        }
        string? destination = null;
        if (steps.HasFlag(IqiyiStep.Package) && vm.NeedsOutputDirectory(ids))
        {
            destination = (await PickFoldersAsync("为未配置输出目录的任务选择位置", false)).FirstOrDefault();
            if (destination is null)
                return;
        }
        await vm.ExecuteQueueAsync(ids, steps, vm.ForceRerun, destination);
    }

    private void OnToggleAccountsClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is { } vm)
            vm.AccountsExpanded = !vm.AccountsExpanded;
    }

    private async void OnAddAccountClick(object? sender, RoutedEventArgs args) => await EditAccountAsync(null);

    private async void OnEditAccountClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel?.ActiveAccount is { } account)
            await EditAccountAsync(account);
    }

    private async Task EditAccountAsync(IqiyiAccount? original)
    {
        if (ViewModel is { } vm && Host is Window owner &&
            await new IqiyiAccountEditorWindow(original).ShowDialog<IqiyiAccount?>(owner) is { } account)
            vm.SaveAccount(account);
    }

    private async void OnToggleAccountEnabledClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is not { ActiveAccount: { } account } vm || Host is not Window owner)
            return;
        if (!account.IsEnabled || await ConfirmDialog.ShowAsync(owner, "停用账号",
                $"停用「{account.Name}」？已保存的任务和资料包记录会保留。"))
            vm.ToggleAccount(account);
    }

    private async void OnReassignClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is not { } vm || Host is not Window owner)
            return;
        var ids = vm.CheckedIds();
        if (ids.Count == 0)
        {
            vm.Status = "请勾选要调整归属的任务。";
            return;
        }

        var choices = new ComboBox
        {
            ItemsSource = vm.ReassignmentTargets,
            DisplayMemberBinding = new Binding(nameof(IqiyiAccountScope.Title)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "请选择目标账号"
        };
        var apply = new Button { Content = "调整账号", IsEnabled = false };
        var cancel = new Button { Content = "取消" };
        var dialog = new Window
        {
            Title = "调整任务账号", Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Spacing = 10, Margin = new Avalonia.Thickness(16),
                Children =
                {
                    new TextBlock { Text = $"为勾选的 {ids.Count} 部剧选择账号。历史资料包会保留。调整后请核对目标账号的表单和授权，再重新导出。",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    choices,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { apply, cancel } }
                }
            }
        };
        choices.SelectionChanged += (_, _) => apply.IsEnabled = choices.SelectedItem is not null;
        apply.Click += (_, _) => dialog.Close(choices.SelectedItem);
        cancel.Click += (_, _) => dialog.Close();
        if (await dialog.ShowDialog<IqiyiAccountScope?>(owner) is { } target)
            vm.MoveTasks(ids, target);
    }

    private async void OnRemoveClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is not { } vm || Host is not Window owner)
            return;
        var ids = vm.CheckedIds();
        if (ids.Count == 0)
            vm.Status = "请勾选要移出的任务。";
        else if (await ConfirmDialog.ShowAsync(owner, "移出爱奇艺队列", $"移出勾选的 {ids.Count} 条任务？项目文件和资料包会保留。"))
            vm.Remove(ids);
    }

    private async void OnApplyQueuePresetClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is not { } vm || Host is not Window owner)
            return;
        var ids = vm.CheckedIds();
        if (ids.Count == 0 || vm.QueuePreset is not { } preset)
            vm.Status = "请先选择发布方案并勾选任务。";
        else if (await ConfirmDialog.ShowAsync(owner, "应用发布方案",
                     $"将「{preset.Name}」用到 {ids.Count} 条任务？这会更新类型、版权授权和默认素材，任务需重新生成资料包。"))
            vm.ApplyQueuePreset(ids, preset);
    }

    private async void OnEditTaskClick(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: IqiyiQueueRow row } && ViewModel is { } vm && Host is Window owner)
        {
            if (row.Item.IsRunning)
            {
                vm.Status = "任务正在执行，请先停止。";
                return;
            }
            await new IqiyiTaskEditorWindow(row.Item, vm).ShowDialog(owner);
        }
    }

    private void OnCheckAllClick(object? sender, RoutedEventArgs args) => ViewModel?.CheckVisible(true);
    private void OnUncheckAllClick(object? sender, RoutedEventArgs args) => ViewModel?.CheckVisible(false);
    private void OnCancelClick(object? sender, RoutedEventArgs args) => ViewModel?.Cancel();
    private void OnRefreshClick(object? sender, RoutedEventArgs args) => Activate();
    private void OnNewPresetClick(object? sender, RoutedEventArgs args) => ViewModel?.EditPreset(null);
    private void OnDiscardConfigClick(object? sender, RoutedEventArgs args) => ViewModel?.DiscardConfig();
    private void OnSavePresetClick(object? sender, RoutedEventArgs args) => ViewModel?.SavePreset(false);
    private void OnCopyPresetClick(object? sender, RoutedEventArgs args) => ViewModel?.SavePreset(true);
    private void OnDefaultPresetClick(object? sender, RoutedEventArgs args) => ViewModel?.SetDefaultPreset();

    private void OnEditPresetClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is { SelectedPreset: { } preset } vm)
            vm.EditPreset(preset);
    }

    private async void OnPresetFolderClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string key } || ViewModel is not { } vm)
            return;
        var configuringProject = key == "project";
        var paths = await PickFoldersAsync(configuringProject ? "选择项目根目录" : "选择资料包输出目录", false,
            configuringProject ? vm.ProjectRoot : vm.OutputRoot);
        if (paths.FirstOrDefault() is not { } path)
            return;
        if (configuringProject)
            vm.ProjectRoot = path;
        else
            vm.OutputRoot = path;
    }

    private async void OnCreatorCenterClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is not { } vm || Host is not { } host)
            return;
        try
        {
            if (!await host.Launcher.LaunchUriAsync(CreatorCenter))
                vm.Status = $"请在浏览器打开 {CreatorCenter}";
        }
        catch (Exception ex) { vm.Status = $"无法打开爱奇艺后台：{ex.Message}"; }
    }

    private async void OnTaskPackageClick(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: IqiyiQueueRow row } && row.Item.Receipt is { } receipt)
            await OpenPackageAsync(receipt.PackagePath);
    }

    private async void OnHistoryPackageClick(object? sender, RoutedEventArgs args)
    {
        if (ViewModel is not { } vm)
            return;
        if (vm.SelectedReceipt is { } receipt)
            await OpenPackageAsync(receipt.PackagePath);
        else
            vm.Status = "请先选择一条资料包记录。";
    }

    private async Task OpenPackageAsync(string path)
    {
        if (ViewModel is not { } vm || Host is not { } host)
            return;
        try
        {
            if (!Directory.Exists(path) || !await host.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path)))
                vm.Status = $"无法打开资料包目录：{path}";
        }
        catch (Exception ex) { vm.Status = $"无法打开资料包目录：{ex.Message}"; }
    }

    private async Task<IReadOnlyList<string>> PickFoldersAsync(string title, bool multiple, string? start = null)
    {
        if (Host?.StorageProvider is not { } storage)
            return [];
        try
        {
            var origin = Directory.Exists(start) ? await storage.TryGetFolderFromPathAsync(start!) : null;
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title, AllowMultiple = multiple, SuggestedStartLocation = origin
            });
            return folders.Select(folder => folder.TryGetLocalPath()).OfType<string>().ToArray();
        }
        catch (Exception ex)
        {
            if (ViewModel is { } vm)
                vm.Status = $"无法选择目录：{ex.Message}";
            return [];
        }
    }
}
