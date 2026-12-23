using SkiaSharp;
using System;
using System.Buffers;
using System.IO;
using System.Threading;

namespace AssetStudio
{
    public readonly record struct TextureThumbnailColorOptions(
        bool UnpackNormalMap = false,
        bool ForceNormalMapUnpack = false,
        bool ApplyHdrToneMapping = true,
        bool ConvertLinearToSrgb = false,
        bool ExpandSingleChannelGrayscale = false,
        byte ChannelMask = 0x0F)
    {
        private readonly bool _isConfigured = true;
        internal bool IsConfigured => _isConfigured;

        public TextureThumbnailColorOptions()
            : this(false, false, true, false, false, 0x0F)
        {
        }

        public static TextureThumbnailColorOptions Default => new();
    }

    public readonly record struct TextureThumbnailDecodeInfo(
        int SourceWidth,
        int SourceHeight,
        int DecodedWidth,
        int DecodedHeight,
        int SelectedMipLevel,
        int TotalMipCount,
        bool UsedMipFastPath,
        bool HasAlpha,
        int ColorSpace);

    public static class Texture2DExtensions
    {
        private static readonly byte[] s_linearToSrgbLut = BuildLinearToSrgbLut();
        private static readonly SKSamplingOptions s_thumbnailResizeSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

        public static SKBitmap? ConvertToImage(this Texture2D m_Texture2D, bool flip)
        {
            return ConvertToImage(m_Texture2D, flip, unpackNormalMap: true, forceNormalMapUnpack: false);
        }

        public static SKBitmap? ConvertToImage(this Texture2D m_Texture2D, bool flip, bool unpackNormalMap, bool forceNormalMapUnpack = false)
        {
            if (m_Texture2D.m_Width <= 0 || m_Texture2D.m_Height <= 0)
            {
                Logger.Warning($"Invalid texture size for {m_Texture2D.m_Name}: {m_Texture2D.m_Width}x{m_Texture2D.m_Height}");
                return null;
            }

            long outputSize = (long)m_Texture2D.m_Width * m_Texture2D.m_Height * 4L;
            if (outputSize <= 0 || outputSize > int.MaxValue)
            {
                Logger.Warning($"Texture too large for preview {m_Texture2D.m_Name}: {m_Texture2D.m_Width}x{m_Texture2D.m_Height}");
                return null;
            }

            var converter = new Texture2DConverter(m_Texture2D);
            if (!converter.CanDecode())
            {
                return m_Texture2D.ConvertEncodedImage(flip);
            }

            if (converter.SupportsDirectSpanDecode)
            {
                SKBitmap? bitmap = null;
                try
                {
                    var info = new SKImageInfo(m_Texture2D.m_Width, m_Texture2D.m_Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    bitmap = new SKBitmap(info);
                    var dstSpan = bitmap.GetWritablePixelSpan();
                    int expectedRowBytes = checked(m_Texture2D.m_Width * 4);
                    if (bitmap.RowBytes == expectedRowBytes && dstSpan.Length >= (int)outputSize)
                    {
                        var pixelSpan = dstSpan.Slice(0, (int)outputSize);
                        if (converter.DecodeTexture2D(pixelSpan))
                        {
                            if (unpackNormalMap)
                            {
                                Texture2DConverter.UnpackNormalMapBgra32(pixelSpan, m_Texture2D.m_TextureFormat, forceNormalMapUnpack);
                            }
                            if (flip)
                            {
                                bitmap.FlipVerticalInPlace();
                            }
                            GC.KeepAlive(bitmap);
                            var result = bitmap;
                            bitmap = null;
                            return result;
                        }

                        bitmap.Dispose();
                        bitmap = null;
                        return m_Texture2D.ConvertEncodedImage(flip);
                    }
                }
                catch (OutOfMemoryException)
                {
                    bitmap?.Dispose();
                    Logger.Warning($"Out of memory allocating image buffer for {m_Texture2D.m_Name} ({m_Texture2D.m_Width}x{m_Texture2D.m_Height})");
                    return null;
                }
                finally
                {
                    bitmap?.Dispose();
                }
            }

            byte[]? pixels = null;
            try
            {
                pixels = BigArrayPool<byte>.Shared.Rent((int)outputSize);
                var pixelSpan = pixels.AsSpan(0, (int)outputSize);
                if (converter.DecodeTexture2D(pixelSpan))
                {
                    if (unpackNormalMap)
                    {
                        Texture2DConverter.UnpackNormalMapBgra32(pixelSpan, m_Texture2D.m_TextureFormat, forceNormalMapUnpack);
                    }

                    return ImageExtensions.CreateBgraUnpremulBitmap(pixelSpan, m_Texture2D.m_Width, m_Texture2D.m_Height, flipVertical: flip);
                }
            }
            catch (OutOfMemoryException)
            {
                Logger.Warning($"Out of memory allocating image buffer for {m_Texture2D.m_Name} ({m_Texture2D.m_Width}x{m_Texture2D.m_Height})");
                return null;
            }
            finally
            {
                if (pixels != null)
                {
                    BigArrayPool<byte>.Shared.Return(pixels);
                }
            }

            return m_Texture2D.ConvertEncodedImage(flip);
        }

        public static SKBitmap? ConvertToThumbnailImage(
            this Texture2D texture,
            int maxSide,
            bool flip = true,
            TextureThumbnailColorOptions colorOptions = default,
            CancellationToken cancellationToken = default)
        {
            return ConvertToThumbnailImage(texture, maxSide, flip, colorOptions, out _, cancellationToken);
        }

        public static SKBitmap? ConvertToThumbnailImage(
            this Texture2D texture,
            int maxSide,
            bool flip,
            TextureThumbnailColorOptions colorOptions,
            out TextureThumbnailDecodeInfo decodeInfo,
            CancellationToken cancellationToken = default)
        {
            decodeInfo = default;
            if (texture == null || texture.m_Width <= 0 || texture.m_Height <= 0)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            int clampedMaxSide = Math.Max(1, maxSide);
            var effectiveOptions = NormalizeColorOptions(colorOptions);
            int totalMipCount = ComputeEffectiveMipCount(texture);
            int selectedMip = SelectOptimalMipLevel(texture, clampedMaxSide, out totalMipCount, out bool canUseFastPath);
            bool usedMipFastPath = false;

            SKBitmap? bitmap = null;
            if (canUseFastPath && selectedMip > 0)
            {
                bitmap = DecodeMipBitmapForThumbnail(texture, selectedMip, effectiveOptions, cancellationToken, out _);
                if (bitmap != null)
                {
                    usedMipFastPath = true;
                }
                else
                {
                    selectedMip = 0;
                }
            }

            if (bitmap == null)
            {
                selectedMip = 0;
                bitmap = DecodeMipBitmapForThumbnail(texture, mipLevel: 0, effectiveOptions, cancellationToken, out _);
                if (bitmap == null)
                {
                    bitmap = texture.ConvertEncodedImage(flip: false);
                    if (bitmap != null)
                    {
                        bool normalUnpacked = ApplyNormalMapUnpackToBitmap(bitmap, texture.m_TextureFormat, effectiveOptions);
                        ApplyColorOptionsToDecodedBitmap(bitmap, texture.m_TextureFormat, effectiveOptions, alreadyHdrToneMapped: false, normalUnpacked: normalUnpacked);
                    }
                }
            }

            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                bitmap?.Dispose();
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                bool hasAlpha = HasNonOpaqueAlpha(bitmap);
                if (flip)
                {
                    bitmap.FlipVerticalInPlace();
                }

                int targetW = bitmap.Width;
                int targetH = bitmap.Height;
                if (Math.Max(targetW, targetH) > clampedMaxSide)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double scale = Math.Min((double)clampedMaxSide / targetW, (double)clampedMaxSide / targetH);
                    targetW = Math.Max(1, (int)Math.Round(targetW * scale));
                    targetH = Math.Max(1, (int)Math.Round(targetH * scale));
                    var resized = ResizeBitmapHighQuality(bitmap, targetW, targetH, hasAlpha);
                    if (resized != null)
                    {
                        bitmap.Dispose();
                        bitmap = resized;
                    }
                }

                decodeInfo = new TextureThumbnailDecodeInfo(
                    SourceWidth: texture.m_Width,
                    SourceHeight: texture.m_Height,
                    DecodedWidth: bitmap.Width,
                    DecodedHeight: bitmap.Height,
                    SelectedMipLevel: selectedMip,
                    TotalMipCount: totalMipCount,
                    UsedMipFastPath: usedMipFastPath,
                    HasAlpha: hasAlpha,
                    ColorSpace: texture.m_ColorSpace);

                var result = bitmap;
                bitmap = null;
                return result;
            }
            finally
            {
                bitmap?.Dispose();
            }
        }

        internal static TextureThumbnailColorOptions NormalizeColorOptions(TextureThumbnailColorOptions options)
        {
            return options.IsConfigured ? options : TextureThumbnailColorOptions.Default;
        }

        internal static int ComputeEffectiveMipCount(Texture2D texture)
        {
            if (texture == null || texture.m_Width <= 0 || texture.m_Height <= 0)
            {
                return 0;
            }

            int maxDim = Math.Max(texture.m_Width, texture.m_Height);
            int maxPossibleMips = 1;
            while (maxDim > 1)
            {
                maxDim >>= 1;
                maxPossibleMips++;
            }

            if (texture.m_MipCount > 0)
            {
                return Math.Min(texture.m_MipCount, maxPossibleMips);
            }

            return texture.m_MipMap ? maxPossibleMips : 1;
        }

        internal static bool CanUseDeterministicMipFastPath(Texture2D texture, out int effectiveMipCount)
        {
            effectiveMipCount = 0;
            if (texture == null || texture.m_Width <= 0 || texture.m_Height <= 0)
            {
                return false;
            }

            if (texture.image_data == null || texture.image_data.LongSize <= 0 || texture.image_data.LongSize > int.MaxValue)
            {
                return false;
            }

            if (TextureMipmapService.IsCrunchedFormat(texture.m_TextureFormat)
                || ResourceReader.EnableXorInversionHeuristic
                || !Texture2DConverter.IsSupportedFormat(texture.m_TextureFormat))
            {
                return false;
            }

            if (texture.platform == BuildTarget.Switch)
            {
                if (!SwitchTextureDeswizzler.TryGetFormatInfo(texture.m_TextureFormat, out var formatInfo))
                {
                    return false;
                }

                int baseHeightInBlocks = Math.Max(1, (texture.m_Height + formatInfo.BlockHeight - 1) / formatInfo.BlockHeight);
                if (!SwitchTextureDeswizzler.TryParseBaseGobsPerBlock(
                    texture.m_PlatformBlob,
                    texture.version,
                    baseHeightInBlocks,
                    allowDefaultLayoutWhenBlobMissing: false,
                    out _,
                    out _))
                {
                    return false;
                }
            }

            effectiveMipCount = ComputeEffectiveMipCount(texture);
            return effectiveMipCount > 1;
        }

        internal static int SelectOptimalMipLevel(
            Texture2D texture,
            int requiredMaxDimension,
            out int effectiveMipCount,
            out bool canUseFastPath)
        {
            canUseFastPath = CanUseDeterministicMipFastPath(texture, out effectiveMipCount);
            if (!canUseFastPath)
            {
                return 0;
            }

            int targetMax = Math.Max(1, requiredMaxDimension);
            int bestLevel = 0;
            for (int level = 1; level < effectiveMipCount; level++)
            {
                int mipW = Math.Max(1, texture.m_Width >> level);
                int mipH = Math.Max(1, texture.m_Height >> level);
                if (Math.Max(mipW, mipH) < targetMax)
                {
                    break;
                }

                var mipConverter = Texture2DConverter.CreateForMipLevel(texture, level);
                if (!mipConverter.CanDecode())
                {
                    break;
                }

                bestLevel = level;
            }

            return bestLevel;
        }

        internal static SKBitmap? DecodeMipBitmapForThumbnail(
            Texture2D texture,
            int mipLevel,
            TextureThumbnailColorOptions options,
            CancellationToken cancellationToken,
            out bool normalUnpacked)
        {
            normalUnpacked = false;
            cancellationToken.ThrowIfCancellationRequested();

            int mipW = mipLevel > 0 ? SwitchTextureDeswizzler.ComputeMipDimension(texture.m_Width, mipLevel) : texture.m_Width;
            int mipH = mipLevel > 0 ? SwitchTextureDeswizzler.ComputeMipDimension(texture.m_Height, mipLevel) : texture.m_Height;
            if (mipW <= 0 || mipH <= 0)
            {
                return null;
            }

            long outputSize = (long)mipW * mipH * 4L;
            if (outputSize <= 0 || outputSize > int.MaxValue)
            {
                return null;
            }

            var effectiveOptions = NormalizeColorOptions(options);

            // Handle BC6H HDR preview through float decoding when available on linear layouts.
            if (effectiveOptions.ApplyHdrToneMapping
                && texture.m_TextureFormat == TextureFormat.BC6H
                && texture.platform != BuildTarget.Switch)
            {
                var bc6hBitmap = TryDecodeBc6hToneMapped(texture, mipLevel, mipW, mipH, cancellationToken);
                if (bc6hBitmap != null)
                {
                    ApplyColorOptionsToDecodedBitmap(bc6hBitmap, texture.m_TextureFormat, effectiveOptions, alreadyHdrToneMapped: true, normalUnpacked: false);
                    return bc6hBitmap;
                }
            }

            var converter = mipLevel > 0
                ? Texture2DConverter.CreateForMipLevel(texture, mipLevel)
                : new Texture2DConverter(texture);
            if (!converter.CanDecode())
            {
                return null;
            }

            bool applyHdr = effectiveOptions.ApplyHdrToneMapping && Texture2DConverter.IsHdrFloatFormat(texture.m_TextureFormat);
            SKBitmap? bitmap = null;
            byte[]? rented = null;
            try
            {
                var info = new SKImageInfo(mipW, mipH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                bitmap = new SKBitmap(info);
                var dstSpan = bitmap.GetWritablePixelSpan();
                int expectedRowBytes = checked(mipW * 4);
                Span<byte> pixelSpan;
                bool decodedDirect;
                if (bitmap.RowBytes == expectedRowBytes && dstSpan.Length >= (int)outputSize)
                {
                    pixelSpan = dstSpan.Slice(0, (int)outputSize);
                    decodedDirect = true;
                }
                else
                {
                    rented = BigArrayPool<byte>.Shared.Rent((int)outputSize);
                    pixelSpan = rented.AsSpan(0, (int)outputSize);
                    decodedDirect = false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!converter.DecodeTexture2D(pixelSpan, applyHdr))
                {
                    bitmap.Dispose();
                    bitmap = null;
                    return null;
                }

                cancellationToken.ThrowIfCancellationRequested();

                bool shouldUnpackNormal = effectiveOptions.UnpackNormalMap || effectiveOptions.ForceNormalMapUnpack;
                if (shouldUnpackNormal)
                {
                    bool forceUnpack = effectiveOptions.ForceNormalMapUnpack
                        || (effectiveOptions.UnpackNormalMap && texture.m_TextureFormat == TextureFormat.BC5);
                    normalUnpacked = Texture2DConverter.UnpackNormalMapBgra32(pixelSpan, texture.m_TextureFormat, forceUnpack);
                }

                ApplyColorOptionsToSpan(pixelSpan, texture.m_TextureFormat, effectiveOptions, applyHdr, normalUnpacked);

                if (decodedDirect)
                {
                    GC.KeepAlive(bitmap);
                    var result = bitmap;
                    bitmap = null;
                    return result;
                }

                bitmap.Dispose();
                bitmap = null;
                return ImageExtensions.CreateBgraUnpremulBitmap(pixelSpan, mipW, mipH, flipVertical: false);
            }
            catch (OutOfMemoryException)
            {
                bitmap?.Dispose();
                Logger.Warning($"Out of memory allocating thumbnail buffer for {texture.m_Name} ({mipW}x{mipH}, mip {mipLevel})");
                return null;
            }
            finally
            {
                bitmap?.Dispose();
                if (rented != null)
                {
                    BigArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private static SKBitmap? TryDecodeBc6hToneMapped(
            Texture2D texture,
            int mipLevel,
            int mipW,
            int mipH,
            CancellationToken cancellationToken)
        {
            long floatCountLong = (long)mipW * mipH * 4L;
            if (floatCountLong <= 0 || floatCountLong > Array.MaxLength)
            {
                return null;
            }

            int floatCount = (int)floatCountLong;
            float[]? floatBuffer = null;
            SKBitmap? bitmap = null;
            try
            {
                floatBuffer = ArrayPool<float>.Shared.Rent(floatCount);
                cancellationToken.ThrowIfCancellationRequested();
                if (!HdrTextureExporter.TryDecodeLinearRgbaFloatInto(
                    texture,
                    floatBuffer.AsSpan(0, floatCount),
                    out int decodedW,
                    out int decodedH,
                    flipVertical: false,
                    mipLevel: mipLevel)
                    || decodedW != mipW
                    || decodedH != mipH)
                {
                    return null;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var info = new SKImageInfo(mipW, mipH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                bitmap = new SKBitmap(info);
                var dstPixels = bitmap.GetWritablePixelSpan();
                int rowBytes = bitmap.RowBytes;
                for (int y = 0; y < mipH; y++)
                {
                    int srcRow = y * mipW * 4;
                    var dstRow = dstPixels.Slice(y * rowBytes, mipW * 4);
                    for (int x = 0; x < mipW; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = x * 4;
                        dstRow[di] = Texture2DConverter.ToneMapHdrToSrgbByte(floatBuffer[si + 2]);
                        dstRow[di + 1] = Texture2DConverter.ToneMapHdrToSrgbByte(floatBuffer[si + 1]);
                        dstRow[di + 2] = Texture2DConverter.ToneMapHdrToSrgbByte(floatBuffer[si]);
                        dstRow[di + 3] = Texture2DConverter.FloatToByte(floatBuffer[si + 3]);
                    }
                }

                GC.KeepAlive(bitmap);
                var result = bitmap;
                bitmap = null;
                return result;
            }
            catch (OutOfMemoryException)
            {
                bitmap?.Dispose();
                return null;
            }
            finally
            {
                bitmap?.Dispose();
                if (floatBuffer != null)
                {
                    ArrayPool<float>.Shared.Return(floatBuffer);
                }
            }
        }

        internal static SKBitmap? ResizeBitmapHighQuality(SKBitmap source, int targetWidth, int targetHeight, bool hasAlpha)
        {
            if (source == null || source.Width <= 0 || source.Height <= 0 || targetWidth <= 0 || targetHeight <= 0)
            {
                return null;
            }

            if (!hasAlpha || source.AlphaType == SKAlphaType.Opaque || source.AlphaType == SKAlphaType.Premul)
            {
                var targetInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, source.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
                return source.Resize(targetInfo, s_thumbnailResizeSampling);
            }

            // Premultiply -> trilinear mipmapped resize -> unpremultiply to avoid dark/dirty halos on transparent edges.
            var premulSrcInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var premulDstInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var premulSrc = new SKBitmap(premulSrcInfo);
            if (!CopyPremultipliedBgra(source, premulSrc))
            {
                return null;
            }

            using var premulDst = premulSrc.Resize(premulDstInfo, s_thumbnailResizeSampling);
            if (premulDst == null)
            {
                return null;
            }

            var finalInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var result = new SKBitmap(finalInfo);
            CopyUnpremultipliedBgra(premulDst, result);
            GC.KeepAlive(result);
            return result;
        }

        internal static bool HasNonOpaqueAlpha(SKBitmap bitmap)
        {
            if (bitmap == null || bitmap.AlphaType == SKAlphaType.Opaque)
            {
                return false;
            }

            if (bitmap.ColorType != SKColorType.Bgra8888 && bitmap.ColorType != SKColorType.Rgba8888)
            {
                return true;
            }

            var pixels = bitmap.GetPixelSpan();
            int width = bitmap.Width;
            int height = bitmap.Height;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            int rowBytes = bitmap.RowBytes;
            int rowSpanBytes = width * 4;
            if (rowBytes < rowSpanBytes || pixels.Length < (long)(height - 1) * rowBytes + rowSpanBytes)
            {
                return true;
            }

            for (int y = 0; y < height; y++)
            {
                var row = pixels.Slice(y * rowBytes, rowSpanBytes);
                for (int x = 3; x < rowSpanBytes; x += 4)
                {
                    if (row[x] != 255)
                    {
                        return true;
                    }
                }
            }

            GC.KeepAlive(bitmap);
            return false;
        }

        private static bool CopyPremultipliedBgra(SKBitmap src, SKBitmap dst)
        {
            SKBitmap effectiveSrc = src;
            SKBitmap? converted = null;
            try
            {
                if (src.ColorType != SKColorType.Bgra8888)
                {
                    converted = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                    if (!src.CopyTo(converted, SKColorType.Bgra8888))
                    {
                        return false;
                    }
                    effectiveSrc = converted;
                }

                var srcPixels = effectiveSrc.GetPixelSpan();
                var dstPixels = dst.GetWritablePixelSpan();
                int srcRowBytes = effectiveSrc.RowBytes;
                int dstRowBytes = dst.RowBytes;
                int rowSpanBytes = effectiveSrc.Width * 4;

                for (int y = 0; y < effectiveSrc.Height; y++)
                {
                    var srcRow = srcPixels.Slice(y * srcRowBytes, rowSpanBytes);
                    var dstRow = dstPixels.Slice(y * dstRowBytes, rowSpanBytes);
                    for (int i = 0; i < rowSpanBytes; i += 4)
                    {
                        int a = srcRow[i + 3];
                        if (a == 255)
                        {
                            dstRow[i] = srcRow[i];
                            dstRow[i + 1] = srcRow[i + 1];
                            dstRow[i + 2] = srcRow[i + 2];
                            dstRow[i + 3] = 255;
                        }
                        else if (a == 0)
                        {
                            dstRow[i] = 0;
                            dstRow[i + 1] = 0;
                            dstRow[i + 2] = 0;
                            dstRow[i + 3] = 0;
                        }
                        else
                        {
                            dstRow[i] = (byte)((srcRow[i] * a + 127) / 255);
                            dstRow[i + 1] = (byte)((srcRow[i + 1] * a + 127) / 255);
                            dstRow[i + 2] = (byte)((srcRow[i + 2] * a + 127) / 255);
                            dstRow[i + 3] = (byte)a;
                        }
                    }
                }

                GC.KeepAlive(effectiveSrc);
                GC.KeepAlive(dst);
                return true;
            }
            finally
            {
                converted?.Dispose();
            }
        }

        private static void CopyUnpremultipliedBgra(SKBitmap src, SKBitmap dst)
        {
            var srcPixels = src.GetPixelSpan();
            var dstPixels = dst.GetWritablePixelSpan();
            int srcRowBytes = src.RowBytes;
            int dstRowBytes = dst.RowBytes;
            int rowSpanBytes = src.Width * 4;

            for (int y = 0; y < src.Height; y++)
            {
                var srcRow = srcPixels.Slice(y * srcRowBytes, rowSpanBytes);
                var dstRow = dstPixels.Slice(y * dstRowBytes, rowSpanBytes);
                for (int i = 0; i < rowSpanBytes; i += 4)
                {
                    int a = srcRow[i + 3];
                    if (a == 255)
                    {
                        dstRow[i] = srcRow[i];
                        dstRow[i + 1] = srcRow[i + 1];
                        dstRow[i + 2] = srcRow[i + 2];
                        dstRow[i + 3] = 255;
                    }
                    else if (a == 0)
                    {
                        dstRow[i] = 0;
                        dstRow[i + 1] = 0;
                        dstRow[i + 2] = 0;
                        dstRow[i + 3] = 0;
                    }
                    else
                    {
                        int half = a >> 1;
                        dstRow[i] = (byte)Math.Min(255, (srcRow[i] * 255 + half) / a);
                        dstRow[i + 1] = (byte)Math.Min(255, (srcRow[i + 1] * 255 + half) / a);
                        dstRow[i + 2] = (byte)Math.Min(255, (srcRow[i + 2] * 255 + half) / a);
                        dstRow[i + 3] = (byte)a;
                    }
                }
            }

            GC.KeepAlive(src);
            GC.KeepAlive(dst);
        }

        private static void ApplyColorOptionsToDecodedBitmap(
            SKBitmap bitmap,
            TextureFormat format,
            TextureThumbnailColorOptions options,
            bool alreadyHdrToneMapped,
            bool normalUnpacked)
        {
            if (bitmap.ColorType != SKColorType.Bgra8888)
            {
                return;
            }

            var pixels = bitmap.GetWritablePixelSpan();
            int rowBytes = bitmap.RowBytes;
            int rowSpanBytes = bitmap.Width * 4;
            if (rowBytes == rowSpanBytes && pixels.Length >= rowSpanBytes * bitmap.Height)
            {
                ApplyColorOptionsToSpan(pixels.Slice(0, rowSpanBytes * bitmap.Height), format, options, alreadyHdrToneMapped, normalUnpacked);
            }
            else
            {
                for (int y = 0; y < bitmap.Height; y++)
                {
                    ApplyColorOptionsToSpan(pixels.Slice(y * rowBytes, rowSpanBytes), format, options, alreadyHdrToneMapped, normalUnpacked);
                }
            }

            GC.KeepAlive(bitmap);
        }

        internal static void ApplyChannelMaskToBitmap(SKBitmap bitmap, byte channelMask)
        {
            if (bitmap == null || bitmap.ColorType != SKColorType.Bgra8888)
            {
                return;
            }

            byte mask = (byte)(channelMask & 0x0F);
            if (mask == 0x0F)
            {
                return;
            }

            var pixels = bitmap.GetWritablePixelSpan();
            int rowBytes = bitmap.RowBytes;
            int rowSpanBytes = bitmap.Width * 4;
            if (rowBytes == rowSpanBytes && pixels.Length >= rowSpanBytes * bitmap.Height)
            {
                ApplyChannelMaskToSpan(pixels.Slice(0, rowSpanBytes * bitmap.Height), mask);
            }
            else
            {
                for (int y = 0; y < bitmap.Height; y++)
                {
                    ApplyChannelMaskToSpan(pixels.Slice(y * rowBytes, rowSpanBytes), mask);
                }
            }

            GC.KeepAlive(bitmap);
        }

        private static bool ApplyNormalMapUnpackToBitmap(
            SKBitmap bitmap,
            TextureFormat format,
            TextureThumbnailColorOptions options)
        {
            if (bitmap.ColorType != SKColorType.Bgra8888 || (!options.UnpackNormalMap && !options.ForceNormalMapUnpack))
            {
                return false;
            }

            bool forceUnpack = options.ForceNormalMapUnpack
                || (options.UnpackNormalMap && format == TextureFormat.BC5);
            int width = bitmap.Width;
            int height = bitmap.Height;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            var pixels = bitmap.GetWritablePixelSpan();
            int rowBytes = bitmap.RowBytes;
            int rowSpanBytes = width * 4;
            if (rowBytes == rowSpanBytes && pixels.Length >= rowSpanBytes * height)
            {
                bool unpacked = Texture2DConverter.UnpackNormalMapBgra32(pixels.Slice(0, rowSpanBytes * height), format, forceUnpack);
                GC.KeepAlive(bitmap);
                return unpacked;
            }

            long totalBytes = (long)rowSpanBytes * height;
            if (totalBytes <= 0 || totalBytes > int.MaxValue)
            {
                return false;
            }

            byte[] scratch = BigArrayPool<byte>.Shared.Rent((int)totalBytes);
            try
            {
                Span<byte> contiguous = scratch.AsSpan(0, (int)totalBytes);
                for (int y = 0; y < height; y++)
                {
                    pixels.Slice(y * rowBytes, rowSpanBytes).CopyTo(contiguous.Slice(y * rowSpanBytes, rowSpanBytes));
                }

                bool unpacked = Texture2DConverter.UnpackNormalMapBgra32(contiguous, format, forceUnpack);
                if (unpacked)
                {
                    for (int y = 0; y < height; y++)
                    {
                        contiguous.Slice(y * rowSpanBytes, rowSpanBytes).CopyTo(pixels.Slice(y * rowBytes, rowSpanBytes));
                    }
                }

                GC.KeepAlive(bitmap);
                return unpacked;
            }
            finally
            {
                BigArrayPool<byte>.Shared.Return(scratch);
            }
        }

        private static void ApplyColorOptionsToSpan(
            Span<byte> bgra,
            TextureFormat format,
            TextureThumbnailColorOptions options,
            bool alreadyHdrToneMapped,
            bool normalUnpacked)
        {
            int byteCount = bgra.Length & ~3;
            if (byteCount == 0)
            {
                return;
            }

            if (options.ConvertLinearToSrgb && !alreadyHdrToneMapped && !normalUnpacked)
            {
                var lut = s_linearToSrgbLut;
                for (int i = 0; i < byteCount; i += 4)
                {
                    bgra[i] = lut[bgra[i]];
                    bgra[i + 1] = lut[bgra[i + 1]];
                    bgra[i + 2] = lut[bgra[i + 2]];
                }
            }

            byte mask = (byte)(options.ChannelMask & 0x0F);
            if (options.ExpandSingleChannelGrayscale && !normalUnpacked)
            {
                if (format == TextureFormat.Alpha8)
                {
                    if ((mask & 0x08) == 0 || mask == 0x0F)
                    {
                        for (int i = 0; i < byteCount; i += 4)
                        {
                            byte a = bgra[i + 3];
                            bgra[i] = a;
                            bgra[i + 1] = a;
                            bgra[i + 2] = a;
                            bgra[i + 3] = 255;
                        }
                    }
                }
                else if (IsSingleChannelRedFormat(format))
                {
                    for (int i = 0; i < byteCount; i += 4)
                    {
                        byte r = bgra[i + 2];
                        bgra[i] = r;
                        bgra[i + 1] = r;
                    }
                }
            }

            ApplyChannelMaskToSpan(bgra.Slice(0, byteCount), mask);
        }

        private static void ApplyChannelMaskToSpan(Span<byte> bgra, byte mask)
        {
            int byteCount = bgra.Length & ~3;
            if (byteCount == 0 || mask == 0x0F)
            {
                return;
            }

            switch (mask)
            {
                case 0x01:
                    for (int i = 0; i < byteCount; i += 4)
                    {
                        byte v = bgra[i + 2];
                        bgra[i] = v;
                        bgra[i + 1] = v;
                        bgra[i + 2] = v;
                        bgra[i + 3] = 255;
                    }
                    break;
                case 0x02:
                    for (int i = 0; i < byteCount; i += 4)
                    {
                        byte v = bgra[i + 1];
                        bgra[i] = v;
                        bgra[i + 1] = v;
                        bgra[i + 2] = v;
                        bgra[i + 3] = 255;
                    }
                    break;
                case 0x04:
                    for (int i = 0; i < byteCount; i += 4)
                    {
                        byte v = bgra[i];
                        bgra[i] = v;
                        bgra[i + 1] = v;
                        bgra[i + 2] = v;
                        bgra[i + 3] = 255;
                    }
                    break;
                case 0x08:
                    for (int i = 0; i < byteCount; i += 4)
                    {
                        byte v = bgra[i + 3];
                        bgra[i] = v;
                        bgra[i + 1] = v;
                        bgra[i + 2] = v;
                        bgra[i + 3] = 255;
                    }
                    break;
                default:
                    bool keepR = (mask & 0x01) != 0;
                    bool keepG = (mask & 0x02) != 0;
                    bool keepB = (mask & 0x04) != 0;
                    bool keepA = (mask & 0x08) != 0;
                    for (int i = 0; i < byteCount; i += 4)
                    {
                        if (!keepB) bgra[i] = 0;
                        if (!keepG) bgra[i + 1] = 0;
                        if (!keepR) bgra[i + 2] = 0;
                        if (!keepA) bgra[i + 3] = 255;
                    }
                    break;
            }
        }

        private static bool IsSingleChannelRedFormat(TextureFormat format)
        {
            return format is TextureFormat.R8
                or TextureFormat.R16
                or TextureFormat.RHalf
                or TextureFormat.RFloat
                or TextureFormat.BC4
                or TextureFormat.EAC_R
                or TextureFormat.EAC_R_SIGNED;
        }

        private static byte[] BuildLinearToSrgbLut()
        {
            var lut = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                lut[i] = Texture2DConverter.LinearToSrgbByte(i / 255f);
            }
            return lut;
        }

        private static SKBitmap? ConvertEncodedImage(this Texture2D m_Texture2D, bool flip)
        {
            try
            {
                var data = m_Texture2D.image_data?.GetData();
                if (data == null || data.Length == 0)
                {
                    return null;
                }

                var image = ImageExtensions.DecodeBgraUnpremul(data);
                if (image == null)
                {
                    return null;
                }

                if (flip)
                {
                    image.FlipVerticalInPlace();
                }
                return image;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to decode encoded image for Texture2D {m_Texture2D.m_Name}: {ex.Message}");
                return null;
            }
        }

        public static MemoryStream? ConvertToStream(this Texture2D m_Texture2D, ImageFormat imageFormat, bool flip)
        {
            return ConvertToStream(m_Texture2D, imageFormat, flip, unpackNormalMap: true, forceNormalMapUnpack: false);
        }

        public static MemoryStream? ConvertToStream(this Texture2D m_Texture2D, ImageFormat imageFormat, bool flip, bool unpackNormalMap, bool forceNormalMapUnpack = false)
        {
            var image = ConvertToImage(m_Texture2D, flip, unpackNormalMap, forceNormalMapUnpack);
            if (image != null)
            {
                using (image)
                {
                    return image.ConvertToStream(imageFormat);
                }
            }
            return null;
        }
    }
}
