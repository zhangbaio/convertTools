using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

internal sealed class KuaishouChangePreview : Window
{
    private readonly IReadOnlyList<string>? _blocked;
    private bool Upload => _blocked != null;
    private readonly HashSet<(string Id, string Key)> _seen = new();
    private readonly KuaishouRestoreOptions _options;
    private readonly StackPanel _rows = new() { Spacing = 6 };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _confirm = new();
    private readonly HashSet<string> _excluded = new();
    private readonly HashSet<(string Id, string Key)> _unchecked = new();
    private CloudRestorePreview? _preview;
    private int _revision;
    private bool _ready;
    private bool _includeDownload = true;
    private readonly IReadOnlyDictionary<string, HashSet<string>>? _retry;

    public KuaishouChangePreview(KuaishouRestoreOptions options, Control controls, string source,
        Func<Task>? directories, Func<Task>? commitments, IReadOnlyDictionary<string, HashSet<string>>? retry,
        IReadOnlyList<string>? blocked = null)
    {
        _options = options;
        _retry = retry;
        _blocked = blocked;
        _includeDownload = !Upload;
        Title = Upload ? "上传快手配置到云端" : "从云端下载快手配置";
        Width = 850;
        Height = 680;
        MinWidth = 600;
        MinHeight = 410;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        var body = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), Margin = new(20), RowSpacing = 12 };
        Content = body;
        var header = new StackPanel { Spacing = 6 };
        header.Children.Add(new TextBlock { Text = source, Foreground = Brushes.SlateGray, TextWrapping = TextWrapping.Wrap });
        _summary.FontSize = 17;
        _summary.FontWeight = FontWeight.SemiBold;
        header.Children.Add(_summary);
        body.Children.Add(header);

        var toolbar = new WrapPanel { ItemSpacing = 8, LineSpacing = 4 };
        void ActionButton(string text, Func<Task> run)
        {
            var button = new Button { Content = text };
            button.Click += async (_, _) =>
            {
                button.IsEnabled = false;
                try { await run(); }
                catch (Exception) { _summary.Text = "无法更新预览，请重新下载。"; _confirm.IsEnabled = false; }
                finally { button.IsEnabled = true; }
            };
            toolbar.Children.Add(button);
        }
        ActionButton(Upload ? "全选无冲突项" : "全选", () => SelectAll(true));
        ActionButton("取消全选", () => SelectAll(false));
        if (directories != null)
            ActionButton("目录差异", async () =>
            {
                if (!_options.RestoreDirectories)
                {
                    await InfoDialog.ShowAsync(this, "请先在同步选项中勾选恢复工作目录和归档目录。", "目录差异", 460, 160);
                    return;
                }
                await directories();
                Refresh();
            });
        if (commitments != null) ActionButton("承诺函选择", async () => { await commitments(); Refresh(); });
        Grid.SetRow(toolbar, 1);
        body.Children.Add(toolbar);
        var content = new StackPanel { Spacing = 12 };
        if (Upload)
        {
            content.Children.Add(controls);
            content.Children.Add(new TextBlock { Text = "首次比较或双方都修改的配置默认保留云端值，请在「查看差异」中逐项确认。", TextWrapping = TextWrapping.Wrap });
            foreach (var reason in blocked!)
                content.Children.Add(new TextBlock { Text = reason, Foreground = Brushes.DarkRed, TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            content.Children.Add(new TextBlock { Text = "标有「仅本机修改」或「双方已修改」的配置默认保留本机值，可在「查看差异」中选择。", TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new Expander { Header = "同步选项", Content = controls, HorizontalAlignment = HorizontalAlignment.Stretch });
        }
        content.Children.Add(_rows);
        var scroll = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2);
        body.Children.Add(scroll);

        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => Close(false);
        _confirm.Classes.Add("primaryAction");
        _confirm.Click += (_, _) =>
        {
            if (!_ready || _preview == null) return;
            _options.Selection = _preview.Accounts.Where(row => !_excluded.Contains(row.Id))
                .ToDictionary(row => row.Id, row => Selected(row));
            _options.RestoreDownload = _includeDownload && _preview.DownloadChanged;
            Close(true);
        };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10, Children = { cancel, _confirm } };
        Grid.SetRow(footer, 3);
        body.Children.Add(footer);
        Opened += (_, _) => Refresh();
        Closed += (_, _) => _revision++;
    }

    private Task SelectAll(bool select)
    {
        if (_preview != null)
        {
            foreach (var row in _preview.Accounts)
            {
                if (select) _excluded.Remove(row.Id);
                else _excluded.Add(row.Id);
            }
            if (!Upload || !select) _includeDownload = select;
            if (select)
                foreach (var row in _preview.Accounts)
                    foreach (var field in row.Fields.Where(f => f.Warning == null))
                        _unchecked.Remove((row.Id, field.Key));
            Render();
        }
        return Task.CompletedTask;
    }

    public async void Refresh()
    {
        var revision = ++_revision;
        _ready = _confirm.IsEnabled = false;
        _summary.Text = "正在核对本机与云端配置…";
        try
        {
            await Task.Delay(150);
            if (revision != _revision) return;
            var result = await Task.Run(_options.Preview!);
            if (revision != _revision) return;
            if (_retry != null)
            {
                var failed = result.Accounts.Where(row => _retry.TryGetValue(row.Id, out var keys) &&
                        (!row.Added || keys.Contains("profile")))
                    .Select(row => row with { Fields = row.Fields.Where(field => _retry[row.Id].Contains(field.Key)).ToArray() })
                    .Where(row => row.Fields.Count > 0).ToArray();
                result = new(_retry.Count, _retry.Count - failed.Length, failed, false);
            }
            foreach (var row in result.Accounts)
                foreach (var field in row.Fields)
                    if (field.Warning != null && _seen.Add((row.Id, field.Key)))
                        _unchecked.Add((row.Id, field.Key));
            _preview = result;
            _ready = true;
            Render();
        }
        catch (Exception)
        {
            if (revision != _revision) return;
            _ready = false;
            _rows.Children.Clear();
            _summary.Text = "无法读取配置差异，请检查本机资料后重新预览。";
        }
    }

    private HashSet<string> Selected(CloudAccountChange row) =>
        row.Fields.Where(field => !_unchecked.Contains((row.Id, field.Key))).Select(field => field.Key).ToHashSet();

    private void UpdateCount()
    {
        if (!_ready || _preview == null) return;
        var selected = _preview.Accounts.Count(row => !_excluded.Contains(row.Id) && Selected(row).Count > 0);
        var syncDownload = _includeDownload && _preview.DownloadChanged;
        if (Upload && _preview.Total == _preview.Accounts.Count && _preview.Accounts.All(row => row.Added) && selected == 0)
            syncDownload = false;
        _confirm.Content = Upload ? (selected == 0 && syncDownload ? "上传下载设置" : $"确认上传（{selected} 个账号）") :
            selected == 0 && syncDownload ? "同步下载设置" : $"确认同步（{selected} 个账号）";
        _confirm.IsEnabled = selected > 0 || syncDownload;
    }

    private void Render()
    {
        if (_preview == null) return;
        _rows.Children.Clear();
        var added = _preview.Accounts.Count(row => row.Added);
        var unchanged = _preview.Total - _preview.Skipped - _preview.Accounts.Count;
        _summary.Text = $"共 {_preview.Total} 个账号 · 新增 {added} · 更新 {_preview.Accounts.Count - added} · 无变化 {unchanged} · 跳过 {_preview.Skipped}";
        if (_preview.DownloadChanged)
        {
            var global = new CheckBox { Content = "全局设置 · 本土剧下载链路或参数有变化", IsChecked = _includeDownload };
            global.IsCheckedChanged += (_, _) => { _includeDownload = global.IsChecked == true; UpdateCount(); };
            _rows.Children.Add(global);
        }
        else if (_retry != null && _preview.Accounts.Count == 0)
            _rows.Children.Add(new TextBlock { Text = "没有可重试的变更。涉及目录时请在同步选项中重新选择目录，身份变化时请重新下载。", TextWrapping = TextWrapping.Wrap });
        else if (_preview.Accounts.Count == 0)
            _rows.Children.Add(new TextBlock { Text = Upload ? "当前没有需要上传的变更。" : _preview.Skipped == 0 ? "本机与云端所选配置一致，无需同步。" : "除跳过项外，无需同步。" });
        foreach (var row in _preview.Accounts)
        {
            var line = new Grid { ColumnDefinitions = new("Auto,2*,Auto,3*,Auto"), ColumnSpacing = 12, Margin = new(8) };
            var check = new CheckBox { IsChecked = !_excluded.Contains(row.Id) && Selected(row).Count > 0,
                IsEnabled = Selected(row).Count > 0 || row.Fields.All(f => f.Warning == null) };
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true)
                {
                    _excluded.Remove(row.Id);
                    if (Selected(row).Count == 0) _unchecked.RemoveWhere(item => item.Id == row.Id);
                }
                else _excluded.Add(row.Id);
                UpdateCount();
            };
            line.Children.Add(check);
            var edition = row.Edition == "enterprise" ? "企业版" : row.Edition == "personal" ? "个人版" : "未设置版本";
            AddText(line, 1, $"{row.Name} · {edition}");
            var identity = Upload ? row.Fields.FirstOrDefault(f => f.Key == "identity") : null;
            AddText(line, 2, identity != null ? "身份变更" : row.Added ? "新增" : "更新");
            var labels = row.Fields.OrderByDescending(field => field.Warning != null)
                .Select(field => field.Label + (field.Warning == null ? "" : $"（{field.Warning}）")).ToArray();
            AddText(line, 3, identity != null ? $"云端 {identity.Incoming} → 本机 {identity.Local}" :
                string.Join("、", labels.Take(4)) + (labels.Length > 4 ? $" 等 {labels.Length} 项" : ""));
            var detail = new Button { Content = identity != null ? "确认更新原档案" : "查看差异" };
            detail.Click += async (_, _) =>
            {
                if (identity == null) { await EditFieldsAsync(row); return; }
                if (!await ConfirmDialog.ShowAsync(this, "确认更新原云端档案",
                    $"「{row.Name}」快手 ID 将从云端{identity.Incoming}改为本机{identity.Local}。\n" +
                    "上传时会重新核验本机快手 ID 和分账版本。核验通过后，在原档案更新 ID、昵称和登录态，清除原登录账号和密码。\n" +
                    "保留发布配置和目录。其他配置可在更新后重新预览。", 560, 330, confirmText: "确认并选中")) return;
                _unchecked.Remove((row.Id, identity.Key));
                _excluded.Remove(row.Id);
                Render();
            };
            Grid.SetColumn(detail, 4);
            line.Children.Add(detail);
            _rows.Children.Add(new Border { Child = line, BorderBrush = Brushes.LightGray, BorderThickness = new(0, 0, 0, 1) });
        }
        UpdateCount();
    }

    private static void AddText(Grid grid, int column, string value)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, column);
        grid.Children.Add(text);
    }

    private async Task EditFieldsAsync(CloudAccountChange row)
    {
        var panel = new StackPanel { Spacing = 8 };
        var controls = new Dictionary<string, CheckBox>();
        foreach (var field in row.Fields)
        {
            var line = new Grid { ColumnDefinitions = new("2*,2*,2*"), ColumnSpacing = 12 };
            var required = row.Added && field.Key is "profile" or "KuaishouId" or "KuaishouNickname";
            var label = field.Warning == null ? field.Label : field.Label + " · " + field.Warning;
            var check = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 176 },
                IsChecked = required || !_unchecked.Contains((row.Id, field.Key)), IsEnabled = !required
            };
            controls.Add(field.Key, check);
            line.Children.Add(check);
            AddText(line, 1, field.Local);
            AddText(line, 2, field.Incoming);
            panel.Children.Add(line);
        }
        var heading = new Grid { ColumnDefinitions = new("2*,2*,2*"), ColumnSpacing = 12 };
        AddText(heading, 0, "配置项");
        AddText(heading, 1, "本机");
        AddText(heading, 2, Upload ? "云端当前值" : "云端或所选值");
        panel.Children.Insert(0, heading);
        if (!await ConfirmDialog.ShowAsync(this, row.Name + " · 配置差异", "", 760, 520,
            confirmText: "确定选择", options: panel)) return;
        foreach (var (key, check) in controls)
            if (check.IsChecked == true) _unchecked.Remove((row.Id, key));
            else _unchecked.Add((row.Id, key));
        if (Selected(row).Count > 0) _excluded.Remove(row.Id);
        else _excluded.Add(row.Id);
        Render();
    }
}
