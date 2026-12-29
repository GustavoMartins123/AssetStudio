using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Declares SPIR-V descriptor variables (CBV, SRV, Sampler, UAV, append/consume counters),
/// Workgroup TGSM arrays, and Private ICB tables with stage-isolated Direct3D binding slots.
/// </summary>
internal static class DxbcSpirVResourceBinder
{
    internal static void DeclareResources(DxbcSpirVTranslationContext ctx)
    {
        var program = ctx.Program;

        // Constant buffers (bank 0)
        var cbCounts = new Dictionary<int, int>();
        foreach (var cb in program.ConstantBuffers)
        {
            cbCounts[cb.Slot] = Math.Max(1, cb.Vec4Count);
        }

        // Ensure declared count covers all static CB accesses
        foreach (var inst in program.Instructions)
        {
            foreach (var op in inst.Operands)
            {
                if (op.Type == DxbcOperandType.ConstantBuffer && op.Indices.Length >= 2 && !op.Indices[0].IsRelative)
                {
                    int slot = (int)op.Indices[0].Immediate;
                    if (!cbCounts.ContainsKey(slot))
                    {
                        throw SpirVTranslationDiagnostics.MissingDeclaration(ctx.StageName, $"cb{slot}", $"DXBC {program.Stage} shader");
                    }
                    if (!op.Indices[1].IsRelative)
                    {
                        int needed = checked((int)op.Indices[1].Immediate + 1);
                        if (needed > cbCounts[slot]) cbCounts[slot] = needed;
                    }
                }
            }
        }

        foreach (var (slot, vec4Count) in cbCounts)
        {
            if (ctx.FallbackMdi != null && ctx.FallbackMdi.ShouldSkipConstantBufferSlot(slot))
            {
                continue;
            }
            uint arrType = ctx.GetArrayType(ctx.TVec4, (uint)vec4Count, arrayStride: 16u);
            uint structType = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.TypeStruct, structType, arrType);
            ctx.Decorate(structType, SpirVDecoration.Block);
            ctx.MemberDecorate(structType, 0u, SpirVDecoration.Offset, 0u);
            uint ptrStruct = ctx.GetPointerType(SpirVStorageClass.Uniform, structType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrStruct, varId, SpirVStorageClass.Uniform);
            ctx.EmitName(varId, $"cb{slot}_0");
            ctx.Decorate(varId, SpirVDecoration.DescriptorSet, 0u);
            ctx.Decorate(varId, SpirVDecoration.Binding, (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(program.Stage, SpirVDescriptorBindings.CbvBank, slot));
            ctx.CbVars[slot] = new DxbcSpirVConstantBufferInfo(varId, vec4Count);
        }

        ctx.FallbackMdi?.DeclareDrawDataSsbo(ctx);

        // SRVs (bank 1): Sampled images OR read-only storage buffers
        foreach (var res in program.Resources)
        {
            if (ctx.FallbackMdi != null && ctx.FallbackMdi.ShouldSkipSrvSlot(program.Stage, res.Slot))
            {
                continue;
            }
            uint binding = (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(program.Stage, SpirVDescriptorBindings.SrvBank, res.Slot);
            if (res.Dimension is DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.Buffer)
            {
                uint ssboVar = DeclareSsboVariable(ctx, binding, $"t{res.Slot}", nonWritable: true);
                ctx.SrvResources[res.Slot] = new DxbcSpirVSrvResource(res.Slot, res.Dimension, res.ReturnType, res.Stride, true, ssboVar, 0, 0);
            }
            else
            {
                (uint dim, uint arrayed, uint ms) = MapImageDimension(ctx, res.Dimension, isStorage: false);
                uint depth = ctx.ComparisonTextures.Contains(res.Slot) ? 2u : 0u;
                uint sampledScalar = res.ReturnType switch
                {
                    DxbcReturnType.UInt => ctx.TUint,
                    DxbcReturnType.SInt => ctx.TInt,
                    _ => ctx.TFloat
                };
                uint imgType = ctx.GetImageType(sampledScalar, dim, depth, arrayed, ms, sampled: 1u, format: SpirVImageFormat.Unknown);
                uint sampledImgType = ctx.GetSampledImageType(imgType);
                uint ptrImg = ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType);
                uint varId = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrImg, varId, SpirVStorageClass.UniformConstant);
                ctx.EmitName(varId, $"t{res.Slot}");
                ctx.Decorate(varId, SpirVDecoration.DescriptorSet, 0u);
                ctx.Decorate(varId, SpirVDecoration.Binding, binding);
                ctx.SrvResources[res.Slot] = new DxbcSpirVSrvResource(res.Slot, res.Dimension, res.ReturnType, res.Stride, false, varId, imgType, sampledImgType);
            }
        }

        ctx.FallbackMdi?.DeclareBindlessTexturesIfEnabled(ctx);

        // Samplers (bank 2)
        foreach (var samp in program.Samplers)
        {
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ctx.TPtrUnifSampler, varId, SpirVStorageClass.UniformConstant);
            ctx.EmitName(varId, $"s{samp.Slot}");
            ctx.Decorate(varId, SpirVDecoration.DescriptorSet, 0u);
            ctx.Decorate(varId, SpirVDecoration.Binding, (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(program.Stage, SpirVDescriptorBindings.SamplerBank, samp.Slot));
            ctx.SamplerVars[samp.Slot] = varId;
        }

        // UAVs (bank 3): Storage images OR read-write storage buffers
        foreach (var uav in program.UnorderedAccessViews)
        {
            uint binding = (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(program.Stage, SpirVDescriptorBindings.UavBank, uav.Slot);
            if (uav.Dimension is DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.Buffer)
            {
                uint ssboVar = DeclareSsboVariable(ctx, binding, $"u{uav.Slot}", nonWritable: false);
                ctx.UavResources[uav.Slot] = new DxbcSpirVUavResource(uav.Slot, uav.Dimension, uav.ReturnType, uav.Stride, true, ssboVar, 0);
                if (ctx.CounterUavSlots.Contains(uav.Slot) && uav.Slot < SpirVDescriptorBindings.UavCounterSlotOffset)
                {
                    uint cntBinding = (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(
                        program.Stage,
                        SpirVDescriptorBindings.UavBank,
                        SpirVDescriptorBindings.UavCounterSlotOffset + uav.Slot);
                    ctx.UavCounterVars[uav.Slot] = DeclareSsboVariable(ctx, cntBinding, $"u{uav.Slot}_counter", nonWritable: false);
                }
            }
            else
            {
                (uint dim, uint arrayed, uint ms) = MapImageDimension(ctx, uav.Dimension, isStorage: true);
                bool isAtomicImage = ctx.AtomicUavSlots.Contains(uav.Slot);
                DxbcReturnType effectiveReturnType = isAtomicImage && uav.ReturnType != DxbcReturnType.SInt
                    ? DxbcReturnType.UInt
                    : uav.ReturnType;
                uint sampledScalar = effectiveReturnType switch
                {
                    DxbcReturnType.UInt => ctx.TUint,
                    DxbcReturnType.SInt => ctx.TInt,
                    _ => ctx.TFloat
                };
                uint format = isAtomicImage
                    ? (effectiveReturnType == DxbcReturnType.SInt ? SpirVImageFormat.R32i : SpirVImageFormat.R32ui)
                    : ctx.ExplicitFormatImageUavSlots.Contains(uav.Slot)
                        ? effectiveReturnType switch
                        {
                            DxbcReturnType.SInt => SpirVImageFormat.Rgba32i,
                            DxbcReturnType.UInt => SpirVImageFormat.Rgba32ui,
                            _ => SpirVImageFormat.Rgba32f
                        }
                        : SpirVImageFormat.Unknown;
                uint imgType = ctx.GetImageType(sampledScalar, dim, depth: 0u, arrayed, ms, sampled: 2u, format: format);
                uint ptrImg = ctx.GetPointerType(SpirVStorageClass.UniformConstant, imgType);
                uint varId = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrImg, varId, SpirVStorageClass.UniformConstant);
                ctx.EmitName(varId, $"u{uav.Slot}");
                ctx.Decorate(varId, SpirVDecoration.DescriptorSet, 0u);
                ctx.Decorate(varId, SpirVDecoration.Binding, binding);
                ctx.UavResources[uav.Slot] = new DxbcSpirVUavResource(uav.Slot, uav.Dimension, effectiveReturnType, uav.Stride, false, varId, imgType);
            }
        }

        // Thread-group shared memory (TGSM)
        foreach (var tgsm in program.ThreadGroupSharedMemories)
        {
            uint totalBytes = tgsm.IsStructured ? checked(tgsm.Stride * tgsm.Count) : tgsm.Count;
            uint wordCount = Math.Max(1u, (totalBytes + 3u) / 4u);
            uint arrType = ctx.GetArrayType(ctx.TUint, wordCount);
            uint ptrArr = ctx.GetPointerType(SpirVStorageClass.Workgroup, arrType);
            uint varId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrArr, varId, SpirVStorageClass.Workgroup);
            ctx.TgsmVars[tgsm.Slot] = new DxbcSpirVTgsmInfo(varId, tgsm.IsStructured ? tgsm.Stride : 4u, wordCount, tgsm.IsStructured);
        }

        // Immediate Constant Buffer (icb)
        if (program.ImmediateConstantBuffer.Length > 0)
        {
            int vec4Count = (program.ImmediateConstantBuffer.Length + 3) / 4;
            uint[] vecIds = new uint[vec4Count];
            for (int i = 0; i < vec4Count; i++)
            {
                uint x = ctx.ConstF32Bits(i * 4 + 0 < program.ImmediateConstantBuffer.Length ? program.ImmediateConstantBuffer[i * 4 + 0] : 0u);
                uint y = ctx.ConstF32Bits(i * 4 + 1 < program.ImmediateConstantBuffer.Length ? program.ImmediateConstantBuffer[i * 4 + 1] : 0u);
                uint z = ctx.ConstF32Bits(i * 4 + 2 < program.ImmediateConstantBuffer.Length ? program.ImmediateConstantBuffer[i * 4 + 2] : 0u);
                uint w = ctx.ConstF32Bits(i * 4 + 3 < program.ImmediateConstantBuffer.Length ? program.ImmediateConstantBuffer[i * 4 + 3] : 0u);
                uint vid = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.ConstantComposite, ctx.TVec4, vid, x, y, z, w);
                vecIds[i] = vid;
            }
            uint arrType = ctx.GetArrayType(ctx.TVec4, (uint)vec4Count);
            uint initConst = ctx.AllocId();
            SpirVModuleBuilder.EmitPrefixed(ctx.Types, SpirVOp.ConstantComposite, arrType, initConst, vecIds);
            uint ptrPrivArr = ctx.GetPointerType(SpirVStorageClass.Private, arrType);
            ctx.IcbVar = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrPrivArr, ctx.IcbVar, SpirVStorageClass.Private, initConst);
        }
    }

    internal static uint DeclareSsboVariable(DxbcSpirVTranslationContext ctx, uint binding, string name, bool nonWritable)
    {
        uint rtArr = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.TypeRuntimeArray, rtArr, ctx.TUint);
        ctx.Decorate(rtArr, SpirVDecoration.ArrayStride, 4u);
        uint ssboStruct = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.TypeStruct, ssboStruct, rtArr);
        ctx.Decorate(ssboStruct, ctx.SsboBlockDecoration);
        ctx.MemberDecorate(ssboStruct, 0u, SpirVDecoration.Offset, 0u);
        if (nonWritable)
        {
            ctx.MemberDecorate(ssboStruct, 0u, SpirVDecoration.NonWritable);
        }
        uint storageClass = ctx.SsboStorageClass;
        uint ptrSsbo = ctx.GetPointerType(storageClass, ssboStruct);
        uint varId = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrSsbo, varId, storageClass);
        ctx.EmitName(varId, name);
        ctx.Decorate(varId, SpirVDecoration.DescriptorSet, 0u);
        ctx.Decorate(varId, SpirVDecoration.Binding, binding);
        return varId;
    }

    internal static (uint Dim, uint Arrayed, uint Ms) MapImageDimension(
        DxbcSpirVTranslationContext ctx,
        DxbcResourceDimension dim,
        bool isStorage)
    {
        switch (dim)
        {
            case DxbcResourceDimension.Texture1D:
                ctx.AddCapability(isStorage ? SpirVCapability.Image1D : SpirVCapability.Sampled1D);
                return (SpirVDim.Dim1D, 0u, 0u);
            case DxbcResourceDimension.Texture1DArray:
                ctx.AddCapability(isStorage ? SpirVCapability.Image1D : SpirVCapability.Sampled1D);
                return (SpirVDim.Dim1D, 1u, 0u);
            case DxbcResourceDimension.Texture2D:
                return (SpirVDim.Dim2D, 0u, 0u);
            case DxbcResourceDimension.Texture2DArray:
                return (SpirVDim.Dim2D, 1u, 0u);
            case DxbcResourceDimension.Texture2DMultisample:
                return (SpirVDim.Dim2D, 0u, 1u);
            case DxbcResourceDimension.Texture2DMultisampleArray:
                ctx.AddCapability(SpirVCapability.ImageMSArray);
                return (SpirVDim.Dim2D, 1u, 1u);
            case DxbcResourceDimension.Texture3D:
                return (SpirVDim.Dim3D, 0u, 0u);
            case DxbcResourceDimension.TextureCube:
                return (SpirVDim.Cube, 0u, 0u);
            case DxbcResourceDimension.TextureCubeArray:
                if (!ctx.Profile.SupportsImageCubeArray)
                {
                    throw SpirVTranslationDiagnostics.CapabilityRequired(
                        ctx.StageName,
                        "imageCubeArray",
                        "Vulkan device does not support TextureCubeArray (imageCubeArray feature disabled).");
                }
                ctx.AddCapability(SpirVCapability.ImageCubeArray);
                if (!isStorage) ctx.AddCapability(SpirVCapability.SampledCubeArray);
                return (SpirVDim.Cube, 1u, 0u);
            default:
                throw SpirVTranslationDiagnostics.UnsupportedFeature(ctx.StageName, $"DXBC resource dimension {dim}");
        }
    }

    internal static DxbcSpirVSrvResource RequireSrv(DxbcSpirVTranslationContext ctx, DxbcOperand op)
    {
        int slot = (int)op.Indices[0].Immediate;
        if (!ctx.SrvResources.TryGetValue(slot, out var srv))
        {
            throw SpirVTranslationDiagnostics.MissingDeclaration(ctx.StageName, $"t{slot}", $"DXBC {ctx.Program.Stage} shader");
        }
        return srv;
    }

    internal static uint RequireSampler(DxbcSpirVTranslationContext ctx, DxbcOperand op)
    {
        int slot = (int)op.Indices[0].Immediate;
        if (!ctx.SamplerVars.TryGetValue(slot, out uint varId))
        {
            throw SpirVTranslationDiagnostics.MissingDeclaration(ctx.StageName, $"s{slot}", $"DXBC {ctx.Program.Stage} shader");
        }
        return varId;
    }
}
