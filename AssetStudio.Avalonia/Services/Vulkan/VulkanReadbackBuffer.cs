using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>Owns a single persistently mapped staging buffer. Resize only after the previous copy completed.</summary>
internal sealed unsafe class VulkanReadbackBuffer
{
    private const long MinBucketAlignmentBytes = 256L;
    private const int ShrinkHysteresisUses = 30;

    internal ulong Buffer { get; private set; }
    private VulkanMemoryAllocation _allocation;
    internal void* Mapped => _allocation.MappedPtr;
    internal long Capacity { get; private set; }
    internal long BackingCapacity { get; private set; }
    private long _peakRecentBytes;
    private int _consecutiveUndersizedUses;

    internal void EnsureCapacity(VulkanContext context, long bytes, string operation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);

        if (BackingCapacity >= bytes)
        {
            TrackUsageAndMaybeShrink(context, bytes, operation);
            if (bytes > Capacity)
            {
                Capacity = bytes;
            }
            return;
        }

        long bucketed = GpuBufferGrowthPolicy.ComputeBucketedCapacity(bytes, BackingCapacity, MinBucketAlignmentBytes);
        long nextBacking = bucketed >= bytes ? bucketed : bytes;

        // Release the idle previous buffer before allocating the larger replacement to avoid a 2x peak VRAM spike.
        Release(context);
        context.CreateBufferDedicated(
            (ulong)nextBacking,
            VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VulkanMemoryDomain.HostCachedReadback,
            out ulong buffer,
            out var allocation,
            priority: 0.3f);
        if (allocation.MappedPtr == null)
        {
            context.Api.DestroyBuffer(context.Device, buffer, null);
            context.FreeSuballocation(allocation);
            throw new InvalidOperationException($"Vulkan {operation} returned a null pointer.");
        }

        Buffer = buffer;
        _allocation = allocation;
        Capacity = bytes;
        BackingCapacity = nextBacking;
        _peakRecentBytes = bytes;
        _consecutiveUndersizedUses = 0;
    }

    internal void InvalidateAfterGpuWrite(VulkanContext context, ulong offset = 0UL, ulong size = VK_WHOLE_SIZE)
    {
        if (_allocation.IsValid)
        {
            context.InvalidateHostMemoryRange(in _allocation, offset, size);
        }
    }

    internal void RecordCompletedUse(VulkanContext context, long bytesUsed, string operation)
    {
        if (bytesUsed <= 0 || BackingCapacity <= 0)
        {
            return;
        }
        TrackUsageAndMaybeShrink(context, bytesUsed, operation);
    }

    private void TrackUsageAndMaybeShrink(VulkanContext context, long bytesUsed, string operation)
    {
        if (bytesUsed <= BackingCapacity / 4L)
        {
            _consecutiveUndersizedUses++;
            _peakRecentBytes = _consecutiveUndersizedUses == 1
                ? bytesUsed
                : Math.Max(_peakRecentBytes, bytesUsed);
            if (GpuBufferGrowthPolicy.ShouldShrinkOversized(BackingCapacity, _peakRecentBytes, _consecutiveUndersizedUses, ShrinkHysteresisUses))
            {
                long shrunk = GpuBufferGrowthPolicy.ComputeShrunkCapacity(BackingCapacity, _peakRecentBytes, MinBucketAlignmentBytes);
                long minBacking = Math.Min(Math.Max(bytesUsed, 256L), BackingCapacity);
                long targetBacking = Math.Clamp(shrunk, minBacking, BackingCapacity);
                if (targetBacking < BackingCapacity)
                {
                    ResizeTo(context, targetBacking, Math.Max(bytesUsed, _peakRecentBytes), operation);
                }
                _peakRecentBytes = bytesUsed;
                _consecutiveUndersizedUses = 0;
            }
        }
        else
        {
            _peakRecentBytes = bytesUsed;
            _consecutiveUndersizedUses = 0;
        }
    }

    internal (long ReclaimedBytes, int ReleasedCount) Trim(VulkanContext context, bool releaseCompletely)
    {
        if (Buffer == 0)
        {
            return (0L, 0);
        }

        if (releaseCompletely)
        {
            long freed = (long)Math.Min(_allocation.Size, (ulong)long.MaxValue);
            Release(context);
            return (freed, 1);
        }

        if (_consecutiveUndersizedUses > 0 && _peakRecentBytes > 0 && _peakRecentBytes <= long.MaxValue / 2L && BackingCapacity > _peakRecentBytes * 2L)
        {
            long shrunk = GpuBufferGrowthPolicy.ComputeShrunkCapacity(BackingCapacity, _peakRecentBytes, MinBucketAlignmentBytes);
            long minBacking = Math.Min(256L, BackingCapacity);
            long targetBacking = Math.Clamp(shrunk, minBacking, BackingCapacity);
            if (targetBacking < BackingCapacity)
            {
                long oldBytes = (long)Math.Min(_allocation.Size, (ulong)long.MaxValue);
                ResizeTo(context, targetBacking, _peakRecentBytes, "vkMapMemory(ReadbackShrink)");
                long newBytes = (long)Math.Min(_allocation.Size, (ulong)long.MaxValue);
                return (Math.Max(0L, oldBytes - newBytes), 1);
            }
        }

        return (0L, 0);
    }

    private void ResizeTo(VulkanContext context, long newBackingBytes, long newLogicalCapacity, string operation)
    {
        Release(context);
        context.CreateBufferDedicated(
            (ulong)newBackingBytes,
            VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VulkanMemoryDomain.HostCachedReadback,
            out ulong buffer,
            out var allocation,
            priority: 0.3f);
        if (allocation.MappedPtr == null)
        {
            context.Api.DestroyBuffer(context.Device, buffer, null);
            context.FreeSuballocation(allocation);
            throw new InvalidOperationException($"Vulkan {operation} returned a null pointer.");
        }

        Buffer = buffer;
        _allocation = allocation;
        Capacity = newLogicalCapacity;
        BackingCapacity = newBackingBytes;
    }

    internal void Release(VulkanContext context)
    {
        if (Buffer != 0) context.Api.DestroyBuffer(context.Device, Buffer, null);
        if (_allocation.IsValid) context.FreeSuballocation(_allocation);
        Buffer = 0;
        _allocation = default;
        Capacity = 0;
        BackingCapacity = 0;
        _peakRecentBytes = 0;
        _consecutiveUndersizedUses = 0;
    }
}
