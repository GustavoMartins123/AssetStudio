#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    /// <summary>
    /// Seekable stream backed by lazily rented fixed-size 64 KiB segments from
    /// <see cref="ArrayPool{T}.Shared"/>, avoiding upfront sizing allocations and LOH copies.
    /// Supports thread-safe explicit-offset reads and ref-counted independent-position views.
    /// </summary>
    internal sealed class SegmentedBufferStream : Stream, IIndependentPositionStream, IRandomAccessBlockReader
    {
        internal const int SegmentSize = 64 * 1024;
        private const int SegmentShift = 16;
        private const int SegmentMask = SegmentSize - 1;

        private SegmentStore? _store;
        private readonly bool _writable;
        private long _position;
        private int _disposed;

        public SegmentedBufferStream()
            : this(new SegmentStore(ArrayPool<byte>.Shared), writable: true)
        {
        }

        private SegmentedBufferStream(SegmentStore store, bool writable)
        {
            _store = store;
            _writable = writable;
            _position = 0;
        }

        internal int SegmentCount => GetStoreOrThrow().SegmentCount;

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => _writable && Volatile.Read(ref _disposed) == 0;

        public override long Length => GetStoreOrThrow().Length;

        public override long Position
        {
            get
            {
                ThrowIfDisposed();
                return _position;
            }
            set
            {
                ThrowIfDisposed();
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            var store = GetStoreOrThrow();
            int read = store.ReadAt(_position, buffer);
            _position += read;
            return read;
        }

        public override int ReadByte()
        {
            var store = GetStoreOrThrow();
            int value = store.ReadByteAt(_position);
            if (value >= 0)
            {
                _position++;
            }
            return value;
        }

        public int ReadAt(long offset, Span<byte> destination)
        {
            var store = GetStoreOrThrow();
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }
            return store.ReadAt(offset, destination);
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            Write(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var store = GetWritableStoreOrThrow();
            if (buffer.IsEmpty)
            {
                return;
            }

            long endPosition = checked(_position + buffer.Length);
            store.WriteAt(_position, buffer);
            _position = endPosition;
        }

        public override void WriteByte(byte value)
        {
            var store = GetWritableStoreOrThrow();
            long endPosition = checked(_position + 1);
            store.WriteByteAt(_position, value);
            _position = endPosition;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var store = GetStoreOrThrow();
            long newPosition = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(store.Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (newPosition < 0)
            {
                throw new IOException("An attempt was made to move the position before the beginning of the stream.");
            }

            _position = newPosition;
            return newPosition;
        }

        public override void SetLength(long value)
        {
            var store = GetWritableStoreOrThrow();
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            store.SetLength(value);
            if (_position > value)
            {
                _position = value;
            }
        }

        public override void Flush()
        {
        }

        public override void CopyTo(Stream destination, int bufferSize)
        {
            ArgumentNullException.ThrowIfNull(destination);
            var store = GetStoreOrThrow();
            long copied = store.CopyRangeTo(_position, destination);
            _position += copied;
        }

        public Stream CloneWithIndependentPosition()
        {
            var store = GetStoreOrThrow();
            if (!store.TryAddRef())
            {
                throw new ObjectDisposedException(nameof(SegmentedBufferStream));
            }

            return new SegmentedBufferStream(store, writable: false);
        }

        /// <summary>
        /// Writes all buffered bytes sequentially to <paramref name="destination"/> and
        /// immediately returns all rented segments to <see cref="ArrayPool{T}.Shared"/>.
        /// </summary>
        public void SpillToStream(Stream destination)
        {
            ArgumentNullException.ThrowIfNull(destination);
            var store = GetWritableStoreOrThrow();
            store.SpillTo(destination);
            _position = 0;
        }

        public byte[] ToArray()
        {
            var store = GetStoreOrThrow();
            return store.ToArray();
        }

        private SegmentStore GetStoreOrThrow()
        {
            ThrowIfDisposed();
            var store = Volatile.Read(ref _store);
            if (store == null)
            {
                throw new ObjectDisposedException(nameof(SegmentedBufferStream));
            }
            return store;
        }

        private SegmentStore GetWritableStoreOrThrow()
        {
            if (!_writable)
            {
                ThrowIfDisposed();
                throw new NotSupportedException("Stream does not support writing.");
            }
            return GetStoreOrThrow();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(SegmentedBufferStream));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
            {
                Interlocked.Exchange(ref _store, null)?.Release();
            }
            base.Dispose(disposing);
        }

        private sealed class SegmentStore
        {
            private readonly ArrayPool<byte> _pool;
            private byte[]?[] _segments;
            private int _segmentCount;
            private long _length;
            private int _refCount;

            public SegmentStore(ArrayPool<byte> pool)
            {
                _pool = pool;
                _segments = Array.Empty<byte[]?>();
                _refCount = 1;
            }

            public long Length => Volatile.Read(ref _length);
            public int SegmentCount => Volatile.Read(ref _segmentCount);

            public bool TryAddRef()
            {
                while (true)
                {
                    int current = Volatile.Read(ref _refCount);
                    if (current <= 0)
                    {
                        return false;
                    }
                    if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    {
                        return true;
                    }
                }
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref _refCount) == 0)
                {
                    ReleaseAllSegments();
                }
            }

            public int ReadAt(long offset, Span<byte> destination)
            {
                long currentLength = Volatile.Read(ref _length);
                if (offset >= currentLength || destination.IsEmpty)
                {
                    return 0;
                }

                long remaining = currentLength - offset;
                int toRead = (int)Math.Min(destination.Length, remaining);
                byte[]?[] segments = Volatile.Read(ref _segments);
                int totalRead = 0;
                long cursor = offset;

                while (totalRead < toRead)
                {
                    int segIndex = checked((int)(cursor >> SegmentShift));
                    int segOffset = (int)(cursor & SegmentMask);
                    int chunk = Math.Min(toRead - totalRead, SegmentSize - segOffset);
                    byte[]? seg = (uint)segIndex < (uint)segments.Length ? Volatile.Read(ref segments[segIndex]) : null;
                    if (seg == null)
                    {
                        destination.Slice(totalRead, chunk).Clear();
                    }
                    else
                    {
                        seg.AsSpan(segOffset, chunk).CopyTo(destination.Slice(totalRead, chunk));
                    }

                    totalRead += chunk;
                    cursor += chunk;
                }

                return totalRead;
            }

            public int ReadByteAt(long offset)
            {
                long currentLength = Volatile.Read(ref _length);
                if (offset >= currentLength)
                {
                    return -1;
                }

                byte[]?[] segments = Volatile.Read(ref _segments);
                int segIndex = checked((int)(offset >> SegmentShift));
                int segOffset = (int)(offset & SegmentMask);
                byte[]? seg = (uint)segIndex < (uint)segments.Length ? Volatile.Read(ref segments[segIndex]) : null;
                return seg == null ? 0 : seg[segOffset];
            }

            public void WriteAt(long offset, ReadOnlySpan<byte> source)
            {
                long currentLength = _length;
                if (offset > currentLength)
                {
                    ZeroGap(currentLength, offset);
                }

                int totalWritten = 0;
                long cursor = offset;
                while (totalWritten < source.Length)
                {
                    int segIndex = checked((int)(cursor >> SegmentShift));
                    int segOffset = (int)(cursor & SegmentMask);
                    int chunk = Math.Min(source.Length - totalWritten, SegmentSize - segOffset);
                    bool clearIfAllocated = ((long)segIndex << SegmentShift) < currentLength || (offset > currentLength && segOffset > 0);
                    byte[] seg = EnsureSegment(segIndex, clearIfAllocated);
                    source.Slice(totalWritten, chunk).CopyTo(seg.AsSpan(segOffset, chunk));
                    totalWritten += chunk;
                    cursor += chunk;
                }

                if (cursor > currentLength)
                {
                    Volatile.Write(ref _length, cursor);
                }
            }

            public void WriteByteAt(long offset, byte value)
            {
                long currentLength = _length;
                if (offset > currentLength)
                {
                    ZeroGap(currentLength, offset);
                }

                int segIndex = checked((int)(offset >> SegmentShift));
                int segOffset = (int)(offset & SegmentMask);
                bool clearIfAllocated = ((long)segIndex << SegmentShift) < currentLength || (offset > currentLength && segOffset > 0);
                byte[] seg = EnsureSegment(segIndex, clearIfAllocated);
                seg[segOffset] = value;

                long end = offset + 1;
                if (end > currentLength)
                {
                    Volatile.Write(ref _length, end);
                }
            }

            public void SetLength(long newLength)
            {
                long currentLength = _length;
                if (newLength == currentLength)
                {
                    return;
                }

                if (newLength > currentLength)
                {
                    ZeroGap(currentLength, newLength);
                    Volatile.Write(ref _length, newLength);
                    return;
                }

                int keepSegments = newLength == 0 ? 0 : checked((int)((newLength - 1) >> SegmentShift) + 1);
                int oldSegmentCount = _segmentCount;
                Volatile.Write(ref _length, newLength);
                byte[]?[] segments = _segments;
                for (int i = keepSegments; i < oldSegmentCount; i++)
                {
                    var seg = segments[i];
                    if (seg != null)
                    {
                        segments[i] = null;
                        _pool.Return(seg);
                    }
                }

                if (keepSegments < oldSegmentCount)
                {
                    Volatile.Write(ref _segmentCount, keepSegments);
                }
            }

            public long CopyRangeTo(long startOffset, Stream destination)
            {
                long currentLength = Volatile.Read(ref _length);
                if (startOffset >= currentLength)
                {
                    return 0;
                }

                byte[]?[] segments = Volatile.Read(ref _segments);
                long remaining = currentLength - startOffset;
                long cursor = startOffset;
                long totalCopied = 0;

                while (remaining > 0)
                {
                    int segIndex = checked((int)(cursor >> SegmentShift));
                    int segOffset = (int)(cursor & SegmentMask);
                    int chunk = (int)Math.Min(remaining, SegmentSize - segOffset);
                    byte[]? seg = (uint)segIndex < (uint)segments.Length ? Volatile.Read(ref segments[segIndex]) : null;
                    if (seg != null)
                    {
                        destination.Write(seg, segOffset, chunk);
                    }
                    else
                    {
                        WriteZeros(destination, chunk);
                    }

                    cursor += chunk;
                    remaining -= chunk;
                    totalCopied += chunk;
                }

                return totalCopied;
            }

            public void SpillTo(Stream destination)
            {
                if (Volatile.Read(ref _refCount) > 1)
                {
                    throw new InvalidOperationException("Cannot spill a SegmentedBufferStream while independent views remain active.");
                }

                try
                {
                    long remaining = _length;
                    int segCount = _segmentCount;
                    byte[]?[] segments = _segments;
                    for (int i = 0; remaining > 0; i++)
                    {
                        int chunk = (int)Math.Min(remaining, SegmentSize);
                        byte[]? seg = i < segCount && (uint)i < (uint)segments.Length ? segments[i] : null;
                        if (seg != null)
                        {
                            destination.Write(seg, 0, chunk);
                            segments[i] = null;
                            _pool.Return(seg);
                        }
                        else
                        {
                            WriteZeros(destination, chunk);
                        }
                        remaining -= chunk;
                    }
                }
                finally
                {
                    ReleaseAllSegments();
                }
            }

            public byte[] ToArray()
            {
                long currentLength = Volatile.Read(ref _length);
                if (currentLength == 0)
                {
                    return Array.Empty<byte>();
                }
                if (currentLength > Array.MaxLength)
                {
                    throw new InvalidOperationException($"Buffered length {currentLength} exceeds maximum byte array length.");
                }

                byte[] result = new byte[(int)currentLength];
                ReadAt(0, result);
                return result;
            }

            private byte[] EnsureSegment(int index, bool clearIfAllocated = false)
            {
                byte[]?[] segments = _segments;
                if (index >= segments.Length)
                {
                    long newCap = segments.Length == 0 ? 4L : (long)segments.Length * 2L;
                    if (newCap <= index)
                    {
                        newCap = (long)index + 1L;
                    }
                    if (newCap > Array.MaxLength)
                    {
                        throw new IOException($"Segmented buffer segment count {newCap} exceeds maximum array capacity.");
                    }

                    var grown = new byte[(int)newCap][];
                    Array.Copy(segments, 0, grown, 0, _segmentCount);
                    Volatile.Write(ref _segments, grown);
                    segments = grown;
                }

                byte[]? seg = segments[index];
                if (seg == null)
                {
                    seg = _pool.Rent(SegmentSize);
                    if (clearIfAllocated)
                    {
                        Array.Clear(seg, 0, SegmentSize);
                    }
                    Volatile.Write(ref segments[index], seg);
                }

                if (index >= _segmentCount)
                {
                    Volatile.Write(ref _segmentCount, index + 1);
                }

                return seg;
            }

            private void ZeroGap(long start, long end)
            {
                long cursor = start;
                while (cursor < end)
                {
                    int segIndex = checked((int)(cursor >> SegmentShift));
                    int segOffset = (int)(cursor & SegmentMask);
                    int chunk = (int)Math.Min(end - cursor, SegmentSize - segOffset);
                    if (segIndex < _segmentCount)
                    {
                        byte[]? seg = _segments[segIndex];
                        if (seg != null)
                        {
                            Array.Clear(seg, segOffset, chunk);
                        }
                    }
                    cursor += chunk;
                }
            }

            private void ReleaseAllSegments()
            {
                var segments = Interlocked.Exchange(ref _segments, Array.Empty<byte[]?>());
                int count = Interlocked.Exchange(ref _segmentCount, 0);
                Volatile.Write(ref _length, 0);
                for (int i = 0; i < count; i++)
                {
                    var seg = segments[i];
                    if (seg != null)
                    {
                        segments[i] = null;
                        _pool.Return(seg);
                    }
                }
            }

            private static void WriteZeros(Stream destination, int count)
            {
                Span<byte> zeros = stackalloc byte[256];
                zeros.Clear();
                int remaining = count;
                while (remaining > 0)
                {
                    int chunk = Math.Min(remaining, zeros.Length);
                    destination.Write(zeros.Slice(0, chunk));
                    remaining -= chunk;
                }
            }
        }
    }
}
