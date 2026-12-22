using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    internal VulkanContext ProfilingContext => _context;
    internal float TimestampPeriod => _limits.TimestampPeriod;

    internal nint GetTimestampCommandBuffer()
    {
        EndActiveRenderPass();
        return EnsureBatchRecording();
    }
}

internal sealed unsafe class VulkanFrameProfiler : GpuFrameProfiler
{
    private const int TimestampCount = 5;
    private readonly VulkanPreviewDevice _device;
    private readonly VulkanContext _context;
    private readonly ulong _timestampMask;
    private readonly double _millisecondsPerTick;
    private ulong _pool;
    private bool _pending;

    internal VulkanFrameProfiler(VulkanPreviewDevice device) : base(device)
    {
        _device = device;
        _context = device.ProfilingContext;
        uint bits = _context.TimestampValidBits;
        float period = device.TimestampPeriod;
        if (bits is 0 or > 64 || !float.IsFinite(period) || period <= 0)
        {
            throw new NotSupportedException("The Vulkan graphics queue does not support GPU timestamps.");
        }
        _timestampMask = ulong.MaxValue >> (64 - (int)bits);
        _millisecondsPerTick = period / 1_000_000d;

        var info = new VkQueryPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO,
            QueryType = VK_QUERY_TYPE_TIMESTAMP,
            QueryCount = TimestampCount
        };
        ulong pool;
        CheckResult(_context.Api.CreateQueryPool(_context.Device, &info, null, &pool), "vkCreateQueryPool");
        _pool = pool;
    }

    protected override void WriteTimestamp(int index)
    {
        ObjectDisposedException.ThrowIf(_pool == 0, this);
        nint cmd = _device.GetTimestampCommandBuffer();
        if (index == 0)
        {
            _context.Api.CmdResetQueryPool(cmd, _pool, 0, TimestampCount);
            _pending = true;
        }
        _context.Api.CmdWriteTimestamp(cmd, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, _pool, (uint)index);
    }

    protected override void ReadTimestamps(Span<double> milliseconds)
    {
        if (milliseconds.Length < TimestampCount)
        {
            throw new ArgumentException($"Destination span ({milliseconds.Length}) must hold at least {TimestampCount} timestamps.", nameof(milliseconds));
        }
        // ReadPixelsInto has already waited for the fence of the final transfer.
        ulong* ticks = stackalloc ulong[TimestampCount];
        CheckResult(_context.Api.GetQueryPoolResults(_context.Device, _pool, 0, TimestampCount,
            TimestampCount * sizeof(ulong), ticks, sizeof(ulong), VK_QUERY_RESULT_64_BIT), "vkGetQueryPoolResults");
        _pending = false;
        for (int i = 0; i < TimestampCount; i++)
        {
            ulong elapsed = unchecked(ticks[i] - ticks[0]) & _timestampMask;
            milliseconds[i] = elapsed * _millisecondsPerTick;
        }
    }

    public override void Cancel()
    {
        if (!_pending) return;
        if (_device.IsDisposed)
        {
            _pending = false;
            return;
        }
        _device.Flush();
        _pending = false;
    }

    internal void ReleaseBeforeDeviceDispose()
    {
        ulong pool = _pool;
        if (pool == 0) return;
        _pool = 0;
        _pending = false;
        _context.Api.DestroyQueryPool(_context.Device, pool, null);
    }

    public override void Dispose()
    {
        ulong pool = _pool;
        if (pool == 0) return;
        _pool = 0;
        try
        {
            if (!_device.IsDisposed)
            {
                Cancel();
            }
        }
        finally
        {
            _pending = false;
            if (!_device.IsDisposed)
            {
                _context.Api.DestroyQueryPool(_context.Device, pool, null);
            }
        }
    }
}
