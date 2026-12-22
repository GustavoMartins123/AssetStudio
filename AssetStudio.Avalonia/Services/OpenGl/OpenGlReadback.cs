using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe class OpenGlReadback(
    GlDispatchTable _gl, uint _readFbo, OpenGlResourceTable resources, OpenGlTextureUploader textures) : IDisposable
{
    internal const uint GL_PIXEL_PACK_BUFFER = 0x88EB;
    internal const uint GL_STREAM_READ = 0x88E1;
    internal const uint GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    internal const uint GL_SYNC_FLUSH_COMMANDS_BIT = 0x00000001;
    internal const uint GL_ALREADY_SIGNALED = 0x911A;
    internal const uint GL_TIMEOUT_EXPIRED = 0x911B;
    internal const uint GL_CONDITION_SATISFIED = 0x911C;
    private uint _presentPackBuffer;
    private nint _presentFence;
    private int _presentBytes;
    internal bool HasPendingPresentation => _presentFence != 0;
    internal int ReservedBytes => _presentPackBuffer == 0 ? 0 : _presentBytes;

    internal bool TryQueuePresentationReadback(GpuTextureHandle source, int width, int height)
    {
        if (HasPendingPresentation)
        {
            return false;
        }
        var tex = resources.GetTexture(source);
        int bytes = checked(width * height * 4);
        if (_presentPackBuffer == 0)
        {
            _presentPackBuffer = _gl.GenBuffer();
        }
        _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, _presentPackBuffer);
        _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, _readFbo);
        try
        {
            if (_presentBytes != bytes)
            {
                _gl.BufferData(GL_PIXEL_PACK_BUFFER, bytes, null, GL_STREAM_READ);
                _presentBytes = bytes;
            }
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, tex.Target, tex.GlTexture, 0);
            _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            _gl.ReadPixels(0, 0, width, height, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
            _gl.CheckError("Queue scene pixels into PBO");
            _presentFence = _gl.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            if (_presentFence == 0)
            {
                return false;
            }
            _gl.Flush();
            return true;
        }
        finally
        {
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0, GlDispatchTable.GL_TEXTURE_2D, 0, 0);
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        }
    }

    internal bool TryCompletePresentationReadbackInto(Span<byte> destination, ulong timeoutNanoseconds = 0)
    {
        if (!HasPendingPresentation)
        {
            return false;
        }
        if (destination.Length < _presentBytes)
        {
            throw new ArgumentException($"Presentation readback requires {_presentBytes} bytes.", nameof(destination));
        }
        uint flags = timeoutNanoseconds > 0 ? GL_SYNC_FLUSH_COMMANDS_BIT : 0u;
        uint result = _gl.ClientWaitSync(_presentFence, flags, timeoutNanoseconds);
        if (result == GL_TIMEOUT_EXPIRED)
        {
            return false;
        }
        try
        {
            if (result != GL_ALREADY_SIGNALED && result != GL_CONDITION_SATISFIED)
            {
                return false;
            }
            ReadBoundPresentPboInto(destination);
            return true;
        }
        finally
        {
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.DeleteSync(_presentFence);
            _presentFence = 0;
        }
    }

    internal byte[]? TryCompletePresentationReadback(ulong timeoutNanoseconds = 0)
    {
        if (!HasPendingPresentation)
        {
            return null;
        }
        uint flags = timeoutNanoseconds > 0 ? GL_SYNC_FLUSH_COMMANDS_BIT : 0u;
        uint result = _gl.ClientWaitSync(_presentFence, flags, timeoutNanoseconds);
        if (result == GL_TIMEOUT_EXPIRED)
        {
            return null;
        }
        try
        {
            if (result != GL_ALREADY_SIGNALED && result != GL_CONDITION_SATISFIED)
            {
                return null;
            }
            var pixels = GC.AllocateUninitializedArray<byte>(_presentBytes);
            ReadBoundPresentPboInto(pixels);
            return pixels;
        }
        finally
        {
            _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, 0);
            _gl.DeleteSync(_presentFence);
            _presentFence = 0;
        }
    }

    private void ReadBoundPresentPboInto(Span<byte> destination)
    {
        _gl.BindBuffer(GL_PIXEL_PACK_BUFFER, _presentPackBuffer);
        fixed (byte* ptr = destination)
        {
            _gl.GetBufferSubData(GL_PIXEL_PACK_BUFFER, 0, _presentBytes, ptr);
        }
        _gl.CheckError("Read completed scene PBO");
    }

    internal void CancelPendingPresentationReadback()
    {
        if (_presentFence != 0)
        {
            _gl.DeleteSync(_presentFence);
            _presentFence = 0;
        }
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
        var layout = format == tex.Desc.Format ? tex.Format : textures.ResolveTextureFormat(format, srgb: false, out _);
        int byteCount = checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        byte[]? result = null;
        if (allocate)
            destination = result = GC.AllocateUninitializedArray<byte>(byteCount);
        else if (destination.Length < byteCount)
            throw new ArgumentException($"Readback requires {byteCount} bytes.", nameof(destination));
        uint attachment = tex.Desc.Format switch
        {
            PreviewTextureFormat.Depth24Stencil8 => GlDispatchTable.GL_DEPTH_STENCIL_ATTACHMENT,
            PreviewTextureFormat.Depth32Float => GlDispatchTable.GL_DEPTH_ATTACHMENT,
            _ => GlDispatchTable.GL_COLOR_ATTACHMENT0
        };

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
            _gl.FramebufferTexture2D(GlDispatchTable.GL_READ_FRAMEBUFFER, attachment, tex.Target, tex.GlTexture, 0);
            _gl.ReadBuffer(depth ? GlDispatchTable.GL_NONE : GlDispatchTable.GL_COLOR_ATTACHMENT0);
            _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
            var profiler = resources.Profiler is { IsFinalCopy: true } current ? current : null;
            long readStart = 0;
            if (profiler != null)
            {
                profiler.BeginTransfer(byteCount);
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
            _gl.CheckError("ReadPixels");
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
            _gl.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
        }
    }


    public void Dispose()
    {
        CancelPendingPresentationReadback();
        if (_presentPackBuffer == 0) return;
        _gl.DeleteBuffer(_presentPackBuffer);
        _presentPackBuffer = 0;
        _presentBytes = 0;
    }
}
