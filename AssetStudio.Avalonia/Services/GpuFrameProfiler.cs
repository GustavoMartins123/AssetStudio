using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct GpuQueueTiming(
    string Queue, Guid Generation, ulong Frame, ulong Submission, ulong Frequency,
    ulong StartTick, ulong EndTick, ulong? CalibratedGpuTick, ulong? CalibratedCpuQpc,
    long CpuFrequency, int CalibrationResult);

// GPU intervals and CPU waits overlap. Adding them would count the same work twice.
internal readonly record struct GpuFrameMetrics(
    double DrawMilliseconds,
    double PostProcessingMilliseconds,
    double OutputMilliseconds,
    double TransferMilliseconds,
    double WaitMilliseconds,
    double? CpuCopyMilliseconds,
    double? SynchronousReadMilliseconds,
    int ReadbackBytes,
    long UploadBytes)
{
    // Submission counters remain useful even if the GPU has not returned a new interval.
    [JsonInclude] internal bool HasFreshTimestamps { get; init; } = true;
    [JsonInclude] internal GpuQueueTiming? QueueTiming { get; init; }
    [JsonInclude] internal ulong SourceFrameId { get; init; }
    [JsonInclude] internal ulong SourceSubmission { get; init; }
    [JsonInclude] internal bool IncludesTransfer { get; init; } = true;
}

internal abstract class GpuFrameProfiler(IShaderPreviewDevice device) : IDisposable
{
    private int _next;
    private int _bytes;
    private long _uploadBytes;
    private bool _active;
    private bool _hasTransfer;
    private ulong _activeFrameId;
    private readonly List<GpuFrameMetrics> _completedSamples = [];
    private GpuFrameMetrics? _latestFreshSample;

    protected bool HasFreshTimestamps { get; set; }
    protected GpuQueueTiming? QueueTiming { get; set; }
    protected ulong ActiveFrameId => _activeFrameId;
    public bool IsFinalCopy => _active && _next == 3;
    public bool NeedsOutputEnd => _active && _next == 3;
    public bool PerFrameCalibration { get; set; }
    public bool RetainCompletedSamples { get; set; }
    public double WaitMilliseconds { get; set; }
    public double CpuCopyMilliseconds { get; set; }
    public double? SynchronousReadMilliseconds { get; set; }
    public double LastRecordedWaitMilliseconds { get; private set; }
    public double LastRecordedCpuCopyMilliseconds { get; private set; }
    public double LastRecordedSynchronousReadMilliseconds { get; private set; }

    public static GpuFrameProfiler Create(IShaderPreviewDevice device) => device switch
    {
        D3D11PreviewDevice dx => dx.CreateFrameProfiler(),
        D3D12PreviewDevice dx12 => dx12.CreateFrameProfiler(),
        OpenGlPreviewDevice gl => gl.CreateFrameProfiler(),
        VulkanPreviewDevice vk => new VulkanFrameProfiler(vk),
        _ => throw new NotSupportedException($"GPU timers are unavailable on {device.BackendName}.")
    };

    private void Attach(GpuFrameProfiler? profiler)
    {
        switch (device)
        {
            case D3D11PreviewDevice dx: dx.ActiveProfiler = profiler; break;
            case D3D12PreviewDevice dx12: dx12.ActiveProfiler = profiler; break;
            case OpenGlPreviewDevice gl: gl.ActiveProfiler = profiler; break;
            case VulkanPreviewDevice vk: vk.ActiveProfiler = profiler; break;
            default: throw new NotSupportedException(device.BackendName);
        }
    }

    public GpuFrameProfiler Begin() => Begin(0);

    public GpuFrameProfiler Begin(ulong frameId)
    {
        if (_active) throw new InvalidOperationException("A GPU measurement is already active.");
        _next = _bytes = 0;
        _uploadBytes = 0;
        _hasTransfer = false;
        _activeFrameId = frameId;
        _latestFreshSample = null;
        WaitMilliseconds = CpuCopyMilliseconds = 0;
        LastRecordedWaitMilliseconds = LastRecordedCpuCopyMilliseconds = LastRecordedSynchronousReadMilliseconds = 0;
        SynchronousReadMilliseconds = null;
        QueueTiming = null;
        HasFreshTimestamps = device is not (D3D11PreviewDevice or D3D12PreviewDevice or VulkanPreviewDevice or OpenGlPreviewDevice);
        _active = true;
        Attach(this);
        return this;
    }

    public void SetFrameId(ulong frameId)
    {
        if (_active) _activeFrameId = frameId;
    }

    public void BeginDraw() => Mark(0);
    // Count the payload submitted by the renderer, excluding driver padding and GPU-only copies.
    public void RecordUpload(int bytes)
    {
        if (_active) _uploadBytes += bytes;
    }
    public void BeginPostProcessing() => Mark(1);
    public void BeginOutput() => Mark(2);
    public void BeginTransfer(int bytes)
    {
        if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        _bytes = bytes;
        Mark(3);
    }
    public void EndTransfer()
    {
        _hasTransfer = true;
        Mark(4);
    }

    public void EndOutputWithoutTransfer()
    {
        if (!_active || _next != 3) throw new InvalidOperationException("Unexpected GPU timestamp order.");
        _hasTransfer = false;
        _bytes = 0;
        EndFrameWithoutTransfer();
        _next = 5;
    }

    private void Mark(int index)
    {
        if (!_active || _next != index) throw new InvalidOperationException("Unexpected GPU timestamp order.");
        WriteTimestamp(index);
        _next++;
    }

    public GpuFrameMetrics Complete()
    {
        if (!_active || _next != 5) throw new InvalidOperationException("The GPU frame measurement was not completed.");
        double waitMs = WaitMilliseconds;
        double cpuCopyMs = CpuCopyMilliseconds;
        double? syncReadMs = SynchronousReadMilliseconds;
        LastRecordedWaitMilliseconds = waitMs;
        LastRecordedCpuCopyMilliseconds = syncReadMs.HasValue ? 0.0 : cpuCopyMs;
        LastRecordedSynchronousReadMilliseconds = syncReadMs ?? 0.0;
        CaptureFrameMetadata(_activeFrameId, _bytes, _uploadBytes, waitMs, syncReadMs.HasValue ? null : cpuCopyMs, syncReadMs, _hasTransfer);

        Span<double> times = stackalloc double[5];
        ReadTimestamps(times);
        for (int i = 0; i < times.Length; ++i)
        {
            if (!double.IsFinite(times[i]) || (i > 0 && times[i] < times[i - 1]))
                throw new InvalidOperationException("Invalid GPU timestamp sequence.");
        }
        Attach(null);
        _active = false;

        if (_latestFreshSample is { } fresh)
        {
            _latestFreshSample = null;
            return fresh;
        }
        return new(times[1] - times[0], times[2] - times[1], times[3] - times[2], times[4] - times[3],
            waitMs, syncReadMs.HasValue ? null : cpuCopyMs, syncReadMs, _bytes, _uploadBytes)
        {
            HasFreshTimestamps = HasFreshTimestamps,
            QueueTiming = QueueTiming,
            SourceFrameId = HasFreshTimestamps ? _activeFrameId : 0,
            SourceSubmission = QueueTiming?.Submission ?? 0,
            IncludesTransfer = _hasTransfer
        };
    }

    public void Abort()
    {
        if (!_active) return;
        Attach(null);
        _active = false;
        Cancel();
    }

    public int DrainCompletedSamples(List<GpuFrameMetrics> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int count = _completedSamples.Count;
        if (count == 0) return 0;
        destination.AddRange(_completedSamples);
        _completedSamples.Clear();
        return count;
    }

    public void ClearCompletedSamples() => _completedSamples.Clear();

    public void DrainPending(List<GpuFrameMetrics>? destination = null)
    {
        DrainPendingSlots();
        if (destination != null)
        {
            DrainCompletedSamples(destination);
        }
    }

    protected void RecordCompletedSample(GpuFrameMetrics sample)
    {
        _latestFreshSample = sample;
        if (RetainCompletedSamples)
        {
            _completedSamples.Add(sample);
        }
    }

    protected virtual void EndFrameWithoutTransfer()
    {
        WriteTimestamp(3);
        WriteTimestamp(4);
    }

    protected virtual void CaptureFrameMetadata(
        ulong frameId, int readbackBytes, long uploadBytes,
        double waitMilliseconds, double? cpuCopyMilliseconds,
        double? synchronousReadMilliseconds, bool includesTransfer)
    {
    }

    protected virtual void DrainPendingSlots() { }

    protected abstract void WriteTimestamp(int index);
    protected abstract void ReadTimestamps(Span<double> milliseconds);
    public virtual void Cancel() { }
    public abstract void Dispose();
}
