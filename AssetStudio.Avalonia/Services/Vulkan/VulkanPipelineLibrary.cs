using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanPipelineState;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>Builds native stages, precompiles primary variants and reuses the device pipeline cache.</summary>
internal sealed unsafe class VulkanPipelineLibrary(
    VulkanContext context,
    VulkanContextCapabilities caps,
    VulkanShaderTargetProfile shaderTargetProfile,
    VulkanShaderTranslator translator,
    VulkanSpirVReflector reflector,
    VulkanPipelineLayouts layouts,
    VulkanTextureFormats formats,
    VulkanRenderTargetCache targets)
{
    internal long PipelinesCreatedDuringDraw { get; set; }

    internal VkGraphicsPipelineResource CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);

        if ((desc.Hull != null || desc.Domain != null || desc.NativeHull != null || desc.NativeDomain != null) &&
            !caps.SupportsTessellationShader)
        {
            throw new NotSupportedException("This Vulkan device does not support tessellation shaders.");
        }
        if ((desc.Geometry != null || desc.NativeGeometry != null) && !caps.SupportsGeometryShader)
        {
            throw new NotSupportedException("This Vulkan device does not support geometry shaders.");
        }

        var stages = new List<CompiledSpirVStage>(5);

        try
        {
            stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Vertex, VK_SHADER_STAGE_VERTEX_BIT, desc.NativeVertex, desc.Vertex, required: true, desc.SpecializationConstants)!);

            if (desc.NativeHull != null || desc.Hull != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Hull, VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT, desc.NativeHull, desc.Hull, required: true, desc.SpecializationConstants)!);
            }
            if (desc.NativeDomain != null || desc.Domain != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Domain, VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT, desc.NativeDomain, desc.Domain, required: true, desc.SpecializationConstants)!);
            }
            if (desc.NativeGeometry != null || desc.Geometry != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Geometry, VK_SHADER_STAGE_GEOMETRY_BIT, desc.NativeGeometry, desc.Geometry, required: true, desc.SpecializationConstants)!);
            }
            if (desc.NativeFragment != null || desc.Fragment != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Pixel, VK_SHADER_STAGE_FRAGMENT_BIT, desc.NativeFragment, desc.Fragment, required: true, desc.SpecializationConstants)!);
            }

            int patchControlPoints = stages.Select(s => s.Reflection.OutputVertices).FirstOrDefault(v => v > 0);
            if (patchControlPoints <= 0) patchControlPoints = 3;
            return BuildGraphicsPipeline(desc, stages, patchControlPoints);
        }
        catch
        {
            DestroyStages(stages);
            throw;
        }
    }

    internal VkGraphicsPipelineResource CreatePretranslatedDxbcGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc,
        byte[] vertexSpirV,
        byte[] fragmentSpirV,
        int runtimeTextureCount)
    {
        ArgumentNullException.ThrowIfNull(desc);
        ArgumentNullException.ThrowIfNull(vertexSpirV);
        ArgumentNullException.ThrowIfNull(fragmentSpirV);

        var stages = new List<CompiledSpirVStage>(2);

        try
        {
            VulkanShaderTranslator.ValidateSpirV(vertexSpirV, ShaderPreviewProgramKind.Vertex, "main", shaderTargetProfile.MaxSpirVVersion);
            VulkanShaderTranslator.ValidateSpirV(fragmentSpirV, ShaderPreviewProgramKind.Pixel, "main", shaderTargetProfile.MaxSpirVVersion);

            SpirVReflection vsRefl = reflector.ReflectSpirV(vertexSpirV, ShaderPreviewProgramKind.Vertex, 0);
            var vsSpec = VulkanShaderTranslator.ResolveSpecialization(vsRefl.SpecializationConstants, desc.NativeVertex?.SpecializationConstants ?? desc.SpecializationConstants, ShaderPreviewProgramKind.Vertex);
            string vsEntry = VulkanSpirVReflector.ResolveEntryPoint(vsRefl, ShaderPreviewProgramKind.Vertex, "main");
            ulong vsMod = context.CreateShaderModule(vertexSpirV);
            stages.Add(new CompiledSpirVStage(
                ShaderPreviewProgramKind.Vertex,
                VK_SHADER_STAGE_VERTEX_BIT,
                vsMod,
                vsEntry,
                vsRefl,
                desc.Vertex,
                Translated: false,
                FromDxbc: true,
                Specialization: vsSpec));

            SpirVReflection psRefl = reflector.ReflectSpirV(fragmentSpirV, ShaderPreviewProgramKind.Pixel, runtimeTextureCount);
            var psSpec = VulkanShaderTranslator.ResolveSpecialization(psRefl.SpecializationConstants, desc.NativeFragment?.SpecializationConstants ?? desc.SpecializationConstants, ShaderPreviewProgramKind.Pixel);
            string psEntry = VulkanSpirVReflector.ResolveEntryPoint(psRefl, ShaderPreviewProgramKind.Pixel, "main");
            ulong psMod = context.CreateShaderModule(fragmentSpirV);
            stages.Add(new CompiledSpirVStage(
                ShaderPreviewProgramKind.Pixel,
                VK_SHADER_STAGE_FRAGMENT_BIT,
                psMod,
                psEntry,
                psRefl,
                desc.Fragment,
                Translated: false,
                FromDxbc: true,
                Specialization: psSpec));

            return BuildGraphicsPipeline(desc, stages, patchControlPoints: 3);
        }
        catch
        {
            DestroyStages(stages);
            throw;
        }
    }

    private void DestroyStages(List<CompiledSpirVStage> stages)
    {
        foreach (var stage in stages)
            if (stage.Module != 0) context.Api.DestroyShaderModule(context.Device, stage.Module, null);
    }

    private VkGraphicsPipelineResource BuildGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc, List<CompiledSpirVStage> stages, int patchControlPoints)
    {
        ulong[] setLayouts = [];
        ulong pipelineLayout = 0;
        try
        {
            var mergedSets = VulkanPipelineLayouts.MergeDescriptorBindings(stages);
            var layoutResult = layouts.CreateDescriptorAndPipelineLayouts(mergedSets);
            setLayouts = layoutResult.SetLayouts;
            pipelineLayout = layoutResult.PipelineLayout;

            var vertexStage = stages[0];
            var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
            var vertexInputs = BuildVertexAttributeDescriptions(vertexStage.Reflection.VertexInputs, resolvedAttrs, desc.VertexStride,
                desc.VertexLayout, desc.Vertex.VertexChannels);
            var vertexBindings = BuildVertexBindingDescriptions(vertexInputs, desc.VertexStride, desc.VertexLayout);
            var resource = new VkGraphicsPipelineResource(
                desc,
                stages,
                mergedSets,
                setLayouts,
                pipelineLayout,
                layoutResult.SetsByIndex,
                layoutResult.EntriesPerSet,
                layoutResult.RequiredCountsPerSet,
                layoutResult.SetUsesUpdateAfterBind,
                layoutResult.SetHasRuntimeArray,
                vertexBindings,
                vertexInputs,
                patchControlPoints);

            // Eagerly pre-compile the primary pipeline variant off-frame so steady-state draws perform zero pipeline compilation.
            PrecompilePrimaryGraphicsPipelineVariant(resource);

            return resource;
        }
        catch
        {
            if (pipelineLayout != 0) context.Api.DestroyPipelineLayout(context.Device, pipelineLayout, null);
            foreach (ulong layout in setLayouts)
            {
                if (layout != 0) context.Api.DestroyDescriptorSetLayout(context.Device, layout, null);
            }
            throw;
        }
    }

    internal VkComputePipelineResource CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (!caps.SupportsCompute)
        {
            throw new NotSupportedException("This Vulkan device does not expose a compute-capable queue.");
        }

        CompiledSpirVStage? computeStage = null;
        ulong[] setLayouts = [];
        ulong pipelineLayout = 0;
        ulong pipeline = 0;
        var stringAllocs = new List<nint>(1);

        try
        {
            computeStage = CompileSpirVStage(ShaderPreviewProgramKind.Compute, VK_SHADER_STAGE_COMPUTE_BIT,
                desc.NativeCompute, desc.Kernel?.Stage, required: true, desc.SpecializationConstants)!;

            var mergedSets = VulkanPipelineLayouts.MergeDescriptorBindings([computeStage]);
            var layoutResult = layouts.CreateDescriptorAndPipelineLayouts(mergedSets);
            setLayouts = layoutResult.SetLayouts;
            pipelineLayout = layoutResult.PipelineLayout;

            byte* entryPtr = AllocAsciiString(computeStage.EntryPoint, stringAllocs);
            void* specInfoPtr = AllocNativeSpecializationInfo(computeStage.Specialization, stringAllocs);
            var createInfo = new VkComputePipelineCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                Stage = new VkPipelineShaderStageCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                    Stage = VK_SHADER_STAGE_COMPUTE_BIT,
                    Module = computeStage.Module,
                    PName = entryPtr,
                    PSpecializationInfo = specInfoPtr
                },
                Layout = pipelineLayout,
                BasePipelineIndex = -1
            };

            CheckResult(context.Api.CreateComputePipelines(context.Device, context.PipelineCache, 1, &createInfo, null, &pipeline),
                "vkCreateComputePipelines");
            context.MarkPipelineCacheDirty();

            return new VkComputePipelineResource(
                desc,
                computeStage,
                mergedSets,
                setLayouts,
                pipelineLayout,
                layoutResult.SetsByIndex,
                layoutResult.EntriesPerSet,
                layoutResult.RequiredCountsPerSet,
                layoutResult.SetUsesUpdateAfterBind,
                layoutResult.SetHasRuntimeArray,
                pipeline);
        }
        catch
        {
            if (pipeline != 0) context.Api.DestroyPipeline(context.Device, pipeline, null);
            if (pipelineLayout != 0) context.Api.DestroyPipelineLayout(context.Device, pipelineLayout, null);
            foreach (ulong layout in setLayouts)
            {
                if (layout != 0) context.Api.DestroyDescriptorSetLayout(context.Device, layout, null);
            }
            if (computeStage != null && computeStage.Module != 0)
            {
                context.Api.DestroyShaderModule(context.Device, computeStage.Module, null);
            }
            throw;
        }
        finally
        {
            foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
        }
    }

    private CompiledSpirVStage? CompileSpirVStage(
        ShaderPreviewProgramKind programKind,
        uint vkStageBit,
        PreviewNativeShaderStage? nativeStage,
        ShaderPreviewStage? legacyStage,
        bool required,
        IReadOnlyList<PreviewSpecializationConstantOverride>? pipelineSpecializationOverrides = null)
    {
        byte[]? bytecode = nativeStage is null ? legacyStage?.Bytecode : nativeStage.Bytecode;
        string requestedEntry = nativeStage is null ? legacyStage?.EntryPoint ?? "main" : nativeStage.EntryPoint;

        if (bytecode == null || bytecode.Length == 0)
        {
            if (required)
            {
                throw new NotSupportedException(
                    $"Missing Vulkan shader payload for {programKind}.");
            }
            return null;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(requestedEntry);
        var resolved = translator.ResolveStage(bytecode, nativeStage?.IrFormat, programKind, requestedEntry, shaderTargetProfile);
        SpirVReflection reflection = reflector.ReflectSpirV(resolved.SpirV, programKind, nativeStage?.RuntimeTextureCount ?? 0);
        var effectiveOverrides = MergeStageSpecializationOverrides(
            reflection.SpecializationConstants,
            pipelineSpecializationOverrides,
            nativeStage?.SpecializationConstants);
        var packedSpec = VulkanShaderTranslator.ResolveSpecialization(reflection.SpecializationConstants, effectiveOverrides, programKind);
        string entryPoint = VulkanSpirVReflector.ResolveEntryPoint(reflection, programKind, requestedEntry);
        ulong module = context.CreateShaderModule(resolved.SpirV);
        return new CompiledSpirVStage(
            programKind,
            vkStageBit,
            module,
            entryPoint,
            reflection,
            legacyStage,
            resolved.WasTranslated,
            resolved.SourceFormat is PreviewShaderIrFormat.Dxbc or PreviewShaderIrFormat.Dxil,
            packedSpec);
    }

    private static IReadOnlyList<PreviewSpecializationConstantOverride>? MergeStageSpecializationOverrides(
        IReadOnlyList<PreviewSpecializationConstantMetadata> declared,
        IReadOnlyList<PreviewSpecializationConstantOverride>? pipelineLevel,
        IReadOnlyList<PreviewSpecializationConstantOverride>? stageLevel)
    {
        if (stageLevel is { Count: > 0 } && (pipelineLevel == null || pipelineLevel.Count == 0))
        {
            return stageLevel;
        }
        if (pipelineLevel is { Count: > 0 } && (stageLevel == null || stageLevel.Count == 0))
        {
            // When pipeline-level overrides target a multi-stage pipeline, keep overrides targeting this stage's declared SpecIds,
            // or pass them all through if no stage declares them so invalid IDs still fail closed.
            if (declared.Count == 0)
            {
                return pipelineLevel;
            }
            return pipelineLevel;
        }
        if (stageLevel == null || stageLevel.Count == 0)
        {
            return null;
        }

        var merged = new List<PreviewSpecializationConstantOverride>(pipelineLevel!.Count + stageLevel.Count);
        HashSet<uint> overriddenIds = [with(capacity: stageLevel.Count)];
        for (int i = 0; i < stageLevel.Count; i++)
        {
            merged.Add(stageLevel[i]);
            overriddenIds.Add(stageLevel[i].ConstantId);
        }
        for (int i = 0; i < pipelineLevel.Count; i++)
        {
            if (!overriddenIds.Contains(pipelineLevel[i].ConstantId))
            {
                merged.Add(pipelineLevel[i]);
            }
        }
        return merged;
    }

    private static void* AllocNativeSpecializationInfo(VulkanPackedSpecialization spec, List<nint> allocs)
    {
        if (!spec.HasEntries)
        {
            return null;
        }

        int entriesBytes = spec.MapEntries.Length * sizeof(VkSpecializationMapEntry);
        nint entriesMem = Marshal.AllocHGlobal(entriesBytes);
        allocs.Add(entriesMem);
        fixed (VkSpecializationMapEntry* srcEntries = spec.MapEntries)
        {
            Buffer.MemoryCopy(srcEntries, (void*)entriesMem, entriesBytes, entriesBytes);
        }

        nint dataMem = Marshal.AllocHGlobal(spec.Data.Length);
        allocs.Add(dataMem);
        Marshal.Copy(spec.Data, 0, dataMem, spec.Data.Length);

        nint infoMem = Marshal.AllocHGlobal(sizeof(VkSpecializationInfo));
        allocs.Add(infoMem);
        *(VkSpecializationInfo*)infoMem = new VkSpecializationInfo
        {
            MapEntryCount = (uint)spec.MapEntries.Length,
            PMapEntries = (VkSpecializationMapEntry*)entriesMem,
            DataSize = (nuint)spec.Data.Length,
            PData = (void*)dataMem
        };
        return (void*)infoMem;
    }

    internal static (string Key, ulong Hash) BuildCanonicalPipelineSpecializationKey(IReadOnlyList<CompiledSpirVStage> stages)
    {
        bool any = false;
        for (int i = 0; i < stages.Count; i++)
        {
            if (stages[i].Specialization.HasEntries)
            {
                any = true;
                break;
            }
        }
        if (!any)
        {
            return (string.Empty, 0UL);
        }

        var sb = new System.Text.StringBuilder(64);
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < stages.Count; i++)
        {
            var st = stages[i];
            if (!st.Specialization.HasEntries) continue;
            if (sb.Length > 0) sb.Append('|');
            sb.Append((int)st.ProgramKind).Append('[').Append(st.Specialization.CanonicalKey).Append(']');
            h = (h ^ (uint)st.ProgramKind) * 1099511628211UL;
            h = (h ^ st.Specialization.SignatureHash) * 1099511628211UL;
        }
        return (sb.ToString(), h);
    }

    private void PrecompilePrimaryGraphicsPipelineVariant(VkGraphicsPipelineResource pipeline)
    {
        var desc = pipeline.Desc;
        uint sampleBits = desc.Multisampled
            ? MapSampleCount(Math.Min(4, caps.MaxMsaaSamples))
            : VK_SAMPLE_COUNT_1_BIT;
        uint depthFormat = desc.DepthOnly || desc.State.ZWrite || desc.State.ZTest != ShaderPreviewDepth.Off
            ? (caps.SupportsD32Sfloat ? VK_FORMAT_D32_SFLOAT : (caps.SupportsD24UnormS8Uint ? VK_FORMAT_D24_UNORM_S8_UINT : VK_FORMAT_D32_SFLOAT_S8_UINT))
            : VK_FORMAT_UNDEFINED;

        Span<uint> colorFormats = stackalloc uint[8];
        Span<uint> srgbColorFormats = stackalloc uint[8];
        int colorCount = desc.DepthOnly ? 0 : Math.Min(8, desc.EffectiveColorTargetCount);
        bool hasDistinctSrgbVariant = false;
        bool srgbAttachmentsSupported = colorCount > 0;
        for (int i = 0; i < colorCount; i++)
        {
            PreviewTextureFormat fmt = desc.ColorTargetFormats != null && i < desc.ColorTargetFormats.Count
                ? desc.ColorTargetFormats[i]
                : PreviewTextureFormat.Rgba8Unorm;
            uint unormVkFmt = formats.ResolveTextureFormat(fmt, srgb: false).VkFormat;
            uint srgbVkFmt = formats.ResolveTextureFormat(fmt, srgb: true).VkFormat;
            colorFormats[i] = unormVkFmt;
            srgbColorFormats[i] = srgbVkFmt;
            if (srgbVkFmt != unormVkFmt)
            {
                hasDistinctSrgbVariant = true;
                context.QueryFormatFeatures(srgbVkFmt, out var srgbProps);
                if ((srgbProps.OptimalTilingFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) == 0)
                {
                    srgbAttachmentsSupported = false;
                }
            }
        }

        var rpKey = RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
        ulong renderPass = targets.GetOrCreateRenderPass(rpKey);
        PreviewPrimitiveTopology topology = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain)
            ? PreviewPrimitiveTopology.TrianglePatchList
            : PreviewPrimitiveTopology.TriangleList;
        bool hasDepth = depthFormat != VK_FORMAT_UNDEFINED;
        bool hasStencil = depthFormat is VK_FORMAT_D24_UNORM_S8_UINT or VK_FORMAT_D32_SFLOAT_S8_UINT;
        _ = GetOrCreateCompiledGraphicsPipeline(pipeline, rpKey, renderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: false);

        if (hasDistinctSrgbVariant && srgbAttachmentsSupported)
        {
            var srgbRpKey = RenderPassKey.Create(srgbColorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
            ulong srgbRenderPass = targets.GetOrCreateRenderPass(srgbRpKey);
            _ = GetOrCreateCompiledGraphicsPipeline(pipeline, srgbRpKey, srgbRenderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: false);
        }
    }

    internal ulong GetOrCreateCompiledGraphicsPipeline(
        VkGraphicsPipelineResource pipeline,
        RenderPassKey rpKey,
        ulong renderPass,
        PreviewPrimitiveTopology topology,
        bool hasDepth,
        bool hasStencil,
        bool countAsDrawTimeCompile)
    {
        var (specKey, specHash) = pipeline.Specialization;
        var variantKey = new GraphicsPipelineVariantKey(rpKey, topology, specHash, specKey);
        if (pipeline.CompiledVariants.TryGetValue(variantKey, out ulong existing))
        {
            return existing;
        }
        if (countAsDrawTimeCompile)
        {
            PipelinesCreatedDuringDraw++;
        }

        var stringAllocs = new List<nint>(pipeline.Stages.Count * 4);
        try
        {
            var stageInfos = new VkPipelineShaderStageCreateInfo[pipeline.Stages.Count];
            for (int i = 0; i < pipeline.Stages.Count; i++)
            {
                var st = pipeline.Stages[i];
                stageInfos[i] = new VkPipelineShaderStageCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                    Stage = st.VkStageBit,
                    Module = st.Module,
                    PName = AllocAsciiString(st.EntryPoint, stringAllocs),
                    PSpecializationInfo = AllocNativeSpecializationInfo(st.Specialization, stringAllocs)
                };
            }

            bool hasVertexInputs = pipeline.VertexAttributes.Length > 0 && pipeline.VertexBindings.Length > 0;

            var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                Topology = MapTopology(topology),
                PrimitiveRestartEnable = VK_FALSE
            };

            bool hasTess = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain);
            var tessState = new VkPipelineTessellationStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_TESSELLATION_STATE_CREATE_INFO,
                PatchControlPoints = (uint)pipeline.PatchControlPoints
            };

            var viewportState = new VkPipelineViewportStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                ViewportCount = 1,
                ScissorCount = 1
            };

            var state = pipeline.Desc.State;
            var rasterState = new VkPipelineRasterizationStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                DepthClampEnable = (!state.ZClip && caps.SupportsDepthClamp) ? VK_TRUE : VK_FALSE,
                RasterizerDiscardEnable = VK_FALSE,
                PolygonMode = VK_POLYGON_MODE_FILL,
                CullMode = state.Cull switch
                {
                    ShaderPreviewCull.Off => VK_CULL_MODE_NONE,
                    ShaderPreviewCull.Front => VK_CULL_MODE_FRONT_BIT,
                    _ => VK_CULL_MODE_BACK_BIT
                },
                FrontFace = pipeline.Desc.FrontCounterClockwise
                    ? VK_FRONT_FACE_COUNTER_CLOCKWISE
                    : VK_FRONT_FACE_CLOCKWISE,
                DepthBiasEnable = (state.OffsetFactor != 0f || state.OffsetUnits != 0) ? VK_TRUE : VK_FALSE,
                DepthBiasConstantFactor = state.OffsetUnits,
                DepthBiasSlopeFactor = state.OffsetFactor,
                LineWidth = 1f
            };

            var multisampleState = new VkPipelineMultisampleStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                RasterizationSamples = rpKey.SampleBits,
                AlphaToCoverageEnable = state.AlphaToMask ? VK_TRUE : VK_FALSE
            };

            bool depthEnabled = hasDepth && (state.ZWrite || state.ZTest != ShaderPreviewDepth.Off);
            bool stencilEnabled = hasDepth && hasStencil && state.Stencil != null;
            var depthStencil = new VkPipelineDepthStencilStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
                DepthTestEnable = depthEnabled ? VK_TRUE : VK_FALSE,
                DepthWriteEnable = (hasDepth && state.ZWrite) ? VK_TRUE : VK_FALSE,
                DepthCompareOp = MapCompareOp(state.ZTest),
                StencilTestEnable = stencilEnabled ? VK_TRUE : VK_FALSE,
                Front = stencilEnabled ? MapStencilFace(state.Stencil!.Front, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference) : default,
                Back = stencilEnabled ? MapStencilFace(state.Stencil!.Back, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference) : default,
                MinDepthBounds = 0f,
                MaxDepthBounds = 1f
            };

            int colorCount = rpKey.ColorCount;
            VkPipelineColorBlendAttachmentState* blendAttachments = stackalloc VkPipelineColorBlendAttachmentState[Math.Max(1, colorCount)];
            var perRtBlends = pipeline.Desc.ColorTargetBlends;
            for (int i = 0; i < colorCount; i++)
            {
                if (!caps.SupportsIndependentBlend && i > 0)
                {
                    blendAttachments[i] = blendAttachments[0];
                }
                else if (perRtBlends != null && i < perRtBlends.Count)
                {
                    var rt = perRtBlends[i];
                    blendAttachments[i] = BuildBlendAttachment(rt.Blend, rt.Source, rt.Destination, rt.SourceAlpha, rt.DestinationAlpha,
                        rt.Operation, rt.AlphaOperation, rt.ColorMask);
                }
                else
                {
                    blendAttachments[i] = BuildBlendAttachment(state.Blend, state.Source, state.Destination, state.SourceAlpha,
                        state.DestinationAlpha, state.Operation, state.AlphaOperation, state.ColorMask);
                }
            }

            var blendState = new VkPipelineColorBlendStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
                LogicOpEnable = VK_FALSE,
                AttachmentCount = (uint)colorCount,
                PAttachments = colorCount > 0 ? blendAttachments : null
            };

            uint* dynamicStates = stackalloc uint[]
            {
                VK_DYNAMIC_STATE_VIEWPORT,
                VK_DYNAMIC_STATE_SCISSOR,
                VK_DYNAMIC_STATE_DEPTH_BIAS,
                VK_DYNAMIC_STATE_STENCIL_REFERENCE
            };
            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                DynamicStateCount = 4,
                PDynamicStates = dynamicStates
            };

            fixed (VkPipelineShaderStageCreateInfo* pStages = stageInfos)
            fixed (VkVertexInputBindingDescription* pBindings = pipeline.VertexBindings)
            fixed (VkVertexInputAttributeDescription* pAttrs = pipeline.VertexAttributes)
            {
                var vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
                    VertexBindingDescriptionCount = hasVertexInputs ? (uint)pipeline.VertexBindings.Length : 0u,
                    PVertexBindingDescriptions = hasVertexInputs ? pBindings : null,
                    VertexAttributeDescriptionCount = hasVertexInputs ? (uint)pipeline.VertexAttributes.Length : 0u,
                    PVertexAttributeDescriptions = hasVertexInputs ? pAttrs : null
                };

                var gpInfo = new VkGraphicsPipelineCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                    StageCount = (uint)stageInfos.Length,
                    PStages = pStages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &inputAssembly,
                    PTessellationState = hasTess ? &tessState : null,
                    PViewportState = &viewportState,
                    PRasterizationState = &rasterState,
                    PMultisampleState = &multisampleState,
                    PDepthStencilState = &depthStencil,
                    PColorBlendState = &blendState,
                    PDynamicState = &dynamicState,
                    Layout = pipeline.PipelineLayout,
                    RenderPass = renderPass,
                    Subpass = 0,
                    BasePipelineIndex = -1
                };

                ulong vkPipe = 0;
                CheckResult(context.Api.CreateGraphicsPipelines(context.Device, context.PipelineCache, 1, &gpInfo, null, &vkPipe),
                    "vkCreateGraphicsPipelines");
                context.MarkPipelineCacheDirty();
                pipeline.CompiledVariants[variantKey] = vkPipe;
                return vkPipe;
            }
        }
        finally
        {
            foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
        }
    }
}
