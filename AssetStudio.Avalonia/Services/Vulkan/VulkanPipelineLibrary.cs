using System;
using System.Collections.Concurrent;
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
    private sealed class CompileFlight
    {
        internal ulong Handle;
        internal Exception? Error;
        internal bool Completed;
    }

    private readonly IShaderArtifactShareHub _artifactHub = artifactHub ?? translator.ArtifactShareHub;
    private readonly VulkanAppendIndirectHelper _appendIndirect = new();
    private readonly object _sharedCacheLock = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedShaderModules = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedGraphicsPipelines = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedComputePipelines = new();
    private readonly Dictionary<ShaderContentDigest, ulong> _sharedPushPipelineLayouts = new();
    private readonly ConcurrentDictionary<ulong, byte> _pushDescriptorPipelineLayouts = new();
    private readonly ConcurrentDictionary<ulong, VkPushConstantRange[]> _pipelineLayoutPushRanges = new();
    private readonly Dictionary<ShaderContentDigest, CompileFlight> _inFlightShaderModules = new();
    private readonly Dictionary<ShaderContentDigest, CompileFlight> _inFlightGraphicsPipelines = new();
    private readonly Dictionary<ShaderContentDigest, CompileFlight> _inFlightComputePipelines = new();
    private long _shaderModulesCreated;
    private long _shaderModuleCacheHits;
    private long _totalGraphicsPipelinesCreated;
    private long _totalComputePipelinesCreated;
    private long _graphicsPipelineCacheHits;
    private long _trackedModuleBytes;
    private long _trackedPipelineBytes;
    private bool _disposed;

    internal VulkanAppendIndirectHelper AppendIndirect => _appendIndirect;

    internal bool UsesPushDescriptorSet0(ulong pipelineLayout) =>
        pipelineLayout != 0 && !_pushDescriptorPipelineLayouts.IsEmpty && _pushDescriptorPipelineLayouts.ContainsKey(pipelineLayout);

    internal bool HasPushConstantRanges(ulong pipelineLayout) =>
        pipelineLayout != 0 && !_pipelineLayoutPushRanges.IsEmpty &&
        _pipelineLayoutPushRanges.TryGetValue(pipelineLayout, out var found) && found.Length > 0;

    internal bool TryGetPushConstantRanges(ulong pipelineLayout, out VkPushConstantRange[] ranges)
    {
        if (pipelineLayout != 0 && !_pipelineLayoutPushRanges.IsEmpty &&
            _pipelineLayoutPushRanges.TryGetValue(pipelineLayout, out var found) && found.Length > 0)
        {
            ranges = found;
            return true;
        }
        ranges = [];
        return false;
    }

    internal bool UsesDynamicRendering =>
        caps.SupportsDynamicRendering && context.Api.CmdBeginRendering != null && context.Api.CmdEndRendering != null;

    // Bake rasterizer, depth/stencil, topology, blend, write-mask, and alpha-to-coverage state
    // into cached monolithic graphics PSOs. On AMDVLK/LLPC, extended dynamic state 1/2/3 on
    // graphics pipelines incurs heavy per-bind state patching inside vkCmdBindPipeline, while
    // precompiled monolithic PSOs + persistent VkPipelineCache keep draw-time compiles at zero.
    internal bool UsesEds1 => false;

    internal bool UsesEds2 => false;

    internal bool UsesEds3PolygonMode => false;

    internal bool UsesEds3DepthClampEnable => false;

    internal bool UsesEds3AlphaToCoverageEnable => false;

    internal bool UsesEds3ColorBlendEnable => false;

    internal bool UsesEds3ColorBlendEquation => false;

    internal bool UsesEds3ColorWriteMask => false;

    internal bool UsesAnyExtendedDynamicState =>
        UsesEds1 || UsesEds2 || UsesEds3PolygonMode || UsesEds3DepthClampEnable ||
        UsesEds3AlphaToCoverageEnable || UsesEds3ColorBlendEnable || UsesEds3ColorBlendEquation || UsesEds3ColorWriteMask;

    internal long PipelinesCreatedDuringDraw { get; set; }
    internal long ShaderModulesCreated => Interlocked.Read(ref _shaderModulesCreated);
    internal long ShaderModuleCacheHits => Interlocked.Read(ref _shaderModuleCacheHits);
    internal long TotalGraphicsPipelinesCreated => Interlocked.Read(ref _totalGraphicsPipelinesCreated);
    internal long TotalComputePipelinesCreated => Interlocked.Read(ref _totalComputePipelinesCreated);
    internal long GraphicsPipelineCacheHits => Interlocked.Read(ref _graphicsPipelineCacheHits);

    internal void DisposeSharedPipelines()
    {
        _appendIndirect.Release(context);
        long releasedPipelineBytes;
        lock (_sharedCacheLock)
        {
            _disposed = true;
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

            foreach (ulong pl in _sharedPushPipelineLayouts.Values)
            {
                if (pl != 0)
                {
                    context.Api.DestroyPipelineLayout(context.Device, pl, null);
                }
            }
            _sharedPushPipelineLayouts.Clear();
            _pushDescriptorPipelineLayouts.Clear();
            _pipelineLayoutPushRanges.Clear();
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
            _disposed = true;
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

    private static ulong WaitForCompileFlight(CompileFlight flight)
    {
        lock (flight)
        {
            while (!flight.Completed)
            {
                Monitor.Wait(flight);
            }
            if (flight.Error != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(flight.Error).Throw();
            }
            return flight.Handle;
        }
    }

    private ulong GetOrCreateSharedShaderModule(ReadOnlySpan<byte> spirvBytes, ShaderContentDigest digest)
    {
        CompileFlight? existingFlight = null;
        CompileFlight? ownFlight = null;
        lock (_sharedCacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sharedShaderModules.TryGetValue(digest, out ulong existing))
            {
                Interlocked.Increment(ref _shaderModuleCacheHits);
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
                return existing;
            }
            if (!_inFlightShaderModules.TryGetValue(digest, out existingFlight))
            {
                ownFlight = new CompileFlight();
                _inFlightShaderModules[digest] = ownFlight;
            }
        }

        if (existingFlight != null)
        {
            ulong awaited = WaitForCompileFlight(existingFlight);
            Interlocked.Increment(ref _shaderModuleCacheHits);
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
            return awaited;
        }

        ulong created = 0;
        Exception? failure = null;
        double rebuildMs = 0.0;
        try
        {
            long start = Stopwatch.GetTimestamp();
            created = context.CreateShaderModule(spirvBytes);
            rebuildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        bool destroyOrphan = false;
        lock (_sharedCacheLock)
        {
            _inFlightShaderModules.Remove(digest);
            if (failure == null)
            {
                if (_disposed)
                {
                    destroyOrphan = true;
                    failure = new ObjectDisposedException(nameof(VulkanPipelineLibrary));
                }
                else
                {
                    _sharedShaderModules[digest] = created;
                    _trackedModuleBytes += spirvBytes.Length;
                    Interlocked.Increment(ref _shaderModulesCreated);
                }
            }
        }

        if (destroyOrphan && created != 0)
        {
            context.Api.DestroyShaderModule(context.Device, created, null);
            created = 0;
        }

        lock (ownFlight!)
        {
            ownFlight.Handle = created;
            ownFlight.Error = failure;
            ownFlight.Completed = true;
            Monitor.PulseAll(ownFlight);
        }

        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
        CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: rebuildMs);
        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: spirvBytes.Length);
        return created;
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
                SharedModule: vsMod,
                Origin: VulkanShaderOrigin.Direct3D,
                SpirVByteLength: vertexSpirV.Length));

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
                SharedModule: psMod,
                Origin: VulkanShaderOrigin.Direct3D,
                SpirVByteLength: fragmentSpirV.Length));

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

    private PipelineLayoutBuildResult FinalizePipelineLayout(
        IReadOnlyList<CompiledSpirVStage> stages,
        PipelineLayoutBuildResult layoutResult,
        bool isCompute)
    {
        VkPushConstantRange[] pushRanges = NormalizePushConstantRanges(VulkanPipelineLayouts.MergePushConstantRanges(stages));
        if (isCompute &&
            layoutResult.SetLayouts.Length == 1 &&
            layoutResult.SetsByIndex[0] is { } set0 &&
            layouts.CanUsePushDescriptor(set0, allowDynamicUbo: true))
        {
            ulong pushSet0Layout = layouts.GetOrCreatePushDescriptorSetLayout(set0);
            ulong pushPipelineLayout = GetOrCreatePushPipelineLayout(pushSet0Layout, pushRanges);
            _pushDescriptorPipelineLayouts.TryAdd(pushPipelineLayout, 0);
            layoutResult = layoutResult with
            {
                SetLayouts = [pushSet0Layout],
                PipelineLayout = pushPipelineLayout
            };
        }
        if (pushRanges.Length > 0 && layoutResult.PipelineLayout != 0)
        {
            _pipelineLayoutPushRanges.TryAdd(layoutResult.PipelineLayout, pushRanges);
        }
        return layoutResult;
    }

    private VkPushConstantRange[] NormalizePushConstantRanges(VkPushConstantRange[] raw)
    {
        if (raw.Length == 0)
        {
            return [];
        }
        var normalized = new List<VkPushConstantRange>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            var r = raw[i];
            if (r.Size == 0u || r.StageFlags == 0u)
            {
                continue;
            }
            uint alignedOffset = r.Offset & ~3u;
            uint alignedEnd = checked((r.Offset + r.Size + 3u) & ~3u);
            if (caps.MaxPushConstantsSize > 0u && alignedEnd > caps.MaxPushConstantsSize)
            {
                throw new NotSupportedException(
                    $"Pipeline push constant range [{alignedOffset}..{alignedEnd}) exceeds device maxPushConstantsSize ({caps.MaxPushConstantsSize} bytes).");
            }
            normalized.Add(new VkPushConstantRange
            {
                StageFlags = r.StageFlags,
                Offset = alignedOffset,
                Size = alignedEnd - alignedOffset
            });
        }
        if (normalized.Count <= 1)
        {
            return normalized.ToArray();
        }
        normalized.Sort(static (a, b) =>
        {
            int cmp = a.Offset.CompareTo(b.Offset);
            return cmp != 0 ? cmp : a.Size.CompareTo(b.Size);
        });
        var merged = new List<VkPushConstantRange>(normalized.Count);
        var current = normalized[0];
        for (int i = 1; i < normalized.Count; i++)
        {
            var next = normalized[i];
            ulong curEnd = (ulong)current.Offset + current.Size;
            ulong nextEnd = (ulong)next.Offset + next.Size;
            if (next.Offset < curEnd)
            {
                current = new VkPushConstantRange
                {
                    StageFlags = current.StageFlags | next.StageFlags,
                    Offset = current.Offset,
                    Size = (uint)(Math.Max(curEnd, nextEnd) - current.Offset)
                };
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);
        return merged.ToArray();
    }

    private ulong GetOrCreatePushPipelineLayout(ulong pushSet0Layout, VkPushConstantRange[] pushRanges)
    {
        ShaderContentDigest key;
        using (var builder = ShaderDigestBuilder.Create())
        {
            builder.AppendUInt64(pushSet0Layout);
            builder.AppendInt32(pushRanges.Length);
            for (int i = 0; i < pushRanges.Length; i++)
            {
                builder.AppendUInt32(pushRanges[i].StageFlags);
                builder.AppendUInt32(pushRanges[i].Offset);
                builder.AppendUInt32(pushRanges[i].Size);
            }
            key = builder.Finish();
        }

        lock (_sharedCacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sharedPushPipelineLayouts.TryGetValue(key, out ulong existing))
            {
                return existing;
            }

            ulong setLayout = pushSet0Layout;
            ulong pl = 0;
            fixed (VkPushConstantRange* pPushRanges = pushRanges)
            {
                var plInfo = new VkPipelineLayoutCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                    SetLayoutCount = 1u,
                    PSetLayouts = &setLayout,
                    PushConstantRangeCount = (uint)pushRanges.Length,
                    PPushConstantRanges = pushRanges.Length == 0 ? null : pPushRanges
                };
                CheckResult(context.Api.CreatePipelineLayout(context.Device, &plInfo, null, &pl), "vkCreatePipelineLayout(PushDescriptor)");
            }
            _sharedPushPipelineLayouts[key] = pl;
            return pl;
        }
    }

    private VkGraphicsPipelineResource BuildGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc, List<CompiledSpirVStage> stages, int patchControlPoints)
    {
        long startTicks = Stopwatch.GetTimestamp();
        var mergedSets = VulkanPipelineLayouts.MergeDescriptorBindings(stages);
        var layoutResult = FinalizePipelineLayout(stages, layouts.CreateDescriptorAndPipelineLayouts(mergedSets), isCompute: false);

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
        var layoutResult = FinalizePipelineLayout([computeStage], layouts.CreateDescriptorAndPipelineLayouts(mergedSets), isCompute: true);

        ShaderContentDigest computeKey = ComputeSharedComputePipelineKey(computeStage, layoutResult.PipelineLayout);
        ulong pipeline = 0;
        bool cacheHit = false;
        CompileFlight? existingFlight = null;
        CompileFlight? ownFlight = null;

        lock (_sharedCacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sharedComputePipelines.TryGetValue(computeKey, out ulong existing))
            {
                pipeline = existing;
                cacheHit = true;
            }
            else if (!_inFlightComputePipelines.TryGetValue(computeKey, out existingFlight))
            {
                ownFlight = new CompileFlight();
                _inFlightComputePipelines[computeKey] = ownFlight;
            }
        }

        if (cacheHit)
        {
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
        }
        else if (existingFlight != null)
        {
            pipeline = WaitForCompileFlight(existingFlight);
            cacheHit = true;
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
        }
        else
        {
            ulong created = 0;
            Exception? failure = null;
            double compileMs = 0.0;
            long measuredBytes = 0L;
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

                long compileStart = Stopwatch.GetTimestamp();
                createInfo.Flags = 0u;
                int createRes = context.Api.CreateComputePipelines(context.Device, context.PipelineCache, 1, &createInfo, null, &created);
                CheckResult(createRes, "vkCreateComputePipelines");
                compileMs = Stopwatch.GetElapsedTime(compileStart).TotalMilliseconds;
                context.MarkPipelineCacheDirty();
                measuredBytes = computeStage.SpirVByteLength;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
            }

            bool destroyOrphan = false;
            lock (_sharedCacheLock)
            {
                _inFlightComputePipelines.Remove(computeKey);
                if (failure == null)
                {
                    if (_disposed)
                    {
                        destroyOrphan = true;
                        failure = new ObjectDisposedException(nameof(VulkanPipelineLibrary));
                    }
                    else
                    {
                        _sharedComputePipelines[computeKey] = created;
                        _trackedPipelineBytes += measuredBytes;
                        Interlocked.Increment(ref _totalComputePipelinesCreated);
                    }
                }
            }

            if (destroyOrphan && created != 0)
            {
                context.Api.DestroyPipeline(context.Device, created, null);
                created = 0;
            }

            lock (ownFlight!)
            {
                ownFlight.Handle = created;
                ownFlight.Error = failure;
                ownFlight.Completed = true;
                Monitor.PulseAll(ownFlight);
            }

            if (failure != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
            CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: compileMs);
            if (measuredBytes > 0L)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: measuredBytes);
            }
            pipeline = created;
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
        bool isEngineSpirV = nativeStage is { IsEngineInternal: true };
        var resolved = translator.ResolveStage(bytecode, nativeStage?.IrFormat, programKind, requestedEntry, profileOverride ?? shaderTargetProfile, isEngineSpirV);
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
            resolved.IsDirect3D,
            packedSpec,
            SpirVDigest: spirvDigest,
            SharedModule: sharedModule,
            Origin: resolved.Origin,
            SpirVByteLength: resolved.SpirV.Length) { SelectedInterface = selected?.Interface };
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
        int colorCount = desc.DepthOnly ? 0 : Math.Min(8, desc.EffectiveColorTargetCount);
        for (int i = 0; i < colorCount; i++)
        {
            PreviewTextureFormat fmt = desc.ColorTargetFormats != null && i < desc.ColorTargetFormats.Count
                ? desc.ColorTargetFormats[i]
                : PreviewTextureFormat.Rgba8Unorm;
            colorFormats[i] = formats.ResolveTextureFormat(fmt, srgb: false).VkFormat;
        }

        PreviewPrimitiveTopology topology = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain)
            ? PreviewPrimitiveTopology.TrianglePatchList
            : PreviewPrimitiveTopology.TriangleList;

        bool hasDepth = depthFormat != VK_FORMAT_UNDEFINED;
        bool hasStencil = depthFormat is VK_FORMAT_D24_UNORM_S8_UINT or VK_FORMAT_D32_SFLOAT_S8_UINT;
        bool useDynamicRendering = UsesDynamicRendering;
        var rpKey = RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
        ulong renderPass = useDynamicRendering ? 0UL : targets.GetOrCreateRenderPass(rpKey);
        _ = GetOrCreateCompiledGraphicsPipeline(pipeline, rpKey, renderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: false);
    }

    internal static CompiledSpirVStage? GetFinalPreRasterStage(VkGraphicsPipelineResource pipeline)
    {
        var stages = pipeline.Stages;
        int count = stages.Count;
        if (count == 2 && stages[0].ProgramKind == ShaderPreviewProgramKind.Vertex && stages[1].ProgramKind == ShaderPreviewProgramKind.Pixel)
        {
            return stages[0];
        }
        CompiledSpirVStage? lastPreRaster = null;
        for (int i = 0; i < count; i++)
        {
            var stage = stages[i];
            if (stage.ProgramKind == ShaderPreviewProgramKind.Geometry)
            {
                return stage;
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
        return lastPreRaster;
    }

    internal static bool ShouldInvertFrontFaceWinding(VkGraphicsPipelineResource pipeline, VulkanContextCapabilities caps)
    {
        var lastPreRaster = GetFinalPreRasterStage(pipeline);
        if (lastPreRaster == null)
        {
            return false;
        }
        return lastPreRaster.Origin switch
        {
            VulkanShaderOrigin.Direct3D => !caps.SupportsNegativeViewportHeight,
            VulkanShaderOrigin.UnityNativeSpirV => true,
            VulkanShaderOrigin.EngineSpirV => false,
            _ => false
        };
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

        bool useDynamicRendering = UsesDynamicRendering;
        bool useEds1 = UsesEds1;
        bool useEds2 = UsesEds2;
        bool useEds3PolygonMode = UsesEds3PolygonMode;
        bool useEds3DepthClamp = UsesEds3DepthClampEnable;
        bool useEds3AlphaToCov = UsesEds3AlphaToCoverageEnable;
        int colorCount = rpKey.ColorCount;
        bool useEds3BlendEnable = colorCount > 0 && UsesEds3ColorBlendEnable;
        bool useEds3BlendEq = colorCount > 0 && UsesEds3ColorBlendEquation;
        bool useEds3WriteMask = colorCount > 0 && UsesEds3ColorWriteMask;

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
            CullMode = MapCullMode(state.Cull),
            FrontFace = (pipeline.Desc.FrontCounterClockwise != ShouldInvertFrontFaceWinding(pipeline, caps))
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
        var defaultStencilFace = new VkStencilOpState
        {
            FailOp = VK_STENCIL_OP_KEEP,
            PassOp = VK_STENCIL_OP_KEEP,
            DepthFailOp = VK_STENCIL_OP_KEEP,
            CompareOp = VK_COMPARE_OP_ALWAYS,
            CompareMask = 0xFFu,
            WriteMask = 0xFFu,
            Reference = 0u
        };
        var depthStencil = new VkPipelineDepthStencilStateCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
            DepthTestEnable = depthEnabled ? VK_TRUE : VK_FALSE,
            DepthWriteEnable = (hasDepth && state.ZWrite) ? VK_TRUE : VK_FALSE,
            DepthCompareOp = MapCompareOp(state.ZTest),
            StencilTestEnable = stencilEnabled ? VK_TRUE : VK_FALSE,
            Front = stencilEnabled
                ? MapStencilFace(state.Stencil!.Front, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference)
                : (useEds1 ? defaultStencilFace : default),
            Back = stencilEnabled
                ? MapStencilFace(state.Stencil!.Back, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference)
                : (useEds1 ? defaultStencilFace : default),
            MinDepthBounds = 0f,
            MaxDepthBounds = 1f
        };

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
            useDynamicRendering,
            useEds1,
            useEds2,
            useEds3DepthClamp,
            useEds3AlphaToCov,
            useEds3BlendEnable,
            useEds3BlendEq,
            useEds3WriteMask,
            in rasterState,
            in multisampleState,
            in depthStencil,
            new ReadOnlySpan<VkPipelineColorBlendAttachmentState>(blendAttachments, colorCount));

        CompileFlight? existingFlight = null;
        CompileFlight? ownFlight = null;
        lock (_sharedCacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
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
            if (!_inFlightGraphicsPipelines.TryGetValue(sharedKey, out existingFlight))
            {
                ownFlight = new CompileFlight();
                _inFlightGraphicsPipelines[sharedKey] = ownFlight;
            }
        }

        if (existingFlight != null)
        {
            ulong awaited = WaitForCompileFlight(existingFlight);
            lock (_sharedCacheLock)
            {
                if (!pipeline.SharedCompiledVariants.ContainsKey(variantKey))
                {
                    pipeline.SharedCompiledVariants[variantKey] = awaited;
                    Interlocked.Increment(ref _graphicsPipelineCacheHits);
                }
            }
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Pipeline);
            return awaited;
        }

        ulong vkPipe = 0;
        Exception? failure = null;
        double compileMs = 0.0;
        long measuredBytes = 0L;
        var stringAllocs = new List<nint>(pipeline.Stages.Count * 4);
        try
        {
            var stageInfos = new VkPipelineShaderStageCreateInfo[pipeline.Stages.Count];
            long totalSpirVBytes = 0L;
            for (int i = 0; i < pipeline.Stages.Count; i++)
            {
                var st = pipeline.Stages[i];
                totalSpirVBytes += st.SpirVByteLength;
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

            uint* dynamicStates = stackalloc uint[24];
            uint dynCount = 0;
            dynamicStates[dynCount++] = VK_DYNAMIC_STATE_VIEWPORT;
            dynamicStates[dynCount++] = VK_DYNAMIC_STATE_SCISSOR;
            dynamicStates[dynCount++] = VK_DYNAMIC_STATE_DEPTH_BIAS;
            dynamicStates[dynCount++] = VK_DYNAMIC_STATE_STENCIL_REFERENCE;
            if (useEds1)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_CULL_MODE;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_FRONT_FACE;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_PRIMITIVE_TOPOLOGY;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_DEPTH_TEST_ENABLE;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_DEPTH_WRITE_ENABLE;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_DEPTH_COMPARE_OP;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_STENCIL_TEST_ENABLE;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_STENCIL_OP;
            }
            if (useEds2)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_DEPTH_BIAS_ENABLE;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_PRIMITIVE_RESTART_ENABLE;
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_RASTERIZER_DISCARD_ENABLE;
            }
            if (useEds3PolygonMode)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_POLYGON_MODE_EXT;
            }
            if (useEds3DepthClamp)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_DEPTH_CLAMP_ENABLE_EXT;
            }
            if (useEds3AlphaToCov)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_ALPHA_TO_COVERAGE_ENABLE_EXT;
            }
            if (useEds3BlendEnable)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_COLOR_BLEND_ENABLE_EXT;
            }
            if (useEds3BlendEq)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_COLOR_BLEND_EQUATION_EXT;
            }
            if (useEds3WriteMask)
            {
                dynamicStates[dynCount++] = VK_DYNAMIC_STATE_COLOR_WRITE_MASK_EXT;
            }

            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                DynamicStateCount = dynCount,
                PDynamicStates = dynamicStates
            };

            uint* dynamicColorFormats = stackalloc uint[Math.Max(1, colorCount)];
            for (int i = 0; i < colorCount; i++)
            {
                dynamicColorFormats[i] = rpKey.GetColorFormat(i);
            }
            bool formatHasStencil = rpKey.DepthFormat is VK_FORMAT_D24_UNORM_S8_UINT or VK_FORMAT_D32_SFLOAT_S8_UINT;
            var renderingCreateInfo = new VkPipelineRenderingCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO,
                ViewMask = 0u,
                ColorAttachmentCount = (uint)colorCount,
                PColorAttachmentFormats = colorCount > 0 ? dynamicColorFormats : null,
                DepthAttachmentFormat = rpKey.DepthFormat,
                StencilAttachmentFormat = formatHasStencil ? rpKey.DepthFormat : VK_FORMAT_UNDEFINED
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
                    PNext = useDynamicRendering ? &renderingCreateInfo : null,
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
                    RenderPass = useDynamicRendering ? 0UL : renderPass,
                    Subpass = 0,
                    BasePipelineIndex = -1
                };

                long compileStart = Stopwatch.GetTimestamp();
                gpInfo.Flags = 0u;
                int createRes = context.Api.CreateGraphicsPipelines(context.Device, context.PipelineCache, 1, &gpInfo, null, &vkPipe);
                CheckResult(createRes, "vkCreateGraphicsPipelines");
                compileMs = Stopwatch.GetElapsedTime(compileStart).TotalMilliseconds;
                context.MarkPipelineCacheDirty();
                measuredBytes = totalSpirVBytes;
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
        }

        bool destroyOrphan = false;
        lock (_sharedCacheLock)
        {
            _inFlightGraphicsPipelines.Remove(sharedKey);
            if (failure == null)
            {
                if (_disposed)
                {
                    destroyOrphan = true;
                    failure = new ObjectDisposedException(nameof(VulkanPipelineLibrary));
                }
                else
                {
                    _sharedGraphicsPipelines[sharedKey] = vkPipe;
                    pipeline.SharedCompiledVariants[variantKey] = vkPipe;
                    _trackedPipelineBytes += measuredBytes;
                    Interlocked.Increment(ref _totalGraphicsPipelinesCreated);
                    if (countAsDrawTimeCompile)
                    {
                        PipelinesCreatedDuringDraw++;
                    }
                }
            }
        }

        if (destroyOrphan && vkPipe != 0)
        {
            context.Api.DestroyPipeline(context.Device, vkPipe, null);
            vkPipe = 0;
        }

        lock (ownFlight!)
        {
            ownFlight.Handle = vkPipe;
            ownFlight.Error = failure;
            ownFlight.Completed = true;
            Monitor.PulseAll(ownFlight);
        }

        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Pipeline);
        CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Pipeline, rebuildMs: compileMs);
        if (measuredBytes > 0L)
        {
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Pipeline, deltaBytes: measuredBytes);
        }
        if (countAsDrawTimeCompile)
        {
            _artifactHub.Telemetry.RecordSyncDrawTimeCompile();
            _artifactHub.Telemetry.RecordUiThreadCheck();
        }
        return vkPipe;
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
        bool useDynamicRendering,
        bool useEds1,
        bool useEds2,
        bool useEds3DepthClamp,
        bool useEds3AlphaToCov,
        bool useEds3BlendEnable,
        bool useEds3BlendEq,
        bool useEds3WriteMask,
        in VkPipelineRasterizationStateCreateInfo rasterState,
        in VkPipelineMultisampleStateCreateInfo multisampleState,
        in VkPipelineDepthStencilStateCreateInfo depthStencil,
        ReadOnlySpan<VkPipelineColorBlendAttachmentState> blendAttachments)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendBool(useDynamicRendering);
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

        builder.AppendUInt32(useEds1 ? MapTopologyClass(vkTopology) : vkTopology);
        builder.AppendBool(hasTess);
        if (hasTess)
        {
            builder.AppendInt32(pipeline.PatchControlPoints);
        }

        if (!useEds3DepthClamp)
        {
            builder.AppendUInt32(rasterState.DepthClampEnable);
        }
        if (!useEds1)
        {
            builder.AppendUInt32(rasterState.CullMode);
            builder.AppendUInt32(rasterState.FrontFace);
        }
        if (!useEds2)
        {
            builder.AppendUInt32(rasterState.DepthBiasEnable);
        }

        builder.AppendUInt32(multisampleState.RasterizationSamples);
        if (!useEds3AlphaToCov)
        {
            builder.AppendUInt32(multisampleState.AlphaToCoverageEnable);
        }

        if (!useEds1)
        {
            builder.AppendUInt32(depthStencil.DepthTestEnable);
            builder.AppendUInt32(depthStencil.DepthWriteEnable);
            builder.AppendUInt32(depthStencil.DepthCompareOp);
            builder.AppendUInt32(depthStencil.StencilTestEnable);
            if (depthStencil.StencilTestEnable != 0)
            {
                AppendStencilOpState(builder, in depthStencil.Front);
                AppendStencilOpState(builder, in depthStencil.Back);
            }
        }
        else
        {
            // CompareMask and WriteMask remain static when only EDS1 StencilOp is enabled.
            builder.AppendUInt32(depthStencil.Front.CompareMask);
            builder.AppendUInt32(depthStencil.Front.WriteMask);
            builder.AppendUInt32(depthStencil.Back.CompareMask);
            builder.AppendUInt32(depthStencil.Back.WriteMask);
        }

        builder.AppendInt32(rpKey.ColorCount);
        for (int i = 0; i < rpKey.ColorCount; i++)
        {
            builder.AppendUInt32(rpKey.GetColorFormat(i));
        }
        builder.AppendUInt32(rpKey.DepthFormat);
        builder.AppendUInt32(rpKey.SampleBits);

        builder.AppendInt32(blendAttachments.Length);
        if (!useEds3BlendEnable || !useEds3BlendEq || !useEds3WriteMask)
        {
            for (int i = 0; i < blendAttachments.Length; i++)
            {
                var ba = blendAttachments[i];
                if (!useEds3BlendEnable)
                {
                    builder.AppendUInt32(ba.BlendEnable);
                }
                if (!useEds3BlendEq)
                {
                    builder.AppendUInt32(ba.SrcColorBlendFactor);
                    builder.AppendUInt32(ba.DstColorBlendFactor);
                    builder.AppendUInt32(ba.ColorBlendOp);
                    builder.AppendUInt32(ba.SrcAlphaBlendFactor);
                    builder.AppendUInt32(ba.DstAlphaBlendFactor);
                    builder.AppendUInt32(ba.AlphaBlendOp);
                }
                if (!useEds3WriteMask)
                {
                    builder.AppendUInt32(ba.ColorWriteMask);
                }
            }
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
