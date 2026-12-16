using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PublisherShared.Licensing.Ui;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

public sealed partial class CloudConfigButtons : UserControl
{
    private readonly Button _upload;
    private readonly Button _download;
    private readonly Border _downloadHost;
    private SystemServicesViewModel? _vm;
    private Func<Task<IKuaishouCloudConfigSection>>? _kuaishou;
    private Action? _refreshKuaishouLogins;
    private Func<CloudUploadRow, Task>? _repairAccount;
    private bool _refreshing;
    private bool _busy;
    private bool _hasBackup;
    private DateTimeOffset _lastCheck;
    private string _platform = "TikTok";

    private readonly Grid _buttons = new() { ColumnDefinitions = new("*,*,*,*"), ColumnSpacing = 4 };

    public double ButtonSpacing
    {
        get => _buttons.ColumnSpacing;
        set => _buttons.ColumnSpacing = value;
    }

    public CloudConfigButtons()
    {
        _upload = CreateButton("M5,18 A4,4 0 0 1 5,10 A6,6 0 0 1 17,9 A4.5,4.5 0 0 1 19,18 M12,21 L12,10 M8,14 L12,10 L16,14");
        _download = CreateButton("M5,18 A4,4 0 0 1 5,10 A6,6 0 0 1 17,9 A4.5,4.5 0 0 1 19,18 M12,10 L12,22 M8,18 L12,22 L16,18");
        _downloadHost = new Border { Child = _download };
        _localExport = CreateButton("M9,8 H3 V21 H21 V8 H15 M12,15 V2 M7,7 L12,2 L17,7");
        _localImport = CreateButton("M9,8 H3 V21 H21 V8 H15 M12,2 V16 M7,11 L12,16 L17,11");
        SetLabel(_localExport, "导出账号配置到本地文件");
        SetLabel(_localImport, "从本地文件导入账号配置");
        _localExport.Click += async (_, _) => await TransferAsync(importing: false);
        _localImport.Click += async (_, _) => await TransferAsync(importing: true);
        foreach (var item in new Control[] { _upload, _downloadHost, _localExport, _localImport })
        {
            Grid.SetColumn(item, _buttons.Children.Count);
            _buttons.Children.Add(item);
        }
        Content = _buttons;
        _upload.Click += async (_, _) => await RunAsync(true);
        _download.Click += async (_, _) => await RunAsync(false);
        Loaded += async (_, _) => await RefreshAsync();
        PointerEntered += async (_, _) => await RefreshAsync();
        _upload.GotFocus += async (_, _) => await RefreshAsync();
        UpdateButtons();
    }

    public void Configure(SystemServicesViewModel vm, Func<Task<IKuaishouCloudConfigSection>>? kuaishou = null, Func<bool>? busy = null, Action? refreshKuaishouLogins = null, Func<CloudUploadRow, Task>? repairAccount = null)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnServicesChanged;
        _vm = vm;
        _kuaishou = kuaishou;
        _refreshKuaishouLogins = refreshKuaishouLogins;
        _repairAccount = repairAccount;
        _tasksRunning = busy;
        _platform = kuaishou is null ? "TikTok" : "快手";
        vm.PropertyChanged += OnServicesChanged;
        SetLabel(_upload, $"上传{_platform}配置到云端");
        SetLabel(_download, $"从云端下载{_platform}配置");
        UpdateButtons();
    }

    private async void OnServicesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemServicesViewModel.CloudConfigSyncEnabled))
        {
            _hasBackup = false;
            _lastCheck = default;
            UpdateButtons();
            await RefreshAsync();
        }
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || _vm?.CloudConfigSyncEnabled != true || DateTimeOffset.UtcNow - _lastCheck < TimeSpan.FromSeconds(15)) return;
        _refreshing = true;
        _lastCheck = DateTimeOffset.UtcNow;
        try
        {
            var result = await new TikTokManagementConfigSyncService().FetchPlatformMetaAsync(_kuaishou is not null);
            _hasBackup = result.Ok && result.Exists;
            UpdateButtons(result.Ok ? null : "无法读取云端备份，移入重试");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            _hasBackup = false;
            UpdateButtons("无法读取云端备份，移入重试");
        }
        finally { _refreshing = false; }
    }

    private async Task RunAsync(bool upload)
    {
        if (_vm is not { CloudConfigSyncEnabled: true } vm || vm.IsBusy || _busy) return;
        _busy = true;
        UpdateButtons();
        var owner = TopLevel.GetTopLevel(this) as Window;
        try
        {
            var ks = _kuaishou is not null;
            if (upload && ks) _refreshKuaishouLogins?.Invoke();
            var service = new TikTokManagementConfigSyncService(ks ? await _kuaishou!() : null);
            if (upload) await SystemServicesView.UploadCloudConfigAsync(owner, vm, service, ks);
            else await SystemServicesView.DownloadCloudConfigAsync(owner, vm, service, ks, _repairAccount);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await InfoDialog.ShowAsync(owner, ex.Message, "同步配置失败", 520, 180);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
            _lastCheck = default;
            await RefreshAsync();
        }
    }

    private void UpdateButtons(string? failure = null)
    {
        _upload.IsEnabled = !_busy && _vm?.CloudConfigSyncEnabled == true;
        _localExport.IsEnabled = _localImport.IsEnabled = _upload.IsEnabled;
        _download.IsEnabled = _upload.IsEnabled && _hasBackup;
        ToolTip.SetTip(_downloadHost, _hasBackup ? $"从云端下载{_platform}配置" :
            failure ?? (_vm?.CloudConfigSyncEnabled == true ? "暂无云端备份" : "请先登录软件账号"));
    }

    private static Button CreateButton(string icon) => new()
    {
        MinWidth = 34, Height = 32, Padding = new Thickness(4), HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        Content = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(icon), Stretch = Stretch.Uniform, Width = 16, Height = 16,
            Stroke = Brushes.DodgerBlue, StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round }
    };

    private static void SetLabel(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        ToolTip.SetTip(button, text);
        button.GotFocus += (_, _) => ToolTip.SetIsOpen(button, true);
        button.LostFocus += (_, _) => ToolTip.SetIsOpen(button, false);
    }
}
