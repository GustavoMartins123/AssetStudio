#nullable enable
using K4os.Compression.LZ4;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio
{
    internal interface IGlobalBlockCacheOwner
    {
        long TryEvictCachedBlocks();
    }

    /// <summary>
    /// Seekable, read-only, block-on-demand stream over a UnityFS bundle's uncompressed payload
    /// (supporting None / LZ4 / LZ4HC storage blocks). Decompresses only the exact blocks touched
    /// by callers and bounds resident RAM with both a per-stream pooled LRU window and a
    /// process-wide byte-bounded LRU cache across all active lazy bundle streams.
    /// </summary>
    public sealed class UnityFsBlockStream : Stream, IGlobalBlockCacheOwner
    {
        public const int DefaultMaxCachedBlocks = 8;
        public const long DefaultGlobalMaxCachedBytes = 64L * 1024 * 1024;
        public const int MaxLazyLzmaBlockBytes = 64 * 1024 * 1024;
        private const int UncompressedSegmentBytes = 128 * 1024;
        internal const int DirectZeroCopyReadThresholdBytes = 32 * 1024;

        private static readonly object s_globalCacheLock = new();
        private static readonly LinkedList<IGlobalBlockCacheOwner> s_globalLru = new();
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

        private struct CachedBlockSlot
        {
            public int BlockIndex;
            public long SegmentStart;
            public byte[]? Buffer;
            public int Length;
            public long LastUsedTick;
        }

        private readonly object _syncRoot = new();
        private readonly BundleFile.StorageBlock[] _blocksInfo;
        private readonly long[] _compressedOffsets;
        private readonly long[] _uncompressedOffsets;
        private readonly long _sourceBaseOffset;
        private readonly long _totalUncompressedSize;
        private readonly CachedBlockSlot[] _cache;
        private readonly int _uncompressedSegmentBytes;
        private readonly int _directReadThresholdBytes;

        private SharedFileHandle? _sharedHandle;
        private Stream? _ownedSourceStream;
        private IDisposable? _ownedDisposable;
        private LinkedListNode<IGlobalBlockCacheOwner>? _globalLruNode;
        private long _residentBytes;
        private long _position;
        private long _lruTick;
        private int _lastBlockIndex = -1;
        private long _decompressedBlockReadCount;
        private long _totalDecompressedBytes;
        private long _directZeroCopyReadBytes;
        private int _disposed;

        internal object SyncRoot => _syncRoot;
        public int BlockCount => _blocksInfo.Length;
        public long DecompressedBlockReadCount => Volatile.Read(ref _decompressedBlockReadCount);
        public long TotalDecompressedBytes => Volatile.Read(ref _totalDecompressedBytes);
        public long DirectZeroCopyReadBytes => Volatile.Read(ref _directZeroCopyReadBytes);

        internal UnityFsBlockStream(
            SharedFileHandle sharedHandle,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks = DefaultMaxCachedBlocks)
        {
            _sharedHandle = sharedHandle ?? throw new ArgumentNullException(nameof(sharedHandle));
            _sourceBaseOffset = sourceBaseOffset;
            _blocksInfo = blocksInfo ?? throw new ArgumentNullException(nameof(blocksInfo));
            _compressedOffsets = compressedOffsets ?? throw new ArgumentNullException(nameof(compressedOffsets));
            _uncompressedOffsets = uncompressedOffsets ?? throw new ArgumentNullException(nameof(uncompressedOffsets));
            _totalUncompressedSize = totalUncompressedSize;
            _cache = CreateCacheSlots(maxCachedBlocks);
            (_uncompressedSegmentBytes, _directReadThresholdBytes) = ResolveIoThresholds(sharedHandle.FilePath, blocksInfo);
        }

        internal UnityFsBlockStream(
            Stream ownedSourceStream,
            IDisposable? ownedDisposable,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks = DefaultMaxCachedBlocks)
        {
            _ownedSourceStream = ownedSourceStream ?? throw new ArgumentNullException(nameof(ownedSourceStream));
            _ownedDisposable = ownedDisposable;
            _sourceBaseOffset = sourceBaseOffset;
            _blocksInfo = blocksInfo ?? throw new ArgumentNullException(nameof(blocksInfo));
            _compressedOffsets = compressedOffsets ?? throw new ArgumentNullException(nameof(compressedOffsets));
            _uncompressedOffsets = uncompressedOffsets ?? throw new ArgumentNullException(nameof(uncompressedOffsets));
            _totalUncompressedSize = totalUncompressedSize;
            _cache = CreateCacheSlots(maxCachedBlocks);
            (_uncompressedSegmentBytes, _directReadThresholdBytes) = ResolveIoThresholds(TryGetSourceFilePath(ownedSourceStream), blocksInfo);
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

        private static CachedBlockSlot[] CreateCacheSlots(int maxCachedBlocks)
        {
            int count = Math.Clamp(maxCachedBlocks, 1, 64);
            var slots = new CachedBlockSlot[count];
            for (int i = 0; i < count; i++)
            {
                slots[i].BlockIndex = -1;
            }
            return slots;
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => false;
        public override long Length => _totalUncompressedSize;

        public override long Position
        {
            get => Volatile.Read(ref _position);
            set
            {
                ThrowIfDisposed();
                if (value < 0 || value > _totalUncompressedSize)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                Volatile.Write(ref _position, value);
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

            CentralFileHandlePool.HandleLease fastLease = default;
            SharedFileHandle? fastPinnedRef = null;
            long fastPhysicalOffset = 0;
            int fastReadLength = 0;
            long fastStartPos = 0;
            bool useLockFreeDirectRead = false;

            int copied = 0;
            bool touchedCache = false;
            lock (_syncRoot)
            {
                ThrowIfDisposed();
                long pos = _position;
                if (pos >= _totalUncompressedSize)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(buffer.Length, _totalUncompressedSize - pos);

                int firstBlockIdx = FindBlockIndexLocked(pos);
                while (firstBlockIdx < _blocksInfo.Length && _blocksInfo[firstBlockIdx].uncompressedSize == 0)
                {
                    firstBlockIdx++;
                }

                if ((uint)firstBlockIdx < (uint)_blocksInfo.Length && IsUncompressed(_blocksInfo[firstBlockIdx]))
                {
                    long firstStart = _uncompressedOffsets[firstBlockIdx];
                    long firstLen = _blocksInfo[firstBlockIdx].uncompressedSize;
                    long firstOffsetInBlock = pos - firstStart;
                    if (firstOffsetInBlock >= 0 && firstOffsetInBlock < firstLen)
                    {
                        int firstRemaining = (int)Math.Min(toRead, firstLen - firstOffsetInBlock);
                        if (firstRemaining >= _directReadThresholdBytes && firstRemaining == toRead)
                        {
                            long sourceOffset = checked(_sourceBaseOffset + _compressedOffsets[firstBlockIdx] + firstOffsetInBlock);
                            if (TryAcquireDirectHandleLocked(sourceOffset, out fastLease, out fastPinnedRef, out fastPhysicalOffset))
                            {
                                fastReadLength = firstRemaining;
                                fastStartPos = pos;
                                useLockFreeDirectRead = true;
                            }
                        }
                    }
                }

                if (!useLockFreeDirectRead)
                {
                    while (copied < toRead)
                    {
                        int blockIdx = FindBlockIndexLocked(pos);
                        if (blockIdx < 0 || blockIdx >= _blocksInfo.Length)
                        {
                            break;
                        }

                        long blockStart = _uncompressedOffsets[blockIdx];
                        long blockLen = _blocksInfo[blockIdx].uncompressedSize;
                        if (blockLen <= 0)
                        {
                            blockIdx++;
                            while (blockIdx < _blocksInfo.Length && _blocksInfo[blockIdx].uncompressedSize == 0)
                            {
                                blockIdx++;
                            }
                            if (blockIdx >= _blocksInfo.Length)
                            {
                                break;
                            }
                            blockStart = _uncompressedOffsets[blockIdx];
                            blockLen = _blocksInfo[blockIdx].uncompressedSize;
                        }

                        long offsetInBlock = pos - blockStart;
                        if (offsetInBlock < 0 || offsetInBlock >= blockLen)
                        {
                            break;
                        }

                        int remainingInBlock = (int)Math.Min(toRead - copied, blockLen - offsetInBlock);
                        if (IsUncompressed(_blocksInfo[blockIdx]) && remainingInBlock >= _directReadThresholdBytes)
                        {
                            // Zero-copy direct read into caller's span: avoids double-copying large uncompressed
                            // payloads and prevents evicting hot compressed LRU blocks.
                            long sourceOffset = checked(_sourceBaseOffset + _compressedOffsets[blockIdx] + offsetInBlock);
                            ReadExactFromSourceLocked(buffer.Slice(copied, remainingInBlock), sourceOffset);
                            Interlocked.Add(ref _directZeroCopyReadBytes, remainingInBlock);
                            copied += remainingInBlock;
                            pos += remainingInBlock;
                            continue;
                        }

                        long segmentStart = IsUncompressed(_blocksInfo[blockIdx])
                            ? offsetInBlock - (offsetInBlock % _uncompressedSegmentBytes)
                            : 0;
                        var segmentData = GetOrLoadSegmentLocked(blockIdx, segmentStart, out int segmentLength);
                        touchedCache = true;
                        int offsetInSegment = (int)(offsetInBlock - segmentStart);
                        if (offsetInSegment >= segmentLength)
                        {
                            break;
                        }

                        int take = Math.Min(toRead - copied, segmentLength - offsetInSegment);
                        segmentData.AsSpan(offsetInSegment, take).CopyTo(buffer.Slice(copied, take));
                        copied += take;
                        pos += take;
                    }

                    _position = pos;
                }
            }

            if (useLockFreeDirectRead)
            {
                try
                {
                    var directHandle = fastPinnedRef != null ? fastPinnedRef.SafeFileHandle : fastLease.Handle;
                    ReadExactFromHandle(directHandle, buffer.Slice(0, fastReadLength), fastPhysicalOffset);
                }
                finally
                {
                    fastLease.Dispose();
                    fastPinnedRef?.Release();
                }

                Interlocked.Add(ref _directZeroCopyReadBytes, fastReadLength);
                lock (_syncRoot)
                {
                    if (Volatile.Read(ref _disposed) == 0 && _position == fastStartPos)
                    {
                        _position = fastStartPos + fastReadLength;
                    }
                }
                return fastReadLength;
            }

            if (touchedCache && Volatile.Read(ref s_globalCachedBytes) > Volatile.Read(ref s_globalMaxCachedBytes))
            {
                TrimGlobalCacheIfNeeded(exclude: this);
            }

            return copied;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Volatile.Read(ref _position) + offset,
                SeekOrigin.End => _totalUncompressedSize + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0 || target > _totalUncompressedSize)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            Volatile.Write(ref _position, target);
            return target;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        private int FindBlockIndexLocked(long targetOffset)
        {
            int last = _lastBlockIndex;
            if ((uint)last < (uint)_blocksInfo.Length)
            {
                long start = _uncompressedOffsets[last];
                long end = start + _blocksInfo[last].uncompressedSize;
                if (targetOffset >= start && targetOffset < end)
                {
                    return last;
                }
                int next = last + 1;
                if (next < _blocksInfo.Length)
                {
                    long nextStart = _uncompressedOffsets[next];
                    long nextEnd = nextStart + _blocksInfo[next].uncompressedSize;
                    if (targetOffset >= nextStart && targetOffset < nextEnd)
                    {
                        _lastBlockIndex = next;
                        return next;
                    }
                }
            }

            int lo = 0;
            int hi = _blocksInfo.Length - 1;
            int best = 0;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (_uncompressedOffsets[mid] <= targetOffset)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            // Advance past any zero-length blocks sharing the exact same start offset.
            while (best + 1 < _blocksInfo.Length && _blocksInfo[best].uncompressedSize == 0 && _uncompressedOffsets[best + 1] <= targetOffset)
            {
                best++;
            }

            _lastBlockIndex = best;
            return best;
        }

        private static bool IsUncompressed(BundleFile.StorageBlock block) =>
            (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask) == CompressionType.None;

        private byte[] GetOrLoadSegmentLocked(int blockIndex, long segmentStart, out int segmentLength)
        {
            for (int i = 0; i < _cache.Length; i++)
            {
                if (_cache[i].BlockIndex == blockIndex && _cache[i].SegmentStart == segmentStart && _cache[i].Buffer != null)
                {
                    _cache[i].LastUsedTick = ++_lruTick;
                    TouchGlobalLruLocked();
                    segmentLength = _cache[i].Length;
                    return _cache[i].Buffer!;
                }
            }

            int slotIndex = 0;
            long oldestTick = long.MaxValue;
            for (int i = 0; i < _cache.Length; i++)
            {
                if (_cache[i].BlockIndex < 0)
                {
                    slotIndex = i;
                    break;
                }
                if (_cache[i].LastUsedTick < oldestTick)
                {
                    oldestTick = _cache[i].LastUsedTick;
                    slotIndex = i;
                }
            }

            var block = _blocksInfo[blockIndex];
            var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
            int uncompressedSize = compressionType == CompressionType.None
                ? (int)Math.Min(_uncompressedSegmentBytes, block.uncompressedSize - segmentStart)
                : (int)block.uncompressedSize;

            byte[]? dstBuffer = _cache[slotIndex].Buffer;
            if (dstBuffer == null || dstBuffer.Length < uncompressedSize)
            {
                if (dstBuffer != null)
                {
                    long oldLength = dstBuffer.Length;
                    _cache[slotIndex].Buffer = null;
                    _cache[slotIndex].BlockIndex = -1;
                    _cache[slotIndex].Length = 0;
                    BigArrayPool<byte>.Shared.Return(dstBuffer);
                    AdjustResidentBytesLocked(-oldLength);
                }
                dstBuffer = BigArrayPool<byte>.Shared.Rent(Math.Max(1, uncompressedSize));
                _cache[slotIndex].Buffer = dstBuffer;
                AdjustResidentBytesLocked(dstBuffer.Length);
            }
            else
            {
                TouchGlobalLruLocked();
            }

            // Mark slot invalid while populating so a read/decode exception never leaves stale bytes mapped.
            _cache[slotIndex].BlockIndex = -1;
            _cache[slotIndex].Length = 0;

            long readOffset = _sourceBaseOffset + _compressedOffsets[blockIndex];
            switch (compressionType)
            {
                case CompressionType.None:
                    ReadExactFromSourceLocked(dstBuffer.AsSpan(0, uncompressedSize), readOffset + segmentStart);
                    break;

                case CompressionType.Lz4:
                case CompressionType.Lz4HC:
                    BundleFile.ValidateLz4BlockBounds(block.compressedSize, block.uncompressedSize);
                    int compressedSize = (int)block.compressedSize;
                    byte[] compressedScratch = BigArrayPool<byte>.Shared.Rent(Math.Max(1, compressedSize));
                    try
                    {
                        ReadExactFromSourceLocked(compressedScratch.AsSpan(0, compressedSize), readOffset);
                        int written = LZ4Codec.Decode(compressedScratch, 0, compressedSize, dstBuffer, 0, uncompressedSize);
                        if (written != uncompressedSize)
                        {
                            throw new IOException($"LZ4 block decompression error at block {blockIndex}: wrote {written} bytes, expected {uncompressedSize} bytes.");
                        }
                    }
                    finally
                    {
                        BigArrayPool<byte>.Shared.Return(compressedScratch);
                    }
                    break;

                case CompressionType.Lzma:
                    if (block.compressedSize < 5 || block.compressedSize > int.MaxValue || uncompressedSize > MaxLazyLzmaBlockBytes)
                    {
                        throw new InvalidDataException($"Invalid lazy LZMA block sizes (compressed {block.compressedSize}, uncompressed {block.uncompressedSize}).");
                    }
                    int lzmaCompressedSize = (int)block.compressedSize;
                    byte[] lzmaScratch = BigArrayPool<byte>.Shared.Rent(Math.Max(1, lzmaCompressedSize));
                    try
                    {
                        ReadExactFromSourceLocked(lzmaScratch.AsSpan(0, lzmaCompressedSize), readOffset);
                        using var lzmaInput = new ReadOnlyMemoryStream(lzmaScratch.AsMemory(0, lzmaCompressedSize));
                        using var lzmaOutput = new WritableMemoryStream(dstBuffer.AsMemory(0, uncompressedSize));
                        SevenZipHelper.StreamDecompress(lzmaInput, lzmaOutput, lzmaCompressedSize, uncompressedSize);
                        if (lzmaOutput.Position != uncompressedSize)
                        {
                            throw new IOException($"LZMA block decompression error at block {blockIndex}: wrote {lzmaOutput.Position} bytes, expected {uncompressedSize} bytes.");
                        }
                    }
                    finally
                    {
                        BigArrayPool<byte>.Shared.Return(lzmaScratch);
                    }
                    break;

                default:
                    throw new NotSupportedException($"Unsupported UnityFS lazy block compression type {compressionType}.");
            }

            _cache[slotIndex].BlockIndex = blockIndex;
            _cache[slotIndex].SegmentStart = segmentStart;
            _cache[slotIndex].Length = uncompressedSize;
            _cache[slotIndex].LastUsedTick = ++_lruTick;

            Interlocked.Increment(ref _decompressedBlockReadCount);
            Interlocked.Add(ref _totalDecompressedBytes, uncompressedSize);

            long globalLimit = Volatile.Read(ref s_globalMaxCachedBytes);
            if (_residentBytes > globalLimit)
            {
                TrimSelfExcessLocked(slotIndex, globalLimit);
            }

            segmentLength = uncompressedSize;
            return dstBuffer;
        }

        private void TrimSelfExcessLocked(int protectedSlotIndex, long targetMaxBytes)
        {
            while (_residentBytes > targetMaxBytes)
            {
                int evictIndex = -1;
                long oldestTick = long.MaxValue;
                for (int i = 0; i < _cache.Length; i++)
                {
                    if (i == protectedSlotIndex || _cache[i].BlockIndex < 0 || _cache[i].Buffer == null)
                    {
                        continue;
                    }
                    if (_cache[i].LastUsedTick < oldestTick)
                    {
                        oldestTick = _cache[i].LastUsedTick;
                        evictIndex = i;
                    }
                }

                if (evictIndex < 0)
                {
                    break;
                }

                var evicted = _cache[evictIndex].Buffer!;
                long oldLength = evicted.Length;
                _cache[evictIndex].Buffer = null;
                _cache[evictIndex].BlockIndex = -1;
                _cache[evictIndex].SegmentStart = 0;
                _cache[evictIndex].Length = 0;
                _cache[evictIndex].LastUsedTick = 0;
                BigArrayPool<byte>.Shared.Return(evicted);
                AdjustResidentBytesLocked(-oldLength);
            }
        }

        private bool TryAcquireDirectHandleLocked(
            long sourceOffset,
            out CentralFileHandlePool.HandleLease lease,
            out SharedFileHandle? pinnedUnpooledRef,
            out long physicalOffset)
        {
            return TryAcquireDirectHandle(_sharedHandle, _ownedSourceStream, sourceOffset, out lease, out pinnedUnpooledRef, out physicalOffset);
        }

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

        private void ReadExactFromSourceLocked(Span<byte> destination, long sourceOffset)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            if (TryAcquireDirectHandleLocked(sourceOffset, out var lease, out var pinnedRef, out long physicalOffset))
            {
                try
                {
                    var handle = pinnedRef != null ? pinnedRef.SafeFileHandle : lease.Handle;
                    ReadExactFromHandle(handle, destination, physicalOffset);
                }
                finally
                {
                    lease.Dispose();
                    pinnedRef?.Release();
                }
                return;
            }

            var stream = _ownedSourceStream;
            if (stream != null)
            {
                if (stream.Position != sourceOffset)
                {
                    stream.Position = sourceOffset;
                }
                int total = 0;
                while (total < destination.Length)
                {
                    int read = stream.Read(destination.Slice(total));
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of UnityFS bundle stream at offset {sourceOffset + total}: expected {destination.Length} bytes, read {total}.");
                    }
                    total += read;
                }
                return;
            }

            throw new ObjectDisposedException(nameof(UnityFsBlockStream));
        }

        private void TouchGlobalLruLocked()
        {
            TouchGlobalLru(this, ref _globalLruNode, _residentBytes);
        }

        private void AdjustResidentBytesLocked(long deltaBytes)
        {
            AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, deltaBytes);
        }

        private long ReleaseAllCachedBuffersLocked()
        {
            for (int i = 0; i < _cache.Length; i++)
            {
                var buf = _cache[i].Buffer;
                _cache[i].Buffer = null;
                _cache[i].BlockIndex = -1;
                _cache[i].SegmentStart = 0;
                _cache[i].Length = 0;
                _cache[i].LastUsedTick = 0;
                if (buf != null)
                {
                    BigArrayPool<byte>.Shared.Return(buf);
                }
            }

            return ReleaseGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes);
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
                if (globalLruNode == null)
                {
                    globalLruNode = s_globalLru.AddFirst(owner);
                }
                else if (globalLruNode.List == s_globalLru && !ReferenceEquals(s_globalLru.First, globalLruNode))
                {
                    s_globalLru.Remove(globalLruNode);
                    s_globalLru.AddFirst(globalLruNode);
                }
                Volatile.Write(ref s_lastTouchedStream, owner);
            }
        }

        internal static void AdjustGlobalResidentBytes(
            IGlobalBlockCacheOwner owner,
            ref LinkedListNode<IGlobalBlockCacheOwner>? globalLruNode,
            ref long residentBytes,
            long deltaBytes)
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
                    if (globalLruNode == null)
                    {
                        globalLruNode = s_globalLru.AddFirst(owner);
                    }
                    else if (globalLruNode.List == s_globalLru && !ReferenceEquals(s_globalLru.First, globalLruNode))
                    {
                        s_globalLru.Remove(globalLruNode);
                        s_globalLru.AddFirst(globalLruNode);
                    }
                    Volatile.Write(ref s_lastTouchedStream, owner);
                }
                else if (globalLruNode != null)
                {
                    if (globalLruNode.List == s_globalLru)
                    {
                        s_globalLru.Remove(globalLruNode);
                    }
                    globalLruNode = null;
                    if (ReferenceEquals(Volatile.Read(ref s_lastTouchedStream), owner))
                    {
                        Volatile.Write(ref s_lastTouchedStream, null);
                    }
                }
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
                    if (globalLruNode != null)
                    {
                        if (globalLruNode.List == s_globalLru)
                        {
                            s_globalLru.Remove(globalLruNode);
                        }
                        globalLruNode = null;
                    }
                    if (ReferenceEquals(Volatile.Read(ref s_lastTouchedStream), owner))
                    {
                        Volatile.Write(ref s_lastTouchedStream, null);
                    }
                }
            }

            return freed;
        }

        long IGlobalBlockCacheOwner.TryEvictCachedBlocks() => TryEvictCachedBlocks();

        internal long TryEvictCachedBlocks()
        {
            if (!Monitor.TryEnter(_syncRoot))
            {
                return 0;
            }

            try
            {
                return ReleaseAllCachedBuffersLocked();
            }
            finally
            {
                Monitor.Exit(_syncRoot);
            }
        }

        internal long EvictCachedBlocks()
        {
            lock (_syncRoot)
            {
                return ReleaseAllCachedBuffersLocked();
            }
        }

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
                        var node = s_globalLru.Last;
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
                lock (_syncRoot)
                {
                    ReleaseAllCachedBuffersLocked();

                    var handle = Interlocked.Exchange(ref _sharedHandle, null);
                    handle?.Release();

                    var disposable = Interlocked.Exchange(ref _ownedDisposable, null);
                    var stream = Interlocked.Exchange(ref _ownedSourceStream, null);
                    if (disposable != null)
                    {
                        disposable.Dispose();
                    }
                    else
                    {
                        stream?.Dispose();
                    }
                }
            }

            base.Dispose(disposing);
        }
    }
}
