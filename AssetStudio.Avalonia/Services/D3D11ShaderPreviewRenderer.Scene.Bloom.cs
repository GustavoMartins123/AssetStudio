#nullable enable
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using BitOperations = System.Numerics.BitOperations;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxBloomCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 48;
            public Vec4 Params0;
            public Vec4 Params1;
            public Vec4 AnisoParams;
        }

        private int _bloomMipCount;
        private bool _bloomHdrp;

        private GpuTextureHandle[] _hdrpBloomDown = Array.Empty<GpuTextureHandle>();
        private GpuTextureHandle[] _hdrpBloomUp = Array.Empty<GpuTextureHandle>();
        private int[] _hdrpBloomWidths = Array.Empty<int>();
        private int[] _hdrpBloomHeights = Array.Empty<int>();
        private int _hdrpBloomBaseWidth;
        private int _hdrpBloomBaseHeight;
        private GpuGraphicsPipelineHandle _hdrpBloomPrefilterPipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomDownsamplePipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomFilterPipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomUpsamplePipeline;
        private GpuBufferHandle _hdrpBloomCb;
        private GpuTextureHandle _hdrpBlack2D;
        private bool _hdrpBloomPipelinesInitialized;
        private Scene3DAssetRef _activeBloomDirtTexture;
        private float _activeBloomDirtIntensity;

        internal static void ComputeHdrpBloomThresholdCurve(float gammaThreshold, out float linearThreshold, out Vec3 curve, bool hdrp = true) =>
            ComputeHdrpBloomThresholdCurve(gammaThreshold, softKnee: 0.5f, out linearThreshold, out curve, hdrp);

        internal static void ComputeHdrpBloomThresholdCurve(
            float gammaThreshold,
            float softKnee,
            out float linearThreshold,
            out Vec3 curve,
            bool hdrp = true)
        {
            float t = float.IsFinite(gammaThreshold) ? MathF.Max(0f, gammaThreshold) : 0f;
            linearThreshold = t <= 0.04045f
                ? t / 12.92f
                : hdrp && t > 1f ? MathF.Pow(t, 2.2f) : MathF.Pow((t + 0.055f) / 1.055f, 2.4f);
            float safeKnee = float.IsFinite(softKnee) ? Math.Clamp(softKnee, 0f, 1f) : 0.5f;
            float knee = linearThreshold * safeKnee + 1e-5f;
            curve = new Vec3(linearThreshold - knee, 2f * knee, 0.25f / knee);
        }

        internal static int ComputeHdrpBloomMipCount(int width, int height)
        {
            int maxDim = Math.Max(1, Math.Max(width, height));
            return Math.Max(1, BitOperations.Log2((uint)maxDim) - 2);
        }

        private void EnsureBloomArrayCapacity(int mipCount)
        {
            int upCount = Math.Max(0, mipCount - 1);
            if (_hdrpBloomDown.Length < mipCount)
            {
                Array.Resize(ref _hdrpBloomDown, mipCount);
                Array.Resize(ref _hdrpBloomWidths, mipCount);
                Array.Resize(ref _hdrpBloomHeights, mipCount);
            }
            if (_hdrpBloomUp.Length < upCount)
            {
                Array.Resize(ref _hdrpBloomUp, upCount);
            }
        }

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
                _hdrpBloomCb = _device.CreateBuffer<PostFxBloomCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_hdrpBloomCb, GpuMemoryCategory.ConstantBuffers);
                _hdrpBloomPipelinesInitialized = true;
            }

            if (_hdrpBloomDown.Length > 0
                && _hdrpBloomDown[0].IsValid
                && _hdrpBloomBaseWidth == width
                && _hdrpBloomBaseHeight == height
                && _bloomHdrp == hdrp)
            {
                return;
            }

            ReleaseHdrpBloomPyramid();
            _bloomHdrp = hdrp;
            _bloomMipCount = ComputeHdrpBloomMipCount(width, height);
            EnsureBloomArrayCapacity(_bloomMipCount);

            for (int i = 0; i < _bloomMipCount; i++)
            {
                int divisor = 1 << (i + 1);
                int mipW = Math.Max(1, hdrp ? (int)MathF.Round((float)width / divisor) : Math.Max(1, width / divisor));
                int mipH = Math.Max(1, hdrp ? (int)MathF.Round((float)height / divisor) : Math.Max(1, height / divisor));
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
            for (int i = 0; i < _bloomMipCount && i < _hdrpBloomDown.Length; i++)
            {
                ReleaseTexture(_hdrpBloomDown[i]);
                _hdrpBloomDown[i] = default;
                _hdrpBloomWidths[i] = 0;
                _hdrpBloomHeights[i] = 0;
            }
            for (int i = 0; i < _bloomMipCount - 1 && i < _hdrpBloomUp.Length; i++)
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
            _activeBloomDirtTexture = Scene3DAssetRef.Empty;
            _activeBloomDirtIntensity = 0f;

            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.Bloom)
                || !frameCtx.IsHdrpScene
                || !frameCtx.HasHdrpVolumeState
                || !float.IsFinite(frameCtx.HdrpVolumeState.Bloom.Intensity)
                || frameCtx.HdrpVolumeState.Bloom.Intensity <= 0f)
            {
                return;
            }

            var bloom = frameCtx.HdrpVolumeState.Bloom;
            float scatterLerp = ComputeUrpBloomScatterLerp(bloom.Scatter);
            bool useAutoExp = frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid;
            _activeBloomDirtTexture = bloom.DirtTexture;
            _activeBloomDirtIntensity = float.IsFinite(bloom.DirtIntensity) && bloom.DirtIntensity > 0f ? bloom.DirtIntensity : 0f;

            RenderPostFxBloom(
                frameCtx,
                bloom.Threshold,
                bloom.SoftKnee,
                scatterLerp,
                bloom.Diffusion,
                bloom.AnamorphicRatio,
                bloom.HighQualityFiltering,
                clampMax: 0f,
                useAutoExp: useAutoExp,
                sourceTexture: _target);
        }

        internal static float ComputeUrpBloomScatterLerp(float scatter) =>
            0.05f + 0.90f * Math.Clamp(float.IsFinite(scatter) ? scatter : 0.7f, 0f, 1f);

        private void RenderUrpBloom(SceneFrameContext frameCtx, Scene3DUrpBloomState bloom, bool ldrTarget)
        {
            frameCtx.HdrpBloomTexture = default;
            _activeBloomDirtTexture = Scene3DAssetRef.Empty;
            _activeBloomDirtIntensity = 0f;
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.Bloom)
                || !bloom.Enabled || !float.IsFinite(bloom.Intensity) || bloom.Intensity <= 0f)
                return;

            _activeBloomDirtTexture = bloom.DirtTexture;
            _activeBloomDirtIntensity = float.IsFinite(bloom.DirtIntensity) && bloom.DirtIntensity > 0f ? bloom.DirtIntensity : 0f;
            float clamp = float.IsFinite(bloom.Clamp) && bloom.Clamp > 0f ? bloom.Clamp : 0f;
            if (ldrTarget)
                clamp = clamp > 0f ? MathF.Min(1f, clamp) : 1f;
            RenderPostFxBloom(
                frameCtx,
                bloom.Threshold,
                bloom.SoftKnee,
                ComputeUrpBloomScatterLerp(bloom.Scatter),
                bloom.Diffusion,
                bloom.AnamorphicRatio,
                bloom.HighQualityFiltering,
                clampMax: clamp,
                useAutoExp: frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid,
                sourceTexture: _target);
        }

        private void RenderPostFxBloom(
            SceneFrameContext frameCtx,
            float threshold,
            float softKnee,
            float scatterLerp,
            float diffusion,
            float anamorphicRatio,
            bool highQualityFiltering,
            float clampMax,
            bool useAutoExp,
            GpuTextureHandle sourceTexture)
        {
            EnsureHdrpBloomResources(frameCtx.Width, frameCtx.Height, frameCtx.IsHdrpScene);

            ComputeHdrpBloomThresholdCurve(threshold, softKnee, out float lthresh, out var curve, frameCtx.IsHdrpScene);
            var autoExpTex = useAutoExp ? frameCtx.HdrpAutoExposureStateTex : EnsureHdrpNeutralAutoExpTexture();
            var blackTex = EnsureHdrpBlack2D();

            float safeDiffusion = float.IsFinite(diffusion) && diffusion > 0f ? diffusion : 7f;
            float diffusionScale = safeDiffusion / 7f;
            float safeAniso = float.IsFinite(anamorphicRatio) ? Math.Clamp(anamorphicRatio, -1f, 1f) : 0f;
            float anisoX = safeAniso >= 0f ? (1f + safeAniso * 2f) * diffusionScale : diffusionScale;
            float anisoY = safeAniso < 0f ? (1f - safeAniso * 2f) * diffusionScale : diffusionScale;
            bool useFilteredPipeline = _bloomMipCount > 1 && (frameCtx.IsHdrpScene || MathF.Abs(safeAniso) > 1e-4f || MathF.Abs(diffusionScale - 1f) > 1e-3f || highQualityFiltering);

            if (useFilteredPipeline && !_hdrpBloomFilterPipeline.IsValid)
            {
                _hdrpBloomFilterPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.BloomFilter.Value);
            }

            var prefilterCb = new PostFxBloomCb
            {
                Params0 = new Vec4(lthresh, curve.X, curve.Y, curve.Z),
                Params1 = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, clampMax, useAutoExp ? 1f : 0f),
                AnisoParams = new Vec4(anisoX, anisoY, highQualityFiltering ? 1f : 0f, 0f)
            };
            _device.UpdateBuffer<PostFxBloomCb>(_hdrpBloomCb, [prefilterCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: useFilteredPipeline ? _hdrpBloomUp[0] : _hdrpBloomDown[0],
                DepthTarget: default,
                Pipeline: _hdrpBloomPrefilterPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpBloomWidths[0],
                ViewportHeight: _hdrpBloomHeights[0]));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxBloomCb.Slot, _hdrpBloomCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sourceTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, autoExpTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            for (int i = useFilteredPipeline ? 0 : 1; i < _bloomMipCount; i++)
            {
                int step = useFilteredPipeline ? i : i - 1;
                var downCb = new PostFxBloomCb
                {
                    Params0 = default,
                    Params1 = new Vec4(1f / _hdrpBloomWidths[step], 1f / _hdrpBloomHeights[step], scatterLerp, 0f),
                    AnisoParams = new Vec4(anisoX, anisoY, highQualityFiltering ? 1f : 0f, 0f)
                };
                _device.UpdateBuffer<PostFxBloomCb>(_hdrpBloomCb, [downCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpBloomDown[i],
                    DepthTarget: default,
                    Pipeline: useFilteredPipeline ? _hdrpBloomFilterPipeline : _hdrpBloomDownsamplePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: _hdrpBloomWidths[i],
                    ViewportHeight: _hdrpBloomHeights[i]));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxBloomCb.Slot, _hdrpBloomCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, i == 0 ? _hdrpBloomUp[0] : _hdrpBloomDown[i - 1]);
                if (useFilteredPipeline)
                {
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, blackTex);
                }
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
            }

            bool useFilteredUpsample = _hdrpBloomFilterPipeline.IsValid && (highQualityFiltering || MathF.Abs(safeAniso) > 1e-4f || MathF.Abs(diffusionScale - 1f) > 1e-3f);
            for (int i = _bloomMipCount - 2; i >= 0; i--)
            {
                GpuTextureHandle lowTex = i == _bloomMipCount - 2 ? _hdrpBloomDown[i + 1] : _hdrpBloomUp[i + 1];
                var upCb = new PostFxBloomCb
                {
                    Params0 = default,
                    Params1 = new Vec4(1f / _hdrpBloomWidths[i + 1], 1f / _hdrpBloomHeights[i + 1], scatterLerp, 0f),
                    AnisoParams = new Vec4(anisoX, anisoY, highQualityFiltering ? 1f : 0f, useFilteredUpsample ? 1f : 0f)
                };
                _device.UpdateBuffer<PostFxBloomCb>(_hdrpBloomCb, [upCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpBloomUp[i],
                    DepthTarget: default,
                    Pipeline: useFilteredUpsample ? _hdrpBloomFilterPipeline : _hdrpBloomUpsamplePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: _hdrpBloomWidths[i],
                    ViewportHeight: _hdrpBloomHeights[i]));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxBloomCb.Slot, _hdrpBloomCb);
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
