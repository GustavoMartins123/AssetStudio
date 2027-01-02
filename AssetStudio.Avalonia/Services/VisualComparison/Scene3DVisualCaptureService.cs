#nullable enable
using System;
using System.Buffers;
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
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Shaders.Rules;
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
    string? OutputArtifactsDirectory = null,
    Scene3DDiagnosticBufferMode DiagnosticMode = Scene3DDiagnosticBufferMode.None,
    bool CaptureIdBuffers = false,
    bool CaptureDrawAttributions = false,
    VisualCameraSettings? PreviousCamera = null,
    bool CaptureDepthBuffer = false,
    bool CapturePrePostProcessingHdr = false,
    string? ColorSpaceOverride = null)
{
    public PostFxIsolationMask? PostFxIsolationMask { get; init; }
    public bool SkipPostProcessing { get; init; }
    public bool CapturePreTonemapHdr { get; init; }
    public Scene3DColorVolume? AdvancedPostFxOverride { get; init; }
    internal EvaluatedAdvancedPostFxState? EvaluatedAdvancedPostFxOverride { get; init; }
}

public sealed record VisualCaptureResult(
    VisualImageBuffer Image,
    VisualCaptureConditions Conditions,
    RendererPipelineTraceReport PipelineTrace,
    int RenderedDrawCount,
    int RealShaderDrawCount,
    int FallbackPbrDrawCount,
    double RenderDurationMs,
    Scene3DDiagnosticBufferMode ActiveDiagnosticMode = Scene3DDiagnosticBufferMode.None,
    float[]? DepthBuffer = null,
    int[]? ObjectIdBuffer = null,
    int[]? MaterialIdBuffer = null,
    Half[]? PrePostProcessingHdrRgba = null,
    IReadOnlyDictionary<int, Scene3DDrawAttribution>? DrawAttributionsByItemIndex = null,
    IReadOnlyDictionary<int, Scene3DDrawAttribution>? DrawAttributionsByMaterialKey = null,
    VisualHdrBuffer? PreTonemapHdr = null);

public sealed class Scene3DVisualCaptureService
{
    public static bool IsBackendAvailable(ShaderPreviewBackendKind backend, bool forceSoftware = false)
    {
        try
        {
            switch (backend)
            {
                case ShaderPreviewBackendKind.Direct3D12:
                    if (!OperatingSystem.IsWindows()) return false;
                    using (var device = new D3D12PreviewDevice(forceSoftware: forceSoftware))
                        return device.IsSoftware == forceSoftware;

                case ShaderPreviewBackendKind.Direct3D11:
                    return OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost(forceSoftware);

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
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException or DllNotFoundException or BadImageFormatException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    internal static IShaderPreviewDevice CreateHeadlessDevice(ShaderPreviewBackendKind backend, bool forceSoftware = false) =>
        backend switch
        {
            ShaderPreviewBackendKind.Direct3D11 => OperatingSystem.IsWindows()
                ? new D3D11PreviewDevice(null, singleThreaded: false, forceSoftware: forceSoftware)
                : throw new PlatformNotSupportedException("Direct3D 11 headless capture requires Windows."),
            ShaderPreviewBackendKind.Direct3D12 => new D3D12PreviewDevice(forceSoftware: forceSoftware),
            ShaderPreviewBackendKind.Vulkan => new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: forceSoftware)),
            ShaderPreviewBackendKind.OpenGL => new OpenGlPreviewDevice(forceSoftware: forceSoftware),
            _ => throw new PlatformNotSupportedException($"Headless visual capture backend '{backend}' is not supported.")
        };

    public static (Matrix4x4 ViewRightHanded, Matrix4x4 OpenGlProjection, Vector3 EyeRightHanded) BuildSceneRendererCamera(
        VisualCameraSettings unityCamera,
        int width,
        int height)
    {
        var sceneCam = ToSceneCameraInfo(unityCamera, width, height);
        return (sceneCam.View, sceneCam.Projection(width, height), sceneCam.PositionRH);
    }

    internal static Scene3DCameraInfo ResolveCaptureCamera(VisualCameraSettings settings, int width, int height,
        IReadOnlyList<Scene3DCameraInfo>? cameras)
    {
        var view = ToSceneCameraInfo(settings, width, height);
        Scene3DCameraInfo? camera = null;
        foreach (var candidate in cameras ?? Array.Empty<Scene3DCameraInfo>())
        {
            if (string.IsNullOrEmpty(settings.Name) || !string.Equals(candidate.Name, settings.Name, StringComparison.Ordinal)) continue;
            if (camera != null)
                throw new InvalidDataException($"The capture camera name '{settings.Name}' is ambiguous.");
            camera = candidate;
        }
        if (camera == null && settings.GetUrpVolumeContext().HasValue)
            throw new InvalidDataException($"The URP capture camera '{settings.Name}' was not found in the bundle.");
        return ReframeCamera(camera, view, settings);
    }

    private static Scene3DCameraInfo ReframeCamera(Scene3DCameraInfo? camera, Scene3DCameraInfo view, VisualCameraSettings settings)
    {
        if (camera == null) return view;
        // Capture settings describe projection only. Keep the scene lens's ISO, shutter
        // and aperture for physical exposure, depth of field and motion blur.
        var lens = camera.Lens;
        if (view.Lens is { } projection)
        {
            lens = lens == null ? projection : lens with
            {
                FocalLength = projection.FocalLength,
                SensorSize = projection.SensorSize,
                Shift = projection.Shift,
                GateFit = projection.GateFit
            };
        }
        // The requested framing can move independently of the camera's serialized volume trigger and renderer.
        return camera with
        {
            PositionRH = view.PositionRH,
            ForwardRH = view.ForwardRH,
            UpRH = view.UpRH,
            NearClip = view.NearClip,
            FarClip = view.FarClip,
            FieldOfView = view.FieldOfView,
            OrthographicSize = view.OrthographicSize,
            Lens = lens,
            CullingMask = settings.CullingMask ?? camera.CullingMask,
            AllowHdr = view.AllowHdr,
            AllowMsaa = view.AllowMsaa,
            ClearFlags = view.ClearFlags,
            BackgroundColor = view.BackgroundColor,
            ViewportRect = view.ViewportRect
        };
    }

    private static Scene3DCameraInfo ToSceneCameraInfo(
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
        // matching Scene3DCameraInfo and ShaderPreviewRenderer.ConvertSceneCamera.
        var eyeRh = new Vector3(-posLh.X, posLh.Y, posLh.Z);
        var forwardRh = Vector3.Normalize(new Vector3(-forwardLh.X, forwardLh.Y, forwardLh.Z));
        var upRh = Vector3.Normalize(new Vector3(-upLh.X, upLh.Y, upLh.Z));

        float near = float.IsFinite(unityCamera.NearClip) && unityCamera.NearClip > 0f ? unityCamera.NearClip : 0.1f;
        float far = float.IsFinite(unityCamera.FarClip) && unityCamera.FarClip > near ? unityCamera.FarClip : near + 1000f;
        float fov = float.IsFinite(unityCamera.FieldOfView) && unityCamera.FieldOfView > 0.01f && unityCamera.FieldOfView < 179.99f
            ? unityCamera.FieldOfView
            : 60f;
        float? orthoSize = unityCamera.Orthographic
            ? (float.IsFinite(unityCamera.OrthographicSize) && unityCamera.OrthographicSize > 0f ? unityCamera.OrthographicSize : 5f)
            : null;
        var viewportRect = ToVector4OrDefault(unityCamera.ViewportRect, new Vector4(0f, 0f, 1f, 1f));
        var backgroundColor = ToColorVector4OrDefault(unityCamera.BackgroundColor, new Vector4(0.19215687f, 0.3019608f, 0.4745098f, 0f));
        var shift = ToVector2OrDefault(unityCamera.LensShift, Vector2.Zero);

        Scene3DPhysicalLens? lens = null;
        bool hasSensor = unityCamera.SensorSize is { Length: >= 2 } sArr
            && float.IsFinite(sArr[0]) && sArr[0] > 1e-6f
            && float.IsFinite(sArr[1]) && sArr[1] > 1e-6f;
        bool hasFocal = unityCamera.FocalLength is { } fl && float.IsFinite(fl) && fl > 1e-6f;
        bool hasShift = MathF.Abs(shift.X) > 1e-7f || MathF.Abs(shift.Y) > 1e-7f;

        if ((unityCamera.IsPhysicalCamera || (hasSensor && hasFocal)) && hasSensor && hasFocal)
        {
            lens = new Scene3DPhysicalLens(
                unityCamera.FocalLength!.Value,
                new Vector2(unityCamera.SensorSize![0], unityCamera.SensorSize[1]),
                shift,
                unityCamera.GateFitMode ?? 1);
        }
        else if (hasShift && !unityCamera.Orthographic)
        {
            float effAspect = ComputeEffectiveAspect(viewportRect, width, height);
            float halfTanY = MathF.Tan(fov * (MathF.PI / 360f));
            float sensorY = 24f;
            float sensorX = sensorY * effAspect;
            float focal = sensorY / (2f * MathF.Max(1e-6f, halfTanY));
            lens = new Scene3DPhysicalLens(focal, new Vector2(sensorX, sensorY), shift, unityCamera.GateFitMode ?? 1);
        }

        return new Scene3DCameraInfo(
            Source: Scene3DAssetRef.Empty,
            Name: unityCamera.Name ?? string.Empty,
            PositionRH: eyeRh,
            ForwardRH: forwardRh,
            UpRH: upRh,
            NearClip: near,
            FarClip: far,
            FieldOfView: fov,
            OrthographicSize: orthoSize,
            CullingMask: unityCamera.CullingMask ?? uint.MaxValue,
            IsActive: true,
            IsMain: true,
            IsOverlay: false,
            Lens: lens,
            Grading: null)
        {
            AllowHdr = unityCamera.AllowHdr,
            AllowMsaa = unityCamera.AllowMsaa,
            ClearFlags = MapClearFlagsFromString(unityCamera.ClearFlags),
            BackgroundColor = backgroundColor,
            ViewportRect = viewportRect
        };
    }

    private static float ComputeEffectiveAspect(Vector4 viewportRect, int width, int height)
    {
        float rx = float.IsFinite(viewportRect.X) ? viewportRect.X : 0f;
        float ry = float.IsFinite(viewportRect.Y) ? viewportRect.Y : 0f;
        float rw = float.IsFinite(viewportRect.Z) ? viewportRect.Z : 1f;
        float rh = float.IsFinite(viewportRect.W) ? viewportRect.W : 1f;
        if (rw > 0f && rh > 0f)
        {
            float cw = Math.Clamp(rx + rw, 0f, 1f) - Math.Clamp(rx, 0f, 1f);
            float ch = Math.Clamp(ry + rh, 0f, 1f) - Math.Clamp(ry, 0f, 1f);
            if (cw > 1e-6f && ch > 1e-6f)
            {
                return MathF.Max(1e-4f, width * cw) / MathF.Max(1e-4f, height * ch);
            }
        }
        return (float)width / height;
    }

    private static string MapClearFlagsToString(uint clearFlags) => clearFlags switch
    {
        Scene3DCameraInfo.ClearFlagsSkybox => "Skybox",
        Scene3DCameraInfo.ClearFlagsSolidColor => "SolidColor",
        Scene3DCameraInfo.ClearFlagsDepth => "Depth",
        Scene3DCameraInfo.ClearFlagsNothing => "Nothing",
        _ => "Skybox"
    };

    private static bool? ParseColorSpaceOverride(string? colorSpace) => colorSpace?.Trim().ToLowerInvariant() switch
    {
        "linear" => true,
        "gamma" => false,
        _ => null
    };

    private static uint MapClearFlagsFromString(string? clearFlags) => clearFlags?.Trim().ToLowerInvariant() switch
    {
        "skybox" => Scene3DCameraInfo.ClearFlagsSkybox,
        "solidcolor" or "color" => Scene3DCameraInfo.ClearFlagsSolidColor,
        "depth" or "depthonly" => Scene3DCameraInfo.ClearFlagsDepth,
        "nothing" or "dontclear" => Scene3DCameraInfo.ClearFlagsNothing,
        _ => Scene3DCameraInfo.ClearFlagsSkybox
    };

    private static Scene3DCameraInfo? FindActiveSceneCamera(Scene3DPreviewSnapshot snapshot) =>
        snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true, IsMain: true, IsOverlay: false })
        ?? snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true, IsOverlay: false })
        ?? snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true });

    private static IReadOnlyList<Scene3DCameraInfo> ResolveOverlayStackCameras(
        Scene3DCameraInfo baseCamera,
        Scene3DCameraInfo[]? allCameras)
    {
        if (baseCamera.IsOverlay
            || baseCamera.OverlayStackCameras is not { Count: > 0 } overlayRefs
            || allCameras is not { Length: > 0 })
        {
            return Array.Empty<Scene3DCameraInfo>();
        }

        var resolved = new List<Scene3DCameraInfo>(overlayRefs.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (baseCamera.Source.IsValid)
        {
            seen.Add(baseCamera.Source.EffectiveUniqueId);
        }

        for (int i = 0; i < overlayRefs.Count; i++)
        {
            var overlayRef = overlayRefs[i];
            if (!overlayRef.IsValid)
            {
                continue;
            }

            string refUid = overlayRef.EffectiveUniqueId;
            if (!seen.Add(refUid))
            {
                continue;
            }

            Scene3DCameraInfo? match = null;
            for (int c = 0; c < allCameras.Length; c++)
            {
                var candidate = allCameras[c];
                if (candidate == null || !candidate.IsActive || !candidate.IsOverlay)
                {
                    continue;
                }

                bool matches = (!string.IsNullOrWhiteSpace(overlayRef.AssetUniqueId)
                        && !string.IsNullOrWhiteSpace(candidate.Source.AssetUniqueId)
                        && string.Equals(overlayRef.AssetUniqueId, candidate.Source.AssetUniqueId, StringComparison.OrdinalIgnoreCase))
                    || (candidate.Source.PathId == overlayRef.PathId
                        && string.Equals(candidate.Source.SourceFileName, overlayRef.SourceFileName, StringComparison.OrdinalIgnoreCase));
                if (matches)
                {
                    match = candidate;
                    break;
                }
            }

            if (match != null)
            {
                resolved.Add(match);
            }
        }

        return resolved.Count > 0 ? resolved : Array.Empty<Scene3DCameraInfo>();
    }

    private static VisualCameraSettings BuildVisualCameraSettingsFromSceneCamera(Scene3DCameraInfo sceneCam)
    {
        var posLh = new Vector3(-sceneCam.PositionRH.X, sceneCam.PositionRH.Y, sceneCam.PositionRH.Z);
        var fwdLh = Vector3.Normalize(new Vector3(-sceneCam.ForwardRH.X, sceneCam.ForwardRH.Y, sceneCam.ForwardRH.Z));
        var upLh = Vector3.Normalize(new Vector3(-sceneCam.UpRH.X, sceneCam.UpRH.Y, sceneCam.UpRH.Z));
        var lens = sceneCam.Lens;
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
            ClearFlags: MapClearFlagsToString(sceneCam.ClearFlags),
            BackgroundColor:
            [
                float.IsFinite(sceneCam.BackgroundColor.X) ? sceneCam.BackgroundColor.X : 0f,
                float.IsFinite(sceneCam.BackgroundColor.Y) ? sceneCam.BackgroundColor.Y : 0f,
                float.IsFinite(sceneCam.BackgroundColor.Z) ? sceneCam.BackgroundColor.Z : 0f,
                float.IsFinite(sceneCam.BackgroundColor.W) ? sceneCam.BackgroundColor.W : 1f
            ],
            AllowHdr: sceneCam.AllowHdr ?? true,
            AllowMsaa: sceneCam.AllowMsaa ?? false,
            LensShift: lens != null ? [lens.Shift.X, lens.Shift.Y] : null,
            IsPhysicalCamera: lens != null,
            SensorSize: lens != null ? [lens.SensorSize.X, lens.SensorSize.Y] : null,
            FocalLength: lens?.FocalLength,
            GateFitMode: lens?.GateFit,
            ViewportRect: [sceneCam.ViewportRect.X, sceneCam.ViewportRect.Y, sceneCam.ViewportRect.Z, sceneCam.ViewportRect.W],
            CullingMask: sceneCam.CullingMask);
    }

    private static Vector2 ToVector2OrDefault(float[]? values, Vector2 fallback)
    {
        if (values is { Length: >= 2 }
            && float.IsFinite(values[0])
            && float.IsFinite(values[1]))
        {
            return new Vector2(values[0], values[1]);
        }
        return fallback;
    }

    private static Vector4 ToVector4OrDefault(float[]? values, Vector4 fallback)
    {
        if (values is { Length: >= 4 }
            && float.IsFinite(values[0])
            && float.IsFinite(values[1])
            && float.IsFinite(values[2])
            && float.IsFinite(values[3]))
        {
            return new Vector4(values[0], values[1], values[2], values[3]);
        }
        return fallback;
    }

    private static Vector4 ToColorVector4OrDefault(float[]? values, Vector4 fallback)
    {
        if (values is { Length: >= 4 })
        {
            return new Vector4(
                float.IsFinite(values[0]) ? values[0] : fallback.X,
                float.IsFinite(values[1]) ? values[1] : fallback.Y,
                float.IsFinite(values[2]) ? values[2] : fallback.Z,
                float.IsFinite(values[3]) ? values[3] : 1f);
        }
        if (values is { Length: >= 3 })
        {
            return new Vector4(
                float.IsFinite(values[0]) ? values[0] : fallback.X,
                float.IsFinite(values[1]) ? values[1] : fallback.Y,
                float.IsFinite(values[2]) ? values[2] : fallback.Z,
                1f);
        }
        return fallback;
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

        using var manager = new AssetsManager { LazyLoading = false, InstanceLogger = new DummyLogger() };
        if (Directory.Exists(bundleOrFolderPath))
        {
            manager.LoadFolder(bundleOrFolderPath, cancellationToken);
        }
        else
        {
            manager.LoadFiles([bundleOrFolderPath], cancellationToken);
        }

        string title = Path.GetFileName(bundleOrFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var context = request.Camera?.GetUrpVolumeContext();
        var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(manager.assetsFileList, title, context);
        if (context.HasValue && snapshot.Environment?.CameraVolumes == null)
            throw new InvalidDataException(snapshot.Environment?.OriginalShaderError ?? "The bundle has no matching URP camera volume stack.");
        return CaptureLoadedSnapshot(manager, snapshot, request, cancellationToken: cancellationToken);
    }

    public VisualCaptureResult CaptureLoadedSnapshot(
        AssetsManager manager,
        Scene3DPreviewSnapshot snapshot,
        VisualCaptureRequest request,
        Func<string, string?>? resolveDiskPath = null,
        IReadOnlySet<int>? itemIndexFilter = null,
        bool includeInactive = false,
        bool useRealShaders = true,
        bool? useSceneLightsOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(request);
        ValidateDimensions(request.Width, request.Height);
        cancellationToken.ThrowIfCancellationRequested();

        var defaultSceneCamera = FindActiveSceneCamera(snapshot);
        bool hasExplicitOrSceneCamera = request.Camera != null || defaultSceneCamera != null;
        var cameraSettings = request.Camera ?? (defaultSceneCamera != null
            ? BuildVisualCameraSettingsFromSceneCamera(defaultSceneCamera)
            : ResolveDefaultCamera(snapshot));
        var activeCamera = request.Camera != null
            ? ResolveCaptureCamera(request.Camera, request.Width, request.Height, snapshot.Environment?.Cameras)
            : (defaultSceneCamera ?? ToSceneCameraInfo(cameraSettings, request.Width, request.Height));
        var viewRh = activeCamera.View;
        var projGl = activeCamera.Projection(request.Width, request.Height);
        var eyeRh = activeCamera.PositionRH;
        var (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        bool useSceneLights = useSceneLightsOverride ?? (snapshot.SceneLights.Count > 0);
        var environment = ApplyCaptureVolume(snapshot.Environment, request);
        activeCamera = ApplyCaptureGrading(activeCamera, environment, request);
        var effectiveLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            snapshot.SceneLights,
            useSceneLights: useSceneLights,
            environment,
            eyeRh) with
        {
            Camera = activeCamera
        };

        var diskPathsByName = resolveDiskPath == null ? BuildDiskPathLookup(manager.assetsFileList) : null;
        using var session = new Scene3DShaderAssetSession(
            manager,
            resolveDiskPath ?? (fileName => diskPathsByName!.TryGetValue(fileName, out var diskPath) ? diskPath : null));
        using var device = CreateHeadlessDevice(request.Backend, request.ForceSoftware);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        var cache = ShaderPreviewSceneCache.Shared;
        var variants = new SceneMaterialVariants();
        bool? projectLinearColorSpace = ParseColorSpaceOverride(request.ColorSpaceOverride)
            ?? TryResolveProjectLinearColorSpace(manager.assetsFileList, environment);
        bool effectiveLinearColorSpace = projectLinearColorSpace
            ?? Scene3DEnvironmentCoordinator.ResolveEffectiveLinearColorSpace(environment);

        var loadedProbeBounds = new List<Scene3DReflectionProbeBounds>();
        bool hasEnvironmentReflections = UploadSceneEnvironment(
            renderer, session, snapshot, environment, cache, variants, effectiveLinearColorSpace, loadedProbeBounds, cancellationToken);

        var (animTransforms, animMeshes) = EvaluateSceneAnimations(manager.assetsFileList, snapshot, request.AnimationTimeSeconds);

        var (variantFogMode, variantEnableShadows, variantEnableAdditionalLights, _) =
            SceneMaterialVariants.ResolveVariantKeyOptions(snapshot, backendKind: device.BackendKind);
        var declaredLightmaps = snapshot.Lightmaps
            .Where(static lm => lm != null && lm.Index >= 0)
            .GroupBy(static lm => lm.Index)
            .ToDictionary(static g => g.Key, static g => g.First());
        var declaredLightmapsFrozen = declaredLightmaps.ToFrozenDictionary();

        bool captureAttributions = request.CaptureDrawAttributions || request.CaptureIdBuffers;
        var uploadedMeshKeys = new Dictionary<int, int>();
        var preparedRealMaterials = new Dictionary<int, bool>();
        var realMaterialFailureReasons = new Dictionary<int, string>();
        var realMaterialIncompatibilities = captureAttributions ? new Dictionary<int, IReadOnlyList<ShaderVariantIncompatibility>>() : null;
        var sceneIncompatibilities = new List<ShaderVariantIncompatibility>();
        var realMaterialAttributions = captureAttributions ? new Dictionary<int, RealMaterialAttributionInfo>() : null;
        var fallbackTextureMeta = new Dictionary<int, Scene3DFallbackTextureMetadata>();
        var fallbackTextureSamplers = new Dictionary<int, MaterialSamplerSettings>();
        var fallbackNormalDescriptors = new Dictionary<int, NormalMapDescriptor>();
        var uploadedFallbackTextures = new HashSet<(int TextureIndex, bool Srgb)>();
        var uploadedFallbackFormats = new Dictionary<(int TextureIndex, bool Srgb), PreviewTextureFormat>();
        var preparedFallbackMaterials = new HashSet<int>();
        var fallbackAttributionData = captureAttributions ? new Dictionary<int, FallbackPbrMaterialData>() : null;
        var serializedFilesByName = BuildSerializedFileLookup(manager.assetsFileList);
        var materialObjectCache = captureAttributions ? new Dictionary<(string FileName, long PathId), Material?>() : null;
        var drawAttributionsByItemIndex = captureAttributions ? new Dictionary<int, Scene3DDrawAttribution>() : null;
        var drawAttributionsByMaterialKey = captureAttributions ? new Dictionary<int, Scene3DDrawAttribution>() : null;
        var draws = new List<Scene3DShaderDraw>(snapshot.Items.Count);
        string defaultPipelineLabel = ResolveEnvironmentPipelineLabel(environment);
        var drawClassificationByItemIndex = new Dictionary<int, (bool UsedRealShader, ShaderExecutionMode? ExecutionMode)>();
        int hdrpPreparedCount = 0;
        int urpPreparedCount = 0;
        int lwrpPreparedCount = 0;
        bool hasTerrain = false;
        bool hasParticles = false;
        bool hasWorldSpaceUi = false;
        var overlayCameras = request.Camera == null || activeCamera.Source.IsValid
            ? ResolveOverlayStackCameras(activeCamera, environment?.Cameras)
            : Array.Empty<Scene3DCameraInfo>();

        void BuildDrawsForCamera(Scene3DCameraInfo targetCamera, Vector3 targetEyeUnity, List<Scene3DShaderDraw> targetDraws)
        {
            uint cullingMask = targetCamera.CullingMask;
            var forwardUnity = Vector3.Normalize(new Vector3(-targetCamera.ForwardRH.X, targetCamera.ForwardRH.Y, targetCamera.ForwardRH.Z));
            var pipelineOptions = SceneMaterialVariants.ResolveEffectivePipelineOptions(snapshot, targetCamera);

            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = snapshot.Items[i];
                if (item == null || item.IsCollider || (!includeInactive && !item.IsActive))
                {
                    continue;
                }
                if (itemIndexFilter != null && !itemIndexFilter.Contains(item.Index))
                {
                    continue;
                }
                if (item.Layer is >= 0 and < 32 && (cullingMask & (1u << item.Layer)) == 0)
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
                float viewDepth = Vector3.Dot(worldCenterUnity - targetEyeUnity, forwardUnity);

                bool usedRealShader = false;
                int materialKey = 0;
                bool isLightmapped = false;
                bool hasDirLm = false;
                bool hasShadowMask = false;
                bool hasRealKey = false;
                int candidateRealMatKey = 0;
                bool enableCamShadows = request.EnableShadows && targetCamera.RenderShadows && variantEnableShadows;
                if (useRealShaders && !SceneMaterialVariants.IsSpriteFallbackRenderItem(item) && (item.MaterialPathId != 0 || item.GameObjectPathId != 0))
                {
                    if (variants.TryGetRealMaterialKey(
                        item,
                        declaredLightmapsFrozen,
                        uses2DRenderer: false,
                        variantFogMode,
                        enableCamShadows,
                        variantEnableAdditionalLights,
                        device.BackendKind,
                        pipelineOptions,
                        out int realMatKey,
                        out isLightmapped,
                        out hasDirLm,
                        out hasShadowMask))
                    {
                        hasRealKey = true;
                        candidateRealMatKey = realMatKey;
                        if (!preparedRealMaterials.TryGetValue(realMatKey, out bool ready))
                        {
                            var basePrepOpts = new Scene3DShaderPrepareOptions(
                                EnableShadows: enableCamShadows,
                                EnableAdditionalLights: variantEnableAdditionalLights,
                                EnableLightmap: isLightmapped,
                                EnableDirLightmap: hasDirLm,
                                EnableShadowmask: hasShadowMask,
                                FogMode: variantFogMode)
                            {
                                ProjectLinearColorSpace = projectLinearColorSpace
                            };
                            var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(basePrepOpts, environment, targetCamera) ?? basePrepOpts;
                            try
                            {
                                var prepared = session.TryPrepareMaterial(snapshot, item, cache, cancellationToken, prepOpts);
                                if (prepared == null)
                                {
                                    string nullReason = $"Material '{item.MaterialName}' (shader '{item.ShaderName}') returned no prepared shader scene.";
                                    realMaterialFailureReasons[realMatKey] = nullReason;
                                    var incomp = new ShaderVariantIncompatibility(
                                        ShaderResourceIncompatibilityKind.MissingShaderVariant,
                                        item.ShaderName ?? item.MaterialName,
                                        Stage: "MaterialPreparation",
                                        Detail: nullReason);
                                    sceneIncompatibilities.Add(incomp);
                                    if (realMaterialIncompatibilities != null) realMaterialIncompatibilities[realMatKey] = [incomp];
                                    Logger.Warning(nullReason);
                                }
                                else if (!ShaderPreviewRenderer.SupportsSceneRendering(prepared.Scene, out string unsupportedReason))
                                {
                                    string reason = $"Shader '{prepared.Scene.ShaderName}' on '{item.MaterialName}' is incompatible with scene rendering: {unsupportedReason}";
                                    realMaterialFailureReasons[realMatKey] = reason;
                                    var incomp = new ShaderVariantIncompatibility(
                                        ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                                        prepared.Scene.ShaderName,
                                        Stage: "SceneRendering",
                                        Detail: unsupportedReason);
                                    sceneIncompatibilities.Add(incomp);
                                    if (realMaterialIncompatibilities != null) realMaterialIncompatibilities[realMatKey] = [incomp];
                                    Logger.Warning(reason);
                                }
                                else
                                {
                                    renderer.AddMaterial(realMatKey, prepared.Scene);
                                    if (prepared.Scene.PipelineKind == RenderPipelineKind.Hdrp)
                                    {
                                        hdrpPreparedCount++;
                                    }
                                    else if (prepared.Scene.PipelineKind == RenderPipelineKind.Urp)
                                    {
                                        if (LwrpPipelineRules.IsLwrpShaderName(prepared.Scene.ShaderName))
                                        {
                                            lwrpPreparedCount++;
                                        }
                                        else
                                        {
                                            urpPreparedCount++;
                                        }
                                    }
                                    if (realMaterialAttributions != null)
                                    {
                                        realMaterialAttributions[realMatKey] = ExtractRealMaterialAttributionInfo(prepared.Scene, device.BackendKind);
                                    }
                                    ready = true;
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                string failReason = $"Shader preparation failed for '{item.MaterialName}' (shader '{item.ShaderName}'): {ex.GetType().Name}: {ex.Message}";
                                realMaterialFailureReasons[realMatKey] = failReason;
                                var incomp = new ShaderVariantIncompatibility(
                                    ShaderResourceIncompatibilityKind.ValidationFailed,
                                    item.ShaderName ?? item.MaterialName,
                                    Stage: "MaterialPreparation",
                                    Detail: $"{ex.GetType().Name}: {ex.Message}");
                                sceneIncompatibilities.Add(incomp);
                                if (realMaterialIncompatibilities != null) realMaterialIncompatibilities[realMatKey] = [incomp];
                                Logger.Warning(failReason);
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
                        EnsureFallbackTexturesUploaded(
                            renderer, session, snapshot, serializedFilesByName, item, cache,
                            uploadedFallbackTextures, uploadedFallbackFormats, fallbackTextureMeta, fallbackTextureSamplers, fallbackNormalDescriptors,
                            cancellationToken);
                        var fallbackData = ScenePbrMaterials.BuildFallbackPbrMaterialData(item, liveOverride: null, fallbackTextureMeta, sessionTextureOverrides: null);
                        if (fallbackData.HdrpLit != null && fallbackData.HdrpMaps.Any(static m => m.Texture == null && m.TextureIndex < 0))
                        {
                            fallbackData = fallbackData with { HdrpLit = null, HdrpMaps = [] };
                        }
                        fallbackData = EnrichFallbackMaterialData(fallbackData, item, fallbackTextureSamplers, fallbackNormalDescriptors);
                        renderer.SetFallbackMaterial(materialKey, fallbackData);
                        if (fallbackAttributionData != null)
                        {
                            fallbackAttributionData[materialKey] = fallbackData;
                        }
                    }
                }

                var probeAnchor = item.HasProbeAnchor
                    ? new Vector3(-item.ProbeAnchorWorldPos.X, item.ProbeAnchorWorldPos.Y, item.ProbeAnchorWorldPos.Z)
                    : worldCenterUnity;
                var probeSel = item.ReflectionProbeUsage != 0 && loadedProbeBounds.Count > 0
                    ? SceneReflectionProbes.SelectDualReflectionProbes(probeAnchor, loadedProbeBounds, useProbeRotation: !usedRealShader || renderer.UsesProbeRotation(materialKey))
                    : new Scene3DDualReflectionProbeSelection(-1, -1, 1f);

                int lightmapIndex = declaredLightmaps.ContainsKey(item.LightmapIndex) ? item.LightmapIndex : -1;
                targetDraws.Add(new Scene3DShaderDraw(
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
                    UseHdrpProbeVolumes: !usedRealShader && IsHdrpPipeline(environment),
                    Layer: item.Layer,
                    StaticShadowCaster: item.StaticShadowCaster,
                    HasProbeAnchor: item.HasProbeAnchor,
                    ProbeAnchorWorldUnity: probeAnchor,
                    LightProbeVolumeOverridePathId: item.LightProbeVolumeOverride.PathId,
                    LightProbeUsage: item.LightProbeUsage,
                    DynamicLightmapIndex: item.DynamicLightmapIndex,
                    DynamicLightmapScaleOffset: item.DynamicLightmapScaleOffset)
                {
                    ReflectionProbeUsage = item.ReflectionProbeUsage,
                    LightProbeVolumeOverrideSourceFileName = item.LightProbeVolumeOverride.SourceFileName
                });

                if (!item.IsShadowsOnly)
                {
                    ShaderExecutionMode? executionMode = usedRealShader
                        && realMaterialAttributions != null
                        && realMaterialAttributions.TryGetValue(materialKey, out var realAttr)
                        ? realAttr.ExecutionMode
                        : null;
                    if (!drawClassificationByItemIndex.TryGetValue(item.Index, out var previousClassification)
                        || (!previousClassification.UsedRealShader && usedRealShader))
                    {
                        drawClassificationByItemIndex[item.Index] = (usedRealShader, executionMode);
                    }

                    if (drawAttributionsByItemIndex != null && drawAttributionsByMaterialKey != null)
                    {
                        string fallbackReason = string.Empty;
                        IReadOnlyList<ShaderVariantIncompatibility>? itemIncompatibilities = null;
                        if (!usedRealShader)
                        {
                            if (hasRealKey && realMaterialFailureReasons.TryGetValue(candidateRealMatKey, out var mappedReason))
                            {
                                fallbackReason = mappedReason;
                            }
                            else if (SceneMaterialVariants.IsSpriteFallbackRenderItem(item))
                            {
                                fallbackReason = "Sprite fallback render item uses synthesized PBR shading.";
                            }
                            else if (item.MaterialPathId == 0 && item.GameObjectPathId == 0)
                            {
                                fallbackReason = "Render item has no serialized material or object reference.";
                            }
                            else
                            {
                                fallbackReason = $"No real shader variant key resolved for material '{item.MaterialName}' (shader '{item.ShaderName}').";
                            }
                            if (hasRealKey && realMaterialIncompatibilities != null)
                            {
                                realMaterialIncompatibilities.TryGetValue(candidateRealMatKey, out itemIncompatibilities);
                            }
                        }

                        var attribution = BuildBundleDrawAttribution(
                            item,
                            materialKey,
                            usedRealShader,
                            isLightmapped,
                            hasDirLm,
                            hasShadowMask,
                            variantFogMode,
                            enableCamShadows,
                            variantEnableAdditionalLights,
                            defaultPipelineLabel,
                            device.BackendKind.ToString(),
                            fallbackReason,
                            itemIncompatibilities,
                            snapshot,
                            serializedFilesByName!,
                            materialObjectCache!,
                            realMaterialAttributions!,
                            fallbackAttributionData!);
                        drawAttributionsByItemIndex.TryAdd(item.Index, attribution);
                        drawAttributionsByMaterialKey.TryAdd(materialKey, attribution);
                    }
                }
            }
        }

        BuildDrawsForCamera(activeCamera, eyeUnity, draws);

        var activeCameraFeatures = environment?.GetRendererFeaturesForCamera(activeCamera);
        var preparedFeatureMaterials = new Dictionary<(string MaterialId, bool EnableShadows), ShaderPreviewScene?>();
        bool baseEnableShadows = request.EnableShadows && activeCamera.RenderShadows && variantEnableShadows;
        var appliedFeatureList = activeCameraFeatures;
        ApplyUrpFeatureMaterials(
            renderer, session, snapshot, environment, activeCameraFeatures, cache,
            preparedFeatureMaterials, projectLinearColorSpace, baseEnableShadows, activeCamera, cancellationToken);
        ApplyHdrpCustomPassMaterials(
            renderer, session, snapshot, environment, environment?.HdrpCustomPasses, cache,
            preparedFeatureMaterials, projectLinearColorSpace, baseEnableShadows, activeCamera, cancellationToken);

        bool enableSkybox = request.EnableSkybox
            && (!hasExplicitOrSceneCamera || activeCamera.ClearFlags == Scene3DCameraInfo.ClearFlagsSkybox);
        bool SkipCameraPostProcessing(Scene3DCameraInfo camera) =>
            request.SkipPostProcessing || (environment?.CameraVolumes != null && !camera.RenderPostProcessing);
        ApplyRequestPostFxOverrides(renderer, request);
        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = request.EnableShadows,
            EnableSkybox = enableSkybox,
            EnableFog = request.EnableFog,
            RequireCpuReadback = true,
            UseSharedPresent = false,
            CaptureHdrPixels = request.CaptureHdrPixels,
            DiagnosticMode = request.DiagnosticMode,
            CaptureIdBuffers = request.CaptureIdBuffers,
            CaptureDepthBuffer = request.CaptureDepthBuffer,
            CapturePrePostProcessingHdr = request.CapturePrePostProcessingHdr,
            SkipPostProcessing = SkipCameraPostProcessing(activeCamera)
        };

        if (request.PreviousCamera != null)
        {
            var prevCamera = ResolveCaptureCamera(request.PreviousCamera, request.Width, request.Height, environment?.Cameras);
            prevCamera = ApplyCaptureGrading(prevCamera, environment, request);
            var (prevViewUnity, prevProjUnity, prevEyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(
                prevCamera.View,
                prevCamera.Projection(request.Width, request.Height),
                prevCamera.PositionRH);
            var prevLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                snapshot.SceneLights,
                useSceneLights: snapshot.SceneLights.Count > 0,
                environment,
                prevCamera.PositionRH) with
            {
                Camera = prevCamera
            };
            var warmUpOptions = renderOptions with
            {
                SkipPostProcessing = SkipCameraPostProcessing(prevCamera),
                DiagnosticMode = request.DiagnosticMode == Scene3DDiagnosticBufferMode.MotionVectors
                    ? Scene3DDiagnosticBufferMode.MotionVectors
                    : Scene3DDiagnosticBufferMode.None,
                RequireCpuReadback = false,
                UseSharedPresent = false,
                CaptureHdrPixels = false,
                CaptureIdBuffers = false,
                CaptureDepthBuffer = false,
                CapturePrePostProcessingHdr = false
            };
            renderer.Render(
                draws, prevViewUnity, prevProjUnity, prevEyeUnity,
                request.Width, request.Height,
                request.AnimationTimeSeconds,
                cancellationToken,
                warmUpOptions,
                sceneLighting: prevLighting,
                cameraNear: prevCamera.NearClip,
                cameraFar: prevCamera.FarClip);
        }

        var startTimestamp = Stopwatch.GetTimestamp();
        bool hasOverlays = overlayCameras.Count > 0;
        renderer.SetCapturePreTonemapHdr(request.CapturePreTonemapHdr && !hasOverlays);
        var baseRenderOptions = hasOverlays
            ? renderOptions with
            {
                EnableShadows = request.EnableShadows && activeCamera.RenderShadows,
                HasFollowingOverlay = true,
                PreserveColorTarget = false,
                IsOverlayPass = false,
                OverlayClearDepth = true,
                RequireCpuReadback = false,
                CaptureHdrPixels = false,
                CaptureIdBuffers = false,
                CaptureDepthBuffer = false,
                CapturePrePostProcessingHdr = false
            }
            : renderOptions with
            {
                EnableShadows = request.EnableShadows && activeCamera.RenderShadows
            };
        var frame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity,
            request.Width, request.Height,
            request.AnimationTimeSeconds,
            cancellationToken,
            baseRenderOptions,
            sceneLighting: effectiveLighting,
            cameraNear: activeCamera.NearClip,
            cameraFar: activeCamera.FarClip);
        var renderedIndices = new HashSet<int>(frame.RenderedItemIndices);
        var postCamera = activeCamera;
        var postEye = eyeUnity;
        if (hasOverlays)
        {
            for (int overlayIdx = 0; overlayIdx < overlayCameras.Count; overlayIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var overlayCamera = overlayCameras[overlayIdx];
                bool isFinalPass = overlayIdx == overlayCameras.Count - 1;
                renderer.SetCapturePreTonemapHdr(isFinalPass && request.CapturePreTonemapHdr);
                var (overlayViewUnity, overlayProjUnity, overlayEyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(
                    overlayCamera.View,
                    overlayCamera.Projection(request.Width, request.Height),
                    overlayCamera.PositionRH);
                if (overlayCamera.RenderPostProcessing && overlayCamera.Grading.HasValue)
                {
                    postCamera = overlayCamera;
                    postEye = overlayEyeUnity;
                }
                var overlayDraws = new List<Scene3DShaderDraw>();
                BuildDrawsForCamera(overlayCamera, overlayEyeUnity, overlayDraws);
                var overlayLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                    snapshot.SceneLights,
                    useSceneLights: snapshot.SceneLights.Count > 0,
                    environment,
                    overlayCamera.PositionRH) with
                {
                    Camera = overlayCamera
                };
                var overlayOptions = renderOptions with
                {
                    EnableShadows = request.EnableShadows && overlayCamera.RenderShadows,
                    EnableSkybox = false,
                    SkipPostProcessing = SkipCameraPostProcessing(overlayCamera),
                    HasFollowingOverlay = !isFinalPass,
                    PreserveColorTarget = true,
                    IsOverlayPass = true,
                    OverlayClearDepth = overlayCamera.ClearDepth,
                    RequireCpuReadback = isFinalPass,
                    CaptureHdrPixels = isFinalPass && request.CaptureHdrPixels,
                    CaptureIdBuffers = isFinalPass && request.CaptureIdBuffers,
                    CaptureDepthBuffer = isFinalPass && request.CaptureDepthBuffer,
                    CapturePrePostProcessingHdr = isFinalPass && request.CapturePrePostProcessingHdr
                };
                var overlayFeatures = environment?.GetRendererFeaturesForCamera(overlayCamera);
                bool overlayEnableShadows = request.EnableShadows && overlayCamera.RenderShadows && variantEnableShadows;
                if (!ReferenceEquals(overlayFeatures, appliedFeatureList))
                {
                    renderer.ClearUrpFeatureMaterials();
                    ApplyUrpFeatureMaterials(
                        renderer, session, snapshot, environment, overlayFeatures, cache,
                        preparedFeatureMaterials, projectLinearColorSpace, overlayEnableShadows, overlayCamera, cancellationToken);
                    appliedFeatureList = overlayFeatures;
                }
                if (environment?.HdrpCustomPasses is { Count: > 0 } overlayHdrpPasses)
                {
                    ApplyHdrpCustomPassMaterials(
                        renderer, session, snapshot, environment, overlayHdrpPasses, cache,
                        preparedFeatureMaterials, projectLinearColorSpace, overlayEnableShadows, overlayCamera, cancellationToken);
                }
                frame = renderer.Render(
                    overlayDraws, overlayViewUnity, overlayProjUnity, overlayEyeUnity,
                    request.Width, request.Height,
                    request.AnimationTimeSeconds,
                    cancellationToken,
                    overlayOptions,
                    sceneLighting: overlayLighting,
                    cameraNear: overlayCamera.NearClip,
                    cameraFar: overlayCamera.FarClip);
                foreach (int itemIdx in frame.RenderedItemIndices)
                {
                    renderedIndices.Add(itemIdx);
                }
            }
        }
        double renderDurationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

        int realShaderDrawCount = 0;
        int originalNativeDrawCount = 0;
        int compatibleTranslationDrawCount = 0;
        int fallbackPbrDrawCount = 0;
        foreach (int itemIdx in renderedIndices)
        {
            if (!drawClassificationByItemIndex.TryGetValue(itemIdx, out var classification))
            {
                continue;
            }
            if (classification.UsedRealShader)
            {
                realShaderDrawCount++;
                if (classification.ExecutionMode == ShaderExecutionMode.OriginalNative) originalNativeDrawCount++;
                else if (classification.ExecutionMode == ShaderExecutionMode.CompatibleTranslation) compatibleTranslationDrawCount++;
            }
            else
            {
                fallbackPbrDrawCount++;
            }
        }

        ClassifyBundleProbes(manager.assetsFileList, snapshot, animMeshes.Count > 0 || animTransforms.Count > 0, out var collectedProbes, out var uncollectedProbes);
        if (collectedProbes.Contains(VisualReferenceProbeKind.Particles)) hasParticles = true;
        if (collectedProbes.Contains(VisualReferenceProbeKind.WorldSpaceUi3D)) hasWorldSpaceUi = true;

        bool fogActive = request.EnableFog && (request.PostFxIsolationMask ?? PostFxIsolationMask.All).IsEnabled(PostFxEffectFlags.Fog)
            && environment?.FogEnabled == true;
        var isolation = request.PostFxIsolationMask ?? PostFxIsolationMask.All;
        bool hasPostFx = !request.SkipPostProcessing && isolation != PostFxIsolationMask.None &&
            ((environment?.CameraVolumes != null && postCamera.RenderPostProcessing && postCamera.Grading.HasValue) || environment?.HdrpVolumes != null);
        string tonemapMode = hasPostFx && isolation.IsEnabled(PostFxEffectFlags.Tonemapping)
            ? ResolveTonemappingMode(environment, postEye, postCamera) : "None";
        int shadowCascades = ResolveShadowCascades(environment);
        bool isSoftware = device.Capabilities.IsSoftwareRenderer;
        string deviceName = ResolveDeviceDisplayName(device);
        string resolvedColorSpace = effectiveLinearColorSpace ? "Linear" : "Gamma";
        bool hdrCaptureEnabled = request.CaptureHdrPixels || request.CapturePrePostProcessingHdr || request.CapturePreTonemapHdr;
        string? envPipeline = environment?.ActiveRenderPipeline;
        string? envVolumeFamily = environment?.CameraVolumes?.PipelineFamilyName;
        string? resolvedTracePipeline = environment?.PipelineDescriptor?.Family switch
        {
            RenderPipelineFamily.Hdrp => "HDRP",
            RenderPipelineFamily.Lwrp => "LWRP",
            RenderPipelineFamily.Urp => "URP",
            RenderPipelineFamily.BuiltIn => "Built-in",
            RenderPipelineFamily.CustomSrp => "Custom SRP",
            _ => !string.IsNullOrWhiteSpace(envPipeline)
                ? envPipeline
                : hdrpPreparedCount > 0 && hdrpPreparedCount >= urpPreparedCount && hdrpPreparedCount >= lwrpPreparedCount
                    ? "HDRP"
                    : lwrpPreparedCount > urpPreparedCount
                        ? "LWRP"
                        : urpPreparedCount > 0
                            ? "URP"
                            : !string.IsNullOrWhiteSpace(envVolumeFamily)
                                ? envVolumeFamily
                                : null
        };

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            backendKind: device.BackendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftware,
            sceneLighting: effectiveLighting,
            renderOptions: renderOptions,
            colorSpace: resolvedColorSpace,
            renderPipeline: resolvedTracePipeline,
            realShaderDrawCount: realShaderDrawCount,
            fallbackPbrDrawCount: fallbackPbrDrawCount,
            hasActiveReflections: hasEnvironmentReflections || loadedProbeBounds.Count > 0,
            hasPlanarReflections: renderer.LastFramePlanarReflectionActive,
            shadowCascades: shadowCascades,
            hasActiveParticles: hasParticles,
            hasActiveTerrain: hasTerrain,
            hasActiveWorldSpaceUi: hasWorldSpaceUi,
            hasActivePostProcessing: hasPostFx,
            tonemappingMode: tonemapMode,
            originalNativeDrawCount: originalNativeDrawCount,
            compatibleTranslationDrawCount: compatibleTranslationDrawCount,
            incompatibilities: sceneIncompatibilities.Count > 0 ? sceneIncompatibilities : null,
            rendererFeatures: activeCameraFeatures,
            hdrpCustomPasses: environment?.HdrpCustomPasses);

        var conditions = new VisualCaptureConditions(
            BackendKind: device.BackendKind,
            BackendDeviceName: deviceName,
            IsSoftwareBackend: isSoftware,
            RenderPipeline: trace.RenderPipeline,
            Resolution: new VisualResolution(frame.Width, frame.Height),
            ColorSpace: resolvedColorSpace,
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
            RenderTargetFormat: BuildRenderTargetFormat(hdrCaptureEnabled),
            HdrCaptureEnabled: hdrCaptureEnabled,
            CollectedProbes: collectedProbes,
            UncollectedProbes: uncollectedProbes);

        var image = new VisualImageBuffer(frame.Width, frame.Height, frame.RgbaPixels, frame.HdrRgbaPixels);
        var preTonemapHdr = BuildCapturedPreTonemapHdrBuffer(renderer, frame, request.CapturePreTonemapHdr);
        SaveCaptureArtifactIfRequested(image, preTonemapHdr, request.OutputArtifactsDirectory);

        return new VisualCaptureResult(
            Image: image,
            Conditions: conditions,
            PipelineTrace: trace,
            RenderedDrawCount: renderedIndices.Count,
            RealShaderDrawCount: realShaderDrawCount,
            FallbackPbrDrawCount: fallbackPbrDrawCount,
            RenderDurationMs: renderDurationMs,
            ActiveDiagnosticMode: frame.ActiveDiagnosticMode,
            DepthBuffer: frame.Depth,
            ObjectIdBuffer: frame.ObjectIdBuffer,
            MaterialIdBuffer: frame.MaterialIdBuffer,
            PrePostProcessingHdrRgba: frame.PrePostProcessingHdrRgba,
            DrawAttributionsByItemIndex: drawAttributionsByItemIndex,
            DrawAttributionsByMaterialKey: drawAttributionsByMaterialKey,
            PreTonemapHdr: preTonemapHdr);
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

        using var device = CreateHeadlessDevice(request.Backend, request.ForceSoftware);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var draws = PrepareSyntheticSceneRenderer(renderer, syntheticScene, request, out var syntheticLighting);
        return RenderSyntheticSceneWithDevice(
            device,
            renderer,
            syntheticScene,
            syntheticLighting,
            draws,
            request,
            cloneOutputBuffers: false,
            cancellationToken);
    }

    public Dictionary<Scene3DDiagnosticBufferMode, VisualCaptureResult> CaptureDiagnosticBuffers(
        SyntheticVisualReferenceScene syntheticScene,
        VisualCaptureRequest request,
        IReadOnlyList<Scene3DDiagnosticBufferMode> modes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(syntheticScene);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(modes);
        ValidateDimensions(request.Width, request.Height);
        cancellationToken.ThrowIfCancellationRequested();

        var results = new Dictionary<Scene3DDiagnosticBufferMode, VisualCaptureResult>(modes.Count);
        if (modes.Count == 0)
        {
            return results;
        }

        using var device = CreateHeadlessDevice(request.Backend, request.ForceSoftware);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var draws = PrepareSyntheticSceneRenderer(renderer, syntheticScene, request, out var syntheticLighting);

        for (int i = 0; i < modes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (i > 0)
            {
                renderer.NotifySceneSwap();
            }

            var mode = modes[i];
            var effectiveRequest = request with
            {
                DiagnosticMode = mode,
                CaptureIdBuffers = request.CaptureIdBuffers || mode is Scene3DDiagnosticBufferMode.ObjectId or Scene3DDiagnosticBufferMode.MaterialId
            };
            var result = RenderSyntheticSceneWithDevice(
                device,
                renderer,
                syntheticScene,
                syntheticLighting,
                draws,
                effectiveRequest,
                cloneOutputBuffers: modes.Count > 1,
                cancellationToken);
            SaveDiagnosticArtifactIfRequested(
                result.Image,
                mode,
                request.OutputArtifactsDirectory,
                mode == Scene3DDiagnosticBufferMode.PrePostProcessing ? result.PreTonemapHdr : null);
            results[mode] = result;
        }

        return results;
    }

    private Scene3DShaderDraw[] PrepareSyntheticSceneRenderer(
        ShaderPreviewRenderer.SceneRenderer renderer,
        SyntheticVisualReferenceScene syntheticScene,
        VisualCaptureRequest request,
        out Scene3DEffectiveLighting syntheticLighting)
    {
        var cameraSettings = request.Camera ?? syntheticScene.Camera;
        var environment = ApplyCaptureVolume(syntheticScene.EffectiveLighting.Environment, request);
        var activeCamera = ReframeCamera(syntheticScene.EffectiveLighting.Camera,
            ToSceneCameraInfo(cameraSettings, request.Width, request.Height), cameraSettings);
        activeCamera = ApplyCaptureGrading(activeCamera, environment, request);
        syntheticLighting = syntheticScene.EffectiveLighting with
        {
            Camera = activeCamera,
            Environment = environment
        };

        if (syntheticScene.EnvironmentCubemap != null)
        {
            renderer.SetEnvironmentReflection(
                syntheticScene.EnvironmentCubemap,
                syntheticScene.EnvironmentCubemapFormat,
                intensity: 1.0f,
                isHdr: syntheticScene.EnvironmentCubemapIsHdr);
        }
        BindEffectVolumes(renderer, syntheticLighting.Environment);
        foreach (var (asset, linear, label) in Scene3DEnvironmentCoordinator.CollectPostFxTextures(syntheticLighting.Environment))
        {
            if (syntheticScene.PostFxTextures == null || !syntheticScene.PostFxTextures.TryGetValue(asset, out var texture))
                throw new InvalidDataException($"Missing {label} texture '{asset.SourceFileName}#{asset.PathId}'.");
            renderer.SetPostFxTexture(asset, texture, linear);
        }
        if (syntheticScene.HdrpSkyCubemaps is { } skyCubemaps)
        {
            foreach (var (asset, cubemap) in skyCubemaps)
            {
                if (!asset.IsValid || cubemap.Dimension != ShaderPreviewTextureDimension.Cube)
                    throw new InvalidDataException("HDRI sky requires an identified cubemap.");
                renderer.AddHdrpSkyCubemap(asset.EffectiveUniqueId, cubemap);
            }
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

        ApplyRequestPostFxOverrides(renderer, request);
        return draws;
    }

    private VisualCaptureResult RenderSyntheticSceneWithDevice(
        IShaderPreviewDevice device,
        ShaderPreviewRenderer.SceneRenderer renderer,
        SyntheticVisualReferenceScene syntheticScene,
        Scene3DEffectiveLighting syntheticLighting,
        Scene3DShaderDraw[] draws,
        VisualCaptureRequest request,
        bool cloneOutputBuffers,
        CancellationToken cancellationToken)
    {
        var cameraSettings = request.Camera ?? syntheticScene.Camera;
        var activeCamera = syntheticLighting.Camera!;
        var (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(
            activeCamera.View,
            activeCamera.Projection(request.Width, request.Height),
            activeCamera.PositionRH);

        var renderOptions = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = request.EnableShadows,
            EnableSkybox = request.EnableSkybox && (syntheticLighting.Environment?.HdrpSettings != null || activeCamera.ClearFlags == Scene3DCameraInfo.ClearFlagsSkybox),
            EnableFog = request.EnableFog,
            RequireCpuReadback = true,
            UseSharedPresent = false,
            CaptureHdrPixels = request.CaptureHdrPixels,
            DiagnosticMode = request.DiagnosticMode,
            CaptureIdBuffers = request.CaptureIdBuffers,
            CaptureDepthBuffer = request.CaptureDepthBuffer,
            CapturePrePostProcessingHdr = request.CapturePrePostProcessingHdr,
            SkipPostProcessing = request.SkipPostProcessing
        };

        if (request.PreviousCamera != null)
        {
            renderer.SetCapturePreTonemapHdr(false);
            var prevCamera = ReframeCamera(syntheticScene.EffectiveLighting.Camera,
                ToSceneCameraInfo(request.PreviousCamera, request.Width, request.Height), request.PreviousCamera);
            prevCamera = ApplyCaptureGrading(prevCamera, syntheticLighting.Environment, request);
            var (prevViewUnity, prevProjUnity, prevEyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(
                prevCamera.View,
                prevCamera.Projection(request.Width, request.Height),
                prevCamera.PositionRH);
            var warmUpOptions = renderOptions with
            {
                DiagnosticMode = request.DiagnosticMode == Scene3DDiagnosticBufferMode.MotionVectors
                    ? Scene3DDiagnosticBufferMode.MotionVectors
                    : Scene3DDiagnosticBufferMode.None,
                RequireCpuReadback = false,
                UseSharedPresent = false,
                CaptureHdrPixels = false,
                CaptureIdBuffers = false,
                CaptureDepthBuffer = false,
                CapturePrePostProcessingHdr = false
            };
            renderer.Render(
                draws, prevViewUnity, prevProjUnity, prevEyeUnity,
                request.Width, request.Height,
                request.AnimationTimeSeconds,
                cancellationToken,
                warmUpOptions,
                sceneLighting: syntheticLighting with { Camera = prevCamera },
                cameraNear: prevCamera.NearClip,
                cameraFar: prevCamera.FarClip);
        }

        renderer.SetCapturePreTonemapHdr(request.CapturePreTonemapHdr);
        var startTimestamp = Stopwatch.GetTimestamp();
        var frame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity,
            request.Width, request.Height,
            request.AnimationTimeSeconds,
            cancellationToken,
            renderOptions,
            sceneLighting: syntheticLighting,
            cameraNear: activeCamera.NearClip,
            cameraFar: activeCamera.FarClip);
        double renderDurationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

        var environment = syntheticLighting.Environment;
        bool fogActive = request.EnableFog && (request.PostFxIsolationMask ?? PostFxIsolationMask.All).IsEnabled(PostFxEffectFlags.Fog)
            && environment?.FogEnabled == true;
        bool hasParticles = syntheticScene.IncludedProbes.Contains(VisualReferenceProbeKind.Particles);
        bool hasTerrain = syntheticScene.IncludedProbes.Contains(VisualReferenceProbeKind.Terrain);
        bool hasWorldSpaceUi = syntheticScene.IncludedProbes.Contains(VisualReferenceProbeKind.WorldSpaceUi3D);
        bool isSoftware = device.Capabilities.IsSoftwareRenderer;
        string deviceName = ResolveDeviceDisplayName(device);
        int shadowCascades = ResolveShadowCascades(environment);
        var isolation = request.PostFxIsolationMask ?? PostFxIsolationMask.All;
        bool hasPostFx = !request.SkipPostProcessing && isolation != PostFxIsolationMask.None &&
            (environment?.HdrpVolumes != null || (environment?.CameraVolumes != null && activeCamera.RenderPostProcessing && activeCamera.Grading.HasValue));
        string tonemapMode = !request.SkipPostProcessing && isolation.IsEnabled(PostFxEffectFlags.Tonemapping)
            ? ResolveTonemappingMode(environment, eyeUnity, activeCamera) : "None";

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            backendKind: device.BackendKind,
            deviceName: deviceName,
            isSoftwareBackend: isSoftware,
            sceneLighting: syntheticLighting,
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
            hasActivePostProcessing: hasPostFx,
            tonemappingMode: tonemapMode,
            hdrpCustomPasses: environment?.HdrpCustomPasses);

        bool hdrCaptureEnabled = request.CaptureHdrPixels || request.CapturePrePostProcessingHdr || request.CapturePreTonemapHdr;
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
            PostProcessingEnabled: hasPostFx,
            TonemappingMode: tonemapMode,
            AnimationTimeSeconds: syntheticScene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: syntheticScene.ParticleSimulationTimeSeconds,
            AntialiasingSettings: new VisualAntialiasingSettings("None", 1, false),
            RenderTargetFormat: BuildRenderTargetFormat(hdrCaptureEnabled),
            HdrCaptureEnabled: hdrCaptureEnabled,
            CollectedProbes: syntheticScene.IncludedProbes,
            UncollectedProbes: Array.Empty<VisualReferenceProbeKind>(),
            VolumeSettings: syntheticScene.Metadata.VolumeSettings);

        Dictionary<int, Scene3DDrawAttribution>? drawAttributionsByItemIndex = null;
        Dictionary<int, Scene3DDrawAttribution>? drawAttributionsByMaterialKey = null;
        if (request.CaptureDrawAttributions || request.CaptureIdBuffers)
        {
            BuildSyntheticDrawAttributions(
                syntheticScene,
                trace.RenderPipeline,
                out drawAttributionsByItemIndex,
                out drawAttributionsByMaterialKey);
        }

        byte[] rgbaPixels = cloneOutputBuffers ? (byte[])frame.RgbaPixels.Clone() : frame.RgbaPixels;
        Half[]? hdrPixels = cloneOutputBuffers && frame.HdrRgbaPixels != null ? (Half[])frame.HdrRgbaPixels.Clone() : frame.HdrRgbaPixels;
        float[]? depthBuffer = cloneOutputBuffers && frame.Depth != null ? (float[])frame.Depth.Clone() : frame.Depth;
        int[]? objectIdBuffer = cloneOutputBuffers && frame.ObjectIdBuffer != null ? (int[])frame.ObjectIdBuffer.Clone() : frame.ObjectIdBuffer;
        int[]? materialIdBuffer = cloneOutputBuffers && frame.MaterialIdBuffer != null ? (int[])frame.MaterialIdBuffer.Clone() : frame.MaterialIdBuffer;
        Half[]? prePostHdr = cloneOutputBuffers && frame.PrePostProcessingHdrRgba != null ? (Half[])frame.PrePostProcessingHdrRgba.Clone() : frame.PrePostProcessingHdrRgba;

        var image = new VisualImageBuffer(frame.Width, frame.Height, rgbaPixels, hdrPixels);
        var preTonemapHdr = BuildCapturedPreTonemapHdrBuffer(renderer, frame, request.CapturePreTonemapHdr, prePostHdr);
        SaveCaptureArtifactIfRequested(image, preTonemapHdr, request.OutputArtifactsDirectory);

        return new VisualCaptureResult(
            Image: image,
            Conditions: conditions,
            PipelineTrace: trace,
            RenderedDrawCount: frame.RenderedItemIndices.Count,
            RealShaderDrawCount: 0,
            FallbackPbrDrawCount: draws.Length,
            RenderDurationMs: renderDurationMs,
            ActiveDiagnosticMode: frame.ActiveDiagnosticMode,
            DepthBuffer: depthBuffer,
            ObjectIdBuffer: objectIdBuffer,
            MaterialIdBuffer: materialIdBuffer,
            PrePostProcessingHdrRgba: prePostHdr,
            DrawAttributionsByItemIndex: drawAttributionsByItemIndex,
            DrawAttributionsByMaterialKey: drawAttributionsByMaterialKey,
            PreTonemapHdr: preTonemapHdr);
    }

    public VisualCaptureResult CaptureDiagnosticBuffer(
        string bundleOrFolderPath,
        VisualCaptureRequest request,
        Scene3DDiagnosticBufferMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var effectiveRequest = request with
        {
            DiagnosticMode = mode,
            CaptureIdBuffers = request.CaptureIdBuffers || mode is Scene3DDiagnosticBufferMode.ObjectId or Scene3DDiagnosticBufferMode.MaterialId
        };
        var result = CaptureUnityBundleScene(bundleOrFolderPath, effectiveRequest, cancellationToken);
        SaveDiagnosticArtifactIfRequested(result.Image, mode, request.OutputArtifactsDirectory, mode == Scene3DDiagnosticBufferMode.PrePostProcessing ? result.PreTonemapHdr : null);
        return result;
    }

    public VisualCaptureResult CaptureDiagnosticBuffer(
        SyntheticVisualReferenceScene syntheticScene,
        VisualCaptureRequest request,
        Scene3DDiagnosticBufferMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var effectiveRequest = request with
        {
            DiagnosticMode = mode,
            CaptureIdBuffers = request.CaptureIdBuffers || mode is Scene3DDiagnosticBufferMode.ObjectId or Scene3DDiagnosticBufferMode.MaterialId
        };
        var result = CaptureSyntheticScene(syntheticScene, effectiveRequest, cancellationToken);
        SaveDiagnosticArtifactIfRequested(result.Image, mode, request.OutputArtifactsDirectory, mode == Scene3DDiagnosticBufferMode.PrePostProcessing ? result.PreTonemapHdr : null);
        return result;
    }

    public VisualComparisonReport CompareWithDiagnostics(
        VisualReferenceMetadata reference,
        VisualImageBuffer referenceImage,
        VisualCaptureResult actual,
        VisualImageBuffer? referenceNormals = null,
        VisualImageBuffer? actualNormals = null,
        float[]? referenceDepth = null,
        float[]? actualDepth = null,
        VisualComparisonThresholds? thresholds = null,
        VisualDivergenceDetectionOptions? divergenceOptions = null,
        string? artifactOutputDir = null,
        VisualHdrBuffer? referencePreTonemapHdr = null,
        VisualHdrThresholds? hdrThresholds = null,
        VisualHdrDivergenceDetectionOptions? hdrDivergenceOptions = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(referenceImage);
        ArgumentNullException.ThrowIfNull(actual);

        var effectiveRefHdr = ResolveReferencePreTonemapHdr(reference, referencePreTonemapHdr);
        var baseReport = CompareReferenceImage(
            reference,
            referenceImage,
            actual,
            thresholds,
            artifactOutputDir: null,
            referencePreTonemapHdr: effectiveRefHdr,
            hdrThresholds: hdrThresholds);
        int width = referenceImage.Width;
        int height = referenceImage.Height;
        int expectedPixels = checked(width * height);

        float[]? effectiveActualDepth = actualDepth
            ?? (actual.DepthBuffer is { Length: > 0 } capturedDepth && capturedDepth.Length == expectedPixels
                ? capturedDepth
                : null);

        VisualNormalComparisonMetrics? normalMetrics = null;
        if (referenceNormals != null && actualNormals != null)
        {
            normalMetrics = VisualImageMetrics.CompareNormals(referenceNormals, actualNormals);
        }

        VisualDepthComparisonMetrics? depthMetrics = null;
        if (referenceDepth != null && effectiveActualDepth != null)
        {
            depthMetrics = VisualImageMetrics.CompareDepth(width, height, referenceDepth, effectiveActualDepth);
        }

        bool writeArtifacts = !string.IsNullOrWhiteSpace(artifactOutputDir);
        bool[]? pooledRefCoverage = null;
        bool[]? pooledActCoverage = null;
        VisualGeometryCoverageMetrics? coverageMetrics = null;
        bool coverageFromDepth = referenceDepth != null && effectiveActualDepth != null;

        try
        {
            if (coverageFromDepth)
            {
                coverageMetrics = VisualImageMetrics.CompareGeometryCoverageFromDepth(width, height, referenceDepth!, effectiveActualDepth!);
            }
            else if (TryBuildCoverageMasksFromObjectId(
                referenceImage,
                referenceNormals,
                actual.ObjectIdBuffer,
                expectedPixels,
                out pooledRefCoverage,
                out pooledActCoverage))
            {
                coverageMetrics = VisualImageMetrics.CompareGeometryCoverage(
                    width,
                    height,
                    pooledRefCoverage!.AsSpan(0, expectedPixels),
                    pooledActCoverage!.AsSpan(0, expectedPixels));
            }

            var divergence = VisualDivergenceAnalyzer.Analyze(
                referenceImage,
                actual.Image,
                referenceNormals,
                actualNormals,
                referenceDepth,
                effectiveActualDepth,
                actual.ObjectIdBuffer,
                actual.MaterialIdBuffer,
                actual.DrawAttributionsByItemIndex,
                actual.DrawAttributionsByMaterialKey,
                divergenceOptions);

            string? actualImagePath = null;
            string? diffImagePath = null;
            string? sideBySideImagePath = null;

            VisualHdrComparisonReport? hdrReport = baseReport.PreTonemapHdrReport;
            if (hdrReport != null && effectiveRefHdr != null && actual.PreTonemapHdr != null)
            {
                var hdrDivergence = VisualDivergenceAnalyzer.AnalyzeHdrRegions(
                    effectiveRefHdr,
                    actual.PreTonemapHdr,
                    actual.ObjectIdBuffer,
                    actual.MaterialIdBuffer,
                    actual.DrawAttributionsByItemIndex,
                    actual.DrawAttributionsByMaterialKey,
                    hdrDivergenceOptions);
                hdrReport = hdrReport with { DivergenceAnalysis = hdrDivergence };
            }

            if (writeArtifacts)
            {
                Directory.CreateDirectory(artifactOutputDir!);
                actualImagePath = Path.Combine(artifactOutputDir!, "actual.png");
                diffImagePath = Path.Combine(artifactOutputDir!, "diff.png");
                sideBySideImagePath = Path.Combine(artifactOutputDir!, "side-by-side.png");

                VisualPngCodec.SaveRgba8(actualImagePath, actual.Image);
                VisualPngCodec.SaveRgba8(diffImagePath, VisualImageMetrics.GenerateAmplifiedDiffMap(referenceImage, actual.Image));
                VisualPngCodec.SaveRgba8(
                    Path.Combine(artifactOutputDir!, "diff-luminance.png"),
                    VisualImageMetrics.GenerateLuminanceDiffMap(referenceImage, actual.Image));
                VisualPngCodec.SaveRgba8(
                    Path.Combine(artifactOutputDir!, "diff-alpha.png"),
                    VisualImageMetrics.GenerateAlphaDiffMap(referenceImage, actual.Image));

                if (hdrReport != null && effectiveRefHdr != null && actual.PreTonemapHdr != null)
                {
                    hdrReport = SaveHdrComparisonArtifacts(
                        hdrReport,
                        reference,
                        effectiveRefHdr,
                        actual.PreTonemapHdr,
                        artifactOutputDir!);
                }

                if (referenceNormals != null && actualNormals != null)
                {
                    VisualPngCodec.SaveRgba8(
                        Path.Combine(artifactOutputDir!, "diff-normals.png"),
                        VisualImageMetrics.GenerateNormalAngularErrorMap(referenceNormals, actualNormals));
                }

                if (coverageFromDepth)
                {
                    VisualPngCodec.SaveRgba8(
                        Path.Combine(artifactOutputDir!, "diff-depth.png"),
                        VisualImageMetrics.GenerateDepthDiffMap(width, height, referenceDepth!, effectiveActualDepth!));
                    VisualPngCodec.SaveRgba8(
                        Path.Combine(artifactOutputDir!, "diff-coverage.png"),
                        VisualImageMetrics.GenerateGeometryCoverageDiffMap(width, height, referenceDepth!, effectiveActualDepth!));
                }
                else if (pooledRefCoverage != null && pooledActCoverage != null)
                {
                    VisualPngCodec.SaveRgba8(
                        Path.Combine(artifactOutputDir!, "diff-coverage.png"),
                        VisualImageMetrics.GenerateGeometryCoverageDiffMap(
                            width,
                            height,
                            pooledRefCoverage.AsSpan(0, expectedPixels),
                            pooledActCoverage.AsSpan(0, expectedPixels)));
                }

                VisualPngCodec.SaveRgba8(
                    sideBySideImagePath,
                    VisualImageMetrics.GenerateSideBySideComposite(referenceImage, actual.Image));
            }

            var updatedFullFrame = baseReport.FullFrameMetrics with
            {
                NormalMetrics = normalMetrics,
                DepthMetrics = depthMetrics,
                CoverageMetrics = coverageMetrics
            };

            var report = baseReport with
            {
                FullFrameMetrics = updatedFullFrame,
                ActualImagePath = actualImagePath,
                DiffImagePath = diffImagePath,
                SideBySideImagePath = sideBySideImagePath,
                NormalMetrics = normalMetrics,
                DepthMetrics = depthMetrics,
                CoverageMetrics = coverageMetrics,
                DivergenceAnalysis = divergence,
                PreTonemapHdrReport = hdrReport
            };

            if (writeArtifacts)
            {
                report.WriteJson(Path.Combine(artifactOutputDir!, "report.json"));
                File.WriteAllText(Path.Combine(artifactOutputDir!, "summary.md"), report.FormatMarkdownSummary(), Encoding.UTF8);
            }

            return report;
        }
        finally
        {
            if (pooledRefCoverage != null)
            {
                ArrayPool<bool>.Shared.Return(pooledRefCoverage);
            }
            if (pooledActCoverage != null)
            {
                ArrayPool<bool>.Shared.Return(pooledActCoverage);
            }
        }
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

        using var manager = new AssetsManager { LazyLoading = true, InstanceLogger = new DummyLogger() };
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
        string? artifactOutputDir = null,
        VisualHdrBuffer? referencePreTonemapHdr = null,
        VisualHdrThresholds? hdrThresholds = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(referenceImage);
        ArgumentNullException.ThrowIfNull(actual);

        var effectiveThresholds = thresholds ?? new VisualComparisonThresholds();
        var equivalence = VisualConditionEquivalenceEvaluator.Evaluate(reference, actual.Conditions);
        var effectiveRefHdr = ResolveReferencePreTonemapHdr(reference, referencePreTonemapHdr);
        var (fullFrameMetrics, regionResults, metricsPassed, metricFailures, preTonemapHdrReport, stageDivergence, stageDivergenceDiagnosis) =
            VisualImageMetrics.CompareDualStage(
                referenceImage,
                actual.Image,
                effectiveRefHdr,
                actual.PreTonemapHdr,
                reference.RegionsOfInterest,
                effectiveThresholds,
                hdrThresholds);

        var failureReasons = new List<string>(metricFailures);
        var warnings = new List<string>();
        if (preTonemapHdrReport != null)
        {
            failureReasons.AddRange(preTonemapHdrReport.FailureReasons);
            warnings.AddRange(preTonemapHdrReport.Warnings);
        }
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

            if (preTonemapHdrReport != null && effectiveRefHdr != null && actual.PreTonemapHdr != null)
            {
                preTonemapHdrReport = SaveHdrComparisonArtifacts(
                    preTonemapHdrReport,
                    reference,
                    effectiveRefHdr,
                    actual.PreTonemapHdr,
                    artifactOutputDir);
            }
        }

        bool hdrPassed = preTonemapHdrReport?.Passed ?? true;
        bool passed = metricsPassed && hdrPassed && equivalence.AllStrictConditionsMatched;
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
            SideBySideImagePath: sideBySideImagePath,
            PreTonemapHdrReport: preTonemapHdrReport,
            StageDivergence: stageDivergence,
            StageDivergenceDiagnosis: stageDivergenceDiagnosis);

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
        CancellationToken cancellationToken = default,
        VisualHdrThresholds? hdrThresholds = null)
    {
        ArgumentNullException.ThrowIfNull(syntheticScene);
        ArgumentNullException.ThrowIfNull(baselineRequest);
        ArgumentNullException.ThrowIfNull(candidateRequest);

        var baseline = CaptureSyntheticScene(syntheticScene, baselineRequest, cancellationToken);
        var candidate = CaptureSyntheticScene(syntheticScene, candidateRequest, cancellationToken);

        string? referenceImagePath = null;
        string? referenceSha256 = null;
        string? referenceHdrPath = null;
        string? referenceHdrSha256 = null;
        string? referenceHdrFormat = null;
        if (!string.IsNullOrWhiteSpace(artifactOutputDir))
        {
            Directory.CreateDirectory(artifactOutputDir);
            referenceImagePath = Path.Combine(artifactOutputDir, "reference.png");
            VisualPngCodec.SaveRgba8(referenceImagePath, baseline.Image);
            referenceSha256 = VisualReferenceManifest.ComputeFileSha256(referenceImagePath);
            if (baseline.PreTonemapHdr != null)
            {
                referenceHdrPath = Path.Combine(artifactOutputDir, "reference" + VisualHdrCodec.PreTonemapSidecarSuffix);
                VisualHdrCodec.SaveExr(referenceHdrPath, baseline.PreTonemapHdr);
                referenceHdrSha256 = VisualReferenceManifest.ComputeFileSha256(referenceHdrPath);
                referenceHdrFormat = baseline.PreTonemapHdr.IsFloat32 ? "EXR-Float32" : "EXR-HalfFloat";
            }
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
            CapturedUtc = DateTimeOffset.UtcNow,
            PreTonemapHdrPath = referenceHdrPath,
            PreTonemapHdrSha256 = referenceHdrSha256,
            PreTonemapHdrFormat = referenceHdrFormat,
            PreTonemapExposureState = baseline.PreTonemapHdr?.ExposureState
        };

        return CompareReferenceImage(
            crossMetadata,
            baseline.Image,
            candidate,
            thresholds,
            artifactOutputDir,
            referencePreTonemapHdr: baseline.PreTonemapHdr,
            hdrThresholds: hdrThresholds);
    }

    public VisualComparisonReport CompareBackends(
        string bundleOrFolderPath,
        VisualCaptureRequest baselineRequest,
        VisualCaptureRequest candidateRequest,
        VisualComparisonThresholds? thresholds = null,
        string? artifactOutputDir = null,
        CancellationToken cancellationToken = default,
        VisualHdrThresholds? hdrThresholds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleOrFolderPath);
        ArgumentNullException.ThrowIfNull(baselineRequest);
        ArgumentNullException.ThrowIfNull(candidateRequest);

        var baseline = CaptureUnityBundleScene(bundleOrFolderPath, baselineRequest, cancellationToken);
        var candidate = CaptureUnityBundleScene(bundleOrFolderPath, candidateRequest, cancellationToken);

        string? referenceImagePath = null;
        string? referenceSha256 = null;
        string? referenceHdrPath = null;
        string? referenceHdrSha256 = null;
        string? referenceHdrFormat = null;
        if (!string.IsNullOrWhiteSpace(artifactOutputDir))
        {
            Directory.CreateDirectory(artifactOutputDir);
            referenceImagePath = Path.Combine(artifactOutputDir, "reference.png");
            VisualPngCodec.SaveRgba8(referenceImagePath, baseline.Image);
            referenceSha256 = VisualReferenceManifest.ComputeFileSha256(referenceImagePath);
            if (baseline.PreTonemapHdr != null)
            {
                referenceHdrPath = Path.Combine(artifactOutputDir, "reference" + VisualHdrCodec.PreTonemapSidecarSuffix);
                VisualHdrCodec.SaveExr(referenceHdrPath, baseline.PreTonemapHdr);
                referenceHdrSha256 = VisualReferenceManifest.ComputeFileSha256(referenceHdrPath);
                referenceHdrFormat = baseline.PreTonemapHdr.IsFloat32 ? "EXR-Float32" : "EXR-HalfFloat";
            }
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
            CapturedUtc: DateTimeOffset.UtcNow,
            PreTonemapHdrPath: referenceHdrPath,
            PreTonemapHdrSha256: referenceHdrSha256,
            PreTonemapHdrFormat: referenceHdrFormat,
            PreTonemapExposureState: baseline.PreTonemapHdr?.ExposureState);

        return CompareReferenceImage(
            crossMetadata,
            baseline.Image,
            candidate,
            thresholds,
            artifactOutputDir,
            referencePreTonemapHdr: baseline.PreTonemapHdr,
            hdrThresholds: hdrThresholds);
    }

    private static void BindEffectVolumes(ShaderPreviewRenderer.SceneRenderer renderer, Scene3DEnvironmentInfo? environment)
    {
        if (environment == null) return;
        renderer.SetAdvancedPostFxStack(AdvancedPostFxEvaluator.BuildStackFromEnvironment(environment));
        renderer.SetPlanarReflectionProbes(AdvancedPostFxEvaluator.ConvertPlanarProbes(environment.PlanarReflectionProbes));
        renderer.SetLocalVolumetricFogs(environment.LocalVolumetricFogs);
    }

    private static bool UploadSceneEnvironment(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Scene3DEnvironmentInfo? environment,
        ShaderPreviewSceneCache cache,
        SceneMaterialVariants variants,
        bool linearColorSpace,
        List<Scene3DReflectionProbeBounds> loadedProbeBounds,
        CancellationToken cancellationToken)
    {
        bool hasReflections = false;
        BindEffectVolumes(renderer, environment);
        if (environment?.HdrpVolumes is { } skyStack)
        {
            foreach (var sky in Scene3DEnvironmentCoordinator.EnumerateSkyCubemaps(skyStack))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cubemap = session.TryPrepareTexture(sky, true, cache, cancellationToken, out _);
                if (cubemap is not { Dimension: ShaderPreviewTextureDimension.Cube })
                    throw new InvalidDataException($"Cannot load HDRI sky cubemap '{sky.EffectiveUniqueId}'.");
                renderer.AddHdrpSkyCubemap(sky.EffectiveUniqueId, cubemap);
            }
        }
        foreach (var (asset, linear, label) in Scene3DEnvironmentCoordinator.CollectPostFxTextures(environment))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texture = session.TryPrepareTexture(asset, linear, cache, cancellationToken, out _);
            if (texture == null)
                throw new InvalidDataException($"Cannot load {label} texture '{asset.EffectiveUniqueId}'.");
            renderer.SetPostFxTexture(asset, texture, linear);
        }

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
                Logger.Warning($"Skybox material preparation failed for '{environment.SkyboxMaterial.SourceFileName}#{environment.SkyboxMaterial.PathId}': {ex.GetType().Name}: {ex.Message}");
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
                    var reflTex = session.TryPrepareTexture(reflRef, linearColorSpace: linearColorSpace, cache, cancellationToken, out var reflFormat);
                    if (reflTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                    {
                        renderer.SetEnvironmentReflection(reflTex, reflFormat, isHdr: SceneReflectionProbes.IsHdrCubemap(reflFormat, reflTex));
                        hasReflections = true;
                    }
                    else
                        Logger.Warning($"Expected a reflection cubemap at '{reflRef.SourceFileName}#{reflRef.PathId}'.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"Cannot load reflection '{reflRef.SourceFileName}#{reflRef.PathId}': {ex.Message}");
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
                    var colorTex = session.TryPrepareTexture(lm.ColorLightmap, linearColorSpace: linearColorSpace, cache, cancellationToken, out var colorFormat, out int colorLightmapFormat);
                    if (colorTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                    {
                        continue;
                    }
                    var dirTex = lm.DirLightmap.IsValid
                        ? session.TryPrepareTexture(lm.DirLightmap, linearColorSpace: false, cache, cancellationToken, out _)
                        : null;
                    var maskTex = lm.ShadowMask.IsValid
                        ? session.TryPrepareTexture(lm.ShadowMask, linearColorSpace: false, cache, cancellationToken, out _)
                        : null;
                    renderer.AddLightmap(new Scene3DLightmapGpuEntry(lm.Index, colorTex, colorFormat, dirTex, maskTex, colorLightmapFormat));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"Cannot load lightmap {lm.Index}: {ex.Message}");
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
                    var cubeTex = session.TryPrepareTexture(probe.EffectiveTexture, linearColorSpace: linearColorSpace, cache, cancellationToken, out var cubeFormat);
                    if (cubeTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                    {
                        probeEntries.Add(SceneReflectionProbes.ConvertReflectionProbeToGpuEntry(probe, cubeTex, cubeFormat, out var bounds));
                        loadedProbeBounds.Add(bounds);
                    }
                    else
                        Logger.Warning($"Expected a cubemap for reflection probe {i}.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"Cannot load reflection probe {i}: {ex.Message}");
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

    private static void ApplyUrpFeatureMaterials(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Scene3DEnvironmentInfo? environment,
        IReadOnlyList<Scene3DRendererFeatureDescriptor>? features,
        ShaderPreviewSceneCache cache,
        Dictionary<(string MaterialId, bool EnableShadows), ShaderPreviewScene?> preparedFeatureMaterials,
        bool? projectLinearColorSpace,
        bool enableShadows,
        Scene3DCameraInfo targetCamera,
        CancellationToken cancellationToken)
    {
        if (features == null || features.Count == 0)
        {
            return;
        }

        for (int i = 0; i < features.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var feature = features[i];
            if (feature == null
                || !feature.IsActive
                || feature.Kind is not (Scene3DUrpFeatureKind.RenderObjects or Scene3DUrpFeatureKind.FullScreenPass)
                || !feature.OverrideMaterial.IsValid)
            {
                continue;
            }

            var matRef = feature.OverrideMaterial;
            var cacheKey = (matRef.EffectiveUniqueId, enableShadows);
            if (!preparedFeatureMaterials.TryGetValue(cacheKey, out var featureScene))
            {
                try
                {
                    var basePrepOpts = new Scene3DShaderPrepareOptions(EnableShadows: enableShadows)
                    {
                        ProjectLinearColorSpace = projectLinearColorSpace
                    };
                    var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(basePrepOpts, environment, targetCamera) ?? basePrepOpts;
                    var featureItem = new Scene3DRenderItem
                    {
                        Name = feature.Name,
                        MaterialName = feature.Name,
                        SourceFileName = matRef.SourceFileName,
                        MaterialSourceFileName = matRef.SourceFileName,
                        MaterialPathId = matRef.PathId,
                        MaterialAssetId = matRef.AssetUniqueId,
                        MeshIndex = -1
                    };
                    var prepared = session.TryPrepareMaterial(snapshot, featureItem, cache, cancellationToken, prepOpts);
                    if (prepared == null)
                    {
                        Logger.Warning($"URP renderer feature '{feature.Name}' override material '{matRef.EffectiveUniqueId}' returned no prepared shader scene.");
                    }
                    else if (!ShaderPreviewRenderer.SupportsSceneRendering(prepared.Scene, out string unsupportedReason))
                    {
                        Logger.Warning($"URP renderer feature '{feature.Name}' override shader '{prepared.Scene.ShaderName}' is incompatible with scene rendering: {unsupportedReason}");
                    }
                    else
                    {
                        featureScene = prepared.Scene;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"URP renderer feature '{feature.Name}' override material preparation failed for '{matRef.EffectiveUniqueId}': {ex.GetType().Name}: {ex.Message}");
                }
                preparedFeatureMaterials[cacheKey] = featureScene;
            }

            if (featureScene != null)
            {
                try
                {
                    renderer.SetUrpFeatureMaterial(
                        feature.OrderIndex,
                        featureScene,
                        bindBlitToCameraOpaque: feature.Kind == Scene3DUrpFeatureKind.FullScreenPass);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"URP renderer feature '{feature.Name}' failed to bind override material '{matRef.EffectiveUniqueId}': {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }

    private static void ApplyHdrpCustomPassMaterials(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Scene3DEnvironmentInfo? environment,
        IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? customPasses,
        ShaderPreviewSceneCache cache,
        Dictionary<(string MaterialId, bool EnableShadows), ShaderPreviewScene?> preparedFeatureMaterials,
        bool? projectLinearColorSpace,
        bool enableShadows,
        Scene3DCameraInfo targetCamera,
        CancellationToken cancellationToken)
    {
        renderer.ClearHdrpCustomPassMaterials();
        if (customPasses == null || customPasses.Count == 0)
        {
            return;
        }

        for (int i = 0; i < customPasses.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pass = customPasses[i];
            if (pass == null
                || !pass.IsActive
                || pass.SupportKind != Scene3DRendererFeatureSupportKind.Supported
                || !pass.FullScreenMaterial.IsValid)
            {
                continue;
            }

            var matRef = pass.FullScreenMaterial;
            var cacheKey = (matRef.EffectiveUniqueId, enableShadows);
            if (!preparedFeatureMaterials.TryGetValue(cacheKey, out var passScene))
            {
                try
                {
                    var basePrepOpts = new Scene3DShaderPrepareOptions(EnableShadows: enableShadows)
                    {
                        ProjectLinearColorSpace = projectLinearColorSpace
                    };
                    var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(basePrepOpts, environment, targetCamera) ?? basePrepOpts;
                    var passItem = new Scene3DRenderItem
                    {
                        Name = pass.Name,
                        MaterialName = pass.Name,
                        SourceFileName = matRef.SourceFileName,
                        MaterialSourceFileName = matRef.SourceFileName,
                        MaterialPathId = matRef.PathId,
                        MaterialAssetId = matRef.AssetUniqueId,
                        MeshIndex = -1
                    };
                    var prepared = session.TryPrepareMaterial(snapshot, passItem, cache, cancellationToken, prepOpts);
                    if (prepared == null)
                    {
                        Logger.Warning($"HDRP custom pass '{pass.Name}' material '{matRef.EffectiveUniqueId}' returned no prepared shader scene.");
                    }
                    else if (!ShaderPreviewRenderer.SupportsSceneRendering(prepared.Scene, out string unsupportedReason))
                    {
                        Logger.Warning($"HDRP custom pass '{pass.Name}' shader '{prepared.Scene.ShaderName}' is incompatible with scene rendering: {unsupportedReason}");
                    }
                    else
                    {
                        passScene = prepared.Scene;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"HDRP custom pass '{pass.Name}' material preparation failed for '{matRef.EffectiveUniqueId}': {ex.GetType().Name}: {ex.Message}");
                }
                preparedFeatureMaterials[cacheKey] = passScene;
            }

            if (passScene != null)
            {
                try
                {
                    renderer.SetHdrpCustomPassMaterial(pass.InjectionPoint, pass.OrderIndex, passScene);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"HDRP custom pass '{pass.Name}' failed to bind material '{matRef.EffectiveUniqueId}': {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }

    private static void UploadDecalProjectors(
        ShaderPreviewRenderer.SceneRenderer renderer,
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
                    string? decalUnsupportedReason = null;
                    if (decalScene != null && ShaderPreviewRenderer.SupportsSceneRendering(decalScene, out decalUnsupportedReason))
                    {
                        matKey = variants.ReserveKey();
                        renderer.AddMaterial(matKey, decalScene);
                    }
                    else
                    {
                        Logger.Warning(decalScene == null
                            ? $"Decal projector material '{proj.MaterialSourceFileName}#{proj.MaterialPathId}' produced no shader scene."
                            : $"Decal projector shader '{decalScene.ShaderName}' is incompatible with scene rendering: {decalUnsupportedReason}");
                        matKey = 0;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"Decal projector material preparation failed for '{proj.MaterialSourceFileName}#{proj.MaterialPathId}': {ex.GetType().Name}: {ex.Message}");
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
        ShaderPreviewRenderer.SceneRenderer renderer,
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
            if (prepared != null && (prepared.PrepackedSplit != null || (prepared.Vertices.Length > 0 && prepared.Indices.Length >= 3)))
            {
                SceneMeshPacking.UploadPreparedMesh(renderer, key, prepared);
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
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<string, SerializedFile> serializedFilesByName,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        HashSet<(int TextureIndex, bool Srgb)> uploaded,
        Dictionary<(int TextureIndex, bool Srgb), PreviewTextureFormat> uploadedFormats,
        Dictionary<int, Scene3DFallbackTextureMetadata> textureMeta,
        Dictionary<int, MaterialSamplerSettings> textureSamplers,
        Dictionary<int, NormalMapDescriptor> normalDescriptors,
        CancellationToken cancellationToken)
    {
        UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, item.TextureIndex, srgb: true, item.PreserveAlpha, isNormalMap: false, propertyName: "_BaseMap", shaderName: item.ShaderName, normalScale: 1f, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, item.NormalTextureIndex, srgb: false, preserveAlpha: false, isNormalMap: true, propertyName: "_BumpMap", shaderName: item.ShaderName, normalScale: item.NormalScale, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, item.MaskTextureIndex, srgb: false, preserveAlpha: false, isNormalMap: false, propertyName: "_MaskMap", shaderName: item.ShaderName, normalScale: 1f, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, item.EmissionTextureIndex, srgb: true, preserveAlpha: false, isNormalMap: false, propertyName: "_EmissionMap", shaderName: item.ShaderName, normalScale: 1f, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, item.DetailAlbedoTextureIndex, srgb: true, preserveAlpha: false, isNormalMap: false, propertyName: "_DetailAlbedoMap", shaderName: item.ShaderName, normalScale: 1f, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, item.DetailNormalTextureIndex, srgb: false, preserveAlpha: false, isNormalMap: true, propertyName: "_DetailNormalMap", shaderName: item.ShaderName, normalScale: item.DetailNormalScale, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
        UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, item.HeightTextureIndex, srgb: false, preserveAlpha: false, isNormalMap: false, propertyName: "_HeightMap", shaderName: item.ShaderName, normalScale: 1f, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
        if (item.HdrpLit is { Maps.Length: > 0 } hdrpLit)
        {
            for (int i = 0; i < hdrpLit.Maps.Length; i++)
            {
                var map = hdrpLit.Maps[i];
                bool isNormal = map.Property.Contains("Normal", StringComparison.OrdinalIgnoreCase)
                    || map.Property.Contains("Bump", StringComparison.OrdinalIgnoreCase);
                UploadSingleFallbackTexture(renderer, session, snapshot, serializedFilesByName, map.TextureIndex, srgb: map.Srgb, preserveAlpha: true, isNormalMap: isNormal, propertyName: map.Property, shaderName: item.ShaderName, normalScale: 1f, cache, uploaded, uploadedFormats, textureMeta, textureSamplers, normalDescriptors, cancellationToken);
            }
        }
    }

    private static Texture2D? TryResolveSourceTexture2D(
        Scene3DPreviewSnapshot snapshot,
        Dictionary<string, SerializedFile> serializedFilesByName,
        int textureIndex)
    {
        if (snapshot.DirectTexturesByIndex != null
            && snapshot.DirectTexturesByIndex.TryGetValue(textureIndex, out var directTex)
            && directTex != null)
        {
            return directTex;
        }

        var texRef = snapshot.UniqueTextures[textureIndex];
        if (!string.IsNullOrWhiteSpace(texRef.AssetUniqueId))
        {
            int hashIdx = texRef.AssetUniqueId.LastIndexOf('#');
            if (hashIdx > 0 && long.TryParse(texRef.AssetUniqueId.AsSpan(hashIdx + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            {
                var filePart = texRef.AssetUniqueId[..hashIdx];
                if ((serializedFilesByName.TryGetValue(filePart, out var sf)
                        || serializedFilesByName.TryGetValue(Path.GetFileName(filePart), out sf))
                    && sf.TryGetObject(pathId, out var obj)
                    && obj is Texture2D resolvedTex)
                {
                    return resolvedTex;
                }
            }
        }

        return null;
    }

    private static void ClassifyFallbackNormalDescriptor(
        Texture2D sourceTex2d,
        PreviewTextureFormat uploadedFormat,
        int textureIndex,
        string propertyName,
        string? shaderName,
        float normalScale,
        Dictionary<int, NormalMapDescriptor> normalDescriptors)
    {
        var fmt = sourceTex2d.m_TextureFormat;
        bool isRawDxt5 = fmt is TextureFormat.DXT5 or TextureFormat.DXT5Crunched;
        if (isRawDxt5)
        {
            if (uploadedFormat != PreviewTextureFormat.Bc3Unorm)
            {
                return;
            }

            using var rawSample = sourceTex2d.ConvertToImage(flip: false, unpackNormalMap: false);
            if (rawSample != null)
            {
                normalDescriptors[textureIndex] = NormalMapReconstruction.Classify(
                    fmt,
                    sourceTex2d.m_Name,
                    propertyName,
                    shaderName,
                    decodedBgraSample: rawSample.GetPixelSpan(),
                    normalScale: normalScale);
            }
            else
            {
                var fallbackDesc = NormalMapReconstruction.Classify(
                    fmt,
                    sourceTex2d.m_Name,
                    propertyName,
                    shaderName,
                    normalScale: normalScale);
                normalDescriptors[textureIndex] = fallbackDesc.Encoding == NormalMapEncoding.Dxt5nm
                    ? fallbackDesc with { Encoding = NormalMapEncoding.TangentRgb, ReconstructZ = false }
                    : fallbackDesc;
            }

            return;
        }

        normalDescriptors[textureIndex] = NormalMapReconstruction.Classify(
            fmt,
            sourceTex2d.m_Name,
            propertyName,
            shaderName,
            normalScale: normalScale);
    }

    private static void UploadSingleFallbackTexture(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<string, SerializedFile> serializedFilesByName,
        int textureIndex,
        bool srgb,
        bool preserveAlpha,
        bool isNormalMap,
        string propertyName,
        string? shaderName,
        float normalScale,
        ShaderPreviewSceneCache cache,
        HashSet<(int TextureIndex, bool Srgb)> uploaded,
        Dictionary<(int TextureIndex, bool Srgb), PreviewTextureFormat> uploadedFormats,
        Dictionary<int, Scene3DFallbackTextureMetadata> textureMeta,
        Dictionary<int, MaterialSamplerSettings> textureSamplers,
        Dictionary<int, NormalMapDescriptor> normalDescriptors,
        CancellationToken cancellationToken)
    {
        if (textureIndex < 0 || textureIndex >= snapshot.UniqueTextures.Count)
        {
            return;
        }

        bool alreadyUploaded = uploaded.Contains((textureIndex, srgb));
        if (alreadyUploaded)
        {
            if (isNormalMap
                && !normalDescriptors.ContainsKey(textureIndex)
                && uploadedFormats.TryGetValue((textureIndex, srgb), out var existingFormat))
            {
                var existingTex2d = TryResolveSourceTexture2D(snapshot, serializedFilesByName, textureIndex);
                if (existingTex2d != null)
                {
                    ClassifyFallbackNormalDescriptor(
                        existingTex2d, existingFormat, textureIndex, propertyName, shaderName, normalScale, normalDescriptors);
                }
            }

            return;
        }

        ShaderPreviewTexture? decoded = null;
        Texture2D? sourceTex2d = null;
        try
        {
            if (snapshot.DirectTexturesByIndex != null && snapshot.DirectTexturesByIndex.TryGetValue(textureIndex, out var directTex) && directTex != null)
            {
                sourceTex2d = directTex;
                decoded = ShaderPreviewService.ReadTexture(directTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: srgb, cache);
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
                        if ((serializedFilesByName.TryGetValue(filePart, out var sf)
                                || serializedFilesByName.TryGetValue(Path.GetFileName(filePart), out sf))
                            && sf.TryGetObject(pathId, out var obj)
                            && obj is Texture2D resolvedTex)
                        {
                            sourceTex2d = resolvedTex;
                        }
                        var assetRef = new Scene3DAssetRef(filePart, pathId, texRef.AssetUniqueId);
                        decoded = session.TryPrepareTexture(assetRef, linearColorSpace: srgb, cache, cancellationToken, out _);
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

        if (sourceTex2d != null)
        {
            var samplerSettings = MaterialSamplerSettings.FromTexture(sourceTex2d);
            if (samplerSettings.HasExplicitSettings)
            {
                textureSamplers[textureIndex] = samplerSettings;
                decoded = decoded with
                {
                    Filter = Math.Clamp(samplerSettings.FilterMode, 0, 2),
                    Wrap = Math.Clamp(samplerSettings.WrapU, 0, 3),
                    WrapV = Math.Clamp(samplerSettings.WrapV, 0, 3),
                    WrapW = Math.Clamp(samplerSettings.WrapW, 0, 3),
                    Anisotropy = Math.Clamp(samplerSettings.AnisoLevel, 1, 16),
                    MipBias = float.IsFinite(samplerSettings.MipBias) ? Math.Clamp(samplerSettings.MipBias, -16f, 16f) : 0f
                };
            }

            if (isNormalMap)
            {
                ClassifyFallbackNormalDescriptor(
                    sourceTex2d, decoded.Format, textureIndex, propertyName, shaderName, normalScale, normalDescriptors);
            }
        }

        renderer.UploadFallbackSceneTexture(textureIndex, decoded, srgb);
        uploaded.Add((textureIndex, srgb));
        uploadedFormats[(textureIndex, srgb)] = decoded.Format;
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

    private static FallbackPbrMaterialData EnrichFallbackMaterialData(
        FallbackPbrMaterialData data,
        Scene3DRenderItem item,
        Dictionary<int, MaterialSamplerSettings> textureSamplers,
        Dictionary<int, NormalMapDescriptor> normalDescriptors)
    {
        static MaterialSamplerSettings? ResolveSlotSampler(
            MaterialSamplerSettings? existing,
            int texIdx,
            Dictionary<int, MaterialSamplerSettings> samplers) =>
            existing is { HasExplicitSettings: true }
                ? existing
                : (texIdx >= 0 && samplers.TryGetValue(texIdx, out var found) ? found : existing);

        var baseSampler = ResolveSlotSampler(data.BaseSampler, item.TextureIndex, textureSamplers);
        var normalSampler = ResolveSlotSampler(data.NormalSampler, item.NormalTextureIndex, textureSamplers);
        var maskSampler = ResolveSlotSampler(data.MaskSampler, item.MaskTextureIndex, textureSamplers);
        var emissionSampler = ResolveSlotSampler(data.EmissionSampler, item.EmissionTextureIndex, textureSamplers);
        var detailAlbedoSampler = ResolveSlotSampler(data.DetailAlbedoSampler, item.DetailAlbedoTextureIndex, textureSamplers);
        var detailNormalSampler = ResolveSlotSampler(data.DetailNormalSampler, item.DetailNormalTextureIndex, textureSamplers);
        var heightSampler = ResolveSlotSampler(data.HeightSampler, item.HeightTextureIndex, textureSamplers);

        static NormalMapDescriptor? ResolveNormalDescriptor(
            NormalMapDescriptor? existing,
            int texIdx,
            Dictionary<int, NormalMapDescriptor> descriptors)
        {
            if (texIdx < 0 || !descriptors.TryGetValue(texIdx, out var found))
            {
                return existing;
            }

            if (existing == null)
            {
                return found;
            }

            var space = existing.Space == NormalMapSpace.ObjectSpace ? existing.Space : found.Space;
            var encoding = space == NormalMapSpace.ObjectSpace ? NormalMapEncoding.ObjectSpaceRgb : found.Encoding;
            var orientation = existing.VerticalOrientation == NormalMapVerticalOrientation.DirectXNegativeY
                ? existing.VerticalOrientation
                : found.VerticalOrientation;
            return found with
            {
                Encoding = encoding,
                Space = space,
                VerticalOrientation = orientation,
                ReconstructZ = space != NormalMapSpace.ObjectSpace && found.ReconstructZ,
                Scale = float.IsFinite(existing.Scale) ? existing.Scale : found.Scale
            };
        }

        var normalDesc = ResolveNormalDescriptor(data.NormalMapDescriptor, item.NormalTextureIndex, normalDescriptors);
        var detailNormalDesc = ResolveNormalDescriptor(data.DetailNormalMapDescriptor, item.DetailNormalTextureIndex, normalDescriptors);

        int wrapU = data.WrapU >= 0 ? data.WrapU : (baseSampler is { HasExplicitSettings: true, WrapU: >= 0 } ? baseSampler.WrapU : -1);
        int wrapV = data.WrapV >= 0 ? data.WrapV : (baseSampler is { HasExplicitSettings: true, WrapV: >= 0 } ? baseSampler.WrapV : -1);

        return data with
        {
            WrapU = wrapU,
            WrapV = wrapV,
            BaseSampler = baseSampler,
            NormalSampler = normalSampler,
            MaskSampler = maskSampler,
            EmissionSampler = emissionSampler,
            DetailAlbedoSampler = detailAlbedoSampler,
            DetailNormalSampler = detailNormalSampler,
            HeightSampler = heightSampler,
            NormalMapDescriptor = normalDesc,
            DetailNormalMapDescriptor = detailNormalDesc
        };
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
        var sceneCam = FindActiveSceneCamera(snapshot);
        if (sceneCam != null)
        {
            return BuildVisualCameraSettingsFromSceneCamera(sceneCam);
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
        if (environment?.ShadowSettings is { CascadeCount: > 0 } shadowSettings)
        {
            return shadowSettings.CascadeCount;
        }
        return 1;
    }

    private static string ResolveTonemappingMode(Scene3DEnvironmentInfo? environment, Vector3 eyeUnity, Scene3DCameraInfo? camera = null)
    {
        if (environment?.HdrpVolumes != null)
        {
            var evaluatedHdrp = HdrpVolumeSettings.Evaluate(environment.HdrpVolumes, eyeUnity, camera);
            return evaluatedHdrp.TonemappingMode.ToString();
        }
        if (environment?.CameraVolumes != null)
        {
            var evaluated = environment.EvaluateCameraColor(eyeUnity, camera);
            if (evaluated.HasValue)
            {
                return evaluated.Value.Tonemapping.ToString();
            }
        }
        return "ACES";
    }

    private static void ApplyRequestPostFxOverrides(ShaderPreviewRenderer.SceneRenderer renderer, VisualCaptureRequest request)
    {
        renderer.SetPostFxIsolationMask(request.PostFxIsolationMask ?? PostFxIsolationMask.All);
        renderer.SetAdvancedPostFxState(request.EvaluatedAdvancedPostFxOverride);
    }

    internal static Scene3DCameraInfo ApplyInspectionGrading(
        Scene3DCameraInfo camera, Scene3DEnvironmentInfo? environment)
    {
        if (camera.Source.IsValid || camera.Grading.HasValue || !camera.RenderPostProcessing
            || environment?.HdrpVolumes != null || IsHdrpPipeline(environment))
            return camera;

        return environment?.CameraVolumes?.InspectionGrading is { } inspectionGrading
            ? camera with { Grading = inspectionGrading }
            : camera;
    }

    internal static Scene3DCameraInfo ApplyCaptureGrading(
        Scene3DCameraInfo camera, Scene3DEnvironmentInfo? environment, VisualCaptureRequest request)
    {
        if (camera.Source.IsValid || camera.Grading.HasValue || !camera.RenderPostProcessing
            || environment?.HdrpVolumes != null || IsHdrpPipeline(environment))
            return camera;

        if (request.AdvancedPostFxOverride is { HasAnyOverride: true } volume && (uint)volume.Layer < 32u)
        {
            var overrideGrading = environment?.CameraVolumes?.InspectionGrading ?? new Scene3DCameraGrading(1u << volume.Layer, null);
            return camera with { Grading = overrideGrading };
        }

        return ApplyInspectionGrading(camera, environment);
    }

    internal static Scene3DEnvironmentInfo? ApplyCaptureVolume(Scene3DEnvironmentInfo? environment, VisualCaptureRequest request)
    {
        if (request.AdvancedPostFxOverride is not { HasAnyOverride: true } volume)
            return environment;
        if (request.EvaluatedAdvancedPostFxOverride.HasValue)
            throw new ArgumentException("A capture cannot specify both a volume and an already evaluated post-processing state.", nameof(request));
        if ((uint)volume.Layer >= 32u)
            throw new ArgumentOutOfRangeException(nameof(request), "The capture volume layer must be a Unity layer from 0 to 31.");

        // Add the requested profile before texture discovery. Both the color and spatial
        // evaluators then apply the same priority, camera mask, distance and parameter weights.
        environment ??= new Scene3DEnvironmentInfo();
        if (environment.HdrpVolumes != null || IsHdrpPipeline(environment))
        {
            var stack = environment.HdrpVolumes ?? new Scene3DHdrpVolumeStack(null, [], DefaultVolumeLayerMask: 1u << volume.Layer);
            return environment.WithVolumeStacks(environment.CameraVolumes, stack with
            {
                Volumes = [.. stack.Volumes, ConvertCaptureVolumeToHdrp(volume)]
            });
        }

        var cameraStack = environment.CameraVolumes ?? new Scene3DCameraVolumeStack(
            HdrGrading: true, InspectionGrading: new Scene3DCameraGrading(1u << volume.Layer, null), Volumes: []);
        return environment.WithVolumeStacks(cameraStack with { Volumes = [.. cameraStack.Volumes, volume] }, environment.HdrpVolumes);
    }

    private static Scene3DHdrpVolume ConvertCaptureVolumeToHdrp(Scene3DColorVolume v)
    {
        var exposure = v.Exposure is { HasAnyOverride: true } e ? new Scene3DHdrpExposureOverride(
            Mode: e.IsAutoExposure switch
            {
                true => Scene3DHdrpExposureMode.AutomaticHistogram,
                false => Scene3DHdrpExposureMode.Fixed,
                null => null
            },
            Compensation: e.KeyValue is { } key && key > 0f ? -MathF.Log2(key) : null,
            LimitMin: e.MinLuminance, LimitMax: e.MaxLuminance,
            AdaptationMode: e.AdaptationMode, AdaptationSpeedDarkToLight: e.SpeedUp, AdaptationSpeedLightToDark: e.SpeedDown,
            HistogramLowPercent: e.Filtering?.X, HistogramHighPercent: e.Filtering?.Y)
        {
            WeightTextureMask = e.WeightTextureMask, LuminanceSource = e.LuminanceSource,
            HistogramUseCurveRemapping = e.HistogramUseCurveRemapping, CenterAroundExposureTarget = e.CenterAroundExposureTarget
        } : null;
        var bloom = v.Bloom is { HasAnyOverride: true } b ? new Scene3DHdrpBloomOverride(
            b.Threshold, b.Enabled == false ? 0f : b.Intensity, b.Scatter, b.TintLinear, b.Enabled == false ? 0f : b.DirtIntensity)
        {
            DirtTexture = b.DirtTexture, HighQualityFiltering = b.HighQualityFiltering,
            SoftKnee = b.SoftKnee, Diffusion = b.Diffusion, AnamorphicRatio = b.AnamorphicRatio
        } : null;
        var vignette = v.Vignette is { HasAnyOverride: true } vg ? new Scene3DHdrpVignetteOverride(
            vg.Mode, vg.ColorLinear, vg.Center, vg.Enabled == false ? 0f : vg.Intensity,
            vg.Smoothness, vg.Roundness, vg.Rounded, vg.Enabled == false ? 0f : vg.Opacity)
        {
            MaskTexture = vg.MaskTexture
        } : null;
        var fog = v.Fog is { HasAnyOverride: true } f ? new Scene3DHdrpFogOverride(
            f.Enabled, f.ColorMode, f.ColorLinear, f.TintLinear, f.MaxFogDistance,
            BaseHeight: f.BaseHeight, MaximumHeight: f.MaximumHeight, MeanFreePath: f.MeanFreePath, EnableVolumetricFog: f.EnableVolumetricFog)
        {
            AlbedoLinear = f.AlbedoLinear, Anisotropy = f.Anisotropy, DepthExtent = f.DepthExtent,
            SliceDistributionUniformity = f.SliceDistributionUniformity, GlobalLightProbeDimmer = f.GlobalLightProbeDimmer
        } : null;
        var ao = v.AmbientOcclusion is { HasAnyOverride: true } a ? new Scene3DHdrpAoOverride(
            a.Enabled == false ? 0f : a.Intensity, a.DirectLightingStrength, a.Radius, a.SpecularOcclusion, a.StepCount, a.MaximumRadiusInPixels)
        {
            Source = a.Source, Quality = a.Quality, Downsample = a.Downsample
        } : null;
        return new Scene3DHdrpVolume(v.IsGlobal, v.Priority, v.Weight, v.BlendDistance, v.Layer, v.Colliders,
            Exposure: exposure,
            Tonemapping: v.Tonemapping.HasValue || v.TonemappingCustom.HasValue
                ? new Scene3DHdrpTonemappingOverride((Scene3DHdrpTonemappingMode?)v.Tonemapping) { CustomParams = v.TonemappingCustom }
                : null,
            ColorAdjustments: new Scene3DHdrpColorAdjustmentsOverride(v.PostExposure, v.Contrast, v.ColorFilter, v.HueShift, v.Saturation),
            Bloom: bloom, Vignette: vignette, AmbientOcclusion: ao, Fog: fog)
        {
            WhiteBalance = v.WhiteBalance, LiftGammaGain = v.LiftGammaGain, ShadowsMidtonesHighlights = v.ShadowsMidtonesHighlights,
            ColorCurves = v.ColorCurves, ChannelMixer = v.ChannelMixer, ColorLookup = v.ColorLookup,
            SplitToning = v.SplitToning, PaniniProjection = v.PaniniProjection, DepthOfField = v.DepthOfField,
            MotionBlur = v.MotionBlur, ChromaticAberration = v.ChromaticAberration, LensDistortion = v.LensDistortion,
            FilmGrain = v.FilmGrain, StopNaN = v.StopNaN, Dithering = v.Dithering,
            ScreenSpaceReflection = v.ScreenSpaceReflection is { HasAnyOverride: true } s
                ? new Scene3DHdrpSsrOverride(s.Enabled, s.Algorithm, s.MinSmoothness, s.SmoothnessFadeStart, s.MaxRaySteps, s.ScreenFadeDistance, s.ObjectThickness)
                {
                    MaxRayDistance = s.MaxRayDistance, Intensity = s.Intensity, ReflectSky = s.ReflectSky
                }
                : null
        };
    }

    private static VisualHdrBuffer? BuildCapturedPreTonemapHdrBuffer(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderFrame frame,
        bool capturePreTonemapHdr,
        Half[]? prePostProcessingOverride = null)
    {
        if (capturePreTonemapHdr)
        {
            var preTonemapPixels = renderer.CapturePreTonemapHdrCopy(frame.Width, frame.Height)
                ?? throw new InvalidOperationException("The renderer did not capture this frame before tonemapping.");
            var exposureState = frame.IsPreExposedHdr
                ? VisualHdrExposureState.PreExposed
                : VisualHdrExposureState.SceneReferredUnexposed;
            return new VisualHdrBuffer(
                frame.Width,
                frame.Height,
                rgba16: preTonemapPixels,
                exposureState: exposureState,
                stage: VisualHdrStage.PreTonemapping);
        }
        return BuildPreTonemapHdrBuffer(frame, prePostProcessingOverride);
    }

    private static VisualRenderTargetFormat BuildRenderTargetFormat(bool captureHdrPixels) =>
        new(
            ColorFormat: captureHdrPixels ? "Rgba16Float+Rgba8Unorm" : "Rgba8Unorm",
            DepthFormat: "Depth32Float",
            OutputEncoding: "sRGB");

    private static bool? TryResolveProjectLinearColorSpace(
        IReadOnlyList<SerializedFile> files,
        Scene3DEnvironmentInfo? environment)
    {
        if (IsHdrpPipeline(environment))
        {
            return true;
        }

        if (string.Equals(environment?.PipelineDescriptor?.ColorSpace, "Linear", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(environment?.PipelineDescriptor?.ColorSpace, "Gamma", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (int f = 0; f < files.Count; f++)
        {
            var objects = files[f].SnapshotObjects();
            for (int i = 0; i < objects.Length; i++)
            {
                if (objects[i] is PlayerSettings settings && settings.m_ActiveColorSpace is 0 or 1)
                {
                    return settings.m_ActiveColorSpace == 1;
                }
            }
        }

        return null;
    }

    private static VisualHdrBuffer? BuildPreTonemapHdrBuffer(Scene3DShaderFrame frame, Half[]? prePostProcessingOverride = null)
    {
        if ((prePostProcessingOverride ?? frame.PrePostProcessingHdrRgba) is not { } prePostHdr)
        {
            return null;
        }

        var exposureState = frame.IsPreExposedHdr
            ? VisualHdrExposureState.PreExposed
            : VisualHdrExposureState.SceneReferredUnexposed;
        return new VisualHdrBuffer(
            frame.Width,
            frame.Height,
            rgba16: prePostHdr,
            exposureState: exposureState,
            stage: VisualHdrStage.PrePostProcessing);
    }

    private static VisualHdrBuffer? ResolveReferencePreTonemapHdr(
        VisualReferenceMetadata reference,
        VisualHdrBuffer? explicitBuffer)
    {
        if (explicitBuffer != null)
        {
            return explicitBuffer;
        }

        if (string.IsNullOrWhiteSpace(reference.PreTonemapHdrPath))
        {
            return null;
        }

        string candidatePath = reference.PreTonemapHdrPath;
        if (!Path.IsPathRooted(candidatePath) && !string.IsNullOrWhiteSpace(reference.ReferenceImagePath))
        {
            string? refDir = Path.GetDirectoryName(Path.GetFullPath(reference.ReferenceImagePath));
            if (!string.IsNullOrEmpty(refDir))
            {
                candidatePath = Path.Combine(refDir, candidatePath);
            }
        }

        if (!File.Exists(candidatePath))
        {
            return null;
        }

        return VisualHdrCodec.LoadExr(
            candidatePath,
            exposureState: reference.PreTonemapExposureState ?? VisualHdrExposureState.Unknown,
            stage: VisualHdrStage.PrePostProcessing);
    }

    private static VisualHdrComparisonReport SaveHdrComparisonArtifacts(
        VisualHdrComparisonReport report,
        VisualReferenceMetadata reference,
        VisualHdrBuffer referenceHdr,
        VisualHdrBuffer actualHdr,
        string artifactOutputDir)
    {
        Directory.CreateDirectory(artifactOutputDir);
        string actualHdrPath = Path.Combine(artifactOutputDir, "actual" + VisualHdrCodec.PreTonemapSidecarSuffix);
        string logLumDiffPath = Path.Combine(artifactOutputDir, "diff-hdr-loglum.png");
        string hiMaskDiffPath = Path.Combine(artifactOutputDir, "diff-hdr-highlights.png");

        VisualHdrCodec.SaveExr(actualHdrPath, actualHdr);
        VisualPngCodec.SaveRgba8(logLumDiffPath, VisualImageMetrics.GenerateHdrLogLuminanceDiffMap(referenceHdr, actualHdr));
        VisualPngCodec.SaveRgba8(hiMaskDiffPath, VisualImageMetrics.GenerateHdrHighlightMaskDiffMap(referenceHdr, actualHdr));

        return report with
        {
            ReferenceHdrPath = reference.PreTonemapHdrPath ?? report.ReferenceHdrPath,
            ActualHdrPath = actualHdrPath,
            LogLuminanceDiffImagePath = logLumDiffPath,
            HighlightMaskDiffImagePath = hiMaskDiffPath
        };
    }

    private static void SaveCaptureArtifactIfRequested(
        VisualImageBuffer image,
        VisualHdrBuffer? preTonemapHdr,
        string? outputDir)
    {
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
            VisualPngCodec.SaveRgba8(Path.Combine(outputDir, "actual.png"), image);
            if (preTonemapHdr != null)
            {
                VisualHdrCodec.SaveExr(
                    Path.Combine(outputDir, "actual" + VisualHdrCodec.PreTonemapSidecarSuffix),
                    preTonemapHdr);
            }
        }
    }

    private static void SaveDiagnosticArtifactIfRequested(
        VisualImageBuffer image,
        Scene3DDiagnosticBufferMode mode,
        string? outputDir,
        VisualHdrBuffer? preTonemapHdr = null)
    {
        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
            VisualPngCodec.SaveRgba8(Path.Combine(outputDir, $"diag-{mode}.png"), image);
            if (preTonemapHdr != null)
            {
                VisualHdrCodec.SaveExr(
                    Path.Combine(outputDir, $"diag-{mode}" + VisualHdrCodec.PreTonemapSidecarSuffix),
                    preTonemapHdr);
            }
        }
    }

    private sealed record RealMaterialAttributionInfo(
        string ShaderName,
        string RenderPipeline,
        IReadOnlyList<string> Keywords,
        string PassName,
        int PassIndex,
        string LightMode,
        int RenderQueue,
        IReadOnlyList<(string SlotName, string? AssetCacheKey)> TextureSlots,
        ShaderExecutionMode ExecutionMode,
        string SourceIrFormat,
        string TargetBackend,
        string FallbackReason,
        IReadOnlyList<ShaderVariantIncompatibility> Incompatibilities);

    private static string ResolveEnvironmentPipelineLabel(Scene3DEnvironmentInfo? environment)
    {
        switch (environment?.PipelineDescriptor?.Family)
        {
            case RenderPipelineFamily.Hdrp:
                return "HDRP";
            case RenderPipelineFamily.Lwrp:
                return "LWRP";
            case RenderPipelineFamily.Urp:
                return "URP";
            case RenderPipelineFamily.BuiltIn:
                return "Built-in";
            case RenderPipelineFamily.CustomSrp:
                return "Custom SRP";
        }
        if (IsHdrpPipeline(environment))
        {
            return "HDRP";
        }
        if (string.Equals(environment?.ActiveRenderPipeline, "Built-in", StringComparison.OrdinalIgnoreCase)
            || string.Equals(environment?.ActiveRenderPipeline, "BuiltIn", StringComparison.OrdinalIgnoreCase)
            || string.Equals(environment?.CameraVolumes?.PipelineFamilyName, "Built-in", StringComparison.OrdinalIgnoreCase)
            || string.Equals(environment?.CameraVolumes?.PipelineFamilyName, "BuiltIn", StringComparison.OrdinalIgnoreCase))
        {
            return "Built-in";
        }
        if (string.Equals(environment?.ActiveRenderPipeline, "LWRP", StringComparison.OrdinalIgnoreCase)
            || (environment?.ActiveRenderPipeline?.Contains("Lightweight", StringComparison.OrdinalIgnoreCase) == true))
        {
            return "LWRP";
        }
        if (environment?.UsesUniversalPipeline == true
            || string.Equals(environment?.ActiveRenderPipeline, "URP", StringComparison.OrdinalIgnoreCase)
            || (environment?.ActiveRenderPipeline?.Contains("Universal", StringComparison.OrdinalIgnoreCase) == true))
        {
            return "URP";
        }
        return "Built-in";
    }

    private static string FormatPipelineKind(Pipelines.RenderPipelineKind kind) =>
        kind switch
        {
            Pipelines.RenderPipelineKind.Hdrp => "HDRP",
            Pipelines.RenderPipelineKind.Urp => "URP",
            _ => "Built-in"
        };

    private static Dictionary<string, SerializedFile> BuildSerializedFileLookup(IReadOnlyList<SerializedFile> files)
    {
        var map = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.IsNullOrWhiteSpace(sf.fileName))
            {
                map.TryAdd(sf.fileName, sf);
            }
            if (!string.IsNullOrWhiteSpace(sf.originalPath))
            {
                map.TryAdd(Path.GetFileName(sf.originalPath), sf);
            }
        }
        return map;
    }

    private static Material? ResolveMaterialObject(
        Dictionary<string, SerializedFile> filesByName,
        Dictionary<(string FileName, long PathId), Material?> cache,
        string materialSourceFileName,
        string fallbackSourceFileName,
        long materialPathId)
    {
        if (materialPathId == 0)
        {
            return null;
        }

        string fileName = !string.IsNullOrWhiteSpace(materialSourceFileName)
            ? materialSourceFileName
            : fallbackSourceFileName;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var key = (fileName, materialPathId);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        Material? resolved = null;
        if ((filesByName.TryGetValue(fileName, out var sf)
                || filesByName.TryGetValue(Path.GetFileName(fileName), out sf))
            && sf.TryGetObject(materialPathId, out var obj)
            && obj is Material mat)
        {
            resolved = mat;
        }

        cache[key] = resolved;
        return resolved;
    }

    private static long ResolveShaderPathId(Material? material)
    {
        if (material == null)
        {
            return 0;
        }
        try
        {
            return material.m_Shader.TryGet(out var shader) && shader != null
                ? shader.m_PathID
                : material.m_Shader.m_PathID;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return material.m_Shader.m_PathID;
        }
    }

    private static Dictionary<string, (long PathId, string Name)> BuildMaterialTextureLookup(Material? material)
    {
        var map = new Dictionary<string, (long PathId, string Name)>(StringComparer.Ordinal);
        var texEnvs = material?.m_SavedProperties?.m_TexEnvs;
        if (texEnvs == null)
        {
            return map;
        }

        for (int i = 0; i < texEnvs.Length; i++)
        {
            string slotName = texEnvs[i].Key;
            var texPtr = texEnvs[i].Value?.m_Texture;
            if (string.IsNullOrEmpty(slotName) || texPtr == null)
            {
                continue;
            }

            long pathId = texPtr.m_PathID;
            string name = string.Empty;
            try
            {
                if (texPtr.TryGet(out var unityTex) && unityTex != null)
                {
                    pathId = unityTex.m_PathID;
                    name = unityTex.m_Name ?? string.Empty;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warning($"Failed to resolve material texture slot '{slotName}' (PathID {pathId}) for attribution: {ex.GetType().Name}: {ex.Message}");
            }

            map.TryAdd(slotName, (pathId, name));
        }

        return map;
    }

    private static RealMaterialAttributionInfo ExtractRealMaterialAttributionInfo(ShaderPreviewScene scene, ShaderPreviewBackendKind backendKind)
    {
        ShaderPreviewDraw? firstDraw = null;
        int firstDrawIndex = -1;
        ShaderPreviewDraw? preferredDraw = null;
        int preferredDrawIndex = -1;
        int drawIndex = 0;

        for (int i = 0; i < scene.Operations.Count; i++)
        {
            if (scene.Operations[i] is not ShaderPreviewDraw drawOp)
            {
                continue;
            }

            if (firstDraw == null)
            {
                firstDraw = drawOp;
                firstDrawIndex = drawIndex;
            }

            if (preferredDraw == null && IsPrimaryColorLightMode(drawOp.Pass.LightMode))
            {
                preferredDraw = drawOp;
                preferredDrawIndex = drawIndex;
            }

            drawIndex++;
        }

        var selectedDraw = preferredDraw ?? firstDraw;
        int selectedIndex = preferredDraw != null ? preferredDrawIndex : firstDrawIndex;
        var keywords = selectedDraw != null && selectedDraw.Pass.Keywords.Count > 0
            ? selectedDraw.Pass.Keywords.ToArray()
            : Array.Empty<string>();
        string passName = selectedDraw != null
            ? (!string.IsNullOrWhiteSpace(selectedDraw.Pass.PassName) ? selectedDraw.Pass.PassName : selectedDraw.Pass.LightMode)
            : string.Empty;
        string lightMode = selectedDraw?.Pass.LightMode ?? string.Empty;

        var textureSlots = scene.Textures.Count == 0
            ? (IReadOnlyList<(string SlotName, string? AssetCacheKey)>)Array.Empty<(string SlotName, string? AssetCacheKey)>()
            : scene.Textures
                .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                .Select(static kv => (kv.Key, kv.Value.AssetCacheKey))
                .ToArray();

        string sourceIrFormat = string.Empty;
        if (selectedDraw != null)
        {
            sourceIrFormat = AssetStudio.Avalonia.Services.Shaders.Preparation.CompatibilityAndFallbackStage.TryDetectStageIrLabel(selectedDraw.Pass.Fragment.Bytecode)
                ?? AssetStudio.Avalonia.Services.Shaders.Preparation.CompatibilityAndFallbackStage.TryDetectStageIrLabel(selectedDraw.Pass.Vertex.Bytecode)
                ?? string.Empty;
        }
        bool isNativeBackendIr = (backendKind == ShaderPreviewBackendKind.Direct3D11 && sourceIrFormat == "DXBC")
            || (backendKind == ShaderPreviewBackendKind.Vulkan && sourceIrFormat == "SPIR-V")
            || (backendKind == ShaderPreviewBackendKind.OpenGL && sourceIrFormat is "GLSL" or "GLSL-ES");
        var executionMode = scene.ExecutionMode;
        if (executionMode == ShaderExecutionMode.OriginalNative && !string.IsNullOrEmpty(sourceIrFormat) && !isNativeBackendIr)
        {
            executionMode = ShaderExecutionMode.CompatibleTranslation;
        }

        var incompatibilities = new List<ShaderVariantIncompatibility>();
        for (int i = 0; i < scene.VariantDiagnostics.Count; i++)
        {
            var diagIncomps = scene.VariantDiagnostics[i].Incompatibilities;
            if (diagIncomps.Count > 0)
            {
                incompatibilities.AddRange(diagIncomps);
            }
        }
        string fallbackReason = scene.FallbackReason
            ?? (scene.FallbackNotes.Count > 0 ? string.Join("; ", scene.FallbackNotes) : string.Empty);

        return new RealMaterialAttributionInfo(
            ShaderName: scene.ShaderName,
            RenderPipeline: FormatPipelineKind(scene.PipelineKind),
            Keywords: keywords,
            PassName: passName,
            PassIndex: selectedIndex,
            LightMode: lightMode,
            RenderQueue: scene.RenderQueue,
            TextureSlots: textureSlots,
            ExecutionMode: executionMode,
            SourceIrFormat: sourceIrFormat,
            TargetBackend: backendKind.ToString(),
            FallbackReason: fallbackReason,
            Incompatibilities: incompatibilities.Count == 0 ? Array.Empty<ShaderVariantIncompatibility>() : incompatibilities);
    }

    private static bool IsPrimaryColorLightMode(string lightMode) =>
        string.Equals(lightMode, "ForwardBase", StringComparison.OrdinalIgnoreCase)
        || string.Equals(lightMode, "UniversalForward", StringComparison.OrdinalIgnoreCase)
        || string.Equals(lightMode, "UniversalForwardOnly", StringComparison.OrdinalIgnoreCase)
        || string.Equals(lightMode, "Forward", StringComparison.OrdinalIgnoreCase)
        || string.Equals(lightMode, "GBuffer", StringComparison.OrdinalIgnoreCase)
        || string.Equals(lightMode, "ForwardOnly", StringComparison.OrdinalIgnoreCase)
        || string.Equals(lightMode, "Always", StringComparison.OrdinalIgnoreCase);

    private static Scene3DDrawAttribution BuildBundleDrawAttribution(
        Scene3DRenderItem item,
        int materialKey,
        bool usedRealShader,
        bool isLightmapped,
        bool hasDirLightmap,
        bool hasShadowMask,
        int variantFogMode,
        bool enableShadows,
        bool enableAdditionalLights,
        string defaultPipelineLabel,
        string targetBackend,
        string fallbackReason,
        IReadOnlyList<ShaderVariantIncompatibility>? fallbackIncompatibilities,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<string, SerializedFile> filesByName,
        Dictionary<(string FileName, long PathId), Material?> materialCache,
        Dictionary<int, RealMaterialAttributionInfo> realMaterialAttributions,
        Dictionary<int, FallbackPbrMaterialData> fallbackAttributionData)
    {
        var material = ResolveMaterialObject(filesByName, materialCache, item.MaterialSourceFileName, item.SourceFileName, item.MaterialPathId);
        long shaderPathId = ResolveShaderPathId(material);
        var materialTexLookup = BuildMaterialTextureLookup(material);

        if (usedRealShader && realMaterialAttributions.TryGetValue(materialKey, out var realInfo))
        {
            var textures = realInfo.TextureSlots.Count == 0
                ? (IReadOnlyList<Scene3DTextureBindingAttribution>)Array.Empty<Scene3DTextureBindingAttribution>()
                : BuildRealTextureAttributions(realInfo.TextureSlots, materialTexLookup);
            string variantKey =
                $"mat:{materialKey}|lm:{(isLightmapped ? 1 : 0)}|dir:{(hasDirLightmap ? 1 : 0)}|sm:{(hasShadowMask ? 1 : 0)}|fog:{variantFogMode}|sh:{(enableShadows ? 1 : 0)}|al:{(enableAdditionalLights ? 1 : 0)}";

            return new Scene3DDrawAttribution(
                ItemIndex: item.Index,
                GameObjectName: item.Name,
                GameObjectPathId: item.GameObjectPathId,
                HierarchyPath: item.HierarchyPath,
                SourceFileName: item.SourceFileName,
                MaterialKey: materialKey,
                MaterialName: item.MaterialName,
                MaterialPathId: item.MaterialPathId,
                MaterialSourceFileName: item.MaterialSourceFileName,
                IsFallbackPbr: false,
                Textures: textures,
                ShaderName: !string.IsNullOrWhiteSpace(realInfo.ShaderName) ? realInfo.ShaderName : item.ShaderName,
                ShaderPathId: shaderPathId,
                RenderPipeline: realInfo.RenderPipeline,
                VariantKey: variantKey,
                Keywords: realInfo.Keywords,
                Defines: Array.Empty<string>(),
                PassName: realInfo.PassName,
                PassIndex: realInfo.PassIndex,
                LightMode: realInfo.LightMode,
                RenderQueue: realInfo.RenderQueue,
                ExecutionMode: realInfo.ExecutionMode,
                SourceIrFormat: realInfo.SourceIrFormat,
                TargetBackend: realInfo.TargetBackend,
                FallbackReason: realInfo.FallbackReason,
                Incompatibilities: realInfo.Incompatibilities);
        }

        fallbackAttributionData.TryGetValue(materialKey, out var fallbackData);
        var fallbackTextures = BuildFallbackTextureAttributions(fallbackData, snapshot, materialTexLookup);
        string fallbackShaderName = !string.IsNullOrWhiteSpace(item.ShaderName)
            ? item.ShaderName
            : "AssetStudio/FallbackPbr";

        return new Scene3DDrawAttribution(
            ItemIndex: item.Index,
            GameObjectName: item.Name,
            GameObjectPathId: item.GameObjectPathId,
            HierarchyPath: item.HierarchyPath,
            SourceFileName: item.SourceFileName,
            MaterialKey: materialKey,
            MaterialName: item.MaterialName,
            MaterialPathId: item.MaterialPathId,
            MaterialSourceFileName: item.MaterialSourceFileName,
            IsFallbackPbr: true,
            Textures: fallbackTextures,
            ShaderName: fallbackShaderName,
            ShaderPathId: shaderPathId,
            RenderPipeline: defaultPipelineLabel,
            VariantKey: "fallback-pbr",
            Keywords: Array.Empty<string>(),
            Defines: Array.Empty<string>(),
            PassName: "FallbackPbr",
            PassIndex: 0,
            LightMode: "ForwardBase",
            RenderQueue: fallbackData?.RenderQueue ?? (item.AlphaMode == 2 ? 3000 : (item.AlphaMode == 1 ? 2450 : 2000)),
            ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
            SourceIrFormat: string.Empty,
            TargetBackend: targetBackend,
            FallbackReason: fallbackReason,
            Incompatibilities: fallbackIncompatibilities);
    }

    private static IReadOnlyList<Scene3DTextureBindingAttribution> BuildRealTextureAttributions(
        IReadOnlyList<(string SlotName, string? AssetCacheKey)> textureSlots,
        Dictionary<string, (long PathId, string Name)> materialTexLookup)
    {
        var list = new Scene3DTextureBindingAttribution[textureSlots.Count];
        for (int i = 0; i < textureSlots.Count; i++)
        {
            var (slotName, assetCacheKey) = textureSlots[i];
            long pathId = 0;
            string texName = !string.IsNullOrWhiteSpace(assetCacheKey) ? assetCacheKey : slotName;
            if (materialTexLookup.TryGetValue(slotName, out var matTex))
            {
                pathId = matTex.PathId;
                if (!string.IsNullOrWhiteSpace(matTex.Name))
                {
                    texName = matTex.Name;
                }
            }
            list[i] = new Scene3DTextureBindingAttribution(slotName, texName, pathId, assetCacheKey);
        }
        return list;
    }

    private static IReadOnlyList<Scene3DTextureBindingAttribution> BuildFallbackTextureAttributions(
        FallbackPbrMaterialData? fallbackData,
        Scene3DPreviewSnapshot? snapshot,
        Dictionary<string, (long PathId, string Name)>? materialTexLookup)
    {
        if (fallbackData == null)
        {
            return Array.Empty<Scene3DTextureBindingAttribution>();
        }

        var list = new List<Scene3DTextureBindingAttribution>(4 + fallbackData.HdrpMaps.Length);
        AddFallbackTextureBinding(list, "_BaseMap", fallbackData.BaseMap, fallbackData.BaseMapTextureIndex, snapshot, materialTexLookup);
        AddFallbackTextureBinding(list, "_BumpMap", fallbackData.NormalMap, fallbackData.NormalMapTextureIndex, snapshot, materialTexLookup);
        AddFallbackTextureBinding(list, "_MaskMap", fallbackData.MaskMap, fallbackData.MaskMapTextureIndex, snapshot, materialTexLookup);
        AddFallbackTextureBinding(list, "_EmissionMap", fallbackData.EmissionMap, fallbackData.EmissionMapTextureIndex, snapshot, materialTexLookup);
        for (int i = 0; i < fallbackData.HdrpMaps.Length; i++)
        {
            var entry = fallbackData.HdrpMaps[i];
            AddFallbackTextureBinding(list, $"_HdrpMap_{entry.Slot}", entry.Texture, entry.TextureIndex, snapshot, materialTexLookup);
        }
        return list.Count == 0 ? Array.Empty<Scene3DTextureBindingAttribution>() : list;
    }

    private static void AddFallbackTextureBinding(
        List<Scene3DTextureBindingAttribution> destination,
        string slotName,
        ShaderPreviewTexture? texture,
        int textureIndex,
        Scene3DPreviewSnapshot? snapshot,
        Dictionary<string, (long PathId, string Name)>? materialTexLookup)
    {
        if (texture == null && textureIndex < 0)
        {
            return;
        }

        long pathId = 0;
        string? directName = null;
        string? assetCacheKey = texture?.AssetCacheKey;

        if (snapshot != null && textureIndex >= 0 && textureIndex < snapshot.UniqueTextures.Count)
        {
            var texRef = snapshot.UniqueTextures[textureIndex];
            if (!string.IsNullOrWhiteSpace(texRef.AssetUniqueId))
            {
                assetCacheKey ??= texRef.AssetUniqueId;
                int hashIdx = texRef.AssetUniqueId.LastIndexOf('#');
                if (hashIdx > 0 && long.TryParse(texRef.AssetUniqueId.AsSpan(hashIdx + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                {
                    pathId = parsedId;
                }
            }
            if (snapshot.DirectTexturesByIndex != null
                && snapshot.DirectTexturesByIndex.TryGetValue(textureIndex, out var directTex)
                && directTex != null
                && !string.IsNullOrWhiteSpace(directTex.m_Name))
            {
                directName = directTex.m_Name;
            }
        }

        if (materialTexLookup != null && materialTexLookup.TryGetValue(slotName, out var matTex))
        {
            if (pathId == 0)
            {
                pathId = matTex.PathId;
            }
            if (string.IsNullOrWhiteSpace(directName) && !string.IsNullOrWhiteSpace(matTex.Name))
            {
                directName = matTex.Name;
            }
        }

        string textureName = !string.IsNullOrWhiteSpace(directName)
            ? directName
            : (!string.IsNullOrWhiteSpace(assetCacheKey) ? assetCacheKey : slotName);
        destination.Add(new Scene3DTextureBindingAttribution(slotName, textureName, pathId, assetCacheKey));
    }

    private static void BuildSyntheticDrawAttributions(
        SyntheticVisualReferenceScene syntheticScene,
        string renderPipeline,
        out Dictionary<int, Scene3DDrawAttribution> byItemIndex,
        out Dictionary<int, Scene3DDrawAttribution> byMaterialKey)
    {
        var materialsByKey = new Dictionary<int, FallbackPbrMaterialData>(syntheticScene.Materials.Count);
        for (int i = 0; i < syntheticScene.Materials.Count; i++)
        {
            var mat = syntheticScene.Materials[i];
            materialsByKey[mat.MaterialKey] = mat.Data;
        }

        byItemIndex = new Dictionary<int, Scene3DDrawAttribution>(syntheticScene.Draws.Count);
        byMaterialKey = new Dictionary<int, Scene3DDrawAttribution>(syntheticScene.Materials.Count);
        string sceneName = syntheticScene.Metadata.SceneName;

        for (int i = 0; i < syntheticScene.Draws.Count; i++)
        {
            var draw = syntheticScene.Draws[i];
            materialsByKey.TryGetValue(draw.MaterialKey, out var matData);
            var textures = BuildFallbackTextureAttributions(matData, snapshot: null, materialTexLookup: null);
            string objectName = $"SyntheticObject_{draw.ItemIndex}";
            var attribution = new Scene3DDrawAttribution(
                ItemIndex: draw.ItemIndex,
                GameObjectName: objectName,
                GameObjectPathId: 0,
                HierarchyPath: $"/{sceneName}/{objectName}",
                SourceFileName: sceneName,
                MaterialKey: draw.MaterialKey,
                MaterialName: $"SyntheticMaterial_{draw.MaterialKey}",
                MaterialPathId: 0,
                MaterialSourceFileName: sceneName,
                IsFallbackPbr: true,
                Textures: textures,
                ShaderName: "AssetStudio/FallbackPbr",
                ShaderPathId: 0,
                RenderPipeline: renderPipeline,
                VariantKey: $"fallback-pbr:{draw.MaterialKey}",
                Keywords: Array.Empty<string>(),
                Defines: Array.Empty<string>(),
                PassName: "FallbackPbr",
                PassIndex: 0,
                LightMode: "ForwardBase",
                RenderQueue: matData?.RenderQueue ?? 2000,
                ExecutionMode: ShaderExecutionMode.ApproximateInterpretation,
                SourceIrFormat: "Synthetic",
                TargetBackend: renderPipeline,
                FallbackReason: "Synthetic PBR reference scene.");
            byItemIndex[draw.ItemIndex] = attribution;
            byMaterialKey.TryAdd(draw.MaterialKey, attribution);
        }
    }

    private static bool TryBuildCoverageMasksFromObjectId(
        VisualImageBuffer referenceImage,
        VisualImageBuffer? referenceNormals,
        int[]? actualObjectIds,
        int expectedPixels,
        out bool[]? referenceCovered,
        out bool[]? actualCovered)
    {
        referenceCovered = null;
        actualCovered = null;
        if (actualObjectIds is not { Length: > 0 } || actualObjectIds.Length != expectedPixels)
        {
            return false;
        }

        if (referenceNormals != null)
        {
            referenceCovered = ArrayPool<bool>.Shared.Rent(expectedPixels);
            actualCovered = ArrayPool<bool>.Shared.Rent(expectedPixels);
            var normPx = referenceNormals.Rgba8;
            for (int p = 0; p < expectedPixels; p++)
            {
                referenceCovered[p] = VisualImageMetrics.TryDecodeRgba8Normal(normPx, p * 4, out _, out _, out _);
                actualCovered[p] = actualObjectIds[p] > 0;
            }
            return true;
        }

        var refPx = referenceImage.Rgba8;
        bool hasTransparency = false;
        for (int p = 0; p < expectedPixels; p++)
        {
            if (refPx[p * 4 + 3] < 255)
            {
                hasTransparency = true;
                break;
            }
        }
        if (!hasTransparency)
        {
            return false;
        }

        referenceCovered = ArrayPool<bool>.Shared.Rent(expectedPixels);
        actualCovered = ArrayPool<bool>.Shared.Rent(expectedPixels);
        for (int p = 0; p < expectedPixels; p++)
        {
            referenceCovered[p] = refPx[p * 4 + 3] > 0;
            actualCovered[p] = actualObjectIds[p] > 0;
        }
        return true;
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
