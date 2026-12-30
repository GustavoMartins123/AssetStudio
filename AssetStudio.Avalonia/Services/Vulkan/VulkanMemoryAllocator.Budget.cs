using System;
using System.Collections.Generic;
using System.Threading;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanMemoryEvent(
    long TickMilliseconds, string Operation, uint HeapIndex, uint MemoryType,
    ulong Bytes, int Result, ulong ReservedBytes, long NativeSlots);

internal readonly record struct VulkanPoolAllocationMetrics(
    uint MemoryType, uint Flags, bool OptimalImage, bool Mapped, bool DeviceAddress,
    int Slabs, int LiveAllocations, ulong ReservedBytes, ulong RequestedBytes,
    ulong UsedBytes, ulong FreeBytes, ulong LargestFreeRange, int FreeRanges);

internal readonly record struct VulkanHeapAllocationMetrics(
    VulkanHeapBudgetSnapshot Budget, ulong ReservedBytes, ulong PendingBytes,
    ulong ReleasedBytes, long Recoveries, long Rejections, long GlobalNativeSlots, uint MaxNativeSlots,
    ulong DedicatedBytes, ulong ExternalBytes, ulong MappedBytes, int DedicatedCount, int ExternalCount,
    IReadOnlyList<VulkanPoolAllocationMetrics> Pools);

internal sealed unsafe partial class VulkanMemoryAllocator
{
    private sealed class NativeHistory(int capacity)
    {
        private readonly VulkanMemoryEvent[] _events = new VulkanMemoryEvent[capacity];
        private int _next;
        private int _count;

        internal void Add(VulkanMemoryEvent entry)
        {
            lock (_events)
            {
                _events[_next] = entry;
                if (++_next == _events.Length) _next = 0;
                if (_count < _events.Length) _count++;
            }
        }

        internal VulkanMemoryEvent[] Snapshot()
        {
            lock (_events)
            {
                var result = new VulkanMemoryEvent[_count];
                int oldest = _count == _events.Length ? _next : 0;
                int first = Math.Min(_count, _events.Length - oldest);
                Array.Copy(_events, oldest, result, 0, first);
                Array.Copy(_events, 0, result, first, _count - first);
                return result;
            }
        }
    }

    private NativeHistory? _history;

    internal void ConfigureHistory(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        Volatile.Write(ref _history, capacity == 0 ? null : new NativeHistory(capacity));
    }

    internal VulkanMemoryEvent[] CaptureHistory() => Volatile.Read(ref _history)?.Snapshot() ?? [];

    private void Record(string operation, uint type, ulong bytes, int result)
    {
        var history = Volatile.Read(ref _history);
        if (history == null || !TryGetHeapIndex(type, out uint heap)) return;
        history.Add(new(Environment.TickCount64, operation, heap, type, bytes, result,
            GetTrackedHeapUsageBytes(heap), Interlocked.Read(ref _liveVkAllocationCount)));
    }

    private sealed class HeapState
    {
        internal ulong Pending;
        internal long Released;
        internal long Recoveries;
        internal long Rejections;
    }

    // VK_MAX_MEMORY_HEAPS. Admission is independent for each heap, even when distinct
    // image and buffer pools or different memory types refer to the same physical memory.
    private readonly HeapState[] _heaps = CreateHeapStates();

    private static HeapState[] CreateHeapStates()
    {
        var heaps = new HeapState[16];
        for (int i = 0; i < heaps.Length; i++)
            heaps[i] = new();
        return heaps;
    }

    private VulkanHeapBudgetSnapshot ReadBudget(uint index)
    {
        if (_heapBudgetProvider != null)
            return _heapBudgetProvider(index);

        var heap = _memoryProperties.MemoryHeaps[(int)index];
        return new VulkanHeapBudgetSnapshot(index, heap.Size, GetTrackedHeapUsageBytes(index), 0,
            (heap.Flags & VK_MEMORY_HEAP_DEVICE_LOCAL_BIT) != 0, false, false);
    }

    private readonly record struct Refusal(bool IsBudget, string Reason);

    private Refusal? Admit(uint type, ulong minimum, ulong desired, out ulong granted)
    {
        ObjectDisposedException.ThrowIf(!TryBeginNativeOperation(), this);
        granted = minimum;
        bool admitted = false;
        try
        {
            if (!TryReserveAllocationSlot())
                return new(false, $"maxMemoryAllocationCount ({_maxMemoryAllocationCount}) reached");

            try
            {
                if (TryGetHeapIndex(type, out uint index))
                {
                    var state = _heaps[index];
                    lock (state)
                    {
                        var budget = ReadBudget(index);
                        // Driver usage is sampled and may include this allocator already.
                        // Compare it with tracked usage, never sum the two totals.
                        ulong usage = Math.Max(budget.Usage, GetTrackedHeapUsageBytes(index));
                        ulong occupied = SaturatingAdd(usage, state.Pending);
                        ulong available = budget.EffectiveLimit > occupied ? budget.EffectiveLimit - occupied : 0;
                        if (minimum > available)
                        {
                            Interlocked.Increment(ref state.Rejections);
                            string source = budget.BudgetQuerySupported ? "driver budget" : "heap size";
                            return new(true, $"{source}={budget.EffectiveLimit}, usage={usage}, pending={state.Pending}, available={available}");
                        }

                        // Preserve room for other pools by dropping speculative growth if it does not fit.
                        granted = desired <= available ? desired : minimum;
                        state.Pending += granted;
                    }
                }
                else granted = desired;

                admitted = true;
                return null;
            }
            finally
            {
                if (!admitted) DecrementLiveAllocationCount();
            }
        }
        finally
        {
            if (!admitted) EndNativeOperation();
        }
    }

    private void CompleteAdmission(uint type, ulong granted, bool committed)
    {
        if (TryGetHeapIndex(type, out uint index))
        {
            var state = _heaps[index];
            lock (state)
            {
                state.Pending -= granted;
                if (committed) AddTrackedBytes(granted, type);
            }
        }
        else if (committed) AddTrackedBytes(granted, type);
        if (!committed) DecrementLiveAllocationCount();
        EndNativeOperation();
    }

    private GpuMemoryAllocationException NativeFailure(string operation, uint type, ulong request, ulong granted,
        int result, Refusal? denied, bool attempted, bool speculative = false)
    {
        string reason = denied?.Reason ?? (result == VK_SUCCESS ? "driver returned a null memory handle" : $"{FormatResult(result)} ({result})");
        string heap = TryGetHeapIndex(type, out uint index)
            ? $"heap={index}, tracked={GetTrackedHeapUsageBytes(index)}, returned={Interlocked.Read(ref _heaps[index].Released)}"
            : "unknown heap";
        var failure = CreateAllocationException(
            $"Vulkan {operation} allocation failed (request={request}, reservation={granted}, memoryType={type}, " +
            $"flags=0x{GetMemoryTypeFlags(type):X}, {heap}, slots={Interlocked.Read(ref _liveVkAllocationCount)}/{_maxMemoryAllocationCount}). {reason}.",
            result, request, attempted);
        Record("failure", type, granted, result);
        if (Volatile.Read(ref _history) != null)
            failure.Data["Vulkan.MemoryHistory"] = CaptureHistory();
        if (denied is { IsBudget: true }) failure.Data["Vulkan.HeapPressure"] = true;
        if (speculative && IsHeapPressure(failure)) failure.Data["Vulkan.Reducible"] = true;
        return failure;
    }

    internal static bool IsHeapPressure(GpuMemoryAllocationException failure) =>
        failure.NativeErrorCode == VK_ERROR_OUT_OF_DEVICE_MEMORY || failure.Data["Vulkan.HeapPressure"] is true;

    internal static void CheckMemoryResult(int result, string operation, ulong bytes = 0)
    {
        if (result != VK_SUCCESS)
            throw CreateAllocationException($"Vulkan {operation} failed with {FormatResult(result)} ({result}).", result, bytes, false);
    }

    // Diagnostics are sampled on demand. Each pool snapshot is internally consistent without
    // locking other pools or stopping independent allocations during a driver budget query.
    internal VulkanHeapAllocationMetrics QueryHeapMetrics(uint heapIndex)
    {
        if (heapIndex >= Math.Min(_memoryProperties.MemoryHeapCount, (uint)_heaps.Length))
            throw new ArgumentOutOfRangeException(nameof(heapIndex));

        bool OnHeap(uint type) => TryGetHeapIndex(type, out uint index) && heapIndex == index;
        var pools = new List<VulkanPoolAllocationMetrics>();
        ulong mapped = 0;
        foreach (var (key, pool) in _pools)
        {
            if (!OnHeap(key.MemoryTypeIndex)) continue;
            lock (pool.Sync)
            {
                int ranges = 0, live = 0;
                ulong reserved = 0, free = 0, largest = 0, requested = 0;
                foreach (var slab in pool.Slabs)
                {
                    reserved += slab.Size;
                    requested += slab.RequestedBytes;
                    live += slab.ActiveAllocations;
                    slab.AccumulateFreeStats(ref free, ref largest, ref ranges);
                }
                if (key.IsMapped) mapped += reserved;
                pools.Add(new(key.MemoryTypeIndex, GetMemoryTypeFlags(key.MemoryTypeIndex), key.IsOptimalImage,
                    key.IsMapped, key.DeviceAddress, pool.Slabs.Count, live, reserved, requested,
                    reserved - free, free, largest, ranges));
            }
        }

        ulong dedicated = 0, external = 0;
        int dedicatedCount = 0, externalCount = 0;
        lock (_dedicatedLock)
        {
            foreach (var entry in _dedicatedAllocations.Values)
            {
                if (!OnHeap(entry.MemoryTypeIndex)) continue;
                dedicated += entry.Size;
                if (entry.IsMapped) mapped += entry.Size;
                dedicatedCount++;
            }
            foreach (var entry in _externalAllocations.Values)
            {
                if (!OnHeap(entry.MemoryTypeIndex)) continue;
                external += entry.Size;
                externalCount++;
            }
        }

        var state = _heaps[heapIndex];
        lock (state)
        {
            return new(ReadBudget(heapIndex), GetTrackedHeapUsageBytes(heapIndex), state.Pending,
                (ulong)Interlocked.Read(ref state.Released), Interlocked.Read(ref state.Recoveries),
                Interlocked.Read(ref state.Rejections), Interlocked.Read(ref _liveVkAllocationCount), _maxMemoryAllocationCount,
                dedicated, external, mapped, dedicatedCount, externalCount, pools);
        }
    }
}
