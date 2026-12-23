using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly unsafe struct UploadRingSlice(ulong buffer, ulong offset, nint mappedAddress, int slot)
{
    public ulong Buffer { get; } = buffer;
    public ulong Offset { get; } = offset;
    public nint MappedAddress { get; } = mappedAddress;
    public void* MappedPtr => (void*)MappedAddress;
    public int Slot { get; } = slot;
}

internal sealed unsafe class VulkanUploadRing(VulkanContext context, VulkanResourceRetirement retirement)
{
    // Per-command-slot host-coherent bump-allocated upload/CB ring (lazy, dynamically growing with zero artificial caps)
    private sealed class UploadRingChunk(ulong buffer, VulkanMemoryAllocation allocation, ulong size)
    {
        public ulong Buffer { get; } = buffer;
        public VulkanMemoryAllocation Allocation { get; } = allocation;
        public ulong Size { get; } = size;
        public void* MappedPtr => Allocation.MappedPtr;
        public ulong Cursor;
    }

    private sealed class SlotUploadRing
    {
        public List<UploadRingChunk> Chunks { get; } = new();
        public int ActiveChunkIndex;
    }

    private const ulong DefaultUploadRingChunkBytes = 4UL * 1024UL * 1024UL;
    private readonly SlotUploadRing[] _uploadRingsBySlot = CreateSlots();
    private ulong _totalAllocatedBytes;
    private int _chunkCount;

    internal long TotalAllocatedBytes => (long)Math.Min(_totalAllocatedBytes, (ulong)long.MaxValue);
    internal int ChunkCount => _chunkCount;

    private static SlotUploadRing[] CreateSlots()
    {
        var slots = new SlotUploadRing[VulkanContext.CommandRingSlots];
        for (int i = 0; i < slots.Length; i++) slots[i] = new SlotUploadRing();
        return slots;
    }

    internal bool HasChunks(int slot) => _uploadRingsBySlot[slot].Chunks.Count > 0;

    internal void Rewind(int slot)
    {
        var ring = _uploadRingsBySlot[slot];
        foreach (var chunk in ring.Chunks) chunk.Cursor = 0;
        ring.ActiveChunkIndex = 0;
    }

    internal (long ReclaimedBytes, int ReleasedChunks) TrimIdleChunks(
        bool releaseAllIdle,
        Action<int>? persistSlot = null,
        Func<int, bool>? isSlotInUse = null,
        Func<int, bool>? hasLiveRingUsers = null)
    {
        ulong reclaimed = 0UL;
        int released = 0;
        for (int slot = 0; slot < _uploadRingsBySlot.Length; slot++)
        {
            if (context.IsSlotInFlight(slot) || (isSlotInUse?.Invoke(slot) ?? false))
            {
                continue;
            }
            var ring = _uploadRingsBySlot[slot];
            if (ring.Chunks.Count == 0)
            {
                continue;
            }

            persistSlot?.Invoke(slot);
            if (hasLiveRingUsers?.Invoke(slot) ?? false)
            {
                continue;
            }
            int keepCount = releaseAllIdle ? 0 : 1;
            for (int i = ring.Chunks.Count - 1; i >= keepCount; i--)
            {
                var chunk = ring.Chunks[i];
                ring.Chunks.RemoveAt(i);
                reclaimed = ulong.MaxValue - reclaimed < chunk.Size ? ulong.MaxValue : reclaimed + chunk.Size;
                _totalAllocatedBytes = _totalAllocatedBytes > chunk.Size ? _totalAllocatedBytes - chunk.Size : 0UL;
                if (_chunkCount > 0)
                {
                    _chunkCount--;
                }
                released++;
                retirement.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            }

            foreach (var remaining in ring.Chunks)
            {
                remaining.Cursor = 0;
            }
            ring.ActiveChunkIndex = 0;
        }
        return ((long)Math.Min(reclaimed, (ulong)long.MaxValue), released);
    }

    internal void Release()
    {
        foreach (var ring in _uploadRingsBySlot)
        {
            foreach (var chunk in ring.Chunks)
                retirement.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            ring.Chunks.Clear();
            ring.ActiveChunkIndex = 0;
        }
        _totalAllocatedBytes = 0UL;
        _chunkCount = 0;
    }

    internal UploadRingSlice Allocate(ulong byteCount, ulong alignment)
    {
        int slot = context.PrepareCommandSlot();
        var ring = _uploadRingsBySlot[slot];
        ulong reqSize = Math.Max(4UL, byteCount);
        ulong reqAlign = Math.Max(16UL, alignment);

        for (int i = ring.ActiveChunkIndex; i < ring.Chunks.Count; i++)
        {
            var chunk = ring.Chunks[i];
            if (VulkanMemoryAllocator.TryAlignUp(chunk.Cursor, reqAlign, out ulong aligned) &&
                aligned <= chunk.Size &&
                reqSize <= chunk.Size - aligned)
            {
                chunk.Cursor = aligned + reqSize;
                ring.ActiveChunkIndex = i;
                return new UploadRingSlice(chunk.Buffer, aligned, (nint)((byte*)chunk.MappedPtr + aligned), slot);
            }
        }

        ulong alignedReq = VulkanMemoryAllocator.AlignUp(reqSize, reqAlign);
        ulong minChunkBytes = Math.Max(DefaultUploadRingChunkBytes, alignedReq);
        ulong chunkBytes = ring.Chunks.Count > 0
            ? ComputeAutoGrowTargetBytes(ring.Chunks[^1].Size, minChunkBytes)
            : minChunkBytes;

        const uint ringUsage =
            VK_BUFFER_USAGE_TRANSFER_SRC_BIT |
            VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT |
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT |
            VK_BUFFER_USAGE_VERTEX_BUFFER_BIT |
            VK_BUFFER_USAGE_INDEX_BUFFER_BIT;
        ulong attemptBytes = chunkBytes;
        ulong buf = 0UL;
        VulkanMemoryAllocation alloc = default;
        while (true)
        {
            try
            {
                context.CreateBufferSuballocated(
                    attemptBytes,
                    ringUsage,
                    VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                    out buf,
                    out alloc);
                chunkBytes = attemptBytes;
                break;
            }
            catch (GpuMemoryAllocationException) when (attemptBytes > minChunkBytes)
            {
                ulong halved = attemptBytes / 2UL;
                attemptBytes = halved < minChunkBytes ? minChunkBytes : halved;
            }
        }
        var newChunk = new UploadRingChunk(buf, alloc, chunkBytes)
        {
            Cursor = reqSize
        };
        ring.Chunks.Add(newChunk);
        ring.ActiveChunkIndex = ring.Chunks.Count - 1;
        _totalAllocatedBytes = ulong.MaxValue - _totalAllocatedBytes < chunkBytes ? ulong.MaxValue : _totalAllocatedBytes + chunkBytes;
        _chunkCount++;
        return new UploadRingSlice(newChunk.Buffer, 0UL, (nint)newChunk.MappedPtr, slot);
    }

    private ulong ComputeAutoGrowTargetBytes(ulong prevChunkBytes, ulong minChunkBytes)
    {
        if (prevChunkBytes == 0UL)
        {
            return minChunkBytes;
        }

        ulong doubled = prevChunkBytes <= ulong.MaxValue / 2UL ? prevChunkBytes * 2UL : ulong.MaxValue;
        ulong heapSize = ResolveHostVisibleHeapSize();
        if (heapSize > 0UL)
        {
            ulong heapTarget = VulkanMemoryAllocator.RoundDownPowerOfTwo(Math.Max(DefaultUploadRingChunkBytes, heapSize / 16UL));
            ulong autoGrow = Math.Min(doubled, heapTarget);
            return Math.Max(minChunkBytes, autoGrow);
        }

        return Math.Max(minChunkBytes, doubled);
    }

    private ulong ResolveHostVisibleHeapSize()
    {
        var props = context.MemoryProperties;
        uint typeCount = Math.Min(props.MemoryTypeCount, 32u);
        uint heapCount = Math.Min(props.MemoryHeapCount, 16u);
        const uint requiredFlags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
        for (uint i = 0; i < typeCount; i++)
        {
            var memType = props.MemoryTypes[(int)i];
            if ((memType.PropertyFlags & requiredFlags) == requiredFlags && memType.HeapIndex < heapCount)
            {
                ulong size = props.MemoryHeaps[(int)memType.HeapIndex].Size;
                if (size > 0UL)
                {
                    return size;
                }
            }
        }
        return 0UL;
    }
}
