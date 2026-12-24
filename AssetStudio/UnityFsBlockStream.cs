#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    internal interface IGlobalBlockCacheOwner
    {
        bool GlobalIsProtected { get; set; }
        int GlobalAccessCount { get; set; }
        long TryEvictCachedBlocks();
    }

    /// <summary>
    /// Seekable, read-only, block-on-demand stream over a UnityFS bundle's uncompressed payload
    /// (supporting None / LZ4 / LZ4HC / LZMA storage blocks). Decompresses only the exact blocks
    /// touched by callers and bounds resident RAM with both a per-stream pooled LRU window and a
    /// process-wide byte-bounded LRU cache across all active lazy bundle streams.
    /// </summary>
    public sealed class UnityFsBlockStream : Stream, IRandomAccessBlockReader, IGlobalBlockCacheOwner
    {
        public const int DefaultMaxCachedBlocks = 8;
        public const long DefaultGlobalMaxCachedBytes = 64L * 1024 * 1024;
        public const int MaxLazyLzmaBlockBytes = 64 * 1024 * 1024;
        private const int UncompressedSegmentBytes = 128 * 1024;
        internal const int DirectZeroCopyReadThresholdBytes = 32 * 1024;

        private static readonly object s_globalCacheLock = new();
        private static readonly LinkedList<IGlobalBlockCacheOwner> s_globalProbation = new();
        private static readonly LinkedList<IGlobalBlockCacheOwner> s_globalProtected = new();
        private static long s_globalMaxCachedBytes = DefaultGlobalMaxCachedBytes;
        private static long s_globalCachedBytes;
        private static IGlobalBlockCacheOwner? s_lastTouchedStream;

        public static long GlobalMaxCachedBytes
        {
            get => Volatile.Read(ref s_globalMaxCachedBytes);
            set => Volatile.Write(ref s_globalMaxCachedBytes, Math.Max(128L * 1024L, value));
        }

        internal static long GlobalCachedBytes => Volatile.Read(ref s_globalCachedBytes);
        internal static bool IsGlobalCacheOverLimit => Volatile.Read(ref s_globalCachedBytes) > Volatile.Read(ref s_globalMaxCachedBytes);

        private readonly object _syncRoot = new();
        private readonly BundleBlockCacheEngine _engine;
        private long _position;
        private int _disposed;

        internal object SyncRoot => _syncRoot;
        internal BundleBlockIndex BlockIndex => _engine.BlockIndex;
        public int BlockCount => _engine.BlockIndex.Count;
        public long DecompressedBlockReadCount => _engine.DecompressedBlockReadCount;
        internal long CacheHitCount => _engine.CacheHitCount;
        internal long CoalescedRequestCount => _engine.CoalescedRequestCount;
        internal long PrefetchScheduledCount => _engine.PrefetchScheduledCount;
        internal long PrefetchHitCount => _engine.PrefetchHitCount;
        public long TotalDecompressedBytes => _engine.TotalDecompressedBytes;
        public long DirectZeroCopyReadBytes => _engine.DirectZeroCopyReadBytes;

        internal bool EnableAdaptivePrefetch
        {
            get => _engine.EnableAdaptivePrefetch;
            set => _engine.EnableAdaptivePrefetch = value;
        }

        internal UnityFsBlockStream(
            SharedFileHandle sharedHandle,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks = DefaultMaxCachedBlocks,
            MemoryBudgetTracker? memoryBudget = null)
        {
            _engine = new BundleBlockCacheEngine(
                sharedHandle,
                sourceBaseOffset,
                blocksInfo,
                compressedOffsets,
                uncompressedOffsets,
                totalUncompressedSize,
                maxCachedBlocks,
                segmentUncompressedBlocks: true,
                allowRegistryCodecs: false,
                maxLzmaBlockBytes: MaxLazyLzmaBlockBytes,
                ownerTypeName: nameof(UnityFsBlockStream),
                memoryBudget: memoryBudget);
        }

        internal UnityFsBlockStream(
            Stream ownedSourceStream,
            IDisposable? ownedDisposable,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks = DefaultMaxCachedBlocks,
            MemoryBudgetTracker? memoryBudget = null)
        {
            _engine = new BundleBlockCacheEngine(
                ownedSourceStream,
                ownedDisposable,
                sourceBaseOffset,
                blocksInfo,
                compressedOffsets,
                uncompressedOffsets,
                totalUncompressedSize,
                maxCachedBlocks,
                segmentUncompressedBlocks: true,
                allowRegistryCodecs: false,
                maxLzmaBlockBytes: MaxLazyLzmaBlockBytes,
                ownerTypeName: nameof(UnityFsBlockStream),
                memoryBudget: memoryBudget);
        }

        internal static (int SegmentBytes, int DirectReadThresholdBytes) ResolveIoThresholds(
            string? sourcePath,
            BundleFile.StorageBlock[] blocksInfo)
        {
            if (string.IsNullOrEmpty(sourcePath))
            {
                return (UncompressedSegmentBytes, DirectZeroCopyReadThresholdBytes);
            }

            bool hasCompressed = false;
            for (int i = 0; i < blocksInfo.Length; i++)
            {
                if (!IsUncompressed(blocksInfo[i]))
                {
                    hasCompressed = true;
                    break;
                }
            }

            StorageIoProfile profile = StorageVolumeProfiler.GetProfileForPath(sourcePath, isCompressed: hasCompressed);
            return (Math.Max(32 * 1024, profile.RandomReadAheadBytes), Math.Max(4096, profile.DirectReadThresholdBytes));
        }

        internal static string? TryGetSourceFilePath(Stream stream)
        {
            return stream switch
            {
                IDirectHandleLeaseSource leaseSource when !string.IsNullOrEmpty(leaseSource.SourceFilePath) => leaseSource.SourceFilePath,
                RandomAccessFileStream rafs => rafs.FilePath,
                FileStream fs when !string.IsNullOrEmpty(fs.Name) => fs.Name,
                SubStream ss when !string.IsNullOrEmpty(ss.FilePath) => ss.FilePath,
                SubStream ss when ss.BaseStream != null => TryGetSourceFilePath(ss.BaseStream),
                _ => null
            };
        }

        private static bool IsUncompressed(BundleFile.StorageBlock block) =>
            (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask) == CompressionType.None;

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => false;
        public override long Length => _engine.TotalUncompressedSize;

        public override long Position
        {
            get => Interlocked.Read(ref _position);
            set
            {
                ThrowIfDisposed();
                if (value < 0 || value > _engine.TotalUncompressedSize)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                Interlocked.Exchange(ref _position, value);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (buffer.Length - offset < count) throw new ArgumentException("Invalid offset and count for buffer length.");
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ThrowIfDisposed();
            if (buffer.IsEmpty)
            {
                return 0;
            }

            long startPos = Interlocked.Read(ref _position);
            if (startPos >= _engine.TotalUncompressedSize)
            {
                return 0;
            }

            int read = _engine.ReadAt(startPos, buffer);
            if (read > 0)
            {
                Interlocked.CompareExchange(ref _position, startPos + read, startPos);
            }
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (buffer.Length - offset < count) throw new ArgumentException("Invalid offset and count for buffer length.");
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty)
            {
                return 0;
            }

            long startPos = Interlocked.Read(ref _position);
            if (startPos >= _engine.TotalUncompressedSize)
            {
                return 0;
            }

            int read = await _engine.ReadAtAsync(startPos, buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                Interlocked.CompareExchange(ref _position, startPos + read, startPos);
            }
            return read;
        }

        int IRandomAccessBlockReader.ReadAt(long offset, Span<byte> destination) => ReadAt(offset, destination);

        ValueTask<int> IRandomAccessBlockReader.ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
            ReadAtAsync(offset, destination, cancellationToken);

        internal int ReadAt(long offset, Span<byte> destination)
        {
            ThrowIfDisposed();
            return _engine.ReadAt(offset, destination);
        }

        internal ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return _engine.ReadAtAsync(offset, destination, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Interlocked.Read(ref _position) + offset,
                SeekOrigin.End => _engine.TotalUncompressedSize + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0 || target > _engine.TotalUncompressedSize)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            Interlocked.Exchange(ref _position, target);
            return target;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        internal static bool TryAcquireDirectHandle(
            SharedFileHandle? sharedHandle,
            Stream? ownedSourceStream,
            long sourceOffset,
            out CentralFileHandlePool.HandleLease lease,
            out SharedFileHandle? pinnedUnpooledRef,
            out long physicalOffset)
        {
            if (sharedHandle != null)
            {
                physicalOffset = sourceOffset;
                if (sharedHandle.TryAcquireLease(out lease))
                {
                    pinnedUnpooledRef = null;
                    return true;
                }

                pinnedUnpooledRef = sharedHandle.AddRef();
                lease = default;
                return true;
            }

            if (ownedSourceStream is IDirectHandleLeaseSource leaseSource)
            {
                pinnedUnpooledRef = null;
                return leaseSource.TryAcquireDirectHandleLease(sourceOffset, out lease, out physicalOffset);
            }

            if (ownedSourceStream is SubStream subStream)
            {
                if (subStream.SharedHandle != null)
                {
                    long combined = checked(subStream.Offset + sourceOffset);
                    physicalOffset = combined;
                    if (subStream.SharedHandle.TryAcquireLease(out lease))
                    {
                        pinnedUnpooledRef = null;
                        return true;
                    }

                    pinnedUnpooledRef = subStream.SharedHandle.AddRef();
                    lease = default;
                    return true;
                }

                if (subStream.BaseStream is IDirectHandleLeaseSource innerLeaseSource)
                {
                    pinnedUnpooledRef = null;
                    return innerLeaseSource.TryAcquireDirectHandleLease(
                        checked(subStream.Offset + sourceOffset),
                        out lease,
                        out physicalOffset);
                }
            }

            lease = default;
            pinnedUnpooledRef = null;
            physicalOffset = 0;
            return false;
        }

        internal static void ReadExactFromHandle(
            Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            Span<byte> destination,
            long physicalOffset)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = RandomAccess.Read(handle, destination.Slice(total), physicalOffset + total);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of UnityFS bundle stream at offset {physicalOffset + total}: expected {destination.Length} bytes, read {total}.");
                }
                total += read;
            }
        }

        internal static void TouchGlobalLru(
            IGlobalBlockCacheOwner owner,
            ref LinkedListNode<IGlobalBlockCacheOwner>? globalLruNode,
            long residentBytes)
        {
            if (residentBytes <= 0 || ReferenceEquals(Volatile.Read(ref s_lastTouchedStream), owner))
            {
                return;
            }

            lock (s_globalCacheLock)
            {
                TouchGlobalSlruLocked(owner, ref globalLruNode);
                Volatile.Write(ref s_lastTouchedStream, owner);
            }
        }

        private static void TouchGlobalSlruLocked(
            IGlobalBlockCacheOwner owner,
            ref LinkedListNode<IGlobalBlockCacheOwner>? globalLruNode)
        {
            owner.GlobalAccessCount++;

            if (globalLruNode == null)
            {
                owner.GlobalAccessCount = 1;
                owner.GlobalIsProtected = false;
                globalLruNode = s_globalProbation.AddFirst(owner);
                return;
            }

            if (owner.GlobalIsProtected)
            {
                if (globalLruNode.List == s_globalProtected && !ReferenceEquals(s_globalProtected.First, globalLruNode))
                {
                    s_globalProtected.Remove(globalLruNode);
                    s_globalProtected.AddFirst(globalLruNode);
                }

                return;
            }

            if (owner.GlobalAccessCount >= 2)
            {
                if (globalLruNode.List == s_globalProbation)
                {
                    s_globalProbation.Remove(globalLruNode);
                }

                owner.GlobalIsProtected = true;
                globalLruNode = s_globalProtected.AddFirst(owner);

                int totalCount = s_globalProbation.Count + s_globalProtected.Count;
                int maxProtected = Math.Max(1, totalCount - Math.Max(1, totalCount / 4));
                while (s_globalProtected.Count > maxProtected && s_globalProtected.Last != null)
                {
                    var demoted = s_globalProtected.Last;
                    s_globalProtected.RemoveLast();
                    demoted.Value.GlobalIsProtected = false;
                    demoted.Value.GlobalAccessCount = 1;
                    s_globalProbation.AddFirst(demoted);
                }
            }
            else if (globalLruNode.List == s_globalProbation && !ReferenceEquals(s_globalProbation.First, globalLruNode))
            {
                s_globalProbation.Remove(globalLruNode);
                s_globalProbation.AddFirst(globalLruNode);
            }
        }

        private static void RemoveGlobalSlruNodeLocked(ref LinkedListNode<IGlobalBlockCacheOwner>? globalLruNode)
        {
            if (globalLruNode == null)
            {
                return;
            }

            if (globalLruNode.List == s_globalProbation)
            {
                s_globalProbation.Remove(globalLruNode);
            }
            else if (globalLruNode.List == s_globalProtected)
            {
                s_globalProtected.Remove(globalLruNode);
            }

            globalLruNode = null;
        }

        internal static void AdjustGlobalResidentBytes(
            IGlobalBlockCacheOwner owner,
            ref LinkedListNode<IGlobalBlockCacheOwner>? globalLruNode,
            ref long residentBytes,
            long deltaBytes,
            bool emitTelemetry = true)
        {
            if (deltaBytes == 0)
            {
                return;
            }

            residentBytes = Math.Max(0, residentBytes + deltaBytes);
            lock (s_globalCacheLock)
            {
                long updated = s_globalCachedBytes + deltaBytes;
                Volatile.Write(ref s_globalCachedBytes, updated < 0 ? 0 : updated);
                if (residentBytes > 0)
                {
                    TouchGlobalSlruLocked(owner, ref globalLruNode);
                    Volatile.Write(ref s_lastTouchedStream, owner);
                }
                else if (globalLruNode != null)
                {
                    RemoveGlobalSlruNodeLocked(ref globalLruNode);
                    if (ReferenceEquals(Volatile.Read(ref s_lastTouchedStream), owner))
                    {
                        Volatile.Write(ref s_lastTouchedStream, null);
                    }
                }
            }

            if (emitTelemetry)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                    AssetStudio.Caching.CacheCategory.DecompressedBundle,
                    null,
                    deltaBytes);
            }
        }

        internal static long ReleaseGlobalResidentBytes(
            IGlobalBlockCacheOwner owner,
            ref LinkedListNode<IGlobalBlockCacheOwner>? globalLruNode,
            ref long residentBytes)
        {
            long freed = residentBytes;
            residentBytes = 0;
            if (freed > 0 || globalLruNode != null)
            {
                lock (s_globalCacheLock)
                {
                    if (freed > 0)
                    {
                        long updated = s_globalCachedBytes - freed;
                        Volatile.Write(ref s_globalCachedBytes, updated < 0 ? 0 : updated);
                    }
                    RemoveGlobalSlruNodeLocked(ref globalLruNode);
                    if (ReferenceEquals(Volatile.Read(ref s_lastTouchedStream), owner))
                    {
                        Volatile.Write(ref s_lastTouchedStream, null);
                    }
                }
            }

            if (freed > 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                    AssetStudio.Caching.CacheCategory.DecompressedBundle,
                    null,
                    -freed);
            }

            return freed;
        }

        bool IGlobalBlockCacheOwner.GlobalIsProtected
        {
            get => _engine.GlobalIsProtected;
            set => _engine.GlobalIsProtected = value;
        }

        int IGlobalBlockCacheOwner.GlobalAccessCount
        {
            get => _engine.GlobalAccessCount;
            set => _engine.GlobalAccessCount = value;
        }

        long IGlobalBlockCacheOwner.TryEvictCachedBlocks() => TryEvictCachedBlocks();

        internal long TryEvictCachedBlocks() => _engine.TryEvictCachedBlocks();

        internal long EvictCachedBlocks() => _engine.EvictCachedBlocks();

        public static long TrimGlobalCache(long targetMaxBytes)
        {
            return TrimGlobalCacheIfNeeded(exclude: null, targetLimit: targetMaxBytes);
        }

        internal static long TrimGlobalCacheIfNeeded(IGlobalBlockCacheOwner? exclude, long? targetLimit = null)
        {
            long limit = targetLimit.HasValue ? Math.Max(0, targetLimit.Value) : Volatile.Read(ref s_globalMaxCachedBytes);
            if (Volatile.Read(ref s_globalCachedBytes) <= limit)
            {
                return 0;
            }

            long totalFreed = 0;
            var victims = ArrayPool<IGlobalBlockCacheOwner>.Shared.Rent(32);
            try
            {
                while (Volatile.Read(ref s_globalCachedBytes) > limit)
                {
                    int count = 0;
                    lock (s_globalCacheLock)
                    {
                        var node = s_globalProbation.Last;
                        while (node != null && count < victims.Length)
                        {
                            var candidate = node.Value;
                            node = node.Previous;
                            if (exclude != null && ReferenceEquals(candidate, exclude))
                            {
                                continue;
                            }
                            victims[count++] = candidate;
                        }

                        node = s_globalProtected.Last;
                        while (node != null && count < victims.Length)
                        {
                            var candidate = node.Value;
                            node = node.Previous;
                            if (exclude != null && ReferenceEquals(candidate, exclude))
                            {
                                continue;
                            }
                            victims[count++] = candidate;
                        }
                    }

                    if (count == 0)
                    {
                        break;
                    }

                    long freedThisPass = 0;
                    for (int i = 0; i < count; i++)
                    {
                        var victim = victims[i];
                        victims[i] = null!;
                        long freed = victim.TryEvictCachedBlocks();
                        freedThisPass += freed;
                        totalFreed += freed;
                        if (Volatile.Read(ref s_globalCachedBytes) <= limit)
                        {
                            return totalFreed;
                        }
                    }

                    if (freedThisPass == 0)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ArrayPool<IGlobalBlockCacheOwner>.Shared.Return(victims, clearArray: true);
            }

            return totalFreed;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(UnityFsBlockStream));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
            {
                _engine.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
