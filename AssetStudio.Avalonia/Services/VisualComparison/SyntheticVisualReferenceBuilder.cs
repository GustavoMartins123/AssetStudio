#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using AssetStudio;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.VisualComparison
{
using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed record SyntheticMeshAsset(
    int MeshKey,
    ShaderPreviewRenderer.Vertex[] Vertices,
    uint[] Indices);

internal sealed record SyntheticMaterialAsset(
    int MaterialKey,
    FallbackPbrMaterialData Data);

internal sealed record SyntheticSceneDraw(
    int ItemIndex,
    int MaterialKey,
    int MeshKey,
    Matrix4x4 WorldUnity,
    float ViewDepth,
    bool CastShadows = true,
    bool ReceiveShadows = true,
    int ReflectionProbeIndex = -1,
    Vector3 WorldCenterUnity = default,
    Vector3 WorldBoundsExtentUnity = default);

public sealed record SyntheticVisualReferenceScene
{
    public required VisualReferenceMetadata Metadata { get; init; }
    public required VisualCameraSettings Camera { get; init; }
    public required Scene3DEffectiveLighting EffectiveLighting { get; init; }
    public required IReadOnlyList<VisualRegionOfInterest> RegionsOfInterest { get; init; }
    public required IReadOnlyList<VisualReferenceProbeKind> IncludedProbes { get; init; }
    public float AnimationTimeSeconds { get; init; }
    public float ParticleSimulationTimeSeconds { get; init; }
    internal IReadOnlyList<SyntheticMeshAsset> Meshes { get; init; } = Array.Empty<SyntheticMeshAsset>();
    internal IReadOnlyList<SyntheticMaterialAsset> Materials { get; init; } = Array.Empty<SyntheticMaterialAsset>();
    internal IReadOnlyList<SyntheticSceneDraw> Draws { get; init; } = Array.Empty<SyntheticSceneDraw>();
    internal ShaderPreviewTexture? EnvironmentCubemap { get; init; }
    internal IReadOnlyDictionary<Scene3DAssetRef, ShaderPreviewTexture>? HdrpSkyCubemaps { get; init; }
    internal IReadOnlyDictionary<Scene3DAssetRef, ShaderPreviewTexture>? PostFxTextures { get; init; }
    internal TextureFormat EnvironmentCubemapFormat { get; init; } = TextureFormat.RGBA32;
    internal bool EnvironmentCubemapIsHdr { get; init; }
    internal IReadOnlyList<Scene3DReflectionProbeGpuEntry> ReflectionProbes { get; init; } = Array.Empty<Scene3DReflectionProbeGpuEntry>();
}

public static class SyntheticVisualReferenceBuilder
{
    private const int GridColumns = 5;
    private const int GridRows = 3;
    private const float ColumnSpacing = 2.0f;
    private const float RowSpacing = 2.0f;
    private const float CellHalfWidth = 0.80f;
    private const float CellHalfHeight = 0.80f;
    private const float CameraFovDegrees = 36f;
    private const float CameraNear = 0.1f;
    private const float CameraFar = 100f;

    private static readonly VisualReferenceProbeKind[] AllFifteenProbes =
    [
        VisualReferenceProbeKind.ColorChart,
        VisualReferenceProbeKind.LinearGradients,
        VisualReferenceProbeKind.DielectricMaterials,
        VisualReferenceProbeKind.MetallicMaterials,
        VisualReferenceProbeKind.MirrorSpheres,
        VisualReferenceProbeKind.RoughSurfaces,
        VisualReferenceProbeKind.AsymmetricNormalMaps,
        VisualReferenceProbeKind.HdrEmissiveMaterials,
        VisualReferenceProbeKind.Glass,
        VisualReferenceProbeKind.Vegetation,
        VisualReferenceProbeKind.OverlappingTransparencies,
        VisualReferenceProbeKind.Terrain,
        VisualReferenceProbeKind.Particles,
        VisualReferenceProbeKind.AnimatedCharacters,
        VisualReferenceProbeKind.WorldSpaceUi3D
    ];

    // 24 classic color chart swatches (sRGB 0..255), ordered 6 columns x 4 rows top-to-bottom.
    private static readonly (byte R, byte G, byte B)[] ColorChartSwatches =
    [
        (115, 82, 68), (194, 150, 130), (98, 122, 157), (87, 108, 67), (133, 128, 177), (103, 189, 170),
        (214, 126, 44), (80, 91, 166), (193, 90, 99), (94, 60, 108), (157, 188, 64), (224, 163, 46),
        (56, 61, 150), (70, 148, 73), (175, 54, 60), (231, 199, 31), (187, 86, 149), (8, 133, 161),
        (243, 243, 242), (200, 200, 200), (160, 160, 160), (122, 122, 121), (85, 85, 85), (52, 52, 52)
    ];

    public static SyntheticVisualReferenceScene BuildReferenceScene(
        int width = 1280,
        int height = 720,
        float animationTimeSeconds = 0.5f,
        float particleSimulationTimeSeconds = 0.5f)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        float aspect = (float)width / height;
        float halfTanY = MathF.Tan(CameraFovDegrees * (MathF.PI / 360f));
        float requiredHalfHeight = ((GridRows - 1) * RowSpacing * 0.5f) + CellHalfHeight + 0.55f;
        float requiredHalfWidth = ((GridColumns - 1) * ColumnSpacing * 0.5f) + CellHalfWidth + 0.65f;
        float distY = requiredHalfHeight / halfTanY;
        float distX = requiredHalfWidth / MathF.Max(halfTanY * aspect, 1e-4f);
        float cameraDistance = MathF.Max(distY, distX);

        var camera = new VisualCameraSettings(
            Name: "SyntheticReferenceCamera",
            Position: [0f, 0f, -cameraDistance],
            RotationEuler: [0f, 0f, 0f],
            Forward: [0f, 0f, 1f],
            Up: [0f, 1f, 0f],
            FieldOfView: CameraFovDegrees,
            Orthographic: false,
            OrthographicSize: 5f,
            NearClip: CameraNear,
            FarClip: CameraFar,
            ClearFlags: "Skybox",
            BackgroundColor: [0.12f, 0.14f, 0.18f, 1f],
            AllowHdr: true,
            AllowMsaa: false);

        var builder = new SceneAssembly(camera);
        var lighting = BuildDeterministicLighting(out var lightingMetadata);
        var envCubemap = BuildStudioCubemapTexture(64);
        var probeEntry = new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: new Vector3(0f, 0f, -1.5f),
            BoxMinUnity: new Vector3(-10f, -8f, -14f),
            BoxMaxUnity: new Vector3(10f, 8f, 10f),
            Intensity: 1.0f,
            BlendDistance: 0.5f,
            BoxProjection: true,
            Importance: 1,
            IsHdr: false,
            Cubemap: envCubemap,
            SourceFormat: TextureFormat.RGBA32);

        // High-contrast checkerboard backdrop placed behind all probes so glass, cutout, and overlap remain legible.
        int backdropMesh = builder.AddMesh(CreateQuadVertices(6.2f, 3.8f, tangentSign: -1f), QuadIndices);
        int backdropMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: Vector4.One,
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f,
            IsUnlit: true,
            RenderQueue: 2000,
            BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                GenerateCheckerboardRgba(256, 256, cellsX: 24, cellsY: 16),
                256, 256, srgb: true, "synthetic:backdrop-checker")));
        builder.AddDraw(backdropMat, backdropMesh, Matrix4x4.CreateTranslation(0f, 0f, 1.8f),
            new Vector3(0f, 0f, 1.8f), new Vector3(6.2f, 3.8f, 0.05f),
            castShadows: false, receiveShadows: true, reflectionProbeIndex: -1);

        var sharedQuadMesh = builder.AddMesh(CreateQuadVertices(CellHalfWidth * 0.90f, CellHalfHeight * 0.90f, tangentSign: -1f), QuadIndices);
        var sharedSphereHigh = builder.AddUvSphereMesh(1f, latSegments: 32, lonSegments: 48);
        var sharedSphereMed = builder.AddUvSphereMesh(1f, latSegments: 20, lonSegments: 32);

        var rois = new List<VisualRegionOfInterest>(AllFifteenProbes.Length);
        for (int i = 0; i < AllFifteenProbes.Length; i++)
        {
            int col = i % GridColumns;
            int row = i / GridColumns;
            float cx = (col - (GridColumns - 1) * 0.5f) * ColumnSpacing;
            float cy = ((GridRows - 1) * 0.5f - row) * RowSpacing;
            var center = new Vector3(cx, cy, 0f);
            var probe = AllFifteenProbes[i];

            PopulateProbe(
                builder, probe, center, CellHalfWidth * 0.90f, CellHalfHeight * 0.90f,
                sharedQuadMesh, sharedSphereHigh, sharedSphereMed,
                animationTimeSeconds, particleSimulationTimeSeconds,
                reflectionProbeIndex: 0);

            rois.Add(ProjectBoxToRoi(
                probe.ToString(),
                probe,
                center - new Vector3(CellHalfWidth, CellHalfHeight, 0.5f),
                center + new Vector3(CellHalfWidth, CellHalfHeight, 0.5f),
                camera,
                width,
                height));
        }

        var metadata = BuildMetadata(
            referenceId: "synthetic-15-probe-reference",
            sceneName: "Synthetic15ProbeReference",
            viewName: "FrontCalibrationGrid",
            width: width,
            height: height,
            camera: camera,
            lightingMetadata: lightingMetadata,
            animationTimeSeconds: animationTimeSeconds,
            particleSimulationTimeSeconds: particleSimulationTimeSeconds,
            probes: AllFifteenProbes,
            rois: rois);

        return new SyntheticVisualReferenceScene
        {
            Metadata = metadata,
            Camera = camera,
            EffectiveLighting = lighting,
            RegionsOfInterest = rois,
            IncludedProbes = AllFifteenProbes,
            AnimationTimeSeconds = animationTimeSeconds,
            ParticleSimulationTimeSeconds = particleSimulationTimeSeconds,
            Meshes = builder.Meshes,
            Materials = builder.Materials,
            Draws = builder.Draws,
            EnvironmentCubemap = envCubemap,
            EnvironmentCubemapFormat = TextureFormat.RGBA32,
            ReflectionProbes = [probeEntry]
        };
    }

    public static SyntheticVisualReferenceScene BuildSingleProbeCalibrationScene(
        VisualReferenceProbeKind probe,
        int width = 256,
        int height = 256,
        float animationTimeSeconds = 0.5f)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        float aspect = (float)width / height;
        float halfTanY = MathF.Tan(CameraFovDegrees * (MathF.PI / 360f));
        float targetHalfExtent = 0.95f;
        float distY = targetHalfExtent / halfTanY;
        float distX = targetHalfExtent / MathF.Max(halfTanY * aspect, 1e-4f);
        float cameraDistance = MathF.Max(distY, distX);

        var camera = new VisualCameraSettings(
            Name: $"CalibrationCamera_{probe}",
            Position: [0f, 0f, -cameraDistance],
            RotationEuler: [0f, 0f, 0f],
            Forward: [0f, 0f, 1f],
            Up: [0f, 1f, 0f],
            FieldOfView: CameraFovDegrees,
            Orthographic: false,
            OrthographicSize: 1.0f,
            NearClip: CameraNear,
            FarClip: CameraFar,
            ClearFlags: "Skybox",
            BackgroundColor: [0.10f, 0.12f, 0.16f, 1f],
            AllowHdr: true,
            AllowMsaa: false);

        var builder = new SceneAssembly(camera);
        var lighting = BuildDeterministicLighting(out var lightingMetadata);
        var envCubemap = BuildStudioCubemapTexture(64);
        var probeEntry = new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: new Vector3(0f, 0f, -1.5f),
            BoxMinUnity: new Vector3(-6f, -6f, -8f),
            BoxMaxUnity: new Vector3(6f, 6f, 6f),
            Intensity: 1.0f,
            BlendDistance: 0.5f,
            BoxProjection: true,
            Importance: 1,
            IsHdr: false,
            Cubemap: envCubemap,
            SourceFormat: TextureFormat.RGBA32);

        if (probe is VisualReferenceProbeKind.Glass
            or VisualReferenceProbeKind.Vegetation
            or VisualReferenceProbeKind.OverlappingTransparencies
            or VisualReferenceProbeKind.Particles)
        {
            int backdropMesh = builder.AddMesh(CreateQuadVertices(1.35f, 1.35f, tangentSign: -1f), QuadIndices);
            int backdropMat = builder.AddMaterial(new FallbackPbrMaterialData(
                BaseColorLinear: Vector4.One,
                EmissionColorLinear: Vector4.Zero,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                IsUnlit: true,
                RenderQueue: 2000,
                BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                    GenerateCheckerboardRgba(128, 128, cellsX: 8, cellsY: 8),
                    128, 128, srgb: true, "synthetic:single-backdrop")));
            builder.AddDraw(backdropMat, backdropMesh, Matrix4x4.CreateTranslation(0f, 0f, 1.0f),
                new Vector3(0f, 0f, 1.0f), new Vector3(1.35f, 1.35f, 0.05f),
                castShadows: false, receiveShadows: false, reflectionProbeIndex: -1);
        }

        var sharedQuadMesh = builder.AddMesh(CreateQuadVertices(0.75f, 0.75f, tangentSign: -1f), QuadIndices);
        var sharedSphereHigh = builder.AddUvSphereMesh(1f, latSegments: 32, lonSegments: 48);
        var sharedSphereMed = builder.AddUvSphereMesh(1f, latSegments: 20, lonSegments: 32);

        PopulateProbe(
            builder, probe, Vector3.Zero, 0.75f, 0.75f,
            sharedQuadMesh, sharedSphereHigh, sharedSphereMed,
            animationTimeSeconds, animationTimeSeconds,
            reflectionProbeIndex: 0);

        VisualReferenceProbeKind[] probes = [probe];
        VisualRegionOfInterest[] rois =
        [
            ProjectBoxToRoi(
                probe.ToString(),
                probe,
                new Vector3(-0.78f, -0.78f, -0.45f),
                new Vector3(0.78f, 0.78f, 0.45f),
                camera,
                width,
                height)
        ];

        var metadata = BuildMetadata(
            referenceId: $"synthetic-probe-{probe.ToString().ToLowerInvariant()}",
            sceneName: $"SyntheticProbe_{probe}",
            viewName: "CalibrationFront",
            width: width,
            height: height,
            camera: camera,
            lightingMetadata: lightingMetadata,
            animationTimeSeconds: animationTimeSeconds,
            particleSimulationTimeSeconds: animationTimeSeconds,
            probes: probes,
            rois: rois);

        return new SyntheticVisualReferenceScene
        {
            Metadata = metadata,
            Camera = camera,
            EffectiveLighting = lighting,
            RegionsOfInterest = rois,
            IncludedProbes = probes,
            AnimationTimeSeconds = animationTimeSeconds,
            ParticleSimulationTimeSeconds = animationTimeSeconds,
            Meshes = builder.Meshes,
            Materials = builder.Materials,
            Draws = builder.Draws,
            EnvironmentCubemap = envCubemap,
            EnvironmentCubemapFormat = TextureFormat.RGBA32,
            ReflectionProbes = [probeEntry]
        };
    }

    private static VisualReferenceMetadata BuildMetadata(
        string referenceId,
        string sceneName,
        string viewName,
        int width,
        int height,
        VisualCameraSettings camera,
        VisualLightingSettings lightingMetadata,
        float animationTimeSeconds,
        float particleSimulationTimeSeconds,
        IReadOnlyList<VisualReferenceProbeKind> probes,
        IReadOnlyList<VisualRegionOfInterest> rois) =>
        new(
            ReferenceId: referenceId,
            SourceKind: VisualReferenceSourceKind.Synthetic,
            SceneName: sceneName,
            ViewName: viewName,
            UnityVersion: "Synthetic-Procedural-1.0",
            RenderPipeline: "URP",
            RenderPipelineVersion: "Synthetic-FallbackPBR",
            Platform: "Headless",
            GraphicsApi: "SyntheticReferenceDefinition",
            Resolution: new VisualResolution(width, height),
            ColorSpace: "Linear",
            QualitySettings: new VisualQualitySettings(
                ShadowResolution: "2048",
                ShadowCascades: 1,
                ShadowDistance: 50f,
                AntiAliasingSamples: 1,
                PixelLightCount: 3,
                AnisotropicFiltering: "PerTexture",
                GlobalTextureMipmapLimit: 0,
                AllowHdr: true),
            CameraSettings: camera,
            LightingSettings: lightingMetadata,
            VolumeSettings: new VisualVolumeSettings(
                HasVolume: false,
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
            AnimationTime: new VisualAnimationTiming(
                AnimationTimeSeconds: animationTimeSeconds,
                ParticleSimulationTimeSeconds: particleSimulationTimeSeconds,
                ClipName: "SyntheticArticulatedStride",
                FrameRate: 60f),
            AntialiasingSettings: new VisualAntialiasingSettings(
                Mode: "None",
                MsaaSampleCount: 1,
                TaaJitterEnabled: false),
            RenderTargetFormat: new VisualRenderTargetFormat(
                ColorFormat: "Rgba8Unorm",
                DepthFormat: "Depth32Float",
                OutputEncoding: "sRGB"),
            IncludedProbes: probes,
            RegionsOfInterest: rois,
            ReferenceImagePath: null,
            ReferenceImageSha256: null,
            BundlePath: null,
            BundleSha256: null,
            CapturedUtc: DateTimeOffset.UnixEpoch);

    private static Scene3DEffectiveLighting BuildDeterministicLighting(out VisualLightingSettings metadata)
    {
        // Travel direction in Unity LH points from upper-right-front toward lower-left-back so front faces receive strong key lighting.
        var keyForwardLh = Vector3.Normalize(new Vector3(-0.45f, -0.58f, 0.68f));
        var keyForwardRh = new Vector3(-keyForwardLh.X, keyForwardLh.Y, keyForwardLh.Z);
        var keyColor = new Vector3(1.00f, 0.96f, 0.90f);
        float keyIntensity = 1.90f;

        var keyLight = new Scene3DLightInfo(
            Name: "SyntheticKeyDirectional",
            Kind: LightType.Directional,
            DirectionOrPositionRH: keyForwardRh,
            ColorRgb: keyColor,
            Intensity: keyIntensity,
            Range: 100f,
            IsEnabled: true,
            DirectionRH: keyForwardRh,
            ShadowType: 2,
            ShadowStrength: 1.0f,
            ShadowBias: 0.02f,
            ShadowNormalBias: 0.05f,
            ShadowNearPlane: 0.1f,
            ShadowResolution: 2048,
            IsSun: true);

        var pointPosLh = new Vector3(1.4f, 0.9f, -2.2f);
        var pointPosRh = new Vector3(-pointPosLh.X, pointPosLh.Y, pointPosLh.Z);
        var pointColor = new Vector3(1.00f, 0.72f, 0.45f);
        var pointLight = new Scene3DLightInfo(
            Name: "SyntheticWarmPoint",
            Kind: LightType.Point,
            DirectionOrPositionRH: pointPosRh,
            ColorRgb: pointColor,
            Intensity: 3.5f,
            Range: 12f,
            IsEnabled: true);

        var spotPosLh = new Vector3(-2.6f, 2.1f, -3.4f);
        var spotTargetLh = new Vector3(1.2f, -1.0f, 0f);
        var spotDirLh = Vector3.Normalize(spotTargetLh - spotPosLh);
        var spotPosRh = new Vector3(-spotPosLh.X, spotPosLh.Y, spotPosLh.Z);
        var spotDirRh = new Vector3(-spotDirLh.X, spotDirLh.Y, spotDirLh.Z);
        var spotColor = new Vector3(0.58f, 0.78f, 1.00f);
        var spotLight = new Scene3DLightInfo(
            Name: "SyntheticCoolSpot",
            Kind: LightType.Spot,
            DirectionOrPositionRH: spotPosRh,
            ColorRgb: spotColor,
            Intensity: 4.0f,
            Range: 16f,
            IsEnabled: true,
            DirectionRH: spotDirRh,
            SpotAngle: 55f,
            InnerSpotAngle: 32f);

        var ambientSkySrgb = new Vector3(0.32f, 0.36f, 0.44f);
        var ambientEquatorSrgb = new Vector3(0.22f, 0.24f, 0.28f);
        var ambientGroundSrgb = new Vector3(0.12f, 0.11f, 0.10f);

        var environment = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "URP",
            HasRenderSettings = true,
            AmbientMode = 1,
            AmbientSkyColor = ambientSkySrgb,
            AmbientEquatorColor = ambientEquatorSrgb,
            AmbientGroundColor = ambientGroundSrgb,
            AmbientIntensity = 0.65f,
            ReflectionIntensity = 1.0f,
            FogEnabled = false,
            FogMode = 0
        };

        var lights = new[] { keyLight, pointLight, spotLight };
        var effective = Scene3DSceneBuilder.ComputeEffectiveLighting(lights, useSceneLights: true, environment);

        metadata = new VisualLightingSettings(
            AmbientMode: "Trilight",
            AmbientSkyColor: [ambientSkySrgb.X, ambientSkySrgb.Y, ambientSkySrgb.Z],
            AmbientEquatorColor: [ambientEquatorSrgb.X, ambientEquatorSrgb.Y, ambientEquatorSrgb.Z],
            AmbientGroundColor: [ambientGroundSrgb.X, ambientGroundSrgb.Y, ambientGroundSrgb.Z],
            AmbientIntensity: 0.65f,
            ReflectionIntensity: 1.0f,
            SkyboxShaderName: "Synthetic/StudioGradient",
            Lights:
            [
                new VisualLightSettings(
                    Name: keyLight.Name,
                    Type: "Directional",
                    Position: [0f, 6f, -6f],
                    RotationEuler: [35.45f, -33.49f, 0f],
                    Direction: [keyForwardLh.X, keyForwardLh.Y, keyForwardLh.Z],
                    Color: [keyColor.X, keyColor.Y, keyColor.Z],
                    ColorTemperature: 6500f,
                    UseColorTemperature: false,
                    Intensity: keyIntensity,
                    Range: keyLight.Range,
                    SpotAngle: 0f,
                    Shadows: "Soft",
                    ShadowBias: keyLight.ShadowBias,
                    ShadowNormalBias: keyLight.ShadowNormalBias),
                new VisualLightSettings(
                    Name: pointLight.Name,
                    Type: "Point",
                    Position: [pointPosLh.X, pointPosLh.Y, pointPosLh.Z],
                    RotationEuler: [0f, 0f, 0f],
                    Direction: [0f, -1f, 0f],
                    Color: [pointColor.X, pointColor.Y, pointColor.Z],
                    ColorTemperature: 3600f,
                    UseColorTemperature: false,
                    Intensity: pointLight.Intensity,
                    Range: pointLight.Range,
                    SpotAngle: 0f,
                    Shadows: "None",
                    ShadowBias: 0f,
                    ShadowNormalBias: 0f),
                new VisualLightSettings(
                    Name: spotLight.Name,
                    Type: "Spot",
                    Position: [spotPosLh.X, spotPosLh.Y, spotPosLh.Z],
                    RotationEuler: [0f, 0f, 0f],
                    Direction: [spotDirLh.X, spotDirLh.Y, spotDirLh.Z],
                    Color: [spotColor.X, spotColor.Y, spotColor.Z],
                    ColorTemperature: 9000f,
                    UseColorTemperature: false,
                    Intensity: spotLight.Intensity,
                    Range: spotLight.Range,
                    SpotAngle: spotLight.SpotAngle,
                    Shadows: "None",
                    ShadowBias: 0f,
                    ShadowNormalBias: 0f)
            ]);

        return effective;
    }

    private static void PopulateProbe(
        SceneAssembly builder,
        VisualReferenceProbeKind probe,
        Vector3 center,
        float halfW,
        float halfH,
        int quadMesh,
        int sphereHigh,
        int sphereMed,
        float animationTimeSeconds,
        float particleTimeSeconds,
        int reflectionProbeIndex)
    {
        switch (probe)
        {
            case VisualReferenceProbeKind.ColorChart:
            {
                int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: Vector4.One,
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    IsUnlit: true,
                    BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                        GenerateColorChartRgba(240, 160), 240, 160, srgb: true, "synthetic:color-chart")));
                var world = Matrix4x4.CreateScale(1.0f, 0.72f, 1.0f) * Matrix4x4.CreateTranslation(center);
                builder.AddDraw(mat, quadMesh, world, center, new Vector3(halfW, halfH * 0.72f, 0.05f), false, false, -1);
                break;
            }

            case VisualReferenceProbeKind.LinearGradients:
            {
                int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: Vector4.One,
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    IsUnlit: true,
                    BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                        GenerateLinearGradientBarsRgba(256, 160), 256, 160, srgb: true, "synthetic:linear-gradients")));
                var world = Matrix4x4.CreateScale(1.0f, 0.78f, 1.0f) * Matrix4x4.CreateTranslation(center);
                builder.AddDraw(mat, quadMesh, world, center, new Vector3(halfW, halfH * 0.78f, 0.05f), false, false, -1);
                break;
            }

            case VisualReferenceProbeKind.DielectricMaterials:
            {
                (Vector3 Offset, Vector3 Srgb, float Smoothness)[] samples =
                [
                    (new(-0.34f, 0.34f, 0f), new(0.78f, 0.16f, 0.14f), 0.18f),
                    (new(0.34f, 0.34f, 0f), new(0.18f, 0.62f, 0.24f), 0.48f),
                    (new(-0.34f, -0.34f, 0f), new(0.14f, 0.32f, 0.78f), 0.85f),
                    (new(0.34f, -0.34f, 0f), new(0.84f, 0.78f, 0.66f), 0.30f)
                ];
                float radius = MathF.Min(halfW, halfH) * 0.41f;
                for (int i = 0; i < samples.Length; i++)
                {
                    var s = samples[i];
                    int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                        BaseColorLinear: SrgbToLinearVec4(s.Srgb, 1f),
                        EmissionColorLinear: Vector4.Zero,
                        UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                        Metallic: 0f,
                        Smoothness: s.Smoothness));
                    var pos = center + s.Offset * (halfW / 0.72f);
                    var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(pos);
                    builder.AddDraw(mat, sphereMed, world, pos, new Vector3(radius), true, true, reflectionProbeIndex);
                }
                break;
            }

            case VisualReferenceProbeKind.MetallicMaterials:
            {
                (Vector3 Offset, Vector3 LinearF0, float Smoothness)[] metals =
                [
                    (new(-0.34f, 0.34f, 0f), new(0.955f, 0.638f, 0.538f), 0.82f),
                    (new(0.34f, 0.34f, 0f), new(1.000f, 0.782f, 0.344f), 0.90f),
                    (new(-0.34f, -0.34f, 0f), new(0.913f, 0.922f, 0.924f), 0.68f),
                    (new(0.34f, -0.34f, 0f), new(0.562f, 0.565f, 0.578f), 0.42f)
                ];
                float radius = MathF.Min(halfW, halfH) * 0.41f;
                for (int i = 0; i < metals.Length; i++)
                {
                    var m = metals[i];
                    int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                        BaseColorLinear: new Vector4(m.LinearF0, 1f),
                        EmissionColorLinear: Vector4.Zero,
                        UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                        Metallic: 1.0f,
                        Smoothness: m.Smoothness));
                    var pos = center + m.Offset * (halfW / 0.72f);
                    var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(pos);
                    builder.AddDraw(mat, sphereMed, world, pos, new Vector3(radius), true, true, reflectionProbeIndex);
                }
                break;
            }

            case VisualReferenceProbeKind.MirrorSpheres:
            {
                float radius = MathF.Min(halfW, halfH) * 0.84f;
                int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: new Vector4(0.97f, 0.98f, 0.99f, 1f),
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    Metallic: 1.0f,
                    Smoothness: 0.98f));
                var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(center);
                builder.AddDraw(mat, sphereHigh, world, center, new Vector3(radius), true, true, reflectionProbeIndex);
                break;
            }

            case VisualReferenceProbeKind.RoughSurfaces:
            {
                float[] smoothnessSteps = [0.95f, 0.72f, 0.50f, 0.28f, 0.06f];
                float radius = halfW * 0.21f;
                float span = halfW * 1.48f;
                for (int i = 0; i < smoothnessSteps.Length; i++)
                {
                    float t = i / (float)(smoothnessSteps.Length - 1);
                    float ox = -span * 0.5f + span * t;
                    var pos = center + new Vector3(ox, 0f, 0f);
                    int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                        BaseColorLinear: SrgbToLinearVec4(new Vector3(0.72f, 0.72f, 0.74f), 1f),
                        EmissionColorLinear: Vector4.Zero,
                        UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                        Metallic: 0.0f,
                        Smoothness: smoothnessSteps[i]));
                    var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(pos);
                    builder.AddDraw(mat, sphereMed, world, pos, new Vector3(radius), true, true, reflectionProbeIndex);
                }
                break;
            }

            case VisualReferenceProbeKind.AsymmetricNormalMaps:
            {
                int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: SrgbToLinearVec4(new Vector3(0.78f, 0.78f, 0.80f), 1f),
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    Metallic: 0.05f,
                    Smoothness: 0.52f,
                    NormalScale: 1.0f,
                    NormalMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                        GenerateAsymmetricNormalMapRgba(256, 256), 256, 256, srgb: false, "synthetic:asymmetric-normal")));
                builder.AddDraw(mat, quadMesh, Matrix4x4.CreateTranslation(center), center, new Vector3(halfW, halfH, 0.05f),
                    true, true, reflectionProbeIndex);
                break;
            }

            case VisualReferenceProbeKind.HdrEmissiveMaterials:
            {
                float[] radiances = [1.0f, 3.0f, 7.0f];
                float radius = halfW * 0.30f;
                float span = halfW * 1.24f;
                for (int i = 0; i < radiances.Length; i++)
                {
                    float t = i / (float)(radiances.Length - 1);
                    float ox = -span * 0.5f + span * t;
                    var pos = center + new Vector3(ox, 0f, 0f);
                    float peak = radiances[i];
                    // Pure unlit emission produces exact pre-tonemap linear radiance values (1.0, 3.0, 7.0) on R channel.
                    int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                        BaseColorLinear: new Vector4(0f, 0f, 0f, 1f),
                        EmissionColorLinear: new Vector4(peak, peak * 0.35f, peak * 0.15f, 1f),
                        UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                        IsUnlit: true));
                    var world = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(pos);
                    builder.AddDraw(mat, sphereMed, world, pos, new Vector3(radius), false, false, -1);
                }
                break;
            }

            case VisualReferenceProbeKind.Glass:
            {
                int backCardMat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: Vector4.One,
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    IsUnlit: true,
                    BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                        GenerateStripedBackdropRgba(128, 128), 128, 128, srgb: true, "synthetic:glass-stripes")));
                var backPos = center + new Vector3(0f, 0f, 0.70f);
                var backWorld = Matrix4x4.CreateScale(0.88f, 0.88f, 1f) * Matrix4x4.CreateTranslation(backPos);
                builder.AddDraw(backCardMat, quadMesh, backWorld, backPos, new Vector3(halfW * 0.88f, halfH * 0.88f, 0.05f),
                    false, true, -1);

                float radius = MathF.Min(halfW, halfH) * 0.78f;
                int glassMat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: new Vector4(0.45f, 0.78f, 0.95f, 0.32f),
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    Metallic: 0.0f,
                    Smoothness: 0.97f,
                    AlphaMode: 2,
                    RenderQueue: 3000));
                var glassWorld = Matrix4x4.CreateScale(radius) * Matrix4x4.CreateTranslation(center);
                builder.AddDraw(glassMat, sphereHigh, glassWorld, center, new Vector3(radius),
                    false, true, reflectionProbeIndex);
                break;
            }

            case VisualReferenceProbeKind.Vegetation:
            {
                int leafMat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: Vector4.One,
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    Metallic: 0f,
                    Smoothness: 0.35f,
                    AlphaCutoff: 0.45f,
                    AlphaMode: 1,
                    IsDoubleSided: true,
                    RenderQueue: 2450,
                    BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                        GenerateLeafCutoutRgba(256, 256), 256, 256, srgb: true, "synthetic:leaf-cutout")));

                var cardA = Matrix4x4.CreateScale(0.95f, 0.95f, 1f)
                    * Matrix4x4.CreateRotationY(0.32f)
                    * Matrix4x4.CreateTranslation(center);
                var cardB = Matrix4x4.CreateScale(0.95f, 0.95f, 1f)
                    * Matrix4x4.CreateRotationY(-0.68f)
                    * Matrix4x4.CreateRotationZ(0.10f)
                    * Matrix4x4.CreateTranslation(center + new Vector3(0.05f, 0f, 0.08f));

                builder.AddDraw(leafMat, quadMesh, cardA, center, new Vector3(halfW, halfH, 0.4f), true, true, reflectionProbeIndex);
                builder.AddDraw(leafMat, quadMesh, cardB, center, new Vector3(halfW, halfH, 0.4f), true, true, reflectionProbeIndex);
                break;
            }

            case VisualReferenceProbeKind.OverlappingTransparencies:
            {
                (Vector3 Offset, Vector4 LinearColor, int Queue)[] planes =
                [
                    (new(-0.22f, -0.14f, 0.30f), new(0.92f, 0.14f, 0.12f, 0.55f), 3000),
                    (new(0.00f, 0.00f, 0.00f), new(0.12f, 0.85f, 0.22f, 0.55f), 3000),
                    (new(0.22f, 0.14f, -0.30f), new(0.14f, 0.34f, 0.96f, 0.55f), 3000)
                ];
                for (int i = 0; i < planes.Length; i++)
                {
                    var p = planes[i];
                    int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                        BaseColorLinear: p.LinearColor,
                        EmissionColorLinear: Vector4.Zero,
                        UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                        Metallic: 0f,
                        Smoothness: 0.40f,
                        AlphaMode: 2,
                        IsDoubleSided: true,
                        IsUnlit: true,
                        RenderQueue: p.Queue));
                    var pos = center + p.Offset;
                    var world = Matrix4x4.CreateScale(0.62f, 0.62f, 1f) * Matrix4x4.CreateTranslation(pos);
                    builder.AddDraw(mat, quadMesh, world, pos, new Vector3(halfW * 0.62f, halfH * 0.62f, 0.05f),
                        false, false, -1);
                }
                break;
            }

            case VisualReferenceProbeKind.Terrain:
            {
                var (verts, indices) = CreateTerrainHeightmapMesh(halfW * 1.92f, halfH * 1.85f, gridX: 16, gridZ: 16);
                int terrainMesh = builder.AddMesh(verts, indices);
                int terrainMat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: Vector4.One,
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    Metallic: 0f,
                    Smoothness: 0.18f,
                    BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                        GenerateTerrainSplatRgba(256, 256), 256, 256, srgb: true, "synthetic:terrain-splat")));
                var world = Matrix4x4.CreateRotationX(-0.92f) * Matrix4x4.CreateTranslation(center + new Vector3(0f, -0.06f, 0.10f));
                builder.AddDraw(terrainMat, terrainMesh, world, center, new Vector3(halfW, halfH, 0.5f),
                    true, true, reflectionProbeIndex);
                break;
            }

            case VisualReferenceProbeKind.Particles:
            {
                var spriteTex = ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                    GenerateRadialParticleRgba(128, 128), 128, 128, srgb: true, "synthetic:particle-radial");
                const int particleCount = 7;
                for (int i = 0; i < particleCount; i++)
                {
                    float phase = (particleTimeSeconds * 0.85f + i / (float)particleCount) % 1.0f;
                    float angle = i * 2.39996f + particleTimeSeconds * 0.65f;
                    float spread = (0.12f + phase * 0.52f) * halfW;
                    float ox = MathF.Cos(angle) * spread;
                    float oy = MathF.Sin(angle) * spread * 0.85f;
                    float oz = 0.25f - phase * 0.50f;
                    float scale = 0.24f + (1f - phase) * 0.28f;
                    float alpha = Math.Clamp(MathF.Sin(phase * MathF.PI), 0.18f, 0.92f);
                    var tint = Vector3.Lerp(new Vector3(1.0f, 0.88f, 0.42f), new Vector3(0.95f, 0.30f, 0.12f), phase);

                    int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                        BaseColorLinear: new Vector4(tint, alpha),
                        EmissionColorLinear: new Vector4(tint * 0.4f, 1f),
                        UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                        AlphaMode: 2,
                        IsDoubleSided: true,
                        IsUnlit: true,
                        RenderQueue: 3000,
                        BaseMap: spriteTex));
                    var pos = center + new Vector3(ox, oy, oz);
                    var world = Matrix4x4.CreateScale(scale, scale, 1f) * Matrix4x4.CreateTranslation(pos);
                    builder.AddDraw(mat, quadMesh, world, pos, new Vector3(scale), false, false, -1);
                }
                break;
            }

            case VisualReferenceProbeKind.AnimatedCharacters:
            {
                AddArticulatedCharacter(builder, center, MathF.Min(halfW, halfH) * 1.15f, animationTimeSeconds, reflectionProbeIndex);
                break;
            }

            case VisualReferenceProbeKind.WorldSpaceUi3D:
            {
                int mat = builder.AddMaterial(new FallbackPbrMaterialData(
                    BaseColorLinear: Vector4.One,
                    EmissionColorLinear: Vector4.Zero,
                    UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                    IsDoubleSided: true,
                    IsUnlit: true,
                    BaseMap: ScenePbrMaterials.CreateBottomUpShaderPreviewTexture(
                        GenerateWorldSpaceUiRgba(320, 224), 320, 224, srgb: true, "synthetic:world-ui")));
                var world = Matrix4x4.CreateScale(1.0f, 0.72f, 1f)
                    * Matrix4x4.CreateRotationY(-0.22f)
                    * Matrix4x4.CreateRotationX(0.08f)
                    * Matrix4x4.CreateTranslation(center);
                builder.AddDraw(mat, quadMesh, world, center, new Vector3(halfW, halfH * 0.72f, 0.2f), false, false, -1);
                break;
            }
        }
    }

    private static void AddArticulatedCharacter(
        SceneAssembly builder,
        Vector3 center,
        float scale,
        float animationTimeSeconds,
        int reflectionProbeIndex)
    {
        float cycle = animationTimeSeconds * MathF.Tau;
        float stride = MathF.Sin(cycle);
        float oppStride = -stride;
        float bounce = MathF.Abs(MathF.Cos(cycle)) * 0.04f;

        var boxMesh = builder.AddUnitBoxMesh();
        var jointSphere = builder.AddUvSphereMesh(0.5f, latSegments: 12, lonSegments: 16);

        int torsoMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SrgbToLinearVec4(new Vector3(0.22f, 0.48f, 0.78f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f,
            Smoothness: 0.42f));
        int limbMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SrgbToLinearVec4(new Vector3(0.84f, 0.68f, 0.56f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.30f));
        int legMat = builder.AddMaterial(new FallbackPbrMaterialData(
            BaseColorLinear: SrgbToLinearVec4(new Vector3(0.24f, 0.26f, 0.32f), 1f),
            EmissionColorLinear: Vector4.Zero,
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f));

        var rootWorld = Matrix4x4.CreateRotationY(0.35f + MathF.Sin(cycle * 0.5f) * 0.15f)
            * Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateTranslation(center + new Vector3(0f, -0.08f + bounce * scale, 0f));

        void DrawPart(int mesh, int mat, Vector3 localPivot, float rotX, float rotZ, Vector3 localScale, Vector3 localOffset)
        {
            var local = Matrix4x4.CreateScale(localScale)
                * Matrix4x4.CreateTranslation(localOffset)
                * Matrix4x4.CreateRotationZ(rotZ)
                * Matrix4x4.CreateRotationX(rotX)
                * Matrix4x4.CreateTranslation(localPivot);
            var world = local * rootWorld;
            var worldCenter = Vector3.Transform(Vector3.Zero, world);
            builder.AddDraw(mat, mesh, world, worldCenter, localScale * scale * 0.6f, true, true, reflectionProbeIndex);
        }

        DrawPart(boxMesh, torsoMat, new Vector3(0f, 0.14f, 0f), 0.08f * stride, 0f, new Vector3(0.34f, 0.44f, 0.18f), Vector3.Zero);
        DrawPart(jointSphere, limbMat, new Vector3(0f, 0.50f, 0f), 0.05f * oppStride, 0f, new Vector3(0.26f, 0.28f, 0.26f), Vector3.Zero);

        DrawPart(boxMesh, limbMat, new Vector3(-0.24f, 0.32f, 0f), oppStride * 0.72f, 0.14f, new Vector3(0.11f, 0.38f, 0.11f), new Vector3(0f, -0.17f, 0f));
        DrawPart(boxMesh, limbMat, new Vector3(0.24f, 0.32f, 0f), stride * 0.72f, -0.14f, new Vector3(0.11f, 0.38f, 0.11f), new Vector3(0f, -0.17f, 0f));

        DrawPart(boxMesh, legMat, new Vector3(-0.10f, -0.08f, 0f), stride * 0.58f, 0f, new Vector3(0.13f, 0.42f, 0.13f), new Vector3(0f, -0.21f, 0f));
        DrawPart(boxMesh, legMat, new Vector3(0.10f, -0.08f, 0f), oppStride * 0.58f, 0f, new Vector3(0.13f, 0.42f, 0.13f), new Vector3(0f, -0.21f, 0f));
    }

    internal static VisualRegionOfInterest ProjectBoxToRoi(
        string name,
        VisualReferenceProbeKind probe,
        Vector3 minUnity,
        Vector3 maxUnity,
        VisualCameraSettings camera,
        int width,
        int height)
    {
        var (viewRh, projGl, _) = Scene3DVisualCaptureService.BuildSceneRendererCamera(camera, width, height);
        var (view, proj, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, new Vector3(-camera.Position[0], camera.Position[1], camera.Position[2]));
        var vp = view * proj;

        float minPx = float.PositiveInfinity;
        float minPy = float.PositiveInfinity;
        float maxPx = float.NegativeInfinity;
        float maxPy = float.NegativeInfinity;

        Span<Vector3> corners = stackalloc Vector3[8]
        {
            new(minUnity.X, minUnity.Y, minUnity.Z),
            new(maxUnity.X, minUnity.Y, minUnity.Z),
            new(minUnity.X, maxUnity.Y, minUnity.Z),
            new(maxUnity.X, maxUnity.Y, minUnity.Z),
            new(minUnity.X, minUnity.Y, maxUnity.Z),
            new(maxUnity.X, minUnity.Y, maxUnity.Z),
            new(minUnity.X, maxUnity.Y, maxUnity.Z),
            new(maxUnity.X, maxUnity.Y, maxUnity.Z)
        };

        for (int i = 0; i < corners.Length; i++)
        {
            var clip = Vector4.Transform(new Vector4(corners[i], 1f), vp);
            if (!float.IsFinite(clip.W) || clip.W <= 1e-5f)
            {
                continue;
            }
            float ndcX = clip.X / clip.W;
            float ndcY = clip.Y / clip.W;
            float px = (ndcX * 0.5f + 0.5f) * width;
            float py = (0.5f - ndcY * 0.5f) * height;
            if (px < minPx) minPx = px;
            if (px > maxPx) maxPx = px;
            if (py < minPy) minPy = py;
            if (py > maxPy) maxPy = py;
        }

        if (!float.IsFinite(minPx) || !float.IsFinite(minPy))
        {
            return new VisualRegionOfInterest(name, probe, 0, 0, width, height);
        }

        int x0 = Math.Clamp((int)MathF.Floor(minPx), 0, Math.Max(0, width - 1));
        int y0 = Math.Clamp((int)MathF.Floor(minPy), 0, Math.Max(0, height - 1));
        int x1 = Math.Clamp((int)MathF.Ceiling(maxPx), x0 + 1, width);
        int y1 = Math.Clamp((int)MathF.Ceiling(maxPy), y0 + 1, height);
        return new VisualRegionOfInterest(name, probe, x0, y0, x1 - x0, y1 - y0);
    }

    internal static readonly uint[] QuadIndices = [0u, 1u, 2u, 0u, 2u, 3u];

    internal static ShaderPreviewRenderer.Vertex[] CreateQuadVertices(float halfW, float halfH, float tangentSign)
    {
        var normal = new Vector4(0f, 0f, -1f, 0f);
        var tangent = new Vector4(1f, 0f, 0f, tangentSign);
        return
        [
            new(new Vector4(-halfW, -halfH, 0f, 1f), normal, tangent, Vector4.One, new Vector4(0f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new Vector4(halfW, -halfH, 0f, 1f), normal, tangent, Vector4.One, new Vector4(1f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new Vector4(halfW, halfH, 0f, 1f), normal, tangent, Vector4.One, new Vector4(1f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX),
            new(new Vector4(-halfW, halfH, 0f, 1f), normal, tangent, Vector4.One, new Vector4(0f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX)
        ];
    }

    internal static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateUvSphere(float radius, int latSegments, int lonSegments)
    {
        int vertCount = (latSegments + 1) * (lonSegments + 1);
        var vertices = new ShaderPreviewRenderer.Vertex[vertCount];
        int cursor = 0;

        for (int lat = 0; lat <= latSegments; lat++)
        {
            float v = lat / (float)latSegments;
            float phi = v * MathF.PI;
            float sinPhi = MathF.Sin(phi);
            float cosPhi = MathF.Cos(phi);

            for (int lon = 0; lon <= lonSegments; lon++)
            {
                float u = lon / (float)lonSegments;
                float theta = u * MathF.Tau;
                float sinTheta = MathF.Sin(theta);
                float cosTheta = MathF.Cos(theta);

                var n = new Vector3(sinPhi * cosTheta, cosPhi, sinPhi * sinTheta);
                var p = n * radius;
                // Bitangent = -dP/dphi points upward (+v); with HLSL RH cross(N, T), tSign = -1 matches +v.
                var t = new Vector4(-sinTheta, 0f, cosTheta, -1f);
                vertices[cursor++] = new ShaderPreviewRenderer.Vertex(
                    new Vector4(p, 1f),
                    new Vector4(n, 0f),
                    t,
                    Vector4.One,
                    new Vector4(u, 1f - v, 0f, 0f),
                    BlendWeights: Vector4.UnitX);
            }
        }

        int stride = lonSegments + 1;
        var indices = new uint[latSegments * lonSegments * 6];
        int idx = 0;
        for (int lat = 0; lat < latSegments; lat++)
        {
            for (int lon = 0; lon < lonSegments; lon++)
            {
                uint i0 = (uint)(lat * stride + lon);
                uint i1 = (uint)((lat + 1) * stride + lon);
                uint i2 = i1 + 1u;
                uint i3 = i0 + 1u;

                indices[idx++] = i0;
                indices[idx++] = i1;
                indices[idx++] = i2;
                indices[idx++] = i0;
                indices[idx++] = i2;
                indices[idx++] = i3;
            }
        }

        return (vertices, indices);
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateTerrainHeightmapMesh(float width, float depth, int gridX, int gridZ)
    {
        int vertCount = (gridX + 1) * (gridZ + 1);
        var vertices = new ShaderPreviewRenderer.Vertex[vertCount];
        var heights = new float[vertCount];

        for (int gz = 0; gz <= gridZ; gz++)
        {
            float v = gz / (float)gridZ;
            float z = (v - 0.5f) * depth;
            for (int gx = 0; gx <= gridX; gx++)
            {
                float u = gx / (float)gridX;
                float x = (u - 0.5f) * width;
                float h = SampleTerrainHeight(u, v);
                heights[gz * (gridX + 1) + gx] = h;
                vertices[gz * (gridX + 1) + gx] = new ShaderPreviewRenderer.Vertex(
                    new Vector4(x, h, z, 1f),
                    new Vector4(0f, 1f, 0f, 0f),
                    new Vector4(1f, 0f, 0f, -1f),
                    Vector4.One,
                    new Vector4(u, v, 0f, 0f),
                    BlendWeights: Vector4.UnitX);
            }
        }

        float dx = width / gridX;
        float dz = depth / gridZ;
        for (int gz = 0; gz <= gridZ; gz++)
        {
            for (int gx = 0; gx <= gridX; gx++)
            {
                int l = Math.Max(0, gx - 1);
                int r = Math.Min(gridX, gx + 1);
                int d = Math.Max(0, gz - 1);
                int u = Math.Min(gridZ, gz + 1);
                float hL = heights[gz * (gridX + 1) + l];
                float hR = heights[gz * (gridX + 1) + r];
                float hD = heights[d * (gridX + 1) + gx];
                float hU = heights[u * (gridX + 1) + gx];
                var n = Vector3.Normalize(new Vector3(-(hR - hL) / ((r - l) * dx), 1f, -(hU - hD) / ((u - d) * dz)));
                int idx = gz * (gridX + 1) + gx;
                vertices[idx] = vertices[idx] with { Normal = new Vector4(n, 0f) };
            }
        }

        var indices = new uint[gridX * gridZ * 6];
        int cursor = 0;
        int rowStride = gridX + 1;
        for (int gz = 0; gz < gridZ; gz++)
        {
            for (int gx = 0; gx < gridX; gx++)
            {
                uint i0 = (uint)(gz * rowStride + gx);
                uint i1 = i0 + 1u;
                uint i2 = (uint)((gz + 1) * rowStride + gx + 1);
                uint i3 = (uint)((gz + 1) * rowStride + gx);
                indices[cursor++] = i0;
                indices[cursor++] = i1;
                indices[cursor++] = i2;
                indices[cursor++] = i0;
                indices[cursor++] = i2;
                indices[cursor++] = i3;
            }
        }

        return (vertices, indices);
    }

    internal static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) CreateUnitBox()
    {
        const float h = 0.5f;
        var vertices = new List<ShaderPreviewRenderer.Vertex>(24);
        var indices = new List<uint>(36);

        void AddFace(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 normal, Vector4 tangent)
        {
            uint baseIndex = (uint)vertices.Count;
            var n = new Vector4(normal, 0f);
            vertices.Add(new(new Vector4(p0, 1f), n, tangent, Vector4.One, new Vector4(0f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX));
            vertices.Add(new(new Vector4(p1, 1f), n, tangent, Vector4.One, new Vector4(1f, 0f, 0f, 0f), BlendWeights: Vector4.UnitX));
            vertices.Add(new(new Vector4(p2, 1f), n, tangent, Vector4.One, new Vector4(1f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX));
            vertices.Add(new(new Vector4(p3, 1f), n, tangent, Vector4.One, new Vector4(0f, 1f, 0f, 0f), BlendWeights: Vector4.UnitX));
            indices.Add(baseIndex);
            indices.Add(baseIndex + 1u);
            indices.Add(baseIndex + 2u);
            indices.Add(baseIndex);
            indices.Add(baseIndex + 2u);
            indices.Add(baseIndex + 3u);
        }

        AddFace(new(-h, -h, -h), new(h, -h, -h), new(h, h, -h), new(-h, h, -h), -Vector3.UnitZ, new(1f, 0f, 0f, -1f));
        AddFace(new(h, -h, h), new(-h, -h, h), new(-h, h, h), new(h, h, h), Vector3.UnitZ, new(-1f, 0f, 0f, -1f));
        AddFace(new(-h, -h, h), new(-h, -h, -h), new(-h, h, -h), new(-h, h, h), -Vector3.UnitX, new(0f, 0f, -1f, -1f));
        AddFace(new(h, -h, -h), new(h, -h, h), new(h, h, h), new(h, h, -h), Vector3.UnitX, new(0f, 0f, 1f, -1f));
        AddFace(new(-h, h, -h), new(h, h, -h), new(h, h, h), new(-h, h, h), Vector3.UnitY, new(1f, 0f, 0f, -1f));
        AddFace(new(-h, -h, h), new(h, -h, h), new(h, -h, -h), new(-h, -h, -h), -Vector3.UnitY, new(1f, 0f, 0f, -1f));

        return (vertices.ToArray(), indices.ToArray());
    }

    private static float SampleTerrainHeight(float u, float v)
    {
        float ridge = MathF.Sin(u * MathF.PI * 2.2f) * MathF.Cos(v * MathF.PI * 1.8f) * 0.24f;
        float hill = MathF.Exp(-((u - 0.65f) * (u - 0.65f) + (v - 0.60f) * (v - 0.60f)) * 9.0f) * 0.36f;
        float basin = -MathF.Exp(-((u - 0.28f) * (u - 0.28f) + (v - 0.35f) * (v - 0.35f)) * 10.0f) * 0.16f;
        return ridge + hill + basin;
    }

    private static byte[] GenerateColorChartRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        const int cols = 6;
        const int rows = 4;
        for (int y = 0; y < height; y++)
        {
            int row = Math.Min(rows - 1, y * rows / height);
            float localY = (y * rows / (float)height) - row;
            for (int x = 0; x < width; x++)
            {
                int col = Math.Min(cols - 1, x * cols / width);
                float localX = (x * cols / (float)width) - col;
                bool border = localX < 0.08f || localX > 0.92f || localY < 0.08f || localY > 0.92f;
                int offset = (y * width + x) * 4;
                if (border)
                {
                    pixels[offset] = 24;
                    pixels[offset + 1] = 24;
                    pixels[offset + 2] = 24;
                }
                else
                {
                    var swatch = ColorChartSwatches[row * cols + col];
                    pixels[offset] = swatch.R;
                    pixels[offset + 1] = swatch.G;
                    pixels[offset + 2] = swatch.B;
                }
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] GenerateLinearGradientBarsRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int bar = Math.Min(3, y * 4 / height);
            float localY = (y * 4 / (float)height) - bar;
            bool divider = localY < 0.06f || localY > 0.94f;
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                if (divider)
                {
                    pixels[offset] = 16;
                    pixels[offset + 1] = 16;
                    pixels[offset + 2] = 16;
                    pixels[offset + 3] = 255;
                    continue;
                }

                float linear = x / (float)Math.Max(1, width - 1);
                byte srgb = ToByte(D3D11ShaderPreviewRenderer.LinearToSrgbChannel(linear));
                pixels[offset] = bar is 0 or 1 ? srgb : (byte)0;
                pixels[offset + 1] = bar is 0 or 2 ? srgb : (byte)0;
                pixels[offset + 2] = bar is 0 or 3 ? srgb : (byte)0;
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] GenerateAsymmetricNormalMapRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            float vy = (y + 0.5f) / height; // 0=top (+Y), 1=bottom (-Y)
            for (int x = 0; x < width; x++)
            {
                float vx = (x + 0.5f) / width; // 0=left (-X), 1=right (+X)
                Vector3 n;
                bool border = MathF.Abs(vx - 0.5f) < 0.025f || MathF.Abs(vy - 0.5f) < 0.025f
                    || vx < 0.04f || vx > 0.96f || vy < 0.04f || vy > 0.96f;
                if (border)
                {
                    n = Vector3.UnitZ;
                }
                else if (vy < 0.5f && vx < 0.5f)
                {
                    // Top-left: flat reference normal.
                    n = Vector3.UnitZ;
                }
                else if (vy < 0.5f && vx >= 0.5f)
                {
                    // Top-right: +X slope.
                    n = Vector3.Normalize(new Vector3(0.78f, 0.0f, 0.625f));
                }
                else if (vy >= 0.5f && vx < 0.5f)
                {
                    // Bottom-left: +Y slope.
                    n = Vector3.Normalize(new Vector3(0.0f, 0.78f, 0.625f));
                }
                else
                {
                    // Bottom-right: -Y slope.
                    n = Vector3.Normalize(new Vector3(0.0f, -0.78f, 0.625f));
                }

                int offset = (y * width + x) * 4;
                pixels[offset] = ToByte(n.X * 0.5f + 0.5f);
                pixels[offset + 1] = ToByte(n.Y * 0.5f + 0.5f);
                pixels[offset + 2] = ToByte(n.Z * 0.5f + 0.5f);
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] GenerateLeafCutoutRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            float py = 1f - (y / (float)Math.Max(1, height - 1)) * 2f; // -1 bottom, +1 top
            for (int x = 0; x < width; x++)
            {
                float px = (x / (float)Math.Max(1, width - 1)) * 2f - 1f;
                float angle = MathF.Atan2(py + 0.1f, px);
                float serration = 1.0f + 0.14f * MathF.Sin(angle * 11f);
                float leafBody = (px * px) / (0.48f * 0.48f * serration) + ((py - 0.06f) * (py - 0.06f)) / (0.76f * 0.76f);
                bool stem = MathF.Abs(px) < 0.045f && py < -0.58f && py > -0.94f;
                bool inside = leafBody <= 1.0f || stem;

                int offset = (y * width + x) * 4;
                if (!inside)
                {
                    pixels[offset] = 0;
                    pixels[offset + 1] = 0;
                    pixels[offset + 2] = 0;
                    pixels[offset + 3] = 0;
                    continue;
                }

                float vein = MathF.Exp(-MathF.Abs(px) * 18f) * 0.25f;
                float sideVein = MathF.Max(0f, MathF.Cos((py * 8f - MathF.Abs(px) * 6f) * MathF.PI)) * 0.08f;
                float grad = Math.Clamp((py + 1f) * 0.5f, 0f, 1f);
                float r = 0.16f + 0.18f * grad + vein * 0.6f;
                float g = 0.40f + 0.34f * grad + vein + sideVein;
                float b = 0.10f + 0.08f * grad;

                pixels[offset] = ToByte(r);
                pixels[offset + 1] = ToByte(g);
                pixels[offset + 2] = ToByte(b);
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] GenerateCheckerboardRgba(int width, int height, int cellsX, int cellsY)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int cy = y * cellsY / height;
            for (int x = 0; x < width; x++)
            {
                int cx = x * cellsX / width;
                bool dark = ((cx + cy) & 1) == 0;
                byte v = dark ? (byte)54 : (byte)88;
                int offset = (y * width + x) * 4;
                pixels[offset] = v;
                pixels[offset + 1] = (byte)(v + (dark ? 4 : 6));
                pixels[offset + 2] = (byte)(v + (dark ? 10 : 12));
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] GenerateStripedBackdropRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int band = (x * 8 / width) & 1;
                int offset = (y * width + x) * 4;
                if (band == 0)
                {
                    pixels[offset] = 232;
                    pixels[offset + 1] = 176;
                    pixels[offset + 2] = 68;
                }
                else
                {
                    pixels[offset] = 36;
                    pixels[offset + 1] = 44;
                    pixels[offset + 2] = 64;
                }
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] GenerateTerrainSplatRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            float v = 1f - y / (float)Math.Max(1, height - 1);
            for (int x = 0; x < width; x++)
            {
                float u = x / (float)Math.Max(1, width - 1);
                float h = SampleTerrainHeight(u, v);
                float rockBlend = Math.Clamp((h + 0.04f) / 0.28f, 0f, 1f);
                float detail = 0.04f * MathF.Sin(u * 38f) * MathF.Cos(v * 34f);

                var grass = new Vector3(0.20f, 0.44f, 0.16f);
                var rock = new Vector3(0.56f, 0.48f, 0.36f);
                var col = Vector3.Lerp(grass, rock, rockBlend) + new Vector3(detail);

                int offset = (y * width + x) * 4;
                pixels[offset] = ToByte(col.X);
                pixels[offset + 1] = ToByte(col.Y);
                pixels[offset + 2] = ToByte(col.Z);
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] GenerateRadialParticleRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            float dy = (y / (float)Math.Max(1, height - 1)) * 2f - 1f;
            for (int x = 0; x < width; x++)
            {
                float dx = (x / (float)Math.Max(1, width - 1)) * 2f - 1f;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                float falloff = Math.Clamp(1f - r, 0f, 1f);
                float core = falloff * falloff;
                float alpha = MathF.Pow(falloff, 1.6f);

                int offset = (y * width + x) * 4;
                pixels[offset] = ToByte(0.95f + 0.05f * core);
                pixels[offset + 1] = ToByte(0.65f + 0.35f * core);
                pixels[offset + 2] = ToByte(0.22f + 0.72f * core);
                pixels[offset + 3] = ToByte(alpha);
            }
        }
        return pixels;
    }

    private static byte[] GenerateWorldSpaceUiRgba(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            float vy = y / (float)Math.Max(1, height - 1);
            for (int x = 0; x < width; x++)
            {
                float vx = x / (float)Math.Max(1, width - 1);
                byte r = 24, g = 34, b = 52;

                bool outerBorder = vx < 0.03f || vx > 0.97f || vy < 0.04f || vy > 0.96f;
                bool headerBar = vy >= 0.04f && vy < 0.22f && vx >= 0.03f && vx <= 0.97f;
                bool statusPillA = vy >= 0.30f && vy <= 0.44f && vx >= 0.09f && vx <= 0.46f;
                bool statusPillB = vy >= 0.30f && vy <= 0.44f && vx >= 0.54f && vx <= 0.91f;
                bool progressFrame = vy >= 0.56f && vy <= 0.70f && vx >= 0.09f && vx <= 0.91f;
                bool progressFill = vy >= 0.58f && vy <= 0.68f && vx >= 0.105f && vx <= 0.68f;
                bool buttonRow = vy >= 0.78f && vy <= 0.90f && vx >= 0.30f && vx <= 0.70f;
                bool glyphBadge = vy >= 0.08f && vy <= 0.18f && vx >= 0.07f && vx <= 0.16f;

                if (outerBorder)
                {
                    r = 104; g = 186; b = 248;
                }
                else if (headerBar)
                {
                    if (glyphBadge)
                    {
                        r = 252; g = 196; b = 68;
                    }
                    else
                    {
                        r = 38; g = 92; b = 160;
                    }
                }
                else if (statusPillA)
                {
                    r = 46; g = 184; b = 112;
                }
                else if (statusPillB)
                {
                    r = 224; g = 108; b = 72;
                }
                else if (progressFill)
                {
                    r = 66; g = 212; b = 236;
                }
                else if (progressFrame)
                {
                    r = 48; g = 62; b = 88;
                }
                else if (buttonRow)
                {
                    r = 235; g = 240; b = 248;
                }

                int offset = (y * width + x) * 4;
                pixels[offset] = r;
                pixels[offset + 1] = g;
                pixels[offset + 2] = b;
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static ShaderPreviewTexture BuildStudioCubemapTexture(int faceSize)
    {
        int faceBytes = checked(faceSize * faceSize * 4);
        var pixels = new byte[checked(faceBytes * 6)];

        for (int face = 0; face < 6; face++)
        {
            int faceOffset = face * faceBytes;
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

                    var horizon = new Vector3(0.46f, 0.50f, 0.56f);
                    var zenith = new Vector3(0.22f, 0.44f, 0.86f);
                    var ground = new Vector3(0.16f, 0.14f, 0.12f);
                    var color = dir.Y >= 0f
                        ? Vector3.Lerp(horizon, zenith, MathF.Pow(dir.Y, 0.7f))
                        : Vector3.Lerp(horizon, ground, MathF.Pow(-dir.Y, 0.8f));

                    // Distinct cardinal accents make reflection orientation immediately verifiable on mirror spheres.
                    var sunDir = Vector3.Normalize(new Vector3(0.45f, 0.58f, -0.68f));
                    float sunGlow = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, sunDir)), 28f);
                    color += new Vector3(1.0f, 0.92f, 0.76f) * sunGlow;

                    float warmSide = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, Vector3.UnitX)), 8f) * 0.35f;
                    float coolSide = MathF.Pow(MathF.Max(0f, Vector3.Dot(dir, -Vector3.UnitX)), 8f) * 0.35f;
                    color += new Vector3(warmSide, warmSide * 0.45f, 0f) + new Vector3(0f, coolSide * 0.55f, coolSide);

                    int px = faceOffset + (y * faceSize + x) * 4;
                    pixels[px] = ToByte(color.X);
                    pixels[px + 1] = ToByte(color.Y);
                    pixels[px + 2] = ToByte(color.Z);
                    pixels[px + 3] = 255;
                }
            }
        }

        return new ShaderPreviewTexture(
            Width: faceSize,
            Height: faceSize,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: pixels,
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
            AssetCacheKey = $"synthetic:studio-cubemap:{faceSize}"
        };
    }

    internal static Vector4 SrgbToLinearVec4(Vector3 srgb, float alpha) =>
        new(
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(srgb.X),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(srgb.Y),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(srgb.Z),
            alpha);

    internal static byte ToByte(float value) =>
        (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);

    internal sealed class SceneAssembly
    {
        private readonly Vector3 _cameraPos;
        private readonly Vector3 _cameraForward;
        private int _nextMeshKey = 1;
        private int _nextMaterialKey = 1;
        private int _nextItemIndex;
        private int _unitBoxMeshKey = -1;

        public SceneAssembly(VisualCameraSettings camera)
        {
            _cameraPos = new Vector3(camera.Position[0], camera.Position[1], camera.Position[2]);
            _cameraForward = Vector3.Normalize(new Vector3(camera.Forward[0], camera.Forward[1], camera.Forward[2]));
        }

        public List<SyntheticMeshAsset> Meshes { get; } = new();
        public List<SyntheticMaterialAsset> Materials { get; } = new();
        public List<SyntheticSceneDraw> Draws { get; } = new();

        public int AddMesh(ShaderPreviewRenderer.Vertex[] vertices, uint[] indices)
        {
            int key = _nextMeshKey++;
            Meshes.Add(new SyntheticMeshAsset(key, vertices, indices));
            return key;
        }

        public int AddUvSphereMesh(float radius, int latSegments, int lonSegments)
        {
            var (vertices, indices) = CreateUvSphere(radius, latSegments, lonSegments);
            return AddMesh(vertices, indices);
        }

        public int AddUnitBoxMesh()
        {
            if (_unitBoxMeshKey > 0)
            {
                return _unitBoxMeshKey;
            }
            var (vertices, indices) = CreateUnitBox();
            _unitBoxMeshKey = AddMesh(vertices, indices);
            return _unitBoxMeshKey;
        }

        public int AddMaterial(FallbackPbrMaterialData data)
        {
            int key = _nextMaterialKey++;
            Materials.Add(new SyntheticMaterialAsset(key, data));
            return key;
        }

        public void AddDraw(
            int materialKey,
            int meshKey,
            Matrix4x4 worldUnity,
            Vector3 worldCenterUnity,
            Vector3 worldBoundsExtentUnity,
            bool castShadows,
            bool receiveShadows,
            int reflectionProbeIndex)
        {
            float viewDepth = Vector3.Dot(worldCenterUnity - _cameraPos, _cameraForward);
            Draws.Add(new SyntheticSceneDraw(
                ItemIndex: _nextItemIndex++,
                MaterialKey: materialKey,
                MeshKey: meshKey,
                WorldUnity: worldUnity,
                ViewDepth: viewDepth,
                CastShadows: castShadows,
                ReceiveShadows: receiveShadows,
                ReflectionProbeIndex: reflectionProbeIndex,
                WorldCenterUnity: worldCenterUnity,
                WorldBoundsExtentUnity: worldBoundsExtentUnity));
        }
    }
}
}
