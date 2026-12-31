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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly record struct FallbackSamplerKey(
            int WrapU,
            int WrapV,
            int WrapW,
            int FilterMode,
            int Anisotropy,
            float MipBias)
        {
            public static FallbackSamplerKey DefaultLinearWrap { get; } = new(0, 0, 0, 2, 8, 0f);

            public static FallbackSamplerKey FromTexture(ShaderPreviewTexture texture)
            {
                int wrapU = Math.Clamp(texture.Wrap, 0, 3);
                int wrapV = Math.Clamp(texture.EffectiveWrapV, 0, 3);
                int wrapW = Math.Clamp(texture.EffectiveWrapW, 0, 3);
                int filter = Math.Clamp(texture.Filter, 0, 2);
                int aniso = Math.Clamp(texture.Anisotropy, 1, 16);
                float mipBias = float.IsFinite(texture.MipBias) ? Math.Clamp(texture.MipBias, -16f, 16f) : 0f;
                return new FallbackSamplerKey(wrapU, wrapV, wrapW, filter, aniso, mipBias == 0f ? 0f : mipBias);
            }

            public static FallbackSamplerKey FromMaterialSampler(MaterialSamplerSettings settings)
            {
                int wrapU = Math.Clamp(settings.WrapU, 0, 3);
                int wrapV = Math.Clamp(settings.WrapV, 0, 3);
                int wrapW = Math.Clamp(settings.WrapW, 0, 3);
                int filter = Math.Clamp(settings.FilterMode, 0, 2);
                int aniso = Math.Clamp(settings.AnisoLevel, 1, 16);
                float mipBias = float.IsFinite(settings.MipBias) ? Math.Clamp(settings.MipBias, -16f, 16f) : 0f;
                return new FallbackSamplerKey(wrapU, wrapV, wrapW, filter, aniso, mipBias == 0f ? 0f : mipBias);
            }
        }

        internal readonly record struct FallbackPbrPipelineStateKey(
            ShaderPreviewCull CullMode,
            bool ZWrite,
            ShaderPreviewDepth ZTest,
            bool BlendEnabled,
            ShaderPreviewBlend SrcBlend,
            ShaderPreviewBlend DstBlend,
            ShaderPreviewBlend SrcBlendAlpha,
            ShaderPreviewBlend DstBlendAlpha,
            ShaderPreviewBlendOp BlendOp,
            ShaderPreviewBlendOp BlendOpAlpha,
            byte ColorMask,
            bool AlphaToMask);

        private readonly record struct FallbackPbrPipelineKey(
            FallbackPbrPipelineStateKey State,
            bool FrontCcw,
            PreviewVertexLayoutKind Layout,
            PbrPass Pass,
            bool Ssr,
            ColorTargetFormatsKey ColorTargetFormats,
            int SampleCount);

        private sealed class FallbackSceneMaterial(
            FallbackPbrMaterialData data,
            ShaderPreviewRenderer.GpuTexture baseMap,
            ShaderPreviewRenderer.GpuTexture normalMap,
            ShaderPreviewRenderer.GpuTexture maskMap,
            ShaderPreviewRenderer.GpuTexture emissionMap,
            ShaderPreviewRenderer.GpuTexture detailAlbedoMap,
            ShaderPreviewRenderer.GpuTexture detailNormalMap,
            ShaderPreviewRenderer.GpuTexture heightMap,
            GpuSamplerHandle materialSampler,
            GpuSamplerHandle normalSampler,
            GpuSamplerHandle maskSampler,
            GpuSamplerHandle emissionSampler,
            GpuSamplerHandle detailAlbedoSampler,
            GpuSamplerHandle detailNormalSampler,
            GpuSamplerHandle heightSampler,
            GpuBufferHandle extendedCbBuffer,
            bool ownsExtendedCbBuffer,
            FallbackSurfaceFlags staticFlags,
            bool doubleSided,
            bool transparent,
            int renderQueue,
            FallbackPbrPipelineStateKey pipelineStateKey)
        {
            public FallbackPbrMaterialData Data { get; } = data;
            public bool IsLit { get; } = !data.IsWater && !data.IsToon && !data.IsUnlit;
            public float Metallic { get; } = data.ResolveMetallic(builtIn: false);
            public float StandardMetallic { get; } = data.ResolveMetallic(builtIn: true);
            public ShaderPreviewRenderer.GpuTexture BaseMap { get; } = baseMap;
            public ShaderPreviewRenderer.GpuTexture NormalMap { get; } = normalMap;
            public ShaderPreviewRenderer.GpuTexture MaskMap { get; } = maskMap;
            public ShaderPreviewRenderer.GpuTexture EmissionMap { get; } = emissionMap;
            public ShaderPreviewRenderer.GpuTexture DetailAlbedoMap { get; } = detailAlbedoMap;
            public ShaderPreviewRenderer.GpuTexture DetailNormalMap { get; } = detailNormalMap;
            public ShaderPreviewRenderer.GpuTexture HeightMap { get; } = heightMap;
            public GpuSamplerHandle MaterialSampler { get; } = materialSampler;
            public GpuSamplerHandle NormalSampler { get; } = normalSampler;
            public GpuSamplerHandle MaskSampler { get; } = maskSampler;
            public GpuSamplerHandle EmissionSampler { get; } = emissionSampler;
            public GpuSamplerHandle DetailAlbedoSampler { get; } = detailAlbedoSampler;
            public GpuSamplerHandle DetailNormalSampler { get; } = detailNormalSampler;
            public GpuSamplerHandle HeightSampler { get; } = heightSampler;
            public GpuBufferHandle ExtendedCbBuffer { get; } = extendedCbBuffer;
            public bool OwnsExtendedCbBuffer { get; } = ownsExtendedCbBuffer;
            public FallbackSurfaceFlags StaticFlags { get; } = staticFlags;
            public bool DoubleSided { get; } = doubleSided;
            public bool Transparent { get; } = transparent;
            public int RenderQueue { get; } = renderQueue;
            public FallbackPbrPipelineStateKey PipelineStateKey { get; } = pipelineStateKey;
            public int DenseSlot { get; set; }
            public long LastOpaqueFrame { get; set; }
            public ulong ShadowRevision { get; set; }
            public HdrpLitResources? HdrpLit { get; init; }
            public FallbackExtendedCb ExtendedCb { get; init; }
        }

        private FallbackSceneMaterial?[] _denseFallbackMaterials = new FallbackSceneMaterial?[64];
        private readonly int[] _fallbackPosDirectSlots = new int[DirectTableLimit];
        private readonly int[] _fallbackNegDirectSlots = new int[DirectTableLimit];
        private readonly Dictionary<int, int> _fallbackOverflowSlots = new();
        private readonly Stack<int> _freeFallbackSlots = new();
        private int _fallbackSlotHighWater;
        private int _fallbackMaterialCount;
        private int _stencilFallbackMaterialCount;
        private readonly Dictionary<(int TextureIndex, bool Srgb), ShaderPreviewRenderer.GpuTexture> _fallbackSceneTextures = new();
        private readonly Dictionary<(int TextureIndex, bool Srgb), PreviewTextureFormat> _fallbackSceneTextureFormats = new();
        private readonly Dictionary<int, FallbackSamplerKey> _fallbackSceneTextureSamplers = new();
        private readonly Dictionary<FallbackPbrPipelineKey, GpuGraphicsPipelineHandle> _fallbackPbrPipelines = new();
        private readonly Dictionary<FallbackPbrPipelineKey, GpuGraphicsPipelineHandle> _fallbackPbrInstancedPipelines = new();
        private readonly Dictionary<FallbackPbrPipelineKey, GpuGraphicsPipelineHandle> _fallbackPbrInstancedIndirectPipelines = new();
        private readonly Dictionary<FallbackSamplerKey, GpuSamplerHandle> _fallbackMaterialSamplers = new();

        private GpuBufferHandle _fallbackFrameCb;
        private GpuBufferHandle _hdrpProbeBlendCb;
        private GpuBufferHandle _fallbackObjectCb;
        private GpuBufferHandle _fallbackDefaultExtendedCb;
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
                if (_denseFallbackMaterials[existingSlot]?.Data.Stencil != null)
                {
                    _stencilFallbackMaterialCount = Math.Max(0, _stencilFallbackMaterialCount - 1);
                }
                ReleaseFallbackMaterialResources(_denseFallbackMaterials[existingSlot]);
                if (material.Data.Stencil != null)
                {
                    _stencilFallbackMaterialCount++;
                }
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
            if (material.Data.Stencil != null)
            {
                _stencilFallbackMaterialCount++;
            }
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

            if (_denseFallbackMaterials[slot]?.Data.Stencil != null)
            {
                _stencilFallbackMaterialCount = Math.Max(0, _stencilFallbackMaterialCount - 1);
            }
            ReleaseFallbackMaterialResources(_denseFallbackMaterials[slot]);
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
                _fallbackSceneTextureFormats[(textureIndex, srgb)] = prepared.Format;
                _fallbackSceneTextureSamplers[textureIndex] = FallbackSamplerKey.FromTexture(texture);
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
                var detailAlbedoTex = ResolveFallbackMaterialTexture(data.DetailAlbedoMap, data.DetailAlbedoMapTextureIndex, srgb: true, "_FallbackDetailAlbedoMap");
                var detailNormalTex = ResolveFallbackMaterialTexture(data.DetailNormalMap, data.DetailNormalMapTextureIndex, srgb: false, "_FallbackDetailNormalMap");
                var heightTex = ResolveFallbackMaterialTexture(data.HeightMap, data.HeightMapTextureIndex, srgb: false, "_FallbackHeightMap");

                var baseSamplerKey = ResolveFallbackSamplerKey(
                    data.BaseSampler, data.BaseMap, data.BaseMapTextureIndex,
                    data.WrapU, data.WrapV, FallbackSamplerKey.DefaultLinearWrap);
                var normalSamplerKey = ResolveFallbackSamplerKey(
                    data.NormalSampler, data.NormalMap, data.NormalMapTextureIndex,
                    fallbackWrapU: -1, fallbackWrapV: -1, baseSamplerKey);
                var maskSamplerKey = ResolveFallbackSamplerKey(
                    data.MaskSampler, data.MaskMap, data.MaskMapTextureIndex,
                    fallbackWrapU: -1, fallbackWrapV: -1, baseSamplerKey);
                var emissionSamplerKey = ResolveFallbackSamplerKey(
                    data.EmissionSampler, data.EmissionMap, data.EmissionMapTextureIndex,
                    fallbackWrapU: -1, fallbackWrapV: -1, baseSamplerKey);
                var detailAlbedoSamplerKey = ResolveFallbackSamplerKey(
                    data.DetailAlbedoSampler, data.DetailAlbedoMap, data.DetailAlbedoMapTextureIndex,
                    fallbackWrapU: -1, fallbackWrapV: -1, baseSamplerKey);
                var detailNormalSamplerKey = ResolveFallbackSamplerKey(
                    data.DetailNormalSampler, data.DetailNormalMap, data.DetailNormalMapTextureIndex,
                    fallbackWrapU: -1, fallbackWrapV: -1, baseSamplerKey);
                var heightSamplerKey = ResolveFallbackSamplerKey(
                    data.HeightSampler, data.HeightMap, data.HeightMapTextureIndex,
                    fallbackWrapU: -1, fallbackWrapV: -1, baseSamplerKey);

                var materialSampler = GetFallbackMaterialSampler(baseSamplerKey);
                var normalSampler = normalSamplerKey == baseSamplerKey ? materialSampler : GetFallbackMaterialSampler(normalSamplerKey);
                var maskSampler = maskSamplerKey == baseSamplerKey ? materialSampler : GetFallbackMaterialSampler(maskSamplerKey);
                var emissionSampler = emissionSamplerKey == baseSamplerKey ? materialSampler : GetFallbackMaterialSampler(emissionSamplerKey);
                var detailAlbedoSampler = detailAlbedoSamplerKey == baseSamplerKey ? materialSampler : GetFallbackMaterialSampler(detailAlbedoSamplerKey);
                var detailNormalSampler = detailNormalSamplerKey == baseSamplerKey ? materialSampler : GetFallbackMaterialSampler(detailNormalSamplerKey);
                var heightSampler = heightSamplerKey == baseSamplerKey ? materialSampler : GetFallbackMaterialSampler(heightSamplerKey);

                bool alphaClip = data.AlphaMode == 1 || data.AutoAlphaClip;
                var effectiveCull = data.CullMode ?? ((data.IsDoubleSided || data.AutoAlphaClip) ? ShaderPreviewCull.Off : ShaderPreviewCull.Back);
                bool doubleSided = effectiveCull == ShaderPreviewCull.Off;
                float effectiveParallax = (float.IsFinite(data.ParallaxScale) && data.ParallaxScale > 1e-5f)
                    ? data.ParallaxScale
                    : ((float.IsFinite(data.HeightScale) && data.HeightScale > 1e-5f) ? data.HeightScale : 0f);
                bool hasEffectiveHeight = heightTex.Image.IsValid && effectiveParallax > 1e-5f;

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
                if (data.IsSpecularWorkflow || data.MaskMode == FallbackMaskPackingMode.UnitySpecGloss) flags |= FallbackSurfaceFlags.SpecularWorkflow;
                if (data.SmoothnessFromAlbedoAlpha) flags |= FallbackSurfaceFlags.SmoothnessFromAlbedoAlpha;
                if (detailAlbedoTex.Image.IsValid) flags |= FallbackSurfaceFlags.HasDetailAlbedoMap;
                if (detailNormalTex.Image.IsValid) flags |= FallbackSurfaceFlags.HasDetailNormalMap;
                if (hasEffectiveHeight) flags |= FallbackSurfaceFlags.HasHeightMap;
                if (float.IsFinite(data.ClearCoat) && data.ClearCoat > 0f) flags |= FallbackSurfaceFlags.HasClearCoat;
                if (float.IsFinite(data.Anisotropy) && MathF.Abs(data.Anisotropy) > 1e-4f) flags |= FallbackSurfaceFlags.HasAnisotropy;
                if (float.IsFinite(data.Transmission) && data.Transmission > 0f) flags |= FallbackSurfaceFlags.HasTransmission;
                if (float.IsFinite(data.SubsurfaceMask) && data.SubsurfaceMask > 0f) flags |= FallbackSurfaceFlags.HasSubsurface;
                if (data.BaseUvChannel == 1) flags |= FallbackSurfaceFlags.BaseUsesUv1;
                if (data.DetailUvChannel == 1) flags |= FallbackSurfaceFlags.DetailUsesUv1;

                if (data.NormalMapDescriptor is { } normDesc)
                {
                    bool isObjectSpace = normDesc.Space == NormalMapSpace.ObjectSpace || normDesc.Encoding == NormalMapEncoding.ObjectSpaceRgb;
                    bool allowNormalDxt5nm = data.NormalMap != null
                        || (data.NormalMapTextureIndex >= 0
                            && _fallbackSceneTextureFormats.TryGetValue((data.NormalMapTextureIndex, false), out var normFormat)
                            && normFormat == PreviewTextureFormat.Bc3Unorm);
                    if (normDesc.Encoding == NormalMapEncoding.Dxt5nm && !isObjectSpace && allowNormalDxt5nm)
                    {
                        flags |= FallbackSurfaceFlags.NormalEncodingDxt5nm;
                    }
                    if (isObjectSpace)
                    {
                        flags |= FallbackSurfaceFlags.NormalEncodingObjectSpace;
                    }
                    if (!isObjectSpace && normDesc.VerticalOrientation == NormalMapVerticalOrientation.DirectXNegativeY)
                    {
                        flags |= FallbackSurfaceFlags.NormalFlipGreen;
                    }
                }

                bool allowDetailDxt5nm = data.DetailNormalMap != null
                    || (data.DetailNormalMapTextureIndex >= 0
                        && _fallbackSceneTextureFormats.TryGetValue((data.DetailNormalMapTextureIndex, false), out var detailNormFormat)
                        && detailNormFormat == PreviewTextureFormat.Bc3Unorm);

                bool hasMaskMap = maskTex.Image.IsValid && data.MaskMode != FallbackMaskPackingMode.None;
                var extendedCb = BuildFallbackExtendedCb(
                    data,
                    hasNormalMap: normalTex.Image.IsValid,
                    hasMaskMap: hasMaskMap,
                    hasEmissionMap: emissionTex.Image.IsValid,
                    hasDetailAlbedoMap: detailAlbedoTex.Image.IsValid,
                    hasDetailNormalMap: detailNormalTex.Image.IsValid,
                    hasHeightMap: hasEffectiveHeight,
                    customNormalSampler: normalTex.Image.IsValid && normalSamplerKey != baseSamplerKey,
                    customMaskSampler: hasMaskMap && maskSamplerKey != baseSamplerKey,
                    customEmissionSampler: emissionTex.Image.IsValid && emissionSamplerKey != baseSamplerKey,
                    allowDetailDxt5nm: allowDetailDxt5nm,
                    out bool hasExtendedState);
                var extendedCbBuffer = _fallbackDefaultExtendedCb;
                bool ownsExtendedCbBuffer = false;
                if (hasExtendedState)
                {
                    extendedCbBuffer = _device.CreateBuffer<FallbackExtendedCb>([extendedCb], PreviewBufferKind.Constant, mutable: false);
                    ownsExtendedCbBuffer = true;
                }

                bool hasExplicitBlend = (data.SrcBlend.HasValue || data.DstBlend.HasValue
                        || data.SrcBlendAlpha.HasValue || data.DstBlendAlpha.HasValue
                        || data.BlendOp.HasValue || data.BlendOpAlpha.HasValue)
                    && !((data.SrcBlend ?? ShaderPreviewBlend.One) == ShaderPreviewBlend.One
                        && (data.DstBlend ?? ShaderPreviewBlend.Zero) == ShaderPreviewBlend.Zero
                        && (data.BlendOp ?? ShaderPreviewBlendOp.Add) == ShaderPreviewBlendOp.Add
                        && (data.SrcBlendAlpha ?? data.SrcBlend ?? ShaderPreviewBlend.One) == ShaderPreviewBlend.One
                        && (data.DstBlendAlpha ?? data.DstBlend ?? ShaderPreviewBlend.Zero) == ShaderPreviewBlend.Zero
                        && (data.BlendOpAlpha ?? data.BlendOp ?? ShaderPreviewBlendOp.Add) == ShaderPreviewBlendOp.Add);
                bool transparent = data.AlphaMode == 2
                    || data.IsPremultipliedAlpha
                    || data.IsAdditiveBlend
                    || data.IsMultiplyBlend
                    || hasExplicitBlend
                    || data.RenderQueue > 2500;
                int queue = data.RenderQueue >= 0 ? data.RenderQueue : (transparent ? 3000 : (alphaClip ? 2450 : 2000));
                var pipelineStateKey = ResolveFallbackPipelineStateKey(data, effectiveCull, transparent);
                var retainedData = (data.BaseMap != null || data.NormalMap != null || data.MaskMap != null || data.EmissionMap != null
                    || data.DetailAlbedoMap != null || data.DetailNormalMap != null || data.HeightMap != null || data.HdrpMaps.Length != 0)
                    ? data with
                    {
                        BaseMap = null,
                        NormalMap = null,
                        MaskMap = null,
                        EmissionMap = null,
                        DetailAlbedoMap = null,
                        DetailNormalMap = null,
                        HeightMap = null,
                        HdrpMaps = []
                    }
                    : data;
                try
                {
                    SetFallbackMaterialEntry(key, new FallbackSceneMaterial(
                        retainedData,
                        baseTex, normalTex, maskTex, emissionTex,
                        detailAlbedoTex, detailNormalTex, heightTex,
                        materialSampler, normalSampler, maskSampler, emissionSampler,
                        detailAlbedoSampler, detailNormalSampler, heightSampler,
                        extendedCbBuffer, ownsExtendedCbBuffer,
                        flags, doubleSided, transparent, queue, pipelineStateKey)
                    {
                        HdrpLit = data.HdrpLit is { } lit ? CreateHdrpLitResources(lit, data.HdrpMaps) : null,
                        ExtendedCb = extendedCb
                    });
                }
                catch
                {
                    if (ownsExtendedCbBuffer)
                    {
                        ReleaseBuffer(extendedCbBuffer);
                    }
                    throw;
                }
            }
        }

        private static bool IsNonIdentityUvSt(NumericsVector4 st) =>
            float.IsFinite(st.X) && float.IsFinite(st.Y) && float.IsFinite(st.Z) && float.IsFinite(st.W)
            && MathF.Abs(st.X) > 1e-6f && MathF.Abs(st.Y) > 1e-6f
            && (MathF.Abs(st.X - 1f) > 1e-6f || MathF.Abs(st.Y - 1f) > 1e-6f
                || MathF.Abs(st.Z) > 1e-6f || MathF.Abs(st.W) > 1e-6f);

        private static bool IsNonIdentityRemap(System.Numerics.Vector2 remap) =>
            float.IsFinite(remap.X) && float.IsFinite(remap.Y)
            && (MathF.Abs(remap.X) > 1e-6f || MathF.Abs(remap.Y - 1f) > 1e-6f);

        private static NumericsVector3 SanitizeNonNegativeVec3(NumericsVector3 value) =>
            new(
                float.IsFinite(value.X) ? MathF.Max(0f, value.X) : 0f,
                float.IsFinite(value.Y) ? MathF.Max(0f, value.Y) : 0f,
                float.IsFinite(value.Z) ? MathF.Max(0f, value.Z) : 0f);

        private static FallbackExtendedCb BuildFallbackExtendedCb(
            FallbackPbrMaterialData data,
            bool hasNormalMap,
            bool hasMaskMap,
            bool hasEmissionMap,
            bool hasDetailAlbedoMap,
            bool hasDetailNormalMap,
            bool hasHeightMap,
            bool customNormalSampler,
            bool customMaskSampler,
            bool customEmissionSampler,
            bool allowDetailDxt5nm,
            out bool hasExtendedState)
        {
            var extFlags = FallbackExtendedFlags.None;
            bool hasDetailMap = hasDetailAlbedoMap || hasDetailNormalMap;
            if (hasNormalMap && IsNonIdentityUvSt(data.NormalUvScaleOffset)) extFlags |= FallbackExtendedFlags.HasNormalSt;
            if (hasMaskMap && IsNonIdentityUvSt(data.MaskUvScaleOffset)) extFlags |= FallbackExtendedFlags.HasMaskSt;
            if (hasEmissionMap && IsNonIdentityUvSt(data.EmissionUvScaleOffset)) extFlags |= FallbackExtendedFlags.HasEmissionSt;
            if (hasDetailMap && IsNonIdentityUvSt(data.DetailUvScaleOffset)) extFlags |= FallbackExtendedFlags.HasDetailSt;
            if (hasHeightMap && IsNonIdentityUvSt(data.HeightUvScaleOffset)) extFlags |= FallbackExtendedFlags.HasHeightSt;
            if (IsNonIdentityRemap(data.MetallicRemap)) extFlags |= FallbackExtendedFlags.HasMetallicRemap;
            if (IsNonIdentityRemap(data.AoRemap)) extFlags |= FallbackExtendedFlags.HasAoRemap;
            if (IsNonIdentityRemap(data.SmoothnessRemap)) extFlags |= FallbackExtendedFlags.HasSmoothnessRemap;

            float detailAlbedoScale = float.IsFinite(data.DetailAlbedoScale) ? MathF.Max(0f, data.DetailAlbedoScale) : 1f;
            float detailNormalScale = float.IsFinite(data.DetailNormalScale) ? data.DetailNormalScale : 1f;
            if (hasDetailMap && (MathF.Abs(detailAlbedoScale - 1f) > 1e-6f || MathF.Abs(detailNormalScale - 1f) > 1e-6f))
            {
                extFlags |= FallbackExtendedFlags.HasDetailScales;
            }
            if (customNormalSampler) extFlags |= FallbackExtendedFlags.CustomNormalSampler;
            if (customMaskSampler) extFlags |= FallbackExtendedFlags.CustomMaskSampler;
            if (customEmissionSampler) extFlags |= FallbackExtendedFlags.CustomEmissionSampler;

            if (hasDetailNormalMap && data.DetailNormalMapDescriptor is { } detailNormDesc)
            {
                bool detailIsObjectSpace = detailNormDesc.Space == NormalMapSpace.ObjectSpace || detailNormDesc.Encoding == NormalMapEncoding.ObjectSpaceRgb;
                if (detailNormDesc.Encoding == NormalMapEncoding.Dxt5nm && !detailIsObjectSpace && allowDetailDxt5nm)
                {
                    extFlags |= FallbackExtendedFlags.DetailNormalDxt5nm;
                }
                if (!detailIsObjectSpace && detailNormDesc.VerticalOrientation == NormalMapVerticalOrientation.DirectXNegativeY)
                {
                    extFlags |= FallbackExtendedFlags.DetailNormalFlipGreen;
                }
            }

            var specColor = SanitizeNonNegativeVec3(data.SpecularColorLinear);
            float parallaxScale = float.IsFinite(data.ParallaxScale) ? MathF.Max(0f, data.ParallaxScale) : 0f;
            float heightScale = float.IsFinite(data.HeightScale) ? data.HeightScale : 0f;
            float clearCoat = float.IsFinite(data.ClearCoat) ? Math.Clamp(data.ClearCoat, 0f, 1f) : 0f;
            float clearCoatRoughness = float.IsFinite(data.ClearCoatRoughness) ? Math.Clamp(data.ClearCoatRoughness, 0.04f, 1f) : 0.15f;
            float anisotropy = float.IsFinite(data.Anisotropy) ? Math.Clamp(data.Anisotropy, -1f, 1f) : 0f;
            float transmission = float.IsFinite(data.Transmission) ? Math.Clamp(data.Transmission, 0f, 1f) : 0f;
            float sssMask = float.IsFinite(data.SubsurfaceMask) ? Math.Clamp(data.SubsurfaceMask, 0f, 1f) : 0f;
            var sssColor = SanitizeNonNegativeVec3(data.SubsurfaceColorLinear);
            float ior = float.IsFinite(data.Ior) && data.Ior > 0f ? MathF.Max(data.Ior, 1f) : 1.5f;

            bool needsSpecColor = data.IsSpecularWorkflow || data.MaskMode == FallbackMaskPackingMode.UnitySpecGloss;
            hasExtendedState = extFlags != FallbackExtendedFlags.None
                || needsSpecColor
                || parallaxScale > 0f
                || MathF.Abs(heightScale) > 1e-6f
                || clearCoat > 0f
                || MathF.Abs(anisotropy) > 1e-4f
                || transmission > 0f
                || sssMask > 0f;

            if (!hasExtendedState)
            {
                return FallbackExtendedCb.CreateDefault();
            }

            return new FallbackExtendedCb
            {
                NormalUvScaleOffset = (extFlags & FallbackExtendedFlags.HasNormalSt) != 0 ? data.NormalUvScaleOffset : new NumericsVector4(1f, 1f, 0f, 0f),
                MaskUvScaleOffset = (extFlags & FallbackExtendedFlags.HasMaskSt) != 0 ? data.MaskUvScaleOffset : new NumericsVector4(1f, 1f, 0f, 0f),
                EmissionUvScaleOffset = (extFlags & FallbackExtendedFlags.HasEmissionSt) != 0 ? data.EmissionUvScaleOffset : new NumericsVector4(1f, 1f, 0f, 0f),
                DetailUvScaleOffset = (extFlags & FallbackExtendedFlags.HasDetailSt) != 0 ? data.DetailUvScaleOffset : new NumericsVector4(1f, 1f, 0f, 0f),
                HeightUvScaleOffset = (extFlags & FallbackExtendedFlags.HasHeightSt) != 0 ? data.HeightUvScaleOffset : new NumericsVector4(1f, 1f, 0f, 0f),
                MetallicAoRemap = new NumericsVector4(
                    (extFlags & FallbackExtendedFlags.HasMetallicRemap) != 0 ? data.MetallicRemap.X : 0f,
                    (extFlags & FallbackExtendedFlags.HasMetallicRemap) != 0 ? data.MetallicRemap.Y : 1f,
                    (extFlags & FallbackExtendedFlags.HasAoRemap) != 0 ? data.AoRemap.X : 0f,
                    (extFlags & FallbackExtendedFlags.HasAoRemap) != 0 ? data.AoRemap.Y : 1f),
                SmoothnessDetailParams = new NumericsVector4(
                    (extFlags & FallbackExtendedFlags.HasSmoothnessRemap) != 0 ? data.SmoothnessRemap.X : 0f,
                    (extFlags & FallbackExtendedFlags.HasSmoothnessRemap) != 0 ? data.SmoothnessRemap.Y : 1f,
                    detailAlbedoScale,
                    detailNormalScale),
                SpecularColorAndParallax = new NumericsVector4(specColor, parallaxScale),
                CoatAnisoTransmission = new NumericsVector4(clearCoat, clearCoatRoughness, anisotropy, transmission),
                SubsurfaceColorAndMask = new NumericsVector4(sssColor, sssMask),
                Ior = ior,
                HeightScale = heightScale,
                ExtendedFlags = (uint)extFlags,
                ExtendedReserved0 = 0u
            };
        }

        private FallbackSamplerKey ResolveFallbackSamplerKey(
            MaterialSamplerSettings? explicitSampler,
            ShaderPreviewTexture? inlineTexture,
            int uploadedTextureIndex,
            int fallbackWrapU,
            int fallbackWrapV,
            FallbackSamplerKey fallbackKey)
        {
            if (explicitSampler is { HasExplicitSettings: true } s)
            {
                return FallbackSamplerKey.FromMaterialSampler(s);
            }
            if (inlineTexture != null)
            {
                return FallbackSamplerKey.FromTexture(inlineTexture);
            }
            if (uploadedTextureIndex >= 0 && _fallbackSceneTextureSamplers.TryGetValue(uploadedTextureIndex, out var uploadedKey))
            {
                if (fallbackWrapU >= 0 || fallbackWrapV >= 0)
                {
                    int wU = fallbackWrapU >= 0 ? Math.Clamp(fallbackWrapU, 0, 3) : uploadedKey.WrapU;
                    int wV = fallbackWrapV >= 0 ? Math.Clamp(fallbackWrapV, 0, 3) : uploadedKey.WrapV;
                    return uploadedKey with { WrapU = wU, WrapV = wV };
                }
                return uploadedKey;
            }
            if (fallbackWrapU >= 0 || fallbackWrapV >= 0)
            {
                int wU = fallbackWrapU >= 0 ? Math.Clamp(fallbackWrapU, 0, 3) : fallbackKey.WrapU;
                int wV = fallbackWrapV >= 0 ? Math.Clamp(fallbackWrapV, 0, 3) : (fallbackWrapU >= 0 ? wU : fallbackKey.WrapV);
                return fallbackKey with { WrapU = wU, WrapV = wV };
            }
            return fallbackKey;
        }

        private void ReleaseFallbackMaterialResources(FallbackSceneMaterial? material)
        {
            if (material == null)
            {
                return;
            }
            ReleaseHdrpLit(material);
            if (material.OwnsExtendedCbBuffer && material.ExtendedCbBuffer.IsValid)
            {
                ReleaseBuffer(material.ExtendedCbBuffer);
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
            bool generateMips = texture.MipCount <= 1 && texture.Filter >= 1;
            return GetOrUploadSharedTexture(texture, name, generateMips: generateMips, retainReferenceCache: false);
        }

        private GpuSamplerHandle GetFallbackMaterialSampler(FallbackSamplerKey key)
        {
            if (key == FallbackSamplerKey.DefaultLinearWrap)
            {
                return _fallbackLinearWrapSampler;
            }

            if (!_fallbackMaterialSamplers.TryGetValue(key, out var sampler))
            {
                sampler = _device.CreateSampler(new PreviewSamplerDesc(
                    FilterMode: key.FilterMode,
                    WrapMode: key.WrapU,
                    Anisotropy: key.Anisotropy,
                    MipBias: key.MipBias,
                    WrapV: key.WrapV,
                    WrapW: key.WrapW));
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
            _fallbackDefaultExtendedCb = _device.CreateBuffer<FallbackExtendedCb>([FallbackExtendedCb.CreateDefault()], PreviewBufferKind.Constant, mutable: false);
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
            try
            {
                var sampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: wrapMode));
                return new ShaderPreviewRenderer.GpuTexture(img, sampler);
            }
            catch
            {
                ReleaseTexture(img);
                throw;
            }
        }

        private void ResetFallbackPbrSceneState()
        {
            for (int slot = 0; slot < _fallbackSlotHighWater; slot++)
            {
                ReleaseFallbackMaterialResources(_denseFallbackMaterials[slot]);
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
            _stencilFallbackMaterialCount = 0;
            _fallbackSceneTextures.Clear();
            _fallbackSceneTextureFormats.Clear();
            _fallbackSceneTextureSamplers.Clear();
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
            {
                ReleaseFallbackMaterialResources(_denseFallbackMaterials[slot]);
            }
            ReleaseBuffer(_fallbackFrameCb);
            ReleaseBuffer(_hdrpProbeBlendCb);
            ReleaseBuffer(_cameraColorBuffer);
            _cameraColorBuffer = default;
            _cameraColorParameters = default;
            _cameraColorOptions = default;
            ReleaseBuffer(_fallbackObjectCb);
            ReleaseBuffer(_fallbackDefaultExtendedCb);
            _fallbackDefaultExtendedCb = default;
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
            _stencilFallbackMaterialCount = 0;
            _fallbackSceneTextures.Clear();
            _fallbackSceneTextureFormats.Clear();
            _fallbackSceneTextureSamplers.Clear();
            _fallbackPbrPipelines.Clear();
            _fallbackPbrInstancedPipelines.Clear();
            _fallbackPbrInstancedIndirectPipelines.Clear();
            _fallbackPbrStencilPipelines.Clear();
            _fallbackPbrInstancedStencilPipelines.Clear();
            _fallbackPbrInstancedIndirectStencilPipelines.Clear();
        }
    }
}
