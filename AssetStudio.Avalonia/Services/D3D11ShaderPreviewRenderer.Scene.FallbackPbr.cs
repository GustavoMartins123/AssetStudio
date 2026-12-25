#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private sealed class FallbackSceneMaterial(
            FallbackPbrMaterialData data,
            ShaderPreviewRenderer.GpuTexture baseMap,
            ShaderPreviewRenderer.GpuTexture normalMap,
            ShaderPreviewRenderer.GpuTexture maskMap,
            ShaderPreviewRenderer.GpuTexture emissionMap,
            GpuSamplerHandle materialSampler,
            FallbackSurfaceFlags staticFlags,
            bool doubleSided,
            bool transparent,
            int renderQueue)
        {
            public FallbackPbrMaterialData Data { get; } = data;
            public bool IsLit { get; } = !data.IsWater && !data.IsToon && !data.IsUnlit;
            public float Metallic { get; } = data.ResolveMetallic(builtIn: false);
            public float StandardMetallic { get; } = data.ResolveMetallic(builtIn: true);
            public ShaderPreviewRenderer.GpuTexture BaseMap { get; } = baseMap;
            public ShaderPreviewRenderer.GpuTexture NormalMap { get; } = normalMap;
            public ShaderPreviewRenderer.GpuTexture MaskMap { get; } = maskMap;
            public ShaderPreviewRenderer.GpuTexture EmissionMap { get; } = emissionMap;
            public GpuSamplerHandle MaterialSampler { get; } = materialSampler;
            public FallbackSurfaceFlags StaticFlags { get; } = staticFlags;
            public bool DoubleSided { get; } = doubleSided;
            public bool Transparent { get; } = transparent;
            public int RenderQueue { get; } = renderQueue;
            public int DenseSlot { get; set; }
            public long LastOpaqueFrame { get; set; }
            public ulong ShadowRevision { get; set; }
            public HdrpLitResources? HdrpLit { get; init; }
        }

        private FallbackSceneMaterial?[] _denseFallbackMaterials = new FallbackSceneMaterial?[64];
        private readonly int[] _fallbackPosDirectSlots = new int[DirectTableLimit];
        private readonly int[] _fallbackNegDirectSlots = new int[DirectTableLimit];
        private readonly Dictionary<int, int> _fallbackOverflowSlots = new();
        private readonly Stack<int> _freeFallbackSlots = new();
        private int _fallbackSlotHighWater;
        private int _fallbackMaterialCount;
        private readonly Dictionary<(int TextureIndex, bool Srgb), ShaderPreviewRenderer.GpuTexture> _fallbackSceneTextures = new();
        private readonly Dictionary<(bool DoubleSided, bool Transparent, bool FrontCcw, PreviewVertexLayoutKind Layout, PbrPass Pass, bool Ssr), GpuGraphicsPipelineHandle> _fallbackPbrPipelines = new();
        private readonly Dictionary<(bool DoubleSided, bool Transparent, bool FrontCcw, PreviewVertexLayoutKind Layout, PbrPass Pass, bool Ssr), GpuGraphicsPipelineHandle> _fallbackPbrInstancedPipelines = new();
        private readonly Dictionary<(bool DoubleSided, bool Transparent, bool FrontCcw, PreviewVertexLayoutKind Layout, PbrPass Pass, bool Ssr), GpuGraphicsPipelineHandle> _fallbackPbrInstancedIndirectPipelines = new();
        private readonly Dictionary<(int WrapU, int WrapV), GpuSamplerHandle> _fallbackMaterialSamplers = new();

        private GpuBufferHandle _fallbackFrameCb;
        private GpuBufferHandle _hdrpProbeBlendCb;
        private GpuBufferHandle _fallbackObjectCb;
        private GpuBufferHandle _fallbackInstanceCb;
        private FallbackInstanceData[]? _fallbackInstancePackScratch;
        private GpuSamplerHandle _fallbackLinearWrapSampler;
        private GpuSamplerHandle _fallbackLinearClampSampler;
        private GpuSamplerHandle _fallbackShadowCmpSampler;
        private ShaderPreviewRenderer.GpuTexture _fallbackWhiteTex;
        private ShaderPreviewRenderer.GpuTexture _fallbackNormalTex;
        private ShaderPreviewRenderer.GpuTexture _fallbackDirLightmapTex;
        private GpuTextureHandle _fallbackEmptyShadowMap;
        private bool _fallbackResourcesInitialized;
        private SceneFrameCb _cachedFallbackFrameCb;
        private CbRingSlice _fallbackFrameRingSlice;
        private long _fallbackFrameRingValidSeq = -1;

        // Camera color resolve and built-in gamma opaque and transparent merge.
        private GpuGraphicsPipelineHandle _acesTonemapResolvePipeline;
        private GpuBufferHandle _cameraColorBuffer;
        private NumericsVector4 _cameraColorParameters;
        private NumericsVector4 _cameraColorOptions;
        private GpuGraphicsPipelineHandle _builtinGammaMergePipeline;
        private GpuGraphicsPipelineHandle _builtinGammaTransparentMergePipeline;
        private GpuGraphicsPipelineHandle _linearToSrgbCopyPipeline;
        private bool _postPipelinesInitialized;

        // Unified extra targets (rebuilt on resize)
        private GpuTextureHandle _builtinGammaTarget;
        private int _builtinGammaWidth;
        private int _builtinGammaHeight;
        private ShaderPreviewRenderer.GpuTexture _builtinGammaOpaqueCopy;
        private int _builtinGammaOpaqueCopyWidth;
        private int _builtinGammaOpaqueCopyHeight;
        private long _opaqueCopyVersion;
        private long _builtinGammaOpaqueCopyVersion = -1;
        private readonly List<Scene3DShaderDraw> _legacyTransparentRunScratch = new();

        public int FallbackMaterialCount => _fallbackMaterialCount;

        public int FallbackSceneTextureCount => _fallbackSceneTextures.Count;

        public bool HasFallbackMaterial(int key) => TryGetFallbackMaterialSlot(key, out _);

        private void InitFallbackDenseTables()
        {
            Array.Fill(_fallbackPosDirectSlots, -1);
            Array.Fill(_fallbackNegDirectSlots, -1);
        }

        private bool TryGetFallbackMaterialSlot(int key, out int slot)
        {
            if ((uint)key < DirectTableLimit)
            {
                slot = _fallbackPosDirectSlots[key];
                return slot >= 0;
            }
            if (key < 0 && key != int.MinValue && (uint)(-key) < DirectTableLimit)
            {
                slot = _fallbackNegDirectSlots[-key];
                return slot >= 0;
            }
            return _fallbackOverflowSlots.TryGetValue(key, out slot);
        }

        private bool TryGetFallbackMaterial(int key, out FallbackSceneMaterial material)
        {
            if (TryGetFallbackMaterialSlot(key, out int slot))
            {
                material = _denseFallbackMaterials[slot]!;
                return true;
            }
            material = null!;
            return false;
        }

        private FallbackSceneMaterial GetFallbackMaterialByKey(int key)
        {
            if (TryGetFallbackMaterialSlot(key, out int slot))
            {
                return _denseFallbackMaterials[slot]!;
            }
            throw new KeyNotFoundException($"Fallback material key {key} was not found.");
        }

        private void SetFallbackMaterialEntry(int key, FallbackSceneMaterial material)
        {
            material.ShadowRevision = ++_shadowResourceRevision;
            if (TryGetFallbackMaterialSlot(key, out int existingSlot))
            {
                ReleaseHdrpLit(_denseFallbackMaterials[existingSlot]);
                material.DenseSlot = existingSlot;
                _denseFallbackMaterials[existingSlot] = material;
                return;
            }

            int slot = _freeFallbackSlots.Count > 0 ? _freeFallbackSlots.Pop() : _fallbackSlotHighWater++;
            if (slot >= _denseFallbackMaterials.Length)
            {
                Array.Resize(ref _denseFallbackMaterials, _denseFallbackMaterials.Length * 2);
            }
            material.DenseSlot = slot;
            _denseFallbackMaterials[slot] = material;
            if ((uint)key < DirectTableLimit)
            {
                _fallbackPosDirectSlots[key] = slot;
            }
            else if (key < 0 && key != int.MinValue && (uint)(-key) < DirectTableLimit)
            {
                _fallbackNegDirectSlots[-key] = slot;
            }
            else
            {
                _fallbackOverflowSlots[key] = slot;
            }
            _fallbackMaterialCount++;
        }

        private void RemoveFallbackMaterialEntry(int key)
        {
            int slot;
            if ((uint)key < DirectTableLimit)
            {
                slot = _fallbackPosDirectSlots[key];
                if (slot < 0) return;
                _fallbackPosDirectSlots[key] = -1;
            }
            else if (key < 0 && key != int.MinValue && (uint)(-key) < DirectTableLimit)
            {
                slot = _fallbackNegDirectSlots[-key];
                if (slot < 0) return;
                _fallbackNegDirectSlots[-key] = -1;
            }
            else if (!_fallbackOverflowSlots.Remove(key, out slot))
            {
                return;
            }

            ReleaseHdrpLit(_denseFallbackMaterials[slot]);
            _denseFallbackMaterials[slot] = null;
            _freeFallbackSlots.Push(slot);
            _fallbackMaterialCount--;
            _shadowResourceRevision++;
        }

        public bool HasFallbackSceneTexture(int textureIndex, bool srgb) =>
            _fallbackSceneTextures.ContainsKey((textureIndex, srgb));

        public void UploadFallbackSceneTexture(int textureIndex, ShaderPreviewTexture texture, bool srgb)
        {
            ArgumentNullException.ThrowIfNull(texture);
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (textureIndex < 0)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                EnsureFallbackPbrResources();
                bool effectiveSrgb = srgb && texture.Srgb;
                var prepared = texture.Srgb == effectiveSrgb ? texture : texture with { Srgb = effectiveSrgb };
                var gpuTex = UploadFallbackTexture(prepared, effectiveSrgb ? "_FallbackBaseMap" : "_FallbackLinearMap");
                _fallbackSceneTextures[(textureIndex, srgb)] = gpuTex;
            }
        }

        public void SetFallbackMaterial(int key, FallbackPbrMaterialData data)
        {
            ArgumentNullException.ThrowIfNull(data);
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                EnsureFallbackPbrResources();

                var baseTex = ResolveFallbackMaterialTexture(data.BaseMap, data.BaseMapTextureIndex, srgb: true, "_FallbackBaseMap");
                var normalTex = ResolveFallbackMaterialTexture(data.NormalMap, data.NormalMapTextureIndex, srgb: false, "_FallbackNormalMap");
                var maskTex = ResolveFallbackMaterialTexture(data.MaskMap, data.MaskMapTextureIndex, srgb: false, "_FallbackMaskMap");
                var emissionTex = ResolveFallbackMaterialTexture(data.EmissionMap, data.EmissionMapTextureIndex, srgb: true, "_FallbackEmissionMap");

                int wrapU = data.WrapU >= 0 ? Math.Clamp(data.WrapU, 0, 3) : (data.BaseMap != null ? Math.Clamp(data.BaseMap.Wrap, 0, 3) : 0);
                int wrapV = data.WrapV >= 0 ? Math.Clamp(data.WrapV, 0, 3) : (data.BaseMap != null ? Math.Clamp(data.BaseMap.EffectiveWrapV, 0, 3) : wrapU);
                var materialSampler = GetFallbackMaterialSampler(wrapU, wrapV);

                bool alphaClip = data.AlphaMode == 1 || data.AutoAlphaClip;
                bool doubleSided = data.IsDoubleSided || alphaClip;

                var flags = FallbackSurfaceFlags.None;
                if (alphaClip) flags |= FallbackSurfaceFlags.AlphaClip;
                if (normalTex.Image.IsValid) flags |= FallbackSurfaceFlags.HasNormalMap;
                if (maskTex.Image.IsValid && data.MaskMode != FallbackMaskPackingMode.None) flags |= FallbackSurfaceFlags.HasMaskMap;
                if (emissionTex.Image.IsValid) flags |= FallbackSurfaceFlags.HasEmissionMap;
                if (data.IsUnlit) flags |= FallbackSurfaceFlags.Unlit;
                if (data.IsToon) flags |= FallbackSurfaceFlags.Toon;
                if (data.IsWater) flags |= FallbackSurfaceFlags.Water;
                if (doubleSided) flags |= FallbackSurfaceFlags.DoubleSided;
                if (data.UseVertexColor) flags |= FallbackSurfaceFlags.UseVertexColor;

                bool transparent = data.AlphaMode == 2;
                int queue = data.RenderQueue > 0 ? data.RenderQueue : (transparent ? 3000 : (alphaClip ? 2450 : 2000));
                var retainedData = (data.BaseMap != null || data.NormalMap != null || data.MaskMap != null || data.EmissionMap != null || data.HdrpMaps.Length != 0)
                    ? data with { BaseMap = null, NormalMap = null, MaskMap = null, EmissionMap = null, HdrpMaps = [] }
                    : data;
                SetFallbackMaterialEntry(key, new FallbackSceneMaterial(
                    retainedData, baseTex, normalTex, maskTex, emissionTex, materialSampler, flags, doubleSided, transparent, queue)
                {
                    HdrpLit = data.HdrpLit is { } lit ? CreateHdrpLitResources(lit, data.HdrpMaps) : null
                });
            }
        }

        private ShaderPreviewRenderer.GpuTexture ResolveFallbackMaterialTexture(
            ShaderPreviewTexture? inlineTexture,
            int gpuTextureIndex,
            bool srgb,
            string debugName)
        {
            if (inlineTexture != null)
            {
                return UploadFallbackTexture(inlineTexture, debugName);
            }

            if (gpuTextureIndex >= 0)
            {
                if (_fallbackSceneTextures.TryGetValue((gpuTextureIndex, srgb), out var uploaded))
                {
                    return uploaded;
                }
                if (srgb && _fallbackSceneTextures.TryGetValue((gpuTextureIndex, false), out var linearUploaded))
                {
                    return linearUploaded;
                }
            }

            return default;
        }

        private ShaderPreviewRenderer.GpuTexture UploadFallbackTexture(ShaderPreviewTexture texture, string name)
        {
            var prepared = texture with
            {
                Filter = 2,
                Anisotropy = Math.Max(texture.Anisotropy, 8)
            };
            return GetOrUploadSharedTexture(prepared, name, generateMips: true, retainReferenceCache: false);
        }

        private GpuSamplerHandle GetFallbackMaterialSampler(int wrapU, int wrapV)
        {
            if (wrapU == 0 && wrapV == 0)
            {
                return _fallbackLinearWrapSampler;
            }

            var key = (wrapU, wrapV);
            if (!_fallbackMaterialSamplers.TryGetValue(key, out var sampler))
            {
                sampler = _device.CreateSampler(new PreviewSamplerDesc(
                    FilterMode: 2,
                    WrapMode: wrapU,
                    Anisotropy: 8,
                    WrapV: wrapV));
                _fallbackMaterialSamplers.Add(key, sampler);
            }
            return sampler;
        }

        public void RemoveFallbackMaterial(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RemoveFallbackMaterialEntry(key);
            InvalidateGpuOcclusionHistory();
        }

        private void EnsureFallbackPbrResources()
        {
            if (_fallbackResourcesInitialized)
            {
                return;
            }

            _fallbackFrameCb = _device.CreateBuffer<SceneFrameCb>([SceneFrameCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);
            _fallbackObjectCb = _device.CreateBuffer<FallbackObjectCb>([FallbackObjectCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);
            _fallbackLinearWrapSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 0, Anisotropy: 8));
            if (!_fallbackLinearClampSampler.IsValid)
            {
                _fallbackLinearClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 1));
            }
            _fallbackShadowCmpSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 1,
                Anisotropy: 1,
                MipBias: 0f,
                Comparison: true,
                ComparisonFunc: ShaderPreviewDepth.GEqual,
                BorderZero: true));
            _fallbackWhiteTex = CreateSolidInternalTexture2D(255, 255, 255, 255, wrapMode: 0);
            _fallbackNormalTex = CreateSolidInternalTexture2D(128, 128, 255, 255, wrapMode: 0);
            _fallbackDirLightmapTex = CreateSolidInternalTexture2D(128, 128, 128, 128, wrapMode: 1);
            _fallbackEmptyShadowMap = _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.ClearDepth(_fallbackEmptyShadowMap, 0f, clearStencil: false);
            _fallbackResourcesInitialized = true;
        }

        private void EnsureFullscreenPostPipelines()
        {
            if (_postPipelinesInitialized)
            {
                return;
            }

            var fullscreenState = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            };

            _acesTonemapResolvePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.AcesTonemapResolvePs),
                State: fullscreenState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _cameraColorBuffer = _device.CreateBuffer<NumericsVector4>([default, default], PreviewBufferKind.Constant, mutable: true);

            _builtinGammaMergePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.BuiltinGammaMergePs),
                State: fullscreenState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            var gammaTransparentMergeState = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = true,
                Source = ShaderPreviewBlend.One,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                Operation = ShaderPreviewBlendOp.Add,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };

            _builtinGammaTransparentMergePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.BuiltinGammaTransparentMergePs),
                State: gammaTransparentMergeState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _linearToSrgbCopyPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.LinearToSrgbCopyPs),
                State: fullscreenState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            if (!_fallbackLinearClampSampler.IsValid)
            {
                _fallbackLinearClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 1));
            }

            _postPipelinesInitialized = true;
        }

        private void EnsureBuiltinGammaTarget(int width, int height)
        {
            if (_builtinGammaTarget.IsValid && _builtinGammaWidth == width && _builtinGammaHeight == height)
            {
                return;
            }

            ReleaseTexture(_builtinGammaTarget);
            _builtinGammaTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                Srgb: false));
            _builtinGammaWidth = width;
            _builtinGammaHeight = height;
        }

        private ShaderPreviewRenderer.GpuTexture EnsureBuiltinGammaOpaqueCopy(int width, int height)
        {
            EnsureFullscreenPostPipelines();
            if (_builtinGammaOpaqueCopy.Image.IsValid
                && _builtinGammaOpaqueCopyWidth == width
                && _builtinGammaOpaqueCopyHeight == height)
            {
                return new ShaderPreviewRenderer.GpuTexture(_builtinGammaOpaqueCopy.Image, _fallbackLinearClampSampler);
            }

            ReleaseTexture(_builtinGammaOpaqueCopy.Image);
            var img = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Srgb: false));
            _builtinGammaOpaqueCopy = new ShaderPreviewRenderer.GpuTexture(img, _fallbackLinearClampSampler);
            _builtinGammaOpaqueCopyWidth = width;
            _builtinGammaOpaqueCopyHeight = height;
            _builtinGammaOpaqueCopyVersion = -1;
            return _builtinGammaOpaqueCopy;
        }

        private ShaderPreviewRenderer.GpuTexture CreateSolidInternalTexture2D(byte r, byte g, byte b, byte a, int wrapMode)
        {
            byte[] data = [r, g, b, a];
            var sub = new PreviewTextureSubresource(0, 4, 4, 4);
            var img = _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.ShaderResource,
                MipLevels: 1,
                ArraySize: 1),
                data,
                [sub]);
            var sampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: wrapMode));
            return new ShaderPreviewRenderer.GpuTexture(img, sampler);
        }

        private void ResetFallbackPbrSceneState()
        {
            for (int slot = 0; slot < _fallbackSlotHighWater; slot++)
            {
                ReleaseHdrpLit(_denseFallbackMaterials[slot]);
            }
            foreach (var sampler in _fallbackMaterialSamplers.Values)
            {
                ReleaseSampler(sampler);
            }
            _fallbackMaterialSamplers.Clear();
            Array.Clear(_denseFallbackMaterials, 0, _fallbackSlotHighWater);
            Array.Fill(_fallbackPosDirectSlots, -1);
            Array.Fill(_fallbackNegDirectSlots, -1);
            _fallbackOverflowSlots.Clear();
            _freeFallbackSlots.Clear();
            _fallbackSlotHighWater = 0;
            _fallbackMaterialCount = 0;
            _fallbackSceneTextures.Clear();
            _fallbackFrameRingSlice = default;
            _fallbackFrameRingValidSeq = -1;
            ReleaseTexture(_builtinGammaTarget);
            ReleaseTexture(_builtinGammaOpaqueCopy.Image);
            _builtinGammaTarget = default;
            _builtinGammaWidth = 0;
            _builtinGammaHeight = 0;
            _builtinGammaOpaqueCopy = default;
            _builtinGammaOpaqueCopyWidth = 0;
            _builtinGammaOpaqueCopyHeight = 0;
            _builtinGammaOpaqueCopyVersion = -1;
            _opaqueCopyVersion++;
        }

        private void DisposeFallbackPbrResources()
        {
            for (int slot = 0; slot < _fallbackSlotHighWater; slot++)
                ReleaseHdrpLit(_denseFallbackMaterials[slot]);
            ReleaseBuffer(_fallbackFrameCb);
            ReleaseBuffer(_hdrpProbeBlendCb);
            ReleaseBuffer(_cameraColorBuffer);
            _cameraColorBuffer = default;
            _cameraColorParameters = default;
            _cameraColorOptions = default;
            ReleaseBuffer(_fallbackObjectCb);
            ReleaseBuffer(_fallbackInstanceCb);
            _fallbackInstanceCb = default;
            _fallbackInstancePackScratch = null;
            ReleaseSampler(_fallbackLinearWrapSampler);
            ReleaseSampler(_fallbackLinearClampSampler);
            ReleaseSampler(_fallbackShadowCmpSampler);
            foreach (var sampler in _fallbackMaterialSamplers.Values)
            {
                ReleaseSampler(sampler);
            }
            _fallbackMaterialSamplers.Clear();
            ReleaseTexture(_fallbackWhiteTex.Image);
            ReleaseSampler(_fallbackWhiteTex.Sampler);
            ReleaseTexture(_fallbackNormalTex.Image);
            ReleaseSampler(_fallbackNormalTex.Sampler);
            ReleaseTexture(_fallbackDirLightmapTex.Image);
            ReleaseSampler(_fallbackDirLightmapTex.Sampler);
            ReleaseTexture(_fallbackEmptyShadowMap);
            ReleaseTexture(_builtinGammaTarget);
            ReleaseTexture(_builtinGammaOpaqueCopy.Image);

            _fallbackFrameCb = default;
            _hdrpProbeBlendCb = default;
            _fallbackObjectCb = default;
            _fallbackLinearWrapSampler = default;
            _fallbackLinearClampSampler = default;
            _fallbackShadowCmpSampler = default;
            _fallbackWhiteTex = default;
            _fallbackNormalTex = default;
            _fallbackDirLightmapTex = default;
            _fallbackEmptyShadowMap = default;
            _builtinGammaTarget = default;
            _builtinGammaWidth = 0;
            _builtinGammaHeight = 0;
            _builtinGammaOpaqueCopy = default;
            _builtinGammaOpaqueCopyWidth = 0;
            _builtinGammaOpaqueCopyHeight = 0;
            _builtinGammaOpaqueCopyVersion = -1;
            _opaqueCopyVersion = 0;
            _fallbackResourcesInitialized = false;
            _postPipelinesInitialized = false;
            ReleaseGraphicsPipeline(_acesTonemapResolvePipeline);
            ReleaseGraphicsPipeline(_builtinGammaMergePipeline);
            ReleaseGraphicsPipeline(_builtinGammaTransparentMergePipeline);
            ReleaseGraphicsPipeline(_linearToSrgbCopyPipeline);
            _acesTonemapResolvePipeline = default;
            _builtinGammaMergePipeline = default;
            _builtinGammaTransparentMergePipeline = default;
            _linearToSrgbCopyPipeline = default;
            Array.Clear(_denseFallbackMaterials, 0, _fallbackSlotHighWater);
            Array.Fill(_fallbackPosDirectSlots, -1);
            Array.Fill(_fallbackNegDirectSlots, -1);
            _fallbackOverflowSlots.Clear();
            _freeFallbackSlots.Clear();
            _fallbackSlotHighWater = 0;
            _fallbackMaterialCount = 0;
            _fallbackSceneTextures.Clear();
            foreach (var pipeline in _fallbackPbrPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _fallbackPbrPipelines.Clear();
            foreach (var pipeline in _fallbackPbrInstancedPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _fallbackPbrInstancedPipelines.Clear();
            foreach (var pipeline in _fallbackPbrInstancedIndirectPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _fallbackPbrInstancedIndirectPipelines.Clear();
        }
    }
}
