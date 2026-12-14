using SkiaSharp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Texture2DDecoder;

namespace AssetStudio
{
    public sealed class Texture2DArrayConverter
    {
        private const ushort CrunchHeaderSignature = ('H' << 8) | 'x';
        private const int CrunchMinHeaderStructSize = 74;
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
            bool isCrunched = IsCrunchedFormat(Format);
            TextureFormat layoutFormat = isCrunched ? GetUncrunchedFormat(Format) : Format;
            long faceBytes = ComputeMipChainSize(layoutFormat, Width, Height, Math.Max(1, MipCount));
            bool overflow = faceBytes <= 0 || faceBytes > long.MaxValue / SliceCount;
            dataSize = overflow ? 0 : faceBytes * SliceCount;
            IsTruncated = overflow
                || image.m_ImageCount != SliceCount
                || Width != Height
                || (isCrunched ? data.LongSize < TextureDecoder.MinCrunchHeaderSize : data.Size != dataSize);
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
                if (IsCrunchedFormat(Format))
                {
                    return DecodeCrunchedSlice(sliceIndex, (int)mip0Bytes, (int)outputSize, flip);
                }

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
                if (IsCrunchedFormat(Format))
                {
                    return DecodeAllCrunchedSlices((int)mip0Bytes, (int)outputSize, flip);
                }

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

            totalBytes = data?.LongSize ?? 0;
            if (totalBytes <= 0)
            {
                return false;
            }

            if (IsCrunchedFormat(Format))
            {
                if (totalBytes < TextureDecoder.MinCrunchHeaderSize || totalBytes > int.MaxValue)
                {
                    return false;
                }

                TextureFormat uncrunched = GetUncrunchedFormat(Format);
                mip0Bytes = Texture2DConverter.GetMinimumDataSize(uncrunched, Width, Height);
                if (mip0Bytes <= 0 || mip0Bytes > int.MaxValue)
                {
                    return false;
                }

                sliceStride = mip0Bytes;
                return true;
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
            return DecodeRawSliceBytes(sliceBytes, Format, (int)outputSize, flip);
        }

        private SKBitmap? DecodeCrunchedSlice(int sliceIndex, int faceMip0Bytes, int outputSize, bool flip)
        {
            var rawPayload = data.GetData();
            if (rawPayload == null || rawPayload.Length < CrunchMinHeaderStructSize)
            {
                return null;
            }

            TextureFormat uncrunchedFormat = GetUncrunchedFormat(Format);
            if (!TryUnpackCrunchedSlice(rawPayload, sliceIndex, SliceCount, faceMip0Bytes, out var sliceBytes)
                || sliceBytes == null)
            {
                return null;
            }

            return DecodeRawSliceBytes(sliceBytes, uncrunchedFormat, outputSize, flip);
        }

        private List<SKBitmap> DecodeAllCrunchedSlices(int faceMip0Bytes, int outputSize, bool flip)
        {
            var results = new List<SKBitmap>();
            var rawPayload = data.GetData();
            if (rawPayload == null || rawPayload.Length < CrunchMinHeaderStructSize)
            {
                return results;
            }

            TextureFormat uncrunchedFormat = GetUncrunchedFormat(Format);
            if (TryUnpackMultiFaceCrunch(rawPayload, SliceCount, faceMip0Bytes, out var allFaces) && allFaces != null)
            {
                int available = Math.Min(SliceCount, allFaces.Length / faceMip0Bytes);
                results.EnsureCapacity(available);
                for (int slice = 0; slice < available; slice++)
                {
                    var sliceBytes = new byte[faceMip0Bytes];
                    Buffer.BlockCopy(allFaces, slice * faceMip0Bytes, sliceBytes, 0, faceMip0Bytes);
                    var bmp = DecodeRawSliceBytes(sliceBytes, uncrunchedFormat, outputSize, flip);
                    if (bmp != null)
                    {
                        results.Add(bmp);
                    }
                }
                return results;
            }

            int pos = 0;
            for (int slice = 0; slice < SliceCount && pos + CrunchMinHeaderStructSize <= rawPayload.Length; slice++)
            {
                if (!TryReadCrunchHeader(rawPayload.AsSpan(pos), out _, out uint crnDataSize, out _, out _, out byte faces)
                    || faces != 1
                    || crnDataSize == 0
                    || (long)pos + crnDataSize > rawPayload.Length)
                {
                    break;
                }

                var unpacked = UnpackCrunchContainer(rawPayload.AsSpan(pos, (int)crnDataSize));
                if (unpacked != null && unpacked.Length >= faceMip0Bytes)
                {
                    var bmp = DecodeRawSliceBytes(unpacked, uncrunchedFormat, outputSize, flip);
                    if (bmp != null)
                    {
                        results.Add(bmp);
                    }
                }
                pos += (int)crnDataSize;
            }

            return results;
        }

        private bool TryUnpackCrunchedSlice(
            byte[] rawPayload,
            int sliceIndex,
            int expectedSlices,
            int faceMip0Bytes,
            out byte[]? sliceBytes)
        {
            sliceBytes = null;
            if (TryUnpackMultiFaceCrunch(rawPayload, expectedSlices, faceMip0Bytes, out var allFaces) && allFaces != null)
            {
                long offset = (long)sliceIndex * faceMip0Bytes;
                if (offset < 0 || offset + faceMip0Bytes > allFaces.Length)
                {
                    return false;
                }

                sliceBytes = new byte[faceMip0Bytes];
                Buffer.BlockCopy(allFaces, (int)offset, sliceBytes, 0, faceMip0Bytes);
                return true;
            }

            int pos = 0;
            for (int i = 0; i <= sliceIndex && pos + CrunchMinHeaderStructSize <= rawPayload.Length; i++)
            {
                if (!TryReadCrunchHeader(rawPayload.AsSpan(pos), out _, out uint crnDataSize, out _, out _, out byte faces)
                    || faces != 1
                    || crnDataSize == 0
                    || (long)pos + crnDataSize > rawPayload.Length)
                {
                    return false;
                }

                if (i == sliceIndex)
                {
                    var unpacked = UnpackCrunchContainer(rawPayload.AsSpan(pos, (int)crnDataSize));
                    if (unpacked == null || unpacked.Length < faceMip0Bytes)
                    {
                        return false;
                    }
                    sliceBytes = unpacked;
                    return true;
                }

                pos += (int)crnDataSize;
            }

            return false;
        }

        /// <summary>
        /// Unpacks a multi-face Crunch container (such as a 6-face Cubemap where <c>m_faces == 6</c>).
        /// Both Unity Crunch and legacy Crunch encode all faces sequentially in level 0 without resetting
        /// block-prediction state between faces, so for standard even-block-height cubemaps rewriting the
        /// in-memory header to <c>faces = 1</c> and <c>height = faceHeight * faces</c> (with updated header CRC-16)
        /// decodes all faces identically into a contiguous <c>faces * faceMip0Bytes</c> buffer.
        /// </summary>
        private bool TryUnpackMultiFaceCrunch(
            byte[] rawPayload,
            int expectedSlices,
            int faceMip0Bytes,
            out byte[]? unpackedAllFaces)
        {
            unpackedAllFaces = null;
            if (!TryReadCrunchHeader(rawPayload, out ushort headerSize, out uint crnDataSize, out ushort crnWidth, out ushort crnHeight, out byte faces))
            {
                return false;
            }

            if (faces <= 1 || faces != expectedSlices)
            {
                return false;
            }

            if (headerSize < CrunchMinHeaderStructSize || crnDataSize < headerSize || crnDataSize > (uint)rawPayload.Length)
            {
                return false;
            }

            if (crnWidth != Width || crnHeight != Height)
            {
                return false;
            }

            int blocksY = (crnHeight + 3) >> 2;
            uint stackedHeight = (uint)crnHeight * faces;
            if ((blocksY & 1) != 0 || stackedHeight > ushort.MaxValue)
            {
                return false;
            }

            // Copy only the exact Crunch container bytes (some Unity builds pad image_data to faces * crnDataSize).
            var patched = new byte[crnDataSize];
            Buffer.BlockCopy(rawPayload, 0, patched, 0, (int)crnDataSize);
            BinaryPrimitives.WriteUInt16BigEndian(patched.AsSpan(14, 2), (ushort)stackedHeight);
            patched[17] = 1;
            ushort newHeaderCrc = ComputeCrunchCrc16(patched.AsSpan(6, headerSize - 6));
            BinaryPrimitives.WriteUInt16BigEndian(patched.AsSpan(4, 2), newHeaderCrc);

            var unpacked = UnpackCrunchContainer(patched);
            long requiredBytes = (long)faceMip0Bytes * faces;
            if (unpacked == null || unpacked.Length < requiredBytes)
            {
                return false;
            }

            unpackedAllFaces = unpacked;
            return true;
        }

        private byte[]? UnpackCrunchContainer(ReadOnlySpan<byte> container)
        {
            var version = source.version ?? Array.Empty<int>();
            bool preferUnityCrunch = (version.Length > 0 && version[0] > 2017)
                || (version.Length >= 2 && version[0] == 2017 && version[1] >= 3)
                || Format == TextureFormat.ETC_RGB4Crunched
                || Format == TextureFormat.ETC2_RGBA8Crunched;

            byte[]? result = preferUnityCrunch
                ? TextureDecoder.UnpackUnityCrunch(container)
                : TextureDecoder.UnpackCrunch(container);
            if (result != null)
            {
                return result;
            }

            if (Format is TextureFormat.DXT1Crunched or TextureFormat.DXT5Crunched)
            {
                return preferUnityCrunch
                    ? TextureDecoder.UnpackCrunch(container)
                    : TextureDecoder.UnpackUnityCrunch(container);
            }

            return null;
        }

        private static bool TryReadCrunchHeader(
            ReadOnlySpan<byte> data,
            out ushort headerSize,
            out uint dataSize,
            out ushort width,
            out ushort height,
            out byte faces)
        {
            headerSize = 0;
            dataSize = 0;
            width = 0;
            height = 0;
            faces = 0;

            if (data.Length < CrunchMinHeaderStructSize)
            {
                return false;
            }

            if (BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2)) != CrunchHeaderSignature)
            {
                return false;
            }

            headerSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
            dataSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(6, 4));
            width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
            height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(14, 2));
            faces = data[17];
            return true;
        }

        private static ushort ComputeCrunchCrc16(ReadOnlySpan<byte> data)
        {
            ushort crc = 0xFFFF;
            for (int i = 0; i < data.Length; i++)
            {
                ushort q = (ushort)(data[i] ^ (crc >> 8));
                crc = (ushort)(crc << 8);
                ushort r = (ushort)((q >> 4) ^ q);
                crc ^= r;
                r = (ushort)(r << 5);
                crc ^= r;
                r = (ushort)(r << 7);
                crc ^= r;
            }
            return (ushort)~crc;
        }

        private static bool IsCrunchedFormat(TextureFormat format) => format is
            TextureFormat.DXT1Crunched
            or TextureFormat.DXT5Crunched
            or TextureFormat.ETC_RGB4Crunched
            or TextureFormat.ETC2_RGBA8Crunched;

        private static TextureFormat GetUncrunchedFormat(TextureFormat format) => format switch
        {
            TextureFormat.DXT1Crunched => TextureFormat.DXT1,
            TextureFormat.DXT5Crunched => TextureFormat.DXT5,
            TextureFormat.ETC_RGB4Crunched => TextureFormat.ETC_RGB4,
            TextureFormat.ETC2_RGBA8Crunched => TextureFormat.ETC2_RGBA8,
            _ => format
        };

        private SKBitmap? DecodeRawSliceBytes(byte[] sliceBytes, TextureFormat decodeFormat, int outputSize, bool flip)
        {
            var sliceReader = new ResourceReader(sliceBytes);
            var converter = new Texture2DConverter(
                sliceReader,
                Width,
                Height,
                decodeFormat,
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
                if (bitmap.RowBytes == expectedRowBytes && dstSpan.Length >= outputSize)
                {
                    var pixelSpan = dstSpan.Slice(0, outputSize);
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
                var pixels = new byte[outputSize];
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
