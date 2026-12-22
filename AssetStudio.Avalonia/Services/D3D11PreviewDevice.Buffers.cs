using System;
using System.IO;
using System.Runtime.CompilerServices;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private readonly D3D11SlotTable<BufferResource> _buffers = new(64);
    private readonly D3D11SlotTable<ComputeBufferResource> _computeBuffers = new(8);
    private readonly D3D11SlotTable<AppendBufferResource> _appendBuffers = new(4);
    private readonly D3D11SlotTable<IndirectBufferResource> _indirectBuffers = new(8);

    private nint _indirectUploadBuffer;
    private int _indirectUploadCapacity;
    private int _indirectUploadOffset;
    private int _liveIndirectBufferCount;

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ActiveProfiler?.RecordUpload(initialData.Length);
        uint bindFlags = kind switch
        {
            PreviewBufferKind.Vertex => BindVertexBuffer,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => BindIndexBuffer,
            PreviewBufferKind.Constant => BindConstantBuffer,
            PreviewBufferKind.StructuredShaderResource => BindShaderResource,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        bool structured = kind == PreviewBufferKind.StructuredShaderResource;
        if (structured && (structureStride <= 0 || initialData.Length % structureStride != 0))
        {
            throw new InvalidDataException("Structured buffer requires a positive stride dividing the initial data length.");
        }
        bool dynamicBuffer = mutable && kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource;
        var desc = new BufferDesc
        {
            ByteWidth = checked((uint)initialData.Length),
            Usage = dynamicBuffer ? 2u : (mutable ? 0u : 1u),
            BindFlags = bindFlags,
            CpuAccess = dynamicBuffer ? 0x10000u : 0u,
            StructureStride = structured ? (uint)structureStride : 0u,
            MiscFlags = structured ? 0x40u : 0u
        };
        nint buffer;
        fixed (byte* data = initialData)
        {
            var initial = new SubresourceData { Data = data };
            buffer = CreateRawBuffer(desc, &initial);
        }
        nint shaderView = 0;
        int id;
        try
        {
            shaderView = structured ? CreateStructuredView(buffer, (uint)(initialData.Length / structureStride)) : 0;
            id = _buffers.Add(new BufferResource(buffer, shaderView, initialData.Length, dynamicBuffer, kind));
        }
        catch
        {
            _lifetime.ReleaseTracked(shaderView);
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _lifetime.TrackGpuMemory(initialData.Length);
        return new GpuBufferHandle(id);
    }

    public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize) =>
        CreateConstantBuffer(byteSize, dynamicWrite: false);

    internal GpuBufferHandle CreateConstantBuffer(int byteSize, bool dynamicWrite)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (byteSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteSize), "Constant buffer byte size must be positive.");
        }
        int aligned = checked((byteSize + 255) & ~255);
        var desc = new BufferDesc
        {
            ByteWidth = checked((uint)aligned),
            Usage = dynamicWrite ? 2u : 0u,
            BindFlags = BindConstantBuffer,
            CpuAccess = dynamicWrite ? 0x10000u : 0u,
            StructureStride = 0u,
            MiscFlags = 0u
        };
        nint buffer = CreateRawBuffer(desc);
        int id;
        try
        {
            id = _buffers.Add(new BufferResource(buffer, 0, aligned, dynamicWrite, PreviewBufferKind.Constant));
        }
        catch
        {
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _lifetime.TrackGpuMemory(aligned);
        return new GpuBufferHandle(id);
    }

    internal bool IsBufferDynamic(GpuBufferHandle handle) =>
        _buffers.TryGet(handle.Id, out var resource) && resource.IsDynamic;

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = GetBuffer(buffer);
        if (!resource.IsDynamic)
        {
            throw new InvalidOperationException("MapDynamicBuffer requires a mutable constant or structured dynamic buffer.");
        }
        bool allowNoOverwrite = noOverwrite && (resource.Kind == PreviewBufferKind.Constant
            ? Capabilities.SupportsMapNoOverwriteCb
            : _supportsMapNoOverwriteSrv);
        uint mapType = allowNoOverwrite ? 5u /* D3D11_MAP_WRITE_NO_OVERWRITE */ : 4u /* D3D11_MAP_WRITE_DISCARD */;
        MappedResource mapped = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, resource.Buffer, 0, mapType, 0, &mapped);
        Check(hr, "map a dynamic buffer");
        if (mapped.Data == null)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
            throw new InvalidOperationException("Direct3D 11 returned a null pointer while mapping a dynamic buffer.");
        }
        if (mapType == 4u && resource.Kind == PreviewBufferKind.Constant)
        {
            for (int i = 0; i < _boundCbs.Length; i++)
            {
                if (_boundCbs[i].Buffer == resource.Buffer)
                {
                    _boundCbs[i] = default;
                }
            }
        }
        return (nint)mapped.Data;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        var resource = GetBuffer(buffer);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        ActiveProfiler?.RecordUpload(data.Length);
        var resource = GetBuffer(buffer);
        if (resource.IsDynamic)
        {
            if (data.Length > resource.ByteWidth)
            {
                throw new ArgumentException($"Update data ({data.Length} bytes) exceeds the dynamic buffer size ({resource.ByteWidth} bytes).", nameof(data));
            }
            if (data.IsEmpty && resource.Kind != PreviewBufferKind.Constant)
            {
                return;
            }
            MappedResource mapped = default;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
                _context, resource.Buffer, 0, 4u /* D3D11_MAP_WRITE_DISCARD */, 0, &mapped);
            Check(hr, "map a dynamic buffer");
            try
            {
                if (mapped.Data == null)
                {
                    throw new InvalidOperationException("Direct3D 11 returned a null pointer while mapping a dynamic buffer.");
                }
                if (!data.IsEmpty)
                {
                    fixed (byte* bytes = data)
                    {
                        Buffer.MemoryCopy(bytes, mapped.Data, resource.ByteWidth, data.Length);
                    }
                }
                if (resource.Kind == PreviewBufferKind.Constant && data.Length < resource.ByteWidth)
                {
                    Unsafe.InitBlockUnaligned((byte*)mapped.Data + data.Length, 0, (uint)(resource.ByteWidth - data.Length));
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
            }
            return;
        }
        if (data.IsEmpty)
        {
            return;
        }
        if (data.Length > resource.ByteWidth)
        {
            throw new ArgumentException($"Update data ({data.Length} bytes) exceeds the buffer size ({resource.ByteWidth} bytes).", nameof(data));
        }
        fixed (byte* bytes = data)
        {
            if (data.Length == resource.ByteWidth || resource.Kind == PreviewBufferKind.Constant)
            {
                UpdateResource(resource.Buffer, bytes, 0);
            }
            else
            {
                var box = new D3D11Box
                {
                    Left = 0u,
                    Top = 0u,
                    Front = 0u,
                    Right = checked((uint)data.Length),
                    Bottom = 1u,
                    Back = 1u
                };
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, D3D11Box*, void*, uint, uint, void>)Slot(_context, 48))(
                    _context, resource.Buffer, 0u, &box, bytes, 0u, 0u);
            }
        }
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint count = checked((uint)elementCount);
        uint stride = checked((uint)elementStride);
        long byteWidth = checked((long)count * stride);
        nint buffer = 0, srv = 0, uav = 0;
        int id;
        try
        {
            buffer = CreateWritableBuffer(count, stride);
            srv = CreateStructuredView(buffer, count);
            uav = CreateUnorderedBufferView(buffer, count, flags: 0);
            id = _computeBuffers.Add(new ComputeBufferResource(buffer, srv, uav, checked((int)byteWidth)));
        }
        catch
        {
            _lifetime.ReleaseTracked(uav);
            _lifetime.ReleaseTracked(srv);
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _lifetime.TrackGpuMemory(byteWidth);
        return new GpuComputeBufferHandle(id);
    }

    public void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        if (handle.IsValid && _computeBuffers.Remove(handle.Id, out var resource))
        {
            if (resource.ShaderView != 0)
            {
                UnbindBoundSrvByView(resource.ShaderView);
            }
            if (resource.UnorderedView != 0)
            {
                UnbindBoundCsUavByView(resource.UnorderedView);
            }
            _lifetime.ReleaseTracked(resource.UnorderedView);
            _lifetime.ReleaseTracked(resource.ShaderView);
            _lifetime.ReleaseTracked(resource.Buffer);
            _lifetime.UntrackGpuMemory(resource.ByteWidth);
        }
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint count = checked((uint)capacity);
        uint stride = checked((uint)elementStride);
        long byteWidth = checked((long)count * stride + 16L);
        nint points = 0, indirect = 0, srv = 0, appendView = 0;
        int id;
        try
        {
            points = CreateWritableBuffer(count, stride);
            uint* args = stackalloc uint[] { 0, 1, 0, 0 };
            var initial = new SubresourceData { Data = args };
            indirect = CreateRawBuffer(new BufferDesc { ByteWidth = 16, MiscFlags = MiscDrawIndirectArgs }, &initial);
            srv = CreateStructuredView(points, count);
            appendView = CreateUnorderedBufferView(points, count, flags: 2 /* D3D11_BUFFER_UAV_FLAG_APPEND */);
            id = _appendBuffers.Add(new AppendBufferResource(points, srv, appendView, indirect, byteWidth));
        }
        catch
        {
            _lifetime.ReleaseTracked(appendView);
            _lifetime.ReleaseTracked(srv);
            _lifetime.ReleaseTracked(indirect);
            _lifetime.ReleaseTracked(points);
            throw;
        }
        _lifetime.TrackGpuMemory(byteWidth);
        return new GpuAppendBufferHandle(id);
    }

    public void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        if (!handle.IsValid || !_appendBuffers.Remove(handle.Id, out var resource))
            return;

        // The append output is always PS u1 (see SetRenderPass). Detach only
        // that slot, keeping the active RTV/DSV and unrelated descriptors intact.
        if (_hasBoundOmAppendUav && _boundOmAppendResource == resource.Buffer)
        {
            const uint keepRenderTargetsAndDepthStencil = uint.MaxValue;
            nint empty = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, keepRenderTargetsAndDepthStencil, null, 0, 1, 1, &empty, null);
            _shadowStats.OmSetRenderTargetsCalls++;
            _hasBoundOmAppendUav = false;
            _boundOmAppendResource = 0;
            _hasBoundTargets = _boundRtvCount > 0 || _boundDepth != 0;
        }
        ClearConflictingSrvs(resource.Buffer, -1, alsoUnbindRuntime: true);
        if (resource.ShaderView != 0)
        {
            UnbindBoundSrvByView(resource.ShaderView);
        }
        if (resource.AppendView != 0)
        {
            UnbindBoundCsUavByView(resource.AppendView);
        }

        // D3D11 keeps the underlying memory alive for commands already queued.
        // Releasing the application references requires neither a fence nor a flush.
        _lifetime.ReleaseTracked(resource.AppendView);
        _lifetime.ReleaseTracked(resource.ShaderView);
        _lifetime.ReleaseTracked(resource.DrawArguments);
        _lifetime.ReleaseTracked(resource.Buffer);
        _lifetime.UntrackGpuMemory(resource.ByteWidth);
    }

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (drawCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(drawCount), "Indirect draw count must be positive.");
        }
        uint uintCount = checked((uint)drawCount * 5u);
        uint byteWidth = checked(uintCount * 4u);
        nint buffer = 0, srv = 0, uav = 0;
        int id;
        try
        {
            buffer = CreateRawBuffer(new BufferDesc
            {
                ByteWidth = byteWidth,
                Usage = 0u, // D3D11_USAGE_DEFAULT
                BindFlags = BindShaderResource | BindUnorderedAccess,
                CpuAccess = 0u,
                MiscFlags = MiscDrawIndirectArgs,
                StructureStride = 0u
            });
            var srvDesc = new ShaderViewDesc { Format = DxgiR32Uint, Dimension = 1, MostDetailedMip = 0, MipLevels = uintCount };
            srv = CreateView(7, buffer, "create an indirect arguments shader resource view", &srvDesc);
            var uavDesc = new BufferUavDesc { Format = DxgiR32Uint, Dimension = 1, First = 0, Count = uintCount, Flags = 0 };
            uav = CreateView(8, buffer, "create an indirect arguments unordered access view", &uavDesc);
            id = _indirectBuffers.Add(new IndirectBufferResource(buffer, srv, uav, checked((int)byteWidth)));
        }
        catch
        {
            _lifetime.ReleaseTracked(uav);
            _lifetime.ReleaseTracked(srv);
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _liveIndirectBufferCount++;
        _lifetime.TrackGpuMemory(byteWidth);
        return new GpuIndirectBufferHandle(id);
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data) =>
        UpdateIndirectArgumentsBufferCore(argsBuffer, dstByteOffset: 0, data);

    internal void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset, ReadOnlySpan<uint> data)
    {
        if (commandOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commandOffset), "Indirect command offset must be non-negative.");
        }
        UpdateIndirectArgumentsBufferCore(argsBuffer, checked(commandOffset * 5 * sizeof(uint)), data);
    }

    private void UpdateIndirectArgumentsBufferCore(GpuIndirectBufferHandle argsBuffer, int dstByteOffset, ReadOnlySpan<uint> data)
    {
        int byteCount = checked(data.Length * sizeof(uint));
        ActiveProfiler?.RecordUpload(byteCount);
        if (data.IsEmpty)
        {
            return;
        }
        var resource = GetIndirectBuffer(argsBuffer);
        if (dstByteOffset < 0 || dstByteOffset + byteCount > resource.ByteWidth)
        {
            throw new ArgumentException($"Indirect argument update ([{dstByteOffset}, {dstByteOffset + byteCount})) exceeds buffer size ({resource.ByteWidth} bytes).", nameof(data));
        }

        EnsureIndirectUploadBuffer(byteCount);
        int alignedOffset = (_indirectUploadOffset + 15) & ~15;
        bool noOverwrite = alignedOffset > 0 && alignedOffset + byteCount <= _indirectUploadCapacity;
        int srcOffset = noOverwrite ? alignedOffset : 0;
        uint mapType = noOverwrite ? 5u /* D3D11_MAP_WRITE_NO_OVERWRITE */ : 4u /* D3D11_MAP_WRITE_DISCARD */;

        MappedResource mapped = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, _indirectUploadBuffer, 0, mapType, 0, &mapped);
        Check(hr, "map the indirect arguments upload buffer");
        try
        {
            if (mapped.Data == null)
            {
                throw new InvalidOperationException("Direct3D 11 returned a null pointer while mapping the indirect arguments upload buffer.");
            }
            fixed (uint* srcPtr = data)
            {
                Buffer.MemoryCopy(srcPtr, (byte*)mapped.Data + srcOffset, byteCount, byteCount);
            }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, _indirectUploadBuffer, 0);
        }

        var srcBox = new D3D11Box
        {
            Left = checked((uint)srcOffset),
            Top = 0u,
            Front = 0u,
            Right = checked((uint)(srcOffset + byteCount)),
            Bottom = 1u,
            Back = 1u
        };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46))(
            _context, resource.Buffer, 0u, checked((uint)dstByteOffset), 0u, 0u, _indirectUploadBuffer, 0u, &srcBox);
        _indirectUploadOffset = srcOffset + byteCount;
        _shadowStats.IndirectStagingCopies++;
    }

    private void EnsureIndirectUploadBuffer(int minByteCount)
    {
        if (_indirectUploadBuffer != 0 && minByteCount <= _indirectUploadCapacity)
        {
            return;
        }
        long desired = Math.Max(64L * 1024L, Math.Max((long)minByteCount * 4L, (long)_indirectUploadCapacity * 2L));
        int newCapacity = checked((int)((desired + 4095L) & ~4095L));
        ReleaseIndirectUploadBuffer();
        _indirectUploadBuffer = CreateRawBuffer(new BufferDesc
        {
            ByteWidth = checked((uint)newCapacity),
            Usage = 2u, // D3D11_USAGE_DYNAMIC (supports MAP_WRITE_NO_OVERWRITE + CopySubresourceRegion source)
            BindFlags = BindVertexBuffer,
            CpuAccess = 0x10000u, // D3D11_CPU_ACCESS_WRITE
            MiscFlags = 0u,
            StructureStride = 0u
        });
        _indirectUploadCapacity = newCapacity;
        _indirectUploadOffset = 0;
        _lifetime.TrackGpuMemory(newCapacity);
    }

    private void ReleaseIndirectUploadBuffer()
    {
        if (_indirectUploadBuffer != 0)
        {
            _lifetime.ReleaseTracked(_indirectUploadBuffer);
            _lifetime.UntrackGpuMemory(_indirectUploadCapacity);
            _indirectUploadBuffer = 0;
            _indirectUploadCapacity = 0;
            _indirectUploadOffset = 0;
        }
    }

    public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle)
    {
        if (handle.IsValid && _indirectBuffers.Remove(handle.Id, out var resource))
        {
            if (resource.ShaderView != 0)
            {
                UnbindBoundSrvByView(resource.ShaderView);
            }
            if (resource.UnorderedView != 0)
            {
                UnbindBoundCsUavByView(resource.UnorderedView);
            }
            _lifetime.ReleaseTracked(resource.UnorderedView);
            _lifetime.ReleaseTracked(resource.ShaderView);
            _lifetime.ReleaseTracked(resource.Buffer);
            _lifetime.UntrackGpuMemory(resource.ByteWidth);
            if (--_liveIndirectBufferCount <= 0)
            {
                _liveIndirectBufferCount = 0;
                ReleaseIndirectUploadBuffer();
            }
        }
    }

    private nint CreateStructuredView(nint buffer, uint count)
    {
        var desc = new ShaderViewDesc { Dimension = 1, MipLevels = count }; // BUFFER union: first element, number of elements.
        return CreateView(7, buffer, "create a structured buffer view", &desc);
    }

    private nint CreateRawBuffer(BufferDesc desc, SubresourceData* initialData = null)
    {
        nint buffer = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, BufferDesc*, SubresourceData*, nint*, int>)Slot(_device, 3);
        return Keep(create(_device, &desc, initialData, &buffer), buffer, "create a buffer");
    }

    private nint CreateWritableBuffer(uint count, uint stride) => CreateRawBuffer(new BufferDesc
    {
        ByteWidth = checked(count * stride),
        StructureStride = stride,
        BindFlags = 0x88,
        MiscFlags = 0x40 // Shader resource, unordered access and structured buffer.
    });

    private nint CreateUnorderedBufferView(nint buffer, uint count, uint flags)
    {
        var desc = new BufferUavDesc { Dimension = 1, Count = count, Flags = flags };
        return CreateView(8, buffer, "create the unordered buffer view", &desc);
    }

    private BufferResource GetBuffer(GpuBufferHandle handle) =>
        _buffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid buffer handle.");

    private ComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        _computeBuffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid compute buffer handle.");

    private AppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        _appendBuffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid append buffer handle.");

    private IndirectBufferResource GetIndirectBuffer(GpuIndirectBufferHandle handle) =>
        _indirectBuffers.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid indirect arguments buffer handle.");

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        if (handle.IsValid && _buffers.Remove(handle.Id, out var resource))
        {
            nint nullPtr = 0;
            uint zero = 0u;
            for (int i = 0; i < MaxShadowVertexStreams; i++)
            {
                if (_boundVbIds[i] == handle.Id)
                {
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context, 18))(
                        _context, (uint)i, 1, &nullPtr, &zero, &zero);
                    _boundVbIds[i] = 0;
                    _boundVbStrides[i] = 0;
                    _boundVbOffsets[i] = 0;
                }
            }
            if (_boundIbId == handle.Id)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, void>)Slot(_context, 19))(_context, 0, 0, 0);
                _boundIbId = 0;
                _boundIbOffset = 0;
                _boundIbFormat = 0;
            }
            for (int i = 0; i < _boundCbs.Length; i++)
            {
                if (_boundCbs[i].Buffer == resource.Buffer)
                {
                    int stage = i / ConstantBufferSlots;
                    int slot = i % ConstantBufferSlots;
                    _boundCbs[i] = default;
                    Bind(0, slot, ((ShaderPreviewProgramKind)stage) switch
                    {
                        ShaderPreviewProgramKind.Vertex => 7,
                        ShaderPreviewProgramKind.Geometry => 22,
                        ShaderPreviewProgramKind.Pixel => 16,
                        ShaderPreviewProgramKind.Compute => 71,
                        ShaderPreviewProgramKind.Hull => 62,
                        ShaderPreviewProgramKind.Domain => 66,
                        _ => throw new ArgumentOutOfRangeException(nameof(stage))
                    });
                }
            }
            if (resource.ShaderView != 0)
            {
                UnbindBoundSrvByView(resource.ShaderView);
            }
            _lifetime.ReleaseTracked(resource.ShaderView);
            _lifetime.ReleaseTracked(resource.Buffer);
            _lifetime.UntrackGpuMemory(resource.ByteWidth);
        }
    }

    private readonly record struct BufferResource(nint Buffer, nint ShaderView, int ByteWidth, bool IsDynamic, PreviewBufferKind Kind);
    private readonly record struct ComputeBufferResource(nint Buffer, nint ShaderView, nint UnorderedView, int ByteWidth);
    private readonly record struct AppendBufferResource(nint Buffer, nint ShaderView, nint AppendView, nint DrawArguments, long ByteWidth);
    private readonly record struct IndirectBufferResource(nint Buffer, nint ShaderView, nint UnorderedView, int ByteWidth);
}
