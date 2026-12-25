#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;

namespace AssetStudio.Avalonia.Services.VisualComparison
{
using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed record VisualCaptureRequest(
    ShaderPreviewBackendKind Backend,
    bool ForceSoftware = false,
    int Width = 1280,
    int Height = 720,
    VisualCameraSettings? Camera = null,
    bool EnableShadows = true,
    bool EnableSkybox = true,
    bool EnableFog = true,
    bool CaptureHdrPixels = false,
    float AnimationTimeSeconds = 0f,
    float ParticleSimulationTimeSeconds = 0f,
    string? OutputArtifactsDirectory = null);

public sealed record VisualCaptureResult(
    VisualImageBuffer Image,
    VisualCaptureConditions Conditions,
    RendererPipelineTraceReport PipelineTrace,
    int RenderedDrawCount,
    int RealShaderDrawCount,
    int FallbackPbrDrawCount,
    double RenderDurationMs);

public sealed class Scene3DVisualCaptureService
{
    public static bool IsBackendAvailable(ShaderPreviewBackendKind backend, bool forceSoftware = false)
    {
        try
        {
            switch (backend)
            {
                case ShaderPreviewBackendKind.Direct3D11:
                    return OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost();

                case ShaderPreviewBackendKind.Vulkan:
                    return VulkanPreviewDevice.IsAvailable(out _, forceSoftware);

                case ShaderPreviewBackendKind.OpenGL:
                    using (var context = OpenGlOffscreenContext.Create(forceSoftware))
                    {
                        return context.Capabilities.SupportsGl41;
                    }

                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException or DllNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    internal static IShaderPreviewDevice CreateHeadlessDevice(ShaderPreviewBackendKind backend, bool forceSoftware = false) =>
        backend switch
        {
            ShaderPreviewBackendKind.Direct3D11 => OperatingSystem.IsWindows()
                ? new D3D11PreviewDevice()
                : throw new PlatformNotSupportedException("Direct3D 11 headless capture requires Windows."),
            ShaderPreviewBackendKind.Vulkan => new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: forceSoftware)),
            ShaderPreviewBackendKind.OpenGL => new OpenGlPreviewDevice(forceSoftware: forceSoftware),
            _ => throw new PlatformNotSupportedException($"Headless visual capture backend '{backend}' is not supported.")
        };

    public static (Matrix4x4 ViewRightHanded, Matrix4x4 OpenGlProjection, Vector3 EyeRightHanded) BuildSceneRendererCamera(
        VisualCameraSettings unityCamera,
        int width,
        int height)
    {
        ArgumentNullException.ThrowIfNull(unityCamera);
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }

        var posLh = ToVector3OrDefault(unityCamera.Position, Vector3.Zero);
        var forwardLh = ToVector3OrDefault(unityCamera.Forward, Vector3.Zero);
        if (forwardLh.LengthSquared() <= 1e-8f)
        {
            var euler = ToVector3OrDefault(unityCamera.RotationEuler, Vector3.Zero);
            var rotation = UnityEulerDegreesToQuaternion(euler);
            forwardLh = Vector3.Transform(Vector3.UnitZ, rotation);
        }
        forwardLh = Vector3.Normalize(forwardLh.LengthSquared() > 1e-8f ? forwardLh : Vector3.UnitZ);

        var upLh = ToVector3OrDefault(unityCamera.Up, Vector3.UnitY);
        if (upLh.LengthSquared() <= 1e-8f)
        {
            upLh = MathF.Abs(forwardLh.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        }
        else
        {
            upLh = Vector3.Normalize(upLh);
            var crossCheck = Vector3.Cross(forwardLh, upLh);
            if (crossCheck.LengthSquared() <= 1e-8f)
            {
                upLh = MathF.Abs(forwardLh.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
            }
        }

        // Convert Unity LH vectors (+X right, +Y up, +Z forward) to Scene3D RH space via X-mirror (-X, Y, Z),
        // matching Scene3DCameraInfo and D3D11ShaderPreviewRenderer.ConvertSceneCamera.
        var eyeRh = new Vector3(-posLh.X, posLh.Y, posLh.Z);
        var forwardRh = Vector3.Normalize(new Vector3(-forwardLh.X, forwardLh.Y, forwardLh.Z));
        var upRh = Vector3.Normalize(new Vector3(-upLh.X, upLh.Y, upLh.Z));

        var viewRh = Matrix4x4.CreateLookTo(eyeRh, forwardRh, upRh);
        float aspect = (float)width / height;
        float near = float.IsFinite(unityCamera.NearClip) && unityCamera.NearClip > 0f ? unityCamera.NearClip : 0.1f;
        float far = float.IsFinite(unityCamera.FarClip) && unityCamera.FarClip > near ? unityCamera.FarClip : near + 1000f;

        Matrix4x4 openGlProjection;
        if (unityCamera.Orthographic)
        {
            float orthoSize = float.IsFinite(unityCamera.OrthographicSize) && unityCamera.OrthographicSize > 0f
                ? unityCamera.OrthographicSize
                : 5f;
            openGlProjection = Scene3DCameraInfo.OrthographicProjection(aspect, orthoSize, near, far);
        }
        else
        {
            float fovDegrees = float.IsFinite(unityCamera.FieldOfView) && unityCamera.FieldOfView > 0.01f && unityCamera.FieldOfView < 179.99f
                ? unityCamera.FieldOfView
                : 60f;
            float fovRad = fovDegrees * (MathF.PI / 180f);
            float yScale = 1.0f / MathF.Tan(fovRad * 0.5f);
            float xScale = yScale / aspect;
            float invRange = 1.0f / (near - far);

            openGlProjection = new Matrix4x4(
                xScale, 0f, 0f, 0f,
                0f, yScale, 0f, 0f,
                0f, 0f, (far + near) * invRange, -1f,
                0f, 0f, (2f * far * near) * invRange, 0f);
        }

        return (viewRh, openGlProjection, eyeRh);
    }

    public VisualCaptureResult CaptureUnityBundleScene(
        string bundleOrFolderPath,
        VisualCaptureRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleOrFolderPath);
        ArgumentNullException.ThrowIfNull(request);
        ValidateDimensions(request.Width, request.Height);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(bundleOrFolderPath) && !Directory.Exists(bundleOrFolderPath))
        {
            throw new FileNotFoundException($"Bundle or folder not found: '{bundleOrFolderPath}'.", bundleOrFolderPath);
        }

        using var manager = new AssetsManager { LazyLoading = false };
        if (Directory.Exists(bundleOrFolderPath))
        {
            manager.LoadFolder(bundleOrFolderPath, cancellationToken);
        }
        else
        {
            manager.LoadFiles([bundleOrFolderPath], cancellationToken);
        }

        string title = Path.GetFileName(bundleOrFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(manager.assetsFileList, title);
        var cameraSettings = request.Camera ?? ResolveDefaultCamera(snapshot);
        var (viewRh, projGl, eyeRh) = BuildSceneRendererCamera(cameraSettings, request.Width, request.Height);
        var (viewUnity, projUnity, eyeUnity) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        var effectiveLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            snapshot.SceneLights,
            useSceneLights: snapshot.SceneLights.Count > 0,
            snapshot.Environment,
            eyeRh);

        var diskPathsByName = BuildDiskPathLookup(manager.assetsFileList);
        using var session = new Scene3DShaderAssetSession(
            manager,
            fileName => diskPathsByName.TryGetValue(fileName, out var diskPath) ? diskPath : null);
        using var device = CreateHeadlessDevice(request.Backend, request.ForceSoftware);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        var cache = ShaderPreviewSceneCache.Shared;
        var variants = new SceneMaterialVariants();
        var environment = snapshot.Environment;

        bool hasEnvironmentReflections = UploadSceneEnvironment(
            renderer, session, snapshot, environment, cache, variants, cancellationToken);

        var (animTransforms, animMeshes) = EvaluateSceneAnimations(manager.assetsFileList, snapshot, request.AnimationTimeSeconds);

        var (variantFogMode, variantEnableShadows, variantEnableAdditionalLights, _) =
            SceneMaterialVariants.ResolveVariantKeyOptions(snapshot, backendKind: device.BackendKind);
        var declaredLightmaps = snapshot.Lightmaps
            .Where(static lm => lm != null && lm.Index >= 0)
            .GroupBy(static lm => lm.Index)
            .ToDictionary(static g => g.Key, static g => g.First());
        var declaredLightmapsFrozen = declaredLightmaps.ToFrozenDictionary();

        var uploadedMeshKeys = new Dictionary<int, int>();
        var preparedRealMaterials = new Dictionary<int, bool>();
        var fallbackTextureMeta = new Dictionary<int, Scene3DFallbackTextureMetadata>();
        var uploadedFallbackTextures = new HashSet<(int TextureIndex, bool Srgb)>();
        var preparedFallbackMaterials = new HashSet<int>();
        var draws = new List<Scene3DShaderDraw>(snapshot.Items.Count);
        var loadedProbeBounds = new List<Scene3DReflectionProbeBounds>();

        if (snapshot.ReflectionProbes.Count > 0)
        {
            for (int i = 0; i < snapshot.ReflectionProbes.Count; i++)
            {
                var probe = snapshot.ReflectionProbes[i];
                if (probe is { IsEnabled: true, EffectiveTexture.IsValid: true })
                {
                    var worldPosUnity = new Vector3(-probe.WorldPositionRH.X, probe.WorldPositionRH.Y, probe.WorldPositionRH.Z);
                    var q = probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f
                        ? probe.WorldToProbeRotationUnity
                        : Quaternion.Identity;
                    var halfSize = Vector3.Abs(probe.BoxSize) * 0.5f;
                    var boxCenter = worldPosUnity + new Vector3(-probe.BoxOffsetRH.X, probe.BoxOffsetRH.Y, probe.BoxOffsetRH.Z);
                    loadedProbeBounds.Add(new Scene3DReflectionProbeBounds(
                        boxCenter - halfSize, boxCenter + halfSize, worldPosUnity, probe.Importance, q, probe.BlendDistance));
                }
            }
        }

        int realShaderDrawCount = 0;
        int fallbackPbrDrawCount = 0;
        bool hasTerrain = false;
        bool hasParticles = false;
        bool hasWorldSpaceUi = false;

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = snapshot.Items[i];
            if (item == null || item.IsCollider || !item.IsActive)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.TerrainDataId))
            {
                hasTerrain = true;
            }

            int meshKey;
            if (animMeshes.TryGetValue(item.Index, out var animatedFrame))
            {
                meshKey = Scene3DShaderKeyCodec.AnimatedShaderMeshKey(item.Index);
                try
                {
                    var animatedMesh = Scene3DShaderAssetSession.BuildAnimatedMeshVertices(animatedFrame);
                    renderer.AddMesh(meshKey, animatedMesh.Vertices, animatedMesh.Indices);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
                {
                    continue;
                }
            }
            else if (!TryEnsureMeshUploaded(renderer, session, snapshot, item.MeshIndex, uploadedMeshKeys, cancellationToken, out meshKey))
            {
                continue;
            }

            var worldRh = animTransforms.TryGetValue((item.SourceFileName, item.GameObjectPathId), out var overrideWorldRh)
                ? overrideWorldRh
                : item.WorldMatrix;
            var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(worldRh);
            var centerRh = (item.WorldMin + item.WorldMax) * 0.5f;
            var worldCenterUnity = new Vector3(-centerRh.X, centerRh.Y, centerRh.Z);
            var worldBoundsExtentUnity = Vector3.Abs(item.WorldMax - item.WorldMin) * 0.5f;
            float viewDepth = Vector3.Dot(worldCenterUnity - eyeUnity, Vector3.Normalize(ToVector3OrDefault(cameraSettings.Forward, Vector3.UnitZ)));

            bool usedRealShader = false;
            int materialKey = 0;
            if (!SceneMaterialVariants.IsSpriteFallbackRenderItem(item) && (item.MaterialPathId != 0 || item.GameObjectPathId != 0))
            {
                if (variants.TryGetRealMaterialKey(
                    item,
                    declaredLightmapsFrozen,
                    uses2DRenderer: false,
                    variantFogMode,
                    variantEnableShadows,
                    variantEnableAdditionalLights,
                    device.BackendKind,
                    out int realMatKey,
                    out bool isLightmapped,
                    out bool hasDirLm,
                    out bool hasShadowMask))
                {
                    if (!preparedRealMaterials.TryGetValue(realMatKey, out bool ready))
                    {
                        var basePrepOpts = new Scene3DShaderPrepareOptions(
                            EnableShadows: request.EnableShadows && variantEnableShadows,
                            EnableAdditionalLights: variantEnableAdditionalLights,
                            EnableLightmap: isLightmapped,
                            EnableDirLightmap: hasDirLm,
                            EnableShadowmask: hasShadowMask,
                            FogMode: variantFogMode);
                        var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(basePrepOpts, environment) ?? basePrepOpts;
                        try
                        {
                            var prepared = session.TryPrepareMaterial(snapshot, item, cache, cancellationToken, prepOpts);
                            if (prepared != null && D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared.Scene, out _))
                            {
                                renderer.AddMaterial(realMatKey, prepared.Scene);
                                ready = true;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            ready = false;
                        }
                        preparedRealMaterials[realMatKey] = ready;
                    }

                    if (ready)
                    {
                        materialKey = realMatKey;
                        usedRealShader = true;
                    }
                }
            }

            if (!usedRealShader)
            {
                materialKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
                if (preparedFallbackMaterials.Add(materialKey))
                {
                    EnsureFallbackTexturesUploaded(renderer, session, snapshot, item, cache, uploadedFallbackTextures, fallbackTextureMeta, cancellationToken);
                    var fallbackData = ScenePbrMaterials.BuildFallbackPbrMaterialData(item, liveOverride: null, fallbackTextureMeta, sessionTextureOverrides: null);
                    renderer.SetFallbackMaterial(materialKey, fallbackData);
                }
            }

            var probeSel = item.ReflectionProbeUsage != 0 && loadedProbeBounds.Count > 0
                ? SceneReflectionProbes.SelectDualReflectionProbes(worldCenterUnity, loadedProbeBounds, useProbeRotation: usedRealShader && renderer.UsesProbeRotation(materialKey))
                : new Scene3DDualReflectionProbeSelection(-1, -1, 1f);

            int lightmapIndex = declaredLightmaps.ContainsKey(item.LightmapIndex) ? item.LightmapIndex : -1;
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: item.Index,
                MaterialKey: materialKey,
                MeshKey: meshKey,
                WorldUnity: worldUnity,
                ViewDepth: viewDepth,
                IsFallbackPbr: !usedRealShader,
                CastShadows: item.CastShadows,
                ReceiveShadows: item.ReceiveShadows,
                LightmapIndex: lightmapIndex,
                LightmapScaleOffset: item.LightmapScaleOffset,
                ReflectionProbeIndex: probeSel.PrimaryIndex,
                WorldCenterUnity: worldCenterUnity,
                WorldBoundsExtentUnity: worldBoundsExtentUnity,
                ShadowPassOnly: item.IsShadowsOnly,
                RenderingLayerMask: item.RenderingLayerMask,
                SecondaryReflectionProbeIndex: probeSel.SecondaryIndex,
                ReflectionProbeBlendWeight: probeSel.BlendWeight,
                UseHdrpProbeVolumes: !usedRealShader && IsHdrpPipeline(environment)));

            if (!item.IsShadowsOnly)
            {
                if (usedRealShader) realShaderDrawCount++;
                else fallbackPbrDrawCount++;
            }
        }

        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = request.EnableShadows,
            EnableSkybox = request.EnableSkybox,
            EnableFog = request.EnableFog,
            RequireCpuReadback = true,
            UseSharedPresent = false,
            CaptureHdrPixels = request.CaptureHdrPixels
        };

        var startTimestamp = Stopwatch.GetTimestamp();
        var frame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity,
            request.Width, request.Height,
            request.AnimationTimeSeconds,
            cancellationToken,
            renderOptions,
            sceneLighting: effectiveLighting,
            cameraNear: cameraSettings.NearClip,
            cameraFar: cameraSettings.FarClip);
        double renderDurationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

        ClassifyBundleProbes(manager.assetsFileList, snapshot, animMeshes.Count > 0 || animTransforms.Count > 0, out var collectedProbes, out var uncollectedProbes);
        if (collectedProbes.Contains(VisualReferenceProbeKind.Particles)) hasParticles = true;
        if (collectedProbes.Contains(VisualReferenceProbeKind.WorldSpaceUi3D)) hasWorldSpaceUi = true;

        bool fogActive = request.EnableFog && environment?.FogEnabled == true;
        bool hasPostFx = environment?.CameraVolumes != null || environment?.HdrpVolumes != null;
        string tonemapMode = ResolveTonemappingMode(environment, eyeUnity);
        int shadowCascades = ResolveShadowCascades(environment);
        bool isSoftware = device.Capabilities.IsSoftwareRenderer;
        string deviceName = ResolveDeviceDisplayName(device);

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            backendKind: device.BackendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftware,
            sceneLighting: effectiveLighting,
            renderOptions: renderOptions,
            colorSpace: "Linear",
            renderPipeline: environment?.ActiveRenderPipeline,
            realShaderDrawCount: realShaderDrawCount,
            fallbackPbrDrawCount: fallbackPbrDrawCount,
            hasActiveReflections: hasEnvironmentReflections || loadedProbeBounds.Count > 0,
            hasPlanarReflections: renderer.LastFramePlanarReflectionActive,
            shadowCascades: shadowCascades,
            hasActiveParticles: hasParticles,
            hasActiveTerrain: hasTerrain,
            hasActiveWorldSpaceUi: hasWorldSpaceUi,
            hasActivePostProcessing: hasPostFx,
            tonemappingMode: tonemapMode);

        var conditions = new VisualCaptureConditions(
            BackendKind: device.BackendKind,
            BackendDeviceName: deviceName,
            IsSoftwareBackend: isSoftware,
            RenderPipeline: trace.RenderPipeline,
            Resolution: new VisualResolution(frame.Width, frame.Height),
            ColorSpace: "Linear",
            CameraSettings: cameraSettings,
            ShadowsEnabled: renderOptions.EnableShadows,
            ShadowCascades: shadowCascades,
            SkyboxEnabled: renderOptions.EnableSkybox,
            FogEnabled: fogActive,
            PostProcessingEnabled: hasPostFx,
            TonemappingMode: tonemapMode,
            AnimationTimeSeconds: request.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: request.ParticleSimulationTimeSeconds,
            AntialiasingSettings: new VisualAntialiasingSettings("None", 1, false),
            RenderTargetFormat: BuildRenderTargetFormat(request.CaptureHdrPixels),
            HdrCaptureEnabled: request.CaptureHdrPixels,
            CollectedProbes: collectedProbes,
            UncollectedProbes: uncollectedProbes);

        var image = new VisualImageBuffer(frame.Width, frame.Height, frame.RgbaPixels, frame.HdrRgbaPixels);
        SaveCaptureArtifactIfRequested(image, request.OutputArtifactsDirectory);

        return new VisualCaptureResult(
            Image: image,
            Conditions: conditions,
            PipelineTrace: trace,
            RenderedDrawCount: frame.RenderedItemIndices.Count,
            RealShaderDrawCount: realShaderDrawCount,
            FallbackPbrDrawCount: fallbackPbrDrawCount,
            RenderDurationMs: renderDurationMs);
    }

    public VisualCaptureResult CaptureSyntheticScene(
        SyntheticVisualReferenceScene syntheticScene,
        VisualCaptureRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(syntheticScene);
        ArgumentNullException.ThrowIfNull(request);
        ValidateDimensions(request.Width, request.Height);
        cancellationToken.ThrowIfCancellationRequested();

        var cameraSettings = request.Camera ?? syntheticScene.Camera;
        var (viewRh, projGl, eyeRh) = BuildSceneRendererCamera(cameraSettings, request.Width, request.Height);
        var (viewUnity, projUnity, eyeUnity) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);

        using var device = CreateHeadlessDevice(request.Backend, request.ForceSoftware);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        if (syntheticScene.EnvironmentCubemap != null)
        {
            renderer.SetEnvironmentReflection(syntheticScene.EnvironmentCubemap, syntheticScene.EnvironmentCubemapFormat, intensity: 1.0f, isHdr: false);
        }
        if (syntheticScene.ReflectionProbes.Count > 0)
        {
            renderer.SetReflectionProbes(syntheticScene.ReflectionProbes);
        }

        for (int i = 0; i < syntheticScene.Meshes.Count; i++)
        {
            var mesh = syntheticScene.Meshes[i];
            renderer.AddMesh(mesh.MeshKey, mesh.Vertices, mesh.Indices);
        }

        for (int i = 0; i < syntheticScene.Materials.Count; i++)
        {
            var mat = syntheticScene.Materials[i];
            renderer.SetFallbackMaterial(mat.MaterialKey, mat.Data);
        }

        var draws = new Scene3DShaderDraw[syntheticScene.Draws.Count];
        for (int i = 0; i < syntheticScene.Draws.Count; i++)
        {
            var d = syntheticScene.Draws[i];
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: d.ItemIndex,
                MaterialKey: d.MaterialKey,
                MeshKey: d.MeshKey,
                WorldUnity: d.WorldUnity,
                ViewDepth: d.ViewDepth,
                IsFallbackPbr: true,
                CastShadows: d.CastShadows ? Renderer.ShadowCastingModeOn : Renderer.ShadowCastingModeOff,
                ReceiveShadows: (byte)(d.ReceiveShadows ? 1 : 0),
                ReflectionProbeIndex: d.ReflectionProbeIndex,
                WorldCenterUnity: d.WorldCenterUnity,
                WorldBoundsExtentUnity: d.WorldBoundsExtentUnity);
        }

        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = request.EnableShadows,
            EnableSkybox = request.EnableSkybox,
            EnableFog = request.EnableFog,
            RequireCpuReadback = true,
            UseSharedPresent = false,
            CaptureHdrPixels = request.CaptureHdrPixels
        };

        var startTimestamp = Stopwatch.GetTimestamp();
        var frame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity,
            request.Width, request.Height,
            request.AnimationTimeSeconds,
            cancellationToken,
            renderOptions,
            sceneLighting: syntheticScene.EffectiveLighting,
            cameraNear: cameraSettings.NearClip,
            cameraFar: cameraSettings.FarClip);
        double renderDurationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

        var environment = syntheticScene.EffectiveLighting.Environment;
        bool fogActive = request.EnableFog && environment?.FogEnabled == true;
        bool hasParticles = syntheticScene.IncludedProbes.Contains(VisualReferenceProbeKind.Particles);
        bool hasTerrain = syntheticScene.IncludedProbes.Contains(VisualReferenceProbeKind.Terrain);
        bool hasWorldSpaceUi = syntheticScene.IncludedProbes.Contains(VisualReferenceProbeKind.WorldSpaceUi3D);
        bool isSoftware = device.Capabilities.IsSoftwareRenderer;
        string deviceName = ResolveDeviceDisplayName(device);
        int shadowCascades = ResolveShadowCascades(environment);
        string tonemapMode = syntheticScene.Metadata.VolumeSettings.TonemappingMode;

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            backendKind: device.BackendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftware,
            sceneLighting: syntheticScene.EffectiveLighting,
            renderOptions: renderOptions,
            colorSpace: syntheticScene.Metadata.ColorSpace,
            renderPipeline: syntheticScene.Metadata.RenderPipeline,
            realShaderDrawCount: 0,
            fallbackPbrDrawCount: draws.Length,
            hasActiveReflections: syntheticScene.EnvironmentCubemap != null || syntheticScene.ReflectionProbes.Count > 0,
            hasPlanarReflections: renderer.LastFramePlanarReflectionActive,
            shadowCascades: shadowCascades,
            hasActiveParticles: hasParticles,
            hasActiveTerrain: hasTerrain,
            hasActiveWorldSpaceUi: hasWorldSpaceUi,
            hasActivePostProcessing: syntheticScene.Metadata.VolumeSettings.HasVolume,
            tonemappingMode: tonemapMode);

        var conditions = new VisualCaptureConditions(
            BackendKind: device.BackendKind,
            BackendDeviceName: deviceName,
            IsSoftwareBackend: isSoftware,
            RenderPipeline: trace.RenderPipeline,
            Resolution: new VisualResolution(frame.Width, frame.Height),
            ColorSpace: syntheticScene.Metadata.ColorSpace,
            CameraSettings: cameraSettings,
            ShadowsEnabled: renderOptions.EnableShadows,
            ShadowCascades: shadowCascades,
            SkyboxEnabled: renderOptions.EnableSkybox,
            FogEnabled: fogActive,
            PostProcessingEnabled: syntheticScene.Metadata.VolumeSettings.HasVolume,
            TonemappingMode: tonemapMode,
            AnimationTimeSeconds: syntheticScene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: syntheticScene.ParticleSimulationTimeSeconds,
            AntialiasingSettings: syntheticScene.Metadata.AntialiasingSettings,
            RenderTargetFormat: BuildRenderTargetFormat(request.CaptureHdrPixels),
            HdrCaptureEnabled: request.CaptureHdrPixels,
            CollectedProbes: syntheticScene.IncludedProbes,
            UncollectedProbes: Array.Empty<VisualReferenceProbeKind>());

        var image = new VisualImageBuffer(frame.Width, frame.Height, frame.RgbaPixels, frame.HdrRgbaPixels);
        SaveCaptureArtifactIfRequested(image, request.OutputArtifactsDirectory);

        return new VisualCaptureResult(
            Image: image,
            Conditions: conditions,
            PipelineTrace: trace,
            RenderedDrawCount: frame.RenderedItemIndices.Count,
            RealShaderDrawCount: 0,
            FallbackPbrDrawCount: draws.Length,
            RenderDurationMs: renderDurationMs);
    }

    public VisualCaptureResult CaptureSingleMaterialPreview(
        string bundleOrFolderPath,
        string? materialNameFilter,
        ShaderPreviewBackendKind backend,
        int size = 256,
        bool forceSoftware = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleOrFolderPath);
        if (size <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Preview size must be positive.");
        }
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(bundleOrFolderPath) && !Directory.Exists(bundleOrFolderPath))
        {
            throw new FileNotFoundException($"Bundle or folder not found: '{bundleOrFolderPath}'.", bundleOrFolderPath);
        }

        using var manager = new AssetsManager { LazyLoading = true };
        if (Directory.Exists(bundleOrFolderPath))
        {
            manager.LoadFolder(bundleOrFolderPath, cancellationToken);
        }
        else
        {
            manager.LoadFiles([bundleOrFolderPath], cancellationToken);
        }

        var (material, shader) = FindMaterialAndShader(manager, materialNameFilter);
        var scene = ShaderPreviewService.Prepare(
            shader,
            material,
            static (_, _) => { },
            handle => handle.RealObject ?? manager.ResolveHandle(handle) ?? FindObjectByHandle(manager.assetsFileList, handle),
            cancellationToken,
            cache: ShaderPreviewSceneCache.Shared);

        using var device = CreateHeadlessDevice(backend, forceSoftware);
        var startTimestamp = Stopwatch.GetTimestamp();
        ShaderPreviewFrame frame;
        bool isFallback;

        if (scene.HdrpLitPreview is { } hdrpPreview)
        {
            using var hdrpRenderer = new HdrpLitPreviewRenderer(hdrpPreview, device);
            frame = hdrpRenderer.Render(ShaderPreviewCamera.Default, cancellationToken);
            isFallback = true;
        }
        else
        {
            var sizedScene = scene with { OutputSizeOverride = size };
            using var previewRenderer = new ShaderPreviewRenderer(sizedScene, device);
            frame = previewRenderer.Render(ShaderPreviewCamera.Default, cancellationToken);
            isFallback = scene.FallbackKind != ShaderPreviewFallbackKind.NativeCompiled;
        }

        double renderDurationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        bool isSoftware = device.Capabilities.IsSoftwareRenderer;
        string deviceName = ResolveDeviceDisplayName(device);
        string pipelineLabel = scene.PipelineKind switch
        {
            Pipelines.RenderPipelineKind.Hdrp => "HDRP",
            Pipelines.RenderPipelineKind.Urp => "URP",
            _ => "Built-in"
        };

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            backendKind: device.BackendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftware,
            sceneLighting: null,
            enableShadows: false,
            enableSkybox: false,
            enableFog: false,
            unifiedMode: scene.HdrpLitPreview != null,
            captureHdrPixels: false,
            colorSpace: scene.LinearColorSpace ? "Linear" : "Gamma",
            renderPipeline: pipelineLabel,
            realShaderDrawCount: isFallback ? 0 : 1,
            fallbackPbrDrawCount: isFallback ? 1 : 0);

        var cameraSettings = new VisualCameraSettings(
            Name: "MaterialPreviewCamera",
            Position: [0f, 0f, -ShaderPreviewCamera.Default.Distance],
            RotationEuler: [0f, 0f, 0f],
            Forward: [0f, 0f, 1f],
            Up: [0f, 1f, 0f],
            FieldOfView: 35f,
            Orthographic: false,
            OrthographicSize: 1f,
            NearClip: ShaderPreviewCamera.Near,
            FarClip: ShaderPreviewCamera.Far,
            ClearFlags: "SolidColor",
            BackgroundColor: [0.18f, 0.18f, 0.18f, 1f],
            AllowHdr: true,
            AllowMsaa: false);

        var conditions = new VisualCaptureConditions(
            BackendKind: device.BackendKind,
            BackendDeviceName: deviceName,
            IsSoftwareBackend: isSoftware,
            RenderPipeline: pipelineLabel,
            Resolution: new VisualResolution(frame.Width, frame.Height),
            ColorSpace: scene.LinearColorSpace ? "Linear" : "Gamma",
            CameraSettings: cameraSettings,
            ShadowsEnabled: false,
            ShadowCascades: 0,
            SkyboxEnabled: false,
            FogEnabled: false,
            PostProcessingEnabled: false,
            TonemappingMode: "ACES",
            AnimationTimeSeconds: 0f,
            ParticleSimulationTimeSeconds: 0f,
            AntialiasingSettings: new VisualAntialiasingSettings("None", 1, false),
            RenderTargetFormat: BuildRenderTargetFormat(captureHdrPixels: false),
            HdrCaptureEnabled: false,
            CollectedProbes: Array.Empty<VisualReferenceProbeKind>(),
            UncollectedProbes: Array.Empty<VisualReferenceProbeKind>());

        return new VisualCaptureResult(
            Image: new VisualImageBuffer(frame.Width, frame.Height, frame.RgbaPixels),
            Conditions: conditions,
            PipelineTrace: trace,
            RenderedDrawCount: 1,
            RealShaderDrawCount: isFallback ? 0 : 1,
            FallbackPbrDrawCount: isFallback ? 1 : 0,
            RenderDurationMs: renderDurationMs);
    }

    public VisualComparisonReport CompareReferenceImage(
        VisualReferenceMetadata reference,
        VisualImageBuffer referenceImage,
        VisualCaptureResult actual,
        VisualComparisonThresholds? thresholds = null,
        string? artifactOutputDir = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(referenceImage);
        ArgumentNullException.ThrowIfNull(actual);

        var effectiveThresholds = thresholds ?? new VisualComparisonThresholds();
        var equivalence = VisualConditionEquivalenceEvaluator.Evaluate(reference, actual.Conditions);
        var (fullFrameMetrics, regionResults, metricsPassed, metricFailures) = VisualImageMetrics.Compare(
            referenceImage,
            actual.Image,
            reference.RegionsOfInterest,
            effectiveThresholds);

        var failureReasons = new List<string>(metricFailures);
        var warnings = new List<string>();
        for (int i = 0; i < equivalence.Items.Count; i++)
        {
            var item = equivalence.Items[i];
            if (item.Status == VisualConditionStatus.Mismatch)
            {
                string detail = string.IsNullOrWhiteSpace(item.Detail) ? string.Empty : $" ({item.Detail})";
                failureReasons.Add($"Condition mismatch '{item.Condition}': reference={item.ReferenceValue}, actual={item.ActualValue}{detail}.");
            }
            else if (item.Status == VisualConditionStatus.ExpectedLimitation)
            {
                string detail = string.IsNullOrWhiteSpace(item.Detail) ? string.Empty : $" ({item.Detail})";
                warnings.Add($"Expected limitation '{item.Condition}': reference={item.ReferenceValue}, actual={item.ActualValue}{detail}.");
            }
        }

        string? actualImagePath = null;
        string? diffImagePath = null;
        string? sideBySideImagePath = null;
        string? referenceImagePath = reference.ReferenceImagePath;

        if (!string.IsNullOrWhiteSpace(artifactOutputDir))
        {
            Directory.CreateDirectory(artifactOutputDir);
            actualImagePath = Path.Combine(artifactOutputDir, "actual.png");
            diffImagePath = Path.Combine(artifactOutputDir, "diff.png");
            sideBySideImagePath = Path.Combine(artifactOutputDir, "side-by-side.png");

            VisualPngCodec.SaveRgba8(actualImagePath, actual.Image);
            var diffImage = VisualImageMetrics.GenerateAmplifiedDiffMap(referenceImage, actual.Image);
            VisualPngCodec.SaveRgba8(diffImagePath, diffImage);
            var sideBySide = VisualImageMetrics.GenerateSideBySideComposite(referenceImage, actual.Image);
            VisualPngCodec.SaveRgba8(sideBySideImagePath, sideBySide);
        }

        bool passed = metricsPassed && equivalence.AllStrictConditionsMatched;
        string reportId = $"{reference.ReferenceId}_vs_{actual.Conditions.BackendKind}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";

        var report = new VisualComparisonReport(
            ReportId: reportId,
            GeneratedUtc: DateTimeOffset.UtcNow,
            Reference: reference,
            ActualConditions: actual.Conditions,
            Equivalence: equivalence,
            PipelineTrace: actual.PipelineTrace,
            Thresholds: effectiveThresholds,
            FullFrameMetrics: fullFrameMetrics,
            RegionResults: regionResults,
            Passed: passed,
            FailureReasons: failureReasons,
            Warnings: warnings,
            ReferenceImagePath: referenceImagePath,
            ActualImagePath: actualImagePath,
            DiffImagePath: diffImagePath,
            SideBySideImagePath: sideBySideImagePath);

        if (!string.IsNullOrWhiteSpace(artifactOutputDir))
        {
            report.WriteJson(Path.Combine(artifactOutputDir, "report.json"));
            File.WriteAllText(Path.Combine(artifactOutputDir, "summary.md"), report.FormatMarkdownSummary(), Encoding.UTF8);
        }

        return report;
    }

    public VisualComparisonReport CompareBackends(
        SyntheticVisualReferenceScene syntheticScene,
        VisualCaptureRequest baselineRequest,
        VisualCaptureRequest candidateRequest,
        VisualComparisonThresholds? thresholds = null,
        string? artifactOutputDir = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(syntheticScene);
        ArgumentNullException.ThrowIfNull(baselineRequest);
        ArgumentNullException.ThrowIfNull(candidateRequest);

        var baseline = CaptureSyntheticScene(syntheticScene, baselineRequest, cancellationToken);
        var candidate = CaptureSyntheticScene(syntheticScene, candidateRequest, cancellationToken);

        string? referenceImagePath = null;
        string? referenceSha256 = null;
        if (!string.IsNullOrWhiteSpace(artifactOutputDir))
        {
            Directory.CreateDirectory(artifactOutputDir);
            referenceImagePath = Path.Combine(artifactOutputDir, "reference.png");
            VisualPngCodec.SaveRgba8(referenceImagePath, baseline.Image);
            referenceSha256 = VisualReferenceManifest.ComputeFileSha256(referenceImagePath);
        }

        var crossMetadata = syntheticScene.Metadata with
        {
            ReferenceId = $"{syntheticScene.Metadata.ReferenceId}_{baseline.Conditions.BackendKind}_baseline",
            SourceKind = VisualReferenceSourceKind.CrossBackendInternal,
            GraphicsApi = baseline.Conditions.BackendDeviceName,
            Resolution = baseline.Conditions.Resolution,
            CameraSettings = baseline.Conditions.CameraSettings,
            RenderTargetFormat = baseline.Conditions.RenderTargetFormat,
            ReferenceImagePath = referenceImagePath,
            ReferenceImageSha256 = referenceSha256,
            CapturedUtc = DateTimeOffset.UtcNow
        };

        return CompareReferenceImage(crossMetadata, baseline.Image, candidate, thresholds, artifactOutputDir);
    }

    public VisualComparisonReport CompareBackends(
        string bundleOrFolderPath,
        VisualCaptureRequest baselineRequest,
        VisualCaptureRequest candidateRequest,
        VisualComparisonThresholds? thresholds = null,
        string? artifactOutputDir = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleOrFolderPath);
        ArgumentNullException.ThrowIfNull(baselineRequest);
        ArgumentNullException.ThrowIfNull(candidateRequest);

        var baseline = CaptureUnityBundleScene(bundleOrFolderPath, baselineRequest, cancellationToken);
        var candidate = CaptureUnityBundleScene(bundleOrFolderPath, candidateRequest, cancellationToken);

        string? referenceImagePath = null;
        string? referenceSha256 = null;
        if (!string.IsNullOrWhiteSpace(artifactOutputDir))
        {
            Directory.CreateDirectory(artifactOutputDir);
            referenceImagePath = Path.Combine(artifactOutputDir, "reference.png");
            VisualPngCodec.SaveRgba8(referenceImagePath, baseline.Image);
            referenceSha256 = VisualReferenceManifest.ComputeFileSha256(referenceImagePath);
        }

        string sceneName = Path.GetFileName(bundleOrFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string? bundleSha256 = File.Exists(bundleOrFolderPath)
            ? VisualReferenceManifest.ComputeFileSha256(bundleOrFolderPath)
            : null;

        var crossMetadata = new VisualReferenceMetadata(
            ReferenceId: $"{sceneName}_{baseline.Conditions.BackendKind}_baseline",
            SourceKind: VisualReferenceSourceKind.CrossBackendInternal,
            SceneName: sceneName,
            ViewName: baseline.Conditions.CameraSettings.Name,
            UnityVersion: "Bundle",
            RenderPipeline: baseline.Conditions.RenderPipeline,
            RenderPipelineVersion: baseline.Conditions.RenderPipeline,
            Platform: "Headless",
            GraphicsApi: baseline.Conditions.BackendDeviceName,
            Resolution: baseline.Conditions.Resolution,
            ColorSpace: baseline.Conditions.ColorSpace,
            QualitySettings: new VisualQualitySettings(
                ShadowResolution: baseline.Conditions.ShadowsEnabled ? "2048" : "None",
                ShadowCascades: baseline.Conditions.ShadowCascades,
                ShadowDistance: 50f,
                AntiAliasingSamples: baseline.Conditions.AntialiasingSettings.MsaaSampleCount,
                PixelLightCount: 0,
                AnisotropicFiltering: "PerTexture",
                GlobalTextureMipmapLimit: 0,
                AllowHdr: baseline.Conditions.HdrCaptureEnabled),
            CameraSettings: baseline.Conditions.CameraSettings,
            LightingSettings: new VisualLightingSettings(
                AmbientMode: "Trilight",
                AmbientSkyColor: [0f, 0f, 0f],
                AmbientEquatorColor: [0f, 0f, 0f],
                AmbientGroundColor: [0f, 0f, 0f],
                AmbientIntensity: 1f,
                ReflectionIntensity: 1f,
                SkyboxShaderName: baseline.Conditions.SkyboxEnabled ? "Skybox" : string.Empty,
                Lights: baseline.Conditions.ShadowsEnabled
                    ? [new VisualLightSettings("ShadowCaster", "Directional", [0f, 0f, 0f], [0f, 0f, 0f], [0f, -1f, 0f], [1f, 1f, 1f], 6500f, false, 1f, 100f, 0f, "Soft", 0.02f, 0.05f)]
                    : Array.Empty<VisualLightSettings>()),
            VolumeSettings: new VisualVolumeSettings(
                HasVolume: baseline.Conditions.PostProcessingEnabled,
                TonemappingMode: baseline.Conditions.TonemappingMode,
                BloomEnabled: false,
                BloomThreshold: 0f,
                BloomIntensity: 0f,
                BloomScatter: 0f,
                PostExposure: 0f,
                Contrast: 0f,
                Saturation: 0f,
                VignetteIntensity: 0f,
                FogEnabled: baseline.Conditions.FogEnabled,
                FogMode: baseline.Conditions.FogEnabled ? "Scene" : "None",
                FogColor: [0f, 0f, 0f],
                FogDensity: 0f,
                FogStartDistance: 0f,
                FogEndDistance: 0f),
            AnimationTime: new VisualAnimationTiming(
                AnimationTimeSeconds: baseline.Conditions.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: baseline.Conditions.ParticleSimulationTimeSeconds,
                ClipName: null,
                FrameRate: 60f),
            AntialiasingSettings: baseline.Conditions.AntialiasingSettings,
            RenderTargetFormat: baseline.Conditions.RenderTargetFormat,
            IncludedProbes: baseline.Conditions.CollectedProbes,
            RegionsOfInterest: Array.Empty<VisualRegionOfInterest>(),
            ReferenceImagePath: referenceImagePath,
            ReferenceImageSha256: referenceSha256,
            BundlePath: bundleOrFolderPath,
            BundleSha256: bundleSha256,
            CapturedUtc: DateTimeOffset.UtcNow);

        return CompareReferenceImage(crossMetadata, baseline.Image, candidate, thresholds, artifactOutputDir);
    }

    private static bool UploadSceneEnvironment(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Scene3DEnvironmentInfo? environment,
        ShaderPreviewSceneCache cache,
        SceneMaterialVariants variants,
        CancellationToken cancellationToken)
    {
        bool hasReflections = false;

        if (environment?.SkyboxMaterial.IsValid == true)
        {
            try
            {
                var skyboxScene = session.TryPrepareSkyboxMaterial(environment, cancellationToken, cache);
                if (skyboxScene != null)
                {
                    renderer.SetSkyboxMaterial(skyboxScene);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        if (environment != null)
        {
            var reflRef = environment.DefaultReflectionMode == 1 && environment.CustomReflectionTexture.IsValid
                ? environment.CustomReflectionTexture
                : (environment.GeneratedSkyboxReflectionTexture.IsValid
                    ? environment.GeneratedSkyboxReflectionTexture
                    : environment.CustomReflectionTexture);
            if (reflRef.IsValid)
            {
                try
                {
                    var reflTex = session.TryPrepareTexture(reflRef, linearColorSpace: true, cache, cancellationToken, out var reflFormat);
                    if (reflTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                    {
                        renderer.SetEnvironmentReflection(reflTex, reflFormat, intensity: environment.ReflectionIntensity);
                        hasReflections = true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
        }

        if (snapshot.Lightmaps.Count > 0)
        {
            for (int i = 0; i < snapshot.Lightmaps.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var lm = snapshot.Lightmaps[i];
                if (lm == null || !lm.ColorLightmap.IsValid)
                {
                    continue;
                }
                try
                {
                    var colorTex = session.TryPrepareTexture(lm.ColorLightmap, linearColorSpace: true, cache, cancellationToken, out var colorFormat);
                    if (colorTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                    {
                        continue;
                    }
                    var dirTex = lm.DirLightmap.IsValid
                        ? session.TryPrepareTexture(lm.DirLightmap, linearColorSpace: true, cache, cancellationToken, out _)
                        : null;
                    var maskTex = lm.ShadowMask.IsValid
                        ? session.TryPrepareTexture(lm.ShadowMask, linearColorSpace: true, cache, cancellationToken, out _)
                        : null;
                    renderer.AddLightmap(new Scene3DLightmapGpuEntry(lm.Index, colorTex, colorFormat, dirTex, maskTex));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
        }

        if (snapshot.ReflectionProbes.Count > 0)
        {
            var probeEntries = new List<Scene3DReflectionProbeGpuEntry>(snapshot.ReflectionProbes.Count);
            for (int i = 0; i < snapshot.ReflectionProbes.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var probe = snapshot.ReflectionProbes[i];
                if (probe is not { IsEnabled: true, EffectiveTexture.IsValid: true })
                {
                    continue;
                }
                try
                {
                    var cubeTex = session.TryPrepareTexture(probe.EffectiveTexture, linearColorSpace: true, cache, cancellationToken, out var cubeFormat);
                    if (cubeTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                    {
                        probeEntries.Add(SceneReflectionProbes.ConvertReflectionProbeToGpuEntry(probe, cubeTex, cubeFormat, out _));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
            if (probeEntries.Count > 0)
            {
                renderer.SetReflectionProbes(probeEntries);
                hasReflections = true;
            }
        }

        if (environment != null)
        {
            UploadDecalProjectors(renderer, session, environment, environment.HdrpDecalProjectors, cache, variants, isUrp: false, cancellationToken);
            if (environment.UrpDecalProjectors is { Count: > 0 } urpDecals)
            {
                UploadDecalProjectors(renderer, session, environment, urpDecals, cache, variants, isUrp: true, cancellationToken);
            }
        }

        return hasReflections;
    }

    private static void UploadDecalProjectors(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DEnvironmentInfo environment,
        IReadOnlyList<Scene3DHdrpDecalProjectorInfo> decals,
        ShaderPreviewSceneCache cache,
        SceneMaterialVariants variants,
        bool isUrp,
        CancellationToken cancellationToken)
    {
        if (decals.Count == 0)
        {
            return;
        }

        var matKeys = new Dictionary<(string File, long PathId), int>();
        var draws = new List<Scene3DHdrpDecalProjectorDraw>(decals.Count);
        for (int i = 0; i < decals.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var proj = decals[i];
            if (proj == null || proj.MaterialPathId == 0)
            {
                continue;
            }

            string file = string.IsNullOrEmpty(proj.MaterialSourceFileName) ? proj.SourceFileName : proj.MaterialSourceFileName;
            var id = (file.ToLowerInvariant(), proj.MaterialPathId);
            if (!matKeys.TryGetValue(id, out int matKey))
            {
                try
                {
                    var decalScene = isUrp
                        ? session.TryPrepareUrpDecalProjectorMaterial(environment, proj, cancellationToken, cache)
                        : session.TryPrepareHdrpDecalProjectorMaterial(environment, proj, cancellationToken, cache);
                    if (decalScene != null && D3D11ShaderPreviewRenderer.SupportsSceneRendering(decalScene, out _))
                    {
                        matKey = variants.ReserveKey();
                        renderer.AddMaterial(matKey, decalScene);
                    }
                    else
                    {
                        matKey = 0;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    matKey = 0;
                }
                matKeys[id] = matKey;
            }

            if (matKey > 0)
            {
                draws.Add(new Scene3DHdrpDecalProjectorDraw(matKey, proj));
            }
        }

        if (draws.Count > 0)
        {
            if (isUrp)
            {
                renderer.SetUrpDecalProjectors(draws);
            }
            else
            {
                renderer.SetHdrpDecalProjectors(draws);
            }
        }
    }

    private static bool TryEnsureMeshUploaded(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Dictionary<int, int> uploadedMeshKeys,
        CancellationToken cancellationToken,
        out int meshKey)
    {
        if (meshIndex < 0 || meshIndex >= snapshot.UniqueMeshes.Count)
        {
            meshKey = 0;
            return false;
        }

        if (uploadedMeshKeys.TryGetValue(meshIndex, out meshKey))
        {
            return meshKey != 0;
        }

        int key = Scene3DShaderKeyCodec.SessionShaderMeshKey(meshIndex);
        try
        {
            var unique = snapshot.UniqueMeshes[meshIndex];
            var prepared = session.TryPrepareSplitMesh(snapshot, meshIndex, unique.PreparedGeometry, cancellationToken);
            if (prepared is { Vertices.Length: > 0, Indices.Length: >= 3 })
            {
                renderer.AddMesh(key, prepared.Vertices, prepared.Indices);
                uploadedMeshKeys[meshIndex] = key;
                meshKey = key;
                return true;
            }

            var payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(unique);
            if (payload.IsValid)
            {
                var converted = Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
                renderer.AddMesh(key, converted.Vertices, converted.Indices);
                uploadedMeshKeys[meshIndex] = key;
                meshKey = key;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        uploadedMeshKeys[meshIndex] = 0;
        meshKey = 0;
        return false;
    }

    private static void EnsureFallbackTexturesUploaded(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        HashSet<(int TextureIndex, bool Srgb)> uploaded,
        Dictionary<int, Scene3DFallbackTextureMetadata> textureMeta,
        CancellationToken cancellationToken)
    {
        UploadSingleFallbackTexture(renderer, session, snapshot, item.TextureIndex, srgb: true, item.PreserveAlpha, cache, uploaded, textureMeta, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, item.NormalTextureIndex, srgb: false, preserveAlpha: false, cache, uploaded, textureMeta, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, item.MaskTextureIndex, srgb: false, preserveAlpha: false, cache, uploaded, textureMeta, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, item.EmissionTextureIndex, srgb: true, preserveAlpha: false, cache, uploaded, textureMeta, cancellationToken);
    }

    private static void UploadSingleFallbackTexture(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        int textureIndex,
        bool srgb,
        bool preserveAlpha,
        ShaderPreviewSceneCache cache,
        HashSet<(int TextureIndex, bool Srgb)> uploaded,
        Dictionary<int, Scene3DFallbackTextureMetadata> textureMeta,
        CancellationToken cancellationToken)
    {
        if (textureIndex < 0 || textureIndex >= snapshot.UniqueTextures.Count || uploaded.Contains((textureIndex, srgb)))
        {
            return;
        }

        ShaderPreviewTexture? decoded = null;
        try
        {
            if (snapshot.DirectTexturesByIndex != null && snapshot.DirectTexturesByIndex.TryGetValue(textureIndex, out var directTex) && directTex != null)
            {
                decoded = ShaderPreviewService.ReadTexture(directTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: !srgb, cache);
            }
            else
            {
                var texRef = snapshot.UniqueTextures[textureIndex];
                if (!string.IsNullOrWhiteSpace(texRef.AssetUniqueId))
                {
                    int hashIdx = texRef.AssetUniqueId.LastIndexOf('#');
                    if (hashIdx > 0 && long.TryParse(texRef.AssetUniqueId.AsSpan(hashIdx + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
                    {
                        var filePart = texRef.AssetUniqueId[..hashIdx];
                        var assetRef = new Scene3DAssetRef(filePart, pathId, texRef.AssetUniqueId);
                        decoded = session.TryPrepareTexture(assetRef, linearColorSpace: !srgb, cache, cancellationToken, out _);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            decoded = null;
        }

        if (decoded is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
        {
            uploaded.Add((textureIndex, srgb));
            return;
        }

        renderer.UploadFallbackSceneTexture(textureIndex, decoded, srgb);
        uploaded.Add((textureIndex, srgb));
        bool hasTransparent = decoded.Format == PreviewTextureFormat.Rgba8Unorm && ScenePbrMaterials.HasTransparentPixels(decoded.Pixels);
        textureMeta.TryGetValue(textureIndex, out var existing);
        textureMeta[textureIndex] = new Scene3DFallbackTextureMetadata(
            Width: decoded.Width,
            Height: decoded.Height,
            HasTransparentPixels: existing.HasTransparentPixels || hasTransparent,
            PreserveAlpha: existing.PreserveAlpha || preserveAlpha,
            HasSrgbGpu: existing.HasSrgbGpu || srgb,
            HasLinearGpu: existing.HasLinearGpu || !srgb,
            Version: existing.Version + 1);
    }

    private static (Dictionary<(string File, long PathId), Matrix4x4> Transforms, Dictionary<int, Scene3DAnimatedMeshFrame> Meshes)
        EvaluateSceneAnimations(
            IReadOnlyList<SerializedFile> files,
            Scene3DPreviewSnapshot snapshot,
            float animationTimeSeconds)
    {
        var transformOverrides = new Dictionary<(string File, long PathId), Matrix4x4>();
        var meshOverrides = new Dictionary<int, Scene3DAnimatedMeshFrame>();

        if (animationTimeSeconds == 0f)
        {
            return (transformOverrides, meshOverrides);
        }

        var visitedRoots = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
        for (int f = 0; f < files.Count; f++)
        {
            var objects = files[f].SnapshotObjects();
            for (int i = 0; i < objects.Length; i++)
            {
                if (objects[i] is not GameObject go)
                {
                    continue;
                }

                try
                {
                    var clipSet = Scene3DAnimationClipSet.Find(go, SceneGlbExportService.EnsureGameObjectComponentsLinked);
                    if (clipSet == null || clipSet.Clips.Count == 0 || !visitedRoots.Add(clipSet.Root))
                    {
                        continue;
                    }

                    var rig = Scene3DAnimationRig.Build(clipSet.Root);
                    var playback = Scene3DAnimationPlayback.Create(rig, clipSet.Clips[0], clipSet.Avatar, snapshot, out _);
                    if (playback == null)
                    {
                        continue;
                    }

                    var animFrame = playback.Evaluate(animationTimeSeconds);
                    foreach (var transformOverride in animFrame.Transforms)
                    {
                        transformOverrides[(transformOverride.SourceFileName, transformOverride.GameObjectPathId)] = transformOverride.WorldMatrix;
                    }
                    foreach (var (itemIndex, meshFrame) in animFrame.Meshes)
                    {
                        meshOverrides[itemIndex] = meshFrame;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
        }

        return (transformOverrides, meshOverrides);
    }

    private static void ClassifyBundleProbes(
        IReadOnlyList<SerializedFile> files,
        Scene3DPreviewSnapshot snapshot,
        bool hasEvaluatedAnimation,
        out List<VisualReferenceProbeKind> collected,
        out List<VisualReferenceProbeKind> uncollected)
    {
        collected = new List<VisualReferenceProbeKind>();
        uncollected = new List<VisualReferenceProbeKind>();

        bool bundleHasCanvas = false;
        bool bundleHasParticles = false;
        bool bundleHasTerrain = false;
        bool bundleHasSkinned = false;

        for (int f = 0; f < files.Count; f++)
        {
            var objects = files[f].SnapshotObjects();
            for (int i = 0; i < objects.Length; i++)
            {
                switch (objects[i].type)
                {
                    case ClassIDType.Canvas:
                        bundleHasCanvas = true;
                        break;
                    case ClassIDType.ParticleSystem:
                    case ClassIDType.ParticleSystemRenderer:
                        bundleHasParticles = true;
                        break;
                    case ClassIDType.Terrain:
                        bundleHasTerrain = true;
                        break;
                    case ClassIDType.SkinnedMeshRenderer:
                        bundleHasSkinned = true;
                        break;
                }
            }
        }

        bool snapshotHasTerrain = false;
        bool snapshotHasTransparent = false;
        bool snapshotHasCutout = false;
        bool snapshotHasEmissive = false;
        bool snapshotHasNormalMap = false;

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item == null || item.IsCollider)
            {
                continue;
            }
            if (!string.IsNullOrEmpty(item.TerrainDataId)) snapshotHasTerrain = true;
            if (item.AlphaMode == 2) snapshotHasTransparent = true;
            if (item.AlphaMode == 1 || item.PreserveAlpha) snapshotHasCutout = true;
            if (item.EmissionColor.LengthSquared() > 1e-6f || item.EmissionTextureIndex >= 0) snapshotHasEmissive = true;
            if (item.NormalTextureIndex >= 0) snapshotHasNormalMap = true;
        }

        if (snapshotHasNormalMap) collected.Add(VisualReferenceProbeKind.AsymmetricNormalMaps);
        if (snapshotHasEmissive) collected.Add(VisualReferenceProbeKind.HdrEmissiveMaterials);
        if (snapshotHasCutout) collected.Add(VisualReferenceProbeKind.Vegetation);
        if (snapshotHasTransparent) collected.Add(VisualReferenceProbeKind.OverlappingTransparencies);
        if (snapshotHasTerrain) collected.Add(VisualReferenceProbeKind.Terrain);
        else if (bundleHasTerrain) uncollected.Add(VisualReferenceProbeKind.Terrain);

        if (bundleHasParticles) uncollected.Add(VisualReferenceProbeKind.Particles);
        if (bundleHasCanvas) uncollected.Add(VisualReferenceProbeKind.WorldSpaceUi3D);
        if (hasEvaluatedAnimation) collected.Add(VisualReferenceProbeKind.AnimatedCharacters);
        else if (bundleHasSkinned) uncollected.Add(VisualReferenceProbeKind.AnimatedCharacters);
    }

    private static VisualCameraSettings ResolveDefaultCamera(Scene3DPreviewSnapshot snapshot)
    {
        var sceneCam = snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true, IsMain: true })
            ?? snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true });
        if (sceneCam != null)
        {
            var posLh = new Vector3(-sceneCam.PositionRH.X, sceneCam.PositionRH.Y, sceneCam.PositionRH.Z);
            var fwdLh = Vector3.Normalize(new Vector3(-sceneCam.ForwardRH.X, sceneCam.ForwardRH.Y, sceneCam.ForwardRH.Z));
            var upLh = Vector3.Normalize(new Vector3(-sceneCam.UpRH.X, sceneCam.UpRH.Y, sceneCam.UpRH.Z));
            return new VisualCameraSettings(
                Name: sceneCam.Name,
                Position: [posLh.X, posLh.Y, posLh.Z],
                RotationEuler: [0f, 0f, 0f],
                Forward: [fwdLh.X, fwdLh.Y, fwdLh.Z],
                Up: [upLh.X, upLh.Y, upLh.Z],
                FieldOfView: sceneCam.FieldOfView > 0f ? sceneCam.FieldOfView : 60f,
                Orthographic: sceneCam.OrthographicSize.HasValue,
                OrthographicSize: sceneCam.OrthographicSize ?? 5f,
                NearClip: sceneCam.NearClip > 0f ? sceneCam.NearClip : 0.1f,
                FarClip: sceneCam.FarClip > sceneCam.NearClip ? sceneCam.FarClip : 1000f,
                ClearFlags: snapshot.Environment?.SkyboxMaterial.IsValid == true ? "Skybox" : "SolidColor",
                BackgroundColor: [0.15f, 0.17f, 0.21f, 1f],
                AllowHdr: true,
                AllowMsaa: false);
        }

        var fMin = snapshot.FocusBoundsMin;
        var fMax = snapshot.FocusBoundsMax;
        if ((fMax - fMin).LengthSquared() < 1e-6f)
        {
            fMin = snapshot.BoundsMin;
            fMax = snapshot.BoundsMax;
        }
        var centerRh = (fMin + fMax) * 0.5f;
        var centerLh = new Vector3(-centerRh.X, centerRh.Y, centerRh.Z);
        float radius = MathF.Max(1f, (fMax - fMin).Length() * 0.5f);
        var eyeLh = centerLh + new Vector3(radius * 0.55f, radius * 0.35f, -radius * 1.9f);
        var dirLh = Vector3.Normalize(centerLh - eyeLh);

        return new VisualCameraSettings(
            Name: "AutoFramedCamera",
            Position: [eyeLh.X, eyeLh.Y, eyeLh.Z],
            RotationEuler: [0f, 0f, 0f],
            Forward: [dirLh.X, dirLh.Y, dirLh.Z],
            Up: [0f, 1f, 0f],
            FieldOfView: 50f,
            Orthographic: false,
            OrthographicSize: 5f,
            NearClip: MathF.Max(0.01f, radius * 0.005f),
            FarClip: MathF.Max(500f, radius * 40f),
            ClearFlags: snapshot.Environment?.SkyboxMaterial.IsValid == true ? "Skybox" : "SolidColor",
            BackgroundColor: [0.15f, 0.17f, 0.21f, 1f],
            AllowHdr: true,
            AllowMsaa: false);
    }

    private static (Material Material, Shader Shader) FindMaterialAndShader(
        AssetsManager manager,
        string? materialNameFilter)
    {
        Material? partialMatch = null;
        Shader? partialShader = null;
        bool hasFilter = !string.IsNullOrWhiteSpace(materialNameFilter);

        foreach (var handle in manager.ProjectIndex.GetHandles())
        {
            if (handle.Type != ClassIDType.Material)
            {
                continue;
            }

            if (manager.ResolveHandle(handle) is not Material mat || !mat.m_Shader.TryGet(out var shader) || shader == null)
            {
                continue;
            }

            if (!hasFilter)
            {
                return (mat, shader);
            }

            if (string.Equals(mat.m_Name, materialNameFilter, StringComparison.OrdinalIgnoreCase))
            {
                return (mat, shader);
            }

            if (partialMatch == null && mat.m_Name != null && mat.m_Name.Contains(materialNameFilter!, StringComparison.OrdinalIgnoreCase))
            {
                partialMatch = mat;
                partialShader = shader;
            }
        }

        var files = manager.assetsFileList;
        for (int f = 0; f < files.Count; f++)
        {
            var objects = files[f].SnapshotObjects();
            for (int i = 0; i < objects.Length; i++)
            {
                if (objects[i] is not Material mat || !mat.m_Shader.TryGet(out var shader) || shader == null)
                {
                    continue;
                }

                if (!hasFilter)
                {
                    return (mat, shader);
                }

                if (string.Equals(mat.m_Name, materialNameFilter, StringComparison.OrdinalIgnoreCase))
                {
                    return (mat, shader);
                }

                if (partialMatch == null && mat.m_Name != null && mat.m_Name.Contains(materialNameFilter!, StringComparison.OrdinalIgnoreCase))
                {
                    partialMatch = mat;
                    partialShader = shader;
                }
            }
        }

        if (partialMatch != null && partialShader != null)
        {
            return (partialMatch, partialShader);
        }

        throw new FileNotFoundException(
            hasFilter
                ? $"No material matching '{materialNameFilter}' with a resolvable shader was found."
                : "No material with a resolvable shader was found in the provided input.");
    }

    private static AssetStudio.Object? FindObjectByHandle(IReadOnlyList<SerializedFile> files, AssetHandle handle)
    {
        for (int f = 0; f < files.Count; f++)
        {
            var sf = files[f];
            if (string.Equals(sf.fileName, handle.SerializedFileName, StringComparison.OrdinalIgnoreCase)
                && sf.TryGetObject(handle.PathID, out var obj))
            {
                return obj;
            }
        }
        return null;
    }

    private static Dictionary<string, string> BuildDiskPathLookup(IReadOnlyList<SerializedFile> files)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.IsNullOrWhiteSpace(sf.fileName) && !string.IsNullOrWhiteSpace(sf.originalPath))
            {
                map.TryAdd(sf.fileName, sf.originalPath);
                map.TryAdd(Path.GetFileName(sf.originalPath), sf.originalPath);
            }
        }
        return map;
    }

    private static string ResolveDeviceDisplayName(IShaderPreviewDevice device) =>
        device switch
        {
            VulkanPreviewDevice vk when !string.IsNullOrWhiteSpace(vk.AdapterName) => $"{vk.BackendName} - {vk.AdapterName}",
            OpenGlPreviewDevice gl when !string.IsNullOrWhiteSpace(gl.ContextCapabilities.Renderer) => $"{gl.BackendName} - {gl.ContextCapabilities.Renderer}",
            _ => device.BackendName
        };

    private static bool IsHdrpPipeline(Scene3DEnvironmentInfo? environment) =>
        environment?.HdrpSettings != null
        || string.Equals(environment?.ActiveRenderPipeline, "HDRP", StringComparison.OrdinalIgnoreCase)
        || (environment?.ActiveRenderPipeline?.Contains("HighDefinition", StringComparison.OrdinalIgnoreCase) == true);

    private static int ResolveShadowCascades(Scene3DEnvironmentInfo? environment)
    {
        if (IsHdrpPipeline(environment) && environment?.HdrpVolumes != null)
        {
            foreach (var vol in environment.HdrpVolumes.Volumes)
            {
                if (vol.ShadowSettings?.CascadeShadowSplitCount is { } count and > 0)
                {
                    return count;
                }
            }
        }
        return 1;
    }

    private static string ResolveTonemappingMode(Scene3DEnvironmentInfo? environment, Vector3 eyeUnity)
    {
        if (environment?.CameraVolumes != null)
        {
            var evaluated = environment.EvaluateCameraColor(eyeUnity);
            if (evaluated.HasValue)
            {
                return evaluated.Value.Tonemapping.ToString();
            }
        }
        if (environment?.HdrpVolumes != null)
        {
            foreach (var vol in environment.HdrpVolumes.Volumes)
            {
                if (vol.Tonemapping?.Mode is { } mode)
                {
                    return mode.ToString();
                }
            }
        }
        return "ACES";
    }

    private static VisualRenderTargetFormat BuildRenderTargetFormat(bool captureHdrPixels) =>
        new(
            ColorFormat: captureHdrPixels ? "Rgba16Float+Rgba8Unorm" : "Rgba8Unorm",
            DepthFormat: "Depth32Float",
            OutputEncoding: "sRGB");

    private static void SaveCaptureArtifactIfRequested(VisualImageBuffer image, string? outputDir)
    {
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
            VisualPngCodec.SaveRgba8(Path.Combine(outputDir, "actual.png"), image);
        }
    }

    private static void ValidateDimensions(int width, int height)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        }
    }

    private static Vector3 ToVector3OrDefault(float[]? values, Vector3 fallback) =>
        values is { Length: >= 3 } && float.IsFinite(values[0]) && float.IsFinite(values[1]) && float.IsFinite(values[2])
            ? new Vector3(values[0], values[1], values[2])
            : fallback;

    private static Quaternion UnityEulerDegreesToQuaternion(Vector3 eulerDegrees)
    {
        const float degToRad = MathF.PI / 180f;
        var qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, eulerDegrees.X * degToRad);
        var qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, eulerDegrees.Y * degToRad);
        var qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, eulerDegrees.Z * degToRad);
        // Unity applies Euler rotations in Z, then X, then Y order.
        return Quaternion.Normalize(qy * qx * qz);
    }
}
}
