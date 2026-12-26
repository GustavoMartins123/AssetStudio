using System;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Emits SPIR-V texture sampling, gather, fetch, resource/sample/LOD queries,
/// D3D11 MSAA sample position lookup, and pixel attribute evaluation instructions.
/// </summary>
internal sealed class DxbcSpirVTextureEmitter(
    DxbcSpirVTranslationContext ctx,
    DxbcSpirVOperandCodec codec)
{
    private readonly DxbcSpirVTranslationContext _ctx = ctx;
    private readonly DxbcSpirVOperandCodec _codec = codec;

    internal void EmitSample(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        uint sampVar = DxbcSpirVResourceBinder.RequireSampler(_ctx, inst.Operands[3]);
        uint samp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TSampler, samp, sampVar);

        DxbcResourceDimension dim;
        uint combined;

        if (_ctx.FallbackMdi != null && _ctx.FallbackMdi.TryResolveBindlessSampledImage(_ctx, inst.Operands[2], samp, out dim, out combined))
        {
            // Bound via Fallback PBR MDI bindless descriptor array in Set 1 Binding 0.
        }
        else
        {
            var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, inst.Operands[2]);
            dim = srv.Dimension;
            uint img = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.Load, srv.ImageTypeId, img, srv.VarId);
            combined = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.SampledImage, srv.SampledImageTypeId, combined, img, samp);
        }

        uint coordFull = _codec.LoadFloat4(inst.Operands[1]);
        uint coord = ExtractCoordVector(coordFull, dim);
        uint constOffset = inst.HasTexOffset ? MakeConstTexOffset(inst, dim) : 0u;
        bool forceExplicitLod = _ctx.Program.Stage != DxbcShaderStage.Pixel;

        uint rawResult;
        switch (inst.Opcode)
        {
            case DxbcOpcode.Sample:
            {
                if (forceExplicitLod)
                {
                    rawResult = EmitSampleExplicitLod(combined, coord, _ctx.CFloat0, constOffset);
                }
                else
                {
                    rawResult = _ctx.AllocId();
                    if (constOffset != 0) SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleImplicitLod, _ctx.TVec4, rawResult, combined, coord, SpirVImageOperands.ConstOffset, constOffset);
                    else SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleImplicitLod, _ctx.TVec4, rawResult, combined, coord);
                }
                break;
            }
            case DxbcOpcode.SampleL:
            {
                uint lodVec = _codec.LoadFloat4(inst.Operands[4]);
                uint lod = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, lod, lodVec, 0u);
                rawResult = EmitSampleExplicitLod(combined, coord, lod, constOffset);
                break;
            }
            case DxbcOpcode.SampleB:
            {
                if (forceExplicitLod)
                {
                    rawResult = EmitSampleExplicitLod(combined, coord, _ctx.CFloat0, constOffset);
                }
                else
                {
                    uint biasVec = _codec.LoadFloat4(inst.Operands[4]);
                    uint bias = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, bias, biasVec, 0u);
                    rawResult = _ctx.AllocId();
                    if (constOffset != 0) SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleImplicitLod, _ctx.TVec4, rawResult, combined, coord, SpirVImageOperands.Bias | SpirVImageOperands.ConstOffset, bias, constOffset);
                    else SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleImplicitLod, _ctx.TVec4, rawResult, combined, coord, SpirVImageOperands.Bias, bias);
                }
                break;
            }
            case DxbcOpcode.SampleD:
            {
                uint ddxFull = _codec.LoadFloat4(inst.Operands[4]);
                uint ddyFull = _codec.LoadFloat4(inst.Operands[5]);
                uint ddx = ExtractDerivVector(ddxFull, dim);
                uint ddy = ExtractDerivVector(ddyFull, dim);
                rawResult = _ctx.AllocId();
                if (constOffset != 0) SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleExplicitLod, _ctx.TVec4, rawResult, combined, coord, SpirVImageOperands.Grad | SpirVImageOperands.ConstOffset, ddx, ddy, constOffset);
                else SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleExplicitLod, _ctx.TVec4, rawResult, combined, coord, SpirVImageOperands.Grad, ddx, ddy);
                break;
            }
            case DxbcOpcode.SampleC:
            case DxbcOpcode.SampleCLz:
            {
                uint drefVec = _codec.LoadFloat4(inst.Operands[4]);
                uint dref = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, dref, drefVec, 0u);
                uint scalarRes = _ctx.AllocId();
                if (inst.Opcode == DxbcOpcode.SampleCLz || forceExplicitLod)
                {
                    if (constOffset != 0) SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleDrefExplicitLod, _ctx.TFloat, scalarRes, combined, coord, dref, SpirVImageOperands.Lod | SpirVImageOperands.ConstOffset, _ctx.CFloat0, constOffset);
                    else SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleDrefExplicitLod, _ctx.TFloat, scalarRes, combined, coord, dref, SpirVImageOperands.Lod, _ctx.CFloat0);
                }
                else
                {
                    if (constOffset != 0) SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleDrefImplicitLod, _ctx.TFloat, scalarRes, combined, coord, dref, SpirVImageOperands.ConstOffset, constOffset);
                    else SpirVModuleBuilder.Emit(body, SpirVOp.ImageSampleDrefImplicitLod, _ctx.TFloat, scalarRes, combined, coord, dref);
                }
                rawResult = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, rawResult, scalarRes, _ctx.CFloat0, _ctx.CFloat0, _ctx.CFloat0);
                break;
            }
            default:
                throw SpirVTranslationDiagnostics.UnsupportedOpcode(_ctx.StageName, "DXBC", inst.Opcode.ToString());
        }

        uint swizzled = _codec.ApplySwizzle(rawResult, inst.Operands[2]);
        _codec.StoreFloat4(inst.Operands[0], swizzled, inst.Saturate);
    }

    internal void EmitGather4(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        bool hasPo = inst.Opcode is DxbcOpcode.Gather4Po or DxbcOpcode.Gather4PoC;
        bool isCmp = inst.Opcode is DxbcOpcode.Gather4C or DxbcOpcode.Gather4PoC;
        int resIdx = hasPo ? 3 : 2;
        int sampIdx = resIdx + 1;
        var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, inst.Operands[resIdx]);
        uint sampVar = DxbcSpirVResourceBinder.RequireSampler(_ctx, inst.Operands[sampIdx]);
        uint img = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, srv.ImageTypeId, img, srv.VarId);
        uint samp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TSampler, samp, sampVar);
        uint combined = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.SampledImage, srv.SampledImageTypeId, combined, img, samp);

        if (hasPo)
        {
            _ctx.AddCapability(SpirVCapability.ImageGatherExtended);
        }
        uint coordFull = _codec.LoadFloat4(inst.Operands[1]);
        uint coord = ExtractCoordVector(coordFull, srv.Dimension);
        bool allowOffset = srv.Dimension is not (DxbcResourceDimension.TextureCube or DxbcResourceDimension.TextureCubeArray);
        uint constOffset = !hasPo && inst.HasTexOffset && allowOffset ? MakeConstTexOffset(inst, srv.Dimension) : 0u;
        uint res = _ctx.AllocId();
        uint finalRes;
        if (isCmp)
        {
            uint drefVec = _codec.LoadFloat4(inst.Operands[sampIdx + 1]);
            uint dref = _codec.ExtractScalar(drefVec, 0u);
            if (hasPo && allowOffset)
            {
                uint off = _codec.LoadInt4(inst.Operands[2]);
                uint off2 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.VectorShuffle, _ctx.TIvec2, off2, off, off, 0u, 1u);
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageDrefGather, _ctx.TVec4, res, combined, coord, dref, SpirVImageOperands.Offset, off2);
            }
            else if (constOffset != 0u)
            {
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageDrefGather, _ctx.TVec4, res, combined, coord, dref, SpirVImageOperands.ConstOffset, constOffset);
            }
            else
            {
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageDrefGather, _ctx.TVec4, res, combined, coord, dref);
            }
            finalRes = res;
        }
        else
        {
            uint gatherType = _codec.GetImageVec4Type(srv.ReturnType);
            // Verified via fxc.exe: DXBC gather4 encodes channel selection in s# swizzle.
            uint comp = _ctx.ConstU32(inst.Operands[sampIdx].SwizzleX);
            if (hasPo && allowOffset)
            {
                uint off = _codec.LoadInt4(inst.Operands[2]);
                uint off2 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.VectorShuffle, _ctx.TIvec2, off2, off, off, 0u, 1u);
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageGather, gatherType, res, combined, coord, comp, SpirVImageOperands.Offset, off2);
            }
            else if (constOffset != 0u)
            {
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageGather, gatherType, res, combined, coord, comp, SpirVImageOperands.ConstOffset, constOffset);
            }
            else
            {
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageGather, gatherType, res, combined, coord, comp);
            }
            finalRes = _codec.NormalizeImageResultToFloat4(res, srv.ReturnType);
        }
        if (inst.Operands[resIdx].SelectionMode != DxbcOperandSelectionMode.Select1)
        {
            finalRes = _codec.ApplySwizzle(finalRes, inst.Operands[resIdx]);
        }
        _codec.StoreFloat4(inst.Operands[0], finalRes, inst.Saturate);
    }

    internal void EmitLd(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, inst.Operands[2]);
        uint coordI = _codec.LoadInt4(inst.Operands[1]);
        if (srv.IsBufferSsbo)
        {
            uint idx = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, idx, _codec.Bitcast(_ctx.TUvec4, coordI), 0u);
            int srvSlot = (int)inst.Operands[2].Indices[0].Immediate;
            bool isScalar = srv.Dimension == DxbcResourceDimension.Buffer
                && DxbcSpirVBufferEmitter.IsScalarIntegerTypedBuffer(_ctx, DxbcOperandType.Resource, srvSlot, srv.ReturnType);
            uint loaded;
            if (isScalar)
            {
                loaded = DxbcSpirVBufferEmitter.LoadSsboScalarSplat(_ctx, _codec, srv.VarId, idx);
            }
            else
            {
                uint wordBase = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ShiftLeftLogical, _ctx.TUint, wordBase, idx, _ctx.ConstU32(2u));
                loaded = DxbcSpirVBufferEmitter.LoadSsboVec4(_ctx, _codec, srv.VarId, wordBase);
            }
            _codec.StoreFloat4(inst.Operands[0], _codec.ApplySwizzle(loaded, inst.Operands[2]), inst.Saturate);
            return;
        }

        uint img = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, srv.ImageTypeId, img, srv.VarId);
        uint fetchType = _codec.GetImageVec4Type(srv.ReturnType);
        uint fetchRes = _ctx.AllocId();
        uint constOffset = inst.HasTexOffset ? MakeConstTexOffset(inst, srv.Dimension) : 0u;
        if (inst.Opcode == DxbcOpcode.LdMs)
        {
            uint sampleIdx = _codec.LoadScalarInt(inst.Operands[3]);
            uint c = srv.Dimension == DxbcResourceDimension.Texture2DMultisampleArray
                ? _codec.ShuffleIvec3(coordI)
                : _codec.ShuffleIvec2(coordI);
            if (constOffset != 0u)
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageFetch, fetchType, fetchRes, img, c, SpirVImageOperands.Sample | SpirVImageOperands.ConstOffset, sampleIdx, constOffset);
            else
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageFetch, fetchType, fetchRes, img, c, SpirVImageOperands.Sample, sampleIdx);
        }
        else
        {
            uint c;
            uint lod;
            switch (srv.Dimension)
            {
                case DxbcResourceDimension.Texture1D:
                    c = _codec.ExtractInt(coordI, 0u); lod = _codec.ExtractInt(coordI, 1u); break;
                case DxbcResourceDimension.Texture2D:
                case DxbcResourceDimension.Texture1DArray:
                    c = _codec.ShuffleIvec2(coordI); lod = _codec.ExtractInt(coordI, 2u); break;
                case DxbcResourceDimension.Texture2DArray:
                case DxbcResourceDimension.Texture3D:
                    c = _codec.ShuffleIvec3(coordI); lod = _codec.ExtractInt(coordI, 3u); break;
                default:
                    throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"DXBC ld dimension {srv.Dimension}");
            }
            if (constOffset != 0u)
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageFetch, fetchType, fetchRes, img, c, SpirVImageOperands.Lod | SpirVImageOperands.ConstOffset, lod, constOffset);
            else
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageFetch, fetchType, fetchRes, img, c, SpirVImageOperands.Lod, lod);
        }
        uint asFloat4 = _codec.NormalizeImageResultToFloat4(fetchRes, srv.ReturnType);
        _codec.StoreFloat4(inst.Operands[0], _codec.ApplySwizzle(asFloat4, inst.Operands[2]), inst.Saturate);
    }

    internal void EmitResInfo(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var resOp = inst.Operands[2];
        uint mip = _codec.LoadScalarInt(inst.Operands[1]);
        uint w = _ctx.CUint0, h = _ctx.CUint0, d = _ctx.CUint0, levels = _ctx.CUint0;

        if (resOp.Type == DxbcOperandType.UnorderedAccessView)
        {
            int slot = (int)resOp.Indices[0].Immediate;
            if (!_ctx.UavResources.TryGetValue(slot, out var uav))
            {
                throw SpirVTranslationDiagnostics.MissingDeclaration(_ctx.StageName, $"u{slot}", "DXBC resinfo");
            }

            if (uav.IsBufferSsbo)
            {
                uint wordLen = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ArrayLength, _ctx.TUint, wordLen, uav.VarId, 0u);
                if (uav.Dimension == DxbcResourceDimension.RawBuffer)
                {
                    w = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.ShiftLeftLogical, _ctx.TUint, w, wordLen, _ctx.ConstU32(2u));
                }
                else if (uav.Dimension == DxbcResourceDimension.Buffer)
                {
                    if (DxbcSpirVBufferEmitter.IsScalarIntegerTypedBuffer(_ctx, DxbcOperandType.UnorderedAccessView, slot, uav.ReturnType))
                    {
                        w = wordLen;
                    }
                    else
                    {
                        w = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ShiftRightLogical, _ctx.TUint, w, wordLen, _ctx.ConstU32(2u));
                    }
                }
                else
                {
                    uint strideWords = Math.Max(1u, uav.Stride / 4u);
                    w = strideWords > 1u ? DxbcSpirVBufferEmitter.EmitUDivConst(_ctx, wordLen, strideWords) : wordLen;
                }
                levels = _ctx.CUint0;
            }
            else
            {
                uint img = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, uav.ImageTypeId, img, uav.VarId);
                levels = _ctx.ConstU32(1u);
                EmitQueryStorageImageSize(uav.Dimension, img, out w, out h, out d);
            }
        }
        else
        {
            var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, resOp);
            if (srv.IsBufferSsbo)
            {
                uint wordLen = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ArrayLength, _ctx.TUint, wordLen, srv.VarId, 0u);
                if (srv.Dimension == DxbcResourceDimension.RawBuffer)
                {
                    w = _ctx.AllocId();
                    SpirVModuleBuilder.Emit(body, SpirVOp.ShiftLeftLogical, _ctx.TUint, w, wordLen, _ctx.ConstU32(2u));
                }
                else if (srv.Dimension == DxbcResourceDimension.Buffer)
                {
                    int srvSlot = (int)resOp.Indices[0].Immediate;
                    if (DxbcSpirVBufferEmitter.IsScalarIntegerTypedBuffer(_ctx, DxbcOperandType.Resource, srvSlot, srv.ReturnType))
                    {
                        w = wordLen;
                    }
                    else
                    {
                        w = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ShiftRightLogical, _ctx.TUint, w, wordLen, _ctx.ConstU32(2u));
                    }
                }
                else
                {
                    uint strideWords = Math.Max(1u, srv.Stride / 4u);
                    w = strideWords > 1u ? DxbcSpirVBufferEmitter.EmitUDivConst(_ctx, wordLen, strideWords) : wordLen;
                }
                levels = _ctx.CUint0;
            }
            else
            {
                uint img = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, srv.ImageTypeId, img, srv.VarId);
                switch (srv.Dimension)
                {
                    case DxbcResourceDimension.Texture1D:
                        w = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySizeLod, _ctx.TUint, w, img, mip);
                        levels = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQueryLevels, _ctx.TUint, levels, img);
                        break;
                    case DxbcResourceDimension.Texture1DArray:
                    case DxbcResourceDimension.Texture2D:
                    case DxbcResourceDimension.TextureCube:
                    {
                        uint sz = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySizeLod, _ctx.TUvec2, sz, img, mip);
                        w = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, sz, 0u);
                        h = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, h, sz, 1u);
                        levels = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQueryLevels, _ctx.TUint, levels, img);
                        break;
                    }
                    case DxbcResourceDimension.Texture2DArray:
                    case DxbcResourceDimension.Texture3D:
                    case DxbcResourceDimension.TextureCubeArray:
                    {
                        uint sz = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySizeLod, _ctx.TUvec3, sz, img, mip);
                        w = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, sz, 0u);
                        h = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, h, sz, 1u);
                        d = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, d, sz, 2u);
                        levels = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQueryLevels, _ctx.TUint, levels, img);
                        break;
                    }
                    case DxbcResourceDimension.Texture2DMultisample:
                    {
                        uint sz = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySize, _ctx.TUvec2, sz, img);
                        w = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, sz, 0u);
                        h = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, h, sz, 1u);
                        levels = _ctx.ConstU32(1u);
                        break;
                    }
                    case DxbcResourceDimension.Texture2DMultisampleArray:
                    {
                        uint sz = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySize, _ctx.TUvec3, sz, img);
                        w = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, sz, 0u);
                        h = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, h, sz, 1u);
                        d = _ctx.AllocId();
                        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, d, sz, 2u);
                        levels = _ctx.ConstU32(1u);
                        break;
                    }
                    default:
                        throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"DXBC resinfo dimension {srv.Dimension}");
                }
            }
        }

        uint uvec = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uvec, w, h, d, levels);
        if ((inst.Controls & 2u) != 0)
        {
            uint swizzled = _codec.Bitcast(_ctx.TUvec4, _codec.ApplySwizzle(_codec.Bitcast(_ctx.TVec4, uvec), resOp));
            _codec.StoreUint4(inst.Operands[0], swizzled);
        }
        else
        {
            uint fvec = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ConvertUToF, _ctx.TVec4, fvec, uvec);
            if ((inst.Controls & 1u) != 0)
            {
                uint rcp = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.FDiv, _ctx.TVec4, rcp, _ctx.CVec4One, fvec);
                fvec = rcp;
            }
            _codec.StoreFloat4(inst.Operands[0], _codec.ApplySwizzle(fvec, resOp), inst.Saturate);
        }
    }

    internal void EmitSampleInfo(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        uint count = _ctx.ConstU32(1u);
        if (inst.Operands[1].Type != DxbcOperandType.Rasterizer)
        {
            var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, inst.Operands[1]);
            if (!srv.IsBufferSsbo && srv.Dimension is DxbcResourceDimension.Texture2DMultisample or DxbcResourceDimension.Texture2DMultisampleArray)
            {
                uint img = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, srv.ImageTypeId, img, srv.VarId);
                count = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySamples, _ctx.TUint, count, img);
            }
        }
        uint uv = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TUvec4, uv, count, _ctx.CUint0, _ctx.CUint0, _ctx.CUint0);
        uint swizzledU = _codec.Bitcast(_ctx.TUvec4, _codec.ApplySwizzle(_codec.Bitcast(_ctx.TVec4, uv), inst.Operands[1]));
        if ((inst.Controls & 1u) != 0)
        {
            _codec.StoreUint4(inst.Operands[0], swizzledU);
        }
        else
        {
            uint fv = _ctx.AllocId();
            SpirVModuleBuilder.Emit(body, SpirVOp.ConvertUToF, _ctx.TVec4, fv, swizzledU);
            _codec.StoreFloat4(inst.Operands[0], fv, inst.Saturate);
        }
    }

    internal void EmitSamplePos(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        uint tableVar = EnsureSamplePosTableVar();
        uint count = _ctx.ConstU32(1u);
        if (inst.Operands[1].Type != DxbcOperandType.Rasterizer)
        {
            var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, inst.Operands[1]);
            if (!srv.IsBufferSsbo && srv.Dimension is DxbcResourceDimension.Texture2DMultisample or DxbcResourceDimension.Texture2DMultisampleArray)
            {
                uint img = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.Load, srv.ImageTypeId, img, srv.VarId);
                count = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySamples, _ctx.TUint, count, img);
            }
        }
        uint sampleIdx = _codec.LoadScalarUint(inst.Operands[2]);
        uint eq2 = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.IEqual, _ctx.TBool, eq2, count, _ctx.ConstU32(2u));
        uint eq4 = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.IEqual, _ctx.TBool, eq4, count, _ctx.ConstU32(4u));
        uint eq8 = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.IEqual, _ctx.TBool, eq8, count, _ctx.ConstU32(8u));
        uint eq16 = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.IEqual, _ctx.TBool, eq16, count, _ctx.ConstU32(16u));

        uint b1 = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUint, b1, eq2, _ctx.ConstU32(1u), _ctx.CUint0);
        uint b2 = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUint, b2, eq4, _ctx.ConstU32(3u), b1);
        uint b3 = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUint, b3, eq8, _ctx.ConstU32(7u), b2);
        uint baseOff = _ctx.AllocId(); SpirVModuleBuilder.Emit(body, SpirVOp.Select, _ctx.TUint, baseOff, eq16, _ctx.ConstU32(15u), b3);

        uint clampedLocal = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TUint, clampedLocal, _ctx.GlslExtId, SpirVGlslStd450Op.UMin, sampleIdx, baseOff);
        uint tableIdx = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.IAdd, _ctx.TUint, tableIdx, baseOff, clampedLocal);
        uint ptr = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.AccessChain, _ctx.GetPointerType(SpirVStorageClass.Private, _ctx.TVec2), ptr, tableVar, tableIdx);
        uint pos2 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TVec2, pos2, ptr);
        uint px = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, px, pos2, 0u);
        uint py = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, py, pos2, 1u);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, res, px, py, _ctx.CFloat0, _ctx.CFloat0);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    internal void EmitEval(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var srcOp = inst.Operands[1];
        if (_ctx.Program.Stage == DxbcShaderStage.Pixel && srcOp.Type == DxbcOperandType.Input && srcOp.Indices.Length > 0 &&
            _ctx.InputRegs.TryGetValue(srcOp.Indices[0].Immediate, out var info) && info.CompType == DxbcComponentType.Float32)
        {
            uint val = _ctx.AllocId();
            if (inst.Opcode == DxbcOpcode.EvalCentroid)
            {
                SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TVec4, val, _ctx.GlslExtId, SpirVGlslStd450Op.InterpolateAtCentroid, info.VarId);
            }
            else if (inst.Opcode == DxbcOpcode.EvalSampleIndex)
            {
                uint sampleIdx = _codec.LoadScalarInt(inst.Operands[2]);
                SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TVec4, val, _ctx.GlslExtId, SpirVGlslStd450Op.InterpolateAtSample, info.VarId, sampleIdx);
            }
            else
            {
                uint offI4 = _codec.LoadInt4(inst.Operands[2]);
                uint offF4 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ConvertSToF, _ctx.TVec4, offF4, offI4);
                uint scale4 = _ctx.AllocId();
                uint s16 = _ctx.ConstF32(0.0625f);
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, scale4, s16, s16, s16, s16);
                uint scaled4 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.FMul, _ctx.TVec4, scaled4, offF4, scale4);
                uint ox = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, ox, scaled4, 0u);
                uint oy = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, oy, scaled4, 1u);
                uint off2 = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec2, off2, ox, oy);
                SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TVec4, val, _ctx.GlslExtId, SpirVGlslStd450Op.InterpolateAtOffset, info.VarId, off2);
            }
            val = _codec.ApplySwizzle(val, srcOp);
            if (srcOp.Absolute)
            {
                uint absId = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ExtInst, _ctx.TVec4, absId, _ctx.GlslExtId, SpirVGlslStd450Op.FAbs, val);
                val = absId;
            }
            if (srcOp.Negate)
            {
                uint negId = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.FNegate, _ctx.TVec4, negId, val);
                val = negId;
            }
            _codec.StoreFloat4(inst.Operands[0], val, inst.Saturate);
            return;
        }
        _codec.StoreFloat4(inst.Operands[0], _codec.LoadFloat4(srcOp), inst.Saturate);
    }

    internal void EmitLod(DxbcInstruction inst)
    {
        var body = _ctx.FuncBody;
        var srv = DxbcSpirVResourceBinder.RequireSrv(_ctx, inst.Operands[2]);
        uint sampVar = DxbcSpirVResourceBinder.RequireSampler(_ctx, inst.Operands[3]);
        uint img = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, srv.ImageTypeId, img, srv.VarId);
        uint samp = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.Load, _ctx.TSampler, samp, sampVar);
        uint combined = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.SampledImage, srv.SampledImageTypeId, combined, img, samp);
        uint coord = ExtractCoordVector(_codec.LoadFloat4(inst.Operands[1]), srv.Dimension);
        uint lod2 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.ImageQueryLod, _ctx.TVec2, lod2, combined, coord);
        uint x = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, x, lod2, 0u);
        uint y = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TFloat, y, lod2, 1u);
        uint res = _ctx.AllocId();
        SpirVModuleBuilder.Emit(body, SpirVOp.CompositeConstruct, _ctx.TVec4, res, x, y, _ctx.CFloat0, _ctx.CFloat0);
        _codec.StoreFloat4(inst.Operands[0], res, inst.Saturate);
    }

    private uint ExtractCoordVector(uint vec4Id, DxbcResourceDimension dim)
    {
        int coordDims = dim switch
        {
            DxbcResourceDimension.Texture1D => 1,
            DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => 2,
            DxbcResourceDimension.Texture3D or DxbcResourceDimension.TextureCube or DxbcResourceDimension.Texture2DArray => 3,
            DxbcResourceDimension.TextureCubeArray => 4,
            _ => throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"texture sampling dimension {dim}")
        };
        if (coordDims == 1)
        {
            uint id = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeExtract, _ctx.TFloat, id, vec4Id, 0u);
            return id;
        }
        if (coordDims == 2)
        {
            uint id = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TVec2, id, vec4Id, vec4Id, 0u, 1u);
            return id;
        }
        if (coordDims == 3)
        {
            uint id = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.VectorShuffle, _ctx.TVec3, id, vec4Id, vec4Id, 0u, 1u, 2u);
            return id;
        }
        return vec4Id;
    }

    private uint MakeConstTexOffset(DxbcInstruction inst, DxbcResourceDimension dim)
    {
        int offsetDims = dim switch
        {
            DxbcResourceDimension.Texture1D or DxbcResourceDimension.Texture1DArray => 1,
            DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture2DArray => 2,
            DxbcResourceDimension.Texture3D => 3,
            _ => 0
        };
        if (offsetDims == 1) return _ctx.ConstS32(inst.TexOffsetU);
        if (offsetDims == 2)
        {
            uint id = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TIvec2, id, _ctx.ConstS32(inst.TexOffsetU), _ctx.ConstS32(inst.TexOffsetV));
            return id;
        }
        if (offsetDims == 3)
        {
            uint id = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TIvec3, id, _ctx.ConstS32(inst.TexOffsetU), _ctx.ConstS32(inst.TexOffsetV), _ctx.ConstS32(inst.TexOffsetW));
            return id;
        }
        return 0u;
    }

    private uint EmitSampleExplicitLod(uint combined, uint coord, uint lod, uint constOffset)
    {
        uint id = _ctx.AllocId();
        if (constOffset != 0)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageSampleExplicitLod, _ctx.TVec4, id, combined, coord, SpirVImageOperands.Lod | SpirVImageOperands.ConstOffset, lod, constOffset);
        }
        else
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageSampleExplicitLod, _ctx.TVec4, id, combined, coord, SpirVImageOperands.Lod, lod);
        }
        return id;
    }

    private uint ExtractDerivVector(uint vec4Id, DxbcResourceDimension dim) => dim switch
    {
        DxbcResourceDimension.Texture1D or DxbcResourceDimension.Texture1DArray => _codec.ExtractScalar(vec4Id, 0u),
        DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture2DArray => _codec.ShuffleVec2(vec4Id),
        DxbcResourceDimension.Texture3D or DxbcResourceDimension.TextureCube or DxbcResourceDimension.TextureCubeArray => _codec.ShuffleVec3(vec4Id),
        _ => _codec.ShuffleVec2(vec4Id)
    };

    private void EmitQueryStorageImageSize(DxbcResourceDimension dim, uint img, out uint w, out uint h, out uint d)
    {
        var body = _ctx.FuncBody;
        w = _ctx.CUint0; h = _ctx.CUint0; d = _ctx.CUint0;
        switch (dim)
        {
            case DxbcResourceDimension.Texture1D:
                w = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySize, _ctx.TUint, w, img);
                break;
            case DxbcResourceDimension.Texture1DArray:
            case DxbcResourceDimension.Texture2D:
            {
                uint sz = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySize, _ctx.TUvec2, sz, img);
                w = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, sz, 0u);
                h = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, h, sz, 1u);
                break;
            }
            case DxbcResourceDimension.Texture2DArray:
            case DxbcResourceDimension.Texture3D:
            {
                uint sz = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.ImageQuerySize, _ctx.TUvec3, sz, img);
                w = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, w, sz, 0u);
                h = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, h, sz, 1u);
                d = _ctx.AllocId();
                SpirVModuleBuilder.Emit(body, SpirVOp.CompositeExtract, _ctx.TUint, d, sz, 2u);
                break;
            }
            default:
                throw SpirVTranslationDiagnostics.UnsupportedFeature(_ctx.StageName, $"DXBC storage image resinfo dimension {dim}");
        }
    }

    private uint EnsureSamplePosTableVar()
    {
        if (_ctx.SamplePosTableVar != 0) return _ctx.SamplePosTableVar;
        // Packed D3D11 standard MSAA sample offsets:
        // [0]: 1x, [1..2]: 2x, [3..6]: 4x, [7..14]: 8x, [15..30]: 16x -> 31 vec2s
        ReadOnlySpan<(float X, float Y)> pts =
        [
            (0f, 0f),
            (0.25f, 0.25f), (-0.25f, -0.25f),
            (-0.125f, -0.375f), (0.375f, -0.125f), (-0.375f, 0.125f), (0.125f, 0.375f),
            (0.0625f, -0.1875f), (-0.0625f, 0.1875f), (0.3125f, 0.0625f), (-0.1875f, -0.3125f),
            (-0.3125f, 0.3125f), (-0.4375f, -0.0625f), (0.1875f, 0.4375f), (0.4375f, -0.4375f),
            (0.0625f, 0.0625f), (-0.0625f, -0.1875f), (-0.1875f, 0.125f), (0.25f, -0.0625f),
            (-0.3125f, -0.125f), (0.125f, 0.3125f), (0.3125f, 0.1875f), (0.1875f, -0.3125f),
            (-0.125f, 0.375f), (0f, -0.4375f), (-0.25f, -0.375f), (-0.4375f, 0.0625f),
            (-0.375f, 0.3125f), (0.4375f, -0.1875f), (0.375f, 0.4375f), (-0.5f, -0.5f)
        ];
        Span<uint> vecIds = stackalloc uint[31];
        for (int i = 0; i < pts.Length; i++)
        {
            uint vid = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TVec2, vid, _ctx.ConstF32(pts[i].X), _ctx.ConstF32(pts[i].Y));
            vecIds[i] = vid;
        }
        uint arrType = _ctx.GetArrayType(_ctx.TVec2, (uint)pts.Length);
        uint initConst = _ctx.AllocId();
        SpirVModuleBuilder.EmitPrefixed(_ctx.Types, SpirVOp.ConstantComposite, arrType, initConst, vecIds);
        uint ptrArr = _ctx.GetPointerType(SpirVStorageClass.Private, arrType);
        _ctx.SamplePosTableVar = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.Variable, ptrArr, _ctx.SamplePosTableVar, SpirVStorageClass.Private, initConst);
        return _ctx.SamplePosTableVar;
    }
}
