using System;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe partial class OpenGlPreviewDevice : IPreviewComputeReadback
{
    void IPreviewComputeReadback.ValidateComputeRange(uint groups, uint threads, int byteSize)
    {
        if (!UsesNativeGlCompute) throw new NotSupportedException("A native OpenGL compute pipeline is required.");
        var read = (delegate* unmanaged<uint, uint, int*, void>)_context.GetProcAddress("glGetIntegeri_v");
        if (read == null) throw new NotSupportedException("OpenGL compute limits are unavailable.");
        const uint maxGroups = 0x91BE, maxSize = 0x91BF, maxInvocations = 0x90EB, maxBlockSize = 0x90DE;
        int count = 0, size = 0;
        read(maxGroups, 0, &count);
        read(maxSize, 0, &size);
        if (groups == 0 || threads == 0 || byteSize <= 0 || groups > count || threads > size ||
            threads > _gl.GetInteger(maxInvocations) || byteSize > _gl.GetInteger(maxBlockSize))
            throw new NotSupportedException($"OpenGL compute limits exceeded ({groups} × {threads}, {byteSize} bytes).");
        _gl.CheckError("Compute limits", byteSize);
    }

    void IPreviewComputeReadback.WriteComputeBuffer(GpuComputeBufferHandle handle, ReadOnlySpan<byte> data)
    {
        var resource = _resources.GetComputeBuffer(handle);
        if (data.Length != resource.ByteSize)
            throw new ArgumentException("Compute upload size must match the complete buffer.", nameof(data));
        const uint target = GlDispatchTable.GL_COPY_WRITE_BUFFER;
        uint previous = (uint)_gl.GetInteger(target);
        try
        {
            if (_gl.MemoryBarrier != null) _gl.MemoryBarrier(GlDispatchTable.GL_BUFFER_UPDATE_BARRIER_BIT);
            _gl.BindBuffer(target, resource.GlBuffer);
            fixed (byte* source = data)
                _gl.BufferSubData(target, 0, data.Length, source);
            _gl.CheckError("Compute buffer upload", resource.ByteSize);
        }
        finally { _gl.BindBuffer(target, previous); }
    }

    byte[] IPreviewComputeReadback.ReadComputeBuffer(GpuComputeBufferHandle handle)
    {
        var resource = _resources.GetComputeBuffer(handle);
        const uint target = GlDispatchTable.GL_COPY_READ_BUFFER;
        uint previous = (uint)_gl.GetInteger(target);
        try
        {
            if (_gl.MemoryBarrier != null) _gl.MemoryBarrier(GlDispatchTable.GL_BUFFER_UPDATE_BARRIER_BIT);
            var bytes = ReadGlBufferBytes(resource.GlBuffer, resource.ByteSize);
            _gl.CheckError("Compute buffer readback", resource.ByteSize);
            return bytes;
        }
        finally { _gl.BindBuffer(target, previous); }
    }
}
