#nullable enable
using System;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services
{
    internal static class ImageThumbnailHelper
    {
        public static (byte[]? ThumbnailPng, int Width, int Height)? DecodeLocalImageThumbnail(string filePath, int maxDimension)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            using var sourceBitmap = SKBitmap.Decode(filePath);
            if (sourceBitmap == null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
            {
                return null;
            }

            int width = sourceBitmap.Width;
            int height = sourceBitmap.Height;
            byte[]? pngBytes = EncodeDownscaledPng(sourceBitmap, maxDimension);
            return (pngBytes, width, height);
        }

        public static byte[]? EncodeDownscaledPng(SKBitmap sourceBitmap, int maxDimension)
        {
            if (sourceBitmap == null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
            {
                return null;
            }

            int targetW = sourceBitmap.Width;
            int targetH = sourceBitmap.Height;
            SKBitmap? resized = null;
            try
            {
                if (targetW > maxDimension || targetH > maxDimension)
                {
                    double scale = Math.Min((double)maxDimension / targetW, (double)maxDimension / targetH);
                    targetW = Math.Max(1, (int)Math.Round(targetW * scale));
                    targetH = Math.Max(1, (int)Math.Round(targetH * scale));
                    var info = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    resized = sourceBitmap.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                }

                var toEncode = resized ?? sourceBitmap;
                using var image = SKImage.FromBitmap(toEncode);
                using var data = image?.Encode(SKEncodedImageFormat.Png, 85);
                return data?.ToArray();
            }
            finally
            {
                resized?.Dispose();
            }
        }
    }
}
