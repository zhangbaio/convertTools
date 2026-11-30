using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PublisherShared.Scheduling;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Ui.ViewModels;

public sealed partial class ProjectConcurrencySettingsViewModel(
    IClientSettingsRepository? tikTokRepository,
    IClientSettingsRepository? kuaishouRepository) : ViewModelBase
{
    private VideoProcessingConcurrencySettings _savedVideoSettings = new();
    private bool _savedMacHybrid;
    private bool _savedMacMetal;
    public bool ShowsMacMetal => ShowsTikTok && MacMetalTransitions.Supported;
    [ObservableProperty] private bool _macMetalEnabled;
    public bool ShowsMacHybrid => ShowsTikTok && MacHybridTranscoding.Supported;
    [ObservableProperty] private bool _macHybridEnabled;

    public bool ShowsTikTok => tikTokRepository is not null;
    public bool ShowsKuaishou => kuaishouRepository is not null;
    public int Maximum => QueueProjectSlotCoordinator.MaxCapacity;
    public int VideoManualMaximum => VideoProcessingConcurrency.ManualMaximum;

    public event Action<ClientSettings>? TikTokLimitSaved;

    [ObservableProperty] private decimal? _kuaishouProjectConcurrency;
    [ObservableProperty] private decimal? _tikTokProjectConcurrency;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VideoProcessingStatus))]
    private bool _videoAutomatic = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VideoProcessingStatus))]
    private decimal? _videoManualLimit = 2;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VideoProcessingStatus))]
    private int? _videoRecommendedLimit;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VideoProcessingStatus))]
    private int _activeVideoLanes;
    [ObservableProperty] private string _saveMessage = "";

    public string VideoProcessingStatus
    {
        get
        {
            var recommendation = VideoRecommendedLimit is int limit
                ? $"硬件推荐 {limit} 路"
                : "正在检测硬件";
            var active = _savedVideoSettings.Automatic
                ? VideoRecommendedLimit is int automaticLimit ? $"当前生效 {automaticLimit} 路（自动）" : "自动模式"
                : $"当前生效 {_savedVideoSettings.ManualLimit} 路（手动）";
            var pending = VideoAutomatic != _savedVideoSettings.Automatic ||
                          (!VideoAutomatic && VideoManualLimit != _savedVideoSettings.ManualLimit);
            return $"{active} · 转码占用 {ActiveVideoLanes} 路 · {recommendation}" +
                   (pending ? " · 上限修改未保存" : "");
        }
    }

    public void Load()
    {
        var errors = new List<string>();
        KuaishouProjectConcurrency = Read(kuaishouRepository, "快手",
            settings => settings.KuaishouGlobalProjectConcurrency ?? settings.TiktokGlobalProjectConcurrency);
        TikTokProjectConcurrency = Read(tikTokRepository, "TikTok", settings => settings.TiktokGlobalProjectConcurrency);
        _savedVideoSettings = VideoProcessingConcurrency.LoadSettings();
        VideoAutomatic = _savedVideoSettings.Automatic;
        VideoManualLimit = _savedVideoSettings.ManualLimit;
        MacHybridEnabled = _savedMacHybrid = ShowsMacHybrid && MacHybridTranscoding.Enabled;
        MacMetalEnabled = _savedMacMetal = ShowsMacMetal && MacMetalTransitions.Enabled;
        RefreshVideoProcessingUsage();
        OnPropertyChanged(nameof(VideoProcessingStatus));
        SaveMessage = string.Join("。", errors);

        decimal? Read(IClientSettingsRepository? repository, string platform, Func<ClientSettings, int> select)
        {
            if (repository is null)
                return null;
            try
            {
                return QueueProjectSlotCoordinator.NormalizeCapacity(select(repository.Load()));
            }
            catch (Exception ex)
            {
                errors.Add($"{platform} 项目并发读取失败：{ex.Message}");
                return null;
            }
        }
    }

    public async Task RefreshVideoProcessingLimitAsync() =>
        VideoRecommendedLimit ??= await VideoProcessingConcurrency.GetLimitAsync();

    public void RefreshVideoProcessingUsage() => ActiveVideoLanes = VideoProcessingConcurrency.ActiveLanes;

    partial void OnVideoAutomaticChanged(bool value) => SaveMessage = "";

    partial void OnVideoManualLimitChanged(decimal? value) => SaveMessage = "";

    [RelayCommand]
    private Task SaveAsync() => SaveCoreAsync();

    internal Task<(bool Succeeded, ClientSettings? Settings)> SaveWithSystemSettingsAsync(
        IClientSettingsRepository systemRepository,
        Func<Action<ClientSettings>, ClientSettings> saveSystemSettings) =>
        SaveCoreAsync(systemRepository, saveSystemSettings);

    private async Task<(bool Succeeded, ClientSettings? Settings)> SaveCoreAsync(
        IClientSettingsRepository? systemRepository = null,
        Func<Action<ClientSettings>, ClientSettings>? saveSystemSettings = null)
    {
        if ((ShowsKuaishou && !IsValid(KuaishouProjectConcurrency)) ||
            (ShowsTikTok && !IsValid(TikTokProjectConcurrency)))
        {
            SaveMessage = $"并发管理：项目并发数量必须是 1 到 {Maximum} 之间的整数。";
            return (false, null);
        }

        var validManualLimit = IsValid(VideoManualLimit, VideoManualMaximum);
        if (!VideoAutomatic && !validManualLimit)
        {
            SaveMessage = $"并发管理：共享视频处理上限必须是 1 到 {VideoManualMaximum} 之间的整数。";
            return (false, null);
        }
        var videoSettings = new VideoProcessingConcurrencySettings(VideoAutomatic,
            validManualLimit ? (int)VideoManualLimit.GetValueOrDefault() : _savedVideoSettings.ManualLimit);
        var kuaishouLimit = (int)(KuaishouProjectConcurrency ?? 0);
        var tikTokLimit = (int)(TikTokProjectConcurrency ?? 0);

        void ApplyKuaishouLimit(ClientSettings settings) => settings.KuaishouGlobalProjectConcurrency = kuaishouLimit;
        void ApplyTikTokLimit(ClientSettings settings) => settings.TiktokGlobalProjectConcurrency = tikTokLimit;

        var savesKuaishouWithSystem = systemRepository is not null && ReferenceEquals(kuaishouRepository, systemRepository);
        var savesTikTokWithSystem = systemRepository is not null && ReferenceEquals(tikTokRepository, systemRepository);
        ClientSettings? savedSystemSettings = null;
        if (saveSystemSettings is not null)
        {
            try
            {
                savedSystemSettings = saveSystemSettings(settings =>
                {
                    if (savesKuaishouWithSystem)
                        ApplyKuaishouLimit(settings);
                    if (savesTikTokWithSystem)
                        ApplyTikTokLimit(settings);
                });
            }
            catch (Exception ex)
            {
                SaveMessage = $"通用设置保存失败：{ex.Message}";
                return (false, null);
            }

            if (savesTikTokWithSystem)
                TikTokLimitSaved?.Invoke(savedSystemSettings);
        }

        var results = new List<string>();
        var succeeded = true;
        if (videoSettings != _savedVideoSettings)
        {
            try
            {
                await VideoProcessingConcurrency.SaveSettingsAsync(videoSettings);
                _savedVideoSettings = videoSettings;
                VideoManualLimit = videoSettings.ManualLimit;
                if (videoSettings.Automatic)
                    await RefreshVideoProcessingLimitAsync();
                RefreshVideoProcessingUsage();
                OnPropertyChanged(nameof(VideoProcessingStatus));
                var appliedLimit = videoSettings.Automatic ? VideoRecommendedLimit : videoSettings.ManualLimit;
                results.Add($"共享视频处理上限已保存为 {appliedLimit} 路");
            }
            catch (Exception ex)
            {
                succeeded = false;
                results.Add($"共享视频处理上限保存失败：{ex.Message}");
            }
        }
        if (ShowsMacHybrid && MacHybridEnabled != _savedMacHybrid)
        {
            try
            {
                MacHybridTranscoding.SetEnabled(MacHybridEnabled);
                _savedMacHybrid = MacHybridEnabled;
                results.Add(MacHybridEnabled ? "本机 Mac 混合加速已开启" : "本机 Mac 混合加速已关闭");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                succeeded = false;
                results.Add($"本机 Mac 混合加速保存失败：{ex.Message}");
            }
        }
        if (ShowsMacMetal && MacMetalEnabled != _savedMacMetal)
        {
            try
            {
                MacMetalTransitions.SetEnabled(MacMetalEnabled);
                _savedMacMetal = MacMetalEnabled;
                results.Add(MacMetalEnabled ? "本机 Metal 4 转场已开启" : "本机 Metal 4 转场已关闭");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                succeeded = false;
                results.Add($"Metal 4 转场设置未保存：{ex.Message}");
            }
        }
        if (kuaishouRepository is not null && !savesKuaishouWithSystem)
            Update("快手项目并发", kuaishouRepository, ApplyKuaishouLimit);
        if (tikTokRepository is not null && !savesTikTokWithSystem)
            Update("TikTok 项目并发", tikTokRepository, ApplyTikTokLimit, TikTokLimitSaved);

        SaveMessage = results.Count == 0 ? "" : string.Join("。", results) + "。";
        return (succeeded, savedSystemSettings);

        void Update(
            string platform,
            IClientSettingsRepository repository,
            Action<ClientSettings> edit,
            Action<ClientSettings>? saved = null)
        {
            ClientSettings? updated = null;
            try
            {
                repository.Update(settings =>
                {
                    edit(settings);
                    updated = settings;
                });
            }
            catch (Exception ex)
            {
                succeeded = false;
                results.Add($"{platform}保存失败：{ex.Message}");
                return;
            }
            results.Add($"{platform}已保存");
            if (updated is not null)
                saved?.Invoke(updated);
        }
    }

    private bool IsValid(decimal? value) => IsValid(value, Maximum);

    private static bool IsValid(decimal? value, int maximum) =>
        value is >= 1 && value <= maximum && decimal.Truncate(value.Value) == value.Value;
}
