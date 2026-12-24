using SkiaSharp;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AssetStudio
{
    public static class ImageExtensions
    {
        private static readonly SKBitmapReleaseDelegate s_pinnedHandleReleaseDelegate = static (_, context) =>
        {
            if (context is GCHandle handle && handle.IsAllocated)
            {
                handle.Free();
            }
        };

        private static readonly SKDataReleaseDelegate s_pinnedDataReleaseDelegate = static (_, context) =>
        {
            if (context is GCHandle handle && handle.IsAllocated)
            {
                handle.Free();
            }
        };
        public static Span<byte> GetWritablePixelSpan(this SKBitmap? bitmap)
        {
            if (bitmap == null)
            {
                return Span<byte>.Empty;
            }

            var ptr = bitmap.GetPixels();
            var byteCount = bitmap.ByteCount;
            if (ptr == IntPtr.Zero || byteCount <= 0)
            {
                return Span<byte>.Empty;
            }

            unsafe
            {
                return new Span<byte>((void*)ptr, byteCount);
            }
        }

        public static SKBitmap CreateBgraUnpremulBitmap(ReadOnlySpan<byte> bgraPixels, int width, int height, bool flipVertical = false)
        {
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height), "Bitmap dimensions must be positive.");
            }

            long requiredBytes = (long)width * height * 4L;
            if (requiredBytes > int.MaxValue || bgraPixels.Length < requiredBytes)
            {
                throw new ArgumentException($"Pixel buffer length ({bgraPixels.Length}) is smaller than required ({requiredBytes}) for {width}x{height} BGRA32.");
            }

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            SkiaGraphicsLifecycle.MarkUsed();
            var bitmap = new SKBitmap(info);
            try
            {
                var dst = bitmap.GetWritablePixelSpan();
                int srcRowBytes = width * 4;
                int dstRowBytes = bitmap.RowBytes;
                if (!flipVertical && dstRowBytes == srcRowBytes)
                {
                    bgraPixels.Slice(0, (int)requiredBytes).CopyTo(dst);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        int srcY = flipVertical ? (height - 1 - y) : y;
                        bgraPixels.Slice(srcY * srcRowBytes, srcRowBytes).CopyTo(dst.Slice(y * dstRowBytes, srcRowBytes));
                    }
                }
                GC.KeepAlive(bitmap);
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        internal static SKBitmap WrapBgraUnpremulBitmap(byte[] bgraPixels, int width, int height)
        {
            if (bgraPixels == null) throw new ArgumentNullException(nameof(bgraPixels));
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height), "Bitmap dimensions must be positive.");
            }

            long requiredBytes = (long)width * height * 4L;
            if (requiredBytes > int.MaxValue || bgraPixels.Length < requiredBytes)
            {
                throw new ArgumentException($"Pixel buffer length ({bgraPixels.Length}) is smaller than required ({requiredBytes}) for {width}x{height} BGRA32.");
            }

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            SkiaGraphicsLifecycle.MarkUsed();
            var bitmap = new SKBitmap();
            var handle = GCHandle.Alloc(bgraPixels, GCHandleType.Pinned);
            try
            {
                if (bitmap.InstallPixels(info, handle.AddrOfPinnedObject(), width * 4, s_pinnedHandleReleaseDelegate, handle))
                {
                    return bitmap;
                }

                handle.Free();
                bitmap.Dispose();
            }
            catch
            {
                if (handle.IsAllocated)
                {
                    handle.Free();
                }
                bitmap.Dispose();
                throw;
            }

            return CreateBgraUnpremulBitmap(bgraPixels.AsSpan(0, (int)requiredBytes), width, height, flipVertical: false);
        }

        public static SKBitmap? DecodeBgraUnpremul(byte[]? data)
        {
            if (data == null || data.Length == 0)
            {
                return null;
            }

            SKData? skData = null;
            SKCodec? codec = null;
            MemoryStream? fallbackStream = null;
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            bool ownershipTransferred = false;
            try
            {
                skData = SKData.Create(handle.AddrOfPinnedObject(), data.Length, s_pinnedDataReleaseDelegate, handle);
                if (skData != null)
                {
                    ownershipTransferred = true;
                }
            }
            finally
            {
                if (!ownershipTransferred && handle.IsAllocated)
                {
                    handle.Free();
                }
            }

            try
            {
                if (skData != null)
                {
                    codec = SKCodec.Create(skData);
                }
                else
                {
                    fallbackStream = new MemoryStream(data, writable: false);
                    codec = SKCodec.Create(fallbackStream);
                }

                if (codec == null)
                {
                    return null;
                }

                var srcInfo = codec.Info;
                if (srcInfo.Width <= 0 || srcInfo.Height <= 0)
                {
                    return null;
                }

                var dstInfo = new SKImageInfo(srcInfo.Width, srcInfo.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                SkiaGraphicsLifecycle.MarkUsed();
                var bitmap = new SKBitmap(dstInfo);
                try
                {
                    var result = codec.GetPixels(dstInfo, bitmap.GetPixels());
                    if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                    {
                        bitmap.Dispose();
                        return null;
                    }
                    return bitmap;
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
            }
            finally
            {
                codec?.Dispose();
                skData?.Dispose();
                fallbackStream?.Dispose();
            }
        }

        public static void FlipVerticalInPlace(this SKBitmap? bitmap)
        {
            if (bitmap == null || bitmap.Height <= 1)
            {
                return;
            }

            int width = bitmap.Width;
            int height = bitmap.Height;
            int rowLength = width * bitmap.BytesPerPixel;
            int rowBytes = bitmap.RowBytes;
            if (rowLength <= 0 || rowBytes < rowLength)
            {
                return;
            }

            var pixels = bitmap.GetWritablePixelSpan();
            if (pixels.IsEmpty)
            {
                return;
            }

            FlipVerticalInPlace(pixels, rowBytes, rowLength, height);
            GC.KeepAlive(bitmap);
        }

        /// <summary>
        /// Flips an image pixel buffer vertically in-place using SIMD register swaps with zero heap allocations.
        /// </summary>
        public static void FlipVerticalInPlace(Span<byte> pixels, int rowBytes, int rowLength, int height)
        {
            if (height <= 1 || rowLength <= 0 || rowBytes < rowLength)
            {
                return;
            }

            long requiredSpanLength = (long)(height - 1) * rowBytes + rowLength;
            if (pixels.Length < requiredSpanLength)
            {
                throw new ArgumentException($"Pixel span length ({pixels.Length}) is smaller than required ({requiredSpanLength}).", nameof(pixels));
            }

            ref byte baseRef = ref MemoryMarshal.GetReference(pixels);
            int halfHeight = height / 2;
            nuint uRowLength = (nuint)rowLength;

            for (int y = 0; y < halfHeight; y++)
            {
                ref byte topRef = ref Unsafe.Add(ref baseRef, (nint)y * rowBytes);
                ref byte bottomRef = ref Unsafe.Add(ref baseRef, (nint)(height - 1 - y) * rowBytes);
                SwapRows(ref topRef, ref bottomRef, uRowLength);
            }
        }

        private static void SwapRows(ref byte topRef, ref byte bottomRef, nuint byteLength)
        {
            nuint i = 0;

            if (Vector512.IsHardwareAccelerated && byteLength >= 64)
            {
                nuint limit = byteLength - 64;
                for (; i <= limit; i += 64)
                {
                    var top = Vector512.LoadUnsafe(ref topRef, i);
                    var bottom = Vector512.LoadUnsafe(ref bottomRef, i);
                    bottom.StoreUnsafe(ref topRef, i);
                    top.StoreUnsafe(ref bottomRef, i);
                }
            }

            if (Vector256.IsHardwareAccelerated && byteLength - i >= 32)
            {
                nuint limit = byteLength - 32;
                for (; i <= limit; i += 32)
                {
                    var top = Vector256.LoadUnsafe(ref topRef, i);
                    var bottom = Vector256.LoadUnsafe(ref bottomRef, i);
                    bottom.StoreUnsafe(ref topRef, i);
                    top.StoreUnsafe(ref bottomRef, i);
                }
            }

            if (Vector128.IsHardwareAccelerated && byteLength - i >= 16)
            {
                nuint limit = byteLength - 16;
                for (; i <= limit; i += 16)
                {
                    var top = Vector128.LoadUnsafe(ref topRef, i);
                    var bottom = Vector128.LoadUnsafe(ref bottomRef, i);
                    bottom.StoreUnsafe(ref topRef, i);
                    top.StoreUnsafe(ref bottomRef, i);
                }
            }

            if (byteLength - i >= 8)
            {
                nuint limit = byteLength - 8;
                for (; i <= limit; i += 8)
                {
                    ulong top = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref topRef, i));
                    ulong bottom = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bottomRef, i));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref topRef, i), bottom);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref bottomRef, i), top);
                }
            }

            for (; i < byteLength; i++)
            {
                byte top = Unsafe.Add(ref topRef, i);
                Unsafe.Add(ref topRef, i) = Unsafe.Add(ref bottomRef, i);
                Unsafe.Add(ref bottomRef, i) = top;
            }
        }

        public static void CopyBgraPixelsTo(this SKBitmap bitmap, byte[] destination)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            if (destination == null) throw new ArgumentNullException(nameof(destination));

            int width = bitmap.Width;
            int height = bitmap.Height;
            int expectedBytes = checked(width * height * 4);
            if (destination.Length < expectedBytes)
            {
                throw new ArgumentException("Destination buffer is too small.", nameof(destination));
            }

            SKBitmap source = bitmap;
            SKBitmap? converted = null;
            try
            {
                if (bitmap.ColorType != SKColorType.Bgra8888)
                {
                    SkiaGraphicsLifecycle.MarkUsed();
                    converted = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                    if (!bitmap.CopyTo(converted, SKColorType.Bgra8888))
                    {
                        throw new InvalidOperationException($"Failed to convert bitmap from {bitmap.ColorType} to Bgra8888.");
                    }
                    source = converted;
                }

                var srcSpan = source.GetPixelSpan();
                int srcRowBytes = source.RowBytes;
                int dstRowBytes = width * 4;
                if (srcRowBytes == dstRowBytes)
                {
                    srcSpan.Slice(0, expectedBytes).CopyTo(destination);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        srcSpan.Slice(y * srcRowBytes, dstRowBytes).CopyTo(destination.AsSpan(y * dstRowBytes, dstRowBytes));
                    }
                }
                GC.KeepAlive(source);
            }
            finally
            {
                converted?.Dispose();
            }
        }

        public static string GetFileExtension(this ImageFormat imageFormat)
        {
            return imageFormat switch
            {
                ImageFormat.Jpeg => ".jpeg",
                ImageFormat.Png => ".png",
                ImageFormat.Bmp => ".bmp",
                ImageFormat.Tga => ".tga",
                ImageFormat.Webp => ".webp",
                _ => throw new ArgumentOutOfRangeException(nameof(imageFormat), imageFormat, "Unsupported image format.")
            };
        }

        public static void WriteToStream(this SKBitmap image, Stream stream, ImageFormat imageFormat)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            switch (imageFormat)
            {
                case ImageFormat.Jpeg:
                    WriteJpeg(image, stream);
                    break;
                case ImageFormat.Png:
                    WritePng(image, stream);
                    break;
                case ImageFormat.Bmp:
                    WriteBmp32(image, stream);
                    break;
                case ImageFormat.Tga:
                    WriteTga32(image, stream);
                    break;
                case ImageFormat.Webp:
                    WriteWebp(image, stream);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(imageFormat), imageFormat, "Unsupported image format.");
            }
        }

        public static void WriteToStream(this SKBitmap image, Stream stream, ImageFormat imageFormat, int webpQuality, bool webpLossless)
        {
            if (imageFormat != ImageFormat.Webp)
            {
                image.WriteToStream(stream, imageFormat);
                return;
            }

            if (image == null) throw new ArgumentNullException(nameof(image));
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            WriteWebp(image, stream, webpQuality, webpLossless);
        }

        public static MemoryStream ConvertToStream(this SKBitmap image, ImageFormat imageFormat)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            var stream = new MemoryStream(EstimateInitialStreamCapacity(image, imageFormat));
            image.WriteToStream(stream, imageFormat);
            return stream;
        }

        public static MemoryStream ConvertToStream(this SKBitmap image, ImageFormat imageFormat, int webpQuality, bool webpLossless = false)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            var stream = new MemoryStream(EstimateInitialStreamCapacity(image, imageFormat));
            if (imageFormat == ImageFormat.Webp)
            {
                WriteWebp(image, stream, webpQuality, webpLossless);
            }
            else
            {
                image.WriteToStream(stream, imageFormat);
            }
            return stream;
        }

        private static int EstimateInitialStreamCapacity(SKBitmap image, ImageFormat imageFormat)
        {
            long pixelCount = (long)Math.Max(0, image.Width) * Math.Max(0, image.Height);
            return imageFormat switch
            {
                ImageFormat.Bmp => pixelCount > 0 && 54L + pixelCount * 4L <= int.MaxValue ? (int)(54L + pixelCount * 4L) : 4096,
                ImageFormat.Tga => pixelCount > 0 && 18L + pixelCount * 4L <= int.MaxValue ? (int)(18L + pixelCount * 4L) : 4096,
                _ => (int)Math.Clamp(pixelCount, 4096L, 64L * 1024L)
            };
        }

        private static void WriteWebp(SKBitmap image, Stream stream, int quality = 90, bool lossless = false)
        {
            int clampedQuality = Math.Clamp(quality, 0, 100);
            SKBitmap source = image;
            SKBitmap? converted = null;
            try
            {
                if (image.ColorType != SKColorType.Bgra8888 && image.ColorType != SKColorType.Rgba8888)
                {
                    SkiaGraphicsLifecycle.MarkUsed();
                    converted = new SKBitmap(new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                    if (!image.CopyTo(converted, SKColorType.Bgra8888))
                    {
                        throw new InvalidOperationException($"Failed to convert bitmap from {image.ColorType} to Bgra8888 for WebP encoding.");
                    }
                    source = converted;
                }

                using var pixmap = source.PeekPixels();
                if (pixmap == null)
                {
                    throw new InvalidOperationException("Failed to access bitmap pixels for WebP encoding.");
                }

                var compression = lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy;
                using var wstream = new SKManagedWStream(stream);
                if (!pixmap.Encode(wstream, new SKWebpEncoderOptions(compression, clampedQuality)))
                {
                    throw new InvalidOperationException("Failed to encode bitmap as WebP.");
                }

                wstream.Flush();
                GC.KeepAlive(source);
            }
            finally
            {
                converted?.Dispose();
            }
        }

        public static byte[]? EncodeFastPng(this SKBitmap? bitmap)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return null;
            }

            using var pixmap = bitmap.PeekPixels();
            if (pixmap == null)
            {
                return null;
            }

            using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, zLibLevel: 1));
            return data?.ToArray();
        }

        private static void WritePng(SKBitmap image, Stream stream)
        {
            using var pixmap = image.PeekPixels();
            if (pixmap == null)
            {
                throw new InvalidOperationException("Failed to access bitmap pixels for PNG encoding.");
            }

            using var wstream = new SKManagedWStream(stream);
            if (!pixmap.Encode(wstream, new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, zLibLevel: 1)))
            {
                throw new InvalidOperationException("Failed to encode bitmap as PNG.");
            }

            wstream.Flush();
            GC.KeepAlive(image);
        }

        private static void WriteJpeg(SKBitmap image, Stream stream)
        {
            using var pixmap = image.PeekPixels();
            if (pixmap == null)
            {
                throw new InvalidOperationException("Failed to access bitmap pixels for JPEG encoding.");
            }

            using var opaquePixmap = new SKPixmap(pixmap.Info.WithAlphaType(SKAlphaType.Opaque), pixmap.GetPixels(), pixmap.RowBytes);
            using var wstream = new SKManagedWStream(stream);
            if (!opaquePixmap.Encode(wstream, SKEncodedImageFormat.Jpeg, 95))
            {
                throw new InvalidOperationException("Failed to encode bitmap as JPEG.");
            }

            wstream.Flush();
            GC.KeepAlive(image);
        }

        private static void WriteBmp32(SKBitmap image, Stream stream)
        {
            int width = image.Width;
            int height = image.Height;
            if (width <= 0 || height <= 0)
            {
                throw new InvalidOperationException($"Invalid bitmap dimensions for BMP encoding: {width}x{height}.");
            }

            long imageSizeLong = (long)width * height * 4L;
            long fileSizeLong = 54L + imageSizeLong;
            if (fileSizeLong > uint.MaxValue)
            {
                throw new InvalidOperationException($"Bitmap is too large for BMP format: {width}x{height}.");
            }

            SKBitmap source = image;
            SKBitmap? converted = null;
            try
            {
                if (image.ColorType != SKColorType.Bgra8888)
                {
                    SkiaGraphicsLifecycle.MarkUsed();
                    converted = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                    if (!image.CopyTo(converted, SKColorType.Bgra8888))
                    {
                        throw new InvalidOperationException($"Failed to convert bitmap from {image.ColorType} to Bgra8888.");
                    }
                    source = converted;
                }

                Span<byte> header = stackalloc byte[54];
                header.Clear();
                header[0] = (byte)'B';
                header[1] = (byte)'M';
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(2, 4), (uint)fileSizeLong);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(10, 4), 54u);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(14, 4), 40u);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(18, 4), width);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(22, 4), height);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(26, 2), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(28, 2), 32);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(30, 4), 0u); // BI_RGB
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(34, 4), (uint)imageSizeLong);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(38, 4), 2835);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(42, 4), 2835);
                stream.Write(header);

                var pixels = source.GetPixelSpan();
                int srcRowBytes = source.RowBytes;
                int dstRowBytes = width * 4;
                const int TargetChunkBytes = 256 * 1024;
                int rowsPerChunk = Math.Clamp(TargetChunkBytes / Math.Max(1, dstRowBytes), 1, height);
                int chunkCapacity = checked(rowsPerChunk * dstRowBytes);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkCapacity);
                try
                {
                    int y = height - 1;
                    while (y >= 0)
                    {
                        int rowsInChunk = Math.Min(rowsPerChunk, y + 1);
                        int dstOffset = 0;
                        for (int r = 0; r < rowsInChunk; r++)
                        {
                            pixels.Slice((y - r) * srcRowBytes, dstRowBytes).CopyTo(buffer.AsSpan(dstOffset, dstRowBytes));
                            dstOffset += dstRowBytes;
                        }
                        stream.Write(buffer, 0, dstOffset);
                        y -= rowsInChunk;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                GC.KeepAlive(source);
            }
            finally
            {
                converted?.Dispose();
            }
        }

        private static void WriteTga32(SKBitmap image, Stream stream)
        {
            int width = image.Width;
            int height = image.Height;
            if (width <= 0 || height <= 0 || width > ushort.MaxValue || height > ushort.MaxValue)
            {
                throw new InvalidOperationException($"Invalid bitmap dimensions for TGA encoding: {width}x{height}.");
            }

            SKBitmap source = image;
            SKBitmap? converted = null;
            try
            {
                if (image.ColorType != SKColorType.Bgra8888)
                {
                    SkiaGraphicsLifecycle.MarkUsed();
                    converted = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                    if (!image.CopyTo(converted, SKColorType.Bgra8888))
                    {
                        throw new InvalidOperationException($"Failed to convert bitmap from {image.ColorType} to Bgra8888.");
                    }
                    source = converted;
                }

                Span<byte> header = stackalloc byte[18];
                header.Clear();
                header[0] = 0; // ID length
                header[1] = 0; // Color map type
                header[2] = 2; // Uncompressed true-color
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(12, 2), (ushort)width);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(14, 2), (ushort)height);
                header[16] = 32; // 32bpp BGRA
                header[17] = 0x28; // Top-left origin (0x20) + 8 alpha bits (0x08)
                stream.Write(header);

                var pixels = source.GetPixelSpan();
                int srcRowBytes = source.RowBytes;
                int dstRowBytes = width * 4;
                if (srcRowBytes == dstRowBytes)
                {
                    stream.Write(pixels.Slice(0, checked(height * dstRowBytes)));
                }
                else
                {
                    const int TargetChunkBytes = 256 * 1024;
                    int rowsPerChunk = Math.Clamp(TargetChunkBytes / Math.Max(1, dstRowBytes), 1, height);
                    int chunkCapacity = checked(rowsPerChunk * dstRowBytes);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkCapacity);
                    try
                    {
                        for (int y = 0; y < height; y += rowsPerChunk)
                        {
                            int rowsInChunk = Math.Min(rowsPerChunk, height - y);
                            int dstOffset = 0;
                            for (int r = 0; r < rowsInChunk; r++)
                            {
                                pixels.Slice((y + r) * srcRowBytes, dstRowBytes).CopyTo(buffer.AsSpan(dstOffset, dstRowBytes));
                                dstOffset += dstRowBytes;
                            }
                            stream.Write(buffer, 0, dstOffset);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
                GC.KeepAlive(source);
            }
            finally
            {
                converted?.Dispose();
            }
        }
    }
}
