#nullable enable
using System;
using System.IO;
using SkiaSharp;

namespace AssetStudio.Editing;

/// <summary>
/// Loads PNG, JPEG, BMP, WebP, or GIF images into a verified <see cref="Texture2DReplacementSpec"/>
/// ready for <see cref="Texture2DEditor"/>, preserving unpremultiplied RGBA8888 channels.
/// </summary>
public static class Texture2DImageLoader
{
    public static Texture2DReplacementSpec LoadFromImageFile(
        string imagePath,
        bool generateMipmaps = false,
        bool? writeToStreamedResS = null,
        string? resSFileName = null)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            throw new ArgumentException("Image path is required.", nameof(imagePath));
        }

        string fullPath = Path.GetFullPath(imagePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Replacement image not found: '{fullPath}'.", fullPath);
        }

        SkiaGraphicsLifecycle.MarkUsed();
        using var stream = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidDataException($"Unsupported or invalid replacement image: '{fullPath}'.");

        int width = codec.Info.Width;
        int height = codec.Info.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"Replacement image '{fullPath}' has invalid dimensions {width}x{height}.");
        }

        var alphaType = codec.Info.AlphaType == SKAlphaType.Opaque
            ? SKAlphaType.Opaque
            : SKAlphaType.Unpremul;
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, alphaType);
        using var bitmap = new SKBitmap(info);
        var decodeResult = codec.GetPixels(info, bitmap.GetPixels());
        if (decodeResult != SKCodecResult.Success && decodeResult != SKCodecResult.IncompleteInput)
        {
            throw new InvalidDataException($"Failed to decode replacement image '{fullPath}': {decodeResult}.");
        }

        int rowBytes = checked(width * 4);
        byte[] pixels = new byte[checked(rowBytes * height)];
        var srcSpan = bitmap.GetPixelSpan();
        int srcStride = bitmap.RowBytes;
        for (int y = 0; y < height; y++)
        {
            srcSpan.Slice(y * srcStride, rowBytes).CopyTo(pixels.AsSpan(y * rowBytes, rowBytes));
        }

        return Texture2DReplacementSpec.FromRgba32(
            width,
            height,
            pixels,
            generateMipmaps: generateMipmaps,
            flipVerticalForUnity: true,
            writeToStreamedResS: writeToStreamedResS,
            resSFileName: resSFileName);
    }
}
