using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    internal GpuFrameProfiler? ActiveProfiler { get; set; }
    internal GpuFrameProfiler CreateFrameProfiler() => new D3D11FrameProfiler(this);

    private sealed class D3D11FrameProfiler : GpuFrameProfiler
    {
        private const uint Timestamp = 2, TimestampDisjoint = 3;
        private const uint AsyncGetDataDoNotFlush = 1u;
        private const int TimestampCount = 5;
        private const int InitialRingSize = 4;

        private readonly D3D11PreviewDevice _owner;
        private readonly nint _immediate;
        private readonly nint _ownerDevice;
        private readonly Guid _generation = Guid.NewGuid();
        private readonly List<QuerySlot> _slots = new(InitialRingSize);
        private readonly Queue<int> _pendingOrder = new(InitialRingSize);
        private readonly double[] _lastCompletedTimes = new double[TimestampCount];
        private ulong _nextSubmission;
        private int _nextSlot;
        private int _activeSlot = -1;
        private int _lastEnqueuedSlot = -1;
        private bool _disposed;

        [StructLayout(LayoutKind.Sequential)]
        private struct ClockData
        {
            public ulong Frequency;
            public int Disjoint;
        }

        private sealed class QuerySlot
        {
            public nint Disjoint;
            public readonly nint[] Timestamps = new nint[TimestampCount];
            public readonly ulong[] Values = new ulong[TimestampCount];
            public readonly bool[] HasValue = new bool[TimestampCount];
            public ClockData Clock;
            public ulong FrameId;
            public ulong Submission;
            public int ReadbackBytes;
            public long UploadBytes;
            public double WaitMilliseconds;
            public double? CpuCopyMilliseconds;
            public double? SynchronousReadMilliseconds;
            public bool IncludesTransfer = true;
            public bool HasClock;
            public bool Pending;
            public bool Open;

            public void ResetReadState()
            {
                HasClock = false;
                Array.Clear(HasValue);
            }
        }

        internal D3D11FrameProfiler(D3D11PreviewDevice device) : base(device)
        {
            ObjectDisposedException.ThrowIf(device._disposed, device);
            _owner = device;
            _immediate = device._context;
            _ownerDevice = device._device;
            try
            {
                for (int s = 0; s < InitialRingSize; s++)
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
            var slot = new QuerySlot
            {
                Disjoint = CreateQuery(_owner, TimestampDisjoint)
            };
            try
            {
                for (int i = 0; i < TimestampCount; i++)
                {
                    slot.Timestamps[i] = CreateQuery(_owner, Timestamp);
                }
                return slot;
            }
            catch
            {
                if (!_owner._disposed)
                {
                    _owner._lifetime.ReleaseTracked(slot.Disjoint);
                    for (int i = 0; i < slot.Timestamps.Length; i++)
                    {
                        if (slot.Timestamps[i] != 0) _owner._lifetime.ReleaseTracked(slot.Timestamps[i]);
                    }
                }
                throw;
            }
        }

        private static nint CreateQuery(D3D11PreviewDevice device, uint type)
        {
            uint* desc = stackalloc uint[2] { type, 0 };
            nint query = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Slot(device._device, 24))(
                device._device, desc, &query);
            return device.Keep(hr, query, "create a GPU timer");
        }

        private void EndQuery(nint query)
        {
            if (_owner._disposed || _disposed || query == 0)
            {
                return;
            }
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_immediate, 28))(_immediate, query);
        }

        private int AcquireIdleSlot()
        {
            int count = _slots.Count;
            for (int offset = 0; offset < count; offset++)
            {
                int candidate = (_nextSlot + offset) % count;
                if (!_slots[candidate].Pending && !_slots[candidate].Open)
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
            ObjectDisposedException.ThrowIf(_owner._disposed || _disposed, this);
            if (index == 0)
            {
                PollCompletedSlots(waitForResults: false);
                int chosen = AcquireIdleSlot();
                _activeSlot = chosen;
                _lastEnqueuedSlot = -1;
                var startSlot = _slots[chosen];
                startSlot.ResetReadState();
                startSlot.FrameId = ActiveFrameId;
                startSlot.Submission = 0;
                startSlot.IncludesTransfer = true;
                startSlot.ReadbackBytes = 0;
                startSlot.UploadBytes = 0;
                startSlot.WaitMilliseconds = 0;
                startSlot.CpuCopyMilliseconds = null;
                startSlot.SynchronousReadMilliseconds = null;
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_immediate, 27))(_immediate, startSlot.Disjoint);
                startSlot.Open = true;
                EndQuery(startSlot.Timestamps[0]);
                return;
            }

            if (_activeSlot < 0)
            {
                return;
            }
            var slot = _slots[_activeSlot];
            EndQuery(slot.Timestamps[index]);
            if (index == TimestampCount - 1)
            {
                CloseSlot(_activeSlot, slot, includesTransfer: true);
            }
        }

        protected override void EndFrameWithoutTransfer()
        {
            ObjectDisposedException.ThrowIf(_owner._disposed || _disposed, this);
            if (_activeSlot < 0)
            {
                return;
            }
            var slot = _slots[_activeSlot];
            EndQuery(slot.Timestamps[3]);
            CloseSlot(_activeSlot, slot, includesTransfer: false);
        }

        private void CloseSlot(int slotIndex, QuerySlot slot, bool includesTransfer)
        {
            EndQuery(slot.Disjoint);
            slot.Open = false;
            slot.Pending = true;
            slot.IncludesTransfer = includesTransfer;
            slot.Submission = checked(++_nextSubmission);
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

        private bool TryReadQuery<T>(nint query, bool doNotFlush, out T result) where T : unmanaged
        {
            result = default;
            uint flags = doNotFlush ? AsyncGetDataDoNotFlush : 0u;
            fixed (T* ptr = &result)
            {
                int status = ((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)Slot(_immediate, 29))(
                    _immediate, query, ptr, (uint)sizeof(T), flags);
                if (status == 0)
                {
                    return true;
                }
                if (status == 1)
                {
                    return false;
                }
                D3D11Native.Check(status, "read GPU timestamps", _ownerDevice);
                return false;
            }
        }

        private bool ReadQuery<T>(nint query, bool waitForResults, out T result) where T : unmanaged
        {
            if (!waitForResults)
            {
                return TryReadQuery(query, doNotFlush: true, out result);
            }
            SpinWait spin = default;
            while (true)
            {
                if (_owner._disposed || _disposed)
                {
                    result = default;
                    return false;
                }
                if (TryReadQuery(query, doNotFlush: true, out result))
                {
                    return true;
                }
                spin.SpinOnce();
            }
        }

        private void PollCompletedSlots(bool waitForResults)
        {
            if (_owner._disposed || _disposed)
            {
                return;
            }
            Span<double> sample = stackalloc double[TimestampCount];
            while (_pendingOrder.Count > 0)
            {
                int slotIndex = _pendingOrder.Peek();
                var slot = _slots[slotIndex];
                if (!slot.HasClock)
                {
                    if (!ReadQuery(slot.Disjoint, waitForResults, out slot.Clock))
                    {
                        break;
                    }
                    slot.HasClock = true;
                }

                int queryCount = slot.IncludesTransfer ? TimestampCount : 4;
                bool allReady = true;
                for (int i = 0; i < queryCount; i++)
                {
                    if (!slot.HasValue[i])
                    {
                        if (!ReadQuery(slot.Timestamps[i], waitForResults, out slot.Values[i]))
                        {
                            allReady = false;
                            break;
                        }
                        slot.HasValue[i] = true;
                    }
                }
                if (!allReady)
                {
                    break;
                }

                _pendingOrder.Dequeue();
                slot.Pending = false;
                if (slot.Clock.Disjoint != 0 || slot.Clock.Frequency == 0)
                {
                    continue;
                }
                ulong first = slot.Values[0];
                double invFreqMs = 1000d / slot.Clock.Frequency;
                sample[0] = 0d;
                bool valid = true;
                for (int i = 1; i < queryCount; i++)
                {
                    if (slot.Values[i] < first)
                    {
                        valid = false;
                        break;
                    }
                    double ms = unchecked(slot.Values[i] - first) * invFreqMs;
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
                var timing = new GpuQueueTiming("DIRECT", _generation, slot.FrameId, slot.Submission,
                    slot.Clock.Frequency, first, slot.Values[queryCount - 1], null, null, Stopwatch.Frequency, -1);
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
            ObjectDisposedException.ThrowIf(_owner._disposed || _disposed, this);
            PollCompletedSlots(waitForResults: false);
            if (HasFreshTimestamps) _lastCompletedTimes.AsSpan().CopyTo(milliseconds);
            else milliseconds[..TimestampCount].Clear();
        }

        protected override void DrainPendingSlots()
        {
            if (_owner._disposed || _disposed || _pendingOrder.Count == 0)
            {
                return;
            }
            _owner.Flush();
            PollCompletedSlots(waitForResults: true);
        }

        public override void Cancel()
        {
            _lastEnqueuedSlot = -1;
            if (_activeSlot >= 0)
            {
                var slot = _slots[_activeSlot];
                if (slot.Open && !_owner._disposed && !_disposed)
                {
                    EndQuery(slot.Disjoint);
                }
                slot.Open = false;
                slot.Pending = false;
                slot.ResetReadState();
                _activeSlot = -1;
            }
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
                if (slot == null)
                {
                    continue;
                }
                if (!_owner._disposed)
                {
                    _owner._lifetime.ReleaseTracked(slot.Disjoint);
                    for (int i = 0; i < slot.Timestamps.Length; i++)
                    {
                        _owner._lifetime.ReleaseTracked(slot.Timestamps[i]);
                    }
                }
                slot.Disjoint = 0;
                Array.Clear(slot.Timestamps);
                slot.Open = false;
                slot.Pending = false;
            }
            _slots.Clear();
        }
    }
}
