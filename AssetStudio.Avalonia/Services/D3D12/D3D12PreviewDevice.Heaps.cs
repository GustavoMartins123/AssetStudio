using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal sealed class FreeRanges
    {
        private readonly List<(long Offset, long End)> _ranges = [];
        internal long Capacity { get; }
        internal long Available { get; private set; }
        internal int Count => _ranges.Count;
        internal long Largest
        {
            get
            {
                long largest = 0;
                foreach (var r in _ranges) largest = Math.Max(largest, r.End - r.Offset);
                return largest;
            }
        }

        internal FreeRanges(long size)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
            Capacity = Available = size;
            _ranges.Add((0, size));
        }

        internal bool TryRent(long size, int alignment, out long start)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
            for (int i = 0; i < _ranges.Count; ++i)
            {
                var r = _ranges[i];
                start = Align(r.Offset, alignment);
                if (size > r.End - start) continue;
                long end = start + size;
                if (start == r.Offset)
                {
                    if (end == r.End) _ranges.RemoveAt(i);
                    else _ranges[i] = (end, r.End);
                }
                else
                {
                    _ranges[i] = (r.Offset, start);
                    if (end < r.End) _ranges.Insert(i + 1, (end, r.End));
                }
                Available -= size;
                return true;
            }
            start = -1;
            return false;
        }

        internal void Return(long start, long size)
        {
            if (size <= 0 || start < 0 || start > Capacity - size)
                throw new ArgumentOutOfRangeException(nameof(size));
            long end = start + size;
            int i = 0;
            while (i < _ranges.Count && _ranges[i].Offset < start) ++i;
            if (i > 0 && _ranges[i - 1].End > start || i < _ranges.Count && _ranges[i].Offset < end)
                throw new InvalidOperationException("D3D12 heap interval overlaps a free range.");
            if (i < _ranges.Count && _ranges[i].Offset == end)
            {
                end = _ranges[i].End;
                _ranges.RemoveAt(i);
            }
            if (i > 0 && _ranges[i - 1].End == start)
                _ranges[i - 1] = (_ranges[i - 1].Offset, end);
            else _ranges.Insert(i, (start, end));
            Available += size;
        }
    }

    private sealed record HeapPage(nint Ptr, int Flags, FreeRanges Ranges);
    private readonly record struct Placement(HeapPage Page, long Offset, long Size)
    {
        internal void Return() => Page.Ranges.Return(Offset, Size);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HeapDescription
    {
        internal long Size;
        internal int Type, Properties, Pool, CreationMask, VisibleMask;
        internal ulong Alignment;
        internal int Flags;
    }

    private readonly List<HeapPage> _heaps = [];
    private readonly long _pageSize;

    private static long ReadPageSize()
    {
        string? requested = Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_HEAP_BYTES");
        if (requested == null) return 0;
        if (!long.TryParse(requested, out long size) || size <= 0 || size % 65536 != 0)
            throw new ArgumentException("ASSETSTUDIO_D3D12_HEAP_BYTES must be a positive multiple of the placement alignment.");
        return size;
    }

    private nint Allocate(Resource resource)
    {
        ResourceDesc desc = resource.Desc;
        if (_pageSize == 0 || desc.Samples > 1 || resource.Mutable) return Committed(desc, 1, 0);
        long* info = stackalloc long[2];
        ((delegate* unmanaged[Stdcall]<nint, long*, uint, uint, ResourceDesc*, long*>)V(_device)[25])(_device, info, 0, 1, &desc);
        long bytes = info[0];
        int alignment = checked((int)info[1]);
        if (bytes <= 0 || alignment <= 0) throw new InvalidOperationException("D3D12 rejected the resource allocation layout.");
        if (bytes > _pageSize) return Committed(desc, 1, 0);
        int flags = Hardware.HeapTier >= 2 ? 0 : desc.Dimension == 1 ? 0xc0 : (desc.Flags & 3) != 0 ? 0x84 : 0x44;
        HeapPage? page = null;
        long offset = 0;
        foreach (var candidate in _heaps)
        {
            if (candidate.Flags != flags || !candidate.Ranges.TryRent(bytes, alignment, out offset)) continue;
            page = candidate;
            break;
        }
        bool fresh = page == null;
        if (fresh)
        {
            Guid heapId = new("6b3b2502-6e51-45b3-90ee-9884265e8df3");
            HeapDescription heap = new() { Size = _pageSize, Type = 1, CreationMask = 1, VisibleMask = 1, Alignment = 65536, Flags = flags };
            nint pointer = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, HeapDescription*, Guid*, nint*, int>)V(_device)[28])
                (_device, &heap, &heapId, &pointer), "CreateHeap");
            try
            {
                page = new(pointer, flags, new FreeRanges(_pageSize));
                if (!page.Ranges.TryRent(bytes, alignment, out offset)) throw new InvalidOperationException("Heap placement failed.");
                _heaps.Add(page);
            }
            catch { Release(pointer); throw; }
        }
        nint ptr = 0;
        try
        {
            Guid id = new("696442be-a72e-4059-bc79-5b5c98040fad");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, long, ResourceDesc*, int, void*, Guid*, nint*, int>)V(_device)[29])
                (_device, page!.Ptr, offset, &desc, 0, null, &id, &ptr), "CreatePlacedResource");
            if (EnhancedBarriersEnabled) ActivateEnhancedPlacement(ptr, resource.IsBuffer);
            else
            {
                Barrier alias = new() { Type = 1, AliasAfter = ptr };
                nint commands = List;
                ((delegate* unmanaged[Stdcall]<nint, int, Barrier*, void>)V(commands)[26])(commands, 1, &alias);
            }
            resource.Placement = new(page, offset, bytes);
            return ptr;
        }
        catch
        {
            Release(ptr);
            page!.Ranges.Return(offset, bytes);
            if (fresh) { _heaps.Remove(page); Release(page.Ptr); }
            throw;
        }
    }

    public GpuFragmentationMetrics QueryFragmentationMetrics()
    {
        long reserved = 0, free = 0, largest = 0, dedicated = 0;
        int ranges = 0, count = 0;
        foreach (var page in _heaps)
        {
            reserved += page.Ranges.Capacity;
            free += page.Ranges.Available;
            largest = Math.Max(largest, page.Ranges.Largest);
            ranges += page.Ranges.Count;
        }
        foreach (var r in _resources.Values)
            if (!r.Placement.HasValue) { dedicated += r.Size; ++count; }
        return new(reserved + dedicated, reserved - free, free, largest, ranges, _heaps.Count, count, dedicated);
    }

    public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle)
    {
        PollDeferredDestructions();
        ulong completed = CompletedValue();
        long released = 0;
        long dynamicBytes = 0;
        int resources = 0;
        foreach (var frame in _frames)
        {
            if (frame == null || frame == _recording || frame.Fence > completed) continue;
            if (frame.Dynamic is { } pool)
            {
                resources += pool.Available.Count;
                dynamicBytes += ReleaseMappedBuffers(pool.Available);
            }
            foreach (var page in frame.Uploads)
            {
                Release(page.Ptr);
                _mappedBytes -= page.Capacity;
                released += page.Capacity;
                ++resources;
            }
            frame.Uploads.Clear();
            if (frame.Readback == 0) continue;
            Release(frame.Readback);
            released += frame.ReadbackSize;
            frame.Readback = 0;
            frame.ReadbackSize = 0;
            ++resources;
        }
        while (_available.TryPop(out var slot))
        {
            Release(slot.Buffer);
            released += slot.Capacity;
            ++resources;
        }
        _stagingBytes -= released;
        int removed = 0;
        for (int i = _heaps.Count - 1; i >= 0; --i)
        {
            var page = _heaps[i];
            if (page.Ranges.Available != page.Ranges.Capacity) continue;
            _heaps.RemoveAt(i);
            Release(page.Ptr);
            ++removed;
        }
        return new(released + dynamicBytes + _pageSize * removed, resources, removed, 0, false);
    }
}
