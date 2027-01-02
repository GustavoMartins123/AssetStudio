using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly unsafe struct VulkanMemoryAllocation(
    ulong memory,
    ulong offset,
    ulong size,
    uint memoryTypeIndex,
    void* mappedPtr,
    object? block,
    bool isDedicated,
    int blockIndex = -1,
    ulong backingSize = 0UL)
{
    public ulong Memory { get; } = memory;
    public ulong Offset { get; } = offset;
    public ulong Size { get; } = size;
    public uint MemoryTypeIndex { get; } = memoryTypeIndex;
    public void* MappedPtr { get; } = mappedPtr;
    public object? Block { get; } = block;
    public bool IsDedicated { get; } = isDedicated;
    internal int BlockIndex { get; } = blockIndex;
    internal ulong BackingSize { get; } = backingSize > 0UL ? backingSize : size;
    internal bool IsValid => Memory != 0;
}

/// <summary>
/// Thread-safe TLSF (Two-Level Segregated Fit) slab suballocator for Vulkan device memory
/// with per-pool locking, separate linear and optimal-image pools per memory type, live
/// VK_EXT_memory_budget awareness, optional VK_EXT_memory_priority and buffer device address
/// flags, dedicated allocation support, fragmentation metrics, and synchronized OOM recovery.
/// </summary>
internal sealed unsafe partial class VulkanMemoryAllocator : IDisposable
{
    internal const ulong InitialSlabSize = 4UL * 1024UL * 1024UL;
    internal const ulong DefaultSlabSize = 64UL * 1024UL * 1024UL;
    private const ulong MinHeapClampedSlabSize = 256UL * 1024UL;
    private const ulong MinTlsfBlockSize = 16UL;
    private const int SlIndexCountLog2 = 4;
    private const int SlIndexCount = 1 << SlIndexCountLog2;
    private const int FlIndexCount = 64;
    private const ulong SmallBlockThreshold = MinTlsfBlockSize * SlIndexCount;

    private readonly record struct MemoryPoolKey(uint MemoryTypeIndex, bool IsOptimalImage, bool IsMapped, bool DeviceAddress);

    private struct TlsfBlock
    {
        public ulong Offset;
        public ulong Size;
        public ulong RequestedBytes;
        public int PrevPhys;
        public int NextPhys;
        public int PrevFree;
        public int NextFree;
        public bool IsFree;
        public bool InUse;
    }

    private sealed class MemorySlab
    {
        public MemoryPoolKey PoolKey { get; }
        public uint MemoryTypeIndex => PoolKey.MemoryTypeIndex;
        public ulong Memory { get; }
        public ulong Size { get; }
        public void* MappedPtr { get; }
        public int ActiveAllocations;
        public ulong RequestedBytes;

        private TlsfBlock[] _blocks;
        private int _blockCount;
        private int[] _freeNodeStack;
        private int _freeNodeTop;
        private ulong _flBitmap;
        private readonly ushort[] _slBitmaps = new ushort[FlIndexCount];
        private readonly int[] _heads = new int[FlIndexCount * SlIndexCount];

        public MemorySlab(MemoryPoolKey poolKey, ulong memory, ulong size, void* mappedPtr)
        {
            PoolKey = poolKey;
            Memory = memory;
            Size = size;
            MappedPtr = mappedPtr;

            _blocks = new TlsfBlock[64];
            _freeNodeStack = new int[32];
            Array.Fill(_heads, -1);

            int root = AcquireNode();
            _blocks[root] = new TlsfBlock
            {
                Offset = 0UL,
                Size = size,
                PrevPhys = -1,
                NextPhys = -1,
                PrevFree = -1,
                NextFree = -1,
                IsFree = true,
                InUse = true
            };
            InsertFreeBlock(root);
        }

        public bool TryAllocate(ulong reqSize, ulong reqAlign, ulong requestedBytes, out VulkanMemoryAllocation allocation)
        {
            ulong allocSize = AlignUp(Math.Max(MinTlsfBlockSize, reqSize), MinTlsfBlockSize);
            ulong effAlign = Math.Max(MinTlsfBlockSize, reqAlign);

            int idx = FindSuitableBlock(allocSize);
            if (idx >= 0 && TryFitBlock(idx, allocSize, effAlign, out ulong fastAlignedStart, out ulong fastPadding))
            {
                CommitBlock(idx, fastAlignedStart, fastPadding, allocSize, requestedBytes, out allocation);
                return true;
            }

            if (effAlign > MinTlsfBlockSize)
            {
                ulong padMargin = (effAlign % MinTlsfBlockSize) == 0UL ? effAlign - MinTlsfBlockSize : effAlign;
                if (ulong.MaxValue - allocSize >= padMargin)
                {
                    int paddedIdx = FindSuitableBlock(allocSize + padMargin);
                    if (paddedIdx >= 0 && TryFitBlock(paddedIdx, allocSize, effAlign, out ulong alignedStart, out ulong padding))
                    {
                        CommitBlock(paddedIdx, alignedStart, padding, allocSize, requestedBytes, out allocation);
                        return true;
                    }
                }
            }

            // Alignment depends on the offset, not just on the size class. A misaligned
            // head can hide a usable range when no larger padded block is available.
            if (idx >= 0 && effAlign > MinTlsfBlockSize)
            {
                MappingInsert(allocSize, out int firstFl, out int firstSl);
                for (ulong levels = _flBitmap & (ulong.MaxValue << firstFl); levels != 0; levels &= levels - 1)
                {
                    int fl = BitOperations.TrailingZeroCount(levels);
                    uint bins = (uint)_slBitmaps[fl] & (uint.MaxValue << (fl == firstFl ? firstSl : 0));
                    for (; bins != 0; bins &= bins - 1)
                    {
                        int sl = BitOperations.TrailingZeroCount(bins);
                        for (int node = _heads[(fl << SlIndexCountLog2) + sl]; node >= 0; node = _blocks[node].NextFree)
                        {
                            if (node == idx || !TryFitBlock(node, allocSize, effAlign, out ulong start, out ulong padding))
                                continue;

                            CommitBlock(node, start, padding, allocSize, requestedBytes, out allocation);
                            return true;
                        }
                    }
                }
            }

            allocation = default;
            return false;
        }

        public void FreeBlock(int blockIndex, ulong expectedOffset, ulong expectedSize)
        {
            if ((uint)blockIndex >= (uint)_blockCount)
            {
                throw new InvalidOperationException(
                    $"Attempted to free Vulkan slab block index {blockIndex} outside allocated node count {_blockCount}.");
            }

            ref TlsfBlock blk = ref _blocks[blockIndex];
            if (!blk.InUse || blk.IsFree || blk.Offset != expectedOffset || blk.Size != expectedSize)
            {
                throw new InvalidOperationException(
                    $"Detected duplicate or mismatched Vulkan slab free at offset {expectedOffset} (size {expectedSize}).");
            }

            if (blk.Offset > Size || blk.Size > Size - blk.Offset)
            {
                throw new InvalidOperationException(
                    $"Attempted to free Vulkan slab range [{blk.Offset}, +{blk.Size}) outside slab size {Size}.");
            }

            RequestedBytes -= blk.RequestedBytes;
            blk.RequestedBytes = 0;
            int prev = blk.PrevPhys;
            if (prev >= 0 && _blocks[prev].IsFree)
            {
                RemoveFreeBlock(prev);
                blk.Offset = _blocks[prev].Offset;
                blk.Size += _blocks[prev].Size;
                int prevPrev = _blocks[prev].PrevPhys;
                blk.PrevPhys = prevPrev;
                if (prevPrev >= 0)
                {
                    _blocks[prevPrev].NextPhys = blockIndex;
                }
                ReleaseNode(prev);
            }

            int next = blk.NextPhys;
            if (next >= 0 && _blocks[next].IsFree)
            {
                RemoveFreeBlock(next);
                blk.Size += _blocks[next].Size;
                int nextNext = _blocks[next].NextPhys;
                blk.NextPhys = nextNext;
                if (nextNext >= 0)
                {
                    _blocks[nextNext].PrevPhys = blockIndex;
                }
                ReleaseNode(next);
            }

            blk.IsFree = true;
            blk.PrevFree = -1;
            blk.NextFree = -1;
            InsertFreeBlock(blockIndex);

            if (ActiveAllocations > 0)
            {
                ActiveAllocations--;
            }
        }

        public void AccumulateFreeStats(ref ulong slabFree, ref ulong largestFreeSpan, ref int freeSpanCount)
        {
            ulong flMask = _flBitmap;
            while (flMask != 0UL)
            {
                int fl = BitOperations.TrailingZeroCount(flMask);
                flMask &= flMask - 1UL;
                uint slMask = _slBitmaps[fl];
                while (slMask != 0u)
                {
                    int sl = BitOperations.TrailingZeroCount(slMask);
                    slMask &= slMask - 1u;
                    int cur = _heads[(fl << SlIndexCountLog2) + sl];
                    while (cur >= 0)
                    {
                        ulong spanSize = _blocks[cur].Size;
                        slabFree = SaturatingAdd(slabFree, spanSize);
                        if (spanSize > largestFreeSpan)
                        {
                            largestFreeSpan = spanSize;
                        }
                        freeSpanCount++;
                        cur = _blocks[cur].NextFree;
                    }
                }
            }
        }

        private bool TryFitBlock(int idx, ulong allocSize, ulong effAlign, out ulong alignedStart, out ulong padding)
        {
            ref readonly TlsfBlock blk = ref _blocks[idx];
            if (!TryAlignUp(blk.Offset, effAlign, out alignedStart))
            {
                padding = 0UL;
                return false;
            }
            padding = alignedStart - blk.Offset;
            return blk.Size >= padding && blk.Size - padding >= allocSize;
        }

        private void CommitBlock(int idx, ulong alignedStart, ulong padding, ulong allocSize, ulong requestedBytes, out VulkanMemoryAllocation allocation)
        {
            RemoveFreeBlock(idx);

            ulong origOffset = _blocks[idx].Offset;
            ulong origSize = _blocks[idx].Size;
            ulong leftover = origSize - padding - allocSize;

            if (padding > 0UL)
            {
                int padIdx = AcquireNode();
                int oldPrev = _blocks[idx].PrevPhys;
                _blocks[padIdx] = new TlsfBlock
                {
                    Offset = origOffset,
                    Size = padding,
                    PrevPhys = oldPrev,
                    NextPhys = idx,
                    PrevFree = -1,
                    NextFree = -1,
                    IsFree = true,
                    InUse = true
                };
                if (oldPrev >= 0)
                {
                    _blocks[oldPrev].NextPhys = padIdx;
                }
                _blocks[idx].PrevPhys = padIdx;
                _blocks[idx].Offset = alignedStart;
                InsertFreeBlock(padIdx);
            }

            _blocks[idx].Size = allocSize;
            _blocks[idx].IsFree = false;

            if (leftover > 0UL)
            {
                int remIdx = AcquireNode();
                int oldNext = _blocks[idx].NextPhys;
                _blocks[remIdx] = new TlsfBlock
                {
                    Offset = alignedStart + allocSize,
                    Size = leftover,
                    PrevPhys = idx,
                    NextPhys = oldNext,
                    PrevFree = -1,
                    NextFree = -1,
                    IsFree = true,
                    InUse = true
                };
                if (oldNext >= 0)
                {
                    _blocks[oldNext].PrevPhys = remIdx;
                }
                _blocks[idx].NextPhys = remIdx;
                InsertFreeBlock(remIdx);
            }

            RequestedBytes += requestedBytes;
            _blocks[idx].RequestedBytes = requestedBytes;
            ActiveAllocations++;
            void* ptr = MappedPtr != null ? (byte*)MappedPtr + alignedStart : null;
            allocation = new VulkanMemoryAllocation(Memory, alignedStart, allocSize, MemoryTypeIndex, ptr, this, isDedicated: false, blockIndex: idx, backingSize: Size);
        }

        private int FindSuitableBlock(ulong size)
        {
            if (_flBitmap == 0UL)
            {
                return -1;
            }

            MappingSearch(size, out int fl, out int sl);
            int candidate = SearchBinOrHigher(fl, sl);
            if (candidate >= 0)
            {
                return candidate;
            }

            MappingInsert(size, out int insertFl, out int insertSl);
            if (insertFl != fl || insertSl != sl)
            {
                int cur = _heads[(insertFl << SlIndexCountLog2) + insertSl];
                while (cur >= 0)
                {
                    if (_blocks[cur].Size >= size)
                    {
                        return cur;
                    }
                    cur = _blocks[cur].NextFree;
                }
            }

            return -1;
        }

        private int SearchBinOrHigher(int fl, int sl)
        {
            if ((uint)fl >= FlIndexCount)
            {
                return -1;
            }

            uint slMap = (uint)(_slBitmaps[fl] & (~0u << sl));
            if (slMap == 0u)
            {
                if (fl >= FlIndexCount - 1)
                {
                    return -1;
                }
                ulong flMap = _flBitmap & (~0UL << (fl + 1));
                if (flMap == 0UL)
                {
                    return -1;
                }
                fl = BitOperations.TrailingZeroCount(flMap);
                slMap = _slBitmaps[fl];
            }

            sl = BitOperations.TrailingZeroCount(slMap);
            return _heads[(fl << SlIndexCountLog2) + sl];
        }

        private void InsertFreeBlock(int idx)
        {
            MappingInsert(_blocks[idx].Size, out int fl, out int sl);
            int bin = (fl << SlIndexCountLog2) + sl;
            int oldHead = _heads[bin];
            _blocks[idx].PrevFree = -1;
            _blocks[idx].NextFree = oldHead;
            if (oldHead >= 0)
            {
                _blocks[oldHead].PrevFree = idx;
            }
            _heads[bin] = idx;
            _flBitmap |= 1UL << fl;
            _slBitmaps[fl] |= (ushort)(1u << sl);
        }

        private void RemoveFreeBlock(int idx)
        {
            MappingInsert(_blocks[idx].Size, out int fl, out int sl);
            int bin = (fl << SlIndexCountLog2) + sl;
            int prev = _blocks[idx].PrevFree;
            int next = _blocks[idx].NextFree;
            if (next >= 0)
            {
                _blocks[next].PrevFree = prev;
            }
            if (prev >= 0)
            {
                _blocks[prev].NextFree = next;
            }
            else
            {
                _heads[bin] = next;
                if (next < 0)
                {
                    _slBitmaps[fl] &= (ushort)~(1u << sl);
                    if (_slBitmaps[fl] == 0)
                    {
                        _flBitmap &= ~(1UL << fl);
                    }
                }
            }
            _blocks[idx].PrevFree = -1;
            _blocks[idx].NextFree = -1;
        }

        private int AcquireNode()
        {
            if (_freeNodeTop > 0)
            {
                return _freeNodeStack[--_freeNodeTop];
            }
            if (_blockCount == _blocks.Length)
            {
                Array.Resize(ref _blocks, _blocks.Length * 2);
            }
            return _blockCount++;
        }

        private void ReleaseNode(int idx)
        {
            _blocks[idx] = default;
            if (_freeNodeTop == _freeNodeStack.Length)
            {
                Array.Resize(ref _freeNodeStack, _freeNodeStack.Length * 2);
            }
            _freeNodeStack[_freeNodeTop++] = idx;
        }

        private static void MappingInsert(ulong size, out int fl, out int sl)
        {
            if (size < SmallBlockThreshold)
            {
                fl = 0;
                sl = (int)(size >> 4);
                return;
            }
            fl = BitOperations.Log2(size);
            sl = (int)((size >> (fl - SlIndexCountLog2)) ^ (1UL << SlIndexCountLog2));
        }

        private static void MappingSearch(ulong size, out int fl, out int sl)
        {
            if (size >= SmallBlockThreshold)
            {
                int origFl = BitOperations.Log2(size);
                ulong round = (1UL << (origFl - SlIndexCountLog2)) - 1UL;
                if (ulong.MaxValue - size >= round)
                {
                    size += round;
                }
            }
            MappingInsert(size, out fl, out sl);
        }
    }

    private sealed class MemoryPoolState(ulong initialSlabSize, ulong maxSlabSize, ulong oversizedThreshold)
    {
        public readonly object Sync = new();
        public List<MemorySlab> Slabs { get; } = new(2);
        public ulong InitialSlabSize { get; } = initialSlabSize;
        public ulong MaxSlabSize { get; } = maxSlabSize;
        public ulong OversizedThreshold { get; } = oversizedThreshold;
        public ulong NextSlabSize { get; set; } = initialSlabSize;
    }

    private readonly object _dedicatedLock = new();
    private readonly object _recoveryLock = new();
    private readonly object _lifetimeLock = new();
    private readonly ConcurrentDictionary<MemoryPoolKey, MemoryPoolState> _pools = new();
    private readonly nint _device;
    private readonly DeviceDispatch _dev;
    private readonly bool _hasMemoryProperties;
    private readonly VkPhysicalDeviceMemoryProperties _memoryProperties;
    private readonly ulong _fallbackSlabSize;
    private readonly ulong _bufferImageGranularity;
    private readonly ulong _minUniformBufferOffsetAlignment;
    private readonly ulong _minStorageBufferOffsetAlignment;
    private readonly ulong _nonCoherentAtomSize;
    private readonly uint _maxMemoryAllocationCount;
    private readonly bool _supportsMemoryPriority;
    private readonly bool _supportsBufferDeviceAddress;
    private readonly Func<uint, VulkanHeapBudgetSnapshot>? _heapBudgetProvider;
    private readonly Dictionary<ulong, (bool IsMapped, ulong Size, uint MemoryTypeIndex)> _dedicatedAllocations = new();
    private readonly Dictionary<ulong, (ulong Size, uint MemoryTypeIndex)> _externalAllocations = new();
    private readonly long[] _allocatedBytesByHeap = new long[16];
    private long _totalAllocatedBytes;
    private long _nativeMemoryAllocations;
    internal long NativeMemoryAllocations => Interlocked.Read(ref _nativeMemoryAllocations);
    private long _liveVkAllocationCount;
    private int _activeNativeOperations;
    private bool _inRecovery;
    private volatile bool _disposed;
    private Action? _pollAndDrain;
    private Func<GpuMemoryTrimLevel, GpuMemoryTrimResult>? _trimCaches;
    private Func<long, long>? _oomEvictionCallback;

    internal ulong BufferImageGranularity => _bufferImageGranularity;
    internal ulong MinUniformBufferOffsetAlignment => _minUniformBufferOffsetAlignment;
    internal ulong MinStorageBufferOffsetAlignment => _minStorageBufferOffsetAlignment;
    internal ulong NonCoherentAtomSize => _nonCoherentAtomSize;
    internal uint MaxMemoryAllocationCount => _maxMemoryAllocationCount;

    internal long TotalAllocatedBytes => Math.Max(0L, Interlocked.Read(ref _totalAllocatedBytes));

    internal ulong GetTrackedHeapUsageBytes(uint heapIndex) =>
        heapIndex < (uint)_allocatedBytesByHeap.Length
            ? (ulong)Math.Max(0L, Interlocked.Read(ref _allocatedBytesByHeap[heapIndex]))
            : 0UL;

    internal int SlabCount
    {
        get
        {
            int count = 0;
            foreach (var pool in _pools.Values)
            {
                lock (pool.Sync)
                {
                    count += pool.Slabs.Count;
                }
            }
            return count;
        }
    }

    internal int DedicatedAllocationCount
    {
        get
        {
            lock (_dedicatedLock)
            {
                return _dedicatedAllocations.Count + _externalAllocations.Count;
            }
        }
    }

    internal VulkanMemoryAllocator(
        nint device,
        DeviceDispatch dev,
        ulong? slabSize = null,
        VkPhysicalDeviceMemoryProperties? memoryProperties = null,
        VkPhysicalDeviceLimits? limits = null,
        Func<uint, VulkanHeapBudgetSnapshot>? heapBudgetProvider = null,
        bool supportsMemoryPriority = false,
        bool supportsBufferDeviceAddress = false)
    {
        _device = device;
        _dev = dev;
        _fallbackSlabSize = Math.Max(4096UL, slabSize ?? DefaultSlabSize);
        if (memoryProperties is { } mp)
        {
            _hasMemoryProperties = true;
            _memoryProperties = mp;
        }
        _bufferImageGranularity = Math.Max(1UL, limits?.BufferImageGranularity ?? 1UL);
        _minUniformBufferOffsetAlignment = Math.Max(1UL, limits?.MinUniformBufferOffsetAlignment ?? 256UL);
        _minStorageBufferOffsetAlignment = Math.Max(1UL, limits?.MinStorageBufferOffsetAlignment ?? 16UL);
        _nonCoherentAtomSize = Math.Max(1UL, limits?.NonCoherentAtomSize ?? 1UL);
        _maxMemoryAllocationCount = limits is { MaxMemoryAllocationCount: > 0 } l ? l.MaxMemoryAllocationCount : uint.MaxValue;
        _heapBudgetProvider = heapBudgetProvider;
        _supportsMemoryPriority = supportsMemoryPriority;
        _supportsBufferDeviceAddress = supportsBufferDeviceAddress;
    }

    internal void SetRecoveryHooks(Action? pollAndDrain, Func<GpuMemoryTrimLevel, GpuMemoryTrimResult>? trimCaches)
    {
        lock (_recoveryLock)
        {
            _pollAndDrain = pollAndDrain;
            _trimCaches = trimCaches;
        }
    }

    internal void RegisterOomEvictionCallback(Func<long, long>? callback)
    {
        lock (_recoveryLock)
        {
            _oomEvictionCallback = callback;
        }
    }

    internal VulkanMemoryAllocation Allocate(ulong size, ulong alignment, uint memoryTypeIndex, bool hostVisible) =>
        Allocate(size, alignment, memoryTypeIndex, mapMemory: hostVisible, isOptimalImage: false, forceDedicated: false, dedicatedBuffer: 0UL, dedicatedImage: 0UL, priority: 0.5f, deviceAddress: false);

    internal VulkanMemoryAllocation Allocate(
        ulong size,
        ulong alignment,
        uint memoryTypeIndex,
        bool mapMemory,
        bool isOptimalImage,
        bool forceDedicated = false,
        ulong dedicatedBuffer = 0UL,
        ulong dedicatedImage = 0UL,
        float priority = 0.5f,
        bool deviceAddress = false,
        bool speculative = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ulong reqSize = Math.Max(1UL, size);
        ulong reqAlign = Math.Max(1UL, alignment);
        uint typeFlags = GetMemoryTypeFlags(memoryTypeIndex);
        bool isHostVisibleType = _hasMemoryProperties
            ? (typeFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0
            : mapMemory;
        bool isHostCoherentType = !_hasMemoryProperties || (typeFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;
        bool shouldMap = mapMemory && isHostVisibleType;
        bool useDeviceAddress = deviceAddress && _supportsBufferDeviceAddress;
        float clampedPriority = Math.Clamp(priority, 0f, 1f);
        ulong slabPageAlign = isHostVisibleType && !isHostCoherentType
            ? Math.Max(4096UL, _nonCoherentAtomSize)
            : 4096UL;

        if (mapMemory && !isHostVisibleType)
            throw CreateAllocationException($"Vulkan memory type {memoryTypeIndex} is not host visible.", VK_SUCCESS, reqSize, false);

        if (forceDedicated)
        {
            // A dedicated binding uses the exact size returned in VkMemoryRequirements.
            return AllocateDedicated(reqSize, memoryTypeIndex, shouldMap, dedicatedBuffer, dedicatedImage, clampedPriority, useDeviceAddress, speculative);
        }

        ulong requestedBytes = reqSize;
        if (isHostVisibleType && !isHostCoherentType)
        {
            reqAlign = Math.Max(reqAlign, _nonCoherentAtomSize);
            if (!TryAlignUp(reqSize, _nonCoherentAtomSize, out reqSize))
            {
                throw CreateAllocationException(
                    $"Vulkan allocation size overflow aligning {requestedBytes} bytes to nonCoherentAtomSize {_nonCoherentAtomSize}.",
                    VK_SUCCESS, requestedBytes, recoveryAttempted: false);
            }
        }

        var poolKey = new MemoryPoolKey(memoryTypeIndex, isOptimalImage, shouldMap, useDeviceAddress);
        var pool = GetOrCreatePool(poolKey);
        if (reqSize > pool.OversizedThreshold || reqAlign > pool.MaxSlabSize)
            return AllocateDedicated(requestedBytes, memoryTypeIndex, shouldMap, dedicatedBuffer, dedicatedImage, clampedPriority, useDeviceAddress, speculative);

        // The first block starts at offset zero regardless of its binding alignment.
        ulong minimum = AlignUp(Math.Max(MinTlsfBlockSize, reqSize), MinTlsfBlockSize);
        bool recoveryAttempted = false;
        bool minimumOnly = false;
        while (true)
        {
            ulong desired;
            lock (pool.Sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (TryAllocateFromSlabsLocked(pool.Slabs, reqSize, reqAlign, requestedBytes, out var reused))
                    return reused;

                // A large image can exceed a power of two by only its metadata.
                // Keep the usual growth for small resources, but round a larger
                // single request to a pool increment instead of doubling it.
                ulong increment = Math.Max(slabPageAlign, pool.InitialSlabSize);
                ulong capacity = minimum > pool.NextSlabSize ? AlignUp(minimum, increment) : pool.NextSlabSize;
                desired = minimumOnly ? minimum : Math.Min(pool.MaxSlabSize, AlignUp(capacity, slabPageAlign));
            }

            int result = VK_SUCCESS;
            Refusal? denied = Admit(memoryTypeIndex, minimum, desired, out ulong granted);
            if (denied == null)
            {
                bool committed = false;
                try
                {
                    lock (pool.Sync)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (TryAllocateFromSlabsLocked(pool.Slabs, reqSize, reqAlign, requestedBytes, out var racedReuse))
                            return racedReuse;

                        result = TryCreateSlabWithReservedSlotLocked(pool, poolKey, granted, clampedPriority, out var created);
                        if (created != null)
                        {
                            if (!created.TryAllocate(reqSize, reqAlign, requestedBytes, out var allocation))
                            {
                                pool.Slabs.Remove(created);
                                if (created.MappedPtr != null) _dev.UnmapMemory(_device, created.Memory);
                                _dev.FreeMemory(_device, created.Memory, null);
                                throw new InvalidOperationException("Failed to suballocate from newly created Vulkan memory slab.");
                            }

                            committed = true;
                            ulong grown = granted <= ulong.MaxValue / 2UL ? granted * 2UL : pool.MaxSlabSize;
                            pool.NextSlabSize = granted < desired || minimumOnly
                                ? Math.Max(pool.InitialSlabSize, granted)
                                : Math.Min(pool.MaxSlabSize, grown);
                            return allocation;
                        }
                    }
                }
                finally
                {
                    CompleteAdmission(memoryTypeIndex, granted, committed);
                }
            }

            // Discard speculative growth before evicting resident resources.
            if (IsRecoverableMemoryError(result) && granted > minimum)
            {
                Record("shrink", memoryTypeIndex, granted, result);
                minimumOnly = true;
                continue;
            }
            if (!speculative && TryRecover(memoryTypeIndex, minimum, result, denied, ref recoveryAttempted,
                    out var drained, new SlabRequest(pool, reqSize, reqAlign, requestedBytes)))
            {
                if (drained.IsValid) return drained;
                minimumOnly = true;
                continue;
            }

            throw NativeFailure(poolKey.IsOptimalImage ? "optimal image slab" : "linear slab",
                memoryTypeIndex, requestedBytes, granted, result, denied, recoveryAttempted, speculative);
        }
    }

    internal VulkanMemoryAllocation AllocateDedicated(
        ulong size,
        uint memoryTypeIndex,
        bool mapMemory,
        ulong dedicatedBuffer = 0UL,
        ulong dedicatedImage = 0UL,
        float priority = 0.5f,
        bool deviceAddress = false,
        bool speculative = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ulong reqSize = Math.Max(1UL, size);
        uint typeFlags = GetMemoryTypeFlags(memoryTypeIndex);
        bool isHostVisibleType = _hasMemoryProperties
            ? (typeFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0
            : mapMemory;
        if (mapMemory && !isHostVisibleType)
            throw CreateAllocationException($"Vulkan memory type {memoryTypeIndex} is not host visible.", VK_SUCCESS, reqSize, false);

        bool recoveryAttempted = false;
        while (true)
        {
            int result = VK_SUCCESS;
            Refusal? denied = Admit(memoryTypeIndex, reqSize, reqSize, out ulong granted);
            if (denied == null)
            {
                bool committed = false;
                try
                {
                    committed = TryAllocateDedicatedRaw(reqSize, memoryTypeIndex, mapMemory, dedicatedBuffer, dedicatedImage,
                        Math.Clamp(priority, 0f, 1f), deviceAddress && _supportsBufferDeviceAddress, out var allocation, out result);
                    if (committed) return allocation;
                }
                finally
                {
                    CompleteAdmission(memoryTypeIndex, granted, committed);
                }
            }
            if (speculative || !TryRecover(memoryTypeIndex, reqSize, result, denied, ref recoveryAttempted, out _))
                throw NativeFailure("dedicated", memoryTypeIndex, reqSize, granted, result, denied, recoveryAttempted, speculative);
        }
    }

    internal int AllocateRawMemoryWithRecovery(VkMemoryAllocateInfo* allocInfo, ulong requestedBytes, out ulong memory)
    {
        memory = 0;
        uint type = allocInfo->MemoryTypeIndex;
        ulong size = allocInfo->AllocationSize;
        bool recoveryAttempted = false;
        while (true)
        {
            int result = VK_SUCCESS;
            Refusal? denied = Admit(type, size, size, out ulong granted);
            if (denied == null)
            {
                ulong mem = 0;
                try
                {
                    result = _dev.AllocateMemory(_device, allocInfo, null, &mem);
                    if (result == VK_SUCCESS && mem != 0)
                    {
                        lock (_dedicatedLock)
                        {
                            ObjectDisposedException.ThrowIf(_disposed, this);
                            _externalAllocations.Add(mem, (size, type));
                            memory = mem;
                        }
                        return VK_SUCCESS;
                    }
                }
                finally
                {
                    if (memory == 0 && result == VK_SUCCESS && mem != 0)
                        _dev.FreeMemory(_device, mem, null);
                    CompleteAdmission(type, granted, memory != 0);
                }
            }
            if (!TryRecover(type, size, result, denied, ref recoveryAttempted, out _))
                throw NativeFailure("external", type, requestedBytes, granted, result, denied, recoveryAttempted);
        }
    }

    internal void UnregisterExternalAllocation(ulong memory)
    {
        lock (_dedicatedLock)
        {
            if (_externalAllocations.Remove(memory, out var entry))
            {
                SubtractTrackedBytes(entry.Size, entry.MemoryTypeIndex);
                DecrementLiveAllocationCount();
            }
        }
    }

    private readonly record struct SlabRequest(MemoryPoolState Pool, ulong Size, ulong Alignment, ulong RequestedBytes);

    private bool TryRecover(uint type, ulong requested, int result, Refusal? denied, ref bool attempted,
        out VulkanMemoryAllocation reused, SlabRequest? slab = null)
    {
        reused = default;
        if (attempted || (denied == null && !IsRecoverableMemoryError(result)))
            return false;

        Action? drain;
        Func<GpuMemoryTrimLevel, GpuMemoryTrimResult>? trim;
        Func<long, long>? evict;
        lock (_recoveryLock)
        {
            // Never wait for another recovery. A callback can allocate or hold a lock needed by the caller.
            if (_inRecovery) return false;
            ObjectDisposedException.ThrowIf(!TryBeginNativeOperation(), this);
            _inRecovery = true;
            attempted = true;
            drain = _pollAndDrain;
            trim = _trimCaches;
            evict = _oomEvictionCallback;
        }

        try
        {
            bool knownHeap = TryGetHeapIndex(type, out uint heap);
            ulong Usage() => knownHeap ? GetTrackedHeapUsageBytes(heap) : (ulong)TotalAllocatedBytes;
            ulong before = Usage();
            bool Progress()
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (denied is { IsBudget: false })
                    return Interlocked.Read(ref _liveVkAllocationCount) < _maxMemoryAllocationCount;
                if (denied is not { IsBudget: true } || !knownHeap)
                    return Usage() < before;

                var state = _heaps[heap];
                lock (state)
                {
                    var budget = ReadBudget(heap);
                    ulong used = SaturatingAdd(Math.Max(budget.Usage, GetTrackedHeapUsageBytes(heap)), state.Pending);
                    return used <= budget.EffectiveLimit && requested <= budget.EffectiveLimit - used;
                }
            }

            bool DrainAndCheck(out VulkanMemoryAllocation allocation)
            {
                allocation = default;
                ObjectDisposedException.ThrowIf(_disposed, this);
                drain?.Invoke();
                ObjectDisposedException.ThrowIf(_disposed, this);
                // A completed command can release exactly the range needed without changing heap usage.
                // Claim it atomically before an eviction callback or concurrent allocation can consume it.
                if (slab is { } request)
                {
                    lock (request.Pool.Sync)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (TryAllocateFromSlabsLocked(request.Pool.Slabs, request.Size, request.Alignment,
                                request.RequestedBytes, out allocation))
                            return true;
                    }
                }
                if (Progress()) return true;
                TrimEmptySlabs(includeLastSlab: true);
                return Progress();
            }

            if (knownHeap) Interlocked.Increment(ref _heaps[heap].Recoveries);
            Record("recover", type, requested, result);
            if (DrainAndCheck(out reused)) return true;
            if (trim != null)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                trim(GpuMemoryTrimLevel.EmergencyOom);
                if (DrainAndCheck(out reused)) return true;
            }
            if (evict == null) return false;
            ObjectDisposedException.ThrowIf(_disposed, this);
            evict((long)Math.Min(requested, (ulong)long.MaxValue));
            return DrainAndCheck(out reused);
        }
        finally
        {
            lock (_recoveryLock) _inRecovery = false;
            EndNativeOperation();
        }
    }

    private bool TryReserveAllocationSlot()
    {
        while (true)
        {
            long current = Interlocked.Read(ref _liveVkAllocationCount);
            if (current >= _maxMemoryAllocationCount)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _liveVkAllocationCount, current + 1L, current) == current)
            {
                return true;
            }
        }
    }

    private bool TryBeginNativeOperation()
    {
        lock (_lifetimeLock)
        {
            if (_disposed || _device == 0)
            {
                return false;
            }
            _activeNativeOperations++;
            return true;
        }
    }

    private void EndNativeOperation()
    {
        lock (_lifetimeLock)
        {
            if (_activeNativeOperations > 0)
            {
                _activeNativeOperations--;
            }
            if (_activeNativeOperations == 0 && _disposed)
            {
                Monitor.PulseAll(_lifetimeLock);
            }
        }
    }

    private bool TryAllocateDedicatedRaw(
        ulong size,
        uint memoryTypeIndex,
        bool mapMemory,
        ulong dedicatedBuffer,
        ulong dedicatedImage,
        float priority,
        bool deviceAddress,
        out VulkanMemoryAllocation allocation,
        out int result)
    {
        void* pNext = null;
        var dedicatedInfo = new VkMemoryDedicatedAllocateInfo
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
            Buffer = dedicatedBuffer,
            Image = dedicatedImage
        };
        if (dedicatedBuffer != 0 || dedicatedImage != 0)
        {
            dedicatedInfo.PNext = pNext;
            pNext = &dedicatedInfo;
        }

        var flagsInfo = new VkMemoryAllocateFlagsInfo
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_FLAGS_INFO,
            Flags = VK_MEMORY_ALLOCATE_DEVICE_ADDRESS_BIT
        };
        if (deviceAddress)
        {
            flagsInfo.PNext = pNext;
            pNext = &flagsInfo;
        }

        var priorityInfo = new VkMemoryPriorityAllocateInfoEXT
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_PRIORITY_ALLOCATE_INFO_EXT,
            Priority = priority
        };
        if (_supportsMemoryPriority)
        {
            priorityInfo.PNext = pNext;
            pNext = &priorityInfo;
        }

        var allocInfo = new VkMemoryAllocateInfo
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
            PNext = pNext,
            AllocationSize = size,
            MemoryTypeIndex = memoryTypeIndex
        };

        ulong mem = 0;
        result = _dev.AllocateMemory(_device, &allocInfo, null, &mem);
        if (result != VK_SUCCESS || mem == 0)
        {
            allocation = default;
            return false;
        }

        void* mapped = null;
        if (mapMemory)
        {
            int mapRes = _dev.MapMemory(_device, mem, 0, size, 0, &mapped);
            if (mapRes != VK_SUCCESS || mapped == null)
            {
                _dev.FreeMemory(_device, mem, null);
                throw NativeFailure("vkMapMemory(dedicated)", memoryTypeIndex, size, size,
                    mapRes == VK_SUCCESS ? VK_ERROR_MEMORY_MAP_FAILED : mapRes, null, attempted: false);
            }
        }

        try
        {
            lock (_dedicatedLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _dedicatedAllocations.Add(mem, (mapped != null, size, memoryTypeIndex));
            }
        }
        catch
        {
            if (mapped != null) _dev.UnmapMemory(_device, mem);
            _dev.FreeMemory(_device, mem, null);
            throw;
        }
        allocation = new VulkanMemoryAllocation(mem, 0UL, size, memoryTypeIndex, mapped, null, isDedicated: true, blockIndex: -1, backingSize: size);
        result = VK_SUCCESS;
        return true;
    }

    private int TryCreateSlabWithReservedSlotLocked(MemoryPoolState pool, MemoryPoolKey poolKey, ulong slabSize, float priority, out MemorySlab? slab)
    {
        void* pNext = null;
        var flagsInfo = new VkMemoryAllocateFlagsInfo
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_FLAGS_INFO,
            Flags = VK_MEMORY_ALLOCATE_DEVICE_ADDRESS_BIT
        };
        if (poolKey.DeviceAddress)
        {
            flagsInfo.PNext = pNext;
            pNext = &flagsInfo;
        }

        var priorityInfo = new VkMemoryPriorityAllocateInfoEXT
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_PRIORITY_ALLOCATE_INFO_EXT,
            Priority = priority
        };
        if (_supportsMemoryPriority)
        {
            priorityInfo.PNext = pNext;
            pNext = &priorityInfo;
        }

        var allocInfo = new VkMemoryAllocateInfo
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
            PNext = pNext,
            AllocationSize = slabSize,
            MemoryTypeIndex = poolKey.MemoryTypeIndex
        };

        ulong mem = 0;
        int res = _dev.AllocateMemory(_device, &allocInfo, null, &mem);
        if (res != VK_SUCCESS || mem == 0)
        {
            slab = null;
            return res;
        }

        void* mapped = null;
        if (poolKey.IsMapped)
        {
            int mapRes = _dev.MapMemory(_device, mem, 0, slabSize, 0, &mapped);
            if (mapRes != VK_SUCCESS || mapped == null)
            {
                _dev.FreeMemory(_device, mem, null);
                throw NativeFailure("vkMapMemory(slab)", poolKey.MemoryTypeIndex, slabSize, slabSize,
                    mapRes == VK_SUCCESS ? VK_ERROR_MEMORY_MAP_FAILED : mapRes, null, attempted: false);
            }
        }

        try
        {
            slab = new MemorySlab(poolKey, mem, slabSize, mapped);
            pool.Slabs.Add(slab);
        }
        catch
        {
            if (mapped != null) _dev.UnmapMemory(_device, mem);
            _dev.FreeMemory(_device, mem, null);
            throw;
        }
        return VK_SUCCESS;
    }

    private MemoryPoolState GetOrCreatePool(MemoryPoolKey poolKey)
    {
        return _pools.GetOrAdd(poolKey, CreatePoolState);
    }

    internal ulong GetPoolOversizedThreshold(uint memoryTypeIndex)
    {
        ulong maxPoolSlab = ComputePoolMaxSlabSize(memoryTypeIndex);
        return Math.Max(4096UL, maxPoolSlab / 2UL);
    }

    private MemoryPoolState CreatePoolState(MemoryPoolKey poolKey)
    {
        ulong maxPoolSlab = ComputePoolMaxSlabSize(poolKey.MemoryTypeIndex);
        ulong initialSlab = Math.Min(InitialSlabSize, maxPoolSlab);
        ulong oversizedThreshold = Math.Max(4096UL, maxPoolSlab / 2UL);
        return new MemoryPoolState(initialSlab, maxPoolSlab, oversizedThreshold);
    }

    private ulong ComputePoolMaxSlabSize(uint memoryTypeIndex)
    {
        ulong maxPoolSlab = _fallbackSlabSize;
        if (_hasMemoryProperties && memoryTypeIndex < Math.Min(_memoryProperties.MemoryTypeCount, 32u))
        {
            var memType = _memoryProperties.MemoryTypes[(int)memoryTypeIndex];
            uint heapIndex = memType.HeapIndex;
            if (heapIndex < Math.Min(_memoryProperties.MemoryHeapCount, 16u))
            {
                ulong heapSize = _memoryProperties.MemoryHeaps[(int)heapIndex].Size;
                if (heapSize > 0)
                {
                    bool isDeviceLocal = (memType.PropertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) != 0;
                    bool isHostVisible = (memType.PropertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
                    ulong targetSlab;
                    if (isDeviceLocal && !isHostVisible)
                    {
                        targetSlab = heapSize / 32UL;
                    }
                    else if (!isDeviceLocal && isHostVisible)
                    {
                        targetSlab = heapSize / 128UL;
                    }
                    else if (isDeviceLocal && isHostVisible)
                    {
                        // Allow small discrete BAR heaps (e.g. 256 MiB -> 16 MiB slabs) to suballocate
                        // 4-8 MiB upload chunks without dedicated allocs, while keeping large ReBAR/APU heaps compact.
                        ulong barShare = heapSize / 16UL;
                        ulong vramBound = ResolveMaxPureDeviceLocalSlabBytes();
                        targetSlab = vramBound > 0UL ? Math.Min(barShare, vramBound) : heapSize / 64UL;
                    }
                    else
                    {
                        targetSlab = heapSize / 64UL;
                    }
                    maxPoolSlab = RoundDownPowerOfTwo(Math.Max(MinHeapClampedSlabSize, targetSlab));
                }
            }
        }
        return maxPoolSlab;
    }

    private ulong ResolveMaxPureDeviceLocalSlabBytes()
    {
        if (!_hasMemoryProperties)
        {
            return 0UL;
        }
        uint typeCount = Math.Min(_memoryProperties.MemoryTypeCount, 32u);
        uint heapCount = Math.Min(_memoryProperties.MemoryHeapCount, 16u);
        ulong bestHeapSize = 0UL;
        for (uint i = 0; i < typeCount; i++)
        {
            var mt = _memoryProperties.MemoryTypes[(int)i];
            if (mt.HeapIndex >= heapCount) continue;
            bool isDeviceLocal = (mt.PropertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT) != 0;
            bool isHostVisible = (mt.PropertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0;
            if (isDeviceLocal && !isHostVisible)
            {
                ulong sz = _memoryProperties.MemoryHeaps[(int)mt.HeapIndex].Size;
                if (sz > bestHeapSize) bestHeapSize = sz;
            }
        }
        return bestHeapSize > 0UL ? RoundDownPowerOfTwo(Math.Max(MinHeapClampedSlabSize, bestHeapSize / 32UL)) : 0UL;
    }

    private bool IsHeapUnderBudgetPressure(uint memoryTypeIndex, ulong slabSize)
    {
        if (_heapBudgetProvider == null || !_hasMemoryProperties || memoryTypeIndex >= Math.Min(_memoryProperties.MemoryTypeCount, 32u))
        {
            return false;
        }
        uint heapIndex = _memoryProperties.MemoryTypes[(int)memoryTypeIndex].HeapIndex;
        if (heapIndex >= Math.Min(_memoryProperties.MemoryHeapCount, 16u))
        {
            return false;
        }
        VulkanHeapBudgetSnapshot budget = _heapBudgetProvider(heapIndex);
        return budget.AvailableBytes < slabSize;
    }

    private uint GetMemoryTypeFlags(uint memoryTypeIndex)
    {
        if (!_hasMemoryProperties || memoryTypeIndex >= Math.Min(_memoryProperties.MemoryTypeCount, 32u))
        {
            return 0u;
        }
        return _memoryProperties.MemoryTypes[(int)memoryTypeIndex].PropertyFlags;
    }

    private static bool TryAllocateFromSlabsLocked(List<MemorySlab> slabs, ulong size, ulong alignment, ulong requestedBytes, out VulkanMemoryAllocation allocation)
    {
        for (int s = 0; s < slabs.Count; s++)
        {
            if (slabs[s].TryAllocate(size, alignment, requestedBytes, out allocation))
            {
                return true;
            }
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
            if (!TryBeginNativeOperation())
            {
                return;
            }
            try
            {
                bool removed;
                (bool IsMapped, ulong Size, uint MemoryTypeIndex) entry;
                lock (_dedicatedLock)
                {
                    if (_disposed || _device == 0)
                    {
                        return;
                    }
                    removed = _dedicatedAllocations.Remove(allocation.Memory, out entry);
                }

                if (!removed)
                {
                    return;
                }

                if (entry.IsMapped)
                {
                    _dev.UnmapMemory(_device, allocation.Memory);
                }
                _dev.FreeMemory(_device, allocation.Memory, null);
                SubtractTrackedBytes(entry.Size, entry.MemoryTypeIndex);
                DecrementLiveAllocationCount();
            }
            finally
            {
                EndNativeOperation();
            }
            return;
        }

        if (!_pools.TryGetValue(slab.PoolKey, out var pool))
        {
            return;
        }

        if (!TryBeginNativeOperation())
        {
            return;
        }
        try
        {
            MemorySlab? slabToDestroy = null;
            bool checkPressureOutsideLock = false;
            ulong candidateSlabSize = 0UL;
            uint candidateMemoryType = 0u;

            lock (pool.Sync)
            {
                if (_disposed)
                {
                    return;
                }

                slab.FreeBlock(allocation.BlockIndex, allocation.Offset, allocation.Size);

                if (slab.ActiveAllocations == 0)
                {
                    int emptyCount = 0;
                    for (int i = 0; i < pool.Slabs.Count; i++)
                    {
                        if (pool.Slabs[i].ActiveAllocations == 0)
                        {
                            emptyCount++;
                        }
                    }

                    if (emptyCount > 1)
                    {
                        pool.Slabs.Remove(slab);
                        slabToDestroy = slab;
                        if (slab.Size > pool.InitialSlabSize && pool.NextSlabSize > pool.InitialSlabSize)
                        {
                            pool.NextSlabSize = Math.Max(pool.InitialSlabSize, pool.NextSlabSize / 2UL);
                        }
                    }
                    else
                    {
                        // Keep one warm empty spare slab unless live heap budget shows pressure (queried outside pool.Sync).
                        checkPressureOutsideLock = true;
                        candidateSlabSize = slab.Size;
                        candidateMemoryType = slab.MemoryTypeIndex;
                    }
                }
            }

            if (checkPressureOutsideLock && IsHeapUnderBudgetPressure(candidateMemoryType, candidateSlabSize))
            {
                lock (pool.Sync)
                {
                    if (!_disposed && slab.ActiveAllocations == 0 && pool.Slabs.Remove(slab))
                    {
                        slabToDestroy = slab;
                    }
                }
            }

            if (slabToDestroy != null)
            {
                DestroySlab(slabToDestroy);
            }
        }
        finally
        {
            EndNativeOperation();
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
            DecrementLiveAllocationCount();
        }

        SubtractTrackedBytes(slab.Size, slab.MemoryTypeIndex);
    }

    internal int TrimEmptySlabs(bool includeLastSlab = true) => TrimEmptySlabsWithBytes(includeLastSlab).FreedCount;

    internal (int FreedCount, long ReclaimedBytes) TrimEmptySlabsWithBytes(bool includeLastSlab = true)
    {
        if (!TryBeginNativeOperation())
        {
            return (0, 0L);
        }

        try
        {
            int freedCount = 0;
            ulong reclaimedBytes = 0UL;
            List<MemorySlab>? toDestroy = null;

            foreach (var pool in _pools.Values)
            {
                lock (pool.Sync)
                {
                    if (_disposed)
                    {
                        break;
                    }
                    var list = pool.Slabs;
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (!includeLastSlab && list.Count <= 1)
                        {
                            break;
                        }
                        if (list[i].ActiveAllocations == 0)
                        {
                            var slab = list[i];
                            list.RemoveAt(i);
                            reclaimedBytes = SaturatingAdd(reclaimedBytes, slab.Size);
                            (toDestroy ??= []).Add(slab);
                            freedCount++;
                        }
                    }
                    if (list.Count == 0)
                    {
                        pool.NextSlabSize = pool.InitialSlabSize;
                    }
                }
            }

            if (toDestroy != null)
            {
                for (int i = 0; i < toDestroy.Count; i++)
                {
                    DestroySlab(toDestroy[i]);
                }
            }

            return (freedCount, (long)Math.Min(reclaimedBytes, (ulong)long.MaxValue));
        }
        finally
        {
            EndNativeOperation();
        }
    }

    internal GpuFragmentationMetrics QueryFragmentationMetrics()
    {
        if (_disposed)
        {
            return default;
        }

        ulong slabAllocated = 0UL;
        ulong suballocUsed = 0UL;
        ulong freeBytes = 0UL;
        ulong largestFreeSpan = 0UL;
        int freeSpanCount = 0;
        int slabCount = 0;

        foreach (var pool in _pools.Values)
        {
            lock (pool.Sync)
            {
                if (_disposed)
                {
                    return default;
                }
                var list = pool.Slabs;
                for (int s = 0; s < list.Count; s++)
                {
                    var slab = list[s];
                    slabCount++;
                    slabAllocated = SaturatingAdd(slabAllocated, slab.Size);
                    ulong slabFree = 0UL;
                    slab.AccumulateFreeStats(ref slabFree, ref largestFreeSpan, ref freeSpanCount);
                    freeBytes = SaturatingAdd(freeBytes, slabFree);
                    ulong used = slab.Size > slabFree ? slab.Size - slabFree : 0UL;
                    suballocUsed = SaturatingAdd(suballocUsed, used);
                }
            }
        }

        ulong dedicatedBytes = 0UL;
        int dedicatedCount;
        lock (_dedicatedLock)
        {
            dedicatedCount = _dedicatedAllocations.Count + _externalAllocations.Count;
            foreach (var entry in _dedicatedAllocations.Values)
            {
                dedicatedBytes = SaturatingAdd(dedicatedBytes, entry.Size);
            }
            foreach (var entry in _externalAllocations.Values)
            {
                dedicatedBytes = SaturatingAdd(dedicatedBytes, entry.Size);
            }
        }

        ulong totalAllocated = SaturatingAdd(slabAllocated, dedicatedBytes);
        return new GpuFragmentationMetrics(
            AllocatedDeviceBytes: (long)Math.Min(totalAllocated, (ulong)long.MaxValue),
            SuballocatedUsedBytes: (long)Math.Min(suballocUsed, (ulong)long.MaxValue),
            FreeBytes: (long)Math.Min(freeBytes, (ulong)long.MaxValue),
            LargestFreeSpanBytes: (long)Math.Min(largestFreeSpan, (ulong)long.MaxValue),
            FreeSpanCount: freeSpanCount,
            SlabCount: slabCount,
            DedicatedAllocationCount: dedicatedCount,
            DedicatedBytes: (long)Math.Min(dedicatedBytes, (ulong)long.MaxValue));
    }

    internal static bool IsRecoverableMemoryError(int vkResult) =>
        vkResult == VK_ERROR_OUT_OF_DEVICE_MEMORY;

    private static GpuMemoryAllocationException CreateAllocationException(
        string message,
        int nativeErrorCode,
        ulong requestedBytes,
        bool recoveryAttempted)
    {
        GpuAllocationFailureKind kind = nativeErrorCode switch
        {
            VK_ERROR_OUT_OF_HOST_MEMORY => GpuAllocationFailureKind.OutOfHostMemory,
            VK_ERROR_FRAGMENTED_POOL => GpuAllocationFailureKind.FragmentedPool,
            VK_ERROR_DEVICE_LOST => GpuAllocationFailureKind.DeviceRemoved,
            VK_ERROR_OUT_OF_DEVICE_MEMORY => GpuAllocationFailureKind.OutOfDeviceMemory,
            _ => GpuAllocationFailureKind.None
        };
        return new GpuMemoryAllocationException(
            message,
            kind,
            "Vulkan",
            requestedBytes: (long)Math.Min(requestedBytes, (ulong)long.MaxValue),
            nativeErrorCode: nativeErrorCode,
            recoveryAttempted: recoveryAttempted);
    }

    internal static bool TryAlignUp(ulong value, ulong alignment, out ulong result)
    {
        if (alignment <= 1UL)
        {
            result = value;
            return true;
        }
        ulong rem = value % alignment;
        if (rem == 0UL)
        {
            result = value;
            return true;
        }
        ulong padding = alignment - rem;
        if (ulong.MaxValue - value < padding)
        {
            result = 0UL;
            return false;
        }
        result = value + padding;
        return true;
    }

    internal static ulong AlignUp(ulong value, ulong alignment) =>
        TryAlignUp(value, alignment, out ulong aligned) ? aligned : ulong.MaxValue;

    internal static ulong RoundDownPowerOfTwo(ulong value)
    {
        if (value <= 1UL)
        {
            return Math.Max(1UL, value);
        }
        ulong p = 1UL;
        while (p <= ulong.MaxValue / 2UL && p * 2UL <= value)
        {
            p *= 2UL;
        }
        return p;
    }

    private static ulong SaturatingAdd(ulong current, ulong delta) =>
        ulong.MaxValue - current < delta ? ulong.MaxValue : current + delta;

    private void AddTrackedBytes(ulong delta, uint memoryTypeIndex)
    {
        Interlocked.Increment(ref _nativeMemoryAllocations);
        long signedDelta = (long)Math.Min(delta, (ulong)long.MaxValue);
        Interlocked.Add(ref _totalAllocatedBytes, signedDelta);
        if (TryGetHeapIndex(memoryTypeIndex, out uint heapIndex))
        {
            Interlocked.Add(ref _allocatedBytesByHeap[heapIndex], signedDelta);
            Record("reserve", memoryTypeIndex, delta, VK_SUCCESS);
        }
    }

    private void SubtractTrackedBytes(ulong delta, uint memoryTypeIndex)
    {
        long signedDelta = (long)Math.Min(delta, (ulong)long.MaxValue);
        long updated = Interlocked.Add(ref _totalAllocatedBytes, -signedDelta);
        if (updated < 0L)
        {
            Interlocked.CompareExchange(ref _totalAllocatedBytes, 0L, updated);
        }
        if (TryGetHeapIndex(memoryTypeIndex, out uint heapIndex))
        {
            Interlocked.Add(ref _heaps[heapIndex].Released, signedDelta);
            long heapUpdated = Interlocked.Add(ref _allocatedBytesByHeap[heapIndex], -signedDelta);
            Record("release", memoryTypeIndex, delta, VK_SUCCESS);
            if (heapUpdated < 0L)
            {
                Interlocked.CompareExchange(ref _allocatedBytesByHeap[heapIndex], 0L, heapUpdated);
            }
        }
    }

    private bool TryGetHeapIndex(uint memoryTypeIndex, out uint heapIndex)
    {
        if (_hasMemoryProperties && memoryTypeIndex < Math.Min(_memoryProperties.MemoryTypeCount, 32u))
        {
            uint hi = _memoryProperties.MemoryTypes[(int)memoryTypeIndex].HeapIndex;
            if (hi < (uint)_allocatedBytesByHeap.Length)
            {
                heapIndex = hi;
                return true;
            }
        }
        heapIndex = 0u;
        return false;
    }

    private void DecrementLiveAllocationCount()
    {
        long updated = Interlocked.Decrement(ref _liveVkAllocationCount);
        if (updated < 0L)
        {
            Interlocked.CompareExchange(ref _liveVkAllocationCount, 0L, updated);
        }
    }

    public void Dispose()
    {
        lock (_lifetimeLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            while (_activeNativeOperations > 0)
            {
                Monitor.Wait(_lifetimeLock);
            }
        }

        lock (_recoveryLock)
        {
            _pollAndDrain = null;
            _trimCaches = null;
            _oomEvictionCallback = null;
            Monitor.PulseAll(_recoveryLock);
        }

        foreach (var pool in _pools.Values)
        {
            lock (pool.Sync)
            {
                for (int i = 0; i < pool.Slabs.Count; i++)
                {
                    DestroySlab(pool.Slabs[i]);
                }
                pool.Slabs.Clear();
            }
        }
        _pools.Clear();

        lock (_dedicatedLock)
        {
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
            _externalAllocations.Clear();
        }

        for (int i = 0; i < _allocatedBytesByHeap.Length; i++)
        {
            Interlocked.Exchange(ref _allocatedBytesByHeap[i], 0L);
        }
        Interlocked.Exchange(ref _liveVkAllocationCount, 0L);
        Interlocked.Exchange(ref _totalAllocatedBytes, 0L);
    }
}
