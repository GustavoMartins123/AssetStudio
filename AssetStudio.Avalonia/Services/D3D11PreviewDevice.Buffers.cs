#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private const long MinIndirectUploadCapacityBytes = 64L * 1024L;

    private readonly D3D11SlotTable<BufferResource> _buffers = new(64);
    private readonly D3D11SlotTable<ComputeBufferResource> _computeBuffers = new(8);
    private readonly D3D11SlotTable<AppendBufferResource> _appendBuffers = new(4);
    private readonly D3D11SlotTable<IndirectBufferResource> _indirectBuffers = new(8);
    private readonly Dictionary<BufferPoolKey, Stack<PooledBufferEntry>> _bufferPool = new();

    private nint _indirectUploadBuffer;
    private long _indirectUploadCapacity;
    private long _indirectUploadOffset;
    private long _indirectUploadPeakUsedBytes;
    private int _indirectUploadUndersizedTicks;
    private int _liveIndirectBufferCount;

    private static GpuMemoryCategory ClassifyBufferKind(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => GpuMemoryCategory.VertexBuffers,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => GpuMemoryCategory.IndexBuffers,
        PreviewBufferKind.Constant => GpuMemoryCategory.ConstantBuffers,
        PreviewBufferKind.StructuredShaderResource => GpuMemoryCategory.StorageBuffers,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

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
        uint usage = dynamicBuffer ? 2u : (mutable ? 0u : 1u);
        uint cpuAccess = dynamicBuffer ? 0x10000u : 0u;
        uint stride = structured ? (uint)structureStride : 0u;
        uint miscFlags = structured ? 0x40u : 0u;
        uint byteWidth = checked((uint)initialData.Length);
        var category = ClassifyBufferKind(kind);

        BufferPoolKey? poolKey = (usage is 0u or 2u) && !initialData.IsEmpty
            ? new BufferPoolKey(byteWidth, usage, bindFlags, cpuAccess, miscFlags, stride, structured)
            : null;
        if (poolKey.HasValue && TryPopPooledBuffer(poolKey.Value, out var pooled))
        {
            int reusedId;
            try
            {
                UploadPooledBufferInitialData(pooled.Buffer, pooled.ByteWidth, dynamicBuffer, kind, initialData);
                reusedId = _buffers.Add(new BufferResource(pooled.Buffer, pooled.ShaderView, pooled.ByteWidth, dynamicBuffer, kind, category, poolKey));
            }
            catch
            {
                _lifetime.UntrackPooledIdle(pooled.ByteWidth);
                ReleaseOrDefer(pooled.ShaderView);
                ReleaseOrDefer(pooled.Buffer, pooled.ByteWidth);
                throw;
            }
            _lifetime.UntrackPooledIdle(pooled.ByteWidth);
            _lifetime.TrackCategory(category, pooled.ByteWidth);
            return new GpuBufferHandle(reusedId);
        }

        var desc = new BufferDesc
        {
            ByteWidth = byteWidth,
            Usage = usage,
            BindFlags = bindFlags,
            CpuAccess = cpuAccess,
            StructureStride = stride,
            MiscFlags = miscFlags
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
            id = _buffers.Add(new BufferResource(buffer, shaderView, initialData.Length, dynamicBuffer, kind, category, poolKey));
        }
        catch
        {
            _lifetime.ReleaseTracked(shaderView);
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _lifetime.TrackCategory(category, initialData.Length);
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
        uint usage = dynamicWrite ? 2u : 0u;
        uint cpuAccess = dynamicWrite ? 0x10000u : 0u;
        var poolKey = new BufferPoolKey(checked((uint)aligned), usage, BindConstantBuffer, cpuAccess, 0u, 0u, HasShaderView: false);
        if (TryPopPooledBuffer(poolKey, out var pooled))
        {
            int reusedId;
            try
            {
                reusedId = _buffers.Add(new BufferResource(pooled.Buffer, 0, pooled.ByteWidth, dynamicWrite, PreviewBufferKind.Constant, GpuMemoryCategory.ConstantBuffers, poolKey));
            }
            catch
            {
                _lifetime.UntrackPooledIdle(pooled.ByteWidth);
                ReleaseOrDefer(pooled.Buffer, pooled.ByteWidth);
                throw;
            }
            _lifetime.UntrackPooledIdle(pooled.ByteWidth);
            _lifetime.TrackCategory(GpuMemoryCategory.ConstantBuffers, pooled.ByteWidth);
            return new GpuBufferHandle(reusedId);
        }

        var desc = new BufferDesc
        {
            ByteWidth = checked((uint)aligned),
            Usage = usage,
            BindFlags = BindConstantBuffer,
            CpuAccess = cpuAccess,
            StructureStride = 0u,
            MiscFlags = 0u
        };
        nint buffer = CreateRawBuffer(desc);
        int id;
        try
        {
            id = _buffers.Add(new BufferResource(buffer, 0, aligned, dynamicWrite, PreviewBufferKind.Constant, GpuMemoryCategory.ConstantBuffers, poolKey));
        }
        catch
        {
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _lifetime.TrackCategory(GpuMemoryCategory.ConstantBuffers, aligned);
        return new GpuBufferHandle(id);
    }

    private void UploadPooledBufferInitialData(nint buffer, int byteWidth, bool dynamicBuffer, PreviewBufferKind kind, ReadOnlySpan<byte> initialData)
    {
        if (dynamicBuffer)
        {
            MappedResource mapped = default;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
                _context, buffer, 0, 4u /* D3D11_MAP_WRITE_DISCARD */, 0, &mapped);
            Check(hr, "map a pooled dynamic buffer");
            try
            {
                if (mapped.Data == null)
                {
                    throw new InvalidOperationException("Direct3D 11 returned a null pointer while mapping a pooled dynamic buffer.");
                }
                if (!initialData.IsEmpty)
                {
                    fixed (byte* bytes = initialData)
                    {
                        Buffer.MemoryCopy(bytes, mapped.Data, byteWidth, initialData.Length);
                    }
                }
                if (kind == PreviewBufferKind.Constant && initialData.Length < byteWidth)
                {
                    Unsafe.InitBlockUnaligned((byte*)mapped.Data + initialData.Length, 0, (uint)(byteWidth - initialData.Length));
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, buffer, 0);
            }
            return;
        }

        fixed (byte* bytes = initialData)
        {
            UpdateResource(buffer, bytes, 0u);
        }
    }

    private bool TryPopPooledBuffer(BufferPoolKey key, out PooledBufferEntry entry)
    {
        if (_bufferPool.TryGetValue(key, out var stack) && stack.Count > 0)
        {
            entry = stack.Pop();
            if (stack.Count == 0)
            {
                _bufferPool.Remove(key);
            }
            return true;
        }
        entry = default;
        return false;
    }

    private void ReturnBufferToPool(BufferResource resource)
    {
        var key = resource.PoolKey!.Value;
        if (!_bufferPool.TryGetValue(key, out var stack))
        {
            stack = new Stack<PooledBufferEntry>(2);
            _bufferPool.Add(key, stack);
        }
        stack.Push(new PooledBufferEntry(resource.Buffer, resource.ShaderView, resource.ByteWidth, _maintenanceEpoch));
        _lifetime.TrackPooledIdle(resource.ByteWidth);
    }

    private (long ReclaimedBytes, int ReleasedCount) TrimBufferPool(long maxIdleEpochs, bool releaseImmediately)
    {
        if (_bufferPool.Count == 0)
        {
            return (0L, 0);
        }
        long reclaimedBytes = 0L;
        int releasedCount = 0;
        List<BufferPoolKey>? emptyKeys = null;
        List<PooledBufferEntry>? survivors = null;

        foreach (var (key, stack) in _bufferPool)
        {
            if (maxIdleEpochs <= 0L)
            {
                while (stack.Count > 0)
                {
                    var entry = stack.Pop();
                    _lifetime.UntrackPooledIdle(entry.ByteWidth);
                    if (ReleasePooledBufferEntry(entry, releaseImmediately))
                    {
                        reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, entry.ByteWidth);
                    }
                    releasedCount++;
                }
                (emptyKeys ??= []).Add(key);
                continue;
            }

            survivors?.Clear();
            while (stack.Count > 0)
            {
                var entry = stack.Pop();
                if (_maintenanceEpoch - entry.IdleSinceEpoch >= maxIdleEpochs)
                {
                    _lifetime.UntrackPooledIdle(entry.ByteWidth);
                    if (ReleasePooledBufferEntry(entry, releaseImmediately))
                    {
                        reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, entry.ByteWidth);
                    }
                    releasedCount++;
                }
                else
                {
                    (survivors ??= []).Add(entry);
                }
            }
            if (survivors != null && survivors.Count > 0)
            {
                for (int i = survivors.Count - 1; i >= 0; i--)
                {
                    stack.Push(survivors[i]);
                }
            }
            else
            {
                (emptyKeys ??= []).Add(key);
            }
        }

        if (emptyKeys != null)
        {
            for (int i = 0; i < emptyKeys.Count; i++)
            {
                _bufferPool.Remove(emptyKeys[i]);
            }
        }
        return (reclaimedBytes, releasedCount);
    }

    private bool ReleasePooledBufferEntry(PooledBufferEntry entry, bool releaseImmediately)
    {
        if (releaseImmediately || _disposed)
        {
            _lifetime.ReleaseTracked(entry.ShaderView);
            _lifetime.ReleaseTracked(entry.Buffer);
            return true;
        }
        _ = ReleaseOrDefer(entry.ShaderView);
        return ReleaseOrDefer(entry.Buffer, entry.ByteWidth);
    }

    private void GetBufferPoolStats(out long pooledBytes, out long largestEntryBytes, out int entryCount)
    {
        pooledBytes = 0L;
        largestEntryBytes = 0L;
        entryCount = 0;
        foreach (var stack in _bufferPool.Values)
        {
            foreach (var entry in stack)
            {
                pooledBytes = GpuMemoryMath.SaturatingAdd(pooledBytes, entry.ByteWidth);
                if (entry.ByteWidth > largestEntryBytes)
                {
                    largestEntryBytes = entry.ByteWidth;
                }
                entryCount++;
            }
        }
    }

    private void TagBufferCategoryCore(GpuBufferHandle handle, GpuMemoryCategory category)
    {
        if (!GpuMemoryCategoryInfo.IsValid(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown GPU memory category.");
        }
        if (!handle.IsValid || !_buffers.TryGet(handle.Id, out var resource) || resource.Category == category)
        {
            return;
        }
        _lifetime.ReclassifyCategory(resource.Category, category, resource.ByteWidth, oldIsComputeTexture: false, newIsComputeTexture: false);
        resource.Category = category;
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

    public void UnmapDynamicBuffer(GpuBufferHandle buffer) =>
        UnmapDynamicBufferCore(buffer, writtenBytes: -1);

    public void UnmapDynamicBuffer(GpuBufferHandle buffer, int writtenBytes) =>
        UnmapDynamicBufferCore(buffer, writtenBytes);

    private void UnmapDynamicBufferCore(GpuBufferHandle buffer, int writtenBytes)
    {
        var resource = GetBuffer(buffer);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, resource.Buffer, 0);
        int recorded = writtenBytes >= 0 ? Math.Min(writtenBytes, resource.ByteWidth) : resource.ByteWidth;
        if (recorded > 0)
        {
            ActiveProfiler?.RecordUpload(recorded);
        }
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
                _hasUnflushedCommands = true;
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
            id = _computeBuffers.Add(new ComputeBufferResource(buffer, srv, uav, byteWidth));
        }
        catch
        {
            _lifetime.ReleaseTracked(uav);
            _lifetime.ReleaseTracked(srv);
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _lifetime.TrackCategory(GpuMemoryCategory.ComputeResources, byteWidth, isComputeTexture: false);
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
            _lifetime.UntrackCategory(GpuMemoryCategory.ComputeResources, resource.ByteWidth, isComputeTexture: false);
            ReleaseOrDefer(resource.UnorderedView);
            ReleaseOrDefer(resource.ShaderView);
            ReleaseOrDefer(resource.Buffer, resource.ByteWidth);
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
        _lifetime.TrackCategory(GpuMemoryCategory.ComputeResources, byteWidth, isComputeTexture: false);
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

        _lifetime.UntrackCategory(GpuMemoryCategory.ComputeResources, resource.ByteWidth, isComputeTexture: false);
        ReleaseOrDefer(resource.AppendView);
        ReleaseOrDefer(resource.ShaderView);
        ReleaseOrDefer(resource.DrawArguments);
        ReleaseOrDefer(resource.Buffer, resource.ByteWidth);
    }

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (drawCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(drawCount), "Indirect draw count must be positive.");
        }
        uint uintCount = checked((uint)drawCount * 5u);
        long byteWidth = checked((long)uintCount * 4L);
        nint buffer = 0, srv = 0, uav = 0;
        int id;
        try
        {
            buffer = CreateRawBuffer(new BufferDesc
            {
                ByteWidth = checked((uint)byteWidth),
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
            id = _indirectBuffers.Add(new IndirectBufferResource(buffer, srv, uav, byteWidth));
        }
        catch
        {
            _lifetime.ReleaseTracked(uav);
            _lifetime.ReleaseTracked(srv);
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _liveIndirectBufferCount++;
        _lifetime.TrackCategory(GpuMemoryCategory.ComputeResources, byteWidth, isComputeTexture: false);
        return new GpuIndirectBufferHandle(id);
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data) =>
        UpdateIndirectArgumentsBufferCore(argsBuffer, dstByteOffset: 0L, data);

    internal void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset, ReadOnlySpan<uint> data)
    {
        if (commandOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commandOffset), "Indirect command offset must be non-negative.");
        }
        UpdateIndirectArgumentsBufferCore(argsBuffer, checked((long)commandOffset * 5L * sizeof(uint)), data);
    }

    private void UpdateIndirectArgumentsBufferCore(GpuIndirectBufferHandle argsBuffer, long dstByteOffset, ReadOnlySpan<uint> data)
    {
        long byteCount = checked((long)data.Length * sizeof(uint));
        ActiveProfiler?.RecordUpload((int)Math.Min(byteCount, int.MaxValue));
        if (data.IsEmpty)
        {
            return;
        }
        var resource = GetIndirectBuffer(argsBuffer);
        if (dstByteOffset < 0L || dstByteOffset + byteCount > resource.ByteWidth)
        {
            throw new ArgumentException($"Indirect argument update ([{dstByteOffset}, {dstByteOffset + byteCount})) exceeds buffer size ({resource.ByteWidth} bytes).", nameof(data));
        }

        EnsureIndirectUploadBuffer(byteCount);
        if (byteCount <= _indirectUploadCapacity / 4L)
        {
            _indirectUploadPeakUsedBytes = _indirectUploadUndersizedTicks == 0
                ? byteCount
                : Math.Max(_indirectUploadPeakUsedBytes, byteCount);
            _indirectUploadUndersizedTicks++;
        }
        else
        {
            _indirectUploadPeakUsedBytes = byteCount;
            _indirectUploadUndersizedTicks = 0;
        }

        long alignedOffset = (_indirectUploadOffset + 15L) & ~15L;
        bool noOverwrite = alignedOffset > 0L && byteCount <= _indirectUploadCapacity - alignedOffset;
        long srcOffset = noOverwrite ? alignedOffset : 0L;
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
        _hasUnflushedCommands = true;
        _shadowStats.IndirectStagingCopies++;
    }

    private void EnsureIndirectUploadBuffer(long minByteCount)
    {
        if (_indirectUploadBuffer != 0 && minByteCount <= _indirectUploadCapacity)
        {
            return;
        }
        long target = GpuBufferGrowthPolicy.ComputeBucketedCapacity(
            Math.Max(MinIndirectUploadCapacityBytes, minByteCount),
            _indirectUploadCapacity,
            minAlignment: 4096L);
        uint nativeCapacity = checked((uint)target);
        ReleaseIndirectUploadBuffer(releaseImmediately: false);
        _indirectUploadBuffer = CreateRawBuffer(new BufferDesc
        {
            ByteWidth = nativeCapacity,
            Usage = 2u, // D3D11_USAGE_DYNAMIC (supports MAP_WRITE_NO_OVERWRITE + CopySubresourceRegion source)
            BindFlags = BindVertexBuffer,
            CpuAccess = 0x10000u, // D3D11_CPU_ACCESS_WRITE
            MiscFlags = 0u,
            StructureStride = 0u
        });
        _indirectUploadCapacity = target;
        _indirectUploadOffset = 0L;
        _indirectUploadUndersizedTicks = 0;
        _lifetime.TrackCategory(GpuMemoryCategory.StagingBuffers, target);
    }

    private (long ReclaimedBytes, int ReleasedCount) ReleaseIndirectUploadBuffer(bool releaseImmediately)
    {
        if (_indirectUploadBuffer == 0)
        {
            return (0L, 0);
        }
        nint buffer = _indirectUploadBuffer;
        long capacity = _indirectUploadCapacity;
        _indirectUploadBuffer = 0;
        _indirectUploadCapacity = 0L;
        _indirectUploadOffset = 0L;
        _indirectUploadPeakUsedBytes = 0L;
        _indirectUploadUndersizedTicks = 0;
        _lifetime.UntrackCategory(GpuMemoryCategory.StagingBuffers, capacity);
        bool releasedNow;
        if (releaseImmediately || _disposed)
        {
            _lifetime.ReleaseTracked(buffer);
            releasedNow = true;
        }
        else
        {
            releasedNow = ReleaseOrDefer(buffer, capacity);
        }
        return (releasedNow ? capacity : 0L, 1);
    }

    private (long ReclaimedBytes, int ReleasedCount) ShrinkIndirectUploadBuffer(
        bool allowReleaseWhenUnused,
        bool forceShrink,
        bool releaseImmediately)
    {
        if (_indirectUploadBuffer == 0)
        {
            return (0L, 0);
        }
        if (allowReleaseWhenUnused && _liveIndirectBufferCount <= 0)
        {
            return ReleaseIndirectUploadBuffer(releaseImmediately);
        }
        if (_indirectUploadCapacity <= MinIndirectUploadCapacityBytes)
        {
            return (0L, 0);
        }
        bool shouldReleaseOversized =
            (forceShrink && _indirectUploadPeakUsedBytes <= _indirectUploadCapacity / 4L)
            || GpuBufferGrowthPolicy.ShouldShrinkOversized(_indirectUploadCapacity, _indirectUploadPeakUsedBytes, _indirectUploadUndersizedTicks, hysteresisFrames: 30);
        return shouldReleaseOversized ? ReleaseIndirectUploadBuffer(releaseImmediately) : (0L, 0);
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
            _lifetime.UntrackCategory(GpuMemoryCategory.ComputeResources, resource.ByteWidth, isComputeTexture: false);
            ReleaseOrDefer(resource.UnorderedView);
            ReleaseOrDefer(resource.ShaderView);
            ReleaseOrDefer(resource.Buffer, resource.ByteWidth);
            if (--_liveIndirectBufferCount <= 0)
            {
                _liveIndirectBufferCount = 0;
                _ = ReleaseIndirectUploadBuffer(releaseImmediately: false);
            }
        }
    }

    private nint CreateStructuredView(nint buffer, uint count)
    {
        var desc = new ShaderViewDesc { Dimension = 1, MipLevels = count }; // BUFFER union: first element, number of elements.
        return CreateView(7, buffer, "create a structured buffer view", &desc);
    }

    internal GpuBufferHandle CreateRawShaderResourceBuffer(ReadOnlySpan<byte> initialData, bool mutable = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (initialData.IsEmpty || (initialData.Length & 3) != 0)
        {
            throw new InvalidDataException("Raw shader resource buffer requires a non-empty 4-byte-aligned byte length.");
        }
        ActiveProfiler?.RecordUpload(initialData.Length);
        uint usage = mutable ? 2u : 1u;
        uint cpuAccess = mutable ? 0x10000u : 0u;
        const uint miscAllowRawViews = 0x20u;
        uint byteWidth = checked((uint)initialData.Length);
        var desc = new BufferDesc
        {
            ByteWidth = byteWidth,
            Usage = usage,
            BindFlags = BindShaderResource,
            CpuAccess = cpuAccess,
            StructureStride = 0u,
            MiscFlags = miscAllowRawViews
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
            var srvDesc = new ShaderViewDesc
            {
                Format = DxgiR32Typeless,
                Dimension = 11, // D3D11_SRV_DIMENSION_BUFFEREX
                MostDetailedMip = 0u,
                MipLevels = byteWidth >> 2,
                Reserved0 = 1u // D3D11_BUFFEREX_SRV_FLAG_RAW
            };
            shaderView = CreateView(7, buffer, "create a raw buffer shader resource view", &srvDesc);
            id = _buffers.Add(new BufferResource(buffer, shaderView, initialData.Length, mutable, PreviewBufferKind.StructuredShaderResource, GpuMemoryCategory.StorageBuffers, poolKey: null));
        }
        catch
        {
            _lifetime.ReleaseTracked(shaderView);
            _lifetime.ReleaseTracked(buffer);
            throw;
        }
        _lifetime.TrackCategory(GpuMemoryCategory.StorageBuffers, initialData.Length);
        return new GpuBufferHandle(id);
    }

    private nint CreateRawBuffer(BufferDesc desc, SubresourceData* initialData = null)
    {
        long requestedBytes = desc.ByteWidth;
        var create = (delegate* unmanaged[Stdcall]<nint, BufferDesc*, SubresourceData*, nint*, int>)Slot(_device, 3);
        nint buffer = 0;
        int hr = create(_device, &desc, initialData, &buffer);
        if (hr >= 0 && buffer != 0)
        {
            _lifetime.TrackResource(buffer);
            return buffer;
        }
        Release(buffer);
        if (IsOutOfMemory(hr) && TryRecoverFromOom(requestedBytes))
        {
            buffer = 0;
            hr = create(_device, &desc, initialData, &buffer);
            if (hr >= 0 && buffer != 0)
            {
                _lifetime.TrackResource(buffer);
                return buffer;
            }
            Release(buffer);
            return Keep(hr, 0, "create a buffer", requestedBytes, recoveryAttempted: true);
        }
        return Keep(hr, 0, "create a buffer", requestedBytes, recoveryAttempted: false);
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
            _lifetime.UntrackCategory(resource.Category, resource.ByteWidth, isComputeTexture: false);
            if (!_disposed && resource.PoolKey.HasValue)
            {
                ReturnBufferToPool(resource);
                return;
            }
            ReleaseOrDefer(resource.ShaderView);
            ReleaseOrDefer(resource.Buffer, resource.ByteWidth);
        }
    }

    private readonly record struct BufferPoolKey(
        uint ByteWidth,
        uint Usage,
        uint BindFlags,
        uint CpuAccess,
        uint MiscFlags,
        uint StructureStride,
        bool HasShaderView);

    private readonly record struct PooledBufferEntry(nint Buffer, nint ShaderView, int ByteWidth, long IdleSinceEpoch);

    private sealed class BufferResource(
        nint buffer,
        nint shaderView,
        int byteWidth,
        bool isDynamic,
        PreviewBufferKind kind,
        GpuMemoryCategory category,
        BufferPoolKey? poolKey)
    {
        public nint Buffer { get; } = buffer;
        public nint ShaderView { get; } = shaderView;
        public int ByteWidth { get; } = byteWidth;
        public bool IsDynamic { get; } = isDynamic;
        public PreviewBufferKind Kind { get; } = kind;
        public GpuMemoryCategory Category { get; set; } = category;
        public BufferPoolKey? PoolKey { get; } = poolKey;
    }

    private readonly record struct ComputeBufferResource(nint Buffer, nint ShaderView, nint UnorderedView, long ByteWidth);
    private readonly record struct AppendBufferResource(nint Buffer, nint ShaderView, nint AppendView, nint DrawArguments, long ByteWidth);
    private readonly record struct IndirectBufferResource(nint Buffer, nint ShaderView, nint UnorderedView, long ByteWidth);
}
