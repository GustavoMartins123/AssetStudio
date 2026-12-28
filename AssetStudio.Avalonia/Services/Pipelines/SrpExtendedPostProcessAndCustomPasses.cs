#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal enum SrpPostProcessPassId
{
    DepthOfField = 0,
    MotionBlur = 1,
    PaniniProjection = 2,
    Bloom = 3,
    LensDistortion = 4,
    ChromaticAberration = 5,
    Vignette = 6,
    ColorGrading = 7,
    FilmGrain = 8,
    StopNaN = 9,
    Ssao = 10,
    PlanarReflections = 11,
    ScreenSpaceReflections = 12,
    VolumetricFog = 13,
    Refraction = 14,
    AutoExposure = 15,
    WhiteBalance = 16,
    ColorAdjustments = 17,
    ChannelMixer = 18,
    LiftGammaGain = 19,
    ShadowsMidtonesHighlights = 20,
    SplitToning = 21,
    ColorCurves = 22,
    ColorLookup = 23,
    Tonemapping = 24,
    Dithering = 25,
    Fog
}

internal readonly record struct SrpExecutionStageDescriptor(
    SrpPostProcessPassId PassId,
    PostFxEffectFlags EffectFlag,
    PostFxStageKind Stage,
    bool IsHdrStage,
    string Name);

internal sealed record SrpExtendedDofOverride(
    AdvancedDofMode? Mode = null,
    float? NearFocusStart = null,
    float? NearFocusEnd = null,
    float? FarFocusStart = null,
    float? FarFocusEnd = null,
    float? MaxRadius = null,
    float? FocusDistance = null,
    float? FocalLength = null,
    float? Aperture = null,
    int? BladeCount = null,
    bool? HighQualitySampling = null);

internal readonly record struct EvaluatedSrpExtendedDof(
    AdvancedDofMode Mode,
    float NearFocusStart,
    float NearFocusEnd,
    float FarFocusStart,
    float FarFocusEnd,
    float MaxRadius,
    float FocusDistance,
    float FocalLength,
    float Aperture,
    int BladeCount,
    bool HighQualitySampling)
{
    internal bool IsActive => Mode != AdvancedDofMode.Off && MaxRadius > 1e-4f;

    internal static EvaluatedSrpExtendedDof Default => new(
        AdvancedDofMode.Off, 0f, 4f, 10f, 30f, 1f, 10f, 50f, 5.6f, 5, false);
}

internal sealed record SrpExtendedMotionBlurOverride(
    float? Intensity = null,
    float? Clamp = null,
    int? Quality = null,
    float? MinimumVelocity = null,
    float? MaximumVelocity = null,
    float? ShutterAngle = null);

internal readonly record struct EvaluatedSrpExtendedMotionBlur(
    float Intensity,
    float Clamp,
    int Quality,
    float MinimumVelocity,
    float MaximumVelocity,
    float ShutterAngle)
{
    internal bool IsActive => Intensity > 1e-4f && ShutterAngle > 0f;

    internal static EvaluatedSrpExtendedMotionBlur Default => new(0f, 0.05f, 1, 2f, 200f, 180f);
}

internal sealed record SrpExtendedChromaticAberrationOverride(
    float? Intensity = null,
    Scene3DAssetRef? SpectralLut = null,
    int? MaxSamples = null);

internal readonly record struct EvaluatedSrpExtendedChromaticAberration(
    float Intensity,
    Scene3DAssetRef SpectralLut,
    int MaxSamples)
{
    internal bool IsActive => Intensity > 1e-4f;

    internal static EvaluatedSrpExtendedChromaticAberration Default => new(0f, Scene3DAssetRef.Empty, 8);
}

internal sealed record SrpExtendedFilmGrainOverride(
    AdvancedFilmGrainType? LookupType = null,
    float? Intensity = null,
    float? Response = null,
    Scene3DAssetRef? CustomTexture = null);

internal readonly record struct EvaluatedSrpExtendedFilmGrain(
    AdvancedFilmGrainType LookupType,
    float Intensity,
    float Response,
    Scene3DAssetRef CustomTexture)
{
    internal bool IsActive => Intensity > 1e-4f;

    internal static EvaluatedSrpExtendedFilmGrain Default => new(AdvancedFilmGrainType.Thin1, 0f, 0.8f, Scene3DAssetRef.Empty);
}

internal sealed record SrpExtendedLensDistortionOverride(
    float? Intensity = null,
    float? XMultiplier = null,
    float? YMultiplier = null,
    NumericsVector2? Center = null,
    float? Scale = null);

internal readonly record struct EvaluatedSrpExtendedLensDistortion(
    float Intensity,
    float XMultiplier,
    float YMultiplier,
    NumericsVector2 Center,
    float Scale)
{
    internal bool IsActive => MathF.Abs(Intensity) > 1e-4f && (XMultiplier > 1e-4f || YMultiplier > 1e-4f);

    internal static EvaluatedSrpExtendedLensDistortion Default => new(0f, 1f, 1f, new NumericsVector2(0.5f, 0.5f), 1f);
}

internal sealed record SrpSplitToningOverride(
    NumericsVector3? Shadows = null,
    NumericsVector3? Highlights = null,
    float? Balance = null);

internal readonly record struct EvaluatedSrpSplitToning(
    NumericsVector3 Shadows,
    NumericsVector3 Highlights,
    float Balance)
{
    private static readonly NumericsVector3 NeutralGrey = new(0.5f, 0.5f, 0.5f);

    internal bool IsActive =>
        (Shadows - NeutralGrey).LengthSquared() > 1e-6f
        || (Highlights - NeutralGrey).LengthSquared() > 1e-6f
        || MathF.Abs(Balance) > 1e-4f;

    internal static EvaluatedSrpSplitToning Default => new(NeutralGrey, NeutralGrey, 0f);
}

internal sealed record SrpExtendedColorGradingOverride(
    SrpSplitToningOverride? SplitToning = null,
    Scene3DUrpShadowsMidtonesHighlightsOverride? ShadowsMidtonesHighlights = null,
    Scene3DUrpLiftGammaGainOverride? LiftGammaGain = null);

internal readonly record struct EvaluatedSrpExtendedColorGrading(
    EvaluatedSrpSplitToning SplitToning,
    Scene3DUrpShadowsMidtonesHighlightsState ShadowsMidtonesHighlights,
    Scene3DUrpLiftGammaGainState LiftGammaGain)
{
    internal bool IsActive =>
        SplitToning.IsActive
        || (ShadowsMidtonesHighlights.Shadows - Scene3DUrpLiftGammaGainState.NeutralTrackball).LengthSquared() > 1e-6f
        || (ShadowsMidtonesHighlights.Midtones - Scene3DUrpLiftGammaGainState.NeutralTrackball).LengthSquared() > 1e-6f
        || (ShadowsMidtonesHighlights.Highlights - Scene3DUrpLiftGammaGainState.NeutralTrackball).LengthSquared() > 1e-6f
        || (LiftGammaGain.Lift - Scene3DUrpLiftGammaGainState.NeutralTrackball).LengthSquared() > 1e-6f
        || (LiftGammaGain.Gamma - Scene3DUrpLiftGammaGainState.NeutralTrackball).LengthSquared() > 1e-6f
        || (LiftGammaGain.Gain - Scene3DUrpLiftGammaGainState.NeutralTrackball).LengthSquared() > 1e-6f;

    internal static EvaluatedSrpExtendedColorGrading Default => new(
        EvaluatedSrpSplitToning.Default,
        Scene3DUrpShadowsMidtonesHighlightsState.Default,
        Scene3DUrpLiftGammaGainState.Default);
}

internal sealed record SrpExtendedPostProcessVolume(
    string Name,
    bool IsGlobal,
    float Priority,
    float Weight,
    float BlendDistance,
    int Layer,
    IReadOnlyList<Scene3DVolumeCollider> Colliders,
    SrpExtendedDofOverride? DepthOfField = null,
    SrpExtendedMotionBlurOverride? MotionBlur = null,
    SrpExtendedChromaticAberrationOverride? ChromaticAberration = null,
    SrpExtendedFilmGrainOverride? FilmGrain = null,
    SrpExtendedLensDistortionOverride? LensDistortion = null,
    SrpExtendedColorGradingOverride? ColorGrading = null);

internal readonly record struct EvaluatedSrpExtendedPostProcess(
    EvaluatedSrpExtendedDof DepthOfField,
    EvaluatedSrpExtendedMotionBlur MotionBlur,
    EvaluatedSrpExtendedChromaticAberration ChromaticAberration,
    EvaluatedSrpExtendedFilmGrain FilmGrain,
    EvaluatedSrpExtendedLensDistortion LensDistortion,
    EvaluatedSrpExtendedColorGrading ColorGrading)
{
    internal bool HasAnyActivePass =>
        DepthOfField.IsActive
        || MotionBlur.IsActive
        || ChromaticAberration.IsActive
        || FilmGrain.IsActive
        || LensDistortion.IsActive
        || ColorGrading.IsActive;

    internal static EvaluatedSrpExtendedPostProcess Default => new(
        EvaluatedSrpExtendedDof.Default,
        EvaluatedSrpExtendedMotionBlur.Default,
        EvaluatedSrpExtendedChromaticAberration.Default,
        EvaluatedSrpExtendedFilmGrain.Default,
        EvaluatedSrpExtendedLensDistortion.Default,
        EvaluatedSrpExtendedColorGrading.Default);
}

internal readonly record struct PackedSrpExtendedPostProcessUniforms(
    AdvancedDofCb DofCb,
    AdvancedMotionBlurCb MotionBlurCb,
    AdvancedSplitToningCb SplitToningCb,
    AdvancedFinalPostFxCb FinalCb,
    NumericsVector4 Lift,
    NumericsVector4 Gamma,
    NumericsVector4 Gain,
    NumericsVector4 SmhShadows,
    NumericsVector4 SmhMidtones,
    NumericsVector4 SmhHighlights,
    NumericsVector4 SmhLimits,
    IReadOnlyDictionary<string, NumericsVector4> NamedVectors);

internal static class SrpExtendedPostProcessEvaluator
{
    internal static float ComputeVolumeWeight(SrpExtendedPostProcessVolume volume, NumericsVector3 anchor)
    {
        return Scene3DVolumeCollider.VolumeWeight(volume.IsGlobal, volume.Weight,
            volume.BlendDistance, volume.Colliders, anchor);
    }

    internal static EvaluatedSrpExtendedPostProcess Evaluate(
        IReadOnlyList<SrpExtendedPostProcessVolume>? volumes,
        NumericsVector3 anchor,
        uint layerMask = uint.MaxValue)
    {
        if (volumes == null || volumes.Count == 0)
        {
            return EvaluatedSrpExtendedPostProcess.Default;
        }

        var ordered = new List<(SrpExtendedPostProcessVolume Volume, int Index)>(volumes.Count);
        for (int i = 0; i < volumes.Count; i++)
        {
            var v = volumes[i];
            if ((uint)v.Layer >= 32u || (layerMask & (1u << v.Layer)) == 0)
            {
                continue;
            }
            ordered.Add((v, i));
        }
        ordered.Sort(static (a, b) =>
        {
            int p = a.Volume.Priority.CompareTo(b.Volume.Priority);
            return p != 0 ? p : a.Index.CompareTo(b.Index);
        });

        var dof = EvaluatedSrpExtendedDof.Default;
        var mb = EvaluatedSrpExtendedMotionBlur.Default;
        var ca = EvaluatedSrpExtendedChromaticAberration.Default;
        var fg = EvaluatedSrpExtendedFilmGrain.Default;
        var ld = EvaluatedSrpExtendedLensDistortion.Default;
        var st = EvaluatedSrpSplitToning.Default;
        var smh = Scene3DUrpShadowsMidtonesHighlightsState.Default;
        var lgg = Scene3DUrpLiftGammaGainState.Default;

        for (int i = 0; i < ordered.Count; i++)
        {
            var v = ordered[i].Volume;
            float t = ComputeVolumeWeight(v, anchor);
            if (t <= 0f) continue;

            if (v.DepthOfField is { } d)
            {
                dof = new EvaluatedSrpExtendedDof(
                    d.Mode.HasValue ? (t > 0f ? d.Mode.Value : dof.Mode) : dof.Mode,
                    LerpOpt(dof.NearFocusStart, d.NearFocusStart, t),
                    LerpOpt(dof.NearFocusEnd, d.NearFocusEnd, t),
                    LerpOpt(dof.FarFocusStart, d.FarFocusStart, t),
                    LerpOpt(dof.FarFocusEnd, d.FarFocusEnd, t),
                    LerpOpt(dof.MaxRadius, d.MaxRadius, t),
                    LerpOpt(dof.FocusDistance, d.FocusDistance, t),
                    LerpOpt(dof.FocalLength, d.FocalLength, t),
                    LerpOpt(dof.Aperture, d.Aperture, t),
                    d.BladeCount.HasValue ? (int)MathF.Round(Lerp(dof.BladeCount, d.BladeCount.Value, t)) : dof.BladeCount,
                    d.HighQualitySampling.HasValue ? (t > 0f ? d.HighQualitySampling.Value : dof.HighQualitySampling) : dof.HighQualitySampling);
            }

            if (v.MotionBlur is { } m)
            {
                mb = new EvaluatedSrpExtendedMotionBlur(
                    MathF.Max(0f, LerpOpt(mb.Intensity, m.Intensity, t)),
                    MathF.Max(0f, LerpOpt(mb.Clamp, m.Clamp, t)),
                    m.Quality.HasValue ? (t > 0f ? m.Quality.Value : mb.Quality) : mb.Quality,
                    MathF.Max(0f, LerpOpt(mb.MinimumVelocity, m.MinimumVelocity, t)),
                    MathF.Max(0f, LerpOpt(mb.MaximumVelocity, m.MaximumVelocity, t)),
                    Math.Clamp(LerpOpt(mb.ShutterAngle, m.ShutterAngle, t), 0f, 360f));
            }

            if (v.ChromaticAberration is { } c)
            {
                ca = new EvaluatedSrpExtendedChromaticAberration(
                    MathF.Max(0f, LerpOpt(ca.Intensity, c.Intensity, t)),
                    c.SpectralLut.HasValue ? c.SpectralLut.Value : ca.SpectralLut,
                    c.MaxSamples.HasValue ? Math.Max(1, (int)MathF.Round(Lerp(ca.MaxSamples, c.MaxSamples.Value, t))) : ca.MaxSamples);
            }

            if (v.FilmGrain is { } f)
            {
                fg = new EvaluatedSrpExtendedFilmGrain(
                    f.LookupType.HasValue ? f.LookupType.Value : fg.LookupType,
                    MathF.Max(0f, LerpOpt(fg.Intensity, f.Intensity, t)),
                    Math.Clamp(LerpOpt(fg.Response, f.Response, t), 0f, 1f),
                    f.CustomTexture.HasValue ? f.CustomTexture.Value : fg.CustomTexture);
            }

            if (v.LensDistortion is { } l)
            {
                float scaleVal = LerpOpt(ld.Scale, l.Scale, t);
                ld = new EvaluatedSrpExtendedLensDistortion(
                    Math.Clamp(LerpOpt(ld.Intensity, l.Intensity, t), -1f, 1f),
                    MathF.Max(0f, LerpOpt(ld.XMultiplier, l.XMultiplier, t)),
                    MathF.Max(0f, LerpOpt(ld.YMultiplier, l.YMultiplier, t)),
                    l.Center.HasValue ? NumericsVector2.Lerp(ld.Center, l.Center.Value, t) : ld.Center,
                    float.IsFinite(scaleVal) && scaleVal > 0f ? scaleVal : 1f);
            }

            if (v.ColorGrading is { } cg)
            {
                if (cg.SplitToning is { } sto)
                {
                    st = new EvaluatedSrpSplitToning(
                        sto.Shadows.HasValue ? NumericsVector3.Lerp(st.Shadows, sto.Shadows.Value, t) : st.Shadows,
                        sto.Highlights.HasValue ? NumericsVector3.Lerp(st.Highlights, sto.Highlights.Value, t) : st.Highlights,
                        Math.Clamp(LerpOpt(st.Balance, sto.Balance, t), -100f, 100f));
                }

                if (cg.ShadowsMidtonesHighlights is { } smho)
                {
                    smh = new Scene3DUrpShadowsMidtonesHighlightsState(
                        smho.Shadows.HasValue ? NumericsVector4.Lerp(smh.Shadows, smho.Shadows.Value, t) : smh.Shadows,
                        smho.Midtones.HasValue ? NumericsVector4.Lerp(smh.Midtones, smho.Midtones.Value, t) : smh.Midtones,
                        smho.Highlights.HasValue ? NumericsVector4.Lerp(smh.Highlights, smho.Highlights.Value, t) : smh.Highlights,
                        LerpOpt(smh.ShadowsStart, smho.ShadowsStart, t),
                        LerpOpt(smh.ShadowsEnd, smho.ShadowsEnd, t),
                        LerpOpt(smh.HighlightsStart, smho.HighlightsStart, t),
                        LerpOpt(smh.HighlightsEnd, smho.HighlightsEnd, t));
                }

                if (cg.LiftGammaGain is { } lggo)
                {
                    lgg = new Scene3DUrpLiftGammaGainState(
                        lggo.Lift.HasValue ? NumericsVector4.Lerp(lgg.Lift, lggo.Lift.Value, t) : lgg.Lift,
                        lggo.Gamma.HasValue ? NumericsVector4.Lerp(lgg.Gamma, lggo.Gamma.Value, t) : lgg.Gamma,
                        lggo.Gain.HasValue ? NumericsVector4.Lerp(lgg.Gain, lggo.Gain.Value, t) : lgg.Gain);
                }
            }
        }

        return new EvaluatedSrpExtendedPostProcess(
            dof,
            mb,
            ca,
            fg,
            ld,
            new EvaluatedSrpExtendedColorGrading(st, smh, lgg));
    }

    /// <summary>
    /// Returns the canonical, data-driven pipeline and Unity-version execution order for post-processing,
    /// lighting screen-space effects, atmosphere, and reflections, optionally filtered by an isolation mask.
    /// </summary>
    internal static IReadOnlyList<SrpExecutionStageDescriptor> BuildCanonicalExecutionPlan(
        RenderPipelineKind pipeline,
        int majorVersion,
        int minorVersion,
        bool isPostProcessingV1 = false,
        PostFxEffectFlags availableEffects = PostFxEffectFlags.All,
        PostFxIsolationMask? isolation = null,
        bool isLightweightPipeline = false)
    {
        var mask = isolation ?? PostFxIsolationMask.All;
        var stages = new List<SrpExecutionStageDescriptor>(25);

        void Add(SrpPostProcessPassId passId, PostFxEffectFlags flag, string name)
        {
            if ((availableEffects & flag) == 0 || !mask.IsEnabled(flag))
            {
                return;
            }
            var stage = PostFxEffectMetadata.GetStage(flag);
            stages.Add(new SrpExecutionStageDescriptor(passId, flag, stage, PostFxEffectMetadata.IsHdrStage(flag), name));
        }

        bool isBuiltIn = pipeline == RenderPipelineKind.BuiltIn;
        bool isLwrp = isLightweightPipeline;
        bool isHdrp = pipeline == RenderPipelineKind.Hdrp;
        Add(SrpPostProcessPassId.Ssao, PostFxEffectFlags.Ssao, "SSAO");
        if (!isBuiltIn && !isLwrp)
        {
            Add(SrpPostProcessPassId.PlanarReflections, PostFxEffectFlags.PlanarReflections, "PlanarReflections");
        }
        Add(SrpPostProcessPassId.ScreenSpaceReflections, PostFxEffectFlags.ScreenSpaceReflections, "ScreenSpaceReflections");
        Add(SrpPostProcessPassId.VolumetricFog, PostFxEffectFlags.VolumetricFog, "VolumetricFog");
        Add(SrpPostProcessPassId.Fog, PostFxEffectFlags.Fog, "Fog");
        Add(SrpPostProcessPassId.Refraction, PostFxEffectFlags.Refraction, "Refraction");
        if (!isLwrp && !isPostProcessingV1)
            Add(SrpPostProcessPassId.StopNaN, PostFxEffectFlags.StopNaN, "StopNaN");

        if (isBuiltIn || isLwrp || isPostProcessingV1)
        {
            Add(SrpPostProcessPassId.AutoExposure, PostFxEffectFlags.AutoExposure, "AutoExposure");
            Add(SrpPostProcessPassId.MotionBlur, PostFxEffectFlags.MotionBlur, "MotionBlur");
            Add(SrpPostProcessPassId.DepthOfField, PostFxEffectFlags.DepthOfField, "DepthOfField");
            Add(SrpPostProcessPassId.Bloom, PostFxEffectFlags.Bloom, "Bloom");
            Add(SrpPostProcessPassId.ChromaticAberration, PostFxEffectFlags.ChromaticAberration, "ChromaticAberration");
            if (!isPostProcessingV1)
            {
                Add(SrpPostProcessPassId.LensDistortion, PostFxEffectFlags.LensDistortion, "LensDistortion");
            }
        }
        else if (isHdrp)
        {
            Add(SrpPostProcessPassId.AutoExposure, PostFxEffectFlags.AutoExposure, "AutoExposure");
            Add(SrpPostProcessPassId.DepthOfField, PostFxEffectFlags.DepthOfField, "DepthOfField");
            Add(SrpPostProcessPassId.MotionBlur, PostFxEffectFlags.MotionBlur, "MotionBlur");
            Add(SrpPostProcessPassId.PaniniProjection, PostFxEffectFlags.PaniniProjection, "PaniniProjection");
            Add(SrpPostProcessPassId.Bloom, PostFxEffectFlags.Bloom, "Bloom");
            Add(SrpPostProcessPassId.LensDistortion, PostFxEffectFlags.LensDistortion, "LensDistortion");
            Add(SrpPostProcessPassId.ChromaticAberration, PostFxEffectFlags.ChromaticAberration, "ChromaticAberration");
        }
        else
        {
            Add(SrpPostProcessPassId.DepthOfField, PostFxEffectFlags.DepthOfField, "DepthOfField");
            Add(SrpPostProcessPassId.MotionBlur, PostFxEffectFlags.MotionBlur, "MotionBlur");
            Add(SrpPostProcessPassId.PaniniProjection, PostFxEffectFlags.PaniniProjection, "PaniniProjection");
            Add(SrpPostProcessPassId.AutoExposure, PostFxEffectFlags.AutoExposure, "AutoExposure");
            Add(SrpPostProcessPassId.Bloom, PostFxEffectFlags.Bloom, "Bloom");
            // URP samples the distorted UV separately for each color channel.
            Add(SrpPostProcessPassId.LensDistortion, PostFxEffectFlags.LensDistortion, "LensDistortion");
            Add(SrpPostProcessPassId.ChromaticAberration, PostFxEffectFlags.ChromaticAberration, "ChromaticAberration");
        }

        Add(SrpPostProcessPassId.Vignette, PostFxEffectFlags.Vignette, "Vignette");
        Add(SrpPostProcessPassId.WhiteBalance, PostFxEffectFlags.WhiteBalance, "WhiteBalance");
        Add(SrpPostProcessPassId.ColorAdjustments, PostFxEffectFlags.ColorAdjustments, "ColorAdjustments");
        Add(SrpPostProcessPassId.ChannelMixer, PostFxEffectFlags.ChannelMixer, "ChannelMixer");
        Add(SrpPostProcessPassId.SplitToning, PostFxEffectFlags.SplitToning, "SplitToning");
        Add(SrpPostProcessPassId.LiftGammaGain, PostFxEffectFlags.LiftGammaGain, "LiftGammaGain");
        Add(SrpPostProcessPassId.ShadowsMidtonesHighlights, PostFxEffectFlags.ShadowsMidtonesHighlights, "ShadowsMidtonesHighlights");
        Add(SrpPostProcessPassId.ColorCurves, PostFxEffectFlags.ColorCurves, "ColorCurves");
        Add(SrpPostProcessPassId.ColorLookup, PostFxEffectFlags.ColorLookup, "ColorLookup");
        Add(SrpPostProcessPassId.Tonemapping, PostFxEffectFlags.Tonemapping, "Tonemapping");
        Add(SrpPostProcessPassId.FilmGrain, PostFxEffectFlags.FilmGrain, "FilmGrain");
        Add(SrpPostProcessPassId.Dithering, PostFxEffectFlags.Dithering, "Dithering");
        return stages;
    }

    internal static IReadOnlyList<SrpPostProcessPassId> GetOrderedPassSequence(
        RenderPipelineKind pipeline,
        int majorVersion,
        int minorVersion,
        in EvaluatedSrpExtendedPostProcess state)
    {
        PostFxEffectFlags active = PostFxEffectFlags.None;
        if (state.DepthOfField.IsActive) active |= PostFxEffectFlags.DepthOfField;
        if (state.MotionBlur.IsActive) active |= PostFxEffectFlags.MotionBlur;
        if (state.LensDistortion.IsActive) active |= PostFxEffectFlags.LensDistortion;
        if (state.ChromaticAberration.IsActive) active |= PostFxEffectFlags.ChromaticAberration;
        if (state.ColorGrading.IsActive) active |= PostFxEffectFlags.SplitToning;
        if (state.FilmGrain.IsActive) active |= PostFxEffectFlags.FilmGrain;

        var plan = BuildCanonicalExecutionPlan(pipeline, majorVersion, minorVersion, isPostProcessingV1: false, availableEffects: active);
        var order = new List<SrpPostProcessPassId>(plan.Count);
        for (int i = 0; i < plan.Count; i++)
        {
            var id = plan[i].PassId;
            if (id == SrpPostProcessPassId.SplitToning)
            {
                order.Add(SrpPostProcessPassId.ColorGrading);
            }
            else
            {
                order.Add(id);
            }
        }
        return order;
    }

    internal static PackedSrpExtendedPostProcessUniforms PackUniforms(
        in EvaluatedSrpExtendedPostProcess state,
        int width,
        int height,
        float seed = 0f,
        NumericsMatrix4x4? invViewProj = null,
        NumericsMatrix4x4? prevViewProj = null)
    {
        float w = MathF.Max(1f, width);
        float h = MathF.Max(1f, height);
        float aspect = w / h;

        var dofCb = new AdvancedDofCb
        {
            Params0 = new NumericsVector4((int)state.DepthOfField.Mode, state.DepthOfField.MaxRadius, state.DepthOfField.FocusDistance, state.DepthOfField.FocalLength),
            Params1 = new NumericsVector4(state.DepthOfField.NearFocusStart, state.DepthOfField.NearFocusEnd, state.DepthOfField.FarFocusStart, state.DepthOfField.FarFocusEnd),
            Params2 = new NumericsVector4(state.DepthOfField.Aperture, state.DepthOfField.BladeCount, state.DepthOfField.HighQualitySampling ? 1f : 0f, 0f),
            ZBufferParams = new NumericsVector4(0f, 1f, 0f, 1f),
            Params4 = new NumericsVector4(1f / w, 1f / h, w, h)
        };

        var mbCb = new AdvancedMotionBlurCb
        {
            InvViewProj = invViewProj ?? NumericsMatrix4x4.Identity,
            PrevViewProj = prevViewProj ?? NumericsMatrix4x4.Identity,
            Params0 = new NumericsVector4(state.MotionBlur.Intensity, state.MotionBlur.Clamp, state.MotionBlur.Quality, state.MotionBlur.ShutterAngle / 360f),
            Params1 = new NumericsVector4(state.MotionBlur.MinimumVelocity, state.MotionBlur.MaximumVelocity, 1f / w, 1f / h)
        };

        var st = state.ColorGrading.SplitToning;
        var stCb = new AdvancedSplitToningCb
        {
            ShadowsAndBalance = new NumericsVector4(st.Shadows, st.Balance * 0.01f),
            HighlightsAndFlag = new NumericsVector4(st.Highlights, st.IsActive ? 1f : 0f)
        };

        var ld = state.LensDistortion;
        var ca = state.ChromaticAberration;
        var fg = state.FilmGrain;
        float safeIntensity = float.IsFinite(ld.Intensity) ? Math.Clamp(ld.Intensity, -1f, 1f) : 0f;
        float amount = 1.6f * MathF.Max(MathF.Abs(safeIntensity * 100f), 1f);
        float theta = MathF.Min(160f, amount) * (MathF.PI / 180f);
        float sigma = 2f * MathF.Tan(theta * 0.5f);
        float safeScale = float.IsFinite(ld.Scale) && ld.Scale > 0f ? ld.Scale : 1f;
        float rcpScale = 1f / safeScale;
        float grainScale = fg.LookupType switch
        {
            AdvancedFilmGrainType.Thin1 or AdvancedFilmGrainType.Thin2 => 1.0f,
            AdvancedFilmGrainType.Large01 or AdvancedFilmGrainType.Large02 => 2.5f,
            _ => 1.5f
        };
        var finalCb = new AdvancedFinalPostFxCb
        {
            LensP1 = new NumericsVector4(ld.Center.X * 2f - 1f, ld.Center.Y * 2f - 1f, MathF.Max(ld.XMultiplier, 1e-4f), MathF.Max(ld.YMultiplier, 1e-4f)),
            LensP2 = new NumericsVector4(safeIntensity >= 0f ? theta : 1f / MathF.Max(theta, 1e-4f), sigma, rcpScale, safeIntensity * 100f),
            CaAndGrain0 = new NumericsVector4(
                ca.IsActive ? MathF.Max(ca.Intensity, 0f) : 0f,
                fg.IsActive ? MathF.Max(fg.Intensity, 0f) : 0f,
                Math.Clamp(fg.Response, 0f, 1f),
                grainScale),
            ScreenAndSeed = new NumericsVector4(w, h, seed, ld.IsActive ? 1f : 0f)
        };

        var smh = state.ColorGrading.ShadowsMidtonesHighlights;
        var lgg = state.ColorGrading.LiftGammaGain;
        var smhLimits = new NumericsVector4(smh.ShadowsStart, smh.ShadowsEnd, smh.HighlightsStart, smh.HighlightsEnd);

        var named = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_CoCParams"] = dofCb.Params1,
            ["_DofParams0"] = dofCb.Params0,
            ["_DofParams2"] = dofCb.Params2,
            ["_MotionBlurParams0"] = mbCb.Params0,
            ["_MotionBlurParams1"] = mbCb.Params1,
            ["_Distortion_Params1"] = finalCb.LensP1,
            ["_Distortion_Params2"] = finalCb.LensP2,
            ["_ChromaticAberration_Params"] = new NumericsVector4(ca.Intensity, ca.MaxSamples, ca.SpectralLut.IsValid ? 1f : 0f, 0f),
            ["_Grain_Params"] = new NumericsVector4(fg.Intensity, fg.Response, (int)fg.LookupType, seed),
            ["_SplitShadows"] = stCb.ShadowsAndBalance,
            ["_SplitHighlights"] = stCb.HighlightsAndFlag,
            ["_Lift"] = lgg.Lift,
            ["_Gamma"] = lgg.Gamma,
            ["_Gain"] = lgg.Gain,
            ["_Shadows"] = smh.Shadows,
            ["_Midtones"] = smh.Midtones,
            ["_Highlights"] = smh.Highlights,
            ["_ShaHiLimits"] = smhLimits
        };

        return new PackedSrpExtendedPostProcessUniforms(
            dofCb, mbCb, stCb, finalCb,
            lgg.Lift, lgg.Gamma, lgg.Gain,
            smh.Shadows, smh.Midtones, smh.Highlights, smhLimits,
            named);
    }

    internal static void EvaluateCpuReferenceBuffer(
        ReadOnlySpan<NumericsVector4> inputRgba,
        Span<NumericsVector4> outputRgba,
        int width,
        int height,
        RenderPipelineKind pipeline,
        int majorVersion,
        int minorVersion,
        in EvaluatedSrpExtendedPostProcess state,
        ReadOnlySpan<float> linearDepth = default,
        ReadOnlySpan<NumericsVector2> velocityUv = default,
        uint grainSeed = 1u)
    {
        int count = width * height;
        if (width <= 0 || height <= 0 || inputRgba.Length < count || outputRgba.Length < count)
        {
            throw new ArgumentException("Invalid image dimensions or buffer lengths.");
        }

        inputRgba[..count].CopyTo(outputRgba[..count]);
        if (!state.HasAnyActivePass)
        {
            return;
        }

        var passes = GetOrderedPassSequence(pipeline, majorVersion, minorVersion, in state);
        var scratchArr = BigArrayPool<NumericsVector4>.Shared.Rent(count);
        try
        {
            Span<NumericsVector4> scratch = scratchArr.AsSpan(0, count);
            for (int p = 0; p < passes.Count; p++)
            {
                switch (passes[p])
                {
                    case SrpPostProcessPassId.DepthOfField:
                        outputRgba[..count].CopyTo(scratch);
                        var dof = state.DepthOfField;
                        ApplyDepthOfField(scratch, outputRgba[..count], linearDepth, width, height, in dof);
                        break;
                    case SrpPostProcessPassId.MotionBlur:
                        outputRgba[..count].CopyTo(scratch);
                        var mb = state.MotionBlur;
                        ApplyMotionBlur(scratch, outputRgba[..count], velocityUv, width, height, in mb);
                        break;
                    case SrpPostProcessPassId.LensDistortion:
                        outputRgba[..count].CopyTo(scratch);
                        var ld = state.LensDistortion;
                        ApplyLensDistortion(scratch, outputRgba[..count], width, height, in ld);
                        break;
                    case SrpPostProcessPassId.ChromaticAberration:
                        outputRgba[..count].CopyTo(scratch);
                        var ca = state.ChromaticAberration;
                        ApplyChromaticAberration(scratch, outputRgba[..count], width, height, in ca);
                        break;
                    case SrpPostProcessPassId.ColorGrading:
                        var cg = state.ColorGrading;
                        ApplyColorGradingInPlace(outputRgba[..count], in cg);
                        break;
                    case SrpPostProcessPassId.FilmGrain:
                        var fg = state.FilmGrain;
                        ApplyFilmGrainInPlace(outputRgba[..count], width, height, in fg, grainSeed);
                        break;
                }
            }
        }
        finally
        {
            BigArrayPool<NumericsVector4>.Shared.Return(scratchArr);
        }
    }

    private static void ApplyDepthOfField(
        ReadOnlySpan<NumericsVector4> src,
        Span<NumericsVector4> dst,
        ReadOnlySpan<float> depth,
        int w,
        int h,
        in EvaluatedSrpExtendedDof dof)
    {
        bool hasDepth = depth.Length >= w * h;
        int radiusLimit = Math.Max(1, (int)MathF.Ceiling(dof.MaxRadius));
        int samples = dof.Mode == AdvancedDofMode.Bokeh ? Math.Max(3, dof.BladeCount) : 8;
        if (dof.HighQualitySampling) samples *= 2;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = y * w + x;
                float d = hasDepth ? depth[idx] : dof.FarFocusEnd;
                float coc = ComputeCoC(d, in dof);
                if (coc <= 1e-4f)
                {
                    dst[idx] = src[idx];
                    continue;
                }

                float r = coc * radiusLimit;
                var acc = src[idx];
                float weightSum = 1f;
                for (int s = 0; s < samples; s++)
                {
                    float angle = (MathF.Tau * s) / samples;
                    int sx = Math.Clamp((int)MathF.Round(x + MathF.Cos(angle) * r), 0, w - 1);
                    int sy = Math.Clamp((int)MathF.Round(y + MathF.Sin(angle) * r), 0, h - 1);
                    float wSample = dof.Mode == AdvancedDofMode.Bokeh ? 1f : 0.75f;
                    acc += src[sy * w + sx] * wSample;
                    weightSum += wSample;
                }
                dst[idx] = acc / weightSum;
            }
        }
    }

    internal static float ComputeCoC(float depth, in EvaluatedSrpExtendedDof dof)
    {
        if (dof.Mode == AdvancedDofMode.Bokeh)
        {
            float f = dof.FocalLength * 0.001f;
            float s1 = MathF.Max(dof.FocusDistance, f + 1e-3f);
            float n = MathF.Max(dof.Aperture, 0.1f);
            float coc = MathF.Abs(depth - s1) * (f * f) / (n * MathF.Max(depth, 1e-3f) * (s1 - f));
            return Math.Clamp(coc * 20f, 0f, 1f);
        }

        if (depth < dof.NearFocusEnd)
        {
            return Math.Clamp((dof.NearFocusEnd - depth) / MathF.Max(dof.NearFocusEnd - dof.NearFocusStart, 1e-4f), 0f, 1f);
        }
        if (depth > dof.FarFocusStart)
        {
            return Math.Clamp((depth - dof.FarFocusStart) / MathF.Max(dof.FarFocusEnd - dof.FarFocusStart, 1e-4f), 0f, 1f);
        }
        return 0f;
    }

    private static void ApplyMotionBlur(
        ReadOnlySpan<NumericsVector4> src,
        Span<NumericsVector4> dst,
        ReadOnlySpan<NumericsVector2> velocity,
        int w,
        int h,
        in EvaluatedSrpExtendedMotionBlur mb)
    {
        if (velocity.Length < w * h)
        {
            src.CopyTo(dst);
            return;
        }
        int taps = mb.Quality switch { 0 => 3, 2 => 7, _ => 5 };
        float scale = mb.Intensity * (mb.ShutterAngle / 180f);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = y * w + x;
                var v = velocity[idx] * scale;
                float len = v.Length();
                float minUv = mb.MinimumVelocity / MathF.Max(w, h);
                float maxUv = MathF.Min(mb.Clamp, mb.MaximumVelocity / MathF.Max(w, h));
                if (len <= minUv || maxUv <= 1e-6f)
                {
                    dst[idx] = src[idx];
                    continue;
                }
                if (len > maxUv) v *= maxUv / len;

                var acc = NumericsVector4.Zero;
                for (int t = 0; t < taps; t++)
                {
                    float offset = taps == 1 ? 0f : (t / (float)(taps - 1)) - 0.5f;
                    float u = (x + 0.5f) / w + v.X * offset;
                    float vv = (y + 0.5f) / h + v.Y * offset;
                    acc += SampleBilinear(src, w, h, u, vv);
                }
                dst[idx] = acc / taps;
            }
        }
    }

    private static void ApplyLensDistortion(
        ReadOnlySpan<NumericsVector4> src,
        Span<NumericsVector4> dst,
        int w,
        int h,
        in EvaluatedSrpExtendedLensDistortion ld)
    {
        float invScale = 1f / MathF.Max(ld.Scale, 0.01f);
        float k = ld.Intensity;
        for (int y = 0; y < h; y++)
        {
            float v = (y + 0.5f) / h;
            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w;
                float dx = (u - ld.Center.X) * invScale * ld.XMultiplier;
                float dy = (v - ld.Center.Y) * invScale * ld.YMultiplier;
                float r2 = dx * dx + dy * dy;
                float factor = 1f + k * r2;
                float su = ld.Center.X + dx * factor;
                float sv = ld.Center.Y + dy * factor;
                dst[y * w + x] = SampleBilinear(src, w, h, su, sv);
            }
        }
    }

    private static void ApplyChromaticAberration(
        ReadOnlySpan<NumericsVector4> src,
        Span<NumericsVector4> dst,
        int w,
        int h,
        in EvaluatedSrpExtendedChromaticAberration ca)
    {
        float strength = ca.Intensity * 0.05f;
        for (int y = 0; y < h; y++)
        {
            float v = (y + 0.5f) / h;
            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w;
                float dx = u - 0.5f;
                float dy = v - 0.5f;
                float r = SampleBilinear(src, w, h, u + dx * strength, v + dy * strength).X;
                var gSample = src[y * w + x];
                float b = SampleBilinear(src, w, h, u - dx * strength, v - dy * strength).Z;
                dst[y * w + x] = new NumericsVector4(r, gSample.Y, b, gSample.W);
            }
        }
    }

    internal static void ApplyColorGradingInPlace(Span<NumericsVector4> pixels, in EvaluatedSrpExtendedColorGrading cg)
    {
        static float Rec709Luma(NumericsVector3 v) => v.X * 0.2126729f + v.Y * 0.7151522f + v.Z * 0.0721750f;
        static NumericsVector3 SafeRgb(NumericsVector4 v) => new(
            float.IsFinite(v.X) ? MathF.Max(0f, v.X) : 1f,
            float.IsFinite(v.Y) ? MathF.Max(0f, v.Y) : 1f,
            float.IsFinite(v.Z) ? MathF.Max(0f, v.Z) : 1f);
        static float SafeW(NumericsVector4 v) => float.IsFinite(v.W) ? Math.Clamp(v.W, -1f, 1f) : 0f;
        static NumericsVector3 PrepareSmhChannel(NumericsVector4 v)
        {
            if (v == NumericsVector4.One) return NumericsVector3.One;
            var rgb = SafeRgb(v);
            float w = SafeW(v);
            float wScale = w < 0f ? w * 0.89f : w * 0.5f;
            return NumericsVector3.Max(rgb + new NumericsVector3(wScale), NumericsVector3.Zero);
        }

        var lgg = cg.LiftGammaGain;
        var smh = cg.ShadowsMidtonesHighlights;
        var st = cg.SplitToning;

        var liftRgb = SafeRgb(lgg.Lift);
        float liftLum = Rec709Luma(liftRgb);
        var lift = ((liftRgb - new NumericsVector3(liftLum)) + new NumericsVector3(SafeW(lgg.Lift))) * 0.15f;

        var gammaRgb = SafeRgb(lgg.Gamma);
        float gammaLum = Rec709Luma(gammaRgb);
        var gammaRaw = (gammaRgb - new NumericsVector3(gammaLum)) + new NumericsVector3(SafeW(lgg.Gamma) + 1f);
        var invGamma = new NumericsVector3(
            1f / MathF.Max(gammaRaw.X, 0.01f),
            1f / MathF.Max(gammaRaw.Y, 0.01f),
            1f / MathF.Max(gammaRaw.Z, 0.01f));

        var gainRgb = SafeRgb(lgg.Gain);
        float gainLum = Rec709Luma(gainRgb);
        var gain = NumericsVector3.Max((gainRgb - new NumericsVector3(gainLum)) + new NumericsVector3(SafeW(lgg.Gain) + 1f), NumericsVector3.Zero);

        var sCol = PrepareSmhChannel(smh.Shadows);
        var mCol = PrepareSmhChannel(smh.Midtones);
        var hCol = PrepareSmhChannel(smh.Highlights);
        float sStart = float.IsFinite(smh.ShadowsStart) ? MathF.Max(0f, smh.ShadowsStart) : 0f;
        float sEnd = float.IsFinite(smh.ShadowsEnd) ? MathF.Max(sStart + 1e-4f, smh.ShadowsEnd) : MathF.Max(sStart + 1e-4f, 0.3f);
        float hStart = float.IsFinite(smh.HighlightsStart) ? MathF.Max(0f, smh.HighlightsStart) : 0.55f;
        float hEnd = float.IsFinite(smh.HighlightsEnd) ? MathF.Max(hStart + 1e-4f, smh.HighlightsEnd) : MathF.Max(hStart + 1e-4f, 1f);
        float balance = st.Balance * 0.01f;

        for (int i = 0; i < pixels.Length; i++)
        {
            var c = new NumericsVector3(
                MathF.Max(pixels[i].X, 0f),
                MathF.Max(pixels[i].Y, 0f),
                MathF.Max(pixels[i].Z, 0f));

            // Lift-Gamma-Gain (luminance-offset trackball matching GPU resolve).
            c = c * gain + lift;
            c = new NumericsVector3(
                MathF.Pow(MathF.Max(c.X, 0f), invGamma.X),
                MathF.Pow(MathF.Max(c.Y, 0f), invGamma.Y),
                MathF.Pow(MathF.Max(c.Z, 0f), invGamma.Z));

            // Shadows-Midtones-Highlights (including .W luminance offset matching GPU resolve).
            float luma = Rec709Luma(c);
            float sWeight = 1f - SmoothStep(sStart, sEnd, luma);
            float hWeight = SmoothStep(hStart, hEnd, luma);
            float mWeight = MathF.Max(0f, 1f - sWeight - hWeight);
            c = c * sCol * sWeight + c * mCol * mWeight + c * hCol * hWeight;

            // Split Toning (SoftLight-style tint between shadow and highlight colors).
            if (st.IsActive)
            {
                float t = Math.Clamp(luma + balance, 0f, 1f);
                var tint = NumericsVector3.Lerp(st.Shadows, st.Highlights, t);
                c = SoftLight(c, tint);
            }

            pixels[i] = new NumericsVector4(MathF.Max(c.X, 0f), MathF.Max(c.Y, 0f), MathF.Max(c.Z, 0f), pixels[i].W);
        }
    }

    private static void ApplyFilmGrainInPlace(Span<NumericsVector4> pixels, int w, int h, in EvaluatedSrpExtendedFilmGrain fg, uint seed)
    {
        float strength = fg.Intensity * 0.2f;
        float response = fg.Response;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = y * w + x;
                uint hash = unchecked((uint)(x * 374761393) + (uint)(y * 668265263) + seed * 1442695041u);
                hash = (hash ^ (hash >> 13)) * 1274126177u;
                float n = ((hash ^ (hash >> 16)) & 0xFFFFFFu) / (float)0xFFFFFFu * 2f - 1f;

                var p = pixels[idx];
                float luma = Math.Clamp(0.2126f * p.X + 0.7152f * p.Y + 0.0722f * p.Z, 0f, 1f);
                float lumWeight = 1f - MathF.Pow(luma, 1f / MathF.Max(1f - response, 0.05f));
                float delta = n * strength * Math.Clamp(lumWeight, 0f, 1f);
                pixels[idx] = new NumericsVector4(
                    MathF.Max(0f, p.X + delta),
                    MathF.Max(0f, p.Y + delta),
                    MathF.Max(0f, p.Z + delta),
                    p.W);
            }
        }
    }

    private static NumericsVector4 SampleBilinear(ReadOnlySpan<NumericsVector4> src, int w, int h, float u, float v)
    {
        float fx = Math.Clamp(u * w - 0.5f, 0f, w - 1f);
        float fy = Math.Clamp(v * h - 0.5f, 0f, h - 1f);
        int x0 = (int)fx;
        int y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1);
        int y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0;
        float ty = fy - y0;
        var a = NumericsVector4.Lerp(src[y0 * w + x0], src[y0 * w + x1], tx);
        var b = NumericsVector4.Lerp(src[y1 * w + x0], src[y1 * w + x1], tx);
        return NumericsVector4.Lerp(a, b, ty);
    }

    private static NumericsVector3 SoftLight(NumericsVector3 a, NumericsVector3 b) => new(
        SoftLightChannel(a.X, b.X),
        SoftLightChannel(a.Y, b.Y),
        SoftLightChannel(a.Z, b.Z));

    private static float SoftLightChannel(float a, float b)
    {
        float c = Math.Clamp(a, 0f, 1f);
        float d = Math.Clamp(b, 0f, 1f);
        return (1f - 2f * d) * c * c + 2f * d * c;
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float denom = MathF.Max(edge1 - edge0, 1e-5f);
        float t = Math.Clamp((x - edge0) / denom, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float LerpOpt(float a, float? b, float t) => b.HasValue ? a + (b.Value - a) * t : a;
}

// =========================================================================
// ScriptableRendererFeature (URP) & CustomPassVolume (HDRP) Reader
// =========================================================================

internal enum UrpRenderPassEvent
{
    BeforeRendering = 0,
    BeforeRenderingShadows = 50,
    AfterRenderingShadows = 100,
    BeforeRenderingPrePasses = 150,
    AfterRenderingPrePasses = 200,
    BeforeRenderingGbuffer = 210,
    AfterRenderingGbuffer = 220,
    BeforeRenderingDeferredLights = 230,
    AfterRenderingDeferredLights = 240,
    BeforeRenderingOpaques = 250,
    AfterRenderingOpaques = 300,
    BeforeRenderingSkybox = 350,
    AfterRenderingSkybox = 400,
    BeforeRenderingTransparents = 450,
    AfterRenderingTransparents = 500,
    BeforeRenderingPostProcessing = 550,
    AfterRenderingPostProcessing = 600,
    AfterRendering = 1000
}

internal enum HdrpCustomPassInjectionPoint
{
    BeforeRendering = 0,
    BeforeTransparent = 1,
    BeforePostProcess = 2,
    AfterPostProcess = 3,
    BeforePreRefraction = 4,
    AfterOpaqueDepthAndNormal = 5,
    AfterOpaqueAndSky = 6,
    AfterOpaqueColor = 7
}

[Flags]
internal enum SrpCustomPassClearFlags
{
    None = 0,
    Color = 1,
    Depth = 2,
    Stencil = 4,
    All = Color | Depth | Stencil
}

internal readonly record struct SrpCustomPassTargetBinding(
    string ColorTarget,
    string DepthTarget,
    bool UsesStencil);

internal sealed record CustomPassMissingInputDiagnostic(
    string PassName,
    string InputName,
    string InputKind,
    string Reason);

internal sealed record SrpCustomPassDescriptor(
    RenderPipelineKind Pipeline,
    string Name,
    string ScriptClassName,
    bool Enabled,
    int InjectionOrder,
    string InjectionPointName,
    int RegistrationIndex,
    SrpCustomPassTargetBinding TargetBinding,
    uint LayerMask,
    uint RenderingLayerMask,
    SrpCustomPassClearFlags ClearFlags,
    SerializedPPtrRef OverrideMaterial,
    SerializedPPtrRef OverrideShader,
    IReadOnlyList<string> ReferencedInputs,
    IReadOnlyList<CustomPassMissingInputDiagnostic> MissingInputDiagnostics)
{
    public string AssemblyName { get; init; } = string.Empty;
    public int FullScreenPassIndex { get; init; }
    public string? MaterialPassName { get; init; }
    public float FadeRadius { get; init; }
}

internal static class SrpCustomPassReader
{
    private static readonly HashSet<string> StandardRuntimeCameraTextures = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CameraColorTexture", "_CameraOpaqueTexture", "_CameraDepthTexture", "_CameraNormalsTexture",
        "_CameraMotionVectorsTexture", "_ColorPyramidTexture", "_NormalBufferTexture", "_DepthTexture",
        "_GBuffer0", "_GBuffer1", "_GBuffer2", "_GBuffer3"
    };

    internal static SrpCustomPassDescriptor ReadUrpRendererFeature(
        string scriptClassName,
        IDictionary fields,
        int registrationIndex,
        IReadOnlySet<string>? availableSerializedInputs = null)
    {
        ArgumentNullException.ThrowIfNull(fields);
        string name = ReadString(fields, "m_Name", scriptClassName);
        bool enabled = ReadBool(fields, "m_Active", true);

        IDictionary settings = fields.Contains("settings") && fields["settings"] is IDictionary s
            ? s
            : fields;

        int defaultEvent = (int)UrpRenderPassEvent.AfterRenderingOpaques;
        int rawEvent = ReadInt(settings, "Event", ReadInt(settings, "renderPassEvent", ReadInt(settings, "injectionPoint", defaultEvent)));
        string eventName = Enum.IsDefined(typeof(UrpRenderPassEvent), rawEvent)
            ? ((UrpRenderPassEvent)rawEvent).ToString()
            : $"Custom({rawEvent})";

        uint layerMask = ReadMask(settings, "LayerMask", uint.MaxValue);
        uint renderingLayerMask = ReadMask(settings, "renderingLayerMask", uint.MaxValue);
        if (settings.Contains("filterSettings") && settings["filterSettings"] is IDictionary fs)
        {
            layerMask = ReadMask(fs, "LayerMask", layerMask);
            renderingLayerMask = ReadMask(fs, "renderingLayerMask", renderingLayerMask);
        }

        string colorTarget = ReadString(settings, "colorTarget", "CameraColor");
        string depthTarget = ReadString(settings, "depthTarget", "CameraDepth");
        bool usesStencil = settings.Contains("stencilSettings") && settings["stencilSettings"] is IDictionary st && ReadBool(st, "overrideStencilState", false);

        var clearFlags = (SrpCustomPassClearFlags)ReadInt(settings, "clearFlags", 0);
        var overrideMat = ReadPPtr(settings, "overrideMaterial");
        if (overrideMat.IsNull) overrideMat = ReadPPtr(settings, "passMaterial");
        var overrideShader = ReadPPtr(settings, "overrideShader");

        var inputs = CollectReferencedInputs(settings);
        var diagnostics = DetectMissingRuntimeInputs(name, inputs, availableSerializedInputs);

        return new SrpCustomPassDescriptor(
            RenderPipelineKind.Urp,
            name,
            scriptClassName,
            enabled,
            rawEvent,
            eventName,
            registrationIndex,
            new SrpCustomPassTargetBinding(colorTarget, depthTarget, usesStencil),
            layerMask,
            renderingLayerMask,
            clearFlags,
            overrideMat,
            overrideShader,
            inputs,
            diagnostics);
    }

    internal static IReadOnlyList<SrpCustomPassDescriptor> ReadHdrpCustomPassVolume(
        IDictionary volumeFields,
        int baseRegistrationIndex,
        IReadOnlySet<string>? availableSerializedInputs = null)
    {
        ArgumentNullException.ThrowIfNull(volumeFields);
        int rawInjection = ReadInt(volumeFields, "injectionPoint", (int)HdrpCustomPassInjectionPoint.BeforePostProcess);
        string injectionName = Enum.IsDefined(typeof(HdrpCustomPassInjectionPoint), rawInjection)
            ? ((HdrpCustomPassInjectionPoint)rawInjection).ToString()
            : $"Custom({rawInjection})";
        bool volumeEnabled = ReadBool(volumeFields, "m_Enabled", true);
        float fadeRadius = ReadFloat(volumeFields, "fadeRadius", 0f);
        if (!float.IsFinite(fadeRadius) || fadeRadius < 0f) fadeRadius = 0f;

        if (!volumeFields.Contains("customPasses") || volumeFields["customPasses"] is not IList passes || passes.Count == 0)
        {
            return Array.Empty<SrpCustomPassDescriptor>();
        }

        Dictionary<long, (string ClassName, string AssemblyName, IDictionary Data)>? managedRefs = BuildManagedRefLookup(volumeFields);

        var result = new List<SrpCustomPassDescriptor>(passes.Count);
        for (int i = 0; i < passes.Count; i++)
        {
            if (passes[i] is not IDictionary rawPass) continue;

            IDictionary pass = rawPass;
            string defaultClassName = "CustomPass";
            string asmName = string.Empty;
            long? refKey = null;
            if (rawPass.Contains("rid") && TryReadLong(rawPass["rid"], out long rid))
            {
                refKey = rid;
            }
            else if (rawPass.Contains("id") && TryReadLong(rawPass["id"], out long v1Id))
            {
                refKey = v1Id;
            }
            if (refKey.HasValue)
            {
                if (refKey.Value < 0) continue; // Null ManagedReference sentinel (-2 / -1)
                if (managedRefs != null && managedRefs.TryGetValue(refKey.Value, out var resolved))
                {
                    defaultClassName = resolved.ClassName;
                    asmName = resolved.AssemblyName;
                    pass = resolved.Data;
                }
            }

            string className = ReadString(pass, "typeName", defaultClassName);
            string name = ReadString(pass, "name", ReadString(pass, "m_Name", className));
            bool enabled = volumeEnabled && ReadBool(pass, "enabled", true);

            int targetColor = ReadInt(pass, "targetColorBuffer", 0);
            int targetDepth = ReadInt(pass, "targetDepthBuffer", 0);
            string colorName = targetColor switch { 1 => "Custom", 2 => "None", _ => "Camera" };
            string depthName = targetDepth switch { 1 => "Custom", 2 => "None", _ => "Camera" };
            bool usesStencil = ReadBool(pass, "overrideStencil", false);

            var clearFlags = (SrpCustomPassClearFlags)ReadInt(pass, "clearFlags", 0);
            uint layerMask = ReadMask(pass, "layerMask", uint.MaxValue);
            uint renderingLayerMask = ReadMask(pass, "renderingLayerMask", uint.MaxValue);
            var overrideMat = ReadPPtr(pass, "overrideMaterial");
            if (overrideMat.IsNull) overrideMat = ReadPPtr(pass, "fullscreenPassMaterial");
            var overrideShader = ReadPPtr(pass, "overrideShader");
            int passIndex = ReadInt(pass, "passIndex", 0);
            string? materialPassName = pass.Contains("materialPassName")
                && pass["materialPassName"] is string mpn
                && !string.IsNullOrEmpty(mpn)
                ? mpn
                : null;

            var inputs = CollectReferencedInputs(pass);
            var diagnostics = DetectMissingRuntimeInputs(name, inputs, availableSerializedInputs);

            result.Add(new SrpCustomPassDescriptor(
                RenderPipelineKind.Hdrp,
                name,
                className,
                enabled,
                rawInjection,
                injectionName,
                baseRegistrationIndex + i,
                new SrpCustomPassTargetBinding(colorName, depthName, usesStencil),
                layerMask,
                renderingLayerMask,
                clearFlags,
                overrideMat,
                overrideShader,
                inputs,
                diagnostics)
            {
                AssemblyName = asmName,
                FullScreenPassIndex = passIndex,
                MaterialPassName = materialPassName,
                FadeRadius = fadeRadius
            });
        }

        return result;
    }

    /// <summary>
    /// Decodes a stripped binary HDRP <c>CustomPassVolume</c> MonoBehaviour payload including its
    /// <c>ManagedReferencesRegistry</c> v1 (HDRP 10 / Unity 2020.3) or v2 (HDRP 12-17 / Unity 2021.2+) custom pass entries.
    /// </summary>
    internal static bool TryReadHdrpCustomPassVolume(
        ReadOnlySpan<byte> body,
        int baseRegistrationIndex,
        out IReadOnlyList<SrpCustomPassDescriptor> passes,
        IReadOnlySet<string>? availableSerializedInputs = null,
        bool volumeEnabled = true)
    {
        passes = Array.Empty<SrpCustomPassDescriptor>();
        if (body.Length < 24) return false;

        int pos = 0;
        byte isGlobalByte = body[pos];
        if (isGlobalByte > 1) return false;
        pos += 4; // isGlobal aligned bool

        float fadeRadius = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4)));
        pos += 4;
        float priority = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4)));
        pos += 4;
        if (!float.IsFinite(fadeRadius) || !float.IsFinite(priority)) return false;

        int passCount = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (passCount < 0) return false;

        // Try ManagedReferencesRegistry v2 layout first (HDRP 12-17: 8-byte rid entries + injectionPoint + 16B targetCamera/useTargetCamera + version 2 + refCount).
        if (TryReadHdrpCustomPassVolumeV2(body, pos, passCount, baseRegistrationIndex, fadeRadius, availableSerializedInputs, volumeEnabled, out passes))
        {
            return true;
        }

        // Fall back to ManagedReferencesRegistry v1 layout (HDRP 10 / Unity 2020.3: 4-byte id entries + injectionPoint + version 1 + sequential entries terminated by Terminus).
        return TryReadHdrpCustomPassVolumeV1(body, pos, passCount, baseRegistrationIndex, fadeRadius, availableSerializedInputs, volumeEnabled, out passes);
    }

    private static bool TryReadHdrpCustomPassVolumeV2(
        ReadOnlySpan<byte> body,
        int pos,
        int passCount,
        int baseRegistrationIndex,
        float fadeRadius,
        IReadOnlySet<string>? availableSerializedInputs,
        bool volumeEnabled,
        out IReadOnlyList<SrpCustomPassDescriptor> passes)
    {
        passes = Array.Empty<SrpCustomPassDescriptor>();
        if ((long)passCount * 8 > body.Length - pos - 28) return false;

        var rids = new long[passCount];
        for (int i = 0; i < passCount; i++)
        {
            rids[i] = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
            pos += 8;
        }

        int rawInjection = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (rawInjection is < 0 or > 16) return false;
        string injectionName = Enum.IsDefined(typeof(HdrpCustomPassInjectionPoint), rawInjection)
            ? ((HdrpCustomPassInjectionPoint)rawInjection).ToString()
            : $"Custom({rawInjection})";

        pos += 16; // targetCamera PPtr (12B) + useTargetCamera/reserved (4B)
        if (pos + 8 > body.Length) return false;

        int registryVersion = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (registryVersion != 2) return false;

        int refCount = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (refCount < 0 || (long)refCount * 20 > body.Length - pos) return false;

        if (passCount == 0)
        {
            return true;
        }

        var validRids = new HashSet<long>();
        for (int i = 0; i < rids.Length; i++)
        {
            if (rids[i] >= 0) validRids.Add(rids[i]);
        }
        if (validRids.Count == 0)
        {
            return true;
        }

        ReadOnlySpan<byte> registryTail = body.Slice(pos);
        var entriesByRid = new Dictionary<long, (string ClassName, string AssemblyName, string PassName, bool Enabled, int TargetColor, int TargetDepth, int ClearFlags)>();
        int scan = 0;
        int parsedCount = 0;
        while (parsedCount < refCount && (long)scan + 20 <= registryTail.Length)
        {
            long entryRid = BinaryPrimitives.ReadInt64LittleEndian(registryTail.Slice(scan, 8));
            int probe = scan + 8;
            if (TryReadManagedRefTypeHeader(registryTail, ref probe, out string cls, out string ns, out string asm)
                && IsPlausibleCustomPassManagedType(cls, ns, asm)
                && TryParseCustomPassBaseFields(registryTail, probe, cls, out string passName, out bool passEnabled,
                    out int targetColor, out int targetDepth, out int clearFlagsRaw, out int nextPos)
                && (parsedCount == 0 || (validRids.Contains(entryRid) && !entriesByRid.ContainsKey(entryRid))))
            {
                if (validRids.Contains(entryRid))
                {
                    entriesByRid[entryRid] = (cls, asm, passName, passEnabled, targetColor, targetDepth, clearFlagsRaw);
                }
                parsedCount++;
                scan = nextPos;
                continue;
            }
            if (parsedCount == 0)
            {
                return false;
            }
            scan += 4;
        }

        var result = new List<SrpCustomPassDescriptor>(passCount);
        for (int i = 0; i < passCount; i++)
        {
            long rid = rids[i];
            if (rid < 0 || !entriesByRid.TryGetValue(rid, out var e)) continue;
            result.Add(BuildBinaryCustomPassDescriptor(
                e.ClassName, e.AssemblyName, e.PassName, volumeEnabled && e.Enabled, rawInjection, injectionName,
                baseRegistrationIndex + i, e.TargetColor, e.TargetDepth, e.ClearFlags, fadeRadius, availableSerializedInputs));
        }

        if (result.Count == 0)
        {
            return false;
        }
        passes = result;
        return true;
    }

    private static bool TryReadHdrpCustomPassVolumeV1(
        ReadOnlySpan<byte> body,
        int pos,
        int passCount,
        int baseRegistrationIndex,
        float fadeRadius,
        IReadOnlySet<string>? availableSerializedInputs,
        bool volumeEnabled,
        out IReadOnlyList<SrpCustomPassDescriptor> passes)
    {
        passes = Array.Empty<SrpCustomPassDescriptor>();
        if ((long)passCount * 4 > body.Length - pos - 8) return false;

        var ids = new int[passCount];
        for (int i = 0; i < passCount; i++)
        {
            ids[i] = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
            pos += 4;
        }

        int rawInjection = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (rawInjection is < 0 or > 16) return false;
        string injectionName = Enum.IsDefined(typeof(HdrpCustomPassInjectionPoint), rawInjection)
            ? ((HdrpCustomPassInjectionPoint)rawInjection).ToString()
            : $"Custom({rawInjection})";

        if (pos + 4 > body.Length) return false;
        int registryVersion = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        if (registryVersion != 1) return false;

        if (passCount == 0)
        {
            return true;
        }

        ReadOnlySpan<byte> registryTail = body.Slice(pos);
        var entries = new List<(string ClassName, string AssemblyName, string PassName, bool Enabled, int TargetColor, int TargetDepth, int ClearFlags)>();
        int scan = 0;
        while (scan + 12 <= registryTail.Length)
        {
            int probe = scan;
            if (TryReadManagedRefTypeHeader(registryTail, ref probe, out string cls, out string ns, out string asm))
            {
                if (cls == "Terminus" && ns == "UnityEngine.DMAT" && asm == "FAKE_ASM")
                {
                    break;
                }

                if (IsPlausibleCustomPassManagedType(cls, ns, asm)
                    && TryParseCustomPassBaseFields(registryTail, probe, cls, out string passName, out bool passEnabled,
                        out int targetColor, out int targetDepth, out int clearFlagsRaw, out int nextPos))
                {
                    entries.Add((cls, asm, passName, passEnabled, targetColor, targetDepth, clearFlagsRaw));
                    scan = nextPos;
                    continue;
                }
            }
            scan += 4;
        }

        var result = new List<SrpCustomPassDescriptor>(passCount);
        for (int i = 0; i < passCount; i++)
        {
            int id = ids[i];
            if (id < 0 || id >= entries.Count) continue;
            var e = entries[id];
            result.Add(BuildBinaryCustomPassDescriptor(
                e.ClassName, e.AssemblyName, e.PassName, volumeEnabled && e.Enabled, rawInjection, injectionName,
                baseRegistrationIndex + i, e.TargetColor, e.TargetDepth, e.ClearFlags, fadeRadius, availableSerializedInputs));
        }

        bool allNegative = true;
        for (int i = 0; i < ids.Length; i++)
        {
            if (ids[i] >= 0) { allNegative = false; break; }
        }
        passes = result;
        return result.Count > 0 || allNegative;
    }

    private static SrpCustomPassDescriptor BuildBinaryCustomPassDescriptor(
        string className,
        string assemblyName,
        string passName,
        bool enabled,
        int rawInjection,
        string injectionName,
        int registrationIndex,
        int targetColor,
        int targetDepth,
        int clearFlagsRaw,
        float fadeRadius,
        IReadOnlySet<string>? availableSerializedInputs)
    {
        string colorName = targetColor switch { 1 => "Custom", 2 => "None", _ => "Camera" };
        string depthName = targetDepth switch { 1 => "Custom", 2 => "None", _ => "Camera" };
        var diagnostics = DetectMissingRuntimeInputs(passName, Array.Empty<string>(), availableSerializedInputs);
        return new SrpCustomPassDescriptor(
            RenderPipelineKind.Hdrp,
            passName,
            className,
            enabled,
            rawInjection,
            injectionName,
            registrationIndex,
            new SrpCustomPassTargetBinding(colorName, depthName, UsesStencil: false),
            LayerMask: uint.MaxValue,
            RenderingLayerMask: uint.MaxValue,
            ClearFlags: (SrpCustomPassClearFlags)clearFlagsRaw,
            OverrideMaterial: default,
            OverrideShader: default,
            ReferencedInputs: Array.Empty<string>(),
            MissingInputDiagnostics: diagnostics)
        {
            AssemblyName = assemblyName,
            FadeRadius = fadeRadius >= 0f && float.IsFinite(fadeRadius) ? fadeRadius : 0f
        };
    }

    private static bool TryReadManagedRefTypeHeader(
        ReadOnlySpan<byte> span,
        ref int pos,
        out string className,
        out string nsName,
        out string asmName)
    {
        className = string.Empty;
        nsName = string.Empty;
        asmName = string.Empty;
        int saved = pos;
        if (!TryReadBinaryAlignedString(span, ref pos, 1, out className)
            || !IsPlausibleTypeIdentifier(className)
            || !TryReadBinaryAlignedString(span, ref pos, 0, out nsName)
            || (nsName.Length > 0 && !IsPlausibleTypeIdentifier(nsName))
            || !TryReadBinaryAlignedString(span, ref pos, 1, out asmName)
            || !IsPlausibleAssemblyIdentifier(asmName))
        {
            pos = saved;
            return false;
        }
        return true;
    }

    private static bool IsPlausibleCustomPassManagedType(string className, string nsName, string asmName) =>
        nsName.Contains("HighDefinition", StringComparison.Ordinal)
        || asmName.Contains("HighDefinition", StringComparison.Ordinal)
        || className.Contains("CustomPass", StringComparison.Ordinal)
        || asmName.Equals("Assembly-CSharp", StringComparison.Ordinal);

    private static bool IsPlausibleAssemblyIdentifier(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '-')) return false;
        }
        return char.IsLetter(s[0]) || s[0] == '_';
    }

    private static bool TryParseCustomPassBaseFields(
        ReadOnlySpan<byte> span,
        int pos,
        string className,
        out string passName,
        out bool enabled,
        out int targetColor,
        out int targetDepth,
        out int clearFlags,
        out int nextPos)
    {
        passName = string.Empty;
        enabled = true;
        targetColor = 0;
        targetDepth = 0;
        clearFlags = 0;
        nextPos = pos;

        if (!TryReadBinaryAlignedString(span, ref pos, 0, out passName))
        {
            return false;
        }
        if (string.IsNullOrEmpty(passName)) passName = className;
        if ((long)pos + 16 > span.Length || span[pos] > 1) return false;
        enabled = span[pos] != 0;
        pos += 4;
        int tc = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos, 4));
        int td = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 4, 4));
        int cf = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 8, 4));
        if (tc is < 0 or > 2 || td is < 0 or > 2 || cf is < 0 or > 7) return false;
        targetColor = tc;
        targetDepth = td;
        clearFlags = cf;
        nextPos = pos + 12;
        return true;
    }

    private static bool TryReadBinaryAlignedString(ReadOnlySpan<byte> span, ref int pos, int minLen, out string value)
    {
        value = string.Empty;
        if (pos < 0 || (long)pos + 4 > span.Length) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos, 4));
        if (len < minLen) return false;
        long aligned = Align4Long(len);
        long next = (long)pos + 4 + aligned;
        if (next > span.Length) return false;
        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(span.Slice(pos + 4, len));
        pos = (int)next;
        return true;
    }

    private static long Align4Long(int len) => ((long)len + 3L) & ~3L;

    private static bool IsPlausibleTypeIdentifier(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '+' or '`' or '/')) return false;
        }
        return char.IsLetter(s[0]) || s[0] == '_';
    }

    private static Dictionary<long, (string ClassName, string AssemblyName, IDictionary Data)>? BuildManagedRefLookup(IDictionary volumeFields)
    {
        if (!volumeFields.Contains("references") || volumeFields["references"] is not IDictionary refs) return null;

        if (refs.Contains("RefIds") && refs["RefIds"] is IList refIds && refIds.Count > 0)
        {
            var map = new Dictionary<long, (string ClassName, string AssemblyName, IDictionary Data)>(refIds.Count);
            for (int i = 0; i < refIds.Count; i++)
            {
                if (refIds[i] is not IDictionary entry) continue;
                if (!entry.Contains("rid") || !TryReadLong(entry["rid"], out long rid)) continue;
                if (!entry.Contains("data") || entry["data"] is not IDictionary data) continue;
                string cls = "CustomPass";
                string asm = string.Empty;
                if (entry.Contains("type") && entry["type"] is IDictionary typeDict)
                {
                    cls = ReadString(typeDict, "class", cls);
                    asm = ReadString(typeDict, "asm", asm);
                }
                map[rid] = (cls, asm, data);
            }
            return map;
        }

        // ManagedReferencesRegistry v1 (Unity 2019.3-2021.1): entries keyed as "00000000", "00000001", ...
        var v1Map = new Dictionary<long, (string ClassName, string AssemblyName, IDictionary Data)>();
        foreach (DictionaryEntry de in refs)
        {
            if (de.Key is not string key || de.Value is not IDictionary entry) continue;
            if (!long.TryParse(key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long idx)) continue;
            if (!entry.Contains("data") || entry["data"] is not IDictionary data) continue;
            string cls = "CustomPass";
            string asm = string.Empty;
            if (entry.Contains("type") && entry["type"] is IDictionary typeDict)
            {
                cls = ReadString(typeDict, "class", cls);
                asm = ReadString(typeDict, "asm", asm);
            }
            v1Map[idx] = (cls, asm, data);
        }
        return v1Map.Count > 0 ? v1Map : null;
    }

    private static bool TryReadLong(object? raw, out long value)
    {
        switch (raw)
        {
            case long l: value = l; return true;
            case int i: value = i; return true;
            case ulong ul: value = unchecked((long)ul); return true;
            default: value = 0; return false;
        }
    }

    internal static int GetHdrpInjectionFrameRank(int rawInjection) => (HdrpCustomPassInjectionPoint)rawInjection switch
    {
        HdrpCustomPassInjectionPoint.BeforeRendering => 0,
        HdrpCustomPassInjectionPoint.AfterOpaqueDepthAndNormal => 1,
        HdrpCustomPassInjectionPoint.AfterOpaqueColor => 2,
        HdrpCustomPassInjectionPoint.AfterOpaqueAndSky => 3,
        HdrpCustomPassInjectionPoint.BeforePreRefraction => 4,
        HdrpCustomPassInjectionPoint.BeforeTransparent => 5,
        HdrpCustomPassInjectionPoint.BeforePostProcess => 6,
        HdrpCustomPassInjectionPoint.AfterPostProcess => 7,
        _ => 100 + rawInjection
    };

    internal static IReadOnlyList<SrpCustomPassDescriptor> SortDeterministic(IReadOnlyList<SrpCustomPassDescriptor> passes)
    {
        var list = new List<SrpCustomPassDescriptor>(passes);
        list.Sort(static (a, b) =>
        {
            int orderA = a.Pipeline == RenderPipelineKind.Hdrp ? GetHdrpInjectionFrameRank(a.InjectionOrder) : a.InjectionOrder;
            int orderB = b.Pipeline == RenderPipelineKind.Hdrp ? GetHdrpInjectionFrameRank(b.InjectionOrder) : b.InjectionOrder;
            int inj = orderA.CompareTo(orderB);
            if (inj != 0) return inj;
            int reg = a.RegistrationIndex.CompareTo(b.RegistrationIndex);
            return reg != 0 ? reg : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
        });
        return list;
    }

    internal static IReadOnlyList<CustomPassMissingInputDiagnostic> DetectMissingRuntimeInputs(
        string passName,
        IReadOnlyList<string> referencedInputs,
        IReadOnlySet<string>? availableSerializedInputs)
    {
        var diagnostics = new List<CustomPassMissingInputDiagnostic>();
        for (int i = 0; i < referencedInputs.Count; i++)
        {
            string input = referencedInputs[i];
            if (string.IsNullOrWhiteSpace(input)) continue;
            if (availableSerializedInputs != null && availableSerializedInputs.Contains(input)) continue;

            if (StandardRuntimeCameraTextures.Contains(input))
            {
                diagnostics.Add(new CustomPassMissingInputDiagnostic(
                    passName, input, "CameraRuntimeBuffer",
                    $"Pass '{passName}' references runtime camera buffer '{input}' which must be supplied by the active render graph."));
            }
            else if (input.StartsWith("_", StringComparison.Ordinal) || input.Contains("RTHandle", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new CustomPassMissingInputDiagnostic(
                    passName, input, "CustomRuntimeInput",
                    $"Pass '{passName}' references runtime-allocated input '{input}' created by C# code and absent from serialized assets."));
            }
        }
        return diagnostics;
    }

    private static IReadOnlyList<string> CollectReferencedInputs(IDictionary dict)
    {
        var inputs = new List<string>();
        foreach (string key in new[] { "requiredInputs", "globalTextureInputs", "runtimeInputs", "customBufferNames" })
        {
            if (dict.Contains(key) && dict[key] is IList list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is string s && !string.IsNullOrWhiteSpace(s)) inputs.Add(s);
                }
            }
        }
        if (dict.Contains("textureId") && dict["textureId"] is string tid && !string.IsNullOrWhiteSpace(tid))
        {
            inputs.Add(tid);
        }
        return inputs;
    }

    private static string ReadString(IDictionary d, string key, string fallback) =>
        d.Contains(key) && d[key] is string s && !string.IsNullOrEmpty(s) ? s : fallback;

    private static bool ReadBool(IDictionary d, string key, bool fallback) =>
        d.Contains(key) ? d[key] switch { bool b => b, byte by => by != 0, int i => i != 0, _ => fallback } : fallback;

    private static int ReadInt(IDictionary d, string key, int fallback) =>
        d.Contains(key) ? d[key] switch { int i => i, uint u => (int)u, byte b => b, _ => fallback } : fallback;

    private static float ReadFloat(IDictionary d, string key, float fallback) =>
        d.Contains(key) ? d[key] switch { float f => f, int i => i, double db => (float)db, _ => fallback } : fallback;

    private static uint ReadMask(IDictionary d, string key, uint fallback)
    {
        if (!d.Contains(key)) return fallback;
        return d[key] switch
        {
            uint u => u,
            int i => unchecked((uint)i),
            IDictionary sub when sub.Contains("m_Bits") => sub["m_Bits"] switch { uint u => u, int i => unchecked((uint)i), _ => fallback },
            _ => fallback
        };
    }

    private static SerializedPPtrRef ReadPPtr(IDictionary d, string key)
    {
        if (!d.Contains(key) || d[key] is not IDictionary sub) return default;
        if (!sub.Contains("m_FileID") || !sub.Contains("m_PathID")) return default;
        int fid = ReadInt(sub, "m_FileID", 0);
        long pid = sub["m_PathID"] switch { long l => l, int i => i, ulong ul => unchecked((long)ul), _ => 0L };
        return new SerializedPPtrRef(fid, pid);
    }
}
