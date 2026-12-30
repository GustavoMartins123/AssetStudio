using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private readonly D3D11SlotTable<nint> _samplers = new(32);
    private readonly D3D11SlotTable<GraphicsPipelineResource> _graphicsPipelines = new(64);
    private readonly D3D11SlotTable<ComputePipelineResource> _computePipelines = new(16);

    private readonly D3D11ObjectCache<ShaderCacheKey> _shaderCache = new();
    private readonly D3D11ObjectCache<InputLayoutCacheKey> _inputLayoutCache = new();
    private readonly D3D11ObjectCache<BlendStateKey> _blendCache = new();
    private readonly D3D11ObjectCache<DepthStencilStateKey> _depthCache = new();
    private readonly D3D11ObjectCache<RasterizerStateKey> _rasterizerCache = new();
    private readonly D3D11ObjectCache<SamplerStateKey> _samplerCache = new();

    private long _shadersCreated;
    private long _shaderCacheHits;
    private long _inputLayoutsCreated;
    private long _inputLayoutCacheHits;
    private long _stateObjectsCreated;
    private long _stateObjectCacheHits;

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        uint addressU = MapAddressMode(desc.EffectiveWrapU, desc.BorderZero);
        uint addressV = MapAddressMode(desc.EffectiveWrapV, desc.BorderZero);
        uint addressW = MapAddressMode(desc.EffectiveWrapW, desc.BorderZero);
        bool useAniso = desc.FilterMode > 0 && desc.Anisotropy > 1;
        uint filter = useAniso ? 0x55u : desc.FilterMode switch
        {
            0 => 0u,
            1 => 0x14u,
            2 => 0x15u,
            _ => throw new InvalidDataException("Invalid filter mode.")
        };
        var samplerDesc = new SamplerDesc
        {
            Filter = desc.Comparison ? filter | 0x80u : filter,
            AddressU = addressU,
            AddressV = addressV,
            AddressW = addressW,
            MaxAnisotropy = useAniso ? (uint)Math.Clamp(desc.Anisotropy, 1, 16) : 1u,
            LodBias = desc.MipBias,
            Comparison = desc.Comparison ? MapComparisonFunc(desc.ComparisonFunc) : (uint)ShaderPreviewDepth.Always,
            MaxLod = float.MaxValue
        };
        samplerDesc.BorderColor[0] = 0f;
        samplerDesc.BorderColor[1] = 0f;
        samplerDesc.BorderColor[2] = 0f;
        samplerDesc.BorderColor[3] = 0f;
        nint sampler = GetOrCreateSamplerState(samplerDesc);
        int id = 0;
        try
        {
            id = _samplers.Add(sampler);
            return new GpuSamplerHandle(id);
        }
        catch
        {
            if (id != 0)
            {
                _samplers.Remove(id, out _);
            }
            ReleaseCachedState(_samplerCache, sampler);
            throw;
        }
    }

    private static uint MapAddressMode(int wrapMode, bool borderZero) => borderZero
        ? 4u // D3D11_TEXTURE_ADDRESS_BORDER
        : wrapMode switch
        {
            0 => 1u, // D3D11_TEXTURE_ADDRESS_WRAP
            1 => 3u, // D3D11_TEXTURE_ADDRESS_CLAMP
            2 => 2u, // D3D11_TEXTURE_ADDRESS_MIRROR
            3 => 5u, // D3D11_TEXTURE_ADDRESS_MIRROR_ONCE
            _ => throw new InvalidDataException($"Invalid wrap mode {wrapMode}.")
        };

    private static uint MapComparisonFunc(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Never => 1u,
        ShaderPreviewDepth.Less => 2u,
        ShaderPreviewDepth.Equal => 3u,
        ShaderPreviewDepth.LEqual => 4u,
        ShaderPreviewDepth.Greater => 5u,
        ShaderPreviewDepth.NotEqual => 6u,
        ShaderPreviewDepth.GEqual => 7u,
        ShaderPreviewDepth.Always or ShaderPreviewDepth.Off => 8u,
        _ => 4u
    };

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string? sourceDigests = null;
        return DevicePipelineRoute.Graphics(_route, BackendKind, desc).Create(
            () => BuildGeneratedGraphics(desc, out sourceDigests), () => BuildGraphics(desc, null), () => sourceDigests);
    }

    private GpuGraphicsPipelineHandle BuildGraphics(PreviewGraphicsPipelineDesc desc, RegisterMap? bindings)
    {
        var attributes = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
        if (bindings != null)
        {
            // Resolve split mesh streams using the original Unity semantics before
            // applying the generated HLSL signature. Never edit the mesh's array.
            var signature = new PreviewVertexAttribute[attributes.Length];
            for (int i = 0; i < attributes.Length; i++)
                signature[i] = attributes[i] with { SemanticName = "TEXCOORD", SemanticIndex = attributes[i].Location!.Value };
            attributes = signature;
        }
        nint layout = 0, vertex = 0, pixel = 0, geometry = 0, hull = 0, domain = 0, blend = 0, depth = 0, rasterizer = 0;
        try
        {
            layout = GetOrCreateInputLayout(desc.Vertex.Bytecode, attributes);
            vertex = GetOrCreateShader(desc.Vertex.Bytecode, ShaderPreviewProgramKind.Vertex);
            pixel = desc.Fragment != null ? GetOrCreateShader(desc.Fragment.Bytecode, ShaderPreviewProgramKind.Pixel) : 0;
            geometry = desc.Geometry != null ? GetOrCreateShader(desc.Geometry.Bytecode, ShaderPreviewProgramKind.Geometry) : 0;
            hull = desc.Hull != null ? GetOrCreateShader(desc.Hull.Bytecode, ShaderPreviewProgramKind.Hull) : 0;
            domain = desc.Domain != null ? GetOrCreateShader(desc.Domain.Bytecode, ShaderPreviewProgramKind.Domain) : 0;
            blend = desc.DepthOnly
                ? 0
                : CreateBlend(desc.State, desc.ColorTargetBlends ?? desc.State.ColorTargetBlends, desc.Multisampled);
            depth = CreateDepth(desc.State);
            rasterizer = GetOrCreateRasterizerState(new RasterizerDesc
            {
                FillMode = 3,
                CullMode = (int)desc.State.Cull,
                FrontCounterClockwise = desc.FrontCounterClockwise ? 1 : 0,
                DepthClipEnable = desc.State.ZClip ? 1 : 0,
                ScissorEnable = 1,
                DepthBias = desc.State.OffsetUnits,
                SlopeScaledDepthBias = desc.State.OffsetFactor,
                MultisampleEnable = desc.Multisampled ? 1 : 0
            });

            int id = _graphicsPipelines.Add(new GraphicsPipelineResource(layout, vertex, pixel, geometry, hull, domain, blend, depth, rasterizer, bindings));
            return new GpuGraphicsPipelineHandle(id);
        }
        catch
        {
            ReleasePipelineReferences(new GraphicsPipelineResource(
                layout, vertex, pixel, geometry, hull, domain, blend, depth, rasterizer));
            throw;
        }
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string? sourceDigest = null;
        return DevicePipelineRoute.Compute(_route, BackendKind, desc).Create(
            () => BuildGeneratedCompute(desc, out sourceDigest), () => BuildCompute(desc.Kernel.Stage.Bytecode, null), () => sourceDigest);
    }

    private GpuComputePipelineHandle BuildCompute(byte[] bytecode, RegisterMap? bindings)
    {
        nint shader = GetOrCreateShader(bytecode, ShaderPreviewProgramKind.Compute);
        try
        {
            int id = _computePipelines.Add(new ComputePipelineResource(shader, bindings));
            return new GpuComputePipelineHandle(id);
        }
        catch
        {
            ReleaseCachedShader(shader);
            throw;
        }
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        if (handle.IsValid && _computePipelines.Remove(handle.Id, out var resource))
        {
            nint shader = resource.Shader;
            if (_computeRegisters == resource.Bindings)
                _computeRegisters = null;
            if (shader != 0 && _boundCompute == shader && IsLastCachedShaderReference(shader))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, 69))(_context, 0, null, 0);
                _boundCompute = 0;
                _activeShaderSrvSigs[(int)ShaderPreviewProgramKind.Compute] = null;
            }
            ReleaseCachedShader(shader);
        }
    }

    private nint CreateInputLayout(byte[] vertexBytecode, IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (attributes.Count == 0)
        {
            return 0;
        }
        const int StackAttributeThreshold = 32;
        bool heapAllocated = attributes.Count > StackAttributeThreshold;
        InputElement* stackElements = stackalloc InputElement[StackAttributeThreshold];
        byte* stackNames = stackalloc byte[StackAttributeThreshold * 32];
        InputElement* elements = heapAllocated ? null : stackElements;
        byte* names = heapAllocated ? null : stackNames;
        try
        {
            if (heapAllocated)
            {
                elements = (InputElement*)NativeMemory.Alloc((nuint)attributes.Count, (nuint)sizeof(InputElement));
                names = (byte*)NativeMemory.Alloc(checked((nuint)attributes.Count * 32u));
            }
            for (int i = 0; i < attributes.Count; i++)
            {
                var attribute = attributes[i];
                uint format = (attribute.Format, attribute.ComponentCount) switch
                {
                    (PreviewVertexAttributeFormat.Unorm8, _) => 28u, // DXGI_FORMAT_R8G8B8A8_UNORM
                    (PreviewVertexAttributeFormat.UInt32, 1) => 42u, // DXGI_FORMAT_R32_UINT
                    (PreviewVertexAttributeFormat.UInt32, 2) => 17u, // DXGI_FORMAT_R32G32_UINT
                    (PreviewVertexAttributeFormat.UInt32, 3) => 7u,  // DXGI_FORMAT_R32G32B32_UINT
                    (PreviewVertexAttributeFormat.UInt32, 4) => 3u,  // DXGI_FORMAT_R32G32B32A32_UINT
                    (_, 1) => 41u,
                    (_, 2) => 16u,
                    (_, 3) => 6u,
                    (_, 4) => 2u,
                    _ => throw new NotSupportedException($"Unsupported vertex attribute component count {attribute.ComponentCount} for '{attribute.SemanticName}'.")
                };
                byte* semantic = names + i * 32;
                int length = Encoding.ASCII.GetBytes(attribute.SemanticName, new Span<byte>(semantic, 31));
                semantic[length] = 0;
                elements[i] = new InputElement
                {
                    Semantic = semantic,
                    SemanticIndex = checked((uint)attribute.SemanticIndex),
                    InputSlot = checked((uint)attribute.InputSlot),
                    Offset = checked((uint)attribute.ByteOffset),
                    Format = format
                };
            }

            nint layout = 0;
            var create = (delegate* unmanaged[Stdcall]<nint, InputElement*, uint, void*, nuint, nint*, int>)Slot(_device, 11);
            fixed (byte* code = vertexBytecode)
            {
                return Keep(create(_device, elements, (uint)attributes.Count, code, (nuint)vertexBytecode.Length, &layout),
                    layout, "create the vertex input layout");
            }
        }
        finally
        {
            if (heapAllocated)
            {
                if (elements != null) NativeMemory.Free(elements);
                if (names != null) NativeMemory.Free(names);
            }
        }
    }

    private nint CreateDepth(ShaderPreviewState state)
    {
        var stencil = state.Stencil;
        return GetOrCreateDepthState(new DepthDesc
        {
            Enable = state.ZWrite || state.ZTest != ShaderPreviewDepth.Off ? 1 : 0,
            WriteMask = state.ZWrite ? 1 : 0,
            Function = state.ZTest == ShaderPreviewDepth.Off ? 8 : (int)state.ZTest,
            StencilEnable = stencil == null ? 0 : 1,
            StencilReadMask = stencil?.ReadMask ?? 255,
            StencilWriteMask = stencil?.WriteMask ?? 255,
            Front = MapFace(stencil?.Front),
            Back = MapFace(stencil?.Back)
        });

        static StencilFace MapFace(ShaderPreviewStencilFace? face) => new()
        {
            Fail = (int)(face?.Fail ?? ShaderPreviewStencilOp.Keep),
            DepthFail = (int)(face?.DepthFail ?? ShaderPreviewStencilOp.Keep),
            Pass = (int)(face?.Pass ?? ShaderPreviewStencilOp.Keep),
            Function = face == null || face.Function == ShaderPreviewDepth.Off ? 8 : (int)face.Function
        };
    }

    private nint CreateBlend(ShaderPreviewState state, IReadOnlyList<PreviewRenderTargetBlendDesc>? targetBlends, bool multisampled)
    {
        var baseTarget = new BlendTarget
        {
            Enabled = state.Blend ? 1 : 0,
            Source = BlendFactor(state.Source, alpha: false),
            Destination = BlendFactor(state.Destination, alpha: false),
            Operation = (int)state.Operation + 1,
            SourceAlpha = BlendFactor(state.SourceAlpha, alpha: true),
            DestinationAlpha = BlendFactor(state.DestinationAlpha, alpha: true),
            AlphaOperation = (int)state.AlphaOperation + 1,
            ColorMask = state.ColorMask
        };
        var desc = new BlendDesc
        {
            AlphaToCoverage = state.AlphaToMask && multisampled ? 1 : 0,
            IndependentBlend = targetBlends is { Count: > 0 } ? 1 : 0,
            Target = baseTarget
        };
        if (targetBlends is { Count: > 0 })
        {
            BlendTarget* targets = &desc.Target;
            for (int i = 0; i < 8; i++)
            {
                targets[i] = baseTarget;
            }
            int count = Math.Min(8, targetBlends.Count);
            for (int i = 0; i < count; i++)
            {
                var rt = targetBlends[i];
                targets[i] = new BlendTarget
                {
                    Enabled = rt.Blend ? 1 : 0,
                    Source = BlendFactor(rt.Source, alpha: false),
                    Destination = BlendFactor(rt.Destination, alpha: false),
                    Operation = (int)rt.Operation + 1,
                    SourceAlpha = BlendFactor(rt.SourceAlpha, alpha: true),
                    DestinationAlpha = BlendFactor(rt.DestinationAlpha, alpha: true),
                    AlphaOperation = (int)rt.AlphaOperation + 1,
                    ColorMask = rt.ColorMask
                };
            }
        }
        return GetOrCreateBlendState(desc);
    }

    private static int BlendFactor(ShaderPreviewBlend factor, bool alpha) => factor switch
    {
        ShaderPreviewBlend.Zero => 1,
        ShaderPreviewBlend.One => 2,
        ShaderPreviewBlend.SrcColor => alpha ? 5 : 3,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? 6 : 4,
        ShaderPreviewBlend.SrcAlpha => 5,
        ShaderPreviewBlend.OneMinusSrcAlpha => 6,
        ShaderPreviewBlend.DstAlpha => 7,
        ShaderPreviewBlend.OneMinusDstAlpha => 8,
        ShaderPreviewBlend.DstColor => alpha ? 7 : 9,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? 8 : 10,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? 2 : 11,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}.")
    };

    private static ShaderContentDigest ComputeAttributesDigest(IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(attributes.Count);
        for (int i = 0; i < attributes.Count; i++)
        {
            var a = attributes[i];
            builder.AppendInt32(a.SemanticIndex);
            builder.AppendInt32(a.InputSlot);
            builder.AppendInt32(a.ByteOffset);
            builder.AppendInt32(a.ComponentCount);
            builder.AppendInt32((int)a.Format);
            builder.AppendUtf8(a.SemanticName);
        }
        return builder.Finish();
    }

    private nint GetOrCreateShader(byte[] bytecode, ShaderPreviewProgramKind kind)
    {
        long start = Stopwatch.GetTimestamp();
        ShaderContentDigest bytecodeDigest = ShaderContentDigest.Compute(bytecode);
        var key = new ShaderCacheKey(kind, bytecode.Length, bytecodeDigest);
        if (_shaderCache.TryAcquire(key, out var shader))
        {
            Interlocked.Increment(ref _shaderCacheHits);
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.ShaderCompilation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return shader;
        }
        shader = RegisterCachedObject(_shaderCache, key, CreateShader(bytecode, kind), bytecode.Length, trackPipelineCacheBytes: true);
        Interlocked.Increment(ref _shadersCreated);
        if (shader != 0 && !_shaderSrvSignatures.ContainsKey(shader))
        {
            var sig = BuildShaderSrvSignature(bytecode, bytecodeDigest);
            if (sig != null)
            {
                _shaderSrvSignatures[shader] = sig;
            }
        }
        ShaderArtifactShareHub.Default.Telemetry.RecordStage(
            ShaderPipelineStage.ShaderCompilation,
            Stopwatch.GetTimestamp() - start);
        return shader;
    }

    private bool IsLastCachedShaderReference(nint shader) => _shaderCache.IsLastReference(shader);

    private void ReleaseCachedShader(nint shader)
    {
        if (_shaderCache.Release(shader, out long releasedBytes))
        {
            _shaderSrvSignatures.Remove(shader);
            _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, releasedBytes);
            ReleaseOrDefer(shader, releasedBytes);
        }
    }

    private nint GetOrCreateInputLayout(byte[] vertexBytecode, IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (attributes.Count == 0)
            return 0;
        long start = Stopwatch.GetTimestamp();
        var vsDigest = ShaderContentDigest.Compute(vertexBytecode);
        var attrDigest = ComputeAttributesDigest(attributes);
        var key = new InputLayoutCacheKey(vertexBytecode.Length, vsDigest, attributes.Count, attrDigest);
        if (_inputLayoutCache.TryAcquire(key, out var layout))
        {
            Interlocked.Increment(ref _inputLayoutCacheHits);
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return layout;
        }
        long layoutBytes = attributes.Count * 32L + 64L;
        layout = RegisterCachedObject(_inputLayoutCache, key, CreateInputLayout(vertexBytecode, attributes), layoutBytes, trackPipelineCacheBytes: true);
        Interlocked.Increment(ref _inputLayoutsCreated);
        ShaderArtifactShareHub.Default.Telemetry.RecordStage(
            ShaderPipelineStage.PipelineCreation,
            Stopwatch.GetTimestamp() - start);
        return layout;
    }

    private bool IsLastCachedInputLayoutReference(nint layout) => _inputLayoutCache.IsLastReference(layout);

    private void ReleaseCachedInputLayout(nint layout)
    {
        if (_inputLayoutCache.Release(layout, out long releasedBytes))
        {
            _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, releasedBytes);
            ReleaseOrDefer(layout, releasedBytes);
        }
    }

    private nint GetOrCreateBlendState(BlendDesc desc)
    {
        long start = Stopwatch.GetTimestamp();
        var key = BlendStateKey.FromNative(&desc);
        if (_blendCache.TryAcquire(key, out nint state))
        {
            Interlocked.Increment(ref _stateObjectCacheHits);
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return state;
        }
        state = RegisterCachedObject(_blendCache, key, CreateBlendState(desc), sizeof(BlendDesc), trackPipelineCacheBytes: true);
        Interlocked.Increment(ref _stateObjectsCreated);
        ShaderArtifactShareHub.Default.Telemetry.RecordStage(
            ShaderPipelineStage.PipelineCreation,
            Stopwatch.GetTimestamp() - start);
        return state;
    }

    private nint GetOrCreateDepthState(DepthDesc desc)
    {
        long start = Stopwatch.GetTimestamp();
        var key = DepthStencilStateKey.FromNative(in desc);
        if (_depthCache.TryAcquire(key, out nint state))
        {
            Interlocked.Increment(ref _stateObjectCacheHits);
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return state;
        }
        state = RegisterCachedObject(_depthCache, key, CreateDepthState(desc), sizeof(DepthDesc), trackPipelineCacheBytes: true);
        Interlocked.Increment(ref _stateObjectsCreated);
        ShaderArtifactShareHub.Default.Telemetry.RecordStage(
            ShaderPipelineStage.PipelineCreation,
            Stopwatch.GetTimestamp() - start);
        return state;
    }

    private nint GetOrCreateRasterizerState(RasterizerDesc desc)
    {
        long start = Stopwatch.GetTimestamp();
        var key = RasterizerStateKey.FromNative(in desc);
        if (_rasterizerCache.TryAcquire(key, out nint state))
        {
            Interlocked.Increment(ref _stateObjectCacheHits);
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return state;
        }
        state = RegisterCachedObject(_rasterizerCache, key, CreateRasterizerState(desc), sizeof(RasterizerDesc), trackPipelineCacheBytes: true);
        Interlocked.Increment(ref _stateObjectsCreated);
        ShaderArtifactShareHub.Default.Telemetry.RecordStage(
            ShaderPipelineStage.PipelineCreation,
            Stopwatch.GetTimestamp() - start);
        return state;
    }

    private nint GetOrCreateSamplerState(SamplerDesc desc)
    {
        long start = Stopwatch.GetTimestamp();
        var key = SamplerStateKey.FromNative(&desc);
        if (_samplerCache.TryAcquire(key, out nint state))
        {
            Interlocked.Increment(ref _stateObjectCacheHits);
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return state;
        }
        state = RegisterCachedObject(_samplerCache, key, CreateSamplerState(desc), sizeof(SamplerDesc), trackPipelineCacheBytes: true);
        Interlocked.Increment(ref _stateObjectsCreated);
        ShaderArtifactShareHub.Default.Telemetry.RecordStage(
            ShaderPipelineStage.PipelineCreation,
            Stopwatch.GetTimestamp() - start);
        return state;
    }

    private void ReleaseCachedState<TKey>(D3D11ObjectCache<TKey> cache, nint pointer) where TKey : notnull
    {
        if (pointer == 0)
            return;
        if (cache.Release(pointer, out long releasedBytes))
        {
            if (releasedBytes > 0L)
            {
                _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, releasedBytes);
            }
            ReleaseOrDefer(pointer, releasedBytes);
        }
    }

    private nint RegisterCachedObject<TKey>(
        D3D11ObjectCache<TKey> cache,
        TKey key,
        nint pointer,
        long byteSize,
        bool trackPipelineCacheBytes) where TKey : notnull
    {
        if (pointer == 0)
            return 0;
        try
        {
            if (cache.Register(key, pointer, byteSize))
            {
                if (trackPipelineCacheBytes && byteSize > 0L)
                {
                    _lifetime.TrackCategory(GpuMemoryCategory.PipelineCaches, byteSize);
                }
            }
            else
            {
                _lifetime.ReleaseTracked(pointer);
            }
            return pointer;
        }
        catch
        {
            _lifetime.ReleaseTracked(pointer);
            throw;
        }
    }

    private nint CreateShader(byte[] bytecode, ShaderPreviewProgramKind kind)
    {
        nint shader = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, void*, nuint, nint, nint*, int>)Slot(_device, kind switch
        {
            ShaderPreviewProgramKind.Vertex => 12,
            ShaderPreviewProgramKind.Geometry => 13,
            ShaderPreviewProgramKind.Pixel => 15,
            ShaderPreviewProgramKind.Hull => 16,
            ShaderPreviewProgramKind.Domain => 17,
            ShaderPreviewProgramKind.Compute => 18,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        });
        fixed (byte* code = bytecode)
        {
            return Keep(create(_device, code, (nuint)bytecode.Length, 0, &shader), shader,
                $"create the {kind.ToString().ToLowerInvariant()} shader");
        }
    }

    private nint CreateBlendState(BlendDesc desc) => CreateState(20, &desc, "create the blend state");
    private nint CreateDepthState(DepthDesc desc) => CreateState(21, &desc, "create the depth state");
    private nint CreateRasterizerState(RasterizerDesc desc) => CreateState(22, &desc, "create the rasterizer state");
    private nint CreateSamplerState(SamplerDesc desc) => CreateState(23, &desc, "create the sampler state");

    private nint CreateState(int slot, void* desc, string operation)
    {
        nint state = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, void*, nint*, int>)Slot(_device, slot);
        return Keep(create(_device, desc, &state), state, operation);
    }

    private GraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        _graphicsPipelines.TryGet(handle.Id, out var resource) ? resource : throw new InvalidOperationException("Invalid graphics pipeline handle.");

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (handle.IsValid && _samplers.Remove(handle.Id, out nint sampler))
        {
            if (sampler != 0 && _samplerCache.IsLastReference(sampler))
            {
                for (int i = 0; i < _boundSamplers.Length; i++)
                {
                    if (_boundSamplers[i] == sampler)
                    {
                        int stage = i / SamplerSlots;
                        int slot = i % SamplerSlots;
                        _boundSamplers[i] = 0;
                        Bind(0, slot, GetSamplerMethodSlot((ShaderPreviewProgramKind)stage));
                    }
                }
            }
            ReleaseCachedState(_samplerCache, sampler);
        }
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (handle.IsValid && _graphicsPipelines.Remove(handle.Id, out var pipeline))
        {
            bool isBoundPipeline = _boundGraphicsPipelineId == handle.Id;
            if (isBoundPipeline)
            {
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Blend != 0 && _boundBlend == pipeline.Blend && _blendCache.IsLastReference(pipeline.Blend))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)Slot(_context, 35))(_context, 0, null, uint.MaxValue);
                _boundBlend = 0;
                _hasBoundBlend = false;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Depth != 0 && _boundDepthState == pipeline.Depth && _depthCache.IsLastReference(pipeline.Depth))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 36))(_context, 0, 0);
                _boundDepthState = 0;
                _hasBoundDepthState = false;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Rasterizer != 0 && _boundRasterizer == pipeline.Rasterizer && _rasterizerCache.IsLastReference(pipeline.Rasterizer))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 43))(_context, 0);
                _boundRasterizer = 0;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Layout != 0 && _boundInputLayout == pipeline.Layout && IsLastCachedInputLayoutReference(pipeline.Layout))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 17))(_context, 0);
                _boundInputLayout = 0;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Vertex != 0 && _boundVs == pipeline.Vertex && IsLastCachedShaderReference(pipeline.Vertex))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, 11))(_context, 0, null, 0);
                _boundVs = 0;
                _activeShaderSrvSigs[(int)ShaderPreviewProgramKind.Vertex] = null;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Pixel != 0 && _boundPs == pipeline.Pixel && IsLastCachedShaderReference(pipeline.Pixel))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, 9))(_context, 0, null, 0);
                _boundPs = 0;
                _activeShaderSrvSigs[(int)ShaderPreviewProgramKind.Pixel] = null;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Hull != 0 && _boundHull == pipeline.Hull && IsLastCachedShaderReference(pipeline.Hull))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, 60))(_context, 0, null, 0);
                _boundHull = 0;
                _activeShaderSrvSigs[(int)ShaderPreviewProgramKind.Hull] = null;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Domain != 0 && _boundDomain == pipeline.Domain && IsLastCachedShaderReference(pipeline.Domain))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, 64))(_context, 0, null, 0);
                _boundDomain = 0;
                _activeShaderSrvSigs[(int)ShaderPreviewProgramKind.Domain] = null;
                _boundGraphicsPipelineId = 0;
            }
            if (pipeline.Geometry != 0 && _boundGeometry == pipeline.Geometry && IsLastCachedShaderReference(pipeline.Geometry))
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Slot(_context, 23))(_context, 0, null, 0);
                _boundGeometry = 0;
                _activeShaderSrvSigs[(int)ShaderPreviewProgramKind.Geometry] = null;
                _boundGraphicsPipelineId = 0;
            }

            ReleasePipelineReferences(pipeline);
        }
    }

    private void ReleasePipelineReferences(in GraphicsPipelineResource pipeline)
    {
        ReleaseCachedState(_rasterizerCache, pipeline.Rasterizer);
        ReleaseCachedState(_depthCache, pipeline.Depth);
        ReleaseCachedState(_blendCache, pipeline.Blend);
        ReleaseCachedShader(pipeline.Domain);
        ReleaseCachedShader(pipeline.Hull);
        ReleaseCachedShader(pipeline.Geometry);
        ReleaseCachedShader(pipeline.Pixel);
        ReleaseCachedShader(pipeline.Vertex);
        ReleaseCachedInputLayout(pipeline.Layout);
    }

    internal int CachedShaderCount => _shaderCache.Count;
    internal int CachedInputLayoutCount => _inputLayoutCache.Count;
    internal int CachedBlendStateCount => _blendCache.Count;
    internal int CachedDepthStateCount => _depthCache.Count;
    internal int CachedRasterizerStateCount => _rasterizerCache.Count;
    internal int CachedSamplerStateCount => _samplerCache.Count;
    internal long ShadersCreated => Interlocked.Read(ref _shadersCreated);
    internal long ShaderCacheHits => Interlocked.Read(ref _shaderCacheHits);
    internal long InputLayoutsCreated => Interlocked.Read(ref _inputLayoutsCreated);
    internal long InputLayoutCacheHits => Interlocked.Read(ref _inputLayoutCacheHits);
    internal long StateObjectsCreated => Interlocked.Read(ref _stateObjectsCreated);
    internal long StateObjectCacheHits => Interlocked.Read(ref _stateObjectCacheHits);

    private static int NormalizeFloatBits(float value) =>
        value == 0f ? 0 : float.IsNaN(value) ? 0x7FC00000 : BitConverter.SingleToInt32Bits(value);

    private readonly record struct ShaderCacheKey(ShaderPreviewProgramKind Kind, int ByteLength, ShaderContentDigest BytecodeDigest);
    private readonly record struct InputLayoutCacheKey(int BytecodeLength, ShaderContentDigest VsDigest, int AttributeCount, ShaderContentDigest AttributesDigest);

    private readonly record struct BlendTargetKey(
        int Enabled,
        int Source,
        int Destination,
        int Operation,
        int SourceAlpha,
        int DestinationAlpha,
        int AlphaOperation,
        byte ColorMask)
    {
        internal static BlendTargetKey FromNative(in BlendTarget target) =>
            new(target.Enabled, target.Source, target.Destination, target.Operation,
                target.SourceAlpha, target.DestinationAlpha, target.AlphaOperation, target.ColorMask);
    }

    private readonly record struct BlendStateKey(
        int AlphaToCoverage,
        int IndependentBlend,
        BlendTargetKey Target0,
        BlendTargetKey Target1,
        BlendTargetKey Target2,
        BlendTargetKey Target3,
        BlendTargetKey Target4,
        BlendTargetKey Target5,
        BlendTargetKey Target6,
        BlendTargetKey Target7)
    {
        internal static BlendStateKey FromNative(BlendDesc* desc)
        {
            if (desc->IndependentBlend == 0)
            {
                return new BlendStateKey(
                    desc->AlphaToCoverage,
                    0,
                    BlendTargetKey.FromNative(in desc->Target),
                    default, default, default, default, default, default, default);
            }

            BlendTarget* first = &desc->Target;
            return new BlendStateKey(
                desc->AlphaToCoverage,
                1,
                BlendTargetKey.FromNative(in first[0]),
                BlendTargetKey.FromNative(in first[1]),
                BlendTargetKey.FromNative(in first[2]),
                BlendTargetKey.FromNative(in first[3]),
                BlendTargetKey.FromNative(in first[4]),
                BlendTargetKey.FromNative(in first[5]),
                BlendTargetKey.FromNative(in first[6]),
                BlendTargetKey.FromNative(in first[7]));
        }
    }

    private readonly record struct DepthStencilStateKey(
        int Enable,
        int WriteMask,
        int Function,
        int StencilEnable,
        byte StencilReadMask,
        byte StencilWriteMask,
        int FrontFail,
        int FrontDepthFail,
        int FrontPass,
        int FrontFunction,
        int BackFail,
        int BackDepthFail,
        int BackPass,
        int BackFunction)
    {
        internal static DepthStencilStateKey FromNative(in DepthDesc desc) =>
            new(desc.Enable, desc.WriteMask, desc.Function, desc.StencilEnable,
                desc.StencilReadMask, desc.StencilWriteMask,
                desc.Front.Fail, desc.Front.DepthFail, desc.Front.Pass, desc.Front.Function,
                desc.Back.Fail, desc.Back.DepthFail, desc.Back.Pass, desc.Back.Function);
    }

    private readonly record struct RasterizerStateKey(
        int FillMode,
        int CullMode,
        int FrontCounterClockwise,
        int DepthBias,
        int DepthBiasClampBits,
        int SlopeScaledDepthBiasBits,
        int DepthClipEnable,
        int ScissorEnable,
        int MultisampleEnable,
        int AntialiasedLineEnable)
    {
        internal static RasterizerStateKey FromNative(in RasterizerDesc desc) =>
            new(desc.FillMode, desc.CullMode, desc.FrontCounterClockwise, desc.DepthBias,
                NormalizeFloatBits(desc.DepthBiasClamp), NormalizeFloatBits(desc.SlopeScaledDepthBias),
                desc.DepthClipEnable, desc.ScissorEnable, desc.MultisampleEnable, desc.AntialiasedLineEnable);
    }

    private readonly record struct SamplerStateKey(
        uint Filter,
        uint AddressU,
        uint AddressV,
        uint AddressW,
        int LodBiasBits,
        uint MaxAnisotropy,
        uint Comparison,
        int Border0Bits,
        int Border1Bits,
        int Border2Bits,
        int Border3Bits,
        int MinLodBits,
        int MaxLodBits)
    {
        internal static SamplerStateKey FromNative(SamplerDesc* desc) =>
            new(desc->Filter, desc->AddressU, desc->AddressV, desc->AddressW,
                NormalizeFloatBits(desc->LodBias), desc->MaxAnisotropy, desc->Comparison,
                NormalizeFloatBits(desc->BorderColor[0]),
                NormalizeFloatBits(desc->BorderColor[1]),
                NormalizeFloatBits(desc->BorderColor[2]),
                NormalizeFloatBits(desc->BorderColor[3]),
                NormalizeFloatBits(desc->MinLod),
                NormalizeFloatBits(desc->MaxLod));
    }

    private readonly record struct GraphicsPipelineResource(nint Layout, nint Vertex, nint Pixel, nint Geometry,
        nint Hull, nint Domain, nint Blend, nint Depth, nint Rasterizer, RegisterMap? Bindings = null);
    private readonly record struct ComputePipelineResource(nint Shader, RegisterMap? Bindings);
}
