#nullable enable
using System;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PostFxGradingCb : IEquatable<PostFxGradingCb>
        {
            public const int Slot = 0;
            public const int SizeInBytes = 512;

            public Vec4 CameraColor;
            public Vec4 ColorFilterAndHue;
            public Vec4 BloomTintAndIntensity;
            public Vec4 BloomDirtParams;
            public Vec4 WhiteBalanceCoeffs;
            public Vec4 LggLift;
            public Vec4 LggGamma;
            public Vec4 LggGain;
            public Vec4 SmhShadows;
            public Vec4 SmhMidtones;
            public Vec4 SmhHighlights;
            public Vec4 SmhRanges;
            public Vec4 ChannelMixerR;
            public Vec4 ChannelMixerG;
            public Vec4 ChannelMixerB;
            public Vec4 SplitToningShadows;
            public Vec4 SplitToningHighlights;
            public Vec4 CurvesAndLutParams;
            public Vec4 LutDims;
            public Vec4 ExtLutDims;
            public Vec4 CustomToneParams0;
            public Vec4 CustomToneParams1;
            public Vec4 IsolationFlags0;
            public Vec4 IsolationFlags1;
            public Vec4 IsolationFlags2;
            public Vec4 VignetteParams0;
            public Vec4 VignetteParams1;
            public Vec4 VignetteColor;
            public Vec4 LensP1;
            public Vec4 LensP2;
            public Vec4 BloomThreshold;
            public Vec4 DirtScaleOffset;

            public bool Equals(PostFxGradingCb other) =>
                CameraColor == other.CameraColor
                && ColorFilterAndHue == other.ColorFilterAndHue
                && BloomTintAndIntensity == other.BloomTintAndIntensity
                && BloomDirtParams == other.BloomDirtParams
                && WhiteBalanceCoeffs == other.WhiteBalanceCoeffs
                && LggLift == other.LggLift
                && LggGamma == other.LggGamma
                && LggGain == other.LggGain
                && SmhShadows == other.SmhShadows
                && SmhMidtones == other.SmhMidtones
                && SmhHighlights == other.SmhHighlights
                && SmhRanges == other.SmhRanges
                && ChannelMixerR == other.ChannelMixerR
                && ChannelMixerG == other.ChannelMixerG
                && ChannelMixerB == other.ChannelMixerB
                && SplitToningShadows == other.SplitToningShadows
                && SplitToningHighlights == other.SplitToningHighlights
                && CurvesAndLutParams == other.CurvesAndLutParams
                && LutDims == other.LutDims
                && ExtLutDims == other.ExtLutDims
                && CustomToneParams0 == other.CustomToneParams0
                && CustomToneParams1 == other.CustomToneParams1
                && IsolationFlags0 == other.IsolationFlags0
                && IsolationFlags1 == other.IsolationFlags1
                && IsolationFlags2 == other.IsolationFlags2
                && VignetteParams0 == other.VignetteParams0
                && VignetteParams1 == other.VignetteParams1
                && VignetteColor == other.VignetteColor
                && LensP1 == other.LensP1
                && LensP2 == other.LensP2
                && BloomThreshold == other.BloomThreshold
                && DirtScaleOffset == other.DirtScaleOffset;

            public override bool Equals(object? obj) => obj is PostFxGradingCb other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(CameraColor, ColorFilterAndHue, BloomTintAndIntensity, CurvesAndLutParams, IsolationFlags0, IsolationFlags1, IsolationFlags2);
        }

        private GpuGraphicsPipelineHandle _hdrpTonemapResolvePipeline;
        private GpuBufferHandle _hdrpCameraColorBuffer;
        private HdrpCameraColorCb _hdrpCameraColorLast;
        private bool _hdrpTonemapInitialized;

        private GpuGraphicsPipelineHandle _postFxGradingPipeline;
        private GpuBufferHandle _postFxGradingCb;
        private PostFxGradingCb _postFxGradingLast;
        private bool _postFxGradingInitialized;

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
                State: CreateFullscreenPassState(),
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

        private void EnsurePostFxGradingPipeline()
        {
            if (_postFxGradingInitialized)
            {
                return;
            }

            EnsureFullscreenPostPipelines();
            _postFxGradingPipeline = CreateFullscreenEffectPipeline(ReadPostFxBytecode("PostFxColorGradingTonemap.dxbc"));
            _postFxGradingCb = _device.CreateBuffer<PostFxGradingCb>([default], PreviewBufferKind.Constant, mutable: true);
            _device.TagBufferCategory(_postFxGradingCb, GpuMemoryCategory.ConstantBuffers);
            _postFxGradingLast = new PostFxGradingCb { CameraColor = new Vec4(float.NaN) };
            _postFxGradingInitialized = true;
        }

        private void ResolveGradingTextures(
            SceneFrameContext frameCtx,
            Scene3DCameraColor? cameraColor,
            out GpuTextureHandle bloomTex,
            out GpuTextureHandle autoExpTex,
            out GpuTextureHandle dirtTex,
            out Vec4 dirtScaleOffset,
            out GpuTextureHandle curvesTex,
            out GpuTextureHandle lut2DTex,
            out GpuTextureHandle lut3DTex,
            out GpuTextureHandle extLut2DTex,
            out GpuTextureHandle extLut3DTex,
            out int lutKind,
            out bool lutIsLogHdr,
            out int lutSize,
            out int lutWidth,
            out int lutHeight,
            out float lutContribution,
            out int extTonemapLutKind,
            out int extLutSize,
            out int extLutWidth,
            out int extLutHeight,
            out float extTonemapContribution)
        {
            bool hasHdrp = frameCtx.HasHdrpVolumeState;
            bool bloomEnabled = hasHdrp
                ? (frameCtx.HdrpVolumeState.Bloom.Intensity > 0f && frameCtx.HdrpBloomTexture.IsValid)
                : (cameraColor is { Bloom.Enabled: true, Bloom.Intensity: > 0f } && frameCtx.HdrpBloomTexture.IsValid);
            bloomTex = bloomEnabled ? frameCtx.HdrpBloomTexture : EnsureHdrpBlack2D();

            bool useAutoExp = frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid;
            autoExpTex = useAutoExp ? frameCtx.HdrpAutoExposureStateTex : EnsureHdrpNeutralAutoExpTexture();

            dirtTex = EnsureHdrpBlack2D();
            dirtScaleOffset = new Vec4(1f, 1f, 0f, 0f);
            if (bloomEnabled && _activeBloomDirtIntensity > 0f && _activeBloomDirtTexture.IsValid)
            {
                if (TryGetPostFxTexture(_activeBloomDirtTexture, true, "bloom dirt", out var dirt))
                {
                    dirtTex = dirt.Gpu.Image;
                    float ratio = ((float)frameCtx.Width / frameCtx.Height) / ((float)dirt.Width / dirt.Height);
                    if (ratio < 1f)
                        dirtScaleOffset = new Vec4(ratio, 1f, (1f - ratio) * 0.5f, 0f);
                    else
                        dirtScaleOffset = new Vec4(1f, 1f / ratio, 0f, (1f - 1f / ratio) * 0.5f);
                }
                else
                    _activeBloomDirtIntensity = 0f;
            }

            var effectiveCurves = (hasHdrp ? frameCtx.HdrpVolumeState.ColorCurves : null)
                ?? frameCtx.AdvancedPostFx.ColorCurves
                ?? cameraColor?.ColorCurvesState;
            curvesTex = EnsurePostFxColorCurvesTexture(effectiveCurves);

            lut2DTex = EnsurePostFxNeutralLut2D();
            lut3DTex = EnsurePostFxNeutralLut3D();
            extLut2DTex = EnsurePostFxNeutralLut2D();
            extLut3DTex = EnsurePostFxNeutralLut3D();
            lutKind = 0;
            lutIsLogHdr = false;
            lutSize = 1;
            lutWidth = 1;
            lutHeight = 1;
            lutContribution = 0f;
            extTonemapLutKind = 0;
            extLutSize = 1;
            extLutWidth = 1;
            extLutHeight = 1;
            extTonemapContribution = 0f;

            var lookup = (hasHdrp ? frameCtx.HdrpVolumeState.ColorLookup : null)
                ?? frameCtx.AdvancedPostFx.ColorLookup
                ?? cameraColor?.ColorLookupState;
            if (_postFxIsolationMask.IsEnabled(PostFxEffectFlags.ColorLookup) && lookup is { IsActive: true } lk
                && TryGetPostFxTexture(lk.Texture, false, "color lookup", out var lkEntry, lut: true))
            {
                if (lkEntry.Dimension == ShaderPreviewTextureDimension.Texture3D)
                {
                    lut3DTex = lkEntry.Gpu.Image;
                    lutKind = 2;
                    lutSize = lkEntry.Height;
                }
                else
                {
                    lut2DTex = lkEntry.Gpu.Image;
                    lutKind = 1;
                    lutHeight = lkEntry.Height;
                    lutWidth = lkEntry.Width;
                    lutSize = lutHeight;
                }
                lutIsLogHdr = lk.IsLogHdr;
                lutContribution = float.IsFinite(lk.Contribution) ? Math.Clamp(lk.Contribution, 0f, 1f) : 1f;
            }

            var customTone = (hasHdrp ? frameCtx.HdrpVolumeState.TonemappingCustom : null)
                ?? cameraColor?.TonemappingCustom;
            if (_postFxIsolationMask.IsEnabled(PostFxEffectFlags.Tonemapping) && cameraColor?.Tonemapping == Scene3DTonemapping.External
                && TryGetPostFxTexture(customTone?.LutTexture ?? Scene3DAssetRef.Empty, false, "external tonemapping", out var extEntry, lut: true)
                && customTone is { } ct)
            {
                if (extEntry.Dimension == ShaderPreviewTextureDimension.Texture3D)
                {
                    extLut3DTex = extEntry.Gpu.Image;
                    extTonemapLutKind = 2;
                    extLutSize = extEntry.Height;
                }
                else
                {
                    extLut2DTex = extEntry.Gpu.Image;
                    extTonemapLutKind = 1;
                    extLutHeight = extEntry.Height;
                    extLutWidth = extEntry.Width;
                    extLutSize = extLutHeight;
                }
                extTonemapContribution = float.IsFinite(ct.LutContribution) ? Math.Clamp(ct.LutContribution, 0f, 1f) : 1f;
            }
        }

        private PostFxGradingCb BuildPostFxGradingCb(
            SceneFrameContext frameCtx,
            Scene3DCameraColor? cameraColor,
            bool preserveOutputAlpha,
            bool outputLinearForFinalLdr,
            bool passThroughGamma,
            int lutKind,
            bool lutIsLogHdr,
            int lutSize,
            int lutWidth,
            int lutHeight,
            float lutContribution,
            int extTonemapLutKind,
            int extLutSize,
            int extLutWidth,
            int extLutHeight,
            float extTonemapContribution)
        {
            bool hasHdrp = frameCtx.HasHdrpVolumeState;
            var effectiveColor = hasHdrp
                ? frameCtx.HdrpVolumeState.ToCameraColor(hdrGrading: true)
                : (cameraColor ?? new Scene3DCameraColor(0f, 0f, 0f, Scene3DTonemapping.Aces, HdrGrading: false));
            var mask = _postFxIsolationMask;

            Vec4 camParams = effectiveColor.ShaderParameters;
            if (passThroughGamma && !hasHdrp && cameraColor is not { Tonemapping: not Scene3DTonemapping.None })
            {
                camParams = new Vec4(1f, 1f, 1f, 1f);
            }
            var filter = effectiveColor.ColorFilter;
            float hue = float.IsFinite(effectiveColor.HueShift) ? effectiveColor.HueShift / 360f : 0f;

            bool bloomActive = hasHdrp
                ? (frameCtx.HdrpVolumeState.Bloom.Intensity > 0f && frameCtx.HdrpBloomTexture.IsValid)
                : (effectiveColor.Bloom.Enabled && effectiveColor.Bloom.Intensity > 0f && frameCtx.HdrpBloomTexture.IsValid);
            Vec4 bloomTintInt = default;
            Vec4 bloomThreshold = default;
            if (bloomActive)
            {
                if (hasHdrp)
                {
                    var b = frameCtx.HdrpVolumeState.Bloom;
                    float bloomInt = MathF.Pow(2f, b.Intensity) - 1f;
                    ComputeHdrpBloomThresholdCurve(b.Threshold, b.SoftKnee, out float threshold, out var knee);
                    bloomThreshold = new Vec4(threshold, knee.X, knee.Y, knee.Z);
                    var tintNorm = NormalizeUrpBloomTintLinear(b.TintLinear);
                    bloomTintInt = new Vec4(tintNorm, bloomInt);
                }
                else
                {
                    var tintNorm = NormalizeUrpBloomTintLinear(effectiveColor.Bloom.TintLinear);
                    bloomTintInt = new Vec4(tintNorm, MathF.Max(0f, effectiveColor.Bloom.Intensity));
                }
            }

            var effectiveWb = (hasHdrp ? frameCtx.HdrpVolumeState.WhiteBalance : null)
                ?? frameCtx.AdvancedPostFx.WhiteBalance
                ?? effectiveColor.WhiteBalanceState;
            bool hasWb = false;
            Vec4 wbCoeffs = new(1f, 1f, 1f, 0f);
            if (effectiveWb is { } wb)
            {
                float temp = float.IsFinite(wb.Temperature) ? Math.Clamp(wb.Temperature, -100f, 100f) : 0f;
                float tint = float.IsFinite(wb.Tint) ? Math.Clamp(wb.Tint, -100f, 100f) : 0f;
                if (MathF.Abs(temp) > 1e-4f || MathF.Abs(tint) > 1e-4f)
                {
                    wbCoeffs = new Vec4(ComputeWhiteBalanceLmsCoeffs(temp, tint), 1f);
                    hasWb = true;
                }
            }

            var effectiveLgg = (hasHdrp ? frameCtx.HdrpVolumeState.LiftGammaGain : null)
                ?? frameCtx.AdvancedPostFx.LiftGammaGain
                ?? effectiveColor.LiftGammaGainState;
            bool hasLgg = false;
            Vec4 lggLift = default;
            Vec4 lggGamma = new(1f, 1f, 1f, 0f);
            Vec4 lggGain = new(1f, 1f, 1f, 0f);
            if (effectiveLgg is { } lgg)
            {
                PrepareUrpLiftGammaGain(lgg, out var lift, out var invGamma, out var gain);
                if (lift.LengthSquared() > 1e-8f
                    || Vec3.DistanceSquared(invGamma, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(gain, Vec3.One) > 1e-8f)
                {
                    lggLift = new Vec4(lift, 1f);
                    lggGamma = new Vec4(invGamma, 0f);
                    lggGain = new Vec4(gain, 0f);
                    hasLgg = true;
                }
            }

            var effectiveSmh = (hasHdrp ? frameCtx.HdrpVolumeState.ShadowsMidtonesHighlights : null)
                ?? frameCtx.AdvancedPostFx.ShadowsMidtonesHighlights
                ?? effectiveColor.ShadowsMidtonesHighlightsState;
            bool hasSmh = false;
            Vec4 smhShadows = new(1f, 1f, 1f, 0f);
            Vec4 smhMidtones = new(1f, 1f, 1f, 0f);
            Vec4 smhHighlights = new(1f, 1f, 1f, 0f);
            Vec4 smhRanges = new(0f, 0.3f, 0.55f, 1f);
            if (effectiveSmh is { } smh)
            {
                PrepareUrpShadowsMidtonesHighlights(smh, out var shadows, out var midtones, out var highlights, out smhRanges);
                if (Vec3.DistanceSquared(shadows, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(midtones, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(highlights, Vec3.One) > 1e-8f)
                {
                    smhShadows = new Vec4(shadows, 1f);
                    smhMidtones = new Vec4(midtones, 0f);
                    smhHighlights = new Vec4(highlights, 0f);
                    hasSmh = true;
                }
            }

            var effectiveMixer = (hasHdrp ? frameCtx.HdrpVolumeState.ChannelMixer : null)
                ?? frameCtx.AdvancedPostFx.ChannelMixer
                ?? effectiveColor.ChannelMixerState;
            bool hasMixer = effectiveMixer is { IsIdentity: false };
            var cm = effectiveMixer ?? Scene3DChannelMixerState.Default;

            EvaluatedAdvancedSplitToning splitToning = frameCtx.AdvancedPostFx.SplitToning;
            if (!splitToning.IsActive && effectiveColor.SplitToningState is { IsActive: true } stState)
            {
                splitToning = new EvaluatedAdvancedSplitToning(stState.ShadowsColor, stState.HighlightsColor, stState.Balance);
            }
            bool hasSplit = splitToning.IsActive;

            var effectiveCurves = (hasHdrp ? frameCtx.HdrpVolumeState.ColorCurves : null)
                ?? frameCtx.AdvancedPostFx.ColorCurves
                ?? effectiveColor.ColorCurvesState;
            bool hasCurves = effectiveCurves is { HasAnyCurve: true };

            var customTone = (hasHdrp ? frameCtx.HdrpVolumeState.TonemappingCustom : null)
                ?? effectiveColor.TonemappingCustom
                ?? Scene3DTonemappingCustomParams.Default;

            return new PostFxGradingCb
            {
                CameraColor = camParams,
                ColorFilterAndHue = new Vec4(
                    float.IsFinite(filter.X) ? SrgbToLinearChannel(filter.X) : 1f,
                    float.IsFinite(filter.Y) ? SrgbToLinearChannel(filter.Y) : 1f,
                    float.IsFinite(filter.Z) ? SrgbToLinearChannel(filter.Z) : 1f,
                    hue),
                BloomTintAndIntensity = bloomTintInt,
                BloomThreshold = bloomThreshold,
                BloomDirtParams = new Vec4(
                    _activeBloomDirtIntensity,
                    frameCtx.HdrpAutoExposureActive ? 1f : 0f,
                    hasHdrp ? 0f : 1f,
                    preserveOutputAlpha ? 1f : 0f),
                WhiteBalanceCoeffs = hasWb ? wbCoeffs : new Vec4(1f, 1f, 1f, 0f),
                LggLift = hasLgg ? lggLift : default,
                LggGamma = hasLgg ? lggGamma : new Vec4(1f, 1f, 1f, 0f),
                LggGain = hasLgg ? lggGain : new Vec4(1f, 1f, 1f, 0f),
                SmhShadows = hasSmh ? smhShadows : new Vec4(1f, 1f, 1f, 0f),
                SmhMidtones = hasSmh ? smhMidtones : new Vec4(1f, 1f, 1f, 0f),
                SmhHighlights = hasSmh ? smhHighlights : new Vec4(1f, 1f, 1f, 0f),
                SmhRanges = smhRanges,
                ChannelMixerR = new Vec4(cm.RedOut, hasMixer ? 1f : 0f),
                ChannelMixerG = new Vec4(cm.GreenOut, 0f),
                ChannelMixerB = new Vec4(cm.BlueOut, 0f),
                SplitToningShadows = new Vec4(
                    Vec3.Max(splitToning.ShadowsColor, Vec3.Zero),
                    float.IsFinite(splitToning.Balance) ? Math.Clamp(splitToning.Balance * 0.01f, -1f, 1f) : 0f),
                SplitToningHighlights = new Vec4(
                    Vec3.Max(splitToning.HighlightsColor, Vec3.Zero),
                    hasSplit ? 1f : 0f),
                CurvesAndLutParams = new Vec4(
                    hasCurves ? 1f : 0f,
                    lutContribution,
                    lutKind,
                    lutIsLogHdr ? 1f : 0f),
                LutDims = new Vec4(
                    lutSize,
                    lutWidth > 0 ? 1f / lutWidth : 1f,
                    lutHeight > 0 ? 1f / lutHeight : 1f,
                    0f),
                ExtLutDims = new Vec4(
                    extLutSize,
                    extLutWidth > 0 ? 1f / extLutWidth : 1f,
                    extLutHeight > 0 ? 1f / extLutHeight : 1f,
                    extTonemapLutKind),
                CustomToneParams0 = new Vec4(
                    customTone.ToeStrength,
                    customTone.ToeLength,
                    customTone.ShoulderStrength,
                    customTone.ShoulderLength),
                CustomToneParams1 = new Vec4(
                    customTone.ShoulderAngle,
                    customTone.Gamma,
                    extTonemapContribution,
                    passThroughGamma ? 1f : 0f),
                IsolationFlags0 = new Vec4(
                    mask.IsEnabled(PostFxEffectFlags.Bloom) ? 1f : 0f,
                    mask.IsEnabled(PostFxEffectFlags.WhiteBalance) ? 1f : 0f,
                    mask.IsEnabled(PostFxEffectFlags.ColorAdjustments) ? 1f : 0f,
                    mask.IsEnabled(PostFxEffectFlags.ChannelMixer) ? 1f : 0f),
                IsolationFlags1 = new Vec4(
                    mask.IsEnabled(PostFxEffectFlags.SplitToning) ? 1f : 0f,
                    mask.IsEnabled(PostFxEffectFlags.LiftGammaGain) ? 1f : 0f,
                    mask.IsEnabled(PostFxEffectFlags.ShadowsMidtonesHighlights) ? 1f : 0f,
                    mask.IsEnabled(PostFxEffectFlags.ColorCurves) ? 1f : 0f),
                IsolationFlags2 = new Vec4(
                    mask.IsEnabled(PostFxEffectFlags.ColorLookup) ? 1f : 0f,
                    mask.IsEnabled(PostFxEffectFlags.Tonemapping)
                        && (effectiveColor.Tonemapping != Scene3DTonemapping.External || extTonemapLutKind != 0) ? 1f : 0f,
                    outputLinearForFinalLdr ? 1f : 0f,
                    0f)
            };
        }

        private static bool HasActiveVignette(Scene3DCameraColor? color) =>
            color?.Vignette is { Enabled: true } v && (v.Mode == 1 ? v.Opacity > 0f : v.Intensity > 0f);

        private GpuTextureHandle BindVignetteParameters(
            SceneFrameContext frameCtx, Scene3DCameraColor? color, ref PostFxGradingCb cb)
        {
            var lens = ResolvePostFxLens(frameCtx, color);
            if (_postFxIsolationMask.IsEnabled(PostFxEffectFlags.LensDistortion) && !frameCtx.IsPostProcessingV1 && lens.IsActive)
            {
                var warp = BuildLensParameters(lens);
                cb.LensP1 = warp.LensP1;
                cb.LensP2 = warp.LensP2;
            }

            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.Vignette) || !HasActiveVignette(color))
                return EnsurePostFxWhite2D();

            var vignette = color!.Value.Vignette;
            GpuTextureHandle texture;
            if (vignette.Mode == 1)
            {
                if (!TryGetPostFxTexture(vignette.MaskTexture, false, "masked vignette", out var mask))
                    return EnsurePostFxWhite2D();
                texture = mask.Gpu.Image;
            }
            else
            {
                texture = EnsurePostFxWhite2D();
            }
            float power = frameCtx.PipelineKind == RenderPipelineKind.Urp && !frameCtx.IsLightweightPipeline
                ? 1f : float.Lerp(6f, 1f, Math.Clamp(vignette.Roundness, 0f, 1f));
            cb.VignetteParams0 = new Vec4(vignette.Center, vignette.Intensity * 3f, vignette.Smoothness * 5f);
            cb.VignetteParams1 = new Vec4(power, vignette.Rounded ? (float)frameCtx.Width / frameCtx.Height : 1f,
                vignette.Mode == 1 ? vignette.Opacity : 1f, vignette.Mode);
            cb.VignetteColor = new Vec4(vignette.ColorLinear, 1f);
            return texture;
        }

        private void RunPostFxGradingTonemapPass(
            GpuTextureHandle hdrSource,
            GpuTextureHandle destination,
            int width,
            int height,
            SceneFrameContext frameCtx,
            Scene3DCameraColor? cameraColor,
            bool preserveOutputAlpha,
            bool outputLinearForFinalLdr,
            bool passThroughGamma,
            bool captureOnly = false)
        {
            EnsurePostFxGradingPipeline();
            ResolveGradingTextures(
                frameCtx,
                cameraColor,
                out var bloomTex,
                out var autoExpTex,
                out var dirtTex,
                out var dirtScaleOffset,
                out var curvesTex,
                out var lut2DTex,
                out var lut3DTex,
                out var extLut2DTex,
                out var extLut3DTex,
                out int lutKind,
                out bool lutIsLogHdr,
                out int lutSize,
                out int lutWidth,
                out int lutHeight,
                out float lutContribution,
                out int extTonemapLutKind,
                out int extLutSize,
                out int extLutWidth,
                out int extLutHeight,
                out float extTonemapContribution);

            var cb = BuildPostFxGradingCb(
                frameCtx,
                cameraColor,
                preserveOutputAlpha,
                outputLinearForFinalLdr,
                passThroughGamma,
                lutKind,
                lutIsLogHdr,
                lutSize,
                lutWidth,
                lutHeight,
                lutContribution,
                extTonemapLutKind,
                extLutSize,
                extLutWidth,
                extLutHeight,
                extTonemapContribution);

            cb.DirtScaleOffset = dirtScaleOffset;
            var vignetteMask = BindVignetteParameters(frameCtx, cameraColor, ref cb);
            if (_capturePreTonemapHdrEnabled && !frameCtx.Options.SkipPostProcessing)
            {
                // Use the same shader and textures as presentation, stopping at its tone curve.
                EnsurePreTonemapHdrTarget(width, height);
                var capture = cb;
                capture.IsolationFlags2.W = 1f;
                Draw(in capture, _preTonemapHdrTarget);
                _preTonemapHdrReady = true;
            }
            if (captureOnly) return;
            Draw(in cb, destination);

            void Draw(in PostFxGradingCb uniforms, GpuTextureHandle output)
            {
                if (!uniforms.Equals(_postFxGradingLast))
                {
                    _device.UpdateBuffer(_postFxGradingCb, MemoryMarshal.CreateReadOnlySpan(in uniforms, 1));
                    _postFxGradingLast = uniforms;
                }

                _device.ClearBindings();
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: output,
                    DepthTarget: default,
                    Pipeline: _postFxGradingPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: width,
                    ViewportHeight: height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, hdrSource);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, bloomTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, autoExpTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, dirtTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, curvesTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, lut2DTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, lut3DTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, extLut2DTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 8, extLut3DTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, vignetteMask);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, PostFxGradingCb.Slot, _postFxGradingCb);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
            }

            bool hasAdvancedGrading = cb.VignetteColor.W > 0.5f
                || (cb.WhiteBalanceCoeffs.W > 0.5f && cb.IsolationFlags0.Y > 0.5f)
                || (cb.ChannelMixerR.W > 0.5f && cb.IsolationFlags0.W > 0.5f)
                || (cb.SplitToningHighlights.W > 0.5f && cb.IsolationFlags1.X > 0.5f)
                || (cb.LggLift.W > 0.5f && cb.IsolationFlags1.Y > 0.5f)
                || (cb.SmhShadows.W > 0.5f && cb.IsolationFlags1.Z > 0.5f)
                || (cb.CurvesAndLutParams.X > 0.5f && cb.IsolationFlags1.W > 0.5f)
                || (cb.CurvesAndLutParams.Z > 0.5f && cb.CurvesAndLutParams.Y > 0f && cb.IsolationFlags2.X > 0.5f);
            if (hasAdvancedGrading)
            {
                LastFrameAdvancedPostFxPassCount++;
            }
        }

        private bool HasAfterPostProcessingPasses(SceneFrameContext frameCtx)
        {
            if (frameCtx.IsHdrpScene)
            {
                foreach (var pass in _hdrpCustomPassOrdered)
                    if (pass.InjectionPoint == (int)HdrpCustomPassInjectionPoint.AfterPostProcess)
                        return true;
            }
            else if (frameCtx.ResolvedUrpFeatures is { } features)
            {
                for (int i = 0; i < features.Count; i++)
                {
                    var feature = features[i];
                    if (feature.RenderPassEvent <= (int)UrpRenderPassEvent.BeforeRenderingPostProcessing)
                        continue;
                    if (feature.Kind == Scene3DUrpFeatureKind.HighlightPlus)
                    {
                        if ((feature.IsActive || frameCtx.Options.PreviewAllEffects) && frameCtx.Options.Highlights is { Count: > 0 })
                            return true;
                    }
                    else if (feature.IsActive && feature.Kind is Scene3DUrpFeatureKind.RenderObjects
                        or Scene3DUrpFeatureKind.FullScreenPass or Scene3DUrpFeatureKind.ScreenSpaceShadows
                        or Scene3DUrpFeatureKind.ScreenSpaceAmbientOcclusion)
                        return true;
                }
            }
            return false;
        }

        private bool NeedsFinalLdrOutputPass(SceneFrameContext frameCtx, Scene3DCameraColor? cameraColor)
        {
            var mask = _postFxIsolationMask;
            if (mask.IsEnabled(PostFxEffectFlags.FilmGrain)
                && (frameCtx.AdvancedPostFx.FilmGrain.IsActive || cameraColor?.FilmGrainState is { IsActive: true }))
            {
                return true;
            }
            if (mask.IsEnabled(PostFxEffectFlags.Dithering)
                && (frameCtx.AdvancedPostFx.Dithering || cameraColor is { Dithering: true }))
            {
                return true;
            }
            return false;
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
            var hdrpColor = frameCtx.HdrpVolumeState.ToCameraColor(hdrGrading: true);
            return ExecuteGpuUnifiedTonemapAndPresent(
                hdrTarget,
                width,
                height,
                frameId,
                options,
                frameCtx,
                hdrpColor,
                passThroughGamma: false,
                out sharedHandle,
                out presentSlotIndex);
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
            out int presentSlotIndex) =>
            ExecuteGpuUnifiedTonemapAndPresent(
                hdrTarget,
                width,
                height,
                frameId,
                options,
                frameCtx,
                urpColor,
                passThroughGamma: false,
                out sharedHandle,
                out presentSlotIndex);

        private byte[] ExecuteGpuUnifiedTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            Scene3DCameraColor? evaluatedColor,
            bool passThroughGamma,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            bool runFinalLdr = NeedsFinalLdrOutputPass(frameCtx, evaluatedColor);
            if (runFinalLdr)
            {
                EnsurePostFxScratchTargets(width, height);
                RunPostFxGradingTonemapPass(
                    hdrTarget,
                    _postFxLinearScratch,
                    width,
                    height,
                    frameCtx,
                    evaluatedColor,
                    options.PreserveOutputAlpha,
                    outputLinearForFinalLdr: true,
                    passThroughGamma: passThroughGamma);

                using var target = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
                RunPostFxFinalLdrPass(_postFxLinearScratch, target.Texture, width, height, frameCtx, evaluatedColor, inputIsLinear: true, passThroughGamma: passThroughGamma, options.PreserveOutputAlpha);
                RenderWalkAvatarOverlayIfActive(target.Texture, width, height, frameCtx);
                RenderGpuUiOverlayPassIfActive(target.Texture, width, height, frameCtx);
                sharedHandle = target.SharedHandle;
                presentSlotIndex = target.Slot;
                return options.RequireCpuReadback
                    ? _readback.ReadPresentPixels(target.Texture, width, height, options.ReuseReadbackBuffer)
                    : Array.Empty<byte>();
            }

            using var directTarget = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
            RunPostFxGradingTonemapPass(
                hdrTarget,
                directTarget.Texture,
                width,
                height,
                frameCtx,
                evaluatedColor,
                options.PreserveOutputAlpha,
                outputLinearForFinalLdr: false,
                passThroughGamma: passThroughGamma);
            RenderWalkAvatarOverlayIfActive(directTarget.Texture, width, height, frameCtx);
            RenderGpuUiOverlayPassIfActive(directTarget.Texture, width, height, frameCtx);
            sharedHandle = directTarget.SharedHandle;
            presentSlotIndex = directTarget.Slot;
            return options.RequireCpuReadback
                ? _readback.ReadPresentPixels(directTarget.Texture, width, height, options.ReuseReadbackBuffer)
                : Array.Empty<byte>();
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

        internal static void PrepareUrpLiftGammaGain(
            Scene3DUrpLiftGammaGainState lgg,
            out Vec3 lift,
            out Vec3 invGamma,
            out Vec3 gain)
        {
            static float Luma(Vec3 c) => c.X * 0.2126729f + c.Y * 0.7151522f + c.Z * 0.0721750f;
            static Vec3 SafeRgbLinear(Vec4 v) => new(
                float.IsFinite(v.X) ? SrgbToLinearChannel(v.X) : 1f,
                float.IsFinite(v.Y) ? SrgbToLinearChannel(v.Y) : 1f,
                float.IsFinite(v.Z) ? SrgbToLinearChannel(v.Z) : 1f);
            static float SafeW(Vec4 v) => float.IsFinite(v.W) ? Math.Clamp(v.W, -1f, 1f) : 0f;

            var liftRgb = SafeRgbLinear(lgg.Lift) * 0.15f;
            float liftLum = Luma(liftRgb);
            lift = (liftRgb - new Vec3(liftLum)) + new Vec3(SafeW(lgg.Lift));

            var gammaRgb = SafeRgbLinear(lgg.Gamma) * 0.8f;
            float gammaLum = Luma(gammaRgb);
            var gamma = (gammaRgb - new Vec3(gammaLum)) + new Vec3(SafeW(lgg.Gamma) + 1f);
            invGamma = new Vec3(
                1f / MathF.Max(gamma.X, 1e-3f),
                1f / MathF.Max(gamma.Y, 1e-3f),
                1f / MathF.Max(gamma.Z, 1e-3f));

            var gainRgb = SafeRgbLinear(lgg.Gain) * 0.8f;
            float gainLum = Luma(gainRgb);
            gain = Vec3.Max((gainRgb - new Vec3(gainLum)) + new Vec3(SafeW(lgg.Gain) + 1f), Vec3.Zero);
        }

        internal static void PrepareUrpShadowsMidtonesHighlights(
            Scene3DUrpShadowsMidtonesHighlightsState smh,
            out Vec3 shadows,
            out Vec3 midtones,
            out Vec3 highlights,
            out Vec4 ranges)
        {
            static Vec3 PrepareChannel(Vec4 v)
            {
                var rgb = new Vec3(
                    float.IsFinite(v.X) ? SrgbToLinearChannel(v.X) : 1f,
                    float.IsFinite(v.Y) ? SrgbToLinearChannel(v.Y) : 1f,
                    float.IsFinite(v.Z) ? SrgbToLinearChannel(v.Z) : 1f);
                float w = float.IsFinite(v.W) ? Math.Clamp(v.W, -1f, 1f) : 0f;
                float weight = w * (w < 0f ? 1f : 4f);
                return Vec3.Max(rgb + new Vec3(weight), Vec3.Zero);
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

        private void RunHdrpTonemapPass(
            GpuTextureHandle hdrSource,
            GpuTextureHandle bloomTex,
            GpuTextureHandle autoExpTex,
            GpuTextureHandle presentDestination,
            int width,
            int height)
        {
            EnsureHdrpTonemapPipeline();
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
