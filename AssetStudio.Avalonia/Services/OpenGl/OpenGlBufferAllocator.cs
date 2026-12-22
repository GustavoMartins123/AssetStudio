using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe class OpenGlBufferAllocator(
    GlDispatchTable _gl, GlslTargetProfile _profile, OpenGlResourceTable resources, bool supportsAppend)
{
    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        resources.Profiler?.RecordUpload(initialData.Length);
        uint target = MapBufferTarget(kind);
        uint usage = mutable ? GlDispatchTable.GL_DYNAMIC_DRAW : GlDispatchTable.GL_STATIC_DRAW;
        int byteSize = initialData.Length;
        if (byteSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialData), "Buffer byte length must be positive.");
        }

        uint glBuffer = _gl.GenBuffer();
        uint tboTexture = 0;
        try
        {
            _gl.BindBuffer(target, glBuffer);
            try
            {
                fixed (byte* ptr = initialData)
                {
                    _gl.BufferData(target, byteSize, ptr, usage);
                }
            }
            finally
            {
                _gl.BindBuffer(target, 0);
            }
            _gl.CheckError("CreateBuffer");

            if (kind == PreviewBufferKind.StructuredShaderResource && !_profile.SupportsShaderStorageBuffers)
            {
                tboTexture = CreateBufferTexture(glBuffer);
            }

            byte[]? cpuShadow = (kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource) && !_profile.SupportsComputeShaders
                ? initialData.ToArray()
                : null;

            int id = resources.NextId();
            resources.Add(id, new GlBufferResource(glBuffer, tboTexture, kind, byteSize, structureStride, mutable, cpuShadow));
            return new GpuBufferHandle(id);
        }
        catch
        {
            if (tboTexture != 0) _gl.DeleteTexture(tboTexture);
            _gl.DeleteBuffer(glBuffer);
            throw;
        }
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        resources.Profiler?.RecordUpload(data.Length);
        var resource = resources.GetBuffer(buffer);
        uint target = MapBufferTarget(resource.Kind);
        _gl.BindBuffer(target, resource.GlBuffer);
        try
        {
            if (data.Length <= resource.ByteSize)
            {
                if (!data.IsEmpty)
                {
                    fixed (byte* ptr = data)
                    {
                        _gl.BufferSubData(target, 0, data.Length, ptr);
                    }
                }
                if (resource.Kind == PreviewBufferKind.Constant && data.Length < resource.ByteSize)
                {
                    ZeroBoundBufferRange(target, data.Length, resource.ByteSize - data.Length);
                }
            }
            else
            {
                fixed (byte* ptr = data)
                {
                    _gl.BufferData(target, data.Length, ptr, resource.Mutable ? GlDispatchTable.GL_DYNAMIC_DRAW : GlDispatchTable.GL_STATIC_DRAW);
                }
                resource.ByteSize = data.Length;
            }
        }
        finally
        {
            _gl.BindBuffer(target, 0);
        }
        resource.ConstantReadbackCache = null;

        if (resource.CpuShadow != null || (!_profile.SupportsComputeShaders && resource.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource))
        {
            if (resource.CpuShadow == null || resource.CpuShadow.Length < resource.ByteSize)
            {
                var shadow = new byte[resource.ByteSize];
                data.CopyTo(shadow);
                resource.CpuShadow = shadow;
            }
            else
            {
                data.CopyTo(resource.CpuShadow);
                if (resource.Kind == PreviewBufferKind.Constant && data.Length < resource.CpuShadow.Length)
                {
                    resource.CpuShadow.AsSpan(data.Length).Clear();
                }
            }
        }
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = resources.GetBuffer(buffer);
        uint target = MapBufferTarget(resource.Kind);
        void* mapped;
        _gl.BindBuffer(target, resource.GlBuffer);
        try
        {
            if (!noOverwrite)
            {
                // Queued draws can finish reading the previous store when the ring wraps.
                _gl.BufferData(target, resource.ByteSize, null, GlDispatchTable.GL_DYNAMIC_DRAW);
                _gl.CheckError("MapDynamicBuffer orphan");
            }
            const uint flags = GlDispatchTable.GL_MAP_WRITE_BIT | GlDispatchTable.GL_MAP_UNSYNCHRONIZED_BIT;
            mapped = _gl.MapBufferRange(target, 0, resource.ByteSize, flags);
        }
        finally
        {
            _gl.BindBuffer(target, 0);
        }
        if (mapped == null)
        {
            throw new InvalidOperationException("OpenGL glMapBufferRange returned a null pointer.");
        }
        // A mapped write bypasses UpdateBuffer. Only CPU readers need a fresh copy.
        resource.CpuShadow = null;
        resource.ConstantReadbackCache = null;
        return (nint)mapped;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        var resource = resources.GetBuffer(buffer);
        uint target = MapBufferTarget(resource.Kind);
        _gl.BindBuffer(target, resource.GlBuffer);
        byte valid;
        try
        {
            valid = _gl.UnmapBuffer(target);
        }
        finally
        {
            _gl.BindBuffer(target, 0);
        }
        if (valid == 0)
            throw new InvalidOperationException("OpenGL reported invalid buffer data after unmapping.");
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        if (elementCount <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(elementCount), "Compute buffer count and stride must be positive.");
        }

        int byteSize = checked(elementCount * elementStride);
        uint glBuffer = _gl.GenBuffer();
        uint tboTexture = 0;
        try
        {
            uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
            _gl.BindBuffer(target, glBuffer);
            try
            {
                _gl.BufferData(target, byteSize, null, GlDispatchTable.GL_DYNAMIC_COPY);
                ZeroBoundBufferRange(target, 0, byteSize);
            }
            finally
            {
                _gl.BindBuffer(target, 0);
            }
            _gl.CheckError("CreateComputeBuffer");

            tboTexture = !_profile.SupportsShaderStorageBuffers ? CreateBufferTexture(glBuffer) : 0;
            int id = resources.NextId();
            resources.Add(id, new GlComputeBufferResource(glBuffer, tboTexture, elementCount, elementStride, byteSize));
            return new GpuComputeBufferHandle(id);
        }
        catch
        {
            if (tboTexture != 0) _gl.DeleteTexture(tboTexture);
            _gl.DeleteBuffer(glBuffer);
            throw;
        }
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        if (!supportsAppend)
        {
            throw new NotSupportedException("This OpenGL context does not support fragment shader append structured buffers (requires OpenGL 4.3+ SSBO/image support).");
        }
        if (capacity <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Append buffer capacity and stride must be positive.");
        }

        int byteSize = checked(capacity * elementStride);
        uint dataBuffer = _gl.GenBuffer();
        uint counterBuffer = 0;
        try
        {
            try
            {
                _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, dataBuffer);
                _gl.BufferData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, byteSize, null, GlDispatchTable.GL_DYNAMIC_COPY);

                uint zero = 0;
                counterBuffer = _gl.GenBuffer();
                _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, counterBuffer);
                _gl.BufferData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, sizeof(uint), &zero, GlDispatchTable.GL_DYNAMIC_COPY);
            }
            finally
            {
                _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0);
            }
            _gl.CheckError("CreateAppendBuffer");

            int id = resources.NextId();
            resources.Add(id, new GlAppendBufferResource(dataBuffer, counterBuffer, capacity, elementStride));
            return new GpuAppendBufferHandle(id);
        }
        catch
        {
            if (counterBuffer != 0) _gl.DeleteBuffer(counterBuffer);
            _gl.DeleteBuffer(dataBuffer);
            throw;
        }
    }

    internal uint CreateBufferTexture(uint glBuffer)
    {
        uint tex = _gl.GenTexture();
        try
        {
            _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, tex);
            try
            {
                _gl.TexBuffer(GlDispatchTable.GL_TEXTURE_BUFFER, GlDispatchTable.GL_R32UI, glBuffer);
            }
            finally
            {
                _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, 0);
            }
            _gl.CheckError("CreateBufferTexture");
            return tex;
        }
        catch
        {
            _gl.DeleteTexture(tex);
            throw;
        }
    }

    private void ZeroBoundBufferRange(uint target, int startOffset, int byteCount)
    {
        if (byteCount <= 0)
        {
            return;
        }
        const int maxChunkBytes = 65536;
        int chunkLen = Math.Min(byteCount, maxChunkBytes);
        byte[] zeros = ArrayPool<byte>.Shared.Rent(chunkLen);
        try
        {
            zeros.AsSpan(0, chunkLen).Clear();
            int offset = startOffset;
            int remaining = byteCount;
            fixed (byte* ptr = zeros)
            {
                while (remaining > 0)
                {
                    int writeLen = Math.Min(remaining, chunkLen);
                    _gl.BufferSubData(target, offset, writeLen, ptr);
                    offset += writeLen;
                    remaining -= writeLen;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeros);
        }
    }

    private uint MapBufferTarget(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => GlDispatchTable.GL_ARRAY_BUFFER,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => GlDispatchTable.GL_ELEMENT_ARRAY_BUFFER,
        PreviewBufferKind.Constant => GlDispatchTable.GL_UNIFORM_BUFFER,
        PreviewBufferKind.StructuredShaderResource => _profile.SupportsShaderStorageBuffers
            ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER
            : GlDispatchTable.GL_TEXTURE_BUFFER,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

}
