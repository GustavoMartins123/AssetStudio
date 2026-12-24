#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Caching;

namespace AssetStudio.BatchExport
{
    /// <summary>
    /// Identity key for session-scoped cached export assets, matching source files by reference
    /// so distinct files sharing a filename never collide.
    /// </summary>
    public readonly record struct SharedAssetCacheKey(SerializedFile? SourceFile, long PathId, string Variant);

    /// <summary>
    /// Reference-aware equality comparer for <see cref="SharedAssetCacheKey"/>.
    /// </summary>
    public sealed class SharedAssetCacheKeyComparer : IEqualityComparer<SharedAssetCacheKey>
    {
        public static SharedAssetCacheKeyComparer Instance { get; } = new();

        public bool Equals(SharedAssetCacheKey x, SharedAssetCacheKey y) =>
            ReferenceEquals(x.SourceFile, y.SourceFile)
            && x.PathId == y.PathId
            && string.Equals(x.Variant ?? string.Empty, y.Variant ?? string.Empty, StringComparison.Ordinal);

        public int GetHashCode(SharedAssetCacheKey obj) =>
            HashCode.Combine(
                obj.SourceFile != null ? RuntimeHelpers.GetHashCode(obj.SourceFile) : 0,
                obj.PathId,
                StringComparer.Ordinal.GetHashCode(obj.Variant ?? string.Empty));
    }

    /// <summary>
    /// Session-scoped, byte-bounded LRU cache with concurrent in-flight deduplication and
    /// lightweight normal-map reference flags keyed by <see cref="SerializedFile"/> reference and path ID.
    /// Raw cached entries are returned without reference counting, so LRU eviction and replacement drop
    /// references without disposing them; remaining disposable entries are disposed only on session <see cref="Dispose"/>.
    /// </summary>
    public sealed class SharedExportAssetCache : IDisposable
    {
        private sealed class NormalMapKeyComparer : IEqualityComparer<(SerializedFile SourceFile, long PathId)>
        {
            public static readonly NormalMapKeyComparer Instance = new();

            public bool Equals((SerializedFile SourceFile, long PathId) x, (SerializedFile SourceFile, long PathId) y) =>
                ReferenceEquals(x.SourceFile, y.SourceFile) && x.PathId == y.PathId;

            public int GetHashCode((SerializedFile SourceFile, long PathId) obj) =>
                HashCode.Combine(RuntimeHelpers.GetHashCode(obj.SourceFile), obj.PathId);
        }

        private sealed class CacheEntry
        {
            public readonly SharedAssetCacheKey Key;
            public object? Value;
            public long EstimatedBytes;
            public string? SourceKey;
            public string? ProjectKey;
            public bool IsProtected;
            public LinkedListNode<CacheEntry>? ListNode;

            public CacheEntry(SharedAssetCacheKey key, object? value, long estimatedBytes, string? sourceKey, string? projectKey)
            {
                Key = key;
                Value = value;
                EstimatedBytes = estimatedBytes;
                SourceKey = sourceKey;
                ProjectKey = projectKey;
            }
        }

        private sealed class InFlightEntry
        {
            public readonly TaskCompletionSource<object?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object _gate = new();
        private readonly long _maxBytes;
        private readonly long _probationMaxBytes;
        private readonly long _protectedMaxBytes;
        private readonly CacheCategory _telemetryCategory;
        private readonly Dictionary<SharedAssetCacheKey, CacheEntry> _entries = new(SharedAssetCacheKeyComparer.Instance);
        private readonly LinkedList<CacheEntry> _probation = new();
        private readonly LinkedList<CacheEntry> _protected = new();
        private readonly Dictionary<string, HashSet<SharedAssetCacheKey>> _bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<SharedAssetCacheKey>> _byProject = new(StringComparer.Ordinal);
        private readonly Dictionary<SharedAssetCacheKey, InFlightEntry> _inFlight = new(SharedAssetCacheKeyComparer.Instance);
        private readonly HashSet<(SerializedFile SourceFile, long PathId)> _knownNormalMaps = new(NormalMapKeyComparer.Instance);

        private long _probationBytes;
        private long _protectedBytes;
        private long _hits;
        private long _coalescedHits;
        private long _misses;
        private long _evictions;
        private long _currentEstimatedBytes;
        private long _peakEstimatedBytes;
        private bool _disposed;

        public SharedExportAssetCache(long maxBytes)
            : this(maxBytes, CacheCategory.Geometry)
        {
        }

        public SharedExportAssetCache(long maxBytes, CacheCategory telemetryCategory)
        {
            if (maxBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "Cache byte budget cannot be negative.");
            }

            _maxBytes = maxBytes;
            _telemetryCategory = telemetryCategory;
            if (_maxBytes > 1)
            {
                _probationMaxBytes = Math.Clamp((long)Math.Round(_maxBytes * 0.25), 1L, _maxBytes - 1L);
                _protectedMaxBytes = _maxBytes - _probationMaxBytes;
            }
            else
            {
                _probationMaxBytes = _maxBytes;
                _protectedMaxBytes = 0;
            }
        }

        public SharedExportAssetCache(MemoryBudgetTracker memoryBudget, double fractionOfExportBudget = 0.25)
            : this(ComputeBudgetBytes(memoryBudget, fractionOfExportBudget), CacheCategory.Geometry)
        {
        }

        private static long ComputeBudgetBytes(MemoryBudgetTracker memoryBudget, double fractionOfExportBudget)
        {
            ArgumentNullException.ThrowIfNull(memoryBudget);
            if (fractionOfExportBudget < 0.0 || fractionOfExportBudget > 1.0 || double.IsNaN(fractionOfExportBudget))
            {
                throw new ArgumentOutOfRangeException(nameof(fractionOfExportBudget), fractionOfExportBudget, "Fraction must be in [0, 1].");
            }

            long exportCap = memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export);
            return Math.Max(0L, (long)Math.Floor(exportCap * fractionOfExportBudget));
        }

        public long MaxBytes => _maxBytes;
        public long Hits => Interlocked.Read(ref _hits);
        public long CoalescedHits => Interlocked.Read(ref _coalescedHits);
        public long Misses => Interlocked.Read(ref _misses);
        public long Evictions => Interlocked.Read(ref _evictions);
        public long CurrentEstimatedBytes => Interlocked.Read(ref _currentEstimatedBytes);
        public long PeakEstimatedBytes => Interlocked.Read(ref _peakEstimatedBytes);

        public int EntryCount
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        public bool TryGet<T>(SharedAssetCacheKey key, out T? value)
        {
            string? projectKey = null;
            bool hit = false;
            value = default;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(key, out CacheEntry? entry))
                {
                    TouchLocked(entry);
                    Interlocked.Increment(ref _hits);
                    projectKey = entry.ProjectKey;
                    value = (T?)entry.Value;
                    hit = true;
                }
            }

            if (hit)
            {
                CacheCoordinatorRegistry.Default.RecordHit(_telemetryCategory, projectKey);
            }

            return hit;
        }

        public bool TryAdd<T>(SharedAssetCacheKey key, T value, long estimatedBytes)
            => TryAdd(key, value, estimatedBytes, sourceKey: null, projectKey: null);

        public bool TryAdd<T>(SharedAssetCacheKey key, T value, long estimatedBytes, string? sourceKey, string? projectKey = null)
        {
            long safeBytes = Math.Max(0L, estimatedBytes);
            List<(string? ProjectKey, long Bytes)>? evicted = null;
            long deltaForStore;
            bool stored;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                stored = StoreLocked(key, value, safeBytes, sourceKey, projectKey, out deltaForStore, out evicted);
            }

            ReportMutations(projectKey, deltaForStore, evicted);
            return stored;
        }

        public T GetOrAdd<T>(SharedAssetCacheKey key, Func<T> factory, Func<T, long> sizeEstimator)
            => GetOrAdd(key, factory, sizeEstimator, sourceKey: null, projectKey: null);

        public T GetOrAdd<T>(
            SharedAssetCacheKey key,
            Func<T> factory,
            Func<T, long> sizeEstimator,
            string? sourceKey,
            string? projectKey = null)
        {
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentNullException.ThrowIfNull(sizeEstimator);

            InFlightEntry? ownedFlight = null;
            InFlightEntry? waitFlight = null;
            bool cacheHit = false;
            string? hitProjectKey = null;
            T hitValue = default!;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(key, out CacheEntry? entry))
                {
                    TouchLocked(entry);
                    Interlocked.Increment(ref _hits);
                    cacheHit = true;
                    hitProjectKey = entry.ProjectKey;
                    hitValue = (T)entry.Value!;
                }
                else if (_inFlight.TryGetValue(key, out waitFlight))
                {
                    Interlocked.Increment(ref _hits);
                    Interlocked.Increment(ref _coalescedHits);
                }
                else
                {
                    ownedFlight = new InFlightEntry();
                    _inFlight.Add(key, ownedFlight);
                    Interlocked.Increment(ref _misses);
                }
            }

            if (cacheHit)
            {
                CacheCoordinatorRegistry.Default.RecordHit(_telemetryCategory, hitProjectKey);
                return hitValue;
            }

            if (waitFlight != null)
            {
                return (T)waitFlight.Completion.Task.GetAwaiter().GetResult()!;
            }

            CacheCoordinatorRegistry.Default.RecordMiss(_telemetryCategory, projectKey);
            return ExecuteOwnedSync(key, ownedFlight!, factory, sizeEstimator, sourceKey, projectKey);
        }

        public Task<T> GetOrAddAsync<T>(
            SharedAssetCacheKey key,
            Func<CancellationToken, Task<T>> factory,
            Func<T, long> sizeEstimator,
            CancellationToken cancellationToken = default)
            => GetOrAddAsync(key, factory, sizeEstimator, sourceKey: null, projectKey: null, cancellationToken);

        public async Task<T> GetOrAddAsync<T>(
            SharedAssetCacheKey key,
            Func<CancellationToken, Task<T>> factory,
            Func<T, long> sizeEstimator,
            string? sourceKey,
            string? projectKey = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentNullException.ThrowIfNull(sizeEstimator);
            cancellationToken.ThrowIfCancellationRequested();

            InFlightEntry? ownedFlight = null;
            InFlightEntry? waitFlight = null;
            bool cacheHit = false;
            string? hitProjectKey = null;
            T hitValue = default!;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(key, out CacheEntry? entry))
                {
                    TouchLocked(entry);
                    Interlocked.Increment(ref _hits);
                    cacheHit = true;
                    hitProjectKey = entry.ProjectKey;
                    hitValue = (T)entry.Value!;
                }
                else if (_inFlight.TryGetValue(key, out waitFlight))
                {
                    Interlocked.Increment(ref _hits);
                    Interlocked.Increment(ref _coalescedHits);
                }
                else
                {
                    ownedFlight = new InFlightEntry();
                    _inFlight.Add(key, ownedFlight);
                    Interlocked.Increment(ref _misses);
                }
            }

            if (cacheHit)
            {
                CacheCoordinatorRegistry.Default.RecordHit(_telemetryCategory, hitProjectKey);
                return hitValue;
            }

            if (waitFlight != null)
            {
                object? shared = await waitFlight.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return (T)shared!;
            }

            CacheCoordinatorRegistry.Default.RecordMiss(_telemetryCategory, projectKey);
            return await ExecuteOwnedAsync(key, ownedFlight!, factory, sizeEstimator, sourceKey, projectKey, cancellationToken).ConfigureAwait(false);
        }

        public byte[] GetOrAddBytes(
            SerializedFile? sourceFile,
            long pathId,
            string variant,
            Func<byte[]> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            var key = new SharedAssetCacheKey(sourceFile, pathId, variant);
            return GetOrAdd(key, factory, static bytes => bytes != null ? bytes.LongLength : 0L);
        }

        public Task<byte[]> GetOrAddBytesAsync(
            SerializedFile? sourceFile,
            long pathId,
            string variant,
            Func<CancellationToken, Task<byte[]>> factory,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(factory);
            var key = new SharedAssetCacheKey(sourceFile, pathId, variant);
            return GetOrAddAsync(key, factory, static bytes => bytes != null ? bytes.LongLength : 0L, cancellationToken);
        }

        public ImportedFlatMeshData GetOrAddFlatMesh(
            SerializedFile? sourceFile,
            long pathId,
            string variant,
            Func<ImportedFlatMeshData> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            var key = new SharedAssetCacheKey(sourceFile, pathId, variant);
            return GetOrAdd(key, factory, static mesh => mesh != null ? mesh.EstimateByteSize() : 0L);
        }

        public Task<ImportedFlatMeshData> GetOrAddFlatMeshAsync(
            SerializedFile? sourceFile,
            long pathId,
            string variant,
            Func<CancellationToken, Task<ImportedFlatMeshData>> factory,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(factory);
            var key = new SharedAssetCacheKey(sourceFile, pathId, variant);
            return GetOrAddAsync(key, factory, static mesh => mesh != null ? mesh.EstimateByteSize() : 0L, cancellationToken);
        }

        public void MarkNormalMap(SerializedFile? sourceFile, long pathId)
        {
            if (sourceFile == null)
            {
                return;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _knownNormalMaps.Add((sourceFile, pathId));
            }
        }

        public bool IsKnownNormalMap(SerializedFile? sourceFile, long pathId)
        {
            if (sourceFile == null)
            {
                return false;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                return _knownNormalMaps.Contains((sourceFile, pathId));
            }
        }

        public int InvalidateBySource(string sourceKey)
        {
            if (string.IsNullOrEmpty(sourceKey))
            {
                return 0;
            }

            int removed = 0;
            List<(string? ProjectKey, long Bytes)>? removedEntries = null;
            lock (_gate)
            {
                if (_disposed || !_bySource.Remove(sourceKey, out HashSet<SharedAssetCacheKey>? keys))
                {
                    return 0;
                }

                foreach (SharedAssetCacheKey key in new List<SharedAssetCacheKey>(keys))
                {
                    if (_entries.TryGetValue(key, out CacheEntry? entry))
                    {
                        RemoveEntryLocked(entry, countAsEviction: false, ref removedEntries);
                        removed++;
                    }
                }
            }

            ReportRemovals(removedEntries);
            return removed;
        }

        public int InvalidateByProject(string projectKey)
        {
            if (string.IsNullOrEmpty(projectKey))
            {
                return 0;
            }

            int removed = 0;
            List<(string? ProjectKey, long Bytes)>? removedEntries = null;
            lock (_gate)
            {
                if (_disposed || !_byProject.Remove(projectKey, out HashSet<SharedAssetCacheKey>? keys))
                {
                    return 0;
                }

                foreach (SharedAssetCacheKey key in new List<SharedAssetCacheKey>(keys))
                {
                    if (_entries.TryGetValue(key, out CacheEntry? entry))
                    {
                        RemoveEntryLocked(entry, countAsEviction: false, ref removedEntries);
                        removed++;
                    }
                }
            }

            ReportRemovals(removedEntries);
            return removed;
        }

        public void Clear()
        {
            List<(string? ProjectKey, long Bytes)>? removedEntries = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                CollectResidentDeltasLocked(ref removedEntries);
                _entries.Clear();
                _probation.Clear();
                _protected.Clear();
                _bySource.Clear();
                _byProject.Clear();
                _knownNormalMaps.Clear();
                _probationBytes = 0;
                _protectedBytes = 0;
                Interlocked.Exchange(ref _currentEstimatedBytes, 0L);
            }

            ReportRemovals(removedEntries);
        }

        public void Dispose()
        {
            List<IDisposable>? toDispose = null;
            List<InFlightEntry>? pendingFlights = null;
            List<(string? ProjectKey, long Bytes)>? removedEntries = null;

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                if (_entries.Count > 0)
                {
                    toDispose = new List<IDisposable>();
                    CollectResidentDeltasLocked(ref removedEntries);
                    foreach (CacheEntry entry in _entries.Values)
                    {
                        if (entry.Value is IDisposable disposable)
                        {
                            toDispose.Add(disposable);
                        }
                    }

                    _entries.Clear();
                    _probation.Clear();
                    _protected.Clear();
                    _bySource.Clear();
                    _byProject.Clear();
                    _probationBytes = 0;
                    _protectedBytes = 0;
                }

                if (_inFlight.Count > 0)
                {
                    pendingFlights = new List<InFlightEntry>(_inFlight.Values);
                    _inFlight.Clear();
                }

                _knownNormalMaps.Clear();
                Interlocked.Exchange(ref _currentEstimatedBytes, 0L);
            }

            ReportRemovals(removedEntries);

            if (pendingFlights != null)
            {
                var ex = new ObjectDisposedException(nameof(SharedExportAssetCache));
                for (int i = 0; i < pendingFlights.Count; i++)
                {
                    pendingFlights[i].Completion.TrySetException(ex);
                }
            }

            DisposeAll(toDispose);
        }

        private T ExecuteOwnedSync<T>(
            SharedAssetCacheKey key,
            InFlightEntry flight,
            Func<T> factory,
            Func<T, long> sizeEstimator,
            string? sourceKey,
            string? projectKey)
        {
            bool hasProduced = false;
            bool handedOut = false;
            T value = default!;
            long deltaForStore = 0;
            List<(string? ProjectKey, long Bytes)>? evicted = null;
            try
            {
                value = factory();
                hasProduced = true;
                long estimatedBytes = Math.Max(0L, sizeEstimator(value));
                bool disposeProduced = false;

                lock (_gate)
                {
                    _inFlight.Remove(key);
                    if (_disposed)
                    {
                        disposeProduced = value is IDisposable;
                    }
                    else
                    {
                        StoreLocked(key, value, estimatedBytes, sourceKey, projectKey, out deltaForStore, out evicted);
                    }
                }

                ReportMutations(projectKey, deltaForStore, evicted);

                if (disposeProduced)
                {
                    var disposedEx = new ObjectDisposedException(nameof(SharedExportAssetCache));
                    flight.Completion.TrySetException(disposedEx);
                    throw disposedEx;
                }

                handedOut = true;
                flight.Completion.TrySetResult(value);
                return value;
            }
            catch (OperationCanceledException oce)
            {
                RemoveInFlight(key);
                flight.Completion.TrySetCanceled(oce.CancellationToken);
                throw;
            }
            catch (Exception ex)
            {
                RemoveInFlight(key);
                if (flight.Completion.TrySetException(ex))
                {
                    _ = flight.Completion.Task.Exception;
                }
                throw;
            }
            finally
            {
                if (hasProduced && !handedOut && value is IDisposable disposable)
                {
                    try
                    {
                        disposable.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private async Task<T> ExecuteOwnedAsync<T>(
            SharedAssetCacheKey key,
            InFlightEntry flight,
            Func<CancellationToken, Task<T>> factory,
            Func<T, long> sizeEstimator,
            string? sourceKey,
            string? projectKey,
            CancellationToken cancellationToken)
        {
            bool hasProduced = false;
            bool handedOut = false;
            T value = default!;
            long deltaForStore = 0;
            List<(string? ProjectKey, long Bytes)>? evicted = null;
            try
            {
                value = await factory(cancellationToken).ConfigureAwait(false);
                hasProduced = true;
                long estimatedBytes = Math.Max(0L, sizeEstimator(value));
                bool disposeProduced = false;

                lock (_gate)
                {
                    _inFlight.Remove(key);
                    if (_disposed)
                    {
                        disposeProduced = value is IDisposable;
                    }
                    else
                    {
                        StoreLocked(key, value, estimatedBytes, sourceKey, projectKey, out deltaForStore, out evicted);
                    }
                }

                ReportMutations(projectKey, deltaForStore, evicted);

                if (disposeProduced)
                {
                    var disposedEx = new ObjectDisposedException(nameof(SharedExportAssetCache));
                    flight.Completion.TrySetException(disposedEx);
                    throw disposedEx;
                }

                handedOut = true;
                flight.Completion.TrySetResult(value);
                return value;
            }
            catch (OperationCanceledException oce)
            {
                RemoveInFlight(key);
                flight.Completion.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : cancellationToken);
                throw;
            }
            catch (Exception ex)
            {
                RemoveInFlight(key);
                if (flight.Completion.TrySetException(ex))
                {
                    _ = flight.Completion.Task.Exception;
                }
                throw;
            }
            finally
            {
                if (hasProduced && !handedOut && value is IDisposable disposable)
                {
                    try
                    {
                        disposable.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private void RemoveInFlight(SharedAssetCacheKey key)
        {
            lock (_gate)
            {
                _inFlight.Remove(key);
            }
        }

        private bool StoreLocked<T>(
            SharedAssetCacheKey key,
            T value,
            long estimatedBytes,
            string? sourceKey,
            string? projectKey,
            out long deltaForStore,
            out List<(string? ProjectKey, long Bytes)>? evicted)
        {
            deltaForStore = 0;
            evicted = null;
            if (_maxBytes == 0 || estimatedBytes > _maxBytes)
            {
                return false;
            }

            bool replacing = _entries.TryGetValue(key, out CacheEntry? existing);

            if (replacing)
            {
                long oldBytes = existing!.EstimatedBytes;
                string? oldProjectKey = existing.ProjectKey;
                UnindexEntryLocked(existing);
                existing.Value = value;
                existing.EstimatedBytes = estimatedBytes;
                existing.SourceKey = sourceKey;
                existing.ProjectKey = projectKey;
                IndexEntryLocked(existing);

                if (existing.IsProtected)
                {
                    _protectedBytes = Math.Max(0L, _protectedBytes - oldBytes + estimatedBytes);
                }
                else
                {
                    _probationBytes = Math.Max(0L, _probationBytes - oldBytes + estimatedBytes);
                }

                TouchLocked(existing);
                deltaForStore = estimatedBytes - oldBytes;
                AdjustBytesLocked(deltaForStore);
                if (!string.Equals(oldProjectKey, projectKey, StringComparison.Ordinal))
                {
                    if (oldBytes > 0)
                    {
                        evicted ??= new List<(string? ProjectKey, long Bytes)>();
                        evicted.Add((oldProjectKey, -oldBytes));
                    }

                    deltaForStore = estimatedBytes;
                }
            }
            else
            {
                var entry = new CacheEntry(key, value, estimatedBytes, sourceKey, projectKey);
                entry.ListNode = _probation.AddFirst(entry);
                _entries.Add(key, entry);
                IndexEntryLocked(entry);
                _probationBytes += estimatedBytes;
                deltaForStore = estimatedBytes;
                AdjustBytesLocked(estimatedBytes);
            }

            while (Interlocked.Read(ref _currentEstimatedBytes) > _maxBytes)
            {
                CacheEntry? victim = null;
                if (_probation.Last != null)
                {
                    var probNode = _probation.Last;
                    if (SharedAssetCacheKeyComparer.Instance.Equals(probNode.Value.Key, key))
                    {
                        probNode = probNode.Previous;
                    }

                    if (probNode != null)
                    {
                        victim = probNode.Value;
                    }
                }

                if (victim == null && _protected.Last != null)
                {
                    var protNode = _protected.Last;
                    if (SharedAssetCacheKeyComparer.Instance.Equals(protNode.Value.Key, key))
                    {
                        protNode = protNode.Previous;
                    }

                    if (protNode != null)
                    {
                        victim = protNode.Value;
                    }
                }

                if (victim == null)
                {
                    break;
                }

                RemoveEntryLocked(victim, countAsEviction: true, ref evicted);
            }

            return true;
        }

        private void RemoveEntryLocked(
            CacheEntry entry,
            bool countAsEviction,
            ref List<(string? ProjectKey, long Bytes)>? removedEntries)
        {
            if (entry.ListNode != null)
            {
                if (entry.IsProtected)
                {
                    _protected.Remove(entry.ListNode);
                    _protectedBytes = Math.Max(0L, _protectedBytes - entry.EstimatedBytes);
                }
                else
                {
                    _probation.Remove(entry.ListNode);
                    _probationBytes = Math.Max(0L, _probationBytes - entry.EstimatedBytes);
                }

                entry.ListNode = null;
            }

            _entries.Remove(entry.Key);
            UnindexEntryLocked(entry);
            AdjustBytesLocked(-entry.EstimatedBytes);

            if (countAsEviction)
            {
                Interlocked.Increment(ref _evictions);
                removedEntries ??= new List<(string? ProjectKey, long Bytes)>();
                removedEntries.Add((entry.ProjectKey, entry.EstimatedBytes));
            }
            else if (entry.EstimatedBytes > 0)
            {
                removedEntries ??= new List<(string? ProjectKey, long Bytes)>();
                removedEntries.Add((entry.ProjectKey, -entry.EstimatedBytes));
            }
        }

        private void TouchLocked(CacheEntry entry)
        {
            if (entry.ListNode == null)
            {
                return;
            }

            if (entry.IsProtected)
            {
                if (!ReferenceEquals(_protected.First, entry.ListNode))
                {
                    _protected.Remove(entry.ListNode);
                    _protected.AddFirst(entry.ListNode);
                }

                DemoteProtectedOverflowLocked(entry);
                return;
            }

            if (_protectedMaxBytes > 0 && entry.EstimatedBytes <= _protectedMaxBytes)
            {
                _probation.Remove(entry.ListNode);
                _probationBytes = Math.Max(0L, _probationBytes - entry.EstimatedBytes);
                entry.IsProtected = true;
                entry.ListNode = _protected.AddFirst(entry);
                _protectedBytes += entry.EstimatedBytes;
                DemoteProtectedOverflowLocked(entry);
            }
            else if (!ReferenceEquals(_probation.First, entry.ListNode))
            {
                _probation.Remove(entry.ListNode);
                _probation.AddFirst(entry.ListNode);
            }
        }

        private void DemoteProtectedOverflowLocked(CacheEntry? keepProtected)
        {
            while (_protectedBytes > _protectedMaxBytes && _protected.Last != null)
            {
                CacheEntry demoted = _protected.Last.Value;
                if (ReferenceEquals(demoted, keepProtected))
                {
                    if (_protectedBytes > _protectedMaxBytes && demoted.EstimatedBytes > _protectedMaxBytes)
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

        private void IndexEntryLocked(CacheEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.SourceKey))
            {
                if (!_bySource.TryGetValue(entry.SourceKey, out HashSet<SharedAssetCacheKey>? set))
                {
                    set = new HashSet<SharedAssetCacheKey>(SharedAssetCacheKeyComparer.Instance);
                    _bySource[entry.SourceKey] = set;
                }

                set.Add(entry.Key);
            }

            if (!string.IsNullOrEmpty(entry.ProjectKey))
            {
                if (!_byProject.TryGetValue(entry.ProjectKey, out HashSet<SharedAssetCacheKey>? set))
                {
                    set = new HashSet<SharedAssetCacheKey>(SharedAssetCacheKeyComparer.Instance);
                    _byProject[entry.ProjectKey] = set;
                }

                set.Add(entry.Key);
            }
        }

        private void UnindexEntryLocked(CacheEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.SourceKey)
                && _bySource.TryGetValue(entry.SourceKey, out HashSet<SharedAssetCacheKey>? sourceSet))
            {
                sourceSet.Remove(entry.Key);
                if (sourceSet.Count == 0)
                {
                    _bySource.Remove(entry.SourceKey);
                }
            }

            if (!string.IsNullOrEmpty(entry.ProjectKey)
                && _byProject.TryGetValue(entry.ProjectKey, out HashSet<SharedAssetCacheKey>? projectSet))
            {
                projectSet.Remove(entry.Key);
                if (projectSet.Count == 0)
                {
                    _byProject.Remove(entry.ProjectKey);
                }
            }
        }

        private void CollectResidentDeltasLocked(ref List<(string? ProjectKey, long Bytes)>? deltas)
        {
            foreach (CacheEntry entry in _entries.Values)
            {
                if (entry.EstimatedBytes > 0)
                {
                    deltas ??= new List<(string? ProjectKey, long Bytes)>();
                    deltas.Add((entry.ProjectKey, -entry.EstimatedBytes));
                }
            }
        }

        private void ReportMutations(string? projectKey, long deltaForStore, List<(string? ProjectKey, long Bytes)>? evicted)
        {
            if (deltaForStore != 0)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(_telemetryCategory, projectKey, deltaForStore);
            }

            if (evicted != null)
            {
                for (int i = 0; i < evicted.Count; i++)
                {
                    (string? evProject, long evBytes) = evicted[i];
                    if (evBytes < 0)
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(_telemetryCategory, evProject, evBytes);
                        continue;
                    }

                    CacheCoordinatorRegistry.Default.RecordEviction(_telemetryCategory, evProject, evBytes);
                    if (evBytes > 0)
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(_telemetryCategory, evProject, -evBytes);
                    }
                }
            }
        }

        private void ReportRemovals(List<(string? ProjectKey, long Bytes)>? removedEntries)
        {
            if (removedEntries == null)
            {
                return;
            }

            for (int i = 0; i < removedEntries.Count; i++)
            {
                (string? projectKey, long signedBytes) = removedEntries[i];
                long delta = signedBytes < 0 ? signedBytes : -signedBytes;
                if (delta != 0)
                {
                    CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(_telemetryCategory, projectKey, delta);
                }
            }
        }

        private void AdjustBytesLocked(long delta)
        {
            long current = Interlocked.Read(ref _currentEstimatedBytes);
            long updated;
            if (delta > 0 && current > long.MaxValue - delta)
            {
                updated = long.MaxValue;
            }
            else
            {
                updated = current + delta;
                if (updated < 0)
                {
                    updated = 0;
                }
            }

            Interlocked.Exchange(ref _currentEstimatedBytes, updated);
            long peak = Interlocked.Read(ref _peakEstimatedBytes);
            if (updated > peak)
            {
                Interlocked.Exchange(ref _peakEstimatedBytes, updated);
            }
        }

        private static void DisposeAll(List<IDisposable>? items)
        {
            if (items == null)
            {
                return;
            }

            for (int i = 0; i < items.Count; i++)
            {
                try
                {
                    items[i].Dispose();
                }
                catch
                {
                }
            }
        }
    }
}
