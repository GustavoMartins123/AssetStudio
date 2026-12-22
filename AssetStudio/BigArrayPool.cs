using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    /// <summary>
    /// Shared pool for transient decompression and texture buffers.
    /// Buffers up to 1 MB delegate to <see cref="ArrayPool{T}.Shared"/> (which trims on Gen2 GC).
    /// Buffers above 1 MB use a strictly bounded pool backed by weak references so LOH arrays
    /// are reused across consecutive operations between Gen2 GCs and reclaimed immediately on Gen2 GC.
    /// </summary>
    public static class BigArrayPool<T>
    {
        internal const int SmallBufferMaxBytes = 1 * 1024 * 1024;
        internal const long LargeBufferMaxRetainedBytes = 32L * 1024 * 1024;
        internal const int LargeBufferMaxRetainedCount = 3;

        private static readonly BoundedBigArrayPool s_shared = new BoundedBigArrayPool();

        public static ArrayPool<T> Shared => s_shared;

        internal static long RetainedLargeBufferBytes => s_shared.GetRetainedLargeBufferBytes();

        internal static int RetainedLargeBufferCount => s_shared.GetRetainedLargeBufferCount();

        public static void TrimLargeBuffers() => s_shared.ClearLargeBuffers();

        private sealed class BoundedBigArrayPool : ArrayPool<T>
        {
            private static readonly int ElementSize = Math.Max(1, Unsafe.SizeOf<T>());
            private static readonly int SmallMaxLength = Math.Min(1024 * 1024, Math.Max(1, SmallBufferMaxBytes / ElementSize));
            private static readonly bool NeedsClear = RuntimeHelpers.IsReferenceOrContainsReferences<T>();

            private readonly object _gate = new object();
            private readonly List<WeakReference<T[]>> _largeBuffers = new List<WeakReference<T[]>>(LargeBufferMaxRetainedCount);

            public override T[] Rent(int minimumLength)
            {
                if (minimumLength < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(minimumLength));
                }

                if (minimumLength == 0)
                {
                    return Array.Empty<T>();
                }

                if (minimumLength <= SmallMaxLength)
                {
                    return ArrayPool<T>.Shared.Rent(minimumLength);
                }

                long maxAcceptableLength = (long)minimumLength * 2L;
                lock (_gate)
                {
                    int bestIndex = -1;
                    int bestLength = int.MaxValue;
                    T[]? bestBuffer = null;

                    for (int i = _largeBuffers.Count - 1; i >= 0; i--)
                    {
                        if (!_largeBuffers[i].TryGetTarget(out var candidate))
                        {
                            _largeBuffers.RemoveAt(i);
                            if (bestIndex > i)
                            {
                                bestIndex--;
                            }
                            continue;
                        }

                        if (candidate.Length >= minimumLength
                            && candidate.Length <= maxAcceptableLength
                            && candidate.Length < bestLength)
                        {
                            bestIndex = i;
                            bestLength = candidate.Length;
                            bestBuffer = candidate;
                        }
                    }

                    if (bestIndex >= 0 && bestBuffer != null)
                    {
                        _largeBuffers.RemoveAt(bestIndex);
                        return bestBuffer;
                    }
                }

                return NeedsClear ? new T[minimumLength] : GC.AllocateUninitializedArray<T>(minimumLength);
            }

            public override void Return(T[] array, bool clearArray = false)
            {
                if (array == null)
                {
                    throw new ArgumentNullException(nameof(array));
                }

                if (array.Length == 0)
                {
                    return;
                }

                bool effectiveClear = clearArray || NeedsClear;
                if (array.Length <= SmallMaxLength)
                {
                    ArrayPool<T>.Shared.Return(array, effectiveClear);
                    return;
                }

                if (effectiveClear)
                {
                    Array.Clear(array, 0, array.Length);
                }

                long arrayBytes = (long)array.Length * ElementSize;
                if (arrayBytes > LargeBufferMaxRetainedBytes)
                {
                    return;
                }

                lock (_gate)
                {
                    long liveBytes = 0;
                    for (int i = _largeBuffers.Count - 1; i >= 0; i--)
                    {
                        if (!_largeBuffers[i].TryGetTarget(out var existing))
                        {
                            _largeBuffers.RemoveAt(i);
                            continue;
                        }

                        if (ReferenceEquals(existing, array))
                        {
                            return;
                        }

                        liveBytes += (long)existing.Length * ElementSize;
                    }

                    while (_largeBuffers.Count > 0
                        && (_largeBuffers.Count >= LargeBufferMaxRetainedCount || liveBytes + arrayBytes > LargeBufferMaxRetainedBytes))
                    {
                        if (_largeBuffers[0].TryGetTarget(out var evicted))
                        {
                            liveBytes -= (long)evicted.Length * ElementSize;
                        }
                        _largeBuffers.RemoveAt(0);
                    }

                    _largeBuffers.Add(new WeakReference<T[]>(array));
                }
            }

            internal long GetRetainedLargeBufferBytes()
            {
                lock (_gate)
                {
                    long total = 0;
                    for (int i = _largeBuffers.Count - 1; i >= 0; i--)
                    {
                        if (_largeBuffers[i].TryGetTarget(out var buf))
                        {
                            total += (long)buf.Length * ElementSize;
                        }
                        else
                        {
                            _largeBuffers.RemoveAt(i);
                        }
                    }
                    return total;
                }
            }

            internal int GetRetainedLargeBufferCount()
            {
                lock (_gate)
                {
                    for (int i = _largeBuffers.Count - 1; i >= 0; i--)
                    {
                        if (!_largeBuffers[i].TryGetTarget(out _))
                        {
                            _largeBuffers.RemoveAt(i);
                        }
                    }
                    return _largeBuffers.Count;
                }
            }

            internal void ClearLargeBuffers()
            {
                lock (_gate)
                {
                    _largeBuffers.Clear();
                }
            }
        }
    }
}
