using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal enum DxbcShaderStage
{
    Pixel = 0,
    Vertex = 1,
    Geometry = 2,
    Hull = 3,
    Domain = 4,
    Compute = 5
}

internal enum DxbcComponentType : uint
{
    Unknown = 0,
    UInt32 = 1,
    SInt32 = 2,
    Float32 = 3
}

internal enum DxbcSystemValue : uint
{
    Undefined = 0,
    Position = 1,
    ClipDistance = 2,
    CullDistance = 3,
    RenderTargetArrayIndex = 4,
    ViewportArrayIndex = 5,
    VertexId = 6,
    PrimitiveId = 7,
    InstanceId = 8,
    IsFrontFace = 9,
    SampleIndex = 10,
    FinalQuadEdgeTessFactor = 11,
    FinalQuadInsideTessFactor = 12,
    FinalTriEdgeTessFactor = 13,
    FinalTriInsideTessFactor = 14,
    FinalLineDetailTessFactor = 15,
    FinalLineDensityTessFactor = 16,
    Target = 64,
    Depth = 65,
    Coverage = 66,
    DepthGreaterEqual = 67,
    DepthLessEqual = 68
}

internal enum DxbcResourceDimension : uint
{
    Unknown = 0,
    Buffer = 1,
    Texture1D = 2,
    Texture2D = 3,
    Texture2DMultisample = 4,
    Texture3D = 5,
    TextureCube = 6,
    Texture1DArray = 7,
    Texture2DArray = 8,
    Texture2DMultisampleArray = 9,
    TextureCubeArray = 10,
    RawBuffer = 11,
    StructuredBuffer = 12
}

internal enum DxbcReturnType : uint
{
    Unknown = 0,
    UNorm = 1,
    SNorm = 2,
    SInt = 3,
    UInt = 4,
    Float = 5,
    Mixed = 6,
    Double = 7,
    Continued = 8
}

internal enum DxbcInterpolationMode : uint
{
    Undefined = 0,
    Constant = 1,
    Linear = 2,
    LinearCentroid = 3,
    LinearNoPerspective = 4,
    LinearNoPerspectiveCentroid = 5,
    LinearSample = 6,
    LinearNoPerspectiveSample = 7
}

internal enum DxbcImageFormat
{
    Rgba32Float,
    Rgba16Float,
    Rgba8Unorm,
    Rg16Float,
    R32Float,
    Rg8Unorm,
    R16Float,
    R16Unorm,
    R8Unorm,
    A8Unorm
}

internal enum DxbcPrimitiveTopologyType : uint
{
    Undefined = 0,
    Point = 1,
    Line = 2,
    Triangle = 3,
    LineAdj = 6,
    TriangleAdj = 7,
    ControlPointPatch1 = 8,
    ControlPointPatch3 = 10
}

internal enum DxbcOutputTopology : uint
{
    Undefined = 0,
    PointList = 1,
    LineStrip = 3,
    TriangleStrip = 5
}

internal enum DxbcTessellatorDomain : uint
{
    Undefined = 0,
    Isoline = 1,
    Triangle = 2,
    Quad = 3
}

internal enum DxbcTessellatorPartitioning : uint
{
    Undefined = 0,
    Integer = 1,
    Pow2 = 2,
    FractionalOdd = 3,
    FractionalEven = 4
}

internal enum DxbcTessellatorOutputPrimitive : uint
{
    Undefined = 0,
    Point = 1,
    Line = 2,
    TriangleCw = 3,
    TriangleCcw = 4
}

internal sealed record DxbcSignatureElement(
    string SemanticName,
    uint SemanticIndex,
    DxbcSystemValue SystemValue,
    DxbcComponentType ComponentType,
    uint Register,
    byte Mask,
    byte ReadWriteMask,
    uint Stream = 0);

internal sealed record DxbcConstantBufferDecl(int Slot, int Vec4Count, bool DynamicIndexed);

internal sealed record DxbcResourceDecl(
    int Slot,
    DxbcResourceDimension Dimension,
    DxbcReturnType ReturnType,
    uint SampleCount,
    uint Stride);

internal sealed record DxbcSamplerDecl(int Slot, bool IsComparison);

internal sealed record DxbcUavDecl(
    int Slot,
    DxbcResourceDimension Dimension,
    DxbcReturnType ReturnType,
    uint Stride,
    bool GloballyCoherent,
    bool HasCounter);

internal sealed record DxbcTgsmDecl(int Slot, uint Stride, uint Count, bool IsStructured);

internal sealed record DxbcInputDecl(
    uint Register,
    byte Mask,
    DxbcInterpolationMode Interpolation,
    DxbcSystemValue SystemValue,
    bool IsIndexed = false,
    uint ArrayLength = 0);

internal sealed record DxbcOutputDecl(
    uint Register,
    byte Mask,
    DxbcSystemValue SystemValue,
    bool IsIndexed = false,
    uint ArrayLength = 0);

internal sealed record DxbcIndexableTempDecl(int Index, uint RegisterCount, uint ComponentCount);

internal enum DxbcOperandType : uint
{
    Temp = 0,
    Input = 1,
    Output = 2,
    IndexableTemp = 3,
    Immediate32 = 4,
    Immediate64 = 5,
    Sampler = 6,
    Resource = 7,
    ConstantBuffer = 8,
    ImmediateConstantBuffer = 9,
    Label = 10,
    InputPrimitiveId = 11,
    OutputDepth = 12,
    Null = 13,
    Rasterizer = 14,
    OutputCoverageMask = 15,
    Stream = 16,
    FunctionBody = 17,
    FunctionTable = 18,
    Interface = 19,
    FunctionInput = 20,
    FunctionOutput = 21,
    OutputControlPointId = 22,
    InputForkInstanceId = 23,
    InputJoinInstanceId = 24,
    InputControlPoint = 25,
    OutputControlPoint = 26,
    InputPatchConstant = 27,
    InputDomainPoint = 28,
    ThisPointer = 29,
    UnorderedAccessView = 30,
    ThreadGroupSharedMemory = 31,
    InputThreadId = 32,
    InputThreadGroupId = 33,
    InputThreadIdInGroup = 34,
    InputCoverageMask = 35,
    InputThreadIdInGroupFlattened = 36,
    InputGsInstanceId = 37,
    OutputDepthGreaterEqual = 38,
    OutputDepthLessEqual = 39,
    CycleCounter = 40
}

internal enum DxbcOperandSelectionMode : uint
{
    Mask = 0,
    Swizzle = 1,
    Select1 = 2
}

internal sealed record DxbcOperandIndex(
    uint Immediate,
    DxbcOperand? Relative,
    bool IsRelative);

internal sealed record DxbcOperand(
    DxbcOperandType Type,
    int ComponentCount,
    DxbcOperandSelectionMode SelectionMode,
    byte WriteMask,
    byte SwizzleX,
    byte SwizzleY,
    byte SwizzleZ,
    byte SwizzleW,
    DxbcOperandIndex[] Indices,
    uint[] ImmediateValues,
    bool Negate,
    bool Absolute);

internal sealed record DxbcInstruction(
    uint Opcode,
    uint OpcodeToken,
    bool Saturate,
    bool TestNonZero,
    uint PreciseMask,
    uint Controls,
    int TexOffsetU,
    int TexOffsetV,
    int TexOffsetW,
    bool HasTexOffset,
    DxbcResourceDimension ExtendedResourceDim,
    uint ExtendedReturnTypes,
    DxbcOperand[] Operands,
    uint[] RawCustomData);

internal sealed record DxbcProgram(
    DxbcShaderStage Stage,
    int MajorVersion,
    int MinorVersion,
    IReadOnlyList<DxbcSignatureElement> Inputs,
    IReadOnlyList<DxbcSignatureElement> Outputs,
    IReadOnlyList<DxbcSignatureElement> PatchConstants,
    int TempRegisterCount,
    IReadOnlyList<DxbcIndexableTempDecl> IndexableTemps,
    IReadOnlyList<DxbcConstantBufferDecl> ConstantBuffers,
    IReadOnlyList<DxbcResourceDecl> Resources,
    IReadOnlyList<DxbcSamplerDecl> Samplers,
    IReadOnlyList<DxbcUavDecl> UnorderedAccessViews,
    IReadOnlyList<DxbcTgsmDecl> ThreadGroupSharedMemories,
    IReadOnlyList<DxbcInputDecl> InputDeclarations,
    IReadOnlyList<DxbcOutputDecl> OutputDeclarations,
    uint[] ImmediateConstantBuffer,
    uint ThreadsX,
    uint ThreadsY,
    uint ThreadsZ,
    uint InputControlPoints,
    uint OutputControlPoints,
    DxbcTessellatorDomain TessellatorDomain,
    DxbcTessellatorPartitioning TessellatorPartitioning,
    DxbcTessellatorOutputPrimitive TessellatorOutputPrimitive,
    DxbcPrimitiveTopologyType GeometryInputPrimitive,
    DxbcOutputTopology GeometryOutputTopology,
    uint GeometryMaxOutputVertices,
    IReadOnlyList<DxbcInstruction> Instructions)
{
    public bool UsesDiscard { get; } = Stage == DxbcShaderStage.Pixel &&
        Instructions.Any(i => i.Opcode == DxbcOpcode.Discard);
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

internal sealed class DxbcComputeTextureData
{
    public DxbcComputeTextureData(
        int width,
        int height,
        int arraySize,
        DxbcImageFormat format,
        byte[] pixels,
        int mipCount = 1)
    {
        Width = width;
        Height = height;
        ArraySize = arraySize;
        Format = format;
        Pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        MipCount = mipCount;
    }

    public int Width { get; }
    public int Height { get; }
    public int ArraySize { get; }
    public int MipCount { get; }
    public DxbcImageFormat Format { get; }
    public byte[] Pixels { get; }
}

internal sealed class DxbcComputeBufferData
{
    public DxbcComputeBufferData(int count, int stride, byte[] data)
    {
        Count = count;
        Stride = stride;
        Data = data ?? throw new ArgumentNullException(nameof(data));
    }

    public int Count { get; }
    public int Stride { get; }
    public byte[] Data { get; }
}

internal readonly record struct DxbcComputeSamplerState(int FilterMode, int WrapMode);

internal sealed class DxbcComputeResourceBindings
{
    public IReadOnlyDictionary<int, byte[]> ConstantBuffers { get; init; } = new Dictionary<int, byte[]>();
    public IReadOnlyDictionary<int, DxbcComputeTextureData> InputTextures { get; init; } = new Dictionary<int, DxbcComputeTextureData>();
    public IReadOnlyDictionary<int, DxbcComputeSamplerState> Samplers { get; init; } = new Dictionary<int, DxbcComputeSamplerState>();
    public IReadOnlyDictionary<int, DxbcComputeBufferData> InputBuffers { get; init; } = new Dictionary<int, DxbcComputeBufferData>();
    public IReadOnlyDictionary<int, DxbcComputeTextureData> OutputTextures { get; init; } = new Dictionary<int, DxbcComputeTextureData>();
    public IReadOnlyDictionary<int, DxbcComputeBufferData> OutputBuffers { get; init; } = new Dictionary<int, DxbcComputeBufferData>();
}
