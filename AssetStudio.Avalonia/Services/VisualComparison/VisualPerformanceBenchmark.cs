#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public sealed record VisualPerformanceMeasurement(
    string SceneName,
    string BackendName,
    ShaderPreviewBackendKind BackendKind,
    bool IsSoftwareBackend,
    int Width,
    int Height,
    int SampleCount,
    double TimeToFirstFrameMs,
    double ShaderPreparationMs,
    double CpuFrameMeanMs,
    double CpuFrameMedianMs,
    double? CpuFrameP95Ms,
    double? CpuFrameP99Ms,
    double? GpuFrameMeanMs,
    double? GpuFrameP95Ms,
    double? GpuFrameP99Ms,
    double SteadyStateFps,
    long RamWorkingSetBeforeBytes,
    long RamWorkingSetPeakBytes,
    long RamWorkingSetAfterResetBytes,
    long ManagedHeapDeltaBytes,
    long VramTotalPeakBytes,
    long VramBuffersPeakBytes,
    long VramTexturesPeakBytes,
    long VramAfterResetBytes,
    int DrawCallsPerFrame,
    int InstancedDrawCallsPerFrame,
    int CbRingMapsPerFrame,
    long GpuUploadBytesPerFrame,
    int ReadbacksPerFrameSteadyState,
    int ReadbacksPerFrameMeasuredCapture,
    long ReadbackBytesPerMeasuredFrame,
    int PipelineCompilationsWarmup,
    int ShaderRecompilationsSteadyState,
    string? GpuTimingNote = null);

public sealed record VisualPerformanceDelta(
    string SceneName,
    string BackendName,
    double? BaselineFirstFrameMs,
    double CurrentFirstFrameMs,
    double? FirstFrameDeltaPercent,
    double? BaselineCpuFrameMs,
    double CurrentCpuFrameMs,
    double? CpuFrameDeltaPercent,
    double? BaselineGpuFrameMs,
    double? CurrentGpuFrameMs,
    long? BaselineVramPeakBytes,
    long CurrentVramPeakBytes,
    int CurrentShaderRecompilationsSteadyState,
    long CurrentVramAfterResetBytes);

public sealed record VisualBackendComparisonSummary(
    double Ssim,
    double MaeRgb,
    double RmseRgb,
    int MaxAbsDiffRgb,
    double PsnrDb,
    bool Passed);

public sealed record ShaderRouteTelemetry(
    int NativeSpirVDrawCount,
    int TranslatedDxbcDrawCount,
    int TranslatedDxilDrawCount,
    int FallbackPbrDrawCount,
    int ExtendedFallbackDrawCount,
    int SkippedOrFailedMaterialCount,
    int SkippedOrFailedDrawCount,
    int TotalRenderedDraws);

public sealed record HighDrawSceneBenchmarkOptions(
    int Width = 1280,
    int Height = 720,
    int DrawCount = 2000,
    int MaterialVariants = 64,
    bool IncludeExtendedPbr = true,
    bool EnableShadows = true,
    bool EnableGpuOcclusionCulling = false,
    bool ForceSoftware = false,
    int SteadyStateFrames = 24,
    string? OutputImagePath = null,
    int GeometryVariants = 1,
    float TransparentFraction = 0f,
    float OcclusionFraction = 0f,
    OffscreenCameraPattern CameraPattern = OffscreenCameraPattern.Static,
    OffscreenWorkloadPreset? WorkloadPreset = null,
    bool DynamicUpdates = false);

public sealed record UnitySceneBenchmarkOptions(
    int Width = 1280,
    int Height = 720,
    VisualCameraSettings? Camera = null,
    bool EnableShadows = true,
    bool EnableSkybox = true,
    bool EnableFog = true,
    bool EnableGpuOcclusionCulling = false,
    bool ForceSoftware = false,
    int SteadyStateFrames = 16,
    float AnimationTimeSeconds = 0f,
    bool UseRealShaders = true,
    string? ColorSpaceOverride = null,
    string? OutputDirectory = null);

public sealed record ExtendedVisualPerformanceMeasurement(
    VisualPerformanceMeasurement Core,
    double P99ToMedianRatio,
    long VramLeakDeltaBytes,
    long BudgetLocalBytes,
    long BudgetLocalUsageBytes,
    long BudgetNonLocalBytes,
    long BudgetNonLocalUsageBytes,
    long DedicatedVideoMemoryBytes,
    int MdiCallsPerFrame,
    int MdiDrawsPerFrame,
    int MdiCommandsPerFrame,
    bool BindlessActive,
    bool IndirectCountActive,
    int IndirectDrawsPerFrame,
    long PipelineCacheBytes,
    int DescriptorSetsAllocatedPerFrame,
    int DescriptorSetsReusedPerFrame,
    int RenderPassesBegunPerFrame,
    int DrawTimePipelineCompilations,
    long SubmissionsPerFrame,
    long GpuWaitsPerFrame,
    int SteadyStateDescriptorChurn,
    ShaderRouteTelemetry? ShaderRoutes = null);

public sealed record VisualPerformanceComparisonReport(
    DateTimeOffset GeneratedUtc,
    IReadOnlyList<VisualPerformanceMeasurement> Measurements,
    IReadOnlyList<VisualPerformanceDelta> Comparisons)
{
    public string ToJson() =>
        JsonSerializer.Serialize(this, VisualComparisonReport.JsonOptions);

    public void WriteJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, this, VisualComparisonReport.JsonOptions);
    }
}

public static partial class VisualPerformanceBenchmark
{
    public static VisualPerformanceMeasurement MeasureSyntheticScene(
        SyntheticVisualReferenceScene scene,
        ShaderPreviewBackendKind backend,
        bool forceSoftware = false,
        int steadyStateFrames = 24,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (steadyStateFrames <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(steadyStateFrames), "Steady-state frame count must be positive.");
        }

        int width = scene.Metadata.Resolution.Width;
        int height = scene.Metadata.Resolution.Height;
        long ramBefore = Process.GetCurrentProcess().WorkingSet64;
        long managedBefore = GC.GetTotalMemory(forceFullCollection: false);
        long ttffStart = Stopwatch.GetTimestamp();

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend, forceSoftware);
        using var scope = device.EnterContextScope();
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);

        long prepStart = Stopwatch.GetTimestamp();
        foreach (var mesh in scene.Meshes)
        {
            renderer.AddMesh(mesh.MeshKey, mesh.Vertices, mesh.Indices);
        }
        foreach (var mat in scene.Materials)
        {
            renderer.SetFallbackMaterial(mat.MaterialKey, mat.Data);
        }
        double shaderPrepMs = Stopwatch.GetElapsedTime(prepStart).TotalMilliseconds;

        var (viewRh, projGl, eyeRh) = Scene3DVisualCaptureService.BuildSceneRendererCamera(scene.Camera, width, height);
        var (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        var draws = scene.Draws
            .Select(static d => new Scene3DShaderDraw(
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
                WorldBoundsExtentUnity: d.WorldBoundsExtentUnity))
            .ToArray();

        var firstFrameOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = true,
            EnableFog = false,
            RequireCpuReadback = true,
            UseSharedPresent = false,
            MeasureGpuTime = true
        };

        // First frame (measures time to first frame + initial pipeline compilations).
        bool gpuTimersSupported = true;
        string? gpuNote = null;
        try
        {
            _ = renderer.Render(
                draws, viewUnity, projUnity, eyeUnity, width, height,
                scene.AnimationTimeSeconds, cancellationToken, firstFrameOpts,
                sceneLighting: scene.EffectiveLighting,
                cameraNear: scene.Camera.NearClip,
                cameraFar: scene.Camera.FarClip,
                drawListRevision: 1);
        }
        catch (NotSupportedException ex)
        {
            gpuTimersSupported = false;
            gpuNote = ex.Message;
            firstFrameOpts = firstFrameOpts with { MeasureGpuTime = false };
            _ = renderer.Render(
                draws, viewUnity, projUnity, eyeUnity, width, height,
                scene.AnimationTimeSeconds, cancellationToken, firstFrameOpts,
                sceneLighting: scene.EffectiveLighting,
                cameraNear: scene.Camera.NearClip,
                cameraFar: scene.Camera.FarClip,
                drawListRevision: 1);
        }
        double ttffMs = Stopwatch.GetElapsedTime(ttffStart).TotalMilliseconds;
        int pipelinesAfterWarmup = renderer.CompiledPipelineCount;
        // Include first-frame pipeline compilation time in shader preparation.
        shaderPrepMs += renderer.LastFramePreparationMilliseconds;

        var cpuSamples = new List<double>(steadyStateFrames);
        var gpuSamples = new List<double>(steadyStateFrames);
        long ramPeak = Process.GetCurrentProcess().WorkingSet64;
        long vramTotalPeak = 0;
        long vramBuffersPeak = 0;
        long vramTexturesPeak = 0;
        int steadyDrawCalls = 0;
        int steadyInstancedDraws = 0;
        int steadyCbMaps = 0;
        long steadyUploadBytes = 0;
        long steadyReadbackBytes = 0;

        // Measure steady-state zero-readback pass (0 readbacks) when running without GPU timestamp readback.
        var zeroReadbackOpts = firstFrameOpts with
        {
            RequireCpuReadback = false,
            MeasureGpuTime = false
        };
        int zeroReadbackCount = 0;
        var zrFrame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity, width, height,
            scene.AnimationTimeSeconds + 0.016f, cancellationToken, zeroReadbackOpts,
            sceneLighting: scene.EffectiveLighting,
            cameraNear: scene.Camera.NearClip,
            cameraFar: scene.Camera.FarClip,
            drawListRevision: 1);
        if (zrFrame.RgbaPixels.Length > 0)
        {
            zeroReadbackCount = 1;
        }

        // Steady-state measured samples (CPU + GPU timestamps + VRAM + draw calls + uploads + recompilations).
        var measuredOpts = firstFrameOpts with
        {
            ReuseReadbackBuffer = true,
            MeasureGpuTime = gpuTimersSupported
        };

        for (int i = 0; i < steadyStateFrames; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = renderer.Render(
                draws, viewUnity, projUnity, eyeUnity, width, height,
                scene.AnimationTimeSeconds + (i + 2) * 0.016f, cancellationToken, measuredOpts,
                sceneLighting: scene.EffectiveLighting,
                cameraNear: scene.Camera.NearClip,
                cameraFar: scene.Camera.FarClip,
                drawListRevision: 1);

            cpuSamples.Add(renderer.LastFrameCpuMilliseconds);
            if (renderer.LastFrameGpuMetrics is { } gm)
            {
                if (gm.HasFreshTimestamps) gpuSamples.Add(gm.DrawMilliseconds + gm.PostProcessingMilliseconds + gm.OutputMilliseconds);
                steadyUploadBytes += gm.UploadBytes;
                steadyReadbackBytes += gm.ReadbackBytes;
            }
            steadyDrawCalls = renderer.LastFrameDrawCallCount;
            steadyInstancedDraws = renderer.LastFrameInstancedDrawCallCount;
            steadyCbMaps = renderer.LastFrameCbRingMapCount;

            if (i == steadyStateFrames - 1)
            {
                long ws = Process.GetCurrentProcess().WorkingSet64;
                if (ws > ramPeak) ramPeak = ws;
                var vram = PreviewMemoryMetrics.Capture(device);
                if (vram.DeviceResourceBytes > vramTotalPeak) vramTotalPeak = vram.DeviceResourceBytes;
                if (vram.BufferBytes > vramBuffersPeak) vramBuffersPeak = vram.BufferBytes;
                if (vram.TextureBytes > vramTexturesPeak) vramTexturesPeak = vram.TextureBytes;
            }
        }

        int pipelinesAfterSteady = renderer.CompiledPipelineCount;
        int steadyRecompilations = Math.Max(0, pipelinesAfterSteady - pipelinesAfterWarmup);

        // Reset scene and verify GPU VRAM reclamation.
        renderer.ResetScene();
        device.Flush();
        var vramAfterReset = PreviewMemoryMetrics.Capture(device);
        long ramAfterReset = Process.GetCurrentProcess().WorkingSet64;
        long managedAfter = GC.GetTotalMemory(forceFullCollection: false);

        cpuSamples.Sort();
        double cpuMean = cpuSamples.Average();
        double cpuMedian = ComputePercentileSorted(cpuSamples, 0.50);
        double? cpuP95 = cpuSamples.Count >= 20 ? ComputePercentileSorted(cpuSamples, 0.95) : null;
        double? cpuP99 = cpuSamples.Count >= 20 ? ComputePercentileSorted(cpuSamples, 0.99) : null;

        double? gpuMean = null;
        double? gpuP95 = null;
        double? gpuP99 = null;
        if (gpuSamples.Count > 0)
        {
            gpuSamples.Sort();
            gpuMean = gpuSamples.Average();
            if (gpuSamples.Count >= 20)
            {
                gpuP95 = ComputePercentileSorted(gpuSamples, 0.95);
                gpuP99 = ComputePercentileSorted(gpuSamples, 0.99);
            }
        }

        double fps = cpuMean > 1e-6 ? 1000.0 / cpuMean : 0.0;
        return new VisualPerformanceMeasurement(
            SceneName: scene.Metadata.SceneName,
            BackendName: device.BackendName,
            BackendKind: device.BackendKind,
            IsSoftwareBackend: device.Capabilities.IsSoftwareRenderer,
            Width: width,
            Height: height,
            SampleCount: cpuSamples.Count,
            TimeToFirstFrameMs: ttffMs,
            ShaderPreparationMs: shaderPrepMs,
            CpuFrameMeanMs: cpuMean,
            CpuFrameMedianMs: cpuMedian,
            CpuFrameP95Ms: cpuP95,
            CpuFrameP99Ms: cpuP99,
            GpuFrameMeanMs: gpuMean,
            GpuFrameP95Ms: gpuP95,
            GpuFrameP99Ms: gpuP99,
            SteadyStateFps: fps,
            RamWorkingSetBeforeBytes: ramBefore,
            RamWorkingSetPeakBytes: ramPeak,
            RamWorkingSetAfterResetBytes: ramAfterReset,
            ManagedHeapDeltaBytes: managedAfter - managedBefore,
            VramTotalPeakBytes: vramTotalPeak,
            VramBuffersPeakBytes: vramBuffersPeak,
            VramTexturesPeakBytes: vramTexturesPeak,
            VramAfterResetBytes: vramAfterReset.DeviceResourceBytes,
            DrawCallsPerFrame: steadyDrawCalls,
            InstancedDrawCallsPerFrame: steadyInstancedDraws,
            CbRingMapsPerFrame: steadyCbMaps,
            GpuUploadBytesPerFrame: steadyStateFrames > 0 ? steadyUploadBytes / steadyStateFrames : 0,
            ReadbacksPerFrameSteadyState: zeroReadbackCount,
            ReadbacksPerFrameMeasuredCapture: 1,
            ReadbackBytesPerMeasuredFrame: steadyStateFrames > 0 ? steadyReadbackBytes / steadyStateFrames : 0,
            PipelineCompilationsWarmup: pipelinesAfterWarmup,
            ShaderRecompilationsSteadyState: steadyRecompilations,
            GpuTimingNote: gpuNote);
    }

    public static ExtendedVisualPerformanceMeasurement MeasureHighDrawCountScene(
        ShaderPreviewBackendKind backend,
        HighDrawSceneBenchmarkOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MeasureHighDrawCountScene(backend, options, out _, cancellationToken);

    public static ExtendedVisualPerformanceMeasurement MeasureHighDrawCountScene(
        ShaderPreviewBackendKind backend,
        HighDrawSceneBenchmarkOptions? options,
        out VisualImageBuffer? capturedImage,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new HighDrawSceneBenchmarkOptions();
        return MeasureHighDrawCountSceneCore(
            backend,
            opts,
            forceCaptureImage: !string.IsNullOrWhiteSpace(opts.OutputImagePath),
            out capturedImage,
            cancellationToken);
    }

    public static (
        ExtendedVisualPerformanceMeasurement Reference,
        ExtendedVisualPerformanceMeasurement Candidate,
        VisualBackendComparisonSummary Parity)
        CompareHighDrawCountBackends(
            ShaderPreviewBackendKind referenceBackend,
            ShaderPreviewBackendKind candidateBackend,
            HighDrawSceneBenchmarkOptions? options = null,
            CancellationToken cancellationToken = default)
    {
        var opts = (options ?? new HighDrawSceneBenchmarkOptions()) with { OutputImagePath = null };
        var refMeas = MeasureHighDrawCountSceneCore(referenceBackend, opts, forceCaptureImage: true, out var refImage, cancellationToken);
        var candMeas = MeasureHighDrawCountSceneCore(candidateBackend, opts, forceCaptureImage: true, out var candImage, cancellationToken);
        var parity = CompareCapturedImages(refImage, candImage);
        return (refMeas, candMeas, parity);
    }

    public static ExtendedVisualPerformanceMeasurement MeasureUnitySceneFromPath(
        string sourcePath,
        ShaderPreviewBackendKind backend,
        UnitySceneBenchmarkOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MeasureUnitySceneFromPath(sourcePath, backend, options, out _, cancellationToken);

    public static ExtendedVisualPerformanceMeasurement MeasureUnitySceneFromPath(
        string sourcePath,
        ShaderPreviewBackendKind backend,
        UnitySceneBenchmarkOptions? options,
        out VisualImageBuffer? capturedImage,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new UnitySceneBenchmarkOptions();
        return MeasureUnitySceneFromPathCore(
            sourcePath,
            backend,
            opts,
            forceCaptureImage: !string.IsNullOrWhiteSpace(opts.OutputDirectory),
            out capturedImage,
            cancellationToken);
    }

    public static (
        ExtendedVisualPerformanceMeasurement Reference,
        ExtendedVisualPerformanceMeasurement Candidate,
        VisualBackendComparisonSummary Parity)
        CompareUnitySceneFromPath(
            string sourcePath,
            ShaderPreviewBackendKind referenceBackend,
            ShaderPreviewBackendKind candidateBackend,
            UnitySceneBenchmarkOptions? options = null,
            CancellationToken cancellationToken = default)
    {
        var opts = options ?? new UnitySceneBenchmarkOptions();
        var refMeas = MeasureUnitySceneFromPathCore(sourcePath, referenceBackend, opts, forceCaptureImage: true, out var refImage, cancellationToken);
        var candMeas = MeasureUnitySceneFromPathCore(sourcePath, candidateBackend, opts, forceCaptureImage: true, out var candImage, cancellationToken);
        var parity = CompareCapturedImages(refImage, candImage);
        return (refMeas, candMeas, parity);
    }

    private static ExtendedVisualPerformanceMeasurement MeasureHighDrawCountSceneCore(
        ShaderPreviewBackendKind backend,
        HighDrawSceneBenchmarkOptions opts,
        bool forceCaptureImage,
        out VisualImageBuffer? capturedImage,
        CancellationToken cancellationToken,
        OffscreenRun? recording = null)
    {
        if (opts.Width <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.Width, "Width must be positive.");
        if (opts.Height <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.Height, "Height must be positive.");
        if (opts.DrawCount <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.DrawCount, "Draw count must be positive.");
        if (opts.MaterialVariants <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.MaterialVariants, "Material variant count must be positive.");
        if (opts.GeometryVariants <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.GeometryVariants, "Geometry variant count must be positive.");
        if (!float.IsFinite(opts.TransparentFraction) || opts.TransparentFraction < 0f || opts.TransparentFraction > 1f)
            throw new ArgumentOutOfRangeException(nameof(opts), opts.TransparentFraction, "Transparent fraction must be between 0 and 1.");
        if (!float.IsFinite(opts.OcclusionFraction) || opts.OcclusionFraction < 0f || opts.OcclusionFraction > 1f)
            throw new ArgumentOutOfRangeException(nameof(opts), opts.OcclusionFraction, "Occlusion fraction must be between 0 and 1.");
        if (opts.SteadyStateFrames <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.SteadyStateFrames, "Steady-state frame count must be positive.");

        var effectiveOpts = ApplyWorkloadPresetDefaults(opts);
        var (meshes, materials, draws, camera, lighting, extendedMaterialKeys, firstDynamicDrawIndex) = BuildHighDrawCountScene(effectiveOpts);
        if (recording?.CameraPath is { Length: > 0 } path) camera = path[0];
        recording?.SetCamera(camera);
        int extendedDraws = 0;
        for (int i = 0; i < draws.Length; i++)
        {
            if (extendedMaterialKeys.Contains(draws[i].MaterialKey))
            {
                extendedDraws++;
            }
        }

        var (viewRh, projGl, eyeRh) = Scene3DVisualCaptureService.BuildSceneRendererCamera(camera, effectiveOpts.Width, effectiveOpts.Height);
        var (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        var renderOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = effectiveOpts.EnableShadows,
            EnableSkybox = recording?.Request.EnableSkybox ?? true,
            EnableFog = recording?.Request.EnableFog ?? false,
            EnableGpuOcclusionCulling = effectiveOpts.EnableGpuOcclusionCulling,
            RequireCpuReadback = recording?.EffectiveCapture ?? true,
            UseSharedPresent = false,
            MeasureGpuTime = recording?.GpuTimingEnabled ?? true
        };

        string presetTag = effectiveOpts.WorkloadPreset.HasValue ? $"_{effectiveOpts.WorkloadPreset.Value}" : string.Empty;
        var result = ExecuteExtendedBenchmark(
            sceneName: $"HighDrawCount_{effectiveOpts.DrawCount}d_{effectiveOpts.MaterialVariants}m_{effectiveOpts.GeometryVariants}g{presetTag}_{effectiveOpts.Width}x{effectiveOpts.Height}",
            backend: backend,
            forceSoftware: effectiveOpts.ForceSoftware,
            width: effectiveOpts.Width,
            height: effectiveOpts.Height,
            steadyStateFrames: effectiveOpts.SteadyStateFrames,
            animationTime: 0f,
            draws: draws,
            viewUnity: viewUnity,
            projUnity: projUnity,
            eyeUnity: eyeUnity,
            lighting: lighting,
            cameraNear: camera.NearClip,
            cameraFar: camera.FarClip,
            renderOpts: renderOpts,
            uploadScene: renderer =>
            {
                for (int i = 0; i < meshes.Count; i++)
                {
                    var m = meshes[i];
                    renderer.AddMesh(m.MeshKey, m.Vertices, m.Indices);
                }
                for (int i = 0; i < materials.Count; i++)
                {
                    var mat = materials[i];
                    renderer.SetFallbackMaterial(mat.MaterialKey, mat.Data);
                }
            },
            buildRouteTelemetry: renderedCount => new ShaderRouteTelemetry(
                NativeSpirVDrawCount: 0,
                TranslatedDxbcDrawCount: 0,
                TranslatedDxilDrawCount: 0,
                FallbackPbrDrawCount: renderedCount,
                ExtendedFallbackDrawCount: Math.Min(extendedDraws, renderedCount),
                SkippedOrFailedMaterialCount: 0,
                SkippedOrFailedDrawCount: Math.Max(0, draws.Length - renderedCount),
                TotalRenderedDraws: renderedCount),
            captureFinalImage: forceCaptureImage,
            capturedImage: out capturedImage,
            cancellationToken: cancellationToken,
            recording: recording,
            cameraPattern: effectiveOpts.CameraPattern,
            baseCamera: camera,
            dynamicUpdates: effectiveOpts.DynamicUpdates || effectiveOpts.CameraPattern is OffscreenCameraPattern.AnimatedInstances or OffscreenCameraPattern.StreamingUpdates,
            firstDynamicDrawIndex: firstDynamicDrawIndex);

        if (!string.IsNullOrWhiteSpace(effectiveOpts.OutputImagePath) && capturedImage != null)
        {
            VisualPngCodec.SaveRgba8(effectiveOpts.OutputImagePath, capturedImage);
        }

        return result;
    }

    private static ExtendedVisualPerformanceMeasurement MeasureUnitySceneFromPathCore(
        string sourcePath,
        ShaderPreviewBackendKind backend,
        UnitySceneBenchmarkOptions opts,
        bool forceCaptureImage,
        out VisualImageBuffer? capturedImage,
        CancellationToken cancellationToken,
        OffscreenRun? recording = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
        {
            throw new FileNotFoundException($"Unity scene bundle or folder not found: '{sourcePath}'.", sourcePath);
        }

        if (opts.Width <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.Width, "Width must be positive.");
        if (opts.Height <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.Height, "Height must be positive.");
        if (opts.SteadyStateFrames <= 0) throw new ArgumentOutOfRangeException(nameof(opts), opts.SteadyStateFrames, "Steady-state frame count must be positive.");

        using var manager = new AssetsManager { LazyLoading = false, InstanceLogger = new DummyLogger() };
        if (Directory.Exists(sourcePath))
        {
            manager.LoadFolder(sourcePath, cancellationToken);
        }
        else
        {
            manager.LoadFiles([sourcePath], cancellationToken);
        }

        string title = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var files = recording?.SelectScene(manager.assetsFileList) ?? manager.assetsFileList;
        var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(files, title,
            recording == null ? null : opts.Camera?.GetUrpVolumeContext());
        recording?.SceneLoaded(snapshot, manager.assetsFileList.Count);
        var cameraSettings = opts.Camera ?? ResolveDefaultBenchmarkCamera(snapshot);
        recording?.SetCamera(cameraSettings);
        var activeCamera = opts.Camera != null
            ? Scene3DVisualCaptureService.ResolveCaptureCamera(opts.Camera, opts.Width, opts.Height, snapshot.Environment?.Cameras)
            : (FindActiveBenchmarkCamera(snapshot) ?? Scene3DVisualCaptureService.ResolveCaptureCamera(cameraSettings, opts.Width, opts.Height, snapshot.Environment?.Cameras));
        activeCamera = Scene3DVisualCaptureService.ApplyInspectionGrading(activeCamera, snapshot.Environment);
        var (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(
            activeCamera.View,
            activeCamera.Projection(opts.Width, opts.Height),
            activeCamera.PositionRH);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            snapshot.SceneLights,
            useSceneLights: snapshot.SceneLights.Count > 0,
            snapshot.Environment,
            activeCamera.PositionRH) with
        {
            Camera = activeCamera
        };

        bool? explicitLinear = ParseColorSpaceOverride(opts.ColorSpaceOverride);
        bool effectiveLinear = explicitLinear ?? Scene3DEnvironmentCoordinator.ResolveEffectiveLinearColorSpace(snapshot.Environment);
        var diskPathsByName = BuildDiskPathLookup(manager.assetsFileList);
        var serializedFilesByName = BuildSerializedFileLookup(manager.assetsFileList);
        using var session = new Scene3DShaderAssetSession(
            manager,
            fileName => diskPathsByName.TryGetValue(fileName, out var diskPath) ? diskPath : null);
        var cache = ShaderPreviewSceneCache.Shared;
        var variants = new SceneMaterialVariants();
        var (variantFogMode, variantEnableShadows, variantEnableAdditionalLights, _) =
            SceneMaterialVariants.ResolveVariantKeyOptions(snapshot, backendKind: backend);
        var declaredLightmaps = snapshot.Lightmaps
            .Where(static lm => lm != null && lm.Index >= 0)
            .GroupBy(static lm => lm.Index)
            .ToDictionary(static g => g.Key, static g => g.First());
        var declaredLightmapsFrozen = declaredLightmaps.ToFrozenDictionary();
        var pipelineOptions = SceneMaterialVariants.ResolveEffectivePipelineOptions(snapshot, activeCamera);

        var uploadedMeshKeys = new Dictionary<int, BenchmarkMeshUpload>();
        var preparedRealMaterials = new Dictionary<int, (bool Ready, PreviewShaderIrFormat? PrimaryIr)>();
        var preparedFallbackMaterials = new HashSet<int>();
        var uploadedTextures = new HashSet<(int TextureIndex, bool Srgb)>();
        var textureMeta = new Dictionary<int, Scene3DFallbackTextureMetadata>();
        var draws = new List<Scene3DShaderDraw>(snapshot.Items.Count);
        var drawIrFormats = new Dictionary<int, PreviewShaderIrFormat?>();
        var drawIsExtendedFallback = new HashSet<int>();
        int skippedMaterials = 0;
        int skippedDraws = 0;
        var forwardUnity = NumericsVector3.Normalize(new NumericsVector3(-activeCamera.ForwardRH.X, activeCamera.ForwardRH.Y, activeCamera.ForwardRH.Z));

        var renderOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = opts.EnableShadows && activeCamera.RenderShadows,
            EnableSkybox = opts.EnableSkybox && activeCamera.ClearFlags == Scene3DCameraInfo.ClearFlagsSkybox,
            EnableFog = opts.EnableFog,
            EnableGpuOcclusionCulling = opts.EnableGpuOcclusionCulling,
            RequireCpuReadback = true,
            UseSharedPresent = false,
            MeasureGpuTime = true
        };

        var result = ExecuteExtendedBenchmark(
            sceneName: title,
            backend: backend,
            forceSoftware: opts.ForceSoftware,
            width: opts.Width,
            height: opts.Height,
            steadyStateFrames: opts.SteadyStateFrames,
            animationTime: opts.AnimationTimeSeconds,
            draws: draws,
            viewUnity: viewUnity,
            projUnity: projUnity,
            eyeUnity: eyeUnity,
            lighting: lighting,
            cameraNear: activeCamera.NearClip,
            cameraFar: activeCamera.FarClip,
            renderOpts: renderOpts,
            uploadScene: renderer =>
            {
                if (opts.EnableSkybox && snapshot.Environment is { SkyboxMaterial.IsValid: true } env)
                {
                    try
                    {
                        var sky = session.TryPrepareSkyboxMaterial(env, cancellationToken, cache);
                        if (sky != null)
                        {
                            renderer.SetSkyboxMaterial(sky);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not GpuMemoryAllocationException)
                    {
                        recording?.Issue("Skybox", null, ex.Message);
                        Logger.Warning($"Benchmark skybox preparation skipped for '{title}': {ex.Message}");
                    }
                }

                for (int i = 0; i < snapshot.Items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = snapshot.Items[i];
                    if (item == null || item.IsCollider || !item.IsActive)
                    {
                        continue;
                    }
                    if (item.Layer is >= 0 and < 32 && (activeCamera.CullingMask & (1u << item.Layer)) == 0)
                    {
                        continue;
                    }

                    recording?.Eligible(item);
                    var upload = UploadBenchmarkMesh(renderer, session, snapshot, item.MeshIndex, uploadedMeshKeys, cancellationToken);
                    if (upload.Empty)
                    {
                        recording?.EmptySubMesh(item, snapshot.UniqueMeshes[item.MeshIndex]);
                        continue;
                    }
                    if (upload.Error != null)
                    {
                        recording?.Issue("Mesh", item.Index, upload.Error);
                        skippedDraws++;
                        continue;
                    }
                    int meshKey = upload.Key;

                    bool usedRealShader = false;
                    int materialKey = 0;
                    PreviewShaderIrFormat? primaryIr = null;
                    bool isLightmapped = false;
                    bool hasDirLm = false;
                    bool hasShadowMask = false;
                    bool enableCamShadows = opts.EnableShadows && activeCamera.RenderShadows && variantEnableShadows;

                    if (opts.UseRealShaders
                        && !SceneMaterialVariants.IsSpriteFallbackRenderItem(item)
                        && (item.MaterialPathId != 0 || item.GameObjectPathId != 0)
                        && variants.TryGetRealMaterialKey(
                            item,
                            declaredLightmapsFrozen,
                            uses2DRenderer: false,
                            variantFogMode,
                            enableCamShadows,
                            variantEnableAdditionalLights,
                            backend,
                            pipelineOptions,
                            out int realMatKey,
                            out isLightmapped,
                            out hasDirLm,
                            out hasShadowMask))
                    {
                        if (!preparedRealMaterials.TryGetValue(realMatKey, out var cachedMat))
                        {
                            bool ok = false;
                            var basePrepOpts = new Scene3DShaderPrepareOptions(
                                EnableShadows: enableCamShadows,
                                EnableAdditionalLights: variantEnableAdditionalLights,
                                EnableLightmap: isLightmapped,
                                EnableDirLightmap: hasDirLm,
                                EnableShadowmask: hasShadowMask,
                                FogMode: variantFogMode)
                            {
                                ProjectLinearColorSpace = effectiveLinear
                            };
                            var prepOpts = Scene3DShaderPrepareOptions.ForEnvironment(basePrepOpts, snapshot.Environment, activeCamera) ?? basePrepOpts;
                            try
                            {
                                var prepared = session.TryPrepareMaterial(snapshot, item, cache, cancellationToken, prepOpts);
                                if (prepared != null && ShaderPreviewRenderer.SupportsSceneRendering(prepared.Scene, out _))
                                {
                                    primaryIr = DetectPrimaryShaderIrFormat(prepared.Scene);
                                    renderer.AddMaterial(realMatKey, prepared.Scene);
                                    ok = true;
                                }
                                else
                                {
                                    skippedMaterials++;
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not GpuMemoryAllocationException)
                            {
                                skippedMaterials++;
                                recording?.Issue("Material", item.Index, ex.Message);
                                Logger.Warning($"Benchmark material '{item.MaterialName}' skipped on {backend}: {ex.Message}");
                            }

                            cachedMat = (ok, ok ? primaryIr : null);
                            preparedRealMaterials[realMatKey] = cachedMat;
                        }

                        if (cachedMat.Ready)
                        {
                            materialKey = realMatKey;
                            primaryIr = cachedMat.PrimaryIr;
                            usedRealShader = true;
                        }
                    }

                    if (!usedRealShader)
                    {
                        materialKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
                        if (preparedFallbackMaterials.Add(materialKey))
                        {
                            TryUploadBenchmarkFallbackTextures(renderer, snapshot, serializedFilesByName, item, cache, uploadedTextures, textureMeta);
                            var fallbackData = ScenePbrMaterials.BuildFallbackPbrMaterialData(item, liveOverride: null, textureMeta, sessionTextureOverrides: null);
                            if (fallbackData.HdrpLit != null && fallbackData.HdrpMaps.Any(static m => m.Texture == null && m.TextureIndex < 0))
                            {
                                fallbackData = fallbackData with { HdrpLit = null, HdrpMaps = [] };
                            }
                            renderer.SetFallbackMaterial(materialKey, fallbackData);
                            if (IsExtendedFallbackMaterial(fallbackData))
                            {
                                drawIsExtendedFallback.Add(item.Index);
                            }
                        }
                    }

                    var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(item.WorldMatrix);
                    var centerRh = (item.WorldMin + item.WorldMax) * 0.5f;
                    var worldCenterUnity = new NumericsVector3(-centerRh.X, centerRh.Y, centerRh.Z);
                    var worldBoundsExtentUnity = NumericsVector3.Abs(item.WorldMax - item.WorldMin) * 0.5f;
                    float viewDepth = NumericsVector3.Dot(worldCenterUnity - eyeUnity, forwardUnity);
                    int lightmapIndex = declaredLightmaps.ContainsKey(item.LightmapIndex) ? item.LightmapIndex : -1;

                    recording?.Prepared(item.Index, primaryIr, !usedRealShader);
                    drawIrFormats[item.Index] = usedRealShader ? primaryIr : null;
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
                        ReflectionProbeIndex: -1,
                        WorldCenterUnity: worldCenterUnity,
                        WorldBoundsExtentUnity: worldBoundsExtentUnity,
                        ShadowPassOnly: item.IsShadowsOnly,
                        RenderingLayerMask: item.RenderingLayerMask));
                }
            },
            buildRouteTelemetry: renderedCount =>
            {
                int nativeSpirv = 0;
                int dxbc = 0;
                int dxil = 0;
                int fallback = 0;
                int extFallback = 0;
                foreach (var kv in drawIrFormats)
                {
                    if (!kv.Value.HasValue)
                    {
                        fallback++;
                        if (drawIsExtendedFallback.Contains(kv.Key))
                        {
                            extFallback++;
                        }
                    }
                    else
                    {
                        switch (kv.Value.Value)
                        {
                            case PreviewShaderIrFormat.SpirV:
                                nativeSpirv++;
                                break;
                            case PreviewShaderIrFormat.Dxil:
                                dxil++;
                                break;
                            case PreviewShaderIrFormat.Dxbc:
                                dxbc++;
                                break;
                            default:
                                fallback++;
                                break;
                        }
                    }
                }
                return new ShaderRouteTelemetry(
                    NativeSpirVDrawCount: nativeSpirv,
                    TranslatedDxbcDrawCount: dxbc,
                    TranslatedDxilDrawCount: dxil,
                    FallbackPbrDrawCount: fallback,
                    ExtendedFallbackDrawCount: extFallback,
                    SkippedOrFailedMaterialCount: skippedMaterials,
                    SkippedOrFailedDrawCount: skippedDraws,
                    TotalRenderedDraws: renderedCount);
            },
            captureFinalImage: forceCaptureImage,
            capturedImage: out capturedImage,
            cancellationToken: cancellationToken, recording: recording);

        if (!string.IsNullOrWhiteSpace(opts.OutputDirectory) && capturedImage != null)
        {
            Directory.CreateDirectory(opts.OutputDirectory);
            VisualPngCodec.SaveRgba8(Path.Combine(opts.OutputDirectory, $"{title}-{backend}.png"), capturedImage);
        }

        return result;
    }

    private static ExtendedVisualPerformanceMeasurement ExecuteExtendedBenchmark(
        string sceneName,
        ShaderPreviewBackendKind backend,
        bool forceSoftware,
        int width,
        int height,
        int steadyStateFrames,
        float animationTime,
        IReadOnlyList<Scene3DShaderDraw> draws,
        NumericsMatrix4x4 viewUnity,
        NumericsMatrix4x4 projUnity,
        NumericsVector3 eyeUnity,
        Scene3DEffectiveLighting lighting,
        float cameraNear,
        float cameraFar,
        Scene3DShaderRenderOptions renderOpts,
        Action<ShaderPreviewRenderer.SceneRenderer> uploadScene,
        Func<int, ShaderRouteTelemetry>? buildRouteTelemetry,
        bool captureFinalImage,
        out VisualImageBuffer? capturedImage,
        CancellationToken cancellationToken,
        OffscreenRun? recording = null,
        OffscreenCameraPattern cameraPattern = OffscreenCameraPattern.Static,
        VisualCameraSettings? baseCamera = null,
        bool dynamicUpdates = false,
        int firstDynamicDrawIndex = 1)
    {
        capturedImage = null;
        long ramBefore = Process.GetCurrentProcess().WorkingSet64;
        long managedBefore = GC.GetTotalMemory(forceFullCollection: false);
        long ttffStart = Stopwatch.GetTimestamp();

        using var device = recording == null
            ? Scene3DVisualCaptureService.CreateHeadlessDevice(backend, forceSoftware)
            : recording.CreateDevice();
        using var scope = device.EnterContextScope();
        recording?.Verify(device, ttffStart);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        recording?.ConfigureRenderer(renderer);

        long vramBaselineEmpty = PreviewMemoryMetrics.Capture(device).DeviceResourceBytes;
        long prepStart = Stopwatch.GetTimestamp();
        uploadScene(renderer);
        double shaderPrepMs = Stopwatch.GetElapsedTime(prepStart).TotalMilliseconds;

        recording?.Uploaded(draws, shaderPrepMs, renderOpts);
        var firstFrameOpts = recording == null ? renderOpts : renderOpts with
        {
            RequireCpuReadback = recording.EffectiveCapture,
            MeasureGpuTime = recording.GpuTimingEnabled
        };
        bool gpuTimersSupported = firstFrameOpts.MeasureGpuTime;
        if (recording == null && gpuTimersSupported)
        {
            renderer.SetRetainCompletedGpuSamples(true);
        }
        string? gpuNote = null;
        Scene3DShaderFrame firstFrame;
        long firstStart = recording?.StartFrame(device) ?? 0L;
        try
        {
            firstFrame = renderer.Render(
                draws, viewUnity, projUnity, eyeUnity, width, height,
                animationTime, cancellationToken, firstFrameOpts,
                sceneLighting: lighting,
                cameraNear: cameraNear,
                cameraFar: cameraFar,
                drawListRevision: 1);
        }
        catch (NotSupportedException ex) when (recording == null)
        {
            gpuTimersSupported = false;
            renderer.SetRetainCompletedGpuSamples(false);
            gpuNote = ex.Message;
            firstFrameOpts = firstFrameOpts with { MeasureGpuTime = false };
            firstFrame = renderer.Render(
                draws, viewUnity, projUnity, eyeUnity, width, height,
                animationTime, cancellationToken, firstFrameOpts,
                sceneLighting: lighting,
                cameraNear: cameraNear,
                cameraFar: cameraFar,
                drawListRevision: 1);
        }

        double ttffMs = Stopwatch.GetElapsedTime(ttffStart).TotalMilliseconds;
        recording?.Frame(device, renderer, firstFrame, "initial", 0, animationTime, firstStart);
        int pipelinesAfterWarmup = renderer.CompiledPipelineCount;
        int renderedDrawCount = firstFrame.RenderedItemIndices.Count;
        shaderPrepMs += renderer.LastFramePreparationMilliseconds;

        int zeroReadbackCount = 0;
        if (recording == null)
        {
            var zeroReadbackOpts = firstFrameOpts with
            {
                RequireCpuReadback = false,
                MeasureGpuTime = false
            };
            var zrFrame = renderer.Render(
                draws, viewUnity, projUnity, eyeUnity, width, height,
                animationTime + 0.016f, cancellationToken, zeroReadbackOpts,
                sceneLighting: lighting,
                cameraNear: cameraNear,
                cameraFar: cameraFar,
                drawListRevision: 1);
            zeroReadbackCount = zrFrame.RgbaPixels.Length > 0 ? 1 : 0;
            if (gpuTimersSupported)
            {
                var warmupDiscard = new List<GpuFrameMetrics>();
                renderer.DrainCompletedGpuSamples(warmupDiscard, waitPending: true);
                renderer.ClearCompletedGpuSamples();
            }
        }
        else
        {
            // Exercise the same readback storage as the samples, keeping the initial image independent.
            var warmOptions = firstFrameOpts with { ReuseReadbackBuffer = true };
            for (int i = 0; i < recording.Request.Warmup; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long start = recording.StartFrame(device);
                var warm = renderer.Render(draws, viewUnity, projUnity, eyeUnity, width, height,
                    animationTime, cancellationToken, warmOptions, sceneLighting: lighting,
                    cameraNear: cameraNear, cameraFar: cameraFar, drawListRevision: 1);
                recording.Frame(device, renderer, warm, "warmup", i, animationTime, start);
            }
            pipelinesAfterWarmup = renderer.CompiledPipelineCount;
            recording.Snapshot(device, "warmupEnd");
        }

        var vkDevice = device as VulkanPreviewDevice;
        var vkStatsBefore = vkDevice?.Stats;

        var cpuSamples = new List<double>(steadyStateFrames);
        var gpuSamples = new List<double>(steadyStateFrames);
        long ramPeak = Process.GetCurrentProcess().WorkingSet64;
        long vramTotalPeak = 0;
        long vramBuffersPeak = 0;
        long vramTexturesPeak = 0;
        int steadyDrawCalls = 0;
        int steadyInstancedDraws = 0;
        int steadyCbMaps = 0;
        int steadyMdiCalls = 0;
        int steadyMdiDraws = 0;
        int steadyMdiCommands = 0;
        bool bindlessActive = false;
        bool indirectCountActive = false;
        int indirectDraws = 0;
        long steadyUploadBytes = 0;
        long steadyReadbackBytes = 0;

        var measuredOpts = firstFrameOpts with
        {
            ReuseReadbackBuffer = true,
            MeasureGpuTime = gpuTimersSupported
        };

        bool useProceduralCamera = recording?.CameraPath is not { Length: > 1 }
            && baseCamera != null
            && cameraPattern is OffscreenCameraPattern.Orbit or OffscreenCameraPattern.WalkMode;
        IList<Scene3DShaderDraw>? mutableDraws = dynamicUpdates ? draws as IList<Scene3DShaderDraw> : null;
        if (dynamicUpdates && mutableDraws == null)
        {
            var copy = draws.ToArray();
            draws = copy;
            mutableDraws = copy;
        }
        bool lightRecording = recording != null && recording.Mode == OffscreenInstrumentationMode.Minimal;

        Scene3DShaderFrame? lastRenderedFrame = null;
        recording?.BeginSampleLoop(renderer);
        for (int i = 0; i < steadyStateFrames; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long start = recording?.StartFrame(device) ?? 0L;
            float time = animationTime + (recording == null ? (i + 2) * 0.016f : i * recording.Request.TimeStepSeconds);
            int revision = 1;
            if (recording != null && recording.CameraPath.Length > 1)
            {
                recording.MoveCamera(i, draws, ref viewUnity, ref projUnity, ref eyeUnity, ref lighting, ref cameraNear, ref cameraFar);
                revision = checked(i + 2);
            }
            else if (useProceduralCamera)
            {
                MoveProceduralCamera(baseCamera!, cameraPattern, i, steadyStateFrames, width, height, draws,
                    ref viewUnity, ref projUnity, ref eyeUnity, ref lighting, ref cameraNear, ref cameraFar);
                revision = checked(i + 2);
            }
            if (dynamicUpdates && mutableDraws != null)
            {
                ApplyDynamicDrawUpdates(mutableDraws, i, cameraPattern, eyeUnity, firstDynamicDrawIndex);
                revision = checked(i + 2);
            }
            var frame = renderer.Render(
                draws, viewUnity, projUnity, eyeUnity, width, height,
                time, cancellationToken, measuredOpts,
                sceneLighting: lighting,
                cameraNear: cameraNear,
                cameraFar: cameraFar,
                drawListRevision: revision);
            recording?.Frame(device, renderer, frame, "sample", i, time, start);

            cpuSamples.Add(renderer.LastFrameCpuMilliseconds);
            if (!lightRecording)
            {
                steadyDrawCalls = renderer.LastFrameDrawCallCount;
                steadyInstancedDraws = renderer.LastFrameInstancedDrawCallCount;
                steadyCbMaps = renderer.LastFrameCbRingMapCount;
                steadyMdiCalls = renderer.LastFrameMdiCallCount;
                steadyMdiDraws = renderer.LastFrameMdiDrawCount;
                steadyMdiCommands = renderer.LastFrameMdiCommandCount;
                bindlessActive |= renderer.LastFrameBindlessActive;
                indirectCountActive |= renderer.LastFrameMdiCountActive;
                indirectDraws = renderer.LastIndirectDrawCount;
            }

            if (i == steadyStateFrames - 1)
            {
                lastRenderedFrame = frame;
            }
        }
        recording?.EndSampleLoop(renderer);

        if (gpuTimersSupported)
        {
            IReadOnlyList<GpuFrameMetrics> drainedSamples;
            if (recording != null)
            {
                drainedSamples = recording.DrainedSampleGpuMetrics;
            }
            else
            {
                var collected = new List<GpuFrameMetrics>(steadyStateFrames);
                renderer.DrainCompletedGpuSamples(collected, waitPending: true);
                drainedSamples = collected;
            }
            var seenFrameIds = new HashSet<ulong>();
            for (int i = 0; i < drainedSamples.Count; i++)
            {
                var gm = drainedSamples[i];
                if (gm.SourceFrameId != 0 && !seenFrameIds.Add(gm.SourceFrameId))
                {
                    continue;
                }
                if (gm.HasFreshTimestamps)
                {
                    double totalGpuMs = gm.DrawMilliseconds + gm.PostProcessingMilliseconds + gm.OutputMilliseconds;
                    if (double.IsFinite(totalGpuMs) && totalGpuMs >= 0.0)
                    {
                        gpuSamples.Add(totalGpuMs);
                    }
                }
                steadyUploadBytes += gm.UploadBytes;
                steadyReadbackBytes += gm.ReadbackBytes;
            }
        }

        byte[]? finalPixels = null;
        if (lastRenderedFrame != null)
        {
            long ws = Process.GetCurrentProcess().WorkingSet64;
            if (ws > ramPeak) ramPeak = ws;
            var vram = PreviewMemoryMetrics.Capture(device);
            if (vram.DeviceResourceBytes > vramTotalPeak) vramTotalPeak = vram.DeviceResourceBytes;
            if (vram.BufferBytes > vramBuffersPeak) vramBuffersPeak = vram.BufferBytes;
            if (vram.TextureBytes > vramTexturesPeak) vramTexturesPeak = vram.TextureBytes;
            if (captureFinalImage && lastRenderedFrame.RgbaPixels.Length == checked(width * height * 4))
            {
                finalPixels = (byte[])lastRenderedFrame.RgbaPixels.Clone();
            }
        }

        if (captureFinalImage && finalPixels != null)
        {
            capturedImage = new VisualImageBuffer(width, height, finalPixels);
        }

        var vkStatsAfter = vkDevice?.Stats;
        var budget = device.QueryMemoryBudget();
        int pipelinesAfterSteady = renderer.CompiledPipelineCount;
        int steadyRecompilations = Math.Max(0, pipelinesAfterSteady - pipelinesAfterWarmup);

        int descAllocPerFrame = 0;
        int descReusePerFrame = 0;
        int renderPassesPerFrame = 0;
        int drawTimePsoCompiles = 0;
        long submissionsPerFrame = 0;
        long gpuWaitsPerFrame = 0;
        long pipelineCacheBytes = 0;
        if (vkStatsBefore.HasValue && vkStatsAfter.HasValue)
        {
            var before = vkStatsBefore.Value;
            var after = vkStatsAfter.Value;
            descAllocPerFrame = (int)Math.Max(0L, (after.DescriptorSetsAllocated - before.DescriptorSetsAllocated) / steadyStateFrames);
            descReusePerFrame = (int)Math.Max(0L, (after.DescriptorSetsReused - before.DescriptorSetsReused) / steadyStateFrames);
            renderPassesPerFrame = (int)Math.Max(0L, (after.RenderPassesBegun - before.RenderPassesBegun) / steadyStateFrames);
            drawTimePsoCompiles = (int)Math.Max(0L, after.PipelinesCreatedDuringDraw - before.PipelinesCreatedDuringDraw);
            submissionsPerFrame = Math.Max(0L, (after.Submissions - before.Submissions) / steadyStateFrames);
            gpuWaitsPerFrame = Math.Max(0L, (after.GpuWaits - before.GpuWaits) / steadyStateFrames);
            pipelineCacheBytes = after.PipelineCacheBytes;
        }

        recording?.Snapshot(device, "resident");
        renderer.ResetScene();
        device.Flush();
        var vramAfterReset = PreviewMemoryMetrics.Capture(device);
        recording?.Snapshot(device, "reset");
        long ramAfterReset = Process.GetCurrentProcess().WorkingSet64;
        long managedAfter = GC.GetTotalMemory(forceFullCollection: false);
        long vramLeakDelta = Math.Max(0L, vramAfterReset.DeviceResourceBytes - vramBaselineEmpty);

        cpuSamples.Sort();
        double cpuMean = cpuSamples.Average();
        double cpuMedian = ComputePercentileSorted(cpuSamples, 0.50);
        double? cpuP95 = cpuSamples.Count >= 20 ? ComputePercentileSorted(cpuSamples, 0.95) : null;
        double? cpuP99 = cpuSamples.Count >= 20 ? ComputePercentileSorted(cpuSamples, 0.99) : null;
        double p99ToMedian = cpuMedian > 1e-6 ? ComputePercentileSorted(cpuSamples, 0.99) / cpuMedian : 0.0;

        double? gpuMean = null;
        double? gpuP95 = null;
        double? gpuP99 = null;
        if (gpuSamples.Count > 0)
        {
            gpuSamples.Sort();
            gpuMean = gpuSamples.Average();
            if (gpuSamples.Count >= 20)
            {
                gpuP95 = ComputePercentileSorted(gpuSamples, 0.95);
                gpuP99 = ComputePercentileSorted(gpuSamples, 0.99);
            }
        }

        double fps = cpuMean > 1e-6 ? 1000.0 / cpuMean : 0.0;
        var core = new VisualPerformanceMeasurement(
            SceneName: sceneName,
            BackendName: device.BackendName,
            BackendKind: device.BackendKind,
            IsSoftwareBackend: device.Capabilities.IsSoftwareRenderer,
            Width: width,
            Height: height,
            SampleCount: cpuSamples.Count,
            TimeToFirstFrameMs: ttffMs,
            ShaderPreparationMs: shaderPrepMs,
            CpuFrameMeanMs: cpuMean,
            CpuFrameMedianMs: cpuMedian,
            CpuFrameP95Ms: cpuP95,
            CpuFrameP99Ms: cpuP99,
            GpuFrameMeanMs: gpuMean,
            GpuFrameP95Ms: gpuP95,
            GpuFrameP99Ms: gpuP99,
            SteadyStateFps: fps,
            RamWorkingSetBeforeBytes: ramBefore,
            RamWorkingSetPeakBytes: ramPeak,
            RamWorkingSetAfterResetBytes: ramAfterReset,
            ManagedHeapDeltaBytes: managedAfter - managedBefore,
            VramTotalPeakBytes: vramTotalPeak,
            VramBuffersPeakBytes: vramBuffersPeak,
            VramTexturesPeakBytes: vramTexturesPeak,
            VramAfterResetBytes: vramAfterReset.DeviceResourceBytes,
            DrawCallsPerFrame: steadyDrawCalls,
            InstancedDrawCallsPerFrame: steadyInstancedDraws,
            CbRingMapsPerFrame: steadyCbMaps,
            GpuUploadBytesPerFrame: steadyStateFrames > 0 ? steadyUploadBytes / steadyStateFrames : 0,
            ReadbacksPerFrameSteadyState: zeroReadbackCount,
            ReadbacksPerFrameMeasuredCapture: measuredOpts.RequireCpuReadback ? 1 : 0,
            ReadbackBytesPerMeasuredFrame: steadyStateFrames > 0 ? steadyReadbackBytes / steadyStateFrames : 0,
            PipelineCompilationsWarmup: pipelinesAfterWarmup,
            ShaderRecompilationsSteadyState: steadyRecompilations,
            GpuTimingNote: gpuNote);

        return new ExtendedVisualPerformanceMeasurement(
            Core: core,
            P99ToMedianRatio: p99ToMedian,
            VramLeakDeltaBytes: vramLeakDelta,
            BudgetLocalBytes: budget.LocalBudgetBytes,
            BudgetLocalUsageBytes: budget.LocalUsageBytes,
            BudgetNonLocalBytes: budget.NonLocalBudgetBytes,
            BudgetNonLocalUsageBytes: budget.NonLocalUsageBytes,
            DedicatedVideoMemoryBytes: budget.DedicatedVideoMemoryBytes,
            MdiCallsPerFrame: steadyMdiCalls,
            MdiDrawsPerFrame: steadyMdiDraws,
            MdiCommandsPerFrame: steadyMdiCommands,
            BindlessActive: bindlessActive,
            IndirectCountActive: indirectCountActive,
            IndirectDrawsPerFrame: indirectDraws,
            PipelineCacheBytes: pipelineCacheBytes,
            DescriptorSetsAllocatedPerFrame: descAllocPerFrame,
            DescriptorSetsReusedPerFrame: descReusePerFrame,
            RenderPassesBegunPerFrame: renderPassesPerFrame,
            DrawTimePipelineCompilations: drawTimePsoCompiles,
            SubmissionsPerFrame: submissionsPerFrame,
            GpuWaitsPerFrame: gpuWaitsPerFrame,
            SteadyStateDescriptorChurn: descAllocPerFrame,
            ShaderRoutes: buildRouteTelemetry?.Invoke(renderedDrawCount));
    }

    private static VisualBackendComparisonSummary CompareCapturedImages(VisualImageBuffer? reference, VisualImageBuffer? candidate)
    {
        if (reference == null || candidate == null)
        {
            return new VisualBackendComparisonSummary(0.0, double.NaN, double.NaN, int.MaxValue, 0.0, false);
        }

        var (metrics, _, passed, _) = VisualImageMetrics.Compare(reference, candidate);
        return new VisualBackendComparisonSummary(
            Ssim: metrics.Ssim,
            MaeRgb: metrics.MaeRgb,
            RmseRgb: metrics.RmseRgb,
            MaxAbsDiffRgb: metrics.MaxAbsDiffRgb,
            PsnrDb: metrics.PsnrDb,
            Passed: passed);
    }

    private static HighDrawSceneBenchmarkOptions ApplyWorkloadPresetDefaults(HighDrawSceneBenchmarkOptions opts) =>
        opts.WorkloadPreset switch
        {
            OffscreenWorkloadPreset.CpuDrawBound => opts with
            {
                EnableShadows = true,
                TransparentFraction = 0f,
                OcclusionFraction = 0f
            },
            OffscreenWorkloadPreset.GpuFillBound => opts with
            {
                EnableShadows = opts.EnableShadows,
                OcclusionFraction = opts.OcclusionFraction > 0f ? opts.OcclusionFraction : 0.75f,
                TransparentFraction = opts.TransparentFraction > 0f ? opts.TransparentFraction : 0.35f
            },
            OffscreenWorkloadPreset.BandwidthBound => opts with
            {
                IncludeExtendedPbr = true
            },
            OffscreenWorkloadPreset.SubmitBound => opts with
            {
                EnableShadows = false,
                TransparentFraction = 0f,
                OcclusionFraction = 0f
            },
            OffscreenWorkloadPreset.MaterialHeavy => opts with
            {
                IncludeExtendedPbr = true
            },
            _ => opts
        };

    private static void MoveProceduralCamera(
        VisualCameraSettings baseCamera,
        OffscreenCameraPattern pattern,
        int frameIndex,
        int frameCount,
        int width,
        int height,
        IReadOnlyList<Scene3DShaderDraw> draws,
        ref NumericsMatrix4x4 viewUnity,
        ref NumericsMatrix4x4 projUnity,
        ref NumericsVector3 eyeUnity,
        ref Scene3DEffectiveLighting lighting,
        ref float cameraNear,
        ref float cameraFar)
    {
        float t = frameCount > 1 ? (float)frameIndex / (frameCount - 1) : 0f;
        var basePos = new NumericsVector3(baseCamera.Position[0], baseCamera.Position[1], baseCamera.Position[2]);
        NumericsVector3 pos;
        NumericsVector3 lookTarget = new(0f, 0.5f, 0f);
        if (pattern == OffscreenCameraPattern.Orbit)
        {
            float radius = MathF.Max(2f, MathF.Sqrt(basePos.X * basePos.X + basePos.Z * basePos.Z));
            float angle = t * MathF.PI * 2f;
            pos = new NumericsVector3(MathF.Sin(angle) * radius, basePos.Y, -MathF.Cos(angle) * radius);
        }
        else
        {
            float forwardTravel = (t - 0.5f) * MathF.Max(8f, MathF.Abs(basePos.Z) * 0.7f);
            float sway = MathF.Sin(t * MathF.PI * 4f) * 2.5f;
            pos = new NumericsVector3(sway, 1.75f, basePos.Z + forwardTravel);
            lookTarget = new NumericsVector3(sway * 0.5f, 1.5f, pos.Z + 12f);
        }
        var fwd = NumericsVector3.Normalize(lookTarget - pos);
        var stepCam = baseCamera with
        {
            Position = [pos.X, pos.Y, pos.Z],
            Forward = [fwd.X, fwd.Y, fwd.Z],
            Up = [0f, 1f, 0f]
        };
        var resolvedCamera = Scene3DVisualCaptureService.ResolveCaptureCamera(
            stepCam, width, height, lighting.Camera is { } active ? [active] : null);
        resolvedCamera = Scene3DVisualCaptureService.ApplyInspectionGrading(resolvedCamera, lighting.Environment);
        (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(
            resolvedCamera.View, resolvedCamera.Projection(width, height), resolvedCamera.PositionRH);
        lighting = lighting with { Camera = resolvedCamera };
        cameraNear = resolvedCamera.NearClip;
        cameraFar = resolvedCamera.FarClip;
        if (draws is IList<Scene3DShaderDraw> mutable)
        {
            var fwdUnity = NumericsVector3.Normalize(new NumericsVector3(-resolvedCamera.ForwardRH.X, resolvedCamera.ForwardRH.Y, resolvedCamera.ForwardRH.Z));
            for (int i = 0; i < mutable.Count; i++)
            {
                var d = mutable[i];
                mutable[i] = d with { ViewDepth = NumericsVector3.Dot(d.WorldCenterUnity - eyeUnity, fwdUnity) };
            }
        }
    }

    private static void ApplyDynamicDrawUpdates(
        IList<Scene3DShaderDraw> draws,
        int frameIndex,
        OffscreenCameraPattern pattern,
        NumericsVector3 eye,
        int firstDynamicDrawIndex)
    {
        int startIndex = Math.Max(1, firstDynamicDrawIndex);
        if (draws.Count <= startIndex) return;
        float phase = frameIndex * 0.12f;
        int stride = pattern == OffscreenCameraPattern.StreamingUpdates ? 4 : 1;
        int start = startIndex + (frameIndex % stride);
        for (int i = start; i < draws.Count; i += stride)
        {
            var d = draws[i];
            float dy = MathF.Sin(phase + i * 0.07f) * 0.25f;
            float angle = phase * 0.5f + (i % 16) * (MathF.PI / 8f);
            float scale = d.WorldBoundsExtentUnity.X * 2f;
            if (!float.IsFinite(scale) || scale <= 0f) scale = 1f;
            var center = new NumericsVector3(d.WorldUnity.M41, d.WorldCenterUnity.Y + dy * 0.1f, d.WorldUnity.M43);
            var world = NumericsMatrix4x4.CreateScale(scale)
                * NumericsMatrix4x4.CreateRotationY(angle)
                * NumericsMatrix4x4.CreateTranslation(center);
            draws[i] = d with
            {
                WorldUnity = world,
                WorldCenterUnity = center,
                ViewDepth = NumericsVector3.Distance(center, eye)
            };
        }
    }

    private static (
        List<SyntheticMeshAsset> Meshes,
        List<SyntheticMaterialAsset> Materials,
        Scene3DShaderDraw[] Draws,
        VisualCameraSettings Camera,
        Scene3DEffectiveLighting Lighting,
        HashSet<int> ExtendedMaterialKeys,
        int FirstDynamicDrawIndex)
        BuildHighDrawCountScene(HighDrawSceneBenchmarkOptions opts)
    {
        var (cubeVerts, cubeIndices) = BuildUnitBoxMesh();
        var (planeVerts, planeIndices) = BuildGroundQuadMesh();
        var meshes = new List<SyntheticMeshAsset>(Math.Max(2, opts.GeometryVariants + 1))
        {
            new(1, cubeVerts, cubeIndices),
            new(2, planeVerts, planeIndices)
        };
        for (int g = 1; g < opts.GeometryVariants; g++)
        {
            var (gv, gi) = BuildProceduralGeometryVariant(g);
            meshes.Add(new SyntheticMeshAsset(g + 2, gv, gi));
        }

        bool isBandwidth = opts.WorkloadPreset == OffscreenWorkloadPreset.BandwidthBound;
        bool isMaterialHeavy = opts.WorkloadPreset == OffscreenWorkloadPreset.MaterialHeavy;
        bool isFillBound = opts.WorkloadPreset == OffscreenWorkloadPreset.GpuFillBound;
        var albedoTex = CreateProceduralAlbedoTexture(isBandwidth ? 128 : 4, 0);
        var normalTex = CreateProceduralNormalTexture(isBandwidth ? 128 : 4);
        var maskTex = CreateProceduralMaskTexture(isBandwidth ? 128 : 4);

        var materials = new List<SyntheticMaterialAsset>(opts.MaterialVariants + 1);
        var extendedKeys = new HashSet<int>();
        materials.Add(new SyntheticMaterialAsset(
            1,
            new FallbackPbrMaterialData(
                BaseColorLinear: new NumericsVector4(0.32f, 0.34f, 0.37f, 1f),
                EmissionColorLinear: NumericsVector4.Zero,
                UvScaleOffset: new NumericsVector4(8f, 8f, 0f, 0f),
                Metallic: 0.05f,
                Smoothness: 0.35f,
                BaseMap: albedoTex)));

        int transparentCount = opts.TransparentFraction > 0f
            ? Math.Max(1, (int)MathF.Round(opts.MaterialVariants * opts.TransparentFraction))
            : 0;

        for (int i = 0; i < opts.MaterialVariants; i++)
        {
            int matKey = i + 2;
            float t = opts.MaterialVariants > 1 ? (float)i / (opts.MaterialVariants - 1) : 0f;
            float hue = t * MathF.PI * 2f;
            bool isTransparent = transparentCount > 0
                && ((long)i * transparentCount) / opts.MaterialVariants != ((long)(i + 1) * transparentCount) / opts.MaterialVariants;
            float alpha = isTransparent ? 0.55f : 1f;
            var color = new NumericsVector4(
                0.30f + 0.45f * (0.5f + 0.5f * MathF.Sin(hue)),
                0.30f + 0.45f * (0.5f + 0.5f * MathF.Sin(hue + 2.094f)),
                0.30f + 0.45f * (0.5f + 0.5f * MathF.Sin(hue + 4.188f)),
                alpha);
            bool extended = isMaterialHeavy || (opts.IncludeExtendedPbr && (i % 4 == 0));
            var matAlbedo = isBandwidth ? CreateProceduralAlbedoTexture(64, i + 1) : albedoTex;
            var data = new FallbackPbrMaterialData(
                BaseColorLinear: color,
                EmissionColorLinear: (i % 16 == 15) ? new NumericsVector4(color.X * 0.4f, color.Y * 0.4f, color.Z * 0.4f, 1f) : NumericsVector4.Zero,
                UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                Metallic: (i % 2 == 0) ? 0.1f + 0.8f * t : 0.0f,
                Smoothness: 0.2f + 0.72f * t,
                AlphaMode: isTransparent ? 2 : 0,
                MaskMode: FallbackMaskPackingMode.HdrpUrpMaskMap,
                RenderQueue: isTransparent ? 3000 : 2000,
                BaseMap: matAlbedo,
                NormalMap: normalTex,
                MaskMap: maskTex)
            {
                ClearCoat = extended ? 0.75f : 0f,
                ClearCoatRoughness = 0.12f,
                Anisotropy = extended && (i % 8 == 0 || isMaterialHeavy) ? 0.45f : 0f,
                IsSpecularWorkflow = extended && (i % 12 == 0),
                SpecularColorLinear = new NumericsVector3(0.45f, 0.40f, 0.35f),
                DetailAlbedoMap = extended ? matAlbedo : null,
                DetailNormalMap = extended ? normalTex : null,
                DetailUvScaleOffset = new NumericsVector4(2f, 2f, 0f, 0f),
                DetailAlbedoScale = 0.5f,
                DetailNormalScale = 0.5f
            };
            materials.Add(new SyntheticMaterialAsset(matKey, data));
            if (extended)
            {
                extendedKeys.Add(matKey);
            }
        }

        int gridSide = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(opts.DrawCount)));
        float spacing = isFillBound ? 0.9f : 1.6f;
        float halfSpan = (gridSide - 1) * spacing * 0.5f;
        float farDist = MathF.Max(220f, gridSide * spacing * 6f);
        var eyeLh = isFillBound
            ? new NumericsVector3(0f, 2.2f, -halfSpan * 1.15f - 3.0f)
            : new NumericsVector3(0f, halfSpan * 0.55f + 4.5f, -halfSpan * 1.95f - 6.0f);
        var targetLh = new NumericsVector3(0f, 0.5f, 0f);
        var fwdLh = NumericsVector3.Normalize(targetLh - eyeLh);

        var camera = new VisualCameraSettings(
            Name: "HighDrawBenchmarkCamera",
            Position: [eyeLh.X, eyeLh.Y, eyeLh.Z],
            RotationEuler: [0f, 0f, 0f],
            Forward: [fwdLh.X, fwdLh.Y, fwdLh.Z],
            Up: [0f, 1f, 0f],
            FieldOfView: 48f,
            Orthographic: false,
            OrthographicSize: 5f,
            NearClip: 0.1f,
            FarClip: farDist,
            ClearFlags: "Skybox",
            BackgroundColor: [0.14f, 0.17f, 0.22f, 1f],
            AllowHdr: true,
            AllowMsaa: false);

        var lighting = SyntheticVisualReferenceBuilder.BuildReferenceScene(opts.Width, opts.Height).EffectiveLighting;
        int occluderCount = opts.OcclusionFraction > 0f ? Math.Max(1, (int)MathF.Ceiling(gridSide / 6f)) : 0;
        var draws = new Scene3DShaderDraw[opts.DrawCount + 1 + occluderCount];
        float groundScale = MathF.Max(40f, gridSide * spacing * 1.5f);
        draws[0] = new Scene3DShaderDraw(
            ItemIndex: 0,
            MaterialKey: 1,
            MeshKey: 2,
            WorldUnity: NumericsMatrix4x4.CreateScale(groundScale, 1f, groundScale) * NumericsMatrix4x4.CreateTranslation(0f, -0.6f, 0f),
            ViewDepth: NumericsVector3.Distance(eyeLh, new NumericsVector3(0f, -0.6f, 0f)),
            IsFallbackPbr: true,
            CastShadows: Renderer.ShadowCastingModeOff,
            ReceiveShadows: 1,
            WorldCenterUnity: new NumericsVector3(0f, -0.6f, 0f),
            WorldBoundsExtentUnity: new NumericsVector3(groundScale * 0.5f, 0.05f, groundScale * 0.5f));

        int occludedObjects = opts.OcclusionFraction > 0f
            ? (int)MathF.Round(opts.DrawCount * opts.OcclusionFraction)
            : 0;
        for (int o = 0; o < occluderCount; o++)
        {
            float wallZ = -halfSpan * 0.35f + o * (spacing * 2.5f);
            float wallW = MathF.Max(4f, halfSpan * 1.8f);
            float wallH = MathF.Max(4f, gridSide * 0.35f);
            var wallPos = new NumericsVector3(0f, wallH * 0.45f, wallZ);
            var wallScale = new NumericsVector3(wallW, wallH, 0.45f);
            draws[1 + o] = new Scene3DShaderDraw(
                ItemIndex: 1 + o,
                MaterialKey: 1,
                MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateScale(wallScale) * NumericsMatrix4x4.CreateTranslation(wallPos),
                ViewDepth: NumericsVector3.Dot(wallPos - eyeLh, fwdLh),
                IsFallbackPbr: true,
                CastShadows: opts.EnableShadows ? Renderer.ShadowCastingModeOn : Renderer.ShadowCastingModeOff,
                ReceiveShadows: 1,
                WorldCenterUnity: wallPos,
                WorldBoundsExtentUnity: wallScale * 0.5f);
        }

        for (int i = 0; i < opts.DrawCount; i++)
        {
            int xIdx = i % gridSide;
            int zIdx = (i / gridSide) % gridSide;
            int yIdx = i / (gridSide * gridSide);
            bool behindOccluder = i < occludedObjects;
            float zPos = behindOccluder
                ? (zIdx % Math.Max(1, gridSide / 2)) * spacing * 0.6f + 1.5f
                : zIdx * spacing - halfSpan;
            float yOffset = behindOccluder
                ? (yIdx * spacing + 0.3f * (xIdx % 3))
                : (yIdx * spacing + 0.15f * ((xIdx + zIdx) % 3));
            var pos = new NumericsVector3(xIdx * spacing - halfSpan, yOffset, zPos);
            float yaw = (i % 16) * (MathF.PI / 8f);
            float scale = isFillBound ? (1.8f + 0.4f * (i % 3)) : (0.72f + 0.18f * (i % 4));
            var world = NumericsMatrix4x4.CreateScale(scale)
                * NumericsMatrix4x4.CreateRotationY(yaw)
                * NumericsMatrix4x4.CreateTranslation(pos);
            int matKey = 2 + (i % opts.MaterialVariants);
            int meshVariant = opts.GeometryVariants > 1 ? (i % opts.GeometryVariants) : 0;
            int meshKey = meshVariant == 0 ? 1 : meshVariant + 2;
            draws[1 + occluderCount + i] = new Scene3DShaderDraw(
                ItemIndex: 1 + occluderCount + i,
                MaterialKey: matKey,
                MeshKey: meshKey,
                WorldUnity: world,
                ViewDepth: NumericsVector3.Dot(pos - eyeLh, fwdLh),
                IsFallbackPbr: true,
                CastShadows: opts.EnableShadows && yIdx == 0 ? Renderer.ShadowCastingModeOn : Renderer.ShadowCastingModeOff,
                ReceiveShadows: 1,
                WorldCenterUnity: pos,
                WorldBoundsExtentUnity: new NumericsVector3(scale * 0.5f));
        }

        return (meshes, materials, draws, camera, lighting, extendedKeys, 1 + occluderCount);
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) BuildProceduralGeometryVariant(int variantIndex)
    {
        int sides = 4 + (variantIndex % 12);
        int rings = 2 + ((variantIndex / 3) % 4);
        int vertCount = (rings + 1) * sides;
        int idxCount = rings * sides * 6;
        var verts = new ShaderPreviewRenderer.Vertex[vertCount];
        var indices = new uint[idxCount];
        float pinch = 0.35f + 0.15f * (variantIndex % 4);
        for (int r = 0; r <= rings; r++)
        {
            float v = (float)r / rings;
            float y = v - 0.5f;
            float radius = 0.5f * (1f - pinch * MathF.Abs(2f * v - 1f));
            for (int s = 0; s < sides; s++)
            {
                float u = (float)s / sides;
                float a = u * MathF.PI * 2f;
                float nx = MathF.Cos(a);
                float nz = MathF.Sin(a);
                int idx = r * sides + s;
                verts[idx] = new ShaderPreviewRenderer.Vertex(
                    Position: new NumericsVector4(nx * radius, y, nz * radius, 1f),
                    Normal: new NumericsVector4(NumericsVector3.Normalize(new NumericsVector3(nx, 0.25f * (2f * v - 1f), nz)), 0f),
                    Tangent: new NumericsVector4(-nz, 0f, nx, 1f),
                    Color: NumericsVector4.One,
                    Uv: new NumericsVector4(u, v, 0f, 0f),
                    BlendWeights: NumericsVector4.UnitX);
            }
        }
        int o = 0;
        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < sides; s++)
            {
                int nextS = (s + 1) % sides;
                uint i0 = (uint)(r * sides + s);
                uint i1 = (uint)(r * sides + nextS);
                uint i2 = (uint)((r + 1) * sides + s);
                uint i3 = (uint)((r + 1) * sides + nextS);
                indices[o++] = i0;
                indices[o++] = i2;
                indices[o++] = i1;
                indices[o++] = i1;
                indices[o++] = i2;
                indices[o++] = i3;
            }
        }
        return (verts, indices);
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) BuildUnitBoxMesh()
    {
        var verts = new ShaderPreviewRenderer.Vertex[24];
        var indices = new uint[36];
        NumericsVector3[] normals =
        [
            NumericsVector3.UnitZ, -NumericsVector3.UnitZ,
            NumericsVector3.UnitX, -NumericsVector3.UnitX,
            NumericsVector3.UnitY, -NumericsVector3.UnitY
        ];
        NumericsVector3[] tangents =
        [
            NumericsVector3.UnitX, -NumericsVector3.UnitX,
            -NumericsVector3.UnitZ, NumericsVector3.UnitZ,
            NumericsVector3.UnitX, NumericsVector3.UnitX
        ];
        NumericsVector3[][] corners =
        [
            [new(-0.5f, -0.5f, 0.5f), new(0.5f, -0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, 0.5f)],
            [new(0.5f, -0.5f, -0.5f), new(-0.5f, -0.5f, -0.5f), new(-0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, -0.5f)],
            [new(0.5f, -0.5f, 0.5f), new(0.5f, -0.5f, -0.5f), new(0.5f, 0.5f, -0.5f), new(0.5f, 0.5f, 0.5f)],
            [new(-0.5f, -0.5f, -0.5f), new(-0.5f, -0.5f, 0.5f), new(-0.5f, 0.5f, 0.5f), new(-0.5f, 0.5f, -0.5f)],
            [new(-0.5f, 0.5f, 0.5f), new(0.5f, 0.5f, 0.5f), new(0.5f, 0.5f, -0.5f), new(-0.5f, 0.5f, -0.5f)],
            [new(-0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, -0.5f), new(0.5f, -0.5f, 0.5f), new(-0.5f, -0.5f, 0.5f)]
        ];
        NumericsVector2[] uvs = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
        for (int f = 0; f < 6; f++)
        {
            int vb = f * 4;
            int ib = f * 6;
            for (int c = 0; c < 4; c++)
            {
                verts[vb + c] = new ShaderPreviewRenderer.Vertex(
                    Position: new NumericsVector4(corners[f][c], 1f),
                    Normal: new NumericsVector4(normals[f], 0f),
                    Tangent: new NumericsVector4(tangents[f], 1f),
                    Color: NumericsVector4.One,
                    Uv: new NumericsVector4(uvs[c], 0f, 0f),
                    BlendWeights: NumericsVector4.UnitX);
            }
            indices[ib] = (uint)vb;
            indices[ib + 1] = (uint)(vb + 1);
            indices[ib + 2] = (uint)(vb + 2);
            indices[ib + 3] = (uint)vb;
            indices[ib + 4] = (uint)(vb + 2);
            indices[ib + 5] = (uint)(vb + 3);
        }
        return (verts, indices);
    }

    private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) BuildGroundQuadMesh()
    {
        var n = new NumericsVector4(0f, 1f, 0f, 0f);
        var t = new NumericsVector4(1f, 0f, 0f, 1f);
        ShaderPreviewRenderer.Vertex[] verts =
        [
            new(new(-0.5f, 0f, 0.5f, 1f), n, t, NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(0.5f, 0f, 0.5f, 1f), n, t, NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(0.5f, 0f, -0.5f, 1f), n, t, NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-0.5f, 0f, -0.5f, 1f), n, t, NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        return (verts, indices);
    }

    private static ShaderPreviewTexture CreateProceduralAlbedoTexture(int size = 4, int seed = 0)
    {
        byte[] px = new byte[size * size * 4];
        byte shift = (byte)(seed * 37);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int o = (y * size + x) * 4;
                bool checker = ((x + y) & 1) == 0;
                px[o] = (byte)(checker ? Math.Clamp(220 - (shift & 63), 64, 255) : Math.Clamp(176 + (shift & 31), 64, 255));
                px[o + 1] = checker ? (byte)220 : (byte)182;
                px[o + 2] = (byte)(checker ? Math.Clamp(224 - ((shift >> 2) & 63), 64, 255) : Math.Clamp(190 + ((shift >> 2) & 31), 64, 255));
                px[o + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px, 1, 0, 1, 0f, Srgb: true);
    }

    private static ShaderPreviewTexture CreateProceduralNormalTexture(int size = 4)
    {
        byte[] px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int o = (y * size + x) * 4;
                px[o] = (byte)(124 + (x & 1) * 8);
                px[o + 1] = (byte)(124 + (y & 1) * 8);
                px[o + 2] = 255;
                px[o + 3] = 255;
            }
        }
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px, 1, 0, 1, 0f, Srgb: false);
    }

    private static ShaderPreviewTexture CreateProceduralMaskTexture(int size = 4)
    {
        byte[] px = new byte[size * size * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = 128;
            px[i + 1] = 235;
            px[i + 2] = 0;
            px[i + 3] = 180;
        }
        return new ShaderPreviewTexture(size, size, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px, 1, 0, 1, 0f, Srgb: false);
    }

    private static Scene3DCameraInfo? FindActiveBenchmarkCamera(Scene3DPreviewSnapshot snapshot) =>
        snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true, IsMain: true, IsOverlay: false })
        ?? snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true, IsOverlay: false })
        ?? snapshot.Environment?.Cameras.FirstOrDefault(static c => c is { IsActive: true });

    private static VisualCameraSettings ResolveDefaultBenchmarkCamera(Scene3DPreviewSnapshot snapshot)
    {
        var sceneCam = FindActiveBenchmarkCamera(snapshot);
        if (sceneCam != null)
        {
            var posLh = new NumericsVector3(-sceneCam.PositionRH.X, sceneCam.PositionRH.Y, sceneCam.PositionRH.Z);
            var fwdLh = NumericsVector3.Normalize(new NumericsVector3(-sceneCam.ForwardRH.X, sceneCam.ForwardRH.Y, sceneCam.ForwardRH.Z));
            var upLh = NumericsVector3.Normalize(new NumericsVector3(-sceneCam.UpRH.X, sceneCam.UpRH.Y, sceneCam.UpRH.Z));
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
                ClearFlags: sceneCam.ClearFlags switch
                {
                    Scene3DCameraInfo.ClearFlagsSolidColor => "SolidColor",
                    Scene3DCameraInfo.ClearFlagsDepth => "Depth",
                    Scene3DCameraInfo.ClearFlagsNothing => "Nothing",
                    _ => "Skybox"
                },
                BackgroundColor: [sceneCam.BackgroundColor.X, sceneCam.BackgroundColor.Y, sceneCam.BackgroundColor.Z, sceneCam.BackgroundColor.W],
                AllowHdr: sceneCam.AllowHdr ?? true,
                AllowMsaa: sceneCam.AllowMsaa ?? false,
                CullingMask: sceneCam.CullingMask);
        }

        var fMin = snapshot.FocusBoundsMin;
        var fMax = snapshot.FocusBoundsMax;
        if ((fMax - fMin).LengthSquared() < 1e-6f)
        {
            fMin = snapshot.BoundsMin;
            fMax = snapshot.BoundsMax;
        }
        var centerRh = (fMin + fMax) * 0.5f;
        var centerLh = new NumericsVector3(-centerRh.X, centerRh.Y, centerRh.Z);
        float radius = MathF.Max(1f, (fMax - fMin).Length() * 0.5f);
        var eyeLh = centerLh + new NumericsVector3(radius * 0.55f, radius * 0.35f, -radius * 1.9f);
        var dirLh = NumericsVector3.Normalize(centerLh - eyeLh);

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

    private static bool? ParseColorSpaceOverride(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "linear" => true,
            "gamma" => false,
            _ => null
        };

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

    private readonly record struct BenchmarkMeshUpload(int Key, bool Empty, string? Error);

    internal static bool IsEmptyTriangleSlice(SubMesh[]? parts, int first, int count)
    {
        // Processing can also clear the index count of lines and points.
        // Only an explicit, entirely empty triangle range proves a no-op.
        if (parts == null || first < 0 || count <= 0 || count > parts.Length - first)
            return false;
        for (int i = first; i < first + count; i++)
            if (parts[i] is not { topology: GfxPrimitiveType.Triangles, indexCount: 0, vertexCount: 0 })
                return false;
        return true;
    }

    private static BenchmarkMeshUpload UploadBenchmarkMesh(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Dictionary<int, BenchmarkMeshUpload> uploadedMeshKeys,
        CancellationToken cancellationToken)
    {
        if (meshIndex < 0 || meshIndex >= snapshot.UniqueMeshes.Count)
            return new(0, false, $"Mesh index {meshIndex} outside the scene snapshot.");
        if (uploadedMeshKeys.TryGetValue(meshIndex, out var cached))
            return cached;

        int key = Scene3DShaderKeyCodec.SessionShaderMeshKey(meshIndex);
        try
        {
            var unique = snapshot.UniqueMeshes[meshIndex];
            var prepared = session.TryPrepareSplitMesh(snapshot, meshIndex, unique.PreparedGeometry, cancellationToken);
            if (prepared != null && (prepared.PrepackedSplit != null || (prepared.Vertices.Length > 0 && prepared.Indices.Length >= 3)))
            {
                SceneMeshPacking.UploadPreparedMesh(renderer, key, prepared);
                return uploadedMeshKeys[meshIndex] = new(key, false, null);
            }

            var payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(unique);
            if (payload.IsValid)
            {
                var converted = Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
                renderer.AddMesh(key, converted.Vertices, converted.Indices);
                return uploadedMeshKeys[meshIndex] = new(key, false, null);
            }
            if (unique.SourceMesh is { } source && source.m_PathID == unique.MeshPathId &&
                source.assetsFile?.fileName == unique.MeshSourceFileName &&
                unique.TerrainPatch == null && unique.ColliderGeometry == null &&
                IsEmptyTriangleSlice(source.m_SubMeshes, unique.FirstSubMesh, unique.SubMeshCount))
                return uploadedMeshKeys[meshIndex] = new(0, true, null);
            return uploadedMeshKeys[meshIndex] = new(0, false,
                $"Mesh {meshIndex}, first submesh {unique.FirstSubMesh}, count {unique.SubMeshCount} yielded no drawable geometry.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not GpuMemoryAllocationException)
        {
            Logger.Warning($"Benchmark mesh index {meshIndex} skipped: {ex.Message}");
            return uploadedMeshKeys[meshIndex] = new(0, false, $"Mesh {meshIndex}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void TryUploadBenchmarkFallbackTextures(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<string, SerializedFile> serializedFilesByName,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        HashSet<(int TextureIndex, bool Srgb)> uploaded,
        Dictionary<int, Scene3DFallbackTextureMetadata> textureMeta)
    {
        TryUploadOneFallbackTexture(renderer, snapshot, serializedFilesByName, item.TextureIndex, srgb: true, preserveAlpha: item.PreserveAlpha, cache, uploaded, textureMeta);
        TryUploadOneFallbackTexture(renderer, snapshot, serializedFilesByName, item.NormalTextureIndex, srgb: false, preserveAlpha: true, cache, uploaded, textureMeta);
        TryUploadOneFallbackTexture(renderer, snapshot, serializedFilesByName, item.MaskTextureIndex, srgb: false, preserveAlpha: true, cache, uploaded, textureMeta);
        TryUploadOneFallbackTexture(renderer, snapshot, serializedFilesByName, item.EmissionTextureIndex, srgb: true, preserveAlpha: false, cache, uploaded, textureMeta);
    }

    private static void TryUploadOneFallbackTexture(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<string, SerializedFile> serializedFilesByName,
        int textureIndex,
        bool srgb,
        bool preserveAlpha,
        ShaderPreviewSceneCache cache,
        HashSet<(int TextureIndex, bool Srgb)> uploaded,
        Dictionary<int, Scene3DFallbackTextureMetadata> textureMeta)
    {
        if (textureIndex < 0 || textureIndex >= snapshot.UniqueTextures.Count || uploaded.Contains((textureIndex, srgb)))
        {
            return;
        }

        try
        {
            Texture2D? sourceTex = null;
            if (snapshot.DirectTexturesByIndex != null && snapshot.DirectTexturesByIndex.TryGetValue(textureIndex, out var directTex))
            {
                sourceTex = directTex;
            }
            else
            {
                var texRef = snapshot.UniqueTextures[textureIndex];
                if (!string.IsNullOrWhiteSpace(texRef.AssetUniqueId))
                {
                    int hashIdx = texRef.AssetUniqueId.LastIndexOf('#');
                    if (hashIdx > 0 && long.TryParse(texRef.AssetUniqueId.AsSpan(hashIdx + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long pathId))
                    {
                        var filePart = texRef.AssetUniqueId[..hashIdx];
                        if ((serializedFilesByName.TryGetValue(filePart, out var sf)
                                || serializedFilesByName.TryGetValue(Path.GetFileName(filePart), out sf))
                            && sf.TryGetObject(pathId, out var obj)
                            && obj is Texture2D resolvedTex)
                        {
                            sourceTex = resolvedTex;
                        }
                    }
                }
            }

            if (sourceTex != null)
            {
                var decoded = ShaderPreviewService.ReadTexture(sourceTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: srgb, cache);
                if (decoded is { Dimension: ShaderPreviewTextureDimension.Texture2D })
                {
                    renderer.UploadFallbackSceneTexture(textureIndex, decoded, srgb);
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
                uploaded.Add((textureIndex, srgb));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not GpuMemoryAllocationException)
        {
            Logger.Warning($"Benchmark fallback texture index {textureIndex} skipped: {ex.Message}");
        }
    }

    private static PreviewShaderIrFormat? DetectPrimaryShaderIrFormat(ShaderPreviewScene scene)
    {
        PreviewShaderIrFormat? detected = null;
        for (int i = 0; i < scene.Operations.Count; i++)
        {
            if (scene.Operations[i] is not ShaderPreviewProgramOperation progOp)
            {
                continue;
            }
            foreach (var stage in progOp.Stages)
            {
                if (stage.Bytecode == null || stage.Bytecode.Length == 0)
                {
                    continue;
                }
                try
                {
                    var fmt = VulkanShaderFormatDetector.Detect(stage.Bytecode);
                    if (fmt == PreviewShaderIrFormat.Dxil)
                    {
                        return PreviewShaderIrFormat.Dxil;
                    }
                    if (fmt == PreviewShaderIrFormat.SpirV && detected != PreviewShaderIrFormat.Dxbc)
                    {
                        detected = PreviewShaderIrFormat.SpirV;
                    }
                    else if (fmt == PreviewShaderIrFormat.Dxbc)
                    {
                        detected = PreviewShaderIrFormat.Dxbc;
                    }
                }
                catch (InvalidDataException)
                {
                }
                catch (NotSupportedException)
                {
                }
            }
        }
        return detected;
    }

    private static bool IsExtendedFallbackMaterial(FallbackPbrMaterialData data) =>
        data.IsSpecularWorkflow
        || data.DetailAlbedoMap != null
        || data.DetailNormalMap != null
        || data.HeightMap != null
        || data.ClearCoat > 0f
        || MathF.Abs(data.Anisotropy) > 1e-5f
        || data.Transmission > 0f
        || data.SubsurfaceMask > 0f
        || data.Stencil != null;

    public static VisualPerformanceComparisonReport BuildComparisonReport(
        IReadOnlyList<VisualPerformanceMeasurement> current,
        IReadOnlyList<VisualPerformanceMeasurement>? baseline = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        var baselineByKey = baseline != null
            ? baseline.ToDictionary(static m => (m.SceneName, m.BackendKind))
            : new Dictionary<(string, ShaderPreviewBackendKind), VisualPerformanceMeasurement>();

        var deltas = new List<VisualPerformanceDelta>(current.Count);
        for (int i = 0; i < current.Count; i++)
        {
            var cur = current[i];
            baselineByKey.TryGetValue((cur.SceneName, cur.BackendKind), out var prev);
            double? ttffPct = prev is { TimeToFirstFrameMs: > 0 }
                ? (cur.TimeToFirstFrameMs - prev.TimeToFirstFrameMs) * 100.0 / prev.TimeToFirstFrameMs
                : null;
            double? cpuPct = prev is { CpuFrameMeanMs: > 0 }
                ? (cur.CpuFrameMeanMs - prev.CpuFrameMeanMs) * 100.0 / prev.CpuFrameMeanMs
                : null;
            deltas.Add(new VisualPerformanceDelta(
                SceneName: cur.SceneName,
                BackendName: cur.BackendName,
                BaselineFirstFrameMs: prev?.TimeToFirstFrameMs,
                CurrentFirstFrameMs: cur.TimeToFirstFrameMs,
                FirstFrameDeltaPercent: ttffPct,
                BaselineCpuFrameMs: prev?.CpuFrameMeanMs,
                CurrentCpuFrameMs: cur.CpuFrameMeanMs,
                CpuFrameDeltaPercent: cpuPct,
                BaselineGpuFrameMs: prev?.GpuFrameMeanMs,
                CurrentGpuFrameMs: cur.GpuFrameMeanMs,
                BaselineVramPeakBytes: prev?.VramTotalPeakBytes,
                CurrentVramPeakBytes: cur.VramTotalPeakBytes,
                CurrentShaderRecompilationsSteadyState: cur.ShaderRecompilationsSteadyState,
                CurrentVramAfterResetBytes: cur.VramAfterResetBytes));
        }

        return new VisualPerformanceComparisonReport(DateTimeOffset.UtcNow, current, deltas);
    }

    private static double ComputePercentileSorted(List<double> sorted, double percentile)
    {
        if (sorted.Count == 0) return 0.0;
        if (sorted.Count == 1) return sorted[0];
        double rank = Math.Clamp(percentile, 0.0, 1.0) * (sorted.Count - 1);
        int lo = (int)Math.Floor(rank);
        int hi = Math.Min(sorted.Count - 1, lo + 1);
        double frac = rank - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }
}
