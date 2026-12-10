#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;
using Quat = System.Numerics.Quaternion;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class HdrpVolumeSettingsTests
{
    [Fact]
    public void Evaluate_NullStack_ReturnsOfficialHdrp14Defaults()
    {
        var state = HdrpVolumeSettings.Evaluate(null, Vec3.Zero);

        Assert.Equal(Scene3DHdrpSkyType.None, state.SkyType);
        Assert.Equal(Scene3DHdrpSkyAmbientMode.Dynamic, state.SkyAmbientMode);
        Assert.Equal(0f, state.SkyIntensityMultiplier);
        Assert.Equal(1f, state.IndirectLighting.IndirectDiffuseMultiplier);
        Assert.Equal(255u, state.IndirectLighting.IndirectDiffuseLayers);
        Assert.Equal(1f, state.IndirectLighting.ReflectionLightingMultiplier);
        Assert.Equal(255u, state.IndirectLighting.ReflectionLayers);
        Assert.Equal(1f, state.IndirectLighting.ReflectionProbeIntensityMultiplier);
        Assert.Equal(Scene3DHdrpExposureMode.Fixed, state.Exposure.Mode);
        Assert.Equal(0f, state.Exposure.EffectiveEv100);
        Assert.Equal(1f / 1.2f, state.Exposure.ExposureMultiplier, precision: 5);
        Assert.Equal(1.2f, state.Exposure.InverseExposureMultiplier, precision: 5);
        Assert.Equal(Scene3DHdrpTonemappingMode.None, state.TonemappingMode);
        Assert.Equal(0f, state.ColorAdjustments.PostExposure);
        Assert.Equal(0f, state.ColorAdjustments.Contrast);
        Assert.Equal(Vec3.One, state.ColorAdjustments.ColorFilter);
        Assert.Equal(0f, state.ColorAdjustments.HueShift);
        Assert.Equal(0f, state.ColorAdjustments.Saturation);
    }

    [Fact]
    public void Evaluate_ExposureModes_AvoidsStaleFixedExposureTrapInAutomaticModes()
    {
        // AutomaticHistogram with stale fixedExposure=14.5 must use [limitMin, limitMax], never 14.5!
        var autoHistStack = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.AutomaticHistogram,
                        FixedExposure: 14.5f,
                        Compensation: 0f,
                        LimitMin: -2.0f,
                        LimitMax: -1.0f))
            ]);
        var autoHist = HdrpVolumeSettings.Evaluate(autoHistStack, Vec3.Zero);
        Assert.Equal(Scene3DHdrpExposureMode.AutomaticHistogram, autoHist.Exposure.Mode);
        Assert.Equal(-1.5f, autoHist.Exposure.EffectiveEv100, precision: 5);
        float expectedAutoExp = 1f / (1.2f * MathF.Pow(2f, -1.5f));
        Assert.Equal(expectedAutoExp, autoHist.Exposure.ExposureMultiplier, precision: 4);
        Assert.Equal(1f / expectedAutoExp, autoHist.Exposure.InverseExposureMultiplier, precision: 4);

        // Automatic mode with compensation lowers EV100 (brighter image)
        var autoStack = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.Automatic,
                        FixedExposure: 14.5f,
                        Compensation: 0.5f,
                        LimitMin: -3.0f,
                        LimitMax: -1.0f))
            ]);
        var autoState = HdrpVolumeSettings.Evaluate(autoStack, Vec3.Zero);
        Assert.Equal(-2.5f, autoState.Exposure.EffectiveEv100, precision: 5);

        // Fixed mode uses FixedExposure - Compensation and respects PerfectLens (mode 1 -> 1.0)
        var fixedStack = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.Fixed,
                        FixedExposure: -2.0f,
                        Compensation: 0.25f))
            ],
            LensAttenuationMode: 1);
        var fixedState = HdrpVolumeSettings.Evaluate(fixedStack, Vec3.Zero);
        Assert.Equal(-2.25f, fixedState.Exposure.EffectiveEv100, precision: 5);
        Assert.Equal(1f / MathF.Pow(2f, -2.25f), fixedState.Exposure.ExposureMultiplier, precision: 4);

        // UsePhysicalCamera clamps FixedExposure to [LimitMin, LimitMax] when limits are set
        var physicalWithLimits = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.UsePhysicalCamera,
                        FixedExposure: 14.5f,
                        Compensation: 0.2f,
                        LimitMin: -2.5f,
                        LimitMax: -1.5f))
            ]);
        var physState = HdrpVolumeSettings.Evaluate(physicalWithLimits, Vec3.Zero);
        Assert.Equal(-1.7f, physState.Exposure.EffectiveEv100, precision: 5);

        // CurveMapping without limit overrides falls back to 0 - Compensation
        var curveNoLimits = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.CurveMapping,
                        FixedExposure: 14.5f,
                        Compensation: 1.0f))
            ]);
        var curveState = HdrpVolumeSettings.Evaluate(curveNoLimits, Vec3.Zero);
        Assert.Equal(-1.0f, curveState.Exposure.EffectiveEv100, precision: 5);
    }

    [Fact]
    public void Evaluate_PrioritySortingPartialOverridesAndLocalColliderBlending_MatchHdrpVolumeManager()
    {
        var boxCollider = new Scene3DVolumeCollider(
            Center: new Vec3(10f, 0f, 0f),
            Rotation: Quat.Identity,
            Extents: new Vec3(2f, 2f, 2f),
            Radius: 0f);

        // Intentionally unsorted priorities to verify stable ascending Priority sorting
        var highPriorityLocal = new Scene3DHdrpVolume(
            IsGlobal: false, Priority: 10f, Weight: 1f, BlendDistance: 4f, Layer: 0,
            Colliders: [boxCollider],
            ColorAdjustments: new Scene3DHdrpColorAdjustmentsOverride(Contrast: 20f));

        var lowPriorityGlobal = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: 1f, Weight: 1f, BlendDistance: 0f, Layer: 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(SkyType: Scene3DHdrpSkyType.Hdri),
            HdriSky: new Scene3DHdrpHdriSkyOverride(
                Sky: new Scene3DHdrpSkyBaseOverride(
                    IntensityMode: Scene3DHdrpSkyIntensityMode.Lux,
                    UpperHemisphereLuxValue: 2.796304f,
                    DesiredLuxValue: 0.3f),
                Cubemap: new Scene3DAssetRef("CAB-sky", 42L, "CAB-sky#42")),
            PhysicallyBasedSky: new Scene3DHdrpPhysicallyBasedSkyOverride(
                Sky: new Scene3DHdrpSkyBaseOverride(Exposure: 11f)),
            IndirectLighting: new Scene3DHdrpIndirectLightingOverride(
                IndirectDiffuseMultiplier: 2f,
                ReflectionLightingMultiplier: 3f,
                ReflectionProbeIntensityMultiplier: 1.5f),
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Neutral),
            ColorAdjustments: new Scene3DHdrpColorAdjustmentsOverride(Contrast: 4f, Saturation: 8f));

        var wrongLayerGlobal = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: 100f, Weight: 1f, BlendDistance: 0f, Layer: 5,
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces));

        var stack = new Scene3DHdrpVolumeStack(null, [highPriorityLocal, wrongLayerGlobal, lowPriorityGlobal]);

        // Outside local volume (x=0, dist to box face x=8 is 8 > blendDistance 4), layer mask = 1 (layer 0 only)
        var outside = HdrpVolumeSettings.Evaluate(stack, Vec3.Zero, volumeLayerMask: 1u);
        Assert.Equal(Scene3DHdrpSkyType.Hdri, outside.SkyType);
        Assert.Equal(0.3f / 2.796304f, outside.SkyIntensityMultiplier, precision: 5);
        Assert.Equal(new Scene3DAssetRef("CAB-sky", 42L, "CAB-sky#42"), outside.HdriSky.Cubemap);
        Assert.Equal(11f, outside.PhysicallyBasedSky.Sky.Exposure);
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, outside.TonemappingMode);
        Assert.Equal(4f, outside.ColorAdjustments.Contrast, precision: 4);
        Assert.Equal(8f, outside.ColorAdjustments.Saturation, precision: 4);

        // Halfway through blend distance (box face at x=8, eye at x=6 -> dist=2, blend=4 -> w=0.5)
        var half = HdrpVolumeSettings.Evaluate(stack, new Vec3(6f, 0f, 0f), volumeLayerMask: 1u);
        Assert.Equal(12f, half.ColorAdjustments.Contrast, precision: 4); // lerp(4, 20, 0.5)
        Assert.Equal(8f, half.ColorAdjustments.Saturation, precision: 4); // not overridden by local volume!
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, half.TonemappingMode);

        // Strictly inside local volume (x=10 -> dist=0 -> w=1.0)
        var inside = HdrpVolumeSettings.Evaluate(stack, new Vec3(10f, 0f, 0f), volumeLayerMask: 1u);
        Assert.Equal(20f, inside.ColorAdjustments.Contrast, precision: 4);
        Assert.Equal(8f, inside.ColorAdjustments.Saturation, precision: 4);

        // Camera anchor override redirects local volume evaluation
        var camera = new Scene3DCameraInfo(
            new Scene3DAssetRef("scene", 1), "Cam", Vec3.Zero, Vec3.UnitZ, Vec3.UnitY,
            0.1f, 100f, 60f, null, uint.MaxValue, true, true, false, null, null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Sky, Vec4.Zero, VolumeLayerMask: 1u,
                VolumeAnchorOverrideUnity: new Vec3(10f, 0f, 0f))
        };
        var anchored = HdrpVolumeSettings.Evaluate(stack, Vec3.Zero, camera);
        Assert.Equal(20f, anchored.ColorAdjustments.Contrast, precision: 4);
    }

    [Fact]
    public void SelectBestReflectionProbes_RespectsInfluenceShapeBlendWeightLayersAndPriority()
    {
        var globalProbe = new Scene3DReflectionProbeInfo(
            "GlobalProbe",
            WorldPositionRH: Vec3.Zero,
            BoxSize: new Vec3(100f, 100f, 100f),
            BoxOffsetRH: Vec3.Zero,
            Intensity: 1f,
            BlendDistance: 5f,
            BoxProjection: true,
            Importance: 1,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: new Scene3DAssetRef("CAB-p", 10L, "CAB-p#10"),
            CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true,
            LightLayerMask = 0xFFu,
            ProbeWeight = 1f
        };

        var localRoomProbe = new Scene3DReflectionProbeInfo(
            "LocalRoomProbe",
            WorldPositionRH: new Vec3(-5f, 0f, 0f), // Unity LH X = +5
            BoxSize: new Vec3(10f, 10f, 10f),
            BoxOffsetRH: Vec3.Zero,
            Intensity: 1.5f,
            BlendDistance: 2f,
            BoxProjection: true,
            Importance: 1,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: new Scene3DAssetRef("CAB-p", 11L, "CAB-p#11"),
            CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true,
            LightLayerMask = 1u,
            ProbeWeight = 0.8f
        };

        var sphereProbe = new Scene3DReflectionProbeInfo(
            "SphereProbe",
            WorldPositionRH: new Vec3(-5f, 0f, 0f), // Unity LH X = +5
            BoxSize: new Vec3(8f, 8f, 8f),
            BoxOffsetRH: Vec3.Zero,
            Intensity: 1f,
            BlendDistance: 2f,
            BoxProjection: false,
            Importance: 2,
            IsHdr: true,
            Mode: 2,
            IsEnabled: true,
            BakedTexture: Scene3DAssetRef.Empty,
            CustomBakedTexture: new Scene3DAssetRef("CAB-p", 12L, "CAB-p#12"))
        {
            IsHdrpProbe = true,
            IsSphereInfluence = true,
            SphereRadius = 4f,
            LightLayerMask = 2u,
            ProbeWeight = 1f
        };

        var probes = new[] { globalProbe, localRoomProbe, sphereProbe };

        // Query at Unity (6, 0, 0) on light layer 1: LocalRoomProbe (smaller volume) beats GlobalProbe
        Span<HdrpWeightedReflectionProbe> top = new HdrpWeightedReflectionProbe[4];
        int count = HdrpVolumeSettings.SelectBestReflectionProbes(probes, new Vec3(6f, 0f, 0f), top, lightLayerMask: 1u);
        Assert.Equal(2, count);
        Assert.Equal("LocalRoomProbe", top[0].Probe.Name);
        Assert.Equal(0.8f, top[0].Weight, precision: 4);
        Assert.Equal("GlobalProbe", top[1].Probe.Name);

        // Query at Unity (8, 0, 0) on light layer 2: inside sphere (radius 4, dist=3, blend=2 -> weight 0.5)
        Assert.True(HdrpVolumeSettings.TrySelectBestReflectionProbe(probes, new Vec3(8f, 0f, 0f), out var bestSphere, lightLayerMask: 2u));
        Assert.Equal("SphereProbe", bestSphere.Probe.Name);
        Assert.Equal(0.5f, bestSphere.Weight, precision: 4);
    }

    [Fact]
    public void SqliteScene3DLayoutCacheV27_RoundTripsHdrpVolumesCamerasAndProbeFields()
    {
        Assert.Equal(27, SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion);

        // Ensure zero AssetStudio.Object retention across all new HDRP model types
        foreach (var modelType in new[]
        {
            typeof(Scene3DHdrpCameraData),
            typeof(Scene3DHdrpSkyBaseOverride),
            typeof(Scene3DHdrpVisualEnvironmentOverride),
            typeof(Scene3DHdrpHdriSkyOverride),
            typeof(Scene3DHdrpPhysicallyBasedSkyOverride),
            typeof(Scene3DHdrpGradientSkyOverride),
            typeof(Scene3DHdrpIndirectLightingOverride),
            typeof(Scene3DHdrpExposureOverride),
            typeof(Scene3DHdrpTonemappingOverride),
            typeof(Scene3DHdrpColorAdjustmentsOverride),
            typeof(Scene3DHdrpVolume),
            typeof(Scene3DHdrpVolumeStack)
        })
        {
            var members = modelType.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.DoesNotContain(members, m =>
                (m is FieldInfo f && typeof(AssetStudio.Object).IsAssignableFrom(f.FieldType))
                || (m is PropertyInfo p && typeof(AssetStudio.Object).IsAssignableFrom(p.PropertyType)));
        }

        var defaultProfile = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: float.NegativeInfinity, Weight: 1f, BlendDistance: 0f, Layer: 0,
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces));

        var localCollider = new Scene3DVolumeCollider(new Vec3(1f, 2f, 3f), Quat.Identity, new Vec3(4f, 5f, 6f), 0f);
        var fullVolume = new Scene3DHdrpVolume(
            IsGlobal: false, Priority: 2.5f, Weight: 0.75f, BlendDistance: 3.5f, Layer: 4,
            Colliders: [localCollider],
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.PhysicallyBased, Scene3DHdrpSkyAmbientMode.Dynamic),
            HdriSky: new Scene3DHdrpHdriSkyOverride(
                new Scene3DHdrpSkyBaseOverride(45f, Scene3DHdrpSkyIntensityMode.Lux, 1.5f, 2f, 2.8f, 0.3f),
                new Scene3DAssetRef("CAB-hdri", 999L, "CAB-hdri#hash#999")),
            PhysicallyBasedSky: new Scene3DHdrpPhysicallyBasedSkyOverride(
                new Scene3DHdrpSkyBaseOverride(Exposure: 0.25f),
                Scene3DHdrpPhysicallyBasedSkyModel.EarthAdvanced,
                0.1f, 0.2f, 0.3f, new Vec3(0.4f, 0.5f, 0.6f),
                0.64f, new Vec3(0.7f, 0.8f, 0.9f), 0.75f,
                new Vec3(0.12f, 0.13f, 0.14f),
                new Vec3(0.86f, 0.92f, 1f),
                new Vec3(0.05f, 0.1f, 0.2f),
                0.15f, 0.95f, 1.1f, 0.8f),
            GradientSky: new Scene3DHdrpGradientSkyOverride(
                new Scene3DHdrpSkyBaseOverride(Multiplier: 1.25f),
                new Vec3(0.8f, 0.85f, 1f),
                new Vec3(0.2f, 0.3f, 0.5f),
                new Vec3(1f, 0.1f, 0f),
                0.4f),
            IndirectLighting: new Scene3DHdrpIndirectLightingOverride(3f, 173u, 2.5f, 255u, 1.2f),
            Exposure: new Scene3DHdrpExposureOverride(Scene3DHdrpExposureMode.AutomaticHistogram, 14.5f, -0.2f, -2.2f, -1.0f),
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Neutral),
            ColorAdjustments: new Scene3DHdrpColorAdjustmentsOverride(0.1f, 5f, new Vec3(0.95f, 0.98f, 1f), -4f, 8f));

        var hdCam = new Scene3DCameraInfo(
            new Scene3DAssetRef("CAB-scene", 7L, "CAB-scene#7"), "MainCamera",
            new Vec3(1f, 2f, 3f), Vec3.UnitZ, Vec3.UnitY, 0.1f, 500f, 60f, null, uint.MaxValue,
            true, true, false, null, null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Color,
                new Vec4(0.1f, 0.2f, 0.3f, 1f),
                VolumeLayerMask: 0x11u,
                VolumeAnchorOverrideUnity: new Vec3(10f, 20f, 30f),
                ProbeLayerMask: 0xFFu)
        };

        var hdProbe = new Scene3DReflectionProbeInfo(
            "HdrpProbe", new Vec3(-4f, 2f, 8f), new Vec3(12f, 8f, 14f), Vec3.Zero,
            1.4f, 1.5f, true, 2, true, 0, true,
            new Scene3DAssetRef("CAB-probe", 555L, "CAB-probe#h#555"),
            Scene3DAssetRef.Empty)
        {
            WorldToProbeRotationUnity = Quat.CreateFromAxisAngle(Vec3.UnitY, 0.5f),
            LightLayerMask = 175u,
            ProbeWeight = 0.85f,
            IsSphereInfluence = true,
            SphereRadius = 6.5f,
            IsHdrpProbe = true,
            SourceFileName = "CAB-scene",
            GameObjectPathId = 12345L
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "HdrpRoundtrip",
            Environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "HDRP",
                HdrpSettings = new Scene3DHdrpFrameSettings(true, true, 4),
                Cameras = [hdCam],
                HdrpVolumes = new Scene3DHdrpVolumeStack(defaultProfile, [fullVolume], LensAttenuationMode: 1, DefaultVolumeLayerMask: 0x11u)
            },
            ReflectionProbes = [hdProbe]
        };

        byte[] blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var layout = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "hdrp:test");
        Assert.NotNull(layout);

        var rehydrated = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(layout!);
        var env = rehydrated.Environment;
        Assert.NotNull(env);
        Assert.False(env!.UsesUniversalPipeline);
        Assert.Null(env.CameraVolumes);
        Assert.NotNull(env.HdrpVolumes);
        Assert.Equal(1, env.HdrpVolumes!.LensAttenuationMode);
        Assert.Equal(0x11u, env.HdrpVolumes.DefaultVolumeLayerMask);
        Assert.NotNull(env.HdrpVolumes.DefaultProfile);
        Assert.Equal(Scene3DHdrpTonemappingMode.Aces, env.HdrpVolumes.DefaultProfile!.Tonemapping!.Mode);

        var vol = Assert.Single(env.HdrpVolumes.Volumes);
        Assert.False(vol.IsGlobal);
        Assert.Equal(2.5f, vol.Priority);
        Assert.Equal(0.75f, vol.Weight);
        Assert.Equal(3.5f, vol.BlendDistance);
        Assert.Equal(4, vol.Layer);
        Assert.Equal(localCollider, Assert.Single(vol.Colliders!));
        Assert.Equal(fullVolume.VisualEnvironment, vol.VisualEnvironment);
        Assert.Equal(fullVolume.HdriSky, vol.HdriSky);
        Assert.Equal(fullVolume.PhysicallyBasedSky, vol.PhysicallyBasedSky);
        Assert.Equal(fullVolume.GradientSky, vol.GradientSky);
        Assert.Equal(fullVolume.IndirectLighting, vol.IndirectLighting);
        Assert.Equal(fullVolume.Exposure, vol.Exposure);
        Assert.Equal(fullVolume.Tonemapping, vol.Tonemapping);
        Assert.Equal(fullVolume.ColorAdjustments, vol.ColorAdjustments);

        var cam = Assert.Single(env.Cameras);
        Assert.Equal(hdCam.Hdrp, cam.Hdrp);

        var rp = Assert.Single(rehydrated.ReflectionProbes);
        Assert.Equal(175u, rp.LightLayerMask);
        Assert.Equal(0.85f, rp.ProbeWeight);
        Assert.True(rp.IsSphereInfluence);
        Assert.Equal(6.5f, rp.SphereRadius);
        Assert.True(rp.IsHdrpProbe);
        Assert.Equal("CAB-scene", rp.SourceFileName);
        Assert.Equal(12345L, rp.GameObjectPathId);
        Assert.Equal(new Scene3DAssetRef("CAB-probe", 555L, "CAB-probe#h#555"), rp.BakedTexture);
    }

    [Fact]
    public void SceneCameraReader_ReadsStrippedHdrpVolumesCamerasAndProbesWithoutTypeTrees()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0");
        file.originalPath = Path.Combine(Path.GetTempPath(), "hdrp-stripped-test", "level0");

        // Register MonoScripts for HDRP 14
        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 12, "Volume", "UnityEngine.Rendering");
        AddMonoScript(file, 13, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 14, "HDAdditionalCameraData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 15, "HDAdditionalReflectionData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 16, "VisualEnvironment", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 17, "HDRISky", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 18, "Exposure", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 19, "Tonemapping", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 20, "IndirectLightingController", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 21, "ColorAdjustments", "UnityEngine.Rendering.HighDefinition");

        // Build binary backing stream for all stripped MonoBehaviours & settings
        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        // GraphicsSettings (stripped hash 3B625F7E2F02835439539045922904A4) -> pipeline #100, global settings #101
        AddBinaryObject(file, bw, 50, ClassIDType.GraphicsSettings, "3B625F7E2F02835439539045922904A4", w =>
        {
            w.Write(new byte[7 * 16 + 4]); // 7 builtin shaders + video mode
            w.Write(0); // alwaysIncluded
            w.Write(0); // preloaded
            w.Write(0); // preloading time limit
            WritePPtr(w, 0, 0); // default sprite mat
            WritePPtr(w, 0, 100); // custom render pipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sorting + tier settings
            w.Write(0); // platforms count
            w.Write(new byte[12]); // lighting flags, layer mask, shader logging
            w.Write(1); // m_SRPDefaultSettings count
            string key = "UnityEngine.Rendering.HighDefinition.HDRenderPipeline";
            byte[] keyBytes = System.Text.Encoding.UTF8.GetBytes(key);
            w.Write(keyBytes.Length);
            w.Write(keyBytes);
            Align4(w);
            WritePPtr(w, 0, 101);
        });

        // HDRenderPipelineAsset #100 (hash E04B3D7EFB7B6B41B6C1FF110D89E84C)
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRPAsset", "E04B3D7EFB7B6B41B6C1FF110D89E84C", w =>
        {
            w.Write(new byte[6 * 4]); // 6 flags
            WriteEmptyScalableSetting(w); // sssSampleBudget
            w.Write(new byte[2 * 4]); // volumetrics, clouds
            WriteAlignedBool(w, true); // supportLightLayers
            w.Write(new byte[11 * 4]); // water..litShaderMode
            WriteEmptyScalableSetting(w); // planar
            WriteEmptyScalableSetting(w); // cube
            WriteAlignedBool(w, false); // supportDecals = false
        });

        // HDRenderPipelineGlobalSettings #101 (hash 4AA3BCED95EE2A788E37E2BCD7D188F9) -> default profile #200
        AddMonoBehaviour(file, bw, 101, 0, 1, 11, "HDRPGlobalSettings", "4AA3BCED95EE2A788E37E2BCD7D188F9", w =>
        {
            WritePPtr(w, 0, 200); // m_DefaultVolumeProfile
            w.Write(1UL << 30);   // camera FrameSettings.bitDatas.data1 (LightLayerBit)
        });

        // Default VolumeProfile #200 containing an INACTIVE Tonemapping (#201, active=0 -> must be skipped!)
        AddMonoBehaviour(file, bw, 200, 0, 1, 13, "DefaultProfile", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(1);
            WritePPtr(w, 0, 201);
        });
        AddMonoBehaviour(file, bw, 201, 0, 1, 19, "DefaultTonemap", "576439E4EC96257377C83E3FB18A7D38", w =>
        {
            WriteAlignedBool(w, false); // active = 0 -> skipped!
            WriteAlignedBool(w, true);
            w.Write((int)Scene3DHdrpTonemappingMode.Aces);
        });

        // Scene Global Volume GO #300 + Transform #301 + Volume #302 -> Profile #310
        AddGameObjectAndTransform(file, 300, 301, "GlobalVol", isActive: true, layer: 0, components: [301, 302]);
        AddMonoBehaviour(file, bw, 302, 300, 1, 12, "", "1362033CD491D66AD3CC206AF29CC0DE", w =>
        {
            WriteAlignedBool(w, true); // m_IsGlobal
            w.Write(1.0f);             // priority
            w.Write(0.0f);             // blendDistance
            w.Write(1.0f);             // weight
            WritePPtr(w, 0, 310);      // sharedProfile
        });

        // Inactive Volume GO #350 -> must be ignored!
        AddGameObjectAndTransform(file, 350, 351, "PS5_Inactive", isActive: false, layer: 0, components: [351, 352]);
        AddMonoBehaviour(file, bw, 352, 350, 1, 12, "", "1362033CD491D66AD3CC206AF29CC0DE", w =>
        {
            WriteAlignedBool(w, true);
            w.Write(99.0f);
            w.Write(0.0f);
            w.Write(1.0f);
            WritePPtr(w, 0, 360);
        });
        AddMonoBehaviour(file, bw, 360, 0, 1, 13, "InactiveProfile", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(1);
            WritePPtr(w, 0, 361);
        });
        AddMonoBehaviour(file, bw, 361, 0, 1, 19, "InactiveTonemap", "576439E4EC96257377C83E3FB18A7D38", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true);
            w.Write((int)Scene3DHdrpTonemappingMode.Aces);
        });

        // Active Profile #310 with VisualEnvironment (#311), HDRISky (#312), Exposure (#313), Tonemapping (#314), Indirect (#315), ColorAdj (#316)
        AddMonoBehaviour(file, bw, 310, 0, 1, 13, "SceneProfile", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(6);
            WritePPtr(w, 0, 311);
            WritePPtr(w, 0, 312);
            WritePPtr(w, 0, 313);
            WritePPtr(w, 0, 314);
            WritePPtr(w, 0, 315);
            WritePPtr(w, 0, 316);
        });
        AddMonoBehaviour(file, bw, 311, 0, 1, 16, "VisualEnvironment", "5C17C888EBEA145BA89EB39B3D43B5DB", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpSkyType.Hdri);
            WriteIntParam(w, false, 0);
            WriteIntParam(w, true, (int)Scene3DHdrpSkyAmbientMode.Dynamic);
        });
        AddMonoBehaviour(file, bw, 312, 0, 1, 17, "HDRISky", "30CB5DC664965CA07732D087562B6B27", w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 30f); // rotation
            WriteIntParam(w, true, (int)Scene3DHdrpSkyIntensityMode.Lux);
            WriteFloatParam(w, false, 0f); // exposure
            WriteFloatParam(w, false, 1f); // multiplier
            WriteFloatParam(w, true, 2.5f); // upperHemisphereLuxValue
            WriteAlignedBool(w, false); w.Write(0f); w.Write(0f); w.Write(0f); // upperHemisphereLuxColor
            WriteFloatParam(w, true, 0.5f); // desiredLuxValue -> scale 0.2
            WriteIntParam(w, false, 0); // updateMode
            WriteFloatParam(w, false, 0f); // updatePeriod
            WriteAlignedBool(w, false); WriteAlignedBool(w, false); // includeSunInBaking
            WriteAlignedBool(w, true); WritePPtr(w, 0, 777); // hdriSky cubemap PPtr
        });
        AddMonoBehaviour(file, bw, 313, 0, 1, 18, "Exposure", "0363343DDEBC3A5B7B76284D9E6A39EA", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpExposureMode.AutomaticHistogram);
            WriteIntParam(w, false, 0); // meteringMode
            WriteIntParam(w, false, 0); // luminanceSource
            WriteFloatParam(w, true, 14.5f); // stale fixedExposure trap!
            WriteFloatParam(w, true, 0f);    // compensation
            WriteFloatParam(w, true, -2.2f); // limitMin
            WriteFloatParam(w, true, -1.8f); // limitMax
        });
        AddMonoBehaviour(file, bw, 314, 0, 1, 19, "Tonemapping", "576439E4EC96257377C83E3FB18A7D38", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpTonemappingMode.Neutral);
        });
        AddMonoBehaviour(file, bw, 315, 0, 1, 20, "Indirect", "569B008D5E16AC2B150193FB0F8BDBDC", w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 2.5f);
            WriteIntParam(w, true, 255);
            WriteFloatParam(w, true, 1.5f);
            WriteIntParam(w, true, 255);
            WriteFloatParam(w, true, 3.0f);
        });
        AddMonoBehaviour(file, bw, 316, 0, 1, 21, "ColorAdj", "84331C03802A1740266F8FFF107F8429", w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 0.1f);
            WriteFloatParam(w, true, 5f);
            WriteColorParam(w, true, 1f, 0.9f, 0.8f, 1f);
            WriteFloatParam(w, false, 0f);
            WriteFloatParam(w, true, 8f);
        });

        // Probe GO #400 + Transform #401 + HDAdditionalReflectionData #402 (stripped binary layout)
        AddGameObjectAndTransform(file, 400, 401, "BakedHdrpProbe", isActive: true, layer: 0, components: [401, 402]);
        AddMonoBehaviour(file, bw, 402, 400, 1, 15, "", "4B06BEB017A114E2C104F5C6EFC307CD", w =>
        {
            byte[] body = new byte[848];
            using var bodyMs = new MemoryStream(body);
            using var bw2 = new BinaryWriter(bodyMs);
            bw2.Seek(16, SeekOrigin.Begin);
            bw2.Write(0); // type = ReflectionProbe
            bw2.Write(0); // mode = Baked
            bw2.Seek(32, SeekOrigin.Begin);
            bw2.Write(1.75f); // multiplier
            bw2.Write(0.9f);  // weight
            bw2.Write(173);   // lightLayer
            bw2.Seek(52, SeekOrigin.Begin);
            bw2.Write(0);     // shape = Box
            bw2.Write(20f); bw2.Write(10f); bw2.Write(30f); // boxSize
            bw2.Write(2f); bw2.Write(2f); bw2.Write(2f);    // blendPos
            bw2.Write(2f); bw2.Write(2f); bw2.Write(2f);    // blendNeg
            bw2.Seek(264, SeekOrigin.Begin);
            bw2.Write(0); // proxy shape = Box
            bw2.Seek(296, SeekOrigin.Begin);
            bw2.Write((byte)1); // useInfluenceVolumeAsProxyVolume
            bw2.Seek(824, SeekOrigin.Begin);
            WritePPtr(bw2, 0, 888); // m_BakedTexture
            WritePPtr(bw2, 0, 0);   // m_CustomTexture
            w.Write(body);
        });

        // Attach reader and also make globalgamemanagers resolve to this same synthetic file
        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        var managers = CreateSyntheticSerializedFile(manager, "globalgamemanagers");
        managers.originalPath = file.originalPath;
        managers.m_Types = file.m_Types;
        managers.m_Objects = file.m_Objects;
        managers.Objects = file.Objects;
        managers.ObjectsDic = file.ObjectsDic;
        managers.ObjectInfoDic = file.ObjectInfoDic;
        managers.reader = file.reader.Clone();

        var probes = new List<Scene3DReflectionProbeInfo>();
        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None, probes);

        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.Null(data.Volumes);
        Assert.NotNull(data.HdrpVolumes);
        Assert.Null(data.HdrpVolumes!.DefaultProfile); // active=0 component was skipped!

        var evaluated = HdrpVolumeSettings.Evaluate(data.HdrpVolumes, Vec3.Zero);
        Assert.Equal(Scene3DHdrpSkyType.Hdri, evaluated.SkyType);
        Assert.Equal(0.2f, evaluated.SkyIntensityMultiplier, precision: 5);
        Assert.Equal(777L, evaluated.HdriSky.Cubemap.PathId);
        Assert.Equal(Scene3DHdrpExposureMode.AutomaticHistogram, evaluated.Exposure.Mode);
        Assert.Equal(-2.0f, evaluated.Exposure.EffectiveEv100, precision: 5);
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, evaluated.TonemappingMode);
        Assert.Equal(2.5f, evaluated.IndirectLighting.IndirectDiffuseMultiplier, precision: 4);
        Assert.Equal(1.5f, evaluated.IndirectLighting.ReflectionLightingMultiplier, precision: 4);
        Assert.Equal(3.0f, evaluated.IndirectLighting.ReflectionProbeIntensityMultiplier, precision: 4);
        Assert.Equal(0.1f, evaluated.ColorAdjustments.PostExposure, precision: 4);
        Assert.Equal(5f, evaluated.ColorAdjustments.Contrast, precision: 4);
        Assert.Equal(8f, evaluated.ColorAdjustments.Saturation, precision: 4);
        Assert.Equal(new Vec3(1f, 0.9f, 0.8f), evaluated.ColorAdjustments.ColorFilter);

        var probe = Assert.Single(probes);
        Assert.True(probe.IsHdrpProbe);
        Assert.True(probe.IsEnabled);
        Assert.Equal(1.75f, probe.Intensity, precision: 4);
        Assert.Equal(0.9f, probe.ProbeWeight, precision: 4);
        Assert.Equal(173u, probe.LightLayerMask);
        Assert.Equal(new Vec3(20f, 10f, 30f), probe.BoxSize);
        Assert.Equal(2f, probe.BlendDistance, precision: 4);
        Assert.Equal(888L, probe.BakedTexture.PathId);
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.version = [2022, 3, 39, 1];
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Unity.RenderPipelines.HighDefinition.Runtime.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
    }

    private static void AddGameObjectAndTransform(SerializedFile file, long goId, long trId, string name, bool isActive, int layer, long[] components)
    {
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        var go = (GameObject)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Components = new PPtr<Component>[components.Length];
        for (int i = 0; i < components.Length; i++)
            go.m_Components[i] = new PPtr<Component>(0, components[i], file);

        var tr = (Transform)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = file;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, file);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = new PPtr<Transform>(0, 0, file);
        tr.m_Children = [];
        go.m_Transform = tr;

        file.Objects.Add(go);
        file.ObjectsDic[goId] = go;
        file.Objects.Add(tr);
        file.ObjectsDic[trId] = tr;
    }

    private static void AddBinaryObject(SerializedFile file, BinaryWriter bw, long pathId, ClassIDType classId, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviour(SerializedFile file, BinaryWriter bw, long pathId, long goPathId, byte enabled, long scriptPathId, string name, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        Align4(bw);
        WritePPtr(bw, 0, scriptPathId);
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        bw.Write(nameBytes.Length);
        bw.Write(nameBytes);
        Align4(bw);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_OldTypeHash = Convert.FromHexString(hashHex)
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)ClassIDType.MonoBehaviour,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
            file.m_Types.Add(new SerializedType { classID = (int)id });
    }

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
    {
        bw.Write(fileId);
        bw.Write(pathId);
    }

    private static void WriteAlignedBool(BinaryWriter bw, bool value)
    {
        bw.Write((byte)(value ? 1 : 0));
        Align4(bw);
    }

    private static void WriteIntParam(BinaryWriter bw, bool ov, int value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteFloatParam(BinaryWriter bw, bool ov, float value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteColorParam(BinaryWriter bw, bool ov, float r, float g, float b, float a)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(r); bw.Write(g); bw.Write(b); bw.Write(a);
    }

    private static void WriteEmptyScalableSetting(BinaryWriter bw)
    {
        bw.Write(0); // values array length
        bw.Write(0); // schema id string length
    }

    private static void Align4(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0)
            for (long i = 0; i < 4 - mod; i++) bw.Write((byte)0);
    }
}
