#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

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

            public CacheEntry(SharedAssetCacheKey key, object? value, long estimatedBytes)
            {
                Key = key;
                Value = value;
                EstimatedBytes = estimatedBytes;
            }
        }

        private sealed class InFlightEntry
        {
            public readonly TaskCompletionSource<object?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object _gate = new();
        private readonly long _maxBytes;
        private readonly Dictionary<SharedAssetCacheKey, LinkedListNode<CacheEntry>> _entries = new(SharedAssetCacheKeyComparer.Instance);
        private readonly LinkedList<CacheEntry> _lru = new();
        private readonly Dictionary<SharedAssetCacheKey, InFlightEntry> _inFlight = new(SharedAssetCacheKeyComparer.Instance);
        private readonly HashSet<(SerializedFile SourceFile, long PathId)> _knownNormalMaps = new(NormalMapKeyComparer.Instance);

        private long _hits;
        private long _misses;
        private long _evictions;
        private long _currentEstimatedBytes;
        private long _peakEstimatedBytes;
        private bool _disposed;

        public SharedExportAssetCache(long maxBytes)
        {
            if (maxBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "Cache byte budget cannot be negative.");
            }

            _maxBytes = maxBytes;
        }

        public SharedExportAssetCache(MemoryBudgetTracker memoryBudget, double fractionOfExportBudget = 0.25)
        {
            ArgumentNullException.ThrowIfNull(memoryBudget);
            if (fractionOfExportBudget < 0.0 || fractionOfExportBudget > 1.0 || double.IsNaN(fractionOfExportBudget))
            {
                throw new ArgumentOutOfRangeException(nameof(fractionOfExportBudget), fractionOfExportBudget, "Fraction must be in [0, 1].");
            }

            long exportCap = memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export);
            _maxBytes = Math.Max(0L, (long)Math.Floor(exportCap * fractionOfExportBudget));
        }

        public long MaxBytes => _maxBytes;
        public long Hits => Interlocked.Read(ref _hits);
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
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
                {
                    TouchLocked(node);
                    Interlocked.Increment(ref _hits);
                    value = (T?)node.Value.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        public bool TryAdd<T>(SharedAssetCacheKey key, T value, long estimatedBytes)
        {
            long safeBytes = Math.Max(0L, estimatedBytes);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return StoreLocked(key, value, safeBytes);
            }
        }

        public T GetOrAdd<T>(SharedAssetCacheKey key, Func<T> factory, Func<T, long> sizeEstimator)
        {
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentNullException.ThrowIfNull(sizeEstimator);

            InFlightEntry? ownedFlight = null;
            InFlightEntry? waitFlight = null;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
                {
                    TouchLocked(node);
                    Interlocked.Increment(ref _hits);
                    return (T)node.Value.Value!;
                }

                if (_inFlight.TryGetValue(key, out waitFlight))
                {
                    Interlocked.Increment(ref _hits);
                }
                else
                {
                    ownedFlight = new InFlightEntry();
                    _inFlight.Add(key, ownedFlight);
                    Interlocked.Increment(ref _misses);
                }
            }

            if (waitFlight != null)
            {
                return (T)waitFlight.Completion.Task.GetAwaiter().GetResult()!;
            }

            return ExecuteOwnedSync(key, ownedFlight!, factory, sizeEstimator);
        }

        public async Task<T> GetOrAddAsync<T>(
            SharedAssetCacheKey key,
            Func<CancellationToken, Task<T>> factory,
            Func<T, long> sizeEstimator,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(factory);
            ArgumentNullException.ThrowIfNull(sizeEstimator);
            cancellationToken.ThrowIfCancellationRequested();

            InFlightEntry? ownedFlight = null;
            InFlightEntry? waitFlight = null;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
                {
                    TouchLocked(node);
                    Interlocked.Increment(ref _hits);
                    return (T)node.Value.Value!;
                }

                if (_inFlight.TryGetValue(key, out waitFlight))
                {
                    Interlocked.Increment(ref _hits);
                }
                else
                {
                    ownedFlight = new InFlightEntry();
                    _inFlight.Add(key, ownedFlight);
                    Interlocked.Increment(ref _misses);
                }
            }

            if (waitFlight != null)
            {
                object? shared = await waitFlight.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return (T)shared!;
            }

            return await ExecuteOwnedAsync(key, ownedFlight!, factory, sizeEstimator, cancellationToken).ConfigureAwait(false);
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

        public void Clear()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _entries.Clear();
                _lru.Clear();
                _knownNormalMaps.Clear();
                Interlocked.Exchange(ref _currentEstimatedBytes, 0L);
            }
        }

        public void Dispose()
        {
            List<IDisposable>? toDispose = null;
            List<InFlightEntry>? pendingFlights = null;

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
                    foreach (CacheEntry entry in _lru)
                    {
                        if (entry.Value is IDisposable disposable)
                        {
                            toDispose.Add(disposable);
                        }
                    }

                    _entries.Clear();
                    _lru.Clear();
                }

                if (_inFlight.Count > 0)
                {
                    pendingFlights = new List<InFlightEntry>(_inFlight.Values);
                    _inFlight.Clear();
                }

                _knownNormalMaps.Clear();
                Interlocked.Exchange(ref _currentEstimatedBytes, 0L);
            }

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
            Func<T, long> sizeEstimator)
        {
            bool hasProduced = false;
            bool handedOut = false;
            T value = default!;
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
                        StoreLocked(key, value, estimatedBytes);
                    }
                }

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
                flight.Completion.TrySetException(ex);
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
            CancellationToken cancellationToken)
        {
            bool hasProduced = false;
            bool handedOut = false;
            T value = default!;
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
                        StoreLocked(key, value, estimatedBytes);
                    }
                }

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
                flight.Completion.TrySetException(ex);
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
            long estimatedBytes)
        {
            if (_maxBytes == 0 || estimatedBytes > _maxBytes)
            {
                return false;
            }

            if (_entries.TryGetValue(key, out LinkedListNode<CacheEntry>? existing))
            {
                long oldBytes = existing.Value.EstimatedBytes;
                existing.Value.Value = value;
                existing.Value.EstimatedBytes = estimatedBytes;
                TouchLocked(existing);
                AdjustBytesLocked(estimatedBytes - oldBytes);
            }
            else
            {
                var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, value, estimatedBytes));
                _lru.AddFirst(node);
                _entries.Add(key, node);
                AdjustBytesLocked(estimatedBytes);
            }

            while (Interlocked.Read(ref _currentEstimatedBytes) > _maxBytes && _lru.Last != null)
            {
                LinkedListNode<CacheEntry> tail = _lru.Last;
                if (_lru.Count == 1 && SharedAssetCacheKeyComparer.Instance.Equals(tail.Value.Key, key))
                {
                    break;
                }

                _lru.RemoveLast();
                _entries.Remove(tail.Value.Key);
                AdjustBytesLocked(-tail.Value.EstimatedBytes);
                Interlocked.Increment(ref _evictions);
            }

            return true;
        }

        private void TouchLocked(LinkedListNode<CacheEntry> node)
        {
            if (!ReferenceEquals(_lru.First, node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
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
