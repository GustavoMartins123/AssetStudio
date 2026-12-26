using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal static class DxbcProgramCache
{
    private const string SlotName = "dxbc.programs";

    internal static DxbcProgram GetOrParse(
        IShaderArtifactShareHub hub,
        ReadOnlySpan<byte> bytecode,
        ShaderContentDigest digest = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        long start = Stopwatch.GetTimestamp();
        ShaderContentDigest key = digest.IsZero ? ShaderContentDigest.Compute(bytecode) : digest;
        var cache = hub.GetOrCreateCache<ShaderContentDigest, DxbcProgram>(SlotName);
        if (cache.TryGet(key, out DxbcProgram? cached))
        {
            hub.Telemetry.RecordStage(ShaderPipelineStage.Parsing, Stopwatch.GetTimestamp() - start, cacheHit: true);
            return cached;
        }

        byte[] copy = bytecode.ToArray();
        DxbcProgram result = cache.GetOrAdd(
            key,
            _ => DxbcParser.Parse(copy),
            out bool hit,
            out bool coalesced);
        hub.Telemetry.RecordStage(ShaderPipelineStage.Parsing, Stopwatch.GetTimestamp() - start, cacheHit: hit, coalesced: coalesced);
        return result;
    }

    internal static DxbcProgram GetOrParse(
        IShaderArtifactShareHub hub,
        byte[] bytecode,
        ShaderContentDigest digest = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(bytecode);
        long start = Stopwatch.GetTimestamp();
        ShaderContentDigest key = digest.IsZero ? ShaderContentDigest.Compute(bytecode) : digest;
        var cache = hub.GetOrCreateCache<ShaderContentDigest, DxbcProgram>(SlotName);
        DxbcProgram result = cache.GetOrAdd(
            key,
            _ => DxbcParser.Parse(bytecode),
            out bool hit,
            out bool coalesced);
        hub.Telemetry.RecordStage(ShaderPipelineStage.Parsing, Stopwatch.GetTimestamp() - start, cacheHit: hit, coalesced: coalesced);
        return result;
    }

    internal static ShaderContentDigest ComputeProfileDigest(GlslTargetProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var limits = profile.TextureLimits;
        var limitsDigest = limits == null
            ? ShaderContentDigest.Zero
            : ShaderCacheCapabilityFingerprint.ComputeTextureLimitsDigest(
                limits.Pixel,
                limits.Vertex,
                limits.Geometry,
                limits.Hull,
                limits.Domain,
                limits.Combined,
                limits.Bindless);
        return new ShaderCacheCapabilityFingerprint(
            TargetApiVersion: 0u,
            MaxSpirVVersion: 0u,
            GlslVersion: profile.GlslVersion,
            SupportsBindlessTextures: limits?.Bindless ?? false,
            SupportsClipControlZeroToOne: profile.UseClipControlZeroToOne,
            FlipClipY: profile.FlipClipY,
            SupportsGeometryShader: false,
            SupportsTessellationShader: false,
            SupportsFragmentStoresAndAtomics: false,
            SupportsImageCubeArray: false,
            SupportsShaderOutputLayer: false,
            SupportsShaderStorageBuffers: profile.SupportsShaderStorageBuffers,
            SupportsComputeShaders: profile.SupportsComputeShaders,
            SupportsVertexLayerOutput: profile.SupportsVertexLayerOutput,
            SupportsTextureQueryLevels: profile.SupportsTextureQueryLevels,
            TextureLimitsDigest: limitsDigest,
            EnableDynamicDescriptorIndexing: false,
            EnableTypedBuffers: false,
            AllowNonRasterStages: false).ComputeDigest();
    }

    internal static ShaderContentDigest ComputeUavTextureFormatsDigest(IReadOnlyDictionary<int, DxbcImageFormat>? uavFormats)
    {
        if (uavFormats == null || uavFormats.Count == 0)
        {
            return ShaderContentDigest.Zero;
        }

        var pairs = new (int Slot, int Format)[uavFormats.Count];
        int index = 0;
        foreach (var (slot, format) in uavFormats)
        {
            pairs[index++] = (slot, (int)format);
        }
        return GlslComputeTranslationCacheKey.ComputeUavTextureFormatsDigest(pairs);
    }
}

internal static class SharedTextureSlotsExtensions
{
    internal static ShaderContentDigest ComputeDigest(
        this SharedTextureSlots? slots,
        IReadOnlyList<DxbcResourceDecl> fragmentResources,
        IReadOnlyList<DxbcInstruction>? fragmentInstructions = null)
    {
        if (slots == null)
        {
            return ShaderContentDigest.Zero;
        }

        var seen = new HashSet<int>();
        List<(int Slot, int Source, int Layer)>? overrides = null;
        for (int i = 0; i < fragmentResources.Count; i++)
        {
            int slot = fragmentResources[i].Slot;
            if (!seen.Add(slot))
            {
                continue;
            }
            var (source, layer) = slots.Resolve(slot);
            if (source != slot || layer != -1)
            {
                (overrides ??= new List<(int, int, int)>()).Add((slot, source, layer));
            }
        }

        if (fragmentInstructions != null)
        {
            for (int i = 0; i < fragmentInstructions.Count; i++)
            {
                var ops = fragmentInstructions[i].Operands;
                for (int j = 0; j < ops.Length; j++)
                {
                    var op = ops[j];
                    if (op.Type == DxbcOperandType.Resource && op.Indices.Length > 0 && !op.Indices[0].IsRelative)
                    {
                        int slot = unchecked((int)op.Indices[0].Immediate);
                        if (!seen.Add(slot))
                        {
                            continue;
                        }
                        var (source, layer) = slots.Resolve(slot);
                        if (source != slot || layer != -1)
                        {
                            (overrides ??= new List<(int, int, int)>()).Add((slot, source, layer));
                        }
                    }
                }
            }
        }

        if (overrides == null)
        {
            return ShaderContentDigest.Zero;
        }

        return GlslGraphicsTranslationCacheKey.ComputeSharedTextureSlotsDigest(
            CollectionsMarshal.AsSpan(overrides));
    }
}

internal sealed record GlslTextureLimits(int Pixel, int Vertex, int Geometry, int Hull, int Domain, int Combined, bool Bindless)
{
    internal int ForStage(DxbcShaderStage stage) => stage switch
    {
        DxbcShaderStage.Pixel => Pixel,
        DxbcShaderStage.Vertex => Vertex,
        DxbcShaderStage.Geometry => Geometry,
        DxbcShaderStage.Hull => Hull,
        DxbcShaderStage.Domain => Domain,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };
}

internal sealed record GlslTargetProfile(
    int GlslVersion,
    bool UseClipControlZeroToOne,
    bool SupportsShaderStorageBuffers,
    bool SupportsComputeShaders,
    bool SupportsVertexLayerOutput,
    bool SupportsTextureQueryLevels,
    bool FlipClipY = true)
{
    internal GlslTextureLimits? TextureLimits { get; init; }
    public static GlslTargetProfile OpenGl45Core => new(430, true, true, true, true, true, true);
    public static GlslTargetProfile OpenGl43Core => new(430, false, true, true, false, true, true);
    public static GlslTargetProfile OpenGl41Core => new(410, false, false, false, false, false, true);
}

internal sealed record GlslVertexInputBinding(
    int Location,
    string SemanticName,
    uint SemanticIndex,
    uint Register,
    int ComponentCount,
    DxbcComponentType ComponentType);

internal sealed record GlslUniformBufferBinding(
    DxbcShaderStage Stage,
    int DxbcSlot,
    string GlslBlockName,
    int BindingPoint,
    int Vec4Count);

internal sealed record GlslCombinedSamplerBinding(
    DxbcShaderStage Stage,
    int TextureSlot,
    int SamplerSlot,
    string GlslUniformName,
    int TextureUnit,
    DxbcResourceDimension Dimension,
    bool IsShadowComparison,
    bool IsMultisampled,
    DxbcReturnType ReturnType)
{
    internal bool IsBindless => TextureUnit < 0;
}

internal sealed record GlslStorageBufferBinding(
    DxbcShaderStage Stage,
    int DxbcSlot,
    bool IsUnorderedAccess,
    bool IsAppendBuffer,
    bool UsesTextureBuffer,
    int BindingPoint,
    int TextureUnit,
    int CounterBindingPoint,
    string GlslName,
    uint ElementStride);

internal sealed record GlslImageBinding(
    int DxbcUavSlot,
    int ImageUnit,
    string GlslName,
    DxbcResourceDimension Dimension,
    DxbcReturnType ReturnType,
    DxbcImageFormat Format,
    bool IsReadWrite)
{
    internal string? ExplicitGlslFormat { get; init; }
}

internal sealed record GlslFragmentOutputBinding(
    int TargetIndex,
    string GlslOutputName);

internal sealed record TranslatedGlslStage(
    DxbcShaderStage Stage,
    string GlslSource);

internal sealed record DxbcGraphicsTranslationRequest(
    byte[] VertexBytecode,
    byte[]? FragmentBytecode,
    GlslTargetProfile Profile,
    byte[]? GeometryBytecode = null,
    byte[]? HullBytecode = null,
    byte[]? DomainBytecode = null,
    bool ForceLayerArrayOutput = false,
    bool HasAppendBuffer = false,
    SharedTextureSlots? SharedFragmentTextures = null);

internal sealed record TranslatedGraphicsProgram(
    GlslTargetProfile Profile,
    TranslatedGlslStage Vertex,
    TranslatedGlslStage? Fragment,
    TranslatedGlslStage? Geometry,
    TranslatedGlslStage? TessControl,
    TranslatedGlslStage? TessEvaluation,
    bool UsesSynthesizedLayerGeometryShader,
    IReadOnlyList<GlslVertexInputBinding> VertexInputs,
    IReadOnlyList<GlslUniformBufferBinding> UniformBuffers,
    IReadOnlyList<GlslCombinedSamplerBinding> CombinedSamplers,
    IReadOnlyList<GlslStorageBufferBinding> StorageBuffers,
    IReadOnlyList<GlslFragmentOutputBinding> FragmentOutputs,
    bool WritesDepth,
    int TessellationControlPoints)
{
    public IReadOnlyList<string> InterfaceDiagnostics { get; init; } = [];
}

internal sealed record DxbcComputeTranslationRequest(
    byte[] ComputeBytecode,
    GlslTargetProfile Profile,
    IReadOnlyDictionary<int, DxbcImageFormat>? UavTextureFormats = null);

internal sealed record TranslatedComputeProgram(
    GlslTargetProfile Profile,
    TranslatedGlslStage Compute,
    uint ThreadsX,
    uint ThreadsY,
    uint ThreadsZ,
    IReadOnlyList<GlslUniformBufferBinding> UniformBuffers,
    IReadOnlyList<GlslCombinedSamplerBinding> CombinedSamplers,
    IReadOnlyList<GlslStorageBufferBinding> StorageBuffers,
    IReadOnlyList<GlslImageBinding> Images);
