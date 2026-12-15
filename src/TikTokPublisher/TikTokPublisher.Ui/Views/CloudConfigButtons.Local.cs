using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public sealed partial class CloudConfigButtons
{
    private readonly Button _localExport;
    private readonly Button _localImport;
    private Func<bool>? _tasksRunning;
    private static readonly FilePickerFileType PackageType = new("账号配置包") { Patterns = ["*.yfconfig"] };

    private async Task TransferAsync(bool importing)
    {
        if (_busy || _vm is not { CloudConfigSyncEnabled: true } vm || vm.IsBusy ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        _busy = true;
        UpdateButtons();
        try
        {
            ClientWorkspace.CheckCurrent();
            if (_tasksRunning?.Invoke() == true)
                throw new InvalidOperationException("请等下载、发布队列或登录任务结束后再操作。");
            IWorkspaceAccountTransfer transfer = _kuaishou == null ? new TikTokWorkspaceTransfer() :
                await _kuaishou() as IWorkspaceAccountTransfer ?? throw new InvalidOperationException("当前版本没有快手本地导入导出服务。");
            WorkspacePackage? package = null;
            var service = new TikTokManagementConfigSyncService();
            if (importing)
            {
                var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                    { Title = $"导入{_platform}账号", FileTypeFilter = [PackageType], AllowMultiple = false });
                if (files.SingleOrDefault()?.TryGetLocalPath() is not { } file) return;
                if (WorkspacePackage.RequiresPassword(file))
                {
                    var input = new TextBox { PasswordChar = '●', Watermark = "文件密码" };
                    if (!await ConfirmDialog.ShowAsync(owner, "解密账号配置包", "请输入导出时设置的文件密码。", 450, 220,
                        options: input)) return;
                    var password = input.Text ?? "";
                    package = await Task.Run(() => WorkspacePackage.Load(file, _platform, password));
                }
                else
                    package = await Task.Run(() => WorkspacePackage.LoadForAccountAsync(file, _platform, service, default));
            }
            var choices = await Task.Run(() => package == null ? transfer.ListLocal() : transfer.Preview(package));
            if (choices.Length == 0) throw new InvalidOperationException("当前工作区暂无可导出的账号。");
            var rows = choices.Select(x => new CheckBox
            {
                Content = x.Name + (importing ? x.Exists ? "  ·  已有或冲突" : "  ·  新增" : ""),
                IsChecked = !x.Exists, Tag = x.Id
            }).ToArray();
            var all = new CheckBox { Content = "全选", IsChecked = rows.All(x => x.IsChecked == true) };
            all.Click += (_, _) => { foreach (var item in rows) item.IsChecked = all.IsChecked; };
            var list = new StackPanel { Spacing = 4 };
            foreach (var item in rows) list.Children.Add(item);
            var overwrite = new CheckBox { Content = "更新已勾选的已有账号配置，保留原工作目录", IsVisible = importing && choices.Any(x => x.Exists) };
            var include = new CheckBox
            {
                Content = _kuaishou != null
                    ? importing ? "完整迁移（恢复登录信息、模型密钥及包内下载源配置）" : "完整迁移（加密包含登录信息、模型密钥及下载源配置）"
                    : importing ? "同时恢复包中的登录凭据、登录状态及模型密钥" : "包含登录凭据、登录状态及模型密钥（加密导出）",
                IsVisible = !importing || package?.ContainsSecrets == true
            };
            var options = new StackPanel { Spacing = 6, Children =
            {
                new TextBlock { Text = $"当前工作区  {ClientWorkspace.User}    ·    {_platform}", FontWeight = FontWeight.SemiBold },
                all, new ScrollViewer { MaxHeight = 195, Content = list }, overwrite, include
            } };
            var title = importing ? "导入账号配置" : "导出账号配置";
            var note = importing ? "仅导入到当前工作区。已有账号默认跳过。下一步选择工作根目录。" :
                "包含发布配置、提示词和证明材料。勾选登录信息后将自动加密，导入时需联网登录同一软件账号。";
            if (_kuaishou != null)
                note = importing
                    ? package?.ContainsSecrets == true
                        ? "换机请勾选完整迁移。包内下载源和下载账号将覆盖当前工作区对应设置，保留本机设备号。已有快手账号默认跳过。"
                        : "普通包不含登录信息、模型密钥和下载源。换机请从原电脑勾选完整迁移后重新导出。"
                    : "换机请勾选完整迁移，包含快手密码、登录态及下载账号。导入时需联网登录同一软件账号。视频需单独迁移。";
            if (!await ConfirmDialog.ShowAsync(owner, title, note, 560, 520, importing ? "下一步" : "导出", options: options,
                validate: () => !rows.Any(x => x.IsChecked == true) ? "请选择账号。" : null)) return;
            var ids = rows.Where(x => x.IsChecked == true).Select(x => (string)x.Tag!).ToHashSet();
            var secrets = include.IsChecked == true && include.IsVisible;
            var update = overwrite.IsChecked == true;
            string message;
            if (package == null)
            {
                var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = title, SuggestedFileName = $"{_platform}账号配置-{DateTime.Now:yyyyMMdd-HHmmss}.yfconfig",
                    DefaultExtension = "yfconfig", FileTypeChoices = [PackageType]
                });
                if (file?.TryGetLocalPath() is not { } path) return;
                await Task.Run(() => transfer.ExportSelected(ids, secrets).SaveForAccountAsync(path, service, default));
                message = $"已导出 {ids.Count} 个账号。";
            }
            else
            {
                var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    { Title = "选择工作根目录", AllowMultiple = false });
                if (folders.SingleOrDefault()?.TryGetLocalPath() is not { } root) return;
                if (_tasksRunning?.Invoke() == true) throw new InvalidOperationException("当前有任务运行，请稍后导入。");
                message = await Task.Run(() => transfer.ImportAsync(package, ids, root, update, secrets, CancellationToken.None));
                vm.NotifyPlatformCloudConfigImported(_kuaishou != null);
            }
            await InfoDialog.ShowAsync(owner, message, title, 530, importing && _kuaishou != null ? 380 : 210);
        }
        catch (Exception ex) { await InfoDialog.ShowAsync(owner, ex.Message, "账号配置操作失败", 530, 220); }
        finally { _busy = false; UpdateButtons(); }
    }
}
