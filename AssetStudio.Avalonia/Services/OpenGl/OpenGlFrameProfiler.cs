using System;
using static AssetStudio.Avalonia.Services.OpenGl.OpenGlReadback;
using System.Diagnostics;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe partial class OpenGlPreviewDevice
{
    internal GpuFrameProfiler? ActiveProfiler { get => _resources.Profiler; set => _resources.Profiler = value; }
    internal GpuFrameProfiler CreateFrameProfiler() => new OpenGlFrameProfiler(this);

    private sealed class OpenGlFrameProfiler : GpuFrameProfiler
    {
        private const uint Timestamp = 0x8E28, QueryResult = 0x8866;
        private readonly GlDispatchTable _api;
        private const int BeforeFence = 5;
        private readonly uint[] _queries = new uint[6];

        public OpenGlFrameProfiler(OpenGlPreviewDevice device) : base(device)
        {
            _api = device._gl;
            if (_api.GenQueries == null || _api.DeleteQueries == null || _api.QueryCounter == null ||
                _api.GetQueryObjectui64v == null)
                throw new NotSupportedException("OpenGL timestamp queries are unavailable.");
            try
            {
                fixed (uint* ids = _queries) _api.GenQueries(_queries.Length, ids);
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
            if (index == 3)
            {
                // Direct glReadPixels includes any outstanding drawing. Isolate it only when profiling.
                _api.QueryCounter(_queries[BeforeFence], Timestamp);
                nint fence = _api.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
                if (fence == 0) throw new InvalidOperationException("OpenGL could not create a readback fence.");
                try
                {
                    long start = Stopwatch.GetTimestamp();
                    uint status = _api.ClientWaitSync(fence, GL_SYNC_FLUSH_COMMANDS_BIT, 5_000_000_000);
                    WaitMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (status == GL_TIMEOUT_EXPIRED) throw new TimeoutException("OpenGL readback fence timed out.");
                    if (status != GL_ALREADY_SIGNALED && status != GL_CONDITION_SATISFIED)
                        throw new InvalidOperationException("OpenGL readback fence failed.");
                }
                finally
                {
                    _api.DeleteSync(fence);
                }
            }
            _api.QueryCounter(_queries[index], Timestamp);
        }

        protected override void ReadTimestamps(Span<double> milliseconds)
        {
            Span<ulong> times = stackalloc ulong[_queries.Length];
            for (int i = 0; i < _queries.Length; i++)
            {
                ulong value = 0;
                _api.GetQueryObjectui64v(_queries[i], QueryResult, &value);
                times[i] = value;
            }
            _api.CheckError("Read GPU timestamps");
            for (int i = 0; i < 3; i++)
                milliseconds[i] = checked(times[i] - times[0]) / 1_000_000.0;
            // Exclude the idle interval between fence completion and the next CPU submission.
            milliseconds[3] = checked(times[BeforeFence] - times[0]) / 1_000_000.0;
            milliseconds[4] = milliseconds[3] + checked(times[4] - times[3]) / 1_000_000.0;
        }

        public override void Dispose()
        {
            fixed (uint* ids = _queries) _api.DeleteQueries(_queries.Length, ids);
        }
    }
}
