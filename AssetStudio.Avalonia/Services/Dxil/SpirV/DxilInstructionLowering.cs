using System;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Lowers LLVM 3.7 non-terminator instructions (ALU, casts, compares, select, aggregate/vector
/// extraction/insertion, memory/atomic delegation, fence) and scalar <c>dx.op.*</c> math,
/// bitfield, dot-product, and legacy FP16 intrinsics to SPIR-V.
/// </summary>
internal sealed class DxilInstructionLowering
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilBufferAndMemoryOperations _bufferOps;
    private readonly DxilComputeAndWaveOperations _computeOps;

    internal DxilInstructionLowering(
        DxilTranslationContext ctx,
        DxilBufferAndMemoryOperations bufferOps,
        DxilComputeAndWaveOperations computeOps)
    {
        _ctx = ctx;
        _bufferOps = bufferOps;
        _computeOps = computeOps;
    }

    internal void EmitSingleNonTerminatorInstruction(LlvmInstruction inst, Func<LlvmInstruction, SpvVal?> dxilCallEmitter)
    {
        switch (inst.InstKind)
        {
            case LlvmInstKind.Alloca:
                break;
            case LlvmInstKind.Phi:
            {
                if (!_ctx.PromotedVars.TryGetValue(inst.Id, out var phiSlot))
                {
                    throw SpirVTranslationDiagnostics.InvalidBytecode(
                        _ctx.StageName,
                        $"PHI instruction %{inst.Id} missing promoted slot.");
                }
                _ctx.SsaValues[inst.Id] = _ctx.LoadFromPromoted(phiSlot);
                break;
            }
            case LlvmInstKind.BinOp:
                _ctx.BindInstructionResult(inst.Id, EmitBinOp(inst));
                break;
            case LlvmInstKind.Cast:
                _ctx.BindInstructionResult(inst.Id, EmitCast(inst));
                break;
            case LlvmInstKind.Cmp:
                _ctx.BindInstructionResult(inst.Id, EmitCmp(inst));
                break;
            case LlvmInstKind.Select:
                _ctx.BindInstructionResult(inst.Id, EmitSelect(inst));
                break;
            case LlvmInstKind.ExtractValue:
                _ctx.BindInstructionResult(inst.Id, EmitExtractValue(inst));
                break;
            case LlvmInstKind.InsertValue:
                _ctx.BindInstructionResult(inst.Id, EmitInsertValue(inst));
                break;
            case LlvmInstKind.ExtractElement:
                _ctx.BindInstructionResult(inst.Id, EmitExtractElement(inst));
                break;
            case LlvmInstKind.InsertElement:
                _ctx.BindInstructionResult(inst.Id, EmitInsertElement(inst));
                break;
            case LlvmInstKind.Gep:
                _ctx.GepPointers[inst.Id] = _bufferOps.EmitGepPointer(inst);
                break;
            case LlvmInstKind.Load:
                _ctx.BindInstructionResult(inst.Id, _bufferOps.EmitLoad(inst));
                break;
            case LlvmInstKind.Store:
                _bufferOps.EmitStore(inst);
                break;
            case LlvmInstKind.AtomicRmw:
                _ctx.BindInstructionResult(inst.Id, _computeOps.EmitAtomicRmw(inst));
                break;
            case LlvmInstKind.CmpXchg:
                _ctx.BindInstructionResult(inst.Id, _computeOps.EmitCmpXchg(inst));
                break;
            case LlvmInstKind.Fence:
                SpirVModuleBuilder.Emit(
                    _ctx.FuncBody,
                    SpirVOp.MemoryBarrier,
                    _ctx.ConstU32(SpirVScope.Device),
                    _ctx.ConstU32(SpirVMemorySemantics.AcquireRelease | SpirVMemorySemantics.WorkgroupMemory));
                break;
            case LlvmInstKind.Call:
            {
                var callRes = dxilCallEmitter(inst);
                if (callRes != null)
                {
                    _ctx.BindInstructionResult(inst.Id, callRes);
                }
                break;
            }
            default:
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(_ctx.StageName, "LLVM", inst.InstKind.ToString());
        }
    }

    internal bool TryEmitMathOrBitfieldIntrinsic(LlvmInstruction inst, int dxOp, out SpvVal? result)
    {
        switch (dxOp)
        {
            // Unary float math (6..29)
            case 6: // FAbs
                result = EmitGlslUnaryF32(SpirVGlslStd450Op.FAbs, _ctx.RequireOperand(inst, 1));
                return true;
            case 7: // Saturate
            {
                uint v = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Float);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TFloat, r, _ctx.GlslExtId, SpirVGlslStd450Op.FClamp, v, _ctx.CFloat0, _ctx.CFloat1);
                result = new SpvVal(r, SpvScalarKind.Float, 32);
                return true;
            }
            case 8: // IsNaN
            {
                uint v = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Float);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IsNan, _ctx.TBool, r, v);
                result = new SpvVal(r, SpvScalarKind.Bool, 1);
                return true;
            }
            case 9: // IsInf
            {
                uint v = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Float);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IsInf, _ctx.TBool, r, v);
                result = new SpvVal(r, SpvScalarKind.Bool, 1);
                return true;
            }
            case 10: // IsFinite
            {
                uint v = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Float);
                uint n = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IsNan, _ctx.TBool, n, v);
                uint inf = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IsInf, _ctx.TBool, inf, v);
                uint bad = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalOr, _ctx.TBool, bad, n, inf);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalNot, _ctx.TBool, r, bad);
                result = new SpvVal(r, SpvScalarKind.Bool, 1);
                return true;
            }
            case 11: // IsNormal
            {
                uint v = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Float);
                uint bits = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TUint, bits, v);
                uint exp = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, exp, bits, _ctx.ConstU32(0x7F800000u));
                uint notZero = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.INotEqual, _ctx.TBool, notZero, exp, _ctx.CUint0);
                uint notMax = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.INotEqual, _ctx.TBool, notMax, exp, _ctx.ConstU32(0x7F800000u));
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalAnd, _ctx.TBool, r, notZero, notMax);
                result = new SpvVal(r, SpvScalarKind.Bool, 1);
                return true;
            }
            case 12: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Cos, _ctx.RequireOperand(inst, 1)); return true;
            case 13: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Sin, _ctx.RequireOperand(inst, 1)); return true;
            case 14: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Tan, _ctx.RequireOperand(inst, 1)); return true;
            case 15: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Acos, _ctx.RequireOperand(inst, 1)); return true;
            case 16: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Asin, _ctx.RequireOperand(inst, 1)); return true;
            case 17: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Atan, _ctx.RequireOperand(inst, 1)); return true;
            case 18: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Cosh, _ctx.RequireOperand(inst, 1)); return true;
            case 19: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Sinh, _ctx.RequireOperand(inst, 1)); return true;
            case 20: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Tanh, _ctx.RequireOperand(inst, 1)); return true;
            case 21: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Exp2, _ctx.RequireOperand(inst, 1)); return true;
            case 22: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Fract, _ctx.RequireOperand(inst, 1)); return true;
            case 23: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Log2, _ctx.RequireOperand(inst, 1)); return true;
            case 24: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Sqrt, _ctx.RequireOperand(inst, 1)); return true;
            case 25: result = EmitGlslUnaryF32(SpirVGlslStd450Op.InverseSqrt, _ctx.RequireOperand(inst, 1)); return true;
            case 26: result = EmitGlslUnaryF32(SpirVGlslStd450Op.RoundEven, _ctx.RequireOperand(inst, 1)); return true;
            case 27: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Floor, _ctx.RequireOperand(inst, 1)); return true;
            case 28: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Ceil, _ctx.RequireOperand(inst, 1)); return true;
            case 29: result = EmitGlslUnaryF32(SpirVGlslStd450Op.Trunc, _ctx.RequireOperand(inst, 1)); return true;

            // Bitwise unary (30..34)
            case 30: // Bfrev
            {
                uint u = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitReverse, _ctx.TUint, r, u);
                result = new SpvVal(r, SpvScalarKind.Uint, 32);
                return true;
            }
            case 31: // Countbits
            {
                uint u = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitCount, _ctx.TUint, r, u);
                result = new SpvVal(r, SpvScalarKind.Uint, 32);
                return true;
            }
            case 32: // FirstbitLo
            {
                uint u = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TUint, r, _ctx.GlslExtId, SpirVGlslStd450Op.FindILsb, u);
                result = new SpvVal(r, SpvScalarKind.Uint, 32);
                return true;
            }
            case 33: // FirstbitHi (DXIL returns 31 - msb, or 0xFFFFFFFF if 0)
            case 34: // FirstbitSHi
            {
                uint u = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint msb;
                if (dxOp == 33)
                {
                    msb = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TUint, msb, _ctx.GlslExtId, SpirVGlslStd450Op.FindUMsb, u);
                }
                else
                {
                    uint s = _ctx.BitcastToInt(u);
                    uint sm = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TInt, sm, _ctx.GlslExtId, SpirVGlslStd450Op.FindSMsb, s);
                    msb = _ctx.BitcastToUint(sm);
                }
                uint isNeg1 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IEqual, _ctx.TBool, isNeg1, msb, _ctx.ConstU32(0xFFFFFFFFu));
                uint fromHi = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ISub, _ctx.TUint, fromHi, _ctx.ConstU32(31u), msb);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUint, r, isNeg1, _ctx.ConstU32(0xFFFFFFFFu), fromHi);
                result = new SpvVal(r, SpvScalarKind.Uint, 32);
                return true;
            }

            // Binary math (35..40)
            case 35: result = EmitGlslBinaryF32(SpirVGlslStd450Op.FMax, _ctx.RequireOperand(inst, 1), _ctx.RequireOperand(inst, 2)); return true;
            case 36: result = EmitGlslBinaryF32(SpirVGlslStd450Op.FMin, _ctx.RequireOperand(inst, 1), _ctx.RequireOperand(inst, 2)); return true;
            case 37: result = EmitGlslBinaryS32(SpirVGlslStd450Op.SMax, _ctx.RequireOperand(inst, 1), _ctx.RequireOperand(inst, 2)); return true;
            case 38: result = EmitGlslBinaryS32(SpirVGlslStd450Op.SMin, _ctx.RequireOperand(inst, 1), _ctx.RequireOperand(inst, 2)); return true;
            case 39: result = EmitGlslBinaryU32(SpirVGlslStd450Op.UMax, _ctx.RequireOperand(inst, 1), _ctx.RequireOperand(inst, 2)); return true;
            case 40: result = EmitGlslBinaryU32(SpirVGlslStd450Op.UMin, _ctx.RequireOperand(inst, 1), _ctx.RequireOperand(inst, 2)); return true;

            // Ternary / bitfield math (46..53)
            case 46: // FMad
            case 47: // Fma
            {
                uint a = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Float);
                uint b = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Float);
                uint c = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 3)), SpvScalarKind.Float);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TFloat, r, _ctx.GlslExtId, SpirVGlslStd450Op.Fma, a, b, c);
                result = new SpvVal(r, SpvScalarKind.Float, 32);
                return true;
            }
            case 48: // IMad
            case 49: // UMad
            {
                uint a = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint b = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
                uint c = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 3)), SpvScalarKind.Uint);
                uint m = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IMul, _ctx.TUint, m, a, b);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IAdd, _ctx.TUint, r, m, c);
                result = new SpvVal(r, SpvScalarKind.Uint, 32);
                return true;
            }
            case 51: // Ibfe(width, offset, val)
            {
                uint w = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint o = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
                uint v = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 3)), SpvScalarKind.Uint));
                uint s = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitFieldSExtract, _ctx.TInt, s, v, o, w);
                result = new SpvVal(_ctx.BitcastToUint(s), SpvScalarKind.Uint, 32);
                return true;
            }
            case 52: // Ubfe(width, offset, val)
            {
                uint w = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint o = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
                uint v = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 3)), SpvScalarKind.Uint);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitFieldUExtract, _ctx.TUint, r, v, o, w);
                result = new SpvVal(r, SpvScalarKind.Uint, 32);
                return true;
            }
            case 53: // Bfi(width, offset, insert, base)
            {
                uint w = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint o = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint);
                uint ins = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 3)), SpvScalarKind.Uint);
                uint bas = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 4)), SpvScalarKind.Uint);
                uint r = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitFieldInsert, _ctx.TUint, r, bas, ins, o, w);
                result = new SpvVal(r, SpvScalarKind.Uint, 32);
                return true;
            }

            // Dot products (54..56)
            case 54: result = EmitDot(inst, 2); return true;
            case 55: result = EmitDot(inst, 3); return true;
            case 56: result = EmitDot(inst, 4); return true;

            // Legacy F32 <-> F16 conversion (130, 131)
            case 130: // LegacyF32ToF16
            {
                uint f = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Float);
                uint v2 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec2, v2, f, _ctx.CFloat0);
                uint packed = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TUint, packed, _ctx.GlslExtId, SpirVGlslStd450Op.PackHalf2x16, v2);
                uint lo = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, lo, packed, _ctx.ConstU32(0xFFFFu));
                result = new SpvVal(lo, SpvScalarKind.Uint, 32);
                return true;
            }
            case 131: // LegacyF16ToF32
            {
                uint u = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1)), SpvScalarKind.Uint);
                uint v2 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec2, v2, _ctx.GlslExtId, SpirVGlslStd450Op.UnpackHalf2x16, u);
                uint f = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, f, v2, 0u);
                result = new SpvVal(f, SpvScalarKind.Float, 32);
                return true;
            }

            default:
                result = null;
                return false;
        }
    }

    private SpvVal EmitBinOp(LlvmInstruction inst)
    {
        var ty = _ctx.Module.GetType(inst.TypeId);
        bool isFloat = ty.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half;
        if (ty.Kind == LlvmTypeKind.Double || (ty.Kind == LlvmTypeKind.Integer && (ty.BitWidth <= 0 || ty.BitWidth > 32)))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "Arithmetic64Bit",
                $"DXIL 64-bit arithmetic ({ty.Kind} {ty.BitWidth}) is not supported in SPIR-V 1.0.");
        }
        var a = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        var b = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));

        if (isFloat)
        {
            uint fa = _ctx.CoerceScalar(a, SpvScalarKind.Float);
            uint fb = _ctx.CoerceScalar(b, SpvScalarKind.Float);
            uint op = inst.SubOpcode switch
            {
                0 => SpirVOp.FAdd,
                1 => SpirVOp.FSub,
                2 => SpirVOp.FMul,
                4 => SpirVOp.FDiv,
                6 => SpirVOp.FRem,
                _ => throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                    _ctx.StageName, "DXIL", $"float binop({inst.SubOpcode})")
            };
            uint res = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, op, _ctx.TFloat, res, fa, fb);
            return new SpvVal(res, SpvScalarKind.Float, 32);
        }

        if (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth == 1)
        {
            uint ba = _ctx.CoerceScalar(a, SpvScalarKind.Bool);
            uint bb = _ctx.CoerceScalar(b, SpvScalarKind.Bool);
            uint res = _ctx.AllocId();
            switch (inst.SubOpcode)
            {
                case 10: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalAnd, _ctx.TBool, res, ba, bb); break;
                case 11: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalOr, _ctx.TBool, res, ba, bb); break;
                case 12: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalNotEqual, _ctx.TBool, res, ba, bb); break;
                default:
                    throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                        _ctx.StageName, "DXIL", $"i1 binop({inst.SubOpcode})");
            }
            return new SpvVal(res, SpvScalarKind.Bool, 1);
        }

        uint ua = _ctx.CoerceScalar(a, SpvScalarKind.Uint);
        uint ub = _ctx.CoerceScalar(b, SpvScalarKind.Uint);
        uint iRes;
        switch (inst.SubOpcode)
        {
            case 0: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IAdd, _ctx.TUint, iRes, ua, ub); break;
            case 1: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ISub, _ctx.TUint, iRes, ua, ub); break;
            case 2: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IMul, _ctx.TUint, iRes, ua, ub); break;
            case 3: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.UDiv, _ctx.TUint, iRes, ua, ub); break;
            case 4: // OpSDiv
            {
                uint sa = _ctx.BitcastToInt(ua);
                uint sb = _ctx.BitcastToInt(ub);
                uint sr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SDiv, _ctx.TInt, sr, sa, sb);
                iRes = _ctx.BitcastToUint(sr);
                break;
            }
            case 5: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.UMod, _ctx.TUint, iRes, ua, ub); break;
            case 6: // OpSRem
            {
                uint sa = _ctx.BitcastToInt(ua);
                uint sb = _ctx.BitcastToInt(ub);
                uint sr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SRem, _ctx.TInt, sr, sa, sb);
                iRes = _ctx.BitcastToUint(sr);
                break;
            }
            case 7: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftLeftLogical, _ctx.TUint, iRes, ua, ub); break;
            case 8: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftRightLogical, _ctx.TUint, iRes, ua, ub); break;
            case 9: // OpShiftRightArithmetic
            {
                uint sa = _ctx.BitcastToInt(ua);
                uint sr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftRightArithmetic, _ctx.TInt, sr, sa, ub);
                iRes = _ctx.BitcastToUint(sr);
                break;
            }
            case 10: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, iRes, ua, ub); break;
            case 11: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseOr, _ctx.TUint, iRes, ua, ub); break;
            case 12: iRes = _ctx.AllocId(); SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseXor, _ctx.TUint, iRes, ua, ub); break;
            default:
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                    _ctx.StageName, "DXIL", $"integer binop({inst.SubOpcode})");
        }
        if (ty.BitWidth < 32)
        {
            uint mask = (1u << ty.BitWidth) - 1u;
            uint masked = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, masked, iRes, _ctx.ConstU32(mask));
            iRes = masked;
        }
        return new SpvVal(iRes, SpvScalarKind.Uint, ty.BitWidth);
    }

    private SpvVal EmitCast(LlvmInstruction inst)
    {
        var src = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        var dstTy = _ctx.Module.GetType(inst.TypeId);
        if (dstTy.Kind == LlvmTypeKind.Double || (dstTy.Kind == LlvmTypeKind.Integer && (dstTy.BitWidth <= 0 || dstTy.BitWidth > 32)))
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "Cast64BitTarget",
                $"DXIL 64-bit cast target ({dstTy.Kind} {dstTy.BitWidth}) is not supported in SPIR-V 1.0.");
        }

        switch (inst.SubOpcode)
        {
            case 0: // TRUNC
            {
                uint u = _ctx.CoerceScalar(src, SpvScalarKind.Uint);
                if (dstTy.BitWidth == 1)
                {
                    uint bit = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, bit, u, _ctx.CUint1);
                    uint b = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.INotEqual, _ctx.TBool, b, bit, _ctx.CUint0);
                    return new SpvVal(b, SpvScalarKind.Bool, 1);
                }
                uint mask = (1u << dstTy.BitWidth) - 1u;
                uint m = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, m, u, _ctx.ConstU32(mask));
                return new SpvVal(m, SpvScalarKind.Uint, dstTy.BitWidth);
            }
            case 1: // ZEXT
            {
                if (src.ScalarKind == SpvScalarKind.Bool)
                {
                    uint sel = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUint, sel, src.Id, _ctx.CUint1, _ctx.CUint0);
                    return new SpvVal(sel, SpvScalarKind.Uint, dstTy.BitWidth);
                }
                uint u = _ctx.CoerceScalar(src, SpvScalarKind.Uint);
                if (src.BitWidth < 32)
                {
                    uint mask = (1u << src.BitWidth) - 1u;
                    uint m = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, m, u, _ctx.ConstU32(mask));
                    u = m;
                }
                return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
            }
            case 2: // SEXT
            {
                if (src.ScalarKind == SpvScalarKind.Bool)
                {
                    uint sel = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUint, sel, src.Id, _ctx.ConstU32(0xFFFFFFFFu), _ctx.CUint0);
                    return new SpvVal(sel, SpvScalarKind.Uint, dstTy.BitWidth);
                }
                uint u = _ctx.CoerceScalar(src, SpvScalarKind.Uint);
                if (src.BitWidth < 32)
                {
                    uint shift = _ctx.ConstU32((uint)(32 - src.BitWidth));
                    uint s = _ctx.BitcastToInt(u);
                    uint sl = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftLeftLogical, _ctx.TInt, sl, s, shift);
                    uint sr = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ShiftRightArithmetic, _ctx.TInt, sr, sl, shift);
                    u = _ctx.BitcastToUint(sr);
                }
                return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
            }
            case 3: // FPTOUI
            {
                uint f = _ctx.CoerceScalar(src, SpvScalarKind.Float);
                uint u = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ConvertFToU, _ctx.TUint, u, f);
                return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
            }
            case 4: // FPTOSI
            {
                uint f = _ctx.CoerceScalar(src, SpvScalarKind.Float);
                uint s = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ConvertFToS, _ctx.TInt, s, f);
                return new SpvVal(_ctx.BitcastToUint(s), SpvScalarKind.Uint, dstTy.BitWidth);
            }
            case 5: // UITOFP
            {
                uint u = _ctx.CoerceScalar(src, SpvScalarKind.Uint);
                uint f = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ConvertUToF, _ctx.TFloat, f, u);
                return new SpvVal(f, SpvScalarKind.Float, 32);
            }
            case 6: // SITOFP
            {
                uint u = _ctx.CoerceScalar(src, SpvScalarKind.Uint);
                uint s = _ctx.BitcastToInt(u);
                uint f = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ConvertSToF, _ctx.TFloat, f, s);
                return new SpvVal(f, SpvScalarKind.Float, 32);
            }
            case 7: // FPTRUNC (f32 -> f16 promoted to f32)
            case 8: // FPEXT (f16 -> f32)
                return new SpvVal(_ctx.CoerceScalar(src, SpvScalarKind.Float), SpvScalarKind.Float, 32);
            case 11: // BITCAST
            {
                if (dstTy.Kind == LlvmTypeKind.Half && src.ScalarKind == SpvScalarKind.Uint)
                {
                    uint u = _ctx.CoerceScalar(src, SpvScalarKind.Uint);
                    uint v2 = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec2, v2, _ctx.GlslExtId, SpirVGlslStd450Op.UnpackHalf2x16, u);
                    uint f = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, f, v2, 0u);
                    return new SpvVal(f, SpvScalarKind.Float, 32);
                }
                if (dstTy.Kind == LlvmTypeKind.Integer && dstTy.BitWidth == 16 && src.ScalarKind == SpvScalarKind.Float)
                {
                    uint f = _ctx.CoerceScalar(src, SpvScalarKind.Float);
                    uint v2 = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec2, v2, f, _ctx.CFloat0);
                    uint packed = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TUint, packed, _ctx.GlslExtId, SpirVGlslStd450Op.PackHalf2x16, v2);
                    uint lo = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.BitwiseAnd, _ctx.TUint, lo, packed, _ctx.ConstU32(0xFFFFu));
                    return new SpvVal(lo, SpvScalarKind.Uint, 16);
                }
                if (dstTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half)
                {
                    if (src.ScalarKind == SpvScalarKind.Float) return src;
                    uint f = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TFloat, f, _ctx.CoerceScalar(src, SpvScalarKind.Uint));
                    return new SpvVal(f, SpvScalarKind.Float, 32);
                }
                if (dstTy.Kind == LlvmTypeKind.Integer)
                {
                    if (src.ScalarKind == SpvScalarKind.Uint) return src;
                    uint u = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Bitcast, _ctx.TUint, u, _ctx.CoerceScalar(src, SpvScalarKind.Float));
                    return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
                }
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName, "BitcastTargetType", $"Unsupported DXIL bitcast target type '{dstTy.Kind}'.");
            }
            default:
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(
                    _ctx.StageName, "DXIL", $"cast({inst.SubOpcode})");
        }
    }

    private SpvVal EmitCmp(LlvmInstruction inst)
    {
        var a = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        var b = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
        uint pred = inst.SubOpcode;

        if (pred <= 15u) // FCmp
        {
            if (pred == 0u) return new SpvVal(_ctx.CBoolFalse, SpvScalarKind.Bool, 1);
            if (pred == 15u) return new SpvVal(_ctx.CBoolTrue, SpvScalarKind.Bool, 1);
            uint fa = _ctx.CoerceScalar(a, SpvScalarKind.Float);
            uint fb = _ctx.CoerceScalar(b, SpvScalarKind.Float);
            if (pred is 7u or 8u) // ORD / UNO
            {
                uint nanA = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IsNan, _ctx.TBool, nanA, fa);
                uint nanB = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IsNan, _ctx.TBool, nanB, fb);
                uint uno = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalOr, _ctx.TBool, uno, nanA, nanB);
                if (pred == 8u) return new SpvVal(uno, SpvScalarKind.Bool, 1);
                uint ord = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.LogicalNot, _ctx.TBool, ord, uno);
                return new SpvVal(ord, SpvScalarKind.Bool, 1);
            }
            uint spvOp = pred switch
            {
                1 => SpirVOp.FOrdEqual,
                2 => SpirVOp.FOrdGreaterThan,
                3 => SpirVOp.FOrdGreaterThanEqual,
                4 => SpirVOp.FOrdLessThan,
                5 => SpirVOp.FOrdLessThanEqual,
                6 => SpirVOp.FOrdNotEqual,
                9 => SpirVOp.FUnordEqual,
                10 => SpirVOp.FUnordGreaterThan,
                11 => SpirVOp.FUnordGreaterThanEqual,
                12 => SpirVOp.FUnordLessThan,
                13 => SpirVOp.FUnordLessThanEqual,
                14 => SpirVOp.FUnordNotEqual,
                _ => throw SpirVTranslationDiagnostics.UnsupportedOpcode(_ctx.StageName, "DXIL", $"FCmp({pred})")
            };
            uint r = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, spvOp, _ctx.TBool, r, fa, fb);
            return new SpvVal(r, SpvScalarKind.Bool, 1);
        }

        // ICmp (32..41)
        if (a.ScalarKind == SpvScalarKind.Bool && b.ScalarKind == SpvScalarKind.Bool && pred is 32 or 33)
        {
            uint r = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, pred == 32 ? SpirVOp.LogicalEqual : SpirVOp.LogicalNotEqual, _ctx.TBool, r, a.Id, b.Id);
            return new SpvVal(r, SpvScalarKind.Bool, 1);
        }

        uint ua = _ctx.CoerceScalar(a, SpvScalarKind.Uint);
        uint ub = _ctx.CoerceScalar(b, SpvScalarKind.Uint);
        uint ir = _ctx.AllocId();
        switch (pred)
        {
            case 32: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.IEqual, _ctx.TBool, ir, ua, ub); break;
            case 33: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.INotEqual, _ctx.TBool, ir, ua, ub); break;
            case 34: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.UGreaterThan, _ctx.TBool, ir, ua, ub); break;
            case 35: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.UGreaterThanEqual, _ctx.TBool, ir, ua, ub); break;
            case 36: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ULessThan, _ctx.TBool, ir, ua, ub); break;
            case 37: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ULessThanEqual, _ctx.TBool, ir, ua, ub); break;
            case 38: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SGreaterThan, _ctx.TBool, ir, _ctx.BitcastToInt(ua), _ctx.BitcastToInt(ub)); break;
            case 39: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SGreaterThanEqual, _ctx.TBool, ir, _ctx.BitcastToInt(ua), _ctx.BitcastToInt(ub)); break;
            case 40: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SLessThan, _ctx.TBool, ir, _ctx.BitcastToInt(ua), _ctx.BitcastToInt(ub)); break;
            case 41: SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SLessThanEqual, _ctx.TBool, ir, _ctx.BitcastToInt(ua), _ctx.BitcastToInt(ub)); break;
            default:
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(_ctx.StageName, "DXIL", $"ICmp({pred})");
        }
        return new SpvVal(ir, SpvScalarKind.Bool, 1);
    }

    private SpvVal EmitSelect(LlvmInstruction inst)
    {
        uint cond = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 0)), SpvScalarKind.Bool);
        var tv = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
        var fv = _ctx.EvalValue(_ctx.RequireOperand(inst, 2));
        var dstTy = _ctx.Module.GetType(inst.TypeId);
        if (dstTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half)
        {
            uint res = _ctx.AllocId();
            SpirVModuleBuilder.Emit(
                _ctx.FuncBody, SpirVOp.Select, _ctx.TFloat, res, cond,
                _ctx.CoerceScalar(tv, SpvScalarKind.Float), _ctx.CoerceScalar(fv, SpvScalarKind.Float));
            return new SpvVal(res, SpvScalarKind.Float, 32);
        }
        if (dstTy.Kind == LlvmTypeKind.Integer && dstTy.BitWidth == 1)
        {
            uint res = _ctx.AllocId();
            SpirVModuleBuilder.Emit(
                _ctx.FuncBody, SpirVOp.Select, _ctx.TBool, res, cond,
                _ctx.CoerceScalar(tv, SpvScalarKind.Bool), _ctx.CoerceScalar(fv, SpvScalarKind.Bool));
            return new SpvVal(res, SpvScalarKind.Bool, 1);
        }
        uint uRes = _ctx.AllocId();
        SpirVModuleBuilder.Emit(
            _ctx.FuncBody, SpirVOp.Select, _ctx.TUint, uRes, cond,
            _ctx.CoerceScalar(tv, SpvScalarKind.Uint), _ctx.CoerceScalar(fv, SpvScalarKind.Uint));
        return new SpvVal(uRes, SpvScalarKind.Uint, dstTy.BitWidth);
    }

    private SpvVal EmitExtractValue(LlvmInstruction inst)
    {
        var cur = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        foreach (int fieldIdx in inst.Indices)
        {
            if (!cur.IsAggregate || cur.Fields == null || (uint)fieldIdx >= (uint)cur.Fields.Length)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName, $"DXIL extractvalue index {fieldIdx} out of bounds.");
            }
            cur = cur.Fields[fieldIdx];
        }
        return cur;
    }

    private SpvVal EmitInsertValue(LlvmInstruction inst)
    {
        var agg = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        var elt = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
        if (inst.Indices.Length != 1 || !agg.IsAggregate || agg.Fields == null)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName, "NestedInsertValue", "Nested or non-aggregate DXIL insertvalue is not supported.");
        }
        int idx = inst.Indices[0];
        if ((uint)idx >= (uint)agg.Fields.Length)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName, $"DXIL insertvalue index {idx} out of bounds.");
        }
        var copy = (SpvVal[])agg.Fields.Clone();
        copy[idx] = elt;
        return agg with { Fields = copy };
    }

    private SpvVal EmitExtractElement(LlvmInstruction inst)
    {
        var vec = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        int idx = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 1));
        if (!vec.IsAggregate || vec.Fields == null || (uint)idx >= (uint)vec.Fields.Length)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName, $"DXIL extractelement index {idx} out of bounds.");
        }
        return vec.Fields[idx];
    }

    private SpvVal EmitInsertElement(LlvmInstruction inst)
    {
        var vec = _ctx.EvalValue(_ctx.RequireOperand(inst, 0));
        var elt = _ctx.EvalValue(_ctx.RequireOperand(inst, 1));
        int idx = _ctx.GetConstantInt32(_ctx.RequireOperand(inst, 2));
        if (!vec.IsAggregate || vec.Fields == null || (uint)idx >= (uint)vec.Fields.Length)
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName, $"DXIL insertelement index {idx} out of bounds.");
        }
        var copy = (SpvVal[])vec.Fields.Clone();
        copy[idx] = elt;
        return vec with { Fields = copy };
    }

    private SpvVal EmitDot(LlvmInstruction inst, int dims)
    {
        Span<uint> a = stackalloc uint[dims];
        Span<uint> b = stackalloc uint[dims];
        for (int i = 0; i < dims; i++)
        {
            a[i] = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1 + i)), SpvScalarKind.Float);
            b[i] = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 1 + dims + i)), SpvScalarKind.Float);
        }
        uint vecTy = dims switch { 2 => _ctx.TVec2, 3 => _ctx.TVec3, _ => _ctx.TVec4 };
        uint va = _ctx.AllocId();
        SpirVModuleBuilder.EmitPrefixed(_ctx.FuncBody, SpirVOp.CompositeConstruct, vecTy, va, a);
        uint vb = _ctx.AllocId();
        SpirVModuleBuilder.EmitPrefixed(_ctx.FuncBody, SpirVOp.CompositeConstruct, vecTy, vb, b);
        uint r = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Dot, _ctx.TFloat, r, va, vb);
        return new SpvVal(r, SpvScalarKind.Float, 32);
    }

    private SpvVal EmitGlslUnaryF32(uint glslOp, int argId)
    {
        uint f = _ctx.CoerceScalar(_ctx.EvalValue(argId), SpvScalarKind.Float);
        uint r = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TFloat, r, _ctx.GlslExtId, glslOp, f);
        return new SpvVal(r, SpvScalarKind.Float, 32);
    }

    private SpvVal EmitGlslBinaryF32(uint glslOp, int aId, int bId)
    {
        uint a = _ctx.CoerceScalar(_ctx.EvalValue(aId), SpvScalarKind.Float);
        uint b = _ctx.CoerceScalar(_ctx.EvalValue(bId), SpvScalarKind.Float);
        uint r = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TFloat, r, _ctx.GlslExtId, glslOp, a, b);
        return new SpvVal(r, SpvScalarKind.Float, 32);
    }

    private SpvVal EmitGlslBinaryS32(uint glslOp, int aId, int bId)
    {
        uint a = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(aId), SpvScalarKind.Uint));
        uint b = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(bId), SpvScalarKind.Uint));
        uint s = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TInt, s, _ctx.GlslExtId, glslOp, a, b);
        return new SpvVal(_ctx.BitcastToUint(s), SpvScalarKind.Uint, 32);
    }

    private SpvVal EmitGlslBinaryU32(uint glslOp, int aId, int bId)
    {
        uint a = _ctx.CoerceScalar(_ctx.EvalValue(aId), SpvScalarKind.Uint);
        uint b = _ctx.CoerceScalar(_ctx.EvalValue(bId), SpvScalarKind.Uint);
        uint r = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TUint, r, _ctx.GlslExtId, glslOp, a, b);
        return new SpvVal(r, SpvScalarKind.Uint, 32);
    }
}
