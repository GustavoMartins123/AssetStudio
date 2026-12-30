#nullable enable
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using AssetStudio.Avalonia.Services.Preview;
using SkiaSharp;

namespace AssetStudio.Avalonia.Presentation;

internal static class PreviewBitmapConversion
{
    internal static unsafe Bitmap FromShaderFrame(Services.ShaderPreviewFrame frame)
    {
        int stride = checked(frame.Width * 4);
        if (frame.Width <= 0 || frame.Height <= 0 || frame.RgbaPixels.Length != checked(stride * frame.Height))
            throw new System.ArgumentException("Invalid RGBA8 frame.", nameof(frame));
        fixed (byte* data = frame.RgbaPixels)
            return new Bitmap(PixelFormat.Rgba8888, AlphaFormat.Unpremul, (nint)data,
                new PixelSize(frame.Width, frame.Height), new Vector(96, 96), stride);
    }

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
