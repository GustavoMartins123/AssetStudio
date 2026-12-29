using System;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Emits SPIR-V floating-point, integer, bitwise, shift, bitfield, comparison,
/// type conversion, half-float, conditional move, and alias-safe swap instructions.
/// </summary>
internal sealed class DxbcSpirVAluEmitter(
    DxbcSpirVTranslationContext ctx,
    DxbcSpirVOperandCodec codec)
{
    private readonly DxbcSpirVTranslationContext _ctx = ctx;
    private readonly DxbcSpirVOperandCodec _codec = codec;

    internal void EmitMov(DxbcInstruction inst) =>
        _codec.StoreFloat4(inst.Operands[0], _codec.LoadFloat4(inst.Operands[1]), inst.Saturate);

    internal void EmitMovC(DxbcInstruction inst)
    {
        uint condU = _codec.LoadUint4(inst.Operands[1]);
        uint a = _codec.LoadFloat4(inst.Operands[2]);
        uint b = _codec.LoadFloat4(inst.Operands[3]);
        uint cmp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.INotEqual, _ctx.TBvec4, cmp, condU, _ctx.CUvec4Zero);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TVec4, res, cmp, a, b);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitSwapC(DxbcInstruction inst)
    {
        // DXBC SM5 swapc dst0, dst1, src0, src1, src2:
        // Component-wise: if (src0 != 0) { dst0 = src2; dst1 = src1; } else { dst0 = src1; dst1 = src2; }
        // Load all sources before storing either destination so dst/src register aliasing stays exact.
        uint condU = _codec.LoadUint4(inst.Operands[2]);
        uint cmp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.INotEqual, _ctx.TBvec4, cmp, condU, _ctx.CUvec4Zero);

        bool hasModifiers = inst.Operands[3].Negate || inst.Operands[3].Absolute
            || inst.Operands[4].Negate || inst.Operands[4].Absolute;
        if (!hasModifiers)
        {
            uint aU = _codec.LoadUint4(inst.Operands[3]);
            uint bU = _codec.LoadUint4(inst.Operands[4]);
            if (inst.Operands[0].Type != DxbcOperandType.Null)
            {
                uint res0 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUvec4, res0, cmp, bU, aU);
                _codec.StoreUint4(inst.Operands[0], res0);
            }
            if (inst.Operands[1].Type != DxbcOperandType.Null)
            {
                uint res1 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUvec4, res1, cmp, aU, bU);
                _codec.StoreUint4(inst.Operands[1], res1);
            }
        }
        else
        {
            uint a = _codec.LoadFloat4(inst.Operands[3]);
            uint b = _codec.LoadFloat4(inst.Operands[4]);
            if (inst.Operands[0].Type != DxbcOperandType.Null)
            {
                uint res0 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TVec4, res0, cmp, b, a);
                _codec.StoreFloat4(inst.Operands[0], res0, inst.Saturate);
            }
            if (inst.Operands[1].Type != DxbcOperandType.Null)
            {
                uint res1 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TVec4, res1, cmp, a, b);
                _codec.StoreFloat4(inst.Operands[1], res1, inst.Saturate);
            }
        }
    }

    private const uint GlslStd450NMin = 79u;
    private const uint GlslStd450NMax = 80u;
    private const uint GlslStd450NClamp = 81u;

    internal void EmitBinaryFloat(DxbcInstruction inst, uint spirvOp)
    {
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint b = _codec.LoadFloat4(inst.Operands[2]);
        uint res = _ctx.AllocId();
        if ((_ctx.Program.UsesDiscard && inst.Opcode is DxbcOpcode.Div or DxbcOpcode.Mul) || inst.PreciseMask != 0)
        {
            _ctx.Decorate(res, SpirVDecoration.NoContraction);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spirvOp, _ctx.TVec4, res, a, b);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitMad(DxbcInstruction inst)
    {
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint b = _codec.LoadFloat4(inst.Operands[2]);
        uint c = _codec.LoadFloat4(inst.Operands[3]);
        uint prod = _ctx.AllocId();
        uint sum = _ctx.AllocId();
        if (_ctx.Program.UsesDiscard || inst.PreciseMask != 0)
        {
            _ctx.Decorate(prod, SpirVDecoration.NoContraction);
            _ctx.Decorate(sum, SpirVDecoration.NoContraction);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.FMul, _ctx.TVec4, prod, a, b);
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.FAdd, _ctx.TVec4, sum, prod, c);
        _codec.StoreFloat4(inst.Operands[0], sum, inst.Saturate);
    }

    internal void EmitRcp(DxbcInstruction inst)
    {
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint res = _ctx.AllocId();
        if (_ctx.Program.UsesDiscard || inst.PreciseMask != 0)
        {
            _ctx.Decorate(res, SpirVDecoration.NoContraction);
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.FDiv, _ctx.TVec4, res, _ctx.CVec4One, a);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitGlslUnaryFloat(DxbcInstruction inst, uint glslOp)
    {
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec4, res, _ctx.GlslExtId, glslOp, a);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitGlslBinaryFloat(DxbcInstruction inst, uint glslOp)
    {
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint b = _codec.LoadFloat4(inst.Operands[2]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec4, res, _ctx.GlslExtId, glslOp, a, b);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitUnaryFloatOp(DxbcInstruction inst, uint spirvOp)
    {
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spirvOp, _ctx.TVec4, res, a);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitDot(DxbcInstruction inst, int dims)
    {
        var body = _ctx.FuncBody;
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint b = _codec.LoadFloat4(inst.Operands[2]);
        uint dot;
        if (dims == 4)
        {
            dot = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Dot, _ctx.TFloat, dot, a, b);
        }
        else if (dims == 3)
        {
            uint a3 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.VectorShuffle, _ctx.TVec3, a3, a, a, 0u, 1u, 2u);
            uint b3 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.VectorShuffle, _ctx.TVec3, b3, b, b, 0u, 1u, 2u);
            dot = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Dot, _ctx.TFloat, dot, a3, b3);
        }
        else
        {
            uint a2 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.VectorShuffle, _ctx.TVec2, a2, a, a, 0u, 1u);
            uint b2 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.VectorShuffle, _ctx.TVec2, b2, b, b, 0u, 1u);
            dot = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Dot, _ctx.TFloat, dot, a2, b2);
        }
        uint splat = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, splat, dot, dot, dot, dot);
        _codec.StoreFloat4(inst.Operands[0], splat, inst.Saturate);
    }

    internal void EmitSinCos(DxbcInstruction inst)
    {
        uint angle = _codec.LoadFloat4(inst.Operands[2]);
        if (inst.Operands[0].Type != DxbcOperandType.Null)
        {
            uint s = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec4, s, _ctx.GlslExtId, SpirVGlslStd450Op.Sin, angle);
            _codec.StoreFloat4(inst.Operands[0], s, inst.Saturate);
        }
        if (inst.Operands[1].Type != DxbcOperandType.Null)
        {
            uint c = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, _ctx.TVec4, c, _ctx.GlslExtId, SpirVGlslStd450Op.Cos, angle);
            _codec.StoreFloat4(inst.Operands[1], c, inst.Saturate);
        }
    }

    internal void EmitFloatCompare(DxbcInstruction inst, uint spirvCmpOp)
    {
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        uint b = _codec.LoadFloat4(inst.Operands[2]);
        uint cmp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spirvCmpOp, _ctx.TBvec4, cmp, a, b);
        uint mask = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUvec4, mask, cmp, _ctx.CUvec4AllOnes, _ctx.CUvec4Zero);
        _codec.StoreUint4(inst.Operands[0], mask);
    }

    internal void EmitIntCompare(DxbcInstruction inst, uint spirvCmpOp, bool signed)
    {
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint b = signed ? _codec.LoadInt4(inst.Operands[2]) : _codec.LoadUint4(inst.Operands[2]);
        uint cmp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spirvCmpOp, _ctx.TBvec4, cmp, a, b);
        uint mask = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.Select, _ctx.TUvec4, mask, cmp, _ctx.CUvec4AllOnes, _ctx.CUvec4Zero);
        _codec.StoreUint4(inst.Operands[0], mask);
    }

    internal void EmitConvertFloatToInt(DxbcInstruction inst, bool signed)
    {
        var body = _ctx.FuncBody;
        uint a = _codec.LoadFloat4(inst.Operands[1]);
        if (signed)
        {
            uint minF = _ctx.ConstF32(-2147483648.0f);
            uint maxSafeF = _ctx.ConstF32(BitConverter.Int32BitsToSingle(0x4EFFFFFF));
            uint posLimitF = _ctx.ConstF32(2147483648.0f);
            uint vMinF = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TVec4, vMinF, minF, minF, minF, minF);
            uint vMaxSafeF = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TVec4, vMaxSafeF, maxSafeF, maxSafeF, maxSafeF, maxSafeF);
            uint vPosLimitF = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TVec4, vPosLimitF, posLimitF, posLimitF, posLimitF, posLimitF);

            uint cIntMin = _ctx.ConstS32(int.MinValue);
            uint cIntMax = _ctx.ConstS32(int.MaxValue);
            uint vIntMin = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TIvec4, vIntMin, cIntMin, cIntMin, cIntMin, cIntMin);
            uint vIntMax = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TIvec4, vIntMax, cIntMax, cIntMax, cIntMax, cIntMax);
            uint vZeroI = _codec.Bitcast(_ctx.TIvec4, _ctx.CUvec4Zero);

            uint isNan = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.IsNan, _ctx.TBvec4, isNan, a);
            uint zeroed = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TVec4, zeroed, isNan, _ctx.CVec4Zero, a);
            uint safeA = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TVec4, safeA, _ctx.GlslExtId, GlslStd450NClamp, zeroed, vMinF, vMaxSafeF);
            uint converted = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ConvertFToS, _ctx.TIvec4, converted, safeA);

            uint isGeMax = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.FOrdGreaterThanEqual, _ctx.TBvec4, isGeMax, a, vPosLimitF);
            uint isLeMin = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.FOrdLessThanEqual, _ctx.TBvec4, isLeMin, a, vMinF);
            uint hiSel = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TIvec4, hiSel, isGeMax, vIntMax, converted);
            uint loSel = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TIvec4, loSel, isLeMin, vIntMin, hiSel);
            uint res = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TIvec4, res, isNan, vZeroI, loSel);
            _codec.StoreInt4(inst.Operands[0], res);
        }
        else
        {
            uint maxSafeU = _ctx.ConstF32(BitConverter.Int32BitsToSingle(0x4F7FFFFF));
            uint posLimitU = _ctx.ConstF32(4294967296.0f);
            uint vMaxSafeU = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TVec4, vMaxSafeU, maxSafeU, maxSafeU, maxSafeU, maxSafeU);
            uint vPosLimitU = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TVec4, vPosLimitU, posLimitU, posLimitU, posLimitU, posLimitU);

            uint isPos = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.FOrdGreaterThan, _ctx.TBvec4, isPos, a, _ctx.CVec4Zero);
            uint clamped = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TVec4, clamped, _ctx.GlslExtId, GlslStd450NMin, a, vMaxSafeU);
            uint safeA = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TVec4, safeA, isPos, clamped, _ctx.CVec4Zero);
            uint converted = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ConvertFToU, _ctx.TUvec4, converted, safeA);

            uint isGeMax = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.FOrdGreaterThanEqual, _ctx.TBvec4, isGeMax, a, vPosLimitU);
            uint res = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUvec4, res, isGeMax, _ctx.CUvec4AllOnes, converted);
            _codec.StoreUint4(inst.Operands[0], res);
        }
    }

    internal void EmitConvertIntToFloat(DxbcInstruction inst, bool signed)
    {
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, signed ? SpirVOp.ConvertSToF : SpirVOp.ConvertUToF, _ctx.TVec4, res, a);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitF16ToF32(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        uint srcU = _codec.LoadUint4(inst.Operands[1]);
        Span<uint> comps = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            uint sc = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, sc, srcU, c);
            uint unpacked = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TVec2, unpacked, _ctx.GlslExtId, SpirVGlslStd450Op.UnpackHalf2x16, sc);
            uint f = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, f, unpacked, 0u);
            comps[(int)c] = f;
        }
        uint v = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, v, comps[0], comps[1], comps[2], comps[3]);
        _codec.StoreFloat4(inst.Operands[0], v, inst.Saturate);
    }

    internal void EmitF32ToF16(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        uint srcF = _codec.LoadFloat4(inst.Operands[1]);
        Span<uint> comps = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            uint sf = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, sf, srcF, c);
            uint pair = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec2, pair, sf, _ctx.CFloat0);
            uint packed = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TUint, packed, _ctx.GlslExtId, SpirVGlslStd450Op.PackHalf2x16, pair);
            uint low16 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.BitwiseAnd, _ctx.TUint, low16, packed, _ctx.ConstU32(0xFFFFu));
            comps[(int)c] = low16;
        }
        uint uv = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uv, comps[0], comps[1], comps[2], comps[3]);
        _codec.StoreUint4(inst.Operands[0], uv);
    }

    internal void EmitBinaryInt(DxbcInstruction inst, uint spirvOp, bool signed)
    {
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint b = signed ? _codec.LoadInt4(inst.Operands[2]) : _codec.LoadUint4(inst.Operands[2]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spirvOp, ty, res, a, b);
        if (signed) _codec.StoreInt4(inst.Operands[0], res);
        else _codec.StoreUint4(inst.Operands[0], res);
    }

    internal void EmitUnaryInt(DxbcInstruction inst, uint spirvOp, bool signed)
    {
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spirvOp, ty, res, a);
        if (signed) _codec.StoreInt4(inst.Operands[0], res);
        else _codec.StoreUint4(inst.Operands[0], res);
    }

    internal void EmitGlslUnaryInt(DxbcInstruction inst, uint glslOp, bool signed)
    {
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, ty, res, _ctx.GlslExtId, glslOp, a);
        if (signed) _codec.StoreInt4(inst.Operands[0], res);
        else _codec.StoreUint4(inst.Operands[0], res);
    }

    internal void EmitGlslBinaryInt(DxbcInstruction inst, uint glslOp, bool signed)
    {
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint b = signed ? _codec.LoadInt4(inst.Operands[2]) : _codec.LoadUint4(inst.Operands[2]);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ExtInst, ty, res, _ctx.GlslExtId, glslOp, a, b);
        if (signed) _codec.StoreInt4(inst.Operands[0], res);
        else _codec.StoreUint4(inst.Operands[0], res);
    }

    internal void EmitShift(DxbcInstruction inst, uint spirvOp, bool signed)
    {
        var body = _ctx.FuncBody;
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint shift = _codec.LoadUint4(inst.Operands[2]);
        uint c31 = _ctx.ConstU32(31u);
        uint mask31 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, mask31, c31, c31, c31, c31);
        uint clampedShift = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.BitwiseAnd, _ctx.TUvec4, clampedShift, shift, mask31);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, spirvOp, ty, res, a, clampedShift);
        if (signed) _codec.StoreInt4(inst.Operands[0], res);
        else _codec.StoreUint4(inst.Operands[0], res);
    }

    internal void EmitIMad(DxbcInstruction inst, bool signed)
    {
        var body = _ctx.FuncBody;
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint b = signed ? _codec.LoadInt4(inst.Operands[2]) : _codec.LoadUint4(inst.Operands[2]);
        uint c = signed ? _codec.LoadInt4(inst.Operands[3]) : _codec.LoadUint4(inst.Operands[3]);
        uint prod = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.IMul, ty, prod, a, b);
        uint sum = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, ty, sum, prod, c);
        if (signed) _codec.StoreInt4(inst.Operands[0], sum);
        else _codec.StoreUint4(inst.Operands[0], sum);
    }

    internal void EmitMulExtended(DxbcInstruction inst, bool signed)
    {
        var body = _ctx.FuncBody;
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint a = signed ? _codec.LoadInt4(inst.Operands[2]) : _codec.LoadUint4(inst.Operands[2]);
        uint b = signed ? _codec.LoadInt4(inst.Operands[3]) : _codec.LoadUint4(inst.Operands[3]);
        if (inst.Operands[0].Type == DxbcOperandType.Null && inst.Operands[1].Type != DxbcOperandType.Null)
        {
            uint lo = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.IMul, ty, lo, a, b);
            if (signed) _codec.StoreInt4(inst.Operands[1], lo);
            else _codec.StoreUint4(inst.Operands[1], lo);
            return;
        }
        uint resStruct = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeStruct, resStruct, ty, ty);
        uint pair = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, signed ? SpirVOp.SMulExtended : SpirVOp.UMulExtended, resStruct, pair, a, b);
        if (inst.Operands[1].Type != DxbcOperandType.Null)
        {
            uint lo = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, ty, lo, pair, 0u);
            if (signed) _codec.StoreInt4(inst.Operands[1], lo);
            else _codec.StoreUint4(inst.Operands[1], lo);
        }
        if (inst.Operands[0].Type != DxbcOperandType.Null)
        {
            uint hi = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, ty, hi, pair, 1u);
            if (signed) _codec.StoreInt4(inst.Operands[0], hi);
            else _codec.StoreUint4(inst.Operands[0], hi);
        }
    }

    internal void EmitUDiv(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        uint a = _codec.LoadUint4(inst.Operands[2]);
        uint b = _codec.LoadUint4(inst.Operands[3]);
        uint isZero = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.IEqual, _ctx.TBvec4, isZero, b, _ctx.CUvec4Zero);
        uint cOne = _ctx.ConstU32(1u);
        uint vOne = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TUvec4, vOne, cOne, cOne, cOne, cOne);
        uint safeB = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TUvec4, safeB, _ctx.GlslExtId, SpirVGlslStd450Op.UMax, b, vOne);
        if (inst.Operands[0].Type != DxbcOperandType.Null)
        {
            uint qRaw = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.UDiv, _ctx.TUvec4, qRaw, a, safeB);
            uint q = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUvec4, q, isZero, _ctx.CUvec4AllOnes, qRaw);
            _codec.StoreUint4(inst.Operands[0], q);
        }
        if (inst.Operands[1].Type != DxbcOperandType.Null)
        {
            uint rRaw = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.UMod, _ctx.TUvec4, rRaw, a, safeB);
            uint r = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUvec4, r, isZero, _ctx.CUvec4AllOnes, rRaw);
            _codec.StoreUint4(inst.Operands[1], r);
        }
    }

    internal void EmitAddCarrySubBorrow(DxbcInstruction inst, bool isAdd)
    {
        var body = _ctx.FuncBody;
        uint a = _codec.LoadUint4(inst.Operands[2]);
        uint b = _codec.LoadUint4(inst.Operands[3]);
        uint resStruct = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.TypeStruct, resStruct, _ctx.TUvec4, _ctx.TUvec4);
        uint pair = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, isAdd ? SpirVOp.IAddCarry : SpirVOp.ISubBorrow, resStruct, pair, a, b);
        if (inst.Operands[0].Type != DxbcOperandType.Null)
        {
            uint sum = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUvec4, sum, pair, 0u);
            _codec.StoreUint4(inst.Operands[0], sum);
        }
        if (inst.Operands[1].Type != DxbcOperandType.Null)
        {
            uint carry = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUvec4, carry, pair, 1u);
            _codec.StoreUint4(inst.Operands[1], carry);
        }
    }

    internal void EmitFirstBitHi(DxbcInstruction inst, bool signed)
    {
        var body = _ctx.FuncBody;
        uint a = signed ? _codec.LoadInt4(inst.Operands[1]) : _codec.LoadUint4(inst.Operands[1]);
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint msb = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, ty, msb, _ctx.GlslExtId, signed ? SpirVGlslStd450Op.FindSMsb : SpirVGlslStd450Op.FindUMsb, a);
        uint msbI = signed ? msb : _codec.Bitcast(_ctx.TIvec4, msb);
        uint c31 = _ctx.ConstS32(31);
        uint v31 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TIvec4, v31, c31, c31, c31, c31);
        uint cNeg1 = _ctx.ConstS32(-1);
        uint vNeg1 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TIvec4, vNeg1, cNeg1, cNeg1, cNeg1, cNeg1);
        uint isNeg = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.SLessThan, _ctx.TBvec4, isNeg, msbI, _codec.Bitcast(_ctx.TIvec4, _ctx.CUvec4Zero));
        uint fromMsb = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.ISub, _ctx.TIvec4, fromMsb, v31, msbI);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TIvec4, res, isNeg, vNeg1, fromMsb);
        _codec.StoreInt4(inst.Operands[0], res);
    }

    internal void EmitBitFieldExtract(DxbcInstruction inst, bool signed)
    {
        var body = _ctx.FuncBody;
        uint width = _codec.LoadUint4(inst.Operands[1]);
        uint offset = _codec.LoadUint4(inst.Operands[2]);
        uint src = signed ? _codec.LoadInt4(inst.Operands[3]) : _codec.LoadUint4(inst.Operands[3]);
        uint ty = signed ? _ctx.TIvec4 : _ctx.TUvec4;
        uint scalarTy = signed ? _ctx.TInt : _ctx.TUint;
        uint scalarZero = signed ? _ctx.CInt0 : _ctx.CUint0;
        uint c31 = _ctx.ConstU32(31u);
        uint c32 = _ctx.ConstU32(32u);
        Span<uint> comps = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            uint s = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, scalarTy, s, src, c);
            uint o = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, o, offset, c);
            uint w = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, width, c);
            uint oM = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.BitwiseAnd, _ctx.TUint, oM, o, c31);
            uint wRaw = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.BitwiseAnd, _ctx.TUint, wRaw, w, c31);
            uint maxW = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ISub, _ctx.TUint, maxW, c32, oM);
            uint wM = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TUint, wM, _ctx.GlslExtId, SpirVGlslStd450Op.UMin, wRaw, maxW);
            uint isZeroW = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.IEqual, _ctx.TBool, isZeroW, wM, _ctx.CUint0);
            uint raw = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, signed ? SpirVOp.BitFieldSExtract : SpirVOp.BitFieldUExtract, scalarTy, raw, s, oM, wM);
            uint r = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, scalarTy, r, isZeroW, scalarZero, raw);
            comps[(int)c] = r;
        }
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, ty, res, comps[0], comps[1], comps[2], comps[3]);
        if (signed) _codec.StoreInt4(inst.Operands[0], res);
        else _codec.StoreUint4(inst.Operands[0], res);
    }

    internal void EmitBitFieldInsert(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        uint width = _codec.LoadUint4(inst.Operands[1]);
        uint offset = _codec.LoadUint4(inst.Operands[2]);
        uint insert = _codec.LoadUint4(inst.Operands[3]);
        uint baseVal = _codec.LoadUint4(inst.Operands[4]);
        uint c31 = _ctx.ConstU32(31u);
        uint c32 = _ctx.ConstU32(32u);
        Span<uint> comps = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            uint b = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, b, baseVal, c);
            uint ins = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, ins, insert, c);
            uint o = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, o, offset, c);
            uint w = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, width, c);
            uint oM = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.BitwiseAnd, _ctx.TUint, oM, o, c31);
            uint wRaw = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.BitwiseAnd, _ctx.TUint, wRaw, w, c31);
            uint maxW = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ISub, _ctx.TUint, maxW, c32, oM);
            uint wM = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TUint, wM, _ctx.GlslExtId, SpirVGlslStd450Op.UMin, wRaw, maxW);
            uint isZeroW = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.IEqual, _ctx.TBool, isZeroW, wM, _ctx.CUint0);
            uint raw = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.BitFieldInsert, _ctx.TUint, raw, b, ins, oM, wM);
            uint r = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUint, r, isZeroW, b, raw);
            comps[(int)c] = r;
        }
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, res, comps[0], comps[1], comps[2], comps[3]);
        _codec.StoreUint4(inst.Operands[0], res);
    }
}
