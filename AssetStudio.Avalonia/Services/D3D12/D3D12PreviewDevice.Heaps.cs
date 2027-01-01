using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal sealed class FreeRanges
    {
        private readonly List<(long Offset, long End)> _ranges = [];
        internal long Capacity { get; }
        internal long Available { get; private set; }
        internal long Used => Capacity - Available;
        internal bool IsEmpty => Available == Capacity;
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

        internal double ExternalFragmentationRatio =>
            Available <= 0 ? 0.0 : Math.Clamp(1.0 - (double)Largest / Available, 0.0, 1.0);

        internal FreeRanges(long size)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
            Capacity = Available = size;
            _ranges.Add((0, size));
        }

        internal bool TryRent(long size, int alignment, out long start)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
            int bestIndex = -1;
            long bestStart = -1;
            long bestWaste = long.MaxValue;

            for (int i = 0; i < _ranges.Count; ++i)
            {
                var r = _ranges[i];
                long candidate = Align(r.Offset, alignment);
                if (size > r.End - candidate) continue;
                long waste = (r.End - r.Offset) - size;
                if (waste < bestWaste)
                {
                    bestIndex = i;
                    bestStart = candidate;
                    bestWaste = waste;
                    if (waste == 0) break;
                }
            }

            if (bestIndex < 0)
            {
                start = -1;
                return false;
            }

            var chosen = _ranges[bestIndex];
            start = bestStart;
            long end = start + size;
            if (start == chosen.Offset)
            {
                if (end == chosen.End) _ranges.RemoveAt(bestIndex);
                else _ranges[bestIndex] = (end, chosen.End);
            }
            else
            {
                _ranges[bestIndex] = (chosen.Offset, start);
                if (end < chosen.End) _ranges.Insert(bestIndex + 1, (end, chosen.End));
            }

            Available -= size;
            return true;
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

    private sealed class HeapPage(nint ptr, int flags, FreeRanges ranges, bool isTransient = false)
    {
        internal readonly nint Ptr = ptr;
        internal readonly int Flags = flags;
        internal readonly FreeRanges Ranges = ranges;
        internal readonly bool IsTransient = isTransient;
        internal long HighWaterMark;
        internal ulong LastUsedSubmission;
        internal ulong ActiveRangesSubmission = ulong.MaxValue;
        internal List<(long Offset, long End)>? ActiveSubmissionRanges;
        internal int ActiveResources;
        internal bool IsEvicted;

        internal bool OverlapsActiveSubmission(ulong currentSubmission, long offset, long end)
        {
            if (ActiveRangesSubmission != currentSubmission || ActiveSubmissionRanges == null) return false;
            for (int i = ActiveSubmissionRanges.Count - 1; i >= 0; --i)
            {
                var entry = ActiveSubmissionRanges[i];
                if (offset < entry.End && entry.Offset < end)
                    return true;
            }
            return false;
        }

        internal void RecordActiveRange(ulong currentSubmission, ulong targetSubmission, long offset, long end)
        {
            if (ActiveRangesSubmission != currentSubmission)
            {
                ActiveRangesSubmission = currentSubmission;
                ActiveSubmissionRanges?.Clear();
            }
            (ActiveSubmissionRanges ??= []).Add((offset, end));
            if (end > HighWaterMark) HighWaterMark = end;
            if (targetSubmission > LastUsedSubmission) LastUsedSubmission = targetSubmission;
        }
    }

    private readonly record struct Placement(D3D12PreviewDevice? Owner, HeapPage Page, long Offset, long Size)
    {
        internal void Return()
        {
            Page.Ranges.Return(Offset, Size);
            if (Page.ActiveResources > 0) Page.ActiveResources--;
            Owner?.OnPlacementReturned(Page);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HeapDescription
    {
        internal long Size;
        internal int Type, Properties, Pool, CreationMask, VisibleMask;
        internal ulong Alignment;
        internal int Flags;
    }

    internal const long DefaultHeapAlignmentBytes = 65536;
    internal const long InitialDynamicSlabBytes = 4L * 1024 * 1024;
    private const long DefaultHeapAlignment = DefaultHeapAlignmentBytes;
    private readonly List<HeapPage> _heaps = [];
    private readonly long _pageSize;

    internal bool PlacedAllocatorEnabled => _pageSize != 0;
    internal bool DynamicHeapSizingEnabled => _pageSize < 0;
    internal long PlacedAllocationCount { get; private set; }
    internal long DedicatedAllocationCount { get; private set; }
    internal long AliasingBarriersIssued { get; private set; }
    internal long SkippedAliasingBarriers { get; private set; }
    internal long AutoReclaimedHeapCount { get; private set; }
    internal long AutoReclaimedHeapBytes { get; private set; }

    internal static long ComputeDynamicSlabSizeCore(long totalExistingBytes, long requestedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedBytes);
        long alignedRequest = Align(requestedBytes, (int)DefaultHeapAlignment);
        long geometric = InitialDynamicSlabBytes;
        long quarterTotal = totalExistingBytes > 0 ? totalExistingBytes >> 2 : 0;
        if (quarterTotal > InitialDynamicSlabBytes)
        {
            int shift = 63 - BitOperations.LeadingZeroCount((ulong)quarterTotal);
            geometric = 1L << shift;
        }
        return Align(Math.Max(alignedRequest, geometric), (int)DefaultHeapAlignment);
    }

    private int ResolveHeapFlags(in ResourceDesc desc)
    {
        if (Hardware.HeapTier >= 2) return 0;
        if (desc.Dimension == 1) return 0xc0;
        return (desc.Flags & 3) != 0 ? 0x84 : 0x44;
    }

    private long ComputeDynamicSlabSize(long requestedBytes, int flags, out bool useDedicated)
    {
        useDedicated = false;
        long alignedRequest = Align(requestedBytes, (int)DefaultHeapAlignment);
        if (_pageSize > 0)
        {
            if (requestedBytes > _pageSize)
            {
                useDedicated = true;
                return 0;
            }
            return _pageSize;
        }

        long totalExisting = 0;
        foreach (var existing in _heaps)
        {
            if (existing.IsTransient || existing.Flags != flags) continue;
            long cap = existing.Ranges.Capacity;
            totalExisting = totalExisting <= long.MaxValue - cap ? totalExisting + cap : long.MaxValue;
        }

        long desired = ComputeDynamicSlabSizeCore(totalExisting, requestedBytes);

        var budget = QueryCachedMemoryBudget();
        long localLimit = LocalLimit(budget);
        if (localLimit > 0)
        {
            long headroom = Math.Max(0, localLimit - budget.LocalUsageBytes);
            long budgetGuidedSlab = Math.Max(DefaultHeapAlignment, Align(localLimit / 8, (int)DefaultHeapAlignment));
            if (requestedBytes > budgetGuidedSlab)
            {
                useDedicated = true;
                return 0;
            }
            if (desired > budgetGuidedSlab) desired = Math.Max(alignedRequest, budgetGuidedSlab);
            if (headroom > 0 && desired > headroom / 2)
                desired = Math.Max(alignedRequest, Align(headroom / 2, (int)DefaultHeapAlignment));
        }

        return Align(Math.Max(desired, alignedRequest), (int)DefaultHeapAlignment);
    }

    private nint CreateDefaultHeap(long heapBytes, int flags)
    {
        Guid heapId = new("6b3b2502-6e51-45b3-90ee-9884265e8df3");
        HeapDescription heap = new()
        {
            Size = heapBytes,
            Type = 1,
            CreationMask = 1,
            VisibleMask = 1,
            Alignment = (ulong)DefaultHeapAlignment,
            Flags = flags
        };
        nint pointer = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, HeapDescription*, Guid*, nint*, int>)V(_device)[28];
        int hr = create(_device, &heap, &heapId, &pointer);
        if (hr == unchecked((int)0x8007000e))
        {
            var budget = QueryCachedMemoryBudget(forceRefresh: true);
            if (ReclaimForAllocation(heapBytes, ref budget))
            {
                hr = create(_device, &heap, &heapId, &pointer);
            }
        }
        if (hr < 0)
        {
            if (hr == unchecked((int)0x8007000e)) return 0;
            Check(hr, "CreateHeap");
        }
        System.Threading.Interlocked.Increment(ref _budgetInvalidationVersion);
        return pointer;
    }

    private nint Allocate(Resource resource)
    {
        ResourceDesc desc = resource.Desc;
        bool hasCommittedClear = TryBuildOptimizedClearValue(in desc, in resource.Texture, resource.TargetFormat, out var committedClear);
        ClearValue* committedClearPtr = hasCommittedClear ? &committedClear : null;
        if (_pageSize == 0 || desc.Samples > 1)
        {
            DedicatedAllocationCount++;
            return Committed(desc, 1, 0, committedClearPtr);
        }

        int minAlignment = resource.IsBuffer && resource.Kind == PreviewBufferKind.Constant ? 256 : 1;
        var (bytes, alignment, adjustedDesc) = QueryResourceAllocationInfo(desc, allowTightAlignment: true, minAlignment: minAlignment);
        if (bytes <= 0 || alignment <= 0)
            throw new InvalidOperationException("D3D12 rejected the resource allocation layout.");
        if (alignment > DefaultHeapAlignment)
        {
            DedicatedAllocationCount++;
            return Committed(desc, 1, 0, committedClearPtr);
        }

        int flags = ResolveHeapFlags(in adjustedDesc);
        HeapPage? page = null;
        long offset = 0;

        for (int i = 0; i < _heaps.Count; ++i)
        {
            var candidate = _heaps[i];
            if (candidate.IsTransient || candidate.Flags != flags || !candidate.Ranges.TryRent(bytes, alignment, out offset)) continue;
            page = candidate;
            break;
        }

        bool fresh = page == null;
        if (fresh)
        {
            long slabSize = ComputeDynamicSlabSize(bytes, flags, out bool useDedicated);
            if (useDedicated)
            {
                DedicatedAllocationCount++;
                return Committed(desc, 1, 0, committedClearPtr);
            }

            nint pointer = CreateDefaultHeap(slabSize, flags);
            if (pointer == 0)
            {
                DedicatedAllocationCount++;
                return Committed(desc, 1, 0, committedClearPtr);
            }
            try
            {
                page = new HeapPage(pointer, flags, new FreeRanges(slabSize));
                if (!page.Ranges.TryRent(bytes, alignment, out offset))
                    throw new InvalidOperationException("Heap placement failed.");
                _heaps.Add(page);
            }
            catch { Release(pointer); throw; }
        }
        else if (page!.IsEvicted)
        {
            EnsureHeapResident(page, preferAsync: true);
        }

        nint ptr = 0;
        try
        {
            Guid id = new("696442be-a72e-4059-bc79-5b5c98040fad");
            ResourceDesc placedDesc = adjustedDesc;
            bool isRtOrDsv = !resource.IsBuffer && (placedDesc.Flags & 3) != 0;
            int rtOrDsvState = (placedDesc.Flags & 1) != 0 ? 4 : 16;
            int initialState = isRtOrDsv && !EnhancedBarriersEnabled ? rtOrDsvState : 0;
            bool hasPlacedClear = TryBuildOptimizedClearValue(in placedDesc, in resource.Texture, resource.TargetFormat, out var placedClear);
            ClearValue* placedClearPtr = hasPlacedClear ? &placedClear : null;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, long, ResourceDesc*, int, void*, Guid*, nint*, int>)V(_device)[29])
                (_device, page!.Ptr, offset, &placedDesc, initialState, placedClearPtr, &id, &ptr), "CreatePlacedResource");
            resource.Desc = placedDesc;
            resource.State = initialState;

            long end = offset + bytes;
            bool virginRange = fresh || offset >= page.HighWaterMark;
            bool overlapsActive = !virginRange && page.OverlapsActiveSubmission(_submitted, offset, end);
            bool requiresMetadataDiscard = !virginRange && !resource.IsBuffer && ((placedDesc.Flags & 7) != 0 || EnhancedBarriersEnabled);
            bool enhancedDiscarded = false;

            if (virginRange || (!overlapsActive && !requiresMetadataDiscard))
            {
                SkippedAliasingBarriers++;
            }
            else if (EnhancedBarriersEnabled)
            {
                EmitEnhancedAliasingActivation(ptr, resource.IsBuffer, overlapsActive, isRtOrDsv ? rtOrDsvState : 0);
                enhancedDiscarded = !resource.IsBuffer;
            }
            else
            {
                // Use wildcard pResourceBefore = 0 so destroyed or multiple prior overlapping occupants
                // synchronize safely without retaining raw COM pointers across resource retirement.
                EmitLegacyAliasingBarrier(0, ptr);
            }

            if (isRtOrDsv)
            {
                if (EnhancedBarriersEnabled)
                {
                    if (!enhancedDiscarded)
                        ActivateEnhancedPlacement(ptr, isBuffer: false, targetState: rtOrDsvState);
                    EmitDiscardResource(ptr);
                    resource.State = rtOrDsvState;
                }
                else
                {
                    EmitDiscardResource(ptr);
                }
            }

            ulong targetSubmission = _recording != null ? checked(_submitted + 1) : _submitted;
            page.RecordActiveRange(_submitted, targetSubmission, offset, end);
            page.ActiveResources++;
            resource.Placement = new Placement(this, page, offset, bytes);
            PlacedAllocationCount++;
            return ptr;
        }
        catch
        {
            Release(ptr);
            page!.Ranges.Return(offset, bytes);
            if (fresh)
            {
                _heaps.Remove(page);
                Release(page.Ptr);
            }
            throw;
        }
    }

    private void OnPlacementReturned(HeapPage page)
    {
        if (_disposed || _trimmingMemory || page.IsTransient || !page.Ranges.IsEmpty || page.ActiveResources != 0)
            return;
        if (_heaps.Remove(page))
        {
            if (page.IsEvicted) DecrementEvictedHeapCount();
            Release(page.Ptr);
            AutoReclaimedHeapCount++;
            AutoReclaimedHeapBytes += page.Ranges.Capacity;
            System.Threading.Interlocked.Increment(ref _budgetInvalidationVersion);
        }
    }

    internal int ReclaimEmptyHeaps(out long reclaimedBytes, bool includeTransient = false)
    {
        reclaimedBytes = 0;
        int removed = 0;
        for (int i = _heaps.Count - 1; i >= 0; --i)
        {
            var page = _heaps[i];
            if (!includeTransient && page.IsTransient) continue;
            if (!page.Ranges.IsEmpty || page.ActiveResources != 0) continue;
            _heaps.RemoveAt(i);
            if (page.IsTransient) OnTransientHeapReclaimed(page);
            if (page.IsEvicted) DecrementEvictedHeapCount();
            Release(page.Ptr);
            reclaimedBytes += page.Ranges.Capacity;
            ++removed;
        }
        if (removed > 0) System.Threading.Interlocked.Increment(ref _budgetInvalidationVersion);
        return removed;
    }

    private void DisposeHeaps()
    {
        ReleaseTransientAliasingState();
        ReleaseResidencyInterfaces();
    }

    public GpuFragmentationMetrics QueryFragmentationMetrics()
    {
        long reserved = 0, free = 0, largest = 0, dedicated = 0;
        int ranges = 0, count = 0;
        foreach (var page in _heaps)
        {
            reserved += page.Ranges.Capacity;
            if (page.IsTransient)
            {
                long used = QueryTransientHeapUsedBytes(page);
                long transientFree = Math.Max(0L, page.Ranges.Capacity - used);
                free += transientFree;
                largest = Math.Max(largest, transientFree);
                if (transientFree > 0) ranges++;
                continue;
            }
            free += page.Ranges.Available;
            largest = Math.Max(largest, page.Ranges.Largest);
            ranges += page.Ranges.Count;
        }
        foreach (var r in _resources.Values)
            if (!r.Placement.HasValue && !IsTransientAliasedResource(r.Id)) { dedicated += r.Size; ++count; }
        return new(reserved + dedicated, reserved - free, free, largest, ranges, _heaps.Count, count, dedicated);
    }

    public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle)
    {
        if (_trimmingMemory) return default;
        _trimmingMemory = true;
        try
        {
            PollDeferredDestructions();
            ReclaimRecycledTransferSlots();
            ulong completed = CompletedValue();
            long released = 0;
            long dynamicBytes = 0;
            long padBytes = 0;
            int resources = 0;
            for (int i = 0; i < _available.Count; ++i)
            {
                var slot = _available[i];
                Release(slot.Buffer);
                _stagingBytes -= slot.Capacity;
                released += slot.Capacity;
                ++resources;
            }
            _available.Clear();

            int removed = ReclaimEmptyHeaps(out long heapBytes, includeTransient: level >= GpuMemoryTrimLevel.Aggressive);
            foreach (var frame in _frames)
            {
                if (frame == null || frame == _recording || frame == _protectedArenaFrame || frame.Fence > completed) continue;
                frame.CbPadCache?.Clear();
                if (frame.CbPadBuffer != null)
                {
                    Release(frame.CbPadBuffer.Ptr);
                    padBytes += frame.CbPadBuffer.Size;
                    frame.CbPadBuffer = null;
                    frame.CbPadOffset = 0;
                    ++resources;
                }
                if (frame.Readback != 0)
                {
                    UnmapRead(frame.Readback);
                    Release(frame.Readback);
                    _stagingBytes -= frame.ReadbackSize;
                    released += frame.ReadbackSize;
                    frame.Readback = 0;
                    frame.ReadbackSize = 0;
                    frame.ReadbackMap = 0;
                    ++resources;
                }
                bool promoted = true;
                if (frame.ArenaResidents.Count > 0)
                {
                    try
                    {
                        PromoteArenaResidents(frame, allowPoolReuse: true);
                    }
                    catch (GpuMemoryAllocationException) when (level == GpuMemoryTrimLevel.EmergencyOom)
                    {
                        promoted = false;
                    }
                }
                if (frame.Dynamic is { } pool)
                {
                    resources += pool.Available.Count;
                    dynamicBytes += ReleaseMappedBuffers(pool.Available);
                }
                if (!promoted) continue;
                frame.ArenaEpoch++;
                foreach (var page in frame.Uploads)
                {
                    Release(page.Ptr);
                    _stagingBytes -= page.Capacity;
                    _mappedBytes -= page.Capacity;
                    released += page.Capacity;
                    ++resources;
                }
                frame.Uploads.Clear();
            }
            return new(released + dynamicBytes + padBytes + heapBytes, resources, removed, 0, false);
        }
        finally { _trimmingMemory = false; }
    }
}
