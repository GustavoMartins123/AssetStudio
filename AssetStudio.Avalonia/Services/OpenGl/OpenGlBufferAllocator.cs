using System;
using System.Buffers;
using AssetStudio.Avalonia.Services.Dxbc;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe class OpenGlBufferAllocator(
    GlDispatchTable _gl, GlslTargetProfile _profile, OpenGlResourceTable resources, bool supportsAppend)
{
    internal long UploadBytes { get; private set; }
    internal long StorageReplacements { get; private set; }

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        resources.Profiler?.RecordUpload(initialData.Length);
        UploadBytes += initialData.Length;
        uint target = MapBufferTarget(kind);
        uint usage = mutable ? GlDispatchTable.GL_DYNAMIC_DRAW : GlDispatchTable.GL_STATIC_DRAW;
        long byteSize = initialData.Length;
        if (byteSize <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(initialData), "Buffer byte length must be positive.");
        }

        bool needsTbo = kind == PreviewBufferKind.StructuredShaderResource && !_profile.SupportsShaderStorageBuffers;

        uint glBuffer = 0;
        long allocatedCapacity = byteSize;
        uint tboTexture = 0;

        if (mutable && !needsTbo && resources.TryRentBuffer(kind, byteSize, mutable, out var rented))
        {
            glBuffer = rented.GlBuffer;
            allocatedCapacity = rented.CapacityBytes;
            try
            {
                _gl.BindBuffer(target, glBuffer);
                try
                {
                    fixed (byte* ptr = initialData)
                    {
                        _gl.BufferSubData(target, 0, (nint)byteSize, ptr);
                    }
                    if (kind == PreviewBufferKind.Constant && byteSize < allocatedCapacity)
                    {
                        ZeroBoundBufferRange(target, byteSize, allocatedCapacity - byteSize);
                    }
                }
                finally
                {
                    _gl.BindBuffer(target, 0);
                }
                _gl.CheckError("CreateBuffer (pooled reuse)", byteSize);
            }
            catch
            {
                _gl.DeleteBuffer(glBuffer);
                glBuffer = 0;
                throw;
            }
        }

        if (glBuffer == 0)
        {
            bool recoveryAttempted = false;
            fixed (byte* srcPtr = initialData)
            {
                while (true)
                {
                    uint buf = _gl.GenBuffer();
                    uint tbo = 0;
                    try
                    {
                        _gl.BindBuffer(target, buf);
                        try
                        {
                            _gl.BufferData(target, (nint)byteSize, srcPtr, usage);
                        }
                        finally
                        {
                            _gl.BindBuffer(target, 0);
                        }
                        _gl.CheckError("CreateBuffer", byteSize);

                        if (needsTbo)
                        {
                            tbo = CreateBufferTexture(buf);
                        }

                        glBuffer = buf;
                        tboTexture = tbo;
                        buf = 0;
                        tbo = 0;
                        break;
                    }
                    catch (GpuMemoryAllocationException ex) when (recoveryAttempted)
                    {
                        throw OpenGlResourceTable.CreateRetryExhaustedException(ex, byteSize);
                    }
                    catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
                    {
                        if (tbo != 0) { _gl.DeleteTexture(tbo); tbo = 0; }
                        if (buf != 0) { _gl.DeleteBuffer(buf); buf = 0; }
                        if (!resources.TryRecoverFromOutOfMemory(byteSize))
                        {
                            throw;
                        }
                        recoveryAttempted = true;
                    }
                    finally
                    {
                        if (tbo != 0) _gl.DeleteTexture(tbo);
                        if (buf != 0) _gl.DeleteBuffer(buf);
                    }
                }
            }
            allocatedCapacity = byteSize;
        }

        try
        {
            byte[]? cpuShadow = (kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource) && !_profile.SupportsComputeShaders
                ? initialData.ToArray()
                : null;

            int id = resources.NextId();
            resources.Add(id, new GlBufferResource(
                glBuffer,
                tboTexture,
                kind,
                byteSize,
                structureStride,
                mutable,
                cpuShadow,
                allocatedCapacityBytes: allocatedCapacity));
            return new GpuBufferHandle(id);
        }
        catch
        {
            if (tboTexture != 0) _gl.DeleteTexture(tboTexture);
            if (glBuffer != 0) _gl.DeleteBuffer(glBuffer);
            throw;
        }
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        var resource = resources.GetBuffer(buffer);
        bool sparseConstants = resource.Mutable && resource.Kind == PreviewBufferKind.Constant;
        int prefix = sparseConstants ? data.LastIndexOfAnyExcept((byte)0) + 1 : data.Length;
        int uploadBytes = data.Length;
        uint target = MapBufferTarget(resource.Kind);
        uint usage = resource.Mutable ? GlDispatchTable.GL_DYNAMIC_DRAW : GlDispatchTable.GL_STATIC_DRAW;
        long requested = data.Length;
        long prevLogical = sparseConstants
            ? Math.Max(resource.ByteSize, resource.ConstantPrefixBytes)
            : resource.ByteSize;
        long capacity = Math.Max(resource.ByteSize, resource.AllocatedCapacityBytes);

        if (requested > capacity)
        {
            GrowBuffer(resource, target, usage, data, requested, capacity);
        }
        else
        {
            if (resource.Mutable)
            {
                if (requested <= capacity / 4L)
                {
                    resource.ConsecutiveUndersizedUpdates++;
                    resource.PeakRecentUsedBytes = resource.ConsecutiveUndersizedUpdates == 1
                        ? requested
                        : Math.Max(resource.PeakRecentUsedBytes, requested);
                }
                else
                {
                    resource.ConsecutiveUndersizedUpdates = 0;
                    resource.PeakRecentUsedBytes = requested;
                }
            }

            bool shrank = false;
            if (resource.Mutable &&
                GpuBufferGrowthPolicy.ShouldShrinkOversized(capacity, resource.PeakRecentUsedBytes, resource.ConsecutiveUndersizedUpdates))
            {
                long shrunkCapacity = GpuBufferGrowthPolicy.ComputeShrunkCapacity(capacity, resource.PeakRecentUsedBytes, 256L);
                if (shrunkCapacity < capacity && shrunkCapacity >= requested && shrunkCapacity > 0L && shrunkCapacity <= nint.MaxValue)
                {
                    uint replacement = _gl.GenBuffer();
                    if (replacement != 0)
                    {
                        uint oldBuffer = resource.GlBuffer;
                        uint tboTexture = resource.TboTexture;
                        bool tboReattached = false;
                        try
                        {
                            _gl.BindBuffer(target, replacement);
                            try
                            {
                                _gl.BufferData(target, (nint)shrunkCapacity, null, usage);
                                if (!data.IsEmpty)
                                {
                                    fixed (byte* ptr = data)
                                    {
                                        _gl.BufferSubData(target, 0, (nint)requested, ptr);
                                    }
                                }
                                if (resource.Kind == PreviewBufferKind.Constant && requested < shrunkCapacity)
                                {
                                    ZeroBoundBufferRange(target, requested, shrunkCapacity - requested);
                                }
                            }
                            finally
                            {
                                _gl.BindBuffer(target, 0);
                            }
                            _gl.CheckError("UpdateBuffer (shrink)", shrunkCapacity);

                            if (tboTexture != 0)
                            {
                                _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, tboTexture);
                                _gl.TexBuffer(GlDispatchTable.GL_TEXTURE_BUFFER, GlDispatchTable.GL_R32UI, replacement);
                                tboReattached = true;
                                _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, 0);
                                _gl.CheckError("UpdateBuffer (shrink TBO)");
                            }

                            resource.GlBuffer = replacement;
                            resource.AllocatedCapacityBytes = shrunkCapacity;
                            resource.ConsecutiveUndersizedUpdates = 0;
                            resource.PeakRecentUsedBytes = requested;
                            replacement = 0;
                            shrank = true;
                            StorageReplacements++;
                            resources.DeferRawBuffer(oldBuffer, capacity);
                        }
                        catch
                        {
                            if (tboReattached && tboTexture != 0)
                            {
                                try
                                {
                                    _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, tboTexture);
                                    _gl.TexBuffer(GlDispatchTable.GL_TEXTURE_BUFFER, GlDispatchTable.GL_R32UI, oldBuffer);
                                }
                                finally
                                {
                                    _gl.BindTexture(GlDispatchTable.GL_TEXTURE_BUFFER, 0);
                                }
                            }
                            _gl.DrainErrors();
                            shrank = false;
                        }
                        finally
                        {
                            if (replacement != 0)
                            {
                                _gl.DeleteBuffer(replacement);
                            }
                        }
                    }
                }
            }

            if (!shrank)
            {
                // Full instance arrays often end in unused zeroed entries. Cover the
                // previous prefix too so shortening a batch clears every old value.
                if (sparseConstants)
                    uploadBytes = (int)Math.Min(data.Length, Math.Max(prefix, resource.ConstantPrefixBytes));
                _gl.BindBuffer(target, resource.GlBuffer);
                try
                {
                    if (uploadBytes != 0)
                    {
                        fixed (byte* ptr = data)
                        {
                            _gl.BufferSubData(target, 0, uploadBytes, ptr);
                        }
                    }
                    if (resource.Kind == PreviewBufferKind.Constant && requested < prevLogical)
                    {
                        ZeroBoundBufferRange(target, requested, prevLogical - requested);
                    }
                }
                finally
                {
                    _gl.BindBuffer(target, 0);
                }
            }

            resource.ByteSize = requested;
        }

        resource.ConstantPrefixBytes = prefix;
        resources.Profiler?.RecordUpload(uploadBytes);
        UploadBytes += uploadBytes;

        // Stride-zero vertex streams are consumed as generic attributes. Once a
        // stream has been read, the next CPU update can refresh it without a GL readback.
        if (resource.ConstantReadbackCache is { } cached && cached.Length == data.Length)
            data.CopyTo(cached);
        else
            resource.ConstantReadbackCache = null;

        if (resource.CpuShadow != null || (!_profile.SupportsComputeShaders && resource.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource))
        {
            int shadowLen = checked((int)resource.ByteSize);
            if (resource.CpuShadow == null || resource.CpuShadow.Length < shadowLen)
            {
                var shadow = new byte[shadowLen];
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

    private void GrowBuffer(GlBufferResource resource, uint target, uint usage, ReadOnlySpan<byte> data, long requested, long capacity)
    {
        long newCapacity = GpuBufferGrowthPolicy.ComputeBucketedCapacity(requested, capacity, 256L);
        if (newCapacity <= 0L)
        {
            newCapacity = requested;
        }
        if (newCapacity > nint.MaxValue)
        {
            throw new OverflowException($"Requested buffer capacity {newCapacity} exceeds addressable memory.");
        }
        bool recoveryAttempted = false;
        fixed (byte* srcPtr = data)
        {
            while (true)
            {
                try
                {
                    _gl.BindBuffer(target, resource.GlBuffer);
                    try
                    {
                        if (newCapacity == requested)
                        {
                            _gl.BufferData(target, (nint)newCapacity, srcPtr, usage);
                        }
                        else
                        {
                            _gl.BufferData(target, (nint)newCapacity, null, usage);
                            if (requested > 0L)
                            {
                                _gl.BufferSubData(target, 0, (nint)requested, srcPtr);
                            }
                            if (resource.Kind == PreviewBufferKind.Constant && requested < newCapacity)
                            {
                                ZeroBoundBufferRange(target, requested, newCapacity - requested);
                            }
                        }
                    }
                    finally
                    {
                        _gl.BindBuffer(target, 0);
                    }
                    _gl.CheckError("UpdateBuffer (grow)", newCapacity);
                    break;
                }
                catch (GpuMemoryAllocationException ex) when (recoveryAttempted)
                {
                    throw OpenGlResourceTable.CreateRetryExhaustedException(ex, newCapacity);
                }
                catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
                {
                    if (!resources.TryRecoverFromOutOfMemory(newCapacity))
                    {
                        throw;
                    }
                    recoveryAttempted = true;
                }
            }
        }
        resource.AllocatedCapacityBytes = newCapacity;
        resource.ByteSize = requested;
        resource.ConsecutiveUndersizedUpdates = 0;
        resource.PeakRecentUsedBytes = requested;
        StorageReplacements++;
        // Redefining a store leaves the buffer name captured by existing VAOs intact.
        if (resource.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource)
            resources.GlBufferInvalidatedCallback?.Invoke(resource.GlBuffer);
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = resources.GetBuffer(buffer);
        uint target = MapBufferTarget(resource.Kind);
        long orphanBytes = Math.Max(resource.ByteSize, resource.AllocatedCapacityBytes);
        long mapBytes = resource.ByteSize;
        if (orphanBytes > nint.MaxValue || mapBytes > nint.MaxValue)
        {
            throw new OverflowException($"Buffer size {orphanBytes} exceeds addressable memory.");
        }

        void* mapped;
        _gl.BindBuffer(target, resource.GlBuffer);
        try
        {
            if (!noOverwrite)
            {
                // Queued draws can finish reading the previous store when the ring wraps.
                _gl.BufferData(target, (nint)orphanBytes, null, GlDispatchTable.GL_DYNAMIC_DRAW);
                _gl.CheckError("MapDynamicBuffer orphan", orphanBytes);
                resource.CpuShadow = null;
                resource.ConstantReadbackCache = null;
                resource.ConstantPrefixBytes = orphanBytes;
                StorageReplacements++;
            }
            const uint flags = GlDispatchTable.GL_MAP_WRITE_BIT | GlDispatchTable.GL_MAP_UNSYNCHRONIZED_BIT;
            mapped = _gl.MapBufferRange(target, 0, (nint)mapBytes, flags);
        }
        finally
        {
            _gl.BindBuffer(target, 0);
        }
        if (mapped == null)
        {
            _gl.CheckError("MapDynamicBuffer", mapBytes);
            throw new InvalidOperationException("OpenGL glMapBufferRange returned a null pointer.");
        }
        // A mapped write bypasses UpdateBuffer. Only CPU readers need a fresh copy.
        resource.ConstantPrefixBytes = Math.Max(resource.ConstantPrefixBytes, mapBytes);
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

        long byteSize = checked((long)elementCount * elementStride);
        if (byteSize > nint.MaxValue)
        {
            throw new OverflowException($"Compute buffer size {byteSize} exceeds addressable memory.");
        }

        uint target = _profile.SupportsShaderStorageBuffers ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER : GlDispatchTable.GL_TEXTURE_BUFFER;
        var (glBuffer, tboTexture) = resources.ExecuteWithOomRecovery(byteSize, () =>
        {
            uint buf = _gl.GenBuffer();
            uint tbo = 0;
            try
            {
                _gl.BindBuffer(target, buf);
                try
                {
                    _gl.BufferData(target, (nint)byteSize, null, GlDispatchTable.GL_DYNAMIC_COPY);
                    ZeroBoundBufferRange(target, 0L, byteSize);
                }
                finally
                {
                    _gl.BindBuffer(target, 0);
                }
                _gl.CheckError("CreateComputeBuffer", byteSize);

                tbo = !_profile.SupportsShaderStorageBuffers ? CreateBufferTexture(buf) : 0;
                return (buf, tbo);
            }
            catch
            {
                if (tbo != 0) _gl.DeleteTexture(tbo);
                if (buf != 0) _gl.DeleteBuffer(buf);
                throw;
            }
        });

        int id = resources.NextId();
        resources.Add(id, new GlComputeBufferResource(glBuffer, tboTexture, elementCount, elementStride, byteSize));
        return new GpuComputeBufferHandle(id);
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

        long byteSize = checked((long)capacity * elementStride);
        if (byteSize > nint.MaxValue)
        {
            throw new OverflowException($"Append buffer size {byteSize} exceeds addressable memory.");
        }

        var (dataBuffer, counterBuffer) = resources.ExecuteWithOomRecovery(OpenGlMemoryMath.SaturatingAdd(byteSize, sizeof(uint)), () =>
        {
            uint dataBuf = _gl.GenBuffer();
            uint counterBuf = 0;
            try
            {
                try
                {
                    _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, dataBuf);
                    _gl.BufferData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, (nint)byteSize, null, GlDispatchTable.GL_DYNAMIC_COPY);

                    uint zero = 0;
                    counterBuf = _gl.GenBuffer();
                    _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, counterBuf);
                    _gl.BufferData(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, sizeof(uint), &zero, GlDispatchTable.GL_DYNAMIC_COPY);
                }
                finally
                {
                    _gl.BindBuffer(GlDispatchTable.GL_SHADER_STORAGE_BUFFER, 0);
                }
                _gl.CheckError("CreateAppendBuffer", byteSize);
                return (dataBuf, counterBuf);
            }
            catch
            {
                if (counterBuf != 0) _gl.DeleteBuffer(counterBuf);
                if (dataBuf != 0) _gl.DeleteBuffer(dataBuf);
                throw;
            }
        });

        int id = resources.NextId();
        resources.Add(id, new GlAppendBufferResource(dataBuffer, counterBuffer, capacity, elementStride));
        return new GpuAppendBufferHandle(id);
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

    private void ZeroBoundBufferRange(uint target, long startOffset, long byteCount)
    {
        if (byteCount <= 0L)
        {
            return;
        }
        const int maxChunkBytes = 65536;
        int chunkLen = (int)Math.Min(byteCount, maxChunkBytes);
        byte[] zeros = ArrayPool<byte>.Shared.Rent(chunkLen);
        try
        {
            zeros.AsSpan(0, chunkLen).Clear();
            long offset = startOffset;
            long remaining = byteCount;
            fixed (byte* ptr = zeros)
            {
                while (remaining > 0L)
                {
                    int writeLen = (int)Math.Min(remaining, chunkLen);
                    _gl.BufferSubData(target, (nint)offset, writeLen, ptr);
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
        // GL_ELEMENT_ARRAY_BUFFER changes the current VAO and requires one in core contexts.
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => GlDispatchTable.GL_COPY_WRITE_BUFFER,
        PreviewBufferKind.Constant => GlDispatchTable.GL_UNIFORM_BUFFER,
        PreviewBufferKind.StructuredShaderResource => _profile.SupportsShaderStorageBuffers
            ? GlDispatchTable.GL_SHADER_STORAGE_BUFFER
            : GlDispatchTable.GL_TEXTURE_BUFFER,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
