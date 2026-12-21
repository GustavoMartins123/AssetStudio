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

    internal static uint MapImageInternalFormat(DxbcImageFormat format) => format switch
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

    // -------------------------------------------------------------------------
    // Resource Table Lookups & Records
    // -------------------------------------------------------------------------

}
