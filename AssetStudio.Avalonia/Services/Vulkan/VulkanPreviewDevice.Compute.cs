using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    internal VulkanComputeQueueTopology QueryComputeQueueTopology() =>
        VulkanComputeQueueTopology.Discover(_context);

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => DispatchCore(groupsX, groupsY, groupsZ, false);

    public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ)
    {
        if (!_caps.AsyncCompute) throw new NotSupportedException("A second compute-capable queue is required.");
        DispatchCore(groupsX, groupsY, groupsZ, true);
    }

    public void WaitForCompute() => _compute.Wait();

    private void DispatchCore(uint groupsX, uint groupsY, uint groupsZ, bool asynchronous)
    {
        var pipeline = _activeComputePipeline ?? throw new InvalidOperationException("No active compute pipeline for Dispatch.");
        if (groupsX == 0 || groupsY == 0 || groupsZ == 0)
        {
            return;
        }

        if (asynchronous)
        {
            // Single async lane tracks one in-flight compute submission; submit pending graphics without CPU stall.
            WaitForCompute();
            SubmitOffscreenFrame();
        }

        var asyncAllocatedSets = asynchronous ? _compute.AllocatedSets : null;
        _descriptors.ClearScratch();

        try
        {
            int descriptorSetCount = ResolveAndWriteDescriptorSets(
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
                out int dynamicOffsetCount,
                _descriptors.ScratchSampledTextures,
                _descriptors.ScratchStorageTextures,
                allowPerSetReuse: false,
                out _);

            if (!asynchronous)
            {
                WaitForComputeIfDispatchResourcesInUse();
            }

            for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchSampledTextures[i]);
            for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++) MaterializePendingClear(_descriptors.ScratchStorageTextures[i]);

            void Record(nint cmd)
            {
                int barrierCount = 0;
                uint unionSrcStage = 0u;
                uint unionDstStage = 0u;
                for (int i = 0; i < _descriptors.ScratchSampledTextures.Count; i++)
                {
                    var st = _descriptors.ScratchSampledTextures[i];
                    // If the same texture is simultaneously bound as a storage image in this compute dispatch (e.g. Hi-Z mip build),
                    // keep it in VK_IMAGE_LAYOUT_GENERAL for both descriptors so layout transitions never conflict.
                    if (_descriptors.ScratchStorageTextures.Contains(st))
                    {
                        if (!asynchronous) st.LastUsedInBatchSeq = _batch.Sequence;
                        continue;
                    }
                    uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                    if (st.CurrentLayout != targetLayout)
                    {
                        _barriers.Append(st, st.Format.AspectMask, targetLayout, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                    }
                    if (!asynchronous) st.LastUsedInBatchSeq = _batch.Sequence;
                }
                for (int i = 0; i < _descriptors.ScratchStorageTextures.Count; i++)
                {
                    var st = _descriptors.ScratchStorageTextures[i];
                    if (st.CurrentLayout != VK_IMAGE_LAYOUT_GENERAL)
                    {
                        _barriers.Append(st, st.Format.AspectMask, VK_IMAGE_LAYOUT_GENERAL, ref barrierCount, ref unionSrcStage, ref unionDstStage);
                    }
                    if (!asynchronous) st.LastUsedInBatchSeq = _batch.Sequence;
                }
                if (barrierCount > 0)
                {
                    _barriers.Flush(cmd, barrierCount, unionSrcStage, unionDstStage);
                }

                _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.Pipeline);
                if (descriptorSetCount > 0)
                {
                    fixed (ulong* pSets = _descriptors.ScratchDescriptorSets)
                    fixed (uint* pDyn = _descriptors.ScratchDynamicOffsets)
                    {
                        _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.PipelineLayout,
                            0, (uint)descriptorSetCount, pSets, (uint)dynamicOffsetCount, dynamicOffsetCount > 0 ? pDyn : null);
                    }
                }

                _dev.CmdDispatch(cmd, groupsX, groupsY, groupsZ);
                _computeDispatches++;

                var memBarrier = new VkMemoryBarrier
                {
                    SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                    SrcAccessMask = VK_ACCESS_SHADER_WRITE_BIT,
                    DstAccessMask = asynchronous
                        ? VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT
                        : VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT |
                            VK_ACCESS_TRANSFER_WRITE_BIT | VK_ACCESS_COLOR_ATTACHMENT_READ_BIT |
                            VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT |
                            VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_UNIFORM_READ_BIT
                };
                uint dstStages = asynchronous
                    ? VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT
                    : VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT |
                        VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT |
                        (_caps.SupportsTessellationShader
                            ? VK_PIPELINE_STAGE_TESSELLATION_CONTROL_SHADER_BIT | VK_PIPELINE_STAGE_TESSELLATION_EVALUATION_SHADER_BIT
                            : 0u) |
                        (_caps.SupportsGeometryShader ? VK_PIPELINE_STAGE_GEOMETRY_SHADER_BIT : 0u) |
                        VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT |
                        VK_PIPELINE_STAGE_TRANSFER_BIT | VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
                _dev.CmdPipelineBarrier(cmd,
                    VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
                    dstStages,
                    0, 1, &memBarrier, 0, null, 0, null);
            }

            if (asynchronous)
            {
                ulong computeSequence = _compute.BeginBufferTracking();
                pipeline.RecordComputeUse(computeSequence);
                Record(_compute.Begin());
                CommitResolvedDescriptorUses(graphicsSequence: 0, computeSequence: computeSequence);
                _compute.Submit();
            }
            else
            {
                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                CommitResolvedDescriptorUses(graphicsSequence: _batch.Sequence, computeSequence: 0);
                Record(cmd);
            }
        }
        finally
        {
            if (asynchronous) _compute.ReleaseUnsubmittedSets();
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
    }
}
