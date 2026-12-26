using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        // --- Half-Res SSAO ---
        private GpuTextureHandle _hdrpAoScratch;
        private GpuTextureHandle _urpAoScratch;
        private GpuTextureHandle _hdrpAoTexture;
        private GpuTextureHandle _urpAoTexture;
        private GpuTextureHandle _hdrpBlack2DArray;
        private int _hdrpAoWidth;
        private int _hdrpAoHeight;
        private int _urpAoWidth;
        private int _urpAoHeight;
        private int _urpAoScratchWidth;
        private int _urpAoScratchHeight;
        private GpuGraphicsPipelineHandle _hdrpSsaoPipeline;
        private GpuGraphicsPipelineHandle _hdrpSsaoBlurPipeline;
        private GpuGraphicsPipelineHandle _urpSsaoPipeline;
        private GpuGraphicsPipelineHandle _urpSsaoBlurPipeline;
        private GpuBufferHandle _hdrpSsaoCb;
        private GpuBufferHandle _hdrpLitScreenCb;
        private GpuBufferHandle _hdrpLitDepthCb;

        private static bool IsHdrpSsaoActive(SceneFrameContext frameCtx) =>
            frameCtx.IsHdrpScene
            && frameCtx.HasHdrpVolumeState
            && frameCtx.HdrpVolumeState.AmbientOcclusion.Intensity > 0.001f;

        private void EnsureSsaoResources(int width, int height)
        {
            EnsureHdrpExposureTexture();
            if (!_hdrpSsaoCb.IsValid)
            {
                _hdrpSsaoCb = _device.CreateBuffer<HdrpSsaoCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_hdrpSsaoCb, GpuMemoryCategory.ConstantBuffers);
            }

            int halfW = Math.Max(1, width / 2);
            int halfH = Math.Max(1, height / 2);
            if (!_hdrpAoTexture.IsValid || _hdrpAoWidth != halfW || _hdrpAoHeight != halfH)
            {
                ReleaseTexture(_hdrpAoScratch);
                ReleaseTexture(_hdrpAoTexture);
                _hdrpAoScratch = _device.CreateTexture(new PreviewTextureDesc(
                    Width: halfW,
                    Height: halfH,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(_hdrpAoScratch, GpuMemoryCategory.ComputeResources);
                _hdrpAoTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: halfW,
                    Height: halfH,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray,
                    ArraySize: 1));
                _device.TagTextureCategory(_hdrpAoTexture, GpuMemoryCategory.ComputeResources);
                _hdrpAoWidth = halfW;
                _hdrpAoHeight = halfH;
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
            if (!IsHdrpSsaoActive(frameCtx) || !_depthTexture.IsValid)
            {
                frameCtx.HdrpSsaoReady = false;
                return;
            }

            EnsureSsaoResources(frameCtx.Width, frameCtx.Height);
            if (!_hdrpSsaoPipeline.IsValid)
                _hdrpSsaoPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.Ssao.Value);
            if (!_hdrpSsaoBlurPipeline.IsValid)
                _hdrpSsaoBlurPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.SsaoBlur.Value);

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!Mat4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                frameCtx.HdrpSsaoReady = false;
                return;
            }

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float projScale = 0.5f * frameCtx.Height * MathF.Abs(frameCtx.RenderProjection.M22);
            if (!float.IsFinite(projScale) || projScale <= 1e-4f)
            {
                projScale = 0.5f * frameCtx.Height;
            }

            var ao = frameCtx.HdrpVolumeState.AmbientOcclusion;
            float radius = float.IsFinite(ao.Radius) && ao.Radius > 0.05f ? Math.Clamp(ao.Radius, 0.1f, 10f) : 2.0f;
            // HDRP expresses the radius in pixels at 960 x 540. The shader samples full-resolution depth.
            float resolutionScale = MathF.Sqrt((_hdrpAoWidth * (float)_hdrpAoHeight) / (960f * 540f));
            float maxRadiusPx = 2f * MathF.Max(16f, ao.MaximumRadiusInPixels * resolutionScale);
            float intensity = Math.Clamp(ao.Intensity, 0f, 4f);

            var cb = new HdrpSsaoCb
            {
                InvViewProj = invVp,
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(projScale, radius, maxRadiusPx, intensity),
                Params1 = new Vec4(1f / _hdrpAoWidth, 1f / _hdrpAoHeight, 25f, isOrtho ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpSsaoCb>(_hdrpSsaoCb, [cb]);

            // Store occlusion and depth together so the bilateral filter needs one texture read per tap.
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpAoScratch,
                DepthTarget: default,
                Pipeline: _hdrpSsaoPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpAoWidth,
                ViewportHeight: _hdrpAoHeight));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Filter only the occlusion mask, before shading the material.
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpAoTexture,
                DepthTarget: default,
                Pipeline: _hdrpSsaoBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpAoWidth,
                ViewportHeight: _hdrpAoHeight,
                RenderTargetArraySlice: 0,
                RenderTargetMipSlice: 0));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpAoScratch);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.HdrpSsaoReady = true;
        }

        private void EnsureUrpSsaoResources(int width, int height, bool downsample, out GpuTextureHandle scratchTarget)
        {
            EnsureSsaoResources(width, height);
            if (!_urpSsaoPipeline.IsValid)
                _urpSsaoPipeline = CreateFullscreenEffectPipeline(SceneRendererBuiltinShaders.HdrpSsaoPs);
            if (!_urpSsaoBlurPipeline.IsValid)
                _urpSsaoBlurPipeline = CreateFullscreenEffectPipeline(SceneRendererBuiltinShaders.HdrpSsaoBlurPs);
            int targetW = downsample ? Math.Max(1, width / 2) : Math.Max(1, width);
            int targetH = downsample ? Math.Max(1, height / 2) : Math.Max(1, height);
            if (!_urpAoTexture.IsValid || _urpAoWidth != targetW || _urpAoHeight != targetH)
            {
                ReleaseTexture(_urpAoTexture);
                _urpAoTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: targetW,
                    Height: targetH,
                    Format: PreviewTextureFormat.R8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(_urpAoTexture, GpuMemoryCategory.ComputeResources);
                _urpAoWidth = targetW;
                _urpAoHeight = targetH;
            }

            if (targetW == _hdrpAoWidth && targetH == _hdrpAoHeight && _hdrpAoScratch.IsValid)
            {
                scratchTarget = _hdrpAoScratch;
                return;
            }

            if (!_urpAoScratch.IsValid || _urpAoScratchWidth != targetW || _urpAoScratchHeight != targetH)
            {
                ReleaseTexture(_urpAoScratch);
                _urpAoScratch = _device.CreateTexture(new PreviewTextureDesc(
                    Width: targetW,
                    Height: targetH,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(_urpAoScratch, GpuMemoryCategory.ComputeResources);
                _urpAoScratchWidth = targetW;
                _urpAoScratchHeight = targetH;
            }
            scratchTarget = _urpAoScratch;
        }

        private void ReleaseAmbientOcclusionTargets()
        {
            ReleaseTexture(_hdrpAoScratch);
            ReleaseTexture(_urpAoScratch);
            ReleaseTexture(_hdrpAoTexture);
            ReleaseTexture(_urpAoTexture);
            _hdrpAoScratch = default;
            _urpAoScratch = default;
            _hdrpAoTexture = default;
            _urpAoTexture = default;
            _hdrpAoWidth = 0;
            _hdrpAoHeight = 0;
            _urpAoWidth = 0;
            _urpAoHeight = 0;
            _urpAoScratchWidth = 0;
            _urpAoScratchHeight = 0;
        }

        private void RenderUrpSsao(SceneFrameContext frameCtx, Scene3DUrpRendererSettings urpSettings)
        {
            if (frameCtx.IsHdrpScene || !urpSettings.SsaoEnabled || urpSettings.SsaoIntensity <= 0.001f || !_depthTexture.IsValid)
            {
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                return;
            }

            EnsureUrpSsaoResources(frameCtx.Width, frameCtx.Height, urpSettings.SsaoDownsample, out var scratchTarget);

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!Mat4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                return;
            }

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float projScale = 0.5f * frameCtx.Height * MathF.Abs(frameCtx.RenderProjection.M22);
            if (!float.IsFinite(projScale) || projScale <= 1e-4f)
            {
                projScale = 0.5f * frameCtx.Height;
            }

            float radius = float.IsFinite(urpSettings.SsaoRadius) && urpSettings.SsaoRadius > 0.02f
                ? Math.Clamp(urpSettings.SsaoRadius, 0.05f, 10f)
                : 0.35f;
            float maxRadiusPx = urpSettings.SsaoDownsample ? 40f : 80f;
            float intensity = Math.Clamp(urpSettings.SsaoIntensity, 0f, 4f);

            // Hemisphere occlusion pass (downsampled or full-res per SsaoDownsample; inverse AO: 0=open, 1=occluded)
            var ssaoCb = new HdrpSsaoCb
            {
                InvViewProj = invVp,
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(projScale, radius, maxRadiusPx, intensity),
                Params1 = new Vec4(1f / _urpAoWidth, 1f / _urpAoHeight, -25f, isOrtho ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpSsaoCb>(_hdrpSsaoCb, [ssaoCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: scratchTarget,
                DepthTarget: default,
                Pipeline: _urpSsaoPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _urpAoWidth,
                ViewportHeight: _urpAoHeight));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Depth-aware bilateral blur into _urpAoTexture (Texture2D R8Unorm, negative Params1.z => URP direct AO: 1=open, 0=occluded)
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _urpAoTexture,
                DepthTarget: default,
                Pipeline: _urpSsaoBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _urpAoWidth,
                ViewportHeight: _urpAoHeight));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, scratchTarget);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.UrpSsaoReady = true;
            frameCtx.UrpSsaoDirectLightingStrength = float.IsFinite(urpSettings.SsaoDirectLightingStrength)
                ? Math.Clamp(urpSettings.SsaoDirectLightingStrength, 0f, 1f)
                : 0.25f;
        }
    }
}
