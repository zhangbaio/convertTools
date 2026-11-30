using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public sealed class PlatformAiDefaultKeyEditor : UserControl
{
    public void Configure(bool showsTikTok, bool showsKuaishou)
    {
        var panel = new StackPanel { Spacing = 14 };
        Content = panel;
        IsVisible = showsTikTok || showsKuaishou;
        if (!IsVisible)
            return;

        panel.Children.Add(new TextBlock { Text = "平台 AI Key", FontWeight = FontWeight.Bold });
        if (PlatformAiDefaults.Store is not { } store)
        {
            panel.Children.Add(Summary("当前系统无法保存平台 AI Key。"));
            return;
        }

        panel.Children.Add(Summary("该平台账号默认使用这里的 Key。账号专用 Key 优先，同一服务地址的文本和图片模型可共用一个 Key。"));
        if (showsTikTok)
            panel.Children.Add(BuildPlatform(store, PlatformAiTarget.TikTok, "TikTok"));
        if (showsKuaishou)
            panel.Children.Add(BuildPlatform(store, PlatformAiTarget.Kuaishou, "快手"));
        panel.Children.Add(new Separator());
    }

    private static Control BuildPlatform(IPlatformAiDefaultsStore store, PlatformAiTarget platform, string name)
    {
        var primary = new CredentialFields();
        var secondary = new CredentialFields();
        var additional = new Expander
        {
            Header = "第二个服务（可选）",
            Content = secondary.Form,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var status = Summary("");
        var save = new Button { Content = $"保存{name} AI Key" };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        footer.Children.Add(save);
        Grid.SetColumn(status, 1);
        footer.Children.Add(status);

        try
        {
            var config = store.Load(platform);
            primary.Load(config?.Primary);
            secondary.Load(config?.Secondary);
            additional.IsExpanded = config?.Secondary is not null;
            status.Text = config is null && platform == PlatformAiTarget.TikTok
                ? "尚未配置平台默认 Key。若本机有旧版 TikTok 默认 Key，将暂时沿用。"
                : config?.Primary is null && config?.Secondary is null ? "尚未配置默认 Key。" : "已配置默认 Key。";
        }
        catch (Exception)
        {
            status.Text = "读取失败，请重新填写此平台的 AI Key。";
        }

        save.Click += (_, _) =>
        {
            try
            {
                var first = primary.Read();
                var second = secondary.Read();
                if (first is not null && second is not null &&
                    string.Equals(first.Origin, second.Origin, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("同一个服务地址只需配置一次。");
                var config = new PlatformAiKeyConfiguration(first ?? second, first is null ? null : second);
                store.Save(platform, config);
                primary.Load(config.Primary);
                secondary.Load(config.Secondary);
                additional.IsExpanded = config.Secondary is not null;
                status.Text = config.Primary is null ? "已清除默认 Key。" : "已保存，后续任务将使用此配置。";
            }
            catch (ArgumentException ex)
            {
                status.Text = ex.Message;
            }
            catch (Exception)
            {
                status.Text = "保存失败，请重试。";
            }
        };

        return new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = $"{name} 默认 AI Key", FontWeight = FontWeight.SemiBold },
                primary.Form,
                additional,
                footer,
            },
        };
    }

    private static TextBlock Summary(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Classes.Add("pageSummary");
        return label;
    }

    private sealed class CredentialFields
    {
        private readonly TextBox _endpoint = new() { Watermark = "例如 https://api.example.com" };
        private readonly TextBox _key = new() { PasswordChar = '●' };

        public CredentialFields()
        {
            _endpoint.Classes.Add("configurationInput");
            _key.Classes.Add("configurationInput");
            var addressLabel = new TextBlock { Text = "服务地址", VerticalAlignment = VerticalAlignment.Center };
            var keyLabel = new TextBlock { Text = "API Key", VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_endpoint, 1);
            Grid.SetRow(keyLabel, 1);
            Grid.SetRow(_key, 1);
            Grid.SetColumn(_key, 1);
            Form = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("100,*"),
                RowDefinitions = new RowDefinitions("Auto,Auto"),
                ColumnSpacing = 10,
                RowSpacing = 8,
                Children = { addressLabel, _endpoint, keyLabel, _key },
            };
        }

        public Grid Form { get; }

        public void Load(PlatformAiServiceKey? key)
        {
            _endpoint.Text = key?.Origin ?? "";
            _key.Text = key?.Value ?? "";
        }

        public PlatformAiServiceKey? Read() => PlatformAiServiceKey.Create(_endpoint.Text ?? "", _key.Text ?? "");
    }
}
