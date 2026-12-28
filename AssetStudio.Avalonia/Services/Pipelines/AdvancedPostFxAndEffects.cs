#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal enum AdvancedDofMode
{
    Off = 0,
    Gaussian = 1,
    Bokeh = 2,
    Manual = 3
}

internal enum AdvancedFilmGrainType
{
    Thin1 = 0,
    Thin2 = 1,
    Medium1 = 2,
    Medium2 = 3,
    Medium3 = 4,
    Medium4 = 5,
    Medium5 = 6,
    Medium6 = 7,
    Large01 = 8,
    Large02 = 9,
    Custom = 10
}

internal sealed record AdvancedDofOverride(
    AdvancedDofMode? Mode = null,
    float? GaussianStart = null,
    float? GaussianEnd = null,
    float? GaussianMaxRadius = null,
    float? FocusDistance = null,
    float? FocalLength = null,
    float? Aperture = null,
    float? NearFocusStart = null,
    float? NearFocusEnd = null,
    float? FarFocusStart = null,
    float? FarFocusEnd = null,
    float? NearMaxBlur = null,
    float? FarMaxBlur = null)
{
    public int? BladeCount { get; init; }
    public float? BladeCurvature { get; init; }
    public float? BladeRotation { get; init; }
    public bool? HighQualitySampling { get; init; }

    public bool HasAnyOverride =>
        Mode.HasValue || GaussianStart.HasValue || GaussianEnd.HasValue || GaussianMaxRadius.HasValue
        || FocusDistance.HasValue || FocalLength.HasValue || Aperture.HasValue
        || NearFocusStart.HasValue || NearFocusEnd.HasValue || FarFocusStart.HasValue || FarFocusEnd.HasValue
        || NearMaxBlur.HasValue || FarMaxBlur.HasValue
        || BladeCount.HasValue || BladeCurvature.HasValue || BladeRotation.HasValue || HighQualitySampling.HasValue;
}

internal readonly record struct EvaluatedAdvancedDof(
    AdvancedDofMode Mode,
    float GaussianStart,
    float GaussianEnd,
    float GaussianMaxRadius,
    float FocusDistance,
    float FocalLength,
    float Aperture,
    float NearFocusStart,
    float NearFocusEnd,
    float FarFocusStart,
    float FarFocusEnd,
    float NearMaxBlur,
    float FarMaxBlur)
{
    public int BladeCount { get; init; } = 5;
    public float BladeCurvature { get; init; } = 1f;
    public float BladeRotation { get; init; }
    public bool HighQualitySampling { get; init; }

    public static EvaluatedAdvancedDof Default => new(
        Mode: AdvancedDofMode.Off,
        GaussianStart: 10f,
        GaussianEnd: 30f,
        GaussianMaxRadius: 1f,
        FocusDistance: 10f,
        FocalLength: 50f,
        Aperture: 5.6f,
        NearFocusStart: 0f,
        NearFocusEnd: 4f,
        FarFocusStart: 10f,
        FarFocusEnd: 20f,
        NearMaxBlur: 4f,
        FarMaxBlur: 8f);

    public bool IsActive => Mode switch
    {
        AdvancedDofMode.Gaussian => GaussianMaxRadius > 0f && GaussianEnd > GaussianStart,
        AdvancedDofMode.Bokeh => FocalLength > 0f && Aperture > 0f && FocusDistance > 0f,
        AdvancedDofMode.Manual => (NearMaxBlur > 0f && NearFocusEnd > NearFocusStart)
            || (FarMaxBlur > 0f && FarFocusEnd > FarFocusStart),
        _ => false
    };
}

internal sealed record AdvancedMotionBlurOverride(
    float? Intensity = null,
    float? Clamp = null,
    float? MinimumVelocity = null,
    int? Quality = null,
    Vec2? ExplicitScreenVelocity = null)
{
    public float? ShutterAngle { get; init; }
    public float? MaximumVelocity { get; init; }

    public bool HasAnyOverride =>
        Intensity.HasValue || Clamp.HasValue || MinimumVelocity.HasValue
        || Quality.HasValue || ExplicitScreenVelocity.HasValue
        || ShutterAngle.HasValue || MaximumVelocity.HasValue;
}

internal readonly record struct EvaluatedAdvancedMotionBlur(
    float Intensity,
    float Clamp,
    float MinimumVelocity,
    int Quality,
    Vec2 ExplicitScreenVelocity = default)
{
    public float ShutterAngle { get; init; } = 180f;
    public float MaximumVelocity { get; init; }

    public static EvaluatedAdvancedMotionBlur Default => new(0f, 0.05f, 0f, 1, default);

    public bool IsActive =>
        (float.IsFinite(Intensity) && Intensity > 0f && float.IsFinite(Clamp) && Clamp > 0f)
        || ExplicitScreenVelocity.LengthSquared() > 1e-8f;
}

internal sealed record AdvancedChromaticAberrationOverride(
    float? Intensity = null,
    int? MaxSamples = null)
{
    public Scene3DAssetRef? SpectralLut { get; init; }
    public bool HasAnyOverride => Intensity.HasValue || MaxSamples.HasValue || SpectralLut.HasValue;
}

internal readonly record struct EvaluatedAdvancedChromaticAberration(
    float Intensity,
    int MaxSamples)
{
    public Scene3DAssetRef SpectralLut { get; init; }
    public static EvaluatedAdvancedChromaticAberration Default => new(0f, 3);
    public bool IsActive => float.IsFinite(Intensity) && Intensity > 0f;
}

internal sealed record AdvancedFilmGrainOverride(
    AdvancedFilmGrainType? Type = null,
    float? Intensity = null,
    float? Response = null)
{
    public Scene3DAssetRef? CustomTexture { get; init; }
    public float? Size { get; init; }
    public bool? Colored { get; init; }
    public bool HasAnyOverride =>
        Type.HasValue || Intensity.HasValue || Response.HasValue
        || CustomTexture.HasValue || Size.HasValue || Colored.HasValue;
}

internal readonly record struct EvaluatedAdvancedFilmGrain(
    AdvancedFilmGrainType Type,
    float Intensity,
    float Response)
{
    public Scene3DAssetRef CustomTexture { get; init; }
    public float Size { get; init; } = 1f;
    public bool Colored { get; init; }
    public static EvaluatedAdvancedFilmGrain Default => new(AdvancedFilmGrainType.Thin1, 0f, 0.8f);
    public bool IsActive => float.IsFinite(Intensity) && Intensity > 0f;

    public float GrainScalePixels => Type switch
    {
        AdvancedFilmGrainType.Thin1 or AdvancedFilmGrainType.Thin2 => 1.0f,
        AdvancedFilmGrainType.Large01 or AdvancedFilmGrainType.Large02 => 2.5f,
        _ => 1.5f
    } * (float.IsFinite(Size) && Size > 0f ? Size : 1f);
}

internal sealed record AdvancedLensDistortionOverride(
    float? Intensity = null,
    float? XMultiplier = null,
    float? YMultiplier = null,
    Vec2? Center = null,
    float? Scale = null)
{
    public bool HasAnyOverride =>
        Intensity.HasValue || XMultiplier.HasValue || YMultiplier.HasValue || Center.HasValue || Scale.HasValue;
}

internal readonly record struct EvaluatedAdvancedLensDistortion(
    float Intensity,
    float XMultiplier,
    float YMultiplier,
    Vec2 Center,
    float Scale)
{
    public static EvaluatedAdvancedLensDistortion Default => new(0f, 1f, 1f, new Vec2(0.5f, 0.5f), 1f);
    public bool IsActive => float.IsFinite(Intensity) && MathF.Abs(Intensity) > 0.001f;
}

internal sealed record AdvancedSplitToningOverride(
    Vec3? ShadowsColor = null,
    Vec3? HighlightsColor = null,
    float? Balance = null)
{
    public bool HasAnyOverride => ShadowsColor.HasValue || HighlightsColor.HasValue || Balance.HasValue;
}

internal readonly record struct EvaluatedAdvancedSplitToning(
    Vec3 ShadowsColor,
    Vec3 HighlightsColor,
    float Balance)
{
    public static readonly Vec3 NeutralGray = new(0.5f, 0.5f, 0.5f);
    public static EvaluatedAdvancedSplitToning Default => new(NeutralGray, NeutralGray, 0f);

    public bool IsActive =>
        Vec3.DistanceSquared(ShadowsColor, NeutralGray) > 1e-5f
        || Vec3.DistanceSquared(HighlightsColor, NeutralGray) > 1e-5f;
}

internal sealed record AdvancedSsrOverride(
    bool? Enabled = null,
    int? MaxRaySteps = null,
    float? MinSmoothness = null,
    float? SmoothnessFadeStart = null,
    float? ObjectThickness = null,
    float? ScreenFadeDistance = null,
    float? MaxRayDistance = null,
    float? Intensity = null,
    bool? ReflectSky = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue || MaxRaySteps.HasValue || MinSmoothness.HasValue || SmoothnessFadeStart.HasValue
        || ObjectThickness.HasValue || ScreenFadeDistance.HasValue || MaxRayDistance.HasValue
        || Intensity.HasValue || ReflectSky.HasValue;
}

internal readonly record struct EvaluatedAdvancedSsr(
    bool Enabled,
    int MaxRaySteps,
    float MinSmoothness,
    float SmoothnessFadeStart,
    float ObjectThickness,
    float ScreenFadeDistance,
    float MaxRayDistance,
    float Intensity,
    bool ReflectSky)
{
    public static EvaluatedAdvancedSsr Default => new(
        Enabled: false,
        MaxRaySteps: 32,
        MinSmoothness: 0.5f,
        SmoothnessFadeStart: 0.6f,
        ObjectThickness: 0.05f,
        ScreenFadeDistance: 0.1f,
        MaxRayDistance: 30f,
        Intensity: 1f,
        ReflectSky: true);

    public bool IsActive => Enabled && float.IsFinite(Intensity) && Intensity > 0.001f && MaxRaySteps > 0;
}

internal sealed record AdvancedVolumetricFogOverride(
    bool? Enabled = null,
    bool? EnableVolumetricFog = null,
    float? MeanFreePath = null,
    float? Anisotropy = null,
    Vec3? AlbedoLinear = null,
    float? BaseHeight = null,
    float? MaximumHeight = null,
    float? DepthExtent = null,
    float? SliceDistributionUniformity = null,
    float? GlobalLightProbeDimmer = null,
    float? MaxFogDistance = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue || EnableVolumetricFog.HasValue || MeanFreePath.HasValue || Anisotropy.HasValue
        || AlbedoLinear.HasValue || BaseHeight.HasValue || MaximumHeight.HasValue || DepthExtent.HasValue
        || SliceDistributionUniformity.HasValue || GlobalLightProbeDimmer.HasValue || MaxFogDistance.HasValue;
}

internal readonly record struct EvaluatedAdvancedVolumetricFog(
    bool Enabled,
    bool EnableVolumetricFog,
    float MeanFreePath,
    float Anisotropy,
    Vec3 AlbedoLinear,
    float BaseHeight,
    float MaximumHeight,
    float DepthExtent,
    float SliceDistributionUniformity,
    float GlobalLightProbeDimmer,
    float MaxFogDistance)
{
    public static EvaluatedAdvancedVolumetricFog Default => new(
        Enabled: false,
        EnableVolumetricFog: false,
        MeanFreePath: 400f,
        Anisotropy: 0f,
        AlbedoLinear: Vec3.One,
        BaseHeight: 0f,
        MaximumHeight: 50f,
        DepthExtent: 64f,
        SliceDistributionUniformity: 0.75f,
        GlobalLightProbeDimmer: 1f,
        MaxFogDistance: 5000f);

    public bool IsActive =>
        Enabled && EnableVolumetricFog
        && float.IsFinite(MeanFreePath) && MeanFreePath > 0f
        && float.IsFinite(DepthExtent) && DepthExtent > 0f;

    internal static void BlendDistanceParameter(ref float value, float? target, float weight)
    {
        if (target is not { } distance) return;
        if (!(distance > 0f) || !float.IsFinite(distance))
        {
            value = float.NaN;
            return;
        }
        value = weight == 1f ? distance : float.Lerp(value, distance, weight);
    }

    public static EvaluatedAdvancedVolumetricFog FromHdrpFog(in EvaluatedHdrpFog fog) => new(
        Enabled: fog.Enabled,
        EnableVolumetricFog: fog.EnableVolumetricFog,
        MeanFreePath: fog.MeanFreePath,
        Anisotropy: float.IsFinite(fog.Anisotropy) ? Math.Clamp(fog.Anisotropy, -0.9999f, 0.9999f) : 0f,
        AlbedoLinear: Vec3.Max(fog.AlbedoLinear, Vec3.Zero),
        BaseHeight: fog.BaseHeight,
        MaximumHeight: fog.MaximumHeight,
        DepthExtent: fog.DepthExtent,
        SliceDistributionUniformity: float.IsFinite(fog.SliceDistributionUniformity) ? Math.Clamp(fog.SliceDistributionUniformity, 0f, 1f) : 0.75f,
        GlobalLightProbeDimmer: float.IsFinite(fog.GlobalLightProbeDimmer) ? MathF.Max(0f, fog.GlobalLightProbeDimmer) : 1f,
        MaxFogDistance: float.IsFinite(fog.MaxFogDistance) && fog.MaxFogDistance > 0f ? fog.MaxFogDistance : 5000f);
}

internal sealed record AdvancedVolumeOverride(
    bool IsGlobal,
    float Priority,
    float Weight,
    float BlendDistance,
    int Layer,
    Scene3DVolumeCollider[]? Colliders = null,
    AdvancedDofOverride? DepthOfField = null,
    AdvancedMotionBlurOverride? MotionBlur = null,
    AdvancedChromaticAberrationOverride? ChromaticAberration = null,
    AdvancedFilmGrainOverride? FilmGrain = null,
    AdvancedLensDistortionOverride? LensDistortion = null,
    AdvancedSplitToningOverride? SplitToning = null,
    Scene3DUrpWhiteBalanceOverride? WhiteBalance = null,
    Scene3DUrpLiftGammaGainOverride? LiftGammaGain = null,
    Scene3DUrpShadowsMidtonesHighlightsOverride? ShadowsMidtonesHighlights = null,
    AdvancedSsrOverride? ScreenSpaceReflection = null,
    AdvancedVolumetricFogOverride? VolumetricFog = null)
{
    public Scene3DGroupMembership[] Groups { get; init; } = [];
    public Scene3DColorCurvesOverride? ColorCurves { get; init; }
    public Scene3DChannelMixerOverride? ChannelMixer { get; init; }
    public Scene3DColorLookupOverride? ColorLookup { get; init; }
    public Scene3DPaniniProjectionOverride? PaniniProjection { get; init; }
    public bool? StopNaN { get; init; }
    public bool? Dithering { get; init; }

    public bool HasAnyOverride =>
        DepthOfField is { HasAnyOverride: true }
        || MotionBlur is { HasAnyOverride: true }
        || ChromaticAberration is { HasAnyOverride: true }
        || FilmGrain is { HasAnyOverride: true }
        || LensDistortion is { HasAnyOverride: true }
        || SplitToning is { HasAnyOverride: true }
        || WhiteBalance is { HasAnyOverride: true }
        || LiftGammaGain is { HasAnyOverride: true }
        || ShadowsMidtonesHighlights is { HasAnyOverride: true }
        || ScreenSpaceReflection is { HasAnyOverride: true }
        || VolumetricFog is { HasAnyOverride: true }
        || ColorCurves is { HasAnyOverride: true }
        || ChannelMixer is { HasAnyOverride: true }
        || ColorLookup is { HasAnyOverride: true }
        || PaniniProjection is { HasAnyOverride: true }
        || StopNaN.HasValue
        || Dithering.HasValue;
}

internal sealed record AdvancedPostFxVolumeStack(
    AdvancedVolumeOverride? DefaultProfile,
    IReadOnlyList<AdvancedVolumeOverride> Volumes,
    uint DefaultVolumeLayerMask = uint.MaxValue);

internal readonly record struct EvaluatedAdvancedPostFxState(
    EvaluatedAdvancedDof DepthOfField,
    EvaluatedAdvancedMotionBlur MotionBlur,
    EvaluatedAdvancedChromaticAberration ChromaticAberration,
    EvaluatedAdvancedFilmGrain FilmGrain,
    EvaluatedAdvancedLensDistortion LensDistortion,
    EvaluatedAdvancedSplitToning SplitToning,
    Scene3DUrpWhiteBalanceState? WhiteBalance,
    Scene3DUrpLiftGammaGainState? LiftGammaGain,
    Scene3DUrpShadowsMidtonesHighlightsState? ShadowsMidtonesHighlights,
    EvaluatedAdvancedSsr ScreenSpaceReflection,
    EvaluatedAdvancedVolumetricFog VolumetricFog)
{
    public Scene3DColorCurvesState? ColorCurves { get; init; }
    public Scene3DChannelMixerState? ChannelMixer { get; init; }
    public Scene3DColorLookupState? ColorLookup { get; init; }
    public Scene3DPaniniProjectionState? PaniniProjection { get; init; }
    public bool StopNaN { get; init; }
    public bool Dithering { get; init; }

    public static EvaluatedAdvancedPostFxState Disabled => new(
        EvaluatedAdvancedDof.Default,
        EvaluatedAdvancedMotionBlur.Default,
        EvaluatedAdvancedChromaticAberration.Default,
        EvaluatedAdvancedFilmGrain.Default,
        EvaluatedAdvancedLensDistortion.Default,
        EvaluatedAdvancedSplitToning.Default,
        null,
        null,
        null,
        EvaluatedAdvancedSsr.Default,
        EvaluatedAdvancedVolumetricFog.Default);

    public bool HasDof => DepthOfField.IsActive;
    public bool HasMotionBlur => MotionBlur.IsActive;
    public bool HasSplitToning => SplitToning.IsActive;
    public bool HasFinalUberPostFx => LensDistortion.IsActive || ChromaticAberration.IsActive || FilmGrain.IsActive;
    public bool HasSsr => ScreenSpaceReflection.IsActive;
    public bool HasVolumetricFog => VolumetricFog.IsActive;
    public bool HasHdrpExtendedColorGrading =>
        WhiteBalance.HasValue || LiftGammaGain.HasValue || ShadowsMidtonesHighlights.HasValue
        || ColorCurves is { HasAnyCurve: true }
        || ChannelMixer is { IsIdentity: false }
        || ColorLookup is { IsActive: true }
        || PaniniProjection is { IsActive: true };

    public bool HasAnyActiveEffect =>
        HasDof || HasMotionBlur || HasSplitToning || HasFinalUberPostFx
        || HasSsr || HasVolumetricFog || HasHdrpExtendedColorGrading
        || StopNaN || Dithering;
}

internal sealed record Scene3DPlanarReflectionProbe(
    string Name,
    Vec3 PlaneOriginUnity,
    Vec3 PlaneNormalUnity,
    Vec3 PlaneRightUnity,
    Vec3 PlaneForwardUnity,
    Vec2 HalfExtents,
    float PlaneThickness = 0.25f,
    float ClipPlaneOffset = 0.01f,
    int Resolution = 256,
    float Intensity = 1f,
    float Weight = 1f,
    float BlendDistance = 0.25f,
    uint LightLayerMask = uint.MaxValue,
    bool IsEnabled = true)
{
    public static Scene3DPlanarReflectionProbe CreateHorizontal(
        string name,
        Vec3 planeOriginUnity,
        Vec2 halfExtents,
        int resolution = 256,
        float intensity = 1f,
        float planeThickness = 0.25f,
        float blendDistance = 0.25f) => new(
        Name: name,
        PlaneOriginUnity: planeOriginUnity,
        PlaneNormalUnity: Vec3.UnitY,
        PlaneRightUnity: Vec3.UnitX,
        PlaneForwardUnity: Vec3.UnitZ,
        HalfExtents: halfExtents,
        PlaneThickness: planeThickness,
        ClipPlaneOffset: 0.01f,
        Resolution: Math.Clamp(resolution, 64, 1024),
        Intensity: Math.Clamp(intensity, 0f, 4f),
        Weight: 1f,
        BlendDistance: MathF.Max(0.01f, blendDistance),
        LightLayerMask: uint.MaxValue,
        IsEnabled: true);

    public static Scene3DPlanarReflectionProbe? FromReflectionProbeInfo(Scene3DReflectionProbeInfo probe)
    {
        if (probe == null || !probe.IsEnabled || probe.ProbeType != 1)
        {
            return null;
        }

        var originRh = probe.WorldPositionRH + probe.BoxOffsetRH;
        var originUnity = new Vec3(-originRh.X, originRh.Y, originRh.Z);
        var q = probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f
            ? Quat.Conjugate(Quat.Normalize(probe.WorldToProbeRotationUnity))
            : Quat.Identity;
        var normal = NormalizeOrFallback(Vec3.Transform(Vec3.UnitY, q), Vec3.UnitY);
        var right = NormalizeOrFallback(Vec3.Transform(Vec3.UnitX, q), Vec3.UnitX);
        var forward = NormalizeOrFallback(Vec3.Cross(normal, right), Vec3.UnitZ);
        right = NormalizeOrFallback(Vec3.Cross(forward, normal), Vec3.UnitX);

        var half = Vec3.Abs(probe.BoxSize) * 0.5f;
        float extX = float.IsFinite(half.X) && half.X > 0.05f ? half.X : 10f;
        float extZ = float.IsFinite(half.Z) && half.Z > 0.05f ? half.Z : 10f;
        float thickness = float.IsFinite(half.Y) && half.Y > 0.02f ? Math.Clamp(half.Y, 0.05f, 1.5f) : 0.25f;

        return new Scene3DPlanarReflectionProbe(
            Name: probe.Name,
            PlaneOriginUnity: originUnity,
            PlaneNormalUnity: normal,
            PlaneRightUnity: right,
            PlaneForwardUnity: forward,
            HalfExtents: new Vec2(extX, extZ),
            PlaneThickness: thickness,
            ClipPlaneOffset: 0.01f,
            Resolution: 256,
            Intensity: float.IsFinite(probe.Intensity) ? Math.Clamp(probe.Intensity, 0f, 4f) : 1f,
            Weight: float.IsFinite(probe.ProbeWeight) ? Math.Clamp(probe.ProbeWeight, 0f, 1f) : 1f,
            BlendDistance: float.IsFinite(probe.BlendDistance) && probe.BlendDistance > 0.01f ? probe.BlendDistance : 0.25f,
            LightLayerMask: probe.LightLayerMask,
            IsEnabled: probe.IsEnabled);
    }

    public static Mat4 ComputeReflectionMatrix(Vec3 planeOriginUnity, Vec3 planeNormalUnity)
    {
        var n = NormalizeOrFallback(planeNormalUnity, Vec3.UnitY);
        float d = -Vec3.Dot(n, planeOriginUnity);
        return new Mat4(
            1f - 2f * n.X * n.X, -2f * n.X * n.Y,      -2f * n.X * n.Z,      0f,
            -2f * n.Y * n.X,     1f - 2f * n.Y * n.Y,  -2f * n.Y * n.Z,      0f,
            -2f * n.Z * n.X,     -2f * n.Z * n.Y,      1f - 2f * n.Z * n.Z,  0f,
            -2f * d * n.X,       -2f * d * n.Y,        -2f * d * n.Z,        1f);
    }

    public static Vec3 ReflectPoint(Vec3 pointUnity, Vec3 planeOriginUnity, Vec3 planeNormalUnity)
    {
        var n = NormalizeOrFallback(planeNormalUnity, Vec3.UnitY);
        float signedDist = Vec3.Dot(pointUnity - planeOriginUnity, n);
        return pointUnity - 2f * signedDist * n;
    }

    public static float EvaluateWeight(Scene3DPlanarReflectionProbe probe, Vec3 eyeUnity, uint lightLayerMask = uint.MaxValue)
    {
        if (probe == null || !probe.IsEnabled || probe.Intensity <= 1e-4f || probe.Weight <= 1e-4f)
        {
            return 0f;
        }
        if ((probe.LightLayerMask & lightLayerMask) == 0u)
        {
            return 0f;
        }
        var n = NormalizeOrFallback(probe.PlaneNormalUnity, Vec3.UnitY);
        float eyeSide = Vec3.Dot(eyeUnity - probe.PlaneOriginUnity, n);
        if (!float.IsFinite(eyeSide) || eyeSide <= -0.1f)
        {
            return 0f;
        }
        return Math.Clamp(probe.Weight, 0f, 1f);
    }

    public static bool TrySelectBest(
        IReadOnlyList<Scene3DPlanarReflectionProbe>? probes,
        Vec3 eyeUnity,
        out Scene3DPlanarReflectionProbe best,
        uint lightLayerMask = uint.MaxValue)
    {
        best = null!;
        if (probes is null or { Count: 0 })
        {
            return false;
        }

        float bestScore = float.NegativeInfinity;
        for (int i = 0; i < probes.Count; i++)
        {
            var candidate = probes[i];
            float w = EvaluateWeight(candidate, eyeUnity, lightLayerMask);
            if (w <= 0f)
            {
                continue;
            }
            float distSq = Vec3.DistanceSquared(eyeUnity, candidate.PlaneOriginUnity);
            float score = w / (1f + MathF.Sqrt(MathF.Max(0f, distSq)) * 0.05f);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best != null;
    }

    private static Vec3 NormalizeOrFallback(Vec3 v, Vec3 fallback)
    {
        float lenSq = v.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
    }
}

internal readonly record struct AdaptiveProbeVolumeSample(
    Vec3 WorldPositionUnity,
    Vec3 L0,
    Vec3 L1X,
    Vec3 L1Y,
    Vec3 L1Z,
    float Validity = 1f,
    Vec3 L2_0 = default,
    Vec3 L2_1 = default,
    Vec3 L2_2 = default,
    Vec3 L2_3 = default,
    Vec3 L2_C = default);

internal readonly record struct AdaptiveProbeVolumeShaderParams(
    float EnableProbeVolumes,
    float ProbeVolumeCount,
    Vec4 PoolDimCellInMeters,
    Vec4 PoolDimMinBrickSize,
    Vec4 RcpPoolDimXY,
    Vec4 MinCellPosNoise,
    Vec4 BiasesCellInMinBrickMinBrickSize,
    Vec4 WeightMinLoadedCell,
    Vec4 MinLoadedCellInEntriesIndirectionDim,
    Vec4 MaxLoadedCellInEntriesRcpIndirectionDim,
    Vec4 EntryCountXXYLeakReduction);

internal sealed class AdaptiveProbeVolumeData
{
    public Vec3 WorldMinUnity { get; }
    public Vec3 WorldMaxUnity { get; }
    public int GridX { get; }
    public int GridY { get; }
    public int GridZ { get; }
    public float Intensity { get; }
    public Vec3[] L0 { get; }
    public Vec3[] L1X { get; }
    public Vec3[] L1Y { get; }
    public Vec3[] L1Z { get; }
    public Vec3[]? L2_0 { get; }
    public Vec3[]? L2_1 { get; }
    public Vec3[]? L2_2 { get; }
    public Vec3[]? L2_3 { get; }
    public Vec3[]? L2_C { get; }
    public bool HasL2Bands => L2_0 != null && L2_1 != null && L2_2 != null && L2_3 != null && L2_C != null;
    public bool HasSpatialVariation { get; }
    public bool IsOriginallySerialized { get; init; }
    public string SourceAssetKind { get; init; } = string.Empty;
    public int CellCount { get; init; }
    public int L0ChunkSize { get; init; }
    public int L1ChunkSize { get; init; }
    public int L2ChunkSize { get; init; }
    public float[]? Validity { get; init; }
    public Vec4[]? SkyOcclusionL0L1 { get; init; }
    public byte[]? SkyShadingDirectionIndices { get; init; }
    public bool HasValidity => Validity != null && Validity.Length == L0.Length;
    public bool HasSkyOcclusion => SkyOcclusionL0L1 != null && SkyOcclusionL0L1.Length == L0.Length;
    public int BrickCount { get; }
    public float MinBrickSizeMeters { get; }
    public float CellSizeMeters { get; }
    public UnityShaderShVectors AverageSh { get; }
    public UnityShaderShVectors AverageShUnscaled { get; }

    public bool IsValid => GridX > 0 && GridY > 0 && GridZ > 0
        && L0.Length == GridX * GridY * GridZ
        && L1X.Length == L0.Length && L1Y.Length == L0.Length && L1Z.Length == L0.Length
        && Intensity > 1e-4f;

    private AdaptiveProbeVolumeData(
        Vec3 worldMinUnity,
        Vec3 worldMaxUnity,
        int gridX,
        int gridY,
        int gridZ,
        float intensity,
        Vec3[] l0,
        Vec3[] l1x,
        Vec3[] l1y,
        Vec3[] l1z,
        int brickCount,
        Vec3[]? l2_0 = null,
        Vec3[]? l2_1 = null,
        Vec3[]? l2_2 = null,
        Vec3[]? l2_3 = null,
        Vec3[]? l2_c = null)
    {
        WorldMinUnity = worldMinUnity;
        WorldMaxUnity = Vec3.Max(worldMaxUnity, worldMinUnity + new Vec3(0.05f));
        GridX = gridX;
        GridY = gridY;
        GridZ = gridZ;
        Intensity = float.IsFinite(intensity) ? Math.Clamp(intensity, 0f, 8f) : 1f;
        L0 = l0;
        L1X = l1x;
        L1Y = l1y;
        L1Z = l1z;
        L2_0 = l2_0;
        L2_1 = l2_1;
        L2_2 = l2_2;
        L2_3 = l2_3;
        L2_C = l2_c;
        BrickCount = Math.Max(1, brickCount);

        var extent = WorldMaxUnity - WorldMinUnity;
        float stepX = extent.X / MathF.Max(1f, gridX);
        float stepY = extent.Y / MathF.Max(1f, gridY);
        float stepZ = extent.Z / MathF.Max(1f, gridZ);
        MinBrickSizeMeters = MathF.Max(0.1f, MathF.Min(stepX, MathF.Min(stepY, stepZ)));
        CellSizeMeters = MathF.Max(MinBrickSizeMeters, MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z)));

        var avgL0 = Vec3.Zero;
        var avgL1X = Vec3.Zero;
        var avgL1Y = Vec3.Zero;
        var avgL1Z = Vec3.Zero;
        var avgL2_0 = Vec3.Zero;
        var avgL2_1 = Vec3.Zero;
        var avgL2_2 = Vec3.Zero;
        var avgL2_3 = Vec3.Zero;
        var avgL2_C = Vec3.Zero;
        bool hasL2 = HasL2Bands;
        float maxDelta = 0f;
        int n = l0.Length;
        for (int i = 0; i < n; i++)
        {
            avgL0 += l0[i];
            avgL1X += l1x[i];
            avgL1Y += l1y[i];
            avgL1Z += l1z[i];
            if (hasL2)
            {
                avgL2_0 += l2_0![i];
                avgL2_1 += l2_1![i];
                avgL2_2 += l2_2![i];
                avgL2_3 += l2_3![i];
                avgL2_C += l2_c![i];
            }
        }
        if (n > 0)
        {
            float invN = 1f / n;
            avgL0 *= invN;
            avgL1X *= invN;
            avgL1Y *= invN;
            avgL1Z *= invN;
            if (hasL2)
            {
                avgL2_0 *= invN;
                avgL2_1 *= invN;
                avgL2_2 *= invN;
                avgL2_3 *= invN;
                avgL2_C *= invN;
            }
            for (int i = 0; i < n; i++)
            {
                float d = Vec3.DistanceSquared(l0[i], avgL0)
                    + Vec3.DistanceSquared(l1x[i], avgL1X)
                    + Vec3.DistanceSquared(l1y[i], avgL1Y)
                    + Vec3.DistanceSquared(l1z[i], avgL1Z);
                if (d > maxDelta) maxDelta = d;
            }
        }
        HasSpatialVariation = n > 1 && maxDelta > 1e-5f;
        AverageShUnscaled = hasL2
            ? PackUnityShL2(avgL0, avgL1X, avgL1Y, avgL1Z, avgL2_0, avgL2_1, avgL2_2, avgL2_3, avgL2_C)
            : PackUnitySh(avgL0, avgL1X, avgL1Y, avgL1Z);
        AverageSh = hasL2
            ? PackUnityShL2(avgL0 * Intensity, avgL1X * Intensity, avgL1Y * Intensity, avgL1Z * Intensity,
                avgL2_0 * Intensity, avgL2_1 * Intensity, avgL2_2 * Intensity, avgL2_3 * Intensity, avgL2_C * Intensity)
            : PackUnitySh(avgL0 * Intensity, avgL1X * Intensity, avgL1Y * Intensity, avgL1Z * Intensity);
    }

    public static AdaptiveProbeVolumeData FromBrickGrid(
        Vec3 worldMinUnity,
        Vec3 worldMaxUnity,
        int gridX,
        int gridY,
        int gridZ,
        Vec3[] l0,
        Vec3[]? l1x = null,
        Vec3[]? l1y = null,
        Vec3[]? l1z = null,
        float intensity = 1f,
        int brickCount = 1,
        Vec3[]? l2_0 = null,
        Vec3[]? l2_1 = null,
        Vec3[]? l2_2 = null,
        Vec3[]? l2_3 = null,
        Vec3[]? l2_c = null,
        bool isOriginallySerialized = false,
        string sourceAssetKind = "SyntheticBrickGrid",
        float[]? validity = null,
        Vec4[]? skyOcclusionL0L1 = null,
        byte[]? skyShadingDirectionIndices = null,
        int cellCount = 0,
        int l0ChunkSize = 0,
        int l1ChunkSize = 0,
        int l2ChunkSize = 0)
    {
        if (gridX <= 0 || gridY <= 0 || gridZ <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(gridX), "APV grid dimensions must be positive.");
        }
        int total = checked(gridX * gridY * gridZ);
        if (l0 == null || l0.Length != total)
        {
            throw new ArgumentException($"APV L0 array must contain exactly {total} samples.", nameof(l0));
        }

        var copyL0 = new Vec3[total];
        var copyL1X = new Vec3[total];
        var copyL1Y = new Vec3[total];
        var copyL1Z = new Vec3[total];
        bool includeL2 = l2_0 != null || l2_1 != null || l2_2 != null || l2_3 != null || l2_c != null;
        Vec3[]? copyL2_0 = includeL2 ? new Vec3[total] : null;
        Vec3[]? copyL2_1 = includeL2 ? new Vec3[total] : null;
        Vec3[]? copyL2_2 = includeL2 ? new Vec3[total] : null;
        Vec3[]? copyL2_3 = includeL2 ? new Vec3[total] : null;
        Vec3[]? copyL2_C = includeL2 ? new Vec3[total] : null;
        for (int i = 0; i < total; i++)
        {
            copyL0[i] = SanitizeNonNegative(l0[i]);
            if (l1x != null && i < l1x.Length) copyL1X[i] = SanitizeSigned(l1x[i]);
            if (l1y != null && i < l1y.Length) copyL1Y[i] = SanitizeSigned(l1y[i]);
            if (l1z != null && i < l1z.Length) copyL1Z[i] = SanitizeSigned(l1z[i]);
            if (includeL2)
            {
                if (l2_0 != null && i < l2_0.Length) copyL2_0![i] = SanitizeSigned(l2_0[i]);
                if (l2_1 != null && i < l2_1.Length) copyL2_1![i] = SanitizeSigned(l2_1[i]);
                if (l2_2 != null && i < l2_2.Length) copyL2_2![i] = SanitizeSigned(l2_2[i]);
                if (l2_3 != null && i < l2_3.Length) copyL2_3![i] = SanitizeSigned(l2_3[i]);
                if (l2_c != null && i < l2_c.Length) copyL2_C![i] = SanitizeSigned(l2_c[i]);
            }
        }

        float[]? copyValidity = null;
        if (validity is { Length: > 0 })
        {
            copyValidity = new float[total];
            for (int i = 0; i < total; i++)
            {
                float v = i < validity.Length ? validity[i] : 1f;
                copyValidity[i] = float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 1f;
            }
        }

        Vec4[]? copySkyOcc = null;
        if (skyOcclusionL0L1 is { Length: > 0 })
        {
            copySkyOcc = new Vec4[total];
            for (int i = 0; i < total; i++)
            {
                var v = i < skyOcclusionL0L1.Length ? skyOcclusionL0L1[i] : Vec4.One;
                copySkyOcc[i] = new Vec4(
                    float.IsFinite(v.X) ? v.X : 0f,
                    float.IsFinite(v.Y) ? v.Y : 0f,
                    float.IsFinite(v.Z) ? v.Z : 0f,
                    float.IsFinite(v.W) ? Math.Clamp(v.W, 0f, 1f) : 1f);
            }
        }

        byte[]? copySkyDirs = skyShadingDirectionIndices is { Length: > 0 }
            ? (byte[])skyShadingDirectionIndices.Clone()
            : null;

        return new AdaptiveProbeVolumeData(
            worldMinUnity, worldMaxUnity, gridX, gridY, gridZ, intensity,
            copyL0, copyL1X, copyL1Y, copyL1Z, brickCount,
            copyL2_0, copyL2_1, copyL2_2, copyL2_3, copyL2_C)
        {
            IsOriginallySerialized = isOriginallySerialized,
            SourceAssetKind = sourceAssetKind,
            CellCount = Math.Max(0, cellCount),
            L0ChunkSize = Math.Max(0, l0ChunkSize),
            L1ChunkSize = Math.Max(0, l1ChunkSize),
            L2ChunkSize = Math.Max(0, l2ChunkSize),
            Validity = copyValidity,
            SkyOcclusionL0L1 = copySkyOcc,
            SkyShadingDirectionIndices = copySkyDirs
        };
    }

    public static AdaptiveProbeVolumeData FromProbes(
        IReadOnlyList<AdaptiveProbeVolumeSample> samples,
        int gridX = 8,
        int gridY = 4,
        int gridZ = 8,
        float intensity = 1f)
    {
        if (samples is null or { Count: 0 })
        {
            throw new ArgumentException("At least one APV probe sample is required.", nameof(samples));
        }

        gridX = Math.Max(1, gridX);
        gridY = Math.Max(1, gridY);
        gridZ = Math.Max(1, gridZ);

        var min = new Vec3(float.PositiveInfinity);
        var max = new Vec3(float.NegativeInfinity);
        for (int i = 0; i < samples.Count; i++)
        {
            min = Vec3.Min(min, samples[i].WorldPositionUnity);
            max = Vec3.Max(max, samples[i].WorldPositionUnity);
        }
        var pad = Vec3.Max((max - min) * 0.1f, new Vec3(0.5f));
        min -= pad;
        max += pad;

        int total = checked(gridX * gridY * gridZ);
        var l0 = new Vec3[total];
        var l1x = new Vec3[total];
        var l1y = new Vec3[total];
        var l1z = new Vec3[total];
        var size = max - min;

        for (int z = 0; z < gridZ; z++)
        {
            float tz = (z + 0.5f) / gridZ;
            for (int y = 0; y < gridY; y++)
            {
                float ty = (y + 0.5f) / gridY;
                for (int x = 0; x < gridX; x++)
                {
                    float tx = (x + 0.5f) / gridX;
                    var p = new Vec3(min.X + tx * size.X, min.Y + ty * size.Y, min.Z + tz * size.Z);
                    Vec3 acc0 = default, accX = default, accY = default, accZ = default;
                    float wSum = 0f;
                    for (int s = 0; s < samples.Count; s++)
                    {
                        var sp = samples[s];
                        if (sp.Validity <= 1e-4f) continue;
                        float dSq = Vec3.DistanceSquared(p, sp.WorldPositionUnity);
                        float w = sp.Validity / (dSq + 0.04f);
                        acc0 += sp.L0 * w;
                        accX += sp.L1X * w;
                        accY += sp.L1Y * w;
                        accZ += sp.L1Z * w;
                        wSum += w;
                    }
                    int idx = (z * gridY + y) * gridX + x;
                    if (wSum > 1e-6f)
                    {
                        float inv = 1f / wSum;
                        l0[idx] = SanitizeNonNegative(acc0 * inv);
                        l1x[idx] = SanitizeSigned(accX * inv);
                        l1y[idx] = SanitizeSigned(accY * inv);
                        l1z[idx] = SanitizeSigned(accZ * inv);
                    }
                }
            }
        }

        return new AdaptiveProbeVolumeData(min, max, gridX, gridY, gridZ, intensity, l0, l1x, l1y, l1z, samples.Count)
        {
            IsOriginallySerialized = false,
            SourceAssetKind = "ScatteredSamples"
        };
    }

    public bool TrySampleValidity(Vec3 worldPosUnity, out float validity)
    {
        validity = 1f;
        if (!IsValid || Validity == null || Validity.Length != L0.Length)
        {
            return false;
        }

        var size = WorldMaxUnity - WorldMinUnity;
        var uvw = Vec3.Clamp(new Vec3(
            (worldPosUnity.X - WorldMinUnity.X) / MathF.Max(size.X, 1e-4f),
            (worldPosUnity.Y - WorldMinUnity.Y) / MathF.Max(size.Y, 1e-4f),
            (worldPosUnity.Z - WorldMinUnity.Z) / MathF.Max(size.Z, 1e-4f)), Vec3.Zero, Vec3.One);

        float fx = uvw.X * (GridX - 1);
        float fy = uvw.Y * (GridY - 1);
        float fz = uvw.Z * (GridZ - 1);
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, GridX - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, GridY - 1);
        int z0 = Math.Clamp((int)MathF.Floor(fz), 0, GridZ - 1);
        int x1 = Math.Min(x0 + 1, GridX - 1);
        int y1 = Math.Min(y0 + 1, GridY - 1);
        int z1 = Math.Min(z0 + 1, GridZ - 1);
        float tx = fx - x0, ty = fy - y0, tz = fz - z0;
        int Idx(int x, int y, int z) => (z * GridY + y) * GridX + x;
        float c00 = float.Lerp(Validity[Idx(x0, y0, z0)], Validity[Idx(x1, y0, z0)], tx);
        float c10 = float.Lerp(Validity[Idx(x0, y1, z0)], Validity[Idx(x1, y1, z0)], tx);
        float c01 = float.Lerp(Validity[Idx(x0, y0, z1)], Validity[Idx(x1, y0, z1)], tx);
        float c11 = float.Lerp(Validity[Idx(x0, y1, z1)], Validity[Idx(x1, y1, z1)], tx);
        validity = Math.Clamp(float.Lerp(float.Lerp(c00, c10, ty), float.Lerp(c01, c11, ty), tz), 0f, 1f);
        return true;
    }

    public byte[] PackValidityAsRgba8()
    {
        int count = L0.Length;
        var bytes = new byte[checked(count * 4)];
        for (int i = 0; i < count; i++)
        {
            byte v = Validity != null && i < Validity.Length
                ? (byte)Math.Clamp((int)MathF.Round(Validity[i] * 255f), 0, 255)
                : (byte)255;
            int o = i * 4;
            bytes[o] = v;
            bytes[o + 1] = v;
            bytes[o + 2] = v;
            bytes[o + 3] = v;
        }
        return bytes;
    }

    public Half[] PackSkyOcclusionAsRgba16F()
    {
        int count = L0.Length;
        var data = new Half[checked(count * 4)];
        for (int i = 0; i < count; i++)
        {
            var s = SkyOcclusionL0L1 != null && i < SkyOcclusionL0L1.Length ? SkyOcclusionL0L1[i] : Vec4.One;
            int o = i * 4;
            data[o + 0] = (Half)Math.Clamp(float.IsFinite(s.X) ? s.X : 0f, (float)Half.MinValue, (float)Half.MaxValue);
            data[o + 1] = (Half)Math.Clamp(float.IsFinite(s.Y) ? s.Y : 0f, (float)Half.MinValue, (float)Half.MaxValue);
            data[o + 2] = (Half)Math.Clamp(float.IsFinite(s.Z) ? s.Z : 0f, (float)Half.MinValue, (float)Half.MaxValue);
            data[o + 3] = (Half)Math.Clamp(float.IsFinite(s.W) ? s.W : 1f, 0f, 1f);
        }
        return data;
    }

    public bool TryEvaluateSh(Vec3 worldPosUnity, out UnityShaderShVectors sh, out float blendWeight)
    {
        sh = default;
        blendWeight = 0f;
        if (!IsValid)
        {
            return false;
        }

        var size = WorldMaxUnity - WorldMinUnity;
        var uvw = new Vec3(
            (worldPosUnity.X - WorldMinUnity.X) / MathF.Max(size.X, 1e-4f),
            (worldPosUnity.Y - WorldMinUnity.Y) / MathF.Max(size.Y, 1e-4f),
            (worldPosUnity.Z - WorldMinUnity.Z) / MathF.Max(size.Z, 1e-4f));

        var clamped = Vec3.Clamp(uvw, Vec3.Zero, Vec3.One);
        float fx = clamped.X * (GridX - 1);
        float fy = clamped.Y * (GridY - 1);
        float fz = clamped.Z * (GridZ - 1);

        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, GridX - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, GridY - 1);
        int z0 = Math.Clamp((int)MathF.Floor(fz), 0, GridZ - 1);
        int x1 = Math.Min(x0 + 1, GridX - 1);
        int y1 = Math.Min(y0 + 1, GridY - 1);
        int z1 = Math.Min(z0 + 1, GridZ - 1);
        float tx = fx - x0;
        float ty = fy - y0;
        float tz = fz - z0;

        var s0 = Trilinear(L0, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
        var sx = Trilinear(L1X, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
        var sy = Trilinear(L1Y, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
        var sz = Trilinear(L1Z, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;

        if (HasL2Bands)
        {
            var s2_0 = Trilinear(L2_0!, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
            var s2_1 = Trilinear(L2_1!, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
            var s2_2 = Trilinear(L2_2!, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
            var s2_3 = Trilinear(L2_3!, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
            var s2_c = Trilinear(L2_C!, x0, x1, y0, y1, z0, z1, tx, ty, tz) * Intensity;
            sh = PackUnityShL2(s0, sx, sy, sz, s2_0, s2_1, s2_2, s2_3, s2_c);
        }
        else
        {
            sh = PackUnitySh(s0, sx, sy, sz);
        }
        var outside = Vec3.Max(Vec3.Zero, Vec3.Max(Vec3.Zero - uvw, uvw - Vec3.One));
        float distOut = outside.Length();
        blendWeight = Math.Clamp(1f - distOut * 4f, 0f, 1f);
        return blendWeight > 0f;
    }

    public AdaptiveProbeVolumeShaderParams BuildShaderSamplingParameters(float weight = 1f)
    {
        if (!IsValid)
        {
            return new AdaptiveProbeVolumeShaderParams(
                EnableProbeVolumes: 0f,
                ProbeVolumeCount: 0f,
                PoolDimCellInMeters: Vec4.One,
                PoolDimMinBrickSize: Vec4.One,
                RcpPoolDimXY: Vec4.One,
                MinCellPosNoise: Vec4.Zero,
                BiasesCellInMinBrickMinBrickSize: new Vec4(0f, 0f, 1f, 1f),
                WeightMinLoadedCell: new Vec4(0f, 1f, 1f, 1f),
                MinLoadedCellInEntriesIndirectionDim: new Vec4(0f, 0f, 0f, 1f),
                MaxLoadedCellInEntriesRcpIndirectionDim: new Vec4(0f, 0f, 0f, 1f),
                EntryCountXXYLeakReduction: new Vec4(1f, 1f, 1f, 0f));
        }

        float cellInMinBricks = MathF.Max(1f, CellSizeMeters / MathF.Max(MinBrickSizeMeters, 1e-3f));
        float invGx = 1f / MathF.Max(1f, GridX);
        float invGy = 1f / MathF.Max(1f, GridY);
        float invGz = 1f / MathF.Max(1f, GridZ);
        return new AdaptiveProbeVolumeShaderParams(
            EnableProbeVolumes: 1f,
            ProbeVolumeCount: BrickCount,
            PoolDimCellInMeters: new Vec4(GridX, GridY, GridZ, CellSizeMeters),
            PoolDimMinBrickSize: new Vec4(GridX, GridY, GridZ, MinBrickSizeMeters),
            RcpPoolDimXY: new Vec4(invGx, invGy, invGz, 1f),
            MinCellPosNoise: new Vec4(WorldMinUnity, 0f),
            BiasesCellInMinBrickMinBrickSize: new Vec4(0.1f, 0.1f, cellInMinBricks, MinBrickSizeMeters),
            WeightMinLoadedCell: new Vec4(Math.Clamp(weight * Intensity, 0f, 1f), WorldMinUnity.X, WorldMinUnity.Y, WorldMinUnity.Z),
            MinLoadedCellInEntriesIndirectionDim: new Vec4(0f, 0f, 0f, MathF.Max(1f, BrickCount)),
            MaxLoadedCellInEntriesRcpIndirectionDim: new Vec4(GridX - 1, GridY - 1, GridZ - 1, 1f / MathF.Max(1f, BrickCount)),
            EntryCountXXYLeakReduction: new Vec4(GridX, GridX * GridY, GridZ, 1f));
    }

    internal static UnityShaderShVectors PackUnityShL2(
        Vec3 l0, Vec3 l1x, Vec3 l1y, Vec3 l1z,
        Vec3 l2_0, Vec3 l2_1, Vec3 l2_2, Vec3 l2_3, Vec3 l2_c) => new(
        ShAr: new Vec4(l1x.X, l1y.X, l1z.X, l0.X),
        ShAg: new Vec4(l1x.Y, l1y.Y, l1z.Y, l0.Y),
        ShAb: new Vec4(l1x.Z, l1y.Z, l1z.Z, l0.Z),
        ShBr: new Vec4(l2_0.X, l2_1.X, l2_2.X, l2_3.X),
        ShBg: new Vec4(l2_0.Y, l2_1.Y, l2_2.Y, l2_3.Y),
        ShBb: new Vec4(l2_0.Z, l2_1.Z, l2_2.Z, l2_3.Z),
        ShC: new Vec4(l2_c.X, l2_c.Y, l2_c.Z, 1f));

    public Half[] PackBandAsRgba16F(Vec3[] band)
    {
        var data = new Half[checked(band.Length * 4)];
        for (int i = 0; i < band.Length; i++)
        {
            int o = i * 4;
            data[o + 0] = (Half)Math.Clamp(band[i].X, (float)Half.MinValue, (float)Half.MaxValue);
            data[o + 1] = (Half)Math.Clamp(band[i].Y, (float)Half.MinValue, (float)Half.MaxValue);
            data[o + 2] = (Half)Math.Clamp(band[i].Z, (float)Half.MinValue, (float)Half.MaxValue);
            data[o + 3] = (Half)1f;
        }
        return data;
    }

    private Vec3 Trilinear(Vec3[] data, int x0, int x1, int y0, int y1, int z0, int z1, float tx, float ty, float tz)
    {
        int Idx(int x, int y, int z) => (z * GridY + y) * GridX + x;
        var c000 = data[Idx(x0, y0, z0)];
        var c100 = data[Idx(x1, y0, z0)];
        var c010 = data[Idx(x0, y1, z0)];
        var c110 = data[Idx(x1, y1, z0)];
        var c001 = data[Idx(x0, y0, z1)];
        var c101 = data[Idx(x1, y0, z1)];
        var c011 = data[Idx(x0, y1, z1)];
        var c111 = data[Idx(x1, y1, z1)];

        var c00 = Vec3.Lerp(c000, c100, tx);
        var c10 = Vec3.Lerp(c010, c110, tx);
        var c01 = Vec3.Lerp(c001, c101, tx);
        var c11 = Vec3.Lerp(c011, c111, tx);
        var c0 = Vec3.Lerp(c00, c10, ty);
        var c1 = Vec3.Lerp(c01, c11, ty);
        return Vec3.Lerp(c0, c1, tz);
    }

    internal static UnityShaderShVectors PackUnitySh(Vec3 l0, Vec3 l1x, Vec3 l1y, Vec3 l1z) => new(
        ShAr: new Vec4(l1x.X, l1y.X, l1z.X, l0.X),
        ShAg: new Vec4(l1x.Y, l1y.Y, l1z.Y, l0.Y),
        ShAb: new Vec4(l1x.Z, l1y.Z, l1z.Z, l0.Z),
        ShBr: Vec4.Zero,
        ShBg: Vec4.Zero,
        ShBb: Vec4.Zero,
        ShC: Vec4.Zero);

    private static Vec3 SanitizeNonNegative(Vec3 v) => new(
        float.IsFinite(v.X) ? MathF.Max(0f, v.X) : 0f,
        float.IsFinite(v.Y) ? MathF.Max(0f, v.Y) : 0f,
        float.IsFinite(v.Z) ? MathF.Max(0f, v.Z) : 0f);

    private static Vec3 SanitizeSigned(Vec3 v) => new(
        float.IsFinite(v.X) ? Math.Clamp(v.X, -64f, 64f) : 0f,
        float.IsFinite(v.Y) ? Math.Clamp(v.Y, -64f, 64f) : 0f,
        float.IsFinite(v.Z) ? Math.Clamp(v.Z, -64f, 64f) : 0f);
}

internal static class AdvancedPostFxEvaluator
{
    internal static EvaluatedAdvancedPostFxState Evaluate(
        AdvancedPostFxVolumeStack? stack,
        Vec3 eyeUnity,
        uint volumeLayerMask = uint.MaxValue,
        ReadOnlySpan<int> selections = default)
    {
        if (stack == null)
        {
            return EvaluatedAdvancedPostFxState.Disabled;
        }

        var acc = Accumulator.CreateDefaults();
        if (stack.DefaultProfile is { HasAnyOverride: true } defaultProfile)
        {
            ApplyOverrides(defaultProfile, 1f, ref acc);
        }

        if (stack.Volumes is { Count: > 0 } volumes)
        {
            int count = volumes.Count;
            bool isSorted = true;
            for (int i = 1; i < count; i++)
            {
                if (volumes[i].Priority < volumes[i - 1].Priority)
                {
                    isSorted = false;
                    break;
                }
            }

            if (isSorted)
            {
                for (int i = 0; i < count; i++)
                {
                    ApplyVolume(volumes[i], eyeUnity, volumeLayerMask, selections, ref acc);
                }
            }
            else
            {
                Span<int> order = count <= 64 ? stackalloc int[count] : new int[count];
                for (int i = 0; i < count; i++) order[i] = i;
                for (int i = 1; i < count; i++)
                {
                    int key = order[i];
                    float keyPrio = volumes[key].Priority;
                    int j = i - 1;
                    while (j >= 0 && volumes[order[j]].Priority > keyPrio)
                    {
                        order[j + 1] = order[j];
                        j--;
                    }
                    order[j + 1] = key;
                }
                for (int i = 0; i < count; i++)
                {
                    ApplyVolume(volumes[order[i]], eyeUnity, volumeLayerMask, selections, ref acc);
                }
            }
        }

        return acc.Build();
    }

    internal static float EvaluateVolumeWeight(AdvancedVolumeOverride volume, Vec3 eyeUnity)
    {
        return Scene3DVolumeCollider.VolumeWeight(volume.IsGlobal, volume.Weight,
            volume.BlendDistance, volume.Colliders, eyeUnity);
    }

    internal static void ComputeLensDistortionShaderParams(
        in EvaluatedAdvancedLensDistortion lens,
        out Vec4 p1,
        out Vec4 p2)
    {
        float intensity = float.IsFinite(lens.Intensity) ? Math.Clamp(lens.Intensity, -1f, 1f) : 0f;
        float xMult = float.IsFinite(lens.XMultiplier) ? MathF.Max(0f, lens.XMultiplier) : 1f;
        float yMult = float.IsFinite(lens.YMultiplier) ? MathF.Max(0f, lens.YMultiplier) : 1f;
        float cx = float.IsFinite(lens.Center.X) ? lens.Center.X : 0.5f;
        float cy = float.IsFinite(lens.Center.Y) ? lens.Center.Y : 0.5f;
        float scale = float.IsFinite(lens.Scale) && lens.Scale > 0f ? lens.Scale : 1f;

        float amount = 1.6f * MathF.Max(MathF.Abs(intensity * 100f), 1f);
        float theta = MathF.Min(160f, amount) * (MathF.PI / 180f);
        float sigma = 2f * MathF.Tan(theta * 0.5f);

        p1 = new Vec4(cx * 2f - 1f, cy * 2f - 1f, xMult, yMult);
        p2 = new Vec4(intensity >= 0f ? theta : 1f / MathF.Max(theta, 1e-4f), sigma, 1f / scale, intensity * 100f);
    }

    internal static float ComputeHenyeyGreensteinPhase(float cosTheta, float anisotropy)
    {
        float g = float.IsFinite(anisotropy) ? Math.Clamp(anisotropy, -0.9999f, 0.9999f) : 0f;
        float g2 = g * g;
        float denom = MathF.Max(1f + g2 - 2f * g * Math.Clamp(cosTheta, -1f, 1f), float.Epsilon);
        return (1f - g2) / MathF.Pow(denom, 1.5f);
    }

    internal static AdvancedPostFxVolumeStack? BuildStackFromEnvironment(Scene3DEnvironmentInfo? env)
    {
        if (env == null)
        {
            return null;
        }

        AdvancedVolumeOverride? defaultOverride = null;
        var overrides = new List<AdvancedVolumeOverride>();

        if (env.HdrpVolumes is { } hdrpStack)
        {
            if (hdrpStack.DefaultProfile is { } def && ConvertHdrpVolume(def) is { HasAnyOverride: true } convDef)
            {
                defaultOverride = convDef;
            }
            if (hdrpStack.Volumes != null)
            {
                for (int i = 0; i < hdrpStack.Volumes.Count; i++)
                {
                    if (hdrpStack.Volumes[i] is { } vol && ConvertHdrpVolume(vol) is { HasAnyOverride: true } conv)
                    {
                        overrides.Add(conv);
                    }
                }
            }
            if (defaultOverride != null || overrides.Count > 0)
            {
                return new AdvancedPostFxVolumeStack(defaultOverride, overrides, hdrpStack.DefaultVolumeLayerMask);
            }
        }

        if (env.CameraVolumes is { } camStack)
        {
            if (camStack.DefaultProfile is { } def && ConvertColorVolume(def) is { HasAnyOverride: true } convDef)
            {
                defaultOverride = convDef;
            }
            if (camStack.Volumes != null)
            {
                for (int i = 0; i < camStack.Volumes.Count; i++)
                {
                    if (camStack.Volumes[i] is { } vol && ConvertColorVolume(vol) is { HasAnyOverride: true } conv)
                    {
                        overrides.Add(conv);
                    }
                }
            }
            if (defaultOverride != null || overrides.Count > 0)
            {
                uint mask = camStack.InspectionGrading?.LayerMask ?? uint.MaxValue;
                return new AdvancedPostFxVolumeStack(defaultOverride, overrides, mask);
            }
        }

        return null;
    }

    internal static Scene3DPlanarReflectionProbe[] ConvertPlanarProbes(IReadOnlyList<Scene3DPlanarProbeInfo>? infos)
    {
        if (infos is not { Count: > 0 })
        {
            return Array.Empty<Scene3DPlanarReflectionProbe>();
        }
        var result = new Scene3DPlanarReflectionProbe[infos.Count];
        for (int i = 0; i < infos.Count; i++)
        {
            var p = infos[i];
            result[i] = new Scene3DPlanarReflectionProbe(
                p.Name, p.PlaneOriginUnity, p.PlaneNormalUnity, p.PlaneRightUnity, p.PlaneForwardUnity,
                p.HalfExtents, p.PlaneThickness, p.ClipPlaneOffset, p.Resolution, p.Intensity, p.Weight,
                p.BlendDistance, p.LightLayerMask, p.IsEnabled);
        }
        return result;
    }

    private static AdvancedVolumeOverride? ConvertHdrpVolume(Scene3DHdrpVolume v)
    {
        var dof = v.DepthOfField is { HasAnyOverride: true } d
            ? new AdvancedDofOverride(
                d.Mode.HasValue ? (AdvancedDofMode)d.Mode.Value : null,
                d.GaussianStart, d.GaussianEnd, d.GaussianMaxRadius,
                d.FocusDistance, d.FocalLength, d.Aperture,
                d.NearFocusStart, d.NearFocusEnd, d.FarFocusStart, d.FarFocusEnd,
                d.NearMaxBlur, d.FarMaxBlur)
            {
                BladeCount = d.BladeCount,
                BladeCurvature = d.BladeCurvature,
                BladeRotation = d.BladeRotation,
                HighQualitySampling = d.HighQualitySampling
            }
            : null;
        var mb = v.MotionBlur is { HasAnyOverride: true } m
            ? new AdvancedMotionBlurOverride(m.Intensity, m.Clamp, m.MinimumVelocity, m.Quality)
            {
                ShutterAngle = m.ShutterAngle,
                MaximumVelocity = m.MaximumVelocity
            }
            : null;
        var ca = v.ChromaticAberration is { HasAnyOverride: true } c
            ? new AdvancedChromaticAberrationOverride(c.Intensity, c.MaxSamples)
            {
                SpectralLut = c.SpectralLut
            }
            : null;
        var fg = v.FilmGrain is { HasAnyOverride: true } f
            ? new AdvancedFilmGrainOverride(
                f.LookupType.HasValue && Enum.IsDefined((AdvancedFilmGrainType)f.LookupType.Value) ? (AdvancedFilmGrainType)f.LookupType.Value : null,
                f.Intensity, f.Response)
            {
                CustomTexture = f.CustomTexture,
                Size = f.Size,
                Colored = f.Colored
            }
            : null;
        var ld = v.LensDistortion is { HasAnyOverride: true } l
            ? new AdvancedLensDistortionOverride(l.Intensity, l.XMultiplier, l.YMultiplier, l.Center, l.Scale)
            : null;
        var st = v.SplitToning is { HasAnyOverride: true } s
            ? new AdvancedSplitToningOverride(s.ShadowsColor, s.HighlightsColor, s.Balance)
            : null;
        var ssr = v.ScreenSpaceReflection is { HasAnyOverride: true } sr
            ? new AdvancedSsrOverride(sr.Enabled, sr.MaxRaySteps, sr.MinSmoothness, sr.SmoothnessFadeStart, sr.ObjectThickness, sr.ScreenFadeDistance, sr.MaxRayDistance, sr.Intensity, sr.ReflectSky)
            : null;
        var vf = v.Fog is { HasAnyOverride: true } fog
            ? new AdvancedVolumetricFogOverride(
                fog.Enabled, fog.EnableVolumetricFog, fog.MeanFreePath, fog.Anisotropy,
                fog.AlbedoLinear, fog.BaseHeight, fog.MaximumHeight, fog.DepthExtent,
                fog.SliceDistributionUniformity, fog.GlobalLightProbeDimmer, fog.MaxFogDistance)
            : null;
        var candidate = new AdvancedVolumeOverride(
            v.IsGlobal, v.Priority, v.Weight, v.BlendDistance, v.Layer, v.Colliders,
            dof, mb, ca, fg, ld, st, v.WhiteBalance, v.LiftGammaGain, v.ShadowsMidtonesHighlights, ssr, vf)
        {
            ColorCurves = v.ColorCurves,
            ChannelMixer = v.ChannelMixer,
            ColorLookup = v.ColorLookup,
            PaniniProjection = v.PaniniProjection,
            StopNaN = v.StopNaN,
            Dithering = v.Dithering
        };
        return candidate.HasAnyOverride ? candidate : null;
    }

    private static AdvancedVolumeOverride? ConvertColorVolume(Scene3DColorVolume v)
    {
        var dof = v.DepthOfField is { HasAnyOverride: true } d
            ? new AdvancedDofOverride(
                d.Mode.HasValue ? (AdvancedDofMode)d.Mode.Value : null,
                d.GaussianStart, d.GaussianEnd, d.GaussianMaxRadius,
                d.FocusDistance, d.FocalLength, d.Aperture,
                d.NearFocusStart, d.NearFocusEnd, d.FarFocusStart, d.FarFocusEnd,
                d.NearMaxBlur, d.FarMaxBlur)
            {
                BladeCount = d.BladeCount,
                BladeCurvature = d.BladeCurvature,
                BladeRotation = d.BladeRotation,
                HighQualitySampling = d.HighQualitySampling
            }
            : null;
        var mb = v.MotionBlur is { HasAnyOverride: true } m
            ? new AdvancedMotionBlurOverride(m.Intensity, m.Clamp, m.MinimumVelocity, m.Quality)
            {
                ShutterAngle = m.ShutterAngle,
                MaximumVelocity = m.MaximumVelocity
            }
            : null;
        var ca = v.ChromaticAberration is { HasAnyOverride: true } c
            ? new AdvancedChromaticAberrationOverride(c.Intensity, c.MaxSamples)
            {
                SpectralLut = c.SpectralLut
            }
            : null;
        var fg = v.FilmGrain is { HasAnyOverride: true } f
            ? new AdvancedFilmGrainOverride(
                f.LookupType.HasValue && Enum.IsDefined((AdvancedFilmGrainType)f.LookupType.Value) ? (AdvancedFilmGrainType)f.LookupType.Value : null,
                f.Intensity, f.Response)
            {
                CustomTexture = f.CustomTexture,
                Size = f.Size,
                Colored = f.Colored
            }
            : null;
        var ld = v.LensDistortion is { HasAnyOverride: true } l
            ? new AdvancedLensDistortionOverride(l.Intensity, l.XMultiplier, l.YMultiplier, l.Center, l.Scale)
            : null;
        var st = v.SplitToning is { HasAnyOverride: true } s
            ? new AdvancedSplitToningOverride(s.ShadowsColor, s.HighlightsColor, s.Balance)
            : null;
        var ssr = v.ScreenSpaceReflection is { HasAnyOverride: true } sr
            ? new AdvancedSsrOverride(sr.Enabled, sr.MaxRaySteps, sr.MinSmoothness, sr.SmoothnessFadeStart, sr.ObjectThickness, sr.ScreenFadeDistance, sr.MaxRayDistance, sr.Intensity, sr.ReflectSky)
            : null;
        var vf = v.Fog is { HasAnyOverride: true } fog
            ? new AdvancedVolumetricFogOverride(
                fog.Enabled, fog.EnableVolumetricFog, fog.MeanFreePath, fog.Anisotropy,
                fog.AlbedoLinear, fog.BaseHeight, fog.MaximumHeight, fog.DepthExtent,
                fog.SliceDistributionUniformity, fog.GlobalLightProbeDimmer, fog.MaxFogDistance)
            : null;
        var candidate = new AdvancedVolumeOverride(
            v.IsGlobal, v.Priority, v.Weight, v.BlendDistance, v.Layer, v.Colliders,
            dof, mb, ca, fg, ld, st, v.WhiteBalance, v.LiftGammaGain, v.ShadowsMidtonesHighlights, ssr, vf)
        {
            Groups = v.Groups,
            ColorCurves = v.ColorCurves,
            ChannelMixer = v.ChannelMixer,
            ColorLookup = v.ColorLookup,
            PaniniProjection = v.PaniniProjection,
            StopNaN = v.StopNaN,
            Dithering = v.Dithering
        };
        return candidate.HasAnyOverride ? candidate : null;
    }

    private static void ApplyVolume(
        AdvancedVolumeOverride volume,
        Vec3 eyeUnity,
        uint volumeLayerMask,
        ReadOnlySpan<int> selections,
        ref Accumulator acc)
    {
        if (!volume.HasAnyOverride || !Scene3DGroupMembership.IsActive(volume.Groups, selections)) return;
        if ((uint)volume.Layer >= 32u || (volumeLayerMask & (1u << volume.Layer)) == 0u) return;
        float w = EvaluateVolumeWeight(volume, eyeUnity);
        if (w <= 0f) return;
        ApplyOverrides(volume, w, ref acc);
    }

    private static void ApplyOverrides(AdvancedVolumeOverride volume, float w, ref Accumulator acc)
    {
        if (volume.DepthOfField is { } dof)
        {
            if (dof.Mode.HasValue) acc.DofMode = dof.Mode.Value;
            LerpOpt(ref acc.DofGaussianStart, dof.GaussianStart, w);
            LerpOpt(ref acc.DofGaussianEnd, dof.GaussianEnd, w);
            LerpOpt(ref acc.DofGaussianMaxRadius, dof.GaussianMaxRadius, w);
            LerpOpt(ref acc.DofFocusDistance, dof.FocusDistance, w);
            LerpOpt(ref acc.DofFocalLength, dof.FocalLength, w);
            LerpOpt(ref acc.DofAperture, dof.Aperture, w);
            LerpOpt(ref acc.DofNearStart, dof.NearFocusStart, w);
            LerpOpt(ref acc.DofNearEnd, dof.NearFocusEnd, w);
            LerpOpt(ref acc.DofFarStart, dof.FarFocusStart, w);
            LerpOpt(ref acc.DofFarEnd, dof.FarFocusEnd, w);
            LerpOpt(ref acc.DofNearMaxBlur, dof.NearMaxBlur, w);
            LerpOpt(ref acc.DofFarMaxBlur, dof.FarMaxBlur, w);
            if (dof.BladeCount.HasValue) acc.DofBladeCount = Math.Max(3, (int)float.Lerp(acc.DofBladeCount, dof.BladeCount.Value, w));
            LerpOpt(ref acc.DofBladeCurvature, dof.BladeCurvature, w);
            LerpOpt(ref acc.DofBladeRotation, dof.BladeRotation, w);
            if (dof.HighQualitySampling.HasValue) acc.DofHighQualitySampling = dof.HighQualitySampling.Value;
        }

        if (volume.MotionBlur is { } mb)
        {
            LerpOpt(ref acc.MbIntensity, mb.Intensity, w);
            LerpOpt(ref acc.MbClamp, mb.Clamp, w);
            LerpOpt(ref acc.MbMinVelocity, mb.MinimumVelocity, w);
            LerpOpt(ref acc.MbMaxVelocity, mb.MaximumVelocity, w);
            LerpOpt(ref acc.MbShutterAngle, mb.ShutterAngle, w);
            if (mb.Quality.HasValue) acc.MbQuality = mb.Quality.Value;
            LerpOpt(ref acc.MbExplicitVel, mb.ExplicitScreenVelocity, w);
        }

        if (volume.ChromaticAberration is { } ca)
        {
            LerpOpt(ref acc.CaIntensity, ca.Intensity, w);
            if (ca.MaxSamples.HasValue) acc.CaMaxSamples = Math.Max(1, (int)float.Lerp(acc.CaMaxSamples, ca.MaxSamples.Value, w));
            if (ca.SpectralLut.HasValue) acc.CaSpectralLut = ca.SpectralLut.Value;
        }

        if (volume.FilmGrain is { } fg)
        {
            if (fg.Type.HasValue) acc.FgType = fg.Type.Value;
            LerpOpt(ref acc.FgIntensity, fg.Intensity, w);
            LerpOpt(ref acc.FgResponse, fg.Response, w);
            if (fg.CustomTexture.HasValue) acc.FgCustomTexture = fg.CustomTexture.Value;
            LerpOpt(ref acc.FgSize, fg.Size, w);
            if (fg.Colored.HasValue) acc.FgColored = fg.Colored.Value;
        }

        if (volume.LensDistortion is { } ld)
        {
            LerpOpt(ref acc.LdIntensity, ld.Intensity, w);
            LerpOpt(ref acc.LdXMult, ld.XMultiplier, w);
            LerpOpt(ref acc.LdYMult, ld.YMultiplier, w);
            LerpOpt(ref acc.LdCenter, ld.Center, w);
            LerpOpt(ref acc.LdScale, ld.Scale, w);
        }

        if (volume.SplitToning is { } st)
        {
            LerpOpt(ref acc.StShadows, st.ShadowsColor, w);
            LerpOpt(ref acc.StHighlights, st.HighlightsColor, w);
            LerpOpt(ref acc.StBalance, st.Balance, w);
        }

        if (volume.WhiteBalance is { HasAnyOverride: true } wb)
        {
            LerpOpt(ref acc.WbTemp, wb.Temperature, w);
            LerpOpt(ref acc.WbTint, wb.Tint, w);
            acc.HasWb = true;
        }

        if (volume.LiftGammaGain is { HasAnyOverride: true } lgg)
        {
            LerpOpt(ref acc.LggLift, lgg.Lift, w);
            LerpOpt(ref acc.LggGamma, lgg.Gamma, w);
            LerpOpt(ref acc.LggGain, lgg.Gain, w);
            acc.HasLgg = true;
        }

        if (volume.ShadowsMidtonesHighlights is { HasAnyOverride: true } smh)
        {
            LerpOpt(ref acc.SmhShadows, smh.Shadows, w);
            LerpOpt(ref acc.SmhMidtones, smh.Midtones, w);
            LerpOpt(ref acc.SmhHighlights, smh.Highlights, w);
            LerpOpt(ref acc.SmhShadowsStart, smh.ShadowsStart, w);
            LerpOpt(ref acc.SmhShadowsEnd, smh.ShadowsEnd, w);
            LerpOpt(ref acc.SmhHighlightsStart, smh.HighlightsStart, w);
            LerpOpt(ref acc.SmhHighlightsEnd, smh.HighlightsEnd, w);
            acc.HasSmh = true;
        }

        if (volume.ScreenSpaceReflection is { } ssr)
        {
            if (ssr.Enabled.HasValue) acc.SsrEnabled = ssr.Enabled.Value;
            if (ssr.MaxRaySteps.HasValue) acc.SsrMaxRaySteps = Math.Max(1, (int)float.Lerp(acc.SsrMaxRaySteps, ssr.MaxRaySteps.Value, w));
            LerpOpt(ref acc.SsrMinSmoothness, ssr.MinSmoothness, w);
            LerpOpt(ref acc.SsrSmoothnessFadeStart, ssr.SmoothnessFadeStart, w);
            LerpOpt(ref acc.SsrObjectThickness, ssr.ObjectThickness, w);
            LerpOpt(ref acc.SsrScreenFadeDistance, ssr.ScreenFadeDistance, w);
            LerpOpt(ref acc.SsrMaxRayDistance, ssr.MaxRayDistance, w);
            LerpOpt(ref acc.SsrIntensity, ssr.Intensity, w);
            if (ssr.ReflectSky.HasValue) acc.SsrReflectSky = ssr.ReflectSky.Value;
        }

        if (volume.VolumetricFog is { } vf)
        {
            if (vf.Enabled.HasValue) acc.VfEnabled = vf.Enabled.Value;
            if (vf.EnableVolumetricFog.HasValue) acc.VfEnableVolumetric = vf.EnableVolumetricFog.Value;
            EvaluatedAdvancedVolumetricFog.BlendDistanceParameter(ref acc.VfMeanFreePath, vf.MeanFreePath, w);
            LerpOpt(ref acc.VfAnisotropy, vf.Anisotropy, w);
            LerpOpt(ref acc.VfAlbedo, vf.AlbedoLinear, w);
            LerpOpt(ref acc.VfBaseHeight, vf.BaseHeight, w);
            LerpOpt(ref acc.VfMaxHeight, vf.MaximumHeight, w);
            EvaluatedAdvancedVolumetricFog.BlendDistanceParameter(ref acc.VfDepthExtent, vf.DepthExtent, w);
            LerpOpt(ref acc.VfSliceUniformity, vf.SliceDistributionUniformity, w);
            LerpOpt(ref acc.VfProbeDimmer, vf.GlobalLightProbeDimmer, w);
            LerpOpt(ref acc.VfMaxFogDistance, vf.MaxFogDistance, w);
        }

        if (volume.ColorCurves is { HasAnyOverride: true } cc)
        {
            var prev = acc.ColorCurves ?? Scene3DColorCurvesState.Default;
            acc.ColorCurves = new Scene3DColorCurvesState(
                cc.Master != null ? Scene3DColorCurve.Lerp(prev.Master ?? Scene3DColorCurve.IdentityLinear, cc.Master, w) : prev.Master,
                cc.Red != null ? Scene3DColorCurve.Lerp(prev.Red ?? Scene3DColorCurve.IdentityLinear, cc.Red, w) : prev.Red,
                cc.Green != null ? Scene3DColorCurve.Lerp(prev.Green ?? Scene3DColorCurve.IdentityLinear, cc.Green, w) : prev.Green,
                cc.Blue != null ? Scene3DColorCurve.Lerp(prev.Blue ?? Scene3DColorCurve.IdentityLinear, cc.Blue, w) : prev.Blue,
                cc.HueVsHue != null ? Scene3DColorCurve.Lerp(prev.HueVsHue ?? Scene3DColorCurve.IdentityHueSat, cc.HueVsHue, w) : prev.HueVsHue,
                cc.HueVsSat != null ? Scene3DColorCurve.Lerp(prev.HueVsSat ?? Scene3DColorCurve.IdentityHueSat, cc.HueVsSat, w) : prev.HueVsSat,
                cc.SatVsSat != null ? Scene3DColorCurve.Lerp(prev.SatVsSat ?? Scene3DColorCurve.IdentityHueSat, cc.SatVsSat, w) : prev.SatVsSat,
                cc.LumVsSat != null ? Scene3DColorCurve.Lerp(prev.LumVsSat ?? Scene3DColorCurve.IdentityHueSat, cc.LumVsSat, w) : prev.LumVsSat);
        }

        if (volume.ChannelMixer is { HasAnyOverride: true } cm)
        {
            var prev = acc.ChannelMixer ?? Scene3DChannelMixerState.Default;
            float Lc(float cur, float? tgt) => tgt is { } tv && float.IsFinite(tv) ? float.Lerp(cur, tv, w) : cur;
            acc.ChannelMixer = new Scene3DChannelMixerState(
                new Vec3(Lc(prev.RedOut.X, cm.RedOutRedIn), Lc(prev.RedOut.Y, cm.RedOutGreenIn), Lc(prev.RedOut.Z, cm.RedOutBlueIn)),
                new Vec3(Lc(prev.GreenOut.X, cm.GreenOutRedIn), Lc(prev.GreenOut.Y, cm.GreenOutGreenIn), Lc(prev.GreenOut.Z, cm.GreenOutBlueIn)),
                new Vec3(Lc(prev.BlueOut.X, cm.BlueOutRedIn), Lc(prev.BlueOut.Y, cm.BlueOutGreenIn), Lc(prev.BlueOut.Z, cm.BlueOutBlueIn)));
        }

        if (volume.ColorLookup is { HasAnyOverride: true } lut)
        {
            var prev = acc.ColorLookup ?? Scene3DColorLookupState.Default;
            acc.ColorLookup = new Scene3DColorLookupState(
                lut.Texture.HasValue ? lut.Texture.Value : prev.Texture,
                lut.Contribution is { } c && float.IsFinite(c) ? float.Lerp(prev.Contribution, c, w) : prev.Contribution,
                lut.IsLogHdr.HasValue ? lut.IsLogHdr.Value : prev.IsLogHdr,
                lut.Is3D.HasValue ? lut.Is3D.Value : prev.Is3D);
        }

        if (volume.PaniniProjection is { HasAnyOverride: true } pp)
        {
            var prev = acc.PaniniProjection ?? Scene3DPaniniProjectionState.Default;
            acc.PaniniProjection = new Scene3DPaniniProjectionState(
                pp.Distance is { } pd && float.IsFinite(pd) ? float.Lerp(prev.Distance, pd, w) : prev.Distance,
                pp.CropToFit is { } pc && float.IsFinite(pc) ? float.Lerp(prev.CropToFit, pc, w) : prev.CropToFit);
        }

        if (volume.StopNaN.HasValue) acc.StopNaN = volume.StopNaN.Value;
        if (volume.Dithering.HasValue) acc.Dithering = volume.Dithering.Value;
    }

    private static void LerpOpt(ref float cur, float? target, float w)
    {
        if (target.HasValue && float.IsFinite(target.Value))
            cur = float.Lerp(cur, target.Value, w);
    }

    private static void LerpOpt(ref Vec2 cur, Vec2? target, float w)
    {
        if (target is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y))
            cur = Vec2.Lerp(cur, v, w);
    }

    private static void LerpOpt(ref Vec3 cur, Vec3? target, float w)
    {
        if (target is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z))
            cur = Vec3.Lerp(cur, v, w);
    }

    private static void LerpOpt(ref Vec4 cur, Vec4? target, float w)
    {
        if (target is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W))
            cur = Vec4.Lerp(cur, v, w);
    }

    private struct Accumulator
    {
        public AdvancedDofMode DofMode;
        public float DofGaussianStart, DofGaussianEnd, DofGaussianMaxRadius;
        public float DofFocusDistance, DofFocalLength, DofAperture;
        public float DofNearStart, DofNearEnd, DofFarStart, DofFarEnd, DofNearMaxBlur, DofFarMaxBlur;
        public int DofBladeCount;
        public float DofBladeCurvature, DofBladeRotation;
        public bool DofHighQualitySampling;

        public float MbIntensity, MbClamp, MbMinVelocity, MbMaxVelocity, MbShutterAngle;
        public int MbQuality;
        public Vec2 MbExplicitVel;

        public float CaIntensity;
        public int CaMaxSamples;
        public Scene3DAssetRef CaSpectralLut;

        public AdvancedFilmGrainType FgType;
        public float FgIntensity, FgResponse, FgSize;
        public Scene3DAssetRef FgCustomTexture;
        public bool FgColored;

        public float LdIntensity, LdXMult, LdYMult, LdScale;
        public Vec2 LdCenter;

        public Vec3 StShadows, StHighlights;
        public float StBalance;

        public bool HasWb;
        public float WbTemp, WbTint;

        public bool HasLgg;
        public Vec4 LggLift, LggGamma, LggGain;

        public bool HasSmh;
        public Vec4 SmhShadows, SmhMidtones, SmhHighlights;
        public float SmhShadowsStart, SmhShadowsEnd, SmhHighlightsStart, SmhHighlightsEnd;

        public bool SsrEnabled, SsrReflectSky;
        public int SsrMaxRaySteps;
        public float SsrMinSmoothness, SsrSmoothnessFadeStart, SsrObjectThickness, SsrScreenFadeDistance, SsrMaxRayDistance, SsrIntensity;

        public bool VfEnabled, VfEnableVolumetric;
        public float VfMeanFreePath, VfAnisotropy, VfBaseHeight, VfMaxHeight, VfDepthExtent, VfSliceUniformity, VfProbeDimmer, VfMaxFogDistance;
        public Vec3 VfAlbedo;

        public Scene3DColorCurvesState? ColorCurves;
        public Scene3DChannelMixerState? ChannelMixer;
        public Scene3DColorLookupState? ColorLookup;
        public Scene3DPaniniProjectionState? PaniniProjection;
        public bool StopNaN, Dithering;

        public static Accumulator CreateDefaults() => new()
        {
            DofMode = AdvancedDofMode.Off,
            DofGaussianStart = 10f,
            DofGaussianEnd = 30f,
            DofGaussianMaxRadius = 1f,
            DofFocusDistance = 10f,
            DofFocalLength = 50f,
            DofAperture = 5.6f,
            DofNearStart = 0f,
            DofNearEnd = 4f,
            DofFarStart = 10f,
            DofFarEnd = 20f,
            DofNearMaxBlur = 4f,
            DofFarMaxBlur = 8f,
            DofBladeCount = 5,
            DofBladeCurvature = 1f,

            MbIntensity = 0f,
            MbClamp = 0.05f,
            MbMinVelocity = 0f,
            MbShutterAngle = 180f,
            MbQuality = 1,

            CaIntensity = 0f,
            CaMaxSamples = 3,

            FgType = AdvancedFilmGrainType.Thin1,
            FgIntensity = 0f,
            FgResponse = 0.8f,
            FgSize = 1f,

            LdIntensity = 0f,
            LdXMult = 1f,
            LdYMult = 1f,
            LdCenter = new Vec2(0.5f, 0.5f),
            LdScale = 1f,

            StShadows = EvaluatedAdvancedSplitToning.NeutralGray,
            StHighlights = EvaluatedAdvancedSplitToning.NeutralGray,
            StBalance = 0f,

            LggLift = Scene3DUrpLiftGammaGainState.NeutralTrackball,
            LggGamma = Scene3DUrpLiftGammaGainState.NeutralTrackball,
            LggGain = Scene3DUrpLiftGammaGainState.NeutralTrackball,

            SmhShadows = Scene3DUrpLiftGammaGainState.NeutralTrackball,
            SmhMidtones = Scene3DUrpLiftGammaGainState.NeutralTrackball,
            SmhHighlights = Scene3DUrpLiftGammaGainState.NeutralTrackball,
            SmhShadowsStart = 0f,
            SmhShadowsEnd = 0.3f,
            SmhHighlightsStart = 0.55f,
            SmhHighlightsEnd = 1f,

            SsrEnabled = false,
            SsrReflectSky = true,
            SsrMaxRaySteps = 32,
            SsrMinSmoothness = 0.5f,
            SsrSmoothnessFadeStart = 0.6f,
            SsrObjectThickness = 0.05f,
            SsrScreenFadeDistance = 0.1f,
            SsrMaxRayDistance = 30f,
            SsrIntensity = 1f,

            VfEnabled = false,
            VfEnableVolumetric = false,
            VfMeanFreePath = 400f,
            VfAnisotropy = 0f,
            VfAlbedo = Vec3.One,
            VfBaseHeight = 0f,
            VfMaxHeight = 50f,
            VfDepthExtent = 64f,
            VfSliceUniformity = 0.75f,
            VfProbeDimmer = 1f,
            VfMaxFogDistance = 5000f
        };

        public readonly EvaluatedAdvancedPostFxState Build() => new(
            DepthOfField: new EvaluatedAdvancedDof(
                DofMode,
                MathF.Max(0f, DofGaussianStart),
                MathF.Max(DofGaussianStart, DofGaussianEnd),
                MathF.Max(0f, DofGaussianMaxRadius),
                float.IsFinite(DofFocusDistance) && DofFocusDistance > 0f ? DofFocusDistance : 10f,
                float.IsFinite(DofFocalLength) && DofFocalLength > 0f ? DofFocalLength : 50f,
                float.IsFinite(DofAperture) && DofAperture > 0f ? DofAperture : 5.6f,
                MathF.Max(0f, DofNearStart),
                MathF.Max(0f, DofNearEnd),
                MathF.Max(0f, DofFarStart),
                MathF.Max(0f, DofFarEnd),
                MathF.Max(0f, DofNearMaxBlur),
                MathF.Max(0f, DofFarMaxBlur))
            {
                BladeCount = Math.Max(3, DofBladeCount),
                BladeCurvature = float.IsFinite(DofBladeCurvature) ? Math.Clamp(DofBladeCurvature, 0f, 1f) : 1f,
                BladeRotation = float.IsFinite(DofBladeRotation) ? DofBladeRotation : 0f,
                HighQualitySampling = DofHighQualitySampling
            },
            MotionBlur: new EvaluatedAdvancedMotionBlur(
                MathF.Max(0f, MbIntensity),
                MathF.Max(0f, MbClamp),
                MathF.Max(0f, MbMinVelocity),
                Math.Clamp(MbQuality, 0, 2),
                MbExplicitVel)
            {
                ShutterAngle = float.IsFinite(MbShutterAngle) ? Math.Clamp(MbShutterAngle, 0f, 360f) : 180f,
                MaximumVelocity = MathF.Max(0f, MbMaxVelocity)
            },
            ChromaticAberration: new EvaluatedAdvancedChromaticAberration(
                MathF.Max(0f, CaIntensity),
                Math.Max(1, CaMaxSamples))
            {
                SpectralLut = CaSpectralLut
            },
            FilmGrain: new EvaluatedAdvancedFilmGrain(
                FgType,
                MathF.Max(0f, FgIntensity),
                Math.Clamp(FgResponse, 0f, 1f))
            {
                CustomTexture = FgCustomTexture,
                Size = float.IsFinite(FgSize) && FgSize > 0f ? FgSize : 1f,
                Colored = FgColored
            },
            LensDistortion: new EvaluatedAdvancedLensDistortion(
                Math.Clamp(LdIntensity, -1f, 1f),
                MathF.Max(0f, LdXMult),
                MathF.Max(0f, LdYMult),
                LdCenter,
                float.IsFinite(LdScale) && LdScale > 0f ? LdScale : 1f),
            SplitToning: new EvaluatedAdvancedSplitToning(
                Vec3.Max(StShadows, Vec3.Zero),
                Vec3.Max(StHighlights, Vec3.Zero),
                Math.Clamp(StBalance, -100f, 100f)),
            WhiteBalance: HasWb ? new Scene3DUrpWhiteBalanceState(
                float.IsFinite(WbTemp) ? WbTemp : 0f,
                float.IsFinite(WbTint) ? WbTint : 0f) : null,
            LiftGammaGain: HasLgg ? new Scene3DUrpLiftGammaGainState(LggLift, LggGamma, LggGain) : null,
            ShadowsMidtonesHighlights: HasSmh
                ? new Scene3DUrpShadowsMidtonesHighlightsState(
                    SmhShadows, SmhMidtones, SmhHighlights,
                    MathF.Max(0f, SmhShadowsStart), MathF.Max(0f, SmhShadowsEnd),
                    MathF.Max(0f, SmhHighlightsStart), MathF.Max(0f, SmhHighlightsEnd))
                : null,
            ScreenSpaceReflection: new EvaluatedAdvancedSsr(
                SsrEnabled,
                Math.Max(1, SsrMaxRaySteps),
                Math.Clamp(SsrMinSmoothness, 0f, 1f),
                Math.Clamp(SsrSmoothnessFadeStart, 0f, 1f),
                float.IsFinite(SsrObjectThickness) && SsrObjectThickness > 0f ? SsrObjectThickness : 0.05f,
                Math.Clamp(SsrScreenFadeDistance, 0f, 1f),
                float.IsFinite(SsrMaxRayDistance) && SsrMaxRayDistance > 0f ? SsrMaxRayDistance : 30f,
                MathF.Max(0f, SsrIntensity),
                SsrReflectSky),
            VolumetricFog: new EvaluatedAdvancedVolumetricFog(
                VfEnabled,
                VfEnableVolumetric,
                VfMeanFreePath,
                float.IsFinite(VfAnisotropy) ? Math.Clamp(VfAnisotropy, -0.9999f, 0.9999f) : 0f,
                Vec3.Max(VfAlbedo, Vec3.Zero),
                VfBaseHeight,
                VfMaxHeight,
                VfDepthExtent,
                Math.Clamp(VfSliceUniformity, 0f, 1f),
                MathF.Max(0f, VfProbeDimmer),
                float.IsFinite(VfMaxFogDistance) && VfMaxFogDistance > 0f ? VfMaxFogDistance : 5000f))
        {
            ColorCurves = ColorCurves,
            ChannelMixer = ChannelMixer,
            ColorLookup = ColorLookup,
            PaniniProjection = PaniniProjection,
            StopNaN = StopNaN,
            Dithering = Dithering
        };
    }
}

internal sealed record AdvancedSceneEffectsReadResult(
    AdvancedPostFxVolumeStack? VolumeStack,
    Scene3DPlanarReflectionProbe[] PlanarProbes,
    AdaptiveProbeVolumeData? AdaptiveProbeVolume);

/// <summary>
/// Standalone TypeTree + stripped IL2CPP binary reader for secondary URP/HDRP post-processing
/// Volume overrides, SSR, HDRP Volumetric Fog, PlanarReflectionProbes, and Adaptive Probe Volumes (APV).
/// </summary>
internal static class AdvancedSceneEffectsReader
{
    private const string UniversalNamespace = "UnityEngine.Rendering.Universal";
    private const string HdrpNamespace = "UnityEngine.Rendering.HighDefinition";
    private const string CoreRenderingNamespace = "UnityEngine.Rendering";

    internal static AdvancedSceneEffectsReadResult ReadFromFiles(
        IEnumerable<SerializedFile?> files,
        TypeTreeStore? typeTrees = null,
        CancellationToken token = default)
    {
        var fileList = new List<SerializedFile>();
        foreach (var f in files)
        {
            if (f != null && !fileList.Contains(f))
            {
                fileList.Add(f);
            }
        }
        if (fileList.Count == 0)
        {
            return new(null, Array.Empty<Scene3DPlanarReflectionProbe>(), null);
        }

        var volumes = new List<AdvancedVolumeOverride>();
        var planarProbes = new List<Scene3DPlanarReflectionProbe>();
        var apvSamples = new List<AdaptiveProbeVolumeSample>();
        AdaptiveProbeVolumeData? explicitApv = null;
        using var behaviourFields = typeTrees != null ? new PlayerBehaviourFields(typeTrees) : null;
        var clonedReaders = new Dictionary<SerializedFile, FileReader>(ReferenceEqualityComparer.Instance);

        try
        {
            foreach (var file in fileList)
            {
                var scriptCache = new Dictionary<SerializedType, MonoScript?>();
                foreach (var info in file.m_Objects)
                {
                    if (info.classID != (int)ClassIDType.MonoBehaviour)
                    {
                        continue;
                    }
                    token.ThrowIfCancellationRequested();

                    var comp = ReadObject<MonoBehaviour>(file, info.m_PathID, clonedReaders);
                    if (comp == null || comp.m_Enabled == 0 || comp.m_Script.IsNull)
                    {
                        continue;
                    }

                    var script = ResolveScript(file, info, comp, scriptCache, clonedReaders);
                    if (script == null)
                    {
                        continue;
                    }

                    if (script.m_Namespace == CoreRenderingNamespace && script.m_ClassName == "Volume")
                    {
                        if (TryReadVolumeObject(comp, script, typeTrees, behaviourFields, clonedReaders, out var volOverride) && volOverride != null)
                        {
                            volumes.Add(volOverride);
                        }
                    }
                    else if (script.m_Namespace == HdrpNamespace && script.m_ClassName is "PlanarReflectionProbe" or "HDAdditionalReflectionData")
                    {
                        if (TryReadPlanarReflectionProbe(comp, script, typeTrees, behaviourFields, clonedReaders, out var probe) && probe != null)
                        {
                            planarProbes.Add(probe);
                        }
                    }
                    else if (script.m_Namespace == CoreRenderingNamespace &&
                             script.m_ClassName is "ProbeVolume" or "ProbeVolumePerSceneData" or "ProbeVolumeBakingSet" or "ProbeVolumeAsset"
                                 or "ProbeReferenceVolume" or "ProbeBrickPool" or "ProbeBrickIndex")
                    {
                        if (TryReadAdaptiveProbeVolumeComponent(comp, script, typeTrees, behaviourFields, clonedReaders, out var apvData, out var sample))
                        {
                            if (apvData != null)
                            {
                                explicitApv ??= apvData;
                            }
                            if (sample.HasValue)
                            {
                                apvSamples.Add(sample.Value);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var reader in clonedReaders.Values)
            {
                reader.Dispose();
            }
        }

        AdaptiveProbeVolumeData? apv = explicitApv;
        if (apv == null && apvSamples.Count > 0)
        {
            apv = AdaptiveProbeVolumeData.FromProbes(apvSamples);
        }

        AdvancedPostFxVolumeStack? stack = volumes.Count > 0
            ? new AdvancedPostFxVolumeStack(null, volumes.ToArray())
            : null;

        return new AdvancedSceneEffectsReadResult(stack, planarProbes.ToArray(), apv);
    }

    internal static AdaptiveProbeVolumeData? ReadAdaptiveProbeVolumeByPathId(
        SerializedFile file,
        long pathId,
        TypeTreeStore? typeTrees = null,
        CancellationToken token = default)
    {
        if (file == null || pathId == 0)
        {
            return null;
        }

        token.ThrowIfCancellationRequested();
        if (!file.ObjectInfoDic.TryGetValue(pathId, out var info) || info.classID != (int)ClassIDType.MonoBehaviour)
        {
            return null;
        }

        using var behaviourFields = typeTrees != null ? new PlayerBehaviourFields(typeTrees) : null;
        var clonedReaders = new Dictionary<SerializedFile, FileReader>(ReferenceEqualityComparer.Instance);
        try
        {
            var comp = ReadObject<MonoBehaviour>(file, pathId, clonedReaders);
            if (comp == null || comp.m_Enabled == 0 || comp.m_Script.IsNull)
            {
                return null;
            }

            var scriptCache = new Dictionary<SerializedType, MonoScript?>();
            var script = ResolveScript(file, info, comp, scriptCache, clonedReaders);
            if (script == null
                || script.m_Namespace != CoreRenderingNamespace
                || script.m_ClassName is not ("ProbeVolume" or "ProbeVolumePerSceneData" or "ProbeVolumeBakingSet"
                    or "ProbeVolumeAsset" or "ProbeReferenceVolume" or "ProbeBrickPool" or "ProbeBrickIndex"))
            {
                return null;
            }

            if (TryReadAdaptiveProbeVolumeComponent(comp, script, typeTrees, behaviourFields, clonedReaders, out var apvData, out var sample))
            {
                if (apvData != null)
                {
                    return apvData;
                }
                if (sample.HasValue)
                {
                    return AdaptiveProbeVolumeData.FromProbes([sample.Value]);
                }
            }
            return null;
        }
        finally
        {
            foreach (var reader in clonedReaders.Values)
            {
                reader.Dispose();
            }
        }
    }

    internal static bool TryReadVolumeComponentFromFields(
        string ns,
        string className,
        IDictionary fields,
        ref AdvancedDofOverride? dof,
        ref AdvancedMotionBlurOverride? motionBlur,
        ref AdvancedChromaticAberrationOverride? chromaticAberration,
        ref AdvancedFilmGrainOverride? filmGrain,
        ref AdvancedLensDistortionOverride? lensDistortion,
        ref AdvancedSplitToningOverride? splitToning,
        ref Scene3DUrpWhiteBalanceOverride? whiteBalance,
        ref Scene3DUrpLiftGammaGainOverride? liftGammaGain,
        ref Scene3DUrpShadowsMidtonesHighlightsOverride? smh,
        ref AdvancedSsrOverride? ssr,
        ref AdvancedVolumetricFogOverride? volumetricFog)
    {
        if (fields.Contains("active") && !ReadBool(fields, "active"))
        {
            return false;
        }

        bool isHdrp = ns == HdrpNamespace;
        bool isUrp = ns == UniversalNamespace;
        if (!isHdrp && !isUrp)
        {
            return false;
        }

        switch (className)
        {
            case "DepthOfField":
            {
                AdvancedDofMode? mode = null;
                if (isUrp && ReadOptIntParam(fields, "mode") is { } um)
                {
                    mode = um switch { 1 => AdvancedDofMode.Gaussian, 2 => AdvancedDofMode.Bokeh, _ => AdvancedDofMode.Off };
                }
                else if (isHdrp && ReadOptIntParam(fields, "focusMode") is { } hm)
                {
                    mode = hm switch { 1 => AdvancedDofMode.Bokeh, 2 => AdvancedDofMode.Manual, _ => AdvancedDofMode.Off };
                }
                var ov = new AdvancedDofOverride(
                    Mode: mode,
                    GaussianStart: ReadOptFloatParam(fields, "gaussianStart"),
                    GaussianEnd: ReadOptFloatParam(fields, "gaussianEnd"),
                    GaussianMaxRadius: ReadOptFloatParam(fields, "gaussianMaxRadius"),
                    FocusDistance: ReadOptFloatParam(fields, "focusDistance"),
                    FocalLength: ReadOptFloatParam(fields, "focalLength"),
                    Aperture: ReadOptFloatParam(fields, "aperture"),
                    NearFocusStart: ReadOptFloatParam(fields, "nearFocusStart"),
                    NearFocusEnd: ReadOptFloatParam(fields, "nearFocusEnd"),
                    FarFocusStart: ReadOptFloatParam(fields, "farFocusStart"),
                    FarFocusEnd: ReadOptFloatParam(fields, "farFocusEnd"),
                    NearMaxBlur: ReadOptFloatParam(fields, "nearMaxBlur"),
                    FarMaxBlur: ReadOptFloatParam(fields, "farMaxBlur"))
                {
                    BladeCount = ReadOptIntParam(fields, "bladeCount"),
                    BladeCurvature = ReadOptFloatParam(fields, "bladeCurvature"),
                    BladeRotation = ReadOptFloatParam(fields, "bladeRotation"),
                    HighQualitySampling = ReadOptBoolParam(fields, "highQualitySampling")
                };
                if (ov.HasAnyOverride) { dof = ov; return true; }
                return false;
            }
            case "MotionBlur":
            {
                var ov = new AdvancedMotionBlurOverride(
                    Intensity: ReadOptFloatParam(fields, "intensity"),
                    Clamp: ReadOptFloatParam(fields, "clamp") ?? ReadOptFloatParam(fields, "cameraRotationVelocityClamp"),
                    MinimumVelocity: ReadOptFloatParam(fields, "minimumVelocity"),
                    Quality: ReadOptIntParam(fields, "quality"))
                {
                    ShutterAngle = ReadOptFloatParam(fields, "shutterAngle"),
                    MaximumVelocity = ReadOptFloatParam(fields, "maximumVelocity")
                };
                if (ov.HasAnyOverride) { motionBlur = ov; return true; }
                return false;
            }
            case "ChromaticAberration":
            {
                var ov = new AdvancedChromaticAberrationOverride(
                    Intensity: ReadOptFloatParam(fields, "intensity"),
                    MaxSamples: ReadOptIntParam(fields, "maxSamples"));
                if (ov.HasAnyOverride) { chromaticAberration = ov; return true; }
                return false;
            }
            case "FilmGrain":
            {
                AdvancedFilmGrainType? grainType = ReadOptIntParam(fields, "type") is { } t && Enum.IsDefined((AdvancedFilmGrainType)t)
                    ? (AdvancedFilmGrainType)t
                    : null;
                var ov = new AdvancedFilmGrainOverride(
                    Type: grainType,
                    Intensity: ReadOptFloatParam(fields, "intensity"),
                    Response: ReadOptFloatParam(fields, "response"));
                if (ov.HasAnyOverride) { filmGrain = ov; return true; }
                return false;
            }
            case "LensDistortion":
            {
                var ov = new AdvancedLensDistortionOverride(
                    Intensity: ReadOptFloatParam(fields, "intensity"),
                    XMultiplier: ReadOptFloatParam(fields, "xMultiplier"),
                    YMultiplier: ReadOptFloatParam(fields, "yMultiplier"),
                    Center: ReadOptVec2Param(fields, "center"),
                    Scale: ReadOptFloatParam(fields, "scale"));
                if (ov.HasAnyOverride) { lensDistortion = ov; return true; }
                return false;
            }
            case "SplitToning":
            {
                var ov = new AdvancedSplitToningOverride(
                    ShadowsColor: ReadOptColorRgbParam(fields, "shadows"),
                    HighlightsColor: ReadOptColorRgbParam(fields, "highlights"),
                    Balance: ReadOptFloatParam(fields, "balance"));
                if (ov.HasAnyOverride) { splitToning = ov; return true; }
                return false;
            }
            case "WhiteBalance":
            {
                var ov = new Scene3DUrpWhiteBalanceOverride(
                    Temperature: ReadOptFloatParam(fields, "temperature"),
                    Tint: ReadOptFloatParam(fields, "tint"));
                if (ov.HasAnyOverride) { whiteBalance = ov; return true; }
                return false;
            }
            case "LiftGammaGain":
            {
                var ov = new Scene3DUrpLiftGammaGainOverride(
                    Lift: ReadOptVec4Param(fields, "lift"),
                    Gamma: ReadOptVec4Param(fields, "gamma"),
                    Gain: ReadOptVec4Param(fields, "gain"));
                if (ov.HasAnyOverride) { liftGammaGain = ov; return true; }
                return false;
            }
            case "ShadowsMidtonesHighlights":
            {
                var ov = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                    Shadows: ReadOptVec4Param(fields, "shadows"),
                    Midtones: ReadOptVec4Param(fields, "midtones"),
                    Highlights: ReadOptVec4Param(fields, "highlights"),
                    ShadowsStart: ReadOptFloatParam(fields, "shadowsStart"),
                    ShadowsEnd: ReadOptFloatParam(fields, "shadowsEnd"),
                    HighlightsStart: ReadOptFloatParam(fields, "highlightsStart"),
                    HighlightsEnd: ReadOptFloatParam(fields, "highlightsEnd"));
                if (ov.HasAnyOverride) { smh = ov; return true; }
                return false;
            }
            case "ScreenSpaceReflection" when isHdrp:
            {
                var ov = new AdvancedSsrOverride(
                    Enabled: ReadOptBoolParam(fields, "enabled"),
                    MaxRaySteps: ReadOptIntParam(fields, "m_MaxMixedRaySteps") ?? ReadOptIntParam(fields, "rayMaxIterations"),
                    MinSmoothness: ReadOptFloatParam(fields, "minSmoothness"),
                    SmoothnessFadeStart: ReadOptFloatParam(fields, "smoothnessFadeStart"),
                    ObjectThickness: ReadOptFloatParam(fields, "depthBufferThickness") ?? ReadOptFloatParam(fields, "objectThickness"),
                    ScreenFadeDistance: ReadOptFloatParam(fields, "screenFadeDistance"),
                    ReflectSky: ReadOptBoolParam(fields, "reflectSky"));
                if (ov.HasAnyOverride) { ssr = ov; return true; }
                return false;
            }
            case "Fog" when isHdrp:
            {
                var ov = new AdvancedVolumetricFogOverride(
                    Enabled: ReadOptBoolParam(fields, "enabled"),
                    EnableVolumetricFog: ReadOptBoolParam(fields, "enableVolumetricFog"),
                    MeanFreePath: ReadOptFloatParam(fields, "meanFreePath"),
                    Anisotropy: ReadOptFloatParam(fields, "anisotropy"),
                    AlbedoLinear: ReadOptColorRgbSrgbToLinearParam(fields, "albedo"),
                    BaseHeight: ReadOptFloatParam(fields, "baseHeight"),
                    MaximumHeight: ReadOptFloatParam(fields, "maximumHeight"),
                    DepthExtent: ReadOptFloatParam(fields, "depthExtent"),
                    SliceDistributionUniformity: ReadOptFloatParam(fields, "sliceDistributionUniformity"),
                    GlobalLightProbeDimmer: ReadOptFloatParam(fields, "globalLightProbeDimmer"),
                    MaxFogDistance: ReadOptFloatParam(fields, "maxFogDistance"));
                if (ov.HasAnyOverride) { volumetricFog = ov; return true; }
                return false;
            }
            default:
                return false;
        }
    }

    internal static bool TryReadStrippedVolumeComponent(
        string ns,
        string className,
        ReadOnlySpan<byte> body,
        ref AdvancedDofOverride? dof,
        ref AdvancedMotionBlurOverride? motionBlur,
        ref AdvancedChromaticAberrationOverride? chromaticAberration,
        ref AdvancedFilmGrainOverride? filmGrain,
        ref AdvancedLensDistortionOverride? lensDistortion,
        ref AdvancedSplitToningOverride? splitToning,
        ref Scene3DUrpWhiteBalanceOverride? whiteBalance,
        ref Scene3DUrpLiftGammaGainOverride? liftGammaGain,
        ref Scene3DUrpShadowsMidtonesHighlightsOverride? smh,
        ref AdvancedSsrOverride? ssr,
        ref AdvancedVolumetricFogOverride? volumetricFog)
    {
        if (body.Length < 12) return false;
        int pos = 0;
        if (!TryReadAlignedBool(body, ref pos, out bool active) || !active) return false;

        bool isHdrp = ns == HdrpNamespace;
        bool isUrp = ns == UniversalNamespace;
        if (!isHdrp && !isUrp) return false;

        switch (className)
        {
            case "DepthOfField" when isUrp && body.Length == 92:
            {
                // URP 12-17: active(4), mode(8), gaussianStart(8), gaussianEnd(8), gaussianMaxRadius(8),
                // highQualitySampling(8), focusDistance(8), aperture(8), focalLength(8), bladeCount(8), bladeCurvature(8), bladeRotation(8)
                if (!TryReadBinIntParam(body, ref pos, out int? modeRaw)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? gStart)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? gEnd)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? gMaxRad)) return false;
                if (!TryReadBinBoolParam(body, ref pos, out bool? hqSampling)) return false; // highQualitySampling
                if (!TryReadBinFloatParam(body, ref pos, out float? focusDist)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? aperture)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? focalLen)) return false;
                if (!TryReadBinIntParam(body, ref pos, out int? bladeCount)) return false; // bladeCount
                if (!TryReadBinFloatParam(body, ref pos, out float? bladeCurvature)) return false; // bladeCurvature
                if (!TryReadBinFloatParam(body, ref pos, out float? bladeRotation)) return false; // bladeRotation
                AdvancedDofMode? mode = modeRaw.HasValue
                    ? (modeRaw.Value switch { 1 => AdvancedDofMode.Gaussian, 2 => AdvancedDofMode.Bokeh, _ => AdvancedDofMode.Off })
                    : null;
                var ov = new AdvancedDofOverride(mode, gStart, gEnd, gMaxRad, focusDist, focalLen, aperture)
                {
                    BladeCount = bladeCount,
                    BladeCurvature = bladeCurvature,
                    BladeRotation = bladeRotation,
                    HighQualitySampling = hqSampling
                };
                if (ov.HasAnyOverride) { dof = ov; return true; }
                return false;
            }
            case "DepthOfField" when isHdrp && body.Length >= 68:
            {
                // HDRP 12-17: active(4), focusMode(8), focusDistanceMode(8), focusDistance(8),
                // nearFocusStart(8), nearFocusEnd(8), farFocusStart(8), farFocusEnd(8), ...
                if (!TryReadBinIntParam(body, ref pos, out int? focusMode)) return false;
                if (!TryReadBinIntParam(body, ref pos, out _)) return false; // focusDistanceMode
                if (!TryReadBinFloatParam(body, ref pos, out float? focusDist)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? nearStart)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? nearEnd)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? farStart)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? farEnd)) return false;
                float? nearMax = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out nearMax)) return false;
                float? farMax = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out farMax)) return false;
                AdvancedDofMode? mode = focusMode.HasValue
                    ? (focusMode.Value switch { 1 => AdvancedDofMode.Bokeh, 2 => AdvancedDofMode.Manual, _ => AdvancedDofMode.Off })
                    : null;
                var ov = new AdvancedDofOverride(
                    Mode: mode,
                    FocusDistance: focusDist,
                    NearFocusStart: nearStart,
                    NearFocusEnd: nearEnd,
                    FarFocusStart: farStart,
                    FarFocusEnd: farEnd,
                    NearMaxBlur: nearMax,
                    FarMaxBlur: farMax);
                if (ov.HasAnyOverride) { dof = ov; return true; }
                return false;
            }
            case "MotionBlur" when isUrp && body.Length == 36:
            {
                if (!TryReadBinIntParam(body, ref pos, out _)) return false; // mode
                if (!TryReadBinIntParam(body, ref pos, out int? quality)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? intensity)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? clamp)) return false;
                var ov = new AdvancedMotionBlurOverride(intensity, clamp, null, quality);
                if (ov.HasAnyOverride) { motionBlur = ov; return true; }
                return false;
            }
            case "MotionBlur" when isHdrp && body.Length >= 36:
            {
                if (!TryReadBinIntParam(body, ref pos, out int? quality)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? intensity)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? minVel)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? maxVel)) return false;
                float? clamp = maxVel.HasValue && float.IsFinite(maxVel.Value) && maxVel.Value > 0f
                    ? maxVel.Value / 1000f
                    : null;
                var ov = new AdvancedMotionBlurOverride(intensity, clamp, minVel, quality)
                {
                    MaximumVelocity = maxVel
                };
                if (ov.HasAnyOverride) { motionBlur = ov; return true; }
                return false;
            }
            case "ChromaticAberration" when isUrp && (body.Length == 12 || body.Length == 20):
            {
                if (!TryReadBinFloatParam(body, ref pos, out float? intensity)) return false;
                if (intensity.HasValue) { chromaticAberration = new AdvancedChromaticAberrationOverride(intensity); return true; }
                return false;
            }
            case "ChromaticAberration" when isHdrp && body.Length >= 36:
            {
                if (!TryReadBinIntParam(body, ref pos, out _)) return false; // quality
                // spectralLut (4B override + 12B PPtr)
                if (!TryReadAlignedBool(body, ref pos, out _)) return false;
                if (pos + 12 > body.Length) return false;
                pos += 12;
                if (!TryReadBinFloatParam(body, ref pos, out float? intensity)) return false;
                int? maxSamples = null;
                if (pos + 8 <= body.Length && !TryReadBinIntParam(body, ref pos, out maxSamples)) return false;
                var ov = new AdvancedChromaticAberrationOverride(intensity, maxSamples);
                if (ov.HasAnyOverride) { chromaticAberration = ov; return true; }
                return false;
            }
            case "FilmGrain" when body.Length >= 28:
            {
                if (!TryReadBinIntParam(body, ref pos, out int? rawType)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? intensity)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? response)) return false;
                AdvancedFilmGrainType? grainType = rawType.HasValue && Enum.IsDefined((AdvancedFilmGrainType)rawType.Value)
                    ? (AdvancedFilmGrainType)rawType.Value
                    : null;
                var ov = new AdvancedFilmGrainOverride(grainType, intensity, response);
                if (ov.HasAnyOverride) { filmGrain = ov; return true; }
                return false;
            }
            case "LensDistortion" when body.Length == 48:
            {
                if (!TryReadBinFloatParam(body, ref pos, out float? intensity)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? xMult)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? yMult)) return false;
                if (!TryReadBinVec2Param(body, ref pos, out Vec2? center)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? scale)) return false;
                var ov = new AdvancedLensDistortionOverride(intensity, xMult, yMult, center, scale);
                if (ov.HasAnyOverride) { lensDistortion = ov; return true; }
                return false;
            }
            case "SplitToning" when body.Length == 52:
            {
                if (!TryReadBinColorRgbParam(body, ref pos, out Vec3? shadows)) return false;
                if (!TryReadBinColorRgbParam(body, ref pos, out Vec3? highlights)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? balance)) return false;
                var ov = new AdvancedSplitToningOverride(shadows, highlights, balance);
                if (ov.HasAnyOverride) { splitToning = ov; return true; }
                return false;
            }
            case "WhiteBalance" when body.Length == 20:
            {
                if (!TryReadBinFloatParam(body, ref pos, out float? temp)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? tint)) return false;
                var ov = new Scene3DUrpWhiteBalanceOverride(temp, tint);
                if (ov.HasAnyOverride) { whiteBalance = ov; return true; }
                return false;
            }
            case "LiftGammaGain" when body.Length == 64:
            {
                if (!TryReadBinVec4Param(body, ref pos, out Vec4? lift)) return false;
                if (!TryReadBinVec4Param(body, ref pos, out Vec4? gamma)) return false;
                if (!TryReadBinVec4Param(body, ref pos, out Vec4? gain)) return false;
                var ov = new Scene3DUrpLiftGammaGainOverride(lift, gamma, gain);
                if (ov.HasAnyOverride) { liftGammaGain = ov; return true; }
                return false;
            }
            case "ShadowsMidtonesHighlights" when body.Length == 96:
            {
                if (!TryReadBinVec4Param(body, ref pos, out Vec4? shadows)) return false;
                if (!TryReadBinVec4Param(body, ref pos, out Vec4? midtones)) return false;
                if (!TryReadBinVec4Param(body, ref pos, out Vec4? highlights)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? shadowsStart)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? shadowsEnd)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? highlightsStart)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? highlightsEnd)) return false;
                var ov = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                    shadows, midtones, highlights, shadowsStart, shadowsEnd, highlightsStart, highlightsEnd);
                if (ov.HasAnyOverride) { smh = ov; return true; }
                return false;
            }
            case "ScreenSpaceReflection" when isHdrp && body.Length >= 60:
            {
                if (!TryReadBinIntParam(body, ref pos, out _)) return false; // quality
                if (!TryReadBinBoolParam(body, ref pos, out bool? enabled)) return false;
                if (!TryReadBinBoolParam(body, ref pos, out _)) return false; // enabledTransparent
                if (!TryReadBinFloatParam(body, ref pos, out float? minSmooth)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? smoothFade)) return false;
                if (!TryReadBinBoolParam(body, ref pos, out bool? reflectSky)) return false;
                float? thickness = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out thickness)) return false;
                int? maxSteps = null;
                if (pos + 8 <= body.Length && !TryReadBinIntParam(body, ref pos, out maxSteps)) return false;
                float? screenFade = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out screenFade)) return false;
                var ov = new AdvancedSsrOverride(enabled, maxSteps, minSmooth, smoothFade, thickness, screenFade, null, null, reflectSky);
                if (ov.HasAnyOverride) { ssr = ov; return true; }
                return false;
            }
            case "Fog" when isHdrp && body.Length >= 176:
            {
                // HDRP 12-17 Fog stripped layout:
                // active(4), quality(8), enabled(8), colorMode(8), color(20), tint(20),
                // maxFogDist(8), mipMax(8), mipNear(8), mipFar(8), baseH(8), maxH(8), mfp(8), enableVolumetricFog(8) = 132B
                // followed by: albedo(20), globalLightProbeDimmer(8), depthExtent(8), sliceDistributionUniformity(8), anisotropy(8) = +52B (184B)
                if (!TryReadBinIntParam(body, ref pos, out _)) return false; // quality
                if (!TryReadBinBoolParam(body, ref pos, out bool? enabled)) return false;
                if (!TryReadBinIntParam(body, ref pos, out _)) return false; // colorMode
                if (!TryReadBinColorRgbParam(body, ref pos, out _)) return false; // color
                if (!TryReadBinColorRgbParam(body, ref pos, out _)) return false; // tint
                if (!TryReadBinFloatParam(body, ref pos, out float? maxFogDist)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out _)) return false; // mipMax
                if (!TryReadBinFloatParam(body, ref pos, out _)) return false; // mipNear
                if (!TryReadBinFloatParam(body, ref pos, out _)) return false; // mipFar
                if (!TryReadBinFloatParam(body, ref pos, out float? baseH)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? maxH)) return false;
                if (!TryReadBinFloatParam(body, ref pos, out float? mfp)) return false;
                if (!TryReadBinBoolParam(body, ref pos, out bool? volFog)) return false;
                Vec3? albedoSrgb = null;
                if (pos + 20 <= body.Length && !TryReadBinColorRgbParam(body, ref pos, out albedoSrgb)) return false;
                Vec3? albedoLin = albedoSrgb.HasValue ? SrgbToLinear(albedoSrgb.Value) : null;
                float? probeDimmer = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out probeDimmer)) return false;
                float? depthExtent = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out depthExtent)) return false;
                float? sliceUniformity = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out sliceUniformity)) return false;
                float? anisotropy = null;
                if (pos + 8 <= body.Length && !TryReadBinFloatParam(body, ref pos, out anisotropy)) return false;
                var ov = new AdvancedVolumetricFogOverride(
                    enabled, volFog, mfp, anisotropy, albedoLin, baseH, maxH,
                    depthExtent, sliceUniformity, probeDimmer, maxFogDist);
                if (ov.HasAnyOverride) { volumetricFog = ov; return true; }
                return false;
            }
            default:
                return false;
        }
    }

    private static bool TryReadVolumeObject(
        MonoBehaviour volumeBehaviour,
        MonoScript volumeScript,
        TypeTreeStore? typeTrees,
        PlayerBehaviourFields? behaviourFields,
        Dictionary<SerializedFile, FileReader>? clonedReaders,
        out AdvancedVolumeOverride? volumeOverride)
    {
        volumeOverride = null;
        var file = volumeBehaviour.assetsFile;
        var fields = TryReadBehaviourFields(volumeBehaviour, volumeScript, typeTrees, behaviourFields);

        bool isGlobal;
        float priority;
        float blendDistance;
        float weight;
        PPtr<MonoBehaviour> profilePtr;

        if (fields != null)
        {
            isGlobal = ReadBool(fields, fields.Contains("isGlobal") ? "isGlobal" : "m_IsGlobal");
            priority = ReadFloat(fields, "priority", 0f);
            blendDistance = ReadFloat(fields, "blendDistance", 0f);
            weight = ReadFloat(fields, "weight", 1f);
            profilePtr = ReadPPtr<MonoBehaviour>(fields, "sharedProfile", file);
        }
        else
        {
            var body = ReadRawBehaviourBody(volumeBehaviour);
            if (body.Length != 28) return false;
            int pos = 0;
            if (!TryReadAlignedBool(body, ref pos, out isGlobal)) return false;
            priority = ReadSingleLE(body, ref pos);
            blendDistance = ReadSingleLE(body, ref pos);
            weight = ReadSingleLE(body, ref pos);
            int fileId = ReadInt32LE(body, ref pos);
            long pathId = ReadInt64LE(body, ref pos);
            profilePtr = new PPtr<MonoBehaviour>(fileId, pathId, file);
        }

        if (profilePtr.IsNull || !float.IsFinite(weight) || weight <= 0f)
        {
            return false;
        }

        var profile = ResolvePPtr(file, profilePtr, clonedReaders);
        if (profile == null)
        {
            return false;
        }

        var profilePtrs = ReadVolumeProfileComponentPtrs(profile, typeTrees, behaviourFields, clonedReaders);
        if (profilePtrs.Count == 0)
        {
            return false;
        }

        AdvancedDofOverride? dof = null;
        AdvancedMotionBlurOverride? mb = null;
        AdvancedChromaticAberrationOverride? ca = null;
        AdvancedFilmGrainOverride? fg = null;
        AdvancedLensDistortionOverride? ld = null;
        AdvancedSplitToningOverride? st = null;
        Scene3DUrpWhiteBalanceOverride? wb = null;
        Scene3DUrpLiftGammaGainOverride? lgg = null;
        Scene3DUrpShadowsMidtonesHighlightsOverride? smh = null;
        AdvancedSsrOverride? ssr = null;
        AdvancedVolumetricFogOverride? vf = null;

        for (int i = 0; i < profilePtrs.Count; i++)
        {
            var compObj = ResolvePPtr(profile.assetsFile, profilePtrs[i], clonedReaders);
            if (compObj == null || compObj.m_Script.IsNull) continue;
            var compScript = ResolvePPtr(compObj.assetsFile, compObj.m_Script, clonedReaders);
            if (compScript == null) continue;

            var compFields = TryReadBehaviourFields(compObj, compScript, typeTrees, behaviourFields);
            if (compFields != null)
            {
                TryReadVolumeComponentFromFields(
                    compScript.m_Namespace, compScript.m_ClassName, compFields,
                    ref dof, ref mb, ref ca, ref fg, ref ld, ref st, ref wb, ref lgg, ref smh, ref ssr, ref vf);
            }
            else
            {
                var body = ReadRawBehaviourBody(compObj);
                TryReadStrippedVolumeComponent(
                    compScript.m_Namespace, compScript.m_ClassName, body,
                    ref dof, ref mb, ref ca, ref fg, ref ld, ref st, ref wb, ref lgg, ref smh, ref ssr, ref vf);
            }
        }

        int layer = 0;
        GameObject? owner = null;
        if (!volumeBehaviour.m_GameObject.IsNull && ResolvePPtr(file, volumeBehaviour.m_GameObject, clonedReaders) is { } resolvedOwner)
        {
            if (!resolvedOwner.m_IsActive) return false;
            owner = resolvedOwner;
            layer = Math.Clamp(owner.m_Layer, 0, 31);
        }

        Scene3DVolumeCollider[]? colliders = null;
        if (!isGlobal)
        {
            if (owner == null)
            {
                return false;
            }
            colliders = ReadLocalColliders(owner, typeTrees, clonedReaders);
            if (colliders.Length == 0)
            {
                return false;
            }
        }

        var candidate = new AdvancedVolumeOverride(
            IsGlobal: isGlobal,
            Priority: float.IsFinite(priority) ? priority : 0f,
            Weight: Math.Clamp(weight, 0f, 1f),
            BlendDistance: float.IsFinite(blendDistance) ? MathF.Max(0f, blendDistance) : 0f,
            Layer: layer,
            Colliders: colliders,
            DepthOfField: dof,
            MotionBlur: mb,
            ChromaticAberration: ca,
            FilmGrain: fg,
            LensDistortion: ld,
            SplitToning: st,
            WhiteBalance: wb,
            LiftGammaGain: lgg,
            ShadowsMidtonesHighlights: smh,
            ScreenSpaceReflection: ssr,
            VolumetricFog: vf);

        if (!candidate.HasAnyOverride)
        {
            return false;
        }

        volumeOverride = candidate;
        return true;
    }

    internal static bool TryReadPlanarReflectionProbeFromFields(
        string name,
        Vec3 worldPosUnity,
        Quat worldRotUnity,
        IDictionary fields,
        out Scene3DPlanarReflectionProbe? probe)
    {
        probe = null;
        if (fields.Contains("m_Type") && fields["m_Type"] is int probeType && probeType != 1)
        {
            return false;
        }

        var q = worldRotUnity.LengthSquared() > 1e-8f ? Quat.Normalize(worldRotUnity) : Quat.Identity;
        var localPos = ReadDirectVec3(fields, "m_CaptureMirrorPlaneLocalPosition", Vec3.Zero);
        var localNormal = ReadDirectVec3(fields, "m_CaptureMirrorPlaneLocalNormal", Vec3.UnitY);

        var planeOrigin = worldPosUnity + Vec3.Transform(localPos, q);
        var planeNormal = Vec3.Transform(localNormal, q);
        float nLenSq = planeNormal.LengthSquared();
        planeNormal = float.IsFinite(nLenSq) && nLenSq > 1e-8f ? planeNormal / MathF.Sqrt(nLenSq) : Vec3.UnitY;

        var refAxis = MathF.Abs(planeNormal.Y) < 0.99f ? Vec3.UnitY : Vec3.UnitZ;
        var planeRight = Vec3.Normalize(Vec3.Cross(refAxis, planeNormal));
        var planeForward = Vec3.Normalize(Vec3.Cross(planeNormal, planeRight));

        Vec3 boxSize = new(10f, 0.5f, 10f);
        float blendDist = 0.25f;
        if (fields.Contains("m_InfluenceVolume") && fields["m_InfluenceVolume"] is IDictionary infl)
        {
            boxSize = ReadDirectVec3(infl, "m_BoxSize", boxSize);
            var bPos = ReadDirectVec3(infl, "m_BoxBlendDistancePositive", new Vec3(0.25f));
            blendDist = MathF.Max(0f, MathF.Max(bPos.X, bPos.Z));
        }

        float intensity = ReadFloat(fields, fields.Contains("m_Multiplier") ? "m_Multiplier" : "multiplier", 1f);
        float weight = ReadFloat(fields, fields.Contains("m_Weight") ? "m_Weight" : "weight", 1f);
        float clipOffset = ReadFloat(fields, fields.Contains("m_ClipPlaneOffset") ? "m_ClipPlaneOffset" : "clipPlaneOffset", 0.01f);
        int resolution = ReadInt(fields, fields.Contains("m_Resolution") ? "m_Resolution" : "resolution", 256);
        uint layers = uint.MaxValue;
        if (fields.Contains("m_LightLayers"))
        {
            layers = fields["m_LightLayers"] switch { uint u => u, int s => unchecked((uint)s), _ => uint.MaxValue };
        }

        probe = new Scene3DPlanarReflectionProbe(
            Name: string.IsNullOrWhiteSpace(name) ? "PlanarReflectionProbe" : name,
            PlaneOriginUnity: planeOrigin,
            PlaneNormalUnity: planeNormal,
            PlaneRightUnity: planeRight,
            PlaneForwardUnity: planeForward,
            HalfExtents: new Vec2(MathF.Max(0f, MathF.Abs(boxSize.X) * 0.5f), MathF.Max(0f, MathF.Abs(boxSize.Z) * 0.5f)),
            PlaneThickness: MathF.Max(0f, MathF.Abs(boxSize.Y) * 0.5f),
            ClipPlaneOffset: MathF.Max(0f, clipOffset),
            Resolution: Math.Max(1, resolution),
            Intensity: MathF.Max(0f, intensity),
            Weight: Math.Clamp(weight, 0f, 1f),
            BlendDistance: MathF.Max(0f, blendDist),
            LightLayerMask: layers,
            IsEnabled: true);
        return true;
    }

    internal static bool TryReadLocalVolumetricFogFromFields(
        string name,
        string sourceFileName,
        long gameObjectPathId,
        Vec3 worldPosUnity,
        Quat worldRotUnity,
        IDictionary fields,
        Func<object?, Scene3DAssetRef>? resolveTexRef,
        out Scene3DLocalVolumetricFogInfo? fog)
    {
        fog = null;
        IDictionary p = fields.Contains("parameters") && fields["parameters"] is IDictionary pd ? pd : fields;
        var albedoSrgb = ReadDirectVec3(p, "albedo", Vec3.One);
        var albedoLin = SrgbToLinear(albedoSrgb);
        float mfp = ReadFloat(p, "meanFreePath", float.NaN);
        if (!float.IsFinite(mfp) || mfp <= 0f)
            throw new InvalidDataException("Local volumetric fog requires a positive mean free path.");
        float aniso = ReadFloat(p, "anisotropy", 0f);
        var size = ReadDirectVec3(p, "size", new Vec3(10f, 10f, 10f));
        var scroll = ReadDirectVec3(p, "textureScrollingSpeed", Vec3.Zero);
        var tiling = ReadDirectVec3(p, "textureTiling", Vec3.One);
        var posFade = ReadDirectVec3(p, "positiveFade", Vec3.Zero);
        var negFade = ReadDirectVec3(p, "negativeFade", Vec3.Zero);
        bool invertFade = ReadBool(p, "invertFade");
        float distStart = ReadFloat(p, "distanceFadeStart", 10000f);
        float distEnd = ReadFloat(p, "distanceFadeEnd", 10000f);
        float blend = ReadFloat(p, "blendDistance", 0f);
        float priority = ReadFloat(p, "priority", 0f);
        var texRef = resolveTexRef != null && p.Contains("volumeMask")
            ? resolveTexRef(p["volumeMask"])
            : Scene3DAssetRef.Empty;
        fog = new Scene3DLocalVolumetricFogInfo(
            Name: string.IsNullOrWhiteSpace(name) ? "LocalVolumetricFog" : name,
            SourceFileName: sourceFileName,
            GameObjectPathId: gameObjectPathId,
            WorldPositionUnity: worldPosUnity,
            WorldRotationUnity: worldRotUnity.LengthSquared() > 1e-8f ? Quat.Normalize(worldRotUnity) : Quat.Identity,
            Size: new Vec3(MathF.Abs(size.X), MathF.Abs(size.Y), MathF.Abs(size.Z)),
            AlbedoLinear: Vec3.Max(albedoLin, Vec3.Zero),
            MeanFreePath: mfp,
            Anisotropy: float.IsFinite(aniso) ? Math.Clamp(aniso, -0.9999f, 0.9999f) : 0f,
            TextureMask: texRef,
            TextureScrollingSpeed: scroll,
            TextureTiling: tiling,
            BlendDistance: MathF.Max(0f, blend),
            PositiveFade: posFade,
            NegativeFade: negFade,
            InvertFade: invertFade,
            DistanceFadeStart: MathF.Max(0f, distStart),
            DistanceFadeEnd: MathF.Max(0f, distEnd),
            IsEnabled: true,
            Priority: float.IsFinite(priority) ? priority : 0f)
        {
            BlendingMode = ReadInt(p, "blendingMode", 1),
            FalloffMode = ReadInt(p, "falloffMode", 0)
        };
        return true;
    }

    private static bool TryReadPlanarReflectionProbe(
        MonoBehaviour comp,
        MonoScript script,
        TypeTreeStore? typeTrees,
        PlayerBehaviourFields? behaviourFields,
        Dictionary<SerializedFile, FileReader>? clonedReaders,
        out Scene3DPlanarReflectionProbe? probe)
    {
        probe = null;
        var fields = TryReadBehaviourFields(comp, script, typeTrees, behaviourFields);
        if (fields == null)
        {
            return false;
        }

        Vec3 worldPos = Vec3.Zero;
        Quat worldRot = Quat.Identity;
        string name = "PlanarReflectionProbe";
        if (!comp.m_GameObject.IsNull && ResolvePPtr(comp.assetsFile, comp.m_GameObject, clonedReaders) is { } owner)
        {
            if (!owner.m_IsActive) return false;
            name = owner.m_Name;
            ReadTransformWorld(owner, clonedReaders, out worldPos, out worldRot);
        }

        return TryReadPlanarReflectionProbeFromFields(name, worldPos, worldRot, fields, out probe);
    }

    internal static bool TryReadAdaptiveProbeVolumeFromFields(
        Vec3 worldPosUnity,
        IDictionary fields,
        out AdaptiveProbeVolumeData? apvData,
        out AdaptiveProbeVolumeSample? sample) =>
        TryReadAdaptiveProbeVolumeFromFields(worldPosUnity, fields, sourceAssetKind: null, out apvData, out sample);

    internal static bool TryReadAdaptiveProbeVolumeFromFields(
        Vec3 worldPosUnity,
        IDictionary fields,
        string? sourceAssetKind,
        out AdaptiveProbeVolumeData? apvData,
        out AdaptiveProbeVolumeSample? sample)
    {
        apvData = null;
        sample = null;

        if (TryReadUnityApvAssetFromFields(worldPosUnity, fields, sourceAssetKind, out apvData))
        {
            return true;
        }

        // Serialized brick grid payload with explicit bounds and SH arrays (no artificial grid dimension cap).
        if (TryReadBounds(fields, "globalBounds", out var min, out var max)
            || TryReadBounds(fields, "bounds", out min, out max))
        {
            int gx = ReadInt(fields, "gridX", 0);
            int gy = ReadInt(fields, "gridY", 0);
            int gz = ReadInt(fields, "gridZ", 0);
            if (gx > 0 && gy > 0 && gz > 0
                && fields.Contains("m_L0") && fields["m_L0"] is IList l0List)
            {
                long expectedTotal = (long)gx * gy * gz;
                if (expectedTotal > 0 && expectedTotal <= int.MaxValue && l0List.Count >= expectedTotal)
                {
                    int total = (int)expectedTotal;
                    var l0 = new Vec3[total];
                    var l1x = new Vec3[total];
                    var l1y = new Vec3[total];
                    var l1z = new Vec3[total];
                    var l1xList = fields.Contains("m_L1X") ? fields["m_L1X"] as IList : null;
                    var l1yList = fields.Contains("m_L1Y") ? fields["m_L1Y"] as IList : null;
                    var l1zList = fields.Contains("m_L1Z") ? fields["m_L1Z"] as IList : null;
                    var l2_0 = TryReadVec3List(fields, "m_L2_0", total);
                    var l2_1 = TryReadVec3List(fields, "m_L2_1", total);
                    var l2_2 = TryReadVec3List(fields, "m_L2_2", total);
                    var l2_3 = TryReadVec3List(fields, "m_L2_3", total);
                    var l2_c = TryReadVec3List(fields, "m_L2_C", total);
                    var validity = TryReadFloatScalarBuffer(fields, ["m_Validity", "validityData", "m_ValidityData"], total);
                    var skyOcc = TryReadVec4Buffer(fields, ["m_SkyOcclusionDataL0L1", "skyOcclusionDataL0L1", "m_SkyOcclusion"], total);
                    var skyDirs = TryReadByteBuffer(fields, ["m_SkyShadingDirectionIndices", "skyShadingDirectionIndices"]);
                    int l0Chunk = ReadFirstInt(fields, ["m_L0ChunkSize", "L0ChunkSize"], 0);
                    int l1Chunk = ReadFirstInt(fields, ["m_L1ChunkSize", "L1ChunkSize"], 0);
                    int l2Chunk = ReadFirstInt(fields, ["m_L2ChunkSize", "m_L2TextureChunkSize", "L2ChunkSize"], 0);

                    for (int i = 0; i < total; i++)
                    {
                        l0[i] = ExtractVec3(l0List[i], Vec3.Zero);
                        if (l1xList != null && i < l1xList.Count) l1x[i] = ExtractVec3(l1xList[i], Vec3.Zero);
                        if (l1yList != null && i < l1yList.Count) l1y[i] = ExtractVec3(l1yList[i], Vec3.Zero);
                        if (l1zList != null && i < l1zList.Count) l1z[i] = ExtractVec3(l1zList[i], Vec3.Zero);
                    }

                    float intensity = ReadFloat(fields, "intensity", 1f);
                    apvData = AdaptiveProbeVolumeData.FromBrickGrid(
                        min, max, gx, gy, gz, l0, l1x, l1y, l1z, intensity, total,
                        l2_0, l2_1, l2_2, l2_3, l2_c,
                        isOriginallySerialized: true,
                        sourceAssetKind: string.IsNullOrWhiteSpace(sourceAssetKind) ? "SerializedBrickGrid" : sourceAssetKind!,
                        validity: validity,
                        skyOcclusionL0L1: skyOcc,
                        skyShadingDirectionIndices: skyDirs,
                        cellCount: 0,
                        l0ChunkSize: l0Chunk,
                        l1ChunkSize: l1Chunk,
                        l2ChunkSize: l2Chunk);
                    return true;
                }
            }
        }

        // ProbeVolume component with explicit SH irradiance payload (fail closed when only bounds/size exist).
        if (fields.Contains("size") && fields["size"] is IDictionary
            && fields.Contains("shL0") && fields["shL0"] is IDictionary shL0Dict)
        {
            var l0 = ExtractVec3(shL0Dict, Vec3.Zero);
            var l1x = ReadDirectVec3(fields, "shL1X", Vec3.Zero);
            var l1y = ReadDirectVec3(fields, "shL1Y", Vec3.Zero);
            var l1z = ReadDirectVec3(fields, "shL1Z", Vec3.Zero);
            sample = new AdaptiveProbeVolumeSample(worldPosUnity, l0, l1x, l1y, l1z, 1f);
            return true;
        }

        return false;
    }

    internal static bool TryReadUnityApvAssetFromFields(
        Vec3 worldPosUnity,
        IDictionary fields,
        string? sourceAssetKind,
        out AdaptiveProbeVolumeData? apvData)
    {
        apvData = null;

        bool hasApvStructure = fields.Contains("m_Cells") || fields.Contains("cells")
            || fields.Contains("m_SharedData") || fields.Contains("sharedData")
            || fields.Contains("m_BrickPool") || fields.Contains("m_BrickIndex")
            || fields.Contains("m_L0ChunkSize") || fields.Contains("m_L1ChunkSize") || fields.Contains("m_L2ChunkSize")
            || fields.Contains("m_L0_L1Rx") || fields.Contains("m_L1G_L1Ry") || fields.Contains("m_L1B_L1Rz");
        if (!hasApvStructure)
        {
            return false;
        }

        int l0ChunkSize = ReadFirstInt(fields, ["m_L0ChunkSize", "L0ChunkSize"], 0);
        int l1ChunkSize = ReadFirstInt(fields, ["m_L1ChunkSize", "L1ChunkSize"], 0);
        int l2ChunkSize = ReadFirstInt(fields, ["m_L2ChunkSize", "m_L2TextureChunkSize", "L2ChunkSize"], 0);

        IDictionary? sharedDict = GetSubDictionary(fields, ["m_SharedData", "sharedData", "m_CellSharedDataAsset"]);
        IDictionary? poolDict = GetSubDictionary(fields, ["m_BrickPool", "brickPool", "m_Pool"]) ?? fields;
        IDictionary? indexDict = GetSubDictionary(fields, ["m_BrickIndex", "brickIndex"]);
        IList? cellsList = GetSubList(fields, ["m_Cells", "cells", "cellDescs"]);
        int cellCount = cellsList?.Count ?? 0;

        float minBrickSize = MathF.Max(0.05f, ReadFirstFloat(fields, ["m_MinBrickSize", "minBrickSize", "m_MinDistanceBetweenProbes", "minDistanceBetweenProbes"], 1f));
        float cellSizeInBricks = MathF.Max(1f, ReadFirstFloat(fields, ["m_CellSizeInBricks", "cellSizeInBricks"], 3f));
        float cellSizeMeters = minBrickSize * cellSizeInBricks;
        float intensity = ReadFirstFloat(fields, ["m_Intensity", "intensity"], 1f);

        Vec4[]? l0L1Rx = TryReadVec4Buffer(poolDict, ["m_L0_L1Rx", "L0_L1Rx", "m_L0Data", "L0_L1RxBuffer"])
            ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_L0_L1Rx", "L0_L1Rx", "m_L0Data"]) : null);
        Vec4[]? l1GL1Ry = TryReadVec4Buffer(poolDict, ["m_L1G_L1Ry", "L1G_L1Ry", "m_L1GData"])
            ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_L1G_L1Ry", "L1G_L1Ry", "m_L1GData"]) : null);
        Vec4[]? l1BL1Rz = TryReadVec4Buffer(poolDict, ["m_L1B_L1Rz", "L1B_L1Rz", "m_L1BData"])
            ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_L1B_L1Rz", "L1B_L1Rz", "m_L1BData"]) : null);

        Vec3[]? l0 = null;
        Vec3[]? l1x = null;
        Vec3[]? l1y = null;
        Vec3[]? l1z = null;
        Vec3[]? l2_0 = null;
        Vec3[]? l2_1 = null;
        Vec3[]? l2_2 = null;
        Vec3[]? l2_3 = null;
        Vec3[]? l2_c = null;
        float[]? validity = null;
        Vec4[]? skyOcc = null;
        byte[]? skyDirs = null;
        int brickCount = 0;

        if (l0L1Rx is { Length: > 0 })
        {
            int count = l0L1Rx.Length;
            l0 = new Vec3[count];
            l1x = new Vec3[count];
            l1y = new Vec3[count];
            l1z = new Vec3[count];
            for (int i = 0; i < count; i++)
            {
                var p0 = l0L1Rx[i];
                var pG = l1GL1Ry != null && i < l1GL1Ry.Length ? l1GL1Ry[i] : Vec4.Zero;
                var pB = l1BL1Rz != null && i < l1BL1Rz.Length ? l1BL1Rz[i] : Vec4.Zero;
                l0[i] = new Vec3(p0.X, p0.Y, p0.Z);
                l1x[i] = new Vec3(p0.W, pG.X, pB.X);
                l1y[i] = new Vec3(pG.W, pG.Y, pB.Y);
                l1z[i] = new Vec3(pB.W, pG.Z, pB.Z);
            }

            var rawL2_0 = TryReadVec4Buffer(poolDict, ["m_L2_0", "L2_0"], count)
                ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_L2_0", "L2_0"], count) : null);
            var rawL2_1 = TryReadVec4Buffer(poolDict, ["m_L2_1", "L2_1"], count)
                ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_L2_1", "L2_1"], count) : null);
            var rawL2_2 = TryReadVec4Buffer(poolDict, ["m_L2_2", "L2_2"], count)
                ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_L2_2", "L2_2"], count) : null);
            var rawL2_3 = TryReadVec4Buffer(poolDict, ["m_L2_3", "L2_3"], count)
                ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_L2_3", "L2_3"], count) : null);
            if (rawL2_0 != null && rawL2_1 != null && rawL2_2 != null && rawL2_3 != null)
            {
                l2_0 = new Vec3[count];
                l2_1 = new Vec3[count];
                l2_2 = new Vec3[count];
                l2_3 = new Vec3[count];
                l2_c = new Vec3[count];
                for (int i = 0; i < count; i++)
                {
                    l2_0[i] = new Vec3(rawL2_0[i].X, rawL2_0[i].Y, rawL2_0[i].Z);
                    l2_1[i] = new Vec3(rawL2_1[i].X, rawL2_1[i].Y, rawL2_1[i].Z);
                    l2_2[i] = new Vec3(rawL2_2[i].X, rawL2_2[i].Y, rawL2_2[i].Z);
                    l2_3[i] = new Vec3(rawL2_3[i].X, rawL2_3[i].Y, rawL2_3[i].Z);
                    l2_c[i] = new Vec3(rawL2_0[i].W, rawL2_1[i].W, rawL2_2[i].W);
                }
            }
        }
        else if (cellsList is { Count: > 0 })
        {
            var aggL0 = new List<Vec3>();
            var aggL1X = new List<Vec3>();
            var aggL1Y = new List<Vec3>();
            var aggL1Z = new List<Vec3>();
            var aggVal = new List<float>();
            var aggSky = new List<Vec4>();
            var cellMin = new Vec3(float.PositiveInfinity);
            var cellMax = new Vec3(float.NegativeInfinity);
            bool anyCellVal = false;
            bool anyCellSky = false;

            for (int c = 0; c < cellsList.Count; c++)
            {
                if (cellsList[c] is not IDictionary cell)
                {
                    continue;
                }

                brickCount += Math.Max(0, ReadFirstInt(cell, ["bricksCount", "brickCount", "m_BrickCount"], 0));
                if (cell.Contains("position") || cell.Contains("m_Position"))
                {
                    var cp = ReadFirstVec3(cell, ["position", "m_Position"], worldPosUnity);
                    var cWorldMin = cp * cellSizeMeters;
                    cellMin = Vec3.Min(cellMin, cWorldMin);
                    cellMax = Vec3.Max(cellMax, cWorldMin + new Vec3(cellSizeMeters));
                }

                var cellData = GetSubDictionary(cell, ["data", "m_Data"]) ?? cell;
                var cellShared = GetSubDictionary(cell, ["sharedData", "m_SharedData"]) ?? cell;
                var cellL0 = TryReadVec3Buffer(cellData, ["m_L0", "L0", "shL0"]);
                if (cellL0 is { Length: > 0 })
                {
                    var cellL1X = TryReadVec3Buffer(cellData, ["m_L1X", "L1X", "shL1X"]);
                    var cellL1Y = TryReadVec3Buffer(cellData, ["m_L1Y", "L1Y", "shL1Y"]);
                    var cellL1Z = TryReadVec3Buffer(cellData, ["m_L1Z", "L1Z", "shL1Z"]);
                    var cellV = TryReadFloatScalarBuffer(cellShared, ["m_Validity", "validity", "validityData"], cellL0.Length);
                    var cellSky = TryReadVec4Buffer(cellShared, ["m_SkyOcclusionDataL0L1", "skyOcclusionDataL0L1", "m_SkyOcclusion"], cellL0.Length);
                    if (cellV != null) anyCellVal = true;
                    if (cellSky != null) anyCellSky = true;
                    for (int i = 0; i < cellL0.Length; i++)
                    {
                        aggL0.Add(cellL0[i]);
                        aggL1X.Add(cellL1X != null && i < cellL1X.Length ? cellL1X[i] : Vec3.Zero);
                        aggL1Y.Add(cellL1Y != null && i < cellL1Y.Length ? cellL1Y[i] : Vec3.Zero);
                        aggL1Z.Add(cellL1Z != null && i < cellL1Z.Length ? cellL1Z[i] : Vec3.Zero);
                        aggVal.Add(cellV != null && i < cellV.Length ? cellV[i] : 1f);
                        aggSky.Add(cellSky != null && i < cellSky.Length ? cellSky[i] : Vec4.One);
                    }
                }
                else
                {
                    var cellL0L1 = TryReadVec4Buffer(cellData, ["m_L0_L1Rx", "L0_L1Rx"]);
                    if (cellL0L1 is { Length: > 0 })
                    {
                        var cellL1G = TryReadVec4Buffer(cellData, ["m_L1G_L1Ry", "L1G_L1Ry"]);
                        var cellL1B = TryReadVec4Buffer(cellData, ["m_L1B_L1Rz", "L1B_L1Rz"]);
                        var cellV = TryReadFloatScalarBuffer(cellShared, ["m_Validity", "validity", "validityData"], cellL0L1.Length);
                        var cellSky = TryReadVec4Buffer(cellShared, ["m_SkyOcclusionDataL0L1", "skyOcclusionDataL0L1", "m_SkyOcclusion"], cellL0L1.Length);
                        if (cellV != null) anyCellVal = true;
                        if (cellSky != null) anyCellSky = true;
                        for (int i = 0; i < cellL0L1.Length; i++)
                        {
                            var p0 = cellL0L1[i];
                            var pG = cellL1G != null && i < cellL1G.Length ? cellL1G[i] : Vec4.Zero;
                            var pB = cellL1B != null && i < cellL1B.Length ? cellL1B[i] : Vec4.Zero;
                            aggL0.Add(new Vec3(p0.X, p0.Y, p0.Z));
                            aggL1X.Add(new Vec3(p0.W, pG.X, pB.X));
                            aggL1Y.Add(new Vec3(pG.W, pG.Y, pB.Y));
                            aggL1Z.Add(new Vec3(pB.W, pG.Z, pB.Z));
                            aggVal.Add(cellV != null && i < cellV.Length ? cellV[i] : 1f);
                            aggSky.Add(cellSky != null && i < cellSky.Length ? cellSky[i] : Vec4.One);
                        }
                    }
                }
            }

            if (aggL0.Count > 0)
            {
                l0 = aggL0.ToArray();
                l1x = aggL1X.ToArray();
                l1y = aggL1Y.ToArray();
                l1z = aggL1Z.ToArray();
                if (anyCellVal) validity = aggVal.ToArray();
                if (anyCellSky) skyOcc = aggSky.ToArray();
            }
        }

        if (l0 is not { Length: > 0 })
        {
            return false;
        }

        validity ??= TryReadFloatScalarBuffer(poolDict, ["m_Validity", "validityData", "m_ValidityData"], l0.Length)
            ?? (sharedDict != null ? TryReadFloatScalarBuffer(sharedDict, ["m_Validity", "validityData", "m_ValidityData"], l0.Length) : null);
        skyOcc ??= TryReadVec4Buffer(poolDict, ["m_SkyOcclusionDataL0L1", "skyOcclusionDataL0L1", "m_SkyOcclusion"], l0.Length)
            ?? (sharedDict != null ? TryReadVec4Buffer(sharedDict, ["m_SkyOcclusionDataL0L1", "skyOcclusionDataL0L1", "m_SkyOcclusion"], l0.Length) : null);
        skyDirs ??= TryReadByteBuffer(poolDict, ["m_SkyShadingDirectionIndices", "skyShadingDirectionIndices"])
            ?? (sharedDict != null ? TryReadByteBuffer(sharedDict, ["m_SkyShadingDirectionIndices", "skyShadingDirectionIndices"]) : null);

        if (brickCount <= 0 && indexDict != null)
        {
            var chunkList = GetSubList(indexDict, ["m_ChunkList", "m_Index", "m_CellIndices"]);
            brickCount = chunkList?.Count ?? 0;
        }
        if (brickCount <= 0)
        {
            brickCount = Math.Max(1, l0.Length);
        }

        int gx = 0, gy = 0, gz = 0;
        if (poolDict.Contains("m_PoolDim") && poolDict["m_PoolDim"] is IDictionary poolDimDict)
        {
            gx = ReadInt(poolDimDict, "x", 0);
            gy = ReadInt(poolDimDict, "y", 0);
            gz = ReadInt(poolDimDict, "z", 0);
        }
        else if (fields.Contains("m_GridSize") && fields["m_GridSize"] is IDictionary gridDict)
        {
            gx = ReadInt(gridDict, "x", 0);
            gy = ReadInt(gridDict, "y", 0);
            gz = ReadInt(gridDict, "z", 0);
        }
        else
        {
            gx = ReadFirstInt(fields, ["gridX", "m_GridX"], 0);
            gy = ReadFirstInt(fields, ["gridY", "m_GridY"], 0);
            gz = ReadFirstInt(fields, ["gridZ", "m_GridZ"], 0);
        }

        if (gx <= 0 || gy <= 0 || gz <= 0 || (long)gx * gy * gz != l0.Length)
        {
            int cbrt = Math.Max(1, (int)MathF.Floor(MathF.Cbrt(l0.Length)));
            if ((long)cbrt * cbrt * cbrt == l0.Length)
            {
                gx = gy = gz = cbrt;
            }
            else
            {
                gx = l0.Length;
                gy = 1;
                gz = 1;
            }
        }

        if (!TryReadBounds(fields, "globalBounds", out var min, out var max)
            && !TryReadBounds(fields, "bounds", out min, out max))
        {
            if (fields.Contains("minCellPosition") && fields.Contains("maxCellPosition"))
            {
                var minCell = ReadDirectVec3(fields, "minCellPosition", Vec3.Zero);
                var maxCell = ReadDirectVec3(fields, "maxCellPosition", minCell + Vec3.One);
                min = minCell * cellSizeMeters;
                max = (maxCell + Vec3.One) * cellSizeMeters;
            }
            else
            {
                var half = new Vec3(gx * minBrickSize * 0.5f, gy * minBrickSize * 0.5f, gz * minBrickSize * 0.5f);
                min = worldPosUnity - half;
                max = worldPosUnity + half;
            }
        }

        string kind = !string.IsNullOrWhiteSpace(sourceAssetKind)
            ? sourceAssetKind!
            : fields.Contains("m_BrickPool")
                ? "ProbeBrickPool"
                : fields.Contains("m_BrickIndex")
                    ? "ProbeBrickIndex"
                    : fields.Contains("m_Cells") || fields.Contains("cells")
                        ? "ProbeVolumeAsset"
                        : "ProbeVolumeBakingSet";

        apvData = AdaptiveProbeVolumeData.FromBrickGrid(
            min,
            max,
            gx,
            gy,
            gz,
            l0,
            l1x,
            l1y,
            l1z,
            intensity,
            brickCount,
            l2_0,
            l2_1,
            l2_2,
            l2_3,
            l2_c,
            isOriginallySerialized: true,
            sourceAssetKind: kind,
            validity: validity,
            skyOcclusionL0L1: skyOcc,
            skyShadingDirectionIndices: skyDirs,
            cellCount: cellCount,
            l0ChunkSize: l0ChunkSize,
            l1ChunkSize: l1ChunkSize,
            l2ChunkSize: l2ChunkSize);
        return true;
    }

    private static bool TryReadBounds(IDictionary fields, string key, out Vec3 min, out Vec3 max)
    {
        min = Vec3.Zero;
        max = Vec3.Zero;
        if (!fields.Contains(key) || fields[key] is not IDictionary boundsDict)
        {
            return false;
        }
        var center = ReadDirectVec3(boundsDict, "m_Center", Vec3.Zero);
        var extent = Vec3.Abs(ReadDirectVec3(boundsDict, "m_Extent", new Vec3(5f, 5f, 5f)));
        min = center - extent;
        max = center + extent;
        return true;
    }

    private static IDictionary? GetSubDictionary(IDictionary dict, ReadOnlySpan<string> keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (dict.Contains(keys[i]) && dict[keys[i]] is IDictionary sub)
            {
                return sub;
            }
        }
        return null;
    }

    private static IList? GetSubList(IDictionary dict, ReadOnlySpan<string> keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (dict.Contains(keys[i]) && dict[keys[i]] is IList list)
            {
                return list;
            }
        }
        return null;
    }

    private static int ReadFirstInt(IDictionary dict, ReadOnlySpan<string> keys, int fallback)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (dict.Contains(keys[i]))
            {
                return ReadInt(dict, keys[i], fallback);
            }
        }
        return fallback;
    }

    private static float ReadFirstFloat(IDictionary dict, ReadOnlySpan<string> keys, float fallback)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (dict.Contains(keys[i]))
            {
                return ReadFloat(dict, keys[i], fallback);
            }
        }
        return fallback;
    }

    private static Vec3 ReadFirstVec3(IDictionary dict, ReadOnlySpan<string> keys, Vec3 fallback)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (dict.Contains(keys[i]))
            {
                return ReadDirectVec3(dict, keys[i], fallback);
            }
        }
        return fallback;
    }

    private static byte[]? TryReadByteBuffer(IDictionary dict, ReadOnlySpan<string> keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (!dict.Contains(keys[i])) continue;
            var raw = dict[keys[i]];
            if (raw is byte[] bytes && bytes.Length > 0)
            {
                return (byte[])bytes.Clone();
            }
            if (raw is IList list && list.Count > 0)
            {
                var outBytes = new byte[list.Count];
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j] is IConvertible conv)
                    {
                        outBytes[j] = (byte)Math.Clamp(conv.ToInt32(System.Globalization.CultureInfo.InvariantCulture), 0, 255);
                    }
                }
                return outBytes;
            }
        }
        return null;
    }

    private static Vec3[]? TryReadVec3List(IDictionary dict, string key, int count)
    {
        if (!dict.Contains(key) || dict[key] is not IList list || list.Count < count)
        {
            return null;
        }
        var result = new Vec3[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = ExtractVec3(list[i], Vec3.Zero);
        }
        return result;
    }

    private static Vec3[]? TryReadVec3Buffer(IDictionary dict, ReadOnlySpan<string> keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (!dict.Contains(keys[i])) continue;
            var raw = dict[keys[i]];
            if (raw is Vec3[] v3Arr && v3Arr.Length > 0)
            {
                return (Vec3[])v3Arr.Clone();
            }
            if (raw is byte[] bytes && bytes.Length >= 8)
            {
                if (bytes.Length % 12 == 0)
                {
                    int n = bytes.Length / 12;
                    var outArr = new Vec3[n];
                    var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
                    for (int j = 0; j < n; j++) outArr[j] = new Vec3(floats[j * 3], floats[j * 3 + 1], floats[j * 3 + 2]);
                    return outArr;
                }
                if (bytes.Length % 8 == 0)
                {
                    int n = bytes.Length / 8;
                    var outArr = new Vec3[n];
                    var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
                    for (int j = 0; j < n; j++) outArr[j] = new Vec3((float)halfs[j * 4], (float)halfs[j * 4 + 1], (float)halfs[j * 4 + 2]);
                    return outArr;
                }
            }
            if (raw is IList list && list.Count > 0)
            {
                if (list[0] is IDictionary || list[0] is Vec3)
                {
                    var outArr = new Vec3[list.Count];
                    for (int j = 0; j < list.Count; j++) outArr[j] = ExtractVec3(list[j], Vec3.Zero);
                    return outArr;
                }
            }
        }
        return null;
    }

    private static Vec4[]? TryReadVec4Buffer(IDictionary dict, ReadOnlySpan<string> keys, int expectedCount = -1)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (!dict.Contains(keys[i])) continue;
            var raw = dict[keys[i]];
            if (raw is Vec4[] v4Arr && v4Arr.Length > 0)
            {
                return (Vec4[])v4Arr.Clone();
            }
            if (raw is byte[] bytes && bytes.Length >= 4)
            {
                if (expectedCount > 0)
                {
                    if ((long)bytes.Length == (long)expectedCount * 16)
                    {
                        var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
                        var outArr = new Vec4[expectedCount];
                        for (int j = 0; j < expectedCount; j++)
                            outArr[j] = new Vec4(floats[j * 4], floats[j * 4 + 1], floats[j * 4 + 2], floats[j * 4 + 3]);
                        return outArr;
                    }
                    if ((long)bytes.Length == (long)expectedCount * 8)
                    {
                        var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
                        var outArr = new Vec4[expectedCount];
                        for (int j = 0; j < expectedCount; j++)
                            outArr[j] = new Vec4((float)halfs[j * 4], (float)halfs[j * 4 + 1], (float)halfs[j * 4 + 2], (float)halfs[j * 4 + 3]);
                        return outArr;
                    }
                    if ((long)bytes.Length == (long)expectedCount * 4)
                    {
                        var outArr = new Vec4[expectedCount];
                        for (int j = 0; j < expectedCount; j++)
                            outArr[j] = new Vec4(bytes[j * 4] / 255f, bytes[j * 4 + 1] / 255f, bytes[j * 4 + 2] / 255f, bytes[j * 4 + 3] / 255f);
                        return outArr;
                    }
                }
                else
                {
                    if (bytes.Length % 8 == 0 && bytes.Length % 16 != 0)
                    {
                        return ReadHalf4Bytes(bytes);
                    }
                    if (bytes.Length % 16 == 0)
                    {
                        return ShouldInterpretAsHalf4(bytes)
                            ? ReadHalf4Bytes(bytes)
                            : ReadFloat4Bytes(bytes);
                    }
                    if (bytes.Length % 4 == 0)
                    {
                        int n = bytes.Length / 4;
                        var outArr = new Vec4[n];
                        for (int j = 0; j < n; j++)
                            outArr[j] = new Vec4(bytes[j * 4] / 255f, bytes[j * 4 + 1] / 255f, bytes[j * 4 + 2] / 255f, bytes[j * 4 + 3] / 255f);
                        return outArr;
                    }
                }
            }
            if (raw is float[] floatArr && floatArr.Length >= 4)
            {
                int n = floatArr.Length / 4;
                var outArr = new Vec4[n];
                for (int j = 0; j < n; j++)
                    outArr[j] = new Vec4(floatArr[j * 4], floatArr[j * 4 + 1], floatArr[j * 4 + 2], floatArr[j * 4 + 3]);
                return outArr;
            }
            if (raw is IList list && list.Count > 0)
            {
                if (list[0] is IDictionary)
                {
                    var outArr = new Vec4[list.Count];
                    for (int j = 0; j < list.Count; j++)
                    {
                        if (list[j] is IDictionary item)
                        {
                            outArr[j] = new Vec4(
                                ReadFloat(item, "x", ReadFloat(item, "r", 0f)),
                                ReadFloat(item, "y", ReadFloat(item, "g", 0f)),
                                ReadFloat(item, "z", ReadFloat(item, "b", 0f)),
                                ReadFloat(item, "w", ReadFloat(item, "a", 1f)));
                        }
                    }
                    return outArr;
                }
            }
        }
        return null;
    }

    private static Vec4[] ReadFloat4Bytes(byte[] data)
    {
        int n = data.Length / 16;
        var floats = MemoryMarshal.Cast<byte, float>(data.AsSpan());
        var outArr = new Vec4[n];
        for (int j = 0; j < n; j++)
            outArr[j] = new Vec4(floats[j * 4], floats[j * 4 + 1], floats[j * 4 + 2], floats[j * 4 + 3]);
        return outArr;
    }

    private static Vec4[] ReadHalf4Bytes(byte[] data)
    {
        int n = data.Length / 8;
        var halfs = MemoryMarshal.Cast<byte, Half>(data.AsSpan());
        var outArr = new Vec4[n];
        for (int j = 0; j < n; j++)
            outArr[j] = new Vec4((float)halfs[j * 4], (float)halfs[j * 4 + 1], (float)halfs[j * 4 + 2], (float)halfs[j * 4 + 3]);
        return outArr;
    }

    private static bool ShouldInterpretAsHalf4(byte[] data)
    {
        var floatBits = MemoryMarshal.Cast<byte, uint>(data.AsSpan());
        var halfBits = MemoryMarshal.Cast<byte, ushort>(data.AsSpan());

        int floatInvalid = 0;
        int floatNonZero = 0;
        int floatLowZero = 0;
        double floatExpDev = 0;
        for (int j = 0; j < floatBits.Length; j++)
        {
            uint bits = floatBits[j];
            uint exp = (bits >> 23) & 0xFFu;
            uint frac = bits & 0x007FFFFFu;
            if (exp == 0xFFu || (exp == 0u && frac != 0u))
            {
                floatInvalid++;
            }
            else if (exp != 0u)
            {
                floatNonZero++;
                if ((bits & 0xFFFFu) == 0u) floatLowZero++;
                floatExpDev += Math.Abs((int)exp - 127);
            }
        }

        int halfInvalid = 0;
        int halfNonZero = 0;
        double halfExpDev = 0;
        for (int j = 0; j < halfBits.Length; j++)
        {
            ushort bits = halfBits[j];
            int exp = (bits >> 10) & 0x1F;
            int frac = bits & 0x03FF;
            if (exp == 0x1F || (exp == 0 && frac != 0))
            {
                halfInvalid++;
            }
            else if (exp != 0)
            {
                halfNonZero++;
                halfExpDev += Math.Abs(exp - 15);
            }
        }

        if (floatInvalid > 0 && halfInvalid == 0) return true;
        if (halfInvalid > 0 && floatInvalid == 0) return false;
        if (floatInvalid != halfInvalid) return halfInvalid < floatInvalid;

        // Dyadic IEEE-754 float32 values leave low 16 bits zero across non-zero lanes.
        if (floatNonZero > 0 && floatLowZero == floatNonZero) return false;

        double avgFloatExpDev = floatNonZero > 0 ? floatExpDev / floatNonZero : 0;
        double avgHalfExpDev = halfNonZero > 0 ? halfExpDev / halfNonZero : 0;
        return avgHalfExpDev < avgFloatExpDev;
    }

    private static float[]? TryReadFloatScalarBuffer(IDictionary dict, ReadOnlySpan<string> keys, int expectedCount)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (!dict.Contains(keys[i])) continue;
            var raw = dict[keys[i]];
            if (raw is float[] fArr && fArr.Length >= expectedCount)
            {
                var outArr = new float[expectedCount];
                Array.Copy(fArr, outArr, expectedCount);
                return outArr;
            }
            if (raw is byte[] bytes && bytes.Length >= expectedCount)
            {
                var outArr = new float[expectedCount];
                if ((long)bytes.Length == (long)expectedCount * 4)
                {
                    var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
                    for (int j = 0; j < expectedCount; j++) outArr[j] = floats[j];
                    return outArr;
                }
                for (int j = 0; j < expectedCount; j++) outArr[j] = bytes[j] / 255f;
                return outArr;
            }
            if (raw is IList list && list.Count >= expectedCount)
            {
                var outArr = new float[expectedCount];
                for (int j = 0; j < expectedCount; j++)
                {
                    if (list[j] is IConvertible conv)
                    {
                        outArr[j] = conv.ToSingle(System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
                return outArr;
            }
        }
        return null;
    }

    private static bool TryReadAdaptiveProbeVolumeComponent(
        MonoBehaviour comp,
        MonoScript script,
        TypeTreeStore? typeTrees,
        PlayerBehaviourFields? behaviourFields,
        Dictionary<SerializedFile, FileReader>? clonedReaders,
        out AdaptiveProbeVolumeData? apvData,
        out AdaptiveProbeVolumeSample? sample)
    {
        apvData = null;
        sample = null;
        var fields = TryReadBehaviourFields(comp, script, typeTrees, behaviourFields);
        if (fields == null)
        {
            return false;
        }

        Vec3 worldPos = Vec3.Zero;
        if (!comp.m_GameObject.IsNull && ResolvePPtr(comp.assetsFile, comp.m_GameObject, clonedReaders) is { } owner)
        {
            if (!owner.m_IsActive) return false;
            ReadTransformWorld(owner, clonedReaders, out worldPos, out _);
        }

        return TryReadAdaptiveProbeVolumeFromFields(worldPos, fields, script.m_ClassName, out apvData, out sample);
    }

    // --- Low-level asset/field/binary helpers ---

    private static List<PPtr<MonoBehaviour>> ReadVolumeProfileComponentPtrs(
        MonoBehaviour profile,
        TypeTreeStore? typeTrees,
        PlayerBehaviourFields? behaviourFields,
        Dictionary<SerializedFile, FileReader>? clonedReaders)
    {
        var result = new List<PPtr<MonoBehaviour>>();
        var script = profile.m_Script.IsNull ? null : ResolvePPtr(profile.assetsFile, profile.m_Script, clonedReaders);
        var fields = script != null ? TryReadBehaviourFields(profile, script, typeTrees, behaviourFields) : null;
        if (fields != null && fields.Contains("components") && fields["components"] is IList list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var ptr = ExtractPPtr<MonoBehaviour>(list[i], profile.assetsFile);
                if (!ptr.IsNull) result.Add(ptr);
            }
            return result;
        }

        var body = ReadRawBehaviourBody(profile);
        if (body.Length < 4) return result;
        int pos = 0;
        int count = ReadInt32LE(body, ref pos);
        if (count <= 0 || count > 256 || (long)count * 12 > body.Length - pos) return result;
        for (int i = 0; i < count; i++)
        {
            int fid = ReadInt32LE(body, ref pos);
            long pid = ReadInt64LE(body, ref pos);
            var ptr = new PPtr<MonoBehaviour>(fid, pid, profile.assetsFile);
            if (!ptr.IsNull) result.Add(ptr);
        }
        return result;
    }

    private static IDictionary? TryReadBehaviourFields(
        MonoBehaviour behaviour,
        MonoScript script,
        TypeTreeStore? typeTrees,
        PlayerBehaviourFields? behaviourFields)
    {
        try
        {
            if (behaviour.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
            {
                return behaviour.ToType();
            }
            var tree = typeTrees?.GetExactTypeTree(behaviour.serializedType, behaviour.assetsFile?.version, behaviour.assetsFile?.buildType);
            if (tree?.m_Nodes is { Count: > 0 })
            {
                return behaviour.ToType(tree);
            }
            if (behaviourFields != null)
            {
                return behaviourFields.Read(behaviour, script);
            }
        }
        catch
        {
            // Fall back cleanly to stripped binary decoder.
        }
        return null;
    }

    private static byte[] ReadRawBehaviourBody(MonoBehaviour behaviour)
    {
        try
        {
            var reader = behaviour.reader;
            long saved = reader.Position;
            try
            {
                reader.Reset();
                // MonoBehaviour header: m_GameObject(12) + m_Enabled(4) + m_Script(12) + m_Name(4 + alignedLen)
                long end = reader.byteStart + reader.byteSize;
                long start = reader.byteStart + 12 + 4 + 12;
                if (start + 4 > end) return Array.Empty<byte>();
                reader.Position = start;
                int nameLen = reader.ReadInt32();
                if (nameLen < 0 || start + 4 + nameLen > end) return Array.Empty<byte>();
                reader.Position = start + 4 + nameLen;
                reader.AlignStream();
                long bodyLen = end - reader.Position;
                if (bodyLen <= 0 || bodyLen > 1024 * 1024) return Array.Empty<byte>();
                return reader.ReadBytes((int)bodyLen);
            }
            finally
            {
                reader.Position = saved;
            }
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    private static Mat4 ReadTransformWorldMatrix(GameObject go, Dictionary<SerializedFile, FileReader>? clonedReaders = null)
    {
        try
        {
            Transform? tr = null;
            foreach (var ptr in go.m_Components)
            {
                if (ptr.m_FileID == 0 && go.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info)
                    && info.classID is (int)ClassIDType.Transform or (int)ClassIDType.RectTransform)
                {
                    tr = ReadObject<Transform>(go.assetsFile, ptr.m_PathID, clonedReaders);
                    break;
                }
            }
            if (tr == null) return Mat4.Identity;

            var chain = new List<Transform>();
            var visited = new HashSet<(SerializedFile, long)>();
            while (tr != null && visited.Add((tr.assetsFile, tr.m_PathID)))
            {
                chain.Add(tr);
                tr = tr.m_Father.IsNull ? null : ResolvePPtr(tr.assetsFile, tr.m_Father, clonedReaders);
            }

            var mat = Mat4.Identity;
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var c = chain[i];
                var q = new Quat(c.m_LocalRotation.X, c.m_LocalRotation.Y, c.m_LocalRotation.Z, c.m_LocalRotation.W);
                q = q.LengthSquared() > 1e-8f ? Quat.Normalize(q) : Quat.Identity;
                var local = Mat4.CreateScale(c.m_LocalScale.X, c.m_LocalScale.Y, c.m_LocalScale.Z)
                    * Mat4.CreateFromQuaternion(q)
                    * Mat4.CreateTranslation(c.m_LocalPosition.X, c.m_LocalPosition.Y, c.m_LocalPosition.Z);
                mat = local * mat;
            }
            return mat;
        }
        catch
        {
            return Mat4.Identity;
        }
    }

    private static void ReadTransformWorld(GameObject go, Dictionary<SerializedFile, FileReader>? clonedReaders, out Vec3 worldPosUnity, out Quat worldRotUnity)
    {
        var world = ReadTransformWorldMatrix(go, clonedReaders);
        worldPosUnity = world.Translation;
        worldRotUnity = Mat4.Decompose(world, out _, out var rot, out _) ? rot : Quat.Identity;
    }

    internal static Scene3DVolumeCollider[] ReadLocalColliders(
        GameObject owner,
        TypeTreeStore? typeTrees,
        Dictionary<SerializedFile, FileReader>? clonedReaders = null)
    {
        var world = ReadTransformWorldMatrix(owner, clonedReaders);
        var colliders = new List<Scene3DVolumeCollider>();
        foreach (var ptr in owner.m_Components)
        {
            if (ptr.m_FileID != 0 || !owner.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info))
            {
                continue;
            }
            var type = (ClassIDType)info.classID;
            if (type is not (ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider))
            {
                continue;
            }
            try
            {
                var fileReader = GetOrCloneReader(owner.assetsFile, clonedReaders, out bool ownsTempReader);
                try
                {
                    var reader = new ObjectReader(fileReader, owner.assetsFile, info);
                    if (!TryReadLocalColliderFields(reader, typeTrees, out var fields) || fields == null)
                    {
                        continue;
                    }
                    if (!TryReadStrictBool(fields, "m_Enabled", out bool enabled) || !enabled)
                    {
                        continue;
                    }
                    if (TryReadColliderShape(world, type, fields, out var shape))
                    {
                        colliders.Add(shape);
                    }
                }
                finally
                {
                    if (ownsTempReader) fileReader.Dispose();
                }
            }
            catch
            {
                // Skip unreadable collider cleanly rather than failing the whole scene.
            }
        }
        return colliders.ToArray();
    }

    internal static bool TryReadLocalColliderFields(ObjectReader reader, TypeTreeStore? typeTrees, out IDictionary? fields)
    {
        fields = null;
        if (typeTrees != null)
        {
            return SceneCameraReader.TryReadLocalColliderFieldsVersionSafe(reader, typeTrees, out fields);
        }

        if (reader.serializedType?.m_Type is { m_Nodes.Count: > 0 } embeddedTree)
        {
            try
            {
                reader.Reset();
                var decodedTree = TypeTreeHelper.ReadType(embeddedTree, reader);
                if (reader.Position == reader.byteStart + reader.byteSize)
                {
                    fields = decodedTree;
                    return true;
                }
            }
            catch
            {
                // Fall through to version/size-based stripped collider decoding.
            }
        }

        if (reader.type is not (ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider))
        {
            return false;
        }

        int payloadSize = reader.type switch
        {
            ClassIDType.BoxCollider => 24,
            ClassIDType.SphereCollider => 16,
            ClassIDType.CapsuleCollider => 24,
            _ => -1
        };
        if (payloadSize < 0)
        {
            return false;
        }

        int prefixBytes;
        if (reader.byteSize == 44 + payloadSize)
        {
            prefixBytes = 44;
        }
        else if (reader.byteSize == 32 + payloadSize)
        {
            prefixBytes = 32;
        }
        else
        {
            return false;
        }

        reader.Position = reader.byteStart + (prefixBytes - 4);
        byte enabled = reader.ReadByte();
        if (enabled > 1)
        {
            return false;
        }
        reader.Position = reader.byteStart + prefixBytes;

        var decoded = new Dictionary<string, object> { ["m_Enabled"] = enabled };
        if (reader.type == ClassIDType.BoxCollider)
        {
            if (!TryReadFiniteVector(reader, out var size)) return false;
            decoded["m_Size"] = size;
        }
        else
        {
            float radius = reader.ReadSingle();
            if (!float.IsFinite(radius) || radius < 0f) return false;
            decoded["m_Radius"] = radius;
            if (reader.type == ClassIDType.CapsuleCollider)
            {
                float height = reader.ReadSingle();
                int direction = reader.ReadInt32();
                if (!float.IsFinite(height) || height < 0f || direction is < 0 or > 2) return false;
                decoded["m_Height"] = height;
                decoded["m_Direction"] = direction;
            }
        }

        if (!TryReadFiniteVector(reader, out var center))
        {
            return false;
        }
        decoded["m_Center"] = center;
        fields = decoded;
        return true;

        static bool TryReadFiniteVector(ObjectReader r, out Dictionary<string, float> vec)
        {
            float x = r.ReadSingle();
            float y = r.ReadSingle();
            float z = r.ReadSingle();
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            {
                vec = null!;
                return false;
            }
            vec = new Dictionary<string, float> { ["x"] = x, ["y"] = y, ["z"] = z };
            return true;
        }
    }

    internal static bool TryReadColliderShape(Mat4 world, ClassIDType type, IDictionary fields, out Scene3DVolumeCollider collider)
    {
        collider = default;
        if (!Mat4.Decompose(world, out var scale, out var rotation, out _))
        {
            return false;
        }
        scale = Vec3.Abs(scale);
        if (!TryReadStrictVec3(fields, "m_Center", out var localCenter))
        {
            return false;
        }
        var center = Vec3.Transform(localCenter, world);
        if (type == ClassIDType.BoxCollider)
        {
            if (!TryReadStrictVec3(fields, "m_Size", out var size))
            {
                return false;
            }
            collider = new Scene3DVolumeCollider(center, rotation, Vec3.Abs(size) * scale * 0.5f, 0f);
            return true;
        }
        if (!TryReadStrictFloat(fields, "m_Radius", out float radius) || radius < 0f)
        {
            return false;
        }
        if (type == ClassIDType.SphereCollider)
        {
            collider = new Scene3DVolumeCollider(center, rotation, Vec3.Zero, radius * MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z)));
            return true;
        }
        if (type == ClassIDType.CapsuleCollider)
        {
            if (!fields.Contains("m_Direction") || fields["m_Direction"] is not int axis || axis is < 0 or > 2)
            {
                return false;
            }
            if (!TryReadStrictFloat(fields, "m_Height", out float height) || height < 0f)
            {
                return false;
            }
            radius *= MathF.Max(scale[(axis + 1) % 3], scale[(axis + 2) % 3]);
            var extents = Vec3.Zero;
            extents[axis] = MathF.Max(0f, height * scale[axis] * 0.5f - radius);
            collider = new Scene3DVolumeCollider(center, rotation, extents, radius);
            return true;
        }
        return false;
    }

    private static bool TryReadStrictBool(IDictionary fields, string key, out bool value)
    {
        value = false;
        if (!fields.Contains(key)) return false;
        switch (fields[key])
        {
            case bool b:
                value = b;
                return true;
            case byte by when by <= 1:
                value = by != 0;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadStrictFloat(IDictionary fields, string key, out float value)
    {
        value = 0f;
        if (!fields.Contains(key)) return false;
        switch (fields[key])
        {
            case float f when float.IsFinite(f):
                value = f;
                return true;
            case double d when double.IsFinite(d):
                value = (float)d;
                return true;
            case int i:
                value = i;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadStrictVec3(IDictionary fields, string key, out Vec3 value)
    {
        value = Vec3.Zero;
        if (!fields.Contains(key) || fields[key] is not IDictionary d) return false;
        if (!TryReadStrictFloat(d, "x", out float x)
            || !TryReadStrictFloat(d, "y", out float y)
            || !TryReadStrictFloat(d, "z", out float z))
        {
            return false;
        }
        value = new Vec3(x, y, z);
        return true;
    }

    private static MonoScript? ResolveScript(
        SerializedFile file,
        ObjectInfo info,
        MonoBehaviour comp,
        Dictionary<SerializedType, MonoScript?> cache,
        Dictionary<SerializedFile, FileReader>? clonedReaders)
    {
        var type = info.serializedType;
        if (type is { m_ScriptTypeIndex: >= 0 } && cache.TryGetValue(type, out var cached))
        {
            return cached;
        }
        var resolved = ResolvePPtr(file, comp.m_Script, clonedReaders);
        if (type is { m_ScriptTypeIndex: >= 0 })
        {
            cache[type] = resolved;
        }
        return resolved;
    }

    private static FileReader GetOrCloneReader(
        SerializedFile file,
        Dictionary<SerializedFile, FileReader>? clonedReaders,
        out bool ownsTempReader)
    {
        if (clonedReaders != null)
        {
            ownsTempReader = false;
            if (!clonedReaders.TryGetValue(file, out var existing))
            {
                existing = file.reader.Clone();
                clonedReaders[file] = existing;
            }
            return existing;
        }
        ownsTempReader = true;
        return file.reader.Clone();
    }

    private static T? ReadObject<T>(
        SerializedFile file,
        long pathId,
        Dictionary<SerializedFile, FileReader>? clonedReaders = null) where T : Object
    {
        if (file.ObjectsDic.TryGetValue(pathId, out var existing))
        {
            return existing as T;
        }
        if (!file.ObjectInfoDic.TryGetValue(pathId, out var info))
        {
            return null;
        }
        try
        {
            var fileReader = GetOrCloneReader(file, clonedReaders, out _);
            var reader = new ObjectReader(fileReader, file, info);
            Object? obj = (ClassIDType)info.classID switch
            {
                ClassIDType.MonoBehaviour => new MonoBehaviour(reader),
                ClassIDType.MonoScript => new MonoScript(reader),
                ClassIDType.GameObject => new GameObject(reader),
                ClassIDType.Transform => new Transform(reader),
                ClassIDType.RectTransform => new RectTransform(reader),
                _ => null
            };
            return obj as T;
        }
        catch
        {
            return null;
        }
    }

    private static T? ResolvePPtr<T>(
        SerializedFile file,
        PPtr<T> ptr,
        Dictionary<SerializedFile, FileReader>? clonedReaders = null) where T : Object
    {
        if (ptr.IsNull) return null;
        if (ptr.TryGet(out var resolved)) return resolved;
        if (ptr.m_FileID == 0) return ReadObject<T>(file, ptr.m_PathID, clonedReaders);
        if (ptr.TryGetAssetsFile(out var targetFile) && targetFile != null)
        {
            return ReadObject<T>(targetFile, ptr.m_PathID, clonedReaders);
        }
        if (ptr.m_FileID > 0 && ptr.m_FileID <= file.m_Externals.Count && file.assetsManager != null)
        {
            var ext = file.m_Externals[ptr.m_FileID - 1];
            string? extPath = file.GetStandaloneExternalPath(ext);
            if (file.assetsManager.TryFindSerializedFile(ext.fileName, extPath, out var loaded) && loaded != null)
            {
                return ReadObject<T>(loaded, ptr.m_PathID, clonedReaders);
            }
        }
        return null;
    }

    private static PPtr<T> ReadPPtr<T>(IDictionary fields, string key, SerializedFile ownerFile) where T : Object =>
        fields.Contains(key) ? ExtractPPtr<T>(fields[key], ownerFile) : new PPtr<T>(0, 0, ownerFile);

    private static PPtr<T> ExtractPPtr<T>(object? raw, SerializedFile ownerFile) where T : Object
    {
        if (raw is IDictionary dict)
        {
            int fid = ReadInt(dict, "m_FileID", 0);
            long pid = dict.Contains("m_PathID")
                ? dict["m_PathID"] switch { long l => l, int i => i, uint u => u, ulong ul => unchecked((long)ul), _ => 0L }
                : 0L;
            return new PPtr<T>(fid, pid, ownerFile);
        }
        return new PPtr<T>(0, 0, ownerFile);
    }

    private static bool ReadBool(IDictionary d, string key) =>
        d.Contains(key) && d[key] switch { bool b => b, byte by => by != 0, int i => i != 0, _ => false };

    private static float ReadFloat(IDictionary d, string key, float fallback) =>
        d.Contains(key) ? d[key] switch { float f when float.IsFinite(f) => f, double dv when double.IsFinite(dv) => (float)dv, int i => i, _ => fallback } : fallback;

    private static int ReadInt(IDictionary d, string key, int fallback) =>
        d.Contains(key) ? d[key] switch { int i => i, uint u => unchecked((int)u), short s => s, byte b => b, _ => fallback } : fallback;

    private static float? ReadOptFloatParam(IDictionary fields, string key)
    {
        if (!fields.Contains(key) || fields[key] is not IDictionary p || !ReadBool(p, "m_OverrideState")) return null;
        return p.Contains("m_Value") ? p["m_Value"] switch { float f when float.IsFinite(f) => f, double dv when double.IsFinite(dv) => (float)dv, int i => i, _ => null } : null;
    }

    private static int? ReadOptIntParam(IDictionary fields, string key)
    {
        if (!fields.Contains(key) || fields[key] is not IDictionary p || !ReadBool(p, "m_OverrideState")) return null;
        return p.Contains("m_Value") ? p["m_Value"] switch { int i => i, uint u => unchecked((int)u), byte b => b, _ => null } : null;
    }

    private static bool? ReadOptBoolParam(IDictionary fields, string key)
    {
        if (!fields.Contains(key) || fields[key] is not IDictionary p || !ReadBool(p, "m_OverrideState")) return null;
        return ReadBool(p, "m_Value");
    }

    private static Vec2? ReadOptVec2Param(IDictionary fields, string key)
    {
        if (!fields.Contains(key) || fields[key] is not IDictionary p || !ReadBool(p, "m_OverrideState")) return null;
        if (!p.Contains("m_Value") || p["m_Value"] is not IDictionary v) return null;
        return new Vec2(ReadFloat(v, "x", 0f), ReadFloat(v, "y", 0f));
    }

    private static Vec3? ReadOptColorRgbParam(IDictionary fields, string key)
    {
        if (!fields.Contains(key) || fields[key] is not IDictionary p || !ReadBool(p, "m_OverrideState")) return null;
        if (!p.Contains("m_Value") || p["m_Value"] is not IDictionary c) return null;
        return new Vec3(ReadFloat(c, "r", 0f), ReadFloat(c, "g", 0f), ReadFloat(c, "b", 0f));
    }

    private static Vec3? ReadOptColorRgbSrgbToLinearParam(IDictionary fields, string key) =>
        ReadOptColorRgbParam(fields, key) is { } srgb ? SrgbToLinear(srgb) : null;

    private static Vec4? ReadOptVec4Param(IDictionary fields, string key)
    {
        if (!fields.Contains(key) || fields[key] is not IDictionary p || !ReadBool(p, "m_OverrideState")) return null;
        if (!p.Contains("m_Value") || p["m_Value"] is not IDictionary v) return null;
        return new Vec4(ReadFloat(v, "x", 1f), ReadFloat(v, "y", 1f), ReadFloat(v, "z", 1f), ReadFloat(v, "w", 0f));
    }

    private static Vec3 ReadDirectVec3(IDictionary fields, string key, Vec3 fallback) =>
        fields.Contains(key) ? ExtractVec3(fields[key], fallback) : fallback;

    private static Vec3 ExtractVec3(object? raw, Vec3 fallback)
    {
        if (raw is IDictionary d)
        {
            if (d.Contains("r")) return new Vec3(ReadFloat(d, "r", fallback.X), ReadFloat(d, "g", fallback.Y), ReadFloat(d, "b", fallback.Z));
            return new Vec3(ReadFloat(d, "x", fallback.X), ReadFloat(d, "y", fallback.Y), ReadFloat(d, "z", fallback.Z));
        }
        return fallback;
    }

    private static Vec3 SrgbToLinear(Vec3 srgb) => new(
        D3D11ShaderPreviewRenderer.SrgbToLinearChannel(srgb.X),
        D3D11ShaderPreviewRenderer.SrgbToLinearChannel(srgb.Y),
        D3D11ShaderPreviewRenderer.SrgbToLinearChannel(srgb.Z));

    private static bool TryReadAlignedBool(ReadOnlySpan<byte> buf, ref int pos, out bool value)
    {
        value = false;
        if (pos + 4 > buf.Length) return false;
        byte b = buf[pos];
        if (b > 1) return false;
        pos += 4;
        value = b != 0;
        return true;
    }

    private static int ReadInt32LE(ReadOnlySpan<byte> buf, ref int pos)
    {
        int v = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static long ReadInt64LE(ReadOnlySpan<byte> buf, ref int pos)
    {
        long v = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(pos, 8));
        pos += 8;
        return v;
    }

    private static float ReadSingleLE(ReadOnlySpan<byte> buf, ref int pos)
    {
        float v = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static bool TryReadBinFloatParam(ReadOnlySpan<byte> buf, ref int pos, out float? value)
    {
        value = null;
        if (pos + 8 > buf.Length) return false;
        if (!TryReadAlignedBool(buf, ref pos, out bool ov)) return false;
        float val = ReadSingleLE(buf, ref pos);
        if (ov && !float.IsFinite(val)) return false;
        value = ov ? val : null;
        return true;
    }

    private static bool TryReadBinIntParam(ReadOnlySpan<byte> buf, ref int pos, out int? value)
    {
        value = null;
        if (pos + 8 > buf.Length) return false;
        if (!TryReadAlignedBool(buf, ref pos, out bool ov)) return false;
        int val = ReadInt32LE(buf, ref pos);
        value = ov ? val : null;
        return true;
    }

    private static bool TryReadBinBoolParam(ReadOnlySpan<byte> buf, ref int pos, out bool? value)
    {
        value = null;
        if (pos + 8 > buf.Length) return false;
        if (!TryReadAlignedBool(buf, ref pos, out bool ov)) return false;
        if (!TryReadAlignedBool(buf, ref pos, out bool val)) return false;
        value = ov ? val : null;
        return true;
    }

    private static bool TryReadBinVec2Param(ReadOnlySpan<byte> buf, ref int pos, out Vec2? value)
    {
        value = null;
        if (pos + 12 > buf.Length) return false;
        if (!TryReadAlignedBool(buf, ref pos, out bool ov)) return false;
        float x = ReadSingleLE(buf, ref pos);
        float y = ReadSingleLE(buf, ref pos);
        if (ov && (!float.IsFinite(x) || !float.IsFinite(y))) return false;
        value = ov ? new Vec2(x, y) : null;
        return true;
    }

    private static bool TryReadBinColorRgbParam(ReadOnlySpan<byte> buf, ref int pos, out Vec3? value)
    {
        value = null;
        if (pos + 20 > buf.Length) return false;
        if (!TryReadAlignedBool(buf, ref pos, out bool ov)) return false;
        float r = ReadSingleLE(buf, ref pos);
        float g = ReadSingleLE(buf, ref pos);
        float b = ReadSingleLE(buf, ref pos);
        _ = ReadSingleLE(buf, ref pos);
        if (ov && (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b))) return false;
        value = ov ? new Vec3(r, g, b) : null;
        return true;
    }

    private static bool TryReadBinVec4Param(ReadOnlySpan<byte> buf, ref int pos, out Vec4? value)
    {
        value = null;
        if (pos + 20 > buf.Length) return false;
        if (!TryReadAlignedBool(buf, ref pos, out bool ov)) return false;
        float x = ReadSingleLE(buf, ref pos);
        float y = ReadSingleLE(buf, ref pos);
        float z = ReadSingleLE(buf, ref pos);
        float w = ReadSingleLE(buf, ref pos);
        if (ov && (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w))) return false;
        value = ov ? new Vec4(x, y, z, w) : null;
        return true;
    }
}

// =============================================================================
// Constant Buffers & Precompiled SM 4.0 / 5.0 DXBC Shaders (D3D11 + Vulkan)
// =============================================================================

[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedDofCb
{
    public const int Slot = 0;
    public Vec4 Params0;
    public Vec4 Params1;
    public Vec4 Params2;
    public Vec4 ZBufferParams;
    public Vec4 Params4;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedMotionBlurCb
{
    public const int Slot = 0;
    public Mat4 InvViewProj;
    public Mat4 PrevViewProj;
    public Vec4 Params0;
    public Vec4 Params1;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedSplitToningCb
{
    public const int Slot = 0;
    public Vec4 ShadowsAndBalance;
    public Vec4 HighlightsAndFlag;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedFinalPostFxCb
{
    public const int Slot = 0;
    public Vec4 LensP1;
    public Vec4 LensP2;
    public Vec4 CaAndGrain0;
    public Vec4 ScreenAndSeed;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedSsrCb
{
    public const int Slot = 0;
    public Mat4 InvViewProj;
    public Mat4 ViewProj;
    public Vec4 CameraPos;
    public Vec4 ScreenSize;
    public Vec4 Params0;
    public Vec4 Params1;
    public Vec4 SkyAndDefault;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AdvancedPlanarCompositeCb
{
    public const int Slot = 0;
    public Mat4 InvViewProj;
    public Mat4 PlanarReflViewProj;
    public Vec4 OriginAndThickness;
    public Vec4 NormalAndIntensity;
    public Vec4 RightAndExtentX;
    public Vec4 ForwardAndExtentZ;
    public Vec4 CameraAndBlend;
    public Vec4 ScreenSize;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VolumetricFogCb
{
    public const int Slot = 0;
    public Mat4 InvViewProj;
    public Mat4 ShadowMatrix;
    public Vec4 CameraPosAndNear;
    public Vec4 Params0;
    public Vec4 Params1;
    public Vec4 AlbedoAndMaxDist;
    public Vec4 MainLightDirAndShadow;
    public Vec4 MainLightColorAndExposure;
    public Vec4 AmbientColor;
    public Vec4 GridDims;
    public Vec4 ScreenAndOrtho;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ApvApplyCb
{
    public const int Slot = 0;
    public Mat4 InvViewProj;
    public Vec4 VolumeMinAndStrength;
    public Vec4 VolumeInvSizeAndExposure;
    public Vec4 BaseShAr;
    public Vec4 BaseShAg;
    public Vec4 BaseShAb;
    public Vec4 CameraPos;
    public Vec4 ScreenSize;
}

internal static class AdvancedPostFxShaders
{
    internal static readonly byte[] AdvancedDofPsBytecode = Convert.FromBase64String(
        "RFhCQxp1DaPW96HdWbQmpbxJtMsBAAAAdA8AAAUAAAA0AAAAOAIAAJACAADEAgAA+A4AAFJERUb8AQAAAQAAAPwAAAAFAAAAHAAAAAAE//8AgQQA0QEA" +
        "ALwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAyAAAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEAAADUAAAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAAOAAAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAA7AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAABEb2ZMaW5DbGFtcABE" +
        "b2ZQbnRDbGFtcABEb2ZTY2VuZVRleABEb2ZEZXB0aFRleABBZHZhbmNlZERvZkNiAKur7AAAAAUAAAAUAQAAUAAAAAAAAAAAAAAAjAEAAAAAAAAQAAAA" +
        "AgAAAJgBAAAAAAAAqAEAABAAAAAQAAAAAgAAAJgBAAAAAAAAswEAACAAAAAQAAAAAgAAAJgBAAAAAAAAvgEAADAAAAAQAAAAAgAAAJgBAAAAAAAAxgEA" +
        "AEAAAAAQAAAAAgAAAJgBAAAAAAAARG9mUGFyYW1zMACrAQADAAEABAAAAAAAAAAAAERvZlBhcmFtczEARG9mUGFyYW1zMgBEb2ZaQnVmAERvZlBhcmFt" +
        "czQATWljcm9zb2Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlciAxMC4xAKurq0lTR05QAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABE" +
        "AAAAAAAAAAAAAAADAAAAAQAAAAMDAABTVl9Qb3NpdGlvbgBURVhDT09SRACrq6tPU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAAAAAAAAwAAAAAAAAAPAAAA" +
        "U1ZfVGFyZ2V0AKurU0hEUiwMAABAAAAACwMAAFkAAARGjiAAAAAAAAUAAABaAAADAGAQAAAAAABaAAADAGAQAAEAAABYGAAEAHAQAAAAAABVVQAAWBgA" +
        "BABwEAABAAAAVVUAAGIQAAMyEBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIIAAAASAAAC/IAEAAAAAAARhAQAAEAAABGfhAAAAAAAABgEAAAAAAAAUAAAAAA" +
        "AABIAAAL8gAQAAEAAABGEBAAAQAAAEZ+EAABAAAAAGAQAAEAAAABQAAAAAAAADEAAAciABAAAQAAAAFAAAC9N4Y1CgAQAAEAAAA2IAAFQgAQAAEAAAAK" +
        "ABAAAQAAAAAAAAqCABAAAQAAADqAIIBBAAAAAAAAAAEAAAAqgCAAAAAAAAEAAAAyAAAKQgAQAAEAAAAqABAAAQAAADoAEAABAAAAOoAgAAAAAAABAAAA" +
        "HQAACBIAEAACAAAAAUAAAAAAAD8qgCAAAAAAAAQAAAAyAAALEgAQAAEAAAAqgCAAAAAAAAMAAAAKABAAAQAAADqAIAAAAAAAAwAAADQAAAcSABAAAQAA" +
        "AAoAEAABAAAAAUAAAL03hjUOAAAKEgAQAAEAAAACQAAAAACAPwAAgD8AAIA/AACAPwoAEAABAAAANwAACRIAEAABAAAACgAQAAIAAAAKABAAAQAAACoA" +
        "EAABAAAANwAAChIAEAABAAAAGgAQAAEAAAAKABAAAQAAADqAIAAAAAAAAQAAAAAAAAkiABAAAQAAAAoAEAABAAAAGoAggEEAAAAAAAAAAAAAADggAAgi" +
        "ABAAAQAAABoAEAABAAAAKoAgAAAAAAAAAAAAOAAACCIAEAABAAAAGgAQAAEAAAA6gCAAAAAAAAAAAAAdAAAIQgAQAAEAAAAKgCAAAAAAAAAAAAABQAAA" +
        "AADAPzEAAAgiABAAAgAAAAqAIAAAAAAAAAAAAAFAAAAAACBANAAACEIAEAACAAAAGoAgAAAAAAAAAAAAAUAAAM3MTD0AAAAIggAQAAIAAAAKABAAAQAA" +
        "ACoAEIBBAAAAAgAAADQAAAcSABAAAwAAAAoAEAABAAAAAUAAAM3MTD0OAAAIggAQAAIAAAA6ABCAgQAAAAIAAAAKABAAAwAAADggAAiCABAAAgAAADoA" +
        "EAACAAAAKoAgAAAAAAAAAAAAOAAACIIAEAACAAAAOgAQAAIAAAA6gCAAAAAAAAAAAAAAAAAKMgAQAAMAAACGgCCAQQAAAAAAAAACAAAA1oUgAAAAAAAC" +
        "AAAANAAACjIAEAADAAAARgAQAAMAAAACQAAAF7fROBe30TgAAAAAAAAAADEAAAnCABAAAwAAAAaIIAAAAAAAAgAAAFaNIAAAAAAAAgAAAAAAAAkSABAA" +
        "BAAAAAoAEIBBAAAAAQAAABqAIAAAAAAAAgAAAA4gAAcSABAABAAAAAoAEAAEAAAACgAQAAMAAAA4AAAIEgAQAAQAAAAKABAABAAAAAqAIAAAAAAABAAA" +
        "AAAAAAkiABAABAAAAAoAEAABAAAAKoAggEEAAAAAAAAAAgAAAA4gAAciABAABAAAABoAEAAEAAAAGgAQAAMAAAA4AAAIIgAQAAQAAAAaABAABAAAABqA" +
        "IAAAAAAABAAAAAEAAAcyABAABAAAAOYKEAADAAAARgAQAAQAAAA0AAAHEgAQAAQAAAAaABAABAAAAAoAEAAEAAAANwAACYIAEAACAAAAGgAQAAIAAAA6" +
        "ABAAAgAAAAoAEAAEAAAANwAACSIAEAABAAAAKgAQAAEAAAA6ABAAAgAAABoAEAABAAAAMQAAB4IAEAACAAAAGgAQAAEAAAABQAAAAACAPh8ABAM6ABAA" +
        "AgAAADYAAAXyIBAAAAAAAEYOEAAAAAAAPgAAARUAAAEAAAAHEgAQAAEAAAAKABAAAQAAAAFAAACamRm+NAAAB4IAEAACAAAAGgAQAAEAAAABQAAAF7fR" +
        "ODYAAAVyABAABAAAAEYCEAAAAAAANgAABYIAEAAEAAAAAUAAAAAAgD82AAAFEgAQAAUAAAABQAAAAAAAADAAAAEhAAAHIgAQAAUAAAAKABAABQAAAAFA" +
        "AAAQAAAAAwAEAxoAEAAFAAAAKwAABSIAEAAFAAAACgAQAAUAAAAAAAAHQgAQAAUAAAAaABAABQAAAAFAAAAAAAA/OAAACmIAEAAFAAAAVgYQAAUAAAAC" +
        "QAAAAAAAAP+YGUAAAIA9AAAAAEsAAAVCABAABQAAACoAEAAFAAAATQAABxIAEAAGAAAAEgAQAAcAAAAaABAABQAAADgAAAciABAABQAAABoAEAABAAAA" +
        "KgAQAAUAAAA2AAAFIgAQAAcAAAAKABAABgAAADgAAAfCABAABQAAAFYFEAAFAAAABgQQAAcAAAAyIAAKwgAQAAUAAACmDhAABQAAAAaEIAAAAAAAAQAA" +
        "AAYUEAABAAAASAAAC/IAEAAGAAAA5goQAAUAAABGfhAAAQAAAABgEAABAAAAAUAAAAAAAAAxAAAHIgAQAAYAAAABQAAAvTeGNQoAEAAGAAAANiAABUIA" +
        "EAAGAAAACgAQAAYAAAAyAAAKQgAQAAYAAAAqABAABgAAADoAEAABAAAAOoAgAAAAAAABAAAAMgAACxIAEAAGAAAAKoAgAAAAAAADAAAACgAQAAYAAAA6" +
        "gCAAAAAAAAMAAAA0AAAHEgAQAAYAAAAKABAABgAAAAFAAAC9N4Y1DgAAChIAEAAGAAAAAkAAAAAAgD8AAIA/AACAPwAAgD8KABAABgAAADcAAAkSABAA" +
        "BgAAAAoAEAACAAAACgAQAAYAAAAqABAABgAAADcAAAoSABAABgAAABoAEAAGAAAACgAQAAYAAAA6gCAAAAAAAAEAAAAAAAAJIgAQAAYAAAAKABAABgAA" +
        "ABqAIIBBAAAAAAAAAAAAAAA4IAAIIgAQAAYAAAAaABAABgAAACqAIAAAAAAAAAAAAAAAAAhCABAABgAAACoAEIBBAAAAAgAAAAoAEAAGAAAANAAAB4IA" +
        "EAAGAAAACgAQAAYAAAABQAAAzcxMPQ4AAAhCABAABgAAACoAEICBAAAABgAAADoAEAAGAAAAOCAACEIAEAAGAAAAKgAQAAYAAAAqgCAAAAAAAAAAAAA4" +
        "AAAIYgAQAAYAAABWBhAABgAAAPaPIAAAAAAAAAAAAAAAAAmCABAABgAAAAoAEIBBAAAABgAAABqAIAAAAAAAAgAAAA4gAAeCABAABgAAADoAEAAGAAAA" +
        "CgAQAAMAAAA4AAAIggAQAAYAAAA6ABAABgAAAAqAIAAAAAAABAAAAAEAAAeCABAABgAAACoAEAADAAAAOgAQAAYAAAAAAAAJEgAQAAcAAAAKABAABgAA" +
        "ACqAIIBBAAAAAAAAAAIAAAAOIAAHEgAQAAcAAAAKABAABwAAABoAEAADAAAAOAAACBIAEAAHAAAACgAQAAcAAAAagCAAAAAAAAQAAAABAAAHEgAQAAcA" +
        "AAA6ABAAAwAAAAoAEAAHAAAANAAAB4IAEAAGAAAAOgAQAAYAAAAKABAABwAAADcAAAlCABAABgAAABoAEAACAAAAKgAQAAYAAAA6ABAABgAAADcAAAki" +
        "ABAABgAAACoAEAABAAAAKgAQAAYAAAAaABAABgAAAB0AAAcSABAABgAAAAoAEAAGAAAACgAQAAEAAAAOIAAHQgAQAAYAAAAaABAABgAAADoAEAACAAAA" +
        "NwAACRIAEAAGAAAACgAQAAYAAAABQAAAAACAPyoAEAAGAAAAMgAACiIAEAAFAAAAGgAQgEEAAAAFAAAAAUAAAAAAAD8aABAABgAAAAAgAAciABAABQAA" +
        "ABoAEAAFAAAAAUAAAAAAgD84AAAHIgAQAAUAAAAaABAABQAAAAoAEAAGAAAANAAAByIAEAAFAAAAGgAQAAUAAAABQAAAzcxMPUgAAAvyABAABgAAAOYK" +
        "EAAFAAAARn4QAAAAAAAAYBAAAAAAAAFAAAAAAAAAMgAACXIAEAAEAAAARgIQAAYAAABWBRAABQAAAEYCEAAEAAAAAAAAB4IAEAAEAAAAOgAQAAQAAAAa" +
        "ABAABQAAAB4AAAcSABAABQAAAAoAEAAFAAAAAUAAAAEAAAAWAAABDgAAB3IgEAAAAAAARgIQAAQAAAD2DxAABAAAADYAAAWCIBAAAAAAADoAEAAAAAAA" +
        "PgAAAVNUQVR0AAAAZAAAAAgAAAAAAAAAAgAAAEEAAAACAAAAAwAAAAIAAAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAA" +
        "AAgAAAAJAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    internal static readonly byte[] AdvancedMotionBlurPsBytecode = Convert.FromBase64String(
        "RFhCQwcfhpmH+NEMgMo0KHKeUTEBAAAAaAoAAAUAAAA0AAAANAIAAIwCAADAAgAA7AkAAFJERUb4AQAAAQAAAAABAAAFAAAAHAAAAAAE//8AgQQAzgEA" +
        "ALwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAxwAAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEAAADSAAAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAAN0AAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAA6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAABNYkxpbkNsYW1wAE1i" +
        "UG50Q2xhbXAATWJTY2VuZVRleABNYkRlcHRoVGV4AEFkdmFuY2VkTW90aW9uQmx1ckNiAKurq+gAAAAEAAAAGAEAAKAAAAAAAAAAAAAAAHgBAAAAAAAA" +
        "QAAAAAIAAACIAQAAAAAAAJgBAABAAAAAQAAAAAIAAACIAQAAAAAAAKcBAACAAAAAEAAAAAIAAAC0AQAAAAAAAMQBAACQAAAAEAAAAAIAAAC0AQAAAAAA" +
        "AE1iSW52Vmlld1Byb2oAq6sCAAMABAAEAAAAAAAAAAAATWJQcmV2Vmlld1Byb2oATWJQYXJhbXMwAKurqwEAAwABAAQAAAAAAAAAAABNYlBhcmFtczEA" +
        "TWljcm9zb2Z0IChSKSBITFNMIFNoYWRlciBDb21waWxlciAxMC4xAKurSVNHTlAAAAACAAAACAAAADgAAAAAAAAAAQAAAAMAAAAAAAAADwAAAEQAAAAA" +
        "AAAAAAAAAAMAAAABAAAAAwMAAFNWX1Bvc2l0aW9uAFRFWENPT1JEAKurq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAAAAAADAAAAAAAAAA8AAABTVl9U" +
        "YXJnZXQAq6tTSERSJAcAAEAAAADJAQAAWQAABEaOIAAAAAAACgAAAFoAAAMAYBAAAAAAAFoAAAMAYBAAAQAAAFgYAAQAcBAAAAAAAFVVAABYGAAEAHAQ" +
        "AAEAAABVVQAAYhAAAzIQEAABAAAAZQAAA/IgEAAAAAAAaAAAAgQAAABIAAAL8gAQAAAAAABGEBAAAQAAAEZ+EAAAAAAAAGAQAAAAAAABQAAAAAAAAEgA" +
        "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");

    internal static readonly byte[] AdvancedSplitToningPsBytecode = Convert.FromBase64String(
        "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" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

    internal static readonly byte[] AdvancedFinalPostFxPsBytecode = Convert.FromBase64String(
        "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");

    internal static readonly byte[] AdvancedSsrPsBytecode = Convert.FromBase64String(
        "RFhCQ0ie4bbhrYJHCfvXd6kdXjABAAAAeDcAAAUAAAA0AAAAzAIAACQDAABYAwAA/DYAAFJERUaQAgAAAQAAACgBAAAGAAAAHAAAAAAE//8AgQQAZQIA" +
        "ANwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAA6AAAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEAAAD0AAAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAAAABAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAADAEAAAIAAAAFAAAABAAAAP////8CAAAAAQAAAA0AAAAZAQAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAABAAAAAQAAAFNzckxpbkNsYW1wAFNzclBudENsYW1wAFNzclNjZW5lVGV4AFNzckRlcHRoVGV4AFNzck5vcm1hbFRleABBZHZhbmNl" +
        "ZFNzckNiAKsZAQAABwAAAEABAADQAAAAAAAAAAAAAADoAQAAAAAAAEAAAAACAAAA+AEAAAAAAAAIAgAAQAAAAEAAAAACAAAA+AEAAAAAAAAUAgAAgAAA" +
        "ABAAAAACAAAAJAIAAAAAAAA0AgAAkAAAABAAAAACAAAAJAIAAAAAAABCAgAAoAAAABAAAAACAAAAJAIAAAAAAABNAgAAsAAAABAAAAACAAAAJAIAAAAA" +
        "AABYAgAAwAAAABAAAAACAAAAJAIAAAAAAABTc3JJbnZWaWV3UHJvagCrAgADAAQABAAAAAAAAAAAAFNzclZpZXdQcm9qAFNzckNhbWVyYVBvcwCrq6sB" +
        "AAMAAQAEAAAAAAAAAAAAU3NyU2NyZWVuU2l6ZQBTc3JQYXJhbXMwAFNzclBhcmFtczEAU3NyU2t5QW5kRGVmAE1pY3Jvc29mdCAoUikgSExTTCBTaGFk" +
        "ZXIgQ29tcGlsZXIgMTAuMQCrq6tJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAAAAAAAAAPAAAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1Zf" +
        "UG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAAAAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRFKcMwAAQAAAAOcM" +
        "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" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAA==");

    internal static readonly byte[] AdvancedPlanarReflectionCompositePsBytecode = Convert.FromBase64String(
        "RFhCQ7h3H+gznQ5OQqf3mk3IMkABAAAAXBoAAAUAAAA0AAAANAMAAIwDAADAAwAA4BkAAFJERUb4AgAAAQAAAEABAAAGAAAAHAAAAAAE//8AgQQAzgIA" +
        "ANwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAA6wAAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEAAAD6AAAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAAAkBAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAAGAEAAAIAAAAFAAAABAAAAP////8CAAAAAQAAAA0AAAAmAQAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAABAAAAAQAAAFBsYW5hckxpbkNsYW1wAFBsYW5hclBudENsYW1wAFBsYW5hclNjZW5lVGV4AFBsYW5hckRlcHRoVGV4AFBsYW5hclJl" +
        "ZmxUZXgAQWR2YW5jZWRQbGFuYXJDb21wb3NpdGVDYgAmAQAACAAAAFgBAADgAAAAAAAAAAAAAAAYAgAAAAAAAEAAAAACAAAALAIAAAAAAAA8AgAAQAAA" +
        "AEAAAAACAAAALAIAAAAAAABPAgAAgAAAABAAAAACAAAAZAIAAAAAAAB0AgAAkAAAABAAAAACAAAAZAIAAAAAAACHAgAAoAAAABAAAAACAAAAZAIAAAAA" +
        "AACaAgAAsAAAABAAAAACAAAAZAIAAAAAAACrAgAAwAAAABAAAAACAAAAZAIAAAAAAAC9AgAA0AAAABAAAAACAAAAZAIAAAAAAABQbGFuYXJJbnZWaWV3" +
        "UHJvagCrqwIAAwAEAAQAAAAAAAAAAABQbGFuYXJSZWZsVmlld1Byb2oAUGxhbmFyT3JpZ2luQW5kVGhpY2sAAQADAAEABAAAAAAAAAAAAFBsYW5hck5v" +
        "cm1hbEFuZEludABQbGFuYXJSaWdodEFuZEV4dFgAUGxhbmFyRndkQW5kRXh0WgBQbGFuYXJDYW1BbmRCbGVuZABQbGFuYXJTY3JlZW5TaXplAE1pY3Jv" +
        "c29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQCrq0lTR05QAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAADAAAAAAAAAA8AAABEAAAAAAAAAAAA" +
        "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");

    internal static readonly byte[] VolumetricFogInjectCsBytecode = Convert.FromBase64String(
        "RFhCQ/GUixXYvIZr9QOSVwA5B9cBAAAAeBUAAAUAAAA0AAAAMAQAAEAEAABQBAAA3BQAAFJERUb0AwAAAQAAAPAAAAAEAAAAPAAAAAAFU0MAgQQAyQMA" +
        "AFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAAvAAAAAMAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAADHAAAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAANMAAAAEAAAABQAAAAgAAAD/////AAAAAAEAAAANAAAA3wAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAABWZkxpbkNsYW1wAFZm" +
        "U2hhZG93VGV4AFZmRnJveGVsVWF2AFZvbHVtZXRyaWNGb2dDYgCr3wAAAAsAAAAIAQAAEAEAAAAAAAAAAAAAwAIAAAAAAABAAAAAAgAAANgCAAAAAAAA" +
        "/////wAAAAD/////AAAAAPwCAABAAAAAQAAAAAIAAADYAgAAAAAAAP////8AAAAA/////wAAAAALAwAAgAAAABAAAAACAAAAKAMAAAAAAAD/////AAAA" +
        "AP////8AAAAATAMAAJAAAAAQAAAAAgAAACgDAAAAAAAA/////wAAAAD/////AAAAAFYDAACgAAAAEAAAAAIAAAAoAwAAAAAAAP////8AAAAA/////wAA" +
        "AABgAwAAsAAAABAAAAACAAAAKAMAAAAAAAD/////AAAAAP////8AAAAAcwMAAMAAAAAQAAAAAgAAACgDAAAAAAAA/////wAAAAD/////AAAAAIcDAADQ" +
        "AAAAEAAAAAIAAAAoAwAAAAAAAP////8AAAAA/////wAAAACeAwAA4AAAABAAAAACAAAAKAMAAAAAAAD/////AAAAAP////8AAAAArQMAAPAAAAAQAAAA" +
        "AgAAACgDAAAAAAAA/////wAAAAD/////AAAAALgDAAAAAQAAEAAAAAIAAAAoAwAAAAAAAP////8AAAAA/////wAAAABWZkludlZpZXdQcm9qAGZsb2F0" +
        "NHg0AKsCAAMABAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAM4CAABWZlNoYWRvd01hdHJpeABWZkNhbWVyYVBvc0FuZE5lYXIAZmxvYXQ0AKurqwEA" +
        "AwABAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHgMAAFZmUGFyYW1zMABWZlBhcmFtczEAVmZBbGJlZG9BbmRNYXhEaXN0AFZmTWFpbkxpZ2h0RGly" +
        "QW5kU2gAVmZNYWluTGlnaHRDb2xvckFuZEV4cABWZkFtYmllbnRDb2xvcgBWZkdyaWREaW1zAFZmU2NyZWVuQW5kT3J0aG8ATWljcm9zb2Z0IChSKSBI" +
        "TFNMIFNoYWRlciBDb21waWxlciAxMC4xAKurq0lTR04IAAAAAAAAAAgAAABPU0dOCAAAAAAAAAAIAAAAU0hFWIQQAABQAAUAIQQAAGoIAAFZAAAERo4g" +
        "AAAAAAARAAAAWgAAAwBgEAAAAAAAWBgABABwEAAAAAAAVVUAAJwoAAQA4BEAAAAAAFVVAABfAAACMgACAGgAAAILAAAAmwAABAgAAAAIAAAAAQAAABwA" +
        "AAYyABAAAAAAAEaAIAAAAAAADwAAAFAAAAYyABAAAAAAAEYAAgBGABAAAAAAADwAAAcSABAAAAAAABoAEAAAAAAACgAQAAAAAAAfAAQDCgAQAAAAAAA+" +
        "AAABFQAAARwAAAYSABAAAAAAACqAIAAAAAAADwAAAFYAAARiABAAAAAAAAYBAgAAAAAKYgAQAAAAAABWBhAAAAAAAAJAAAAAAAAAAAAAPwAAAD8AAAAA" +
        "DgAACGIAEAAAAAAAVgYQAAAAAAAGgSAAAAAAAA8AAAAyAAAJIgAQAAAAAAAaABAAAAAAAAFAAAAAAABAAUAAAAAAgL8yAAAKQgAQAAAAAAAqABCAQQAA" +
        "AAAAAAABQAAAAAAAQAFAAAAAAIA/OAAACPIAEAABAAAApgoQAAAAAABGjiAAAAAAAAEAAAAyAAAK8gAQAAEAAABWBRAAAAAAAEaOIAAAAAAAAAAAAEYO" +
        "EAABAAAAAAAACPIAEAACAAAARg4QAAEAAABGjiAAAAAAAAIAAAAAAAAI8gAQAAIAAABGDhAAAgAAAEaOIAAAAAAAAwAAADEAAAgiABAAAAAAAAFAAAC9" +
        "N4Y1OgAQgIEAAAACAAAADgAACkIAEAAAAAAAAkAAAAAAgD8AAIA/AACAPwAAgD86ABAAAgAAADcAAAkiABAAAAAAABoAEAAAAAAAKgAQAAAAAAABQAAA" +
        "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" +
        "AAAAAAAAAAAAAAABAAAA");

    internal static readonly byte[] VolumetricFogApplyPsBytecode = Convert.FromBase64String(
        "RFhCQ05BdFM5OZiCFjdAet/Xdq4BAAAA+BAAAAUAAAA0AAAAiAMAAOADAAAUBAAAfBAAAFJERUZMAwAAAQAAADABAAAGAAAAHAAAAAAE//8AgQQAIQMA" +
        "ANwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAA5wAAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEAAADyAAAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAAAIBAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAAEgEAAAIAAAAFAAAACAAAAP////8CAAAAAQAAAA0AAAAeAQAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAABAAAAAQAAAFZmQXBwbHlMaW4AVmZBcHBseVBudABWZkFwcGx5U2NlbmVUZXgAVmZBcHBseURlcHRoVGV4AFZmRnJveGVsU3J2AFZv" +
        "bHVtZXRyaWNGb2dDYgCrqx4BAAALAAAASAEAABABAAAAAAAAAAAAAFACAAAAAAAAQAAAAAIAAABgAgAAAAAAAHACAABAAAAAQAAAAAAAAABgAgAAAAAA" +
        "AH8CAACAAAAAEAAAAAIAAACUAgAAAAAAAKQCAACQAAAAEAAAAAIAAACUAgAAAAAAAK4CAACgAAAAEAAAAAIAAACUAgAAAAAAALgCAACwAAAAEAAAAAIA" +
        "AACUAgAAAAAAAMsCAADAAAAAEAAAAAAAAACUAgAAAAAAAN8CAADQAAAAEAAAAAAAAACUAgAAAAAAAPYCAADgAAAAEAAAAAAAAACUAgAAAAAAAAUDAADw" +
        "AAAAEAAAAAAAAACUAgAAAAAAABADAAAAAQAAEAAAAAAAAACUAgAAAAAAAFZmSW52Vmlld1Byb2oAq6sCAAMABAAEAAAAAAAAAAAAVmZTaGFkb3dNYXRy" +
        "aXgAVmZDYW1lcmFQb3NBbmROZWFyAKurAQADAAEABAAAAAAAAAAAAFZmUGFyYW1zMABWZlBhcmFtczEAVmZBbGJlZG9BbmRNYXhEaXN0AFZmTWFpbkxp" +
        "Z2h0RGlyQW5kU2gAVmZNYWluTGlnaHRDb2xvckFuZEV4cABWZkFtYmllbnRDb2xvcgBWZkdyaWREaW1zAFZmU2NyZWVuQW5kT3J0aG8ATWljcm9zb2Z0" +
        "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" +
        "EAABAAAAKgAQAAEAAAAKABAAAQAAABoAEAABAAAAMQAABxIAEAABAAAACgAQAAEAAAAKABAAAAAAADcAAAliABAAAgAAAAYAEAABAAAABgIQAAIAAABW" +
        "BBAAAgAAAAAAAAcSABAAAQAAACoAEAACAAAAGgAQAAIAAAA4AAAHEgAQAAIAAAAKABAAAQAAAAFAAAAAAAA/MgAACRIAEAABAAAACgAQAAIAAAA6ABAA" +
        "AAAAACoAEAAAAAAAOAAAByIAEAABAAAAGgAQAAAAAAAKABAAAgAAABkAAAUiABAAAQAAABoAEAABAAAAMgAAChIAEAABAAAAKgAQgEEAAAAAAAAAGgAQ" +
        "AAEAAAAKABAAAQAAADgAAAciABAAAQAAACoAEAAAAAAAGgAQAAEAAAAyAAAJEgAQAAEAAAAqABAAAQAAAAoAEAABAAAAGgAQAAEAAAAxAAAHEgAQAAEA" +
        "AAAKABAAAQAAAAoAEAAAAAAANwAACWIAEAACAAAABgAQAAEAAAAGAhAAAgAAAFYEEAACAAAAAAAABxIAEAABAAAAKgAQAAIAAAAaABAAAgAAADgAAAcS" +
        "ABAAAgAAAAoAEAABAAAAAUAAAAAAAD8yAAAJEgAQAAEAAAAKABAAAgAAADoAEAAAAAAAKgAQAAAAAAA4AAAHIgAQAAEAAAAaABAAAAAAAAoAEAACAAAA" +
        "GQAABSIAEAABAAAAGgAQAAEAAAAyAAAKEgAQAAEAAAAqABCAQQAAAAAAAAAaABAAAQAAAAoAEAABAAAAOAAAByIAEAABAAAAKgAQAAAAAAAaABAAAQAA" +
        "ADIAAAkSABAAAQAAACoAEAABAAAACgAQAAEAAAAaABAAAQAAADEAAAcSABAAAQAAAAoAEAABAAAACgAQAAAAAAA3AAAJYgAQAAIAAAAGABAAAQAAAAYC" +
        "EAACAAAAVgQQAAIAAAAAAAAHEgAQAAEAAAAqABAAAgAAABoAEAACAAAAOAAABxIAEAACAAAACgAQAAEAAAABQAAAAAAAPzIAAAkSABAAAQAAAAoAEAAC" +
        "AAAAOgAQAAAAAAAqABAAAAAAADgAAAciABAAAQAAABoAEAAAAAAACgAQAAIAAAAZAAAFIgAQAAEAAAAaABAAAQAAADIAAAoSABAAAQAAACoAEIBBAAAA" +
        "AAAAABoAEAABAAAACgAQAAEAAAA4AAAHIgAQAAEAAAAqABAAAAAAABoAEAABAAAAMgAACRIAEAABAAAAKgAQAAEAAAAKABAAAQAAABoAEAABAAAAMQAA" +
        "BxIAEAABAAAACgAQAAEAAAAKABAAAAAAADcAAAliABAAAgAAAAYAEAABAAAABgIQAAIAAABWBBAAAgAAAAAAAAcSABAAAQAAACoAEAACAAAAGgAQAAIA" +
        "AAA4AAAHEgAQAAIAAAAKABAAAQAAAAFAAAAAAAA/MgAACYIAEAAAAAAACgAQAAIAAAA6ABAAAAAAACoAEAAAAAAAOAAAByIAEAAAAAAAGgAQAAAAAAAK" +
        "ABAAAgAAABkAAAUiABAAAAAAABoAEAAAAAAAMgAACoIAEAAAAAAAKgAQgEEAAAAAAAAAGgAQAAAAAAA6ABAAAAAAADgAAAciABAAAAAAABoAEAAAAAAA" +
        "KgAQAAAAAAAyAAAJIgAQAAAAAAAqABAAAQAAADoAEAAAAAAAGgAQAAAAAAAxAAAHEgAQAAAAAAAaABAAAAAAAAoAEAAAAAAANwAACTIAEAAAAAAABgAQ" +
        "AAAAAACGABAAAgAAABYFEAACAAAAAAAABxIAEAAAAAAAGgAQAAAAAAAKABAAAAAAADgAAAdCABAAAAAAAAoAEAAAAAAAAUAAAAAAAD82AAAFMgAQAAAA" +
        "AABGEBAAAQAAAEgAAAvyABAAAAAAAEYCEAAAAAAANnkQAAIAAAAAYBAAAAAAAAFAAAAAAAAANiAABRIAEAAAAAAACgAQAAAAAAA0AAAK4gAQAAAAAABW" +
        "DhAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAASAAAC/IAEAABAAAARhAQAAEAAABGfhAAAAAAAABgEAAAAAAAAUAAAAAAAAAyAAAJciAQAAAAAABGAhAA" +
        "AQAAAAYAEAAAAAAAlgcQAAAAAAA2AAAFgiAQAAAAAAA6ABAAAQAAAD4AAAFTVEFUdAAAAGEAAAADAAAAAAAAAAIAAABRAAAAAAAAAAAAAAABAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAMAAAAAAAAAAAAAAAAAAAAEAAAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

    internal static readonly byte[] VolumetricFogRaymarchPsBytecode = Convert.FromBase64String(
        "RFhCQ9ePZ0ZabyYU/s5OcrRANdoBAAAAkBAAAAUAAAA0AAAAXAMAALQDAADoAwAAFBAAAFJERUYgAwAAAQAAAAQBAAAFAAAAHAAAAAAE//8AgQQA9QIA" +
        "ALwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAxwAAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEAAADSAAAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAAOIAAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAA8gAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAABWZkFwcGx5TGluAFZm" +
        "QXBwbHlQbnQAVmZBcHBseVNjZW5lVGV4AFZmQXBwbHlEZXB0aFRleABWb2x1bWV0cmljRm9nQ2IAq6vyAAAACwAAABwBAAAQAQAAAAAAAAAAAAAkAgAA" +
        "AAAAAEAAAAACAAAANAIAAAAAAABEAgAAQAAAAEAAAAAAAAAANAIAAAAAAABTAgAAgAAAABAAAAACAAAAaAIAAAAAAAB4AgAAkAAAABAAAAACAAAAaAIA" +
        "AAAAAACCAgAAoAAAABAAAAACAAAAaAIAAAAAAACMAgAAsAAAABAAAAACAAAAaAIAAAAAAACfAgAAwAAAABAAAAACAAAAaAIAAAAAAACzAgAA0AAAABAA" +
        "AAACAAAAaAIAAAAAAADKAgAA4AAAABAAAAACAAAAaAIAAAAAAADZAgAA8AAAABAAAAAAAAAAaAIAAAAAAADkAgAAAAEAABAAAAACAAAAaAIAAAAAAABW" +
        "ZkludlZpZXdQcm9qAKurAgADAAQABAAAAAAAAAAAAFZmU2hhZG93TWF0cml4AFZmQ2FtZXJhUG9zQW5kTmVhcgCrqwEAAwABAAQAAAAAAAAAAABWZlBh" +
        "cmFtczAAVmZQYXJhbXMxAFZmQWxiZWRvQW5kTWF4RGlzdABWZk1haW5MaWdodERpckFuZFNoAFZmTWFpbkxpZ2h0Q29sb3JBbmRFeHAAVmZBbWJpZW50" +
        "Q29sb3IAVmZHcmlkRGltcwBWZlNjcmVlbkFuZE9ydGhvAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQCrq6tJU0dOUAAAAAIA" +
        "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");

    internal static readonly byte[] AdaptiveProbeVolumeApplyPsBytecode = Convert.FromBase64String(
        "RFhCQ+w+fLS1iahCU5ilNTooKigBAAAA6BYAAAUAAAA0AAAAbAMAAMQDAAD4AwAAbBYAAFJERUYwAwAAAQAAAJwBAAAJAAAAHAAAAAAE//8AgQQACAMA" +
        "ADwBAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAASAEAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEAAABUAQAAAgAAAAUAAAAEAAAA/////wAA" +
        "AAABAAAADQAAAGABAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAAbAEAAAIAAAAFAAAACAAAAP////8CAAAAAQAAAA0AAAB0AQAAAgAAAAUAAAAI" +
        "AAAA/////wMAAAABAAAADQAAAH0BAAACAAAABQAAAAgAAAD/////BAAAAAEAAAANAAAAhgEAAAIAAAAFAAAACAAAAP////8FAAAAAQAAAA0AAACPAQAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAQAAAEFwdkxpbkNsYW1wAEFwdlBudENsYW1wAEFwdlNjZW5lVGV4AEFwdkRlcHRoVGV4AEFwdlNoTDAAQXB2" +
        "U2hMMVgAQXB2U2hMMVkAQXB2U2hMMVoAQXB2QXBwbHlDYgCrq48BAAAIAAAAtAEAALAAAAAAAAAAAAAAAHQCAAAAAAAAQAAAAAIAAACEAgAAAAAAAJQC" +
        "AABAAAAAEAAAAAIAAACoAgAAAAAAALgCAABQAAAAEAAAAAIAAACoAgAAAAAAAMkCAABgAAAAEAAAAAIAAACoAgAAAAAAANUCAABwAAAAEAAAAAIAAACo" +
        "AgAAAAAAAOECAACAAAAAEAAAAAIAAACoAgAAAAAAAO0CAACQAAAAEAAAAAIAAACoAgAAAAAAAPoCAACgAAAAEAAAAAIAAACoAgAAAAAAAEFwdkludlZp" +
        "ZXdQcm9qAKsCAAMABAAEAAAAAAAAAAAAQXB2Vm9sdW1lTWluQW5kU3RyAKsBAAMAAQAEAAAAAAAAAAAAQXB2Vm9sdW1lSW52U2l6ZQBBcHZCYXNlU2hB" +
        "cgBBcHZCYXNlU2hBZwBBcHZCYXNlU2hBYgBBcHZDYW1lcmFQb3MAQXB2U2NyZWVuU2l6ZQBNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVy" +
        "IDEwLjEASVNHTlAAAAACAAAACAAAADgAAAAAAAAAAQAAAAMAAAAAAAAADwAAAEQAAAAAAAAAAAAAAAMAAAABAAAAAwMAAFNWX1Bvc2l0aW9uAFRFWENP" +
        "T1JEAKurq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAAAAAADAAAAAAAAAA8AAABTVl9UYXJnZXQAq6tTSERSbBIAAEAAAACbBAAAWQAABEaOIAAAAAAA" +
        "CwAAAFoAAAMAYBAAAAAAAFoAAAMAYBAAAQAAAFgYAAQAcBAAAAAAAFVVAABYGAAEAHAQAAEAAABVVQAAWCgABABwEAACAAAAVVUAAFgoAAQAcBAAAwAA" +
        "AFVVAABYKAAEAHAQAAQAAABVVQAAWCgABABwEAAFAAAAVVUAAGIQAAMyEBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIOAAAASAAAC/IAEAAAAAAARhAQAAEA" +
        "AABGfhAAAAAAAABgEAAAAAAAAUAAAAAAAABIAAAL8gAQAAEAAABGEBAAAQAAAEZ+EAABAAAAAGAQAAEAAAABQAAAAAAAAB0AAAciABAAAQAAAAFAAAC9" +
        "N4Y1CgAQAAEAAAAfAAQDGgAQAAEAAAA2AAAF8iAQAAAAAABGDhAAAAAAAD4AAAEVAAABMgAACSIAEAABAAAAChAQAAEAAAABQAAAAAAAQAFAAAAAAIC/" +
        "MgAACkIAEAABAAAAGhAQgEEAAAABAAAAAUAAAAAAAEABQAAAAACAPzgAAAjyABAAAgAAAKYKEAABAAAARo4gAAAAAAABAAAAMgAACvIAEAACAAAAVgUQ" +
        "AAEAAABGjiAAAAAAAAAAAABGDhAAAgAAADIAAAryABAAAgAAAAYAEAABAAAARo4gAAAAAAACAAAARg4QAAIAAAAAAAAI8gAQAAIAAABGDhAAAgAAAEaO" +
        "IAAAAAAAAwAAADEAAAgiABAAAQAAAAFAAAC9N4Y1OgAQgIEAAAACAAAADgAACkIAEAABAAAAAkAAAAAAgD8AAIA/AACAPwAAgD86ABAAAgAAADcAAAki" +
        "ABAAAQAAABoAEAABAAAAKgAQAAEAAAABQAAAAACAPzgAAAdyABAAAwAAAFYFEAABAAAAlgQQAAIAAAAyAAALcgAQAAQAAABGAhAAAgAAAFYFEAABAAAA" +
        "RoIggEEAAAAAAAAABAAAADgAAAhyABAABQAAAEYCEAAEAAAARoIgAAAAAAAFAAAAMQAACnIAEAAGAAAARgIQAAUAAAACQAAAAAAAAAAAAAAAAAAAAAAA" +
        "ADEAAApyABAABwAAAAJAAAAAAIA/AACAPwAAgD8AAAAARgIQAAUAAAA8AAAHQgAQAAEAAAAKABAABgAAAAoAEAAHAAAAPAAAB0IAEAABAAAAGgAQAAYA" +
        "AAAqABAAAQAAADwAAAdCABAAAQAAABoAEAAHAAAAKgAQAAEAAAA8AAAHQgAQAAEAAAAqABAABgAAACoAEAABAAAAPAAAB0IAEAABAAAAKgAQAAcAAAAq" +
        "ABAAAQAAAB8ABAMqABAAAQAAADYAAAXyIBAAAAAAAEYOEAAAAAAAPgAAARUAAAE2AAAHEgAQAAYAAAAqgCCAQQAAAAAAAAAKAAAANgAACKIAEAAGAAAA" +
        "AkAAAAAAAAAAAAAAAAAAAAAAAAAAIAAHwgAQAAEAAAAGBBAABgAAAAYUEAABAAAASAAAC/IAEAAHAAAA5goQAAEAAABGfhAAAQAAAABgEAABAAAAAUAA" +
        "AAAAAAA2AAAGQgAQAAYAAAAqgCAAAAAAAAoAAAAAIAAHMgAQAAYAAADmChAABgAAAEYQEAABAAAASAAAC/IAEAAIAAAARgAQAAYAAABGfhAAAQAAAABg" +
        "EAABAAAAAUAAAAAAAAA2AAAIUgAQAAkAAAACQAAAAAAAAAAAAAAAAAAAAAAAADYAAAciABAACQAAADqAIIBBAAAAAAAAAAoAAAAAIAAHwgAQAAYAAAAG" +
        "BBAACQAAAAYUEAABAAAASAAAC/IAEAAKAAAA5goQAAYAAABGfhAAAQAAAABgEAABAAAAAUAAAAAAAAA2AAAGggAQAAkAAAA6gCAAAAAAAAoAAAAAIAAH" +
        "YgAQAAcAAACmCxAACQAAAAYREAABAAAASAAAC/IAEAAJAAAAlgUQAAcAAABGfhAAAQAAAABgEAABAAAAAUAAAAAAAAA0AAAHggAQAAIAAAAKABAABwAA" +
        "AAFAAAC9N4Y1MgAACUIAEAABAAAAKgAQAAEAAAABQAAAAAAAQAFAAAAAAIC/MgAACoIAEAABAAAAOgAQgEEAAAABAAAAAUAAAAAAAEABQAAAAACAPzgA" +
        "AAjyABAACwAAAPYPEAABAAAARo4gAAAAAAABAAAAMgAACvIAEAALAAAApgoQAAEAAABGjiAAAAAAAAAAAABGDhAACwAAADIAAAryABAACwAAAPYPEAAC" +
        "AAAARo4gAAAAAAACAAAARg4QAAsAAAAAAAAI8gAQAAsAAABGDhAACwAAAEaOIAAAAAAAAwAAADEAAAhCABAAAQAAAAFAAAC9N4Y1OgAQgIEAAAALAAAA" +
        "DgAACoIAEAABAAAAAkAAAAAAgD8AAIA/AACAPwAAgD86ABAACwAAADcAAAlCABAAAQAAACoAEAABAAAAOgAQAAEAAAABQAAAAACAPzQAAAeCABAAAQAA" +
        "AAoAEAAIAAAAAUAAAL03hjUyAAAJggAQAAIAAAAKABAABgAAAAFAAAAAAABAAUAAAAAAgL8yAAAKggAQAAMAAAAaABCAQQAAAAYAAAABQAAAAAAAQAFA" +
        "AAAAAIA/OAAACPIAEAAMAAAA9g8QAAMAAABGjiAAAAAAAAEAAAAyAAAK8gAQAAwAAAD2DxAAAgAAAEaOIAAAAAAAAAAAAEYOEAAMAAAAMgAACvIAEAAM" +
        "AAAA9g8QAAEAAABGjiAAAAAAAAIAAABGDhAADAAAAAAAAAjyABAADAAAAEYOEAAMAAAARo4gAAAAAAADAAAAMQAACIIAEAABAAAAAUAAAL03hjU6ABCA" +
        "gQAAAAwAAAAOAAAKggAQAAIAAAACQAAAAACAPwAAgD8AAIA/AACAPzoAEAAMAAAANwAACYIAEAABAAAAOgAQAAEAAAA6ABAAAgAAAAFAAAAAAIA/NAAA" +
        "B4IAEAACAAAACgAQAAoAAAABQAAAvTeGNTIAAAmCABAAAwAAACoAEAAGAAAAAUAAAAAAAEABQAAAAACAvzIAAAqCABAABAAAADoAEIBBAAAABgAAAAFA" +
        "AAAAAABAAUAAAAAAgD84AAAI8gAQAAYAAAD2DxAABAAAAEaOIAAAAAAAAQAAADIAAAryABAABgAAAPYPEAADAAAARo4gAAAAAAAAAAAARg4QAAYAAAAy" +
        "AAAK8gAQAAYAAAD2DxAAAgAAAEaOIAAAAAAAAgAAAEYOEAAGAAAAAAAACPIAEAAGAAAARg4QAAYAAABGjiAAAAAAAAMAAAAxAAAIggAQAAIAAAABQAAA" +
        "vTeGNToAEICBAAAABgAAAA4AAAqCABAAAwAAAAJAAAAAAIA/AACAPwAAgD8AAIA/OgAQAAYAAAA3AAAJggAQAAIAAAA6ABAAAgAAADoAEAADAAAAAUAA" +
        "AAAAgD80AAAHggAQAAMAAAAKABAACQAAAAFAAAC9N4Y1MgAACYIAEAAEAAAAGgAQAAcAAAABQAAAAAAAQAFAAAAAAIC/MgAACoIAEAAFAAAAKgAQgEEA" +
        "AAAHAAAAAUAAAAAAAEABQAAAAACAPzgAAAjyABAADQAAAPYPEAAFAAAARo4gAAAAAAABAAAAMgAACvIAEAANAAAA9g8QAAQAAABGjiAAAAAAAAAAAABG" +
        "DhAADQAAADIAAAryABAADQAAAPYPEAADAAAARo4gAAAAAAACAAAARg4QAA0AAAAAAAAI8gAQAA0AAABGDhAADQAAAEaOIAAAAAAAAwAAADEAAAiCABAA" +
        "AwAAAAFAAAC9N4Y1OgAQgIEAAAANAAAADgAACoIAEAAEAAAAAkAAAAAAgD8AAIA/AACAPwAAgD86ABAADQAAADcAAAmCABAAAwAAADoAEAADAAAAOgAQ" +
        "AAQAAAABQAAAAACAPwAAAAiCABAABAAAAAoAEIBBAAAAAQAAAAoAEAAIAAAAAAAACIIAEAAFAAAACgAQgEEAAAABAAAACgAQAAcAAAAxAAAJggAQAAQA" +
        "AAA6ABCAgQAAAAQAAAA6ABCAgQAAAAUAAAAxAAAHggAQAAUAAAABQAAAvTeGNQoAEAAIAAAAAQAAB4IAEAAEAAAAOgAQAAQAAAA6ABAABQAAADIAAApy" +
        "ABAABwAAACYJEAAMAAAA9g8QAAEAAACWBBCAQQAAAAMAAAAyAAAKcgAQAAgAAAAmCRCAQQAAAAsAAACmChAAAQAAAJYEEAADAAAANwAACXIAEAAHAAAA" +
        "9g8QAAQAAABGAhAABwAAAEYCEAAIAAAAAAAACEIAEAABAAAACgAQgEEAAAABAAAACgAQAAkAAAAAAAAIEgAQAAEAAAAKABCAQQAAAAEAAAAKABAACgAA" +
        "ADEAAAkSABAAAQAAACoAEICBAAAAAQAAAAoAEICBAAAAAQAAADEAAAdCABAAAQAAAAFAAAC9N4Y1CgAQAAkAAAABAAAHEgAQAAEAAAAqABAAAQAAAAoA" +
        "EAABAAAAMgAACnIAEAAIAAAAlgQQAA0AAAD2DxAAAwAAAEYCEIBBAAAAAwAAADIAAApyABAAAwAAAJYEEIBBAAAABgAAAPYPEAACAAAARgIQAAMAAAA3" +
        "AAAJ0gAQAAEAAAAGABAAAQAAAAYJEAAIAAAABgkQAAMAAAA4AAAHcgAQAAMAAACGAxAAAQAAAEYCEAAHAAAAMgAACtIAEAABAAAApgQQAAcAAACmAxAA" +
        "AQAAAAYJEIBBAAAAAwAAABAAAAeCABAAAgAAAIYDEAABAAAAhgMQAAEAAAAyAAALcgAQAAIAAABGAhCAQQAAAAIAAABWBRAAAQAAAEaCIAAAAAAACQAA" +
        "ABAAAAciABAAAQAAAEYCEAACAAAARgIQAAIAAABEAAAFIgAQAAEAAAAaABAAAQAAADgAAAdyABAAAgAAAFYFEAABAAAARgIQAAIAAAAxAAAHIgAQAAEA" +
        "AAABQAAAzLyMKzoAEAACAAAARAAABYIAEAACAAAAOgAQAAIAAAA4AAAH0gAQAAEAAAAGDhAAAQAAAPYPEAACAAAAEAAAB4IAEAACAAAAhgMQAAEAAABG" +
        "AhAAAgAAADEAAAeCABAAAgAAADoAEAACAAAAAUAAAAAAAAA3AAAK0gAQAAEAAAD2DxAAAgAAAAYOEIBBAAAAAQAAAAYOEAABAAAANwAACXIAEAABAAAA" +
        "VgUQAAEAAACGAxAAAQAAAEYCEAACAAAASAAAC/IAEAACAAAARgIQAAUAAABGfhAAAgAAAABgEAAAAAAAAUAAAAAAAABIAAAL8gAQAAMAAABGAhAABQAA" +
        "AEZ+EAADAAAAAGAQAAAAAAABQAAAAAAAAEgAAAvyABAABgAAAEYCEAAFAAAARn4QAAQAAAAAYBAAAAAAAAFAAAAAAAAASAAAC/IAEAAHAAAARgIQAAUA" +
        "AABGfhAABQAAAABgEAAAAAAAAUAAAAAAAAAyAAAJcgAQAAIAAABGAhAAAwAAAAYAEAABAAAARgIQAAIAAAAyAAAJcgAQAAIAAABGAhAABgAAAFYFEAAB" +
        "AAAARgIQAAIAAAAyAAAJcgAQAAIAAABGAhAABwAAAKYKEAABAAAARgIQAAIAAAA0AAAKcgAQAAIAAABGAhAAAgAAAAJAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "NgAABYIAEAABAAAAAUAAAAAAgD8RAAAIEgAQAAMAAABGjiAAAAAAAAYAAABGDhAAAQAAABEAAAgiABAAAwAAAEaOIAAAAAAABwAAAEYOEAABAAAAEQAA" +
        "CEIAEAADAAAARo4gAAAAAAAIAAAARg4QAAEAAAA0AAAKcgAQAAEAAABGAhAAAwAAAAJAAAAAAAAAAAAAAAAAAAAAAAAAMgAADnIAEAADAAAARgIQgEEA" +
        "AAAEAAAARoIgAAAAAAAFAAAAAkAAAAAAgD8AAIA/AACAPwAAAAAzAAAHcgAQAAMAAABGAhAAAwAAAEYCEAAFAAAAMwAAB4IAEAABAAAAKgAQAAMAAAAa" +
        "ABAAAwAAADMAAAeCABAAAQAAADoAEAABAAAACgAQAAMAAAA4IAAHggAQAAEAAAA6ABAAAQAAAAFAAAAAAEBBAAAACHIAEAABAAAARgIQgEEAAAABAAAA" +
        "RgIQAAIAAAA4AAAIcgAQAAEAAABGAhAAAQAAAPaPIAAAAAAABAAAADgAAAhyABAAAQAAAEYCEAABAAAA9o8gAAAAAAAFAAAAMgAACXIAEAAAAAAARgIQ" +
        "AAEAAAD2DxAAAQAAAEYCEAAAAAAANAAACnIgEAAAAAAARgIQAAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAADYAAAWCIBAAAAAAADoAEAAAAAAAPgAAAVNU" +
        "QVR0AAAAiwAAAA4AAAAAAAAAAgAAAGIAAAAAAAAABwAAAAMAAAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACgAAAAAAAAAAAAAAAAAAAAgAAAAJ" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    internal static readonly (string Name, ShaderPreviewProgramKind Kind, byte[] Bytecode)[] AllShaders =
    [
        (nameof(AdvancedDofPsBytecode), ShaderPreviewProgramKind.Pixel, AdvancedDofPsBytecode),
        (nameof(AdvancedMotionBlurPsBytecode), ShaderPreviewProgramKind.Pixel, AdvancedMotionBlurPsBytecode),
        (nameof(AdvancedSplitToningPsBytecode), ShaderPreviewProgramKind.Pixel, AdvancedSplitToningPsBytecode),
        (nameof(AdvancedFinalPostFxPsBytecode), ShaderPreviewProgramKind.Pixel, AdvancedFinalPostFxPsBytecode),
        (nameof(AdvancedSsrPsBytecode), ShaderPreviewProgramKind.Pixel, AdvancedSsrPsBytecode),
        (nameof(AdvancedPlanarReflectionCompositePsBytecode), ShaderPreviewProgramKind.Pixel, AdvancedPlanarReflectionCompositePsBytecode),
        (nameof(VolumetricFogInjectCsBytecode), ShaderPreviewProgramKind.Compute, VolumetricFogInjectCsBytecode),
        (nameof(VolumetricFogApplyPsBytecode), ShaderPreviewProgramKind.Pixel, VolumetricFogApplyPsBytecode),
        (nameof(VolumetricFogRaymarchPsBytecode), ShaderPreviewProgramKind.Pixel, VolumetricFogRaymarchPsBytecode),
        (nameof(AdaptiveProbeVolumeApplyPsBytecode), ShaderPreviewProgramKind.Pixel, AdaptiveProbeVolumeApplyPsBytecode)
    ];
}
