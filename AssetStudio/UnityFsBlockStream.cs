#nullable enable
using K4os.Compression.LZ4;
using System;
using System.IO;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Seekable, read-only, block-on-demand stream over a UnityFS bundle's uncompressed payload
    /// (supporting None / LZ4 / LZ4HC storage blocks). Decompresses only the exact blocks touched
    /// by callers and bounds resident RAM to a tiny pooled LRU block window (default 8 blocks ~= 1 MiB)
    /// regardless of total bundle size.
    /// </summary>
    public sealed class UnityFsBlockStream : Stream
    {
        public const int DefaultMaxCachedBlocks = 8;
        private const int UncompressedSegmentBytes = 128 * 1024;
        internal const int DirectZeroCopyReadThresholdBytes = 32 * 1024;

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

        private SharedFileHandle? _sharedHandle;
        private Stream? _ownedSourceStream;
        private IDisposable? _ownedDisposable;
        private byte[]? _compressedScratch;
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

            lock (_syncRoot)
            {
                ThrowIfDisposed();
                long pos = _position;
                if (pos >= _totalUncompressedSize)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(buffer.Length, _totalUncompressedSize - pos);
                int copied = 0;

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
                    if (IsUncompressed(_blocksInfo[blockIdx]) && remainingInBlock >= DirectZeroCopyReadThresholdBytes)
                    {
                        // Zero-copy direct read into caller's span: avoids double-copying large uncompressed
                        // payloads (e.g. .resS textures/meshes/audio) and prevents evicting hot LZ4 LRU blocks.
                        long sourceOffset = _sourceBaseOffset + _compressedOffsets[blockIdx] + offsetInBlock;
                        ReadExactFromSourceLocked(buffer.Slice(copied, remainingInBlock), sourceOffset);
                        Interlocked.Add(ref _directZeroCopyReadBytes, remainingInBlock);
                        copied += remainingInBlock;
                        pos += remainingInBlock;
                        continue;
                    }

                    long segmentStart = IsUncompressed(_blocksInfo[blockIdx])
                        ? offsetInBlock - (offsetInBlock % UncompressedSegmentBytes)
                        : 0;
                    var segmentData = GetOrLoadSegmentLocked(blockIdx, segmentStart, out int segmentLength);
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
                return copied;
            }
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
                ? (int)Math.Min(UncompressedSegmentBytes, block.uncompressedSize - segmentStart)
                : (int)block.uncompressedSize;

            byte[]? dstBuffer = _cache[slotIndex].Buffer;
            if (dstBuffer == null || dstBuffer.Length < uncompressedSize)
            {
                if (dstBuffer != null)
                {
                    _cache[slotIndex].Buffer = null;
                    _cache[slotIndex].BlockIndex = -1;
                    BigArrayPool<byte>.Shared.Return(dstBuffer);
                }
                dstBuffer = BigArrayPool<byte>.Shared.Rent(Math.Max(1, uncompressedSize));
                _cache[slotIndex].Buffer = dstBuffer;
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
                    if (_compressedScratch == null || _compressedScratch.Length < compressedSize)
                    {
                        if (_compressedScratch != null)
                        {
                            var old = _compressedScratch;
                            _compressedScratch = null;
                            BigArrayPool<byte>.Shared.Return(old);
                        }
                        _compressedScratch = BigArrayPool<byte>.Shared.Rent(Math.Max(1, compressedSize));
                    }

                    ReadExactFromSourceLocked(_compressedScratch.AsSpan(0, compressedSize), readOffset);
                    int written = LZ4Codec.Decode(_compressedScratch, 0, compressedSize, dstBuffer, 0, uncompressedSize);
                    if (written != uncompressedSize)
                    {
                        throw new IOException($"LZ4 block decompression error at block {blockIndex}: wrote {written} bytes, expected {uncompressedSize} bytes.");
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

            segmentLength = uncompressedSize;
            return dstBuffer;
        }

        private void ReadExactFromSourceLocked(Span<byte> destination, long sourceOffset)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            var handle = _sharedHandle;
            if (handle != null)
            {
                int total = 0;
                while (total < destination.Length)
                {
                    int read = RandomAccess.Read(handle.SafeFileHandle, destination.Slice(total), sourceOffset + total);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of UnityFS bundle stream at offset {sourceOffset + total}: expected {destination.Length} bytes, read {total}.");
                    }
                    total += read;
                }
                return;
            }

            var stream = _ownedSourceStream;
            if (stream != null)
            {
                stream.Position = sourceOffset;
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
                    for (int i = 0; i < _cache.Length; i++)
                    {
                        var buf = _cache[i].Buffer;
                        _cache[i].Buffer = null;
                        _cache[i].BlockIndex = -1;
                        _cache[i].Length = 0;
                        if (buf != null)
                        {
                            BigArrayPool<byte>.Shared.Return(buf);
                        }
                    }

                    if (_compressedScratch != null)
                    {
                        var scratch = _compressedScratch;
                        _compressedScratch = null;
                        BigArrayPool<byte>.Shared.Return(scratch);
                    }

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
