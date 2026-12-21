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

    internal void Release()
    {
        foreach (var ring in _uploadRingsBySlot)
        {
            foreach (var chunk in ring.Chunks)
                retirement.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            ring.Chunks.Clear();
        }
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
            ulong aligned = VulkanTextureFormats.AlignUp(chunk.Cursor, reqAlign);
            if (aligned + reqSize <= chunk.Size)
            {
                chunk.Cursor = aligned + reqSize;
                ring.ActiveChunkIndex = i;
                return new UploadRingSlice(chunk.Buffer, aligned, (nint)((byte*)chunk.MappedPtr + aligned), slot);
            }
        }

        ulong chunkBytes = Math.Max(DefaultUploadRingChunkBytes, VulkanTextureFormats.AlignUp(reqSize, reqAlign));
        if (ring.Chunks.Count > 0)
        {
            ulong prev = ring.Chunks[^1].Size;
            chunkBytes = Math.Max(chunkBytes, Math.Min(prev * 2UL, 64UL * 1024UL * 1024UL));
        }

        const uint ringUsage =
            VK_BUFFER_USAGE_TRANSFER_SRC_BIT |
            VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT |
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT |
            VK_BUFFER_USAGE_VERTEX_BUFFER_BIT |
            VK_BUFFER_USAGE_INDEX_BUFFER_BIT;
        context.CreateBufferSuballocated(
            chunkBytes,
            ringUsage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong buf,
            out var alloc);
        var newChunk = new UploadRingChunk(buf, alloc, chunkBytes)
        {
            Cursor = reqSize
        };
        ring.Chunks.Add(newChunk);
        ring.ActiveChunkIndex = ring.Chunks.Count - 1;
        return new UploadRingSlice(newChunk.Buffer, 0UL, (nint)newChunk.MappedPtr, slot);
    }
}
