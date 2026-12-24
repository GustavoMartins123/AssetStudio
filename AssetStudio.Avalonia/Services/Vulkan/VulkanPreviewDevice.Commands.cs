using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private readonly record struct DeferredDestroyTexture(VkTextureResource Texture, ulong TargetBatchSeq);
    private readonly List<DeferredDestroyTexture> _deferredDestroyTextures = new();

    private nint EnsureBatchRecording() => _batch.Begin();

    private void EndActiveRenderPass()
    {
        if (!_inRenderPass)
        {
            return;
        }
        _dev.CmdEndRenderPass(_batch.Command);
        _inRenderPass = false;
        _activeRpHandle = 0;
        _activeFbHandle = 0;
        _activeFbWidth = _activeFbHeight = _activeFbLayers = 0;
        _passState.Reset();
    }

    internal void FlushPendingCommands() => SubmitPendingCommands(waitForCompletion: true);

    internal void SubmitOffscreenFrame() => SubmitPendingCommands(waitForCompletion: false);

    internal bool IsBatchOpen => _batch.IsOpen;
    internal ulong CurrentBatchSequence => _batch.Sequence;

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
    }

    private void PollDeferredDestructionsCore(bool submitIfStranded)
    {
        _context.PollCompletedSlots();
        FlushEligibleDeferredDestroyTextures();
        if (submitIfStranded && _deferredDestroyTextures.Count > 0 && !_batch.IsOpen && _texturesWithPendingClear.Count == 0)
        {
            // Attach a real fence to stranded fence-less waits so they can retire without blocking forever.
            EnsureBatchRecording();
            EndActiveRenderPass();
            _batch.Submit(waitForCompletion: false);
            RetireBatch();
            return;
        }
        _retirement.Drain(forceAll: false);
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

    private GpuMemoryTrimResult TrimForOomRecovery(GpuMemoryTrimLevel level) =>
        _disposed ? default : TrimUnusedMemoryCore(level);

    private bool IsCommandSlotInUse(int slot) =>
        _context.IsSlotInFlight(slot) || (_batch.IsOpen && slot == _context.ActiveCommandSlot);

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
            PersistRingBackedBuffersForSlot(completedSlot);
            if (!HasLiveRingBackedBufferForSlot(completedSlot))
            {
                _uploads.Rewind(completedSlot);
            }
        }
        _retirement.Drain(forceAll: false);
    }

    private bool HasLiveRingBackedBufferForSlot(int slot)
    {
        foreach (var buf in _resources.Buffers.Values)
        {
            if (buf.RingActiveSlot == slot && buf.RingActiveBuffer != 0)
            {
                return true;
            }
        }
        return false;
    }

    private void PersistRingBackedBuffersForSlot(int completedSlot)
    {
        ulong pendingCompute = _compute.PendingBufferSequence;
        bool anyChanged = false;
        foreach (var buf in _resources.Buffers.Values)
        {
            if (buf.RingActiveSlot == completedSlot && buf.RingActiveBuffer != 0)
            {
                if (IsBatchSequenceInUse(buf.LastUsedInBatchSeq) || IsBufferUsedByCompute(buf, pendingCompute))
                {
                    continue;
                }
                if (buf.MappedPtr != null && buf.RingMappedPtr != null && buf.RingDataBytes > 0)
                {
                    ulong copyLen = Math.Min((ulong)buf.RingDataBytes, buf.AllocatedSize);
                    Buffer.MemoryCopy(buf.RingMappedPtr, buf.MappedPtr, buf.AllocatedSize, copyLen);
                    if (buf.Kind == PreviewBufferKind.Constant && copyLen < buf.AllocatedSize)
                    {
                        ClearNativeBytes((byte*)buf.MappedPtr + copyLen, buf.AllocatedSize - copyLen);
                    }
                    if (buf.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource)
                    {
                        buf.ByteSize = (long)Math.Min(buf.AllocatedSize, (ulong)long.MaxValue);
                    }
                }
                buf.RingActiveSlot = -1;
                buf.RingActiveBuffer = 0;
                buf.RingActiveOffset = 0;
                buf.RingMappedPtr = null;
                buf.RingDataBytes = 0;
                anyChanged = true;
            }
        }
        if (anyChanged)
        {
            MarkBufferSetsDirty();
        }
    }

    private void SubmitPendingCommands(bool waitForCompletion)
    {
        if (!_batch.IsOpen && _texturesWithPendingClear.Count == 0)
        {
            if (_deferredDestroyTextures.Count > 0)
            {
                FlushEligibleDeferredDestroyTextures();
                if (_deferredDestroyTextures.Count > 0)
                {
                    EnsureBatchRecording();
                    EndActiveRenderPass();
                    _batch.Submit(waitForCompletion);
                    RetireBatch();
                    return;
                }
            }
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
        if (_context.HasPendingUnfencedWait)
        {
            _context.WaitForCoveringBatchSequence(_context.UnfencedWaitBatchSeq);
        }
    }
}
