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
            if (sourceBitmap == null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0 || maxDimension <= 0)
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
                    bool hasAlpha = Texture2DExtensions.HasNonOpaqueAlpha(sourceBitmap);
                    resized = Texture2DExtensions.ResizeBitmapHighQuality(sourceBitmap, targetW, targetH, hasAlpha);
                    if (resized == null)
                    {
                        return null;
                    }
                }

                var toEncode = resized ?? sourceBitmap;
                return ImageExtensions.EncodeFastPng(toEncode);
            }
            finally
            {
                resized?.Dispose();
            }
        }
    }
}
