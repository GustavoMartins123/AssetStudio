using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private ulong _timedFrame;

    internal GpuFrameProfiler CreateFrameProfiler() => new DirectFrameProfiler(this);

    private sealed class DirectFrameProfiler : GpuFrameProfiler
    {
        private const int TimestampHeap = 1;
        private const int TimestampQuery = 2;
        private const int QueryCount = 5;
        private const int ResultBytes = QueryCount * sizeof(ulong);

        private sealed class QueryChunk
        {
            internal nint Heap;
            internal nint Results;
            internal ulong* Mapped;
        }

        private sealed class QuerySlot
        {
            internal required QueryChunk Chunk;
            internal int BaseQuery;
            internal ulong ResultOffsetBytes;
            internal ulong Frame;
            internal ulong FrameId;
            internal ulong Submission;
            internal ulong GpuTick;
            internal ulong CpuQpc;
            internal int Calibration;
            internal int ReadbackBytes;
            internal long UploadBytes;
            internal double WaitMilliseconds;
            internal double? CpuCopyMilliseconds;
            internal double? SynchronousReadMilliseconds;
            internal bool IncludesTransfer;
            internal bool Active;
            internal bool Pending;
            internal bool Discarded;
        }

        private readonly D3D12PreviewDevice _owner;
        private readonly List<QueryChunk> _chunks = [];
        private readonly List<QuerySlot> _slots = [];
        private readonly Queue<int> _pendingOrder = [];
        private readonly double[] _lastCompletedTimes = new double[QueryCount];
        private ulong _calibratedGpuTick;
        private ulong _calibratedCpuQpc;
        private int _calibrationResult;
        private int _nextSlot;
        private int _activeSlot = -1;
        private int _lastEnqueuedSlot = -1;
        private bool _disposed;

        internal DirectFrameProfiler(D3D12PreviewDevice owner) : base(owner)
        {
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            if (owner.Hardware.TimestampFrequency == 0)
                throw new NotSupportedException("The DIRECT queue did not report a timestamp frequency.");
            _owner = owner;
            RefreshCalibration();
            int initialSlots = Math.Max(owner._frames.Length + 2, 8);
            AllocateChunk(initialSlots);
        }

        private void RefreshCalibration()
        {
            nint queue = _owner._queue;
            ulong gpu = 0, cpu = 0;
            _calibrationResult = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)V(queue)[17])(queue, &gpu, &cpu);
            _calibratedGpuTick = gpu;
            _calibratedCpuQpc = cpu;
        }

        private void AllocateChunk(int slotCount)
        {
            Guid iid = new("0d9658ae-ed45-469e-a61d-970ec583cab4");
            int queryTotal = checked(slotCount * QueryCount);
            long byteTotal = checked((long)slotCount * ResultBytes);
            int* desc = stackalloc int[] { TimestampHeap, queryTotal, 0 };
            nint heap = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, int*, Guid*, nint*, int>)V(_owner._device)[39])
                (_owner._device, desc, &iid, &heap), "CreateQueryHeap(DIRECT)");
            nint results = 0;
            ulong* mapped = null;
            try
            {
                Name(heap, "AssetStudio DIRECT timestamp ring");
                results = _owner.Committed(BufferDesc(byteTotal), 3, CopyDestination);
                mapped = (ulong*)Map(results, byteTotal);
                var chunk = new QueryChunk { Heap = heap, Results = results, Mapped = mapped };
                _chunks.Add(chunk);
                for (int i = 0; i < slotCount; i++)
                {
                    _slots.Add(new QuerySlot
                    {
                        Chunk = chunk,
                        BaseQuery = checked(i * QueryCount),
                        ResultOffsetBytes = checked((ulong)i * ResultBytes)
                    });
                }
            }
            catch
            {
                if (mapped != null && results != 0) UnmapRead(results);
                if (results != 0) Release(results);
                Release(heap);
                throw;
            }
        }

        private int AcquireSlot()
        {
            int count = _slots.Count;
            for (int offset = 0; offset < count; offset++)
            {
                int candidate = (_nextSlot + offset) % count;
                var slot = _slots[candidate];
                if (!slot.Pending && !slot.Active)
                {
                    _nextSlot = (candidate + 1) % count;
                    return candidate;
                }
            }
            int firstNew = count;
            AllocateChunk(Math.Max(count, 8));
            _nextSlot = (firstNew + 1) % _slots.Count;
            return firstNew;
        }

        protected override void WriteTimestamp(int index)
        {
            ObjectDisposedException.ThrowIf(_disposed || _owner._disposed, this);
            nint commands = _owner.List;
            if (index == 0)
            {
                PollCompletedSlots();
                if (PerFrameCalibration) RefreshCalibration();
                int slotIndex = AcquireSlot();
                var startSlot = _slots[slotIndex];
                startSlot.Frame = checked(++_owner._timedFrame);
                startSlot.FrameId = ActiveFrameId;
                startSlot.Submission = 0;
                startSlot.GpuTick = _calibratedGpuTick;
                startSlot.CpuQpc = _calibratedCpuQpc;
                startSlot.Calibration = _calibrationResult;
                startSlot.IncludesTransfer = false;
                startSlot.ReadbackBytes = 0;
                startSlot.UploadBytes = 0;
                startSlot.WaitMilliseconds = 0;
                startSlot.CpuCopyMilliseconds = null;
                startSlot.SynchronousReadMilliseconds = null;
                startSlot.Active = true;
                startSlot.Pending = false;
                startSlot.Discarded = false;
                _activeSlot = slotIndex;
                _lastEnqueuedSlot = -1;
            }
            if (_activeSlot < 0) return;
            var slot = _slots[_activeSlot];
            ((delegate* unmanaged[Stdcall]<nint, nint, int, int, void>)V(commands)[53])
                (commands, slot.Chunk.Heap, TimestampQuery, slot.BaseQuery + index);
            if (index == QueryCount - 1)
            {
                FinalizeSlot(commands, _activeSlot, slot, includesTransfer: true, resolvedQueries: QueryCount);
            }
        }

        protected override void EndFrameWithoutTransfer()
        {
            ObjectDisposedException.ThrowIf(_disposed || _owner._disposed, this);
            if (_activeSlot < 0) return;
            nint commands = _owner.List;
            var slot = _slots[_activeSlot];
            ((delegate* unmanaged[Stdcall]<nint, nint, int, int, void>)V(commands)[53])
                (commands, slot.Chunk.Heap, TimestampQuery, slot.BaseQuery + 3);
            FinalizeSlot(commands, _activeSlot, slot, includesTransfer: false, resolvedQueries: 4);
        }

        private void FinalizeSlot(nint commands, int slotIndex, QuerySlot slot, bool includesTransfer, int resolvedQueries)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, int, int, int, nint, ulong, void>)V(commands)[54])
                (commands, slot.Chunk.Heap, TimestampQuery, slot.BaseQuery, resolvedQueries, slot.Chunk.Results, slot.ResultOffsetBytes);
            slot.IncludesTransfer = includesTransfer;
            slot.Submission = checked(_owner.LastSubmission + 1);
            slot.Active = false;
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

        private void PollCompletedSlots()
        {
            if (_disposed || _owner._disposed || _owner._lost || _pendingOrder.Count == 0) return;
            ulong lastSubmitted = _owner.LastSubmission;
            ulong completed = _owner.CompletedValue();
            ulong frequency = _owner.Hardware.TimestampFrequency;
            Span<double> times = stackalloc double[QueryCount];

            while (_pendingOrder.Count > 0)
            {
                int slotIndex = _pendingOrder.Peek();
                var slot = _slots[slotIndex];
                if (slot.Discarded)
                {
                    if (slot.Submission != 0 && (lastSubmitted < slot.Submission || completed < slot.Submission)) break;
                    _pendingOrder.Dequeue();
                    slot.Pending = false;
                    slot.Discarded = false;
                    continue;
                }
                if (slot.Submission == 0 || lastSubmitted < slot.Submission || completed < slot.Submission)
                {
                    break;
                }

                _pendingOrder.Dequeue();
                slot.Pending = false;
                ulong* data = slot.Chunk.Mapped + slot.BaseQuery;
                int queryCount = slot.IncludesTransfer ? QueryCount : 4;
                ulong first = data[0];
                times[0] = 0d;
                for (int i = 1; i < queryCount; i++)
                {
                    if (data[i] < data[i - 1])
                        throw new InvalidOperationException($"Non-monotonic DIRECT timestamps at submission {slot.Submission}.");
                    times[i] = (data[i] - first) * 1000d / frequency;
                }
                if (!slot.IncludesTransfer)
                {
                    times[4] = times[3];
                }

                var timing = new GpuQueueTiming("DIRECT", _owner.Generation, slot.Frame, slot.Submission, frequency,
                    first, data[queryCount - 1], slot.Calibration >= 0 ? slot.GpuTick : null,
                    slot.Calibration >= 0 ? slot.CpuQpc : null, Stopwatch.Frequency, slot.Calibration);
                var metrics = new GpuFrameMetrics(
                    times[1] - times[0],
                    times[2] - times[1],
                    times[3] - times[2],
                    times[4] - times[3],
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
                times.CopyTo(_lastCompletedTimes);
                QueueTiming = timing;
                HasFreshTimestamps = true;
                RecordCompletedSample(metrics);
            }
        }

        protected override void ReadTimestamps(Span<double> milliseconds)
        {
            ObjectDisposedException.ThrowIf(_disposed || _owner._disposed, this);
            PollCompletedSlots();
            if (HasFreshTimestamps) _lastCompletedTimes.AsSpan().CopyTo(milliseconds);
            else milliseconds[..QueryCount].Clear();
        }

        protected override void DrainPendingSlots()
        {
            if (_disposed || _owner._disposed || _owner._lost || _pendingOrder.Count == 0) return;
            ulong lastSubmitted = _owner.LastSubmission;
            ulong target = 0;
            foreach (int slotIndex in _pendingOrder)
            {
                var slot = _slots[slotIndex];
                if (slot.Submission != 0 && slot.Submission <= lastSubmitted && slot.Submission > target)
                {
                    target = slot.Submission;
                }
            }
            if (target != 0)
            {
                _owner.Wait(target, D3D12CpuWaitReason.TimestampProfilerDrain);
            }
            PollCompletedSlots();
        }

        public override void Cancel()
        {
            _lastEnqueuedSlot = -1;
            if (_activeSlot < 0) return;
            var slot = _slots[_activeSlot];
            slot.Active = false;
            bool hasOpenRecording = _owner._recording != null;
            ulong covering = hasOpenRecording ? checked(_owner.LastSubmission + 1) : _owner.LastSubmission;
            if (!hasOpenRecording && !_owner._disposed && !_owner._lost && _owner.CompletedValue() >= covering)
            {
                slot.Pending = false;
                slot.Discarded = false;
            }
            else
            {
                slot.Submission = covering;
                slot.Discarded = true;
                slot.Pending = true;
                _pendingOrder.Enqueue(_activeSlot);
            }
            _activeSlot = -1;
        }

        public override void Dispose()
        {
            if (_disposed) return;
            Abort();
            _disposed = true;
            _activeSlot = -1;
            _lastEnqueuedSlot = -1;
            _pendingOrder.Clear();
            _slots.Clear();
            for (int i = 0; i < _chunks.Count; i++)
            {
                var chunk = _chunks[i];
                if (chunk.Mapped != null && chunk.Results != 0)
                {
                    UnmapRead(chunk.Results);
                }
                _owner.Retire(chunk.Heap);
                _owner.Retire(chunk.Results);
                chunk.Mapped = null;
                chunk.Heap = 0;
                chunk.Results = 0;
            }
            _chunks.Clear();
        }
    }
}
