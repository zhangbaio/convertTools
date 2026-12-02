using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace TikTokPublisher.Ui.Services;

internal static class PublishFormScreenshot
{
    internal static RenderTargetBitmap Capture(Control form, double scale)
    {
        var size = form.Bounds.Size;
        if (!form.IsEffectivelyVisible || size.Width <= 0 || size.Height <= 0)
            throw new InvalidOperationException("发布配置尚未显示，请打开页面后重试。");

        var pixels = new PixelSize(
            checked((int)Math.Ceiling(size.Width * scale)),
            checked((int)Math.Ceiling(size.Height * scale)));
        var dpi = new Vector(96 * scale, 96 * scale);
        var passwords = form.GetVisualDescendants().OfType<TextBox>()
            .Where(box => box.IsEffectivelyVisible && box.PasswordChar != '\0' && !string.IsNullOrEmpty(box.Text))
            .Select(box =>
            {
                var transform = box.TransformToVisual(form)
                    ?? throw new InvalidOperationException("无法定位密码字段，请重新打开发布配置后再复制。");
                return new Rect(box.Bounds.Size).TransformToAABB(transform).Inflate(2).Intersect(new Rect(size));
            }).ToArray();

        using var formImage = new RenderTargetBitmap(pixels, dpi);
        formImage.Render(form);
        var screenshot = new RenderTargetBitmap(pixels, dpi);
        try
        {
            using var drawing = screenshot.CreateDrawingContext();
            // Render the whole ScrollViewer content with an opaque background for clipboard consumers.
            drawing.FillRectangle(Brushes.White, new Rect(screenshot.Size));
            drawing.DrawImage(formImage, new Rect(0, 0, pixels.Width, pixels.Height), new Rect(formImage.Size));
            if (passwords.Length > 0)
            {
                var maskBrush = new SolidColorBrush(Color.Parse("#E2E8F0"));
                var label = new FormattedText("已遮盖", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    Typeface.Default, 12, Brushes.DarkSlateGray);
                foreach (var bounds in passwords)
                {
                    drawing.FillRectangle(maskBrush, bounds);
                    using var clip = drawing.PushClip(bounds);
                    drawing.DrawText(label, new Point(bounds.X + 8, bounds.Center.Y - label.Height / 2));
                }
            }
            return screenshot;
        }
        catch
        {
            screenshot.Dispose();
            throw;
        }
    }
}
