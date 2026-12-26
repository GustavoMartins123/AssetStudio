using SkiaSharp;
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using Texture2DDecoder;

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
        private static readonly Lazy<byte[]> s_linearToSrgbLut = new(BuildLinearToSrgbLut);

        private static class SkiaSampling
        {
            internal static readonly SKSamplingOptions ThumbnailResize = new(SKFilterMode.Linear, SKMipmapMode.Linear);
        }

        public static SKBitmap? ConvertToImage(this Texture2D m_Texture2D, bool flip)
        {
            return ConvertToImage(m_Texture2D, flip, unpackNormalMap: true, forceNormalMapUnpack: false);
        }

        public static SKBitmap? ConvertToImage(this Texture2D m_Texture2D, bool flip, bool unpackNormalMap, bool forceNormalMapUnpack = false)
        {
            return ConvertToImage(m_Texture2D, flip, unpackNormalMap, forceNormalMapUnpack, normalScale: 1f, flipGreen: false, explicitEncoding: null);
        }

        public static SKBitmap? ConvertToImage(
            this Texture2D m_Texture2D,
            bool flip,
            bool unpackNormalMap,
            bool forceNormalMapUnpack,
            float normalScale,
            bool flipGreen,
            NormalMapEncoding? explicitEncoding = null)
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

            void UnpackIfNeeded(Span<byte> span)
            {
                if (!unpackNormalMap && !forceNormalMapUnpack)
                {
                    return;
                }

                if (forceNormalMapUnpack || explicitEncoding.HasValue || flipGreen || MathF.Abs(normalScale - 1f) > 1e-6f)
                {
                    Texture2DConverter.UnpackNormalMapBgra32(
                        span,
                        m_Texture2D.m_TextureFormat,
                        isNormalMap: forceNormalMapUnpack || explicitEncoding.HasValue,
                        forceUnpack: forceNormalMapUnpack,
                        normalScale: normalScale,
                        flipGreen: flipGreen,
                        explicitEncoding: explicitEncoding);
                }
                else
                {
                    Texture2DConverter.UnpackNormalMapBgra32(span, m_Texture2D.m_TextureFormat, forceUnpack: false);
                }
            }

            if (converter.SupportsDirectSpanDecode)
            {
                SKBitmap? bitmap = null;
                try
                {
                    var info = new SKImageInfo(m_Texture2D.m_Width, m_Texture2D.m_Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    SkiaGraphicsLifecycle.MarkUsed();
                    bitmap = new SKBitmap(info);
                    var dstSpan = bitmap.GetWritablePixelSpan();
                    int expectedRowBytes = checked(m_Texture2D.m_Width * 4);
                    if (bitmap.RowBytes == expectedRowBytes && dstSpan.Length >= (int)outputSize)
                    {
                        var pixelSpan = dstSpan.Slice(0, (int)outputSize);
                        if (converter.DecodeTexture2D(pixelSpan))
                        {
                            UnpackIfNeeded(pixelSpan);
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
                    UnpackIfNeeded(pixelSpan);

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
                SkiaGraphicsLifecycle.MarkUsed();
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
                    normalUnpacked = Texture2DConverter.UnpackNormalMapBgra32(
                        pixelSpan,
                        texture.m_TextureFormat,
                        isNormalMap: forceUnpack,
                        forceUnpack: forceUnpack);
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
                var floatSpan = floatBuffer.AsSpan(0, floatCount);
                cancellationToken.ThrowIfCancellationRequested();

                bool decoded = TryDecodeBc6hNativePooled(texture, mipLevel, mipW, mipH, floatSpan);
                if (!decoded)
                {
                    decoded = HdrTextureExporter.TryDecodeLinearRgbaFloatInto(
                        texture,
                        floatSpan,
                        out int decodedW,
                        out int decodedH,
                        flipVertical: false,
                        mipLevel: mipLevel)
                        && decodedW == mipW
                        && decodedH == mipH;
                }

                if (!decoded)
                {
                    return null;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var info = new SKImageInfo(mipW, mipH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                SkiaGraphicsLifecycle.MarkUsed();
                bitmap = new SKBitmap(info);
                var dstPixels = bitmap.GetWritablePixelSpan();
                int rowBytes = bitmap.RowBytes;
                int expectedRowBytes = checked(mipW * 4);
                if (rowBytes == expectedRowBytes && dstPixels.Length >= expectedRowBytes * mipH)
                {
                    TextureSimdKernels.ConvertRgbaFloatToBgraToneMapped(floatSpan, dstPixels.Slice(0, expectedRowBytes * mipH));
                }
                else
                {
                    for (int y = 0; y < mipH; y++)
                    {
                        TextureSimdKernels.ConvertRgbaFloatToBgraToneMapped(
                            floatSpan.Slice(y * mipW * 4, mipW * 4),
                            dstPixels.Slice(y * rowBytes, expectedRowBytes));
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

        private static bool TryDecodeBc6hNativePooled(
            Texture2D texture,
            int mipLevel,
            int mipW,
            int mipH,
            Span<float> floatOutput)
        {
            if (texture.image_data == null)
            {
                return false;
            }

            var chain = TextureMipmapService.ComputeMipChain(texture);
            if (mipLevel < 0 || mipLevel >= chain.Count)
            {
                return false;
            }

            var mipInfo = chain[mipLevel];
            if (!mipInfo.IsAvailable || mipInfo.Width != mipW || mipInfo.Height != mipH || mipInfo.ByteSize <= 0 || mipInfo.ByteSize > int.MaxValue)
            {
                return false;
            }

            int byteSize = (int)mipInfo.ByteSize;
            byte[]? rawBuffer = null;
            try
            {
                rawBuffer = BigArrayPool<byte>.Shared.Rent(byteSize);
                using var session = texture.image_data.OpenReadSession();
                if (mipInfo.ByteOffset < 0 || mipInfo.ByteOffset > session.Size - byteSize)
                {
                    return false;
                }

                if (session.ReadSegment(mipInfo.ByteOffset, rawBuffer, 0, byteSize) != byteSize)
                {
                    return false;
                }

                return TextureDecoder.DecodeBC6Float(rawBuffer.AsSpan(0, byteSize), mipW, mipH, floatOutput, isSigned: false);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException or IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                if (rawBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(rawBuffer);
                }
            }
        }

        internal static SKBitmap? ResizeBitmapHighQuality(SKBitmap source, int targetWidth, int targetHeight, bool hasAlpha)
        {
            if (source == null || source.Width <= 0 || source.Height <= 0 || targetWidth <= 0 || targetHeight <= 0)
            {
                return null;
            }

            SkiaGraphicsLifecycle.MarkUsed();
            if (!hasAlpha || source.AlphaType == SKAlphaType.Opaque || source.AlphaType == SKAlphaType.Premul)
            {
                var targetInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, source.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
                return source.Resize(targetInfo, SkiaSampling.ThumbnailResize);
            }

            // Premultiply -> trilinear mipmapped resize -> unpremultiply to avoid dark/dirty halos on transparent edges.
            var premulSrcInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var premulDstInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var premulSrc = new SKBitmap(premulSrcInfo);
            if (!CopyPremultipliedBgra(source, premulSrc))
            {
                return null;
            }

            using var premulDst = premulSrc.Resize(premulDstInfo, SkiaSampling.ThumbnailResize);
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

        internal static bool HasNonOpaqueAlpha(SKBitmap bitmap, bool forceScalar = false)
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

            if (rowBytes == rowSpanBytes && pixels.Length >= rowSpanBytes * height)
            {
                bool hasAlpha = TextureSimdKernels.HasNonOpaqueAlpha(pixels.Slice(0, rowSpanBytes * height), forceScalar);
                GC.KeepAlive(bitmap);
                return hasAlpha;
            }

            for (int y = 0; y < height; y++)
            {
                if (TextureSimdKernels.HasNonOpaqueAlpha(pixels.Slice(y * rowBytes, rowSpanBytes), forceScalar))
                {
                    GC.KeepAlive(bitmap);
                    return true;
                }
            }

            GC.KeepAlive(bitmap);
            return false;
        }

        internal static bool CopyPremultipliedBgra(SKBitmap src, SKBitmap dst, bool forceScalar = false)
        {
            SKBitmap effectiveSrc = src;
            SKBitmap? converted = null;
            try
            {
                if (src.ColorType != SKColorType.Bgra8888)
                {
                    SkiaGraphicsLifecycle.MarkUsed();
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

                if (srcRowBytes == rowSpanBytes && dstRowBytes == rowSpanBytes
                    && srcPixels.Length >= rowSpanBytes * effectiveSrc.Height
                    && dstPixels.Length >= rowSpanBytes * effectiveSrc.Height)
                {
                    int totalBytes = rowSpanBytes * effectiveSrc.Height;
                    TextureSimdKernels.PremultiplyBgra(srcPixels.Slice(0, totalBytes), dstPixels.Slice(0, totalBytes), forceScalar);
                }
                else
                {
                    for (int y = 0; y < effectiveSrc.Height; y++)
                    {
                        var srcRow = srcPixels.Slice(y * srcRowBytes, rowSpanBytes);
                        var dstRow = dstPixels.Slice(y * dstRowBytes, rowSpanBytes);
                        TextureSimdKernels.PremultiplyBgra(srcRow, dstRow, forceScalar);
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

        internal static void CopyUnpremultipliedBgra(SKBitmap src, SKBitmap dst, bool forceScalar = false)
        {
            var srcPixels = src.GetPixelSpan();
            var dstPixels = dst.GetWritablePixelSpan();
            int srcRowBytes = src.RowBytes;
            int dstRowBytes = dst.RowBytes;
            int rowSpanBytes = src.Width * 4;

            if (srcRowBytes == rowSpanBytes && dstRowBytes == rowSpanBytes
                && srcPixels.Length >= rowSpanBytes * src.Height
                && dstPixels.Length >= rowSpanBytes * src.Height)
            {
                int totalBytes = rowSpanBytes * src.Height;
                TextureSimdKernels.UnpremultiplyBgra(srcPixels.Slice(0, totalBytes), dstPixels.Slice(0, totalBytes), forceScalar);
            }
            else
            {
                for (int y = 0; y < src.Height; y++)
                {
                    var srcRow = srcPixels.Slice(y * srcRowBytes, rowSpanBytes);
                    var dstRow = dstPixels.Slice(y * dstRowBytes, rowSpanBytes);
                    TextureSimdKernels.UnpremultiplyBgra(srcRow, dstRow, forceScalar);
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
                bool unpacked = Texture2DConverter.UnpackNormalMapBgra32(
                    pixels.Slice(0, rowSpanBytes * height),
                    format,
                    isNormalMap: forceUnpack,
                    forceUnpack: forceUnpack);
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

                bool unpacked = Texture2DConverter.UnpackNormalMapBgra32(
                    contiguous,
                    format,
                    isNormalMap: forceUnpack,
                    forceUnpack: forceUnpack);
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

        internal static void ApplyColorOptionsToSpan(
            Span<byte> bgra,
            TextureFormat format,
            TextureThumbnailColorOptions options,
            bool alreadyHdrToneMapped,
            bool normalUnpacked,
            bool forceScalar = false)
        {
            int byteCount = bgra.Length & ~3;
            if (byteCount == 0)
            {
                return;
            }

            var slice = bgra.Slice(0, byteCount);
            if (options.ConvertLinearToSrgb && !alreadyHdrToneMapped && !normalUnpacked)
            {
                TextureSimdKernels.ApplyLinearToSrgbLut(slice, s_linearToSrgbLut.Value, forceScalar);
            }

            byte mask = (byte)(options.ChannelMask & 0x0F);
            if (options.ExpandSingleChannelGrayscale && !normalUnpacked)
            {
                if (format == TextureFormat.Alpha8)
                {
                    if ((mask & 0x08) == 0 || mask == 0x0F)
                    {
                        TextureSimdKernels.ApplySingleChannelGrayscale(slice, isAlpha8: true, forceScalar);
                    }
                }
                else if (IsSingleChannelRedFormat(format))
                {
                    TextureSimdKernels.ApplySingleChannelGrayscale(slice, isAlpha8: false, forceScalar);
                }
            }

            ApplyChannelMaskToSpan(slice, mask, forceScalar);
        }

        internal static void ApplyChannelMaskToSpan(Span<byte> bgra, byte mask, bool forceScalar = false)
            => TextureSimdKernels.ApplyChannelMask(bgra, mask, forceScalar);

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
