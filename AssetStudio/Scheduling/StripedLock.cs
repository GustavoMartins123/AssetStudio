#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace AssetStudio.Scheduling;

/// <summary>
/// Power-of-two striped mutual-exclusion primitive with zero-allocation scoped guards and
/// canonical ascending lock ordering for deadlock-free multi-key operations.
/// </summary>
public sealed class StripedLock
{
    public const int DefaultStripeCount = 64;

    private readonly object[] _stripes;
    private readonly int _mask;
    private readonly StringComparer _stringComparer;

    public StripedLock(int stripeCount = DefaultStripeCount, StringComparer? stringComparer = null)
    {
        if (stripeCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stripeCount), stripeCount, "Stripe count must be positive.");
        }

        int rounded = (int)BitOperations.RoundUpToPowerOf2((uint)stripeCount);
        if (rounded <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stripeCount), stripeCount, "Stripe count exceeds supported power-of-two range.");
        }

        _stripes = new object[rounded];
        for (int i = 0; i < rounded; i++)
        {
            _stripes[i] = new object();
        }

        _mask = rounded - 1;
        _stringComparer = stringComparer ?? StringComparer.Ordinal;
    }

    public int StripeCount => _stripes.Length;

    public int GetStripe(int keyHash) => keyHash & _mask;

    public int GetStripe(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _stringComparer.GetHashCode(key) & _mask;
    }

    public Scope EnterScope(int keyHash)
    {
        object stripe = _stripes[keyHash & _mask];
        bool taken = false;
        Monitor.Enter(stripe, ref taken);
        return new Scope(stripe, taken);
    }

    public Scope EnterScope(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return EnterScope(_stringComparer.GetHashCode(key));
    }

    /// <summary>
    /// Acquires all distinct stripes referenced by <paramref name="keyHashes"/> in strictly
    /// ascending stripe index order to guarantee freedom from lock-order deadlocks.
    /// </summary>
    public MultiScope EnterScopes(ReadOnlySpan<int> keyHashes)
    {
        if (keyHashes.IsEmpty)
        {
            return default;
        }

        int[] indices = new int[keyHashes.Length];
        for (int i = 0; i < keyHashes.Length; i++)
        {
            indices[i] = keyHashes[i] & _mask;
        }

        Array.Sort(indices);

        int uniqueCount = 0;
        for (int i = 0; i < indices.Length; i++)
        {
            if (uniqueCount == 0 || indices[i] != indices[uniqueCount - 1])
            {
                indices[uniqueCount++] = indices[i];
            }
        }

        var acquired = new object[uniqueCount];
        int acquiredCount = 0;
        try
        {
            for (int i = 0; i < uniqueCount; i++)
            {
                object stripe = _stripes[indices[i]];
                Monitor.Enter(stripe);
                acquired[acquiredCount++] = stripe;
            }

            return new MultiScope(acquired, acquiredCount);
        }
        catch
        {
            for (int i = acquiredCount - 1; i >= 0; i--)
            {
                Monitor.Exit(acquired[i]);
            }

            throw;
        }
    }

    public readonly struct Scope : IDisposable
    {
        private readonly object? _stripe;
        private readonly bool _taken;

        internal Scope(object stripe, bool taken)
        {
            _stripe = stripe;
            _taken = taken;
        }

        public void Dispose()
        {
            if (_taken && _stripe != null)
            {
                Monitor.Exit(_stripe);
            }
        }
    }

    public readonly struct MultiScope : IDisposable
    {
        private readonly object[]? _stripes;
        private readonly int _count;

        internal MultiScope(object[] stripes, int count)
        {
            _stripes = stripes;
            _count = count;
        }

        public void Dispose()
        {
            if (_stripes == null)
            {
                return;
            }

            for (int i = _count - 1; i >= 0; i--)
            {
                Monitor.Exit(_stripes[i]);
            }
        }
    }
}

/// <summary>
/// Thread-safe partitioned cache backed by independent striped shards with O(1) per-shard LRU eviction.
/// Pass a non-positive <c>maxTotalCapacity</c> to leave capacity unbounded.
/// </summary>
public sealed class PartitionedConcurrentCache<TKey, TValue> where TKey : notnull
{
    public const int DefaultShardCount = StripedLock.DefaultStripeCount;

    private readonly struct CacheEntry
    {
        public readonly TKey Key;
        public readonly TValue Value;

        public CacheEntry(TKey key, TValue value)
        {
            Key = key;
            Value = value;
        }
    }

    private sealed class Shard
    {
        public readonly object Gate = new();
        public readonly Dictionary<TKey, LinkedListNode<CacheEntry>> Map;
        public readonly LinkedList<CacheEntry> LruOrder = new();

        public Shard(IEqualityComparer<TKey> comparer)
        {
            Map = new Dictionary<TKey, LinkedListNode<CacheEntry>>(comparer);
        }
    }

    private readonly Shard[] _shards;
    private readonly int _mask;
    private readonly int _maxCapacityPerShard;
    private readonly IEqualityComparer<TKey> _comparer;
    private readonly Action<TValue>? _onEvicted;
    private int _totalCount;

    public PartitionedConcurrentCache(
        int maxTotalCapacity = 0,
        int shardCount = DefaultShardCount,
        IEqualityComparer<TKey>? comparer = null,
        Action<TValue>? onEvicted = null)
    {
        if (shardCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(shardCount), shardCount, "Shard count must be positive.");
        }

        int rounded = (int)BitOperations.RoundUpToPowerOf2((uint)shardCount);
        if (rounded <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(shardCount), shardCount, "Shard count exceeds supported power-of-two range.");
        }

        _comparer = comparer ?? EqualityComparer<TKey>.Default;
        _onEvicted = onEvicted;
        _mask = rounded - 1;
        _maxCapacityPerShard = maxTotalCapacity > 0
            ? (int)Math.Max(1L, ((long)maxTotalCapacity + rounded - 1L) / rounded)
            : 0;

        _shards = new Shard[rounded];
        for (int i = 0; i < rounded; i++)
        {
            _shards[i] = new Shard(_comparer);
        }
    }

    public int ShardCount => _shards.Length;
    public int Count => Volatile.Read(ref _totalCount);

    public bool TryGetValue(TKey key, out TValue value)
    {
        var shard = GetShard(key);
        lock (shard.Gate)
        {
            if (shard.Map.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(shard.LruOrder.First, node))
                {
                    shard.LruOrder.Remove(node);
                    shard.LruOrder.AddFirst(node);
                }

                value = node.Value.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public TValue GetOrAdd(TKey key, Func<TKey, TValue> valueFactory)
    {
        ArgumentNullException.ThrowIfNull(valueFactory);

        if (TryGetValue(key, out var existing))
        {
            return existing;
        }

        TValue created = valueFactory(key);
        List<TValue>? evicted = null;
        TValue winner;
        bool discardCreated = false;

        var shard = GetShard(key);
        lock (shard.Gate)
        {
            if (shard.Map.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(shard.LruOrder.First, node))
                {
                    shard.LruOrder.Remove(node);
                    shard.LruOrder.AddFirst(node);
                }

                winner = node.Value.Value;
                discardCreated = true;
            }
            else
            {
                var inserted = shard.LruOrder.AddFirst(new CacheEntry(key, created));
                shard.Map[key] = inserted;
                Interlocked.Increment(ref _totalCount);
                evicted = EvictOverflowLocked(shard, _maxCapacityPerShard, enforceLimit: _maxCapacityPerShard > 0);
                winner = created;
            }
        }

        if (discardCreated && _onEvicted != null)
        {
            _onEvicted(created);
        }

        NotifyEvicted(evicted);
        return winner;
    }

    public void Set(TKey key, TValue value)
    {
        List<TValue>? evicted = null;
        var shard = GetShard(key);
        lock (shard.Gate)
        {
            if (shard.Map.TryGetValue(key, out var node))
            {
                TValue previous = node.Value.Value;
                node.Value = new CacheEntry(key, value);
                if (!ReferenceEquals(shard.LruOrder.First, node))
                {
                    shard.LruOrder.Remove(node);
                    shard.LruOrder.AddFirst(node);
                }

                if (_onEvicted != null && !EqualityComparer<TValue>.Default.Equals(previous, value))
                {
                    evicted = new List<TValue>(1) { previous };
                }
            }
            else
            {
                var inserted = shard.LruOrder.AddFirst(new CacheEntry(key, value));
                shard.Map[key] = inserted;
                Interlocked.Increment(ref _totalCount);
                evicted = EvictOverflowLocked(shard, _maxCapacityPerShard, enforceLimit: _maxCapacityPerShard > 0);
            }
        }

        NotifyEvicted(evicted);
    }

    public bool Remove(TKey key) => Remove(key, out _);

    public bool Remove(TKey key, out TValue value)
    {
        var shard = GetShard(key);
        lock (shard.Gate)
        {
            if (shard.Map.Remove(key, out var node))
            {
                shard.LruOrder.Remove(node);
                Interlocked.Decrement(ref _totalCount);
                value = node.Value.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public void Clear()
    {
        List<TValue>? evicted = _onEvicted != null ? new List<TValue>() : null;
        for (int i = 0; i < _shards.Length; i++)
        {
            var shard = _shards[i];
            lock (shard.Gate)
            {
                int removed = shard.Map.Count;
                if (removed == 0)
                {
                    continue;
                }

                if (evicted != null)
                {
                    foreach (var entry in shard.LruOrder)
                    {
                        evicted.Add(entry.Value);
                    }
                }

                shard.Map.Clear();
                shard.LruOrder.Clear();
                Interlocked.Add(ref _totalCount, -removed);
            }
        }

        NotifyEvicted(evicted);
    }

    public int TrimToCapacity(int maxEntries)
    {
        if (maxEntries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "Target capacity cannot be negative.");
        }

        if (maxEntries == 0)
        {
            int previous = Count;
            Clear();
            return previous;
        }

        int perShardTarget = Math.Max(0, maxEntries / _shards.Length);
        int remainder = maxEntries % _shards.Length;
        int totalRemoved = 0;
        List<TValue>? evicted = null;

        for (int i = 0; i < _shards.Length; i++)
        {
            int target = perShardTarget + (i < remainder ? 1 : 0);
            var shard = _shards[i];
            lock (shard.Gate)
            {
                var shardEvicted = EvictOverflowLocked(shard, target, enforceLimit: true);
                if (shardEvicted != null)
                {
                    totalRemoved += shardEvicted.Count;
                    if (_onEvicted != null)
                    {
                        evicted ??= new List<TValue>();
                        evicted.AddRange(shardEvicted);
                    }
                }
            }
        }

        NotifyEvicted(evicted);
        return totalRemoved;
    }

    private Shard GetShard(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _shards[_comparer.GetHashCode(key) & _mask];
    }

    private List<TValue>? EvictOverflowLocked(Shard shard, int maxEntries, bool enforceLimit)
    {
        if (!enforceLimit)
        {
            return null;
        }

        if (shard.Map.Count <= maxEntries)
        {
            return null;
        }

        List<TValue>? evicted = null;
        while (shard.Map.Count > maxEntries && shard.LruOrder.Last != null)
        {
            var last = shard.LruOrder.Last;
            shard.LruOrder.RemoveLast();
            shard.Map.Remove(last.Value.Key);
            Interlocked.Decrement(ref _totalCount);
            if (_onEvicted != null)
            {
                evicted ??= new List<TValue>();
                evicted.Add(last.Value.Value);
            }
        }

        return evicted;
    }

    private void NotifyEvicted(List<TValue>? evicted)
    {
        if (evicted == null || _onEvicted == null)
        {
            return;
        }

        for (int i = 0; i < evicted.Count; i++)
        {
            _onEvicted(evicted[i]);
        }
    }
}
