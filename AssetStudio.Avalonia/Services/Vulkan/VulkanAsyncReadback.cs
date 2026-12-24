using System;
using System.Collections.Generic;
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
        internal ulong Batch;
        internal List<VkTextureResource>? TemporaryTextures;
    }

    private readonly ReadbackSlot[] _asyncReadbacks = [new(), new()];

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
        if (_compute.IsPending)
            throw new InvalidOperationException("Complete the pending compute dispatch before requesting readback.");

        int index = _asyncReadbacks[0].Batch == 0 ? 0 : 1;
        var slot = _asyncReadbacks[index];
        if (slot.Batch != 0 || !_context.CanBeginOneShot()) return false;

        int bytes = checked(width * height * 4);
        slot.Staging.EnsureCapacity(_context, bytes, "vkMapMemory(AsyncReadback)");
        if (_deferredDestroyTextures.Count != 0)
        {
            slot.TemporaryTextures ??= new();
            slot.TemporaryTextures.EnsureCapacity(_deferredDestroyTextures.Count);
        }

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        MaterializePendingClear(src);
        _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
        var region = new VkBufferImageCopy
        {
            ImageSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, LayerCount = 1 },
            ImageExtent = new VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 }
        };
        _dev.CmdCopyImageToBuffer(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, slot.Staging.Buffer, 1, &region);
        var barrier = new VkMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_HOST_READ_BIT
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT,
            0, 1, &barrier, 0, null, 0, null);
        src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        src.LastUsedInBatchSeq = _batch.Sequence;

        slot.CommandSlot = _batch.SubmitReadback();
        slot.ByteCount = bytes;
        slot.Batch = _batch.Sequence;
        _batch.Advance();
        if (_deferredDestroyTextures.Count != 0)
        {
            for (int i = 0; i < _deferredDestroyTextures.Count; i++)
            {
                slot.TemporaryTextures!.Add(_deferredDestroyTextures[i].Texture);
            }
            _deferredDestroyTextures.Clear();
        }
        ticket = new VulkanReadbackTicket(slot, index, slot.Batch, bytes);
        return true;
    }

    internal bool TryCompleteRgba8Readback(VulkanReadbackTicket ticket, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)ticket.Slot >= _asyncReadbacks.Length || ticket.Batch == 0)
            throw new ArgumentException("Invalid Vulkan readback ticket.", nameof(ticket));
        var slot = _asyncReadbacks[ticket.Slot];
        if (!ReferenceEquals(ticket.Owner, slot) || slot.Batch != ticket.Batch ||
            ticket.ByteCount != slot.ByteCount)
            throw new ArgumentException("Foreign or expired Vulkan readback ticket.", nameof(ticket));
        if (destination.Length < ticket.ByteCount)
            throw new ArgumentException("The destination is too small for this readback.", nameof(destination));
        if (!_context.TryCompleteSubmit(slot.CommandSlot, slot.Batch)) return false;

        new ReadOnlySpan<byte>(slot.Staging.Mapped, ticket.ByteCount).CopyTo(destination);
        ReleaseTemporaryTextures(slot);
        slot.Staging.RecordCompletedUse(_context, ticket.ByteCount, "vkMapMemory(AsyncReadbackShrink)");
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
            if (slot.Batch != 0)
            {
                continue;
            }
            var (bytes, count) = slot.Staging.Trim(_context, releaseCompletely);
            reclaimed += bytes;
            released += count;
        }
        return (reclaimed, released);
    }

    private void ReleaseTemporaryTextures(ReadbackSlot slot)
    {
        if (slot.TemporaryTextures == null) return;
        foreach (var texture in slot.TemporaryTextures) _retirement.DestroyTextureResource(texture);
        slot.TemporaryTextures.Clear();
    }

    private void ReleaseReadbackSlot(ReadbackSlot slot)
    {
        ReleaseTemporaryTextures(slot);
        slot.Staging.Release(_context);
        slot.Batch = 0;
    }
}
