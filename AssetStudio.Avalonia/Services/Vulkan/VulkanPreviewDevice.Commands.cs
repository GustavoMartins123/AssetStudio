using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private readonly List<VkTextureResource> _deferredDestroyTextures = new();

    private nint EnsureBatchRecording()
    {
        if (!_batch.IsOpen) WaitForCompute();
        return _batch.Begin();
    }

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

    internal long AllocatedMemoryBytes => _disposed ? 0L : _context.AllocatedMemoryBytes;

    internal int TrimUnusedMemory()
    {
        if (_disposed)
        {
            return 0;
        }

        using (_context.EnterScope())
        {
            _context.PollCompletedSlots();
            _retirement.Drain(forceAll: false);
            return _context.TrimEmptyMemorySlabs();
        }
    }

    private void OnContextSlotCompleted(int completedSlot, ulong completedBatchSeq)
    {
        // Reset the completed slot's upload ring cursors after persisting any mutable CB still pointing into it.
        if (_uploads.HasChunks(completedSlot))
        {
            PersistRingBackedBuffersForSlot(completedSlot);
            _uploads.Rewind(completedSlot);
        }
        _retirement.Drain(forceAll: false);
    }

    private void PersistRingBackedBuffersForSlot(int completedSlot)
    {
        foreach (var buf in _resources.Buffers.Values)
        {
            if (buf.RingActiveSlot == completedSlot && buf.RingActiveBuffer != 0)
            {
                if (buf.MappedPtr != null && buf.RingMappedPtr != null && buf.RingDataBytes > 0)
                {
                    int copyLen = Math.Min(buf.RingDataBytes, checked((int)buf.AllocatedSize));
                    new ReadOnlySpan<byte>(buf.RingMappedPtr, copyLen).CopyTo(new Span<byte>(buf.MappedPtr, copyLen));
                }
                buf.RingActiveSlot = -1;
                buf.RingActiveBuffer = 0;
                buf.RingActiveOffset = 0;
                buf.RingMappedPtr = null;
                buf.RingDataBytes = 0;
                _bindingGeneration++;
            }
        }
    }

    private void SubmitPendingCommands(bool waitForCompletion)
    {
        if (!_batch.IsOpen && _texturesWithPendingClear.Count == 0)
        {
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
                    LastUsedBatchSeq = _batch.Sequence,
                    Texture = dt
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
        _context.WaitAllInFlightSubmits();
        if (_deferredDestroyTextures.Count > 0)
        {
            _context.WaitQueueIdle();
            for (int i = 0; i < _deferredDestroyTextures.Count; i++)
            {
                _retirement.DestroyTextureResource(_deferredDestroyTextures[i]);
            }
            _deferredDestroyTextures.Clear();
        }
        _retirement.Drain(forceAll: true);
    }
}
