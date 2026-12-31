#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxSsaoCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 208;
            public Mat4 InvViewProj;
            public Vec4 ScreenSize;
            public Vec4 Params0;
            public Vec4 Params1;
            public Vec4 ModeParams;
            public Vec4 WeightParams;
            public Mat4 ViewMatrix;
        }

        private SceneOcclusionTargets _hdrpAo;
        private SceneOcclusionTargets _urpAo;
        private GpuTextureHandle _hdrpBlack2DArray;
        private GpuGraphicsPipelineHandle _hdrpSsaoPipeline;
        private GpuGraphicsPipelineHandle _hdrpSsaoBlurPipeline;
        private GpuGraphicsPipelineHandle _urpSsaoPipeline;
        private GpuGraphicsPipelineHandle _urpSsaoBlurPipeline;
        private GpuBufferHandle _hdrpSsaoCb;
        private GpuBufferHandle _hdrpLitScreenCb;
        private GpuBufferHandle _hdrpLitDepthCb;
        private bool _hdrpAoReadyLastFrame;
        private bool _urpAoReadyLastFrame;

        private static bool IsHdrpSsaoActive(SceneFrameContext frameCtx) =>
            frameCtx.IsHdrpScene
            && frameCtx.HasHdrpVolumeState
            && float.IsFinite(frameCtx.HdrpVolumeState.AmbientOcclusion.Intensity)
            && frameCtx.HdrpVolumeState.AmbientOcclusion.Intensity > 0f;

        private void EnsureSsaoConstants()
        {
            EnsureHdrpExposureTexture();
            if (!_hdrpSsaoCb.IsValid)
            {
                _hdrpSsaoCb = _device.CreateBuffer<PostFxSsaoCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_hdrpSsaoCb, GpuMemoryCategory.ConstantBuffers);
            }
        }

        private void DrawHdrpLitDepth(SceneFrameContext frame, CancellationToken token)
        {
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frame.SceneLighting, frame.Width, frame.Height);
            var bindings = default(PassBindState);
            foreach (ref readonly var item in CollectionsMarshal.AsSpan(_opaqueLinearScratch))
            {
                if (!item.IsFallbackPbr) continue;
                token.ThrowIfCancellationRequested();
                var material = GetFallbackMaterialByKey(item.MaterialKey);
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool alphaClip = material.Data.AlphaMode == 1 || material.Data.AutoAlphaClip;
                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                var cull = material.DoubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back;
                var pipeline = GetFallbackShadowCasterPipeline(alphaClip, cull, !IsMirroredTransform(item.WorldUnity), layout, cameraDepth: true);
                if (!bindings.HasPipeline || bindings.LastPipeline != pipeline)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(default, _depthTexture, pipeline, vpX, vpY, vpW, vpH));
                    bindings.HasPipeline = true;
                    bindings.LastPipeline = pipeline;
                }
                BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindings);
                var cb = new ShadowCasterCb
                {
                    LightViewProj = frame.ViewProj,
                    ObjectToWorld = item.WorldUnity,
                    UvScaleOffset = material.Data.UvScaleOffset,
                    Cutoff = new Vec4(material.Data.AlphaCutoff, material.Data.BaseColorLinear.W, 0f, 0f)
                };
                if (!_hdrpLitDepthCb.IsValid)
                {
                    _hdrpLitDepthCb = _device.CreateBuffer<ShadowCasterCb>([cb], PreviewBufferKind.Constant, mutable: true);
                    _device.TagBufferCategory(_hdrpLitDepthCb, GpuMemoryCategory.ConstantBuffers);
                }
                else
                    _device.UpdateBuffer<ShadowCasterCb>(_hdrpLitDepthCb, [cb]);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _hdrpLitDepthCb);
                if (alphaClip)
                {
                    var tex = material.BaseMap.Image.IsValid ? material.BaseMap : _fallbackWhiteTex;
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _hdrpLitDepthCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterBaseMapSlot, tex.Image);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterLinearSamplerSlot,
                        material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler);
                }
                _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
            }
        }

        private void PrepareHdrpLitScreen(SceneFrameContext frame)
        {
            Span<Vec4> cb = stackalloc Vec4[22];
            FillHdrpScreenLighting(cb[..8], frame, skyOnlyPass: false);
            cb[8] = new Vec4(frame.Width, frame.Height, 1f / frame.Width, 1f / frame.Height);
            cb[9] = HdrpDeferredLighting.ViewForward(frame.View, frame.RenderProjection);
            var fog = frame.HdrpFog;
            cb[10] = fog.Enabled
                ? new Vec4(fog.HeightFogBaseHeightRWS, fog.HeightFogExponents.X, fog.HeightFogExponents.Y, fog.HeightFogBaseExtinction)
                : default;
            cb[11] = fog.Enabled && !frame.AdvancedPostFx.HasVolumetricFog
                ? new Vec4(fog.FogColor.X * frame.HdrpExposureMultiplier, fog.FogColor.Y * frame.HdrpExposureMultiplier,
                    fog.FogColor.Z * frame.HdrpExposureMultiplier, fog.MaxFogDistance)
                : default;
            cb[12] = new Vec4(frame.HdrpAutoExposureActive ? frame.HdrpInverseExposureMultiplier : 0f, 0f, 0f, 0f);
            cb[13..].Clear();
            if (frame.PlanarReflectionReady && frame.ActivePlanarProbe is { } probe)
            {
                MemoryMarshal.Write(MemoryMarshal.AsBytes(cb[13..17]), in frame.PlanarReflViewProj);
                cb[17] = new Vec4(probe.PlaneOriginUnity, probe.PlaneThickness);
                cb[18] = new Vec4(Vec3.Normalize(probe.PlaneNormalUnity), probe.Intensity);
                cb[19] = new Vec4(Vec3.Normalize(probe.PlaneRightUnity), probe.HalfExtents.X);
                cb[20] = new Vec4(Vec3.Normalize(probe.PlaneForwardUnity), probe.HalfExtents.Y);
                var projection = frame.RenderProjection;
                cb[12].Y = projection.M33;
                cb[12].Z = projection.M43;
                cb[12].W = projection.M34;
                cb[21] = new Vec4(probe.BlendDistance, probe.Weight, _planarReflSize, 2f * MathF.Atan(1f / MathF.Abs(projection.M22)));
            }
            if (!_hdrpLitScreenCb.IsValid)
            {
                _hdrpLitScreenCb = _device.CreateBuffer<Vec4>(cb, PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_hdrpLitScreenCb, GpuMemoryCategory.ConstantBuffers);
            }
            else
                _device.UpdateBuffer<Vec4>(_hdrpLitScreenCb, cb);
            frame.HdrpLitScreenActive = true;
        }

        private void RenderHdrpSsao(SceneFrameContext frameCtx)
        {
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.Ssao) || !IsHdrpSsaoActive(frameCtx) || !_depthTexture.IsValid)
            {
                frameCtx.HdrpSsaoReady = false;
                _hdrpAoReadyLastFrame = false;
                return;
            }

            frameCtx.HdrpSsaoReady = false;
            _hdrpAoReadyLastFrame = false;
            EnsureSsaoConstants();
            _hdrpAo.Ensure(_device, Math.Max(1, frameCtx.Width / 2), Math.Max(1, frameCtx.Height / 2), hdrp: true);
            if (!_hdrpSsaoPipeline.IsValid)
                _hdrpSsaoPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.Ssao.Value);
            if (!_hdrpSsaoBlurPipeline.IsValid)
                _hdrpSsaoBlurPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.SsaoBlur.Value);

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!Mat4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                frameCtx.HdrpSsaoReady = false;
                _hdrpAoReadyLastFrame = false;
                return;
            }

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            bool isReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            float projScale = 0.5f * frameCtx.Height * MathF.Abs(frameCtx.RenderProjection.M22);
            if (!float.IsFinite(projScale) || projScale <= 1e-4f)
            {
                projScale = 0.5f * frameCtx.Height;
            }

            var ao = frameCtx.HdrpVolumeState.AmbientOcclusion;
            float radius = float.IsFinite(ao.Radius) && ao.Radius > 0f ? ao.Radius : 2.0f;
            float resolutionScale = MathF.Sqrt((_hdrpAo.Width * (float)_hdrpAo.Height) / (960f * 540f));
            float maxRadiusPx = ao.MaximumRadiusInPixels > 0 ? 2f * MathF.Max(16f, ao.MaximumRadiusInPixels * resolutionScale) : 0f;
            float intensity = float.IsFinite(ao.Intensity) && ao.Intensity > 0f ? ao.Intensity : 0f;
            int stepCount = ao.StepCount > 0 ? ao.StepCount : 6;
            bool useNormals = ao.Source == 1 && frameCtx.HdrpNormalBufferReady && _hdrpNormalBuffer.IsValid;
            var normalsTex = useNormals ? _hdrpNormalBuffer : EnsurePostFxWhite2D();

            var cb = new PostFxSsaoCb
            {
                InvViewProj = invVp,
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(projScale, radius, maxRadiusPx, intensity),
                Params1 = new Vec4(1f / _hdrpAo.Width, 1f / _hdrpAo.Height, 25f, isOrtho ? 1f : 0f),
                ModeParams = new Vec4(stepCount, useNormals ? 1f : 0f, ao.UseGtao ? 1f : 0f, isReversedZ ? 1f : 0f),
                WeightParams = new Vec4(
                    float.IsFinite(ao.DirectLightingStrength) ? Math.Clamp(ao.DirectLightingStrength, 0f, 1f) : 0f,
                    1f,
                    float.IsFinite(ao.SpecularOcclusion) ? Math.Clamp(ao.SpecularOcclusion, 0f, 1f) : 1f,
                    2f),
                ViewMatrix = relView
            };
            _device.UpdateBuffer<PostFxSsaoCb>(_hdrpSsaoCb, [cb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpAo.Scratch,
                DepthTarget: default,
                Pipeline: _hdrpSsaoPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpAo.Width,
                ViewportHeight: _hdrpAo.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, normalsTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpAo.Output,
                DepthTarget: default,
                Pipeline: _hdrpSsaoBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpAo.Width,
                ViewportHeight: _hdrpAo.Height,
                RenderTargetArraySlice: 0,
                RenderTargetMipSlice: 0));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpAo.Scratch);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.HdrpSsaoReady = true;
            _hdrpAoReadyLastFrame = true;
        }

        private void EnsureUrpSsaoResources(int width, int height, bool downsample, out GpuTextureHandle scratchTarget)
        {
            EnsureSsaoConstants();
            if (!_urpSsaoPipeline.IsValid)
                _urpSsaoPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.Ssao.Value);
            if (!_urpSsaoBlurPipeline.IsValid)
                _urpSsaoBlurPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.SsaoBlur.Value);
            int targetW = downsample ? Math.Max(1, width / 2) : Math.Max(1, width);
            int targetH = downsample ? Math.Max(1, height / 2) : Math.Max(1, height);
            _urpAo.Ensure(_device, targetW, targetH, hdrp: false);
            scratchTarget = _urpAo.Scratch;
        }

        private void ReleaseAmbientOcclusionTargets()
        {
            _hdrpAoReadyLastFrame = false;
            _urpAoReadyLastFrame = false;
            try { _hdrpAo.Release(_device); }
            finally { _urpAo.Release(_device); }
        }

        private void RenderUrpSsao(SceneFrameContext frameCtx, Scene3DUrpRendererSettings urpSettings)
        {
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.Ssao)
                || frameCtx.IsHdrpScene
                || !urpSettings.SsaoEnabled
                || !float.IsFinite(urpSettings.SsaoIntensity)
                || urpSettings.SsaoIntensity <= 0f
                || !_depthTexture.IsValid)
            {
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                _urpAoReadyLastFrame = false;
                return;
            }

            frameCtx.UrpSsaoReady = false;
            frameCtx.UrpSsaoDirectLightingStrength = 0f;
            _urpAoReadyLastFrame = false;
            EnsureUrpSsaoResources(frameCtx.Width, frameCtx.Height, urpSettings.SsaoDownsample, out var scratchTarget);

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!Mat4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                _urpAoReadyLastFrame = false;
                return;
            }

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            bool isReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            float projScale = 0.5f * frameCtx.Height * MathF.Abs(frameCtx.RenderProjection.M22);
            if (!float.IsFinite(projScale) || projScale <= 1e-4f)
            {
                projScale = 0.5f * frameCtx.Height;
            }

            float radius = float.IsFinite(urpSettings.SsaoRadius) && urpSettings.SsaoRadius > 0f
                ? urpSettings.SsaoRadius
                : 0.35f;
            float maxRadiusPx = 0f;
            float intensity = float.IsFinite(urpSettings.SsaoIntensity) && urpSettings.SsaoIntensity > 0f
                ? urpSettings.SsaoIntensity
                : 0f;
            int stepCount = urpSettings.SsaoSampleCount > 0 ? urpSettings.SsaoSampleCount : 8;
            bool useNormals = urpSettings.SsaoSource == 1 && frameCtx.UrpDepthNormalsReady && _urpCameraNormalsTexture.IsValid;
            var normalsTex = useNormals ? _urpCameraNormalsTexture : EnsurePostFxWhite2D();
            float directStrength = float.IsFinite(urpSettings.SsaoDirectLightingStrength)
                ? Math.Clamp(urpSettings.SsaoDirectLightingStrength, 0f, 1f)
                : 0.25f;

            var ssaoCb = new PostFxSsaoCb
            {
                InvViewProj = invVp,
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(projScale, radius, maxRadiusPx, intensity),
                Params1 = new Vec4(1f / _urpAo.Width, 1f / _urpAo.Height, -25f, isOrtho ? 1f : 0f),
                ModeParams = new Vec4(stepCount, useNormals ? 1f : 0f, 0f, isReversedZ ? 1f : 0f),
                WeightParams = new Vec4(directStrength, 1f, 1f, 0f),
                ViewMatrix = relView
            };
            _device.UpdateBuffer<PostFxSsaoCb>(_hdrpSsaoCb, [ssaoCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: scratchTarget,
                DepthTarget: default,
                Pipeline: _urpSsaoPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _urpAo.Width,
                ViewportHeight: _urpAo.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, normalsTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _urpAo.Output,
                DepthTarget: default,
                Pipeline: _urpSsaoBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _urpAo.Width,
                ViewportHeight: _urpAo.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, scratchTarget);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.UrpSsaoReady = true;
            frameCtx.UrpSsaoDirectLightingStrength = directStrength;
            _urpAoReadyLastFrame = true;
        }
    }
}
