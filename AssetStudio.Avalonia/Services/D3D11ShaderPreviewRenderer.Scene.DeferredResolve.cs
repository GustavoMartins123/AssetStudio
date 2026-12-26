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
                // cb[19].w is reserved because ScenePixelBytecode evaluates the full unbounded _AdditionalLightsBuffer (t8)
                // directly for both Deferred and Deferred+ while cluster buffers remain bound for forward-only passes
                // composited after Deferred+ resolve.
                isDeferredPlus: false);
            _device.UpdateBuffer<NumericsVector4>(_urpGbufferResolveCb, cb);

            var shadowTex = shadowActive ? _shadowMap : _fallbackEmptyShadowMap;
            var shadowCmp = shadowActive && _shadowComparisonSampler.IsValid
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
                (10, renderingLayersTex)
            ];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured = [(8, additionalLightsSb)];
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

        private int UploadBuiltInDeferredAdditionalLights(SceneFrameContext frame, bool targetIsLinear)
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
                        || light.Kind is not (LightType.Point or LightType.Spot or LightType.Directional)
                        || !float.IsFinite(light.Intensity)
                        || light.Intensity <= 1e-5f)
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
                    var color = targetIsLinear ? SrgbVectorToLinear(light.EffectiveColorRgb) : light.EffectiveColorRgb;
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
                Span<NumericsVector4> initCb = stackalloc NumericsVector4[14];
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
            for (int i = 0; i < builtinList.Count; i++)
            {
                var mat = GetMaterialByKey(builtinList[i].MaterialKey);
                if (mat.IsLinear)
                {
                    allGamma = false;
                }
                if (mat.Passes.Length == 0 || !mat.Passes[0].Operation.Pass.Keywords.Contains("UNITY_HDR_ON", StringComparer.Ordinal))
                {
                    isHdrDeferred = false;
                }
                if (!allGamma && !isHdrDeferred)
                {
                    break;
                }
            }
            bool convertGammaToLinear = targetIsLinear && allGamma;

            var lightColor = targetIsLinear ? frame.MainLightColorLinear : frame.MainLightColorGamma;
            var ambientSky = targetIsLinear ? frame.AmbientSkyLinear : ToSrgbVector(frame.AmbientSkyLinear);
            var ambientEq = targetIsLinear ? frame.AmbientEquatorLinear : ToSrgbVector(frame.AmbientEquatorLinear);
            var ambientGnd = targetIsLinear ? frame.AmbientGroundLinear : ToSrgbVector(frame.AmbientGroundLinear);
            var fogParams = targetIsLinear ? frame.FogParamsLinear : frame.FogParamsGamma;
            var fogColor = targetIsLinear ? frame.FogColorLinear : frame.FogColorGamma;
            int fogMode = frame.Options.EnableFog ? frame.ActiveFogMode : 0;
            bool hasSpecCube = frame.DefaultSpecCube.Image.IsValid;
            var specHdr = targetIsLinear ? frame.DefaultSpecCubeHdrLinear : frame.DefaultSpecCubeHdrGamma;
            int addLightCount = UploadBuiltInDeferredAdditionalLights(frame, targetIsLinear);
            var invVp = frame.InvViewProj;

            ReadOnlySpan<NumericsVector4> cb =
            [
                new(invVp.M11, invVp.M12, invVp.M13, invVp.M14),
                new(invVp.M21, invVp.M22, invVp.M23, invVp.M24),
                new(invVp.M31, invVp.M32, invVp.M33, invVp.M34),
                new(invVp.M41, invVp.M42, invVp.M43, invVp.M44),
                new(frame.Eye, 1f),
                new(frame.MainLightDirLH, 0f),
                new(lightColor, frame.MainLightShadowStrength),
                new(ambientSky, shadowActive && frame.ScreenSpaceShadowReady ? 1f : 0f),
                new(ambientEq, hasSpecCube ? 1f : 0f),
                new(ambientGnd, 0f),
                fogParams,
                fogColor,
                new(convertGammaToLinear ? 1f : 0f, convertGammaToLinear ? 0f : 1f, isHdrDeferred ? 1f : 0f, fogMode),
                new(addLightCount, ResolveSpecCubeMaxMip(frame.DefaultSpecCube.Image), specHdr.X, specHdr.Y)
            ];
            _device.UpdateBuffer<NumericsVector4>(_builtinGbufferResolveCb, cb);

            var shadowTex = shadowActive && frame.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid
                ? _screenSpaceShadowTarget
                : _fallbackWhiteTex.Image;
            var specCubeTex = hasSpecCube ? frame.DefaultSpecCube.Image : EnsureHdrpBlackCube();
            DrawDeferredResolve(
                frame,
                _builtinGbufferResolvePipeline,
                _builtinGbufferResolveCb,
                [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, shadowTex, specCubeTex, _builtinDeferredLightsTex],
                EnsureLinearClampSampler());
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
            uint lightMask = frame.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? 0xFFFFu;
            uint tileWords = PrepareHdrpLightTiles(frame);
            cb[8] = new(Bits(lightMask & 0xFFFFu), Bits(tileWords), Bits(layers ? 1u : 0u), Bits(HdrpLobes(frame.SceneLighting?.MainLightInfo?.Hdrp)));
            bool hasIbl = frame.HdrpDeferredIblCube.IsValid && frame.HdrpDeferredIblIntensity > 0f;
            cb[9] = new(
                frame.HdrpAutoExposureActive ? -1f : frame.HdrpExposureMultiplier,
                hasIbl ? frame.HdrpDeferredIblIntensity : 0f,
                hasIbl ? frame.HdrpDeferredIblMaxMip : 0f,
                Bits(frame.HdrpDeferredIblLayers & 0xFFFFu));
            cb[10] = frame.HdrpCascadeShadowAtlasSize;
            cb[11] = frame.HdrpShadowAtlasSize;
            cb[12] = new(frame.HdrpDirectionalShadowTintLinear, frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f);
            cb[13] = new(
                Bits(unchecked((uint)(frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowIndex : -1))),
                Bits(frame.HdrpDirectionalShadowActive ? frame.HdrpCascadeShadowCount : 0u),
                frame.HdrpDirectionalShadowPenumbraTint,
                Bits((uint)hdrpGen));
            var camHdrp = frame.SceneLighting?.Camera?.Hdrp;
            FillHdrpFogAndExtraResolveCb(cb, frame, skyOnlyPass: false,
                skySolidColor: camHdrp?.ClearColorMode == Scene3DHdrpClearColorMode.Color,
                skyBackgroundHdr: camHdrp?.BackgroundColorHdr ?? NumericsVector4.Zero);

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

            ReadOnlySpan<GpuTextureHandle> inputs = [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, layers ? _hdrpLightLayerTarget : default];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured =
            [
                (6, tileWords == 0 ? default : _hdrpLightBuffer),
                (7, tileWords == 0 ? default : _hdrpTileBuffer),
                (11, _hdrpDirectionalShadowDataBuffer),
                (12, _hdrpShadowDatasBuffer),
                (16, _hdrpActiveProbesBuffer)
            ];
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
                [(8, envCube), (9, cascadeAtlas), (10, punctualAtlas), (13, _hdrpLtcLutImage), (14, fgd), (15, cookieAtlas), (17, probeCubes), (18, aoTex), (19, expTex)];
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
        "RFhCQ4wfDA9HarEV9d8kA1MFRIwBAAAAeCUAAAUAAAA0AAAABAQAAFwEAACQBAAA/CQAAFJERUbIAwAAAQAAAOABAAAKAAAAHAAA" +
        "AAAE//8AgQAAnQMAAFwBAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAaAEAAAIAAAAFAAAABAAAAP////8AAAAAAQAAAA0A" +
        "AABxAQAAAgAAAAUAAAAEAAAA/////wEAAAABAAAADQAAAHoBAAACAAAABQAAAAQAAAD/////AgAAAAEAAAANAAAAgwEAAAIAAAAF" +
        "AAAABAAAAP////8DAAAAAQAAAA0AAACMAQAAAgAAAAUAAAAEAAAA/////wQAAAABAAAADQAAAJcBAAACAAAABQAAAAQAAAD/////" +
        "BQAAAAEAAAANAAAAqQEAAAIAAAAFAAAACQAAAP////8GAAAAAQAAAA0AAACzAQAAAgAAAAUAAAAEAAAA/////wcAAAABAAAADQAA" +
        "AMcBAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAATGluZWFyQ2xhbXAAR0J1ZmZlcjAAR0J1ZmZlcjEAR0J1ZmZlcjIAR0J1" +
        "ZmZlcjMAU2NlbmVEZXB0aABTY3JlZW5TcGFjZVNoYWRvdwBTcGVjQ3ViZTAAQWRkaXRpb25hbExpZ2h0c1RleABCdWlsdEluRGVm" +
        "ZXJyZWRSZXNvbHZlQ2IAxwEAAAsAAAD4AQAA4AAAAAAAAAAAAAAAAAMAAAAAAABAAAAAAgAAAAwDAAAAAAAAHAMAAEAAAAAQAAAA" +
        "AgAAACgDAAAAAAAAOAMAAFAAAAAQAAAAAgAAACgDAAAAAAAARQMAAGAAAAAQAAAAAgAAACgDAAAAAAAAVAMAAHAAAAAQAAAAAgAA" +
        "ACgDAAAAAAAAXwMAAIAAAAAQAAAAAgAAACgDAAAAAAAAbgMAAJAAAAAQAAAAAgAAACgDAAAAAAAAfAMAAKAAAAAQAAAAAgAAACgD" +
        "AAAAAAAAhgMAALAAAAAQAAAAAgAAACgDAAAAAAAAjwMAAMAAAAAQAAAAAgAAACgDAAAAAAAAlgMAANAAAAAQAAAAAgAAACgDAAAA" +
        "AAAASW52Vmlld1Byb2oAAgADAAQABAAAAAAAAAAAAENhbWVyYVBvcwCrqwEAAwABAAQAAAAAAAAAAABNYWluTGlnaHREaXIATWFp" +
        "bkxpZ2h0Q29sb3IAQW1iaWVudFNreQBBbWJpZW50RXF1YXRvcgBBbWJpZW50R3JvdW5kAEZvZ1BhcmFtcwBGb2dDb2xvcgBGbGFn" +
        "czAARmxhZ3MxAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQCrq6tJU0dOUAAAAAIAAAAIAAAAOAAAAAAA" +
        "AAABAAAAAwAAAAAAAAAPAwAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAAB" +
        "AAAACAAAACAAAAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRFJkIAAAQAAAABkIAABZAAAERo4gAAAAAAAOAAAA" +
        "WgAAAwBgEAAAAAAAWBgABABwEAAAAAAAVVUAAFgYAAQAcBAAAQAAAFVVAABYGAAEAHAQAAIAAABVVQAAWBgABABwEAADAAAAVVUA" +
        "AFgYAAQAcBAABAAAAFVVAABYGAAEAHAQAAUAAABVVQAAWDAABABwEAAGAAAAVVUAAFgYAAQAcBAABwAAAFVVAABkIAAEMhAQAAAA" +
        "AAABAAAAYhAAAzIQEAABAAAAZQAAA/IgEAAAAAAAaAAAAhMAAAAbAAAFMgAQAAAAAABGEBAAAAAAADYAAAjCABAAAAAAAAJAAAAA" +
        "AAAAAAAAAAAAAAAAAAAALQAAB/IAEAABAAAARg8QAAAAAABGfhAAAgAAADEAAAeCABAAAQAAAAoAEAABAAAAAUAAAAAAwL8NAAQD" +
        "OgAQAAEAAAAyAAAPcgAQAAEAAABGAhAAAQAAAAJAAAAAAABAAAAAQAAAAEAAAAAAAkAAAAAAgL8AAIC/AACAvwAAAAAQAAAHggAQ" +
        "AAEAAABGAhAAAQAAAEYCEAABAAAAMQAABxIAEAACAAAAAUAAAL03hjU6ABAAAQAAAEQAAAWCABAAAQAAADoAEAABAAAAOAAAB3IA" +
        "EAABAAAA9g8QAAEAAABGAhAAAQAAADcAAAxyABAAAQAAAAYAEAACAAAARgIQAAEAAAACQAAAAAAAAAAAgD8AAAAAAAAAAC0AAAfy" +
        "ABAAAgAAAEYPEAAAAAAARn4QAAAAAAAtAAAH8gAQAAMAAABGDxAAAAAAAEZ+EAABAAAALQAAB/IAEAAEAAAARg8QAAAAAABGfhAA" +
        "AwAAADEAAAsyABAABQAAAAJAAAAAAAA/AAAAPwAAAAAAAAAAJoogAAAAAAAMAAAANAAACnIAEAACAAAARgIQAAIAAAACQAAAAAAA" +
        "AAAAAAAAAAAAAAAAADQAAApyABAAAwAAAEYCEAADAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAA0AAAKcgAQAAYAAABGAhAABAAAAAJA" +
        "AAAAAAAAAAAAAAAAAAAAAAAANAAACnIAEAAEAAAARgIQAAQAAAACQAAArMUnN6zFJzesxSc3AAAAAC8AAAVyABAABAAAAEYCEAAE" +
        "AAAANAAAC3IAEAAEAAAARgIQgEEAAAAEAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAA3AAAJcgAQAAQAAAAGABAABQAAAEYCEAAGAAAA" +
        "RgIQAAQAAAAyAAAP0gAQAAUAAAAGCRAAAgAAAAJAAAASUZw+AAAAABJRnD4SUZw+AkAAAMSiLj8AAAAAxKIuP8SiLj8yAAAM0gAQ" +
        "AAUAAAAGCRAAAgAAAAYOEAAFAAAAAkAAAMIsTTwAAAAAwixNPMIsTTw4AAAH0gAQAAUAAAAGCRAAAgAAAAYOEAAFAAAAMgAAD3IA" +
        "EAAGAAAARgIQAAMAAAACQAAAElGcPhJRnD4SUZw+AAAAAAJAAADEoi4/xKIuP8SiLj8AAAAAMgAADHIAEAAGAAAARgIQAAMAAABG" +
        "AhAABgAAAAJAAADCLE08wixNPMIsTTwAAAAAOAAAB3IAEAAGAAAARgIQAAMAAABGAhAABgAAADIAAA9yABAABwAAAEYCEAAEAAAA" +
        "AkAAABJRnD4SUZw+ElGcPgAAAAACQAAAxKIuP8SiLj/Eoi4/AAAAADIAAAxyABAABwAAAEYCEAAEAAAARgIQAAcAAAACQAAAwixN" +
        "PMIsTTzCLE08AAAAADgAAAdyABAABwAAAEYCEAAEAAAARgIQAAcAAAA3AAAJcgAQAAIAAABWBRAABQAAAIYDEAAFAAAARgIQAAIA" +
        "AAA3AAAJcgAQAAMAAABWBRAABQAAAEYCEAAGAAAARgIQAAMAAAA3AAAJcgAQAAQAAABWBRAABQAAAEYCEAAHAAAARgIQAAQAAAA2" +
        "IAAFggAQAAEAAAA6ABAAAgAAADYgAAWCABAAAgAAADoAEAADAAAAAAAACIIAEAADAAAAOgAQgEEAAAACAAAAAUAAAAAAgD80AAAH" +
        "ggAQAAMAAAA6ABAAAwAAAAFAAAAK1yM9OAAAB4IAEAAEAAAAOgAQAAMAAAA6ABAAAwAAADQAAAeCABAABAAAADoAEAAEAAAAAUAA" +
        "AG8SAzs4AAAHEgAQAAUAAAA6ABAABAAAADoAEAAEAAAALQAAB/IAEAAAAAAARg4QAAAAAABGfhAABAAAADIAAAkiABAAAAAAAAoQ" +
        "EAABAAAAAUAAAAAAAEABQAAAAACAvzIAAApCABAAAAAAABoQEIBBAAAAAQAAAAFAAAAAAABAAUAAAAAAgD84AAAI8gAQAAYAAACm" +
        "ChAAAAAAAEaOIAAAAAAAAQAAADIAAAryABAABgAAAFYFEAAAAAAARo4gAAAAAAAAAAAARg4QAAYAAAAyAAAK8gAQAAAAAAAGABAA" +
        "AAAAAEaOIAAAAAAAAgAAAEYOEAAGAAAAAAAACPIAEAAAAAAARg4QAAAAAABGjiAAAAAAAAMAAAAxAAAIIgAQAAUAAAABQAAAvTeG" +
        "NToAEICBAAAAAAAAAA4AAAqCABAAAAAAAAJAAAAAAIA/AACAPwAAgD8AAIA/OgAQAAAAAAA3AAAJggAQAAAAAAAaABAABQAAADoA" +
        "EAAAAAAAAUAAAAAAgD8yAAAL4gAQAAUAAAAGCRCAQQAAAAAAAAD2DxAAAAAAAAaJIAAAAAAABAAAABAAAAcSABAABgAAAJYHEAAF" +
        "AAAAlgcQAAUAAABLAAAFEgAQAAYAAAAKABAABgAAADEAAAciABAABgAAAAFAAAC9N4Y1CgAQAAYAAAAOAAAH4gAQAAUAAABWDhAA" +
        "BQAAAAYAEAAGAAAANwAADOIAEAAFAAAAVgUQAAYAAABWDhAABQAAAAJAAAAAAAAAAAAAAAAAAAAAAIA/ECAAByIAEAAGAAAARgIQ" +
        "AAEAAACWBxAABQAAADQAAAciABAABgAAABoAEAAGAAAAAUAAABe30TgxAAAIQgAQAAYAAAABQAAAAAAAPzqAIAAAAAAABwAAADEA" +
        "AAiCABAABgAAAAFAAAAXt9E4OoAgAAAAAAAGAAAAAQAAB0IAEAAGAAAAOgAQAAYAAAAqABAABgAAAB8ABAMqABAABgAAAEgAAAvy" +
        "ABAABwAAAEYQEAABAAAARn4QAAUAAAAAYBAAAAAAAAFAAAAAAAAANiAABkIAEAAGAAAAOoAgAAAAAAAGAAAAAAAAB4IAEAAGAAAA" +
        "CgAQAAcAAAABQAAAAACAvzIAAAlCABAABgAAACoAEAAGAAAAOgAQAAYAAAABQAAAAACAPxIAAAE2AAAFQgAQAAYAAAABQAAAAACA" +
        "PxUAAAEQAAAJggAQAAYAAABGgiAAAAAAAAUAAABGgiAAAAAAAAUAAAAxAAAHEgAQAAcAAAABQAAAAAAAADoAEAAGAAAARAAABYIA" +
        "EAAGAAAAOgAQAAYAAAA4AAAI4gAQAAcAAAD2DxAABgAAAAaJIAAAAAAABQAAADcAAAxyABAABwAAAAYAEAAHAAAAlgcQAAcAAAAC" +
        "QAAAAAAAAAAAgD8AAAAAAAAAADQAAAtyABAACAAAAEaCIAAAAAAABgAAAAJAAAAAAAAAAAAAAAAAAAAAAAAAOAAAB3IAEAAIAAAA" +
        "pgoQAAYAAABGAhAACAAAABAgAAdCABAABgAAAEYCEAABAAAARgIQAAcAAAAxAAAHggAQAAYAAAABQAAAAAAAACoAEAAGAAAAAAAA" +
        "B3IAEAAJAAAAlgcQAAUAAABGAhAABwAAABAAAAeCABAABwAAAEYCEAAJAAAARgIQAAkAAAAxAAAHggAQAAgAAAABQAAAAAAAADoA" +
        "EAAHAAAARAAABYIAEAAHAAAAOgAQAAcAAAA4AAAHcgAQAAkAAAD2DxAABwAAAEYCEAAJAAAANwAACXIAEAAJAAAA9g8QAAgAAABG" +
        "AhAACQAAAEYCEAABAAAAECAAB4IAEAAHAAAARgIQAAEAAABGAhAACQAAABAgAAcSABAABwAAAEYCEAAHAAAARgIQAAkAAAA4AAAH" +
        "IgAQAAcAAAA6ABAABwAAADoAEAAHAAAAMgAACUIAEAAHAAAAOgAQAAQAAAA6ABAABAAAAAFAAAAAAIC/MgAACSIAEAAHAAAAGgAQ" +
        "AAcAAAAqABAABwAAAAFAAAAAAIA/OAAAByIAEAAHAAAAGgAQAAcAAAAaABAABwAAAA4AAAciABAABwAAAAoAEAAFAAAAGgAQAAcA" +
        "AAA4AAAHggAQAAcAAAA6ABAABAAAAAFAAAAAAAA/MgAACoIAEAAIAAAAOgAQgEEAAAAEAAAAAUAAAAAAAD8BQAAAAACAPzIAAAkS" +
        "ABAACQAAABoAEAAGAAAAOgAQAAgAAAA6ABAABwAAAA4AAAcSABAACQAAABoAEAAGAAAACgAQAAkAAAAyAAAJIgAQAAkAAAAqABAA" +
        "BgAAADoAEAAIAAAAOgAQAAcAAAAOAAAHIgAQAAkAAAAqABAABgAAABoAEAAJAAAAAAAACBIAEAAHAAAACgAQgEEAAAAHAAAAAUAA" +
        "AAAAgD84AAAHQgAQAAkAAAAKABAABwAAAAoAEAAHAAAAOAAAB0IAEAAJAAAAKgAQAAkAAAAqABAACQAAADgAAAcSABAABwAAAAoA" +
        "EAAHAAAAKgAQAAkAAAAAAAALcgAQAAoAAABGAhCAQQAAAAMAAAACQAAAAACAPwAAgD8AAIA/AAAAADIAAAlyABAACwAAAEYCEAAK" +
        "AAAABgAQAAcAAABGAhAAAwAAADgAAAcSABAABwAAABoAEAAHAAAACgAQAAkAAAA4AAAHEgAQAAcAAAAaABAACQAAAAoAEAAHAAAA" +
        "OAAAB+IAEAAJAAAABgAQAAcAAAAGCRAACwAAADgAAAcSABAABwAAABoAEAAGAAAAAUAAAAAAgEA4AAAHIgAQAAcAAAAqABAABgAA" +
        "AAoAEAAHAAAANAAAByIAEAAHAAAAGgAQAAcAAAABQAAAF7fROA4AAAfiABAACQAAAFYOEAAJAAAAVgUQAAcAAAAAAAAH4gAQAAkA" +
        "AAAGCRAAAgAAAFYOEAAJAAAAOAAAB3IAEAAIAAAARgIQAAgAAACWBxAACQAAADgAAAdyABAACAAAAKYKEAAGAAAARgIQAAgAAAAB" +
        "AAAHcgAQAAgAAAD2DxAABgAAAEYCEAAIAAAAAAAACEIAEAAGAAAACoAgAAAAAAANAAAAAUAAAAAAAD8bAAAFQgAQAAYAAAAqABAA" +
        "BgAAADYAAAVCABAACwAAAAFAAAAAAAAANgAABYIAEAAMAAAAAUAAAAAAgD82AAAF4gAQAAkAAAAGCRAACAAAADYAAAWCABAABgAA" +
        "AAFAAAAAAAAAMAAAASEAAAciABAABwAAADoAEAAGAAAAKgAQAAYAAAADAAQDGgAQAAcAAAApAAAHIgAQAAcAAAA6ABAABgAAAAFA" +
        "AAACAAAAAQAABxIAEAALAAAAGgAQAAcAAAABQAAA/AMAAFUAAAciABAACwAAADoAEAAGAAAAAUAAAAgAAAAtAAAH8gAQAA0AAABG" +
        "ChAACwAAAEZ+EAAHAAAAHgAACrIAEAAOAAAABgAQAAsAAAACQAAAAgAAAAEAAAAAAAAAAwAAADYAAAWCABAACwAAABoAEAAOAAAA" +
        "LQAAB/IAEAAPAAAAdgoQAAsAAABGfhAABwAAADYAAAViABAADgAAAFYGEAALAAAALQAAB/IAEAAQAAAARgoQAA4AAABGfhAABwAA" +
        "AC0AAAfyABAADgAAAHYKEAAOAAAARn4QAAcAAAAxAAAHIgAQAAcAAAABQAAAAAAAPzoAEAANAAAAMgAACrIAEAALAAAARggQgEEA" +
        "AAAAAAAA9g8QAAAAAABGCBAADQAAABAAAAeCABAACgAAAEYDEAALAAAARgMQAAsAAAA0AAAKMgAQABEAAAD2DxAACgAAAAJAAACs" +
        "xSc3F7fROAAAAAAAAAAARAAABYIAEAAKAAAACgAQABEAAAA4AAAHcgAQABIAAAD2DxAACgAAAEYDEAALAAAADgAACoIAEAAKAAAA" +
        "AkAAAAAAgD8AAIA/AACAPwAAgD8aABAAEQAAADEAAAcSABAACwAAAAFAAAAAAAAACgAQABAAAAA4AAAHIgAQAAsAAAAKABAAEAAA" +
        "AAoAEAARAAAAMgAACiIAEAALAAAAGgAQgEEAAAALAAAAGgAQAAsAAAABQAAAAACAPzQAAAciABAACwAAABoAEAALAAAAAUAAAAAA" +
        "AAA4AAAHIgAQAAsAAAAaABAACwAAABoAEAALAAAAOAAAByIAEAALAAAAOgAQAAoAAAAaABAACwAAADcAAAmCABAACgAAAAoAEAAL" +
        "AAAAGgAQAAsAAAA6ABAACgAAADEAAAcSABAACwAAAAFAAAAAAAA/OgAQAA4AAAAQAAAHIgAQAAsAAABGAhAADgAAAEYCEAAOAAAA" +
        "MQAAB4IAEAALAAAAAUAAAAAAAAAaABAACwAAAEQAAAUiABAACwAAABoAEAALAAAAOAAAB3IAEAAOAAAAVgUQAAsAAABGAhAADgAA" +
        "ADcAAAxyABAADgAAAPYPEAALAAAARgIQAA4AAAACQAAAAAAAAAAAAAAAAIA/AAAAABAAAAciABAACwAAAEYCEAASAAAARgIQAA4A" +
        "AAAyIAAJIgAQAAsAAAAaABAACwAAACoAEAAQAAAAOgAQABAAAAA4AAAHIgAQAAsAAAAaABAACwAAABoAEAALAAAAOAAAByIAEAAL" +
        "AAAAOgAQAAoAAAAaABAACwAAADcAAAmCABAAEgAAAAoAEAALAAAAGgAQAAsAAAA6ABAACgAAABAAAAeCABAACgAAAEYCEAANAAAA" +
        "RgIQAA0AAAAxAAAHEgAQAAsAAAABQAAAAAAAADoAEAAKAAAARAAABYIAEAAKAAAAOgAQAAoAAAA4AAAHcgAQAA0AAAD2DxAACgAA" +
        "AEYCEAANAAAANwAADHIAEAAMAAAABgAQAAsAAABGAhAADQAAAAJAAAAAAAAAAACAPwAAAAAAAAAANwAACfIAEAANAAAAVgUQAAcA" +
        "AABGDhAAEgAAAEYOEAAMAAAANAAACrIAEAALAAAARggQAA8AAAACQAAAAAAAAAAAAAAAAAAAAAAAADgAAAeyABAACwAAAPYPEAAN" +
        "AAAARgwQAAsAAAAQIAAHIgAQAAcAAABGAhAAAQAAAEYCEAANAAAAMQAAB4IAEAAKAAAAAUAAAAAAAAAaABAABwAAAAAAAAdyABAA" +
        "DAAAAJYHEAAFAAAARgIQAA0AAAAQAAAHggAQAA0AAABGAhAADAAAAEYCEAAMAAAAMQAABxIAEAAOAAAAAUAAAAAAAAA6ABAADQAA" +
        "AEQAAAWCABAADQAAADoAEAANAAAAOAAAB3IAEAAMAAAARgIQAAwAAAD2DxAADQAAADcAAAlyABAADAAAAAYAEAAOAAAARgIQAAwA" +
        "AABGAhAAAQAAABAgAAeCABAADQAAAEYCEAABAAAARgIQAAwAAAAQIAAHEgAQAAwAAABGAhAADQAAAEYCEAAMAAAAOAAAByIAEAAM" +
        "AAAAOgAQAA0AAAA6ABAADQAAADIAAAkiABAADAAAABoAEAAMAAAAKgAQAAcAAAABQAAAAACAPzgAAAciABAADAAAABoAEAAMAAAA" +
        "GgAQAAwAAAAOAAAHIgAQAAwAAAAKABAABQAAABoAEAAMAAAAMgAACUIAEAAMAAAAGgAQAAcAAAA6ABAACAAAADoAEAAHAAAADgAA" +
        "B0IAEAAMAAAAGgAQAAcAAAAqABAADAAAAAAAAAgSABAADAAAAAoAEIBBAAAADAAAAAFAAAAAAIA/OAAABxIAEAANAAAACgAQAAwA" +
        "AAAKABAADAAAADgAAAcSABAADQAAAAoAEAANAAAACgAQAA0AAAA4AAAHEgAQAAwAAAAKABAADAAAAAoAEAANAAAAMgAACXIAEAAN" +
        "AAAARgIQAAoAAAAGABAADAAAAEYCEAADAAAAOAAABxIAEAAMAAAACgAQAAkAAAAaABAADAAAADgAAAcSABAADAAAACoAEAAMAAAA" +
        "CgAQAAwAAAA4AAAHcgAQAAwAAAAGABAADAAAAEYCEAANAAAAOAAABxIAEAANAAAAGgAQAAcAAAAKABAABwAAADQAAAcSABAADQAA" +
        "AAoAEAANAAAAAUAAABe30TgOAAAHcgAQAAwAAABGAhAADAAAAAYAEAANAAAAAAAAB3IAEAAMAAAARgIQAAIAAABGAhAADAAAADgA" +
        "AAeyABAACwAAAEYMEAALAAAARggQAAwAAAA4AAAHsgAQAAsAAABWBRAABwAAAEYMEAALAAAAAQAAB7IAEAALAAAA9g8QAAoAAABG" +
        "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");

        private static byte[] BuildBuiltInSceneDeferredResolvePsDxbc() => BuiltInDeferredResolvePsDxbcBytes;
    }
}
