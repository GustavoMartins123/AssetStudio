using System;
using System.Collections.Generic;
using System.Diagnostics;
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

    private sealed class SlotEntry
    {
        public ulong Pool;
        public bool Pending;
        public bool Discarded;
        public bool IncludesTransfer = true;
        public ulong BatchSeq;
        public ulong FrameId;
        public int ReadbackBytes;
        public long UploadBytes;
        public double WaitMilliseconds;
        public double? CpuCopyMilliseconds;
        public double? SynchronousReadMilliseconds;
    }

    private readonly VulkanPreviewDevice _device;
    private readonly VulkanContext _context;
    private readonly Guid _generation;
    private readonly bool _useHostQueryReset;
    private readonly bool _useWriteTimestamp2;
    private readonly ulong _timestampMask;
    private readonly ulong _frequencyHz;
    private readonly double _millisecondsPerTick;
    private readonly List<SlotEntry> _slots;
    private readonly Queue<int> _pendingOrder;
    private readonly double[] _lastValidMilliseconds = new double[TimestampCount];
    private int _nextSlot;
    private int _activeSlot = -1;
    private int _lastEnqueuedSlot = -1;
    private bool _pending;
    private bool _disposed;

    internal int PoolCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _slots.Count; i++)
            {
                if (_slots[i].Pool != 0) count++;
            }
            return count;
        }
    }

    internal VulkanFrameProfiler(VulkanPreviewDevice device) : base(device)
    {
        _device = device;
        _generation = device.Generation;
        _context = device.ProfilingContext;
        _slots = new(_context.CommandSlotCount);
        _pendingOrder = new(_context.CommandSlotCount);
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
        double freq = 1_000_000_000d / period;
        _frequencyHz = double.IsFinite(freq) && freq >= 1.0 ? (ulong)Math.Round(freq) : 1_000_000_000UL;

        try
        {
            for (int i = 0; i < _context.CommandSlotCount; i++)
            {
                _slots.Add(new SlotEntry { Pool = CreatePool() });
            }
        }
        catch
        {
            ReleasePools();
            throw;
        }
    }

    private ulong CreatePool()
    {
        var info = new VkQueryPoolCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO,
            QueryType = VK_QUERY_TYPE_TIMESTAMP,
            QueryCount = TimestampCount
        };
        ulong pool;
        CheckResult(_context.Api.CreateQueryPool(_context.Device, &info, null, &pool), "vkCreateQueryPool");
        return pool;
    }

    private int AcquireIdleSlot()
    {
        int count = _slots.Count;
        for (int offset = 0; offset < count; offset++)
        {
            int candidate = (_nextSlot + offset) % count;
            if (!_slots[candidate].Pending)
            {
                _nextSlot = (candidate + 1) % count;
                return candidate;
            }
        }
        int added = count;
        _slots.Add(new SlotEntry { Pool = CreatePool() });
        _nextSlot = (added + 1) % _slots.Count;
        return added;
    }

    private void WriteRawTimestamp(nint cmd, ulong pool, int index)
    {
        if (_useWriteTimestamp2)
        {
            ulong stage = index == 0 ? VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT;
            _context.Api.CmdWriteTimestamp2(cmd, stage, pool, (uint)index);
        }
        else
        {
            uint stage = index == 0 ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT;
            _context.Api.CmdWriteTimestamp(cmd, stage, pool, (uint)index);
        }
    }

    protected override void WriteTimestamp(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        nint cmd = _device.GetTimestampCommandBuffer();
        if (index == 0)
        {
            PollCompletedSlots(waitForResults: false);
            int slotIndex = AcquireIdleSlot();
            var startSlot = _slots[slotIndex];
            if (_useHostQueryReset)
            {
                _context.Api.ResetQueryPool(_context.Device, startSlot.Pool, 0, TimestampCount);
            }
            else
            {
                if (_device.IsInRenderPass)
                {
                    _device.EndRenderPassForLegacyQueryReset();
                }
                _context.Api.CmdResetQueryPool(cmd, startSlot.Pool, 0, TimestampCount);
            }
            startSlot.Pending = true;
            startSlot.Discarded = false;
            startSlot.IncludesTransfer = true;
            startSlot.BatchSeq = _device.CurrentBatchSequence;
            startSlot.FrameId = ActiveFrameId;
            startSlot.ReadbackBytes = 0;
            startSlot.UploadBytes = 0;
            startSlot.WaitMilliseconds = 0;
            startSlot.CpuCopyMilliseconds = null;
            startSlot.SynchronousReadMilliseconds = null;
            _activeSlot = slotIndex;
            _lastEnqueuedSlot = -1;
            _pending = true;
        }
        if (_activeSlot < 0) return;
        var slot = _slots[_activeSlot];
        slot.BatchSeq = _device.CurrentBatchSequence;
        if (slot.Pool == 0)
        {
            throw new InvalidOperationException("GPU timestamp query pool slot is not active.");
        }
        WriteRawTimestamp(cmd, slot.Pool, index);
        if (index == TimestampCount - 1)
        {
            slot.IncludesTransfer = true;
            _pendingOrder.Enqueue(_activeSlot);
            _lastEnqueuedSlot = _activeSlot;
            _activeSlot = -1;
        }
    }

    protected override void EndFrameWithoutTransfer()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_activeSlot < 0) return;
        nint cmd = _device.GetTimestampCommandBuffer();
        var slot = _slots[_activeSlot];
        slot.BatchSeq = _device.CurrentBatchSequence;
        if (slot.Pool == 0)
        {
            throw new InvalidOperationException("GPU timestamp query pool slot is not active.");
        }
        WriteRawTimestamp(cmd, slot.Pool, 3);
        slot.IncludesTransfer = false;
        _pendingOrder.Enqueue(_activeSlot);
        _lastEnqueuedSlot = _activeSlot;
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

    protected override void ReadTimestamps(Span<double> milliseconds)
    {
        if (milliseconds.Length < TimestampCount)
        {
            throw new ArgumentException($"Destination span ({milliseconds.Length}) must hold at least {TimestampCount} timestamps.", nameof(milliseconds));
        }
        PollCompletedSlots(waitForResults: false);
        if (HasFreshTimestamps) _lastValidMilliseconds.AsSpan().CopyTo(milliseconds);
        else milliseconds[..TimestampCount].Clear();
        _pending = false;
    }

    protected override void DrainPendingSlots()
    {
        if (_disposed || _device.IsDisposed || _pendingOrder.Count == 0) return;
        bool needOpenFlush = false;
        foreach (int slotIndex in _pendingOrder)
        {
            var slot = _slots[slotIndex];
            if (slot.Pending && _device.IsBatchOpen && slot.BatchSeq == _device.CurrentBatchSequence)
            {
                needOpenFlush = true;
                break;
            }
        }
        if (needOpenFlush)
        {
            _device.FlushPendingCommands();
        }
        PollCompletedSlots(waitForResults: true);
    }

    private void PollCompletedSlots(bool waitForResults)
    {
        if (_disposed || _device.IsDisposed) return;
        while (_pendingOrder.Count > 0)
        {
            int slotIndex = _pendingOrder.Peek();
            var slot = _slots[slotIndex];
            if (!slot.Pending)
            {
                _pendingOrder.Dequeue();
                continue;
            }
            if (waitForResults && slot.BatchSeq != 0)
            {
                if (_device.IsBatchOpen && slot.BatchSeq == _device.CurrentBatchSequence)
                {
                    break;
                }
                _context.WaitForBatchSequence(slot.BatchSeq);
            }
            if (!PollSlot(slot))
            {
                break;
            }
            _pendingOrder.Dequeue();
        }
    }

    private bool PollSlot(SlotEntry slot)
    {
        ulong sequence = slot.BatchSeq;
        if ((_device.IsBatchOpen && sequence == _device.CurrentBatchSequence)
            || _context.IsTimelineSequenceInFlight(sequence)) return false;
        if (slot.Discarded)
        {
            slot.Discarded = slot.Pending = false;
            return true;
        }
        int queryCount = slot.IncludesTransfer ? TimestampCount : 4;
        ulong* ticks = stackalloc ulong[TimestampCount];
        int result = _context.Api.GetQueryPoolResults(_context.Device, slot.Pool, 0, (uint)queryCount,
            (nuint)(queryCount * sizeof(ulong)), ticks, sizeof(ulong), VK_QUERY_RESULT_64_BIT);
        if (result == VK_NOT_READY)
        {
            // The covering submission has completed. A missing query cannot become ready later.
            slot.Pending = false;
            return true;
        }
        CheckResult(result, "vkGetQueryPoolResults");
        slot.Pending = false;
        Span<double> sample = stackalloc double[TimestampCount];
        sample[0] = 0d;
        bool valid = true;
        for (int i = 1; i < queryCount; i++)
        {
            ulong elapsed = unchecked(ticks[i] - ticks[0]) & _timestampMask;
            double ms = elapsed * _millisecondsPerTick;
            if (!double.IsFinite(ms) || ms < sample[i - 1])
            {
                valid = false;
                break;
            }
            sample[i] = ms;
        }
        if (!valid)
        {
            return true;
        }
        if (!slot.IncludesTransfer)
        {
            sample[4] = sample[3];
        }
        sample.CopyTo(_lastValidMilliseconds);
        var timing = new GpuQueueTiming("GRAPHICS", _generation, slot.FrameId, sequence,
            _frequencyHz, ticks[0], ticks[queryCount - 1], null, null, Stopwatch.Frequency, -1);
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
            SourceSubmission = sequence,
            IncludesTransfer = slot.IncludesTransfer
        };
        QueueTiming = timing;
        HasFreshTimestamps = true;
        RecordCompletedSample(metrics);
        return true;
    }

    public override void Cancel()
    {
        _lastEnqueuedSlot = -1;
        if (!_pending) return;
        if (_activeSlot >= 0 && _activeSlot < _slots.Count)
        {
            _slots[_activeSlot].Discarded = true;
            _pendingOrder.Enqueue(_activeSlot);
        }
        _pending = false;
        _activeSlot = -1;
    }

    internal void ReleaseBeforeDeviceDispose()
    {
        if (_disposed) return;
        Abort();
        _disposed = true;
        _pending = false;
        _activeSlot = -1;
        _lastEnqueuedSlot = -1;
        _pendingOrder.Clear();
        ReleasePools();
    }

    public override void Dispose()
    {
        if (_disposed) return;
        Abort();
        _disposed = true;
        try
        {
            if (!_device.IsDisposed)
            {
                bool needOpenFlush = false;
                for (int i = 0; i < _slots.Count; i++)
                {
                    if (_slots[i].Pending && _device.IsBatchOpen && _slots[i].BatchSeq == _device.CurrentBatchSequence)
                    {
                        needOpenFlush = true;
                        break;
                    }
                }
                if (needOpenFlush)
                {
                    _device.FlushPendingCommands();
                }
                for (int i = 0; i < _slots.Count; i++)
                {
                    if (_slots[i].Pending && _slots[i].BatchSeq != 0)
                    {
                        _context.WaitForBatchSequence(_slots[i].BatchSeq);
                    }
                }
            }
        }
        finally
        {
            _pending = false;
            _activeSlot = -1;
            _lastEnqueuedSlot = -1;
            _pendingOrder.Clear();
            if (!_device.IsDisposed)
            {
                ReleasePools();
            }
            else
            {
                _slots.Clear();
            }
        }
    }

    private void ReleasePools()
    {
        for (int i = 0; i < _slots.Count; i++)
        {
            ulong pool = _slots[i].Pool;
            if (pool != 0)
            {
                _slots[i].Pool = 0;
                _context.Api.DestroyQueryPool(_context.Device, pool, null);
            }
        }
        _slots.Clear();
    }
}
