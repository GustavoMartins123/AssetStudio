using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using AssetStudio.Caching;

namespace AssetStudio.Avalonia.Services.Shaders.Caching;

/// <summary>
/// Thread-safe single-flight cache that coalesces concurrent computations for identical keys,
/// never poisons entries on fault or cancellation, and supports scan-resistant SLRU eviction
/// strictly by approximate byte budget without rejecting valid large entries.
/// </summary>
internal sealed class SingleFlightCache<TKey, TValue> where TKey : notnull
{
    private const int StatePending = 0;
    private const int StatePublished = 1;
    private const int StateFaulted = 2;
    private const int StateRemoved = 3;
    private const int VictimWindowSize = 8;
    private const double ProbationBudgetRatio = 0.25;

    private readonly ConcurrentDictionary<TKey, Entry> _entries;
    private readonly long _maxApproximateBytes;
    private readonly long _probationBudgetBytes;
    private readonly long _protectedBudgetBytes;
    private readonly object _evictionLock = new();
    private readonly LinkedList<Entry> _probation = new();
    private readonly LinkedList<Entry> _protected = new();

    private long _probationBytes;
    private long _protectedBytes;
    private long _accessSequence;
    private long _approximateBytes;
    private long _hits;
    private long _misses;
    private long _inFlightCoalesced;
    private long _faults;
    private long _evictions;

    internal SingleFlightCache(long maxApproximateBytes = 0, IEqualityComparer<TKey>? comparer = null)
    {
        if (maxApproximateBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxApproximateBytes), "Byte budget cannot be negative.");
        }

        _maxApproximateBytes = maxApproximateBytes;
        if (_maxApproximateBytes == 1L)
        {
            _probationBudgetBytes = 1L;
            _protectedBudgetBytes = 0L;
        }
        else if (_maxApproximateBytes > 1L)
        {
            _probationBudgetBytes = Math.Clamp(
                (long)Math.Round(_maxApproximateBytes * ProbationBudgetRatio),
                1L,
                _maxApproximateBytes - 1L);
            _protectedBudgetBytes = _maxApproximateBytes - _probationBudgetBytes;
        }

        _entries = comparer != null
            ? new ConcurrentDictionary<TKey, Entry>(comparer)
            : new ConcurrentDictionary<TKey, Entry>();
    }

    internal long Hits => Interlocked.Read(ref _hits);
    internal long Misses => Interlocked.Read(ref _misses);
    internal long InFlightCoalesced => Interlocked.Read(ref _inFlightCoalesced);
    internal long Faults => Interlocked.Read(ref _faults);
    internal long Evictions => Interlocked.Read(ref _evictions);
    internal int Count => _entries.Count;
    internal long ApproximateBytes => Math.Max(0L, Interlocked.Read(ref _approximateBytes));
    internal long MaxApproximateBytes => _maxApproximateBytes;

    internal bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (_entries.TryGetValue(key, out Entry? entry) && Volatile.Read(ref entry.State) == StatePublished)
        {
            RecordHit(entry);
            value = entry.Lazy.Value;
            return true;
        }

        value = default;
        return false;
    }

    internal TValue GetOrAdd(
        TKey key,
        Func<TKey, TValue> factory,
        Func<TValue, long>? sizeEstimator = null) =>
        GetOrAdd(key, factory, out _, out _, sizeEstimator);

    internal TValue GetOrAdd(
        TKey key,
        Func<TKey, TValue> factory,
        out bool wasCacheHit,
        out bool wasCoalesced,
        Func<TValue, long>? sizeEstimator = null) =>
        GetOrAddConditional(
            key,
            k => (ShouldCache: true, Value: factory(k)),
            out wasCacheHit,
            out wasCoalesced,
            sizeEstimator);

    internal TValue GetOrAddConditional(
        TKey key,
        Func<TKey, (bool ShouldCache, TValue Value)> factory,
        out bool wasCacheHit,
        out bool wasCoalesced,
        Func<TValue, long>? sizeEstimator = null)
    {
        ArgumentNullException.ThrowIfNull(factory);

        while (true)
        {
            if (_entries.TryGetValue(key, out Entry? existing))
            {
                int state = Volatile.Read(ref existing.State);
                if (state == StatePublished)
                {
                    RecordHit(existing);
                    wasCacheHit = true;
                    wasCoalesced = false;
                    return existing.Lazy.Value;
                }

                if (state == StatePending)
                {
                    Interlocked.Increment(ref _inFlightCoalesced);
                    TValue coalescedValue = existing.Lazy.Value;
                    Interlocked.Exchange(ref existing.LastAccessSequence, Interlocked.Increment(ref _accessSequence));
                    wasCacheHit = false;
                    wasCoalesced = true;
                    return coalescedValue;
                }

                if (state == StateFaulted)
                {
                    RemoveExact(key, existing);
                    continue;
                }

                continue;
            }

            bool shouldCache = true;
            Entry? created = null;
            created = new Entry(
                key,
                new Lazy<TValue>(
                    () =>
                    {
                        var (cacheResult, produced) = factory(key);
                        Volatile.Write(ref shouldCache, cacheResult);
                        if (cacheResult && sizeEstimator != null)
                        {
                            long raw = sizeEstimator(produced);
                            if (raw > 0L)
                            {
                                created!.ApproximateBytes = raw;
                            }
                        }
                        return produced;
                    },
                    LazyThreadSafetyMode.ExecutionAndPublication));

            if (!_entries.TryAdd(key, created))
            {
                continue;
            }

            Interlocked.Increment(ref _misses);
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Shader);
            long buildStart = Stopwatch.GetTimestamp();
            TValue value;
            try
            {
                value = created.Lazy.Value;
                double rebuildMs = Stopwatch.GetElapsedTime(buildStart).TotalMilliseconds;
                CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Shader, rebuildMs: rebuildMs);

                if (!Volatile.Read(ref shouldCache))
                {
                    Interlocked.CompareExchange(ref created.State, StateRemoved, StatePending);
                    RemoveExact(key, created);
                }
                else
                {
                    Interlocked.Exchange(ref created.LastAccessSequence, Interlocked.Increment(ref _accessSequence));
                    Interlocked.Increment(ref created.AccessCount);
                    if (Interlocked.CompareExchange(ref created.State, StatePublished, StatePending) == StatePending)
                    {
                        long entryBytes = created.ApproximateBytes;
                        long totalBytes = entryBytes > 0L
                            ? Interlocked.Add(ref _approximateBytes, entryBytes)
                            : Interlocked.Read(ref _approximateBytes);
                        if (entryBytes > 0L)
                        {
                            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Shader, deltaBytes: entryBytes);
                        }

                        lock (_evictionLock)
                        {
                            if (Volatile.Read(ref created.State) == StatePublished && created.SlruNode == null)
                            {
                                created.InProtected = false;
                                created.SlruNode = _probation.AddFirst(created);
                                _probationBytes += entryBytes;
                            }

                            if (_maxApproximateBytes > 0L && totalBytes > _maxApproximateBytes)
                            {
                                EvictToBudgetLocked(_maxApproximateBytes, created);
                            }
                        }
                    }
                }
            }
            catch
            {
                Interlocked.CompareExchange(ref created.State, StateFaulted, StatePending);
                Interlocked.Increment(ref _faults);
                RemoveExact(key, created);
                throw;
            }

            wasCacheHit = false;
            wasCoalesced = false;
            return value;
        }
    }

    internal long TrimToFraction(double retainFraction)
    {
        if (double.IsNaN(retainFraction))
        {
            throw new ArgumentOutOfRangeException(nameof(retainFraction), "Retain fraction must not be NaN.");
        }

        double clamped = Math.Clamp(retainFraction, 0.0, 1.0);
        if (clamped >= 1.0)
        {
            return 0L;
        }

        if (clamped <= 0.0)
        {
            long reclaimed = 0L;
            foreach (var pair in _entries)
            {
                Entry entry = pair.Value;
                if (RemoveExact(pair.Key, entry))
                {
                    lock (_evictionLock)
                    {
                        UnlinkEntryLocked(entry);
                    }
                    if (Volatile.Read(ref entry.State) == StatePublished)
                    {
                        reclaimed += entry.ApproximateBytes;
                    }
                    ReleaseAccounting(entry, countAsEviction: false);
                }
            }
            return reclaimed;
        }

        lock (_evictionLock)
        {
            long currentBytes = Math.Max(0L, Interlocked.Read(ref _approximateBytes));
            long targetBytes = (long)Math.Floor(currentBytes * clamped);
            int targetCount = (int)Math.Floor((_probation.Count + _protected.Count) * clamped);
            long reclaimed = 0L;

            while ((_probation.Count + _protected.Count > targetCount || Interlocked.Read(ref _approximateBytes) > targetBytes)
                   && (_probation.Count > 0 || _protected.Count > 0))
            {
                Entry? victim = SelectVictimLocked(_probation, protectedEntry: null)
                                ?? SelectVictimLocked(_protected, protectedEntry: null);
                if (victim == null)
                {
                    break;
                }

                long victimBytes = victim.ApproximateBytes;
                UnlinkEntryLocked(victim);
                if (RemoveExact(victim.Key, victim))
                {
                    ReleaseAccounting(victim, countAsEviction: true);
                    reclaimed += victimBytes;
                }
                else
                {
                    ReleaseAccounting(victim, countAsEviction: false);
                }
            }

            return reclaimed;
        }
    }

    internal void Clear()
    {
        foreach (var pair in _entries)
        {
            Entry entry = pair.Value;
            if (RemoveExact(pair.Key, entry))
            {
                lock (_evictionLock)
                {
                    UnlinkEntryLocked(entry);
                }
                ReleaseAccounting(entry, countAsEviction: false);
            }
        }
    }

    private void RecordHit(Entry entry)
    {
        Interlocked.Increment(ref _hits);
        CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Shader);
        if (Volatile.Read(ref entry.IsProtectedHead) && Volatile.Read(ref entry.State) == StatePublished)
        {
            return;
        }

        Interlocked.Exchange(ref entry.LastAccessSequence, Interlocked.Increment(ref _accessSequence));
        int count = Interlocked.Increment(ref entry.AccessCount);

        lock (_evictionLock)
        {
            if (entry.SlruNode == null || Volatile.Read(ref entry.State) != StatePublished)
            {
                return;
            }

            bool canProtect = _maxApproximateBytes == 0L || _protectedBudgetBytes > 0L;
            if (!entry.InProtected)
            {
                if (canProtect && count >= 2)
                {
                    _probation.Remove(entry.SlruNode);
                    _probationBytes = Math.Max(0L, _probationBytes - entry.ApproximateBytes);
                    entry.InProtected = true;
                    MoveToProtectedHeadLocked(entry, entry.SlruNode);
                    _protectedBytes += entry.ApproximateBytes;
                    DemoteProtectedOverflowLocked();
                }
                else if (!ReferenceEquals(_probation.First, entry.SlruNode))
                {
                    _probation.Remove(entry.SlruNode);
                    _probation.AddFirst(entry.SlruNode);
                }
            }
            else
            {
                MoveToProtectedHeadLocked(entry, entry.SlruNode);
            }
        }
    }

    private void MoveToProtectedHeadLocked(Entry entry, LinkedListNode<Entry> node)
    {
        if (_protected.First is { } currentHead)
        {
            if (ReferenceEquals(currentHead, node))
            {
                Volatile.Write(ref entry.IsProtectedHead, true);
                return;
            }

            Volatile.Write(ref currentHead.Value.LastAccessSequence, Interlocked.Increment(ref _accessSequence));
            Volatile.Write(ref currentHead.Value.IsProtectedHead, false);
        }

        if (node.List != null)
        {
            node.List.Remove(node);
        }

        _protected.AddFirst(node);
        Volatile.Write(ref entry.IsProtectedHead, true);
    }

    private void DemoteProtectedOverflowLocked()
    {
        if (_maxApproximateBytes <= 0L)
        {
            return;
        }

        while (_protectedBytes > _protectedBudgetBytes && _protected.Last is { } demoteNode)
        {
            Entry demoted = demoteNode.Value;
            _protected.RemoveLast();
            _protectedBytes = Math.Max(0L, _protectedBytes - demoted.ApproximateBytes);
            Volatile.Write(ref demoted.IsProtectedHead, false);
            demoted.InProtected = false;
            _probation.AddFirst(demoteNode);
            _probationBytes += demoted.ApproximateBytes;
        }
    }

    private void EvictToBudgetLocked(long targetBytes, Entry protectedEntry)
    {
        while (Interlocked.Read(ref _approximateBytes) > targetBytes)
        {
            Entry? victim = SelectVictimLocked(_probation, protectedEntry)
                            ?? SelectVictimLocked(_protected, protectedEntry);
            if (victim == null)
            {
                return;
            }

            UnlinkEntryLocked(victim);
            if (RemoveExact(victim.Key, victim))
            {
                ReleaseAccounting(victim, countAsEviction: true);
            }
            else
            {
                ReleaseAccounting(victim, countAsEviction: false);
            }
        }
    }

    private static Entry? SelectVictimLocked(LinkedList<Entry> segment, Entry? protectedEntry)
    {
        Entry? best = null;
        double bestScore = double.MaxValue;
        long bestSeq = long.MaxValue;
        int inspected = 0;

        for (LinkedListNode<Entry>? node = segment.Last; node != null && inspected < VictimWindowSize; node = node.Previous)
        {
            Entry candidate = node.Value;
            if (ReferenceEquals(candidate, protectedEntry) || Volatile.Read(ref candidate.State) != StatePublished)
            {
                continue;
            }

            double frequency = Math.Max(1, Volatile.Read(ref candidate.AccessCount));
            double sizeFactor = 1.0 + (Math.Log2(Math.Max(2L, candidate.ApproximateBytes)) * 0.05);
            double recencyFactor = 1.0 + (inspected * 0.15);
            double score = (frequency * recencyFactor) / sizeFactor;
            long seq = Interlocked.Read(ref candidate.LastAccessSequence);

            if (best == null || score < bestScore || (score == bestScore && seq < bestSeq))
            {
                best = candidate;
                bestScore = score;
                bestSeq = seq;
            }

            inspected++;
        }

        return best;
    }

    private void UnlinkEntryLocked(Entry entry)
    {
        LinkedListNode<Entry>? node = entry.SlruNode;
        if (node == null)
        {
            return;
        }

        if (entry.InProtected)
        {
            Volatile.Write(ref entry.IsProtectedHead, false);
            _protected.Remove(node);
            _protectedBytes = Math.Max(0L, _protectedBytes - entry.ApproximateBytes);
        }
        else
        {
            _probation.Remove(node);
            _probationBytes = Math.Max(0L, _probationBytes - entry.ApproximateBytes);
        }

        entry.SlruNode = null;
    }

    private bool RemoveExact(TKey key, Entry entry) =>
        ((ICollection<KeyValuePair<TKey, Entry>>)_entries).Remove(new KeyValuePair<TKey, Entry>(key, entry));

    private void ReleaseAccounting(Entry entry, bool countAsEviction)
    {
        int previous = Interlocked.Exchange(ref entry.State, StateRemoved);
        if (previous == StatePublished)
        {
            long entryBytes = entry.ApproximateBytes;
            if (entryBytes > 0L)
            {
                Interlocked.Add(ref _approximateBytes, -entryBytes);
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Shader, deltaBytes: -entryBytes);
            }
            if (countAsEviction)
            {
                Interlocked.Increment(ref _evictions);
                CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Shader, reclaimedBytes: entryBytes);
            }
        }
    }

    private sealed class Entry(TKey key, Lazy<TValue> lazy)
    {
        internal readonly TKey Key = key;
        internal readonly Lazy<TValue> Lazy = lazy;
        internal long ApproximateBytes;
        internal long LastAccessSequence;
        internal int AccessCount;
        internal int State = StatePending;
        internal bool InProtected;
        internal bool IsProtectedHead;
        internal LinkedListNode<Entry>? SlruNode;
    }
}
