#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio
{
    public sealed class ResourcePinLease : IDisposable
    {
        private ConsolidatedMemoryLedger? _ledger;
        private ConsolidatedMemoryLedger.LedgerEntry? _entry;
        private readonly ResourceAccountingKey _key;
        private int _disposed;

        internal ResourcePinLease(
            ConsolidatedMemoryLedger ledger,
            ConsolidatedMemoryLedger.LedgerEntry entry)
        {
            _ledger = ledger;
            _entry = entry;
            _key = entry.Key;
        }

        public ResourceAccountingKey Key => _key;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var ledger = Interlocked.Exchange(ref _ledger, null);
            var entry = Interlocked.Exchange(ref _entry, null);
            if (ledger != null && entry != null)
            {
                ledger.DecrementPin(entry);
            }
        }
    }

    public sealed class TrackedResourceHandle : IDisposable
    {
        private ConsolidatedMemoryLedger? _ledger;
        private ConsolidatedMemoryLedger.LedgerEntry? _entry;
        private readonly long _holderId;
        private readonly bool _ownsInitialPin;
        private int _disposed;

        internal TrackedResourceHandle(
            ConsolidatedMemoryLedger ledger,
            ConsolidatedMemoryLedger.LedgerEntry entry,
            long holderId,
            ResourceAccountingKey key,
            MemoryBudgetCategory category,
            ResourcePriority priority,
            bool ownsInitialPin)
        {
            _ledger = ledger;
            _entry = entry;
            _holderId = holderId;
            _ownsInitialPin = ownsInitialPin;
            Key = key;
            Category = category;
            Priority = priority;
        }

        public ResourceAccountingKey Key { get; }
        public MemoryBudgetCategory Category { get; }
        public ResourcePriority Priority { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public bool IsPinned
        {
            get
            {
                var ledger = Volatile.Read(ref _ledger);
                var entry = Volatile.Read(ref _entry);
                return ledger != null && entry != null && !IsDisposed && ledger.IsEntryPinned(entry);
            }
        }

        public ResourcePinLease Pin()
        {
            var ledger = Volatile.Read(ref _ledger);
            var entry = Volatile.Read(ref _entry);
            if (ledger == null || entry == null || IsDisposed)
            {
                throw new ObjectDisposedException(nameof(TrackedResourceHandle));
            }

            return ledger.IncrementPin(entry, _holderId);
        }

        public void UpdateBytes(long newBytes)
        {
            if (newBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(newBytes), newBytes, "Byte size cannot be negative.");
            }

            var ledger = Volatile.Read(ref _ledger);
            var entry = Volatile.Read(ref _entry);
            if (ledger == null || entry == null || IsDisposed)
            {
                return;
            }

            ledger.UpdateEntryBytes(entry, _holderId, newBytes);
        }

        public void Touch()
        {
            var ledger = Volatile.Read(ref _ledger);
            var entry = Volatile.Read(ref _entry);
            if (ledger == null || entry == null || IsDisposed)
            {
                return;
            }

            ledger.TouchEntry(entry, _holderId);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var ledger = Interlocked.Exchange(ref _ledger, null);
            var entry = Interlocked.Exchange(ref _entry, null);
            if (ledger != null && entry != null)
            {
                ledger.ReleaseHolder(entry, _holderId, _ownsInitialPin);
            }
        }
    }

    public sealed class ConsolidatedMemoryLedger
    {
        internal sealed class LedgerEntry
        {
            public readonly ResourceAccountingKey Key;
            public readonly long Generation;
            public MemoryBudgetCategory Category;
            public long ByteSize;
            public int RefCount;
            public int PinCount;
            public long LastAccessTicks;
            public readonly Dictionary<long, ResourcePriority> HolderPriorities = new();
            public readonly Dictionary<long, long> HolderByteClaims = new();

            public LedgerEntry(
                ResourceAccountingKey key,
                long generation,
                MemoryBudgetCategory category,
                long byteSize,
                long ticks)
            {
                Key = key;
                Generation = generation;
                Category = category;
                ByteSize = byteSize;
                LastAccessTicks = ticks;
            }

            public long ComputeMaxHolderBytes()
            {
                long maxBytes = 0L;
                foreach (var value in HolderByteClaims.Values)
                {
                    if (value > maxBytes)
                    {
                        maxBytes = value;
                    }
                }

                return maxBytes;
            }

            public ResourcePriority ComputeEffectivePriority()
            {
                var maxPriority = ResourcePriority.Speculative;
                bool hasAny = false;
                foreach (var value in HolderPriorities.Values)
                {
                    if (!hasAny || value > maxPriority)
                    {
                        maxPriority = value;
                        hasAny = true;
                    }
                }

                return hasAny ? maxPriority : ResourcePriority.Speculative;
            }
        }

        private readonly object _gate = new();
        private readonly Dictionary<ResourceAccountingKey, LedgerEntry> _entries = new();
        private long _nextHolderId;
        private long _nextEntryGeneration;
        private long _accessSequence;

        public long CurrentTrackedBytes
        {
            get
            {
                lock (_gate)
                {
                    long total = 0;
                    foreach (var entry in _entries.Values)
                    {
                        if (entry.RefCount > 0)
                        {
                            total = SaturatingAdd(total, entry.ByteSize);
                        }
                    }

                    return total;
                }
            }
        }

        public long AvoidedDoubleCountBytes
        {
            get
            {
                lock (_gate)
                {
                    long avoided = 0;
                    foreach (var entry in _entries.Values)
                    {
                        if (entry.RefCount > 1 && entry.ByteSize > 0)
                        {
                            long extraHolders = entry.RefCount - 1L;
                            long contribution = entry.ByteSize > long.MaxValue / extraHolders
                                ? long.MaxValue
                                : entry.ByteSize * extraHolders;
                            avoided = SaturatingAdd(avoided, contribution);
                        }
                    }

                    return avoided;
                }
            }
        }

        public int TrackedResourceCount
        {
            get
            {
                lock (_gate)
                {
                    int count = 0;
                    foreach (var entry in _entries.Values)
                    {
                        if (entry.RefCount > 0)
                        {
                            count++;
                        }
                    }

                    return count;
                }
            }
        }

        public TrackedResourceHandle Track(
            ResourceAccountingKey key,
            MemoryBudgetCategory category,
            ResourcePriority priority,
            long byteSize,
            bool startPinned = false)
        {
            if (byteSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(byteSize), byteSize, "Byte size cannot be negative.");
            }

            if ((int)category < 0 || (int)category >= MemoryBudgetCategories.DistinctCount)
            {
                throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown memory budget category.");
            }

            long holderId;
            MemoryBudgetCategory authoritativeCategory;
            LedgerEntry entry;
            lock (_gate)
            {
                holderId = ++_nextHolderId;
                long tick = ++_accessSequence;

                if (!_entries.TryGetValue(key, out var existing) || existing.RefCount == 0)
                {
                    authoritativeCategory = category;
                    entry = new LedgerEntry(key, ++_nextEntryGeneration, category, byteSize, tick);
                    _entries[key] = entry;
                }
                else
                {
                    entry = existing;
                    authoritativeCategory = existing.Category;
                    entry.LastAccessTicks = tick;
                }

                entry.RefCount++;
                entry.HolderPriorities[holderId] = priority;
                entry.HolderByteClaims[holderId] = byteSize;
                entry.ByteSize = Math.Max(entry.ByteSize, entry.ComputeMaxHolderBytes());
                if (startPinned)
                {
                    entry.PinCount++;
                }
            }

            return new TrackedResourceHandle(this, entry, holderId, key, authoritativeCategory, priority, startPinned);
        }

        public bool IsPinned(ResourceAccountingKey key)
        {
            lock (_gate)
            {
                return _entries.TryGetValue(key, out var entry) && entry.PinCount > 0;
            }
        }

        public int GetPinCount(ResourceAccountingKey key)
        {
            lock (_gate)
            {
                return _entries.TryGetValue(key, out var entry) ? entry.PinCount : 0;
            }
        }

        public ResourcePriority GetEffectivePriority(ResourceAccountingKey key)
        {
            lock (_gate)
            {
                return _entries.TryGetValue(key, out var entry)
                    ? entry.ComputeEffectivePriority()
                    : ResourcePriority.Speculative;
            }
        }

        public IReadOnlyList<TrackedResourceSnapshot> GetEvictableCandidates(MemoryBudgetCategory? category = null)
        {
            var result = new List<TrackedResourceSnapshot>();
            FillEvictableCandidates(result, category);
            return result;
        }

        public void FillEvictableCandidates(List<TrackedResourceSnapshot> destination, MemoryBudgetCategory? category = null)
        {
            ArgumentNullException.ThrowIfNull(destination);
            destination.Clear();

            lock (_gate)
            {
                foreach (var entry in _entries.Values)
                {
                    if (entry.RefCount <= 0 || entry.PinCount > 0)
                    {
                        continue;
                    }

                    if (category.HasValue && entry.Category != category.Value)
                    {
                        continue;
                    }

                    destination.Add(new TrackedResourceSnapshot(
                        entry.Key,
                        entry.Category,
                        entry.ComputeEffectivePriority(),
                        entry.ByteSize,
                        entry.RefCount,
                        entry.PinCount,
                        entry.LastAccessTicks));
                }
            }

            destination.Sort(static (a, b) =>
            {
                int priorityCmp = a.EffectivePriority.CompareTo(b.EffectivePriority);
                return priorityCmp != 0 ? priorityCmp : a.LastAccessTicks.CompareTo(b.LastAccessTicks);
            });
        }

        public ConsolidatedMemorySnapshot BuildSnapshot(
            MemoryBudgetSnapshot budgetSnapshot,
            SystemMemoryTelemetry systemTelemetry,
            MemoryAdaptiveDirectives directives)
        {
            ArgumentNullException.ThrowIfNull(budgetSnapshot);
            ArgumentNullException.ThrowIfNull(systemTelemetry);
            ArgumentNullException.ThrowIfNull(directives);

            var ledgerBytesByCategory = new long[MemoryBudgetCategories.DistinctCount];
            var trackedCountByCategory = new int[MemoryBudgetCategories.DistinctCount];
            var pinnedCountByCategory = new int[MemoryBudgetCategories.DistinctCount];
            long totalLedgerBytes = 0;
            long avoidedDoubleCountBytes = 0;
            int totalTrackedCount = 0;
            int totalPinnedCount = 0;

            lock (_gate)
            {
                foreach (var entry in _entries.Values)
                {
                    if (entry.RefCount <= 0)
                    {
                        continue;
                    }

                    int idx = (int)entry.Category;
                    ledgerBytesByCategory[idx] = SaturatingAdd(ledgerBytesByCategory[idx], entry.ByteSize);
                    trackedCountByCategory[idx]++;
                    totalLedgerBytes = SaturatingAdd(totalLedgerBytes, entry.ByteSize);
                    totalTrackedCount++;

                    if (entry.PinCount > 0)
                    {
                        pinnedCountByCategory[idx]++;
                        totalPinnedCount++;
                    }

                    if (entry.RefCount > 1 && entry.ByteSize > 0)
                    {
                        long extraHolders = entry.RefCount - 1L;
                        long contribution = entry.ByteSize > long.MaxValue / extraHolders
                            ? long.MaxValue
                            : entry.ByteSize * extraHolders;
                        avoidedDoubleCountBytes = SaturatingAdd(avoidedDoubleCountBytes, contribution);
                    }
                }
            }

            var breakdowns = new Dictionary<MemoryBudgetCategory, ConsolidatedCategoryBreakdown>(MemoryBudgetCategories.DistinctCount);
            foreach (var category in MemoryBudgetCategories.AllDistinct)
            {
                int idx = (int)category;
                budgetSnapshot.CategoryUsage.TryGetValue(category, out var usage);
                long reserved = usage?.CurrentReservedBytes ?? 0L;
                long budget = usage?.BudgetBytes ?? budgetSnapshot.EffectiveMaxTotalMemoryBytes;
                int activeLeases = usage?.ActiveLeases ?? 0;
                long poolRetained = category == MemoryBudgetCategory.ReadBufferPool
                    ? Math.Max(0L, budgetSnapshot.PooledBufferRetainedBytes)
                    : 0L;
                long ledgerBytes = ledgerBytesByCategory[idx];
                long categoryTotal = SaturatingAdd(SaturatingAdd(reserved, ledgerBytes), poolRetained);

                breakdowns[category] = new ConsolidatedCategoryBreakdown(
                    category,
                    budget,
                    reserved,
                    ledgerBytes,
                    poolRetained,
                    categoryTotal,
                    activeLeases,
                    trackedCountByCategory[idx],
                    pinnedCountByCategory[idx]);
            }

            long totalReserved = Math.Max(0L, budgetSnapshot.CurrentReservedBytes);
            long totalRetained = Math.Max(0L, budgetSnapshot.PooledBufferRetainedBytes);
            long totalConsolidated = SaturatingAdd(SaturatingAdd(totalReserved, totalLedgerBytes), totalRetained);
            long effectiveBudget = directives.EffectiveAdaptiveBudgetBytes > 0
                ? directives.EffectiveAdaptiveBudgetBytes
                : budgetSnapshot.EffectiveMaxTotalMemoryBytes;

            long dedicatedVramUsedBytes = systemTelemetry.GpuDedicatedUsageBytes > 0L
                ? systemTelemetry.GpuDedicatedUsageBytes
                : (systemTelemetry.GpuUsesUnifiedMemory ? 0L : Math.Max(0L, systemTelemetry.GpuUsageBytes ?? 0L));
            long sharedHostGpuBytes = Math.Max(0L, systemTelemetry.GpuSharedHostUsageBytes);
            long umaAvoidedDoubleCountBytes = systemTelemetry.GpuUmaOverlapBytes > 0L
                ? systemTelemetry.GpuUmaOverlapBytes
                : (systemTelemetry.GpuUsesUnifiedMemory && systemTelemetry.GpuDedicatedBudgetBytes <= 0L
                    ? sharedHostGpuBytes
                    : 0L);
            if (umaAvoidedDoubleCountBytes > 0L)
            {
                avoidedDoubleCountBytes = SaturatingAdd(avoidedDoubleCountBytes, umaAvoidedDoubleCountBytes);
            }

            return new ConsolidatedMemorySnapshot(
                effectiveBudget,
                totalReserved,
                totalLedgerBytes,
                totalRetained,
                totalConsolidated,
                avoidedDoubleCountBytes,
                totalTrackedCount,
                totalPinnedCount,
                systemTelemetry,
                directives,
                breakdowns,
                dedicatedVramUsedBytes,
                sharedHostGpuBytes,
                umaAvoidedDoubleCountBytes);
        }

        internal bool IsEntryPinned(LedgerEntry entry)
        {
            lock (_gate)
            {
                return IsCurrentEntryLocked(entry) && entry.PinCount > 0;
            }
        }

        internal ResourcePinLease IncrementPin(LedgerEntry entry, long holderId)
        {
            lock (_gate)
            {
                if (!IsActiveHolderLocked(entry, holderId))
                {
                    throw new ObjectDisposedException(nameof(TrackedResourceHandle));
                }

                entry.PinCount++;
                entry.LastAccessTicks = ++_accessSequence;
            }

            return new ResourcePinLease(this, entry);
        }

        internal void DecrementPin(LedgerEntry entry)
        {
            lock (_gate)
            {
                if (entry.PinCount > 0)
                {
                    entry.PinCount--;
                }

                if (entry.RefCount <= 0 && entry.PinCount <= 0 && IsCurrentEntryLocked(entry))
                {
                    _entries.Remove(entry.Key);
                }
            }
        }

        internal void UpdateEntryBytes(LedgerEntry entry, long holderId, long newBytes)
        {
            lock (_gate)
            {
                if (!IsActiveHolderLocked(entry, holderId))
                {
                    return;
                }

                entry.HolderByteClaims[holderId] = newBytes;
                entry.ByteSize = entry.ComputeMaxHolderBytes();
                entry.LastAccessTicks = ++_accessSequence;
            }
        }

        internal void TouchEntry(LedgerEntry entry, long holderId)
        {
            lock (_gate)
            {
                if (!IsActiveHolderLocked(entry, holderId))
                {
                    return;
                }

                entry.LastAccessTicks = ++_accessSequence;
            }
        }

        internal void ReleaseHolder(LedgerEntry entry, long holderId, bool ownsInitialPin)
        {
            lock (_gate)
            {
                if (!entry.HolderPriorities.Remove(holderId))
                {
                    return;
                }

                entry.HolderByteClaims.Remove(holderId);

                if (entry.RefCount > 0)
                {
                    entry.RefCount--;
                }

                if (ownsInitialPin && entry.PinCount > 0)
                {
                    entry.PinCount--;
                }

                if (entry.RefCount <= 0 && entry.PinCount <= 0 && IsCurrentEntryLocked(entry))
                {
                    _entries.Remove(entry.Key);
                }
            }
        }

        private bool IsCurrentEntryLocked(LedgerEntry entry)
        {
            return _entries.TryGetValue(entry.Key, out var current)
                && ReferenceEquals(current, entry)
                && current.Generation == entry.Generation;
        }

        private bool IsActiveHolderLocked(LedgerEntry entry, long holderId)
        {
            return entry.RefCount > 0
                && IsCurrentEntryLocked(entry)
                && entry.HolderPriorities.ContainsKey(holderId);
        }

        private static long SaturatingAdd(long a, long b)
        {
            if (b <= 0)
            {
                return a;
            }

            return a > long.MaxValue - b ? long.MaxValue : a + b;
        }
    }
}
