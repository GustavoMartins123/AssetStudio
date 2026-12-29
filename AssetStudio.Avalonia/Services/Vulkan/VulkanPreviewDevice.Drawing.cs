using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using AssetStudio.Scheduling;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private sealed class SlotRecorderPool
    {
        internal readonly List<List<VulkanCommandLane>> Batches = new();
        internal ulong BatchSequence;
        internal int NextBatchIndex;
    }

    private readonly SlotRecorderPool[] _recorderPoolsBySlot = CreateRecorderPools();

    private bool _inRenderPass;
    private ulong _activeRpHandle;
    private ulong _activeFbHandle;
    private uint _activeFbWidth, _activeFbHeight, _activeFbLayers;

    private readonly VkTextureResource[] _scratchColorTargets = new VkTextureResource[8];
    private readonly ulong[] _scratchAttachmentViews = new ulong[9];

    private static SlotRecorderPool[] CreateRecorderPools()
    {
        var pools = new SlotRecorderPool[VulkanContext.CommandRingSlots];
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
        int workers = Math.Max(1, workerCount);
        var recorders = GetRecorders(workers);
        int dop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.GpuBound,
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

        nint* commands = stackalloc nint[workers];
        for (int i = 0; i < workers; i++)
        {
            commands[i] = recorders[i].Command;
        }
        _dev.CmdExecuteCommands(primaryCmd, (uint)workers, commands);
    }

    public void DrawIndexed(int indexCount, int startIndex = 0)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexed.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexed.");
        }
        ExecuteGraphicsDraw(pipeline, indexed: true, count: indexCount, startIndex: startIndex, useVertexBuffer: true, topologyOverride: null);
    }

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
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
        if (append.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }

        _appendCounterReadback.EnsureCapacity(_context, sizeof(uint), "vkMapMemory(AppendCounter)");
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        var pre = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = append.CounterBuffer,
            Offset = 0,
            Size = sizeof(uint)
        };
        _dev.CmdPipelineBarrier(cmd,
            VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_TRANSFER_BIT,
            0, 0, null, 1, &pre, 0, null);
        var copy = new VkBufferCopy { SrcOffset = 0, DstOffset = 0, Size = sizeof(uint) };
        _dev.CmdCopyBuffer(cmd, append.CounterBuffer, _appendCounterReadback.Buffer, 1, &copy);
        var post = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_HOST_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = _appendCounterReadback.Buffer,
            Offset = 0,
            Size = sizeof(uint)
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT,
            0, 0, null, 1, &post, 0, null);
        FlushPendingCommands();
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(_appendCounterReadback.Mapped, sizeof(uint)));

        int drawCount = (int)Math.Min(count, (uint)append.Capacity);
        if (drawCount <= 0)
        {
            return;
        }

        ExecuteGraphicsDraw(pipeline, indexed: false, count: drawCount, startIndex: 0, useVertexBuffer: false, topologyOverride: PreviewPrimitiveTopology.PointList);
    }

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
        int workers = 0)
    {
        if (count <= 0)
        {
            return;
        }

        ulong indirectBuffer = indirectArgs?.Buffer ?? 0UL;
        ulong counter = counterResource?.Buffer ?? 0UL;

        Span<GpuTextureHandle> colorHandles = stackalloc GpuTextureHandle[8];
        int colorCount = _activeRenderPass.CopyColorTargets(colorHandles);
        Span<uint> colorFormats = stackalloc uint[8];
        uint sampleBits = VK_SAMPLE_COUNT_1_BIT;
        uint fbWidth = (uint)Math.Max(1, _activeRenderPass.ViewportWidth);
        uint fbHeight = (uint)Math.Max(1, _activeRenderPass.ViewportHeight);
        uint fbLayers = uint.MaxValue;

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

        VkTextureResource? depthTarget = _activeRenderPass.DepthTarget.IsValid ? _resources.GetTexture(_activeRenderPass.DepthTarget) : null;
        uint depthFormat = depthTarget?.Format.VkFormat ?? VK_FORMAT_UNDEFINED;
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
        bool useLoadOpClearColor = false;
        if (anyPendingColorClear)
        {
            if (allPendingColorClear && !useSubresourceView)
            {
                useLoadOpClearColor = true;
            }
            else
            {
                for (int i = 0; i < colorCount; i++) MaterializePendingClear(_scratchColorTargets[i]);
            }
        }
        bool useLoadOpClearDepth = depthTarget != null && depthTarget.HasPendingDepthClear;
        bool useLoadOpClearStencil = useLoadOpClearDepth && depthTarget!.PendingDepthClearStencil && depthTarget.Format.HasStencil;

        // Compile graphics pipeline against the base LOAD_OP_LOAD render pass (compatible with LOAD_OP_CLEAR per Vulkan spec!)
        // so LOAD_OP_CLEAR never forces duplicate graphics pipeline compilations.
        var baseRpKey = RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false, clearStencilOnLoad: false);
        ulong baseRenderPass = _targets.GetOrCreateRenderPass(baseRpKey);
        var rpKey = (useLoadOpClearColor || useLoadOpClearDepth)
            ? RenderPassKey.Create(colorFormats[..colorCount], depthFormat, sampleBits, clearColorOnLoad: useLoadOpClearColor, clearDepthOnLoad: useLoadOpClearDepth, clearStencilOnLoad: useLoadOpClearStencil)
            : baseRpKey;
        ulong renderPass = (useLoadOpClearColor || useLoadOpClearDepth)
            ? _targets.GetOrCreateRenderPass(rpKey)
            : baseRenderPass;

        PreviewPrimitiveTopology topology = topologyOverride ?? _activeTopology;
        ulong vkPipeline = _pipelines.GetOrCreateCompiledGraphicsPipeline(pipeline, baseRpKey, baseRenderPass, topology, depthTarget != null, depthTarget?.Format.HasStencil == true, countAsDrawTimeCompile: true);

        int attachmentCount = colorCount + (depthTarget != null ? 1 : 0);
        for (int i = 0; i < colorCount; i++)
        {
            _scratchAttachmentViews[i] = i == 0 && useSubresourceView
                ? GetOrCreateSubresourceAttachmentView(_scratchColorTargets[i], _activeRenderPass.RenderTargetArraySlice, _activeRenderPass.RenderTargetMipSlice)
                : _scratchColorTargets[i].AttachmentView;
        }
        if (depthTarget != null) _scratchAttachmentViews[colorCount] = depthTarget.AttachmentView;

        // Framebuffer is compatible across LOAD_OP_CLEAR and LOAD_OP_LOAD render passes per Vulkan spec!
        // Create the framebuffer against baseRenderPass so LOAD_OP_CLEAR and LOAD_OP_LOAD share ONE VkFramebuffer!
        ulong framebuffer = _targets.GetOrCreateFramebuffer(baseRenderPass, _scratchAttachmentViews.AsSpan(0, attachmentCount), fbWidth, fbHeight, fbLayers);

        // DXBC produces Direct3D clip coordinates. Vulkan 1.1 negative height
        // preserves the viewport rectangle while applying the D3D Y convention.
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
        bool d3dViewport = pipeline.Stages[0].FromDxbc && _caps.SupportsNegativeViewportHeight;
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

        void StampDrawResourcesInActiveBatch()
        {
            if (useVertexBuffer)
            {
                for (int i = 0; i < _boundVertexStreamCount; i++)
                {
                    if (_boundVertexStreams[i].Buffer is { } vb) vb.LastUsedInBatchSeq = _batch.Sequence;
                }
            }
            if (indexed && _boundIndexBuffer != null)
            {
                _boundIndexBuffer.LastUsedInBatchSeq = _batch.Sequence;
            }
            if (_activeRenderPass.AppendTarget.IsValid)
            {
                _resources.GetAppendBuffer(_activeRenderPass.AppendTarget).LastUsedInBatchSeq = _batch.Sequence;
            }
            if (indirectArgs != null)
            {
                indirectArgs.LastUsedInBatchSeq = _batch.Sequence;
            }
            if (counterResource != null)
            {
                counterResource.LastUsedInBatchSeq = _batch.Sequence;
            }
        }

        bool samePassTarget = _inRenderPass && !useLoadOpClearColor && !useLoadOpClearDepth &&
            _activeRpHandle == renderPass && _activeFbHandle == framebuffer &&
            _activeFbWidth == fbWidth && _activeFbHeight == fbHeight && _activeFbLayers == fbLayers;

        // O(1) fast path: active render pass, identical pipeline, no pending clears, and zero mutations on this pipeline's sets.
        if (workers == 0 && samePassTarget &&
            _passState.ShadowBoundPipeline == vkPipeline &&
            _passState.ShadowDescriptorPipeline == vkPipeline &&
            AllPipelineSetsMatchShadow(pipeline))
        {
            WaitForComputeIfDrawTargetsOrStreamsInUse(colorCount, depthTarget, useVertexBuffer, indexed, indirectArgs, counterResource);
            StampDrawResourcesInActiveBatch();
            _descriptorSetsReused += _passState.ShadowDescriptorSetCount;
            for (int i = 0; i < colorCount; i++) _scratchColorTargets[i].LastUsedInBatchSeq = _batch.Sequence;
            if (depthTarget != null) depthTarget.LastUsedInBatchSeq = _batch.Sequence;
            _drawCalls++;
            RecordDraw(_batch.Command, pipeline, vkPipeline, viewport, scissor, _passState.ShadowDescriptorSets, _passState.ShadowDescriptorSetCount,
                _passState.ShadowDynamicOffsets, _passState.ShadowDynamicOffsetCount,
                useVertexBuffer, indexed, count, instanceCount, startIndex, baseVertex, startInstance,
                indirectBuffer, indirectOffset, counter, counterOffset, individual: false, useShadowState: true);
            return;
        }

        bool allowPerSetReuse = workers == 0 && samePassTarget;
        ulong unpackedBufferGenBefore = _unpackedBufferGen;
        _descriptors.ClearScratch();
        int dynamicOffsetCount = 0;
        int descriptorSetCount = ResolveAndWriteDescriptorSets(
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
            out bool reusedAnySet);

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

        // If a dirty set introduced a layout transition that breaks the active render pass,
        // or dropped a cross-frame ring slice used by a reused set, re-resolve without per-set skipping.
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

        // Synchronize against pending async compute only when this draw actually references a resource in flight on compute.
        WaitForComputeIfDrawResourcesInUse(colorCount, depthTarget, useVertexBuffer, indexed, indirectArgs, counterResource);

        // Materialize pending clears on any sampled/storage input textures before reading them in shaders.
        for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchSampledTextures[i]);
        for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchStorageTextures[i]);

        nint cmd = EnsureBatchRecording();
        CommitResolvedDescriptorUses(_batch.Sequence, computeSequence: 0);
        StampDrawResourcesInActiveBatch();
        bool canCoalesce = workers == 0 && _inRenderPass && samePassTarget && !needsTransitions;

        if (!canCoalesce)
        {
            EndActiveRenderPass();

            // Coalesce all needed image layout transitions into ONE vkCmdPipelineBarrier call (zero per-draw heap allocs).
            int barrierCount = 0;
            uint unionSrcStage = 0u;
            uint unionDstStage = 0u;
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                if (st.CurrentLayout != targetLayout)
                {
                    _barriers.Append(st, st.Format.AspectMask, targetLayout, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                st.LastUsedInBatchSeq = _batch.Sequence;
            }
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.CurrentLayout != VK_IMAGE_LAYOUT_GENERAL)
                {
                    _barriers.Append(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                st.LastUsedInBatchSeq = _batch.Sequence;
            }
            for (int i = 0; i < colorCount; i++)
            {
                var ct = _scratchColorTargets[i];
                if (ct.CurrentLayout != VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL)
                {
                    _barriers.Append(ct, VK_IMAGE_ASPECT_COLOR_BIT, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                ct.LastUsedInBatchSeq = _batch.Sequence;
            }
            if (depthTarget != null)
            {
                if (depthTarget.CurrentLayout != VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL)
                {
                    _barriers.Append(depthTarget, depthTarget.Format.AspectMask, VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
                depthTarget.LastUsedInBatchSeq = _batch.Sequence;
            }
            if (barrierCount > 0)
            {
                _barriers.Flush(cmd, barrierCount, unionSrcStage, unionDstStage);
            }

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
            _dev.CmdBeginRenderPass(cmd, &beginInfo, workers == 0 ? VK_SUBPASS_CONTENTS_INLINE : 1u);
            _renderPassesBegun++;
            if (workers == 0)
            {
                _inRenderPass = true;
                // After a LOAD_OP_CLEAR render pass begins, subsequent draws with LOAD_OP_LOAD on the same attachments
                // can safely coalesce into the already-open render pass because the clear has already occurred at BeginRenderPass!
                _activeRpHandle = baseRenderPass;
                _activeFbHandle = framebuffer;
                _activeFbWidth = fbWidth;
                _activeFbHeight = fbHeight;
                _activeFbLayers = fbLayers;
                _passState.Reset();
            }
        }
        else
        {
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++) _descriptors.ScratchSampledTextures[i].LastUsedInBatchSeq = _batch.Sequence;
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++) _descriptors.ScratchStorageTextures[i].LastUsedInBatchSeq = _batch.Sequence;
            for (int i = 0; i < colorCount; i++) _scratchColorTargets[i].LastUsedInBatchSeq = _batch.Sequence;
            if (depthTarget != null) depthTarget.LastUsedInBatchSeq = _batch.Sequence;
        }

        _drawCalls++;
        if (workers == 0)
        {
            RecordDraw(cmd, pipeline, vkPipeline, viewport, scissor, _descriptors.ScratchDescriptorSets, descriptorSetCount,
                _descriptors.ScratchDynamicOffsets, dynamicOffsetCount, useVertexBuffer, indexed,
                count, instanceCount, startIndex, baseVertex, startInstance, indirectBuffer, indirectOffset, counter, counterOffset,
                individual: false, useShadowState: true);
            CacheResolvedSetStates(pipeline, descriptorSetCount);
            _passState.ShadowDescriptorPipeline = vkPipeline;
        }
        else
        {
            RecordParallel(cmd, workers, pipeline, vkPipeline, viewport, scissor,
                _descriptors.ScratchDescriptorSets, descriptorSetCount,
                _descriptors.ScratchDynamicOffsets, dynamicOffsetCount,
                renderPass, framebuffer, count, indirectBuffer, indirectOffset);
            _dev.CmdEndRenderPass(cmd);
        }
    }

    private bool AllPipelineSetsMatchShadow(VkGraphicsPipelineResource pipeline)
    {
        int setCount = pipeline.SetLayouts.Length;
        if (_passState.ShadowDescriptorSetCount != setCount)
        {
            return false;
        }
        for (int i = 0; i < setCount; i++)
        {
            if (!_passState.CanReuseSetState(i, pipeline.SetLayouts[i], GetSetGeneration(i),
                _unpackedBufferGen, _unpackedTextureGen, _unpackedSamplerGen, _batch.Sequence))
            {
                return false;
            }
        }
        return true;
    }

    private void CacheResolvedSetStates(VkGraphicsPipelineResource pipeline, int descriptorSetCount)
    {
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
        if (indirectArgs != null && indirectArgs.IsUsedByCompute(pendingCompute) ||
            counterResource != null && counterResource.IsUsedByCompute(pendingCompute))
        {
            WaitForCompute();
            return;
        }
        if (_activeRenderPass.AppendTarget.IsValid &&
            _resources.AppendBuffers.TryGetValue(_activeRenderPass.AppendTarget.Id, out var append) &&
            append.IsUsedByCompute(pendingCompute))
        {
            WaitForCompute();
            return;
        }
        for (int i = 0; i < colorCount; i++)
        {
            if (_scratchColorTargets[i].IsUsedByCompute(pendingCompute))
            {
                WaitForCompute();
                return;
            }
        }
        if (depthTarget != null && depthTarget.IsUsedByCompute(pendingCompute))
        {
            WaitForCompute();
            return;
        }
        if (useVertexBuffer)
        {
            for (int i = 0; i < _boundVertexStreamCount; i++)
            {
                if (_boundVertexStreams[i].Buffer is { } vb && IsBufferUsedByCompute(vb, pendingCompute))
                {
                    WaitForCompute();
                    return;
                }
            }
        }
        if (indexed && _boundIndexBuffer != null && IsBufferUsedByCompute(_boundIndexBuffer, pendingCompute))
        {
            WaitForCompute();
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
        for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
        {
            if (_descriptors.ScratchSampledTextures[i].IsUsedByCompute(pendingCompute))
            {
                WaitForCompute();
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
        {
            if (_descriptors.ScratchStorageTextures[i].IsUsedByCompute(pendingCompute))
            {
                WaitForCompute();
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchComputeBuffers.Count; i++)
        {
            if (_descriptors.ScratchComputeBuffers[i].IsUsedByCompute(pendingCompute))
            {
                WaitForCompute();
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchAppendBuffers.Count; i++)
        {
            if (_descriptors.ScratchAppendBuffers[i].IsUsedByCompute(pendingCompute))
            {
                WaitForCompute();
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchIndirectBuffers.Count; i++)
        {
            if (_descriptors.ScratchIndirectBuffers[i].IsUsedByCompute(pendingCompute))
            {
                WaitForCompute();
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchBuffers.Count; i++)
        {
            var (buf, backing) = _descriptors.ScratchBuffers[i];
            if (buf.IsReadByCompute(backing, pendingCompute))
            {
                WaitForCompute();
                return;
            }
        }
        WaitForComputeIfDrawTargetsOrStreamsInUse(colorCount, depthTarget, useVertexBuffer, indexed, indirectArgs, counterResource);
    }

    private void RecordParallel(nint primary, int workers, VkGraphicsPipelineResource pipeline, ulong vkPipeline,
        VkViewport viewport, VkRect2D scissor, ulong[] descriptorSets, int descriptorSetCount, uint[] dynamicOffsets, int dynamicOffsetCount,
        ulong renderPass, ulong framebuffer, int count, ulong indirectBuffer, ulong indirectOffset)
    {
        var recorders = GetRecorders(workers);
        int dop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.GpuBound,
            WorkloadPriority.High,
            workers);
        // Each pool has one writer. Replay in slice order even when workers finish out of order.
        System.Threading.Tasks.Parallel.For(
            0,
            workers,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = dop },
            i =>
            {
                int first = (int)((long)count * i / workers);
                int end = (int)((long)count * (i + 1) / workers);
                var lane = recorders[i];
                lane.Begin(renderPass, framebuffer);
                RecordDraw(lane.Command, pipeline, vkPipeline, viewport, scissor, descriptorSets, descriptorSetCount,
                    dynamicOffsets, dynamicOffsetCount, true, true,
                    end - first, 1, 0, 0, 0, indirectBuffer, indirectOffset + (ulong)first * IndirectStride, 0, 0,
                    individual: true, useShadowState: false);
                lane.End();
            });
        nint* commands = stackalloc nint[workers];
        for (int i = 0; i < workers; i++) commands[i] = recorders[i].Command;
        _dev.CmdExecuteCommands(primary, (uint)workers, commands);
    }

    private void RecordDraw(nint cmd, VkGraphicsPipelineResource pipeline, ulong vkPipeline, VkViewport viewport,
        VkRect2D scissor, ulong[] descriptorSets, int descriptorSetCount, uint[] dynamicOffsets, int dynamicOffsetCount,
        bool useVertexBuffer, bool indexed, int count, int instanceCount,
        int startIndex, int baseVertex, int startInstance, ulong indirectBuffer, ulong indirectOffset,
        ulong counter, ulong counterOffset, bool individual, bool useShadowState)
    {
        if (!useShadowState || _passState.ShadowBoundPipeline != vkPipeline)
        {
            _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, vkPipeline);
            if (useShadowState) _passState.ShadowBoundPipeline = vkPipeline;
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

        if (descriptorSetCount > 0)
        {
            if (useShadowState &&
                ReferenceEquals(descriptorSets, _passState.ShadowDescriptorSets) &&
                ReferenceEquals(dynamicOffsets, _passState.ShadowDynamicOffsets) &&
                _passState.ShadowDescriptorPipelineLayout == pipeline.PipelineLayout)
            {
                // Fast path: identical pipeline, layout, descriptor sets, and dynamic offsets are already bound on cmd.
            }
            else if (!useShadowState || _passState.ShadowDescriptorPipelineLayout != pipeline.PipelineLayout)
            {
                fixed (ulong* pSets = descriptorSets)
                fixed (uint* pDyn = dynamicOffsets)
                {
                    _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline.PipelineLayout,
                        0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                }
                if (useShadowState)
                {
                    _passState.ShadowDescriptorPipelineLayout = pipeline.PipelineLayout;
                    _passState.TrimSetStateCount(0);
                    _passState.CacheDescriptorSets(descriptorSets.AsSpan(0, descriptorSetCount));
                    _passState.CacheDynamicOffsets(dynamicOffsets.AsSpan(0, dynamicOffsetCount));
                }
            }
            else
            {
                int firstDiff = descriptorSetCount;
                int lastDiff = -1;
                int commonCount = Math.Min(descriptorSetCount, _passState.ShadowDescriptorSetCount);
                for (int i = 0; i < descriptorSetCount; i++)
                {
                    bool setChanged = i >= commonCount || _passState.ShadowDescriptorSets[i] != descriptorSets[i];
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
                    }
                    _passState.CacheDescriptorSets(descriptorSets.AsSpan(0, descriptorSetCount));
                    _passState.CacheDynamicOffsets(dynamicOffsets.AsSpan(0, dynamicOffsetCount));
                }
            }
        }

        if (useVertexBuffer && pipeline.VertexBindings.Length > 0)
        {
            int bindCount = Math.Max(_boundVertexStreamCount, pipeline.VertexBindings.Length);
            ulong* vbs = stackalloc ulong[bindCount];
            ulong* offsets = stackalloc ulong[bindCount];
            bool vbChanged = !useShadowState || _passState.ShadowVertexCount != bindCount;
            for (int i = 0; i < bindCount; i++)
            {
                if (i < _boundVertexStreamCount && _boundVertexStreams[i].Buffer is { } streamBuf)
                {
                    ResolveActiveBufferAndBaseOffset(streamBuf, out ulong vbHandle, out ulong vbBaseOffset);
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

        if (indexed)
        {
            uint indexType = _boundIndexBuffer!.Kind == PreviewBufferKind.Index16 ? VK_INDEX_TYPE_UINT16 : VK_INDEX_TYPE_UINT32;
            ResolveActiveBufferAndBaseOffset(_boundIndexBuffer, out ulong idxHandle, out ulong idxBaseOffset);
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
            else if (individual)
            {
                for (int i = 0; i < count; i++)
                    _dev.CmdDrawIndexedIndirect(cmd, indirectBuffer, indirectOffset + (ulong)i * IndirectStride, 1, IndirectStride);
            }
            else if (indirectBuffer != 0)
                _dev.CmdDrawIndexedIndirect(cmd, indirectBuffer, indirectOffset, (uint)count, IndirectStride);
            else
                _dev.CmdDrawIndexed(cmd, (uint)count, checked((uint)instanceCount), (uint)startIndex, baseVertex, checked((uint)startInstance));
        }
        else
        {
            _dev.CmdDraw(cmd, (uint)count, checked((uint)instanceCount), 0, checked((uint)startInstance));
        }
    }
}
