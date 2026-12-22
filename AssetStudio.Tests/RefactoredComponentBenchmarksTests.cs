#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Editing;
using AssetStudio.Modding;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Flags]
public enum BenchmarkExecutionMode
{
    None = 0,
    Unit = 1 << 0,
    Synthetic = 1 << 1,
    Integration = 1 << 2,
    Headless = 1 << 3,
    PhysicalGpu = 1 << 4,
    SoftwareRendering = 1 << 5
}

public sealed class ExtendedBenchmarkScenarioResult
{
    public string ScenarioId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ExecutionMode { get; init; } = string.Empty;
    public string CacheState { get; init; } = string.Empty;
    public string BackendName { get; init; } = "N/A";
    public int WarmupIterations { get; init; }
    public int MeasuredIterations { get; init; }
    public BenchmarkMetricStats Latency { get; init; } = new();
    public long? AllocatedBytesPerFrame { get; init; }
    public BenchmarkMemoryTelemetrySnapshot MemoryBefore { get; init; } = new();
    public BenchmarkMemoryTelemetrySnapshot MemoryAfter { get; init; } = new();
    public long PeakWorkingSetBytes { get; init; }
    public long? LogicalGpuBufferBytes { get; init; }
    public long? LogicalGpuTextureBytes { get; init; }
    public long? LogicalGpuStagingBytes { get; init; }
    public long? LogicalGpuManagedBufferBytes { get; init; }
    public int? NativeGraphicsResourceCount { get; init; }
    public bool IntegrityPassed { get; init; }
    public string? Notes { get; init; }
}

public sealed class ExtendedBenchmarkSpeedupSummary
{
    public double ProjectOpenColdToWarmSpeedup { get; init; }
    public double FirstPreviewColdToWarmSpeedup { get; init; }
    public double Scene3DFirstFrameColdToWarmSpeedup { get; init; }
    public double ShaderPrepareColdToWarmSpeedup { get; init; }
}

public sealed class ExtendedBenchmarkReport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public int SchemaVersion { get; init; } = 1;
    public string TimestampUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    public BenchmarkEnvironmentInfo Environment { get; init; } = new();
    public int WarmupIterations { get; init; }
    public int MeasuredIterations { get; init; }
    public string ExecutionEnvironment { get; init; } = string.Empty;
    public string DetectedGraphicsBackend { get; init; } = string.Empty;
    public bool AllIntegrityChecksPassed { get; init; }
    public ExtendedBenchmarkSpeedupSummary Speedups { get; init; } = new();
    public IReadOnlyList<ExtendedBenchmarkScenarioResult> Scenarios { get; init; } = Array.Empty<ExtendedBenchmarkScenarioResult>();

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public void WriteJson(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(fullPath, ToJson(), Utf8NoBom);
    }

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AssetStudio Extended Component Benchmark Report");
        sb.AppendLine();
        sb.AppendLine("## Environment");
        sb.AppendLine();
        sb.AppendLine($"- **Timestamp (UTC):** {TimestampUtc}");
        sb.AppendLine($"- **Build:** `{Environment.DisplayVersion}` (`{Environment.BuildChannel}`" +
            (string.IsNullOrEmpty(Environment.CommitHash) ? ")" : $", commit `{Environment.CommitHash}`)"));
        sb.AppendLine($"- **Runtime:** {Environment.DotNetRuntime}");
        sb.AppendLine($"- **OS / Arch:** {Environment.OperatingSystem} ({Environment.Architecture})");
        sb.AppendLine($"- **Logical CPUs:** {Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- **Execution environment:** {ExecutionEnvironment}");
        sb.AppendLine($"- **Graphics backend:** {DetectedGraphicsBackend}");
        sb.AppendLine($"- **Iterations:** {WarmupIterations.ToString(CultureInfo.InvariantCulture)} warm-up + {MeasuredIterations.ToString(CultureInfo.InvariantCulture)} measured");
        sb.AppendLine($"- **Overall integrity:** {(AllIntegrityChecksPassed ? "PASS" : "FAIL")}");
        sb.AppendLine();
        sb.AppendLine("## Cold vs. Warm Speedups");
        sb.AppendLine();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **Project open (cold -> warm):** {Speedups.ProjectOpenColdToWarmSpeedup:0.00}x"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **First preview (cold -> warm):** {Speedups.FirstPreviewColdToWarmSpeedup:0.00}x"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **Scene3D first frame (cold -> warm):** {Speedups.Scene3DFirstFrameColdToWarmSpeedup:0.00}x"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- **Shader preparation (cold -> warm):** {Speedups.ShaderPrepareColdToWarmSpeedup:0.00}x"));
        sb.AppendLine();
        sb.AppendLine("## Scenario Latency & Allocation Summary");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Mode | Cache | Backend | P50 (ms) | P95 (ms) | P99 (ms) | Min (ms) | Max (ms) | Alloc/op | Alloc/frame | Status |");
        sb.AppendLine("| --- | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
        foreach (var s in Scenarios)
        {
            var allocOp = s.Latency.AllocatedBytesPerOperation.HasValue
                ? CacheObservabilityService.FormatBytes(s.Latency.AllocatedBytesPerOperation.Value)
                : "N/A";
            var allocFrame = s.AllocatedBytesPerFrame.HasValue
                ? CacheObservabilityService.FormatBytes(s.AllocatedBytesPerFrame.Value)
                : "N/A";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {s.DisplayName} | {s.ExecutionMode} | {s.CacheState} | {s.BackendName} | {s.Latency.MedianMs:0.###} | {s.Latency.P95Ms:0.###} | {s.Latency.P99Ms:0.###} | {s.Latency.MinMs:0.###} | {s.Latency.MaxMs:0.###} | {allocOp} | {allocFrame} | {(s.IntegrityPassed ? "PASS" : "FAIL")} |"));
        }

        sb.AppendLine();
        sb.AppendLine("## Memory, Handles & Graphics Resource Telemetry");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Working Set | Private Mem | Peak WS | Managed Heap | LOH | LOH Frag | Handles | OS VRAM Used / Budget | Logical GPU Buf / Tex / Stage | Native Res |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var s in Scenarios)
        {
            var mem = s.MemoryAfter;
            var vramText = mem.VideoMemoryUsageBytes.HasValue && mem.VideoMemoryBudgetBytes.HasValue
                ? $"{CacheObservabilityService.FormatBytes(mem.VideoMemoryUsageBytes.Value)} / {CacheObservabilityService.FormatBytes(mem.VideoMemoryBudgetBytes.Value)}"
                : "N/A";
            var logicalGpuText = s.LogicalGpuBufferBytes.HasValue || s.LogicalGpuTextureBytes.HasValue || s.LogicalGpuStagingBytes.HasValue
                ? $"{CacheObservabilityService.FormatBytes(s.LogicalGpuBufferBytes ?? 0)} / {CacheObservabilityService.FormatBytes(s.LogicalGpuTextureBytes ?? 0)} / {CacheObservabilityService.FormatBytes(s.LogicalGpuStagingBytes ?? 0)}"
                : "N/A";
            var nativeResText = s.NativeGraphicsResourceCount.HasValue
                ? s.NativeGraphicsResourceCount.Value.ToString(CultureInfo.InvariantCulture)
                : "N/A";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {s.DisplayName} | {CacheObservabilityService.FormatBytes(mem.WorkingSetBytes)} | {CacheObservabilityService.FormatBytes(mem.PrivateMemoryBytes)} | {CacheObservabilityService.FormatBytes(s.PeakWorkingSetBytes)} | {CacheObservabilityService.FormatBytes(mem.ManagedHeapBytes)} | {CacheObservabilityService.FormatBytes(mem.LargeObjectHeapBytes)} | {CacheObservabilityService.FormatBytes(mem.LargeObjectHeapFragmentationBytes)} | {mem.ProcessHandleCount.ToString(CultureInfo.InvariantCulture)} | {vramText} | {logicalGpuText} | {nativeResText} |"));
        }

        sb.AppendLine();
        sb.AppendLine("## Scenario Notes");
        sb.AppendLine();
        foreach (var s in Scenarios)
        {
            if (!string.IsNullOrWhiteSpace(s.Notes))
            {
                sb.AppendLine($"- **{s.ScenarioId}:** {s.Notes}");
            }
        }

        return sb.ToString();
    }

    public void WriteMarkdown(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(fullPath, ToMarkdown(), Utf8NoBom);
    }
}

[Collection("ProjectCloseMemoryRelease")]
public sealed class RefactoredComponentBenchmarksTests
{
    private const int SyntheticFileCount = 4;
    private const int SyntheticAssetsPerFile = 25;
    private const int SyntheticPayloadBytes = 256;
    private const int SceneRenderWidth = 256;
    private const int SceneRenderHeight = 256;
    private const int SceneGameObjectCount = 240;
    private const int SceneRendererCount = 72;
    private const int SceneUniqueMeshCount = 4;
    private const int SceneMeshSubdivisions = 12;

    private static readonly TimeSpan TeardownWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly ITestOutputHelper _output;

    public RefactoredComponentBenchmarksTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void BenchmarkMetricStats_ComputesExactP50P95P99AndAllocations()
    {
        var single = BenchmarkMetricStats.Compute("single", [12.3456]);
        Assert.Equal(1, single.Iterations);
        Assert.Equal(12.346, single.MinMs);
        Assert.Equal(12.346, single.MedianMs);
        Assert.Equal(12.346, single.P95Ms);
        Assert.Equal(12.346, single.P99Ms);
        Assert.Equal(12.346, single.MaxMs);
        Assert.Equal(0.0, single.IqrMs);
        Assert.Null(single.AllocatedBytesPerOperation);

        var samples = Enumerable.Range(1, 100).Select(static i => (double)i).Reverse().ToArray();
        var allocs = Enumerable.Range(1, 100).Select(static i => i * 1024L).ToArray();
        var stats = BenchmarkMetricStats.Compute("range", samples, allocs);

        Assert.Equal(100, stats.Iterations);
        Assert.Equal(1.0, stats.MinMs);
        Assert.Equal(50.5, stats.MedianMs);
        Assert.Equal(50.5, stats.MeanMs);
        Assert.Equal(95.05, stats.P95Ms);
        Assert.Equal(99.01, stats.P99Ms);
        Assert.Equal(100.0, stats.MaxMs);
        Assert.Equal(49.5, stats.IqrMs);
        Assert.Equal(51_712L, stats.AllocatedBytesPerOperation);
        Assert.Equal(51_712L, stats.AllocatedBytesMean);
        Assert.NotNull(stats.AllocatedBytesSamples);
        Assert.Equal(100, stats.AllocatedBytesSamples!.Length);
        Assert.True(stats.MinMs <= stats.MedianMs && stats.MedianMs <= stats.P95Ms && stats.P95Ms <= stats.P99Ms && stats.P99Ms <= stats.MaxMs);
    }

    [Fact]
    public void BenchmarkTelemetry_CapturesProcessRamLohHandlesAndSafeOsVram()
    {
        var telemetry = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();

        Assert.True(telemetry.WorkingSetBytes > 0);
        Assert.True(telemetry.PrivateMemoryBytes > 0);
        Assert.True(telemetry.PeakWorkingSetBytes >= telemetry.WorkingSetBytes || telemetry.PeakWorkingSetBytes > 0);
        Assert.True(telemetry.ManagedHeapBytes >= 0);
        Assert.True(telemetry.LargeObjectHeapBytes >= 0);
        Assert.True(telemetry.LargeObjectHeapFragmentationBytes >= 0);
        Assert.True(telemetry.ProcessHandleCount > 0);

        Assert.Equal(telemetry.VideoMemoryUsageBytes.HasValue, telemetry.VideoMemoryBudgetBytes.HasValue);
        if (telemetry.VideoMemoryUsageBytes.HasValue)
        {
            Assert.True(telemetry.VideoMemoryUsageBytes.Value >= 0);
            Assert.True(telemetry.VideoMemoryBudgetBytes!.Value >= 0);
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(telemetry.VideoMemoryUsageBytes);
            Assert.Null(telemetry.VideoMemoryBudgetBytes);
        }
    }

    [Fact]
    public void ExtendedBenchmarkReport_WritesValidJsonAndMarkdownWithExecutionModeTags()
    {
        using var tempDir = new TempWorkDir("extended-report");
        var env = CreateEnvironmentInfo();
        var cold = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "project_open_cold_index",
            DisplayName = "Project open & cold indexing",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Synthetic | BenchmarkExecutionMode.Headless),
            CacheState = "Cold",
            WarmupIterations = 1,
            MeasuredIterations = 3,
            Latency = BenchmarkMetricStats.Compute("Cold", [40.0, 50.0, 60.0], [10_000L, 20_000L, 30_000L]),
            MemoryBefore = new BenchmarkMemoryTelemetrySnapshot { WorkingSetBytes = 1000, PrivateMemoryBytes = 2000, ProcessHandleCount = 100 },
            MemoryAfter = new BenchmarkMemoryTelemetrySnapshot
            {
                WorkingSetBytes = 1500,
                PrivateMemoryBytes = 2500,
                PeakWorkingSetBytes = 1800,
                ManagedHeapBytes = 512,
                LargeObjectHeapBytes = 128,
                LargeObjectHeapFragmentationBytes = 32,
                ProcessHandleCount = 110,
                VideoMemoryUsageBytes = 4096,
                VideoMemoryBudgetBytes = 65536
            },
            PeakWorkingSetBytes = 1800,
            LogicalGpuBufferBytes = 1024,
            LogicalGpuTextureBytes = 2048,
            LogicalGpuStagingBytes = 512,
            LogicalGpuManagedBufferBytes = 256,
            NativeGraphicsResourceCount = 7,
            IntegrityPassed = true,
            Notes = "Synthetic unit report check."
        };
        var warm = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "project_reopen_warm_cache",
            DisplayName = "Warm-cache reopen",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Unit | BenchmarkExecutionMode.Synthetic),
            CacheState = "Warm",
            WarmupIterations = 1,
            MeasuredIterations = 3,
            Latency = BenchmarkMetricStats.Compute("Warm", [8.0, 10.0, 12.0], [2_000L, 3_000L, 4_000L]),
            AllocatedBytesPerFrame = 512,
            MemoryBefore = cold.MemoryAfter,
            MemoryAfter = cold.MemoryAfter,
            PeakWorkingSetBytes = 1800,
            IntegrityPassed = true
        };

        var report = new ExtendedBenchmarkReport
        {
            Environment = env,
            WarmupIterations = 1,
            MeasuredIterations = 3,
            ExecutionEnvironment = FormatExecutionMode(BenchmarkExecutionMode.Unit | BenchmarkExecutionMode.Headless),
            DetectedGraphicsBackend = "SkiaCpu",
            AllIntegrityChecksPassed = true,
            Speedups = new ExtendedBenchmarkSpeedupSummary
            {
                ProjectOpenColdToWarmSpeedup = ComputeSpeedup(cold.Latency.MedianMs, warm.Latency.MedianMs),
                FirstPreviewColdToWarmSpeedup = 1.0,
                Scene3DFirstFrameColdToWarmSpeedup = 1.0,
                ShaderPrepareColdToWarmSpeedup = 1.0
            },
            Scenarios = [cold, warm]
        };

        var jsonPath = Path.Combine(tempDir.Root, "extended-benchmarks.json");
        var mdPath = Path.Combine(tempDir.Root, "extended-benchmarks.md");
        report.WriteJson(jsonPath);
        report.WriteMarkdown(mdPath);

        Assert.True(File.Exists(jsonPath));
        Assert.True(File.Exists(mdPath));

        using (var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.True(root.GetProperty("allIntegrityChecksPassed").GetBoolean());
            Assert.Equal(5.0, root.GetProperty("speedups").GetProperty("projectOpenColdToWarmSpeedup").GetDouble());

            var scenarios = root.GetProperty("scenarios");
            Assert.Equal(2, scenarios.GetArrayLength());
            var first = scenarios[0];
            Assert.Equal("Synthetic, Headless", first.GetProperty("executionMode").GetString());
            Assert.Equal("Cold", first.GetProperty("cacheState").GetString());
            Assert.True(first.GetProperty("latency").GetProperty("p99Ms").GetDouble() >= first.GetProperty("latency").GetProperty("p95Ms").GetDouble());
            Assert.Equal(128L, first.GetProperty("memoryAfter").GetProperty("largeObjectHeapBytes").GetInt64());
            Assert.Equal(110, first.GetProperty("memoryAfter").GetProperty("processHandleCount").GetInt32());
            Assert.Equal(4096L, first.GetProperty("memoryAfter").GetProperty("videoMemoryUsageBytes").GetInt64());
            Assert.Equal(65536L, first.GetProperty("memoryAfter").GetProperty("videoMemoryBudgetBytes").GetInt64());
        }

        var markdown = File.ReadAllText(mdPath, Encoding.UTF8);
        Assert.Contains("# AssetStudio Extended Component Benchmark Report", markdown, StringComparison.Ordinal);
        Assert.Contains("P99 (ms)", markdown, StringComparison.Ordinal);
        Assert.Contains("OS VRAM Used / Budget", markdown, StringComparison.Ordinal);
        Assert.Contains("Logical GPU Buf / Tex / Stage", markdown, StringComparison.Ordinal);
        Assert.Contains("Synthetic, Headless", markdown, StringComparison.Ordinal);
        Assert.Contains("5.00x", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtendedBenchmarkSuite_RunsAllRefactoredComponentScenariosWithColdWarmSeparation()
    {
        var warmup = ReadEnvInt("ASSETSTUDIO_BENCH_WARMUP", defaultValue: 1, min: 0, max: 10);
        var iterations = ReadEnvInt("ASSETSTUDIO_BENCH_ITERATIONS", defaultValue: 3, min: 1, max: 50);

        using var workDir = new TempWorkDir("extended-suite");
        var results = new List<ExtendedBenchmarkScenarioResult>();

        var startupResult = MeasureColdStartup(workDir.Root, warmup, iterations);
        results.Add(startupResult);

        var (coldIndexResult, warmReopenResult) = MeasureProjectOpenAndWarmReopen(workDir.Root, warmup, iterations);
        results.Add(coldIndexResult);
        results.Add(warmReopenResult);

        var (coldPreviewResult, warmPreviewResult) = await MeasureFirstPreviewColdAndWarmAsync(warmup, iterations);
        results.Add(coldPreviewResult);
        results.Add(warmPreviewResult);

        var backendProbe = ProbeGraphicsBackend();
        var (scene3DColdResult, scene3DWarmResult, scene3DFrameResult) = MeasureScene3DAndFrameTime(backendProbe, warmup, iterations);
        results.Add(scene3DColdResult);
        results.Add(scene3DWarmResult);
        results.Add(scene3DFrameResult);

        var (shaderColdResult, shaderWarmResult) = MeasureShaderPreparationColdAndWarm(warmup, iterations);
        results.Add(shaderColdResult);
        results.Add(shaderWarmResult);

        var (singleExportResult, batchExportResult) = MeasureExports(workDir.Root, warmup, iterations);
        results.Add(singleExportResult);
        results.Add(batchExportResult);

        var closeResult = await MeasureProjectCloseTeardownAsync(workDir.Root, warmup, iterations);
        results.Add(closeResult);

        var overallMode = backendProbe.IsPhysicalGpu
            ? BenchmarkExecutionMode.Synthetic | BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.PhysicalGpu
            : BenchmarkExecutionMode.Synthetic | BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless | BenchmarkExecutionMode.SoftwareRendering;

        var report = new ExtendedBenchmarkReport
        {
            Environment = CreateEnvironmentInfo(),
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            ExecutionEnvironment = FormatExecutionMode(overallMode),
            DetectedGraphicsBackend = backendProbe.BackendName,
            AllIntegrityChecksPassed = results.All(static r => r.IntegrityPassed),
            Speedups = new ExtendedBenchmarkSpeedupSummary
            {
                ProjectOpenColdToWarmSpeedup = ComputeSpeedup(coldIndexResult.Latency.MedianMs, warmReopenResult.Latency.MedianMs),
                FirstPreviewColdToWarmSpeedup = ComputeSpeedup(coldPreviewResult.Latency.MedianMs, warmPreviewResult.Latency.MedianMs),
                Scene3DFirstFrameColdToWarmSpeedup = ComputeSpeedup(scene3DColdResult.Latency.MedianMs, scene3DWarmResult.Latency.MedianMs),
                ShaderPrepareColdToWarmSpeedup = ComputeSpeedup(shaderColdResult.Latency.MedianMs, shaderWarmResult.Latency.MedianMs)
            },
            Scenarios = results
        };

        Assert.Equal(13, report.Scenarios.Count);
        foreach (var scenario in report.Scenarios)
        {
            Assert.True(scenario.IntegrityPassed, $"Scenario '{scenario.ScenarioId}' failed integrity check: {scenario.Notes}");
            Assert.Equal(iterations, scenario.Latency.Iterations);
            Assert.Equal(iterations, scenario.Latency.SamplesMs.Length);
            Assert.True(scenario.Latency.MinMs <= scenario.Latency.MedianMs);
            Assert.True(scenario.Latency.MedianMs <= scenario.Latency.P95Ms);
            Assert.True(scenario.Latency.P95Ms <= scenario.Latency.P99Ms);
            Assert.True(scenario.Latency.P99Ms <= scenario.Latency.MaxMs);
            Assert.NotNull(scenario.Latency.AllocatedBytesPerOperation);
            Assert.True(scenario.MemoryAfter.WorkingSetBytes > 0);
            Assert.True(scenario.MemoryAfter.PrivateMemoryBytes > 0);
            Assert.True(scenario.MemoryAfter.ProcessHandleCount > 0);
        }

        Assert.NotNull(scene3DFrameResult.AllocatedBytesPerFrame);
        Assert.Equal("Cold", coldIndexResult.CacheState);
        Assert.Equal("Warm", warmReopenResult.CacheState);
        Assert.Equal("Cold", coldPreviewResult.CacheState);
        Assert.Equal("Warm", warmPreviewResult.CacheState);
        Assert.Equal("Cold", scene3DColdResult.CacheState);
        Assert.Equal("Warm", scene3DWarmResult.CacheState);
        Assert.Equal("Cold", shaderColdResult.CacheState);
        Assert.Equal("Warm", shaderWarmResult.CacheState);

        var markdown = report.ToMarkdown();
        _output.WriteLine(markdown);

        var envOut = Environment.GetEnvironmentVariable("ASSETSTUDIO_EXTENDED_BENCH_OUT");
        if (!string.IsNullOrWhiteSpace(envOut))
        {
            var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
            var resolvedOut = Path.IsPathRooted(envOut)
                ? Path.GetFullPath(envOut)
                : Path.GetFullPath(Path.Combine(repoRoot, envOut));
            Directory.CreateDirectory(resolvedOut);
            report.WriteJson(Path.Combine(resolvedOut, "extended-benchmarks.json"));
            report.WriteMarkdown(Path.Combine(resolvedOut, "extended-benchmarks.md"));
        }
    }

    private static ExtendedBenchmarkScenarioResult MeasureColdStartup(string workRoot, int warmup, int iterations)
    {
        var samplesMs = new List<double>(iterations);
        var allocSamples = new List<long>(iterations);
        var before = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        long peakWs = before.PeakWorkingSetBytes;
        int providerCount = 0;
        bool integrityOk = true;
        string? note = null;

        var totalRounds = warmup + iterations;
        for (int round = 0; round < totalRounds; round++)
        {
            var roundRoot = Path.Combine(workRoot, $"startup_{round}");
            Directory.CreateDirectory(roundRoot);
            ApplicationCompositionRoot? root = null;
            ProjectSessionScope? session = null;
            WorkspaceScope? workspace = null;
            RenderDeviceScope? renderScope = null;
            MainWindowViewModel? mainVm = null;
            try
            {
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                root = CreateIsolatedCompositionRoot(roundRoot);
                session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
                {
                    ProjectKey = $"startup-bench-{round}",
                    ProjectRootPath = roundRoot,
                    IndexCacheDirectory = Path.Combine(roundRoot, "idx")
                });
                workspace = root.CreateWorkspaceScope(projectSession: session);
                renderScope = root.CreateRenderDeviceScope($"startup-render-{round}");
                mainVm = root.CreateMainWindowViewModel(workspace, session);
                providerCount = root.PreviewProviderRegistry.Count;
                sw.Stop();
                long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

                if (providerCount <= 0 || mainVm == null || renderScope == null)
                {
                    integrityOk = false;
                    note ??= $"Unexpected startup graph state (providers={providerCount}).";
                }

                if (round >= warmup)
                {
                    samplesMs.Add(sw.Elapsed.TotalMilliseconds);
                    allocSamples.Add(allocDelta);
                }
            }
            finally
            {
                mainVm?.Dispose();
                renderScope?.Dispose();
                workspace?.Dispose();
                session?.Dispose();
                root?.Dispose();
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(roundRoot);
            }

            peakWs = Math.Max(peakWs, CapturePeakWorkingSet());
        }

        var after = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        peakWs = Math.Max(peakWs, after.PeakWorkingSetBytes);
        note ??= $"Initialized ApplicationCompositionRoot, ProjectSessionScope, WorkspaceScope, RenderDeviceScope, MainWindowViewModel ({providerCount} built-in preview providers).";

        return new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "startup_cold",
            DisplayName = "Startup (cold composition root)",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless),
            CacheState = "Cold",
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = BenchmarkMetricStats.Compute("Startup (cold composition root)", samplesMs, allocSamples),
            MemoryBefore = before,
            MemoryAfter = after,
            PeakWorkingSetBytes = peakWs,
            IntegrityPassed = integrityOk,
            Notes = note
        };
    }

    private static (ExtendedBenchmarkScenarioResult Cold, ExtendedBenchmarkScenarioResult Warm) MeasureProjectOpenAndWarmReopen(
        string workRoot,
        int warmup,
        int iterations)
    {
        var datasetDir = Path.Combine(workRoot, "open_dataset");
        var cacheDir = Path.Combine(workRoot, "open_cache");
        var previewCacheDir = Path.Combine(workRoot, "open_preview_cache");
        var decompCacheDir = Path.Combine(workRoot, "open_decomp_cache");
        Directory.CreateDirectory(datasetDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(previewCacheDir);
        Directory.CreateDirectory(decompCacheDir);

        var expectedTotalAssets = CreateSyntheticDataset(datasetDir, SyntheticFileCount, SyntheticAssetsPerFile, SyntheticPayloadBytes);
        var observability = new CacheObservabilityService(cacheDir, previewCacheDir, decompCacheDir);

        var coldMs = new List<double>(iterations);
        var coldAlloc = new List<long>(iterations);
        var warmMs = new List<double>(iterations);
        var warmAlloc = new List<long>(iterations);

        bool coldOk = true;
        bool warmOk = true;
        string? coldNote = null;
        string? warmNote = null;
        var coldBefore = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        long peakWs = coldBefore.PeakWorkingSetBytes;

        var totalRounds = warmup + iterations;
        for (int round = 0; round < totalRounds; round++)
        {
            var isMeasured = round >= warmup;
            SqliteConnection.ClearAllPools();
            observability.SafeClearCache(clearIndexCache: true, clearPreviewCache: true, clearDecompressedCache: true);

            long allocColdBefore = GC.GetAllocatedBytesForCurrentThread();
            var swCold = Stopwatch.StartNew();
            var coldScan = ProjectScanner.ScanFolder(datasetDir);
            int coldCount;
            using (var manager = new AssetsManager { LazyLoading = true, ProjectRoot = datasetDir })
            using (var cache = new SQLiteProjectIndexCache(cacheDir))
            {
                manager.LoadFolder(datasetDir);
                var handles = manager.ProjectIndex.GetHandles().ToList();
                coldCount = handles.Count;
                var sig = cache.GetFolderSignature(coldScan);
                if (!cache.SaveIndexCache(datasetDir, sig, coldScan, "2022.3.20f1", handles, preserveSemanticRelations: false, markIndexingCompleted: true))
                {
                    coldOk = false;
                    coldNote ??= "SaveIndexCache returned false during cold indexing.";
                }
            }
            swCold.Stop();
            long allocColdDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocColdBefore);

            if (coldCount != expectedTotalAssets)
            {
                coldOk = false;
                coldNote ??= $"Cold indexed count mismatch: expected {expectedTotalAssets}, got {coldCount}.";
            }

            if (isMeasured)
            {
                coldMs.Add(swCold.Elapsed.TotalMilliseconds);
                coldAlloc.Add(allocColdDelta);
            }

            SqliteConnection.ClearAllPools();
            long allocWarmBefore = GC.GetAllocatedBytesForCurrentThread();
            var swWarm = Stopwatch.StartNew();
            var warmScan = ProjectScanner.ScanFolder(datasetDir);
            int warmCount;
            using (var warmCache = new SQLiteProjectIndexCache(cacheDir))
            {
                var warmSig = warmCache.GetFolderSignature(warmScan);
                var targetIndex = new ProjectIndex();
                var loaded = warmCache.LoadIndexCacheIntoProjectIndex(datasetDir, warmSig, targetIndex, out var loadedSources);
                warmCount = targetIndex.Count;
                targetIndex.Clear();
                if (!loaded || loadedSources == null || loadedSources.Count != SyntheticFileCount)
                {
                    warmOk = false;
                    warmNote ??= "Warm cache reopen failed to hydrate expected source files.";
                }
            }
            swWarm.Stop();
            long allocWarmDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocWarmBefore);

            if (warmCount != expectedTotalAssets)
            {
                warmOk = false;
                warmNote ??= $"Warm reopened count mismatch: expected {expectedTotalAssets}, got {warmCount}.";
            }

            if (isMeasured)
            {
                warmMs.Add(swWarm.Elapsed.TotalMilliseconds);
                warmAlloc.Add(allocWarmDelta);
            }

            peakWs = Math.Max(peakWs, CapturePeakWorkingSet());
        }

        var after = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        peakWs = Math.Max(peakWs, after.PeakWorkingSetBytes);
        coldNote ??= $"{SyntheticFileCount} serialized files x {SyntheticAssetsPerFile} TextAssets = {expectedTotalAssets} assets.";
        warmNote ??= $"Reopened {expectedTotalAssets} assets from SQLite + mmap .idx cache after ClearAllPools().";

        SqliteConnection.ClearAllPools();
        TryDeleteDirectory(datasetDir);
        TryDeleteDirectory(cacheDir);
        TryDeleteDirectory(previewCacheDir);
        TryDeleteDirectory(decompCacheDir);

        var coldResult = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "project_open_cold_index",
            DisplayName = "Project open & cold indexing",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Synthetic | BenchmarkExecutionMode.Headless),
            CacheState = "Cold",
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = BenchmarkMetricStats.Compute("Project open & cold indexing", coldMs, coldAlloc),
            MemoryBefore = coldBefore,
            MemoryAfter = after,
            PeakWorkingSetBytes = peakWs,
            IntegrityPassed = coldOk,
            Notes = coldNote
        };

        var warmResult = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "project_reopen_warm_cache",
            DisplayName = "Warm-cache reopen",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Synthetic | BenchmarkExecutionMode.Headless),
            CacheState = "Warm",
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = BenchmarkMetricStats.Compute("Warm-cache reopen", warmMs, warmAlloc),
            MemoryBefore = coldBefore,
            MemoryAfter = after,
            PeakWorkingSetBytes = peakWs,
            IntegrityPassed = warmOk,
            Notes = warmNote
        };

        return (coldResult, warmResult);
    }

    private static async Task<(ExtendedBenchmarkScenarioResult Cold, ExtendedBenchmarkScenarioResult Warm)> MeasureFirstPreviewColdAndWarmAsync(
        int warmup,
        int iterations)
    {
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var devicePool = new SharedPreviewDevicePool();
        using var manager = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(manager, "preview-bench.assets");

        var texture = CreateSyntheticRgba32Texture(sf, 1001, "BenchAlbedo", width: 64, height: 64, mipCount: 2);
        var mesh = CreateSyntheticGridMesh(sf, 1002, "BenchMesh", subdivisions: 16, seedOffset: 0.1f);
        var material = CreateSyntheticMaterial(sf, 1003, "BenchMaterial", 0.7f, 0.5f, 0.3f);

        var assets = new (AssetStudio.Object Asset, string UniqueId, string DisplayName)[]
        {
            (texture, "preview-bench.assets#1001", texture.m_Name),
            (mesh, "preview-bench.assets#1002", mesh.m_Name),
            (material, "preview-bench.assets#1003", material.m_Name)
        };

        var coldMs = new List<double>(iterations);
        var coldAlloc = new List<long>(iterations);
        var warmMs = new List<double>(iterations);
        var warmAlloc = new List<long>(iterations);

        var before = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        long peakWs = before.PeakWorkingSetBytes;
        bool coldOk = true;
        bool warmOk = true;
        string? coldNote = null;
        string? warmNote = null;
        int warmCacheHits = 0;

        var totalRounds = warmup + iterations;
        for (int round = 0; round < totalRounds; round++)
        {
            var isMeasured = round >= warmup;
            var warmCoordinators = new PreviewLifecycleCoordinator[assets.Length];
            var warmRunners = new PreviewPipelineRunner[assets.Length];
            var warmHosts = new CapturingSurfaceHost[assets.Length];
            var requests = new PreviewResolutionRequest[assets.Length];
            var capabilities = new PreviewCapabilityContext[assets.Length];

            try
            {
                for (int i = 0; i < assets.Length; i++)
                {
                    warmCoordinators[i] = new PreviewLifecycleCoordinator();
                    warmRunners[i] = new PreviewPipelineRunner(registry, warmCoordinators[i], scopeContextProvider: null, sharedDevicePool: devicePool);
                    warmHosts[i] = new CapturingSurfaceHost();
                    var identity = new PreviewAssetIdentity(
                        ProjectSessionId: "bench-session",
                        TabId: $"bench-tab-{i}",
                        AssetUniqueId: assets[i].UniqueId,
                        PathId: assets[i].Asset.m_PathID,
                        SerializedFileName: sf.fileName,
                        ClassId: assets[i].Asset.type,
                        DisplayName: assets[i].DisplayName);
                    requests[i] = new PreviewResolutionRequest(identity, AssetObject: assets[i].Asset, ForceReload: true, AllowFallback: true);
                    capabilities[i] = PreviewCoordinator.BuildCapabilityContext(assets[i].Asset, identity: identity);
                }

                long allocColdBefore = GC.GetAllocatedBytesForCurrentThread();
                var swCold = Stopwatch.StartNew();
                for (int i = 0; i < assets.Length; i++)
                {
                    var coldResult = await warmRunners[i].ExecuteAsync(requests[i], capabilities[i], warmHosts[i]).ConfigureAwait(false);
                    if (!coldResult.IsSuccess)
                    {
                        coldOk = false;
                        coldNote ??= $"Cold preview failed for {assets[i].Asset.type}: {coldResult.FailureMessage ?? coldResult.Status.ToString()}";
                    }
                }
                swCold.Stop();
                long allocColdDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocColdBefore);

                if (isMeasured)
                {
                    coldMs.Add(swCold.Elapsed.TotalMilliseconds);
                    coldAlloc.Add(allocColdDelta);
                }

                warmCacheHits = 0;
                long allocWarmBefore = GC.GetAllocatedBytesForCurrentThread();
                var swWarm = Stopwatch.StartNew();
                for (int i = 0; i < assets.Length; i++)
                {
                    var warmRequest = requests[i] with { ForceReload = false };
                    var warmResult = await warmRunners[i].ExecuteAsync(warmRequest, capabilities[i], warmHosts[i]).ConfigureAwait(false);
                    if (!warmResult.IsSuccess)
                    {
                        warmOk = false;
                        warmNote ??= $"Warm preview failed for {assets[i].Asset.type}: {warmResult.FailureMessage ?? warmResult.Status.ToString()}";
                    }
                    else if (warmResult.FromCache)
                    {
                        warmCacheHits++;
                    }
                }
                swWarm.Stop();
                long allocWarmDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocWarmBefore);

                if (warmCacheHits != assets.Length)
                {
                    warmOk = false;
                    warmNote ??= $"Expected {assets.Length} warm coalesced preview cache hits, got {warmCacheHits}.";
                }

                if (isMeasured)
                {
                    warmMs.Add(swWarm.Elapsed.TotalMilliseconds);
                    warmAlloc.Add(allocWarmDelta);
                }
            }
            finally
            {
                for (int i = 0; i < warmCoordinators.Length; i++)
                {
                    warmCoordinators[i]?.ReleaseActiveSession();
                    warmCoordinators[i]?.Dispose();
                }
            }

            peakWs = Math.Max(peakWs, CapturePeakWorkingSet());
        }

        var after = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        peakWs = Math.Max(peakWs, after.PeakWorkingSetBytes);
        coldNote ??= "End-to-end PreviewPipelineRunner cold decode (Texture2D 64x64 + Mesh 16x16 + Material).";
        warmNote ??= $"Coalesced warm replay across Texture2D + Mesh + Material ({warmCacheHits}/{assets.Length} cache hits).";

        var coldScenario = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "first_preview_cold",
            DisplayName = "Time to first preview (cold)",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless),
            CacheState = "Cold",
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = BenchmarkMetricStats.Compute("Time to first preview (cold)", coldMs, coldAlloc),
            MemoryBefore = before,
            MemoryAfter = after,
            PeakWorkingSetBytes = peakWs,
            IntegrityPassed = coldOk,
            Notes = coldNote
        };

        var warmScenario = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "first_preview_warm",
            DisplayName = "Time to first preview (warm)",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless),
            CacheState = "Warm",
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = BenchmarkMetricStats.Compute("Time to first preview (warm)", warmMs, warmAlloc),
            MemoryBefore = before,
            MemoryAfter = after,
            PeakWorkingSetBytes = peakWs,
            IntegrityPassed = warmOk,
            Notes = warmNote
        };

        return (coldScenario, warmScenario);
    }

    private static (
        ExtendedBenchmarkScenarioResult ColdFirstFrame,
        ExtendedBenchmarkScenarioResult WarmFirstFrame,
        ExtendedBenchmarkScenarioResult RepeatedFrame) MeasureScene3DAndFrameTime(
        GraphicsBackendProbe backendProbe,
        int warmup,
        int iterations)
    {
        using var manager = new AssetsManager { LazyLoading = true };
        var (_, roots) = BuildSyntheticScene3D(
            manager,
            "scene3d-bench.assets",
            totalGameObjects: SceneGameObjectCount,
            rendererCount: SceneRendererCount,
            uniqueMeshCount: SceneUniqueMeshCount,
            meshSubdivisions: SceneMeshSubdivisions);

        var executionMode = backendProbe.IsPhysicalGpu
            ? BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.PhysicalGpu
            : BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless | BenchmarkExecutionMode.SoftwareRendering;
        var modeText = FormatExecutionMode(executionMode);

        var coldMs = new List<double>(iterations);
        var coldAlloc = new List<long>(iterations);
        var before = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        long peakWs = before.PeakWorkingSetBytes;

        bool coldOk = true;
        string? coldNote = null;
        PreviewMemoryMetrics? lastColdGpuMem = null;
        int? lastColdNativeCount = null;

        var totalRounds = warmup + iterations;
        for (int round = 0; round < totalRounds; round++)
        {
            long allocColdBefore = GC.GetAllocatedBytesForCurrentThread();
            var swCold = Stopwatch.StartNew();
            var (ok, pixelBytes, gpuMem, nativeCount, error) = ExecuteSingleScene3DColdFrame(backendProbe, roots);
            swCold.Stop();
            long allocColdDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocColdBefore);

            if (!ok || pixelBytes != SceneRenderWidth * SceneRenderHeight * 4)
            {
                coldOk = false;
                coldNote ??= error ?? $"Unexpected Scene3D cold pixel count {pixelBytes}.";
            }

            lastColdGpuMem = gpuMem;
            lastColdNativeCount = nativeCount;

            if (round >= warmup)
            {
                coldMs.Add(swCold.Elapsed.TotalMilliseconds);
                coldAlloc.Add(allocColdDelta);
            }

            peakWs = Math.Max(peakWs, CapturePeakWorkingSet());
        }

        var coldAfter = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        peakWs = Math.Max(peakWs, coldAfter.PeakWorkingSetBytes);
        coldNote ??= $"Scene3D assembly ({SceneGameObjectCount} GOs, {SceneRendererCount} renderers, {SceneUniqueMeshCount} meshes) + fresh device + first {SceneRenderWidth}x{SceneRenderHeight} frame on {backendProbe.BackendName}.";

        var coldResult = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "scene3d_first_frame_cold",
            DisplayName = "Time to first Scene3D frame (cold)",
            ExecutionMode = modeText,
            CacheState = "Cold",
            BackendName = backendProbe.BackendName,
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = BenchmarkMetricStats.Compute("Time to first Scene3D frame (cold)", coldMs, coldAlloc),
            MemoryBefore = before,
            MemoryAfter = coldAfter,
            PeakWorkingSetBytes = peakWs,
            LogicalGpuBufferBytes = lastColdGpuMem?.BufferBytes,
            LogicalGpuTextureBytes = lastColdGpuMem?.TextureBytes,
            LogicalGpuStagingBytes = lastColdGpuMem?.StagingBytes,
            LogicalGpuManagedBufferBytes = lastColdGpuMem?.ManagedBufferBytes,
            NativeGraphicsResourceCount = lastColdNativeCount,
            IntegrityPassed = coldOk,
            Notes = coldNote
        };

        var warmBefore = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        var warmMs = new List<double>(iterations);
        var warmAlloc = new List<long>(iterations);
        var frameMs = new List<double>(iterations);
        var frameAlloc = new List<long>(iterations);

        bool warmOk = true;
        bool frameOk = true;
        string? warmNote = null;
        string? frameNote = null;
        PreviewMemoryMetrics? warmGpuMem = null;
        int? warmNativeCount = null;

        using (var session = CreateWarmScene3DSession(backendProbe, roots))
        {
            for (int round = 0; round < totalRounds; round++)
            {
                long allocWarmBefore = GC.GetAllocatedBytesForCurrentThread();
                var swWarm = Stopwatch.StartNew();
                var warmPixels = session.RenderFrame(round * 0.15f);
                swWarm.Stop();
                long allocWarmDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocWarmBefore);

                if (warmPixels != SceneRenderWidth * SceneRenderHeight * 4)
                {
                    warmOk = false;
                    warmNote ??= $"Unexpected warm Scene3D pixel count {warmPixels}.";
                }

                if (round >= warmup)
                {
                    warmMs.Add(swWarm.Elapsed.TotalMilliseconds);
                    warmAlloc.Add(allocWarmDelta);
                }
            }

            for (int frame = 0; frame < totalRounds; frame++)
            {
                long allocFrameBefore = GC.GetAllocatedBytesForCurrentThread();
                var swFrame = Stopwatch.StartNew();
                var pixelCount = session.RenderFrame(1.0f + (frame * 0.12f));
                swFrame.Stop();
                long allocFrameDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocFrameBefore);

                if (pixelCount != SceneRenderWidth * SceneRenderHeight * 4 || !session.LastFrameTimingFinite)
                {
                    frameOk = false;
                    frameNote ??= $"Invalid frame output (pixels={pixelCount}, finiteTiming={session.LastFrameTimingFinite}).";
                }

                if (frame >= warmup)
                {
                    frameMs.Add(swFrame.Elapsed.TotalMilliseconds);
                    frameAlloc.Add(allocFrameDelta);
                }
            }

            warmGpuMem = session.CaptureGpuMemoryMetrics();
            warmNativeCount = session.GetNativeGraphicsResourceCount();
        }

        var warmAfter = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        peakWs = Math.Max(peakWs, warmAfter.PeakWorkingSetBytes);

        var warmStats = BenchmarkMetricStats.Compute("Time to first Scene3D frame (warm)", warmMs, warmAlloc);
        var frameStats = BenchmarkMetricStats.Compute("Scene3D frame time & alloc/frame", frameMs, frameAlloc);
        warmNote ??= $"Reused initialized {backendProbe.BackendName} renderer with uploaded geometry/materials ({SceneRenderWidth}x{SceneRenderHeight}).";
        frameNote ??= $"Repeated {SceneRenderWidth}x{SceneRenderHeight} frames measuring frame latency P50/P95/P99 and GC allocations/frame on {backendProbe.BackendName}.";

        var warmResult = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "scene3d_first_frame_warm",
            DisplayName = "Time to first Scene3D frame (warm)",
            ExecutionMode = modeText,
            CacheState = "Warm",
            BackendName = backendProbe.BackendName,
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = warmStats,
            MemoryBefore = warmBefore,
            MemoryAfter = warmAfter,
            PeakWorkingSetBytes = peakWs,
            LogicalGpuBufferBytes = warmGpuMem?.BufferBytes,
            LogicalGpuTextureBytes = warmGpuMem?.TextureBytes,
            LogicalGpuStagingBytes = warmGpuMem?.StagingBytes,
            LogicalGpuManagedBufferBytes = warmGpuMem?.ManagedBufferBytes,
            NativeGraphicsResourceCount = warmNativeCount,
            IntegrityPassed = warmOk,
            Notes = warmNote
        };

        var frameResult = new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "scene3d_frame_time",
            DisplayName = "Scene3D frame time & alloc/frame",
            ExecutionMode = modeText,
            CacheState = "Warm",
            BackendName = backendProbe.BackendName,
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = frameStats,
            AllocatedBytesPerFrame = frameStats.AllocatedBytesPerOperation,
            MemoryBefore = warmBefore,
            MemoryAfter = warmAfter,
            PeakWorkingSetBytes = peakWs,
            LogicalGpuBufferBytes = warmGpuMem?.BufferBytes,
            LogicalGpuTextureBytes = warmGpuMem?.TextureBytes,
            LogicalGpuStagingBytes = warmGpuMem?.StagingBytes,
            LogicalGpuManagedBufferBytes = warmGpuMem?.ManagedBufferBytes,
            NativeGraphicsResourceCount = warmNativeCount,
            IntegrityPassed = frameOk,
            Notes = frameNote
        };

        return (coldResult, warmResult, frameResult);
    }

    private static (ExtendedBenchmarkScenarioResult Cold, ExtendedBenchmarkScenarioResult Warm) MeasureShaderPreparationColdAndWarm(
        int warmup,
        int iterations)
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));

        var handles = manager.ProjectIndex.GetHandles().ToList();
        var shaders = handles
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => manager.ResolveHandle(h) as Shader)
            .Where(static s => s != null)
            .Select(static s => s!)
            .ToArray();

        var materials = handles
            .Where(static h => h.Type == ClassIDType.Material)
            .Select(h => manager.ResolveHandle(h) as Material)
            .Where(static m => m != null)
            .Select(static m => m!)
            .ToArray();

        var materialByShader = new Dictionary<Shader, Material>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < materials.Length; i++)
        {
            var mat = materials[i];
            if (mat.m_Shader != null && mat.m_Shader.TryGet(out var targetShader) && targetShader != null)
            {
                materialByShader.TryAdd(targetShader, mat);
            }
        }

        var before = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        long peakWs = before.PeakWorkingSetBytes;

        var coldMs = new List<double>(iterations);
        var coldAlloc = new List<long>(iterations);
        var warmMs = new List<double>(iterations);
        var warmAlloc = new List<long>(iterations);

        bool coldOk = shaders.Length > 0;
        bool warmOk = shaders.Length > 0;
        string? coldNote = null;
        string? warmNote = null;
        int lastPrepared = 0;
        int lastTranslated = 0;
        int warmReaderCount = 0;

        var warmCache = new ShaderPreviewSceneCache();
        try
        {
            var totalRounds = warmup + iterations;
            for (int round = 0; round < totalRounds; round++)
            {
                var isMeasured = round >= warmup;

                var coldCache = new ShaderPreviewSceneCache();
                int coldPrepared;
                int coldTranslated;
                long allocColdDelta;
                var swCold = new Stopwatch();
                try
                {
                    long allocColdBefore = GC.GetAllocatedBytesForCurrentThread();
                    swCold.Start();
                    (coldPrepared, coldTranslated) = PrepareAndTranspileAllShaders(shaders, materialByShader, manager, coldCache);
                    swCold.Stop();
                    allocColdDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocColdBefore);
                }
                finally
                {
                    coldCache.Clear();
                }

                lastPrepared = coldPrepared;
                lastTranslated = coldTranslated;
                if (coldPrepared == 0)
                {
                    coldOk = false;
                    coldNote ??= "Cold shader preparation produced 0 prepared scenes.";
                }

                if (isMeasured)
                {
                    coldMs.Add(swCold.Elapsed.TotalMilliseconds);
                    coldAlloc.Add(allocColdDelta);
                }

                if (round == 0 && warmCache.ReaderCount == 0)
                {
                    _ = PrepareAndTranspileAllShaders(shaders, materialByShader, manager, warmCache);
                }

                long allocWarmBefore = GC.GetAllocatedBytesForCurrentThread();
                var swWarm = Stopwatch.StartNew();
                var (warmPrepared, warmTranslated) = PrepareAndTranspileAllShaders(shaders, materialByShader, manager, warmCache);
                swWarm.Stop();
                long allocWarmDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocWarmBefore);

                warmReaderCount = warmCache.ReaderCount;
                if (warmPrepared != coldPrepared || warmTranslated != coldTranslated || warmReaderCount == 0)
                {
                    warmOk = false;
                    warmNote ??= $"Warm shader preparation mismatch (prepared={warmPrepared}/{coldPrepared}, translated={warmTranslated}/{coldTranslated}, readerCache={warmReaderCount}).";
                }

                if (isMeasured)
                {
                    warmMs.Add(swWarm.Elapsed.TotalMilliseconds);
                    warmAlloc.Add(allocWarmDelta);
                }

                peakWs = Math.Max(peakWs, CapturePeakWorkingSet());
            }
        }
        finally
        {
            warmCache.Clear();
        }

        var after = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        peakWs = Math.Max(peakWs, after.PeakWorkingSetBytes);
        coldNote ??= $"Prepared {lastPrepared} shaders ({materialByShader.Count} material pairings) and transpiled {lastTranslated} DXBC passes with fresh ShaderPreviewSceneCache.";
        warmNote ??= $"Prepared {lastPrepared} shaders and transpiled {lastTranslated} DXBC passes with warm ShaderPreviewSceneCache ({warmReaderCount} cached readers).";

        return (
            new ExtendedBenchmarkScenarioResult
            {
                ScenarioId = "shader_prepare_cold",
                DisplayName = "Shader preparation (cold)",
                ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless),
                CacheState = "Cold",
                WarmupIterations = warmup,
                MeasuredIterations = iterations,
                Latency = BenchmarkMetricStats.Compute("Shader preparation (cold)", coldMs, coldAlloc),
                MemoryBefore = before,
                MemoryAfter = after,
                PeakWorkingSetBytes = peakWs,
                IntegrityPassed = coldOk,
                Notes = coldNote
            },
            new ExtendedBenchmarkScenarioResult
            {
                ScenarioId = "shader_prepare_warm",
                DisplayName = "Shader preparation (warm)",
                ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless),
                CacheState = "Warm",
                WarmupIterations = warmup,
                MeasuredIterations = iterations,
                Latency = BenchmarkMetricStats.Compute("Shader preparation (warm)", warmMs, warmAlloc),
                MemoryBefore = before,
                MemoryAfter = after,
                PeakWorkingSetBytes = peakWs,
                IntegrityPassed = warmOk,
                Notes = warmNote
            });
    }

    private static (ExtendedBenchmarkScenarioResult Single, ExtendedBenchmarkScenarioResult Batch) MeasureExports(
        string workRoot,
        int warmup,
        int iterations)
    {
        var singleDatasetDir = Path.Combine(workRoot, "export_single_src");
        var batchDatasetDir = Path.Combine(workRoot, "export_batch_src");
        Directory.CreateDirectory(singleDatasetDir);
        Directory.CreateDirectory(batchDatasetDir);

        var singleExpected = CreateSyntheticDataset(singleDatasetDir, fileCount: 1, assetsPerFile: 1, payloadBytes: SyntheticPayloadBytes);
        var batchExpected = CreateSyntheticDataset(batchDatasetDir, SyntheticFileCount, SyntheticAssetsPerFile, SyntheticPayloadBytes);

        var before = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        long peakWs = before.PeakWorkingSetBytes;

        var singleMs = new List<double>(iterations);
        var singleAlloc = new List<long>(iterations);
        var batchMs = new List<double>(iterations);
        var batchAlloc = new List<long>(iterations);

        bool singleOk = true;
        bool batchOk = true;
        string? singleNote = null;
        string? batchNote = null;

        var totalRounds = warmup + iterations;
        for (int round = 0; round < totalRounds; round++)
        {
            var isMeasured = round >= warmup;

            var singleOut = Path.Combine(workRoot, $"export_single_out_{round}");
            var singleReport = Path.Combine(workRoot, $"export_single_report_{round}.json");
            long allocSingleBefore = GC.GetAllocatedBytesForCurrentThread();
            var swSingle = Stopwatch.StartNew();
            var (singleExit, singleErr) = RunCliExport(singleDatasetDir, singleOut, singleReport);
            swSingle.Stop();
            long allocSingleDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocSingleBefore);

            var singleCount = Directory.Exists(singleOut) ? Directory.GetFiles(singleOut, "*", SearchOption.AllDirectories).Length : 0;
            if (singleExit != CliRunner.ExitSuccess || singleCount != singleExpected)
            {
                singleOk = false;
                singleNote ??= $"Single export failed (exit={singleExit}, files={singleCount}/{singleExpected}, err={singleErr}).";
            }

            TryDeleteDirectory(singleOut);
            TryDeleteFile(singleReport);

            var batchOut = Path.Combine(workRoot, $"export_batch_out_{round}");
            var batchReport = Path.Combine(workRoot, $"export_batch_report_{round}.json");
            long allocBatchBefore = GC.GetAllocatedBytesForCurrentThread();
            var swBatch = Stopwatch.StartNew();
            var (batchExit, batchErr) = RunCliExport(batchDatasetDir, batchOut, batchReport);
            swBatch.Stop();
            long allocBatchDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBatchBefore);

            var batchCount = Directory.Exists(batchOut) ? Directory.GetFiles(batchOut, "*", SearchOption.AllDirectories).Length : 0;
            if (batchExit != CliRunner.ExitSuccess || batchCount != batchExpected)
            {
                batchOk = false;
                batchNote ??= $"Batch export failed (exit={batchExit}, files={batchCount}/{batchExpected}, err={batchErr}).";
            }

            TryDeleteDirectory(batchOut);
            TryDeleteFile(batchReport);

            if (isMeasured)
            {
                singleMs.Add(swSingle.Elapsed.TotalMilliseconds);
                singleAlloc.Add(allocSingleDelta);
                batchMs.Add(swBatch.Elapsed.TotalMilliseconds);
                batchAlloc.Add(allocBatchDelta);
            }

            peakWs = Math.Max(peakWs, CapturePeakWorkingSet());
        }

        var after = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
        peakWs = Math.Max(peakWs, after.PeakWorkingSetBytes);
        singleNote ??= $"CLI export of {singleExpected} synthetic TextAsset.";
        batchNote ??= $"CLI batch export of {batchExpected} synthetic TextAssets across {SyntheticFileCount} serialized files.";

        TryDeleteDirectory(singleDatasetDir);
        TryDeleteDirectory(batchDatasetDir);

        return (
            new ExtendedBenchmarkScenarioResult
            {
                ScenarioId = "export_single",
                DisplayName = "Export (single asset CLI)",
                ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Synthetic | BenchmarkExecutionMode.Headless),
                CacheState = "Cold",
                WarmupIterations = warmup,
                MeasuredIterations = iterations,
                Latency = BenchmarkMetricStats.Compute("Export (single asset CLI)", singleMs, singleAlloc),
                MemoryBefore = before,
                MemoryAfter = after,
                PeakWorkingSetBytes = peakWs,
                IntegrityPassed = singleOk,
                Notes = singleNote
            },
            new ExtendedBenchmarkScenarioResult
            {
                ScenarioId = "export_batch",
                DisplayName = "Export (batch CLI)",
                ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Synthetic | BenchmarkExecutionMode.Headless),
                CacheState = "Cold",
                WarmupIterations = warmup,
                MeasuredIterations = iterations,
                Latency = BenchmarkMetricStats.Compute("Export (batch CLI)", batchMs, batchAlloc),
                MemoryBefore = before,
                MemoryAfter = after,
                PeakWorkingSetBytes = peakWs,
                IntegrityPassed = batchOk,
                Notes = batchNote
            });
    }

    private static async Task<ExtendedBenchmarkScenarioResult> MeasureProjectCloseTeardownAsync(
        string workRoot,
        int warmup,
        int iterations)
    {
        var sampleProjectDir = Path.Combine(workRoot, "close_project");
        Directory.CreateDirectory(sampleProjectDir);
        CreateSyntheticDataset(sampleProjectDir, fileCount: 2, assetsPerFile: 10, payloadBytes: 128);

        var samplesMs = new List<double>(iterations);
        var allocSamples = new List<long>(iterations);
        bool integrityOk = true;
        string? note = null;

        BenchmarkMemoryTelemetrySnapshot? lastBefore = null;
        BenchmarkMemoryTelemetrySnapshot? lastAfter = null;
        long peakWs = 0;

        var totalRounds = warmup + iterations;
        for (int round = 0; round < totalRounds; round++)
        {
            var roundRoot = Path.Combine(workRoot, $"close_round_{round}");
            var indexCacheDir = Path.Combine(roundRoot, "idx");
            Directory.CreateDirectory(indexCacheDir);

            ApplicationCompositionRoot? root = null;
            ProjectSessionScope? sessionScope = null;
            WorkspaceScope? workspaceScope = null;
            RenderDeviceScope? renderDeviceScope = null;
            MainWindowViewModel? vm = null;
            ResourceLifetimeCoordinator? coordinator = null;

            try
            {
                root = CreateIsolatedCompositionRoot(roundRoot);
                sessionScope = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
                {
                    ProjectKey = $"close-bench-{round}",
                    ProjectRootPath = sampleProjectDir,
                    IndexCacheDirectory = indexCacheDir
                });
                sessionScope.AssetsManager.LoadFolder(sampleProjectDir);
                var scan = ProjectScanner.ScanFolder(sampleProjectDir);
                var sig = sessionScope.SqliteIndexCache.GetFolderSignature(scan);
                sessionScope.SqliteIndexCache.SaveIndexCache(
                    sampleProjectDir,
                    sig,
                    scan,
                    "2022.3.20f1",
                    sessionScope.AssetsManager.ProjectIndex.GetHandles().ToList(),
                    preserveSemanticRelations: false,
                    markIndexingCompleted: true);

                workspaceScope = root.CreateWorkspaceScope(projectSession: sessionScope);
                renderDeviceScope = root.RenderDeviceScopeFactory.Create($"close-render-{round}");
                var trackedDevice = new NoOpDisposable();
                renderDeviceScope.AttachDevice(trackedDevice, ShaderPreviewBackendKind.OpenGL, "Headless Benchmark Device");
                sessionScope.TrackResource(new NoOpDisposable());
                workspaceScope.TrackResource(new NoOpDisposable());

                vm = new MainWindowViewModel(
                    dialogService: HeadlessDialogService.Instance,
                    dispatchToUi: static a => a(),
                    productivityStore: root.ProductivityStore,
                    sessionRecoveryService: root.SessionRecovery);

                var host = new BenchmarkTeardownHost(
                    sessionScope.AssetLoadingService,
                    vm,
                    sessionScope.AssetsManager,
                    sessionScope.SqliteIndexCache,
                    sessionScope,
                    workspaceScope,
                    renderDeviceScope);

                coordinator = new ResourceLifetimeCoordinator(ImmediateUiDispatcher.Instance);
                var roundBefore = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
                lastBefore = roundBefore;
                peakWs = Math.Max(peakWs, roundBefore.PeakWorkingSetBytes);

                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                var closed = await coordinator.ExecuteUnifiedTeardownAsync(host, TeardownWaitTimeout).ConfigureAwait(false);
                sw.Stop();
                long allocDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

                var stageCount = coordinator.RecordedTeardownStages.Count;
                if (!closed || stageCount != 13 || !sessionScope.IsDisposed || !workspaceScope.IsDisposed || !renderDeviceScope.IsDisposed)
                {
                    integrityOk = false;
                    note ??= $"Unexpected teardown outcome (closed={closed}, stages={stageCount}, sessionDisposed={sessionScope.IsDisposed}, workspaceDisposed={workspaceScope.IsDisposed}, renderDisposed={renderDeviceScope.IsDisposed}).";
                }

                if (round >= warmup)
                {
                    samplesMs.Add(sw.Elapsed.TotalMilliseconds);
                    allocSamples.Add(allocDelta);
                }
            }
            finally
            {
                await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().ConfigureAwait(false);
                coordinator?.Dispose();
                vm?.Dispose();
                renderDeviceScope?.Dispose();
                workspaceScope?.Dispose();
                sessionScope?.Dispose();
                root?.Dispose();
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(roundRoot);
            }

            var roundAfter = SyntheticBenchmarkHarness.CaptureMemoryTelemetry();
            lastAfter = roundAfter;
            peakWs = Math.Max(peakWs, roundAfter.PeakWorkingSetBytes);
        }

        TryDeleteDirectory(sampleProjectDir);
        note ??= "Executed deterministic 13-stage ResourceLifetimeCoordinator teardown with live SQLite cache and loaded AssetsManager.";

        return new ExtendedBenchmarkScenarioResult
        {
            ScenarioId = "project_close_teardown",
            DisplayName = "Project close (13-stage teardown)",
            ExecutionMode = FormatExecutionMode(BenchmarkExecutionMode.Integration | BenchmarkExecutionMode.Headless),
            CacheState = "Cold",
            WarmupIterations = warmup,
            MeasuredIterations = iterations,
            Latency = BenchmarkMetricStats.Compute("Project close (13-stage teardown)", samplesMs, allocSamples),
            MemoryBefore = lastBefore ?? SyntheticBenchmarkHarness.CaptureMemoryTelemetry(),
            MemoryAfter = lastAfter ?? SyntheticBenchmarkHarness.CaptureMemoryTelemetry(),
            PeakWorkingSetBytes = peakWs,
            IntegrityPassed = integrityOk,
            Notes = note
        };
    }

    private static (int PreparedCount, int TranslatedCount) PrepareAndTranspileAllShaders(
        IReadOnlyList<Shader> shaders,
        IReadOnlyDictionary<Shader, Material> materialByShader,
        AssetsManager manager,
        ShaderPreviewSceneCache cache)
    {
        int preparedCount = 0;
        int translatedCount = 0;

        for (int i = 0; i < shaders.Count; i++)
        {
            var shader = shaders[i];
            materialByShader.TryGetValue(shader, out var mat);
            var scene = ShaderPreviewService.Prepare(
                shader,
                mat,
                static (_, _) => throw new InvalidDataException("Unexpected external source dependency in fixture shader."),
                manager.ResolveHandle,
                CancellationToken.None,
                cache: cache);
            preparedCount++;

            foreach (var draw in scene.Operations.OfType<ShaderPreviewDraw>())
            {
                if (draw.Pass.Vertex?.Bytecode is { Length: > 0 } vsBytes
                    && draw.Pass.Fragment?.Bytecode is { Length: > 0 } psBytes
                    && ShaderPreviewService.DetectStageIrFormat(vsBytes) == PreviewShaderIrFormat.Dxbc
                    && ShaderPreviewService.DetectStageIrFormat(psBytes) == PreviewShaderIrFormat.Dxbc)
                {
                    _ = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                        vsBytes,
                        psBytes,
                        GlslTargetProfile.OpenGl45Core,
                        GeometryBytecode: draw.Pass.Geometry?.Bytecode,
                        HullBytecode: draw.Pass.Hull?.Bytecode,
                        DomainBytecode: draw.Pass.Domain?.Bytecode));
                    translatedCount++;
                }
            }
        }

        return (preparedCount, translatedCount);
    }

    private static (int ExitCode, string Stderr) RunCliExport(string datasetDir, string outputDir, string reportPath)
    {
        using var stdoutWriter = new StringWriter();
        using var stderrWriter = new StringWriter();
        var exitCode = CliRunner.Run(
            [
                "export",
                "--no-local-profiles",
                "--no-decompression-cache",
                datasetDir,
                "--output",
                outputDir,
                "--type",
                "TextAsset",
                "--report",
                reportPath
            ],
            stdoutWriter,
            stderrWriter);
        return (exitCode, stderrWriter.ToString());
    }

    private static (bool Ok, int PixelBytes, PreviewMemoryMetrics? GpuMetrics, int? NativeResourceCount, string? Error) ExecuteSingleScene3DColdFrame(
        GraphicsBackendProbe probe,
        IReadOnlyList<GameObject> roots)
    {
        try
        {
            using var session = CreateWarmScene3DSession(probe, roots);
            var pixelBytes = session.RenderFrame(0f);
            var metrics = session.CaptureGpuMemoryMetrics();
            var nativeCount = session.GetNativeGraphicsResourceCount();
            return (session.LastFrameTimingFinite, pixelBytes, metrics, nativeCount, null);
        }
        catch (Exception ex)
        {
            return (false, 0, null, null, ex.Message);
        }
    }

    private static IScene3DBenchmarkSession CreateWarmScene3DSession(
        GraphicsBackendProbe probe,
        IReadOnlyList<GameObject> roots)
    {
        var snapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "ExtendedBenchmarkScene");
        if (probe.Kind == BenchmarkGraphicsBackendKind.SkiaCpuFallback)
        {
            return new SkiaCpuScene3DSession(snapshot);
        }

        IShaderPreviewDevice device = probe.Kind switch
        {
            BenchmarkGraphicsBackendKind.Direct3D11 => new D3D11PreviewDevice(),
            BenchmarkGraphicsBackendKind.VulkanHardware => new VulkanPreviewDevice(forceSoftware: false),
            BenchmarkGraphicsBackendKind.OpenGl => new OpenGlPreviewDevice(forceSoftware: null),
            BenchmarkGraphicsBackendKind.VulkanSoftware => new VulkanPreviewDevice(forceSoftware: true),
            _ => throw new InvalidOperationException($"Unsupported benchmark graphics backend: {probe.Kind}")
        };

        return new NativeGpuScene3DSession(device, snapshot);
    }

    private static GraphicsBackendProbe ProbeGraphicsBackend()
    {
        if (OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return new GraphicsBackendProbe(BenchmarkGraphicsBackendKind.Direct3D11, "Direct3D 11", IsPhysicalGpu: true);
        }

        if (VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
        {
            bool isSoftware = false;
            try
            {
                using var probe = new VulkanPreviewDevice(forceSoftware: false);
                isSoftware = probe.Capabilities.IsSoftwareRenderer;
                return new GraphicsBackendProbe(
                    BenchmarkGraphicsBackendKind.VulkanHardware,
                    probe.BackendName,
                    IsPhysicalGpu: !isSoftware);
            }
            catch
            {
            }
        }

        if (OpenGlOffscreenContext.IsAvailable(out _))
        {
            try
            {
                using var probe = new OpenGlPreviewDevice(forceSoftware: null);
                return new GraphicsBackendProbe(
                    BenchmarkGraphicsBackendKind.OpenGl,
                    probe.BackendName,
                    IsPhysicalGpu: !probe.Capabilities.IsSoftwareRenderer);
            }
            catch
            {
            }
        }

        if (VulkanPreviewDevice.IsAvailable(out _, forceSoftware: true))
        {
            return new GraphicsBackendProbe(BenchmarkGraphicsBackendKind.VulkanSoftware, "Vulkan Software", IsPhysicalGpu: false);
        }

        return new GraphicsBackendProbe(BenchmarkGraphicsBackendKind.SkiaCpuFallback, "SkiaCpu", IsPhysicalGpu: false);
    }

    private static int CreateSyntheticDataset(string datasetDir, int fileCount, int assetsPerFile, int payloadBytes)
    {
        for (int fileIdx = 0; fileIdx < fileCount; fileIdx++)
        {
            var assets = new (long PathId, string Name, string Script)[assetsPerFile];
            for (int assetIdx = 0; assetIdx < assetsPerFile; assetIdx++)
            {
                var pathId = (fileIdx * 10_000L) + assetIdx + 100L;
                var name = $"bench_f{fileIdx:D3}_t{assetIdx:D4}";
                var sb = new StringBuilder(payloadBytes + 32);
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"f={fileIdx:D3};a={assetIdx:D4};"));
                var seq = 0;
                while (sb.Length < payloadBytes)
                {
                    sb.Append(string.Create(CultureInfo.InvariantCulture, $"v{seq:D2}={(fileIdx * 29 + assetIdx * 13 + seq) % 991:D3};"));
                    seq++;
                }

                var script = sb.Length > payloadBytes ? sb.ToString(0, payloadBytes) : sb.ToString();
                assets[assetIdx] = (pathId, name, script);
            }

            var serializedBytes = SyntheticSerializedFile.BuildTextAssets(assets, out _);
            File.WriteAllBytes(Path.Combine(datasetDir, $"level{fileIdx}"), serializedBytes);
        }

        return fileCount * assetsPerFile;
    }

    private static (SerializedFile File, List<GameObject> Roots) BuildSyntheticScene3D(
        AssetsManager manager,
        string sfName,
        int totalGameObjects,
        int rendererCount,
        int uniqueMeshCount,
        int meshSubdivisions)
    {
        var sf = CreateSyntheticSerializedFile(manager, sfName);
        long nextPathId = 1000;

        var meshes = new Mesh[uniqueMeshCount];
        for (int m = 0; m < uniqueMeshCount; m++)
        {
            meshes[m] = CreateSyntheticGridMesh(sf, nextPathId++, $"SceneMesh_{m:D2}", meshSubdivisions, m * 0.25f);
        }

        const int materialCount = 4;
        var materials = new Material[materialCount];
        for (int m = 0; m < materialCount; m++)
        {
            float t = m / (float)materialCount;
            materials[m] = CreateSyntheticMaterial(sf, nextPathId++, $"SceneMat_{m:D2}", 0.25f + 0.65f * t, 0.5f, 0.85f - 0.5f * t);
        }

        var roots = new List<GameObject>();
        var allTransforms = new Transform[totalGameObjects];
        var childLists = new List<PPtr<Transform>>[totalGameObjects];
        int rootGroups = Math.Max(4, totalGameObjects / 60);
        int renderersCreated = 0;
        int rendererStride = Math.Max(1, totalGameObjects / Math.Max(1, rendererCount));

        for (int i = 0; i < totalGameObjects; i++)
        {
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.assetsFile = sf;
            go.m_PathID = nextPathId++;
            go.type = ClassIDType.GameObject;
            go.m_Name = i < rootGroups ? $"Root_{i:D2}" : $"Node_{i:D4}";
            go.m_IsActive = true;
            go.m_Layer = i % 4;
            sf.AddObject(go);

            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.assetsFile = sf;
            tr.m_PathID = nextPathId++;
            tr.type = ClassIDType.Transform;
            tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
            tr.m_LocalPosition = new AssetStudio.Vector3(((i % 12) - 6) * 2.0f, (i / 48) * 1.5f, ((i / 12) % 12) * 2.0f);
            tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
            tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
            sf.AddObject(tr);

            go.m_Transform = tr;
            allTransforms[i] = tr;

            if (i < rootGroups)
            {
                tr.m_Father = new PPtr<Transform>(0, 0, sf);
                roots.Add(go);
            }
            else
            {
                int parentIdx = i % rootGroups;
                tr.m_Father = new PPtr<Transform>(0, allTransforms[parentIdx].m_PathID, sf);
                childLists[parentIdx] ??= new List<PPtr<Transform>>(16);
                childLists[parentIdx].Add(new PPtr<Transform>(0, tr.m_PathID, sf));
            }

            if (renderersCreated < rendererCount && i >= rootGroups && (i % rendererStride == 0 || (totalGameObjects - i) <= (rendererCount - renderersCreated)))
            {
                var mesh = meshes[renderersCreated % uniqueMeshCount];
                var mat = materials[renderersCreated % materialCount];

                var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
                mf.assetsFile = sf;
                mf.m_PathID = nextPathId++;
                mf.type = ClassIDType.MeshFilter;
                mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
                mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
                sf.AddObject(mf);

                var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
                mr.assetsFile = sf;
                mr.m_PathID = nextPathId++;
                mr.type = ClassIDType.MeshRenderer;
                mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
                mr.m_Enabled = true;
                mr.m_Materials = [new PPtr<Material>(0, mat.m_PathID, sf)];
                sf.AddObject(mr);

                go.m_MeshFilter = mf;
                go.m_MeshRenderer = mr;
                go.m_Components =
                [
                    new PPtr<Component>(0, tr.m_PathID, sf),
                    new PPtr<Component>(0, mf.m_PathID, sf),
                    new PPtr<Component>(0, mr.m_PathID, sf)
                ];
                renderersCreated++;
            }
            else
            {
                go.m_Components = [new PPtr<Component>(0, tr.m_PathID, sf)];
            }
        }

        for (int i = 0; i < totalGameObjects; i++)
        {
            allTransforms[i].m_Children = childLists[i] != null
                ? childLists[i].ToArray()
                : Array.Empty<PPtr<Transform>>();
        }

        return (sf, roots);
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.version = [2022, 3, 20, 1];
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Texture2D CreateSyntheticRgba32Texture(
        SerializedFile sf,
        long pathId,
        string name,
        int width,
        int height,
        int mipCount)
    {
        var bytes = new List<byte>();
        int w = width;
        int h = height;
        for (int m = 0; m < Math.Max(1, mipCount); m++)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bytes.Add((byte)((x * 255) / Math.Max(1, w - 1)));
                    bytes.Add((byte)((y * 255) / Math.Max(1, h - 1)));
                    bytes.Add((byte)(64 + ((x + y + m) % 128)));
                    bytes.Add(255);
                }
            }

            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
        }

        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.assetsFile = sf;
        tex.m_PathID = pathId;
        tex.type = ClassIDType.Texture2D;
        tex.version = sf.version;
        tex.platform = BuildTarget.StandaloneWindows64;
        tex.m_Name = name;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = Math.Max(1, mipCount);
        tex.m_MipMap = mipCount > 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.m_TextureSettings = new GLTextureSettings();
        tex.image_data = new ResourceReader(bytes.ToArray());
        sf.AddObject(tex);
        return tex;
    }

    private static Mesh CreateSyntheticGridMesh(
        SerializedFile sf,
        long pathId,
        string name,
        int subdivisions,
        float seedOffset)
    {
        var vertsPerSide = subdivisions + 1;
        var vertexCount = vertsPerSide * vertsPerSide;
        var vertices = new float[vertexCount * 3];
        var normals = new float[vertexCount * 3];
        var uvs = new float[vertexCount * 2];

        for (int z = 0; z < vertsPerSide; z++)
        {
            for (int x = 0; x < vertsPerSide; x++)
            {
                int idx = (z * vertsPerSide) + x;
                float u = (float)x / subdivisions;
                float v = (float)z / subdivisions;
                vertices[idx * 3] = (u - 0.5f) * 2.0f + seedOffset;
                vertices[idx * 3 + 1] = MathF.Sin((u + v + seedOffset) * MathF.PI) * 0.25f;
                vertices[idx * 3 + 2] = (v - 0.5f) * 2.0f;
                normals[idx * 3] = 0f;
                normals[idx * 3 + 1] = 1f;
                normals[idx * 3 + 2] = 0f;
                uvs[idx * 2] = u;
                uvs[idx * 2 + 1] = v;
            }
        }

        var indices = new List<uint>(subdivisions * subdivisions * 6);
        for (int z = 0; z < subdivisions; z++)
        {
            for (int x = 0; x < subdivisions; x++)
            {
                uint topLeft = (uint)((z * vertsPerSide) + x);
                uint topRight = topLeft + 1;
                uint bottomLeft = (uint)(((z + 1) * vertsPerSide) + x);
                uint bottomRight = bottomLeft + 1;
                indices.Add(topLeft);
                indices.Add(bottomLeft);
                indices.Add(topRight);
                indices.Add(topRight);
                indices.Add(bottomLeft);
                indices.Add(bottomRight);
            }
        }

        var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        subMesh.firstByte = 0;
        subMesh.indexCount = (uint)indices.Count;
        subMesh.topology = GfxPrimitiveType.Triangles;
        subMesh.localAABB = new AABB
        {
            m_Center = new AssetStudio.Vector3(seedOffset, 0f, 0f),
            m_Extent = new AssetStudio.Vector3(1f, 0.5f, 1f)
        };

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.version = sf.version;
        typeof(Mesh)
            .GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(mesh, true);
        mesh.m_Name = name;
        mesh.m_VertexCount = vertexCount;
        mesh.m_Vertices = vertices;
        mesh.m_Normals = normals;
        mesh.m_UV0 = uvs;
        mesh.m_Indices = indices;
        mesh.m_SubMeshes = [subMesh];
        sf.AddObject(mesh);
        return mesh;
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        float r,
        float g,
        float b)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = sf;
        mat.m_PathID = pathId;
        mat.type = ClassIDType.Material;
        mat.version = sf.version;
        mat.m_Name = name;
        mat.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        mat.m_SavedProperties.m_Colors =
        [
            new KeyValuePair<string, Color>("_BaseColor", new Color(r, g, b, 1f))
        ];
        sf.AddObject(mat);
        return mat;
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(string rootPath) =>
        new(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(rootPath, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(rootPath, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(rootPath, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(rootPath, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(rootPath, "analysis"))
        });

    private static BenchmarkEnvironmentInfo CreateEnvironmentInfo()
    {
        var identity = ExportBuildIdentity.Resolve(typeof(AppVersionInfo).Assembly);
        return new BenchmarkEnvironmentInfo
        {
            OperatingSystem = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessorCount = Environment.ProcessorCount,
            DotNetRuntime = RuntimeInformation.FrameworkDescription,
            AppVersion = identity.Version,
            DisplayVersion = identity.DisplayVersion,
            BuildChannel = identity.BuildChannel,
            CommitHash = identity.CommitHash
        };
    }

    private static string FormatExecutionMode(BenchmarkExecutionMode mode)
    {
        var labels = new List<string>(6);
        if (mode.HasFlag(BenchmarkExecutionMode.Unit)) labels.Add("Unit");
        if (mode.HasFlag(BenchmarkExecutionMode.Synthetic)) labels.Add("Synthetic");
        if (mode.HasFlag(BenchmarkExecutionMode.Integration)) labels.Add("Integration");
        if (mode.HasFlag(BenchmarkExecutionMode.Headless)) labels.Add("Headless");
        if (mode.HasFlag(BenchmarkExecutionMode.PhysicalGpu)) labels.Add("PhysicalGpu");
        if (mode.HasFlag(BenchmarkExecutionMode.SoftwareRendering)) labels.Add("SoftwareRendering");
        return labels.Count == 0 ? "None" : string.Join(", ", labels);
    }

    private static double ComputeSpeedup(double coldMedianMs, double warmMedianMs) =>
        warmMedianMs > 0.0001 ? Math.Round(coldMedianMs / warmMedianMs, 2) : 0.0;

    private static long CapturePeakWorkingSet()
    {
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        return Math.Max(0L, proc.PeakWorkingSet64);
    }

    private static int ReadEnvInt(string variableName, int defaultValue, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(variableName);
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Clamp(parsed, min, max);
        }

        return defaultValue;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private enum BenchmarkGraphicsBackendKind
    {
        Direct3D11,
        VulkanHardware,
        OpenGl,
        VulkanSoftware,
        SkiaCpuFallback
    }

    private readonly record struct GraphicsBackendProbe(
        BenchmarkGraphicsBackendKind Kind,
        string BackendName,
        bool IsPhysicalGpu);

    private interface IScene3DBenchmarkSession : IDisposable
    {
        bool LastFrameTimingFinite { get; }
        int RenderFrame(float yawRadians);
        PreviewMemoryMetrics? CaptureGpuMemoryMetrics();
        int? GetNativeGraphicsResourceCount();
    }

    private sealed class NativeGpuScene3DSession : IScene3DBenchmarkSession
    {
        private readonly IShaderPreviewDevice _device;
        private readonly D3D11ShaderPreviewRenderer.SceneRenderer _renderer;
        private readonly List<Scene3DShaderDraw> _draws;
        private readonly NumericsMatrix4x4 _projection;
        private readonly NumericsVector3 _target;
        private readonly float _orbitRadius;
        private readonly float _orbitHeight;
        private readonly int _uploadedMeshCount;
        private readonly int _uploadedMaterialCount;

        public NativeGpuScene3DSession(IShaderPreviewDevice device, Scene3DPreviewSnapshot snapshot)
        {
            D3D11ShaderPreviewRenderer.SceneRenderer? renderer = null;
            try
            {
                _device = device;
                renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
                _renderer = renderer;

                for (int i = 0; i < snapshot.UniqueMeshes.Count; i++)
                {
                    var payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(snapshot.UniqueMeshes[i]);
                    if (payload.InterleavedPosNormUv.Length >= Scene3DMeshGeometryPayload.VertexFloatStride && payload.Indices.Length >= 3)
                    {
                        _renderer.AddMesh(i + 1, payload.InterleavedPosNormUv, payload.Indices);
                        _uploadedMeshCount++;
                    }
                }

                const int fallbackMaterialKey = 1;
                _renderer.SetFallbackMaterial(
                    fallbackMaterialKey,
                    new FallbackPbrMaterialData(
                        BaseColorLinear: new NumericsVector4(0.62f, 0.68f, 0.78f, 1f),
                        EmissionColorLinear: NumericsVector4.Zero,
                        UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                        Metallic: 0.15f,
                        Smoothness: 0.45f));
                _uploadedMaterialCount = 1;

                _draws = new List<Scene3DShaderDraw>(snapshot.Items.Count);
                for (int i = 0; i < snapshot.Items.Count; i++)
                {
                    var item = snapshot.Items[i];
                    if (item.MeshIndex < 0 || item.MeshIndex >= _uploadedMeshCount)
                    {
                        continue;
                    }

                    _draws.Add(new Scene3DShaderDraw(
                        ItemIndex: i,
                        MaterialKey: fallbackMaterialKey,
                        MeshKey: item.MeshIndex + 1,
                        WorldUnity: item.WorldMatrix,
                        ViewDepth: (float)i,
                        IsFallbackPbr: true,
                        CastShadows: 0,
                        ReceiveShadows: 0));
                }

                _target = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
                var extent = NumericsVector3.Max(snapshot.FocusBoundsMax - snapshot.FocusBoundsMin, new NumericsVector3(2f));
                _orbitRadius = Math.Max(8f, extent.Length() * 0.9f);
                _orbitHeight = Math.Max(4f, extent.Y * 0.75f);
                _projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(
                    MathF.PI / 4f,
                    (float)SceneRenderWidth / SceneRenderHeight,
                    0.1f,
                    500f);
            }
            catch
            {
                if (renderer != null)
                {
                    renderer.Dispose();
                }
                else
                {
                    device.Dispose();
                }

                throw;
            }
        }

        public bool LastFrameTimingFinite { get; private set; } = true;

        public int RenderFrame(float yawRadians)
        {
            var eye = _target + new NumericsVector3(
                MathF.Sin(yawRadians) * _orbitRadius,
                _orbitHeight,
                MathF.Cos(yawRadians) * _orbitRadius);
            var view = NumericsMatrix4x4.CreateLookAt(eye, _target, NumericsVector3.UnitY);
            var options = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableFog = false,
                RequireCpuReadback = true
            };

            var frame = _renderer.Render(
                _draws,
                view,
                _projection,
                eye,
                SceneRenderWidth,
                SceneRenderHeight,
                yawRadians,
                CancellationToken.None,
                options,
                sceneLighting: null,
                cameraNear: 0.1f,
                cameraFar: 500f);

            LastFrameTimingFinite = double.IsFinite(_renderer.LastFrameCpuMilliseconds)
                && _renderer.LastFrameCpuMilliseconds >= 0.0;
            return frame.RgbaPixels.Length;
        }

        public PreviewMemoryMetrics? CaptureGpuMemoryMetrics() => _renderer.CaptureMemoryMetrics();

        public int? GetNativeGraphicsResourceCount() => _device switch
        {
            D3D11PreviewDevice dx => dx.CachedShaderCount + dx.CachedInputLayoutCount + _uploadedMeshCount + _uploadedMaterialCount,
            VulkanPreviewDevice vk => (int)Math.Min(int.MaxValue, vk.Stats.FramebuffersCreated + vk.Stats.NativeSpirVModulesLoaded + _uploadedMeshCount + _uploadedMaterialCount),
            _ => _uploadedMeshCount + _uploadedMaterialCount
        };

        public void Dispose()
        {
            _renderer.Dispose();
        }
    }

    private sealed class SkiaCpuScene3DSession : IScene3DBenchmarkSession
    {
        private readonly Scene3DPreviewSnapshot _snapshot;
        private readonly NumericsMatrix4x4 _projection;
        private readonly NumericsVector3 _target;
        private readonly float _orbitRadius;
        private readonly float _orbitHeight;
        private readonly SKSurface _surface;
        private readonly byte[] _pixelBuffer;

        public SkiaCpuScene3DSession(Scene3DPreviewSnapshot snapshot)
        {
            _snapshot = snapshot;
            _target = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
            var extent = NumericsVector3.Max(snapshot.FocusBoundsMax - snapshot.FocusBoundsMin, new NumericsVector3(2f));
            _orbitRadius = Math.Max(8f, extent.Length() * 0.9f);
            _orbitHeight = Math.Max(4f, extent.Y * 0.75f);
            _projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(
                MathF.PI / 4f,
                (float)SceneRenderWidth / SceneRenderHeight,
                0.1f,
                500f);
            _surface = SKSurface.Create(new SKImageInfo(SceneRenderWidth, SceneRenderHeight, SKColorType.Rgba8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("Failed to create Skia CPU fallback surface.");
            _pixelBuffer = new byte[SceneRenderWidth * SceneRenderHeight * 4];
        }

        public bool LastFrameTimingFinite => true;

        public int RenderFrame(float yawRadians)
        {
            var eye = _target + new NumericsVector3(
                MathF.Sin(yawRadians) * _orbitRadius,
                _orbitHeight,
                MathF.Cos(yawRadians) * _orbitRadius);
            var view = NumericsMatrix4x4.CreateLookAt(eye, _target, NumericsVector3.UnitY);
            var vp = view * _projection;

            var canvas = _surface.Canvas;
            canvas.Clear(new SKColor(28, 32, 40, 255));
            using var paint = new SKPaint
            {
                Color = new SKColor(145, 175, 220, 255),
                Style = SKPaintStyle.Fill,
                IsAntialias = false
            };

            for (int i = 0; i < _snapshot.Items.Count; i++)
            {
                var item = _snapshot.Items[i];
                var center = (item.WorldMin + item.WorldMax) * 0.5f;
                var clip = NumericsVector4.Transform(new NumericsVector4(center, 1f), vp);
                if (clip.W <= 0.001f)
                {
                    continue;
                }

                float ndcX = clip.X / clip.W;
                float ndcY = clip.Y / clip.W;
                float sx = (ndcX * 0.5f + 0.5f) * SceneRenderWidth;
                float sy = (1f - (ndcY * 0.5f + 0.5f)) * SceneRenderHeight;
                canvas.DrawRect(sx - 3f, sy - 3f, 6f, 6f, paint);
            }

            using var image = _surface.Snapshot();
            var info = new SKImageInfo(SceneRenderWidth, SceneRenderHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
            var handle = GCHandle.Alloc(_pixelBuffer, GCHandleType.Pinned);
            try
            {
                image.ReadPixels(info, handle.AddrOfPinnedObject(), SceneRenderWidth * 4, 0, 0);
            }
            finally
            {
                handle.Free();
            }

            return _pixelBuffer.Length;
        }

        public PreviewMemoryMetrics? CaptureGpuMemoryMetrics() => null;

        public int? GetNativeGraphicsResourceCount() => 0;

        public void Dispose()
        {
            _surface.Dispose();
        }
    }

    private sealed class CapturingSurfaceHost : IPreviewSurfaceHost
    {
        public bool IsClosingOrClosed { get; set; }
        public PreviewSurfaceKind ActiveSurfaceKind { get; private set; } = PreviewSurfaceKind.None;

        public bool PostIfCurrent(PreviewSession session, Action action)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable)
            {
                return false;
            }

            action();
            return true;
        }

        public ValueTask<bool> InvokeIfCurrentAsync(PreviewSession session, Action action, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromResult(false);
            }

            action();
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromResult(false);
            }

            ActiveSurfaceKind = presentation.SurfaceKind;
            return ValueTask.FromResult(true);
        }

        public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null) =>
            ActiveSurfaceKind = PreviewSurfaceKind.None;

        public void SuspendActiveSurface() { }
        public void ResumeActiveSurface() { }
        public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null) { }
    }

    private sealed class BenchmarkTeardownHost : IResourceLifetimeTeardownHost
    {
        public BenchmarkTeardownHost(
            AssetLoadingService loadingService,
            MainWindowViewModel viewModel,
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            ProjectSessionScope projectSessionScope,
            WorkspaceScope workspaceScope,
            RenderDeviceScope renderDeviceScope)
        {
            LoadingService = loadingService;
            ViewModel = viewModel;
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            ProjectSessionScope = projectSessionScope;
            WorkspaceScope = workspaceScope;
            RenderDeviceScope = renderDeviceScope;
            AssemblyLoader = new AssemblyLoader();
            ProjectSessionCoordinatorService = new ProjectSessionCoordinatorService();
            PreviewResolutionCoordinatorService = new PreviewResolutionCoordinatorService();
        }

        public AssetLoadingService LoadingService { get; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public AssemblyLoader AssemblyLoader { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public ProjectSessionCoordinatorService ProjectSessionCoordinatorService { get; }
        public PreviewResolutionCoordinatorService PreviewResolutionCoordinatorService { get; }
        public ProjectSessionScope? ProjectSessionScope { get; }
        public WorkspaceScope? WorkspaceScope { get; }
        public RenderDeviceScope? RenderDeviceScope { get; }
        public ApplicationCompositionRoot? OwnedCompositionRoot => null;
        public bool UsesExplicitTeardownStages => true;

        public void SnapshotAndSaveWorkspaceTabsIfReady() { }
        public void TeardownActiveProjectSession() { }
        public void CancelLazySceneHierarchyOperations() { }
        public void CancelProgressiveScan() { }
        public void CancelProjectAnalysis() { }
        public void CancelPendingArenaCoalescedSort() { }
        public void CancelPendingPreview() { }
        public void CancelRequestCoordinators() { }
        public void CancelPreloader() { }
        public void StopMediaAndTimersForNavigation() { }
        public void FlushAvatarPreviewSettingsSave() { }
        public void CancelAdditionalTeardownWork() { }
        public void ClearPreviewAndAnimationCaches() { }
        public void TeardownWorkspaceAndPreviews() { }
        public void DetachUiEventHandlersAndTimers() { }
        public void DisposeMediaAndAudioServices() { }
        public void ClearUiCollectionsAndSessionState() { }
        public void RestoreStaticHooks() { }
        public void ClearAuxiliaryStaticCaches() { }
        public void DisposeAuxiliaryRuntimes() { }
        public void DetachDataContext() { }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class TempWorkDir : IDisposable
    {
        public string Root { get; }

        public TempWorkDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"AssetStudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose() => TryDeleteDirectory(Root);
    }
}
