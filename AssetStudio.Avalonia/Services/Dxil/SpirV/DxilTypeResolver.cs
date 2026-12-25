using System;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Resolves LLVM memory types, DXIL resource kinds, component types, and <c>dx.types.ResRet</c>
/// return aggregates to SPIR-V types and scalar values.
/// </summary>
internal sealed class DxilTypeResolver
{
    private readonly DxilTranslationContext _ctx;

    internal DxilTypeResolver(DxilTranslationContext ctx)
    {
        _ctx = ctx;
    }

    internal uint ConvertLlvmTypeToSpvMemoryType(int llvmTypeId)
    {
        if (_ctx.LlvmTypeToSpv.TryGetValue(llvmTypeId, out uint cached)) return cached;
        var ty = _ctx.Module.GetType(llvmTypeId);
        uint res = ty.Kind switch
        {
            LlvmTypeKind.Float or LlvmTypeKind.Half => _ctx.TFloat,
            LlvmTypeKind.Integer => ty.BitWidth == 1
                ? _ctx.TBool
                : (ty.BitWidth <= 32
                    ? _ctx.TUint
                    : throw SpirVTranslationDiagnostics.UnsupportedFeature(
                        _ctx.StageName,
                        "Int64MemoryType",
                        $"Unsupported {ty.BitWidth}-bit integer in DXIL memory type.")),
            LlvmTypeKind.Vector => MapVectorSpvType(
                ConvertLlvmTypeToSpvMemoryType(ty.ElementTypeId),
                ty.ElementCount is >= 2 and <= 4
                    ? (int)ty.ElementCount
                    : throw SpirVTranslationDiagnostics.UnsupportedFeature(
                        _ctx.StageName,
                        "VectorWidth",
                        $"Unsupported DXIL vector width {ty.ElementCount}.")),
            LlvmTypeKind.Array => _ctx.GetArrayType(
                ConvertLlvmTypeToSpvMemoryType(ty.ElementTypeId),
                ty.ElementCount is > 0 and <= uint.MaxValue
                    ? (uint)ty.ElementCount
                    : throw SpirVTranslationDiagnostics.InvalidBytecode(
                        _ctx.StageName,
                        $"Invalid DXIL array element count {ty.ElementCount}.")),
            LlvmTypeKind.Struct => BuildSpvStructType(ty),
            _ => throw SpirVTranslationDiagnostics.UnsupportedFeature(
                _ctx.StageName,
                "LlvmMemoryType",
                $"Unsupported LLVM memory type kind '{ty.Kind}' in DXIL.")
        };
        _ctx.LlvmTypeToSpv[llvmTypeId] = res;
        return res;
    }

    private uint BuildSpvStructType(LlvmType ty)
    {
        int memberCount = ty.MemberTypeIds.Length;
        Span<uint> fields = memberCount <= 32 ? stackalloc uint[memberCount] : new uint[memberCount];
        for (int i = 0; i < memberCount; i++)
        {
            fields[i] = ConvertLlvmTypeToSpvMemoryType(ty.MemberTypeIds[i]);
        }
        uint id = _ctx.AllocId();
        SpirVModuleBuilder.EmitPrefixed(_ctx.Types, SpirVOp.TypeStruct, id, fields);
        return id;
    }

    private uint MapVectorSpvType(uint elemSpvType, int count)
    {
        if (elemSpvType == _ctx.TFloat)
        {
            return count switch
            {
                2 => _ctx.TVec2,
                3 => _ctx.TVec3,
                4 => _ctx.TVec4,
                _ => throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName, "VectorWidth", $"Unsupported float vector width {count}.")
            };
        }
        if (elemSpvType == _ctx.TUint)
        {
            return count switch
            {
                2 => _ctx.TUvec2,
                3 => _ctx.TUvec3,
                4 => _ctx.TUvec4,
                _ => throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName, "VectorWidth", $"Unsupported uint vector width {count}.")
            };
        }
        if (elemSpvType == _ctx.TInt)
        {
            return count switch
            {
                2 => _ctx.TIvec2,
                3 => _ctx.TIvec3,
                4 => _ctx.TIvec4,
                _ => throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName, "VectorWidth", $"Unsupported int vector width {count}.")
            };
        }
        throw SpirVTranslationDiagnostics.UnsupportedFeature(
            _ctx.StageName, "VectorElementType", $"Unsupported SPIR-V vector element type {elemSpvType}.");
    }

    internal (uint Dim, uint Arrayed, uint Ms) MapImageDimension(DxilResourceKind kind, bool isStorage)
    {
        switch (kind)
        {
            case DxilResourceKind.Texture1D:
                _ctx.AddCapability(isStorage ? SpirVCapability.Image1D : SpirVCapability.Sampled1D);
                return (SpirVDim.Dim1D, 0u, 0u);
            case DxilResourceKind.Texture1DArray:
                _ctx.AddCapability(isStorage ? SpirVCapability.Image1D : SpirVCapability.Sampled1D);
                return (SpirVDim.Dim1D, 1u, 0u);
            case DxilResourceKind.Texture2D:
                return (SpirVDim.Dim2D, 0u, 0u);
            case DxilResourceKind.Texture2DArray:
                return (SpirVDim.Dim2D, 1u, 0u);
            case DxilResourceKind.Texture2DMS:
                if (isStorage) _ctx.AddCapability(SpirVCapability.StorageImageMultisample);
                return (SpirVDim.Dim2D, 0u, 1u);
            case DxilResourceKind.Texture2DMSArray:
                _ctx.AddCapability(SpirVCapability.ImageMSArray);
                if (isStorage) _ctx.AddCapability(SpirVCapability.StorageImageMultisample);
                return (SpirVDim.Dim2D, 1u, 1u);
            case DxilResourceKind.Texture3D:
                return (SpirVDim.Dim3D, 0u, 0u);
            case DxilResourceKind.TextureCube:
                return (SpirVDim.Cube, 0u, 0u);
            case DxilResourceKind.TextureCubeArray:
                if (!_ctx.Profile.SupportsImageCubeArray)
                {
                    throw SpirVTranslationDiagnostics.CapabilityRequired(
                        _ctx.StageName,
                        "ImageCubeArray",
                        "Vulkan device does not support TextureCubeArray (imageCubeArray disabled).");
                }
                _ctx.AddCapability(SpirVCapability.ImageCubeArray);
                if (!isStorage) _ctx.AddCapability(SpirVCapability.SampledCubeArray);
                return (SpirVDim.Cube, 1u, 0u);
            default:
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    _ctx.StageName, "ImageResourceKind", $"Unsupported DXIL image resource kind '{kind}'.");
        }
    }

    internal uint MapComponentSpvType(DxilComponentType comp) => comp switch
    {
        DxilComponentType.I32 or DxilComponentType.I16 => _ctx.TInt,
        DxilComponentType.U32 or DxilComponentType.U16 => _ctx.TUint,
        _ => _ctx.TFloat
    };

    internal uint Vec4ForComp(uint compType) =>
        compType == _ctx.TInt ? _ctx.TIvec4 : compType == _ctx.TUint ? _ctx.TUvec4 : _ctx.TVec4;

    internal uint ZeroVec4ForComp(uint compType) =>
        compType == _ctx.TInt ? _ctx.CIvec4Zero : compType == _ctx.TUint ? _ctx.CUvec4Zero : _ctx.CVec4Zero;

    internal SpvVal WrapScalarId(uint id, LlvmType ty) =>
        ty.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half
            ? new SpvVal(id, SpvScalarKind.Float, 32)
            : (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth == 1
                ? new SpvVal(id, SpvScalarKind.Bool, 1)
                : new SpvVal(id, SpvScalarKind.Uint, ty.BitWidth > 0 ? ty.BitWidth : 32));

    internal SpvVal BuildResRetFromVec4(uint vecId, uint vecCompType, LlvmType retTy)
    {
        bool retFloat = retTy.Kind == LlvmTypeKind.Struct && retTy.MemberTypeIds.Length > 0
            && _ctx.Module.GetType(retTy.MemberTypeIds[0]).Kind is LlvmTypeKind.Float or LlvmTypeKind.Half;
        var fields = new SpvVal[5];
        for (int c = 0; c < 4; c++)
        {
            uint comp = _ctx.ExtractComp(vecCompType, vecId, (uint)c);
            if (retFloat)
            {
                if (vecCompType != _ctx.TFloat)
                {
                    comp = _ctx.BitcastToFloat(vecCompType == _ctx.TInt ? _ctx.BitcastToUint(comp) : comp);
                }
                fields[c] = new SpvVal(comp, SpvScalarKind.Float, 32);
            }
            else
            {
                if (vecCompType == _ctx.TFloat || vecCompType == _ctx.TInt)
                {
                    comp = _ctx.BitcastToUint(comp);
                }
                fields[c] = new SpvVal(comp, SpvScalarKind.Uint, 32);
            }
        }
        fields[4] = new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32);
        return new SpvVal(0u, retFloat ? SpvScalarKind.Float : SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
    }

    internal SpvVal BuildResRetScalar(uint floatId)
    {
        var fields = new SpvVal[5];
        fields[0] = new SpvVal(floatId, SpvScalarKind.Float, 32);
        fields[1] = new SpvVal(_ctx.CFloat0, SpvScalarKind.Float, 32);
        fields[2] = new SpvVal(_ctx.CFloat0, SpvScalarKind.Float, 32);
        fields[3] = new SpvVal(_ctx.CFloat0, SpvScalarKind.Float, 32);
        fields[4] = new SpvVal(_ctx.CUint0, SpvScalarKind.Uint, 32);
        return new SpvVal(0u, SpvScalarKind.Float, 32, IsAggregate: true, Fields: fields);
    }
}
