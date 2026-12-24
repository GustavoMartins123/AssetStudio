#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Performance;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio
{
    /// <summary>
    /// Implemented by read-only file streams that can lend an active pooled <see cref="SafeFileHandle"/>
    /// for lock-free, position-free concurrent <see cref="RandomAccess"/> reads.
    /// </summary>
    internal interface IDirectHandleLeaseSource
    {
        string? SourceFilePath { get; }

        bool TryAcquireDirectHandleLease(
            long logicalOffset,
            out CentralFileHandlePool.HandleLease lease,
            out long physicalOffset);
    }

    /// <summary>
    /// Centralized process-wide (or test-scoped) LRU pool of OS <see cref="SafeFileHandle"/>s
    /// using an adaptive FD budget, per-entry open serialization, true LRU tail eviction, and
    /// file identity verification across reopen operations.
    /// </summary>
    internal sealed class CentralFileHandlePool : IDisposable
    {
        private static readonly CentralFileHandlePool s_default = new();

        internal static CentralFileHandlePool Default => s_default;

        internal sealed class PoolEntry : IDisposable
        {
            public readonly string Key;
            public readonly string FilePath;
            public readonly StorageIoProfile Profile;
            public readonly object OpenGate = new();
            public SafeFileHandle? Handle;
            public LinkedListNode<PoolEntry>? LruNode;
            public int OwnerCount;
            public int ActiveReads;
            public long ExpectedLength = -1;
            public long ExpectedLastWriteUtcTicks;
            public bool HasIdentity;
            public bool WasEverOpened;

            public PoolEntry(string key, string filePath, StorageIoProfile profile)
            {
                Key = key;
                FilePath = filePath;
                Profile = profile;
            }

            public void Dispose()
            {
                SafeFileHandle? handle = Interlocked.Exchange(ref Handle, null);
                if (handle != null)
                {
                    try
                    {
                        handle.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        internal readonly struct HandleLease : IDisposable
        {
            private readonly CentralFileHandlePool? _pool;
            private readonly PoolEntry? _entry;
            private readonly SafeFileHandle? _handle;

            internal HandleLease(CentralFileHandlePool pool, PoolEntry entry, SafeFileHandle handle)
            {
                _pool = pool;
                _entry = entry;
                _handle = handle;
            }

            public SafeFileHandle Handle => _handle ?? throw new ObjectDisposedException(nameof(HandleLease));
            public bool IsValid => _handle != null;

            public void Dispose()
            {
                var pool = _pool;
                var entry = _entry;
                if (pool != null && entry != null)
                {
                    pool.ReleaseLease(entry);
                }
            }
        }

        private readonly object _poolLock = new();
        private readonly Dictionary<string, PoolEntry> _entries = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly LinkedList<PoolEntry> _openLru = new();
        private int _maxOpenHandles;
        private int _openHandleCount;
        private long _evictionCount;
        private long _reopenCount;
        private int _disposed;

        internal CentralFileHandlePool(int? maxOpenHandles = null)
        {
            int initial = maxOpenHandles ?? StorageVolumeProfiler.GetAdaptiveMaxOpenFileHandles();
            _maxOpenHandles = Math.Max(4, initial);
        }

        public int MaxOpenHandles
        {
            get => Volatile.Read(ref _maxOpenHandles);
            set => SetMaxOpenHandles(value);
        }

        public int ActiveOpenHandleCount => Volatile.Read(ref _openHandleCount);

        public int RegisteredEntryCount
        {
            get
            {
                lock (_poolLock)
                {
                    return _entries.Count;
                }
            }
        }

        public long EvictionCount => Interlocked.Read(ref _evictionCount);

        public long ReopenCount => Interlocked.Read(ref _reopenCount);

        public void SetMaxOpenHandles(int value)
        {
            Volatile.Write(ref _maxOpenHandles, Math.Max(4, value));
            EvictExcessIdleHandles();
        }

        public void ResetAdaptiveMaxOpenHandles()
        {
            SetMaxOpenHandles(StorageVolumeProfiler.GetAdaptiveMaxOpenFileHandles());
        }

        public PoolEntry AcquireEntry(string filePath, long knownLength = -1)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            string key = NormalizePathKey(filePath);
            lock (_poolLock)
            {
                ThrowIfDisposed();
                if (_entries.TryGetValue(key, out var existing))
                {
                    existing.OwnerCount++;
                    if (knownLength >= 0 && !existing.HasIdentity && existing.ExpectedLength < 0)
                    {
                        existing.ExpectedLength = knownLength;
                    }
                    return existing;
                }
            }

            StorageIoProfile profile = StorageVolumeProfiler.GetProfileForPath(filePath);
            lock (_poolLock)
            {
                ThrowIfDisposed();
                if (_entries.TryGetValue(key, out var existing))
                {
                    existing.OwnerCount++;
                    if (knownLength >= 0 && !existing.HasIdentity && existing.ExpectedLength < 0)
                    {
                        existing.ExpectedLength = knownLength;
                    }
                    return existing;
                }

                var created = new PoolEntry(key, filePath, profile)
                {
                    OwnerCount = 1,
                    ExpectedLength = knownLength
                };
                _entries[key] = created;
                return created;
            }
        }

        public void RetainEntry(PoolEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            lock (_poolLock)
            {
                ThrowIfDisposed();
                if (entry.OwnerCount <= 0)
                {
                    throw new ObjectDisposedException(nameof(CentralFileHandlePool));
                }
                entry.OwnerCount++;
            }
        }

        public bool IsEntryOpen(PoolEntry entry)
        {
            lock (_poolLock)
            {
                return entry.Handle != null && !entry.Handle.IsClosed && !entry.Handle.IsInvalid;
            }
        }

        public HandleLease AcquireLease(PoolEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);

            lock (_poolLock)
            {
                ThrowIfDisposed();
                if (entry.OwnerCount <= 0)
                {
                    throw new ObjectDisposedException(nameof(CentralFileHandlePool));
                }

                if (entry.Handle != null && !entry.Handle.IsClosed && !entry.Handle.IsInvalid)
                {
                    entry.ActiveReads++;
                    PromoteToMruLocked(entry);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Metadata);
                    return new HandleLease(this, entry, entry.Handle);
                }
            }

            List<SafeFileHandle>? handlesToDispose = null;
            SafeFileHandle? leasedHandle = null;
            bool disposedBeforeAssign = false;

            lock (entry.OpenGate)
            {
                lock (_poolLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || entry.OwnerCount <= 0)
                    {
                        disposedBeforeAssign = true;
                    }
                    else if (entry.Handle != null && !entry.Handle.IsClosed && !entry.Handle.IsInvalid)
                    {
                        entry.ActiveReads++;
                        PromoteToMruLocked(entry);
                        leasedHandle = entry.Handle;
                    }
                }

                if (disposedBeforeAssign)
                {
                    throw new ObjectDisposedException(nameof(CentralFileHandlePool));
                }

                if (leasedHandle != null)
                {
                    return new HandleLease(this, entry, leasedHandle);
                }

                SafeFileHandle opened = File.OpenHandle(
                    entry.FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    entry.Profile.PreferredRandomOptions);

                try
                {
                    long actualLength = RandomAccess.GetLength(opened);
                    long actualWriteTicks = TryGetLastWriteUtcTicks(entry.FilePath);

                    if (entry.HasIdentity)
                    {
                        if (actualLength != entry.ExpectedLength
                            || (entry.ExpectedLastWriteUtcTicks > 0 && actualWriteTicks > 0 && actualWriteTicks != entry.ExpectedLastWriteUtcTicks))
                        {
                            throw new IOException(
                                $"Backing file '{entry.FilePath}' changed on disk since it was opened " +
                                $"(expected length {entry.ExpectedLength}, actual {actualLength}).");
                        }
                    }
                    else
                    {
                        if (entry.ExpectedLength >= 0 && actualLength != entry.ExpectedLength)
                        {
                            throw new IOException(
                                $"Backing file '{entry.FilePath}' length changed before open " +
                                $"(expected length {entry.ExpectedLength}, actual {actualLength}).");
                        }

                        entry.ExpectedLength = actualLength;
                        entry.ExpectedLastWriteUtcTicks = actualWriteTicks;
                        entry.HasIdentity = true;
                    }
                }
                catch
                {
                    opened.Dispose();
                    throw;
                }

                lock (_poolLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || entry.OwnerCount <= 0)
                    {
                        handlesToDispose = new List<SafeFileHandle>(1) { opened };
                        disposedBeforeAssign = true;
                    }
                    else if (entry.Handle != null && !entry.Handle.IsClosed && !entry.Handle.IsInvalid)
                    {
                        handlesToDispose = new List<SafeFileHandle>(1) { opened };
                        entry.ActiveReads++;
                        PromoteToMruLocked(entry);
                        leasedHandle = entry.Handle;
                    }
                    else
                    {
                        if (entry.LruNode != null && entry.LruNode.List == _openLru)
                        {
                            _openLru.Remove(entry.LruNode);
                            entry.LruNode = null;
                            Interlocked.Decrement(ref _openHandleCount);
                        }

                        if (entry.Handle != null)
                        {
                            handlesToDispose ??= new List<SafeFileHandle>(1);
                            handlesToDispose.Add(entry.Handle);
                        }

                        if (entry.WasEverOpened)
                        {
                            Interlocked.Increment(ref _reopenCount);
                        }

                        entry.WasEverOpened = true;
                        entry.Handle = opened;
                        entry.LruNode = _openLru.AddFirst(entry);
                        entry.ActiveReads++;
                        Interlocked.Increment(ref _openHandleCount);
                        leasedHandle = opened;
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Metadata);

                        EvictExcessIdleLocked(protectedEntry: entry, ref handlesToDispose);
                    }
                }
            }

            DisposeHandles(handlesToDispose);

            if (disposedBeforeAssign || leasedHandle == null)
            {
                throw new ObjectDisposedException(nameof(CentralFileHandlePool));
            }

            return new HandleLease(this, entry, leasedHandle);
        }

        public void ReleaseLease(PoolEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            List<SafeFileHandle>? handlesToDispose = null;

            lock (_poolLock)
            {
                if (entry.ActiveReads > 0)
                {
                    entry.ActiveReads--;
                }

                if (entry.ActiveReads == 0 && entry.OwnerCount <= 0)
                {
                    if (entry.Handle != null)
                    {
                        handlesToDispose = new List<SafeFileHandle>(1) { entry.Handle };
                        entry.Handle = null;
                        if (entry.LruNode != null && entry.LruNode.List == _openLru)
                        {
                            _openLru.Remove(entry.LruNode);
                            Interlocked.Decrement(ref _openHandleCount);
                        }
                        entry.LruNode = null;
                    }

                    RemoveEntryIfRegisteredLocked(entry);
                }
                else if (Volatile.Read(ref _openHandleCount) > Volatile.Read(ref _maxOpenHandles))
                {
                    EvictExcessIdleLocked(protectedEntry: null, ref handlesToDispose);
                }
            }

            DisposeHandles(handlesToDispose);
        }

        public void ReleaseEntry(PoolEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            SafeFileHandle? handleToDispose = null;

            lock (_poolLock)
            {
                if (entry.OwnerCount > 0)
                {
                    entry.OwnerCount--;
                }

                if (entry.OwnerCount <= 0 && entry.ActiveReads == 0)
                {
                    if (entry.Handle != null)
                    {
                        handleToDispose = entry.Handle;
                        entry.Handle = null;
                        if (entry.LruNode != null && entry.LruNode.List == _openLru)
                        {
                            _openLru.Remove(entry.LruNode);
                            Interlocked.Decrement(ref _openHandleCount);
                        }
                        entry.LruNode = null;
                    }

                    RemoveEntryIfRegisteredLocked(entry);
                }
            }

            if (handleToDispose != null)
            {
                try
                {
                    handleToDispose.Dispose();
                }
                catch
                {
                }
            }
        }

        public int TrimIdleHandles()
        {
            List<SafeFileHandle>? handlesToDispose = null;
            List<string>? staleKeys = null;

            lock (_poolLock)
            {
                var node = _openLru.Last;
                while (node != null)
                {
                    var prev = node.Previous;
                    PoolEntry candidate = node.Value;
                    if (candidate.ActiveReads == 0 && candidate.Handle != null)
                    {
                        _openLru.Remove(node);
                        candidate.LruNode = null;
                        handlesToDispose ??= new List<SafeFileHandle>();
                        handlesToDispose.Add(candidate.Handle);
                        candidate.Handle = null;
                        Interlocked.Decrement(ref _openHandleCount);

                        if (candidate.OwnerCount <= 0)
                        {
                            RemoveEntryIfRegisteredLocked(candidate);
                        }
                    }

                    node = prev;
                }

                foreach (var kv in _entries)
                {
                    PoolEntry entry = kv.Value;
                    if (entry.OwnerCount <= 0 && entry.ActiveReads == 0 && entry.Handle == null)
                    {
                        staleKeys ??= new List<string>();
                        staleKeys.Add(kv.Key);
                    }
                }

                if (staleKeys != null)
                {
                    for (int i = 0; i < staleKeys.Count; i++)
                    {
                        _entries.Remove(staleKeys[i]);
                    }
                }
            }

            DisposeHandles(handlesToDispose);
            return handlesToDispose?.Count ?? 0;
        }

        public void EvictExcessIdleHandles()
        {
            List<SafeFileHandle>? handlesToDispose = null;
            lock (_poolLock)
            {
                if (Volatile.Read(ref _openHandleCount) > Volatile.Read(ref _maxOpenHandles))
                {
                    EvictExcessIdleLocked(protectedEntry: null, ref handlesToDispose);
                }
            }

            DisposeHandles(handlesToDispose);
        }

        private void PromoteToMruLocked(PoolEntry entry)
        {
            if (entry.LruNode != null && entry.LruNode.List == _openLru && !ReferenceEquals(_openLru.First, entry.LruNode))
            {
                _openLru.Remove(entry.LruNode);
                _openLru.AddFirst(entry.LruNode);
            }
        }

        private void EvictExcessIdleLocked(PoolEntry? protectedEntry, ref List<SafeFileHandle>? handlesToDispose)
        {
            int limit = Volatile.Read(ref _maxOpenHandles);
            var node = _openLru.Last;
            while (Volatile.Read(ref _openHandleCount) > limit && node != null)
            {
                var prev = node.Previous;
                PoolEntry candidate = node.Value;
                if (!ReferenceEquals(candidate, protectedEntry) && candidate.ActiveReads == 0 && candidate.Handle != null)
                {
                    _openLru.Remove(node);
                    candidate.LruNode = null;
                    SafeFileHandle evicted = candidate.Handle;
                    candidate.Handle = null;
                    Interlocked.Decrement(ref _openHandleCount);
                    Interlocked.Increment(ref _evictionCount);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(AssetStudio.Caching.CacheCategory.Metadata);
                    handlesToDispose ??= new List<SafeFileHandle>(4);
                    handlesToDispose.Add(evicted);

                    if (candidate.OwnerCount <= 0)
                    {
                        RemoveEntryIfRegisteredLocked(candidate);
                    }
                }

                node = prev;
            }
        }

        private void RemoveEntryIfRegisteredLocked(PoolEntry entry)
        {
            if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            {
                _entries.Remove(entry.Key);
            }
        }

        private static void DisposeHandles(List<SafeFileHandle>? handles)
        {
            if (handles == null)
            {
                return;
            }

            for (int i = 0; i < handles.Count; i++)
            {
                try
                {
                    handles[i].Dispose();
                }
                catch
                {
                }
            }
        }

        private static long TryGetLastWriteUtcTicks(string filePath)
        {
            try
            {
                return File.GetLastWriteTimeUtc(filePath).Ticks;
            }
            catch
            {
                return 0;
            }
        }

        private static string NormalizePathKey(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(CentralFileHandlePool));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            List<SafeFileHandle>? handlesToDispose = null;
            lock (_poolLock)
            {
                var node = _openLru.First;
                while (node != null)
                {
                    var next = node.Next;
                    PoolEntry entry = node.Value;
                    _openLru.Remove(node);
                    entry.LruNode = null;
                    if (entry.Handle != null)
                    {
                        handlesToDispose ??= new List<SafeFileHandle>();
                        handlesToDispose.Add(entry.Handle);
                        entry.Handle = null;
                    }
                    node = next;
                }

                Volatile.Write(ref _openHandleCount, 0);
                _entries.Clear();
            }

            DisposeHandles(handlesToDispose);
        }
    }

    /// <summary>
    /// Seekable read-only stream backed by a <see cref="CentralFileHandlePool"/> entry with an
    /// independent 64-bit position and adaptive pooled read-ahead buffering. Retains zero OS file
    /// descriptors while idle or evicted and supports lock-free direct <see cref="RandomAccess"/> leases.
    /// </summary>
    internal sealed class RandomAccessFileStream : Stream, IIndependentPositionStream, IDirectHandleLeaseSource
    {
        private readonly CentralFileHandlePool _pool;
        private readonly CentralFileHandlePool.PoolEntry _entry;
        private readonly StorageIoProfile _ioProfile;
        private long _knownLength;
        private long _position;
        private byte[]? _readBuffer;
        private long _readBufferFilePos;
        private int _readBufferCount;
        private int _disposed;

        public RandomAccessFileStream(
            string filePath,
            long knownLength = -1,
            bool isCompressed = false)
            : this(CentralFileHandlePool.Default, filePath, knownLength, isCompressed)
        {
        }

        public RandomAccessFileStream(
            CentralFileHandlePool pool,
            string filePath,
            long knownLength = -1,
            bool isCompressed = false)
        {
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
            _entry = pool.AcquireEntry(filePath, knownLength);
            _ioProfile = isCompressed
                ? StorageVolumeProfiler.GetProfileForMedia(_entry.Profile.MediaKind, isCompressed: true)
                : _entry.Profile;
            _knownLength = knownLength;
        }

        private RandomAccessFileStream(
            CentralFileHandlePool pool,
            CentralFileHandlePool.PoolEntry entry,
            StorageIoProfile ioProfile,
            long knownLength)
        {
            _pool = pool;
            _pool.RetainEntry(entry);
            _entry = entry;
            _ioProfile = ioProfile;
            _knownLength = knownLength;
        }

        public string FilePath => _entry.FilePath;
        public StorageIoProfile IoProfile => _ioProfile;
        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                ThrowIfDisposed();
                long len = Volatile.Read(ref _knownLength);
                if (len >= 0)
                {
                    return len;
                }

                using var lease = _pool.AcquireLease(_entry);
                len = RandomAccess.GetLength(lease.Handle);
                Volatile.Write(ref _knownLength, len);
                return len;
            }
        }

        public override long Position
        {
            get => Volatile.Read(ref _position);
            set
            {
                ThrowIfDisposed();
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                Volatile.Write(ref _position, value);
            }
        }

        public bool TryAcquireDirectHandleLease(out CentralFileHandlePool.HandleLease lease)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                lease = default;
                return false;
            }

            try
            {
                lease = _pool.AcquireLease(_entry);
                return true;
            }
            catch (ObjectDisposedException)
            {
                lease = default;
                return false;
            }
        }

        string? IDirectHandleLeaseSource.SourceFilePath => FilePath;

        bool IDirectHandleLeaseSource.TryAcquireDirectHandleLease(
            long logicalOffset,
            out CentralFileHandlePool.HandleLease lease,
            out long physicalOffset)
        {
            physicalOffset = logicalOffset;
            return TryAcquireDirectHandleLease(out lease);
        }

        public Stream CloneWithIndependentPosition()
        {
            ThrowIfDisposed();
            return new RandomAccessFileStream(_pool, _entry, _ioProfile, Volatile.Read(ref _knownLength));
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (buffer.Length - offset < count)
            {
                throw new ArgumentException("Invalid offset and count for buffer length.");
            }

            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ThrowIfDisposed();
            if (buffer.IsEmpty)
            {
                return 0;
            }

            long pos = Volatile.Read(ref _position);
            int totalCopied = 0;
            int directThreshold = Math.Max(4096, _ioProfile.DirectReadThresholdBytes);
            int readAheadSize = Math.Max(4096, _ioProfile.RandomReadAheadBytes);

            while (totalCopied < buffer.Length)
            {
                int need = buffer.Length - totalCopied;

                byte[]? buf = _readBuffer;
                if (buf != null)
                {
                    long bufOffset = pos - _readBufferFilePos;
                    if ((ulong)bufOffset < (ulong)_readBufferCount)
                    {
                        int available = _readBufferCount - (int)bufOffset;
                        int take = Math.Min(need, available);
                        buf.AsSpan((int)bufOffset, take).CopyTo(buffer.Slice(totalCopied, take));
                        pos += take;
                        totalCopied += take;
                        continue;
                    }
                }

                if (need >= directThreshold)
                {
                    using var directLease = _pool.AcquireLease(_entry);
                    int read = RandomAccess.Read(directLease.Handle, buffer.Slice(totalCopied, need), pos);
                    if (read <= 0)
                    {
                        break;
                    }

                    if (PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
                    {
                        PerformanceMetricsHub.Default.RecordIoRead(read, 1);
                    }

                    pos += read;
                    totalCopied += read;
                    break;
                }

                if (buf == null)
                {
                    buf = ArrayPool<byte>.Shared.Rent(readAheadSize);
                    _readBuffer = buf;
                }

                int refillSize = Math.Min(readAheadSize, buf.Length);
                int filled;
                using (var lease = _pool.AcquireLease(_entry))
                {
                    filled = RandomAccess.Read(lease.Handle, buf.AsSpan(0, refillSize), pos);
                }

                if (filled > 0 && PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
                {
                    PerformanceMetricsHub.Default.RecordIoRead(filled, 1);
                }

                _readBufferFilePos = pos;
                _readBufferCount = filled;
                if (filled <= 0)
                {
                    break;
                }

                int copy = Math.Min(need, filled);
                buf.AsSpan(0, copy).CopyTo(buffer.Slice(totalCopied, copy));
                pos += copy;
                totalCopied += copy;
                if (filled < refillSize)
                {
                    break;
                }
            }

            Volatile.Write(ref _position, pos);
            return totalCopied;
        }

        public override int ReadByte()
        {
            ThrowIfDisposed();
            long pos = Volatile.Read(ref _position);
            byte[]? buf = _readBuffer;
            if (buf != null)
            {
                long bufOffset = pos - _readBufferFilePos;
                if ((ulong)bufOffset < (ulong)_readBufferCount)
                {
                    Volatile.Write(ref _position, pos + 1);
                    return buf[(int)bufOffset];
                }
            }

            Span<byte> single = stackalloc byte[1];
            return Read(single) == 1 ? single[0] : -1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return ValueTask.FromException<int>(new ObjectDisposedException(nameof(RandomAccessFileStream)));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            if (buffer.IsEmpty)
            {
                return ValueTask.FromResult(0);
            }

            long pos = Volatile.Read(ref _position);
            byte[]? buf = _readBuffer;
            if (buf != null)
            {
                long bufOffset = pos - _readBufferFilePos;
                if ((ulong)bufOffset < (ulong)_readBufferCount)
                {
                    int available = _readBufferCount - (int)bufOffset;
                    int take = Math.Min(buffer.Length, available);
                    buf.AsSpan((int)bufOffset, take).CopyTo(buffer.Span);
                    Volatile.Write(ref _position, pos + take);
                    return ValueTask.FromResult(take);
                }
            }

            return ReadAsyncSlow(buffer, pos, cancellationToken);
        }

        private async ValueTask<int> ReadAsyncSlow(Memory<byte> buffer, long pos, CancellationToken cancellationToken)
        {
            int directThreshold = Math.Max(4096, _ioProfile.DirectReadThresholdBytes);
            if (buffer.Length >= directThreshold)
            {
                using var directLease = _pool.AcquireLease(_entry);
                int read = await RandomAccess.ReadAsync(directLease.Handle, buffer, pos, cancellationToken).ConfigureAwait(false);
                if (read > 0)
                {
                    if (PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
                    {
                        PerformanceMetricsHub.Default.RecordIoRead(read, 1);
                    }
                    Volatile.Write(ref _position, pos + read);
                }
                return read;
            }

            int readAheadSize = Math.Max(4096, _ioProfile.RandomReadAheadBytes);
            byte[]? buf = _readBuffer;
            if (buf == null)
            {
                buf = ArrayPool<byte>.Shared.Rent(readAheadSize);
                _readBuffer = buf;
            }

            int refillSize = Math.Min(readAheadSize, buf.Length);
            int filled;
            using (var lease = _pool.AcquireLease(_entry))
            {
                filled = await RandomAccess.ReadAsync(lease.Handle, buf.AsMemory(0, refillSize), pos, cancellationToken).ConfigureAwait(false);
            }

            if (filled > 0 && PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
            {
                PerformanceMetricsHub.Default.RecordIoRead(filled, 1);
            }

            _readBufferFilePos = pos;
            _readBufferCount = filled;
            if (filled <= 0)
            {
                return 0;
            }

            int copy = Math.Min(buffer.Length, filled);
            buf.AsSpan(0, copy).CopyTo(buffer.Span);
            Volatile.Write(ref _position, pos + copy);
            return copy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (buffer.Length - offset < count)
            {
                throw new ArgumentException("Invalid offset and count for buffer length.");
            }

            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(Volatile.Read(ref _position) + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            Volatile.Write(ref _position, target);
            if (PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
            {
                PerformanceMetricsHub.Default.RecordIoSeek(1);
            }
            return target;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RandomAccessFileStream));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
            {
                byte[]? buf = Interlocked.Exchange(ref _readBuffer, null);
                _readBufferCount = 0;
                if (buf != null)
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                _pool.ReleaseEntry(_entry);
            }

            base.Dispose(disposing);
        }
    }
}
