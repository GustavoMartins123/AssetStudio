#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services.Scene3D;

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

public static class VisualPerformanceBenchmark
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
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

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
        var (viewUnity, projUnity, eyeUnity) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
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
                gpuSamples.Add(gm.DrawMilliseconds + gm.PostProcessingMilliseconds + gm.OutputMilliseconds);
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
