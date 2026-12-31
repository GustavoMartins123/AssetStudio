using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice : IPreviewComputeReadback
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct ResourceDesc
    {
        internal int Dimension;
        internal ulong Alignment, Width;
        internal uint Height;
        internal ushort DepthOrArray, Mips;
        internal int Format, Samples, Quality, Layout, Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct Barrier
    {
        [FieldOffset(0)] internal int Type;
        [FieldOffset(8)] internal nint Resource;
        [FieldOffset(16)] internal int Subresource;
        [FieldOffset(16)] internal nint AliasAfter;
        [FieldOffset(20)] internal int Before;
        [FieldOffset(24)] internal int After;
    }

    private sealed class Resource
    {
        internal nint Ptr, Counter, Map;
        internal ulong Address, StateSubmission, CounterSubmission = ulong.MaxValue;
        internal int Stride, Format, TargetFormat, State;
        internal int[]? Substates;
        internal long Size;
        internal bool Mutable, Mapping;
        internal PreviewBufferKind Kind;
        internal GpuMemoryCategory Category;
        internal PreviewTextureDesc Texture;
        internal ResourceDesc Desc;
        internal Placement? Placement;
        internal Dictionary<(int Slice, int Mip), nint>? Targets;
        internal bool IsBuffer => Desc.Dimension == 1;
    }

    private const int GenericRead = 0xac3, CopyDestination = 0x400, CopySource = 0x800;
    private readonly Dictionary<int, Resource> _resources = [];
    private readonly long[] _bytesByCategory = new long[GpuMemoryCategoryInfo.Count];
    private long _stagingBytes, _mappedBytes;
    private Func<long, long>? _evict;

    public void RegisterOomEvictionCallback(Func<long, long>? callback) => _evict = callback;

    public void TagBufferCategory(GpuBufferHandle buffer, GpuMemoryCategory category) => Tag(Get(buffer.Id), category, true);
    public void TagTextureCategory(GpuTextureHandle texture, GpuMemoryCategory category) => Tag(Get(texture.Id), category, false);

    private void Tag(Resource resource, GpuMemoryCategory category, bool buffer)
    {
        if (!GpuMemoryCategoryInfo.IsValid(category) || resource.IsBuffer != buffer)
            throw new ArgumentException("Invalid D3D12 memory category or resource type.");
        if (category == resource.Category) return;
        _bytesByCategory[(int)resource.Category] -= resource.Size;
        resource.Category = category;
        _bytesByCategory[(int)category] += resource.Size;
    }

    private Resource Get(int id) => _resources.TryGetValue(id, out var resource) ? resource :
        throw new InvalidOperationException($"Invalid or retired D3D12 resource {id}.");

    private int Register(Resource resource)
    {
        int id = NextId();
        _resources.Add(id, resource);
        resource.Category = resource.IsBuffer ? resource.Kind switch
        {
            PreviewBufferKind.Vertex => GpuMemoryCategory.VertexBuffers,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => GpuMemoryCategory.IndexBuffers,
            PreviewBufferKind.Constant => GpuMemoryCategory.ConstantBuffers,
            _ => GpuMemoryCategory.StorageBuffers
        } : (resource.Desc.Flags & 2) != 0 ? GpuMemoryCategory.DepthBuffers
            : (resource.Desc.Flags & 1) != 0 ? GpuMemoryCategory.RenderTargets : GpuMemoryCategory.Textures;
        _bytesByCategory[(int)resource.Category] += resource.Size;
        return id;
    }

    private void Remove(int id)
    {
        if (id == 0) return;
        if (!_resources.Remove(id, out var resource)) throw new InvalidOperationException($"Retired D3D12 resource {id}.");
        _bytesByCategory[(int)resource.Category] -= resource.Size;
        if (resource.Map != 0) _mappedBytes -= resource.Size;
        if (_recording != null || _submitted != 0)
            (_recording ?? _frames[(_cursor + _frames.Length - 1) % _frames.Length]).RetiredBytes += resource.Size;
        Destroy(resource);
    }

    private void Destroy(Resource r)
    {
        if (r.Targets != null)
            foreach (nint heap in r.Targets.Values) Retire(heap);
        Retire(r.Counter);
        Retire(r.Ptr);
        if (r.Placement is { } placed)
        {
            if (_disposed || _recording == null && _submitted == 0) placed.Return();
            else (_recording ?? _frames[(_cursor + _frames.Length - 1) % _frames.Length]).Intervals.Add(placed);
        }
    }

    public void DestroyBuffer(GpuBufferHandle buffer) => Remove(buffer.Id);
    public void DestroyComputeBuffer(GpuComputeBufferHandle buffer) => Remove(buffer.Id);
    public void DestroyAppendBuffer(GpuAppendBufferHandle buffer) => Remove(buffer.Id);
    public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle) => Remove(handle.Id);
    public void DestroyTexture(GpuTextureHandle texture) => Remove(texture.Id);

    public GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics()
    {
        long pending = 0;
        foreach (var frame in _frames) if (frame != null) pending += frame.RetiredBytes;
        var metrics = new GpuMemoryCategoryBreakdown(StagingBuffersBytes: _stagingBytes,
            PersistentlyMappedBytes: _mappedBytes, DeferredRetirementBytes: pending);
        foreach (var category in GpuMemoryCategoryInfo.All)
            if (_bytesByCategory[(int)category] != 0)
                metrics = metrics.WithCategoryDelta(category, _bytesByCategory[(int)category]);
        return metrics;
    }

    private static ResourceDesc BufferDesc(long bytes, bool uav = false) =>
        new() { Dimension = 1, Width = checked((ulong)bytes), Height = 1, DepthOrArray = 1, Mips = 1,
            Layout = 1, Samples = 1, Flags = uav ? 4 : 0 };

    private nint Committed(ResourceDesc desc, int heap, int state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int* properties = stackalloc int[] { heap, 0, 0, 1, 1 };
        Guid iid = new("696442be-a72e-4059-bc79-5b5c98040fad");
        nint result = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, int*, uint, ResourceDesc*, int, void*, Guid*, nint*, int>)V(_device)[27];
        int hr = create(_device, properties, 0, &desc, state, null, &iid, &result);
        if (hr < 0)
        {
            var budget = QueryMemoryBudget();
            if (hr == unchecked((int)0x8007000e))
            {
                long* allocation = stackalloc long[2];
                ((delegate* unmanaged[Stdcall]<nint, long*, uint, uint, ResourceDesc*, long*>)V(_device)[25])
                    (_device, allocation, 0, 1, &desc);
                if (allocation[0] > 0 && ReclaimForAllocation(allocation[0], ref budget))
                {
                    hr = create(_device, properties, 0, &desc, state, null, &iid, &result);
                    if (hr >= 0) return result;
                    if (hr != unchecked((int)0x8007000e)) Check(hr, "CreateCommittedResource after eviction");
                }
                throw new GpuMemoryAllocationException(
                    $"D3D12 resource {desc.Width}x{desc.Height}, format {desc.Format}, heap {heap}, local usage {budget.LocalUsageBytes}/{budget.LocalBudgetBytes}",
                    GpuAllocationFailureKind.OutOfDeviceMemory, BackendName, allocation[0], hr);
            }
            Check(hr, $"CreateCommittedResource {desc.Width}x{desc.Height}, format {desc.Format}, heap {heap}, local usage {budget.LocalUsageBytes}/{budget.LocalBudgetBytes}");
        }
        return result;
    }

    private bool ReclaimForAllocation(long bytes, ref GpuMemoryBudgetInfo budget)
    {
        long released = TrimUnusedMemory(GpuMemoryTrimLevel.EmergencyOom).ReclaimedBytes;
        if (released < bytes && _evict != null) released += _evict(bytes - released);
        var after = QueryMemoryBudget();
        bool recovered = released > 0 || after.LocalUsageBytes < budget.LocalUsageBytes ||
            after.LocalBudgetBytes > budget.LocalBudgetBytes;
        budget = after;
        return recovered;
    }

    private static nint Map(nint buffer, long length)
    {
        nuint* range = stackalloc nuint[] { 0, checked((nuint)length) };
        nint result = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nuint*, nint*, int>)V(buffer)[8])(buffer, 0, range, &result), "Map");
        return result;
    }

    private static void UnmapRead(nint buffer)
    {
        nuint* empty = stackalloc nuint[] { 0, 0 };
        ((delegate* unmanaged[Stdcall]<nint, uint, nuint*, void>)V(buffer)[9])(buffer, 0, empty);
    }

    private static ulong AddressOf(nint ptr) => ((delegate* unmanaged[Stdcall]<nint, ulong>)V(ptr)[11])(ptr);

    private void IssueBarrier(nint ptr, int before, int after, int subresource = -1,
        bool isBuffer = true, PreviewBufferKind kind = default)
    {
        if (before == after && before != 8) return;
        if (EnhancedBarriersEnabled)
        {
            IssueEnhancedBarrier(ptr, before, after, subresource, isBuffer, kind);
            return;
        }
        Barrier barrier = before == after
            ? new() { Type = 2, Resource = ptr }
            : new() { Resource = ptr, Subresource = subresource, Before = before, After = after };
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, uint, Barrier*, void>)V(list)[26])(list, 1, &barrier);
    }

    private void Transition(Resource resource, int state, int subresource = -1)
    {
        if (resource.IsBuffer)
        {
            if (resource.Map != 0)
            {
                if ((state & ~GenericRead) != 0) throw new InvalidOperationException("An UPLOAD buffer is read-only on the GPU.");
                return;
            }
            // Buffer state decays to COMMON after ExecuteCommandLists, including explicit transitions.
            if (resource.StateSubmission != _submitted)
            {
                resource.StateSubmission = _submitted;
                resource.State = 0;
            }
        }
        if (resource.Substates == null && subresource < 0)
        {
            IssueBarrier(resource.Ptr, resource.State, state, isBuffer: resource.IsBuffer, kind: resource.Kind);
            resource.State = state;
            return;
        }
        if (resource.Substates == null)
        {
            int slices = resource.Desc.Dimension == 4 ? 1 : resource.Desc.DepthOrArray;
            int planes = resource.Desc.Format is 19 or 44 ? 2 : 1;
            resource.Substates = new int[checked(slices * resource.Desc.Mips * planes)];
            Array.Fill(resource.Substates, resource.State);
        }
        if (EnhancedBarriersEnabled && subresource < 0)
        {
            TransitionEnhancedSubresources(resource, state);
            return;
        }
        int first = subresource < 0 ? 0 : subresource;
        int end = subresource < 0 ? resource.Substates.Length : subresource + 1;
        for (int i = first; i < end; ++i)
        {
            IssueBarrier(resource.Ptr, resource.Substates[i], state, i, resource.IsBuffer, resource.Kind);
            resource.Substates[i] = state;
        }
    }

    private sealed class UploadPage(nint ptr, nint map, long capacity)
    {
        internal readonly nint Ptr = ptr, Map = map;
        internal readonly long Capacity = capacity;
        internal long Offset;
    }

    internal static long Align(long offset, int alignment)
    {
        if (offset < 0 || alignment <= 0 || (alignment & (alignment - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(alignment));
        return checked(offset + alignment - 1) & -(long)alignment;
    }

    private (nint Ptr, nint Map, long Offset) Upload(long bytes, int alignment)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        _beforeOperation?.Invoke(Operation.Upload);
        Frame frame = Current;
        while (true)
        {
            if (frame.Page == frame.Uploads.Count)
            {
                long capacity = Align(bytes, 65536);
                nint ptr = Committed(BufferDesc(capacity), 2, GenericRead);
                try { frame.Uploads.Add(new(ptr, Map(ptr, 0), capacity)); }
                catch { Release(ptr); throw; }
                _stagingBytes += capacity;
                _mappedBytes += capacity;
            }
            var page = frame.Uploads[frame.Page];
            long offset = Align(page.Offset, alignment);
            if (bytes <= page.Capacity - offset)
            {
                page.Offset = offset + bytes;
                return (page.Ptr, page.Map + checked((nint)offset), offset);
            }
            frame.Page++;
        }
    }

    private Resource NewBuffer(long bytes, int stride, PreviewBufferKind kind, bool mutable, bool uav = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        ResourceDesc desc = BufferDesc(kind == PreviewBufferKind.Constant ? Align(bytes, 256) : bytes, uav);
        var resource = new Resource { Desc = desc, Size = bytes, Stride = stride, Kind = kind, Mutable = mutable,
            StateSubmission = _submitted };
        resource.Ptr = Allocate(resource);
        resource.Address = AddressOf(resource.Ptr);
        return resource;
    }

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        if (kind == PreviewBufferKind.StructuredShaderResource && (structureStride <= 0 || initialData.Length % structureStride != 0))
            throw new ArgumentException("The structured buffer stride does not divide its size.");
        var resource = NewBuffer(initialData.Length, structureStride, kind, mutable);
        try
        {
            Write(resource, initialData);
            return new(Register(resource));
        }
        catch { Destroy(resource); throw; }
    }

    public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize) =>
        new(Register(NewBuffer(byteSize, 0, PreviewBufferKind.Constant, true)));

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        var resource = Get(buffer.Id);
        if (!resource.Mutable || resource.Mapping) throw new InvalidOperationException("D3D12 buffer cannot be updated.");
        Write(resource, data);
    }

    private void Write(Resource resource, ReadOnlySpan<byte> data, long offset = 0)
    {
        if (offset < 0 || offset > resource.Size - data.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (data.IsEmpty) return;
        if (resource.Map != 0)
        {
            if (data.Length != resource.Size) throw new InvalidOperationException("A renamed upload buffer requires a complete update.");
            Rename(resource);
            data.CopyTo(new Span<byte>((void*)resource.Map, data.Length));
        }
        else
        {
            var page = Upload(data.Length, 4);
            data.CopyTo(new Span<byte>((void*)page.Map, data.Length));
            Transition(resource, CopyDestination);
            CopyBuffer(resource.Ptr, offset, page.Ptr, page.Offset, data.Length);
        }
        ActiveProfiler?.RecordUpload(data.Length);
    }

    private void Rename(Resource resource)
    {
        DynamicPages? pages = PoolDynamicBuffers ? (Current.Dynamic ??= new()) : null;
        var page = AcquireDynamicPage(resource, pages);
        try
        {
            if (pages != null && resource.Map != 0)
            {
                pages.Pending.Add(new(resource.Ptr, resource.Map, page.Bytes));
                _mappedBytes += page.Bytes;
                _stagingBytes += page.Bytes;
            }
            else Retire(resource.Ptr);
        }
        catch { Release(page.Pointer); throw; }
        if (resource.Map == 0) _mappedBytes += resource.Size;
        resource.Ptr = page.Pointer;
        resource.Map = page.Map;
        resource.Address = AddressOf(page.Pointer);
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = Get(buffer.Id);
        if (!resource.Mutable || resource.Mapping) throw new InvalidOperationException("Not an unmapped dynamic buffer.");
        if (!noOverwrite || resource.Map == 0) Rename(resource);
        resource.Mapping = true;
        return resource.Map;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        var resource = Get(buffer.Id);
        if (!resource.Mapping) throw new InvalidOperationException("Buffer was not mapped.");
        resource.Mapping = false;
    }

    private void CopyBuffer(nint destination, long dstOffset, nint source, long srcOffset, long length)
    {
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, nint, long, nint, long, long, void>)V(list)[15])
            (list, destination, dstOffset, source, srcOffset, length);
    }

    public void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount)
    {
        var src = Get(srcBuffer.Id);
        var dst = Get(dstBuffer.Id);
        if (srcByteOffset < 0 || dstByteOffset < 0 || byteCount <= 0 ||
            srcByteOffset > src.Size - byteCount || dstByteOffset > dst.Size - byteCount)
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        Transition(src, CopySource);
        Transition(dst, CopyDestination);
        CopyBuffer(dst.Ptr, dstByteOffset, src.Ptr, srcByteOffset, byteCount);
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) =>
        new(Register(Storage(elementCount, elementStride)));

    private Resource Storage(int count, int stride)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stride);
        return NewBuffer((long)count * stride, stride, PreviewBufferKind.StructuredShaderResource, true, true);
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        var r = Storage(capacity, elementStride);
        try { EnsureCounter(r); return new(Register(r)); }
        catch { Destroy(r); throw; }
    }

    private void EnsureCounter(Resource resource)
    {
        if (resource.Counter == 0)
        {
            resource.Counter = Committed(BufferDesc(sizeof(uint), true), 1, 0);
            ResetCounter(resource, 0);
        }
        else IssueBarrier(resource.Counter, resource.CounterSubmission == _submitted ? 8 : 0, 8);
        resource.CounterSubmission = _submitted;
    }

    private void ResetCounter(Resource resource, int value)
    {
        if (resource.Counter == 0) EnsureCounter(resource);
        var page = Upload(4, 4);
        *(int*)page.Map = value;
        IssueBarrier(resource.Counter, resource.CounterSubmission == _submitted ? 8 : 0, CopyDestination);
        CopyBuffer(resource.Counter, 0, page.Ptr, page.Offset, 4);
        IssueBarrier(resource.Counter, CopyDestination, 8);
        resource.CounterSubmission = _submitted;
    }

    public void ValidateComputeRange(uint groups, uint threads, int byteSize)
    {
        if (groups is 0 or > 65535 || threads is 0 or > 1024 || byteSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(groups));
    }

    public void WriteComputeBuffer(GpuComputeBufferHandle handle, ReadOnlySpan<byte> data) => Write(Get(handle.Id), data);
    public byte[] ReadComputeBuffer(GpuComputeBufferHandle handle)
    {
        var r = Get(handle.Id);
        int length = checked((int)r.Size);
        nint readback = Readback(length);
        Transition(r, CopySource);
        CopyBuffer(readback, 0, r.Ptr, 0, length);
        Wait(Submit());
        nint map = Map(readback, length);
        try { return new ReadOnlySpan<byte>((void*)map, length).ToArray(); }
        finally { UnmapRead(readback); }
    }
}
