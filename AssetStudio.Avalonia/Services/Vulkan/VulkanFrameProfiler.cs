using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    internal VulkanContext ProfilingContext => _context;
    internal float TimestampPeriod => _limits.TimestampPeriod;
    internal bool IsInRenderPass => _inRenderPass;

    internal nint GetTimestampCommandBuffer() => EnsureBatchRecording();

    internal void EndRenderPassForLegacyQueryReset() => EndActiveRenderPass();
}

internal sealed unsafe class VulkanFrameProfiler : GpuFrameProfiler
{
    private const int TimestampCount = 5;
    private readonly VulkanPreviewDevice _device;
    private readonly VulkanContext _context;
    private readonly bool _useHostQueryReset;
    private readonly bool _useWriteTimestamp2;
    private readonly ulong _timestampMask;
    private readonly double _millisecondsPerTick;
    private readonly ulong[] _pools = new ulong[VulkanContext.CommandRingSlots];
    private readonly bool[] _slotPending = new bool[VulkanContext.CommandRingSlots];
    private readonly ulong[] _slotBatchSeq = new ulong[VulkanContext.CommandRingSlots];
    private readonly double[] _lastValidMilliseconds = new double[TimestampCount];
    private int _activeSlot = -1;
    private bool _hasLastValid;
    private bool _pending;
    private bool _disposed;

    internal int PoolCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _pools.Length; i++)
            {
                if (_pools[i] != 0) count++;
            }
            return count;
        }
    }

    internal VulkanFrameProfiler(VulkanPreviewDevice device) : base(device)
    {
        _device = device;
        _context = device.ProfilingContext;
        _useHostQueryReset = _context.Capabilities.SupportsHostQueryReset && _context.Api.ResetQueryPool != null;
        _useWriteTimestamp2 = _context.Capabilities.SupportsSynchronization2 && _context.Api.CmdWriteTimestamp2 != null;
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
        try
        {
            for (int i = 0; i < _pools.Length; i++)
            {
                ulong pool;
                CheckResult(_context.Api.CreateQueryPool(_context.Device, &info, null, &pool), "vkCreateQueryPool");
                _pools[i] = pool;
            }
        }
        catch
        {
            ReleasePools();
            throw;
        }
    }

    protected override void WriteTimestamp(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        nint cmd = _device.GetTimestampCommandBuffer();
        if (index == 0)
        {
            int slot = _context.ActiveCommandSlot;
            ulong currentBatchSeq = _device.CurrentBatchSequence;
            if (_slotPending[slot])
            {
                if (_slotBatchSeq[slot] == currentBatchSeq)
                {
                    _device.FlushPendingCommands();
                    cmd = _device.GetTimestampCommandBuffer();
                    slot = _context.ActiveCommandSlot;
                    currentBatchSeq = _device.CurrentBatchSequence;
                }
                if (_slotPending[slot] && _slotBatchSeq[slot] != 0 && _slotBatchSeq[slot] != currentBatchSeq)
                {
                    _context.WaitForBatchSequence(_slotBatchSeq[slot]);
                }
                if (_slotPending[slot])
                {
                    _ = TryReadSlot(slot, _lastValidMilliseconds, out bool readOk);
                    if (readOk)
                    {
                        _hasLastValid = true;
                    }
                }
            }
            if (_useHostQueryReset)
            {
                _context.Api.ResetQueryPool(_context.Device, _pools[slot], 0, TimestampCount);
            }
            else
            {
                if (_device.IsInRenderPass)
                {
                    _device.EndRenderPassForLegacyQueryReset();
                }
                _context.Api.CmdResetQueryPool(cmd, _pools[slot], 0, TimestampCount);
            }
            _activeSlot = slot;
            _slotPending[slot] = true;
            _slotBatchSeq[slot] = currentBatchSeq;
            _pending = true;
        }
        if ((uint)_activeSlot >= (uint)_pools.Length || _pools[_activeSlot] == 0)
        {
            throw new InvalidOperationException("GPU timestamp query pool slot is not active.");
        }
        if (_useWriteTimestamp2)
        {
            ulong stage = index == 0 ? VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT;
            _context.Api.CmdWriteTimestamp2(cmd, stage, _pools[_activeSlot], (uint)index);
        }
        else
        {
            uint stage = index == 0 ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT;
            _context.Api.CmdWriteTimestamp(cmd, stage, _pools[_activeSlot], (uint)index);
        }
    }

    protected override void ReadTimestamps(Span<double> milliseconds)
    {
        if (milliseconds.Length < TimestampCount)
        {
            throw new ArgumentException($"Destination span ({milliseconds.Length}) must hold at least {TimestampCount} timestamps.", nameof(milliseconds));
        }
        if ((uint)_activeSlot < (uint)_pools.Length && _pools[_activeSlot] != 0)
        {
            if (TryReadSlot(_activeSlot, milliseconds, out _))
            {
                milliseconds[..TimestampCount].CopyTo(_lastValidMilliseconds);
                _hasLastValid = true;
                _pending = false;
                return;
            }
        }

        // Poll older slots non-blockingly so CPU submission never stalls waiting for the current frame's query pool.
        for (int i = 0; i < _pools.Length; i++)
        {
            if (i == _activeSlot || !_slotPending[i] || _pools[i] == 0)
            {
                continue;
            }
            if (TryReadSlot(i, _lastValidMilliseconds, out _))
            {
                _hasLastValid = true;
            }
        }

        if (_hasLastValid)
        {
            _lastValidMilliseconds.AsSpan(0, TimestampCount).CopyTo(milliseconds);
        }
        else
        {
            milliseconds[..TimestampCount].Clear();
        }
        _pending = false;
    }

    private bool TryReadSlot(int slot, Span<double> destination, out bool ready)
    {
        ulong* ticks = stackalloc ulong[TimestampCount];
        int result = _context.Api.GetQueryPoolResults(_context.Device, _pools[slot], 0, TimestampCount,
            TimestampCount * sizeof(ulong), ticks, sizeof(ulong), VK_QUERY_RESULT_64_BIT);
        if (result == VK_NOT_READY)
        {
            ready = false;
            return false;
        }
        CheckResult(result, "vkGetQueryPoolResults");
        _slotPending[slot] = false;
        for (int i = 0; i < TimestampCount; i++)
        {
            ulong elapsed = unchecked(ticks[i] - ticks[0]) & _timestampMask;
            destination[i] = elapsed * _millisecondsPerTick;
        }
        ready = true;
        return true;
    }

    public override void Cancel()
    {
        if (!_pending) return;
        _pending = false;
        _activeSlot = -1;
    }

    internal void ReleaseBeforeDeviceDispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pending = false;
        _activeSlot = -1;
        Array.Clear(_slotPending);
        Array.Clear(_slotBatchSeq);
        ReleasePools();
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_device.IsDisposed)
            {
                bool needOpenFlush = false;
                for (int i = 0; i < _pools.Length; i++)
                {
                    if (_slotPending[i] && _device.IsBatchOpen && _slotBatchSeq[i] == _device.CurrentBatchSequence)
                    {
                        needOpenFlush = true;
                        break;
                    }
                }
                if (needOpenFlush)
                {
                    _device.FlushPendingCommands();
                }
                for (int i = 0; i < _pools.Length; i++)
                {
                    if (_slotPending[i] && _slotBatchSeq[i] != 0)
                    {
                        _context.WaitForBatchSequence(_slotBatchSeq[i]);
                    }
                }
            }
        }
        finally
        {
            _pending = false;
            _activeSlot = -1;
            Array.Clear(_slotPending);
            Array.Clear(_slotBatchSeq);
            if (!_device.IsDisposed)
            {
                ReleasePools();
            }
            else
            {
                Array.Clear(_pools);
            }
        }
    }

    private void ReleasePools()
    {
        for (int i = 0; i < _pools.Length; i++)
        {
            ulong pool = _pools[i];
            if (pool != 0)
            {
                _pools[i] = 0;
                _context.Api.DestroyQueryPool(_context.Device, pool, null);
            }
        }
    }
}
