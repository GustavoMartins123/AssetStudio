using System;
using System.Buffers;
using System.Diagnostics;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanSubmissionEvent(
    string Queue, long Sequence, string Reason, uint PrimaryBuffers, int Waits,
    ulong Batch, ulong Signal, ulong GraphicsDependency, ulong TransferDependency, ulong ComputeDependency,
    long Draws, long Dispatches, long Passes, long ReadbackBytes, double SubmitMs);

internal readonly record struct VulkanHostWait(
    string Reason, string Primitive, ulong Target, string Completion, double ElapsedMs);

internal sealed class VulkanSubmissionJournal(int capacity)
{
    private readonly ArrayBufferWriter<VulkanSubmissionEvent> _events = new(capacity);
    private readonly ArrayBufferWriter<VulkanHostWait> _hostWaits = new(capacity);
    private long _draws, _dispatches, _passes, _readback;
    internal int HostWaitCount => _hostWaits.WrittenCount;
    internal ReadOnlyMemory<VulkanHostWait> HostWaits(int first, int count) => _hostWaits.WrittenMemory.Slice(first, count);
    internal string SynchronousReason => _events.WrittenCount == 0 ? "flush" : _events.WrittenSpan[^1].Reason;

    internal void ReserveHostWait() => _ = _hostWaits.GetSpan(1);

    internal void RecordHostWait(string reason, string primitive, ulong target, string completion, long elapsed)
    {
        _hostWaits.GetSpan(1)[0] = new VulkanHostWait(reason, primitive, target, completion,
            elapsed * (1000.0 / Stopwatch.Frequency));
        _hostWaits.Advance(1);
    }
    private string? _reason;

    internal int Count => _events.WrittenCount;
    internal ReadOnlyMemory<VulkanSubmissionEvent> Slice(int first, int count) => _events.WrittenMemory.Slice(first, count);

    internal void RecordImageReadback(int bytes)
    {
        _readback += bytes;
        _reason = "image-readback";
    }

    internal void RecordDraw() => _draws++;
    internal void RecordDispatch() => _dispatches++;
    internal void RecordPass() => _passes++;

    // Reserve before the native call. A diagnostic allocation must never fail
    // between a successful submit and publication of its fence or timeline.
    internal void Reserve()
    {
        _ = _events.GetSpan(1);
        // A synchronous submit may own a temporary fence. The journal must
        // have room for the matching wait before that fence becomes pending.
        ReserveHostWait();
    }

    internal void Complete(string queue, long sequence, string reason, uint buffers, int waits, long ticks,
        ulong batch = 0, ulong signal = 0, ulong graphics = 0, ulong transfer = 0, ulong compute = 0)
    {
        bool graphicsWork = queue == "graphics" && buffers != 0;
        bool computeWork = queue == "compute";
        _events.GetSpan(1)[0] = new VulkanSubmissionEvent(queue, sequence, graphicsWork ? _reason ?? reason : reason,
            buffers, waits, batch, signal, graphics, transfer, compute, graphicsWork ? _draws : 0,
            computeWork || graphicsWork ? _dispatches : 0, graphicsWork ? _passes : 0, graphicsWork ? _readback : 0,
            ticks * (1000.0 / Stopwatch.Frequency));
        _events.Advance(1);
        if (graphicsWork)
        {
            _draws = _passes = _readback = 0;
            _reason = null;
        }
        if (computeWork || graphicsWork) _dispatches = 0;
    }
}
