using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Texture2DDecoder;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum CpuUploadTransform
{
    None,
    DecodeBcToBgra8,
    ExpandB5G6R5,
    ExpandB4G4R4A4
}

internal readonly record struct ResolvedVkFormat(
    uint VkFormat,
    uint AspectMask,
    bool IsDepth,
    bool HasStencil,
    bool IsCompressed,
    CpuUploadTransform UploadTransform);

internal sealed class VulkanTextureFormats(VulkanContextCapabilities caps)
{
    internal ResolvedVkFormat ResolveTextureFormat(PreviewTextureFormat format, bool srgb = false) => format switch
    {
        PreviewTextureFormat.Rgba32Float => new(VK_FORMAT_R32G32B32A32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba16Float => new(VK_FORMAT_R16G16B16A16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R11G11B10Float => new(VK_FORMAT_B10G11R11_UFLOAT_PACK32, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba8Unorm => new(srgb ? VK_FORMAT_R8G8B8A8_SRGB : VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg16Float => new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth32Float => new(VK_FORMAT_D32_SFLOAT, VK_IMAGE_ASPECT_DEPTH_BIT, true, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R32Float => new(VK_FORMAT_R32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth24Stencil8 => caps.SupportsD24UnormS8Uint
            ? new(VK_FORMAT_D24_UNORM_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None)
            : new(VK_FORMAT_D32_SFLOAT_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg8Unorm => new(VK_FORMAT_R8G8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Float => new(VK_FORMAT_R16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Unorm => new(VK_FORMAT_R16_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R8Unorm => new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.A8Unorm => new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Bgra8Unorm => new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.B5G6R5Unorm => caps.SupportsR5G6B5
            ? new(VK_FORMAT_R5G6B5_UNORM_PACK16, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None)
            : new(VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.ExpandB5G6R5),
        // DXGI_FORMAT_B4G4R4A4_UNORM packs bits 15..12=A, 11..8=R, 7..4=G, 3..0=B (A4R4G4B4),
        // whereas core VK_FORMAT_B4G4R4A4_UNORM_PACK16 packs B,G,R,A. Always expand on CPU to RGBA8.
        PreviewTextureFormat.B4G4R4A4Unorm =>
            new(VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.ExpandB4G4R4A4),
        PreviewTextureFormat.Bc1Unorm => caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC1_RGBA_SRGB_BLOCK : VK_FORMAT_BC1_RGBA_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc2Unorm => caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC2_SRGB_BLOCK : VK_FORMAT_BC2_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : throw new NotSupportedException("The Vulkan device does not support BC2 textures."),
        PreviewTextureFormat.Bc3Unorm => caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC3_SRGB_BLOCK : VK_FORMAT_BC3_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc4Unorm => caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC4_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc5Unorm => caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC5_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc6hUf16 => caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC6H_UFLOAT_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc7Unorm => caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC7_SRGB_BLOCK : VK_FORMAT_BC7_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        _ => throw new NotSupportedException($"Unsupported preview texture format {format}.")
    };

    internal static void PackTight2DInto(ReadOnlySpan<byte> src, int width, int height, int bytesPerPixel, int rowPitch, Span<byte> destination)
    {
        int tightRowBytes = checked(width * bytesPerPixel);
        int totalBytes = checked(tightRowBytes * height);
        if (destination.Length < totalBytes)
        {
            throw new ArgumentException($"PackTight2D destination requires {totalBytes} bytes.", nameof(destination));
        }
        if (rowPitch <= tightRowBytes && src.Length >= totalBytes)
        {
            src[..totalBytes].CopyTo(destination);
            return;
        }
        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * rowPitch;
            if (srcOffset + tightRowBytes <= src.Length)
            {
                src.Slice(srcOffset, tightRowBytes).CopyTo(destination.Slice(y * tightRowBytes, tightRowBytes));
            }
            else
            {
                destination.Slice(y * tightRowBytes, tightRowBytes).Clear();
            }
        }
    }

    internal static void GenerateRgba8MipLevel(
        ReadOnlySpan<byte> prev,
        int prevW,
        int prevH,
        Span<byte> next,
        int nextW,
        int nextH,
        bool srgb)
    {
        for (int y = 0; y < nextH; y++)
        {
            int sy0 = Math.Min(prevH - 1, y * 2);
            int sy1 = Math.Min(prevH - 1, sy0 + 1);
            for (int x = 0; x < nextW; x++)
            {
                int sx0 = Math.Min(prevW - 1, x * 2);
                int sx1 = Math.Min(prevW - 1, sx0 + 1);

                int i00 = (sy0 * prevW + sx0) * 4;
                int i10 = (sy0 * prevW + sx1) * 4;
                int i01 = (sy1 * prevW + sx0) * 4;
                int i11 = (sy1 * prevW + sx1) * 4;
                int dst = (y * nextW + x) * 4;

                if (srgb)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        float avg = 0.25f * (
                            SrgbByteToLinear(prev[i00 + c]) +
                            SrgbByteToLinear(prev[i10 + c]) +
                            SrgbByteToLinear(prev[i01 + c]) +
                            SrgbByteToLinear(prev[i11 + c]));
                        next[dst + c] = LinearToSrgbByte(avg);
                    }
                }
                else
                {
                    next[dst + 0] = (byte)((prev[i00 + 0] + prev[i10 + 0] + prev[i01 + 0] + prev[i11 + 0] + 2) >> 2);
                    next[dst + 1] = (byte)((prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1] + 2) >> 2);
                    next[dst + 2] = (byte)((prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2] + 2) >> 2);
                }
                next[dst + 3] = (byte)((prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2);
            }
        }
    }

    internal static int GetPreparedByteCount2D(ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h) =>
        resolved.UploadTransform == CpuUploadTransform.None ? src.Length : checked(w * h * 4);

    internal static int GetPreparedByteCount3D(ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h, int d) =>
        resolved.UploadTransform == CpuUploadTransform.None ? src.Length : checked(w * h * d * 4);

    internal static void PrepareUploadBytes2DInto(
        PreviewTextureFormat format,
        ResolvedVkFormat resolved,
        ReadOnlySpan<byte> src,
        int w,
        int h,
        Span<byte> destination)
    {
        switch (resolved.UploadTransform)
        {
            case CpuUploadTransform.None:
                src.CopyTo(destination);
                break;
            case CpuUploadTransform.DecodeBcToBgra8:
                DecodeCompressedBlockSlice(format, src, w, h, destination[..checked(w * h * 4)]);
                break;
            case CpuUploadTransform.ExpandB5G6R5:
            {
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                int count = Math.Min(checked(w * h), pixels.Length);
                for (int i = 0; i < count; i++)
                {
                    ushort p = pixels[i];
                    destination[i * 4 + 0] = (byte)(((p >> 11) & 0x1F) * 255 / 31);
                    destination[i * 4 + 1] = (byte)(((p >> 5) & 0x3F) * 255 / 63);
                    destination[i * 4 + 2] = (byte)((p & 0x1F) * 255 / 31);
                    destination[i * 4 + 3] = 255;
                }
                if (count < checked(w * h))
                {
                    destination.Slice(count * 4, (w * h - count) * 4).Clear();
                }
                break;
            }
            case CpuUploadTransform.ExpandB4G4R4A4:
            {
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                int count = Math.Min(checked(w * h), pixels.Length);
                for (int i = 0; i < count; i++)
                {
                    ushort p = pixels[i];
                    destination[i * 4 + 0] = (byte)(((p >> 8) & 0xF) * 17);
                    destination[i * 4 + 1] = (byte)(((p >> 4) & 0xF) * 17);
                    destination[i * 4 + 2] = (byte)((p & 0xF) * 17);
                    destination[i * 4 + 3] = (byte)(((p >> 12) & 0xF) * 17);
                }
                if (count < checked(w * h))
                {
                    destination.Slice(count * 4, (w * h - count) * 4).Clear();
                }
                break;
            }
            default:
                src.CopyTo(destination);
                break;
        }
    }

    internal static void PrepareUploadBytes3DInto(
        PreviewTextureFormat format,
        ResolvedVkFormat resolved,
        ReadOnlySpan<byte> src,
        int w,
        int h,
        int d,
        Span<byte> destination)
    {
        if (resolved.UploadTransform == CpuUploadTransform.None)
        {
            src.CopyTo(destination);
            return;
        }
        if (resolved.UploadTransform == CpuUploadTransform.DecodeBcToBgra8)
        {
            int sliceBytes = CompressedSliceBytes(format, w, h);
            int dstSliceBytes = checked(w * h * 4);
            for (int z = 0; z < d; z++)
            {
                DecodeCompressedBlockSlice(format, src.Slice(z * sliceBytes, sliceBytes), w, h,
                    destination.Slice(z * dstSliceBytes, dstSliceBytes));
            }
            return;
        }
        PrepareUploadBytes2DInto(format, resolved, src, w, h * d, destination);
    }

    internal static byte[] PackTight2D(ReadOnlySpan<byte> src, int width, int height, int bytesPerPixel, int rowPitch)
    {
        int tightRowBytes = checked(width * bytesPerPixel);
        int totalBytes = checked(tightRowBytes * height);
        if (rowPitch <= tightRowBytes && src.Length >= totalBytes)
        {
            return src[..totalBytes].ToArray();
        }
        var tight = new byte[totalBytes];
        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * rowPitch;
            if (srcOffset + tightRowBytes <= src.Length)
            {
                src.Slice(srcOffset, tightRowBytes).CopyTo(tight.AsSpan(y * tightRowBytes, tightRowBytes));
            }
        }
        return tight;
    }

    internal static byte[][] GenerateRgba8MipChain(byte[] mip0, int width, int height, int mipCount, bool srgb)
    {
        var levels = new byte[mipCount][];
        levels[0] = mip0;
        int prevW = width;
        int prevH = height;

        for (int mip = 1; mip < mipCount; mip++)
        {
            int nextW = Math.Max(1, prevW >> 1);
            int nextH = Math.Max(1, prevH >> 1);
            byte[] prev = levels[mip - 1];
            byte[] next = new byte[checked(nextW * nextH * 4)];

            for (int y = 0; y < nextH; y++)
            {
                int sy0 = Math.Min(prevH - 1, y * 2);
                int sy1 = Math.Min(prevH - 1, sy0 + 1);
                for (int x = 0; x < nextW; x++)
                {
                    int sx0 = Math.Min(prevW - 1, x * 2);
                    int sx1 = Math.Min(prevW - 1, sx0 + 1);

                    int i00 = (sy0 * prevW + sx0) * 4;
                    int i10 = (sy0 * prevW + sx1) * 4;
                    int i01 = (sy1 * prevW + sx0) * 4;
                    int i11 = (sy1 * prevW + sx1) * 4;
                    int dst = (y * nextW + x) * 4;

                    if (srgb)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            float avg = 0.25f * (
                                SrgbByteToLinear(prev[i00 + c]) +
                                SrgbByteToLinear(prev[i10 + c]) +
                                SrgbByteToLinear(prev[i01 + c]) +
                                SrgbByteToLinear(prev[i11 + c]));
                            next[dst + c] = LinearToSrgbByte(avg);
                        }
                    }
                    else
                    {
                        next[dst + 0] = (byte)((prev[i00 + 0] + prev[i10 + 0] + prev[i01 + 0] + prev[i11 + 0] + 2) >> 2);
                        next[dst + 1] = (byte)((prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1] + 2) >> 2);
                        next[dst + 2] = (byte)((prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2] + 2) >> 2);
                    }
                    next[dst + 3] = (byte)((prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2);
                }
            }

            levels[mip] = next;
            prevW = nextW;
            prevH = nextH;
        }

        return levels;
    }

    private static float SrgbByteToLinear(byte value)
    {
        float s = value / 255f;
        return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    }

    private static byte LinearToSrgbByte(float linear)
    {
        float c = Math.Clamp(linear, 0f, 1f);
        float s = c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }

    internal static byte[] PrepareUploadBytes2D(PreviewTextureFormat format, ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h)
    {
        switch (resolved.UploadTransform)
        {
            case CpuUploadTransform.None:
                return src.ToArray();
            case CpuUploadTransform.DecodeBcToBgra8:
            {
                var decoded = new byte[checked(w * h * 4)];
                DecodeCompressedBlockSlice(format, src, w, h, decoded);
                return decoded;
            }
            case CpuUploadTransform.ExpandB5G6R5:
            {
                var dst = new byte[checked(w * h * 4)];
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                for (int i = 0; i < w * h && i < pixels.Length; i++)
                {
                    ushort p = pixels[i];
                    dst[i * 4 + 0] = (byte)(((p >> 11) & 0x1F) * 255 / 31);
                    dst[i * 4 + 1] = (byte)(((p >> 5) & 0x3F) * 255 / 63);
                    dst[i * 4 + 2] = (byte)((p & 0x1F) * 255 / 31);
                    dst[i * 4 + 3] = 255;
                }
                return dst;
            }
            case CpuUploadTransform.ExpandB4G4R4A4:
            {
                var dst = new byte[checked(w * h * 4)];
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                for (int i = 0; i < w * h && i < pixels.Length; i++)
                {
                    ushort p = pixels[i];
                    dst[i * 4 + 0] = (byte)(((p >> 8) & 0xF) * 17);
                    dst[i * 4 + 1] = (byte)(((p >> 4) & 0xF) * 17);
                    dst[i * 4 + 2] = (byte)((p & 0xF) * 17);
                    dst[i * 4 + 3] = (byte)(((p >> 12) & 0xF) * 17);
                }
                return dst;
            }
            default:
                return src.ToArray();
        }
    }

    internal static byte[] PrepareUploadBytes3D(PreviewTextureFormat format, ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h, int d)
    {
        if (resolved.UploadTransform == CpuUploadTransform.None)
        {
            return src.ToArray();
        }
        if (resolved.UploadTransform == CpuUploadTransform.DecodeBcToBgra8)
        {
            int sliceBytes = CompressedSliceBytes(format, w, h);
            var decoded = new byte[checked(w * h * d * 4)];
            for (int z = 0; z < d; z++)
            {
                DecodeCompressedBlockSlice(format, src.Slice(z * sliceBytes, sliceBytes), w, h,
                    decoded.AsSpan(z * w * h * 4, w * h * 4));
            }
            return decoded;
        }
        return PrepareUploadBytes2D(format, resolved, src, w, h * d);
    }

    internal static ReadOnlySpan<byte> GetSubresourceSlice(ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources, int index)
    {
        if (subresources.IsEmpty)
        {
            return index == 0 ? initialData : default;
        }
        if ((uint)index >= (uint)subresources.Length)
        {
            throw new InvalidDataException($"Missing subresource descriptor at index {index}.");
        }
        var sub = subresources[index];
        return initialData.Slice(sub.Offset, sub.Length);
    }

    internal static int CompressedSliceBytes(PreviewTextureFormat format, int w, int h)
    {
        int cols = (w + 3) / 4;
        int rows = (h + 3) / 4;
        return checked(cols * rows * PreviewTextureFormatInfo.GetBytesPerBlock(format));
    }

    internal static void DecodeCompressedBlockSlice(PreviewTextureFormat format, ReadOnlySpan<byte> compressed,
        int width, int height, Span<byte> bgraOut)
    {
        bool ok = format switch
        {
            PreviewTextureFormat.Bc1Unorm => TextureDecoder.DecodeDXT1(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc3Unorm => TextureDecoder.DecodeDXT5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc4Unorm => TextureDecoder.DecodeBC4(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc5Unorm => TextureDecoder.DecodeBC5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc6hUf16 => TextureDecoder.DecodeBC6(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc7Unorm => TextureDecoder.DecodeBC7(compressed, width, height, bgraOut),
            _ => throw new NotSupportedException($"CPU fallback decode is not implemented for {format}.")
        };
        if (!ok)
        {
            throw new InvalidDataException($"Texture2DDecoder failed to decode {format} ({width}x{height}).");
        }
    }

    internal static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1UL) & ~(alignment - 1UL);
}
