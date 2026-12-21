using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal readonly record struct GlTextureFormatInfo(uint InternalFormat, uint PixelFormat, uint PixelType, bool IsCompressed);
internal readonly record struct VertexAttributeSlot(int Location, int ComponentCount, int ByteOffset, int InputSlot, PreviewVertexAttributeFormat Format, DxbcComponentType ComponentType);
internal struct BindlessUniform(GlslCombinedSamplerBinding binding, int location)
{
    public readonly GlslCombinedSamplerBinding Binding = binding;
    public readonly int Location = location;
    public ulong CurrentHandle;
}

internal sealed class GlBufferResource
{
    internal GlBufferResource(uint glBuffer, uint tboTexture, PreviewBufferKind kind, int byteSize, int structureStride, bool mutable, byte[]? cpuShadow)
    {
        GlBuffer = glBuffer;
        TboTexture = tboTexture;
        Kind = kind;
        ByteSize = byteSize;
        StructureStride = structureStride;
        Mutable = mutable;
        CpuShadow = cpuShadow;
    }

    internal uint GlBuffer { get; }
    internal uint TboTexture { get; set; }
    internal PreviewBufferKind Kind { get; }
    internal int ByteSize { get; set; }
    internal int StructureStride { get; }
    internal bool Mutable { get; }
    internal byte[]? CpuShadow { get; set; }
    internal byte[]? ConstantReadbackCache { get; set; }
}

internal sealed class GlComputeBufferResource
{
    internal GlComputeBufferResource(uint glBuffer, uint tboTexture, int elementCount, int elementStride, int byteSize)
    {
        GlBuffer = glBuffer;
        TboTexture = tboTexture;
        ElementCount = elementCount;
        ElementStride = elementStride;
        ByteSize = byteSize;
    }

    internal uint GlBuffer { get; }
    internal uint TboTexture { get; set; }
    internal int ElementCount { get; }
    internal int ElementStride { get; }
    internal int ByteSize { get; }
}

internal sealed record GlAppendBufferResource(uint DataBuffer, uint CounterBuffer, int Capacity, int ElementStride);

internal sealed class GlTextureResource
{
    internal GlTextureResource(uint glTexture, uint target, PreviewTextureDesc desc, GlTextureFormatInfo format)
    {
        GlTexture = glTexture;
        Target = target;
        Desc = desc;
        Format = format;
    }

    internal uint GlTexture { get; }
    internal Dictionary<int, ulong>? ResidentHandles { get; set; }
    internal bool IsLayerView { get; init; }
    internal uint Target { get; }
    internal PreviewTextureDesc Desc { get; }
    internal GlTextureFormatInfo Format { get; }
    internal uint ShadowDepthMirror { get; set; }
    internal bool ShadowDepthMirrorDirty { get; set; }
}
internal sealed record GlSamplerResource(uint GlSampler, PreviewSamplerDesc Desc)
{
    internal HashSet<GlTextureResource>? ResidentTextures { get; set; }
}

internal sealed record GlGraphicsPipelineResource(
    uint Program,
    uint Vao,
    PreviewGraphicsPipelineDesc Desc,
    TranslatedGraphicsProgram Translated,
    VertexAttributeSlot[] VertexAttributes,
    BindlessUniform[]? Bindless);

internal sealed record GlCompiledComputeVariant(
    uint Program,
    TranslatedComputeProgram Translated,
    Dictionary<int, DxbcImageFormat> OutputFormats);

internal sealed class GlComputePipelineResource
{
    internal GlComputePipelineResource(PreviewComputePipelineDesc desc, DxbcProgram parsedProgram)
    {
        Desc = desc;
        ParsedProgram = parsedProgram;
    }

    internal PreviewComputePipelineDesc Desc { get; }
    internal DxbcProgram ParsedProgram { get; }
    internal List<GlCompiledComputeVariant> CompiledVariants { get; } = new();
    internal GlCompiledComputeVariant? LastVariant { get; set; }
}
