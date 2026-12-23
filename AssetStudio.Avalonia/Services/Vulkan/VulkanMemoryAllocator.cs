using System;
using System.Collections.Generic;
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
/// Thread-safe slab suballocator for Vulkan device memory with separate linear and optimal-image
/// pools per memory type, adaptive progressive slab sizing, best-fit span selection, dedicated
/// allocation requirements support, fragmentation metrics, and OOM/fragmentation recovery.
/// </summary>
internal sealed unsafe class VulkanMemoryAllocator : IDisposable
{
    internal const ulong InitialSlabSize = 4UL * 1024UL * 1024UL;
    internal const ulong DefaultSlabSize = 64UL * 1024UL * 1024UL;
    private const ulong MinHeapClampedSlabSize = 256UL * 1024UL;

    private readonly record struct MemoryPoolKey(uint MemoryTypeIndex, bool IsOptimalImage, bool IsMapped);

    private readonly struct FreeSpan(ulong offset, ulong size)
    {
        public ulong Offset { get; } = offset;
        public ulong Size { get; } = size;
    }

    private sealed class MemorySlab(MemoryPoolKey poolKey, ulong memory, ulong size, void* mappedPtr)
    {
        public MemoryPoolKey PoolKey { get; } = poolKey;
        public uint MemoryTypeIndex => PoolKey.MemoryTypeIndex;
        public ulong Memory { get; } = memory;
        public ulong Size { get; } = size;
        public void* MappedPtr { get; } = mappedPtr;
        public List<FreeSpan> FreeSpans { get; } = [new FreeSpan(0, size)];
        public int ActiveAllocations;
    }

    private sealed class MemoryPoolState(ulong initialSlabSize, ulong maxSlabSize, ulong oversizedThreshold)
    {
        public List<MemorySlab> Slabs { get; } = new(2);
        public ulong InitialSlabSize { get; } = initialSlabSize;
        public ulong MaxSlabSize { get; } = maxSlabSize;
        public ulong OversizedThreshold { get; } = oversizedThreshold;
        public ulong NextSlabSize { get; set; } = initialSlabSize;
    }

    private readonly object _lock = new();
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
    private readonly Dictionary<MemoryPoolKey, MemoryPoolState> _pools = new();
    private readonly Dictionary<ulong, (bool IsMapped, ulong Size, uint MemoryTypeIndex)> _dedicatedAllocations = new();
    private readonly Dictionary<ulong, (ulong Size, uint MemoryTypeIndex)> _externalAllocations = new();
    private ulong _totalAllocatedBytes;
    private uint _liveVkAllocationCount;
    private bool _inRecovery;
    private bool _disposed;
    private Action? _pollAndDrain;
    private Func<GpuMemoryTrimLevel, GpuMemoryTrimResult>? _trimCaches;
    private Func<long, long>? _oomEvictionCallback;

    internal ulong BufferImageGranularity => _bufferImageGranularity;
    internal ulong MinUniformBufferOffsetAlignment => _minUniformBufferOffsetAlignment;
    internal ulong MinStorageBufferOffsetAlignment => _minStorageBufferOffsetAlignment;
    internal ulong NonCoherentAtomSize => _nonCoherentAtomSize;
    internal uint MaxMemoryAllocationCount => _maxMemoryAllocationCount;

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
                foreach (var pool in _pools.Values) count += pool.Slabs.Count;
                return count;
            }
        }
    }

    internal int DedicatedAllocationCount
    {
        get
        {
            lock (_lock)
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
        VkPhysicalDeviceLimits? limits = null)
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
    }

    internal void SetRecoveryHooks(Action? pollAndDrain, Func<GpuMemoryTrimLevel, GpuMemoryTrimResult>? trimCaches)
    {
        lock (_lock)
        {
            _pollAndDrain = pollAndDrain;
            _trimCaches = trimCaches;
        }
    }

    internal void RegisterOomEvictionCallback(Func<long, long>? callback)
    {
        lock (_lock)
        {
            _oomEvictionCallback = callback;
        }
    }

    internal VulkanMemoryAllocation Allocate(ulong size, ulong alignment, uint memoryTypeIndex, bool hostVisible) =>
        Allocate(size, alignment, memoryTypeIndex, mapMemory: hostVisible, isOptimalImage: false, forceDedicated: false, dedicatedBuffer: 0UL, dedicatedImage: 0UL);

    internal VulkanMemoryAllocation Allocate(
        ulong size,
        ulong alignment,
        uint memoryTypeIndex,
        bool mapMemory,
        bool isOptimalImage,
        bool forceDedicated = false,
        ulong dedicatedBuffer = 0UL,
        ulong dedicatedImage = 0UL)
    {
        ulong reqSize = Math.Max(1UL, size);
        ulong reqAlign = Math.Max(1UL, alignment);
        uint typeFlags = GetMemoryTypeFlags(memoryTypeIndex);
        bool isHostVisibleType = _hasMemoryProperties
            ? (typeFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0
            : mapMemory;
        bool isHostCoherentType = !_hasMemoryProperties || (typeFlags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT) != 0;
        bool shouldMap = mapMemory && isHostVisibleType;

        if (isHostVisibleType && !isHostCoherentType)
        {
            reqAlign = Math.Max(reqAlign, _nonCoherentAtomSize);
            if (!TryAlignUp(reqSize, _nonCoherentAtomSize, out ulong alignedReqSize))
            {
                throw CreateAllocationException(
                    $"Vulkan allocation size overflow aligning {reqSize} bytes to nonCoherentAtomSize {_nonCoherentAtomSize}.",
                    VK_ERROR_OUT_OF_HOST_MEMORY,
                    reqSize,
                    recoveryAttempted: false);
            }
            reqSize = alignedReqSize;
        }

        if (forceDedicated)
        {
            return AllocateDedicated(reqSize, memoryTypeIndex, shouldMap, dedicatedBuffer, dedicatedImage);
        }

        var poolKey = new MemoryPoolKey(memoryTypeIndex, isOptimalImage, shouldMap);
        ulong maxPoolSlab;
        ulong oversizedThreshold;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var pool = GetOrCreatePoolLocked(poolKey);
            maxPoolSlab = pool.MaxSlabSize;
            oversizedThreshold = pool.OversizedThreshold;
        }

        if (reqSize > oversizedThreshold || reqAlign > maxPoolSlab)
        {
            return AllocateDedicated(reqSize, memoryTypeIndex, shouldMap, dedicatedBuffer, dedicatedImage);
        }

        bool recoveryAttempted = false;
        while (true)
        {
            ulong candidateSlabSize;
            ulong minSlabSize;
            bool needAllocationSlotRecovery = false;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var pool = GetOrCreatePoolLocked(poolKey);
                if (TryAllocateBestFit(pool.Slabs, reqSize, reqAlign, out var reused))
                {
                    return reused;
                }

                if (_liveVkAllocationCount >= _maxMemoryAllocationCount)
                {
                    needAllocationSlotRecovery = true;
                    candidateSlabSize = 0UL;
                    minSlabSize = 0UL;
                }
                else
                {
                    ulong minNeeded = AlignUp(reqSize, reqAlign);
                    ulong roundedNeeded = RoundUpPowerOfTwo(minNeeded);
                    candidateSlabSize = Math.Max(pool.NextSlabSize, roundedNeeded);
                    if (candidateSlabSize > pool.MaxSlabSize && minNeeded <= pool.MaxSlabSize)
                    {
                        candidateSlabSize = pool.MaxSlabSize;
                    }
                    minSlabSize = Math.Max(4096UL, minNeeded);
                }
            }

            if (needAllocationSlotRecovery)
            {
                if (!recoveryAttempted && TryBeginRecovery())
                {
                    recoveryAttempted = true;
                    RunRecovery(reqSize);
                    continue;
                }

                throw CreateAllocationException(
                    $"Vulkan maxMemoryAllocationCount ({_maxMemoryAllocationCount}) reached while allocating {reqSize} bytes.",
                    VK_ERROR_OUT_OF_DEVICE_MEMORY,
                    reqSize,
                    recoveryAttempted);
            }

            int lastNativeError = VK_SUCCESS;
            bool shouldRunRecovery = false;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var pool = GetOrCreatePoolLocked(poolKey);
                if (TryAllocateBestFit(pool.Slabs, reqSize, reqAlign, out var racedReuse))
                {
                    return racedReuse;
                }

                ulong attemptSize = candidateSlabSize;
                while (attemptSize >= minSlabSize)
                {
                    int allocRes = TryCreateSlabLocked(pool, poolKey, attemptSize, out var createdSlab);
                    if (allocRes == VK_SUCCESS && createdSlab != null)
                    {
                        if (!TryAllocateFromSlabBestFit(createdSlab, reqSize, reqAlign, out var freshAlloc))
                        {
                            pool.Slabs.Remove(createdSlab);
                            DestroySlab(createdSlab);
                            throw new InvalidOperationException("Failed to suballocate from newly created Vulkan memory slab.");
                        }

                        if (attemptSize < candidateSlabSize)
                        {
                            pool.NextSlabSize = Math.Min(pool.NextSlabSize, createdSlab.Size);
                        }
                        else
                        {
                            ulong grown = createdSlab.Size <= ulong.MaxValue / 2UL ? createdSlab.Size * 2UL : pool.MaxSlabSize;
                            pool.NextSlabSize = Math.Min(pool.MaxSlabSize, Math.Max(pool.NextSlabSize, grown));
                        }
                        return freshAlloc;
                    }

                    lastNativeError = allocRes;
                    if (!IsRecoverableMemoryError(allocRes))
                    {
                        break;
                    }

                    if (!recoveryAttempted)
                    {
                        if (!_inRecovery)
                        {
                            _inRecovery = true;
                            shouldRunRecovery = true;
                            break;
                        }
                        recoveryAttempted = true;
                    }

                    if (attemptSize == minSlabSize)
                    {
                        break;
                    }
                    ulong halved = attemptSize / 2UL;
                    attemptSize = halved < minSlabSize ? minSlabSize : halved;
                }
            }

            if (shouldRunRecovery)
            {
                recoveryAttempted = true;
                RunRecovery(reqSize);
                continue;
            }

            if (IsRecoverableMemoryError(lastNativeError))
            {
                if (TryAllocateDedicatedRaw(reqSize, memoryTypeIndex, shouldMap, dedicatedBuffer, dedicatedImage, out var fallbackAlloc, out int dedicatedRes))
                {
                    return fallbackAlloc;
                }
                lastNativeError = dedicatedRes;
            }

            throw CreateAllocationException(
                $"Vulkan slab allocation of {reqSize} bytes (slab candidate {candidateSlabSize} bytes, memoryType={memoryTypeIndex}) failed with {FormatResult(lastNativeError)} ({lastNativeError}).",
                lastNativeError,
                reqSize,
                recoveryAttempted);
        }
    }

    internal VulkanMemoryAllocation AllocateDedicated(
        ulong size,
        uint memoryTypeIndex,
        bool mapMemory,
        ulong dedicatedBuffer = 0UL,
        ulong dedicatedImage = 0UL)
    {
        ulong reqSize = Math.Max(1UL, size);
        uint typeFlags = GetMemoryTypeFlags(memoryTypeIndex);
        bool isHostVisibleType = _hasMemoryProperties
            ? (typeFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0
            : mapMemory;
        bool shouldMap = mapMemory && isHostVisibleType;

        bool recoveryAttempted = false;
        while (true)
        {
            bool atMaxCount;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                atMaxCount = _liveVkAllocationCount >= _maxMemoryAllocationCount;
            }

            if (atMaxCount)
            {
                if (!recoveryAttempted && TryBeginRecovery())
                {
                    recoveryAttempted = true;
                    RunRecovery(reqSize);
                    continue;
                }

                throw CreateAllocationException(
                    $"Vulkan maxMemoryAllocationCount ({_maxMemoryAllocationCount}) reached while allocating dedicated {reqSize} bytes.",
                    VK_ERROR_OUT_OF_DEVICE_MEMORY,
                    reqSize,
                    recoveryAttempted);
            }

            if (TryAllocateDedicatedRaw(reqSize, memoryTypeIndex, shouldMap, dedicatedBuffer, dedicatedImage, out var alloc, out int res))
            {
                return alloc;
            }

            if (!recoveryAttempted && IsRecoverableMemoryError(res) && TryBeginRecovery())
            {
                recoveryAttempted = true;
                RunRecovery(reqSize);
                continue;
            }

            throw CreateAllocationException(
                $"Vulkan dedicated allocation of {reqSize} bytes (memoryType={memoryTypeIndex}) failed with {FormatResult(res)} ({res}).",
                res,
                reqSize,
                recoveryAttempted);
        }
    }

    internal int AllocateRawMemoryWithRecovery(VkMemoryAllocateInfo* allocInfo, ulong requestedBytes, out ulong memory)
    {
        memory = 0;
        bool recoveryAttempted = false;
        while (true)
        {
            bool atMaxCount;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                atMaxCount = _liveVkAllocationCount >= _maxMemoryAllocationCount;
            }

            if (atMaxCount)
            {
                if (!recoveryAttempted && TryBeginRecovery())
                {
                    recoveryAttempted = true;
                    RunRecovery(requestedBytes);
                    continue;
                }

                throw CreateAllocationException(
                    $"Vulkan maxMemoryAllocationCount ({_maxMemoryAllocationCount}) reached while allocating {requestedBytes} bytes.",
                    VK_ERROR_OUT_OF_DEVICE_MEMORY,
                    requestedBytes,
                    recoveryAttempted);
            }

            ulong mem = 0;
            int res = _dev.AllocateMemory(_device, allocInfo, null, &mem);
            if (res == VK_SUCCESS && mem != 0)
            {
                memory = mem;
                return VK_SUCCESS;
            }

            if (!recoveryAttempted && IsRecoverableMemoryError(res) && TryBeginRecovery())
            {
                recoveryAttempted = true;
                RunRecovery(requestedBytes);
                continue;
            }

            throw CreateAllocationException(
                $"Vulkan memory allocation of {requestedBytes} bytes failed with {FormatResult(res)} ({res}).",
                res,
                requestedBytes,
                recoveryAttempted);
        }
    }

    internal void RegisterExternalAllocation(ulong memory, ulong size, uint memoryTypeIndex)
    {
        if (memory == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            if (_externalAllocations.TryAdd(memory, (size, memoryTypeIndex)))
            {
                _totalAllocatedBytes = SaturatingAdd(_totalAllocatedBytes, size);
                _liveVkAllocationCount++;
            }
        }
    }

    internal void UnregisterExternalAllocation(ulong memory)
    {
        if (memory == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_externalAllocations.Remove(memory, out var entry))
            {
                _totalAllocatedBytes = _totalAllocatedBytes > entry.Size ? _totalAllocatedBytes - entry.Size : 0UL;
                if (_liveVkAllocationCount > 0)
                {
                    _liveVkAllocationCount--;
                }
            }
        }
    }

    private bool TryBeginRecovery()
    {
        lock (_lock)
        {
            if (_inRecovery)
            {
                return false;
            }
            _inRecovery = true;
            return true;
        }
    }

    private void RunRecovery(ulong requestedBytes)
    {
        Action? pollAndDrain;
        Func<GpuMemoryTrimLevel, GpuMemoryTrimResult>? trimCaches;
        Func<long, long>? evictionCallback;
        lock (_lock)
        {
            pollAndDrain = _pollAndDrain;
            trimCaches = _trimCaches;
            evictionCallback = _oomEvictionCallback;
        }

        try
        {
            pollAndDrain?.Invoke();
            TrimEmptySlabs(includeLastSlab: true);
            trimCaches?.Invoke(GpuMemoryTrimLevel.EmergencyOom);
            if (evictionCallback != null)
            {
                long reqInt64 = (long)Math.Min(requestedBytes, (ulong)long.MaxValue);
                _ = evictionCallback(reqInt64);
            }
            pollAndDrain?.Invoke();
            TrimEmptySlabs(includeLastSlab: true);
        }
        finally
        {
            lock (_lock)
            {
                _inRecovery = false;
            }
        }
    }

    private bool TryAllocateDedicatedRaw(
        ulong size,
        uint memoryTypeIndex,
        bool mapMemory,
        ulong dedicatedBuffer,
        ulong dedicatedImage,
        out VulkanMemoryAllocation allocation,
        out int result)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_liveVkAllocationCount >= _maxMemoryAllocationCount)
            {
                allocation = default;
                result = VK_ERROR_OUT_OF_DEVICE_MEMORY;
                return false;
            }
            var dedicatedInfo = new VkMemoryDedicatedAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                Buffer = dedicatedBuffer,
                Image = dedicatedImage
            };
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                PNext = dedicatedBuffer != 0 || dedicatedImage != 0 ? &dedicatedInfo : null,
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
                    result = mapRes == VK_SUCCESS ? VK_ERROR_MEMORY_MAP_FAILED : mapRes;
                    allocation = default;
                    return false;
                }
            }

            _dedicatedAllocations.Add(mem, (mapped != null, size, memoryTypeIndex));
            _totalAllocatedBytes = SaturatingAdd(_totalAllocatedBytes, size);
            _liveVkAllocationCount++;
            allocation = new VulkanMemoryAllocation(mem, 0UL, size, memoryTypeIndex, mapped, null, isDedicated: true);
            result = VK_SUCCESS;
            return true;
        }
    }

    private int TryCreateSlabLocked(MemoryPoolState pool, MemoryPoolKey poolKey, ulong slabSize, out MemorySlab? slab)
    {
        var allocInfo = new VkMemoryAllocateInfo
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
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
                slab = null;
                return mapRes == VK_SUCCESS ? VK_ERROR_MEMORY_MAP_FAILED : mapRes;
            }
        }

        slab = new MemorySlab(poolKey, mem, slabSize, mapped);
        pool.Slabs.Add(slab);
        _totalAllocatedBytes = SaturatingAdd(_totalAllocatedBytes, slabSize);
        _liveVkAllocationCount++;
        return VK_SUCCESS;
    }

    private MemoryPoolState GetOrCreatePoolLocked(MemoryPoolKey poolKey)
    {
        if (_pools.TryGetValue(poolKey, out var existing))
        {
            return existing;
        }

        ulong maxPoolSlab = _fallbackSlabSize;
        if (_hasMemoryProperties && poolKey.MemoryTypeIndex < Math.Min(_memoryProperties.MemoryTypeCount, 32u))
        {
            uint heapIndex = _memoryProperties.MemoryTypes[(int)poolKey.MemoryTypeIndex].HeapIndex;
            if (heapIndex < Math.Min(_memoryProperties.MemoryHeapCount, 16u))
            {
                ulong heapSize = _memoryProperties.MemoryHeaps[(int)heapIndex].Size;
                if (heapSize > 0)
                {
                    maxPoolSlab = RoundDownPowerOfTwo(Math.Max(MinHeapClampedSlabSize, heapSize / 8UL));
                }
            }
        }

        ulong initialSlab = Math.Min(InitialSlabSize, maxPoolSlab);
        ulong oversizedThreshold = Math.Max(4096UL, maxPoolSlab / 2UL);
        var state = new MemoryPoolState(initialSlab, maxPoolSlab, oversizedThreshold);
        _pools[poolKey] = state;
        return state;
    }

    private uint GetMemoryTypeFlags(uint memoryTypeIndex)
    {
        if (!_hasMemoryProperties || memoryTypeIndex >= Math.Min(_memoryProperties.MemoryTypeCount, 32u))
        {
            return 0u;
        }
        return _memoryProperties.MemoryTypes[(int)memoryTypeIndex].PropertyFlags;
    }

    private static bool TryAllocateBestFit(List<MemorySlab> slabs, ulong size, ulong alignment, out VulkanMemoryAllocation allocation)
    {
        MemorySlab? bestSlab = null;
        int bestSpanIdx = -1;
        ulong bestAlignedStart = 0;
        ulong bestPadding = 0;
        ulong bestLeftover = ulong.MaxValue;

        for (int s = 0; s < slabs.Count; s++)
        {
            var slab = slabs[s];
            var spans = slab.FreeSpans;
            for (int i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                if (!TryAlignUp(span.Offset, alignment, out ulong alignedStart))
                {
                    continue;
                }
                ulong padding = alignedStart - span.Offset;
                if (span.Size < padding || span.Size - padding < size)
                {
                    continue;
                }

                ulong leftover = span.Size - padding - size;
                if (leftover < bestLeftover || (leftover == bestLeftover && bestSlab != null && alignedStart < bestAlignedStart))
                {
                    bestSlab = slab;
                    bestSpanIdx = i;
                    bestAlignedStart = alignedStart;
                    bestPadding = padding;
                    bestLeftover = leftover;
                    if (leftover == 0 && padding == 0)
                    {
                        break;
                    }
                }
            }
        }

        if (bestSlab == null || bestSpanIdx < 0)
        {
            allocation = default;
            return false;
        }

        CommitSlabSpan(bestSlab, bestSpanIdx, bestAlignedStart, bestPadding, size, out allocation);
        return true;
    }

    private static bool TryAllocateFromSlabBestFit(MemorySlab slab, ulong size, ulong alignment, out VulkanMemoryAllocation allocation)
    {
        var spans = slab.FreeSpans;
        int bestSpanIdx = -1;
        ulong bestAlignedStart = 0;
        ulong bestPadding = 0;
        ulong bestLeftover = ulong.MaxValue;

        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (!TryAlignUp(span.Offset, alignment, out ulong alignedStart))
            {
                continue;
            }
            ulong padding = alignedStart - span.Offset;
            if (span.Size < padding || span.Size - padding < size)
            {
                continue;
            }

            ulong leftover = span.Size - padding - size;
            if (leftover < bestLeftover)
            {
                bestSpanIdx = i;
                bestAlignedStart = alignedStart;
                bestPadding = padding;
                bestLeftover = leftover;
            }
        }

        if (bestSpanIdx < 0)
        {
            allocation = default;
            return false;
        }

        CommitSlabSpan(slab, bestSpanIdx, bestAlignedStart, bestPadding, size, out allocation);
        return true;
    }

    private static void CommitSlabSpan(MemorySlab slab, int spanIdx, ulong alignedStart, ulong padding, ulong size, out VulkanMemoryAllocation allocation)
    {
        var spans = slab.FreeSpans;
        var span = spans[spanIdx];
        ulong end = alignedStart + size;
        ulong spanEnd = span.Offset + span.Size;
        spans.RemoveAt(spanIdx);
        if (padding > 0)
        {
            spans.Insert(spanIdx, new FreeSpan(span.Offset, padding));
            spanIdx++;
        }
        if (spanEnd > end)
        {
            spans.Insert(spanIdx, new FreeSpan(end, spanEnd - end));
        }

        slab.ActiveAllocations++;
        void* ptr = slab.MappedPtr != null ? (byte*)slab.MappedPtr + alignedStart : null;
        allocation = new VulkanMemoryAllocation(slab.Memory, alignedStart, size, slab.MemoryTypeIndex, ptr, slab, isDedicated: false);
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
                if (_liveVkAllocationCount > 0)
                {
                    _liveVkAllocationCount--;
                }
            }
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            InsertAndCoalesce(slab, new FreeSpan(allocation.Offset, allocation.Size));
            if (slab.ActiveAllocations > 0)
            {
                slab.ActiveAllocations--;
            }

            if (slab.ActiveAllocations == 0 &&
                _pools.TryGetValue(slab.PoolKey, out var pool) &&
                pool.Slabs.Count > 1)
            {
                pool.Slabs.Remove(slab);
                DestroySlab(slab);
            }
        }
    }

    private static void InsertAndCoalesce(MemorySlab slab, FreeSpan freed)
    {
        if (freed.Size == 0)
        {
            return;
        }
        if (freed.Offset > slab.Size || freed.Size > slab.Size - freed.Offset)
        {
            throw new InvalidOperationException(
                $"Attempted to free Vulkan slab range [{freed.Offset}, +{freed.Size}) outside slab size {slab.Size}.");
        }

        var spans = slab.FreeSpans;
        int insertIdx = 0;
        while (insertIdx < spans.Count && spans[insertIdx].Offset < freed.Offset)
        {
            insertIdx++;
        }

        if (insertIdx > 0)
        {
            var prev = spans[insertIdx - 1];
            if (prev.Size > freed.Offset - prev.Offset)
            {
                throw new InvalidOperationException(
                    $"Detected overlapping or duplicate Vulkan slab free at offset {freed.Offset} (size {freed.Size}).");
            }
        }
        if (insertIdx < spans.Count)
        {
            var next = spans[insertIdx];
            if (freed.Size > next.Offset - freed.Offset)
            {
                throw new InvalidOperationException(
                    $"Detected overlapping or duplicate Vulkan slab free at offset {freed.Offset} (size {freed.Size}).");
            }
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
            if (_liveVkAllocationCount > 0)
            {
                _liveVkAllocationCount--;
            }
        }

        _totalAllocatedBytes = _totalAllocatedBytes > slab.Size ? _totalAllocatedBytes - slab.Size : 0UL;
    }

    internal int TrimEmptySlabs(bool includeLastSlab = true) => TrimEmptySlabsWithBytes(includeLastSlab).FreedCount;

    internal (int FreedCount, long ReclaimedBytes) TrimEmptySlabsWithBytes(bool includeLastSlab = true)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return (0, 0L);
            }

            int freedCount = 0;
            ulong reclaimedBytes = 0UL;
            foreach (var pool in _pools.Values)
            {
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
                        DestroySlab(slab);
                        freedCount++;
                    }
                }
                if (list.Count == 0)
                {
                    pool.NextSlabSize = pool.InitialSlabSize;
                }
            }
            return (freedCount, (long)Math.Min(reclaimedBytes, (ulong)long.MaxValue));
        }
    }

    internal GpuFragmentationMetrics QueryFragmentationMetrics()
    {
        lock (_lock)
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
                var list = pool.Slabs;
                for (int s = 0; s < list.Count; s++)
                {
                    var slab = list[s];
                    slabCount++;
                    slabAllocated = SaturatingAdd(slabAllocated, slab.Size);
                    ulong slabFree = 0UL;
                    var spans = slab.FreeSpans;
                    for (int i = 0; i < spans.Count; i++)
                    {
                        ulong spanSize = spans[i].Size;
                        slabFree = SaturatingAdd(slabFree, spanSize);
                        if (spanSize > largestFreeSpan)
                        {
                            largestFreeSpan = spanSize;
                        }
                        freeSpanCount++;
                    }
                    freeBytes = SaturatingAdd(freeBytes, slabFree);
                    ulong used = slab.Size > slabFree ? slab.Size - slabFree : 0UL;
                    suballocUsed = SaturatingAdd(suballocUsed, used);
                }
            }

            ulong dedicatedBytes = 0UL;
            foreach (var entry in _dedicatedAllocations.Values)
            {
                dedicatedBytes = SaturatingAdd(dedicatedBytes, entry.Size);
            }
            foreach (var entry in _externalAllocations.Values)
            {
                dedicatedBytes = SaturatingAdd(dedicatedBytes, entry.Size);
            }

            ulong totalAllocated = SaturatingAdd(slabAllocated, dedicatedBytes);
            return new GpuFragmentationMetrics(
                AllocatedDeviceBytes: (long)Math.Min(totalAllocated, (ulong)long.MaxValue),
                SuballocatedUsedBytes: (long)Math.Min(suballocUsed, (ulong)long.MaxValue),
                FreeBytes: (long)Math.Min(freeBytes, (ulong)long.MaxValue),
                LargestFreeSpanBytes: (long)Math.Min(largestFreeSpan, (ulong)long.MaxValue),
                FreeSpanCount: freeSpanCount,
                SlabCount: slabCount,
                DedicatedAllocationCount: _dedicatedAllocations.Count + _externalAllocations.Count,
                DedicatedBytes: (long)Math.Min(dedicatedBytes, (ulong)long.MaxValue));
        }
    }

    internal static bool IsRecoverableMemoryError(int vkResult) =>
        vkResult is VK_ERROR_OUT_OF_DEVICE_MEMORY or VK_ERROR_OUT_OF_HOST_MEMORY or VK_ERROR_FRAGMENTED_POOL;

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
            _ => GpuAllocationFailureKind.OutOfDeviceMemory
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

    private static ulong RoundUpPowerOfTwo(ulong value)
    {
        if (value <= 1UL)
        {
            return Math.Max(1UL, value);
        }
        ulong v = value - 1UL;
        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        v |= v >> 32;
        return v == ulong.MaxValue ? ulong.MaxValue : v + 1UL;
    }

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

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _pollAndDrain = null;
            _trimCaches = null;
            _oomEvictionCallback = null;

            foreach (var pool in _pools.Values)
            {
                for (int i = 0; i < pool.Slabs.Count; i++)
                {
                    DestroySlab(pool.Slabs[i]);
                }
                pool.Slabs.Clear();
            }
            _pools.Clear();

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
            _liveVkAllocationCount = 0;
            _totalAllocatedBytes = 0UL;
        }
    }
}
