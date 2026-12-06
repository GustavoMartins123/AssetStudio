using System;
using System.Runtime.InteropServices;

namespace Texture2DDecoder
{
    public static unsafe partial class TextureDecoder
    {
        public const int MaxDimension = 65536;
        public const int MinCrunchHeaderSize = 62;
        public const uint MaxCrunchMipLevels = 32;

        static TextureDecoder()
        {
            DllLoader.PreloadDll(T2DDll.DllName);
        }

        private static bool TryComputeRequiredOutputBytes(int width, int height, out long requiredImageSize)
        {
            requiredImageSize = 0;
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            {
                return false;
            }

            try
            {
                checked
                {
                    requiredImageSize = (long)width * height * 4L;
                }
            }
            catch (OverflowException)
            {
                return false;
            }

            return requiredImageSize > 0 && requiredImageSize <= int.MaxValue;
        }

        private static bool ValidateBuffers(
            ReadOnlySpan<byte> data,
            int width,
            int height,
            Span<byte> image,
            bool hasValidMinDataSize,
            long minDataSize)
        {
            if (!hasValidMinDataSize || minDataSize <= 0 || minDataSize > int.MaxValue)
            {
                return false;
            }

            if (!TryComputeRequiredOutputBytes(width, height, out long requiredImageSize))
            {
                return false;
            }

            return data.Length >= minDataSize && image.Length >= requiredImageSize;
        }

        private static bool TryComputeBlock4x4DataSize(int width, int height, int bytesPerBlock, out long minDataSize)
        {
            minDataSize = 0;
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension || bytesPerBlock <= 0)
            {
                return false;
            }

            try
            {
                checked
                {
                    long blocksX = ((long)width + 3L) / 4L;
                    long blocksY = ((long)height + 3L) / 4L;
                    minDataSize = blocksX * blocksY * bytesPerBlock;
                }
            }
            catch (OverflowException)
            {
                return false;
            }

            return minDataSize > 0 && minDataSize <= int.MaxValue;
        }

        private static bool TryComputePvrtcDataSize(int width, int height, bool is2bpp, out long minDataSize)
        {
            minDataSize = 0;
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            {
                return false;
            }

            try
            {
                checked
                {
                    long blocksX = is2bpp ? ((long)width + 7L) / 8L : ((long)width + 3L) / 4L;
                    long blocksY = ((long)height + 3L) / 4L;
                    if (blocksX <= 0 || blocksY <= 0
                        || (blocksX & (blocksX - 1L)) != 0
                        || (blocksY & (blocksY - 1L)) != 0)
                    {
                        return false;
                    }

                    minDataSize = blocksX * blocksY * 8L;
                }
            }
            catch (OverflowException)
            {
                return false;
            }

            return minDataSize > 0 && minDataSize <= int.MaxValue;
        }

        private static bool TryComputeAstcDataSize(int width, int height, int blockWidth, int blockHeight, out long minDataSize)
        {
            minDataSize = 0;
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension
                || blockWidth < 2 || blockHeight < 2 || blockWidth > 12 || blockHeight > 12)
            {
                return false;
            }

            try
            {
                checked
                {
                    if ((long)blockWidth * blockHeight > 144L)
                    {
                        return false;
                    }

                    long blocksX = ((long)width + blockWidth - 1L) / blockWidth;
                    long blocksY = ((long)height + blockHeight - 1L) / blockHeight;
                    minDataSize = blocksX * blocksY * 16L;
                }
            }
            catch (OverflowException)
            {
                return false;
            }

            return minDataSize > 0 && minDataSize <= int.MaxValue;
        }

        private static bool ValidateBlock4x4(ReadOnlySpan<byte> data, int width, int height, Span<byte> image, int bytesPerBlock)
        {
            bool validSize = TryComputeBlock4x4DataSize(width, height, bytesPerBlock, out long minDataSize);
            return ValidateBuffers(data, width, height, image, validSize, minDataSize);
        }

        public static bool DecodeDXT1(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeDXT1(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeDXT1(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeDXT1(pData, width, height, pImage);
            }
        }

        public static bool DecodeDXT3(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeDXT3(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeDXT3(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeDXT3(pData, width, height, pImage);
            }
        }

        public static bool DecodeDXT5(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeDXT5(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeDXT5(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeDXT5(pData, width, height, pImage);
            }
        }

        public static bool DecodePVRTC(byte[] data, int width, int height, byte[] image, bool is2bpp)
        {
            if (data == null || image == null)
                return false;
            return DecodePVRTC(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image), is2bpp);
        }

        public static bool DecodePVRTC(ReadOnlySpan<byte> data, int width, int height, Span<byte> image, bool is2bpp)
        {
            bool validSize = TryComputePvrtcDataSize(width, height, is2bpp, out long minDataSize);
            if (!ValidateBuffers(data, width, height, image, validSize, minDataSize))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodePVRTC(pData, width, height, pImage, is2bpp);
            }
        }

        public static bool DecodeETC1(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeETC1(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeETC1(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeETC1(pData, width, height, pImage);
            }
        }

        public static bool DecodeETC2(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeETC2(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeETC2(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeETC2(pData, width, height, pImage);
            }
        }

        public static bool DecodeETC2A1(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeETC2A1(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeETC2A1(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeETC2A1(pData, width, height, pImage);
            }
        }

        public static bool DecodeETC2A8(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeETC2A8(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeETC2A8(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeETC2A8(pData, width, height, pImage);
            }
        }

        public static bool DecodeEACR(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeEACR(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeEACR(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeEACR(pData, width, height, pImage);
            }
        }

        public static bool DecodeEACRSigned(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeEACRSigned(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeEACRSigned(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeEACRSigned(pData, width, height, pImage);
            }
        }

        public static bool DecodeEACRG(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeEACRG(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeEACRG(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeEACRG(pData, width, height, pImage);
            }
        }

        public static bool DecodeEACRGSigned(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeEACRGSigned(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeEACRGSigned(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeEACRGSigned(pData, width, height, pImage);
            }
        }

        public static bool DecodeBC4(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeBC4(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeBC4(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeBC4(pData, width, height, pImage);
            }
        }

        public static bool DecodeBC5(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeBC5(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeBC5(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeBC5(pData, width, height, pImage);
            }
        }

        public static bool DecodeBC6(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeBC6(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeBC6(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeBC6(pData, width, height, pImage);
            }
        }

        public static bool DecodeBC7(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeBC7(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeBC7(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeBC7(pData, width, height, pImage);
            }
        }

        public static bool DecodeATCRGB4(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeATCRGB4(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeATCRGB4(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 8))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeATCRGB4(pData, width, height, pImage);
            }
        }

        public static bool DecodeATCRGBA8(byte[] data, int width, int height, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeATCRGBA8(new ReadOnlySpan<byte>(data), width, height, new Span<byte>(image));
        }

        public static bool DecodeATCRGBA8(ReadOnlySpan<byte> data, int width, int height, Span<byte> image)
        {
            if (!ValidateBlock4x4(data, width, height, image, 16))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeATCRGBA8(pData, width, height, pImage);
            }
        }

        public static bool DecodeASTC(byte[] data, int width, int height, int blockWidth, int blockHeight, byte[] image)
        {
            if (data == null || image == null)
                return false;
            return DecodeASTC(new ReadOnlySpan<byte>(data), width, height, blockWidth, blockHeight, new Span<byte>(image));
        }

        public static bool DecodeASTC(ReadOnlySpan<byte> data, int width, int height, int blockWidth, int blockHeight, Span<byte> image)
        {
            bool validSize = TryComputeAstcDataSize(width, height, blockWidth, blockHeight, out long minDataSize);
            if (!ValidateBuffers(data, width, height, image, validSize, minDataSize))
                return false;
            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            fixed (byte* pImage = &MemoryMarshal.GetReference(image))
            {
                return DecodeASTC(pData, width, height, blockWidth, blockHeight, pImage);
            }
        }

        public static byte[]? UnpackCrunch(byte[]? data)
        {
            if (data == null || data.Length < MinCrunchHeaderSize)
            {
                return null;
            }

            return UnpackCrunch(new ReadOnlySpan<byte>(data));
        }

        public static byte[]? UnpackCrunch(ReadOnlySpan<byte> data) => UnpackCrunch(data, mipLevel: null);

        public static byte[]? UnpackCrunchMip(byte[]? data, uint mipLevel)
        {
            if (data == null || data.Length < MinCrunchHeaderSize)
            {
                return null;
            }

            return UnpackCrunch(new ReadOnlySpan<byte>(data), mipLevel);
        }

        public static byte[]? UnpackCrunchMip(ReadOnlySpan<byte> data, uint mipLevel) => UnpackCrunch(data, mipLevel);

        private static byte[]? UnpackCrunch(ReadOnlySpan<byte> data, uint? mipLevel)
        {
            if (data.Length < MinCrunchHeaderSize)
            {
                return null;
            }

            if (mipLevel is uint requestedLevel && requestedLevel >= MaxCrunchMipLevels)
            {
                return null;
            }

            void* pBuffer;
            uint bufferSize;

            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            {
                if (mipLevel is uint level)
                {
                    UnpackCrunchLevel(pData, (uint)data.Length, level, out pBuffer, out bufferSize);
                }
                else
                {
                    UnpackCrunch(pData, (uint)data.Length, out pBuffer, out bufferSize);
                }
            }

            if (pBuffer == null)
            {
                return null;
            }

            try
            {
                if (bufferSize == 0 || bufferSize > (uint)Array.MaxLength)
                {
                    return null;
                }

                var result = new byte[bufferSize];
                Marshal.Copy(new IntPtr(pBuffer), result, 0, (int)bufferSize);
                return result;
            }
            finally
            {
                DisposeBuffer(ref pBuffer);
            }
        }

        public static byte[]? UnpackUnityCrunch(byte[]? data)
        {
            if (data == null || data.Length < MinCrunchHeaderSize)
            {
                return null;
            }

            return UnpackUnityCrunch(new ReadOnlySpan<byte>(data));
        }

        public static byte[]? UnpackUnityCrunch(ReadOnlySpan<byte> data)
        {
            if (data.Length < MinCrunchHeaderSize)
            {
                return null;
            }

            void* pBuffer;
            uint bufferSize;

            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            {
                UnpackUnityCrunch(pData, (uint)data.Length, out pBuffer, out bufferSize);
            }

            if (pBuffer == null)
            {
                return null;
            }

            try
            {
                if (bufferSize == 0 || bufferSize > (uint)Array.MaxLength)
                {
                    return null;
                }

                var result = new byte[bufferSize];
                Marshal.Copy(new IntPtr(pBuffer), result, 0, (int)bufferSize);
                return result;
            }
            finally
            {
                DisposeBuffer(ref pBuffer);
            }
        }
    }
}
