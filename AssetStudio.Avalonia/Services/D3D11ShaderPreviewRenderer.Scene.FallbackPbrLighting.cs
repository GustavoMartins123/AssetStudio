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
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                return;
            }
            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _fallbackFrameCb);
            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _fallbackFrameCb);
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
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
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
                        SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, 4, _cbRingBuffer, startOffset, alignedLen);
                    }
                    else
                    {
                        if (!_hdrpProbeBlendCb.IsValid)
                            _hdrpProbeBlendCb = _device.CreateBuffer<HdrpProbeVolume>([default, default], PreviewBufferKind.Constant, mutable: true);
                        Span<HdrpProbeVolume> volumes = [first.Volume, secondVol];
                        _device.UpdateBuffer<HdrpProbeVolume>(_hdrpProbeBlendCb, volumes);
                        SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, 4, _hdrpProbeBlendCb);
                    }
                }
                else
                {
                    if (!_hdrpProbeBlendCb.IsValid)
                        _hdrpProbeBlendCb = _device.CreateBuffer<HdrpProbeVolume>([default, default], PreviewBufferKind.Constant, mutable: true);
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, 4, _hdrpProbeBlendCb);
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
                if (activeLm.HdrLinear.W > 0.5f && activeLm.HdrLinear.Y > 1.001f)
                {
                    flags |= FallbackSurfaceFlags.RgbMLightmap;
                }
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
                LightmapST = (drawCtx.LightmapST.X == 0f && drawCtx.LightmapST.Y == 0f)
                    ? new NumericsVector4(1f, 1f, 0f, 0f)
                    : drawCtx.LightmapST,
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
    }
}
