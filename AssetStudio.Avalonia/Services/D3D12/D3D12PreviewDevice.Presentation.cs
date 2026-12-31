using System;
using System.Collections.Generic;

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
    private readonly Stack<TransferSlot> _available = new();
    internal int TransferCapacity => _frames.Length;
    internal long PresentedBytes { get; private set; }
    internal long QueuedCopies { get; private set; }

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
        var slot = _available.TryPop(out var spare) ? spare : new TransferSlot();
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
        if (CompletedValue() < slot.Fence)
        {
            if (!discard) return false;
            _queued.Dequeue();
            Retire(slot.Buffer);
            _stagingBytes -= slot.Capacity;
            return true;
        }
        if (!discard)
        {
            int stride = checked(id.Width * 4);
            if (destination.Length != checked(stride * id.Height)) throw new ArgumentException("Wrong viewport storage size.");
            nint map = Map(slot.Buffer, slot.Capacity);
            try
            {
                for (int y = 0; y < id.Height; y++)
                    new ReadOnlySpan<byte>((byte*)map + (long)y * slot.Pitch, stride).CopyTo(destination.Slice(y * stride, stride));
            }
            finally { UnmapRead(slot.Buffer); }
            PresentedBytes += destination.Length;
        }
        _available.Push(_queued.Dequeue());
        return true;
    }

    internal void CancelViewport()
    {
        while (_queued.TryDequeue(out var pending))
        {
            Retire(pending.Buffer);
            _stagingBytes -= pending.Capacity;
        }
    }

    private void ReleaseViewport()
    {
        CancelViewport();
        while (_available.TryPop(out var slot))
        {
            Release(slot.Buffer);
            _stagingBytes -= slot.Capacity;
        }
    }
}
