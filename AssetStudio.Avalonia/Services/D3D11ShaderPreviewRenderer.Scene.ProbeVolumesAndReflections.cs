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
        private GpuGraphicsPipelineHandle _advSsrPipeline;
        private GpuBufferHandle _advSsrCb;
        private bool _advSsrInitialized;

        private GpuGraphicsPipelineHandle _advApvApplyPipeline;
        private GpuBufferHandle _advApvApplyCb;
        private GpuBufferHandle _hdrpLitApvCb;
        private GpuTextureHandle _apvShL0Tex;
        private GpuTextureHandle _apvShL1XTex;
        private GpuTextureHandle _apvShL1YTex;
        private GpuTextureHandle _apvShL1ZTex;
        private long _apvUploadedGeneration = -1;
        private bool _advApvInitialized;

        // --- 5B. Adaptive Probe Volume (APV) Spatial 3D SH Brick Pass ---

        private void PrepareHdrpLitApv(AdaptiveProbeVolumeData apv, float exposure)
        {
            EnsureAdaptiveProbeVolumeResources(apv);
            var size = apv.WorldMaxUnity - apv.WorldMinUnity;
            ReadOnlySpan<Vec4> cb =
            [
                new Vec4(apv.WorldMinUnity, apv.Intensity * exposure),
                new Vec4(Vec3.One / size, 0f),
                new Vec4(0.5f / apv.GridX, 0.5f / apv.GridY, 0.5f / apv.GridZ, 0f)
            ];
            if (!_hdrpLitApvCb.IsValid)
                _hdrpLitApvCb = _device.CreateBuffer<Vec4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<Vec4>(_hdrpLitApvCb, cb);
        }

        private void BindHdrpLitApv()
        {
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 5, _hdrpLitApvCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 16, _apvShL0Tex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 17, _apvShL1XTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 18, _apvShL1YTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 19, _apvShL1ZTex);
            LastFrameApvActive = true;
        }

        private void EnsureAdaptiveProbeVolumeResources(AdaptiveProbeVolumeData apv)
        {
            if (_apvUploadedGeneration == _adaptiveProbeVolumeGeneration && _apvShL0Tex.IsValid)
            {
                return;
            }

            ReleaseTexture(_apvShL0Tex);
            ReleaseTexture(_apvShL1XTex);
            ReleaseTexture(_apvShL1YTex);
            ReleaseTexture(_apvShL1ZTex);

            _apvShL0Tex = CreateApvBandTexture3D(apv, apv.L0);
            _apvShL1XTex = CreateApvBandTexture3D(apv, apv.L1X);
            _apvShL1YTex = CreateApvBandTexture3D(apv, apv.L1Y);
            _apvShL1ZTex = CreateApvBandTexture3D(apv, apv.L1Z);
            _apvUploadedGeneration = _adaptiveProbeVolumeGeneration;
        }

        private GpuTextureHandle CreateApvBandTexture3D(AdaptiveProbeVolumeData apv, Vec3[] band)
        {
            var packed = apv.PackBandAsRgba16F(band);
            var bytes = MemoryMarshal.AsBytes(packed.AsSpan());
            int rowPitch = checked(apv.GridX * 8);
            int slicePitch = checked(rowPitch * apv.GridY);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: bytes.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
            return _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: apv.GridX,
                    Height: apv.GridY,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: apv.GridZ),
                bytes,
                [sub]);
        }

        private void RenderAdaptiveProbeVolumePass(SceneFrameContext frameCtx)
        {
            if (!frameCtx.ApvActive || _adaptiveProbeVolume is not { IsValid: true, HasSpatialVariation: true } apv)
            {
                return;
            }

            EnsureFullscreenPostPipelines();
            if (!_advApvInitialized)
            {
                _advApvApplyPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdaptiveProbeVolumeApplyPsBytecode);
                _advApvApplyCb = _device.CreateBuffer<ApvApplyCb>([default], PreviewBufferKind.Constant, mutable: true);
                _advApvInitialized = true;
            }
            EnsureAdaptiveProbeVolumeResources(apv);
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            var size = apv.WorldMaxUnity - apv.WorldMinUnity;
            var invSize = new Vec3(
                1f / MathF.Max(size.X, 1e-4f),
                1f / MathF.Max(size.Y, 1e-4f),
                1f / MathF.Max(size.Z, 1e-4f));
            float exposureScale = (frameCtx.IsHdrpScene ? frameCtx.HdrpExposureMultiplier : 1f) * 0.62f;

            var cb = new ApvApplyCb
            {
                InvViewProj = frameCtx.InvViewProj,
                VolumeMinAndStrength = new Vec4(apv.WorldMinUnity, apv.Intensity),
                VolumeInvSizeAndExposure = new Vec4(invSize, exposureScale),
                BaseShAr = frameCtx.ApvBaseSh.ShAr,
                BaseShAg = frameCtx.ApvBaseSh.ShAg,
                BaseShAb = frameCtx.ApvBaseSh.ShAb,
                CameraPos = new Vec4(frameCtx.Eye, 0f),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height)
            };
            _device.UpdateBuffer<ApvApplyCb>(_advApvApplyCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advApvApplyPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ApvApplyCb.Slot, _advApvApplyCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _apvShL0Tex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, _apvShL1XTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, _apvShL1YTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, _apvShL1ZTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameApvActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5C. Screen-Space Reflections (SSR) ---

        private void EnsureAdvancedSsrResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advSsrInitialized)
            {
                return;
            }
            _advSsrPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedSsrPsBytecode);
            _advSsrCb = _device.CreateBuffer<AdvancedSsrCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advSsrInitialized = true;
        }

        private void RenderAdvancedSsrPass(SceneFrameContext frameCtx)
        {
            var ssr = frameCtx.AdvancedPostFx.ScreenSpaceReflection;
            if (!ssr.IsActive)
            {
                return;
            }

            EnsureAdvancedSsrResources();
            var ssrInputs = ResolveSsrSceneInputs(frameCtx, ssr.MinSmoothness);
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float defaultSmoothness = ssrInputs.ResolvedDefaultSmoothness;
            var cb = new AdvancedSsrCb
            {
                InvViewProj = frameCtx.InvViewProj,
                ViewProj = frameCtx.ViewProj,
                CameraPos = new Vec4(frameCtx.Eye, isOrtho ? 1f : 0f),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(
                    Math.Clamp(ssr.MaxRaySteps, 8, 64),
                    Math.Clamp(ssr.ObjectThickness, 0.02f, 2f),
                    Math.Clamp(ssr.MinSmoothness, 0f, 1f),
                    Math.Clamp(MathF.Max(ssr.SmoothnessFadeStart, ssr.MinSmoothness + 1e-3f), 0.001f, 1f)),
                Params1 = new Vec4(
                    Math.Clamp(ssr.ScreenFadeDistance, 0.02f, 0.5f),
                    Math.Clamp(ssr.MaxRayDistance, 1f, 250f),
                    ssrInputs.TemporalStabilityWeight,
                    Math.Clamp(ssr.Intensity, 0f, 2f)),
                SkyAndDefault = new Vec4(frameCtx.AmbientSkyLinear, defaultSmoothness)
            };
            _device.UpdateBuffer<AdvancedSsrCb>(_advSsrCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advSsrPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedSsrCb.Slot, _advSsrCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, ssrInputs.HiZDepthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, ssrInputs.NormalRoughnessTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            if (ssrInputs.TemporalHistoryTexture.IsValid)
            {
                _device.CopyColor(_target, ssrInputs.TemporalHistoryTexture, resolveMultisample: false);
                _ssrHistoryValid = true;
            }
            LastFrameSsrActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }
    }
}
