using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private readonly D3D11SlotTable<nint> _samplers = new(32);
    private readonly D3D11SlotTable<GraphicsPipelineResource> _graphicsPipelines = new(64);
    private readonly D3D11SlotTable<nint> _computePipelines = new(16);

    private readonly D3D11ObjectCache<ShaderCacheKey> _shaderCache = new();
    private readonly D3D11ObjectCache<InputLayoutCacheKey> _inputLayoutCache = new();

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
        nint sampler = CreateSamplerState(samplerDesc);
        long samplerBytes = sizeof(SamplerDesc);
        int id = 0;
        bool tracked = false;
        try
        {
            _lifetime.TrackCategory(GpuMemoryCategory.PipelineCaches, samplerBytes);
            tracked = true;
            id = _samplers.Add(sampler);
            return new GpuSamplerHandle(id);
        }
        catch
        {
            if (id != 0)
            {
                _samplers.Remove(id, out _);
            }
            if (tracked)
            {
                _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, samplerBytes);
            }
            _lifetime.ReleaseTracked(sampler);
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
        var attributes = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
        nint layout = 0, vertex = 0, pixel = 0, geometry = 0, hull = 0, domain = 0, blend = 0, depth = 0, rasterizer = 0;
        try
        {
            layout = GetOrCreateInputLayout(desc.Vertex.Bytecode, attributes);
            vertex = GetOrCreateShader(desc.Vertex.Bytecode, ShaderPreviewProgramKind.Vertex);
            pixel = desc.Fragment != null ? GetOrCreateShader(desc.Fragment.Bytecode, ShaderPreviewProgramKind.Pixel) : 0;
            geometry = desc.Geometry != null ? GetOrCreateShader(desc.Geometry.Bytecode, ShaderPreviewProgramKind.Geometry) : 0;
            hull = desc.Hull != null ? GetOrCreateShader(desc.Hull.Bytecode, ShaderPreviewProgramKind.Hull) : 0;
            domain = desc.Domain != null ? GetOrCreateShader(desc.Domain.Bytecode, ShaderPreviewProgramKind.Domain) : 0;
            blend = desc.DepthOnly ? 0 : CreateBlend(desc.State, desc.ColorTargetBlends);
            if (blend != 0)
            {
                _lifetime.TrackCategory(GpuMemoryCategory.PipelineCaches, sizeof(BlendDesc));
            }
            depth = CreateDepth(desc.State);
            if (depth != 0)
            {
                _lifetime.TrackCategory(GpuMemoryCategory.PipelineCaches, sizeof(DepthDesc));
            }
            rasterizer = CreateRasterizerState(new RasterizerDesc
            {
                FillMode = 3,
                CullMode = (int)desc.State.Cull,
                FrontCounterClockwise = desc.FrontCounterClockwise ? 1 : 0,
                DepthClipEnable = desc.State.ZClip ? 1 : 0,
                DepthBias = desc.State.OffsetUnits,
                SlopeScaledDepthBias = desc.State.OffsetFactor,
                MultisampleEnable = desc.Multisampled ? 1 : 0
            });
            if (rasterizer != 0)
            {
                _lifetime.TrackCategory(GpuMemoryCategory.PipelineCaches, sizeof(RasterizerDesc));
            }

            int id = _graphicsPipelines.Add(new GraphicsPipelineResource(layout, vertex, pixel, geometry, hull, domain, blend, depth, rasterizer));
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
        nint shader = GetOrCreateShader(desc.Kernel.Stage.Bytecode, ShaderPreviewProgramKind.Compute);
        try
        {
            int id = _computePipelines.Add(shader);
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
        if (handle.IsValid && _computePipelines.Remove(handle.Id, out nint shader))
        {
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
        return CreateDepthState(new DepthDesc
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

    private nint CreateBlend(ShaderPreviewState state, IReadOnlyList<PreviewRenderTargetBlendDesc>? targetBlends)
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
            AlphaToCoverage = state.AlphaToMask ? 1 : 0,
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
        return CreateBlendState(desc);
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

    private static (ulong HashA, ulong HashB) ComputeBytecodeHash(ReadOnlySpan<byte> data)
    {
        // 128-bit FNV-1a / Murmur-style dual-lane hash over 8-byte words for fast collision-resistant keying
        // (paired with exact byte length in cache keys).
        ulong h1 = 0xCBF29CE484222325UL ^ (ulong)data.Length;
        ulong h2 = 0x9E3779B97F4A7C15UL ^ ((ulong)data.Length * 0xBF58476D1CE4E5B9UL);
        int i = 0;
        int len = data.Length;
        while (i + 8 <= len)
        {
            ulong word = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i, 8));
            h1 ^= word;
            h1 *= 0x100000001B3UL;
            h2 ^= BitOperations.RotateLeft(word, 27);
            h2 *= 0x94D049BB133111EBUL;
            i += 8;
        }
        while (i < len)
        {
            byte b = data[i++];
            h1 ^= b;
            h1 *= 0x100000001B3UL;
            h2 ^= ((ulong)b << ((i & 7) * 8));
            h2 *= 0x94D049BB133111EBUL;
        }
        h1 ^= h1 >> 33;
        h1 *= 0xFF51AFD7ED558CCDUL;
        h1 ^= h1 >> 33;
        h2 ^= h2 >> 30;
        h2 *= 0xBF58476D1CE4E5B9UL;
        h2 ^= h2 >> 27;
        return (h1, h2);
    }

    private static (ulong HashA, ulong HashB) ComputeAttributesHash(IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        ulong h1 = 0xCBF29CE484222325UL ^ (ulong)attributes.Count;
        ulong h2 = 0x9E3779B97F4A7C15UL ^ (ulong)attributes.Count;
        for (int i = 0; i < attributes.Count; i++)
        {
            var a = attributes[i];
            ulong packed = ((ulong)(uint)a.SemanticIndex << 48)
                | ((ulong)(uint)a.InputSlot << 36)
                | ((ulong)(uint)a.ByteOffset << 16)
                | ((ulong)(uint)a.ComponentCount << 8)
                | (uint)a.Format;
            h1 ^= packed;
            h1 *= 0x100000001B3UL;
            h2 ^= BitOperations.RotateLeft(packed, 19);
            h2 *= 0x94D049BB133111EBUL;

            string name = a.SemanticName;
            for (int c = 0; c < name.Length; c++)
            {
                ulong ch = name[c];
                h1 ^= ch;
                h1 *= 0x100000001B3UL;
                h2 ^= ch * 0xBF58476D1CE4E5B9UL;
            }
            h1 ^= 0xFFUL;
            h1 *= 0x100000001B3UL;
        }
        return (h1, h2);
    }

    private nint GetOrCreateShader(byte[] bytecode, ShaderPreviewProgramKind kind)
    {
        var (hashA, hashB) = ComputeBytecodeHash(bytecode);
        var key = new ShaderCacheKey(kind, bytecode.Length, hashA, hashB);
        if (_shaderCache.TryAcquire(key, out var shader))
            return shader;
        shader = RegisterCachedObject(_shaderCache, key, CreateShader(bytecode, kind), bytecode.Length, trackPipelineCacheBytes: true);
        if (shader != 0 && !_shaderSrvSignatures.ContainsKey(shader))
        {
            var sig = BuildShaderSrvSignature(bytecode);
            if (sig != null)
            {
                _shaderSrvSignatures[shader] = sig;
            }
        }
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
        var (vsA, vsB) = ComputeBytecodeHash(vertexBytecode);
        var (attrA, attrB) = ComputeAttributesHash(attributes);
        var key = new InputLayoutCacheKey(vertexBytecode.Length, vsA, vsB, attributes.Count, attrA, attrB);
        if (_inputLayoutCache.TryAcquire(key, out var layout))
            return layout;
        long layoutBytes = attributes.Count * 32L + 64L;
        return RegisterCachedObject(_inputLayoutCache, key, CreateInputLayout(vertexBytecode, attributes), layoutBytes, trackPipelineCacheBytes: true);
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
            long samplerBytes = sizeof(SamplerDesc);
            _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, samplerBytes);
            ReleaseOrDefer(sampler, samplerBytes);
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
                if (pipeline.Blend != 0 && _boundBlend == pipeline.Blend)
                {
                    ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)Slot(_context, 35))(_context, 0, null, uint.MaxValue);
                    _boundBlend = 0;
                    _hasBoundBlend = false;
                }
                if (pipeline.Depth != 0 && _boundDepthState == pipeline.Depth)
                {
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 36))(_context, 0, 0);
                    _boundDepthState = 0;
                    _hasBoundDepthState = false;
                }
                if (pipeline.Rasterizer != 0 && _boundRasterizer == pipeline.Rasterizer)
                {
                    ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(_context, 43))(_context, 0);
                    _boundRasterizer = 0;
                }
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
        if (pipeline.Rasterizer != 0)
        {
            long bytes = sizeof(RasterizerDesc);
            _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, bytes);
            ReleaseOrDefer(pipeline.Rasterizer, bytes);
        }
        if (pipeline.Depth != 0)
        {
            long bytes = sizeof(DepthDesc);
            _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, bytes);
            ReleaseOrDefer(pipeline.Depth, bytes);
        }
        if (pipeline.Blend != 0)
        {
            long bytes = sizeof(BlendDesc);
            _lifetime.UntrackCategory(GpuMemoryCategory.PipelineCaches, bytes);
            ReleaseOrDefer(pipeline.Blend, bytes);
        }
        ReleaseCachedShader(pipeline.Domain);
        ReleaseCachedShader(pipeline.Hull);
        ReleaseCachedShader(pipeline.Geometry);
        ReleaseCachedShader(pipeline.Pixel);
        ReleaseCachedShader(pipeline.Vertex);
        ReleaseCachedInputLayout(pipeline.Layout);
    }

    internal int CachedShaderCount => _shaderCache.Count;
    internal int CachedInputLayoutCount => _inputLayoutCache.Count;


    private readonly record struct ShaderCacheKey(ShaderPreviewProgramKind Kind, int ByteLength, ulong HashA, ulong HashB);
    private readonly record struct InputLayoutCacheKey(int BytecodeLength, ulong VsHashA, ulong VsHashB, int AttributeCount, ulong AttrHashA, ulong AttrHashB);

    private readonly record struct GraphicsPipelineResource(nint Layout, nint Vertex, nint Pixel, nint Geometry,
        nint Hull, nint Domain, nint Blend, nint Depth, nint Rasterizer);
}
