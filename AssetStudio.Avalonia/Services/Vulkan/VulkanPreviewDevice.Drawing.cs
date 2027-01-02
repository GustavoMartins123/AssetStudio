using System;
using System.Collections.Generic;
using AssetStudio.Scheduling;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanPipelineState;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private const uint VK_STENCIL_FACE_FRONT_BIT = 0x00000001u;
    private const uint VK_STENCIL_FACE_BACK_BIT = 0x00000002u;

    private sealed class SlotRecorderPool
    {
        internal readonly List<List<VulkanCommandLane>> Batches = new();
        internal ulong BatchSequence;
        internal int NextBatchIndex;
    }

    private readonly SlotRecorderPool[] _recorderPoolsBySlot;
    private nint[] _secondaryCommands = Array.Empty<nint>();
    private uint[] _secondaryColorFormats = Array.Empty<uint>();

    internal bool RetainInlineGraphicsState { get; init; }
    internal bool SpecializeSingleVertexBinding { get; init; }
    private bool _inRenderPass;
    private bool _inDynamicRendering;
    private ulong _activeRpHandle;
    private ulong _activeFbHandle;
    private int _activeDynamicColorCount;
    private readonly ulong[] _activeDynamicColorViews = new ulong[8];
    private ulong _activeDynamicDepthView;
    private uint _activeDynamicSampleBits;
    private uint _activeFbWidth, _activeFbHeight, _activeFbLayers;

    private readonly VkTextureResource[] _scratchColorTargets = new VkTextureResource[8];
    private readonly ulong[] _scratchAttachmentViews = new ulong[9];

    private static SlotRecorderPool[] CreateRecorderPools(int commandSlotCount)
    {
        var pools = new SlotRecorderPool[commandSlotCount];
        for (int i = 0; i < pools.Length; i++)
        {
            pools[i] = new SlotRecorderPool();
        }
        return pools;
    }

    private List<VulkanCommandLane> GetRecorders(int count)
    {
        var pool = _recorderPoolsBySlot[_context.PrepareCommandSlot()];
        if (pool.BatchSequence != _batch.Sequence)
        {
            pool.BatchSequence = _batch.Sequence;
            pool.NextBatchIndex = 0;
        }
        int batchIndex = pool.NextBatchIndex++;
        if (batchIndex == pool.Batches.Count)
        {
            pool.Batches.Add(new List<VulkanCommandLane>(count));
        }
        var recorders = pool.Batches[batchIndex];
        while (recorders.Count < count)
        {
            recorders.Add(new VulkanCommandLane(_context, secondary: true));
        }
        return recorders;
    }

    internal void RecordParallelSecondaryRenderPasses(
        nint primaryCmd,
        ulong renderPass,
        ulong framebuffer,
        int workerCount,
        Action<int, nint> recordWorker)
    {
        ArgumentNullException.ThrowIfNull(recordWorker);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        int workers = workerCount;
        var recorders = GetRecorders(workers);
        int dop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            WorkloadPriority.High,
            workers);

        System.Threading.Tasks.Parallel.For(
            0,
            workers,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = dop },
            i =>
            {
                var lane = recorders[i];
                lane.Begin(renderPass, framebuffer);
                recordWorker(i, lane.Command);
                lane.End();
            });

        ExecuteSecondaries(primaryCmd, recorders, workers);
    }

    private void ExecuteSecondaries(nint primary, List<VulkanCommandLane> recorders, int workers)
    {
        if (_secondaryCommands.Length < workers) _secondaryCommands = new nint[workers];
        for (int i = 0; i < workers; i++) _secondaryCommands[i] = recorders[i].Command;
        fixed (nint* commands = _secondaryCommands)
            _dev.CmdExecuteCommands(primary, (uint)workers, commands);
        // vkCmdExecuteCommands leaves the primary graphics state undefined.
        _passState.Reset();
        SecondaryCommandBuffersRecorded += workers;
    }

    public void DrawIndexed(int indexCount, int startIndex = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexed.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexed.");
        }
        ExecuteGraphicsDraw(pipeline, indexed: true, count: indexCount, startIndex: startIndex, useVertexBuffer: true, topologyOverride: null);
    }

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startInstance);
        ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
        if (indexCount <= 0 || instanceCount <= 0)
        {
            return;
        }
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexedInstanced.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexedInstanced.");
        }
        ExecuteGraphicsDraw(pipeline, indexed: true, count: indexCount, startIndex: startIndex, useVertexBuffer: true,
            topologyOverride: null, instanceCount: instanceCount, baseVertex: baseVertex, startInstance: startInstance);
    }

    public void DrawVertices(int vertexCount)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawVertices.");
        ExecuteGraphicsDraw(pipeline, indexed: false, count: vertexCount, startIndex: 0, useVertexBuffer: _boundVertexStreamCount > 0 && pipeline.VertexAttributes.Length > 0, topologyOverride: null);
    }

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawAppendPoints.");
        var append = _resources.GetAppendBuffer(appendBuffer);

        if (!_caps.SupportsCompute || !_pipelines.AppendIndirect.HasDrawIndirect(_context))
        {
            if (append.IsUsedByCompute(_compute.PendingBufferSequence))
            {
                WaitForCompute();
            }
            nint copyCmd = EnsureBatchRecording();
            EndActiveRenderPass();
            _appendCounterReadback.EnsureCapacity(_context, sizeof(uint), "append counter readback");
            _context.EmitBufferBarrier2(
                copyCmd,
                append.CounterBuffer,
                0UL,
                sizeof(uint),
                VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
                VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT,
                VK_PIPELINE_STAGE_2_COPY_BIT,
                VK_ACCESS_2_TRANSFER_READ_BIT);
            var copy = new VkBufferCopy { SrcOffset = 0UL, DstOffset = 0UL, Size = sizeof(uint) };
            _dev.CmdCopyBuffer(copyCmd, append.CounterBuffer, _appendCounterReadback.Buffer, 1u, &copy);
            _context.EmitMemoryBarrier2(
                copyCmd,
                VK_PIPELINE_STAGE_2_COPY_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT,
                VK_PIPELINE_STAGE_2_HOST_BIT,
                VK_ACCESS_2_HOST_READ_BIT);
            append.LastUsedInBatchSeq = _batch.Sequence;
            FlushPendingCommands();
            _appendCounterReadback.InvalidateAfterGpuWrite(_context, 0UL, sizeof(uint));
            uint rawCount = *(uint*)_appendCounterReadback.Mapped;
            int clampedCount = (int)Math.Min(rawCount, (uint)Math.Max(0, append.Capacity));
            if (clampedCount <= 0)
            {
                return;
            }
            ExecuteGraphicsDraw(
                pipeline,
                indexed: false,
                count: clampedCount,
                startIndex: 0,
                useVertexBuffer: false,
                topologyOverride: PreviewPrimitiveTopology.PointList);
            return;
        }

        if (append.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            SynchronizeGraphicsWithPendingCompute(
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_COPY_BIT | VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT);
        }

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _pipelines.AppendIndirect.PrepareIndirectDrawArgs(
            _context,
            _retirement,
            cmd,
            _context.ActiveCommandSlot,
            _batch.Sequence,
            append,
            out ulong indirectBuffer,
            out ulong indirectOffset);
        append.LastUsedInBatchSeq = _batch.Sequence;

        ExecuteGraphicsDraw(
            pipeline,
            indexed: false,
            count: 1,
            startIndex: 0,
            useVertexBuffer: false,
            topologyOverride: PreviewPrimitiveTopology.PointList,
            indirectOffset: indirectOffset,
            nonIndexedIndirectBuffer: indirectBuffer);
    }

    private bool MatchesActiveDynamicTarget(
        int colorCount,
        ReadOnlySpan<ulong> colorViews,
        ulong depthView,
        uint sampleBits,
        uint fbWidth,
        uint fbHeight,
        uint fbLayers)
    {
        if (!_inDynamicRendering ||
            _activeDynamicColorCount != colorCount ||
            _activeDynamicDepthView != depthView ||
            _activeDynamicSampleBits != sampleBits ||
            _activeFbWidth != fbWidth ||
            _activeFbHeight != fbHeight ||
            _activeFbLayers != fbLayers)
        {
            return false;
        }
        for (int i = 0; i < colorCount; i++)
        {
            if (_activeDynamicColorViews[i] != colorViews[i])
            {
                return false;
            }
        }
        return true;
    }

    private void FlushPendingTransferAcquiresForBoundGeometry(bool useVertexBuffer, bool indexed)
    {
        if (_resources.PendingTransferAcquireBuffers.Count == 0 && _resources.PendingTransferAcquireTextures.Count == 0)
        {
            return;
        }
        if (!_inRenderPass)
        {
            FlushAllPendingTransferAcquires();
            return;
        }
        if (useVertexBuffer)
        {
            for (int i = 0; i < _boundVertexStreamCount; i++)
            {
                if (_boundVertexStreams[i].Buffer is { PendingTransferQueueAcquire: true } vb)
                {
                    FlushPendingTransferQueueAcquireForBuffer(vb);
                }
            }
        }
        if (indexed && _boundIndexBuffer is { PendingTransferQueueAcquire: true })
        {
            FlushPendingTransferQueueAcquireForBuffer(_boundIndexBuffer);
        }
    }

    private (ulong Handle, ulong Offset)[] _secondaryVertexBindings = [];
    private (ulong Handle, ulong Offset) _secondaryIndexBinding;

    private void PrepareSecondaryGeometry(bool useVertexBuffer, bool indexed)
    {
        // Resolving a previous slot can migrate a ring slice or acquire a transfer.
        // Only the primary recorder may change those resources.
        if (useVertexBuffer)
        {
            if (_secondaryVertexBindings.Length < _boundVertexStreamCount)
                _secondaryVertexBindings = new (ulong, ulong)[_boundVertexStreamCount];
            for (int i = 0; i < _boundVertexStreamCount; i++)
            {
                if (_boundVertexStreams[i].Buffer is not { } stream) continue;
                ResolveActiveBufferAndBaseOffset(stream, out ulong handle, out ulong offset);
                _secondaryVertexBindings[i] = (handle, offset);
            }
        }
        if (indexed)
            ResolveActiveBufferAndBaseOffset(_boundIndexBuffer!, out _secondaryIndexBinding.Handle, out _secondaryIndexBinding.Offset);
    }

    private void StampDrawResourcesInActiveBatch(
        bool useVertexBuffer,
        bool indexed,
        IndirectBuffer? indirectArgs,
        VkComputeBufferResource? counterResource)
    {
        ulong batchSeq = _batch.Sequence;
        if (useVertexBuffer)
        {
            for (int i = 0; i < _boundVertexStreamCount; i++)
            {
                if (_boundVertexStreams[i].Buffer is { } vb) vb.LastUsedInBatchSeq = batchSeq;
            }
        }
        if (indexed && _boundIndexBuffer != null)
        {
            _boundIndexBuffer.LastUsedInBatchSeq = batchSeq;
        }
        if (_activeRenderPass.AppendTarget.IsValid)
        {
            _resources.GetAppendBuffer(_activeRenderPass.AppendTarget).LastUsedInBatchSeq = batchSeq;
        }
        if (indirectArgs != null)
        {
            indirectArgs.LastUsedInBatchSeq = batchSeq;
        }
        if (counterResource != null)
        {
            counterResource.LastUsedInBatchSeq = batchSeq;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void ExecuteGraphicsDraw(
        VkGraphicsPipelineResource pipeline,
        bool indexed,
        int count,
        int startIndex,
        bool useVertexBuffer,
        PreviewPrimitiveTopology? topologyOverride,
        int instanceCount = 1,
        int baseVertex = 0,
        int startInstance = 0,
        IndirectBuffer? indirectArgs = null,
        ulong indirectOffset = 0,
        VkComputeBufferResource? counterResource = null,
        ulong counterOffset = 0,
        int workers = 0,
        ulong nonIndexedIndirectBuffer = 0)
    {
        if (count <= 0)
        {
            return;
        }

        long stageStart = MeasureDrawStages ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        ulong indirectBuffer = indirectArgs?.Buffer ?? 0UL;
        ulong counter = counterResource?.Buffer ?? 0UL;

        bool useDynamicRendering = _pipelines.UsesDynamicRendering;
        PreviewPrimitiveTopology topology = topologyOverride ?? _activeTopology;

        Span<GpuTextureHandle> colorHandles = stackalloc GpuTextureHandle[8];
        Span<uint> colorFormats = stackalloc uint[8];
        int colorCount;
        uint sampleBits;
        uint fbWidth;
        uint fbHeight;
        uint fbLayers;
        VkTextureResource? depthTarget;
        uint depthFormat;
        ulong depthView;
        bool hasDepth;
        bool hasStencil;
        bool useLoadOpClearColor;
        bool useLoadOpClearDepth;
        bool useLoadOpClearStencil;
        RenderPassKey baseRpKey;
        ulong baseRenderPass;
        ulong renderPass;
        ulong framebuffer;
        ulong vkPipeline;
        bool samePassTarget;
        bool reusedActivePassSnapshot = workers == 0 && _inRenderPass && _passState.MatchesActiveTargets(in _activeRenderPass);

        if (reusedActivePassSnapshot)
        {
            colorCount = _passState.ActiveColorCount;
            for (int i = 0; i < colorCount; i++)
            {
                _scratchColorTargets[i] = _passState.ActiveColorTargets[i];
                colorFormats[i] = _passState.ActiveColorFormats[i];
                _scratchAttachmentViews[i] = _passState.ActiveAttachmentViews[i];
            }
            depthTarget = _passState.ActiveDepthTarget;
            depthFormat = _passState.ActiveDepthFormat;
            depthView = _passState.ActiveDepthView;
            if (depthTarget != null) _scratchAttachmentViews[colorCount] = depthView;
            sampleBits = _passState.ActiveSampleBits;
            fbWidth = _passState.ActiveFbWidth;
            fbHeight = _passState.ActiveFbHeight;
            fbLayers = _passState.ActiveFbLayers;
            hasDepth = _passState.ActiveHasDepth;
            hasStencil = _passState.ActiveHasStencil;
            useLoadOpClearColor = false;
            useLoadOpClearDepth = false;
            useLoadOpClearStencil = false;
            baseRpKey = _passState.ActiveBaseRpKey;
            baseRenderPass = _passState.ActiveBaseRenderPass;
            // A split resumes the attachment contents. Only secondary inheritance uses the original clear variant.
            renderPass = baseRenderPass;
            framebuffer = _passState.ActiveFramebuffer;
            samePassTarget = true;

            if (!_passState.TryGetCompiledPipeline(pipeline, topology, out vkPipeline))
            {
                vkPipeline = _pipelines.GetOrCreateCompiledGraphicsPipeline(pipeline, baseRpKey, baseRenderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: true);
                _passState.CacheCompiledPipeline(pipeline, topology, vkPipeline);
            }
        }
        else
        {
            colorCount = _activeRenderPass.CopyColorTargets(colorHandles);
            sampleBits = VK_SAMPLE_COUNT_1_BIT;
            fbWidth = (uint)Math.Max(1, _activeRenderPass.ViewportWidth);
            fbHeight = (uint)Math.Max(1, _activeRenderPass.ViewportHeight);
            fbLayers = uint.MaxValue;

            bool useSubresourceView = _activeRenderPass.RenderTargetArraySlice >= 0 || _activeRenderPass.RenderTargetMipSlice > 0;
            for (int i = 0; i < colorCount; i++)
            {
                var tex = _resources.GetTexture(colorHandles[i]);
                _scratchColorTargets[i] = tex;
                colorFormats[i] = tex.Format.VkFormat;
                sampleBits = tex.SampleCountBits;
                int mip = i == 0 && useSubresourceView ? _activeRenderPass.RenderTargetMipSlice : 0;
                fbWidth = (uint)Math.Max(1, tex.Desc.Width >> mip);
                fbHeight = (uint)Math.Max(1, tex.Desc.Height >> mip);
                uint targetLayers = i == 0 && _activeRenderPass.RenderTargetArraySlice >= 0 ? 1u : tex.ArrayLayers;
                fbLayers = Math.Min(fbLayers, targetLayers);
            }

            depthTarget = _activeRenderPass.DepthTarget.IsValid ? _resources.GetTexture(_activeRenderPass.DepthTarget) : null;
            depthFormat = depthTarget?.Format.VkFormat ?? VK_FORMAT_UNDEFINED;
            hasDepth = depthTarget != null;
            hasStencil = depthTarget?.Format.HasStencil == true;
            if (depthTarget != null)
            {
                if (colorCount == 0)
                {
                    sampleBits = depthTarget.SampleCountBits;
                    fbWidth = (uint)depthTarget.Desc.Width;
                    fbHeight = (uint)depthTarget.Desc.Height;
                }
                fbLayers = Math.Min(fbLayers, depthTarget.ArrayLayers);
            }
            if (fbLayers == uint.MaxValue || fbLayers == 0)
            {
                fbLayers = 1;
            }

            bool anyPendingColorClear = false;
            bool allPendingColorClear = colorCount > 0;
            for (int i = 0; i < colorCount; i++)
            {
                if (_scratchColorTargets[i].HasPendingColorClear) anyPendingColorClear = true;
                else allPendingColorClear = false;
            }
            useLoadOpClearColor = false;
            if (anyPendingColorClear)
            {
                if (!useSubresourceView && (useDynamicRendering || allPendingColorClear))
                {
                    useLoadOpClearColor = true;
                }
                else
                {
                    for (int i = 0; i < colorCount; i++) MaterializePendingClear(_scratchColorTargets[i]);
                }
            }
            useLoadOpClearDepth = depthTarget != null && depthTarget.HasPendingDepthClear;
            useLoadOpClearStencil = useLoadOpClearDepth && depthTarget!.PendingDepthClearStencil && hasStencil;

            baseRpKey = RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false, clearStencilOnLoad: false);
            baseRenderPass = 0UL;
            renderPass = 0UL;
            if (!useDynamicRendering)
            {
                // Compile graphics pipeline against the base LOAD_OP_LOAD render pass (compatible with LOAD_OP_CLEAR per Vulkan spec)
                // so LOAD_OP_CLEAR never forces duplicate graphics pipeline compilations.
                baseRenderPass = _targets.GetOrCreateRenderPass(baseRpKey);
                var rpKey = (useLoadOpClearColor || useLoadOpClearDepth)
                    ? RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: useLoadOpClearColor, clearDepthOnLoad: useLoadOpClearDepth, clearStencilOnLoad: useLoadOpClearStencil)
                    : baseRpKey;
                renderPass = (useLoadOpClearColor || useLoadOpClearDepth)
                    ? _targets.GetOrCreateRenderPass(rpKey)
                    : baseRenderPass;
            }

            vkPipeline = _pipelines.GetOrCreateCompiledGraphicsPipeline(pipeline, baseRpKey, baseRenderPass, topology, hasDepth, hasStencil, countAsDrawTimeCompile: true);

            int attachmentCount = colorCount + (depthTarget != null ? 1 : 0);
            for (int i = 0; i < colorCount; i++)
            {
                _scratchAttachmentViews[i] = i == 0 && useSubresourceView
                    ? GetOrCreateSubresourceAttachmentView(_scratchColorTargets[i], _activeRenderPass.RenderTargetArraySlice, _activeRenderPass.RenderTargetMipSlice)
                    : _scratchColorTargets[i].AttachmentView;
            }
            depthView = depthTarget != null ? depthTarget.AttachmentView : 0UL;
            if (depthTarget != null) _scratchAttachmentViews[colorCount] = depthView;

            framebuffer = 0UL;
            if (!useDynamicRendering)
            {
                framebuffer = _targets.GetOrCreateFramebuffer(baseRenderPass, _scratchAttachmentViews.AsSpan(0, attachmentCount), fbWidth, fbHeight, fbLayers);
            }

            samePassTarget = _inRenderPass && !useLoadOpClearColor && !useLoadOpClearDepth &&
                (useDynamicRendering
                    ? MatchesActiveDynamicTarget(colorCount, _scratchAttachmentViews.AsSpan(0, colorCount), depthView, sampleBits, fbWidth, fbHeight, fbLayers)
                    : (_activeRpHandle == renderPass && _activeFbHandle == framebuffer &&
                       _activeFbWidth == fbWidth && _activeFbHeight == fbHeight && _activeFbLayers == fbLayers));
        }

        int targetW = (int)Math.Max(1u, fbWidth);
        int targetH = (int)Math.Max(1u, fbHeight);
        int rawX = _activeRenderPass.ViewportX;
        int rawY = _activeRenderPass.ViewportY;
        int rawW = Math.Max(0, _activeRenderPass.ViewportWidth);
        int rawH = Math.Max(0, _activeRenderPass.ViewportHeight);
        int vpX0 = Math.Clamp(rawX, 0, targetW - 1);
        int vpY0 = Math.Clamp(rawY, 0, targetH - 1);
        int vpX1 = (int)Math.Clamp((long)rawX + rawW, vpX0 + 1L, targetW);
        int vpY1 = (int)Math.Clamp((long)rawY + rawH, vpY0 + 1L, targetH);
        int vpW = vpX1 - vpX0;
        int vpH = vpY1 - vpY0;

        // Inspect final pre-raster stage origin (Geometry -> Domain -> Vertex) for Y-flip viewport parity.
        var lastPreRaster = VulkanPipelineLibrary.GetFinalPreRasterStage(pipeline);
        VulkanShaderOrigin origin = lastPreRaster?.Origin ?? VulkanShaderOrigin.EngineSpirV;
        bool d3dViewport = origin == VulkanShaderOrigin.Direct3D && _caps.SupportsNegativeViewportHeight;
        var viewport = new VkViewport
        {
            X = vpX0,
            Y = d3dViewport ? vpY0 + vpH : vpY0,
            Width = vpW,
            Height = d3dViewport ? -vpH : vpH,
            MinDepth = 0f,
            MaxDepth = 1f
        };
        var scissor = new VkRect2D
        {
            Offset = new VkOffset2D { X = vpX0, Y = vpY0 },
            Extent = new VkExtent2D { Width = (uint)vpW, Height = (uint)vpH }
        };

        FlushPendingTransferAcquiresForBoundGeometry(useVertexBuffer, indexed);
        if (_surfaceWorkers != 0)
        {
            if (workers != 0 || !indexed || !useVertexBuffer || indirectBuffer != 0 || nonIndexedIndirectBuffer != 0 ||
                instanceCount != 1 || startInstance != 0 || baseVertex != 0 || pipeline.UsesPushDescriptorSet0 ||
                pipeline.PushConstantRanges.Length != 0 || _activeRenderPass.AppendTarget.IsValid)
                throw new InvalidOperationException("The surface recorder accepts only direct indexed surface draws.");
            PrepareSecondaryGeometry(useVertexBuffer, indexed);
        }
        if (MeasureDrawStages)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            _targetAndPipelineTicks += now - stageStart;
            stageStart = now;
        }

        bool usePushDescriptorSet0 = pipeline.UsesPushDescriptorSet0;

        // A compatible draw may change just the dynamic offsets of set zero.
        if (workers == 0 && samePassTarget &&
            _passState.ShadowBoundPipeline == vkPipeline &&
            _passState.ShadowDescriptorPipeline == vkPipeline &&
            AllPipelineSetsMatchShadow(pipeline, usePushDescriptorSet0, out int updatedOffsets))
        {
            WaitForComputeIfDrawTargetsOrStreamsInUse(colorCount, depthTarget, useVertexBuffer, indexed, indirectArgs, counterResource);
            StampDrawResourcesInActiveBatch(useVertexBuffer, indexed, indirectArgs, counterResource);
            if (updatedOffsets != 0)
            {
                BindChangedUniformOffsets(pipeline.PipelineLayout, updatedOffsets);
                if (MeasureDrawStages)
                    _descriptorResolutionTicks += System.Diagnostics.Stopwatch.GetTimestamp() - stageStart;
            }
            if (!usePushDescriptorSet0)
            {
                _descriptorSetsReused += _passState.ShadowDescriptorSetCount;
                DescriptorShadowHits += _passState.ShadowDescriptorSetCount;
            }
            for (int i = 0; i < colorCount; i++) _scratchColorTargets[i].LastUsedInBatchSeq = _batch.Sequence;
            if (depthTarget != null) depthTarget.LastUsedInBatchSeq = _batch.Sequence;
            _drawCalls++;
            _context.SubmissionJournal?.RecordDraw();
            RecordDraw(_batch.Command, pipeline, vkPipeline, topology, colorCount, hasDepth, hasStencil, sampleBits,
                viewport, scissor, _passState.ShadowDescriptorSets, _passState.ShadowDescriptorSetCount,
                _passState.ShadowDynamicOffsets, _passState.ShadowDynamicOffsetCount,
                usePushDescriptorSet0, pushWriteCount: 0,
                useVertexBuffer, indexed, count, instanceCount, startIndex, baseVertex, startInstance,
                indirectBuffer, indirectOffset, counter, counterOffset, nonIndexedIndirectBuffer,
                useShadowState: true);
            return;
        }

        bool allowPerSetReuse = workers == 0 && samePassTarget && !usePushDescriptorSet0;
        ulong unpackedBufferGenBefore = _unpackedBufferGen;
        _descriptors.ClearScratch();
        int dynamicOffsetCount = 0;
        int descriptorSetCount;
        int pushWriteCount = 0;
        bool reusedAnySet = false;
        if (usePushDescriptorSet0)
        {
            ResolvePushDescriptorSet0(
                pipeline.SetsByIndex[0]!,
                pipeline.EntriesPerSet[0],
                isCompute: false,
                _descriptors.ScratchSampledTextures,
                _descriptors.ScratchStorageTextures,
                out pushWriteCount,
                out _);
            descriptorSetCount = 1;
        }
        else
        {
            descriptorSetCount = ResolveAndWriteDescriptorSets(
                pipeline.SetLayouts,
                pipeline.SetsByIndex,
                pipeline.EntriesPerSet,
                pipeline.RequiredCountsPerSet,
                pipeline.SetUsesUpdateAfterBind,
                pipeline.SetHasRuntimeArray,
                pipeline.PersistentBindlessSets,
                isCompute: false,
                asyncComputeSets: null,
                ref _descriptors.ScratchDescriptorSets,
                ref _descriptors.ScratchDynamicOffsets,
                out dynamicOffsetCount,
                _descriptors.ScratchSampledTextures,
                _descriptors.ScratchStorageTextures,
                allowPerSetReuse,
                out reusedAnySet);
        }

        bool needsTransitions = useLoadOpClearColor || useLoadOpClearDepth ||
            HasDescriptorTextureTransitionOrClear(_descriptors.ScratchSampledTextures, _descriptors.ScratchStorageTextures);
        if (!needsTransitions)
        {
            for (int i = 0; i < colorCount; i++)
            {
                if (_scratchColorTargets[i].CurrentLayout != VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL) { needsTransitions = true; break; }
            }
        }
        if (!needsTransitions && depthTarget != null && depthTarget.CurrentLayout != VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL)
        {
            needsTransitions = true;
        }

        bool bufferGenInvalidatedReusedSet = false;
        if (reusedAnySet && _unpackedBufferGen != unpackedBufferGenBefore)
        {
            for (int i = 0; i < descriptorSetCount; i++)
            {
                if (_scratchReusedSets[i] &&
                    (GetSetGeneration(i) != _passState.ShadowSetGenerations[i] ||
                     (_descriptors.ScratchSetUnpackedFallbackMask[i] & UnpackedFallbackBuffer) != 0))
                {
                    bufferGenInvalidatedReusedSet = true;
                    break;
                }
            }
        }
        if (reusedAnySet && (needsTransitions || bufferGenInvalidatedReusedSet))
        {
            _descriptors.ClearScratch();
            descriptorSetCount = ResolveAndWriteDescriptorSets(
                pipeline.SetLayouts,
                pipeline.SetsByIndex,
                pipeline.EntriesPerSet,
                pipeline.RequiredCountsPerSet,
                pipeline.SetUsesUpdateAfterBind,
                pipeline.SetHasRuntimeArray,
                pipeline.PersistentBindlessSets,
                isCompute: false,
                asyncComputeSets: null,
                ref _descriptors.ScratchDescriptorSets,
                ref _descriptors.ScratchDynamicOffsets,
                out dynamicOffsetCount,
                _descriptors.ScratchSampledTextures,
                _descriptors.ScratchStorageTextures,
                allowPerSetReuse: false,
                out _);
        }

        if (MeasureDrawStages)
            _descriptorResolutionTicks += System.Diagnostics.Stopwatch.GetTimestamp() - stageStart;
        // Synchronize against pending async compute only when this draw actually references a resource in flight on compute.
        WaitForComputeIfDrawResourcesInUse(colorCount, depthTarget, useVertexBuffer, indexed, indirectArgs, counterResource);

        for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchSampledTextures[i]);
        for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchStorageTextures[i]);

        nint cmd = EnsureBatchRecording();
        CommitResolvedDescriptorUses(_batch.Sequence, computeSequence: 0);
        if (workers != 0) PrepareSecondaryGeometry(useVertexBuffer, indexed);
        StampDrawResourcesInActiveBatch(useVertexBuffer, indexed, indirectArgs, counterResource);
        bool canCoalesce = workers == 0 && _inRenderPass && samePassTarget && !needsTransitions;

        if (!canCoalesce)
        {
            EndActiveRenderPass();

            bool useSync2 = _context.UsesSynchronization2;
            int barrierCount = 0;
            uint unionSrcStage = 0u;
            uint unionDstStage = 0u;
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                if (st.CurrentLayout != targetLayout)
                {
                    if (useSync2) _barriers.Append2(st, st.Format.AspectMask, targetLayout, ref barrierCount);
                    else _barriers.Append(st, st.Format.AspectMask, targetLayout, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
            }
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.CurrentLayout != VK_IMAGE_LAYOUT_GENERAL)
                {
                    if (useSync2) _barriers.Append2(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount);
                    else _barriers.Append(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
            }
            for (int i = 0; i < colorCount; i++)
            {
                var ct = _scratchColorTargets[i];
                // Dynamic rendering has no external subpass dependency for LOAD after STORE.
                if (useDynamicRendering || ct.CurrentLayout != VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL)
                {
                    if (useSync2) _barriers.Append2(ct, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, ref barrierCount, synchronizeAccess: useDynamicRendering);
                    else _barriers.Append(ct, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, ref barrierCount, ref unionSrcStage, ref unionDstStage, synchronizeAccess: useDynamicRendering);
                }
                ct.LastUsedInBatchSeq = _batch.Sequence;
            }
            if (depthTarget != null)
            {
                if (useDynamicRendering || depthTarget.CurrentLayout != VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL)
                {
                    if (useSync2) _barriers.Append2(depthTarget, depthTarget.Format.AspectMask, VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, ref barrierCount, synchronizeAccess: useDynamicRendering);
                    else _barriers.Append(depthTarget, depthTarget.Format.AspectMask, VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, ref barrierCount, ref unionSrcStage, ref unionDstStage, synchronizeAccess: useDynamicRendering);
                }
                depthTarget.LastUsedInBatchSeq = _batch.Sequence;
            }
            if (barrierCount > 0)
            {
                if (useSync2) _barriers.Flush2(cmd, barrierCount);
                else _barriers.Flush(cmd, barrierCount, unionSrcStage, unionDstStage);
            }

            if (useDynamicRendering)
            {
                VkRenderingAttachmentInfo* colorAttachments = stackalloc VkRenderingAttachmentInfo[Math.Max(1, colorCount)];
                for (int i = 0; i < colorCount; i++)
                {
                    var ct = _scratchColorTargets[i];
                    bool clearThis = useLoadOpClearColor && ct.HasPendingColorClear;
                    VkClearValue clearVal = default;
                    if (clearThis)
                    {
                        var c = ct.PendingColorClearValue;
                        clearVal = new VkClearValue
                        {
                            Color = new VkClearColorValue { Float0 = c.X, Float1 = c.Y, Float2 = c.Z, Float3 = c.W }
                        };
                        ct.HasPendingColorClear = false;
                        if (!ct.HasPendingDepthClear) _texturesWithPendingClear.Remove(ct);
                    }
                    colorAttachments[i] = new VkRenderingAttachmentInfo
                    {
                        SType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                        ImageView = _scratchAttachmentViews[i],
                        ImageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                        ResolveMode = VK_RESOLVE_MODE_NONE,
                        LoadOp = clearThis ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                        StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                        ClearValue = clearVal
                    };
                }

                VkRenderingAttachmentInfo depthAttachment = default;
                VkRenderingAttachmentInfo stencilAttachment = default;
                if (depthTarget != null)
                {
                    VkClearValue depthClearVal = default;
                    if (useLoadOpClearDepth)
                    {
                        depthClearVal = new VkClearValue
                        {
                            DepthStencil = new VkClearDepthStencilValue { Depth = depthTarget.PendingDepthClearValue, Stencil = 0u }
                        };
                        depthTarget.HasPendingDepthClear = false;
                        if (!depthTarget.HasPendingColorClear) _texturesWithPendingClear.Remove(depthTarget);
                    }
                    depthAttachment = new VkRenderingAttachmentInfo
                    {
                        SType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                        ImageView = depthView,
                        ImageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                        ResolveMode = VK_RESOLVE_MODE_NONE,
                        LoadOp = useLoadOpClearDepth ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                        StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                        ClearValue = depthClearVal
                    };
                    if (hasStencil)
                    {
                        stencilAttachment = new VkRenderingAttachmentInfo
                        {
                            SType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                            ImageView = depthView,
                            ImageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                            ResolveMode = VK_RESOLVE_MODE_NONE,
                            LoadOp = useLoadOpClearStencil ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                            StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                            ClearValue = depthClearVal
                        };
                    }
                }

                var renderingInfo = new VkRenderingInfo
                {
                    SType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                    Flags = workers == 0 && _surfaceWorkers == 0 ? 0u : VK_RENDERING_CONTENTS_SECONDARY_COMMAND_BUFFERS_BIT,
                    RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = fbWidth, Height = fbHeight } },
                    LayerCount = Math.Max(1u, fbLayers),
                    ViewMask = 0u,
                    ColorAttachmentCount = (uint)colorCount,
                    PColorAttachments = colorCount > 0 ? colorAttachments : null,
                    PDepthAttachment = depthTarget != null ? &depthAttachment : null,
                    PStencilAttachment = depthTarget != null && hasStencil ? &stencilAttachment : null
                };
                _dev.CmdBeginRendering(cmd, &renderingInfo);
                _renderPassesBegun++;
                _context.SubmissionJournal?.RecordPass();
                if (workers == 0)
                {
                    _inRenderPass = true;
                    _inDynamicRendering = true;
                    _activeDynamicColorCount = colorCount;
                    for (int i = 0; i < colorCount; i++) _activeDynamicColorViews[i] = _scratchAttachmentViews[i];
                    _activeDynamicDepthView = depthView;
                    _activeDynamicSampleBits = sampleBits;
                    _activeFbWidth = fbWidth;
                    _activeFbHeight = fbHeight;
                    _activeFbLayers = fbLayers;
                    if (reusedActivePassSnapshot)
                    {
                        colorCount = _activeRenderPass.CopyColorTargets(colorHandles);
                    }
                    _passState.CaptureActiveTargets(
                        colorCount, colorHandles, _scratchColorTargets, colorFormats, _scratchAttachmentViews,
                        _activeRenderPass.DepthTarget, depthTarget, depthFormat, depthView,
                        _activeRenderPass.RenderTargetArraySlice, _activeRenderPass.RenderTargetMipSlice,
                        baseRpKey, baseRenderPass, renderPass, framebuffer,
                        sampleBits, fbWidth, fbHeight, fbLayers, hasDepth, hasStencil);
                    _passState.CacheCompiledPipeline(pipeline, topology, vkPipeline);
                }
            }
            else
            {
                int attachmentCount = colorCount + (depthTarget != null ? 1 : 0);
                VkClearValue* clearValues = stackalloc VkClearValue[Math.Max(1, attachmentCount)];
                uint clearValueCount = 0u;
                if (useLoadOpClearColor || useLoadOpClearDepth)
                {
                    clearValueCount = (uint)attachmentCount;
                    for (int i = 0; i < colorCount; i++)
                    {
                        var ct = _scratchColorTargets[i];
                        if (useLoadOpClearColor)
                        {
                            var c = ct.PendingColorClearValue;
                            clearValues[i] = new VkClearValue
                            {
                                Color = new VkClearColorValue { Float0 = c.X, Float1 = c.Y, Float2 = c.Z, Float3 = c.W }
                            };
                            ct.HasPendingColorClear = false;
                            if (!ct.HasPendingDepthClear) _texturesWithPendingClear.Remove(ct);
                        }
                        else
                        {
                            clearValues[i] = default;
                        }
                    }
                    if (depthTarget != null)
                    {
                        if (useLoadOpClearDepth)
                        {
                            clearValues[colorCount] = new VkClearValue
                            {
                                DepthStencil = new VkClearDepthStencilValue { Depth = depthTarget.PendingDepthClearValue, Stencil = 0u }
                            };
                            depthTarget.HasPendingDepthClear = false;
                            if (!depthTarget.HasPendingColorClear) _texturesWithPendingClear.Remove(depthTarget);
                        }
                        else
                        {
                            clearValues[colorCount] = default;
                        }
                    }
                }

                var beginInfo = new VkRenderPassBeginInfo
                {
                    SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                    RenderPass = renderPass,
                    Framebuffer = framebuffer,
                    RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = fbWidth, Height = fbHeight } },
                    ClearValueCount = clearValueCount,
                    PClearValues = clearValueCount > 0 ? clearValues : null
                };
                _dev.CmdBeginRenderPass(cmd, &beginInfo, workers == 0 && _surfaceWorkers == 0 ? VK_SUBPASS_CONTENTS_INLINE : VK_SUBPASS_CONTENTS_SECONDARY_COMMAND_BUFFERS);
                _renderPassesBegun++;
                _context.SubmissionJournal?.RecordPass();
                if (workers == 0)
                {
                    _inRenderPass = true;
                    _inDynamicRendering = false;
                    _activeRpHandle = baseRenderPass;
                    _activeFbHandle = framebuffer;
                    _activeFbWidth = fbWidth;
                    _activeFbHeight = fbHeight;
                    _activeFbLayers = fbLayers;
                    if (reusedActivePassSnapshot)
                    {
                        colorCount = _activeRenderPass.CopyColorTargets(colorHandles);
                    }
                    _passState.CaptureActiveTargets(
                        colorCount, colorHandles, _scratchColorTargets, colorFormats, _scratchAttachmentViews,
                        _activeRenderPass.DepthTarget, depthTarget, depthFormat, depthView,
                        _activeRenderPass.RenderTargetArraySlice, _activeRenderPass.RenderTargetMipSlice,
                        baseRpKey, baseRenderPass, renderPass, framebuffer,
                        sampleBits, fbWidth, fbHeight, fbLayers, hasDepth, hasStencil);
                    _passState.CacheCompiledPipeline(pipeline, topology, vkPipeline);
                }
            }
        }
        else
        {
            for (int i = 0; i < colorCount; i++) _scratchColorTargets[i].LastUsedInBatchSeq = _batch.Sequence;
            if (depthTarget != null) depthTarget.LastUsedInBatchSeq = _batch.Sequence;
        }

        if (workers == 0)
        {
            try
            {
                RecordDraw(cmd, pipeline, vkPipeline, topology, colorCount, hasDepth, hasStencil, sampleBits,
                    viewport, scissor, _descriptors.ScratchDescriptorSets, descriptorSetCount,
                    _descriptors.ScratchDynamicOffsets, dynamicOffsetCount,
                    usePushDescriptorSet0, pushWriteCount,
                    useVertexBuffer, indexed,
                    count, instanceCount, startIndex, baseVertex, startInstance, indirectBuffer, indirectOffset,
                    counter, counterOffset, nonIndexedIndirectBuffer, useShadowState: true);
                CacheResolvedSetStates(pipeline, descriptorSetCount);
                _passState.ShadowDescriptorPipeline = vkPipeline;
            }
            catch
            {
                // A native bind may precede a failure resolving the geometry.
                // Never reuse its handles with the preceding shader's sources.
                _passState.InvalidateDescriptorBindings();
                _shadowDescriptorSources = [];
                throw;
            }
            _drawCalls++;
            _context.SubmissionJournal?.RecordDraw();
        }
        else
        {
            _drawCalls++;
            _context.SubmissionJournal?.RecordDraw();
            uint stencilFormat = hasStencil ? depthFormat : VK_FORMAT_UNDEFINED;
            try
            {
                RecordParallel(cmd, workers, pipeline, vkPipeline, topology, colorCount, colorFormats[..colorCount],
                    depthFormat, stencilFormat, hasDepth, hasStencil, sampleBits, useDynamicRendering,
                    viewport, scissor, _descriptors.ScratchDescriptorSets, descriptorSetCount,
                    _descriptors.ScratchDynamicOffsets, dynamicOffsetCount,
                    usePushDescriptorSet0, pushWriteCount,
                    renderPass, framebuffer, count, indirectBuffer, indirectOffset);
                // Each secondary starts with unbound state. Account for them on the
                // recording thread after all workers have finished.
                DynamicOffsetsBound += (long)dynamicOffsetCount * workers;
                _graphicsPipelineBinds += workers;
                PushDescriptorWrites += (long)pushWriteCount * workers;
            }
            finally
            {
                if (useDynamicRendering) _dev.CmdEndRendering(cmd);
                else _dev.CmdEndRenderPass(cmd);
            }
        }
    }

    private bool AllPipelineSetsMatchShadow(VkGraphicsPipelineResource pipeline, bool pushSet, out int updatedOffsets)
    {
        updatedOffsets = 0;
        int setCount = pipeline.SetLayouts.Length;
        if (_passState.ShadowDescriptorSetCount != setCount || !ReferenceEquals(_shadowDescriptorSources, pipeline.SetsByIndex))
        {
            return false;
        }
        // Check the other sets before resolving offsets. The slow path still owns
        // layout changes, static bindings, runtime arrays and backing changes.
        for (int i = setCount - 1; i >= 0; i--)
        {
            if (!_passState.CanReuseSetState(i, pipeline.SetLayouts[i], GetSetGeneration(i),
                _unpackedBufferGen, _unpackedTextureGen, _unpackedSamplerGen, _batch.Sequence))
            {
                if (i != 0 || pushSet || _passState.ShadowDescriptorPipelineLayout != pipeline.PipelineLayout ||
                    pipeline.SetHasRuntimeArray[0] || pipeline.RequiredCountsPerSet[0].UniformBuffers != 0 ||
                    pipeline.SetsByIndex[0] is not { } set ||
                    !TryReuseDynamicUniformSet(set, pipeline.SetLayouts[0], _descriptors.ScratchDynamicOffsets))
                    return false;
                updatedOffsets = _passState.ShadowSetDynamicOffsetCounts[0];
            }
        }
        return true;
    }

    private void BindChangedUniformOffsets(ulong layout, int count)
    {
        var offsets = _descriptors.ScratchDynamicOffsets.AsSpan(0, count);
        var previous = _passState.ShadowDynamicOffsets.AsSpan(0, count);
        if (!offsets.SequenceEqual(previous))
        {
            if (_surfaceWorkers == 0)
            {
                ulong set = _passState.ShadowDescriptorSets[0];
                fixed (uint* dynamicOffsets = offsets)
                    _dev.CmdBindDescriptorSets(_batch.Command, VK_PIPELINE_BIND_POINT_GRAPHICS, layout,
                        0, 1, &set, (uint)count, dynamicOffsets);
                DynamicOffsetsBound += count;
            }
            offsets.CopyTo(previous);
        }
        _passState.ShadowSetGenerations[0] = _setGenerations[0];
        DynamicOffsetReuses++;
        _directOffsetDraws++;
    }

    private void CacheResolvedSetStates(VkGraphicsPipelineResource pipeline, int descriptorSetCount)
    {
        _shadowDescriptorSources = pipeline.SetsByIndex;
        for (int i = 0; i < descriptorSetCount; i++)
        {
            _passState.CacheSetState(
                i,
                pipeline.SetLayouts[i],
                _descriptors.ScratchDescriptorSets[i],
                GetSetGeneration(i),
                _unpackedBufferGen,
                _unpackedTextureGen,
                _unpackedSamplerGen,
                _descriptors.ScratchSetUnpackedFallbackMask[i],
                _batch.Sequence,
                _descriptors.ScratchSetDynamicOffsetStarts[i],
                _descriptors.ScratchSetDynamicOffsetCounts[i]);
        }
        _passState.TrimSetStateCount(descriptorSetCount);
    }

    private static bool HasDescriptorTextureTransitionOrClear(List<VkTextureResource> sampled, List<VkTextureResource> storage)
    {
        for (int i = 0; i < sampled.Count; i++)
        {
            var st = sampled[i];
            if (st.HasPendingColorClear || st.HasPendingDepthClear)
            {
                return true;
            }
            uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            if (st.CurrentLayout != targetLayout)
            {
                return true;
            }
        }
        for (int i = 0; i < storage.Count; i++)
        {
            var st = storage[i];
            if (st.HasPendingColorClear || st.HasPendingDepthClear || st.CurrentLayout != VK_IMAGE_LAYOUT_GENERAL)
            {
                return true;
            }
        }
        return false;
    }

    private void WaitForComputeIfDrawTargetsOrStreamsInUse(
        int colorCount,
        VkTextureResource? depthTarget,
        bool useVertexBuffer,
        bool indexed,
        IndirectBuffer? indirectArgs,
        VkComputeBufferResource? counterResource)
    {
        ulong pendingCompute = _compute.PendingBufferSequence;
        if (pendingCompute == 0)
        {
            return;
        }
        const ulong drawSyncStages =
            VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT |
            VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT |
            VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT |
            VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT |
            VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT;
        if (indirectArgs != null && indirectArgs.IsUsedByCompute(pendingCompute) ||
            counterResource != null && counterResource.IsUsedByCompute(pendingCompute))
        {
            SynchronizeGraphicsWithPendingCompute(drawSyncStages);
            return;
        }
        if (_activeRenderPass.AppendTarget.IsValid &&
            _resources.AppendBuffers.TryGetValue(_activeRenderPass.AppendTarget.Id, out var append) &&
            append.IsUsedByCompute(pendingCompute))
        {
            SynchronizeGraphicsWithPendingCompute(drawSyncStages);
            return;
        }
        for (int i = 0; i < colorCount; i++)
        {
            if (_scratchColorTargets[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(drawSyncStages);
                return;
            }
        }
        if (depthTarget != null && depthTarget.IsUsedByCompute(pendingCompute))
        {
            SynchronizeGraphicsWithPendingCompute(drawSyncStages);
            return;
        }
        if (useVertexBuffer)
        {
            for (int i = 0; i < _boundVertexStreamCount; i++)
            {
                if (_boundVertexStreams[i].Buffer is { } vb && IsBufferUsedByCompute(vb, pendingCompute))
                {
                    SynchronizeGraphicsWithPendingCompute(drawSyncStages);
                    return;
                }
            }
        }
        if (indexed && _boundIndexBuffer != null && IsBufferUsedByCompute(_boundIndexBuffer, pendingCompute))
        {
            SynchronizeGraphicsWithPendingCompute(drawSyncStages);
        }
    }

    private void WaitForComputeIfDrawResourcesInUse(
        int colorCount,
        VkTextureResource? depthTarget,
        bool useVertexBuffer,
        bool indexed,
        IndirectBuffer? indirectArgs,
        VkComputeBufferResource? counterResource)
    {
        ulong pendingCompute = _compute.PendingBufferSequence;
        if (pendingCompute == 0)
        {
            return;
        }
        const ulong shaderSyncStages =
            VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT |
            VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT;
        for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
        {
            if (_descriptors.ScratchSampledTextures[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(shaderSyncStages);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
        {
            if (_descriptors.ScratchStorageTextures[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(shaderSyncStages);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchComputeBuffers.Count; i++)
        {
            if (_descriptors.ScratchComputeBuffers[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(shaderSyncStages);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchAppendBuffers.Count; i++)
        {
            if (_descriptors.ScratchAppendBuffers[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(shaderSyncStages);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchIndirectBuffers.Count; i++)
        {
            if (_descriptors.ScratchIndirectBuffers[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(shaderSyncStages);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchBuffers.Count; i++)
        {
            var (buf, backing) = _descriptors.ScratchBuffers[i];
            if (buf.IsReadByCompute(backing, pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(shaderSyncStages);
                return;
            }
        }
        WaitForComputeIfDrawTargetsOrStreamsInUse(colorCount, depthTarget, useVertexBuffer, indexed, indirectArgs, counterResource);
    }

    private void RecordParallel(
        nint primary,
        int workers,
        VkGraphicsPipelineResource pipeline,
        ulong vkPipeline,
        PreviewPrimitiveTopology topology,
        int colorCount,
        ReadOnlySpan<uint> colorFormats,
        uint depthFormat,
        uint stencilFormat,
        bool hasDepth,
        bool hasStencil,
        uint sampleBits,
        bool useDynamicRendering,
        VkViewport viewport,
        VkRect2D scissor,
        ulong[] descriptorSets,
        int descriptorSetCount,
        uint[] dynamicOffsets,
        int dynamicOffsetCount,
        bool usePushDescriptorSet0,
        int pushWriteCount,
        ulong renderPass,
        ulong framebuffer,
        int count,
        ulong indirectBuffer,
        ulong indirectOffset)
    {
        var recorders = GetRecorders(workers);
        if (useDynamicRendering && colorCount > 0)
        {
            if (_secondaryColorFormats.Length < colorCount) _secondaryColorFormats = new uint[colorCount];
            colorFormats.CopyTo(_secondaryColorFormats);
        }
        uint limit = VulkanIndirectRecordingPlan.ReadsDrawIndex(pipeline.Stages)
            ? 1u : Capabilities.MaxMultiDrawIndirectCount;
        var plan = new VulkanIndirectRecordingPlan(count, workers, limit);
        int dop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            WorkloadPriority.High,
            workers);
        // Each pool has one writer. Replay in slice order even when workers finish out of order.
        System.Threading.Tasks.Parallel.For(
            0,
            workers,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = dop },
            i =>
            {
                int firstCall = plan.FirstCall(i);
                int endCall = plan.FirstCall(i + 1);
                var lane = recorders[i];
                if (useDynamicRendering)
                {
                    lane.BeginDynamicRendering(_secondaryColorFormats.AsSpan(0, colorCount), depthFormat, stencilFormat, sampleBits);
                }
                else
                {
                    lane.Begin(renderPass, framebuffer);
                }
                RecordDraw(lane.Command, pipeline, vkPipeline, topology, colorCount, hasDepth, hasStencil, sampleBits,
                    viewport, scissor, descriptorSets, descriptorSetCount,
                    dynamicOffsets, dynamicOffsetCount, usePushDescriptorSet0, pushWriteCount, true, true,
                    plan.CommandCount(firstCall), 1, 0, 0, 0, indirectBuffer,
                    indirectOffset + (ulong)plan.FirstCommand(firstCall) * IndirectStride, 0, 0, 0, useShadowState: false);
                for (int call = firstCall + 1; call < endCall; call++)
                    _dev.CmdDrawIndexedIndirect(lane.Command, indirectBuffer,
                        indirectOffset + (ulong)plan.FirstCommand(call) * IndirectStride,
                        (uint)plan.CommandCount(call), IndirectStride);
                lane.End();
            });
        ExecuteSecondaries(primary, recorders, workers);
        NativeIndexedIndirectCalls += plan.NativeCalls;
        _multiDrawIndirectCalls += plan.MultiDrawCalls;
    }

    private void RecordExtendedDynamicStates(
        nint cmd,
        VkGraphicsPipelineResource pipeline,
        PreviewPrimitiveTopology topology,
        int colorCount,
        bool hasDepth,
        bool hasStencil,
        uint sampleBits,
        bool useShadowState)
    {
        if (useShadowState &&
            ReferenceEquals(_passState.ShadowEdsPipeline, pipeline) &&
            _passState.ShadowEdsTopology == topology &&
            _passState.ShadowEdsHasDepth == hasDepth &&
            _passState.ShadowEdsHasStencil == hasStencil)
        {
            return;
        }

        var state = pipeline.Desc.State;

        if (_pipelines.UsesEds1)
        {
            uint cullMode = MapCullMode(state.Cull);
            if (!useShadowState || !_passState.HasShadowCullMode || _passState.ShadowCullMode != cullMode)
            {
                _dev.CmdSetCullMode(cmd, cullMode);
                if (useShadowState) { _passState.ShadowCullMode = cullMode; _passState.HasShadowCullMode = true; }
            }

            uint frontFace = (pipeline.Desc.FrontCounterClockwise != VulkanPipelineLibrary.ShouldInvertFrontFaceWinding(pipeline, _caps))
                ? VK_FRONT_FACE_COUNTER_CLOCKWISE
                : VK_FRONT_FACE_CLOCKWISE;
            if (!useShadowState || !_passState.HasShadowFrontFace || _passState.ShadowFrontFace != frontFace)
            {
                _dev.CmdSetFrontFace(cmd, frontFace);
                if (useShadowState) { _passState.ShadowFrontFace = frontFace; _passState.HasShadowFrontFace = true; }
            }

            uint vkTopology = MapTopology(topology);
            if (!useShadowState || !_passState.HasShadowPrimitiveTopology || _passState.ShadowPrimitiveTopology != vkTopology)
            {
                _dev.CmdSetPrimitiveTopology(cmd, vkTopology);
                if (useShadowState) { _passState.ShadowPrimitiveTopology = vkTopology; _passState.HasShadowPrimitiveTopology = true; }
            }

            uint depthTestEnable = (hasDepth && (state.ZWrite || state.ZTest != ShaderPreviewDepth.Off)) ? VK_TRUE : VK_FALSE;
            if (!useShadowState || !_passState.HasShadowDepthTestEnable || _passState.ShadowDepthTestEnable != depthTestEnable)
            {
                _dev.CmdSetDepthTestEnable(cmd, depthTestEnable);
                if (useShadowState) { _passState.ShadowDepthTestEnable = depthTestEnable; _passState.HasShadowDepthTestEnable = true; }
            }

            uint depthWriteEnable = (hasDepth && state.ZWrite) ? VK_TRUE : VK_FALSE;
            if (!useShadowState || !_passState.HasShadowDepthWriteEnable || _passState.ShadowDepthWriteEnable != depthWriteEnable)
            {
                _dev.CmdSetDepthWriteEnable(cmd, depthWriteEnable);
                if (useShadowState) { _passState.ShadowDepthWriteEnable = depthWriteEnable; _passState.HasShadowDepthWriteEnable = true; }
            }

            uint depthCompareOp = MapCompareOp(state.ZTest);
            if (!useShadowState || !_passState.HasShadowDepthCompareOp || _passState.ShadowDepthCompareOp != depthCompareOp)
            {
                _dev.CmdSetDepthCompareOp(cmd, depthCompareOp);
                if (useShadowState) { _passState.ShadowDepthCompareOp = depthCompareOp; _passState.HasShadowDepthCompareOp = true; }
            }

            bool stencilEnabled = hasDepth && hasStencil && state.Stencil != null;
            uint stencilTestEnable = stencilEnabled ? VK_TRUE : VK_FALSE;
            if (!useShadowState || !_passState.HasShadowStencilTestEnable || _passState.ShadowStencilTestEnable != stencilTestEnable)
            {
                _dev.CmdSetStencilTestEnable(cmd, stencilTestEnable);
                if (useShadowState) { _passState.ShadowStencilTestEnable = stencilTestEnable; _passState.HasShadowStencilTestEnable = true; }
            }

            uint fFail = stencilEnabled ? MapStencilOp(state.Stencil!.Front.Fail) : VK_STENCIL_OP_KEEP;
            uint fPass = stencilEnabled ? MapStencilOp(state.Stencil!.Front.Pass) : VK_STENCIL_OP_KEEP;
            uint fDFail = stencilEnabled ? MapStencilOp(state.Stencil!.Front.DepthFail) : VK_STENCIL_OP_KEEP;
            uint fCmp = stencilEnabled ? MapCompareOp(state.Stencil!.Front.Function) : VK_COMPARE_OP_ALWAYS;
            uint bFail = stencilEnabled ? MapStencilOp(state.Stencil!.Back.Fail) : VK_STENCIL_OP_KEEP;
            uint bPass = stencilEnabled ? MapStencilOp(state.Stencil!.Back.Pass) : VK_STENCIL_OP_KEEP;
            uint bDFail = stencilEnabled ? MapStencilOp(state.Stencil!.Back.DepthFail) : VK_STENCIL_OP_KEEP;
            uint bCmp = stencilEnabled ? MapCompareOp(state.Stencil!.Back.Function) : VK_COMPARE_OP_ALWAYS;

            bool frontChanged = !useShadowState || !_passState.HasShadowStencilOpFront ||
                _passState.ShadowStencilFrontFail != fFail || _passState.ShadowStencilFrontPass != fPass ||
                _passState.ShadowStencilFrontDepthFail != fDFail || _passState.ShadowStencilFrontCompare != fCmp;
            bool backChanged = !useShadowState || !_passState.HasShadowStencilOpBack ||
                _passState.ShadowStencilBackFail != bFail || _passState.ShadowStencilBackPass != bPass ||
                _passState.ShadowStencilBackDepthFail != bDFail || _passState.ShadowStencilBackCompare != bCmp;

            if (frontChanged && backChanged && fFail == bFail && fPass == bPass && fDFail == bDFail && fCmp == bCmp)
            {
                _dev.CmdSetStencilOp(cmd, VK_STENCIL_FACE_FRONT_AND_BACK, fFail, fPass, fDFail, fCmp);
                if (useShadowState)
                {
                    _passState.ShadowStencilFrontFail = fFail; _passState.ShadowStencilFrontPass = fPass;
                    _passState.ShadowStencilFrontDepthFail = fDFail; _passState.ShadowStencilFrontCompare = fCmp;
                    _passState.HasShadowStencilOpFront = true;
                    _passState.ShadowStencilBackFail = bFail; _passState.ShadowStencilBackPass = bPass;
                    _passState.ShadowStencilBackDepthFail = bDFail; _passState.ShadowStencilBackCompare = bCmp;
                    _passState.HasShadowStencilOpBack = true;
                }
            }
            else
            {
                if (frontChanged)
                {
                    _dev.CmdSetStencilOp(cmd, VK_STENCIL_FACE_FRONT_BIT, fFail, fPass, fDFail, fCmp);
                    if (useShadowState)
                    {
                        _passState.ShadowStencilFrontFail = fFail; _passState.ShadowStencilFrontPass = fPass;
                        _passState.ShadowStencilFrontDepthFail = fDFail; _passState.ShadowStencilFrontCompare = fCmp;
                        _passState.HasShadowStencilOpFront = true;
                    }
                }
                if (backChanged)
                {
                    _dev.CmdSetStencilOp(cmd, VK_STENCIL_FACE_BACK_BIT, bFail, bPass, bDFail, bCmp);
                    if (useShadowState)
                    {
                        _passState.ShadowStencilBackFail = bFail; _passState.ShadowStencilBackPass = bPass;
                        _passState.ShadowStencilBackDepthFail = bDFail; _passState.ShadowStencilBackCompare = bCmp;
                        _passState.HasShadowStencilOpBack = true;
                    }
                }
            }
        }

        if (_pipelines.UsesEds2)
        {
            uint depthBiasEnable = (state.OffsetFactor != 0f || state.OffsetUnits != 0) ? VK_TRUE : VK_FALSE;
            if (!useShadowState || !_passState.HasShadowDepthBiasEnable || _passState.ShadowDepthBiasEnable != depthBiasEnable)
            {
                _dev.CmdSetDepthBiasEnable(cmd, depthBiasEnable);
                if (useShadowState) { _passState.ShadowDepthBiasEnable = depthBiasEnable; _passState.HasShadowDepthBiasEnable = true; }
            }
            if (!useShadowState || !_passState.HasShadowPrimitiveRestartEnable || _passState.ShadowPrimitiveRestartEnable != VK_FALSE)
            {
                _dev.CmdSetPrimitiveRestartEnable(cmd, VK_FALSE);
                if (useShadowState) { _passState.ShadowPrimitiveRestartEnable = VK_FALSE; _passState.HasShadowPrimitiveRestartEnable = true; }
            }
            if (!useShadowState || !_passState.HasShadowRasterizerDiscardEnable || _passState.ShadowRasterizerDiscardEnable != VK_FALSE)
            {
                _dev.CmdSetRasterizerDiscardEnable(cmd, VK_FALSE);
                if (useShadowState) { _passState.ShadowRasterizerDiscardEnable = VK_FALSE; _passState.HasShadowRasterizerDiscardEnable = true; }
            }
        }

        if (_pipelines.UsesEds3PolygonMode)
        {
            if (!useShadowState || !_passState.HasShadowPolygonMode || _passState.ShadowPolygonMode != VK_POLYGON_MODE_FILL)
            {
                _dev.CmdSetPolygonModeEXT(cmd, VK_POLYGON_MODE_FILL);
                if (useShadowState) { _passState.ShadowPolygonMode = VK_POLYGON_MODE_FILL; _passState.HasShadowPolygonMode = true; }
            }
        }

        if (_pipelines.UsesEds3DepthClampEnable)
        {
            uint depthClampEnable = (!state.ZClip && _caps.SupportsDepthClamp) ? VK_TRUE : VK_FALSE;
            if (!useShadowState || !_passState.HasShadowDepthClampEnable || _passState.ShadowDepthClampEnable != depthClampEnable)
            {
                _dev.CmdSetDepthClampEnableEXT(cmd, depthClampEnable);
                if (useShadowState) { _passState.ShadowDepthClampEnable = depthClampEnable; _passState.HasShadowDepthClampEnable = true; }
            }
        }

        if (_pipelines.UsesEds3AlphaToCoverageEnable)
        {
            uint a2c = (state.AlphaToMask && sampleBits > VK_SAMPLE_COUNT_1_BIT && colorCount > 0) ? VK_TRUE : VK_FALSE;
            if (!useShadowState || !_passState.HasShadowAlphaToCoverageEnable || _passState.ShadowAlphaToCoverageEnable != a2c)
            {
                _dev.CmdSetAlphaToCoverageEnableEXT(cmd, a2c);
                if (useShadowState) { _passState.ShadowAlphaToCoverageEnable = a2c; _passState.HasShadowAlphaToCoverageEnable = true; }
            }
        }

        if (colorCount > 0 && (_pipelines.UsesEds3ColorBlendEnable || _pipelines.UsesEds3ColorBlendEquation || _pipelines.UsesEds3ColorWriteMask))
        {
            uint* blendEnables = stackalloc uint[8];
            VkColorBlendEquationEXT* blendEquations = stackalloc VkColorBlendEquationEXT[8];
            uint* writeMasks = stackalloc uint[8];
            var perRtBlends = pipeline.Desc.ColorTargetBlends ?? state.ColorTargetBlends;

            bool enablesChanged = !useShadowState || _passState.ShadowColorBlendEnableCount != colorCount;
            bool eqsChanged = !useShadowState || _passState.ShadowColorBlendEquationCount != colorCount;
            bool masksChanged = !useShadowState || _passState.ShadowColorWriteMaskCount != colorCount;

            for (int i = 0; i < colorCount; i++)
            {
                VkPipelineColorBlendAttachmentState att;
                if (!_caps.SupportsIndependentBlend && i > 0)
                {
                    blendEnables[i] = blendEnables[0];
                    blendEquations[i] = blendEquations[0];
                    writeMasks[i] = writeMasks[0];
                }
                else
                {
                    if (perRtBlends != null && i < perRtBlends.Count)
                    {
                        var rt = perRtBlends[i];
                        att = BuildBlendAttachment(rt.Blend, rt.Source, rt.Destination, rt.SourceAlpha, rt.DestinationAlpha,
                            rt.Operation, rt.AlphaOperation, rt.ColorMask);
                    }
                    else
                    {
                        att = BuildBlendAttachment(state.Blend, state.Source, state.Destination, state.SourceAlpha,
                            state.DestinationAlpha, state.Operation, state.AlphaOperation, state.ColorMask);
                    }
                    blendEnables[i] = att.BlendEnable;
                    blendEquations[i] = BuildColorBlendEquation(in att);
                    writeMasks[i] = att.ColorWriteMask;
                }

                if (!enablesChanged && _passState.ShadowColorBlendEnables[i] != blendEnables[i])
                {
                    enablesChanged = true;
                }
                if (!eqsChanged)
                {
                    ref var prevEq = ref _passState.ShadowColorBlendEquations[i];
                    ref var curEq = ref blendEquations[i];
                    if (prevEq.SrcColorBlendFactor != curEq.SrcColorBlendFactor ||
                        prevEq.DstColorBlendFactor != curEq.DstColorBlendFactor ||
                        prevEq.ColorBlendOp != curEq.ColorBlendOp ||
                        prevEq.SrcAlphaBlendFactor != curEq.SrcAlphaBlendFactor ||
                        prevEq.DstAlphaBlendFactor != curEq.DstAlphaBlendFactor ||
                        prevEq.AlphaBlendOp != curEq.AlphaBlendOp)
                    {
                        eqsChanged = true;
                    }
                }
                if (!masksChanged && _passState.ShadowColorWriteMasks[i] != writeMasks[i])
                {
                    masksChanged = true;
                }
            }

            if (_pipelines.UsesEds3ColorBlendEnable && enablesChanged)
            {
                _dev.CmdSetColorBlendEnableEXT(cmd, 0u, (uint)colorCount, blendEnables);
                if (useShadowState)
                {
                    _passState.ShadowColorBlendEnableCount = colorCount;
                    for (int i = 0; i < colorCount; i++) _passState.ShadowColorBlendEnables[i] = blendEnables[i];
                }
            }
            if (_pipelines.UsesEds3ColorBlendEquation && eqsChanged)
            {
                _dev.CmdSetColorBlendEquationEXT(cmd, 0u, (uint)colorCount, blendEquations);
                if (useShadowState)
                {
                    _passState.ShadowColorBlendEquationCount = colorCount;
                    for (int i = 0; i < colorCount; i++) _passState.ShadowColorBlendEquations[i] = blendEquations[i];
                }
            }
            if (_pipelines.UsesEds3ColorWriteMask && masksChanged)
            {
                _dev.CmdSetColorWriteMaskEXT(cmd, 0u, (uint)colorCount, writeMasks);
                if (useShadowState)
                {
                    _passState.ShadowColorWriteMaskCount = colorCount;
                    for (int i = 0; i < colorCount; i++) _passState.ShadowColorWriteMasks[i] = writeMasks[i];
                }
            }
        }

        if (useShadowState)
        {
            _passState.ShadowEdsPipeline = pipeline;
            _passState.ShadowEdsTopology = topology;
            _passState.ShadowEdsHasDepth = hasDepth;
            _passState.ShadowEdsHasStencil = hasStencil;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void RecordDraw(
        nint cmd,
        VkGraphicsPipelineResource pipeline,
        ulong vkPipeline,
        PreviewPrimitiveTopology topology,
        int colorCount,
        bool hasDepth,
        bool hasStencil,
        uint sampleBits,
        VkViewport viewport,
        VkRect2D scissor,
        ulong[] descriptorSets,
        int descriptorSetCount,
        uint[] dynamicOffsets,
        int dynamicOffsetCount,
        bool usePushDescriptorSet0,
        int pushWriteCount,
        bool useVertexBuffer,
        bool indexed,
        int count,
        int instanceCount,
        int startIndex,
        int baseVertex,
        int startInstance,
        ulong indirectBuffer,
        ulong indirectOffset,
        ulong counter,
        ulong counterOffset,
        ulong nonIndexedIndirectBuffer,
        bool useShadowState)
    {
        if (_surfaceWorkers != 0)
        {
            CaptureSurfaceDraw(pipeline, vkPipeline, viewport, scissor, descriptorSets, descriptorSetCount,
                dynamicOffsets, dynamicOffsetCount, count, startIndex);
            return;
        }
        if (!useShadowState || _passState.ShadowBoundPipeline != vkPipeline)
        {
            _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, vkPipeline);
            if (useShadowState)
            {
                _graphicsPipelineBinds++;
                _passState.ShadowBoundPipeline = vkPipeline;
            }
        }
        if (!useShadowState || !_passState.HasShadowViewport ||
            _passState.ShadowViewport.X != viewport.X || _passState.ShadowViewport.Y != viewport.Y ||
            _passState.ShadowViewport.Width != viewport.Width || _passState.ShadowViewport.Height != viewport.Height ||
            _passState.ShadowViewport.MinDepth != viewport.MinDepth || _passState.ShadowViewport.MaxDepth != viewport.MaxDepth)
        {
            _dev.CmdSetViewport(cmd, 0, 1, &viewport);
            if (useShadowState) { _passState.ShadowViewport = viewport; _passState.HasShadowViewport = true; }
        }
        if (!useShadowState || !_passState.HasShadowScissor ||
            _passState.ShadowScissor.Offset.X != scissor.Offset.X || _passState.ShadowScissor.Offset.Y != scissor.Offset.Y ||
            _passState.ShadowScissor.Extent.Width != scissor.Extent.Width || _passState.ShadowScissor.Extent.Height != scissor.Extent.Height)
        {
            _dev.CmdSetScissor(cmd, 0, 1, &scissor);
            if (useShadowState) { _passState.ShadowScissor = scissor; _passState.HasShadowScissor = true; }
        }
        if (!useShadowState || !_passState.HasShadowStencilRef || _passState.ShadowStencilRef != _activeRenderPass.StencilReference)
        {
            _dev.CmdSetStencilReference(cmd, VK_STENCIL_FACE_FRONT_AND_BACK, _activeRenderPass.StencilReference);
            if (useShadowState) { _passState.ShadowStencilRef = _activeRenderPass.StencilReference; _passState.HasShadowStencilRef = true; }
        }
        float biasUnits = pipeline.Desc.State.OffsetUnits;
        float biasFactor = pipeline.Desc.State.OffsetFactor;
        if (!useShadowState || !_passState.HasShadowDepthBias || _passState.ShadowDepthBiasUnits != biasUnits || _passState.ShadowDepthBiasFactor != biasFactor)
        {
            _dev.CmdSetDepthBias(cmd, biasUnits, 0f, biasFactor);
            if (useShadowState) { _passState.ShadowDepthBiasUnits = biasUnits; _passState.ShadowDepthBiasFactor = biasFactor; _passState.HasShadowDepthBias = true; }
        }

        if (_pipelines.UsesAnyExtendedDynamicState)
        {
            RecordExtendedDynamicStates(cmd, pipeline, topology, colorCount, hasDepth, hasStencil, sampleBits, useShadowState);
        }

        if (usePushDescriptorSet0)
        {
            if (pushWriteCount > 0)
            {
                PushResolvedDescriptorSet0(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline.PipelineLayout, pushWriteCount);
                if (useShadowState)
                {
                    PushDescriptorWrites += pushWriteCount;
                    if (_passState.ShadowDescriptorPipelineLayout != pipeline.PipelineLayout)
                    {
                        _passState.CacheDescriptorLayout(pipeline);
                        _passState.TrimSetStateCount(0);
                    }
                    _passState.CacheDescriptorSets(_descriptors.ScratchDescriptorSets.AsSpan(0, 1));
                    _passState.CacheDynamicOffsets(ReadOnlySpan<uint>.Empty);
                }
            }
        }
        else if (descriptorSetCount > 0)
        {
            if (useShadowState &&
                ReferenceEquals(descriptorSets, _passState.ShadowDescriptorSets) &&
                ReferenceEquals(dynamicOffsets, _passState.ShadowDynamicOffsets) &&
                _passState.ShadowDescriptorPipelineLayout == pipeline.PipelineLayout)
            {
                // Fast path: identical pipeline, layout, descriptor sets, and dynamic offsets are already bound on cmd.
            }
            else if (!useShadowState)
            {
                fixed (ulong* pSets = descriptorSets)
                fixed (uint* pDyn = dynamicOffsets)
                {
                    _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline.PipelineLayout,
                        0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                }
            }
            else
            {
                ulong prevLayout = _passState.ShadowDescriptorPipelineLayout;
                int commonCount = Math.Min(descriptorSetCount, _passState.ShadowDescriptorSetCount);
                int compatiblePrefix;
                if (prevLayout == pipeline.PipelineLayout)
                {
                    compatiblePrefix = commonCount;
                }
                else if (prevLayout != 0UL &&
                         !_passState.ShadowLayoutHasPushConstants &&
                         pipeline.PushConstantRanges.Length == 0)
                {
                    // Vulkan pipeline layout compatibility: consecutive sets 0..N remain valid across
                    // layouts with identical push constant ranges (both empty here) and identical set layouts.
                    int maxPrefix = Math.Min(commonCount, _passState.ShadowSetStateCount);
                    compatiblePrefix = 0;
                    while (compatiblePrefix < maxPrefix &&
                           _passState.ShadowSetLayouts[compatiblePrefix] == pipeline.SetLayouts[compatiblePrefix])
                    {
                        compatiblePrefix++;
                    }
                }
                else
                {
                    compatiblePrefix = 0;
                }

                if (compatiblePrefix == 0)
                {
                    fixed (ulong* pSets = descriptorSets)
                    fixed (uint* pDyn = dynamicOffsets)
                    {
                        _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline.PipelineLayout,
                            0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                        DynamicOffsetsBound += dynamicOffsetCount;
                    }
                    _passState.CacheDescriptorLayout(pipeline);
                    _passState.TrimSetStateCount(0);
                    _passState.CacheDescriptorSets(descriptorSets.AsSpan(0, descriptorSetCount));
                    _passState.CacheDynamicOffsets(dynamicOffsets.AsSpan(0, dynamicOffsetCount));
                }
                else
                {
                    int firstDiff = descriptorSetCount;
                    int lastDiff = -1;
                    for (int i = 0; i < descriptorSetCount; i++)
                    {
                        bool setChanged = i >= compatiblePrefix ||
                            _passState.ShadowDescriptorSets[i] == 0UL ||
                            _passState.ShadowDescriptorSets[i] != descriptorSets[i];
                        if (!setChanged)
                        {
                            int curDynStart = _descriptors.ScratchSetDynamicOffsetStarts[i];
                            int curDynCount = _descriptors.ScratchSetDynamicOffsetCounts[i];
                            int prevDynStart = i < _passState.ShadowSetStateCount ? _passState.ShadowSetDynamicOffsetStarts[i] : 0;
                            int prevDynCount = i < _passState.ShadowSetStateCount ? _passState.ShadowSetDynamicOffsetCounts[i] : 0;
                            if (curDynCount != prevDynCount ||
                                (curDynCount > 0 && !dynamicOffsets.AsSpan(curDynStart, curDynCount).SequenceEqual(_passState.ShadowDynamicOffsets.AsSpan(prevDynStart, prevDynCount))))
                            {
                                setChanged = true;
                            }
                        }
                        if (setChanged)
                        {
                            if (i < firstDiff) firstDiff = i;
                            lastDiff = i;
                        }
                    }

                    if (firstDiff <= lastDiff)
                    {
                        int rangeCount = lastDiff - firstDiff + 1;
                        int dynStart = _descriptors.ScratchSetDynamicOffsetStarts[firstDiff];
                        int dynEnd = _descriptors.ScratchSetDynamicOffsetStarts[lastDiff] + _descriptors.ScratchSetDynamicOffsetCounts[lastDiff];
                        int dynCount = dynEnd - dynStart;
                        fixed (ulong* pSets = descriptorSets)
                        fixed (uint* pDyn = dynamicOffsets)
                        {
                            _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline.PipelineLayout,
                                (uint)firstDiff, (uint)rangeCount, pSets + firstDiff, (uint)dynCount, dynCount > 0 ? pDyn + dynStart : null);
                            DynamicOffsetsBound += dynCount;
                        }
                        _passState.CacheDescriptorLayout(pipeline);
                        _passState.CacheDescriptorSets(descriptorSets.AsSpan(0, descriptorSetCount));
                        _passState.CacheDynamicOffsets(dynamicOffsets.AsSpan(0, dynamicOffsetCount));
                    }
                    else if (prevLayout != pipeline.PipelineLayout ||
                             descriptorSetCount != _passState.ShadowDescriptorSetCount ||
                             dynamicOffsetCount != _passState.ShadowDynamicOffsetCount)
                    {
                        _passState.CacheDescriptorLayout(pipeline);
                        _passState.CacheDescriptorSets(descriptorSets.AsSpan(0, descriptorSetCount));
                        _passState.CacheDynamicOffsets(dynamicOffsets.AsSpan(0, dynamicOffsetCount));
                    }
                }
            }
        }

        if (_pendingPushConstantLength > 0)
        {
            BindPendingPushConstantsForLayout(cmd, pipeline.PipelineLayout, pipeline.PushConstantRanges);
        }

        if (useVertexBuffer && pipeline.VertexBindings.Length > 0)
        {
            int bindCount = Math.Max(_boundVertexStreamCount, pipeline.VertexBindings.Length);
            if (SpecializeSingleVertexBinding && useShadowState && bindCount == 1 && _boundVertexStreamCount == 1 &&
                _boundVertexStreams[0].Buffer is { } single)
            {
                ResolveActiveBufferAndBaseOffset(single, out ulong buffer, out ulong offset);
                offset += (ulong)Math.Max(0, _boundVertexStreams[0].Offset);
                if (_passState.ShadowVertexCount != 1 || _passState.ShadowVertexBuffers[0] != buffer ||
                    _passState.ShadowVertexOffsets[0] != offset)
                {
                    _dev.CmdBindVertexBuffers(cmd, 0, 1, &buffer, &offset);
                    _passState.ShadowVertexCount = 1;
                    _passState.ShadowVertexBuffers[0] = buffer;
                    _passState.ShadowVertexOffsets[0] = offset;
                }
            }
            else
            {
                ulong* vbs = stackalloc ulong[bindCount];
                ulong* offsets = stackalloc ulong[bindCount];
                bool vbChanged = !useShadowState || _passState.ShadowVertexCount != bindCount;
                for (int i = 0; i < bindCount; i++)
                {
                    if (i < _boundVertexStreamCount && _boundVertexStreams[i].Buffer is { } streamBuf)
                    {
                        ulong vbHandle, vbBaseOffset;
                        if (useShadowState) ResolveActiveBufferAndBaseOffset(streamBuf, out vbHandle, out vbBaseOffset);
                        else (vbHandle, vbBaseOffset) = _secondaryVertexBindings[i];
                        vbs[i] = vbHandle;
                        offsets[i] = vbBaseOffset + (ulong)Math.Max(0, _boundVertexStreams[i].Offset);
                    }
                    else
                    {
                        vbs[i] = _resources.DummyBuffer;
                        offsets[i] = 0;
                    }
                    if (!vbChanged && (_passState.ShadowVertexBuffers[i] != vbs[i] || _passState.ShadowVertexOffsets[i] != offsets[i]))
                    {
                        vbChanged = true;
                    }
                }
                if (vbChanged)
                {
                    _dev.CmdBindVertexBuffers(cmd, 0, (uint)bindCount, vbs, offsets);
                    if (useShadowState)
                    {
                        _passState.ShadowVertexCount = bindCount;
                        for (int i = 0; i < bindCount; i++) { _passState.ShadowVertexBuffers[i] = vbs[i]; _passState.ShadowVertexOffsets[i] = offsets[i]; }
                    }
                }
            }
        }

        if (indexed)
        {
            uint indexType = _boundIndexBuffer!.Kind == PreviewBufferKind.Index16 ? VK_INDEX_TYPE_UINT16 : VK_INDEX_TYPE_UINT32;
            ulong idxHandle, idxBaseOffset;
            if (useShadowState) ResolveActiveBufferAndBaseOffset(_boundIndexBuffer, out idxHandle, out idxBaseOffset);
            else (idxHandle, idxBaseOffset) = _secondaryIndexBinding;
            ulong indexOffset = idxBaseOffset + (ulong)_boundIndexByteOffset;
            if (!useShadowState || !_passState.HasShadowIndex || _passState.ShadowIndexBuffer != idxHandle ||
                _passState.ShadowIndexOffset != indexOffset || _passState.ShadowIndexType != indexType)
            {
                _dev.CmdBindIndexBuffer(cmd, idxHandle, indexOffset, indexType);
                if (useShadowState)
                {
                    _passState.ShadowIndexBuffer = idxHandle;
                    _passState.ShadowIndexOffset = indexOffset;
                    _passState.ShadowIndexType = indexType;
                    _passState.HasShadowIndex = true;
                }
            }
            if (counter != 0)
                _dev.CmdDrawIndexedIndirectCount(cmd, indirectBuffer, indirectOffset, counter, counterOffset, (uint)count, IndirectStride);
            else if (indirectBuffer != 0)
                _dev.CmdDrawIndexedIndirect(cmd, indirectBuffer, indirectOffset, (uint)count, IndirectStride);
            else
                _dev.CmdDrawIndexed(cmd, (uint)count, checked((uint)instanceCount), (uint)startIndex, baseVertex, checked((uint)startInstance));
        }
        else if (nonIndexedIndirectBuffer != 0)
        {
            _pipelines.AppendIndirect.RecordDrawIndirect(cmd, nonIndexedIndirectBuffer, indirectOffset);
        }
        else
        {
            _dev.CmdDraw(cmd, (uint)count, checked((uint)instanceCount), 0, checked((uint)startInstance));
        }
    }
}
