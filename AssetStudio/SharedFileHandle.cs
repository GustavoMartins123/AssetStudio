#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio
{
    /// <summary>
    /// Thread-safe reference-counted <see cref="SafeFileHandle"/> wrapper shared across multiple
    /// <see cref="SubStream"/> slices of the same backing file for lock-free <see cref="RandomAccess.Read"/>.
    /// </summary>
    public sealed class SharedFileHandle : IDisposable
    {
        /// <summary>
        /// Single-use disposable lease representing one acquired reference on a <see cref="SharedFileHandle"/>.
        /// Disposing the lease releases that reference exactly once.
        /// </summary>
        public sealed class Lease : IDisposable
        {
            private SharedFileHandle? handle;

            internal Lease(SharedFileHandle handle)
            {
                this.handle = handle ?? throw new ArgumentNullException(nameof(handle));
            }

            public SharedFileHandle Handle => Volatile.Read(ref handle) ?? throw new ObjectDisposedException(nameof(Lease));

            public void Dispose()
            {
                Interlocked.Exchange(ref handle, null)?.Release();
            }
        }

        private static readonly object RegistryLock = new object();
        private static readonly Dictionary<string, SharedFileHandle> ActiveHandles =
            new Dictionary<string, SharedFileHandle>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private readonly object handleLock = new object();
        private readonly string? registryKey;
        private readonly CentralFileHandlePool? pool;
        private CentralFileHandlePool.PoolEntry? poolEntry;
        private SafeFileHandle? unpooledHandle;
        private SafeFileHandle? pinnedHandle;
        private bool hasPinnedLease;
        private int refCount;
        private int ownerDisposed;

        public string FilePath { get; }

        public int ReferenceCount => Volatile.Read(ref refCount);

        public bool IsDisposed => Volatile.Read(ref refCount) <= 0;

        internal bool IsUnpooled => unpooledHandle != null;

        public bool IsHandleCreated
        {
            get
            {
                var h = Volatile.Read(ref unpooledHandle) ?? Volatile.Read(ref pinnedHandle);
                if (h != null && !h.IsClosed && !h.IsInvalid)
                {
                    return true;
                }

                return pool != null && poolEntry != null && pool.IsEntryOpen(poolEntry);
            }
        }

        public SafeFileHandle SafeFileHandle => EnsureHandle();

        public SharedFileHandle(string filePath)
            : this(filePath, NormalizePathKey(filePath), initialRefCount: 1, hasExplicitOwner: true, CentralFileHandlePool.Default)
        {
            lock (RegistryLock)
            {
                if (registryKey != null && !ActiveHandles.ContainsKey(registryKey))
                {
                    ActiveHandles[registryKey] = this;
                }
            }
        }

        private SharedFileHandle(
            string filePath,
            string? registryKey,
            int initialRefCount,
            bool hasExplicitOwner,
            CentralFileHandlePool pool)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            FilePath = filePath;
            this.registryKey = registryKey;
            this.pool = pool;
            this.poolEntry = pool.AcquireEntry(filePath);
            refCount = initialRefCount;
            ownerDisposed = hasExplicitOwner ? 0 : 1;
        }

        private SharedFileHandle(SafeFileHandle safeFileHandle, string filePath)
        {
            ArgumentNullException.ThrowIfNull(safeFileHandle);
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            FilePath = filePath;
            unpooledHandle = safeFileHandle;
            refCount = 1;
            ownerDisposed = 0;
        }

        /// <summary>
        /// Wraps an already-opened handle directly outside the centralized handle pool so it stays
        /// pinned until all references are released (for example, <c>DeleteOnClose</c> temporary files).
        /// </summary>
        public static SharedFileHandle CreateUnpooled(SafeFileHandle safeFileHandle, string filePath)
        {
            return new SharedFileHandle(safeFileHandle, filePath);
        }

        /// <summary>
        /// Acquires a shared reference to the file handle. Callers must pair each call with
        /// <see cref="Release"/>, or use <see cref="AcquireLease"/> for <c>using</c> scopes.
        /// </summary>
        public static SharedFileHandle Acquire(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            var key = NormalizePathKey(filePath);
            lock (RegistryLock)
            {
                if (ActiveHandles.TryGetValue(key, out var existing) && existing.TryAddRefUnderLock())
                {
                    return existing;
                }

                var created = new SharedFileHandle(filePath, key, initialRefCount: 1, hasExplicitOwner: false, CentralFileHandlePool.Default);
                ActiveHandles[key] = created;
                return created;
            }
        }

        /// <summary>
        /// Acquires a shared reference wrapped in a single-use disposable <see cref="Lease"/>.
        /// </summary>
        public static Lease AcquireLease(string filePath) => new Lease(Acquire(filePath));

        /// <summary>
        /// Acquires a transient pool lease for lock-free, evictable <see cref="RandomAccess"/> reads.
        /// Returns <c>false</c> for unpooled or disposed handles.
        /// </summary>
        internal bool TryAcquireLease(out CentralFileHandlePool.HandleLease lease)
        {
            if (Volatile.Read(ref refCount) <= 0 || unpooledHandle != null || pool == null)
            {
                lease = default;
                return false;
            }

            CentralFileHandlePool.PoolEntry? entry = Volatile.Read(ref poolEntry);
            if (entry == null)
            {
                lease = default;
                return false;
            }

            try
            {
                lease = pool.AcquireLease(entry);
                if (Volatile.Read(ref refCount) <= 0)
                {
                    lease.Dispose();
                    lease = default;
                    return false;
                }

                return true;
            }
            catch (ObjectDisposedException)
            {
                lease = default;
                return false;
            }
        }

        /// <summary>
        /// Increments the reference count. Callers must pair each call with <see cref="Release"/>,
        /// or use <see cref="CreateLease"/> for <c>using</c> scopes.
        /// </summary>
        public SharedFileHandle AddRef()
        {
            lock (RegistryLock)
            {
                if (!TryAddRefUnderLock())
                {
                    throw new ObjectDisposedException(nameof(SharedFileHandle));
                }
                return this;
            }
        }

        /// <summary>
        /// Increments the reference count and returns a single-use disposable <see cref="Lease"/>.
        /// </summary>
        public Lease CreateLease() => new Lease(AddRef());

        private bool TryAddRefUnderLock()
        {
            int current = Volatile.Read(ref refCount);
            if (current <= 0)
            {
                return false;
            }

            Interlocked.Increment(ref refCount);
            return true;
        }

        public SafeFileHandle EnsureHandle()
        {
            if (Volatile.Read(ref refCount) <= 0)
            {
                throw new ObjectDisposedException(nameof(SharedFileHandle));
            }

            var direct = Volatile.Read(ref unpooledHandle);
            if (direct != null)
            {
                if (direct.IsClosed || direct.IsInvalid)
                {
                    throw new ObjectDisposedException(nameof(SharedFileHandle));
                }
                return direct;
            }

            var existing = Volatile.Read(ref pinnedHandle);
            if (existing != null && !existing.IsClosed && !existing.IsInvalid)
            {
                return existing;
            }

            lock (handleLock)
            {
                if (Volatile.Read(ref refCount) <= 0)
                {
                    throw new ObjectDisposedException(nameof(SharedFileHandle));
                }

                existing = pinnedHandle;
                if (existing != null && !existing.IsClosed && !existing.IsInvalid)
                {
                    return existing;
                }

                var activePool = pool;
                var activeEntry = Volatile.Read(ref poolEntry);
                if (activePool == null || activeEntry == null)
                {
                    throw new ObjectDisposedException(nameof(SharedFileHandle));
                }

                var lease = activePool.AcquireLease(activeEntry);
                var opened = lease.Handle;

                lock (RegistryLock)
                {
                    if (Volatile.Read(ref refCount) <= 0)
                    {
                        lease.Dispose();
                        throw new ObjectDisposedException(nameof(SharedFileHandle));
                    }

                    hasPinnedLease = true;
                    Volatile.Write(ref pinnedHandle, opened);
                    return opened;
                }
            }
        }

        public int Release()
        {
            SafeFileHandle? unpooledToDispose = null;
            CentralFileHandlePool? poolToRelease = null;
            CentralFileHandlePool.PoolEntry? entryToRelease = null;
            bool releasePinnedLease = false;
            int remaining;
            lock (RegistryLock)
            {
                remaining = Interlocked.Decrement(ref refCount);
                if (remaining < 0)
                {
                    Interlocked.Exchange(ref refCount, 0);
                    return 0;
                }

                if (remaining == 0)
                {
                    if (registryKey != null
                        && ActiveHandles.TryGetValue(registryKey, out var registered)
                        && ReferenceEquals(registered, this))
                    {
                        ActiveHandles.Remove(registryKey);
                    }

                    unpooledToDispose = Interlocked.Exchange(ref unpooledHandle, null);
                    Volatile.Write(ref pinnedHandle, null);
                    releasePinnedLease = hasPinnedLease;
                    hasPinnedLease = false;
                    poolToRelease = pool;
                    entryToRelease = Interlocked.Exchange(ref poolEntry, null);
                }
            }

            if (poolToRelease != null && entryToRelease != null)
            {
                if (releasePinnedLease)
                {
                    poolToRelease.ReleaseLease(entryToRelease);
                }
                poolToRelease.ReleaseEntry(entryToRelease);
            }

            unpooledToDispose?.Dispose();
            return remaining;
        }

        /// <summary>
        /// Releases the constructor-owned reference once. References obtained via <see cref="Acquire"/>
        /// or <see cref="AddRef"/> must be released via <see cref="Release"/> or a <see cref="Lease"/>.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref ownerDisposed, 1) == 0)
            {
                Release();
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
    }
}
