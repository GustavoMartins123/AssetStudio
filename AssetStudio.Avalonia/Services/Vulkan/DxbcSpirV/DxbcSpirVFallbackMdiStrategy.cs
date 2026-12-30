using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV;

/// <summary>
/// Encapsulates the Fallback PBR Multi-Draw Indirect (MDI) and optional bindless texture
/// specialization hooks applied to Vertex/Pixel shaders:
/// rewrites <c>cb1</c> (and <c>cb7</c> in extended mode) reads to SSBO <c>t10_mdi_draws</c>
/// (stride 68 uints standard, 116 uints extended), forwards <c>gl_InstanceIndex</c> across
/// Location 8, and redirects PS texture slots (<c>{0,1,2,3,6,7,8}</c>, plus
/// <c>{38,39,40}</c> in extended mode) to Set 1 Binding 0 <c>RuntimeArray&lt;Image2D&gt;</c> when bindless.
/// </summary>
internal sealed class DxbcSpirVFallbackMdiStrategy(bool bindless, bool extended = false)
{
    internal bool Bindless { get; } = bindless;
    internal bool Extended { get; } = extended;
    internal uint StrideUInts => Extended
        ? VulkanDxbcToSpirVTranslator.FallbackMdiExtendedDrawDataStrideUInts
        : VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataStrideUInts;
    internal uint MdiDrawDataSsboVar { get; private set; }
    internal uint MdiDrawIndexOutVar { get; private set; }
    internal uint MdiDrawIndexInVar { get; private set; }
    internal uint BindlessTextures2DVar { get; private set; }
    internal uint BindlessImageType2D { get; private set; }
    internal uint BindlessSampledImageType2D { get; private set; }

    internal static bool TryGetBindlessFallbackTexWordOffset(int slot, out uint wordOffset) =>
        TryGetBindlessFallbackTexWordOffset(slot, extended: false, out wordOffset);

    internal static bool TryGetBindlessFallbackTexWordOffset(int slot, bool extended, out uint wordOffset)
    {
        switch (slot)
        {
            case 0: wordOffset = 60u; return true; // BaseMap
            case 1: wordOffset = 61u; return true; // NormalMap
            case 2: wordOffset = 62u; return true; // MaskMap
            case 3: wordOffset = 63u; return true; // EmissionMap
            case 6: wordOffset = 64u; return true; // Lightmap
            case 7: wordOffset = 65u; return true; // LightmapDir
            case 8: wordOffset = 66u; return true; // ShadowMask
            case VulkanDxbcToSpirVTranslator.FallbackDetailAlbedoMapSlot when extended:
                wordOffset = 67u;
                return true;
            case VulkanDxbcToSpirVTranslator.FallbackDetailNormalMapSlot when extended:
                wordOffset = 68u;
                return true;
            case VulkanDxbcToSpirVTranslator.FallbackHeightMapSlot when extended:
                wordOffset = 69u;
                return true;
            default: wordOffset = 0u; return false;
        }
    }

    internal bool ShouldSkipConstantBufferSlot(int slot) =>
        slot == 1 || (Extended && slot == VulkanDxbcToSpirVTranslator.FallbackExtendedCbSlot);

    internal bool ShouldSkipSrvSlot(DxbcShaderStage stage, int slot) =>
        Bindless && stage == DxbcShaderStage.Pixel && TryGetBindlessFallbackTexWordOffset(slot, Extended, out _);

    internal void DeclareDrawDataSsbo(DxbcSpirVTranslationContext ctx)
    {
        uint mdiBinding = (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(
            ctx.Program.Stage,
            SpirVDescriptorBindings.SrvBank,
            VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataSlot);
        MdiDrawDataSsboVar = DxbcSpirVResourceBinder.DeclareSsboVariable(ctx, mdiBinding, "t10_mdi_draws", nonWritable: true);
    }

    internal void DeclareBindlessTexturesIfEnabled(DxbcSpirVTranslationContext ctx)
    {
        if (!Bindless || ctx.Program.Stage != DxbcShaderStage.Pixel)
        {
            return;
        }

        ctx.AddCapability(SpirVCapability.ShaderNonUniform);
        ctx.AddCapability(SpirVCapability.RuntimeDescriptorArray);
        ctx.AddCapability(SpirVCapability.SampledImageArrayNonUniformIndexing);
        ctx.AddExtension(SpirVConstants.ExtDescriptorIndexing);

        BindlessImageType2D = ctx.GetImageType(ctx.TFloat, SpirVDim.Dim2D, depth: 0u, arrayed: 0u, ms: 0u, sampled: 1u, format: SpirVImageFormat.Unknown);
        BindlessSampledImageType2D = ctx.GetSampledImageType(BindlessImageType2D);
        uint rtArr = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.TypeRuntimeArray, rtArr, BindlessImageType2D);
        uint ptrRtArr = ctx.GetPointerType(SpirVStorageClass.UniformConstant, rtArr);
        BindlessTextures2DVar = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrRtArr, BindlessTextures2DVar, SpirVStorageClass.UniformConstant);
        ctx.EmitName(BindlessTextures2DVar, "bindless_textures_2d");
        ctx.Decorate(BindlessTextures2DVar, SpirVDecoration.DescriptorSet, 1u);
        ctx.Decorate(BindlessTextures2DVar, SpirVDecoration.Binding, 0u);
    }

    internal void DeclareVertexOrDomainOutputIo(DxbcSpirVTranslationContext ctx)
    {
        if (ctx.Program.Stage != DxbcShaderStage.Vertex)
        {
            throw SpirVTranslationDiagnostics.UnsupportedFeature(
                ctx.StageName,
                "Fallback PBR MDI",
                $"Fallback PBR MDI draw-index output via BuiltIn InstanceIndex is only valid in Vertex shaders (got {ctx.Program.Stage}).");
        }
        if (ctx.VsInstanceIndexVar == 0)
        {
            ctx.VsInstanceIndexVar = DxbcSpirVStageIoEmitter.DeclareBuiltInInput(ctx, ctx.TUint, SpirVBuiltIn.InstanceIndex);
        }
        uint ptrOutUint = ctx.GetPointerType(SpirVStorageClass.Output, ctx.TUint);
        MdiDrawIndexOutVar = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrOutUint, MdiDrawIndexOutVar, SpirVStorageClass.Output);
        ctx.EmitName(MdiDrawIndexOutVar, "out_mdi_draw_index");
        ctx.Decorate(MdiDrawIndexOutVar, SpirVDecoration.Location, VulkanDxbcToSpirVTranslator.FallbackMdiDrawIndexLocation);
        ctx.Decorate(MdiDrawIndexOutVar, SpirVDecoration.Flat);
        ctx.InterfaceVars.Add(MdiDrawIndexOutVar);
    }

    internal void DeclarePixelInputIo(DxbcSpirVTranslationContext ctx)
    {
        uint ptrInUint = ctx.GetPointerType(SpirVStorageClass.Input, ctx.TUint);
        MdiDrawIndexInVar = ctx.AllocId();
        SpirVModuleBuilder.Emit(ctx.Types, SpirVOp.Variable, ptrInUint, MdiDrawIndexInVar, SpirVStorageClass.Input);
        ctx.EmitName(MdiDrawIndexInVar, "in_mdi_draw_index");
        ctx.Decorate(MdiDrawIndexInVar, SpirVDecoration.Location, VulkanDxbcToSpirVTranslator.FallbackMdiDrawIndexLocation);
        ctx.Decorate(MdiDrawIndexInVar, SpirVDecoration.Flat);
        ctx.InterfaceVars.Add(MdiDrawIndexInVar);
    }

    internal void FlushVertexOrDomainDrawIndex(DxbcSpirVTranslationContext ctx)
    {
        if (MdiDrawIndexOutVar != 0 && ctx.VsInstanceIndexVar != 0)
        {
            uint instIdx = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TUint, instIdx, ctx.VsInstanceIndexVar);
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Store, MdiDrawIndexOutVar, instIdx);
        }
    }

    internal bool TryLoadConstantBufferVec4(
        DxbcSpirVTranslationContext ctx,
        DxbcSpirVOperandCodec codec,
        int slot,
        DxbcOperandIndex elementIndex,
        out uint vec4Id)
    {
        uint slotWordOffset;
        if (slot == 1)
        {
            slotWordOffset = 0u;
        }
        else if (Extended && slot == VulkanDxbcToSpirVTranslator.FallbackExtendedCbSlot)
        {
            slotWordOffset = VulkanDxbcToSpirVTranslator.FallbackMdiExtendedCbWordOffset;
        }
        else
        {
            vec4Id = 0u;
            return false;
        }

        if (MdiDrawDataSsboVar != 0)
        {
            uint drawIdx = ctx.AllocId();
            uint drawIdxVar;
            if (ctx.Program.Stage == DxbcShaderStage.Vertex)
            {
                drawIdxVar = ctx.VsInstanceIndexVar;
            }
            else if (ctx.Program.Stage == DxbcShaderStage.Pixel)
            {
                drawIdxVar = MdiDrawIndexInVar;
            }
            else
            {
                throw SpirVTranslationDiagnostics.UnsupportedFeature(
                    ctx.StageName,
                    "Fallback PBR MDI",
                    $"Fallback PBR MDI draw-index read is only supported in Vertex and Pixel shaders (got {ctx.Program.Stage}).");
            }
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TUint, drawIdx, drawIdxVar);
            uint elemIdx = codec.EvalIndexUint(elementIndex);
            uint drawBase = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.IMul, ctx.TUint, drawBase, drawIdx, ctx.ConstU32(StrideUInts));
            uint elemWords = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.ShiftLeftLogical, ctx.TUint, elemWords, elemIdx, ctx.ConstU32(2u));
            uint wordBase = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.IAdd, ctx.TUint, wordBase, drawBase, elemWords);
            if (slotWordOffset != 0u)
            {
                uint offsetWordBase = ctx.AllocId();
                SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.IAdd, ctx.TUint, offsetWordBase, wordBase, ctx.ConstU32(slotWordOffset));
                wordBase = offsetWordBase;
            }
            vec4Id = DxbcSpirVBufferEmitter.LoadSsboVec4(ctx, codec, MdiDrawDataSsboVar, wordBase);
            return true;
        }

        vec4Id = 0u;
        return false;
    }

    internal bool TryResolveBindlessSampledImage(
        DxbcSpirVTranslationContext ctx,
        DxbcOperand resourceOp,
        uint samplerId,
        out DxbcResourceDimension dim,
        out uint combinedId)
    {
        if (Bindless &&
            BindlessTextures2DVar != 0 &&
            resourceOp.Type == DxbcOperandType.Resource &&
            resourceOp.Indices.Length > 0 &&
            TryGetBindlessFallbackTexWordOffset((int)resourceOp.Indices[0].Immediate, Extended, out uint texWordOff))
        {
            dim = DxbcResourceDimension.Texture2D;
            uint drawIdx = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TUint, drawIdx, MdiDrawIndexInVar);
            uint drawBase = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.IMul, ctx.TUint, drawBase, drawIdx, ctx.ConstU32(StrideUInts));
            uint wordAddr = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.IAdd, ctx.TUint, wordAddr, drawBase, ctx.ConstU32(texWordOff));
            uint idxPtr = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ctx.TPtrSsboUint, idxPtr, MdiDrawDataSsboVar, ctx.CInt0, wordAddr);
            uint texIdx = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, ctx.TUint, texIdx, idxPtr);
            ctx.Decorate(texIdx, SpirVDecoration.NonUniform);

            uint ptrImg = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.AccessChain, ctx.GetPointerType(SpirVStorageClass.UniformConstant, BindlessImageType2D), ptrImg, BindlessTextures2DVar, texIdx);
            ctx.Decorate(ptrImg, SpirVDecoration.NonUniform);
            uint img = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.Load, BindlessImageType2D, img, ptrImg);
            ctx.Decorate(img, SpirVDecoration.NonUniform);
            combinedId = ctx.AllocId();
            SpirVModuleBuilder.Emit(ctx.FuncBody, SpirVOp.SampledImage, BindlessSampledImageType2D, combinedId, img, samplerId);
            ctx.Decorate(combinedId, SpirVDecoration.NonUniform);
            return true;
        }

        dim = DxbcResourceDimension.Unknown;
        combinedId = 0u;
        return false;
    }
}
