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
        private const int MaxHdrpBloomMipCount = 16;
        private int _bloomMipCount;
        private bool _bloomHdrp;

        // --- Bloom ---
        private readonly GpuTextureHandle[] _hdrpBloomDown = new GpuTextureHandle[MaxHdrpBloomMipCount];
        private readonly GpuTextureHandle[] _hdrpBloomUp = new GpuTextureHandle[MaxHdrpBloomMipCount - 1];
        private readonly int[] _hdrpBloomWidths = new int[MaxHdrpBloomMipCount];
        private readonly int[] _hdrpBloomHeights = new int[MaxHdrpBloomMipCount];
        private int _hdrpBloomBaseWidth;
        private int _hdrpBloomBaseHeight;
        private GpuGraphicsPipelineHandle _hdrpBloomPrefilterPipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomDownsamplePipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomFilterPipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomUpsamplePipeline;
        private GpuBufferHandle _hdrpBloomCb;
        private GpuTextureHandle _hdrpBlack2D;
        private bool _hdrpBloomPipelinesInitialized;

        internal static void ComputeHdrpBloomThresholdCurve(float gammaThreshold, out float linearThreshold, out Vec3 curve, bool hdrp = true)
        {
            float t = float.IsFinite(gammaThreshold) ? MathF.Max(0f, gammaThreshold) : 0f;
            linearThreshold = t <= 0.04045f
                ? t / 12.92f
                : hdrp && t > 1f ? MathF.Pow(t, 2.2f) : MathF.Pow((t + 0.055f) / 1.055f, 2.4f);
            float knee = linearThreshold * 0.5f + 1e-5f;
            curve = new Vec3(linearThreshold - knee, 2f * knee, 0.25f / knee);
        }

        internal static int ComputeHdrpBloomMipCount(int width, int height) =>
            Math.Clamp(System.Numerics.BitOperations.Log2((uint)Math.Max(width, height)) - 2, 1, MaxHdrpBloomMipCount);

        private void EnsureHdrpBloomResources(int width, int height, bool hdrp)
        {
            EnsureFullscreenPostPipelines();
            if (!_hdrpBloomPipelinesInitialized)
            {
                var fsState = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                };
                var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
                _hdrpBloomPrefilterPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpBloomPrefilterPs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpBloomDownsamplePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpBloomDownsamplePs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpBloomUpsamplePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpBloomUpsamplePs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpBloomCb = _device.CreateBuffer<HdrpBloomCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_hdrpBloomCb, GpuMemoryCategory.ConstantBuffers);
                _hdrpBloomPipelinesInitialized = true;
            }

            if (_hdrpBloomDown[0].IsValid && _hdrpBloomBaseWidth == width && _hdrpBloomBaseHeight == height && _bloomHdrp == hdrp)
            {
                return;
            }

            ReleaseHdrpBloomPyramid();
            _bloomHdrp = hdrp;
            _bloomMipCount = hdrp ? ComputeHdrpBloomMipCount(width, height) : 5;
            for (int i = 0; i < _bloomMipCount; i++)
            {
                int divisor = 1 << (i + 1);
                int mipW = Math.Max(1, hdrp ? (int)MathF.Round((float)width / divisor) : width / divisor);
                int mipH = Math.Max(1, hdrp ? (int)MathF.Round((float)height / divisor) : height / divisor);
                _hdrpBloomWidths[i] = mipW;
                _hdrpBloomHeights[i] = mipH;
                _hdrpBloomDown[i] = _device.CreateTexture(new PreviewTextureDesc(
                    Width: mipW,
                    Height: mipH,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(_hdrpBloomDown[i], GpuMemoryCategory.ComputeResources);
                if (i < _bloomMipCount - 1)
                {
                    _hdrpBloomUp[i] = _device.CreateTexture(new PreviewTextureDesc(
                        Width: mipW,
                        Height: mipH,
                        Format: PreviewTextureFormat.Rgba16Float,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                    _device.TagTextureCategory(_hdrpBloomUp[i], GpuMemoryCategory.ComputeResources);
                }
            }
            _hdrpBloomBaseWidth = width;
            _hdrpBloomBaseHeight = height;
        }

        private void ReleaseHdrpBloomPyramid()
        {
            for (int i = 0; i < _bloomMipCount; i++)
            {
                ReleaseTexture(_hdrpBloomDown[i]);
                _hdrpBloomDown[i] = default;
                _hdrpBloomWidths[i] = 0;
                _hdrpBloomHeights[i] = 0;
            }
            for (int i = 0; i < _bloomMipCount - 1; i++)
            {
                ReleaseTexture(_hdrpBloomUp[i]);
                _hdrpBloomUp[i] = default;
            }
            _hdrpBloomBaseWidth = 0;
            _hdrpBloomBaseHeight = 0;
            _bloomMipCount = 0;
        }

        private void RenderHdrpBloom(SceneFrameContext frameCtx)
        {
            frameCtx.HdrpBloomTexture = default;
            if (!frameCtx.IsHdrpScene
                || !frameCtx.HasHdrpVolumeState
                || frameCtx.HdrpVolumeState.Bloom.Intensity <= 0.001f)
            {
                return;
            }

            var bloom = frameCtx.HdrpVolumeState.Bloom;
            float scatterLerp = 0.05f + 0.90f * Math.Clamp(bloom.Scatter, 0f, 1f);
            bool useAutoExp = frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid;
            RenderPostFxBloom(frameCtx, bloom.Threshold, scatterLerp, clampMax: 0f, useAutoExp: useAutoExp);
        }

        internal static float ComputeUrpBloomScatterLerp(float scatter) =>
            0.05f + 0.90f * Math.Clamp(float.IsFinite(scatter) ? scatter : 0.7f, 0f, 1f);

        private void RenderUrpBloom(SceneFrameContext frameCtx, Scene3DUrpBloomState bloom, bool hdrGrading)
        {
            frameCtx.HdrpBloomTexture = default;
            if (!bloom.Enabled || !float.IsFinite(bloom.Intensity) || bloom.Intensity <= 0.001f)
            {
                return;
            }

            float scatterLerp = ComputeUrpBloomScatterLerp(bloom.Scatter);
            // In LDR URP cameras, Unity renders into an R8G8B8A8 color buffer clamped to [0, 1] before Bloom prefilter.
            // Because our shared scene render target is Rgba16Float, clamp the prefilter input to 1.0 in LDR mode so
            // high-intensity lights cannot flood the frame with unclamped additive bloom.
            float maxAllowed = hdrGrading ? 65472f : 1f;
            float clampMax = float.IsFinite(bloom.Clamp) && bloom.Clamp > 0f
                ? Math.Clamp(bloom.Clamp, 1e-4f, maxAllowed)
                : maxAllowed;
            RenderPostFxBloom(frameCtx, bloom.Threshold, scatterLerp, clampMax: clampMax, useAutoExp: false);
        }

        private void RenderPostFxBloom(SceneFrameContext frameCtx, float threshold, float scatterLerp, float clampMax, bool useAutoExp)
        {
            EnsureHdrpBloomResources(frameCtx.Width, frameCtx.Height, frameCtx.IsHdrpScene);

            ComputeHdrpBloomThresholdCurve(threshold, out float lthresh, out var curve, frameCtx.IsHdrpScene);
            var autoExpTex = useAutoExp ? frameCtx.HdrpAutoExposureStateTex : EnsureHdrpNeutralAutoExpTexture();

            bool hdrpFilter = frameCtx.IsHdrpScene && _bloomMipCount > 1;
            if (hdrpFilter && !_hdrpBloomFilterPipeline.IsValid)
                _hdrpBloomFilterPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.BloomFilter.Value);

            // The first upsample target is free until the final composition.
            var prefilterCb = new HdrpBloomCb
            {
                Params0 = new Vec4(lthresh, curve.X, curve.Y, curve.Z),
                Params1 = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, clampMax, useAutoExp ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [prefilterCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: hdrpFilter ? _hdrpBloomUp[0] : _hdrpBloomDown[0],
                DepthTarget: default,
                Pipeline: _hdrpBloomPrefilterPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpBloomWidths[0],
                ViewportHeight: _hdrpBloomHeights[0]));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpBloomCb.Slot, _hdrpBloomCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _target);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, autoExpTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // HDRP filters the first level at half resolution, then filters each smaller level.
            for (int i = hdrpFilter ? 0 : 1; i < _bloomMipCount; i++)
            {
                int step = hdrpFilter ? i : i - 1;
                var downCb = new HdrpBloomCb
                {
                    Params1 = new Vec4(1f / _hdrpBloomWidths[step], 1f / _hdrpBloomHeights[step], scatterLerp, 0f)
                };
                _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [downCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpBloomDown[i],
                    DepthTarget: default,
                    Pipeline: hdrpFilter ? _hdrpBloomFilterPipeline : _hdrpBloomDownsamplePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: _hdrpBloomWidths[i],
                    ViewportHeight: _hdrpBloomHeights[i]));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpBloomCb.Slot, _hdrpBloomCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, i == 0 ? _hdrpBloomUp[0] : _hdrpBloomDown[i - 1]);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
            }

            // Combine levels from the coarsest downsample.
            for (int i = _bloomMipCount - 2; i >= 0; i--)
            {
                GpuTextureHandle lowTex = (i == _bloomMipCount - 2) ? _hdrpBloomDown[i + 1] : _hdrpBloomUp[i + 1];
                var upCb = new HdrpBloomCb
                {
                    Params0 = default,
                    Params1 = new Vec4(1f / _hdrpBloomWidths[i + 1], 1f / _hdrpBloomHeights[i + 1], scatterLerp, 0f)
                };
                _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [upCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpBloomUp[i],
                    DepthTarget: default,
                    Pipeline: _hdrpBloomUpsamplePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: _hdrpBloomWidths[i],
                    ViewportHeight: _hdrpBloomHeights[i]));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpBloomCb.Slot, _hdrpBloomCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpBloomDown[i]);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, lowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
            }

            frameCtx.HdrpBloomTexture = _bloomMipCount > 1 ? _hdrpBloomUp[0] : _hdrpBloomDown[0];
        }
    }
}
