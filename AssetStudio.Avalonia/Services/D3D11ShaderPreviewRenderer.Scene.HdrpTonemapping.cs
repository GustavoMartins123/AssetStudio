using System;
using System.Collections.Generic;
using System.IO;
using BitOperations = System.Numerics.BitOperations;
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
        private GpuGraphicsPipelineHandle _hdrpTonemapResolvePipeline;
        private GpuBufferHandle _hdrpCameraColorBuffer;
        private HdrpCameraColorCb _hdrpCameraColorLast;
        private bool _hdrpTonemapInitialized;

        private void EnsureHdrpTonemapPipeline()
        {
            if (_hdrpTonemapInitialized)
            {
                return;
            }

            EnsureFullscreenPostPipelines();
            _hdrpTonemapResolvePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpTonemapResolvePs),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCameraColorBuffer = _device.CreateBuffer<HdrpCameraColorCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpCameraColorLast = new HdrpCameraColorCb
            {
                CameraColor = new Vec4(float.NaN),
                ColorFilterAndHue = new Vec4(float.NaN)
            };
            _hdrpTonemapInitialized = true;
        }

        private HdrpCameraColorCb BuildHdrpTonemapCb(
            SceneFrameContext frameCtx,
            int width,
            int height,
            out GpuTextureHandle bloomTex,
            out GpuTextureHandle autoExpTex)
        {
            ref readonly var state = ref frameCtx.HdrpVolumeState;
            var cameraColor = state.ToCameraColor(hdrGrading: true);
            var filter = state.ColorAdjustments.ColorFilter;
            float hue = float.IsFinite(state.ColorAdjustments.HueShift) ? state.ColorAdjustments.HueShift / 360f : 0f;

            bool useAutoExp = frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid;
            autoExpTex = useAutoExp ? frameCtx.HdrpAutoExposureStateTex : EnsureHdrpNeutralAutoExpTexture();

            bool bloomActive = state.Bloom.Intensity > 0.001f && frameCtx.HdrpBloomTexture.IsValid;
            bloomTex = bloomActive ? frameCtx.HdrpBloomTexture : EnsureHdrpBlack2D();
            Vec4 bloomCurve = default;
            Vec4 bloomTintInt = default;
            if (bloomActive)
            {
                ComputeHdrpBloomThresholdCurve(state.Bloom.Threshold, out float lthresh, out var curve);
                float uberInt = MathF.Pow(2f, MathF.Max(0f, float.IsFinite(state.Bloom.Intensity) ? state.Bloom.Intensity : 0f)) - 1f;
                var tint = Vec3.Max(state.Bloom.TintLinear, Vec3.Zero);
                float tintLum = tint.X * 0.2126f + tint.Y * 0.7152f + tint.Z * 0.0722f;
                var tintNorm = tintLum > 1e-5f ? (tint / tintLum) : Vec3.One;
                bloomCurve = new Vec4(lthresh, curve.X, curve.Y, curve.Z);
                bloomTintInt = new Vec4(tintNorm, uberInt);
            }

            Vec4 vigParams0 = default;
            Vec4 vigParams1 = new(1f, 1f, 0f, useAutoExp ? 1f : 0f);
            Vec4 vigColor = default;
            if (state.Vignette.Mode == 0 && state.Vignette.Intensity > 0.001f)
            {
                var v = state.Vignette;
                float cx = float.IsFinite(v.Center.X) ? v.Center.X : 0.5f;
                float cy = float.IsFinite(v.Center.Y) ? v.Center.Y : 0.5f;
                float intensity3 = Math.Clamp(v.Intensity, 0f, 1f) * 3f;
                float smooth5 = Math.Clamp(v.Smoothness, 0.01f, 1f) * 5f;
                float roundness = Math.Clamp(v.Roundness, 0f, 1f);
                float roundnessPow = (1f - roundness) * 6f + roundness;
                float aspectX = v.Rounded && height > 0 ? (float)width / height : 1f;
                var vc = Vec3.Max(v.ColorLinear, Vec3.Zero);
                vigParams0 = new Vec4(cx, cy, intensity3, smooth5);
                vigParams1 = new Vec4(roundnessPow, aspectX, Math.Clamp(v.Opacity, 0f, 1f), useAutoExp ? 1f : 0f);
                vigColor = new Vec4(vc, 0f);
            }

            bool hasWhiteBalance = false;
            Vec4 wbCoeffs = default;
            bool hasLgg = false;
            Vec4 lggLift = default;
            Vec4 lggGamma = default;
            Vec4 lggGain = default;
            bool hasSmh = false;
            Vec4 smhShadows = default;
            Vec4 smhMidtones = default;
            Vec4 smhHighlights = default;
            Vec4 smhRanges = default;
            Vec4 postFxFlags = default;

            var effectiveWb = state.WhiteBalance ?? frameCtx.AdvancedPostFx.WhiteBalance;
            var effectiveLgg = state.LiftGammaGain ?? frameCtx.AdvancedPostFx.LiftGammaGain;
            var effectiveSmh = state.ShadowsMidtonesHighlights ?? frameCtx.AdvancedPostFx.ShadowsMidtonesHighlights;
            if (effectiveWb.HasValue || effectiveLgg.HasValue || effectiveSmh.HasValue)
            {
                wbCoeffs = new Vec4(1f, 1f, 1f, 0f);
                lggGamma = new Vec4(1f, 1f, 1f, 0f);
                lggGain = new Vec4(1f, 1f, 1f, 0f);
                smhShadows = new Vec4(1f, 1f, 1f, 0f);
                smhMidtones = new Vec4(1f, 1f, 1f, 0f);
                smhHighlights = new Vec4(1f, 1f, 1f, 0f);
                smhRanges = new Vec4(0f, 0.3f, 0.55f, 1f);

                if (effectiveWb is { } wb)
                {
                    float temp = float.IsFinite(wb.Temperature) ? Math.Clamp(wb.Temperature, -100f, 100f) : 0f;
                    float tint = float.IsFinite(wb.Tint) ? Math.Clamp(wb.Tint, -100f, 100f) : 0f;
                    if (MathF.Abs(temp) > 1e-4f || MathF.Abs(tint) > 1e-4f)
                    {
                        wbCoeffs = new Vec4(ComputeWhiteBalanceLmsCoeffs(temp, tint), 0f);
                        hasWhiteBalance = true;
                    }
                }
                if (effectiveLgg is { } lgg)
                {
                    PrepareUrpLiftGammaGain(lgg, out var lift, out var invGamma, out var gain);
                    if (lift.LengthSquared() > 1e-8f
                        || Vec3.DistanceSquared(invGamma, Vec3.One) > 1e-8f
                        || Vec3.DistanceSquared(gain, Vec3.One) > 1e-8f)
                    {
                        lggLift = new Vec4(lift, 0f);
                        lggGamma = new Vec4(invGamma, 0f);
                        lggGain = new Vec4(gain, 0f);
                        hasLgg = true;
                    }
                }
                if (effectiveSmh is { } smh)
                {
                    PrepareUrpShadowsMidtonesHighlights(smh, out var shadows, out var midtones, out var highlights, out smhRanges);
                    if (Vec3.DistanceSquared(shadows, Vec3.One) > 1e-8f
                        || Vec3.DistanceSquared(midtones, Vec3.One) > 1e-8f
                        || Vec3.DistanceSquared(highlights, Vec3.One) > 1e-8f)
                    {
                        smhShadows = new Vec4(shadows, 0f);
                        smhMidtones = new Vec4(midtones, 0f);
                        smhHighlights = new Vec4(highlights, 0f);
                        hasSmh = true;
                    }
                }
                if (hasWhiteBalance || hasLgg || hasSmh)
                {
                    postFxFlags = new Vec4(0f, hasWhiteBalance ? 1f : 0f, hasLgg ? 1f : 0f, hasSmh ? 1f : 0f);
                }
                else
                {
                    wbCoeffs = default;
                    lggGamma = default;
                    lggGain = default;
                    smhShadows = default;
                    smhMidtones = default;
                    smhHighlights = default;
                    smhRanges = default;
                }
            }

            return new HdrpCameraColorCb
            {
                CameraColor = cameraColor.ShaderParameters,
                ColorFilterAndHue = new Vec4(
                    float.IsFinite(filter.X) ? MathF.Max(0f, filter.X) : 1f,
                    float.IsFinite(filter.Y) ? MathF.Max(0f, filter.Y) : 1f,
                    float.IsFinite(filter.Z) ? MathF.Max(0f, filter.Z) : 1f,
                    hue),
                BloomCurve = bloomCurve,
                BloomTintAndIntensity = bloomTintInt,
                VignetteParams0 = vigParams0,
                VignetteParams1 = vigParams1,
                VignetteColor = vigColor,
                WhiteBalanceCoeffs = wbCoeffs,
                LggLift = lggLift,
                LggGamma = lggGamma,
                LggGain = lggGain,
                SmhShadows = smhShadows,
                SmhMidtones = smhMidtones,
                SmhHighlights = smhHighlights,
                SmhRanges = smhRanges,
                PostFxFlags = postFxFlags
            };
        }

        private byte[] ExecuteGpuHdrpTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureHdrpTonemapPipeline();
            var cb = BuildHdrpTonemapCb(frameCtx, width, height, out var bloomTex, out var autoExpTex);
            return ExecuteGpuPostFxTonemapAndPresentCore(
                hdrTarget, bloomTex, autoExpTex, in cb, width, height, frameId, options, frameCtx, out sharedHandle, out presentSlotIndex);
        }

        private HdrpCameraColorCb BuildUrpTonemapCb(
            SceneFrameContext frameCtx,
            Scene3DCameraColor urpColor,
            int width,
            int height,
            out GpuTextureHandle bloomTex,
            out GpuTextureHandle autoExpTex)
        {
            var filter = urpColor.ColorFilter;
            float hue = float.IsFinite(urpColor.HueShift) ? urpColor.HueShift / 360f : 0f;
            autoExpTex = EnsureHdrpNeutralAutoExpTexture();

            var urpBloom = urpColor.Bloom;
            bool bloomActive = urpBloom.Enabled
                && float.IsFinite(urpBloom.Intensity)
                && urpBloom.Intensity > 0.001f
                && frameCtx.HdrpBloomTexture.IsValid;
            bloomTex = bloomActive ? frameCtx.HdrpBloomTexture : EnsureHdrpBlack2D();
            Vec4 bloomTintInt = default;
            if (bloomActive)
            {
                var tintNorm = NormalizeUrpBloomTintLinear(urpBloom.TintLinear);
                bloomTintInt = new Vec4(tintNorm, MathF.Max(0f, urpBloom.Intensity));
            }

            Vec4 vigParams0 = default;
            Vec4 vigParams1 = new(1f, 1f, 1f, 0f);
            Vec4 vigColor = default;
            var urpVig = urpColor.Vignette;
            if (urpVig.Enabled && float.IsFinite(urpVig.Intensity) && urpVig.Intensity > 0.001f)
            {
                float cx = float.IsFinite(urpVig.Center.X) ? urpVig.Center.X : 0.5f;
                float cy = float.IsFinite(urpVig.Center.Y) ? urpVig.Center.Y : 0.5f;
                float intensity3 = Math.Clamp(urpVig.Intensity, 0f, 1f) * 3f;
                float smooth5 = Math.Clamp(float.IsFinite(urpVig.Smoothness) ? urpVig.Smoothness : 0.2f, 0.01f, 1f) * 5f;
                float aspectX = urpVig.Rounded && height > 0 ? (float)width / height : 1f;
                var vc = new Vec3(
                    float.IsFinite(urpVig.ColorLinear.X) ? MathF.Max(0f, urpVig.ColorLinear.X) : 0f,
                    float.IsFinite(urpVig.ColorLinear.Y) ? MathF.Max(0f, urpVig.ColorLinear.Y) : 0f,
                    float.IsFinite(urpVig.ColorLinear.Z) ? MathF.Max(0f, urpVig.ColorLinear.Z) : 0f);
                vigParams0 = new Vec4(cx, cy, intensity3, smooth5);
                vigParams1 = new Vec4(1f, aspectX, 1f, 0f);
                vigColor = new Vec4(vc, 0f);
            }

            bool hasWhiteBalance = false;
            Vec4 wbCoeffs = new(1f, 1f, 1f, 0f);
            if (urpColor.WhiteBalanceState is { } wb)
            {
                float temp = float.IsFinite(wb.Temperature) ? Math.Clamp(wb.Temperature, -100f, 100f) : 0f;
                float tint = float.IsFinite(wb.Tint) ? Math.Clamp(wb.Tint, -100f, 100f) : 0f;
                if (MathF.Abs(temp) > 1e-4f || MathF.Abs(tint) > 1e-4f)
                {
                    wbCoeffs = new Vec4(ComputeWhiteBalanceLmsCoeffs(temp, tint), 0f);
                    hasWhiteBalance = true;
                }
            }

            bool hasLgg = false;
            Vec4 lggLift = default;
            Vec4 lggGamma = new(1f, 1f, 1f, 0f);
            Vec4 lggGain = new(1f, 1f, 1f, 0f);
            if (urpColor.LiftGammaGainState is { } lgg)
            {
                PrepareUrpLiftGammaGain(lgg, out var lift, out var invGamma, out var gain);
                if (lift.LengthSquared() > 1e-8f
                    || Vec3.DistanceSquared(invGamma, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(gain, Vec3.One) > 1e-8f)
                {
                    lggLift = new Vec4(lift, 0f);
                    lggGamma = new Vec4(invGamma, 0f);
                    lggGain = new Vec4(gain, 0f);
                    hasLgg = true;
                }
            }

            bool hasSmh = false;
            Vec4 smhShadows = new(1f, 1f, 1f, 0f);
            Vec4 smhMidtones = new(1f, 1f, 1f, 0f);
            Vec4 smhHighlights = new(1f, 1f, 1f, 0f);
            Vec4 smhRanges = new(0f, 0.3f, 0.55f, 1f);
            if (urpColor.ShadowsMidtonesHighlightsState is { } smh)
            {
                PrepareUrpShadowsMidtonesHighlights(smh, out var shadows, out var midtones, out var highlights, out smhRanges);
                if (Vec3.DistanceSquared(shadows, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(midtones, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(highlights, Vec3.One) > 1e-8f)
                {
                    smhShadows = new Vec4(shadows, 0f);
                    smhMidtones = new Vec4(midtones, 0f);
                    smhHighlights = new Vec4(highlights, 0f);
                    hasSmh = true;
                }
            }

            return new HdrpCameraColorCb
            {
                CameraColor = urpColor.ShaderParameters,
                ColorFilterAndHue = new Vec4(
                    float.IsFinite(filter.X) ? MathF.Max(0f, filter.X) : 1f,
                    float.IsFinite(filter.Y) ? MathF.Max(0f, filter.Y) : 1f,
                    float.IsFinite(filter.Z) ? MathF.Max(0f, filter.Z) : 1f,
                    hue),
                BloomCurve = default,
                BloomTintAndIntensity = bloomTintInt,
                VignetteParams0 = vigParams0,
                VignetteParams1 = vigParams1,
                VignetteColor = vigColor,
                WhiteBalanceCoeffs = wbCoeffs,
                LggLift = lggLift,
                LggGamma = lggGamma,
                LggGain = lggGain,
                SmhShadows = smhShadows,
                SmhMidtones = smhMidtones,
                SmhHighlights = smhHighlights,
                SmhRanges = smhRanges,
                PostFxFlags = new Vec4(
                    bloomActive ? 1f : 0f,
                    hasWhiteBalance ? 1f : 0f,
                    hasLgg ? 1f : 0f,
                    hasSmh ? 1f : 0f)
            };
        }

        private byte[] ExecuteGpuUrpPostFxTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            Scene3DCameraColor urpColor,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureHdrpTonemapPipeline();
            var cb = BuildUrpTonemapCb(frameCtx, urpColor, width, height, out var bloomTex, out var autoExpTex);
            return ExecuteGpuPostFxTonemapAndPresentCore(
                hdrTarget, bloomTex, autoExpTex, in cb, width, height, frameId, options, frameCtx, out sharedHandle, out presentSlotIndex);
        }

        internal static Vec3 NormalizeUrpBloomTintLinear(Vec3 tintLinear)
        {
            var tint = new Vec3(
                float.IsFinite(tintLinear.X) ? MathF.Max(0f, tintLinear.X) : 1f,
                float.IsFinite(tintLinear.Y) ? MathF.Max(0f, tintLinear.Y) : 1f,
                float.IsFinite(tintLinear.Z) ? MathF.Max(0f, tintLinear.Z) : 1f);
            float tintLum = tint.X * 0.2126729f + tint.Y * 0.7151522f + tint.Z * 0.0721750f;
            return tintLum > 1e-5f ? (tint / tintLum) : Vec3.One;
        }

        internal static Vec3 ComputeWhiteBalanceLmsCoeffs(float temperature, float tint)
        {
            float t1 = temperature / 65f;
            float t2 = tint / 65f;
            float x = 0.31271f - t1 * (t1 < 0f ? 0.1f : 0.05f);
            float y = (2.87f * x - 3f * x * x - 0.27509507f) + t2 * 0.05f;
            y = MathF.Max(y, 1e-4f);
            float X = x / y;
            float Z = (1f - x - y) / y;
            float L = MathF.Max(0.7328f * X + 0.4296f - 0.1624f * Z, 1e-4f);
            float M = MathF.Max(-0.7036f * X + 1.6975f + 0.0061f * Z, 1e-4f);
            float S = MathF.Max(0.0030f * X + 0.0136f + 0.9834f * Z, 1e-4f);
            return new Vec3(0.949237f / L, 1.03542f / M, 1.08728f / S);
        }

        private static void PrepareUrpLiftGammaGain(
            Scene3DUrpLiftGammaGainState lgg,
            out Vec3 lift,
            out Vec3 invGamma,
            out Vec3 gain)
        {
            static float Luma(Vec3 c) => c.X * 0.2126729f + c.Y * 0.7151522f + c.Z * 0.0721750f;
            static Vec3 SafeRgb(Vec4 v) => new(
                float.IsFinite(v.X) ? MathF.Max(0f, v.X) : 1f,
                float.IsFinite(v.Y) ? MathF.Max(0f, v.Y) : 1f,
                float.IsFinite(v.Z) ? MathF.Max(0f, v.Z) : 1f);
            static float SafeW(Vec4 v) => float.IsFinite(v.W) ? Math.Clamp(v.W, -1f, 1f) : 0f;

            var liftRgb = SafeRgb(lgg.Lift);
            float liftLum = Luma(liftRgb);
            lift = ((liftRgb - new Vec3(liftLum)) + new Vec3(SafeW(lgg.Lift))) * 0.15f;

            var gammaRgb = SafeRgb(lgg.Gamma);
            float gammaLum = Luma(gammaRgb);
            var gamma = (gammaRgb - new Vec3(gammaLum)) + new Vec3(SafeW(lgg.Gamma) + 1f);
            invGamma = new Vec3(
                1f / MathF.Max(gamma.X, 0.01f),
                1f / MathF.Max(gamma.Y, 0.01f),
                1f / MathF.Max(gamma.Z, 0.01f));

            var gainRgb = SafeRgb(lgg.Gain);
            float gainLum = Luma(gainRgb);
            gain = Vec3.Max((gainRgb - new Vec3(gainLum)) + new Vec3(SafeW(lgg.Gain) + 1f), Vec3.Zero);
        }

        private static void PrepareUrpShadowsMidtonesHighlights(
            Scene3DUrpShadowsMidtonesHighlightsState smh,
            out Vec3 shadows,
            out Vec3 midtones,
            out Vec3 highlights,
            out Vec4 ranges)
        {
            static Vec3 PrepareChannel(Vec4 v)
            {
                if (v == Vec4.One)
                {
                    return Vec3.One;
                }
                var rgb = new Vec3(
                    float.IsFinite(v.X) ? MathF.Max(0f, v.X) : 1f,
                    float.IsFinite(v.Y) ? MathF.Max(0f, v.Y) : 1f,
                    float.IsFinite(v.Z) ? MathF.Max(0f, v.Z) : 1f);
                float w = float.IsFinite(v.W) ? Math.Clamp(v.W, -1f, 1f) : 0f;
                float wScale = w < 0f ? w * 0.89f : w * 0.5f;
                return Vec3.Max(rgb + new Vec3(wScale), Vec3.Zero);
            }

            shadows = PrepareChannel(smh.Shadows);
            midtones = PrepareChannel(smh.Midtones);
            highlights = PrepareChannel(smh.Highlights);

            float sStart = float.IsFinite(smh.ShadowsStart) ? MathF.Max(0f, smh.ShadowsStart) : 0f;
            float sEnd = float.IsFinite(smh.ShadowsEnd) ? MathF.Max(sStart + 1e-4f, smh.ShadowsEnd) : MathF.Max(sStart + 1e-4f, 0.3f);
            float hStart = float.IsFinite(smh.HighlightsStart) ? MathF.Max(0f, smh.HighlightsStart) : 0.55f;
            float hEnd = float.IsFinite(smh.HighlightsEnd) ? MathF.Max(hStart + 1e-4f, smh.HighlightsEnd) : MathF.Max(hStart + 1e-4f, 1f);
            ranges = new Vec4(sStart, sEnd, hStart, hEnd);
        }

        private static bool HdrpCameraColorCbEquals(in HdrpCameraColorCb a, in HdrpCameraColorCb b) =>
            a.CameraColor == b.CameraColor
            && a.ColorFilterAndHue == b.ColorFilterAndHue
            && a.BloomCurve == b.BloomCurve
            && a.BloomTintAndIntensity == b.BloomTintAndIntensity
            && a.VignetteParams0 == b.VignetteParams0
            && a.VignetteParams1 == b.VignetteParams1
            && a.VignetteColor == b.VignetteColor
            && a.WhiteBalanceCoeffs == b.WhiteBalanceCoeffs
            && a.LggLift == b.LggLift
            && a.LggGamma == b.LggGamma
            && a.LggGain == b.LggGain
            && a.SmhShadows == b.SmhShadows
            && a.SmhMidtones == b.SmhMidtones
            && a.SmhHighlights == b.SmhHighlights
            && a.SmhRanges == b.SmhRanges
            && a.PostFxFlags == b.PostFxFlags;

        private byte[] ExecuteGpuPostFxTonemapAndPresentCore(
            GpuTextureHandle hdrTarget,
            GpuTextureHandle bloomTex,
            GpuTextureHandle autoExpTex,
            in HdrpCameraColorCb cb,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            if (!HdrpCameraColorCbEquals(in cb, in _hdrpCameraColorLast))
            {
                _device.UpdateBuffer(_hdrpCameraColorBuffer, MemoryMarshal.CreateReadOnlySpan(in cb, 1));
                _hdrpCameraColorLast = cb;
            }

            using var target = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
            RunHdrpTonemapPass(hdrTarget, bloomTex, autoExpTex, target.Texture, width, height);
            RenderWalkAvatarOverlayIfActive(target.Texture, width, height, frameCtx);
            sharedHandle = target.SharedHandle;
            presentSlotIndex = target.Slot;
            return options.RequireCpuReadback
                ? _readback.ReadPresentPixels(target.Texture, width, height, options.ReuseReadbackBuffer)
                : Array.Empty<byte>();
        }

        private void RunHdrpTonemapPass(
            GpuTextureHandle hdrSource,
            GpuTextureHandle bloomTex,
            GpuTextureHandle autoExpTex,
            GpuTextureHandle presentDestination,
            int width,
            int height)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: presentDestination,
                DepthTarget: default,
                Pipeline: _hdrpTonemapResolvePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, hdrSource);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, bloomTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, autoExpTex);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpCameraColorCb.Slot, _hdrpCameraColorBuffer);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }
    }
}
