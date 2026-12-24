using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Caching;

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
            public string? SourceKey { get; set; }
            public string? ProjectKey { get; set; }
            public bool IsProtected { get; set; }
            public LinkedListNode<CacheNode>? ListNode { get; set; }

            public CacheNode(AnimationTargetCacheKey key, TEntry value, long estimatedBytes, string? sourceKey, string? projectKey)
            {
                Key = key;
                Value = value;
                EstimatedBytes = estimatedBytes;
                SourceKey = sourceKey;
                ProjectKey = projectKey;
            }
        }

        private sealed class SyncFlightEntry
        {
            public readonly object SyncLock = new();
            public readonly long Generation;
            public readonly string? SourceKey;
            public readonly string? ProjectKey;
            public bool Invalidated;
            public bool Completed;
            public TEntry Value = default!;
            public ExceptionDispatchInfo? Error;

            public SyncFlightEntry(long generation, string? sourceKey, string? projectKey)
            {
                Generation = generation;
                SourceKey = sourceKey;
                ProjectKey = projectKey;
            }
        }

        private sealed class InFlightEntry
        {
            private int _ctsRefCount = 1;
            public AnimationTargetCacheKey Key { get; }
            public long Generation { get; }
            public string? SourceKey { get; }
            public string? ProjectKey { get; }
            public CancellationTokenSource SharedCts { get; } = new();
            public TaskCompletionSource<TEntry> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int ActiveWaiters;
            public bool IsCancelling;
            public bool CtsReleased;

            public InFlightEntry(AnimationTargetCacheKey key, long generation, string? sourceKey = null, string? projectKey = null)
            {
                Key = key;
                Generation = generation;
                SourceKey = sourceKey;
                ProjectKey = projectKey;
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
        private readonly int _probationMaxEntries;
        private readonly int _protectedMaxEntries;
        private readonly long _probationMaxBytes;
        private readonly long _protectedMaxBytes;
        private readonly Func<TEntry, long>? _sizeEstimator;
        private readonly Action<TEntry>? _onEvict;

        private readonly Dictionary<AnimationTargetCacheKey, CacheNode> _map = new();
        private readonly LinkedList<CacheNode> _probation = new();
        private readonly LinkedList<CacheNode> _protected = new();
        private readonly Dictionary<string, HashSet<AnimationTargetCacheKey>> _bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<AnimationTargetCacheKey>> _byProject = new(StringComparer.Ordinal);
        private readonly Dictionary<AnimationTargetCacheKey, InFlightEntry> _inFlight = new();
        private readonly Dictionary<AnimationTargetCacheKey, SyncFlightEntry> _syncInFlight = new();

        private long _generation;
        private long _probationBytes;
        private long _protectedBytes;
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

            if (_maxEntries > 1)
            {
                _probationMaxEntries = Math.Clamp((int)Math.Round(_maxEntries * 0.25), 1, _maxEntries - 1);
                _protectedMaxEntries = _maxEntries - _probationMaxEntries;
            }
            else
            {
                _probationMaxEntries = 1;
                _protectedMaxEntries = 0;
            }

            if (_maxEstimatedBytes > 1)
            {
                _probationMaxBytes = Math.Clamp((long)Math.Round(_maxEstimatedBytes * 0.25), 1L, _maxEstimatedBytes - 1L);
                _protectedMaxBytes = _maxEstimatedBytes - _probationMaxBytes;
            }
            else
            {
                _probationMaxBytes = _maxEstimatedBytes;
                _protectedMaxBytes = 0;
            }
        }

        public bool TryGet(AnimationTargetCacheKey key, [MaybeNullWhen(false)] out TEntry entry)
        {
            string? hitProjectKey = null;
            bool hit = false;
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    PromoteOrTouchLocked(node);
                    _hits++;
                    hitProjectKey = node.ProjectKey;
                    entry = node.Value;
                    hit = true;
                }
                else
                {
                    _misses++;
                    entry = default;
                }
            }

            if (hit)
            {
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Animation, hitProjectKey);
            }
            else
            {
                CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Animation);
            }

            return hit;
        }

        public TEntry GetOrAdd(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, TEntry> valueFactory,
            long? estimatedBytes = null)
            => GetOrAdd(key, valueFactory, estimatedBytes, sourceKey: null, projectKey: null);

        public TEntry GetOrAdd(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, TEntry> valueFactory,
            long? estimatedBytes,
            string? sourceKey,
            string? projectKey = null)
        {
            if (valueFactory == null)
            {
                throw new ArgumentNullException(nameof(valueFactory));
            }

            SyncFlightEntry? ownedFlight = null;
            SyncFlightEntry? waitFlight = null;
            string? hitProjectKey = null;

            TEntry hitValue = default!;
            bool isHit = false;

            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    PromoteOrTouchLocked(existing);
                    _hits++;
                    hitProjectKey = existing.ProjectKey;
                    hitValue = existing.Value;
                    isHit = true;
                }
                else
                {
                    if (_syncInFlight.TryGetValue(key, out waitFlight))
                    {
                        _hits++;
                    }
                    else
                    {
                        _misses++;
                        ownedFlight = new SyncFlightEntry(_generation, sourceKey, projectKey);
                        _syncInFlight[key] = ownedFlight;
                    }
                }
            }

            if (isHit)
            {
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Animation, hitProjectKey);
                return hitValue;
            }

            if (waitFlight != null)
            {
                lock (waitFlight.SyncLock)
                {
                    while (!waitFlight.Completed)
                    {
                        Monitor.Wait(waitFlight.SyncLock);
                    }

                    if (waitFlight.Error != null)
                    {
                        waitFlight.Error.Throw();
                    }

                    return waitFlight.Value;
                }
            }

            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Animation, projectKey);
            TEntry created = default!;
            ExceptionDispatchInfo? capturedError = null;
            List<TEntry>? evicted = null;
            List<(string? ProjectKey, long Bytes)>? evictedMetrics = null;
            List<(string? ProjectKey, long Bytes)>? storeDeltas = null;
            bool signaled = false;

            try
            {
                created = valueFactory(key);
                var bytes = ResolveEstimatedBytes(created, estimatedBytes);

                lock (_gate)
                {
                    if (_syncInFlight.TryGetValue(key, out var current) && ReferenceEquals(current, ownedFlight))
                    {
                        _syncInFlight.Remove(key);
                    }

                    if (ownedFlight!.Generation == _generation && !ownedFlight.Invalidated)
                    {
                        InsertOrUpdateLocked(key, created, bytes, sourceKey, projectKey, ref storeDeltas, ref evicted, ref evictedMetrics);
                    }
                }
            }
            catch (Exception ex)
            {
                capturedError = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                lock (_gate)
                {
                    if (_syncInFlight.TryGetValue(key, out var current) && ReferenceEquals(current, ownedFlight))
                    {
                        _syncInFlight.Remove(key);
                    }
                }

                lock (ownedFlight!.SyncLock)
                {
                    if (capturedError != null)
                    {
                        ownedFlight.Error = capturedError;
                    }
                    else
                    {
                        ownedFlight.Value = created;
                    }

                    ownedFlight.Completed = true;
                    Monitor.PulseAll(ownedFlight.SyncLock);
                    signaled = true;
                }
            }

            if (signaled)
            {
                ReportMetrics(storeDeltas, evictedMetrics);
                NotifyEvicted(evicted);
            }

            capturedError?.Throw();
            return created;
        }

        public Task<TEntry> GetOrAddAsync(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, CancellationToken, Task<TEntry>> valueFactory,
            CancellationToken cancellationToken = default,
            long? estimatedBytes = null)
            => GetOrAddAsync(key, valueFactory, cancellationToken, estimatedBytes, sourceKey: null, projectKey: null);

        public Task<TEntry> GetOrAddAsync(
            AnimationTargetCacheKey key,
            Func<AnimationTargetCacheKey, CancellationToken, Task<TEntry>> valueFactory,
            CancellationToken cancellationToken,
            long? estimatedBytes,
            string? sourceKey,
            string? projectKey = null)
        {
            if (valueFactory == null)
            {
                throw new ArgumentNullException(nameof(valueFactory));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<TEntry>(cancellationToken);
            }

            InFlightEntry? inFlight = null;
            bool isCreator = false;
            bool isHit = false;
            string? hitProjectKey = null;
            TEntry hitValue = default!;

            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    PromoteOrTouchLocked(existing);
                    _hits++;
                    hitProjectKey = existing.ProjectKey;
                    hitValue = existing.Value;
                    isHit = true;
                }
                else
                {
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
                        inFlight = new InFlightEntry(key, _generation, sourceKey, projectKey)
                        {
                            ActiveWaiters = 1
                        };
                        _inFlight[key] = inFlight;
                        isCreator = true;
                    }
                }
            }

            if (isHit)
            {
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Animation, hitProjectKey);
                return Task.FromResult(hitValue);
            }

            if (isCreator)
            {
                CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Animation, projectKey);
                _ = ExecuteInFlightAsync(key, inFlight!, valueFactory, estimatedBytes);
            }

            return WaitForInFlightAsync(inFlight!, cancellationToken);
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
            => TrySet(key, value, estimatedBytes, sourceKey: null, projectKey: null);

        public bool TrySet(AnimationTargetCacheKey key, TEntry value, long? estimatedBytes, string? sourceKey, string? projectKey = null)
        {
            var bytes = ResolveEstimatedBytes(value, estimatedBytes);
            List<TEntry>? evicted = null;
            List<(string? ProjectKey, long Bytes)>? evictedMetrics = null;
            List<(string? ProjectKey, long Bytes)>? storeDeltas = null;

            lock (_gate)
            {
                InsertOrUpdateLocked(key, value, bytes, sourceKey, projectKey, ref storeDeltas, ref evicted, ref evictedMetrics);
            }

            ReportMetrics(storeDeltas, evictedMetrics);
            NotifyEvicted(evicted);
            return true;
        }

        public bool Remove(AnimationTargetCacheKey key)
        {
            TEntry? removedValue = default;
            string? removedProjectKey = null;
            long removedBytes = 0;
            bool removed = false;

            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    removedValue = node.Value;
                    removedProjectKey = node.ProjectKey;
                    removedBytes = node.EstimatedBytes;
                    RemoveNodeLocked(node);
                    removed = true;
                }
            }

            if (removed)
            {
                if (removedBytes > 0)
                {
                    CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Animation, removedProjectKey, -removedBytes);
                }

                _onEvict?.Invoke(removedValue!);
            }

            return removed;
        }

        public void InvalidateProject()
        {
            Clear();
        }

        public int InvalidateProject(string projectKey)
        {
            if (string.IsNullOrEmpty(projectKey))
            {
                return 0;
            }

            int removed = 0;
            List<TEntry>? evicted = null;
            List<(string? ProjectKey, long Bytes)>? deltas = null;
            List<InFlightEntry>? entriesToCancel = null;

            lock (_gate)
            {
                if (_byProject.Remove(projectKey, out var keys))
                {
                    foreach (var key in new List<AnimationTargetCacheKey>(keys))
                    {
                        if (_map.TryGetValue(key, out var node))
                        {
                            if (_onEvict != null)
                            {
                                evicted ??= new List<TEntry>();
                                evicted.Add(node.Value);
                            }

                            if (node.EstimatedBytes > 0)
                            {
                                deltas ??= new List<(string? ProjectKey, long Bytes)>();
                                deltas.Add((node.ProjectKey, -node.EstimatedBytes));
                            }

                            RemoveNodeLocked(node);
                            removed++;
                        }
                    }
                }

                foreach (var syncEntry in _syncInFlight.Values)
                {
                    if (string.Equals(syncEntry.ProjectKey, projectKey, StringComparison.Ordinal))
                    {
                        syncEntry.Invalidated = true;
                    }
                }

                CancelMatchingAsyncInFlightLocked(
                    e => string.Equals(e.ProjectKey, projectKey, StringComparison.Ordinal),
                    ref entriesToCancel);
            }

            CancelAsyncEntries(entriesToCancel);
            ReportResidentDeltas(deltas);
            NotifyEvicted(evicted);
            return removed;
        }

        public int InvalidateSource(string sourceKey)
        {
            if (string.IsNullOrEmpty(sourceKey))
            {
                return 0;
            }

            int removed = 0;
            List<TEntry>? evicted = null;
            List<(string? ProjectKey, long Bytes)>? deltas = null;
            List<InFlightEntry>? entriesToCancel = null;

            lock (_gate)
            {
                if (_bySource.Remove(sourceKey, out var keys))
                {
                    foreach (var key in new List<AnimationTargetCacheKey>(keys))
                    {
                        if (_map.TryGetValue(key, out var node))
                        {
                            if (_onEvict != null)
                            {
                                evicted ??= new List<TEntry>();
                                evicted.Add(node.Value);
                            }

                            if (node.EstimatedBytes > 0)
                            {
                                deltas ??= new List<(string? ProjectKey, long Bytes)>();
                                deltas.Add((node.ProjectKey, -node.EstimatedBytes));
                            }

                            RemoveNodeLocked(node);
                            removed++;
                        }
                    }
                }

                foreach (var syncEntry in _syncInFlight.Values)
                {
                    if (string.Equals(syncEntry.SourceKey, sourceKey, StringComparison.Ordinal))
                    {
                        syncEntry.Invalidated = true;
                    }
                }

                CancelMatchingAsyncInFlightLocked(
                    e => string.Equals(e.SourceKey, sourceKey, StringComparison.Ordinal),
                    ref entriesToCancel);
            }

            CancelAsyncEntries(entriesToCancel);
            ReportResidentDeltas(deltas);
            NotifyEvicted(evicted);
            return removed;
        }

        public void Clear()
        {
            List<TEntry>? evicted = null;
            List<(string? ProjectKey, long Bytes)>? deltas = null;
            List<InFlightEntry>? entriesToCancel = null;

            lock (_gate)
            {
                _generation++;

                foreach (var node in _map.Values)
                {
                    if (_onEvict != null)
                    {
                        evicted ??= new List<TEntry>(_map.Count);
                        evicted.Add(node.Value);
                    }

                    if (node.EstimatedBytes > 0)
                    {
                        deltas ??= new List<(string? ProjectKey, long Bytes)>();
                        deltas.Add((node.ProjectKey, -node.EstimatedBytes));
                    }
                }

                _map.Clear();
                _probation.Clear();
                _protected.Clear();
                _bySource.Clear();
                _byProject.Clear();
                _probationBytes = 0;
                _protectedBytes = 0;
                _currentEstimatedBytes = 0;

                foreach (var syncEntry in _syncInFlight.Values)
                {
                    syncEntry.Invalidated = true;
                }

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

            CancelAsyncEntries(entriesToCancel);
            ReportResidentDeltas(deltas);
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
            List<(string? ProjectKey, long Bytes)>? evictedMetrics = null;
            List<(string? ProjectKey, long Bytes)>? storeDeltas = null;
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
                        InsertOrUpdateLocked(key, created, bytes, inFlight.SourceKey, inFlight.ProjectKey, ref storeDeltas, ref evicted, ref evictedMetrics);
                        inserted = true;
                    }

                    hasWaiters = inFlight.ActiveWaiters > 0;
                }

                ReportMetrics(storeDeltas, evictedMetrics);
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
            string? sourceKey,
            string? projectKey,
            ref List<(string? ProjectKey, long Bytes)>? storeDeltas,
            ref List<TEntry>? evicted,
            ref List<(string? ProjectKey, long Bytes)>? evictedMetrics)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                long oldBytes = existing.EstimatedBytes;
                string? oldProjectKey = existing.ProjectKey;
                UnindexNodeLocked(existing);
                existing.Value = value;
                existing.EstimatedBytes = estimatedBytes;
                existing.SourceKey = sourceKey;
                existing.ProjectKey = projectKey;
                IndexNodeLocked(existing);
                if (existing.IsProtected)
                {
                    _protectedBytes = Math.Max(0L, _protectedBytes - oldBytes + estimatedBytes);
                }
                else
                {
                    _probationBytes = Math.Max(0L, _probationBytes - oldBytes + estimatedBytes);
                }

                _currentEstimatedBytes = Math.Max(0L, _currentEstimatedBytes - oldBytes + estimatedBytes);
                if (string.Equals(oldProjectKey, projectKey, StringComparison.Ordinal))
                {
                    long delta = estimatedBytes - oldBytes;
                    if (delta != 0)
                    {
                        storeDeltas ??= new List<(string? ProjectKey, long Bytes)>(1);
                        storeDeltas.Add((projectKey, delta));
                    }
                }
                else
                {
                    storeDeltas ??= new List<(string? ProjectKey, long Bytes)>(2);
                    if (oldBytes > 0)
                    {
                        storeDeltas.Add((oldProjectKey, -oldBytes));
                    }
                    if (estimatedBytes > 0)
                    {
                        storeDeltas.Add((projectKey, estimatedBytes));
                    }
                }
                PromoteOrTouchLocked(existing);
            }
            else
            {
                var node = new CacheNode(key, value, estimatedBytes, sourceKey, projectKey);
                node.ListNode = _probation.AddFirst(node);
                _map[key] = node;
                IndexNodeLocked(node);
                _probationBytes += estimatedBytes;
                _currentEstimatedBytes += estimatedBytes;
                if (estimatedBytes > 0)
                {
                    storeDeltas ??= new List<(string? ProjectKey, long Bytes)>(1);
                    storeDeltas.Add((projectKey, estimatedBytes));
                }
            }

            EvictExcessLocked(ref evicted, ref evictedMetrics);
        }

        private void EvictExcessLocked(
            ref List<TEntry>? evicted,
            ref List<(string? ProjectKey, long Bytes)>? evictedMetrics)
        {
            while (_map.Count > 0 && (_map.Count > _maxEntries || (_maxEstimatedBytes > 0 && _currentEstimatedBytes > _maxEstimatedBytes)))
            {
                CacheNode? victim = _probation.Last?.Value ?? _protected.Last?.Value;
                if (victim == null)
                {
                    break;
                }

                string? victimProject = victim.ProjectKey;
                long victimBytes = victim.EstimatedBytes;
                TEntry victimValue = victim.Value;
                RemoveNodeLocked(victim);

                _evictions++;
                evictedMetrics ??= new List<(string? ProjectKey, long Bytes)>();
                evictedMetrics.Add((victimProject, victimBytes));
                if (_onEvict != null)
                {
                    evicted ??= new List<TEntry>();
                    evicted.Add(victimValue);
                }
            }
        }

        private void RemoveNodeLocked(CacheNode node)
        {
            if (node.ListNode != null)
            {
                if (node.IsProtected)
                {
                    _protected.Remove(node.ListNode);
                    _protectedBytes = Math.Max(0L, _protectedBytes - node.EstimatedBytes);
                }
                else
                {
                    _probation.Remove(node.ListNode);
                    _probationBytes = Math.Max(0L, _probationBytes - node.EstimatedBytes);
                }

                node.ListNode = null;
            }

            _map.Remove(node.Key);
            UnindexNodeLocked(node);
            _currentEstimatedBytes = Math.Max(0L, _currentEstimatedBytes - node.EstimatedBytes);
        }

        private void PromoteOrTouchLocked(CacheNode node)
        {
            if (node.ListNode == null)
            {
                return;
            }

            if (node.IsProtected)
            {
                if (!ReferenceEquals(_protected.First, node.ListNode))
                {
                    _protected.Remove(node.ListNode);
                    _protected.AddFirst(node.ListNode);
                }

                DemoteProtectedOverflowLocked(node);
                return;
            }

            bool canFitProtected = _protectedMaxEntries > 0
                && (_maxEstimatedBytes <= 0 || (_protectedMaxBytes > 0 && node.EstimatedBytes <= _protectedMaxBytes));
            if (canFitProtected)
            {
                _probation.Remove(node.ListNode);
                _probationBytes = Math.Max(0L, _probationBytes - node.EstimatedBytes);
                node.IsProtected = true;
                node.ListNode = _protected.AddFirst(node);
                _protectedBytes += node.EstimatedBytes;
                DemoteProtectedOverflowLocked(node);
            }
            else if (!ReferenceEquals(_probation.First, node.ListNode))
            {
                _probation.Remove(node.ListNode);
                _probation.AddFirst(node.ListNode);
            }
        }

        private void DemoteProtectedOverflowLocked(CacheNode? keepProtected)
        {
            while ((_protected.Count > _protectedMaxEntries
                    || (_maxEstimatedBytes > 0 && _protectedBytes > _protectedMaxBytes))
                   && _protected.Last != null)
            {
                var demoted = _protected.Last.Value;
                if (ReferenceEquals(demoted, keepProtected))
                {
                    if (_maxEstimatedBytes > 0 && _protectedBytes > _protectedMaxBytes && demoted.EstimatedBytes > _protectedMaxBytes)
                    {
                        _protected.RemoveLast();
                        _protectedBytes = Math.Max(0L, _protectedBytes - demoted.EstimatedBytes);
                        demoted.IsProtected = false;
                        demoted.ListNode = _probation.AddFirst(demoted);
                        _probationBytes += demoted.EstimatedBytes;
                    }
                    break;
                }

                _protected.RemoveLast();
                _protectedBytes = Math.Max(0L, _protectedBytes - demoted.EstimatedBytes);
                demoted.IsProtected = false;
                demoted.ListNode = _probation.AddFirst(demoted);
                _probationBytes += demoted.EstimatedBytes;
            }
        }

        private void IndexNodeLocked(CacheNode node)
        {
            if (!string.IsNullOrEmpty(node.SourceKey))
            {
                if (!_bySource.TryGetValue(node.SourceKey, out var set))
                {
                    set = new HashSet<AnimationTargetCacheKey>();
                    _bySource[node.SourceKey] = set;
                }

                set.Add(node.Key);
            }

            if (!string.IsNullOrEmpty(node.ProjectKey))
            {
                if (!_byProject.TryGetValue(node.ProjectKey, out var set))
                {
                    set = new HashSet<AnimationTargetCacheKey>();
                    _byProject[node.ProjectKey] = set;
                }

                set.Add(node.Key);
            }
        }

        private void UnindexNodeLocked(CacheNode node)
        {
            if (!string.IsNullOrEmpty(node.SourceKey)
                && _bySource.TryGetValue(node.SourceKey, out var sourceSet))
            {
                sourceSet.Remove(node.Key);
                if (sourceSet.Count == 0)
                {
                    _bySource.Remove(node.SourceKey);
                }
            }

            if (!string.IsNullOrEmpty(node.ProjectKey)
                && _byProject.TryGetValue(node.ProjectKey, out var projectSet))
            {
                projectSet.Remove(node.Key);
                if (projectSet.Count == 0)
                {
                    _byProject.Remove(node.ProjectKey);
                }
            }
        }

        private void CancelMatchingAsyncInFlightLocked(
            Func<InFlightEntry, bool> predicate,
            ref List<InFlightEntry>? entriesToCancel)
        {
            if (_inFlight.Count == 0)
            {
                return;
            }

            List<AnimationTargetCacheKey>? keysToRemove = null;
            foreach (var kv in _inFlight)
            {
                if (predicate(kv.Value))
                {
                    kv.Value.IsCancelling = true;
                    if (kv.Value.TryAddCtsRef())
                    {
                        entriesToCancel ??= new List<InFlightEntry>();
                        entriesToCancel.Add(kv.Value);
                    }

                    keysToRemove ??= new List<AnimationTargetCacheKey>();
                    keysToRemove.Add(kv.Key);
                }
            }

            if (keysToRemove != null)
            {
                for (int i = 0; i < keysToRemove.Count; i++)
                {
                    _inFlight.Remove(keysToRemove[i]);
                }
            }
        }

        private static void CancelAsyncEntries(List<InFlightEntry>? entriesToCancel)
        {
            if (entriesToCancel == null)
            {
                return;
            }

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

        private static void ReportMetrics(
            List<(string? ProjectKey, long Bytes)>? storeDeltas,
            List<(string? ProjectKey, long Bytes)>? evictedMetrics)
        {
            if (storeDeltas != null)
            {
                for (int i = 0; i < storeDeltas.Count; i++)
                {
                    if (storeDeltas[i].Bytes != 0)
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Animation, storeDeltas[i].ProjectKey, storeDeltas[i].Bytes);
                    }
                }
            }

            if (evictedMetrics != null)
            {
                for (int i = 0; i < evictedMetrics.Count; i++)
                {
                    var (evProject, evBytes) = evictedMetrics[i];
                    CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Animation, evProject, evBytes);
                    if (evBytes > 0)
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Animation, evProject, -evBytes);
                    }
                }
            }
        }

        private static void ReportResidentDeltas(List<(string? ProjectKey, long Bytes)>? deltas)
        {
            if (deltas == null)
            {
                return;
            }

            for (int i = 0; i < deltas.Count; i++)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Animation, deltas[i].ProjectKey, deltas[i].Bytes);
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
