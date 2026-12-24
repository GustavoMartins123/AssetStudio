#nullable enable

using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AssetStudio.Indexing.Graph;

public sealed class CompactNodeIdTable
{
    private const int MinBucketCapacity = 16;
    private const int MaxPowerOfTwoBuckets = 1 << 30;

    private int[] _buckets;
    private int[] _next;
    private int[] _scopeIds;
    private long[] _pathIds;
    private int _count;

    public CompactNodeIdTable(int initialCapacity = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);

        if (initialCapacity == 0)
        {
            _buckets = Array.Empty<int>();
            _next = Array.Empty<int>();
            _scopeIds = Array.Empty<int>();
            _pathIds = Array.Empty<long>();
            return;
        }

        int bucketCapacity = ComputeBucketCapacity(initialCapacity);
        _buckets = new int[bucketCapacity];
        _next = new int[initialCapacity];
        _scopeIds = new int[initialCapacity];
        _pathIds = new long[initialCapacity];
    }

    private CompactNodeIdTable(int[] scopeIds, long[] pathIds, bool validateUnique)
    {
        int count = scopeIds.Length;
        _scopeIds = scopeIds;
        _pathIds = pathIds;
        _count = count;

        if (count == 0)
        {
            _buckets = Array.Empty<int>();
            _next = Array.Empty<int>();
            return;
        }

        int bucketCapacity = ComputeBucketCapacity(count);
        int[] buckets = new int[bucketCapacity];
        int[] next = new int[count];
        int mask = bucketCapacity - 1;

        for (int i = 0; i < count; i++)
        {
            int scopeId = scopeIds[i];
            long pathId = pathIds[i];
            int bucketIndex = (int)(ComputeHash(scopeId, pathId) & (uint)mask);

            if (validateUnique)
            {
                for (int existing = buckets[bucketIndex]; existing != 0; existing = next[existing - 1])
                {
                    int entryIndex = existing - 1;
                    if (scopeIds[entryIndex] == scopeId && pathIds[entryIndex] == pathId)
                    {
                        throw new ArgumentException(
                            $"Duplicate node key ({scopeId}, {pathId}) at index {i}.");
                    }
                }
            }

            next[i] = buckets[bucketIndex];
            buckets[bucketIndex] = i + 1;
        }

        _buckets = buckets;
        _next = next;
    }

    public int Count => _count;

    internal ReadOnlySpan<int> RawScopeIds => _scopeIds.AsSpan(0, _count);

    internal ReadOnlySpan<long> RawPathIds => _pathIds.AsSpan(0, _count);

    public int GetOrAdd(int scopeId, long pathId)
    {
        uint hash = ComputeHash(scopeId, pathId);
        if (_buckets.Length > 0)
        {
            int bucketIndex = (int)(hash & (uint)(_buckets.Length - 1));
            for (int cursor = _buckets[bucketIndex]; cursor != 0; cursor = _next[cursor - 1])
            {
                int entryIndex = cursor - 1;
                if (_scopeIds[entryIndex] == scopeId && _pathIds[entryIndex] == pathId)
                {
                    return entryIndex;
                }
            }
        }

        EnsureCapacityForOneMore();

        int nodeId = _count++;
        _scopeIds[nodeId] = scopeId;
        _pathIds[nodeId] = pathId;

        int targetBucket = (int)(hash & (uint)(_buckets.Length - 1));
        _next[nodeId] = _buckets[targetBucket];
        _buckets[targetBucket] = nodeId + 1;
        return nodeId;
    }

    public bool TryGetNodeId(int scopeId, long pathId, out int nodeId)
    {
        if (_buckets.Length == 0)
        {
            nodeId = -1;
            return false;
        }

        int bucketIndex = (int)(ComputeHash(scopeId, pathId) & (uint)(_buckets.Length - 1));
        for (int cursor = _buckets[bucketIndex]; cursor != 0; cursor = _next[cursor - 1])
        {
            int entryIndex = cursor - 1;
            if (_scopeIds[entryIndex] == scopeId && _pathIds[entryIndex] == pathId)
            {
                nodeId = entryIndex;
                return true;
            }
        }

        nodeId = -1;
        return false;
    }

    public (int ScopeId, long PathId) GetKey(int nodeId)
    {
        if ((uint)nodeId >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "Node ID is outside the table bounds.");
        }

        return (_scopeIds[nodeId], _pathIds[nodeId]);
    }

    public int GetScopeId(int nodeId)
    {
        if ((uint)nodeId >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "Node ID is outside the table bounds.");
        }

        return _scopeIds[nodeId];
    }

    public long GetPathId(int nodeId)
    {
        if ((uint)nodeId >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "Node ID is outside the table bounds.");
        }

        return _pathIds[nodeId];
    }

    public int[] CopyScopeIds() => _count == 0 ? Array.Empty<int>() : _scopeIds.AsSpan(0, _count).ToArray();

    public long[] CopyPathIds() => _count == 0 ? Array.Empty<long>() : _pathIds.AsSpan(0, _count).ToArray();

    public void TrimExcess()
    {
        if (_count == 0)
        {
            _buckets = Array.Empty<int>();
            _next = Array.Empty<int>();
            _scopeIds = Array.Empty<int>();
            _pathIds = Array.Empty<long>();
            return;
        }

        if (_scopeIds.Length > _count)
        {
            Array.Resize(ref _scopeIds, _count);
            Array.Resize(ref _pathIds, _count);
            Array.Resize(ref _next, _count);
        }

        int desiredBuckets = ComputeBucketCapacity(_count);
        if (desiredBuckets < _buckets.Length)
        {
            Rehash(desiredBuckets);
        }
    }

    public static CompactNodeIdTable FromArrays(int[] scopeIds, long[] pathIds)
    {
        ArgumentNullException.ThrowIfNull(scopeIds);
        ArgumentNullException.ThrowIfNull(pathIds);
        if (scopeIds.Length != pathIds.Length)
        {
            throw new ArgumentException("Scope ID and path ID arrays must have identical lengths.");
        }

        if (scopeIds.Length == 0)
        {
            return new CompactNodeIdTable();
        }

        int[] scopeCopy = new int[scopeIds.Length];
        long[] pathCopy = new long[pathIds.Length];
        Array.Copy(scopeIds, scopeCopy, scopeIds.Length);
        Array.Copy(pathIds, pathCopy, pathIds.Length);
        return new CompactNodeIdTable(scopeCopy, pathCopy, validateUnique: true);
    }

    internal static CompactNodeIdTable FromOwnedArrays(int[] scopeIds, long[] pathIds)
    {
        if (scopeIds.Length != pathIds.Length)
        {
            throw new ArgumentException("Scope ID and path ID arrays must have identical lengths.");
        }

        return new CompactNodeIdTable(scopeIds, pathIds, validateUnique: true);
    }

    private void EnsureCapacityForOneMore()
    {
        if (_count >= Array.MaxLength)
        {
            throw new InvalidOperationException($"Node table cannot exceed {Array.MaxLength} entries.");
        }

        int needed = _count + 1;
        if (needed > _scopeIds.Length)
        {
            long doubled = (long)_scopeIds.Length * 2;
            if (doubled < MinBucketCapacity)
            {
                doubled = MinBucketCapacity;
            }

            long target = doubled > needed ? doubled : needed;
            if (target > Array.MaxLength)
            {
                target = Array.MaxLength;
            }

            int newCapacity = (int)target;
            Array.Resize(ref _scopeIds, newCapacity);
            Array.Resize(ref _pathIds, newCapacity);
            Array.Resize(ref _next, newCapacity);
        }

        if (_buckets.Length == 0)
        {
            Rehash(ComputeBucketCapacity(needed));
            return;
        }

        if (_buckets.Length < MaxPowerOfTwoBuckets && (long)needed * 10 > (long)_buckets.Length * 7)
        {
            int nextBucketCount = (int)Math.Min((long)_buckets.Length * 2, MaxPowerOfTwoBuckets);
            Rehash(nextBucketCount);
        }
    }

    private void Rehash(int newBucketCount)
    {
        int[] buckets = new int[newBucketCount];
        int mask = newBucketCount - 1;
        for (int i = 0; i < _count; i++)
        {
            int bucketIndex = (int)(ComputeHash(_scopeIds[i], _pathIds[i]) & (uint)mask);
            _next[i] = buckets[bucketIndex];
            buckets[bucketIndex] = i + 1;
        }

        _buckets = buckets;
    }

    private static int ComputeBucketCapacity(int entryCount)
    {
        long target = (((long)entryCount * 10) + 6) / 7;
        if (target < MinBucketCapacity)
        {
            return MinBucketCapacity;
        }

        if (target >= MaxPowerOfTwoBuckets)
        {
            return MaxPowerOfTwoBuckets;
        }

        uint rounded = BitOperations.RoundUpToPowerOf2((uint)target);
        return rounded > MaxPowerOfTwoBuckets ? MaxPowerOfTwoBuckets : (int)rounded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ComputeHash(int scopeId, long pathId)
    {
        ulong x = (ulong)pathId ^ ((ulong)(uint)scopeId * 0x9E3779B97F4A7C15UL);
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        x ^= x >> 31;
        return (uint)(x ^ (x >> 32));
    }
}
