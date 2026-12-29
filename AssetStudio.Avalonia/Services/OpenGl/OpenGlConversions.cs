using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal static class OpenGlConversions
{
    internal static uint MapTopology(PreviewPrimitiveTopology topology) => topology switch
    {
        PreviewPrimitiveTopology.TriangleList => GlDispatchTable.GL_TRIANGLES,
        PreviewPrimitiveTopology.TrianglePatchList => GlDispatchTable.GL_PATCHES,
        PreviewPrimitiveTopology.PointList => GlDispatchTable.GL_POINTS,
        _ => throw new ArgumentOutOfRangeException(nameof(topology))
    };

    internal static uint MapDepthFunc(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Never => GlDispatchTable.GL_NEVER,
        ShaderPreviewDepth.Less => GlDispatchTable.GL_LESS,
        ShaderPreviewDepth.Equal => GlDispatchTable.GL_EQUAL,
        ShaderPreviewDepth.LEqual => GlDispatchTable.GL_LEQUAL,
        ShaderPreviewDepth.Greater => GlDispatchTable.GL_GREATER,
        ShaderPreviewDepth.NotEqual => GlDispatchTable.GL_NOTEQUAL,
        ShaderPreviewDepth.GEqual => GlDispatchTable.GL_GEQUAL,
        ShaderPreviewDepth.Always or ShaderPreviewDepth.Off => GlDispatchTable.GL_ALWAYS,
        _ => GlDispatchTable.GL_LEQUAL
    };

    internal static uint MapStencilOp(ShaderPreviewStencilOp op) => op switch
    {
        ShaderPreviewStencilOp.Keep => GlDispatchTable.GL_KEEP,
        ShaderPreviewStencilOp.Zero => GlDispatchTable.GL_ZERO,
        ShaderPreviewStencilOp.Replace => GlDispatchTable.GL_REPLACE,
        ShaderPreviewStencilOp.IncrSat => GlDispatchTable.GL_INCR,
        ShaderPreviewStencilOp.DecrSat => GlDispatchTable.GL_DECR,
        ShaderPreviewStencilOp.Invert => GlDispatchTable.GL_INVERT,
        ShaderPreviewStencilOp.IncrWrap => GlDispatchTable.GL_INCR_WRAP,
        ShaderPreviewStencilOp.DecrWrap => GlDispatchTable.GL_DECR_WRAP,
        _ => GlDispatchTable.GL_KEEP
    };

    internal static uint MapBlendFactor(ShaderPreviewBlend factor, bool alpha) => factor switch
    {
        ShaderPreviewBlend.Zero => GlDispatchTable.GL_ZERO,
        ShaderPreviewBlend.One => GlDispatchTable.GL_ONE,
        ShaderPreviewBlend.SrcColor => alpha ? GlDispatchTable.GL_SRC_ALPHA : GlDispatchTable.GL_SRC_COLOR,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? GlDispatchTable.GL_ONE_MINUS_SRC_ALPHA : GlDispatchTable.GL_ONE_MINUS_SRC_COLOR,
        ShaderPreviewBlend.DstColor => alpha ? GlDispatchTable.GL_DST_ALPHA : GlDispatchTable.GL_DST_COLOR,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? GlDispatchTable.GL_ONE_MINUS_DST_ALPHA : GlDispatchTable.GL_ONE_MINUS_DST_COLOR,
        ShaderPreviewBlend.SrcAlpha => GlDispatchTable.GL_SRC_ALPHA,
        ShaderPreviewBlend.OneMinusSrcAlpha => GlDispatchTable.GL_ONE_MINUS_SRC_ALPHA,
        ShaderPreviewBlend.DstAlpha => GlDispatchTable.GL_DST_ALPHA,
        ShaderPreviewBlend.OneMinusDstAlpha => GlDispatchTable.GL_ONE_MINUS_DST_ALPHA,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? GlDispatchTable.GL_ONE : GlDispatchTable.GL_SRC_ALPHA_SATURATE,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}.")
    };

    internal static uint MapBlendOp(ShaderPreviewBlendOp op) => op switch
    {
        ShaderPreviewBlendOp.Add => GlDispatchTable.GL_FUNC_ADD,
        ShaderPreviewBlendOp.Sub => GlDispatchTable.GL_FUNC_SUBTRACT,
        ShaderPreviewBlendOp.RevSub => GlDispatchTable.GL_FUNC_REVERSE_SUBTRACT,
        ShaderPreviewBlendOp.Min => GlDispatchTable.GL_MIN,
        ShaderPreviewBlendOp.Max => GlDispatchTable.GL_MAX,
        _ => GlDispatchTable.GL_FUNC_ADD
    };

    internal static ShaderPreviewProgramKind MapFromDxbcStage(DxbcShaderStage stage) => stage switch
    {
        DxbcShaderStage.Pixel => ShaderPreviewProgramKind.Pixel,
        DxbcShaderStage.Vertex => ShaderPreviewProgramKind.Vertex,
        DxbcShaderStage.Geometry => ShaderPreviewProgramKind.Geometry,
        DxbcShaderStage.Hull => ShaderPreviewProgramKind.Hull,
        DxbcShaderStage.Domain => ShaderPreviewProgramKind.Domain,
        DxbcShaderStage.Compute => ShaderPreviewProgramKind.Compute,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    internal static DxbcImageFormat MapToDxbcImageFormat(PreviewTextureFormat format) => format switch
    {
        PreviewTextureFormat.Rgba32Float => DxbcImageFormat.Rgba32Float,
        PreviewTextureFormat.Rgba16Float => DxbcImageFormat.Rgba16Float,
        PreviewTextureFormat.Rgba8Unorm => DxbcImageFormat.Rgba8Unorm,
        PreviewTextureFormat.Rg16Float => DxbcImageFormat.Rg16Float,
        PreviewTextureFormat.R32Float => DxbcImageFormat.R32Float,
        PreviewTextureFormat.Rg8Unorm => DxbcImageFormat.Rg8Unorm,
        PreviewTextureFormat.R16Float => DxbcImageFormat.R16Float,
        PreviewTextureFormat.R16Unorm => DxbcImageFormat.R16Unorm,
        PreviewTextureFormat.R8Unorm => DxbcImageFormat.R8Unorm,
        PreviewTextureFormat.A8Unorm => DxbcImageFormat.A8Unorm,
        _ => throw new NotSupportedException($"Texture format {format} is not supported as a compute image.")
    };

    private const uint GL_RGBA16 = 0x805B;
    private const uint GL_RGB10_A2 = 0x8059;
    private const uint GL_RG16 = 0x822C;
    private const uint GL_RG32F = 0x8230;
    private const uint GL_R8I = 0x8231;
    private const uint GL_R8UI = 0x8232;
    private const uint GL_R16I = 0x8233;
    private const uint GL_R16UI = 0x8234;
    private const uint GL_R32I = 0x8235;
    private const uint GL_RG8I = 0x8237;
    private const uint GL_RG8UI = 0x8238;
    private const uint GL_RG16I = 0x8239;
    private const uint GL_RG16UI = 0x823A;
    private const uint GL_RG32I = 0x823B;
    private const uint GL_RG32UI = 0x823C;
    private const uint GL_RGBA32UI = 0x8D70;
    private const uint GL_RGBA16UI = 0x8D76;
    private const uint GL_RGBA8UI = 0x8D7C;
    private const uint GL_RGBA32I = 0x8D82;
    private const uint GL_RGBA16I = 0x8D88;
    private const uint GL_RGBA8I = 0x8D8E;
    private const uint GL_R8_SNORM = 0x8F94;
    private const uint GL_RG8_SNORM = 0x8F95;
    private const uint GL_RGBA8_SNORM = 0x8F97;
    private const uint GL_R16_SNORM = 0x8F98;
    private const uint GL_RG16_SNORM = 0x8F99;
    private const uint GL_RGBA16_SNORM = 0x8F9B;
    private const uint GL_RGB10_A2UI = 0x906F;

    internal static uint MapImageInternalFormat(DxbcImageFormat format) =>
        MapImageInternalFormat(format, DxbcReturnType.Float, explicitGlslFormat: null);

    internal static uint MapImageInternalFormat(DxbcImageFormat format, DxbcReturnType returnType, string? explicitGlslFormat = null)
    {
        if (!string.IsNullOrEmpty(explicitGlslFormat))
        {
            switch (explicitGlslFormat)
            {
                case "rgba32f": return GlDispatchTable.GL_RGBA32F;
                case "rgba16f": return GlDispatchTable.GL_RGBA16F;
                case "rg32f": return GL_RG32F;
                case "rg16f": return GlDispatchTable.GL_RG16F;
                case "r11f_g11f_b10f": return GlDispatchTable.GL_R11F_G11F_B10F;
                case "r32f": return GlDispatchTable.GL_R32F;
                case "r16f": return GlDispatchTable.GL_R16F;
                case "rgba16": return GL_RGBA16;
                case "rgb10_a2": return GL_RGB10_A2;
                case "rgba8": return GlDispatchTable.GL_RGBA8;
                case "rg16": return GL_RG16;
                case "rg8": return GlDispatchTable.GL_RG8;
                case "r16": return GlDispatchTable.GL_R16;
                case "r8": return GlDispatchTable.GL_R8;
                case "rgba16_snorm": return GL_RGBA16_SNORM;
                case "rgba8_snorm": return GL_RGBA8_SNORM;
                case "rg16_snorm": return GL_RG16_SNORM;
                case "rg8_snorm": return GL_RG8_SNORM;
                case "r16_snorm": return GL_R16_SNORM;
                case "r8_snorm": return GL_R8_SNORM;
                case "rgba32ui": return GL_RGBA32UI;
                case "rgba16ui": return GL_RGBA16UI;
                case "rgb10_a2ui": return GL_RGB10_A2UI;
                case "rgba8ui": return GL_RGBA8UI;
                case "rg32ui": return GL_RG32UI;
                case "rg16ui": return GL_RG16UI;
                case "rg8ui": return GL_RG8UI;
                case "r32ui": return GlDispatchTable.GL_R32UI;
                case "r16ui": return GL_R16UI;
                case "r8ui": return GlDispatchTable.GL_R8UI;
                case "rgba32i": return GL_RGBA32I;
                case "rgba16i": return GL_RGBA16I;
                case "rgba8i": return GL_RGBA8I;
                case "rg32i": return GL_RG32I;
                case "rg16i": return GL_RG16I;
                case "rg8i": return GL_RG8I;
                case "r32i": return GL_R32I;
                case "r16i": return GL_R16I;
                case "r8i": return GL_R8I;
            }
        }

        if (returnType == DxbcReturnType.SInt)
        {
            return format switch
            {
                DxbcImageFormat.Rgba32Float => GL_RGBA32I,
                DxbcImageFormat.Rgba16Float => GL_RGBA16I,
                DxbcImageFormat.Rgba8Unorm => GL_RGBA8I,
                DxbcImageFormat.Rg16Float => GL_RG16I,
                DxbcImageFormat.R32Float => GL_R32I,
                DxbcImageFormat.Rg8Unorm => GL_RG8I,
                DxbcImageFormat.R16Float or DxbcImageFormat.R16Unorm => GL_R16I,
                DxbcImageFormat.R8Unorm or DxbcImageFormat.A8Unorm => GL_R8I,
                _ => GL_RGBA32I
            };
        }
        if (returnType == DxbcReturnType.UInt)
        {
            return format switch
            {
                DxbcImageFormat.Rgba32Float => GL_RGBA32UI,
                DxbcImageFormat.Rgba16Float => GL_RGBA16UI,
                DxbcImageFormat.Rgba8Unorm => GL_RGBA8UI,
                DxbcImageFormat.Rg16Float => GL_RG16UI,
                DxbcImageFormat.R32Float => GlDispatchTable.GL_R32UI,
                DxbcImageFormat.Rg8Unorm => GL_RG8UI,
                DxbcImageFormat.R16Float or DxbcImageFormat.R16Unorm => GL_R16UI,
                DxbcImageFormat.R8Unorm or DxbcImageFormat.A8Unorm => GL_R8UI,
                _ => GL_RGBA32UI
            };
        }

        return format switch
        {
            DxbcImageFormat.Rgba32Float => GlDispatchTable.GL_RGBA32F,
            DxbcImageFormat.Rgba16Float => GlDispatchTable.GL_RGBA16F,
            DxbcImageFormat.Rgba8Unorm => GlDispatchTable.GL_RGBA8,
            DxbcImageFormat.Rg16Float => GlDispatchTable.GL_RG16F,
            DxbcImageFormat.R32Float => GlDispatchTable.GL_R32F,
            DxbcImageFormat.Rg8Unorm => GlDispatchTable.GL_RG8,
            DxbcImageFormat.R16Float => GlDispatchTable.GL_R16F,
            DxbcImageFormat.R16Unorm => GlDispatchTable.GL_R16,
            DxbcImageFormat.R8Unorm => GlDispatchTable.GL_R8,
            DxbcImageFormat.A8Unorm => GlDispatchTable.GL_R8,
            _ => GlDispatchTable.GL_RGBA16F
        };
    }
}
