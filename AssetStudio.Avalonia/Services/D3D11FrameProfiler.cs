using System;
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
        private readonly nint _immediate;
        private readonly nint _ownerDevice;
        private readonly nint[] _timestamps = new nint[5];
        private nint _disjoint;
        private bool _open;

        [StructLayout(LayoutKind.Sequential)]
        private struct ClockData
        {
            public ulong Frequency;
            public int Disjoint;
        }

        internal D3D11FrameProfiler(D3D11PreviewDevice device) : base(device)
        {
            _immediate = device._context;
            _ownerDevice = device._device;
            try
            {
                _disjoint = CreateQuery(device._device, TimestampDisjoint);
                for (int i = 0; i < _timestamps.Length; i++)
                    _timestamps[i] = CreateQuery(device._device, Timestamp);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static nint CreateQuery(nint device, uint type)
        {
            uint* desc = stackalloc uint[2] { type, 0 };
            nint query = 0;
            D3D11Native.Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Slot(device, 24))(
                device, desc, &query), "create a GPU timer", device);
            return query;
        }

        private void EndQuery(nint query) =>
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_immediate, 28))(_immediate, query);

        protected override void WriteTimestamp(int index)
        {
            if (index == 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_immediate, 27))(_immediate, _disjoint);
                _open = true;
            }
            EndQuery(_timestamps[index]);
            if (index == _timestamps.Length - 1)
            {
                EndQuery(_disjoint);
                _open = false;
            }
        }

        private T ReadQuery<T>(nint query) where T : unmanaged
        {
            long start = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            T result = default;
            while (true)
            {
                int status = ((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)Slot(_immediate, 29))(
                    _immediate, query, &result, (uint)sizeof(T), 0);
                if (status == 0) return result;
                D3D11Native.Check(status, "read GPU timestamps", _ownerDevice);
                if (Stopwatch.GetElapsedTime(start).TotalSeconds > 5)
                    throw new TimeoutException("Direct3D 11 GPU timestamps timed out.");
                spin.SpinOnce();
            }
        }

        protected override void ReadTimestamps(Span<double> milliseconds)
        {
            var clock = ReadQuery<ClockData>(_disjoint);
            if (clock.Disjoint != 0 || clock.Frequency == 0)
                throw new InvalidOperationException("Direct3D 11 GPU clock changed during the frame.");
            ulong first = ReadQuery<ulong>(_timestamps[0]);
            milliseconds[0] = 0;
            for (int i = 1; i < _timestamps.Length; i++)
                milliseconds[i] = checked(ReadQuery<ulong>(_timestamps[i]) - first) * 1000d / clock.Frequency;
        }

        public override void Cancel()
        {
            if (_open) EndQuery(_disjoint);
            _open = false;
        }

        public override void Dispose()
        {
            Cancel();
            Release(_disjoint);
            _disjoint = 0;
            for (int i = 0; i < _timestamps.Length; ++i)
            {
                Release(_timestamps[i]);
                _timestamps[i] = 0;
            }
        }
    }
}
