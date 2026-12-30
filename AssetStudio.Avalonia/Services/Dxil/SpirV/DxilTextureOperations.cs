using System;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Lowers DXIL texture sampling (<c>Sample*</c> 60–65), gather (<c>TextureGather*</c> 73–74),
/// <c>TextureLoad</c> (66), <c>TextureStore</c> (67), texture <c>GetDimensions</c> (72),
/// and coarse/fine screen-space derivatives (83–86) to SPIR-V image instructions.
/// </summary>
internal sealed class DxilTextureOperations
{
    private readonly DxilTranslationContext _ctx;
    private readonly DxilTypeResolver _types;
    private readonly DxilResourceBindingPlanner _resources;

    internal DxilTextureOperations(
        DxilTranslationContext ctx,
        DxilTypeResolver types,
        DxilResourceBindingPlanner resources)
    {
        _ctx = ctx;
        _types = types;
        _resources = resources;
    }

    internal SpvVal EmitTextureSample(LlvmInstruction inst, int dxOp, LlvmType retTy)
    {
        if (dxOp is 60 or 61 or 64 && _ctx.Reflection.Stage != DxbcShaderStage.Pixel)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "ImplicitLodSampleStage",
                $"DXIL implicit-LOD texture sample (opcode {dxOp}) is only supported in Pixel shaders.");
        }

        _resources.LoadSampledTextureHandle(
            _ctx.RequireOperand(inst, 1),
            out uint img,
            out uint sampledImgTypeId,
            out var texKind,
            out uint sampledCompType,
            out bool texNonUniform);
        _resources.LoadSamplerHandle(_ctx.RequireOperand(inst, 2), out uint smp, out bool smpNonUniform);
        uint combined = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SampledImage, sampledImgTypeId, combined, img, smp);
        if (texNonUniform || smpNonUniform) _ctx.Decorate(combined, SpirVDecoration.NonUniform);

        uint coord = BuildSampleCoord(texKind, _ctx.RequireOperand(inst, 3), _ctx.RequireOperand(inst, 4), _ctx.RequireOperand(inst, 5), _ctx.RequireOperand(inst, 6));
        bool hasOffset = TryBuildConstTexOffset(texKind, _ctx.RequireOperand(inst, 7), _ctx.RequireOperand(inst, 8), _ctx.RequireOperand(inst, 9), out uint offsetId);

        bool isCmp = dxOp is 64 or 65;
        uint resultVecType = isCmp ? _ctx.TFloat : _types.Vec4ForComp(sampledCompType);
        uint sampledId = _ctx.AllocId();

        uint extraMask = 0u;
        Span<uint> extraOps = stackalloc uint[4];
        int extraCount = 0;

        switch (dxOp)
        {
            case 60: // Sample
                if (hasOffset) { extraMask |= SpirVImageOperands.ConstOffset; extraOps[extraCount++] = offsetId; }
                EmitSampleInstruction(SpirVOp.ImageSampleImplicitLod, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps[..extraCount]);
                break;
            case 61: // SampleBias
                extraMask |= SpirVImageOperands.Bias;
                extraOps[extraCount++] = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 10)), SpvScalarKind.Float);
                if (hasOffset) { extraMask |= SpirVImageOperands.ConstOffset; extraOps[extraCount++] = offsetId; }
                EmitSampleInstruction(SpirVOp.ImageSampleImplicitLod, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps[..extraCount]);
                break;
            case 62: // SampleLevel
                extraMask |= SpirVImageOperands.Lod;
                extraOps[extraCount++] = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 10)), SpvScalarKind.Float);
                if (hasOffset) { extraMask |= SpirVImageOperands.ConstOffset; extraOps[extraCount++] = offsetId; }
                EmitSampleInstruction(SpirVOp.ImageSampleExplicitLod, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps[..extraCount]);
                break;
            case 63: // SampleGrad
            {
                uint ddx = BuildGradVector(texKind, _ctx.RequireOperand(inst, 10), _ctx.RequireOperand(inst, 11), _ctx.RequireOperand(inst, 12));
                uint ddy = BuildGradVector(texKind, _ctx.RequireOperand(inst, 13), _ctx.RequireOperand(inst, 14), _ctx.RequireOperand(inst, 15));
                extraMask |= SpirVImageOperands.Grad;
                extraOps[extraCount++] = ddx;
                extraOps[extraCount++] = ddy;
                if (hasOffset) { extraMask |= SpirVImageOperands.ConstOffset; extraOps[extraCount++] = offsetId; }
                EmitSampleInstruction(SpirVOp.ImageSampleExplicitLod, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps[..extraCount]);
                break;
            }
            case 64: // SampleCmp
            {
                uint dref = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 10)), SpvScalarKind.Float);
                if (hasOffset) { extraMask |= SpirVImageOperands.ConstOffset; extraOps[extraCount++] = offsetId; }
                EmitSampleInstruction(SpirVOp.ImageSampleDrefImplicitLod, _ctx.TFloat, sampledId, combined, coord, dref, extraMask, extraOps[..extraCount]);
                break;
            }
            case 65: // SampleCmpLevelZero
            {
                uint dref = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 10)), SpvScalarKind.Float);
                extraMask |= SpirVImageOperands.Lod;
                extraOps[extraCount++] = _ctx.CFloat0;
                if (hasOffset) { extraMask |= SpirVImageOperands.ConstOffset; extraOps[extraCount++] = offsetId; }
                EmitSampleInstruction(SpirVOp.ImageSampleDrefExplicitLod, _ctx.TFloat, sampledId, combined, coord, dref, extraMask, extraOps[..extraCount]);
                break;
            }
        }

        if (isCmp)
        {
            return _types.BuildResRetScalar(sampledId);
        }
        return _types.BuildResRetFromVec4(sampledId, sampledCompType, retTy);
    }

    internal SpvVal EmitTextureGather(LlvmInstruction inst, bool isCmp, LlvmType retTy)
    {
        _resources.LoadSampledTextureHandle(
            _ctx.RequireOperand(inst, 1),
            out uint img,
            out uint sampledImgTypeId,
            out var texKind,
            out uint sampledCompType,
            out bool texNonUniform);
        _resources.LoadSamplerHandle(_ctx.RequireOperand(inst, 2), out uint smp, out bool smpNonUniform);
        uint combined = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.SampledImage, sampledImgTypeId, combined, img, smp);
        if (texNonUniform || smpNonUniform) _ctx.Decorate(combined, SpirVDecoration.NonUniform);

        uint coord = BuildSampleCoord(texKind, _ctx.RequireOperand(inst, 3), _ctx.RequireOperand(inst, 4), _ctx.RequireOperand(inst, 5), _ctx.RequireOperand(inst, 6));
        bool hasOffset = TryBuildConstTexOffset(texKind, _ctx.RequireOperand(inst, 7), _ctx.RequireOperand(inst, 8), -1, out uint offsetId);

        uint resultVecType = isCmp ? _ctx.TVec4 : _types.Vec4ForComp(sampledCompType);
        uint gatheredId = _ctx.AllocId();
        Span<uint> ops = stackalloc uint[8];
        int count = 0;
        ops[count++] = resultVecType;
        ops[count++] = gatheredId;
        ops[count++] = combined;
        ops[count++] = coord;
        if (isCmp)
        {
            int cmpChanOp = _ctx.RequireOperand(inst, 9);
            if (!_ctx.IsUndefValue(cmpChanOp) && _ctx.TryGetConstantInt32(cmpChanOp, out int cmpChannel) && cmpChannel != 0)
            {
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName,
                    "TextureGatherCmpChannel",
                    $"DXIL textureGatherCmp channel {cmpChannel} is not supported by SPIR-V OpImageDrefGather (only channel 0).");
            }
            uint dref = _ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 10)), SpvScalarKind.Float);
            ops[count++] = dref;
            if (hasOffset) { ops[count++] = SpirVImageOperands.ConstOffset; ops[count++] = offsetId; }
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageDrefGather, ops[..count]);
            return _types.BuildResRetFromVec4(gatheredId, _ctx.TFloat, retTy);
        }

        int compOp = _ctx.RequireOperand(inst, 9);
        uint compId;
        if (_ctx.TryGetConstantInt32(compOp, out int constComp))
        {
            if ((uint)constComp > 3u)
            {
                throw SpirVTranslationDiagnostics.InvalidBytecode(
                    _ctx.StageName,
                    $"DXIL textureGather component index {constComp} is out of range [0, 3].");
            }
            compId = _ctx.ConstS32(constComp);
        }
        else
        {
            if (!_ctx.Profile.SupportsImageGatherExtended)
            {
                throw SpirVTranslationDiagnostics.CapabilityRequired(
                    _ctx.StageName,
                    "shaderImageGatherExtended",
                    "Vulkan device does not support shaderImageGatherExtended required by dynamic DXIL textureGather component index.");
            }
            _ctx.AddCapability(SpirVCapability.ImageGatherExtended);
            compId = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(compOp), SpvScalarKind.Uint));
        }
        ops[count++] = compId;
        if (hasOffset) { ops[count++] = SpirVImageOperands.ConstOffset; ops[count++] = offsetId; }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageGather, ops[..count]);
        return _types.BuildResRetFromVec4(gatheredId, sampledCompType, retTy);
    }

    internal SpvVal EmitTextureLoad(LlvmInstruction inst, LlvmType retTy)
    {
        int handleId = _ctx.RequireOperand(inst, 1);
        if (!_ctx.Handles.TryGetValue(handleId, out var h))
        {
            throw SpirVTranslationDiagnostics.InvalidBytecode(
                _ctx.StageName,
                "DXIL textureLoad references unresolved handle.");
        }
        if (h.ResourceClass == DxilResourceClass.Uav)
        {
            if (!_ctx.Profile.SupportsStorageImageReadWithoutFormat)
            {
                throw SpirVTranslationDiagnostics.CapabilityRequired(
                    _ctx.StageName,
                    "shaderStorageImageReadWithoutFormat",
                    "Vulkan device does not support shaderStorageImageReadWithoutFormat required by DXIL UAV textureLoad.");
            }
            _ctx.AddCapability(SpirVCapability.StorageImageReadWithoutFormat);
            _resources.LoadStorageImageHandle(handleId, allowTypedBuffer: false, out uint img, out var uavKind, out uint uavCompType);
            uint coord = BuildIntCoord(uavKind, _ctx.RequireOperand(inst, 3), _ctx.RequireOperand(inst, 4), _ctx.RequireOperand(inst, 5));
            uint vecType = _types.Vec4ForComp(uavCompType);
            uint readVec = _ctx.AllocId();
            bool isUavMs = uavKind is DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray;
            if (isUavMs)
            {
                uint sampleIdx = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint));
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageRead, vecType, readVec, img, coord, SpirVImageOperands.Sample, sampleIdx);
            }
            else
            {
                SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageRead, vecType, readVec, img, coord);
            }
            return _types.BuildResRetFromVec4(readVec, uavCompType, retTy);
        }

        _resources.LoadSampledTextureHandle(handleId, out uint sImg, out _, out var srvKind, out uint srvCompType, out _);
        uint sCoord = BuildIntCoord(srvKind, _ctx.RequireOperand(inst, 3), _ctx.RequireOperand(inst, 4), _ctx.RequireOperand(inst, 5));
        uint sVecType = _types.Vec4ForComp(srvCompType);
        uint fetched = _ctx.AllocId();

        bool isMs = srvKind is DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray;
        uint lodOrSample = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(_ctx.RequireOperand(inst, 2)), SpvScalarKind.Uint));
        bool hasOffset = TryBuildConstTexOffset(srvKind, _ctx.RequireOperand(inst, 6), _ctx.RequireOperand(inst, 7), _ctx.RequireOperand(inst, 8), out uint offsetId);

        uint mask = isMs ? SpirVImageOperands.Sample : SpirVImageOperands.Lod;
        Span<uint> ops = stackalloc uint[9];
        int count = 0;
        ops[count++] = sVecType;
        ops[count++] = fetched;
        ops[count++] = sImg;
        ops[count++] = sCoord;
        if (hasOffset) mask |= SpirVImageOperands.ConstOffset;
        ops[count++] = mask;
        if (!isMs) ops[count++] = lodOrSample;
        if (hasOffset) ops[count++] = offsetId;
        if (isMs) ops[count++] = lodOrSample;
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageFetch, ops[..count]);
        return _types.BuildResRetFromVec4(fetched, srvCompType, retTy);
    }

    internal void EmitTextureStore(LlvmInstruction inst)
    {
        if (!_ctx.Profile.SupportsStorageImageWriteWithoutFormat)
        {
            throw SpirVTranslationDiagnostics.CapabilityRequired(
                _ctx.StageName,
                "shaderStorageImageWriteWithoutFormat",
                "Vulkan device does not support shaderStorageImageWriteWithoutFormat required by DXIL UAV textureStore.");
        }
        _ctx.AddCapability(SpirVCapability.StorageImageWriteWithoutFormat);
        _resources.LoadStorageImageHandle(_ctx.RequireOperand(inst, 1), allowTypedBuffer: false, out uint img, out var uavKind, out uint uavCompType);
        uint coord = BuildIntCoord(uavKind, _ctx.RequireOperand(inst, 2), _ctx.RequireOperand(inst, 3), _ctx.RequireOperand(inst, 4));

        Span<uint> comps = stackalloc uint[4];
        for (int c = 0; c < 4; c++)
        {
            var v = _ctx.EvalValue(_ctx.RequireOperand(inst, 5 + c));
            comps[c] = uavCompType == _ctx.TFloat
                ? _ctx.CoerceScalar(v, SpvScalarKind.Float)
                : (uavCompType == _ctx.TInt
                    ? _ctx.BitcastToInt(_ctx.CoerceScalar(v, SpvScalarKind.Uint))
                    : _ctx.CoerceScalar(v, SpvScalarKind.Uint));
        }
        uint vecType = _types.Vec4ForComp(uavCompType);
        uint texel = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, vecType, texel, comps[0], comps[1], comps[2], comps[3]);
        bool isUavMs = uavKind is DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray;
        if (isUavMs)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageWrite, img, coord, texel, SpirVImageOperands.Sample, _ctx.CInt0);
        }
        else
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageWrite, img, coord, texel);
        }
    }

    internal SpvVal EmitTextureGetDimensions(LlvmInstruction inst, ResolvedHandle h)
    {
        int handleId = _ctx.RequireOperand(inst, 1);
        uint img;
        DxilResourceKind texKind;
        bool isStorageUav = h.ResourceClass == DxilResourceClass.Uav;
        if (isStorageUav)
        {
            _resources.LoadStorageImageHandle(handleId, allowTypedBuffer: false, out img, out texKind, out _);
        }
        else
        {
            _resources.LoadSampledTextureHandle(handleId, out img, out _, out texKind, out _, out _);
        }

        bool isMs = texKind is DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray;
        int comps = texKind switch
        {
            DxilResourceKind.Texture1D => 1,
            DxilResourceKind.Texture1DArray or DxilResourceKind.Texture2D or DxilResourceKind.Texture2DMS or DxilResourceKind.TextureCube => 2,
            _ => 3
        };
        uint sizeType = comps switch { 1 => _ctx.TUint, 2 => _ctx.TUvec2, _ => _ctx.TUvec3 };
        uint texSizeVal = _ctx.AllocId();
        if (isStorageUav || isMs)
        {
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageQuerySize, sizeType, texSizeVal, img);
        }
        else
        {
            int mipOp = _ctx.RequireOperand(inst, 2);
            uint mip = _ctx.IsUndefValue(mipOp)
                ? _ctx.CInt0
                : _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(mipOp), SpvScalarKind.Uint));
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.ImageQuerySizeLod, sizeType, texSizeVal, img, mip);
        }

        uint levels;
        if (isStorageUav)
        {
            levels = _ctx.CUint1;
        }
        else
        {
            levels = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, isMs ? SpirVOp.ImageQuerySamples : SpirVOp.ImageQueryLevels, _ctx.TUint, levels, img);
        }

        uint w = comps == 1 ? texSizeVal : _ctx.ExtractComp(_ctx.TUint, texSizeVal, 0u);
        uint hDim = comps >= 2 ? _ctx.ExtractComp(_ctx.TUint, texSizeVal, 1u) : _ctx.CUint0;
        uint d = comps >= 3 ? _ctx.ExtractComp(_ctx.TUint, texSizeVal, 2u) : _ctx.CUint0;
        return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
        [
            new SpvVal(w, SpvScalarKind.Uint, 32),
            new SpvVal(hDim, SpvScalarKind.Uint, 32),
            new SpvVal(d, SpvScalarKind.Uint, 32),
            new SpvVal(levels, SpvScalarKind.Uint, 32)
        ]);
    }

    internal SpvVal EmitDeriv(uint spvOp, int argValId)
    {
        uint f = _ctx.CoerceScalar(_ctx.EvalValue(argValId), SpvScalarKind.Float);
        uint r = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spvOp, _ctx.TFloat, r, f);
        return new SpvVal(r, SpvScalarKind.Float, 32);
    }

    private void EmitSampleInstruction(
        uint spvOp,
        uint resType,
        uint resId,
        uint sampledImg,
        uint coord,
        uint drefId,
        uint imgMask,
        ReadOnlySpan<uint> imgOps)
    {
        Span<uint> ops = stackalloc uint[12];
        int count = 0;
        ops[count++] = resType;
        ops[count++] = resId;
        ops[count++] = sampledImg;
        ops[count++] = coord;
        if (drefId != 0u) ops[count++] = drefId;
        if (imgMask != 0u)
        {
            ops[count++] = imgMask;
            for (int i = 0; i < imgOps.Length; i++)
            {
                ops[count++] = imgOps[i];
            }
        }
        SpirVModuleBuilder.Emit(_ctx.FuncBody, spvOp, ops[..count]);
    }

    private uint BuildSampleCoord(DxilResourceKind kind, int c0Id, int c1Id, int c2Id, int c3Id)
    {
        uint c0 = _ctx.CoerceScalar(_ctx.EvalValue(c0Id), SpvScalarKind.Float);
        if (kind == DxilResourceKind.Texture1D) return c0;
        uint c1 = _ctx.CoerceScalar(_ctx.EvalValue(c1Id), SpvScalarKind.Float);
        if (kind is DxilResourceKind.Texture1DArray or DxilResourceKind.Texture2D)
        {
            uint v2 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec2, v2, c0, c1);
            return v2;
        }
        uint c2 = _ctx.CoerceScalar(_ctx.EvalValue(c2Id), SpvScalarKind.Float);
        if (kind is DxilResourceKind.Texture2DArray or DxilResourceKind.Texture3D or DxilResourceKind.TextureCube)
        {
            uint v3 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec3, v3, c0, c1, c2);
            return v3;
        }
        uint c3 = _ctx.CoerceScalar(_ctx.EvalValue(c3Id), SpvScalarKind.Float);
        uint v4 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec4, v4, c0, c1, c2, c3);
        return v4;
    }

    private uint BuildGradVector(DxilResourceKind kind, int d0Id, int d1Id, int d2Id)
    {
        uint d0 = _ctx.CoerceScalar(_ctx.EvalValue(d0Id), SpvScalarKind.Float);
        if (kind is DxilResourceKind.Texture1D or DxilResourceKind.Texture1DArray) return d0;
        uint d1 = _ctx.CoerceScalar(_ctx.EvalValue(d1Id), SpvScalarKind.Float);
        if (kind is DxilResourceKind.Texture2D or DxilResourceKind.Texture2DArray)
        {
            uint v2 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec2, v2, d0, d1);
            return v2;
        }
        uint d2 = _ctx.CoerceScalar(_ctx.EvalValue(d2Id), SpvScalarKind.Float);
        uint v3 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TVec3, v3, d0, d1, d2);
        return v3;
    }

    private uint BuildIntCoord(DxilResourceKind kind, int c0Id, int c1Id, int c2Id)
    {
        uint c0 = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(c0Id), SpvScalarKind.Uint));
        if (kind == DxilResourceKind.Texture1D) return c0;
        uint c1 = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(c1Id), SpvScalarKind.Uint));
        if (kind is DxilResourceKind.Texture1DArray or DxilResourceKind.Texture2D or DxilResourceKind.Texture2DMS)
        {
            uint v2 = _ctx.AllocId();
            SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TIvec2, v2, c0, c1);
            return v2;
        }
        uint c2 = _ctx.BitcastToInt(_ctx.CoerceScalar(_ctx.EvalValue(c2Id), SpvScalarKind.Uint));
        uint v3 = _ctx.AllocId();
        SpirVModuleBuilder.Emit(_ctx.FuncBody, SpirVOp.CompositeConstruct, _ctx.TIvec3, v3, c0, c1, c2);
        return v3;
    }

    private bool TryBuildConstTexOffset(DxilResourceKind kind, int o0Id, int o1Id, int o2Id, out uint constVecId)
    {
        constVecId = 0u;
        int dims = kind switch
        {
            DxilResourceKind.Texture1D or DxilResourceKind.Texture1DArray => 1,
            DxilResourceKind.Texture2D or DxilResourceKind.Texture2DArray or DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray => 2,
            DxilResourceKind.Texture3D => 3,
            _ => 0
        };
        if (dims == 0) return false;
        int v0 = _ctx.TryGetConstantInt32(o0Id, out int x) ? x : 0;
        int v1 = dims >= 2 && _ctx.TryGetConstantInt32(o1Id, out int y) ? y : 0;
        int v2 = dims >= 3 && _ctx.TryGetConstantInt32(o2Id, out int z) ? z : 0;
        if (v0 == 0 && v1 == 0 && v2 == 0) return false;

        if (dims == 1)
        {
            constVecId = _ctx.ConstS32(v0);
            return true;
        }
        constVecId = _ctx.AllocId();
        if (dims == 2)
        {
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TIvec2, constVecId, _ctx.ConstS32(v0), _ctx.ConstS32(v1));
        }
        else
        {
            SpirVModuleBuilder.Emit(_ctx.Types, SpirVOp.ConstantComposite, _ctx.TIvec3, constVecId, _ctx.ConstS32(v0), _ctx.ConstS32(v1), _ctx.ConstS32(v2));
        }
        return true;
    }
}
