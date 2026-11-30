using System.Net.Http.Headers;
using System.Net.Http.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using ShortDrama.Core.Posters;
using ShortDrama.Infrastructure.Files;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Views;

public sealed class AccountAiEditor : UserControl
{
    private static readonly HttpClient ProbeHttp = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly (string Id, string Name)[] PosterModes =
    [
        (ClientSettingsDefaults.PosterModeDirect, "AI 直接生成"),
        (ClientSettingsDefaults.PosterModeEraseFixedTitle, "去字后固定字体写入"),
    ];
    private readonly ComboBox _textPresets = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _imagePresets = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly WrapPanel _posterMode = new() { Orientation = Orientation.Horizontal };
    private readonly string _posterModeGroup = $"poster-mode-{Guid.NewGuid():N}";
    private readonly TextBox _publish = PromptBox();
    private readonly TextBlock _imagePromptLabel = new() { Text = "图片提示词" };
    private readonly TextBox _imagePrompt = PromptBox();
    private readonly StackPanel _imagePromptActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Dictionary<string, TikTokAiTextPreset> _textEdits = new();
    private readonly Dictionary<string, TikTokAiImagePreset> _imageEdits = new();
    private ClientSettings _defaults = new();
    private TikTokAccountAiSettings.Library _library = new();
    private TikTokAccountAiSettings.Keys _savedKeys = new();
    private TikTokAccountAiSettings.Keys _draftKeys = new();
    private IReadOnlyList<SharedAiPreset> _sharedPresets = [];
    private PlatformAiKeyConfiguration? _platform;
    private TikTokAccountAiOptions? _draft;

    public AccountAiEditor()
    {
        var form = new StackPanel { Spacing = 10 };
        var title = new TextBlock { Text = "AI 生成" };
        title.Classes.Add("configurationHeading");
        form.Children.Add(title);
        form.Children.Add(PresetRow("AI 文本模型", _textPresets, () => EditTextAsync(false), () => EditTextAsync(true)));
        form.Children.Add(PromptRow("文本提示词", _publish, ClientSettingsDefaults.TikTokUnifiedPublishInfoPrompt));
        form.Children.Add(PresetRow("AI 图片模型", _imagePresets, () => EditImageAsync(false), () => EditImageAsync(true)));
        form.Children.Add(Field("海报模式", _posterMode));
        var resetImagePrompt = new Button { Content = "恢复默认" };
        resetImagePrompt.Click += (_, _) => _imagePrompt.Text = PosterGenerationTemplates.ResolvePlainText(DraftPosterMode(), null);
        var previewImagePrompt = new Button { Content = "发送预览" };
        previewImagePrompt.Click += async (_, _) => await PreviewImagePromptAsync();
        _imagePromptActions.Children.Add(resetImagePrompt);
        _imagePromptActions.Children.Add(previewImagePrompt);
        form.Children.Add(new StackPanel { Spacing = 4, Children = { _imagePromptLabel, _imagePrompt, _imagePromptActions } });
        _imagePromptActions.IsVisible = false;
        Content = form;
        _textPresets.DropDownOpened += (_, _) => RefreshSharedPresets();
        _imagePresets.DropDownOpened += (_, _) => RefreshSharedPresets();
    }

    public void Load(TikTokAccountProfile account, ClientSettings settings)
    {
        _defaults = settings;
        _library = TikTokAccountAiSettings.Load();
        _savedKeys = _library.AccountKeys.GetValueOrDefault(account.Id) ?? new();
        _draftKeys = _savedKeys;
        _sharedPresets = ReadSharedPresets();
        _platform = ReadPlatformPresets();
        var options = account.AiOptions ?? TikTokAccountAiOptions.FromSettings(settings);
        _draft = options with { PosterMode = TikTokAccountAiSettings.ResolvePosterMode(options.PosterMode) };
        _textEdits.Clear();
        _imageEdits.Clear();
        var imageId = _draft.ImagePresetId ?? "";
        if (_library.Image.TryGetValue(imageId, out var image) && !TikTokAccountAiSettings.IsVolcanoPreset(image))
            imageId = "";
        RefreshPresets(_draft.TextPresetId, imageId);
        _publish.Text = TikTokAccountAiSettings.ResolvePublishPrompt(_draft.PublishPrompt);
        LoadPosterModeSelection();
        UpdateImagePrompt();
        IsEnabled = true;
    }

    public void Clear()
    {
        _draft = null;
        _platform = null;
        _savedKeys = new();
        _draftKeys = new();
        _publish.Text = "";
        _imagePromptLabel.Text = "图片提示词";
        _imagePrompt.Text = "";
        _imagePromptActions.IsVisible = false;
        _posterMode.Children.Clear();
        _textPresets.Items.Clear();
        _imagePresets.Items.Clear();
        _textEdits.Clear();
        _imageEdits.Clear();
        IsEnabled = false;
    }

    public void Save(TikTokAccountProfile account)
    {
        if (_draft is null)
            return;

        var keys = _draftKeys;
        if (keys != _savedKeys || _textEdits.Count > 0 || _imageEdits.Count > 0)
            TikTokAccountAiSettings.Save(account.Id, keys, _textEdits.Values, _imageEdits.Values);
        account.AiOptions = CapturePosterPrompt(_draft) with
        {
            TextPresetId = SelectedId(_textPresets),
            ImagePresetId = SelectedId(_imagePresets),
            PublishPrompt = ReadPublishPrompt(),
        };
    }

    internal object CaptureDraftState() => new
    {
        Draft = _draft is { } draft ? CapturePosterPrompt(draft) : null,
        Keys = _draftKeys,
        TextPresets = _textEdits.Values.ToArray(),
        ImagePresets = _imageEdits.Values.ToArray(),
        PublishPrompt = ReadPublishPrompt(),
    };

    private string ReadPublishPrompt()
    {
        var prompt = Read(_publish);
        return string.Equals(prompt.ReplaceLineEndings("\n"),
            ClientSettingsDefaults.TikTokUnifiedPublishInfoPrompt.ReplaceLineEndings("\n"), StringComparison.Ordinal) ? "" : prompt;
    }

    private void LoadPosterModeSelection()
    {
        var mode = DraftPosterMode();
        _posterMode.Children.Clear();
        foreach (var (id, name) in PosterModes)
            AddPosterModeOption(id, name, id == mode);

        if (!PosterModes.Any(choice => choice.Id == mode))
            AddPosterModeOption(mode, PosterModeName(mode), selected: true);
    }

    private void AddPosterModeOption(string id, string name, bool selected)
    {
        var option = new RadioButton
        {
            Content = name,
            Tag = id,
            GroupName = _posterModeGroup,
            IsChecked = selected,
            Margin = new Thickness(0, 0, 18, 4),
        };
        _posterMode.Children.Add(option);
        option.IsCheckedChanged += (_, _) =>
        {
            if (_draft is null || option.IsChecked != true)
                return;

            _draft = CapturePosterPrompt(_draft) with { PosterMode = id };
            UpdateImagePrompt();
        };
    }

    private string DraftPosterMode() => (_draft?.PosterMode ?? ClientSettingsDefaults.PosterMode).Trim().ToLowerInvariant();

    private static string PosterModeName(string mode) => PosterModes.FirstOrDefault(choice => choice.Id == mode).Name ?? (mode switch
    {
        "video_frame" => "视频抽帧生成封面",
        "ai" or "poster_ai_edit" => "参考原海报生成封面",
        "poster_ai_erase_pil_title" => "AI 去字后重绘标题",
        _ => "沿用原图",
    });

    private TikTokAccountAiOptions CapturePosterPrompt(TikTokAccountAiOptions draft)
    {
        var text = _imagePrompt.Text;
        var prompt = string.IsNullOrWhiteSpace(text) ||
                     string.Equals(text.ReplaceLineEndings("\n"),
                         PosterGenerationTemplates.ResolvePlainText(draft.PosterMode, null).ReplaceLineEndings("\n"),
                         StringComparison.Ordinal) ? null : text;
        return draft.PosterMode switch
        {
            PosterGenerationTemplates.DirectMode => draft with { DirectPosterPrompt = prompt },
            PosterGenerationTemplates.EraseMode => draft with { ErasePosterPrompt = prompt },
            _ => draft,
        };
    }

    private async Task PreviewImagePromptAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner ||
            !PosterGenerationTemplates.SupportsPlainText(DraftPosterMode()))
            return;

        var mode = DraftPosterMode();
        var body = _imagePrompt.Text;
        var fields = new StackPanel { Margin = new Thickness(18), Spacing = 10 };
        var prompt = PromptBox(readOnly: true);
        prompt.MaxHeight = 420;
        if (mode == PosterGenerationTemplates.DirectMode)
        {
            var title = Input("示例剧名");
            fields.Children.Add(Field("预览剧名", title));
            title.TextChanged += (_, _) => prompt.Text = PosterGenerationTemplates.ComposePlainText(mode, body, title.Text ?? "");
            prompt.Text = PosterGenerationTemplates.ComposePlainText(mode, body, title.Text ?? "");
        }
        else
        {
            prompt.Text = PosterGenerationTemplates.ComposePlainText(mode, body, "");
        }
        fields.Children.Add(Field("发送内容", prompt));
        var dialog = new Window
        {
            Title = "图片提示词发送预览", Width = 640, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = fields,
        };
        await dialog.ShowDialog(owner);
    }

    private void UpdateImagePrompt()
    {
        var mode = DraftPosterMode();
        _imagePromptLabel.Text = $"图片提示词（{PosterModeName(mode)}）";
        var usesVisiblePrompt = PosterGenerationTemplates.SupportsPlainText(mode);
        _imagePrompt.IsReadOnly = !usesVisiblePrompt;
        _imagePromptActions.IsVisible = usesVisiblePrompt;
        if (usesVisiblePrompt)
        {
            _imagePrompt.Text = PosterGenerationTemplates.ResolvePlainText(mode,
                mode == PosterGenerationTemplates.EraseMode ? _draft?.ErasePosterPrompt : _draft?.DirectPosterPrompt);
            return;
        }

        _imagePrompt.Text = mode switch
        {
            "video_frame" or "ai" or "poster_ai_edit" => PosterRenamer.BuildImageGenerationPrompt(_defaults.FrameCoverPrompt, "示例剧名"),
            "poster_ai_erase_pil_title" => PosterRenamer.DefaultPosterAllTextErasePrompt,
            _ => "当前模式直接使用原图，无需调用图片模型。",
        };
    }

    private TikTokAiTextPreset? SelectedText()
    {
        var id = SelectedId(_textPresets);
        if (FindSharedPreset(id, SharedAiPresetKind.Text) is { } shared)
            return new(shared.Id, shared.Name, shared.Endpoint, shared.Model, shared.Timeout);
        if (PlatformAiModelPreset.IsPlatformPreset(id) && _platform?.FindText(id) is { } platform)
            return TikTokAccountAiSettings.PlatformText(platform);
        return id.Length == 0 ? TikTokAccountAiSettings.DefaultText(_defaults, _platform)
            : _textEdits.GetValueOrDefault(id) ?? _library.Text.GetValueOrDefault(id);
    }

    private TikTokAiImagePreset? SelectedImage()
    {
        var id = SelectedId(_imagePresets);
        if (FindSharedPreset(id, SharedAiPresetKind.Image) is { } shared)
            return new(shared.Id, shared.Name, shared.Endpoint, shared.Model, "2K", shared.Ratio);
        if (PlatformAiModelPreset.IsPlatformPreset(id) && _platform?.FindDoubaoImage(id) is { } platform)
            return TikTokAccountAiSettings.PlatformImage(platform);
        return id.Length == 0 ? TikTokAccountAiSettings.DefaultImage(_defaults, _platform)
            : _imageEdits.GetValueOrDefault(id) ?? _library.Image.GetValueOrDefault(id);
    }

    private SharedAiPreset? FindSharedPreset(string id, SharedAiPresetKind kind) =>
        _sharedPresets.FirstOrDefault(preset => preset.Id == id && preset.Kind == kind);

    private static IReadOnlyList<SharedAiPreset> ReadSharedPresets()
    {
        try { return SharedAiPresetStore.List(); }
        catch (InvalidOperationException) { return []; }
    }

    private static PlatformAiKeyConfiguration? ReadPlatformPresets()
    {
        try { return PlatformAiDefaults.Load(PlatformAiTarget.TikTok); }
        catch (InvalidOperationException) { return null; }
    }

    private void RefreshSharedPresets()
    {
        if (_draft is null)
            return;
        var latest = ReadSharedPresets();
        var platform = ReadPlatformPresets();
        if (_sharedPresets.SequenceEqual(latest) && PlatformAiKeyConfiguration.HasSamePresets(_platform, platform))
            return;
        _sharedPresets = latest;
        _platform = platform;
        RefreshPresets(SelectedId(_textPresets), SelectedId(_imagePresets));
    }

    private IEnumerable<(string Id, string Name)> SharedChoices(SharedAiPresetKind kind) =>
        _sharedPresets.Where(preset => preset.Kind == kind &&
            (kind == SharedAiPresetKind.Text ? _platform?.FindText(preset.Id) : _platform?.FindDoubaoImage(preset.Id)) is null)
            .Select(preset => (preset.Id, $"共享 · {preset.Name}"));

    private void RefreshPresets(string textId, string imageId)
    {
        if (textId.Length > 0)
            textId = _platform?.FindText(textId)?.Id ?? textId;
        if (_platform?.IsRetiredImagePreset(imageId) == true)
            imageId = "";
        else if (imageId.Length > 0)
            imageId = _platform?.FindDoubaoImage(imageId)?.Id ?? imageId;
        Fill(_textPresets, textId, _library.Text.Values.Concat(_textEdits.Values)
            .GroupBy(preset => preset.Id).Select(group => (group.Key, group.Last().Name))
            .Concat(SharedChoices(SharedAiPresetKind.Text))
            .Concat((_platform?.TextPresets ?? []).Select(preset => (preset.Id, $"平台 · {preset.Name}"))),
            TikTokAccountAiSettings.DefaultText(_defaults, _platform).Name);
        Fill(_imagePresets, imageId, _library.Image.Values.Concat(_imageEdits.Values)
            .Where(TikTokAccountAiSettings.IsVolcanoPreset)
            .GroupBy(preset => preset.Id).Select(group => (group.Key, group.Last().Name))
            .Concat(SharedChoices(SharedAiPresetKind.Image))
            .Concat((_platform?.ImagePresets ?? []).Where(preset => preset.SupportsSharedImage)
                .Select(preset => (preset.Id, $"平台 · {preset.Name}"))),
            TikTokAccountAiSettings.DefaultImage(_defaults, _platform).Name);
    }

    private static void Fill(ComboBox box, string? id, IEnumerable<(string Id, string Name)> items, string defaultName)
    {
        box.Items.Clear();
        box.Items.Add(new ComboBoxItem { Content = defaultName, Tag = "" });
        foreach (var item in items.OrderBy(item => item.Name))
            box.Items.Add(new ComboBoxItem { Content = item.Name, Tag = item.Id });
        var selected = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, id ?? ""));
        if (selected is null)
        {
            selected = new ComboBoxItem { Content = "预设缺失（请选择其他预设）", Tag = id };
            box.Items.Add(selected);
        }
        box.SelectedItem = selected;
    }

    private async Task EditTextAsync(bool create)
    {
        if (_draft is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var draft = _draft;
        var id = SelectedId(_textPresets);
        var current = SelectedText();
        var preset = current ?? TikTokAccountAiSettings.DefaultText(_defaults, _platform);
        var readOnly = !create && (SharedAiPresetStore.IsShared(id) || PlatformAiModelPreset.IsPlatformPreset(id) ||
            id.Length == 0);
        var seed = new PlatformAiModelPreset(preset.Id, preset.Name, preset.Endpoint, preset.Model, preset.Timeout);
        var form = new AiModelPresetForm(seed, image: false, readOnly, create);
        var endpoint = form.Endpoint;
        var model = form.Model;
        var name = form.Name;
        var timeout = form.Timeout;
        var key = AccountKeyBox(_draftKeys.Text, preset.Endpoint);
        var originalKey = Read(key);
        var dialog = new DetailWindow(owner, "AI 文本详细配置", create);
        form.AddTo(dialog);
        dialog.Fields.Children.Add(KeyRow("账号专用 API Key", key));
        var probe = new Button { Content = "测试 AI 文本", IsVisible = !readOnly };
        dialog.Fields.Children.Add(probe);
        if (readOnly)
            dialog.Fields.Children.Add(new TextBlock { Text = "可维护账号专用 Key。模型参数可在预设的管理入口修改。" });
        probe.Click += async (_, _) =>
        {
            probe.IsEnabled = false;
            try
            {
                if (ValidateKeyEndpoint(key, originalKey, endpoint, preset.Endpoint) is { } issue)
                {
                    dialog.Message.Text = issue;
                    return;
                }
                var probeKey = Read(key);
                if (probeKey.Length == 0)
                    probeKey = _platform?.Resolve(Read(endpoint), _platform.FindText(id)) ??
                        TikTokAccountAiSettings.ResolveKey(null, Read(endpoint), _defaults.AiTextEndpoint, _defaults.AiTextApiKey);
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds((int)(timeout.Value ?? preset.Timeout)));
                dialog.Message.Text = await ProbeTextAsync(Read(endpoint), Read(model), probeKey, ct.Token);
            }
            catch (Exception)
            {
                dialog.Message.Text = "测试失败，请核对接口地址、模型和网络。";
            }
            finally
            {
                probe.IsEnabled = true;
            }
        };
        dialog.Validate = () => (readOnly ? null : form.Validate()) ??
            ValidateKeyEndpoint(key, originalKey, endpoint, preset.Endpoint);
        if (!await dialog.ShowDialog<bool>(owner) || !ReferenceEquals(_draft, draft))
            return;
        _draftKeys = _draftKeys with { Text = ReadAccountKey(_draftKeys.Text, endpoint, key) };

        var connectionChanged = !TikTokAccountAiSettings.SameEndpoint(Read(endpoint), preset.Endpoint)
            || Read(model) != preset.Model || (int)(timeout.Value ?? preset.Timeout) != preset.Timeout;
        if (!readOnly && (create || current is null || connectionChanged || Read(name) != preset.Name))
        {
            id = create || preset.Id.Length == 0 ? Guid.NewGuid().ToString("N") : preset.Id;
            var savedName = !create && preset.Id.Length == 0 && Read(name) == preset.Name ? Read(model) : Read(name);
            _textEdits[id] = new(id, savedName, Read(endpoint), Read(model), (int)(timeout.Value ?? preset.Timeout));
        }
        RefreshPresets(id, SelectedId(_imagePresets));
    }

    private async Task EditImageAsync(bool create)
    {
        if (_draft is null || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var draft = _draft;
        var id = SelectedId(_imagePresets);
        var current = SelectedImage();
        var preset = current ?? TikTokAccountAiSettings.DefaultImage(_defaults, _platform);
        var readOnly = !create && (SharedAiPresetStore.IsShared(id) || PlatformAiModelPreset.IsPlatformPreset(id) ||
            id.Length == 0);
        var seed = new PlatformAiModelPreset(preset.Id, preset.Name, preset.Endpoint, preset.Model,
            Size: preset.Ratio, Quality: preset.Resolution);
        var form = new AiModelPresetForm(seed, image: true, readOnly, create);
        var endpoint = form.Endpoint;
        var key = AccountKeyBox(_draftKeys.Image, preset.Endpoint);
        var originalKey = Read(key);
        var usesVisiblePrompt = PosterGenerationTemplates.IsSupportedMode(DraftPosterMode());
        var verify = new CheckBox
        {
            Content = usesVisiblePrompt ? "启用标题校验（仅报告）" : "启用标题校验",
            IsChecked = draft.VerifyTitle,
        };
        var verifyMode = usesVisiblePrompt ? null
            : Choice(draft.VerifyMode, ("fallback_repaint", "AI 重试后重绘"), ("warn", "AI 重试后仅警告"), ("blocking", "AI 重试后阻断"));
        var dialog = new DetailWindow(owner, "AI 图片详细配置", create);
        form.AddTo(dialog);
        dialog.Fields.Children.Add(KeyRow("账号专用 API Key", key));
        if (readOnly)
            dialog.Fields.Children.Add(new TextBlock { Text = "可维护账号专用 Key。模型参数可在预设的管理入口修改。" });
        dialog.Fields.Children.Add(verify);
        if (verifyMode is not null)
            dialog.Add("校验失败处理", verifyMode);
        dialog.Validate = () => (readOnly ? null : form.Validate()) ??
            ValidateKeyEndpoint(key, originalKey, endpoint, preset.Endpoint);
        if (!await dialog.ShowDialog<bool>(owner) || !ReferenceEquals(_draft, draft))
            return;
        _draftKeys = _draftKeys with { Image = ReadAccountKey(_draftKeys.Image, endpoint, key) };

        var edited = form.Build(seed, id);
        var connectionChanged = !TikTokAccountAiSettings.SameEndpoint(edited.Endpoint, preset.Endpoint)
            || edited.Model != preset.Model || edited.Quality != preset.Resolution || edited.Size != preset.Ratio;
        if (!readOnly && (create || current is null || connectionChanged || edited.Name != preset.Name))
        {
            id = create || preset.Id.Length == 0 ? Guid.NewGuid().ToString("N") : preset.Id;
            var savedName = !create && preset.Id.Length == 0 && edited.Name == preset.Name ? edited.Model : edited.Name;
            _imageEdits[id] = new(id, savedName, edited.Endpoint, edited.Model, edited.Quality, edited.Size);
        }
        _draft = draft with
        {
            VerifyTitle = verify.IsChecked == true,
            VerifyMode = verifyMode is null ? draft.VerifyMode : SelectedId(verifyMode),
        };
        RefreshPresets(SelectedId(_textPresets), id);
    }

    private static async Task<string> ProbeTextAsync(string endpoint, string model, string key, CancellationToken ct)
    {
        if (!ValidEndpoint(endpoint) || model.Length == 0 || key.Length == 0)
            return "请填写有效的接口地址、模型和 API Key。";

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            model,
            thinking = new { type = "disabled" },
            messages = new[] { new { role = "user", content = "回复 OK" } },
            max_tokens = 8,
        });
        using var response = await ProbeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.IsSuccessStatusCode ? "AI 文本接口可用。" : $"AI 文本测试失败（HTTP {(int)response.StatusCode}）。";
    }

    private static bool ValidEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            && string.IsNullOrEmpty(uri.UserInfo);

    private static string Read(TextBox box) => box.Text?.Trim() ?? "";
    private static string SelectedId(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private static TextBox Input(string text = "") => new() { Text = text, Classes = { "configurationInput" } };
    private static TextBox AccountKeyBox(TikTokAccountAiSettings.BoundKey? current, string endpoint) => new()
    {
        Text = TikTokAccountAiSettings.ResolveKey(current, endpoint, "", ""),
        PasswordChar = '●',
        Watermark = "留空使用匹配服务地址的 TikTok 平台 Key",
        Classes = { "configurationInput" },
    };

    private static string? ValidateKeyEndpoint(TextBox key, string originalKey, TextBox endpoint, string originalEndpoint)
    {
        if (Read(key).Length == 0)
            return null;
        if (!ValidEndpoint(Read(endpoint)))
            return "请先填写有效的 HTTP(S) 接口地址。";
        return Read(key) == originalKey && !TikTokAccountAiSettings.SameEndpoint(Read(endpoint), originalEndpoint)
            ? "接口地址已变更，请清除旧 Key 或填写新地址的 Key。"
            : null;
    }

    private static TikTokAccountAiSettings.BoundKey? ReadAccountKey(
        TikTokAccountAiSettings.BoundKey? current, TextBox endpoint, TextBox key)
    {
        var address = Read(endpoint);
        if (Read(key) is { Length: > 0 } value)
            return new(address, value);
        return current is not null && TikTokAccountAiSettings.SameEndpoint(current.Endpoint, address) ? null : current;
    }
    private static TextBox PromptBox(bool readOnly = false, string? text = null) => new()
    {
        AcceptsReturn = true, IsReadOnly = readOnly, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 150,
        Text = text, Watermark = readOnly ? null : "留空使用默认提示词", Classes = { "configurationInput" },
    };
    private static ComboBox Choice(string selected, params (string Id, string Name)[] choices)
    {
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Classes = { "configurationInput" } };
        foreach (var (id, name) in choices)
            box.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, selected)) ?? box.Items[0];
        return box;
    }

    private static Control PresetRow(string label, ComboBox box, Func<Task> edit, Func<Task> create)
    {
        var details = new Button { Content = "详细配置…" };
        var add = new Button { Content = "新建预设…" };
        details.Click += async (_, _) => await edit();
        add.Click += async (_, _) => await create();
        return Field(label, Row(box, details, add));
    }

    public static Control KeyRow(string label, TextBox box)
    {
        var toggle = new Button();
        var copy = new Button();
        void Refresh()
        {
            toggle.Content = box.RevealPassword ? "隐藏" : "显示";
            toggle.IsEnabled = box.IsEnabled;
            copy.Content = "复制密钥";
            copy.IsVisible = box.IsEnabled && box.RevealPassword;
            copy.IsEnabled = copy.IsVisible && !string.IsNullOrWhiteSpace(box.Text);
        }
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.RevealPasswordProperty || e.Property == TextBox.TextProperty || e.Property == IsEnabledProperty)
                Refresh();
        };
        Refresh();
        toggle.Click += (_, _) => box.RevealPassword = !box.RevealPassword;
        copy.Click += async (_, _) =>
        {
            if (!box.IsEffectivelyEnabled || !box.RevealPassword || string.IsNullOrWhiteSpace(box.Text)) return;
            try
            {
                var clipboard = TopLevel.GetTopLevel(box)?.Clipboard;
                if (clipboard is null) { copy.Content = "剪贴板不可用"; return; }
                await clipboard.SetTextAsync(box.Text);
                if (copy.IsVisible) copy.Content = "已复制";
            }
            catch (Exception)
            {
                if (copy.IsVisible) copy.Content = "复制失败，请重试";
            }
        };
        return Field(label, Row(box, toggle, copy));
    }

    private static Control PromptRow(string label, TextBox box, string defaultPrompt)
    {
        var reset = new Button { Content = "恢复默认", VerticalAlignment = VerticalAlignment.Top };
        reset.Click += (_, _) => box.Text = defaultPrompt;
        return Field(label, Row(box, reset));
    }

    private static Grid Row(params Control[] controls)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        for (var index = 0; index < controls.Length; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(index == 0 ? GridLength.Star : GridLength.Auto));
            Grid.SetColumn(controls[index], index);
            grid.Children.Add(controls[index]);
        }
        return grid;
    }

    private static StackPanel Field(string label, Control input) => new()
    {
        Spacing = 4,
        Children = { new TextBlock { Text = label, Classes = { "configurationLabel" } }, input },
    };

    public sealed class DetailWindow : Window
    {
        public StackPanel Fields { get; } = new() { Spacing = 9, Margin = new Thickness(18) };
        public TextBlock Message { get; } = new() { TextWrapping = TextWrapping.Wrap };
        public Func<string?>? Validate { get; set; }

        public DetailWindow(Window owner, string title, bool create, string? hint = null)
        {
            Styles.Add(new StyleInclude((Uri?)null)
            {
                Source = new Uri("avares://TikTokPublisher.Ui/Themes/ConfigurationFormStyles.axaml"),
            });
            Classes.Set("compact", owner.Classes.Contains("compact"));
            Title = title;
            Width = 560;
            Height = 650;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Fields.Children.Add(new TextBlock
            {
                Text = hint ?? (create ? "连接参数保存在本机。生成选项应用于当前账号。"
                    : "修改已共享的预设会影响使用它的账号。生成选项应用于当前账号。"),
                TextWrapping = TextWrapping.Wrap,
            });
            var cancel = new Button { Content = "取消", IsCancel = true };
            cancel.Click += (_, _) => Close(false);
            var confirm = new Button { Content = "确定", IsDefault = true, Classes = { "primaryAction" } };
            confirm.Click += (_, _) =>
            {
                Message.Text = Validate?.Invoke();
                if (string.IsNullOrEmpty(Message.Text))
                    Close(true);
            };
            var footer = new StackPanel
            {
                Margin = new Thickness(18), Spacing = 8,
                Children = { Message, new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { cancel, confirm },
                } },
            };
            DockPanel.SetDock(footer, Dock.Bottom);
            Content = new DockPanel { Children = { footer, new ScrollViewer { Content = Fields, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled } } };
        }

        public Control Add(string label, Control input)
        {
            var field = Field(label, input);
            Fields.Children.Add(field);
            return field;
        }
    }
}
