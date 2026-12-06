using System;
using System.IO;
using SkiaSharp;

namespace GunlukUygulamasi.Services;

internal static class AvatarImageProcessor
{
    private const int MaximumDimension = 8192;
    private const long MaximumPixelCount = 20_000_000;

    public static byte[] NormalizeToPng(byte[] imageBytes, int maximumDimension)
    {
        using var bitmap = SKBitmap.Decode(imageBytes)
            ?? throw new InvalidDataException("Görsel dosyası okunamadı veya biçimi desteklenmiyor.");
        if (bitmap.Width > MaximumDimension ||
            bitmap.Height > MaximumDimension ||
            (long)bitmap.Width * bitmap.Height > MaximumPixelCount)
        {
            throw new InvalidDataException("Görsel çözünürlüğü izin verilen sınırı aşıyor.");
        }

        var scale = Math.Min(
            (double)maximumDimension / bitmap.Width,
            (double)maximumDimension / bitmap.Height);
        var width = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
        var height = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
        using var resized = new SKBitmap(width, height, bitmap.ColorType, bitmap.AlphaType);
        using (var canvas = new SKCanvas(resized))
        {
            canvas.DrawBitmap(bitmap, new SKRect(0, 0, width, height));
            canvas.Flush();
        }

        using var image = SKImage.FromBitmap(resized);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException("Görsel PNG biçimine dönüştürülemedi.");
        return encoded.ToArray();
    }
}
