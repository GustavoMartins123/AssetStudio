using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Dxbc;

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
    bool IsReadWrite);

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
    int TessellationControlPoints);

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
