#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Ref-counted lease over a resident decoded thumbnail bitmap held inside <see cref="ThumbnailResidencyPool"/>.
/// Disposing the lease decrements the entry's reference count without immediately destroying the bitmap,
/// allowing grace LRU retention across brief scroll oscillations.
/// </summary>
public sealed class ThumbnailBitmapLease : IDisposable
{
    private ThumbnailResidencyPool? _pool;
    private object? _entryToken;
    private int _disposed;

    internal ThumbnailBitmapLease(
        ThumbnailResidencyPool pool,
        object entryToken,
        ThumbnailCacheKey key,
        object bitmap,
        long estimatedResidentBytes)
    {
        _pool = pool;
        _entryToken = entryToken;
        Key = key;
        Bitmap = bitmap;
        EstimatedResidentBytes = estimatedResidentBytes;
    }

    public ThumbnailCacheKey Key { get; }
    public object? Bitmap { get; }
    public long EstimatedResidentBytes { get; }
    public bool IsValid => Bitmap != null && Volatile.Read(ref _disposed) == 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var pool = Interlocked.Exchange(ref _pool, null);
        var entryToken = Interlocked.Exchange(ref _entryToken, null);
        if (pool != null && entryToken != null)
        {
            pool.ReleaseEntry(entryToken);
        }
    }
}

/// <summary>
/// Pure-MVVM, ref-counted residency pool for decoded and GPU-backed thumbnail bitmap handles.
/// Protects actively visible pinned entries during LRU overflow and memory pressure trimming,
/// and coalesces evicted bitmap disposal into batched callbacks.
/// </summary>
public sealed class ThumbnailResidencyPool : IDisposable
{
    public const long DefaultMaxResidentBytes = 64L * 1024L * 1024L;
    public const int DefaultDisposalBatchThreshold = 16;
    private const int CoalesceFlushDelayMs = 50;

    private sealed class PoolEntry : IDisposable
    {
        public readonly long EntryId;
        public readonly ThumbnailCacheKey Key;
        public readonly string KeyHash;
        public readonly object Bitmap;
        public long EstimatedResidentBytes;
        public int RefCount;
        public bool Removed;
        public bool Disposed;
        public LinkedListNode<PoolEntry>? LruNode;
        public TrackedResourceHandle? LedgerHandle;
        public ResourcePinLease? LedgerPin;

        public PoolEntry(
            long entryId,
            ThumbnailCacheKey key,
            string keyHash,
            object bitmap,
            long estimatedResidentBytes)
        {
            EntryId = entryId;
            Key = key;
            KeyHash = keyHash;
            Bitmap = bitmap;
            EstimatedResidentBytes = Math.Max(0L, estimatedResidentBytes);
        }

        public void ReleaseLedgerPin()
        {
            var pin = LedgerPin;
            LedgerPin = null;
            pin?.Dispose();
        }

        public void ResetLedgerHandle()
        {
            ReleaseLedgerPin();
            var handle = LedgerHandle;
            LedgerHandle = null;
            handle?.Dispose();
        }

        public void Dispose()
        {
            ResetLedgerHandle();
            Disposed = true;
        }
    }

    private readonly object _gate = new();
    private readonly Action<IReadOnlyList<object>>? _disposeBatch;
    private readonly string _ledgerScope;
    private readonly int _disposalBatchThreshold;
    private readonly bool _isUnifiedMemory;

    private readonly Dictionary<ThumbnailCacheKey, PoolEntry> _entries = new();
    private readonly LinkedList<PoolEntry> _lru = new();
    private readonly Dictionary<string, HashSet<ThumbnailCacheKey>> _keysByAssetId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<ThumbnailCacheKey>> _keysBySourceFile = new(StringComparer.Ordinal);
    private readonly HashSet<PoolEntry> _detachedEntries = new();
    private readonly List<object> _pendingDisposal = new();
    private readonly Timer _flushTimer;

    private ConsolidatedMemoryLedger? _ledger;
    private long _maxResidentBytes;
    private long _residentBytes;
    private int _pinnedCount;
    private long _totalActiveLeases;
    private long _nextEntryId;
    private int _flushTimerArmed;

    private long _hitCount;
    private long _missCount;
    private long _evictionCount;
    private int _disposed;

    public ThumbnailResidencyPool(
        Action<IReadOnlyList<object>>? disposeBatch = null,
        long maxResidentBytes = DefaultMaxResidentBytes,
        ConsolidatedMemoryLedger? ledger = null,
        MemoryBudgetTracker? budgetTracker = null,
        string ledgerScope = "ThumbnailResidencyPool",
        int disposalBatchThreshold = DefaultDisposalBatchThreshold,
        bool isUnifiedMemory = false)
    {
        _disposeBatch = disposeBatch;
        _ledgerScope = string.IsNullOrWhiteSpace(ledgerScope) ? "ThumbnailResidencyPool" : ledgerScope;
        _disposalBatchThreshold = Math.Max(1, disposalBatchThreshold);
        _isUnifiedMemory = isUnifiedMemory;
        _ledger = ledger;

        if (maxResidentBytes > 0)
        {
            _maxResidentBytes = maxResidentBytes;
        }
        else if (budgetTracker != null)
        {
            long catBudget = budgetTracker.Policy.GetCategoryBudgetBytes(MemoryBudgetCategory.Thumbnails);
            _maxResidentBytes = catBudget > 0 ? Math.Max(1L, catBudget / 2L) : DefaultMaxResidentBytes;
        }
        else
        {
            _maxResidentBytes = 0L;
        }

        _flushTimer = new Timer(OnFlushTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
    }

    public int ResidentCount
    {
        get { lock (_gate) { return _entries.Count; } }
    }

    public int PinnedCount
    {
        get { lock (_gate) { return _pinnedCount; } }
    }

    public long TotalActiveLeases
    {
        get { lock (_gate) { return _totalActiveLeases; } }
    }

    public long ResidentBytes
    {
        get { lock (_gate) { return _residentBytes; } }
    }

    public long MaxResidentBytes
    {
        get { lock (_gate) { return _maxResidentBytes; } }
    }

    public int PendingDisposalCount
    {
        get { lock (_gate) { return _pendingDisposal.Count; } }
    }

    public int DetachedCount
    {
        get { lock (_gate) { return _detachedEntries.Count; } }
    }

    public long HitCount => Volatile.Read(ref _hitCount);
    public long MissCount => Volatile.Read(ref _missCount);
    public long EvictionCount => Volatile.Read(ref _evictionCount);
    public bool IsUnifiedMemory => _isUnifiedMemory;

    public long EstimateEntryBytes(int width, int height) =>
        EstimateResidentBytes(width, height, _isUnifiedMemory);

    public static long EstimateResidentBytes(int width, int height) =>
        EstimateResidentBytes(width, height, isUnifiedMemory: false);

    public static long EstimateResidentBytes(int width, int height, bool isUnifiedMemory)
    {
        if (width <= 0 || height <= 0)
        {
            return 0L;
        }

        long pixelBytes = SaturatingMultiply(width, height);
        pixelBytes = SaturatingMultiply(pixelBytes, 4L);
        return isUnifiedMemory ? pixelBytes : SaturatingMultiply(pixelBytes, 2L);
    }

    public void AttachLedger(ConsolidatedMemoryLedger? ledger)
    {
        lock (_gate)
        {
            if (_disposed != 0 || ReferenceEquals(_ledger, ledger))
            {
                return;
            }

            foreach (var entry in _entries.Values)
            {
                RebindLedgerEntryLocked(entry, ledger);
            }

            foreach (var detached in _detachedEntries)
            {
                RebindLedgerEntryLocked(detached, ledger);
            }

            _ledger = ledger;
        }
    }

    public void SetMaxResidentBytes(long maxResidentBytes)
    {
        List<object>? immediateBatch = null;
        int evicted = 0;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _maxResidentBytes = Math.Max(0L, maxResidentBytes);
            if (_maxResidentBytes > 0L && _residentBytes > _maxResidentBytes)
            {
                (evicted, _) = TrimToBudgetLocked(_maxResidentBytes);
                if (_pendingDisposal.Count > 0)
                {
                    immediateBatch = DrainPendingDisposalLocked();
                }
            }
        }

        if (evicted > 0)
        {
            Interlocked.Add(ref _evictionCount, evicted);
        }

        DispatchDisposeBatch(immediateBatch);
    }

    public bool TryAcquire(ThumbnailCacheKey key, out object? bitmap)
    {
        lock (_gate)
        {
            if (_disposed != 0 || !_entries.TryGetValue(key, out var entry))
            {
                bitmap = null;
                Interlocked.Increment(ref _missCount);
                return false;
            }

            IncrementRefCountLocked(entry);
            MoveToMruLocked(entry);
            bitmap = entry.Bitmap;
            Interlocked.Increment(ref _hitCount);
            return true;
        }
    }

    public bool TryAcquireLease(ThumbnailCacheKey key, out ThumbnailBitmapLease? lease)
    {
        lease = TryAcquireLease(key);
        return lease != null;
    }

    public ThumbnailBitmapLease? TryAcquireLease(ThumbnailCacheKey key)
    {
        lock (_gate)
        {
            if (_disposed != 0 || !_entries.TryGetValue(key, out var entry))
            {
                Interlocked.Increment(ref _missCount);
                return null;
            }

            IncrementRefCountLocked(entry);
            MoveToMruLocked(entry);
            Interlocked.Increment(ref _hitCount);
            return new ThumbnailBitmapLease(this, entry, entry.Key, entry.Bitmap, entry.EstimatedResidentBytes);
        }
    }

    public bool TryPeek(ThumbnailCacheKey key, out object? bitmap)
    {
        lock (_gate)
        {
            if (_disposed != 0 || !_entries.TryGetValue(key, out var entry))
            {
                bitmap = null;
                return false;
            }

            bitmap = entry.Bitmap;
            return true;
        }
    }

    public void Release(ThumbnailCacheKey key)
    {
        List<object>? batch = null;
        bool armTimer = false;
        lock (_gate)
        {
            if (_disposed != 0 || !_entries.TryGetValue(key, out var entry))
            {
                return;
            }

            DecrementRefCountLocked(entry, ref batch, ref armTimer);
        }

        if (armTimer)
        {
            ArmFlushTimer();
        }

        DispatchDisposeBatch(batch);
    }

    internal void ReleaseEntry(object entryToken)
    {
        if (entryToken is not PoolEntry entry)
        {
            return;
        }

        List<object>? batch = null;
        bool armTimer = false;
        lock (_gate)
        {
            if (_disposed != 0 || entry.Disposed)
            {
                return;
            }

            DecrementRefCountLocked(entry, ref batch, ref armTimer);
        }

        if (armTimer)
        {
            ArmFlushTimer();
        }

        DispatchDisposeBatch(batch);
    }

    public object? StoreAndAcquire(ThumbnailCacheKey key, object bitmap, long estimatedResidentBytes)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var result = StoreAndAcquireCore(key, bitmap, estimatedResidentBytes, createLease: false);
        return result.Bitmap;
    }

    public ThumbnailBitmapLease? StoreAndAcquireLease(ThumbnailCacheKey key, object bitmap, long estimatedResidentBytes)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var result = StoreAndAcquireCore(key, bitmap, estimatedResidentBytes, createLease: true);
        return result.Lease;
    }

    private (object? Bitmap, ThumbnailBitmapLease? Lease) StoreAndAcquireCore(
        ThumbnailCacheKey key,
        object bitmap,
        long estimatedResidentBytes,
        bool createLease)
    {
        long normalizedBytes = Math.Max(0L, estimatedResidentBytes);
        List<object>? immediateBatch = null;
        bool armTimer = false;
        int evicted = 0;
        object? resultBitmap;
        ThumbnailBitmapLease? resultLease = null;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                immediateBatch = new List<object>(1) { bitmap };
                resultBitmap = null;
                resultLease = null;
            }
            else
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    if (ReferenceEquals(existing.Bitmap, bitmap))
                    {
                        if (normalizedBytes > existing.EstimatedResidentBytes)
                        {
                            long delta = normalizedBytes - existing.EstimatedResidentBytes;
                            existing.EstimatedResidentBytes = normalizedBytes;
                            _residentBytes = SaturatingAdd(_residentBytes, delta);
                            existing.LedgerHandle?.UpdateBytes(normalizedBytes);
                        }

                        IncrementRefCountLocked(existing);
                        MoveToMruLocked(existing);
                        resultBitmap = existing.Bitmap;
                        if (createLease)
                        {
                            resultLease = new ThumbnailBitmapLease(this, existing, existing.Key, existing.Bitmap, existing.EstimatedResidentBytes);
                        }
                    }
                    else
                    {
                        RemoveEntryFromActiveMapsLocked(existing);
                        if (existing.RefCount <= 0)
                        {
                            FinalizeAndQueueDisposalLocked(existing);
                        }
                        else
                        {
                            _detachedEntries.Add(existing);
                        }

                        var replacement = InsertNewEntryAndAcquireLocked(key, bitmap, normalizedBytes);
                        resultBitmap = replacement.Bitmap;
                        if (createLease)
                        {
                            resultLease = new ThumbnailBitmapLease(this, replacement, replacement.Key, replacement.Bitmap, replacement.EstimatedResidentBytes);
                        }
                    }
                }
                else
                {
                    var added = InsertNewEntryAndAcquireLocked(key, bitmap, normalizedBytes);
                    resultBitmap = added.Bitmap;
                    if (createLease)
                    {
                        resultLease = new ThumbnailBitmapLease(this, added, added.Key, added.Bitmap, added.EstimatedResidentBytes);
                    }
                }

                if (_maxResidentBytes > 0L && _residentBytes > _maxResidentBytes)
                {
                    (evicted, _) = TrimToBudgetLocked(_maxResidentBytes);
                }

                if (_pendingDisposal.Count >= _disposalBatchThreshold)
                {
                    immediateBatch = DrainPendingDisposalLocked();
                }
                else if (_pendingDisposal.Count > 0)
                {
                    armTimer = true;
                }
            }
        }

        if (evicted > 0)
        {
            Interlocked.Add(ref _evictionCount, evicted);
        }

        if (armTimer)
        {
            ArmFlushTimer();
        }

        DispatchDisposeBatch(immediateBatch);
        return (resultBitmap, resultLease);
    }

    public int TrimToBudget(long targetBytes) => TrimToBudgetDetailed(targetBytes).EvictedCount;

    public (int EvictedCount, long ReclaimedBytes, int SkippedPinnedCount) TrimToBudgetDetailed(long targetBytes)
    {
        long clampedTarget = Math.Max(0L, targetBytes);
        int evicted;
        long reclaimedBytes;
        int skippedPinned;
        List<object>? batch = null;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return (0, 0L, 0);
            }

            (evicted, reclaimedBytes) = TrimToBudgetLocked(clampedTarget);
            skippedPinned = _pinnedCount;
            if (_pendingDisposal.Count > 0)
            {
                batch = DrainPendingDisposalLocked();
            }
        }

        if (evicted > 0)
        {
            Interlocked.Add(ref _evictionCount, evicted);
        }

        DispatchDisposeBatch(batch);
        return (evicted, reclaimedBytes, skippedPinned);
    }

    public int TrimOffViewport(double retentionFactor) => TrimOffViewportDetailed(retentionFactor).EvictedCount;

    public (int EvictedCount, long ReclaimedBytes, int SkippedPinnedCount) TrimOffViewportDetailed(double retentionFactor)
    {
        if (!double.IsFinite(retentionFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(retentionFactor), retentionFactor, "Retention factor must be finite.");
        }

        double clamped = Math.Clamp(retentionFactor, 0.0, 1.0);
        int evicted = 0;
        long reclaimedBytes = 0L;
        int skippedPinned;
        List<object>? batch = null;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return (0, 0L, 0);
            }

            skippedPinned = _pinnedCount;
            if (clamped >= 1.0)
            {
                return (0, 0L, skippedPinned);
            }

            int unreferencedCount = Math.Max(0, _entries.Count - _pinnedCount);
            int targetUnreferenced = clamped <= 0.0 ? 0 : (int)Math.Floor(unreferencedCount * clamped);
            int toEvict = Math.Max(0, unreferencedCount - targetUnreferenced);

            var node = _lru.Last;
            while (node != null && evicted < toEvict)
            {
                var prev = node.Previous;
                var entry = node.Value;
                if (entry.RefCount == 0)
                {
                    RemoveEntryFromActiveMapsLocked(entry);
                    reclaimedBytes = SaturatingAdd(reclaimedBytes, entry.EstimatedResidentBytes);
                    FinalizeAndQueueDisposalLocked(entry);
                    evicted++;
                }

                node = prev;
            }

            if (_pendingDisposal.Count > 0)
            {
                batch = DrainPendingDisposalLocked();
            }
        }

        if (evicted > 0)
        {
            Interlocked.Add(ref _evictionCount, evicted);
        }

        DispatchDisposeBatch(batch);
        return (evicted, reclaimedBytes, skippedPinned);
    }

    public int InvalidateByKey(ThumbnailCacheKey key)
    {
        int removed = 0;
        List<object>? batch = null;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return 0;
            }

            if (_entries.TryGetValue(key, out var entry))
            {
                RemoveEntryFromActiveMapsLocked(entry);
                if (entry.RefCount <= 0)
                {
                    FinalizeAndQueueDisposalLocked(entry);
                }
                else
                {
                    _detachedEntries.Add(entry);
                }

                removed = 1;
            }

            if (_pendingDisposal.Count > 0)
            {
                batch = DrainPendingDisposalLocked();
            }
        }

        if (removed > 0)
        {
            Interlocked.Add(ref _evictionCount, removed);
        }

        DispatchDisposeBatch(batch);
        return removed;
    }

    public int InvalidateByAsset(string assetUniqueId)
    {
        if (string.IsNullOrEmpty(assetUniqueId))
        {
            return 0;
        }

        return InvalidateFromIndex(assetUniqueId, bySourceFile: false);
    }

    public int InvalidateByAssets(IEnumerable<string> assetUniqueIds)
    {
        ArgumentNullException.ThrowIfNull(assetUniqueIds);
        int totalRemoved = 0;
        List<object>? batch = null;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return 0;
            }

            foreach (var assetId in assetUniqueIds)
            {
                if (!string.IsNullOrEmpty(assetId))
                {
                    totalRemoved += RemoveByIndexLocked(assetId, bySourceFile: false);
                }
            }

            if (_pendingDisposal.Count > 0)
            {
                batch = DrainPendingDisposalLocked();
            }
        }

        if (totalRemoved > 0)
        {
            Interlocked.Add(ref _evictionCount, totalRemoved);
        }

        DispatchDisposeBatch(batch);
        return totalRemoved;
    }

    public int InvalidateBySourceFile(string sourceFileKey)
    {
        if (string.IsNullOrEmpty(sourceFileKey))
        {
            return 0;
        }

        return InvalidateFromIndex(sourceFileKey, bySourceFile: true);
    }

    public int ClearAll()
    {
        int cleared = 0;
        List<object>? batch = null;

        lock (_gate)
        {
            cleared = ClearAllLocked(out batch);
        }

        if (cleared > 0)
        {
            Interlocked.Add(ref _evictionCount, cleared);
        }

        DispatchDisposeBatch(batch);
        return cleared;
    }

    public void FlushPendingDisposals()
    {
        List<object>? batch;
        lock (_gate)
        {
            batch = DrainPendingDisposalLocked();
        }

        DispatchDisposeBatch(batch);
    }

    public void Dispose()
    {
        List<object>? batch = null;
        int cleared = 0;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            cleared = ClearAllLocked(out batch);
        }

        _flushTimer.Dispose();

        if (cleared > 0)
        {
            Interlocked.Add(ref _evictionCount, cleared);
        }

        DispatchDisposeBatch(batch);
    }

    private int InvalidateFromIndex(string key, bool bySourceFile)
    {
        int removed;
        List<object>? batch = null;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return 0;
            }

            removed = RemoveByIndexLocked(key, bySourceFile);
            if (_pendingDisposal.Count > 0)
            {
                batch = DrainPendingDisposalLocked();
            }
        }

        if (removed > 0)
        {
            Interlocked.Add(ref _evictionCount, removed);
        }

        DispatchDisposeBatch(batch);
        return removed;
    }

    private int RemoveByIndexLocked(string indexKey, bool bySourceFile)
    {
        var index = bySourceFile ? _keysBySourceFile : _keysByAssetId;
        if (!index.TryGetValue(indexKey, out var keySet) || keySet.Count == 0)
        {
            return 0;
        }

        var keys = new List<ThumbnailCacheKey>(keySet);
        int removed = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            if (_entries.TryGetValue(keys[i], out var entry))
            {
                RemoveEntryFromActiveMapsLocked(entry);
                if (entry.RefCount <= 0)
                {
                    FinalizeAndQueueDisposalLocked(entry);
                }
                else
                {
                    _detachedEntries.Add(entry);
                }

                removed++;
            }
        }

        return removed;
    }

    private int ClearAllLocked(out List<object>? batch)
    {
        int cleared = 0;

        foreach (var entry in _entries.Values)
        {
            _pendingDisposal.Add(entry.Bitmap);
            entry.Removed = true;
            entry.RefCount = 0;
            entry.LruNode = null;
            entry.Dispose();
            cleared++;
        }

        foreach (var detached in _detachedEntries)
        {
            if (!detached.Disposed)
            {
                _pendingDisposal.Add(detached.Bitmap);
                detached.RefCount = 0;
                detached.Dispose();
                cleared++;
            }
        }

        _entries.Clear();
        _lru.Clear();
        _keysByAssetId.Clear();
        _keysBySourceFile.Clear();
        _detachedEntries.Clear();
        _residentBytes = 0L;
        _pinnedCount = 0;
        _totalActiveLeases = 0L;
        batch = DrainPendingDisposalLocked();
        return cleared;
    }

    private PoolEntry InsertNewEntryAndAcquireLocked(
        ThumbnailCacheKey key,
        object bitmap,
        long estimatedResidentBytes)
    {
        long id = ++_nextEntryId;
        var keyHash = key.ComputeKeyHashHex();
        var entry = new PoolEntry(id, key, keyHash, bitmap, estimatedResidentBytes);
        entry.LruNode = _lru.AddFirst(entry);
        _entries[key] = entry;
        AddToIndexLocked(_keysByAssetId, key.AssetUniqueId, key);
        AddToIndexLocked(_keysBySourceFile, key.SourceFileKey, key);
        _residentBytes = SaturatingAdd(_residentBytes, entry.EstimatedResidentBytes);

        if (_ledger != null)
        {
            entry.LedgerHandle = _ledger.Track(
                new ResourceAccountingKey(_ledgerScope, $"{keyHash}#{id}"),
                MemoryBudgetCategory.Thumbnails,
                ResourcePriority.VisibleScene,
                entry.EstimatedResidentBytes,
                startPinned: false);
        }

        IncrementRefCountLocked(entry);
        return entry;
    }

    private void RebindLedgerEntryLocked(PoolEntry entry, ConsolidatedMemoryLedger? nextLedger)
    {
        if (entry.Disposed)
        {
            return;
        }

        entry.ResetLedgerHandle();

        if (nextLedger != null)
        {
            entry.LedgerHandle = nextLedger.Track(
                new ResourceAccountingKey(_ledgerScope, $"{entry.KeyHash}#{entry.EntryId}"),
                MemoryBudgetCategory.Thumbnails,
                ResourcePriority.VisibleScene,
                entry.EstimatedResidentBytes,
                startPinned: false);
            if (entry.RefCount > 0)
            {
                entry.LedgerPin = entry.LedgerHandle.Pin();
            }
        }
    }

    private void IncrementRefCountLocked(PoolEntry entry)
    {
        if (entry.RefCount == 0)
        {
            if (!entry.Removed)
            {
                _pinnedCount++;
            }

            if (entry.LedgerHandle != null && entry.LedgerPin == null)
            {
                entry.LedgerPin = entry.LedgerHandle.Pin();
            }
        }

        entry.RefCount++;
        _totalActiveLeases++;
        entry.LedgerHandle?.Touch();
    }

    private void DecrementRefCountLocked(PoolEntry entry, ref List<object>? immediateBatch, ref bool armTimer)
    {
        if (entry.RefCount <= 0)
        {
            return;
        }

        entry.RefCount--;
        if (_totalActiveLeases > 0)
        {
            _totalActiveLeases--;
        }

        if (entry.RefCount == 0)
        {
            entry.ReleaseLedgerPin();
            if (entry.Removed)
            {
                _detachedEntries.Remove(entry);
                FinalizeAndQueueDisposalLocked(entry);
                if (_pendingDisposal.Count >= _disposalBatchThreshold)
                {
                    immediateBatch = DrainPendingDisposalLocked();
                }
                else if (_pendingDisposal.Count > 0)
                {
                    armTimer = true;
                }
            }
            else
            {
                if (_pinnedCount > 0)
                {
                    _pinnedCount--;
                }

                MoveToMruLocked(entry);
            }
        }
    }

    private (int EvictedCount, long ReclaimedBytes) TrimToBudgetLocked(long targetBytes)
    {
        int evicted = 0;
        long reclaimedBytes = 0L;
        var node = _lru.Last;

        while (node != null && _residentBytes > targetBytes)
        {
            var prev = node.Previous;
            var entry = node.Value;
            if (entry.RefCount == 0)
            {
                RemoveEntryFromActiveMapsLocked(entry);
                reclaimedBytes = SaturatingAdd(reclaimedBytes, entry.EstimatedResidentBytes);
                FinalizeAndQueueDisposalLocked(entry);
                evicted++;
            }

            node = prev;
        }

        return (evicted, reclaimedBytes);
    }

    private void RemoveEntryFromActiveMapsLocked(PoolEntry entry)
    {
        if (entry.Removed)
        {
            return;
        }

        entry.Removed = true;
        _entries.Remove(entry.Key);
        if (entry.LruNode != null)
        {
            _lru.Remove(entry.LruNode);
            entry.LruNode = null;
        }

        RemoveFromIndexLocked(_keysByAssetId, entry.Key.AssetUniqueId, entry.Key);
        RemoveFromIndexLocked(_keysBySourceFile, entry.Key.SourceFileKey, entry.Key);

        if (entry.RefCount > 0 && _pinnedCount > 0)
        {
            _pinnedCount--;
        }
    }

    private void FinalizeAndQueueDisposalLocked(PoolEntry entry)
    {
        if (entry.Disposed)
        {
            return;
        }

        _residentBytes = entry.EstimatedResidentBytes >= _residentBytes
            ? 0L
            : _residentBytes - entry.EstimatedResidentBytes;

        entry.Dispose();
        _pendingDisposal.Add(entry.Bitmap);
    }

    private void MoveToMruLocked(PoolEntry entry)
    {
        if (entry.LruNode == null || ReferenceEquals(_lru.First, entry.LruNode))
        {
            return;
        }

        _lru.Remove(entry.LruNode);
        _lru.AddFirst(entry.LruNode);
        entry.LedgerHandle?.Touch();
    }

    private List<object>? DrainPendingDisposalLocked()
    {
        if (_pendingDisposal.Count == 0)
        {
            return null;
        }

        var batch = new List<object>(_pendingDisposal);
        _pendingDisposal.Clear();
        Volatile.Write(ref _flushTimerArmed, 0);
        return batch;
    }

    private void ArmFlushTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _flushTimerArmed, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _flushTimer.Change(CoalesceFlushDelayMs, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _flushTimerArmed, 0);
        }
    }

    private void OnFlushTimerCallback(object? state)
    {
        Volatile.Write(ref _flushTimerArmed, 0);
        List<object>? batch;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            batch = DrainPendingDisposalLocked();
        }

        DispatchDisposeBatch(batch);
    }

    private void DispatchDisposeBatch(List<object>? batch)
    {
        if (batch == null || batch.Count == 0)
        {
            return;
        }

        if (_disposeBatch != null)
        {
            try
            {
                _disposeBatch(batch);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Thumbnail bitmap batch disposal callback failed: {ex.Message}");
            }

            return;
        }

        for (int i = 0; i < batch.Count; i++)
        {
            if (batch[i] is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private static void AddToIndexLocked(
        Dictionary<string, HashSet<ThumbnailCacheKey>> index,
        string groupKey,
        ThumbnailCacheKey cacheKey)
    {
        if (string.IsNullOrEmpty(groupKey))
        {
            return;
        }

        if (!index.TryGetValue(groupKey, out var set))
        {
            set = new HashSet<ThumbnailCacheKey>();
            index[groupKey] = set;
        }

        set.Add(cacheKey);
    }

    private static void RemoveFromIndexLocked(
        Dictionary<string, HashSet<ThumbnailCacheKey>> index,
        string groupKey,
        ThumbnailCacheKey cacheKey)
    {
        if (string.IsNullOrEmpty(groupKey) || !index.TryGetValue(groupKey, out var set))
        {
            return;
        }

        set.Remove(cacheKey);
        if (set.Count == 0)
        {
            index.Remove(groupKey);
        }
    }

    private static long SaturatingAdd(long current, long delta) =>
        delta <= 0L ? current : (current > long.MaxValue - delta ? long.MaxValue : current + delta);

    private static long SaturatingMultiply(long a, long b) =>
        a <= 0L || b <= 0L ? 0L : (a > long.MaxValue / b ? long.MaxValue : a * b);
}
