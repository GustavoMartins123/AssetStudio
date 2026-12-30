using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private readonly record struct DeferredDestroyTexture(VkTextureResource Texture, ulong TargetBatchSeq);
    private readonly record struct PushWriteSpec(uint DstBinding, uint DescriptorCount, uint DescriptorType, int DataStartIndex);
    private readonly List<DeferredDestroyTexture> _deferredDestroyTextures = new();
    private readonly List<VkBufferResource> _scratchPersistedRingBuffers = new();
    private PushWriteSpec[] _scratchPushWriteSpecs = new PushWriteSpec[16];
    private byte[] _pendingPushConstants = Array.Empty<byte>();
    private int _pendingPushConstantOffset;
    private int _pendingPushConstantLength;

    private nint EnsureBatchRecording()
    {
        bool wasOpen = _batch.IsOpen;
        nint cmd = _batch.Begin();
        if (!wasOpen && _compute.HasPendingGraphicsAcquires)
        {
            if (_compute.IsPending && !_compute.TryPollComplete())
            {
                const ulong qfotAcquireStages =
                    VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT |
                    VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT |
                    VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
                if (!_compute.TryQueueGpuWaitOnGraphics(qfotAcquireStages))
                {
                    WaitForCompute();
                }
            }
            _compute.EmitPendingGraphicsAcquires(cmd, _barriers, IsLiveComputeQfotBuffer);
        }
        return cmd;
    }

    private bool IsLiveComputeQfotBuffer(ulong buffer)
    {
        foreach (var cb in _resources.ComputeBuffers.Values)
        {
            if (cb.Buffer == buffer) return true;
        }
        foreach (var ind in _resources.IndirectBuffers.Values)
        {
            if (ind.Buffer == buffer) return true;
        }
        foreach (var ap in _resources.AppendBuffers.Values)
        {
            if (ap.DataBuffer == buffer || ap.CounterBuffer == buffer) return true;
        }
        foreach (var buf in _resources.Buffers.Values)
        {
            if (buf.Buffer == buffer || buf.RingActiveBuffer == buffer) return true;
            if (buf.BackingRing != null)
            {
                for (int i = 0; i < buf.BackingRing.Count; i++)
                {
                    if (buf.BackingRing[i].Buffer == buffer) return true;
                }
            }
        }
        return false;
    }

    private void EndActiveRenderPass()
    {
        if (!_inRenderPass)
        {
            return;
        }
        if (_inDynamicRendering)
        {
            _dev.CmdEndRendering(_batch.Command);
        }
        else
        {
            _dev.CmdEndRenderPass(_batch.Command);
        }
        _inRenderPass = false;
        _inDynamicRendering = false;
        _activeRpHandle = 0;
        _activeFbHandle = 0;
        _activeDynamicColorCount = 0;
        _activeDynamicDepthView = 0;
        _activeDynamicSampleBits = 0;
        _activeFbWidth = _activeFbHeight = _activeFbLayers = 0;
        _passState.Reset();
    }

    internal void FlushPendingCommands() => SubmitPendingCommands(waitForCompletion: true);

    public void SubmitOffscreenFrame() => SubmitPendingCommands(waitForCompletion: false);

    internal bool IsBatchOpen => _batch.IsOpen;
    internal ulong CurrentBatchSequence => _batch.Sequence;
    internal ulong CompletedGraphicsSequence => _context.CompletedGraphicsSequence;
    internal bool IsTimelineSequenceInFlight(ulong sequence) => _context.IsTimelineSequenceInFlight(sequence);
    internal nint BeginPrePassTransferCommandBuffer() => _context.BeginPrePassTransferCommandBuffer();
    internal bool HasPendingPrePassTransfers => _context.HasPendingPrePassTransfers;
    internal void FlushPrePassTransfersBeforeGraphics() => _context.FlushPrePassTransfersBeforeGraphics();

    public void SetPushConstants(ReadOnlySpan<byte> data, int byteOffset = 0)
    {
        if (byteOffset < 0 || (byteOffset & 3) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Push constant byte offset must be non-negative and 4-byte aligned.");
        }
        if ((data.Length & 3) != 0)
        {
            throw new ArgumentException("Push constant payload length must be a multiple of 4 bytes.", nameof(data));
        }
        if (data.IsEmpty)
        {
            _pendingPushConstantOffset = 0;
            _pendingPushConstantLength = 0;
            return;
        }
        ulong endOffset = checked((ulong)byteOffset + (ulong)data.Length);
        if (endOffset > _caps.MaxPushConstantsSize)
        {
            throw new ArgumentOutOfRangeException(nameof(data), $"Push constant range [{byteOffset}..{endOffset}) exceeds device limit ({_caps.MaxPushConstantsSize} bytes).");
        }
        if (_pendingPushConstants.Length < data.Length)
        {
            _pendingPushConstants = new byte[data.Length];
        }
        data.CopyTo(_pendingPushConstants);
        _pendingPushConstantOffset = byteOffset;
        _pendingPushConstantLength = data.Length;
    }

    private void ResetPendingPushConstants()
    {
        _pendingPushConstantOffset = 0;
        _pendingPushConstantLength = 0;
    }

    internal bool TryBindPushConstants(nint cmd, ulong pipelineLayout, uint stageFlags, uint offset, ReadOnlySpan<byte> data)
    {
        if (cmd == 0 || pipelineLayout == 0 || stageFlags == 0 || data.IsEmpty || _dev.CmdPushConstants == null)
        {
            return false;
        }
        if ((offset & 3u) != 0u || (data.Length & 3) != 0)
        {
            return false;
        }
        if ((ulong)offset + (ulong)data.Length > _caps.MaxPushConstantsSize)
        {
            return false;
        }
        fixed (byte* pData = data)
        {
            _dev.CmdPushConstants(cmd, pipelineLayout, stageFlags, offset, (uint)data.Length, pData);
        }
        return true;
    }

    internal bool TryBindPendingPushConstants(nint cmd, ulong pipelineLayout, uint stageFlags)
    {
        if (_pendingPushConstantLength <= 0)
        {
            return false;
        }
        return TryBindPushConstants(
            cmd,
            pipelineLayout,
            stageFlags,
            (uint)_pendingPushConstantOffset,
            _pendingPushConstants.AsSpan(0, _pendingPushConstantLength));
    }

    private void BindPendingPushConstantsForLayout(nint cmd, ulong pipelineLayout)
    {
        if (_pendingPushConstantLength <= 0 || !_pipelines.TryGetPushConstantRanges(pipelineLayout, out var ranges))
        {
            return;
        }
        uint pendingStart = (uint)_pendingPushConstantOffset;
        uint pendingEnd = checked(pendingStart + (uint)_pendingPushConstantLength);
        for (int i = 0; i < ranges.Length; i++)
        {
            var r = ranges[i];
            uint rangeStart = r.Offset;
            uint rangeEnd = checked(r.Offset + r.Size);
            uint overlapStart = Math.Max(pendingStart, rangeStart);
            uint overlapEnd = Math.Min(pendingEnd, rangeEnd);
            if (overlapEnd > overlapStart)
            {
                int sliceOffset = (int)(overlapStart - pendingStart);
                int sliceLength = (int)(overlapEnd - overlapStart);
                TryBindPushConstants(cmd, pipelineLayout, r.StageFlags, overlapStart, _pendingPushConstants.AsSpan(sliceOffset, sliceLength));
            }
        }
    }

    private void FlushAllPendingTransferAcquires()
    {
        if (_resources.PendingTransferAcquireBuffers.Count == 0 && _resources.PendingTransferAcquireTextures.Count == 0)
        {
            return;
        }
        _context.FlushPrePassTransfersBeforeGraphics();
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();

        if (_resources.PendingTransferAcquireBuffers.Count > 0)
        {
            foreach (var buf in _resources.PendingTransferAcquireBuffers)
            {
                if (!buf.PendingTransferQueueAcquire || buf.Buffer == 0)
                {
                    continue;
                }
                ulong dstStage = buf.Kind switch
                {
                    PreviewBufferKind.Vertex or PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT,
                    _ => VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT
                };
                ulong dstAccess = buf.Kind switch
                {
                    PreviewBufferKind.Vertex => VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT,
                    PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_ACCESS_2_INDEX_READ_BIT,
                    PreviewBufferKind.Constant => VK_ACCESS_2_UNIFORM_READ_BIT,
                    _ => VK_ACCESS_2_SHADER_READ_BIT
                };
                _context.RecordGraphicsQueueAcquireBufferBarrier(cmd, buf.Buffer, 0UL, buf.AllocatedSize, dstStage, dstAccess);
                buf.PendingTransferQueueAcquire = false;
                buf.LastUsedInBatchSeq = _batch.Sequence;
            }
            _resources.PendingTransferAcquireBuffers.Clear();
        }

        if (_resources.PendingTransferAcquireTextures.Count > 0)
        {
            foreach (var tex in _resources.PendingTransferAcquireTextures)
            {
                if (!tex.PendingTransferQueueAcquire || tex.Image == 0)
                {
                    continue;
                }
                _context.RecordGraphicsQueueAcquireImageBarrier(
                    cmd,
                    tex.Image,
                    tex.Format.AspectMask,
                    tex.PendingAcquireOldLayout,
                    tex.CurrentLayout,
                    (uint)tex.Desc.MipLevels,
                    tex.ArrayLayers);
                tex.PendingTransferQueueAcquire = false;
                tex.LastUsedInBatchSeq = _batch.Sequence;
            }
            _resources.PendingTransferAcquireTextures.Clear();
        }
    }

    private void ResolvePushDescriptorSet0(
        MergedDescriptorSet set0,
        int totalEntries,
        bool isCompute,
        List<VkTextureResource> sampledTextures,
        List<VkTextureResource> storageTextures,
        out int writeCount,
        out byte unpackedFallbackMask)
    {
        _descriptors.EnsureSetCapacity(1);
        _descriptors.EnsureCapacity(totalEntries, set0.Bindings.Length);
        if (_scratchPushWriteSpecs.Length < set0.Bindings.Length)
        {
            _scratchPushWriteSpecs = new PushWriteSpec[Math.Max(set0.Bindings.Length, _scratchPushWriteSpecs.Length * 2)];
        }

        int bufCursor = 0;
        int imgCursor = 0;
        int texelCursor = 0;
        writeCount = 0;
        unpackedFallbackMask = 0;

        for (int i = 0; i < set0.Bindings.Length; i++)
        {
            var binding = set0.Bindings[i];
            int count = Math.Max(1, binding.DescriptorCount);
            int dataStart = 0;

            switch (binding.DescriptorType)
            {
                case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC:
                    dataStart = bufCursor;
                    for (int arr = 0; arr < count; arr++)
                    {
                        ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range, ref unpackedFallbackMask, isCompute);
                        _descriptors.ScratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                    }
                    break;
                case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:
                    dataStart = bufCursor;
                    for (int arr = 0; arr < count; arr++)
                    {
                        ResolveStorageBuffer(binding, arr, isCompute, out ulong buf, out ulong offset, out ulong range, ref unpackedFallbackMask);
                        _descriptors.ScratchBufInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                    }
                    break;
                case VK_DESCRIPTOR_TYPE_SAMPLER:
                    dataStart = imgCursor;
                    for (int arr = 0; arr < count; arr++)
                    {
                        ulong sampler = ResolveSampler(binding, arr, isCompute, ref unpackedFallbackMask);
                        _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler };
                    }
                    break;
                case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:
                    dataStart = imgCursor;
                    for (int arr = 0; arr < count; arr++)
                    {
                        var tex = ResolveSampledTextureView(binding, arr, out ulong imgView, ref unpackedFallbackMask, isCompute);
                        uint layout;
                        if (tex != null)
                        {
                            sampledTextures.Add(tex);
                            layout = (isCompute && IsBoundAsComputeStorageTexture(tex))
                                ? VK_IMAGE_LAYOUT_GENERAL
                                : (tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                        }
                        else
                        {
                            layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                        }
                        _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = imgView, ImageLayout = layout };
                    }
                    break;
                case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:
                    dataStart = imgCursor;
                    for (int arr = 0; arr < count; arr++)
                    {
                        var tex = ResolveSampledTextureView(binding, arr, out ulong imgView, ref unpackedFallbackMask, isCompute);
                        ulong sampler = ResolveSamplerForCombined(binding, arr, isCompute, ref unpackedFallbackMask);
                        uint layout;
                        if (tex != null)
                        {
                            sampledTextures.Add(tex);
                            layout = (isCompute && IsBoundAsComputeStorageTexture(tex))
                                ? VK_IMAGE_LAYOUT_GENERAL
                                : (tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                        }
                        else
                        {
                            layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                        }
                        _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = imgView, ImageLayout = layout };
                    }
                    break;
                case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:
                    dataStart = imgCursor;
                    for (int arr = 0; arr < count; arr++)
                    {
                        var tex = ResolveStorageTextureView(binding, arr, isCompute, out ulong imgView, ref unpackedFallbackMask);
                        if (tex != null)
                        {
                            storageTextures.Add(tex);
                        }
                        _descriptors.ScratchImgInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = imgView, ImageLayout = VK_IMAGE_LAYOUT_GENERAL };
                    }
                    break;
                case VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER:
                case VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER:
                {
                    dataStart = texelCursor;
                    bool isStorageTexel = binding.DescriptorType == VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER;
                    for (int arr = 0; arr < count; arr++)
                    {
                        ulong bufferView = ResolveTexelBufferView(binding, arr, isCompute, isStorageTexel, ref unpackedFallbackMask);
                        _descriptors.ScratchTexelBufferViews[texelCursor++] = bufferView;
                    }
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported Vulkan push descriptor type {binding.DescriptorType}.");
            }

            uint effectiveDescriptorType = binding.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC
                ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER
                : binding.DescriptorType;
            _scratchPushWriteSpecs[writeCount++] = new PushWriteSpec(
                (uint)binding.Binding,
                (uint)count,
                effectiveDescriptorType,
                dataStart);
        }

        _descriptors.ScratchSetDynamicOffsetStarts[0] = 0;
        _descriptors.ScratchSetDynamicOffsetCounts[0] = 0;
        _descriptors.ScratchSetUnpackedFallbackMask[0] = unpackedFallbackMask;
        _descriptors.ScratchDescriptorSets[0] = 0UL;
    }

    private void PushResolvedDescriptorSet0(nint cmd, uint pipelineBindPoint, ulong pipelineLayout, int writeCount)
    {
        if (writeCount <= 0 || _dev.CmdPushDescriptorSet == null)
        {
            return;
        }
        Span<VkWriteDescriptorSet> writes = writeCount <= 64
            ? stackalloc VkWriteDescriptorSet[writeCount]
            : new VkWriteDescriptorSet[writeCount];
        fixed (VkDescriptorBufferInfo* pBufInfos = _descriptors.ScratchBufInfos)
        fixed (VkDescriptorImageInfo* pImgInfos = _descriptors.ScratchImgInfos)
        fixed (ulong* pTexelViews = _descriptors.ScratchTexelBufferViews)
        fixed (VkWriteDescriptorSet* pWrites = writes)
        {
            for (int i = 0; i < writeCount; i++)
            {
                var spec = _scratchPushWriteSpecs[i];
                uint descriptorType = spec.DescriptorType == VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC
                    ? VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER
                    : spec.DescriptorType;
                var write = new VkWriteDescriptorSet
                {
                    SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                    DstSet = 0UL,
                    DstBinding = spec.DstBinding,
                    DstArrayElement = 0u,
                    DescriptorCount = spec.DescriptorCount,
                    DescriptorType = descriptorType
                };
                switch (descriptorType)
                {
                    case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                    case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:
                        write.PBufferInfo = pBufInfos + spec.DataStartIndex;
                        break;
                    case VK_DESCRIPTOR_TYPE_SAMPLER:
                    case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:
                    case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:
                    case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:
                        write.PImageInfo = pImgInfos + spec.DataStartIndex;
                        break;
                    case VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER:
                    case VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER:
                        write.PTexelBufferView = pTexelViews + spec.DataStartIndex;
                        break;
                }
                pWrites[i] = write;
            }

            _dev.CmdPushDescriptorSet(cmd, pipelineBindPoint, pipelineLayout, 0u, (uint)writeCount, pWrites);
        }
    }

    internal long AllocatedMemoryBytes => _disposed ? 0L : _context.AllocatedMemoryBytes;

    public void PollDeferredDestructions()
    {
        if (_disposed)
        {
            return;
        }

        using (_context.EnterScope())
        {
            PollDeferredDestructionsCore(submitIfStranded: false);
        }
    }

    private void PollDeferredDestructionsForRecovery()
    {
        if (_disposed)
        {
            return;
        }
        _context.PollCompletedSlots();
        FlushEligibleDeferredDestroyTextures();
        _retirement.Drain(forceAll: false);
        _texelBufferViews.Drain(forceAll: false);
    }

    private void PollDeferredDestructionsCore(bool submitIfStranded)
    {
        _ = _compute.TryPollComplete();
        _context.PollCompletedSlots();
        FlushEligibleDeferredDestroyTextures();
        if (submitIfStranded && _deferredDestroyTextures.Count > 0 && !_batch.IsOpen && _texturesWithPendingClear.Count == 0)
        {
            // Attach a real fence/timeline to stranded waits so they can retire without blocking forever.
            EnsureBatchRecording();
            EndActiveRenderPass();
            _batch.Submit(waitForCompletion: false);
            RetireBatch();
            return;
        }
        _retirement.Drain(forceAll: false);
        _texelBufferViews.Drain(forceAll: false);
    }

    private void FlushEligibleDeferredDestroyTextures()
    {
        if (_deferredDestroyTextures.Count == 0)
        {
            return;
        }
        int write = 0;
        for (int i = 0; i < _deferredDestroyTextures.Count; i++)
        {
            var dt = _deferredDestroyTextures[i];
            bool coveredByCurrentUnfencedWait = dt.Texture.ExportedImage is { } exp && exp.ExternalWaitBatch == _batch.Sequence;
            if (coveredByCurrentUnfencedWait)
            {
                _deferredDestroyTextures[write++] = dt;
            }
            else
            {
                _retirement.Enqueue(new DeferredDestroyEntry
                {
                    Kind = DeferredDestroyKind.Texture,
                    LastUsedBatchSeq = Math.Max(dt.TargetBatchSeq, dt.Texture.ExportedImage?.ExternalWaitBatch ?? 0UL),
                    Texture = dt.Texture
                });
            }
        }
        if (write < _deferredDestroyTextures.Count)
        {
            _deferredDestroyTextures.RemoveRange(write, _deferredDestroyTextures.Count - write);
        }
    }

    private bool IsBatchSequenceInUse(ulong batchSeq) =>
        batchSeq != 0 && ((_batch.IsOpen && batchSeq == _batch.Sequence) || _context.IsBatchSeqInFlight(batchSeq));

    public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle)
    {
        if (_disposed)
        {
            return default;
        }

        using (_context.EnterScope())
        {
            return TrimUnusedMemoryCore(level);
        }
    }

    private GpuMemoryTrimResult TrimForOomRecovery(GpuMemoryTrimLevel level)
    {
        if (_disposed)
        {
            return default;
        }
        _context.InvalidateHeapBudgetCache();
        return TrimUnusedMemoryCore(level);
    }

    private bool IsCommandSlotInUse(int slot) =>
        _context.IsSlotInFlight(slot)
        || _context.IsTransferSlotInUse(slot)
        || (_batch.IsOpen && slot == _context.ActiveCommandSlot);

    private GpuMemoryTrimResult TrimUnusedMemoryCore(GpuMemoryTrimLevel level)
    {
        int retiredBefore = _retirement.Reclaimed;
        long allocatedBytesBefore = _context.AllocatedMemoryBytes;
        bool releaseAllIdle = level >= GpuMemoryTrimLevel.Moderate;
        bool aggressive = level >= GpuMemoryTrimLevel.Aggressive;
        bool isEmergencyOom = level == GpuMemoryTrimLevel.EmergencyOom;

        PollDeferredDestructionsCore(submitIfStranded: aggressive && !isEmergencyOom);

        int releasedResources = 0;

        var (_, ringChunks) = _uploads.TrimIdleChunks(
            releaseAllIdle,
            PersistRingBackedBuffersForSlot,
            IsCommandSlotInUse,
            HasLiveRingBackedBufferForSlot);
        releasedResources += ringChunks;

        var (_, tempCount) = _targets.TrimTempTexturePool(releaseAllIdle, IsBatchSequenceInUse);
        releasedResources += tempCount;

        if (releaseAllIdle)
        {
            var (_, bufCount) = TrimIdleDynamicBufferResources(aggressive, allowShrinkReallocation: !isEmergencyOom);
            releasedResources += bufCount;

            if (!_batch.IsOpen)
            {
                var (_, syncCount) = _readback.Trim(_context, releaseCompletely: aggressive);
                releasedResources += syncCount;
            }
            var (_, asyncCount) = TrimAsyncReadbackSlots(releaseCompletely: aggressive);
            releasedResources += asyncCount;

            if (!_compute.IsPending)
            {
                var (_, compCount) = _computeReadback.Trim(_context, releaseCompletely: aggressive);
                releasedResources += compCount;
            }
            var (_, appendCount) = _appendCounterReadback.Trim(_context, releaseCompletely: aggressive);
            releasedResources += appendCount;
        }

        if (aggressive)
        {
            releasedResources += _context.TrimIdleDescriptorPools();
        }

        _retirement.Drain(forceAll: false);
        var (reclaimedSlabs, _) = _context.TrimEmptyMemorySlabsWithBytes(includeLastSlab: true);
        long allocatedBytesAfter = _context.AllocatedMemoryBytes;
        long reclaimedBytes = Math.Max(0L, allocatedBytesBefore - allocatedBytesAfter);
        int drainedRetired = Math.Max(0, _retirement.Reclaimed - retiredBefore);

        return new GpuMemoryTrimResult(
            ReclaimedBytes: reclaimedBytes,
            ReleasedResources: releasedResources,
            ReclaimedSlabs: reclaimedSlabs,
            DrainedRetiredResources: drainedRetired,
            TrimmedDriverMemory: reclaimedSlabs > 0 || releasedResources > 0 || reclaimedBytes > 0);
    }

    private void OnContextSlotCompleted(int completedSlot, ulong completedBatchSeq)
    {
        // Reset the completed slot's upload ring cursors after persisting any mutable CB still pointing into it.
        if (_uploads.HasChunks(completedSlot))
        {
            PersistRingBackedBuffersForSlot(completedSlot, completedBatchSeq);
            if (!HasLiveRingBackedBufferForSlot(completedSlot))
            {
                _uploads.Rewind(completedSlot);
            }
        }

        // Advance idle hysteresis on non-active idle slots so one-off scene-load burst chunks on an
        // earlier command slot are reclaimed even when subsequent synchronous frames reuse one slot.
        for (int otherSlot = 0; otherSlot < VulkanContext.CommandRingSlots; otherSlot++)
        {
            if (otherSlot == completedSlot || !_uploads.HasChunks(otherSlot) || IsCommandSlotInUse(otherSlot))
            {
                continue;
            }
            PersistRingBackedBuffersForSlot(otherSlot);
            if (!HasLiveRingBackedBufferForSlot(otherSlot))
            {
                _uploads.TickIdleSlotReclaim(otherSlot);
            }
        }

        _retirement.Drain(forceAll: false);
        _texelBufferViews.Drain(forceAll: false);
    }

    private bool HasLiveRingBackedBufferForSlot(int slot)
    {
        foreach (var buf in _resources.RingBackedBuffers)
        {
            if (buf.RingActiveSlot == slot && buf.RingActiveBuffer != 0)
            {
                return true;
            }
        }
        return false;
    }

    private void PersistRingBackedBuffersForSlot(int completedSlot) =>
        PersistRingBackedBuffersForSlot(completedSlot, justCompletedBatchSeq: 0UL);

    private void PersistRingBackedBuffersForSlot(int completedSlot, ulong justCompletedBatchSeq)
    {
        if (_resources.RingBackedBuffers.Count == 0)
        {
            return;
        }
        ulong pendingCompute = _compute.PendingBufferSequence;
        _scratchPersistedRingBuffers.Clear();
        foreach (var buf in _resources.RingBackedBuffers)
        {
            if (buf.RingActiveBuffer == 0)
            {
                _scratchPersistedRingBuffers.Add(buf);
                continue;
            }
            if (buf.RingActiveSlot == completedSlot)
            {
                // On synchronous submits, OnContextSlotCompleted runs after the GPU wait finishes
                // and before VulkanCommandBatch.Close() clears _batch.IsOpen; treat justCompletedBatchSeq as retired.
                bool inUseByGraphics = (justCompletedBatchSeq == 0UL || buf.LastUsedInBatchSeq != justCompletedBatchSeq)
                    && IsBatchSequenceInUse(buf.LastUsedInBatchSeq);
                if (inUseByGraphics || IsBufferUsedByCompute(buf, pendingCompute))
                {
                    continue;
                }
                if (buf.MappedPtr != null)
                {
                    if (buf.RingCpuShadow != null && buf.RingCpuShadowLength > 0)
                    {
                        ulong copyLen = Math.Min((ulong)buf.RingCpuShadowLength, buf.AllocatedSize);
                        fixed (byte* pShadow = buf.RingCpuShadow)
                        {
                            Buffer.MemoryCopy(pShadow, buf.MappedPtr, buf.AllocatedSize, copyLen);
                        }
                        if (buf.Kind == PreviewBufferKind.Constant && copyLen < buf.AllocatedSize)
                        {
                            ClearNativeBytes((byte*)buf.MappedPtr + copyLen, buf.AllocatedSize - copyLen);
                        }
                        if (buf.Kind == PreviewBufferKind.Constant)
                        {
                            buf.ByteSize = (long)Math.Min(buf.AllocatedSize, (ulong)long.MaxValue);
                        }
                    }
                    else if (buf.RingMappedPtr != null && buf.RingDataBytes > 0)
                    {
                        ulong copyLen = Math.Min((ulong)buf.RingDataBytes, buf.AllocatedSize);
                        Buffer.MemoryCopy(buf.RingMappedPtr, buf.MappedPtr, buf.AllocatedSize, copyLen);
                        if (buf.Kind == PreviewBufferKind.Constant && copyLen < buf.AllocatedSize)
                        {
                            ClearNativeBytes((byte*)buf.MappedPtr + copyLen, buf.AllocatedSize - copyLen);
                        }
                        if (buf.Kind == PreviewBufferKind.Constant)
                        {
                            buf.ByteSize = (long)Math.Min(buf.AllocatedSize, (ulong)long.MaxValue);
                        }
                    }
                }
                buf.RingActiveSlot = -1;
                buf.RingActiveBuffer = 0;
                buf.RingActiveOffset = 0;
                buf.RingMappedPtr = null;
                buf.RingDataBytes = 0;
                buf.RingCpuShadowLength = 0;
                _scratchPersistedRingBuffers.Add(buf);
                MarkSetsForBufferDirty(buf.Handle);
            }
        }
        for (int i = 0; i < _scratchPersistedRingBuffers.Count; i++)
        {
            _resources.RingBackedBuffers.Remove(_scratchPersistedRingBuffers[i]);
        }
        _scratchPersistedRingBuffers.Clear();
    }

    private void SubmitPendingCommands(bool waitForCompletion)
    {
        if (!_batch.IsOpen && _texturesWithPendingClear.Count == 0)
        {
            if (_deferredDestroyTextures.Count > 0)
            {
                FlushEligibleDeferredDestroyTextures();
            }
            if (_deferredDestroyTextures.Count > 0 ||
                _context.HasPendingPrePassTransfers ||
                (waitForCompletion && _context.HasPendingUnfencedWait))
            {
                EnsureBatchRecording();
                EndActiveRenderPass();
                _batch.Submit(waitForCompletion);
                RetireBatch();
                return;
            }
            _ = _compute.TryPollComplete();
            _context.PollCompletedSlots();
            _retirement.Drain(forceAll: false);
            return;
        }

        MaterializeAllPendingClears();
        if (!_batch.IsOpen)
        {
            return;
        }

        EndActiveRenderPass();
        _batch.Submit(waitForCompletion);
        RetireBatch();
    }

    private void RetireBatch()
    {
        if (_deferredDestroyTextures.Count > 0)
        {
            for (int i = 0; i < _deferredDestroyTextures.Count; i++)
            {
                var dt = _deferredDestroyTextures[i];
                _retirement.Enqueue(new DeferredDestroyEntry
                {
                    Kind = DeferredDestroyKind.Texture,
                    LastUsedBatchSeq = Math.Max(_batch.Sequence, dt.TargetBatchSeq),
                    Texture = dt.Texture
                });
            }
            _deferredDestroyTextures.Clear();
        }
        _context.PollCompletedSlots();
        _retirement.Drain(forceAll: false);
        _texelBufferViews.Drain(forceAll: false);
        _batch.Advance();
    }

    public void Flush()
    {
        WaitForCompute();
        FlushPendingCommands();
        if (_deferredDestroyTextures.Count > 0)
        {
            int write = 0;
            for (int i = 0; i < _deferredDestroyTextures.Count; i++)
            {
                var entry = _deferredDestroyTextures[i];
                ulong targetSeq = entry.TargetBatchSeq;
                if (targetSeq != 0)
                {
                    _context.WaitForCoveringBatchSequence(targetSeq);
                }
                else if (_context.HasPendingUnfencedWait)
                {
                    _context.WaitQueueIdle();
                }
                bool stillPending = targetSeq != 0
                    ? _context.IsBatchSeqInFlight(targetSeq) || (_batch.IsOpen && targetSeq == _batch.Sequence)
                    : _context.HasPendingUnfencedWait;
                if (!stillPending)
                {
                    _retirement.DestroyTextureResource(entry.Texture);
                }
                else
                {
                    _deferredDestroyTextures[write++] = entry;
                }
            }
            if (write < _deferredDestroyTextures.Count)
            {
                _deferredDestroyTextures.RemoveRange(write, _deferredDestroyTextures.Count - write);
            }
        }
        _context.PollCompletedSlots();
        _retirement.WaitForPendingBatchSequences();
        _retirement.Drain(forceAll: false);
        _texelBufferViews.Drain(forceAll: false);
        if (_context.HasPendingUnfencedWait)
        {
            _context.WaitForCoveringBatchSequence(_context.UnfencedWaitBatchSeq);
        }
    }
}
