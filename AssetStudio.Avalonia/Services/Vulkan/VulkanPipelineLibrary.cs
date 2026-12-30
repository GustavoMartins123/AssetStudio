using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Caching;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanPipelineState;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>Builds native stages, deduplicates device-owned modules and pipelines, and precompiles scene variants.</summary>
internal sealed unsafe class VulkanPipelineLibrary(
    VulkanContext context,
    VulkanContextCapabilities caps,
    VulkanShaderTargetProfile shaderTargetProfile,
    VulkanShaderTranslator translator,
    VulkanSpirVReflector reflector,
    VulkanPipelineLayouts layouts,
    VulkanTextureFormats formats,
    VulkanRenderTargetCache targets,
    IShaderArtifactShareHub? artifactHub = null)
{
    private readonly IShaderArtifactShareHub _artifactHub = artifactHub ?? translator.ArtifactShareHub;
    private readonly object _sharedCacheLock = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedShaderModules = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedGraphicsPipelines = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedComputePipelines = new();
    private long _shaderModulesCreated;
    private long _shaderModuleCacheHits;
    private long _totalGraphicsPipelinesCreated;
    private long _totalComputePipelinesCreated;
    private long _graphicsPipelineCacheHits;
    private long _trackedModuleBytes;
    private long _trackedPipelineBytes;

    internal long PipelinesCreatedDuringDraw { get; set; }
    internal long ShaderModulesCreated => Interlocked.Read(ref _shaderModulesCreated);
    internal long ShaderModuleCacheHits => Interlocked.Read(ref _shaderModuleCacheHits);
    internal long TotalGraphicsPipelinesCreated => Interlocked.Read(ref _totalGraphicsPipelinesCreated);
    internal long TotalComputePipelinesCreated => Interlocked.Read(ref _totalComputePipelinesCreated);
    internal long GraphicsPipelineCacheHits => Interlocked.Read(ref _graphicsPipelineCacheHits);

    internal void DisposeSharedPipelines()
    {
        long releasedPipelineBytes;
        lock (_sharedCacheLock)
        {
            foreach (ulong pipe in _sharedGraphicsPipelines.Values)
            {
                if (pipe != 0)
                {
                    context.Api.DestroyPipeline(context.Device, pipe, null);
                }
            }
            _sharedGraphicsPipelines.Clear();

            foreach (ulong pipe in _sharedComputePipelines.Values)
            {
                if (pipe != 0)
                {
                    context.Api.DestroyPipeline(context.Device, pipe, null);
                }
            }
            _sharedComputePipelines.Clear();
            releasedPipelineBytes = _trackedPipelineBytes;
            _trackedPipelineBytes = 0L;
        }

        if (releasedPipelineBytes > 0L)
        {
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: -releasedPipelineBytes);
        }
    }

    internal void DisposeSharedShaderModules()
    {
        long releasedModuleBytes;
        lock (_sharedCacheLock)
        {
            foreach (ulong module in _sharedShaderModules.Values)
            {
                if (module != 0)
                {
                    context.Api.DestroyShaderModule(context.Device, module, null);
                }
            }
            _sharedShaderModules.Clear();
            releasedModuleBytes = _trackedModuleBytes;
            _trackedModuleBytes = 0L;
        }

        if (releasedModuleBytes > 0L)
        {
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: -releasedModuleBytes);
        }
    }

    private ulong GetOrCreateSharedShaderModule(ReadOnlySpan<byte> spirvBytes, ShaderContentDigest digest)
    {
        lock (_sharedCacheLock)
        {
            if (_sharedShaderModules.TryGetValue(digest, out ulong existing))
            {
                Interlocked.Increment(ref _shaderModuleCacheHits);
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
                return existing;
            }

            long start = Stopwatch.GetTimestamp();
            ulong created = context.CreateShaderModule(spirvBytes);
            double rebuildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _sharedShaderModules[digest] = created;
            _trackedModuleBytes += spirvBytes.Length;
            Interlocked.Increment(ref _shaderModulesCreated);
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
            CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: rebuildMs);
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: spirvBytes.Length);
            return created;
        }
    }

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

        bool hasGeometry = desc.NativeGeometry != null || desc.Geometry != null;
        bool hasDomain = desc.NativeDomain != null || desc.Domain != null;
        ShaderPreviewProgramKind finalPreRasterStage = hasGeometry
            ? ShaderPreviewProgramKind.Geometry
            : hasDomain
                ? ShaderPreviewProgramKind.Domain
                : ShaderPreviewProgramKind.Vertex;

        VulkanShaderTargetProfile StageProfileFor(ShaderPreviewProgramKind kind) =>
            !shaderTargetProfile.SupportsNegativeViewportHeight && kind == finalPreRasterStage
                ? shaderTargetProfile with { FlipPositionY = true }
                : shaderTargetProfile with { FlipPositionY = false };

        var stages = new List<CompiledSpirVStage>(5);

        try
        {
            stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Vertex, VK_SHADER_STAGE_VERTEX_BIT, desc.NativeVertex, desc.Vertex, required: true, desc.SpecializationConstants, StageProfileFor(ShaderPreviewProgramKind.Vertex))!);

            if (desc.NativeHull != null || desc.Hull != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Hull, VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT, desc.NativeHull, desc.Hull, required: true, desc.SpecializationConstants, StageProfileFor(ShaderPreviewProgramKind.Hull))!);
            }
            if (desc.NativeDomain != null || desc.Domain != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Domain, VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT, desc.NativeDomain, desc.Domain, required: true, desc.SpecializationConstants, StageProfileFor(ShaderPreviewProgramKind.Domain))!);
            }
            if (desc.NativeGeometry != null || desc.Geometry != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Geometry, VK_SHADER_STAGE_GEOMETRY_BIT, desc.NativeGeometry, desc.Geometry, required: true, desc.SpecializationConstants, StageProfileFor(ShaderPreviewProgramKind.Geometry))!);
            }
            if (desc.NativeFragment != null || desc.Fragment != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Pixel, VK_SHADER_STAGE_FRAGMENT_BIT, desc.NativeFragment, desc.Fragment, required: true, desc.SpecializationConstants, StageProfileFor(ShaderPreviewProgramKind.Pixel))!);
            }

            for (int index = 1; index < stages.Count; index++)
            {
                if (stages[index - 1].SelectedInterface is { } producer && stages[index].SelectedInterface is { } consumer)
                    PreviewSpirv.Link(producer, consumer);
            }
            if (!desc.DepthOnly && stages[^1].ProgramKind == ShaderPreviewProgramKind.Pixel && stages[^1].SelectedInterface is { } pixel)
            {
                var outputs = PreviewSpirv.Attachments(pixel);
                outputs.Validate(Math.Min(caps.MaxColorAttachments, desc.EffectiveColorTargetCount));
                if (!caps.SupportsIndependentBlend && outputs.Count > 0 && outputs.Count != desc.EffectiveColorTargetCount)
                    throw new NotSupportedException("Sparse SPIR-V color outputs require independent write masks on Vulkan.");
                desc = desc with { ColorTargetBlends = PreviewSpirv.MaskUnusedColors(desc, outputs) };
            }
            int patchControlPoints = stages.Select(s => s.Reflection.OutputVertices).FirstOrDefault(v => v > 0);
            if (patchControlPoints <= 0) patchControlPoints = 3;
            var result = BuildGraphicsPipeline(desc, stages, patchControlPoints);
            Report(DevicePipelineRoute.Graphics(GraphicsRouting.Current, ShaderPreviewBackendKind.Vulkan, desc));
            return result;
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
            ShaderContentDigest vsDigest = ShaderContentDigest.Compute(vertexSpirV);
            var vsValidation = VulkanShaderArtifactCache.GetOrValidateSpirV(_artifactHub, vertexSpirV, vsDigest);
            VulkanShaderTranslator.ValidateSpirVMetadata(in vsValidation, ShaderPreviewProgramKind.Vertex, "main", shaderTargetProfile.MaxSpirVVersion);

            ShaderContentDigest psDigest = ShaderContentDigest.Compute(fragmentSpirV);
            var psValidation = VulkanShaderArtifactCache.GetOrValidateSpirV(_artifactHub, fragmentSpirV, psDigest);
            VulkanShaderTranslator.ValidateSpirVMetadata(in psValidation, ShaderPreviewProgramKind.Pixel, "main", shaderTargetProfile.MaxSpirVVersion);

            SpirVReflection vsRefl = reflector.ReflectSpirV(vertexSpirV, ShaderPreviewProgramKind.Vertex, 0, vsDigest);
            var vsSpec = VulkanShaderTranslator.ResolveSpecialization(vsRefl.SpecializationConstants, desc.NativeVertex?.SpecializationConstants ?? desc.SpecializationConstants, ShaderPreviewProgramKind.Vertex);
            string vsEntry = VulkanSpirVReflector.ResolveEntryPoint(vsRefl, ShaderPreviewProgramKind.Vertex, "main");
            ulong vsMod = GetOrCreateSharedShaderModule(vertexSpirV, vsDigest);
            stages.Add(new CompiledSpirVStage(
                ShaderPreviewProgramKind.Vertex,
                VK_SHADER_STAGE_VERTEX_BIT,
                Module: 0,
                vsEntry,
                vsRefl,
                desc.Vertex,
                Translated: false,
                FromDxbc: true,
                Specialization: vsSpec,
                SpirVDigest: vsDigest,
                SharedModule: vsMod));

            SpirVReflection psRefl = reflector.ReflectSpirV(fragmentSpirV, ShaderPreviewProgramKind.Pixel, runtimeTextureCount, psDigest);
            var psSpec = VulkanShaderTranslator.ResolveSpecialization(psRefl.SpecializationConstants, desc.NativeFragment?.SpecializationConstants ?? desc.SpecializationConstants, ShaderPreviewProgramKind.Pixel);
            string psEntry = VulkanSpirVReflector.ResolveEntryPoint(psRefl, ShaderPreviewProgramKind.Pixel, "main");
            ulong psMod = GetOrCreateSharedShaderModule(fragmentSpirV, psDigest);
            stages.Add(new CompiledSpirVStage(
                ShaderPreviewProgramKind.Pixel,
                VK_SHADER_STAGE_FRAGMENT_BIT,
                Module: 0,
                psEntry,
                psRefl,
                desc.Fragment,
                Translated: false,
                FromDxbc: true,
                Specialization: psSpec,
                SpirVDigest: psDigest,
                SharedModule: psMod));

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
        long startTicks = Stopwatch.GetTimestamp();
        var mergedSets = VulkanPipelineLayouts.MergeDescriptorBindings(stages);
        var layoutResult = layouts.CreateDescriptorAndPipelineLayouts(mergedSets);

        var vertexStage = stages[0];
        var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
        var vertexInputs = BuildVertexAttributeDescriptions(vertexStage.Reflection.VertexInputs, resolvedAttrs, desc.VertexStride,
            desc.VertexLayout, desc.Vertex.VertexChannels);
        var vertexBindings = BuildVertexBindingDescriptions(vertexInputs, desc.VertexStride, desc.VertexLayout);
        var resource = new VkGraphicsPipelineResource(
            desc,
            stages,
            mergedSets,
            layoutResult.SetLayouts,
            layoutResult.PipelineLayout,
            layoutResult.SetsByIndex,
            layoutResult.EntriesPerSet,
            layoutResult.RequiredCountsPerSet,
            layoutResult.SetUsesUpdateAfterBind,
            layoutResult.SetHasRuntimeArray,
            vertexBindings,
            vertexInputs,
            patchControlPoints);

        // Eagerly pre-compile primary pipeline variants off-frame so steady-state draws perform zero pipeline compilation.
        long createdBefore = TotalGraphicsPipelinesCreated;
        PrecompilePrimaryGraphicsPipelineVariant(resource);
        bool hitAll = TotalGraphicsPipelinesCreated == createdBefore;
        _artifactHub.Telemetry.RecordStage(ShaderPipelineStage.PipelineCreation, Stopwatch.GetTimestamp() - startTicks, cacheHit: hitAll);

        return resource;
    }

    internal VkComputePipelineResource CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (!caps.SupportsCompute)
        {
            throw new NotSupportedException("This Vulkan device does not expose a compute-capable queue.");
        }

        long startTicks = Stopwatch.GetTimestamp();
        CompiledSpirVStage computeStage = CompileSpirVStage(ShaderPreviewProgramKind.Compute, VK_SHADER_STAGE_COMPUTE_BIT,
            desc.NativeCompute, desc.Kernel?.Stage, required: true, desc.SpecializationConstants)!;

        var mergedSets = VulkanPipelineLayouts.MergeDescriptorBindings([computeStage]);
        var layoutResult = layouts.CreateDescriptorAndPipelineLayouts(mergedSets);

        ShaderContentDigest computeKey = ComputeSharedComputePipelineKey(computeStage, layoutResult.PipelineLayout);
        ulong pipeline;
        bool cacheHit = false;
        lock (_sharedCacheLock)
        {
            if (_sharedComputePipelines.TryGetValue(computeKey, out ulong existing))
            {
                pipeline = existing;
                cacheHit = true;
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
            }
            else
            {
                var stringAllocs = new List<nint>(4);
                try
                {
                    byte* entryPtr = AllocAsciiString(computeStage.EntryPoint, stringAllocs);
                    void* specInfoPtr = AllocNativeSpecializationInfo(computeStage.Specialization, stringAllocs);
                    var createInfo = new VkComputePipelineCreateInfo
                    {
                        SType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                        Stage = new VkPipelineShaderStageCreateInfo
                        {
                            SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                            Stage = VK_SHADER_STAGE_COMPUTE_BIT,
                            Module = computeStage.EffectiveModule,
                            PName = entryPtr,
                            PSpecializationInfo = specInfoPtr
                        },
                        Layout = layoutResult.PipelineLayout,
                        BasePipelineIndex = -1
                    };

                    ulong created = 0;
                    long compileStart = Stopwatch.GetTimestamp();
                    CheckResult(context.Api.CreateComputePipelines(context.Device, context.PipelineCache, 1, &createInfo, null, &created),
                        "vkCreateComputePipelines");
                    double compileMs = Stopwatch.GetElapsedTime(compileStart).TotalMilliseconds;
                    context.MarkPipelineCacheDirty();
                    _sharedComputePipelines[computeKey] = created;
                    const long EstimatedComputePipelineBytes = 4096L;
                    _trackedPipelineBytes += EstimatedComputePipelineBytes;
                    Interlocked.Increment(ref _totalComputePipelinesCreated);
                    CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
                    CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: compileMs);
                    CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: EstimatedComputePipelineBytes);
                    pipeline = created;
                }
                finally
                {
                    foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
                }
            }
        }

        _artifactHub.Telemetry.RecordStage(ShaderPipelineStage.PipelineCreation, Stopwatch.GetTimestamp() - startTicks, cacheHit: cacheHit);

        Report(DevicePipelineRoute.Compute(GraphicsRouting.Current, ShaderPreviewBackendKind.Vulkan, desc));
        return new VkComputePipelineResource(
            desc,
            computeStage,
            mergedSets,
            layoutResult.SetLayouts,
            layoutResult.PipelineLayout,
            layoutResult.SetsByIndex,
            layoutResult.EntriesPerSet,
            layoutResult.RequiredCountsPerSet,
            layoutResult.SetUsesUpdateAfterBind,
            layoutResult.SetHasRuntimeArray,
            pipeline);
    }

    private static void Report(DevicePipelineRoute request)
    {
        request.Route.Report(request.Backend, request.Program, request.Stage, request.Origin, "SPIR-V", false,
            request.Route.Policy == ShaderTranslationPolicy.Prefer
                ? "Vulkan executes SPIR-V without an intermediate source language." : null);
    }

    private CompiledSpirVStage? CompileSpirVStage(
        ShaderPreviewProgramKind programKind,
        uint vkStageBit,
        PreviewNativeShaderStage? nativeStage,
        ShaderPreviewStage? legacyStage,
        bool required,
        IReadOnlyList<PreviewSpecializationConstantOverride>? pipelineSpecializationOverrides = null,
        VulkanShaderTargetProfile? profileOverride = null)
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

        if (GraphicsRouting.Current.Policy == ShaderTranslationPolicy.Require)
            throw new NotSupportedException("Vulkan executes SPIR-V directly. Select a text target to require source translation.");
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedEntry);
        var resolved = translator.ResolveStage(bytecode, nativeStage?.IrFormat, programKind, requestedEntry, profileOverride ?? shaderTargetProfile);
        ShaderContentDigest spirvDigest = ShaderContentDigest.Compute(resolved.SpirV);
        var effectiveOverrides = MergeStageSpecializationOverrides(
            pipelineSpecializationOverrides,
            nativeStage?.SpecializationConstants);
        var selected = resolved.SourceFormat == PreviewShaderIrFormat.SpirV
            ? PreviewSpirv.Resolve(resolved.SpirV, requestedEntry, programKind, spirvDigest, _artifactHub, effectiveOverrides)
            : null;
        SpirVReflection reflection = reflector.ReflectSpirV(resolved.SpirV, programKind, nativeStage?.RuntimeTextureCount ?? 0, spirvDigest, selected);
        var packedSpec = VulkanShaderTranslator.ResolveSpecialization(reflection.SpecializationConstants, effectiveOverrides, programKind);
        string entryPoint = VulkanSpirVReflector.ResolveEntryPoint(reflection, programKind, requestedEntry);
        ulong sharedModule = GetOrCreateSharedShaderModule(resolved.SpirV, spirvDigest);
        return new CompiledSpirVStage(
            programKind,
            vkStageBit,
            Module: 0,
            entryPoint,
            reflection,
            legacyStage,
            resolved.WasTranslated,
            resolved.SourceFormat is PreviewShaderIrFormat.Dxbc or PreviewShaderIrFormat.Dxil,
            packedSpec,
            SpirVDigest: spirvDigest,
            SharedModule: sharedModule) { SelectedInterface = selected?.Interface };
    }

    private static IReadOnlyList<PreviewSpecializationConstantOverride>? MergeStageSpecializationOverrides(
        IReadOnlyList<PreviewSpecializationConstantOverride>? pipelineLevel,
        IReadOnlyList<PreviewSpecializationConstantOverride>? stageLevel)
    {
        if (stageLevel is { Count: > 0 } && (pipelineLevel == null || pipelineLevel.Count == 0))
        {
            return stageLevel;
        }
        if (pipelineLevel is { Count: > 0 } && (stageLevel == null || stageLevel.Count == 0))
        {
            // Pass pipeline-level overrides straight through so invalid constant IDs still fail closed.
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
        uint depthStencilFormat = caps.SupportsD24UnormS8Uint
            ? VK_FORMAT_D24_UNORM_S8_UINT
            : VK_FORMAT_D32_SFLOAT_S8_UINT;
        uint d32Format = caps.SupportsD32Sfloat ? VK_FORMAT_D32_SFLOAT : depthStencilFormat;

        uint depthFormat = desc.State.Stencil != null
            ? depthStencilFormat
            : (desc.DepthOnly || desc.State.ZWrite || desc.State.ZTest != ShaderPreviewDepth.Off
                ? d32Format
                : VK_FORMAT_UNDEFINED);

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

        PreviewPrimitiveTopology topology = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain)
            ? PreviewPrimitiveTopology.TrianglePatchList
            : PreviewPrimitiveTopology.TriangleList;

        bool hasDepth = depthFormat != VK_FORMAT_UNDEFINED;
        bool hasStencil = depthFormat is VK_FORMAT_D24_UNORM_S8_UINT or VK_FORMAT_D32_SFLOAT_S8_UINT;
        var rpKey = RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
        ulong renderPass = targets.GetOrCreateRenderPass(rpKey);
        _ = GetOrCreateCompiledGraphicsPipeline(pipeline, rpKey, renderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: false);

        if (srgbAttachmentsSupported && hasDistinctSrgbVariant && !desc.DepthOnly)
        {
            var srgbRpKey = RenderPassKey.Create(srgbColorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
            ulong srgbRenderPass = targets.GetOrCreateRenderPass(srgbRpKey);
            _ = GetOrCreateCompiledGraphicsPipeline(pipeline, srgbRpKey, srgbRenderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: false);
        }
    }

    private static bool IsFinalPreRasterFlipped(VkGraphicsPipelineResource pipeline, VulkanContextCapabilities caps)
    {
        if (caps.SupportsNegativeViewportHeight)
        {
            return false;
        }
        CompiledSpirVStage? lastPreRaster = null;
        for (int i = 0; i < pipeline.Stages.Count; i++)
        {
            var stage = pipeline.Stages[i];
            if (stage.ProgramKind == ShaderPreviewProgramKind.Geometry)
            {
                lastPreRaster = stage;
                break;
            }
            if (stage.ProgramKind == ShaderPreviewProgramKind.Domain)
            {
                lastPreRaster = stage;
            }
            else if (stage.ProgramKind == ShaderPreviewProgramKind.Vertex && lastPreRaster == null)
            {
                lastPreRaster = stage;
            }
        }
        return lastPreRaster != null && lastPreRaster.FromDxbc;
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
        lock (_sharedCacheLock)
        {
            if (pipeline.SharedCompiledVariants.TryGetValue(variantKey, out ulong existing))
            {
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
                return existing;
            }
        }

        bool hasVertexInputs = pipeline.VertexAttributes.Length > 0 && pipeline.VertexBindings.Length > 0;
        uint vkTopology = MapTopology(topology);
        bool hasTess = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain);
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
            FrontFace = (pipeline.Desc.FrontCounterClockwise != IsFinalPreRasterFlipped(pipeline, caps))
                ? VK_FRONT_FACE_COUNTER_CLOCKWISE
                : VK_FRONT_FACE_CLOCKWISE,
            DepthBiasEnable = (state.OffsetFactor != 0f || state.OffsetUnits != 0) ? VK_TRUE : VK_FALSE,
            DepthBiasConstantFactor = state.OffsetUnits,
            DepthBiasSlopeFactor = state.OffsetFactor,
            LineWidth = 1f
        };

        bool alphaToCoverage = state.AlphaToMask
            && rpKey.SampleBits > VK_SAMPLE_COUNT_1_BIT
            && rpKey.ColorCount > 0;
        var multisampleState = new VkPipelineMultisampleStateCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
            RasterizationSamples = rpKey.SampleBits,
            AlphaToCoverageEnable = alphaToCoverage ? VK_TRUE : VK_FALSE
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
        var perRtBlends = pipeline.Desc.ColorTargetBlends ?? pipeline.Desc.State.ColorTargetBlends;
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

        ShaderContentDigest sharedKey = ComputeSharedGraphicsPipelineKey(
            pipeline,
            rpKey,
            vkTopology,
            hasVertexInputs,
            hasTess,
            in rasterState,
            in multisampleState,
            in depthStencil,
            new ReadOnlySpan<VkPipelineColorBlendAttachmentState>(blendAttachments, colorCount));

        lock (_sharedCacheLock)
        {
            if (_sharedGraphicsPipelines.TryGetValue(sharedKey, out ulong sharedExisting))
            {
                if (!pipeline.SharedCompiledVariants.ContainsKey(variantKey))
                {
                    pipeline.SharedCompiledVariants[variantKey] = sharedExisting;
                    Interlocked.Increment(ref _graphicsPipelineCacheHits);
                }
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
                return sharedExisting;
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
                        Module = st.EffectiveModule,
                        PName = AllocAsciiString(st.EntryPoint, stringAllocs),
                        PSpecializationInfo = AllocNativeSpecializationInfo(st.Specialization, stringAllocs)
                    };
                }

                var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                    Topology = vkTopology,
                    PrimitiveRestartEnable = VK_FALSE
                };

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
                    long compileStart = Stopwatch.GetTimestamp();
                    CheckResult(context.Api.CreateGraphicsPipelines(context.Device, context.PipelineCache, 1, &gpInfo, null, &vkPipe),
                        "vkCreateGraphicsPipelines");
                    double compileMs = Stopwatch.GetElapsedTime(compileStart).TotalMilliseconds;
                    context.MarkPipelineCacheDirty();
                    Interlocked.Increment(ref _totalGraphicsPipelinesCreated);
                    long estimatedGraphicsPipelineBytes = Math.Max(4096L, pipeline.Stages.Count * 4096L);
                    _trackedPipelineBytes += estimatedGraphicsPipelineBytes;
                    CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
                    CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: compileMs);
                    CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: estimatedGraphicsPipelineBytes);
                    if (countAsDrawTimeCompile)
                    {
                        PipelinesCreatedDuringDraw++;
                        _artifactHub.Telemetry.RecordSyncDrawTimeCompile();
                        _artifactHub.Telemetry.RecordUiThreadCheck();
                    }
                    _sharedGraphicsPipelines[sharedKey] = vkPipe;
                    pipeline.SharedCompiledVariants[variantKey] = vkPipe;
                    return vkPipe;
                }
            }
            finally
            {
                foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
            }
        }
    }

    private static ShaderContentDigest ComputeSharedComputePipelineKey(CompiledSpirVStage stage, ulong pipelineLayout)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendDigest(stage.SpirVDigest);
        builder.AppendUInt64(pipelineLayout);
        builder.AppendUtf8(stage.EntryPoint);
        builder.AppendUInt64(stage.Specialization.SignatureHash);
        builder.AppendUtf8(stage.Specialization.CanonicalKey);
        return builder.Finish();
    }

    private static ShaderContentDigest ComputeSharedGraphicsPipelineKey(
        VkGraphicsPipelineResource pipeline,
        RenderPassKey rpKey,
        uint vkTopology,
        bool hasVertexInputs,
        bool hasTess,
        in VkPipelineRasterizationStateCreateInfo rasterState,
        in VkPipelineMultisampleStateCreateInfo multisampleState,
        in VkPipelineDepthStencilStateCreateInfo depthStencil,
        ReadOnlySpan<VkPipelineColorBlendAttachmentState> blendAttachments)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendUInt64(pipeline.PipelineLayout);
        builder.AppendInt32(pipeline.Stages.Count);
        for (int i = 0; i < pipeline.Stages.Count; i++)
        {
            var st = pipeline.Stages[i];
            builder.AppendInt32((int)st.ProgramKind);
            builder.AppendUInt32(st.VkStageBit);
            builder.AppendDigest(st.SpirVDigest);
            builder.AppendUtf8(st.EntryPoint);
            builder.AppendUInt64(st.Specialization.SignatureHash);
            builder.AppendUtf8(st.Specialization.CanonicalKey);
        }

        builder.AppendBool(hasVertexInputs);
        if (hasVertexInputs)
        {
            builder.AppendInt32(pipeline.VertexBindings.Length);
            for (int i = 0; i < pipeline.VertexBindings.Length; i++)
            {
                var b = pipeline.VertexBindings[i];
                builder.AppendUInt32(b.Binding);
                builder.AppendUInt32(b.Stride);
                builder.AppendUInt32(b.InputRate);
            }
            builder.AppendInt32(pipeline.VertexAttributes.Length);
            for (int i = 0; i < pipeline.VertexAttributes.Length; i++)
            {
                var a = pipeline.VertexAttributes[i];
                builder.AppendUInt32(a.Location);
                builder.AppendUInt32(a.Binding);
                builder.AppendUInt32(a.Format);
                builder.AppendUInt32(a.Offset);
            }
        }

        builder.AppendUInt32(vkTopology);
        builder.AppendBool(hasTess);
        if (hasTess)
        {
            builder.AppendInt32(pipeline.PatchControlPoints);
        }

        builder.AppendUInt32(rasterState.DepthClampEnable);
        builder.AppendUInt32(rasterState.CullMode);
        builder.AppendUInt32(rasterState.FrontFace);
        builder.AppendUInt32(rasterState.DepthBiasEnable);

        builder.AppendUInt32(multisampleState.RasterizationSamples);
        builder.AppendUInt32(multisampleState.AlphaToCoverageEnable);

        builder.AppendUInt32(depthStencil.DepthTestEnable);
        builder.AppendUInt32(depthStencil.DepthWriteEnable);
        builder.AppendUInt32(depthStencil.DepthCompareOp);
        builder.AppendUInt32(depthStencil.StencilTestEnable);
        if (depthStencil.StencilTestEnable != 0)
        {
            AppendStencilOpState(builder, in depthStencil.Front);
            AppendStencilOpState(builder, in depthStencil.Back);
        }

        builder.AppendInt32(rpKey.ColorCount);
        for (int i = 0; i < rpKey.ColorCount; i++)
        {
            builder.AppendUInt32(rpKey.GetColorFormat(i));
        }
        builder.AppendUInt32(rpKey.DepthFormat);
        builder.AppendUInt32(rpKey.SampleBits);

        builder.AppendInt32(blendAttachments.Length);
        for (int i = 0; i < blendAttachments.Length; i++)
        {
            var ba = blendAttachments[i];
            builder.AppendUInt32(ba.BlendEnable);
            builder.AppendUInt32(ba.SrcColorBlendFactor);
            builder.AppendUInt32(ba.DstColorBlendFactor);
            builder.AppendUInt32(ba.ColorBlendOp);
            builder.AppendUInt32(ba.SrcAlphaBlendFactor);
            builder.AppendUInt32(ba.DstAlphaBlendFactor);
            builder.AppendUInt32(ba.AlphaBlendOp);
            builder.AppendUInt32(ba.ColorWriteMask);
        }

        return builder.Finish();
    }

    private static void AppendStencilOpState(ShaderDigestBuilder builder, in VkStencilOpState st)
    {
        builder.AppendUInt32(st.FailOp);
        builder.AppendUInt32(st.PassOp);
        builder.AppendUInt32(st.DepthFailOp);
        builder.AppendUInt32(st.CompareOp);
        builder.AppendUInt32(st.CompareMask);
        builder.AppendUInt32(st.WriteMask);
    }
}
