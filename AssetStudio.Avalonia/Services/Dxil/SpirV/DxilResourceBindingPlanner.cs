using System;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Pre-scans DXIL handle creation/annotation calls and capabilities, declares static Vulkan descriptor
/// bindings (banks 0–3 via <see cref="SpirVDescriptorBindings"/>) and SM 6.6 dynamic heap/binding
/// runtime descriptor arrays (<c>SPV_EXT_descriptor_indexing</c>), and emits unified handle loads
/// and buffer/CBuffer pointers.
/// </summary>
internal sealed class DxilResourceBindingPlanner
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilTypeResolver _types;
    private readonly System.Collections.Generic.HashSet<int> _comparisonHandleIds = new();

    internal DxilResourceBindingPlanner(DxilTranslationContext ctx, DxilTypeResolver types)
    {
        _ctx = ctx;
        _types = types;
    }

    internal void PreScanHandlesAndCapabilities()
    {
        uint maxStaticSpace = 0u;
        foreach (var cb in _ctx.Reflection.ConstantBuffers) maxStaticSpace = Math.Max(maxStaticSpace, cb.Space);
        foreach (var srv in _ctx.Reflection.ShaderResourceViews) maxStaticSpace = Math.Max(maxStaticSpace, srv.Space);
        foreach (var uav in _ctx.Reflection.UnorderedAccessViews) maxStaticSpace = Math.Max(maxStaticSpace, uav.Space);
        foreach (var samp in _ctx.Reflection.Samplers) maxStaticSpace = Math.Max(maxStaticSpace, samp.Space);
        _ctx.DynamicHeapSetBase = maxStaticSpace == uint.MaxValue ? uint.MaxValue : Math.Max(1u, maxStaticSpace + 1u);

        var comparisonHandleIds = new System.Collections.Generic.List<int>();
        foreach (var bb in _ctx.Entry.BasicBlocks)
        {
            foreach (var inst in bb.Instructions)
            {
                if (inst.InstKind != LlvmInstKind.Call) continue;
                string callee = _ctx.GetCalleeName(inst);
                if (!callee.StartsWith("dx.op.", StringComparison.Ordinal))
                {
                    throw SpirVTranslationDiagnostics.UnsupportedFeature(
                        _ctx.StageName,
                        "NonDxilFunctionCall",
                        $"Unsupported non-DXIL function call '{callee}' inside DXIL shader.");
                }
                int dxOp = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 0));
                switch (dxOp)
                {
                    case 57: // CreateHandle(57, resClass, rangeId, index, nonUniform)
                    {
                        var cls = (DxilResourceClass)_ctx.GetConstantInt32(_ctx.RequireOperand(inst, 1));
                        uint rangeId = (uint)_ctx.GetConstantInt32(_ctx.RequireOperand(inst, 2));
                        var decl = FindResourceByRangeId(cls, rangeId);
                        ValidateRegisterSpace(decl.Space, decl.Name);
                        bool nonUniform = inst.OperandValueIds.Length >= 5
                            && _ctx.TryGetConstantInt32(inst.OperandValueIds[4], out int nu57) && nu57 != 0;
                        int idxOp57 = _ctx.RequireOperand(inst, 3);
                        if (!_ctx.TryGetConstantInt32(idxOp57, out int idxVal))
                        {
                            if (!_ctx.Options.EnableDynamicDescriptorIndexing)
                            {
                                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                                    _ctx.StageName,
                                    "DynamicHandleIndexing",
                                    "Dynamic or negative resource handle indexing in DXIL CreateHandle is not supported.");
                            }
                            EnsureDescriptorIndexingSupport(cls, decl.Kind, nonUniform: true);
                            _ctx.Handles[inst.Id] = new ResolvedHandle(
                                cls,
                                decl.Space,
                                decl.LowerBound,
                                rangeId,
                                decl.Kind,
                                decl.ElementType,
                                IsDynamicBinding: true,
                                IsNonUniform: nonUniform || true,
                                IndexValueId: idxOp57,
                                BaseLowerBound: decl.LowerBound,
                                StrideBytesHint: decl.StrideBytes,
                                SizeBytesHint: decl.SizeBytes);
                            break;
                        }
                        if (idxVal < 0)
                        {
                            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                                _ctx.StageName,
                                "DynamicHandleIndexing",
                                "Dynamic or negative resource handle indexing in DXIL CreateHandle is not supported.");
                        }
                        uint index = (uint)idxVal;
                        ulong rangeEnd = (ulong)decl.LowerBound + decl.RangeSize;
                        if (decl.RangeSize != uint.MaxValue && (index < decl.LowerBound || index >= rangeEnd))
                        {
                            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                                _ctx.StageName,
                                "HandleRangeBounds",
                                $"DXIL resource handle index {index} is outside declared range [{decl.LowerBound}..{rangeEnd}) for '{decl.Name}'.");
                        }
                        _ctx.Handles[inst.Id] = new ResolvedHandle(
                            cls, decl.Space, index, rangeId, decl.Kind, decl.ElementType,
                            StrideBytesHint: decl.StrideBytes, SizeBytesHint: decl.SizeBytes);
                        break;
                    }
                    case 217: // CreateHandleFromBinding(217, ResBind{lower,upper,space,class}, index, nonUniform)
                    {
                        ParseResBindConstant(_ctx.RequireOperand(inst, 1), out uint lower, out uint upper, out uint space, out var cls);
                        ValidateRegisterSpace(space, $"{cls}[{lower}..{upper}]");
                        bool nonUniform = inst.OperandValueIds.Length >= 4
                            && _ctx.TryGetConstantInt32(inst.OperandValueIds[3], out int nu217) && nu217 != 0;
                        int idxOp217 = _ctx.RequireOperand(inst, 2);
                        if (!_ctx.TryGetConstantInt32(idxOp217, out int idxVal))
                        {
                            if (!_ctx.Options.EnableDynamicDescriptorIndexing)
                            {
                                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                                    _ctx.StageName,
                                    "DynamicHandleIndexing",
                                    "Dynamic non-constant resource handle indexing in DXIL SM 6.6 CreateHandleFromBinding is not supported.");
                            }
                            var baseDecl = TryFindResourceBySlot(cls, space, lower);
                            EnsureDescriptorIndexingSupport(cls, baseDecl?.Kind ?? DxilResourceKind.Invalid, nonUniform: true);
                            _ctx.Handles[inst.Id] = new ResolvedHandle(
                                cls,
                                space,
                                lower,
                                baseDecl?.RangeId ?? lower,
                                baseDecl?.Kind ?? DxilResourceKind.Invalid,
                                baseDecl?.ElementType ?? DxilComponentType.F32,
                                IsDynamicBinding: true,
                                IsNonUniform: nonUniform || true,
                                IndexValueId: idxOp217,
                                BaseLowerBound: lower,
                                StrideBytesHint: baseDecl?.StrideBytes ?? 0u,
                                SizeBytesHint: baseDecl?.SizeBytes ?? 0u);
                            break;
                        }
                        if (idxVal < 0)
                        {
                            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                                _ctx.StageName,
                                "DynamicHandleIndexing",
                                "Dynamic non-constant resource handle indexing in DXIL SM 6.6 CreateHandleFromBinding is not supported.");
                        }
                        uint index = (uint)idxVal;
                        if (index < lower || index > upper)
                        {
                            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                                _ctx.StageName,
                                "HandleRangeBounds",
                                $"DXIL SM 6.6 resource handle index {index} is outside declared binding range [{lower}..{upper}].");
                        }
                        var decl = TryFindResourceBySlot(cls, space, index);
                        _ctx.Handles[inst.Id] = new ResolvedHandle(
                            cls,
                            space,
                            index,
                            decl?.RangeId ?? index,
                            decl?.Kind ?? DxilResourceKind.Invalid,
                            decl?.ElementType ?? DxilComponentType.F32,
                            StrideBytesHint: decl?.StrideBytes ?? 0u,
                            SizeBytesHint: decl?.SizeBytes ?? 0u);
                        break;
                    }
                    case 218: // CreateHandleFromHeap(218, index, samplerHeap, nonUniform)
                    {
                        bool isSampler = inst.OperandValueIds.Length >= 3
                            && _ctx.TryGetConstantInt32(inst.OperandValueIds[2], out int sv) && sv != 0;
                        bool isNonUniform = inst.OperandValueIds.Length >= 4
                            && _ctx.TryGetConstantInt32(inst.OperandValueIds[3], out int nu) && nu != 0;
                        string heapKind = isSampler ? "SamplerDescriptorHeap" : "ResourceDescriptorHeap";
                        if (!_ctx.Options.EnableDynamicDescriptorIndexing)
                        {
                            throw SpirVTranslationDiagnostics.CapabilityRequired(
                                _ctx.StageName,
                                "DynamicDescriptorIndexing",
                                $"DXIL SM 6.6 CreateHandleFromHeap ({heapKind}) requires dynamic descriptor heap indexing (UsesDynamicDescriptorHeaps=true) and is not supported when descriptor indexing is disabled on the target Vulkan profile.");
                        }

                        int indexValId = _ctx.RequireOperand(inst, 1);
                        bool dynamicIdx = !_ctx.TryGetConstantInt32(indexValId, out int constHeapIdx);
                        bool nonUniformEffective = isNonUniform || dynamicIdx;
                        var initialCls = isSampler ? DxilResourceClass.Sampler : DxilResourceClass.Srv;
                        var initialKind = isSampler ? DxilResourceKind.Sampler : DxilResourceKind.Invalid;
                        _ctx.AddExtension(SpirVConstants.ExtDescriptorIndexing);
                        _ctx.AddCapability(SpirVCapability.RuntimeDescriptorArray);
                        if (nonUniformEffective) _ctx.AddCapability(SpirVCapability.ShaderNonUniform);
                        if (isSampler)
                        {
                            EnsureDescriptorIndexingSupport(DxilResourceClass.Sampler, DxilResourceKind.Sampler, nonUniformEffective);
                        }
                        if (isSampler && _ctx.DynamicHeapSetBase == uint.MaxValue)
                        {
                            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                                _ctx.StageName,
                                "RegisterSpace",
                                $"DXIL resource '{heapKind}' overflows supported Vulkan descriptor set indices.");
                        }
                        uint heapSet = isSampler ? _ctx.DynamicHeapSetBase + 1u : _ctx.DynamicHeapSetBase;
                        ValidateRegisterSpace(heapSet, heapKind);
                        _ctx.Handles[inst.Id] = new ResolvedHandle(
                            initialCls,
                            Space: heapSet,
                            Slot: dynamicIdx ? 0u : (uint)Math.Max(0, constHeapIdx),
                            RangeId: uint.MaxValue,
                            KindHint: initialKind,
                            CompHint: DxilComponentType.F32,
                            IsDynamicHeap: true,
                            IsSamplerHeap: isSampler,
                            IsNonUniform: nonUniformEffective,
                            IndexValueId: indexValId);
                        break;
                    }
                    case 110:
                    case 111:
                    case 112:
                        _ctx.EnsureSubgroupSupport(SpirVCapability.GroupNonUniform);
                        break;
                    case 113:
                    case 114:
                    case 115:
                        _ctx.EnsureSubgroupSupport(SpirVCapability.GroupNonUniformVote);
                        break;
                    case 116:
                    case 118:
                        _ctx.EnsureSubgroupSupport(SpirVCapability.GroupNonUniformBallot);
                        break;
                    case 117:
                        _ctx.EnsureSubgroupSupport(SpirVCapability.GroupNonUniformShuffle);
                        break;
                    case 119:
                    case 120:
                    case 121:
                        _ctx.EnsureSubgroupSupport(SpirVCapability.GroupNonUniformArithmetic);
                        break;
                    case 122:
                    case 123:
                        _ctx.EnsureSubgroupSupport(SpirVCapability.GroupNonUniformQuad);
                        break;
                    case 216: // AnnotateHandle(216, handle, ResourceProperties{prop0, prop1})
                    {
                        int srcHandleId = _ctx.RequireOperand(inst, 1);
                        if (!_ctx.Handles.TryGetValue(srcHandleId, out var srcHandle))
                        {
                            throw SpirVTranslationDiagnostics.InvalidBytecode(
                                _ctx.StageName,
                                "DXIL AnnotateHandle references an unresolved resource handle.");
                        }
                        ParseResourcePropertiesConstant(_ctx.RequireOperand(inst, 2), out uint prop0, out uint prop1);
                        var kindHint = (DxilResourceKind)(prop0 & 0xFFu);
                        bool isUavProp = (prop0 & 0x1000u) != 0;
                        var resolvedKind = kindHint != DxilResourceKind.Invalid ? kindHint : srcHandle.KindHint;
                        var resolvedClass = srcHandle.ResourceClass;
                        if (srcHandle.IsDynamicHeap)
                        {
                            resolvedClass = resolvedKind switch
                            {
                                DxilResourceKind.Sampler => DxilResourceClass.Sampler,
                                DxilResourceKind.CBuffer => DxilResourceClass.CBuffer,
                                _ => isUavProp ? DxilResourceClass.Uav : DxilResourceClass.Srv
                            };
                            if (resolvedClass == DxilResourceClass.Uav && _ctx.Reflection.Stage == DxbcShaderStage.Pixel && !_ctx.Profile.SupportsFragmentStoresAndAtomics)
                            {
                                throw SpirVTranslationDiagnostics.CapabilityRequired(
                                    _ctx.StageName,
                                    "FragmentStoresAndAtomics",
                                    "DXIL pixel shader UAV writes via ResourceDescriptorHeap require Vulkan fragmentStoresAndAtomics support.");
                            }
                        }

                        var compHint = srcHandle.CompHint;
                        uint strideHint = srcHandle.StrideBytesHint;
                        uint sizeHint = srcHandle.SizeBytesHint;
                        if (resolvedKind == DxilResourceKind.StructuredBuffer)
                        {
                            if (prop1 > 0) strideHint = prop1;
                        }
                        else if (resolvedKind == DxilResourceKind.CBuffer)
                        {
                            if (prop1 > 0) sizeHint = prop1;
                        }
                        else if (resolvedKind is not (DxilResourceKind.Sampler or DxilResourceKind.RawBuffer or DxilResourceKind.Invalid))
                        {
                            var parsedComp = (DxilComponentType)(prop1 & 0xFFu);
                            if (parsedComp != DxilComponentType.Invalid) compHint = parsedComp;
                        }

                        if (srcHandle.IsDynamicHeap || srcHandle.IsDynamicBinding)
                        {
                            EnsureDescriptorIndexingSupport(resolvedClass, resolvedKind, srcHandle.IsNonUniform);
                        }

                        _ctx.Handles[inst.Id] = srcHandle with
                        {
                            ResourceClass = resolvedClass,
                            KindHint = resolvedKind,
                            CompHint = compHint,
                            StrideBytesHint = strideHint,
                            SizeBytesHint = sizeHint
                        };
                        break;
                    }
                    case 64: // SampleCmp
                    case 65: // SampleCmpLevelZero
                    case 74: // TextureGatherCmp
                    {
                        comparisonHandleIds.Add(_ctx.RequireOperand(inst, 1));
                        break;
                    }
                    case 72: // GetDimensions
                        _ctx.AddCapability(SpirVCapability.ImageQuery);
                        break;
                    case 83:
                    case 84:
                    case 85:
                    case 86:
                        _ctx.AddCapability(SpirVCapability.DerivativeControl);
                        break;
                    case 66: // TextureLoad
                    {
                        if (_ctx.Handles.TryGetValue(_ctx.RequireOperand(inst, 1), out var h) && h.ResourceClass == DxilResourceClass.Uav)
                        {
                            if (!_ctx.Profile.SupportsStorageImageReadWithoutFormat)
                            {
                                throw SpirVTranslationDiagnostics.CapabilityRequired(
                                    _ctx.StageName,
                                    "shaderStorageImageReadWithoutFormat",
                                    "Vulkan device does not support shaderStorageImageReadWithoutFormat required by DXIL UAV textureLoad.");
                            }
                            _ctx.AddCapability(SpirVCapability.StorageImageReadWithoutFormat);
                        }
                        break;
                    }
                    case 67: // TextureStore
                        if (!_ctx.Profile.SupportsStorageImageWriteWithoutFormat)
                        {
                            throw SpirVTranslationDiagnostics.CapabilityRequired(
                                _ctx.StageName,
                                "shaderStorageImageWriteWithoutFormat",
                                "Vulkan device does not support shaderStorageImageWriteWithoutFormat required by DXIL UAV textureStore.");
                        }
                        _ctx.AddCapability(SpirVCapability.StorageImageWriteWithoutFormat);
                        break;
                    case 68: // BufferLoad
                    {
                        if (_ctx.Handles.TryGetValue(_ctx.RequireOperand(inst, 1), out var h)
                            && h.ResourceClass == DxilResourceClass.Uav
                            && h.KindHint == DxilResourceKind.TypedBuffer)
                        {
                            if (!_ctx.Profile.SupportsStorageImageReadWithoutFormat)
                            {
                                throw SpirVTranslationDiagnostics.CapabilityRequired(
                                    _ctx.StageName,
                                    "shaderStorageImageReadWithoutFormat",
                                    "Vulkan device does not support shaderStorageImageReadWithoutFormat required by DXIL typed buffer UAV load.");
                            }
                            _ctx.AddCapability(SpirVCapability.StorageImageReadWithoutFormat);
                        }
                        break;
                    }
                    case 69: // BufferStore
                    {
                        if (_ctx.Handles.TryGetValue(_ctx.RequireOperand(inst, 1), out var h)
                            && h.ResourceClass == DxilResourceClass.Uav
                            && h.KindHint == DxilResourceKind.TypedBuffer)
                        {
                            if (!_ctx.Profile.SupportsStorageImageWriteWithoutFormat)
                            {
                                throw SpirVTranslationDiagnostics.CapabilityRequired(
                                    _ctx.StageName,
                                    "shaderStorageImageWriteWithoutFormat",
                                    "Vulkan device does not support shaderStorageImageWriteWithoutFormat required by DXIL typed buffer UAV store.");
                            }
                            _ctx.AddCapability(SpirVCapability.StorageImageWriteWithoutFormat);
                        }
                        break;
                    }
                    case 82: // Discard
                        if (_ctx.Reflection.Stage == DxbcShaderStage.Pixel && _ctx.Profile.UseDemoteToHelperInvocation)
                        {
                            if (_ctx.Profile.MaxSpirVVersion >= SpirVConstants.Version16)
                            {
                                _ctx.RequireSpirVVersion(SpirVConstants.Version16);
                            }
                            else
                            {
                                _ctx.AddExtension(SpirVConstants.ExtDemoteToHelperInvocation);
                            }
                            _ctx.AddCapability(SpirVCapability.DemoteToHelperInvocation);
                        }
                        break;
                }
            }
        }

        for (int i = 0; i < comparisonHandleIds.Count; i++)
        {
            int cmpHandleId = comparisonHandleIds[i];
            if (_ctx.Handles.TryGetValue(cmpHandleId, out var cmpHandle) && cmpHandle.ResourceClass == DxilResourceClass.Srv)
            {
                if (cmpHandle.IsDynamicHeap)
                {
                    _comparisonHandleIds.Add(cmpHandleId);
                    continue;
                }
                _ctx.ComparisonSrvSlots.Add((cmpHandle.Space, cmpHandle.IsDynamicBinding ? cmpHandle.BaseLowerBound : cmpHandle.Slot));
                if (cmpHandle.RangeId != uint.MaxValue)
                {
                    _ctx.ComparisonSrvRanges.Add((cmpHandle.Space, cmpHandle.RangeId));
                }
            }
        }
    }

    private void ValidateRegisterSpace(uint space, string resourceName)
    {
        if (_ctx.Profile.MaxBoundDescriptorSets > 0u && space >= _ctx.Profile.MaxBoundDescriptorSets)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "RegisterSpace",
                $"DXIL resource '{resourceName}' uses register space {space}, exceeding profile maxBoundDescriptorSets ({_ctx.Profile.MaxBoundDescriptorSets}).");
        }
    }

    internal void DeclareResources()
    {
        int stageIndex = (int)_ctx.Reflection.Stage;

        // Constant buffers (bank 0)
        foreach (var cb in _ctx.Reflection.ConstantBuffers)
        {
            if (IsDynamicallyIndexedBinding(DxilResourceClass.CBuffer, cb.Space, cb.LowerBound, cb.RangeSize))
            {
                ValidateRegisterSpace(cb.Space, cb.Name);
                continue;
            }
            ValidateResourceRange(cb);
            ulong vec4CountU = ((ulong)cb.SizeBytes + 15UL) / 16UL;
            if (vec4CountU > 16_777_216UL)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    $"DXIL constant buffer '{cb.Name}' vec4 count {vec4CountU} exceeds safety bound.");
            }
            int vec4Count = Math.Max(1, (int)vec4CountU);
            for (uint i = 0; i < cb.RangeSize; i++)
            {
                uint slot = cb.LowerBound + i;
                uint arrType = _ctx.GetArrayType(_ctx.TVec4, (uint)vec4Count, arrayStride: 16u);
                uint structType = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeStruct, structType, arrType);
                _ctx.Decorate(structType, SpirVDecoration.Block);
                _ctx.MemberDecorate(structType, 0u, SpirVDecoration.Offset, 0u);
                uint ptrStruct = _ctx.GetPointerType(SpirVStorageClass.Uniform, structType);
                uint varId = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrStruct, varId, SpirVStorageClass.Uniform);
                _ctx.EmitName(varId, $"cb{slot}_{cb.Space}");
                _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, cb.Space);
                _ctx.Decorate(
                    varId,
                    SpirVDecoration.Binding,
                    (uint)SpirVDescriptorBindings.ComputeD3DRegisterBinding(stageIndex, SpirVDescriptorBindings.CbvBank, SafeSlotInt(slot, "CBuffer")));
                var res = new CbResource(cb, varId, vec4Count);
                if (i == 0) _ctx.CbByRangeId[cb.RangeId] = res;
                _ctx.CbBySlot[(cb.Space, slot)] = res;
            }
        }

        // SRVs (bank 1)
        foreach (var srv in _ctx.Reflection.ShaderResourceViews)
        {
            if (IsDynamicallyIndexedBinding(DxilResourceClass.Srv, srv.Space, srv.LowerBound, srv.RangeSize))
            {
                ValidateRegisterSpace(srv.Space, srv.Name);
                continue;
            }
            ValidateResourceRange(srv);
            bool isTypedBuf = srv.Kind == DxilResourceKind.TypedBuffer;
            if (isTypedBuf && !_ctx.Options.EnableTypedBuffers)
            {
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName,
                    "TypedBuffer",
                    $"DXIL typed buffer SRV '{srv.Name}' (Buffer<T>) is not supported; only StructuredBuffer, ByteAddressBuffer/RawBuffer, and textures are supported.");
            }
            bool isBuf = srv.Kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer;
            for (uint i = 0; i < srv.RangeSize; i++)
            {
                uint slot = srv.LowerBound + i;
                uint binding = (uint)SpirVDescriptorBindings.ComputeD3DRegisterBinding(stageIndex, SpirVDescriptorBindings.SrvBank, SafeSlotInt(slot, "SRV"));
                SrvResource res;
                if (isBuf)
                {
                    uint varId = DeclareSsboVariable(srv.Space, binding, $"t{slot}", nonWritable: true);
                    res = new SrvResource(srv, IsBufferSsbo: true, varId, 0u, 0u, _ctx.TUint);
                }
                else if (isTypedBuf)
                {
                    _ctx.AddCapability(SpirVCapability.SampledBuffer);
                    uint sampledType = _types.MapComponentSpvType(srv.ElementType);
                    uint imgType = _ctx.GetImageType(sampledType, dim: SpirVDim.Buffer, depth: 0u, arrayed: 0u, ms: 0u, sampled: 1u, format: SpirVImageFormat.Unknown);
                    uint ptrImg = _ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType);
                    uint varId = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrImg, varId, SpirVStorageClass.UniformConstant);
                    _ctx.EmitName(varId, $"t{slot}");
                    _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, srv.Space);
                    _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
                    res = new SrvResource(srv, IsBufferSsbo: false, varId, imgType, 0u, sampledType, IsTypedBuffer: true);
                }
                else
                {
                    var (dim, arrayed, ms) = _types.MapImageDimension(srv.Kind, isStorage: false);
                    uint sampledType = _types.MapComponentSpvType(srv.ElementType);
                    uint depthFlag = _ctx.ComparisonSrvSlots.Contains((srv.Space, slot)) || _ctx.ComparisonSrvRanges.Contains((srv.Space, srv.RangeId)) ? 2u : 0u;
                    uint imgType = _ctx.GetImageType(sampledType, dim, depth: depthFlag, arrayed, ms, sampled: 1u, format: SpirVImageFormat.Unknown);
                    uint sampImgType = _ctx.GetSampledImageType(imgType);
                    uint ptrImg = _ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType);
                    uint varId = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrImg, varId, SpirVStorageClass.UniformConstant);
                    _ctx.EmitName(varId, $"t{slot}");
                    _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, srv.Space);
                    _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
                    res = new SrvResource(srv, IsBufferSsbo: false, varId, imgType, sampImgType, sampledType);
                }
                if (i == 0) _ctx.SrvByRangeId[srv.RangeId] = res;
                _ctx.SrvBySlot[(srv.Space, slot)] = res;
            }
        }

        // Samplers (bank 2)
        foreach (var samp in _ctx.Reflection.Samplers)
        {
            if (IsDynamicallyIndexedBinding(DxilResourceClass.Sampler, samp.Space, samp.LowerBound, samp.RangeSize))
            {
                ValidateRegisterSpace(samp.Space, samp.Name);
                continue;
            }
            ValidateResourceRange(samp);
            for (uint i = 0; i < samp.RangeSize; i++)
            {
                uint slot = samp.LowerBound + i;
                uint binding = (uint)SpirVDescriptorBindings.ComputeD3DRegisterBinding(stageIndex, SpirVDescriptorBindings.SamplerBank, SafeSlotInt(slot, "Sampler"));
                uint varId = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, _ctx.TPtrUnifSampler, varId, SpirVStorageClass.UniformConstant);
                _ctx.EmitName(varId, $"s{slot}");
                _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, samp.Space);
                _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
                var res = new SamplerResource(samp, varId);
                if (i == 0) _ctx.SamplerByRangeId[samp.RangeId] = res;
                _ctx.SamplerBySlot[(samp.Space, slot)] = res;
            }
        }

        // UAVs (bank 3)
        if (_ctx.Reflection.UnorderedAccessViews.Count > 0 && _ctx.Reflection.Stage == DxbcShaderStage.Pixel && !_ctx.Profile.SupportsFragmentStoresAndAtomics)
        {
            throw SpirVTranslationDiagnostics.CapabilityRequired(
                _ctx.StageName,
                "FragmentStoresAndAtomics",
                "DXIL pixel shader UAV writes require Vulkan fragmentStoresAndAtomics support.");
        }
        foreach (var uav in _ctx.Reflection.UnorderedAccessViews)
        {
            if (IsDynamicallyIndexedBinding(DxilResourceClass.Uav, uav.Space, uav.LowerBound, uav.RangeSize))
            {
                ValidateRegisterSpace(uav.Space, uav.Name);
                continue;
            }
            ValidateResourceRange(uav);
            bool isTypedBuf = uav.Kind == DxilResourceKind.TypedBuffer;
            if (isTypedBuf && !_ctx.Options.EnableTypedBuffers)
            {
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName,
                    "TypedBuffer",
                    $"DXIL typed buffer UAV '{uav.Name}' (RWBuffer<T>) is not supported; only RWStructuredBuffer, RWByteAddressBuffer/RawBuffer, and RWTextures are supported.");
            }
            bool isBuf = uav.Kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer;
            for (uint i = 0; i < uav.RangeSize; i++)
            {
                uint slot = uav.LowerBound + i;
                uint binding = (uint)SpirVDescriptorBindings.ComputeD3DRegisterBinding(stageIndex, SpirVDescriptorBindings.UavBank, SafeSlotInt(slot, "UAV"));
                UavResource res;
                if (isBuf)
                {
                    uint varId = DeclareSsboVariable(uav.Space, binding, $"u{slot}", nonWritable: false);
                    res = new UavResource(uav, IsBufferSsbo: true, varId, 0u, _ctx.TUint);
                }
                else if (isTypedBuf)
                {
                    _ctx.AddCapability(SpirVCapability.ImageBuffer);
                    uint sampledType = _types.MapComponentSpvType(uav.ElementType);
                    uint imgType = _ctx.GetImageType(sampledType, dim: SpirVDim.Buffer, depth: 0u, arrayed: 0u, ms: 0u, sampled: 2u, format: SpirVImageFormat.Unknown);
                    uint ptrImg = _ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType);
                    uint varId = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrImg, varId, SpirVStorageClass.UniformConstant);
                    _ctx.EmitName(varId, $"u{slot}");
                    _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, uav.Space);
                    _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
                    res = new UavResource(uav, IsBufferSsbo: false, varId, imgType, sampledType, IsTypedBuffer: true);
                }
                else
                {
                    var (dim, arrayed, ms) = _types.MapImageDimension(uav.Kind, isStorage: true);
                    uint sampledType = _types.MapComponentSpvType(uav.ElementType);
                    uint imgType = _ctx.GetImageType(sampledType, dim, depth: 0u, arrayed, ms, sampled: 2u, format: SpirVImageFormat.Unknown);
                    uint ptrImg = _ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType);
                    uint varId = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrImg, varId, SpirVStorageClass.UniformConstant);
                    _ctx.EmitName(varId, $"u{slot}");
                    _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, uav.Space);
                    _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
                    res = new UavResource(uav, IsBufferSsbo: false, varId, imgType, sampledType);
                }
                if (i == 0) _ctx.UavByRangeId[uav.RangeId] = res;
                _ctx.UavBySlot[(uav.Space, slot)] = res;
            }
        }
    }

    internal uint EmitCbVec4Pointer(int handleValId, uint regIndex)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.CBuffer)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL CBV operation references invalid handle %{handleValId}.");
        }
        if (h.IsDynamicHeap || h.IsDynamicBinding)
        {
            EnsureDescriptorIndexingSupport(DxilResourceClass.CBuffer, DxilResourceKind.CBuffer, h.IsNonUniform);
            var (arrVarId, _) = GetOrCreateDynamicUboArray(h);
            uint descIdx = ComputeDynamicDescriptorIndex(h);
            uint ptr = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.TPtrUnifVec4, ptr, arrVarId, descIdx, _ctx.CInt0, regIndex);
            if (h.IsNonUniform) _ctx.Decorate(ptr, SpirVDecoration.NonUniform);
            return ptr;
        }
        var cb = ResolveCbHandle(handleValId);
        uint staticPtr = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.TPtrUnifVec4, staticPtr, cb.VarId, _ctx.CInt0, regIndex);
        return staticPtr;
    }

    internal uint EmitCbFloatPointer(int handleValId, uint vecIdx, uint compIdx)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.CBuffer)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL CBV operation references invalid handle %{handleValId}.");
        }
        uint ptrFloatTy = _ctx.GetPointerType(SpirVStorageClass.Uniform, _ctx.TFloat);
        if (h.IsDynamicHeap || h.IsDynamicBinding)
        {
            EnsureDescriptorIndexingSupport(DxilResourceClass.CBuffer, DxilResourceKind.CBuffer, h.IsNonUniform);
            var (arrVarId, _) = GetOrCreateDynamicUboArray(h);
            uint descIdx = ComputeDynamicDescriptorIndex(h);
            uint ptr = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, ptrFloatTy, ptr, arrVarId, descIdx, _ctx.CInt0, vecIdx, compIdx);
            if (h.IsNonUniform) _ctx.Decorate(ptr, SpirVDecoration.NonUniform);
            return ptr;
        }
        var cb = ResolveCbHandle(handleValId);
        uint staticPtr = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, ptrFloatTy, staticPtr, cb.VarId, _ctx.CInt0, vecIdx, compIdx);
        return staticPtr;
    }

    internal void LoadSampledTextureHandle(
        int handleValId,
        out uint imgId,
        out uint sampledImgTypeId,
        out DxilResourceKind kind,
        out uint sampledCompType,
        out bool isNonUniform)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Srv)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL SRV texture operation references invalid handle %{handleValId}.");
        }

        if (h.IsDynamicHeap || h.IsDynamicBinding)
        {
            kind = h.KindHint != DxilResourceKind.Invalid ? h.KindHint : DxilResourceKind.Texture2D;
            if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer or DxilResourceKind.TypedBuffer)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    $"DXIL texture operation cannot target dynamic buffer kind '{kind}'.");
            }
            EnsureDescriptorIndexingSupport(DxilResourceClass.Srv, kind, h.IsNonUniform);
            var (dim, arrayed, ms) = _types.MapImageDimension(kind, isStorage: false);
            sampledCompType = _types.MapComponentSpvType(h.CompHint);
            bool isComparison = h.IsDynamicHeap
                ? _comparisonHandleIds.Contains(handleValId)
                : (_ctx.ComparisonSrvSlots.Contains((h.Space, h.IsDynamicBinding ? h.BaseLowerBound : h.Slot))
                    || (h.RangeId != uint.MaxValue && _ctx.ComparisonSrvRanges.Contains((h.Space, h.RangeId))));
            uint depthFlag = isComparison ? 2u : 0u;
            uint imgType = _ctx.GetImageType(sampledCompType, dim, depth: depthFlag, arrayed, ms, sampled: 1u, format: SpirVImageFormat.Unknown);
            sampledImgTypeId = _ctx.GetSampledImageType(imgType);
            uint arrVarId = GetOrCreateDynamicImageArray(h, kind, sampledCompType, imgType, isStorage: false, isComparison: isComparison);
            uint descIdx = ComputeDynamicDescriptorIndex(h);
            uint ptrImg = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType), ptrImg, arrVarId, descIdx);
            if (h.IsNonUniform) _ctx.Decorate(ptrImg, SpirVDecoration.NonUniform);
            imgId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, imgType, imgId, ptrImg);
            if (h.IsNonUniform) _ctx.Decorate(imgId, SpirVDecoration.NonUniform);
            isNonUniform = h.IsNonUniform;
            return;
        }

        var srv = ResolveSrvHandle(handleValId);
        if (srv.IsBufferSsbo || srv.IsTypedBuffer)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL texture operation cannot target buffer SRV '{srv.Decl.Name}'.");
        }
        imgId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, srv.ImageTypeId, imgId, srv.VarId);
        sampledImgTypeId = srv.SampledImageTypeId;
        kind = srv.Decl.Kind;
        sampledCompType = srv.SampledCompType;
        isNonUniform = false;
    }

    internal void LoadSamplerHandle(int handleValId, out uint smpId, out bool isNonUniform)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Sampler)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL sampler operation references invalid handle %{handleValId}.");
        }

        if (h.IsDynamicHeap || h.IsDynamicBinding)
        {
            EnsureDescriptorIndexingSupport(DxilResourceClass.Sampler, DxilResourceKind.Sampler, h.IsNonUniform);
            uint arrVarId = GetOrCreateDynamicSamplerArray(h);
            uint descIdx = ComputeDynamicDescriptorIndex(h);
            uint ptrSmp = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.TPtrUnifSampler, ptrSmp, arrVarId, descIdx);
            if (h.IsNonUniform) _ctx.Decorate(ptrSmp, SpirVDecoration.NonUniform);
            smpId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TSampler, smpId, ptrSmp);
            if (h.IsNonUniform) _ctx.Decorate(smpId, SpirVDecoration.NonUniform);
            isNonUniform = h.IsNonUniform;
            return;
        }

        var samp = ResolveSamplerHandle(handleValId);
        smpId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TSampler, smpId, samp.VarId);
        isNonUniform = false;
    }

    internal void LoadStorageImageHandle(
        int handleValId,
        bool allowTypedBuffer,
        out uint imgId,
        out DxilResourceKind kind,
        out uint sampledCompType)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Uav)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL UAV image operation references invalid handle %{handleValId}.");
        }

        if (h.IsDynamicHeap || h.IsDynamicBinding)
        {
            kind = h.KindHint != DxilResourceKind.Invalid ? h.KindHint : DxilResourceKind.Texture2D;
            if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer || (!allowTypedBuffer && kind == DxilResourceKind.TypedBuffer))
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    $"DXIL UAV texture operation cannot target dynamic buffer kind '{kind}'.");
            }
            EnsureDescriptorIndexingSupport(DxilResourceClass.Uav, kind, h.IsNonUniform);
            sampledCompType = _types.MapComponentSpvType(h.CompHint);
            uint imgType;
            if (kind == DxilResourceKind.TypedBuffer)
            {
                _ctx.AddCapability(SpirVCapability.ImageBuffer);
                imgType = _ctx.GetImageType(sampledCompType, dim: SpirVDim.Buffer, depth: 0u, arrayed: 0u, ms: 0u, sampled: 2u, format: SpirVImageFormat.Unknown);
            }
            else
            {
                var (dim, arrayed, ms) = _types.MapImageDimension(kind, isStorage: true);
                imgType = _ctx.GetImageType(sampledCompType, dim, depth: 0u, arrayed, ms, sampled: 2u, format: SpirVImageFormat.Unknown);
            }
            uint arrVarId = GetOrCreateDynamicImageArray(h, kind, sampledCompType, imgType, isStorage: true);
            uint descIdx = ComputeDynamicDescriptorIndex(h);
            uint ptrImg = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType), ptrImg, arrVarId, descIdx);
            if (h.IsNonUniform) _ctx.Decorate(ptrImg, SpirVDecoration.NonUniform);
            imgId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, imgType, imgId, ptrImg);
            if (h.IsNonUniform) _ctx.Decorate(imgId, SpirVDecoration.NonUniform);
            return;
        }

        var uav = ResolveUavHandle(handleValId);
        if (uav.IsBufferSsbo || (!allowTypedBuffer && uav.IsTypedBuffer))
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL UAV texture operation cannot target buffer UAV '{uav.Decl.Name}'.");
        }
        imgId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, uav.ImageTypeId, imgId, uav.VarId);
        kind = uav.Decl.Kind;
        sampledCompType = uav.SampledCompType;
    }

    internal bool TryLoadTypedBufferHandle(int handleValId, out uint imgId, out uint sampledCompType, out bool isUav)
    {
        imgId = 0u;
        sampledCompType = _ctx.TFloat;
        isUav = false;
        if (!_ctx.Handles.TryGetValue(handleValId, out var h)) return false;

        if (h.IsDynamicHeap || h.IsDynamicBinding)
        {
            if (h.KindHint != DxilResourceKind.TypedBuffer) return false;
            if (!_ctx.Options.EnableTypedBuffers)
            {
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName,
                    "TypedBuffer",
                    "DXIL typed buffer (Buffer<T> / RWBuffer<T>) requires typed buffer translation support.");
            }
            isUav = h.ResourceClass == DxilResourceClass.Uav;
            EnsureDescriptorIndexingSupport(h.ResourceClass, DxilResourceKind.TypedBuffer, h.IsNonUniform);
            _ctx.AddCapability(isUav ? SpirVCapability.ImageBuffer : SpirVCapability.SampledBuffer);
            sampledCompType = _types.MapComponentSpvType(h.CompHint);
            uint imgType = _ctx.GetImageType(sampledCompType, dim: SpirVDim.Buffer, depth: 0u, arrayed: 0u, ms: 0u, sampled: isUav ? 2u : 1u, format: SpirVImageFormat.Unknown);
            uint arrVarId = GetOrCreateDynamicImageArray(h, DxilResourceKind.TypedBuffer, sampledCompType, imgType, isStorage: isUav);
            uint descIdx = ComputeDynamicDescriptorIndex(h);
            uint ptrImg = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType), ptrImg, arrVarId, descIdx);
            if (h.IsNonUniform) _ctx.Decorate(ptrImg, SpirVDecoration.NonUniform);
            imgId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, imgType, imgId, ptrImg);
            if (h.IsNonUniform) _ctx.Decorate(imgId, SpirVDecoration.NonUniform);
            return true;
        }

        if (h.ResourceClass == DxilResourceClass.Uav)
        {
            var uav = ResolveUavHandle(handleValId);
            if (!uav.IsTypedBuffer) return false;
            imgId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, uav.ImageTypeId, imgId, uav.VarId);
            sampledCompType = uav.SampledCompType;
            isUav = true;
            return true;
        }
        if (h.ResourceClass == DxilResourceClass.Srv)
        {
            var srv = ResolveSrvHandle(handleValId);
            if (!srv.IsTypedBuffer) return false;
            imgId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, srv.ImageTypeId, imgId, srv.VarId);
            sampledCompType = srv.SampledCompType;
            isUav = false;
            return true;
        }
        return false;
    }

    internal void ResolveSsboHandle(
        int handleValId,
        bool requireWritable,
        DxilResourceKind defaultKind,
        out uint ssboVarId,
        out uint structTypeId,
        out bool isDynamicArray,
        out uint descIdx,
        out bool isNonUniform,
        out DxilResourceKind kind,
        out uint strideBytes)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h))
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL buffer operation references invalid handle %{handleValId}.");
        }
        if (requireWritable && h.ResourceClass != DxilResourceClass.Uav)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL writable buffer operation requires a UAV handle (got {h.ResourceClass}).");
        }

        if (h.IsDynamicHeap || h.IsDynamicBinding)
        {
            kind = h.KindHint is DxilResourceKind.RawBuffer or DxilResourceKind.StructuredBuffer
                ? h.KindHint
                : defaultKind;
            strideBytes = kind == DxilResourceKind.RawBuffer ? 4u : Math.Max(4u, h.StrideBytesHint);
            bool nonWritable = !requireWritable && h.ResourceClass == DxilResourceClass.Srv;
            EnsureDescriptorIndexingSupport(h.ResourceClass, kind, h.IsNonUniform);
            (ssboVarId, structTypeId) = GetOrCreateDynamicSsboArray(h, nonWritable);
            isDynamicArray = true;
            descIdx = ComputeDynamicDescriptorIndex(h);
            isNonUniform = h.IsNonUniform;
            return;
        }

        isDynamicArray = false;
        descIdx = 0u;
        isNonUniform = false;
        structTypeId = 0u;
        if (h.ResourceClass == DxilResourceClass.Uav)
        {
            var u = ResolveUavHandle(handleValId);
            if (!u.IsBufferSsbo)
            {
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName,
                    "NonSsboUavBufferOp",
                    $"DXIL buffer/atomic op cannot target non-SSBO UAV '{u.Decl.Name}' ({u.Decl.Kind}).");
            }
            ssboVarId = u.VarId;
            kind = u.Decl.Kind;
            strideBytes = u.Decl.StrideBytes;
            return;
        }
        var s = ResolveSrvHandle(handleValId);
        if (!s.IsBufferSsbo)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "NonSsboSrvBufferOp",
                $"DXIL buffer op cannot target non-SSBO SRV '{s.Decl.Name}' ({s.Decl.Kind}).");
        }
        ssboVarId = s.VarId;
        kind = s.Decl.Kind;
        strideBytes = s.Decl.StrideBytes;
    }

    internal uint EmitSsboWordPointer(uint ssboVarId, bool isDynamicArray, uint descIdx, bool isNonUniform, uint wordIdx)
    {
        uint ptr = _ctx.AllocId();
        uint ptrType = _ctx.GetSsboUintPointerType();
        if (isDynamicArray)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, ptrType, ptr, ssboVarId, descIdx, _ctx.CInt0, wordIdx);
            if (isNonUniform) _ctx.Decorate(ptr, SpirVDecoration.NonUniform);
        }
        else
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, ptrType, ptr, ssboVarId, _ctx.CInt0, wordIdx);
        }
        return ptr;
    }

    internal SrvResource ResolveSrvHandle(int handleValId)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Srv)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL SRV operation references invalid handle %{handleValId}.");
        }
        if (_ctx.SrvBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
        if (_ctx.SrvByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
        throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"t{h.Slot} (space {h.Space})", "DXIL SRV");
    }

    internal UavResource ResolveUavHandle(int handleValId)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Uav)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL UAV operation references invalid handle %{handleValId}.");
        }
        if (_ctx.UavBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
        if (_ctx.UavByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
        throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"u{h.Slot} (space {h.Space})", "DXIL UAV");
    }

    private CbResource ResolveCbHandle(int handleValId)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.CBuffer)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL CBV operation references invalid handle %{handleValId}.");
        }
        if (_ctx.CbBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
        if (_ctx.CbByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
        throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"b{h.Slot} (space {h.Space})", "DXIL CBV");
    }

    private SamplerResource ResolveSamplerHandle(int handleValId)
    {
        if (!_ctx.Handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Sampler)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL sampler operation references invalid handle %{handleValId}.");
        }
        if (_ctx.SamplerBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
        if (_ctx.SamplerByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
        throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"s{h.Slot} (space {h.Space})", "DXIL sampler");
    }

    private bool IsDynamicallyIndexedBinding(DxilResourceClass cls, uint space, uint lowerBound, uint rangeSize)
    {
        if (!_ctx.Options.EnableDynamicDescriptorIndexing) return false;
        foreach (var h in _ctx.Handles.Values)
        {
            if (!h.IsDynamicBinding || h.ResourceClass != cls || h.Space != space) continue;
            if (h.BaseLowerBound == lowerBound || (rangeSize == uint.MaxValue && h.BaseLowerBound >= lowerBound))
            {
                return true;
            }
        }
        return false;
    }

    private void ValidateResourceRange(DxilResourceDecl decl)
    {
        ValidateRegisterSpace(decl.Space, decl.Name);
        if (decl.RangeSize == 0 || decl.RangeSize == uint.MaxValue)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "UnboundedDescriptorArray",
                $"DXIL unbounded descriptor array '{decl.Name}' is not supported.");
        }
        ulong rangeEnd = (ulong)decl.LowerBound + decl.RangeSize;
        if (rangeEnd > (ulong)SpirVDescriptorBindings.SlotsPerBank)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "RegisterSlotRange",
                $"DXIL resource '{decl.Name}' register range [{decl.LowerBound}..{rangeEnd}) exceeds supported Vulkan binding bank range [0, {SpirVDescriptorBindings.SlotsPerBank}).");
        }
    }

    private uint DeclareSsboVariable(uint set, uint binding, string name, bool nonWritable)
    {
        uint rtArr = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeRuntimeArray, rtArr, _ctx.TUint);
        _ctx.Decorate(rtArr, SpirVDecoration.ArrayStride, 4u);
        uint ssboStruct = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeStruct, ssboStruct, rtArr);
        _ctx.Decorate(ssboStruct, _ctx.SsboBlockDecoration);
        _ctx.MemberDecorate(ssboStruct, 0u, SpirVDecoration.Offset, 0u);
        if (nonWritable) _ctx.MemberDecorate(ssboStruct, 0u, SpirVDecoration.NonWritable);
        uint ptrSsbo = _ctx.GetPointerType(_ctx.SsboStorageClass, ssboStruct);
        uint varId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrSsbo, varId, _ctx.SsboStorageClass);
        _ctx.EmitName(varId, name);
        _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, set);
        _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
        return varId;
    }

    private void EnsureDescriptorIndexingSupport(DxilResourceClass cls, DxilResourceKind kind, bool nonUniform)
    {
        _ctx.AddExtension(SpirVConstants.ExtDescriptorIndexing);
        _ctx.AddCapability(SpirVCapability.RuntimeDescriptorArray);
        if (nonUniform)
        {
            _ctx.AddCapability(SpirVCapability.ShaderNonUniform);
        }

        switch (cls)
        {
            case DxilResourceClass.CBuffer:
                _ctx.AddCapability(SpirVCapability.UniformBufferArrayDynamicIndexing);
                if (nonUniform) _ctx.AddCapability(SpirVCapability.UniformBufferArrayNonUniformIndexing);
                break;
            case DxilResourceClass.Sampler:
                _ctx.AddCapability(SpirVCapability.SampledImageArrayDynamicIndexing);
                if (nonUniform) _ctx.AddCapability(SpirVCapability.SampledImageArrayNonUniformIndexing);
                break;
            case DxilResourceClass.Srv:
                if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer)
                {
                    _ctx.AddCapability(SpirVCapability.StorageBufferArrayDynamicIndexing);
                    if (nonUniform) _ctx.AddCapability(SpirVCapability.StorageBufferArrayNonUniformIndexing);
                }
                else if (kind == DxilResourceKind.TypedBuffer)
                {
                    _ctx.AddCapability(SpirVCapability.SampledBuffer);
                    _ctx.AddCapability(SpirVCapability.UniformTexelBufferArrayDynamicIndexing);
                    if (nonUniform) _ctx.AddCapability(SpirVCapability.UniformTexelBufferArrayNonUniformIndexing);
                }
                else
                {
                    _ctx.AddCapability(SpirVCapability.SampledImageArrayDynamicIndexing);
                    if (nonUniform) _ctx.AddCapability(SpirVCapability.SampledImageArrayNonUniformIndexing);
                }
                break;
            case DxilResourceClass.Uav:
                if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer)
                {
                    _ctx.AddCapability(SpirVCapability.StorageBufferArrayDynamicIndexing);
                    if (nonUniform) _ctx.AddCapability(SpirVCapability.StorageBufferArrayNonUniformIndexing);
                }
                else if (kind == DxilResourceKind.TypedBuffer)
                {
                    _ctx.AddCapability(SpirVCapability.ImageBuffer);
                    _ctx.AddCapability(SpirVCapability.StorageTexelBufferArrayDynamicIndexing);
                    if (nonUniform) _ctx.AddCapability(SpirVCapability.StorageTexelBufferArrayNonUniformIndexing);
                }
                else
                {
                    _ctx.AddCapability(SpirVCapability.StorageImageArrayDynamicIndexing);
                    if (nonUniform) _ctx.AddCapability(SpirVCapability.StorageImageArrayNonUniformIndexing);
                }
                break;
        }
    }

    private uint ComputeDynamicDescriptorIndex(ResolvedHandle h)
    {
        uint rawIdx = h.IndexValueId >= 0
            ? _ctx.CoerceScalar(_ctx.EvalValue(h.IndexValueId), SpvScalarKind.Uint)
            : _ctx.ConstU32(h.Slot);
        if (h.IsDynamicBinding && h.BaseLowerBound > 0)
        {
            uint sub = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ISub, _ctx.TUint, sub, rawIdx, _ctx.ConstU32(h.BaseLowerBound));
            rawIdx = sub;
        }
        if (h.IsNonUniform)
        {
            uint copy = _ctx.AllocId();
            // OpCopyObject ensures NonUniform never decorates a shared OpConstant.
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CopyObject, _ctx.TUint, copy, rawIdx);
            _ctx.Decorate(copy, SpirVDecoration.NonUniform);
            return copy;
        }
        return rawIdx;
    }

    private (uint Set, uint Binding) ComputeDynamicDescriptorBinding(
        ResolvedHandle h,
        DxilResourceKind kind,
        uint sampledCompType,
        bool isStorage,
        bool isComparison = false)
    {
        if (h.IsDynamicHeap)
        {
            uint heapSet = _ctx.DynamicHeapSetBase;
            if (h.IsSamplerHeap || h.ResourceClass == DxilResourceClass.Sampler)
            {
                return (heapSet + 1u, 0u);
            }
            uint compSlot = sampledCompType == _ctx.TInt ? 1u : (sampledCompType == _ctx.TUint ? 2u : 0u);
            if (h.ResourceClass == DxilResourceClass.CBuffer) return (heapSet, 0u);
            if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer)
            {
                return (heapSet, isStorage ? 2u : 1u);
            }
            uint baseOff = isStorage ? 128u : (isComparison ? 256u : 16u);
            return (heapSet, baseOff + (uint)kind * 4u + compSlot);
        }

        int bank = h.ResourceClass switch
        {
            DxilResourceClass.CBuffer => SpirVDescriptorBindings.CbvBank,
            DxilResourceClass.Srv => SpirVDescriptorBindings.SrvBank,
            DxilResourceClass.Sampler => SpirVDescriptorBindings.SamplerBank,
            DxilResourceClass.Uav => SpirVDescriptorBindings.UavBank,
            _ => SpirVDescriptorBindings.SrvBank
        };
        return (h.Space, (uint)SpirVDescriptorBindings.ComputeD3DRegisterBinding((int)_ctx.Reflection.Stage, bank, SafeSlotInt(h.BaseLowerBound, "DynamicHandle")));
    }

    private int SafeSlotInt(uint slot, string kind)
    {
        if (slot > int.MaxValue)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL {kind} register slot {slot} exceeds signed 32-bit range.");
        }
        return (int)slot;
    }

    private uint GetOrCreateDynamicImageArray(
        ResolvedHandle h,
        DxilResourceKind kind,
        uint sampledCompType,
        uint imgTypeId,
        bool isStorage,
        bool isComparison = false)
    {
        var (set, binding) = ComputeDynamicDescriptorBinding(h, kind, sampledCompType, isStorage, isComparison);
        var key = (set, binding, imgTypeId, isStorage);
        if (_ctx.DynamicImageArrays.TryGetValue(key, out uint varId)) return varId;

        uint rtArr = _ctx.GetRuntimeArrayType(imgTypeId);
        uint ptrRtArr = _ctx.GetPointerType(SpirVStorageClass.UniformConstant, rtArr);
        varId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrRtArr, varId, SpirVStorageClass.UniformConstant);
        string heapLabel = isStorage ? "heap_uav" : (isComparison ? "heap_srv_cmp" : "heap_srv");
        _ctx.EmitName(varId, h.IsDynamicHeap ? $"{heapLabel}_{kind}" : $"dyn_{(isStorage ? "u" : "t")}{h.BaseLowerBound}");
        _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, set);
        _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
        _ctx.DynamicImageArrays[key] = varId;
        return varId;
    }

    private uint GetOrCreateDynamicSamplerArray(ResolvedHandle h)
    {
        var (set, binding) = ComputeDynamicDescriptorBinding(h, DxilResourceKind.Sampler, 0u, isStorage: false);
        var key = (set, binding);
        if (_ctx.DynamicSamplerArrays.TryGetValue(key, out uint varId)) return varId;

        uint rtArr = _ctx.GetRuntimeArrayType(_ctx.TSampler);
        uint ptrRtArr = _ctx.GetPointerType(SpirVStorageClass.UniformConstant, rtArr);
        varId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrRtArr, varId, SpirVStorageClass.UniformConstant);
        _ctx.EmitName(varId, h.IsDynamicHeap ? "heap_samplers" : $"dyn_s{h.BaseLowerBound}");
        _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, set);
        _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
        _ctx.DynamicSamplerArrays[key] = varId;
        return varId;
    }

    private (uint VarId, uint StructTypeId) GetOrCreateDynamicSsboArray(ResolvedHandle h, bool nonWritable)
    {
        var (set, binding) = ComputeDynamicDescriptorBinding(h, DxilResourceKind.StructuredBuffer, _ctx.TUint, isStorage: !nonWritable);
        var key = (set, binding, nonWritable);
        if (_ctx.DynamicSsboArrays.TryGetValue(key, out var cached)) return cached;

        uint innerRtArr = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeRuntimeArray, innerRtArr, _ctx.TUint);
        _ctx.Decorate(innerRtArr, SpirVDecoration.ArrayStride, 4u);
        uint ssboStruct = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeStruct, ssboStruct, innerRtArr);
        _ctx.Decorate(ssboStruct, _ctx.SsboBlockDecoration);
        _ctx.MemberDecorate(ssboStruct, 0u, SpirVDecoration.Offset, 0u);
        if (nonWritable) _ctx.MemberDecorate(ssboStruct, 0u, SpirVDecoration.NonWritable);

        uint outerRtArr = _ctx.GetRuntimeArrayType(ssboStruct);
        uint ptrOuter = _ctx.GetPointerType(_ctx.SsboStorageClass, outerRtArr);
        uint varId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrOuter, varId, _ctx.SsboStorageClass);
        _ctx.EmitName(varId, h.IsDynamicHeap ? (nonWritable ? "heap_srv_buf" : "heap_uav_buf") : $"dyn_{(nonWritable ? "t" : "u")}{h.BaseLowerBound}_buf");
        _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, set);
        _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
        var created = (varId, ssboStruct);
        _ctx.DynamicSsboArrays[key] = created;
        return created;
    }

    private (uint VarId, uint StructTypeId) GetOrCreateDynamicUboArray(ResolvedHandle h)
    {
        var (set, binding) = ComputeDynamicDescriptorBinding(h, DxilResourceKind.CBuffer, 0u, isStorage: false);
        var key = (set, binding);
        if (_ctx.DynamicUboArrays.TryGetValue(key, out var cached)) return cached;

        ulong vec4CountU = h.SizeBytesHint > 0 ? Math.Max(1UL, ((ulong)h.SizeBytesHint + 15UL) / 16UL) : 4096UL;
        if (vec4CountU > 16_777_216UL)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL dynamic constant buffer vec4 count {vec4CountU} exceeds safety bound.");
        }
        uint vec4Count = (uint)vec4CountU;
        uint arrType = _ctx.GetArrayType(_ctx.TVec4, vec4Count, arrayStride: 16u);
        uint uboStruct = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeStruct, uboStruct, arrType);
        _ctx.Decorate(uboStruct, SpirVDecoration.Block);
        _ctx.MemberDecorate(uboStruct, 0u, SpirVDecoration.Offset, 0u);

        uint outerRtArr = _ctx.GetRuntimeArrayType(uboStruct);
        uint ptrOuter = _ctx.GetPointerType(SpirVStorageClass.Uniform, outerRtArr);
        uint varId = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrOuter, varId, SpirVStorageClass.Uniform);
        _ctx.EmitName(varId, h.IsDynamicHeap ? "heap_cbv" : $"dyn_cb{h.BaseLowerBound}");
        _ctx.Decorate(varId, SpirVDecoration.DescriptorSet, set);
        _ctx.Decorate(varId, SpirVDecoration.Binding, binding);
        var created = (varId, uboStruct);
        _ctx.DynamicUboArrays[key] = created;
        return created;
    }

    private DxilResourceDecl FindResourceByRangeId(DxilResourceClass cls, uint rangeId)
    {
        var list = cls switch
        {
            DxilResourceClass.Srv => _ctx.Reflection.ShaderResourceViews,
            DxilResourceClass.Uav => _ctx.Reflection.UnorderedAccessViews,
            DxilResourceClass.CBuffer => _ctx.Reflection.ConstantBuffers,
            DxilResourceClass.Sampler => _ctx.Reflection.Samplers,
            _ => throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, $"Invalid DXIL resource class {cls}.")
        };
        foreach (var d in list)
        {
            if (d.RangeId == rangeId) return d;
        }
        throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"{cls}[rangeId={rangeId}]", "DXIL resource table");
    }

    private DxilResourceDecl? TryFindResourceBySlot(DxilResourceClass cls, uint space, uint slot)
    {
        var list = cls switch
        {
            DxilResourceClass.Srv => _ctx.Reflection.ShaderResourceViews,
            DxilResourceClass.Uav => _ctx.Reflection.UnorderedAccessViews,
            DxilResourceClass.CBuffer => _ctx.Reflection.ConstantBuffers,
            DxilResourceClass.Sampler => _ctx.Reflection.Samplers,
            _ => []
        };
        foreach (var d in list)
        {
            if (d.Space == space && slot >= d.LowerBound && (d.RangeSize == uint.MaxValue || slot < (ulong)d.LowerBound + d.RangeSize)) return d;
        }
        return null;
    }

    private void ParseResBindConstant(int valId, out uint lower, out uint upper, out uint space, out DxilResourceClass cls)
    {
        lower = upper = space = 0;
        cls = DxilResourceClass.Srv;
        if ((uint)valId >= (uint)_ctx.Entry.LocalValues.Count)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL ResBind value ID {valId} out of range [0, {_ctx.Entry.LocalValues.Count}).");
        }
        var v = _ctx.Entry.LocalValues[valId];
        if (v.Kind is LlvmValueKind.ConstantNull or LlvmValueKind.ConstantUndef) return;
        if (v is LlvmConstantAggregate agg && agg.ElementValueIds.Length >= 4)
        {
            lower = (uint)_ctx.GetConstantInt32(agg.ElementValueIds[0]);
            upper = (uint)_ctx.GetConstantInt32(agg.ElementValueIds[1]);
            space = (uint)_ctx.GetConstantInt32(agg.ElementValueIds[2]);
            cls = (DxilResourceClass)_ctx.GetConstantInt32(agg.ElementValueIds[3]);
            return;
        }
        throw SpirVTranslationDiagnostics.InvalidBytecode(
            _ctx.StageName,
            $"Expected constant ResBind aggregate for createHandleFromBinding, got {v.Kind}.");
    }

    private void ParseResourcePropertiesConstant(int valId, out uint prop0, out uint prop1)
    {
        prop0 = prop1 = 0;
        if ((uint)valId >= (uint)_ctx.Entry.LocalValues.Count)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL ResourceProperties value ID {valId} out of range [0, {_ctx.Entry.LocalValues.Count}).");
        }
        var v = _ctx.Entry.LocalValues[valId];
        if (v is LlvmConstantAggregate agg && agg.ElementValueIds.Length >= 2)
        {
            prop0 = (uint)_ctx.GetConstantInt32(agg.ElementValueIds[0]);
            prop1 = (uint)_ctx.GetConstantInt32(agg.ElementValueIds[1]);
        }
    }
}
