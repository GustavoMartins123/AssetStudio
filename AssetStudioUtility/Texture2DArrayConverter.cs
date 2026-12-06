using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio
{
    public sealed class Texture2DArrayConverter
    {
        private readonly Texture source;
        private readonly ResourceReader data;
        private readonly long dataSize;
        public int Width { get; }
        public int Height { get; }
        public int SliceCount { get; }
        public int MipCount { get; }
        public TextureFormat Format { get; }
        public bool IsFormatSupported { get; }
        public bool IsTruncated { get; }
        public bool IsCubemap => source is Cubemap;

        public Texture2DArrayConverter(Texture2DArray texture2DArray)
        {
            ArgumentNullException.ThrowIfNull(texture2DArray);
            source = texture2DArray;
            data = texture2DArray.image_data;
            dataSize = texture2DArray.m_DataSize;
            Width = texture2DArray.m_Width;
            Height = texture2DArray.m_Height;
            SliceCount = Math.Max(0, texture2DArray.m_Depth);
            MipCount = texture2DArray.m_MipCount;
            Format = texture2DArray.m_TextureFormat;
            IsFormatSupported = texture2DArray.IsFormatSupported;
            IsTruncated = texture2DArray.IsTruncated;
        }

        private Texture2DArrayConverter(Cubemap cubemap)
        {
            source = cubemap;
            var image = cubemap.Image;
            data = image.image_data;
            Width = image.m_Width;
            Height = image.m_Height;
            SliceCount = 6;
            MipCount = image.m_MipCount;
            Format = image.m_TextureFormat;
            IsFormatSupported = Texture2DConverter.IsSupportedFormat(Format);
            long faceBytes = ComputeMipChainSize(Format, Width, Height, Math.Max(1, MipCount));
            bool overflow = faceBytes <= 0 || faceBytes > long.MaxValue / SliceCount;
            dataSize = overflow ? 0 : faceBytes * SliceCount;
            IsTruncated = overflow || image.m_ImageCount != SliceCount || Width != Height || data.Size != dataSize;
        }

        public static Texture2DArrayConverter FromCubemap(Cubemap cubemap) => new(cubemap);

        private static readonly string[] CubeFaces = ["PositiveX", "NegativeX", "PositiveY", "NegativeY", "PositiveZ", "NegativeZ"];

        public string GetSliceName(string name, int slice) => IsCubemap
            ? $"{name}_{CubeFaces[slice]}"
            : FormattableString.Invariant($"{name}_slice{slice:D3}");

        public SKBitmap? ConvertSliceToImage(int sliceIndex, bool flip = true)
        {
            if (!TryGetLayout(out long totalBytes, out long sliceStride, out long mip0Bytes, out long outputSize))
            {
                return null;
            }

            if (sliceIndex < 0 || sliceIndex >= SliceCount)
            {
                return null;
            }

            try
            {
                using var session = data.OpenReadSession();
                return DecodeSingleSlice(session, sliceIndex, totalBytes, sliceStride, mip0Bytes, outputSize, flip);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or OutOfMemoryException)
            {
                Logger.Warning($"Failed to decode Texture2DArray '{source.m_Name}' slice {sliceIndex}: {ex.Message}");
                return null;
            }
        }

        public List<SKBitmap> ConvertAllSlicesToImages(bool flip = true)
        {
            var results = new List<SKBitmap>();
            if (!TryGetLayout(out long totalBytes, out long sliceStride, out long mip0Bytes, out long outputSize))
            {
                return results;
            }

            try
            {
                int maxAvailableSlices = sliceStride > 0
                    ? (int)Math.Min(SliceCount, totalBytes / sliceStride)
                    : 0;
                if (maxAvailableSlices <= 0)
                {
                    return results;
                }

                using var session = data.OpenReadSession();
                results.EnsureCapacity(Math.Min(maxAvailableSlices, 4096));
                for (int slice = 0; slice < maxAvailableSlices; slice++)
                {
                    var bitmap = DecodeSingleSlice(session, slice, totalBytes, sliceStride, mip0Bytes, outputSize, flip);
                    if (bitmap != null)
                    {
                        results.Add(bitmap);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or OutOfMemoryException)
            {
                Logger.Warning($"Failed to decode Texture2DArray '{source.m_Name}': {ex.Message}");
            }

            return results;
        }

        private bool TryGetLayout(out long totalBytes, out long sliceStride, out long mip0Bytes, out long outputSize)
        {
            totalBytes = 0;
            sliceStride = 0;
            mip0Bytes = 0;
            outputSize = 0;

            if (IsTruncated || !IsFormatSupported)
            {
                return false;
            }

            if (Width <= 0 || Height <= 0 || SliceCount <= 0)
            {
                return false;
            }

            if (!Texture2DConverter.IsSupportedFormat(Format))
            {
                return false;
            }

            outputSize = (long)Width * Height * 4L;
            if (outputSize <= 0 || outputSize > int.MaxValue)
            {
                return false;
            }

            totalBytes = data?.Size ?? 0;
            if (totalBytes <= 0)
            {
                return false;
            }

            mip0Bytes = Texture2DConverter.GetMinimumDataSize(Format, Width, Height);
            if (mip0Bytes > int.MaxValue)
            {
                return false;
            }

            long mipChainBytes = ComputeMipChainSize(Format, Width, Height, Math.Max(1, MipCount));
            if (dataSize > 0 && dataSize % (uint)SliceCount == 0)
            {
                long declaredSlice = dataSize / (uint)SliceCount;
                if (declaredSlice > 0 && (mip0Bytes <= 0 || declaredSlice >= mip0Bytes))
                {
                    sliceStride = declaredSlice;
                }
            }

            if (sliceStride <= 0 && mipChainBytes > 0 && totalBytes >= mipChainBytes && totalBytes % SliceCount == 0)
            {
                long candidate = totalBytes / SliceCount;
                if (mip0Bytes <= 0 || candidate >= mip0Bytes)
                {
                    sliceStride = candidate;
                }
            }

            if (sliceStride <= 0 && mipChainBytes > 0)
            {
                sliceStride = mipChainBytes;
            }

            if (sliceStride <= 0 && totalBytes >= SliceCount)
            {
                sliceStride = totalBytes / SliceCount;
            }

            if (sliceStride <= 0 || (mip0Bytes > 0 && sliceStride < mip0Bytes))
            {
                return false;
            }

            // Require at least slice 0 to fit in available bytes so truncated single-slice data returns cleanly.
            if (mip0Bytes > 0 && totalBytes < mip0Bytes)
            {
                return false;
            }

            return true;
        }

        private SKBitmap? DecodeSingleSlice(
            ResourceReader.ReadSession session,
            int sliceIndex,
            long totalBytes,
            long sliceStride,
            long mip0Bytes,
            long outputSize,
            bool flip)
        {
            long sliceOffset = (long)sliceIndex * sliceStride;
            long requiredBytes = mip0Bytes > 0 ? mip0Bytes : sliceStride;
            if (sliceOffset < 0 || requiredBytes <= 0 || sliceOffset > totalBytes - requiredBytes)
            {
                return null;
            }

            long bytesToReadLong = mip0Bytes > 0
                ? mip0Bytes
                : Math.Min(sliceStride, totalBytes - sliceOffset);
            if (bytesToReadLong <= 0 || bytesToReadLong > int.MaxValue)
            {
                return null;
            }

            int bytesToRead = (int)bytesToReadLong;
            var sliceBytes = new byte[bytesToRead];
            session.ReadSegment(sliceOffset, sliceBytes, 0, bytesToRead);

            var sliceReader = new ResourceReader(sliceBytes);
            var converter = new Texture2DConverter(
                sliceReader,
                Width,
                Height,
                Format,
                source.version,
                source.platform);

            if (!converter.CanDecode())
            {
                return null;
            }

            var info = new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var bitmap = new SKBitmap(info);
            try
            {
                var dstSpan = bitmap.GetWritablePixelSpan();
                int expectedRowBytes = checked(Width * 4);
                if (bitmap.RowBytes == expectedRowBytes && dstSpan.Length >= (int)outputSize)
                {
                    var pixelSpan = dstSpan.Slice(0, (int)outputSize);
                    if (!converter.DecodeTexture2D(pixelSpan))
                    {
                        bitmap.Dispose();
                        return null;
                    }
                    if (flip)
                    {
                        bitmap.FlipVerticalInPlace();
                    }
                    GC.KeepAlive(bitmap);
                    return bitmap;
                }

                bitmap.Dispose();
                var pixels = new byte[(int)outputSize];
                if (!converter.DecodeTexture2D(pixels))
                {
                    return null;
                }
                if (flip)
                {
                    int rowBytes = checked(Width * 4);
                    ImageExtensions.FlipVerticalInPlace(pixels, rowBytes, rowBytes, Height);
                }
                return ImageExtensions.WrapBgraUnpremulBitmap(pixels, Width, Height);
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private static long ComputeMipChainSize(TextureFormat format, int width, int height, int mipCount)
        {
            long mip0 = Texture2DConverter.GetMinimumDataSize(format, width, height);
            if (mip0 <= 0)
            {
                return 0;
            }

            long total = 0;
            int w = width;
            int h = height;
            for (int mip = 0; mip < mipCount; mip++)
            {
                long levelSize = Texture2DConverter.GetMinimumDataSize(format, w, h);
                if (levelSize <= 0 || total > long.MaxValue - levelSize)
                {
                    return 0;
                }
                total += levelSize;
                if (w == 1 && h == 1)
                {
                    break;
                }
                w = Math.Max(1, w >> 1);
                h = Math.Max(1, h >> 1);
            }
            return total;
        }
    }

    public static class Texture2DArrayExtensions
    {
        public static SKBitmap? ConvertSliceToImage(this Texture2DArray texture2DArray, int sliceIndex, bool flip = true)
        {
            return new Texture2DArrayConverter(texture2DArray).ConvertSliceToImage(sliceIndex, flip);
        }

        public static List<SKBitmap> ConvertAllSlicesToImages(this Texture2DArray texture2DArray, bool flip = true)
        {
            return new Texture2DArrayConverter(texture2DArray).ConvertAllSlicesToImages(flip);
        }

        public static MemoryStream? ConvertSliceToStream(this Texture2DArray texture2DArray, int sliceIndex, ImageFormat imageFormat, bool flip = true)
        {
            using var image = texture2DArray.ConvertSliceToImage(sliceIndex, flip);
            return image?.ConvertToStream(imageFormat);
        }
    }
}
