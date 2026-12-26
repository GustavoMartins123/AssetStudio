using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Dxil;

internal enum SpvScalarKind
{
    Float,
    Uint,
    Bool
}

internal sealed record SpvVal(
    uint Id,
    SpvScalarKind ScalarKind,
    int BitWidth = 32,
    bool IsAggregate = false,
    SpvVal[]? Fields = null,
    bool IsPointer = false,
    uint PointeeSpvType = 0,
    uint StorageClass = 0);

internal sealed record SpvPromotedSlot(
    uint VarId,
    uint SpvType,
    SpvScalarKind ScalarKind,
    int BitWidth,
    SpvPromotedSlot[]? AggregateSlots = null);

internal sealed record CbResource(DxilResourceDecl Decl, uint VarId, int Vec4Count);

internal sealed record SrvResource(
    DxilResourceDecl Decl,
    bool IsBufferSsbo,
    uint VarId,
    uint ImageTypeId,
    uint SampledImageTypeId,
    uint SampledCompType,
    bool IsTypedBuffer = false);

internal sealed record UavResource(
    DxilResourceDecl Decl,
    bool IsBufferSsbo,
    uint VarId,
    uint ImageTypeId,
    uint SampledCompType,
    bool IsTypedBuffer = false);

internal sealed record SamplerResource(DxilResourceDecl Decl, uint VarId);

internal sealed record ResolvedHandle(
    DxilResourceClass ResourceClass,
    uint Space,
    uint Slot,
    uint RangeId,
    DxilResourceKind KindHint,
    DxilComponentType CompHint,
    bool IsDynamicHeap = false,
    bool IsDynamicBinding = false,
    bool IsSamplerHeap = false,
    bool IsNonUniform = false,
    int IndexValueId = -1,
    uint BaseLowerBound = 0,
    uint StrideBytesHint = 0,
    uint SizeBytesHint = 0);

internal sealed record InputSigInfo(
    DxilSignatureElement Elem,
    uint[] RowVarIds,
    uint CompSpvType,
    bool IsBuiltIn,
    uint BuiltInKind);

internal sealed record OutputSigInfo(
    DxilSignatureElement Elem,
    uint[] RowGlobalVarIds,
    uint[] RowShadowVarIds,
    uint CompSpvType,
    bool IsBuiltIn,
    uint BuiltInKind);

/// <summary>
/// Shared per-translation state for DXIL-to-SPIR-V lowering, wrapping <see cref="SpirVModuleBuilder"/>,
/// core SPIR-V type/constant IDs, resource tables, stage I/O metadata, SSA/promoted value maps,
/// and common LLVM constant/scalar evaluation helpers.
/// </summary>
internal sealed class DxilTranslationContext
{
    internal DxilTranslationContext(
        DxilProgram program,
        VulkanShaderTargetProfile profile,
        DxilSpirVTranslationOptions options)
    {
        Program = program;
        Module = program.Module;
        Entry = program.EntryFunction;
        Reflection = program.Reflection;
        Profile = profile;
        Options = options;
        StageName = program.Reflection.Stage.ToString();
        Builder = new SpirVModuleBuilder(SpirVConstants.Version10);
    }

    internal DxilProgram Program { get; }
    internal LlvmModule Module { get; }
    internal LlvmFunction Entry { get; }
    internal DxilReflectionInfo Reflection { get; }
    internal VulkanShaderTargetProfile Profile { get; }
    internal DxilSpirVTranslationOptions Options { get; }
    internal string StageName { get; }
    internal SpirVModuleBuilder Builder { get; }

    internal List<uint> Types => Builder.Types;
    internal List<uint> FuncVars => Builder.FunctionVars;
    internal List<uint> FuncBody => Builder.FunctionBody;
    internal List<uint> InterfaceVars { get; } = [];

    internal uint GlslExtId { get; private set; }

    // Core scalar, vector, sampler, and pointer type IDs
    internal uint TVoid { get; private set; }
    internal uint TBool { get; private set; }
    internal uint TInt { get; private set; }
    internal uint TUint { get; private set; }
    internal uint TFloat { get; private set; }
    internal uint TIvec2 { get; private set; }
    internal uint TIvec3 { get; private set; }
    internal uint TIvec4 { get; private set; }
    internal uint TUvec2 { get; private set; }
    internal uint TUvec3 { get; private set; }
    internal uint TUvec4 { get; private set; }
    internal uint TVec2 { get; private set; }
    internal uint TVec3 { get; private set; }
    internal uint TVec4 { get; private set; }
    internal uint TSampler { get; private set; }
    internal uint TPtrUnifSampler { get; private set; }
    internal uint TPtrFuncFloat { get; private set; }
    internal uint TPtrFuncUint { get; private set; }
    internal uint TPtrFuncInt { get; private set; }
    internal uint TPtrFuncBool { get; private set; }
    internal uint TPtrFuncVec4 { get; private set; }
    internal uint TPtrFuncIvec4 { get; private set; }
    internal uint TPtrFuncUvec4 { get; private set; }
    internal uint TPtrUnifVec4 { get; private set; }

    internal bool UseStorageBufferClass => Builder.Version >= SpirVConstants.Version14;
    internal uint SsboStorageClass => UseStorageBufferClass ? SpirVStorageClass.StorageBuffer : SpirVStorageClass.Uniform;
    internal uint SsboBlockDecoration => UseStorageBufferClass ? SpirVDecoration.Block : SpirVDecoration.BufferBlock;
    internal uint GetSsboUintPointerType() => GetPointerType(SsboStorageClass, TUint);

    // Core cached constants
    internal uint CBoolFalse { get; private set; }
    internal uint CBoolTrue { get; private set; }
    internal uint CFloat0 { get; private set; }
    internal uint CFloat1 { get; private set; }
    internal uint CUint0 { get; private set; }
    internal uint CUint1 { get; private set; }
    internal uint CInt0 { get; private set; }
    internal uint CVec4Zero { get; private set; }
    internal uint CVec4PosInit { get; private set; }
    internal uint CIvec4Zero { get; private set; }
    internal uint CUvec4Zero { get; private set; }

    internal Dictionary<int, uint> LlvmTypeToSpv { get; } = new();

    // Static resource lookup tables
    internal Dictionary<uint, CbResource> CbByRangeId { get; } = new();
    internal Dictionary<(uint Space, uint Slot), CbResource> CbBySlot { get; } = new();
    internal Dictionary<uint, SrvResource> SrvByRangeId { get; } = new();
    internal Dictionary<(uint Space, uint Slot), SrvResource> SrvBySlot { get; } = new();
    internal Dictionary<uint, UavResource> UavByRangeId { get; } = new();
    internal Dictionary<(uint Space, uint Slot), UavResource> UavBySlot { get; } = new();
    internal Dictionary<uint, SamplerResource> SamplerByRangeId { get; } = new();
    internal Dictionary<(uint Space, uint Slot), SamplerResource> SamplerBySlot { get; } = new();

    // Dynamic descriptor indexing & SM 6.6 heap runtime arrays
    internal Dictionary<(uint Set, uint Binding, uint ImageTypeId, bool IsStorage), uint> DynamicImageArrays { get; } = new();
    internal Dictionary<(uint Set, uint Binding), uint> DynamicSamplerArrays { get; } = new();
    internal Dictionary<(uint Set, uint Binding, bool NonWritable), (uint VarId, uint StructTypeId)> DynamicSsboArrays { get; } = new();
    internal Dictionary<(uint Set, uint Binding), (uint VarId, uint StructTypeId)> DynamicUboArrays { get; } = new();

    // Pre-scanned DXIL handles (LLVM ValueId -> ResolvedHandle)
    internal Dictionary<int, ResolvedHandle> Handles { get; } = new();
    internal HashSet<(uint Space, uint Slot)> ComparisonSrvSlots { get; } = new();
    internal HashSet<(uint Space, uint RangeId)> ComparisonSrvRanges { get; } = new();
    internal uint DynamicHeapSetBase { get; set; } = 1u;

    // Workgroup globals & function-scope allocas
    internal Dictionary<int, (uint VarId, uint PointeeSpvType, int PointeeLlvmTypeId, uint StorageClass)> MemVars { get; } = new();

    // Stage I/O signatures & BuiltIns
    internal Dictionary<int, InputSigInfo> InputSigs { get; } = new();
    internal Dictionary<int, OutputSigInfo> OutputSigs { get; } = new();
    internal uint VsPerVertexVar { get; set; }
    internal uint VsPosShadowVar { get; set; }
    internal uint VsVertexIndexVar { get; set; }
    internal uint VsInstanceIndexVar { get; set; }
    internal uint OutLayerVar { get; set; }
    internal uint OutLayerShadowVar { get; set; }
    internal uint OutViewportVar { get; set; }
    internal uint OutViewportShadowVar { get; set; }
    internal uint PsFragCoordVar { get; set; }
    internal uint PsFrontFacingVar { get; set; }
    internal uint PsSampleIdVar { get; set; }
    internal uint PsPrimIdVar { get; set; }
    internal uint PsDepthVar { get; set; }
    internal uint PsDepthShadowVar { get; set; }
    internal uint PsDepthMode { get; set; }
    internal uint PsCoverageInVar { get; set; }
    internal uint PsCoverageOutVar { get; set; }
    internal uint PsCoverageOutShadowVar { get; set; }
    internal uint OutClipDistVar { get; set; }
    internal uint OutCullDistVar { get; set; }
    internal Dictionary<int, (uint BaseIndex, uint Count)> ClipDistOutputMap { get; } = new();
    internal Dictionary<int, (uint BaseIndex, uint Count)> CullDistOutputMap { get; } = new();
    internal uint CsGlobalIdVar { get; set; }
    internal uint CsWorkgroupIdVar { get; set; }
    internal uint CsLocalIdVar { get; set; }
    internal uint CsLocalIndexVar { get; set; }
    internal uint SubgroupSizeVar { get; set; }
    internal uint SubgroupLocalIdVar { get; set; }

    // SSA, PHI promotion, and CFG lowering state
    internal Dictionary<int, SpvVal> SsaValues { get; } = new();
    internal Dictionary<int, SpvPromotedSlot> PromotedVars { get; } = new();
    internal Dictionary<int, List<LlvmInstruction>> PhisByBlock { get; } = new();
    internal Dictionary<int, uint> GepPointers { get; } = new();
    internal bool MultiBlockMode { get; set; }
    internal uint NextBlockVar { get; set; }
    internal uint SwitchMergeLabel { get; set; }

    internal void InitModuleHeaderAndCoreTypes()
    {
        Builder.AddCapability(SpirVCapability.Shader);
        GlslExtId = Builder.EmitExtInstImport(SpirVConstants.GlslStd450Name);
        Builder.EmitMemoryModel(SpirVAddressingModel.Logical, SpirVMemoryModel.Glsl450);

        TVoid = Builder.GetVoidType();
        TBool = Builder.GetBoolType();
        TInt = Builder.GetIntType();
        TUint = Builder.GetUintType();
        TFloat = Builder.GetFloatType();

        TIvec2 = Builder.GetVectorType(TInt, 2u);
        TIvec3 = Builder.GetVectorType(TInt, 3u);
        TIvec4 = Builder.GetVectorType(TInt, 4u);
        TUvec2 = Builder.GetVectorType(TUint, 2u);
        TUvec3 = Builder.GetVectorType(TUint, 3u);
        TUvec4 = Builder.GetVectorType(TUint, 4u);
        TVec2 = Builder.GetVectorType(TFloat, 2u);
        TVec3 = Builder.GetVectorType(TFloat, 3u);
        TVec4 = Builder.GetVectorType(TFloat, 4u);

        TSampler = Builder.GetSamplerType();
        TPtrUnifSampler = GetPointerType(SpirVStorageClass.UniformConstant, TSampler);
        TPtrFuncFloat = GetPointerType(SpirVStorageClass.Function, TFloat);
        TPtrFuncUint = GetPointerType(SpirVStorageClass.Function, TUint);
        TPtrFuncInt = GetPointerType(SpirVStorageClass.Function, TInt);
        TPtrFuncBool = GetPointerType(SpirVStorageClass.Function, TBool);
        TPtrFuncVec4 = GetPointerType(SpirVStorageClass.Function, TVec4);
        TPtrFuncIvec4 = GetPointerType(SpirVStorageClass.Function, TIvec4);
        TPtrFuncUvec4 = GetPointerType(SpirVStorageClass.Function, TUvec4);
        TPtrUnifVec4 = GetPointerType(SpirVStorageClass.Uniform, TVec4);

        CBoolFalse = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantFalse, TBool, CBoolFalse);
        CBoolTrue = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantTrue, TBool, CBoolTrue);

        CFloat0 = ConstF32(0f);
        CFloat1 = ConstF32(1f);
        CUint0 = ConstU32(0u);
        CUint1 = ConstU32(1u);
        CInt0 = ConstS32(0);

        CVec4Zero = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TVec4, CVec4Zero, CFloat0, CFloat0, CFloat0, CFloat0);
        CVec4PosInit = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TVec4, CVec4PosInit, CFloat0, CFloat0, CFloat0, CFloat1);
        CIvec4Zero = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TIvec4, CIvec4Zero, CInt0, CInt0, CInt0, CInt0);
        CUvec4Zero = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.ConstantComposite, TUvec4, CUvec4Zero, CUint0, CUint0, CUint0, CUint0);
    }

    internal uint AllocId() => Builder.AllocId();
    internal void RequireSpirVVersion(uint version) => Builder.RequireVersion(version);
    internal void AddCapability(uint capability) => Builder.AddCapability(capability);
    internal void AddExtension(string extension) => Builder.AddExtension(extension);
    internal void EmitName(uint targetId, string name) => Builder.EmitName(targetId, name);
    internal void Decorate(uint targetId, uint decoration) => Builder.Decorate(targetId, decoration);
    internal void Decorate(uint targetId, uint decoration, uint literal0) => Builder.Decorate(targetId, decoration, literal0);
    internal void MemberDecorate(uint structTypeId, uint memberIndex, uint decoration) => Builder.MemberDecorate(structTypeId, memberIndex, decoration);
    internal void MemberDecorate(uint structTypeId, uint memberIndex, uint decoration, uint literal0) => Builder.MemberDecorate(structTypeId, memberIndex, decoration, literal0);
    internal uint GetPointerType(uint storageClass, uint pointeeType) => Builder.GetPointerType(storageClass, pointeeType);
    internal uint GetArrayType(uint elementType, uint length, uint arrayStride = 0u) => Builder.GetArrayType(elementType, length, arrayStride);
    internal uint GetRuntimeArrayType(uint elementType) => Builder.GetRuntimeArrayType(elementType, arrayStride: 0u);
    internal uint GetImageType(uint sampledType, uint dim, uint depth, uint arrayed, uint ms, uint sampled, uint format) =>
        Builder.GetImageType(sampledType, dim, depth, arrayed, ms, sampled, format);
    internal uint GetSampledImageType(uint imageType) => Builder.GetSampledImageType(imageType);
    internal uint ConstU32(uint value) => Builder.ConstU32(value);
    internal uint ConstS32(int value) => Builder.ConstS32(value);
    internal uint ConstF32(float value) => Builder.ConstF32(value);

    internal uint DeclareBuiltInInput(uint spvType, uint builtIn)
    {
        uint ptrType = GetPointerType(SpirVStorageClass.Input, spvType);
        uint varId = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.Variable, ptrType, varId, SpirVStorageClass.Input);
        Decorate(varId, SpirVDecoration.BuiltIn, builtIn);
        InterfaceVars.Add(varId);
        return varId;
    }

    internal uint DeclareBuiltInOutput(uint spvType, uint builtIn)
    {
        uint ptrType = GetPointerType(SpirVStorageClass.Output, spvType);
        uint varId = AllocId();
        SpirVModuleBuilder.Emit(Types, SpirVOp.Variable, ptrType, varId, SpirVStorageClass.Output);
        Decorate(varId, SpirVDecoration.BuiltIn, builtIn);
        InterfaceVars.Add(varId);
        return varId;
    }

    internal uint AllocFuncVar(uint spvType, uint initializerId = 0u)
    {
        uint ptrType = GetPointerType(SpirVStorageClass.Function, spvType);
        uint varId = AllocId();
        if (initializerId != 0u)
        {
            SpirVModuleBuilder.Emit(FuncVars, SpirVOp.Variable, ptrType, varId, SpirVStorageClass.Function, initializerId);
        }
        else
        {
            SpirVModuleBuilder.Emit(FuncVars, SpirVOp.Variable, ptrType, varId, SpirVStorageClass.Function);
        }
        return varId;
    }

    internal void EnsureSubgroupSupport(uint requiredCapability)
    {
        if (Profile.MaxSpirVVersion < SpirVConstants.Version13)
        {
            throw SpirVTranslationDiagnostics.CapabilityRequired(
                StageName,
                "SubgroupOps",
                $"DXIL subgroup intrinsics require SPIR-V 1.3 (Vulkan 1.1+), but target profile MaxSpirVVersion is 0x{Profile.MaxSpirVVersion:X8}.");
        }
        RequireSpirVVersion(SpirVConstants.Version13);
        AddCapability(SpirVCapability.GroupNonUniform);
        AddCapability(requiredCapability);
    }

    internal void StoreToPromoted(SpvPromotedSlot slot, SpvVal val)
    {
        if (slot.AggregateSlots != null)
        {
            if (!val.IsAggregate || val.Fields == null)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    StageName,
                    "Expected aggregate SPIR-V value when storing to promoted struct slot.");
            }
            int count = Math.Min(slot.AggregateSlots.Length, val.Fields.Length);
            for (int i = 0; i < count; i++)
            {
                StoreToPromoted(slot.AggregateSlots[i], val.Fields[i]);
            }
            return;
        }
        uint scalarId = CoerceScalar(val, slot.ScalarKind);
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.Store, slot.VarId, scalarId);
    }

    internal SpvVal LoadFromPromoted(SpvPromotedSlot slot)
    {
        if (slot.AggregateSlots != null)
        {
            var fields = new SpvVal[slot.AggregateSlots.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                fields[i] = LoadFromPromoted(slot.AggregateSlots[i]);
            }
            return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
        }
        uint loaded = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.Load, slot.SpvType, loaded, slot.VarId);
        return new SpvVal(loaded, slot.ScalarKind, slot.BitWidth);
    }

    internal void BindInstructionResult(int instId, SpvVal val)
    {
        if (instId < 0) return;
        SsaValues[instId] = val;
        if (MultiBlockMode && PromotedVars.TryGetValue(instId, out var slot))
        {
            StoreToPromoted(slot, val);
        }
    }

    internal SpvVal EvalValue(int valId)
    {
        if (SsaValues.TryGetValue(valId, out var existing))
        {
            return existing;
        }
        if (MultiBlockMode && PromotedVars.TryGetValue(valId, out var slot))
        {
            var loaded = LoadFromPromoted(slot);
            SsaValues[valId] = loaded;
            return loaded;
        }
        if ((uint)valId >= (uint)Entry.LocalValues.Count)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                StageName,
                $"DXIL LLVM value ID {valId} out of range [0, {Entry.LocalValues.Count}).");
        }
        var val = Entry.LocalValues[valId];
        var ty = Module.GetType(val.TypeId);
        switch (val)
        {
            case LlvmConstantInt ci:
            {
                if (ty.BitWidth == 1)
                {
                    return new SpvVal(ci.SignedValue != 0 ? CBoolTrue : CBoolFalse, SpvScalarKind.Bool, 1);
                }
                if (ty.BitWidth <= 0 || ty.BitWidth > 32)
                {
                    throw SpirVTranslationDiagnostics.UnsupportedFeature(
                        StageName,
                        "Int64Constant",
                        $"DXIL {ty.BitWidth}-bit integer constants are not supported in SPIR-V 1.0.");
                }
                uint mask = ty.BitWidth == 32 ? uint.MaxValue : ((1u << ty.BitWidth) - 1u);
                return new SpvVal(ConstU32(unchecked((uint)ci.SignedValue) & mask), SpvScalarKind.Uint, ty.BitWidth);
            }
            case LlvmConstantFloat cf:
            {
                float f = ty.Kind switch
                {
                    LlvmTypeKind.Half => (float)cf.AsFloat16,
                    LlvmTypeKind.Float => cf.AsFloat32,
                    LlvmTypeKind.Double => (float)cf.AsFloat64,
                    _ => cf.AsFloat32
                };
                return new SpvVal(ConstF32(f), SpvScalarKind.Float, 32);
            }
            case LlvmConstantAggregate agg:
            {
                var fields = new SpvVal[agg.ElementValueIds.Length];
                for (int i = 0; i < fields.Length; i++) fields[i] = EvalValue(agg.ElementValueIds[i]);
                return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
            }
            case LlvmConstantData data:
            {
                var elemTy = Module.GetType(ty.ElementTypeId);
                var fields = new SpvVal[data.Elements.Length];
                for (int i = 0; i < fields.Length; i++)
                {
                    fields[i] = elemTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half
                        ? new SpvVal(
                            ConstF32(elemTy.Kind == LlvmTypeKind.Half
                                ? (float)BitConverter.UInt16BitsToHalf((ushort)data.Elements[i])
                                : BitConverter.UInt32BitsToSingle((uint)data.Elements[i])),
                            SpvScalarKind.Float,
                            32)
                        : new SpvVal(ConstU32(unchecked((uint)data.Elements[i])), SpvScalarKind.Uint, elemTy.BitWidth);
                }
                return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
            }
            case { Kind: LlvmValueKind.ConstantNull or LlvmValueKind.ConstantUndef }:
                return BuildZeroValueForLlvmType(val.TypeId);
            default:
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    StageName,
                    "LlvmValueKind",
                    $"Unsupported LLVM value kind '{val.Kind}' (%{valId}) in DXIL expression.");
        }
    }

    internal SpvVal BuildZeroValueForLlvmType(int llvmTypeId)
    {
        var ty = Module.GetType(llvmTypeId);
        return ty.Kind switch
        {
            LlvmTypeKind.Float or LlvmTypeKind.Half or LlvmTypeKind.Double => new SpvVal(CFloat0, SpvScalarKind.Float, 32),
            LlvmTypeKind.Integer when ty.BitWidth == 1 => new SpvVal(CBoolFalse, SpvScalarKind.Bool, 1),
            LlvmTypeKind.Integer when ty.BitWidth <= 32 => new SpvVal(CUint0, SpvScalarKind.Uint, ty.BitWidth),
            LlvmTypeKind.Struct => BuildZeroAggregate(ty.MemberTypeIds),
            LlvmTypeKind.Vector or LlvmTypeKind.Array => BuildZeroRepeated(
                ty.ElementTypeId,
                ty.ElementCount <= 4096UL
                    ? (int)ty.ElementCount
                    : throw SpirVTranslationDiagnostics.InvalidBytecode(
                        StageName,
                        $"DXIL zero aggregate element count {ty.ElementCount} exceeds safety limit.")),
            _ => new SpvVal(CUint0, SpvScalarKind.Uint, 32)
        };
    }

    private SpvVal BuildZeroAggregate(int[] memberTypeIds)
    {
        var fields = new SpvVal[memberTypeIds.Length];
        for (int i = 0; i < fields.Length; i++) fields[i] = BuildZeroValueForLlvmType(memberTypeIds[i]);
        return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
    }

    private SpvVal BuildZeroRepeated(int elemTypeId, int count)
    {
        var zero = BuildZeroValueForLlvmType(elemTypeId);
        var fields = new SpvVal[count];
        for (int i = 0; i < count; i++) fields[i] = zero;
        return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
    }

    internal uint CoerceScalar(SpvVal val, SpvScalarKind expected)
    {
        if (val.IsAggregate)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(StageName, "Expected scalar SPIR-V value, got aggregate.");
        }
        if (val.ScalarKind == expected) return val.Id;
        if (expected == SpvScalarKind.Uint && val.ScalarKind == SpvScalarKind.Bool)
        {
            uint sel = AllocId();
            SpirVModuleBuilder.Emit(FuncBody, SpirVOp.Select, TUint, sel, val.Id, CUint1, CUint0);
            return sel;
        }
        if (expected == SpvScalarKind.Bool && val.ScalarKind == SpvScalarKind.Uint)
        {
            uint b = AllocId();
            SpirVModuleBuilder.Emit(FuncBody, SpirVOp.INotEqual, TBool, b, val.Id, CUint0);
            return b;
        }
        if (expected == SpvScalarKind.Float && val.ScalarKind == SpvScalarKind.Uint)
        {
            return BitcastToFloat(val.Id);
        }
        if (expected == SpvScalarKind.Uint && val.ScalarKind == SpvScalarKind.Float)
        {
            return BitcastToUint(val.Id);
        }
        throw SpirVTranslationDiagnostics.InvalidBytecode(
            StageName,
            $"Cannot coerce SPIR-V scalar from {val.ScalarKind} to {expected}.");
    }

    internal uint BitcastToInt(uint uId)
    {
        uint s = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.Bitcast, TInt, s, uId);
        return s;
    }

    internal uint BitcastToUint(uint xId)
    {
        uint u = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.Bitcast, TUint, u, xId);
        return u;
    }

    internal uint BitcastToFloat(uint uId)
    {
        uint f = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.Bitcast, TFloat, f, uId);
        return f;
    }

    internal uint AddUint(uint a, uint b)
    {
        uint r = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.IAdd, TUint, r, a, b);
        return r;
    }

    internal uint MulUint(uint a, uint b)
    {
        uint r = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.IMul, TUint, r, a, b);
        return r;
    }

    internal uint DivUint(uint a, uint b)
    {
        uint r = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.UDiv, TUint, r, a, b);
        return r;
    }

    internal uint ExtractComp(uint compType, uint vecId, uint idx)
    {
        uint c = AllocId();
        SpirVModuleBuilder.Emit(FuncBody, SpirVOp.CompositeExtract, compType, c, vecId, idx);
        return c;
    }

    internal string GetCalleeName(LlvmInstruction call) =>
        (uint)call.CalleeValueId < (uint)Entry.LocalValues.Count
            ? Entry.LocalValues[call.CalleeValueId].Name
            : string.Empty;

    internal bool IsUndefValue(int valId) =>
        (uint)valId < (uint)Entry.LocalValues.Count && Entry.LocalValues[valId].Kind == LlvmValueKind.ConstantUndef;

    internal bool TryGetConstantInt32(int valId, out int result)
    {
        result = 0;
        if ((uint)valId >= (uint)Entry.LocalValues.Count) return false;
        var v = Entry.LocalValues[valId];
        if (v is LlvmConstantInt ci) { result = unchecked((int)ci.SignedValue); return true; }
        if (v.Kind == LlvmValueKind.ConstantNull) { result = 0; return true; }
        return false;
    }

    internal int RequireOperand(LlvmInstruction inst, int index)
    {
        if ((uint)index >= (uint)inst.OperandValueIds.Length)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                StageName,
                $"DXIL instruction {inst.InstKind} (%{inst.Id}) is missing required operand {index} (has {inst.OperandValueIds.Length}).");
        }
        return inst.OperandValueIds[index];
    }

    internal int GetConstantInt32(int valId) =>
        TryGetConstantInt32(valId, out int v)
            ? v
            : throw SpirVTranslationDiagnostics.UnsupportedFeature(
                StageName,
                "DynamicConstantOperand",
                $"Expected compile-time constant integer operand for DXIL intrinsic (value %{valId}).");
}
