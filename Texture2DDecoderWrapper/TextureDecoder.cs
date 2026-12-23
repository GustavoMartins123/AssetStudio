using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Texture2DDecoder
{
    public static unsafe partial class TextureDecoder
    {
        public const int MaxDimension = 65536;
        public const int MinCrunchHeaderSize = 62;
        public const uint MaxCrunchMipLevels = 32;
        private const int CrnHeaderStructSize = 74;
        private const ushort CrnHeaderSignature = ('H' << 8) | 'x';
        private const ushort CrnHeaderFlagSegmented = 1;
        private const int CrnLevelOffsetsStart = 70;
        private static readonly ushort[] CrunchCrc16Table = BuildCrunchCrc16Table();

        public enum TextureSimdLevel
        {
            Scalar = 0,
            Sse2 = 1,
            Sse41 = 2,
            Avx2 = 3,
            Avx512 = 4,
            Neon = 5
        }

        static TextureDecoder()
        {
            DllLoader.PreloadDll(T2DDll.DllName);
        }

        public static string? LoadedNativeLibraryPath => DllLoader.LoadedLibraryPath;

        public static TextureSimdLevel GetActiveSimdLevel()
        {
            try
            {
                int level = GetActiveSimdLevelNative();
                if (level >= (int)TextureSimdLevel.Scalar && level <= (int)TextureSimdLevel.Neon)
                {
                    return (TextureSimdLevel)level;
                }
            }
            catch (EntryPointNotFoundException)
            {
            }

            return TextureSimdLevel.Scalar;
        }

        public static void SetSimdLevelOverride(int level)
        {
            try
            {
                SetSimdLevelOverrideNative(level);
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        private static bool TryComputeRequiredOutputBytes(int width, int height, out long requiredImageSize)
        {
            requiredImageSize = 0;
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            {
                return false;
            }

            if ((long)width > (int.MaxValue / 4L) / height)
            {
                return false;
            }

            requiredImageSize = (long)width * height * 4L;
            return requiredImageSize > 0;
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

            long blocksX = ((long)width + 3L) / 4L;
            long blocksY = ((long)height + 3L) / 4L;
            long maxBlocks = int.MaxValue / bytesPerBlock;
            if (blocksX > maxBlocks / blocksY)
            {
                return false;
            }

            minDataSize = blocksX * blocksY * bytesPerBlock;
            return minDataSize > 0;
        }

        private static bool TryComputePvrtcDataSize(int width, int height, bool is2bpp, out long minDataSize)
        {
            minDataSize = 0;
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            {
                return false;
            }

            long blocksX = is2bpp ? ((long)width + 7L) / 8L : ((long)width + 3L) / 4L;
            long blocksY = ((long)height + 3L) / 4L;
            if (blocksX <= 0 || blocksY <= 0
                || (blocksX & (blocksX - 1L)) != 0
                || (blocksY & (blocksY - 1L)) != 0)
            {
                return false;
            }

            if (blocksX > (int.MaxValue / 8L) / blocksY)
            {
                return false;
            }

            minDataSize = blocksX * blocksY * 8L;
            return minDataSize > 0;
        }

        private static bool TryComputeAstcDataSize(int width, int height, int blockWidth, int blockHeight, out long minDataSize)
        {
            minDataSize = 0;
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension
                || blockWidth < 2 || blockHeight < 2 || blockWidth > 12 || blockHeight > 12)
            {
                return false;
            }

            if (blockWidth * blockHeight > 144)
            {
                return false;
            }

            long blocksX = ((long)width + blockWidth - 1L) / blockWidth;
            long blocksY = ((long)height + blockHeight - 1L) / blockHeight;
            if (blocksX > (int.MaxValue / 16L) / blocksY)
            {
                return false;
            }

            minDataSize = blocksX * blocksY * 16L;
            return minDataSize > 0;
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
                return DecodeDXT1(pData, width, height, pImage) != 0;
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
                return DecodeDXT3(pData, width, height, pImage) != 0;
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
                return DecodeDXT5(pData, width, height, pImage) != 0;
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
                return DecodePVRTC(pData, width, height, pImage, is2bpp ? 1 : 0) != 0;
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
                return DecodeETC1(pData, width, height, pImage) != 0;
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
                return DecodeETC2(pData, width, height, pImage) != 0;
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
                return DecodeETC2A1(pData, width, height, pImage) != 0;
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
                return DecodeETC2A8(pData, width, height, pImage) != 0;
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
                return DecodeEACR(pData, width, height, pImage) != 0;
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
                return DecodeEACRSigned(pData, width, height, pImage) != 0;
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
                return DecodeEACRG(pData, width, height, pImage) != 0;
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
                return DecodeEACRGSigned(pData, width, height, pImage) != 0;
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
                return DecodeBC4(pData, width, height, pImage) != 0;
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
                return DecodeBC5(pData, width, height, pImage) != 0;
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
                return DecodeBC6(pData, width, height, pImage) != 0;
            }
        }

        public static bool DecodeBC6Float(ReadOnlySpan<byte> data, int width, int height, Span<float> rgbaFloatOutput, bool isSigned = false)
        {
            if (!TryComputeBlock4x4DataSize(width, height, 16, out long minDataSize)
                || data.Length < minDataSize)
            {
                return false;
            }

            if ((long)width > (int.MaxValue / 4L) / height)
            {
                return false;
            }

            long requiredFloats = (long)width * height * 4L;
            if (requiredFloats <= 0 || rgbaFloatOutput.Length < requiredFloats)
            {
                return false;
            }

            try
            {
                fixed (byte* pData = &MemoryMarshal.GetReference(data))
                fixed (float* pOut = &MemoryMarshal.GetReference(rgbaFloatOutput))
                {
                    return DecodeBC6Float(pData, width, height, pOut, isSigned ? 1 : 0) != 0;
                }
            }
            catch (EntryPointNotFoundException)
            {
                return false;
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
                return DecodeBC7(pData, width, height, pImage) != 0;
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
                return DecodeATCRGB4(pData, width, height, pImage) != 0;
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
                return DecodeATCRGBA8(pData, width, height, pImage) != 0;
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
                return DecodeASTC(pData, width, height, blockWidth, blockHeight, pImage) != 0;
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

        private static uint ReadUInt24BigEndian(ReadOnlySpan<byte> span)
        {
            return ((uint)span[0] << 16) | ((uint)span[1] << 8) | span[2];
        }

        private static ushort[] BuildCrunchCrc16Table()
        {
            var table = new ushort[256];
            for (int i = 0; i < 256; i++)
            {
                ushort r = (ushort)((i >> 4) ^ i);
                ushort v = r;
                r = (ushort)(r << 5);
                v ^= r;
                r = (ushort)(r << 7);
                v ^= r;
                table[i] = v;
            }
            return table;
        }

        private static ushort ComputeCrunchCrc16(ReadOnlySpan<byte> data)
        {
            ushort crc = 0xFFFF;
            ushort[] table = CrunchCrc16Table;
            for (int i = 0; i < data.Length; i++)
            {
                crc = (ushort)((crc << 8) ^ table[data[i] ^ (crc >> 8)]);
            }
            return (ushort)~crc;
        }

        private static uint ComputeMaxMipLevels(uint width, uint height)
        {
            uint maxDim = width >= height ? width : height;
            uint levels = 1;
            while (maxDim > 1u)
            {
                maxDim >>= 1;
                levels++;
            }
            return levels;
        }

        private static bool IsValidCrunchPalette(
            ReadOnlySpan<byte> paletteBytes,
            uint headerSize,
            uint dataSize,
            bool required,
            out ushort count)
        {
            uint ofs = ReadUInt24BigEndian(paletteBytes.Slice(0, 3));
            uint size = ReadUInt24BigEndian(paletteBytes.Slice(3, 3));
            count = BinaryPrimitives.ReadUInt16BigEndian(paletteBytes.Slice(6, 2));

            if (count == 0 && size == 0)
            {
                return !required;
            }

            if (count == 0 || size == 0)
            {
                return false;
            }

            return ofs >= headerSize && (ulong)ofs + size <= dataSize;
        }

        private static bool TryValidateCrunchHeader(ReadOnlySpan<byte> data, uint mipLevel, bool isUnityCrunch)
            => TryValidateCrunchHeader(data, mipLevel, isUnityCrunch, out _);

        private static bool TryValidateCrunchHeader(ReadOnlySpan<byte> data, uint mipLevel, bool isUnityCrunch, out int requiredLevelBytes)
        {
            requiredLevelBytes = 0;
            if (data.Length < CrnHeaderStructSize || mipLevel >= MaxCrunchMipLevels)
            {
                return false;
            }

            ushort sig = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(0, 2));
            if (sig != CrnHeaderSignature)
            {
                return false;
            }

            ushort headerSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
            ushort headerCrc16 = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
            uint dataSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(6, 4));
            ushort dataCrc16 = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(10, 2));
            ushort width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
            ushort height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(14, 2));
            byte levels = data[16];
            byte faces = data[17];
            byte format = data[18];
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(19, 2));

            if (headerSize < CrnHeaderStructSize
                || headerSize > data.Length
                || dataSize < headerSize
                || dataSize > (uint)data.Length)
            {
                return false;
            }

            if (width == 0 || height == 0 || faces != 1 || (flags & CrnHeaderFlagSegmented) != 0)
            {
                return false;
            }

            uint maxMips = ComputeMaxMipLevels(width, height);
            if (levels == 0 || levels > MaxCrunchMipLevels || levels > maxMips || mipLevel >= levels)
            {
                return false;
            }

            if ((uint)headerSize < (uint)(CrnLevelOffsetsStart + levels * 4))
            {
                return false;
            }

            bool formatValid;
            bool requiresColorPalette;
            bool requiresAlphaPalette;
            ulong bytesPerBlock;

            if (isUnityCrunch)
            {
                switch (format)
                {
                    case 0:  // cCRNFmtDXT1
                    case 10: // cCRNFmtETC1
                    case 11: // cCRNFmtETC2
                    case 13: // cCRNFmtETC1S
                        formatValid = true;
                        requiresColorPalette = true;
                        requiresAlphaPalette = false;
                        bytesPerBlock = 8UL;
                        break;
                    case 2:  // cCRNFmtDXT5
                    case 3:  // cCRNFmtDXT5_CCxY
                    case 4:  // cCRNFmtDXT5_xGxR
                    case 5:  // cCRNFmtDXT5_xGBR
                    case 6:  // cCRNFmtDXT5_AGBR
                    case 12: // cCRNFmtETC2A
                    case 14: // cCRNFmtETC2AS
                        formatValid = true;
                        requiresColorPalette = true;
                        requiresAlphaPalette = true;
                        bytesPerBlock = 16UL;
                        break;
                    case 7: // cCRNFmtDXN_XY
                    case 8: // cCRNFmtDXN_YX
                        formatValid = true;
                        requiresColorPalette = false;
                        requiresAlphaPalette = true;
                        bytesPerBlock = 16UL;
                        break;
                    case 9: // cCRNFmtDXT5A
                        formatValid = true;
                        requiresColorPalette = false;
                        requiresAlphaPalette = true;
                        bytesPerBlock = 8UL;
                        break;
                    default:
                        formatValid = false;
                        requiresColorPalette = false;
                        requiresAlphaPalette = false;
                        bytesPerBlock = 0UL;
                        break;
                }
            }
            else
            {
                switch (format)
                {
                    case 0: // cCRNFmtDXT1
                        formatValid = true;
                        requiresColorPalette = true;
                        requiresAlphaPalette = false;
                        bytesPerBlock = 8UL;
                        break;
                    case 2: // cCRNFmtDXT5
                    case 3: // cCRNFmtDXT5_CCxY
                    case 4: // cCRNFmtDXT5_xGxR
                    case 5: // cCRNFmtDXT5_xGBR
                    case 6: // cCRNFmtDXT5_AGBR
                        formatValid = true;
                        requiresColorPalette = true;
                        requiresAlphaPalette = true;
                        bytesPerBlock = 16UL;
                        break;
                    case 7: // cCRNFmtDXN_XY
                    case 8: // cCRNFmtDXN_YX
                        formatValid = true;
                        requiresColorPalette = false;
                        requiresAlphaPalette = true;
                        bytesPerBlock = 16UL;
                        break;
                    case 9: // cCRNFmtDXT5A
                        formatValid = true;
                        requiresColorPalette = false;
                        requiresAlphaPalette = true;
                        bytesPerBlock = 8UL;
                        break;
                    default:
                        formatValid = false;
                        requiresColorPalette = false;
                        requiresAlphaPalette = false;
                        bytesPerBlock = 0UL;
                        break;
                }
            }

            if (!formatValid)
            {
                return false;
            }

            if (!IsValidCrunchPalette(data.Slice(33, 8), headerSize, dataSize, requiresColorPalette, out ushort colorEndpointsCount)
                || !IsValidCrunchPalette(data.Slice(41, 8), headerSize, dataSize, requiresColorPalette || colorEndpointsCount > 0, out _)
                || !IsValidCrunchPalette(data.Slice(49, 8), headerSize, dataSize, requiresAlphaPalette, out ushort alphaEndpointsCount)
                || !IsValidCrunchPalette(data.Slice(57, 8), headerSize, dataSize, requiresAlphaPalette || alphaEndpointsCount > 0, out _))
            {
                return false;
            }

            if (colorEndpointsCount == 0 && alphaEndpointsCount == 0)
            {
                return false;
            }

            ushort tablesSize = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(65, 2));
            uint tablesOfs = ReadUInt24BigEndian(data.Slice(67, 3));
            if (tablesSize == 0 || tablesOfs < headerSize || (ulong)tablesOfs + tablesSize > dataSize)
            {
                return false;
            }

            uint prevLevelOfs = 0;
            for (int i = 0; i < levels; i++)
            {
                uint levelOfs = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(CrnLevelOffsetsStart + i * 4, 4));
                if (levelOfs < headerSize || levelOfs >= dataSize || (i > 0 && levelOfs <= prevLevelOfs))
                {
                    return false;
                }
                prevLevelOfs = levelOfs;
            }

            uint mipW = Math.Max(1u, (uint)width >> (int)mipLevel);
            uint mipH = Math.Max(1u, (uint)height >> (int)mipLevel);
            ulong blocksX = ((ulong)mipW + 3UL) >> 2;
            ulong blocksY = ((ulong)mipH + 3UL) >> 2;
            ulong rowPitch = blocksX * bytesPerBlock;
            if (rowPitch == 0UL || rowPitch > uint.MaxValue || blocksY > (ulong)Array.MaxLength / rowPitch)
            {
                return false;
            }

            if (ComputeCrunchCrc16(data.Slice(6, headerSize - 6)) != headerCrc16)
            {
                return false;
            }

            if (ComputeCrunchCrc16(data.Slice(headerSize, (int)(dataSize - headerSize))) != dataCrc16)
            {
                return false;
            }

            requiredLevelBytes = (int)(rowPitch * blocksY);
            return requiredLevelBytes > 0;
        }

        private static byte[]? UnpackCrunch(ReadOnlySpan<byte> data, uint? mipLevel)
        {
            uint targetLevel = mipLevel ?? 0u;
            if (!TryValidateCrunchHeader(data, targetLevel, isUnityCrunch: false))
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

        public static byte[]? UnpackUnityCrunch(ReadOnlySpan<byte> data, uint mipLevel = 0)
        {
            if (!TryValidateCrunchHeader(data, mipLevel, isUnityCrunch: true))
            {
                return null;
            }

            void* pBuffer;
            uint bufferSize;

            fixed (byte* pData = &MemoryMarshal.GetReference(data))
            {
                if (mipLevel == 0)
                {
                    UnpackUnityCrunch(pData, (uint)data.Length, out pBuffer, out bufferSize);
                }
                else
                {
                    UnpackUnityCrunchLevel(pData, (uint)data.Length, mipLevel, out pBuffer, out bufferSize);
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

        public static bool TryGetCrunchLevelSize(ReadOnlySpan<byte> data, int mipLevel, out int requiredBytes)
        {
            requiredBytes = 0;
            if (mipLevel < 0 || mipLevel >= (int)MaxCrunchMipLevels)
            {
                return false;
            }

            uint level = (uint)mipLevel;
            if (!TryValidateCrunchHeader(data, level, isUnityCrunch: false, out int fallbackBytes))
            {
                return false;
            }

            try
            {
                fixed (byte* pData = &MemoryMarshal.GetReference(data))
                {
                    int size = GetCrunchLevelSize(pData, (uint)data.Length, level);
                    if (size <= 0)
                    {
                        return false;
                    }
                    requiredBytes = size;
                    return true;
                }
            }
            catch (EntryPointNotFoundException)
            {
                requiredBytes = fallbackBytes;
                return fallbackBytes > 0;
            }
        }

        public static bool TryUnpackCrunchLevelInto(ReadOnlySpan<byte> data, int mipLevel, Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            if (mipLevel < 0 || mipLevel >= (int)MaxCrunchMipLevels || destination.IsEmpty)
            {
                return false;
            }

            uint level = (uint)mipLevel;
            if (!TryValidateCrunchHeader(data, level, isUnityCrunch: false))
            {
                return false;
            }

            try
            {
                fixed (byte* pData = &MemoryMarshal.GetReference(data))
                fixed (byte* pDest = &MemoryMarshal.GetReference(destination))
                {
                    if (UnpackCrunchLevelInto(pData, (uint)data.Length, level, pDest, (uint)destination.Length, out uint outSize) == 0)
                    {
                        return false;
                    }
                    if (outSize == 0 || outSize > (uint)destination.Length)
                    {
                        return false;
                    }
                    bytesWritten = (int)outSize;
                    return true;
                }
            }
            catch (EntryPointNotFoundException)
            {
                byte[]? unpacked = UnpackCrunch(data, level);
                if (unpacked == null || unpacked.Length == 0 || unpacked.Length > destination.Length)
                {
                    return false;
                }
                unpacked.CopyTo(destination);
                bytesWritten = unpacked.Length;
                return true;
            }
        }

        public static bool TryGetUnityCrunchLevelSize(ReadOnlySpan<byte> data, int mipLevel, out int requiredBytes)
        {
            requiredBytes = 0;
            if (mipLevel < 0 || mipLevel >= (int)MaxCrunchMipLevels)
            {
                return false;
            }

            uint level = (uint)mipLevel;
            if (!TryValidateCrunchHeader(data, level, isUnityCrunch: true, out int fallbackBytes))
            {
                return false;
            }

            try
            {
                fixed (byte* pData = &MemoryMarshal.GetReference(data))
                {
                    int size = GetUnityCrunchLevelSize(pData, (uint)data.Length, level);
                    if (size <= 0)
                    {
                        return false;
                    }
                    requiredBytes = size;
                    return true;
                }
            }
            catch (EntryPointNotFoundException)
            {
                requiredBytes = fallbackBytes;
                return fallbackBytes > 0;
            }
        }

        public static bool TryUnpackUnityCrunchLevelInto(ReadOnlySpan<byte> data, int mipLevel, Span<byte> destination, out int bytesWritten)
        {
            bytesWritten = 0;
            if (mipLevel < 0 || mipLevel >= (int)MaxCrunchMipLevels || destination.IsEmpty)
            {
                return false;
            }

            uint level = (uint)mipLevel;
            if (!TryValidateCrunchHeader(data, level, isUnityCrunch: true))
            {
                return false;
            }

            try
            {
                fixed (byte* pData = &MemoryMarshal.GetReference(data))
                fixed (byte* pDest = &MemoryMarshal.GetReference(destination))
                {
                    if (UnpackUnityCrunchLevelInto(pData, (uint)data.Length, level, pDest, (uint)destination.Length, out uint outSize) == 0)
                    {
                        return false;
                    }
                    if (outSize == 0 || outSize > (uint)destination.Length)
                    {
                        return false;
                    }
                    bytesWritten = (int)outSize;
                    return true;
                }
            }
            catch (EntryPointNotFoundException)
            {
                byte[]? unpacked = UnpackUnityCrunch(data, level);
                if (unpacked == null || unpacked.Length == 0 || unpacked.Length > destination.Length)
                {
                    return false;
                }
                unpacked.CopyTo(destination);
                bytesWritten = unpacked.Length;
                return true;
            }
        }
    }
}
