#nullable enable
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using AssetStudio.Avalonia.Services.Preview;
using SkiaSharp;

namespace AssetStudio.Avalonia.Presentation;

internal static class PreviewBitmapConversion
{
    internal static WriteableBitmap CreateWriteableBitmapFromSKBitmap(SKBitmap image)
    {
        using var converted = MediaPreviewCoordinator.ConvertToBgra8888IfNeeded(image, out var source);
        var alpha = source.AlphaType switch
        {
            SKAlphaType.Opaque => AlphaFormat.Opaque,
            SKAlphaType.Premul => AlphaFormat.Premul,
            _ => AlphaFormat.Unpremul
        };
        var wb = new WriteableBitmap(
            new PixelSize(source.Width, source.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            alpha);
        try
        {
            using var fb = wb.Lock();
            MediaPreviewCoordinator.CopyBgraBitmapToFramebuffer(source, fb.Address, fb.RowBytes);
            return wb;
        }
        catch
        {
            wb.Dispose();
            throw;
        }
    }
}
