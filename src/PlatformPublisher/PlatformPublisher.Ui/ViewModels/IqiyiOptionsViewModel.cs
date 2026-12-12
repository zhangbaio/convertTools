using CommunityToolkit.Mvvm.ComponentModel;
using PlatformPublisher.Iqiyi.Publishing;

namespace PlatformPublisher.Desktop.ViewModels;

public sealed partial class IqiyiOptionsViewModel : ObservableObject
{
    [ObservableProperty] private int _dramaTypeIndex;
    [ObservableProperty] private string _copyrightOwner = "";
    [ObservableProperty] private string _declarant = "";
    [ObservableProperty] private string _producer = "";
    [ObservableProperty] private string _years = "";
    [ObservableProperty] private string _territory = "";
    [ObservableProperty] private bool _miniProgram;
    [ObservableProperty] private bool _kuaishouSite;
    [ObservableProperty] private string _portraitPoster = "";
    [ObservableProperty] private string _landscapePoster = "";
    [ObservableProperty] private string _stampImage = "";
    [ObservableProperty] private string _copyrightDocument = "";
    [ObservableProperty] private string _projectImage = "";
    [ObservableProperty] private string _trailer = "";

    public bool IsShortDrama => DramaTypeIndex != 1;
    public IqiyiDramaType DramaType => IsShortDrama ? IqiyiDramaType.ShortDrama : IqiyiDramaType.ComicDrama;

    partial void OnDramaTypeIndexChanged(int value) => OnPropertyChanged(nameof(IsShortDrama));

    public void Load(IqiyiDramaType type, IqiyiRights rights, IqiyiMaterials materials)
    {
        DramaTypeIndex = type == IqiyiDramaType.ComicDrama ? 1 : 0;
        CopyrightOwner = rights.CopyrightOwner;
        Declarant = rights.Declarant;
        Producer = rights.Producer;
        Years = rights.AuthorizationYears?.ToString() ?? "";
        Territory = rights.Territory;
        MiniProgram = rights.MiniProgram;
        KuaishouSite = rights.KuaishouSite;
        PortraitPoster = materials.PortraitPoster;
        LandscapePoster = materials.LandscapePoster;
        StampImage = materials.StampImage;
        CopyrightDocument = materials.CopyrightDocument;
        ProjectImage = materials.ProjectImage;
        Trailer = materials.Trailer;
    }

    public IqiyiRights ReadRights()
    {
        int? years = null;
        if (!string.IsNullOrWhiteSpace(Years))
        {
            if (!int.TryParse(Years, out var parsed) || parsed <= 0)
                throw new InvalidOperationException("授权年限请填写正整数，未确认时可留空。");
            years = parsed;
        }
        return new(CopyrightOwner.Trim(), Declarant.Trim(), Producer.Trim(), years, Territory.Trim(), MiniProgram, KuaishouSite);
    }

    public IqiyiMaterials ReadMaterials() => new(PortraitPoster.Trim(), LandscapePoster.Trim(), StampImage.Trim(),
        CopyrightDocument.Trim(), ProjectImage.Trim(), Trailer.Trim());
}
