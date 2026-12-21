using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.AnimationPreview
{
    public readonly record struct AnimationTargetCacheKey(
        string ClipId,
        string CandidateId,
        bool IncludeInactive,
        AnimationTargetScopeMode ScopeMode);

    public readonly record struct AnimationTargetCacheStats(
        long Hits,
        long Misses,
        long Evictions,
        int CurrentEntries,
        long CurrentEstimatedBytes);

    public sealed class AnimationTargetPreviewCache<TEntry>
    {
        private sealed class CacheNode
        {
            public AnimationTargetCacheKey Key { get; }
            public TEntry Value { get; set; }
            public long EstimatedBytes { get; set; }

            public CacheNode(AnimationTargetCacheKey key, TEntry value, long estimatedBytes)
            {
                Key = key;
                Value = value;
                EstimatedBytes = estimatedBytes;
            }
        }

        private sealed class InFlightEntry
        {
            private int _ctsRefCount = 1;
            public AnimationTargetCacheKey Key { get; }
            public long Generation { get; }
            public CancellationTokenSource SharedCts { get; } = new();
            public TaskCompletionSource<TEntry> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int ActiveWaiters;
            public bool IsCancelling;
            public bool CtsReleased;

            public InFlightEntry(AnimationTargetCacheKey key, long generation)
            {
                Key = key;
                Generation = generation;
            }

            public bool TryAddCtsRef()
            {
                while (true)
                {
                    var current = Volatile.Read(ref _ctsRefCount);
                    if (current <= 0)
                    {
                        return false;
                    }

                    if (Interlocked.CompareExchange(ref _ctsRefCount, current + 1, current) == current)
                    {
                        return true;
                    }
                }
            }

            public void ReleaseCtsRef()
            {
                if (Interlocked.Decrement(ref _ctsRefCount) == 0)
                {
                    try
                    {
                        SharedCts.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        private readonly object _gate = new();
        private readonly int _maxEntries;
        private readonly long _maxEstimatedBytes;
        private readonly Func<TEntry, long>? _sizeEstimator;
        private readonly Action<TEntry>? _onEvict;

        private readonly Dictionary<AnimationTargetCacheKey, LinkedListNode<CacheNode>> _map = new();
        private readonly LinkedList<CacheNode> _lru = new();
        private readonly Dictionary<AnimationTargetCacheKey, InFlightEntry> _inFlight = new();

        private long _generation;
        private long _currentEstimatedBytes;
        private long _hits;
        private long _misses;
        private long _evictions;

        public int MaxEntries => _maxEntries;
        public long MaxEstimatedBytes => _maxEstimatedBytes;

        public AnimationTargetPreviewCache(
            int maxEntries = 64,
            long maxEstimatedBytes = 64L * 1024 * 1024,
            Func<TEntry, long>? sizeEstimator = null,
            Action<TEntry>? onEvict = null)
        {
            if (maxEntries < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "MaxEntries must be at least 1.");
            }

            if (maxEstimatedBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEstimatedBytes), maxEstimatedBytes, "MaxEstimatedBytes cannot be negative.");
            }

            _maxEntries = maxEntries;
            _maxEstimatedBytes = maxEstimatedBytes;
            _sizeEstimator = sizeEstimator;
            _onEvict = onEvict;
        }

        public bool TryGet(AnimationTargetCacheKey key, [MaybeNullWhen(false)] out TEntry entry)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    PromoteToFrontLocked(node);
                    _hits++;
                    entry = node.Value.Value;
                    return true;
                }

                _misses++;
                entry = default;
                return false;
            }
        }

        public TEntry GetOrAdd(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, TEntry> valueFactory,
            long? estimatedBytes = null)
        {
            if (valueFactory == null)
            {
                throw new ArgumentNullException(nameof(valueFactory));
            }

            long generation;
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    PromoteToFrontLocked(existing);
                    _hits++;
                    return existing.Value.Value;
                }

                _misses++;
                generation = _generation;
            }

            var created = valueFactory(key);
            var bytes = ResolveEstimatedBytes(created, estimatedBytes);
            List<TEntry>? evicted = null;

            lock (_gate)
            {
                if (generation == _generation)
                {
                    if (_map.TryGetValue(key, out var raced))
                    {
                        PromoteToFrontLocked(raced);
                        return raced.Value.Value;
                    }

                    InsertOrUpdateLocked(key, created, bytes, ref evicted);
                }
            }

            NotifyEvicted(evicted);
            return created;
        }

        public Task<TEntry> GetOrAddAsync(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, CancellationToken, Task<TEntry>> valueFactory,
            CancellationToken cancellationToken = default,
            long? estimatedBytes = null)
        {
            if (valueFactory == null)
            {
                throw new ArgumentNullException(nameof(valueFactory));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<TEntry>(cancellationToken);
            }

            InFlightEntry inFlight;
            bool isCreator = false;

            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    PromoteToFrontLocked(existing);
                    _hits++;
                    return Task.FromResult(existing.Value.Value);
                }

                _misses++;

                if (_inFlight.TryGetValue(key, out var existingInFlight)
                    && !existingInFlight.IsCancelling
                    && !existingInFlight.SharedCts.IsCancellationRequested
                    && !existingInFlight.Tcs.Task.IsCanceled
                    && !existingInFlight.Tcs.Task.IsFaulted)
                {
                    inFlight = existingInFlight;
                    inFlight.ActiveWaiters++;
                }
                else
                {
                    inFlight = new InFlightEntry(key, _generation)
                    {
                        ActiveWaiters = 1
                    };
                    _inFlight[key] = inFlight;
                    isCreator = true;
                }
            }

            if (isCreator)
            {
                _ = ExecuteInFlightAsync(key, inFlight, valueFactory, estimatedBytes);
            }

            return WaitForInFlightAsync(inFlight, cancellationToken);
        }

        public Task PrefetchAsync(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, CancellationToken, Task<TEntry>> valueFactory,
            CancellationToken cancellationToken = default,
            long? estimatedBytes = null)
        {
            if (valueFactory == null)
            {
                throw new ArgumentNullException(nameof(valueFactory));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            lock (_gate)
            {
                if (_map.ContainsKey(key)
                    || (_inFlight.TryGetValue(key, out var existing)
                        && !existing.IsCancelling
                        && !existing.SharedCts.IsCancellationRequested
                        && !existing.Tcs.Task.IsCanceled
                        && !existing.Tcs.Task.IsFaulted))
                {
                    return Task.CompletedTask;
                }
            }

            return PrefetchCoreAsync(key, valueFactory, cancellationToken, estimatedBytes);
        }

        public bool TrySet(AnimationTargetCacheKey key, TEntry value, long? estimatedBytes = null)
        {
            var bytes = ResolveEstimatedBytes(value, estimatedBytes);
            List<TEntry>? evicted = null;

            lock (_gate)
            {
                InsertOrUpdateLocked(key, value, bytes, ref evicted);
            }

            NotifyEvicted(evicted);
            return true;
        }

        public bool Remove(AnimationTargetCacheKey key)
        {
            TEntry? removedValue = default;
            bool removed = false;

            lock (_gate)
            {
                if (_map.Remove(key, out var node))
                {
                    _lru.Remove(node);
                    _currentEstimatedBytes -= node.Value.EstimatedBytes;
                    if (_currentEstimatedBytes < 0)
                    {
                        _currentEstimatedBytes = 0;
                    }

                    removedValue = node.Value.Value;
                    removed = true;
                }
            }

            if (removed && _onEvict != null)
            {
                _onEvict(removedValue!);
            }

            return removed;
        }

        public void InvalidateProject()
        {
            Clear();
        }

        public void Clear()
        {
            List<TEntry>? evicted = null;
            List<InFlightEntry>? entriesToCancel = null;

            lock (_gate)
            {
                _generation++;

                if (_onEvict != null && _lru.Count > 0)
                {
                    evicted = new List<TEntry>(_lru.Count);
                    for (var node = _lru.First; node != null; node = node.Next)
                    {
                        evicted.Add(node.Value.Value);
                    }
                }

                _map.Clear();
                _lru.Clear();
                _currentEstimatedBytes = 0;

                if (_inFlight.Count > 0)
                {
                    entriesToCancel = new List<InFlightEntry>(_inFlight.Count);
                    foreach (var entry in _inFlight.Values)
                    {
                        entry.IsCancelling = true;
                        if (entry.TryAddCtsRef())
                        {
                            entriesToCancel.Add(entry);
                        }
                    }

                    _inFlight.Clear();
                }
            }

            if (entriesToCancel != null)
            {
                for (int i = 0; i < entriesToCancel.Count; i++)
                {
                    var entry = entriesToCancel[i];
                    try
                    {
                        SafeCancel(entry.SharedCts);
                    }
                    finally
                    {
                        entry.ReleaseCtsRef();
                    }
                }
            }

            NotifyEvicted(evicted);
        }

        public AnimationTargetCacheStats GetStats()
        {
            lock (_gate)
            {
                return new AnimationTargetCacheStats(
                    Hits: _hits,
                    Misses: _misses,
                    Evictions: _evictions,
                    CurrentEntries: _map.Count,
                    CurrentEstimatedBytes: _currentEstimatedBytes);
            }
        }

        private async Task PrefetchCoreAsync(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, CancellationToken, Task<TEntry>> valueFactory,
            CancellationToken cancellationToken,
            long? estimatedBytes)
        {
            try
            {
                await GetOrAddAsync(key, valueFactory, cancellationToken, estimatedBytes).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task ExecuteInFlightAsync(
            AnimationTargetCacheKey key,
            InFlightEntry inFlight,
            Func<AnimationTargetCacheKey, CancellationToken, Task<TEntry>> valueFactory,
            long? estimatedBytes)
        {
            List<TEntry>? evicted = null;
            try
            {
                var created = await valueFactory(key, inFlight.SharedCts.Token).ConfigureAwait(false);
                var bytes = ResolveEstimatedBytes(created, estimatedBytes);
                bool inserted = false;
                bool hasWaiters;

                lock (_gate)
                {
                    if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, inFlight))
                    {
                        _inFlight.Remove(key);
                    }

                    if (inFlight.Generation == _generation && !inFlight.IsCancelling && !inFlight.SharedCts.IsCancellationRequested)
                    {
                        InsertOrUpdateLocked(key, created, bytes, ref evicted);
                        inserted = true;
                    }

                    hasWaiters = inFlight.ActiveWaiters > 0;
                }

                NotifyEvicted(evicted);
                if (!inserted && !hasWaiters && _onEvict != null)
                {
                    _onEvict(created);
                }

                inFlight.Tcs.TrySetResult(created);
            }
            catch (OperationCanceledException oce)
            {
                lock (_gate)
                {
                    if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, inFlight))
                    {
                        _inFlight.Remove(key);
                    }
                }

                inFlight.Tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                bool hasWaiters;
                lock (_gate)
                {
                    if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, inFlight))
                    {
                        _inFlight.Remove(key);
                    }

                    hasWaiters = inFlight.ActiveWaiters > 0;
                }

                inFlight.Tcs.TrySetException(ex);
                if (!hasWaiters)
                {
                    AsyncTaskObserver.Observe(inFlight.Tcs.Task, "AnimationTargetPreviewCache.ExecuteInFlightAsync");
                }
            }
            finally
            {
                lock (_gate)
                {
                    inFlight.CtsReleased = true;
                }

                inFlight.ReleaseCtsRef();
            }
        }

        private async Task<TEntry> WaitForInFlightAsync(InFlightEntry inFlight, CancellationToken cancellationToken)
        {
            var sharedTask = inFlight.Tcs.Task;
            if (!cancellationToken.CanBeCanceled)
            {
                try
                {
                    return await sharedTask.ConfigureAwait(false);
                }
                finally
                {
                    ReleaseWaiter(inFlight);
                }
            }

            var waiterTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                waiterTcs);

            try
            {
                var completed = await Task.WhenAny(sharedTask, waiterTcs.Task).ConfigureAwait(false);
                if (ReferenceEquals(completed, sharedTask))
                {
                    return await sharedTask.ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return await sharedTask.ConfigureAwait(false);
            }
            finally
            {
                ReleaseWaiter(inFlight);
            }
        }

        private void ReleaseWaiter(InFlightEntry inFlight)
        {
            bool shouldCancelShared = false;
            bool observeAbandonedFault = false;
            lock (_gate)
            {
                if (inFlight.ActiveWaiters > 0)
                {
                    inFlight.ActiveWaiters--;
                }

                if (inFlight.ActiveWaiters == 0)
                {
                    if (!inFlight.Tcs.Task.IsCompleted)
                    {
                        inFlight.IsCancelling = true;
                        if (_inFlight.TryGetValue(inFlight.Key, out var current) && ReferenceEquals(current, inFlight))
                        {
                            _inFlight.Remove(inFlight.Key);
                        }

                        if (!inFlight.CtsReleased && inFlight.TryAddCtsRef())
                        {
                            shouldCancelShared = true;
                        }
                    }
                    else if (inFlight.Tcs.Task.IsFaulted)
                    {
                        observeAbandonedFault = true;
                    }
                }
            }

            if (observeAbandonedFault)
            {
                AsyncTaskObserver.Observe(inFlight.Tcs.Task, "AnimationTargetPreviewCache.AbandonedWaiter");
            }

            if (shouldCancelShared)
            {
                try
                {
                    SafeCancel(inFlight.SharedCts);
                }
                finally
                {
                    inFlight.ReleaseCtsRef();
                }
            }
        }

        private void InsertOrUpdateLocked(
            AnimationTargetCacheKey key,
            TEntry value,
            long estimatedBytes,
            ref List<TEntry>? evicted)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _currentEstimatedBytes -= existing.Value.EstimatedBytes;
                existing.Value.Value = value;
                existing.Value.EstimatedBytes = estimatedBytes;
                _currentEstimatedBytes += estimatedBytes;
                PromoteToFrontLocked(existing);
            }
            else
            {
                var node = new LinkedListNode<CacheNode>(new CacheNode(key, value, estimatedBytes));
                _lru.AddFirst(node);
                _map[key] = node;
                _currentEstimatedBytes += estimatedBytes;
            }

            EvictExcessLocked(ref evicted);
        }

        private void EvictExcessLocked(ref List<TEntry>? evicted)
        {
            while (_lru.Count > 0 && (_lru.Count > _maxEntries || (_maxEstimatedBytes > 0 && _currentEstimatedBytes > _maxEstimatedBytes)))
            {
                // Keep at least the newly inserted single entry if MaxEntries >= 1 and single entry exceeds byte budget?
                // Strict byte budget: if _maxEstimatedBytes > 0 and _currentEstimatedBytes > _maxEstimatedBytes, evict LRU tail even if count == 1.
                var tail = _lru.Last!;
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
                _currentEstimatedBytes -= tail.Value.EstimatedBytes;
                if (_currentEstimatedBytes < 0)
                {
                    _currentEstimatedBytes = 0;
                }

                _evictions++;
                if (_onEvict != null)
                {
                    evicted ??= new List<TEntry>();
                    evicted.Add(tail.Value.Value);
                }
            }
        }

        private void PromoteToFrontLocked(LinkedListNode<CacheNode> node)
        {
            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
        }

        private long ResolveEstimatedBytes(TEntry value, long? overrideBytes)
        {
            if (overrideBytes.HasValue)
            {
                return Math.Max(0L, overrideBytes.Value);
            }

            if (_sizeEstimator != null)
            {
                return Math.Max(0L, _sizeEstimator(value));
            }

            return 0L;
        }

        private void NotifyEvicted(List<TEntry>? evicted)
        {
            if (evicted == null || _onEvict == null)
            {
                return;
            }

            for (int i = 0; i < evicted.Count; i++)
            {
                _onEvict(evicted[i]);
            }
        }

        private static void SafeCancel(CancellationTokenSource cts)
        {
            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
