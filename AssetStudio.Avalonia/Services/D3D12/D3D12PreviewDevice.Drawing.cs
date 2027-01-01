using System;
using System.Collections.Generic;
using NumericsVector = System.Numerics.Vector4;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private readonly record struct CpuView(int PageIndex, int Slot, nuint Handle, bool Depth);

    private sealed class CpuDescriptorPool(int type)
    {
        private readonly record struct Page(nint Heap, nuint Start, int Capacity);
        private readonly List<Page> _pages = [];
        private readonly Stack<(int PageIndex, int Slot)> _free = [];
        private readonly int _type = type;
        private int _lastUsed;
        private uint _increment;

        internal CpuView Rent(D3D12PreviewDevice device)
        {
            if (_free.TryPop(out var recycled))
            {
                var p = _pages[recycled.PageIndex];
                return new(recycled.PageIndex, recycled.Slot, p.Start + (nuint)recycled.Slot * _increment, _type == 3);
            }
            if (_pages.Count == 0 || _lastUsed >= _pages[^1].Capacity)
            {
                if (_increment == 0) _increment = device.Increment(_type);
                int capacity = _pages.Count == 0 ? 64 : checked(_pages[^1].Capacity * 2);
                nint heap = device.CreateHeap(_type, capacity, visible: false);
                Name(heap, _type == 3 ? "AssetStudio DSV pool" : "AssetStudio RTV pool");
                _pages.Add(new(heap, CpuStart(heap), capacity));
                _lastUsed = 0;
            }
            int pageIndex = _pages.Count - 1;
            int slot = _lastUsed++;
            var page = _pages[pageIndex];
            return new(pageIndex, slot, page.Start + (nuint)slot * _increment, _type == 3);
        }

        internal void Return(CpuView view) => _free.Push((view.PageIndex, view.Slot));

        internal void ReleaseAll()
        {
            foreach (var page in _pages) Release(page.Heap);
            _pages.Clear();
            _free.Clear();
            _lastUsed = 0;
        }
    }

    private readonly CpuDescriptorPool _rtvPool = new(2);
    private readonly CpuDescriptorPool _dsvPool = new(3);

    private readonly record struct CachedVertexView(int ResourceId, ulong Version, ulong Address, uint Bytes, int Stride);
    private readonly record struct CachedIndexView(int ResourceId, ulong Version, ulong Address, uint Bytes, int Format);

    private PreviewRenderPassDesc _pass;
    private PreviewPrimitiveTopology _topology;
    private readonly GpuVertexStreamBinding[] _streams = new GpuVertexStreamBinding[32];
    private readonly CachedVertexView[] _boundVertexViews = new CachedVertexView[32];
    private int _boundVertexMask;
    private CachedIndexView _boundIndexView;
    private bool _hasBoundIndexView;
    private int _streamCount, _indexOffset;
    private GpuBufferHandle _indices;
    private nint _nullTarget;
    private readonly bool _cachePassState;
    private readonly nuint[] _boundTargets = new nuint[8];
    private int _boundTargetCount = -1;
    private nuint _boundDepth;
    private (int X, int Y, int Width, int Height) _boundViewport;
    private int _boundStencil = -1, _boundTopology;
    private readonly GpuTextureHandle[] _lastAdditionalColorTargets = new GpuTextureHandle[7];
    private int _lastAdditionalColorTargetCount;
    private int _lastAdditionalColorStartSlot;
    private ulong _passStateGeneration = 1, _cachedPassStateGeneration, _passTargetIdEpoch = 1;
    private int _activePassWriteMinId = int.MaxValue, _activePassWriteMaxId = int.MinValue;
    private ulong _activePassWriteIdBloom;
    private bool _hasActiveGraphicsUavs;
    private bool _passAttachmentValid, _hasPass;
    private AttachmentKey _passAttachmentKey;
    private bool _vertexStreamsDirty = true, _indexBufferDirty = true;
    private int _fastVertexMask, _fastIndexElemSize;
    private long _fastIndexRemainingBytes;
    private ulong _fastVertexSubmission = ulong.MaxValue, _fastVertexStateEpoch, _fastVertexMutationEpoch;
    private ulong _fastIndexSubmission = ulong.MaxValue, _fastIndexStateEpoch, _fastIndexMutationEpoch;

    internal long PassStateCalls { get; private set; }
    internal long PassStateReuses { get; private set; }
    internal long VertexBufferCalls { get; private set; }
    internal long VertexBufferReuses { get; private set; }
    internal long IndexBufferCalls { get; private set; }
    internal long IndexBufferReuses { get; private set; }
    internal long PsoCalls { get; private set; }
    internal long PsoReuses { get; private set; }
    internal long DirectDrawCalls { get; private set; }

    private void ReturnTargetView(CpuView view)
    {
        if (_disposed || (_recording == null && _submitted == 0))
        {
            (view.Depth ? _dsvPool : _rtvPool).Return(view);
            return;
        }
        var frame = _recording ?? _frames[(_cursor + _frames.Length - 1) % _frames.Length];
        (view.Depth ? frame.FreedDsvs : frame.FreedRtvs).Add(view);
    }

    private void ReleaseTargetPools()
    {
        _rtvPool.ReleaseAll();
        _dsvPool.ReleaseAll();
    }

    private void InvalidateStateCache()
    {
        _boundTargetCount = -1;
        _boundDepth = 0;
        _boundStencil = -1;
        _boundTopology = 0;
        _boundViewport = default;
        _boundVertexMask = 0;
        _hasBoundIndexView = false;
        _passAttachmentValid = false;
        _hasPass = false;
        _lastAdditionalColorTargetCount = 0;
        _lastAdditionalColorStartSlot = 0;
        Array.Clear(_lastAdditionalColorTargets);
        _vertexStreamsDirty = true;
        _indexBufferDirty = true;
        _fastVertexSubmission = ulong.MaxValue;
        _fastIndexSubmission = ulong.MaxValue;
        _passStateGeneration++;
        _hasActiveGraphicsUavs = _pass.AppendTarget.IsValid;
        _lastGraphicsProgramId = 0;
        _lastGraphicsProgram = null;
        _lastComputeProgramId = 0;
        _lastComputeEntry = default;
    }

    private void InvalidateDrawStateAfterResourceChange(Resource resource)
    {
        if (resource.IsBuffer)
        {
            if (_boundVertexMask != 0)
            {
                for (int i = 0; i < _boundVertexViews.Length; i++)
                {
                    if ((_boundVertexMask & (1 << i)) != 0 && _boundVertexViews[i].ResourceId == resource.Id)
                    {
                        _boundVertexMask &= ~(1 << i);
                        _vertexStreamsDirty = true;
                    }
                }
            }
            if (_hasBoundIndexView && _boundIndexView.ResourceId == resource.Id)
            {
                _hasBoundIndexView = false;
                _indexBufferDirty = true;
            }
            return;
        }
        if ((resource.Texture.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) != 0)
        {
            _passAttachmentValid = false;
            _boundTargetCount = -1;
            _passStateGeneration++;
        }
    }

    private nuint Target(Resource r, int slice = -1, int mip = 0)
    {
        bool depth = (r.Desc.Flags & 2) != 0;
        if (!depth && (r.Desc.Flags & 1) == 0) throw new ArgumentException("Texture is not a render target.");
        if ((uint)mip >= r.Desc.Mips)
            throw new ArgumentOutOfRangeException(nameof(mip));
        int maxSlice = r.Desc.Dimension == 4 ? Math.Max(1, r.Texture.Depth >> mip) : r.Texture.ArraySize;
        if (slice < -1 || slice >= maxSlice)
            throw new ArgumentOutOfRangeException(nameof(slice));
        if (slice < 0 && r.Desc.Mips == 1) Transition(r, depth ? 16 : 4);
        else
        {
            int count = slice < 0 && r.Desc.Dimension != 4 ? r.Texture.ArraySize : 1;
            for (int i = 0; i < count; i++)
            {
                int index = Subresource(r, r.Desc.Dimension == 4 ? 0 : (slice < 0 ? i : slice), mip);
                Transition(r, depth ? 16 : 4, index);
                if (r.Desc.Format is 19 or 44) Transition(r, 16, index + r.Texture.ArraySize * r.Desc.Mips);
            }
        }
        if (r.LastTargetHandle != 0 && r.LastTargetSlice == slice && r.LastTargetMip == mip)
            return r.LastTargetHandle;
        r.Targets ??= [];
        if (r.Targets.TryGetValue((slice, mip), out var existing))
        {
            r.LastTargetSlice = slice;
            r.LastTargetMip = mip;
            r.LastTargetHandle = existing.Handle;
            return existing.Handle;
        }
        bool array = r.Texture.ArraySize > 1;
        bool ms = r.Desc.Samples > 1;
        int dimension = (depth ? 3 : 4) + (ms ? 2 : 0) + (array ? 1 : 0);
        int* view = stackalloc int[6];
        new Span<int>(view, 6).Clear();
        view[0] = r.TargetFormat;
        view[1] = dimension;
        int start = depth ? 3 : 2;
        if (!ms) view[start++] = mip;
        if (array)
        {
            view[start] = Math.Max(0, slice);
            view[start + 1] = slice < 0 ? r.Texture.ArraySize : 1;
        }
        if (r.Desc.Dimension == 4)
        {
            view[1] = 8;
            view[3] = Math.Max(0, slice);
            view[4] = slice < 0 ? Math.Max(1, r.Texture.Depth >> mip) : 1;
        }
        var pool = depth ? _dsvPool : _rtvPool;
        var slot = pool.Rent(this);
        ((delegate* unmanaged[Stdcall]<nint, nint, int*, nuint, void>)V(_device)[depth ? 21 : 20])
            (_device, r.Ptr, view, slot.Handle);
        r.Targets.Add((slice, mip), slot);
        r.LastTargetSlice = slice;
        r.LastTargetMip = mip;
        r.LastTargetHandle = slot.Handle;
        return slot.Handle;
    }

    private nuint NullTarget()
    {
        if (_nullTarget == 0)
        {
            _nullTarget = CreateHeap(2, 1, false);
            int* view = stackalloc int[] { 28, 4, 0, 0, 0, 0 };
            ((delegate* unmanaged[Stdcall]<nint, nint, int*, nuint, void>)V(_device)[20])
                (_device, 0, view, CpuStart(_nullTarget));
        }
        return CpuStart(_nullTarget);
    }

    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f)
    {
        ClearColor(colorTarget, new(background, background, background, 1));
        if (depthTarget.IsValid) ClearDepth(depthTarget, depthValue, true);
        if (!showBackgroundPattern) return;
        var texture = Get(colorTarget.Id);
        nuint target = Target(texture);
        FlushBarriers(commitPromotions: false);
        NumericsVector contrast = new(background * 2, background * 2, background * 2, 1);
        int* rect = stackalloc int[4];
        int cell = Math.Max(1, size / 8);
        nint list = List;
        for (int y = 0; y < size; y += cell)
            for (int x = y / cell % 2 * cell; x < size; x += 2 * cell)
            {
                rect[0] = x;
                rect[1] = y;
                rect[2] = Math.Min(x + cell, size);
                rect[3] = Math.Min(y + cell, size);
                ((delegate* unmanaged[Stdcall]<nint, nuint, NumericsVector*, int, int*, void>)V(list)[48])(list, target, &contrast, 1, rect);
            }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector color) => ClearColor(colorTarget, color, -1);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector color, int arraySlice, int mipLevel = 0)
    {
        nuint target = Target(Get(colorTarget.Id), arraySlice, mipLevel);
        FlushBarriers(commitPromotions: false);
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, nuint, NumericsVector*, int, void*, void>)V(list)[48])(list, target, &color, 0, null);
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var r = Get(depthTarget.Id);
        nuint target = Target(r);
        FlushBarriers(commitPromotions: false);
        int flags = clearStencil && r.TargetFormat is 20 or 45 ? 3 : 1;
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, nuint, int, float, byte, int, void*, void>)V(list)[47])
            (list, target, flags, value, 0, 0, null);
    }

    private bool AdditionalTargetsMatchSnapshot(IReadOnlyList<GpuTextureHandle>? incoming)
    {
        int incomingCount = incoming?.Count ?? 0;
        if (incomingCount != _lastAdditionalColorTargetCount) return false;
        for (int i = 0; i < incomingCount; i++)
            if (_lastAdditionalColorTargets[i] != incoming![i]) return false;
        return true;
    }

    private void SnapshotAdditionalTargets(IReadOnlyList<GpuTextureHandle>? incoming)
    {
        int incomingCount = incoming?.Count ?? 0;
        _lastAdditionalColorTargetCount = incomingCount;
        for (int i = 0; i < incomingCount; i++)
            _lastAdditionalColorTargets[i] = incoming![i];
        for (int i = incomingCount; i < _lastAdditionalColorTargets.Length; i++)
            _lastAdditionalColorTargets[i] = default;
    }

    internal int ResolveAdditionalColorStartSlot(in PreviewRenderPassDesc pass)
    {
        if (pass.AdditionalColorTargets is not { Count: > 0 } extra) return 0;
        if (pass.SecondaryColorTarget.IsValid) return 2;
        int expected = pass.Pipeline.IsValid && _graphicsPrograms.TryGetValue(pass.Pipeline.Id, out var program)
            ? program.Description.EffectiveColorTargetCount
            : 0;
        return expected - extra.Count == 2 ? 2 : 1;
    }

    internal int ResolvePassColorTargets(in PreviewRenderPassDesc pass, Span<GpuTextureHandle> targets)
    {
        targets.Clear();
        int extent = 0;
        if (pass.ColorTarget.IsValid)
        {
            targets[0] = pass.ColorTarget;
            extent = 1;
        }
        if (pass.SecondaryColorTarget.IsValid)
        {
            targets[1] = pass.SecondaryColorTarget;
            extent = 2;
        }
        if (pass.AdditionalColorTargets is not { Count: > 0 } extra)
            return extent;

        // HDRP passes every attachment after RT0 in AdditionalColorTargets; sparse callers leave RT1 unbound.
        int first = ResolveAdditionalColorStartSlot(in pass);
        if (extra.Count > targets.Length - first)
            throw new ArgumentException("Invalid D3D12 viewport or color target count.");
        for (int i = 0; i < extra.Count; i++)
        {
            var handle = extra[i];
            if (!handle.IsValid) continue;
            targets[first + i] = handle;
            extent = first + i + 1;
        }
        return extent;
    }

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        int additionalStart = ResolveAdditionalColorStartSlot(in pass);
        if (pass.ViewportWidth <= 0 || pass.ViewportHeight <= 0 ||
            (pass.AdditionalColorTargets is { Count: > 0 } extra && extra.Count > 8 - additionalStart))
            throw new ArgumentException("Invalid D3D12 viewport or color target count.");
        if (pass.AppendTarget.IsValid) ResetCounter(Get(pass.AppendTarget.Id), 0);
        bool sameTargets = _hasPass &&
            _pass.ColorTarget == pass.ColorTarget &&
            _pass.DepthTarget == pass.DepthTarget &&
            _pass.SecondaryColorTarget == pass.SecondaryColorTarget &&
            _pass.AppendTarget == pass.AppendTarget &&
            _pass.RenderTargetArraySlice == pass.RenderTargetArraySlice &&
            _pass.RenderTargetMipSlice == pass.RenderTargetMipSlice &&
            _lastAdditionalColorStartSlot == additionalStart &&
            AdditionalTargetsMatchSnapshot(pass.AdditionalColorTargets);
        bool sameViewportAndStencil = _hasPass &&
            _pass.ViewportX == pass.ViewportX &&
            _pass.ViewportY == pass.ViewportY &&
            _pass.ViewportWidth == pass.ViewportWidth &&
            _pass.ViewportHeight == pass.ViewportHeight &&
            _pass.StencilReference == pass.StencilReference;
        _pass = pass;
        _hasPass = true;
        if (!sameTargets)
        {
            _lastAdditionalColorStartSlot = additionalStart;
            SnapshotAdditionalTargets(pass.AdditionalColorTargets);
            UpdateActivePassWriteFilter(in pass);
            _passAttachmentValid = false;
            _passStateGeneration++;
            _passTargetIdEpoch++;
        }
        else if (!sameViewportAndStencil)
        {
            _passStateGeneration++;
        }
        _hasActiveGraphicsUavs = pass.AppendTarget.IsValid || GraphicsPipelineHasUavs(pass.Pipeline);
    }

    private void UpdateActivePassWriteFilter(in PreviewRenderPassDesc pass)
    {
        int minId = int.MaxValue;
        int maxId = int.MinValue;
        ulong bloom = 0UL;
        Include(pass.ColorTarget.Id, ref minId, ref maxId, ref bloom);
        Include(pass.SecondaryColorTarget.Id, ref minId, ref maxId, ref bloom);
        Include(pass.DepthTarget.Id, ref minId, ref maxId, ref bloom);
        Include(pass.AppendTarget.Id, ref minId, ref maxId, ref bloom);
        if (pass.AdditionalColorTargets is { } extra)
            for (int i = 0; i < extra.Count; i++) Include(extra[i].Id, ref minId, ref maxId, ref bloom);
        _activePassWriteMinId = minId;
        _activePassWriteMaxId = maxId;
        _activePassWriteIdBloom = bloom;

        static void Include(int id, ref int min, ref int max, ref ulong mask)
        {
            if (id == 0) return;
            if (id < min) min = id;
            if (id > max) max = id;
            mask |= 1UL << (id & 63);
        }
    }

    private void BindPass()
    {
        nint list = List;
        bool reuse = _cachePassState && _boundTargetCount >= 0;
        if (reuse && _passStateGeneration == _cachedPassStateGeneration)
        {
            PassStateReuses += 4;
        }
        else
        {
            var p = _pass;
            Span<GpuTextureHandle> colorSlots = stackalloc GpuTextureHandle[8];
            int count = ResolvePassColorTargets(in p, colorSlots);
            nuint* colors = stackalloc nuint[8];
            for (int i = 0; i < count; i++)
            {
                var handle = colorSlots[i];
                colors[i] = handle.IsValid ? Target(Get(handle.Id), p.RenderTargetArraySlice, p.RenderTargetMipSlice) : NullTarget();
            }
            nuint depth = p.DepthTarget.IsValid ? Target(Get(p.DepthTarget.Id), p.RenderTargetArraySlice) : 0;
            var targets = new ReadOnlySpan<nuint>(colors, count);
            if (!reuse || _boundTargetCount != count || _boundDepth != depth || !targets.SequenceEqual(_boundTargets.AsSpan(0, count)))
            {
                ((delegate* unmanaged[Stdcall]<nint, int, nuint*, int, nuint*, void>)V(list)[46])
                    (list, count, colors, 0, depth != 0 ? &depth : null);
                if (_cachePassState)
                {
                    targets.CopyTo(_boundTargets);
                    _boundDepth = depth;
                    _boundTargetCount = count;
                }
                PassStateCalls++;
            }
            else PassStateReuses++;
            if (!reuse || _boundStencil != p.StencilReference)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(list)[24])(list, p.StencilReference);
                _boundStencil = p.StencilReference;
                PassStateCalls++;
            }
            else PassStateReuses++;
            var area = (p.ViewportX, p.ViewportY, p.ViewportWidth, p.ViewportHeight);
            if (!reuse || _boundViewport != area)
            {
                float* viewport = stackalloc float[] { p.ViewportX, p.ViewportY, p.ViewportWidth, p.ViewportHeight, 0, 1 };
                int* rect = stackalloc int[] { p.ViewportX, p.ViewportY, checked(p.ViewportX + p.ViewportWidth), checked(p.ViewportY + p.ViewportHeight) };
                ((delegate* unmanaged[Stdcall]<nint, int, float*, void>)V(list)[21])(list, 1, viewport);
                ((delegate* unmanaged[Stdcall]<nint, int, int*, void>)V(list)[22])(list, 1, rect);
                _boundViewport = area;
                PassStateCalls += 2;
            }
            else PassStateReuses += 2;
            if (_cachePassState) _cachedPassStateGeneration = _passStateGeneration;
        }
        int topology = _topology switch
        {
            PreviewPrimitiveTopology.TriangleList => 4, PreviewPrimitiveTopology.TrianglePatchList => 35,
            PreviewPrimitiveTopology.PointList => 1, _ => throw new ArgumentOutOfRangeException(nameof(_topology))
        };
        if (!reuse || _boundTopology != topology)
        {
            ((delegate* unmanaged[Stdcall]<nint, int, void>)V(list)[20])(list, topology);
            _boundTopology = topology;
            PassStateCalls++;
        }
        else PassStateReuses++;
    }

    public void SetTopology(PreviewPrimitiveTopology topology)
    {
        if (_topology == topology) return;
        _topology = topology;
        _passAttachmentValid = false;
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology)
        => SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, 0);
    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride,
        PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        SetTopology(topology);
        SetVertexStreams([new(vertexBuffer, vertexStride)], indexBuffer, indexByteOffset);
    }
    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) =>
        SetVertexStreams(streams, indexBuffer, 0);
    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (streams.Length > _streams.Length || indexByteOffset < 0) throw new ArgumentOutOfRangeException(nameof(streams));
        bool streamsChanged = _streamCount != streams.Length;
        if (!streamsChanged)
        {
            for (int i = 0; i < streams.Length; i++)
            {
                if (_streams[i] != streams[i])
                {
                    streamsChanged = true;
                    break;
                }
            }
        }
        if (streamsChanged)
        {
            streams.CopyTo(_streams);
            _streamCount = streams.Length;
            _vertexStreamsDirty = true;
        }
        if (_indices != indexBuffer || _indexOffset != indexByteOffset)
        {
            _indices = indexBuffer;
            _indexOffset = indexByteOffset;
            _indexBufferDirty = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferView { internal ulong Address; internal uint Bytes; internal int StrideOrFormat; }

    private void PrepareDraw(bool indexed, int start = 0, int count = 0)
    {
        try
        {
            int mask = RequiredStreamMask();
            nint list = List;
            if (mask != 0)
            {
                if (_cachePassState && !_vertexStreamsDirty &&
                    _fastVertexMask == mask &&
                    _fastVertexSubmission == _submitted &&
                    _fastVertexStateEpoch == _stateEpoch &&
                    _fastVertexMutationEpoch == _srvUavMutationEpoch)
                {
                    VertexBufferReuses++;
                }
                else
                {
                    if (_streamCount < 32 && ((uint)mask >> _streamCount) != 0) throw new InvalidOperationException("Missing D3D12 vertex stream.");
                    BufferView* views = stackalloc BufferView[_streamCount];
                    CachedVertexView* keys = stackalloc CachedVertexView[_streamCount];
                    int firstDirty = -1, lastDirty = -1;
                    for (int i = 0; i < _streamCount; i++)
                    {
                        if ((mask & (1 << i)) == 0)
                        {
                            views[i] = default;
                            keys[i] = default;
                            continue;
                        }
                        var binding = _streams[i];
                        var r = Get(binding.Buffer.Id);
                        if (r.Kind != PreviewBufferKind.Vertex || binding.Offset < 0 || binding.Offset >= r.Size || binding.Stride < 0)
                            throw new ArgumentException("Invalid D3D12 vertex stream.");
                        Transition(r, 1, allowImplicitPromotion: true);
                        ulong address = r.Address + (uint)binding.Offset;
                        uint bytes = checked((uint)(r.Size - binding.Offset));
                        views[i] = new() { Address = address, Bytes = bytes, StrideOrFormat = binding.Stride };
                        var key = new CachedVertexView(r.Id, r.Version, address, bytes, binding.Stride);
                        keys[i] = key;
                        int bit = 1 << i;
                        if (!_cachePassState || (_boundVertexMask & bit) == 0 || _boundVertexViews[i] != key)
                        {
                            if (firstDirty < 0) firstDirty = i;
                            lastDirty = i;
                        }
                    }
                    if (firstDirty >= 0)
                    {
                        ((delegate* unmanaged[Stdcall]<nint, int, int, BufferView*, void>)V(list)[44])
                            (list, firstDirty, lastDirty - firstDirty + 1, views + firstDirty);
                        for (int i = firstDirty; i <= lastDirty; i++)
                        {
                            int bit = 1 << i;
                            if ((mask & bit) != 0)
                            {
                                _boundVertexViews[i] = keys[i];
                                _boundVertexMask |= bit;
                            }
                            else
                            {
                                _boundVertexViews[i] = default;
                                _boundVertexMask &= ~bit;
                            }
                        }
                        VertexBufferCalls++;
                    }
                    else VertexBufferReuses++;
                    _fastVertexMask = mask;
                    _fastVertexSubmission = _submitted;
                    _fastVertexStateEpoch = _stateEpoch;
                    _fastVertexMutationEpoch = _srvUavMutationEpoch;
                    _vertexStreamsDirty = false;
                }
            }
            if (indexed)
            {
                if (_cachePassState && !_indexBufferDirty && _hasBoundIndexView &&
                    _fastIndexSubmission == _submitted &&
                    _fastIndexStateEpoch == _stateEpoch &&
                    _fastIndexMutationEpoch == _srvUavMutationEpoch)
                {
                    if (start < 0 || count < 0 || ((long)start + count) * _fastIndexElemSize > _fastIndexRemainingBytes)
                        throw new ArgumentOutOfRangeException(nameof(count));
                    IndexBufferReuses++;
                }
                else
                {
                    var r = Get(_indices.Id);
                    int size = r.Kind switch { PreviewBufferKind.Index16 => 2, PreviewBufferKind.Index => 4, _ => throw new ArgumentException("Expected an index buffer.") };
                    if (start < 0 || count < 0 || _indexOffset % size != 0 || ((long)start + count) * size + _indexOffset > r.Size)
                        throw new ArgumentOutOfRangeException(nameof(count));
                    Transition(r, 2, allowImplicitPromotion: true);
                    ulong address = r.Address + (uint)_indexOffset;
                    uint bytes = checked((uint)(r.Size - _indexOffset));
                    int format = size == 2 ? 57 : 42;
                    var key = new CachedIndexView(r.Id, r.Version, address, bytes, format);
                    if (!_cachePassState || !_hasBoundIndexView || _boundIndexView != key)
                    {
                        BufferView view = new() { Address = address, Bytes = bytes, StrideOrFormat = format };
                        ((delegate* unmanaged[Stdcall]<nint, BufferView*, void>)V(list)[43])(list, &view);
                        _boundIndexView = key;
                        _hasBoundIndexView = true;
                        IndexBufferCalls++;
                    }
                    else IndexBufferReuses++;
                    _fastIndexElemSize = size;
                    _fastIndexRemainingBytes = r.Size - _indexOffset;
                    _fastIndexSubmission = _submitted;
                    _fastIndexStateEpoch = _stateEpoch;
                    _fastIndexMutationEpoch = _srvUavMutationEpoch;
                    _indexBufferDirty = false;
                }
            }
            BindPass();
            PrepareGraphics();
        }
        catch
        {
            _vertexStreamsDirty = true;
            _indexBufferDirty = true;
            _fastVertexSubmission = ulong.MaxValue;
            _fastIndexSubmission = ulong.MaxValue;
            DiscardPendingPromotions();
            throw;
        }
    }

    public void DrawIndexed(int indexCount, int startIndex = 0) => DrawIndexedInstanced(indexCount, 1, startIndex);

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (instanceCount < 0 || startInstance < 0) throw new ArgumentOutOfRangeException(nameof(instanceCount));
        PrepareDraw(true, startIndex, indexCount);
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, int, void>)V(list)[13])
            (list, indexCount, instanceCount, startIndex, baseVertex, startInstance);
        DirectDrawCalls++;
        if (_hasActiveGraphicsUavs) MarkActiveGraphicsUavsDirty();
    }

    public void DrawVertices(int vertexCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        PrepareDraw(false);
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, void>)V(list)[12])(list, vertexCount, 1, 0, 0);
        DirectDrawCalls++;
        if (_hasActiveGraphicsUavs) MarkActiveGraphicsUavsDirty();
    }
}
