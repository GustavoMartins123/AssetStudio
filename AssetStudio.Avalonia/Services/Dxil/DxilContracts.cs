using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio;
using AssetStudio.Avalonia.Services.Dxbc;

namespace AssetStudio.Avalonia.Services.Dxil;

internal enum DxilShaderKind : ushort
{
    Pixel = 0,
    Vertex = 1,
    Geometry = 2,
    Hull = 3,
    Domain = 4,
    Compute = 5,
    Library = 6,
    RayGeneration = 7,
    Intersection = 8,
    AnyHit = 9,
    ClosestHit = 10,
    Miss = 11,
    Callable = 12,
    Mesh = 13,
    Amplification = 14,
    Node = 15,
    Invalid = 16
}

internal enum DxilResourceClass : uint
{
    Srv = 0,
    Uav = 1,
    CBuffer = 2,
    Sampler = 3
}

internal enum DxilResourceKind : uint
{
    Invalid = 0,
    Texture1D = 1,
    Texture2D = 2,
    Texture2DMS = 3,
    Texture3D = 4,
    TextureCube = 5,
    Texture1DArray = 6,
    Texture2DArray = 7,
    Texture2DMSArray = 8,
    TextureCubeArray = 9,
    TypedBuffer = 10,
    RawBuffer = 11,
    StructuredBuffer = 12,
    CBuffer = 13,
    Sampler = 14,
    TBuffer = 15,
    RTAccelerationStructure = 16,
    FeedbackTexture2D = 17,
    FeedbackTexture2DArray = 18
}

internal enum DxilComponentType : uint
{
    Invalid = 0,
    I1 = 1,
    I16 = 2,
    U16 = 3,
    I32 = 4,
    U32 = 5,
    I64 = 6,
    U64 = 7,
    F16 = 8,
    F32 = 9,
    F64 = 10,
    SNormF16 = 11,
    UNormF16 = 12,
    SNormF32 = 13,
    UNormF32 = 14,
    SNormF64 = 15,
    UNormF64 = 16,
    PackedS8x32 = 17,
    PackedU8x32 = 18
}

internal enum DxilSemanticKind : uint
{
    Arbitrary = 0,
    VertexID = 1,
    InstanceID = 2,
    Position = 3,
    RenderTargetArrayIndex = 4,
    ViewportArrayIndex = 5,
    ClipDistance = 6,
    CullDistance = 7,
    OutputControlPointID = 8,
    DomainLocation = 9,
    PrimitiveID = 10,
    GSInstanceID = 11,
    SampleIndex = 12,
    IsFrontFace = 13,
    Coverage = 14,
    InnerCoverage = 15,
    Target = 16,
    Depth = 17,
    DepthLessEqual = 18,
    DepthGreaterEqual = 19,
    StencilRef = 20,
    DispatchThreadID = 21,
    GroupID = 22,
    GroupIndex = 23,
    GroupThreadID = 24,
    TessFactor = 25,
    InsideTessFactor = 26,
    ViewID = 27,
    Barycentrics = 28,
    ShadingRate = 29,
    CullPrimitive = 30
}

internal enum DxilInterpolationMode : uint
{
    Undefined = 0,
    Constant = 1,
    Linear = 2,
    LinearCentroid = 3,
    LinearNoperspective = 4,
    LinearNoperspectiveCentroid = 5,
    LinearSample = 6,
    LinearNoperspectiveSample = 7
}

internal enum DxilSamplerKind : uint
{
    Default = 0,
    Comparison = 1,
    Mono = 2,
    Invalid = 3
}

internal static class DxilShaderKindExtensions
{
    internal static DxbcShaderStage ToDxbcStage(this DxilShaderKind kind) => kind switch
    {
        DxilShaderKind.Pixel => DxbcShaderStage.Pixel,
        DxilShaderKind.Vertex => DxbcShaderStage.Vertex,
        DxilShaderKind.Geometry => DxbcShaderStage.Geometry,
        DxilShaderKind.Hull => DxbcShaderStage.Hull,
        DxilShaderKind.Domain => DxbcShaderStage.Domain,
        DxilShaderKind.Compute => DxbcShaderStage.Compute,
        _ => throw new NotSupportedException($"DXIL shader kind '{kind}' is not supported.")
    };

    internal static bool TryToDxbcStage(this DxilShaderKind kind, out DxbcShaderStage stage)
    {
        switch (kind)
        {
            case DxilShaderKind.Pixel: stage = DxbcShaderStage.Pixel; return true;
            case DxilShaderKind.Vertex: stage = DxbcShaderStage.Vertex; return true;
            case DxilShaderKind.Geometry: stage = DxbcShaderStage.Geometry; return true;
            case DxilShaderKind.Hull: stage = DxbcShaderStage.Hull; return true;
            case DxilShaderKind.Domain: stage = DxbcShaderStage.Domain; return true;
            case DxilShaderKind.Compute: stage = DxbcShaderStage.Compute; return true;
            default: stage = DxbcShaderStage.Compute; return false;
        }
    }
}

internal static class DxilShaderFeatureFlags
{
    internal const ulong SubgroupOps = 1UL << 19;
    internal const ulong Int64Ops = 1UL << 20;
    internal const ulong ViewId = 1UL << 21;
    internal const ulong Native16BitOps = 1UL << 23;
    internal const ulong ResourceDescriptorHeapIndexing = 1UL << 25;
    internal const ulong SamplerDescriptorHeapIndexing = 1UL << 26;
}

internal sealed record DxilStageSupportDiagnostic(
    DxilShaderKind ShaderKind,
    int ShaderModelMajor,
    int ShaderModelMinor,
    bool IsSupportedByRasterSpirVEmitter,
    string Code,
    string Message);

internal readonly record struct DxilDynamicHeapAccess(
    bool IsSamplerHeap,
    bool IsNonUniform,
    bool HasConstantIndex,
    int ConstantIndex);

internal readonly record struct DxilSpirVTranslationOptions(
    bool EnableDynamicDescriptorIndexing = false,
    bool EnableTypedBuffers = false);

internal sealed record DxilContainerMetadata(
    DxilProgramHeader Header,
    DxilPsvInfo? Psv,
    ulong FeatureFlags,
    byte[]? ShaderHash,
    int InputSignatureCount,
    int OutputSignatureCount,
    int PatchConstantCount,
    DxilStageSupportDiagnostic StageDiagnostic);

internal readonly record struct DxilProgramHeader(
    DxilShaderKind ShaderKind,
    int ShaderModelMajor,
    int ShaderModelMinor,
    uint ProgramSizeInUInts,
    int DxilMajor,
    int DxilMinor,
    uint BitcodeOffset,
    uint BitcodeSize)
{
    internal bool IsSupportedGraphicsOrComputeStage =>
        ShaderKind is DxilShaderKind.Pixel or DxilShaderKind.Vertex or DxilShaderKind.Geometry
            or DxilShaderKind.Hull or DxilShaderKind.Domain or DxilShaderKind.Compute;

    internal bool IsMeshPipelineStage =>
        ShaderKind is DxilShaderKind.Mesh or DxilShaderKind.Amplification;

    internal bool IsRayTracingStage =>
        ShaderKind is DxilShaderKind.RayGeneration or DxilShaderKind.Intersection or DxilShaderKind.AnyHit
            or DxilShaderKind.ClosestHit or DxilShaderKind.Miss or DxilShaderKind.Callable;

    internal bool IsLibraryOrWorkGraphStage =>
        ShaderKind is DxilShaderKind.Library or DxilShaderKind.Node;

    internal bool IsRasterSpirVSupportedStage =>
        ShaderKind is DxilShaderKind.Vertex or DxilShaderKind.Pixel or DxilShaderKind.Compute;

    internal DxilStageSupportDiagnostic GetRasterSpirVDiagnostic()
    {
        if (IsRasterSpirVSupportedStage)
        {
            return new DxilStageSupportDiagnostic(
                ShaderKind, ShaderModelMajor, ShaderModelMinor, true,
                "Supported",
                $"DXIL {ShaderKind} SM {ShaderModelMajor}.{ShaderModelMinor} is supported by the SPIR-V emitter.");
        }

        string code = ShaderKind switch
        {
            DxilShaderKind.Mesh or DxilShaderKind.Amplification => "DxilMeshStageUnsupportedByRasterEmitter",
            DxilShaderKind.Library or DxilShaderKind.Node => "DxilLibraryOrNodeStageUnsupportedByRasterEmitter",
            _ when IsRayTracingStage => "DxilRayTracingStageUnsupportedByRasterEmitter",
            _ => "DxilStageUnsupportedByRasterEmitter"
        };
        return new DxilStageSupportDiagnostic(
            ShaderKind, ShaderModelMajor, ShaderModelMinor, false,
            code,
            $"DXIL stage '{ShaderKind}' (SM {ShaderModelMajor}.{ShaderModelMinor}) is parsed for reflection only; the built-in SPIR-V emitter supports Vertex, Pixel, and Compute.");
    }

    internal DxbcShaderStage ToDxbcStage() => ShaderKind switch
    {
        DxilShaderKind.Pixel => DxbcShaderStage.Pixel,
        DxilShaderKind.Vertex => DxbcShaderStage.Vertex,
        DxilShaderKind.Geometry => DxbcShaderStage.Geometry,
        DxilShaderKind.Hull => DxbcShaderStage.Hull,
        DxilShaderKind.Domain => DxbcShaderStage.Domain,
        DxilShaderKind.Compute => DxbcShaderStage.Compute,
        _ => throw new NotSupportedException($"DXIL shader kind '{ShaderKind}' is not supported.")
    };

    internal ShaderPreviewProgramKind ToPreviewProgramKind() => ShaderKind switch
    {
        DxilShaderKind.Pixel => ShaderPreviewProgramKind.Pixel,
        DxilShaderKind.Vertex => ShaderPreviewProgramKind.Vertex,
        DxilShaderKind.Geometry => ShaderPreviewProgramKind.Geometry,
        DxilShaderKind.Hull => ShaderPreviewProgramKind.Hull,
        DxilShaderKind.Domain => ShaderPreviewProgramKind.Domain,
        DxilShaderKind.Compute => ShaderPreviewProgramKind.Compute,
        _ => throw new NotSupportedException($"DXIL shader kind '{ShaderKind}' is not supported.")
    };
}

internal sealed record DxilPsvResourceBinding(
    uint ResType,
    uint Space,
    uint LowerBound,
    uint UpperBound,
    uint ResKind = 0,
    uint ResFlags = 0);

internal sealed record DxilPsvInfo(
    uint RuntimeInfoSize,
    byte ShaderStage,
    uint SigInputElements,
    uint SigOutputElements,
    uint SigPatchConstOrPrimElements,
    bool UsesViewId,
    uint NumThreadsX,
    uint NumThreadsY,
    uint NumThreadsZ,
    bool OutputPositionPresent,
    bool DepthOutput,
    uint MinimumExpectedWaveLaneCount,
    uint MaximumExpectedWaveLaneCount,
    string? EntryFunctionName,
    IReadOnlyList<DxilPsvResourceBinding> Resources);

internal sealed record DxilCBufferField(
    string Name,
    int ByteOffset,
    int ByteSize,
    int Rows,
    int Columns,
    bool IsMatrix,
    int ArraySize,
    int ParameterType);

internal sealed record DxilRdefConstantBuffer(
    string Name,
    int SizeBytes,
    IReadOnlyList<DxilCBufferField> Fields);

internal sealed record DxilRdefResourceBinding(
    string Name,
    uint ShaderInputType,
    uint ReturnType,
    uint Dimension,
    uint SampleCount,
    uint BindPoint,
    uint BindCount,
    uint Flags,
    uint Space = 0,
    uint RangeId = 0);

internal sealed record DxilRdefInfo(
    int MajorVersion,
    int MinorVersion,
    string Creator,
    IReadOnlyList<DxilRdefConstantBuffer> ConstantBuffers,
    IReadOnlyList<DxilRdefResourceBinding> ResourceBindings);

internal sealed record DxilStatInfo(
    uint InstructionCount,
    uint TempRegisterCount,
    uint DefCount,
    uint DclCount,
    uint FloatInstructionCount,
    uint IntInstructionCount,
    uint UintInstructionCount,
    uint StaticFlowControlCount,
    uint DynamicFlowControlCount,
    uint TextureNormalInstructions,
    uint TextureLoadInstructions,
    uint TextureCompInstructions,
    uint TextureBiasInstructions,
    uint TextureGradientInstructions);

internal sealed record DxilContainer(
    DxilProgramHeader Header,
    byte[] BitcodeBytes,
    IReadOnlyList<DxbcSignatureElement> InputSignatures,
    IReadOnlyList<DxbcSignatureElement> OutputSignatures,
    IReadOnlyList<DxbcSignatureElement> PatchConstantSignatures,
    DxilPsvInfo? Psv,
    DxilRdefInfo? Rdef,
    DxilStatInfo? Stat,
    ulong FeatureFlags,
    byte[]? ShaderHash);

internal sealed record DxilSignatureElement(
    int Id,
    string SemanticName,
    DxilComponentType ComponentType,
    DxilSemanticKind SemanticKind,
    int[] SemanticIndices,
    DxilInterpolationMode InterpMode,
    int Rows,
    int Cols,
    int StartRow,
    int StartCol,
    int OutputStream = 0);

internal sealed record DxilResourceDecl(
    DxilResourceClass ResourceClass,
    uint RangeId,
    string Name,
    uint Space,
    uint LowerBound,
    uint RangeSize,
    DxilResourceKind Kind,
    uint SampleCount,
    DxilComponentType ElementType,
    bool GloballyCoherent,
    bool HasCounter,
    bool IsRov,
    uint StrideBytes,
    uint SizeBytes,
    DxilSamplerKind SamplerKind,
    IReadOnlyList<DxilCBufferField> Fields);

internal sealed record DxilReflectionInfo(
    DxilShaderKind ShaderKind,
    DxbcShaderStage Stage,
    int ShaderModelMajor,
    int ShaderModelMinor,
    int DxilMajor,
    int DxilMinor,
    string EntryPoint,
    uint ThreadsX,
    uint ThreadsY,
    uint ThreadsZ,
    ulong ShaderFlags,
    IReadOnlyList<DxilSignatureElement> Inputs,
    IReadOnlyList<DxilSignatureElement> Outputs,
    IReadOnlyList<DxilSignatureElement> PatchConstants,
    IReadOnlyList<DxilResourceDecl> ConstantBuffers,
    IReadOnlyList<DxilResourceDecl> ShaderResourceViews,
    IReadOnlyList<DxilResourceDecl> UnorderedAccessViews,
    IReadOnlyList<DxilResourceDecl> Samplers)
{
    internal bool UsesDynamicDescriptorHeaps { get; init; }
    internal bool UsesSubgroupOps { get; init; }
    internal bool UsesMinPrecision16 { get; init; }
    internal uint MaxOutputVertices { get; init; }
    internal uint MaxOutputPrimitives { get; init; }
    internal DxilStageSupportDiagnostic? StageDiagnostic { get; init; }
    internal IReadOnlyList<DxilDynamicHeapAccess> DynamicHeapAccesses { get; init; } = Array.Empty<DxilDynamicHeapAccess>();
    private static int SafeToInt32(uint value, string fieldName)
    {
        if (value > int.MaxValue)
        {
            throw new InvalidDataException($"DXIL reflection {fieldName} value {value} exceeds signed 32-bit range.");
        }
        return (int)value;
    }

    internal ShaderPreviewBuffer[] ToPreviewBuffers()
    {
        var result = new ShaderPreviewBuffer[ConstantBuffers.Count];
        for (int i = 0; i < ConstantBuffers.Count; i++)
        {
            var cb = ConstantBuffers[i];
            ulong rounded = cb.SizeBytes > 0 ? (((ulong)cb.SizeBytes + 15UL) & ~15UL) : 16UL;
            if (rounded > int.MaxValue)
            {
                throw new InvalidDataException($"DXIL constant buffer '{cb.Name}' size {cb.SizeBytes} exceeds signed 32-bit range.");
            }
            int size = (int)rounded;
            var parameters = new ShaderPreviewParameter[cb.Fields.Count];
            for (int f = 0; f < cb.Fields.Count; f++)
            {
                var field = cb.Fields[f];
                parameters[f] = new ShaderPreviewParameter(
                    field.Name,
                    field.ByteOffset,
                    field.Rows,
                    field.Columns,
                    field.IsMatrix,
                    field.ArraySize,
                    field.ParameterType);
            }
            string name = string.IsNullOrEmpty(cb.Name) ? $"cb{cb.LowerBound}" : cb.Name;
            result[i] = new ShaderPreviewBuffer(name, SafeToInt32(cb.LowerBound, "CBuffer.LowerBound"), size, parameters)
            {
                DescriptorSet = SafeToInt32(cb.Space, "CBuffer.Space")
            };
        }
        return result;
    }

    internal ShaderPreviewTextureBinding[] ToPreviewTextures()
    {
        var list = new List<ShaderPreviewTextureBinding>();
        foreach (var srv in ShaderResourceViews)
        {
            if (!TryMapTextureDimension(srv.Kind, out var dim, out bool isMs))
            {
                continue;
            }
            int samplerSlot = FindMatchingSamplerSlot(srv.Name, srv.LowerBound);
            string name = string.IsNullOrEmpty(srv.Name) ? $"t{srv.LowerBound}" : srv.Name;
            list.Add(new ShaderPreviewTextureBinding(name, SafeToInt32(srv.LowerBound, "SRV.LowerBound"), samplerSlot, dim)
            {
                IsMultiSampled = isMs,
                DescriptorSet = SafeToInt32(srv.Space, "SRV.Space")
            });
        }
        return list.ToArray();
    }

    internal ShaderPreviewStructuredBufferBinding[] ToPreviewStructuredBuffers()
    {
        var list = new List<ShaderPreviewStructuredBufferBinding>();
        foreach (var srv in ShaderResourceViews)
        {
            if (srv.Kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer or DxilResourceKind.TypedBuffer)
            {
                string name = string.IsNullOrEmpty(srv.Name) ? $"t{srv.LowerBound}" : srv.Name;
                list.Add(new ShaderPreviewStructuredBufferBinding(name, SafeToInt32(srv.LowerBound, "SRV.LowerBound"))
                {
                    DescriptorSet = SafeToInt32(srv.Space, "SRV.Space")
                });
            }
        }
        return list.ToArray();
    }

    internal ShaderPreviewUavBinding[] ToPreviewUavs()
    {
        var list = new List<ShaderPreviewUavBinding>(UnorderedAccessViews.Count);
        foreach (var uav in UnorderedAccessViews)
        {
            string name = string.IsNullOrEmpty(uav.Name) ? $"u{uav.LowerBound}" : uav.Name;
            int slot = SafeToInt32(uav.LowerBound, "UAV.LowerBound");
            list.Add(new ShaderPreviewUavBinding(name, slot, slot)
            {
                DescriptorSet = SafeToInt32(uav.Space, "UAV.Space")
            });
        }
        return list.ToArray();
    }

    internal ShaderPreviewSamplerBinding[] ToPreviewSamplers()
    {
        var list = new List<ShaderPreviewSamplerBinding>(Samplers.Count);
        foreach (var s in Samplers)
        {
            list.Add(new ShaderPreviewSamplerBinding(SafeToInt32(s.LowerBound, "Sampler.LowerBound"), Filter: 1, Wrap: 1)
            {
                WrapU = 1,
                WrapV = 1,
                WrapW = 1,
                CompareMode = s.SamplerKind == DxilSamplerKind.Comparison ? 4 : 0
            });
        }
        return list.ToArray();
    }

    internal ShaderPreviewStage ToShaderPreviewStage(byte[] bytecode, string? entryPointOverride = null) =>
        new(bytecode, ToPreviewBuffers(), ToPreviewTextures())
        {
            StructuredBuffers = ToPreviewStructuredBuffers(),
            Uavs = ToPreviewUavs(),
            InlineSamplers = ToPreviewSamplers(),
            EntryPoint = string.IsNullOrWhiteSpace(entryPointOverride) ? "main" : entryPointOverride
        };

    private int FindMatchingSamplerSlot(string texName, uint texSlot)
    {
        if (!string.IsNullOrEmpty(texName))
        {
            string expectedSamplerName = "sampler" + texName;
            foreach (var s in Samplers)
            {
                if (s.Name.Equals(expectedSamplerName, StringComparison.OrdinalIgnoreCase))
                {
                    return SafeToInt32(s.LowerBound, "Sampler.LowerBound");
                }
            }
        }
        foreach (var s in Samplers)
        {
            if (s.LowerBound == texSlot)
            {
                return SafeToInt32(s.LowerBound, "Sampler.LowerBound");
            }
        }
        return Samplers.Count > 0 ? SafeToInt32(Samplers[0].LowerBound, "Sampler.LowerBound") : -1;
    }

    internal static bool TryMapTextureDimension(DxilResourceKind kind, out ShaderPreviewTextureDimension dim, out bool isMultiSampled)
    {
        isMultiSampled = false;
        switch (kind)
        {
            case DxilResourceKind.Texture2D:
                dim = ShaderPreviewTextureDimension.Texture2D;
                return true;
            case DxilResourceKind.Texture2DMS:
                dim = ShaderPreviewTextureDimension.Texture2D;
                isMultiSampled = true;
                return true;
            case DxilResourceKind.Texture3D:
                dim = ShaderPreviewTextureDimension.Texture3D;
                return true;
            case DxilResourceKind.TextureCube:
                dim = ShaderPreviewTextureDimension.Cube;
                return true;
            case DxilResourceKind.Texture2DArray:
                dim = ShaderPreviewTextureDimension.Texture2DArray;
                return true;
            case DxilResourceKind.Texture2DMSArray:
                dim = ShaderPreviewTextureDimension.Texture2DArray;
                isMultiSampled = true;
                return true;
            case DxilResourceKind.TextureCubeArray:
                dim = ShaderPreviewTextureDimension.TextureCubeArray;
                return true;
            default:
                dim = ShaderPreviewTextureDimension.Texture2D;
                return false;
        }
    }
}
