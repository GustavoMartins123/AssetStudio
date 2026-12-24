using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Shaders.Caching;

/// <summary>
/// Thread-safe single-flight cache that coalesces concurrent computations for identical keys,
/// never poisons entries on fault or cancellation, and supports optional LRU eviction strictly
/// by approximate byte budget without rejecting valid large entries.
/// </summary>
internal sealed class SingleFlightCache<TKey, TValue> where TKey : notnull
{
    private const int StatePending = 0;
    private const int StatePublished = 1;
    private const int StateFaulted = 2;
    private const int StateRemoved = 3;

    private readonly ConcurrentDictionary<TKey, Entry> _entries;
    private readonly long _maxApproximateBytes;
    private readonly object _evictionLock = new();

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
            Interlocked.Exchange(ref entry.LastAccessSequence, Interlocked.Increment(ref _accessSequence));
            Interlocked.Increment(ref _hits);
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
                    Interlocked.Exchange(ref existing.LastAccessSequence, Interlocked.Increment(ref _accessSequence));
                    Interlocked.Increment(ref _hits);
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
            TValue value;
            bool shouldEvict = false;
            try
            {
                value = created.Lazy.Value;
                if (!Volatile.Read(ref shouldCache))
                {
                    Interlocked.CompareExchange(ref created.State, StateRemoved, StatePending);
                    RemoveExact(key, created);
                }
                else
                {
                    Interlocked.Exchange(ref created.LastAccessSequence, Interlocked.Increment(ref _accessSequence));
                    if (Interlocked.CompareExchange(ref created.State, StatePublished, StatePending) == StatePending)
                    {
                        long totalBytes = created.ApproximateBytes > 0L
                            ? Interlocked.Add(ref _approximateBytes, created.ApproximateBytes)
                            : Interlocked.Read(ref _approximateBytes);
                        shouldEvict = _maxApproximateBytes > 0L && totalBytes > _maxApproximateBytes;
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

            if (shouldEvict)
            {
                EvictLeastRecentlyUsed(created);
            }

            wasCacheHit = false;
            wasCoalesced = false;
            return value;
        }
    }

    internal void Clear()
    {
        foreach (var pair in _entries)
        {
            Entry entry = pair.Value;
            if (RemoveExact(pair.Key, entry))
            {
                ReleaseAccounting(entry, countAsEviction: false);
            }
        }
    }

    private void EvictLeastRecentlyUsed(Entry protectedEntry)
    {
        lock (_evictionLock)
        {
            if (Interlocked.Read(ref _approximateBytes) <= _maxApproximateBytes)
            {
                return;
            }

            var candidates = new List<(Entry Entry, long Sequence)>();
            foreach (var pair in _entries)
            {
                Entry candidate = pair.Value;
                if (!ReferenceEquals(candidate, protectedEntry) && Volatile.Read(ref candidate.State) == StatePublished)
                {
                    candidates.Add((candidate, Interlocked.Read(ref candidate.LastAccessSequence)));
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            candidates.Sort(static (a, b) => a.Sequence.CompareTo(b.Sequence));

            for (int i = 0; i < candidates.Count && Interlocked.Read(ref _approximateBytes) > _maxApproximateBytes; i++)
            {
                Entry candidate = candidates[i].Entry;
                if (RemoveExact(candidate.Key, candidate))
                {
                    ReleaseAccounting(candidate, countAsEviction: true);
                }
            }
        }
    }

    private bool RemoveExact(TKey key, Entry entry) =>
        ((ICollection<KeyValuePair<TKey, Entry>>)_entries).Remove(new KeyValuePair<TKey, Entry>(key, entry));

    private void ReleaseAccounting(Entry entry, bool countAsEviction)
    {
        int previous = Interlocked.Exchange(ref entry.State, StateRemoved);
        if (previous == StatePublished)
        {
            if (entry.ApproximateBytes > 0L)
            {
                Interlocked.Add(ref _approximateBytes, -entry.ApproximateBytes);
            }
            if (countAsEviction)
            {
                Interlocked.Increment(ref _evictions);
            }
        }
    }

    private sealed class Entry(TKey key, Lazy<TValue> lazy)
    {
        internal readonly TKey Key = key;
        internal readonly Lazy<TValue> Lazy = lazy;
        internal long ApproximateBytes;
        internal long LastAccessSequence;
        internal int State = StatePending;
    }
}
