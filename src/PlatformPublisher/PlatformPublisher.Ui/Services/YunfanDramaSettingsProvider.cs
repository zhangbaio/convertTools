using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

/// <summary>
/// 从所运行客户端的系统设置读取本土剧链路。
/// 嵌入 TikTok 助手时固定读助手系统设置里的本土剧链路，不跟随当前 TikTok 账号的海外链路。
/// </summary>
public sealed class YunfanDramaSettingsProvider : IDramaSettingsProvider
{
    private readonly IClientSettingsRepository _settings;
    private readonly bool _pinDomesticChain;

    public YunfanDramaSettingsProvider(YunfanClientSettingsRepository settings)
        : this(settings, pinDomesticChain: false)
    {
    }

    public YunfanDramaSettingsProvider(IClientSettingsRepository settings, bool pinDomesticChain)
    {
        _settings = settings;
        _pinDomesticChain = pinDomesticChain;
    }

    public ClientSettings LoadClientSettings()
    {
        var loaded = _settings.Load();
        if (!_pinDomesticChain)
            return loaded;
        var chain = VisibleDramaSource.Normalize(loaded.DramaSourceChain);
        if (string.Equals(chain, loaded.DramaSourceChain, StringComparison.Ordinal))
            return loaded;
        var clone = loaded.Clone();
        clone.DramaSourceChain = chain;
        return clone;
    }

    public DramaSourceSettings Get() =>
        DramaSourceSettingsMapping.FromClientSettings(LoadClientSettings());

    public void SavePikachuDeviceId(string deviceId) => _settings.PatchPikachuRuntimeFields(null, deviceId);

    public void SaveHongguoAppPlaybackIdentity(string deviceId, string installId) =>
        _settings.PatchHongguoAppPlaybackIdentity(deviceId, installId);
}
