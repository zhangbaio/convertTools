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

    private void OnAuthorizationLayoutSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        const double minimumTwoColumnWidth = 740;
        var useTwoColumns = e.NewSize.Width >= minimumTwoColumnWidth;
        if (useTwoColumns == (Grid.GetColumn(AuthorizationDeviceCard) == 1))
            return;

        AuthorizationLayout.ColumnDefinitions = new ColumnDefinitions(useTwoColumns ? "*,*" : "*");
        AuthorizationLayout.RowDefinitions = new RowDefinitions(useTwoColumns ? "Auto,Auto" : "Auto,Auto,Auto,Auto");
        Grid.SetColumn(AuthorizationDeviceCard, useTwoColumns ? 1 : 0);
        Grid.SetRow(AuthorizationDeviceCard, useTwoColumns ? 0 : 1);
        Grid.SetRow(ClientVersionCard, useTwoColumns ? 1 : 2);
        Grid.SetColumn(AuthorizationSettings, useTwoColumns ? 1 : 0);
        Grid.SetRow(AuthorizationSettings, useTwoColumns ? 1 : 3);
    }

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
        if (!message.Contains("本机名称已保存", StringComparison.Ordinal))
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        await InfoDialog.ShowSaveSuccessAsync(owner, "本机名称已保存。");
    }

    private async void OnCheckClientUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not SystemServicesViewModel model ||
            TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var label = button.Content;
        button.IsEnabled = false;
        button.Content = "正在检查…";
        try
        {
            await model.CheckClientUpdateManuallyAsync(update => ClientUpdateDialog.ShowAsync(owner, update));
        }
        finally
        {
            button.Content = label;
            button.IsEnabled = true;
        }
    }

    private async void OnLicenseLoginClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SystemServicesViewModel vm)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        var result = ClientWorkspace.Active
            ? await WorkspaceDialogs.SwitchAsync(owner, vm.AuthServerUrl, vm.LoginAccount)
            : await LicenseLoginDialog.ShowAsync(
                owner,
                vm.AuthServerUrl,
                vm.LoginAccount,
                vm.LoginPassword,
                "登录后将在本机保存授权状态。",
                showServerSettings: true);
        if (result is null)
            return;

        vm.ApplyLicenseLoginResult(result.ServerUrl, result.Account, result.Password, result.State);
    }

    private async void OnLicenseLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (ClientWorkspace.Active)
        {
            await WorkspaceDialogs.LogoutAsync(TopLevel.GetTopLevel(this) as Window);
            return;
        }
        if (DataContext is not SystemServicesViewModel vm)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        var confirmed = await ConfirmDialog.ShowAsync(owner, "退出登录", "确认退出软件授权账号？");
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

    internal static async Task UploadCloudConfigAsync(Window? owner, SystemServicesViewModel vm, TikTokManagementConfigSyncService service, bool kuaishou)
    {
        if (vm.IsBusy)
            return;

        vm.IsBusy = true;
        TikTokConfigUploadPackage? package = null;
        try
        {
            package = await Task.Run(() => service.PrepareUpload(kuaishou));
            if (!package.Ok)
            {
                await InfoDialog.ShowAsync(owner, package.Message, "上传配置失败", 520, 180);
                return;
            }

            var meta = await service.FetchPlatformMetaAsync(kuaishou);
            if (kuaishou && !meta.Ok)
            {
                await InfoDialog.ShowAsync(owner, "无法核对云端备份版本，请稍后重试。", "上传配置失败", 480, 180);
                return;
            }
            var current = meta.Meta is { } backup ? $"云端版本 {backup.Revision} · {backup.UpdatedAt}" :
                meta.Ok ? "暂无云端备份" : "未能读取当前云端备份";
            var includeDirectories = kuaishou
                ? new CheckBox { Content = "包含本机工作目录和归档目录", IsChecked = false } : null;
            var confirmed = await ConfirmDialog.ShowAsync(owner, kuaishou ? "上传快手配置到云端" : "上传 TikTok 配置到云端",
                $"{package.Summary}\n\n{current}", 560, 340,
                confirmText: kuaishou ? $"确认上传 {package.Accounts.Count} 个" : "确定", options: includeDirectories);
            if (!confirmed)
                return;

            if (includeDirectories?.IsChecked == true)
            {
                var scope = package.UploadScope;
                var ids = package.Accounts.Select(account => account.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                package.Dispose();
                package = await Task.Run(() => service.PrepareUpload(kuaishouOnly: true,
                    selection: ids, includeKuaishouDirectories: true));
                if (!package.Ok || package.UploadScope != scope || !ids.SetEquals(package.Accounts.Select(account => account.Id)))
                {
                    await InfoDialog.ShowAsync(owner, package.Ok ? "本机账号已变化，请重新预览。" : package.Message, "上传配置失败", 520, 180);
                    return;
                }
            }
            if (kuaishou)
                package.ExpectedKuaishouRevision = meta.Meta?.Revision ?? 0;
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

    private static Control? RestoreOptions(KuaishouRestoreOptions? options, CloudDirectoryConflict[] directories,
        bool legacy, out Action refresh, Action? changed = null)
    {
        refresh = () => { };
        if (options is null) return null;
        var panel = new StackPanel { Spacing = 6 };
        var ks = directories.Where(d => d.IsKuaishou).ToArray();
        if (ks.Length > 0)
        {
            var restoreDirectories = new CheckBox { Content = "恢复工作目录和归档目录", IsChecked = options.RestoreDirectories };
            panel.Children.Add(restoreDirectories);
            var browse = new Button { Content = "选择工作根目录…" };
            var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = changed == null };
            var missingOnly = new CheckBox { Content = "保留本机已有工作目录", IsChecked = true,
                IsVisible = ks.Any(d => !d.IsArchive && Directory.Exists(d.Local)) };
            void RefreshPreview()
            {
                if (changed != null)
                {
                    changed();
                    return;
                }
                preview.Text = string.Join(Environment.NewLine, ks.Where(d => !d.IsArchive).Select(d =>
                    options.RestoreDirectories
                        ? $"{d.Nickname}  →  {(d.Selected.Length == 0 ? "请选择根目录" : d.Selected)}"
                        : $"{d.Nickname}  →  {(d.Local.Length == 0 ? "稍后设置本机目录" : "保留本机目录")}"));
            }
            string? selectedRoot = null;
            refresh = () =>
            {
                selectedRoot = null;
                RefreshPreview();
            };
            RefreshPreview();
            async Task SelectRootAsync(bool pick)
            {
                if (TopLevel.GetTopLevel(panel) is not Window window) return;
                try
                {
                    var path = selectedRoot;
                    if (pick)
                    {
                        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                            { Title = "选择快手工作根目录", AllowMultiple = false });
                        path = folders.FirstOrDefault()?.TryGetLocalPath();
                    }
                    if (path is null) return;
                    var edited = ks.Select(d => d.CopyForEditing()).ToArray();
                    foreach (var d in edited) d.RetainLocal();
                    CloudDirectoryConflict.SelectKuaishouRoot(edited, path, missingOnly.IsChecked == true);
                    for (var i = 0; i < edited.Length; i++) ks[i].ApplySelection(edited[i]);
                    selectedRoot = path;
                    RefreshPreview();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    await InfoDialog.ShowAsync(window, ex.Message, "无法选择根目录", 480, 200);
                }
            }
            browse.Click += async (_, _) => await SelectRootAsync(true);
            missingOnly.IsCheckedChanged += async (_, _) => await SelectRootAsync(false);
            var rootOptions = new WrapPanel { ItemSpacing = 12, IsVisible = options.RestoreDirectories, Children = { browse, missingOnly } };
            restoreDirectories.IsCheckedChanged += (_, _) =>
            {
                options.RestoreDirectories = restoreDirectories.IsChecked == true;
                rootOptions.IsVisible = options.RestoreDirectories;
                if (!options.RestoreDirectories)
                {
                    foreach (var choice in ks) choice.RetainLocal();
                    selectedRoot = null;
                }
                RefreshPreview();
            };
            panel.Children.Add(rootOptions);
            panel.Children.Add(preview);
        }
        void AddOption(string label, Action<bool> select, bool selected = true)
        {
            var check = new CheckBox { Content = label, IsChecked = selected };
            check.IsCheckedChanged += (_, _) => { select(check.IsChecked == true); changed?.Invoke(); };
            panel.Children.Add(check);
        }
        AddOption("恢复快手发布配置、AI 预设和视频去重设置", value => options.PublishSettings = value);
        if (options.HasAiKeys)
            AddOption("随发布配置恢复 AI 密钥", value => options.RestoreAiKeys = value);
        if (options.HasDownload && options.RestoreDownload)
            AddOption("恢复本土剧下载链路及参数", value => options.RestoreDownload = value);
        if (options.RestoreDownload && options.DownloadDeviceLabel is { } label)
        {
            var device = new TextBox { Watermark = $"本机{label}，可稍后在下载设置中填写" };
            device.TextChanged += (_, _) => { options.DownloadDeviceId = device.Text ?? ""; changed?.Invoke(); };
            panel.Children.Add(device);
        }
        if (options.Credentials)
            AddOption("恢复快手登录手机号和密码（替换对应账号的本机账密）", value => options.Credentials = value);
        if (options.Sessions)
        {
            AddOption("恢复快手登录状态", value => options.Sessions = value);
            if (!legacy)
                AddOption("替换本机已有登录状态", value => options.ReplaceLocalSessions = value, options.ReplaceLocalSessions);
        }
        return panel;
    }

    internal static async Task DownloadCloudConfigAsync(Window? owner, SystemServicesViewModel vm, TikTokManagementConfigSyncService service,
        bool kuaishou, Func<CloudUploadRow, Task>? repair = null)
    {
        if (vm.IsBusy)
            return;

        vm.IsBusy = true;
        try
        {
            IReadOnlyDictionary<string, HashSet<string>>? retry = null;
            while (true)
            {
                var preparation = await service.PrepareRestoreAsync(kuaishou);
                if (!preparation.Ok || preparation.Apply is null)
                {
                    await InfoDialog.ShowAsync(
                        owner,
                        preparation.Message,
                        "从云端下载配置",
                        520,
                        180);
                    return;
                }

                if (preparation.ReviewAccounts is { } review && preparation.Conflicts.Count > 0)
                {
                    var choices = new StackPanel { Spacing = 10 };
                    var includeMatched = new CheckBox { Content = "同时恢复已匹配的账号", IsChecked = true };
                    choices.Children.Add(includeMatched);
                    var rows = new List<(KuaishouRestoreConflict Conflict, ComboBox Picker, KuaishouRestoreChoice?[] Values)>();
                    foreach (var conflict in preparation.Conflicts)
                    {
                        choices.Children.Add(new TextBlock { Text = $"{conflict.Account}\n{conflict.Reason}", TextWrapping = TextWrapping.Wrap });
                        var labels = new List<string> { "跳过此账号" };
                        var values = new List<KuaishouRestoreChoice?> { null };
                        if (conflict.CanCreate)
                        {
                            labels.Add("另建独立档案");
                            values.Add(new(true));
                        }
                        foreach (var target in conflict.Targets)
                        {
                            labels.Add($"绑定到「{target.Name}」（{target.Id}）");
                            values.Add(new(false, target.Id));
                        }
                        var picker = new ComboBox { ItemsSource = labels, SelectedIndex = 0, IsEnabled = labels.Count > 1 };
                        choices.Children.Add(picker);
                        rows.Add((conflict, picker, values.ToArray()));
                    }
                    if (!await ConfirmDialog.ShowAsync(owner, "处理快手账号冲突",
                        "请逐条核对账号。默认跳过冲突项，继续后可检查恢复目录。", 640, 560,
                        confirmText: "继续预览", options: choices, validate: () =>
                            includeMatched.IsChecked != true && rows.All(row => row.Picker.SelectedIndex <= 0)
                                ? "请至少选择一个要恢复的快手账号。" : null))
                        return;
                    var selected = rows.Where(row => row.Picker.SelectedIndex > 0).ToDictionary(row => row.Conflict.AccountId,
                        row => row.Values[row.Picker.SelectedIndex]!, StringComparer.OrdinalIgnoreCase);
                    if (selected.Count > 0 || includeMatched.IsChecked != true)
                        preparation = await review(selected, includeMatched.IsChecked == true);
                }
                if (!preparation.Ok || preparation.Apply is not { } apply)
                {
                    await InfoDialog.ShowAsync(owner, preparation.Message, "恢复预览更新失败", 520, 180);
                    return;
                }

                var directories = preparation.Directories.Where(d => d.IsKuaishou || !CloudDirectoryConflict.PathsMatch(d.Local, d.Cloud) ||
                    !Directory.Exists(d.Local)).ToArray();
                string Summary()
                {
                    var replace = preparation.Commitments.Count(item => item.UseCloud);
                    var summary = preparation.Summary + (replace > 0 ? $"\n另有 {replace} 个账号已选用云端承诺函。" : "");
                    if (directories.Length == 0 || kuaishou) return summary;
                    var kept = directories.Count(d => d.KeepLocal);
                    var needsFolder = directories.Count(d => d.KeepLocal && !Directory.Exists(d.Local));
                    return summary + $"\n\n目录将保留本机 {kept} 项，更新 {directories.Length - kept} 项。" +
                        (needsFolder > 0 ? $"\n其中 {needsFolder} 项本机目录为空或不可用，可在「目录差异」中选择。" : "");
                }

                if (kuaishou && owner != null && preparation.KuaishouOptions is { Preview: not null } options)
                {
                    if (options.HasLoginSelection && preparation.UnlockKuaishouLoginStates is { } decrypt &&
                        !await CloudLoginPassphraseDialog.ShowAsync(owner, decrypt, options.Sessions))
                    {
                        options.Sessions = options.Credentials = false;
                    }
                    if (retry != null)
                    {
                        options.RestoreDownload = false;
                        options.RestoreDirectories = retry.Values.Any(keys => keys.Contains("work") || keys.Contains("archive"));
                    }
                    KuaishouChangePreview? dialog = null;
                    var settings = RestoreOptions(options, directories, preparation.UnlockKuaishouLoginStates != null,
                        out var refreshOptions, () => dialog?.Refresh());
                    dialog = new KuaishouChangePreview(options, settings!, preparation.Summary.Split('\n')[0],
                        directories.Length == 0 ? null : async () =>
                        {
                            await ConfirmCloudDirectoriesAsync(dialog!, directories);
                            refreshOptions();
                        },
                        preparation.Commitments.Count == 0 ? null : () => ConfirmCloudCommitmentsAsync(dialog!, preparation.Commitments),
                        retry);
                    if (!await dialog.ShowDialog<bool>(owner)) return;
                }
                else
                {
                    var controls = RestoreOptions(preparation.KuaishouOptions, directories,
                        preparation.UnlockKuaishouLoginStates is not null, out var refresh);
                    var confirmed = await ConfirmDialog.ShowAsync(
                        owner,
                        kuaishou ? "从云端下载快手配置" : "从云端下载 TikTok 配置",
                        Summary(),
                        640,
                        preparation.KuaishouOptions is null ? 460 : 660,
                        confirmText: kuaishou ? "确认恢复" : "确定",
                        options: controls,
                        validate: () => preparation.KuaishouOptions?.RestoreDirectories == true &&
                            directories.Any(d => d.IsKuaishou && !d.KeepLocal && !d.UsesSharedRoot && !Directory.Exists(d.Selected))
                            ? "所选快手目录在本机不可用，请重新选择。" : null,
                        editDetails: directories.Length == 0 ? null : async dialog =>
                        {
                            var editable = directories.Where(d => !d.IsKuaishou || preparation.KuaishouOptions?.RestoreDirectories == true).ToArray();
                            if (editable.Length == 0)
                                await InfoDialog.ShowAsync(dialog, "请先勾选「恢复工作目录和归档目录」。", "目录差异", 440, 150);
                            else
                                await ConfirmCloudDirectoriesAsync(dialog, editable);
                            refresh();
                            return Summary();
                        },
                        editCommitments: preparation.Commitments.Count == 0 ? null : async dialog =>
                        {
                            await ConfirmCloudCommitmentsAsync(dialog, preparation.Commitments);
                            return Summary();
                        });
                    if (!confirmed)
                        return;

                    if (kuaishou && preparation.KuaishouOptions is { PublishSettings: false, HasLoginSelection: false, RestoreDownload: false }
                        && (preparation.KuaishouOptions.RestoreDirectories == false || directories.All(item => item.KeepLocal)))
                    {
                        await InfoDialog.ShowAsync(owner, "请选择至少一项恢复内容或目录。", "未选择恢复内容", 420, 160);
                        return;
                    }
                    if (preparation.KuaishouOptions?.HasLoginSelection == true &&
                        preparation.UnlockKuaishouLoginStates is { } unlock &&
                        !await CloudLoginPassphraseDialog.ShowAsync(owner, unlock,
                            preparation.KuaishouOptions.Sessions))
                        return;

                }

                var result = await apply();
                if (result.Ok || result.ConfigChanged)
                    vm.NotifyPlatformCloudConfigImported(kuaishou);
                if (kuaishou && owner != null && preparation.KuaishouOptions is { Failures.Count: > 0, Selection: { } selection } failed)
                {
                    if (await ConfirmDialog.ShowAsync(owner, "部分账号同步失败", result.Message, 560, 300,
                        confirmText: "重新预览失败项", cancelText: "关闭"))
                    {
                        retry = selection.Where(pair => failed.Failures.ContainsKey(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
                        continue;
                    }
                    return;
                }
                if (result.Ok && kuaishou && owner != null && preparation.Issues.Count > 0)
                {
                    var choice = await new KuaishouRestoreReview(preparation.Issues, result.Message, repair != null)
                        .ShowDialog<CloudUploadRow?>(owner);
                    if (choice != null && repair != null) await repair(choice);
                    return;
                }
                await InfoDialog.ShowAsync(
                    owner,
                    result.Message,
                    result.Ok ? "下载配置" : "下载配置失败",
                    560,
                    result.Ok ? 360 : 220);
                return;
            }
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

    private static async Task ConfirmCloudCommitmentsAsync(Window owner, IReadOnlyList<CloudCommitmentChoice> choices)
    {
        var dialog = new Window { Title = "承诺函差异", Width = 720, Height = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Spacing = 10 };
        var selections = new List<CheckBox>();
        foreach (var item in choices)
        {
            var checkbox = new CheckBox { Content = "使用云端承诺函", IsChecked = item.UseCloud };
            selections.Add(checkbox);
            body.Children.Add(new StackPanel { Spacing = 4, Children =
            {
                new TextBlock { Text = item.Account, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = $"本机  {item.LocalPath}", TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = $"云端  {item.CloudFile}", TextWrapping = TextWrapping.Wrap },
                checkbox
            } });
        }
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        var done = new Button { Content = "确定", IsDefault = true };
        done.Click += (_, _) => dialog.Close(true);
        dialog.Content = MessageDialogLayout.Create(body, new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, done } });
        if (await dialog.ShowDialog<bool>(owner))
            for (var i = 0; i < choices.Count; i++) choices[i].UseCloud = selections[i].IsChecked == true;
    }

    private static async Task<bool> ConfirmCloudDirectoriesAsync(Window owner, IReadOnlyList<CloudDirectoryConflict> original)
    {
        IReadOnlyList<CloudDirectoryConflict> items = original.Select(item => item.CopyForEditing()).ToArray();
        Action? refreshRows = null;
        var dialog = new Window
        {
            Title = "工作目录与归档目录差异",
            Width = 760,
            Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock
        {
            Text = "默认保留本机目录。选择统一根目录后，快手按昵称创建工作目录及 archive 归档目录，TikTok 按账号创建独立子目录。",
            TextWrapping = TextWrapping.Wrap
        });
        var available = items.Count(item => item.CanUseCloud);
        var selection = new TextBlock { Text = "当前：保留各账号的本机设置", TextWrapping = TextWrapping.Wrap };
        var keep = new Button { Content = "保留本机" };
        keep.Click += (_, _) =>
        {
            foreach (var item in items) item.RetainLocal();
            selection.Text = "当前：保留各账号的本机设置";
        };
        var cloud = new Button { Content = $"使用可用云端设置（{available}/{items.Count}）", IsEnabled = available > 0 };
        cloud.Click += async (_, _) =>
        {
            try
            {
                foreach (var item in items)
                {
                    if (item.CanUseCloud) item.Select(item.Cloud);
                    else item.RetainLocal();
                }
                selection.Text = "当前：使用各账号的云端设置；不可用的保留本机";
            }
            catch (InvalidOperationException ex) { await InfoDialog.ShowAsync(dialog, ex.Message, "目录不可用", 420, 160); }
        };
        var browse = new Button { Content = "选择统一根目录…" };
        browse.Click += async (_, _) =>
        {
            try
            {
                var folders = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择统一根目录", AllowMultiple = false });
                if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
                CloudDirectoryConflict.SelectKuaishouRoot(items, path);
                foreach (var item in items.Where(item => !item.IsKuaishou)) item.SelectSharedRoot(path);
                selection.Text = $"统一根目录：{path}\n示例：{items[0].Account} → {items[0].Selected}";
                refreshRows?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                await InfoDialog.ShowAsync(dialog, ex.Message, "目录不可用", 420, 160);
            }
        };
        var actions = new WrapPanel();
        foreach (var button in new[] { keep, cloud, browse })
        {
            button.Margin = new Thickness(0, 0, 6, 6);
            actions.Children.Add(button);
        }
        var detail = new StackPanel { Spacing = 6, Children =
        {
            new TextBlock { Text = $"目录差异 · {items.Count} 项", FontWeight = FontWeight.SemiBold },
            actions, selection
        } };
        body.Children.Add(new Border { Padding = new Thickness(10), BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Gray, Child = detail });
        foreach (var item in items)
        {
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            void Refresh() => status.Text = item.KeepLocal ? "保留本机" : $"使用 {item.Selected}";
            void RefreshIndividualChoice()
            {
                selection.Text = "当前：按下方账号逐项设置";
                Refresh();
            }
            refreshRows += Refresh;
            Refresh();
            var keepItem = new Button { Content = "保留本机" };
            keepItem.Click += (_, _) => { item.RetainLocal(); RefreshIndividualChoice(); };
            var useCloud = new Button { Content = "使用云端", IsEnabled = item.CanUseCloud };
            useCloud.Click += async (_, _) =>
            {
                try { item.Select(item.Cloud); RefreshIndividualChoice(); }
                catch (InvalidOperationException ex) { await InfoDialog.ShowAsync(dialog, ex.Message, "目录不可用", 420, 160); }
            };
            var pick = new Button { Content = "浏览本机目录…" };
            pick.Click += async (_, _) =>
            {
                try
                {
                    var folders = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = item.IsArchive ? "选择归档目录" : "选择上传工作目录", AllowMultiple = false });
                    if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path) return;
                    item.Select(path);
                    RefreshIndividualChoice();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    await InfoDialog.ShowAsync(dialog, ex.Message, "目录不可用", 420, 160);
                }
            };
            foreach (var bulk in new[] { keep, cloud }) bulk.Click += (_, _) => Refresh();
            var options = new WrapPanel { Children = { keepItem, useCloud, pick } };
            body.Children.Add(new StackPanel { Spacing = 5, Children =
            {
                new TextBlock { Text = item.Account, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = $"本机  {(item.Local.Length == 0 ? "未配置" : item.Local)}", TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = $"云端（{item.SourceDevice}）  {(item.Cloud.Length == 0 ? "未配置" : item.Cloud)}", TextWrapping = TextWrapping.Wrap },
                options, status
            } });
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
        var accepted = await dialog.ShowDialog<bool>(owner);
        if (accepted)
            for (var i = 0; i < items.Count; i++) original[i].ApplySelection(items[i]);
        return accepted;
    }
}
