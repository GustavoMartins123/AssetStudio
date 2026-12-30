using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal readonly record struct OpenGlTransferMetrics(
    long Queued, long Completed, long Discarded, long DirectReads, long CopiedBytes, int Pending, int PeakPending,
    long ReservedBytes, double ReadMilliseconds, double PollMilliseconds, double CopyMilliseconds, double PeakAgeMilliseconds);

internal readonly record struct OpenGlReadbackId(int Generation, long Sequence, int Width, int Height);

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
    private const uint PackBufferBinding = 0x88ED;
    private const uint ReadFramebufferBinding = 0x8CAA;
    private const uint PackSwapBytes = 0x0D00;
    private const uint PackRowLength = 0x0D02;
    private const uint PackSkipRows = 0x0D03;
    private const uint PackSkipPixels = 0x0D04;
    private const uint PackSkipImages = 0x806B;
    private const uint PackImageHeight = 0x806C;

    // glReadPixels interprets the pointer as a PBO offset whenever a pack buffer
    // is bound. Inherited skips or pitch can also write beyond a managed span.
    internal readonly ref struct PixelPackScope
    {
        private readonly GlDispatchTable _api;
        private readonly int _buffer, _fbo, _alignment, _rowLength, _rows, _pixels, _swap, _images, _imageHeight;

        internal PixelPackScope(GlDispatchTable api, bool layered = false)
        {
            _api = api;
            _buffer = api.GetInteger(PackBufferBinding);
            _fbo = api.GetInteger(ReadFramebufferBinding);
            _alignment = api.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT);
            _rowLength = api.GetInteger(PackRowLength);
            _rows = api.GetInteger(PackSkipRows);
            _pixels = api.GetInteger(PackSkipPixels);
            _swap = api.GetInteger(PackSwapBytes);
            _images = layered ? api.GetInteger(PackSkipImages) : 0;
            _imageHeight = layered ? api.GetInteger(PackImageHeight) : 0;
            if (_images != 0) api.PixelStorei(PackSkipImages, 0);
            if (_imageHeight != 0) api.PixelStorei(PackImageHeight, 0);
            if (_alignment != 1) api.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            if (_rowLength != 0) api.PixelStorei(PackRowLength, 0);
            if (_rows != 0) api.PixelStorei(PackSkipRows, 0);
            if (_pixels != 0) api.PixelStorei(PackSkipPixels, 0);
            if (_swap != 0) api.PixelStorei(PackSwapBytes, 0);
            if (_buffer != 0) api.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
        }

        public void Dispose()
        {
            _api.BindBuffer(GL_PIXEL_PACK_BUFFER, unchecked((uint)_buffer));
            _api.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, unchecked((uint)_fbo));
            if (_alignment != 1) _api.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, _alignment);
            if (_rowLength != 0) _api.PixelStorei(PackRowLength, _rowLength);
            if (_rows != 0) _api.PixelStorei(PackSkipRows, _rows);
            if (_pixels != 0) _api.PixelStorei(PackSkipPixels, _pixels);
            if (_swap != 0) _api.PixelStorei(PackSwapBytes, _swap);
            if (_images != 0) _api.PixelStorei(PackSkipImages, _images);
            if (_imageHeight != 0) _api.PixelStorei(PackImageHeight, _imageHeight);
        }
    }

    private long _queued, _completed, _dropped, _syncReads, _transferredBytes, _readTicks, _pollTicks, _copyTicks, _ageTicks;
    private int _highWater;
    internal OpenGlTransferMetrics Metrics => new(
        _queued, _completed, _dropped, _syncReads, _transferredBytes, _pendingQueue.Count, _highWater,
        ReservedBytes, Milliseconds(_readTicks), Milliseconds(_pollTicks), Milliseconds(_copyTicks), Milliseconds(_ageTicks));

    private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;

    private void RequireCompleteFramebuffer()
    {
        uint status = _gl.CheckFramebufferStatus(GlDispatchTable.GL_READ_FRAMEBUFFER);
        if (status != GlDispatchTable.GL_FRAMEBUFFER_COMPLETE)
            throw new InvalidOperationException($"OpenGL read framebuffer {_readFbo} is incomplete (0x{status:X}).");
    }

    internal const int PackRingSlotCount = 3;

    private struct PackSlot
    {
        public uint Buffer;
        public nint Fence;
        public long Bytes;
        public long CapacityBytes;
        public long QueuedAt;
        public OpenGlReadbackId Id;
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

    internal bool TryQueuePresentationReadback(GpuTextureHandle source, int width, int height) =>
        TryQueuePresentationReadback(source, new(0, 0, width, height));

    internal bool TryQueuePresentationReadback(GpuTextureHandle source, OpenGlReadbackId id)
    {
        int width = id.Width, height = id.Height;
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
        if (width > tex.Desc.Width || height > tex.Desc.Height)
            throw new ArgumentOutOfRangeException(nameof(id), "Readback exceeds the source texture.");
        using var saved = new PixelPackScope(_gl);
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

        _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, slot.Buffer);
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _readFbo);
        try
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            AttachReadColorOrDepth(GlDispatchTable.GL_COLOR_ATTACHMENT0, tex);
            _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
            RequireCompleteFramebuffer();
            var profiler = resources.Profiler is { IsFinalCopy: true } current ? current : null;
            profiler?.BeginTransfer(checked((int)bytes));
            long start = Stopwatch.GetTimestamp();
            _gl.ReadPixels(0, 0, width, height, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
            _readTicks += Stopwatch.GetTimestamp() - start;
            profiler?.EndTransfer();
            _gl.CheckError("Queue scene pixels into PBO", bytes);
            nint fence = _gl.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            if (fence == 0)
            {
                // The copy may still be queued. Retire the buffer name instead of
                // letting another request overwrite storage without a fence.
                _gl.DeleteBuffer(slot.Buffer);
                slot = default;
                _gl.CheckError("Create presentation PBO fence", bytes);
                throw new InvalidOperationException("OpenGL could not fence the requested frame.");
            }
            slot.Id = id;
            slot.QueuedAt = Stopwatch.GetTimestamp();
            slot.Fence = fence;
            _queued++;
            _highWater = Math.Max(_highWater, _pendingQueue.Count + 1);
            _pendingQueue.Enqueue(slotIndex);
            _nextWriteSlot = (slotIndex + 1) % PackRingSlotCount;
            _gl.Flush();
            return true;
        }
        finally
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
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

    internal bool TryCompletePresentationReadbackInto(Span<byte> destination, ulong timeoutNanoseconds = 0) =>
        TryCollect(null, destination, false, timeoutNanoseconds, false, out _);

    internal byte[]? TryCompletePresentationReadback(ulong timeoutNanoseconds = 0)
    {
        TryCollect(null, default, false, timeoutNanoseconds, true, out var pixels);
        return pixels;
    }

    internal bool TryCollect(OpenGlReadbackId? expected, Span<byte> destination, bool discard, ulong timeoutNanoseconds,
        bool allocate, out byte[]? pixels)
    {
        pixels = null;
        if (!_pendingQueue.TryPeek(out int index)) return false;
        ref var slot = ref _slots[index];
        if (expected.HasValue && slot.Id != expected.Value)
            throw new InvalidOperationException("OpenGL readback does not belong to the pending scene frame.");
        if (discard)
        {
            DiscardHead();
            return true;
        }
        if (!allocate && destination.Length < slot.Bytes)
            throw new ArgumentException($"Presentation readback requires {slot.Bytes} bytes.", nameof(destination));

        long start = Stopwatch.GetTimestamp();
        uint result = _gl.ClientWaitSync(slot.Fence, timeoutNanoseconds > 0 ? GL_SYNC_FLUSH_COMMANDS_BIT : 0, timeoutNanoseconds);
        long now = Stopwatch.GetTimestamp();
        _pollTicks += now - start;
        if (result == GL_TIMEOUT_EXPIRED) return false;
        if (result != GL_ALREADY_SIGNALED && result != GL_CONDITION_SATISFIED)
        {
            _gl.CheckError("Wait for scene PBO", slot.Bytes);
            throw new InvalidOperationException($"OpenGL presentation fence failed (0x{result:X}).");
        }

        _pendingQueue.Dequeue();
        _ageTicks = Math.Max(_ageTicks, now - slot.QueuedAt);
        try
        {
            if (allocate)
                destination = pixels = GC.AllocateUninitializedArray<byte>(checked((int)slot.Bytes));
            uint saved = unchecked((uint)_gl.GetInteger(PackBufferBinding));
            try
            {
                ReadBoundPresentPboInto(slot.Buffer, slot.Bytes, destination);
            }
            finally
            {
                _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, saved);
            }
            _copyTicks += Stopwatch.GetTimestamp() - now;
            _completed++;
            _transferredBytes += slot.Bytes;
            return true;
        }
        finally
        {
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
        while (_pendingQueue.Count > 0) DiscardHead();
    }

    private void DiscardHead()
    {
        // GL keeps the old storage alive for commands already issued. Retire
        // the name instead of waiting on a canceled frame or reusing its PBO.
        int index = _pendingQueue.Dequeue();
        ref var slot = ref _slots[index];
        _gl.DeleteSync(slot.Fence);
        _gl.DeleteBuffer(slot.Buffer);
        slot = default;
        _dropped++;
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

        using var saved = new PixelPackScope(_gl);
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
            RequireCompleteFramebuffer();
            _syncReads++;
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
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            if (depth)
            {
                _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            }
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
