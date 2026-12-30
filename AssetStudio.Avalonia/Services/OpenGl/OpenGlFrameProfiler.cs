using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe partial class OpenGlPreviewDevice
{
    internal GpuFrameProfiler? ActiveProfiler { get => _resources.Profiler; set => _resources.Profiler = value; }
    internal GpuFrameProfiler CreateFrameProfiler() => new OpenGlFrameProfiler(this);

    private sealed class OpenGlFrameProfiler : GpuFrameProfiler
    {
        private const int TimestampCount = 5;
        private const int QueryRingSize = 4;

        private readonly OpenGlPreviewDevice _owner;
        private readonly GlDispatchTable _api;
        private readonly uint[] _allQueries = new uint[QueryRingSize * TimestampCount];
        private readonly bool[] _slotPending = new bool[QueryRingSize];
        private readonly Queue<int> _pendingOrder = new(QueryRingSize);
        private readonly double[] _lastCompletedTimes = new double[TimestampCount];
        private int _nextSlot;
        private int _activeSlot = -1;
        private bool _disposed;

        public OpenGlFrameProfiler(OpenGlPreviewDevice device) : base(device)
        {
            _owner = device;
            _api = device._gl;
            if (_api.GenQueries == null || _api.DeleteQueries == null || _api.QueryCounter == null ||
                _api.GetQueryObjectui64v == null)
            {
                throw new NotSupportedException("OpenGL timestamp queries are unavailable.");
            }
            try
            {
                fixed (uint* ids = _allQueries)
                {
                    _api.GenQueries(_allQueries.Length, ids);
                }
                _api.CheckError("Create GPU timestamp queries");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        protected override void WriteTimestamp(int index)
        {
            ObjectDisposedException.ThrowIf(_owner.IsDisposed || _disposed, this);
            if (index == 0)
            {
                PollCompletedSlots();
                int chosen = FindIdleSlot();
                _activeSlot = chosen;
                if (chosen < 0)
                {
                    return;
                }
                _nextSlot = (chosen + 1) % QueryRingSize;
            }
            else if (_activeSlot < 0)
            {
                return;
            }

            uint queryId = _allQueries[_activeSlot * TimestampCount + index];
            _api.QueryCounter(queryId, GlDispatchTable.GL_TIMESTAMP);
            if (index == TimestampCount - 1)
            {
                _slotPending[_activeSlot] = true;
                _pendingOrder.Enqueue(_activeSlot);
                _activeSlot = -1;
            }
        }

        private int FindIdleSlot()
        {
            for (int offset = 0; offset < QueryRingSize; offset++)
            {
                int candidate = (_nextSlot + offset) % QueryRingSize;
                if (!_slotPending[candidate])
                {
                    return candidate;
                }
            }
            return -1;
        }

        private void PollCompletedSlots()
        {
            if (_owner.IsDisposed || _disposed)
            {
                return;
            }
            Span<ulong> raw = stackalloc ulong[TimestampCount];
            Span<double> sample = stackalloc double[TimestampCount];
            while (_pendingOrder.Count > 0)
            {
                int slotIndex = _pendingOrder.Peek();
                int baseOffset = slotIndex * TimestampCount;
                bool allAvailable = true;
                for (int i = 0; i < TimestampCount; i++)
                {
                    ulong available = 0;
                    _api.GetQueryObjectui64v(_allQueries[baseOffset + i], GlDispatchTable.GL_QUERY_RESULT_AVAILABLE, &available);
                    if (available == 0)
                    {
                        allAvailable = false;
                        break;
                    }
                }
                if (!allAvailable)
                {
                    break;
                }

                for (int i = 0; i < TimestampCount; i++)
                {
                    ulong value = 0;
                    _api.GetQueryObjectui64v(_allQueries[baseOffset + i], GlDispatchTable.GL_QUERY_RESULT, &value);
                    raw[i] = value;
                }

                _pendingOrder.Dequeue();
                _slotPending[slotIndex] = false;

                ulong first = raw[0];
                sample[0] = 0d;
                bool valid = true;
                for (int i = 1; i < TimestampCount; i++)
                {
                    if (raw[i] < first)
                    {
                        valid = false;
                        break;
                    }
                    double ms = unchecked(raw[i] - first) / 1_000_000.0;
                    if (!double.IsFinite(ms) || ms < sample[i - 1])
                    {
                        valid = false;
                        break;
                    }
                    sample[i] = ms;
                }
                if (valid)
                {
                    sample.CopyTo(_lastCompletedTimes);
                HasFreshTimestamps = true;
                }
            }
        }

        protected override void ReadTimestamps(Span<double> milliseconds)
        {
            ObjectDisposedException.ThrowIf(_owner.IsDisposed || _disposed, this);
            PollCompletedSlots();
            _lastCompletedTimes.AsSpan().CopyTo(milliseconds);
        }

        public override void Cancel()
        {
            _activeSlot = -1;
        }

        public override void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _activeSlot = -1;
            _pendingOrder.Clear();
            Array.Clear(_slotPending);
            if (!_owner.IsDisposed && _api.DeleteQueries != null)
            {
                fixed (uint* ids = _allQueries)
                {
                    _api.DeleteQueries(_allQueries.Length, ids);
                }
            }
            Array.Clear(_allQueries);
        }
    }
}
