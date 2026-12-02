using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace TikTokPublisher.Ui.Services;

internal static class PublishFormScreenshot
{
    internal static RenderTargetBitmap Capture(Control form, double scale, bool expandMultilineFields = false)
    {
        if (!expandMultilineFields)
            return CaptureForm(form, scale);

        var fields = form.GetVisualDescendants().OfType<TextBox>()
            .Where(box => box.IsEffectivelyVisible && box.AcceptsReturn && !string.IsNullOrEmpty(box.Text))
            .Select(box => (Box: box, box.MaxHeight, box.Height)).ToArray();
        var fieldScrollers = fields.SelectMany(field => field.Box.GetVisualDescendants().OfType<ScrollViewer>()).ToArray();
        var offsets = form.GetVisualAncestors().OfType<ScrollViewer>()
            .Concat(fieldScrollers).Select(scroll => (Scroll: scroll, scroll.Offset)).ToArray();

        try
        {
            foreach (var (box, _, _) in fields)
            {
                box.SetCurrentValue(Layoutable.MaxHeightProperty, double.PositiveInfinity);
                box.SetCurrentValue(Layoutable.HeightProperty, double.NaN);
            }
            form.UpdateLayout();
            foreach (var scroll in fieldScrollers)
                scroll.Offset = default;
            form.UpdateLayout();
            return CaptureForm(form, scale);
        }
        finally
        {
            foreach (var (box, maxHeight, height) in fields)
            {
                box.SetCurrentValue(Layoutable.MaxHeightProperty, maxHeight);
                box.SetCurrentValue(Layoutable.HeightProperty, height);
            }
            form.UpdateLayout();
            foreach (var (scroll, offset) in offsets)
                scroll.Offset = offset;
            form.UpdateLayout();
        }
    }

    private static RenderTargetBitmap CaptureForm(Control form, double scale)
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

        var screenshot = new RenderTargetBitmap(pixels, dpi);
        try
        {
            // Capture the form and its background together so antialiased glyphs are not sampled again.
            screenshot.Render(form);
            if (passwords.Length > 0)
            {
                using var drawing = screenshot.CreateDrawingContext(clear: false);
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
