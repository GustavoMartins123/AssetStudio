using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal readonly record struct GlTextureFormatInfo(uint InternalFormat, uint PixelFormat, uint PixelType, bool IsCompressed);
internal readonly record struct VertexAttributeSlot(int Location, int ComponentCount, int ByteOffset, int InputSlot, PreviewVertexAttributeFormat Format, DxbcComponentType ComponentType);
internal struct BindlessUniform(GlslCombinedSamplerBinding binding, int location)
{
    public readonly GlslCombinedSamplerBinding Binding = binding;
    public readonly int Location = location;
    public ulong CurrentHandle;
}

internal static class OpenGlMemoryMath
{
    internal static long SaturatingAdd(long a, long b)
    {
        if (b <= 0L)
        {
            return a;
        }
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    internal static int SaturatingAddInt(int a, int b)
    {
        if (b <= 0)
        {
            return a;
        }
        return a > int.MaxValue - b ? int.MaxValue : a + b;
    }

    internal static long AlignUp(long value, long alignment)
    {
        if (value <= 0L)
        {
            return 0L;
        }
        long align = Math.Max(1L, alignment);
        long remainder = value % align;
        if (remainder == 0L)
        {
            return value;
        }
        return SaturatingAdd(value, align - remainder);
    }
}

internal static class OpenGlMemoryCategoryInference
{
    internal static GpuMemoryCategory InferBufferCategory(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => GpuMemoryCategory.VertexBuffers,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => GpuMemoryCategory.IndexBuffers,
        PreviewBufferKind.Constant => GpuMemoryCategory.ConstantBuffers,
        PreviewBufferKind.StructuredShaderResource => GpuMemoryCategory.StorageBuffers,
        _ => GpuMemoryCategory.StorageBuffers
    };

    internal static GpuMemoryCategory InferTextureCategory(PreviewTextureDesc desc)
    {
        if (desc.SharedKeyedMutex)
        {
            return GpuMemoryCategory.SharedResources;
        }
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 || PreviewTextureFormatInfo.IsDepthFormat(desc.Format))
        {
            return GpuMemoryCategory.DepthBuffers;
        }
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0)
        {
            return GpuMemoryCategory.RenderTargets;
        }
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0)
        {
            return GpuMemoryCategory.ComputeResources;
        }
        return GpuMemoryCategory.Textures;
    }
}

internal sealed class GlBufferResource
{
    internal GlBufferResource(
        uint glBuffer,
        uint tboTexture,
        PreviewBufferKind kind,
        long byteSize,
        int structureStride,
        bool mutable,
        byte[]? cpuShadow,
        GpuMemoryCategory? category = null,
        long allocatedCapacityBytes = -1L)
    {
        GlBuffer = glBuffer;
        TboTexture = tboTexture;
        Kind = kind;
        ByteSize = byteSize;
        AllocatedCapacityBytes = allocatedCapacityBytes >= 0L ? allocatedCapacityBytes : byteSize;
        StructureStride = structureStride;
        Mutable = mutable;
        CpuShadow = cpuShadow;
        Category = category ?? OpenGlMemoryCategoryInference.InferBufferCategory(kind);
        PeakRecentUsedBytes = byteSize;
        ConstantPrefixBytes = byteSize;
    }

    internal uint GlBuffer { get; set; }
    internal uint TboTexture { get; set; }
    internal PreviewBufferKind Kind { get; }
    internal long ByteSize { get; set; }
    internal long AllocatedCapacityBytes { get; set; }
    internal int StructureStride { get; }
    internal bool Mutable { get; }
    internal GpuMemoryCategory Category { get; set; }
    internal int ConsecutiveUndersizedUpdates { get; set; }
    internal long PeakRecentUsedBytes { get; set; }
    // Bytes at and past this offset are known zero in a mutable constant store.
    internal long ConstantPrefixBytes { get; set; }
    internal byte[]? CpuShadow { get; set; }
    internal byte[]? ConstantReadbackCache { get; set; }
}

internal sealed class GlComputeBufferResource
{
    internal GlComputeBufferResource(uint glBuffer, uint tboTexture, int elementCount, int elementStride, long byteSize)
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
    internal long ByteSize { get; }
    internal GpuMemoryCategory Category => GpuMemoryCategory.ComputeResources;
}

internal sealed record GlAppendBufferResource(uint DataBuffer, uint CounterBuffer, int Capacity, int ElementStride)
{
    internal long DataByteSize => (long)Capacity * ElementStride;
    internal long TotalByteSize => DataByteSize + sizeof(uint);
    internal GpuMemoryCategory Category => GpuMemoryCategory.ComputeResources;
}

internal sealed class GlTextureResource
{
    internal GlTextureResource(
        uint glTexture,
        uint target,
        PreviewTextureDesc desc,
        GlTextureFormatInfo format,
        GpuMemoryCategory? category = null)
    {
        GlTexture = glTexture;
        Target = target;
        Desc = desc;
        Format = format;
        Category = category ?? OpenGlMemoryCategoryInference.InferTextureCategory(desc);
    }

    internal uint GlTexture { get; }
    internal Dictionary<int, ulong>? ResidentHandles { get; set; }
    internal bool IsLayerView { get; init; }
    internal bool? IsImmutableStorage { get; set; }
    internal bool HasMutableMipClamp { get; set; }
    internal int MutableBaseMip { get; set; }
    internal int MutableMaxMip { get; set; }
    internal uint Target { get; }
    internal PreviewTextureDesc Desc { get; }
    internal GlTextureFormatInfo Format { get; }
    internal GpuMemoryCategory Category { get; set; }
    internal uint ShadowDepthMirror { get; set; }
    internal long ShadowDepthMirrorBytes { get; set; }
    internal bool ShadowDepthMirrorDirty { get; set; }
    internal Dictionary<int, uint>? PerMipViews { get; set; }
}

internal sealed record GlSamplerResource(uint GlSampler, PreviewSamplerDesc Desc)
{
    internal HashSet<GlTextureResource>? ResidentTextures { get; set; }
}

internal readonly record struct GlGraphicsProgramCacheKey(
    ShaderContentDigest VertexDigest,
    ShaderContentDigest FragmentDigest,
    ShaderContentDigest GeometryDigest,
    ShaderContentDigest HullDigest,
    ShaderContentDigest DomainDigest,
    ShaderContentDigest ProfileDigest,
    bool ForceLayerArrayOutput,
    bool HasAppendBuffer,
    ShaderContentDigest SharedFragmentTexturesDigest,
    string TranslatorVersion)
{
    public string TranslatorVersion { get; init; } = TranslatorVersion ?? string.Empty;

    internal ShaderContentDigest ComputeKeyDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(VertexDigest);
        builder.AppendDigest(FragmentDigest);
        builder.AppendDigest(GeometryDigest);
        builder.AppendDigest(HullDigest);
        builder.AppendDigest(DomainDigest);
        builder.AppendDigest(ProfileDigest);
        builder.AppendBool(ForceLayerArrayOutput);
        builder.AppendBool(HasAppendBuffer);
        builder.AppendDigest(SharedFragmentTexturesDigest);
        builder.AppendUtf8(TranslatorVersion);
        return builder.Finish();
    }
}

internal readonly record struct GlComputeVariantKey(
    ShaderContentDigest ComputeDigest,
    ShaderContentDigest UavTextureFormatsDigest,
    ShaderContentDigest ProfileDigest,
    string TranslatorVersion)
{
    public string TranslatorVersion { get; init; } = TranslatorVersion ?? string.Empty;

    internal ShaderContentDigest ComputeKeyDigest()
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(ComputeDigest);
        builder.AppendDigest(UavTextureFormatsDigest);
        builder.AppendDigest(ProfileDigest);
        builder.AppendUtf8(TranslatorVersion);
        return builder.Finish();
    }
}

internal sealed record GlCachedGraphicsProgram(
    uint Program,
    TranslatedGraphicsProgram Translated,
    BindlessUniform[]? Bindless,
    long ProgramBytes);

internal sealed record GlGraphicsPipelineResource(
    uint Program,
    uint Vao,
    PreviewGraphicsPipelineDesc Desc,
    TranslatedGraphicsProgram Translated,
    VertexAttributeSlot[] VertexAttributes,
    BindlessUniform[]? Bindless,
    long ProgramBytes = 0L,
    uint SharedProgram = 0u)
{
    internal bool Generated { get; init; }
    internal bool Direct3DClipCoordinates { get; init; }
    internal uint EffectiveProgram => SharedProgram != 0u ? SharedProgram : Program;
}

internal sealed record GlCompiledComputeVariant(
    uint Program,
    TranslatedComputeProgram Translated,
    Dictionary<int, DxbcImageFormat> OutputFormats,
    long ProgramBytes = 0L,
    uint SharedProgram = 0u)
{
    internal uint EffectiveProgram => SharedProgram != 0u ? SharedProgram : Program;

    // Native GLSL permits readonly images in the image unit namespace. DXBC UAVs
    // already distinguish read/write from write-only and have no such units.
    internal HashSet<int>? ReadOnlyImages { get; init; }

    internal uint ImageAccess(GlslImageBinding binding) => ReadOnlyImages?.Contains(binding.ImageUnit) == true
        ? GlDispatchTable.GL_READ_ONLY
        : binding.IsReadWrite ? GlDispatchTable.GL_READ_WRITE : GlDispatchTable.GL_WRITE_ONLY;
}

internal sealed class GlComputePipelineResource
{
    internal GlComputePipelineResource(PreviewComputePipelineDesc desc, DxbcProgram parsedProgram)
        : this(desc, parsedProgram, ShaderContentDigest.Compute(desc.Kernel.Stage.Bytecode))
    {
    }

    internal GlComputePipelineResource(PreviewComputePipelineDesc desc, DxbcProgram parsedProgram, ShaderContentDigest computeDigest)
    {
        Desc = desc;
        ParsedProgram = parsedProgram;
        ComputeDigest = computeDigest;
    }

    internal PreviewComputePipelineDesc Desc { get; }
    internal OpenGlSourceBindings? Generated { get; init; }
    internal DxbcProgram? ParsedProgram { get; }
    internal ShaderContentDigest ComputeDigest { get; }
    internal bool IsNativeGlsl => Desc.NativeCompute is { IrFormat: PreviewShaderIrFormat.GlslCore or PreviewShaderIrFormat.GlslEs };
    internal List<GlCompiledComputeVariant> CompiledVariants { get; } = new();
    internal GlCompiledComputeVariant? LastVariant { get; set; }
}
