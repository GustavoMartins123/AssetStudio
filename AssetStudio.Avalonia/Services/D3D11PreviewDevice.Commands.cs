using System;
using NumericsVector4 = System.Numerics.Vector4;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f)
    {
        nint surface = GetTexture(colorTarget).RenderView;
        nint depth = GetTexture(depthTarget).DepthView;
        ClearColorRaw(surface, new NumericsVector4(background, background, background, 1f));
        ClearDepthRaw(depth, depthValue, clearStencil: true);
        if (showBackgroundPattern)
        {
            ClearBackgroundTiles(surface, size);
        }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
        ClearColorRaw(GetTexture(colorTarget).RenderView, color);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
        ClearColorRaw(GetRenderTargetView(GetTexture(colorTarget), arraySlice, mipLevel), color);

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) =>
        ClearDepthRaw(GetTexture(depthTarget).DepthView, value, clearStencil);

    public void ClearComputeOutput(GpuComputeBufferHandle buffer) =>
        ClearComputeOutputRaw(GetComputeBuffer(buffer).UnorderedView);

    public void ClearComputeOutput(GpuTextureHandle texture) =>
        ClearComputeOutputRaw(GetTexture(texture).UnorderedView);

    public void Flush()
    {
        if (!_disposed && _context != 0)
        {
            _maintenanceEpoch++;
            EmitDeferredFenceIfNeeded();
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 111))(_context);
            _hasUnflushedCommands = false;
            _ = PollDeferredDestructionsCore(allowEmit: false);
        }
    }

    public void SubmitOffscreenFrame() => Flush();

    private void EmitDeferredFenceIfNeeded()
    {
        if (!_lifetime.HasPendingDeferredForEpoch(_currentFenceEpoch))
        {
            return;
        }
        if (!_lifetime.TryRentIdleEventQuery(out nint query) && !TryCreateEventQuery(out query))
        {
            _ = _lifetime.DrainAllDeferred(releaseQueries: false);
            return;
        }
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 28))(_context, query);
        _lifetime.RegisterFenceQuery(query, _currentFenceEpoch);
        _currentFenceEpoch++;
    }

    private bool TryCreateEventQuery(out nint query)
    {
        var desc = new QueryDesc { Query = 0u /* D3D11_QUERY_EVENT */, MiscFlags = 0u };
        nint created = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, QueryDesc*, nint*, int>)Slot(_device, 24))(_device, &desc, &created);
        if (hr >= 0 && created != 0)
        {
            query = created;
            return true;
        }
        Release(created);
        query = 0;
        return false;
    }

    private (int Count, long Bytes) PollDeferredDestructionsCore(bool allowEmit)
    {
        if (_disposed || _context == 0)
        {
            return (0, 0L);
        }
        if (allowEmit && _lifetime.HasPendingDeferredForEpoch(_currentFenceEpoch))
        {
            EmitDeferredFenceIfNeeded();
        }
        while (_lifetime.TryPeekFenceQuery(out nint query, out ulong epoch))
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)Slot(_context, 29))(
                _context, query, null, 0u, 1u /* D3D11_ASYNC_GETDATA_DONOTFLUSH */);
            if (hr == 0)
            {
                _lifetime.CompleteFrontFenceQuery(returnToIdlePool: true);
                if (epoch > _completedFenceEpoch)
                {
                    _completedFenceEpoch = epoch;
                }
                continue;
            }
            if (hr == 1)
            {
                break;
            }
            return _lifetime.DrainAllDeferred(releaseQueries: true);
        }
        return _lifetime.DrainDeferredUpTo(_completedFenceEpoch);
    }

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        var pipeline = GetGraphicsPipeline(pass.Pipeline);
        _graphicsRegisters = pipeline.Bindings;
        Span<GpuTextureHandle> colorTargets = stackalloc GpuTextureHandle[8];
        int colorCount = pass.CopyColorTargets(colorTargets);
        nint* outputs = stackalloc nint[8];
        nint* outputResources = stackalloc nint[8];
        int* outputMips = stackalloc int[8];
        for (int i = 0; i < colorCount; i++)
        {
            var tex = GetTexture(colorTargets[i]);
            bool useSubView = i == 0 && (pass.RenderTargetArraySlice >= 0 || pass.RenderTargetMipSlice > 0);
            outputs[i] = useSubView
                ? GetRenderTargetView(tex, pass.RenderTargetArraySlice, pass.RenderTargetMipSlice)
                : tex.RenderView;
            outputResources[i] = tex.Image;
            outputMips[i] = useSubView ? pass.RenderTargetMipSlice : (tex.Desc.MipLevels <= 1 ? 0 : -1);
        }
        nint surface = colorCount > 0 ? outputs[0] : 0;
        TextureResource? depthTex = pass.DepthTarget.IsValid ? GetTexture(pass.DepthTarget) : null;
        nint depth = depthTex != null ? depthTex.DepthView : 0;
        nint depthResource = depthTex != null ? depthTex.Image : 0;
        int depthMip = depthTex != null && depthTex.Desc.MipLevels <= 1 ? 0 : -1;

        bool targetsChanged = false;
        if (pass.AppendTarget.IsValid)
        {
            targetsChanged = true;
            var append = GetAppendBuffer(pass.AppendTarget);
            nint appendView = append.AppendView;
            int targetRtvCount = colorCount > 0 ? 1 : 0;
            uint resetCount = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, 1, &surface, depth, 1, 1, &appendView, &resetCount);
            _shadowStats.OmSetRenderTargetsCalls++;
            _hasBoundTargets = true;
            _hasBoundOmAppendUav = true;
            _boundOmAppendResource = append.Buffer;
            _boundRtvCount = targetRtvCount;
            Array.Clear(_boundRtvs);
            Array.Clear(_boundRtvResources);
            Array.Fill(_boundRtvMips, -1);
            if (colorCount > 0)
            {
                _boundRtvs[0] = outputs[0];
                _boundRtvResources[0] = outputResources[0];
                _boundRtvMips[0] = outputMips[0];
                ClearConflictingSrvs(outputResources[0], outputMips[0], alsoUnbindRuntime: false);
            }
            _boundDepth = depth;
            _boundDepthResource = depthResource;
            _boundDepthMip = depthMip;
            if (depthResource != 0)
            {
                ClearConflictingSrvs(depthResource, depthMip, alsoUnbindRuntime: false);
            }
            ClearConflictingSrvs(append.Buffer, -1, alsoUnbindRuntime: false);
        }
        else
        {
            bool targetsMatch = _hasBoundTargets && !_hasBoundOmAppendUav && _boundRtvCount == colorCount && _boundDepth == depth;
            if (targetsMatch)
            {
                for (int i = 0; i < colorCount; i++)
                {
                    if (_boundRtvs[i] != outputs[i])
                    {
                        targetsMatch = false;
                        break;
                    }
                }
            }
            if (!targetsMatch)
            {
                targetsChanged = true;
                uint outputCount = checked((uint)colorCount);
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                    _context, outputCount, outputCount == 0 ? null : outputs, depth);
                _shadowStats.OmSetRenderTargetsCalls++;
                _hasBoundTargets = true;
                _hasBoundOmAppendUav = false;
                _boundOmAppendResource = 0;
                _boundRtvCount = colorCount;
                for (int i = 0; i < colorCount; i++)
                {
                    _boundRtvs[i] = outputs[i];
                    _boundRtvResources[i] = outputResources[i];
                    _boundRtvMips[i] = outputMips[i];
                    // D3D11 runtime silently unbinds only SRVs overlapping the newly bound RTVs/DSV.
                    ClearConflictingSrvs(outputResources[i], outputMips[i], alsoUnbindRuntime: false);
                }
                for (int i = colorCount; i < 8; i++)
                {
                    _boundRtvs[i] = 0;
                    _boundRtvResources[i] = 0;
                    _boundRtvMips[i] = -1;
                }
                _boundDepth = depth;
                _boundDepthResource = depthResource;
                _boundDepthMip = depthMip;
                if (depthResource != 0)
                {
                    ClearConflictingSrvs(depthResource, depthMip, alsoUnbindRuntime: false);
                }
            }
        }

        bool viewportChanged = !_hasBoundViewport || _boundVpX != pass.ViewportX || _boundVpY != pass.ViewportY ||
            _boundVpW != pass.ViewportWidth || _boundVpH != pass.ViewportHeight;
        if (viewportChanged)
        {
            var viewport = new Viewport
            {
                X = pass.ViewportX,
                Y = pass.ViewportY,
                Width = pass.ViewportWidth,
                Height = pass.ViewportHeight,
                MaxDepth = 1
            };
            ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)Slot(_context, 44))(_context, 1, &viewport);
            _shadowStats.RsSetViewportsCalls++;
            _hasBoundViewport = true;
            _boundVpX = pass.ViewportX;
            _boundVpY = pass.ViewportY;
            _boundVpW = pass.ViewportWidth;
            _boundVpH = pass.ViewportHeight;
        }
        if (viewportChanged || targetsChanged)
        {
            int scissorMaxW;
            int scissorMaxH;
            if (colorCount > 0)
            {
                var primaryTex = GetTexture(colorTargets[0]);
                int mip = pass.RenderTargetMipSlice > 0 ? pass.RenderTargetMipSlice : 0;
                scissorMaxW = Math.Max(1, primaryTex.Desc.Width >> mip);
                scissorMaxH = Math.Max(1, primaryTex.Desc.Height >> mip);
            }
            else if (depthTex != null)
            {
                scissorMaxW = Math.Max(1, depthTex.Desc.Width);
                scissorMaxH = Math.Max(1, depthTex.Desc.Height);
            }
            else
            {
                scissorMaxW = Math.Max(1, pass.ViewportX + Math.Max(0, pass.ViewportWidth));
                scissorMaxH = Math.Max(1, pass.ViewportY + Math.Max(0, pass.ViewportHeight));
            }

            int scissorLeft = Math.Clamp(pass.ViewportX, 0, scissorMaxW);
            int scissorTop = Math.Clamp(pass.ViewportY, 0, scissorMaxH);
            int scissorRight = Math.Clamp(pass.ViewportX + Math.Max(0, pass.ViewportWidth), scissorLeft, scissorMaxW);
            int scissorBottom = Math.Clamp(pass.ViewportY + Math.Max(0, pass.ViewportHeight), scissorTop, scissorMaxH);
            var scissor = new ClearRect
            {
                Left = scissorLeft,
                Top = scissorTop,
                Right = scissorRight,
                Bottom = scissorBottom
            };
            ((delegate* unmanaged[Stdcall]<nint, uint, ClearRect*, void>)Slot(_context, 45))(_context, 1, &scissor);
        }

        if (pass.Pipeline.Id == _boundGraphicsPipelineId && _hasBoundBlend && _hasBoundDepthState && pass.StencilReference == _boundStencilRef)
        {
            return;
        }

        if (!_hasBoundBlend || pipeline.Blend != _boundBlend)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)Slot(_context, 35))(_context, pipeline.Blend, null, uint.MaxValue);
            _shadowStats.OmSetBlendStateCalls++;
            _boundBlend = pipeline.Blend;
            _hasBoundBlend = true;
        }
        if (!_hasBoundDepthState || pipeline.Depth != _boundDepthState || pass.StencilReference != _boundStencilRef)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 36))(_context, pipeline.Depth, pass.StencilReference);
            _shadowStats.OmSetDepthStencilStateCalls++;
            _boundDepthState = pipeline.Depth;
            _boundStencilRef = pass.StencilReference;
            _hasBoundDepthState = true;
        }
        if (pipeline.Rasterizer != _boundRasterizer)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 43))(_context, pipeline.Rasterizer);
            _shadowStats.RsSetStateCalls++;
            _boundRasterizer = pipeline.Rasterizer;
        }
        if (pipeline.Layout != _boundInputLayout)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 17))(_context, pipeline.Layout);
            _shadowStats.IaSetInputLayoutCalls++;
            _boundInputLayout = pipeline.Layout;
        }
        if (pipeline.Vertex != _boundVs)
        {
            SetShaderRaw(pipeline.Vertex, ShaderPreviewProgramKind.Vertex);
            _boundVs = pipeline.Vertex;
        }
        if (pipeline.Pixel != _boundPs)
        {
            SetShaderRaw(pipeline.Pixel, ShaderPreviewProgramKind.Pixel);
            _boundPs = pipeline.Pixel;
        }
        if (pipeline.Hull != _boundHull)
        {
            SetShaderRaw(pipeline.Hull, ShaderPreviewProgramKind.Hull);
            _boundHull = pipeline.Hull;
        }
        if (pipeline.Domain != _boundDomain)
        {
            SetShaderRaw(pipeline.Domain, ShaderPreviewProgramKind.Domain);
            _boundDomain = pipeline.Domain;
        }
        if (pipeline.Geometry != _boundGeometry)
        {
            SetShaderRaw(pipeline.Geometry, ShaderPreviewProgramKind.Geometry);
            _boundGeometry = pipeline.Geometry;
        }
        _boundGraphicsPipelineId = pass.Pipeline.Id;
    }

    private void BindIndexBufferInternal(GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        var resource = GetBuffer(indexBuffer);
        uint format = resource.Kind == PreviewBufferKind.Index16 ? (uint)DxgiR16Uint : (uint)DxgiR32Uint;
        uint byteOffset = checked((uint)indexByteOffset);
        if (_boundIbId != indexBuffer.Id || _boundIbOffset != byteOffset || _boundIbFormat != format)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, void>)Slot(_context, 19))(_context, resource.Buffer, format, byteOffset);
            _shadowStats.IaSetIndexBufferCalls++;
            _boundIbId = indexBuffer.Id;
            _boundIbOffset = byteOffset;
            _boundIbFormat = format;
        }
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
        SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset: 0);

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        uint stride = checked((uint)vertexStride);
        if (_boundVbIds[0] != vertexBuffer.Id || _boundVbStrides[0] != stride || _boundVbOffsets[0] != 0u)
        {
            nint vertices = GetBuffer(vertexBuffer).Buffer;
            uint offset = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context, 18))(
                _context, 0, 1, &vertices, &stride, &offset);
            _shadowStats.IaSetVertexBuffersCalls++;
            _boundVbIds[0] = vertexBuffer.Id;
            _boundVbStrides[0] = stride;
            _boundVbOffsets[0] = 0u;
        }
        BindIndexBufferInternal(indexBuffer, indexByteOffset);
        SetTopology(topology);
    }

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) =>
        SetVertexStreams(streams, indexBuffer, indexByteOffset: 0);

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (streams.Length > MaxShadowVertexStreams)
        {
            throw new ArgumentOutOfRangeException(nameof(streams),
                $"Direct3D 11 preview supports at most {MaxShadowVertexStreams} simultaneous vertex streams.");
        }

        if (streams.Length > 0)
        {
            bool changed = false;
            for (int i = 0; i < streams.Length; i++)
            {
                var stream = streams[i];
                uint stride = checked((uint)stream.Stride);
                uint offset = checked((uint)stream.Offset);
                if (_boundVbIds[i] != stream.Buffer.Id || _boundVbStrides[i] != stride || _boundVbOffsets[i] != offset)
                {
                    changed = true;
                    break;
                }
            }
            if (changed)
            {
                nint* bufs = stackalloc nint[streams.Length];
                uint* strides = stackalloc uint[streams.Length];
                uint* offsets = stackalloc uint[streams.Length];
                for (int i = 0; i < streams.Length; i++)
                {
                    var stream = streams[i];
                    bufs[i] = stream.Buffer.IsValid ? GetBuffer(stream.Buffer).Buffer : 0;
                    strides[i] = checked((uint)stream.Stride);
                    offsets[i] = checked((uint)stream.Offset);
                    _boundVbIds[i] = stream.Buffer.Id;
                    _boundVbStrides[i] = strides[i];
                    _boundVbOffsets[i] = offsets[i];
                }
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context, 18))(
                    _context, 0, (uint)streams.Length, bufs, strides, offsets);
                _shadowStats.IaSetVertexBuffersCalls++;
            }
        }

        if (indexBuffer.IsValid)
        {
            BindIndexBufferInternal(indexBuffer, indexByteOffset);
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology)
    {
        uint native = topology switch
        {
            PreviewPrimitiveTopology.TriangleList => TopologyTriangleList,
            PreviewPrimitiveTopology.TrianglePatchList => TopologyTrianglePatchList,
            PreviewPrimitiveTopology.PointList => TopologyPointList,
            _ => throw new ArgumentOutOfRangeException(nameof(topology))
        };
        if (_boundTopology != native)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)Slot(_context, 24))(_context, native);
            _shadowStats.IaSetTopologyCalls++;
            _boundTopology = native;
        }
    }

    public void DrawIndexed(int indexCount, int startIndex = 0)
    {
        EnsureGraphicsSrvsCompatible();
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, int, void>)Slot(_context, 12))(_context, (uint)indexCount, (uint)startIndex, 0);
        _hasUnflushedCommands = true;
    }

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (indexCount <= 0 || instanceCount <= 0)
        {
            return;
        }
        EnsureGraphicsSrvsCompatible();
        _shadowStats.DrawIndexedInstancedCalls++;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, int, uint, void>)Slot(_context, 20))(
            _context, checked((uint)indexCount), checked((uint)instanceCount), checked((uint)startIndex), baseVertex, checked((uint)startInstance));
        _hasUnflushedCommands = true;
    }

    public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset)
    {
        var resource = GetIndirectBuffer(argsBuffer);
        if (byteOffset < 0 || (byteOffset & 3) != 0 || byteOffset + 20L > resource.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), byteOffset,
                $"Indirect draw offset must be 4-byte aligned within [0, {resource.ByteWidth - 20L}].");
        }
        EnsureGraphicsSrvsCompatible();
        _shadowStats.DrawIndexedInstancedIndirectCalls++;
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 39))(
            _context, resource.Buffer, checked((uint)byteOffset));
        _hasUnflushedCommands = true;
    }

    public void DrawVertices(int count)
    {
        EnsureGraphicsSrvsCompatible();
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)Slot(_context, 13))(_context, (uint)count, 0);
        _hasUnflushedCommands = true;
    }

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var append = GetAppendBuffer(appendBuffer);
        EnsureGraphicsSrvsCompatible();
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void>)Slot(_context, 49))(_context, append.DrawArguments, 0, append.AppendView);
        SetTopology(PreviewPrimitiveTopology.PointList);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 40))(_context, append.DrawArguments, 0);
        _hasUnflushedCommands = true;
    }

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        if (resolveMultisample)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, uint, int, void>)Slot(_context, 57))(
                _context, dst.Image, 0, src.Image, 0, dst.DxgiFormat);
        }
        else
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, dst.Image, src.Image);
        }
        _hasUnflushedCommands = true;
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        uint sourceIndex = checked((uint)(sourceMip + sourceSlice * src.Desc.MipLevels));
        uint destinationIndex = checked((uint)(destinationMip + destinationSlice * dst.Desc.MipLevels));
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)Slot(_context, 46))(
            _context, dst.Image, destinationIndex, 0, 0, 0, src.Image, sourceIndex, null);
        _hasUnflushedCommands = true;
    }

    public void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount)
    {
        if (byteCount == 0)
        {
            return;
        }
        if (byteCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount), "Copy byte count must be non-negative.");
        }
        var src = GetComputeBuffer(srcBuffer);
        var dst = GetBuffer(dstBuffer);
        if (srcByteOffset < 0 || (long)srcByteOffset + byteCount > src.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(srcByteOffset),
                $"Source copy range [{srcByteOffset}, {(long)srcByteOffset + byteCount}) exceeds compute buffer size ({src.ByteWidth}).");
        }
        if (dstByteOffset < 0 || (long)dstByteOffset + byteCount > dst.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(dstByteOffset),
                $"Destination copy range [{dstByteOffset}, {(long)dstByteOffset + byteCount}) exceeds buffer size ({dst.ByteWidth}).");
        }
        if (srcByteOffset == 0 && dstByteOffset == 0 && byteCount == src.ByteWidth && byteCount == dst.ByteWidth)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, dst.Buffer, src.Buffer);
            _hasUnflushedCommands = true;
            return;
        }
        var box = new D3D11Box
        {
            Left = checked((uint)srcByteOffset),
            Top = 0u,
            Front = 0u,
            Right = checked((uint)(srcByteOffset + byteCount)),
            Bottom = 1u,
            Back = 1u
        };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46))(
            _context, dst.Buffer, 0u, checked((uint)dstByteOffset), 0u, 0u, src.Buffer, 0u, &box);
        _hasUnflushedCommands = true;
    }

    private void ClearDepthRaw(nint depth, float value, bool clearStencil = false)
    {
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, float, byte, void>)Slot(_context, 53))(
            _context, depth, clearStencil ? 3u : 1u, value, 0);
        _hasUnflushedCommands = true;
    }

    private void ClearComputeOutputRaw(nint view)
    {
        uint* zeros = stackalloc uint[] { 0, 0, 0, 0 };
        ((delegate* unmanaged[Stdcall]<nint, nint, uint*, void>)Slot(_context, 51))(_context, view, zeros);
        _hasUnflushedCommands = true;
    }

    private void ClearColorRaw(nint surface, NumericsVector4 color)
    {
        float* clear = stackalloc float[] { color.X, color.Y, color.Z, color.W };
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)Slot(_context, 50))(_context, surface, clear);
        _hasUnflushedCommands = true;
    }

    private void ClearBackgroundTiles(nint surface, int size)
    {
        nint context1 = _context1;
        bool releaseLocal = false;
        if (context1 == 0)
        {
            Guid interfaceId = IidD3D11DeviceContext1;
            int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(_context, 0))(_context, &interfaceId, &context1);
            Check(result, "get the Direct3D 11.1 context for the GrabPass preview background");
            if (context1 == 0)
            {
                throw new InvalidOperationException("Direct3D 11.1 returned no context for the GrabPass preview background.");
            }
            releaseLocal = true;
        }
        try
        {
            const int tiles = 8;
            var rects = stackalloc ClearRect[tiles * tiles / 2];
            int count = 0;
            for (int row = 0; row < tiles; row++)
            {
                for (int column = row % 2; column < tiles; column += 2)
                {
                    rects[count++] = new ClearRect
                    {
                        Left = column * size / tiles,
                        Top = row * size / tiles,
                        Right = (column + 1) * size / tiles,
                        Bottom = (row + 1) * size / tiles
                    };
                }
            }
            float* color = stackalloc float[] { 0.32f, 0.35f, 0.40f, 1f };
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, ClearRect*, uint, void>)Slot(context1, 132))(
                context1, surface, color, rects, (uint)count);
            _hasUnflushedCommands = true;
        }
        finally
        {
            if (releaseLocal)
            {
                Release(context1);
            }
        }
    }

    private void SetShaderRaw(nint shader, ShaderPreviewProgramKind kind)
    {
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, kind switch
        {
            ShaderPreviewProgramKind.Vertex => 11,
            ShaderPreviewProgramKind.Geometry => 23,
            ShaderPreviewProgramKind.Pixel => 9,
            ShaderPreviewProgramKind.Hull => 60,
            ShaderPreviewProgramKind.Domain => 64,
            ShaderPreviewProgramKind.Compute => 69,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        }))(_context, shader, null, 0);
        _shadowStats.SetShaderCalls++;
        _hasUnflushedCommands = true;
        int stageIndex = (int)kind;
        if ((uint)stageIndex < StageCount)
        {
            _activeShaderSrvSigs[stageIndex] = shader != 0 && _shaderSrvSignatures.TryGetValue(shader, out var sig) ? sig : null;
            MarkSrvValidationDirty(kind);
        }
    }
}
