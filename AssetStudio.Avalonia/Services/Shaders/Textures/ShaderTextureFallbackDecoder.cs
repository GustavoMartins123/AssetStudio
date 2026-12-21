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
        TextureFormat.ARGBFloat or TextureFormat.RGB9e5Float or
        TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED or
        TextureFormat.ASTC_HDR_4x4 or TextureFormat.ASTC_HDR_5x5 or TextureFormat.ASTC_HDR_6x6 or
        TextureFormat.ASTC_HDR_8x8 or TextureFormat.ASTC_HDR_10x10 or TextureFormat.ASTC_HDR_12x12;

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
        if (texture.m_TextureFormat is not (
            TextureFormat.ARGBFloat or TextureFormat.RGBFloat or TextureFormat.RGB9e5Float or TextureFormat.BC6H
            or TextureFormat.RG32 or TextureFormat.RGB48 or TextureFormat.RGBA64))
        {
            return false;
        }
        long totalBytes = 0;
        for (int level = 0; level < mips; level++)
        {
            int expectedW = Math.Max(1, texture.m_Width >> level);
            int expectedH = Math.Max(1, texture.m_Height >> level);
            totalBytes = checked(totalBytes + (long)expectedW * expectedH * 16L);
        }
        if (totalBytes <= 0 || totalBytes > Array.MaxLength)
        {
            throw new InvalidDataException($"High-precision texture '{texture.m_Name}' exceeds the maximum managed buffer length.");
        }

        var pixels = new byte[(int)totalBytes];
        int offset = 0;
        for (int level = 0; level < mips; level++)
        {
            int expectedW = Math.Max(1, texture.m_Width >> level);
            int expectedH = Math.Max(1, texture.m_Height >> level);
            int mipBytes = checked(expectedW * expectedH * 16);
            Span<float> mipFloats = MemoryMarshal.Cast<byte, float>(pixels.AsSpan(offset, mipBytes));
            if (!HdrTextureExporter.TryDecodeLinearRgbaFloatInto(texture, mipFloats, out int w, out int h, flipVertical: false, mipLevel: level))
            {
                throw new InvalidDataException($"Could not preserve precision for '{texture.m_Name}' at mip {level}.");
            }
            if (w != expectedW || h != expectedH)
            {
                throw new InvalidDataException($"Unexpected decoded mip dimensions for '{texture.m_Name}' at mip {level}.");
            }
            offset += mipBytes;
        }
        result = new ShaderPreviewTexture(
            texture.m_Width,
            texture.m_Height,
            mips,
            PreviewTextureFormat.Rgba32Float,
            16,
            false,
            pixels,
            filterMode,
            wrapU,
            aniso,
            mipBias,
            Dimension: ShaderPreviewTextureDimension.Texture2D,
            Srgb: false,
            WrapV: wrapV,
            WrapW: wrapW)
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
}
