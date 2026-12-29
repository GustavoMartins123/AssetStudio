using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

internal sealed record DxbcSpirVSrvResource(
    int Slot,
    DxbcResourceDimension Dimension,
    DxbcReturnType ReturnType,
    uint Stride,
    bool IsBufferSsbo,
    uint VarId,
    uint ImageTypeId,
    uint SampledImageTypeId);

internal sealed record DxbcSpirVUavResource(
    int Slot,
    DxbcResourceDimension Dimension,
    DxbcReturnType ReturnType,
    uint Stride,
    bool IsBufferSsbo,
    uint VarId,
    uint ImageTypeId);

internal sealed record DxbcSpirVInputRegInfo(
    uint Register,
    uint VarId,
    DxbcComponentType CompType);

internal sealed record DxbcSpirVOutputRegInfo(
    uint Register,
    uint GlobalVarId,
    uint ShadowVarId,
    DxbcComponentType CompType);

internal readonly record struct DxbcSpirVIndexableTempInfo(
    uint VarId,
    uint ElemPtrType,
    uint RegCount);

internal readonly record struct DxbcSpirVConstantBufferInfo(
    uint VarId,
    int Vec4Count);

internal readonly record struct DxbcSpirVTgsmInfo(
    uint VarId,
    uint StrideBytes,
    uint WordCount,
    bool IsStructured);

/// <summary>
/// Per-translation mutable state shared across all DXBC-to-SPIR-V pipeline stages.
/// Wraps <see cref="SpirVModuleBuilder"/> and owns resource registries, core type/constant caches,
/// and stage I/O variable bindings.
/// </summary>
internal sealed class DxbcSpirVTranslationContext
{
    internal DxbcProgram Program { get; }
    internal VulkanShaderTargetProfile Profile { get; }
    internal DxbcSpirVFallbackMdiStrategy? FallbackMdi { get; }
    internal SpirVModuleBuilder Builder { get; }

    internal List<uint> InterfaceVars { get; } = new();
    internal uint GlslExtId;
    internal bool HasSubroutines;
    internal bool InSubroutine;
    internal bool BlockTerminated;
    internal Dictionary<uint, uint> LabelFnIds { get; } = new();

    // Core cached SPIR-V types and constants
    internal uint TVoid, TBool, TInt, TUint, TFloat;
    internal uint TBvec4, TIvec2, TIvec3, TIvec4, TUvec2, TUvec3, TUvec4;
    internal uint TVec2, TVec3, TVec4;
    internal uint TPtrFuncVec4;
    internal uint TPtrPrivVec4, TPtrUnifVec4, TPtrWgUint;
    internal uint TSampler, TPtrUnifSampler;

    internal uint CFloat0, CFloat1, CVec4Zero, CVec4One;
    internal uint CUint0, CUintAllOnes, CUvec4Zero, CUvec4AllOnes;
    internal uint CInt0;

    // Register and resource maps
    internal uint[] TempVars = [];
    internal Dictionary<int, DxbcSpirVIndexableTempInfo> IndexableTemps { get; } = new();
    internal Dictionary<int, DxbcSpirVConstantBufferInfo> CbVars { get; } = new();
    internal Dictionary<int, DxbcSpirVSrvResource> SrvResources { get; } = new();
    internal Dictionary<int, uint> SamplerVars { get; } = new();
    internal Dictionary<int, DxbcSpirVUavResource> UavResources { get; } = new();
    internal Dictionary<int, uint> UavCounterVars { get; } = new();
    internal HashSet<int> CounterUavSlots { get; } = new();
    internal HashSet<int> AtomicUavSlots { get; } = new();
    internal HashSet<int> ExplicitFormatImageUavSlots { get; } = new();
    internal Dictionary<int, DxbcSpirVTgsmInfo> TgsmVars { get; } = new();
    internal uint IcbVar;
    internal uint SamplePosTableVar;

    internal HashSet<int> ComparisonSamplers { get; } = new();
    internal HashSet<int> ComparisonTextures { get; } = new();

    // Stage I/O maps (function-local shadows avoid OpLoad on Output storage class)
    internal Dictionary<uint, DxbcSpirVInputRegInfo> InputRegs { get; } = new();
    internal Dictionary<uint, DxbcSpirVOutputRegInfo> OutputRegs { get; } = new();
    internal uint VsPerVertexVar;
    internal uint VsPositionShadowVar;
    internal uint VsPositionReg = uint.MaxValue;
    internal uint OutLayerVar;
    internal uint OutLayerShadowVar;
    internal uint OutLayerReg = uint.MaxValue;
    internal uint OutViewportVar;
    internal uint OutViewportShadowVar;
    internal uint OutViewportReg = uint.MaxValue;
    internal uint PsFragCoordVar;
    internal uint PsFragCoordReg = uint.MaxValue;
    internal uint PsFrontFacingVar;
    internal uint PsFrontFacingReg = uint.MaxValue;
    internal uint PsFrontFacingComp;
    internal uint PsDepthVar;
    internal uint PsCoverageInVar;
    internal uint PsCoverageOutVar;
    internal uint PsCoverageOutShadowVar;
    internal uint VsVertexIndexVar;
    internal uint VsVertexIndexReg = uint.MaxValue;
    internal uint VsVertexIndexComp;
    internal uint VsInstanceIndexVar;
    internal uint VsInstanceIndexReg = uint.MaxValue;
    internal uint VsInstanceIndexComp;
    internal uint CsGlobalIdVar;
    internal uint CsWorkgroupIdVar;
    internal uint CsLocalIdVar;
    internal uint CsLocalIndexVar;
    internal uint PsSampleIdVar;
    internal uint PsSampleIdReg = uint.MaxValue;
    internal uint PsSampleIdComp;
    internal uint PsPrimIdVar;
    internal uint PsPrimIdReg = uint.MaxValue;
    internal uint PsPrimIdComp;
    internal uint OutClipDistVar;
    internal uint OutClipDistCount;
    internal uint OutCullDistVar;
    internal uint OutCullDistCount;
    internal Dictionary<uint, (uint ShadowVarId, uint BaseIndex, byte Mask)> ClipDistOutRegs { get; } = new();
    internal Dictionary<uint, (uint ShadowVarId, uint BaseIndex, byte Mask)> CullDistOutRegs { get; } = new();

    // Geometry / Hull / Domain stage I/O
    internal uint InPerVertexArrayVar;
    internal uint InPositionReg = uint.MaxValue;
    internal Dictionary<uint, DxbcSpirVInputRegInfo> IndexedInputRegs { get; } = new();
    internal Dictionary<uint, DxbcSpirVInputRegInfo> PatchInputRegs { get; } = new();
    internal uint DsTessCoordVar;
    internal uint HsInvocationIdVar;
    internal uint StagePrimIdVar;
    internal uint TessLevelOuterInVar;
    internal uint TessLevelInnerInVar;
    internal uint TessLevelOuterOutVar;
    internal uint TessLevelInnerOutVar;
    internal Dictionary<(uint Register, uint Component), (bool IsOuter, uint Index)> PatchInputTessFactorMap { get; } = new();
    internal Dictionary<(uint Register, uint Component), (bool IsOuter, uint Index)> HsPatchOutputTessFactorMap { get; } = new();
    internal Dictionary<uint, uint> HsOutputArrayRegs { get; } = new();
    internal uint HsOutPerVertexArrayVar;
    internal uint HsOutPositionReg = uint.MaxValue;
    internal Dictionary<uint, DxbcSpirVOutputRegInfo> HsPatchOutputRegs { get; } = new();
    internal bool InHullPatchConstantPhase;

    internal DxbcSpirVTranslationContext(
        DxbcProgram program,
        VulkanShaderTargetProfile profile,
        DxbcSpirVFallbackMdiStrategy? fallbackMdi = null)
    {
        Program = program;
        Profile = profile;
        FallbackMdi = fallbackMdi;
        Builder = new SpirVModuleBuilder(SpirVConstants.Version10);
    }

    internal string StageName => Program.Stage.ToString();
    internal List<uint> Types => Builder.Types;
    internal List<uint> FuncVars => Builder.FunctionVars;
    internal List<uint> FuncBody => Builder.FunctionBody;
    internal List<uint> SubroutineWords => Builder.Subroutines;
    internal List<uint> ExecutionModes => Builder.ExecutionModes;

    internal uint TempStorageClass => HasSubroutines ? SpirVStorageClass.Private : SpirVStorageClass.Function;
    internal uint TempPtrVec4Type => HasSubroutines ? TPtrPrivVec4 : TPtrFuncVec4;
    internal List<uint> TempVarTarget => HasSubroutines ? Builder.Types : Builder.FunctionVars;
    internal uint SsboStorageClass => Builder.Version >= SpirVConstants.Version14
        ? SpirVStorageClass.StorageBuffer
        : SpirVStorageClass.Uniform;
    internal uint SsboBlockDecoration => Builder.Version >= SpirVConstants.Version14
        ? SpirVDecoration.Block
        : SpirVDecoration.BufferBlock;
    internal uint TPtrSsboUint => GetPointerType(SsboStorageClass, TUint);

    internal uint AllocId() => Builder.AllocId();
    internal void AddCapability(uint cap) => Builder.AddCapability(cap);
    internal void AddExtension(string name) => Builder.AddExtension(name);
    internal void RequireSpirVVersion(uint version) => Builder.RequireVersion(version);
    internal void EmitName(uint target, string name) => Builder.EmitName(target, name);
    internal void Decorate(uint target, uint decoration) => Builder.Decorate(target, decoration);
    internal void Decorate(uint target, uint decoration, uint literal0) => Builder.Decorate(target, decoration, literal0);
    internal void MemberDecorate(uint structType, uint member, uint decoration) => Builder.MemberDecorate(structType, member, decoration);
    internal void MemberDecorate(uint structType, uint member, uint decoration, uint literal0) => Builder.MemberDecorate(structType, member, decoration, literal0);
    internal uint GetPointerType(uint storageClass, uint pointee) => Builder.GetPointerType(storageClass, pointee);
    internal uint GetArrayType(uint elemType, uint length, uint arrayStride = 0u) => Builder.GetArrayType(elemType, length, arrayStride);
    internal uint GetImageType(uint sampledType, uint dim, uint depth, uint arrayed, uint ms, uint sampled, uint format) =>
        Builder.GetImageType(sampledType, dim, depth, arrayed, ms, sampled, format);
    internal uint GetSampledImageType(uint imageType) => Builder.GetSampledImageType(imageType);
    internal uint ConstU32(uint value) => Builder.ConstU32(value);
    internal uint ConstS32(int value) => Builder.ConstS32(value);
    internal uint ConstF32(float value) => Builder.ConstF32(value);
    internal uint ConstF32Bits(uint bits) => Builder.ConstF32Bits(bits);

    internal uint AllocShadowVec4()
    {
        uint id = AllocId();
        SpirVModuleBuilder.Emit(TempVarTarget, SpirVOp.Variable, TempPtrVec4Type, id, TempStorageClass, CVec4Zero);
        return id;
    }

    internal void InitCoreTypes()
    {
        TVoid = Builder.GetVoidType();
        TBool = Builder.GetBoolType();
        TInt = Builder.GetIntType();
        TUint = Builder.GetUintType();
        TFloat = Builder.GetFloatType();

        TBvec4 = Builder.GetVectorType(TBool, 4u);
        TIvec2 = Builder.GetVectorType(TInt, 2u);
        TIvec3 = Builder.GetVectorType(TInt, 3u);
        TIvec4 = Builder.GetVectorType(TInt, 4u);
        TUvec2 = Builder.GetVectorType(TUint, 2u);
        TUvec3 = Builder.GetVectorType(TUint, 3u);
        TUvec4 = Builder.GetVectorType(TUint, 4u);
        TVec2 = Builder.GetVectorType(TFloat, 2u);
        TVec3 = Builder.GetVectorType(TFloat, 3u);
        TVec4 = Builder.GetVectorType(TFloat, 4u);

        TPtrFuncVec4 = GetPointerType(SpirVStorageClass.Function, TVec4);
        TPtrPrivVec4 = GetPointerType(SpirVStorageClass.Private, TVec4);
        TPtrUnifVec4 = GetPointerType(SpirVStorageClass.Uniform, TVec4);
        TPtrWgUint = GetPointerType(SpirVStorageClass.Workgroup, TUint);

        TSampler = Builder.GetSamplerType();
        TPtrUnifSampler = GetPointerType(SpirVStorageClass.UniformConstant, TSampler);

        CFloat0 = ConstF32(0f);
        CFloat1 = ConstF32(1f);
        CVec4Zero = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TVec4, CVec4Zero, CFloat0, CFloat0, CFloat0, CFloat0);
        CVec4One = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TVec4, CVec4One, CFloat1, CFloat1, CFloat1, CFloat1);
        CUint0 = ConstU32(0u);
        CUintAllOnes = ConstU32(0xFFFFFFFFu);
        CUvec4Zero = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TUvec4, CUvec4Zero, CUint0, CUint0, CUint0, CUint0);
        CUvec4AllOnes = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TUvec4, CUvec4AllOnes, CUintAllOnes, CUintAllOnes, CUintAllOnes, CUintAllOnes);
        CInt0 = ConstS32(0);
    }
}
