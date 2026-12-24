#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;

namespace AssetStudio.Multimedia
{
    public sealed class PooledVideoFrame : IDisposable
    {
        private VideoFrameBufferPool? _owner;
        private byte[]? _buffer;
        private int _disposed;

        internal PooledVideoFrame(
            VideoFrameBufferPool owner,
            byte[] buffer,
            int width,
            int height,
            int stride,
            int byteLength,
            double timestampSeconds)
        {
            _owner = owner;
            _buffer = buffer;
            Width = width;
            Height = height;
            Stride = stride;
            ByteLength = byteLength;
            TimestampSeconds = timestampSeconds;
        }

        public int Width { get; }
        public int Height { get; }
        public int Stride { get; }
        public int ByteLength { get; }
        public double TimestampSeconds { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public ReadOnlySpan<byte> Span
        {
            get
            {
                byte[] buffer = GetLiveBuffer();
                return buffer.AsSpan(0, ByteLength);
            }
        }

        public Span<byte> WritableSpan
        {
            get
            {
                byte[] buffer = GetLiveBuffer();
                return buffer.AsSpan(0, ByteLength);
            }
        }

        internal byte[] DangerousGetBuffer() => GetLiveBuffer();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            byte[]? buffer = Interlocked.Exchange(ref _buffer, null);
            VideoFrameBufferPool? owner = Interlocked.Exchange(ref _owner, null);
            if (buffer == null)
            {
                return;
            }

            if (owner != null)
            {
                owner.ReturnBuffer(buffer, ByteLength);
            }
            else
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private byte[] GetLiveBuffer()
        {
            byte[]? buffer = Volatile.Read(ref _buffer);
            if (Volatile.Read(ref _disposed) != 0 || buffer == null)
            {
                throw new ObjectDisposedException(nameof(PooledVideoFrame));
            }

            return buffer;
        }
    }

    public sealed class VideoFrameBufferPool : IDisposable
    {
        public const long DefaultMaxCachedBytes = 128L * 1024L * 1024L;

        private readonly object _poolLock = new();
        private readonly ConcurrentDictionary<int, ConcurrentStack<byte[]>> _buckets = new();
        private readonly long _maxCachedBytes;
        private long _cachedBytes;
        private long _rents;
        private long _returns;
        private long _poolHits;
        private long _activeCount;
        private int _disposed;

        public VideoFrameBufferPool(long maxCachedBytes = DefaultMaxCachedBytes)
        {
            if (maxCachedBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCachedBytes), "Maximum cached bytes cannot be negative.");
            }

            _maxCachedBytes = maxCachedBytes;
        }

        public long MaxCachedBytes => _maxCachedBytes;
        public long CachedBytes => Interlocked.Read(ref _cachedBytes);
        public long Rents => Interlocked.Read(ref _rents);
        public long Returns => Interlocked.Read(ref _returns);
        public long PoolHits => Interlocked.Read(ref _poolHits);
        public long ActiveCount => Interlocked.Read(ref _activeCount);

        public PooledVideoFrame Rent(int width, int height, int stride, double timestampSeconds)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (width <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width), "Frame width must be positive.");
            }

            if (height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(height), "Frame height must be positive.");
            }

            if (stride <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stride), "Frame stride must be positive.");
            }

            int byteLength = checked(stride * height);
            byte[]? buffer = null;

            if (_buckets.TryGetValue(byteLength, out ConcurrentStack<byte[]>? stack) && stack.TryPop(out byte[]? pooled))
            {
                Interlocked.Add(ref _cachedBytes, -pooled.Length);
                Interlocked.Increment(ref _poolHits);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Video);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.Video, null, -pooled.Length);
                buffer = pooled;
            }
            else
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Video);
                buffer = ArrayPool<byte>.Shared.Rent(byteLength);
            }

            Interlocked.Increment(ref _rents);
            Interlocked.Increment(ref _activeCount);
            return new PooledVideoFrame(this, buffer, width, height, stride, byteLength, timestampSeconds);
        }

        internal void ReturnBuffer(byte[] buffer, int byteLength)
        {
            Interlocked.Increment(ref _returns);
            Interlocked.Decrement(ref _activeCount);

            if (Volatile.Read(ref _disposed) != 0 || _maxCachedBytes == 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                return;
            }

            bool returnedToPool = false;
            lock (_poolLock)
            {
                if (_disposed == 0)
                {
                    long reserved = Interlocked.Add(ref _cachedBytes, buffer.Length);
                    if (reserved <= _maxCachedBytes)
                    {
                        ConcurrentStack<byte[]> stack = _buckets.GetOrAdd(byteLength, static _ => new ConcurrentStack<byte[]>());
                        stack.Push(buffer);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.Video, null, buffer.Length);
                        returnedToPool = true;
                    }
                    else
                    {
                        Interlocked.Add(ref _cachedBytes, -buffer.Length);
                    }
                }
            }

            if (!returnedToPool)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public void Clear()
        {
            long reclaimed = 0;
            lock (_poolLock)
            {
                foreach (var pair in _buckets)
                {
                    if (_buckets.TryRemove(pair.Key, out ConcurrentStack<byte[]>? stack))
                    {
                        while (stack.TryPop(out byte[]? buffer))
                        {
                            Interlocked.Add(ref _cachedBytes, -buffer.Length);
                            reclaimed += buffer.Length;
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
            }

            if (reclaimed > 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.Video, null, -reclaimed);
            }
        }

        public void Dispose()
        {
            long reclaimed = 0;
            lock (_poolLock)
            {
                if (_disposed != 0)
                {
                    return;
                }

                Volatile.Write(ref _disposed, 1);
                foreach (var pair in _buckets)
                {
                    if (_buckets.TryRemove(pair.Key, out ConcurrentStack<byte[]>? stack))
                    {
                        while (stack.TryPop(out byte[]? buffer))
                        {
                            Interlocked.Add(ref _cachedBytes, -buffer.Length);
                            reclaimed += buffer.Length;
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
            }

            if (reclaimed > 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.Video, null, -reclaimed);
            }
        }
    }
}
