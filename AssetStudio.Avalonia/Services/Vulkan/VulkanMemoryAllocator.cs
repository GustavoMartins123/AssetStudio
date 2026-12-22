using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly unsafe struct VulkanMemoryAllocation(
    ulong memory,
    ulong offset,
    ulong size,
    uint memoryTypeIndex,
    void* mappedPtr,
    object? block,
    bool isDedicated)
{
    public ulong Memory { get; } = memory;
    public ulong Offset { get; } = offset;
    public ulong Size { get; } = size;
    public uint MemoryTypeIndex { get; } = memoryTypeIndex;
    public void* MappedPtr { get; } = mappedPtr;
    public object? Block { get; } = block;
    public bool IsDedicated { get; } = isDedicated;
    internal bool IsValid => Memory != 0;
}

/// <summary>
/// Lightweight, lock-safe block/slab suballocator for Vulkan device memory.
/// Groups allocations by memory type into 64 MB slabs with aligned free-list coalescing
/// and transparently falls back to direct <c>vkAllocateMemory</c> for oversized allocations.
/// Zero artificial limits on total memory or slab count.
/// </summary>
internal sealed unsafe class VulkanMemoryAllocator : IDisposable
{
    internal const ulong DefaultSlabSize = 64UL * 1024UL * 1024UL;
    internal const ulong OversizedThreshold = DefaultSlabSize / 2UL;

    private readonly struct FreeSpan(ulong offset, ulong size)
    {
        public ulong Offset { get; } = offset;
        public ulong Size { get; } = size;
    }

    private sealed class MemorySlab(uint memoryTypeIndex, ulong memory, ulong size, void* mappedPtr)
    {
        public uint MemoryTypeIndex { get; } = memoryTypeIndex;
        public ulong Memory { get; } = memory;
        public ulong Size { get; } = size;
        public void* MappedPtr { get; } = mappedPtr;
        public List<FreeSpan> FreeSpans { get; } = [new FreeSpan(0, size)];
        public int ActiveAllocations;
    }

    private readonly object _lock = new();
    private readonly nint _device;
    private readonly DeviceDispatch _dev;
    private readonly ulong _slabSize;
    private readonly ulong _oversizedThreshold;
    private readonly Dictionary<uint, List<MemorySlab>> _slabsByType = new();
    private readonly Dictionary<ulong, (bool IsMapped, ulong Size)> _dedicatedAllocations = new();
    private ulong _totalAllocatedBytes;
    private bool _disposed;

    internal long TotalAllocatedBytes
    {
        get
        {
            lock (_lock)
            {
                return (long)Math.Min(_totalAllocatedBytes, (ulong)long.MaxValue);
            }
        }
    }

    internal int SlabCount
    {
        get
        {
            lock (_lock)
            {
                int count = 0;
                foreach (var list in _slabsByType.Values) count += list.Count;
                return count;
            }
        }
    }

    internal VulkanMemoryAllocator(nint device, DeviceDispatch dev, ulong slabSize = DefaultSlabSize)
    {
        _device = device;
        _dev = dev;
        _slabSize = Math.Max(4096UL, slabSize);
        _oversizedThreshold = Math.Max(4096UL, _slabSize / 2UL);
    }

    internal VulkanMemoryAllocation Allocate(ulong size, ulong alignment, uint memoryTypeIndex, bool hostVisible)
    {
        ulong reqSize = Math.Max(1UL, size);
        ulong reqAlign = Math.Max(1UL, alignment);
        if (hostVisible)
        {
            // Keep suballocations on host-visible slabs at least 256-byte aligned for UBO/bufferAtom compatibility.
            reqAlign = Math.Max(reqAlign, 256UL);
        }

        if (reqSize > _oversizedThreshold || reqAlign > _slabSize)
        {
            return AllocateDedicated(reqSize, memoryTypeIndex, hostVisible);
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slabsByType.TryGetValue(memoryTypeIndex, out var slabs))
            {
                slabs = new List<MemorySlab>(2);
                _slabsByType[memoryTypeIndex] = slabs;
            }

            for (int s = 0; s < slabs.Count; s++)
            {
                if (TryAllocateFromSlab(slabs[s], reqSize, reqAlign, out var alloc))
                {
                    return alloc;
                }
            }

            ulong newSlabSize = Math.Max(_slabSize, AlignUp(reqSize, reqAlign));
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = newSlabSize,
                MemoryTypeIndex = memoryTypeIndex
            };
            ulong mem = 0;
            CheckResult(_dev.AllocateMemory(_device, &allocInfo, null, &mem), "vkAllocateMemory(Slab)");
            void* mapped = null;
            if (hostVisible)
            {
                int mapRes = _dev.MapMemory(_device, mem, 0, newSlabSize, 0, &mapped);
                if (mapRes != VK_SUCCESS || mapped == null)
                {
                    _dev.FreeMemory(_device, mem, null);
                    CheckResult(mapRes == VK_SUCCESS ? -1 : mapRes, "vkMapMemory(Slab)");
                }
            }

            var slab = new MemorySlab(memoryTypeIndex, mem, newSlabSize, mapped);
            slabs.Add(slab);
            _totalAllocatedBytes = SaturatingAdd(_totalAllocatedBytes, newSlabSize);
            if (!TryAllocateFromSlab(slab, reqSize, reqAlign, out var freshAlloc))
            {
                throw new InvalidOperationException("Failed to suballocate from newly created Vulkan memory slab.");
            }
            return freshAlloc;
        }
    }

    private VulkanMemoryAllocation AllocateDedicated(ulong size, uint memoryTypeIndex, bool hostVisible)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                AllocationSize = size,
                MemoryTypeIndex = memoryTypeIndex
            };
            ulong mem = 0;
            CheckResult(_dev.AllocateMemory(_device, &allocInfo, null, &mem), "vkAllocateMemory(Dedicated)");
            void* mapped = null;
            if (hostVisible)
            {
                int mapRes = _dev.MapMemory(_device, mem, 0, size, 0, &mapped);
                if (mapRes != VK_SUCCESS || mapped == null)
                {
                    _dev.FreeMemory(_device, mem, null);
                    CheckResult(mapRes == VK_SUCCESS ? -1 : mapRes, "vkMapMemory(Dedicated)");
                }
            }
            _dedicatedAllocations.Add(mem, (mapped != null, size));
            _totalAllocatedBytes = SaturatingAdd(_totalAllocatedBytes, size);
            return new VulkanMemoryAllocation(mem, 0UL, size, memoryTypeIndex, mapped, null, isDedicated: true);
        }
    }

    private static bool TryAllocateFromSlab(MemorySlab slab, ulong size, ulong alignment, out VulkanMemoryAllocation allocation)
    {
        var spans = slab.FreeSpans;
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            ulong alignedStart = AlignUp(span.Offset, alignment);
            ulong padding = alignedStart - span.Offset;
            if (alignedStart < span.Offset || span.Size < padding || span.Size - padding < size)
            {
                continue;
            }

            ulong end = alignedStart + size;
            ulong spanEnd = span.Offset + span.Size;
            spans.RemoveAt(i);
            if (padding > 0)
            {
                spans.Insert(i, new FreeSpan(span.Offset, padding));
                i++;
            }
            if (spanEnd > end)
            {
                spans.Insert(i, new FreeSpan(end, spanEnd - end));
            }

            slab.ActiveAllocations++;
            void* ptr = slab.MappedPtr != null ? (byte*)slab.MappedPtr + alignedStart : null;
            allocation = new VulkanMemoryAllocation(slab.Memory, alignedStart, size, slab.MemoryTypeIndex, ptr, slab, isDedicated: false);
            return true;
        }

        allocation = default;
        return false;
    }

    internal void Free(VulkanMemoryAllocation allocation)
    {
        if (!allocation.IsValid)
        {
            return;
        }

        if (allocation.IsDedicated || allocation.Block is not MemorySlab slab)
        {
            lock (_lock)
            {
                if (_disposed || _device == 0)
                {
                    return;
                }
                if (!_dedicatedAllocations.Remove(allocation.Memory, out var entry))
                {
                    return;
                }
                if (entry.IsMapped)
                {
                    _dev.UnmapMemory(_device, allocation.Memory);
                }
                _dev.FreeMemory(_device, allocation.Memory, null);
                _totalAllocatedBytes = _totalAllocatedBytes > entry.Size ? _totalAllocatedBytes - entry.Size : 0UL;
            }
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            InsertAndCoalesce(slab.FreeSpans, new FreeSpan(allocation.Offset, allocation.Size));
            if (slab.ActiveAllocations > 0)
            {
                slab.ActiveAllocations--;
            }

            // Reclaim completely empty overflow slabs if this memory type holds more than one slab.
            if (slab.ActiveAllocations == 0 &&
                _slabsByType.TryGetValue(slab.MemoryTypeIndex, out var list) &&
                list.Count > 1)
            {
                list.Remove(slab);
                DestroySlab(slab);
            }
        }
    }

    private static void InsertAndCoalesce(List<FreeSpan> spans, FreeSpan freed)
    {
        int insertIdx = 0;
        while (insertIdx < spans.Count && spans[insertIdx].Offset < freed.Offset)
        {
            insertIdx++;
        }
        spans.Insert(insertIdx, freed);

        if (insertIdx + 1 < spans.Count)
        {
            var cur = spans[insertIdx];
            var next = spans[insertIdx + 1];
            if (cur.Offset + cur.Size == next.Offset)
            {
                spans[insertIdx] = new FreeSpan(cur.Offset, cur.Size + next.Size);
                spans.RemoveAt(insertIdx + 1);
            }
        }

        if (insertIdx > 0)
        {
            var prev = spans[insertIdx - 1];
            var cur = spans[insertIdx];
            if (prev.Offset + prev.Size == cur.Offset)
            {
                spans[insertIdx - 1] = new FreeSpan(prev.Offset, prev.Size + cur.Size);
                spans.RemoveAt(insertIdx);
            }
        }
    }

    private void DestroySlab(MemorySlab slab)
    {
        if (_device != 0 && slab.Memory != 0)
        {
            if (slab.MappedPtr != null)
            {
                _dev.UnmapMemory(_device, slab.Memory);
            }
            _dev.FreeMemory(_device, slab.Memory, null);
        }

        _totalAllocatedBytes = _totalAllocatedBytes > slab.Size ? _totalAllocatedBytes - slab.Size : 0UL;
    }

    private static ulong SaturatingAdd(ulong current, ulong delta) =>
        ulong.MaxValue - current < delta ? ulong.MaxValue : current + delta;

    internal int TrimEmptySlabs()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return 0;
            }

            int freedCount = 0;
            foreach (var list in _slabsByType.Values)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].ActiveAllocations == 0)
                    {
                        var slab = list[i];
                        list.RemoveAt(i);
                        DestroySlab(slab);
                        freedCount++;
                    }
                }
            }
            return freedCount;
        }
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        if (alignment <= 1UL) return value;
        ulong rem = value % alignment;
        return rem == 0UL ? value : value + (alignment - rem);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            foreach (var list in _slabsByType.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    DestroySlab(list[i]);
                }
                list.Clear();
            }
            _slabsByType.Clear();

            if (_device != 0)
            {
                foreach (var (mem, entry) in _dedicatedAllocations)
                {
                    if (entry.IsMapped)
                    {
                        _dev.UnmapMemory(_device, mem);
                    }
                    _dev.FreeMemory(_device, mem, null);
                }
            }
            _dedicatedAllocations.Clear();
            _totalAllocatedBytes = 0UL;
        }
    }
}
