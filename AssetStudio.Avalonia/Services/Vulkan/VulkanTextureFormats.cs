using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum CpuUploadTransform
{
    None,
    DecodeBcToBgra8,
    DecodeBc6hToRgba16Float,
    DecodeEacR11ToR16Unorm,
    DecodeEacR11SnormToR16Float,
    DecodeEacRg11ToRg16Float,
    DecodeEacRg11SnormToRg16Float,
    ExpandB5G6R5,
    ExpandB4G4R4A4,
    ExpandA8ToRgba8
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
    internal ResolvedVkFormat ResolveTextureFormat(
        PreviewTextureFormat format,
        bool srgb = false,
        ShaderPreviewTextureDimension dimension = ShaderPreviewTextureDimension.Texture2D,
        bool includeStencil = false)
    {
        if (dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            bool unsupportedEtc3D = PreviewTextureFormatInfo.IsEtc2OrEac(format) && !caps.SupportsEtc23D;
            bool unsupportedAstc3D = PreviewTextureFormatInfo.IsAstcLdr(format) && !caps.SupportsAstcLdr3D;
            if (unsupportedEtc3D || unsupportedAstc3D)
            {
                return format switch
                {
                    PreviewTextureFormat.EacR11Unorm => new(VK_FORMAT_R16_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacR11ToR16Unorm),
                    PreviewTextureFormat.EacR11Snorm => new(VK_FORMAT_R16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacR11SnormToR16Float),
                    PreviewTextureFormat.EacRg11Unorm => new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacRg11ToRg16Float),
                    PreviewTextureFormat.EacRg11Snorm => new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacRg11SnormToRg16Float),
                    _ => new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8)
                };
            }
        }

        return format switch
        {
        PreviewTextureFormat.Rgba32Float => new(VK_FORMAT_R32G32B32A32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba16Float => new(VK_FORMAT_R16G16B16A16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R11G11B10Float => new(VK_FORMAT_B10G11R11_UFLOAT_PACK32, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba8Unorm => new(srgb ? VK_FORMAT_R8G8B8A8_SRGB : VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg16Float => new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth32Float => includeStencil
            ? (caps.SupportsD32SfloatS8Uint
                ? new(VK_FORMAT_D32_SFLOAT_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None)
                : caps.SupportsD24UnormS8Uint
                    ? new(VK_FORMAT_D24_UNORM_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None)
                    : new(VK_FORMAT_D32_SFLOAT, VK_IMAGE_ASPECT_DEPTH_BIT, true, false, false, CpuUploadTransform.None))
            : new(VK_FORMAT_D32_SFLOAT, VK_IMAGE_ASPECT_DEPTH_BIT, true, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R32Float => new(VK_FORMAT_R32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth24Stencil8 => caps.SupportsD24UnormS8Uint
            ? new(VK_FORMAT_D24_UNORM_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None)
            : new(VK_FORMAT_D32_SFLOAT_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg8Unorm => new(VK_FORMAT_R8G8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Float => new(VK_FORMAT_R16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Unorm => new(VK_FORMAT_R16_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R8Unorm => new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.A8Unorm => caps.SupportsImageViewFormatSwizzle
            ? new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None)
            : new(VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.ExpandA8ToRgba8),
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
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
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
            : new(VK_FORMAT_R16G16B16A16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBc6hToRgba16Float),
        PreviewTextureFormat.Bc7Unorm => caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC7_SRGB_BLOCK : VK_FORMAT_BC7_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Etc2Rgb8Unorm => caps.SupportsTextureCompressionEtc2
            ? new(srgb ? VK_FORMAT_ETC2_R8G8B8_SRGB_BLOCK : VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Etc2Rgb8A1Unorm => caps.SupportsTextureCompressionEtc2
            ? new(srgb ? VK_FORMAT_ETC2_R8G8B8A1_SRGB_BLOCK : VK_FORMAT_ETC2_R8G8B8A1_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Etc2Rgba8Unorm => caps.SupportsTextureCompressionEtc2
            ? new(srgb ? VK_FORMAT_ETC2_R8G8B8A8_SRGB_BLOCK : VK_FORMAT_ETC2_R8G8B8A8_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.EacR11Unorm => caps.SupportsTextureCompressionEtc2
            ? new(VK_FORMAT_EAC_R11_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_R16_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacR11ToR16Unorm),
        PreviewTextureFormat.EacR11Snorm => caps.SupportsTextureCompressionEtc2
            ? new(VK_FORMAT_EAC_R11_SNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_R16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacR11SnormToR16Float),
        PreviewTextureFormat.EacRg11Unorm => caps.SupportsTextureCompressionEtc2
            ? new(VK_FORMAT_EAC_R11G11_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacRg11ToRg16Float),
        PreviewTextureFormat.EacRg11Snorm => caps.SupportsTextureCompressionEtc2
            ? new(VK_FORMAT_EAC_R11G11_SNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeEacRg11SnormToRg16Float),
        PreviewTextureFormat.Astc4x4Unorm => caps.SupportsTextureCompressionAstcLdr
            ? new(srgb ? VK_FORMAT_ASTC_4x4_SRGB_BLOCK : VK_FORMAT_ASTC_4x4_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Astc5x5Unorm => caps.SupportsTextureCompressionAstcLdr
            ? new(srgb ? VK_FORMAT_ASTC_5x5_SRGB_BLOCK : VK_FORMAT_ASTC_5x5_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Astc6x6Unorm => caps.SupportsTextureCompressionAstcLdr
            ? new(srgb ? VK_FORMAT_ASTC_6x6_SRGB_BLOCK : VK_FORMAT_ASTC_6x6_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Astc8x8Unorm => caps.SupportsTextureCompressionAstcLdr
            ? new(srgb ? VK_FORMAT_ASTC_8x8_SRGB_BLOCK : VK_FORMAT_ASTC_8x8_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Astc10x10Unorm => caps.SupportsTextureCompressionAstcLdr
            ? new(srgb ? VK_FORMAT_ASTC_10x10_SRGB_BLOCK : VK_FORMAT_ASTC_10x10_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Astc12x12Unorm => caps.SupportsTextureCompressionAstcLdr
            ? new(srgb ? VK_FORMAT_ASTC_12x12_SRGB_BLOCK : VK_FORMAT_ASTC_12x12_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        _ => throw new NotSupportedException($"Unsupported preview texture format {format}.")
        };
    }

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

    private const int LinearToSrgbLutSize = 4096;
    private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();
    private static readonly byte[] LinearToSrgbLut = BuildLinearToSrgbLut();

    private static float[] BuildSrgbToLinearLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float s = i / 255f;
            lut[i] = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return lut;
    }

    private static byte[] BuildLinearToSrgbLut()
    {
        var lut = new byte[LinearToSrgbLutSize + 1];
        for (int i = 0; i <= LinearToSrgbLutSize; i++)
        {
            float c = i / (float)LinearToSrgbLutSize;
            float s = c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
            lut[i] = (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
        }
        return lut;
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
        var srgbToLinear = SrgbToLinearLut;
        var linearToSrgb = LinearToSrgbLut;
        for (int y = 0; y < nextH; y++)
        {
            int sy0 = Math.Min(prevH - 1, y * 2);
            int sy1 = Math.Min(prevH - 1, sy0 + 1);
            int row0 = sy0 * prevW;
            int row1 = sy1 * prevW;
            for (int x = 0; x < nextW; x++)
            {
                int sx0 = Math.Min(prevW - 1, x * 2);
                int sx1 = Math.Min(prevW - 1, sx0 + 1);

                int i00 = (row0 + sx0) * 4;
                int i10 = (row0 + sx1) * 4;
                int i01 = (row1 + sx0) * 4;
                int i11 = (row1 + sx1) * 4;
                int dst = (y * nextW + x) * 4;

                if (srgb)
                {
                    next[dst + 0] = LinearToSrgbByte(0.25f * (srgbToLinear[prev[i00 + 0]] + srgbToLinear[prev[i10 + 0]] + srgbToLinear[prev[i01 + 0]] + srgbToLinear[prev[i11 + 0]]), linearToSrgb);
                    next[dst + 1] = LinearToSrgbByte(0.25f * (srgbToLinear[prev[i00 + 1]] + srgbToLinear[prev[i10 + 1]] + srgbToLinear[prev[i01 + 1]] + srgbToLinear[prev[i11 + 1]]), linearToSrgb);
                    next[dst + 2] = LinearToSrgbByte(0.25f * (srgbToLinear[prev[i00 + 2]] + srgbToLinear[prev[i10 + 2]] + srgbToLinear[prev[i01 + 2]] + srgbToLinear[prev[i11 + 2]]), linearToSrgb);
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

    private static int GetPreparedBytesPerPixel(CpuUploadTransform transform) => transform switch
    {
        CpuUploadTransform.DecodeBc6hToRgba16Float => 8,
        CpuUploadTransform.DecodeEacR11ToR16Unorm or CpuUploadTransform.DecodeEacR11SnormToR16Float => 2,
        _ => 4
    };

    internal static int GetPreparedByteCount2D(ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h) =>
        resolved.UploadTransform == CpuUploadTransform.None ? src.Length : checked(w * h * GetPreparedBytesPerPixel(resolved.UploadTransform));

    internal static int GetPreparedByteCount3D(ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h, int d) =>
        resolved.UploadTransform == CpuUploadTransform.None ? src.Length : checked(w * h * d * GetPreparedBytesPerPixel(resolved.UploadTransform));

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
            case CpuUploadTransform.DecodeBc6hToRgba16Float:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeBc6hToRgba16Float(src, w, h, destination[..checked(w * h * 8)], isSigned: false);
                break;
            case CpuUploadTransform.DecodeEacR11ToR16Unorm:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacR11ToR16Unorm(src, w, h, destination[..checked(w * h * 2)]);
                break;
            case CpuUploadTransform.DecodeEacR11SnormToR16Float:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacR11SnormToR16Float(src, w, h, destination[..checked(w * h * 2)]);
                break;
            case CpuUploadTransform.DecodeEacRg11ToRg16Float:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacRg11ToRg16Float(src, w, h, destination[..checked(w * h * 4)]);
                break;
            case CpuUploadTransform.DecodeEacRg11SnormToRg16Float:
                Shaders.Textures.ShaderTextureFallbackDecoder.DecodeEacRg11SnormToRg16Float(src, w, h, destination[..checked(w * h * 4)]);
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
            case CpuUploadTransform.ExpandA8ToRgba8:
            {
                int pixelCount = checked(w * h);
                int count = Math.Min(pixelCount, src.Length);
                destination[..checked(pixelCount * 4)].Clear();
                for (int i = 0; i < count; i++)
                {
                    destination[i * 4 + 3] = src[i];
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
        if (resolved.UploadTransform is CpuUploadTransform.DecodeBcToBgra8
            or CpuUploadTransform.DecodeBc6hToRgba16Float
            or CpuUploadTransform.DecodeEacR11ToR16Unorm
            or CpuUploadTransform.DecodeEacR11SnormToR16Float
            or CpuUploadTransform.DecodeEacRg11ToRg16Float
            or CpuUploadTransform.DecodeEacRg11SnormToRg16Float)
        {
            int sliceBytes = CompressedSliceBytes(format, w, h);
            int dstSliceBytes = checked(w * h * GetPreparedBytesPerPixel(resolved.UploadTransform));
            for (int z = 0; z < d; z++)
            {
                PrepareUploadBytes2DInto(format, resolved, src.Slice(z * sliceBytes, sliceBytes), w, h,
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
            byte[] next = new byte[checked(nextW * nextH * 4)];
            GenerateRgba8MipLevel(levels[mip - 1], prevW, prevH, next, nextW, nextH, srgb);
            levels[mip] = next;
            prevW = nextW;
            prevH = nextH;
        }

        return levels;
    }

    private static byte LinearToSrgbByte(float linear, byte[] linearToSrgb)
    {
        float c = Math.Clamp(linear, 0f, 1f);
        if (c <= 0.0031308f)
        {
            return (byte)Math.Clamp((int)MathF.Round(12.92f * c * 255f), 0, 255);
        }
        return linearToSrgb[(int)MathF.Round(c * LinearToSrgbLutSize)];
    }

    internal static byte[] PrepareUploadBytes2D(PreviewTextureFormat format, ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h)
    {
        switch (resolved.UploadTransform)
        {
            case CpuUploadTransform.None:
                return src.ToArray();
            case CpuUploadTransform.DecodeBcToBgra8:
            case CpuUploadTransform.DecodeBc6hToRgba16Float:
            case CpuUploadTransform.DecodeEacR11ToR16Unorm:
            case CpuUploadTransform.DecodeEacR11SnormToR16Float:
            case CpuUploadTransform.DecodeEacRg11ToRg16Float:
            case CpuUploadTransform.DecodeEacRg11SnormToRg16Float:
            {
                var decoded = new byte[checked(w * h * GetPreparedBytesPerPixel(resolved.UploadTransform))];
                PrepareUploadBytes2DInto(format, resolved, src, w, h, decoded);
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
            case CpuUploadTransform.ExpandA8ToRgba8:
            {
                var dst = new byte[checked(w * h * 4)];
                int count = Math.Min(checked(w * h), src.Length);
                for (int i = 0; i < count; i++)
                {
                    dst[i * 4 + 3] = src[i];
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
        if (resolved.UploadTransform is CpuUploadTransform.DecodeBcToBgra8
            or CpuUploadTransform.DecodeBc6hToRgba16Float
            or CpuUploadTransform.DecodeEacR11ToR16Unorm
            or CpuUploadTransform.DecodeEacR11SnormToR16Float
            or CpuUploadTransform.DecodeEacRg11ToRg16Float
            or CpuUploadTransform.DecodeEacRg11SnormToRg16Float)
        {
            int sliceBytes = CompressedSliceBytes(format, w, h);
            int dstSliceBytes = checked(w * h * GetPreparedBytesPerPixel(resolved.UploadTransform));
            var decoded = new byte[checked(dstSliceBytes * d)];
            for (int z = 0; z < d; z++)
            {
                PrepareUploadBytes2DInto(format, resolved, src.Slice(z * sliceBytes, sliceBytes), w, h,
                    decoded.AsSpan(z * dstSliceBytes, dstSliceBytes));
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

    internal static int CompressedSliceBytes(PreviewTextureFormat format, int w, int h) =>
        PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, w, h);

    internal static void DecodeCompressedBlockSlice(PreviewTextureFormat format, ReadOnlySpan<byte> compressed,
        int width, int height, Span<byte> bgraOut) =>
        PreviewTextureFormatInfo.DecodeCompressedSliceToBgra8(format, compressed, width, height, bgraOut);

    internal bool IsHardwareCompressed(
        PreviewTextureFormat format,
        ShaderPreviewTextureDimension dimension = ShaderPreviewTextureDimension.Texture2D)
    {
        ResolvedVkFormat resolved = ResolveTextureFormat(format, srgb: false, dimension: dimension);
        return resolved.IsCompressed && resolved.UploadTransform == CpuUploadTransform.None;
    }

    internal static uint ResolveTexelBufferFormat(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Rgba32Float => VK_FORMAT_R32G32B32A32_SFLOAT,
        PreviewTextureFormat.Rgba16Float => VK_FORMAT_R16G16B16A16_SFLOAT,
        PreviewTextureFormat.R11G11B10Float => VK_FORMAT_B10G11R11_UFLOAT_PACK32,
        PreviewTextureFormat.Rgba8Unorm => VK_FORMAT_R8G8B8A8_UNORM,
        PreviewTextureFormat.Bgra8Unorm => VK_FORMAT_B8G8R8A8_UNORM,
        PreviewTextureFormat.Rg16Float => VK_FORMAT_R16G16_SFLOAT,
        PreviewTextureFormat.R32Float => VK_FORMAT_R32_SFLOAT,
        PreviewTextureFormat.Rg8Unorm => VK_FORMAT_R8G8_UNORM,
        PreviewTextureFormat.R16Float => VK_FORMAT_R16_SFLOAT,
        PreviewTextureFormat.R16Unorm => VK_FORMAT_R16_UNORM,
        PreviewTextureFormat.R8Unorm => VK_FORMAT_R8_UNORM,
        _ => throw new NotSupportedException($"Preview texture format {format} cannot be bound as a Vulkan texel buffer.")
    };

    internal static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1UL) & ~(alignment - 1UL);
}
