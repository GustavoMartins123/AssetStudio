using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe partial class OpenGlPreviewDevice
{
    internal GpuFrameProfiler? ActiveProfiler { get => _resources.Profiler; set => _resources.Profiler = value; }
    internal GpuFrameProfiler CreateFrameProfiler() => new OpenGlFrameProfiler(this);

    private sealed class OpenGlFrameProfiler : GpuFrameProfiler
    {
        private const int TimestampCount = 5;
        private const int InitialRingSize = 4;

        private sealed class QuerySlot
        {
            public readonly uint[] Queries = new uint[TimestampCount];
            public ulong FrameId;
            public ulong Submission;
            public int ReadbackBytes;
            public long UploadBytes;
            public double WaitMilliseconds;
            public double? CpuCopyMilliseconds;
            public double? SynchronousReadMilliseconds;
            public bool IncludesTransfer = true;
            public bool Pending;
        }

        private readonly OpenGlPreviewDevice _owner;
        private readonly GlDispatchTable _api;
        private readonly Guid _generation = Guid.NewGuid();
        private readonly List<QuerySlot> _slots = new(InitialRingSize);
        private readonly Queue<int> _pendingOrder = new(InitialRingSize);
        private readonly double[] _lastCompletedTimes = new double[TimestampCount];
        private ulong _nextSubmission;
        private int _nextSlot;
        private int _activeSlot = -1;
        private int _lastEnqueuedSlot = -1;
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
                for (int i = 0; i < InitialRingSize; i++)
                {
                    _slots.Add(AllocateSlot());
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private QuerySlot AllocateSlot()
        {
            var slot = new QuerySlot();
            fixed (uint* ids = slot.Queries)
            {
                _api.GenQueries(TimestampCount, ids);
            }
            _api.CheckError("Create GPU timestamp queries");
            return slot;
        }

        private int AcquireIdleSlot()
        {
            int count = _slots.Count;
            for (int offset = 0; offset < count; offset++)
            {
                int candidate = (_nextSlot + offset) % count;
                if (!_slots[candidate].Pending)
                {
                    _nextSlot = (candidate + 1) % count;
                    return candidate;
                }
            }
            int added = count;
            _slots.Add(AllocateSlot());
            _nextSlot = (added + 1) % _slots.Count;
            return added;
        }

        protected override void WriteTimestamp(int index)
        {
            ObjectDisposedException.ThrowIf(_owner.IsDisposed || _disposed, this);
            if (index == 0)
            {
                PollCompletedSlots(waitForResults: false);
                int chosen = AcquireIdleSlot();
                var startSlot = _slots[chosen];
                startSlot.FrameId = ActiveFrameId;
                startSlot.Submission = 0;
                startSlot.IncludesTransfer = true;
                startSlot.ReadbackBytes = 0;
                startSlot.UploadBytes = 0;
                startSlot.WaitMilliseconds = 0;
                startSlot.CpuCopyMilliseconds = null;
                startSlot.SynchronousReadMilliseconds = null;
                _activeSlot = chosen;
                _lastEnqueuedSlot = -1;
            }
            else if (_activeSlot < 0)
            {
                return;
            }

            var slot = _slots[_activeSlot];
            _api.QueryCounter(slot.Queries[index], GlDispatchTable.GL_TIMESTAMP);
            if (index == TimestampCount - 1)
            {
                CloseSlot(_activeSlot, slot, includesTransfer: true);
            }
        }

        protected override void EndFrameWithoutTransfer()
        {
            ObjectDisposedException.ThrowIf(_owner.IsDisposed || _disposed, this);
            if (_activeSlot < 0)
            {
                return;
            }
            var slot = _slots[_activeSlot];
            _api.QueryCounter(slot.Queries[3], GlDispatchTable.GL_TIMESTAMP);
            CloseSlot(_activeSlot, slot, includesTransfer: false);
        }

        private void CloseSlot(int slotIndex, QuerySlot slot, bool includesTransfer)
        {
            slot.IncludesTransfer = includesTransfer;
            slot.Submission = checked(++_nextSubmission);
            slot.Pending = true;
            _pendingOrder.Enqueue(slotIndex);
            _lastEnqueuedSlot = slotIndex;
            _activeSlot = -1;
        }

        protected override void CaptureFrameMetadata(
            ulong frameId, int readbackBytes, long uploadBytes,
            double waitMilliseconds, double? cpuCopyMilliseconds,
            double? synchronousReadMilliseconds, bool includesTransfer)
        {
            if (_lastEnqueuedSlot < 0 || _lastEnqueuedSlot >= _slots.Count) return;
            var slot = _slots[_lastEnqueuedSlot];
            slot.FrameId = frameId;
            slot.ReadbackBytes = readbackBytes;
            slot.UploadBytes = uploadBytes;
            slot.WaitMilliseconds = waitMilliseconds;
            slot.CpuCopyMilliseconds = cpuCopyMilliseconds;
            slot.SynchronousReadMilliseconds = synchronousReadMilliseconds;
            slot.IncludesTransfer = includesTransfer;
            _lastEnqueuedSlot = -1;
        }

        private void PollCompletedSlots(bool waitForResults)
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
                var slot = _slots[slotIndex];
                int queryCount = slot.IncludesTransfer ? TimestampCount : 4;
                if (!waitForResults)
                {
                    bool allAvailable = true;
                    for (int i = 0; i < queryCount; i++)
                    {
                        ulong available = 0;
                        _api.GetQueryObjectui64v(slot.Queries[i], GlDispatchTable.GL_QUERY_RESULT_AVAILABLE, &available);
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
                }

                for (int i = 0; i < queryCount; i++)
                {
                    ulong value = 0;
                    _api.GetQueryObjectui64v(slot.Queries[i], GlDispatchTable.GL_QUERY_RESULT, &value);
                    raw[i] = value;
                }

                _pendingOrder.Dequeue();
                slot.Pending = false;

                ulong first = raw[0];
                sample[0] = 0d;
                bool valid = true;
                for (int i = 1; i < queryCount; i++)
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
                if (!valid)
                {
                    continue;
                }
                if (!slot.IncludesTransfer)
                {
                    sample[4] = sample[3];
                }
                var timing = new GpuQueueTiming("GRAPHICS", _generation, slot.FrameId, slot.Submission,
                    1_000_000_000UL, first, raw[queryCount - 1], null, null, Stopwatch.Frequency, -1);
                var metrics = new GpuFrameMetrics(
                    sample[1] - sample[0],
                    sample[2] - sample[1],
                    sample[3] - sample[2],
                    sample[4] - sample[3],
                    slot.WaitMilliseconds,
                    slot.CpuCopyMilliseconds,
                    slot.SynchronousReadMilliseconds,
                    slot.ReadbackBytes,
                    slot.UploadBytes)
                {
                    HasFreshTimestamps = true,
                    QueueTiming = timing,
                    SourceFrameId = slot.FrameId,
                    SourceSubmission = slot.Submission,
                    IncludesTransfer = slot.IncludesTransfer
                };
                sample.CopyTo(_lastCompletedTimes);
                QueueTiming = timing;
                HasFreshTimestamps = true;
                RecordCompletedSample(metrics);
            }
        }

        protected override void ReadTimestamps(Span<double> milliseconds)
        {
            ObjectDisposedException.ThrowIf(_owner.IsDisposed || _disposed, this);
            PollCompletedSlots(waitForResults: false);
            if (HasFreshTimestamps) _lastCompletedTimes.AsSpan().CopyTo(milliseconds);
            else milliseconds[..TimestampCount].Clear();
        }

        protected override void DrainPendingSlots()
        {
            if (_owner.IsDisposed || _disposed || _pendingOrder.Count == 0)
            {
                return;
            }
            if (_api.Flush != null)
            {
                _api.Flush();
            }
            PollCompletedSlots(waitForResults: true);
        }

        public override void Cancel()
        {
            _lastEnqueuedSlot = -1;
            _activeSlot = -1;
        }

        public override void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            Abort();
            _disposed = true;
            _activeSlot = -1;
            _lastEnqueuedSlot = -1;
            _pendingOrder.Clear();
            for (int s = 0; s < _slots.Count; s++)
            {
                var slot = _slots[s];
                slot.Pending = false;
                if (!_owner.IsDisposed && _api.DeleteQueries != null)
                {
                    fixed (uint* ids = slot.Queries)
                    {
                        _api.DeleteQueries(TimestampCount, ids);
                    }
                }
                Array.Clear(slot.Queries);
            }
            _slots.Clear();
        }
    }
}
