#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.VisualComparison;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public enum HdrpReferenceSceneKind
{
    Interior,
    Exterior,
    NightLighting,
    IntenseHdrLighting
}

public static class HdrpVisualReferenceBuilder
{
    private const float SensorWidthMm = 36f;
    private const float SensorHeightMm = 24f;
    private const float CameraNear = 0.1f;
    private const float CameraFar = 120f;
    private const int ReflectionFaceSize = 64;
    private const uint InteriorSubsurfaceProfileHash = 0x7A31C201u;
    private const uint NightLanternProfileHash = 0x4E89B513u;

    private static readonly HdrpReferenceSceneKind[] Kinds =
    [
        HdrpReferenceSceneKind.Interior,
        HdrpReferenceSceneKind.Exterior,
        HdrpReferenceSceneKind.NightLighting,
        HdrpReferenceSceneKind.IntenseHdrLighting
    ];

    public static IReadOnlyList<HdrpReferenceSceneKind> AllKinds => Kinds;

    public static SyntheticVisualReferenceScene BuildReferenceScene(
        HdrpReferenceSceneKind kind,
        int width = 640,
        int height = 360)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        return kind switch
        {
            HdrpReferenceSceneKind.Interior => BuildInteriorScene(width, height),
            HdrpReferenceSceneKind.Exterior => BuildExteriorScene(width, height),
            HdrpReferenceSceneKind.NightLighting => BuildNightLightingScene(width, height),
            HdrpReferenceSceneKind.IntenseHdrLighting => BuildIntenseHdrLightingScene(width, height),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported HDRP reference scene kind.")
        };
    }

    public static IReadOnlyList<SyntheticVisualReferenceScene> BuildAllReferenceScenes(
        int width = 640,
        int height = 360)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        var scenes = new SyntheticVisualReferenceScene[Kinds.Length];
        for (int i = 0; i < Kinds.Length; i++)
        {
            scenes[i] = BuildReferenceScene(Kinds[i], width, height);
        }
        return scenes;
    }

    private static SyntheticVisualReferenceScene BuildInteriorScene(int width, int height)
    {
        const float focalMm = 24f;
        var camera = CreateCamera(
            name: "HdrpInteriorCamera",
            positionLh: new Vector3(0f, 0.72f, -4.4f),
            targetLh: new Vector3(0f, 0.15f, 1.0f),
            focalLengthMm: focalMm,
            clearFlags: "SolidColor",
            backgroundColor: [0.06f, 0.045f, 0.032f, 1f]);

        var sceneCamera = BuildSceneCameraInfo(
            camera,
            iso: 400,
            shutterSpeed: 1f / 60f,
            aperture: 2.8f,
            clearColorMode: Scene3DHdrpClearColorMode.Color,
            backgroundColorHdr: new Vector4(0.6f, 0.48f, 0.35f, 1f),
            subsurfaceSampleBudget: 16);

        var builder = new SyntheticVisualReferenceBuilder.SceneAssembly(camera);
        int boxMesh = builder.AddUnitBoxMesh();
        int sphereHigh = builder.AddUvSphereMesh(1f, latSegments: 32, lonSegments: 48);

        int plasterWallMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.84f, 0.79f, 0.72f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.12f));

        int woodFloorMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.42f, 0.28f, 0.17f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.38f));

        int ceilingMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.86f, 0.84f, 0.80f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.10f));

        int pedestalMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.32f, 0.29f, 0.26f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.28f));

        int chromeMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.92f, 0.91f, 0.89f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 1.0f,
            Smoothness: 0.92f));

        int brushedMetalMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.84f, 0.68f, 0.44f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 1.0f,
            Smoothness: 0.64f));

        int clearCoatCeramicMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.16f, 0.34f, 0.56f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.05f,
            Smoothness: 0.78f)
        {
            ClearCoat = 0.88f,
            ClearCoatRoughness = 0.08f,
            HdrpLit = new HdrpLitMaterial
            {
                Feature = HdrpLitFeature.Standard,
                CoatMask = 0.88f,
                EmissiveExposureWeight = 1f
            }
        });

        int subsurfaceMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.90f, 0.64f, 0.50f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.46f)
        {
            SubsurfaceMask = 0.85f,
            SubsurfaceColorLinear = new Vector3(0.95f, 0.44f, 0.22f),
            HdrpLit = new HdrpLitMaterial
            {
                Feature = HdrpLitFeature.Subsurface,
                SubsurfaceMask = 0.85f,
                Thickness = 0.42f,
                ThicknessRemap = new Vector4(0.05f, 0.85f, 0f, 1f),
                TransmissionMask = 0.22f,
                DiffusionProfileHash = InteriorSubsurfaceProfileHash,
                EmissiveExposureWeight = 1f
            }
        });

        int emissiveFixtureMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0f, 0f, 0f, 1f),
            EmissionColorLinear: new Vector4(6.4f, 4.5f, 2.5f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            IsUnlit: true)
        {
            EmissiveExposureWeight = 0.25f
        });

        int tintedGlassMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.28f, 0.52f, 0.62f, 0.36f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.96f,
            AlphaMode: 2,
            IsDoubleSided: true,
            RenderQueue: 3000));

        // Enclosed architectural room shell.
        AddBox(builder, plasterWallMat, boxMesh, new Vector3(0f, 0.85f, 3.85f), new Vector3(10.0f, 5.2f, 0.25f), castShadows: false, receiveShadows: true, probeIndex: 0);
        AddBox(builder, plasterWallMat, boxMesh, new Vector3(-4.85f, 0.85f, 0.8f), new Vector3(0.25f, 5.2f, 11.2f), castShadows: false, receiveShadows: true, probeIndex: 0);
        AddBox(builder, plasterWallMat, boxMesh, new Vector3(4.85f, 0.85f, 0.8f), new Vector3(0.25f, 5.2f, 11.2f), castShadows: false, receiveShadows: true, probeIndex: 0);
        AddBox(builder, woodFloorMat, boxMesh, new Vector3(0f, -1.65f, 0.8f), new Vector3(10.0f, 0.25f, 11.2f), castShadows: false, receiveShadows: true, probeIndex: 0);
        AddBox(builder, ceilingMat, boxMesh, new Vector3(0f, 2.86f, 0.8f), new Vector3(10.0f, 0.25f, 11.2f), castShadows: false, receiveShadows: true, probeIndex: 0);

        // Recessed ceiling emissive fixture.
        var fixturePos = new Vector3(0f, 2.66f, 2.25f);
        var fixtureScale = new Vector3(2.4f, 0.14f, 0.72f);
        AddBox(builder, emissiveFixtureMat, boxMesh, fixturePos, fixtureScale, castShadows: false, receiveShadows: false, probeIndex: -1);

        // Metallic probes resting on a pedestal.
        AddBox(builder, pedestalMat, boxMesh, new Vector3(-1.85f, -0.95f, 0.9f), new Vector3(1.8f, 1.15f, 1.2f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddSphere(builder, chromeMat, sphereHigh, new Vector3(-2.15f, 0.18f, 0.78f), 0.56f, probeIndex: 0);
        AddSphere(builder, brushedMetalMat, sphereHigh, new Vector3(-1.18f, 0.04f, 1.05f), 0.42f, probeIndex: 0);

        // Clear-coat ceramic and subsurface calibration spheres.
        AddBox(builder, pedestalMat, boxMesh, new Vector3(0.45f, -1.05f, 1.1f), new Vector3(2.0f, 0.95f, 1.2f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddSphere(builder, clearCoatCeramicMat, sphereHigh, new Vector3(-0.02f, 0.05f, 0.95f), 0.50f, probeIndex: 0);
        AddSphere(builder, subsurfaceMat, sphereHigh, new Vector3(1.02f, 0.02f, 1.12f), 0.48f, probeIndex: 0);

        // Dielectric calibration blocks along back-left wall.
        var blockColors = new[]
        {
            new Vector3(0.76f, 0.22f, 0.18f),
            new Vector3(0.24f, 0.62f, 0.30f),
            new Vector3(0.78f, 0.72f, 0.58f)
        };
        for (int i = 0; i < blockColors.Length; i++)
        {
            int blockMat = builder.AddMaterial(new FallbackPbrMaterialData(
                BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(blockColors[i], 1f),
                EmissionColorLinear: Vector4.Zero,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.22f + i * 0.18f));
            AddBox(builder, blockMat, boxMesh, new Vector3(-3.0f + i * 0.75f, -1.18f, 2.55f), new Vector3(0.55f, 0.68f, 0.55f), castShadows: true, receiveShadows: true, probeIndex: 0);
        }

        // Dark tinted glass room divider positioned on the right foreground.
        var dividerPos = new Vector3(2.25f, 0.25f, 0.45f);
        var dividerScale = new Vector3(1.45f, 2.6f, 0.08f);
        AddBox(builder, tintedGlassMat, boxMesh, dividerPos, dividerScale, castShadows: false, receiveShadows: true, probeIndex: 0);

        var envCubemap = BuildHdrCubemapTexture(ReflectionFaceSize, HdrpReferenceSceneKind.Interior);
        var probeEntry = CreateHdrpReflectionProbe(
            name: "InteriorBoxProbe",
            positionLh: new Vector3(0f, 0.75f, 0.8f),
            boxMinLh: new Vector3(-4.8f, -1.6f, -4.6f),
            boxMaxLh: new Vector3(4.8f, 2.8f, 3.8f),
            intensity: 1.0f,
            blendDistance: 0.35f,
            boxProjection: true,
            cubemap: envCubemap);

        var spotPosLh = new Vector3(0f, 2.52f, 2.15f);
        var spotDirLh = Vector3.Normalize(new Vector3(0f, 0f, 1.0f) - spotPosLh);
        float spotPhysCd = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Spot, intensity: 4200f, lightUnit: 0, outerSpotAngleDeg: 105f, enableSpotReflector: true);
        var ceilingSpot = CreateHdrpLight(
            name: "InteriorCeilingHalogenSpot",
            kind: LightType.Spot,
            positionLh: spotPosLh,
            directionLh: spotDirLh,
            colorRgb: Vector3.One,
            physicalIntensity: spotPhysCd,
            range: 14f,
            lightUnit: 0,
            colorTemperature: 3000f,
            spotAngle: 105f,
            innerSpotAngle: 58f,
            castShadows: true,
            enableSpotReflector: true);

        float keyPointPhysCd = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Point, intensity: 7200f, lightUnit: 0);
        var keyPoint = CreateHdrpLight(
            name: "InteriorWarmKeyPoint",
            kind: LightType.Point,
            positionLh: new Vector3(0.45f, 1.85f, -1.45f),
            directionLh: -Vector3.UnitY,
            colorRgb: Vector3.One,
            physicalIntensity: keyPointPhysCd,
            range: 15f,
            lightUnit: 0,
            colorTemperature: 2700f,
            castShadows: false);

        float fillPointPhysCd = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Point, intensity: 5200f, lightUnit: 0);
        var fillPoint = CreateHdrpLight(
            name: "InteriorWarmFillPoint",
            kind: LightType.Point,
            positionLh: new Vector3(-2.65f, 1.65f, -2.0f),
            directionLh: -Vector3.UnitY,
            colorRgb: Vector3.One,
            physicalIntensity: fillPointPhysCd,
            range: 14f,
            lightUnit: 0,
            colorTemperature: 3200f,
            castShadows: false);

        var diffusionProfiles = new Scene3DHdrpDiffusionProfile[]
        {
            new(
                Hash: InteriorSubsurfaceProfileHash,
                ScatteringDistance: new Vector3(1.25f, 0.48f, 0.24f),
                ScatteringDistanceMultiplier: 1.0f,
                TransmissionTintLinear: new Vector3(0.95f, 0.42f, 0.20f),
                ThicknessRemap: new Vector2(0.05f, 0.85f),
                WorldScale: 100f,
                Ior: 1.42f,
                TransmissionMode: 1u,
                TexturingMode: 0u)
        };

        var defaultVolume = new Scene3DHdrpVolume(
            IsGlobal: true,
            Priority: 0f,
            Weight: 1f,
            BlendDistance: 0f,
            Layer: 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(
                SkyType: Scene3DHdrpSkyType.None,
                SkyAmbientMode: Scene3DHdrpSkyAmbientMode.Dynamic),
            Exposure: new Scene3DHdrpExposureOverride(
                Mode: Scene3DHdrpExposureMode.UsePhysicalCamera,
                Compensation: 0f),
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces),
            AmbientOcclusion: new Scene3DHdrpAoOverride(
                Intensity: 0.75f,
                DirectLightingStrength: 0.2f,
                Radius: 0.65f,
                SpecularOcclusion: 0.5f,
                StepCount: 8,
                MaximumRadiusInPixels: 48));

        var environment = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HasRenderSettings = true,
            AmbientMode = 1,
            AmbientSkyColor = new Vector3(0.18f, 0.14f, 0.10f),
            AmbientEquatorColor = new Vector3(0.14f, 0.11f, 0.08f),
            AmbientGroundColor = new Vector3(0.07f, 0.05f, 0.04f),
            AmbientIntensity = 0.8f,
            ReflectionIntensity = 1.0f,
            FogEnabled = false,
            HdrpSettings = new Scene3DHdrpFrameSettings(
                LightLayers: true,
                Decals: false,
                DecalBufferCount: 0,
                HdrpGeneration: 14,
                SubsurfaceSampleBudget: 16,
                SupportedLitShaderMode: 2),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: defaultVolume,
                Volumes: [],
                LensAttenuationMode: 0,
                DefaultVolumeLayerMask: 1u,
                DiffusionProfiles: diffusionProfiles)
        };

        var lights = new[] { ceilingSpot, keyPoint, fillPoint };
        var effective = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, environment) with
        {
            Camera = sceneCamera
        };

        var rois = new VisualRegionOfInterest[]
        {
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("RoomWallMatte", VisualReferenceProbeKind.DielectricMaterials, new Vector3(-0.9f, 0.9f, 3.65f), new Vector3(1.1f, 2.1f, 3.95f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("MetallicProbe", VisualReferenceProbeKind.MetallicMaterials, new Vector3(-2.72f, -0.40f, 0.22f), new Vector3(-0.74f, 0.76f, 1.48f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("CoatAndSubsurface", VisualReferenceProbeKind.RoughSurfaces, new Vector3(-0.54f, -0.48f, 0.44f), new Vector3(1.52f, 0.58f, 1.62f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("EmissiveFixture", VisualReferenceProbeKind.HdrEmissiveMaterials, fixturePos - fixtureScale * 0.5f, fixturePos + fixtureScale * 0.5f, camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("GlassDivider", VisualReferenceProbeKind.Glass, dividerPos - dividerScale * 0.5f, dividerPos + dividerScale * 0.5f, camera, width, height)
        };

        var includedProbes = rois.Select(static r => r.ProbeKind).Distinct().ToArray();
        var metadata = BuildHdrpMetadata(
            referenceId: "hdrp-reference-interior",
            sceneName: "HdrpInteriorReference",
            viewName: "WarmTungstenShowcase",
            width: width,
            height: height,
            camera: camera,
            lights: lights,
            environment: environment,
            volumeSettings: new VisualVolumeSettings(
                HasVolume: true,
                TonemappingMode: "ACES",
                BloomEnabled: false,
                BloomThreshold: 0f,
                BloomIntensity: 0f,
                BloomScatter: 0f,
                PostExposure: 0f,
                Contrast: 0f,
                Saturation: 0f,
                VignetteIntensity: 0f,
                FogEnabled: false,
                FogMode: "None",
                FogColor: [0f, 0f, 0f],
                FogDensity: 0f,
                FogStartDistance: 0f,
                FogEndDistance: 0f),
            probes: includedProbes,
            rois: rois,
            skyLabel: "HDRP/None",
            shadowCascades: 1);

        return new SyntheticVisualReferenceScene
        {
            Metadata = metadata,
            Camera = camera,
            EffectiveLighting = effective,
            RegionsOfInterest = rois,
            IncludedProbes = includedProbes,
            Meshes = builder.Meshes,
            Materials = builder.Materials,
            Draws = builder.Draws,
            EnvironmentCubemap = envCubemap,
            EnvironmentCubemapFormat = TextureFormat.RGBAHalf,
            EnvironmentCubemapIsHdr = true,
            ReflectionProbes = [probeEntry]
        };
    }

    private static SyntheticVisualReferenceScene BuildExteriorScene(int width, int height)
    {
        const float focalMm = 28f;
        var camera = CreateCamera(
            name: "HdrpExteriorCamera",
            positionLh: new Vector3(0f, 1.55f, -7.8f),
            targetLh: new Vector3(0f, 0.72f, 1.2f),
            focalLengthMm: focalMm,
            clearFlags: "Skybox",
            backgroundColor: [0.22f, 0.44f, 0.78f, 1f]);

        var sceneCamera = BuildSceneCameraInfo(
            camera,
            iso: 200,
            shutterSpeed: 1f / 200f,
            aperture: 16f,
            clearColorMode: Scene3DHdrpClearColorMode.Sky,
            backgroundColorHdr: new Vector4(0.22f, 0.44f, 0.78f, 1f),
            subsurfaceSampleBudget: 8);

        var builder = new SyntheticVisualReferenceBuilder.SceneAssembly(camera);
        int boxMesh = builder.AddUnitBoxMesh();
        int sphereHigh = builder.AddUvSphereMesh(1f, latSegments: 32, lonSegments: 48);

        int plazaGroundMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.68f, 0.66f, 0.62f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.20f));

        int concreteMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.64f, 0.63f, 0.60f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.14f));

        int goldMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(1.000f, 0.782f, 0.344f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 1.0f,
            Smoothness: 0.88f));

        int chromeMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.92f, 0.93f, 0.94f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 1.0f,
            Smoothness: 0.95f));

        int automotiveCoatMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.76f, 0.10f, 0.12f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.32f,
            Smoothness: 0.74f)
        {
            ClearCoat = 0.95f,
            ClearCoatRoughness = 0.06f,
            HdrpLit = new HdrpLitMaterial
            {
                Feature = HdrpLitFeature.Standard,
                CoatMask = 0.95f,
                EmissiveExposureWeight = 1f
            }
        });

        int glassPanelMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.55f, 0.80f, 0.95f, 0.30f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.97f,
            AlphaMode: 2,
            IsDoubleSided: true,
            RenderQueue: 3000));

        int daylightSignMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0f, 0f, 0f, 1f),
            EmissionColorLinear: new Vector4(2.6f, 1.5f, 0.25f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            IsUnlit: true)
        {
            EmissiveExposureWeight = 0f
        });

        // Sunlit plaza ground plane.
        AddBox(builder, plazaGroundMat, boxMesh, new Vector3(0f, -0.25f, 10f), new Vector3(60f, 0.5f, 60f), castShadows: false, receiveShadows: true, probeIndex: 0);

        // Concrete architectural pillar casting diagonal shadow across the plaza.
        var pillarPos = new Vector3(-2.85f, 1.65f, 1.6f);
        var pillarScale = new Vector3(1.1f, 3.3f, 1.1f);
        AddBox(builder, concreteMat, boxMesh, pillarPos, pillarScale, castShadows: true, receiveShadows: true, probeIndex: 0);

        // Metallic gold and chrome spheres.
        AddSphere(builder, goldMat, sphereHigh, new Vector3(-0.35f, 0.72f, 0.4f), 0.72f, probeIndex: 0);
        AddSphere(builder, chromeMat, sphereHigh, new Vector3(1.05f, 0.62f, 0.85f), 0.62f, probeIndex: 0);

        // Clear-coat automotive sphere.
        AddSphere(builder, automotiveCoatMat, sphereHigh, new Vector3(2.45f, 0.64f, 1.4f), 0.64f, probeIndex: 0);

        // Dielectric color calibration blocks.
        var swatches = new[]
        {
            new Vector3(0.80f, 0.20f, 0.16f),
            new Vector3(0.18f, 0.66f, 0.28f),
            new Vector3(0.18f, 0.36f, 0.82f)
        };
        for (int i = 0; i < swatches.Length; i++)
        {
            int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(swatches[i], 1f),
                EmissionColorLinear: Vector4.Zero,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                Metallic: 0f,
                Smoothness: 0.26f + i * 0.2f));
            AddBox(builder, mat, boxMesh, new Vector3(-0.9f + i * 0.85f, 0.36f, 3.2f), new Vector3(0.62f, 0.72f, 0.62f), castShadows: true, receiveShadows: true, probeIndex: 0);
        }

        // Glass panel and daylight emissive signage.
        AddBox(builder, glassPanelMat, boxMesh, new Vector3(2.25f, 1.05f, 3.4f), new Vector3(1.3f, 2.0f, 0.08f), castShadows: false, receiveShadows: true, probeIndex: 0);
        var signPos = new Vector3(-2.85f, 2.45f, 0.96f);
        var signScale = new Vector3(0.92f, 0.52f, 0.10f);
        AddBox(builder, daylightSignMat, boxMesh, signPos, signScale, castShadows: false, receiveShadows: false, probeIndex: -1);

        var envCubemap = BuildHdrCubemapTexture(ReflectionFaceSize, HdrpReferenceSceneKind.Exterior);
        var probeEntry = CreateHdrpReflectionProbe(
            name: "ExteriorPlazaProbe",
            positionLh: new Vector3(0f, 1.6f, 1.0f),
            boxMinLh: new Vector3(-16f, -1f, -12f),
            boxMaxLh: new Vector3(16f, 12f, 18f),
            intensity: 1.0f,
            blendDistance: 1.0f,
            boxProjection: false,
            cubemap: envCubemap);

        var sunDirLh = Vector3.Normalize(new Vector3(0.48f, -0.62f, 0.62f));
        float sunPhysLux = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Directional, intensity: 100000f, lightUnit: 2);
        var sun = CreateHdrpLight(
            name: "ExteriorDaylightSun",
            kind: LightType.Directional,
            positionLh: new Vector3(-12f, 16f, -12f),
            directionLh: sunDirLh,
            colorRgb: Vector3.One,
            physicalIntensity: sunPhysLux,
            range: 200f,
            lightUnit: 2,
            colorTemperature: 5800f,
            castShadows: true,
            isSun: true);

        var defaultVolume = new Scene3DHdrpVolume(
            IsGlobal: true,
            Priority: 0f,
            Weight: 1f,
            BlendDistance: 0f,
            Layer: 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(
                SkyType: Scene3DHdrpSkyType.PhysicallyBased,
                SkyAmbientMode: Scene3DHdrpSkyAmbientMode.Dynamic),
            PhysicallyBasedSky: new Scene3DHdrpPhysicallyBasedSkyOverride(
                Sky: new Scene3DHdrpSkyBaseOverride(
                    Rotation: 0f,
                    IntensityMode: Scene3DHdrpSkyIntensityMode.Lux,
                    Exposure: 0f,
                    Multiplier: 1f,
                    UpperHemisphereLuxValue: 1.0f,
                    DesiredLuxValue: 20000f),
                ModelType: Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple,
                AirDensityR: 0.05976f,
                AirDensityG: 0.1394f,
                AirDensityB: 0.331f,
                AirTint: Vector3.One,
                AerosolDensity: 0.42f,
                AerosolTint: new Vector3(0.95f, 0.96f, 1.0f),
                AerosolAnisotropy: 0.55f,
                GroundTint: new Vector3(0.28f, 0.27f, 0.24f),
                HorizonTint: new Vector3(0.95f, 0.97f, 1.0f),
                ZenithTint: new Vector3(0.75f, 0.88f, 1.0f),
                HorizonZenithShift: 0f,
                ColorSaturation: 1.0f),
            Exposure: new Scene3DHdrpExposureOverride(
                Mode: Scene3DHdrpExposureMode.UsePhysicalCamera,
                Compensation: 0f),
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces),
            Fog: new Scene3DHdrpFogOverride(
                Enabled: true,
                ColorMode: 1,
                ColorLinear: new Vector3(0.45f, 0.58f, 0.78f),
                TintLinear: new Vector3(0.90f, 0.94f, 1.0f),
                MaxFogDistance: 120f,
                MipFogMaxMip: 0.5f,
                MipFogNear: 15f,
                MipFogFar: 95f,
                BaseHeight: 0f,
                MaximumHeight: 28f,
                MeanFreePath: 140f,
                EnableVolumetricFog: false));

        var environment = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HasRenderSettings = true,
            AmbientMode = 0,
            ReflectionIntensity = 1.0f,
            FogEnabled = true,
            FogMode = 2,
            FogColor = new Vector3(0.62f, 0.74f, 0.90f),
            FogDensity = 0.004f,
            HdrpSettings = new Scene3DHdrpFrameSettings(
                LightLayers: true,
                Decals: false,
                DecalBufferCount: 0,
                HdrpGeneration: 14,
                SubsurfaceSampleBudget: 8,
                SupportedLitShaderMode: 2),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: defaultVolume,
                Volumes: [],
                LensAttenuationMode: 0,
                DefaultVolumeLayerMask: 1u)
        };

        var lights = new[] { sun };
        var effective = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, environment) with
        {
            Camera = sceneCamera
        };

        var rois = new VisualRegionOfInterest[]
        {
            new("DaylightSky", VisualReferenceProbeKind.LinearGradients, (width * 2) / 5, 6, (width * 2) / 5, height / 6),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("SunlitGround", VisualReferenceProbeKind.DielectricMaterials, new Vector3(-1.2f, -0.05f, -3.2f), new Vector3(1.8f, 0.05f, -1.0f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("MetallicDaylight", VisualReferenceProbeKind.MetallicMaterials, new Vector3(-1.10f, 0.0f, -0.35f), new Vector3(1.70f, 1.48f, 1.50f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("ShadowedPillar", VisualReferenceProbeKind.RoughSurfaces, new Vector3(pillarPos.X - 0.55f, 0.10f, pillarPos.Z - 0.55f), new Vector3(pillarPos.X + 0.55f, 1.85f, pillarPos.Z + 0.55f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("DaylightEmissive", VisualReferenceProbeKind.HdrEmissiveMaterials, signPos - signScale * 0.5f, signPos + signScale * 0.5f, camera, width, height)
        };

        var includedProbes = rois.Select(static r => r.ProbeKind).Distinct().ToArray();
        var metadata = BuildHdrpMetadata(
            referenceId: "hdrp-reference-exterior",
            sceneName: "HdrpExteriorReference",
            viewName: "SunnyPlazaDaylight",
            width: width,
            height: height,
            camera: camera,
            lights: lights,
            environment: environment,
            volumeSettings: new VisualVolumeSettings(
                HasVolume: true,
                TonemappingMode: "ACES",
                BloomEnabled: false,
                BloomThreshold: 0f,
                BloomIntensity: 0f,
                BloomScatter: 0f,
                PostExposure: 0f,
                Contrast: 0f,
                Saturation: 0f,
                VignetteIntensity: 0f,
                FogEnabled: true,
                FogMode: "HDRPHeightFog",
                FogColor: [0.45f, 0.58f, 0.78f],
                FogDensity: 0.004f,
                FogStartDistance: 15f,
                FogEndDistance: 120f),
            probes: includedProbes,
            rois: rois,
            skyLabel: "HDRP/PhysicallyBasedSky",
            shadowCascades: 4);

        return new SyntheticVisualReferenceScene
        {
            Metadata = metadata,
            Camera = camera,
            EffectiveLighting = effective,
            RegionsOfInterest = rois,
            IncludedProbes = includedProbes,
            Meshes = builder.Meshes,
            Materials = builder.Materials,
            Draws = builder.Draws,
            EnvironmentCubemap = envCubemap,
            EnvironmentCubemapFormat = TextureFormat.RGBAHalf,
            EnvironmentCubemapIsHdr = true,
            ReflectionProbes = [probeEntry]
        };
    }

    private static SyntheticVisualReferenceScene BuildNightLightingScene(int width, int height)
    {
        const float focalMm = 28f;
        var camera = CreateCamera(
            name: "HdrpNightCamera",
            positionLh: new Vector3(0f, 1.45f, -7.2f),
            targetLh: new Vector3(0f, 0.78f, 1.0f),
            focalLengthMm: focalMm,
            clearFlags: "Skybox",
            backgroundColor: [0.015f, 0.025f, 0.06f, 1f]);

        var sceneCamera = BuildSceneCameraInfo(
            camera,
            iso: 1600,
            shutterSpeed: 1f / 15f,
            aperture: 2.0f,
            clearColorMode: Scene3DHdrpClearColorMode.Sky,
            backgroundColorHdr: new Vector4(0.02f, 0.035f, 0.09f, 1f),
            subsurfaceSampleBudget: 12);

        var builder = new SyntheticVisualReferenceBuilder.SceneAssembly(camera);
        int boxMesh = builder.AddUnitBoxMesh();
        int sphereHigh = builder.AddUvSphereMesh(1f, latSegments: 32, lonSegments: 48);

        int wetAsphaltMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.16f, 0.17f, 0.19f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.02f,
            Smoothness: 0.80f));

        int wallMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.26f, 0.27f, 0.31f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.16f));

        int chromeRailingMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.90f, 0.91f, 0.94f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 1.0f,
            Smoothness: 0.90f));

        int frostedLampGlassMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.95f, 0.82f, 0.62f, 0.48f),
            EmissionColorLinear: new Vector4(1.4f, 0.85f, 0.35f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.48f,
            AlphaMode: 2,
            IsDoubleSided: true,
            RenderQueue: 3000)
        {
            EmissiveExposureWeight = 0.05f
        });

        int subsurfaceLanternMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SyntheticVisualReferenceBuilder.SrgbToLinearVec4(new Vector3(0.96f, 0.72f, 0.38f), 1f),
            EmissionColorLinear: new Vector4(1.8f, 0.92f, 0.28f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.42f)
        {
            EmissiveExposureWeight = 0.08f,
            SubsurfaceMask = 0.90f,
            SubsurfaceColorLinear = new Vector3(1.0f, 0.55f, 0.20f),
            HdrpLit = new HdrpLitMaterial
            {
                Feature = HdrpLitFeature.Subsurface,
                SubsurfaceMask = 0.90f,
                Thickness = 0.35f,
                ThicknessRemap = new Vector4(0.05f, 0.8f, 0f, 1f),
                TransmissionMask = 0.35f,
                DiffusionProfileHash = NightLanternProfileHash,
                EmissiveExposureWeight = 0.08f
            }
        });

        int neonSignMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0f, 0f, 0f, 1f),
            EmissionColorLinear: new Vector4(0.45f, 3.8f, 5.2f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            IsUnlit: true)
        {
            EmissiveExposureWeight = 0.05f
        });

        // Wet glossy asphalt courtyard ground and low architectural enclosure leaving night sky open above.
        AddBox(builder, wetAsphaltMat, boxMesh, new Vector3(0f, -0.25f, 6f), new Vector3(36f, 0.5f, 36f), castShadows: false, receiveShadows: true, probeIndex: 0);
        AddBox(builder, wallMat, boxMesh, new Vector3(-3.8f, 0.95f, 2.2f), new Vector3(0.4f, 1.9f, 5.2f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddBox(builder, wallMat, boxMesh, new Vector3(3.15f, 1.05f, 3.6f), new Vector3(3.2f, 2.1f, 0.45f), castShadows: true, receiveShadows: true, probeIndex: 0);

        // Streetlamp post and frosted lamp head.
        AddBox(builder, chromeRailingMat, boxMesh, new Vector3(-1.55f, 1.65f, 0.25f), new Vector3(0.14f, 3.3f, 0.14f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddSphere(builder, frostedLampGlassMat, sphereHigh, new Vector3(-1.55f, 3.32f, 0.05f), 0.28f, probeIndex: 0);

        // Metallic railing and reflective sphere.
        AddBox(builder, chromeRailingMat, boxMesh, new Vector3(-0.35f, 0.72f, 1.0f), new Vector3(1.85f, 0.10f, 0.10f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddSphere(builder, chromeRailingMat, sphereHigh, new Vector3(-0.25f, 0.55f, 0.15f), 0.55f, probeIndex: 0);

        // Subsurface lantern globe on low plinth.
        AddBox(builder, wallMat, boxMesh, new Vector3(1.45f, 0.32f, 0.75f), new Vector3(0.68f, 0.64f, 0.68f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddSphere(builder, subsurfaceLanternMat, sphereHigh, new Vector3(1.45f, 1.04f, 0.75f), 0.38f, probeIndex: 0);

        // Vivid neon emissive sign mounted on right wall.
        var neonPos = new Vector3(2.45f, 1.48f, 3.22f);
        var neonScale = new Vector3(1.35f, 0.55f, 0.12f);
        AddBox(builder, neonSignMat, boxMesh, neonPos, neonScale, castShadows: false, receiveShadows: false, probeIndex: -1);

        var envCubemap = BuildHdrCubemapTexture(ReflectionFaceSize, HdrpReferenceSceneKind.NightLighting);
        var probeEntry = CreateHdrpReflectionProbe(
            name: "NightCourtyardProbe",
            positionLh: new Vector3(0f, 1.4f, 0.8f),
            boxMinLh: new Vector3(-12f, -1f, -10f),
            boxMaxLh: new Vector3(12f, 8f, 12f),
            intensity: 1.0f,
            blendDistance: 0.8f,
            boxProjection: false,
            cubemap: envCubemap);

        var moonDirLh = Vector3.Normalize(new Vector3(-0.42f, -0.52f, 0.74f));
        float moonPhysLux = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Directional, intensity: 0.5f, lightUnit: 2);
        var moonlight = CreateHdrpLight(
            name: "NightMoonlight",
            kind: LightType.Directional,
            positionLh: new Vector3(10f, 12f, -10f),
            directionLh: moonDirLh,
            colorRgb: Vector3.One,
            physicalIntensity: moonPhysLux,
            range: 200f,
            lightUnit: 2,
            colorTemperature: 9000f,
            castShadows: true,
            isSun: true);

        var lampPosLh = new Vector3(-1.55f, 3.25f, -0.2f);
        var lampDirLh = Vector3.Normalize(new Vector3(-1.35f, 0f, 0.15f) - lampPosLh);
        float lampPhysCd = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Spot, intensity: 800f, lightUnit: 1);
        var streetlamp = CreateHdrpLight(
            name: "NightStreetlampSpot",
            kind: LightType.Spot,
            positionLh: lampPosLh,
            directionLh: lampDirLh,
            colorRgb: Vector3.One,
            physicalIntensity: lampPhysCd,
            range: 18f,
            lightUnit: 1,
            colorTemperature: 2400f,
            spotAngle: 78f,
            innerSpotAngle: 42f,
            castShadows: true);

        float lanternPhysCd = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Point, intensity: 250f, lightUnit: 0);
        var lantern = CreateHdrpLight(
            name: "NightLanternPoint",
            kind: LightType.Point,
            positionLh: new Vector3(1.45f, 1.32f, 0.35f),
            directionLh: -Vector3.UnitY,
            colorRgb: Vector3.One,
            physicalIntensity: lanternPhysCd,
            range: 11f,
            lightUnit: 0,
            colorTemperature: 2200f,
            castShadows: false);

        var diffusionProfiles = new Scene3DHdrpDiffusionProfile[]
        {
            new(
                Hash: NightLanternProfileHash,
                ScatteringDistance: new Vector3(1.6f, 0.85f, 0.30f),
                ScatteringDistanceMultiplier: 1.0f,
                TransmissionTintLinear: new Vector3(1.0f, 0.56f, 0.18f),
                ThicknessRemap: new Vector2(0.05f, 0.8f),
                WorldScale: 100f,
                Ior: 1.45f,
                TransmissionMode: 1u,
                TexturingMode: 0u)
        };

        var defaultVolume = new Scene3DHdrpVolume(
            IsGlobal: true,
            Priority: 0f,
            Weight: 1f,
            BlendDistance: 0f,
            Layer: 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(
                SkyType: Scene3DHdrpSkyType.Gradient,
                SkyAmbientMode: Scene3DHdrpSkyAmbientMode.Dynamic),
            GradientSky: new Scene3DHdrpGradientSkyOverride(
                Sky: new Scene3DHdrpSkyBaseOverride(
                    Rotation: 0f,
                    IntensityMode: Scene3DHdrpSkyIntensityMode.Exposure,
                    Exposure: -1.2f,
                    Multiplier: 1f),
                Top: new Vector3(0.035f, 0.068f, 0.18f),
                Middle: new Vector3(0.075f, 0.12f, 0.25f),
                Bottom: new Vector3(0.015f, 0.020f, 0.035f),
                GradientDiffusion: 1.15f),
            Exposure: new Scene3DHdrpExposureOverride(
                Mode: Scene3DHdrpExposureMode.UsePhysicalCamera,
                Compensation: 0f),
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces),
            Bloom: new Scene3DHdrpBloomOverride(
                Threshold: 1.0f,
                Intensity: 0.35f,
                Scatter: 0.45f,
                TintLinear: Vector3.One,
                DirtIntensity: 0f),
            Fog: new Scene3DHdrpFogOverride(
                Enabled: true,
                ColorMode: 0,
                ColorLinear: new Vector3(0.018f, 0.028f, 0.065f),
                TintLinear: Vector3.One,
                MaxFogDistance: 65f,
                MipFogMaxMip: 0.4f,
                MipFogNear: 10f,
                MipFogFar: 55f,
                BaseHeight: 0f,
                MaximumHeight: 16f,
                MeanFreePath: 52f,
                EnableVolumetricFog: false));

        var environment = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HasRenderSettings = true,
            AmbientMode = 0,
            ReflectionIntensity = 1.0f,
            FogEnabled = true,
            FogMode = 2,
            FogColor = new Vector3(0.04f, 0.06f, 0.14f),
            FogDensity = 0.012f,
            HdrpSettings = new Scene3DHdrpFrameSettings(
                LightLayers: true,
                Decals: false,
                DecalBufferCount: 0,
                HdrpGeneration: 14,
                SubsurfaceSampleBudget: 12,
                SupportedLitShaderMode: 2),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: defaultVolume,
                Volumes: [],
                LensAttenuationMode: 0,
                DefaultVolumeLayerMask: 1u,
                DiffusionProfiles: diffusionProfiles)
        };

        var lights = new[] { moonlight, streetlamp, lantern };
        var effective = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, environment) with
        {
            Camera = sceneCamera
        };

        var rois = new VisualRegionOfInterest[]
        {
            new("NightSky", VisualReferenceProbeKind.LinearGradients, width / 2, 6, (width * 3) / 8, height / 6),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("StreetlampPool", VisualReferenceProbeKind.DielectricMaterials, new Vector3(-2.35f, -0.05f, -1.0f), new Vector3(-0.95f, 0.05f, 0.9f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("NightMetallic", VisualReferenceProbeKind.MetallicMaterials, new Vector3(-0.82f, 0.0f, -0.42f), new Vector3(0.32f, 1.12f, 0.72f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("NeonEmissive", VisualReferenceProbeKind.HdrEmissiveMaterials, neonPos - neonScale * 0.5f, neonPos + neonScale * 0.5f, camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("ShadowCorner", VisualReferenceProbeKind.RoughSurfaces, new Vector3(-3.65f, 0.15f, 1.4f), new Vector3(-2.65f, 1.25f, 3.8f), camera, width, height)
        };

        var includedProbes = rois.Select(static r => r.ProbeKind).Distinct().ToArray();
        var metadata = BuildHdrpMetadata(
            referenceId: "hdrp-reference-night-lighting",
            sceneName: "HdrpNightLightingReference",
            viewName: "WetCourtyardNight",
            width: width,
            height: height,
            camera: camera,
            lights: lights,
            environment: environment,
            volumeSettings: new VisualVolumeSettings(
                HasVolume: true,
                TonemappingMode: "ACES",
                BloomEnabled: true,
                BloomThreshold: 1.0f,
                BloomIntensity: 0.35f,
                BloomScatter: 0.45f,
                PostExposure: 0f,
                Contrast: 0f,
                Saturation: 0f,
                VignetteIntensity: 0f,
                FogEnabled: true,
                FogMode: "HDRPHeightFog",
                FogColor: [0.018f, 0.028f, 0.065f],
                FogDensity: 0.012f,
                FogStartDistance: 10f,
                FogEndDistance: 65f),
            probes: includedProbes,
            rois: rois,
            skyLabel: "HDRP/GradientSky",
            shadowCascades: 4);

        return new SyntheticVisualReferenceScene
        {
            Metadata = metadata,
            Camera = camera,
            EffectiveLighting = effective,
            RegionsOfInterest = rois,
            IncludedProbes = includedProbes,
            Meshes = builder.Meshes,
            Materials = builder.Materials,
            Draws = builder.Draws,
            EnvironmentCubemap = envCubemap,
            EnvironmentCubemapFormat = TextureFormat.RGBAHalf,
            EnvironmentCubemapIsHdr = true,
            ReflectionProbes = [probeEntry]
        };
    }

    private static SyntheticVisualReferenceScene BuildIntenseHdrLightingScene(int width, int height)
    {
        const float focalMm = 30f;
        var camera = CreateCamera(
            name: "HdrpIntenseHdrCamera",
            positionLh: new Vector3(0f, 1.42f, -7.8f),
            targetLh: new Vector3(0f, 0.68f, 1.2f),
            focalLengthMm: focalMm,
            clearFlags: "Skybox",
            backgroundColor: [0.24f, 0.48f, 0.85f, 1f]);

        var sceneCamera = BuildSceneCameraInfo(
            camera,
            iso: 100,
            shutterSpeed: 1f / 250f,
            aperture: 11f,
            clearColorMode: Scene3DHdrpClearColorMode.Sky,
            backgroundColorHdr: new Vector4(0.24f, 0.48f, 0.85f, 1f),
            subsurfaceSampleBudget: 8);

        var builder = new SyntheticVisualReferenceBuilder.SceneAssembly(camera);
        int boxMesh = builder.AddUnitBoxMesh();
        int sphereHigh = builder.AddUvSphereMesh(1f, latSegments: 32, lonSegments: 48);

        int stageGroundMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.22f, 0.22f, 0.23f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.22f));

        int alcoveMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.14f, 0.14f, 0.15f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.10f));

        int card4Mat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.04f, 0.04f, 0.04f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.06f));

        int card18Mat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.18f, 0.18f, 0.18f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.06f));

        int card90Mat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.90f, 0.90f, 0.90f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.06f));

        int mirrorChromeMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.96f, 0.97f, 0.98f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 1.0f,
            Smoothness: 0.98f));

        int mirrorGoldMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(1.000f, 0.782f, 0.344f, 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 1.0f,
            Smoothness: 0.95f));

        // High-radiance strips contrasting exposure-invariant (weight=0, display-space HDR) and physical Nit (weight=1) emission.
        int emitterUnexposedMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0f, 0f, 0f, 1f),
            EmissionColorLinear: new Vector4(12.0f, 9.6f, 6.0f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            IsUnlit: true)
        {
            EmissiveExposureWeight = 0f
        });

        int emitterWeightedMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0f, 0f, 0f, 1f),
            EmissionColorLinear: new Vector4(180000f, 130000f, 75000f, 1f),
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            IsUnlit: true)
        {
            EmissiveExposureWeight = 1f
        });

        int tintedFilterGlassMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: new Vector4(0.32f, 0.68f, 0.88f, 0.34f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.97f,
            AlphaMode: 2,
            IsDoubleSided: true,
            RenderQueue: 3000));

        // Calibration ground plane.
        AddBox(builder, stageGroundMat, boxMesh, new Vector3(0f, -0.25f, 10f), new Vector3(60f, 0.5f, 60f), castShadows: false, receiveShadows: true, probeIndex: 0);

        // Neutral 4% / 18% / 90% reflectance cards.
        AddBox(builder, card4Mat, boxMesh, new Vector3(-0.78f, 0.72f, 1.85f), new Vector3(0.68f, 1.32f, 0.14f), castShadows: true, receiveShadows: true, probeIndex: 0);
        var midGrayPos = new Vector3(0.0f, 0.72f, 1.85f);
        var midGrayScale = new Vector3(0.68f, 1.32f, 0.14f);
        AddBox(builder, card18Mat, boxMesh, midGrayPos, midGrayScale, castShadows: true, receiveShadows: true, probeIndex: 0);
        AddBox(builder, card90Mat, boxMesh, new Vector3(0.78f, 0.72f, 1.85f), new Vector3(0.68f, 1.32f, 0.14f), castShadows: true, receiveShadows: true, probeIndex: 0);

        // Intense HDR emissive calibration strips placed on a left mount away from mid-gray cards.
        var emitterUnexpPos = new Vector3(-2.65f, 1.48f, 1.25f);
        var emitterUnexpScale = new Vector3(0.42f, 0.24f, 0.12f);
        var emitterWeightedPos = new Vector3(-2.65f, 0.85f, 1.25f);
        var emitterWeightedScale = new Vector3(0.95f, 0.36f, 0.12f);
        AddBox(builder, alcoveMat, boxMesh, new Vector3(-2.65f, 1.12f, 1.48f), new Vector3(1.25f, 1.75f, 0.28f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddBox(builder, emitterUnexposedMat, boxMesh, emitterUnexpPos, emitterUnexpScale, castShadows: false, receiveShadows: false, probeIndex: -1);
        AddBox(builder, emitterWeightedMat, boxMesh, emitterWeightedPos, emitterWeightedScale, castShadows: false, receiveShadows: false, probeIndex: -1);

        // Mirror chrome and gold spheres placed with unobstructed sightlines away from the shaded alcove.
        var chromePos = new Vector3(1.65f, 0.62f, 0.75f);
        AddSphere(builder, mirrorChromeMat, sphereHigh, chromePos, 0.58f, probeIndex: 0);
        AddSphere(builder, mirrorGoldMat, sphereHigh, new Vector3(-1.62f, 0.52f, 0.45f), 0.52f, probeIndex: 0);

        // Shaded alcove on the far right with roof overhang blocking direct sunlight, clear of Chrome sphere projection.
        AddBox(builder, alcoveMat, boxMesh, new Vector3(3.60f, 1.15f, 3.65f), new Vector3(2.2f, 2.3f, 0.25f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddBox(builder, alcoveMat, boxMesh, new Vector3(4.60f, 1.15f, 2.65f), new Vector3(0.25f, 2.3f, 2.2f), castShadows: true, receiveShadows: true, probeIndex: 0);
        AddBox(builder, alcoveMat, boxMesh, new Vector3(3.60f, 2.25f, 2.55f), new Vector3(2.35f, 0.22f, 2.4f), castShadows: true, receiveShadows: true, probeIndex: 0);

        // Tinted optical glass filter in front of the right edge of the reflectance cards.
        AddBox(builder, tintedFilterGlassMat, boxMesh, new Vector3(1.38f, 0.85f, -0.35f), new Vector3(0.62f, 1.55f, 0.08f), castShadows: false, receiveShadows: true, probeIndex: 0);

        var envCubemap = BuildHdrCubemapTexture(ReflectionFaceSize, HdrpReferenceSceneKind.IntenseHdrLighting);
        var probeEntry = CreateHdrpReflectionProbe(
            name: "IntenseHdrProbe",
            positionLh: new Vector3(0f, 1.6f, 1.2f),
            boxMinLh: new Vector3(-16f, -1f, -12f),
            boxMaxLh: new Vector3(16f, 12f, 18f),
            intensity: 1.0f,
            blendDistance: 1.0f,
            boxProjection: false,
            cubemap: envCubemap);

        var sunDirLh = Vector3.Normalize(new Vector3(-0.36f, -0.68f, 0.64f));
        float sunPhysLux = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Directional, intensity: 130000f, lightUnit: 2);
        var sun = CreateHdrpLight(
            name: "IntenseHdrSun",
            kind: LightType.Directional,
            positionLh: new Vector3(10f, 18f, -12f),
            directionLh: sunDirLh,
            colorRgb: Vector3.One,
            physicalIntensity: sunPhysLux,
            range: 200f,
            lightUnit: 2,
            colorTemperature: 6500f,
            castShadows: true,
            isSun: true);

        Scene3DHdrpExposureCurvePoint[] exposureCurve =
        [
            new(0f, 1.0f),
            new(6f, 7.5f),
            new(12f, 13.0f),
            new(14.5f, 14.5f),
            new(18f, 17.0f),
            new(22f, 18.0f)
        ];
        Scene3DHdrpExposureCurvePoint[] minCurve =
        [
            new(0f, 4.0f),
            new(14f, 10.0f),
            new(22f, 12.0f)
        ];
        Scene3DHdrpExposureCurvePoint[] maxCurve =
        [
            new(0f, 12.0f),
            new(14f, 16.5f),
            new(22f, 18.5f)
        ];

        var defaultVolume = new Scene3DHdrpVolume(
            IsGlobal: true,
            Priority: 0f,
            Weight: 1f,
            BlendDistance: 0f,
            Layer: 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(
                SkyType: Scene3DHdrpSkyType.PhysicallyBased,
                SkyAmbientMode: Scene3DHdrpSkyAmbientMode.Dynamic),
            PhysicallyBasedSky: new Scene3DHdrpPhysicallyBasedSkyOverride(
                Sky: new Scene3DHdrpSkyBaseOverride(
                    Rotation: 0f,
                    IntensityMode: Scene3DHdrpSkyIntensityMode.Lux,
                    Exposure: 0f,
                    Multiplier: 1f,
                    UpperHemisphereLuxValue: 1.0f,
                    DesiredLuxValue: 30000f),
                ModelType: Scene3DHdrpPhysicallyBasedSkyModel.EarthSimple,
                AirDensityR: 0.05976f,
                AirDensityG: 0.1394f,
                AirDensityB: 0.331f,
                AirTint: Vector3.One,
                AerosolDensity: 0.35f,
                AerosolTint: Vector3.One,
                AerosolAnisotropy: 0.55f,
                GroundTint: new Vector3(0.24f, 0.24f, 0.25f),
                HorizonTint: new Vector3(0.96f, 0.98f, 1.0f),
                ZenithTint: new Vector3(0.72f, 0.86f, 1.0f),
                HorizonZenithShift: 0f,
                ColorSaturation: 1.0f),
            Exposure: new Scene3DHdrpExposureOverride(
                Mode: Scene3DHdrpExposureMode.CurveMapping,
                FixedExposure: 14.5f,
                Compensation: 0f,
                LimitMin: 8f,
                LimitMax: 18f,
                AdaptationMode: 0)
            {
                CurveMap = exposureCurve,
                LimitMinCurveMap = minCurve,
                LimitMaxCurveMap = maxCurve
            },
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces),
            Bloom: new Scene3DHdrpBloomOverride(
                Threshold: 1.0f,
                Intensity: 0.45f,
                Scatter: 0.30f,
                TintLinear: Vector3.One,
                DirtIntensity: 0f));

        var environment = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HasRenderSettings = true,
            AmbientMode = 0,
            ReflectionIntensity = 1.0f,
            FogEnabled = false,
            HdrpSettings = new Scene3DHdrpFrameSettings(
                LightLayers: true,
                Decals: false,
                DecalBufferCount: 0,
                HdrpGeneration: 14,
                SubsurfaceSampleBudget: 8,
                SupportedLitShaderMode: 2),
            HdrpVolumes = new Scene3DHdrpVolumeStack(
                DefaultProfile: defaultVolume,
                Volumes: [],
                LensAttenuationMode: 0,
                DefaultVolumeLayerMask: 1u)
        };

        var lights = new[] { sun };
        var effective = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, environment) with
        {
            Camera = sceneCamera
        };

        var rois = new VisualRegionOfInterest[]
        {
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("IntenseHdrEmitter", VisualReferenceProbeKind.HdrEmissiveMaterials, emitterUnexpPos - emitterUnexpScale * 0.5f, emitterUnexpPos + emitterUnexpScale * 0.5f, camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("MidGrayCard", VisualReferenceProbeKind.ColorChart, midGrayPos - midGrayScale * 0.5f, midGrayPos + midGrayScale * 0.5f, camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("ChromeSpecular", VisualReferenceProbeKind.MirrorSpheres, chromePos - new Vector3(0.58f), chromePos + new Vector3(0.58f), camera, width, height),
            SyntheticVisualReferenceBuilder.ProjectBoxToRoi("ShadedAlcove", VisualReferenceProbeKind.RoughSurfaces, new Vector3(3.25f, 0.35f, 3.35f), new Vector3(4.15f, 1.65f, 3.55f), camera, width, height),
            new("HighExposureSky", VisualReferenceProbeKind.LinearGradients, width / 4, 6, width / 3, height / 6)
        };

        var includedProbes = rois.Select(static r => r.ProbeKind).Distinct().ToArray();
        var metadata = BuildHdrpMetadata(
            referenceId: "hdrp-reference-intense-hdr-lighting",
            sceneName: "HdrpIntenseHdrLightingReference",
            viewName: "HighDynamicRangeCalibration",
            width: width,
            height: height,
            camera: camera,
            lights: lights,
            environment: environment,
            volumeSettings: new VisualVolumeSettings(
                HasVolume: true,
                TonemappingMode: "ACES",
                BloomEnabled: true,
                BloomThreshold: 1.0f,
                BloomIntensity: 0.45f,
                BloomScatter: 0.30f,
                PostExposure: 0f,
                Contrast: 0f,
                Saturation: 0f,
                VignetteIntensity: 0f,
                FogEnabled: false,
                FogMode: "None",
                FogColor: [0f, 0f, 0f],
                FogDensity: 0f,
                FogStartDistance: 0f,
                FogEndDistance: 0f),
            probes: includedProbes,
            rois: rois,
            skyLabel: "HDRP/PhysicallyBasedSky",
            shadowCascades: 4);

        return new SyntheticVisualReferenceScene
        {
            Metadata = metadata,
            Camera = camera,
            EffectiveLighting = effective,
            RegionsOfInterest = rois,
            IncludedProbes = includedProbes,
            Meshes = builder.Meshes,
            Materials = builder.Materials,
            Draws = builder.Draws,
            EnvironmentCubemap = envCubemap,
            EnvironmentCubemapFormat = TextureFormat.RGBAHalf,
            EnvironmentCubemapIsHdr = true,
            ReflectionProbes = [probeEntry]
        };
    }

    private static VisualCameraSettings CreateCamera(
        string name,
        Vector3 positionLh,
        Vector3 targetLh,
        float focalLengthMm,
        string clearFlags,
        float[] backgroundColor)
    {
        var forwardLh = Vector3.Normalize(targetLh - positionLh);
        var rightLh = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, forwardLh));
        var upLh = Vector3.Normalize(Vector3.Cross(forwardLh, rightLh));
        float fovDegrees = 2f * MathF.Atan(SensorHeightMm / (2f * focalLengthMm)) * (180f / MathF.PI);

        return new VisualCameraSettings(
            Name: name,
            Position: [positionLh.X, positionLh.Y, positionLh.Z],
            RotationEuler: [0f, 0f, 0f],
            Forward: [forwardLh.X, forwardLh.Y, forwardLh.Z],
            Up: [upLh.X, upLh.Y, upLh.Z],
            FieldOfView: fovDegrees,
            Orthographic: false,
            OrthographicSize: 5f,
            NearClip: CameraNear,
            FarClip: CameraFar,
            ClearFlags: clearFlags,
            BackgroundColor: backgroundColor,
            AllowHdr: true,
            AllowMsaa: false,
            IsPhysicalCamera: true,
            SensorSize: [SensorWidthMm, SensorHeightMm],
            FocalLength: focalLengthMm,
            GateFitMode: 1);
    }

    private static Scene3DCameraInfo BuildSceneCameraInfo(
        VisualCameraSettings camera,
        int iso,
        float shutterSpeed,
        float aperture,
        Scene3DHdrpClearColorMode clearColorMode,
        Vector4 backgroundColorHdr,
        int subsurfaceSampleBudget)
    {
        var posLh = new Vector3(camera.Position[0], camera.Position[1], camera.Position[2]);
        var fwdLh = Vector3.Normalize(new Vector3(camera.Forward[0], camera.Forward[1], camera.Forward[2]));
        var upLh = Vector3.Normalize(new Vector3(camera.Up[0], camera.Up[1], camera.Up[2]));

        return new Scene3DCameraInfo(
            Source: Scene3DAssetRef.Empty,
            Name: camera.Name,
            PositionRH: new Vector3(-posLh.X, posLh.Y, posLh.Z),
            ForwardRH: new Vector3(-fwdLh.X, fwdLh.Y, fwdLh.Z),
            UpRH: new Vector3(-upLh.X, upLh.Y, upLh.Z),
            NearClip: camera.NearClip,
            FarClip: camera.FarClip,
            FieldOfView: camera.FieldOfView,
            OrthographicSize: null,
            CullingMask: uint.MaxValue,
            IsActive: true,
            IsMain: true,
            IsOverlay: false,
            Lens: new Scene3DPhysicalLens(
                FocalLength: camera.FocalLength ?? 35f,
                SensorSize: new Vector2(SensorWidthMm, SensorHeightMm),
                Shift: Vector2.Zero,
                GateFit: 1)
            {
                Iso = iso,
                ShutterSpeed = shutterSpeed,
                Aperture = aperture,
                HasPhysicalExposure = true
            },
            Grading: null)
        {
            AllowHdr = true,
            AllowMsaa = false,
            ClearFlags = string.Equals(camera.ClearFlags, "Skybox", StringComparison.OrdinalIgnoreCase)
                ? Scene3DCameraInfo.ClearFlagsSkybox
                : Scene3DCameraInfo.ClearFlagsSolidColor,
            BackgroundColor = new Vector4(
                camera.BackgroundColor[0],
                camera.BackgroundColor[1],
                camera.BackgroundColor[2],
                camera.BackgroundColor[3]),
            Hdrp = new Scene3DHdrpCameraData(
                ClearColorMode: clearColorMode,
                BackgroundColorHdr: backgroundColorHdr,
                VolumeLayerMask: uint.MaxValue,
                ProbeLayerMask: uint.MaxValue,
                SubsurfaceSampleBudget: subsurfaceSampleBudget,
                SupportedLitShaderMode: 2)
        };
    }

    private static Scene3DLightInfo CreateHdrpLight(
        string name,
        LightType kind,
        Vector3 positionLh,
        Vector3 directionLh,
        Vector3 colorRgb,
        float physicalIntensity,
        float range,
        int lightUnit,
        float colorTemperature,
        float spotAngle = 30f,
        float innerSpotAngle = 0f,
        bool castShadows = false,
        bool isSun = false,
        bool enableSpotReflector = false)
    {
        var dirLh = Vector3.Normalize(directionLh);
        var posRh = new Vector3(-positionLh.X, positionLh.Y, positionLh.Z);
        var dirRh = Vector3.Normalize(new Vector3(-dirLh.X, dirLh.Y, dirLh.Z));

        return new Scene3DLightInfo(
            Name: name,
            Kind: kind,
            DirectionOrPositionRH: kind == LightType.Directional ? dirRh : posRh,
            ColorRgb: colorRgb,
            Intensity: physicalIntensity,
            Range: range,
            IsEnabled: true,
            DirectionRH: dirRh,
            SpotAngle: spotAngle,
            InnerSpotAngle: innerSpotAngle,
            ShadowType: castShadows ? 2 : 0,
            ShadowStrength: castShadows ? 1.0f : 0f,
            ShadowBias: 0.03f,
            ShadowNormalBias: 0.08f,
            ShadowNearPlane: 0.1f,
            ShadowResolution: 2048,
            UseColorTemperature: true,
            ColorTemperature: colorTemperature,
            IsSun: isSun)
        {
            LightUnit = lightUnit,
            LuxAtDistance = 1f,
            EnableSpotReflector = enableSpotReflector,
            InteractsWithSky = kind == LightType.Directional,
            Hdrp = new Scene3DHdrpLight(
                Radius: kind == LightType.Directional ? 0f : 0.08f,
                FadeDistance: 1000f,
                ApplyRangeAttenuation: kind != LightType.Directional,
                AffectDiffuse: true,
                AffectSpecular: true,
                SpotShape: 0,
                CastsShadows: castShadows,
                ShadowDimmer: 1f,
                ShadowResolution: 2048)
        };
    }

    private static Scene3DReflectionProbeGpuEntry CreateHdrpReflectionProbe(
        string name,
        Vector3 positionLh,
        Vector3 boxMinLh,
        Vector3 boxMaxLh,
        float intensity,
        float blendDistance,
        bool boxProjection,
        ShaderPreviewTexture cubemap)
    {
        var boxCenterLh = (boxMinLh + boxMaxLh) * 0.5f;
        var boxSize = Vector3.Abs(boxMaxLh - boxMinLh);
        var boxOffsetLh = boxCenterLh - positionLh;
        var posRh = new Vector3(-positionLh.X, positionLh.Y, positionLh.Z);
        var boxOffsetRh = new Vector3(-boxOffsetLh.X, boxOffsetLh.Y, boxOffsetLh.Z);

        return new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: positionLh,
            BoxMinUnity: boxMinLh,
            BoxMaxUnity: boxMaxLh,
            Intensity: intensity,
            BlendDistance: blendDistance,
            BoxProjection: boxProjection,
            Importance: 1,
            IsHdr: true,
            Cubemap: cubemap,
            SourceFormat: TextureFormat.RGBAHalf)
        {
            IsHdrpProbe = true,
            LightLayerMask = uint.MaxValue,
            ProbeWeight = 1f,
            SourceProbeInfo = new Scene3DReflectionProbeInfo(
                Name: name,
                WorldPositionRH: posRh,
                BoxSize: boxSize,
                BoxOffsetRH: boxOffsetRh,
                Intensity: intensity,
                BlendDistance: blendDistance,
                BoxProjection: boxProjection,
                Importance: 1,
                IsHdr: true,
                Mode: 0,
                IsEnabled: true,
                BakedTexture: new Scene3DAssetRef($"synthetic:{name}", 1),
                CustomBakedTexture: Scene3DAssetRef.Empty)
            {
                IsHdrpProbe = true,
                ProbeType = 0,
                LightLayerMask = uint.MaxValue,
                ProbeWeight = 1f
            }
        };
    }

    private static ShaderPreviewTexture BuildHdrCubemapTexture(int faceSize, HdrpReferenceSceneKind kind)
    {
        int faceHalfCount = checked(faceSize * faceSize * 4);
        var halfPixels = new Half[checked(faceHalfCount * 6)];

        for (int face = 0; face < 6; face++)
        {
            int faceOffset = face * faceHalfCount;
            for (int y = 0; y < faceSize; y++)
            {
                float v = (y + 0.5f) / faceSize * 2f - 1f;
                for (int x = 0; x < faceSize; x++)
                {
                    float u = (x + 0.5f) / faceSize * 2f - 1f;
                    var dir = Vector3.Normalize(face switch
                    {
                        0 => new Vector3(1f, -v, -u),
                        1 => new Vector3(-1f, -v, u),
                        2 => new Vector3(u, 1f, v),
                        3 => new Vector3(u, -1f, -v),
                        4 => new Vector3(u, -v, 1f),
                        _ => new Vector3(-u, -v, -1f)
                    });

                    var rgb = EvaluateHdrCubemapColor(dir, kind);
                    int px = faceOffset + (y * faceSize + x) * 4;
                    halfPixels[px] = (Half)Math.Clamp(rgb.X, 0f, 60000f);
                    halfPixels[px + 1] = (Half)Math.Clamp(rgb.Y, 0f, 60000f);
                    halfPixels[px + 2] = (Half)Math.Clamp(rgb.Z, 0f, 60000f);
                    halfPixels[px + 3] = (Half)1f;
                }
            }
        }

        byte[] bytes = MemoryMarshal.AsBytes(halfPixels.AsSpan()).ToArray();
        return new ShaderPreviewTexture(
            Width: faceSize,
            Height: faceSize,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba16Float,
            BytesPerBlock: 8,
            BlockCompressed: false,
            Pixels: bytes,
            Filter: 1,
            Wrap: 1,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 6,
            Comparison: false,
            VolumeDepth: 0,
            Dimension: ShaderPreviewTextureDimension.Cube,
            Srgb: false)
        {
            AssetCacheKey = $"hdrp-synthetic-cubemap:{kind}:{faceSize}"
        };
    }

    private static Vector3 EvaluateHdrCubemapColor(Vector3 dir, HdrpReferenceSceneKind kind)
    {
        switch (kind)
        {
            case HdrpReferenceSceneKind.Interior:
            {
                var ceilingGlow = new Vector3(135f, 94f, 52f) * MathF.Pow(MathF.Max(0f, dir.Y), 5f);
                var wallWarm = Vector3.Lerp(new Vector3(38f, 29f, 20f), new Vector3(62f, 46f, 32f), MathF.Max(0f, dir.Y));
                var floorDark = new Vector3(10f, 7f, 5f);
                var baseColor = dir.Y >= 0f ? wallWarm + ceilingGlow : Vector3.Lerp(wallWarm * 0.45f, floorDark, MathF.Pow(-dir.Y, 0.7f));
                float keySpot = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, Vector3.Normalize(new Vector3(0.25f, 0.65f, -0.72f)))), 22f);
                float fillSide = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, -Vector3.UnitX)), 6f);
                return baseColor + new Vector3(180f, 128f, 74f) * keySpot + new Vector3(34f, 26f, 18f) * fillSide;
            }
            case HdrpReferenceSceneKind.Exterior:
            {
                var horizon = new Vector3(6400f, 7300f, 8600f);
                var zenith = new Vector3(2400f, 4600f, 9200f);
                var ground = new Vector3(1850f, 1780f, 1650f);
                var sky = dir.Y >= 0f
                    ? Vector3.Lerp(horizon, zenith, MathF.Pow(dir.Y, 0.65f))
                    : Vector3.Lerp(horizon * 0.45f, ground, MathF.Pow(-dir.Y, 0.75f));
                var sunDir = Vector3.Normalize(new Vector3(-0.48f, 0.62f, -0.62f));
                float sunGlow = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, sunDir)), 40f);
                return sky + new Vector3(42000f, 39000f, 34000f) * sunGlow;
            }
            case HdrpReferenceSceneKind.NightLighting:
            {
                var horizon = new Vector3(0.14f, 0.22f, 0.48f);
                var zenith = new Vector3(0.05f, 0.11f, 0.30f);
                var ground = new Vector3(0.03f, 0.035f, 0.05f);
                var sky = dir.Y >= 0f
                    ? Vector3.Lerp(horizon, zenith, MathF.Pow(dir.Y, 0.75f))
                    : Vector3.Lerp(horizon * 0.4f, ground, MathF.Pow(-dir.Y, 0.8f));
                var lampDir = Vector3.Normalize(new Vector3(-0.45f, 0.78f, -0.43f));
                var neonDir = Vector3.Normalize(new Vector3(0.68f, 0.18f, 0.71f));
                var moonDir = Vector3.Normalize(new Vector3(0.42f, 0.52f, -0.74f));
                float lampGlow = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, lampDir)), 24f);
                float neonGlow = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, neonDir)), 14f);
                float moonGlow = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, moonDir)), 36f);
                return sky
                    + new Vector3(18f, 10f, 3.6f) * lampGlow
                    + new Vector3(0.8f, 8.5f, 12.0f) * neonGlow
                    + new Vector3(0.55f, 0.80f, 1.35f) * moonGlow;
            }
            default:
            {
                var horizon = new Vector3(9200f, 10200f, 11800f);
                var zenith = new Vector3(3800f, 6800f, 12800f);
                var ground = new Vector3(2400f, 2380f, 2350f);
                var sky = dir.Y >= 0f
                    ? Vector3.Lerp(horizon, zenith, MathF.Pow(dir.Y, 0.65f))
                    : Vector3.Lerp(horizon * 0.4f, ground, MathF.Pow(-dir.Y, 0.75f));
                var sunDir = Vector3.Normalize(new Vector3(0.36f, 0.68f, -0.64f));
                var stripDir = Vector3.Normalize(new Vector3(-0.72f, 0.25f, 0.65f));
                float sunGlow = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, sunDir)), 44f);
                float stripGlow = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, stripDir)), 20f);
                return sky
                    + new Vector3(52000f, 50000f, 46000f) * sunGlow
                    + new Vector3(18000f, 14500f, 10000f) * stripGlow;
            }
        }
    }

    private static void AddBox(
        SyntheticVisualReferenceBuilder.SceneAssembly builder,
        int materialKey,
        int boxMeshKey,
        Vector3 centerLh,
        Vector3 scale,
        bool castShadows,
        bool receiveShadows,
        int probeIndex)
    {
        var world = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(centerLh);
        builder.AddDraw(materialKey, boxMeshKey, world, centerLh, scale * 0.5f, castShadows, receiveShadows, probeIndex);
    }

    private static void AddSphere(
        SyntheticVisualReferenceBuilder.SceneAssembly builder,
        int materialKey,
        int sphereMeshKey,
        Vector3 centerLh,
        float radius,
        int probeIndex)
    {
        var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(centerLh);
        builder.AddDraw(materialKey, sphereMeshKey, world, centerLh, new Vector3(radius), castShadows: true, receiveShadows: true, probeIndex);
    }

    private static VisualReferenceMetadata BuildHdrpMetadata(
        string referenceId,
        string sceneName,
        string viewName,
        int width,
        int height,
        VisualCameraSettings camera,
        IReadOnlyList<Scene3DLightInfo> lights,
        Scene3DEnvironmentInfo environment,
        VisualVolumeSettings volumeSettings,
        IReadOnlyList<VisualReferenceProbeKind> probes,
        IReadOnlyList<VisualRegionOfInterest> rois,
        string skyLabel,
        int shadowCascades)
    {
        var lightMeta = new VisualLightSettings[lights.Count];
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            var posLh = new Vector3(-l.DirectionOrPositionRH.X, l.DirectionOrPositionRH.Y, l.DirectionOrPositionRH.Z);
            var dirLh = Vector3.Normalize(new Vector3(-l.EffectiveDirectionRH.X, l.EffectiveDirectionRH.Y, l.EffectiveDirectionRH.Z));
            lightMeta[i] = new VisualLightSettings(
                Name: l.Name,
                Type: l.Kind.ToString(),
                Position: [posLh.X, posLh.Y, posLh.Z],
                RotationEuler: [0f, 0f, 0f],
                Direction: [dirLh.X, dirLh.Y, dirLh.Z],
                Color: [l.ColorRgb.X, l.ColorRgb.Y, l.ColorRgb.Z],
                ColorTemperature: l.ColorTemperature,
                UseColorTemperature: l.UseColorTemperature,
                Intensity: l.Intensity,
                Range: l.Range,
                SpotAngle: l.SpotAngle,
                Shadows: l.ShadowType != 0 ? "Soft" : "None",
                ShadowBias: l.ShadowBias,
                ShadowNormalBias: l.ShadowNormalBias);
        }

        var lightingMeta = new VisualLightingSettings(
            AmbientMode: environment.AmbientMode == 1 ? "Trilight" : "Skybox",
            AmbientSkyColor: [environment.AmbientSkyColor.X, environment.AmbientSkyColor.Y, environment.AmbientSkyColor.Z],
            AmbientEquatorColor: [environment.AmbientEquatorColor.X, environment.AmbientEquatorColor.Y, environment.AmbientEquatorColor.Z],
            AmbientGroundColor: [environment.AmbientGroundColor.X, environment.AmbientGroundColor.Y, environment.AmbientGroundColor.Z],
            AmbientIntensity: environment.AmbientIntensity,
            ReflectionIntensity: environment.ReflectionIntensity,
            SkyboxShaderName: skyLabel,
            Lights: lightMeta);

        return new VisualReferenceMetadata(
            ReferenceId: referenceId,
            SourceKind: VisualReferenceSourceKind.Synthetic,
            SceneName: sceneName,
            ViewName: viewName,
            UnityVersion: "2022.3-HDRP14-Synthetic",
            RenderPipeline: PlayerRenderPipelineSettings.HighDefinition,
            RenderPipelineVersion: "HDRP-14",
            Platform: "Headless",
            GraphicsApi: "SyntheticReferenceDefinition",
            Resolution: new VisualResolution(width, height),
            ColorSpace: "Linear",
            QualitySettings: new VisualQualitySettings(
                ShadowResolution: "2048",
                ShadowCascades: shadowCascades,
                ShadowDistance: 60f,
                AntiAliasingSamples: 1,
                PixelLightCount: lights.Count,
                AnisotropicFiltering: "PerTexture",
                GlobalTextureMipmapLimit: 0,
                AllowHdr: true),
            CameraSettings: camera,
            LightingSettings: lightingMeta,
            VolumeSettings: volumeSettings,
            AnimationTime: new VisualAnimationTiming(0f, 0f, null, 60f),
            AntialiasingSettings: new VisualAntialiasingSettings("None", 1, false),
            RenderTargetFormat: new VisualRenderTargetFormat("Rgba16Float", "Depth32Float", "sRGB"),
            IncludedProbes: probes,
            RegionsOfInterest: rois,
            ReferenceImagePath: null,
            ReferenceImageSha256: null,
            BundlePath: null,
            BundleSha256: null,
            CapturedUtc: DateTimeOffset.UnixEpoch);
    }
}
