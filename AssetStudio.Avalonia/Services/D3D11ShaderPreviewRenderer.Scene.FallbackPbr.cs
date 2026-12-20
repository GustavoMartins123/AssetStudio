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

/// <summary>
/// Fail-closed transient contention exception raised when both D3D11 shared keyed-mutex
/// present slots remain temporarily busy during continuous presentation. Derives from
/// <see cref="InvalidOperationException"/> and never falls back to CPU pixel readback.
/// </summary>
internal sealed class D3D11SharedPresentBusyException(string message)
    : InvalidOperationException(message);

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
        private GpuGraphicsPipelineHandle _builtinGammaMergePipeline;
        private GpuGraphicsPipelineHandle _builtinGammaTransparentMergePipeline;
        private bool _postPipelinesInitialized;

        // Unified extra targets (rebuilt on resize)
        private GpuTextureHandle _builtinGammaTarget;
        private int _builtinGammaWidth;
        private int _builtinGammaHeight;

        private const int SharedPresentSlotCount = 3;
        private readonly GpuTextureHandle[] _presentSlots = new GpuTextureHandle[SharedPresentSlotCount];
        private readonly nint[] _presentSlotHandles = new nint[SharedPresentSlotCount];
        private readonly Queue<(long RetireFrameId, GpuTextureHandle Texture)> _retiredPresentSlots = new();
        private GpuTextureHandle _presentReadbackTarget;
        private int _presentWidth;
        private int _presentHeight;
        private bool _presentIsShared;
        private int _nextPresentSlot;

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
                var prepared = texture.Srgb == srgb ? texture : texture with { Srgb = srgb };
                var gpuTex = UploadFallbackTexture(prepared, srgb ? "_FallbackBaseMap" : "_FallbackLinearMap");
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

            if (gpuTextureIndex >= 0 && _fallbackSceneTextures.TryGetValue((gpuTextureIndex, srgb), out var uploaded))
            {
                return uploaded;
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
            _cameraColorBuffer = _device.CreateBuffer<NumericsVector4>([default], PreviewBufferKind.Constant, mutable: true);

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
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                Srgb: false));
            _builtinGammaWidth = width;
            _builtinGammaHeight = height;
        }

        private void EnsureUnifiedPresentTargets(int width, int height, bool useSharedPresent, long frameId)
        {
            if (HasExternalPresentTarget)
            {
                if (_presentReadbackTarget.IsValid)
                {
                    ReleaseTexture(_presentReadbackTarget);
                    _presentReadbackTarget = default;
                }
                return;
            }

            ReclaimRetiredPresentSlots(frameId, forceAll: false);

            bool effectiveShared = useSharedPresent && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            bool allSharedSlotsValid = effectiveShared;
            if (allSharedSlotsValid)
            {
                for (int i = 0; i < _presentSlots.Length; i++)
                {
                    if (!_presentSlots[i].IsValid)
                    {
                        allSharedSlotsValid = false;
                        break;
                    }
                }
            }
            if (_presentWidth == width && _presentHeight == height && _presentIsShared == effectiveShared
                && (effectiveShared ? allSharedSlotsValid : _presentReadbackTarget.IsValid))
            {
                return;
            }

            // Defer destruction of active shared present slots across resize boundaries so the
            // presentation thread never dereferences a destroyed handle mid-resize.
            RetireActiveSharedPresentSlots(frameId);
            ReleaseTexture(_presentReadbackTarget);
            _presentReadbackTarget = default;
            _presentWidth = width;
            _presentHeight = height;
            _presentIsShared = effectiveShared;
            _nextPresentSlot = 0;

            if (effectiveShared)
            {
                for (int i = 0; i < _presentSlots.Length; i++)
                {
                    var slotTex = _device.CreateTexture(new PreviewTextureDesc(
                        Width: width,
                        Height: height,
                        Format: PreviewTextureFormat.Rgba8Unorm,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                        SharedKeyedMutex: true));
                    _presentSlots[i] = slotTex;
                    _presentSlotHandles[i] = _device.GetTextureSharedHandle(slotTex);
                }
            }
            else
            {
                _presentReadbackTarget = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            }
        }

        private void RetireActiveSharedPresentSlots(long frameId)
        {
            for (int i = 0; i < _presentSlots.Length; i++)
            {
                if (_presentSlots[i].IsValid)
                {
                    _retiredPresentSlots.Enqueue((frameId, _presentSlots[i]));
                    _presentSlots[i] = default;
                    _presentSlotHandles[i] = 0;
                }
            }
            ReclaimRetiredPresentSlots(frameId, forceAll: false);
        }

        private void ReclaimRetiredPresentSlots(long currentFrameId, bool forceAll)
        {
            const long GraceFrames = 3;
            const int MaxRetiredSlots = 9;
            while (_retiredPresentSlots.Count > 0)
            {
                var head = _retiredPresentSlots.Peek();
                if (!forceAll && (currentFrameId - head.RetireFrameId) < GraceFrames && _retiredPresentSlots.Count <= MaxRetiredSlots)
                {
                    break;
                }

                _retiredPresentSlots.Dequeue();
                ReleaseTexture(head.Texture);
            }
        }

        private void ReleasePresentTargets()
        {
            for (int i = 0; i < _presentSlots.Length; i++)
            {
                ReleaseTexture(_presentSlots[i]);
                _presentSlots[i] = default;
                _presentSlotHandles[i] = 0;
            }
            ReclaimRetiredPresentSlots(long.MaxValue, forceAll: true);
            ReleaseTexture(_presentReadbackTarget);
            _presentReadbackTarget = default;
            _presentWidth = 0;
            _presentHeight = 0;
        }

        private GpuGraphicsPipelineHandle GetFallbackPbrPipeline(
            bool doubleSided,
            bool transparent,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr)
        {
            var key = (doubleSided, transparent, frontCounterClockwise, vertexLayout, pass, ssr);
            if (_fallbackPbrPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = transparent
                ? new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = false,
                    ZClip = true,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                    Operation = ShaderPreviewBlendOp.Add,
                    AlphaOperation = ShaderPreviewBlendOp.Add
                }
                : new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = true,
                    ZClip = true,
                    Blend = false
                };

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs),
                Fragment: GetPbrFragment(pass),
                ColorTargetCount: PbrTargetFormats(pass, ssr).Length,
                ColorTargetFormats: PbrTargetFormats(pass, ssr),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _fallbackPbrPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetFallbackPbrInstancedPipeline(
            bool doubleSided,
            bool transparent,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr)
        {
            var key = (doubleSided, transparent, frontCounterClockwise, vertexLayout, pass, ssr);
            if (_fallbackPbrInstancedPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = transparent
                ? new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = false,
                    ZClip = true,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                    Operation = ShaderPreviewBlendOp.Add,
                    AlphaOperation = ShaderPreviewBlendOp.Add
                }
                : new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = true,
                    ZClip = true,
                    Blend = false
                };

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrInstancedVs),
                Fragment: GetPbrFragment(pass),
                ColorTargetCount: PbrTargetFormats(pass, ssr).Length,
                ColorTargetFormats: PbrTargetFormats(pass, ssr),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _fallbackPbrInstancedPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetFallbackPbrInstancedIndirectPipeline(
            bool doubleSided,
            bool transparent,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr)
        {
            var key = (doubleSided, transparent, frontCounterClockwise, vertexLayout, pass, ssr);
            if (_fallbackPbrInstancedIndirectPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = transparent
                ? new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = false,
                    ZClip = true,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                    Operation = ShaderPreviewBlendOp.Add,
                    AlphaOperation = ShaderPreviewBlendOp.Add
                }
                : new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = true,
                    ZClip = true,
                    Blend = false
                };

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrInstancedIndirectVs),
                Fragment: GetPbrFragment(pass),
                ColorTargetCount: PbrTargetFormats(pass, ssr).Length,
                ColorTargetFormats: PbrTargetFormats(pass, ssr),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _fallbackPbrInstancedIndirectPipelines.Add(key, pipeline);
            return pipeline;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int MeasureFallbackInstancesCbRingBytes(int instanceCount) =>
            AlignCbRingSize(instanceCount * FallbackInstanceData.SizeInBytes);

        private unsafe CbRingSlice PackFallbackInstancesToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            SceneFrameContext frameCtx)
        {
            _ = frameCtx;
            int byteLen = instanceCount * FallbackInstanceData.SizeInBytes;
            int alignedLen = AlignCbRingSize(byteLen);
            int offset = ringWriteOffset;
            ringWriteOffset += alignedLen;

            var first = items[startIndex];
            bool hasLightmap = first.LightmapIndex >= 0 && _lightmaps.ContainsKey(first.LightmapIndex);
            var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);

            var destPtr = (FallbackInstanceData*)(mappedBase + offset);
            for (int i = 0; i < instanceCount; i++)
            {
                ref readonly var draw = ref items[startIndex + i];
                if (!NumericsMatrix4x4.Invert(draw.WorldUnity, out var invWorld))
                {
                    invWorld = NumericsMatrix4x4.Identity;
                }
                var st = draw.LightmapScaleOffset;
                var lmSt = hasLightmap && !(st.X == 0f && st.Y == 0f) ? st : identitySt;
                destPtr[i] = new FallbackInstanceData
                {
                    ObjectToWorld = draw.WorldUnity,
                    WorldToObject = invWorld,
                    LightmapST = lmSt
                };
            }

            if (alignedLen > byteLen)
            {
                new Span<byte>((byte*)(mappedBase + offset + byteLen), alignedLen - byteLen).Clear();
            }

            LastFrameCbRingSliceCount++;
            return new CbRingSlice(offset, alignedLen);
        }

        internal static float ResolveFallbackHdrpExposureScaleValue(bool isHdrpScene, float hdrpExposureMultiplier)
        {
            if (!isHdrpScene)
            {
                return 1f;
            }
            return float.IsFinite(hdrpExposureMultiplier) && hdrpExposureMultiplier > 0f ? hdrpExposureMultiplier : 1f;
        }

        private static float ResolveFallbackHdrpExposureScale(SceneFrameContext frameCtx) =>
            ResolveFallbackHdrpExposureScaleValue(frameCtx.IsHdrpScene, frameCtx.HdrpExposureMultiplier);

        internal static NumericsVector4 ScaleFallbackSpecCubeHdr(NumericsVector4 specCubeHdr, float exposureScale)
        {
            if (MathF.Abs(exposureScale - 1f) <= 1e-6f)
            {
                return specCubeHdr;
            }
            return new NumericsVector4(
                MathF.Max(0f, specCubeHdr.X * exposureScale),
                specCubeHdr.W != 0f && specCubeHdr.Z != 0f ? specCubeHdr.Y * exposureScale : specCubeHdr.Y,
                specCubeHdr.Z,
                specCubeHdr.W);
        }

        internal static NumericsVector3 ResolveFallbackMainLightColorLinearValue(
            bool isHdrpScene,
            NumericsVector3 defaultMainLightColorLinear,
            Scene3DEffectiveLighting? sceneLighting,
            float hdrpExposureScale)
        {
            if (!isHdrpScene)
            {
                return defaultMainLightColorLinear;
            }

            // In HDRP Scene Lights mode, physical directional lights carry Lux intensities (often 1000..130000)
            // which PopulateSceneFrameContext clamped to 16 for URP/Built-in compatibility. Reconstruct the true
            // pre-exposed linear radiance (intensity * linearColor * exposure) so FallbackPBR matches HDRP/Lit.
            // In Studio Lights mode (!UsingSceneLights or no physical MainLightInfo), MainLightColorLinear is
            // already in pre-exposed range and must not be attenuated by physical EV100 exposure.
            if (sceneLighting is { UsingSceneLights: true, MainLightInfo: { IsEnabled: true, IsRealtimeContributor: true } mainInfo })
            {
                float physIntensity = float.IsFinite(mainInfo.Intensity) ? MathF.Max(0f, mainInfo.Intensity) : 0f;
                var linRgb = SrgbVectorToLinear(mainInfo.EffectiveColorRgb);
                return SanitizeColor(linRgb * (physIntensity * hdrpExposureScale), maxChannel: float.MaxValue);
            }

            return defaultMainLightColorLinear;
        }

        private static NumericsVector3 ResolveFallbackMainLightColorLinear(SceneFrameContext frameCtx, float hdrpExposureScale) =>
            ResolveFallbackMainLightColorLinearValue(
                frameCtx.IsHdrpScene,
                frameCtx.MainLightColorLinear,
                frameCtx.SceneLighting,
                hdrpExposureScale);

        private enum PbrPass : byte
        {
            Standard, HdrpLit, HdrpLitProbeBlend, HdrpLitScreen, HdrpLitApv, HdrpLitScreenApv,
            HdrpLitAdvanced, HdrpLitAdvancedScreen, HdrpLitAdvancedApv, HdrpLitAdvancedScreenApv,
            HdrpLitLayered, HdrpLitLayeredScreen, HdrpLitLayeredApv, HdrpLitLayeredScreenApv,
            HdrpLitSubsurface, HdrpLitSubsurfaceScreen, HdrpLitSubsurfaceApv, HdrpLitSubsurfaceScreenApv
        }

        private static readonly PreviewTextureFormat[] LitColorFormat = [PreviewTextureFormat.Rgba16Float];
        private static readonly PreviewTextureFormat[] LitSsrFormats =
            [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.R11G11B10Float, PreviewTextureFormat.R11G11B10Float];
        private static readonly PreviewTextureFormat[] LitSubsurfaceSsrFormats =
            [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm,
             PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.R11G11B10Float, PreviewTextureFormat.R11G11B10Float];

        private static PreviewTextureFormat[] PbrTargetFormats(PbrPass pass, bool ssr) =>
            UsesSubsurfaceTargets(pass)
                ? (ssr ? LitSubsurfaceSsrFormats : HdrpSubsurfaceFormats)
                : (ssr ? LitSsrFormats : LitColorFormat);

        private PreviewRenderPassDesc CreatePbrRenderPass(SceneFrameContext frame, GpuTextureHandle colorTarget,
            GpuGraphicsPipelineHandle pipeline, PbrPass pass, bool ssr)
        {
            bool scatter = UsesSubsurfaceTargets(pass);
            if (scatter && !frame.HdrpSubsurfaceActive)
                BeginHdrpSubsurface(frame);

            var targets = scatter ? _subsurfaceTargets : null;
            if (ssr)
            {
                if (scatter)
                {
                    _subsurfaceSsrTargets ??= new GpuTextureHandle[5];
                    _subsurfaceTargets!.CopyTo(_subsurfaceSsrTargets, 0);
                    _litSsrTargets!.CopyTo(_subsurfaceSsrTargets, 2);
                    targets = _subsurfaceSsrTargets;
                }
                else
                    targets = _litSsrTargets;
            }

            return new PreviewRenderPassDesc(colorTarget, _depthTexture, pipeline, 0, 0, frame.Width, frame.Height,
                AdditionalColorTargets: targets);
        }

        private static bool NeedsProbeBlend(in DrawContext draw) =>
            draw.HdrpFirstProbe != null || draw.HdrpSecondProbe != null;

        private static PbrPass SelectPbrPass(SceneFrameContext frame, FallbackSceneMaterial material, in DrawContext draw) =>
            !UsesHdrpLit(frame, material) ? PbrPass.Standard :
            material.HdrpLit is { UsesLayeredPass: true } ? (frame.HdrpLitApv && draw.Lightmap is not { Color.Image.IsValid: true }
                ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitLayeredScreenApv : PbrPass.HdrpLitLayeredApv)
                : (frame.HdrpLitScreenActive ? PbrPass.HdrpLitLayeredScreen : PbrPass.HdrpLitLayered)) :
            frame.HdrpSubsurfaceSamples > 0 && !material.Transparent && material.HdrpLit?.Material is
                { Feature: HdrpLitFeature.Subsurface, SubsurfaceMask: > 0, DiffusionProfileHash: > 0 }
                ? (frame.HdrpLitApv
                    ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitSubsurfaceScreenApv : PbrPass.HdrpLitSubsurfaceApv)
                    : (frame.HdrpLitScreenActive ? PbrPass.HdrpLitSubsurfaceScreen : PbrPass.HdrpLitSubsurface)) :
            material.HdrpLit != null ? (frame.HdrpLitApv
                ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitAdvancedScreenApv : PbrPass.HdrpLitAdvancedApv)
                : (frame.HdrpLitScreenActive ? PbrPass.HdrpLitAdvancedScreen : PbrPass.HdrpLitAdvanced)) :
            frame.HdrpLitApv ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitScreenApv : PbrPass.HdrpLitApv) :
            frame.HdrpLitScreenActive ? PbrPass.HdrpLitScreen :
            frame.HasHdrpLitLightTiles || NeedsProbeBlend(in draw) ? PbrPass.HdrpLitProbeBlend : PbrPass.HdrpLit;

        private static ShaderPreviewStage GetPbrFragment(PbrPass pass) => pass switch
        {
            PbrPass.Standard => SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrPs),
            PbrPass.HdrpLit => HdrpDeferredLighting.LitFragment.Value,
            PbrPass.HdrpLitProbeBlend => HdrpDeferredLighting.LitProbeBlendFragment.Value,
            PbrPass.HdrpLitScreen => HdrpDeferredLighting.LitScreenFragment.Value,
            PbrPass.HdrpLitApv => HdrpDeferredLighting.LitApvFragment.Value,
            PbrPass.HdrpLitScreenApv => HdrpDeferredLighting.LitScreenApvFragment.Value,
            PbrPass.HdrpLitAdvanced => HdrpDeferredLighting.LitAdvancedFragment.Value,
            PbrPass.HdrpLitAdvancedScreen => HdrpDeferredLighting.LitAdvancedScreenFragment.Value,
            PbrPass.HdrpLitAdvancedApv => HdrpDeferredLighting.LitAdvancedApvFragment.Value,
            PbrPass.HdrpLitAdvancedScreenApv => HdrpDeferredLighting.LitAdvancedScreenApvFragment.Value,
            PbrPass.HdrpLitLayered => HdrpDeferredLighting.LitLayeredFragment.Value,
            PbrPass.HdrpLitLayeredScreen => HdrpDeferredLighting.LitLayeredScreenFragment.Value,
            PbrPass.HdrpLitLayeredApv => HdrpDeferredLighting.LitLayeredApvFragment.Value,
            PbrPass.HdrpLitLayeredScreenApv => HdrpDeferredLighting.LitLayeredScreenApvFragment.Value,
            PbrPass.HdrpLitSubsurface => HdrpDeferredLighting.LitSubsurfaceFragment.Value,
            PbrPass.HdrpLitSubsurfaceScreen => HdrpDeferredLighting.LitSubsurfaceScreenFragment.Value,
            PbrPass.HdrpLitSubsurfaceApv => HdrpDeferredLighting.LitSubsurfaceApvFragment.Value,
            PbrPass.HdrpLitSubsurfaceScreenApv => HdrpDeferredLighting.LitSubsurfaceScreenApvFragment.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(pass))
        };

        private static bool UsesHdrpLit(SceneFrameContext frameCtx, FallbackSceneMaterial material) =>
            material.HdrpLit != null || (frameCtx.HasHdrpLitDraws && material.IsLit);

        private void BindHdrpLitTexture(SceneFrameContext frameCtx, FallbackSceneMaterial material)
        {
            if (UsesHdrpLit(frameCtx, material))
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.HdrpFgdSlot, GetHdrpFgdLut());
                if (frameCtx.HasHdrpLitLightTiles)
                {
                    _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 20, _hdrpLightBuffer);
                    _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 21, _hdrpTileBuffer);
                }
                if (frameCtx.HdrpLitApv)
                    BindHdrpLitApv();
                if (frameCtx.HdrpLitScreenActive)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 3, _hdrpLitScreenCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 37, frameCtx.PlanarReflectionReady ? _planarReflColor : EnsureHdrpBlack2D());
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 13, frameCtx.HdrpSsaoReady ? _hdrpAoTexture : EnsureHdrpBlack2DArray());
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 14, frameCtx.HdrpLitContactShadows ? _depthCopy.Image : EnsureHdrpBlack2D());
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 15, _hdrpExposureTexture);
                }
            }
        }

        private void BeginCbRingFrameWrapGuard()
        {
            if (_fallbackFrameRingValidSeq == _renderCallSeq && _fallbackFrameRingSlice.ByteSize > 0)
            {
                // Ring wrapped inside the current render call; repopulate the active SceneFrameCb slice
                // so subsequent Fallback PBR draws don't read overwritten ring bytes.
                _fallbackFrameRingSlice = default;
                _fallbackFrameRingValidSeq = -1;
            }
        }

        private unsafe void BindCurrentFallbackFrameCb(ref PassBindState bindState)
        {
            if (EnsureCbRingBuffer())
            {
                if (_fallbackFrameRingSlice.ByteSize == 0 || _fallbackFrameRingValidSeq != _renderCallSeq)
                {
                    int alignedLen = AlignCbRingSize(Unsafe.SizeOf<SceneFrameCb>());
                    nint mapped = BeginCbRingChunkMap(alignedLen, out int startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        _fallbackFrameRingSlice = PackStructToRing(mapped, ref writeOffset, in _cachedFallbackFrameCb);
                    }
                    finally
                    {
                        _device.UnmapDynamicBuffer(_cbRingBuffer);
                        _cbRingOffset = writeOffset;
                    }
                    _fallbackFrameRingValidSeq = _renderCallSeq;
                }
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                bindState.LastVsCbIds[SceneFrameCb.Slot] = -1;
                bindState.LastPsCbIds[SceneFrameCb.Slot] = -1;
                return;
            }
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _fallbackFrameCb);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _fallbackFrameCb);
        }

        private unsafe void UpdateFallbackSpecCubeHdrIfChanged(NumericsVector4 scaledSpecCubeHdr, ref PassBindState bindState)
        {
            if (_cachedFallbackFrameCb.SpecCubeHdr == scaledSpecCubeHdr)
            {
                return;
            }
            _cachedFallbackFrameCb.SpecCubeHdr = scaledSpecCubeHdr;
            if (EnsureCbRingBuffer())
            {
                int alignedLen = AlignCbRingSize(Unsafe.SizeOf<SceneFrameCb>());
                nint mapped = BeginCbRingChunkMap(alignedLen, out int startOffset);
                int writeOffset = startOffset;
                try
                {
                    _fallbackFrameRingSlice = PackStructToRing(mapped, ref writeOffset, in _cachedFallbackFrameCb);
                }
                finally
                {
                    _device.UnmapDynamicBuffer(_cbRingBuffer);
                    _cbRingOffset = writeOffset;
                }
                _fallbackFrameRingValidSeq = _renderCallSeq;
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                bindState.LastVsCbIds[SceneFrameCb.Slot] = -1;
                bindState.LastPsCbIds[SceneFrameCb.Slot] = -1;
                return;
            }
            _device.UpdateBuffer(_fallbackFrameCb, MemoryMarshal.CreateReadOnlySpan(ref _cachedFallbackFrameCb, 1));
        }

        private unsafe void BindPbrReflection(SceneFrameContext frameCtx, FallbackSceneMaterial material,
            in DrawContext drawCtx, GpuTextureHandle image, ref PassBindState bindState)
        {
            if (!image.IsValid || (image == bindState.LastSpecCubeImage
                && drawCtx.HdrpFirstProbe == bindState.HdrpFirstProbe && drawCtx.HdrpSecondProbe == bindState.HdrpSecondProbe))
                return;
            bool hdrpLit = UsesHdrpLit(frameCtx, material);
            bool projected = hdrpLit && drawCtx.SpecCubeHdrFallback.Z != 0f;
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackSpecCubeSlot,
                projected ? frameCtx.HdrpSceneReflection.Image : image);
            if (hdrpLit)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.HdrpReflectionSlot,
                    projected ? image : EnsureHdrpBlack2D());
            }
            if (hdrpLit && (material.HdrpLit != null || frameCtx.HdrpLitScreenActive || frameCtx.HdrpLitApv || frameCtx.HasHdrpLitLightTiles || NeedsProbeBlend(in drawCtx)))
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.HdrpSecondReflectionSlot,
                    drawCtx.HdrpSecondProbe?.HdrpProjection ?? EnsureHdrpBlack2D());
                if (drawCtx.HdrpFirstProbe is { } first)
                {
                    var secondVol = drawCtx.HdrpSecondProbe?.Volume ?? default;
                    if (EnsureCbRingBuffer())
                    {
                        int rawLen = Unsafe.SizeOf<HdrpProbeVolume>() * 2;
                        int alignedLen = AlignCbRingSize(rawLen);
                        nint mapped = BeginCbRingChunkMap(alignedLen, out int startOffset);
                        try
                        {
                            var dst = (HdrpProbeVolume*)(mapped + startOffset);
                            dst[0] = first.Volume;
                            dst[1] = secondVol;
                            if (alignedLen > rawLen)
                            {
                                new Span<byte>((byte*)(mapped + startOffset + rawLen), alignedLen - rawLen).Clear();
                            }
                        }
                        finally
                        {
                            _device.UnmapDynamicBuffer(_cbRingBuffer);
                            _cbRingOffset = startOffset + alignedLen;
                        }
                        LastFrameCbRingSliceCount++;
                        _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 4, _cbRingBuffer, startOffset, alignedLen);
                        bindState.LastPsCbIds[4] = -1;
                    }
                    else
                    {
                        if (!_hdrpProbeBlendCb.IsValid)
                            _hdrpProbeBlendCb = _device.CreateBuffer<HdrpProbeVolume>([default, default], PreviewBufferKind.Constant, mutable: true);
                        Span<HdrpProbeVolume> volumes = [first.Volume, secondVol];
                        _device.UpdateBuffer<HdrpProbeVolume>(_hdrpProbeBlendCb, volumes);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 4, _hdrpProbeBlendCb);
                    }
                }
                else
                {
                    if (!_hdrpProbeBlendCb.IsValid)
                        _hdrpProbeBlendCb = _device.CreateBuffer<HdrpProbeVolume>([default, default], PreviewBufferKind.Constant, mutable: true);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 4, _hdrpProbeBlendCb);
                }
            }
            bindState.LastSpecCubeImage = image;
            bindState.HdrpFirstProbe = drawCtx.HdrpFirstProbe;
            bindState.HdrpSecondProbe = drawCtx.HdrpSecondProbe;
        }

        private void PrepareFallbackSceneFrameCb(SceneFrameContext frameCtx)
        {
            EnsureFallbackPbrResources();

            float hdrpExposure = ResolveFallbackHdrpExposureScale(frameCtx);
            if (frameCtx.HasHdrpLitDraws && frameCtx.ApvActive && _adaptiveProbeVolume is { HasSpatialVariation: true } apv)
            {
                PrepareHdrpLitApv(apv, hdrpExposure);
                frameCtx.HdrpLitApv = true;
            }
            var cb = SceneFrameCb.CreateDefault();
            cb.ViewProj = frameCtx.ViewProj;
            cb.CameraPos = new NumericsVector4(frameCtx.Eye, 1f);
            float minRoughness = frameCtx.HasHdrpLitDraws
                ? HdrpRenderPipelineProvider.DirectionalMinRoughness(frameCtx.SceneLighting?.MainLightInfo?.Hdrp?.AngularDiameter ?? Scene3DHdrpLight.DefaultAngularDiameter)
                : 0f;
            cb.MainLightDir = new NumericsVector4(frameCtx.MainLightDirLH, minRoughness);
            cb.MainLightColor = new NumericsVector4(ResolveFallbackMainLightColorLinear(frameCtx, hdrpExposure), hdrpExposure);
            if (frameCtx.HasHdrpLitDraws && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 })
            {
                cb.HdrpLightTileWords = checked((int)PrepareHdrpLightTiles(frameCtx));
                frameCtx.HasHdrpLitLightTiles = cb.HdrpLightTileWords > 0;
                cb.HdrpLightTileColumns = (frameCtx.Width + HdrpLightTiles.TileSize - 1) / HdrpLightTiles.TileSize;
                cb.HdrpLightTileCount = _hdrpVisibleTileCount;
            }
            cb.MainLightShadowParams = frameCtx.ShadowActive ? frameCtx.PackedShadows.ShadowParams : NumericsVector4.Zero;
            cb.MainLightWorldToShadow = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : NumericsMatrix4x4.Identity;
            cb.MainLightShadowmapSize = frameCtx.PackedShadows.ShadowmapSize;
            cb.FogParams = frameCtx.FogParamsLinear;
            cb.FogColor = frameCtx.FogColorLinear;

            // HDRP AmbientSH (sky SH or inverse-exposed studio IBL) and SpecCube0 carry un-exposed physical
            // radiance; pre-expose them before writing into HDRP's pre-exposed HDR render target.
            var sh = frameCtx.IsHdrpScene ? ScaleShVectors(frameCtx.AmbientSh, hdrpExposure) : frameCtx.AmbientSh;
            cb.SHAr = sh.ShAr;
            cb.SHAg = sh.ShAg;
            cb.SHAb = sh.ShAb;
            cb.SHBr = sh.ShBr;
            cb.SHBg = sh.ShBg;
            cb.SHBb = sh.ShBb;
            cb.SHC = sh.ShC;
            cb.SpecCubeHdr = ScaleFallbackSpecCubeHdr(frameCtx.DefaultSpecCubeHdrFallback, hdrpExposure);

            bool scalePhysicalAdditionalLights = frameCtx.IsHdrpScene && frameCtx.SceneLighting is { UsingSceneLights: true };
            var packedAdd = frameCtx.PackedAdditionalLinear;
            int addCount = Math.Min(packedAdd.Count, SceneFrameCb.MaxAdditionalLights);
            cb.AdditionalLightCount = addCount;
            for (int i = 0; i < addCount; i++)
            {
                cb.AdditionalLightPos[i] = packedAdd.Positions[i];
                var addCol = packedAdd.Colors[i];
                cb.AdditionalLightColor[i] = scalePhysicalAdditionalLights
                    ? new NumericsVector4(addCol.X * hdrpExposure, addCol.Y * hdrpExposure, addCol.Z * hdrpExposure, addCol.W)
                    : addCol;
                cb.AdditionalLightAtten[i] = packedAdd.Attenuations[i];
                cb.AdditionalLightSpotDir[i] = packedAdd.SpotDirections[i];
            }

            _cachedFallbackFrameCb = cb;
            _fallbackFrameRingSlice = default;
            _fallbackFrameRingValidSeq = -1;
            if (EnsureCbRingBuffer())
            {
                int alignedLen = AlignCbRingSize(Unsafe.SizeOf<SceneFrameCb>());
                nint mapped = BeginCbRingChunkMap(alignedLen, out int startOffset);
                int writeOffset = startOffset;
                try
                {
                    _fallbackFrameRingSlice = PackStructToRing(mapped, ref writeOffset, in cb);
                }
                finally
                {
                    _device.UnmapDynamicBuffer(_cbRingBuffer);
                    _cbRingOffset = writeOffset;
                }
                _fallbackFrameRingValidSeq = _renderCallSeq;
            }
            else
            {
                _device.UpdateBuffer(_fallbackFrameCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
            }
        }

        private static FallbackObjectCb BuildFallbackObjectCb(
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool isMirrored)
        {
            var flags = material.StaticFlags;
            bool standard = frameCtx.UseBuiltInStandard && material.Data is
                { IsUnityStandard: true, IsWater: false, IsToon: false, IsUnlit: false };
            if (standard)
            {
                flags |= FallbackSurfaceFlags.BuiltInStandard;
            }
            if ((frameCtx.ShadowActive || frameCtx.HdrpLitContactShadows) && draw.ReceiveShadows != 0)
            {
                flags |= FallbackSurfaceFlags.ReceiveShadows;
            }
            if (drawCtx.Lightmap is { Color.Image.IsValid: true } activeLm)
            {
                flags |= FallbackSurfaceFlags.HasLightmap;
                if (activeLm.Dir.Image.IsValid)
                {
                    flags |= FallbackSurfaceFlags.HasDirLightmap;
                }
                if (activeLm.ShadowMask.Image.IsValid)
                {
                    flags |= FallbackSurfaceFlags.HasShadowMask;
                }
            }
            if (frameCtx.ActiveFogMode == 1) flags |= FallbackSurfaceFlags.FogLinear;
            else if (frameCtx.ActiveFogMode == 2) flags |= FallbackSurfaceFlags.FogExp;
            else if (frameCtx.ActiveFogMode == 3) flags |= FallbackSurfaceFlags.FogExp2;

            if (!NumericsMatrix4x4.Invert(draw.WorldUnity, out var invWorld))
            {
                invWorld = NumericsMatrix4x4.Identity;
            }

            var data = material.Data;
            var uvSt = material.HdrpLit is { UsesLayeredPass: true } || (data.UvScaleOffset.X == 0f && data.UvScaleOffset.Y == 0f)
                ? new NumericsVector4(1f, 1f, 0f, 0f)
                : data.UvScaleOffset;

            float hdrpExposure = ResolveFallbackHdrpExposureScale(frameCtx);
            var emissionColor = frameCtx.IsHdrpScene
                ? new NumericsVector4(
                    data.EmissionColorLinear.X * hdrpExposure,
                    data.EmissionColorLinear.Y * hdrpExposure,
                    data.EmissionColorLinear.Z * hdrpExposure,
                    data.EmissionColorLinear.W)
                : data.EmissionColorLinear;
            float lightmapHdrScale = (drawCtx.Lightmap?.FallbackHdrScale ?? 1f) * hdrpExposure;

            return new FallbackObjectCb
            {
                ObjectToWorld = draw.WorldUnity,
                WorldToObject = invWorld,
                WorldTransformParams = new NumericsVector4(
                    frameCtx.HasHdrpLitLightTiles && frameCtx.SceneLighting?.Environment?.HdrpSettings is { LightLayers: true }
                        ? draw.RenderingLayerMask & 0xFFFFu : -1f,
                    0f,
                    0f,
                    isMirrored ? -1f : 1f),
                LightmapST = drawCtx.LightmapST,
                BaseColor = data.BaseColorLinear,
                EmissionColor = emissionColor,
                UvScaleOffset = uvSt,
                PbrParams = new NumericsVector4(
                    standard ? material.StandardMetallic : material.Metallic,
                    Math.Clamp(data.Smoothness, 0f, 1f),
                    float.IsFinite(data.NormalScale) ? data.NormalScale : 1f,
                    Math.Clamp(data.OcclusionStrength, 0f, 1f)),
                AlphaCutoff = Math.Clamp(data.AlphaCutoff, 0f, 1f),
                MaskMode = (uint)data.MaskMode,
                SurfaceFlags = (uint)flags,
                LightmapHdrScale = lightmapHdrScale
            };
        }

        private void DrawFallbackPbrObject(
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState,
            CbRingSlice ringSlice = default)
        {
            EnsureFallbackPbrResources();

            bool isMirrored = IsMirroredTransform(draw.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in drawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrPipeline(material.DoubleSided, material.Transparent, frontCounterClockwise: !isMirrored, layout, pass, ssr);

            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != 0;
            if (pipelineChanged)
            {
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = 0;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            // Refresh SceneFrameCb SpecCubeHdr only if a local reflection probe overrides it.
            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(drawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            bool useRing = ringSlice.ByteSize > 0;
            var matSampler = material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler;
            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);
                if (!useRing)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                }

                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                BindHdrpLitTexture(frameCtx, material);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
            }
            else
            {
                if (bindState.LastFallbackSampler != matSampler)
                {
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                    bindState.LastFallbackSampler = matSampler;
                }
                if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
                {
                    BindCurrentFallbackFrameCb(ref bindState);
                }
            }

            // Bind per-material textures only when material key changes.
            if (bindState.LastFallbackMaterialKey != draw.MaterialKey)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot,
                    material.BaseMap.Image.IsValid ? material.BaseMap.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot,
                    material.NormalMap.Image.IsValid ? material.NormalMap.Image : _fallbackNormalTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot,
                    material.MaskMap.Image.IsValid ? material.MaskMap.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot,
                    material.EmissionMap.Image.IsValid ? material.EmissionMap.Image : _fallbackWhiteTex.Image);
                if (material.HdrpLit is { } lit) BindHdrpLitMaterial(frameCtx, lit);
                bindState.LastFallbackMaterialKey = draw.MaterialKey;
            }

            // Bind SpecCube0 only when probe/environment cubemap changes.
            var specImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, material, in drawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            // Bind Lightmap textures only when lightmap index changes.
            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (bindState.LastLightmapIndex != effectiveLmIdx)
            {
                var lm = drawCtx.Lightmap;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                    lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                    lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                    lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                bindState.LastLightmapIndex = effectiveLmIdx;
            }

            if (useRing)
            {
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
            }
            else
            {
                var objCb = BuildFallbackObjectCb(in draw, material, frameCtx, in drawCtx, isMirrored);
                _device.UpdateBuffer(_fallbackObjectCb, MemoryMarshal.CreateReadOnlySpan(ref objCb, 1));
                if (_device.BackendKind == ShaderPreviewBackendKind.OpenGL)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                }
            }

            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
            LastFrameDrawCallCount++;
        }

        private void DrawFallbackPbrInstancedBatch(
            GpuTextureHandle colorTarget,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext firstDrawCtx,
            ref PassBindState bindState,
            CbRingSlice objectSlice,
            CbRingSlice instanceSlice)
        {
            EnsureFallbackPbrResources();

            ref readonly var first = ref items[startIndex];
            bool isMirrored = IsMirroredTransform(first.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in firstDrawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrInstancedPipeline(material.DoubleSided, material.Transparent, frontCounterClockwise: !isMirrored, layout, pass, ssr);

            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != 0;
            if (pipelineChanged)
            {
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = 0;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(firstDrawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            bool useRing = objectSlice.ByteSize > 0 && instanceSlice.ByteSize > 0;
            var matSampler = material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler;
            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);
                if (!useRing)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                }

                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                BindHdrpLitTexture(frameCtx, material);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
            }
            else
            {
                if (bindState.LastFallbackSampler != matSampler)
                {
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                    bindState.LastFallbackSampler = matSampler;
                }
                if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
                {
                    BindCurrentFallbackFrameCb(ref bindState);
                }
            }

            if (bindState.LastFallbackMaterialKey != first.MaterialKey)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot,
                    material.BaseMap.Image.IsValid ? material.BaseMap.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot,
                    material.NormalMap.Image.IsValid ? material.NormalMap.Image : _fallbackNormalTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot,
                    material.MaskMap.Image.IsValid ? material.MaskMap.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot,
                    material.EmissionMap.Image.IsValid ? material.EmissionMap.Image : _fallbackWhiteTex.Image);
                if (material.HdrpLit is { } lit) BindHdrpLitMaterial(frameCtx, lit);
                bindState.LastFallbackMaterialKey = first.MaterialKey;
            }

            var specImg = firstDrawCtx.SpecCube.Image.IsValid ? firstDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, material, in firstDrawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
            if (bindState.LastLightmapIndex != effectiveLmIdx)
            {
                var lm = firstDrawCtx.Lightmap;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                    lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                    lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                    lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                bindState.LastLightmapIndex = effectiveLmIdx;
            }

            if (useRing)
            {
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, FallbackInstanceData.Slot, _cbRingBuffer, instanceSlice.ByteOffset, instanceSlice.ByteSize);
            }
            else
            {
                var objCb = BuildFallbackObjectCb(in first, material, frameCtx, in firstDrawCtx, isMirrored);
                _device.UpdateBuffer(_fallbackObjectCb, MemoryMarshal.CreateReadOnlySpan(ref objCb, 1));
                if (!_fallbackInstanceCb.IsValid)
                {
                    _fallbackInstancePackScratch = new FallbackInstanceData[FallbackInstanceData.MaxInstances];
                    _fallbackInstanceCb = _device.CreateBuffer<FallbackInstanceData>(_fallbackInstancePackScratch, PreviewBufferKind.Constant, mutable: true);
                }
                var scratch = _fallbackInstancePackScratch!;
                bool hasLightmap = firstDrawCtx.Lightmap != null;
                var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);
                for (int i = 0; i < instanceCount; i++)
                {
                    ref readonly var draw = ref items[startIndex + i];
                    if (!NumericsMatrix4x4.Invert(draw.WorldUnity, out var invWorld))
                    {
                        invWorld = NumericsMatrix4x4.Identity;
                    }
                    var st = draw.LightmapScaleOffset;
                    scratch[i] = new FallbackInstanceData
                    {
                        ObjectToWorld = draw.WorldUnity,
                        WorldToObject = invWorld,
                        LightmapST = hasLightmap && !(st.X == 0f && st.Y == 0f) ? st : identitySt
                    };
                }
                _device.UpdateBuffer<FallbackInstanceData>(_fallbackInstanceCb, scratch.AsSpan(0, instanceCount));
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackInstanceData.Slot, _fallbackInstanceCb);
                if (_device.BackendKind == ShaderPreviewBackendKind.OpenGL)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                }
            }

            _device.DrawIndexedInstanced(mesh.Count, instanceCount, ResolveDrawStartIndex(in mesh), 0, 0);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += instanceCount;
        }

        private void DrawFallbackPbrObjectIndirect(
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState,
            CbRingSlice ringSlice,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset)
        {
            EnsureFallbackPbrResources();

            bool isMirrored = IsMirroredTransform(draw.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in drawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrPipeline(material.DoubleSided, material.Transparent, frontCounterClockwise: !isMirrored, layout, pass, ssr);

            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != 0;
            if (pipelineChanged)
            {
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = 0;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(drawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            BindFallbackPbrCommonResources(draw.MaterialKey, material, frameCtx, in drawCtx, pipelineChanged, ref bindState);

            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
        }

        private void DrawFallbackPbrInstancedIndirectBatch(
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw first,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext firstDrawCtx,
            ref PassBindState bindState,
            CbRingSlice objectSlice,
            CbRingSlice indirectBatchSlice,
            GpuBufferHandle fallbackInstancesBuffer,
            GpuComputeBufferHandle visibleIndicesBuffer,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset,
            ref bool indirectSrvsBound)
        {
            EnsureFallbackPbrResources();

            bool isMirrored = IsMirroredTransform(first.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in firstDrawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrInstancedIndirectPipeline(material.DoubleSided, material.Transparent, frontCounterClockwise: !isMirrored, layout, pass, ssr);

            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != 0;
            if (pipelineChanged)
            {
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = 0;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(firstDrawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            BindFallbackPbrCommonResources(first.MaterialKey, material, frameCtx, in firstDrawCtx, pipelineChanged, ref bindState);

            if (!indirectSrvsBound || pipelineChanged)
            {
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 0, fallbackInstancesBuffer);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 1, visibleIndicesBuffer);
                indirectSrvsBound = true;
            }

            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
            _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, FallbackIndirectBatchCb.Slot, _cbRingBuffer, indirectBatchSlice.ByteOffset, indirectBatchSlice.ByteSize);

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
        }

        private void BindFallbackPbrCommonResources(
            int materialKey,
            FallbackSceneMaterial material,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool pipelineChanged,
            ref PassBindState bindState)
        {
            var matSampler = material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler;
            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);

                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                BindHdrpLitTexture(frameCtx, material);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
            }
            else
            {
                if (bindState.LastFallbackSampler != matSampler)
                {
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                    bindState.LastFallbackSampler = matSampler;
                }
                if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
                {
                    BindCurrentFallbackFrameCb(ref bindState);
                }
            }

            if (bindState.LastFallbackMaterialKey != materialKey)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot,
                    material.BaseMap.Image.IsValid ? material.BaseMap.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot,
                    material.NormalMap.Image.IsValid ? material.NormalMap.Image : _fallbackNormalTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot,
                    material.MaskMap.Image.IsValid ? material.MaskMap.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot,
                    material.EmissionMap.Image.IsValid ? material.EmissionMap.Image : _fallbackWhiteTex.Image);
                if (material.HdrpLit is { } lit) BindHdrpLitMaterial(frameCtx, lit);
                bindState.LastFallbackMaterialKey = materialKey;
            }

            var specImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, material, in drawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (bindState.LastLightmapIndex != effectiveLmIdx)
            {
                var lm = drawCtx.Lightmap;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                    lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                    lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                    lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                bindState.LastLightmapIndex = effectiveLmIdx;
            }
        }

        private void ExecuteBuiltinGammaMergePass(GpuTextureHandle hdrTarget, int width, int height)
        {
            EnsureFullscreenPostPipelines();
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: hdrTarget,
                DepthTarget: default,
                Pipeline: _builtinGammaMergePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, _builtinGammaTarget);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, default);
        }

        private void ExecuteBuiltinGammaTransparentMergePass(GpuTextureHandle hdrTarget, int width, int height)
        {
            EnsureFullscreenPostPipelines();
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: hdrTarget,
                DepthTarget: default,
                Pipeline: _builtinGammaTransparentMergePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, _builtinGammaTarget);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, default);
        }

        private const uint SharedPresentAcquireBriefRetryTimeoutMs = 1u;

        private bool TryAcquireSharedPresentSlot(out int slot, out GpuTextureHandle targetSlot)
        {
            slot = -1;
            targetSlot = default;
            if (HasExternalPresentTarget)
            {
                slot = -2;
                targetSlot = ExternalPresentTarget;
                return true;
            }

            if (!_presentIsShared)
            {
                return false;
            }

            int slotCount = _presentSlots.Length;
            int start = _nextPresentSlot % slotCount;

            // Fast non-blocking probe across all triple-buffered shared present slots.
            for (int i = 0; i < slotCount; i++)
            {
                int candidate = (start + i) % slotCount;
                if (_presentSlots[candidate].IsValid && _device.AcquireSharedTexture(_presentSlots[candidate], timeoutMs: 0u))
                {
                    slot = candidate;
                    targetSlot = _presentSlots[candidate];
                    _nextPresentSlot = (candidate + 1) % slotCount;
                    return true;
                }
            }

            // Single brief 1ms retry on the oldest slot to ride out transient compositor handoff
            // without ever stalling the render worker for a full VSync interval.
            if (_presentSlots[start].IsValid
                && _device.AcquireSharedTexture(_presentSlots[start], timeoutMs: SharedPresentAcquireBriefRetryTimeoutMs))
            {
                slot = start;
                targetSlot = _presentSlots[start];
                _nextPresentSlot = (start + 1) % slotCount;
                return true;
            }

            return false;
        }

        private Exception CreateSharedPresentUnavailableException()
        {
            if (HasExternalPresentTarget)
            {
                return new InvalidOperationException("The external present target could not be acquired.");
            }

            if (_presentIsShared)
            {
                return new D3D11SharedPresentBusyException(
                    "D3D11 shared present could not acquire any keyed-mutex slot while all shared slots were transiently busy. " +
                    "Zero-copy presentation is fail-closed and will not read pixels back to CPU.");
            }

            return new InvalidOperationException(
                "D3D11 shared present could not initialize keyed-mutex present slots. " +
                "Zero-copy presentation is fail-closed and will not read pixels back to CPU.");
        }

        private byte[] ExecuteGpuAcesTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            Scene3DCameraColor? cameraColor,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureFullscreenPostPipelines();
            var parameters = cameraColor?.ShaderParameters ?? default;
            if (parameters != _cameraColorParameters)
            {
                _device.UpdateBuffer(_cameraColorBuffer, MemoryMarshal.CreateReadOnlySpan(ref parameters, 1));
                _cameraColorParameters = parameters;
            }
            bool externalPresent = HasExternalPresentTarget;
            bool requestShared = !externalPresent && options.UseSharedPresent && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            EnsureUnifiedPresentTargets(width, height, requestShared, frameId);

            sharedHandle = 0;
            presentSlotIndex = -1;

            if (TryAcquireSharedPresentSlot(out int slot, out GpuTextureHandle targetSlot))
            {
                try
                {
                    RunAcesTonemapPass(hdrTarget, targetSlot, width, height);
                    RenderWalkAvatarOverlayIfActive(targetSlot, width, height, frameCtx);
                    if (slot >= 0)
                    {
                        sharedHandle = _presentSlotHandles[slot];
                        presentSlotIndex = slot;
                    }

                    if (options.RequireCpuReadback)
                    {
                        return ReadPresentPixels(targetSlot, width, height, options.ReuseReadbackBuffer);
                    }

                    return Array.Empty<byte>();
                }
                finally
                {
                    if (slot >= 0)
                    {
                        _device.ReleaseSharedTexture(targetSlot);
                    }
                }
            }

            if (requestShared || externalPresent)
            {
                throw CreateSharedPresentUnavailableException();
            }

            // Non-shared RGBA8 present target.
            if (!_presentReadbackTarget.IsValid || _presentWidth != width || _presentHeight != height)
            {
                ReleaseTexture(_presentReadbackTarget);
                _presentReadbackTarget = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            }

            RunAcesTonemapPass(hdrTarget, _presentReadbackTarget, width, height);
            RenderWalkAvatarOverlayIfActive(_presentReadbackTarget, width, height, frameCtx);
            return options.RequireCpuReadback
                ? ReadPresentPixels(_presentReadbackTarget, width, height, options.ReuseReadbackBuffer)
                : Array.Empty<byte>();
        }

        private void RunAcesTonemapPass(GpuTextureHandle hdrSource, GpuTextureHandle presentDestination, int width, int height)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: presentDestination,
                DepthTarget: default,
                Pipeline: _acesTonemapResolvePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, hdrSource);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _cameraColorBuffer);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, default);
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
            ReleasePresentTargets();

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
            _fallbackResourcesInitialized = false;
            _postPipelinesInitialized = false;
            Array.Clear(_denseFallbackMaterials, 0, _fallbackSlotHighWater);
            Array.Fill(_fallbackPosDirectSlots, -1);
            Array.Fill(_fallbackNegDirectSlots, -1);
            _fallbackOverflowSlots.Clear();
            _freeFallbackSlots.Clear();
            _fallbackSlotHighWater = 0;
            _fallbackMaterialCount = 0;
            _fallbackSceneTextures.Clear();
            _fallbackPbrPipelines.Clear();
            _fallbackPbrInstancedPipelines.Clear();
            _fallbackPbrInstancedIndirectPipelines.Clear();
        }
    }
}
