using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice : IAsyncComputePlanDevice
{
    private readonly HashSet<ulong> _scratchQfotImages = new();
    private readonly HashSet<ulong> _scratchQfotBuffers = new();
    internal VulkanComputeQueueTopology QueryComputeQueueTopology() =>
        VulkanComputeQueueTopology.Discover(_context);

    PreviewComputeQueueTopology IAsyncComputePlanDevice.QueryComputeQueueTopology() =>
        QueryComputeQueueTopology().ToPreviewTopology();

    internal void SubmitComputePlan(
        VulkanAsyncComputeSubmissionPlan plan,
        Func<nint, VulkanPlannedQueueBatch, int> recordBatch)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _compute.SubmitComputePlan(plan, recordBatch, SubmitOffscreenFrame);
    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => DispatchCore(groupsX, groupsY, groupsZ, false);

    public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ)
    {
        if (!_caps.AsyncCompute) throw new NotSupportedException("A second compute-capable queue is required.");
        DispatchCore(groupsX, groupsY, groupsZ, true);
    }

    public void WaitForCompute() => _compute.Wait();

    internal void DispatchAsyncCulling(uint groupsX, uint groupsY, uint groupsZ)
    {
        if (!AsyncCullingEnabled)
            throw new InvalidOperationException("Asynchronous culling is not enabled on this device.");
        if (groupsX == 0 || groupsY == 0 || groupsZ == 0)
            throw new ArgumentOutOfRangeException(nameof(groupsX), "Culling requires a nonempty dispatch.");
        DispatchAsync(groupsX, groupsY, groupsZ);
        _asyncCullDispatches++;
    }

    private void SynchronizeGraphicsWithPendingCompute(ulong consumerStageMask)
    {
        if (!_compute.IsPending)
        {
            return;
        }
        if (_compute.TryPollComplete())
        {
            return;
        }
        if (_compute.TryQueueGpuWaitOnGraphics(consumerStageMask))
        {
            if (_batch.IsOpen && _compute.HasPendingGraphicsAcquires)
            {
                EndActiveRenderPass();
                _compute.EmitPendingGraphicsAcquires(_batch.Command, _barriers, _batch.Sequence);
            }
            return;
        }
        WaitForCompute();
    }

    private void DispatchCore(uint groupsX, uint groupsY, uint groupsZ, bool asynchronous)
    {
        var pipeline = _activeComputePipeline ?? throw new InvalidOperationException("No active compute pipeline for Dispatch.");
        if (groupsX == 0 || groupsY == 0 || groupsZ == 0)
        {
            return;
        }

        if (asynchronous && !_compute.TryPollComplete())
        {
            WaitForCompute();
        }

        var asyncAllocatedSets = asynchronous ? _compute.AllocatedSets : null;
        if (!_inRenderPass && (_resources.PendingTransferAcquireBuffers.Count > 0 || _resources.PendingTransferAcquireTextures.Count > 0))
        {
            FlushAllPendingTransferAcquires();
        }
        _descriptors.ClearScratch(asynchronous);
        bool handingOffOwnership = false;

        try
        {
            bool usePushDescriptorSet0 = pipeline.UsesPushDescriptorSet0;
            int descriptorSetCount = 0;
            int dynamicOffsetCount = 0;
            int pushWriteCount = 0;
            if (usePushDescriptorSet0)
            {
                ResolvePushDescriptorSet0(
                    pipeline.SetsByIndex[0]!,
                    pipeline.EntriesPerSet[0],
                    isCompute: true,
                    _descriptors.ScratchSampledTextures,
                    _descriptors.ScratchStorageTextures,
                    out pushWriteCount,
                    out _);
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
                    isCompute: true,
                    asyncComputeSets: asyncAllocatedSets,
                    ref _descriptors.ScratchDescriptorSets,
                    ref _descriptors.ScratchDynamicOffsets,
                    out dynamicOffsetCount,
                    _descriptors.ScratchSampledTextures,
                    _descriptors.ScratchStorageTextures,
                    allowPerSetReuse: false,
                    out _);
            }

            if (!asynchronous)
            {
                WaitForComputeIfDispatchResourcesInUse();
            }

            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchSampledTextures[i]);
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchStorageTextures[i]);

            bool useSync2 = _context.UsesSynchronization2;
            bool dedicatedAsyncFamily = asynchronous && _compute.IsDedicatedComputeFamily;
            uint computeFamily = _compute.ComputeQueueFamilyIndex;

            if (asynchronous)
            {
                nint computeCmd = _compute.Begin();
                ulong computeSequence = _compute.BeginBufferTracking();
                pipeline.RecordComputeUse(computeSequence);
                CommitResolvedDescriptorUses(graphicsSequence: 0, computeSequence: computeSequence);

                if (dedicatedAsyncFamily)
                {
                    handingOffOwnership = true;
                    EmitGraphicsReleaseToAsyncCompute(computeFamily);
                }
                SubmitOffscreenFrame();

                if (dedicatedAsyncFamily)
                {
                    EmitAsyncComputeAcquireFromGraphics(computeCmd, computeFamily);
                }
                else
                {
                    EmitIntraQueueComputeImageBarriers(computeCmd, asynchronous: true, useSync2);
                }

                _dev.CmdBindPipeline(computeCmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.Pipeline);
                if (usePushDescriptorSet0)
                {
                    PushResolvedDescriptorSet0(computeCmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.PipelineLayout, pushWriteCount);
                    PushDescriptorWrites += pushWriteCount;
                }
                else if (descriptorSetCount > 0)
                {
                    fixed (ulong* pSets = _descriptors.ScratchDescriptorSets)
                    fixed (uint* pDyn = _descriptors.ScratchDynamicOffsets)
                    {
                        _dev.CmdBindDescriptorSets(computeCmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.PipelineLayout,
                            0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                        DynamicOffsetsBound += dynamicOffsetCount;
                    }
                }
                BindPendingPushConstantsForLayout(computeCmd, pipeline.PipelineLayout, pipeline.PushConstantRanges);
                _dev.CmdDispatch(computeCmd, groupsX, groupsY, groupsZ);
                _computeDispatches++;
                _context.SubmissionJournal?.RecordDispatch();

                if (dedicatedAsyncFamily)
                {
                    EmitAsyncComputeReleaseToGraphics(computeCmd, computeFamily);
                }
                else
                {
                    _context.EmitMemoryBarrier2(
                        computeCmd,
                        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
                        VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
                        VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_TRANSFER_READ_BIT);
                }

                _compute.Submit();
                handingOffOwnership = false;
                return;
            }

            nint cmd = EnsureBatchRecording();
            EndActiveRenderPass();
            CommitResolvedDescriptorUses(graphicsSequence: _batch.Sequence, computeSequence: 0);
            EmitIntraQueueComputeImageBarriers(cmd, asynchronous: false, useSync2);

            _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.Pipeline);
            if (usePushDescriptorSet0)
            {
                PushResolvedDescriptorSet0(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.PipelineLayout, pushWriteCount);
                PushDescriptorWrites += pushWriteCount;
            }
            else if (descriptorSetCount > 0)
            {
                fixed (ulong* pSets = _descriptors.ScratchDescriptorSets)
                fixed (uint* pDyn = _descriptors.ScratchDynamicOffsets)
                {
                    _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.PipelineLayout,
                        0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                    DynamicOffsetsBound += dynamicOffsetCount;
                }
            }
            BindPendingPushConstantsForLayout(cmd, pipeline.PipelineLayout, pipeline.PushConstantRanges);

            _dev.CmdDispatch(cmd, groupsX, groupsY, groupsZ);
            _computeDispatches++;
            _context.SubmissionJournal?.RecordDispatch();

            bool hasBufferOutputs =
                _boundComputeOutputBuffers.Count > 0 ||
                _boundComputeOutputIndirects.Count > 0 ||
                _descriptors.ScratchComputeBuffers.Count > 0 ||
                _descriptors.ScratchIndirectBuffers.Count > 0 ||
                _descriptors.ScratchAppendBuffers.Count > 0;
            bool hasTextureOutputs = _descriptors.ScratchStorageTextures.Count > 0;

            ulong dstStages =
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT |
                VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
                VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT |
                VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
            ulong dstAccess =
                VK_ACCESS_2_SHADER_STORAGE_READ_BIT |
                VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT |
                VK_ACCESS_2_TRANSFER_READ_BIT;

            if (hasBufferOutputs)
            {
                dstStages |= VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT;
                dstAccess |= VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT;
            }
            if (hasTextureOutputs)
            {
                dstAccess |= VK_ACCESS_2_SHADER_SAMPLED_READ_BIT;
            }

            _context.EmitMemoryBarrier2(
                cmd,
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
                VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                dstStages,
                dstAccess);
        }
        catch (Exception error) when (handingOffOwnership)
        {
            _context.MarkSubmissionFailed(error, "compute ownership transfer");
            throw;
        }
        finally
        {
            if (asynchronous)
            {
                _compute.CancelBufferTracking();
                _compute.ReleaseUnsubmittedSets();
            }
        }
    }

    private void EmitIntraQueueComputeImageBarriers(nint cmd, bool asynchronous, bool useSync2)
    {
        int barrierCount = 0;
        uint unionSrcStage = 0u;
        uint unionDstStage = 0u;

        for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
        {
            var st = _descriptors.ScratchSampledTextures[i];
            if (_descriptors.ScratchStorageTextures.Contains(st))
            {
                if (!asynchronous) st.LastUsedInBatchSeq = _batch.Sequence;
                continue;
            }
            uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            if (st.CurrentLayout != targetLayout)
            {
                if (useSync2)
                {
                    // Subsequent draws reuse the sampled layout without another transition.
                    _barriers.Append2(st, st.Format.AspectMask, targetLayout, ref barrierCount);
                }
                else
                {
                    _barriers.Append(st, st.Format.AspectMask, targetLayout, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
            }
            if (!asynchronous) st.LastUsedInBatchSeq = _batch.Sequence;
        }

        for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
        {
            var st = _descriptors.ScratchStorageTextures[i];
            if (st.CurrentLayout != VK_IMAGE_LAYOUT_GENERAL)
            {
                if (useSync2)
                {
                    _barriers.Append2(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount,
                        VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
                        VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT);
                }
                else
                {
                    _barriers.Append(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                }
            }
            if (!asynchronous) st.LastUsedInBatchSeq = _batch.Sequence;
        }

        if (barrierCount > 0)
        {
            if (useSync2)
            {
                _barriers.Flush2(cmd, barrierCount);
            }
            else
            {
                _barriers.Flush(cmd, barrierCount, unionSrcStage, unionDstStage);
            }
        }
    }

    private void EmitGraphicsReleaseToAsyncCompute(uint computeFamily)
    {
        bool anyResources =
            _descriptors.ScratchSampledTextures.Count > 0 ||
            _descriptors.ScratchStorageTextures.Count > 0 ||
            _descriptors.ScratchComputeBuffers.Count > 0 ||
            _descriptors.ScratchIndirectBuffers.Count > 0 ||
            _descriptors.ScratchAppendBuffers.Count > 0 ||
            _descriptors.ScratchBuffers.Count > 0;
        if (!anyResources)
        {
            return;
        }

        nint gfxCmd = EnsureBatchRecording();
        EndActiveRenderPass();

        _scratchQfotImages.Clear();
        _scratchQfotBuffers.Clear();

        if (_context.UsesSynchronization2)
        {
            int imgBarriers = 0;
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                (ulong srcStage, ulong srcAccess) = VulkanContext.LayoutToStageAccess2(st.CurrentLayout, isSource: true);
                _barriers.Append2Qfot(st, st.Format.AspectMask, st.CurrentLayout, VK_IMAGE_LAYOUT_GENERAL,
                    srcStage, srcAccess, VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    _context.QueueFamilyIndex, computeFamily, ref imgBarriers);
                st.LastUsedInBatchSeq = _batch.Sequence;
            }
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                (ulong srcStage, ulong srcAccess) = VulkanContext.LayoutToStageAccess2(st.CurrentLayout, isSource: true);
                _barriers.Append2Qfot(st, st.Format.AspectMask, st.CurrentLayout, targetLayout,
                    srcStage, srcAccess, VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    _context.QueueFamilyIndex, computeFamily, ref imgBarriers);
                st.LastUsedInBatchSeq = _batch.Sequence;
            }
            if (imgBarriers > 0)
            {
                _barriers.Flush2(gfxCmd, imgBarriers);
            }
        }
        else
        {
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                _context.TransitionImageLayout(gfxCmd, st.Image, st.Format.AspectMask, st.CurrentLayout, VK_IMAGE_LAYOUT_GENERAL,
                    (uint)st.Desc.MipLevels, st.ArrayLayers, srcQueueFamilyIndex: _context.QueueFamilyIndex, dstQueueFamilyIndex: computeFamily);
                st.LastUsedInBatchSeq = _batch.Sequence;
            }
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                _context.TransitionImageLayout(gfxCmd, st.Image, st.Format.AspectMask, st.CurrentLayout, targetLayout,
                    (uint)st.Desc.MipLevels, st.ArrayLayers, srcQueueFamilyIndex: _context.QueueFamilyIndex, dstQueueFamilyIndex: computeFamily);
                st.LastUsedInBatchSeq = _batch.Sequence;
            }
        }

        const ulong gfxProducerStages =
            VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT |
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT |
            VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
        const ulong gfxProducerAccess = VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT;

        for (int i = 0; i < _descriptors.ScratchComputeBuffers.Count; i++)
        {
            var cb = _descriptors.ScratchComputeBuffers[i];
            if (cb.Buffer == 0 || !_scratchQfotBuffers.Add(cb.Buffer)) continue;
            _context.EmitBufferBarrier2(gfxCmd, cb.Buffer, 0UL, (ulong)cb.ByteSize,
                gfxProducerStages, gfxProducerAccess, VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                _context.QueueFamilyIndex, computeFamily);
            cb.LastUsedInBatchSeq = _batch.Sequence;
        }
        for (int i = 0; i < _descriptors.ScratchIndirectBuffers.Count; i++)
        {
            var ind = _descriptors.ScratchIndirectBuffers[i];
            if (ind.Buffer == 0 || !_scratchQfotBuffers.Add(ind.Buffer)) continue;
            _context.EmitBufferBarrier2(gfxCmd, ind.Buffer, 0UL, VK_WHOLE_SIZE,
                gfxProducerStages, gfxProducerAccess, VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                _context.QueueFamilyIndex, computeFamily);
            ind.LastUsedInBatchSeq = _batch.Sequence;
        }
        for (int i = 0; i < _descriptors.ScratchAppendBuffers.Count; i++)
        {
            var ap = _descriptors.ScratchAppendBuffers[i];
            if (ap.DataBuffer != 0 && _scratchQfotBuffers.Add(ap.DataBuffer))
            {
                _context.EmitBufferBarrier2(gfxCmd, ap.DataBuffer, 0UL, VK_WHOLE_SIZE,
                    gfxProducerStages, gfxProducerAccess, VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    _context.QueueFamilyIndex, computeFamily);
            }
            if (ap.CounterBuffer != 0 && _scratchQfotBuffers.Add(ap.CounterBuffer))
            {
                _context.EmitBufferBarrier2(gfxCmd, ap.CounterBuffer, 0UL, sizeof(uint),
                    gfxProducerStages, gfxProducerAccess, VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    _context.QueueFamilyIndex, computeFamily);
            }
            ap.LastUsedInBatchSeq = _batch.Sequence;
        }
        for (int i = 0; i < _descriptors.ScratchBuffers.Count; i++)
        {
            var (buf, backing) = _descriptors.ScratchBuffers[i];
            if (!buf.IsDeviceLocal || backing == 0 || !_scratchQfotBuffers.Add(backing)) continue;
            _context.EmitBufferBarrier2(gfxCmd, backing, 0UL, VK_WHOLE_SIZE,
                gfxProducerStages, gfxProducerAccess, VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                _context.QueueFamilyIndex, computeFamily);
            buf.LastUsedInBatchSeq = _batch.Sequence;
        }
    }

    private void EmitAsyncComputeAcquireFromGraphics(nint computeCmd, uint computeFamily)
    {
        // Both halves of an ownership transfer must specify the same layout pair.
        // Commit the new layout only after recording the acquire.
        _scratchQfotImages.Clear();
        _scratchQfotBuffers.Clear();

        if (_context.UsesSynchronization2)
        {
            int imgBarriers = 0;
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                _barriers.Append2Qfot(st, st.Format.AspectMask, st.CurrentLayout, VK_IMAGE_LAYOUT_GENERAL,
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
                    VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                    _context.QueueFamilyIndex, computeFamily, ref imgBarriers);
                st.CurrentLayout = VK_IMAGE_LAYOUT_GENERAL;
            }
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                _barriers.Append2Qfot(st, st.Format.AspectMask, st.CurrentLayout, targetLayout,
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
                    _context.QueueFamilyIndex, computeFamily, ref imgBarriers);
                st.CurrentLayout = targetLayout;
            }
            if (imgBarriers > 0)
            {
                _barriers.Flush2(computeCmd, imgBarriers);
            }
        }
        else
        {
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                _context.TransitionImageLayout(computeCmd, st.Image, st.Format.AspectMask, st.CurrentLayout, VK_IMAGE_LAYOUT_GENERAL,
                    (uint)st.Desc.MipLevels, st.ArrayLayers, srcQueueFamilyIndex: _context.QueueFamilyIndex, dstQueueFamilyIndex: computeFamily,
                    recordedOnDedicatedCompute: true);
                st.CurrentLayout = VK_IMAGE_LAYOUT_GENERAL;
            }
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                _context.TransitionImageLayout(computeCmd, st.Image, st.Format.AspectMask, st.CurrentLayout, targetLayout,
                    (uint)st.Desc.MipLevels, st.ArrayLayers, srcQueueFamilyIndex: _context.QueueFamilyIndex, dstQueueFamilyIndex: computeFamily,
                    recordedOnDedicatedCompute: true);
                st.CurrentLayout = targetLayout;
            }
        }

        const ulong computeAccess = VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT;
        for (int i = 0; i < _descriptors.ScratchComputeBuffers.Count; i++)
        {
            var cb = _descriptors.ScratchComputeBuffers[i];
            if (cb.Buffer == 0 || !_scratchQfotBuffers.Add(cb.Buffer)) continue;
            _context.EmitBufferBarrier2(computeCmd, cb.Buffer, 0UL, (ulong)cb.ByteSize,
                VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, computeAccess,
                _context.QueueFamilyIndex, computeFamily);
        }
        for (int i = 0; i < _descriptors.ScratchIndirectBuffers.Count; i++)
        {
            var ind = _descriptors.ScratchIndirectBuffers[i];
            if (ind.Buffer == 0 || !_scratchQfotBuffers.Add(ind.Buffer)) continue;
            _context.EmitBufferBarrier2(computeCmd, ind.Buffer, 0UL, VK_WHOLE_SIZE,
                VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, computeAccess,
                _context.QueueFamilyIndex, computeFamily);
        }
        for (int i = 0; i < _descriptors.ScratchAppendBuffers.Count; i++)
        {
            var ap = _descriptors.ScratchAppendBuffers[i];
            if (ap.DataBuffer != 0 && _scratchQfotBuffers.Add(ap.DataBuffer))
            {
                _context.EmitBufferBarrier2(computeCmd, ap.DataBuffer, 0UL, VK_WHOLE_SIZE,
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, computeAccess,
                    _context.QueueFamilyIndex, computeFamily);
            }
            if (ap.CounterBuffer != 0 && _scratchQfotBuffers.Add(ap.CounterBuffer))
            {
                _context.EmitBufferBarrier2(computeCmd, ap.CounterBuffer, 0UL, sizeof(uint),
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, computeAccess,
                    _context.QueueFamilyIndex, computeFamily);
            }
        }
        for (int i = 0; i < _descriptors.ScratchBuffers.Count; i++)
        {
            var (buf, backing) = _descriptors.ScratchBuffers[i];
            if (!buf.IsDeviceLocal || backing == 0 || !_scratchQfotBuffers.Add(backing)) continue;
            _context.EmitBufferBarrier2(computeCmd, backing, 0UL, VK_WHOLE_SIZE,
                VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_UNIFORM_READ_BIT,
                _context.QueueFamilyIndex, computeFamily);
        }
    }

    private void EmitAsyncComputeReleaseToGraphics(nint computeCmd, uint computeFamily)
    {
        _scratchQfotImages.Clear();
        _scratchQfotBuffers.Clear();

        if (_context.UsesSynchronization2)
        {
            int imgBarriers = 0;
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                _barriers.Append2Qfot(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_GENERAL,
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    computeFamily, _context.QueueFamilyIndex, ref imgBarriers);
                _compute.PendingGraphicsAcquireImages.Add(new PendingComputeQfotImage(st, VK_IMAGE_LAYOUT_GENERAL, computeFamily));
            }
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                _barriers.Append2Qfot(st, st.Format.AspectMask, st.CurrentLayout, st.CurrentLayout,
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_NONE,
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    computeFamily, _context.QueueFamilyIndex, ref imgBarriers);
                _compute.PendingGraphicsAcquireImages.Add(new PendingComputeQfotImage(st, st.CurrentLayout, computeFamily));
            }
            if (imgBarriers > 0)
            {
                _barriers.Flush2(computeCmd, imgBarriers);
            }
        }
        else
        {
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
            {
                var st = _descriptors.ScratchStorageTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                _context.TransitionImageLayout(computeCmd, st.Image, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_GENERAL,
                    (uint)st.Desc.MipLevels, st.ArrayLayers, srcQueueFamilyIndex: computeFamily, dstQueueFamilyIndex: _context.QueueFamilyIndex,
                    recordedOnDedicatedCompute: true);
                _compute.PendingGraphicsAcquireImages.Add(new PendingComputeQfotImage(st, VK_IMAGE_LAYOUT_GENERAL, computeFamily));
            }
            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
            {
                var st = _descriptors.ScratchSampledTextures[i];
                if (st.Image == 0 || !_scratchQfotImages.Add(st.Image)) continue;
                _context.TransitionImageLayout(computeCmd, st.Image, st.Format.AspectMask, st.CurrentLayout, st.CurrentLayout,
                    (uint)st.Desc.MipLevels, st.ArrayLayers, srcQueueFamilyIndex: computeFamily, dstQueueFamilyIndex: _context.QueueFamilyIndex,
                    recordedOnDedicatedCompute: true);
                _compute.PendingGraphicsAcquireImages.Add(new PendingComputeQfotImage(st, st.CurrentLayout, computeFamily));
            }
        }

        for (int i = 0; i < _descriptors.ScratchComputeBuffers.Count; i++)
        {
            var cb = _descriptors.ScratchComputeBuffers[i];
            if (cb.Buffer == 0 || !_scratchQfotBuffers.Add(cb.Buffer)) continue;
            _context.EmitBufferBarrier2(computeCmd, cb.Buffer, 0UL, (ulong)cb.ByteSize,
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                computeFamily, _context.QueueFamilyIndex);
            _compute.PendingGraphicsAcquireBuffers.Add(new PendingComputeQfotBuffer(cb, cb.Buffer, (ulong)cb.ByteSize, computeFamily));
        }
        for (int i = 0; i < _descriptors.ScratchIndirectBuffers.Count; i++)
        {
            var ind = _descriptors.ScratchIndirectBuffers[i];
            if (ind.Buffer == 0 || !_scratchQfotBuffers.Add(ind.Buffer)) continue;
            _context.EmitBufferBarrier2(computeCmd, ind.Buffer, 0UL, VK_WHOLE_SIZE,
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                computeFamily, _context.QueueFamilyIndex);
            _compute.PendingGraphicsAcquireBuffers.Add(new PendingComputeQfotBuffer(ind, ind.Buffer, VK_WHOLE_SIZE, computeFamily));
        }
        for (int i = 0; i < _descriptors.ScratchAppendBuffers.Count; i++)
        {
            var ap = _descriptors.ScratchAppendBuffers[i];
            if (ap.DataBuffer != 0 && _scratchQfotBuffers.Add(ap.DataBuffer))
            {
                _context.EmitBufferBarrier2(computeCmd, ap.DataBuffer, 0UL, VK_WHOLE_SIZE,
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    computeFamily, _context.QueueFamilyIndex);
                _compute.PendingGraphicsAcquireBuffers.Add(new PendingComputeQfotBuffer(ap, ap.DataBuffer, VK_WHOLE_SIZE, computeFamily));
            }
            if (ap.CounterBuffer != 0 && _scratchQfotBuffers.Add(ap.CounterBuffer))
            {
                _context.EmitBufferBarrier2(computeCmd, ap.CounterBuffer, 0UL, sizeof(uint),
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
                    VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                    computeFamily, _context.QueueFamilyIndex);
                _compute.PendingGraphicsAcquireBuffers.Add(new PendingComputeQfotBuffer(ap, ap.CounterBuffer, sizeof(uint), computeFamily));
            }
        }
        for (int i = 0; i < _descriptors.ScratchBuffers.Count; i++)
        {
            var (buf, backing) = _descriptors.ScratchBuffers[i];
            if (!buf.IsDeviceLocal || backing == 0 || !_scratchQfotBuffers.Add(backing)) continue;
            _context.EmitBufferBarrier2(computeCmd, backing, 0UL, VK_WHOLE_SIZE,
                VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT, VK_ACCESS_2_NONE,
                VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE,
                computeFamily, _context.QueueFamilyIndex);
            _compute.PendingGraphicsAcquireBuffers.Add(new PendingComputeQfotBuffer(buf, backing, VK_WHOLE_SIZE, computeFamily));
        }
    }

    private void WaitForComputeIfDispatchResourcesInUse()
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
                SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
        {
            if (_descriptors.ScratchStorageTextures[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchComputeBuffers.Count; i++)
        {
            if (_descriptors.ScratchComputeBuffers[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchAppendBuffers.Count; i++)
        {
            if (_descriptors.ScratchAppendBuffers[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchIndirectBuffers.Count; i++)
        {
            if (_descriptors.ScratchIndirectBuffers[i].IsUsedByCompute(pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT);
                return;
            }
        }
        for (int i = 0; i < _descriptors.ScratchBuffers.Count; i++)
        {
            var (buf, backing) = _descriptors.ScratchBuffers[i];
            if (buf.IsReadByCompute(backing, pendingCompute))
            {
                SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT);
                return;
            }
        }
    }
}
