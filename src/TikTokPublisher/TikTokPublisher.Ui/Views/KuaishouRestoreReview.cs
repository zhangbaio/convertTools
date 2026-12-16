using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

internal sealed class KuaishouRestoreReview : Window
{
    internal KuaishouRestoreReview(IReadOnlyList<CloudRestoreIssue> issues, string message, bool canRepair)
    {
        Title = "快手配置同步完成";
        Width = 760;
        Height = 550;
        MinWidth = 560;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        var body = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new(22), RowSpacing = 14 };
        Content = body;
        body.Children.Add(new TextBlock { Text = $"同步完成 · {issues.Count} 个账号需要检查",
            FontWeight = FontWeight.SemiBold, FontSize = 20, Foreground = Brush.Parse("#142640") });
        var list = new StackPanel { Spacing = 8 };
        var scroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);
        list.Children.Add(new Border
        {
            Background = Brush.Parse("#EFF6FF"), CornerRadius = new(8), Padding = new(12),
            Child = new TextBlock { Text = message.Split('\n')[0], TextWrapping = TextWrapping.Wrap }
        });
        foreach (var issue in issues)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 14 };
            var details = new StackPanel { Spacing = 4 };
            details.Children.Add(new TextBlock { Text = issue.Name + (issue.Edition == "enterprise" ? " · 企业版" : issue.Edition == "" ? " · 未设置类型" : " · 个人版"),
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
            details.Children.Add(new TextBlock { Text = issue.Details, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#A24E0B") });
            row.Children.Add(details);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            void AddAction(bool login)
            {
                var button = new Button { Content = login ? "去登录" : "去配置" };
                button.Click += (_, _) => Close(new CloudUploadRow(issue.Id, issue.Name, issue.Edition, null,
                    "", issue.Details, issue.Pdf, login));
                actions.Children.Add(button);
            }
            if (canRepair)
            {
                AddAction(false);
                if (issue.Login) AddAction(true);
            }
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            list.Children.Add(new Border { Child = row, Padding = new(10), BorderThickness = new(0, 0, 0, 1),
                BorderBrush = Brush.Parse("#DCE5F2") });
        }
        list.Children.Add(new Expander { Header = "查看完整同步结果", HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap } });
        var done = new Button { Content = "知道了", HorizontalAlignment = HorizontalAlignment.Right };
        done.Classes.Add("primaryAction");
        done.Click += (_, _) => Close();
        Grid.SetRow(done, 2);
        body.Children.Add(done);
    }
}
