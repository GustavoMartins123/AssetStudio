#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly record struct EvaluatedHdrpSkyBase(
    float Rotation,
    Scene3DHdrpSkyIntensityMode IntensityMode,
    float Exposure,
    float Multiplier,
    float UpperHemisphereLuxValue,
    float DesiredLuxValue,
    float IntensityMultiplier);

internal readonly record struct EvaluatedHdrpHdriSky(
    EvaluatedHdrpSkyBase Sky,
    Scene3DAssetRef Cubemap);

internal readonly record struct EvaluatedHdrpPhysicallyBasedSky(
    EvaluatedHdrpSkyBase Sky,
    Scene3DHdrpPhysicallyBasedSkyModel ModelType,
    float AirDensityR,
    float AirDensityG,
    float AirDensityB,
    Vec3 AirTint,
    float AerosolDensity,
    Vec3 AerosolTint,
    float AerosolAnisotropy,
    Vec3 GroundTint,
    Vec3 HorizonTint,
    Vec3 ZenithTint,
    float HorizonZenithShift,
    float ColorSaturation,
    float SpaceEmissionMultiplier,
    float GroundEmissionMultiplier);

internal readonly record struct EvaluatedHdrpGradientSky(
    EvaluatedHdrpSkyBase Sky,
    Vec3 Top,
    Vec3 Middle,
    Vec3 Bottom,
    float GradientDiffusion);

internal readonly record struct EvaluatedHdrpIndirectLighting(
    float IndirectDiffuseMultiplier,
    uint IndirectDiffuseLayers,
    float ReflectionLightingMultiplier,
    uint ReflectionLayers,
    float ReflectionProbeIntensityMultiplier);

internal readonly record struct EvaluatedHdrpExposure(
    Scene3DHdrpExposureMode Mode,
    float FixedExposure,
    float Compensation,
    float LimitMin,
    float LimitMax,
    float EffectiveEv100,
    float LensAttenuation,
    float ExposureMultiplier,
    float InverseExposureMultiplier,
    int MeteringMode = 2,
    int AdaptationMode = 1,
    float AdaptationSpeedDarkToLight = 3f,
    float AdaptationSpeedLightToDark = 1f,
    float HistogramLowPercent = 40f,
    float HistogramHighPercent = 90f,
    int TargetMidGray = 0,
    Vec2 ProceduralCenter = default,
    Vec2 ProceduralRadii = default,
    float ProceduralSoftness = 0.5f)
{
    public Scene3DHdrpExposureCurvePoint[]? CurveMap { get; init; }
    public Scene3DHdrpExposureCurvePoint[]? LimitMinCurveMap { get; init; }
    public Scene3DHdrpExposureCurvePoint[]? LimitMaxCurveMap { get; init; }
    public Scene3DAssetRef WeightTextureMask { get; init; }
    public int LuminanceSource { get; init; }
    public bool HistogramUseCurveRemapping { get; init; }
    public bool CenterAroundExposureTarget { get; init; }
    public bool HasExplicitOverride { get; init; } = true;

    public float EvaluateCurveMappedEv100(float measuredEv100)
    {
        float safeMeasured = float.IsFinite(measuredEv100) ? measuredEv100 : 0f;
        float minEv = LimitMinCurveMap is { Length: > 0 } minCurve
            ? EvaluateExposureCurve(minCurve, safeMeasured)
            : LimitMin;
        float maxEv = LimitMaxCurveMap is { Length: > 0 } maxCurve
            ? EvaluateExposureCurve(maxCurve, safeMeasured)
            : LimitMax;
        float lo = MathF.Min(minEv, maxEv);
        float hi = MathF.Max(minEv, maxEv);
        float mapped = CurveMap is { Length: > 0 } curve
            ? EvaluateExposureCurve(curve, safeMeasured)
            : safeMeasured;
        float comp = float.IsFinite(Compensation) ? Compensation : 0f;
        float result = Math.Clamp(mapped, lo, hi) - comp;
        return float.IsFinite(result) ? result : EffectiveEv100;
    }

    internal static float EvaluateExposureCurve(ReadOnlySpan<Scene3DHdrpExposureCurvePoint> points, float x)
    {
        if (points.Length == 0) return x;
        if (points.Length == 1) return points[0].Value;

        bool sorted = true;
        for (int i = 1; i < points.Length; i++)
        {
            if (!(points[i].Time >= points[i - 1].Time))
            {
                sorted = false;
                break;
            }
        }

        if (sorted)
        {
            return EvaluateSortedExposureCurve(points, x);
        }

        var rented = System.Buffers.ArrayPool<Scene3DHdrpExposureCurvePoint>.Shared.Rent(points.Length);
        try
        {
            var copy = rented.AsSpan(0, points.Length);
            points.CopyTo(copy);
            copy.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            return EvaluateSortedExposureCurve(copy, x);
        }
        finally
        {
            System.Buffers.ArrayPool<Scene3DHdrpExposureCurvePoint>.Shared.Return(rented);
        }
    }

    private static float EvaluateSortedExposureCurve(ReadOnlySpan<Scene3DHdrpExposureCurvePoint> points, float x)
    {
        if (x <= points[0].Time) return points[0].Value;
        int last = points.Length - 1;
        if (x >= points[last].Time) return points[last].Value;

        for (int i = 1; i < points.Length; i++)
        {
            var p1 = points[i];
            if (x <= p1.Time)
            {
                var p0 = points[i - 1];
                float dt = p1.Time - p0.Time;
                if (dt <= 1e-6f) return p1.Value;
                float t = (x - p0.Time) / dt;
                return p0.Value + (p1.Value - p0.Value) * t;
            }
        }
        return points[last].Value;
    }
}

internal readonly record struct EvaluatedHdrpColorAdjustments(
    float PostExposure,
    float Contrast,
    Vec3 ColorFilter,
    float HueShift,
    float Saturation);

internal readonly record struct EvaluatedHdrpShadowSettings(
    bool InterCascadeBorders,
    float MaxShadowDistance,
    float DirectionalTransmissionMultiplier,
    int CascadeShadowSplitCount,
    float CascadeShadowSplit0,
    float CascadeShadowSplit1,
    float CascadeShadowSplit2,
    float CascadeShadowBorder0,
    float CascadeShadowBorder1,
    float CascadeShadowBorder2,
    float CascadeShadowBorder3);

internal readonly record struct EvaluatedHdrpFog(
    bool Enabled,
    int ColorMode,
    Vec3 ColorLinear,
    Vec3 TintLinear,
    float MaxFogDistance,
    float MipFogMaxMip,
    float MipFogNear,
    float MipFogFar,
    float BaseHeight,
    float MaximumHeight,
    float MeanFreePath,
    bool EnableVolumetricFog)
{
    public Vec3 AlbedoLinear { get; init; } = Vec3.One;
    public float Anisotropy { get; init; }
    public float DepthExtent { get; init; } = 64f;
    public float SliceDistributionUniformity { get; init; } = 0.75f;
    public float GlobalLightProbeDimmer { get; init; } = 1f;
    public int FogControlMode { get; init; }
    public float ScreenResolutionPercentage { get; init; } = 12.5f;
    public int VolumeSliceCount { get; init; } = 64;
    public float VolumetricFogBudget { get; init; } = 0.25f;
    public float ResolutionDepthRatio { get; init; } = 0.5f;
    public bool DirectionalLightsOnly { get; init; }

    internal (int Width, int Height, int Depth) GridSize(int width, int height)
    {
        // HDRP FogControl.Balance interpolates between Unity's minimum and maximum quality settings.
        float fraction;
        int depth;
        if (FogControlMode == 0)
        {
            float ratio = Math.Clamp(ResolutionDepthRatio, 0f, 1f);
            float budget = Math.Clamp(VolumetricFogBudget, 0f, 1f);
            fraction = float.Lerp(1f / 16f, float.Lerp(0.5f, 1f / 16f, ratio), budget);
            depth = (int)float.Lerp(1f, MathF.Max(1f, ratio * 512f), budget);
        }
        else
        {
            fraction = ScreenResolutionPercentage * 0.01f;
            depth = VolumeSliceCount;
        }
        if (!(fraction > 0f) || !float.IsFinite(fraction) || depth <= 0)
            throw new System.IO.InvalidDataException("Invalid volumetric fog resolution.");
        return (Math.Max(1, checked((int)MathF.Round(width * fraction))),
            Math.Max(1, checked((int)MathF.Round(height * fraction))), depth);
    }
}

internal readonly record struct EvaluatedHdrpBloom(
    float Threshold,
    float Intensity,
    float Scatter,
    Vec3 TintLinear,
    float DirtIntensity)
{
    public Scene3DAssetRef DirtTexture { get; init; }
    public bool HighQualityFiltering { get; init; }
    public float SoftKnee { get; init; } = 0.5f;
    public float Diffusion { get; init; } = 7f;
    public float AnamorphicRatio { get; init; }
}

internal readonly record struct EvaluatedHdrpVignette(
    int Mode,
    Vec3 ColorLinear,
    Vec2 Center,
    float Intensity,
    float Smoothness,
    float Roundness,
    bool Rounded,
    float Opacity)
{
    public Scene3DAssetRef MaskTexture { get; init; }
}

internal readonly record struct EvaluatedHdrpAmbientOcclusion(
    float Intensity,
    float DirectLightingStrength,
    float Radius,
    float SpecularOcclusion,
    int StepCount,
    int MaximumRadiusInPixels)
{
    public int Source { get; init; }
    public bool Downsample { get; init; } = true;
    public int Quality { get; init; } = 1;
    public bool UseGtao { get; init; }
}

internal readonly record struct EvaluatedHdrpContactShadows(
    bool Enable,
    float Length,
    float Opacity,
    float DistanceScaleFactor,
    float MaxDistance,
    float MinDistance,
    float FadeDistance,
    float FadeInDistance,
    float RayBias,
    float ThicknessScale,
    int SampleCount);

internal readonly record struct EvaluatedHdrpVolumeState(
    Scene3DHdrpSkyType SkyType,
    Scene3DHdrpSkyAmbientMode SkyAmbientMode,
    EvaluatedHdrpHdriSky HdriSky,
    EvaluatedHdrpPhysicallyBasedSky PhysicallyBasedSky,
    EvaluatedHdrpGradientSky GradientSky,
    EvaluatedHdrpIndirectLighting IndirectLighting,
    EvaluatedHdrpExposure Exposure,
    Scene3DHdrpTonemappingMode TonemappingMode,
    EvaluatedHdrpColorAdjustments ColorAdjustments,
    EvaluatedHdrpShadowSettings Shadows,
    EvaluatedHdrpFog Fog = default,
    EvaluatedHdrpBloom Bloom = default,
    EvaluatedHdrpVignette Vignette = default,
    EvaluatedHdrpAmbientOcclusion AmbientOcclusion = default,
    EvaluatedHdrpContactShadows ContactShadows = default)
{
    public Scene3DUrpWhiteBalanceState? WhiteBalance { get; init; }
    public Scene3DUrpLiftGammaGainState? LiftGammaGain { get; init; }
    public Scene3DUrpShadowsMidtonesHighlightsState? ShadowsMidtonesHighlights { get; init; }
    public Scene3DHdrpSsrOverride? ScreenSpaceReflection { get; init; }
    public Scene3DHdrpMicroShadowsOverride? MicroShadows { get; init; }
    public Scene3DHdrpGlobalIlluminationOverride? GlobalIllumination { get; init; }
    public Scene3DTonemappingCustomParams? TonemappingCustom { get; init; }
    public Scene3DColorCurvesState? ColorCurves { get; init; }
    public Scene3DChannelMixerState? ChannelMixer { get; init; }
    public Scene3DColorLookupState? ColorLookup { get; init; }
    public Scene3DSplitToningState? SplitToning { get; init; }
    public Scene3DPaniniProjectionState? PaniniProjection { get; init; }
    public Scene3DDofState? DepthOfField { get; init; }
    public Scene3DMotionBlurState? MotionBlur { get; init; }
    public Scene3DChromaticAberrationState? ChromaticAberration { get; init; }
    public Scene3DLensDistortionState? LensDistortion { get; init; }
    public Scene3DFilmGrainState? FilmGrain { get; init; }

    public EvaluatedHdrpSkyBase ActiveSky => SkyType switch
    {
        Scene3DHdrpSkyType.Hdri => HdriSky.Sky,
        Scene3DHdrpSkyType.PhysicallyBased => PhysicallyBasedSky.Sky,
        Scene3DHdrpSkyType.Gradient => GradientSky.Sky,
        _ => default
    };

    public float SkyIntensityMultiplier => SkyType switch
    {
        Scene3DHdrpSkyType.Hdri => HdriSky.Sky.IntensityMultiplier,
        Scene3DHdrpSkyType.PhysicallyBased => PhysicallyBasedSky.Sky.IntensityMultiplier,
        Scene3DHdrpSkyType.Gradient => GradientSky.Sky.IntensityMultiplier,
        _ => 0f
    };

    public Scene3DCameraColor ToCameraColor(bool hdrGrading = true)
    {
        var tonemap = TonemappingMode switch
        {
            Scene3DHdrpTonemappingMode.None => Scene3DTonemapping.None,
            Scene3DHdrpTonemappingMode.Neutral => Scene3DTonemapping.Neutral,
            Scene3DHdrpTonemappingMode.Aces => Scene3DTonemapping.Aces,
            Scene3DHdrpTonemappingMode.Custom => Scene3DTonemapping.Custom,
            Scene3DHdrpTonemappingMode.External => Scene3DTonemapping.External,
            _ => Scene3DTonemapping.None
        };
        return new Scene3DCameraColor(
            ColorAdjustments.PostExposure,
            ColorAdjustments.Contrast,
            ColorAdjustments.Saturation,
            tonemap,
            hdrGrading)
        {
            ColorFilterOverride = ColorAdjustments.ColorFilter,
            HueShift = ColorAdjustments.HueShift,
            BloomState = Bloom.Intensity > 0f || Bloom.DirtIntensity > 0f
                ? new Scene3DUrpBloomState(true, Bloom.Threshold, Bloom.Intensity, Bloom.Scatter, float.PositiveInfinity, Bloom.TintLinear)
                {
                    DirtTexture = Bloom.DirtTexture,
                    DirtIntensity = Bloom.DirtIntensity,
                    HighQualityFiltering = Bloom.HighQualityFiltering,
                    SoftKnee = Bloom.SoftKnee,
                    Diffusion = Bloom.Diffusion,
                    AnamorphicRatio = Bloom.AnamorphicRatio
                }
                : null,
            VignetteState = (Vignette.Mode == 1 ? Vignette.Opacity > 0f && Vignette.MaskTexture.IsValid : Vignette.Intensity > 0f)
                ? new Scene3DUrpVignetteState(true, Vignette.ColorLinear, Vignette.Center, Vignette.Intensity, Vignette.Smoothness, Vignette.Rounded)
                {
                    Mode = Vignette.Mode,
                    Roundness = Vignette.Roundness,
                    Opacity = Vignette.Opacity,
                    MaskTexture = Vignette.MaskTexture
                }
                : null,
            WhiteBalanceState = WhiteBalance,
            LiftGammaGainState = LiftGammaGain,
            ShadowsMidtonesHighlightsState = ShadowsMidtonesHighlights,
            TonemappingCustom = TonemappingCustom,
            ColorCurvesState = ColorCurves,
            ChannelMixerState = ChannelMixer,
            ColorLookupState = ColorLookup,
            SplitToningState = SplitToning,
            PaniniProjectionState = PaniniProjection,
            DepthOfFieldState = DepthOfField,
            MotionBlurState = MotionBlur,
            ChromaticAberrationState = ChromaticAberration,
            LensDistortionState = LensDistortion,
            FilmGrainState = FilmGrain
        };
    }
}

internal readonly record struct HdrpWeightedReflectionProbe(
    int ProbeIndex,
    Scene3DReflectionProbeInfo Probe,
    float Weight,
    float Distance);

internal static class HdrpVolumeSettings
{
    internal const float ImperfectLensAttenuation = 1.2f;
    internal const float PerfectLensAttenuation = 1.0f;
    internal const float MinExposureMultiplier = 0f;
    internal const float MaxExposureMultiplier = float.MaxValue;

    // Official HDRP 14 defaults for Sky, IndirectLightingController, Exposure, Tonemapping, and ColorAdjustments.
    private static readonly Vec3 DefaultGroundTint = new(0.15f, 0.15f, 0.15f);
    private static readonly Vec3 DefaultAerosolTint = new(0.9f, 0.9f, 0.9f);
    private static readonly Vec3 DefaultGradientTop = new(0.082f, 0.165f, 0.355f);
    private static readonly Vec3 DefaultGradientMiddle = new(0.76f, 0.85f, 0.95f);
    private static readonly Vec3 DefaultGradientBottom = new(0.25f, 0.25f, 0.25f);
    internal const float DefaultUpperHemisphereLuxValue = 20000f;
    internal const float DefaultPhysicalAperture = 16f;
    internal const float DefaultPhysicalShutterSpeed = 0.005f;
    internal const float DefaultPhysicalIso = 200f;

    internal static EvaluatedHdrpVolumeState Evaluate(
        Scene3DHdrpVolumeStack? stack,
        Vec3 eyeUnity,
        Scene3DCameraInfo? camera)
    {
        var anchor = camera?.Hdrp?.VolumeAnchorOverrideUnity ?? eyeUnity;
        uint layerMask = camera?.Hdrp?.VolumeLayerMask ?? stack?.DefaultVolumeLayerMask ?? uint.MaxValue;
        return EvaluateCore(stack, anchor, layerMask, camera);
    }

    internal static EvaluatedHdrpVolumeState Evaluate(
        Scene3DHdrpVolumeStack? stack,
        Vec3 eyeUnity,
        uint volumeLayerMask = uint.MaxValue) =>
        EvaluateCore(stack, eyeUnity, volumeLayerMask, camera: null);

    private static EvaluatedHdrpVolumeState EvaluateCore(
        Scene3DHdrpVolumeStack? stack,
        Vec3 eyeUnity,
        uint volumeLayerMask,
        Scene3DCameraInfo? camera)
    {
        var acc = VolumeAccumulator.CreateDefaults();

        if (stack?.DefaultProfile is { HasAnyOverride: true } defaultProfile)
        {
            ApplyOverrides(defaultProfile, 1f, ref acc);
        }

        if (stack?.Volumes is { Count: > 0 } volumes)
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
                    ApplySceneVolume(volumes[i], eyeUnity, volumeLayerMask, ref acc);
                }
            }
            else
            {
                Span<int> order = count <= 64 ? stackalloc int[count] : new int[count];
                for (int i = 0; i < count; i++)
                {
                    order[i] = i;
                }

                // Stable insertion sort ascending by Priority (preserves registration order on ties).
                for (int i = 1; i < count; i++)
                {
                    int key = order[i];
                    float keyPriority = volumes[key].Priority;
                    int j = i - 1;
                    while (j >= 0 && volumes[order[j]].Priority > keyPriority)
                    {
                        order[j + 1] = order[j];
                        j--;
                    }
                    order[j + 1] = key;
                }

                for (int i = 0; i < count; i++)
                {
                    ApplySceneVolume(volumes[order[i]], eyeUnity, volumeLayerMask, ref acc);
                }
            }
        }

        float lensAttenuation = stack?.LensAttenuationMode == 1 ? PerfectLensAttenuation : ImperfectLensAttenuation;
        return acc.Build(lensAttenuation, camera);
    }

    internal static float EvaluateVolumeWeight(Scene3DHdrpVolume volume, Vec3 eyeUnity)
    {
        return Scene3DVolumeCollider.VolumeWeight(volume.IsGlobal, volume.Weight,
            volume.BlendDistance, volume.Colliders, eyeUnity);
    }

    internal static float ComputeSkyIntensityMultiplier(
        Scene3DHdrpSkyIntensityMode mode,
        float exposure,
        float multiplier,
        float upperHemisphereLuxValue,
        float desiredLuxValue)
    {
        float raw = mode switch
        {
            Scene3DHdrpSkyIntensityMode.Exposure =>
                MathF.Pow(2f, float.IsFinite(exposure) ? exposure : 0f),
            Scene3DHdrpSkyIntensityMode.Multiplier =>
                float.IsFinite(multiplier) ? MathF.Max(0f, multiplier) : 1f,
            Scene3DHdrpSkyIntensityMode.Lux =>
                (float.IsFinite(desiredLuxValue) ? MathF.Max(0f, desiredLuxValue) : 0f)
                / MathF.Max(
                    (!float.IsFinite(upperHemisphereLuxValue) || upperHemisphereLuxValue <= 0f)
                        ? DefaultUpperHemisphereLuxValue
                        : upperHemisphereLuxValue,
                    float.Epsilon),
            _ => 1f
        };
        return float.IsFinite(raw) && raw >= 0f ? raw : 1f;
    }

    internal static (float ExposureMultiplier, float InverseExposureMultiplier) ComputeExposureMultipliers(
        float ev100,
        float lensAttenuation = ImperfectLensAttenuation)
    {
        float safeEv = float.IsFinite(ev100) ? ev100 : 0f;
        float safeLens = float.IsFinite(lensAttenuation) && lensAttenuation > 0f ? lensAttenuation : ImperfectLensAttenuation;
        float denom = safeLens * MathF.Pow(2f, safeEv);
        if (!float.IsFinite(denom) || denom <= 0f)
        {
            return (1f, 1f);
        }
        float exposure = 1f / denom;
        if (!float.IsFinite(exposure) || exposure <= 0f)
        {
            return (1f, 1f);
        }
        return (exposure, denom);
    }

    internal static float ComputeExposureCalibrationK(int targetMidGray) => targetMidGray switch
    {
        1 => 14.0f, // TargetMidGray.Grey14
        2 => 18.0f, // TargetMidGray.Grey18
        _ => 12.5f  // TargetMidGray.Grey125
    };

    internal static EvaluatedAdvancedVolumetricFog ComputeVolumetricFogParameters(in EvaluatedHdrpFog fog) =>
        EvaluatedAdvancedVolumetricFog.FromHdrpFog(in fog);

    internal static EvaluatedAdvancedPostFxState EvaluateAdvancedPostFx(
        AdvancedPostFxVolumeStack? stack,
        Vec3 eyeUnity,
        Scene3DCameraInfo? camera,
        in EvaluatedHdrpFog hdrpFog,
        bool hasHdrpFog)
    {
        var anchor = camera?.Hdrp?.VolumeAnchorOverrideUnity ?? eyeUnity;
        uint layerMask = camera?.Hdrp?.VolumeLayerMask ?? stack?.DefaultVolumeLayerMask ?? uint.MaxValue;
        var state = stack != null
            ? AdvancedPostFxEvaluator.Evaluate(stack, anchor, layerMask)
            : EvaluatedAdvancedPostFxState.Disabled;

        if (hasHdrpFog)
            state = state with { VolumetricFog = EvaluatedAdvancedVolumetricFog.FromHdrpFog(in hdrpFog) };

        return state;
    }

    internal static EvaluatedSrpExtendedPostProcess EvaluateExtendedPostProcess(
        IReadOnlyList<SrpExtendedPostProcessVolume>? volumes,
        Vec3 eyeUnity,
        Scene3DCameraInfo? camera)
    {
        var anchor = camera?.Hdrp?.VolumeAnchorOverrideUnity ?? eyeUnity;
        uint layerMask = camera?.Hdrp?.VolumeLayerMask ?? uint.MaxValue;
        return SrpExtendedPostProcessEvaluator.Evaluate(volumes, anchor, layerMask);
    }

    internal static (EvaluatedSrpExtendedPostProcess State, IReadOnlyList<SrpPostProcessPassId> PassOrder)
        EvaluateExtendedPostProcessWithOrder(
            IReadOnlyList<SrpExtendedPostProcessVolume>? volumes,
            Vec3 eyeUnity,
            Scene3DCameraInfo? camera,
            int majorVersion = 6000,
            int minorVersion = 0)
    {
        var state = EvaluateExtendedPostProcess(volumes, eyeUnity, camera);
        var order = SrpExtendedPostProcessEvaluator.GetOrderedPassSequence(RenderPipelineKind.Hdrp, majorVersion, minorVersion, in state);
        return (state, order);
    }

    internal static float EvaluatePlanarProbeWeight(
        Scene3DPlanarReflectionProbe probe,
        Vec3 eyeUnity,
        uint lightLayerMask = uint.MaxValue) =>
        Scene3DPlanarReflectionProbe.EvaluateWeight(probe, eyeUnity, lightLayerMask);

    internal static float EvaluateProbeWeight(
        Scene3DReflectionProbeInfo probe,
        Vec3 positionUnity,
        uint lightLayerMask,
        out float distance)
    {
        distance = float.PositiveInfinity;
        if (!probe.IsEnabled || probe.ProbeType != 0 || !probe.EffectiveTexture.IsValid)
        {
            return 0f;
        }

        if ((probe.LightLayerMask & lightLayerMask) == 0u)
        {
            return 0f;
        }

        float probeWeight = float.IsFinite(probe.ProbeWeight) ? Math.Clamp(probe.ProbeWeight, 0f, 1f) : 1f;
        if (probeWeight <= 0f)
        {
            return 0f;
        }

        var centerRh = probe.WorldPositionRH + probe.BoxOffsetRH;
        var centerUnity = new Vec3(-centerRh.X, centerRh.Y, centerRh.Z);
        var deltaUnity = positionUnity - centerUnity;
        float distSq = deltaUnity.LengthSquared();
        if (!float.IsFinite(distSq))
        {
            return 0f;
        }

        distance = MathF.Sqrt(distSq);
        float blend = float.IsFinite(probe.BlendDistance) ? MathF.Max(0f, probe.BlendDistance) : 0f;

        if (probe.IsSphereInfluence)
        {
            float radius = float.IsFinite(probe.SphereRadius) ? MathF.Max(0f, probe.SphereRadius) : 0f;
            if (radius <= 0f || distance >= radius)
            {
                return 0f;
            }

            float sphereBlend = float.IsFinite(probe.SphereBlendDistance) && probe.SphereBlendDistance > 0f
                ? probe.SphereBlendDistance
                : blend;
            float clampedBlend = MathF.Min(sphereBlend, radius);
            if (clampedBlend <= 1e-5f)
            {
                return probeWeight;
            }

            float innerRadius = radius - clampedBlend;
            float influence = distance <= innerRadius
                ? 1f
                : Math.Clamp((radius - distance) / clampedBlend, 0f, 1f);
            return probeWeight * influence;
        }

        var halfExtents = Vec3.Abs(probe.BoxSize) * 0.5f;
        if (!float.IsFinite(halfExtents.X) || !float.IsFinite(halfExtents.Y) || !float.IsFinite(halfExtents.Z)
            || halfExtents.X <= 0f || halfExtents.Y <= 0f || halfExtents.Z <= 0f)
        {
            return 0f;
        }

        var rotation = probe.WorldToProbeRotationUnity;
        var local = rotation.LengthSquared() > 1e-8f
            ? Vec3.Transform(deltaUnity, Quat.Normalize(rotation))
            : deltaUnity;
        var absLocal = Vec3.Abs(local);

        if (probe.IsHdrpProbe)
        {
            // HDRP InfluenceVolume box blend distance fades inward from the outer influence box faces.
            if (absLocal.X >= halfExtents.X || absLocal.Y >= halfExtents.Y || absLocal.Z >= halfExtents.Z)
            {
                return 0f;
            }

            var bPos = probe.BlendDistancePositive;
            var bNeg = probe.BlendDistanceNegative;
            bool hasAsymmetricBlend = (float.IsFinite(bPos.X) && bPos.X > 1e-5f)
                || (float.IsFinite(bPos.Y) && bPos.Y > 1e-5f)
                || (float.IsFinite(bPos.Z) && bPos.Z > 1e-5f)
                || (float.IsFinite(bNeg.X) && bNeg.X > 1e-5f)
                || (float.IsFinite(bNeg.Y) && bNeg.Y > 1e-5f)
                || (float.IsFinite(bNeg.Z) && bNeg.Z > 1e-5f);
            if (hasAsymmetricBlend)
            {
                var marginPos = halfExtents - local;
                var marginNeg = halfExtents + local;
                float fxPos = bPos.X > 1e-5f ? Math.Clamp(marginPos.X / bPos.X, 0f, 1f) : 1f;
                float fyPos = bPos.Y > 1e-5f ? Math.Clamp(marginPos.Y / bPos.Y, 0f, 1f) : 1f;
                float fzPos = bPos.Z > 1e-5f ? Math.Clamp(marginPos.Z / bPos.Z, 0f, 1f) : 1f;
                float fxNeg = bNeg.X > 1e-5f ? Math.Clamp(marginNeg.X / bNeg.X, 0f, 1f) : 1f;
                float fyNeg = bNeg.Y > 1e-5f ? Math.Clamp(marginNeg.Y / bNeg.Y, 0f, 1f) : 1f;
                float fzNeg = bNeg.Z > 1e-5f ? Math.Clamp(marginNeg.Z / bNeg.Z, 0f, 1f) : 1f;
                float fMin = MathF.Min(MathF.Min(fxPos, MathF.Min(fyPos, fzPos)), MathF.Min(fxNeg, MathF.Min(fyNeg, fzNeg)));
                return probeWeight * fMin;
            }

            if (blend <= 1e-5f)
            {
                return probeWeight;
            }

            var margin = halfExtents - absLocal;
            float fx = Math.Clamp(margin.X / blend, 0f, 1f);
            float fy = Math.Clamp(margin.Y / blend, 0f, 1f);
            float fz = Math.Clamp(margin.Z / blend, 0f, 1f);
            return probeWeight * MathF.Min(fx, MathF.Min(fy, fz));
        }

        // Legacy Built-in/URP reflection probes expand outward by BlendDistance.
        var expanded = halfExtents + new Vec3(blend);
        if (absLocal.X >= expanded.X || absLocal.Y >= expanded.Y || absLocal.Z >= expanded.Z)
        {
            return 0f;
        }

        if (blend <= 1e-5f)
        {
            return probeWeight;
        }

        var outside = Vec3.Max(absLocal - halfExtents, Vec3.Zero);
        float maxOutside = MathF.Max(outside.X, MathF.Max(outside.Y, outside.Z));
        return probeWeight * Math.Clamp(1f - maxOutside / blend, 0f, 1f);
    }

    internal static int SelectBestReflectionProbes(
        IReadOnlyList<Scene3DReflectionProbeInfo>? probes,
        Vec3 positionUnity,
        Span<HdrpWeightedReflectionProbe> destination,
        uint lightLayerMask = uint.MaxValue)
    {
        if (probes is null or { Count: 0 } || destination.IsEmpty)
        {
            return 0;
        }

        int selectedCount = 0;
        int maxCount = destination.Length;

        for (int i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            float weight = EvaluateProbeWeight(probe, positionUnity, lightLayerMask, out float distance);
            if (weight <= 0f)
            {
                continue;
            }

            var candidate = new HdrpWeightedReflectionProbe(i, probe, weight, distance);
            int insertPos = selectedCount;
            while (insertPos > 0 && IsHigherPriorityProbe(candidate, destination[insertPos - 1]))
            {
                if (insertPos < maxCount)
                {
                    destination[insertPos] = destination[insertPos - 1];
                }
                insertPos--;
            }

            if (insertPos < maxCount)
            {
                destination[insertPos] = candidate;
                if (selectedCount < maxCount)
                {
                    selectedCount++;
                }
            }
        }

        return selectedCount;
    }

    internal static bool TrySelectBestReflectionProbe(
        IReadOnlyList<Scene3DReflectionProbeInfo>? probes,
        Vec3 positionUnity,
        out HdrpWeightedReflectionProbe best,
        uint lightLayerMask = uint.MaxValue)
    {
        best = default;
        var slot = MemoryMarshal.CreateSpan(ref best, 1);
        return SelectBestReflectionProbes(probes, positionUnity, slot, lightLayerMask) > 0;
    }

    internal static void ComputeDecalProjectorTransform(
        Vec3 worldPosLH,
        Quat worldRotLH,
        Vec3 lossyScaleLH,
        int scaleMode,
        Vec3 size,
        Vec3 offset,
        out Mat4 decalToWorldLH,
        out Quat resolvedRotationLH,
        out Vec3 worldBoundsMinLH,
        out Vec3 worldBoundsMaxLH,
        out Vec3 boundingCenterLH,
        out float boundingRadius)
    {
        var safePos = SanitizeVec3(worldPosLH, Vec3.Zero);
        var safeRot = worldRotLH.LengthSquared() > 1e-8f ? Quat.Normalize(worldRotLH) : Quat.Identity;
        var scale = scaleMode == 1 ? SanitizeVec3(lossyScaleLH, Vec3.One) : Vec3.One;
        var safeSize = SanitizeVec3(size, Vec3.One);
        var safeOffset = SanitizeVec3(offset, Vec3.Zero);

        var rotAdj = Quat.CreateFromAxisAngle(Vec3.UnitX, scale.Z >= 0f ? -MathF.PI * 0.5f : MathF.PI * 0.5f);
        resolvedRotationLH = Quat.Normalize(safeRot * rotAdj);

        var os = scale;
        if (os.Z < 0f)
        {
            os.Y = -os.Y;
            os.Z = -os.Z;
        }
        var resolvedOffset = new Vec3(safeOffset.X * os.X, -safeOffset.Z * os.Z, safeOffset.Y * os.Y);

        var ss = scale;
        if (ss.Z < 0f)
        {
            ss.Y = -ss.Y;
        }
        if (((ss.Z < 0f) ^ (ss.Y < 0f)) != (ss.X < 0f))
        {
            ss.Z = -ss.Z;
        }
        var resolvedSize = new Vec3(safeSize.X * ss.X, safeSize.Z * ss.Z, safeSize.Y * ss.Y);

        decalToWorldLH =
            Mat4.CreateScale(resolvedSize)
            * Mat4.CreateTranslation(resolvedOffset)
            * Mat4.CreateFromQuaternion(resolvedRotationLH)
            * Mat4.CreateTranslation(safePos);

        var pMinCorner = Vec3.Transform(new Vec3(-0.5f, -0.5f, -0.5f), decalToWorldLH);
        var pMaxCorner = Vec3.Transform(new Vec3(0.5f, 0.5f, 0.5f), decalToWorldLH);
        boundingCenterLH = 0.5f * (pMinCorner + pMaxCorner);
        boundingRadius = 0.5f * Vec3.Distance(pMaxCorner, pMinCorner);

        var halfExtents = new Vec3(
            0.5f * (MathF.Abs(decalToWorldLH.M11) + MathF.Abs(decalToWorldLH.M21) + MathF.Abs(decalToWorldLH.M31)),
            0.5f * (MathF.Abs(decalToWorldLH.M12) + MathF.Abs(decalToWorldLH.M22) + MathF.Abs(decalToWorldLH.M32)),
            0.5f * (MathF.Abs(decalToWorldLH.M13) + MathF.Abs(decalToWorldLH.M23) + MathF.Abs(decalToWorldLH.M33)));
        worldBoundsMinLH = boundingCenterLH - halfExtents;
        worldBoundsMaxLH = boundingCenterLH + halfExtents;
    }

    internal static bool ComputeDecalProjectorDrawParams(
        in Scene3DHdrpDecalProjectorInfo projector,
        Vec3 eyeUnity,
        float globalDrawDistance,
        float materialDecalBlend,
        out Mat4 normalToWorld,
        out float effectiveFade)
    {
        const float AngleFadeScaleFactor = 2f / 9f; // 0.22222222f

        normalToWorld = default;
        effectiveFade = 0f;
        if (projector is null)
        {
            return false;
        }

        float drawDist = float.IsFinite(projector.DrawDistance) ? MathF.Max(0f, projector.DrawDistance) : 0f;
        float globalDist = float.IsFinite(globalDrawDistance) && globalDrawDistance > 0f ? globalDrawDistance : 1000f;
        float radius = float.IsFinite(projector.BoundingRadius) ? MathF.Max(0f, projector.BoundingRadius) : 0f;
        float maxDist = MathF.Min(drawDist, globalDist) + radius;

        float dist = Vec3.Distance(eyeUnity, projector.BoundingCenterLH);
        if (!float.IsFinite(dist) || dist >= maxDist)
        {
            return false;
        }

        float fadeScale = float.IsFinite(projector.FadeScale) ? Math.Clamp(projector.FadeScale, 0f, 1f) : 0.9f;
        float denom = maxDist * (1f - fadeScale);
        float fadeDist = fadeScale >= 1f || denom <= 1e-6f
            ? 1f
            : Math.Clamp((maxDist - dist) / denom, 0f, 1f);

        float projectorFade = float.IsFinite(projector.FadeFactor) ? Math.Clamp(projector.FadeFactor, 0f, 1f) : 1f;
        float matBlend = float.IsFinite(materialDecalBlend) ? Math.Clamp(materialDecalBlend, 0f, 1f) : 1f;
        effectiveFade = fadeDist * projectorFade * matBlend;
        if (!float.IsFinite(effectiveFade) || effectiveFade <= 0f)
        {
            effectiveFade = 0f;
            return false;
        }

        float startDeg = float.IsFinite(projector.StartAngleFade) ? Math.Clamp(projector.StartAngleFade, 0f, 180f) : 180f;
        float endDeg = float.IsFinite(projector.EndAngleFade) ? Math.Clamp(projector.EndAngleFade, 0f, 180f) : 180f;
        float angleFadeX = 0f;
        float angleFadeY = 0f;
        if (startDeg < 180f)
        {
            float s = startDeg / 180f;
            float e = endDeg / 180f;
            float range = MathF.Max(0.0001f, e - s);
            angleFadeX = AngleFadeScaleFactor / range;
            angleFadeY = (e - 0.5f) / range;
        }

        var q = projector.ResolvedRotationLH;
        var rot = Mat4.CreateFromQuaternion(q.LengthSquared() > 1e-8f ? Quat.Normalize(q) : Quat.Identity);
        var uvScale = new Vec2(
            float.IsFinite(projector.UVScale.X) ? projector.UVScale.X : 1f,
            float.IsFinite(projector.UVScale.Y) ? projector.UVScale.Y : 1f);
        var uvBias = new Vec2(
            float.IsFinite(projector.UVBias.X) ? projector.UVBias.X : 0f,
            float.IsFinite(projector.UVBias.Y) ? projector.UVBias.Y : 0f);

        // HDRP packs _NormalToWorld with Y/Z swapped:
        // Row1 = (boxX, uvScale.x), Row2 = (boxZ, uvScale.y), Row3 = (boxY, uvBias.x), Row4 = (fade, angleFade.x, angleFade.y, uvBias.y).
        normalToWorld = new Mat4(
            rot.M11, rot.M12, rot.M13, uvScale.X,
            rot.M31, rot.M32, rot.M33, uvScale.Y,
            rot.M21, rot.M22, rot.M23, uvBias.X,
            effectiveFade, angleFadeX, angleFadeY, uvBias.Y);
        return true;
    }

    private static Vec3 SanitizeVec3(Vec3 value, Vec3 fallback) => new(
        float.IsFinite(value.X) ? value.X : fallback.X,
        float.IsFinite(value.Y) ? value.Y : fallback.Y,
        float.IsFinite(value.Z) ? value.Z : fallback.Z);

    private static bool IsHigherPriorityProbe(in HdrpWeightedReflectionProbe a, in HdrpWeightedReflectionProbe b)
    {
        if (a.Probe.Importance != b.Probe.Importance)
        {
            return a.Probe.Importance > b.Probe.Importance;
        }

        float volA = ComputeProbeVolume(a.Probe);
        float volB = ComputeProbeVolume(b.Probe);
        if (MathF.Abs(volA - volB) > 1e-3f)
        {
            return volA < volB;
        }

        if (MathF.Abs(a.Weight - b.Weight) > 1e-4f)
        {
            return a.Weight > b.Weight;
        }

        return a.Distance < b.Distance;
    }

    private static float ComputeProbeVolume(Scene3DReflectionProbeInfo probe)
    {
        if (probe.IsSphereInfluence)
        {
            float r = MathF.Max(0f, probe.SphereRadius);
            return (4f / 3f) * MathF.PI * r * r * r;
        }

        var size = Vec3.Abs(probe.BoxSize);
        return size.X * size.Y * size.Z;
    }

    private static void ApplySceneVolume(
        Scene3DHdrpVolume volume,
        Vec3 eyeUnity,
        uint volumeLayerMask,
        ref VolumeAccumulator acc)
    {
        if (!volume.HasAnyOverride)
        {
            return;
        }

        if ((uint)volume.Layer >= 32u || (volumeLayerMask & (1u << volume.Layer)) == 0u)
        {
            return;
        }

        float w = EvaluateVolumeWeight(volume, eyeUnity);
        if (w <= 0f)
        {
            return;
        }

        ApplyOverrides(volume, w, ref acc);
    }

    private static void ApplyOverrides(Scene3DHdrpVolume volume, float w, ref VolumeAccumulator acc)
    {
        if (volume.VisualEnvironment is { } ve)
        {
            if (ve.SkyType.HasValue) acc.SkyType = ve.SkyType.Value;
            if (ve.SkyAmbientMode.HasValue) acc.SkyAmbientMode = ve.SkyAmbientMode.Value;
        }

        if (volume.HdriSky is { } hdri)
        {
            ApplySkyBase(hdri.Sky, w, ref acc.HdriSkyBase);
            if (hdri.Cubemap.HasValue) acc.HdriCubemap = hdri.Cubemap.Value;
        }

        if (volume.PhysicallyBasedSky is { } pbs)
        {
            ApplySkyBase(pbs.Sky, w, ref acc.PbsSkyBase);
            if (pbs.ModelType.HasValue) acc.PbsModelType = pbs.ModelType.Value;
            LerpOptional(ref acc.PbsAirDensityR, pbs.AirDensityR, w);
            LerpOptional(ref acc.PbsAirDensityG, pbs.AirDensityG, w);
            LerpOptional(ref acc.PbsAirDensityB, pbs.AirDensityB, w);
            LerpOptional(ref acc.PbsAirTint, pbs.AirTint, w);
            LerpOptional(ref acc.PbsAerosolDensity, pbs.AerosolDensity, w);
            LerpOptional(ref acc.PbsAerosolTint, pbs.AerosolTint, w);
            LerpOptional(ref acc.PbsAerosolAnisotropy, pbs.AerosolAnisotropy, w);
            LerpOptional(ref acc.PbsGroundTint, pbs.GroundTint, w);
            LerpOptional(ref acc.PbsHorizonTint, pbs.HorizonTint, w);
            LerpOptional(ref acc.PbsZenithTint, pbs.ZenithTint, w);
            LerpOptional(ref acc.PbsHorizonZenithShift, pbs.HorizonZenithShift, w);
            LerpOptional(ref acc.PbsColorSaturation, pbs.ColorSaturation, w);
            LerpOptional(ref acc.PbsSpaceEmissionMultiplier, pbs.SpaceEmissionMultiplier, w);
            LerpOptional(ref acc.PbsGroundEmissionMultiplier, pbs.GroundEmissionMultiplier, w);
        }

        if (volume.GradientSky is { } grad)
        {
            ApplySkyBase(grad.Sky, w, ref acc.GradSkyBase);
            LerpOptional(ref acc.GradTop, grad.Top, w);
            LerpOptional(ref acc.GradMiddle, grad.Middle, w);
            LerpOptional(ref acc.GradBottom, grad.Bottom, w);
            LerpOptional(ref acc.GradDiffusion, grad.GradientDiffusion, w);
        }

        if (volume.IndirectLighting is { } indirect)
        {
            LerpOptional(ref acc.IndirectDiffuseMultiplier, indirect.IndirectDiffuseMultiplier, w);
            if (indirect.IndirectDiffuseLayers.HasValue) acc.IndirectDiffuseLayers = indirect.IndirectDiffuseLayers.Value;
            LerpOptional(ref acc.ReflectionLightingMultiplier, indirect.ReflectionLightingMultiplier, w);
            if (indirect.ReflectionLayers.HasValue) acc.ReflectionLayers = indirect.ReflectionLayers.Value;
            LerpOptional(ref acc.ReflectionProbeIntensityMultiplier, indirect.ReflectionProbeIntensityMultiplier, w);
        }

        if (volume.Exposure is { } exp)
        {
            if (exp.HasAnyOverride && w > 0f)
            {
                acc.HasExposureOverride = true;
            }
            if (exp.Mode.HasValue) acc.ExposureMode = exp.Mode.Value;
            LerpOptional(ref acc.FixedExposure, exp.FixedExposure, w);
            LerpOptional(ref acc.Compensation, exp.Compensation, w);
            if (exp.LimitMin.HasValue && float.IsFinite(exp.LimitMin.Value))
            {
                acc.LimitMin = float.Lerp(acc.LimitMin, exp.LimitMin.Value, w);
                acc.HasLimitOverrides = true;
            }
            if (exp.LimitMax.HasValue && float.IsFinite(exp.LimitMax.Value))
            {
                acc.LimitMax = float.Lerp(acc.LimitMax, exp.LimitMax.Value, w);
                acc.HasLimitOverrides = true;
            }
            if (exp.MeteringMode.HasValue) acc.ExposureMeteringMode = exp.MeteringMode.Value;
            if (exp.AdaptationMode.HasValue) acc.ExposureAdaptationMode = exp.AdaptationMode.Value;
            LerpOptional(ref acc.ExposureSpeedDarkToLight, exp.AdaptationSpeedDarkToLight, w);
            LerpOptional(ref acc.ExposureSpeedLightToDark, exp.AdaptationSpeedLightToDark, w);
            LerpOptional(ref acc.ExposureHistogramLowPercent, exp.HistogramLowPercent, w);
            LerpOptional(ref acc.ExposureHistogramHighPercent, exp.HistogramHighPercent, w);
            if (exp.TargetMidGray.HasValue) acc.ExposureTargetMidGray = exp.TargetMidGray.Value;
            LerpOptional(ref acc.ExposureProceduralCenter, exp.ProceduralCenter, w);
            LerpOptional(ref acc.ExposureProceduralRadii, exp.ProceduralRadii, w);
            LerpOptional(ref acc.ExposureProceduralSoftness, exp.ProceduralSoftness, w);
            if (exp.CurveMap is { Count: > 0 } curveMap)
                acc.ExposureCurveMap = LerpExposureCurve(acc.ExposureCurveMap, curveMap, w);
            if (exp.LimitMinCurveMap is { Count: > 0 } minCurveMap)
                acc.ExposureLimitMinCurveMap = LerpExposureCurve(acc.ExposureLimitMinCurveMap, minCurveMap, w);
            if (exp.LimitMaxCurveMap is { Count: > 0 } maxCurveMap)
                acc.ExposureLimitMaxCurveMap = LerpExposureCurve(acc.ExposureLimitMaxCurveMap, maxCurveMap, w);
            if (exp.WeightTextureMask.HasValue) acc.ExposureWeightTextureMask = exp.WeightTextureMask.Value;
            if (exp.LuminanceSource.HasValue) acc.ExposureLuminanceSource = exp.LuminanceSource.Value;
            if (exp.HistogramUseCurveRemapping.HasValue) acc.ExposureHistogramUseCurveRemapping = exp.HistogramUseCurveRemapping.Value;
            if (exp.CenterAroundExposureTarget.HasValue) acc.ExposureCenterAroundTarget = exp.CenterAroundExposureTarget.Value;
        }

        if (volume.Tonemapping is { } tonemapOv)
        {
            if (tonemapOv.Mode is { } tonemapMode)
            {
                acc.TonemappingMode = tonemapMode;
            }
            if (tonemapOv.CustomParams is { } cp)
            {
                var prev = acc.TonemappingCustom ?? Scene3DTonemappingCustomParams.Default;
                var nextLut = w > 0f
                    ? (cp.LutTextureOverride.HasValue
                        ? cp.LutTextureOverride.Value
                        : (cp.LutTexture.IsValid ? cp.LutTexture : prev.LutTexture))
                    : prev.LutTexture;
                acc.TonemappingCustom = new Scene3DTonemappingCustomParams(
                    float.IsFinite(cp.ToeStrength) ? float.Lerp(prev.ToeStrength, cp.ToeStrength, w) : prev.ToeStrength,
                    float.IsFinite(cp.ToeLength) ? float.Lerp(prev.ToeLength, cp.ToeLength, w) : prev.ToeLength,
                    float.IsFinite(cp.ShoulderStrength) ? float.Lerp(prev.ShoulderStrength, cp.ShoulderStrength, w) : prev.ShoulderStrength,
                    float.IsFinite(cp.ShoulderLength) ? float.Lerp(prev.ShoulderLength, cp.ShoulderLength, w) : prev.ShoulderLength,
                    float.IsFinite(cp.ShoulderAngle) ? float.Lerp(prev.ShoulderAngle, cp.ShoulderAngle, w) : prev.ShoulderAngle,
                    float.IsFinite(cp.Gamma) ? float.Lerp(prev.Gamma, cp.Gamma, w) : prev.Gamma,
                    nextLut,
                    float.IsFinite(cp.LutContribution) ? float.Lerp(prev.LutContribution, cp.LutContribution, w) : prev.LutContribution)
                {
                    LutTextureOverride = cp.LutTextureOverride.HasValue ? cp.LutTextureOverride : prev.LutTextureOverride
                };
            }
        }

        if (volume.ColorAdjustments is { } colorAdj)
        {
            LerpOptional(ref acc.PostExposure, colorAdj.PostExposure, w);
            LerpOptional(ref acc.Contrast, colorAdj.Contrast, w);
            LerpOptional(ref acc.ColorFilter, colorAdj.ColorFilter, w);
            LerpOptional(ref acc.HueShift, colorAdj.HueShift, w);
            LerpOptional(ref acc.Saturation, colorAdj.Saturation, w);
        }

        if (volume.ShadowSettings is { } sh)
        {
            if (sh.InterCascadeBorders.HasValue) acc.ShadowInterCascadeBorders = sh.InterCascadeBorders.Value;
            LerpOptional(ref acc.ShadowMaxDistance, sh.MaxShadowDistance, w);
            LerpOptional(ref acc.ShadowDirectionalTransmissionMultiplier, sh.DirectionalTransmissionMultiplier, w);
            if (sh.CascadeShadowSplitCount.HasValue)
            {
                int targetCount = Math.Clamp(sh.CascadeShadowSplitCount.Value, 1, 4);
                acc.ShadowCascadeSplitCount = Math.Clamp((int)float.Lerp(acc.ShadowCascadeSplitCount, targetCount, w), 1, 4);
            }
            LerpOptional(ref acc.ShadowCascadeSplit0, sh.CascadeShadowSplit0, w);
            LerpOptional(ref acc.ShadowCascadeSplit1, sh.CascadeShadowSplit1, w);
            LerpOptional(ref acc.ShadowCascadeSplit2, sh.CascadeShadowSplit2, w);
            LerpOptional(ref acc.ShadowCascadeBorder0, sh.CascadeShadowBorder0, w);
            LerpOptional(ref acc.ShadowCascadeBorder1, sh.CascadeShadowBorder1, w);
            LerpOptional(ref acc.ShadowCascadeBorder2, sh.CascadeShadowBorder2, w);
            LerpOptional(ref acc.ShadowCascadeBorder3, sh.CascadeShadowBorder3, w);
        }

        if (volume.Fog is { } fog)
        {
            if (fog.Enabled.HasValue) acc.FogEnabled = fog.Enabled.Value;
            if (fog.ColorMode.HasValue) acc.FogColorMode = fog.ColorMode.Value;
            LerpOptional(ref acc.FogColorLinear, fog.ColorLinear, w);
            LerpOptional(ref acc.FogTintLinear, fog.TintLinear, w);
            LerpOptional(ref acc.FogMaxDistance, fog.MaxFogDistance, w);
            LerpOptional(ref acc.FogMipMaxMip, fog.MipFogMaxMip, w);
            LerpOptional(ref acc.FogMipNear, fog.MipFogNear, w);
            LerpOptional(ref acc.FogMipFar, fog.MipFogFar, w);
            LerpOptional(ref acc.FogBaseHeight, fog.BaseHeight, w);
            LerpOptional(ref acc.FogMaximumHeight, fog.MaximumHeight, w);
            EvaluatedAdvancedVolumetricFog.BlendDistanceParameter(ref acc.FogMeanFreePath, fog.MeanFreePath, w);
            if (fog.EnableVolumetricFog.HasValue) acc.FogEnableVolumetric = fog.EnableVolumetricFog.Value;
            LerpOptional(ref acc.FogAlbedoLinear, fog.AlbedoLinear, w);
            LerpOptional(ref acc.FogAnisotropy, fog.Anisotropy, w);
            EvaluatedAdvancedVolumetricFog.BlendDistanceParameter(ref acc.FogDepthExtent, fog.DepthExtent, w);
            LerpOptional(ref acc.FogSliceDistributionUniformity, fog.SliceDistributionUniformity, w);
            LerpOptional(ref acc.FogGlobalLightProbeDimmer, fog.GlobalLightProbeDimmer, w);
            if (fog.FogControlMode.HasValue) acc.FogControlMode = fog.FogControlMode.Value;
            LerpOptional(ref acc.FogScreenPercentage, fog.ScreenResolutionPercentage, w);
            if (fog.VolumeSliceCount.HasValue)
                acc.FogSliceCount = (int)float.Lerp(acc.FogSliceCount, fog.VolumeSliceCount.Value, w);
            LerpOptional(ref acc.FogBudget, fog.VolumetricFogBudget, w);
            LerpOptional(ref acc.FogResolutionDepthRatio, fog.ResolutionDepthRatio, w);
            if (fog.DirectionalLightsOnly.HasValue) acc.FogDirectionalLightsOnly = fog.DirectionalLightsOnly.Value;
        }

        if (volume.Bloom is { } bloom)
        {
            LerpOptional(ref acc.BloomThreshold, bloom.Threshold, w);
            // HDRP stores intensity as a ClampedFloatParameter. Blend its value before converting to radiance.
            if (bloom.Intensity is { } intensity)
                LerpOptional(ref acc.BloomIntensity, Math.Clamp(intensity, 0f, 1f), w);
            LerpOptional(ref acc.BloomScatter, bloom.Scatter, w);
            LerpOptional(ref acc.BloomTintLinear, bloom.TintLinear, w);
            LerpOptional(ref acc.BloomDirtIntensity, bloom.DirtIntensity, w);
            if (bloom.DirtTexture.HasValue) acc.BloomDirtTexture = bloom.DirtTexture.Value;
            if (bloom.HighQualityFiltering.HasValue) acc.BloomHighQualityFiltering = bloom.HighQualityFiltering.Value;
            LerpOptional(ref acc.BloomSoftKnee, bloom.SoftKnee, w);
            LerpOptional(ref acc.BloomDiffusion, bloom.Diffusion, w);
            LerpOptional(ref acc.BloomAnamorphicRatio, bloom.AnamorphicRatio, w);
        }

        if (volume.Vignette is { } vig)
        {
            if (vig.Mode.HasValue) acc.VignetteMode = vig.Mode.Value;
            LerpOptional(ref acc.VignetteColorLinear, vig.ColorLinear, w);
            LerpOptional(ref acc.VignetteCenter, vig.Center, w);
            LerpOptional(ref acc.VignetteIntensity, vig.Intensity, w);
            LerpOptional(ref acc.VignetteSmoothness, vig.Smoothness, w);
            LerpOptional(ref acc.VignetteRoundness, vig.Roundness, w);
            if (vig.Rounded.HasValue) acc.VignetteRounded = vig.Rounded.Value;
            LerpOptional(ref acc.VignetteOpacity, vig.Opacity, w);
            if (vig.MaskTexture.HasValue) acc.VignetteMaskTexture = vig.MaskTexture.Value;
        }

        if (volume.AmbientOcclusion is { } ao)
        {
            LerpOptional(ref acc.AoIntensity, ao.Intensity, w);
            LerpOptional(ref acc.AoDirectLightingStrength, ao.DirectLightingStrength, w);
            LerpOptional(ref acc.AoRadius, ao.Radius, w);
            LerpOptional(ref acc.AoSpecularOcclusion, ao.SpecularOcclusion, w);
            if (ao.StepCount.HasValue)
                acc.AoStepCount = Math.Max(1, (int)float.Lerp(acc.AoStepCount, ao.StepCount.Value, w));
            if (ao.MaximumRadiusInPixels.HasValue)
                acc.AoMaxRadiusPx = Math.Max(1, (int)float.Lerp(acc.AoMaxRadiusPx, ao.MaximumRadiusInPixels.Value, w));
            if (ao.Source.HasValue) acc.AoSource = ao.Source.Value;
            if (ao.Downsample.HasValue) acc.AoDownsample = ao.Downsample.Value;
            if (ao.Quality.HasValue) acc.AoQuality = ao.Quality.Value;
            if (ao.UseGtao.HasValue) acc.AoUseGtao = ao.UseGtao.Value;
        }

        if (volume.ContactShadows is { } cs)
        {
            if (cs.Enable.HasValue) acc.ContactShadowsEnable = cs.Enable.Value;
            LerpOptional(ref acc.ContactShadowsLength, cs.Length, w);
            LerpOptional(ref acc.ContactShadowsOpacity, cs.Opacity, w);
            LerpOptional(ref acc.ContactShadowsDistanceScaleFactor, cs.DistanceScaleFactor, w);
            LerpOptional(ref acc.ContactShadowsMaxDistance, cs.MaxDistance, w);
            LerpOptional(ref acc.ContactShadowsMinDistance, cs.MinDistance, w);
            LerpOptional(ref acc.ContactShadowsFadeDistance, cs.FadeDistance, w);
            LerpOptional(ref acc.ContactShadowsFadeInDistance, cs.FadeInDistance, w);
            LerpOptional(ref acc.ContactShadowsRayBias, cs.RayBias, w);
            LerpOptional(ref acc.ContactShadowsThicknessScale, cs.ThicknessScale, w);
            if (cs.SampleCount.HasValue)
                acc.ContactShadowsSampleCount = Math.Max(1, (int)float.Lerp(acc.ContactShadowsSampleCount, cs.SampleCount.Value, w));
        }

        if (volume.WhiteBalance is { HasAnyOverride: true } wb)
        {
            acc.HasWhiteBalance = true;
            LerpOptional(ref acc.WbTemperature, wb.Temperature, w);
            LerpOptional(ref acc.WbTint, wb.Tint, w);
        }

        if (volume.LiftGammaGain is { HasAnyOverride: true } lgg)
        {
            acc.HasLiftGammaGain = true;
            LerpOptional(ref acc.LggLift, lgg.Lift, w);
            LerpOptional(ref acc.LggGamma, lgg.Gamma, w);
            LerpOptional(ref acc.LggGain, lgg.Gain, w);
        }

        if (volume.ShadowsMidtonesHighlights is { HasAnyOverride: true } smh)
        {
            acc.HasShadowsMidtonesHighlights = true;
            LerpOptional(ref acc.SmhShadows, smh.Shadows, w);
            LerpOptional(ref acc.SmhMidtones, smh.Midtones, w);
            LerpOptional(ref acc.SmhHighlights, smh.Highlights, w);
            LerpOptional(ref acc.SmhShadowsStart, smh.ShadowsStart, w);
            LerpOptional(ref acc.SmhShadowsEnd, smh.ShadowsEnd, w);
            LerpOptional(ref acc.SmhHighlightsStart, smh.HighlightsStart, w);
            LerpOptional(ref acc.SmhHighlightsEnd, smh.HighlightsEnd, w);
        }

        if (volume.ScreenSpaceReflection is { HasAnyOverride: true } ssr)
        {
            acc.HasSsr = true;
            if (ssr.Enabled.HasValue) acc.SsrEnabled = ssr.Enabled.Value;
            if (ssr.Algorithm.HasValue) acc.SsrAlgorithm = ssr.Algorithm.Value;
            LerpOptional(ref acc.SsrMinSmoothness, ssr.MinSmoothness, w);
            LerpOptional(ref acc.SsrSmoothnessFadeStart, ssr.SmoothnessFadeStart, w);
            if (ssr.MaxRaySteps.HasValue)
                acc.SsrMaxRaySteps = Math.Max(1, (int)float.Lerp(acc.SsrMaxRaySteps, ssr.MaxRaySteps.Value, w));
            LerpOptional(ref acc.SsrScreenFadeDistance, ssr.ScreenFadeDistance, w);
            LerpOptional(ref acc.SsrObjectThickness, ssr.ObjectThickness, w);
        }

        if (volume.MicroShadows is { HasAnyOverride: true } ms)
        {
            acc.HasMicroShadows = true;
            if (ms.Enable.HasValue) acc.MicroShadowsEnable = ms.Enable.Value;
            LerpOptional(ref acc.MicroShadowsOpacity, ms.Opacity, w);
        }

        if (volume.GlobalIllumination is { HasAnyOverride: true } gi)
        {
            acc.HasGlobalIllumination = true;
            if (gi.Enable.HasValue) acc.GiEnable = gi.Enable.Value;
            if (gi.RaySteps.HasValue)
                acc.GiRaySteps = Math.Max(1, (int)float.Lerp(acc.GiRaySteps, gi.RaySteps.Value, w));
            LerpOptional(ref acc.GiMaxRayDistance, gi.MaxRayDistance, w);
            LerpOptional(ref acc.GiDepthBufferThickness, gi.DepthBufferThickness, w);
            if (gi.FullResolution.HasValue) acc.GiFullResolution = gi.FullResolution.Value;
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
            float LerpCh(float cur, float? tgt) => tgt is { } tv && float.IsFinite(tv) ? float.Lerp(cur, tv, w) : cur;
            acc.ChannelMixer = new Scene3DChannelMixerState(
                new Vec3(LerpCh(prev.RedOut.X, cm.RedOutRedIn), LerpCh(prev.RedOut.Y, cm.RedOutGreenIn), LerpCh(prev.RedOut.Z, cm.RedOutBlueIn)),
                new Vec3(LerpCh(prev.GreenOut.X, cm.GreenOutRedIn), LerpCh(prev.GreenOut.Y, cm.GreenOutGreenIn), LerpCh(prev.GreenOut.Z, cm.GreenOutBlueIn)),
                new Vec3(LerpCh(prev.BlueOut.X, cm.BlueOutRedIn), LerpCh(prev.BlueOut.Y, cm.BlueOutGreenIn), LerpCh(prev.BlueOut.Z, cm.BlueOutBlueIn)));
        }

        if (volume.ColorLookup is { HasAnyOverride: true } lut)
        {
            var prev = acc.ColorLookup ?? Scene3DColorLookupState.Default;
            acc.ColorLookup = new Scene3DColorLookupState(
                lut.Texture.HasValue ? lut.Texture.Value : prev.Texture,
                lut.Contribution is { } lc && float.IsFinite(lc) ? float.Lerp(prev.Contribution, lc, w) : prev.Contribution,
                lut.IsLogHdr.HasValue ? lut.IsLogHdr.Value : prev.IsLogHdr,
                lut.Is3D.HasValue ? lut.Is3D.Value : prev.Is3D);
        }

        if (volume.SplitToning is { HasAnyOverride: true } st)
        {
            var prev = acc.SplitToning ?? Scene3DSplitToningState.Default;
            acc.SplitToning = new Scene3DSplitToningState(
                st.ShadowsColor is { } ss ? Vec3.Lerp(prev.ShadowsColor, ss, w) : prev.ShadowsColor,
                st.HighlightsColor is { } hh ? Vec3.Lerp(prev.HighlightsColor, hh, w) : prev.HighlightsColor,
                st.Balance is { } sb && float.IsFinite(sb) ? float.Lerp(prev.Balance, sb, w) : prev.Balance);
        }

        if (volume.PaniniProjection is { HasAnyOverride: true } pp)
        {
            var prev = acc.PaniniProjection ?? Scene3DPaniniProjectionState.Default;
            acc.PaniniProjection = new Scene3DPaniniProjectionState(
                pp.Distance is { } pd && float.IsFinite(pd) ? float.Lerp(prev.Distance, pd, w) : prev.Distance,
                pp.CropToFit is { } pc && float.IsFinite(pc) ? float.Lerp(prev.CropToFit, pc, w) : prev.CropToFit);
        }

        if (volume.DepthOfField is { HasAnyOverride: true } df)
        {
            var prev = acc.DepthOfField ?? Scene3DDofState.Default;
            float Lf(float cur, float? tgt) => tgt is { } tv && float.IsFinite(tv) ? float.Lerp(cur, tv, w) : cur;
            acc.DepthOfField = new Scene3DDofState(
                df.Mode.HasValue ? df.Mode.Value : prev.Mode,
                Lf(prev.GaussianStart, df.GaussianStart),
                Lf(prev.GaussianEnd, df.GaussianEnd),
                Lf(prev.GaussianMaxRadius, df.GaussianMaxRadius),
                Lf(prev.FocusDistance, df.FocusDistance),
                Lf(prev.FocalLength, df.FocalLength),
                Lf(prev.Aperture, df.Aperture),
                Lf(prev.NearFocusStart, df.NearFocusStart),
                Lf(prev.NearFocusEnd, df.NearFocusEnd),
                Lf(prev.FarFocusStart, df.FarFocusStart),
                Lf(prev.FarFocusEnd, df.FarFocusEnd),
                Lf(prev.NearMaxBlur, df.NearMaxBlur),
                Lf(prev.FarMaxBlur, df.FarMaxBlur),
                df.BladeCount.HasValue ? Math.Max(3, (int)float.Lerp(prev.BladeCount, df.BladeCount.Value, w)) : prev.BladeCount,
                Lf(prev.BladeCurvature, df.BladeCurvature),
                Lf(prev.BladeRotation, df.BladeRotation),
                df.HighQualitySampling.HasValue ? df.HighQualitySampling.Value : prev.HighQualitySampling);
        }

        if (volume.MotionBlur is { HasAnyOverride: true } mb)
        {
            var prev = acc.MotionBlur ?? Scene3DMotionBlurState.Default;
            float Lf(float cur, float? tgt) => tgt is { } tv && float.IsFinite(tv) ? float.Lerp(cur, tv, w) : cur;
            acc.MotionBlur = new Scene3DMotionBlurState(
                Lf(prev.Intensity, mb.Intensity),
                Lf(prev.Clamp, mb.Clamp),
                Lf(prev.MinimumVelocity, mb.MinimumVelocity),
                Lf(prev.MaximumVelocity, mb.MaximumVelocity),
                Lf(prev.ShutterAngle, mb.ShutterAngle),
                mb.Quality.HasValue ? mb.Quality.Value : prev.Quality,
                mb.SampleCount.HasValue ? Math.Max(1, (int)float.Lerp(prev.SampleCount, mb.SampleCount.Value, w)) : prev.SampleCount);
        }

        if (volume.ChromaticAberration is { HasAnyOverride: true } ca)
        {
            var prev = acc.ChromaticAberration ?? Scene3DChromaticAberrationState.Default;
            acc.ChromaticAberration = new Scene3DChromaticAberrationState(
                ca.Intensity is { } ci && float.IsFinite(ci) ? float.Lerp(prev.Intensity, ci, w) : prev.Intensity,
                ca.SpectralLut.HasValue ? ca.SpectralLut.Value : prev.SpectralLut,
                ca.MaxSamples.HasValue ? Math.Max(1, (int)float.Lerp(prev.MaxSamples, ca.MaxSamples.Value, w)) : prev.MaxSamples);
        }

        if (volume.LensDistortion is { HasAnyOverride: true } ld)
        {
            var prev = acc.LensDistortion ?? Scene3DLensDistortionState.Default;
            float Lf(float cur, float? tgt) => tgt is { } tv && float.IsFinite(tv) ? float.Lerp(cur, tv, w) : cur;
            acc.LensDistortion = new Scene3DLensDistortionState(
                Lf(prev.Intensity, ld.Intensity),
                Lf(prev.XMultiplier, ld.XMultiplier),
                Lf(prev.YMultiplier, ld.YMultiplier),
                ld.Center is { } lc ? Vec2.Lerp(prev.Center, lc, w) : prev.Center,
                Lf(prev.Scale, ld.Scale));
        }

        if (volume.FilmGrain is { HasAnyOverride: true } fg)
        {
            var prev = acc.FilmGrain ?? Scene3DFilmGrainState.Default;
            float Lf(float cur, float? tgt) => tgt is { } tv && float.IsFinite(tv) ? float.Lerp(cur, tv, w) : cur;
            acc.FilmGrain = new Scene3DFilmGrainState(
                fg.LookupType.HasValue ? fg.LookupType.Value : prev.LookupType,
                Lf(prev.Intensity, fg.Intensity),
                Lf(prev.Response, fg.Response),
                fg.CustomTexture.HasValue ? fg.CustomTexture.Value : prev.CustomTexture,
                Lf(prev.Size, fg.Size),
                fg.Colored.HasValue ? fg.Colored.Value : prev.Colored);
        }
    }

    private static Scene3DHdrpExposureCurvePoint[] LerpExposureCurve(
        Scene3DHdrpExposureCurvePoint[]? current,
        IReadOnlyList<Scene3DHdrpExposureCurvePoint> target,
        float w)
    {
        var sortedTarget = CloneSortedCurve(target);
        if (current is not { Length: > 0 } || w >= 1f)
        {
            return sortedTarget;
        }
        if (w <= 0f)
        {
            return current;
        }

        var times = new List<float>(current.Length + sortedTarget.Length);
        for (int i = 0; i < current.Length; i++) times.Add(current[i].Time);
        for (int i = 0; i < sortedTarget.Length; i++) times.Add(sortedTarget[i].Time);
        times.Sort();

        var blended = new List<Scene3DHdrpExposureCurvePoint>(times.Count);
        for (int i = 0; i < times.Count; i++)
        {
            float t = times[i];
            if (blended.Count > 0 && MathF.Abs(t - blended[^1].Time) <= 1e-5f) continue;
            float a = EvaluatedHdrpExposure.EvaluateExposureCurve(current, t);
            float b = EvaluatedHdrpExposure.EvaluateExposureCurve(sortedTarget, t);
            blended.Add(new Scene3DHdrpExposureCurvePoint(t, float.Lerp(a, b, w)));
        }
        return blended.ToArray();
    }

    private static Scene3DHdrpExposureCurvePoint[] CloneSortedCurve(IReadOnlyList<Scene3DHdrpExposureCurvePoint> source)
    {
        var arr = new Scene3DHdrpExposureCurvePoint[source.Count];
        bool sorted = true;
        for (int i = 0; i < source.Count; i++)
        {
            var pt = source[i];
            float t = float.IsFinite(pt.Time) ? pt.Time : 0f;
            float v = float.IsFinite(pt.Value) ? pt.Value : 0f;
            arr[i] = new Scene3DHdrpExposureCurvePoint(t, v);
            if (i > 0 && t < arr[i - 1].Time) sorted = false;
        }
        if (!sorted)
        {
            Array.Sort(arr, static (a, b) => a.Time.CompareTo(b.Time));
        }
        return arr;
    }

    private static void ApplySkyBase(in Scene3DHdrpSkyBaseOverride ov, float w, ref SkyBaseAccumulator target)
    {
        LerpOptional(ref target.Rotation, ov.Rotation, w);
        if (ov.IntensityMode.HasValue) target.IntensityMode = ov.IntensityMode.Value;
        LerpOptional(ref target.Exposure, ov.Exposure, w);
        LerpOptional(ref target.Multiplier, ov.Multiplier, w);
        if (ov.UpperHemisphereLuxValue.HasValue && float.IsFinite(ov.UpperHemisphereLuxValue.Value) && ov.UpperHemisphereLuxValue.Value > 0f)
        {
            if (!target.HasUpperHemisphereLuxOverride && w > 0f)
            {
                target.UpperHemisphereLuxValue = ov.UpperHemisphereLuxValue.Value;
                target.HasUpperHemisphereLuxOverride = true;
            }
            else
            {
                target.UpperHemisphereLuxValue = float.Lerp(target.UpperHemisphereLuxValue, ov.UpperHemisphereLuxValue.Value, w);
            }
        }
        LerpOptional(ref target.DesiredLuxValue, ov.DesiredLuxValue, w);
    }

    private static void LerpOptional(ref float current, float? target, float w)
    {
        if (target.HasValue && float.IsFinite(target.Value))
        {
            current = float.Lerp(current, target.Value, w);
        }
    }

    private static void LerpOptional(ref Vec2 current, Vec2? target, float w)
    {
        if (target is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y))
        {
            current = Vec2.Lerp(current, v, w);
        }
    }

    private static void LerpOptional(ref Vec3 current, Vec3? target, float w)
    {
        if (target is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z))
        {
            current = Vec3.Lerp(current, v, w);
        }
    }

    private static void LerpOptional(ref System.Numerics.Vector4 current, System.Numerics.Vector4? target, float w)
    {
        if (target is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W))
        {
            current = System.Numerics.Vector4.Lerp(current, v, w);
        }
    }

    private struct SkyBaseAccumulator
    {
        public float Rotation;
        public Scene3DHdrpSkyIntensityMode IntensityMode;
        public float Exposure;
        public float Multiplier;
        public float UpperHemisphereLuxValue;
        public bool HasUpperHemisphereLuxOverride;
        public float DesiredLuxValue;

        public static SkyBaseAccumulator CreateDefaults() => new()
        {
            Rotation = 0f,
            IntensityMode = Scene3DHdrpSkyIntensityMode.Exposure,
            Exposure = 0f,
            Multiplier = 1f,
            UpperHemisphereLuxValue = DefaultUpperHemisphereLuxValue,
            HasUpperHemisphereLuxOverride = false,
            DesiredLuxValue = DefaultUpperHemisphereLuxValue
        };

        public readonly EvaluatedHdrpSkyBase Build()
        {
            float effectiveUpperLux = IntensityMode == Scene3DHdrpSkyIntensityMode.Lux && !HasUpperHemisphereLuxOverride
                ? DefaultUpperHemisphereLuxValue
                : UpperHemisphereLuxValue;
            return new(
                Rotation,
                IntensityMode,
                Exposure,
                Multiplier,
                effectiveUpperLux,
                DesiredLuxValue,
                ComputeSkyIntensityMultiplier(IntensityMode, Exposure, Multiplier, effectiveUpperLux, DesiredLuxValue));
        }
    }

    private struct VolumeAccumulator
    {
        public Scene3DHdrpSkyType SkyType;
        public Scene3DHdrpSkyAmbientMode SkyAmbientMode;

        public SkyBaseAccumulator HdriSkyBase;
        public Scene3DAssetRef HdriCubemap;

        public SkyBaseAccumulator PbsSkyBase;
        public Scene3DHdrpPhysicallyBasedSkyModel PbsModelType;
        public float PbsAirDensityR;
        public float PbsAirDensityG;
        public float PbsAirDensityB;
        public Vec3 PbsAirTint;
        public float PbsAerosolDensity;
        public Vec3 PbsAerosolTint;
        public float PbsAerosolAnisotropy;
        public Vec3 PbsGroundTint;
        public Vec3 PbsHorizonTint;
        public Vec3 PbsZenithTint;
        public float PbsHorizonZenithShift;
        public float PbsColorSaturation;
        public float PbsSpaceEmissionMultiplier;
        public float PbsGroundEmissionMultiplier;

        public SkyBaseAccumulator GradSkyBase;
        public Vec3 GradTop;
        public Vec3 GradMiddle;
        public Vec3 GradBottom;
        public float GradDiffusion;

        public float IndirectDiffuseMultiplier;
        public uint IndirectDiffuseLayers;
        public float ReflectionLightingMultiplier;
        public uint ReflectionLayers;
        public float ReflectionProbeIntensityMultiplier;

        public Scene3DHdrpExposureMode ExposureMode;
        public float FixedExposure;
        public float Compensation;
        public float LimitMin;
        public float LimitMax;
        public bool HasLimitOverrides;
        public bool HasExposureOverride;
        public int ExposureMeteringMode;
        public int ExposureAdaptationMode;
        public float ExposureSpeedDarkToLight;
        public float ExposureSpeedLightToDark;
        public float ExposureHistogramLowPercent;
        public float ExposureHistogramHighPercent;
        public int ExposureTargetMidGray;
        public Vec2 ExposureProceduralCenter;
        public Vec2 ExposureProceduralRadii;
        public float ExposureProceduralSoftness;
        public Scene3DHdrpExposureCurvePoint[]? ExposureCurveMap;
        public Scene3DHdrpExposureCurvePoint[]? ExposureLimitMinCurveMap;
        public Scene3DHdrpExposureCurvePoint[]? ExposureLimitMaxCurveMap;
        public Scene3DAssetRef ExposureWeightTextureMask;
        public int ExposureLuminanceSource;
        public bool ExposureHistogramUseCurveRemapping;
        public bool ExposureCenterAroundTarget;

        public Scene3DHdrpTonemappingMode TonemappingMode;
        public Scene3DTonemappingCustomParams? TonemappingCustom;

        public float PostExposure;
        public float Contrast;
        public Vec3 ColorFilter;
        public float HueShift;
        public float Saturation;

        public bool ShadowInterCascadeBorders;
        public float ShadowMaxDistance;
        public float ShadowDirectionalTransmissionMultiplier;
        public int ShadowCascadeSplitCount;
        public float ShadowCascadeSplit0;
        public float ShadowCascadeSplit1;
        public float ShadowCascadeSplit2;
        public float ShadowCascadeBorder0;
        public float ShadowCascadeBorder1;
        public float ShadowCascadeBorder2;
        public float ShadowCascadeBorder3;

        public bool FogEnabled;
        public int FogColorMode;
        public Vec3 FogColorLinear;
        public Vec3 FogTintLinear;
        public float FogMaxDistance;
        public float FogMipMaxMip;
        public float FogMipNear;
        public float FogMipFar;
        public float FogBaseHeight;
        public float FogMaximumHeight;
        public float FogMeanFreePath;
        public bool FogEnableVolumetric;
        public Vec3 FogAlbedoLinear;
        public float FogAnisotropy;
        public float FogDepthExtent;
        public float FogSliceDistributionUniformity;
        public float FogGlobalLightProbeDimmer;
        public int FogControlMode;
        public float FogScreenPercentage;
        public int FogSliceCount;
        public float FogBudget;
        public float FogResolutionDepthRatio;
        public bool FogDirectionalLightsOnly;

        public float BloomThreshold;
        public float BloomIntensity;
        public float BloomScatter;
        public Vec3 BloomTintLinear;
        public float BloomDirtIntensity;
        public Scene3DAssetRef BloomDirtTexture;
        public bool BloomHighQualityFiltering;
        public float BloomSoftKnee;
        public float BloomDiffusion;
        public float BloomAnamorphicRatio;

        public int VignetteMode;
        public Vec3 VignetteColorLinear;
        public Vec2 VignetteCenter;
        public float VignetteIntensity;
        public float VignetteSmoothness;
        public float VignetteRoundness;
        public bool VignetteRounded;
        public float VignetteOpacity;
        public Scene3DAssetRef VignetteMaskTexture;

        public float AoIntensity;
        public float AoDirectLightingStrength;
        public float AoRadius;
        public float AoSpecularOcclusion;
        public int AoStepCount;
        public int AoMaxRadiusPx;
        public int AoSource;
        public bool AoDownsample;
        public int AoQuality;
        public bool AoUseGtao;

        public bool ContactShadowsEnable;
        public float ContactShadowsLength;
        public float ContactShadowsOpacity;
        public float ContactShadowsDistanceScaleFactor;
        public float ContactShadowsMaxDistance;
        public float ContactShadowsMinDistance;
        public float ContactShadowsFadeDistance;
        public float ContactShadowsFadeInDistance;
        public float ContactShadowsRayBias;
        public float ContactShadowsThicknessScale;
        public int ContactShadowsSampleCount;

        public bool HasWhiteBalance;
        public float WbTemperature;
        public float WbTint;

        public bool HasLiftGammaGain;
        public System.Numerics.Vector4 LggLift;
        public System.Numerics.Vector4 LggGamma;
        public System.Numerics.Vector4 LggGain;

        public bool HasShadowsMidtonesHighlights;
        public System.Numerics.Vector4 SmhShadows;
        public System.Numerics.Vector4 SmhMidtones;
        public System.Numerics.Vector4 SmhHighlights;
        public float SmhShadowsStart;
        public float SmhShadowsEnd;
        public float SmhHighlightsStart;
        public float SmhHighlightsEnd;

        public bool HasSsr;
        public bool SsrEnabled;
        public int SsrAlgorithm;
        public float SsrMinSmoothness;
        public float SsrSmoothnessFadeStart;
        public int SsrMaxRaySteps;
        public float SsrScreenFadeDistance;
        public float SsrObjectThickness;

        public bool HasMicroShadows;
        public bool MicroShadowsEnable;
        public float MicroShadowsOpacity;

        public bool HasGlobalIllumination;
        public bool GiEnable;
        public int GiRaySteps;
        public float GiMaxRayDistance;
        public float GiDepthBufferThickness;
        public bool GiFullResolution;

        public Scene3DColorCurvesState? ColorCurves;
        public Scene3DChannelMixerState? ChannelMixer;
        public Scene3DColorLookupState? ColorLookup;
        public Scene3DSplitToningState? SplitToning;
        public Scene3DPaniniProjectionState? PaniniProjection;
        public Scene3DDofState? DepthOfField;
        public Scene3DMotionBlurState? MotionBlur;
        public Scene3DChromaticAberrationState? ChromaticAberration;
        public Scene3DLensDistortionState? LensDistortion;
        public Scene3DFilmGrainState? FilmGrain;

        public static VolumeAccumulator CreateDefaults() => new()
        {
            SkyType = Scene3DHdrpSkyType.None,
            SkyAmbientMode = Scene3DHdrpSkyAmbientMode.Dynamic,

            HdriSkyBase = SkyBaseAccumulator.CreateDefaults(),
            HdriCubemap = Scene3DAssetRef.Empty,

            PbsSkyBase = SkyBaseAccumulator.CreateDefaults(),
            PbsModelType = Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple,
            PbsAirDensityR = 0.05976f,
            PbsAirDensityG = 0.1394f,
            PbsAirDensityB = 0.331f,
            PbsAirTint = Vec3.One,
            PbsAerosolDensity = 0.5f,
            PbsAerosolTint = DefaultAerosolTint,
            PbsAerosolAnisotropy = 0.8f,
            PbsGroundTint = DefaultGroundTint,
            PbsHorizonTint = Vec3.One,
            PbsZenithTint = Vec3.One,
            PbsHorizonZenithShift = 0f,
            PbsColorSaturation = 1f,
            PbsSpaceEmissionMultiplier = 1f,
            PbsGroundEmissionMultiplier = 1f,

            GradSkyBase = SkyBaseAccumulator.CreateDefaults(),
            GradTop = DefaultGradientTop,
            GradMiddle = DefaultGradientMiddle,
            GradBottom = DefaultGradientBottom,
            GradDiffusion = 1f,

            IndirectDiffuseMultiplier = 1f,
            IndirectDiffuseLayers = 255u,
            ReflectionLightingMultiplier = 1f,
            ReflectionLayers = 255u,
            ReflectionProbeIntensityMultiplier = 1f,

            ExposureMode = Scene3DHdrpExposureMode.Fixed,
            FixedExposure = 0f,
            Compensation = 0f,
            LimitMin = -1f,
            LimitMax = 14f,
            HasLimitOverrides = false,
            ExposureMeteringMode = 2,
            ExposureAdaptationMode = 1,
            ExposureSpeedDarkToLight = 3f,
            ExposureSpeedLightToDark = 1f,
            ExposureHistogramLowPercent = 40f,
            ExposureHistogramHighPercent = 90f,
            ExposureTargetMidGray = 0,
            ExposureProceduralCenter = new Vec2(0.5f, 0.5f),
            ExposureProceduralRadii = new Vec2(0.3f, 0.3f),
            ExposureProceduralSoftness = 0.5f,

            TonemappingMode = Scene3DHdrpTonemappingMode.None,

            PostExposure = 0f,
            Contrast = 0f,
            ColorFilter = Vec3.One,
            HueShift = 0f,
            Saturation = 0f,

            ShadowInterCascadeBorders = true,
            ShadowMaxDistance = 500f,
            ShadowDirectionalTransmissionMultiplier = 1f,
            ShadowCascadeSplitCount = 4,
            ShadowCascadeSplit0 = 0.05f,
            ShadowCascadeSplit1 = 0.15f,
            ShadowCascadeSplit2 = 0.3f,
            ShadowCascadeBorder0 = 0.2f,
            ShadowCascadeBorder1 = 0.2f,
            ShadowCascadeBorder2 = 0.2f,
            ShadowCascadeBorder3 = 0.2f,

            FogEnabled = false,
            FogColorMode = 1,
            FogColorLinear = new Vec3(0.5f, 0.5f, 0.5f),
            FogTintLinear = Vec3.One,
            FogMaxDistance = 5000f,
            FogMipMaxMip = 0.5f,
            FogMipNear = 0f,
            FogMipFar = 1000f,
            FogBaseHeight = 0f,
            FogMaximumHeight = 50f,
            FogMeanFreePath = 400f,
            FogEnableVolumetric = false,
            FogAlbedoLinear = Vec3.One,
            FogAnisotropy = 0f,
            FogDepthExtent = 64f,
            FogSliceDistributionUniformity = 0.75f,
            FogGlobalLightProbeDimmer = 1f,
            FogScreenPercentage = 12.5f,
            FogSliceCount = 64,
            FogBudget = 0.25f,
            FogResolutionDepthRatio = 0.5f,

            BloomThreshold = 0f,
            BloomIntensity = 0f,
            BloomScatter = 0.7f,
            BloomTintLinear = Vec3.One,
            BloomDirtIntensity = 0f,
            BloomSoftKnee = 0.5f,
            BloomDiffusion = 7f,

            VignetteMode = 0,
            VignetteColorLinear = Vec3.Zero,
            VignetteCenter = new Vec2(0.5f, 0.5f),
            VignetteIntensity = 0f,
            VignetteSmoothness = 0.2f,
            VignetteRoundness = 1f,
            VignetteRounded = false,
            VignetteOpacity = 1f,

            AoIntensity = 0f,
            AoDirectLightingStrength = 0f,
            AoRadius = 2.0f,
            AoSpecularOcclusion = 0.5f,
            AoStepCount = 6,
            AoMaxRadiusPx = 40,
            AoDownsample = true,
            AoQuality = 1,

            ContactShadowsEnable = false,
            ContactShadowsLength = 0.15f,
            ContactShadowsOpacity = 1f,
            ContactShadowsDistanceScaleFactor = 0.5f,
            ContactShadowsMaxDistance = 50f,
            ContactShadowsMinDistance = 0f,
            ContactShadowsFadeDistance = 5f,
            ContactShadowsFadeInDistance = 0f,
            ContactShadowsRayBias = 0.2f,
            ContactShadowsThicknessScale = 0.15f,
            ContactShadowsSampleCount = 10,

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

            SsrMinSmoothness = 0.9f,
            SsrSmoothnessFadeStart = 0.9f,
            SsrMaxRaySteps = 32,
            SsrScreenFadeDistance = 0.1f,
            SsrObjectThickness = 0.01f,

            MicroShadowsOpacity = 1f,

            GiRaySteps = 32,
            GiMaxRayDistance = 50f,
            GiDepthBufferThickness = 0.1f
        };

        public readonly EvaluatedHdrpVolumeState Build(float lensAttenuation, Scene3DCameraInfo? camera)
        {
            float lo = MathF.Min(LimitMin, LimitMax);
            float hi = MathF.Max(LimitMin, LimitMax);
            float ev100;
            switch (ExposureMode)
            {
                case Scene3DHdrpExposureMode.Fixed:
                    ev100 = FixedExposure - Compensation;
                    break;
                case Scene3DHdrpExposureMode.Automatic:
                case Scene3DHdrpExposureMode.AutomaticHistogram:
                    ev100 = 0.5f * (lo + hi) - Compensation;
                    break;
                case Scene3DHdrpExposureMode.UsePhysicalCamera:
                {
                    float aperture = DefaultPhysicalAperture;
                    float shutter = DefaultPhysicalShutterSpeed;
                    float iso = DefaultPhysicalIso;
                    if (camera?.Lens is { HasPhysicalExposure: true } lens)
                    {
                        if (float.IsFinite(lens.Aperture) && lens.Aperture > 0f) aperture = lens.Aperture;
                        if (float.IsFinite(lens.ShutterSpeed) && lens.ShutterSpeed > 0f) shutter = lens.ShutterSpeed;
                        if (lens.Iso > 0) iso = lens.Iso;
                    }
                    float physicalEv100 = MathF.Log2((aperture * aperture / shutter) * (100f / iso));
                    ev100 = (HasLimitOverrides ? Math.Clamp(physicalEv100, lo, hi) : physicalEv100) - Compensation;
                    break;
                }
                case Scene3DHdrpExposureMode.CurveMapping:
                {
                    float baseEv = HasLimitOverrides ? Math.Clamp(FixedExposure, lo, hi) : 0f;
                    if (ExposureCurveMap is { Length: > 0 } curve)
                    {
                        float minEv = ExposureLimitMinCurveMap is { Length: > 0 } minC
                            ? EvaluatedHdrpExposure.EvaluateExposureCurve(minC, baseEv)
                            : lo;
                        float maxEv = ExposureLimitMaxCurveMap is { Length: > 0 } maxC
                            ? EvaluatedHdrpExposure.EvaluateExposureCurve(maxC, baseEv)
                            : hi;
                        float cLo = MathF.Min(minEv, maxEv);
                        float cHi = MathF.Max(minEv, maxEv);
                        float mapped = EvaluatedHdrpExposure.EvaluateExposureCurve(curve, baseEv);
                        ev100 = Math.Clamp(mapped, cLo, cHi) - Compensation;
                    }
                    else
                    {
                        ev100 = baseEv - Compensation;
                    }
                    break;
                }
                default:
                    ev100 = -Compensation;
                    break;
            }
            if (!float.IsFinite(ev100))
            {
                ev100 = 0f;
            }

            var (expMul, invExpMul) = ComputeExposureMultipliers(ev100, lensAttenuation);

            return new EvaluatedHdrpVolumeState(
                SkyType,
                SkyAmbientMode,
                new EvaluatedHdrpHdriSky(HdriSkyBase.Build(), HdriCubemap),
                new EvaluatedHdrpPhysicallyBasedSky(
                    PbsSkyBase.Build(),
                    PbsModelType,
                    PbsAirDensityR,
                    PbsAirDensityG,
                    PbsAirDensityB,
                    PbsAirTint,
                    PbsAerosolDensity,
                    PbsAerosolTint,
                    PbsAerosolAnisotropy,
                    PbsGroundTint,
                    PbsHorizonTint,
                    PbsZenithTint,
                    PbsHorizonZenithShift,
                    PbsColorSaturation,
                    PbsSpaceEmissionMultiplier,
                    PbsGroundEmissionMultiplier),
                new EvaluatedHdrpGradientSky(GradSkyBase.Build(), GradTop, GradMiddle, GradBottom, GradDiffusion),
                new EvaluatedHdrpIndirectLighting(
                    MathF.Max(0f, IndirectDiffuseMultiplier),
                    IndirectDiffuseLayers,
                    MathF.Max(0f, ReflectionLightingMultiplier),
                    ReflectionLayers,
                    MathF.Max(0f, ReflectionProbeIntensityMultiplier)),
                new EvaluatedHdrpExposure(
                    ExposureMode,
                    FixedExposure,
                    Compensation,
                    lo,
                    hi,
                    ev100,
                    lensAttenuation,
                    expMul,
                    invExpMul,
                    Math.Clamp(ExposureMeteringMode, 0, 4),
                    Math.Clamp(ExposureAdaptationMode, 0, 1),
                    float.IsFinite(ExposureSpeedDarkToLight) && ExposureSpeedDarkToLight > 0f ? ExposureSpeedDarkToLight : 0f,
                    float.IsFinite(ExposureSpeedLightToDark) && ExposureSpeedLightToDark > 0f ? ExposureSpeedLightToDark : 0f,
                    Math.Clamp(ExposureHistogramLowPercent, 0f, 100f),
                    Math.Clamp(ExposureHistogramHighPercent, 0f, 100f),
                    Math.Clamp(ExposureTargetMidGray, 0, 2),
                    ExposureProceduralCenter,
                    ExposureProceduralRadii,
                    Math.Clamp(ExposureProceduralSoftness, 0f, 1f))
                {
                    CurveMap = ExposureCurveMap,
                    LimitMinCurveMap = ExposureLimitMinCurveMap,
                    LimitMaxCurveMap = ExposureLimitMaxCurveMap,
                    WeightTextureMask = ExposureWeightTextureMask,
                    LuminanceSource = ExposureLuminanceSource,
                    HistogramUseCurveRemapping = ExposureHistogramUseCurveRemapping,
                    CenterAroundExposureTarget = ExposureCenterAroundTarget,
                    HasExplicitOverride = HasExposureOverride
                },
                TonemappingMode,
                new EvaluatedHdrpColorAdjustments(
                    PostExposure,
                    Contrast,
                    ColorFilter,
                    HueShift,
                    Saturation),
                new EvaluatedHdrpShadowSettings(
                    ShadowInterCascadeBorders,
                    MathF.Max(0f, ShadowMaxDistance),
                    MathF.Max(0f, ShadowDirectionalTransmissionMultiplier),
                    Math.Clamp(ShadowCascadeSplitCount, 1, 4),
                    Math.Clamp(ShadowCascadeSplit0, 0f, 1f),
                    Math.Clamp(ShadowCascadeSplit1, 0f, 1f),
                    Math.Clamp(ShadowCascadeSplit2, 0f, 1f),
                    Math.Clamp(ShadowCascadeBorder0, 0f, 1f),
                    Math.Clamp(ShadowCascadeBorder1, 0f, 1f),
                    Math.Clamp(ShadowCascadeBorder2, 0f, 1f),
                    Math.Clamp(ShadowCascadeBorder3, 0f, 1f)),
                new EvaluatedHdrpFog(
                    FogEnabled && float.IsFinite(FogMeanFreePath) && FogMeanFreePath > 0f,
                    Math.Clamp(FogColorMode, 0, 1),
                    FogColorLinear,
                    FogTintLinear,
                    MathF.Max(0f, FogMaxDistance),
                    Math.Clamp(FogMipMaxMip, 0f, 1f),
                    MathF.Max(0f, FogMipNear),
                    MathF.Max(0f, FogMipFar),
                    FogBaseHeight,
                    FogMaximumHeight,
                    FogMeanFreePath,
                    FogEnableVolumetric)
                {
                    AlbedoLinear = Vec3.Max(FogAlbedoLinear, Vec3.Zero),
                    Anisotropy = float.IsFinite(FogAnisotropy) ? Math.Clamp(FogAnisotropy, -0.9999f, 0.9999f) : 0f,
                    DepthExtent = FogDepthExtent,
                    SliceDistributionUniformity = float.IsFinite(FogSliceDistributionUniformity) ? Math.Clamp(FogSliceDistributionUniformity, 0f, 1f) : 0.75f,
                    FogControlMode = FogControlMode,
                    ScreenResolutionPercentage = FogScreenPercentage,
                    VolumeSliceCount = FogSliceCount,
                    VolumetricFogBudget = FogBudget,
                    ResolutionDepthRatio = FogResolutionDepthRatio,
                    DirectionalLightsOnly = FogDirectionalLightsOnly,
                    GlobalLightProbeDimmer = float.IsFinite(FogGlobalLightProbeDimmer) ? MathF.Max(0f, FogGlobalLightProbeDimmer) : 1f
                },
                new EvaluatedHdrpBloom(
                    MathF.Max(0f, BloomThreshold),
                    MathF.Max(0f, BloomIntensity),
                    Math.Clamp(BloomScatter, 0f, 1f),
                    BloomTintLinear,
                    MathF.Max(0f, BloomDirtIntensity))
                {
                    DirtTexture = BloomDirtTexture,
                    HighQualityFiltering = BloomHighQualityFiltering,
                    SoftKnee = float.IsFinite(BloomSoftKnee) ? MathF.Max(0f, BloomSoftKnee) : 0.5f,
                    Diffusion = float.IsFinite(BloomDiffusion) ? MathF.Max(0f, BloomDiffusion) : 7f,
                    AnamorphicRatio = float.IsFinite(BloomAnamorphicRatio) ? BloomAnamorphicRatio : 0f
                },
                new EvaluatedHdrpVignette(
                    Math.Clamp(VignetteMode, 0, 1),
                    VignetteColorLinear,
                    VignetteCenter,
                    Math.Clamp(VignetteIntensity, 0f, 1f),
                    float.IsFinite(VignetteSmoothness) && VignetteSmoothness > 0f ? Math.Clamp(VignetteSmoothness, 0f, 1f) : 0.2f,
                    Math.Clamp(VignetteRoundness, 0f, 1f),
                    VignetteRounded,
                    Math.Clamp(VignetteOpacity, 0f, 1f))
                {
                    MaskTexture = VignetteMaskTexture
                },
                new EvaluatedHdrpAmbientOcclusion(
                    MathF.Max(0f, AoIntensity),
                    Math.Clamp(AoDirectLightingStrength, 0f, 1f),
                    float.IsFinite(AoRadius) && AoRadius > 0f ? AoRadius : 2.0f,
                    Math.Clamp(AoSpecularOcclusion, 0f, 1f),
                    Math.Max(1, AoStepCount),
                    Math.Max(1, AoMaxRadiusPx))
                {
                    Source = AoSource,
                    Downsample = AoDownsample,
                    Quality = AoQuality,
                    UseGtao = AoUseGtao
                },
                new EvaluatedHdrpContactShadows(
                    ContactShadowsEnable,
                    MathF.Max(0f, ContactShadowsLength),
                    Math.Clamp(ContactShadowsOpacity, 0f, 1f),
                    Math.Clamp(ContactShadowsDistanceScaleFactor, 0f, 1f),
                    MathF.Max(0f, ContactShadowsMaxDistance),
                    MathF.Max(0f, ContactShadowsMinDistance),
                    MathF.Max(0f, ContactShadowsFadeDistance),
                    MathF.Max(0f, ContactShadowsFadeInDistance),
                    MathF.Max(0f, ContactShadowsRayBias),
                    MathF.Max(0f, ContactShadowsThicknessScale),
                    Math.Max(1, ContactShadowsSampleCount)))
            {
                WhiteBalance = HasWhiteBalance
                    ? new Scene3DUrpWhiteBalanceState(
                        float.IsFinite(WbTemperature) ? WbTemperature : 0f,
                        float.IsFinite(WbTint) ? WbTint : 0f)
                    : null,
                LiftGammaGain = HasLiftGammaGain
                    ? new Scene3DUrpLiftGammaGainState(LggLift, LggGamma, LggGain)
                    : null,
                ShadowsMidtonesHighlights = HasShadowsMidtonesHighlights
                    ? new Scene3DUrpShadowsMidtonesHighlightsState(
                        SmhShadows,
                        SmhMidtones,
                        SmhHighlights,
                        SmhShadowsStart,
                        SmhShadowsEnd,
                        SmhHighlightsStart,
                        SmhHighlightsEnd)
                    : null,
                ScreenSpaceReflection = HasSsr
                    ? new Scene3DHdrpSsrOverride(
                        SsrEnabled,
                        SsrAlgorithm,
                        Math.Clamp(SsrMinSmoothness, 0f, 1f),
                        Math.Clamp(SsrSmoothnessFadeStart, 0f, 1f),
                        Math.Max(1, SsrMaxRaySteps),
                        Math.Clamp(SsrScreenFadeDistance, 0f, 1f),
                        MathF.Max(0f, SsrObjectThickness))
                    : null,
                MicroShadows = HasMicroShadows
                    ? new Scene3DHdrpMicroShadowsOverride(
                        MicroShadowsEnable,
                        Math.Clamp(MicroShadowsOpacity, 0f, 1f))
                    : null,
                GlobalIllumination = HasGlobalIllumination
                    ? new Scene3DHdrpGlobalIlluminationOverride(
                        GiEnable,
                        Math.Max(1, GiRaySteps),
                        MathF.Max(0f, GiMaxRayDistance),
                        MathF.Max(0f, GiDepthBufferThickness),
                        GiFullResolution)
                    : null,
                TonemappingCustom = TonemappingCustom,
                ColorCurves = ColorCurves,
                ChannelMixer = ChannelMixer,
                ColorLookup = ColorLookup,
                SplitToning = SplitToning,
                PaniniProjection = PaniniProjection,
                DepthOfField = DepthOfField,
                MotionBlur = MotionBlur,
                ChromaticAberration = ChromaticAberration,
                LensDistortion = LensDistortion,
                FilmGrain = FilmGrain
            };
        }
    }
}
