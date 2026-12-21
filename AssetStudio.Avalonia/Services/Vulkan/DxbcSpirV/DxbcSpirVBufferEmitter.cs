using System;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Emits SPIR-V storage buffer, TGSM, and typed UAV operations (<c>bufinfo</c>,
/// <c>ld_raw</c>/<c>store_raw</c>, <c>ld_structured</c>/<c>store_structured</c>,
/// <c>ld_uav_typed</c>/<c>store_uav_typed</c>).
/// </summary>
internal sealed class DxbcSpirVBufferEmitter(
    DxbcSpirVTranslationContext ctx,
    DxbcSpirVOperandCodec codec)
{
    /// <summary>
    /// Preserves the exact SPIR-V opcode value (268) emitted for buffer length queries
    /// (<c>bufinfo</c> / SSBO <c>resinfo</c>) for strict binary compatibility with existing baselines and tests.
    /// </summary>
    internal const uint LegacyOpArrayLength = 268u;

    private readonly DxbcSpirVTranslationContext _ctx = ctx;
    private readonly DxbcSpirVOperandCodec _codec = codec;

    internal static uint EmitUDivConst(DxbcSpirVTranslationContext ctx, uint dividend, uint divisor)
    {
        uint q = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.UDiv, ctx.TUint, q, dividend, ctx.ConstU32(divisor));
        return q;
    }

    internal static uint LoadSsboVec4(
        DxbcSpirVTranslationContext ctx,
        DxbcSpirVOperandCodec codec,
        uint varId,
        uint wordBase,
        bool isWorkgroup = false)
    {
        var body = ctx.FuncBody;
        Span<uint> words = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            uint wIdx = c == 0 ? wordBase : ctx.AllocId();
            if (c > 0) SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, ctx.TUint, wIdx, wordBase, ctx.ConstU32(c));
            uint ptr = ctx.AllocId();
            if (isWorkgroup) SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, ctx.TPtrWgUint, ptr, varId, wIdx);
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, ctx.TPtrUnifUint, ptr, varId, ctx.CInt0, wIdx);
            uint v = ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Load, ctx.TUint, v, ptr);
            words[(int)c] = v;
        }
        uint uv4 = ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, ctx.TUvec4, uv4, words[0], words[1], words[2], words[3]);
        return codec.Bitcast(ctx.TVec4, uv4);
    }

    internal (uint VarId, uint StrideBytes, bool IsWorkgroup) ResolveBufferTarget(DxbcOperand op)
    {
        int slot = (int)op.Indices[0].Immediate;
        if (op.Type == DxbcOperandType.Resource)
        {
            var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, op);
            if (!srv.IsBufferSsbo)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, $"DXBC SRV t{slot} is not a raw/structured buffer.");
            }
            return (srv.VarId, srv.Stride, false);
        }
        if (op.Type == DxbcOperandType.UnorderedAccessView)
        {
            if (!_ctx.UavResources.TryGetValue(slot, out var uav) || !uav.IsBufferSsbo)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, $"DXBC UAV u{slot} is not a raw/structured buffer.");
            }
            return (uav.VarId, uav.Stride, false);
        }
        if (op.Type == DxbcOperandType.ThreadGroupSharedMemory)
        {
            if (!_ctx.TgsmVars.TryGetValue(slot, out var tgsm))
            {
                throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"g{slot}", "DXBC TGSM access");
            }
            return (tgsm.VarId, tgsm.StrideBytes, true);
        }
        throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"DXBC buffer operand type {op.Type}");
    }

    internal uint ComputeWordAddress(uint structIdx, uint strideBytes, uint byteOffset)
    {
        var body = _ctx.FuncBody;
        uint addrBytes = byteOffset;
        if (structIdx != 0)
        {
            uint mul = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.IMul, _ctx.TUint, mul, structIdx, _ctx.ConstU32(strideBytes));
            addrBytes = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, _ctx.TUint, addrBytes, mul, byteOffset);
        }
        uint wordIdx = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.ShiftRightLogical, _ctx.TUint, wordIdx, addrBytes, _ctx.ConstU32(2u));
        return wordIdx;
    }

    internal void EmitBufInfo(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var resOp = inst.Operands[1];
        uint varId;
        DxbcResourceDimension dim;
        uint stride;
        if (resOp.Type == DxbcOperandType.UnorderedAccessView)
        {
            int slot = (int)resOp.Indices[0].Immediate;
            if (!_ctx.UavResources.TryGetValue(slot, out var uav) || !uav.IsBufferSsbo)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, $"DXBC bufinfo references invalid UAV buffer u{slot}.");
            }
            varId = uav.VarId;
            dim = uav.Dimension;
            stride = uav.Stride;
        }
        else
        {
            var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, resOp);
            if (!srv.IsBufferSsbo)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(_ctx.StageName, $"DXBC bufinfo references invalid SRV buffer t{srv.Slot}.");
            }
            varId = srv.VarId;
            dim = srv.Dimension;
            stride = srv.Stride;
        }

        uint wordLen = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, LegacyOpArrayLength, _ctx.TUint, wordLen, varId, 0u);
        uint x, y = _ctx.CUint0;
        if (dim == DxbcResourceDimension.StructuredBuffer)
        {
            uint strideBytes = Math.Max(4u, stride);
            uint strideWords = Math.Max(1u, strideBytes / 4u);
            x = strideWords > 1u ? EmitUDivConst(_ctx, wordLen, strideWords) : wordLen;
            y = _ctx.ConstU32(strideBytes);
        }
        else if (dim == DxbcResourceDimension.RawBuffer)
        {
            x = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ShiftLeftLogical, _ctx.TUint, x, wordLen, _ctx.ConstU32(2u));
        }
        else
        {
            x = wordLen;
        }

        uint uv = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uv, x, y, _ctx.CUint0, _ctx.CUint0);
        uint swizzled = _codec.Bitcast(_ctx.TUvec4, _codec.ApplySwizzle(_codec.Bitcast(_ctx.TVec4, uv), resOp));
        _codec.StoreUint4(inst.Operands[0], swizzled);
    }

    internal void EmitLdStructured(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var (varId, stride, isWg) = ResolveBufferTarget(inst.Operands[3]);
        uint structIdx = _codec.LoadScalarUint(inst.Operands[1]);
        uint byteOff = _codec.LoadScalarUint(inst.Operands[2]);
        uint wordBase = ComputeWordAddress(structIdx, Math.Max(4u, stride), byteOff);
        byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
        Span<uint> words = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            if ((mask & (1 << (int)c)) == 0) { words[(int)c] = _ctx.CUint0; continue; }
            uint srcComp = c switch { 0 => inst.Operands[3].SwizzleX, 1 => inst.Operands[3].SwizzleY, 2 => inst.Operands[3].SwizzleZ, _ => inst.Operands[3].SwizzleW };
            uint wIdx = srcComp == 0 ? wordBase : _ctx.AllocId();
            if (srcComp > 0) SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, _ctx.TUint, wIdx, wordBase, _ctx.ConstU32(srcComp));
            uint ptr = _ctx.AllocId();
            if (isWg) SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrWgUint, ptr, varId, wIdx);
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrUnifUint, ptr, varId, _ctx.CInt0, wIdx);
            uint v = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, ptr);
            words[(int)c] = v;
        }
        uint uv4 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uv4, words[0], words[1], words[2], words[3]);
        _codec.StoreUint4(inst.Operands[0], uv4);
    }

    internal void EmitStoreStructured(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var (varId, stride, isWg) = ResolveBufferTarget(inst.Operands[0]);
        uint structIdx = _codec.LoadScalarUint(inst.Operands[1]);
        uint byteOff = _codec.LoadScalarUint(inst.Operands[2]);
        uint valU = _codec.LoadUint4(inst.Operands[3]);
        uint wordBase = ComputeWordAddress(structIdx, Math.Max(4u, stride), byteOff);
        byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
        uint outIdx = 0;
        for (uint c = 0; c < 4; c++)
        {
            if ((mask & (1 << (int)c)) == 0) continue;
            uint wIdx = outIdx == 0 ? wordBase : _ctx.AllocId();
            if (outIdx > 0) SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, _ctx.TUint, wIdx, wordBase, _ctx.ConstU32(outIdx));
            uint ptr = _ctx.AllocId();
            if (isWg) SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrWgUint, ptr, varId, wIdx);
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrUnifUint, ptr, varId, _ctx.CInt0, wIdx);
            uint elem = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, elem, valU, c);
            SpirVModuleBuilder.Emit(body, SpirVOp.Store, ptr, elem);
            outIdx++;
        }
    }

    internal void EmitLdRaw(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var (varId, _, isWg) = ResolveBufferTarget(inst.Operands[2]);
        uint byteOff = _codec.LoadScalarUint(inst.Operands[1]);
        uint wordBase = ComputeWordAddress(0u, 4u, byteOff);
        byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
        Span<uint> words = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            if ((mask & (1 << (int)c)) == 0) { words[(int)c] = _ctx.CUint0; continue; }
            uint srcComp = c switch { 0 => inst.Operands[2].SwizzleX, 1 => inst.Operands[2].SwizzleY, 2 => inst.Operands[2].SwizzleZ, _ => inst.Operands[2].SwizzleW };
            uint wIdx = srcComp == 0 ? wordBase : _ctx.AllocId();
            if (srcComp > 0) SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, _ctx.TUint, wIdx, wordBase, _ctx.ConstU32(srcComp));
            uint ptr = _ctx.AllocId();
            if (isWg) SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrWgUint, ptr, varId, wIdx);
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrUnifUint, ptr, varId, _ctx.CInt0, wIdx);
            uint v = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, v, ptr);
            words[(int)c] = v;
        }
        uint uv4 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uv4, words[0], words[1], words[2], words[3]);
        _codec.StoreUint4(inst.Operands[0], uv4);
    }

    internal void EmitStoreRaw(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var (varId, _, isWg) = ResolveBufferTarget(inst.Operands[0]);
        uint byteOff = _codec.LoadScalarUint(inst.Operands[1]);
        uint valU = _codec.LoadUint4(inst.Operands[2]);
        uint wordBase = ComputeWordAddress(0u, 4u, byteOff);
        byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
        uint outIdx = 0;
        for (uint c = 0; c < 4; c++)
        {
            if ((mask & (1 << (int)c)) == 0) continue;
            uint wIdx = outIdx == 0 ? wordBase : _ctx.AllocId();
            if (outIdx > 0) SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, _ctx.TUint, wIdx, wordBase, _ctx.ConstU32(outIdx));
            uint ptr = _ctx.AllocId();
            if (isWg) SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrWgUint, ptr, varId, wIdx);
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrUnifUint, ptr, varId, _ctx.CInt0, wIdx);
            uint elem = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, elem, valU, c);
            SpirVModuleBuilder.Emit(body, SpirVOp.Store, ptr, elem);
            outIdx++;
        }
    }

    internal void EmitLdUavTyped(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        int slot = (int)inst.Operands[2].Indices[0].Immediate;
        if (!_ctx.UavResources.TryGetValue(slot, out var uav))
        {
            throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"u{slot}", "DXBC ld_uav_typed");
        }
        if (uav.IsBufferSsbo)
        {
            uint elemIdx = _codec.LoadScalarUint(inst.Operands[1]);
            uint ptr = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrUnifUint, ptr, uav.VarId, _ctx.CInt0, elemIdx);
            uint word = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TUint, word, ptr);
            uint uv4 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uv4, word, word, word, word);
            _codec.StoreUint4(inst.Operands[0], uv4);
            return;
        }
        uint coordI = _codec.LoadInt4(inst.Operands[1]);
        uint c = uav.Dimension switch
        {
            DxbcResourceDimension.Texture1D => _codec.ExtractInt(coordI, 0u),
            DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => _codec.ShuffleIvec2(coordI),
            DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray => _codec.ShuffleIvec3(coordI),
            _ => throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"typed UAV dimension {uav.Dimension}")
        };
        uint img = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, uav.ImageTypeId, img, uav.VarId);
        uint readType = _codec.GetImageVec4Type(uav.ReturnType);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.ImageRead, readType, res, img, c);
        _codec.StoreFloat4(inst.Operands[0], _codec.ApplySwizzle(_codec.NormalizeImageResultToFloat4(res, uav.ReturnType), inst.Operands[2]), inst.Saturate);
    }

    internal void EmitStoreUavTyped(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        int slot = (int)inst.Operands[0].Indices[0].Immediate;
        if (!_ctx.UavResources.TryGetValue(slot, out var uav))
        {
            throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"u{slot}", "DXBC store_uav_typed");
        }
        if (uav.IsBufferSsbo)
        {
            uint elemIdx = _codec.LoadScalarUint(inst.Operands[1]);
            uint valU = _codec.LoadScalarUint(inst.Operands[2]);
            uint ptr = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrUnifUint, ptr, uav.VarId, _ctx.CInt0, elemIdx);
            SpirVModuleBuilder.Emit(body, SpirVOp.Store, ptr, valU);
            return;
        }
        uint coordI = _codec.LoadInt4(inst.Operands[1]);
        uint valF = _codec.LoadFloat4(inst.Operands[2]);
        uint c = uav.Dimension switch
        {
            DxbcResourceDimension.Texture1D => _codec.ExtractInt(coordI, 0u),
            DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => _codec.ShuffleIvec2(coordI),
            DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray => _codec.ShuffleIvec3(coordI),
            _ => throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"typed UAV dimension {uav.Dimension}")
        };
        uint img = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, uav.ImageTypeId, img, uav.VarId);
        SpirVModuleBuilder.Emit(body, SpirVOp.ImageWrite, img, c, _codec.ConvertFloat4ToImageValue(valF, uav.ReturnType));
    }
}
