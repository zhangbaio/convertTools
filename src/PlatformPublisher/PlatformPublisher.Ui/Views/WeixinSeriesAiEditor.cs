using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PlatformPublisher.Desktop.Services;
using ShortDrama.Core.Services;
using ShortDrama.Core.Posters;
using ShortDrama.Infrastructure.AI;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.Views;

internal sealed class WeixinSeriesAiEditor : UserControl
{
    private static readonly HttpClient PreviewClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly ComboBox _textPresets = new();
    private readonly ComboBox _imagePresets = new();
    private readonly ComboBox _mode = new() { ItemsSource = new[] { "重构底图后固定字体写入", "AI 直接生成标题" } };
    private readonly TextBox _textKey = new() { PasswordChar = '●', Watermark = "留空继承模型 API Key" };
    private readonly TextBox _imageKey = new() { PasswordChar = '●', Watermark = "留空继承模型 API Key" };
    private readonly TextBox _textPrompt = Prompt();
    private readonly TextBox _imagePrompt = Prompt();
    private readonly WeixinSeriesAiOptions _stored;
    private readonly TextBlock _status = new() { Classes = { "pageSummary" }, TextWrapping = TextWrapping.Wrap };
    private string _oldTextEndpoint = "";
    private string _oldImageEndpoint = "";
    private string _fixedPrompt = "";
    private string _directPrompt = "";
    private bool _oldFixed;
    private bool _loading;

    public WeixinSeriesAiEditor(WeixinSeriesAiOptions options)
    {
        _stored = options;
        _oldFixed = options.FixedTitle;
        _fixedPrompt = options.FixedPosterPrompt;
        _directPrompt = options.DirectPosterPrompt;
        _textPrompt.Text = DefaultText(options.TextPrompt, WeixinAiPrompts.Text);
        _imagePrompt.Text = PosterPrompt(_oldFixed);
        _mode.SelectedIndex = _oldFixed ? 0 : 1;
        FillChoices(_textPresets, SharedAiPresetKind.Text, options.TextPresetId);
        FillChoices(_imagePresets, SharedAiPresetKind.Image, options.ImagePresetId);
        ChangePreset(SharedAiPresetKind.Text);
        ChangePreset(SharedAiPresetKind.Image);
        _textPresets.SelectionChanged += (_, _) => ChangePreset(SharedAiPresetKind.Text);
        _imagePresets.SelectionChanged += (_, _) => ChangePreset(SharedAiPresetKind.Image);
        _mode.SelectionChanged += (_, _) =>
        {
            CapturePosterPrompt();
            _oldFixed = _mode.SelectedIndex != 1;
            _imagePrompt.Text = PosterPrompt(_oldFixed);
        };
        Content = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "AI 生成", Classes = { "configurationHeading" } },
                Field("AI 文本模型", PresetRow(_textPresets, SharedAiPresetKind.Text)),
                Field("AI 文本 API Key", WithActions(_textKey, Reveal(_textKey))),
                Field("文本提示词", WithActions(_textPrompt,
                    Button("恢复默认", () => _textPrompt.Text = WeixinAiPrompts.Text),
                    AsyncButton("预览文案", PreviewCopyAsync))),
                Field("AI 图片模型", PresetRow(_imagePresets, SharedAiPresetKind.Image)),
                Field("AI 图片 API Key", WithActions(_imageKey, Reveal(_imageKey))),
                Field("海报模式", _mode),
                Field("海报提示词（3:4）", WithActions(_imagePrompt,
                    Button("恢复默认", () => _imagePrompt.Text = _oldFixed ? WeixinAiPrompts.FixedTitlePoster : WeixinAiPrompts.DirectPoster),
                    AsyncButton("预览提示词", PreviewPosterAsync))),
                _status,
            },
        };
    }

    public WeixinSeriesAiOptions Read()
    {
        RememberKey(_stored.TextKeys, _oldTextEndpoint, _textKey.Text);
        RememberKey(_stored.ImageKeys, _oldImageEndpoint, _imageKey.Text);
        CapturePosterPrompt();
        return _stored with
        {
            TextPresetId = Selected(_textPresets), ImagePresetId = Selected(_imagePresets),
            TextPrompt = Custom(_textPrompt.Text, WeixinAiPrompts.Text),
            PosterMode = _oldFixed ? PosterGenerationTemplates.EraseMode : PosterGenerationTemplates.DirectMode,
            FixedPosterPrompt = _fixedPrompt, DirectPosterPrompt = _directPrompt,
        };
    }

    private void CapturePosterPrompt()
    {
        if (_oldFixed) _fixedPrompt = Custom(_imagePrompt.Text, WeixinAiPrompts.FixedTitlePoster);
        else _directPrompt = Custom(_imagePrompt.Text, WeixinAiPrompts.DirectPoster);
    }

    private string PosterPrompt(bool fixedTitle) => fixedTitle
        ? DefaultText(_fixedPrompt, WeixinAiPrompts.FixedTitlePoster)
        : DefaultText(_directPrompt, WeixinAiPrompts.DirectPoster);

    private void ChangePreset(SharedAiPresetKind kind)
    {
        if (_loading) return;
        var text = kind == SharedAiPresetKind.Text;
        var input = text ? _textKey : _imageKey;
        var keys = _stored.Keys(kind);
        RememberKey(keys, text ? _oldTextEndpoint : _oldImageEndpoint, input.Text);
        var preset = (text ? _textPresets : _imagePresets).SelectedItem as ComboBoxItem;
        var defaults = YunfanClientSettingsRepository.Shared.Load();
        var endpoint = WeixinSeriesAiSettings.EndpointKey(preset?.DataContext is SharedAiPreset selected
            ? selected.Endpoint
            : (preset?.Tag as string) is { Length: > 0 } ? ""
            : text ? defaults.AiTextEndpoint : WeixinSeriesAiSettings.ImageEndpoint(defaults));
        if (text) _oldTextEndpoint = endpoint;
        else _oldImageEndpoint = endpoint;
        input.Text = keys.GetValueOrDefault(endpoint) ?? "";
        input.IsEnabled = endpoint.Length > 0;
    }

    private void FillChoices(ComboBox combo, SharedAiPresetKind kind, string selected)
    {
        _loading = true;
        try
        {
            var choices = SharedAiPresetStore.List().Where(item => item.Kind == kind)
                .Select(item => new ComboBoxItem { Content = item.Name, Tag = item.Id, DataContext = item }).ToList();
            choices.Insert(0, new ComboBoxItem { Content = "本机默认", Tag = "" });
            if (selected.Length > 0 && choices.All(item => (string?)item.Tag != selected))
                choices.Add(new ComboBoxItem { Content = "预设已缺失", Tag = selected });
            combo.ItemsSource = choices;
            combo.SelectedItem = choices.First(item => (string?)item.Tag == selected);
        }
        finally { _loading = false; }
    }

    private Control PresetRow(ComboBox combo, SharedAiPresetKind kind) => WithActions(combo,
        AsyncButton("详细配置…", () => EditPresetAsync(combo, kind, create: false)),
        AsyncButton("新建预设…", () => EditPresetAsync(combo, kind, create: true)));

    private async Task EditPresetAsync(ComboBox combo, SharedAiPresetKind kind, bool create)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var id = Selected(combo);
        if (!create && id.Length == 0)
        {
            var defaults = YunfanClientSettingsRepository.Shared.Load();
            var text = kind == SharedAiPresetKind.Text;
            await ShowTextAsync(owner, "本机默认", $"{(text ? defaults.AiTextEndpoint : WeixinSeriesAiSettings.ImageEndpoint(defaults))}\n" +
                $"{(text ? defaults.AiTextModel : PosterImageConfigHelper.IsOpenAiImageProvider(defaults.ImageProvider) ? defaults.OfoxImage2ModelId : defaults.ImageModelId)}");
            return;
        }
        var editor = new SharedAiPresetEditor();
        editor.Configure(kind, create ? "" : id);
        var dialog = new Window { Title = "共享 AI 模型预设", Width = 590, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new Border { Padding = new Thickness(16), Child = editor } };
        editor.PresetSaved += saved => dialog.Close(saved.Id);
        var chosen = await dialog.ShowDialog<string?>(owner);
        FillChoices(combo, kind, chosen ?? id);
        ChangePreset(kind);
    }

    private async Task PreviewCopyAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var options = Read();
        var settings = WeixinSeriesAiSettings.ApplyText(YunfanClientSettingsRepository.Shared.Load(), options);
        var title = new TextBox { Watermark = "原剧名" };
        var synopsis = new TextBox { Watermark = "原简介（可留空）", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80 };
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        using var cancellation = new CancellationTokenSource();
        var panel = new StackPanel { Margin = new Thickness(14), Spacing = 8 };
        var dialog = new Window { Title = "视频号文案预览", Width = 570, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        dialog.Closed += (_, _) => cancellation.Cancel();
        var generate = new Button { Content = "生成预览" };
        generate.Click += async (_, _) =>
        {
            generate.IsEnabled = false;
            result.Text = "正在生成并校验…";
            try
            {
                var copy = await new WeixinPublishCopyGenerator(PreviewClient).GenerateAsync(settings.AiTextEndpoint,
                    settings.AiTextApiKey, settings.AiTextModel, settings.AiTextTimeoutSeconds,
                    title.Text ?? "", synopsis.Text, options.TextPrompt, null, cancellation.Token);
                result.Text = $"校验通过\n新剧名　{copy.Title}\n简介　{copy.Description}\n推荐语　{copy.Recommendation}";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex) { result.Text = ex.Message; }
            finally { generate.IsEnabled = true; }
        };
        panel.Children.Add(title);
        panel.Children.Add(synopsis);
        panel.Children.Add(generate);
        panel.Children.Add(result);
        await dialog.ShowDialog(owner);
    }

    private Task PreviewPosterAsync() =>
        TopLevel.GetTopLevel(this) is Window owner
            ? ShowTextAsync(owner, "海报提示词预览", WeixinAiPrompts.PosterRequest(_oldFixed, _imagePrompt.Text ?? "", "归来见春山"))
            : Task.CompletedTask;

    private static Task ShowTextAsync(Window owner, string title, string text) =>
        new Window { Title = title, Width = 605, Height = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = new TextBlock { Margin = new Thickness(18), Text = text, TextWrapping = TextWrapping.Wrap } } }.ShowDialog(owner);

    private static void RememberKey(Dictionary<string, string> keys, string endpoint, string? value)
    {
        if (endpoint.Length == 0) return;
        if (string.IsNullOrWhiteSpace(value)) keys.Remove(endpoint);
        else keys[endpoint] = value.Trim();
    }
    private static string Selected(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private static string Custom(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == fallback ? "" : value.Trim();
    private static string DefaultText(string value, string fallback) => value.Length == 0 ? fallback : value;
    private static TextBox Prompt() => new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 92, MaxHeight = 178 };
    private static Button Reveal(TextBox input)
    {
        var button = new Button { Content = "显示" };
        button.Click += (_, _) => { input.RevealPassword = !input.RevealPassword; button.Content = input.RevealPassword ? "隐藏" : "显示"; };
        return button;
    }
    private static Button Button(string title, Action action)
    {
        var button = new Button { Content = title, VerticalAlignment = VerticalAlignment.Top };
        button.Click += (_, _) => action();
        return button;
    }
    private Button AsyncButton(string title, Func<Task> action)
    {
        var button = new Button { Content = title, VerticalAlignment = VerticalAlignment.Top };
        button.Click += async (_, _) =>
        {
            try { _status.Text = ""; await action(); }
            catch (Exception ex) { _status.Text = ex.Message; }
        };
        return button;
    }
    private static Control Field(string label, Control input) =>
        new StackPanel { Spacing = 5, Children = { new TextBlock { Text = label, Classes = { "configurationLabel" } }, input } };
    private static Control WithActions(Control input, params Button[] actions)
    {
        input.Classes.Add("configurationInput");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*" + string.Concat(actions.Select(_ => ",Auto"))), ColumnSpacing = 8 };
        grid.Children.Add(input);
        for (var index = 0; index < actions.Length; index++)
        {
            Grid.SetColumn(actions[index], index + 1);
            grid.Children.Add(actions[index]);
        }
        return grid;
    }
}
