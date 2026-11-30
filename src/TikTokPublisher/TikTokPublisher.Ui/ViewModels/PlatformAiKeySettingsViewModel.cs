using CommunityToolkit.Mvvm.ComponentModel;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class PlatformAiKeySettingsViewModel(
    IPlatformAiDefaultsStore store, Func<ClientSettings?> loadTikTok, Func<ClientSettings?> loadKuaishou) : ViewModelBase
{
    private SharedPlatformAiModels? _loaded;
    private bool _readable;
    private bool _loading;
    private bool _dirty;
    private bool _pendingLegacySave;
    private PlatformAiServiceKey[] _serviceKeys = [];

    [ObservableProperty] private string _status = "";
    [ObservableProperty] private IReadOnlyList<SharedPlatformAiPreset> _textChoices = [];
    [ObservableProperty] private IReadOnlyList<SharedPlatformAiPreset> _imageChoices = [];
    [ObservableProperty] private SharedPlatformAiPreset? _selectedTextPreset;
    [ObservableProperty] private SharedPlatformAiPreset? _selectedImagePreset;

    internal void Load()
    {
        try
        {
            var shared = store.LoadShared()?.UseSharedKeys().UseDoubaoImages();
            _loaded = shared ?? SharedPlatformAiModels.FromLegacy(
                loadTikTok(), store.LoadLegacy(PlatformAiTarget.TikTok),
                loadKuaishou(), store.LoadLegacy(PlatformAiTarget.Kuaishou), SharedAiPresetStore.List());
            _readable = true;
            Apply(_loaded);
            _pendingLegacySave = shared is null && _loaded.ServiceKeys is { Length: > 0 } &&
                SelectedTextPreset is not null && SelectedImagePreset is not null;
            Status = SelectedTextPreset is null || SelectedImagePreset is null
                ? "两平台的旧默认配置不同。请选择共享默认模型后保存。"
                : "";
        }
        catch (Exception)
        {
            _readable = false;
            _pendingLegacySave = false;
            Status = "读取 AI 配置失败，请重新打开系统设置。";
        }
    }

    partial void OnSelectedTextPresetChanged(SharedPlatformAiPreset? value) => MarkDirty();
    partial void OnSelectedImagePresetChanged(SharedPlatformAiPreset? value) => MarkDirty();

    internal SharedPlatformAiModels? PrepareSave()
    {
        if (!_dirty && !_pendingLegacySave)
            return null;
        if (!_readable || _loaded is null)
            throw new InvalidOperationException("请先重新读取共享 AI 配置。");
        if (SelectedTextPreset is null || SelectedImagePreset is null)
            throw new ArgumentException("请先选择共享默认文本模型和图片模型。");
        if (!SelectedImagePreset.Model.SupportsSharedImage)
            throw new ArgumentException("图片模型仅支持豆包。");

        return _loaded with
        {
            TextPresets = TextChoices.ToArray(),
            ImagePresets = ImageChoices.ToArray(),
            DefaultTextPresetId = SelectedTextPreset.Model.Id,
            DefaultImagePresetId = SelectedImagePreset.Model.Id,
            ServiceKeys = _serviceKeys,
        };
    }

    internal void EditPreset(bool image, SharedPlatformAiPreset preset, bool create = false)
    {
        if (!_readable)
            return;
        var choices = image ? ImageChoices : TextChoices;
        var selected = image ? SelectedImagePreset : SelectedTextPreset;
        var edited = create ? choices.Append(preset).ToArray() :
            choices.Select(item => item.Model.Id == preset.Model.Id ? preset : item).ToArray();
        var selectedId = selected?.Model.Id;
        if (image)
        {
            ImageChoices = edited;
            SelectedImagePreset = edited.FirstOrDefault(item => item.Model.Id == selectedId);
        }
        else
        {
            TextChoices = edited;
            SelectedTextPreset = edited.FirstOrDefault(item => item.Model.Id == selectedId);
        }
        MarkDirty();
    }

    internal SharedPlatformAiPreset? FindPreset(bool image, string? id)
    {
        var choices = image ? ImageChoices : TextChoices;
        return choices.FirstOrDefault(item => item.Model.Id == id);
    }

    internal string FindServiceKey(string endpoint)
    {
        var origin = PlatformAiServiceKey.OriginOf(endpoint);
        return _serviceKeys.FirstOrDefault(key =>
            string.Equals(key.Origin, origin, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
    }

    internal void SetServiceKey(string endpoint, string value)
    {
        if (!_readable || PlatformAiServiceKey.OriginOf(endpoint) is not { } origin ||
            FindServiceKey(endpoint) == value)
            return;
        var other = _serviceKeys.Where(key => !string.Equals(key.Origin, origin, StringComparison.OrdinalIgnoreCase));
        _serviceKeys = value.Length == 0 ? other.ToArray() : other.Append(new PlatformAiServiceKey(origin, value)).ToArray();
        MarkDirty();
    }

    internal void Save(SharedPlatformAiModels settings)
    {
        try
        {
            store.SaveShared(settings);
            _pendingLegacySave = false;
            _loaded = settings;
            Apply(settings);
            Status = "";
        }
        catch (Exception ex)
        {
            Status = "共享 AI 配置保存失败，请重试。";
            throw new InvalidOperationException(Status, ex);
        }
    }

    private void MarkDirty()
    {
        if (!_loading)
            _dirty = true;
    }

    private void Apply(SharedPlatformAiModels settings)
    {
        _loading = true;
        try
        {
            TextChoices = settings.TextPresets;
            ImageChoices = settings.ImagePresets;
            _serviceKeys = settings.ServiceKeys ?? [];
            SelectedTextPreset = FindPreset(false, settings.DefaultTextPresetId);
            SelectedImagePreset = FindPreset(true, settings.DefaultImagePresetId);
            _dirty = false;
        }
        finally
        {
            _loading = false;
        }
    }
}