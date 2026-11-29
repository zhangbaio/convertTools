using SixLabors.Fonts;

namespace TikTokPublisher.Core.Services;

internal static class MacProofScreenshotFont
{
    // A macOS system family can resolve successfully but fail when SixLabors loads its glyphs.
    internal static readonly Lazy<FontFamily> Family = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "timestamp-certificate", "NotoSansSC-Regular.otf");
        if (!File.Exists(path))
            throw new FileNotFoundException("缺少证明材料截图所需的内置中文字体。", path);
        return new FontCollection().Add(path);
    });
}
