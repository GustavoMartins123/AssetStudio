using System;
using NumericsVector = System.Numerics.Vector4;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private PreviewRenderPassDesc _pass;
    private PreviewPrimitiveTopology _topology;
    private readonly GpuVertexStreamBinding[] _streams = new GpuVertexStreamBinding[32];
    private int _streamCount, _indexOffset;
    private GpuBufferHandle _indices;
    private nint _nullTarget;
    private readonly bool _cachePassState;
    private readonly nuint[] _boundTargets = new nuint[8];
    private int _boundTargetCount = -1;
    private nuint _boundDepth;
    private (int X, int Y, int Width, int Height) _boundViewport;
    private int _boundStencil = -1, _boundTopology;
    internal long PassStateCalls { get; private set; }
    internal long PassStateReuses { get; private set; }

    private nuint Target(Resource r, int slice = -1, int mip = 0)
    {
        bool depth = (r.Desc.Flags & 2) != 0;
        if (!depth && (r.Desc.Flags & 1) == 0) throw new ArgumentException("Texture is not a render target.");
        if (slice < -1 || slice >= r.Texture.ArraySize || (uint)mip >= r.Desc.Mips)
            throw new ArgumentOutOfRangeException(nameof(slice));
        if (slice < 0 && r.Desc.Mips == 1) Transition(r, depth ? 16 : 4);
        else
        {
            int count = slice < 0 ? r.Texture.ArraySize : 1;
            for (int i = 0; i < count; i++)
            {
                int index = Subresource(r, slice < 0 ? i : slice, mip);
                Transition(r, depth ? 16 : 4, index);
                if (r.Desc.Format is 19 or 44) Transition(r, 16, index + r.Texture.ArraySize * r.Desc.Mips);
            }
        }
        r.Targets ??= [];
        if (r.Targets.TryGetValue((slice, mip), out nint existing)) return CpuStart(existing);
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
            view[4] = Math.Max(1, r.Texture.Depth >> mip);
        }
        nint heap = CreateHeap(depth ? 3 : 2, 1, false);
        nuint handle = CpuStart(heap);
        ((delegate* unmanaged[Stdcall]<nint, nint, int*, nuint, void>)V(_device)[depth ? 21 : 20])
            (_device, r.Ptr, view, handle);
        r.Targets.Add((slice, mip), heap);
        return handle;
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
        NumericsVector contrast = new(background * 2, background * 2, background * 2, 1);
        int* rect = stackalloc int[4];
        int cell = Math.Max(1, size / 8);
        for (int y = 0; y < size; y += cell)
            for (int x = y / cell % 2 * cell; x < size; x += 2 * cell)
            {
                rect[0] = x;
                rect[1] = y;
                rect[2] = Math.Min(x + cell, size);
                rect[3] = Math.Min(y + cell, size);
                ((delegate* unmanaged[Stdcall]<nint, nuint, NumericsVector*, int, int*, void>)V(List)[48])(List, target, &contrast, 1, rect);
            }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector color) => ClearColor(colorTarget, color, -1);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector color, int arraySlice, int mipLevel = 0)
    {
        nuint target = Target(Get(colorTarget.Id), arraySlice, mipLevel);
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, nuint, NumericsVector*, int, void*, void>)V(list)[48])(list, target, &color, 0, null);
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var r = Get(depthTarget.Id);
        nuint target = Target(r);
        int flags = clearStencil && r.TargetFormat is 20 or 45 ? 3 : 1;
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, nuint, int, float, byte, int, void*, void>)V(list)[47])
            (list, target, flags, value, 0, 0, null);
    }

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        if (pass.ViewportWidth <= 0 || pass.ViewportHeight <= 0 || pass.AdditionalColorTargets is { Count: > 6 })
            throw new ArgumentException("Invalid D3D12 viewport or color target count.");
        if (pass.AppendTarget.IsValid) ResetCounter(Get(pass.AppendTarget.Id), 0);
        _pass = pass;
    }

    private void BindPass()
    {
        var p = _pass;
        int count = p.SecondaryColorTarget.IsValid ? 2 : p.ColorTarget.IsValid ? 1 : 0;
        if (p.AdditionalColorTargets is { } additional)
            for (int i = 0; i < additional.Count; i++) if (additional[i].IsValid) count = i + 3;
        nuint* colors = stackalloc nuint[8];
        for (int i = 0; i < count; i++)
        {
            var handle = i switch { 0 => p.ColorTarget, 1 => p.SecondaryColorTarget, _ => p.AdditionalColorTargets![i - 2] };
            colors[i] = handle.IsValid ? Target(Get(handle.Id), p.RenderTargetArraySlice, p.RenderTargetMipSlice) : NullTarget();
        }
        nuint depth = p.DepthTarget.IsValid ? Target(Get(p.DepthTarget.Id), p.RenderTargetArraySlice) : 0;
        nint list = List;
        bool reuse = _cachePassState && _boundTargetCount >= 0;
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

    public void SetTopology(PreviewPrimitiveTopology topology) => _topology = topology;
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
        streams.CopyTo(_streams);
        _streamCount = streams.Length;
        _indices = indexBuffer;
        _indexOffset = indexByteOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferView { internal ulong Address; internal uint Bytes; internal int StrideOrFormat; }

    private void PrepareDraw(bool indexed, int start = 0, int count = 0)
    {
        int mask = RequiredStreamMask();
        nint list = List;
        if (mask != 0)
        {
            if (_streamCount < 32 && ((uint)mask >> _streamCount) != 0) throw new InvalidOperationException("Missing D3D12 vertex stream.");
            BufferView* views = stackalloc BufferView[_streamCount];
            for (int i = 0; i < _streamCount; i++)
            {
                if ((mask & (1 << i)) == 0) { views[i] = default; continue; }
                var binding = _streams[i];
                var r = Get(binding.Buffer.Id);
                if (r.Kind != PreviewBufferKind.Vertex || binding.Offset < 0 || binding.Offset >= r.Size || binding.Stride < 0)
                    throw new ArgumentException("Invalid D3D12 vertex stream.");
                Transition(r, 1);
                views[i] = new() { Address = r.Address + (uint)binding.Offset, Bytes = checked((uint)(r.Size - binding.Offset)), StrideOrFormat = binding.Stride };
            }
            ((delegate* unmanaged[Stdcall]<nint, int, int, BufferView*, void>)V(list)[44])(list, 0, _streamCount, views);
        }
        if (indexed)
        {
            var r = Get(_indices.Id);
            int size = r.Kind switch { PreviewBufferKind.Index16 => 2, PreviewBufferKind.Index => 4, _ => throw new ArgumentException("Expected an index buffer.") };
            if (start < 0 || count < 0 || _indexOffset % size != 0 || ((long)start + count) * size + _indexOffset > r.Size)
                throw new ArgumentOutOfRangeException(nameof(count));
            Transition(r, 2);
            BufferView view = new() { Address = r.Address + (uint)_indexOffset, Bytes = checked((uint)(r.Size - _indexOffset)), StrideOrFormat = size == 2 ? 57 : 42 };
            ((delegate* unmanaged[Stdcall]<nint, BufferView*, void>)V(list)[43])(list, &view);
        }
        BindPass();
        PrepareGraphics();
    }

    public void DrawIndexed(int indexCount, int startIndex = 0) => DrawIndexedInstanced(indexCount, 1, startIndex);

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (instanceCount < 0 || startInstance < 0) throw new ArgumentOutOfRangeException(nameof(instanceCount));
        PrepareDraw(true, startIndex, indexCount);
        ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, int, void>)V(List)[13])
            (List, indexCount, instanceCount, startIndex, baseVertex, startInstance);
    }

    public void DrawVertices(int vertexCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        PrepareDraw(false);
        ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, void>)V(List)[12])(List, vertexCount, 1, 0, 0);
    }
}
