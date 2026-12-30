using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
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
        private const int QueryRingSize = 4;

        private readonly D3D11PreviewDevice _owner;
        private readonly nint _immediate;
        private readonly nint _ownerDevice;
        private readonly QuerySlot[] _slots = new QuerySlot[QueryRingSize];
        private readonly Queue<int> _pendingOrder = new(QueryRingSize);
        private readonly double[] _lastCompletedTimes = new double[TimestampCount];
        private int _nextSlot;
        private int _activeSlot = -1;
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
                for (int s = 0; s < _slots.Length; s++)
                {
                    var slot = new QuerySlot
                    {
                        Disjoint = CreateQuery(device, TimestampDisjoint)
                    };
                    for (int i = 0; i < TimestampCount; i++)
                    {
                        slot.Timestamps[i] = CreateQuery(device, Timestamp);
                    }
                    _slots[s] = slot;
                }
            }
            catch
            {
                Dispose();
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

        protected override void WriteTimestamp(int index)
        {
            ObjectDisposedException.ThrowIf(_owner._disposed || _disposed, this);
            if (index == 0)
            {
                PollCompletedSlots();
                int chosen = FindIdleSlot();
                _activeSlot = chosen;
                if (chosen < 0)
                {
                    return;
                }
                _nextSlot = (chosen + 1) % _slots.Length;
                var startSlot = _slots[chosen];
                startSlot.ResetReadState();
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
                EndQuery(slot.Disjoint);
                slot.Open = false;
                slot.Pending = true;
                _pendingOrder.Enqueue(_activeSlot);
                _activeSlot = -1;
            }
        }

        private int FindIdleSlot()
        {
            for (int offset = 0; offset < _slots.Length; offset++)
            {
                int candidate = (_nextSlot + offset) % _slots.Length;
                if (!_slots[candidate].Pending && !_slots[candidate].Open)
                {
                    return candidate;
                }
            }
            return -1;
        }

        private bool TryReadQueryNoFlush<T>(nint query, out T result) where T : unmanaged
        {
            result = default;
            fixed (T* ptr = &result)
            {
                int status = ((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)Slot(_immediate, 29))(
                    _immediate, query, ptr, (uint)sizeof(T), AsyncGetDataDoNotFlush);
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

        private void PollCompletedSlots()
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
                    if (!TryReadQueryNoFlush(slot.Disjoint, out slot.Clock))
                    {
                        break;
                    }
                    slot.HasClock = true;
                }

                bool allReady = true;
                for (int i = 0; i < TimestampCount; i++)
                {
                    if (!slot.HasValue[i])
                    {
                        if (!TryReadQueryNoFlush(slot.Timestamps[i], out slot.Values[i]))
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
                for (int i = 1; i < TimestampCount; i++)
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
                if (valid)
                {
                    sample.CopyTo(_lastCompletedTimes);
                    HasFreshTimestamps = true;
                }
            }
        }

        protected override void ReadTimestamps(Span<double> milliseconds)
        {
            ObjectDisposedException.ThrowIf(_owner._disposed || _disposed, this);
            PollCompletedSlots();
            _lastCompletedTimes.AsSpan().CopyTo(milliseconds);
        }

        public override void Cancel()
        {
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
            if (!_owner._disposed)
            {
                Cancel();
            }
            _disposed = true;
            _activeSlot = -1;
            _pendingOrder.Clear();
            for (int s = 0; s < _slots.Length; s++)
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
                _slots[s] = null!;
            }
        }
    }
}
