using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
    private readonly DxbcSpirVTranslationContext _ctx = ctx;
    private readonly DxbcSpirVOperandCodec _codec = codec;

    internal static uint EmitUDivConst(DxbcSpirVTranslationContext ctx, uint dividend, uint divisor)
    {
        uint q = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.UDiv, ctx.TUint, q, dividend, ctx.ConstU32(divisor));
        return q;
    }

    private static readonly ConditionalWeakTable<DxbcProgram, ConcurrentDictionary<(DxbcOperandType Type, int Slot), uint>> TypedBufferElementWordsCache = new();

    internal static uint GetTypedBufferElementWords(
        DxbcSpirVTranslationContext ctx,
        DxbcOperandType targetType,
        int slot,
        DxbcReturnType returnType,
        uint declaredStride)
    {
        if (declaredStride >= 4u && (declaredStride & 3u) == 0u)
        {
            return Math.Clamp(declaredStride / 4u, 1u, 4u);
        }

        if (returnType is not (DxbcReturnType.UInt or DxbcReturnType.SInt))
        {
            return 4u;
        }

        var perProgram = TypedBufferElementWordsCache.GetOrCreateValue(ctx.Program);
        return perProgram.GetOrAdd(
            (targetType, slot),
            static (k, program) => ComputeScalarIntegerTypedBufferWords(program, k.Type, k.Slot),
            ctx.Program);
    }

    internal static bool IsScalarIntegerTypedBuffer(
        DxbcSpirVTranslationContext ctx,
        DxbcOperandType targetType,
        int slot,
        DxbcReturnType returnType) =>
        returnType is DxbcReturnType.UInt or DxbcReturnType.SInt
        && GetTypedBufferElementWords(ctx, targetType, slot, returnType, declaredStride: 0u) == 1u;

    private static uint ComputeScalarIntegerTypedBufferWords(DxbcProgram program, DxbcOperandType targetType, int slot)
    {
        var instructions = program.Instructions;
        for (int i = 0; i < instructions.Count; i++)
        {
            var inst = instructions[i];
            if (inst.Opcode == DxbcOpcode.StoreUavTyped && inst.Operands.Length > 0)
            {
                var dst = inst.Operands[0];
                if (dst.Type == targetType && dst.Indices.Length > 0 && (int)dst.Indices[0].Immediate == slot)
                {
                    byte mask = dst.WriteMask == 0 ? (byte)0xF : dst.WriteMask;
                    if ((mask & 0xE) != 0)
                    {
                        return 4u;
                    }
                }
                continue;
            }

            if (inst.Opcode is DxbcOpcode.Ld or DxbcOpcode.LdUavTyped && inst.Operands.Length >= 3)
            {
                var src = inst.Operands[2];
                if (src.Type == targetType && src.Indices.Length > 0 && (int)src.Indices[0].Immediate == slot)
                {
                    if (src.SelectionMode == DxbcOperandSelectionMode.Select1)
                    {
                        if (src.SwizzleX != 0)
                        {
                            return 4u;
                        }
                    }
                    else if (src.SelectionMode == DxbcOperandSelectionMode.Swizzle)
                    {
                        byte dstMask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
                        if (((dstMask & 0x1) != 0 && src.SwizzleX != 0)
                            || ((dstMask & 0x2) != 0 && src.SwizzleY != 0)
                            || ((dstMask & 0x4) != 0 && src.SwizzleZ != 0)
                            || ((dstMask & 0x8) != 0 && src.SwizzleW != 0))
                        {
                            return 4u;
                        }
                    }
                    else
                    {
                        byte mask = src.WriteMask == 0 ? (byte)0xF : src.WriteMask;
                        if ((mask & 0xE) != 0)
                        {
                            return 4u;
                        }
                    }
                }
            }
        }

        return 1u;
    }

    internal static uint EmitTypedBufferWordBase(DxbcSpirVTranslationContext ctx, uint elemIdx, uint elementWords)
    {
        if (elementWords <= 1u) return elemIdx;
        uint wordBase = ctx.AllocId();
        if (elementWords == 2u)
        {
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.ShiftLeftLogical, ctx.TUint, wordBase, elemIdx, ctx.ConstU32(1u));
        }
        else if (elementWords == 4u)
        {
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.ShiftLeftLogical, ctx.TUint, wordBase, elemIdx, ctx.ConstU32(2u));
        }
        else
        {
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.IMul, ctx.TUint, wordBase, elemIdx, ctx.ConstU32(elementWords));
        }
        return wordBase;
    }

    internal static uint LoadSsboTypedElement(
        DxbcSpirVTranslationContext ctx,
        DxbcSpirVOperandCodec codec,
        uint varId,
        uint elemIdx,
        uint elementWords,
        DxbcReturnType returnType)
    {
        if (elementWords == 1u)
        {
            if (returnType is DxbcReturnType.UInt or DxbcReturnType.SInt)
            {
                return LoadSsboScalarSplat(ctx, codec, varId, elemIdx);
            }
        }
        uint wordBase = EmitTypedBufferWordBase(ctx, elemIdx, elementWords);
        if (elementWords >= 4u)
        {
            return LoadSsboVec4(ctx, codec, varId, wordBase);
        }
        var body = ctx.FuncBody;
        Span<uint> words = stackalloc uint[4];
        for (uint c = 0; c < 4; c++)
        {
            if (c >= elementWords)
            {
                words[(int)c] = ctx.CUint0;
                continue;
            }
            uint wIdx = c == 0 ? wordBase : ctx.AllocId();
            if (c > 0) SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, ctx.TUint, wIdx, wordBase, ctx.ConstU32(c));
            uint ptr = ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, ctx.TPtrSsboUint, ptr, varId, ctx.CInt0, wIdx);
            uint v = ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Load, ctx.TUint, v, ptr);
            words[(int)c] = v;
        }
        uint uv4 = ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, ctx.TUvec4, uv4, words[0], words[1], words[2], words[3]);
        return codec.Bitcast(ctx.TVec4, uv4);
    }

    internal static uint LoadSsboScalarSplat(
        DxbcSpirVTranslationContext ctx,
        DxbcSpirVOperandCodec codec,
        uint varId,
        uint wordIndex)
    {
        var body = ctx.FuncBody;
        uint ptr = ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, ctx.TPtrSsboUint, ptr, varId, ctx.CInt0, wordIndex);
        uint scalar = ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, ctx.TUint, scalar, ptr);
        uint uv4 = ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, ctx.TUvec4, uv4, scalar, scalar, scalar, scalar);
        return codec.Bitcast(ctx.TVec4, uv4);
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
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, ctx.TPtrSsboUint, ptr, varId, ctx.CInt0, wIdx);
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
        SpirVModuleBuilder.Emit(body, SpirVOp.ArrayLength, _ctx.TUint, wordLen, varId, 0u);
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
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrSsboUint, ptr, varId, _ctx.CInt0, wIdx);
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
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrSsboUint, ptr, varId, _ctx.CInt0, wIdx);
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
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrSsboUint, ptr, varId, _ctx.CInt0, wIdx);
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
            else SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrSsboUint, ptr, varId, _ctx.CInt0, wIdx);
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
            uint elementWords = uav.Dimension == DxbcResourceDimension.Buffer
                ? GetTypedBufferElementWords(_ctx, DxbcOperandType.UnorderedAccessView, slot, uav.ReturnType, uav.Stride)
                : 4u;
            uint loaded = LoadSsboTypedElement(_ctx, _codec, uav.VarId, elemIdx, elementWords, uav.ReturnType);
            _codec.StoreFloat4(inst.Operands[0], _codec.ApplySwizzle(loaded, inst.Operands[2]), inst.Saturate);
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
            uint valU = _codec.LoadUint4(inst.Operands[2]);
            uint elementWords = uav.Dimension == DxbcResourceDimension.Buffer
                ? GetTypedBufferElementWords(_ctx, DxbcOperandType.UnorderedAccessView, slot, uav.ReturnType, uav.Stride)
                : 4u;
            uint wordBase = EmitTypedBufferWordBase(_ctx, elemIdx, elementWords);
            byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
            for (uint comp = 0; comp < elementWords; comp++)
            {
                if ((mask & (1 << (int)comp)) == 0) continue;
                uint wIdx = comp == 0 ? wordBase : _ctx.AllocId();
                if (comp > 0) SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, _ctx.TUint, wIdx, wordBase, _ctx.ConstU32(comp));
                uint ptr = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.TPtrSsboUint, ptr, uav.VarId, _ctx.CInt0, wIdx);
                uint elem = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, elem, valU, comp);
                SpirVModuleBuilder.Emit(body, SpirVOp.Store, ptr, elem);
            }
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
