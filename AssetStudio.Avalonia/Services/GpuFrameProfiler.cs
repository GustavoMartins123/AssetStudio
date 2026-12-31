using System;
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
}

internal abstract class GpuFrameProfiler(IShaderPreviewDevice device) : IDisposable
{
    private int _next;
    private int _bytes;
    private long _uploadBytes;
    private bool _active;
    protected bool HasFreshTimestamps { get; set; }
    protected GpuQueueTiming? QueueTiming { get; set; }
    public bool IsFinalCopy => _active && _next == 3;
    public double WaitMilliseconds { get; set; }
    public double CpuCopyMilliseconds { get; set; }
    public double? SynchronousReadMilliseconds { get; set; }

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

    public GpuFrameProfiler Begin()
    {
        if (_active) throw new InvalidOperationException("A GPU measurement is already active.");
        _next = _bytes = 0;
        _uploadBytes = 0;
        WaitMilliseconds = CpuCopyMilliseconds = 0;
        SynchronousReadMilliseconds = null;
        QueueTiming = null;
        HasFreshTimestamps = device is not (D3D11PreviewDevice or D3D12PreviewDevice or VulkanPreviewDevice or OpenGlPreviewDevice);
        _active = true;
        Attach(this);
        return this;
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
    public void EndTransfer() => Mark(4);

    private void Mark(int index)
    {
        if (!_active || _next != index) throw new InvalidOperationException("Unexpected GPU timestamp order.");
        WriteTimestamp(index);
        _next++;
    }

    public GpuFrameMetrics Complete()
    {
        if (_next != 5) throw new InvalidOperationException("The final GPU readback was not measured.");
        Span<double> times = stackalloc double[5];
        ReadTimestamps(times);
        for (int i = 0; i < times.Length; ++i)
        {
            if (!double.IsFinite(times[i]) || (i > 0 && times[i] < times[i - 1]))
                throw new InvalidOperationException("Invalid GPU timestamp sequence.");
        }
        Attach(null);
        _active = false;
        return new(times[1] - times[0], times[2] - times[1], times[3] - times[2], times[4] - times[3],
            WaitMilliseconds, SynchronousReadMilliseconds.HasValue ? null : CpuCopyMilliseconds,
            SynchronousReadMilliseconds, _bytes, _uploadBytes)
            { HasFreshTimestamps = HasFreshTimestamps, QueueTiming = QueueTiming };
    }

    public void Abort()
    {
        if (!_active) return;
        Attach(null);
        _active = false;
        Cancel();
    }

    protected abstract void WriteTimestamp(int index);
    protected abstract void ReadTimestamps(Span<double> milliseconds);
    public virtual void Cancel() { }
    public abstract void Dispose();
}
