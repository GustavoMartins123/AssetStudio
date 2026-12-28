using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Texture2DDecoder;

namespace AssetStudio.Avalonia.Services.Shaders.Textures;

/// <summary>
/// CPU fallback texture decoders: Crunch/UnityCrunch mip unpacking, high-precision float/HDR decoding,
/// and RGBA8 fallback conversion via <see cref="Texture2DConverter"/>.
/// </summary>
internal static class ShaderTextureFallbackDecoder
{
    internal static ShaderPreviewTexture DecodeFallbackTextureToRgba8(
        Texture2D texture,
        int width,
        int height,
        int faces,
        ShaderPreviewTextureDimension dimension,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        bool linearColorSpace,
        string? assetCacheKey)
    {
        long faceRgbaBytesLong = (long)width * height * 4;
        long totalRgbaBytesLong = faceRgbaBytesLong * faces;
        int decodedMipCount = faces == 1 ? Math.Max(1, texture.m_MipCount) : 1;
        if (faces == 1 && decodedMipCount > 1)
        {
            totalRgbaBytesLong = 0;
            for (int level = 0; level < decodedMipCount; level++)
            {
                totalRgbaBytesLong = checked(totalRgbaBytesLong + (long)Math.Max(1, width >> level) * Math.Max(1, height >> level) * 4);
            }
        }
        if (faceRgbaBytesLong <= 0 || totalRgbaBytesLong > Array.MaxLength)
        {
            throw new InvalidDataException($"Decoded texture '{texture.m_Name}' exceeds the maximum managed buffer length.");
        }

        int faceRgbaBytes = (int)faceRgbaBytesLong;
        var decoded = new byte[(int)totalRgbaBytesLong];

        if (faces == 1)
        {
            int offset = 0;
            for (int level = 0; level < decodedMipCount; level++)
            {
                int mipWidth = Math.Max(1, width >> level);
                int mipHeight = Math.Max(1, height >> level);
                var converter = Texture2DConverter.CreateForMipLevel(texture, level);
                if (!converter.CanDecode())
                {
                    throw new NotSupportedException($"Unsupported preview texture format {texture.m_TextureFormat} on '{texture.m_Name}'.");
                }
                int mipBytes = checked(mipWidth * mipHeight * 4);
                if (!TryDecodeTexture2D(converter, decoded.AsSpan(offset, mipBytes), texture.m_TextureFormat, texture.m_Name))
                {
                    throw new InvalidDataException($"Failed to decode {texture.m_TextureFormat} texture '{texture.m_Name}' mip {level}.");
                }
                offset += mipBytes;
            }
        }
        else
        {
            byte[] raw = texture.image_data.GetData();
            if (raw.Length < faces || raw.Length % faces != 0)
            {
                throw new InvalidDataException($"Invalid {faces}-face texture layout on '{texture.m_Name}' ({texture.m_TextureFormat}).");
            }
            int faceStride = raw.Length / faces;
            for (int face = 0; face < faces; face++)
            {
                var faceSlice = new byte[faceStride];
                Buffer.BlockCopy(raw, face * faceStride, faceSlice, 0, faceStride);
                var faceTexture = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                faceTexture.m_Name = texture.m_Name;
                faceTexture.m_Width = width;
                faceTexture.m_Height = height;
                faceTexture.m_TextureFormat = texture.m_TextureFormat;
                faceTexture.version = texture.version ?? [2022, 3, 0];
                faceTexture.platform = texture.platform;
                faceTexture.m_PlatformBlob = texture.m_PlatformBlob;
                faceTexture.image_data = new ResourceReader(faceSlice);

                var converter = new Texture2DConverter(faceTexture);
                if (!converter.CanDecode())
                {
                    throw new NotSupportedException($"Unsupported preview cubemap format {texture.m_TextureFormat} on '{texture.m_Name}'.");
                }
                if (!TryDecodeTexture2D(converter, decoded.AsSpan(face * faceRgbaBytes, faceRgbaBytes), texture.m_TextureFormat, texture.m_Name))
                {
                    throw new InvalidDataException($"Failed to decode face {face} of {texture.m_TextureFormat} cubemap '{texture.m_Name}'.");
                }
            }
        }

        // Texture2DConverter outputs BGRA32 in Unity's native bottom-up row layout (no Y-flip);
        // swizzle in-place to RGBA8 to match PreviewTextureFormat.Rgba8Unorm.
        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);

        bool srgb = linearColorSpace && texture.m_ColorSpace == 1 && !IsLinearOnlyTextureFormat(texture.m_TextureFormat);
        return new ShaderPreviewTexture(width, height, MipCount: decodedMipCount, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso,
            mipBias, faces, Dimension: dimension, Srgb: srgb, WrapV: wrapV, WrapW: wrapW)
        {
            UnityTextureUsage = texture.m_LightmapFormat,
            AssetCacheKey = assetCacheKey
        };
    }

    internal static bool TryDecodeTexture2D(Texture2DConverter converter, Span<byte> destination, TextureFormat format, string name)
    {
        try
        {
            return converter.DecodeTexture2D(destination);
        }
        catch (DllNotFoundException ex)
        {
            throw new NotSupportedException($"Native texture decoder is unavailable for {format} on '{name}'.", ex);
        }
        catch (TypeInitializationException ex) when (ex.InnerException is DllNotFoundException)
        {
            throw new NotSupportedException($"Native texture decoder is unavailable for {format} on '{name}'.", ex);
        }
    }

    internal static bool IsLinearOnlyTextureFormat(TextureFormat format) => format is
        TextureFormat.R8 or TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RG32 or
        TextureFormat.RGB48 or TextureFormat.RGBA64 or
        TextureFormat.RHalf or TextureFormat.RGHalf or TextureFormat.RGBAHalf or
        TextureFormat.RFloat or TextureFormat.RGFloat or TextureFormat.RGBFloat or TextureFormat.RGBAFloat or
        TextureFormat.ARGBFloat or TextureFormat.RGB9e5Float or TextureFormat.BC6H or
        TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED or
        TextureFormat.ASTC_HDR_4x4 or TextureFormat.ASTC_HDR_5x5 or TextureFormat.ASTC_HDR_6x6 or
        TextureFormat.ASTC_HDR_8x8 or TextureFormat.ASTC_HDR_10x10 or TextureFormat.ASTC_HDR_12x12;

    internal static bool IsHighPrecisionFallbackFormat(TextureFormat format) => format is
        TextureFormat.ARGBFloat or TextureFormat.RGBFloat or TextureFormat.RGFloat or TextureFormat.RGB9e5Float
        or TextureFormat.BC6H or TextureFormat.RG32 or TextureFormat.RGB48 or TextureFormat.RGBA64
        or TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED
        or TextureFormat.ASTC_HDR_4x4 or TextureFormat.ASTC_HDR_5x5 or TextureFormat.ASTC_HDR_6x6
        or TextureFormat.ASTC_HDR_8x8 or TextureFormat.ASTC_HDR_10x10 or TextureFormat.ASTC_HDR_12x12;

    internal static bool TryGetEacFallbackSpec(TextureFormat format, out PreviewTextureFormat outFormat, out int bytesPerPixel)
    {
        switch (format)
        {
            case TextureFormat.EAC_R:
                outFormat = PreviewTextureFormat.R16Unorm;
                bytesPerPixel = 2;
                return true;
            case TextureFormat.EAC_R_SIGNED:
                outFormat = PreviewTextureFormat.R16Float;
                bytesPerPixel = 2;
                return true;
            case TextureFormat.EAC_RG:
            case TextureFormat.EAC_RG_SIGNED:
                outFormat = PreviewTextureFormat.Rg16Float;
                bytesPerPixel = 4;
                return true;
            default:
                outFormat = default;
                bytesPerPixel = 0;
                return false;
        }
    }

    private static void DecodeEacSlice(TextureFormat format, ReadOnlySpan<byte> src, int width, int height, Span<byte> dst)
    {
        switch (format)
        {
            case TextureFormat.EAC_R:
                DecodeEacR11ToR16Unorm(src, width, height, dst);
                break;
            case TextureFormat.EAC_R_SIGNED:
                DecodeEacR11SnormToR16Float(src, width, height, dst);
                break;
            case TextureFormat.EAC_RG:
                DecodeEacRg11ToRg16Float(src, width, height, dst);
                break;
            case TextureFormat.EAC_RG_SIGNED:
                DecodeEacRg11SnormToRg16Float(src, width, height, dst);
                break;
            default:
                throw new NotSupportedException($"Unsupported EAC format {format}.");
        }
    }

    internal static bool TryGetAstcHdrBlockSize(TextureFormat format, out int blockWidth, out int blockHeight)
    {
        switch (format)
        {
            case TextureFormat.ASTC_HDR_4x4: (blockWidth, blockHeight) = (4, 4); return true;
            case TextureFormat.ASTC_HDR_5x5: (blockWidth, blockHeight) = (5, 5); return true;
            case TextureFormat.ASTC_HDR_6x6: (blockWidth, blockHeight) = (6, 6); return true;
            case TextureFormat.ASTC_HDR_8x8: (blockWidth, blockHeight) = (8, 8); return true;
            case TextureFormat.ASTC_HDR_10x10: (blockWidth, blockHeight) = (10, 10); return true;
            case TextureFormat.ASTC_HDR_12x12: (blockWidth, blockHeight) = (12, 12); return true;
            default: (blockWidth, blockHeight) = (0, 0); return false;
        }
    }

    internal static bool IsSignedSnorm8GraphicsFormat(int graphicsFormat) =>
        graphicsFormat is 9 or 10 or 11 or 12 or 60 or 61;

    private static int GetRawMipSliceBytes(TextureFormat format, int width, int height)
    {
        if (TryGetAstcHdrBlockSize(format, out int bw, out int bh))
        {
            return checked(((width + bw - 1) / bw) * ((height + bh - 1) / bh) * 16);
        }

        return format switch
        {
            TextureFormat.BC6H or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED => checked(((width + 3) / 4) * ((height + 3) / 4) * 16),
            TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED => checked(((width + 3) / 4) * ((height + 3) / 4) * 8),
            TextureFormat.ARGBFloat or TextureFormat.RGBAFloat => checked(width * height * 16),
            TextureFormat.RGBFloat => checked(width * height * 12),
            TextureFormat.RGFloat or TextureFormat.RGBAHalf or TextureFormat.RGBA64 => checked(width * height * 8),
            TextureFormat.RGB48 => checked(width * height * 6),
            TextureFormat.RFloat or TextureFormat.RGHalf or TextureFormat.RGB9e5Float or TextureFormat.RG32 => checked(width * height * 4),
            TextureFormat.RHalf or TextureFormat.R16 => checked(width * height * 2),
            TextureFormat.R8 => checked(width * height),
            _ => TextureGLPreviewControl.GetMip0Size(format, width, height)
        };
    }

    private static long ComputeRawChainBytes(TextureFormat format, int width, int height, int mipCount)
    {
        long total = 0;
        for (int level = 0; level < mipCount; level++)
        {
            int w = Math.Max(1, width >> level);
            int h = Math.Max(1, height >> level);
            total = checked(total + GetRawMipSliceBytes(format, w, h));
        }
        return total;
    }

    private static long ComputeRaw3DChainBytes(TextureFormat format, int width, int height, int depth, int mipCount)
    {
        long total = 0;
        for (int level = 0; level < mipCount; level++)
        {
            int w = Math.Max(1, width >> level);
            int h = Math.Max(1, height >> level);
            int d = Math.Max(1, depth >> level);
            total = checked(total + (long)GetRawMipSliceBytes(format, w, h) * d);
        }
        return total;
    }

    internal static void DecodeBc6hToRgba16Float(
        ReadOnlySpan<byte> compressed,
        int width,
        int height,
        Span<byte> rgba16fOut,
        bool isSigned = false)
    {
        int pixelCount = checked(width * height);
        int floatCount = checked(pixelCount * 4);
        int requiredOutBytes = checked(pixelCount * 8);
        if (rgba16fOut.Length < requiredOutBytes)
        {
            throw new ArgumentException($"BC6H RGBA16F output buffer requires {requiredOutBytes} bytes.", nameof(rgba16fOut));
        }

        float[] floats = BigArrayPool<float>.Shared.Rent(floatCount);
        try
        {
            Span<float> floatSpan = floats.AsSpan(0, floatCount);
            if (!TextureDecoder.DecodeBC6Float(compressed, width, height, floatSpan, isSigned))
            {
                throw new InvalidDataException($"Texture2DDecoder failed to decode BC6H float ({width}x{height}).");
            }

            Span<Half> dstHalves = MemoryMarshal.Cast<byte, Half>(rgba16fOut[..requiredOutBytes]);
            for (int i = 0; i < floatCount; i++)
            {
                float v = floatSpan[i];
                dstHalves[i] = float.IsFinite(v)
                    ? (Half)Math.Clamp(v, isSigned ? -65504f : 0f, 65504f)
                    : Half.Zero;
            }
        }
        finally
        {
            BigArrayPool<float>.Shared.Return(floats);
        }
    }

    private static ReadOnlySpan<sbyte> EacModTable =>
    [
        -3, -6, -9, -15, 2, 5, 8, 14,
        -3, -7, -10, -13, 2, 6, 9, 12,
        -2, -5, -8, -13, 1, 4, 7, 12,
        -2, -4, -6, -13, 1, 3, 5, 12,
        -3, -6, -8, -12, 2, 5, 7, 11,
        -3, -7, -9, -11, 2, 6, 8, 10,
        -4, -7, -8, -11, 3, 6, 7, 10,
        -3, -5, -8, -11, 2, 4, 7, 10,
        -2, -6, -8, -10, 1, 5, 7, 9,
        -2, -5, -8, -10, 1, 4, 7, 9,
        -2, -4, -8, -10, 1, 3, 7, 9,
        -2, -5, -7, -10, 1, 4, 6, 9,
        -3, -4, -7, -10, 2, 3, 6, 9,
        -1, -2, -3, -10, 0, 1, 2, 9,
        -4, -6, -8, -9, 3, 5, 7, 8,
        -3, -5, -7, -9, 2, 4, 6, 8
    ];

    private static ReadOnlySpan<byte> EacWriteOrderRev =>
        [15, 11, 7, 3, 14, 10, 6, 2, 13, 9, 5, 1, 12, 8, 4, 0];

    private static void BuildEac11UnormLut(ReadOnlySpan<byte> block, Span<ushort> lutUnorm16)
    {
        int baseCodeword = block[0] * 8 + 4;
        int multiplier = block[1] >> 4;
        int scale = multiplier == 0 ? 1 : multiplier * 8;
        int tableOffset = (block[1] & 0x0F) * 8;
        var modTable = EacModTable;
        for (int i = 0; i < 8; i++)
        {
            int val = Math.Clamp(baseCodeword + modTable[tableOffset + i] * scale, 0, 2047);
            lutUnorm16[i] = (ushort)((val * 65535 + 1023) / 2047);
        }
    }

    private static void BuildEac11UnormHalfLut(ReadOnlySpan<byte> block, Span<Half> lutHalf)
    {
        int baseCodeword = block[0] * 8 + 4;
        int multiplier = block[1] >> 4;
        int scale = multiplier == 0 ? 1 : multiplier * 8;
        int tableOffset = (block[1] & 0x0F) * 8;
        var modTable = EacModTable;
        const float inv2047 = 1f / 2047f;
        for (int i = 0; i < 8; i++)
        {
            int val = Math.Clamp(baseCodeword + modTable[tableOffset + i] * scale, 0, 2047);
            lutHalf[i] = (Half)(val * inv2047);
        }
    }

    private static void BuildEac11SnormHalfLut(ReadOnlySpan<byte> block, Span<Half> lutHalf)
    {
        int baseByte = (sbyte)block[0];
        if (baseByte < -127)
        {
            baseByte = -127;
        }
        int baseCodeword = baseByte * 8;
        int multiplier = block[1] >> 4;
        int scale = multiplier == 0 ? 1 : multiplier * 8;
        int tableOffset = (block[1] & 0x0F) * 8;
        var modTable = EacModTable;
        const float inv1023 = 1f / 1023f;
        for (int i = 0; i < 8; i++)
        {
            int val = Math.Clamp(baseCodeword + modTable[tableOffset + i] * scale, -1023, 1023);
            lutHalf[i] = (Half)(val * inv1023);
        }
    }

    internal static void DecodeEacR11ToR16Unorm(ReadOnlySpan<byte> compressed, int width, int height, Span<byte> r16UnormOut)
    {
        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        if (compressed.Length < checked(blocksX * blocksY * 8))
        {
            throw new InvalidDataException($"Truncated EAC_R11_UNORM data for {width}x{height}.");
        }
        Span<ushort> dst = MemoryMarshal.Cast<byte, ushort>(r16UnormOut[..checked(width * height * 2)]);
        Span<ushort> lut = stackalloc ushort[8];
        var order = EacWriteOrderRev;
        int srcOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            int y0 = by * 4;
            for (int bx = 0; bx < blocksX; bx++, srcOffset += 8)
            {
                var block = compressed.Slice(srcOffset, 8);
                BuildEac11UnormLut(block, lut);
                ulong indices = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(block);
                int x0 = bx * 4;
                for (int i = 0; i < 16; i++, indices >>= 3)
                {
                    int pos = order[i];
                    int px = x0 + (pos & 3);
                    int py = y0 + (pos >> 2);
                    if (px < width && py < height)
                    {
                        dst[py * width + px] = lut[(int)(indices & 7UL)];
                    }
                }
            }
        }
    }

    internal static void DecodeEacR11SnormToR16Float(ReadOnlySpan<byte> compressed, int width, int height, Span<byte> r16FloatOut)
    {
        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        if (compressed.Length < checked(blocksX * blocksY * 8))
        {
            throw new InvalidDataException($"Truncated EAC_R11_SNORM data for {width}x{height}.");
        }
        Span<Half> dst = MemoryMarshal.Cast<byte, Half>(r16FloatOut[..checked(width * height * 2)]);
        Span<Half> lut = stackalloc Half[8];
        var order = EacWriteOrderRev;
        int srcOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            int y0 = by * 4;
            for (int bx = 0; bx < blocksX; bx++, srcOffset += 8)
            {
                var block = compressed.Slice(srcOffset, 8);
                BuildEac11SnormHalfLut(block, lut);
                ulong indices = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(block);
                int x0 = bx * 4;
                for (int i = 0; i < 16; i++, indices >>= 3)
                {
                    int pos = order[i];
                    int px = x0 + (pos & 3);
                    int py = y0 + (pos >> 2);
                    if (px < width && py < height)
                    {
                        dst[py * width + px] = lut[(int)(indices & 7UL)];
                    }
                }
            }
        }
    }

    internal static void DecodeEacRg11ToRg16Float(ReadOnlySpan<byte> compressed, int width, int height, Span<byte> rg16FloatOut) =>
        DecodeEacRg11Core(compressed, width, height, rg16FloatOut, isSigned: false);

    internal static void DecodeEacRg11SnormToRg16Float(ReadOnlySpan<byte> compressed, int width, int height, Span<byte> rg16FloatOut) =>
        DecodeEacRg11Core(compressed, width, height, rg16FloatOut, isSigned: true);

    private static void DecodeEacRg11Core(ReadOnlySpan<byte> compressed, int width, int height, Span<byte> rg16FloatOut, bool isSigned)
    {
        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        if (compressed.Length < checked(blocksX * blocksY * 16))
        {
            throw new InvalidDataException($"Truncated EAC_RG11 data for {width}x{height}.");
        }
        Span<Half> dst = MemoryMarshal.Cast<byte, Half>(rg16FloatOut[..checked(width * height * 4)]);
        Span<Half> rLut = stackalloc Half[8];
        Span<Half> gLut = stackalloc Half[8];
        var order = EacWriteOrderRev;
        int srcOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            int y0 = by * 4;
            for (int bx = 0; bx < blocksX; bx++, srcOffset += 16)
            {
                var rBlock = compressed.Slice(srcOffset, 8);
                var gBlock = compressed.Slice(srcOffset + 8, 8);
                if (isSigned)
                {
                    BuildEac11SnormHalfLut(rBlock, rLut);
                    BuildEac11SnormHalfLut(gBlock, gLut);
                }
                else
                {
                    BuildEac11UnormHalfLut(rBlock, rLut);
                    BuildEac11UnormHalfLut(gBlock, gLut);
                }
                ulong rIdx = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(rBlock);
                ulong gIdx = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(gBlock);
                int x0 = bx * 4;
                for (int i = 0; i < 16; i++, rIdx >>= 3, gIdx >>= 3)
                {
                    int pos = order[i];
                    int px = x0 + (pos & 3);
                    int py = y0 + (pos >> 2);
                    if (px < width && py < height)
                    {
                        int d = (py * width + px) * 2;
                        dst[d] = rLut[(int)(rIdx & 7UL)];
                        dst[d + 1] = gLut[(int)(gIdx & 7UL)];
                    }
                }
            }
        }
    }

    internal static void DecodeSnorm8ToRgba16Float(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        int graphicsFormat,
        Span<byte> rgba16fOut)
    {
        int bytesPerPixel = graphicsFormat switch
        {
            9 => 1,
            10 => 2,
            11 or 60 => 3,
            12 or 61 => 4,
            _ => throw new NotSupportedException($"Unsupported signed 8-bit GraphicsFormat {graphicsFormat}.")
        };
        bool swapRb = graphicsFormat is 60 or 61;
        int pixelCount = checked(width * height);
        int requiredSrc = checked(pixelCount * bytesPerPixel);
        if (src.Length < requiredSrc)
        {
            throw new InvalidDataException($"Truncated signed 8-bit texture data ({width}x{height}, format {graphicsFormat}).");
        }

        Span<Half> dst = MemoryMarshal.Cast<byte, Half>(rgba16fOut[..checked(pixelCount * 8)]);
        const float inv127 = 1f / 127f;
        static Half SnormToHalf(byte value)
        {
            float f = MathF.Max(-1f, (sbyte)value * inv127);
            return (Half)f;
        }

        for (int i = 0; i < pixelCount; i++)
        {
            int s = i * bytesPerPixel;
            int d = i * 4;
            Half c0 = SnormToHalf(src[s]);
            Half c1 = bytesPerPixel >= 2 ? SnormToHalf(src[s + 1]) : Half.Zero;
            Half c2 = bytesPerPixel >= 3 ? SnormToHalf(src[s + 2]) : Half.Zero;
            Half c3 = bytesPerPixel >= 4 ? SnormToHalf(src[s + 3]) : Half.One;
            dst[d] = swapRb ? c2 : c0;
            dst[d + 1] = c1;
            dst[d + 2] = swapRb ? c0 : c2;
            dst[d + 3] = c3;
        }
    }

    internal static void DecodeAstcHdrToRgba16Float(
        ReadOnlySpan<byte> compressed,
        int width,
        int height,
        int blockWidth,
        int blockHeight,
        Span<byte> rgba16fOut)
    {
        if (blockWidth is < 2 or > 12 || blockHeight is < 2 or > 12 || blockWidth * blockHeight > 144)
        {
            throw new ArgumentOutOfRangeException(nameof(blockWidth), $"Unsupported ASTC block size {blockWidth}x{blockHeight}.");
        }
        int blocksX = (width + blockWidth - 1) / blockWidth;
        int blocksY = (height + blockHeight - 1) / blockHeight;
        if (compressed.Length < checked(blocksX * blocksY * 16))
        {
            throw new InvalidDataException($"Truncated ASTC HDR data for {width}x{height} ({blockWidth}x{blockHeight}).");
        }

        Span<ushort> dst = MemoryMarshal.Cast<byte, ushort>(rgba16fOut[..checked(width * height * 8)]);
        Span<ushort> blockPixels = stackalloc ushort[blockWidth * blockHeight * 4];
        int srcOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            int y0 = by * blockHeight;
            for (int bx = 0; bx < blocksX; bx++, srcOffset += 16)
            {
                AstcHdrBlockDecoder.DecodeBlock(compressed.Slice(srcOffset, 16), blockWidth, blockHeight, blockPixels);
                int x0 = bx * blockWidth;
                int copyW = Math.Min(blockWidth, width - x0);
                int copyH = Math.Min(blockHeight, height - y0);
                for (int ly = 0; ly < copyH; ly++)
                {
                    blockPixels.Slice(ly * blockWidth * 4, copyW * 4)
                        .CopyTo(dst.Slice(((y0 + ly) * width + x0) * 4, copyW * 4));
                }
            }
        }
    }

    internal static bool IsUnityCrunchVersion(int[]? version) =>
        version != null && (
            (version.Length > 0 && version[0] > 2017) ||
            (version.Length >= 2 && version[0] == 2017 && version[1] >= 3));

    internal static byte[] UnpackUnityCrunchedMips(string name, byte[] data, int width, int height, int mips, int bytesPerBlock)
    {
        var mipLengths = new int[mips];
        long total = 0;
        for (int level = 0; level < mips; level++)
        {
            long columns = ((long)Math.Max(1, width >> level) + 3L) / 4L;
            long rows = ((long)Math.Max(1, height >> level) + 3L) / 4L;
            long mipLen = checked(columns * rows * bytesPerBlock);
            if (mipLen <= 0 || mipLen > Array.MaxLength)
            {
                throw new InvalidDataException($"UnityCrunch texture '{name}' mip {level} exceeds the maximum managed buffer length.");
            }
            mipLengths[level] = (int)mipLen;
            total = checked(total + mipLen);
        }
        if (total <= 0 || total > Array.MaxLength)
        {
            throw new InvalidDataException($"UnityCrunch texture '{name}' exceeds the maximum managed buffer length.");
        }
        var result = new byte[(int)total];
        int offset = 0;
        for (int level = 0; level < mipLengths.Length; level++)
        {
            byte[]? mip = TextureDecoder.UnpackUnityCrunch(data, (uint)level);
            if (mip == null || mip.Length != mipLengths[level])
            {
                throw new InvalidDataException($"Could not unpack UnityCrunch texture '{name}' at mip {level}.");
            }
            mip.CopyTo(result, offset);
            offset += mip.Length;
        }
        return result;
    }

    internal static bool TryReadHighPrecisionFallback(
        Texture2D texture,
        int mips,
        int faces,
        ShaderPreviewTextureDimension dimension,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        string? assetCacheKey,
        out ShaderPreviewTexture result)
    {
        result = default!;
        if (!IsHighPrecisionFallbackFormat(texture.m_TextureFormat))
        {
            return false;
        }

        int width = texture.m_Width;
        int height = texture.m_Height;
        bool isAstcHdr = TryGetAstcHdrBlockSize(texture.m_TextureFormat, out int astcBw, out int astcBh);
        bool isEac = TryGetEacFallbackSpec(texture.m_TextureFormat, out PreviewTextureFormat eacFormat, out int eacBpp);
        PreviewTextureFormat outFormat = isEac
            ? eacFormat
            : (isAstcHdr ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba32Float);
        int bytesPerPixel = isEac ? eacBpp : (isAstcHdr ? 8 : 16);

        byte[]? rawAll = null;
        int effectiveMips = Math.Max(1, mips);
        long faceRawBytes = 0;
        if (faces > 1 || isAstcHdr || isEac)
        {
            rawAll = texture.image_data.GetData();
            faceRawBytes = ComputeRawChainBytes(texture.m_TextureFormat, width, height, effectiveMips);
            long mip0RawBytes = GetRawMipSliceBytes(texture.m_TextureFormat, width, height);
            if (effectiveMips > 1 && rawAll.Length < faceRawBytes * faces && rawAll.Length >= mip0RawBytes * faces)
            {
                effectiveMips = 1;
                faceRawBytes = mip0RawBytes;
            }
            if (rawAll.Length < faceRawBytes * faces)
            {
                throw new InvalidDataException($"Truncated high-precision texture data on '{texture.m_Name}' ({texture.m_TextureFormat}).");
            }
        }

        long perFaceOutBytes = 0;
        for (int level = 0; level < effectiveMips; level++)
        {
            int expectedW = Math.Max(1, width >> level);
            int expectedH = Math.Max(1, height >> level);
            perFaceOutBytes = checked(perFaceOutBytes + (long)expectedW * expectedH * bytesPerPixel);
        }
        long totalOutBytes = checked(perFaceOutBytes * faces);
        if (totalOutBytes <= 0 || totalOutBytes > Array.MaxLength)
        {
            throw new InvalidDataException($"High-precision texture '{texture.m_Name}' exceeds the maximum managed buffer length.");
        }

        var pixels = new byte[(int)totalOutBytes];
        int dstOffset = 0;
        if (isAstcHdr || isEac)
        {
            for (int face = 0; face < faces; face++)
            {
                int faceStride = rawAll!.Length % faces == 0 ? rawAll.Length / faces : (int)faceRawBytes;
                int srcOffset = checked(face * faceStride);
                for (int level = 0; level < effectiveMips; level++)
                {
                    int expectedW = Math.Max(1, width >> level);
                    int expectedH = Math.Max(1, height >> level);
                    int srcBytes = GetRawMipSliceBytes(texture.m_TextureFormat, expectedW, expectedH);
                    ReadOnlySpan<byte> mipRaw;
                    if (faces == 1)
                    {
                        byte[]? readMip = TextureMipmapService.ReadMipRawBytes(texture, level, out _);
                        if (readMip != null && texture.platform == BuildTarget.Switch)
                        {
                            var deswizzled = SwitchTextureDeswizzler.TryDeswizzleMipLevel(
                                readMip,
                                texture.m_TextureFormat,
                                width,
                                height,
                                texture.version,
                                texture.m_PlatformBlob,
                                level);
                            if (deswizzled.Status == SwitchDeswizzleStatus.Success && deswizzled.DeswizzledData != null)
                            {
                                readMip = deswizzled.DeswizzledData;
                            }
                        }
                        mipRaw = readMip != null ? readMip.AsSpan() : rawAll.AsSpan(srcOffset, srcBytes);
                    }
                    else
                    {
                        mipRaw = rawAll.AsSpan(srcOffset, srcBytes);
                    }
                    int dstBytes = checked(expectedW * expectedH * bytesPerPixel);
                    if (isEac)
                    {
                        DecodeEacSlice(texture.m_TextureFormat, mipRaw, expectedW, expectedH, pixels.AsSpan(dstOffset, dstBytes));
                    }
                    else
                    {
                        DecodeAstcHdrToRgba16Float(mipRaw, expectedW, expectedH, astcBw, astcBh, pixels.AsSpan(dstOffset, dstBytes));
                    }
                    srcOffset += srcBytes;
                    dstOffset += dstBytes;
                }
            }
        }
        else if (faces == 1)
        {
            for (int level = 0; level < effectiveMips; level++)
            {
                int expectedW = Math.Max(1, width >> level);
                int expectedH = Math.Max(1, height >> level);
                int mipBytes = checked(expectedW * expectedH * 16);
                Span<float> mipFloats = MemoryMarshal.Cast<byte, float>(pixels.AsSpan(dstOffset, mipBytes));
                if (!HdrTextureExporter.TryDecodeLinearRgbaFloatInto(texture, mipFloats, out int w, out int h, flipVertical: false, mipLevel: level))
                {
                    throw new InvalidDataException($"Could not preserve precision for '{texture.m_Name}' at mip {level}.");
                }
                if (w != expectedW || h != expectedH)
                {
                    throw new InvalidDataException($"Unexpected decoded mip dimensions for '{texture.m_Name}' at mip {level}.");
                }
                dstOffset += mipBytes;
            }
        }
        else
        {
            int faceStride = rawAll!.Length % faces == 0 ? rawAll.Length / faces : (int)faceRawBytes;
            for (int face = 0; face < faces; face++)
            {
                var faceSlice = new byte[faceStride];
                Buffer.BlockCopy(rawAll, face * faceStride, faceSlice, 0, faceStride);
                var faceTexture = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                faceTexture.m_Name = texture.m_Name;
                faceTexture.m_Width = width;
                faceTexture.m_Height = height;
                faceTexture.m_MipCount = effectiveMips;
                faceTexture.m_TextureFormat = texture.m_TextureFormat;
                faceTexture.version = texture.version ?? [2022, 3, 0];
                faceTexture.platform = texture.platform;
                faceTexture.m_PlatformBlob = texture.m_PlatformBlob;
                faceTexture.image_data = new ResourceReader(faceSlice);

                for (int level = 0; level < effectiveMips; level++)
                {
                    int expectedW = Math.Max(1, width >> level);
                    int expectedH = Math.Max(1, height >> level);
                    int mipBytes = checked(expectedW * expectedH * 16);
                    Span<float> mipFloats = MemoryMarshal.Cast<byte, float>(pixels.AsSpan(dstOffset, mipBytes));
                    if (!HdrTextureExporter.TryDecodeLinearRgbaFloatInto(faceTexture, mipFloats, out int w, out int h, flipVertical: false, mipLevel: level))
                    {
                        throw new InvalidDataException($"Could not preserve precision for '{texture.m_Name}' face {face} mip {level}.");
                    }
                    if (w != expectedW || h != expectedH)
                    {
                        throw new InvalidDataException($"Unexpected decoded dimensions for '{texture.m_Name}' face {face} mip {level}.");
                    }
                    dstOffset += mipBytes;
                }
            }
        }

        result = new ShaderPreviewTexture(
            width,
            height,
            effectiveMips,
            outFormat,
            bytesPerPixel,
            false,
            pixels,
            filterMode,
            wrapU,
            aniso,
            mipBias,
            faces,
            Dimension: dimension,
            Srgb: false,
            WrapV: wrapV,
            WrapW: wrapW)
        {
            UnityTextureUsage = texture.m_LightmapFormat,
            AssetCacheKey = assetCacheKey
        };
        return true;
    }

    internal static bool TryReadHighPrecisionTexture2DArray(
        Texture2DArray array,
        ResourceReader dataReader,
        TextureFormat unityFormat,
        int width,
        int height,
        int slices,
        int mips,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        string? assetCacheKey,
        out ShaderPreviewTexture result)
    {
        result = default!;
        bool isSignedBc6h = unityFormat == TextureFormat.BC6H && array.m_GraphicsFormat == 107;
        bool isSignedSnorm8 = array.m_GraphicsFormat != 0 && IsSignedSnorm8GraphicsFormat(array.m_GraphicsFormat);
        bool isAstcHdr = TryGetAstcHdrBlockSize(unityFormat, out int astcBw, out int astcBh);
        bool isEac = TryGetEacFallbackSpec(unityFormat, out PreviewTextureFormat eacFormat, out int eacBpp);
        if (!isSignedSnorm8 && !isSignedBc6h && !isAstcHdr && !isEac && !IsHighPrecisionFallbackFormat(unityFormat))
        {
            return false;
        }

        byte[] raw = dataReader.GetData();
        int effectiveMips = Math.Max(1, mips);
        long rawPerSlice = ComputeRawChainBytes(unityFormat, width, height, effectiveMips);
        long rawMip0PerSlice = GetRawMipSliceBytes(unityFormat, width, height);
        if (effectiveMips > 1 && raw.Length < rawPerSlice * slices && raw.Length >= rawMip0PerSlice * slices)
        {
            effectiveMips = 1;
            rawPerSlice = rawMip0PerSlice;
        }
        if (raw.Length < rawPerSlice * slices)
        {
            throw new InvalidDataException($"Truncated high-precision Texture2DArray '{array.m_Name}' ({unityFormat}).");
        }

        bool outputHalf = isAstcHdr || isSignedBc6h || isSignedSnorm8;
        PreviewTextureFormat outFormat = isEac
            ? eacFormat
            : (outputHalf ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba32Float);
        int bytesPerPixel = isEac ? eacBpp : (outputHalf ? 8 : 16);

        long outPerSlice = 0;
        for (int level = 0; level < effectiveMips; level++)
        {
            int mw = Math.Max(1, width >> level);
            int mh = Math.Max(1, height >> level);
            outPerSlice = checked(outPerSlice + (long)mw * mh * bytesPerPixel);
        }
        long totalOut = checked(outPerSlice * slices);
        if (totalOut <= 0 || totalOut > Array.MaxLength)
        {
            throw new InvalidDataException($"High-precision Texture2DArray '{array.m_Name}' exceeds the maximum managed buffer length.");
        }

        var pixels = new byte[(int)totalOut];
        int sliceStride = raw.Length % slices == 0 ? raw.Length / slices : (int)rawPerSlice;
        int dstOffset = 0;
        for (int slice = 0; slice < slices; slice++)
        {
            int srcSliceStart = checked(slice * sliceStride);
            if (isAstcHdr || isSignedBc6h || isSignedSnorm8 || isEac)
            {
                int srcOffset = srcSliceStart;
                for (int level = 0; level < effectiveMips; level++)
                {
                    int mw = Math.Max(1, width >> level);
                    int mh = Math.Max(1, height >> level);
                    int srcBytes = GetRawMipSliceBytes(unityFormat, mw, mh);
                    int dstBytes = checked(mw * mh * bytesPerPixel);
                    var srcSpan = raw.AsSpan(srcOffset, srcBytes);
                    var dstSpan = pixels.AsSpan(dstOffset, dstBytes);
                    if (isEac)
                    {
                        DecodeEacSlice(unityFormat, srcSpan, mw, mh, dstSpan);
                    }
                    else if (isAstcHdr)
                    {
                        DecodeAstcHdrToRgba16Float(srcSpan, mw, mh, astcBw, astcBh, dstSpan);
                    }
                    else if (isSignedBc6h)
                    {
                        DecodeBc6hToRgba16Float(srcSpan, mw, mh, dstSpan, isSigned: true);
                    }
                    else
                    {
                        DecodeSnorm8ToRgba16Float(srcSpan, mw, mh, array.m_GraphicsFormat, dstSpan);
                    }
                    srcOffset += srcBytes;
                    dstOffset += dstBytes;
                }
            }
            else
            {
                var sliceBytes = new byte[sliceStride];
                Buffer.BlockCopy(raw, srcSliceStart, sliceBytes, 0, sliceStride);
                var sliceTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                sliceTex.m_Name = array.m_Name;
                sliceTex.m_Width = width;
                sliceTex.m_Height = height;
                sliceTex.m_MipCount = effectiveMips;
                sliceTex.m_TextureFormat = unityFormat;
                sliceTex.version = array.version ?? [2022, 3, 0];
                sliceTex.platform = array.platform;
                sliceTex.image_data = new ResourceReader(sliceBytes);

                for (int level = 0; level < effectiveMips; level++)
                {
                    int mw = Math.Max(1, width >> level);
                    int mh = Math.Max(1, height >> level);
                    int dstBytes = checked(mw * mh * 16);
                    Span<float> mipFloats = MemoryMarshal.Cast<byte, float>(pixels.AsSpan(dstOffset, dstBytes));
                    if (!HdrTextureExporter.TryDecodeLinearRgbaFloatInto(sliceTex, mipFloats, out int w, out int h, flipVertical: false, mipLevel: level)
                        || w != mw || h != mh)
                    {
                        throw new InvalidDataException($"Could not preserve precision for Texture2DArray '{array.m_Name}' slice {slice} mip {level}.");
                    }
                    dstOffset += dstBytes;
                }
            }
        }

        result = new ShaderPreviewTexture(
            width, height, effectiveMips, outFormat, bytesPerPixel, BlockCompressed: false, pixels,
            filterMode, wrapU, aniso, mipBias, ArraySize: slices,
            Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: false, WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
        return true;
    }

    internal static bool TryReadHighPrecisionTexture3D(
        Texture3D volume,
        ResourceReader dataReader,
        TextureFormat unityFormat,
        int width,
        int height,
        int depth,
        int mips,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        string? assetCacheKey,
        out ShaderPreviewTexture result)
    {
        result = default!;
        bool isSignedBc6h = unityFormat == TextureFormat.BC6H && volume.m_GraphicsFormat == 107;
        bool isSignedSnorm8 = volume.m_GraphicsFormat != 0 && IsSignedSnorm8GraphicsFormat(volume.m_GraphicsFormat);
        bool isAstcHdr = TryGetAstcHdrBlockSize(unityFormat, out int astcBw, out int astcBh);
        bool isEac = TryGetEacFallbackSpec(unityFormat, out PreviewTextureFormat eacFormat, out int eacBpp);
        if (!isSignedSnorm8 && !isSignedBc6h && !isAstcHdr && !isEac && !IsHighPrecisionFallbackFormat(unityFormat))
        {
            return false;
        }

        byte[] raw = dataReader.GetData();
        int effectiveMips = Math.Max(1, mips);
        long totalRawBytes = ComputeRaw3DChainBytes(unityFormat, width, height, depth, effectiveMips);
        long mip0RawBytes = (long)GetRawMipSliceBytes(unityFormat, width, height) * depth;
        if (effectiveMips > 1 && raw.Length < totalRawBytes && raw.Length >= mip0RawBytes)
        {
            effectiveMips = 1;
            totalRawBytes = mip0RawBytes;
        }
        if (raw.Length < totalRawBytes)
        {
            throw new InvalidDataException($"Truncated high-precision Texture3D '{volume.m_Name}' ({unityFormat}).");
        }

        bool outputHalf = isAstcHdr || isSignedBc6h || isSignedSnorm8;
        PreviewTextureFormat outFormat = isEac
            ? eacFormat
            : (outputHalf ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba32Float);
        int bytesPerPixel = isEac ? eacBpp : (outputHalf ? 8 : 16);

        long totalOutBytes = 0;
        for (int level = 0; level < effectiveMips; level++)
        {
            int mw = Math.Max(1, width >> level);
            int mh = Math.Max(1, height >> level);
            int md = Math.Max(1, depth >> level);
            totalOutBytes = checked(totalOutBytes + (long)mw * mh * md * bytesPerPixel);
        }
        if (totalOutBytes <= 0 || totalOutBytes > Array.MaxLength)
        {
            throw new InvalidDataException($"High-precision Texture3D '{volume.m_Name}' exceeds the maximum managed buffer length.");
        }

        var pixels = new byte[(int)totalOutBytes];
        int srcOffset = 0;
        int dstOffset = 0;
        for (int level = 0; level < effectiveMips; level++)
        {
            int mw = Math.Max(1, width >> level);
            int mh = Math.Max(1, height >> level);
            int md = Math.Max(1, depth >> level);
            int srcSliceBytes = GetRawMipSliceBytes(unityFormat, mw, mh);
            int dstSliceBytes = checked(mw * mh * bytesPerPixel);
            for (int z = 0; z < md; z++)
            {
                var srcSpan = raw.AsSpan(srcOffset, srcSliceBytes);
                var dstSpan = pixels.AsSpan(dstOffset, dstSliceBytes);
                if (isEac)
                {
                    DecodeEacSlice(unityFormat, srcSpan, mw, mh, dstSpan);
                }
                else if (isAstcHdr)
                {
                    DecodeAstcHdrToRgba16Float(srcSpan, mw, mh, astcBw, astcBh, dstSpan);
                }
                else if (isSignedBc6h)
                {
                    DecodeBc6hToRgba16Float(srcSpan, mw, mh, dstSpan, isSigned: true);
                }
                else if (isSignedSnorm8)
                {
                    DecodeSnorm8ToRgba16Float(srcSpan, mw, mh, volume.m_GraphicsFormat, dstSpan);
                }
                else
                {
                    var sliceCopy = srcSpan.ToArray();
                    var sliceTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                    sliceTex.m_Name = volume.m_Name;
                    sliceTex.m_Width = mw;
                    sliceTex.m_Height = mh;
                    sliceTex.m_MipCount = 1;
                    sliceTex.m_TextureFormat = unityFormat;
                    sliceTex.version = volume.version ?? [2022, 3, 0];
                    sliceTex.platform = volume.platform;
                    sliceTex.image_data = new ResourceReader(sliceCopy);
                    Span<float> sliceFloats = MemoryMarshal.Cast<byte, float>(dstSpan);
                    if (!HdrTextureExporter.TryDecodeLinearRgbaFloatInto(sliceTex, sliceFloats, out int w, out int h, flipVertical: false, mipLevel: 0)
                        || w != mw || h != mh)
                    {
                        throw new InvalidDataException($"Could not preserve precision for Texture3D '{volume.m_Name}' mip {level} slice {z}.");
                    }
                }
                srcOffset += srcSliceBytes;
                dstOffset += dstSliceBytes;
            }
        }

        result = new ShaderPreviewTexture(
            width, height, effectiveMips, outFormat, bytesPerPixel, BlockCompressed: false, pixels,
            filterMode, wrapU, aniso, mipBias, ArraySize: 1, VolumeDepth: depth,
            Dimension: ShaderPreviewTextureDimension.Texture3D, Srgb: false, WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
        return true;
    }

    internal static bool TryReadHighPrecisionTexture3DMipChainToRgba8(
        Texture3D volume,
        ResourceReader dataReader,
        TextureFormat unityFormat,
        int width,
        int height,
        int depth,
        int mips,
        int filterMode,
        int wrapU,
        int wrapV,
        int wrapW,
        int aniso,
        float mipBias,
        bool linearColorSpace,
        bool isSrgbAuthored,
        string? assetCacheKey,
        out ShaderPreviewTexture result)
    {
        byte[] raw = dataReader.GetData();
        int effectiveMips = Math.Max(1, mips);
        long totalRawBytes = ComputeRaw3DChainBytes(unityFormat, width, height, depth, effectiveMips);
        long mip0RawBytes = (long)GetRawMipSliceBytes(unityFormat, width, height) * depth;
        if (effectiveMips > 1 && raw.Length < totalRawBytes && raw.Length >= mip0RawBytes)
        {
            effectiveMips = 1;
            totalRawBytes = mip0RawBytes;
        }
        if (raw.Length < totalRawBytes)
        {
            throw new InvalidDataException($"Invalid {depth}-slice Texture3D layout on '{volume.m_Name}' ({unityFormat}).");
        }

        long totalRgbaBytesLong = 0;
        for (int level = 0; level < effectiveMips; level++)
        {
            int mw = Math.Max(1, width >> level);
            int mh = Math.Max(1, height >> level);
            int md = Math.Max(1, depth >> level);
            totalRgbaBytesLong = checked(totalRgbaBytesLong + (long)mw * mh * md * 4L);
        }
        if (totalRgbaBytesLong <= 0 || totalRgbaBytesLong > Array.MaxLength)
        {
            throw new InvalidDataException($"Decoded Texture3D '{volume.m_Name}' exceeds the maximum managed buffer length.");
        }

        var decoded = new byte[(int)totalRgbaBytesLong];
        int srcOffset = 0;
        int dstOffset = 0;
        for (int level = 0; level < effectiveMips; level++)
        {
            int mw = Math.Max(1, width >> level);
            int mh = Math.Max(1, height >> level);
            int md = Math.Max(1, depth >> level);
            int srcSliceBytes = GetRawMipSliceBytes(unityFormat, mw, mh);
            if (unityFormat is TextureFormat.PVRTC_RGB2 or TextureFormat.PVRTC_RGBA2 or TextureFormat.PVRTC_RGB4 or TextureFormat.PVRTC_RGBA4
                && srcSliceBytes > 0 && srcSliceBytes < 32)
            {
                srcSliceBytes = 32;
            }
            int dstSliceBytes = checked(mw * mh * 4);
            var sliceBytes = new byte[srcSliceBytes];
            for (int z = 0; z < md; z++)
            {
                Buffer.BlockCopy(raw, srcOffset, sliceBytes, 0, srcSliceBytes);
                var sliceTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                sliceTex.m_Name = volume.m_Name;
                sliceTex.m_Width = mw;
                sliceTex.m_Height = mh;
                sliceTex.m_TextureFormat = unityFormat;
                sliceTex.version = volume.version ?? [2022, 3, 0];
                sliceTex.platform = volume.platform;
                sliceTex.image_data = new ResourceReader(sliceBytes);

                var converter = new Texture2DConverter(sliceTex);
                if (!converter.CanDecode())
                {
                    throw new NotSupportedException($"Unsupported preview Texture3D format {unityFormat} on '{volume.m_Name}'.");
                }
                if (!TryDecodeTexture2D(converter, decoded.AsSpan(dstOffset, dstSliceBytes), unityFormat, volume.m_Name))
                {
                    throw new InvalidDataException($"Failed to decode slice {z} of {unityFormat} Texture3D '{volume.m_Name}' mip {level}.");
                }
                srcOffset += srcSliceBytes;
                dstOffset += dstSliceBytes;
            }
        }

        Texture2DConverter.SwizzleRgbaBgra(decoded, decoded);
        bool decodedSrgb = linearColorSpace && isSrgbAuthored && !IsLinearOnlyTextureFormat(unityFormat);
        result = new ShaderPreviewTexture(width, height, MipCount: effectiveMips, PreviewTextureFormat.Rgba8Unorm, BytesPerBlock: 4,
            BlockCompressed: false, decoded, filterMode, wrapU, aniso, mipBias,
            ArraySize: 1, VolumeDepth: depth, Dimension: ShaderPreviewTextureDimension.Texture3D, Srgb: decodedSrgb,
            WrapV: wrapV, WrapW: wrapW)
        {
            AssetCacheKey = assetCacheKey
        };
        return true;
    }

    internal static byte[] UnpackCrunchedMips(string name, byte[] data, int width, int height, int mips, int bytesPerBlock)
    {
        var mipLengths = new int[mips];
        long total = 0;
        for (int level = 0; level < mips; level++)
        {
            long columns = ((long)Math.Max(1, width >> level) + 3L) / 4L;
            long rows = ((long)Math.Max(1, height >> level) + 3L) / 4L;
            long mipLen = checked(columns * rows * bytesPerBlock);
            if (mipLen <= 0 || mipLen > Array.MaxLength)
            {
                throw new InvalidDataException($"Crunch texture '{name}' mip {level} exceeds the maximum managed buffer length.");
            }
            mipLengths[level] = (int)mipLen;
            total = checked(total + mipLen);
        }
        if (total <= 0 || total > Array.MaxLength)
        {
            throw new InvalidDataException($"Crunch texture '{name}' exceeds the maximum managed buffer length.");
        }
        var result = new byte[(int)total];
        int offset = 0;
        for (int level = 0; level < mipLengths.Length; level++)
        {
            byte[]? mip = TextureDecoder.UnpackCrunchMip(data, (uint)level);
            if (mip == null || mip.Length != mipLengths[level])
            {
                throw new InvalidDataException($"Could not unpack Crunch texture '{name}' at mip {level}.");
            }
            mip.CopyTo(result, offset);
            offset += mip.Length;
        }
        return result;
    }

    private static class AstcHdrBlockDecoder
    {
        private static readonly byte[] BitReverseTable = BuildBitReverseTable();
        private static readonly int[] WeightPrecTableA = [0, 0, 0, 3, 0, 5, 3, 0, 0, 0, 5, 3, 0, 5, 3, 0];
        private static readonly int[] WeightPrecTableB = [0, 0, 1, 0, 2, 0, 1, 3, 0, 0, 1, 2, 4, 2, 3, 5];
        private static readonly int[] CemTableA = [0, 3, 5, 0, 3, 5, 0, 3, 5, 0, 3, 5, 0, 3, 5, 0, 3, 0, 0];
        private static readonly int[] CemTableB = [8, 6, 5, 7, 5, 4, 6, 4, 3, 5, 3, 2, 4, 2, 1, 3, 1, 2, 1];
        private static readonly int[] EndpointTritsScale = [0, 204, 93, 44, 22, 11, 5];
        private static readonly int[] EndpointQuintsScale = [0, 113, 54, 26, 13, 6];
        private static readonly byte[] Mt = [0, 2, 4, 5, 7];
        private static readonly byte[] Mq = [0, 3, 5];
        private static readonly byte[,] TritsTable =
        {
            {0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 0, 0,
             1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 1, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1,
             2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2,
             2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0,
             0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0,
             1, 2, 2, 0, 1, 2, 1, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1,
             2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 1, 2, 2},
            {0, 0, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 2, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1,
             1, 1, 0, 2, 2, 2, 0, 2, 2, 2, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 0, 0, 0, 0, 0, 1, 1, 1, 0, 2, 2,
             2, 0, 2, 2, 2, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 1, 2, 2, 2, 0, 0, 0, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 2,
             0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 1, 2, 2, 2, 0, 0, 0, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 2, 0, 0, 0, 0, 1,
             1, 1, 1, 1, 2, 2, 2, 1, 0, 0, 0, 1, 0, 0, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 2, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2,
             2, 2, 1, 1, 1, 1, 1, 0, 0, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 2, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 1, 2, 2,
             2, 1, 0, 0, 0, 0, 1, 1, 1, 0, 2, 2, 2, 0, 2, 2, 2, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 1, 2, 2, 2, 1},
            {0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 2, 2, 2, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0,
             0, 0, 2, 0, 0, 0, 2, 2, 2, 2, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0,
             0, 2, 2, 2, 2, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 2, 2, 2,
             2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 2, 2, 2, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 2, 2, 2, 2, 1, 1, 1, 2,
             1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 2, 2, 2, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1,
             1, 1, 2, 1, 1, 1, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 2, 2, 2, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1,
             1, 2, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 2, 2, 2, 2, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 2, 2, 2, 2},
            {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 2, 2, 1, 1, 1, 1, 1,
             1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
             2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
             0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
             1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
             2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2},
            {0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 2, 2, 0, 0, 0, 0, 0,
             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 2, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
             2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
             1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
             1, 1, 1, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2,
             2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2}
        };

        private static readonly byte[,] QuintsTable =
        {
            {0, 1, 2, 3, 4, 0, 4, 4, 0, 1, 2, 3, 4, 1, 4, 4, 0, 1, 2, 3, 4, 2, 4, 4, 0, 1, 2, 3, 4, 3, 4, 4,
             0, 1, 2, 3, 4, 0, 4, 0, 0, 1, 2, 3, 4, 1, 4, 1, 0, 1, 2, 3, 4, 2, 4, 2, 0, 1, 2, 3, 4, 3, 4, 3,
             0, 1, 2, 3, 4, 0, 2, 3, 0, 1, 2, 3, 4, 1, 2, 3, 0, 1, 2, 3, 4, 2, 2, 3, 0, 1, 2, 3, 4, 3, 2, 3,
             0, 1, 2, 3, 4, 0, 0, 1, 0, 1, 2, 3, 4, 1, 0, 1, 0, 1, 2, 3, 4, 2, 0, 1, 0, 1, 2, 3, 4, 3, 0, 1},
            {0, 0, 0, 0, 0, 4, 4, 4, 1, 1, 1, 1, 1, 4, 4, 4, 2, 2, 2, 2, 2, 4, 4, 4, 3, 3, 3, 3, 3, 4, 4, 4,
             0, 0, 0, 0, 0, 4, 0, 4, 1, 1, 1, 1, 1, 4, 1, 4, 2, 2, 2, 2, 2, 4, 2, 4, 3, 3, 3, 3, 3, 4, 3, 4,
             0, 0, 0, 0, 0, 4, 0, 0, 1, 1, 1, 1, 1, 4, 1, 1, 2, 2, 2, 2, 2, 4, 2, 2, 3, 3, 3, 3, 3, 4, 3, 3,
             0, 0, 0, 0, 0, 4, 0, 0, 1, 1, 1, 1, 1, 4, 1, 1, 2, 2, 2, 2, 2, 4, 2, 2, 3, 3, 3, 3, 3, 4, 3, 3},
            {0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 1, 4, 0, 0, 0, 0, 0, 0, 2, 4, 0, 0, 0, 0, 0, 0, 3, 4,
             1, 1, 1, 1, 1, 1, 4, 4, 1, 1, 1, 1, 1, 1, 4, 4, 1, 1, 1, 1, 1, 1, 4, 4, 1, 1, 1, 1, 1, 1, 4, 4,
             2, 2, 2, 2, 2, 2, 4, 4, 2, 2, 2, 2, 2, 2, 4, 4, 2, 2, 2, 2, 2, 2, 4, 4, 2, 2, 2, 2, 2, 2, 4, 4,
             3, 3, 3, 3, 3, 3, 4, 4, 3, 3, 3, 3, 3, 3, 4, 4, 3, 3, 3, 3, 3, 3, 4, 4, 3, 3, 3, 3, 3, 3, 4, 4}
        };

        private static byte[] BuildBitReverseTable()
        {
            var table = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                int v = i;
                int r = 0;
                for (int b = 0; b < 8; b++)
                {
                    r = (r << 1) | (v & 1);
                    v >>= 1;
                }
                table[i] = (byte)r;
            }
            return table;
        }

        private struct IntSeqItem
        {
            public int Bits;
            public int NonBits;
        }

        private sealed class BlockState
        {
            public int Bw;
            public int Bh;
            public int Width;
            public int Height;
            public int PartNum;
            public bool DualPlane;
            public int PlaneSelector;
            public int WeightRange;
            public int WeightNum;
            public readonly int[] Cem = new int[4];
            public int CemRange;
            public int EndpointValueNum;
            public readonly int[] Endpoints = new int[32];
            public readonly int[] Weights0 = new int[144];
            public readonly int[] Weights1 = new int[144];
            public readonly int[] Partition = new int[144];
        }

        private static ulong GetBits64(ReadOnlySpan<byte> buf, int bit, int len)
        {
            if (len <= 0 || len > 64 || bit < 0 || bit >= 128) return 0;
            ulong mask = len == 64 ? ulong.MaxValue : (1UL << len) - 1UL;
            ulong lo = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(buf);
            ulong hi = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(8, 8));
            if (bit >= 64) return (hi >> (bit - 64)) & mask;
            if (bit == 0) return lo & mask;
            if (bit + len <= 64) return (lo >> bit) & mask;
            return ((lo >> bit) | (hi << (64 - bit))) & mask;
        }

        private static int GetBits(ReadOnlySpan<byte> buf, int bit, int len) =>
            len <= 0 || len > 32 || bit < 0 || bit > 128 - len ? 0 : (int)GetBits64(buf, bit, len);

        private static ushort ReadU16Le(ReadOnlySpan<byte> buf, int offset) =>
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(offset, 2));

        private static int Clamp8(int n) => Math.Clamp(n, 0, 255);
        private static int ClampHdr(int n) => Math.Clamp(n, 0, 0xfff);

        private static void BitTransferSigned(ref int a, ref int b)
        {
            b = (b >> 1) | (a & 0x80);
            a = (a >> 1) & 0x3f;
            if ((a & 0x20) != 0) a -= 0x40;
        }

        private static void SetEndpoint(int[] ep, int p, int r1, int g1, int b1, int a1, int r2, int g2, int b2, int a2)
        {
            int o = p * 8;
            ep[o] = r1; ep[o + 1] = g1; ep[o + 2] = b1; ep[o + 3] = a1;
            ep[o + 4] = r2; ep[o + 5] = g2; ep[o + 6] = b2; ep[o + 7] = a2;
        }

        private static void SetEndpointClamp(int[] ep, int p, int r1, int g1, int b1, int a1, int r2, int g2, int b2, int a2) =>
            SetEndpoint(ep, p, Clamp8(r1), Clamp8(g1), Clamp8(b1), Clamp8(a1), Clamp8(r2), Clamp8(g2), Clamp8(b2), Clamp8(a2));

        private static void SetEndpointBlue(int[] ep, int p, int r1, int g1, int b1, int a1, int r2, int g2, int b2, int a2) =>
            SetEndpoint(ep, p, (r1 + b1) >> 1, (g1 + b1) >> 1, b1, a1, (r2 + b2) >> 1, (g2 + b2) >> 1, b2, a2);

        private static void SetEndpointBlueClamp(int[] ep, int p, int r1, int g1, int b1, int a1, int r2, int g2, int b2, int a2) =>
            SetEndpointClamp(ep, p, (r1 + b1) >> 1, (g1 + b1) >> 1, b1, a1, (r2 + b2) >> 1, (g2 + b2) >> 1, b2, a2);

        private static void SetEndpointHdrClamp(int[] ep, int p, int r1, int g1, int b1, int a1, int r2, int g2, int b2, int a2) =>
            SetEndpoint(ep, p, ClampHdr(r1), ClampHdr(g1), ClampHdr(b1), ClampHdr(a1), ClampHdr(r2), ClampHdr(g2), ClampHdr(b2), ClampHdr(a2));

        private static void DecodeIntSeq(ReadOnlySpan<byte> buf, int offset, int a, int b, int count, bool reverse, Span<IntSeqItem> output)
        {
            if (count <= 0) return;
            Span<byte> revBuf = stackalloc byte[16];
            scoped ReadOnlySpan<byte> src = buf;
            if (reverse)
            {
                for (int i = 0; i < 16; i++) revBuf[i] = BitReverseTable[buf[15 - i]];
                src = revBuf;
                offset = 128 - offset;
            }

            int n = 0;
            if (a == 3)
            {
                int mask = (1 << b) - 1;
                int blockCount = (count + 4) / 5;
                int lastCount = (count + 4) % 5 + 1;
                int blockSize = 8 + 5 * b;
                int lastSize = (blockSize * lastCount + 4) / 5;
                for (int i = 0, p = offset; i < blockCount; i++, p += blockSize)
                {
                    ulong d = GetBits64(src, p, i < blockCount - 1 ? blockSize : lastSize);
                    int x = (int)(((d >> b) & 3) | ((d >> (b * 2)) & 0xc) | ((d >> (b * 3)) & 0x10) | ((d >> (b * 4)) & 0x60) | ((d >> (b * 5)) & 0x80));
                    for (int j = 0; j < 5 && n < count; j++, n++)
                    {
                        output[n] = new IntSeqItem { Bits = (int)((d >> (Mt[j] + b * j)) & (ulong)mask), NonBits = TritsTable[j, x] };
                    }
                }
            }
            else if (a == 5)
            {
                int mask = (1 << b) - 1;
                int blockCount = (count + 2) / 3;
                int lastCount = (count + 2) % 3 + 1;
                int blockSize = 7 + 3 * b;
                int lastSize = (blockSize * lastCount + 2) / 3;
                for (int i = 0, p = offset; i < blockCount; i++, p += blockSize)
                {
                    ulong d = GetBits64(src, p, i < blockCount - 1 ? blockSize : lastSize);
                    int x = (int)(((d >> b) & 7) | ((d >> (b * 2)) & 0x18) | ((d >> (b * 3)) & 0x60));
                    for (int j = 0; j < 3 && n < count; j++, n++)
                    {
                        output[n] = new IntSeqItem { Bits = (int)((d >> (Mq[j] + b * j)) & (ulong)mask), NonBits = QuintsTable[j, x] };
                    }
                }
            }
            else
            {
                for (int p = offset; n < count; n++, p += b)
                {
                    output[n] = new IntSeqItem { Bits = GetBits(src, p, b), NonBits = 0 };
                }
            }
        }

        private static bool DecodeBlockParams(ReadOnlySpan<byte> buf, BlockState state)
        {
            state.DualPlane = (buf[1] & 4) != 0;
            state.WeightRange = ((buf[0] >> 4) & 1) | ((buf[1] << 2) & 8);
            if ((buf[0] & 3) != 0)
            {
                state.WeightRange |= (buf[0] << 1) & 6;
                switch (buf[0] & 0x0c)
                {
                    case 0:
                        state.Width = ((ReadU16Le(buf, 0) >> 7) & 3) + 4;
                        state.Height = ((buf[0] >> 5) & 3) + 2;
                        break;
                    case 4:
                        state.Width = ((ReadU16Le(buf, 0) >> 7) & 3) + 8;
                        state.Height = ((buf[0] >> 5) & 3) + 2;
                        break;
                    case 8:
                        state.Width = ((buf[0] >> 5) & 3) + 2;
                        state.Height = ((ReadU16Le(buf, 0) >> 7) & 3) + 8;
                        break;
                    default:
                        if ((buf[1] & 1) != 0)
                        {
                            state.Width = ((buf[0] >> 7) & 1) + 2;
                            state.Height = ((buf[0] >> 5) & 3) + 2;
                        }
                        else
                        {
                            state.Width = ((buf[0] >> 5) & 3) + 2;
                            state.Height = ((buf[0] >> 7) & 1) + 6;
                        }
                        break;
                }
            }
            else
            {
                state.WeightRange |= (buf[0] >> 1) & 6;
                switch (ReadU16Le(buf, 0) & 0x180)
                {
                    case 0:
                        state.Width = 12;
                        state.Height = ((buf[0] >> 5) & 3) + 2;
                        break;
                    case 0x80:
                        state.Width = ((buf[0] >> 5) & 3) + 2;
                        state.Height = 12;
                        break;
                    case 0x100:
                        state.Width = ((buf[0] >> 5) & 3) + 6;
                        state.Height = ((buf[1] >> 1) & 3) + 6;
                        state.DualPlane = false;
                        state.WeightRange &= 7;
                        break;
                    default:
                        state.Width = (buf[0] & 0x20) != 0 ? 10 : 6;
                        state.Height = (buf[0] & 0x20) != 0 ? 6 : 10;
                        break;
                }
            }

            state.PartNum = ((buf[1] >> 3) & 3) + 1;
            if (state.PartNum == 4 && state.DualPlane) return false;
            if (state.Width < 2 || state.Height < 2 || state.Width > state.Bw || state.Height > state.Bh
                || state.WeightRange < 0 || state.WeightRange >= 16
                || (WeightPrecTableA[state.WeightRange] == 0 && WeightPrecTableB[state.WeightRange] == 0))
            {
                return false;
            }

            state.WeightNum = state.Width * state.Height * (state.DualPlane ? 2 : 1);
            if (state.WeightNum is <= 0 or > 64) return false;

            int weightBits = WeightPrecTableA[state.WeightRange] switch
            {
                3 => state.WeightNum * WeightPrecTableB[state.WeightRange] + (state.WeightNum * 8 + 4) / 5,
                5 => state.WeightNum * WeightPrecTableB[state.WeightRange] + (state.WeightNum * 7 + 2) / 3,
                _ => state.WeightNum * WeightPrecTableB[state.WeightRange]
            };
            if (weightBits is < 24 or > 96) return false;

            int configBits;
            int cemBase = 0;
            if (state.PartNum == 1)
            {
                state.Cem[0] = (ReadU16Le(buf, 1) >> 5) & 0x0f;
                configBits = 17;
            }
            else
            {
                cemBase = (ReadU16Le(buf, 2) >> 7) & 3;
                if (cemBase == 0)
                {
                    int cem = (buf[3] >> 1) & 0x0f;
                    for (int i = 0; i < state.PartNum; i++) state.Cem[i] = cem;
                    configBits = 29;
                }
                else
                {
                    for (int i = 0; i < state.PartNum; i++)
                    {
                        state.Cem[i] = (((buf[3] >> (i + 1)) & 1) + cemBase - 1) << 2;
                    }
                    switch (state.PartNum)
                    {
                        case 2:
                            state.Cem[0] |= (buf[3] >> 3) & 3;
                            state.Cem[1] |= GetBits(buf, 126 - weightBits, 2);
                            break;
                        case 3:
                            state.Cem[0] |= (buf[3] >> 4) & 1;
                            state.Cem[0] |= GetBits(buf, 122 - weightBits, 2) & 2;
                            state.Cem[1] |= GetBits(buf, 124 - weightBits, 2);
                            state.Cem[2] |= GetBits(buf, 126 - weightBits, 2);
                            break;
                        case 4:
                            for (int i = 0; i < 4; i++)
                            {
                                state.Cem[i] |= GetBits(buf, 120 + i * 2 - weightBits, 2);
                            }
                            break;
                    }
                    configBits = 25 + state.PartNum * 3;
                }
            }

            if (state.DualPlane)
            {
                configBits += 2;
                state.PlaneSelector = GetBits(buf, cemBase != 0 ? 130 - weightBits - state.PartNum * 3 : 126 - weightBits, 2);
            }

            int remainBits = 128 - configBits - weightBits;
            state.EndpointValueNum = 0;
            for (int i = 0; i < state.PartNum; i++)
            {
                state.EndpointValueNum += ((state.Cem[i] >> 1) & 6) + 2;
            }
            if (state.EndpointValueNum is <= 0 or > 32 || remainBits < state.EndpointValueNum) return false;

            state.CemRange = -1;
            for (int i = 0; i < CemTableA.Length; i++)
            {
                int endpointBits = CemTableA[i] switch
                {
                    3 => state.EndpointValueNum * CemTableB[i] + (state.EndpointValueNum * 8 + 4) / 5,
                    5 => state.EndpointValueNum * CemTableB[i] + (state.EndpointValueNum * 7 + 2) / 3,
                    _ => state.EndpointValueNum * CemTableB[i]
                };
                if (endpointBits <= remainBits)
                {
                    state.CemRange = i;
                    break;
                }
            }
            return state.CemRange >= 0;
        }

        private static void DecodeEndpointsHdr7(int[] ep, int part, ReadOnlySpan<int> v)
        {
            int modeVal = ((v[2] >> 4) & 0x8) | ((v[1] >> 5) & 0x4) | (v[0] >> 6);
            int majorComponent, mode;
            if ((modeVal & 0xc) != 0xc) { majorComponent = modeVal >> 2; mode = modeVal & 3; }
            else if (modeVal != 0xf) { majorComponent = modeVal & 3; mode = 4; }
            else { majorComponent = 0; mode = 5; }

            Span<int> c = [v[0] & 0x3f, v[1] & 0x1f, v[2] & 0x1f, v[3] & 0x1f];
            switch (mode)
            {
                case 0:
                    c[3] |= v[3] & 0x60;
                    c[0] |= ((v[3] >> 1) & 0x40) | ((v[2] << 1) & 0x80) | ((v[1] << 3) & 0x300) | ((v[2] << 5) & 0x400);
                    c[0] <<= 1; c[1] <<= 1; c[2] <<= 1; c[3] <<= 1;
                    break;
                case 1:
                    c[1] |= v[1] & 0x20;
                    c[2] |= v[2] & 0x20;
                    c[0] |= ((v[3] >> 1) & 0x40) | ((v[2] << 1) & 0x80) | ((v[1] << 2) & 0x100) | ((v[3] << 4) & 0x600);
                    c[0] <<= 1; c[1] <<= 1; c[2] <<= 1; c[3] <<= 1;
                    break;
                case 2:
                    c[3] |= v[3] & 0xe0;
                    c[0] |= ((v[2] << 1) & 0xc0) | ((v[1] << 3) & 0x300);
                    c[0] <<= 2; c[1] <<= 2; c[2] <<= 2; c[3] <<= 2;
                    break;
                case 3:
                    c[1] |= v[1] & 0x20;
                    c[2] |= v[2] & 0x20;
                    c[3] |= v[3] & 0x60;
                    c[0] |= ((v[3] >> 1) & 0x40) | ((v[2] << 1) & 0x80) | ((v[1] << 2) & 0x100);
                    c[0] <<= 3; c[1] <<= 3; c[2] <<= 3; c[3] <<= 3;
                    break;
                case 4:
                    c[1] |= v[1] & 0x60;
                    c[2] |= v[2] & 0x60;
                    c[3] |= v[3] & 0x20;
                    c[0] |= ((v[3] >> 1) & 0x40) | ((v[3] << 1) & 0x80);
                    c[0] <<= 4; c[1] <<= 4; c[2] <<= 4; c[3] <<= 4;
                    break;
                default:
                    c[1] |= v[1] & 0x60;
                    c[2] |= v[2] & 0x60;
                    c[3] |= v[3] & 0x60;
                    c[0] |= (v[3] >> 1) & 0x40;
                    c[0] <<= 5; c[1] <<= 5; c[2] <<= 5; c[3] <<= 5;
                    break;
            }
            if (mode != 5)
            {
                c[1] = c[0] - c[1];
                c[2] = c[0] - c[2];
            }
            if (majorComponent == 1)
                SetEndpointHdrClamp(ep, part, c[1] - c[3], c[0] - c[3], c[2] - c[3], 0x780, c[1], c[0], c[2], 0x780);
            else if (majorComponent == 2)
                SetEndpointHdrClamp(ep, part, c[2] - c[3], c[1] - c[3], c[0] - c[3], 0x780, c[2], c[1], c[0], 0x780);
            else
                SetEndpointHdrClamp(ep, part, c[0] - c[3], c[1] - c[3], c[2] - c[3], 0x780, c[0], c[1], c[2], 0x780);
        }

        private static void DecodeEndpointsHdr11(int[] ep, int part, ReadOnlySpan<int> v, int alpha1, int alpha2)
        {
            int majorComponent = (v[4] >> 7) | ((v[5] >> 6) & 2);
            if (majorComponent == 3)
            {
                SetEndpoint(ep, part, v[0] << 4, v[2] << 4, (v[4] << 5) & 0xfe0, alpha1, v[1] << 4, v[3] << 4, (v[5] << 5) & 0xfe0, alpha2);
                return;
            }
            int mode = (v[1] >> 7) | ((v[2] >> 6) & 2) | ((v[3] >> 5) & 4);
            int va = v[0] | ((v[1] << 2) & 0x100);
            int vb0 = v[2] & 0x3f;
            int vb1 = v[3] & 0x3f;
            int vc = v[1] & 0x3f;
            int vd0, vd1;
            switch (mode)
            {
                case 0 or 2:
                    vd0 = v[4] & 0x7f; if ((vd0 & 0x40) != 0) vd0 |= ~0x7f;
                    vd1 = v[5] & 0x7f; if ((vd1 & 0x40) != 0) vd1 |= ~0x7f;
                    break;
                case 1 or 3 or 5 or 7:
                    vd0 = v[4] & 0x3f; if ((vd0 & 0x20) != 0) vd0 |= ~0x3f;
                    vd1 = v[5] & 0x3f; if ((vd1 & 0x20) != 0) vd1 |= ~0x3f;
                    break;
                default:
                    vd0 = v[4] & 0x1f; if ((vd0 & 0x10) != 0) vd0 |= ~0x1f;
                    vd1 = v[5] & 0x1f; if ((vd1 & 0x10) != 0) vd1 |= ~0x1f;
                    break;
            }
            switch (mode)
            {
                case 0:
                    vb0 |= v[2] & 0x40; vb1 |= v[3] & 0x40;
                    break;
                case 1:
                    vb0 |= (v[2] & 0x40) | ((v[4] << 1) & 0x80);
                    vb1 |= (v[3] & 0x40) | ((v[5] << 1) & 0x80);
                    break;
                case 2:
                    va |= (v[2] << 3) & 0x200; vc |= v[3] & 0x40;
                    break;
                case 3:
                    va |= (v[4] << 3) & 0x200; vc |= v[5] & 0x40;
                    vb0 |= v[2] & 0x40; vb1 |= v[3] & 0x40;
                    break;
                case 4:
                    va |= ((v[4] << 4) & 0x200) | ((v[5] << 5) & 0x400);
                    vb0 |= (v[2] & 0x40) | ((v[4] << 1) & 0x80);
                    vb1 |= (v[3] & 0x40) | ((v[5] << 1) & 0x80);
                    break;
                case 5:
                    va |= ((v[2] << 3) & 0x200) | ((v[3] << 4) & 0x400);
                    vc |= (v[5] & 0x40) | ((v[4] << 1) & 0x80);
                    break;
                case 6:
                    va |= ((v[4] << 4) & 0x200) | ((v[5] << 5) & 0x400) | ((v[4] << 5) & 0x800);
                    vc |= v[5] & 0x40;
                    vb0 |= v[2] & 0x40; vb1 |= v[3] & 0x40;
                    break;
                default:
                    va |= ((v[2] << 3) & 0x200) | ((v[3] << 4) & 0x400) | ((v[4] << 5) & 0x800);
                    vc |= v[5] & 0x40;
                    break;
            }
            int shamt = (mode >> 1) ^ 3;
            va <<= shamt; vb0 <<= shamt; vb1 <<= shamt; vc <<= shamt;
            int mult = 1 << shamt;
            vd0 *= mult; vd1 *= mult;
            if (majorComponent == 1)
                SetEndpointHdrClamp(ep, part, va - vb0 - vc - vd0, va - vc, va - vb1 - vc - vd1, alpha1, va - vb0, va, va - vb1, alpha2);
            else if (majorComponent == 2)
                SetEndpointHdrClamp(ep, part, va - vb1 - vc - vd1, va - vb0 - vc - vd0, va - vc, alpha1, va - vb1, va - vb0, va, alpha2);
            else
                SetEndpointHdrClamp(ep, part, va - vc, va - vb0 - vc - vd0, va - vb1 - vc - vd1, alpha1, va, va - vb0, va - vb1, alpha2);
        }

        private static void DecodeEndpoints(ReadOnlySpan<byte> buf, BlockState state)
        {
            Span<IntSeqItem> seq = stackalloc IntSeqItem[32];
            Span<int> ev = stackalloc int[32];
            int cemA = CemTableA[state.CemRange];
            int cemB = CemTableB[state.CemRange];
            DecodeIntSeq(buf, state.PartNum == 1 ? 17 : 29, cemA, cemB, state.EndpointValueNum, reverse: false, seq);
            if (cemA == 3)
            {
                int c = EndpointTritsScale[cemB];
                for (int i = 0; i < state.EndpointValueNum; i++)
                {
                    int a = (seq[i].Bits & 1) * 0x1ff;
                    int x = seq[i].Bits >> 1;
                    int b = cemB switch
                    {
                        2 => 0b100010110 * x,
                        3 => (x << 7) | (x << 2) | x,
                        4 => (x << 6) | x,
                        5 => (x << 5) | (x >> 2),
                        6 => (x << 4) | (x >> 4),
                        _ => 0
                    };
                    ev[i] = (a & 0x80) | (((seq[i].NonBits * c + b) ^ a) >> 2);
                }
            }
            else if (cemA == 5)
            {
                int c = EndpointQuintsScale[cemB];
                for (int i = 0; i < state.EndpointValueNum; i++)
                {
                    int a = (seq[i].Bits & 1) * 0x1ff;
                    int x = seq[i].Bits >> 1;
                    int b = cemB switch
                    {
                        2 => 0b100001100 * x,
                        3 => (x << 7) | (x << 1) | (x >> 1),
                        4 => (x << 6) | (x >> 1),
                        5 => (x << 5) | (x >> 3),
                        _ => 0
                    };
                    ev[i] = (a & 0x80) | (((seq[i].NonBits * c + b) ^ a) >> 2);
                }
            }
            else
            {
                for (int i = 0; i < state.EndpointValueNum; i++)
                {
                    int s = seq[i].Bits;
                    ev[i] = cemB switch
                    {
                        1 => s * 0xff,
                        2 => s * 0x55,
                        3 => (s << 5) | (s << 2) | (s >> 1),
                        4 => (s << 4) | s,
                        5 => (s << 3) | (s >> 2),
                        6 => (s << 2) | (s >> 4),
                        7 => (s << 1) | (s >> 6),
                        _ => s
                    };
                }
            }

            int vOffset = 0;
            for (int p = 0; p < state.PartNum; p++)
            {
                int cem = state.Cem[p];
                var v = ev.Slice(vOffset);
                switch (cem)
                {
                    case 0:
                        SetEndpoint(state.Endpoints, p, v[0], v[0], v[0], 255, v[1], v[1], v[1], 255);
                        break;
                    case 1:
                        int l0 = (v[0] >> 2) | (v[1] & 0xc0);
                        int l1 = Clamp8(l0 + (v[1] & 0x3f));
                        SetEndpoint(state.Endpoints, p, l0, l0, l0, 255, l1, l1, l1, 255);
                        break;
                    case 2:
                        int y0, y1;
                        if (v[0] <= v[1]) { y0 = v[0] << 4; y1 = v[1] << 4; }
                        else { y0 = (v[1] << 4) + 8; y1 = (v[0] << 4) - 8; }
                        SetEndpoint(state.Endpoints, p, y0, y0, y0, 0x780, y1, y1, y1, 0x780);
                        break;
                    case 3:
                        int hy0, d;
                        if ((v[0] & 0x80) != 0) { hy0 = ((v[1] & 0xe0) << 4) | ((v[0] & 0x7f) << 2); d = (v[1] & 0x1f) << 2; }
                        else { hy0 = ((v[1] & 0xf0) << 4) | ((v[0] & 0x7f) << 1); d = (v[1] & 0x0f) << 1; }
                        int hy1 = ClampHdr(hy0 + d);
                        SetEndpoint(state.Endpoints, p, hy0, hy0, hy0, 0x780, hy1, hy1, hy1, 0x780);
                        break;
                    case 4:
                        SetEndpoint(state.Endpoints, p, v[0], v[0], v[0], v[2], v[1], v[1], v[1], v[3]);
                        break;
                    case 5:
                        BitTransferSigned(ref v[1], ref v[0]);
                        BitTransferSigned(ref v[3], ref v[2]);
                        SetEndpointClamp(state.Endpoints, p, v[0], v[0], v[0], v[2], v[0] + v[1], v[0] + v[1], v[0] + v[1], v[2] + v[3]);
                        break;
                    case 6:
                        SetEndpoint(state.Endpoints, p, (v[0] * v[3]) >> 8, (v[1] * v[3]) >> 8, (v[2] * v[3]) >> 8, 255, v[0], v[1], v[2], 255);
                        break;
                    case 7:
                        DecodeEndpointsHdr7(state.Endpoints, p, v);
                        break;
                    case 8:
                        if (v[0] + v[2] + v[4] <= v[1] + v[3] + v[5])
                            SetEndpoint(state.Endpoints, p, v[0], v[2], v[4], 255, v[1], v[3], v[5], 255);
                        else
                            SetEndpointBlue(state.Endpoints, p, v[1], v[3], v[5], 255, v[0], v[2], v[4], 255);
                        break;
                    case 9:
                        BitTransferSigned(ref v[1], ref v[0]);
                        BitTransferSigned(ref v[3], ref v[2]);
                        BitTransferSigned(ref v[5], ref v[4]);
                        if (v[1] + v[3] + v[5] >= 0)
                            SetEndpointClamp(state.Endpoints, p, v[0], v[2], v[4], 255, v[0] + v[1], v[2] + v[3], v[4] + v[5], 255);
                        else
                            SetEndpointBlueClamp(state.Endpoints, p, v[0] + v[1], v[2] + v[3], v[4] + v[5], 255, v[0], v[2], v[4], 255);
                        break;
                    case 10:
                        SetEndpoint(state.Endpoints, p, (v[0] * v[3]) >> 8, (v[1] * v[3]) >> 8, (v[2] * v[3]) >> 8, v[4], v[0], v[1], v[2], v[5]);
                        break;
                    case 11:
                        DecodeEndpointsHdr11(state.Endpoints, p, v, 0x780, 0x780);
                        break;
                    case 12:
                        if (v[0] + v[2] + v[4] <= v[1] + v[3] + v[5])
                            SetEndpoint(state.Endpoints, p, v[0], v[2], v[4], v[6], v[1], v[3], v[5], v[7]);
                        else
                            SetEndpointBlue(state.Endpoints, p, v[1], v[3], v[5], v[7], v[0], v[2], v[4], v[6]);
                        break;
                    case 13:
                        BitTransferSigned(ref v[1], ref v[0]);
                        BitTransferSigned(ref v[3], ref v[2]);
                        BitTransferSigned(ref v[5], ref v[4]);
                        BitTransferSigned(ref v[7], ref v[6]);
                        if (v[1] + v[3] + v[5] >= 0)
                            SetEndpointClamp(state.Endpoints, p, v[0], v[2], v[4], v[6], v[0] + v[1], v[2] + v[3], v[4] + v[5], v[6] + v[7]);
                        else
                            SetEndpointBlueClamp(state.Endpoints, p, v[0] + v[1], v[2] + v[3], v[4] + v[5], v[6] + v[7], v[0], v[2], v[4], v[6]);
                        break;
                    case 14:
                        DecodeEndpointsHdr11(state.Endpoints, p, v, v[6], v[7]);
                        break;
                    case 15:
                        int mode = ((v[6] >> 7) & 1) | ((v[7] >> 6) & 2);
                        int a0 = v[6] & 0x7f;
                        int a1 = v[7] & 0x7f;
                        if (mode == 3)
                        {
                            DecodeEndpointsHdr11(state.Endpoints, p, v, a0 << 5, a1 << 5);
                        }
                        else
                        {
                            a0 |= (a1 << (mode + 1)) & 0x780;
                            a1 = ((a1 & (0x3f >> mode)) ^ (0x20 >> mode)) - (0x20 >> mode);
                            a0 <<= 4 - mode;
                            a1 <<= 4 - mode;
                            DecodeEndpointsHdr11(state.Endpoints, p, v, a0, ClampHdr(a0 + a1));
                        }
                        break;
                }
                vOffset += (cem / 4 + 1) * 2;
            }
        }

        private static void DecodeWeights(ReadOnlySpan<byte> buf, BlockState state)
        {
            Span<IntSeqItem> seq = stackalloc IntSeqItem[64];
            Span<int> wv = stackalloc int[64];
            int wpA = WeightPrecTableA[state.WeightRange];
            int wpB = WeightPrecTableB[state.WeightRange];
            DecodeIntSeq(buf, 128, wpA, wpB, state.WeightNum, reverse: true, seq);

            if (wpA == 0)
            {
                for (int i = 0; i < state.WeightNum; i++)
                {
                    int s = seq[i].Bits;
                    int w = wpB switch
                    {
                        1 => s != 0 ? 63 : 0,
                        2 => (s << 4) | (s << 2) | s,
                        3 => (s << 3) | s,
                        4 => (s << 2) | (s >> 2),
                        5 => (s << 1) | (s >> 4),
                        _ => 0
                    };
                    wv[i] = w > 32 ? w + 1 : w;
                }
            }
            else if (wpB == 0)
            {
                int scale = wpA == 3 ? 32 : 16;
                for (int i = 0; i < state.WeightNum; i++) wv[i] = seq[i].NonBits * scale;
            }
            else
            {
                for (int i = 0; i < state.WeightNum; i++)
                {
                    int w;
                    if (wpA == 3)
                    {
                        w = wpB switch
                        {
                            1 => seq[i].NonBits * 50,
                            2 => seq[i].NonBits * 23 + ((seq[i].Bits & 2) != 0 ? 0b1000101 : 0),
                            3 => seq[i].NonBits * 11 + (((seq[i].Bits << 4) | (seq[i].Bits >> 1)) & 0b1100011),
                            _ => 0
                        };
                    }
                    else
                    {
                        w = wpB switch
                        {
                            1 => seq[i].NonBits * 28,
                            2 => seq[i].NonBits * 13 + ((seq[i].Bits & 2) != 0 ? 0b1000010 : 0),
                            _ => 0
                        };
                    }
                    int a = (seq[i].Bits & 1) * 0x7f;
                    w = (a & 0x20) | ((w ^ a) >> 2);
                    wv[i] = w > 32 ? w + 1 : w;
                }
            }

            int pn = state.DualPlane ? 2 : 1;
            if (state.Width == state.Bw && state.Height == state.Bh && state.Bw <= 10 && state.Bh <= 10)
            {
                int count = state.Bw * state.Bh;
                if (pn == 1)
                {
                    for (int i = 0; i < count; i++) state.Weights0[i] = i < state.WeightNum ? wv[i] : 0;
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        int i0 = i * 2;
                        int i1 = i0 + 1;
                        state.Weights0[i] = i0 < state.WeightNum ? wv[i0] : 0;
                        state.Weights1[i] = i1 < state.WeightNum ? wv[i1] : 0;
                    }
                }
                return;
            }

            int ds = (1024 + state.Bw / 2) / (state.Bw - 1);
            int dt = (1024 + state.Bh / 2) / (state.Bh - 1);
            Span<int> fsArr = stackalloc int[12];
            Span<int> vsArr = stackalloc int[12];
            for (int s = 0; s < state.Bw; s++)
            {
                int gs = (ds * s * (state.Width - 1) + 32) >> 6;
                fsArr[s] = gs & 0x0f;
                vsArr[s] = gs >> 4;
            }

            for (int t = 0, idx = 0; t < state.Bh; t++)
            {
                int gt = (dt * t * (state.Height - 1) + 32) >> 6;
                int ft = gt & 0x0f;
                int vtRow = (gt >> 4) * state.Width;
                for (int s = 0; s < state.Bw; s++, idx++)
                {
                    int fs = fsArr[s];
                    int v = vsArr[s] + vtRow;
                    int w11 = (fs * ft + 8) >> 4;
                    int w10 = ft - w11;
                    int w01 = fs - w11;
                    int w00 = 16 - fs - ft + w11;
                    for (int p = 0; p < pn; p++)
                    {
                        int i00 = v * pn + p;
                        int i01 = (v + 1) * pn + p;
                        int i10 = (v + state.Width) * pn + p;
                        int i11 = (v + state.Width + 1) * pn + p;
                        int p00 = (uint)i00 < (uint)state.WeightNum ? wv[i00] : 0;
                        int p01 = fs > 0 && (uint)i01 < (uint)state.WeightNum ? wv[i01] : 0;
                        int p10 = ft > 0 && (uint)i10 < (uint)state.WeightNum ? wv[i10] : 0;
                        int p11 = fs > 0 && ft > 0 && (uint)i11 < (uint)state.WeightNum ? wv[i11] : 0;
                        int blended = (p00 * w00 + p01 * w01 + p10 * w10 + p11 * w11 + 8) >> 4;
                        if (p == 0) state.Weights0[idx] = blended;
                        else state.Weights1[idx] = blended;
                    }
                }
            }
        }

        private static void SelectPartition(ReadOnlySpan<byte> buf, BlockState state)
        {
            bool smallBlock = state.Bw * state.Bh < 31;
            int seed = GetBits(buf, 13, 10) | ((state.PartNum - 1) << 10);
            uint rnum = unchecked((uint)seed);
            rnum ^= rnum >> 15;
            rnum -= rnum << 17;
            rnum += rnum << 7;
            rnum += rnum << 4;
            rnum ^= rnum >> 5;
            rnum += rnum << 16;
            rnum ^= rnum >> 7;
            rnum ^= rnum >> 3;
            rnum ^= rnum << 6;
            rnum ^= rnum >> 17;

            Span<int> seeds = stackalloc int[8];
            for (int i = 0; i < 8; i++)
            {
                int s = (int)((rnum >> (i * 4)) & 0x0f);
                seeds[i] = s * s;
            }
            int sh0 = (seed & 2) != 0 ? 4 : 5;
            int sh1 = state.PartNum == 3 ? 6 : 5;
            if ((seed & 1) != 0)
            {
                for (int i = 0; i < 8; i++) seeds[i] >>= (i % 2) == 0 ? sh0 : sh1;
            }
            else
            {
                for (int i = 0; i < 8; i++) seeds[i] >>= (i % 2) == 0 ? sh1 : sh0;
            }

            int idx = 0;
            for (int t = 0; t < state.Bh; t++)
            {
                int y = smallBlock ? (t << 1) : t;
                for (int s = 0; s < state.Bw; s++, idx++)
                {
                    int x = smallBlock ? (s << 1) : s;
                    int a = (int)((seeds[0] * x + seeds[1] * y + (rnum >> 14)) & 0x3f);
                    int b = (int)((seeds[2] * x + seeds[3] * y + (rnum >> 10)) & 0x3f);
                    int c = state.PartNum < 3 ? 0 : (int)((seeds[4] * x + seeds[5] * y + (rnum >> 6)) & 0x3f);
                    int d = state.PartNum < 4 ? 0 : (int)((seeds[6] * x + seeds[7] * y + (rnum >> 2)) & 0x3f);
                    state.Partition[idx] = (a >= b && a >= c && a >= d) ? 0 : (b >= c && b >= d) ? 1 : (c >= d) ? 2 : 3;
                }
            }
        }

        private static ushort SelectColorHdrHalfBits(int v0, int v1, int weight)
        {
            int c = ((v0 << 4) * (64 - weight) + (v1 << 4) * weight + 32) >> 6;
            int m = c & 0x7ff;
            if (m < 512) m *= 3;
            else if (m < 1536) m = 4 * m - 512;
            else m = 5 * m - 2048;
            ushort bits = (ushort)(((c >> 1) & 0x7c00) | (m >> 3));
            return (bits & 0x7c00) == 0x7c00 ? (ushort)0x7bff : bits;
        }

        private static ushort SelectColorLdrHalfBits(int v0, int v1, int weight)
        {
            int val16 = (((v0 << 8) | v0) * (64 - weight) + ((v1 << 8) | v1) * weight + 32) >> 6;
            return BitConverter.HalfToUInt16Bits((Half)(val16 * (1f / 65535f)));
        }

        private static ushort SanitizeFp16Bits(ushort bits) =>
            (bits & 0x7c00) == 0x7c00 ? (ushort)0x7bff : bits;

        private static ushort Unorm16ToHalfBits(ushort value) =>
            BitConverter.HalfToUInt16Bits((Half)(value * (1f / 65535f)));

        internal static void DecodeBlock(ReadOnlySpan<byte> buf, int bw, int bh, Span<ushort> outRgba16f)
        {
            int pixelCount = bw * bh;
            if (buf[0] == 0xfc && (buf[1] & 1) == 1)
            {
                ushort r, g, b, a;
                if ((buf[1] & 2) != 0)
                {
                    r = SanitizeFp16Bits(ReadU16Le(buf, 8));
                    g = SanitizeFp16Bits(ReadU16Le(buf, 10));
                    b = SanitizeFp16Bits(ReadU16Le(buf, 12));
                    a = SanitizeFp16Bits(ReadU16Le(buf, 14));
                }
                else
                {
                    r = Unorm16ToHalfBits(ReadU16Le(buf, 8));
                    g = Unorm16ToHalfBits(ReadU16Le(buf, 10));
                    b = Unorm16ToHalfBits(ReadU16Le(buf, 12));
                    a = Unorm16ToHalfBits(ReadU16Le(buf, 14));
                }
                for (int i = 0; i < pixelCount; i++)
                {
                    int o = i * 4;
                    outRgba16f[o] = r; outRgba16f[o + 1] = g; outRgba16f[o + 2] = b; outRgba16f[o + 3] = a;
                }
                return;
            }

            if (((buf[0] & 0xc3) == 0xc0 && (buf[1] & 1) == 1) || (buf[0] & 0x0f) == 0)
            {
                WriteMagentaError(pixelCount, outRgba16f);
                return;
            }

            var state = new BlockState { Bw = bw, Bh = bh };
            if (!DecodeBlockParams(buf, state))
            {
                WriteMagentaError(pixelCount, outRgba16f);
                return;
            }

            DecodeEndpoints(buf, state);
            DecodeWeights(buf, state);
            if (state.PartNum > 1) SelectPartition(buf, state);

            int psR = 0, psG = 0, psB = 0, psA = 0;
            if (state.DualPlane)
            {
                switch (state.PlaneSelector & 3)
                {
                    case 0: psR = 1; break;
                    case 1: psG = 1; break;
                    case 2: psB = 1; break;
                    default: psA = 1; break;
                }
            }

            Span<bool> hdrC = stackalloc bool[4];
            Span<bool> hdrA = stackalloc bool[4];
            for (int p = 0; p < state.PartNum; p++)
            {
                int cem = state.Cem[p];
                hdrC[p] = cem is 2 or 3 or 7 or 11 or 14 or 15;
                hdrA[p] = cem is 2 or 3 or 7 or 11 or 15;
            }

            for (int i = 0; i < pixelCount; i++)
            {
                int p = state.PartNum > 1 ? state.Partition[i] : 0;
                int ep = p * 8;
                int wR = psR == 0 ? state.Weights0[i] : state.Weights1[i];
                int wG = psG == 0 ? state.Weights0[i] : state.Weights1[i];
                int wB = psB == 0 ? state.Weights0[i] : state.Weights1[i];
                int wA = psA == 0 ? state.Weights0[i] : state.Weights1[i];
                bool hc = hdrC[p];
                bool ha = hdrA[p];
                int o = i * 4;
                outRgba16f[o] = hc ? SelectColorHdrHalfBits(state.Endpoints[ep], state.Endpoints[ep + 4], wR) : SelectColorLdrHalfBits(state.Endpoints[ep], state.Endpoints[ep + 4], wR);
                outRgba16f[o + 1] = hc ? SelectColorHdrHalfBits(state.Endpoints[ep + 1], state.Endpoints[ep + 5], wG) : SelectColorLdrHalfBits(state.Endpoints[ep + 1], state.Endpoints[ep + 5], wG);
                outRgba16f[o + 2] = hc ? SelectColorHdrHalfBits(state.Endpoints[ep + 2], state.Endpoints[ep + 6], wB) : SelectColorLdrHalfBits(state.Endpoints[ep + 2], state.Endpoints[ep + 6], wB);
                outRgba16f[o + 3] = ha ? SelectColorHdrHalfBits(state.Endpoints[ep + 3], state.Endpoints[ep + 7], wA) : SelectColorLdrHalfBits(state.Endpoints[ep + 3], state.Endpoints[ep + 7], wA);
            }
        }

        private static void WriteMagentaError(int pixelCount, Span<ushort> outRgba16f)
        {
            const ushort one = 0x3c00;
            for (int i = 0; i < pixelCount; i++)
            {
                int o = i * 4;
                outRgba16f[o] = one; outRgba16f[o + 1] = 0; outRgba16f[o + 2] = one; outRgba16f[o + 3] = one;
            }
        }
    }
}
