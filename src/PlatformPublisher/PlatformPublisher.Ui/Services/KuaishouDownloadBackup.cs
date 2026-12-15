using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;

namespace PlatformPublisher.Desktop.Services;

// Only carry the active domestic source. Device registrations and executable paths belong to the destination.
internal sealed record KuaishouDownloadBackup(string Chain, string Quality, string? Url = null,
    string? Account = null, string? Password = null, string? Edition = null)
{
    public static KuaishouDownloadBackup Capture(ClientSettings settings)
    {
        var chain = VisibleDramaSource.Normalize(settings.DramaSourceChain);
        var quality = settings.DramaDownloadDefaultQuality;
        return chain switch
        {
            "hghigh" => new(chain, quality, Account: settings.HghighAccount, Password: settings.HghighPassword, Edition: settings.HghighEdition),
            "playlet" => new(chain, quality, settings.PlayletServerUrl),
            "pikachu" => new(chain, quality, settings.PikachuServerUrl),
            "foreign" => new(chain, quality, settings.ForeignServerUrl),
            "dramabox" => new(chain, quality, settings.DramaBoxApiBaseUrl),
            _ => new(chain, quality)
        };
    }

    public string? MissingDeviceLabel(ClientSettings settings) => Chain switch
    {
        "playlet" when string.IsNullOrWhiteSpace(settings.PlayletDeviceId) => "红果短剧下载器设备号",
        "foreign" when string.IsNullOrWhiteSpace(settings.ForeignDeviceId) => "海外短剧下载器设备号",
        "dramabox" when string.IsNullOrWhiteSpace(settings.DramaBoxDeviceId) => "DramaBox 设备号",
        _ => null
    };

    public void Apply(ClientSettings settings, string deviceId)
    {
        settings.DramaSourceChain = VisibleDramaSource.Normalize(Chain);
        settings.DramaDownloadDefaultQuality = Quality;
        switch (Chain)
        {
            case "hghigh":
                settings.HghighAccount = Account ?? "";
                settings.HghighPassword = Password ?? "";
                settings.HghighEdition = Edition ?? settings.HghighEdition;
                break;
            case "playlet": settings.PlayletServerUrl = Url ?? ""; break;
            case "pikachu": settings.PikachuServerUrl = Url ?? ""; break;
            case "foreign": settings.ForeignServerUrl = Url ?? ""; break;
            case "dramabox": settings.DramaBoxApiBaseUrl = Url ?? ""; break;
        }
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        if (Chain == "playlet") settings.PlayletDeviceId = deviceId.Trim().ToUpperInvariant();
        if (Chain == "foreign") settings.ForeignDeviceId = deviceId.Trim();
        if (Chain == "dramabox") settings.DramaBoxDeviceId = deviceId.Trim();
    }
    public override string ToString() => Chain;
}
