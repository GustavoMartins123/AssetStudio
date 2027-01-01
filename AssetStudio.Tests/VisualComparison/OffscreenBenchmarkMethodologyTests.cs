#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.VisualComparison;
using Xunit;

namespace AssetStudio.Tests.VisualComparison;

[Collection("ProjectCloseMemoryRelease")]
public sealed class OffscreenBenchmarkMethodologyTests
{
    private static bool ForceSoftware => GraphicsTestProfile.Software;

    [Fact]
    public void OffscreenScenario_ValidatesZeroReadbackAndWorkloadParameters()
    {
        var valid = new OffscreenScenario("rev", ".", ShaderPreviewBackendKind.Direct3D12, 64, 64, 1, 4,
            DrawCount: 32, MaterialVariants: 4, Capture: false, GpuTiming: true,
            InstrumentationMode: OffscreenInstrumentationMode.Reduced,
            WorkloadPreset: OffscreenWorkloadPreset.CpuDrawBound,
            GeometryVariants: 3, TransparentFraction: 0.25f, OcclusionFraction: 0.5f,
            CameraPattern: OffscreenCameraPattern.Orbit, DynamicUpdates: true);
        valid.Validate();

        Assert.Throws<InvalidDataException>(() => (valid with { GeometryVariants = 0 }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { TransparentFraction = -0.1f }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { TransparentFraction = 1.1f }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { OcclusionFraction = float.NaN }).Validate());
        Assert.Throws<InvalidDataException>(() => (valid with { OcclusionFraction = 1.5f }).Validate());
    }

    [Fact]
    public void FrameDistribution_ReportsFullPercentilesMeanAndStdDev()
    {
        var stats = VisualPerformanceBenchmark.FrameDistribution([1, 3, 2, 4, 104]);
        Assert.NotNull(stats);
        var json = JsonSerializer.SerializeToElement(stats);
        Assert.Equal(5, json.GetProperty("count").GetInt32());
        Assert.Equal(1, json.GetProperty("min").GetDouble());
        Assert.Equal(22.8, json.GetProperty("mean").GetDouble(), 6);
        Assert.True(json.GetProperty("stddev").GetDouble() > 40.0);
        Assert.Equal(3, json.GetProperty("p50").GetDouble());
        Assert.Equal(64, json.GetProperty("p90").GetDouble(), 6);
        Assert.Equal(84, json.GetProperty("p95").GetDouble(), 6);
        Assert.Equal(100, json.GetProperty("p99").GetDouble(), 6);
        Assert.Equal(103.6, json.GetProperty("p999").GetDouble(), 6);
        Assert.Equal(104, json.GetProperty("worst").GetDouble());
    }

    [Fact]
    public void ZeroReadbackGpuTiming_MatchesFrameIdsAcrossAllAvailableBackends()
    {
        var backends = new List<ShaderPreviewBackendKind>();
        if (OperatingSystem.IsWindows())
        {
            if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11, ForceSoftware))
                backends.Add(ShaderPreviewBackendKind.Direct3D11);
            if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D12, ForceSoftware))
                backends.Add(ShaderPreviewBackendKind.Direct3D12);
        }
        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, ForceSoftware))
            backends.Add(ShaderPreviewBackendKind.Vulkan);
        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, ForceSoftware))
            backends.Add(ShaderPreviewBackendKind.OpenGL);
        Assert.NotEmpty(backends);

        foreach (var backend in backends)
        {
            var temp = Directory.CreateTempSubdirectory("assetstudio-zero-readback-");
            try
            {
                var request = new OffscreenScenario(
                    "methodology-check", temp.FullName, backend,
                    160, 120, Warmup: 2, Frames: 12,
                    DrawCount: 48, MaterialVariants: 8,
                    Capture: false, GpuTiming: true,
                    ForceSoftware: ForceSoftware,
                    Direct3D12FrameContexts: backend == ShaderPreviewBackendKind.Direct3D12 ? 2 : null);

                VisualPerformanceBenchmark.RunOffscreen(request);

                using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(temp.FullName, "report.json")));
                var root = json.RootElement;
                Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("offscreen-submit", root.GetProperty("transport").GetString());
                Assert.True(root.GetProperty("gpuTimingRequested").GetBoolean());
                Assert.Equal("content-accounted", root.GetProperty("status").GetString());
                Assert.False(File.Exists(Path.Combine(temp.FullName, "final.png")));

                var timings = root.GetProperty("timings");
                Assert.Equal(0, timings.GetProperty("gpuDuplicateFrameIds").GetInt32());
                Assert.Equal(request.Frames, timings.GetProperty("gpuMatchedSamples").GetInt32());
                Assert.Equal(0, timings.GetProperty("missingGpuSamples").GetInt32());
                Assert.True(timings.GetProperty("continuousThroughputFps").GetDouble() > 0.0);
                Assert.Equal(JsonValueKind.Object, timings.GetProperty("recordMs").ValueKind);
                Assert.Equal(JsonValueKind.Object, timings.GetProperty("submitMs").ValueKind);
                Assert.Equal(JsonValueKind.Object, timings.GetProperty("gpuSampleMs").ValueKind);

                var tail = root.GetProperty("tailAnalysis");
                Assert.Equal(5, tail.GetArrayLength());
                Assert.Equal("slowest50", tail[0].GetProperty("slice").GetString());
                Assert.Equal("slowest0_1", tail[4].GetProperty("slice").GetString());

                var seenGpuFrameIds = new HashSet<ulong>();
                int matchedSampleRows = 0;
                foreach (string line in File.ReadLines(Path.Combine(temp.FullName, "frames.jsonl")))
                {
                    using var row = JsonDocument.Parse(line);
                    if (row.RootElement.GetProperty("phase").GetString() != "sample") continue;
                    ulong frameId = (ulong)row.RootElement.GetProperty("frameId").GetInt64();
                    var gpu = row.RootElement.GetProperty("gpu");
                    Assert.Equal(JsonValueKind.Object, gpu.ValueKind);
                    ulong sourceFrameId = gpu.GetProperty("sourceFrameId").GetUInt64();
                    Assert.Equal(frameId, sourceFrameId);
                    Assert.False(gpu.GetProperty("includesTransfer").GetBoolean());
                    Assert.True(seenGpuFrameIds.Add(sourceFrameId));
                    matchedSampleRows++;
                }
                Assert.Equal(request.Frames, matchedSampleRows);
            }
            finally
            {
                temp.Delete(recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(OffscreenInstrumentationMode.Full, true, "content-accounted")]
    [InlineData(OffscreenInstrumentationMode.Reduced, true, "content-accounted")]
    [InlineData(OffscreenInstrumentationMode.Minimal, false, "timing-completed")]
    public void InstrumentationModes_BufferOutputsAndRecordSnapshots(
        OffscreenInstrumentationMode mode, bool expectCoverage, string expectStatus)
    {
        var backend = OperatingSystem.IsWindows() && Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11, ForceSoftware)
            ? ShaderPreviewBackendKind.Direct3D11
            : ShaderPreviewBackendKind.Vulkan;
        var temp = Directory.CreateTempSubdirectory("assetstudio-instrumentation-mode-");
        try
        {
            var request = new OffscreenScenario(
                "mode-check", temp.FullName, backend,
                128, 96, Warmup: 1, Frames: 5,
                DrawCount: 24, MaterialVariants: 4,
                Capture: false, GpuTiming: true,
                ForceSoftware: ForceSoftware,
                InstrumentationMode: mode);

            VisualPerformanceBenchmark.RunOffscreen(request);

            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(temp.FullName, "report.json")));
            var root = json.RootElement;
            Assert.Equal(expectCoverage, root.GetProperty("coverageSampled").GetBoolean());
            Assert.Equal(expectStatus, root.GetProperty("status").GetString());
            Assert.Equal(request.Frames + request.Warmup + 1, File.ReadLines(Path.Combine(temp.FullName, "frames.jsonl")).Count());
            Assert.Equal(request.Frames + request.Warmup + 2, File.ReadLines(Path.Combine(temp.FullName, "frames.csv")).Count());

            var snapshots = root.GetProperty("snapshots");
            Assert.True(snapshots.TryGetProperty("empty", out _));
            Assert.True(snapshots.TryGetProperty("initial", out _));
            Assert.True(snapshots.TryGetProperty("warmupEnd", out _));
            Assert.True(snapshots.TryGetProperty("resident", out _));
            Assert.True(snapshots.TryGetProperty("reset", out _));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void WorkloadDiversityAndCameraPatterns_RenderCleanly()
    {
        var backend = OperatingSystem.IsWindows() && Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D12, ForceSoftware)
            ? ShaderPreviewBackendKind.Direct3D12
            : ShaderPreviewBackendKind.Vulkan;
        OffscreenScenario[] scenarios =
        [
            new("diversity", ".", backend, 128, 96, 1, 3, DrawCount: 32, MaterialVariants: 16,
                GeometryVariants: 4, TransparentFraction: 0.25f, OcclusionFraction: 0.5f,
                CameraPattern: OffscreenCameraPattern.Orbit, ForceSoftware: ForceSoftware, GpuTiming: true),
            new("animated", ".", backend, 128, 96, 1, 3, DrawCount: 24, MaterialVariants: 6,
                CameraPattern: OffscreenCameraPattern.AnimatedInstances, DynamicUpdates: true,
                WorkloadPreset: OffscreenWorkloadPreset.MaterialHeavy, ForceSoftware: ForceSoftware, GpuTiming: true),
            new("submit-bound", ".", backend, 64, 64, 1, 3, DrawCount: 8, MaterialVariants: 2,
                WorkloadPreset: OffscreenWorkloadPreset.SubmitBound, ForceSoftware: ForceSoftware, GpuTiming: true),
            new("fill-bound", ".", backend, 128, 96, 1, 2, DrawCount: 16, MaterialVariants: 4,
                WorkloadPreset: OffscreenWorkloadPreset.GpuFillBound, ForceSoftware: ForceSoftware, GpuTiming: true),
            new("bandwidth", ".", backend, 128, 96, 1, 2, DrawCount: 16, MaterialVariants: 4,
                WorkloadPreset: OffscreenWorkloadPreset.BandwidthBound, ForceSoftware: ForceSoftware, GpuTiming: true)
        ];

        foreach (var template in scenarios)
        {
            var temp = Directory.CreateTempSubdirectory("assetstudio-workload-");
            try
            {
                var req = template with { OutputDirectory = temp.FullName };
                VisualPerformanceBenchmark.RunOffscreen(req);
                using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(temp.FullName, "report.json")));
                Assert.Equal("content-accounted", json.RootElement.GetProperty("status").GetString());
                Assert.Equal(req.Frames, json.RootElement.GetProperty("timings").GetProperty("wallMs").GetProperty("count").GetInt32());
            }
            finally
            {
                temp.Delete(recursive: true);
            }
        }
    }
}
