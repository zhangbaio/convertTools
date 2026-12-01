using SkiaSharp;

namespace LicenseTranslate.Core;

internal static class BusinessLicenseImage
{
    public const int MaxBytes = 10 * 1024 * 1024;

    public static SKBitmap Decode(byte[] bytes, out SKEncodedImageFormat format, out SKEncodedOrigin origin)
    {
        using var encoded = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(encoded) ?? throw new InvalidOperationException("无法读取执照图片。");
        if ((long)codec.Info.Width * codec.Info.Height > 24_000_000)
            throw new InvalidOperationException("执照图片超过 2400 万像素。");
        format = codec.EncodedFormat;
        origin = codec.EncodedOrigin;
        if (format is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Bmp or SKEncodedImageFormat.Webp))
            throw new InvalidOperationException("请选择 JPG、PNG、BMP 或 WebP 执照图片。");
        return SKBitmap.Decode(codec) ?? throw new InvalidOperationException("无法解码执照图片。");
    }

    public static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        var (w, h) = (source.Width, source.Height);
        var sideways = (int)origin >= 5;
        var output = new SKBitmap(sideways ? h : w, sideways ? w : h);
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.White);
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => Matrix(-1, 0, w, 0, 1, 0),
            SKEncodedOrigin.BottomRight => Matrix(-1, 0, w, 0, -1, h),
            SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, h),
            SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
            SKEncodedOrigin.RightTop => Matrix(0, -1, h, 1, 0, 0),
            SKEncodedOrigin.RightBottom => Matrix(0, -1, h, -1, 0, w),
            SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, w),
            _ => SKMatrix.Identity,
        };
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(source, 0, 0);
        return output;
    }

    public static SKBitmap Crop(SKBitmap source, SKRect region, int rotation)
    {
        var sideways = rotation is 90 or 270;
        var output = new SKBitmap((int)(sideways ? region.Height : region.Width), (int)(sideways ? region.Width : region.Height));
        using var canvas = new SKCanvas(output);
        canvas.Clear(SKColors.White);
        canvas.Translate(output.Width / 2f, output.Height / 2f);
        canvas.RotateDegrees(rotation);
        canvas.DrawBitmap(source, region, SKRect.Create(-region.Width / 2, -region.Height / 2, region.Width, region.Height));
        return output;
    }

    public static byte[] Encode(SKBitmap image, SKEncodedImageFormat format)
    {
        using var data = image.Encode(format, 95) ?? throw new InvalidOperationException("无法生成识别图片。");
        return data.ToArray();
    }

    public static byte[]? ContrastPreview(SKBitmap crop)
    {
        if (crop.Width * crop.Height > 500_000) return null;
        using var contrast = new SKBitmap(crop.Width, crop.Height);
        for (var y = 0; y < crop.Height; y++)
        for (var x = 0; x < crop.Width; x++)
        {
            var pixel = crop.GetPixel(x, y);
            var gray = (299 * pixel.Red + 587 * pixel.Green + 114 * pixel.Blue) / 1000;
            var level = (byte)Math.Clamp((gray - 48) * 255 / (185 - 48), 0, 255);
            contrast.SetPixel(x, y, new SKColor(level, level, level));
        }
        var encoded = Encode(contrast, SKEncodedImageFormat.Png);
        return encoded.Length <= 1024 * 1024 ? encoded : null;
    }

    private static SKMatrix Matrix(float a, float b, float c, float d, float e, float f) =>
        new() { ScaleX = a, SkewX = b, TransX = c, SkewY = d, ScaleY = e, TransY = f, Persp2 = 1 };
}
