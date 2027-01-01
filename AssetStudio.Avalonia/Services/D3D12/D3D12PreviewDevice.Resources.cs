using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
        internal int Id;
        internal nint Ptr, Counter, Map;
        internal ulong Address, StateSubmission, CounterSubmission = ulong.MaxValue, Version;
        internal int Stride, Format, TargetFormat, State, PendingPromotedState, HeapType = 1;
        internal int[]? Substates;
        internal bool[]? SubUavDirty;
        internal long Size, MappedBytes;
        internal bool Mutable, Mapping, UavDirty, CounterUavDirty, OwnsAllocation = true, Disposed;
        internal Frame? ArenaFrame;
        internal ulong ArenaEpoch;
        internal long ArenaOffset;
        internal ulong CopyFence;
        internal ulong ComputeFence;
        internal byte[]? CpuShadow;
        internal bool AvoidPerFrameArena;
        internal bool IsBindlessRegistered, BindlessTransitionQueued;
        internal uint BindlessSlot;
        internal List<uint>? ExtraBindlessSlots;
        internal List<PersistentSrvEntry>? PersistentSrvEntries;
        internal PreviewBufferKind Kind;
        internal GpuMemoryCategory Category;
        internal PreviewTextureDesc Texture;
        internal ResourceDesc Desc;
        internal Placement? Placement;
        internal Dictionary<(int Slice, int Mip), CpuView>? Targets;
        internal int LastTargetSlice = int.MinValue, LastTargetMip = int.MinValue;
        internal nuint LastTargetHandle;
        internal bool IsBuffer => Desc.Dimension == 1;
    }

    private const int GenericRead = 0xac3, CopyDestination = 0x400, CopySource = 0x800;
    private readonly Dictionary<int, Resource> _resources = [];
    private Resource?[] _resourceFastTable = [];
    private int _resourceIdBase = -1;
    private int _lastCbRangeResourceId;
    private Resource? _lastCbRangeResource;
    private readonly long[] _bytesByCategory = new long[GpuMemoryCategoryInfo.Count];
    private long _stagingBytes, _mappedBytes;
    private ulong _stateEpoch, _cbvMutationEpoch, _srvUavMutationEpoch;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Resource Get(int id)
    {
        int index = id - _resourceIdBase;
        var table = _resourceFastTable;
        if ((uint)index < (uint)table.Length)
        {
            var fast = table[index];
            if (fast != null) return fast;
        }
        return GetSlow(id);
    }

    private Resource GetSlow(int id) => _resources.TryGetValue(id, out var resource) ? resource :
        throw new InvalidOperationException($"Invalid or retired D3D12 resource {id}.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetConstantBufferSizeFast(int id)
    {
        if (id == _lastCbRangeResourceId && _lastCbRangeResource != null)
            return _lastCbRangeResource.Size;
        var resource = Get(id);
        _lastCbRangeResourceId = id;
        _lastCbRangeResource = resource;
        return resource.Size;
    }

    private void ClearResourceFastTable()
    {
        if (_resourceFastTable.Length > 0)
            Array.Clear(_resourceFastTable);
        _resourceIdBase = -1;
        _lastCbRangeResourceId = 0;
        _lastCbRangeResource = null;
    }

    private int Register(Resource resource)
    {
        int id = NextId();
        resource.Id = id;
        _resources.Add(id, resource);
        if (_resourceIdBase < 0) _resourceIdBase = id;
        int fastIndex = id - _resourceIdBase;
        if (fastIndex >= 0 && fastIndex <= Math.Max(4096, _resources.Count * 8))
        {
            if (fastIndex >= _resourceFastTable.Length)
            {
                int nextCap = _resourceFastTable.Length == 0 ? 256 : _resourceFastTable.Length;
                while (nextCap <= fastIndex) nextCap = checked(nextCap * 2);
                Array.Resize(ref _resourceFastTable, nextCap);
            }
            _resourceFastTable[fastIndex] = resource;
        }
        resource.Category = resource.IsBuffer ? (resource.Desc.Flags & 4) != 0 ? GpuMemoryCategory.ComputeResources : resource.Kind switch
        {
            PreviewBufferKind.Vertex => GpuMemoryCategory.VertexBuffers,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => GpuMemoryCategory.IndexBuffers,
            PreviewBufferKind.Constant => GpuMemoryCategory.ConstantBuffers,
            _ => GpuMemoryCategory.StorageBuffers
        } : (resource.Texture.Usage & PreviewTextureUsage.DepthStencil) != 0 ? GpuMemoryCategory.DepthBuffers
            : (resource.Texture.Usage & PreviewTextureUsage.RenderTarget) != 0 ? GpuMemoryCategory.RenderTargets
            : (resource.Texture.Usage & PreviewTextureUsage.UnorderedAccess) != 0 ? GpuMemoryCategory.ComputeResources
            : GpuMemoryCategory.Textures;
        _bytesByCategory[(int)resource.Category] += resource.Size;
        return id;
    }

    private void Remove(int id)
    {
        if (id == 0) return;
        if (!_resources.Remove(id, out var resource)) throw new InvalidOperationException($"Retired D3D12 resource {id}.");
        int fastIndex = id - _resourceIdBase;
        if ((uint)fastIndex < (uint)_resourceFastTable.Length)
            _resourceFastTable[fastIndex] = null;
        if (_lastCbRangeResourceId == id)
        {
            _lastCbRangeResourceId = 0;
            _lastCbRangeResource = null;
        }
        resource.Disposed = true;
        _bytesByCategory[(int)resource.Category] -= resource.Size;
        if (resource.OwnsAllocation && resource.Map != 0) _mappedBytes -= resource.MappedBytes;
        if (resource.Kind == PreviewBufferKind.Constant) _cbvMutationEpoch++;
        else _srvUavMutationEpoch++;
        if (resource.PersistentSrvEntries is { Count: > 0 }) EvictPersistentSrvTablesForResource(resource);
        if (resource.IsBindlessRegistered) ReleaseResourceBindlessSlots(resource);
        InvalidateDrawStateAfterResourceChange(resource);
        if (_recording != null || _submitted != 0)
            (_recording ?? _frames[(_cursor + _frames.Length - 1) % _frames.Length]).RetiredBytes += resource.Size;
        Destroy(resource);
    }

    private void Destroy(Resource r)
    {
        WaitResourceCopyCompleteIfPending(r);
        WaitResourceComputeCompleteIfPending(r);
        if (r.Targets != null)
        {
            foreach (var view in r.Targets.Values) ReturnTargetView(view);
            r.Targets.Clear();
            r.LastTargetHandle = 0;
        }
        Retire(r.Counter);
        if (r.OwnsAllocation) Retire(r.Ptr);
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

    private nint Committed(ResourceDesc desc, int heap, int state, ClearValue* optimizedClear = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int* properties = stackalloc int[] { heap, 0, 0, 1, 1 };
        Guid iid = new("696442be-a72e-4059-bc79-5b5c98040fad");
        nint result = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, int*, uint, ResourceDesc*, int, void*, Guid*, nint*, int>)V(_device)[27];
        int hr = create(_device, properties, 0, &desc, state, optimizedClear, &iid, &result);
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
                    hr = create(_device, properties, 0, &desc, state, optimizedClear, &iid, &result);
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
        QueueLegacyBarrier(ptr, before, after, subresource, isUav: before == after);
    }

    private static void MarkResourceUavDirty(Resource resource, int mip = -1)
    {
        if (resource.SubUavDirty == null)
        {
            resource.UavDirty = true;
            return;
        }
        if (mip < 0 || resource.IsBuffer)
        {
            Array.Fill(resource.SubUavDirty, true);
            return;
        }
        int slices = resource.Desc.Dimension == 4 ? 1 : resource.Texture.ArraySize;
        for (int slice = 0; slice < slices; slice++)
            resource.SubUavDirty[checked(slice * resource.Texture.MipLevels + mip)] = true;
    }

    private void Transition(Resource resource, int state, int subresource = -1, bool allowImplicitPromotion = false)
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
                resource.PendingPromotedState = 0;
                resource.UavDirty = false;
            }
        }
        if (resource.Substates == null && subresource < 0)
        {
            if (resource.IsBuffer && resource.State == 0)
            {
                if (allowImplicitPromotion && CanImplicitlyPromoteBuffer(state))
                {
                    if (resource.PendingPromotedState == 0)
                    {
                        resource.PendingPromotedState = state;
                        _pendingPromotions.Add(resource);
                        if (resource.IsBindlessRegistered && (state & ReadSrvMask) != ReadSrvMask)
                            QueueBindlessTransition(resource);
                        return;
                    }
                    if (resource.PendingPromotedState == state) return;
                    if ((resource.PendingPromotedState & ~ReadSrvMask) == 0 && (state & ~ReadSrvMask) == 0)
                    {
                        resource.PendingPromotedState = ReadSrvMask;
                        return;
                    }
                    // Conflicting simultaneous buffer promotion: fall back to an explicit transition from COMMON.
                    resource.PendingPromotedState = 0;
                }
                else
                {
                    resource.PendingPromotedState = 0;
                }
            }
            int effective = MergeReadSrvState(resource.State, state);
            if (resource.State == effective && (effective != 8 || !resource.UavDirty))
            {
                if (effective == 8) UavBarriersSkipped++;
                return;
            }
            IssueBarrier(resource.Ptr, resource.State, effective, isBuffer: resource.IsBuffer, kind: resource.Kind);
            resource.State = effective;
            resource.UavDirty = false;
            _stateEpoch++;
            if (resource.IsBindlessRegistered && (effective & ReadSrvMask) != ReadSrvMask)
                QueueBindlessTransition(resource);
            if (!resource.IsBuffer && (resource.Texture.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) != 0)
                _passStateGeneration++;
            return;
        }
        if (resource.Substates == null)
        {
            int slices = resource.Desc.Dimension == 4 ? 1 : resource.Desc.DepthOrArray;
            int planes = resource.Desc.Format is 19 or 44 ? 2 : 1;
            int count = checked(slices * resource.Desc.Mips * planes);
            resource.Substates = new int[count];
            Array.Fill(resource.Substates, resource.State);
            resource.SubUavDirty = new bool[count];
            if (resource.UavDirty)
            {
                Array.Fill(resource.SubUavDirty, true);
                resource.UavDirty = false;
            }
        }
        if (EnhancedBarriersEnabled && subresource < 0)
        {
            TransitionEnhancedSubresources(resource, state);
            if (state == 0) resource.State = 0;
            if (resource.IsBindlessRegistered && (state & ReadSrvMask) != ReadSrvMask)
                QueueBindlessTransition(resource);
            if (!resource.IsBuffer && (resource.Texture.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) != 0)
                _passStateGeneration++;
            return;
        }
        int first = subresource < 0 ? 0 : subresource;
        int end = subresource < 0 ? resource.Substates.Length : subresource + 1;
        bool[] subDirty = resource.SubUavDirty!;
        bool changed = false;
        for (int i = first; i < end; ++i)
        {
            int current = resource.Substates[i];
            int effective = MergeReadSrvState(current, state);
            if (current == effective && (effective != 8 || !subDirty[i]))
            {
                if (effective == 8) UavBarriersSkipped++;
                continue;
            }
            IssueBarrier(resource.Ptr, current, effective, i, resource.IsBuffer, resource.Kind);
            resource.Substates[i] = effective;
            subDirty[i] = false;
            changed = true;
        }
        if (subresource < 0 && state == 0)
            resource.State = 0;
        if (changed)
        {
            _stateEpoch++;
            if (resource.IsBindlessRegistered && (state & ReadSrvMask) != ReadSrvMask)
                QueueBindlessTransition(resource);
            if (!resource.IsBuffer && (resource.Texture.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) != 0)
                _passStateGeneration++;
        }
    }

    private sealed class UploadPage(nint ptr, nint map, long capacity, ulong address)
    {
        internal readonly nint Ptr = ptr, Map = map;
        internal readonly long Capacity = capacity;
        internal readonly ulong Address = address;
        internal long Offset;
    }

    internal static long Align(long offset, int alignment)
    {
        if (offset < 0 || alignment <= 0 || (alignment & (alignment - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(alignment));
        return checked(offset + alignment - 1) & -(long)alignment;
    }

    private (nint Ptr, nint Map, long Offset, ulong Address) Upload(long bytes, int alignment)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        _beforeOperation?.Invoke(Operation.Upload);
        Frame frame = Current;
        while (true)
        {
            if (frame.Page == frame.Uploads.Count)
            {
                long required = Align(bytes, 65536);
                long grown = frame.Uploads.Count == 0
                    ? required
                    : Align(checked(frame.Uploads[^1].Capacity * 2), 65536);
                long capacity = Math.Max(required, grown);
                nint ptr = Committed(BufferDesc(capacity), 2, GenericRead);
                try { frame.Uploads.Add(new(ptr, Map(ptr, 0), capacity, AddressOf(ptr))); }
                catch { Release(ptr); throw; }
                _stagingBytes += capacity;
                _mappedBytes += capacity;
                ArenaGrowthCount++;
            }
            var page = frame.Uploads[frame.Page];
            long offset = Align(page.Offset, alignment);
            if (bytes <= page.Capacity - offset)
            {
                page.Offset = offset + bytes;
                ArenaAllocations++;
                ArenaBytesUsed += bytes;
                return (page.Ptr, page.Map + checked((nint)offset), offset, page.Address + (ulong)offset);
            }
            frame.Page++;
        }
    }

    private Resource NewBuffer(long bytes, int stride, PreviewBufferKind kind, bool mutable, bool uav = false, bool gpuWritable = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        ResourceDesc desc = BufferDesc(kind == PreviewBufferKind.Constant ? Align(bytes, 256) : bytes, uav);
        var resource = new Resource { Desc = desc, Size = bytes, Stride = stride, Kind = kind, Mutable = mutable,
            StateSubmission = _submitted };
        bool directUpload = mutable && !uav && !gpuWritable &&
            kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource;
        if (directUpload)
        {
            int heapType = SelectDynamicUploadHeapType(bytes, highFrequency: kind == PreviewBufferKind.Constant);
            long backingBytes = DynamicSizeClass(checked((long)desc.Width));
            ResourceDesc uploadDesc = desc;
            uploadDesc.Width = checked((ulong)backingBytes);
            nint ptr = Committed(uploadDesc, heapType, GenericRead);
            try
            {
                nint map = Map(ptr, 0);
                resource.Ptr = ptr;
                resource.Map = map;
                resource.MappedBytes = backingBytes;
                resource.HeapType = heapType;
                resource.Address = AddressOf(ptr);
                resource.Desc.Width = checked((ulong)backingBytes);
                _mappedBytes += backingBytes;
                return resource;
            }
            catch { Release(ptr); throw; }
        }
        resource.Ptr = Allocate(resource);
        resource.Address = AddressOf(resource.Ptr);
        return resource;
    }

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        if (kind == PreviewBufferKind.StructuredShaderResource && (structureStride <= 0 || initialData.Length % structureStride != 0))
            throw new ArgumentException("The structured buffer stride does not divide its size.");
        long aliasingBefore = AliasingBarriersIssued;
        var resource = NewBuffer(initialData.Length, structureStride, kind, mutable);
        bool aliasingQueuedOnDirect = AliasingBarriersIssued != aliasingBefore;
        try
        {
            if (resource.Map != 0)
            {
                if (!initialData.IsEmpty)
                {
                    initialData.CopyTo(new Span<byte>((void*)resource.Map, initialData.Length));
                    ActiveProfiler?.RecordUpload(initialData.Length);
                }
            }
            else if (CanRouteInitialBufferToCopyQueue(resource, initialData.Length, aliasingQueuedOnDirect))
            {
                UploadNewBufferOnCopyQueue(resource, initialData);
            }
            else Write(resource, initialData);
            return new(Register(resource));
        }
        catch
        {
            if (resource.Map != 0) _mappedBytes -= resource.MappedBytes;
            Destroy(resource);
            throw;
        }
    }

    public GpuBufferHandle CreateDeviceLocalStructuredBuffer(ReadOnlySpan<byte> initialData, int structureStride)
    {
        if (structureStride <= 0 || initialData.Length <= 0 || initialData.Length % structureStride != 0)
            throw new ArgumentException("The structured buffer stride does not divide its size.");
        long aliasingBefore = AliasingBarriersIssued;
        var resource = NewBuffer(initialData.Length, structureStride, PreviewBufferKind.StructuredShaderResource,
            mutable: true, uav: false, gpuWritable: true);
        bool aliasingQueuedOnDirect = AliasingBarriersIssued != aliasingBefore;
        try
        {
            if (CanRouteInitialBufferToCopyQueue(resource, initialData.Length, aliasingQueuedOnDirect))
                UploadNewBufferOnCopyQueue(resource, initialData);
            else Write(resource, initialData);
            return new(Register(resource));
        }
        catch
        {
            Destroy(resource);
            throw;
        }
    }

    public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize) =>
        new(Register(NewBuffer(byteSize, 0, PreviewBufferKind.Constant, mutable: true, uav: false, gpuWritable: true)));

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        var resource = Get(buffer.Id);
        if (!resource.Mutable || resource.Mapping) throw new InvalidOperationException("D3D12 buffer cannot be updated.");
        Write(resource, data);
    }

    public void UpdateBufferRange(GpuBufferHandle buffer, int byteOffset, ReadOnlySpan<byte> data)
    {
        var resource = Get(buffer.Id);
        if (!resource.Mutable || resource.Mapping) throw new InvalidOperationException("D3D12 buffer cannot be updated.");
        Write(resource, data, byteOffset);
    }

    private void Write(Resource resource, ReadOnlySpan<byte> data, long offset = 0)
    {
        if (offset < 0 || offset > resource.Size - data.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (data.IsEmpty) return;
        if (resource.Map != 0)
        {
            if (offset != 0) throw new InvalidOperationException("A mapped upload buffer update requires a zero offset.");
            if (PoolDynamicBuffers && resource.Kind == PreviewBufferKind.Constant && !resource.Mapping &&
                !resource.IsBindlessRegistered && !resource.AvoidPerFrameArena && resource.Size <= 65536)
            {
                SuballocateConstantUpdate(resource, data);
            }
            else
            {
                Rename(resource);
                data.CopyTo(new Span<byte>((void*)resource.Map, data.Length));
                if (resource.Kind == PreviewBufferKind.Constant)
                {
                    long alignedEnd = Math.Min(Align(resource.Size, 256), resource.MappedBytes);
                    if (data.Length < alignedEnd)
                        NativeMemory.Clear((byte*)resource.Map + data.Length, checked((nuint)(alignedEnd - data.Length)));
                }
            }
        }
        else
        {
            long copySize = data.Length;
            if (resource.Kind == PreviewBufferKind.Constant && offset == 0)
            {
                long alignedEnd = resource.Size <= 65536 ? Align(resource.Size, 256) : Align(data.Length, 256);
                if (alignedEnd <= checked((long)resource.Desc.Width))
                    copySize = Math.Max(copySize, alignedEnd);
            }
            var page = Upload(copySize, 4);
            data.CopyTo(new Span<byte>((void*)page.Map, data.Length));
            if (data.Length < copySize)
                NativeMemory.Clear((byte*)page.Map + data.Length, checked((nuint)(copySize - data.Length)));
            Transition(resource, CopyDestination, allowImplicitPromotion: true);
            CopyBuffer(resource.Ptr, offset, page.Ptr, page.Offset, copySize);
            if (resource.Kind == PreviewBufferKind.Constant)
            {
                resource.Version++;
                _cbvMutationEpoch++;
            }
        }
        ActiveProfiler?.RecordUpload(data.Length);
    }

    private void SuballocateConstantUpdate(Resource resource, ReadOnlySpan<byte> data)
    {
        long alignedSize = Align(resource.Size, 256);
        var slice = Upload(alignedSize, 256);
        data.CopyTo(new Span<byte>((void*)slice.Map, data.Length));
        if (data.Length < alignedSize)
            NativeMemory.Clear((byte*)slice.Map + data.Length, checked((nuint)(alignedSize - data.Length)));

        // Mirror into cached CPU RAM so any cross-frame promotion never reads Write-Combined UPLOAD memory.
        int shadowBytes = checked((int)resource.Size);
        var shadow = resource.CpuShadow;
        if (shadow == null || shadow.Length < shadowBytes)
            resource.CpuShadow = shadow = GC.AllocateUninitializedArray<byte>(shadowBytes);
        data.CopyTo(shadow);
        if (data.Length < shadowBytes)
            shadow.AsSpan(data.Length, shadowBytes - data.Length).Clear();

        var frame = Current;
        if (resource.OwnsAllocation && resource.Ptr != 0)
        {
            var pages = frame.Dynamic ??= new();
            pages.Pending.Add(new(resource.Ptr, resource.Map, resource.MappedBytes, resource.HeapType));
            _stagingBytes += resource.MappedBytes;
            resource.OwnsAllocation = false;
            resource.MappedBytes = 0;
        }
        bool trackedInFrame = ReferenceEquals(resource.ArenaFrame, frame) && resource.ArenaEpoch == frame.ArenaEpoch;
        resource.Ptr = slice.Ptr;
        resource.Map = slice.Map;
        resource.Address = slice.Address;
        resource.Desc.Width = checked((ulong)alignedSize);
        resource.ArenaFrame = frame;
        resource.ArenaEpoch = frame.ArenaEpoch;
        resource.ArenaOffset = slice.Offset;
        if (!trackedInFrame) frame.ArenaResidents.Add(resource);
        resource.Version++;
        if (resource.PersistentSrvEntries is { Count: > 0 }) EvictPersistentSrvTablesForResource(resource);
        _cbvMutationEpoch++;
    }

    private void EnsureArenaResourceValidForCurrentFrame(Resource resource)
    {
        var arenaFrame = resource.ArenaFrame;
        if (arenaFrame == null) return;
        var current = Current;
        if (ReferenceEquals(arenaFrame, current) && resource.ArenaEpoch == current.ArenaEpoch) return;
        // Cross-frame constant buffers stay on pooled dynamic pages to avoid repeated arena promotion ping-pong.
        resource.AvoidPerFrameArena = true;
        var previousProtected = _protectedArenaFrame;
        _protectedArenaFrame = arenaFrame;
        try { PromoteArenaResource(resource, current.Dynamic); }
        finally { _protectedArenaFrame = previousProtected; }
    }

    private void PromoteArenaResource(Resource resource, DynamicPages? pool)
    {
        if (resource.ArenaFrame == null) return;
        nint srcMap = resource.Map;
        long copyBytes = resource.Size;
        long alignedBytes = Align(copyBytes, 256);
        var page = AcquireDynamicPage(resource, PoolDynamicBuffers ? pool : null);
        if (copyBytes > 0)
        {
            if (resource.CpuShadow is { } shadow && shadow.Length >= copyBytes)
                shadow.AsSpan(0, checked((int)copyBytes)).CopyTo(new Span<byte>((void*)page.Map, checked((int)copyBytes)));
            else
                Buffer.MemoryCopy((void*)srcMap, (void*)page.Map, page.Bytes, copyBytes);
        }
        if (copyBytes < alignedBytes && alignedBytes <= page.Bytes)
            NativeMemory.Clear((byte*)page.Map + copyBytes, checked((nuint)(alignedBytes - copyBytes)));
        resource.Ptr = page.Pointer;
        resource.Map = page.Map;
        resource.MappedBytes = page.Bytes;
        resource.HeapType = page.HeapType;
        resource.Address = AddressOf(page.Pointer);
        resource.Desc.Width = checked((ulong)page.Bytes);
        resource.OwnsAllocation = true;
        resource.ArenaFrame = null;
        resource.ArenaEpoch = 0;
        resource.ArenaOffset = 0;
        resource.Version++;
        if (resource.PersistentSrvEntries is { Count: > 0 }) EvictPersistentSrvTablesForResource(resource);
        _cbvMutationEpoch++;
    }

    private void PromoteArenaResidents(Frame frame, bool allowPoolReuse)
    {
        if (frame.ArenaResidents.Count == 0) return;
        ulong epoch = frame.ArenaEpoch;
        DynamicPages? pool = allowPoolReuse && PoolDynamicBuffers ? frame.Dynamic : null;
        var previousProtected = _protectedArenaFrame;
        _protectedArenaFrame = frame;
        try
        {
            for (int i = 0; i < frame.ArenaResidents.Count; i++)
            {
                var r = frame.ArenaResidents[i];
                if (r.Disposed || !ReferenceEquals(r.ArenaFrame, frame) || r.ArenaEpoch != epoch) continue;
                PromoteArenaResource(r, pool);
            }
            frame.ArenaResidents.Clear();
        }
        finally { _protectedArenaFrame = previousProtected; }
    }

    private void Rename(Resource resource)
    {
        if (resource.IsBindlessRegistered)
            throw new InvalidOperationException(
                "Cannot rename a buffer while it is registered in the global bindless descriptor heap; free its bindless slot first, use noOverwrite mapping, or use a DEFAULT/compute buffer.");
        DynamicPages? pages = PoolDynamicBuffers ? (Current.Dynamic ??= new()) : null;
        var page = AcquireDynamicPage(resource, pages);
        try
        {
            if (resource.OwnsAllocation && resource.Ptr != 0)
            {
                if (pages != null && resource.Map != 0)
                {
                    pages.Pending.Add(new(resource.Ptr, resource.Map, resource.MappedBytes, resource.HeapType));
                    _stagingBytes += resource.MappedBytes;
                }
                else
                {
                    if (resource.Map != 0) _mappedBytes -= resource.MappedBytes;
                    Retire(resource.Ptr);
                }
            }
        }
        catch
        {
            _mappedBytes -= page.Bytes;
            Release(page.Pointer);
            throw;
        }
        resource.Ptr = page.Pointer;
        resource.Map = page.Map;
        resource.MappedBytes = page.Bytes;
        resource.HeapType = page.HeapType;
        resource.Address = AddressOf(page.Pointer);
        resource.Desc.Width = checked((ulong)page.Bytes);
        resource.OwnsAllocation = true;
        resource.ArenaFrame = null;
        resource.ArenaEpoch = 0;
        resource.ArenaOffset = 0;
        resource.Version++;
        if (resource.PersistentSrvEntries is { Count: > 0 }) EvictPersistentSrvTablesForResource(resource);
        if (resource.Kind == PreviewBufferKind.Constant) _cbvMutationEpoch++;
        else _srvUavMutationEpoch++;
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var resource = Get(buffer.Id);
        if (!resource.Mutable || resource.Mapping) throw new InvalidOperationException("Not an unmapped dynamic buffer.");
        if (resource.ArenaFrame is { } arenaFrame)
        {
            if (noOverwrite)
            {
                var previousProtected = _protectedArenaFrame;
                _protectedArenaFrame = arenaFrame;
                try { PromoteArenaResource(resource, PoolDynamicBuffers ? (Current.Dynamic ??= new()) : null); }
                finally { _protectedArenaFrame = previousProtected; }
            }
            else
            {
                Rename(resource);
            }
        }
        else if (!noOverwrite || resource.Map == 0) Rename(resource);
        resource.Mapping = true;
        return resource.Map;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer) =>
        UnmapDynamicBufferCore(buffer, writtenBytes: -1);

    public void UnmapDynamicBuffer(GpuBufferHandle buffer, int writtenBytes) =>
        UnmapDynamicBufferCore(buffer, writtenBytes);

    private void UnmapDynamicBufferCore(GpuBufferHandle buffer, int writtenBytes)
    {
        var resource = Get(buffer.Id);
        if (!resource.Mapping) throw new InvalidOperationException("Buffer was not mapped.");
        resource.Mapping = false;
        int maxBytes = checked((int)Math.Min(resource.Size, int.MaxValue));
        int recorded = writtenBytes >= 0 ? Math.Min(writtenBytes, maxBytes) : maxBytes;
        if (recorded > 0)
        {
            ActiveProfiler?.RecordUpload(recorded);
        }
    }

    private void CopyBuffer(nint destination, long dstOffset, nint source, long srcOffset, long length, bool commitPromotions = true)
    {
        if (commitPromotions) FlushBarriers(commitPromotions: true);
        else FlushQueuedBarriers();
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
        try
        {
            Transition(src, CopySource, allowImplicitPromotion: true);
            Transition(dst, CopyDestination, allowImplicitPromotion: true);
            CopyBuffer(dst.Ptr, dstByteOffset, src.Ptr, srcByteOffset, byteCount);
            if (dst.Kind == PreviewBufferKind.Constant)
            {
                dst.Version++;
                _cbvMutationEpoch++;
            }
        }
        catch
        {
            DiscardPendingPromotions();
            throw;
        }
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
            return;
        }
        if (resource.CounterSubmission != _submitted)
        {
            resource.CounterUavDirty = false;
            IssueBarrier(resource.Counter, 0, 8);
            resource.CounterSubmission = _submitted;
            return;
        }
        if (resource.CounterUavDirty)
        {
            IssueBarrier(resource.Counter, 8, 8);
            resource.CounterUavDirty = false;
        }
        else UavBarriersSkipped++;
    }

    private void ResetCounter(Resource resource, int value)
    {
        if (resource.Counter == 0)
        {
            resource.Counter = Committed(BufferDesc(sizeof(uint), true), 1, 0);
            resource.CounterSubmission = ulong.MaxValue;
        }
        var page = Upload(4, 4);
        *(int*)page.Map = value;
        IssueBarrier(resource.Counter, resource.CounterSubmission == _submitted ? 8 : 0, CopyDestination);
        CopyBuffer(resource.Counter, 0, page.Ptr, page.Offset, 4, commitPromotions: false);
        IssueBarrier(resource.Counter, CopyDestination, 8);
        resource.CounterSubmission = _submitted;
        resource.CounterUavDirty = false;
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
        var readFrame = Current;
        nint readback = Readback(length);
        nint map = readFrame.ReadbackMap;
        Transition(r, CopySource, allowImplicitPromotion: true);
        CopyBuffer(readback, 0, r.Ptr, 0, length);
        Wait(Submit(), D3D12CpuWaitReason.ComputeReadback);
        return new ReadOnlySpan<byte>((void*)map, length).ToArray();
    }
}
