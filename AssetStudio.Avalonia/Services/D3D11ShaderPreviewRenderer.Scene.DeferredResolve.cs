#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private int _cachedSpecCubeHandleId;
        private SharedTextureKey _cachedSpecCubeKey;
        private int _cachedSpecCubeMipCount;

        private float ResolveSpecCubeMaxMip(GpuTextureHandle specCube)
        {
            if (!specCube.IsValid)
            {
                return 0f;
            }
            if (specCube == _bakedSkyboxCubemap || specCube == _defaultEnvSpecCube.Image)
            {
                return MathF.Max(0f, SkyboxCubemapMips - 1);
            }
            if (_cachedSpecCubeHandleId == specCube.Id
                && _cachedSpecCubeMipCount > 0
                && _sharedTextures.TryGetValue(_cachedSpecCubeKey, out var cachedGpu)
                && cachedGpu.Image == specCube)
            {
                return MathF.Max(0f, _cachedSpecCubeMipCount - 1);
            }
            foreach (var kv in _sharedTextures)
            {
                if (kv.Value.Image == specCube)
                {
                    int mips = kv.Key.GenerateMips
                        ? PreviewTextureFormatInfo.ComputeFullMipCount(Math.Max(1, kv.Key.Width), Math.Max(1, kv.Key.Height))
                        : Math.Max(1, kv.Key.MipCount);
                    _cachedSpecCubeHandleId = specCube.Id;
                    _cachedSpecCubeKey = kv.Key;
                    _cachedSpecCubeMipCount = mips;
                    return MathF.Max(0f, mips - 1);
                }
            }
            return MathF.Max(0f, SkyboxCubemapMips - 1);
        }

        private void ResolveUrpGBuffer(
            SceneFrameContext frame,
            bool usesOctahedralNormals,
            bool needsFallbackIbl,
            bool hasShadowmask = false,
            bool hasRenderingLayers = false)
        {
            EnsureUrpDeferredResolveResources();
            EnsureFallbackPbrResources();

            bool shadowActive = frame.ShadowActive && _shadowMap.IsValid && frame.MainLightShadowStrength > 1e-4f;
            bool ssaoActive = frame.UrpSsaoReady && _urpAoTexture.IsValid;
            bool hasSpecCube = frame.DefaultSpecCube.Image.IsValid;
            bool shadowmaskActive = hasShadowmask && _urpGbuffer5.IsValid;
            bool renderingLayersActive = (hasRenderingLayers || frame.UrpRenderingLayersReady) && _urpRenderingLayersTexture.IsValid;
            var urpSettings = frame.ResolvedUrpSettings;
            bool useLightLayers = urpSettings is { LightLayers: true } && renderingLayersActive;
            uint mainLightLayerMask = frame.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? uint.MaxValue;
            float specCubeMaxMip = ResolveSpecCubeMaxMip(frame.DefaultSpecCube.Image);
            int additionalCount = frame.PackedAdditionalLinear.Count;
            int fogMode = UrpDeferredLighting.ComputeFogMode(frame.ActiveFogMode, frame.Options.EnableFog);
            float ssaoDirectStrength = frame.UrpSsaoReady
                ? frame.UrpSsaoDirectLightingStrength
                : (urpSettings?.SsaoDirectLightingStrength ?? 0.25f);

            bool hasAdditionalShadows = frame.HasAdditionalShadows
                && frame.AdditionalShadowAtlas.IsValid
                && frame.AdditionalShadows.WorldToShadow.Length > 0
                && additionalCount > 0;
            int mainOccChannel = frame.SceneLighting?.MainLightInfo?.OcclusionMaskChannel is >= 0 and <= 3
                ? frame.SceneLighting.MainLightInfo.OcclusionMaskChannel
                : -1;

            Span<NumericsMatrix4x4> cascadeMats = stackalloc NumericsMatrix4x4[4];
            if (frame.HasMainShadowCascades && shadowActive)
            {
                var c = frame.MainShadowCascades;
                cascadeMats[0] = c.WorldToShadow0;
                cascadeMats[1] = c.WorldToShadow1;
                cascadeMats[2] = c.WorldToShadow2;
                cascadeMats[3] = c.WorldToShadow3;
            }

            Span<NumericsVector4> cb = stackalloc NumericsVector4[UrpDeferredLighting.SceneConstantVectorCount];
            UrpDeferredLighting.WriteSceneResolveConstants(
                cb,
                in frame.InvViewProj,
                in frame.WorldToShadow0,
                frame.Eye,
                frame.MainLightDirLH,
                frame.MainLightColorLinear,
                frame.MainLightShadowStrength,
                frame.MainLightSoftShadows,
                frame.MainLightShadowNormalBias,
                shadowActive,
                frame.PackedShadows.ShadowmapSize,
                frame.AmbientSkyLinear,
                frame.AmbientGroundLinear,
                frame.AmbientEquatorLinear,
                needsFallbackIbl ? 1f : 0f,
                ssaoActive,
                ssaoDirectStrength,
                usesOctahedralNormals
                    ? UrpDeferredLighting.NormalEncodingOctahedral888
                    : UrpDeferredLighting.NormalEncodingRawSigned,
                additionalCount,
                frame.FogColorLinear,
                frame.FogParamsLinear,
                fogMode,
                frame.DefaultSpecCubeHdrLinear,
                hasSpecCube,
                specCubeMaxMip: specCubeMaxMip,
                hasShadowmask: shadowmaskActive,
                hasRenderingLayers: renderingLayersActive,
                mainLightLayerMask: mainLightLayerMask,
                useLightLayers: useLightLayers,
                isDeferredPlus: false,
                cascadeWorldToShadow: cascadeMats,
                cascadeSplitSphere0: frame.HasMainShadowCascades ? frame.MainShadowCascades.SplitSphere0 : default,
                cascadeSplitSphere1: frame.HasMainShadowCascades ? frame.MainShadowCascades.SplitSphere1 : default,
                cascadeSplitSphere2: frame.HasMainShadowCascades ? frame.MainShadowCascades.SplitSphere2 : default,
                cascadeSplitSphere3: frame.HasMainShadowCascades ? frame.MainShadowCascades.SplitSphere3 : default,
                cascadeSplitSqRadii: frame.HasMainShadowCascades ? frame.MainShadowCascades.SplitSqRadii : default,
                cascadeBorders: frame.HasMainShadowCascades ? frame.MainShadowCascades.CascadeBorders : default,
                cascadeCount: frame.HasMainShadowCascades ? frame.MainShadowCascades.CascadeCount : 0,
                shadowFadeScale: frame.HasMainShadowCascades ? frame.MainShadowCascades.ShadowFadeScale : 0f,
                shadowFadeBias: frame.HasMainShadowCascades ? frame.MainShadowCascades.ShadowFadeBias : 0f,
                hasAdditionalShadows: hasAdditionalShadows,
                additionalShadowmapSize: hasAdditionalShadows ? frame.AdditionalShadows.ShadowmapSize : default,
                mainLightOcclusionChannel: mainOccChannel);
            _device.UpdateBuffer<NumericsVector4>(_urpGbufferResolveCb, cb);

            const int addShadowStride = 80;
            int addShadowSlots = Math.Max(1, additionalCount);
            int addShadowBytes = addShadowSlots * addShadowStride;
            if (_urpAdditionalShadowDatasScratch.Length < addShadowBytes)
            {
                _urpAdditionalShadowDatasScratch = new byte[addShadowBytes];
            }
            var addShadowSpan = _urpAdditionalShadowDatasScratch.AsSpan(0, addShadowBytes);
            addShadowSpan.Clear();
            if (hasAdditionalShadows)
            {
                int copyCount = Math.Min(additionalCount, Math.Min(frame.AdditionalShadows.WorldToShadow.Length, frame.AdditionalShadows.ShadowParams.Length));
                for (int i = 0; i < copyCount; i++)
                {
                    var sm = frame.AdditionalShadows.WorldToShadow[i];
                    var sp = frame.AdditionalShadows.ShadowParams[i];
                    var slot = addShadowSpan.Slice(i * addShadowStride, addShadowStride);
                    MemoryMarshal.Write(slot.Slice(0, 64), in sm);
                    MemoryMarshal.Write(slot.Slice(64, 16), in sp);
                }
            }
            else
            {
                var unshadowed = new NumericsVector4(0f, 0f, 0f, -1f);
                for (int i = 0; i < addShadowSlots; i++)
                {
                    MemoryMarshal.Write(addShadowSpan.Slice(i * addShadowStride + 64, 16), in unshadowed);
                }
            }
            UploadOrResizeMutableStructuredBuffer(
                ref _urpAdditionalShadowDatasSb,
                ref _urpAdditionalShadowDatasSbBytes,
                addShadowSpan,
                addShadowStride);

            var shadowTex = shadowActive ? _shadowMap : _fallbackEmptyShadowMap;
            var addShadowTex = hasAdditionalShadows ? frame.AdditionalShadowAtlas : _fallbackEmptyShadowMap;
            var shadowCmp = (shadowActive || hasAdditionalShadows) && _shadowComparisonSampler.IsValid
                ? _shadowComparisonSampler
                : _fallbackShadowCmpSampler;
            var ssaoTex = ssaoActive ? _urpAoTexture : EnsureHdrpWhite2D();
            var specCubeTex = hasSpecCube ? frame.DefaultSpecCube.Image : EnsureHdrpBlackCube();
            var shadowmaskTex = shadowmaskActive ? _urpGbuffer5 : _fallbackWhiteTex.Image;
            var renderingLayersTex = renderingLayersActive ? _urpRenderingLayersTexture : _fallbackWhiteTex.Image;
            var additionalLightsSb = GetOrUpdateDynamicAdditionalLightsBuffer(
                frame, UrpRenderPipelineProvider.AdditionalLightStructBytesWithLayerMask);

            ReadOnlySpan<GpuTextureHandle> inputs =
            [
                _gbuffer0,
                _gbuffer1,
                _gbuffer2,
                _gbuffer3,
                _depthTexture,
                shadowTex,
                ssaoTex,
                specCubeTex
            ];
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
            [
                (9, shadowmaskTex),
                (10, renderingLayersTex),
                (11, addShadowTex)
            ];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured =
            [
                (8, additionalLightsSb),
                (12, _urpAdditionalShadowDatasSb)
            ];
            DrawDeferredResolve(
                frame,
                _urpGbufferResolvePipeline,
                _urpGbufferResolveCb,
                inputs,
                sampler: _urpGbufferResolveSampler,
                structuredInputs: structured,
                extraTextures: extraTextures,
                secondarySampler: shadowCmp);
        }

        private const int BuiltInDeferredLightsPerRow = 256;
        private const int BuiltInDeferredLightsTexWidth = BuiltInDeferredLightsPerRow * 4;
        private GpuTextureHandle _builtinDeferredLightsTex;
        private int _builtinDeferredLightsTexHeight;
        private NumericsVector4[] _builtinDeferredLightsScratch = Array.Empty<NumericsVector4>();

        private int UploadBuiltInDeferredAdditionalLights(SceneFrameContext frame, bool targetIsLinear, uint unionLayerBits)
        {
            var source = frame.SceneLighting?.AdditionalLights;
            int count = 0;
            if (source is { Count: > 0 })
            {
                for (int i = 0; i < source.Count; i++)
                {
                    var light = source[i];
                    if (light == null
                        || !light.IsRealtimeContributor
                        || light.Kind is not (LightType.Point or LightType.Spot or LightType.Directional))
                    {
                        continue;
                    }
                    if (unionLayerBits != 0u && (light.CullingMask & unionLayerBits) == 0u)
                    {
                        continue;
                    }

                    int baseIdx = count * 4;
                    if (baseIdx + 4 > _builtinDeferredLightsScratch.Length)
                    {
                        int rowsNeeded = (count + 1 + BuiltInDeferredLightsPerRow - 1) / BuiltInDeferredLightsPerRow;
                        Array.Resize(ref _builtinDeferredLightsScratch, rowsNeeded * BuiltInDeferredLightsTexWidth);
                    }
                    float intensity = MathF.Max(0f, light.Intensity);
                    var color = targetIsLinear ? light.EffectiveColorLinear : light.EffectiveColorRgb;
                    if (light.Kind == LightType.Directional)
                    {
                        var fwdLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(light.EffectiveDirectionRH, -NumericsVector3.UnitY);
                        _builtinDeferredLightsScratch[baseIdx] = new NumericsVector4(-fwdLH, 0f);
                        _builtinDeferredLightsScratch[baseIdx + 1] = new NumericsVector4(color * intensity, 0f);
                        _builtinDeferredLightsScratch[baseIdx + 2] = NumericsVector4.Zero;
                        _builtinDeferredLightsScratch[baseIdx + 3] = NumericsVector4.Zero;
                    }
                    else
                    {
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                        float invRangeSq = 1f / (range * range);
                        _builtinDeferredLightsScratch[baseIdx] = new NumericsVector4(posLH, 1f);
                        _builtinDeferredLightsScratch[baseIdx + 1] = new NumericsVector4(color * intensity, 0f);
                        if (light.Kind == LightType.Spot)
                        {
                            float outerDeg = float.IsFinite(light.SpotAngle) && light.SpotAngle > 0f
                                ? Math.Clamp(light.SpotAngle, 1f, 179f)
                                : 45f;
                            float innerDeg = float.IsFinite(light.InnerSpotAngle) && light.InnerSpotAngle > 0f
                                ? Math.Clamp(light.InnerSpotAngle, 0f, outerDeg)
                                : outerDeg * 0.5f;
                            float cosOuter = MathF.Cos(outerDeg * (MathF.PI / 360f));
                            float cosInner = MathF.Cos(innerDeg * (MathF.PI / 360f));
                            float spotScale = 1f / MathF.Max(cosInner - cosOuter, 0.001f);
                            float spotOffset = -cosOuter * spotScale;
                            var fwdLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(light.EffectiveDirectionRH, -NumericsVector3.UnitZ);
                            _builtinDeferredLightsScratch[baseIdx + 2] = new NumericsVector4(invRangeSq, 1f, spotScale, spotOffset);
                            _builtinDeferredLightsScratch[baseIdx + 3] = new NumericsVector4(-fwdLH, 1f);
                        }
                        else
                        {
                            _builtinDeferredLightsScratch[baseIdx + 2] = new NumericsVector4(invRangeSq, 1f, 0f, 0f);
                            _builtinDeferredLightsScratch[baseIdx + 3] = NumericsVector4.Zero;
                        }
                    }
                    count++;
                }
            }

            if (count == 0 && _builtinDeferredLightsTex.IsValid)
            {
                return 0;
            }

            int requiredHeight = Math.Max(1, (count + BuiltInDeferredLightsPerRow - 1) / BuiltInDeferredLightsPerRow);
            int targetHeight = !_builtinDeferredLightsTex.IsValid || requiredHeight > _builtinDeferredLightsTexHeight
                ? requiredHeight
                : _builtinDeferredLightsTexHeight;
            int totalTexels = targetHeight * BuiltInDeferredLightsTexWidth;
            if (_builtinDeferredLightsScratch.Length < totalTexels)
            {
                Array.Resize(ref _builtinDeferredLightsScratch, totalTexels);
            }
            if (count * 4 < totalTexels)
            {
                _builtinDeferredLightsScratch.AsSpan(count * 4, totalTexels - count * 4).Clear();
            }

            const int rowPitch = BuiltInDeferredLightsTexWidth * 16;
            if (!_builtinDeferredLightsTex.IsValid || requiredHeight > _builtinDeferredLightsTexHeight)
            {
                ReleaseTexture(_builtinDeferredLightsTex);
                _builtinDeferredLightsTexHeight = requiredHeight;
                var uploadBytes = MemoryMarshal.AsBytes(_builtinDeferredLightsScratch.AsSpan(0, totalTexels));
                _builtinDeferredLightsTex = _device.CreateTexture(new PreviewTextureDesc(
                    Width: BuiltInDeferredLightsTexWidth,
                    Height: requiredHeight,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    MipLevels: 1,
                    ArraySize: 1,
                    Mutable: true),
                    uploadBytes,
                    [new PreviewTextureSubresource(Offset: 0, Length: rowPitch * requiredHeight, RowPitch: rowPitch, SlicePitch: rowPitch * requiredHeight)]);
            }
            else
            {
                _device.UpdateTexture2D(
                    _builtinDeferredLightsTex,
                    MemoryMarshal.AsBytes(_builtinDeferredLightsScratch.AsSpan(0, totalTexels)),
                    rowPitch: rowPitch);
            }

            return count;
        }

        private void ResolveBuiltInGBuffer(SceneFrameContext frame, List<Scene3DShaderDraw>? builtinDeferredOverride = null)
        {
            var builtinList = builtinDeferredOverride ?? _builtinDeferredScratch;
            EnsureSceneDeferredResolveResources();
            EnsureFallbackPbrResources();
            if (!_builtinGbufferResolvePipeline.IsValid)
            {
                _builtinGbufferResolvePipeline = CreateDeferredResolvePipeline(SceneRendererBuiltinShaders.CreateStage(BuiltInSceneDeferredResolvePsBytecode.Value));
                Span<NumericsVector4> initCb = stackalloc NumericsVector4[38];
                _builtinGbufferResolveCb = _device.CreateBuffer<NumericsVector4>(initCb, PreviewBufferKind.Constant, mutable: true);
            }

            bool shadowActive = frame.ShadowActive && _shadowMap.IsValid && frame.MainLightShadowStrength > 1e-4f;
            if (shadowActive && !frame.ScreenSpaceShadowReady)
            {
                ExecuteScreenSpaceShadowCollector(frame);
            }

            bool targetIsLinear = frame.Options.UnifiedMode || _linearTargets;
            bool allGamma = builtinList.Count > 0;
            bool isHdrDeferred = builtinList.Count > 0;
            uint unionLayerBits = 0u;
            bool anyLightmapped = false;
            bool allLightmapped = builtinList.Count > 0;
            for (int i = 0; i < builtinList.Count; i++)
            {
                var draw = builtinList[i];
                if ((uint)draw.Layer < 32u) unionLayerBits |= 1u << draw.Layer;
                if (draw.LightmapIndex >= 0) anyLightmapped = true;
                else allLightmapped = false;

                var mat = GetMaterialByKey(draw.MaterialKey);
                if (mat.IsLinear)
                {
                    allGamma = false;
                }
                if (mat.Passes.Length == 0 || !mat.Passes[0].Operation.Pass.Keywords.Contains("UNITY_HDR_ON", StringComparer.Ordinal))
                {
                    isHdrDeferred = false;
                }
            }
            bool convertGammaToLinear = targetIsLinear && allGamma;

            var mainInfo = frame.SceneLighting?.MainLightInfo;
            bool mainLightExcluded = mainInfo != null
                && unionLayerBits != 0u && (mainInfo.CullingMask & unionLayerBits) == 0u;
            bool subtractiveDedup = mainInfo?.IsSubtractive == true && anyLightmapped && allLightmapped;

            var lightColor = targetIsLinear ? frame.MainLightColorLinear : frame.MainLightColorGamma;
            var ambientSky = targetIsLinear ? frame.AmbientSkyLinear : ToSrgbVector(frame.AmbientSkyLinear);
            var ambientEq = targetIsLinear ? frame.AmbientEquatorLinear : ToSrgbVector(frame.AmbientEquatorLinear);
            var ambientGnd = targetIsLinear ? frame.AmbientGroundLinear : ToSrgbVector(frame.AmbientGroundLinear);
            var fogParams = targetIsLinear ? frame.FogParamsLinear : frame.FogParamsGamma;
            var fogColor = targetIsLinear ? frame.FogColorLinear : frame.FogColorGamma;
            int fogMode = frame.Options.EnableFog ? frame.ActiveFogMode : 0;
            bool hasSpecCube = frame.DefaultSpecCube.Image.IsValid;
            var specHdr = targetIsLinear ? frame.DefaultSpecCubeHdrLinear : frame.DefaultSpecCubeHdrGamma;
            int addLightCount = UploadBuiltInDeferredAdditionalLights(frame, targetIsLinear, unionLayerBits);
            var invVp = frame.InvViewProj;

            Span<NumericsVector4> cb = stackalloc NumericsVector4[38];
            cb.Clear();
            cb[0] = new(invVp.M11, invVp.M12, invVp.M13, invVp.M14);
            cb[1] = new(invVp.M21, invVp.M22, invVp.M23, invVp.M24);
            cb[2] = new(invVp.M31, invVp.M32, invVp.M33, invVp.M34);
            cb[3] = new(invVp.M41, invVp.M42, invVp.M43, invVp.M44);
            cb[4] = new(frame.Eye, 1f);
            cb[5] = new(frame.MainLightDirLH, 0f);
            cb[6] = new(lightColor, frame.MainLightShadowStrength);
            cb[7] = new(ambientSky, shadowActive && frame.ScreenSpaceShadowReady ? 1f : 0f);
            cb[8] = new(ambientEq, hasSpecCube ? 1f : 0f);
            cb[9] = new(ambientGnd, 0f);
            cb[10] = fogParams;
            cb[11] = fogColor;
            cb[12] = new(convertGammaToLinear ? 1f : 0f, convertGammaToLinear ? 0f : 1f, isHdrDeferred ? 1f : 0f, fogMode);
            cb[13] = new(addLightCount, ResolveSpecCubeMaxMip(frame.DefaultSpecCube.Image), specHdr.X, specHdr.Y);
            if (frame.HasMainShadowCascades && shadowActive)
            {
                var c = frame.MainShadowCascades;
                var w0 = c.WorldToShadow0;
                var w1 = c.WorldToShadow1;
                var w2 = c.WorldToShadow2;
                var w3 = c.WorldToShadow3;
                MemoryMarshal.Write(MemoryMarshal.AsBytes(cb.Slice(14, 4)), in w0);
                MemoryMarshal.Write(MemoryMarshal.AsBytes(cb.Slice(18, 4)), in w1);
                MemoryMarshal.Write(MemoryMarshal.AsBytes(cb.Slice(22, 4)), in w2);
                MemoryMarshal.Write(MemoryMarshal.AsBytes(cb.Slice(26, 4)), in w3);
                cb[30] = c.SplitSphere0;
                cb[31] = c.SplitSphere1;
                cb[32] = c.SplitSphere2;
                cb[33] = c.SplitSphere3;
                cb[34] = c.SplitSqRadii;
                cb[35] = c.CascadeBorders;
                cb[36] = new(c.CascadeCount, frame.MainLightSoftShadows ? 1f : 0f, c.ShadowFadeScale, c.ShadowFadeBias);
            }
            cb[37] = new(
                frame.PackedShadows.ShadowmapSize.X > 0f ? frame.PackedShadows.ShadowmapSize.X : 1f / 2048f,
                frame.PackedShadows.ShadowmapSize.Y > 0f ? frame.PackedShadows.ShadowmapSize.Y : 1f / 2048f,
                subtractiveDedup ? 1f : 0f,
                mainLightExcluded ? 1f : 0f);
            _device.UpdateBuffer<NumericsVector4>(_builtinGbufferResolveCb, cb);

            var shadowTex = shadowActive && frame.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid
                ? _screenSpaceShadowTarget
                : _fallbackWhiteTex.Image;
            var specCubeTex = hasSpecCube ? frame.DefaultSpecCube.Image : EnsureHdrpBlackCube();
            var rawShadowMap = shadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
            var shadowCmp = shadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
            DrawDeferredResolve(
                frame,
                _builtinGbufferResolvePipeline,
                _builtinGbufferResolveCb,
                [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, shadowTex, specCubeTex, _builtinDeferredLightsTex, rawShadowMap],
                EnsureLinearClampSampler(),
                secondarySampler: shadowCmp);
        }

        private GpuTextureHandle _hdrpLtcLutImage;
        private GpuTextureHandle _hdrpFgdLutImage;
        private GpuTextureHandle _hdrpCharlieFgdLutImage;

        private GpuTextureHandle GetHdrpFgdLut()
        {
            if (!_hdrpFgdLutImage.IsValid)
                _hdrpFgdLutImage = GetOrUploadSharedTexture(HdrpDeferredLighting.PreintegratedFgd, "__hdrp_fgd_lut").Image;
            return _hdrpFgdLutImage;
        }

        private GpuTextureHandle GetHdrpCharlieFgdLut()
        {
            if (!_hdrpCharlieFgdLutImage.IsValid)
                _hdrpCharlieFgdLutImage = GetOrUploadSharedTexture(HdrpDeferredLighting.PreintegratedCharlieFgd, "__hdrp_charlie_fgd_lut").Image;
            return _hdrpCharlieFgdLutImage;
        }

        private void ResolveHdrpGBuffer(SceneFrameContext frame, List<Scene3DShaderDraw>? hdrpDeferredOverride = null, bool? lightLayersOverride = null)
        {
            var hdrpList = hdrpDeferredOverride ?? _hdrpDeferredScratch;
            var lightColor = frame.MainLightColorLinear;
            if (frame.SceneLighting is { UseSceneLights: true } lighting)
            {
                lightColor = lighting.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } sun
                    ? sun.EffectiveColorLinear * sun.Intensity : NumericsVector3.Zero;
            }
            Span<NumericsVector4> cb = stackalloc NumericsVector4[HdrpDeferredLighting.SceneConstantVectorCount];
            cb.Clear();
            cb[0] = new(frame.MainLightDirLH, HdrpRenderPipelineProvider.DirectionalMinRoughness(
                frame.SceneLighting?.MainLightInfo?.Hdrp?.AngularDiameter ?? Scene3DHdrpLight.DefaultAngularDiameter));
            cb[1] = new(lightColor, 1);
            HdrpDeferredLighting.WriteCamera(cb, frame.View, frame.RenderProjection, frame.Width, frame.Height);
            bool layers = lightLayersOverride ?? GetHdrpDrawUsesLightLayers(hdrpList[0], frame);
            int hdrpGen = ResolveHdrpGeneration(frame);
            if (!_hdrpResolvePipeline.IsValid)
                _hdrpResolvePipeline = CreateDeferredResolvePipeline(HdrpDeferredLighting.SceneFragment.Value);
            uint lightMask = frame.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? uint.MaxValue;
            uint tileWords = PrepareHdrpLightTiles(frame);
            var cbUints = MemoryMarshal.Cast<NumericsVector4, uint>(cb);
            cbUints[8 * 4 + 0] = lightMask;
            cbUints[8 * 4 + 1] = tileWords;
            cbUints[8 * 4 + 2] = layers ? 1u : 0u;
            cbUints[8 * 4 + 3] = HdrpLobes(frame.SceneLighting?.MainLightInfo?.Hdrp);
            bool hasIbl = frame.HdrpDeferredIblCube.IsValid && frame.HdrpDeferredIblIntensity > 0f;
            cb[9] = new(
                frame.HdrpAutoExposureActive ? -1f : frame.HdrpExposureMultiplier,
                hasIbl ? frame.HdrpDeferredIblIntensity : 0f,
                hasIbl ? frame.HdrpDeferredIblMaxMip : 0f,
                0f);
            cbUints[9 * 4 + 3] = frame.HdrpDeferredIblLayers;
            cb[10] = frame.HdrpCascadeShadowAtlasSize;
            cb[11] = frame.HdrpShadowAtlasSize;
            cb[12] = new(frame.HdrpDirectionalShadowTintLinear, frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f);
            cb[13] = new(0f, 0f, frame.HdrpDirectionalShadowPenumbraTint, 0f);
            cbUints[13 * 4 + 0] = unchecked((uint)(frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowIndex : -1));
            cbUints[13 * 4 + 1] = frame.HdrpDirectionalShadowActive ? frame.HdrpCascadeShadowCount : 0u;
            cbUints[13 * 4 + 3] = (uint)hdrpGen;
            var camHdrp = frame.SceneLighting?.Camera?.Hdrp;
            FillHdrpFogAndExtraResolveCb(cb, frame, skyOnlyPass: false,
                skySolidColor: camHdrp?.ClearColorMode == Scene3DHdrpClearColorMode.Color,
                skyBackgroundHdr: camHdrp?.BackgroundColorHdr ?? NumericsVector4.Zero);

            var mainInfo = frame.SceneLighting?.MainLightInfo;
            var dirCookieRef = mainInfo?.Hdrp?.CookieTextureRef is { IsValid: true } hCookieRef
                ? hCookieRef
                : (mainInfo?.CookieRef ?? Scene3DAssetRef.Empty);
            uint dirCookieMode = 0u;
            NumericsVector4 dirCookieRect = default;
            if (TryResolveHdrpCookieRect(dirCookieRef, out var resolvedDirCookieRect))
            {
                dirCookieRect = resolvedDirCookieRect;
                dirCookieMode = mainInfo?.Hdrp is { CookieMode: > 0 } hdCm ? (uint)hdCm.CookieMode : 2u;
            }

            uint filterTier = 0u;
            uint blockerSamples = 0u;
            uint filterSamples = 0u;
            float minPenumbraTexels = 0.5f;
            float angularDiameterDeg = mainInfo?.Hdrp?.AngularDiameter ?? Scene3DHdrpLight.DefaultAngularDiameter;
            if (frame.SceneLighting?.Environment?.ShaderVectors is { } shaderVecs)
            {
                if (shaderVecs.TryGetValue("_HdrpShadowFilterParams", out var hdrpFilter) && hdrpFilter.W > 0.5f)
                {
                    int dirQual = (int)MathF.Round(hdrpFilter.X);
                    filterTier = dirQual switch { 0 => 1u, 1 => 2u, >= 2 => 3u, _ => 2u };
                }
                if (shaderVecs.TryGetValue("_HdrpDirPcssParams", out var hdrpPcss))
                {
                    if (hdrpPcss.X > 0.5f) blockerSamples = (uint)Math.Clamp((int)MathF.Round(hdrpPcss.X), 1, 255);
                    if (hdrpPcss.Y > 0.5f) filterSamples = (uint)Math.Clamp((int)MathF.Round(hdrpPcss.Y), 1, 255);
                    if (hdrpPcss.Z >= 0f && float.IsFinite(hdrpPcss.Z)) minPenumbraTexels = hdrpPcss.Z;
                    if (hdrpPcss.W is >= 0f and <= 90f) angularDiameterDeg = hdrpPcss.W;
                }
            }
            if (filterTier == 0u)
            {
                if (mainInfo?.ShadowType == 1) filterTier = 1u;
                else if (frame.SceneLighting?.Environment?.ShadowSettings is { SoftShadows: false }) filterTier = 1u;
                else if (frame.SceneLighting?.Environment?.ShadowSettings is { SoftShadows: true, SoftShadowQuality: >= 3 }) filterTier = 3u;
                else filterTier = 2u;
            }
            if (filterTier == 3u)
            {
                if (blockerSamples == 0u) blockerSamples = 16u;
                if (filterSamples == 0u) filterSamples = 16u;
            }
            uint shadowFilterParams = (filterTier & 15u) | ((blockerSamples & 255u) << 4) | ((filterSamples & 255u) << 12);

            bool hasShadowMaskTex = frame.HdrpShadowMaskTarget.IsValid;
            bool hasLightmapMaskTex = frame.HdrpLightmapMaskTarget.IsValid;
            bool isDistanceShadowMask = frame.SceneLighting?.Environment?.ShadowSettings?.ShadowmaskMode == 1;
            bool isSubtractiveDedup = mainInfo?.IsSubtractive == true;
            int dirMaskCh = mainInfo != null ? ResolveHdrpShadowMaskChannel(mainInfo) : -1;
            uint shadowMaskFlags = 0u;
            if (hasShadowMaskTex) shadowMaskFlags |= 1u;
            if (isDistanceShadowMask) shadowMaskFlags |= 2u;
            if (isSubtractiveDedup) shadowMaskFlags |= 4u;
            if (dirMaskCh >= 0) shadowMaskFlags |= (uint)(dirMaskCh + 1) << 4;
            if (hasLightmapMaskTex) shadowMaskFlags |= 128u;

            float tanHalfAngular = MathF.Tan(angularDiameterDeg * (MathF.PI / 360f));
            var dirRight = mainInfo?.Hdrp?.RightLH ?? default;
            var dirUp = mainInfo?.Hdrp?.UpLH ?? default;
            float invCookieX = mainInfo is { CookieSize2D.X: > 1e-4f } ? 1f / mainInfo.CookieSize2D.X : 1f;
            float invCookieY = mainInfo is { CookieSize2D.Y: > 1e-4f } ? 1f / mainInfo.CookieSize2D.Y : 1f;
            var dirOriginRws = mainInfo != null
                && mainInfo.DirectionRH != default
                && mainInfo.DirectionOrPositionRH != mainInfo.DirectionRH
                ? UrpRenderPipelineProvider.ConvertPointRhToLh(mainInfo.DirectionOrPositionRH) - frame.Eye
                : -frame.Eye;

            cb[28] = dirCookieRect;
            cbUints[29 * 4 + 0] = dirCookieMode;
            cbUints[29 * 4 + 1] = shadowFilterParams;
            cbUints[29 * 4 + 2] = shadowMaskFlags;
            cbUints[29 * 4 + 3] = 0u;
            cb[30] = new(tanHalfAngular, 0f, 1f, minPenumbraTexels);
            cb[31] = new(dirRight, invCookieX);
            cb[32] = new(dirUp, invCookieY);
            cb[33] = new(dirOriginRws, 0f);

            if (!_hdrpResolveCb.IsValid)
                _hdrpResolveCb = _device.CreateBuffer<NumericsVector4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<NumericsVector4>(_hdrpResolveCb, cb);

            EnsureCubemapBakeResources();
            EnsureHdrpShadowBaseResources();
            if (!_hdrpDiffusionProfilesCb.IsValid)
                UpdateHdrpDiffusionProfiles(frame.SceneLighting?.Environment?.HdrpVolumes?.DiffusionProfiles, frame);
            if (!_hdrpLtcLutImage.IsValid)
                _hdrpLtcLutImage = GetOrUploadSharedTexture(HdrpLtcLut.Texture, "__hdrp_ltc_lut").Image;
            var fgd = GetHdrpFgdLut();

            var envCube = hasIbl ? frame.HdrpDeferredIblCube : EnsureHdrpBlackCube();
            var cascadeAtlas = frame.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                ? _hdrpCascadeShadowAtlas : _hdrpShadowDummyDepth;
            var punctualAtlas = frame.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                ? _hdrpPunctualShadowAtlas : _hdrpShadowDummyDepth;
            var cookieAtlas = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                ? _hdrpCookieAtlas : EnsureHdrpWhite2D();
            var probeCubes = frame.HdrpActiveProbeCount > 0 && _hdrpActiveProbeCubeArray.IsValid
                ? _hdrpActiveProbeCubeArray : EnsureHdrpBlackCubeArray();
            var aoTex = frame.HdrpSsaoReady && _hdrpAoTexture.IsValid
                ? _hdrpAoTexture : EnsureHdrpBlack2DArray();
            var expTex = _hdrpExposureTexture.IsValid
                ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();
            var shadowMaskTex = hasShadowMaskTex ? frame.HdrpShadowMaskTarget : EnsureHdrpWhite2D();
            var lightmapMaskTex = hasLightmapMaskTex ? frame.HdrpLightmapMaskTarget : EnsureHdrpBlack2D();
            var dirShadowBuffer = GetOrUpdateHdrpDirectionalShadowDataBuffer(HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14);

            ReadOnlySpan<GpuTextureHandle> inputs = [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, layers ? _hdrpLightLayerTarget : default];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured =
            [
                (6, tileWords == 0 ? default : _hdrpLightBuffer),
                (7, tileWords == 0 ? default : _hdrpTileBuffer),
                (11, dirShadowBuffer),
                (12, _hdrpShadowDatasBuffer),
                (16, _hdrpActiveProbesBuffer)
            ];
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
                [(8, envCube), (9, cascadeAtlas), (10, punctualAtlas), (13, _hdrpLtcLutImage), (14, fgd), (15, cookieAtlas), (17, probeCubes), (18, aoTex), (19, expTex), (20, shadowMaskTex), (21, lightmapMaskTex)];
            DrawDeferredResolve(frame, _hdrpResolvePipeline, _hdrpResolveCb, inputs,
                sampler: _cubemapLinearClampSampler,
                structuredInputs: structured,
                extraTextures: extraTextures,
                secondarySampler: _hdrpShadowComparisonSampler,
                secondaryConstants: _hdrpDiffusionProfilesCb);
        }

        private void DrawDeferredResolve(SceneFrameContext frame, GpuGraphicsPipelineHandle pipeline, GpuBufferHandle constants,
            ReadOnlySpan<GpuTextureHandle> inputs, GpuSamplerHandle sampler = default,
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredInputs = default,
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures = default,
            GpuSamplerHandle secondarySampler = default,
            GpuBufferHandle secondaryConstants = default)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frame.Width,
                ViewportHeight: frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, constants);
            if (secondaryConstants.IsValid)
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, secondaryConstants);
            for (int slot = 0; slot < inputs.Length; slot++)
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, inputs[slot]);
            foreach (var (slot, texture) in extraTextures)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, texture);
            }
            foreach (var (slot, buffer) in structuredInputs)
            {
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, slot, buffer);
            }
            if (sampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            if (secondarySampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, secondarySampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private static byte[] BuildSceneDeferredResolvePsDxbc()
        {
            // Pixel shader matching SceneRendererBuiltinShaders.FullscreenVs output (SV_Position + TEXCOORD0 float2):
            //   r1 = sample(t1, s0, v1.xy)          // GBuffer2 (normal; cleared to -2 sentinel)
            //   r3.x = lt(r1.x, -1.5)
            //   discard_nz r3.x                      // preserve skybox & forward opaques
            //   r0 = sample(t0, s0, v1.xy)          // GBuffer0 (albedo)
            //   r2 = sample(t2, s0, v1.xy)          // GBuffer3 (GI / emission)
            //   r3.x = dp3(r1.xyz, cb0[0].xyz)      // NdotL
            //   r3.x = max(r3.x, 0.0)
            //   r3.xyz = mad(cb0[1].xyz, r3.xxx, cb0[2].xyz) // MainLightColor * NdotL + Ambient
            //   o0.xyz = mad(r0.xyz, r3.xyz, r2.xyz)
            //   o0.w = mov(1.0)
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint neg1p5F = BitConverter.SingleToUInt32Bits(-1.5f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_constantbuffer cb0[3], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 3u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 4
                (2u << 24) | 104u, 4u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // lt r3.x, r1.x, l(-1.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 1u, (1u << 0) | (4u << 12), neg1p5F,
                // discard_nz r3.x
                (3u << 24) | (1u << 18) | 13u, EncodeSelect1(0, 0), 3u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
                // dp3 r3.x, r1.xyzx, cb0[0].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
                // max r3.x, r3.x, l(0.0)
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), zeroF,
                // mad r3.xyz, cb0[1].xyzx, r3.xxxx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
                (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;

            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private static readonly byte[] BuiltInDeferredResolvePsDxbcBytes = Convert.FromBase64String(
        "RFhCQ7gk/1kPRp2yp2er2XJ6AV4BAAAAdEQAAAUAAAA0AAAAEAcAAGgHAACcBwAA2EMAAFJERUbUBgAAAQAAAGQCAAAMAAAAPAAAAAAF//8AgQAAqgYAAFJE" +
        "MTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAvAEAAAMAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAADIAQAAAwAAAAAAAAAAAAAAAAAAAAEAAAABAAAA" +
        "AwAAANkBAAACAAAABQAAAAQAAAD/////AAAAAAEAAAANAAAA4gEAAAIAAAAFAAAABAAAAP////8BAAAAAQAAAA0AAADrAQAAAgAAAAUAAAAEAAAA/////wIA" +
        "AAABAAAADQAAAPQBAAACAAAABQAAAAQAAAD/////AwAAAAEAAAANAAAA/QEAAAIAAAAFAAAABAAAAP////8EAAAAAQAAAAEAAAAIAgAAAgAAAAUAAAAEAAAA" +
        "/////wUAAAABAAAADQAAABoCAAACAAAABQAAAAkAAAD/////BgAAAAEAAAANAAAAJAIAAAIAAAAFAAAABAAAAP////8HAAAAAQAAAA0AAAA4AgAAAgAAAAUA" +
        "AAAEAAAA/////wgAAAABAAAAAQAAAEsCAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAATGluZWFyQ2xhbXAAU2hhZG93Q21wU2FtcGxlcgBHQnVmZmVy" +
        "MABHQnVmZmVyMQBHQnVmZmVyMgBHQnVmZmVyMwBTY2VuZURlcHRoAFNjcmVlblNwYWNlU2hhZG93AFNwZWNDdWJlMABBZGRpdGlvbmFsTGlnaHRzVGV4AE1h" +
        "aW5MaWdodFNoYWRvd21hcABCdWlsdEluRGVmZXJyZWRSZXNvbHZlQ2IASwIAABEAAAB8AgAAYAIAAAAAAAAAAAAAJAUAAAAAAABAAAAAAgAAADwFAAAAAAAA" +
        "/////wAAAAD/////AAAAAGAFAABAAAAAEAAAAAIAAAB0BQAAAAAAAP////8AAAAA/////wAAAACYBQAAUAAAABAAAAACAAAAdAUAAAAAAAD/////AAAAAP//" +
        "//8AAAAApQUAAGAAAAAQAAAAAgAAAHQFAAAAAAAA/////wAAAAD/////AAAAALQFAABwAAAAEAAAAAIAAAB0BQAAAAAAAP////8AAAAA/////wAAAAC/BQAA" +
        "gAAAABAAAAACAAAAdAUAAAAAAAD/////AAAAAP////8AAAAAzgUAAJAAAAAQAAAAAgAAAHQFAAAAAAAA/////wAAAAD/////AAAAANwFAACgAAAAEAAAAAIA" +
        "AAB0BQAAAAAAAP////8AAAAA/////wAAAADmBQAAsAAAABAAAAACAAAAdAUAAAAAAAD/////AAAAAP////8AAAAA7wUAAMAAAAAQAAAAAgAAAHQFAAAAAAAA" +
        "/////wAAAAD/////AAAAAPYFAADQAAAAEAAAAAIAAAB0BQAAAAAAAP////8AAAAA/////wAAAAD9BQAA4AAAAAABAAACAAAAFAYAAAAAAAD/////AAAAAP//" +
        "//8AAAAAOAYAAOABAABAAAAAAgAAAEgGAAAAAAAA/////wAAAAD/////AAAAAGwGAAAgAgAAEAAAAAIAAAB0BQAAAAAAAP////8AAAAA/////wAAAAB5BgAA" +
        "MAIAABAAAAACAAAAdAUAAAAAAAD/////AAAAAP////8AAAAAiAYAAEACAAAQAAAAAgAAAHQFAAAAAAAA/////wAAAAD/////AAAAAJYGAABQAgAAEAAAAAIA" +
        "AAB0BQAAAAAAAP////8AAAAA/////wAAAABJbnZWaWV3UHJvagBmbG9hdDR4NACrq6sCAAMABAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADAFAABDYW1l" +
        "cmFQb3MAZmxvYXQ0AKurqwEAAwABAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAagUAAE1haW5MaWdodERpcgBNYWluTGlnaHRDb2xvcgBBbWJpZW50U2t5" +
        "AEFtYmllbnRFcXVhdG9yAEFtYmllbnRHcm91bmQARm9nUGFyYW1zAEZvZ0NvbG9yAEZsYWdzMABGbGFnczEAQ2FzY2FkZVdvcmxkVG9TaGFkb3cAq6sCAAMA" +
        "BAAEAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADAFAABTcGxpdFNwaGVyZXMAq6urAQADAAEABAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABqBQAAU3BsaXRT" +
        "cVJhZGlpAENhc2NhZGVCb3JkZXJzAENhc2NhZGVQYXJhbXMAU2hhZG93VGV4ZWxBbmRGbGFncwBNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVy" +
        "IDEwLjEAq6tJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAAAAAAAAAPAwAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09P" +
        "UkQAq6urT1NHTiwAAAABAAAACAAAACAAAAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRVg0PAAAUAAAAA0PAABqCAABNRgAABIAAAAAAIA/" +
        "AAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAAAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAAAAAAIA/WQgABEaOIAAAAAAAJgAAAFoAAAMAYBAAAAAAAFoI" +
        "AAMAYBAAAQAAAFgYAAQAcBAAAAAAAFVVAABYGAAEAHAQAAEAAABVVQAAWBgABABwEAACAAAAVVUAAFgYAAQAcBAAAwAAAFVVAABYGAAEAHAQAAQAAABVVQAA" +
        "WBgABABwEAAFAAAAVVUAAFgwAAQAcBAABgAAAFVVAABYGAAEAHAQAAcAAABVVQAAWBgABABwEAAIAAAAVVUAAGQgAAQyEBAAAAAAAAEAAABiEAADMhAQAAEA" +
        "AABlAAAD8iAQAAAAAABoAAACDgAAABsAAAUyABAAAAAAAEYQEAAAAAAANgAACMIAEAAAAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAtAACJwgAAgENVFQByABAA" +
        "AQAAAEYPEAAAAAAARn4QAAIAAAAxAAAHggAQAAEAAAAKABAAAQAAAAFAAAAAAMC/DQAEAzoAEAABAAAALQAAicIAAIBDVRUAggAQAAEAAABGDxAAAAAAAJZz" +
        "EAAEAAAAHQAABxIAEAACAAAAAUAAAL03hjU6ABAAAQAAAA0ABAMKABAAAgAAAC0AAInCAACAQ1UVAPIAEAACAAAARg8QAAAAAAA2eRAAAAAAAC0AAInCAACA" +
        "Q1UVAPIAEAADAAAARg8QAAAAAAA2eRAAAQAAAC0AAInCAACAQ1UVAHIAEAAEAAAARg8QAAAAAABGfhAAAwAAADEAAAsyABAABQAAAAJAAAAAAAA/AAAAPwAA" +
        "AAAAAAAAhoAgAAAAAAAMAAAANAAACuIAEAACAAAAVg4QAAIAAAACQAAAAAAAAAAAAAAAAAAAAAAAAB0AAApyABAABgAAAAJAAADmriU95q4lPeauJT0AAAAA" +
        "lgcQAAIAAAA4AAAKcgAQAAcAAACWBxAAAgAAAAJAAACRg549kYOePZGDnj0AAAAAAAAACnIAEAAIAAAAlgcQAAIAAAACQAAArkdhPa5HYT2uR2E9AAAAADgA" +
        "AApyABAACAAAAEYCEAAIAAAAAkAAAG+ncj9vp3I/b6dyPwAAAAAvAAAFcgAQAAgAAABGAhAACAAAADgAAApyABAACAAAAEYCEAAIAAAAAkAAAJqZGUCamRlA" +
        "mpkZQAAAAAAZAAAFcgAQAAgAAABGAhAACAAAADcAAAlyABAABgAAAEYCEAAGAAAARgIQAAcAAABGAhAACAAAADcAAAniABAAAgAAAAYAEAAFAAAABgkQAAYA" +
        "AABWDhAAAgAAADYgAAUSABAAAgAAAAoAEAACAAAANAAACuIAEAADAAAAVg4QAAMAAAACQAAAAAAAAAAAAAAAAAAAAAAAAB0AAApyABAABgAAAAJAAADmriU9" +
        "5q4lPeauJT0AAAAAlgcQAAMAAAA4AAAKcgAQAAcAAACWBxAAAwAAAAJAAACRg549kYOePZGDnj0AAAAAAAAACnIAEAAIAAAAlgcQAAMAAAACQAAArkdhPa5H" +
        "YT2uR2E9AAAAADgAAApyABAACAAAAEYCEAAIAAAAAkAAAG+ncj9vp3I/b6dyPwAAAAAvAAAFcgAQAAgAAABGAhAACAAAADgAAApyABAACAAAAEYCEAAIAAAA" +
        "AkAAAJqZGUCamRlAmpkZQAAAAAAZAAAFcgAQAAgAAABGAhAACAAAADcAAAlyABAABgAAAEYCEAAGAAAARgIQAAcAAABGAhAACAAAADcAAAniABAAAwAAAAYA" +
        "EAAFAAAABgkQAAYAAABWDhAAAwAAADYgAAUSABAAAwAAAAoAEAADAAAAMgAAD3IAEAABAAAARgIQAAEAAAACQAAAAAAAQAAAAEAAAABAAAAAAAJAAAAAAIC/" +
        "AACAvwAAgL8AAAAAEAAAB4IAEAAEAAAARgIQAAEAAABGAhAAAQAAADQAAAeCABAABAAAADoAEAAEAAAAAUAAAHfMKzJEAAAFggAQAAQAAAA6ABAABAAAADgA" +
        "AAdyABAAAQAAAEYCEAABAAAA9g8QAAQAAAA0AAAKcgAQAAYAAABGAhAABAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAAHQAACnIAEAAHAAAAAkAAAOauJT3mriU9" +
        "5q4lPQAAAABGAhAABgAAADgAAApyABAACAAAAEYCEAAGAAAAAkAAAJGDnj2Rg549kYOePQAAAAAAAAAKcgAQAAkAAABGAhAABgAAAAJAAACuR2E9rkdhPa5H" +
        "YT0AAAAAOAAACnIAEAAJAAAARgIQAAkAAAACQAAAb6dyP2+ncj9vp3I/AAAAAC8AAAVyABAACQAAAEYCEAAJAAAAOAAACnIAEAAJAAAARgIQAAkAAAACQAAA" +
        "mpkZQJqZGUCamRlAAAAAABkAAAVyABAACQAAAEYCEAAJAAAANwAACXIAEAAHAAAARgIQAAcAAABGAhAACAAAAEYCEAAJAAAANwAACdIAEAAFAAAABgAQAAUA" +
        "AAAGCRAABwAAAAYJEAAGAAAANAAACnIAEAAEAAAARgIQAAQAAAACQAAArMUnN6zFJzesxSc3AAAAAC8AAAVyABAABAAAAEYCEAAEAAAANAAAC3IAEAAEAAAA" +
        "RgIQgEEAAAAEAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAA3AAAJcgAQAAQAAABWBRAABQAAAIYDEAAFAAAARgIQAAQAAAAyAAAJggAQAAQAAAAKEBAAAQAAAAFA" +
        "AAAAAABAAUAAAAAAgL8yAAAKEgAQAAUAAAAaEBCAQQAAAAEAAAABQAAAAAAAQAFAAAAAAIA/OAAACPIAEAAFAAAABgAQAAUAAABGjiAAAAAAAAEAAAAyAAAK" +
        "8gAQAAUAAAD2DxAABAAAAEaOIAAAAAAAAAAAAEYOEAAFAAAAMgAACvIAEAAFAAAA9g8QAAEAAABGjiAAAAAAAAIAAABGDhAABQAAAAAAAAjyABAABQAAAEYO" +
        "EAAFAAAARo4gAAAAAAADAAAAMQAACIIAEAABAAAAAUAAAL03hjU6ABCAgQAAAAUAAAA3AAAJggAQAAEAAAA6ABAAAQAAADoAEAAFAAAAAUAAAAAAgD8OAAAH" +
        "cgAQAAUAAABGAhAABQAAAPYPEAABAAAAAAAACXIAEAAGAAAARgIQgEEAAAAFAAAARoIgAAAAAAAEAAAAEAAAB4IAEAABAAAARgIQAAYAAABGAhAABgAAAEsA" +
        "AAWCABAAAQAAADoAEAABAAAANAAAB4IAEAAEAAAAOgAQAAEAAAABQAAAvTeGNQ4AAAdyABAABgAAAEYCEAAGAAAA9g8QAAQAAAAAAAAIggAQAAQAAAAKABCA" +
        "QQAAAAMAAAABQAAAAACAPzgAAAeCABAABQAAADoAEAAEAAAAOgAQAAQAAAA0AAAHggAQAAUAAAA6ABAABQAAAAFAAABvEgM7OAAAB4IAEAAGAAAAOgAQAAUA" +
        "AAA6ABAABQAAAB0AAAcSABAABwAAABoAEAABAAAAAUAAAAAAAAAAAAAK4gAQAAcAAAAGiSAAAAAAAAcAAAAGiSCAQQAAAAAAAAAIAAAAMgAACuIAEAAHAAAA" +
        "VgUQAAEAAABWDhAABwAAAAaJIAAAAAAACAAAAAAAAApyABAACAAAAEaCIIBBAAAAAAAAAAgAAABGgiAAAAAAAAkAAAAyAAALcgAQAAgAAABWBRCAQQAAAAEA" +
        "AABGAhAACAAAAEaCIAAAAAAACAAAADcAAAlyABAABwAAAAYAEAAHAAAAlgcQAAcAAABGAhAACAAAADgAAAdyABAABwAAAJYHEAACAAAARgIQAAcAAAAxAAAI" +
        "ggAQAAcAAAABQAAAAAAAPzqAIAAAAAAACAAAAB8ABAM6ABAABwAAABAAAAiCABAABwAAAEYCEIBBAAAABgAAAEYCEAABAAAAAAAAB4IAEAAHAAAAOgAQAAcA" +
        "AAA6ABAABwAAADIAAAtyABAACAAAAEYCEAABAAAA9g8QgEEAAAAHAAAARgIQgEEAAAAGAAAAMgAACoIAEAAHAAAAOgAQgEEAAAAEAAAAAUAAADMzMz8BQAAA" +
        "mpnZPzgAAAeCABAABwAAADoAEAAEAAAAOgAQAAcAAAA0AAALMgAQAAkAAACWhSAAAAAAAA0AAAACQAAAAAAAAAAAAAAAAAAAAAAAADgAAAeCABAABwAAADoA" +
        "EAAHAAAACgAQAAkAAABIAACNggEAgENVFQDyABAACAAAAEYCEAAIAAAARn4QAAYAAAAAYBAAAAAAADoAEAAHAAAAMQAACIIAEAAHAAAAAUAAABe30Tg6gCAA" +
        "AAAAAA0AAAA0AAAK8gAQAAgAAAA2CRAACAAAAAJAAAAXt9E4AAAAAAAAAAAAAAAALwAABRIAEAAIAAAACgAQAAgAAAA4AAAIEgAQAAgAAAAKABAACAAAADqA" +
        "IAAAAAAADQAAABkAAAUSABAACAAAAAoAEAAIAAAAOAAABxIAEAAIAAAACgAQAAgAAAAaABAACQAAADcAAAmCABAABwAAADoAEAAHAAAACgAQAAgAAAAaABAA" +
        "CQAAABAAAAcSABAACAAAAEYCEAABAAAARgIQAAYAAAA0AAAIEgAQAAgAAAAKABCAgQAAAAgAAAABQAAAF7fRODQAAAcSABAACQAAADoAEAADAAAAKgAQAAMA" +
        "AAA0AAAHEgAQAAkAAAAaABAAAwAAAAoAEAAJAAAAAAAABxIAEAADAAAACgAQAAMAAAAKABAACQAAADMAAAcSABAAAwAAAAoAEAADAAAAAUAAAAAAgD8AAAAI" +
        "EgAQAAgAAAAKABCAQQAAAAgAAAABQAAAAACAPzgAAAcSABAACQAAAAoAEAAIAAAACgAQAAgAAAA4AAAHEgAQAAkAAAAKABAACQAAAAoAEAAJAAAAOAAABxIA" +
        "EAAIAAAACgAQAAgAAAAKABAACQAAAAAAAAhyABAACQAAAJYHEIBBAAAAAwAAAAYAEAADAAAAMgAACXIAEAAJAAAABgAQAAgAAABGAhAACQAAAJYHEAADAAAA" +
        "MgAACRIAEAADAAAAOgAQAAUAAAA6ABAABQAAAAFAAAAAAIA/DgAAChIAEAADAAAAAkAAAAAAgD8AAIA/AACAPwAAgD8KABAAAwAAADgAAAdyABAACQAAAEYC" +
        "EAAJAAAABgAQAAMAAAA4AAAHcgAQAAgAAACWBxAACAAAAEYCEAAJAAAAOAAAB3IAEAAIAAAA9g8QAAcAAABGAhAACAAAADgAAAdyABAACAAAAAYAEAACAAAA" +
        "RgIQAAgAAAASAAABNgAACHIAEAAIAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAVAAABEAAABxIAEAADAAAARgIQAAQAAABGAhAABAAAAB0AAAcSABAAAwAAAAFA" +
        "AAB3zCsyCgAQAAMAAAAyAAAJcgAQAAcAAABGAhAABwAAAAYAEAACAAAARgIQAAgAAAAAAAAHcgAQAAcAAABGAhAABAAAAEYCEAAHAAAAAAAAB3IAEAAEAAAA" +
        "RgIQAAQAAABGAhAACAAAADcAAAlyABAABAAAAAYAEAADAAAARgIQAAcAAABGAhAABAAAADEAAAgSABAAAgAAADqAIAAAAAAAJQAAAAFAAAAAAAA/EAAACRIA" +
        "EAADAAAARoIgAAAAAAAGAAAARoIgAAAAAAAGAAAAMQAABxIAEAADAAAAAUAAAHfMKzIKABAAAwAAAAEAAAcSABAAAgAAAAoAEAACAAAACgAQAAMAAAAfAAQD" +
        "CgAQAAIAAAAxAAAIEgAQAAIAAAABQAAAAADAPwqAIAAAAAAAJAAAADEAAAgSABAAAwAAAAFAAAAXt9E4OoAgAAAAAAAGAAAAAQAABxIAEAACAAAACgAQAAIA" +
        "AAAKABAAAwAAAB8ABAMKABAAAgAAABsAAAYSABAAAgAAAAqAIAAAAAAAJAAAACUAAAcSABAAAgAAAAoAEAACAAAAAUAAAAQAAAAiAAAK8gAQAAcAAAACQAAA" +
        "AAAAAAEAAAACAAAAAwAAAAYAEAACAAAAAAAACXIAEAAIAAAARgIQAAUAAABGgiCAQQAAAAAAAAAeAAAAEAAABxIAEAADAAAARgIQAAgAAABGAhAACAAAADEA" +
        "AAvyABAACAAAAAJAAAC9N4Y1vTeGNb03hjW9N4Y1Ro4gAAAAAAAiAAAAHQAACBIAEAAJAAAACoAgAAAAAAAiAAAACgAQAAMAAAABAAAHEgAQAAgAAAAKABAA" +
        "CAAAAAoAEAAJAAAAOwAABRIAEAAJAAAACgAQAAgAAAAOAAAIEgAQAAMAAAAKABAAAwAAAAqAIAAAAAAAIgAAAAEAAAciABAACQAAAAoAEAADAAAACgAQAAgA" +
        "AAA3AAAMMgAQAAkAAAAGABAABwAAAEYAEAAJAAAAAkAAAP////8AAAAAAAAAAAAAAAAiAAAHEgAQAAMAAAAKABAACQAAAAFAAAAAAAAAAQAABxIAEAADAAAA" +
        "CgAQAAMAAAAaABAABwAAAAAAAAlyABAACgAAAEYCEAAFAAAARoIggEEAAAAAAAAAHwAAABAAAAcSABAABwAAAEYCEAAKAAAARgIQAAoAAAAdAAAIIgAQAAcA" +
        "AAAagCAAAAAAACIAAAAKABAABwAAAAEAAAciABAABwAAABoAEAAHAAAAGgAQAAgAAAAOAAAIIgAQAAoAAAAKABAABwAAABqAIAAAAAAAIgAAADYAAAhSABAA" +
        "CgAAAAJAAAABAAAAAAAAAAIAAAAAAAAANwAACTIAEAAHAAAAVgUQAAcAAABGABAACgAAAEYAEAAJAAAANwAACTIAEAAHAAAABgAQAAMAAABGABAABwAAAEYA" +
        "EAAJAAAAIgAABxIAEAADAAAACgAQAAcAAAABQAAAAAAAAAEAAAcSABAAAwAAAAoAEAADAAAAKgAQAAcAAAAAAAAJcgAQAAkAAABGAhAABQAAAEaCIIBBAAAA" +
        "AAAAACAAAAAQAAAHQgAQAAcAAABGAhAACQAAAEYCEAAJAAAAHQAACBIAEAAIAAAAKoAgAAAAAAAiAAAAKgAQAAcAAAABAAAHEgAQAAgAAAAKABAACAAAACoA" +
        "EAAIAAAADgAACIIAEAAKAAAAKgAQAAcAAAAqgCAAAAAAACIAAAA3AAAJMgAQAAgAAAAGABAACAAAAOYKEAAKAAAARgAQAAcAAAA3AAAJMgAQAAcAAAAGABAA" +
        "AwAAAEYAEAAIAAAARgAQAAcAAAAiAAAHEgAQAAMAAAAKABAABwAAAAFAAAAAAAAAAQAABxIAEAADAAAACgAQAAMAAAA6ABAABwAAAAAAAAlyABAACAAAAEYC" +
        "EAAFAAAARoIggEEAAAAAAAAAIQAAABAAAAdCABAABwAAAEYCEAAIAAAARgIQAAgAAAAdAAAIggAQAAcAAAA6gCAAAAAAACIAAAAqABAABwAAAAEAAAeCABAA" +
        "BwAAADoAEAAHAAAAOgAQAAgAAAAOAAAIIgAQAAgAAAAqABAABwAAADqAIAAAAAAAIgAAADYAAAUSABAACAAAAAFAAAADAAAANwAACcIAEAAHAAAA9g8QAAcA" +
        "AAAGBBAACAAAAAYEEAAHAAAANwAACTIAEAAHAAAABgAQAAMAAADmChAABwAAAEYAEAAHAAAAIQAABxIAEAADAAAACgAQAAcAAAABQAAAAAAAAB8ABAMKABAA" +
        "AwAAAAAAAAlyABAACAAAAEYCEAAFAAAARoIggEEAAAAAAAAABAAAABAAAAcSABAAAwAAAEYCEAAIAAAARgIQAAgAAAAyIAALEgAQAAMAAAAKABAAAwAAACqA" +
        "IAAAAAAAJAAAADqAIAAAAAAAJAAAADEAAAhCABAABwAAAAFAAAAAAAA/GoAgAAAAAAAkAAAAKQAAB4IAEAAHAAAACgAQAAcAAAABQAAAAgAAADgAAAryABAA" +
        "CAAAAFYFEAAFAAAARo4gBgAAAAAPAAAAOgAQAAcAAAAyAAAM8gAQAAgAAAAGABAABQAAAEaOIAYAAAAADgAAADoAEAAHAAAARg4QAAgAAAAyAAAM8gAQAAgA" +
        "AACmChAABQAAAEaOIAYAAAAAEAAAADoAEAAHAAAARg4QAAgAAAAAAAAK8gAQAAgAAABGDhAACAAAAEaOIAYAAAAAEQAAADoAEAAHAAAANAAACIIAEAAIAAAA" +
        "OgAQgIEAAAAIAAAAAUAAAL03hjUOAAAHcgAQAAgAAABGAhAACAAAAPYPEAAIAAAAMQAACjIAEAAJAAAARgAQAAgAAAACQAAAAAAAAAAAAAAAAAAAAAAAADEA" +
        "AArCABAACQAAAAJAAAAAAAAAAAAAAAAAgD8AAIA/BgQQAAgAAAA8AAAHggAQAAgAAAAqABAACQAAAAoAEAAJAAAAPAAAB4IAEAAIAAAAGgAQAAkAAAA6ABAA" +
        "CAAAADwAAAeCABAACAAAADoAEAAJAAAAOgAQAAgAAAAdAAAHEgAQAAkAAAABQAAAAAAAACoAEAAIAAAAPAAAB4IAEAAIAAAAOgAQAAgAAAAKABAACQAAAB0A" +
        "AAcSABAACQAAACoAEAAIAAAAAUAAAAAAgD88AAAHggAQAAgAAAA6ABAACAAAAAoAEAAJAAAAHwAAAzoAEAAIAAAAHwAAAyoAEAAHAAAARwAAjcIAAIBDVRUA" +
        "ggAQAAgAAABGABAACAAAAAZwEAAIAAAAAGAQAAEAAAAqABAACAAAABIAAAE2AAAFggAQAAgAAAABQAAAAACAPxUAAAEfAAQDKgAQAAcAAAA2AAAHsgAQAAkA" +
        "AABGhCCAQQAAAAAAAAAlAAAAAAAABzIAEAAJAAAARgAQAAgAAABGABAACQAAAEcAAI3CAACAQ1UVABIAEAAJAAAARgAQAAkAAAAGcBAACAAAAABgEAABAAAA" +
        "KgAQAAgAAAA2AAAFQgAQAAkAAAABQAAAAAAAAAAAAAdiABAACQAAAAYBEAAIAAAApgsQAAkAAABHAACNwgAAgENVFQAiABAACQAAAJYFEAAJAAAABnAQAAgA" +
        "AAAAYBAAAQAAACoAEAAIAAAAMgAACRIAEAAJAAAAGgAQAAkAAAABQAAAAAAAQAoAEAAJAAAAMgAADfIAEAAKAAAARoQgAAAAAAAlAAAAAkAAAAAAgD8AAIC/" +
        "AACAvwAAgD9GBBAACAAAAEcAAI3CAACAQ1UVACIAEAAJAAAARgAQAAoAAAAGcBAACAAAAABgEAABAAAAKgAQAAgAAAAAAAAHEgAQAAkAAAAaABAACQAAAAoA" +
        "EAAJAAAANgAABxIAEAALAAAACoAggEEAAAAAAAAAJQAAADYAAAiiABAACwAAAAJAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB2IAEAAJAAAABgEQAAgAAAAGARAA" +
        "CwAAAEcAAI3CAACAQ1UVACIAEAAJAAAAlgUQAAkAAAAGcBAACAAAAABgEAABAAAAKgAQAAgAAAAyAAAJEgAQAAkAAAAaABAACQAAAAFAAAAAAABACgAQAAkA" +
        "AABHAACNwgAAgENVFQAiABAACQAAAEYAEAAIAAAABnAQAAgAAAAAYBAAAQAAACoAEAAIAAAAMgAACRIAEAAJAAAAGgAQAAkAAAABQAAAAACAQAoAEAAJAAAA" +
        "NgAABkIAEAALAAAACoAgAAAAAAAlAAAAAAAAB2IAEAAJAAAABgEQAAgAAACmCxAACwAAAEcAAI3CAACAQ1UVACIAEAAJAAAAlgUQAAkAAAAGcBAACAAAAABg" +
        "EAABAAAAKgAQAAgAAAAyAAAJEgAQAAkAAAAaABAACQAAAAFAAAAAAABACgAQAAkAAABHAACNwgAAgENVFQAiABAACQAAAOYKEAAKAAAABnAQAAgAAAAAYBAA" +
        "AQAAACoAEAAIAAAAAAAABxIAEAAJAAAAGgAQAAkAAAAKABAACQAAADYAAAUSABAACgAAAAFAAAAAAAAANgAABiIAEAAKAAAAGoAgAAAAAAAlAAAAAAAAB2IA" +
        "EAAJAAAABgEQAAgAAAAGARAACgAAAEcAAI3CAACAQ1UVACIAEAAJAAAAlgUQAAkAAAAGcBAACAAAAABgEAABAAAAKgAQAAgAAAAyAAAJEgAQAAkAAAAaABAA" +
        "CQAAAAFAAAAAAABACgAQAAkAAAAAAAAIMgAQAAgAAABGABAACAAAAEaAIAAAAAAAJQAAAEcAAI3CAACAQ1UVABIAEAAIAAAARgAQAAgAAAAGcBAACAAAAABg" +
        "EAABAAAAKgAQAAgAAAAAAAAHEgAQAAgAAAAKABAACAAAAAoAEAAJAAAAOAAAB4IAEAAIAAAACgAQAAgAAAABQAAAAACAPRUAAAESAAABNgAABYIAEAAIAAAA" +
        "AUAAAAAAgD8VAAABEQAACRIAEAAIAAAARo4gAAAAAAAjAAAARp6QAAoAEAAHAAAAMQAAByIAEAAIAAAAAUAAABe30TgKABAACAAAAB4AAAcSABAABwAAAAoA" +
        "EAAHAAAAAUAAAAEAAAAiAAAHEgAQAAIAAAAKABAABwAAAAoAEAACAAAAAQAABxIAEAACAAAACgAQAAIAAAAaABAACAAAAB8ABAMKABAAAgAAAAAAAAgSABAA" +
        "AgAAAAoAEIBBAAAACAAAAAFAAAAAAIA/AAAACBIAEAACAAAACgAQgEEAAAACAAAAGgAQAAcAAAAOIAAHEgAQAAIAAAAKABAAAgAAAAoAEAAIAAAAMQAABxIA" +
        "EAAHAAAAAUAAAAAAAAAKABAAAgAAAB8ABAMKABAABwAAAB4AAAcSABAABwAAADoAEAAHAAAAAUAAAAQAAAA4AAAK8gAQAAkAAABWBRAABQAAAEaOIAYAAAAA" +
        "DwAAAAoAEAAHAAAAMgAADPIAEAAJAAAABgAQAAUAAABGjiAGAAAAAA4AAAAKABAABwAAAEYOEAAJAAAAMgAADPIAEAAJAAAApgoQAAUAAABGjiAGAAAAABAA" +
        "AAAKABAABwAAAEYOEAAJAAAAAAAACvIAEAAJAAAARg4QAAkAAABGjiAGAAAAABEAAAAKABAABwAAADQAAAgSABAABwAAADoAEICBAAAACQAAAAFAAAC9N4Y1" +
        "DgAAB7IAEAAHAAAARggQAAkAAAAGABAABwAAADEAAAoyABAACAAAAEYAEAAHAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAxAAAKMgAQAAkAAAACQAAAAACAPwAA" +
        "gD8AAAAAAAAAAEYAEAAHAAAAPAAABxIAEAAIAAAACgAQAAgAAAAKABAACQAAADwAAAcSABAACAAAABoAEAAIAAAACgAQAAgAAAA8AAAHEgAQAAgAAAAaABAA" +
        "CQAAAAoAEAAIAAAAHQAAByIAEAAIAAAAAUAAAAAAAAA6ABAABwAAADwAAAcSABAACAAAABoAEAAIAAAACgAQAAgAAAAdAAAHIgAQAAgAAAA6ABAABwAAAAFA" +
        "AAAAAIA/PAAABxIAEAAIAAAAGgAQAAgAAAAKABAACAAAAB8AAAMKABAACAAAAB8AAAMqABAABwAAAEcAAI3CAACAQ1UVABIAEAAIAAAARgAQAAcAAAAGcBAA" +
        "CAAAAABgEAABAAAAOgAQAAcAAAASAAABNgAABRIAEAAIAAAAAUAAAAAAgD8VAAABHwAEAyoAEAAHAAAANgAAB7IAEAAJAAAARoQggEEAAAAAAAAAJQAAAAAA" +
        "AAdiABAACAAAAAYBEAAHAAAABgEQAAkAAABHAACNwgAAgENVFQBCABAABwAAAJYFEAAIAAAABnAQAAgAAAAAYBAAAQAAADoAEAAHAAAANgAABUIAEAAJAAAA" +
        "AUAAAAAAAAAAAAAHYgAQAAgAAAAGARAABwAAAKYLEAAJAAAARwAAjcIAAIBDVRUAIgAQAAgAAACWBRAACAAAAAZwEAAIAAAAAGAQAAEAAAA6ABAABwAAADIA" +
        "AAlCABAABwAAABoAEAAIAAAAAUAAAAAAAEAqABAABwAAADIAAA3yABAACQAAAEaEIAAAAAAAJQAAAAJAAAAAAIA/AACAvwAAgL8AAIA/RgQQAAcAAABHAACN" +
        "wgAAgENVFQAiABAACAAAAEYAEAAJAAAABnAQAAgAAAAAYBAAAQAAADoAEAAHAAAAAAAAB0IAEAAHAAAAKgAQAAcAAAAaABAACAAAADYAAAcSABAACgAAAAqA" +
        "IIBBAAAAAAAAACUAAAA2AAAIogAQAAoAAAACQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAdiABAACAAAAAYBEAAHAAAABgEQAAoAAABHAACNwgAAgENVFQAiABAA" +
        "CAAAAJYFEAAIAAAABnAQAAgAAAAAYBAAAQAAADoAEAAHAAAAMgAACUIAEAAHAAAAGgAQAAgAAAABQAAAAAAAQCoAEAAHAAAARwAAjcIAAIBDVRUAIgAQAAgA" +
        "AABGABAABwAAAAZwEAAIAAAAAGAQAAEAAAA6ABAABwAAADIAAAlCABAABwAAABoAEAAIAAAAAUAAAAAAgEAqABAABwAAADYAAAZCABAACgAAAAqAIAAAAAAA" +
        "JQAAAAAAAAdiABAACAAAAAYBEAAHAAAApgsQAAoAAABHAACNwgAAgENVFQAiABAACAAAAJYFEAAIAAAABnAQAAgAAAAAYBAAAQAAADoAEAAHAAAAMgAACUIA" +
        "EAAHAAAAGgAQAAgAAAABQAAAAAAAQCoAEAAHAAAARwAAjcIAAIBDVRUAIgAQAAgAAADmChAACQAAAAZwEAAIAAAAAGAQAAEAAAA6ABAABwAAAAAAAAdCABAA" +
        "BwAAACoAEAAHAAAAGgAQAAgAAAA2AAAFEgAQAAkAAAABQAAAAAAAADYAAAYiABAACQAAABqAIAAAAAAAJQAAAAAAAAdiABAACAAAAAYBEAAHAAAABgEQAAkA" +
        "AABHAACNwgAAgENVFQAiABAACAAAAJYFEAAIAAAABnAQAAgAAAAAYBAAAQAAADoAEAAHAAAAMgAACUIAEAAHAAAAGgAQAAgAAAABQAAAAAAAQCoAEAAHAAAA" +
        "AAAACDIAEAAHAAAARgAQAAcAAABGgCAAAAAAACUAAABHAACNwgAAgENVFQASABAABwAAAEYAEAAHAAAABnAQAAgAAAAAYBAAAQAAADoAEAAHAAAAAAAABxIA" +
        "EAAHAAAACgAQAAcAAAAqABAABwAAADgAAAcSABAACAAAAAoAEAAHAAAAAUAAAAAAgD0VAAABEgAAATYAAAUSABAACAAAAAFAAAAAAIA/FQAAAQAAAAgSABAA" +
        "BwAAADoAEIBBAAAACAAAAAoAEAAIAAAAMgAACYIAEAAIAAAACgAQAAIAAAAKABAABwAAADoAEAAIAAAAFQAAARUAAAESAAABNgAABRIAEAADAAAAAUAAAAAA" +
        "gD82AAAFggAQAAgAAAABQAAAAACAPxUAAAE2IAAGEgAQAAIAAAA6gCAAAAAAAAYAAAAAAAAHEgAQAAcAAAA6ABAACAAAAAFAAAAAAIC/MgAACRIAEAACAAAA" +
        "CgAQAAIAAAAKABAABwAAAAFAAAAAAIA/AAAACBIAEAAHAAAACgAQgEEAAAACAAAAAUAAAAAAgD8yAAAJEgAQAAIAAAAKABAAAwAAAAoAEAAHAAAACgAQAAIA" +
        "AAASAAABMQAACBIAEAADAAAAAUAAAAAAAD86gCAAAAAAAAcAAAAfAAQDCgAQAAMAAAAtAACJwgAAgENVFQASABAAAgAAAEYOEAAAAAAARn4QAAUAAAASAAAB" +
        "NgAABRIAEAACAAAAAUAAAAAAgD8VAAABFQAAARAAAAkSABAAAAAAAEaCIAAAAAAABQAAAEaCIAAAAAAABQAAADQAAAcSABAAAAAAAAoAEAAAAAAAAUAAAHfM" +
        "KzJEAAAFEgAQAAAAAAAKABAAAAAAADgAAAjiABAAAAAAAAYAEAAAAAAABokgAAAAAAAFAAAAMQAACBIAEAADAAAAAUAAAAAAAD8qgCAAAAAAACUAAAA3AAAM" +
        "cgAQAAcAAAAGABAAAwAAAAJAAAAAAAAAAAAAAAAAAAAAAAAAlgcQAAIAAAAQIAAHEgAQAAMAAABGAhAAAQAAAJYHEAAAAAAAMQAAB4IAEAAHAAAAAUAAAL03" +
        "hjUKABAAAwAAABAAAAcSABAACAAAAEYCEAABAAAARgIQAAYAAAA0AAAIEgAQAAgAAAAKABCAgQAAAAgAAAABQAAAF7fRODIAAAriABAACAAAAAaJIAAAAAAA" +
        "BQAAAAYAEAAAAAAABgkQAAYAAAAQAAAHEgAQAAAAAACWBxAACAAAAJYHEAAIAAAANAAABxIAEAAAAAAACgAQAAAAAAABQAAArMUnN0QAAAUSABAAAAAAAAoA" +
        "EAAAAAAAOAAAB+IAEAAIAAAABgAQAAAAAABWDhAACAAAABAgAAcSABAAAAAAAEYCEAABAAAAlgcQAAgAAAAQIAAHIgAQAAAAAACWBxAAAAAAAJYHEAAIAAAA" +
        "MgAACkIAEAAAAAAACgAQAAAAAAA6ABAABgAAAAoAEIBBAAAAAAAAADIAAAkSABAAAAAAAAoAEAAAAAAAKgAQAAAAAAABQAAAAACAPzIAAAkSABAAAAAAAAoA" +
        "EAAAAAAACgAQAAAAAAABQAAAlb/WMw4AAAcSABAAAAAAADoAEAAGAAAACgAQAAAAAAAPAAAHQgAQAAAAAAAGABAACAAAAAYAEAADAAAAAAAACIIAEAAAAAAA" +
        "OgAQgEEAAAAFAAAAAUAAAAAAgD8AAAAHIgAQAAgAAAAKABAAAwAAAAoAEAAIAAAAOAAAByIAEAAIAAAAOgAQAAUAAAAaABAACAAAADIAAAlCABAAAAAAACoA" +
        "EAAAAAAAOgAQAAAAAAAaABAACAAAAAAAAAdCABAAAAAAACoAEAAAAAAAAUAAAKzFJzcOAAAHQgAQAAAAAAABQAAAAAAAPyoAEAAAAAAAAAAACIIAEAAAAAAA" +
        "GgAQgEEAAAAAAAAAAUAAAAAAgD84AAAHIgAQAAgAAAA6ABAAAAAAADoAEAAAAAAAOAAAByIAEAAIAAAAGgAQAAgAAAAaABAACAAAADgAAAeCABAAAAAAADoA" +
        "EAAAAAAAGgAQAAgAAAAAAAAL4gAQAAgAAABWDhCAQQAAAAMAAAACQAAAAAAAAAAAgD8AAIA/AACAPzIAAAniABAACAAAAPYPEAAAAAAAVg4QAAgAAABWDhAA" +
        "AwAAADgAAAciABAAAAAAABoAEAAAAAAAGgAQAAAAAAAPAAAHIgAQAAAAAABWBRAAAAAAAPYPEAAEAAAAAAAAByIAEAAAAAAAGgAQAAAAAAABQAAAAAAAvwAA" +
        "AAiCABAAAAAAAAoAEIBBAAAAAwAAAAFAAAAAAIA/OAAABxIAEAAJAAAAOgAQAAAAAAA6ABAAAAAAADgAAAcSABAACQAAAAoAEAAJAAAACgAQAAkAAAA4AAAH" +
        "ggAQAAAAAAA6ABAAAAAAAAoAEAAJAAAAMgAACYIAEAAAAAAAGgAQAAAAAAA6ABAAAAAAAAFAAAAAAIA/AAAACBIAEAAIAAAACgAQgEEAAAAIAAAAAUAAAAAA" +
        "gD84AAAHEgAQAAkAAAAKABAACAAAAAoAEAAIAAAAOAAABxIAEAAJAAAACgAQAAkAAAAKABAACQAAADgAAAcSABAACAAAAAoAEAAIAAAACgAQAAkAAAAyAAAJ" +
        "IgAQAAAAAAAaABAAAAAAAAoAEAAIAAAAAUAAAAAAgD84AAAHMgAQAAAAAABmChAAAAAAAMYAEAAAAAAAOAAAB9IAEAAAAAAABgAQAAAAAABWDhAACAAAADIA" +
        "AAlyABAAAAAAAEYCEAAHAAAAVgUQAAAAAACGAxAAAAAAADgAAAdyABAAAAAAAAYAEAADAAAARgIQAAAAAAABAAAHcgAQAAAAAABGAhAAAAAAAPYPEAAHAAAA" +
        "OAAACHIAEAAHAAAABgAQAAIAAABGgiAAAAAAAAYAAAAyAAAJcgAQAAQAAABGAhAAAAAAAEYCEAAHAAAARgIQAAQAAAAVAAABGwAABhIAEAAAAAAACoAgAAAA" +
        "AAANAAAAEAAAByIAEAAAAAAARgIQAAEAAABGAhAABgAAADQAAAgiABAAAAAAABoAEICBAAAAAAAAAAFAAAAXt9E4AAAACEIAEAAAAAAAOgAQgEEAAAAFAAAA" +
        "AUAAAAAAgD8AAAALcgAQAAcAAACWBxCAQQAAAAMAAAACQAAAAACAPwAAgD8AAIA/AAAAAAAAAAeCABAAAAAAADoAEAAEAAAAOgAQAAQAAAAAAAAIEgAQAAIA" +
        "AAAaABCAQQAAAAAAAAABQAAAAACAPzgAAAcSABAAAwAAAAoAEAACAAAACgAQAAIAAAA4AAAHEgAQAAMAAAAKABAAAwAAAAoAEAADAAAAOAAABxIAEAACAAAA" +
        "CgAQAAIAAAAKABAAAwAAADYAAAWCABAACAAAAAFAAAAAAAAANgAABXIAEAAJAAAARgIQAAQAAAA2AAAFEgAQAAMAAAABQAAAAAAAADAAAAEhAAAHggAQAAQA" +
        "AAAKABAAAwAAAAoAEAAAAAAAAwAEAzoAEAAEAAAAVQAAB0IAEAAIAAAACgAQAAMAAAABQAAACAAAAIwAABQyABAACAAAAAJAAAAIAAAACAAAAAAAAAAAAAAA" +
        "AkAAAAIAAAACAAAAAAAAAAAAAAAGABAAAwAAAAJAAAAAAAAAAgAAAAAAAAAAAAAALQAAicIAAIBDVRUA8gAQAAoAAACGDxAACAAAAEZ+EAAHAAAALQAAicIA" +
        "AIBDVRUAcgAQAAsAAACWDxAACAAAAIZ3EAAHAAAAMQAAB4IAEAAEAAAAAUAAAAAAAD86ABAACgAAAB8ABAM6ABAABAAAAAAAAAhyABAADAAAAEYCEIBBAAAA" +
        "BQAAAEYCEAAKAAAAEAAAB4IAEAAEAAAARgIQAAwAAABGAhAADAAAADQAAAeCABAABAAAADoAEAAEAAAAAUAAAKzFJzdEAAAFggAQAAcAAAA6ABAABAAAADgA" +
        "AAdyABAADAAAAPYPEAAHAAAARgIQAAwAAAA4AAAHggAQAAQAAAAKABAACwAAADoAEAAEAAAAHQAAB4IAEAAHAAAAOgAQAAQAAAABQAAAAACAPx8ABAM6ABAA" +
        "BwAAAB4AAAeCABAABwAAAAoAEAADAAAAAUAAAAEAAAA2AAAFEgAQAAMAAAA6ABAABwAAAAcAAAEVAAABMgAACYIAEAAHAAAAOgAQAAQAAAABQAAAAADIQQFA" +
        "AAAAAIA/DgAACoIAEAAHAAAAAkAAAAAAgD8AAIA/AACAPwAAgD86ABAABwAAADIAAAqCABAABAAAADoAEIBBAAAABAAAADoAEAAEAAAAAUAAAAAAgD80AAAH" +
        "ggAQAAQAAAA6ABAABAAAAAFAAAAAAAAAOAAAB4IAEAAEAAAAOgAQAAQAAAA6ABAABwAAABIAAAEQAAAHggAQAAcAAABGAhAACgAAAEYCEAAKAAAANAAAB4IA" +
        "EAAHAAAAOgAQAAcAAAABQAAAd8wrMkQAAAWCABAABwAAADoAEAAHAAAAOAAAB3IAEAAMAAAA9g8QAAcAAABGAhAACgAAADYAAAWCABAABAAAAAFAAAAAAIA/" +
        "FQAAAR4AAAciABAACgAAAAoAEAAIAAAAAUAAAAMAAAA2AAAFwgAQAAoAAACmDhAACAAAAC0AAInCAACAQ1UVAPIAEAANAAAAlg8QAAoAAABGfhAABwAAADEA" +
        "AAeCABAABwAAAAFAAAAAAAA/OgAQAA0AAAAQAAAHIgAQAAgAAABGAhAADQAAAEYCEAAMAAAAMiAACSIAEAAIAAAAGgAQAAgAAAAaABAACwAAACoAEAALAAAA" +
        "OAAAByIAEAAIAAAAGgAQAAgAAAAaABAACAAAADgAAAciABAACAAAADoAEAAEAAAAGgAQAAgAAAA3AAAJggAQAAQAAAA6ABAABwAAABoAEAAIAAAAOgAQAAQA" +
        "AAAdAAAHggAQAAcAAAABQAAAvTeGNToAEAAEAAAAHwAEAzoAEAAHAAAAHgAAB4IAEAAHAAAACgAQAAMAAAABQAAAAQAAADYAAAUSABAAAwAAADoAEAAHAAAA" +
        "BwAAARUAAAEeAAAHEgAQAAoAAAAKABAACAAAAAFAAAABAAAALQAAicIAAIBDVRUAcgAQAAgAAACGDxAACgAAAEZ+EAAHAAAAECAAB4IAEAAHAAAARgIQAAEA" +
        "AABGAhAADAAAADEAAAeCABAACQAAAAFAAAC9N4Y1OgAQAAcAAAAAAAAHcgAQAAoAAABGAhAABgAAAEYCEAAMAAAAEAAAB4IAEAAKAAAARgIQAAoAAABGAhAA" +
        "CgAAADQAAAeCABAACgAAADoAEAAKAAAAAUAAAKzFJzdEAAAFggAQAAoAAAA6ABAACgAAADgAAAdyABAACgAAAPYPEAAKAAAARgIQAAoAAAAQIAAHggAQAAoA" +
        "AABGAhAAAQAAAEYCEAAKAAAAECAABxIAEAAKAAAARgIQAAwAAABGAhAACgAAADIAAAoiABAACgAAADoAEAAKAAAAOgAQAAYAAAA6ABCAQQAAAAoAAAAyAAAJ" +
        "IgAQAAoAAAA6ABAACgAAABoAEAAKAAAAAUAAAAAAgD8yAAAJIgAQAAoAAAAaABAACgAAABoAEAAKAAAAAUAAAJW/1jMOAAAHIgAQAAoAAAA6ABAABgAAABoA" +
        "EAAKAAAAOAAAB0IAEAAKAAAAGgAQAAAAAAA6ABAABwAAAA8AAAdCABAACgAAAKYKEAAKAAAApgoQAAAAAAAAAAAHggAQAAoAAAAaABAAAAAAADoAEAAHAAAA" +
        "MgAACUIAEAAKAAAAOgAQAAUAAAA6ABAACgAAACoAEAAKAAAAAAAAB0IAEAAKAAAAKgAQAAoAAAABQAAArMUnNw4AAAdCABAACgAAAAFAAAAAAAA/KgAQAAoA" +
        "AAAAAAAIggAQAAoAAAAKABCAQQAAAAoAAAABQAAAAACAPzgAAAcSABAACwAAADoAEAAKAAAAOgAQAAoAAAA4AAAHEgAQAAsAAAAKABAACwAAAAoAEAALAAAA" +
        "OAAAB4IAEAAKAAAAOgAQAAoAAAAKABAACwAAADIAAAlyABAACwAAAPYPEAAKAAAARgIQAAcAAACWBxAAAwAAADgAAAcSABAACgAAAAoAEAAKAAAACgAQAAoA" +
        "AAAyAAAJEgAQAAoAAAAKABAACgAAADoAEAAAAAAAAUAAAAAAAL8AAAAIggAQAAoAAAA6ABCAQQAAAAcAAAABQAAAAACAPzgAAAeCABAACwAAADoAEAAKAAAA" +
        "OgAQAAoAAAA4AAAHggAQAAsAAAA6ABAACwAAADoAEAALAAAAOAAAB4IAEAAKAAAAOgAQAAoAAAA6ABAACwAAADIAAAmCABAACgAAAAoAEAAKAAAAOgAQAAoA" +
        "AAABQAAAAACAPzIAAAkSABAACgAAAAoAEAAKAAAACgAQAAIAAAABQAAAAACAPzgAAAcyABAACgAAAIYAEAAKAAAAdg8QAAoAAAA4AAAH4gAQAAoAAABWBRAA" +
        "CgAAAAYJEAALAAAAMgAACXIAEAAKAAAAlgcQAAIAAAAGABAACgAAAJYHEAAKAAAAOAAAB3IAEAAKAAAA9g8QAAcAAABGAhAACgAAAAEAAAdyABAACgAAAPYP" +
        "EAAJAAAARgIQAAoAAAA4AAAHcgAQAAgAAAD2DxAABAAAAEYCEAAIAAAAMgAACXIAEAAJAAAARgIQAAoAAABGAhAACAAAAEYCEAAJAAAAHgAABxIAEAADAAAA" +
        "CgAQAAMAAAABQAAAAQAAABYAAAEbAAAGEgAQAAAAAAA6gCAAAAAAAAwAAAAhAAAHIgAQAAAAAAAKABAAAAAAAAFAAAABAAAAIQAAB0IAEAAAAAAAAUAAAAMA" +
        "AAAKABAAAAAAAAEAAAciABAAAAAAACoAEAAAAAAAGgAQAAAAAAA4AAAIQgAQAAAAAAA6ABAAAQAAAAqAIAAAAAAACgAAADIgAAuCABAAAAAAADoAEAABAAAA" +
        "KoAgAAAAAAAKAAAAOoAgAAAAAAAKAAAAIAAACjIAEAABAAAABgAQAAAAAAACQAAAAQAAAAIAAAAAAAAAAAAAADgAAAkSABAAAAAAADoAEAABAAAAGoAggEEA" +
        "AAAAAAAACgAAABkAAAUSABAAAAAAAAoAEAAAAAAAMwAABxIAEAAAAAAACgAQAAAAAAABQAAAAACAPzgAAAdCABAAAAAAACoAEAAAAAAAKgAQAAAAAAAZAAAG" +
        "QgAQAAAAAAAqABCAQQAAAAAAAAA3AAAJEgAQAAAAAAAaABAAAQAAAAoAEAAAAAAAKgAQAAAAAAA3AAAJEgAQAAAAAAAKABAAAQAAADoAEAAAAAAACgAQAAAA" +
        "AAAAAAAJcgAQAAEAAABGAhAACQAAAEaCIIBBAAAAAAAAAAsAAAAyAAAK0gAQAAAAAAAGABAAAAAAAAYJEAABAAAABokgAAAAAAALAAAANwAACXIAEAAAAAAA" +
        "VgUQAAAAAACGAxAAAAAAAEYCEAAJAAAANAAACnIgEAAAAAAARgIQAAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAADYAAAWCIBAAAAAAAAFAAAAAAIA/PgAAAVNU" +
        "QVSUAAAA+wEAAA4AAAAEAAAAAwAAAEIBAAATAAAAGgAAAAwAAAARAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACwAAABQAAAAAAAAAAAAAACAAAAAXAAAA" +
        "BAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

        private static byte[] BuildBuiltInSceneDeferredResolvePsDxbc() => BuiltInDeferredResolvePsDxbcBytes;
    }
}
