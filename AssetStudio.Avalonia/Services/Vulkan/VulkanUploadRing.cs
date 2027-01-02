using System;
using System.Collections.Generic;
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
    private const uint DisallowedAmdUncachedFlags =
        VK_MEMORY_PROPERTY_DEVICE_COHERENT_BIT_AMD | VK_MEMORY_PROPERTY_DEVICE_UNCACHED_BIT_AMD;

    private sealed class UploadRingChunk(ulong buffer, VulkanMemoryAllocation allocation, ulong size)
    {
        public ulong Buffer { get; } = buffer;
        public VulkanMemoryAllocation Allocation { get; } = allocation;
        public ulong Size { get; } = size;
        public void* MappedPtr => Allocation.MappedPtr;
        public ulong Cursor;
        public int IdleRewindCount;
    }

    private sealed class SlotUploadRing
    {
        public List<UploadRingChunk> HostChunks { get; } = new();
        public int ActiveHostChunkIndex;
        public List<UploadRingChunk> BarChunks { get; } = new();
        public int ActiveBarChunkIndex;

        public bool HasAnyChunks => HostChunks.Count > 0 || BarChunks.Count > 0;
    }

    private const ulong DefaultUploadRingChunkBytes = 4UL * 1024UL * 1024UL;
    private const int IdleRewindsBeforeReclaim = 3;
    private readonly SlotUploadRing[] _uploadRingsBySlot = CreateSlots(context.CommandSlotCount);
    private readonly int[] _consecutiveUndersizedHostRewinds = new int[context.CommandSlotCount];
    private readonly int[] _consecutiveUndersizedBarRewinds = new int[context.CommandSlotCount];
    private readonly HashSet<ulong> _chunkBuffers = new();
    private Action<ulong>? _onChunkBufferDestroyed;
    private Action<ulong>? _onChunkRewound;
    private ulong _totalAllocatedBytes;
    private int _chunkCount;

    internal long TotalAllocatedBytes => (long)Math.Min(_totalAllocatedBytes, (ulong)long.MaxValue);
    internal int ChunkCount => _chunkCount;
    internal long AllocationCount { get; private set; }
    internal long RequestedBytes { get; private set; }

    internal ulong GetSlotUsedBytes(int slot)
    {
        var ring = _uploadRingsBySlot[slot];
        ulong used = SumChunkUsedBytes(ring.HostChunks);
        ulong barUsed = SumChunkUsedBytes(ring.BarChunks);
        return ulong.MaxValue - used < barUsed ? ulong.MaxValue : used + barUsed;
    }

    internal ulong TotalUsedBytes
    {
        get
        {
            ulong total = 0UL;
            for (int i = 0; i < _uploadRingsBySlot.Length; i++)
            {
                ulong slotUsed = GetSlotUsedBytes(i);
                total = ulong.MaxValue - total < slotUsed ? ulong.MaxValue : total + slotUsed;
            }
            return total;
        }
    }

    private static ulong SumChunkUsedBytes(List<UploadRingChunk> chunks)
    {
        ulong used = 0UL;
        for (int i = 0; i < chunks.Count; i++)
        {
            ulong c = chunks[i].Cursor;
            used = ulong.MaxValue - used < c ? ulong.MaxValue : used + c;
        }
        return used;
    }

    internal void SetChunkBufferDestroyedCallback(Action<ulong>? callback) => _onChunkBufferDestroyed = callback;
    internal void SetChunkRewoundCallback(Action<ulong>? callback) => _onChunkRewound = callback;
    internal bool IsUploadRingBuffer(ulong buffer) => buffer != 0UL && _chunkBuffers.Contains(buffer);

    private static SlotUploadRing[] CreateSlots(int commandSlotCount)
    {
        var slots = new SlotUploadRing[commandSlotCount];
        for (int i = 0; i < slots.Length; i++) slots[i] = new SlotUploadRing();
        return slots;
    }

    internal bool HasChunks(int slot) => _uploadRingsBySlot[slot].HasAnyChunks;

    internal void Rewind(int slot)
    {
        var ring = _uploadRingsBySlot[slot];
        bool releasedAny = false;
        if (ring.HostChunks.Count > 0)
        {
            releasedAny |= RewindAndReclaimChunkList(
                ring.HostChunks,
                ref _consecutiveUndersizedHostRewinds[slot]);
        }
        ring.ActiveHostChunkIndex = 0;

        if (ring.BarChunks.Count > 0)
        {
            releasedAny |= RewindAndReclaimChunkList(
                ring.BarChunks,
                ref _consecutiveUndersizedBarRewinds[slot]);
        }
        ring.ActiveBarChunkIndex = 0;

        if (releasedAny)
        {
            context.MemoryAllocator.TrimEmptySlabs(includeLastSlab: false);
        }
    }

    internal void TickIdleSlotReclaim(int idleSlot)
    {
        var ring = _uploadRingsBySlot[idleSlot];
        bool releasedAny = false;
        if (ring.HostChunks.Count > 0)
        {
            releasedAny |= ReclaimIdleChunkList(ring.HostChunks, ref _consecutiveUndersizedHostRewinds[idleSlot]);
            ring.ActiveHostChunkIndex = 0;
        }
        if (ring.BarChunks.Count > 0)
        {
            releasedAny |= ReclaimIdleChunkList(ring.BarChunks, ref _consecutiveUndersizedBarRewinds[idleSlot]);
            ring.ActiveBarChunkIndex = 0;
        }
        if (releasedAny)
        {
            context.MemoryAllocator.TrimEmptySlabs(includeLastSlab: false);
        }
    }

    private bool ReclaimIdleChunkList(List<UploadRingChunk> chunks, ref int consecutiveUndersizedRewinds)
    {
        if (chunks.Count == 1 && chunks[0].Size <= DefaultUploadRingChunkBytes)
        {
            return false;
        }
        bool released = false;
        for (int i = chunks.Count - 1; i >= 0; i--)
        {
            var chunk = chunks[i];
            if (chunk.Cursor > 0UL)
            {
                chunk.IdleRewindCount = 0;
                continue;
            }
            chunk.IdleRewindCount++;
            if (chunk.IdleRewindCount < IdleRewindsBeforeReclaim)
            {
                continue;
            }
            if (i == 0 && chunk.Size <= DefaultUploadRingChunkBytes)
            {
                continue;
            }
            chunks.RemoveAt(i);
            DestroyChunk(chunk);
            released = true;
        }
        if (released)
        {
            consecutiveUndersizedRewinds = 0;
        }
        return released;
    }

    private bool RewindAndReclaimChunkList(
        List<UploadRingChunk> chunks,
        ref int consecutiveUndersizedRewinds)
    {
        // Steady-state single base chunk: avoid heap budget queries on hot frames.
        if (chunks.Count == 1 && chunks[0].Size <= DefaultUploadRingChunkBytes)
        {
            consecutiveUndersizedRewinds = 0;
            var single = chunks[0];
            single.IdleRewindCount = 0;
            if (single.Cursor > 0UL)
            {
                single.Cursor = 0;
                _onChunkRewound?.Invoke(single.Buffer);
            }
            return false;
        }

        ulong usedBytes = 0UL;
        for (int i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            if (chunk.Cursor > 0UL)
            {
                ulong c = chunk.Cursor;
                usedBytes = ulong.MaxValue - usedBytes < c ? ulong.MaxValue : usedBytes + c;
                chunk.IdleRewindCount = 0;
                chunk.Cursor = 0;
                _onChunkRewound?.Invoke(chunk.Buffer);
            }
            else
            {
                chunk.IdleRewindCount++;
            }
        }

        // Reclaim only chunks that have remained completely unused across multiple consecutive rewinds
        // so steady-state frames that actively consume multiple chunks never thrash vkAllocateMemory/vkFreeMemory.
        bool released = false;
        for (int i = chunks.Count - 1; i >= 0; i--)
        {
            var chunk = chunks[i];
            if (chunk.IdleRewindCount < IdleRewindsBeforeReclaim)
            {
                continue;
            }
            if (i == 0 && chunk.Size <= DefaultUploadRingChunkBytes)
            {
                continue;
            }
            chunks.RemoveAt(i);
            DestroyChunk(chunk);
            released = true;
        }

        if (chunks.Count == 1 && chunks[0].Size > DefaultUploadRingChunkBytes)
        {
            var single = chunks[0];
            ulong workingFloor = Math.Max(DefaultUploadRingChunkBytes, usedBytes);
            bool heavilyOversized = workingFloor <= ulong.MaxValue / 4UL && single.Size >= workingFloor * 4UL;
            if (heavilyOversized)
            {
                consecutiveUndersizedRewinds++;
                if (consecutiveUndersizedRewinds >= IdleRewindsBeforeReclaim)
                {
                    consecutiveUndersizedRewinds = 0;
                    DestroyChunk(single);
                    chunks.Clear();
                    released = true;
                }
            }
            else
            {
                consecutiveUndersizedRewinds = 0;
            }
        }
        else
        {
            consecutiveUndersizedRewinds = 0;
        }

        return released;
    }

    private void DestroyChunk(UploadRingChunk chunk)
    {
        _totalAllocatedBytes = _totalAllocatedBytes > chunk.Size ? _totalAllocatedBytes - chunk.Size : 0UL;
        if (_chunkCount > 0)
        {
            _chunkCount--;
        }
        _chunkBuffers.Remove(chunk.Buffer);
        _onChunkBufferDestroyed?.Invoke(chunk.Buffer);
        retirement.DestroyBuffer(chunk.Buffer, chunk.Allocation);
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
            if (!ring.HasAnyChunks)
            {
                continue;
            }

            persistSlot?.Invoke(slot);
            if (hasLiveRingUsers?.Invoke(slot) ?? false)
            {
                continue;
            }

            int keepCount = releaseAllIdle ? 0 : 1;
            TrimChunkList(ring.HostChunks, keepCount, ref reclaimed, ref released);
            ring.ActiveHostChunkIndex = 0;
            _consecutiveUndersizedHostRewinds[slot] = 0;
            TrimChunkList(ring.BarChunks, keepCount, ref reclaimed, ref released);
            ring.ActiveBarChunkIndex = 0;
            _consecutiveUndersizedBarRewinds[slot] = 0;
        }
        return ((long)Math.Min(reclaimed, (ulong)long.MaxValue), released);
    }

    private void TrimChunkList(List<UploadRingChunk> chunks, int keepCount, ref ulong reclaimed, ref int released)
    {
        for (int i = chunks.Count - 1; i >= keepCount; i--)
        {
            var chunk = chunks[i];
            chunks.RemoveAt(i);
            reclaimed = ulong.MaxValue - reclaimed < chunk.Size ? ulong.MaxValue : reclaimed + chunk.Size;
            _totalAllocatedBytes = _totalAllocatedBytes > chunk.Size ? _totalAllocatedBytes - chunk.Size : 0UL;
            if (_chunkCount > 0)
            {
                _chunkCount--;
            }
            released++;
            _chunkBuffers.Remove(chunk.Buffer);
            _onChunkBufferDestroyed?.Invoke(chunk.Buffer);
            retirement.DestroyBuffer(chunk.Buffer, chunk.Allocation);
        }

        for (int i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            if (chunk.Cursor > 0UL)
            {
                chunk.Cursor = 0;
                _onChunkRewound?.Invoke(chunk.Buffer);
            }
        }
    }

    internal void Release()
    {
        foreach (var ring in _uploadRingsBySlot)
        {
            foreach (var chunk in ring.HostChunks)
            {
                _chunkBuffers.Remove(chunk.Buffer);
                _onChunkBufferDestroyed?.Invoke(chunk.Buffer);
                retirement.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            }
            ring.HostChunks.Clear();
            ring.ActiveHostChunkIndex = 0;

            foreach (var chunk in ring.BarChunks)
            {
                _chunkBuffers.Remove(chunk.Buffer);
                _onChunkBufferDestroyed?.Invoke(chunk.Buffer);
                retirement.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            }
            ring.BarChunks.Clear();
            ring.ActiveBarChunkIndex = 0;
        }
        _chunkBuffers.Clear();
        Array.Clear(_consecutiveUndersizedHostRewinds);
        Array.Clear(_consecutiveUndersizedBarRewinds);
        _totalAllocatedBytes = 0UL;
        _chunkCount = 0;
    }

    internal UploadRingSlice Allocate(ulong byteCount, ulong alignment) =>
        Allocate(byteCount, alignment, preferBarDynamic: false);

    internal UploadRingSlice Allocate(ulong byteCount, ulong alignment, bool preferBarDynamic)
    {
        var slice = AllocateCore(byteCount, alignment, preferBarDynamic);
        AllocationCount++;
        RequestedBytes += (long)byteCount;
        return slice;
    }

    private UploadRingSlice AllocateCore(ulong byteCount, ulong alignment, bool preferBarDynamic)
    {
        int slot = context.PrepareCommandSlot();
        var ring = _uploadRingsBySlot[slot];
        ulong reqSize = Math.Max(4UL, byteCount);
        ulong reqAlign = Math.Max(16UL, alignment);

        if (preferBarDynamic && TryAllocateFromChunks(ring.BarChunks, ref ring.ActiveBarChunkIndex, reqSize, reqAlign, slot, out var barHit))
        {
            return barHit;
        }

        if (!preferBarDynamic && TryAllocateFromChunks(ring.HostChunks, ref ring.ActiveHostChunkIndex, reqSize, reqAlign, slot, out var hostHit))
        {
            return hostHit;
        }

        ulong alignedReq = VulkanMemoryAllocator.AlignUp(reqSize, reqAlign);
        ulong minChunkBytes = Math.Max(DefaultUploadRingChunkBytes, alignedReq);
        bool useBar = false;
        ulong chunkBytes;

        if (preferBarDynamic)
        {
            ulong barChunkCandidate = ring.BarChunks.Count > 0
                ? ComputeAutoGrowTargetBytes(ring.BarChunks[^1].Size, minChunkBytes, forBar: true)
                : minChunkBytes;
            if (context.HasBarHeadroom(barChunkCandidate))
            {
                useBar = true;
                chunkBytes = barChunkCandidate;
            }
            else if (barChunkCandidate > minChunkBytes && context.HasBarHeadroom(minChunkBytes))
            {
                useBar = true;
                chunkBytes = minChunkBytes;
            }
            else
            {
                if (TryAllocateFromChunks(ring.HostChunks, ref ring.ActiveHostChunkIndex, reqSize, reqAlign, slot, out var spillHit))
                {
                    return spillHit;
                }
                chunkBytes = ring.HostChunks.Count > 0
                    ? ComputeAutoGrowTargetBytes(ring.HostChunks[^1].Size, minChunkBytes, forBar: false)
                    : minChunkBytes;
            }
        }
        else
        {
            chunkBytes = ring.HostChunks.Count > 0
                ? ComputeAutoGrowTargetBytes(ring.HostChunks[^1].Size, minChunkBytes, forBar: false)
                : minChunkBytes;
        }

        const uint ringUsage =
            VK_BUFFER_USAGE_TRANSFER_SRC_BIT |
            VK_BUFFER_USAGE_TRANSFER_DST_BIT |
            VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT |
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT |
            VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT |
            VK_BUFFER_USAGE_STORAGE_TEXEL_BUFFER_BIT |
            VK_BUFFER_USAGE_VERTEX_BUFFER_BIT |
            VK_BUFFER_USAGE_INDEX_BUFFER_BIT;

        VulkanMemoryDomain domain = useBar ? VulkanMemoryDomain.BarDynamic : VulkanMemoryDomain.HostUpload;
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
                    domain,
                    out buf,
                    out alloc,
                    priority: useBar ? 0.9f : 0.4f,
                    concurrentFamilies: [context.QueueFamilyIndex, context.AsyncComputeQueueFamilyIndex, context.TransferQueueFamilyIndex],
                    speculative: attemptBytes > alignedReq);
                chunkBytes = attemptBytes;
                break;
            }
            catch (GpuMemoryAllocationException failure) when (CanReduceReservation(failure, attemptBytes, alignedReq))
            {
                // Only the exact request is required by this command. Never retry a
                // failed bind, mapping, driver loss or host allocation on a new heap.
                attemptBytes = alignedReq;
            }
            catch (GpuMemoryAllocationException failure)
            {
                failure.Data["Upload.Slot"] = slot;
                failure.Data["Upload.Domain"] = domain;
                failure.Data["Upload.Required"] = reqSize;
                failure.Data["Upload.Reserved"] = attemptBytes;
                failure.Data["Upload.Live"] = GetSlotUsedBytes(slot);
                throw;
            }
        }

        bool allocatedInBar = useBar && context.IsMemoryTypeOnBarHeap(alloc.MemoryTypeIndex);
        var targetChunks = allocatedInBar ? ring.BarChunks : ring.HostChunks;
        var newChunk = new UploadRingChunk(buf, alloc, chunkBytes)
        {
            Cursor = reqSize
        };
        targetChunks.Add(newChunk);
        _chunkBuffers.Add(newChunk.Buffer);
        if (allocatedInBar)
        {
            ring.ActiveBarChunkIndex = targetChunks.Count - 1;
        }
        else
        {
            ring.ActiveHostChunkIndex = targetChunks.Count - 1;
        }
        _totalAllocatedBytes = ulong.MaxValue - _totalAllocatedBytes < chunkBytes ? ulong.MaxValue : _totalAllocatedBytes + chunkBytes;
        _chunkCount++;
        return new UploadRingSlice(newChunk.Buffer, 0UL, (nint)newChunk.MappedPtr, slot);
    }

    internal static bool CanReduceReservation(GpuMemoryAllocationException error, ulong attempted, ulong required) =>
        attempted > required && error.Data["Vulkan.Reducible"] is true && VulkanMemoryAllocator.IsHeapPressure(error);

    private static bool TryAllocateFromChunks(
        List<UploadRingChunk> chunks,
        ref int activeChunkIndex,
        ulong reqSize,
        ulong reqAlign,
        int slot,
        out UploadRingSlice slice)
    {
        for (int i = activeChunkIndex; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            if (VulkanMemoryAllocator.TryAlignUp(chunk.Cursor, reqAlign, out ulong aligned) &&
                aligned <= chunk.Size &&
                reqSize <= chunk.Size - aligned)
            {
                chunk.Cursor = aligned + reqSize;
                activeChunkIndex = i;
                slice = new UploadRingSlice(chunk.Buffer, aligned, (nint)((byte*)chunk.MappedPtr + aligned), slot);
                return true;
            }
        }
        slice = default;
        return false;
    }

    private ulong ComputeAutoGrowTargetBytes(ulong prevChunkBytes, ulong minChunkBytes, bool forBar)
    {
        if (prevChunkBytes == 0UL)
        {
            return minChunkBytes;
        }

        ulong doubled = prevChunkBytes <= ulong.MaxValue / 2UL ? prevChunkBytes * 2UL : ulong.MaxValue;
        ulong heapLimit = ResolveTargetHeapGrowthLimit(forBar);
        if (heapLimit > 0UL)
        {
            ulong autoGrow = Math.Min(doubled, heapLimit);
            return Math.Max(minChunkBytes, autoGrow);
        }

        return Math.Max(minChunkBytes, doubled);
    }

    private ulong ResolveTargetHeapGrowthLimit(bool forBar)
    {
        if (forBar)
        {
            if (context.TryFindBarMemoryType(uint.MaxValue, out uint barMemType, out uint barHeapIndex))
            {
                var snap = context.GetHeapBudget(barHeapIndex);
                if (snap.BudgetQuerySupported && snap.AvailableBytes == 0UL)
                {
                    return DefaultUploadRingChunkBytes;
                }
                ulong poolOversizedLimit = context.MemoryAllocator.GetPoolOversizedThreshold(barMemType);
                ulong budgetBasis = snap.BudgetQuerySupported
                    ? Math.Min(snap.EffectiveLimit / 16UL, snap.AvailableBytes / 4UL)
                    : snap.Size / 16UL;
                ulong capped = poolOversizedLimit > 0UL ? Math.Min(budgetBasis, poolOversizedLimit) : budgetBasis;
                return VulkanMemoryAllocator.RoundDownPowerOfTwo(Math.Max(DefaultUploadRingChunkBytes, capped));
            }
            return DefaultUploadRingChunkBytes;
        }

        if (TryResolveHostVisibleSystemHeapIndex(out uint hostHeapIndex))
        {
            var snap = context.GetHeapBudget(hostHeapIndex);
            if (snap.BudgetQuerySupported && snap.AvailableBytes == 0UL)
            {
                return DefaultUploadRingChunkBytes;
            }
            ulong basis = snap.BudgetQuerySupported
                ? Math.Min(snap.EffectiveLimit / 128UL, snap.AvailableBytes / 16UL)
                : snap.Size / 128UL;
            return VulkanMemoryAllocator.RoundDownPowerOfTwo(Math.Max(DefaultUploadRingChunkBytes, basis));
        }

        return 0UL;
    }

    private bool TryResolveHostVisibleSystemHeapIndex(out uint heapIndex)
    {
        var props = context.MemoryProperties;
        uint typeCount = Math.Min(props.MemoryTypeCount, 32u);
        uint heapCount = Math.Min(props.MemoryHeapCount, 16u);
        const uint requiredFlags = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;

        uint bestHeap = 0u;
        ulong bestSize = 0UL;
        bool foundNonDeviceLocal = false;

        for (uint i = 0; i < typeCount; i++)
        {
            var memType = props.MemoryTypes[(int)i];
            if ((memType.PropertyFlags & DisallowedAmdUncachedFlags) != 0) continue;
            if ((memType.PropertyFlags & requiredFlags) != requiredFlags || memType.HeapIndex >= heapCount) continue;

            bool isDeviceLocal = (memType.PropertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) != 0;
            ulong size = props.MemoryHeaps[(int)memType.HeapIndex].Size;
            if (!isDeviceLocal && size > bestSize)
            {
                bestHeap = memType.HeapIndex;
                bestSize = size;
                foundNonDeviceLocal = true;
            }
        }

        if (foundNonDeviceLocal)
        {
            heapIndex = bestHeap;
            return true;
        }

        // Unified-memory fallback where all host-visible memory is also device-local.
        for (uint i = 0; i < typeCount; i++)
        {
            var memType = props.MemoryTypes[(int)i];
            if ((memType.PropertyFlags & DisallowedAmdUncachedFlags) != 0) continue;
            if ((memType.PropertyFlags & requiredFlags) == requiredFlags && memType.HeapIndex < heapCount)
            {
                ulong size = props.MemoryHeaps[(int)memType.HeapIndex].Size;
                if (size > bestSize)
                {
                    bestHeap = memType.HeapIndex;
                    bestSize = size;
                }
            }
        }

        heapIndex = bestHeap;
        return bestSize > 0UL;
    }
}
