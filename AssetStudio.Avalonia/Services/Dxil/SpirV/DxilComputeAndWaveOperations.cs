using System;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Declares groupshared workgroup globals and lowers workgroup/device atomics, barriers,
/// compute thread/group BuiltIn IDs (93–96), and SM 6.0+ subgroup/wave/quad intrinsics (110–123)
/// using exact SPIR-V 1.3 <c>GroupNonUniform*</c> opcodes.
/// </summary>
internal sealed class DxilComputeAndWaveOperations
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilTypeResolver _types;
    private readonly DxilResourceBindingPlanner _resources;
    private readonly DxilBufferAndMemoryOperations _bufferOps;

    internal DxilComputeAndWaveOperations(
        DxilTranslationContext ctx,
        DxilTypeResolver types,
        DxilResourceBindingPlanner resources,
        DxilBufferAndMemoryOperations bufferOps)
    {
        _ctx = ctx;
        _types = types;
        _resources = resources;
        _bufferOps = bufferOps;
    }

    internal void DeclareWorkgroupGlobals()
    {
        foreach (var gv in _ctx.Module.Globals)
        {
            if (gv.AddressSpace != 3) continue; // Only groupshared (addrspace 3)
            uint pointeeSpv = _types.ConvertLlvmTypeToSpvMemoryType(gv.PointeeTypeId);
            uint ptrType = _ctx.GetPointerType(SpirVStorageClass.Workgroup, pointeeSpv);
            uint varId = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrType, varId, SpirVStorageClass.Workgroup);
            _ctx.MemVars[gv.Id] = (varId, pointeeSpv, gv.PointeeTypeId, SpirVStorageClass.Workgroup);
        }
    }

    internal SpvVal EmitAtomicRmw(LlvmInstruction inst)
    {
        uint ptr = _bufferOps.ResolvePointerOperand(_ctx.RequireOperand(inst, 0), out _);
        uint val = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
        uint scope = _ctx.ConstU32(SpirVScope.Workgroup);
        uint sem = _ctx.CUint0;
        uint spvOp = inst.SubOpcode switch
        {
            0 => SpirVOp.AtomicExchange,
            1 => SpirVOp.AtomicIAdd,
            2 => SpirVOp.AtomicISub,
            3 => SpirVOp.AtomicAnd,
            5 => SpirVOp.AtomicOr,
            6 => SpirVOp.AtomicXor,
            7 => SpirVOp.AtomicSMax,
            8 => SpirVOp.AtomicSMin,
            9 => SpirVOp.AtomicUMax,
            10 => SpirVOp.AtomicUMin,
            _ => throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                _ctx.StageName, "LLVM", $"atomicrmw({inst.SubOpcode})")
        };
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spvOp, _ctx.TUint, res, ptr, scope, sem, val);
        return new SpvVal(res, SpvScalarKind.Uint, 32);
    }

    internal SpvVal EmitCmpXchg(LlvmInstruction inst)
    {
        uint ptr = _bufferOps.ResolvePointerOperand(_ctx.RequireOperand(inst, 0), out _);
        uint cmp = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
        uint newVal = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
        uint oldVal = _ctx.AllocId();
        SpirVModuleBuilder.Emit(
            _ctx.FuncBody,
            SpirVOp.AtomicCompareExchange,
            _ctx.TUint,
            oldVal,
            ptr,
            _ctx.ConstU32(SpirVScope.Workgroup),
            _ctx.CUint0,
            _ctx.CUint0,
            newVal,
            cmp);
        uint eq = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IEqual, _ctx.TBool, eq, oldVal, cmp);
        return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
        [
            new SpvVal(oldVal, SpvScalarKind.Uint, 32),
            new SpvVal(eq, SpvScalarKind.Bool, 1)
        ]);
    }

    internal SpvVal EmitAtomicBinOp(LlvmInstruction inst)
    {
        _resources.ResolveSsboHandle(
            _ctx.RequireOperand(inst, 1),
            requireWritable: true,
            defaultKind: DxilResourceKind.StructuredBuffer,
            out uint ssboVarId,
            out _,
            out bool isDynArr,
            out uint descIdx,
            out bool isNonUniform,
            out var bufKind,
            out uint strideBytes);

        int atomicOp = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 2));
        uint wordIdx = _bufferOps.ComputeBufferWordIndex(bufKind, strideBytes, _ctx.RequireOperand(inst, 3), _ctx.RequireOperand(inst, 4));
        uint val = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 6)), SpvScalarKind.Uint);

        uint ptr = _resources.EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
        uint spvOp = atomicOp switch
        {
            0 => SpirVOp.AtomicIAdd,
            1 => SpirVOp.AtomicAnd,
            2 => SpirVOp.AtomicOr,
            3 => SpirVOp.AtomicXor,
            4 => SpirVOp.AtomicSMin,
            5 => SpirVOp.AtomicSMax,
            6 => SpirVOp.AtomicUMin,
            7 => SpirVOp.AtomicUMax,
            8 => SpirVOp.AtomicExchange,
            _ => throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                _ctx.StageName, "DXIL", $"atomicBinOp({atomicOp})")
        };
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spvOp, _ctx.TUint, res, ptr, _ctx.ConstU32(SpirVScope.Device), _ctx.CUint0, val);
        return new SpvVal(res, SpvScalarKind.Uint, 32);
    }

    internal SpvVal EmitAtomicCompareExchange(LlvmInstruction inst)
    {
        _resources.ResolveSsboHandle(
            _ctx.RequireOperand(inst, 1),
            requireWritable: true,
            defaultKind: DxilResourceKind.StructuredBuffer,
            out uint ssboVarId,
            out _,
            out bool isDynArr,
            out uint descIdx,
            out bool isNonUniform,
            out var bufKind,
            out uint strideBytes);

        uint wordIdx = _bufferOps.ComputeBufferWordIndex(bufKind, strideBytes, _ctx.RequireOperand(inst, 2), _ctx.RequireOperand(inst, 3));
        uint cmpVal = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 5)), SpvScalarKind.Uint);
        uint newVal = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 6)), SpvScalarKind.Uint);
        uint ptr = _resources.EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(
            _ctx.FuncBody,
            SpirVOp.AtomicCompareExchange,
            _ctx.TUint,
            res,
            ptr,
            _ctx.ConstU32(SpirVScope.Device),
            _ctx.CUint0,
            _ctx.CUint0,
            newVal,
            cmpVal);
        return new SpvVal(res, SpvScalarKind.Uint, 32);
    }

    internal void EmitBarrier(LlvmInstruction inst)
    {
        int mode = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 1));
        bool syncGroup = (mode & 1) != 0;
        uint memSem = SpirVMemorySemantics.AcquireRelease;
        if ((mode & 2) != 0 || (mode & 4) != 0)
        {
            memSem |= SpirVMemorySemantics.UniformMemory | SpirVMemorySemantics.ImageMemory;
        }
        if ((mode & 8) != 0)
        {
            memSem |= SpirVMemorySemantics.WorkgroupMemory;
        }
        uint memScope = (mode & 2) != 0 ? SpirVScope.Device : SpirVScope.Workgroup;
        if (syncGroup)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ControlBarrier, _ctx.ConstU32(SpirVScope.Workgroup), _ctx.ConstU32(memScope), _ctx.ConstU32(memSem));
        }
        else
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.MemoryBarrier, _ctx.ConstU32(memScope), _ctx.ConstU32(memSem));
        }
    }

    internal SpvVal EmitComputeBuiltInVec3(uint varId, int compArgId)
    {
        uint comp = (uint)Math.Clamp(_ctx.GetConstantInt32(compArgId), 0, 2);
        uint v3 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUvec3, v3, varId);
        uint c = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TUint, c, v3, comp);
        return new SpvVal(c, SpvScalarKind.Uint, 32);
    }

    internal SpvVal EmitComputeLocalIndex()
    {
        uint r = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, r, _ctx.CsLocalIndexVar);
        return new SpvVal(r, SpvScalarKind.Uint, 32);
    }

    internal SpvVal EmitWaveIntrinsic(LlvmInstruction inst, int dxOp)
    {
        switch (dxOp)
        {
            case 110: // WaveIsFirstLane -> OpGroupNonUniformElect (333)
            {
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformElect, _ctx.TBool, r, _ctx.ConstU32(SpirVScope.Subgroup));
                return new SpvVal(r, SpvScalarKind.Bool, 1);
            }
            case 111: // WaveGetLaneIndex -> BuiltIn SubgroupLocalInvocationId (41)
            {
                if (_ctx.SubgroupLocalIdVar == 0)
                {
                    _ctx.SubgroupLocalIdVar = _ctx.DeclareBuiltInInput(_ctx.TUint, SpirVBuiltIn.SubgroupLocalInvocationId);
                }
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, r, _ctx.SubgroupLocalIdVar);
                return new SpvVal(r, SpvScalarKind.Uint, 32);
            }
            case 112: // WaveGetLaneCount -> BuiltIn SubgroupSize (36)
            {
                if (_ctx.SubgroupSizeVar == 0)
                {
                    _ctx.SubgroupSizeVar = _ctx.DeclareBuiltInInput(_ctx.TUint, SpirVBuiltIn.SubgroupSize);
                }
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Load, _ctx.TUint, r, _ctx.SubgroupSizeVar);
                return new SpvVal(r, SpvScalarKind.Uint, 32);
            }
            case 113: // WaveAnyTrue -> OpGroupNonUniformAny (335)
            {
                uint pred = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Bool);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformAny, _ctx.TBool, r, _ctx.ConstU32(SpirVScope.Subgroup), pred);
                return new SpvVal(r, SpvScalarKind.Bool, 1);
            }
            case 114: // WaveAllTrue -> OpGroupNonUniformAll (334)
            {
                uint pred = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Bool);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformAll, _ctx.TBool, r, _ctx.ConstU32(SpirVScope.Subgroup), pred);
                return new SpvVal(r, SpvScalarKind.Bool, 1);
            }
            case 115: // WaveActiveAllEqual -> OpGroupNonUniformAllEqual (336)
            {
                var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformAllEqual, _ctx.TBool, r, _ctx.ConstU32(SpirVScope.Subgroup), val.Id);
                return new SpvVal(r, SpvScalarKind.Bool, 1);
            }
            case 116: // WaveActiveBallot -> OpGroupNonUniformBallot (339)
            {
                uint pred = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Bool);
                uint vec = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformBallot, _ctx.TUvec4, vec, _ctx.ConstU32(SpirVScope.Subgroup), pred);
                var fields = new SpvVal[4];
                for (int c = 0; c < 4; c++)
                {
                    fields[c] = new SpvVal(_ctx.ExtractComp(_ctx.TUint, vec, (uint)c), SpvScalarKind.Uint, 32);
                }
                return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
            }
            case 117: // WaveReadLaneAt -> OpGroupNonUniformShuffle (345)
            {
                var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
                uint lane = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
                uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _ctx.TFloat : val.ScalarKind == SpvScalarKind.Bool ? _ctx.TBool : _ctx.TUint;
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformShuffle, spvTy, r, _ctx.ConstU32(SpirVScope.Subgroup), val.Id, lane);
                return new SpvVal(r, val.ScalarKind, val.BitWidth);
            }
            case 118: // WaveReadLaneFirst -> OpGroupNonUniformBroadcastFirst (338)
            {
                var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
                uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _ctx.TFloat : val.ScalarKind == SpvScalarKind.Bool ? _ctx.TBool : _ctx.TUint;
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformBroadcastFirst, spvTy, r, _ctx.ConstU32(SpirVScope.Subgroup), val.Id);
                return new SpvVal(r, val.ScalarKind, val.BitWidth);
            }
            case 119: // WaveActiveOp(value, opKind, sop) -> Reduce (0)
                return EmitSubgroupArithmeticOp(inst, SpirVGroupOperation.Reduce);
            case 120: // WaveActiveBit(value, opKind) -> BitwiseAnd/Or/Xor
                return EmitSubgroupBitOp(inst);
            case 121: // WavePrefixOp(value, opKind, sop) -> ExclusiveScan (2)
                return EmitSubgroupArithmeticOp(inst, SpirVGroupOperation.ExclusiveScan);
            case 122: // QuadReadLaneAt -> OpGroupNonUniformQuadBroadcast (365)
            {
                var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
                uint lane = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
                uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _ctx.TFloat : val.ScalarKind == SpvScalarKind.Bool ? _ctx.TBool : _ctx.TUint;
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformQuadBroadcast, spvTy, r, _ctx.ConstU32(SpirVScope.Subgroup), val.Id, lane);
                return new SpvVal(r, val.ScalarKind, val.BitWidth);
            }
            case 123: // QuadOp(value, op) -> OpGroupNonUniformQuadSwap (366)
            {
                var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
                uint dir = _ctx.ConstU32((uint)Math.Clamp(_ctx.GetConstantInt32(_ctx.RequireOperand(inst, 2)), 0, 2));
                uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _ctx.TFloat : val.ScalarKind == SpvScalarKind.Bool ? _ctx.TBool : _ctx.TUint;
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.GroupNonUniformQuadSwap, spvTy, r, _ctx.ConstU32(SpirVScope.Subgroup), val.Id, dir);
                return new SpvVal(r, val.ScalarKind, val.BitWidth);
            }
            default:
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(_ctx.StageName, "DXIL", $"wave({dxOp})");
        }
    }

    private SpvVal EmitSubgroupArithmeticOp(LlvmInstruction inst, uint groupOp)
    {
        var val = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
        int opKind = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 2)); // 0=Sum, 1=Product, 2=Min, 3=Max
        int sop = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 3)); // 0=Signed, 1=Unsigned
        uint scope = _ctx.ConstU32(SpirVScope.Subgroup);

        if (val.ScalarKind == SpvScalarKind.Float)
        {
            uint opcode = opKind switch
            {
                0 => SpirVOp.GroupNonUniformFAdd,
                1 => SpirVOp.GroupNonUniformFMul,
                2 => SpirVOp.GroupNonUniformFMin,
                3 => SpirVOp.GroupNonUniformFMax,
                _ => throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                    _ctx.StageName, "DXIL", $"float subgroup arithmetic opKind {opKind}")
            };
            uint r = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, opcode, _ctx.TFloat, r, scope, groupOp, val.Id);
            return new SpvVal(r, SpvScalarKind.Float, 32);
        }

        uint uVal = _ctx.CoerceScalar(val, SpvScalarKind.Uint);
        if (sop == 0 && (opKind is 2 or 3))
        {
            uint sVal = _ctx.BitcastToInt(uVal);
            uint opcode = opKind == 2 ? SpirVOp.GroupNonUniformSMin : SpirVOp.GroupNonUniformSMax;
            uint r = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, opcode, _ctx.TInt, r, scope, groupOp, sVal);
            return new SpvVal(_ctx.BitcastToUint(r), SpvScalarKind.Uint, 32);
        }

        uint uOpcode = opKind switch
        {
            0 => SpirVOp.GroupNonUniformIAdd,
            1 => SpirVOp.GroupNonUniformIMul,
            2 => SpirVOp.GroupNonUniformUMin,
            3 => SpirVOp.GroupNonUniformUMax,
            _ => throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                _ctx.StageName, "DXIL", $"integer subgroup arithmetic opKind {opKind}")
        };
        uint ur = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, uOpcode, _ctx.TUint, ur, scope, groupOp, uVal);
        return new SpvVal(ur, SpvScalarKind.Uint, 32);
    }

    private SpvVal EmitSubgroupBitOp(LlvmInstruction inst)
    {
        uint uVal = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
        int opKind = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 2)); // 0=And, 1=Or, 2=Xor
        uint opcode = opKind switch
        {
            0 => SpirVOp.GroupNonUniformBitwiseAnd,
            1 => SpirVOp.GroupNonUniformBitwiseOr,
            2 => SpirVOp.GroupNonUniformBitwiseXor,
            _ => throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                _ctx.StageName, "DXIL", $"subgroup bitwise opKind {opKind}")
        };
        uint r = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, opcode, _ctx.TUint, r, _ctx.ConstU32(SpirVScope.Subgroup), SpirVGroupOperation.Reduce, uVal);
        return new SpvVal(r, SpvScalarKind.Uint, 32);
    }
}
