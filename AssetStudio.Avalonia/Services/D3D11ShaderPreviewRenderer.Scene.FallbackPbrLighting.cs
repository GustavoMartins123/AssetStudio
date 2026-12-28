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
        [StructLayout(LayoutKind.Sequential)]
        private struct FallbackExtraLightGpu
        {
            public NumericsVector4 PosRange;
            public NumericsVector4 ColorType;
            public NumericsVector4 AttenFlags;
            public NumericsVector4 SpotDir;
            public uint CullingMask;
            public uint RenderingLayerMask;
            public uint Flags;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FallbackCascadeCb
        {
            public NumericsMatrix4x4 WorldToShadow0;
            public NumericsMatrix4x4 WorldToShadow1;
            public NumericsMatrix4x4 WorldToShadow2;
            public NumericsMatrix4x4 WorldToShadow3;
            public NumericsVector4 SplitSphere0;
            public NumericsVector4 SplitSphere1;
            public NumericsVector4 SplitSphere2;
            public NumericsVector4 SplitSphere3;
            public NumericsVector4 SplitSqRadii;
            public NumericsVector4 CascadeBorders;
            public NumericsVector4 CascadeParams;
            public NumericsVector4 ExtraLightsMeta;
        }

        private bool _fallbackFrameCbDirty = true;
        private long _fallbackFrameCbSyncedSeq = -1;
        private GpuBufferHandle _fallbackAdditionalLightsSb;
        private int _fallbackAdditionalLightsSbBytes;
        private FallbackExtraLightGpu[] _fallbackAdditionalLightsScratch = [];
        private GpuBufferHandle _fallbackCascadeCb;
        private FallbackCascadeCb _cachedFallbackCascadeCb;
        private bool _fallbackCascadeCbOpenGlRebindNeeded;
        private GpuBufferHandle _fallbackProbeCb;
        private FallbackProbeCb _cachedFallbackProbeCb;
        private bool _fallbackProbeCbInitialized;
        private GpuTextureHandle _fallbackBoundSkyCube;
        private bool _currentFallbackBindExtraLights = true;
        private GpuBufferHandle _urpAdditionalShadowDatasSb;
        private int _urpAdditionalShadowDatasSbBytes;
        private byte[] _urpAdditionalShadowDatasScratch = [];

        private void ReleaseFallbackLightingAndUrpShadowBuffers()
        {
            ReleaseBuffer(_fallbackAdditionalLightsSb);
            ReleaseBuffer(_fallbackCascadeCb);
            ReleaseBuffer(_fallbackProbeCb);
            ReleaseBuffer(_urpAdditionalShadowDatasSb);
            _fallbackAdditionalLightsSb = default;
            _fallbackAdditionalLightsSbBytes = 0;
            _fallbackCascadeCb = default;
            _fallbackCascadeCbOpenGlRebindNeeded = false;
            _fallbackProbeCb = default;
            _fallbackProbeCbInitialized = false;
            _fallbackBoundSkyCube = default;
            _urpAdditionalShadowDatasSb = default;
            _urpAdditionalShadowDatasSbBytes = 0;
        }

        private void EnsureFallbackCascadeAndLightsResources()
        {
            if (!_fallbackCascadeCb.IsValid)
            {
                _fallbackCascadeCb = _device.CreateBuffer<FallbackCascadeCb>(
                    [default], PreviewBufferKind.Constant, mutable: true);
            }
            if (!_fallbackAdditionalLightsSb.IsValid)
            {
                FallbackExtraLightGpu emptyLight = default;
                UploadOrResizeMutableStructuredBuffer(
                    ref _fallbackAdditionalLightsSb,
                    ref _fallbackAdditionalLightsSbBytes,
                    MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref emptyLight, 1)),
                    Marshal.SizeOf<FallbackExtraLightGpu>());
            }
        }

        private void BeginCbRingFrameWrapGuard()
        {
            if (_fallbackFrameRingValidSeq == _renderCallSeq && _fallbackFrameRingSlice.ByteSize > 0)
            {
                // Ring wrapped inside the current render call; clear the invalidated ring slice
                // so subsequent Fallback PBR draws use the dedicated dynamic frame CB instead of discarding the ring.
                _fallbackFrameRingSlice = default;
                _fallbackFrameRingValidSeq = -1;
            }
        }

        private void BindCurrentFallbackFrameCb(ref PassBindState bindState)
        {
            EnsureFallbackCascadeAndLightsResources();
            bool forceCascadeRebind = _fallbackCascadeCbOpenGlRebindNeeded && _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            _fallbackCascadeCbOpenGlRebindNeeded = false;
            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, 8, _fallbackCascadeCb, forceRebind: forceCascadeRebind);
            if (_currentFallbackBindExtraLights && _fallbackAdditionalLightsSb.IsValid)
            {
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 41, _fallbackAdditionalLightsSb);
            }

            if (EnsureCbRingBuffer() && _fallbackFrameRingSlice.ByteSize > 0 && _fallbackFrameRingValidSeq == _renderCallSeq)
            {
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _cbRingBuffer, _fallbackFrameRingSlice.ByteOffset, _fallbackFrameRingSlice.ByteSize);
                return;
            }
            bool uploaded = false;
            if (_fallbackFrameCbDirty || _fallbackFrameCbSyncedSeq != _renderCallSeq)
            {
                _device.UpdateBuffer(_fallbackFrameCb, MemoryMarshal.CreateReadOnlySpan(ref _cachedFallbackFrameCb, 1));
                _fallbackFrameCbDirty = false;
                _fallbackFrameCbSyncedSeq = _renderCallSeq;
                uploaded = true;
            }
            bool forceRebind = uploaded && _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _fallbackFrameCb, forceRebind: forceRebind);
            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _fallbackFrameCb, forceRebind: forceRebind);
        }

        private void UpdateFallbackSpecCubeHdrIfChanged(NumericsVector4 scaledSpecCubeHdr, ref PassBindState bindState)
        {
            if (_cachedFallbackFrameCb.SpecCubeHdr == scaledSpecCubeHdr)
            {
                return;
            }
            _cachedFallbackFrameCb.SpecCubeHdr = scaledSpecCubeHdr;
            _fallbackFrameRingSlice = default;
            _fallbackFrameRingValidSeq = -1;
            _device.UpdateBuffer(_fallbackFrameCb, MemoryMarshal.CreateReadOnlySpan(ref _cachedFallbackFrameCb, 1));
            _fallbackFrameCbDirty = false;
            _fallbackFrameCbSyncedSeq = _renderCallSeq;
            bool forceRebind = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _fallbackFrameCb, forceRebind: forceRebind);
            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _fallbackFrameCb, forceRebind: forceRebind);
        }

        private static bool ResolveUseRadialFog(SceneFrameContext frameCtx, bool isBuiltIn)
        {
            if (frameCtx.SceneLighting?.Environment?.ShaderVectors is { } vectors
                && vectors.TryGetValue("_FogDistanceMode", out var mode)
                && float.IsFinite(mode.X))
            {
                return mode.X > 0.5f;
            }
            return !isBuiltIn;
        }

        private static NumericsVector4 ComputeFogForwardAndMode(SceneFrameContext frameCtx, bool isBuiltIn)
        {
            var camFwd = new NumericsVector3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33);
            float lenSq = camFwd.LengthSquared();
            camFwd = lenSq > 1e-8f ? camFwd / MathF.Sqrt(lenSq) : NumericsVector3.UnitZ;
            return new NumericsVector4(camFwd, ResolveUseRadialFog(frameCtx, isBuiltIn) ? 1f : 0f);
        }

        private void BindPbrReflection(SceneFrameContext frameCtx, FallbackSceneMaterial material,
            in DrawContext drawCtx, GpuTextureHandle image, ref PassBindState bindState)
        {
            bool hdrpLit = UsesHdrpLit(frameCtx, material);
            var skyImg = !hdrpLit && frameCtx.DefaultSpecCube.Image.IsValid ? frameCtx.DefaultSpecCube.Image : image;
            var spec1Img = !hdrpLit && drawCtx.SpecCube1.Image.IsValid ? drawCtx.SpecCube1.Image : image;
            if (!image.IsValid)
            {
                return;
            }

            bool specUnchanged = image == bindState.LastSpecCubeImage
                && drawCtx.HdrpFirstProbe == bindState.HdrpFirstProbe
                && drawCtx.HdrpSecondProbe == bindState.HdrpSecondProbe
                && (hdrpLit || (spec1Img == bindState.LastSpecCube1Image && skyImg == _fallbackBoundSkyCube));
            if (!hdrpLit)
            {
                BindFallbackProbeCbAndTextures(frameCtx, in drawCtx, image, spec1Img, skyImg, bindTextures: !specUnchanged, ref bindState);
            }
            if (specUnchanged)
            {
                return;
            }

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
                if (!_hdrpProbeBlendCb.IsValid)
                    _hdrpProbeBlendCb = _device.CreateBuffer<HdrpProbeVolume>([default, default], PreviewBufferKind.Constant, mutable: true);
                if (drawCtx.HdrpFirstProbe is { } first)
                {
                    var secondVol = drawCtx.HdrpSecondProbe?.Volume ?? default;
                    Span<HdrpProbeVolume> volumes = [first.Volume, secondVol];
                    _device.UpdateBuffer<HdrpProbeVolume>(_hdrpProbeBlendCb, volumes);
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, 4, _hdrpProbeBlendCb,
                        forceRebind: _device.BackendKind == ShaderPreviewBackendKind.OpenGL);
                }
                else
                {
                    float skyMaxMip = ResolveSpecCubeMaxMip(frameCtx.HdrpSceneReflection.Image);
                    var skyOnlyVol = new HdrpProbeVolume(
                        default, default, default, default, default, default,
                        new NumericsVector4(0f, 0f, 0f, 2f),
                        NumericsVector4.One,
                        new NumericsVector4(0f, skyMaxMip, 0f, 1f));
                    Span<HdrpProbeVolume> volumes = [skyOnlyVol, default];
                    _device.UpdateBuffer<HdrpProbeVolume>(_hdrpProbeBlendCb, volumes);
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, 4, _hdrpProbeBlendCb,
                        forceRebind: _device.BackendKind == ShaderPreviewBackendKind.OpenGL);
                }
            }
            bindState.LastSpecCubeImage = image;
            bindState.LastSpecCube1Image = spec1Img;
            if (!hdrpLit)
            {
                _fallbackBoundSkyCube = skyImg;
            }
            bindState.HdrpFirstProbe = drawCtx.HdrpFirstProbe;
            bindState.HdrpSecondProbe = drawCtx.HdrpSecondProbe;
        }

        private static float EvaluateFallbackProbeShellWeight(
            in NumericsVector3 worldPos,
            CompiledReflectionProbe probe,
            out float distSq)
        {
            var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
            var point = worldPos;
            var r = probe.Rotation;
            if (r.LengthSquared() > 1e-8f && r != NumericsVector4.UnitW)
            {
                var q = new System.Numerics.Quaternion(r.X, r.Y, r.Z, r.W);
                point = NumericsVector3.Transform(worldPos - boxCenter, q) + boxCenter;
            }
            float blendDist = float.IsFinite(probe.BlendDistance) && probe.BlendDistance > 1e-4f
                ? probe.BlendDistance
                : 0f;
            distSq = NumericsVector3.DistanceSquared(worldPos, boxCenter);
            var pad = new NumericsVector3(blendDist);
            var expMin = probe.BoxMinUnity - pad;
            var expMax = probe.BoxMaxUnity + pad;
            if (point.X < expMin.X || point.X > expMax.X
                || point.Y < expMin.Y || point.Y > expMax.Y
                || point.Z < expMin.Z || point.Z > expMax.Z)
            {
                return 0f;
            }
            if (blendDist <= 1e-4f)
            {
                return 1f;
            }
            var dLow = point - expMin;
            var dHigh = expMax - point;
            float minEdge = MathF.Min(
                MathF.Min(dLow.X, dHigh.X),
                MathF.Min(MathF.Min(dLow.Y, dHigh.Y), MathF.Min(dLow.Z, dHigh.Z)));
            float t = Math.Clamp(minEdge / blendDist, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private void BindFallbackProbeCbAndTextures(
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            GpuTextureHandle spec0Img,
            GpuTextureHandle spec1Img,
            GpuTextureHandle skyImg,
            bool bindTextures,
            ref PassBindState bindState)
        {
            bool hasSky = frameCtx.DefaultSpecCube.Image.IsValid;
            bool hasFirstProbe = drawCtx.HdrpFirstProbe != null;
            bool hasSecondProbe = drawCtx.HdrpSecondProbe != null;
            bool perPixelW = !drawCtx.Draw.HasProbeAnchor && hasFirstProbe && drawCtx.Draw.ReflectionProbeUsage != 3;
            float spec0MaxMip = ResolveSpecCubeMaxMip(spec0Img);
            float spec1MaxMip = ResolveSpecCubeMaxMip(spec1Img);
            float skyMaxMip = ResolveSpecCubeMaxMip(skyImg);

            float paramX;
            float paramY;
            float modeW;
            if (perPixelW)
            {
                paramX = drawCtx.SpecCubeBoxMin.W;
                paramY = hasSecondProbe ? drawCtx.SpecCube1BoxMin.W : 0f;
                modeW = paramY > 0.5f ? 2f : paramY < -0.5f ? 3f : 1f;
            }
            else if (hasFirstProbe)
            {
                var p0 = drawCtx.HdrpFirstProbe!;
                if (drawCtx.Draw.ReflectionProbeUsage == 3
                    || (drawCtx.Draw.ReflectionProbeIndex >= 0 && drawCtx.Draw.ReflectionProbeUsage != 2))
                {
                    paramX = hasSecondProbe ? Math.Clamp(drawCtx.SpecCubeBoxMin.W, 0f, 1f) : 1f;
                    paramY = hasSecondProbe ? Math.Clamp(1f - paramX, 0f, 1f) : 0f;
                }
                else
                {
                    var anchor = drawCtx.Draw.ProbeAnchorWorldUnity;
                    float w0 = EvaluateFallbackProbeShellWeight(in anchor, p0, out float d0Sq);
                    if (hasSecondProbe)
                    {
                        var p1 = drawCtx.HdrpSecondProbe!;
                        float w1 = EvaluateFallbackProbeShellWeight(in anchor, p1, out float d1Sq);
                        if (p0.Importance > p1.Importance)
                        {
                            paramX = w0;
                            paramY = MathF.Min(w1, MathF.Max(0f, 1f - w0));
                        }
                        else if (p1.Importance > p0.Importance)
                        {
                            paramY = w1;
                            paramX = MathF.Min(w0, MathF.Max(0f, 1f - w1));
                        }
                        else
                        {
                            float s0 = MathF.Max(w0, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, d0Sq)) + 0.05f);
                            float s1 = MathF.Max(w1, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, d1Sq)) + 0.05f);
                            float ratio = Math.Clamp(s0 / MathF.Max(s0 + s1, 1e-5f), 0f, 1f);
                            float coverage = MathF.Min(1f, w0 + w1);
                            paramX = coverage * ratio;
                            paramY = coverage - paramX;
                        }
                    }
                    else
                    {
                        paramX = w0;
                        paramY = 0f;
                    }
                }
                modeW = 0f;
            }
            else
            {
                paramX = 0f;
                paramY = 0f;
                modeW = 0f;
            }

            var cb = new FallbackProbeCb
            {
                SpecCube0BoxMin = new NumericsVector4(drawCtx.SpecCubeBoxMin.X, drawCtx.SpecCubeBoxMin.Y, drawCtx.SpecCubeBoxMin.Z, hasFirstProbe ? 1f : 0f),
                SpecCube0BoxMax = drawCtx.SpecCubeBoxMax,
                SpecCube0ProbePos = drawCtx.SpecCubeProbePos,
                SpecCube0Rotation = drawCtx.SpecCubeRotation.LengthSquared() > 1e-8f ? drawCtx.SpecCubeRotation : NumericsVector4.UnitW,
                SpecCube0Hdr = new NumericsVector4(drawCtx.SpecCubeHdrLinear.X, drawCtx.SpecCubeHdrLinear.Y, spec0MaxMip, drawCtx.SpecCubeHdrLinear.W),
                SpecCube1BoxMin = new NumericsVector4(drawCtx.SpecCube1BoxMin.X, drawCtx.SpecCube1BoxMin.Y, drawCtx.SpecCube1BoxMin.Z, hasSecondProbe ? 1f : 0f),
                SpecCube1BoxMax = drawCtx.SpecCube1BoxMax,
                SpecCube1ProbePos = drawCtx.SpecCube1ProbePos,
                SpecCube1Rotation = drawCtx.SpecCube1Rotation.LengthSquared() > 1e-8f ? drawCtx.SpecCube1Rotation : NumericsVector4.UnitW,
                SpecCube1Hdr = new NumericsVector4(drawCtx.SpecCube1HdrLinear.X, drawCtx.SpecCube1HdrLinear.Y, spec1MaxMip, drawCtx.SpecCube1HdrLinear.W),
                SkySpecCubeHdr = new NumericsVector4(frameCtx.DefaultSpecCubeHdrLinear.X, frameCtx.DefaultSpecCubeHdrLinear.Y, skyMaxMip, frameCtx.DefaultSpecCubeHdrLinear.W),
                ProbeBlendParams = new NumericsVector4(paramX, paramY, hasSky ? 1f : 0f, modeW),
                FogForwardAndMode = ComputeFogForwardAndMode(frameCtx, frameCtx.UseBuiltInStandard)
            };

            bool uploaded = false;
            if (!_fallbackProbeCb.IsValid)
            {
                _fallbackProbeCb = _device.CreateBuffer<FallbackProbeCb>([cb], PreviewBufferKind.Constant, mutable: true);
                _cachedFallbackProbeCb = cb;
                _fallbackProbeCbInitialized = true;
                uploaded = true;
            }
            else if (!_fallbackProbeCbInitialized || !FallbackProbeCbEquals(in _cachedFallbackProbeCb, in cb))
            {
                _device.UpdateBuffer(_fallbackProbeCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
                _cachedFallbackProbeCb = cb;
                _fallbackProbeCbInitialized = true;
                uploaded = true;
            }

            SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel,
                FallbackProbeCb.Slot, _fallbackProbeCb,
                forceRebind: uploaded && _device.BackendKind == ShaderPreviewBackendKind.OpenGL);
            if (bindTextures)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackSpecCube1Slot, spec1Img);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackSkySpecCubeSlot, skyImg);
            }
        }

        private static bool FallbackProbeCbEquals(in FallbackProbeCb a, in FallbackProbeCb b) =>
            a.SpecCube0BoxMin == b.SpecCube0BoxMin
            && a.SpecCube0BoxMax == b.SpecCube0BoxMax
            && a.SpecCube0ProbePos == b.SpecCube0ProbePos
            && a.SpecCube0Rotation == b.SpecCube0Rotation
            && a.SpecCube0Hdr == b.SpecCube0Hdr
            && a.SpecCube1BoxMin == b.SpecCube1BoxMin
            && a.SpecCube1BoxMax == b.SpecCube1BoxMax
            && a.SpecCube1ProbePos == b.SpecCube1ProbePos
            && a.SpecCube1Rotation == b.SpecCube1Rotation
            && a.SpecCube1Hdr == b.SpecCube1Hdr
            && a.SkySpecCubeHdr == b.SkySpecCubeHdr
            && a.ProbeBlendParams == b.ProbeBlendParams
            && a.FogForwardAndMode == b.FogForwardAndMode;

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

            // Pack frustum-culled additional lights for Standard Fallback PBR (culling mask + 32-bit rendering layers + subtractive dedup).
            int extraCount = 0;
            if (!frameCtx.IsHdrpScene && frameCtx.SceneLighting is { UseSceneLights: true } && frameCtx.ActiveAdditionalLights.Count > 0)
            {
                var rawAddLights = frameCtx.ActiveAdditionalLights;
                Span<NumericsVector4> camPlanes = stackalloc NumericsVector4[6];
                SceneVisibility.ExtractFrustumPlanes6(in frameCtx.ViewProj, IsReversedZProjection(in frameCtx.RenderProjection), camPlanes);
                if (_fallbackAdditionalLightsScratch.Length < rawAddLights.Count)
                {
                    Array.Resize(ref _fallbackAdditionalLightsScratch, rawAddLights.Count);
                }
                for (int i = 0; i < rawAddLights.Count; i++)
                {
                    var light = rawAddLights[i];
                    if (light.Kind is not (LightType.Point or LightType.Spot or LightType.Directional))
                    {
                        continue;
                    }
                    float intensity = MathF.Max(0f, light.Intensity);
                    var col = SanitizeColor(light.EffectiveColorLinear * intensity);
                    NumericsVector4 posRange;
                    NumericsVector4 attenFlags;
                    NumericsVector4 spotDir;
                    float lightType;
                    if (light.Kind == LightType.Directional)
                    {
                        var fwdLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(light.EffectiveDirectionRH, -NumericsVector3.UnitY);
                        posRange = new NumericsVector4(-fwdLH, 0f);
                        attenFlags = new NumericsVector4(0f, 1f, 0f, 1f);
                        spotDir = new NumericsVector4(0f, 0f, 1f, 0f);
                        lightType = 0f;
                    }
                    else
                    {
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                        float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                        var rangeExt = new NumericsVector3(range);
                        if (!SceneVisibility.AabbIntersectsFrustum(posLH - rangeExt, posLH + rangeExt, camPlanes))
                        {
                            continue;
                        }
                        float invRangeSq = 1f / (range * range);
                        posRange = new NumericsVector4(posLH, 1f);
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
                            attenFlags = new NumericsVector4(invRangeSq, 1f, spotScale, spotOffset);
                            spotDir = new NumericsVector4(-fwdLH, 0f);
                            lightType = 2f;
                        }
                        else
                        {
                            attenFlags = new NumericsVector4(invRangeSq, 1f, 0f, 1f);
                            spotDir = new NumericsVector4(0f, 0f, 1f, 0f);
                            lightType = 1f;
                        }
                    }

                    _fallbackAdditionalLightsScratch[extraCount++] = new FallbackExtraLightGpu
                    {
                        PosRange = posRange,
                        ColorType = new NumericsVector4(col, lightType),
                        AttenFlags = attenFlags,
                        SpotDir = spotDir,
                        CullingMask = light.CullingMask,
                        RenderingLayerMask = light.RenderingLayerMask,
                        Flags = light.IsSubtractive ? 1u : 0u,
                        Reserved = 0u
                    };
                }
            }

            EnsureFallbackCascadeAndLightsResources();
            if (extraCount > 0)
            {
                UploadOrResizeMutableStructuredBuffer(
                    ref _fallbackAdditionalLightsSb,
                    ref _fallbackAdditionalLightsSbBytes,
                    MemoryMarshal.AsBytes(_fallbackAdditionalLightsScratch.AsSpan(0, extraCount)),
                    Marshal.SizeOf<FallbackExtraLightGpu>());
            }

            if (frameCtx.HasMainShadowCascades && frameCtx.ShadowActive)
            {
                var c = frameCtx.MainShadowCascades;
                _cachedFallbackCascadeCb = new FallbackCascadeCb
                {
                    WorldToShadow0 = c.WorldToShadow0,
                    WorldToShadow1 = c.WorldToShadow1,
                    WorldToShadow2 = c.WorldToShadow2,
                    WorldToShadow3 = c.WorldToShadow3,
                    SplitSphere0 = c.SplitSphere0,
                    SplitSphere1 = c.SplitSphere1,
                    SplitSphere2 = c.SplitSphere2,
                    SplitSphere3 = c.SplitSphere3,
                    SplitSqRadii = c.SplitSqRadii,
                    CascadeBorders = c.CascadeBorders,
                    CascadeParams = new NumericsVector4(c.CascadeCount, frameCtx.MainLightSoftShadows ? 2f : 0f, c.ShadowFadeScale, c.ShadowFadeBias),
                    ExtraLightsMeta = new NumericsVector4(extraCount, frameCtx.UseBuiltInStandard ? 1f : 0f, 0f, 0f)
                };
            }
            else
            {
                _cachedFallbackCascadeCb = new FallbackCascadeCb
                {
                    WorldToShadow0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : NumericsMatrix4x4.Identity,
                    WorldToShadow1 = NumericsMatrix4x4.Identity,
                    WorldToShadow2 = NumericsMatrix4x4.Identity,
                    WorldToShadow3 = NumericsMatrix4x4.Identity,
                    CascadeParams = new NumericsVector4(frameCtx.ShadowActive ? 1f : 0f, frameCtx.MainLightSoftShadows ? 2f : 0f, frameCtx.PackedShadows.ShadowParams.Z, frameCtx.PackedShadows.ShadowParams.W),
                    ExtraLightsMeta = new NumericsVector4(extraCount, frameCtx.UseBuiltInStandard ? 1f : 0f, 0f, 0f)
                };
            }
            _currentFallbackBindExtraLights = !frameCtx.IsHdrpScene
                || _unifiedCacheAnyNonHdrpLitFallbackDraw
                || !frameCtx.HasHdrpLitDraws;
            _device.UpdateBuffer(_fallbackCascadeCb, MemoryMarshal.CreateReadOnlySpan(ref _cachedFallbackCascadeCb, 1));
            _fallbackCascadeCbOpenGlRebindNeeded = true;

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
                _fallbackFrameCbDirty = true;
                _fallbackFrameCbSyncedSeq = -1;
            }
            else
            {
                _device.UpdateBuffer(_fallbackFrameCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
                _fallbackFrameCbDirty = false;
                _fallbackFrameCbSyncedSeq = _renderCallSeq;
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
            float emissiveWeight = float.IsFinite(data.EmissiveExposureWeight) ? Math.Clamp(data.EmissiveExposureWeight, 0f, 1f) : 1f;
            float emissiveExposure = 1f + (hdrpExposure - 1f) * emissiveWeight;
            var emissionColor = frameCtx.IsHdrpScene
                ? new NumericsVector4(
                    data.EmissionColorLinear.X * emissiveExposure,
                    data.EmissionColorLinear.Y * emissiveExposure,
                    data.EmissionColorLinear.Z * emissiveExposure,
                    data.EmissionColorLinear.W)
                : data.EmissionColorLinear;
            float lightmapHdrScale = (drawCtx.Lightmap?.FallbackHdrScale ?? 1f) * hdrpExposure;

            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            bool lightLayersActive = frameCtx.IsHdrpScene
                ? frameCtx.HasHdrpLitLightTiles && (frameCtx.ResolvedHdrpFrameSettings ?? frameCtx.SceneLighting?.Environment?.HdrpSettings) is { LightLayers: true }
                : frameCtx.ResolvedUrpSettings is { LightLayers: true };
            uint objFlags = 0u;
            int occCh = -1;
            if (mainInfo != null)
            {
                if (mainInfo.OcclusionMaskChannel is >= 0 and <= 3)
                {
                    occCh = mainInfo.OcclusionMaskChannel;
                }
                else
                {
                    var probeCh = mainInfo.OcclusionProbeChannels;
                    if (probeCh.X >= 0f && probeCh.Y >= 0f && probeCh.Z >= 0f && probeCh.W >= 0f && probeCh.LengthSquared() > 1e-6f)
                    {
                        if (probeCh.X >= probeCh.Y && probeCh.X >= probeCh.Z && probeCh.X >= probeCh.W) occCh = 0;
                        else if (probeCh.Y >= probeCh.Z && probeCh.Y >= probeCh.W) occCh = 1;
                        else if (probeCh.Z >= probeCh.W) occCh = 2;
                        else occCh = 3;
                    }
                }
            }
            if (occCh >= 0)
            {
                objFlags |= (uint)(occCh + 1) & 7u;
            }
            if (mainInfo?.IsSubtractive == true && draw.LightmapIndex >= 0)
            {
                objFlags |= 1u << 3;
            }
            if (lightLayersActive)
            {
                objFlags |= 1u << 4;
            }
            objFlags |= ((uint)draw.Layer & 31u) << 5;
            if (mainInfo != null
                && (((uint)draw.Layer < 32u && (mainInfo.CullingMask & (1u << draw.Layer)) == 0u)
                    || (lightLayersActive && (mainInfo.RenderingLayerMask & draw.RenderingLayerMask) == 0u)))
            {
                objFlags |= 1u << 10;
            }

            var objCb = new FallbackObjectCb
            {
                ObjectToWorld = draw.WorldUnity,
                WorldToObject = invWorld,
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
            var wtpUints = MemoryMarshal.Cast<NumericsVector4, uint>(MemoryMarshal.CreateSpan(ref objCb.WorldTransformParams, 1));
            wtpUints[0] = draw.RenderingLayerMask;
            wtpUints[1] = objFlags;
            wtpUints[2] = 0u;
            wtpUints[3] = BitConverter.SingleToUInt32Bits(isMirrored ? -1f : 1f);
            return objCb;
        }
    }
}
