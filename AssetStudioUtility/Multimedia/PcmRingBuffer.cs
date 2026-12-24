#nullable enable
using System;
using System.Buffers;
using System.Threading;

namespace AssetStudio.Multimedia
{
    public sealed class PcmRingBuffer : IDisposable
    {
        private const int MinimumCapacityBytes = 4096;

        private readonly object _sync = new();
        private readonly int _capacityBytes;
        private byte[]? _buffer;
        private int _readPosition;
        private int _writePosition;
        private int _count;
        private bool _writeCompleted;
        private bool _disposed;

        public PcmRingBuffer(int capacityBytes)
        {
            if (capacityBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacityBytes), "Capacity must be positive.");
            }

            _capacityBytes = capacityBytes;
            _buffer = ArrayPool<byte>.Shared.Rent(capacityBytes);
        }

        public int CapacityBytes => _capacityBytes;

        public int AvailableBytes
        {
            get
            {
                lock (_sync)
                {
                    return _count;
                }
            }
        }

        public int FreeBytes
        {
            get
            {
                lock (_sync)
                {
                    return _disposed ? 0 : _capacityBytes - _count;
                }
            }
        }

        public bool IsWriteCompleted
        {
            get
            {
                lock (_sync)
                {
                    return _writeCompleted;
                }
            }
        }

        public long DroppedPackets => 0L;

        public static int ComputeCapacityBytes(
            int sampleRate,
            int channels,
            int bytesPerSample,
            int targetMilliseconds = 250)
        {
            if (sampleRate <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
            }

            if (channels <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(channels), "Channel count must be positive.");
            }

            if (bytesPerSample <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytesPerSample), "Bytes per sample must be positive.");
            }

            if (targetMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetMilliseconds), "Target buffering duration must be positive.");
            }

            long blockAlign = checked((long)channels * bytesPerSample);
            double targetFrames = Math.Ceiling(sampleRate * (targetMilliseconds / 1000.0));
            long requestedBytes = checked((long)targetFrames * blockAlign);
            long sizedBytes = Math.Max(requestedBytes, MinimumCapacityBytes);
            long remainder = sizedBytes % blockAlign;
            if (remainder != 0)
            {
                sizedBytes = checked(sizedBytes + (blockAlign - remainder));
            }

            return checked((int)sizedBytes);
        }

        public int TryWrite(ReadOnlySpan<byte> source)
        {
            if (source.IsEmpty)
            {
                return 0;
            }

            lock (_sync)
            {
                if (_disposed || _writeCompleted || _buffer == null)
                {
                    return 0;
                }

                int writable = Math.Min(source.Length, _capacityBytes - _count);
                if (writable <= 0)
                {
                    return 0;
                }

                WriteLocked(source.Slice(0, writable));
                Monitor.PulseAll(_sync);
                return writable;
            }
        }

        public int WriteBlocking(ReadOnlySpan<byte> source, CancellationToken cancellationToken = default)
        {
            if (source.IsEmpty)
            {
                return 0;
            }

            cancellationToken.ThrowIfCancellationRequested();

            using CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static state => ((PcmRingBuffer)state!).PulseWaiters(), this)
                : default;

            int offset = 0;
            while (offset < source.Length)
            {
                lock (_sync)
                {
                    while (_count == _capacityBytes && !_writeCompleted && !_disposed)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Monitor.Wait(_sync);
                    }

                    if (_writeCompleted || _disposed || _buffer == null)
                    {
                        return offset;
                    }

                    int chunk = Math.Min(source.Length - offset, _capacityBytes - _count);
                    WriteLocked(source.Slice(offset, chunk));
                    offset += chunk;
                    Monitor.PulseAll(_sync);
                }
            }

            return offset;
        }

        public int Read(Span<byte> destination)
        {
            if (destination.IsEmpty)
            {
                return 0;
            }

            lock (_sync)
            {
                if (_disposed || _count == 0 || _buffer == null)
                {
                    return 0;
                }

                int readable = Math.Min(destination.Length, _count);
                ReadLocked(destination.Slice(0, readable));
                Monitor.PulseAll(_sync);
                return readable;
            }
        }

        public int ReadBlocking(Span<byte> destination, CancellationToken cancellationToken = default)
        {
            if (destination.IsEmpty)
            {
                return 0;
            }

            cancellationToken.ThrowIfCancellationRequested();

            using CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static state => ((PcmRingBuffer)state!).PulseWaiters(), this)
                : default;

            lock (_sync)
            {
                while (_count == 0 && !_writeCompleted && !_disposed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Monitor.Wait(_sync);
                }

                if (_count == 0 || _disposed || _buffer == null)
                {
                    return 0;
                }

                int readable = Math.Min(destination.Length, _count);
                ReadLocked(destination.Slice(0, readable));
                Monitor.PulseAll(_sync);
                return readable;
            }
        }

        public void CompleteWriting()
        {
            lock (_sync)
            {
                _writeCompleted = true;
                Monitor.PulseAll(_sync);
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _readPosition = 0;
                _writePosition = 0;
                _count = 0;
                _writeCompleted = false;
                Monitor.PulseAll(_sync);
            }
        }

        public void Dispose()
        {
            byte[]? toReturn;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _writeCompleted = true;
                _readPosition = 0;
                _writePosition = 0;
                _count = 0;
                toReturn = _buffer;
                _buffer = null;
                Monitor.PulseAll(_sync);
            }

            if (toReturn != null)
            {
                ArrayPool<byte>.Shared.Return(toReturn);
            }
        }

        private void WriteLocked(ReadOnlySpan<byte> source)
        {
            byte[] buffer = _buffer!;
            int firstChunk = Math.Min(source.Length, _capacityBytes - _writePosition);
            source.Slice(0, firstChunk).CopyTo(buffer.AsSpan(_writePosition, firstChunk));
            int remaining = source.Length - firstChunk;
            if (remaining > 0)
            {
                source.Slice(firstChunk, remaining).CopyTo(buffer.AsSpan(0, remaining));
            }

            _writePosition = (int)(((long)_writePosition + source.Length) % _capacityBytes);
            _count += source.Length;
        }

        private void ReadLocked(Span<byte> destination)
        {
            byte[] buffer = _buffer!;
            int firstChunk = Math.Min(destination.Length, _capacityBytes - _readPosition);
            buffer.AsSpan(_readPosition, firstChunk).CopyTo(destination.Slice(0, firstChunk));
            int remaining = destination.Length - firstChunk;
            if (remaining > 0)
            {
                buffer.AsSpan(0, remaining).CopyTo(destination.Slice(firstChunk, remaining));
            }

            _readPosition = (int)(((long)_readPosition + destination.Length) % _capacityBytes);
            _count -= destination.Length;
        }

        private void PulseWaiters()
        {
            lock (_sync)
            {
                Monitor.PulseAll(_sync);
            }
        }
    }
}
