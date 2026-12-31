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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly Dictionary<int, (SharedTextureKey Key, int MipCount)> _specCubeMipCache = new();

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
            if (_hdrpFilteredCubeMips.TryGetValue(specCube.Id, out int filteredMips))
            {
                return MathF.Max(0f, filteredMips - 1);
            }
            if (_specCubeMipCache.TryGetValue(specCube.Id, out var cached)
                && _sharedTextures.TryGetValue(cached.Key, out var cachedGpu)
                && cachedGpu.Image == specCube)
            {
                return MathF.Max(0f, cached.MipCount - 1);
            }
            if (_specCubeMipCache.Count > _sharedTextures.Count)
            {
                _specCubeMipCache.Clear();
            }
            foreach (var kv in _sharedTextures)
            {
                if (kv.Value.Image == specCube)
                {
                    int mips = kv.Key.GenerateMips && !PreviewTextureFormatInfo.IsBlockCompressed(kv.Key.Format)
                        ? PreviewTextureFormatInfo.ComputeFullMipCount(Math.Max(1, kv.Key.Width), Math.Max(1, kv.Key.Height))
                        : Math.Max(1, kv.Key.MipCount);
                    _specCubeMipCache[specCube.Id] = (kv.Key, mips);
                    return MathF.Max(0f, mips - 1);
                }
            }
            return MathF.Max(0f, SkyboxCubemapMips - 1);
        }

        private void SelectDeferredReflectionProbes(
            SceneFrameContext frame,
            out CompiledReflectionProbe? probe0,
            out CompiledReflectionProbe? probe1,
            out float blendWeight0)
        {
            SelectDualReflectionProbesAtPoint(frame.Eye, hdrpLit: false, out probe0, out probe1, out blendWeight0);
            if (probe0 != null || _reflectionProbes.Count == 0)
            {
                return;
            }

            Span<NumericsVector4> frustumPlanes = stackalloc NumericsVector4[6];
            SceneVisibility.ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);

            int best0Imp = int.MinValue;
            float best0Vol = float.PositiveInfinity;
            float best0DistSq = float.PositiveInfinity;
            int best1Imp = int.MinValue;
            float best1Vol = float.PositiveInfinity;
            float best1DistSq = float.PositiveInfinity;

            for (int i = 0; i < _reflectionProbes.Count; i++)
            {
                var p = _reflectionProbes[i];
                if (!p.Cubemap.Image.IsValid)
                {
                    continue;
                }
                var center = (p.BoxMinUnity + p.BoxMaxUnity) * 0.5f;
                var half = NumericsVector3.Abs(p.BoxMaxUnity - p.BoxMinUnity) * 0.5f;
                float pad = float.IsFinite(p.BlendDistance) ? MathF.Max(0f, p.BlendDistance) : 0f;
                float boundRadius = (half + new NumericsVector3(pad)).Length();
                bool visible = true;
                for (int planeIdx = 0; planeIdx < 6; planeIdx++)
                {
                    var pl = frustumPlanes[planeIdx];
                    float len = MathF.Sqrt(pl.X * pl.X + pl.Y * pl.Y + pl.Z * pl.Z);
                    if (pl.X * center.X + pl.Y * center.Y + pl.Z * center.Z + pl.W < -boundRadius * len)
                    {
                        visible = false;
                        break;
                    }
                }
                if (!visible)
                {
                    continue;
                }

                float vol = 8f * half.X * half.Y * half.Z;
                float distSq = NumericsVector3.DistanceSquared(frame.Eye, center);
                if (IsBetterProbeCandidate(p.Importance, 1f, vol, distSq, best0Imp, 1f, best0Vol, best0DistSq))
                {
                    probe1 = probe0;
                    best1Imp = best0Imp;
                    best1Vol = best0Vol;
                    best1DistSq = best0DistSq;

                    probe0 = p;
                    best0Imp = p.Importance;
                    best0Vol = vol;
                    best0DistSq = distSq;
                }
                else if (IsBetterProbeCandidate(p.Importance, 1f, vol, distSq, best1Imp, 1f, best1Vol, best1DistSq))
                {
                    probe1 = p;
                    best1Imp = p.Importance;
                    best1Vol = vol;
                    best1DistSq = distSq;
                }
            }
            blendWeight0 = 1f;
        }

        private void PackDeferredDualProbes(
            SceneFrameContext frame,
            bool targetIsLinear,
            bool isBuiltIn,
            out GpuTextureHandle specCube0Tex,
            out GpuTextureHandle specCube1Tex,
            out GpuTextureHandle skySpecCubeTex,
            out NumericsVector4 boxMin0,
            out NumericsVector4 boxMax0,
            out NumericsVector4 probePos0,
            out NumericsVector4 rot0,
            out NumericsVector4 hdr0,
            out NumericsVector4 boxMin1,
            out NumericsVector4 boxMax1,
            out NumericsVector4 probePos1,
            out NumericsVector4 rot1,
            out NumericsVector4 hdr1,
            out NumericsVector4 skyHdr,
            out NumericsVector4 blendParams,
            out NumericsVector4 fogForwardAndMode)
        {
            SelectDeferredReflectionProbes(frame, out var probe0, out var probe1, out float blendWeight0);
            bool hasSky = frame.DefaultSpecCube.Image.IsValid;
            var fallbackBlack = EnsureHdrpBlackCube();
            skySpecCubeTex = hasSky ? frame.DefaultSpecCube.Image : fallbackBlack;
            var skyHdrRaw = targetIsLinear ? frame.DefaultSpecCubeHdrLinear : frame.DefaultSpecCubeHdrGamma;
            float skyMaxMip = hasSky ? ResolveSpecCubeMaxMip(skySpecCubeTex) : 0f;
            skyHdr = new NumericsVector4(skyHdrRaw.X, skyHdrRaw.Y, skyMaxMip, skyHdrRaw.W);
            fogForwardAndMode = ComputeFogForwardAndMode(frame, isBuiltIn);

            if (probe0 != null)
            {
                bool hasSecond = probe1 != null;
                specCube0Tex = probe0.Cubemap.Image;
                specCube1Tex = hasSecond ? probe1!.Cubemap.Image : specCube0Tex;
                float safeBlend0 = float.IsFinite(probe0.BlendDistance) ? MathF.Max(probe0.BlendDistance, 1e-4f) : 1e-4f;
                var h0 = targetIsLinear ? probe0.HdrLinear : probe0.HdrGamma;
                float maxMip0 = ResolveSpecCubeMaxMip(specCube0Tex);
                boxMin0 = new NumericsVector4(probe0.BoxMinUnity, 1f);
                boxMax0 = new NumericsVector4(probe0.BoxMaxUnity, safeBlend0);
                probePos0 = new NumericsVector4(probe0.WorldPositionUnity, probe0.BoxProjection ? 1f : 0f);
                rot0 = probe0.Rotation.LengthSquared() > 1e-8f ? probe0.Rotation : NumericsVector4.UnitW;
                hdr0 = new NumericsVector4(h0.X, h0.Y, maxMip0, h0.W);

                if (hasSecond)
                {
                    float safeBlend1 = float.IsFinite(probe1!.BlendDistance) ? MathF.Max(probe1.BlendDistance, 1e-4f) : 1e-4f;
                    var h1 = targetIsLinear ? probe1.HdrLinear : probe1.HdrGamma;
                    float maxMip1 = ResolveSpecCubeMaxMip(specCube1Tex);
                    boxMin1 = new NumericsVector4(probe1.BoxMinUnity, 1f);
                    boxMax1 = new NumericsVector4(probe1.BoxMaxUnity, safeBlend1);
                    probePos1 = new NumericsVector4(probe1.WorldPositionUnity, probe1.BoxProjection ? 1f : 0f);
                    rot1 = probe1.Rotation.LengthSquared() > 1e-8f ? probe1.Rotation : NumericsVector4.UnitW;
                    hdr1 = new NumericsVector4(h1.X, h1.Y, maxMip1, h1.W);
                    float impSign = probe0.Importance > probe1.Importance ? 1f : probe0.Importance < probe1.Importance ? -1f : 0f;
                    blendParams = new NumericsVector4(blendWeight0, impSign, hasSky ? 1f : 0f, 1f);
                }
                else
                {
                    boxMin1 = new NumericsVector4(probe0.BoxMinUnity, 0f);
                    boxMax1 = boxMax0;
                    probePos1 = probePos0;
                    rot1 = rot0;
                    hdr1 = hdr0;
                    blendParams = new NumericsVector4(1f, 0f, hasSky ? 1f : 0f, 1f);
                }
            }
            else
            {
                specCube0Tex = skySpecCubeTex;
                specCube1Tex = skySpecCubeTex;
                boxMin0 = new NumericsVector4(-1000f, -1000f, -1000f, 0f);
                boxMax0 = new NumericsVector4(1000f, 1000f, 1000f, 1e-4f);
                probePos0 = NumericsVector4.Zero;
                rot0 = NumericsVector4.UnitW;
                hdr0 = skyHdr;
                boxMin1 = boxMin0;
                boxMax1 = boxMax0;
                probePos1 = probePos0;
                rot1 = rot0;
                hdr1 = skyHdr;
                blendParams = new NumericsVector4(1f, 0f, hasSky ? 1f : 0f, 0f);
            }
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
            bool ssaoActive = frame.UrpSsaoReady && _urpAo.Output.IsValid;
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

            PackDeferredDualProbes(
                frame, targetIsLinear: true, isBuiltIn: false,
                out var specCubeTex, out var specCube1Tex, out var skySpecCubeTex,
                out var pBoxMin0, out var pBoxMax0, out var pProbePos0, out var pRot0, out var pHdr0,
                out var pBoxMin1, out var pBoxMax1, out var pProbePos1, out var pRot1, out var pHdr1,
                out var skyHdr, out var probeBlendParams, out var fogForwardAndMode);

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
                mainLightOcclusionChannel: mainOccChannel,
                specCube0BoxMin: pBoxMin0,
                specCube0BoxMax: pBoxMax0,
                specCube0ProbePos: pProbePos0,
                specCube0Rotation: pRot0,
                specCube0Hdr: pHdr0,
                specCube1BoxMin: pBoxMin1,
                specCube1BoxMax: pBoxMax1,
                specCube1ProbePos: pProbePos1,
                specCube1Rotation: pRot1,
                specCube1Hdr: pHdr1,
                skySpecCubeHdr: skyHdr,
                probeBlendParams: probeBlendParams,
                fogForwardAndMode: fogForwardAndMode);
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
            var ssaoTex = ssaoActive ? _urpAo.Output : EnsureHdrpWhite2D();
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
                (11, addShadowTex),
                (13, specCube1Tex),
                (14, skySpecCubeTex)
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
                Span<NumericsVector4> initCb = stackalloc NumericsVector4[51];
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

            PackDeferredDualProbes(
                frame, targetIsLinear, isBuiltIn: true,
                out var specCubeTex, out var specCube1Tex, out var skySpecCubeTex,
                out var pBoxMin0, out var pBoxMax0, out var pProbePos0, out var pRot0, out var pHdr0,
                out var pBoxMin1, out var pBoxMax1, out var pProbePos1, out var pRot1, out var pHdr1,
                out var skyHdr, out var probeBlendParams, out var fogForwardAndMode);

            Span<NumericsVector4> cb = stackalloc NumericsVector4[51];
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
            cb[38] = pBoxMin0;
            cb[39] = pBoxMax0;
            cb[40] = pProbePos0;
            cb[41] = pRot0;
            cb[42] = pHdr0;
            cb[43] = pBoxMin1;
            cb[44] = pBoxMax1;
            cb[45] = pProbePos1;
            cb[46] = pRot1;
            cb[47] = pHdr1;
            cb[48] = skyHdr;
            cb[49] = probeBlendParams;
            cb[50] = fogForwardAndMode;
            _device.UpdateBuffer<NumericsVector4>(_builtinGbufferResolveCb, cb);

            var shadowTex = shadowActive && frame.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid
                ? _screenSpaceShadowTarget
                : _fallbackWhiteTex.Image;
            var rawShadowMap = shadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
            var shadowCmp = shadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
            [
                (9, specCube1Tex),
                (10, skySpecCubeTex)
            ];
            DrawDeferredResolve(
                frame,
                _builtinGbufferResolvePipeline,
                _builtinGbufferResolveCb,
                [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, shadowTex, specCubeTex, _builtinDeferredLightsTex, rawShadowMap],
                EnsureLinearClampSampler(),
                extraTextures: extraTextures,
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
            var aoTex = frame.HdrpSsaoReady && _hdrpAo.Output.IsValid
                ? _hdrpAo.Output : EnsureHdrpBlack2DArray();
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
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15, 0), ("TEXCOORD", 0, 0, 3, 1, 3, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15, 0)]);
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
        "RFhCQ1qYniTW7U7Rv8saItRRlP0BAAAAqGMAAAUAAAA0AAAARAoAAJwKAADQCgAADGMAAFJERUYICgAAAQAAALwCAAAOAAAAPAAAAAAF//8AgQAA3gkAAFJE" +
        "MTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAA/AEAAAMAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAAAIAgAAAwAAAAAAAAAAAAAAAAAAAAEAAAABAAAA" +
        "AwAAABkCAAACAAAABQAAAAQAAAD/////AAAAAAEAAAANAAAAIgIAAAIAAAAFAAAABAAAAP////8BAAAAAQAAAA0AAAArAgAAAgAAAAUAAAAEAAAA/////wIA" +
        "AAABAAAADQAAADQCAAACAAAABQAAAAQAAAD/////AwAAAAEAAAANAAAAPQIAAAIAAAAFAAAABAAAAP////8EAAAAAQAAAAEAAABIAgAAAgAAAAUAAAAEAAAA" +
        "/////wUAAAABAAAADQAAAFoCAAACAAAABQAAAAkAAAD/////BgAAAAEAAAANAAAAZAIAAAIAAAAFAAAABAAAAP////8HAAAAAQAAAA0AAAB4AgAAAgAAAAUA" +
        "AAAEAAAA/////wgAAAABAAAAAQAAAIsCAAACAAAABQAAAAkAAAD/////CQAAAAEAAAANAAAAlQIAAAIAAAAFAAAACQAAAP////8KAAAAAQAAAA0AAAChAgAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAQAAAExpbmVhckNsYW1wAFNoYWRvd0NtcFNhbXBsZXIAR0J1ZmZlcjAAR0J1ZmZlcjEAR0J1ZmZlcjIAR0J1ZmZl" +
        "cjMAU2NlbmVEZXB0aABTY3JlZW5TcGFjZVNoYWRvdwBTcGVjQ3ViZTAAQWRkaXRpb25hbExpZ2h0c1RleABNYWluTGlnaHRTaGFkb3dtYXAAU3BlY0N1YmUx" +
        "AFNreVNwZWNDdWJlAEJ1aWx0SW5EZWZlcnJlZFJlc29sdmVDYgCrq6ECAAAeAAAA1AIAADADAAAAAAAAAAAAAIQHAAAAAAAAQAAAAAIAAACcBwAAAAAAAP//" +
        "//8AAAAA/////wAAAADABwAAQAAAABAAAAACAAAA1AcAAAAAAAD/////AAAAAP////8AAAAA+AcAAFAAAAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////" +
        "AAAAAAUIAABgAAAAEAAAAAIAAADUBwAAAAAAAP////8AAAAA/////wAAAAAUCAAAcAAAABAAAAACAAAA1AcAAAAAAAD/////AAAAAP////8AAAAAHwgAAIAA" +
        "AAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////AAAAAC4IAACQAAAAEAAAAAIAAADUBwAAAAAAAP////8AAAAA/////wAAAAA8CAAAoAAAABAAAAACAAAA" +
        "1AcAAAAAAAD/////AAAAAP////8AAAAARggAALAAAAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////AAAAAE8IAADAAAAAEAAAAAIAAADUBwAAAAAAAP//" +
        "//8AAAAA/////wAAAABWCAAA0AAAABAAAAACAAAA1AcAAAAAAAD/////AAAAAP////8AAAAAXQgAAOAAAAAAAQAAAgAAAHQIAAAAAAAA/////wAAAAD/////" +
        "AAAAAJgIAADgAQAAQAAAAAIAAACoCAAAAAAAAP////8AAAAA/////wAAAADMCAAAIAIAABAAAAACAAAA1AcAAAAAAAD/////AAAAAP////8AAAAA2QgAADAC" +
        "AAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////AAAAAOgIAABAAgAAEAAAAAIAAADUBwAAAAAAAP////8AAAAA/////wAAAAD2CAAAUAIAABAAAAACAAAA" +
        "1AcAAAAAAAD/////AAAAAP////8AAAAACgkAAGACAAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////AAAAABoJAABwAgAAEAAAAAIAAADUBwAAAAAAAP//" +
        "//8AAAAA/////wAAAAAqCQAAgAIAABAAAAACAAAA1AcAAAAAAAD/////AAAAAP////8AAAAAPAkAAJACAAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////" +
        "AAAAAE4JAACgAgAAEAAAAAIAAADUBwAAAAAAAP////8AAAAA/////wAAAABbCQAAsAIAABAAAAACAAAA1AcAAAAAAAD/////AAAAAP////8AAAAAawkAAMAC" +
        "AAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////AAAAAHsJAADQAgAAEAAAAAIAAADUBwAAAAAAAP////8AAAAA/////wAAAACNCQAA4AIAABAAAAACAAAA" +
        "1AcAAAAAAAD/////AAAAAP////8AAAAAnwkAAPACAAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////AAAAAKwJAAAAAwAAEAAAAAIAAADUBwAAAAAAAP//" +
        "//8AAAAA/////wAAAAC7CQAAEAMAABAAAAACAAAA1AcAAAAAAAD/////AAAAAP////8AAAAAzAkAACADAAAQAAAAAgAAANQHAAAAAAAA/////wAAAAD/////" +
        "AAAAAEludlZpZXdQcm9qAGZsb2F0NHg0AKurqwIAAwAEAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAkAcAAENhbWVyYVBvcwBmbG9hdDQAq6urAQADAAEA" +
        "BAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADKBwAATWFpbkxpZ2h0RGlyAE1haW5MaWdodENvbG9yAEFtYmllbnRTa3kAQW1iaWVudEVxdWF0b3IAQW1iaWVu" +
        "dEdyb3VuZABGb2dQYXJhbXMARm9nQ29sb3IARmxhZ3MwAEZsYWdzMQBDYXNjYWRlV29ybGRUb1NoYWRvdwCrqwIAAwAEAAQABAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAkAcAAFNwbGl0U3BoZXJlcwCrq6sBAAMAAQAEAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAMoHAABTcGxpdFNxUmFkaWkAQ2FzY2FkZUJvcmRlcnMA" +
        "Q2FzY2FkZVBhcmFtcwBTaGFkb3dUZXhlbEFuZEZsYWdzAFNwZWNDdWJlMEJveE1pbgBTcGVjQ3ViZTBCb3hNYXgAU3BlY0N1YmUwUHJvYmVQb3MAU3BlY0N1" +
        "YmUwUm90YXRpb24AU3BlY0N1YmUwSGRyAFNwZWNDdWJlMUJveE1pbgBTcGVjQ3ViZTFCb3hNYXgAU3BlY0N1YmUxUHJvYmVQb3MAU3BlY0N1YmUxUm90YXRp" +
        "b24AU3BlY0N1YmUxSGRyAFNreVNwZWNDdWJlSGRyAFByb2JlQmxlbmRQYXJhbXMARm9nRm9yd2FyZEFuZE1vZGUATWljcm9zb2Z0IChSKSBITFNMIFNoYWRl" +
        "ciBDb21waWxlciAxMC4xAKurSVNHTlAAAAACAAAACAAAADgAAAAAAAAAAQAAAAMAAAAAAAAADwMAAEQAAAAAAAAAAAAAAAMAAAABAAAAAwMAAFNWX1Bvc2l0" +
        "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");

        private static byte[] BuildBuiltInSceneDeferredResolvePsDxbc() => BuiltInDeferredResolvePsDxbcBytes;
    }
}
