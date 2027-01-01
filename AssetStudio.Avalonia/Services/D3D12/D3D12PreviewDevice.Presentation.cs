using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private sealed class TransferSlot
    {
        internal nint Buffer;
        internal long Capacity;
        internal int Pitch;
        internal ulong Fence;
        internal ViewportTransferId Id;
    }

    private readonly Queue<TransferSlot> _queued = new();
    private readonly List<TransferSlot> _available = [];
    private readonly List<TransferSlot> _recycling = [];

    internal int TransferCapacity => _frames.Length;
    internal long PresentedBytes { get; private set; }
    internal long QueuedCopies { get; private set; }
    internal long RecycledTransferSlots { get; private set; }
    internal long DiscardedTransferSlots { get; private set; }
    internal int PendingRecycledTransferSlots => _recycling.Count;
    internal double LastReadbackCopyMilliseconds { get; private set; }

    private void ReclaimRecycledTransferSlots()
    {
        if (_recycling.Count == 0 || _disposed || _lost) return;
        ulong completed = CompletedValue();
        for (int i = _recycling.Count - 1; i >= 0; --i)
        {
            var slot = _recycling[i];
            if (slot.Fence > completed) continue;
            _recycling.RemoveAt(i);
            _available.Add(slot);
            RecycledTransferSlots++;
        }
    }

    private TransferSlot RentTransferSlot(long requiredBytes)
    {
        ReclaimRecycledTransferSlots();
        if (_available.Count == 0) return new TransferSlot();

        int bestIndex = -1;
        long bestCapacity = long.MaxValue;
        for (int i = _available.Count - 1; i >= 0; --i)
        {
            long capacity = _available[i].Capacity;
            if (capacity >= requiredBytes && capacity < bestCapacity)
            {
                bestIndex = i;
                bestCapacity = capacity;
                if (capacity == requiredBytes) break;
            }
        }
        if (bestIndex < 0) bestIndex = _available.Count - 1;

        var chosen = _available[bestIndex];
        _available.RemoveAt(bestIndex);
        return chosen;
    }

    internal void QueueViewport(GpuTextureHandle handle, ViewportTransferId id)
    {
        _beforeOperation?.Invoke(Operation.Present);
        if (_queued.Count >= TransferCapacity) throw new InvalidOperationException("All D3D12 viewport slots are in use.");
        var resource = Get(handle.Id);
        if (resource.Texture.Width != id.Width || resource.Texture.Height != id.Height ||
            resource.TargetFormat is not (28 or 29) || resource.Texture.SampleCount != 1)
            throw new InvalidOperationException("Expected a resolved RGBA8 viewport at the requested dimensions.");
        var layout = Layout(resource, 0, out int rows, out int bytes, out long size);
        if (rows != id.Height || bytes != checked(id.Width * 4))
            throw new InvalidOperationException("Invalid D3D12 viewport layout.");
        var slot = RentTransferSlot(size);
        try
        {
            if (slot.Capacity < size)
            {
                var ptr = Committed(BufferDesc(size), 3, CopyDestination);
                Release(slot.Buffer);
                _stagingBytes += size - slot.Capacity;
                slot.Buffer = ptr;
                slot.Capacity = size;
            }
            slot.Id = id;
            slot.Pitch = layout.Pitch;
            Transition(resource, CopySource, 0);
            CopyTexture(new() { Ptr = slot.Buffer, Type = 1, Layout = layout }, new() { Ptr = resource.Ptr });
            slot.Fence = Submit();
            _queued.Enqueue(slot);
            QueuedCopies++;
        }
        catch
        {
            Retire(slot.Buffer);
            _stagingBytes -= slot.Capacity;
            throw;
        }
    }

    internal bool CollectViewport(ViewportTransferId id, Span<byte> destination, bool discard)
    {
        if (!_queued.TryPeek(out var slot) || slot.Id != id)
            throw new InvalidOperationException("Mismatched D3D12 viewport generation or sequence.");
        ReclaimRecycledTransferSlots();
        if (CompletedValue() < slot.Fence)
        {
            if (!discard) return false;
            _queued.Dequeue();
            _recycling.Add(slot);
            DiscardedTransferSlots++;
            return true;
        }
        if (!discard)
        {
            int stride = checked(id.Width * 4);
            if (destination.Length != checked(stride * id.Height)) throw new ArgumentException("Wrong viewport storage size.");
            long start = Stopwatch.GetTimestamp();
            nint map = Map(slot.Buffer, slot.Capacity);
            try
            {
                if (slot.Pitch == stride)
                {
                    new ReadOnlySpan<byte>((byte*)map, destination.Length).CopyTo(destination);
                }
                else
                {
                    for (int y = 0; y < id.Height; y++)
                        new ReadOnlySpan<byte>((byte*)map + (long)y * slot.Pitch, stride).CopyTo(destination.Slice(y * stride, stride));
                }
            }
            finally { UnmapRead(slot.Buffer); }
            LastReadbackCopyMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            PresentedBytes += destination.Length;
        }
        else
        {
            DiscardedTransferSlots++;
            RecycledTransferSlots++;
        }
        _available.Add(_queued.Dequeue());
        return true;
    }

    internal void CancelViewport()
    {
        ReclaimRecycledTransferSlots();
        ulong completed = (!_disposed && !_lost) ? CompletedValue() : 0;
        while (_queued.TryDequeue(out var pending))
        {
            if (_disposed || _lost)
            {
                Retire(pending.Buffer);
                _stagingBytes -= pending.Capacity;
            }
            else if (pending.Fence <= completed)
            {
                _available.Add(pending);
                DiscardedTransferSlots++;
                RecycledTransferSlots++;
            }
            else
            {
                _recycling.Add(pending);
                DiscardedTransferSlots++;
            }
        }
    }

    private void ReleaseViewport()
    {
        DisposeHeaps();
        while (_queued.TryDequeue(out var pending))
        {
            Release(pending.Buffer);
            _stagingBytes -= pending.Capacity;
        }
        for (int i = 0; i < _recycling.Count; ++i)
        {
            Release(_recycling[i].Buffer);
            _stagingBytes -= _recycling[i].Capacity;
        }
        _recycling.Clear();
        for (int i = 0; i < _available.Count; ++i)
        {
            Release(_available[i].Buffer);
            _stagingBytes -= _available[i].Capacity;
        }
        _available.Clear();
    }
}
