using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanReadbackTicket(
    object Owner, int Slot, ulong Batch, int ByteCount);

internal sealed unsafe partial class VulkanPreviewDevice
{
    private sealed class ReadbackSlot
    {
        internal readonly VulkanReadbackBuffer Staging = new();
        internal int ByteCount;
        internal int CommandSlot;
        internal ulong CopySignal;
        internal ulong Batch;
        internal bool Discarded;
    }

    private readonly ReadbackSlot[] _asyncReadbacks = [new(), new()];
    internal int AsyncReadbackCapacity => _asyncReadbacks.Length;
    internal long QueuedRgba8Readbacks { get; private set; }
    internal long DiscardedRgba8Readbacks { get; private set; }
    internal long CollectedRgba8ReadbackBytes { get; private set; }
    private ulong _completedReadbackBatch;

    private bool ReadbackSlotAvailable(ReadbackSlot slot)
    {
        if (slot.Batch == 0) return true;
        if (!slot.Discarded || !_context.TryCompleteSubmit(slot.CommandSlot, slot.Batch)) return false;
        _completedReadbackBatch = Math.Max(_completedReadbackBatch, slot.Batch);
        slot.Batch = 0;
        slot.Discarded = false;
        return true;
    }

    internal ulong PollCompletedReadbackBatch()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var slot in _asyncReadbacks)
            if (slot.Discarded) _ = ReadbackSlotAvailable(slot);
        return _completedReadbackBatch;
    }

    private int FindReadbackSlot()
    {
        for (int i = 0; i < _asyncReadbacks.Length; i++)
            if (ReadbackSlotAvailable(_asyncReadbacks[i])) return i;
        return -1;
    }

    internal bool CanBeginViewportAfterDiscard(out bool pendingDiscard)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool available = false;
        pendingDiscard = false;
        foreach (var slot in _asyncReadbacks)
        {
            available |= ReadbackSlotAvailable(slot);
            pendingDiscard |= slot.Discarded;
        }
        return available && _context.CanBeginOneShot();
    }

    // A completed copy remains reserved until its ticket is consumed.
    internal bool TryQueueRgba8Readback(GpuTextureHandle source, int width, int height, out VulkanReadbackTicket ticket)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ticket = default;
        var src = _resources.GetTexture(source);
        if (width <= 0 || width > src.Desc.Width) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0 || height > src.Desc.Height) throw new ArgumentOutOfRangeException(nameof(height));
        if (src.SampleCountBits != VK_SAMPLE_COUNT_1_BIT || src.Format.VkFormat != VK_FORMAT_R8G8B8A8_UNORM ||
            src.Desc.Format != PreviewTextureFormat.Rgba8Unorm)
            throw new NotSupportedException("Asynchronous readback requires a single-sample RGBA8 UNORM texture.");
        int index = FindReadbackSlot();
        if (index < 0 || !_context.CanBeginOneShot()) return false;
        var slot = _asyncReadbacks[index];

        int bytes = checked(width * height * 4);
        slot.Staging.EnsureCapacity(_context, bytes, "vkMapMemory(AsyncReadback)");
        if (src.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForTexture(src);
        if (src.IsUsedByCompute(_compute.PendingBufferSequence))
            SynchronizeGraphicsWithPendingCompute(VK_PIPELINE_STAGE_2_COPY_BIT);

        MaterializePendingClear(src);
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
        var region = new VkBufferImageCopy
        {
            ImageSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, LayerCount = 1 },
            ImageExtent = new VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 }
        };
        var profiler = ActiveProfiler is { IsFinalCopy: true } active ? active : null;
        profiler?.BeginTransfer(bytes);
        _dev.CmdCopyImageToBuffer(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, slot.Staging.Buffer, 1, &region);
        _context.SubmissionJournal?.RecordImageReadback(bytes);
        profiler?.EndTransfer();
        _context.EmitBufferBarrier2(
            cmd, slot.Staging.Buffer, 0, (ulong)bytes,
            VK_PIPELINE_STAGE_2_COPY_BIT,
            VK_ACCESS_2_TRANSFER_WRITE_BIT,
            VK_PIPELINE_STAGE_2_HOST_BIT,
            VK_ACCESS_2_HOST_READ_BIT);
        src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        src.LastUsedInBatchSeq = _batch.Sequence;

        (slot.CommandSlot, slot.CopySignal) = _batch.SubmitReadback();
        slot.ByteCount = bytes;
        slot.Batch = _batch.Sequence;
        // Submission can succeed even if retirement fails. Keep its staging protected
        // until the fence completes when no ticket could be returned to the caller.
        slot.Discarded = true;
        RetireBatch();
        slot.Discarded = false;
        QueuedRgba8Readbacks++;
        ticket = new VulkanReadbackTicket(slot, index, slot.Batch, bytes);
        return true;
    }

    private ReadbackSlot GetReadbackSlot(VulkanReadbackTicket ticket)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)ticket.Slot >= _asyncReadbacks.Length || ticket.Batch == 0)
            throw new ArgumentException("Invalid Vulkan readback ticket.", nameof(ticket));
        var slot = _asyncReadbacks[ticket.Slot];
        if (slot.Discarded || !ReferenceEquals(ticket.Owner, slot) || slot.Batch != ticket.Batch ||
            ticket.ByteCount != slot.ByteCount)
            throw new ArgumentException("Foreign or expired Vulkan readback ticket.", nameof(ticket));
        return slot;
    }

    // Cancellation ends CPU ownership immediately. The GPU may still be writing,
    // so only the normal completion poll can recycle or trim this allocation.
    internal void DiscardRgba8Readback(VulkanReadbackTicket ticket)
    {
        GetReadbackSlot(ticket).Discarded = true;
        DiscardedRgba8Readbacks++;
    }

    internal bool TryCompleteRgba8Readback(VulkanReadbackTicket ticket, Span<byte> destination)
    {
        var slot = GetReadbackSlot(ticket);
        if (destination.Length < ticket.ByteCount)
            throw new ArgumentException("The destination is too small for this readback.", nameof(destination));
        if (!_context.TryAcquireReadbackForHost(slot.CommandSlot, slot.Batch, slot.CopySignal)) return false;

        slot.Staging.InvalidateAfterGpuWrite(_context, 0UL, (ulong)ticket.ByteCount);
        new ReadOnlySpan<byte>(slot.Staging.Mapped, ticket.ByteCount).CopyTo(destination);
        // EnsureCapacity tracks demand at acquisition. Resizing here could
        // invalidate an outstanding ticket if the replacement allocation fails.
        CollectedRgba8ReadbackBytes += ticket.ByteCount;
        _completedReadbackBatch = Math.Max(_completedReadbackBatch, slot.Batch);
        slot.Batch = 0;
        return true;
    }

    private (long ReclaimedBytes, int ReleasedCount) TrimAsyncReadbackSlots(bool releaseCompletely)
    {
        long reclaimed = 0L;
        int released = 0;
        for (int i = 0; i < _asyncReadbacks.Length; i++)
        {
            var slot = _asyncReadbacks[i];
            if (!ReadbackSlotAvailable(slot))
            {
                continue;
            }
            var (bytes, count) = slot.Staging.Trim(_context, releaseCompletely);
            reclaimed += bytes;
            released += count;
        }
        return (reclaimed, released);
    }

    private void ReleaseReadbackSlot(ReadbackSlot slot)
    {
        slot.Staging.Release(_context);
        slot.Discarded = false;
        slot.Batch = 0;
    }
}
