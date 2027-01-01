#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool skipRingPerDrawBind = false)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref unusedBindState, trackBindState: false, skipRingPerDrawBind: skipRingPerDrawBind);
        }

        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState,
            bool skipRingPerDrawBind = false) =>
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref bindState, trackBindState: true, skipRingPerDrawBind: skipRingPerDrawBind);

        private void BindCompiledStageResourcesRaw(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures = null)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, captures,
                ref unusedBindState, trackBindState: false);
        }

        private void BindCompiledStageResourcesCore(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures,
            ref PassBindState bindState,
            bool trackBindState,
            bool skipRingPerDrawBind = false)
        {
            var activeCaptures = captures ?? NoCapturedTextures;
            var buffers = stage.Buffers;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.Frequency == BufferUpdateFrequency.PerFrame)
                {
                    if (cb.SharedPerFrame is { } shared)
                    {
                        if (shared.LastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(shared.ScratchData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            _device.UpdateBuffer<byte>(shared.GpuBuffer, shared.ScratchData);
                            shared.LastUpdatedFrameId = frameId;
                        }
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, shared.GpuBuffer);
                        continue;
                    }

                    if (cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.ScratchData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        if (cb.HasUniformInstancedArrays)
                        {
                            ReplicateUniformInstancedArrays(cb.ScratchData!, cb.UniformInstancedArrays!);
                        }
                        _device.UpdateBuffer<byte>(cb.GpuBuffer, cb.ScratchData!);
                        cb.LastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.Frequency == BufferUpdateFrequency.PerDraw)
                {
                    if (cb.HasInstancedDynamicArrays)
                    {
                        if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                        {
                            RefreshInstancedDynamicBufferBaseData(cb, scene, compiledPass, unusedVertexParameter,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameId, frameCtx);
                        }
                        if (skipRingPerDrawBind)
                        {
                            continue;
                        }
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer);
                        continue;
                    }

                    if (cb.SharedShadowLayer is { } slGroup)
                    {
                        if (cb.NeedsFrameRefresh && slGroup.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(slGroup.BaseData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            slGroup.BaseLastUpdatedFrameId = frameId;
                        }
                        // Bound in UpdateStagePerDrawBuffers once the draw's (shadowState, renderingLayerMask) variant is selected.
                        continue;
                    }

                    if (cb.SharedPerDraw is { } sharedPerDraw)
                    {
                        if (sharedPerDraw.NeedsFrameRefresh && sharedPerDraw.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrameCore(sharedPerDraw.BaseData,
                                sharedPerDraw.MergedBuffer, sharedPerDraw.MergedUnifiedBindBuffer, sharedPerDraw.MergedFramePatches,
                                scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter: null);
                            sharedPerDraw.BaseLastUpdatedFrameId = frameId;
                        }
                    }
                    else if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.BaseData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        if (cb.HasUniformInstancedArrays)
                        {
                            ReplicateUniformInstancedArrays(cb.BaseData!, cb.UniformInstancedArrays!);
                        }
                        cb.LastUpdatedFrameId = frameId;
                    }

                    if (skipRingPerDrawBind && CanUseCbRingForInstancedBuffer(cb))
                    {
                        // Will be bound directly from the dynamic ring buffer via SetConstantBufferRange.
                        continue;
                    }
                }

                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer);
            }

            var structured = stage.StructuredBuffers;
            for (int i = 0; i < structured.Length; i++)
            {
                var sb = structured[i];
                var handle = ResolveStructuredBuffer(sb, frameCtx, scene.LinearColorSpace);
                _device.SetStructuredBuffer(kind, sb.Slot, handle);
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                _device.SetTexture(kind, tex.Slot, gpu.Image);
                if (tex.SamplerSlot >= 0)
                {
                    var sampler = ResolveValidSampler(tex.DynamicKind, gpu.Sampler);
                    if (sampler.IsValid)
                    {
                        _device.SetSampler(kind, tex.SamplerSlot, sampler);
                    }
                }
            }

            var samplers = stage.InlineSamplers;
            for (int i = 0; i < samplers.Length; i++)
            {
                var sampler = samplers[i];
                if (sampler.Sampler.IsValid)
                {
                    _device.SetSampler(kind, sampler.Slot, sampler.Sampler);
                }
            }
        }

        private GpuSamplerHandle GetDepthCopyOrPointClampSampler()
        {
            if (_depthCopy.Sampler.IsValid)
            {
                return _depthCopy.Sampler;
            }
            if (!_hdrpPointClampSampler.IsValid)
            {
                _hdrpPointClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            }
            return _hdrpPointClampSampler;
        }

        private GpuSamplerHandle EnsureFallbackLinearWrapSampler()
        {
            if (!_fallbackLinearWrapSampler.IsValid)
            {
                _fallbackLinearWrapSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 0, Anisotropy: 8));
            }
            return _fallbackLinearWrapSampler;
        }

        private GpuSamplerHandle EnsureFallbackShadowCmpSampler()
        {
            if (!_fallbackShadowCmpSampler.IsValid)
            {
                _fallbackShadowCmpSampler = _device.CreateSampler(new PreviewSamplerDesc(
                    FilterMode: 1,
                    WrapMode: 1,
                    Anisotropy: 1,
                    MipBias: 0f,
                    Comparison: true,
                    ComparisonFunc: ShaderPreviewDepth.GEqual,
                    BorderZero: true));
            }
            return _fallbackShadowCmpSampler;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private GpuSamplerHandle ResolveValidSampler(DynamicTextureKind dynamicKind, GpuSamplerHandle candidate)
        {
            if (candidate.IsValid)
            {
                return candidate;
            }

            if (dynamicKind is DynamicTextureKind.MainLightShadowMap
                or DynamicTextureKind.HdrpCascadeShadowAtlas
                or DynamicTextureKind.HdrpPunctualShadowAtlas)
            {
                if (dynamicKind is DynamicTextureKind.HdrpCascadeShadowAtlas or DynamicTextureKind.HdrpPunctualShadowAtlas
                    && _hdrpShadowComparisonSampler.IsValid)
                {
                    return _hdrpShadowComparisonSampler;
                }
                if (_shadowComparisonSampler.IsValid)
                {
                    return _shadowComparisonSampler;
                }
                return EnsureFallbackShadowCmpSampler();
            }

            return EnsureFallbackLinearWrapSampler();
        }

        private void RebindDynamicPerDrawTextures(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            if (!stage.UsesDynamicPerDrawTextures)
            {
                return;
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                if (tex.DynamicKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                    or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask
                    or DynamicTextureKind.DynamicLightmap or DynamicTextureKind.DynamicLightmapDir
                    or DynamicTextureKind.ProbeVolumeSH
                    or DynamicTextureKind.ForwardAddLightCookie or DynamicTextureKind.ForwardAddRadialLut)
                {
                    var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                    _device.SetTexture(kind, tex.Slot, gpu.Image);
                    if (tex.SamplerSlot >= 0)
                    {
                        var sampler = ResolveValidSampler(tex.DynamicKind, gpu.Sampler);
                        if (sampler.IsValid)
                        {
                            _device.SetSampler(kind, tex.SamplerSlot, sampler);
                        }
                    }
                }
            }
        }

        private static readonly ConditionalWeakTable<SceneRenderer, ConcurrentDictionary<(int Slot, DynamicStructuredKind Kind, int DeclaredStride), byte>> ReportedStrideMismatches = new();

        private void ReportStructuredStrideMismatch(in CompiledStructuredBinding sb, string expectedStrides)
        {
            var seen = ReportedStrideMismatches.GetValue(this, static _ => new());
            if (seen.TryAdd((sb.Slot, sb.DynamicKind, sb.DeclaredStride), 0))
            {
                Logger.Warning(
                    $"Structured buffer slot {sb.Slot} ({sb.DynamicKind}) declared stride {sb.DeclaredStride} does not match expected runtime stride [{expectedStrides}]; falling back to static buffer.");
            }
        }

        private GpuBufferHandle ResolveStructuredBuffer(in CompiledStructuredBinding sb, SceneFrameContext frameCtx, bool isLinear = true)
        {
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalLights && _hdrpDirectionalLightsBuffer.IsValid)
            {
                if (sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalLightDataStride or HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17)
                {
                    return GetOrUpdateHdrpDirectionalLightsBuffer(sb.DeclaredStride);
                }
                ReportStructuredStrideMismatch(in sb, $"{HdrpRenderPipelineProvider.DirectionalLightDataStride}/{HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17}");
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalShadowData
                && (_hdrpDirectionalShadowDataBuffer.IsValid || _hdrpDirectionalShadowDataBuffer104.IsValid))
            {
                if (sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalShadowDataStride or HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
                {
                    return GetOrUpdateHdrpDirectionalShadowDataBuffer(sb.DeclaredStride);
                }
                ReportStructuredStrideMismatch(in sb, $"{HdrpRenderPipelineProvider.DirectionalShadowDataStride}/{HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14}");
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpShadowDatas
                && (_hdrpShadowDatasBuffer.IsValid || _hdrpShadowDatasBuffer240.IsValid))
            {
                if (sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.HdShadowDataStride or HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
                {
                    return GetOrUpdateHdrpShadowDatasBuffer(sb.DeclaredStride);
                }
                ReportStructuredStrideMismatch(in sb, $"{HdrpRenderPipelineProvider.HdShadowDataStride}/{HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17}");
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpPunctualLights && frameCtx.IsHdrpScene)
            {
                if (sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.PunctualLightDataStride)
                {
                    return GetOrUpdateHdrpForwardLightDatasBuffer(frameCtx);
                }
                ReportStructuredStrideMismatch(in sb, $"{HdrpRenderPipelineProvider.PunctualLightDataStride}");
            }

            if (frameCtx.Options.UnifiedMode || frameCtx.HasDynamicAdditionalLights)
            {
                switch (sb.DynamicKind)
                {
                    case DynamicStructuredKind.AdditionalLights:
                        if (sb.DeclaredStride == 0 || sb.DeclaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride)
                        {
                            return GetOrUpdateDynamicAdditionalLightsBuffer(frameCtx, sb.DeclaredStride, isLinear);
                        }
                        ReportStructuredStrideMismatch(in sb, $">={UrpRenderPipelineProvider.AdditionalLightBufferStride}");
                        break;
                    case DynamicStructuredKind.ForwardPlusZBins:
                        if (_dynamicForwardPlusZBinSb.IsValid)
                        {
                            if (sb.DeclaredStride is 0 or 16)
                            {
                                return _dynamicForwardPlusZBinSb;
                            }
                            if (sb.DeclaredStride == 4)
                            {
                                if (_dynamicForwardPlusZBinSb4.IsValid)
                                {
                                    return _dynamicForwardPlusZBinSb4;
                                }
                            }
                            ReportStructuredStrideMismatch(in sb, "4/16");
                        }
                        break;
                    case DynamicStructuredKind.ForwardPlusTiles:
                        if (_dynamicForwardPlusTileSb.IsValid)
                        {
                            if (sb.DeclaredStride is 0 or 16)
                            {
                                return _dynamicForwardPlusTileSb;
                            }
                            if (sb.DeclaredStride == 4)
                            {
                                if (_dynamicForwardPlusTileSb4.IsValid)
                                {
                                    return _dynamicForwardPlusTileSb4;
                                }
                            }
                            ReportStructuredStrideMismatch(in sb, "4/16");
                        }
                        break;
                }
            }

            return sb.StaticBuffer;
        }

        private ShaderPreviewRenderer.GpuTexture ResolveCompiledTexture(
            in CompiledTextureBinding tex,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            switch (tex.DynamicKind)
            {
                case DynamicTextureKind.CameraOpaque:
                    return _opaqueCopy;
                case DynamicTextureKind.CameraDepth:
                    return _depthCopy;
                case DynamicTextureKind.CameraDepthArray:
                    return new(_depthArrayCopy, _depthCopy.Sampler);
                case >= DynamicTextureKind.HdrpDBuffer0 and <= DynamicTextureKind.HdrpDBuffer3:
                    return new(_hdrpDBuffer[(int)tex.DynamicKind - (int)DynamicTextureKind.HdrpDBuffer0], _depthCopy.Sampler);
                case DynamicTextureKind.DecalColor:
                case DynamicTextureKind.DecalNormal:
                    return new(_decalTargets[tex.DynamicKind], _depthCopy.Sampler);
                case DynamicTextureKind.MainLightShadowMap:
                    return frameCtx.ShadowActive && _shadowMap.IsValid
                        ? ShadowMapTextureWithComparisonSampler
                        : tex.StaticTexture;
                case DynamicTextureKind.ScreenSpaceShadowMap:
                    if (frameCtx.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid)
                    {
                        return ScreenSpaceShadowTexture;
                    }
                    if (tex.StaticTexture.Image.IsValid)
                    {
                        return tex.StaticTexture;
                    }
                    EnsureFallbackPbrResources();
                    return _fallbackWhiteTex;
                case DynamicTextureKind.ReflectionProbeAtlas:
                    return frameCtx.ReflectionAtlas?.Texture ?? tex.StaticTexture;
                case DynamicTextureKind.GlossyEnvironmentCube:
                    return frameCtx.DefaultSpecCube.Image.IsValid ? frameCtx.DefaultSpecCube : tex.StaticTexture;
                case DynamicTextureKind.SpecCube0:
                    if (drawCtx.SpecCube.Image.IsValid) return drawCtx.SpecCube;
                    if (frameCtx.DefaultSpecCube.Image.IsValid) return frameCtx.DefaultSpecCube;
                    return tex.StaticTexture;
                case DynamicTextureKind.SpecCube1:
                    if (drawCtx.SpecCube1.Image.IsValid) return drawCtx.SpecCube1;
                    if (drawCtx.SpecCube.Image.IsValid) return drawCtx.SpecCube;
                    if (frameCtx.DefaultSpecCube.Image.IsValid) return frameCtx.DefaultSpecCube;
                    return tex.StaticTexture;
                case >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2:
                {
                    int idx = (int)tex.DynamicKind - (int)DynamicTextureKind.UrpDBuffer0;
                    if (idx < _urpDBufferCount && _urpDBuffer[idx].IsValid)
                        return new(_urpDBuffer[idx], _depthCopy.Sampler);
                    if (_decalTargets.TryGetValue(tex.DynamicKind, out var fallbackDb) && fallbackDb.IsValid)
                        return new(fallbackDb, _depthCopy.Sampler);
                    return tex.StaticTexture;
                }
                case DynamicTextureKind.UrpCameraNormals:
                    if (frameCtx.UrpDepthNormalsReady && _urpCameraNormalsTexture.IsValid)
                    {
                        return new(_urpCameraNormalsTexture, _depthCopy.Sampler);
                    }
                    if (tex.StaticTexture.Image.IsValid)
                    {
                        return tex.StaticTexture;
                    }
                    return new(EnsureUrpNeutralCameraNormalsFallback(), EnsureLinearClampSampler());
                case DynamicTextureKind.BuiltInCameraDepthNormals:
                    if (!_warnedMissingDepthNormals)
                    {
                        _warnedMissingDepthNormals = true;
                        Logger.Warning("Built-in shader reads _CameraDepthNormalsTexture without a rendered DepthNormals pass; binding neutral 1x1 fallback.");
                    }
                    if (!_builtinDepthNormalsFallbackTex.Image.IsValid)
                    {
                        var neutral = new ShaderPreviewTexture(
                            Width: 1,
                            Height: 1,
                            MipCount: 1,
                            Format: PreviewTextureFormat.Rgba8Unorm,
                            BytesPerBlock: 4,
                            BlockCompressed: false,
                            Pixels: [128, 128, 0, 0],
                            Filter: 0,
                            Wrap: 1,
                            Anisotropy: 1,
                            MipBias: 0f);
                        _builtinDepthNormalsFallbackTex = GetOrUploadSharedTexture(neutral, "__builtin_depth_normals_fallback", generateMips: false, retainReferenceCache: false);
                    }
                    return new(_builtinDepthNormalsFallbackTex.Image, EnsureLinearClampSampler());
                case DynamicTextureKind.ForwardAddLightCookie:
                    return drawCtx.ForwardAddSpotCookie.Image.IsValid
                        ? drawCtx.ForwardAddSpotCookie
                        : drawCtx.ForwardAddRadialLut.Image.IsValid
                            ? drawCtx.ForwardAddRadialLut
                            : tex.StaticTexture;
                case DynamicTextureKind.ForwardAddRadialLut:
                    return drawCtx.ForwardAddRadialLut.Image.IsValid
                        ? drawCtx.ForwardAddRadialLut
                        : tex.StaticTexture;
                case DynamicTextureKind.UrpRenderingLayers:
                    return frameCtx.UrpRenderingLayersReady && _urpRenderingLayersTexture.IsValid
                        ? new(_urpRenderingLayersTexture, _depthCopy.Sampler)
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureHdrpWhite2D(), _depthCopy.Sampler);
                case DynamicTextureKind.UrpScreenSpaceOcclusion:
                    return frameCtx.UrpSsaoReady && _urpAo.Output.IsValid
                        ? new(_urpAo.Output, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureHdrpWhite2D(), EnsureLinearClampSampler());
                case DynamicTextureKind.Lightmap:
                    return drawCtx.Lightmap is { Color.Image.IsValid: true } lmColor
                        ? lmColor.Color
                        : tex.StaticTexture;
                case DynamicTextureKind.LightmapDir:
                    return drawCtx.Lightmap is { Dir.Image.IsValid: true } lmDir
                        ? lmDir.Dir
                        : tex.StaticTexture;
                case DynamicTextureKind.ShadowMask:
                    return drawCtx.Lightmap is { ShadowMask.Image.IsValid: true } lmMask
                        ? lmMask.ShadowMask
                        : tex.StaticTexture;
                case DynamicTextureKind.DynamicLightmap:
                    return drawCtx.DynamicLightmap is { Color.Image.IsValid: true } dynLmColor
                        ? dynLmColor.Color
                        : tex.StaticTexture;
                case DynamicTextureKind.DynamicLightmapDir:
                    return drawCtx.DynamicLightmap is { Dir.Image.IsValid: true } dynLmDir
                        ? dynLmDir.Dir
                        : tex.StaticTexture;
                case DynamicTextureKind.ProbeVolumeSH:
                    return drawCtx.Lppv is { GpuTexture.Image.IsValid: true } lppv
                        ? lppv.GpuTexture
                        : tex.StaticTexture;
                case DynamicTextureKind.ApvResL0L1Rx:
                    return frameCtx.ApvActive && _apvResL0L1RxTex.IsValid
                        ? new(_apvResL0L1RxTex, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureApvFallbackColor3D(), EnsureLinearClampSampler());
                case DynamicTextureKind.ApvResL1GL1Ry:
                    return frameCtx.ApvActive && _apvResL1GL1RyTex.IsValid
                        ? new(_apvResL1GL1RyTex, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureApvFallbackColor3D(), EnsureLinearClampSampler());
                case DynamicTextureKind.ApvResL1BL1Rz:
                    return frameCtx.ApvActive && _apvResL1BL1RzTex.IsValid
                        ? new(_apvResL1BL1RzTex, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureApvFallbackColor3D(), EnsureLinearClampSampler());
                case DynamicTextureKind.ApvResValidity:
                    return frameCtx.ApvActive && _adaptiveProbeVolume is { IsValid: true, HasValidity: true } && _apvValidityTex.IsValid
                        ? new(_apvValidityTex, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureApvFallbackValidity3D(), EnsureLinearClampSampler());
                case DynamicTextureKind.ApvResSkyOcclusion:
                    return frameCtx.ApvActive && _adaptiveProbeVolume is { IsValid: true, HasSkyOcclusion: true } && _apvSkyOcclusionTex.IsValid
                        ? new(_apvSkyOcclusionTex, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureApvFallbackColor3D(), EnsureLinearClampSampler());
                case DynamicTextureKind.ApvResIndex:
                case DynamicTextureKind.ApvResSkyShadingDirectionIndices:
                    return tex.StaticTexture.Image.IsValid
                        ? tex.StaticTexture
                        : new(EnsureApvFallbackIndex3D(), EnsureLinearClampSampler());
                case DynamicTextureKind.ApvResCellIndices:
                    return tex.StaticTexture.Image.IsValid
                        ? tex.StaticTexture
                        : new(EnsureApvFallbackCellIndices2D(), EnsureLinearClampSampler());
                case DynamicTextureKind.HdrpExposure:
                    return _hdrpExposureTexture.IsValid
                        ? new(_hdrpExposureTexture, _hdrpPointClampSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCubeArray:
                    return frameCtx.HdrpSkyCubeArray.IsValid
                        ? new(frameCtx.HdrpSkyCubeArray, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCube:
                    return frameCtx.HdrpSkyCube.IsValid
                        ? new(frameCtx.HdrpSkyCube, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCascadeShadowAtlas:
                    return frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                        ? new(_hdrpCascadeShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpPunctualShadowAtlas:
                    return frameCtx.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                        ? new(_hdrpPunctualShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpDecalPrepass:
                    return frameCtx.HdrpDecalPrepassActive && _hdrpDecalPrepassTexture.IsValid
                        ? new(_hdrpDecalPrepassTexture, _depthCopy.Sampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCookieAtlas:
                    return _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                        ? new(_hdrpCookieAtlas, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpAmbientOcclusion:
                    return frameCtx.HdrpSsaoReady && _hdrpAo.Output.IsValid
                        ? new(_hdrpAo.Output, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCharlieFgd:
                    return new(GetHdrpCharlieFgdLut(), EnsureLinearClampSampler());
                case DynamicTextureKind.HdrpColorPyramid:
                    return frameCtx.HdrpColorPyramidReady && _hdrpColorPyramid.IsValid
                        ? new(_hdrpColorPyramid, EnsureLinearClampSampler())
                        : _opaqueCopy.Image.IsValid ? _opaqueCopy
                        : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                        : new(EnsureHdrpWhite2D(), EnsureLinearClampSampler());
                case DynamicTextureKind.HdrpColorPyramidArray:
                    return frameCtx.HdrpColorPyramidReady && _hdrpColorPyramidArray.IsValid
                        ? new(_hdrpColorPyramidArray, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                        : new(EnsureHdrpFallback2DArray(), EnsureLinearClampSampler());
                case DynamicTextureKind.HdrpDepthPyramid:
                    return frameCtx.HdrpDepthPyramidReady && _hdrpDepthPyramid.IsValid
                        ? new(_hdrpDepthPyramid, GetDepthCopyOrPointClampSampler())
                        : _depthCopy.Image.IsValid
                            ? new(_depthCopy.Image, GetDepthCopyOrPointClampSampler())
                            : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                            : new(EnsureHdrpWhite2D(), GetDepthCopyOrPointClampSampler());
                case DynamicTextureKind.HdrpDepthPyramidArray:
                    return frameCtx.HdrpDepthPyramidReady && _hdrpDepthPyramidArray.IsValid
                        ? new(_hdrpDepthPyramidArray, GetDepthCopyOrPointClampSampler())
                        : _depthArrayCopy.IsValid
                            ? new(_depthArrayCopy, GetDepthCopyOrPointClampSampler())
                            : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                            : new(EnsureHdrpFallback2DArray(), GetDepthCopyOrPointClampSampler());
                case DynamicTextureKind.HdrpNormalBuffer:
                    return frameCtx.HdrpNormalBufferReady && _hdrpNormalBuffer.IsValid
                        ? new(_hdrpNormalBuffer, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                        : new(EnsureHdrpWhite2D(), EnsureLinearClampSampler());
                case DynamicTextureKind.HdrpNormalBufferArray:
                    return frameCtx.HdrpNormalBufferReady && _hdrpNormalBufferArray.IsValid
                        ? new(_hdrpNormalBufferArray, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                        : new(EnsureHdrpFallback2DArray(), EnsureLinearClampSampler());
                case DynamicTextureKind.HdrpMotionVectors:
                    return frameCtx.HdrpMotionVectorsReady && _hdrpMotionVectorsTexture.IsValid
                        ? new(_hdrpMotionVectorsTexture, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                        : new(EnsureHdrpWhite2D(), EnsureLinearClampSampler());
                case DynamicTextureKind.HdrpMotionVectorsArray:
                    return frameCtx.HdrpMotionVectorsReady && _hdrpMotionVectorsArray.IsValid
                        ? new(_hdrpMotionVectorsArray, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid ? tex.StaticTexture
                        : new(EnsureHdrpFallback2DArray(), EnsureLinearClampSampler());
                default:
                    return tex.StaticTexture;
            }
        }
    }
}
