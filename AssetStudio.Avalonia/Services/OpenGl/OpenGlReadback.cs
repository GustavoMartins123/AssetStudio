using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe class OpenGlReadback(
    GlDispatchTable _gl, uint _readFbo, OpenGlResourceTable resources, OpenGlTextureUploader textures) : IDisposable
{
    internal const uint GL_PIXEL_PACK_BUFFER = 0x88EB;
    internal const uint GL_STREAM_READ = 0x88E1;
    internal const uint GL_SYNC_GPU_COMMANDS_COMPLETE = GlDispatchTable.GL_SYNC_GPU_COMMANDS_COMPLETE;
    internal const uint GL_SYNC_FLUSH_COMMANDS_BIT = GlDispatchTable.GL_SYNC_FLUSH_COMMANDS_BIT;
    internal const uint GL_ALREADY_SIGNALED = GlDispatchTable.GL_ALREADY_SIGNALED;
    internal const uint GL_TIMEOUT_EXPIRED = GlDispatchTable.GL_TIMEOUT_EXPIRED;
    internal const uint GL_CONDITION_SATISFIED = GlDispatchTable.GL_CONDITION_SATISFIED;
    private const int PackRingSlotCount = 3;

    private struct PackSlot
    {
        public uint Buffer;
        public nint Fence;
        public long Bytes;
        public long CapacityBytes;
    }

    private readonly PackSlot[] _slots = new PackSlot[PackRingSlotCount];
    private readonly Queue<int> _pendingQueue = new(PackRingSlotCount);
    private int _nextWriteSlot;

    internal bool HasPendingPresentation => _pendingQueue.Count > 0;

    internal long ReservedBytes
    {
        get
        {
            long total = 0L;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Buffer != 0)
                {
                    total = OpenGlMemoryMath.SaturatingAdd(total, _slots[i].CapacityBytes);
                }
            }
            return total;
        }
    }

    internal long LogicalBytes
    {
        get
        {
            long total = 0L;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Buffer != 0)
                {
                    total = OpenGlMemoryMath.SaturatingAdd(total, _slots[i].Bytes);
                }
            }
            return total;
        }
    }

    internal bool TryQueuePresentationReadback(GpuTextureHandle source, int width, int height)
    {
        if (_pendingQueue.Count >= PackRingSlotCount)
        {
            return false;
        }
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height));
        }

        var tex = resources.GetTexture(source);
        if (tex.Desc.Format is not (PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm))
        {
            throw new NotSupportedException(
                $"Presentation readback requires an 8-bit 4-channel UNORM texture (got {tex.Desc.Format}).");
        }
        long bytes = checked((long)width * height * 4L);
        if (bytes > nint.MaxValue)
        {
            throw new OverflowException($"Presentation readback size {bytes} exceeds addressable memory.");
        }

        long maxReusableCapacity = OpenGlMemoryMath.SaturatingAdd(bytes, bytes);
        int slotIndex = SelectIdleSlot(bytes, maxReusableCapacity);
        if (slotIndex < 0)
        {
            return false;
        }

        bool needsAlloc = _slots[slotIndex].Buffer == 0
            || bytes > _slots[slotIndex].CapacityBytes
            || _slots[slotIndex].CapacityBytes > maxReusableCapacity;
        if (needsAlloc)
        {
            try
            {
                resources.ExecuteWithOomRecovery(bytes, () =>
                {
                    if (_slots[slotIndex].Buffer == 0)
                    {
                        _slots[slotIndex].Buffer = _gl.GenBuffer();
                    }
                    _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, _slots[slotIndex].Buffer);
                    try
                    {
                        _gl.BufferData(GL_PIXEL_PACK_BUFFER, (nint)bytes, null, GL_STREAM_READ);
                    }
                    finally
                    {
                        _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
                    }
                    _gl.CheckError("Allocate presentation PBO", bytes);
                });
                _slots[slotIndex].CapacityBytes = bytes;
            }
            catch
            {
                if (_slots[slotIndex].Buffer != 0)
                {
                    _gl.DeleteBuffer(_slots[slotIndex].Buffer);
                    _slots[slotIndex].Buffer = 0;
                }
                _slots[slotIndex].Bytes = 0L;
                _slots[slotIndex].CapacityBytes = 0L;
                throw;
            }
        }
        ref var slot = ref _slots[slotIndex];
        slot.Bytes = bytes;

        int savedPackAlignment = _gl.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT);
        _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, slot.Buffer);
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _readFbo);
        try
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            AttachReadColorOrDepth(GlDispatchTable.GL_COLOR_ATTACHMENT0, tex);
            _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            _gl.ReadPixels(0, 0, width, height, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
            _gl.CheckError("Queue scene pixels into PBO", bytes);
            nint fence = _gl.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            if (fence == 0)
            {
                return false;
            }
            slot.Fence = fence;
            _pendingQueue.Enqueue(slotIndex);
            _nextWriteSlot = (slotIndex + 1) % PackRingSlotCount;
            _gl.Flush();
            return true;
        }
        finally
        {
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, savedPackAlignment);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        }
    }

    private int SelectIdleSlot(long bytes, long maxReusableCapacity)
    {
        for (int offset = 0; offset < PackRingSlotCount; offset++)
        {
            int idx = (_nextWriteSlot + offset) % PackRingSlotCount;
            ref readonly var candidate = ref _slots[idx];
            if (candidate.Fence == 0 && candidate.Buffer != 0
                && bytes <= candidate.CapacityBytes && candidate.CapacityBytes <= maxReusableCapacity)
            {
                return idx;
            }
        }
        for (int offset = 0; offset < PackRingSlotCount; offset++)
        {
            int idx = (_nextWriteSlot + offset) % PackRingSlotCount;
            if (_slots[idx].Fence == 0)
            {
                return idx;
            }
        }
        return -1;
    }

    internal bool TryCompletePresentationReadbackInto(Span<byte> destination, ulong timeoutNanoseconds = 0)
    {
        if (_pendingQueue.Count == 0)
        {
            return false;
        }
        int slotIndex = _pendingQueue.Peek();
        ref var slot = ref _slots[slotIndex];
        if (destination.Length < slot.Bytes)
        {
            throw new ArgumentException($"Presentation readback requires {slot.Bytes} bytes.", nameof(destination));
        }
        uint flags = timeoutNanoseconds > 0 ? GL_SYNC_FLUSH_COMMANDS_BIT : 0u;
        uint result = _gl.ClientWaitSync(slot.Fence, flags, timeoutNanoseconds);
        if (result == GL_TIMEOUT_EXPIRED)
        {
            return false;
        }
        _pendingQueue.Dequeue();
        try
        {
            if (result != GL_ALREADY_SIGNALED && result != GL_CONDITION_SATISFIED)
            {
                return false;
            }
            ReadBoundPresentPboInto(slot.Buffer, slot.Bytes, destination);
            return true;
        }
        finally
        {
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.DeleteSync(slot.Fence);
            slot.Fence = 0;
        }
    }

    internal byte[]? TryCompletePresentationReadback(ulong timeoutNanoseconds = 0)
    {
        if (_pendingQueue.Count == 0)
        {
            return null;
        }
        int slotIndex = _pendingQueue.Peek();
        ref var slot = ref _slots[slotIndex];
        uint flags = timeoutNanoseconds > 0 ? GL_SYNC_FLUSH_COMMANDS_BIT : 0u;
        uint result = _gl.ClientWaitSync(slot.Fence, flags, timeoutNanoseconds);
        if (result == GL_TIMEOUT_EXPIRED)
        {
            return null;
        }
        _pendingQueue.Dequeue();
        try
        {
            if (result != GL_ALREADY_SIGNALED && result != GL_CONDITION_SATISFIED)
            {
                return null;
            }
            if (slot.Bytes > Array.MaxLength)
            {
                throw new OverflowException($"Presentation readback payload {slot.Bytes} exceeds supported array size.");
            }
            var pixels = GC.AllocateUninitializedArray<byte>((int)slot.Bytes);
            ReadBoundPresentPboInto(slot.Buffer, slot.Bytes, pixels);
            return pixels;
        }
        finally
        {
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.DeleteSync(slot.Fence);
            slot.Fence = 0;
        }
    }

    private void ReadBoundPresentPboInto(uint buffer, long bytes, Span<byte> destination)
    {
        _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, buffer);
        fixed (byte* ptr = destination)
        {
            _gl.GetBufferSubData(GL_PIXEL_PACK_BUFFER, 0, (nint)bytes, ptr);
        }
        _gl.CheckError("Read completed scene PBO", bytes);
    }

    internal void CancelPendingPresentationReadback()
    {
        while (_pendingQueue.Count > 0)
        {
            int idx = _pendingQueue.Dequeue();
            nint fence = _slots[idx].Fence;
            if (fence != 0)
            {
                _gl.DeleteSync(fence);
                _slots[idx].Fence = 0;
            }
        }
    }

    internal long TrimReadback()
    {
        long totalReclaimed = 0L;
        for (int i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (slot.Fence != 0 || slot.Buffer == 0)
            {
                continue;
            }
            uint pbo = slot.Buffer;
            long reclaimed = slot.CapacityBytes;
            slot.Buffer = 0;
            slot.Bytes = 0L;
            slot.CapacityBytes = 0L;
            resources.DeferRawBuffer(pbo, reclaimed);
            totalReclaimed = OpenGlMemoryMath.SaturatingAdd(totalReclaimed, reclaimed);
        }
        return totalReclaimed;
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
        ReadPixelsCore(source, width, height, format, default, allocate: true)!;

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination) =>
        ReadPixelsCore(source, width, height, format, destination, allocate: false);

    private byte[]? ReadPixelsCore(GpuTextureHandle source, int width, int height, PreviewTextureFormat format,
        Span<byte> destination, bool allocate)
    {
        var tex = resources.GetTexture(source);
        if (width <= 0 || width > tex.Desc.Width)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }
        if (height <= 0 || height > tex.Desc.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }
        if (PreviewTextureFormatInfo.IsBlockCompressed(format))
        {
            throw new NotSupportedException($"OpenGL cannot read pixels as compressed blocks ({format}).");
        }

        bool depth = PreviewTextureFormatInfo.IsDepthFormat(tex.Desc.Format);
        if (depth && format == PreviewTextureFormat.R32Float)
        {
            format = PreviewTextureFormat.Depth32Float;
        }
        if (depth != PreviewTextureFormatInfo.IsDepthFormat(format))
        {
            throw new ArgumentException($"Cannot read {tex.Desc.Format} as {format}.", nameof(format));
        }
        // A Depth32Float target may use D32F_S8 internally. Reading it as a packed pair
        // would request the unattached stencil plane and transfer eight bytes per pixel.
        var layout = format == tex.Desc.Format && format != PreviewTextureFormat.Depth32Float
            ? tex.Format
            : textures.ResolveTextureFormat(format, srgb: false, out _);
        long byteCount = checked((long)width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        byte[]? result = null;
        if (allocate)
        {
            if (byteCount > Array.MaxLength)
            {
                throw new OverflowException($"Readback payload {byteCount} exceeds supported array size ({width}x{height}, {format}).");
            }
            destination = result = GC.AllocateUninitializedArray<byte>((int)byteCount);
        }
        else if (destination.Length < byteCount)
        {
            throw new ArgumentException($"Readback requires {byteCount} bytes.", nameof(destination));
        }
        uint attachment = tex.Desc.Format switch
        {
            PreviewTextureFormat.Depth24Stencil8 => GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT,
            PreviewTextureFormat.Depth32Float => GlDispatchTable.GL_DEPTH_ATTACHMENT,
            _ => GlDispatchTable.GL_COLOR_ATTACHMENT0
        };

        int savedPackAlignment = _gl.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT);
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _readFbo);
        try
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT,
                GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            if (depth)
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
                    GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            }
            AttachReadColorOrDepth(attachment, tex);
            _gl.ReadBuffer(depth ? GlDispatchTable.GL_NONE : GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            var profiler = resources.Profiler is { IsFinalCopy: true } current ? current : null;
            long readStart = 0;
            if (profiler != null)
            {
                profiler.BeginTransfer((int)Math.Min(byteCount, int.MaxValue));
                readStart = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            fixed (byte* ptr = destination)
            {
                _gl.ReadPixels(0, 0, width, height, layout.PixelFormat, layout.PixelType, ptr);
            }
            if (profiler != null)
            {
                profiler.SynchronousReadMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(readStart).TotalMilliseconds;
                profiler.EndTransfer();
            }
            _gl.CheckError("ReadPixels", byteCount);
            return result;
        }
        finally
        {
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, savedPackAlignment);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            if (depth)
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            }
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        }
    }

    private void AttachReadColorOrDepth(uint attachment, GlTextureResource tex)
    {
        if (tex.Target is GlDispatchTable.GL_TEXTURE_2D_ARRAY or GlDispatchTable.GL_TEXTURE_CUBE_MAP_ARRAY)
        {
            _gl.FramebufferTextureLayer(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, tex.GlTexture, 0, 0);
        }
        else if (tex.Target == GlDispatchTable.GL_TEXTURE_CUBE_MAP)
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, GlDispatchTable.GL_TEXTURE_CUBE_MAP_POSITIVE_X, tex.GlTexture, 0);
        }
        else
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, tex.Target, tex.GlTexture, 0);
        }
    }

    public void Dispose()
    {
        CancelPendingPresentationReadback();
        for (int i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (slot.Buffer != 0)
            {
                _gl.DeleteBuffer(slot.Buffer);
                slot.Buffer = 0;
            }
            slot.Bytes = 0L;
            slot.CapacityBytes = 0L;
        }
        _nextWriteSlot = 0;
    }
}
