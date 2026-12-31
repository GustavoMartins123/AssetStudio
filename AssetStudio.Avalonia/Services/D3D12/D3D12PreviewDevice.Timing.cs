using System;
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
        private readonly D3D12PreviewDevice _owner;
        private nint _heap, _results;
        private ulong _frame, _submission;
        private ulong _gpuTick, _cpuQpc;
        private int _calibration;

        internal DirectFrameProfiler(D3D12PreviewDevice owner) : base(owner)
        {
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            if (owner.Hardware.TimestampFrequency == 0)
                throw new NotSupportedException("The DIRECT queue did not report a timestamp frequency.");
            _owner = owner;
            Guid iid = new("0d9658ae-ed45-469e-a61d-970ec583cab4");
            int* desc = stackalloc int[] { TimestampHeap, QueryCount, 0 };
            nint heap = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, int*, Guid*, nint*, int>)V(owner._device)[39])
                (owner._device, desc, &iid, &heap), "CreateQueryHeap(DIRECT)");
            try
            {
                Name(heap, "AssetStudio DIRECT timestamps");
                _results = owner.Committed(BufferDesc(ResultBytes), 3, CopyDestination);
                _heap = heap;
            }
            catch
            {
                Release(heap);
                throw;
            }
        }

        protected override void WriteTimestamp(int index)
        {
            ObjectDisposedException.ThrowIf(_heap == 0, this);
            nint commands = _owner.List;
            if (index == 0)
            {
                _frame = checked(++_owner._timedFrame);
                _submission = 0;
                nint queue = _owner._queue;
                ulong gpu = 0, cpu = 0;
                _calibration = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)V(queue)[17])(queue, &gpu, &cpu);
                _gpuTick = gpu;
                _cpuQpc = cpu;
            }
            ((delegate* unmanaged[Stdcall]<nint, nint, int, int, void>)V(commands)[53])
                (commands, _heap, TimestampQuery, index);
            if (index == QueryCount - 1)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, int, int, int, nint, ulong, void>)V(commands)[54])
                    (commands, _heap, TimestampQuery, 0, QueryCount, _results, 0);
                _submission = checked(_owner.LastSubmission + 1);
            }
        }

        protected override void ReadTimestamps(Span<double> milliseconds)
        {
            ObjectDisposedException.ThrowIf(_heap == 0 || _owner._disposed, this);
            if (_submission == 0 || _owner.LastSubmission < _submission || _owner.CompletedValue() < _submission)
            {
                milliseconds.Clear();
                return;
            }
            var data = (ulong*)Map(_results, ResultBytes);
            try
            {
                ulong frequency = _owner.Hardware.TimestampFrequency;
                for (int i = 0; i < QueryCount; i++)
                {
                    if (i > 0 && data[i] < data[i - 1])
                        throw new InvalidOperationException($"Non-monotonic DIRECT timestamps at submission {_submission}.");
                    milliseconds[i] = (data[i] - data[0]) * 1000d / frequency;
                }
                QueueTiming = new("DIRECT", _owner.Generation, _frame, _submission, frequency,
                    data[0], data[QueryCount - 1], _calibration >= 0 ? _gpuTick : null,
                    _calibration >= 0 ? _cpuQpc : null, Stopwatch.Frequency, _calibration);
                HasFreshTimestamps = true;
            }
            finally { UnmapRead(_results); }
        }

        public override void Dispose()
        {
            if (_heap == 0) return;
            Abort();
            _owner.Retire(_heap);
            _owner.Retire(_results);
            _heap = _results = 0;
        }
    }
}
