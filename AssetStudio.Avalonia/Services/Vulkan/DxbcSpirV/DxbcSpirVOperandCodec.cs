using System;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Loads, swizzles, modifies, bitcasts, and write-mask stores DXBC operands onto SPIR-V values.
/// </summary>
internal sealed class DxbcSpirVOperandCodec(DxbcSpirVTranslationContext ctx)
{
    private readonly DxbcSpirVTranslationContext _ctx = ctx;

    internal uint Bitcast(uint targetType, uint srcId)
    {
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, targetType, id, srcId);
        return id;
    }

    internal uint LoadRawVec4(DxbcOperand op)
    {
        var body = _ctx.FuncBody;
        switch (op.Type)
        {
            case DxbcOperandType.Temp:
            {
                int idx = (int)op.Indices[0].Immediate;
                uint id = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec4, id, _ctx.TempVars[idx]);
                return id;
            }
            case DxbcOperandType.IndexableTemp:
            {
                int bank = (int)op.Indices[0].Immediate;
                if (!_ctx.IndexableTemps.TryGetValue(bank, out var info))
                {
                    throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"x{bank}", "DXBC indexable temp load");
                }
                uint elemIdx = EvalIndexUint(op.Indices[1]);
                uint ptr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, info.ElemPtrType, ptr, info.VarId, elemIdx);
                uint val = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec4, val, ptr);
                return val;
            }
            case DxbcOperandType.Immediate32:
            {
                if (op.ImmediateValues.Length == 1)
                {
                    uint c = _ctx.ConstF32Bits(op.ImmediateValues[0]);
                    uint id = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, id, c, c, c, c);
                    return id;
                }
                uint c0 = _ctx.ConstF32Bits(op.ImmediateValues.Length > 0 ? op.ImmediateValues[0] : 0u);
                uint c1 = _ctx.ConstF32Bits(op.ImmediateValues.Length > 1 ? op.ImmediateValues[1] : 0u);
                uint c2 = _ctx.ConstF32Bits(op.ImmediateValues.Length > 2 ? op.ImmediateValues[2] : 0u);
                uint c3 = _ctx.ConstF32Bits(op.ImmediateValues.Length > 3 ? op.ImmediateValues[3] : 0u);
                uint vid = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, vid, c0, c1, c2, c3);
                return vid;
            }
            case DxbcOperandType.ConstantBuffer:
            {
                int slot = (int)op.Indices[0].Immediate;
                if (_ctx.FallbackMdi != null && _ctx.FallbackMdi.TryLoadConstantBufferVec4(_ctx, this, slot, op.Indices[1], out uint mdiVec4))
                {
                    return mdiVec4;
                }
                if (!_ctx.CbVars.TryGetValue(slot, out var cb))
                {
                    throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"cb{slot}", "DXBC constant buffer load");
                }
                uint cbElemIdx = EvalIndexUint(op.Indices[1]);
                uint ptr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrUnifVec4, ptr, cb.VarId, _ctx.CInt0, cbElemIdx);
                uint val = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec4, val, ptr);
                return val;
            }
            case DxbcOperandType.ImmediateConstantBuffer:
            {
                if (_ctx.IcbVar == 0)
                {
                    throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, "icb", "DXBC immediate constant buffer load");
                }
                uint elemIdx = EvalIndexUint(op.Indices[0]);
                uint ptr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrPrivVec4, ptr, _ctx.IcbVar, elemIdx);
                uint val = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec4, val, ptr);
                return val;
            }
            case DxbcOperandType.Input:
            {
                if (op.Indices.Length >= 2)
                {
                    uint vtxIdx = EvalIndexUint(op.Indices[0]);
                    uint reg2d = op.Indices[1].Immediate;
                    return LoadIndexedInputRegister(vtxIdx, reg2d);
                }
                uint reg = op.Indices[0].Immediate;
                return LoadInputRegister(reg);
            }
            case DxbcOperandType.InputControlPoint:
            {
                uint cpIdx = EvalIndexUint(op.Indices[0]);
                uint reg = op.Indices[1].Immediate;
                return LoadIndexedInputRegister(cpIdx, reg);
            }
            case DxbcOperandType.OutputControlPoint:
            {
                uint cpIdx = EvalIndexUint(op.Indices[0]);
                uint reg = op.Indices[1].Immediate;
                if (_ctx.HsOutPerVertexArrayVar != 0 && reg == _ctx.HsOutPositionReg)
                {
                    uint ptr = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Output, _ctx.TVec4), ptr, _ctx.HsOutPerVertexArrayVar, cpIdx, _ctx.CInt0);
                    uint v = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec4, v, ptr);
                    return v;
                }
                if (_ctx.OutputRegs.TryGetValue(reg, out var outInfo))
                {
                    uint elemType = outInfo.CompType switch
                    {
                        DxbcComponentType.UInt32 => _ctx.TUvec4,
                        DxbcComponentType.SInt32 => _ctx.TIvec4,
                        _ => _ctx.TVec4
                    };
                    uint ptr = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Output, elemType), ptr, outInfo.GlobalVarId, cpIdx);
                    uint v = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.Load, elemType, v, ptr);
                    return elemType == _ctx.TVec4 ? v : Bitcast(_ctx.TVec4, v);
                }
                return _ctx.CVec4Zero;
            }
            case DxbcOperandType.InputPatchConstant:
            {
                uint reg = op.Indices[0].Immediate;
                bool hasTf0 = _ctx.PatchInputTessFactorMap.TryGetValue((reg, 0u), out var tf0);
                bool hasTf1 = _ctx.PatchInputTessFactorMap.TryGetValue((reg, 1u), out var tf1);
                bool hasTf2 = _ctx.PatchInputTessFactorMap.TryGetValue((reg, 2u), out var tf2);
                bool hasTf3 = _ctx.PatchInputTessFactorMap.TryGetValue((reg, 3u), out var tf3);
                if (hasTf0 || hasTf1 || hasTf2 || hasTf3)
                {
                    uint ptrFloatIn = _ctx.GetPointerType(SpirVStorageClass.Input, _ctx.TFloat);
                    Span<uint> lanes = stackalloc uint[4];
                    for (uint c = 0; c < 4; c++)
                    {
                        bool has = c switch { 0 => hasTf0, 1 => hasTf1, 2 => hasTf2, _ => hasTf3 };
                        if (!has)
                        {
                            lanes[(int)c] = _ctx.CFloat0;
                            continue;
                        }
                        var tf = c switch { 0 => tf0, 1 => tf1, 2 => tf2, _ => tf3 };
                        uint arrVar = tf.IsOuter ? _ctx.TessLevelOuterInVar : _ctx.TessLevelInnerInVar;
                        uint ptr = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, ptrFloatIn, ptr, arrVar, _ctx.ConstU32(tf.Index));
                        uint f = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TFloat, f, ptr);
                        lanes[(int)c] = f;
                    }
                    uint id = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, id, lanes[0], lanes[1], lanes[2], lanes[3]);
                    return id;
                }
                if (_ctx.PatchInputRegs.TryGetValue(reg, out var pcInfo))
                {
                    uint loadType = pcInfo.CompType switch
                    {
                        DxbcComponentType.UInt32 => _ctx.TUvec4,
                        DxbcComponentType.SInt32 => _ctx.TIvec4,
                        _ => _ctx.TVec4
                    };
                    uint v = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.Load, loadType, v, pcInfo.VarId);
                    return loadType == _ctx.TVec4 ? v : Bitcast(_ctx.TVec4, v);
                }
                return _ctx.CVec4Zero;
            }
            case DxbcOperandType.InputDomainPoint:
            {
                uint v3 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec3, v3, _ctx.DsTessCoordVar);
                uint x = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, x, v3, 0u);
                uint y = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, y, v3, 1u);
                uint z = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, z, v3, 2u);
                uint id = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, id, x, y, z, _ctx.CFloat0);
                return id;
            }
            case DxbcOperandType.OutputControlPointId:
            case DxbcOperandType.InputGsInstanceId:
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, _ctx.HsInvocationIdVar);
                return PlaceScalarUintAtComponent(v, 0u);
            }
            case DxbcOperandType.InputCoverageMask:
            {
                if (_ctx.PsCoverageInVar == 0)
                {
                    uint arr = _ctx.GetArrayType(_ctx.TUint, 1u);
                    _ctx.PsCoverageInVar = DxbcSpirVStageIoEmitter.DeclareBuiltInInput(_ctx, arr, SpirVBuiltIn.SampleMask);
                }
                uint ptr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Input, _ctx.TUint), ptr, _ctx.PsCoverageInVar, _ctx.CInt0);
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, ptr);
                return PlaceScalarUintAtComponent(v, 0u);
            }
            case DxbcOperandType.InputPrimitiveId:
            {
                uint primVar = _ctx.StagePrimIdVar != 0 ? _ctx.StagePrimIdVar : _ctx.PsPrimIdVar;
                if (primVar == 0)
                {
                    if (_ctx.Program.Stage == DxbcShaderStage.Pixel)
                    {
                        if (!_ctx.Profile.SupportsGeometryShader)
                        {
                            throw SpirVTranslationDiagnostics.CapabilityRequired(
                                _ctx.StageName,
                                "geometryShader",
                                "Vulkan device does not support geometryShader required for fragment shader SV_PrimitiveID.");
                        }
                        _ctx.AddCapability(SpirVCapability.Geometry);
                    }
                    primVar = DxbcSpirVStageIoEmitter.DeclareBuiltInInput(_ctx, _ctx.TUint, SpirVBuiltIn.PrimitiveId);
                    if (_ctx.Program.Stage == DxbcShaderStage.Pixel)
                    {
                        _ctx.Decorate(primVar, SpirVDecoration.Flat);
                        _ctx.PsPrimIdVar = primVar;
                    }
                    else
                    {
                        _ctx.StagePrimIdVar = primVar;
                    }
                }
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, primVar);
                return PlaceScalarUintAtComponent(v, _ctx.Program.Stage == DxbcShaderStage.Pixel ? _ctx.PsPrimIdComp : 0u);
            }
            case DxbcOperandType.InputForkInstanceId:
            case DxbcOperandType.InputJoinInstanceId:
            {
                return _ctx.CVec4Zero;
            }
            case DxbcOperandType.InputThreadId:
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUvec3, v, _ctx.CsGlobalIdVar);
                return PackUvec3AsFloat4(v);
            }
            case DxbcOperandType.InputThreadGroupId:
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUvec3, v, _ctx.CsWorkgroupIdVar);
                return PackUvec3AsFloat4(v);
            }
            case DxbcOperandType.InputThreadIdInGroup:
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUvec3, v, _ctx.CsLocalIdVar);
                return PackUvec3AsFloat4(v);
            }
            case DxbcOperandType.InputThreadIdInGroupFlattened:
            {
                uint s = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, s, _ctx.CsLocalIndexVar);
                uint sf = Bitcast(_ctx.TFloat, s);
                uint id = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, id, sf, sf, sf, sf);
                return id;
            }
            default:
                throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"DXBC source operand type {op.Type}");
        }
    }

    internal uint LoadIndexedInput(DxbcSpirVInputRegInfo info, uint idxId)
    {
        uint loadType = info.CompType switch
        {
            DxbcComponentType.UInt32 => _ctx.TUvec4,
            DxbcComponentType.SInt32 => _ctx.TIvec4,
            _ => _ctx.TVec4
        };
        uint ptr = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Input, loadType), ptr, info.VarId, idxId);
        uint v = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, loadType, v, ptr);
        return loadType == _ctx.TVec4 ? v : Bitcast(_ctx.TVec4, v);
    }

    internal uint ApplySwizzle(uint vec4Id, DxbcOperand op)
    {
        if (op.SelectionMode == DxbcOperandSelectionMode.Select1)
        {
            uint c = op.SwizzleX;
            uint id = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TVec4, id, vec4Id, vec4Id, c, c, c, c);
            return id;
        }
        if (op.SwizzleX == 0 && op.SwizzleY == 1 && op.SwizzleZ == 2 && op.SwizzleW == 3)
        {
            return vec4Id;
        }
        uint shuf = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TVec4, shuf, vec4Id, vec4Id, op.SwizzleX, op.SwizzleY, op.SwizzleZ, op.SwizzleW);
        return shuf;
    }

    internal uint LoadFloat4(DxbcOperand op)
    {
        uint v = ApplySwizzle(LoadRawVec4(op), op);
        if (op.Absolute)
        {
            uint absId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec4, absId, _ctx.GlslExtId, SpirVGlslStd450Op.FAbs, v);
            v = absId;
        }
        if (op.Negate)
        {
            uint negId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.FNegate, _ctx.TVec4, negId, v);
            v = negId;
        }
        return v;
    }

    internal uint LoadUint4(DxbcOperand op)
    {
        uint v = Bitcast(_ctx.TUvec4, ApplySwizzle(LoadRawVec4(op), op));
        if (op.Negate)
        {
            uint iv = Bitcast(_ctx.TIvec4, v);
            uint neg = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SNegate, _ctx.TIvec4, neg, iv);
            v = Bitcast(_ctx.TUvec4, neg);
        }
        return v;
    }

    internal uint LoadInt4(DxbcOperand op)
    {
        uint v = Bitcast(_ctx.TIvec4, ApplySwizzle(LoadRawVec4(op), op));
        if (op.Absolute)
        {
            uint absId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TIvec4, absId, _ctx.GlslExtId, SpirVGlslStd450Op.SAbs, v);
            v = absId;
        }
        if (op.Negate)
        {
            uint neg = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SNegate, _ctx.TIvec4, neg, v);
            v = neg;
        }
        return v;
    }

    internal uint LoadScalarUint(DxbcOperand op)
    {
        uint uv4 = LoadUint4(op);
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TUint, id, uv4, 0u);
        return id;
    }

    internal uint LoadScalarInt(DxbcOperand op)
    {
        uint iv4 = LoadInt4(op);
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TInt, id, iv4, 0u);
        return id;
    }

    internal uint EvalIndexUint(DxbcOperandIndex idx)
    {
        if (!idx.IsRelative || idx.Relative == null)
        {
            return _ctx.ConstU32(idx.Immediate);
        }
        uint rel = LoadScalarUint(idx.Relative);
        if (idx.Immediate == 0) return rel;
        uint sum = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IAdd, _ctx.TUint, sum, rel, _ctx.ConstU32(idx.Immediate));
        return sum;
    }

    internal void StoreFloat4(DxbcOperand dst, uint valVec4, bool saturate)
    {
        if (dst.Type == DxbcOperandType.Null)
        {
            return;
        }
        if (saturate)
        {
            uint clamped = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec4, clamped, _ctx.GlslExtId, 81u, valVec4, _ctx.CVec4Zero, _ctx.CVec4One);
            valVec4 = clamped;
        }

        if (dst.Type is DxbcOperandType.OutputDepth or DxbcOperandType.OutputDepthGreaterEqual or DxbcOperandType.OutputDepthLessEqual)
        {
            uint s = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, s, valVec4, 0u);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, _ctx.PsDepthVar, s);
            return;
        }
        if (dst.Type == DxbcOperandType.OutputCoverageMask && _ctx.PsCoverageOutShadowVar != 0)
        {
            StoreMaskedVec4(_ctx.PsCoverageOutShadowVar, _ctx.TVec4, valVec4, 0x1);
            return;
        }

        byte mask = dst.WriteMask == 0 ? (byte)0xF : dst.WriteMask;
        if (dst.Type == DxbcOperandType.Temp)
        {
            StoreMaskedVec4(_ctx.TempVars[(int)dst.Indices[0].Immediate], _ctx.TVec4, valVec4, mask);
            return;
        }
        if (dst.Type == DxbcOperandType.IndexableTemp)
        {
            int bank = (int)dst.Indices[0].Immediate;
            if (!_ctx.IndexableTemps.TryGetValue(bank, out var info))
            {
                throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"x{bank}", "DXBC indexable temp store");
            }
            uint elemIdx = EvalIndexUint(dst.Indices[1]);
            uint ptr = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, info.ElemPtrType, ptr, info.VarId, elemIdx);
            StoreMaskedVec4(ptr, _ctx.TVec4, valVec4, mask);
            return;
        }
        if (dst.Type == DxbcOperandType.Output)
        {
            uint reg = dst.Indices[0].Immediate;
            if (_ctx.Program.Stage == DxbcShaderStage.Hull)
            {
                if (_ctx.InHullPatchConstantPhase)
                {
                    bool wroteTessFactor = false;
                    for (uint c = 0; c < 4; c++)
                    {
                        if ((mask & (1 << (int)c)) == 0) continue;
                        if (_ctx.HsPatchOutputTessFactorMap.TryGetValue((reg, c), out var tf))
                        {
                            uint arrVar = tf.IsOuter ? _ctx.TessLevelOuterOutVar : _ctx.TessLevelInnerOutVar;
                            uint sc = _ctx.AllocId();
                            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, sc, valVec4, c);
                            uint ptr = _ctx.AllocId();
                            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Output, _ctx.TFloat), ptr, arrVar, _ctx.ConstU32(tf.Index));
                            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, ptr, sc);
                            wroteTessFactor = true;
                        }
                    }
                    if (wroteTessFactor)
                    {
                        return;
                    }
                    if (_ctx.HsPatchOutputRegs.TryGetValue(reg, out var pcOut))
                    {
                        StoreMaskedVec4(pcOut.ShadowVarId, _ctx.TVec4, valVec4, mask);
                    }
                    return;
                }
                if (reg == _ctx.HsOutPositionReg && _ctx.VsPositionShadowVar != 0)
                {
                    StoreMaskedVec4(_ctx.VsPositionShadowVar, _ctx.TVec4, valVec4, mask);
                    return;
                }
                if (_ctx.OutputRegs.TryGetValue(reg, out var hsOut))
                {
                    StoreMaskedVec4(hsOut.ShadowVarId, _ctx.TVec4, valVec4, mask);
                }
                return;
            }
            if (_ctx.Program.Stage is DxbcShaderStage.Vertex or DxbcShaderStage.Geometry or DxbcShaderStage.Domain)
            {
                if (reg == _ctx.VsPositionReg && _ctx.VsPositionShadowVar != 0)
                {
                    StoreMaskedVec4(_ctx.VsPositionShadowVar, _ctx.TVec4, valVec4, mask);
                    return;
                }
                if (reg == _ctx.OutLayerReg && _ctx.OutLayerShadowVar != 0)
                {
                    StoreMaskedVec4(_ctx.OutLayerShadowVar, _ctx.TVec4, valVec4, mask);
                    return;
                }
                if (reg == _ctx.OutViewportReg && _ctx.OutViewportShadowVar != 0)
                {
                    StoreMaskedVec4(_ctx.OutViewportShadowVar, _ctx.TVec4, valVec4, mask);
                    return;
                }
                if (_ctx.ClipDistOutRegs.TryGetValue(reg, out var clipInfo))
                {
                    StoreMaskedVec4(clipInfo.ShadowVarId, _ctx.TVec4, valVec4, mask);
                    return;
                }
                if (_ctx.CullDistOutRegs.TryGetValue(reg, out var cullInfo))
                {
                    StoreMaskedVec4(cullInfo.ShadowVarId, _ctx.TVec4, valVec4, mask);
                    return;
                }
            }
            if (_ctx.OutputRegs.TryGetValue(reg, out var outInfo))
            {
                StoreMaskedVec4(outInfo.ShadowVarId, _ctx.TVec4, valVec4, mask);
                return;
            }
            return;
        }

        throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"DXBC destination operand type {dst.Type}");
    }

    internal void StoreUint4(DxbcOperand dst, uint uvec4Val) =>
        StoreFloat4(dst, Bitcast(_ctx.TVec4, uvec4Val), saturate: false);

    internal void StoreInt4(DxbcOperand dst, uint ivec4Val) =>
        StoreFloat4(dst, Bitcast(_ctx.TVec4, ivec4Val), saturate: false);

    internal uint ExtractScalar(uint vec4Id, uint c)
    {
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, id, vec4Id, c);
        return id;
    }

    internal uint ShuffleVec2(uint vec4Id)
    {
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TVec2, id, vec4Id, vec4Id, 0u, 1u);
        return id;
    }

    internal uint ShuffleVec3(uint vec4Id)
    {
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TVec3, id, vec4Id, vec4Id, 0u, 1u, 2u);
        return id;
    }

    internal uint ExtractInt(uint ivec4Id, uint c)
    {
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TInt, id, ivec4Id, c);
        return id;
    }

    internal uint ShuffleIvec2(uint ivec4Id)
    {
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TIvec2, id, ivec4Id, ivec4Id, 0u, 1u);
        return id;
    }

    internal uint ShuffleIvec3(uint ivec4Id)
    {
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TIvec3, id, ivec4Id, ivec4Id, 0u, 1u, 2u);
        return id;
    }

    internal uint GetImageVec4Type(DxbcReturnType retType) => retType switch
    {
        DxbcReturnType.UInt => _ctx.TUvec4,
        DxbcReturnType.SInt => _ctx.TIvec4,
        _ => _ctx.TVec4
    };

    internal uint NormalizeImageResultToFloat4(uint valId, DxbcReturnType retType) =>
        retType is DxbcReturnType.UInt or DxbcReturnType.SInt ? Bitcast(_ctx.TVec4, valId) : valId;

    internal uint ConvertFloat4ToImageValue(uint float4Id, DxbcReturnType retType) => retType switch
    {
        DxbcReturnType.UInt => Bitcast(_ctx.TUvec4, float4Id),
        DxbcReturnType.SInt => Bitcast(_ctx.TIvec4, float4Id),
        _ => float4Id
    };

    private uint PackUvec3AsFloat4(uint uvec3Id)
    {
        var body = _ctx.FuncBody;
        uint x = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, x, uvec3Id, 0u);
        uint y = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, y, uvec3Id, 1u);
        uint z = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, z, uvec3Id, 2u);
        uint uv4 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uv4, x, y, z, _ctx.CUint0);
        return Bitcast(_ctx.TVec4, uv4);
    }

    private uint LoadIndexedInputRegister(uint idxId, uint reg)
    {
        if (_ctx.InPerVertexArrayVar != 0 && reg == _ctx.InPositionReg)
        {
            uint ptr = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Input, _ctx.TVec4), ptr, _ctx.InPerVertexArrayVar, idxId, _ctx.CInt0);
            uint v = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TVec4, v, ptr);
            return v;
        }
        if (_ctx.IndexedInputRegs.TryGetValue(reg, out var info))
        {
            return LoadIndexedInput(info, idxId);
        }
        return _ctx.CVec4Zero;
    }

    private uint LoadInputRegister(uint reg)
    {
        var body = _ctx.FuncBody;
        if (_ctx.Program.Stage == DxbcShaderStage.Vertex)
        {
            if (reg == _ctx.VsVertexIndexReg && _ctx.VsVertexIndexVar != 0)
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, _ctx.VsVertexIndexVar);
                return PlaceScalarUintAtComponent(v, _ctx.VsVertexIndexComp);
            }
            if (reg == _ctx.VsInstanceIndexReg && _ctx.VsInstanceIndexVar != 0)
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, _ctx.VsInstanceIndexVar);
                return PlaceScalarUintAtComponent(v, _ctx.VsInstanceIndexComp);
            }
        }
        else if (_ctx.Program.Stage == DxbcShaderStage.Pixel)
        {
            if (reg == _ctx.PsFragCoordReg && _ctx.PsFragCoordVar != 0)
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec4, v, _ctx.PsFragCoordVar);
                return v;
            }
            if (reg == _ctx.PsFrontFacingReg && _ctx.PsFrontFacingVar != 0)
            {
                uint b = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TBool, b, _ctx.PsFrontFacingVar);
                uint u = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUint, u, b, _ctx.CUintAllOnes, _ctx.CUint0);
                return PlaceScalarUintAtComponent(u, _ctx.PsFrontFacingComp);
            }
            if (reg == _ctx.PsSampleIdReg && _ctx.PsSampleIdVar != 0)
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, _ctx.PsSampleIdVar);
                return PlaceScalarUintAtComponent(v, _ctx.PsSampleIdComp);
            }
            if (reg == _ctx.PsPrimIdReg && _ctx.PsPrimIdVar != 0)
            {
                uint v = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, _ctx.PsPrimIdVar);
                return PlaceScalarUintAtComponent(v, _ctx.PsPrimIdComp);
            }
        }

        if (_ctx.InputRegs.TryGetValue(reg, out var info))
        {
            uint loadType = info.CompType switch
            {
                DxbcComponentType.UInt32 => _ctx.TUvec4,
                DxbcComponentType.SInt32 => _ctx.TIvec4,
                _ => _ctx.TVec4
            };
            uint v = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Load, loadType, v, info.VarId);
            return loadType == _ctx.TVec4 ? v : Bitcast(_ctx.TVec4, v);
        }

        throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"v{reg}", $"DXBC {_ctx.Program.Stage} shader input read");
    }

    private uint PlaceScalarUintAtComponent(uint uintVal, uint comp)
    {
        uint f = Bitcast(_ctx.TFloat, uintVal);
        uint c0 = comp == 0 ? f : _ctx.CFloat0;
        uint c1 = comp == 1 ? f : _ctx.CFloat0;
        uint c2 = comp == 2 ? f : _ctx.CFloat0;
        uint c3 = comp == 3 ? f : _ctx.CFloat0;
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec4, id, c0, c1, c2, c3);
        return id;
    }

    private void StoreMaskedVec4(uint ptrVar, uint vecType, uint newVal, byte mask)
    {
        if ((mask & 0xF) == 0xF)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, ptrVar, newVal);
            return;
        }
        uint oldVal = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, vecType, oldVal, ptrVar);
        uint c0 = (mask & 1) != 0 ? 4u : 0u;
        uint c1 = (mask & 2) != 0 ? 5u : 1u;
        uint c2 = (mask & 4) != 0 ? 6u : 2u;
        uint c3 = (mask & 8) != 0 ? 7u : 3u;
        uint merged = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, vecType, merged, oldVal, newVal, c0, c1, c2, c3);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, ptrVar, merged);
    }
}
