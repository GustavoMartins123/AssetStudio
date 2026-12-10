#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Quat = System.Numerics.Quaternion;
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
    float InverseExposureMultiplier);

internal readonly record struct EvaluatedHdrpColorAdjustments(
    float PostExposure,
    float Contrast,
    Vec3 ColorFilter,
    float HueShift,
    float Saturation);

internal readonly record struct EvaluatedHdrpVolumeState(
    Scene3DHdrpSkyType SkyType,
    Scene3DHdrpSkyAmbientMode SkyAmbientMode,
    EvaluatedHdrpHdriSky HdriSky,
    EvaluatedHdrpPhysicallyBasedSky PhysicallyBasedSky,
    EvaluatedHdrpGradientSky GradientSky,
    EvaluatedHdrpIndirectLighting IndirectLighting,
    EvaluatedHdrpExposure Exposure,
    Scene3DHdrpTonemappingMode TonemappingMode,
    EvaluatedHdrpColorAdjustments ColorAdjustments)
{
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
            Scene3DHdrpTonemappingMode.Aces => Scene3DTonemapping.Aces,
            _ => Scene3DTonemapping.Neutral
        };
        return new Scene3DCameraColor(
            ColorAdjustments.PostExposure,
            ColorAdjustments.Contrast,
            ColorAdjustments.Saturation,
            tonemap,
            hdrGrading);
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
    internal const float MinExposureMultiplier = 1e-5f;
    internal const float MaxExposureMultiplier = 1e5f;

    // Official HDRP 14 defaults for Sky, IndirectLightingController, Exposure, Tonemapping, and ColorAdjustments.
    private static readonly Vec3 DefaultGroundTint = new(0.15f, 0.15f, 0.15f);
    private static readonly Vec3 DefaultAerosolTint = new(0.9f, 0.9f, 0.9f);
    private static readonly Vec3 DefaultGradientTop = new(0.082f, 0.165f, 0.355f);
    private static readonly Vec3 DefaultGradientMiddle = new(0.76f, 0.85f, 0.95f);
    private static readonly Vec3 DefaultGradientBottom = new(0.25f, 0.25f, 0.25f);

    internal static EvaluatedHdrpVolumeState Evaluate(
        Scene3DHdrpVolumeStack? stack,
        Vec3 eyeUnity,
        Scene3DCameraInfo? camera)
    {
        var anchor = camera?.Hdrp?.VolumeAnchorOverrideUnity ?? eyeUnity;
        uint layerMask = camera?.Hdrp?.VolumeLayerMask ?? stack?.DefaultVolumeLayerMask ?? uint.MaxValue;
        return Evaluate(stack, anchor, layerMask);
    }

    internal static EvaluatedHdrpVolumeState Evaluate(
        Scene3DHdrpVolumeStack? stack,
        Vec3 eyeUnity,
        uint volumeLayerMask = uint.MaxValue)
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
        return acc.Build(lensAttenuation);
    }

    internal static float EvaluateVolumeWeight(Scene3DHdrpVolume volume, Vec3 eyeUnity)
    {
        float baseWeight = float.IsFinite(volume.Weight) ? Math.Clamp(volume.Weight, 0f, 1f) : 0f;
        if (baseWeight <= 0f)
        {
            return 0f;
        }

        if (volume.IsGlobal)
        {
            return baseWeight;
        }

        if (volume.Colliders is not { Length: > 0 } colliders)
        {
            return 0f;
        }

        float nearestDistSq = float.PositiveInfinity;
        for (int i = 0; i < colliders.Length; i++)
        {
            float dSq = colliders[i].DistanceSquared(eyeUnity);
            if (dSq < nearestDistSq)
            {
                nearestDistSq = dSq;
                if (nearestDistSq <= 0f)
                {
                    return baseWeight;
                }
            }
        }

        float blendDist = float.IsFinite(volume.BlendDistance) ? MathF.Max(0f, volume.BlendDistance) : 0f;
        if (blendDist <= 0f || !float.IsFinite(nearestDistSq))
        {
            return 0f;
        }

        float dist = MathF.Sqrt(nearestDistSq);
        if (dist >= blendDist)
        {
            return 0f;
        }

        return baseWeight * Math.Clamp(1f - dist / blendDist, 0f, 1f);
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
                / MathF.Max(float.IsFinite(upperHemisphereLuxValue) ? upperHemisphereLuxValue : 1f, 1e-5f),
            _ => 1f
        };
        return float.IsFinite(raw) ? Math.Clamp(raw, 0f, 1e6f) : 1f;
    }

    internal static (float ExposureMultiplier, float InverseExposureMultiplier) ComputeExposureMultipliers(
        float ev100,
        float lensAttenuation = ImperfectLensAttenuation)
    {
        float safeEv = float.IsFinite(ev100) ? ev100 : 0f;
        float safeLens = float.IsFinite(lensAttenuation) && lensAttenuation > 0f ? lensAttenuation : ImperfectLensAttenuation;
        float raw = 1f / (safeLens * MathF.Pow(2f, safeEv));
        float exposure = float.IsFinite(raw) ? Math.Clamp(raw, MinExposureMultiplier, MaxExposureMultiplier) : 1f;
        return (exposure, 1f / exposure);
    }

    internal static float EvaluateProbeWeight(
        Scene3DReflectionProbeInfo probe,
        Vec3 positionUnity,
        uint lightLayerMask,
        out float distance)
    {
        distance = float.PositiveInfinity;
        if (!probe.IsEnabled || !probe.EffectiveTexture.IsValid)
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

            float clampedBlend = MathF.Min(blend, radius);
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
        }

        if (volume.Tonemapping is { Mode: { } tonemapMode })
        {
            acc.TonemappingMode = tonemapMode;
        }

        if (volume.ColorAdjustments is { } colorAdj)
        {
            LerpOptional(ref acc.PostExposure, colorAdj.PostExposure, w);
            LerpOptional(ref acc.Contrast, colorAdj.Contrast, w);
            LerpOptional(ref acc.ColorFilter, colorAdj.ColorFilter, w);
            LerpOptional(ref acc.HueShift, colorAdj.HueShift, w);
            LerpOptional(ref acc.Saturation, colorAdj.Saturation, w);
        }
    }

    private static void ApplySkyBase(in Scene3DHdrpSkyBaseOverride ov, float w, ref SkyBaseAccumulator target)
    {
        LerpOptional(ref target.Rotation, ov.Rotation, w);
        if (ov.IntensityMode.HasValue) target.IntensityMode = ov.IntensityMode.Value;
        LerpOptional(ref target.Exposure, ov.Exposure, w);
        LerpOptional(ref target.Multiplier, ov.Multiplier, w);
        LerpOptional(ref target.UpperHemisphereLuxValue, ov.UpperHemisphereLuxValue, w);
        LerpOptional(ref target.DesiredLuxValue, ov.DesiredLuxValue, w);
    }

    private static void LerpOptional(ref float current, float? target, float w)
    {
        if (target.HasValue && float.IsFinite(target.Value))
        {
            current = float.Lerp(current, target.Value, w);
        }
    }

    private static void LerpOptional(ref Vec3 current, Vec3? target, float w)
    {
        if (target is { } v && float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z))
        {
            current = Vec3.Lerp(current, v, w);
        }
    }

    private struct SkyBaseAccumulator
    {
        public float Rotation;
        public Scene3DHdrpSkyIntensityMode IntensityMode;
        public float Exposure;
        public float Multiplier;
        public float UpperHemisphereLuxValue;
        public float DesiredLuxValue;

        public static SkyBaseAccumulator CreateDefaults() => new()
        {
            Rotation = 0f,
            IntensityMode = Scene3DHdrpSkyIntensityMode.Exposure,
            Exposure = 0f,
            Multiplier = 1f,
            UpperHemisphereLuxValue = 1f,
            DesiredLuxValue = 20000f
        };

        public readonly EvaluatedHdrpSkyBase Build() => new(
            Rotation,
            IntensityMode,
            Exposure,
            Multiplier,
            UpperHemisphereLuxValue,
            DesiredLuxValue,
            ComputeSkyIntensityMultiplier(IntensityMode, Exposure, Multiplier, UpperHemisphereLuxValue, DesiredLuxValue));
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

        public Scene3DHdrpTonemappingMode TonemappingMode;

        public float PostExposure;
        public float Contrast;
        public Vec3 ColorFilter;
        public float HueShift;
        public float Saturation;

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

            TonemappingMode = Scene3DHdrpTonemappingMode.None,

            PostExposure = 0f,
            Contrast = 0f,
            ColorFilter = Vec3.One,
            HueShift = 0f,
            Saturation = 0f
        };

        public readonly EvaluatedHdrpVolumeState Build(float lensAttenuation)
        {
            float lo = MathF.Min(LimitMin, LimitMax);
            float hi = MathF.Max(LimitMin, LimitMax);
            float ev100 = ExposureMode switch
            {
                Scene3DHdrpExposureMode.Fixed => FixedExposure - Compensation,
                Scene3DHdrpExposureMode.Automatic or Scene3DHdrpExposureMode.AutomaticHistogram =>
                    0.5f * (lo + hi) - Compensation,
                Scene3DHdrpExposureMode.UsePhysicalCamera or Scene3DHdrpExposureMode.CurveMapping =>
                    (HasLimitOverrides ? Math.Clamp(FixedExposure, lo, hi) : 0f) - Compensation,
                _ => -Compensation
            };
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
                    invExpMul),
                TonemappingMode,
                new EvaluatedHdrpColorAdjustments(
                    PostExposure,
                    Contrast,
                    ColorFilter,
                    HueShift,
                    Saturation));
        }
    }
}
