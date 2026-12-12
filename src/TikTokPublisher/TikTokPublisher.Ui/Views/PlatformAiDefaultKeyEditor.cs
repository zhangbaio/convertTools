using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Views;

public sealed class PlatformAiDefaultKeyEditor : UserControl
{
    public void Configure(PlatformAiKeySettingsViewModel? settings, bool show)
    {
        IsVisible = show;
        if (!show)
            return;
        var panel = new StackPanel { Spacing = 14 };
        Content = panel;
        panel.Children.Add(new TextBlock { Text = "共享 AI 模型", FontWeight = FontWeight.Bold });
        if (settings is null)
        {
            panel.Children.Add(new TextBlock { Text = "当前系统无法保存 AI 配置。", Classes = { "pageSummary" } });
            return;
        }

        var presets = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 24 };
        var textPreset = BuildPresetPicker(settings, image: false);
        var imagePreset = BuildPresetPicker(settings, image: true);
        Grid.SetColumn(imagePreset, 1);
        presets.Children.Add(textPreset);
        presets.Children.Add(imagePreset);
        panel.Children.Add(presets);

        var status = new TextBlock { Classes = { "pageSummary" }, TextWrapping = TextWrapping.Wrap };
        status.Bind(TextBlock.TextProperty, new Binding(nameof(settings.Status)) { Source = settings });
        status.Bind(IsVisibleProperty, new Binding(nameof(settings.Status))
        {
            Source = settings,
            Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty,
        });
        panel.Children.Add(status);
        panel.Children.Add(new Separator());
    }

    private Control BuildPresetPicker(PlatformAiKeySettingsViewModel settings, bool image)
    {
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberBinding = new Binding(nameof(SharedPlatformAiPreset.Name)),
            PlaceholderText = "选择共享默认模型",
            Classes = { "configurationInput" },
        };
        combo.Bind(ItemsControl.ItemsSourceProperty, new Binding(image ? nameof(settings.ImageChoices) : nameof(settings.TextChoices))
        {
            Source = settings,
        });
        combo.Bind(ComboBox.SelectedItemProperty, new Binding(image ? nameof(settings.SelectedImagePreset) : nameof(settings.SelectedTextPreset))
        {
            Source = settings, Mode = BindingMode.TwoWay,
        });

        var detail = new Button { Content = "详细配置…" };
        var add = new Button { Content = "新建预设…" };
        detail.Click += async (_, _) => await EditPresetAsync(settings, image, create: false);
        add.Click += async (_, _) => await EditPresetAsync(settings, image, create: true);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(detail, 1);
        Grid.SetColumn(add, 2);
        row.Children.Add(combo);
        row.Children.Add(detail);
        row.Children.Add(add);
        return new StackPanel
        {
            Spacing = 4,
            Children = { new TextBlock { Text = image ? "图片模型预设" : "文本模型预设" }, row },
        };
    }

    private async Task EditPresetAsync(PlatformAiKeySettingsViewModel settings, bool image, bool create)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        await EditPresetAsync(owner, settings, image, create, null, false);
    }

    public static async Task<string?> EditFromWorkspaceAsync(Window owner, IPlatformAiDefaultsStore store,
        Func<ClientSettings?> loadTikTok, Func<ClientSettings?> loadKuaishou, bool image, bool create, string? presetId)
    {
        var settings = new PlatformAiKeySettingsViewModel(store, loadTikTok, loadKuaishou);
        settings.Load();
        var edited = await EditPresetAsync(owner, settings, image, create, presetId, true);
        if (edited is not null && settings.PrepareSave() is { } pending)
            settings.Save(pending);
        return edited;
    }

    private static async Task<string?> EditPresetAsync(Window owner, PlatformAiKeySettingsViewModel settings,
        bool image, bool create, string? selectedId, bool immediate)
    {
        var systemId = image ? SharedPlatformAiModels.SystemImageId : SharedPlatformAiModels.SystemTextId;
        var selected = (string.IsNullOrWhiteSpace(selectedId) ? (image ? settings.SelectedImagePreset : settings.SelectedTextPreset)
            : settings.FindPreset(image, selectedId)) ?? settings.FindPreset(image, systemId);
        if (selected is null)
        {
            if (immediate)
                throw new InvalidOperationException("无法读取共享模型预设，请检查系统设置。");
            return null;
        }

        var preset = selected.Model;
        var form = new AiModelPresetForm(preset, image, readOnly: false, create);
        if (!create && preset.Id == systemId)
            form.Name.IsReadOnly = true;
        var originalKey = settings.FindServiceKey(preset.Endpoint);
        var originalOrigin = PlatformAiServiceKey.OriginOf(preset.Endpoint);
        var key = Secret(originalKey);
        var dialog = new AccountAiEditor.DetailWindow(owner, image ? "AI 图片详细配置" : "AI 文本详细配置", create,
            immediate ? "点「确定」保存共享模型预设。返回发布配置后，可保存本方案所选模型。"
                : "同一服务地址共用 API Key。点「确定」保留修改，再点「保存设置」生效。");
        form.AddTo(dialog);
        dialog.Fields.Children.Add(AccountAiEditor.KeyRow("API Key", key));

        dialog.Validate = () =>
        {
            if (form.Validate() is { } error)
                return error;
            if (Read(key).Length > 0 && Read(key) == originalKey &&
                !string.Equals(PlatformAiServiceKey.OriginOf(Read(form.Endpoint)), originalOrigin, StringComparison.OrdinalIgnoreCase))
                return "服务地址已变更，请清除旧 Key 或填写新地址的 Key。";
            return null;
        };
        if (!await dialog.ShowDialog<bool>(owner))
            return null;
        var id = create ? $"platform-ai:{Guid.NewGuid():N}" : preset.Id;
        var edited = form.Build(preset, id);
        var entry = create ? new SharedPlatformAiPreset(edited) : selected with { Model = edited };
        settings.EditPreset(image, entry, create);
        var editedKey = Read(key);
        if (editedKey.Length > 0 ||
            string.Equals(PlatformAiServiceKey.OriginOf(edited.Endpoint), originalOrigin, StringComparison.OrdinalIgnoreCase))
            settings.SetServiceKey(edited.Endpoint, editedKey);
        return id;
    }

    private static TextBox Secret(string value) => new()
    {
        Text = value,
        Watermark = "填写此服务地址的 API Key",
        PasswordChar = '●',
        Classes = { "configurationInput" },
    };

    private static string Read(TextBox input) => input.Text?.Trim() ?? "";
}
