#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    /// <summary>
    /// Read-only seekable stream presenting an ordered sequence of file slices as a single
    /// contiguous 64-bit stream with zero copying, binary-search slice lookup, and lock-free
    /// <see cref="RandomAccess.Read"/> via <see cref="SharedFileHandle"/>.
    /// </summary>
    internal sealed class CompositeSplitStream : Stream, IIndependentPositionStream, IRandomAccessBlockReader
    {
        private const int ReadAheadBufferSize = 32 * 1024;

        private readonly record struct PartEntry(
            SharedFileHandle Handle,
            long LogicalStart,
            long PhysicalOffset,
            long Length);

        private readonly PartEntry[] _parts;
        private readonly SharedFileHandle[] _uniqueHandles;
        private readonly long _length;
        private readonly object _lifecycleLock = new();
        private long _position;
        private int _disposed;
        private byte[]? _readBuffer;
        private long _readBufferLogicalPos;
        private int _readBufferCount;

        public CompositeSplitStream(SharedFileHandle sharedHandle, IReadOnlyList<(long Offset, long Length)> parts)
        {
            ArgumentNullException.ThrowIfNull(sharedHandle);
            ArgumentNullException.ThrowIfNull(parts);

            var builtParts = new List<PartEntry>(parts.Count);
            long totalLength = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                var (offset, length) = parts[i];
                if (offset < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(parts), $"Part {i} offset {offset} must be non-negative.");
                }
                if (length < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(parts), $"Part {i} length {length} must be non-negative.");
                }
                if (length == 0)
                {
                    continue;
                }

                _ = checked(offset + length);
                long logicalStart = totalLength;
                totalLength = checked(totalLength + length);
                builtParts.Add(new PartEntry(sharedHandle, logicalStart, offset, length));
            }

            if (builtParts.Count == 0)
            {
                _parts = Array.Empty<PartEntry>();
                _uniqueHandles = Array.Empty<SharedFileHandle>();
                _length = 0;
                return;
            }

            _parts = builtParts.ToArray();
            _uniqueHandles = new[] { sharedHandle.AddRef() };
            _length = totalLength;
        }

        public CompositeSplitStream(IReadOnlyList<(SharedFileHandle Handle, long Offset, long Length)> parts)
        {
            ArgumentNullException.ThrowIfNull(parts);

            var builtParts = new List<PartEntry>(parts.Count);
            var acquiredHandles = new List<SharedFileHandle>();
            long totalLength = 0;

            try
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    var (handle, offset, length) = parts[i];
                    ArgumentNullException.ThrowIfNull(handle);
                    if (offset < 0)
                    {
                        throw new ArgumentOutOfRangeException(nameof(parts), $"Part {i} offset {offset} must be non-negative.");
                    }
                    if (length < 0)
                    {
                        throw new ArgumentOutOfRangeException(nameof(parts), $"Part {i} length {length} must be non-negative.");
                    }
                    if (length == 0)
                    {
                        continue;
                    }

                    _ = checked(offset + length);
                    if (!ContainsReference(acquiredHandles, handle))
                    {
                        acquiredHandles.Add(handle.AddRef());
                    }

                    long logicalStart = totalLength;
                    totalLength = checked(totalLength + length);
                    builtParts.Add(new PartEntry(handle, logicalStart, offset, length));
                }
            }
            catch
            {
                for (int i = 0; i < acquiredHandles.Count; i++)
                {
                    acquiredHandles[i].Release();
                }
                throw;
            }

            _parts = builtParts.ToArray();
            _uniqueHandles = acquiredHandles.ToArray();
            _length = totalLength;
        }

        private CompositeSplitStream(PartEntry[] parts, SharedFileHandle[] uniqueHandles, long length)
        {
            _parts = parts;
            _uniqueHandles = uniqueHandles;
            _length = length;
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                ThrowIfDisposed();
                if (value < 0 || value > _length)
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
            ThrowIfDisposed();
            if (_position >= _length || buffer.IsEmpty)
            {
                return 0;
            }

            long remaining = _length - _position;
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int totalCopied = 0;

            while (totalCopied < toRead)
            {
                int need = toRead - totalCopied;
                var buf = _readBuffer;
                if (buf != null)
                {
                    long bufOffset = _position - _readBufferLogicalPos;
                    if ((ulong)bufOffset < (ulong)_readBufferCount)
                    {
                        int available = _readBufferCount - (int)bufOffset;
                        int copyCount = Math.Min(need, available);
                        buf.AsSpan((int)bufOffset, copyCount).CopyTo(buffer.Slice(totalCopied, copyCount));
                        _position += copyCount;
                        totalCopied += copyCount;
                        continue;
                    }
                }

                if (need >= ReadAheadBufferSize)
                {
                    int directRead = ReadAtCore(_position, buffer.Slice(totalCopied, need));
                    if (directRead <= 0)
                    {
                        break;
                    }
                    _position += directRead;
                    totalCopied += directRead;
                    continue;
                }

                if (buf == null)
                {
                    int targetSize = (int)Math.Min(ReadAheadBufferSize, _length);
                    buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, targetSize));
                    _readBuffer = buf;
                }

                int maxChunk = Math.Min(ReadAheadBufferSize, buf.Length);
                int refillSize = (int)Math.Min(maxChunk, _length - _position);
                int filled = ReadAtCore(_position, buf.AsSpan(0, refillSize));
                _readBufferLogicalPos = _position;
                _readBufferCount = filled;

                if (filled <= 0)
                {
                    break;
                }

                int take = Math.Min(need, filled);
                buf.AsSpan(0, take).CopyTo(buffer.Slice(totalCopied, take));
                _position += take;
                totalCopied += take;
            }

            return totalCopied;
        }

        public override int ReadByte()
        {
            ThrowIfDisposed();
            if (_position >= _length)
            {
                return -1;
            }

            var buf = _readBuffer;
            if (buf != null)
            {
                long bufOffset = _position - _readBufferLogicalPos;
                if ((ulong)bufOffset < (ulong)_readBufferCount)
                {
                    _position++;
                    return buf[(int)bufOffset];
                }
            }

            Span<byte> oneByte = stackalloc byte[1];
            return Read(oneByte) == 1 ? oneByte[0] : -1;
        }

        public int ReadAt(long offset, Span<byte> destination)
        {
            ThrowIfDisposed();
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }
            return ReadAtCore(offset, destination);
        }

        public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long newPosition = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(_length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (newPosition < 0 || newPosition > _length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            _position = newPosition;
            return newPosition;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        public Stream CloneWithIndependentPosition()
        {
            lock (_lifecycleLock)
            {
                ThrowIfDisposed();
                if (_uniqueHandles.Length == 0)
                {
                    return new CompositeSplitStream(_parts, Array.Empty<SharedFileHandle>(), _length);
                }

                var clonedHandles = new SharedFileHandle[_uniqueHandles.Length];
                int acquired = 0;
                try
                {
                    for (; acquired < _uniqueHandles.Length; acquired++)
                    {
                        clonedHandles[acquired] = _uniqueHandles[acquired].AddRef();
                    }
                }
                catch
                {
                    for (int i = 0; i < acquired; i++)
                    {
                        clonedHandles[i].Release();
                    }
                    throw;
                }

                return new CompositeSplitStream(_parts, clonedHandles, _length);
            }
        }

        private int ReadAtCore(long offset, Span<byte> destination)
        {
            if (offset >= _length || destination.IsEmpty)
            {
                return 0;
            }

            long remaining = _length - offset;
            int toRead = (int)Math.Min(destination.Length, remaining);
            int totalRead = 0;
            long cursor = offset;
            int partIndex = FindPartIndex(cursor);
            if (partIndex < 0)
            {
                return 0;
            }

            while (totalRead < toRead && partIndex < _parts.Length)
            {
                PartEntry part = _parts[partIndex];
                long offsetInPart = cursor - part.LogicalStart;
                long availableInPart = part.Length - offsetInPart;
                int chunk = (int)Math.Min(toRead - totalRead, availableInPart);
                var slice = destination.Slice(totalRead, chunk);
                long physicalOffset = checked(part.PhysicalOffset + offsetInPart);

                int read;
                if (part.Handle.TryAcquireLease(out var lease))
                {
                    using (lease)
                    {
                        read = RandomAccess.Read(lease.Handle, slice, physicalOffset);
                    }
                }
                else
                {
                    read = RandomAccess.Read(part.Handle.SafeFileHandle, slice, physicalOffset);
                }

                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
                cursor += read;
                if (cursor >= part.LogicalStart + part.Length)
                {
                    partIndex++;
                }
            }

            return totalRead;
        }

        private int FindPartIndex(long logicalOffset)
        {
            int low = 0;
            int high = _parts.Length - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                PartEntry part = _parts[mid];
                if (logicalOffset < part.LogicalStart)
                {
                    high = mid - 1;
                }
                else if (logicalOffset >= part.LogicalStart + part.Length)
                {
                    low = mid + 1;
                }
                else
                {
                    return mid;
                }
            }

            return -1;
        }

        private static bool ContainsReference(List<SharedFileHandle> handles, SharedFileHandle candidate)
        {
            for (int i = 0; i < handles.Count; i++)
            {
                if (ReferenceEquals(handles[i], candidate))
                {
                    return true;
                }
            }
            return false;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(CompositeSplitStream));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                bool shouldRelease = false;
                byte[]? buf = null;
                lock (_lifecycleLock)
                {
                    if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    {
                        shouldRelease = true;
                        buf = _readBuffer;
                        _readBuffer = null;
                        _readBufferCount = 0;
                    }
                }

                if (shouldRelease)
                {
                    if (buf != null)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }

                    for (int i = 0; i < _uniqueHandles.Length; i++)
                    {
                        _uniqueHandles[i].Release();
                    }
                }
            }

            base.Dispose(disposing);
        }
    }
}
