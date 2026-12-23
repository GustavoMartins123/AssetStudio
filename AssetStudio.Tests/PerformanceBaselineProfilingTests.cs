#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed partial class PerformanceBaselineProfilingTests
{
    private const int DefaultCompactWarmup = 1;
    private const int DefaultCompactIterations = 3;
    private const int DefaultFullWarmup = 1;
    private const int DefaultFullIterations = 5;
    private const string Fixture60005Lz4 = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005Lzma = "6000.5/fixture/StandaloneWindows64/lzma/fixture";
    private const string Fixture60007Lz4 = "6000.7/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture70000Lz4 = "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture20223PlayerAssets = "2022.3/player-mono/sharedassets0.assets";
    private const string Fixture60005SailBundle = "6000.5/animated-mesh/sail.bundle";

    private static readonly TimeSpan TeardownWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly ITestOutputHelper _output;

    public PerformanceBaselineProfilingTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task ComprehensivePerformanceBaseline_CollectsAllSubsystemMetricsAndVerifiesIntegrity()
    {
        var config = BaselineRunConfig.FromEnvironment();
        var report = ComprehensivePerformanceBaselineReport.CreateForCurrentHost(
            contentionEnvironmentNote: config.IsFull
                ? "Full-scale single-threaded test runner (xunit.maxParallelThreads=1)."
                : "Compact integrity mode (xunit.maxParallelThreads=1).");

        using var workDir = new TempWorkDir("perf-baseline");
        var scaledProjectDir = Path.Combine(workDir.Root, "scaled_project");
        var scaledCacheDir = Path.Combine(workDir.Root, "scaled_cache");
        Directory.CreateDirectory(scaledProjectDir);
        Directory.CreateDirectory(scaledCacheDir);

        try
        {
            await MeasureStartupProbesAsync(report, workDir.Root, config);
            MeasureDiscoveryAndHeaderLoading(report, workDir.Root, config);
            MeasureIndexingAndWarmReopen(report, scaledProjectDir, scaledCacheDir, config);
            MeasureHierarchyAndSemanticReferences(report, workDir.Root, config);
            MeasureSearchFilterSortAndVirtualization(report, scaledProjectDir, scaledCacheDir, config);
            await MeasurePreviewPipelinesAsync(report, config);
            MeasureThroughputBenchmarks(report, workDir.Root, config);
            MeasureBundleDecompressionBenchmarks(report, workDir.Root, config);
            MeasureLazyMaterializationBenchmarks(report, workDir.Root, config);
            MeasureGpuBackendsMatrix(report, config);
            MeasureExportAndEditing(report, workDir.Root, config);
            report.SessionTeardown = await MeasureSessionCloseTeardownRetentionAsync(workDir.Root, config);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scaledCacheDir);
            TryDeleteDirectory(scaledProjectDir);
        }

        report.AllIntegrityChecksPassed =
            report.Scenarios.All(static s => s.IntegrityPassed)
            && report.Throughputs.All(static t => t.IntegrityPassed)
            && report.GpuBackends.All(static g => g.IntegrityPassed)
            && (report.SessionTeardown?.IntegrityPassed ?? false);

        if (!string.IsNullOrWhiteSpace(config.OutputDirectory))
        {
            var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
            var resolvedOut = Path.IsPathRooted(config.OutputDirectory)
                ? Path.GetFullPath(config.OutputDirectory)
                : Path.GetFullPath(Path.Combine(repoRoot, config.OutputDirectory));
            Directory.CreateDirectory(resolvedOut);
            report.WriteJson(Path.Combine(resolvedOut, "baseline-core.json"));
            report.WriteMarkdown(Path.Combine(resolvedOut, "baseline-core.md"));
        }

        _output.WriteLine(
            $"Baseline completed (scale={config.Scale}, scenarios={report.Scenarios.Count}, throughputs={report.Throughputs.Count}, gpuBackends={report.GpuBackends.Count}, allPass={report.AllIntegrityChecksPassed}).");

        Assert.NotEmpty(report.Scenarios);
        Assert.NotEmpty(report.Throughputs);
        Assert.NotEmpty(report.GpuBackends);
        Assert.NotNull(report.SessionTeardown);

        var failures = new List<string>();
        foreach (var s in report.Scenarios.Where(static s => !s.IntegrityPassed))
        {
            failures.Add($"Scenario '{s.ScenarioId}': {s.IntegrityDetails}");
        }
        foreach (var t in report.Throughputs.Where(static t => !t.IntegrityPassed))
        {
            failures.Add($"Throughput '{t.BenchmarkId}': {t.Notes}");
        }
        foreach (var g in report.GpuBackends.Where(static g => !g.IntegrityPassed))
        {
            failures.Add($"GpuBackend '{g.BackendName}': {g.Notes}");
        }
        if (report.SessionTeardown is { IntegrityPassed: false } td)
        {
            failures.Add($"SessionTeardown: {td.Notes}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void TraceWorkload_IndexingSearchFilterSort()
    {
        bool traceMode = IsEnvEnabled("ASSETSTUDIO_TRACE_WORKLOAD");
        using var workDir = new TempWorkDir("trace-index");
        string dataDir = Path.Combine(workDir.Root, "data");
        string cacheDir = Path.Combine(workDir.Root, "cache");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(cacheDir);

        int fileCount = traceMode ? 12 : 2;
        int assetsPerFile = traceMode ? 1500 : 120;
        int loops = traceMode ? 4 : 1;
        int arenaCount = traceMode ? 120_000 : 4_000;

        CreateSyntheticTextAssetDataset(dataDir, fileCount, assetsPerFile, payloadBytes: 256);
        var projectIndex = new ProjectIndex();

        for (int iter = 0; iter < loops; iter++)
        {
            SqliteConnection.ClearAllPools();
            using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = dataDir };
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var scan = ProjectScanner.ScanFolder(dataDir);
            manager.LoadFolder(dataDir);
            var handles = manager.ProjectIndex.GetHandles().ToList();
            string sig = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(dataDir, sig, scan, "2022.3.20f1", handles, preserveSemanticRelations: false, markIndexingCompleted: true));

            projectIndex.Clear();
            Assert.True(cache.LoadIndexCacheIntoProjectIndex(dataDir, sig, projectIndex, out _));
            var searchResult = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "bench_f00", MaxResults = 250 },
                projectIndex,
                assetsManager: null,
                sqliteCache: cache,
                folderPath: dataDir,
                signature: sig);
            Assert.True(searchResult.Hits.Count > 0);
        }

        var arena = PopulateSyntheticArena(arenaCount, bundleCount: traceMode ? 60 : 8);
        var indices = Enumerable.Range(0, arena.Count).ToArray();
        var filtered = AssetListQuery.FilterArena(arena, indices.AsSpan(), null, new HashSet<ClassIDType> { ClassIDType.Texture2D, ClassIDType.Mesh }, "hero", CancellationToken.None);
        Assert.NotEmpty(filtered);
        AssetListQuery.SortArenaInPlace(arena, filtered, filtered.Length, "Name", descending: false);
        Assert.True(filtered.Length > 0);

        projectIndex.Clear();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void TraceWorkload_DecompressionTextureDecodeExportRepack()
    {
        bool traceMode = IsEnvEnabled("ASSETSTUDIO_TRACE_WORKLOAD");
        using var workDir = new TempWorkDir("trace-decomp-tex");
        int bundlePayloadBytes = traceMode ? 16 * 1024 * 1024 : 1024 * 1024;
        int textureDim = traceMode ? 1024 : 256;
        int loops = traceMode ? 3 : 1;

        string lz4Path = Path.Combine(workDir.Root, "trace_lz4.bundle");
        string repackOut = Path.Combine(workDir.Root, "trace_repacked.bundle");
        var expectedSha = WriteSyntheticMultiBlockUnityFs(lz4Path, bundlePayloadBytes, blockSize: 128 * 1024, UnityFsCompressionMode.Lz4, "CAB-trace");

        for (int iter = 0; iter < loops; iter++)
        {
            using (var fr = new FileReader(lz4Path))
            using (var bundle = new BundleFile(fr, null, allowParallelDecompression: true, lazyBlockDecompression: false))
            {
                Assert.Single(bundle.fileList);
                Assert.Equal(expectedSha, ComputeSha256Hex(bundle.fileList[0].stream));
            }

            RunNativeTextureDecodeSuite(textureDim, warmup: 0, iterations: 1, throughputs: null, out bool decodeOk, out string decodeDetails);
            Assert.True(decodeOk, decodeDetails);
        }

        string exportSrc = Path.Combine(workDir.Root, "export_src");
        string exportOut = Path.Combine(workDir.Root, "export_out");
        Directory.CreateDirectory(exportSrc);
        int expectedExports = CreateSyntheticTextAssetDataset(exportSrc, fileCount: traceMode ? 4 : 2, assetsPerFile: traceMode ? 40 : 10, payloadBytes: 256);
        var (exitCode, stderr) = RunCliExport(exportSrc, exportOut, Path.Combine(workDir.Root, "report.json"));
        Assert.True(exitCode == CliRunner.ExitSuccess, stderr);
        Assert.Equal(expectedExports, Directory.GetFiles(exportOut, "*", SearchOption.AllDirectories).Length);

        string tracePayloadPath = Path.Combine(workDir.Root, "trace_node_payload.bin");
        string traceNodeName = ExtractBundleNodeToFile(lz4Path, 0, tracePayloadPath);
        var repack = UnityFsBundleRepacker.RepackBundleStreaming(
            lz4Path,
            repackOut,
            [UnityFsStreamEntryMutation.FromFile(traceNodeName, tracePayloadPath)],
            UnityFsCompressionMode.Lz4,
            UnityFsBundleRepacker.DefaultChunkSize,
            overwriteOutput: true);
        Assert.Equal(expectedSha, VerifyRepackedBundleNodeSha(repackOut, "CAB-trace"));
        Assert.True(repack.UsedStreamingPipeline);
    }

    [Fact]
    public void TraceWorkload_Scene3DShadersGpuRender()
    {
        bool traceMode = IsEnvEnabled("ASSETSTUDIO_TRACE_WORKLOAD");
        int frameCount = traceMode ? 45 : 3;
        int width = traceMode ? 640 : 256;
        int height = traceMode ? 360 : 256;
        int objects = traceMode ? 480 : 120;
        int renderers = traceMode ? 160 : 40;
        int subdivisions = traceMode ? 16 : 10;

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File(Fixture70000Lz4));
        var (shaders, matByShader) = ExtractShadersAndMaterials(manager);
        var shaderCache = new ShaderPreviewSceneCache();
        try
        {
            var (prepared, _, _, _) = PrepareAndTranspileShaders(shaders, matByShader, manager, shaderCache);
            Assert.True(prepared > 0);
        }
        finally
        {
            shaderCache.Clear();
        }

        using var sceneMgr = new AssetsManager { LazyLoading = true };
        var (_, roots) = BuildSyntheticScene3D(sceneMgr, "trace-scene.assets", objects, renderers, uniqueMeshCount: 8, meshSubdivisions: subdivisions);
        var snapshot = Scene3DSceneBuilder.BuildFromRootGameObjects(roots, "TraceScene");
        var probe = ProbePrimaryGpuBackend();
        using var session = CreateScene3DSession(probe.Kind, snapshot, sceneTextures: null, width, height);
        for (int i = 0; i < frameCount; i++)
        {
            int pixelBytes = session.RenderFrame(i * 0.08f, measureGpuTime: false, requireReadback: true, useSharedPresent: false, out _);
            Assert.Equal(width * height * 4, pixelBytes);
        }
    }

    [Fact]
    public async Task TraceWorkload_SessionCloseRetentionSnapshot()
    {
        bool traceMode = IsEnvEnabled("ASSETSTUDIO_TRACE_WORKLOAD");
        using var workDir = new TempWorkDir("trace-retention");
        var config = BaselineRunConfig.FromEnvironment() with
        {
            IsFull = traceMode,
            Scale = traceMode ? "full" : "compact",
            Warmup = 0,
            Iterations = 1
        };

        var retention = await MeasureSessionCloseTeardownRetentionAsync(workDir.Root, config);
        _output.WriteLine(
            $"Retention snapshot: alive={retention.WeakReferencesAliveAfterGc}/{retention.WeakReferencesTracked}, survivors=[{string.Join(", ", retention.SurvivingTargetNames)}], ws={PerformanceBaselineTelemetry.FormatBytes(retention.WorkingSetBeforeBytes)}->{PerformanceBaselineTelemetry.FormatBytes(retention.WorkingSetAfterBytes)}");
        Assert.True(retention.IntegrityPassed, retention.Notes);
    }

    private static async Task MeasureStartupProbesAsync(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        string cliDllPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.CLI.dll");
        Assert.True(File.Exists(cliDllPath), $"AssetStudio.CLI.dll not found at {cliDllPath}");

        var cliColdWall = new List<double>(1);
        var cliColdCpu = new List<double>(1);
        long cliColdPeakWs = 0;
        long cliColdPrivate = 0;
        string cliColdOutput = string.Empty;

        var coldBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
        var coldHostBefore = HostCpuSampler.CaptureRaw();
        var coldRun = RunChildDotnetProcess(cliDllPath, "--version", timeoutMs: 15_000);
        var coldHostAfter = HostCpuSampler.CaptureRaw();
        var coldAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
        bool cliColdOk = !coldRun.TimedOut && coldRun.ExitCode == 0 && coldRun.Stdout.Contains("AssetStudio.CLI", StringComparison.OrdinalIgnoreCase);
        if (cliColdOk)
        {
            cliColdWall.Add(coldRun.WallMs);
            cliColdCpu.Add(coldRun.CpuMs);
        }
        cliColdPeakWs = coldRun.PeakWorkingSetBytes;
        cliColdPrivate = coldRun.PrivateBytes;
        cliColdOutput = coldRun.Stdout.Trim();

        report.Scenarios.Add(BuildScenarioFromSamples(
            scenarioId: "startup_cli_process_cold",
            category: "Startup",
            displayName: "CLI child process startup (cold)",
            dataset: "AssetStudio.CLI.dll --version",
            parameters: "first invocation",
            executionMode: "Subprocess",
            cacheState: "Cold",
            backendName: "CLI",
            warmup: 0,
            wallSamplesMs: cliColdWall,
            cpuSamplesMs: cliColdCpu,
            allocSamplesBytes: Array.Empty<long>(),
            before: coldBefore,
            after: coldAfter,
            hostBefore: coldHostBefore,
            hostAfter: coldHostAfter,
            integrityPassed: cliColdOk,
            integrityDetails: cliColdOk ? $"exit=0, out='{cliColdOutput}'" : $"timedOut={coldRun.TimedOut}, exit={coldRun.ExitCode}, err='{coldRun.Stderr}'",
            extraMetrics: new Dictionary<string, object?>
            {
                ["metricsScope"] = "wallAndCpu=child_process; memoryBeforeAfter/gc/io=parent_process",
                ["childPeakWorkingSetBytes"] = cliColdPeakWs,
                ["childPrivateBytes"] = cliColdPrivate,
                ["childCpuMs"] = coldRun.CpuMs,
                ["parentWorkingSetAfterBytes"] = coldAfter.NativeMemory.WorkingSetBytes
            },
            notes: "Wall/CPU/PeakWS/PrivateBytes belong to the child CLI process; MemoryBefore/After, GC, lock, context switch, and I/O deltas belong to the parent test host."));

        // Dedicated warmup invocation before warm snapshots and measured launches.
        _ = RunChildDotnetProcess(cliDllPath, "--version", timeoutMs: 15_000);

        var cliWarmWall = new List<double>(config.Iterations);
        var cliWarmCpu = new List<double>(config.Iterations);
        long cliWarmMaxPeakWs = 0;
        long cliWarmLastPrivate = 0;
        bool cliWarmOk = true;
        string cliWarmErr = string.Empty;
        var warmBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
        var warmHostBefore = HostCpuSampler.CaptureRaw();

        for (int i = 0; i < config.Iterations; i++)
        {
            var r = RunChildDotnetProcess(cliDllPath, "--version", timeoutMs: 15_000);
            cliWarmMaxPeakWs = Math.Max(cliWarmMaxPeakWs, r.PeakWorkingSetBytes);
            cliWarmLastPrivate = r.PrivateBytes;
            bool iterOk = !r.TimedOut && r.ExitCode == 0 && r.Stdout.Contains("AssetStudio.CLI", StringComparison.OrdinalIgnoreCase);
            if (iterOk)
            {
                cliWarmWall.Add(r.WallMs);
                cliWarmCpu.Add(r.CpuMs);
            }
            else
            {
                cliWarmOk = false;
                cliWarmErr = $"iter={i}, timedOut={r.TimedOut}, exit={r.ExitCode}, err={r.Stderr}";
            }
        }

        var warmHostAfter = HostCpuSampler.CaptureRaw();
        var warmAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
        report.Scenarios.Add(BuildScenarioFromSamples(
            scenarioId: "startup_cli_process_warm",
            category: "Startup",
            displayName: "CLI child process startup (warm)",
            dataset: "AssetStudio.CLI.dll --version",
            parameters: $"1 dedicated warmup + {config.Iterations} sequential launches",
            executionMode: "Subprocess",
            cacheState: "Warm",
            backendName: "CLI",
            warmup: 1,
            wallSamplesMs: cliWarmWall,
            cpuSamplesMs: cliWarmCpu,
            allocSamplesBytes: Array.Empty<long>(),
            before: warmBefore,
            after: warmAfter,
            hostBefore: warmHostBefore,
            hostAfter: warmHostAfter,
            integrityPassed: cliWarmOk,
            integrityDetails: cliWarmOk ? $"all {config.Iterations} exits returned 0" : cliWarmErr,
            extraMetrics: new Dictionary<string, object?>
            {
                ["metricsScope"] = "wallAndCpu=child_process; memoryBeforeAfter/gc/io=parent_process",
                ["childPeakWorkingSetBytes"] = cliWarmMaxPeakWs,
                ["childPrivateBytes"] = cliWarmLastPrivate,
                ["parentWorkingSetAfterBytes"] = warmAfter.NativeMemory.WorkingSetBytes
            },
            notes: "Wall/CPU/PeakWS/PrivateBytes belong to the child CLI process; MemoryBefore/After, GC, lock, context switch, and I/O deltas belong to the parent test host."));

        var compScenario = MeasureScenario(
            scenarioId: "startup_composition_root",
            category: "Startup",
            displayName: "Composition root + MainWindowViewModel cold boot",
            dataset: "In-process DI graph",
            parameters: "isolated temp stores",
            executionMode: "InProcess",
            cacheState: "Cold",
            backendName: "Headless",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: round =>
            {
                string roundRoot = Path.Combine(workRoot, $"comp_boot_{round}");
                Directory.CreateDirectory(roundRoot);
                ApplicationCompositionRoot? root = null;
                ProjectSessionScope? session = null;
                WorkspaceScope? workspace = null;
                RenderDeviceScope? renderScope = null;
                MainWindowViewModel? vm = null;
                try
                {
                    root = CreateIsolatedCompositionRoot(roundRoot);
                    session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
                    {
                        ProjectKey = $"boot-{round}",
                        ProjectRootPath = roundRoot,
                        IndexCacheDirectory = Path.Combine(roundRoot, "idx")
                    });
                    workspace = root.CreateWorkspaceScope(projectSession: session);
                    renderScope = root.CreateRenderDeviceScope($"boot-render-{round}");
                    vm = root.CreateMainWindowViewModel(workspace, session);
                    int providers = root.PreviewProviderRegistry.Count;
                    return (providers > 0, $"providers={providers}", new Dictionary<string, object?> { ["providerCount"] = providers });
                }
                finally
                {
                    vm?.Dispose();
                    renderScope?.Dispose();
                    workspace?.Dispose();
                    session?.Dispose();
                    root?.Dispose();
                    SqliteConnection.ClearAllPools();
                    TryDeleteDirectory(roundRoot);
                }
            });
        report.Scenarios.Add(compScenario);

        MeasureGuiProcessStartupProbe(report, config);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static void MeasureGuiProcessStartupProbe(ComprehensivePerformanceBaselineReport report, BaselineRunConfig config)
    {
        string guiDllPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.Avalonia.dll");
        bool canRunGui = config.IncludeGuiProcess
            && OperatingSystem.IsWindows()
            && Environment.UserInteractive
            && File.Exists(guiDllPath);

        if (!canRunGui)
        {
            string reason = !config.IncludeGuiProcess
                ? "Disabled by configuration."
                : !OperatingSystem.IsWindows()
                    ? "Windows Win32 window probe unavailable on this OS."
                    : !Environment.UserInteractive
                        ? "No interactive desktop session available."
                        : $"Missing {guiDllPath}.";

            var unavailable = StatisticalSummary.Compute(Array.Empty<double>(), "ms", MeasurementSource.Unavailable);
            var snap = PerformanceBaselineTelemetry.CaptureSnapshot();
            report.Scenarios.Add(new ScenarioBaselineRecord
            {
                ScenarioId = "startup_gui_process_window",
                Category = "Startup",
                DisplayName = "GUI process first visible window",
                Dataset = "AssetStudio.Avalonia.dll",
                ExecutionMode = "Subprocess",
                CacheState = "Cold",
                BackendName = "Avalonia",
                WallTimeMs = unavailable,
                MemoryBefore = snap,
                MemoryAfter = snap,
                IntegrityPassed = true,
                IntegrityDetails = $"Unavailable: {reason}",
                Notes = reason,
                ExtraMetrics = new Dictionary<string, object?> { ["source"] = nameof(MeasurementSource.Unavailable) }
            });
            report.Scenarios.Add(new ScenarioBaselineRecord
            {
                ScenarioId = "startup_gui_first_interaction",
                Category = "Startup",
                DisplayName = "GUI first interaction roundtrip (WM_NULL)",
                Dataset = "AssetStudio.Avalonia.dll",
                ExecutionMode = "Subprocess",
                CacheState = "Cold",
                BackendName = "Avalonia",
                WallTimeMs = unavailable,
                MemoryBefore = snap,
                MemoryAfter = snap,
                IntegrityPassed = true,
                IntegrityDetails = $"Unavailable: {reason}",
                Notes = reason,
                ExtraMetrics = new Dictionary<string, object?> { ["source"] = nameof(MeasurementSource.Unavailable) }
            });
            return;
        }

        var windowBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
        var windowHostBefore = HostCpuSampler.CaptureRaw();
        RuntimeGcAndCpuSnapshot windowAfter = windowBefore;
        RawHostCpuSample windowHostAfter = windowHostBefore;
        RuntimeGcAndCpuSnapshot interactBefore = windowBefore;
        RawHostCpuSample interactHostBefore = windowHostBefore;
        RuntimeGcAndCpuSnapshot interactAfter = windowBefore;
        RawHostCpuSample interactHostAfter = windowHostBefore;

        var windowSamples = new List<double>(1);
        var windowCpuSamples = new List<double>(1);
        var interactSamples = new List<double>(1);
        var interactCpuSamples = new List<double>(1);
        long childWindowWs = 0;
        long childWindowPeakWs = 0;
        long childWindowPrivate = 0;
        int childWindowHandles = 0;
        long childPingWs = 0;
        long childPingPeakWs = 0;
        long childPingPrivate = 0;
        int childPingHandles = 0;
        bool windowOk = false;
        bool interactOk = false;
        string windowDetail = string.Empty;
        string interactDetail = string.Empty;

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{guiDllPath}\"",
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = false
        };

        var swWindow = Stopwatch.StartNew();
        using (var proc = Process.Start(psi))
        {
            if (proc == null)
            {
                windowDetail = "Process.Start returned null.";
                interactDetail = windowDetail;
                windowHostAfter = HostCpuSampler.CaptureRaw();
                windowAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
                interactBefore = windowAfter;
                interactHostBefore = windowHostAfter;
                interactAfter = windowAfter;
                interactHostAfter = windowHostAfter;
            }
            else
            {
                try
                {
                    nint visibleHwnd = 0;
                    while (swWindow.ElapsedMilliseconds < 20_000)
                    {
                        if (proc.HasExited)
                        {
                            windowDetail = $"Process exited early with code {proc.ExitCode}.";
                            break;
                        }

                        proc.Refresh();
                        nint hwnd = proc.MainWindowHandle;
                        if (hwnd != 0 && Win32GuiProbe.IsWindowVisible(hwnd))
                        {
                            visibleHwnd = hwnd;
                            break;
                        }

                        Thread.Sleep(25);
                    }

                    swWindow.Stop();
                    double cpuAtWindowMs = 0.0;
                    windowHostAfter = HostCpuSampler.CaptureRaw();
                    windowAfter = PerformanceBaselineTelemetry.CaptureSnapshot();

                    if (visibleHwnd != 0)
                    {
                        windowOk = true;
                        windowSamples.Add(swWindow.Elapsed.TotalMilliseconds);
                        windowDetail = $"hwnd=0x{visibleHwnd:X}";

                        if (!proc.HasExited)
                        {
                            proc.Refresh();
                            childWindowWs = proc.WorkingSet64;
                            childWindowPeakWs = proc.PeakWorkingSet64;
                            childWindowPrivate = proc.PrivateMemorySize64;
                            childWindowHandles = proc.HandleCount;
                            cpuAtWindowMs = proc.TotalProcessorTime.TotalMilliseconds;
                            windowCpuSamples.Add(cpuAtWindowMs);
                        }

                        interactBefore = windowAfter;
                        interactHostBefore = windowHostAfter;

                        var swInteract = Stopwatch.StartNew();
                        bool idle = false;
                        try
                        {
                            idle = proc.WaitForInputIdle(5000);
                        }
                        catch (InvalidOperationException)
                        {
                        }

                        bool wmNullOk = Win32GuiProbe.TryPingWindow(visibleHwnd, 5000);
                        swInteract.Stop();
                        interactHostAfter = HostCpuSampler.CaptureRaw();
                        interactAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
                        interactOk = wmNullOk;
                        if (wmNullOk)
                        {
                            interactSamples.Add(swInteract.Elapsed.TotalMilliseconds);
                        }
                        interactDetail = $"waitForInputIdle={idle}, wmNullOk={wmNullOk}";

                        if (!proc.HasExited)
                        {
                            proc.Refresh();
                            childPingWs = proc.WorkingSet64;
                            childPingPeakWs = proc.PeakWorkingSet64;
                            childPingPrivate = proc.PrivateMemorySize64;
                            childPingHandles = proc.HandleCount;
                            if (wmNullOk)
                            {
                                interactCpuSamples.Add(Math.Max(0.0, proc.TotalProcessorTime.TotalMilliseconds - cpuAtWindowMs));
                            }
                        }
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(windowDetail))
                        {
                            windowDetail = "Timed out waiting for visible MainWindowHandle.";
                        }
                        interactDetail = windowDetail;
                        interactBefore = windowAfter;
                        interactHostBefore = windowHostAfter;
                        interactAfter = windowAfter;
                        interactHostAfter = windowHostAfter;
                    }
                }
                finally
                {
                    TryCloseProcessCleanly(proc);
                }
            }
        }

        var windowExtra = new Dictionary<string, object?>
        {
            ["metricsScope"] = "wallAndCpu=child_process; memoryBeforeAfter/gc/io=parent_process",
            ["childWorkingSetBytes"] = childWindowWs,
            ["childPeakWorkingSetBytes"] = childWindowPeakWs,
            ["childPrivateBytes"] = childWindowPrivate,
            ["childHandles"] = childWindowHandles,
            ["parentWorkingSetAfterBytes"] = windowAfter.NativeMemory.WorkingSetBytes
        };

        var interactExtra = new Dictionary<string, object?>
        {
            ["metricsScope"] = "wallAndCpu=child_process_delta; memoryBeforeAfter/gc/io=parent_process",
            ["childWorkingSetBytes"] = childPingWs,
            ["childPeakWorkingSetBytes"] = childPingPeakWs,
            ["childPrivateBytes"] = childPingPrivate,
            ["childHandles"] = childPingHandles,
            ["parentWorkingSetAfterBytes"] = interactAfter.NativeMemory.WorkingSetBytes
        };

        report.Scenarios.Add(BuildScenarioFromSamples(
            scenarioId: "startup_gui_process_window",
            category: "Startup",
            displayName: "GUI process first visible window",
            dataset: "AssetStudio.Avalonia.dll",
            parameters: "Win32 IsWindowVisible poll",
            executionMode: "Subprocess",
            cacheState: "Cold",
            backendName: "Avalonia",
            warmup: 0,
            wallSamplesMs: windowSamples,
            cpuSamplesMs: windowCpuSamples,
            allocSamplesBytes: Array.Empty<long>(),
            before: windowBefore,
            after: windowAfter,
            hostBefore: windowHostBefore,
            hostAfter: windowHostAfter,
            integrityPassed: windowOk,
            integrityDetails: windowDetail,
            extraMetrics: windowExtra,
            notes: "Wall/CPU and child* metrics belong to the child GUI process; failed probes are excluded from StatisticalSummary. MemoryBefore/After/GC/IO belong to the parent test host."));

        report.Scenarios.Add(BuildScenarioFromSamples(
            scenarioId: "startup_gui_first_interaction",
            category: "Startup",
            displayName: "GUI first interaction roundtrip (WM_NULL)",
            dataset: "AssetStudio.Avalonia.dll",
            parameters: "WaitForInputIdle + SendMessageTimeout(WM_NULL)",
            executionMode: "Subprocess",
            cacheState: "Cold",
            backendName: "Avalonia",
            warmup: 0,
            wallSamplesMs: interactSamples,
            cpuSamplesMs: interactCpuSamples,
            allocSamplesBytes: Array.Empty<long>(),
            before: interactBefore,
            after: interactAfter,
            hostBefore: interactHostBefore,
            hostAfter: interactHostAfter,
            integrityPassed: interactOk,
            integrityDetails: interactDetail,
            extraMetrics: interactExtra,
            notes: "Wall/CPU delta and child* metrics belong to the child GUI process after first visible window; failed probes are excluded from StatisticalSummary. MemoryBefore/After/GC/IO belong to the parent test host."));
    }

    private static void MeasureDiscoveryAndHeaderLoading(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        report.Scenarios.Add(MeasureScenario(
            scenarioId: "file_discovery_real_fixtures",
            category: "DiscoveryAndHeaders",
            displayName: "File discovery on real Unity fixtures",
            dataset: "Fixtures/Unity",
            parameters: "ScanFolder (read-only)",
            executionMode: "Integration",
            cacheState: "Cold",
            backendName: "Filesystem",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: _ =>
            {
                var scan = ProjectScanner.ScanFolder(UnityFixtureCorpus.Root);
                int count = scan.Files.Count;
                return (count > 10, $"files={count}", new Dictionary<string, object?> { ["discoveredFiles"] = count });
            }));

        int scaledFiles = config.IsFull ? 2000 : 200;
        string discoveryTemplateDir = Path.Combine(workRoot, "discovery_scaled_template");
        CreateSyntheticDiscoveryTree(discoveryTemplateDir, scaledFiles);
        try
        {
            var discWall = new List<double>(config.Iterations);
            var discCpu = new List<double>(config.Iterations);
            var discAlloc = new List<long>(config.Iterations);
            bool discOk = true;
            string discDetails = string.Empty;
            int lastCount = 0;
            RuntimeGcAndCpuSnapshot discBefore = PerformanceBaselineTelemetry.EmptySnapshot;
            RawHostCpuSample discHostBefore = default!;

            using var proc = Process.GetCurrentProcess();
            for (int round = 0; round < config.Warmup + config.Iterations; round++)
            {
                string roundDir = Path.Combine(workRoot, $"discovery_scaled_round_{round}");
                CopyDirectoryRecursive(discoveryTemplateDir, roundDir);
                try
                {
                    if (round == config.Warmup)
                    {
                        discBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
                        discHostBefore = HostCpuSampler.CaptureRaw();
                    }

                    proc.Refresh();
                    double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
                    long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
                    var sw = Stopwatch.StartNew();
                    var scan = ProjectScanner.ScanFolder(roundDir);
                    ImportHelper.MergeSplitAssets(roundDir, allDirectories: true);
                    sw.Stop();
                    long alloc1 = GC.GetTotalAllocatedBytes(precise: true);
                    proc.Refresh();
                    double cpu1 = proc.TotalProcessorTime.TotalMilliseconds;

                    lastCount = scan.Files.Count;
                    if (lastCount < scaledFiles - 10)
                    {
                        discOk = false;
                    }
                    discDetails = $"files={lastCount}";

                    if (round >= config.Warmup)
                    {
                        discWall.Add(sw.Elapsed.TotalMilliseconds);
                        discCpu.Add(Math.Max(0.0, cpu1 - cpu0));
                        discAlloc.Add(Math.Max(0L, alloc1 - alloc0));
                    }
                }
                finally
                {
                    TryDeleteDirectory(roundDir);
                }
            }

            var discHostAfter = HostCpuSampler.CaptureRaw();
            var discAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
            report.Scenarios.Add(BuildScenarioFromSamples(
                scenarioId: "file_discovery_scaled",
                category: "DiscoveryAndHeaders",
                displayName: "File discovery on nested synthetic tree",
                dataset: $"{scaledFiles} nested files (incl. split pairs)",
                parameters: "ScanFolder + MergeSplitAssets (fresh copy per round outside timer)",
                executionMode: "Synthetic",
                cacheState: "Cold",
                backendName: "Filesystem",
                warmup: config.Warmup,
                wallSamplesMs: discWall,
                cpuSamplesMs: discCpu,
                allocSamplesBytes: discAlloc,
                before: discBefore,
                after: discAfter,
                hostBefore: discHostBefore,
                hostAfter: discHostAfter,
                integrityPassed: discOk,
                integrityDetails: discDetails,
                extraMetrics: new Dictionary<string, object?> { ["discoveredFiles"] = lastCount }));
        }
        finally
        {
            TryDeleteDirectory(discoveryTemplateDir);
        }

        string tuanjieProtected = Path.Combine(
            SyntheticSerializedFile.LocateRepositoryRoot(),
            "AssetStudio.Tests", "Fixtures", "Tuanjie", "2022.3.62t19", "protected", "fixture");
        var probePaths = new List<string>
        {
            UnityFixtureCorpus.File(Fixture60005Lz4),
            UnityFixtureCorpus.File(Fixture60005Lzma),
            UnityFixtureCorpus.File(Fixture20223PlayerAssets),
            UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets.resS")
        };
        if (File.Exists(tuanjieProtected))
        {
            probePaths.Add(tuanjieProtected);
        }

        string synthHeaderDir = Path.Combine(workRoot, "format_headers");
        Directory.CreateDirectory(synthHeaderDir);
        var synthHeaderFiles = new List<string>();
        var miniSerialized = SyntheticSerializedFile.BuildTextAssets([(1L, "probe", "payload")], out _);
        for (int i = 0; i < (config.IsFull ? 64 : 16); i++)
        {
            string p = Path.Combine(synthHeaderDir, $"hdr_{i:D3}.assets");
            File.WriteAllBytes(p, miniSerialized);
            synthHeaderFiles.Add(p);
        }

        try
        {
            report.Scenarios.Add(MeasureScenario(
                scenarioId: "format_identification",
                category: "DiscoveryAndHeaders",
                displayName: "Format identification across real and synthetic headers",
                dataset: $"{probePaths.Count} real + {synthHeaderFiles.Count} synthetic",
                parameters: "FileReader format sniff",
                executionMode: "Integration",
                cacheState: "Cold",
                backendName: "FileReader",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    int identified = 0;
                    var seenTypes = new HashSet<FileType>();
                    foreach (var p in probePaths)
                    {
                        using var fr = new FileReader(p);
                        seenTypes.Add(fr.FileType);
                        identified++;
                    }
                    foreach (var p in synthHeaderFiles)
                    {
                        using var fr = new FileReader(p);
                        if (fr.FileType == FileType.AssetsFile)
                        {
                            identified++;
                        }
                    }
                    bool ok = identified == probePaths.Count + synthHeaderFiles.Count && seenTypes.Contains(FileType.BundleFile);
                    return (ok, $"identified={identified}, distinctTypes={seenTypes.Count}", new Dictionary<string, object?> { ["identifiedCount"] = identified });
                }));
        }
        finally
        {
            TryDeleteDirectory(synthHeaderDir);
        }

        int largeObjCount = config.IsFull ? 50_000 : 5_000;
        string largeSfPath = Path.Combine(workRoot, "large_header_v22.assets");
        var largeAssets = new (long PathId, string Name, string Script)[largeObjCount];
        for (int i = 0; i < largeObjCount; i++)
        {
            largeAssets[i] = (i + 1L, $"Obj_{i:D5}", "x");
        }
        File.WriteAllBytes(largeSfPath, SyntheticSerializedFile.BuildTextAssets(largeAssets, out _));
        var sharedTreeFixtures = new[]
        {
            UnityFixtureCorpus.File(Fixture60007Lz4),
            UnityFixtureCorpus.File(Fixture70000Lz4)
        };
        try
        {
            report.Scenarios.Add(MeasureScenario(
                scenarioId: "header_load_serialized_large",
                category: "DiscoveryAndHeaders",
                displayName: "SerializedFile header + object table load",
                dataset: $"{largeObjCount} objects (Format 22) + 6000.7/7000.0 SharedTypeTree",
                parameters: "Isolated header/table parse",
                executionMode: "Synthetic, Integration",
                cacheState: "Cold",
                backendName: "SerializedFile",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    int parsedObjects;
                    using (var fr = new FileReader(largeSfPath))
                    using (var am = new AssetsManager { LazyLoading = true, AutoLoadExternalDependencies = false, AutoLoadCatalogDependencies = false })
                    {
                        var sf = new SerializedFile(fr, am);
                        parsedObjects = sf.m_Objects.Count;
                    }

                    int sharedTreeAssets = 0;
                    foreach (var fixturePath in sharedTreeFixtures)
                    {
                        using var am = new AssetsManager { LazyLoading = true, AutoLoadExternalDependencies = false, AutoLoadCatalogDependencies = false };
                        am.LoadFiles(fixturePath);
                        sharedTreeAssets += am.assetsFileList.Sum(static f => f.m_Objects.Count);
                    }

                    bool ok = parsedObjects == largeObjCount && sharedTreeAssets > 0;
                    return (ok, $"largeObjs={parsedObjects}, sharedTreeObjs={sharedTreeAssets}", new Dictionary<string, object?>
                    {
                        ["largeObjectCount"] = parsedObjects,
                        ["sharedTreeObjectCount"] = sharedTreeAssets
                    });
                }));
        }
        finally
        {
            TryDeleteFile(largeSfPath);
        }
    }

    private static void MeasureIndexingAndWarmReopen(
        ComprehensivePerformanceBaselineReport report,
        string scaledProjectDir,
        string scaledCacheDir,
        BaselineRunConfig config)
    {
        var realFixtureFiles = new[]
        {
            UnityFixtureCorpus.File(Fixture60005Lz4),
            UnityFixtureCorpus.File(Fixture20223PlayerAssets),
            UnityFixtureCorpus.File(Fixture70000Lz4)
        };
        string realStageDir = Path.Combine(Path.GetDirectoryName(scaledProjectDir)!, "real_index_stage");
        string realCacheDir = Path.Combine(Path.GetDirectoryName(scaledProjectDir)!, "real_index_cache");
        Directory.CreateDirectory(realStageDir);
        Directory.CreateDirectory(realCacheDir);
        foreach (var src in realFixtureFiles)
        {
            string tag = src.Contains("6000.5", StringComparison.Ordinal) ? "u60005.bundle"
                : src.Contains("7000.0", StringComparison.Ordinal) ? "u70000.bundle"
                : "u20223_sharedassets0.assets";
            File.Copy(src, Path.Combine(realStageDir, tag), overwrite: true);
            string resS = src + ".resS";
            if (File.Exists(resS))
            {
                File.Copy(resS, Path.Combine(realStageDir, tag + ".resS"), overwrite: true);
            }
        }

        try
        {
            string realSignature = string.Empty;
            int realExpectedCount = 0;

            report.Scenarios.Add(MeasureScenario(
                scenarioId: "indexing_cold_real_fixtures",
                category: "IndexingAndCache",
                displayName: "Cold indexing on real Unity fixtures",
                dataset: "6000.5 lz4 + 2022.3 player-mono + 7000.0 lz4",
                parameters: "Scan + LoadFolder + SaveIndexCache",
                executionMode: "Integration",
                cacheState: "Cold",
                backendName: "SQLite+Mmap",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    SqliteConnection.ClearAllPools();
                    ClearDirectoryContents(realCacheDir);
                    using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = realStageDir };
                    using var cache = new SQLiteProjectIndexCache(realCacheDir);
                    var scan = ProjectScanner.ScanFolder(realStageDir);
                    manager.LoadFolder(realStageDir);
                    var handles = manager.ProjectIndex.GetHandles().ToList();
                    realSignature = cache.GetFolderSignature(scan);
                    bool saved = cache.SaveIndexCache(realStageDir, realSignature, scan, "6000.5", handles, preserveSemanticRelations: false, markIndexingCompleted: true);
                    realExpectedCount = handles.Count;
                    return (saved && handles.Count > 0, $"indexed={handles.Count}", new Dictionary<string, object?> { ["indexedAssets"] = handles.Count });
                }));

            report.Scenarios.Add(MeasureScenario(
                scenarioId: "project_reopen_warm_real_fixtures",
                category: "IndexingAndCache",
                displayName: "Warm reopen on real Unity fixtures",
                dataset: "6000.5 lz4 + 2022.3 player-mono + 7000.0 lz4",
                parameters: "ClearAllPools + Scan + LoadIndexCacheIntoProjectIndex",
                executionMode: "Integration",
                cacheState: "Warm",
                backendName: "SQLite+Mmap",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _round =>
                {
                    SqliteConnection.ClearAllPools();
                    var scan = ProjectScanner.ScanFolder(realStageDir);
                    using var cache = new SQLiteProjectIndexCache(realCacheDir);
                    var sig = cache.GetFolderSignature(scan);
                    var idx = new ProjectIndex();
                    bool loaded = cache.LoadIndexCacheIntoProjectIndex(realStageDir, sig, idx, out _);
                    int count = idx.Count;
                    idx.Clear();
                    return (loaded && count == realExpectedCount, $"reopened={count}/{realExpectedCount}", new Dictionary<string, object?> { ["reopenedAssets"] = count });
                }));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(realStageDir);
            TryDeleteDirectory(realCacheDir);
        }

        int fileCount = config.IsFull ? 25 : 4;
        int assetsPerFile = config.IsFull ? 2000 : 250;
        int expectedTotal = CreateSyntheticTextAssetDataset(scaledProjectDir, fileCount, assetsPerFile, payloadBytes: 256);

        string lastSig = string.Empty;
        long sqliteBytes = 0;
        long sidecarBytes = 0;

        var coldScaled = MeasureScenario(
            scenarioId: "indexing_cold_scaled",
            category: "IndexingAndCache",
            displayName: "Cold indexing on scaled synthetic project",
            dataset: $"{fileCount} files x {assetsPerFile} TextAssets = {expectedTotal}",
            parameters: "Scan + LoadFolder + SaveIndexCache",
            executionMode: "Synthetic",
            cacheState: "Cold",
            backendName: "SQLite+Mmap",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: _ =>
            {
                SqliteConnection.ClearAllPools();
                ClearDirectoryContents(scaledCacheDir);
                using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = scaledProjectDir };
                using var cache = new SQLiteProjectIndexCache(scaledCacheDir);
                var scan = ProjectScanner.ScanFolder(scaledProjectDir);
                manager.LoadFolder(scaledProjectDir);
                var handles = manager.ProjectIndex.GetHandles().ToList();
                lastSig = cache.GetFolderSignature(scan);
                bool saved = cache.SaveIndexCache(scaledProjectDir, lastSig, scan, "2022.3.20f1", handles, preserveSemanticRelations: false, markIndexingCompleted: true);
                var dbPath = cache.GetDbPath(scaledProjectDir);
                var idxPath = MmapProjectIndexSidecar.GetSidecarPath(dbPath);
                sqliteBytes = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
                sidecarBytes = File.Exists(idxPath) ? new FileInfo(idxPath).Length : 0;
                return (saved && handles.Count == expectedTotal, $"indexed={handles.Count}, db={sqliteBytes}, idx={sidecarBytes}", new Dictionary<string, object?>
                {
                    ["indexedAssets"] = handles.Count,
                    ["sqliteDbBytes"] = sqliteBytes,
                    ["sidecarIdxBytes"] = sidecarBytes
                });
            });
        report.Scenarios.Add(coldScaled);

        report.Scenarios.Add(MeasureScenario(
            scenarioId: "cache_open_mmap_sqlite",
            category: "IndexingAndCache",
            displayName: "Cache load only (SQLite + mmap .idx)",
            dataset: $"{expectedTotal} indexed assets",
            parameters: "LoadIndexCacheIntoProjectIndex only",
            executionMode: "Synthetic",
            cacheState: "Warm",
            backendName: "SQLite+Mmap",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: _round =>
            {
                SqliteConnection.ClearAllPools();
                using var cache = new SQLiteProjectIndexCache(scaledCacheDir);
                var idx = new ProjectIndex();
                bool loaded = cache.LoadIndexCacheIntoProjectIndex(scaledProjectDir, lastSig, idx, out _);
                int count = idx.Count;
                idx.Clear();
                return (loaded && count == expectedTotal, $"loaded={count}/{expectedTotal}", new Dictionary<string, object?>
                {
                    ["sqliteDbBytes"] = sqliteBytes,
                    ["sidecarIdxBytes"] = sidecarBytes
                });
            }));

        var warmScaled = MeasureScenario(
            scenarioId: "project_reopen_warm_scaled",
            category: "IndexingAndCache",
            displayName: "Warm reopen end-to-end on scaled project",
            dataset: $"{expectedTotal} indexed assets",
            parameters: "ClearAllPools + Scan + CacheLoad",
            executionMode: "Synthetic",
            cacheState: "Warm",
            backendName: "SQLite+Mmap",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: _round =>
            {
                SqliteConnection.ClearAllPools();
                var scan = ProjectScanner.ScanFolder(scaledProjectDir);
                using var cache = new SQLiteProjectIndexCache(scaledCacheDir);
                var sig = cache.GetFolderSignature(scan);
                var idx = new ProjectIndex();
                bool loaded = cache.LoadIndexCacheIntoProjectIndex(scaledProjectDir, sig, idx, out _);
                int count = idx.Count;
                idx.Clear();
                return (loaded && count == expectedTotal, $"reopened={count}/{expectedTotal}", new Dictionary<string, object?> { ["reopenedAssets"] = count });
            });
        warmScaled.ExtraMetrics["coldToWarmSpeedup"] = warmScaled.WallTimeMs.Median > 0.001
            ? Math.Round(coldScaled.WallTimeMs.Median / warmScaled.WallTimeMs.Median, 2)
            : 0.0;
        report.Scenarios.Add(warmScaled);

        string targetFile = Path.Combine(scaledProjectDir, "level0");
        byte[] originalLevel0 = File.ReadAllBytes(targetFile);
        try
        {
            int modifiedAssetCount = Math.Max(1, assetsPerFile - 10);
            var modifiedAssets = new (long PathId, string Name, string Script)[modifiedAssetCount];
            for (int assetIdx = 0; assetIdx < modifiedAssetCount; assetIdx++)
            {
                modifiedAssets[assetIdx] = (assetIdx + 100L, $"bench_mod_t{assetIdx:D4}", $"mod={assetIdx:D4};payload=" + new string('M', 120));
            }
            byte[] modifiedLevel0Bytes = SyntheticSerializedFile.BuildTextAssets(modifiedAssets, out _);

            report.Scenarios.Add(MeasureScenario(
                scenarioId: "incremental_single_file_invalidation",
                category: "IndexingAndCache",
                displayName: "Incremental single-file cache invalidation",
                dataset: $"{expectedTotal} indexed assets, modify & invalidate 1 file",
                parameters: "Modify level0 + new FolderSignature + InvalidateSourceFiles + reopen verify",
                executionMode: "Synthetic",
                cacheState: "Warm",
                backendName: "SQLite+Mmap",
                warmup: 0,
                iterations: 1,
                operation: _round =>
                {
                    using var cache = new SQLiteProjectIndexCache(scaledCacheDir);
                    string oldSig = lastSig;
                    File.WriteAllBytes(targetFile, modifiedLevel0Bytes);
                    var newScan = ProjectScanner.ScanFolder(scaledProjectDir);
                    string newSig = cache.GetFolderSignature(newScan);
                    var result = cache.InvalidateSourceFiles(scaledProjectDir, oldSig, [targetFile], newSig, newScan);

                    SqliteConnection.ClearAllPools();
                    var reopenedIdx = new ProjectIndex();
                    bool reopened = cache.LoadIndexCacheIntoProjectIndex(scaledProjectDir, newSig, reopenedIdx, out _);
                    int reopenedCount = reopenedIdx.Count;
                    reopenedIdx.Clear();

                    int expectedAfterInvalidation = expectedTotal - assetsPerFile;
                    bool sigChanged = !string.Equals(oldSig, newSig, StringComparison.Ordinal);
                    bool ok = sigChanged
                        && result.Success
                        && result.RemovedAssetCount == assetsPerFile
                        && reopened
                        && reopenedCount == expectedAfterInvalidation;
                    return (ok, $"sigChanged={sigChanged}, success={result.Success}, removed={result.RemovedAssetCount}/{assetsPerFile}, reopened={reopenedCount}/{expectedAfterInvalidation}", new Dictionary<string, object?>
                    {
                        ["signatureChanged"] = sigChanged,
                        ["removedAssetCount"] = result.RemovedAssetCount,
                        ["reopenedAssetCountAfterInvalidation"] = reopenedCount,
                        ["expectedAssetCountAfterInvalidation"] = expectedAfterInvalidation
                    });
                }));
        }
        finally
        {
            File.WriteAllBytes(targetFile, originalLevel0);
        }

        SqliteConnection.ClearAllPools();
        ClearDirectoryContents(scaledCacheDir);
        using (var rebuildMgr = new AssetsManager { LazyLoading = true, ProjectRoot = scaledProjectDir })
        using (var rebuildCache = new SQLiteProjectIndexCache(scaledCacheDir))
        {
            var scan = ProjectScanner.ScanFolder(scaledProjectDir);
            rebuildMgr.LoadFolder(scaledProjectDir);
            var sig = rebuildCache.GetFolderSignature(scan);
            rebuildCache.SaveIndexCache(scaledProjectDir, sig, scan, "2022.3.20f1", rebuildMgr.ProjectIndex.GetHandles().ToList(), preserveSemanticRelations: false, markIndexingCompleted: true);
        }
    }

    private static void MeasureHierarchyAndSemanticReferences(
        ComprehensivePerformanceBaselineReport report,
        string workRoot,
        BaselineRunConfig config)
    {
        int totalGo = config.IsFull ? 50_000 : 3_000;
        int rendererCount = config.IsFull ? 12_000 : 800;
        string hierProjDir = Path.Combine(workRoot, "hier_proj");
        string hierCacheDir = Path.Combine(workRoot, "hier_cache");
        Directory.CreateDirectory(hierProjDir);
        Directory.CreateDirectory(hierCacheDir);
        File.WriteAllBytes(Path.Combine(hierProjDir, "level0"), new byte[64]);

        try
        {
            using (var manager = new AssetsManager { LazyLoading = true })
            using (var cache = new SQLiteProjectIndexCache(hierCacheDir))
            {
                var scan = ProjectScanner.ScanFolder(hierProjDir);
                var sig = cache.GetFolderSignature(scan);
                Assert.True(cache.SaveIndexCache(hierProjDir, sig, scan, "6000.5.0f1", new List<AssetHandle>(), preserveSemanticRelations: false));

                var (_, roots) = BuildSyntheticScene3D(manager, "CAB-hier", totalGo, rendererCount, uniqueMeshCount: 64, meshSubdivisions: 2);
                const string sceneKey = "path:Assets/Scenes/HierarchyBench.unity";
                IReadOnlyList<GameObjectNode>? lastNodes = null;
                int lastRawBytes = 0;
                int lastBlobBytes = 0;

                report.Scenarios.Add(MeasureScenario(
                    scenarioId: "hierarchy_build_cold",
                    category: "HierarchyAndGraph",
                    displayName: "Scene hierarchy cold build + LZ4 SQLite persist",
                    dataset: $"{totalGo} GameObjects / {rendererCount} renderers",
                    parameters: "SceneHierarchyBuilderService + SaveCachedSceneHierarchy",
                    executionMode: "Synthetic",
                    cacheState: "Cold",
                    backendName: "CPU+SQLite",
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    operation: _ =>
                    {
                        var nodes = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(roots, null, out int goCount, out int rCount);
                        var blob = SQLiteProjectIndexCache.SerializeSceneHierarchyBlob(nodes, goCount, rCount, 0, out int rawBytes);
                        bool saved = cache.SaveCachedSceneHierarchy(hierProjDir, sig, sceneKey, "CAB-hier", nodes, goCount, rCount, 0);
                        lastNodes = nodes;
                        lastRawBytes = rawBytes;
                        lastBlobBytes = blob.Length;
                        bool ok = saved && goCount == totalGo && rCount == rendererCount;
                        return (ok, $"go={goCount}, renderers={rCount}, lz4={blob.Length}/{rawBytes}", new Dictionary<string, object?>
                        {
                            ["rawBlobBytes"] = lastRawBytes,
                            ["lz4BlobBytes"] = lastBlobBytes
                        });
                    }));

                report.Scenarios.Add(MeasureScenario(
                    scenarioId: "hierarchy_build_warm_cache",
                    category: "HierarchyAndGraph",
                    displayName: "Scene hierarchy warm load from LZ4 SQLite cache",
                    dataset: $"{totalGo} GameObjects / {rendererCount} renderers",
                    parameters: "TryLoadCachedSceneHierarchy",
                    executionMode: "Synthetic",
                    cacheState: "Warm",
                    backendName: "SQLite+LZ4",
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    operation: _ =>
                    {
                        bool hit = cache.TryLoadCachedSceneHierarchy(hierProjDir, sig, sceneKey, out var cached);
                        bool ok = hit && cached != null && cached.TotalGameObjects == totalGo && cached.RendererCount == rendererCount;
                        return (ok, ok ? $"go={cached!.TotalGameObjects}" : "cache miss", new Dictionary<string, object?>
                        {
                            ["lz4BlobBytes"] = lastBlobBytes,
                            ["nodeCount"] = lastNodes?.Count ?? 0
                        });
                    }));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(hierProjDir);
            TryDeleteDirectory(hierCacheDir);
        }

        int nodeCount = config.IsFull ? 1500 : 200;
        int targetEdges = config.IsFull ? 6000 : 600;
        string refProjDir = Path.Combine(workRoot, "ref_proj");
        string refCacheDir = Path.Combine(workRoot, "ref_cache");
        Directory.CreateDirectory(refProjDir);
        Directory.CreateDirectory(refCacheDir);
        string refSource = Path.Combine(refProjDir, "dag.assets");
        File.WriteAllBytes(refSource, new byte[64]);

        try
        {
            report.Scenarios.Add(MeasureScenario(
                scenarioId: "references_semantic_commit_and_browser",
                category: "HierarchyAndGraph",
                displayName: "Semantic cache commit + ReferenceBrowser + DAG path search",
                dataset: $"{nodeCount} nodes / {targetEdges} edges",
                parameters: "SQLite AssetEdges + OpenReferenceBrowser + ExplainReferencePaths",
                executionMode: "Synthetic",
                cacheState: "Cold",
                backendName: "SQLite+Graph",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    SqliteConnection.ClearAllPools();
                    ClearDirectoryContents(refCacheDir);
                    using var cache = new SQLiteProjectIndexCache(refCacheDir);
                    var scan = ProjectScanner.ScanFolder(refProjDir);
                    var sig = cache.GetFolderSignature(scan);
                    var handles = Enumerable.Range(0, nodeCount).Select(i => new AssetHandle
                    {
                        UniqueID = $"dag.assets#{i}",
                        SerializedFileName = "dag.assets",
                        OriginalPath = refSource,
                        PathID = i + 1,
                        Type = i % 3 == 0 ? ClassIDType.GameObject : i % 3 == 1 ? ClassIDType.Material : ClassIDType.Texture2D,
                        Name = $"DagNode_{i:D4}",
                        ByteSize = 64
                    }).ToList();
                    Assert.True(cache.SaveIndexCache(refProjDir, sig, scan, "2022.3.20f1", handles, preserveSemanticRelations: false));

                    int insertedEdges = 0;
                    using (var conn = cache.CreateConnection(refProjDir))
                    using (var tx = conn.BeginTransaction())
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "INSERT OR IGNORE INTO AssetEdges (ProjectId,SourceAssetUniqueID,EdgeKind,TargetAssetUniqueID,TargetPathID,IsResolved) SELECT Id,$src,'PPtr',$dst,$dstId,1 FROM Projects LIMIT 1;";
                        var pSrc = cmd.Parameters.Add("$src", SqliteType.Text);
                        var pDst = cmd.Parameters.Add("$dst", SqliteType.Text);
                        var pDstId = cmd.Parameters.Add("$dstId", SqliteType.Integer);
                        cmd.Prepare();

                        int edgesPerNode = Math.Max(1, targetEdges / nodeCount);
                        for (int src = 0; src < nodeCount && insertedEdges < targetEdges; src++)
                        {
                            for (int e = 1; e <= edgesPerNode && insertedEdges < targetEdges; e++)
                            {
                                int dst = src + e;
                                if (dst >= nodeCount) break;
                                pSrc.Value = $"dag.assets#{src}";
                                pDst.Value = $"dag.assets#{dst}";
                                pDstId.Value = dst + 1L;
                                insertedEdges += cmd.ExecuteNonQuery();
                            }
                        }
                        tx.Commit();
                    }

                    int incomingTotal;
                    int filteredMatch;
                    using (var browser = cache.OpenReferenceBrowser(refProjDir, sig, $"dag.assets#{nodeCount - 1}"))
                    {
                        var page = browser.ReadPages();
                        incomingTotal = page.Incoming.TotalCount;
                        var filtered = browser.ReadPages(filter: "DagNode_");
                        filteredMatch = filtered.Incoming.MatchCount;
                    }

                    using var graphMgr = new AssetsManager { LazyLoading = true };
                    var graphSf = CreateSyntheticSerializedFile(graphMgr, "dag.assets");
                    int dagEdgesPerNode = Math.Max(1, targetEdges / nodeCount);
                    var shaderNodes = new Shader[nodeCount];
                    for (int i = 0; i < nodeCount; i++)
                    {
                        var sh = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
                        sh.assetsFile = graphSf;
                        sh.m_PathID = 5000 + i;
                        sh.type = ClassIDType.Shader;
                        sh.version = graphSf.version;
                        sh.m_Name = $"DagShader_{i:D4}";
                        graphSf.AddObject(sh);
                        shaderNodes[i] = sh;
                    }
                    int dagEdgesCreated = 0;
                    for (int src = 0; src < nodeCount; src++)
                    {
                        var deps = new List<PPtr<Shader>>(dagEdgesPerNode);
                        for (int e = 1; e <= dagEdgesPerNode && dagEdgesCreated < targetEdges; e++)
                        {
                            int dst = src + e;
                            if (dst >= nodeCount) break;
                            deps.Add(new PPtr<Shader>(0, shaderNodes[dst].m_PathID, graphSf));
                            dagEdgesCreated++;
                        }
                        shaderNodes[src].m_Dependencies = deps.ToArray();
                    }

                    var depGraph = AssetDependencyGraph.Build([graphSf]);
                    int targetHopIndex = Math.Min(nodeCount - 1, dagEdgesPerNode * 3);
                    var fromKey = depGraph.GetAssetKey(shaderNodes[0]);
                    var toKey = depGraph.GetAssetKey(shaderNodes[targetHopIndex]);
                    var paths = depGraph.ExplainReferencePaths(fromKey, toKey, includeHeuristic: false, maxPaths: 4, maxDepth: 8);
                    int minHops = paths.Count > 0 ? paths.Min(static p => p.HopCount) : 0;

                    bool ok = insertedEdges > 0
                        && incomingTotal > 0
                        && filteredMatch > 0
                        && depGraph.Nodes.Count == nodeCount
                        && dagEdgesCreated > 0
                        && paths.Count > 0
                        && minHops >= 2;
                    return (ok, $"edges={insertedEdges}, incoming={incomingTotal}, filtered={filteredMatch}, dagNodes={depGraph.Nodes.Count}, dagEdges={dagEdgesCreated}, paths={paths.Count}, minHops={minHops}", new Dictionary<string, object?>
                    {
                        ["insertedEdges"] = insertedEdges,
                        ["browserIncomingCount"] = incomingTotal,
                        ["browserFilteredMatchCount"] = filteredMatch,
                        ["dagNodeCount"] = depGraph.Nodes.Count,
                        ["dagEdgeCount"] = dagEdgesCreated,
                        ["explainedPathCount"] = paths.Count,
                        ["explainedMinHopCount"] = minHops
                    });
                }));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(refProjDir);
            TryDeleteDirectory(refCacheDir);
        }
    }

    private static void MeasureSearchFilterSortAndVirtualization(
        ComprehensivePerformanceBaselineReport report,
        string scaledProjectDir,
        string scaledCacheDir,
        BaselineRunConfig config)
    {
        var scan = ProjectScanner.ScanFolder(scaledProjectDir);
        using (var cache = new SQLiteProjectIndexCache(scaledCacheDir))
        {
            var sig = cache.GetFolderSignature(scan);
            var idx = new ProjectIndex();
            Assert.True(cache.LoadIndexCacheIntoProjectIndex(scaledProjectDir, sig, idx, out _));

            try
            {
                report.Scenarios.Add(MeasureScenario(
                    scenarioId: "search_global_query",
                    category: "SearchFilterSort",
                    displayName: "Global substring + regex search + SQLite LIKE",
                    dataset: $"{idx.Count} indexed assets",
                    parameters: "GlobalProjectQueryService + SQLite LOWER() LIKE",
                    executionMode: "Synthetic",
                    cacheState: "Warm",
                    backendName: "Index+SQLite",
                    warmup: config.Warmup,
                    iterations: config.Iterations,
                    operation: _ =>
                    {
                        var sub = GlobalProjectQueryService.SearchAssets(
                            new GlobalSearchQuery { QueryText = "bench_f00", MaxResults = 500 },
                            idx,
                            assetsManager: null,
                            sqliteCache: cache,
                            folderPath: scaledProjectDir,
                            signature: sig);
                        var rx = GlobalProjectQueryService.SearchAssets(
                            new GlobalSearchQuery { QueryText = @"bench_f00[0-2]_t0[0-4]\d", UseRegex = true, MaxResults = 500 },
                            idx,
                            assetsManager: null,
                            sqliteCache: cache,
                            folderPath: scaledProjectDir,
                            signature: sig);

                        int sqlHits = 0;
                        using (var conn = cache.CreateReadConnection(scaledProjectDir))
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.CommandText = "SELECT COUNT(*) FROM Assets WHERE LOWER(Name) LIKE '%f00%';";
                            sqlHits = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                        }

                        bool ok = sub.Hits.Count > 0 && rx.Hits.Count > 0 && sqlHits > 0;
                        return (ok, $"sub={sub.Hits.Count}, rx={rx.Hits.Count}, sql={sqlHits}", new Dictionary<string, object?>
                        {
                            ["substringHits"] = sub.Hits.Count,
                            ["regexHits"] = rx.Hits.Count,
                            ["sqliteLikeHits"] = sqlHits
                        });
                    }));
            }
            finally
            {
                idx.Clear();
            }
        }

        int arenaCount = config.IsFull ? 200_000 : 10_000;
        int filterIters = config.IsFull ? 20 : 5;
        var arena = PopulateSyntheticArena(arenaCount, bundleCount: config.IsFull ? 100 : 16);
        var allIndices = Enumerable.Range(0, arena.Count).ToArray();
        var typeSet = new HashSet<ClassIDType> { ClassIDType.Texture2D, ClassIDType.Mesh };

        report.Scenarios.Add(MeasureScenario(
            scenarioId: "filter_arena_200k",
            category: "SearchFilterSort",
            displayName: "AssetListQuery.FilterArena (type + text + container)",
            dataset: $"{arenaCount} arena items",
            parameters: $"{filterIters} iterations",
            executionMode: "Synthetic",
            cacheState: "Warm",
            backendName: "CPU",
            warmup: config.Warmup,
            iterations: filterIters,
            operation: _ =>
            {
                var hits = AssetListQuery.FilterArena(arena, allIndices.AsSpan(), null, typeSet, "hero", CancellationToken.None);
                return (hits.Length > 0, $"matches={hits.Length}", new Dictionary<string, object?> { ["matchCount"] = hits.Length });
            }));

        var sortWall = new List<double>(filterIters);
        var sortCpu = new List<double>(filterIters);
        var sortAlloc = new List<long>(filterIters);
        bool sortOk = true;
        RuntimeGcAndCpuSnapshot sortBefore = PerformanceBaselineTelemetry.EmptySnapshot;
        RawHostCpuSample sortHostBefore = default!;

        using (var proc = Process.GetCurrentProcess())
        {
            for (int round = 0; round < config.Warmup + filterIters; round++)
            {
                // Pre-clone unsorted index buffers before timing so clone allocations are excluded.
                var workA = (int[])allIndices.Clone();
                var workB = (int[])allIndices.Clone();
                if (round == config.Warmup)
                {
                    sortBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
                    sortHostBefore = HostCpuSampler.CaptureRaw();
                }

                proc.Refresh();
                double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
                long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
                var sw = Stopwatch.StartNew();
                AssetListQuery.SortArenaInPlace(arena, workA, workA.Length, "Name", descending: false);
                AssetListQuery.SortArenaInPlace(arena, workB, workB.Length, "FullSize", descending: true);
                sw.Stop();
                long alloc1 = GC.GetTotalAllocatedBytes(precise: true);
                proc.Refresh();
                double cpu1 = proc.TotalProcessorTime.TotalMilliseconds;

                if (workA.Length != arenaCount || workB.Length != arenaCount)
                {
                    sortOk = false;
                }

                if (round >= config.Warmup)
                {
                    sortWall.Add(sw.Elapsed.TotalMilliseconds);
                    sortCpu.Add(Math.Max(0.0, cpu1 - cpu0));
                    sortAlloc.Add(Math.Max(0L, alloc1 - alloc0));
                }
            }
        }

        var sortHostAfter = HostCpuSampler.CaptureRaw();
        var sortAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
        report.Scenarios.Add(BuildScenarioFromSamples(
            scenarioId: "sort_arena_200k",
            category: "SearchFilterSort",
            displayName: "AssetListQuery.SortArenaInPlace (Name + Size)",
            dataset: $"{arenaCount} arena items",
            parameters: $"{filterIters} iterations (pre-cloned arrays outside timer)",
            executionMode: "Synthetic",
            cacheState: "Warm",
            backendName: "CPU",
            warmup: config.Warmup,
            wallSamplesMs: sortWall,
            cpuSamplesMs: sortCpu,
            allocSamplesBytes: sortAlloc,
            before: sortBefore,
            after: sortAfter,
            hostBefore: sortHostBefore,
            hostAfter: sortHostAfter,
            integrityPassed: sortOk,
            integrityDetails: $"sorted={arenaCount}"));

        report.Scenarios.Add(MeasureScenario(
            scenarioId: "virtual_asset_list_scroll_lru",
            category: "SearchFilterSort",
            displayName: "VirtualAssetList sequential + random viewport jumps",
            dataset: $"{arenaCount} virtual rows / LRU 512",
            parameters: "provider mode",
            executionMode: "Synthetic",
            cacheState: "Warm",
            backendName: "CPU",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: _ =>
            {
                int materialized = 0;
                var vlist = new VirtualAssetList();
                vlist.ReplaceWithProvider(arena.Count, i =>
                {
                    materialized++;
                    return new AssetItem(arena.MaterializeHandle(i), i);
                }, lruCapacity: 512);

                int step = Math.Max(1, arena.Count / 20);
                var rng = new Random(1337);
                int reads = 0;
                for (int start = 0; start < arena.Count; start += step)
                {
                    for (int row = start; row < Math.Min(arena.Count, start + 32); row++)
                    {
                        var item = vlist[row];
                        if (item.PathID > 0) reads++;
                    }
                }
                for (int j = 0; j < 200; j++)
                {
                    int row = rng.Next(0, arena.Count);
                    var item = vlist[row];
                    if (item.PathID > 0) reads++;
                }

                bool ok = reads > 0 && vlist.CachedItemCount <= 512;
                return (ok, $"reads={reads}, materialized={materialized}, cached={vlist.CachedItemCount}", new Dictionary<string, object?>
                {
                    ["viewportReads"] = reads,
                    ["materializedCount"] = materialized,
                    ["cachedItemCount"] = vlist.CachedItemCount
                });
            }));
    }

    private static async Task MeasurePreviewPipelinesAsync(ComprehensivePerformanceBaselineReport report, BaselineRunConfig config)
    {
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var devicePool = new SharedPreviewDevicePool();
        using var synthMgr = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(synthMgr, "preview-bench.assets");
        var texture = CreateSyntheticRgba32Texture(sf, 1001, "BenchAlbedo", width: 64, height: 64, mipCount: 2);
        var mesh = CreateSyntheticGridMesh(sf, 1002, "BenchMesh", subdivisions: 16, seedOffset: 0.1f);
        var material = CreateSyntheticMaterial(sf, 1003, "BenchMaterial", 0.7f, 0.5f, 0.3f);
        var previewAssets = new (AssetStudio.Object Asset, string UniqueId, string DisplayName)[]
        {
            (texture, "preview-bench.assets#1001", texture.m_Name),
            (mesh, "preview-bench.assets#1002", mesh.m_Name),
            (material, "preview-bench.assets#1003", material.m_Name)
        };

        var coldPreviewWall = new List<double>(config.Iterations);
        var coldPreviewCpu = new List<double>(config.Iterations);
        var coldPreviewAlloc = new List<long>(config.Iterations);
        var warmPreviewWall = new List<double>(config.Iterations);
        var warmPreviewCpu = new List<double>(config.Iterations);
        var warmPreviewAlloc = new List<long>(config.Iterations);

        bool pColdOk = true;
        bool pWarmOk = true;
        string pColdDetail = string.Empty;
        string pWarmDetail = string.Empty;

        RuntimeGcAndCpuSnapshot coldBefore = PerformanceBaselineTelemetry.EmptySnapshot;
        RawHostCpuSample coldHostBefore = default!;
        using (var proc = Process.GetCurrentProcess())
        {
            for (int round = 0; round < config.Warmup + config.Iterations; round++)
            {
                if (round == config.Warmup)
                {
                    coldBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
                    coldHostBefore = HostCpuSampler.CaptureRaw();
                }

                var coords = new PreviewLifecycleCoordinator[previewAssets.Length];
                var runners = new PreviewPipelineRunner[previewAssets.Length];
                var hosts = new CapturingSurfaceHost[previewAssets.Length];
                var reqs = new PreviewResolutionRequest[previewAssets.Length];
                var caps = new PreviewCapabilityContext[previewAssets.Length];
                try
                {
                    for (int i = 0; i < previewAssets.Length; i++)
                    {
                        coords[i] = new PreviewLifecycleCoordinator();
                        runners[i] = new PreviewPipelineRunner(registry, coords[i], scopeContextProvider: null, sharedDevicePool: devicePool);
                        hosts[i] = new CapturingSurfaceHost();
                        var id = new PreviewAssetIdentity("perf-session", $"perf-cold-tab-{i}", previewAssets[i].UniqueId, previewAssets[i].Asset.m_PathID, sf.fileName, previewAssets[i].Asset.type, previewAssets[i].DisplayName);
                        reqs[i] = new PreviewResolutionRequest(id, AssetObject: previewAssets[i].Asset, ForceReload: true, AllowFallback: true);
                        caps[i] = PreviewCoordinator.BuildCapabilityContext(previewAssets[i].Asset, identity: id);
                    }

                    proc.Refresh();
                    double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
                    long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
                    var sw = Stopwatch.StartNew();
                    for (int i = 0; i < previewAssets.Length; i++)
                    {
                        var res = await runners[i].ExecuteAsync(reqs[i], caps[i], hosts[i]).ConfigureAwait(false);
                        if (!res.IsSuccess)
                        {
                            pColdOk = false;
                            pColdDetail = res.FailureMessage ?? res.Status.ToString();
                        }
                    }
                    sw.Stop();
                    long alloc1 = GC.GetTotalAllocatedBytes(precise: true);
                    proc.Refresh();
                    if (round >= config.Warmup)
                    {
                        coldPreviewWall.Add(sw.Elapsed.TotalMilliseconds);
                        coldPreviewCpu.Add(Math.Max(0.0, proc.TotalProcessorTime.TotalMilliseconds - cpu0));
                        coldPreviewAlloc.Add(Math.Max(0L, alloc1 - alloc0));
                    }
                }
                finally
                {
                    for (int i = 0; i < coords.Length; i++)
                    {
                        coords[i]?.ReleaseActiveSession();
                        coords[i]?.Dispose();
                    }
                }
            }
        }
        var coldHostAfter = HostCpuSampler.CaptureRaw();
        var coldAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
        report.Scenarios.Add(BuildScenarioFromSamples("first_preview_cold", "Previews", "First preview pipeline (cold)", "Texture2D + Mesh + Material", "PreviewPipelineRunner", "Integration", "Cold", "Headless", config.Warmup, coldPreviewWall, coldPreviewCpu, coldPreviewAlloc, coldBefore, coldAfter, coldHostBefore, coldHostAfter, pColdOk, pColdOk ? "3/3 succeeded" : pColdDetail));

        // Prime dedicated warm coordinators/runners outside the warm measurement window.
        var warmCoords = new PreviewLifecycleCoordinator[previewAssets.Length];
        var warmRunners = new PreviewPipelineRunner[previewAssets.Length];
        var warmHosts = new CapturingSurfaceHost[previewAssets.Length];
        var warmReqs = new PreviewResolutionRequest[previewAssets.Length];
        var warmCaps = new PreviewCapabilityContext[previewAssets.Length];
        RuntimeGcAndCpuSnapshot warmBefore = PerformanceBaselineTelemetry.EmptySnapshot;
        RawHostCpuSample warmHostBefore = default!;
        try
        {
            for (int i = 0; i < previewAssets.Length; i++)
            {
                warmCoords[i] = new PreviewLifecycleCoordinator();
                warmRunners[i] = new PreviewPipelineRunner(registry, warmCoords[i], scopeContextProvider: null, sharedDevicePool: devicePool);
                warmHosts[i] = new CapturingSurfaceHost();
                var id = new PreviewAssetIdentity("perf-session", $"perf-warm-tab-{i}", previewAssets[i].UniqueId, previewAssets[i].Asset.m_PathID, sf.fileName, previewAssets[i].Asset.type, previewAssets[i].DisplayName);
                warmReqs[i] = new PreviewResolutionRequest(id, AssetObject: previewAssets[i].Asset, ForceReload: true, AllowFallback: true);
                warmCaps[i] = PreviewCoordinator.BuildCapabilityContext(previewAssets[i].Asset, identity: id);
                var primeRes = await warmRunners[i].ExecuteAsync(warmReqs[i], warmCaps[i], warmHosts[i]).ConfigureAwait(false);
                if (!primeRes.IsSuccess)
                {
                    pWarmOk = false;
                    pWarmDetail = primeRes.FailureMessage ?? primeRes.Status.ToString();
                }
            }

            using var proc = Process.GetCurrentProcess();
            for (int round = 0; round < config.Warmup + config.Iterations; round++)
            {
                if (round == config.Warmup)
                {
                    warmBefore = PerformanceBaselineTelemetry.CaptureSnapshot();
                    warmHostBefore = HostCpuSampler.CaptureRaw();
                }

                int hits = 0;
                proc.Refresh();
                double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
                long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < previewAssets.Length; i++)
                {
                    var res = await warmRunners[i].ExecuteAsync(warmReqs[i] with { ForceReload = false }, warmCaps[i], warmHosts[i]).ConfigureAwait(false);
                    if (!res.IsSuccess)
                    {
                        pWarmOk = false;
                        pWarmDetail = res.FailureMessage ?? res.Status.ToString();
                    }
                    else if (res.FromCache)
                    {
                        hits++;
                    }
                }
                sw.Stop();
                long alloc1 = GC.GetTotalAllocatedBytes(precise: true);
                proc.Refresh();
                if (hits != previewAssets.Length)
                {
                    pWarmOk = false;
                    pWarmDetail = $"cacheHits={hits}/{previewAssets.Length}";
                }
                if (round >= config.Warmup)
                {
                    warmPreviewWall.Add(sw.Elapsed.TotalMilliseconds);
                    warmPreviewCpu.Add(Math.Max(0.0, proc.TotalProcessorTime.TotalMilliseconds - cpu0));
                    warmPreviewAlloc.Add(Math.Max(0L, alloc1 - alloc0));
                }
            }
        }
        finally
        {
            for (int i = 0; i < warmCoords.Length; i++)
            {
                warmCoords[i]?.ReleaseActiveSession();
                warmCoords[i]?.Dispose();
            }
        }
        var warmHostAfter = HostCpuSampler.CaptureRaw();
        var warmAfter = PerformanceBaselineTelemetry.CaptureSnapshot();
        report.Scenarios.Add(BuildScenarioFromSamples("first_preview_warm", "Previews", "First preview pipeline (warm)", "Texture2D + Mesh + Material", "PreviewPipelineRunner", "Integration", "Warm", "Headless", config.Warmup, warmPreviewWall, warmPreviewCpu, warmPreviewAlloc, warmBefore, warmAfter, warmHostBefore, warmHostAfter, pWarmOk, pWarmOk ? "3/3 cache hits" : pWarmDetail));

        report.Scenarios.Add(MeasureScenario(
            scenarioId: "first_texture_real_fixture",
            category: "Previews",
            displayName: "First real Unity Texture2D decode",
            dataset: Fixture60005Lz4,
            parameters: "Texture2DConverter -> BGRA32",
            executionMode: "Integration",
            cacheState: "Cold",
            backendName: "CPU+Native",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: _ =>
            {
                using var am = new AssetsManager { LazyLoading = true };
                am.LoadFiles(UnityFixtureCorpus.File(Fixture60005Lz4));
                var texHandle = am.ProjectIndex.GetHandles().First(static h => h.Type == ClassIDType.Texture2D);
                var tex = (Texture2D)am.ResolveHandle(texHandle)!;
                using var img = tex.ConvertToImage(false);
                bool ok = img != null && img.Width == tex.m_Width && img.Height == tex.m_Height && img.ByteCount > 0;
                return (ok, ok ? $"{tex.m_Name} ({tex.m_Width}x{tex.m_Height}, {tex.m_TextureFormat})" : "decode returned null", new Dictionary<string, object?>
                {
                    ["width"] = tex.m_Width,
                    ["height"] = tex.m_Height,
                    ["textureFormat"] = tex.m_TextureFormat.ToString()
                });
            }));

        report.Scenarios.Add(MeasureScenario(
            scenarioId: "first_model_and_collider_bvh",
            category: "Previews",
            displayName: "Real sail.bundle mesh + 50k-tri collider BVH build",
            dataset: $"{Fixture60005SailBundle} + 50k-tri synthetic mesh",
            parameters: "MeshPreviewControl + Scene3DColliderIndex.BuildFromSnapshot",
            executionMode: "Integration, Synthetic",
            cacheState: "Cold",
            backendName: "CPU",
            warmup: config.Warmup,
            iterations: config.Iterations,
            operation: _ =>
            {
                using var am = new AssetsManager { LazyLoading = true };
                am.LoadFiles(UnityFixtureCorpus.File(Fixture60005SailBundle));
                var sailMeshes = am.ProjectIndex.GetHandles()
                    .Where(static h => h.Type == ClassIDType.Mesh)
                    .Select(h => am.ResolveHandle(h) as Mesh)
                    .Where(static m => m != null)
                    .ToList();
                int sailVerts = 0;
                foreach (var m in sailMeshes)
                {
                    var snap = MeshPreviewControl.BuildPreviewGeometrySnapshot(m!);
                    sailVerts += snap.Vertices.Length;
                }

                int gridSub = config.IsFull ? 158 : 32;
                using var bvhMgr = new AssetsManager { LazyLoading = true };
                var bvhSf = CreateSyntheticSerializedFile(bvhMgr, "bvh.assets");
                var denseMesh = CreateSyntheticGridMesh(bvhSf, 500, "DenseBvhMesh", subdivisions: gridSub, seedOffset: 0f);
                var previewSnap = MeshPreviewControl.BuildPreviewGeometrySnapshot(denseMesh);
                int triCount = previewSnap.Indices.Length / 3;
                var colPositions = new AssetStudio.Vector3[previewSnap.Vertices.Length];
                var colNormals = new AssetStudio.Vector3[previewSnap.Vertices.Length];
                for (int i = 0; i < previewSnap.Vertices.Length; i++)
                {
                    colPositions[i] = new AssetStudio.Vector3(previewSnap.Vertices[i].X, previewSnap.Vertices[i].Y, previewSnap.Vertices[i].Z);
                    colNormals[i] = new AssetStudio.Vector3(0f, 1f, 0f);
                }
                var colGeom = new ColliderMeshGeometry
                {
                    Name = "DenseCollider",
                    ColliderKind = ColliderKind.Mesh,
                    Positions = colPositions,
                    Normals = colNormals,
                    TriangleIndices = previewSnap.Indices
                };
                var sceneSnap = new Scene3DPreviewSnapshot
                {
                    SceneTitle = "BvhBench",
                    UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "DenseCollider", ColliderGeometry = colGeom, LocalMin = new NumericsVector3(-1f), LocalMax = new NumericsVector3(1f) }],
                    Items = [new Scene3DRenderItem { Index = 0, MeshIndex = 0, Name = "DenseCollider", Layer = 0, LayerName = "Default", IsActive = true, IsCollider = true, ColliderKind = ColliderKind.Mesh, ColliderGeometry = colGeom, WorldMatrix = System.Numerics.Matrix4x4.Identity, WorldMin = new NumericsVector3(-1f), WorldMax = new NumericsVector3(1f), Tint = System.Numerics.Vector4.One }],
                    BoundsMin = new NumericsVector3(-1f),
                    BoundsMax = new NumericsVector3(1f),
                    FocusBoundsMin = new NumericsVector3(-1f),
                    FocusBoundsMax = new NumericsVector3(1f),
                    ColliderItemCount = 1
                };
                using var bvh = Scene3DColliderIndex.BuildFromSnapshot(sceneSnap, includeVisualMeshFallbackWhenNoColliders: false);
                bool ok = sailVerts > 0 && triCount > 0 && bvh != null;
                return (ok, $"sailVerts={sailVerts}, bvhTris={triCount}", new Dictionary<string, object?> { ["sailVertexCount"] = sailVerts, ["bvhTriangleCount"] = triCount });
            }));

        using var shaderMgr = new AssetsManager { LazyLoading = true };
        shaderMgr.LoadFiles(UnityFixtureCorpus.File(Fixture70000Lz4));
        shaderMgr.LoadFiles(UnityFixtureCorpus.File(Fixture60005Lz4));
        var (shaders, matByShader) = ExtractShadersAndMaterials(shaderMgr);
        var warmShaderCache = new ShaderPreviewSceneCache();
        try
        {
            report.Scenarios.Add(MeasureScenario(
                scenarioId: "shader_preparation_cold",
                category: "Previews",
                displayName: "Shader preparation + DXBC->GLSL/SPIR-V (cold)",
                dataset: $"7000.0 + 6000.5 ({shaders.Length} shaders)",
                parameters: "fresh ShaderPreviewSceneCache",
                executionMode: "Integration",
                cacheState: "Cold",
                backendName: "CPU",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    var coldCache = new ShaderPreviewSceneCache();
                    try
                    {
                        var (prep, glslTrans, spirvTrans, spirvUnsupported) = PrepareAndTranspileShaders(shaders, matByShader, shaderMgr, coldCache);
                        return (prep > 0, $"prepared={prep}, glsl={glslTrans}, spirvOk={spirvTrans}, spirvUnsupported={spirvUnsupported}", new Dictionary<string, object?>
                        {
                            ["preparedShaders"] = prep,
                            ["glslTranslatedPasses"] = glslTrans,
                            ["spirvTranslatedPasses"] = spirvTrans,
                            ["spirvUnsupportedPasses"] = spirvUnsupported
                        });
                    }
                    finally
                    {
                        coldCache.Clear();
                    }
                }));

            PrepareAndTranspileShaders(shaders, matByShader, shaderMgr, warmShaderCache);
            report.Scenarios.Add(MeasureScenario(
                scenarioId: "shader_preparation_warm",
                category: "Previews",
                displayName: "Shader preparation + DXBC->GLSL/SPIR-V (warm)",
                dataset: $"7000.0 + 6000.5 ({shaders.Length} shaders)",
                parameters: "warm ShaderPreviewSceneCache",
                executionMode: "Integration",
                cacheState: "Warm",
                backendName: "CPU",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: _ =>
                {
                    var (prep, glslTrans, spirvTrans, spirvUnsupported) = PrepareAndTranspileShaders(shaders, matByShader, shaderMgr, warmShaderCache);
                    return (prep > 0 && warmShaderCache.ReaderCount > 0, $"prepared={prep}, glsl={glslTrans}, spirvOk={spirvTrans}, spirvUnsupported={spirvUnsupported}, cachedReaders={warmShaderCache.ReaderCount}", new Dictionary<string, object?>
                    {
                        ["preparedShaders"] = prep,
                        ["glslTranslatedPasses"] = glslTrans,
                        ["spirvTranslatedPasses"] = spirvTrans,
                        ["spirvUnsupportedPasses"] = spirvUnsupported,
                        ["cachedReaders"] = warmShaderCache.ReaderCount
                    });
                }));
        }
        finally
        {
            warmShaderCache.Clear();
        }
    }

    private static void MeasureExportAndEditing(ComprehensivePerformanceBaselineReport report, string workRoot, BaselineRunConfig config)
    {
        string singleSrc = Path.Combine(workRoot, "exp_single_src");
        string batchSrc = Path.Combine(workRoot, "exp_batch_src");
        Directory.CreateDirectory(singleSrc);
        Directory.CreateDirectory(batchSrc);
        int singleExpected = CreateSyntheticTextAssetDataset(singleSrc, fileCount: 1, assetsPerFile: 1, payloadBytes: 256);
        int batchCount = config.IsFull ? 200 : 40;
        int batchExpected = CreateSyntheticTextAssetDataset(batchSrc, fileCount: 4, assetsPerFile: batchCount / 4, payloadBytes: 512);

        try
        {
            report.Scenarios.Add(MeasureScenario(
                scenarioId: "export_single_cli",
                category: "ExportAndEditing",
                displayName: "Single asset CLI export",
                dataset: "1 synthetic TextAsset",
                parameters: "CliRunner.Run export",
                executionMode: "Synthetic",
                cacheState: "Cold",
                backendName: "CLI",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: round =>
                {
                    string outDir = Path.Combine(workRoot, $"exp_single_out_{round}");
                    string rep = Path.Combine(workRoot, $"exp_single_rep_{round}.json");
                    try
                    {
                        var (exit, err) = RunCliExport(singleSrc, outDir, rep);
                        int files = Directory.Exists(outDir) ? Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Length : 0;
                        return (exit == CliRunner.ExitSuccess && files == singleExpected, $"exit={exit}, files={files}/{singleExpected}, err={err}", null);
                    }
                    finally
                    {
                        TryDeleteDirectory(outDir);
                        TryDeleteFile(rep);
                    }
                }));

            report.Scenarios.Add(MeasureScenario(
                scenarioId: "export_batch_cli_vs_service",
                category: "ExportAndEditing",
                displayName: "Batch export CLI vs parallel AssetExportService + sail.bundle GLB",
                dataset: $"{batchExpected} synthetic TextAssets + 6000.5 + sail.bundle",
                parameters: "CliRunner + AssetExportService(DOP=4) + SceneGlbExporter",
                executionMode: "Synthetic, Integration",
                cacheState: "Cold",
                backendName: "CLI+Service",
                warmup: config.Warmup,
                iterations: config.Iterations,
                operation: round =>
                {
                    string cliOut = Path.Combine(workRoot, $"exp_batch_cli_{round}");
                    string svcOut = Path.Combine(workRoot, $"exp_batch_svc_{round}");
                    string realOut = Path.Combine(workRoot, $"exp_real_60005_{round}");
                    string glbOut = Path.Combine(workRoot, $"exp_sail_{round}.glb");
                    string rep = Path.Combine(workRoot, $"exp_batch_rep_{round}.json");
                    try
                    {
                        var swCli = Stopwatch.StartNew();
                        var (cliExit, cliErr) = RunCliExport(batchSrc, cliOut, rep);
                        swCli.Stop();
                        var cliFiles = Directory.Exists(cliOut) ? Directory.GetFiles(cliOut, "*", SearchOption.AllDirectories) : Array.Empty<string>();

                        var swSvc = Stopwatch.StartNew();
                        int svcExported;
                        using (var am = new AssetsManager { LazyLoading = true })
                        {
                            am.LoadFolder(batchSrc);
                            var items = am.ProjectIndex.GetHandles()
                                .Where(static h => h.Type == ClassIDType.TextAsset)
                                .Select((h, i) => new AssetItem(h, i))
                                .ToList();
                            var svc = new AssetExportService();
                            var summary = svc.ExportAssetsBatch(items, ExportMode.Convert, svcOut, new AssetBatchExportOptions
                            {
                                AssetsFiles = am.assetsFileList,
                                MaxDegreeOfParallelism = 4
                            });
                            svcExported = summary.Exported;
                        }
                        swSvc.Stop();

                        bool shaMatch = cliFiles.Length == batchExpected && svcExported == batchExpected;
                        if (shaMatch)
                        {
                            foreach (var cf in cliFiles)
                            {
                                string sfPath = Path.Combine(svcOut, Path.GetRelativePath(cliOut, cf));
                                if (!File.Exists(sfPath) || ComputeSha256Hex(cf) != ComputeSha256Hex(sfPath))
                                {
                                    shaMatch = false;
                                    break;
                                }
                            }
                        }

                        var (realExit, _) = RunCliExport(UnityFixtureCorpus.File(Fixture60005Lz4), realOut, Path.Combine(workRoot, $"real_rep_{round}.json"));
                        int realFiles = Directory.Exists(realOut) ? Directory.GetFiles(realOut, "*", SearchOption.AllDirectories).Length : 0;

                        bool glbOk;
                        long glbBytes = 0;
                        using (var sailMgr = new AssetsManager { LazyLoading = true })
                        {
                            sailMgr.LoadFiles(UnityFixtureCorpus.File(Fixture60005SailBundle));
                            var requiredTypes = SceneGlbExporter.GetRequiredSceneObjectTypes(
                                includeAnimations: true,
                                exportCamerasAndLights: true,
                                resolveStaticScriptSpawns: false);
                            using var lruScope = sailMgr.LruCache.SuspendEviction();
                            foreach (var sailSf in sailMgr.assetsFileList)
                            {
                                SceneGlbExporter.MaterializeSceneObjectsForFile(sailMgr, sailSf, requiredTypes);
                            }
                            var roots = sailMgr.assetsFileList.SelectMany(static sf => SceneGlbExporter.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true)).ToList();
                            var exporter = new SceneGlbExporter();
                            var glbRes = exporter.ExportScene(roots, new SceneGlbExportOptions
                            {
                                OutputPath = glbOut,
                                SceneName = "sail",
                                IncludeInactive = true,
                                SceneSerializedFiles = sailMgr.assetsFileList
                            });
                            glbOk = glbRes.Success && File.Exists(glbOut) && new FileInfo(glbOut).Length > 0;
                            glbBytes = glbOk ? new FileInfo(glbOut).Length : 0;
                        }

                        bool ok = cliExit == CliRunner.ExitSuccess && shaMatch && realExit == CliRunner.ExitSuccess && realFiles > 0 && glbOk;
                        return (ok, $"cli={swCli.Elapsed.TotalMilliseconds:0.0}ms, svc={swSvc.Elapsed.TotalMilliseconds:0.0}ms, shaMatch={shaMatch}, glbBytes={glbBytes}, err={cliErr}", new Dictionary<string, object?>
                        {
                            ["cliBatchMs"] = swCli.Elapsed.TotalMilliseconds,
                            ["serviceBatchMs"] = swSvc.Elapsed.TotalMilliseconds,
                            ["realFixtureExportFiles"] = realFiles,
                            ["sailGlbBytes"] = glbBytes
                        });
                    }
                    finally
                    {
                        TryDeleteDirectory(cliOut);
                        TryDeleteDirectory(svcOut);
                        TryDeleteDirectory(realOut);
                        TryDeleteFile(glbOut);
                        TryDeleteFile(rep);
                        TryDeleteFile(Path.Combine(workRoot, $"real_rep_{round}.json"));
                    }
                }));
        }
        finally
        {
            TryDeleteDirectory(singleSrc);
            TryDeleteDirectory(batchSrc);
        }

        int repackSizeBytes = config.IsFull ? 16 * 1024 * 1024 : 2 * 1024 * 1024;
        string patchSrc = Path.Combine(workRoot, "patch_src.assets");
        string patchDst = Path.Combine(workRoot, "patch_dst.assets");
        string repackSrc = Path.Combine(workRoot, "repack_src.bundle");
        string repackNodePayload = Path.Combine(workRoot, "repack_node_payload.bin");
        string repackLz4Out = Path.Combine(workRoot, "repack_lz4.bundle");
        string repackLzmaOut = Path.Combine(workRoot, "repack_lzma.bundle");

        File.WriteAllBytes(patchSrc, SyntheticSerializedFile.BuildTextAssets([(42L, "Target", new string('A', 2048)), (43L, "Sibling", new string('B', 2048))], out _));
        long patchSrcFileLen = new FileInfo(patchSrc).Length;
        string expectedBundleSha = WriteSyntheticMultiBlockUnityFs(repackSrc, repackSizeBytes, blockSize: 128 * 1024, UnityFsCompressionMode.Lz4, "CAB-repack");
        long repackSrcFileLen = new FileInfo(repackSrc).Length;
        string repackNodePath = ExtractBundleNodeToFile(repackSrc, 0, repackNodePayload);
        long repackNodePayloadLen = new FileInfo(repackNodePayload).Length;

        try
        {
            var patchScenario = MeasureScenario(
                scenarioId: "editing_patch_serialized_file",
                category: "ExportAndEditing",
                displayName: "SerializedFile single-object patch",
                dataset: $"{PerformanceBaselineTelemetry.FormatBytes(patchSrcFileLen)} serialized file",
                parameters: "PatchSingleObjectFile",
                executionMode: "Synthetic",
                cacheState: "Cold",
                backendName: "DiskIO",
                warmup: 0,
                iterations: 1,
                operation: _ =>
                {
                    var patchRes = SerializedFileObjectPatcher.PatchSingleObjectFile(
                        patchSrc,
                        patchDst,
                        42L,
                        ClassIDType.TextAsset,
                        ctx =>
                        {
                            byte[] orig = ctx.ReadTargetObjectBytes();
                            byte[] mod = (byte[])orig.Clone();
                            mod[^1] ^= 0x01;
                            return mod;
                        },
                        overwriteOutput: true);
                    bool ok = patchRes.VerifiedUnaffectedObjectCount == 1;
                    return (ok, $"unaffectedVerified={patchRes.VerifiedUnaffectedObjectCount}", new Dictionary<string, object?>
                    {
                        ["sourceFileBytes"] = patchSrcFileLen,
                        ["outputFileBytes"] = File.Exists(patchDst) ? new FileInfo(patchDst).Length : 0L
                    });
                });
            long patchIoTotal = patchScenario.IoReadBytesDelta + patchScenario.IoWriteBytesDelta;
            patchScenario.ExtraMetrics["ioAmplificationRatio"] = Math.Round(patchSrcFileLen > 0 ? patchIoTotal / (double)patchSrcFileLen : 0.0, 3);
            var verifyPatch = SerializedFileObjectPatcher.VerifyUnaffectedObjectsIdentical(patchSrc, patchDst, new HashSet<long> { 42L });
            if (!verifyPatch.Passed)
            {
                patchScenario.IntegrityPassed = false;
                patchScenario.IntegrityDetails += $"; verifyPatchFailed={verifyPatch.Passed}";
            }
            report.Scenarios.Add(patchScenario);

            var lz4Scenario = MeasureScenario(
                scenarioId: "editing_repack_bundle_lz4",
                category: "ExportAndEditing",
                displayName: "UnityFS streaming repack (LZ4)",
                dataset: $"{PerformanceBaselineTelemetry.FormatBytes(repackSizeBytes)} bundle (streaming FromFile)",
                parameters: "RepackBundleStreaming(LZ4)",
                executionMode: "Synthetic",
                cacheState: "Cold",
                backendName: "DiskIO",
                warmup: 0,
                iterations: 1,
                operation: _ =>
                {
                    var lz4Res = UnityFsBundleRepacker.RepackBundleStreaming(
                        repackSrc,
                        repackLz4Out,
                        [UnityFsStreamEntryMutation.FromFile(repackNodePath, repackNodePayload)],
                        UnityFsCompressionMode.Lz4,
                        UnityFsBundleRepacker.DefaultChunkSize,
                        overwriteOutput: true);
                    long outLen = File.Exists(repackLz4Out) ? new FileInfo(repackLz4Out).Length : 0L;
                    return (lz4Res.UsedStreamingPipeline && outLen > 0, $"streaming={lz4Res.UsedStreamingPipeline}, outBytes={outLen}", new Dictionary<string, object?>
                    {
                        ["repackSourceFileBytes"] = repackSrcFileLen,
                        ["mutationPayloadBytes"] = repackNodePayloadLen,
                        ["repackOutputBytes"] = outLen
                    });
                });
            long lz4IoTotal = lz4Scenario.IoReadBytesDelta + lz4Scenario.IoWriteBytesDelta;
            lz4Scenario.ExtraMetrics["ioAmplificationRatio"] = Math.Round(repackSrcFileLen > 0 ? lz4IoTotal / (double)repackSrcFileLen : 0.0, 3);
            lz4Scenario.ExtraMetrics["ioAmplificationVsSourceAndMutation"] = Math.Round(
                (repackSrcFileLen + repackNodePayloadLen) > 0 ? lz4IoTotal / (double)(repackSrcFileLen + repackNodePayloadLen) : 0.0, 3);
            if (VerifyRepackedBundleNodeSha(repackLz4Out, "CAB-repack") != expectedBundleSha)
            {
                lz4Scenario.IntegrityPassed = false;
                lz4Scenario.IntegrityDetails += "; sha256Mismatch";
            }
            report.Scenarios.Add(lz4Scenario);

            var lzmaScenario = MeasureScenario(
                scenarioId: "editing_repack_bundle_lzma",
                category: "ExportAndEditing",
                displayName: "UnityFS streaming repack (LZMA)",
                dataset: $"{PerformanceBaselineTelemetry.FormatBytes(repackSizeBytes)} bundle (streaming FromFile)",
                parameters: "RepackBundleStreaming(LZMA)",
                executionMode: "Synthetic",
                cacheState: "Cold",
                backendName: "DiskIO",
                warmup: 0,
                iterations: 1,
                operation: _ =>
                {
                    var lzmaRes = UnityFsBundleRepacker.RepackBundleStreaming(
                        repackSrc,
                        repackLzmaOut,
                        [UnityFsStreamEntryMutation.FromFile(repackNodePath, repackNodePayload)],
                        UnityFsCompressionMode.Lzma,
                        UnityFsBundleRepacker.DefaultChunkSize,
                        overwriteOutput: true);
                    long outLen = File.Exists(repackLzmaOut) ? new FileInfo(repackLzmaOut).Length : 0L;
                    return (lzmaRes.UsedStreamingPipeline && outLen > 0, $"streaming={lzmaRes.UsedStreamingPipeline}, outBytes={outLen}", new Dictionary<string, object?>
                    {
                        ["repackSourceFileBytes"] = repackSrcFileLen,
                        ["mutationPayloadBytes"] = repackNodePayloadLen,
                        ["repackOutputBytes"] = outLen
                    });
                });
            long lzmaIoTotal = lzmaScenario.IoReadBytesDelta + lzmaScenario.IoWriteBytesDelta;
            lzmaScenario.ExtraMetrics["ioAmplificationRatio"] = Math.Round(repackSrcFileLen > 0 ? lzmaIoTotal / (double)repackSrcFileLen : 0.0, 3);
            lzmaScenario.ExtraMetrics["ioAmplificationVsSourceAndMutation"] = Math.Round(
                (repackSrcFileLen + repackNodePayloadLen) > 0 ? lzmaIoTotal / (double)(repackSrcFileLen + repackNodePayloadLen) : 0.0, 3);
            if (VerifyRepackedBundleNodeSha(repackLzmaOut, "CAB-repack") != expectedBundleSha)
            {
                lzmaScenario.IntegrityPassed = false;
                lzmaScenario.IntegrityDetails += "; sha256Mismatch";
            }
            report.Scenarios.Add(lzmaScenario);
        }
        finally
        {
            TryDeleteFile(patchSrc);
            TryDeleteFile(patchDst);
            TryDeleteFile(repackSrc);
            TryDeleteFile(repackNodePayload);
            TryDeleteFile(repackLz4Out);
            TryDeleteFile(repackLzmaOut);
        }
    }

    private static async Task<SessionTeardownRetentionRecord> MeasureSessionCloseTeardownRetentionAsync(
        string workRoot,
        BaselineRunConfig config)
    {
        int teardownIterations = (config.Warmup == 0 && config.Iterations == 1)
            ? 1
            : (config.IsFull ? 3 : 2);
        int fileCount = config.IsFull ? 10 : 2;
        int assetsPerFile = config.IsFull ? 1000 : 250;

        var elapsedSamples = new List<double>(teardownIterations);
        var allocSamples = new List<long>(teardownIterations);
        var allSurvivors = new HashSet<string>(StringComparer.Ordinal);
        bool allClosed = true;
        int lastStageCount = 0;
        int trackedCount = 0;

        GpuVideoMemorySnapshot vramBefore = PerformanceBaselineTelemetry.CaptureGpuMemory();
        RuntimeGcAndCpuSnapshot before = PerformanceBaselineTelemetry.CaptureSnapshot();
        RuntimeGcAndCpuSnapshot after = before;
        GpuVideoMemorySnapshot vramAfter = vramBefore;

        for (int iter = 0; iter < teardownIterations; iter++)
        {
            string projDir = Path.Combine(workRoot, $"teardown_proj_{iter}");
            string cacheDir = Path.Combine(workRoot, $"teardown_cache_{iter}");
            string rootDir = Path.Combine(workRoot, $"teardown_root_{iter}");
            Directory.CreateDirectory(projDir);
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(rootDir);

            try
            {
                CreateSyntheticTextAssetDataset(projDir, fileCount, assetsPerFile, payloadBytes: 128);
                if (iter == teardownIterations - 1)
                {
                    vramBefore = PerformanceBaselineTelemetry.CaptureGpuMemory();
                    before = PerformanceBaselineTelemetry.CaptureSnapshot();
                }

                var tracked = await ExecuteIsolatedSessionAndTeardownAsync(projDir, cacheDir, rootDir).ConfigureAwait(false);
                SqliteConnection.ClearAllPools();
                ForceFullGc();

                if (iter == teardownIterations - 1)
                {
                    after = PerformanceBaselineTelemetry.CaptureSnapshot();
                    vramAfter = PerformanceBaselineTelemetry.CaptureGpuMemory();
                }

                elapsedSamples.Add(tracked.ElapsedMs);
                allocSamples.Add(tracked.AllocatedBytes);
                lastStageCount = tracked.StageCount;
                trackedCount = tracked.References.Length;
                if (!tracked.Closed || tracked.StageCount != 13)
                {
                    allClosed = false;
                }

                foreach (var (name, weakRef) in tracked.References)
                {
                    if (weakRef.IsAlive)
                    {
                        allSurvivors.Add($"iter{iter}:{name}");
                    }
                }
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(projDir);
                TryDeleteDirectory(cacheDir);
                TryDeleteDirectory(rootDir);
            }
        }

        var summary = StatisticalSummary.Compute(elapsedSamples, "ms", MeasurementSource.RuntimeMeasured);
        bool integrity = allClosed && allSurvivors.Count == 0;
        return new SessionTeardownRetentionRecord
        {
            TeardownMedianMs = summary.Median,
            TeardownP95Ms = summary.P95,
            AllocatedBytes = allocSamples.Count > 0 ? (long)Math.Round(allocSamples.Average()) : 0L,
            WeakReferencesTracked = trackedCount,
            WeakReferencesAliveAfterGc = allSurvivors.Count,
            SurvivingTargetNames = allSurvivors.OrderBy(static s => s, StringComparer.Ordinal).ToArray(),
            WorkingSetBeforeBytes = before.NativeMemory.WorkingSetBytes,
            WorkingSetAfterBytes = after.NativeMemory.WorkingSetBytes,
            PrivateBytesBefore = before.NativeMemory.PrivateBytes,
            PrivateBytesAfter = after.NativeMemory.PrivateBytes,
            ManagedHeapBeforeBytes = before.ManagedHeapLiveBytes,
            ManagedHeapAfterBytes = after.ManagedHeapLiveBytes,
            HandlesBefore = before.HandleCount,
            HandlesAfter = after.HandleCount,
            LocalVramBeforeBytes = vramBefore.LocalVramUsageBytes,
            LocalVramAfterBytes = vramAfter.LocalVramUsageBytes,
            IntegrityPassed = integrity,
            Notes = $"iterations={teardownIterations}, allClosed={allClosed}, stages={lastStageCount}, survivors={allSurvivors.Count}/{trackedCount}"
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(bool Closed, int StageCount, double ElapsedMs, long AllocatedBytes, (string Name, WeakReference Ref)[] References)>
        ExecuteIsolatedSessionAndTeardownAsync(string projDir, string cacheDir, string rootDir)
    {
        ApplicationCompositionRoot? root = null;
        ProjectSessionScope? sessionScope = null;
        WorkspaceScope? workspaceScope = null;
        RenderDeviceScope? renderDeviceScope = null;
        MainWindowViewModel? vm = null;
        ResourceLifetimeCoordinator? coordinator = null;
        (string Name, WeakReference Ref)[] refs = Array.Empty<(string Name, WeakReference Ref)>();
        bool closed = false;
        int stageCount = 0;
        long allocBefore = 0;
        long allocAfter = 0;
        var sw = new Stopwatch();
        bool timingStarted = false;

        try
        {
            root = CreateIsolatedCompositionRoot(rootDir);
            sessionScope = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectKey = "retention-session",
                ProjectRootPath = projDir,
                IndexCacheDirectory = cacheDir
            });
            sessionScope.AssetsManager.LoadFolder(projDir);
            var scan = ProjectScanner.ScanFolder(projDir);
            var sig = sessionScope.SqliteIndexCache.GetFolderSignature(scan);
            sessionScope.SqliteIndexCache.SaveIndexCache(
                projDir,
                sig,
                scan,
                "2022.3.20f1",
                sessionScope.AssetsManager.ProjectIndex.GetHandles().ToList(),
                preserveSemanticRelations: false,
                markIndexingCompleted: true);

            workspaceScope = root.CreateWorkspaceScope(projectSession: sessionScope);
            renderDeviceScope = root.RenderDeviceScopeFactory.Create("retention-render");
            renderDeviceScope.AttachDevice(new NoOpDisposable(), ShaderPreviewBackendKind.OpenGL, "Headless Retention Device");
            vm = new MainWindowViewModel(
                dialogService: HeadlessDialogService.Instance,
                dispatchToUi: static a => a(),
                productivityStore: root.ProductivityStore,
                sessionRecoveryService: root.SessionRecovery);

            refs =
            [
                ("ApplicationCompositionRoot", new WeakReference(root)),
                ("ProjectSessionScope", new WeakReference(sessionScope)),
                ("WorkspaceScope", new WeakReference(workspaceScope)),
                ("RenderDeviceScope", new WeakReference(renderDeviceScope)),
                ("MainWindowViewModel", new WeakReference(vm)),
                ("AssetsManager", new WeakReference(sessionScope.AssetsManager)),
                ("SQLiteProjectIndexCache", new WeakReference(sessionScope.SqliteIndexCache))
            ];

            var host = new TeardownHost(root, sessionScope, workspaceScope, renderDeviceScope, vm);
            coordinator = new ResourceLifetimeCoordinator(ImmediateUiDispatcher.Instance);

            allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            timingStarted = true;
            sw.Start();
            closed = await coordinator.ExecuteUnifiedTeardownAsync(host, TeardownWaitTimeout).ConfigureAwait(false);
            stageCount = coordinator.RecordedTeardownStages.Count;
        }
        finally
        {
            try { vm?.Dispose(); } catch { }
            try { renderDeviceScope?.Dispose(); } catch { }
            try { workspaceScope?.Dispose(); } catch { }
            try { sessionScope?.Dispose(); } catch { }
            try { coordinator?.Dispose(); } catch { }
            try { root?.Dispose(); } catch { }
            try { await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().ConfigureAwait(false); } catch { }

            if (timingStarted)
            {
                sw.Stop();
                allocAfter = GC.GetTotalAllocatedBytes(precise: true);
            }
        }

        return (closed, stageCount, sw.Elapsed.TotalMilliseconds, Math.Max(0L, allocAfter - allocBefore), refs);
    }

    private sealed record BaselineRunConfig(
        string Scale,
        bool IsFull,
        string? OutputDirectory,
        bool IncludeGuiProcess,
        int Warmup,
        int Iterations)
    {
        public static BaselineRunConfig FromEnvironment()
        {
            string? outDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_PERF_BASELINE_OUT");
            string? scaleEnv = Environment.GetEnvironmentVariable("ASSETSTUDIO_PERF_SCALE");
            bool isFull = !string.IsNullOrWhiteSpace(scaleEnv)
                ? string.Equals(scaleEnv.Trim(), "full", StringComparison.OrdinalIgnoreCase)
                : !string.IsNullOrWhiteSpace(outDir);
            string scale = isFull ? "full" : "compact";

            string? guiEnv = Environment.GetEnvironmentVariable("ASSETSTUDIO_PERF_INCLUDE_GUI_PROCESS");
            bool includeGui;
            if (!string.IsNullOrWhiteSpace(guiEnv))
            {
                includeGui = guiEnv.Trim() is "1" or "true" or "TRUE" or "yes";
            }
            else
            {
                includeGui = OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(outDir) && Environment.UserInteractive;
            }

            return new BaselineRunConfig(
                Scale: scale,
                IsFull: isFull,
                OutputDirectory: outDir,
                IncludeGuiProcess: includeGui,
                Warmup: isFull ? DefaultFullWarmup : DefaultCompactWarmup,
                Iterations: isFull ? DefaultFullIterations : DefaultCompactIterations);
        }
    }

    private static ScenarioBaselineRecord MeasureScenario(
        string scenarioId,
        string category,
        string displayName,
        string dataset,
        string parameters,
        string executionMode,
        string cacheState,
        string backendName,
        int warmup,
        int iterations,
        Func<int, (bool Ok, string Details, Dictionary<string, object?>? Extra)> operation)
    {
        var wallSamples = new List<double>(iterations);
        var cpuSamples = new List<double>(iterations);
        var allocSamples = new List<long>(iterations);
        bool allOk = true;
        string lastDetails = string.Empty;
        var extra = new Dictionary<string, object?>(StringComparer.Ordinal);

        RuntimeGcAndCpuSnapshot before = PerformanceBaselineTelemetry.EmptySnapshot;
        RawHostCpuSample hostBefore = default!;

        using var proc = Process.GetCurrentProcess();
        for (int round = 0; round < warmup + iterations; round++)
        {
            if (round == warmup)
            {
                before = PerformanceBaselineTelemetry.CaptureSnapshot();
                hostBefore = HostCpuSampler.CaptureRaw();
            }

            proc.Refresh();
            double cpu0 = proc.TotalProcessorTime.TotalMilliseconds;
            long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            var (ok, details, roundExtra) = operation(round);
            sw.Stop();
            long alloc1 = GC.GetTotalAllocatedBytes(precise: true);
            proc.Refresh();
            double cpu1 = proc.TotalProcessorTime.TotalMilliseconds;

            if (!ok)
            {
                allOk = false;
            }
            lastDetails = details;
            if (roundExtra != null)
            {
                foreach (var kv in roundExtra)
                {
                    extra[kv.Key] = kv.Value;
                }
            }

            if (round >= warmup)
            {
                wallSamples.Add(sw.Elapsed.TotalMilliseconds);
                cpuSamples.Add(Math.Max(0.0, cpu1 - cpu0));
                allocSamples.Add(Math.Max(0L, alloc1 - alloc0));
            }
        }

        var hostAfter = HostCpuSampler.CaptureRaw();
        var after = PerformanceBaselineTelemetry.CaptureSnapshot();
        return BuildScenarioFromSamples(
            scenarioId,
            category,
            displayName,
            dataset,
            parameters,
            executionMode,
            cacheState,
            backendName,
            warmup,
            wallSamples,
            cpuSamples,
            allocSamples,
            before,
            after,
            hostBefore,
            hostAfter,
            allOk,
            lastDetails,
            extra);
    }

    private static ScenarioBaselineRecord BuildScenarioFromSamples(
        string scenarioId,
        string category,
        string displayName,
        string dataset,
        string parameters,
        string executionMode,
        string cacheState,
        string backendName,
        int warmup,
        IReadOnlyList<double> wallSamplesMs,
        IReadOnlyList<double> cpuSamplesMs,
        IReadOnlyList<long> allocSamplesBytes,
        RuntimeGcAndCpuSnapshot before,
        RuntimeGcAndCpuSnapshot after,
        RawHostCpuSample hostBefore,
        RawHostCpuSample hostAfter,
        bool integrityPassed,
        string integrityDetails,
        Dictionary<string, object?>? extraMetrics = null,
        string? notes = null)
    {
        var wallSummary = StatisticalSummary.Compute(wallSamplesMs, "ms", MeasurementSource.RuntimeMeasured);
        var cpuSummary = cpuSamplesMs.Count > 0
            ? StatisticalSummary.Compute(cpuSamplesMs, "ms", MeasurementSource.RuntimeMeasured)
            : null;
        var allocSummary = allocSamplesBytes.Count > 0
            ? StatisticalSummary.Compute(allocSamplesBytes.Select(static x => (double)x).ToArray(), "bytes", MeasurementSource.RuntimeMeasured)
            : null;

        double totalWallSec = wallSamplesMs.Sum() / 1000.0;
        double? allocPerSec = allocSamplesBytes.Count > 0 && totalWallSec > 0.0001
            ? allocSamplesBytes.Sum() / totalWallSec
            : null;

        return new ScenarioBaselineRecord
        {
            ScenarioId = scenarioId,
            Category = category,
            DisplayName = displayName,
            Dataset = dataset,
            Parameters = parameters,
            ExecutionMode = executionMode,
            CacheState = cacheState,
            BackendName = backendName,
            WarmupIterations = warmup,
            MeasuredIterations = wallSamplesMs.Count,
            WallTimeMs = wallSummary,
            ProcessCpuTimeMs = cpuSummary,
            AllocatedBytesPerOp = allocSummary,
            AllocationsPerSecondBytes = allocPerSec,
            Gen0Delta = Math.Max(0, after.Gen0Collections - before.Gen0Collections),
            Gen1Delta = Math.Max(0, after.Gen1Collections - before.Gen1Collections),
            Gen2Delta = Math.Max(0, after.Gen2Collections - before.Gen2Collections),
            GcPauseDeltaMs = Math.Max(0.0, after.TotalGcPauseMs - before.TotalGcPauseMs),
            LockContentionDelta = Math.Max(0L, after.LockContentionCount - before.LockContentionCount),
            ContextSwitchesDelta = Math.Max(0L, after.ContextSwitches - before.ContextSwitches),
            IoReadBytesDelta = Math.Max(0L, after.IoReadBytes - before.IoReadBytes),
            IoWriteBytesDelta = Math.Max(0L, after.IoWriteBytes - before.IoWriteBytes),
            IoReadOpsDelta = Math.Max(0L, after.IoReadOps - before.IoReadOps),
            IoWriteOpsDelta = Math.Max(0L, after.IoWriteOps - before.IoWriteOps),
            HostCpuDuringRun = HostCpuSampler.ComputeDelta(hostBefore, hostAfter),
            MemoryBefore = before,
            MemoryAfter = after,
            ExtraMetrics = extraMetrics ?? new Dictionary<string, object?>(StringComparer.Ordinal),
            IntegrityPassed = integrityPassed,
            IntegrityDetails = integrityDetails,
            Notes = notes
        };
    }

    private static (int ExitCode, bool TimedOut, string Stdout, string Stderr, double WallMs, double CpuMs, long PeakWorkingSetBytes, long PrivateBytes)
        RunChildDotnetProcess(string dllPath, string args, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{dllPath}\" {args}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child dotnet process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        long peakWs = 0;
        long privBytes = 0;
        double cpuMs = 0;
        bool timedOut = false;

        while (!proc.WaitForExit(15))
        {
            try
            {
                proc.Refresh();
                peakWs = Math.Max(peakWs, proc.PeakWorkingSet64);
                privBytes = Math.Max(privBytes, proc.PrivateMemorySize64);
                cpuMs = proc.TotalProcessorTime.TotalMilliseconds;
            }
            catch (InvalidOperationException)
            {
                break;
            }

            if (sw.ElapsedMilliseconds >= timeoutMs)
            {
                timedOut = true;
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
                catch
                {
                }
                break;
            }
        }

        sw.Stop();
        try
        {
            proc.Refresh();
            peakWs = Math.Max(peakWs, proc.PeakWorkingSet64);
            privBytes = Math.Max(privBytes, proc.PrivateMemorySize64);
            cpuMs = Math.Max(cpuMs, proc.TotalProcessorTime.TotalMilliseconds);
        }
        catch (InvalidOperationException)
        {
        }

        bool drained = false;
        try
        {
            drained = Task.WhenAll(stdoutTask, stderrTask).Wait(3000);
        }
        catch
        {
        }

        string stdout = drained && stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        string stderr = drained && stderrTask.IsCompletedSuccessfully ? stderrTask.Result : (timedOut ? "Timed out waiting for child process output." : string.Empty);
        return (proc.HasExited ? proc.ExitCode : -1, timedOut, stdout, stderr, sw.Elapsed.TotalMilliseconds, cpuMs, peakWs, privBytes);
    }

    private static void TryCloseProcessCleanly(Process proc)
    {
        try
        {
            if (proc.HasExited)
            {
                return;
            }

            proc.CloseMainWindow();
            if (!proc.WaitForExit(3000))
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch
        {
        }
    }

    private static (int ExitCode, string Stderr) RunCliExport(string inputPath, string outputDir, string reportPath)
    {
        using var stdoutWriter = new StringWriter();
        using var stderrWriter = new StringWriter();
        int exit = CliRunner.Run(
            [
                "export",
                "--no-local-profiles",
                "--no-decompression-cache",
                inputPath,
                "--output",
                outputDir,
                "--type",
                "TextAsset",
                "--report",
                reportPath
            ],
            stdoutWriter,
            stderrWriter);
        return (exit, stderrWriter.ToString());
    }

    private static void CreateSyntheticDiscoveryTree(string rootDir, int fileCount)
    {
        Directory.CreateDirectory(rootDir);
        var tiny = SyntheticSerializedFile.BuildTextAssets([(1L, "t", "v")], out _);
        int dirs = Math.Max(1, Math.Min(40, fileCount / 10));
        for (int i = 0; i < fileCount; i++)
        {
            string sub = Path.Combine(rootDir, $"dir_{i % dirs:D2}", $"sub_{i % 5}");
            Directory.CreateDirectory(sub);
            if (i % 50 == 0 && i + 1 < fileCount)
            {
                string splitBase = Path.Combine(sub, $"split_asset_{i:D4}.assets");
                File.WriteAllBytes(splitBase + ".split0", tiny.AsSpan(0, tiny.Length / 2).ToArray());
                File.WriteAllBytes(splitBase + ".split1", tiny.AsSpan(tiny.Length / 2).ToArray());
                i++;
            }
            else
            {
                File.WriteAllBytes(Path.Combine(sub, $"asset_{i:D4}.assets"), tiny);
            }
        }
    }

    private static int CreateSyntheticTextAssetDataset(string datasetDir, int fileCount, int assetsPerFile, int payloadBytes)
    {
        Directory.CreateDirectory(datasetDir);
        for (int fileIdx = 0; fileIdx < fileCount; fileIdx++)
        {
            var assets = new (long PathId, string Name, string Script)[assetsPerFile];
            for (int assetIdx = 0; assetIdx < assetsPerFile; assetIdx++)
            {
                long pathId = (fileIdx * 100_000L) + assetIdx + 100L;
                string name = $"bench_f{fileIdx:D3}_t{assetIdx:D4}";
                var sb = new StringBuilder(payloadBytes + 32);
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"f={fileIdx:D3};a={assetIdx:D4};"));
                int seq = 0;
                while (sb.Length < payloadBytes)
                {
                    sb.Append(string.Create(CultureInfo.InvariantCulture, $"v{seq:D2}={(fileIdx * 29 + assetIdx * 13 + seq) % 991:D3};"));
                    seq++;
                }
                assets[assetIdx] = (pathId, name, sb.Length > payloadBytes ? sb.ToString(0, payloadBytes) : sb.ToString());
            }
            File.WriteAllBytes(Path.Combine(datasetDir, $"level{fileIdx}"), SyntheticSerializedFile.BuildTextAssets(assets, out _));
        }
        return fileCount * assetsPerFile;
    }

    private static AssetIndexArena PopulateSyntheticArena(int count, int bundleCount)
    {
        var projectIndex = new ProjectIndex();
        var origins = new AssetHandleOrigin[bundleCount];
        for (int b = 0; b < bundleCount; b++)
        {
            origins[b] = AssetHandleOrigin.Intern($"CAB-{b:x8}aabbccddeeff00112233", $@"C:\Synthetic\Bundles\chunk_{b:D4}.bundle", "2022.3.20f1");
        }
        for (int i = 0; i < count; i++)
        {
            var type = (i % 5) switch
            {
                0 => ClassIDType.Texture2D,
                1 => ClassIDType.Mesh,
                2 => ClassIDType.Material,
                3 => ClassIDType.Transform,
                _ => ClassIDType.GameObject
            };
            string container = (i % 3 == 0)
                ? $"assets/art/characters/group_{i % 40}/hero_{i % 200}.fbx/submesh"
                : $"assets/art/environments/zone_{i % 25}/prop_{i % 500}.prefab";
            var handle = AssetHandle.CreateCanonical(origins[i % bundleCount], 500_000L + i, $"ArenaAsset_{i % 1024:D4}", type, container, i * 256L, 256L + (i & 1023));
            projectIndex.AddHandle(handle);
        }
        return projectIndex.Arena;
    }

    private static (Shader[] Shaders, Dictionary<Shader, Material> MaterialsByShader) ExtractShadersAndMaterials(AssetsManager manager)
    {
        var handles = manager.ProjectIndex.GetHandles().ToList();
        var shaders = handles.Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => manager.ResolveHandle(h) as Shader)
            .Where(static s => s != null)
            .Select(static s => s!)
            .ToArray();
        var materials = handles.Where(static h => h.Type == ClassIDType.Material)
            .Select(h => manager.ResolveHandle(h) as Material)
            .Where(static m => m != null)
            .Select(static m => m!)
            .ToArray();
        var map = new Dictionary<Shader, Material>(ReferenceEqualityComparer.Instance);
        foreach (var mat in materials)
        {
            if (mat.m_Shader != null && mat.m_Shader.TryGet(out var target) && target != null)
            {
                map.TryAdd(target, mat);
            }
        }
        return (shaders, map);
    }

    private static (int PreparedCount, int GlslTranslatedCount, int SpirVTranslatedCount, int SpirVUnsupportedCount) PrepareAndTranspileShaders(
        IReadOnlyList<Shader> shaders,
        IReadOnlyDictionary<Shader, Material> materialByShader,
        AssetsManager manager,
        ShaderPreviewSceneCache cache)
    {
        int prepared = 0;
        int glslTranslated = 0;
        int spirvTranslated = 0;
        int spirvUnsupported = 0;
        foreach (var shader in shaders)
        {
            materialByShader.TryGetValue(shader, out var mat);
            var scene = ShaderPreviewService.Prepare(
                shader,
                mat,
                static (_, _) => throw new InvalidDataException("Unexpected external shader dependency."),
                manager.ResolveHandle,
                CancellationToken.None,
                cache: cache);
            prepared++;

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
                    glslTranslated++;
                    try
                    {
                        _ = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(vsBytes), VulkanShaderTargetProfile.DefaultVulkan11);
                        _ = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(psBytes), VulkanShaderTargetProfile.DefaultVulkan11);
                        spirvTranslated++;
                    }
                    catch (NotSupportedException)
                    {
                        spirvUnsupported++;
                    }
                }
            }
        }
        return (prepared, glslTranslated, spirvTranslated, spirvUnsupported);
    }

    private static string WriteSyntheticMultiBlockUnityFs(
        string outputPath,
        int payloadSizeBytes,
        int blockSize,
        UnityFsCompressionMode mode,
        string entryName)
    {
        var blocks = new List<(uint Uncompressed, uint Compressed, ushort Flags)>();
        string tmpBlocks = outputPath + ".blocks.tmp";
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rawBlock = new byte[blockSize];

        try
        {
            using (var blkFs = new FileStream(tmpBlocks, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024))
            {
                int remaining = payloadSizeBytes;
                int blockIdx = 0;
                while (remaining > 0)
                {
                    int len = Math.Min(blockSize, remaining);
                    FillCompressibleDeterministicBlock(rawBlock.AsSpan(0, len), blockIdx++);
                    hasher.AppendData(rawBlock, 0, len);

                    byte[] encoded = CompressBlockPayload(rawBlock.AsSpan(0, len), mode);
                    blkFs.Write(encoded, 0, encoded.Length);
                    blocks.Add(((uint)len, (uint)encoded.Length, (ushort)mode));
                    remaining -= len;
                }
            }

            using var infoMs = new MemoryStream();
            infoMs.Write(new byte[16]);
            WriteInt32BE(infoMs, blocks.Count);
            foreach (var (u, c, f) in blocks)
            {
                WriteUInt32BE(infoMs, u);
                WriteUInt32BE(infoMs, c);
                WriteUInt16BE(infoMs, f);
            }
            WriteInt32BE(infoMs, 1);
            WriteInt64BE(infoMs, 0L);
            WriteInt64BE(infoMs, payloadSizeBytes);
            WriteUInt32BE(infoMs, 4u);
            infoMs.Write(Encoding.UTF8.GetBytes(entryName));
            infoMs.WriteByte(0);

            byte[] rawInfo = infoMs.ToArray();
            byte[] encodedInfo = mode == UnityFsCompressionMode.Lz4 || mode == UnityFsCompressionMode.Lz4HC
                ? CompressBlockPayload(rawInfo, mode)
                : rawInfo;
            int infoCodec = mode == UnityFsCompressionMode.Lz4 || mode == UnityFsCompressionMode.Lz4HC ? (int)mode : 0;

            using (var outFs = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 128 * 1024))
            {
                outFs.Write("UnityFS\0"u8);
                WriteUInt32BE(outFs, 7u);
                outFs.Write("5.x.x\0"u8);
                outFs.Write("2022.3.20f1\0"u8);
                long sizePos = outFs.Position;
                WriteInt64BE(outFs, 0L);
                WriteUInt32BE(outFs, checked((uint)encodedInfo.Length));
                WriteUInt32BE(outFs, checked((uint)rawInfo.Length));
                uint flags = (uint)(infoCodec & 0x3F)
                    | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined
                    | (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;
                WriteUInt32BE(outFs, flags);
                PadTo16(outFs);
                outFs.Write(encodedInfo, 0, encodedInfo.Length);
                PadTo16(outFs);
                using (var blkRead = new FileStream(tmpBlocks, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024))
                {
                    blkRead.CopyTo(outFs, 128 * 1024);
                }
                long totalLen = outFs.Length;
                outFs.Position = sizePos;
                WriteInt64BE(outFs, totalLen);
            }

            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        finally
        {
            TryDeleteFile(tmpBlocks);
        }
    }

    private static byte[] CompressBlockPayload(ReadOnlySpan<byte> source, UnityFsCompressionMode mode)
    {
        switch (mode)
        {
            case UnityFsCompressionMode.None:
                return source.ToArray();
            case UnityFsCompressionMode.Lz4:
            case UnityFsCompressionMode.Lz4HC:
            {
                var level = mode == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
                var dst = new byte[LZ4Codec.MaximumOutputSize(source.Length)];
                int written = LZ4Codec.Encode(source, dst, level);
                if (written <= 0) throw new InvalidDataException($"LZ4 encode failed for {mode}.");
                return dst.AsSpan(0, written).ToArray();
            }
            case UnityFsCompressionMode.Zstd:
            {
                var dst = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(source.Length))];
                if (!ZstandardEncoder.TryCompress(source, dst, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2) || written <= 0)
                    throw new InvalidDataException("Zstd encode failed.");
                return dst.AsSpan(0, written).ToArray();
            }
            case UnityFsCompressionMode.Lzma:
            {
                using var srcMs = new MemoryStream(source.ToArray(), writable: false);
                using var dstMs = new MemoryStream();
                SevenZipHelper.StreamCompress(srcMs, dstMs, source.Length, dictionarySize: 1 << 16);
                return dstMs.ToArray();
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }

    private static void FillCompressibleDeterministicBlock(Span<byte> destination, int seed)
    {
        byte s0 = (byte)(seed & 0xFF);
        byte s1 = (byte)((seed * 37 + 11) & 0xFF);
        for (int i = 0; i < destination.Length; i++)
        {
            int lane = i & 63;
            destination[i] = lane < 48
                ? (byte)((lane * 3 + s0) & 0xFF)
                : (byte)(((i >> 6) + s1 + lane) & 0xFF);
        }
    }

    private static string ExtractBundleNodeToFile(string bundlePath, int nodeIndex, string outputPath)
    {
        using var fr = new FileReader(bundlePath);
        using var bundle = new BundleFile(fr, null, allowParallelDecompression: false, lazyBlockDecompression: true);
        var entry = bundle.fileList[nodeIndex];
        entry.stream.Position = 0;
        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024);
        entry.stream.CopyTo(fs, 128 * 1024);
        return entry.path;
    }

    private static string VerifyRepackedBundleNodeSha(string bundlePath, string entryName)
    {
        using var fr = new FileReader(bundlePath);
        using var bundle = new BundleFile(fr);
        var entry = bundle.fileList.First(f => string.Equals(f.path, entryName, StringComparison.Ordinal));
        return ComputeSha256Hex(entry.stream);
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024);
        return ComputeSha256Hex(fs);
    }

    private static string ComputeSha256Hex(Stream stream)
    {
        stream.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(stream));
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

    private static Texture2D CreateSyntheticRgba32Texture(SerializedFile sf, long pathId, string name, int width, int height, int mipCount)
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

    private static Mesh CreateSyntheticGridMesh(SerializedFile sf, long pathId, string name, int subdivisions, float seedOffset)
    {
        int vertsPerSide = subdivisions + 1;
        int vertexCount = vertsPerSide * vertsPerSide;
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
                normals[idx * 3 + 1] = 1f;
                uvs[idx * 2] = u;
                uvs[idx * 2 + 1] = v;
            }
        }

        var indices = new List<uint>(subdivisions * subdivisions * 6);
        for (int z = 0; z < subdivisions; z++)
        {
            for (int x = 0; x < subdivisions; x++)
            {
                uint tl = (uint)((z * vertsPerSide) + x);
                uint tr = tl + 1;
                uint bl = (uint)(((z + 1) * vertsPerSide) + x);
                uint br = bl + 1;
                indices.Add(tl);
                indices.Add(bl);
                indices.Add(tr);
                indices.Add(tr);
                indices.Add(bl);
                indices.Add(br);
            }
        }

        var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        subMesh.indexCount = (uint)indices.Count;
        subMesh.topology = GfxPrimitiveType.Triangles;
        subMesh.localAABB = new AABB { m_Center = new AssetStudio.Vector3(seedOffset, 0f, 0f), m_Extent = new AssetStudio.Vector3(1f, 0.5f, 1f) };

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.version = sf.version;
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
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

    private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name, float r, float g, float b)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = sf;
        mat.m_PathID = pathId;
        mat.type = ClassIDType.Material;
        mat.version = sf.version;
        mat.m_Name = name;
        mat.m_SavedProperties = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        mat.m_SavedProperties.m_Colors = [new KeyValuePair<string, Color>("_BaseColor", new Color(r, g, b, 1f))];
        sf.AddObject(mat);
        return mat;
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

        const int matCount = 8;
        var materials = new Material[matCount];
        for (int m = 0; m < matCount; m++)
        {
            float t = m / (float)matCount;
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
            tr.m_LocalPosition = new AssetStudio.Vector3(((i % 16) - 8) * 2.5f, (i / 64) * 1.8f, ((i / 16) % 16) * 2.5f);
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
                var mat = materials[renderersCreated % matCount];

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
                go.m_Components = [new PPtr<Component>(0, tr.m_PathID, sf), new PPtr<Component>(0, mf.m_PathID, sf), new PPtr<Component>(0, mr.m_PathID, sf)];
                renderersCreated++;
            }
            else
            {
                go.m_Components = [new PPtr<Component>(0, tr.m_PathID, sf)];
            }
        }

        for (int i = 0; i < totalGameObjects; i++)
        {
            allTransforms[i].m_Children = childLists[i] != null ? childLists[i].ToArray() : Array.Empty<PPtr<Transform>>();
        }
        return (sf, roots);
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

    private static bool IsEnvEnabled(string variableName)
    {
        string? raw = Environment.GetEnvironmentVariable(variableName);
        return !string.IsNullOrWhiteSpace(raw) && raw.Trim() is "1" or "true" or "TRUE" or "yes";
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static void WriteInt32BE(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt32BE(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt16BE(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt64BE(Stream s, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, v);
        s.Write(b);
    }

    private static void PadTo16(Stream s)
    {
        while ((s.Position & 15L) != 0)
        {
            s.WriteByte(0);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var dir in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, dir)));
        }
        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, file)), overwrite: true);
        }
    }

    private static void ClearDirectoryContents(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.GetFiles(path)) TryDeleteFile(file);
        foreach (var dir in Directory.GetDirectories(path)) TryDeleteDirectory(dir);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static class Win32GuiProbe
    {
        private const uint WmNull = 0x0000u;
        private const uint SmtoAbortIfHung = 0x0002u;

        [DllImport("user32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint SendMessageTimeoutW(
            nint hWnd,
            uint msg,
            nuint wParam,
            nint lParam,
            uint fuFlags,
            uint uTimeout,
            out nuint lpdwResult);

        public static bool TryPingWindow(nint hWnd, uint timeoutMs) =>
            SendMessageTimeoutW(hWnd, WmNull, 0, 0, SmtoAbortIfHung, timeoutMs, out _) != 0;
    }

    private sealed class CapturingSurfaceHost : IPreviewSurfaceHost
    {
        public bool IsClosingOrClosed { get; set; }
        public PreviewSurfaceKind ActiveSurfaceKind { get; private set; } = PreviewSurfaceKind.None;

        public bool PostIfCurrent(PreviewSession session, Action action)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable) return false;
            action();
            return true;
        }

        public ValueTask<bool> InvokeIfCurrentAsync(PreviewSession session, Action action, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
                return ValueTask.FromResult(false);
            action();
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
                return ValueTask.FromResult(false);
            ActiveSurfaceKind = presentation.SurfaceKind;
            return ValueTask.FromResult(true);
        }

        public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null) => ActiveSurfaceKind = PreviewSurfaceKind.None;
        public void SuspendActiveSurface() { }
        public void ResumeActiveSurface() { }
        public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null) { }
    }

    private sealed class TeardownHost : IResourceLifetimeTeardownHost
    {
        private readonly ApplicationCompositionRoot _ownedCompositionRoot;

        public TeardownHost(
            ApplicationCompositionRoot ownedCompositionRoot,
            ProjectSessionScope projectSessionScope,
            WorkspaceScope workspaceScope,
            RenderDeviceScope renderDeviceScope,
            MainWindowViewModel viewModel)
        {
            _ownedCompositionRoot = ownedCompositionRoot;
            LoadingService = projectSessionScope.AssetLoadingService;
            ViewModel = viewModel;
            AssetsManager = projectSessionScope.AssetsManager;
            AssemblyLoader = projectSessionScope.AssemblyLoader;
            SqliteCache = projectSessionScope.SqliteIndexCache;
            ProjectSessionCoordinatorService = projectSessionScope.SessionCoordinator;
            PreviewResolutionCoordinatorService = projectSessionScope.PreviewCoordinator;
            ProjectSessionScope = projectSessionScope;
            WorkspaceScope = workspaceScope;
            RenderDeviceScope = renderDeviceScope;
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
        public ApplicationCompositionRoot? OwnedCompositionRoot => _ownedCompositionRoot;
        public bool UsesExplicitTeardownStages => true;

        public void SnapshotAndSaveWorkspaceTabsIfReady() { }
        public void TeardownActiveProjectSession()
        {
            if (ProjectSessionScope != null)
            {
                ProjectSessionScope.Selection.Clear();
                ProjectSessionScope.LoadState.Reset();
                ProjectSessionScope.ExportState.Reset();
                ProjectSessionScope.RelationCaches.Clear();
                ProjectSessionScope.SceneHierarchyState.Reset();
                ProjectSessionScope.NavigationHistory.Clear();
            }
        }
        public void CancelLazySceneHierarchyOperations() => ProjectSessionScope?.CancelPendingOperationsForTeardown();
        public void CancelProgressiveScan() => LoadingService.StopIndexing();
        public void CancelProjectAnalysis() { }
        public void CancelPendingArenaCoalescedSort() { }
        public void CancelPendingPreview() => PreviewResolutionCoordinatorService.ClearActivePreview();
        public void CancelRequestCoordinators() => ProjectSessionCoordinatorService.TeardownCurrentSession();
        public void CancelPreloader() { }
        public void StopMediaAndTimersForNavigation() { }
        public void FlushAvatarPreviewSettingsSave() { }
        public void CancelAdditionalTeardownWork() { }
        public void ClearPreviewAndAnimationCaches() => ProjectSessionScope?.ShaderSceneCache.Clear(clearSharedSegmentCache: true);
        public void TeardownWorkspaceAndPreviews() => WorkspaceScope?.Dispose();
        public void DetachUiEventHandlersAndTimers() { }
        public void DisposeMediaAndAudioServices() { }
        public void ClearUiCollectionsAndSessionState() => ViewModel.ResetSession();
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
