#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio
{
    public readonly record struct GpuResidencySignals(
        bool IsCurrentlyVisible = false,
        bool IsUsedBySelectedObject = false,
        bool IsNeededForNextFrame = false,
        int ActiveOperationCount = 0,
        float CameraDistanceSq = float.PositiveInfinity,
        long LastUsedFrame = 0,
        long LastUsedTicks = 0);

    public sealed record GpuResidencyEntrySnapshot(
        string ResourceKey,
        GpuMemoryCategory Category,
        long ByteSize,
        GpuResidencySignals Signals,
        int EvictionRank);

    public readonly record struct GpuEvictionResult(
        long ReclaimedBytes,
        int EvictedCount,
        int SkippedProtectedCount,
        int RemainingResidentCount,
        long RemainingResidentBytes);

    public sealed class GpuResidencyManager
    {
        private sealed class ResidencyEntry
        {
            public readonly string ResourceKey;
            public readonly long Generation;
            public GpuMemoryCategory Category;
            public long ByteSize;
            public GpuResidencySignals Signals;
            public Func<long>? EvictCallback;
            public int OpRefCount;
            public bool Evicting;

            public ResidencyEntry(
                string resourceKey,
                long generation,
                GpuMemoryCategory category,
                long byteSize,
                in GpuResidencySignals signals,
                Func<long>? evictCallback,
                int initialOpRefCount)
            {
                ResourceKey = resourceKey;
                Generation = generation;
                Category = category;
                ByteSize = Math.Max(0L, byteSize);
                Signals = signals;
                EvictCallback = evictCallback;
                OpRefCount = Math.Max(0, initialOpRefCount);
            }

            public GpuResidencySignals GetEffectiveSignals() =>
                Signals with
                {
                    ActiveOperationCount = GpuMemoryMath.SaturatingAddInt(
                        Math.Max(0, Signals.ActiveOperationCount),
                        Math.Max(0, OpRefCount))
                };
        }

        private readonly record struct CandidateSnapshot(
            string ResourceKey,
            long Generation,
            GpuResidencySignals EffectiveSignals,
            long ByteSize,
            Func<long>? EvictCallback);

        private readonly object _gate = new();
        private readonly Dictionary<string, ResidencyEntry> _entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _pendingOpCounts = new(StringComparer.Ordinal);
        private List<CandidateSnapshot>? _candidateScratch = new();
        private long _nextGeneration;

        public int ResidentCount
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        public long ResidentBytes
        {
            get
            {
                lock (_gate)
                {
                    return ComputeResidentBytesLocked();
                }
            }
        }

        public static int ComparePriority(in GpuResidencySignals a, in GpuResidencySignals b)
        {
            if (a.IsCurrentlyVisible != b.IsCurrentlyVisible)
            {
                return a.IsCurrentlyVisible ? 1 : -1;
            }

            if (a.IsUsedBySelectedObject != b.IsUsedBySelectedObject)
            {
                return a.IsUsedBySelectedObject ? 1 : -1;
            }

            if (a.IsNeededForNextFrame != b.IsNeededForNextFrame)
            {
                return a.IsNeededForNextFrame ? 1 : -1;
            }

            bool activeA = a.ActiveOperationCount > 0;
            bool activeB = b.ActiveOperationCount > 0;
            if (activeA != activeB)
            {
                return activeA ? 1 : -1;
            }

            float distA = SanitizeDistanceSq(a.CameraDistanceSq);
            float distB = SanitizeDistanceSq(b.CameraDistanceSq);
            int distCmp = distB.CompareTo(distA);
            if (distCmp != 0)
            {
                return distCmp;
            }

            int frameCmp = a.LastUsedFrame.CompareTo(b.LastUsedFrame);
            if (frameCmp != 0)
            {
                return frameCmp;
            }

            return a.LastUsedTicks.CompareTo(b.LastUsedTicks);
        }

        public static List<T> GetPrioritizedStreamingOrder<T>(
            IList<T> items,
            Func<T, GpuResidencySignals> signalSelector)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(signalSelector);

            var result = new List<T>(items.Count);
            if (items.Count == 0)
            {
                return result;
            }

            var indexed = new (T Item, GpuResidencySignals Signals)[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                indexed[i] = (item, signalSelector(item));
            }

            Array.Sort(indexed, static (left, right) => ComparePriority(in right.Signals, in left.Signals));

            for (int i = 0; i < indexed.Length; i++)
            {
                result.Add(indexed[i].Item);
            }

            return result;
        }

        public void RegisterOrUpdate(
            string key,
            GpuMemoryCategory category,
            long byteSize,
            in GpuResidencySignals signals,
            Func<long>? evictCallback = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            if (!GpuMemoryCategoryInfo.IsValid(category))
            {
                throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.");
            }

            if (byteSize < 0L)
            {
                throw new ArgumentOutOfRangeException(nameof(byteSize), byteSize, "Byte size cannot be negative.");
            }

            lock (_gate)
            {
                if (_entries.TryGetValue(key, out var existing) && !existing.Evicting)
                {
                    existing.Category = category;
                    existing.ByteSize = byteSize;
                    existing.Signals = signals;
                    existing.EvictCallback = evictCallback;
                    return;
                }

                int pendingOps = 0;
                if (_pendingOpCounts.Remove(key, out int queued))
                {
                    pendingOps = queued;
                }

                _entries[key] = new ResidencyEntry(
                    key,
                    ++_nextGeneration,
                    category,
                    byteSize,
                    in signals,
                    evictCallback,
                    pendingOps);
            }
        }

        public bool Touch(string key, in GpuResidencySignals signals)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            lock (_gate)
            {
                if (!_entries.TryGetValue(key, out var entry) || entry.Evicting)
                {
                    return false;
                }

                entry.Signals = signals;
                return true;
            }
        }

        public void BeginActiveOperation(string key)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            lock (_gate)
            {
                if (_entries.TryGetValue(key, out var entry) && !entry.Evicting)
                {
                    entry.OpRefCount = GpuMemoryMath.SaturatingAddInt(entry.OpRefCount, 1);
                    return;
                }

                _pendingOpCounts.TryGetValue(key, out int existing);
                _pendingOpCounts[key] = GpuMemoryMath.SaturatingAddInt(existing, 1);
            }
        }

        public void EndActiveOperation(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            lock (_gate)
            {
                if (_entries.TryGetValue(key, out var entry) && !entry.Evicting && entry.OpRefCount > 0)
                {
                    entry.OpRefCount--;
                    return;
                }

                if (_pendingOpCounts.TryGetValue(key, out int existing))
                {
                    if (existing <= 1)
                    {
                        _pendingOpCounts.Remove(key);
                    }
                    else
                    {
                        _pendingOpCounts[key] = existing - 1;
                    }
                }
            }
        }

        public bool Unregister(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            lock (_gate)
            {
                _pendingOpCounts.Remove(key);
                return _entries.Remove(key);
            }
        }

        public IReadOnlyList<GpuResidencyEntrySnapshot> GetSnapshot()
        {
            List<ResidencyEntry> ordered;
            lock (_gate)
            {
                ordered = new List<ResidencyEntry>(_entries.Values);
            }

            var snapshots = new List<GpuResidencyEntrySnapshot>(ordered.Count);
            lock (_gate)
            {
                for (int i = 0; i < ordered.Count; i++)
                {
                    var entry = ordered[i];
                    if (!_entries.TryGetValue(entry.ResourceKey, out var current) || !ReferenceEquals(current, entry))
                    {
                        continue;
                    }

                    snapshots.Add(new GpuResidencyEntrySnapshot(
                        entry.ResourceKey,
                        entry.Category,
                        entry.ByteSize,
                        entry.GetEffectiveSignals(),
                        EvictionRank: 0));
                }
            }

            snapshots.Sort(static (left, right) =>
            {
                var leftSignals = left.Signals;
                var rightSignals = right.Signals;
                int cmp = ComparePriority(in leftSignals, in rightSignals);
                return cmp != 0 ? cmp : string.CompareOrdinal(left.ResourceKey, right.ResourceKey);
            });

            for (int i = 0; i < snapshots.Count; i++)
            {
                snapshots[i] = snapshots[i] with { EvictionRank = i };
            }

            return snapshots;
        }

        public GpuEvictionResult EvictProgressively(
            long targetBytesToReclaim,
            GpuMemoryTrimLevel level,
            CancellationToken cancellationToken = default)
        {
            if (targetBytesToReclaim <= 0L || cancellationToken.IsCancellationRequested)
            {
                lock (_gate)
                {
                    return new GpuEvictionResult(
                        ReclaimedBytes: 0L,
                        EvictedCount: 0,
                        SkippedProtectedCount: CountProtectedLocked(level),
                        RemainingResidentCount: _entries.Count,
                        RemainingResidentBytes: ComputeResidentBytesLocked());
                }
            }

            var candidates = RentCandidateScratch();
            long reclaimedBytes = 0L;
            int evictedCount = 0;
            int skippedProtected = 0;

            try
            {
                lock (_gate)
                {
                    foreach (var entry in _entries.Values)
                    {
                        if (entry.Evicting)
                        {
                            skippedProtected++;
                            continue;
                        }

                        var signals = entry.GetEffectiveSignals();
                        if (IsProtected(in signals, level))
                        {
                            skippedProtected++;
                            continue;
                        }

                        candidates.Add(new CandidateSnapshot(
                            entry.ResourceKey,
                            entry.Generation,
                            signals,
                            entry.ByteSize,
                            entry.EvictCallback));
                    }
                }

                candidates.Sort(static (left, right) =>
                {
                    var leftSignals = left.EffectiveSignals;
                    var rightSignals = right.EffectiveSignals;
                    int cmp = ComparePriority(in leftSignals, in rightSignals);
                    return cmp != 0 ? cmp : string.CompareOrdinal(left.ResourceKey, right.ResourceKey);
                });

                for (int i = 0; i < candidates.Count; i++)
                {
                    if (reclaimedBytes >= targetBytesToReclaim || cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    var candidate = candidates[i];
                    ResidencyEntry? claimedEntry;
                    Func<long>? callback;
                    long fallbackBytes;

                    lock (_gate)
                    {
                        if (!_entries.TryGetValue(candidate.ResourceKey, out claimedEntry)
                            || claimedEntry.Generation != candidate.Generation
                            || claimedEntry.Evicting)
                        {
                            continue;
                        }

                        var currentSignals = claimedEntry.GetEffectiveSignals();
                        if (IsProtected(in currentSignals, level))
                        {
                            skippedProtected++;
                            continue;
                        }

                        claimedEntry.Evicting = true;
                        callback = claimedEntry.EvictCallback;
                        fallbackBytes = claimedEntry.ByteSize;
                    }

                    long callbackReclaimed = fallbackBytes;
                    bool callbackSucceeded = true;
                    if (callback != null)
                    {
                        try
                        {
                            long reported = callback();
                            callbackReclaimed = reported >= 0L ? reported : fallbackBytes;
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            callbackSucceeded = false;
                            Logger.Warning($"GPU residency eviction callback failed for '{candidate.ResourceKey}': {ex.Message}");
                        }
                    }

                    lock (_gate)
                    {
                        if (_entries.TryGetValue(candidate.ResourceKey, out var current)
                            && ReferenceEquals(current, claimedEntry))
                        {
                            if (callbackSucceeded)
                            {
                                _entries.Remove(candidate.ResourceKey);
                            }
                            else
                            {
                                current.Evicting = false;
                                if (_pendingOpCounts.Remove(candidate.ResourceKey, out int pendingOps))
                                {
                                    current.OpRefCount = GpuMemoryMath.SaturatingAddInt(current.OpRefCount, pendingOps);
                                }
                            }
                        }
                    }

                    if (callbackSucceeded)
                    {
                        reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, callbackReclaimed);
                        evictedCount++;
                    }
                }

                lock (_gate)
                {
                    return new GpuEvictionResult(
                        ReclaimedBytes: reclaimedBytes,
                        EvictedCount: evictedCount,
                        SkippedProtectedCount: skippedProtected,
                        RemainingResidentCount: _entries.Count,
                        RemainingResidentBytes: ComputeResidentBytesLocked());
                }
            }
            finally
            {
                ReturnCandidateScratch(candidates);
            }
        }

        private List<CandidateSnapshot> RentCandidateScratch()
        {
            var rented = Interlocked.Exchange(ref _candidateScratch, null);
            if (rented != null)
            {
                rented.Clear();
                return rented;
            }

            return new List<CandidateSnapshot>();
        }

        private void ReturnCandidateScratch(List<CandidateSnapshot> list)
        {
            list.Clear();
            Interlocked.CompareExchange(ref _candidateScratch, list, null);
        }

        private static bool IsProtected(in GpuResidencySignals signals, GpuMemoryTrimLevel level)
        {
            if (signals.ActiveOperationCount > 0 || signals.IsCurrentlyVisible || signals.IsUsedBySelectedObject)
            {
                return true;
            }

            return level != GpuMemoryTrimLevel.EmergencyOom && signals.IsNeededForNextFrame;
        }

        private int CountProtectedLocked(GpuMemoryTrimLevel level)
        {
            int count = 0;
            foreach (var entry in _entries.Values)
            {
                var signals = entry.GetEffectiveSignals();
                if (entry.Evicting || IsProtected(in signals, level))
                {
                    count++;
                }
            }

            return count;
        }

        private long ComputeResidentBytesLocked()
        {
            long total = 0L;
            foreach (var entry in _entries.Values)
            {
                total = GpuMemoryMath.SaturatingAdd(total, entry.ByteSize);
            }

            return total;
        }

        private static float SanitizeDistanceSq(float value)
        {
            if (float.IsNaN(value))
            {
                return float.PositiveInfinity;
            }

            return value < 0f ? 0f : value;
        }
    }
}
