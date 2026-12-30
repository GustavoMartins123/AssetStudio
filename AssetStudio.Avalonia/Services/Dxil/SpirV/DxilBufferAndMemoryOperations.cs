using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Lowers DXIL constant buffer loads (58, 59), TypedBuffer / RawBuffer / StructuredBuffer loads,
/// stores, and length queries (68, 69, 72, 139, 140), plus Workgroup/Function pointer GEP, Load,
/// and Store instructions to SPIR-V.
/// </summary>
internal sealed class DxilBufferAndMemoryOperations
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilTypeResolver _types;
    private readonly DxilResourceBindingPlanner _resources;

    internal DxilBufferAndMemoryOperations(
        DxilTranslationContext ctx,
        DxilTypeResolver types,
        DxilResourceBindingPlanner resources)
    {
        _ctx = ctx;
        _types = types;
        _resources = resources;
    }

    internal SpvVal EmitCBufferLoadLegacy(LlvmInstruction inst, LlvmType retTy)
    {
        if (retTy.Kind != LlvmTypeKind.Struct || retTy.MemberTypeIds.Length != 4)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "CBufferLoadLegacyReturnType",
                $"DXIL cbufferLoadLegacy return type ({retTy.Kind} with {retTy.MemberTypeIds.Length} fields) is not supported; only 4x32-bit cbufferRet loads are supported.");
        }
        bool[] memberIsFloat = new bool[4];
        for (int m = 0; m < 4; m++)
        {
            var mTy = _ctx.Module.GetType(retTy.MemberTypeIds[m]);
            bool mIsFloat = mTy.Kind == LlvmTypeKind.Float;
            bool mIsInt32 = mTy.Kind == LlvmTypeKind.Integer && mTy.BitWidth == 32;
            if (!mIsFloat && !mIsInt32)
            {
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName,
                    "CBufferLoadLegacyMemberType",
                    $"DXIL cbufferLoadLegacy member type {mTy.Kind} ({mTy.BitWidth}-bit) is not supported in SPIR-V 1.0 (only 32-bit float/int/uint).");
            }
            memberIsFloat[m] = mIsFloat;
        }

        uint regIndex = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
        uint vecPtr = _resources.EmitCbVec4Pointer(_ctx.RequireOperand(inst, 1), regIndex);
        uint vec = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TVec4, vec, vecPtr);

        var fields = new SpvVal[4];
        for (int c = 0; c < 4; c++)
        {
            uint comp = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, comp, vec, (uint)c);
            if (memberIsFloat[c])
            {
                fields[c] = new SpvVal(comp, SpvScalarKind.Float, 32);
            }
            else
            {
                uint u = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TUint, u, comp);
                fields[c] = new SpvVal(u, SpvScalarKind.Uint, 32);
            }
        }
        return new SpvVal(0u, memberIsFloat[0] ? SpvScalarKind.Float : SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
    }

    internal SpvVal EmitCBufferLoad(LlvmInstruction inst, LlvmType retTy)
    {
        bool isFloat32 = retTy.Kind == LlvmTypeKind.Float;
        bool isInt32 = retTy.Kind == LlvmTypeKind.Integer && retTy.BitWidth == 32;
        if (!isFloat32 && !isInt32)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "CBufferLoadReturnType",
                $"DXIL cbufferLoad return type {retTy.Kind} ({retTy.BitWidth}-bit) is not supported in SPIR-V 1.0 (only 32-bit scalar float/int/uint).");
        }
        int cbOffId = _ctx.RequireOperand(inst, 2);
        if (_ctx.TryGetConstantInt32(cbOffId, out int constByteOff) && (constByteOff < 0 || (constByteOff & 3) != 0))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "CBufferLoadAlignment",
                $"DXIL cbufferLoad unaligned byte offset {constByteOff} is not supported (requires 4-byte alignment).");
        }

        uint byteOff = _ctx.CoerceScalar(_ctx.EvalValue(cbOffId), SpvScalarKind.Uint);
        uint vecIdx = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftRightLogical, _ctx.TUint, vecIdx, byteOff, _ctx.ConstU32(4u));
        uint wordInVec = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftRightLogical, _ctx.TUint, wordInVec, byteOff, _ctx.ConstU32(2u));
        uint compIdx = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, compIdx, wordInVec, _ctx.ConstU32(3u));

        uint ptrF = _resources.EmitCbFloatPointer(_ctx.RequireOperand(inst, 1), vecIdx, compIdx);
        uint f = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TFloat, f, ptrF);

        if (isFloat32)
        {
            return new SpvVal(f, SpvScalarKind.Float, 32);
        }
        uint u = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TUint, u, f);
        return new SpvVal(u, SpvScalarKind.Uint, 32);
    }

    internal SpvVal EmitBufferLoad(LlvmInstruction inst, bool isRaw, LlvmType retTy)
    {
        int handleId = _ctx.RequireOperand(inst, 1);
        int idxOp = _ctx.RequireOperand(inst, 2);
        if (!isRaw && _resources.TryLoadTypedBufferHandle(handleId, out uint tbImg, out uint tbCompType, out bool tbIsUav))
        {
            uint elemCoord = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(idxOp), SpvScalarKind.Uint));
            uint vecType = _types.Vec4ForComp(tbCompType);
            uint loadedVec = _ctx.AllocId();
            if (tbIsUav)
            {
                if (!_ctx.Profile.SupportsStorageImageReadWithoutFormat)
                {
                    throw SpirVTranslationDiagnostics.CapabilityRequired(
                        _ctx.StageName,
                        "shaderStorageImageReadWithoutFormat",
                        "Vulkan device does not support shaderStorageImageReadWithoutFormat required by DXIL typed buffer UAV load.");
                }
                _ctx.AddCapability(SpirVCapability.StorageImageReadWithoutFormat);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageRead, vecType, loadedVec, tbImg, elemCoord);
            }
            else
            {
                // Dim=Buffer OpImageFetch takes no Lod operand.
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageFetch, vecType, loadedVec, tbImg, elemCoord);
            }
            return _types.BuildResRetFromVec4(loadedVec, tbCompType, retTy);
        }

        _resources.ResolveSsboHandle(
            handleId,
            requireWritable: false,
            defaultKind: isRaw ? DxilResourceKind.RawBuffer : DxilResourceKind.StructuredBuffer,
            out uint ssboVarId,
            out _,
            out bool isDynArr,
            out uint descIdx,
            out bool isNonUniform,
            out var bufKind,
            out uint strideBytes);

        int coord1Op = _ctx.RequireOperand(inst, 3);
        uint baseWordIdx = ComputeBufferWordIndex(bufKind, strideBytes, idxOp, coord1Op);
        int mask;
        uint dynByteOff = 0u;
        bool useDynamicStrideGuard = false;
        if (isRaw)
        {
            mask = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 4));
        }
        else if (bufKind == DxilResourceKind.StructuredBuffer && strideBytes > 0u)
        {
            if (_ctx.IsUndefValue(coord1Op))
            {
                mask = 0;
                for (int c = 0; c < 4; c++)
                {
                    if ((ulong)(c + 1) * 4UL <= strideBytes)
                    {
                        mask |= 1 << c;
                    }
                }
            }
            else if (_ctx.TryGetConstantInt32(coord1Op, out int constOff))
            {
                mask = 0;
                if (constOff >= 0)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        if ((ulong)(uint)constOff + (ulong)(c + 1) * 4UL <= strideBytes)
                        {
                            mask |= 1 << c;
                        }
                    }
                }
            }
            else
            {
                dynByteOff = _ctx.CoerceScalar(_ctx.EvalValue(coord1Op), SpvScalarKind.Uint);
                useDynamicStrideGuard = true;
                mask = 0;
                for (int c = 0; c < 4; c++)
                {
                    if ((ulong)(c + 1) * 4UL <= strideBytes)
                    {
                        mask |= 1 << c;
                    }
                }
            }
        }
        else
        {
            mask = 0xF;
        }

        bool isFloat = retTy.Kind == LlvmTypeKind.Struct && retTy.MemberTypeIds.Length > 0
            && _ctx.Module.GetType(retTy.MemberTypeIds[0]).Kind is LlvmTypeKind.Float or LlvmTypeKind.Half;

        var fields = new SpvVal[5];
        for (int c = 0; c < 4; c++)
        {
            if ((mask & (1 << c)) == 0)
            {
                fields[c] = isFloat
                    ? new SpvVal(_ctx.CFloat0, SpvScalarKind.Float, 32)
                    : new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32);
                continue;
            }
            uint word;
            if (useDynamicStrideGuard)
            {
                uint maxValidByteOff = strideBytes - (uint)(c + 1) * 4u;
                uint inBounds = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ULessThanEqual, _ctx.TBool, inBounds, dynByteOff, _ctx.ConstU32(maxValidByteOff));
                uint loadLbl = _ctx.AllocId();
                uint zeroLbl = _ctx.AllocId();
                uint mergeLbl = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SelectionMerge, mergeLbl, SpirVSelectionControl.None);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BranchConditional, inBounds, loadLbl, zeroLbl);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, loadLbl);
                uint wordIdx = c == 0 ? baseWordIdx : _ctx.AddUint(baseWordIdx, _ctx.ConstU32((uint)c));
                uint ptr = _resources.EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
                uint loadedWord = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, loadedWord, ptr);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, mergeLbl);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, zeroLbl);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Branch, mergeLbl);
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Label, mergeLbl);
                word = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Phi, _ctx.TUint, word, loadedWord, loadLbl, _ctx.CUint0, zeroLbl);
            }
            else
            {
                uint wordIdx = c == 0 ? baseWordIdx : _ctx.AddUint(baseWordIdx, _ctx.ConstU32((uint)c));
                uint ptr = _resources.EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
                word = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, word, ptr);
            }
            if (isFloat)
            {
                uint f = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TFloat, f, word);
                fields[c] = new SpvVal(f, SpvScalarKind.Float, 32);
            }
            else
            {
                fields[c] = new SpvVal(word, SpvScalarKind.Uint, 32);
            }
        }
        fields[4] = new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32); // status
        return new SpvVal(0u, isFloat ? SpvScalarKind.Float : SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
    }

    internal void EmitBufferStore(LlvmInstruction inst, bool isRaw)
    {
        int handleId = _ctx.RequireOperand(inst, 1);
        int idxOp = _ctx.RequireOperand(inst, 2);
        int mask = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 8));

        if (!isRaw && _resources.TryLoadTypedBufferHandle(handleId, out uint tbImg, out uint tbCompType, out bool tbIsUav))
        {
            if (!tbIsUav)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    "DXIL bufferStore cannot target read-only typed buffer SRV.");
            }
            if (!_ctx.Profile.SupportsStorageImageWriteWithoutFormat)
            {
                throw SpirVTranslationDiagnostics.CapabilityRequired(
                    _ctx.StageName,
                    "shaderStorageImageWriteWithoutFormat",
                    "Vulkan device does not support shaderStorageImageWriteWithoutFormat required by DXIL typed buffer UAV store.");
            }
            _ctx.AddCapability(SpirVCapability.StorageImageWriteWithoutFormat);
            uint elemCoord = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(idxOp), SpvScalarKind.Uint));
            uint zeroScalar = tbCompType == _ctx.TFloat ? _ctx.CFloat0 : (tbCompType == _ctx.TInt ? _ctx.CInt0 : _ctx.CUint0);
            Span<uint> comps = stackalloc uint[4];
            for (int c = 0; c < 4; c++)
            {
                int valOp = _ctx.RequireOperand(inst, 4 + c);
                if ((mask & (1 << c)) == 0 || _ctx.IsUndefValue(valOp))
                {
                    comps[c] = zeroScalar;
                    continue;
                }
                var v = _ctx.EvalValue(valOp);
                comps[c] = tbCompType == _ctx.TFloat
                    ? _ctx.CoerceScalar(v, SpvScalarKind.Float)
                    : (tbCompType == _ctx.TInt
                        ? _ctx.BitcastToInt(_ctx.CoerceScalar(v, SpvScalarKind.Uint))
                        : _ctx.CoerceScalar(v, SpvScalarKind.Uint));
            }
            uint vecType = _types.Vec4ForComp(tbCompType);
            uint texel = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, vecType, texel, comps[0], comps[1], comps[2], comps[3]);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageWrite, tbImg, elemCoord, texel);
            return;
        }

        _resources.ResolveSsboHandle(
            handleId,
            requireWritable: true,
            defaultKind: isRaw ? DxilResourceKind.RawBuffer : DxilResourceKind.StructuredBuffer,
            out uint ssboVarId,
            out _,
            out bool isDynArr,
            out uint descIdx,
            out bool isNonUniform,
            out var bufKind,
            out uint strideBytes);

        uint baseWordIdx = ComputeBufferWordIndex(bufKind, strideBytes, idxOp, _ctx.RequireOperand(inst, 3));

        for (int c = 0; c < 4; c++)
        {
            if ((mask & (1 << c)) == 0) continue;
            var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 4 + c));
            uint word = val.ScalarKind == SpvScalarKind.Float ? _ctx.BitcastToUint(val.Id) : _ctx.CoerceScalar(val, SpvScalarKind.Uint);
            uint wordIdx = c == 0 ? baseWordIdx : _ctx.AddUint(baseWordIdx, _ctx.ConstU32((uint)c));
            uint ptr = _resources.EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, ptr, word);
        }
    }

    internal bool TryEmitBufferGetDimensions(LlvmInstruction inst, ResolvedHandle h, out SpvVal? result)
    {
        int handleId = _ctx.RequireOperand(inst, 1);
        if (_resources.TryLoadTypedBufferHandle(handleId, out uint tbImg, out _, out _))
        {
            uint sizeVal = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageQuerySize, _ctx.TUint, sizeVal, tbImg);
            result = new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
            [
                new SpvVal(sizeVal, SpvScalarKind.Uint, 32),
                new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32),
                new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32),
                new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32)
            ]);
            return true;
        }

        bool isBufferKind = h.KindHint is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer;
        if (!isBufferKind && !h.IsDynamicHeap && !h.IsDynamicBinding)
        {
            if (h.ResourceClass == DxilResourceClass.Srv && _resources.ResolveSrvHandle(handleId).IsBufferSsbo) isBufferKind = true;
            else if (h.ResourceClass == DxilResourceClass.Uav && _resources.ResolveUavHandle(handleId).IsBufferSsbo) isBufferKind = true;
        }

        if (!isBufferKind)
        {
            result = null;
            return false;
        }

        _resources.ResolveSsboHandle(
            handleId,
            requireWritable: false,
            defaultKind: h.KindHint == DxilResourceKind.RawBuffer ? DxilResourceKind.RawBuffer : DxilResourceKind.StructuredBuffer,
            out uint ssboVarId,
            out uint structTypeId,
            out bool isDynArr,
            out uint descIdx,
            out bool isNonUniform,
            out var bufKind,
            out uint strideBytes);

        uint structPtr = ssboVarId;
        if (isDynArr)
        {
            structPtr = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.AccessChain, _ctx.GetPointerType(_ctx.SsboStorageClass, structTypeId), structPtr, ssboVarId, descIdx);
            if (isNonUniform) _ctx.Decorate(structPtr, SpirVDecoration.NonUniform);
        }
        uint len = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ArrayLength, _ctx.TUint, len, structPtr, 0u);
        uint elemCount;
        uint secondField;
        if (bufKind == DxilResourceKind.RawBuffer)
        {
            elemCount = _ctx.MulUint(len, _ctx.ConstU32(4u));
            secondField = _ctx.CUint0;
        }
        else
        {
            uint strideWords = Math.Max(1u, strideBytes / 4u);
            elemCount = strideWords > 1 ? _ctx.DivUint(len, _ctx.ConstU32(strideWords)) : len;
            secondField = _ctx.ConstU32(Math.Max(4u, strideBytes));
        }
        result = new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
        [
            new SpvVal(elemCount, SpvScalarKind.Uint, 32),
            new SpvVal(secondField, SpvScalarKind.Uint, 32),
            new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32),
            new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32)
        ]);
        return true;
    }

    internal uint ComputeBufferWordIndex(DxilResourceKind kind, uint strideBytes, int coord0ValId, int coord1ValId)
    {
        uint c0 = _ctx.CoerceScalar(_ctx.EvalValue(coord0ValId), SpvScalarKind.Uint);
        if (kind == DxilResourceKind.RawBuffer)
        {
            uint word = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftRightLogical, _ctx.TUint, word, c0, _ctx.ConstU32(2u));
            return word;
        }
        if (kind == DxilResourceKind.StructuredBuffer)
        {
            uint strideWords = Math.Max(1u, strideBytes / 4u);
            uint elemBase = strideWords == 1 ? c0 : _ctx.MulUint(c0, _ctx.ConstU32(strideWords));
            if (!_ctx.IsUndefValue(coord1ValId))
            {
                uint byteOff = _ctx.CoerceScalar(_ctx.EvalValue(coord1ValId), SpvScalarKind.Uint);
                uint wordOff = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftRightLogical, _ctx.TUint, wordOff, byteOff, _ctx.ConstU32(2u));
                return _ctx.AddUint(elemBase, wordOff);
            }
            return elemBase;
        }
        throw SpirVTranslationDiagnostics.UnsupportedFeature(
            _ctx.StageName,
            "BufferResourceKind",
            $"Unsupported DXIL buffer resource kind '{kind}' in buffer addressing.");
    }

    internal uint EmitGepPointer(LlvmInstruction inst)
    {
        if (inst.OperandValueIds.Length < 1)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "DXIL GEP instruction is missing base pointer operand.");
        }
        int baseId = inst.OperandValueIds[0];
        if (!_ctx.MemVars.TryGetValue(baseId, out var mem))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "GepBasePointer",
                $"DXIL GEP base pointer %{baseId} is not a supported Workgroup or Function memory variable.");
        }
        // operands[1] is the initial pointer dereference index (must be 0 for Workgroup/Function variable).
        int curLlvmTyId = mem.PointeeLlvmTypeId;
        var chainIndices = new List<uint>();
        for (int i = 2; i < inst.OperandValueIds.Length; i++)
        {
            var curTy = _ctx.Module.GetType(curLlvmTyId);
            if (curTy.Kind == LlvmTypeKind.Struct)
            {
                int fieldIdx = _ctx.GetConstantInt32(inst.OperandValueIds[i]);
                if ((uint)fieldIdx >= (uint)curTy.MemberTypeIds.Length)
                {
                    throw SpirVTranslationDiagnostics.InvalidBytecode(
                        _ctx.StageName,
                        $"DXIL GEP struct field index {fieldIdx} is out of range [0, {curTy.MemberTypeIds.Length}).");
                }
                chainIndices.Add(_ctx.ConstS32(fieldIdx));
                curLlvmTyId = curTy.MemberTypeIds[fieldIdx];
            }
            else if (curTy.Kind is LlvmTypeKind.Array or LlvmTypeKind.Vector)
            {
                uint idxVal = _ctx.CoerceScalar(_ctx.EvalValue(inst.OperandValueIds[i]), SpvScalarKind.Uint);
                chainIndices.Add(idxVal);
                curLlvmTyId = curTy.ElementTypeId;
            }
            else
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    $"DXIL GEP attempted to index into non-composite LLVM type '{curTy.Kind}'.");
            }
        }
        if (chainIndices.Count == 0)
        {
            return mem.VarId;
        }
        uint elemSpv = _types.ConvertLlvmTypeToSpvMemoryType(curLlvmTyId);
        uint resPtrType = _ctx.GetPointerType(mem.StorageClass, elemSpv);
        uint resPtr = _ctx.AllocId();
        SpirVModuleBuilder.EmitPrefixed(_ctx.FuncBody, SpirVOp.AccessChain, resPtrType, resPtr, mem.VarId, CollectionsMarshal.AsSpan(chainIndices));
        return resPtr;
    }

    internal uint ResolvePointerOperand(int ptrValId, out int pointeeLlvmTyId)
    {
        if ((uint)ptrValId >= (uint)_ctx.Entry.LocalValues.Count)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                $"DXIL memory pointer value ID {ptrValId} out of range [0, {_ctx.Entry.LocalValues.Count}).");
        }
        if (_ctx.GepPointers.TryGetValue(ptrValId, out uint gepPtr))
        {
            var ptrTy = _ctx.Module.GetType(_ctx.Entry.LocalValues[ptrValId].TypeId);
            pointeeLlvmTyId = ptrTy.ElementTypeId;
            return gepPtr;
        }
        if (_ctx.MemVars.TryGetValue(ptrValId, out var mem))
        {
            pointeeLlvmTyId = mem.PointeeLlvmTypeId;
            return mem.VarId;
        }
        if (_ctx.Entry.LocalValues[ptrValId] is LlvmInstruction { InstKind: LlvmInstKind.Gep } gepInst)
        {
            uint p = EmitGepPointer(gepInst);
            _ctx.GepPointers[ptrValId] = p;
            pointeeLlvmTyId = _ctx.Module.GetType(gepInst.TypeId).ElementTypeId;
            return p;
        }
        throw SpirVTranslationDiagnostics.UnsupportedFeature(
            _ctx.StageName,
            "MemoryPointer",
            $"DXIL memory operation references unsupported pointer %{ptrValId}.");
    }

    internal SpvVal EmitLoad(LlvmInstruction inst)
    {
        uint ptr = ResolvePointerOperand(_ctx.RequireOperand(inst, 0), out _);
        var ty = _ctx.Module.GetType(inst.TypeId);
        if (ty.Kind == LlvmTypeKind.Double || (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth > 32))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "MemoryLoad64Bit",
                $"DXIL 64-bit memory load ({ty.Kind} {ty.BitWidth}-bit) is not supported in SPIR-V 1.0.");
        }
        if (ty.Kind is not (LlvmTypeKind.Float or LlvmTypeKind.Half or LlvmTypeKind.Integer))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "NonScalarMemoryLoad",
                $"DXIL non-scalar memory load of type '{ty.Kind}' is not supported.");
        }
        uint spvTy = _types.ConvertLlvmTypeToSpvMemoryType(inst.TypeId);
        uint loaded = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, spvTy, loaded, ptr);
        return _types.WrapScalarId(loaded, ty);
    }

    internal void EmitStore(LlvmInstruction inst)
    {
        var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        uint ptr = ResolvePointerOperand(_ctx.RequireOperand(inst, 1), out int pointeeTyId);
        var ty = _ctx.Module.GetType(pointeeTyId);
        if (ty.Kind == LlvmTypeKind.Double || (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth > 32))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "MemoryStore64Bit",
                $"DXIL 64-bit memory store ({ty.Kind} {ty.BitWidth}-bit) is not supported in SPIR-V 1.0.");
        }
        if (ty.Kind is not (LlvmTypeKind.Float or LlvmTypeKind.Half or LlvmTypeKind.Integer))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "NonScalarMemoryStore",
                $"DXIL non-scalar memory store of type '{ty.Kind}' is not supported.");
        }
        uint scalar = ty.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half
            ? _ctx.CoerceScalar(val, SpvScalarKind.Float)
            : (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth == 1
                ? _ctx.CoerceScalar(val, SpvScalarKind.Bool)
                : _ctx.CoerceScalar(val, SpvScalarKind.Uint));
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Store, ptr, scalar);
    }
}
