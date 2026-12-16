using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PublisherShared.Licensing.Ui;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

internal sealed class KuaishouUploadReview : Window
{
    private sealed record Choice(bool Upload = false, CloudUploadRow? Repair = null, IReadOnlySet<string>? Retry = null);

    internal static async Task RunAsync(Window owner, SystemServicesViewModel vm, TikTokManagementConfigSyncService service,
        Func<CloudUploadRow, Task>? repair)
    {
        if (vm.IsBusy) return;
        vm.IsBusy = true;
        CloudUploadRow? fix = null;
        try
        {
            IReadOnlySet<string>? selection = null;
            string? scope = null;
            while (true)
            {
                using var package = await Task.Run(() => service.PrepareUpload(true, selection));
                if (!package.Ok || package.Accounts.Count == 0 || (scope != null && scope != package.UploadScope))
                {
                    await InfoDialog.ShowAsync(owner, package.Ok ? "账号已变化，请重新打开上传窗口。" : package.Message, "无法上传", 520, 200);
                    return;
                }
                scope = package.UploadScope;
                var choice = await new KuaishouUploadReview(package.Accounts, null, repair != null).ShowDialog<Choice?>(owner);
                if (choice?.Upload == true)
                {
                    var result = await service.UploadAsync(package);
                    choice = await new KuaishouUploadReview(package.Accounts, result, repair != null).ShowDialog<Choice?>(owner);
                }
                if (choice?.Retry is { Count: > 0 } retry)
                {
                    selection = retry;
                    continue;
                }
                fix = choice?.Repair;
                break;
            }
        }
        finally { vm.IsBusy = false; }
        if (fix != null && repair != null) await repair(fix);
    }

    private KuaishouUploadReview(IReadOnlyList<CloudUploadRow> rows, TikTokConfigSyncResult? result, bool repair)
    {
        Title = result == null ? "确认上传快手配置" : result.Ok ? "快手配置上传完成" : "快手配置上传未确认";
        Width = 790;
        Height = 590;
        MinWidth = 610;
        MinHeight = 420;
        Background = Brushes.White;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var ready = rows.Where(a => a.Problem == null).ToArray();
        var skipped = rows.Where(a => a.Problem != null).ToArray();
        var scope = rows.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retry = result?.Ok == true ? skipped.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase) : scope;
        var body = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), Margin = new Thickness(22), RowSpacing = 14 };
        Content = body;
        void Add(Control control, int index)
        {
            Grid.SetRow(control, index);
            body.Children.Add(control);
        }
        static TextBlock Text(string value, int size = 14, string color = "#18304C") => new()
        {
            Text = value, FontSize = size, Foreground = Brush.Parse(color), TextWrapping = TextWrapping.Wrap,
            FontWeight = size > 14 ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center
        };
        Button ActionButton(string label, Choice? action)
        {
            var button = new Button { Content = label, MinHeight = 32 };
            button.Click += (_, _) => Close(action);
            return button;
        }
        Add(Text(Title!, 21), 0);
        var status = result == null ? "可上传" : result.Ok ? "已上传" : "未确认";
        var summary = new StackPanel { Spacing = 6 };
        summary.Children.Add(Text($"共 {rows.Count} 个账号      {status} {ready.Length} 个      自动跳过 {skipped.Length} 个", 16));
        summary.Children.Add(Text(result?.Message ?? "将加密上传登录信息、模型密钥、模板及下载配置。跳过的账号保留原云端备份。",
            13, result?.Ok == false ? "#AB4212" : "#526982"));
        Add(new Border { Child = summary, Background = Brush.Parse("#F1F6FF"), CornerRadius = new(8), Padding = new(14) }, 1);

        StackPanel List(IEnumerable<CloudUploadRow> items)
        {
            var panel = new StackPanel();
            foreach (var row in items)
            {
                var line = new Grid { ColumnDefinitions = new("2*,3*,Auto"), ColumnSpacing = 10 };
                var name = new StackPanel { Spacing = 3 };
                name.Children.Add(Text(row.Name, 15));
                name.Children.Add(Text(row.Edition == "personal" ? "个人版" : "企业版", 12, "#667991"));
                line.Children.Add(name);
                var details = Text(row.Problem ?? row.Details, 13, row.Problem != null ? "#A84B08" : "#48617E");
                Grid.SetColumn(details, 1);
                line.Children.Add(details);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
                if (row.Problem != null && repair) actions.Children.Add(ActionButton("去修复", new(Repair: row)));
                if (rows.Count > 1 && (result?.Ok != true || row.Problem != null))
                    actions.Children.Add(ActionButton(row.Problem == null ? "单独上传" : "重新检测", new(Retry: new HashSet<string> { row.Id })));
                Grid.SetColumn(actions, 2);
                line.Children.Add(actions);
                panel.Children.Add(new Border { Child = line, BorderThickness = new(0, 0, 0, 1),
                    BorderBrush = Brush.Parse("#DFE7F4"), Padding = new(10, 10) });
            }
            return panel;
        }
        var content = new StackPanel { Spacing = 8 };
        if (skipped.Length > 0)
            content.Children.Add(new Expander { Header = $"自动跳过 {skipped.Length} 个 · 查看原因", IsExpanded = true,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = List(skipped) });
        if (ready.Length > 0)
        {
            content.Children.Add(Text($"{status}账号", 16));
            content.Children.Add(List(ready));
        }
        Add(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }, 2);
        var footer = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8 };
        if (retry.Count > 0) footer.Children.Add(ActionButton(result?.Ok == true ? "仅重试跳过账号" : "重新检测", new(Retry: retry)));
        footer.Children.Add(ActionButton(result == null ? "取消" : "完成", null));
        if (result == null)
        {
            var upload = ActionButton($"确认上传 {ready.Length} 个", new(Upload: true));
            upload.Classes.Add("primaryAction");
            upload.IsEnabled = ready.Length > 0;
            footer.Children.Add(upload);
        }
        Add(footer, 3);
    }
}
