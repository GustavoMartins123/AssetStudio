#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Caching;
using AssetStudio.CLI;
using AssetStudio.Diagnostics;
using AssetStudio.Performance;
using AssetStudio.Scheduling;
using AssetStudio.UseCases;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace AssetStudio.Tests;

public sealed class PerformanceDiagnosticsAndObservabilityTests : IDisposable
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;

    private readonly string _tempDir;

    public PerformanceDiagnosticsAndObservabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_PerfDiagTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void DisabledByDefault_FastPathAllocatesZeroBytesAndRecordsNothing()
    {
        var hub = new PerformanceMetricsHub();
        Assert.False(hub.IsDetailedCollectionEnabled);

        hub.RecordIoRead(128, 1);
        hub.RecordIoWrite(256, 1);
        hub.RecordIoSeek(1);
        hub.RecordLoadDuration(PerformanceLoadStage.Scan, 1.5);
        hub.RecordExportDuration(PerformanceExportStage.Write, 2.5, items: 1);
        hub.RecordFrameTime("Direct3D 11", 16.6, 2.0, 8.0, 3.0, 1.0, gpuFrameMs: 12.0);
        using (hub.BeginOperationScope(PerformanceOperationKind.Export))
        {
        }

        const int iterations = 100_000;
        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            hub.RecordIoRead(64, 1);
            hub.RecordIoWrite(32, 1);
            hub.RecordIoSeek(1);
            hub.RecordLoadDuration(PerformanceLoadStage.ObjectLoad, 0.25);
            hub.RecordExportDuration(PerformanceExportStage.Convert, 0.5, items: 1);
            hub.RecordFrameTime("Direct3D 11", 16.0, 1.0, 7.0, 2.0, 1.0, gpuFrameMs: 9.0);
            using var scope = hub.BeginOperationScope(PerformanceOperationKind.Export);
        }
        long afterBytes = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0L, afterBytes - beforeBytes);

        var snapshot = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        Assert.False(snapshot.DetailedCollectionEnabled);
        Assert.False(snapshot.IoActivity.IsDetailedActive);
        Assert.Equal(0L, snapshot.IoActivity.ReadOps);
        Assert.Equal(0L, snapshot.IoActivity.ReadBytes);
        Assert.Equal(0L, snapshot.IoActivity.WriteOps);
        Assert.Equal(0L, snapshot.IoActivity.WriteBytes);
        Assert.Equal(0L, snapshot.IoActivity.SeekOps);
        Assert.Equal(0, snapshot.ActiveOperations.TotalActive);
        Assert.Empty(snapshot.ActiveOperations.ByKind);
        Assert.False(snapshot.LoadingTimes.IsDetailedActive);
        Assert.All(snapshot.LoadingTimes.Stages, static s => Assert.Equal(0L, s.Stats.Count));
        Assert.False(snapshot.ExportTimes.IsDetailedActive);
        Assert.Equal(0L, snapshot.ExportTimes.ExportedItemCount);
        Assert.All(snapshot.ExportTimes.Stages, static s => Assert.Equal(0L, s.Stats.Count));
        Assert.False(snapshot.FrameTimes.IsAvailable);
    }

    [Fact]
    public void DetailedSessions_ManualToggleAndResetCountersBehaveDeterministically()
    {
        var hub = new PerformanceMetricsHub();
        Assert.False(hub.IsDetailedCollectionEnabled);

        using (var first = hub.BeginDetailedSession())
        {
            Assert.True(hub.IsDetailedCollectionEnabled);

            using (var second = hub.BeginDetailedSession())
            {
                Assert.True(hub.IsDetailedCollectionEnabled);
                hub.RecordIoRead(1024, 2);
                hub.RecordIoWrite(512, 1);
                hub.RecordIoSeek(3);
                hub.RecordLoadDuration(PerformanceLoadStage.Scan, 4.0);
                hub.RecordExportDuration(PerformanceExportStage.Write, 6.0, items: 5);
                hub.RecordFrameTime("Vulkan", 14.0, 1.5, 6.0, 2.5, 1.0, gpuFrameMs: 11.0);
            }

            Assert.True(hub.IsDetailedCollectionEnabled);
            first.Dispose();
            first.Dispose();
        }

        Assert.False(hub.IsDetailedCollectionEnabled);

        hub.SetDetailedCollectionEnabled(true);
        Assert.True(hub.IsDetailedCollectionEnabled);
        using (var session = hub.BeginDetailedSession())
        {
            hub.SetDetailedCollectionEnabled(false);
            Assert.True(hub.IsDetailedCollectionEnabled);
        }
        Assert.False(hub.IsDetailedCollectionEnabled);

        var populated = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        Assert.Equal(2L, populated.IoActivity.ReadOps);
        Assert.Equal(1024L, populated.IoActivity.ReadBytes);
        Assert.Equal(1L, populated.IoActivity.WriteOps);
        Assert.Equal(512L, populated.IoActivity.WriteBytes);
        Assert.Equal(3L, populated.IoActivity.SeekOps);
        Assert.Equal(5L, populated.ExportTimes.ExportedItemCount);
        Assert.True(populated.FrameTimes.IsAvailable);

        hub.ResetCounters();
        var afterReset = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        Assert.Equal(0L, afterReset.IoActivity.ReadOps);
        Assert.Equal(0L, afterReset.IoActivity.ReadBytes);
        Assert.Equal(0L, afterReset.IoActivity.WriteOps);
        Assert.Equal(0L, afterReset.IoActivity.WriteBytes);
        Assert.Equal(0L, afterReset.IoActivity.SeekOps);
        Assert.Equal(0L, afterReset.ExportTimes.ExportedItemCount);
        Assert.All(afterReset.LoadingTimes.Stages, static s => Assert.Equal(0L, s.Stats.Count));
        Assert.All(afterReset.ExportTimes.Stages, static s => Assert.Equal(0L, s.Stats.Count));
        Assert.False(afterReset.FrameTimes.IsAvailable);
        Assert.Equal("None", afterReset.FrameTimes.BackendName);
    }

    [Fact]
    public void StreamingDurationHistogram_HandlesTenThousandSamplesAndSanitizesFrameBackends()
    {
        var hub = new PerformanceMetricsHub();
        using var detailed = hub.BeginDetailedSession();

        const int sampleCount = 10_000;
        double sum = 0.0;
        double last = 0.0;
        for (int i = 1; i <= sampleCount; i++)
        {
            double valueMs = i * 0.01;
            sum += valueMs;
            last = valueMs;
            hub.RecordLoadDuration(PerformanceLoadStage.ObjectLoad, valueMs);
        }

        hub.RecordFrameTime("Direct3D 11", 16.5, 2.0, 8.5, 3.0, 1.5, gpuFrameMs: 12.25);
        var d3dSnap = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        Assert.Equal("Direct3D11", d3dSnap.FrameTimes.BackendName);

        var loadStage = d3dSnap.LoadingTimes.Stages.Single(static s => s.Stage == nameof(PerformanceLoadStage.ObjectLoad));
        var stats = loadStage.Stats;
        Assert.Equal(sampleCount, stats.Count);
        Assert.Equal(0.01, stats.MinMs, precision: 6);
        Assert.Equal(100.0, stats.MaxMs, precision: 6);
        Assert.Equal(last, stats.LastMs, precision: 6);
        Assert.Equal(sum / sampleCount, stats.MeanMs, precision: 4);
        Assert.True(stats.MinMs <= stats.P50Ms, $"Expected Min <= P50, got {stats.MinMs} > {stats.P50Ms}");
        Assert.True(stats.P50Ms <= stats.P95Ms, $"Expected P50 <= P95, got {stats.P50Ms} > {stats.P95Ms}");
        Assert.True(stats.P95Ms <= stats.P99Ms, $"Expected P95 <= P99, got {stats.P95Ms} > {stats.P99Ms}");
        Assert.True(stats.P99Ms <= stats.MaxMs, $"Expected P99 <= Max, got {stats.P99Ms} > {stats.MaxMs}");

        hub.RecordFrameTime(@"C:\Users\alice\SecretGPU", 20.0);
        var unknownSnap = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        Assert.True(unknownSnap.FrameTimes.IsAvailable);
        Assert.Equal("Unknown", unknownSnap.FrameTimes.BackendName);
        Assert.Equal(2L, unknownSnap.FrameTimes.TotalFrameMs.Count);
    }

    [Fact]
    public void ActiveOperations_ExactCountsAndCleanupOnIsolatedHub()
    {
        var hub = new PerformanceMetricsHub();
        using var detailed = hub.BeginDetailedSession();

        using (hub.BeginOperationScope(PerformanceOperationKind.Export))
        {
            var activeSnap = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
            Assert.Equal(1, activeSnap.ActiveOperations.TotalActive);
            var exportOp = Assert.Single(activeSnap.ActiveOperations.ByKind);
            Assert.Equal(nameof(PerformanceOperationKind.Export), exportOp.Kind);
            Assert.Equal(1, exportOp.ActiveCount);
        }

        var idleSnap = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        Assert.Equal(0, idleSnap.ActiveOperations.TotalActive);
        Assert.Empty(idleSnap.ActiveOperations.ByKind);
    }

    [Fact]
    public void AllMetricDomains_PopulateAccuratelyFromRealFixtureViaUseCasesAndSampler()
    {
        string fixtureDir = Path.Combine(UnityFixtureCorpus.Root, "2022.3", "player-mono");
        Assert.True(Directory.Exists(fixtureDir), $"Fixture directory missing: {fixtureDir}");

        var hub = PerformanceMetricsHub.Default;
        var beforeBase = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        int exportActiveBefore = beforeBase.ActiveOperations.ByKind
            .FirstOrDefault(static e => e.Kind == nameof(PerformanceOperationKind.Export))?.ActiveCount ?? 0;

        using var detailed = hub.BeginDetailedSession();
        using var tracker = new MemoryBudgetTracker(MemoryBudgetPolicy.Default);
        Assert.True(tracker.TryAcquire(8L * MiB, MemoryBudgetCategory.Textures, out var budgetLease, WorkPriority.Interactive));
        using var coordinator = new AdaptiveMemoryCoordinator(tracker);
        using var manager = new AssetsManager { LazyLoading = true };
        using var stubCache = new StubCacheParticipant(
            name: "perf-diag-test-cache",
            category: CacheCategory.Metadata,
            tier: CacheStorageTier.Memory,
            metrics: new CacheMetricsSnapshot(
                Hits: 12,
                Misses: 3,
                Evictions: 1,
                ResidentBytes: 4096,
                PersistedBytes: 1024,
                ReclaimedBytes: 512,
                EstimatedTimeSavedMs: 5.5,
                TotalRebuildTimeMs: 1.2,
                InvalidEntries: 0),
            projectMetrics: new Dictionary<string, CacheProjectMetricsSnapshot>(StringComparer.Ordinal)
            {
                [@"C:\Users\alice\SecretGame\private_bundle.unity3d"] = new CacheProjectMetricsSnapshot(
                    ProjectKey: @"C:\Users\alice\SecretGame\private_bundle.unity3d",
                    Hits: 12,
                    Misses: 3,
                    ResidentBytes: 4096,
                    PersistedBytes: 1024)
            });
        using var cacheLease = CacheCoordinatorRegistry.Default.Register(stubCache);

        using var budgetLeaseScope = budgetLease;
        using var workloadScope = GlobalWorkloadCoordinator.Default.AcquireLease(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Interactive));

        var scan = ProjectScanner.ScanFolder(fixtureDir);
        Assert.True(scan.TotalFiles > 0);

        manager.LoadFolder(fixtureDir);
        hub.RecordExportDuration(PerformanceExportStage.Convert, 3.25, items: 1);
        hub.RecordExportDuration(PerformanceExportStage.Write, 1.75, items: 1);
        hub.RecordExportDuration(PerformanceExportStage.TotalExport, 5.0, items: 0);
        hub.RecordFrameTime("Direct3D 11", 12.5, 1.0, 6.0, 2.0, 1.0, gpuFrameMs: 9.5);

        using var emptyGpuHub = new GpuMemoryTelemetryHub();
        using var sampler = new PerformanceDiagnosticsSampler(
            sessionsProvider: () => new[]
            {
                new PerformanceSessionMetricsSource(
                    manager,
                    manager.ProjectIndex?.Arena,
                    SqliteIndexCache: null)
            },
            adaptiveMemoryProvider: () => coordinator,
            memoryBudgetProvider: () => tracker,
            gpuTelemetryHubProvider: () => emptyGpuHub,
            metricsHub: hub);

        var useCases = new PerformanceDiagnosticsUseCases();
        var captureContext = new PerformanceDiagnosticsCaptureContext
        {
            IncludeProcessOsProbes = true,
            ActiveProjectCount = 1,
            ConcurrentOperationCount = 1,
            MemoryCoordinatorRef = new WeakReference<AdaptiveMemoryCoordinator>(coordinator),
            MemoryBudgetTrackerRef = new WeakReference<MemoryBudgetTracker>(tracker),
            AssetsManagerRef = new WeakReference<AssetsManager>(manager),
            Hub = hub
        };

        PerformanceMetricSnapshot ucSnapshot;
        PerformanceMetricSnapshot samplerSnapshot;
        using (hub.BeginOperationScope(PerformanceOperationKind.Export))
        {
            ucSnapshot = useCases.CaptureSnapshot(captureContext);
            samplerSnapshot = sampler.CaptureSnapshot(includeOsProbes: true);
        }

        AssertAllCoreDomains(ucSnapshot, beforeBase, exportActiveBefore);
        AssertAllCoreDomains(samplerSnapshot, beforeBase, exportActiveBefore);

        var afterExportScope = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        int exportActiveAfter = afterExportScope.ActiveOperations.ByKind
            .FirstOrDefault(static e => e.Kind == nameof(PerformanceOperationKind.Export))?.ActiveCount ?? 0;
        Assert.Equal(exportActiveBefore, exportActiveAfter);

        using var populatedGpuHub = new GpuMemoryTelemetryHub();
        var now = DateTimeOffset.UtcNow;
        var mockGpu = new StubPreviewDevice
        {
            BackendName = "Direct3D 11",
            BackendKind = ShaderPreviewBackendKind.Direct3D11,
            Budget = new GpuMemoryBudgetInfo(
                GpuBackendKind.Direct3D11,
                "Direct3D 11",
                "Synthetic Adapter",
                0xABCD_1234L,
                GpuMemoryArchitecture.Discrete,
                true,
                "DXGI",
                LocalBudgetBytes: 4L * GiB,
                LocalUsageBytes: 1L * GiB,
                DedicatedVideoMemoryBytes: 4L * GiB,
                NonLocalBudgetBytes: 2L * GiB,
                NonLocalUsageBytes: 256L * MiB,
                SharedSystemMemoryBytes: 2L * GiB,
                SystemRamOverlapBytes: 0L,
                CapturedUtc: now),
            Categories = new GpuMemoryCategoryBreakdown(TexturesBytes: 64L * MiB, VertexBuffersBytes: 16L * MiB),
            Fragmentation = default
        };
        using var gpuReg = populatedGpuHub.RegisterDevice("mock-dx11", mockGpu);
        using var gpuSampler = new PerformanceDiagnosticsSampler(
            gpuTelemetryHubProvider: () => populatedGpuHub,
            metricsHub: hub);

        var gpuSnap = gpuSampler.CaptureSnapshot(includeOsProbes: true);
        Assert.True(gpuSnap.Vram.IsAvailable);
        Assert.Equal("Direct3D11", gpuSnap.Vram.BackendName);
        Assert.Equal(1L * GiB, gpuSnap.Vram.DedicatedUsedBytes);
        Assert.Equal(4L * GiB, gpuSnap.Vram.DedicatedBudgetBytes);
        Assert.Equal(256L * MiB, gpuSnap.Vram.SharedHostBytes);
        Assert.Contains(gpuSnap.Vram.Categories, static c => c.Category == nameof(GpuMemoryCategory.Textures) && c.Bytes == 64L * MiB);

        var ucGpuSnap = useCases.CaptureSnapshot(new PerformanceDiagnosticsCaptureContext
        {
            IncludeProcessOsProbes = true,
            GpuTelemetryProvider = () => populatedGpuHub.CaptureAggregatedReport(),
            Hub = hub
        });
        Assert.True(ucGpuSnap.Vram.IsAvailable);
        Assert.Equal("Direct3D11", ucGpuSnap.Vram.BackendName);
        Assert.Equal(1L * GiB, ucGpuSnap.Vram.DedicatedUsedBytes);
    }

    [Fact]
    public void ViewModel_DoesNotCreateTimersOrPollWhenInactive_AndLocalizesWithoutJargon()
    {
        var hub = new PerformanceMetricsHub();
        int timerCreates = 0;
        int timerDisposes = 0;
        int providerPolls = 0;
        int sessionPolls = 0;
        int gpuPolls = 0;
        int memoryPolls = 0;
        int thumbPolls = 0;
        Action? capturedTimerCallback = null;

        var spyProvider = new SpyMetricProvider(() => Interlocked.Increment(ref providerPolls));
        using var spyProviderLease = hub.RegisterProvider(spyProvider);

        using var sampler = new PerformanceDiagnosticsSampler(
            sessionsProvider: () =>
            {
                Interlocked.Increment(ref sessionPolls);
                return Array.Empty<PerformanceSessionMetricsSource>();
            },
            adaptiveMemoryProvider: () =>
            {
                Interlocked.Increment(ref memoryPolls);
                return null;
            },
            gpuTelemetryHubProvider: () =>
            {
                Interlocked.Increment(ref gpuPolls);
                return null;
            },
            pendingThumbnailWritesProvider: () =>
            {
                Interlocked.Increment(ref thumbPolls);
                return 0;
            },
            metricsHub: hub);

        var localization = new LocalizationService("en-US");
        var vm = new PerformanceDiagnosticsViewModel(sampler, localization, ownsSampler: false, dispatchToUi: static a => a());

        Assert.Equal(0, timerCreates);
        Assert.Equal(0, providerPolls);
        Assert.Equal(0, sessionPolls);
        Assert.Equal(0, gpuPolls);
        Assert.Equal(0, memoryPolls);
        Assert.Equal(0, thumbPolls);
        Assert.False(vm.IsDetailedCollectionEnabled);
        Assert.False(vm.IsAutoRefreshActive);

        IDisposable TimerFactory(TimeSpan interval, Action tick)
        {
            Interlocked.Increment(ref timerCreates);
            capturedTimerCallback = tick;
            return new CallbackDisposable(() => Interlocked.Increment(ref timerDisposes));
        }

        vm.Activate(TimerFactory, enableDetailedCollectionOnOpen: false);
        Assert.Equal(0, timerCreates);
        Assert.False(vm.IsAutoRefreshActive);
        Assert.False(vm.IsDetailedCollectionEnabled);
        Assert.False(hub.IsDetailedCollectionEnabled);

        vm.IsDetailedCollectionEnabled = true;
        Assert.Equal(1, timerCreates);
        Assert.Equal(0, timerDisposes);
        Assert.True(vm.IsAutoRefreshActive);
        Assert.True(vm.IsDetailedCollectionEnabled);
        Assert.True(hub.IsDetailedCollectionEnabled);

        vm.Deactivate();
        Assert.Equal(1, timerDisposes);
        Assert.False(vm.IsAutoRefreshActive);
        Assert.False(vm.IsDetailedCollectionEnabled);
        Assert.False(hub.IsDetailedCollectionEnabled);

        vm.Dispose();

        int providerPollsAfterDispose = Volatile.Read(ref providerPolls);
        int sessionPollsAfterDispose = Volatile.Read(ref sessionPolls);
        int gpuPollsAfterDispose = Volatile.Read(ref gpuPolls);
        int memoryPollsAfterDispose = Volatile.Read(ref memoryPolls);
        int thumbPollsAfterDispose = Volatile.Read(ref thumbPolls);

        vm.TriggerBackgroundRefresh(includeOsProbes: true);
        vm.RefreshSnapshot(includeOsProbes: true);
        capturedTimerCallback?.Invoke();
        Thread.Sleep(50);

        Assert.Equal(providerPollsAfterDispose, Volatile.Read(ref providerPolls));
        Assert.Equal(sessionPollsAfterDispose, Volatile.Read(ref sessionPolls));
        Assert.Equal(gpuPollsAfterDispose, Volatile.Read(ref gpuPolls));
        Assert.Equal(memoryPollsAfterDispose, Volatile.Read(ref memoryPolls));
        Assert.Equal(thumbPollsAfterDispose, Volatile.Read(ref thumbPolls));

        var enKeys = localization.GetRegisteredKeys("en-US")
            .Where(static k => k.StartsWith("PerfDiag.", StringComparison.Ordinal))
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToArray();
        var ptKeys = localization.GetRegisteredKeys("pt-BR")
            .Where(static k => k.StartsWith("PerfDiag.", StringComparison.Ordinal))
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(enKeys);
        Assert.Equal(enKeys, ptKeys);

        var jargonRegex = new Regex(@"\b(LRU|SQLite|Backpressure)\b", RegexOptions.IgnoreCase);
        foreach (string culture in new[] { "en-US", "pt-BR" })
        {
            var loc = new LocalizationService(culture);
            foreach (string key in enKeys)
            {
                string value = loc.GetString(key);
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty localization value for {culture}:{key}");
                Assert.DoesNotMatch(jargonRegex, value);
            }
        }
    }

    [Fact]
    public void ExportCompareSanitizationAndCliReports_ProtectPrivacyAndKeepFullSchema()
    {
        string fixtureDir = Path.Combine(UnityFixtureCorpus.Root, "2022.3", "player-mono");
        const string privateProjectKey = @"C:\Users\alice\SecretGame\private_bundle.unity3d";
        const string privateUnixPath = "/home/alice/myproj/level9.assets";
        const string privateUncPath = @"\\corp\share\secret.ab";
        const string privateFrameName = @"C:\Users\alice\PrivateAsset_Texture";
        const string privateSecretPayload = "payload-secret-bytes";
        const string privateToken = "token=abc123";

        var hub = new PerformanceMetricsHub();
        using var detailed = hub.BeginDetailedSession();
        hub.RecordIoRead(4096, 4);
        hub.RecordIoWrite(2048, 2);
        hub.RecordIoSeek(1);
        hub.RecordLoadDuration(PerformanceLoadStage.Scan, 5.0);
        hub.RecordLoadDuration(PerformanceLoadStage.ObjectLoad, 12.0);
        hub.RecordLoadDuration(PerformanceLoadStage.TotalProjectOpen, 17.0);
        hub.RecordExportDuration(PerformanceExportStage.Convert, 8.0, items: 2);
        hub.RecordExportDuration(PerformanceExportStage.Write, 4.0, items: 2);
        hub.RecordExportDuration(PerformanceExportStage.TotalExport, 12.0, items: 0);
        hub.RecordFrameTime(privateFrameName, 16.0, 2.0, 8.0, 3.0, 1.0, gpuFrameMs: 11.0);

        using var stubCache = new StubCacheParticipant(
            name: "privacy-test-cache",
            category: CacheCategory.DecompressedBundle,
            tier: CacheStorageTier.Memory,
            metrics: new CacheMetricsSnapshot(Hits: 5, Misses: 1, ResidentBytes: 2048, PersistedBytes: 512),
            projectMetrics: new Dictionary<string, CacheProjectMetricsSnapshot>(StringComparer.Ordinal)
            {
                [privateProjectKey] = new CacheProjectMetricsSnapshot(
                    ProjectKey: privateProjectKey,
                    Hits: 5,
                    Misses: 1,
                    ResidentBytes: 2048,
                    PersistedBytes: 512)
            });
        using var cacheLease = CacheCoordinatorRegistry.Default.Register(stubCache);

        var useCases = new PerformanceDiagnosticsUseCases();
        var baselineReport = useCases.BuildRegressionReport(
            "1.0.0-test",
            new PerformanceDiagnosticsCaptureContext
            {
                IncludeProcessOsProbes = true,
                Hub = hub
            });

        string baselinePath = Path.Combine(_tempDir, "perf-baseline.json");
        useCases.ExportRegressionReport(baselineReport, baselinePath);
        Assert.True(PerformanceReportExporter.TryLoadFromFile(baselinePath, out var loadedBaseline, out string? loadError), loadError);
        Assert.NotNull(loadedBaseline);
        Assert.Equal(PerformanceRegressionReport.CurrentSchemaVersion, loadedBaseline!.SchemaVersion);
        Assert.True(loadedBaseline.IsSanitized);
        Assert.Equal("Unknown", loadedBaseline.Metrics.FrameTimes.BackendName);

        hub.RecordIoRead(8192, 8);
        hub.RecordLoadDuration(PerformanceLoadStage.Scan, 9.0);
        var currentReport = useCases.BuildRegressionReport(
            "1.0.0-test",
            new PerformanceDiagnosticsCaptureContext
            {
                IncludeProcessOsProbes = true,
                Hub = hub
            });

        var comparison = useCases.CompareReports(loadedBaseline, currentReport);
        Assert.NotEmpty(comparison.Deltas);
        var readDelta = comparison.Deltas.Single(static d => d.Metric == "io.readBytes");
        Assert.Equal(8192.0, readDelta.Delta);
        string comparisonJson = PerformanceReportExporter.ToJson(comparison);
        AssertNoSensitiveTokens(comparisonJson, fixtureDir);

        string baselineJson = File.ReadAllText(baselinePath, Encoding.UTF8);
        string currentJson = PerformanceReportExporter.ToJson(currentReport);
        string currentText = PerformanceReportExporter.FormatPlainTextSummary(currentReport);
        AssertHasAllReportDomains(baselineJson);
        AssertNoSensitiveTokens(baselineJson, fixtureDir);
        AssertNoSensitiveTokens(currentJson, fixtureDir);
        AssertNoSensitiveTokens(currentText, fixtureDir);

        var diagReport = DiagnosticReportUseCases.BuildReport(
            new DiagnosticReportInput
            {
                AppVersion = "1.0.0-test",
                SourceLogFile = privateProjectKey,
                ErrorEntries = new[]
                {
                    new SanitizedDiagnosticErrorEntry(
                        DateTimeOffset.UtcNow,
                        "TestSource",
                        "Error",
                        $"Failed reading {privateUnixPath} with {privateToken} and {privateSecretPayload}",
                        $"Unc={privateUncPath} Frame={privateFrameName}")
                },
                PerformanceMetrics = currentReport
            },
            DiagnosticSanitizationOptions.CreateDefault(extraSensitiveTokens: new[] { privateSecretPayload, privateProjectKey }));

        string diagJson = diagReport.ToJson(indented: true);
        string diagText = DiagnosticReportUseCases.FormatPlainText(diagReport);
        Assert.Contains("\"performanceMetrics\"", diagJson, StringComparison.Ordinal);
        Assert.Contains("AssetStudio Performance Report", diagText, StringComparison.Ordinal);
        using (var attachedDoc = JsonDocument.Parse(diagJson))
        {
            Assert.Equal("<PATH>/private_bundle.unity3d", attachedDoc.RootElement.GetProperty("sourceLogFile").GetString());
            string attachedPerfJson = attachedDoc.RootElement.GetProperty("performanceMetrics").GetRawText();
            AssertHasAllReportDomains(attachedPerfJson);
            AssertNoSensitiveTokens(attachedPerfJson, fixtureDir);
        }
        int perfTextIdx = diagText.IndexOf("AssetStudio Performance Report", StringComparison.Ordinal);
        Assert.True(perfTextIdx >= 0);
        AssertNoSensitiveTokens(diagText[perfTextIdx..], fixtureDir);
        Assert.Contains("<PATH>/PrivateAsset_Texture", diagJson, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", diagJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretGame", diagJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("myproj", diagJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("corp", diagJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payload-secret-bytes", diagJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", diagJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", diagText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretGame", diagText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("myproj", diagText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("corp", diagText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payload-secret-bytes", diagText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", diagText, StringComparison.OrdinalIgnoreCase);

        using var taskCenter = new TaskCenterService(maxConcurrency: 2);
        using (var taskHandle = taskCenter.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Loading,
            Title = $"Opening {privateUnixPath}",
            Detail = $"Reading {privateUncPath} from {privateProjectKey}",
            OperationKind = "Load",
            ProjectKey = privateUnixPath,
            ProjectRootPath = @"C:\Users\alice\SecretGame",
            StartImmediately = false
        }))
        {
            taskHandle.Complete($"Finished {privateUncPath}");
        }

        string taskReport = taskCenter.BuildDiagnosticsReport(new LocalizationService("en-US"));
        Assert.DoesNotContain("alice", taskReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretGame", taskReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private_bundle", taskReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("myproj", taskReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("corp", taskReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateUnixPath, taskReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateUncPath, taskReport, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateProjectKey, taskReport, StringComparison.OrdinalIgnoreCase);

        string cliDllPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.CLI.dll");
        Assert.True(File.Exists(cliDllPath), $"AssetStudio.CLI.dll not found at {cliDllPath}");

        var perfStdout = RunCli(cliDllPath, "perf-report", "--stdout");
        Assert.True(perfStdout.ExitCode == CliRunner.ExitSuccess, $"perf-report --stdout failed: {perfStdout.Stderr}");
        AssertHasAllReportDomains(perfStdout.Stdout);
        AssertNoSensitiveTokens(perfStdout.Stdout, fixtureDir);

        string cliBaselineFile = Path.Combine(_tempDir, "cli-perf-baseline.json");
        var perfFile = RunCli(cliDllPath, "perf-report", "--output", cliBaselineFile);
        Assert.True(perfFile.ExitCode == CliRunner.ExitSuccess, $"perf-report --output failed: {perfFile.Stderr}");
        Assert.True(File.Exists(cliBaselineFile));
        string cliBaselineJson = File.ReadAllText(cliBaselineFile, Encoding.UTF8);
        AssertHasAllReportDomains(cliBaselineJson);
        AssertNoSensitiveTokens(cliBaselineJson, fixtureDir);

        var perfCompare = RunCli(cliDllPath, "perf-report", "--compare", cliBaselineFile, "--stdout");
        Assert.True(perfCompare.ExitCode == CliRunner.ExitSuccess, $"perf-report --compare failed: {perfCompare.Stderr}");
        using (var compareDoc = JsonDocument.Parse(perfCompare.Stdout))
        {
            Assert.True(compareDoc.RootElement.TryGetProperty("deltas", out var deltasEl));
            Assert.Equal(JsonValueKind.Array, deltasEl.ValueKind);
            Assert.True(deltasEl.GetArrayLength() > 0);
        }
        AssertNoSensitiveTokens(perfCompare.Stdout, fixtureDir);

        var diagCli = RunCli(cliDllPath, "diagnostics-report", "--include-perf", "--stdout");
        Assert.True(diagCli.ExitCode == CliRunner.ExitSuccess, $"diagnostics-report --include-perf failed: {diagCli.Stderr}");
        using (var diagDoc = JsonDocument.Parse(diagCli.Stdout))
        {
            Assert.True(diagDoc.RootElement.TryGetProperty("performanceMetrics", out var perfEl));
            Assert.Equal(JsonValueKind.Object, perfEl.ValueKind);
            Assert.True(perfEl.TryGetProperty("metrics", out _));
        }
        AssertNoSensitiveTokens(diagCli.Stdout, fixtureDir);

        string scanPerfFile = Path.Combine(_tempDir, "cli-scan-perf.json");
        var scanCli = RunCli(cliDllPath, "scan", fixtureDir, "--format", "json", "--perf-report", scanPerfFile);
        Assert.True(scanCli.ExitCode == CliRunner.ExitSuccess, $"scan --perf-report failed: {scanCli.Stderr}");
        Assert.True(File.Exists(scanPerfFile));
        string scanPerfJson = File.ReadAllText(scanPerfFile, Encoding.UTF8);
        AssertHasAllReportDomains(scanPerfJson);
        AssertNoSensitiveTokens(scanPerfJson, fixtureDir);
        using (var scanPerfDoc = JsonDocument.Parse(scanPerfJson))
        {
            Assert.True(scanPerfDoc.RootElement.GetProperty("detailedCollectionEnabled").GetBoolean());
            Assert.True(scanPerfDoc.RootElement.GetProperty("isSanitized").GetBoolean());
        }
    }

    [Fact]
    public void DiagnosticsModules_ContainZeroNetworkOrTelemetryReferences()
    {
        string[] forbiddenTypeNames =
        {
            "System.Net.Http.HttpClient",
            "System.Net.WebClient",
            "System.Net.HttpWebRequest",
            "System.Net.Sockets.Socket",
            "System.Net.Sockets.TcpClient",
            "System.Net.Sockets.UdpClient"
        };

        var targets = new (string AssemblyFile, Func<TypeDefinition, bool> Predicate)[]
        {
            ("AssetStudio.dll", static t => t.Namespace.StartsWith("AssetStudio.Performance", StringComparison.Ordinal)),
            ("AssetStudio.UseCases.dll", static t => t.FullName.Contains("PerformanceDiagnosticsUseCases", StringComparison.Ordinal)),
            ("AssetStudio.Avalonia.dll", static t =>
                t.FullName.Contains("PerformanceDiagnosticsSampler", StringComparison.Ordinal)
                || t.FullName.Contains("PerformanceDiagnosticsViewModel", StringComparison.Ordinal)),
            ("AssetStudio.CLI.dll", static t =>
                t.FullName.Contains("CliPerformanceDiagnostics", StringComparison.Ordinal)
                || t.FullName.Contains("CliDiagnosticReportCommands", StringComparison.Ordinal))
        };

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(AppContext.BaseDirectory);
        var readerParams = new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = false };

        var violations = new List<string>();
        int inspectedTypes = 0;

        foreach (var (assemblyFile, predicate) in targets)
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, assemblyFile);
            Assert.True(File.Exists(dllPath), $"Assembly missing: {dllPath}");

            using var assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParams);
            foreach (var topType in assembly.MainModule.Types)
            {
                foreach (var type in EnumerateTypes(topType))
                {
                    if (!predicate(type))
                    {
                        continue;
                    }

                    inspectedTypes++;
                    foreach (string reference in CollectTypeReferences(type))
                    {
                        for (int i = 0; i < forbiddenTypeNames.Length; i++)
                        {
                            string forbidden = forbiddenTypeNames[i];
                            if (reference.Equals(forbidden, StringComparison.Ordinal)
                                || reference.StartsWith(forbidden + "<", StringComparison.Ordinal)
                                || reference.StartsWith(forbidden + "/", StringComparison.Ordinal))
                            {
                                violations.Add($"{assemblyFile}:{type.FullName} -> {reference}");
                            }
                        }
                    }
                }
            }
        }

        Assert.True(inspectedTypes >= 10, $"Expected to inspect at least 10 diagnostic types, found {inspectedTypes}.");
        Assert.True(
            violations.Count == 0,
            $"Forbidden network/telemetry references found:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    private void AssertNoSensitiveTokens(string payload, string fixtureDir)
    {
        string[] forbidden =
        {
            "alice",
            "SecretGame",
            "private_bundle",
            "level9.assets",
            "corp",
            "PrivateAsset_Texture",
            "payload-secret-bytes",
            "abc123",
            Environment.UserName,
            Environment.MachineName,
            _tempDir,
            fixtureDir,
            _tempDir.Replace('\\', '/'),
            fixtureDir.Replace('\\', '/')
        };

        for (int i = 0; i < forbidden.Length; i++)
        {
            string token = forbidden[i];
            if (string.IsNullOrEmpty(token))
            {
                continue;
            }

            Assert.DoesNotContain(token, payload, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AssertHasAllReportDomains(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("schemaVersion", out _));
        Assert.True(root.TryGetProperty("isSanitized", out var sanitized));
        Assert.True(sanitized.GetBoolean());

        var metrics = root.GetProperty("metrics");
        string[] requiredProperties =
        {
            "ram",
            "vram",
            "memoryPressure",
            "budgetsByCategory",
            "objects",
            "residentResources",
            "fileHandles",
            "ioActivity",
            "queues",
            "activeOperations",
            "caches",
            "loadingTimes",
            "exportTimes",
            "frameTimes"
        };

        for (int i = 0; i < requiredProperties.Length; i++)
        {
            Assert.True(
                metrics.TryGetProperty(requiredProperties[i], out _),
                $"Missing metrics property '{requiredProperties[i]}'.");
        }

        var objects = metrics.GetProperty("objects");
        Assert.True(objects.TryGetProperty("materializedAvailable", out _));
        Assert.True(objects.TryGetProperty("indexedAvailable", out _));
    }

    private static void AssertAllCoreDomains(
        PerformanceMetricSnapshot snapshot,
        PerformanceMetricSnapshot beforeBase,
        int exportActiveBefore)
    {
        Assert.True(snapshot.DetailedCollectionEnabled);

        Assert.True(snapshot.Ram.IsAvailable);
        Assert.True(snapshot.Ram.WorkingSetBytes > 0);
        Assert.True(snapshot.Ram.ManagedHeapBytes > 0);

        Assert.False(snapshot.Vram.IsAvailable);

        Assert.True(snapshot.MemoryPressure.IsAvailable);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.MemoryPressure.Level));
        Assert.True(snapshot.MemoryPressure.MemoryLoadPercent >= 0.0);

        Assert.NotEmpty(snapshot.BudgetsByCategory);
        Assert.Contains(snapshot.BudgetsByCategory, static b => b.Category == nameof(MemoryBudgetCategory.Textures) && b.ReservedBytes >= 8L * MiB);

        Assert.True(snapshot.Objects.MaterializedAvailable);
        Assert.True(snapshot.Objects.ActiveMaterializedObjects >= 0);
        Assert.True(snapshot.Objects.IndexedAvailable);

        Assert.True(snapshot.ResidentResources.BlockStreamCachedBytes >= 0);
        Assert.Contains(snapshot.ResidentResources.ByCategory, static c => c.Category == nameof(CacheCategory.Metadata));

        Assert.True(snapshot.FileHandles.IsProcessOsHandleCountAvailable);
        Assert.True(snapshot.FileHandles.ProcessOsHandleCount > 0);
        Assert.True(snapshot.FileHandles.PooledOpenHandles >= 0);
        Assert.True(snapshot.FileHandles.PooledRegisteredEntries >= 0);

        Assert.True(snapshot.IoActivity.IsDetailedActive);
        Assert.True(snapshot.IoActivity.ReadOps > beforeBase.IoActivity.ReadOps);
        Assert.True(snapshot.IoActivity.ReadBytes > beforeBase.IoActivity.ReadBytes);

        Assert.NotEmpty(snapshot.Queues.Lanes);
        Assert.True(snapshot.Queues.SqlitePendingSemanticWrites >= 0);
        Assert.True(snapshot.Queues.SqlitePendingPreviewWrites >= 0);
        Assert.True(snapshot.Queues.ThumbnailPendingWrites >= 0);
        Assert.True(snapshot.Queues.ExportPipelineInFlightBytes >= 0);

        Assert.True(snapshot.ActiveOperations.TotalActive >= 1);
        var activeExport = snapshot.ActiveOperations.ByKind.Single(static e => e.Kind == nameof(PerformanceOperationKind.Export));
        Assert.True(activeExport.ActiveCount >= exportActiveBefore + 1);

        Assert.True(snapshot.Caches.TotalHits >= 12);
        Assert.True(snapshot.Caches.TotalMisses >= 3);
        Assert.Contains(snapshot.Caches.Categories, static c => c.Category == nameof(CacheCategory.Metadata) && c.Hits >= 12 && c.Misses >= 3);

        Assert.True(snapshot.LoadingTimes.IsDetailedActive);
        Assert.True(snapshot.LoadingTimes.Stages.Single(static s => s.Stage == nameof(PerformanceLoadStage.Scan)).Stats.Count > 0);
        Assert.True(snapshot.LoadingTimes.Stages.Single(static s => s.Stage == nameof(PerformanceLoadStage.ObjectLoad)).Stats.Count > 0);
        Assert.True(snapshot.LoadingTimes.Stages.Single(static s => s.Stage == nameof(PerformanceLoadStage.TotalProjectOpen)).Stats.Count > 0);

        Assert.True(snapshot.ExportTimes.IsDetailedActive);
        Assert.True(snapshot.ExportTimes.Stages.Single(static s => s.Stage == nameof(PerformanceExportStage.Convert)).Stats.Count > 0);
        Assert.True(snapshot.ExportTimes.Stages.Single(static s => s.Stage == nameof(PerformanceExportStage.Write)).Stats.Count > 0);
        Assert.True(snapshot.ExportTimes.Stages.Single(static s => s.Stage == nameof(PerformanceExportStage.TotalExport)).Stats.Count > 0);

        Assert.True(snapshot.FrameTimes.IsAvailable);
        Assert.Equal("Direct3D11", snapshot.FrameTimes.BackendName);
        Assert.True(snapshot.FrameTimes.TotalFrameMs.Count > 0);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string cliDllPath, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(cliDllPath);
        for (int i = 0; i < args.Length; i++)
        {
            psi.ArgumentList.Add(args[i]);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private static IEnumerable<TypeDefinition> EnumerateTypes(TypeDefinition type)
    {
        yield return type;
        foreach (var nested in type.NestedTypes)
        {
            foreach (var inner in EnumerateTypes(nested))
            {
                yield return inner;
            }
        }
    }

    private static List<string> CollectTypeReferences(TypeDefinition type)
    {
        var refs = new List<string>();
        AddTypeRef(type.BaseType, refs);
        foreach (var iface in type.Interfaces)
        {
            AddTypeRef(iface.InterfaceType, refs);
        }
        foreach (var field in type.Fields)
        {
            AddTypeRef(field.FieldType, refs);
        }
        foreach (var prop in type.Properties)
        {
            AddTypeRef(prop.PropertyType, refs);
        }
        foreach (var method in type.Methods)
        {
            AddTypeRef(method.ReturnType, refs);
            foreach (var param in method.Parameters)
            {
                AddTypeRef(param.ParameterType, refs);
            }
            if (!method.HasBody)
            {
                continue;
            }
            foreach (var variable in method.Body.Variables)
            {
                AddTypeRef(variable.VariableType, refs);
            }
            foreach (var inst in method.Body.Instructions)
            {
                if (inst.Operand is TypeReference typeRef)
                {
                    AddTypeRef(typeRef, refs);
                }
                else if (inst.Operand is MethodReference methodRef)
                {
                    AddTypeRef(methodRef.DeclaringType, refs);
                    AddTypeRef(methodRef.ReturnType, refs);
                }
                else if (inst.Operand is FieldReference fieldRef)
                {
                    AddTypeRef(fieldRef.DeclaringType, refs);
                    AddTypeRef(fieldRef.FieldType, refs);
                }
            }
        }
        return refs;
    }

    private static void AddTypeRef(TypeReference? typeRef, List<string> refs)
    {
        if (typeRef == null)
        {
            return;
        }

        refs.Add(typeRef.FullName);
        if (typeRef is GenericInstanceType git)
        {
            foreach (var arg in git.GenericArguments)
            {
                AddTypeRef(arg, refs);
            }
        }
        else if (typeRef is TypeSpecification spec)
        {
            AddTypeRef(spec.ElementType, refs);
        }
    }

    private sealed class CallbackDisposable : IDisposable
    {
        private Action? _onDispose;

        public CallbackDisposable(Action onDispose)
        {
            _onDispose = onDispose;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _onDispose, null)?.Invoke();
        }
    }

    private sealed class SpyMetricProvider : IPerformanceMetricProvider
    {
        private readonly Action _onPopulate;

        public SpyMetricProvider(Action onPopulate)
        {
            _onPopulate = onPopulate;
        }

        public void Populate(PerformanceMetricSnapshotBuilder builder)
        {
            _onPopulate();
        }
    }

    private sealed class StubCacheParticipant : ICacheParticipant, ICacheProjectMetricsProvider, IDisposable
    {
        private readonly CacheMetricsSnapshot _metrics;
        private readonly IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> _projectMetrics;

        public StubCacheParticipant(
            string name,
            CacheCategory category,
            CacheStorageTier tier,
            CacheMetricsSnapshot metrics,
            IReadOnlyDictionary<string, CacheProjectMetricsSnapshot>? projectMetrics)
        {
            Name = name;
            Category = category;
            Tier = tier;
            _metrics = metrics;
            _projectMetrics = projectMetrics ?? new Dictionary<string, CacheProjectMetricsSnapshot>(0, StringComparer.Ordinal);
        }

        public string Name { get; }
        public CacheCategory Category { get; }
        public CacheStorageTier Tier { get; }

        public CacheMetricsSnapshot CaptureMetrics() => _metrics;
        public IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> CaptureProjectMetrics() => _projectMetrics;
        public int InvalidateBySource(string sourceKey) => 0;
        public int InvalidateByProject(string projectKey) => 0;
        public long TrimToFraction(double retainFraction) => 0;
        public void Dispose() { }
    }

    private sealed class StubPreviewDevice : IShaderPreviewDevice
    {
        public string BackendName { get; init; } = "MockGpu";
        public ShaderPreviewBackendKind BackendKind { get; init; } = ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; init; } = new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: true);
        public GpuMemoryBudgetInfo Budget { get; set; }
        public GpuMemoryCategoryBreakdown Categories { get; set; }
        public GpuFragmentationMetrics Fragmentation { get; set; }

        public IDisposable EnterContextScope() => new CallbackDisposable(static () => { });
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => default;
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => default;
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => default;
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => default;
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => default;
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => default;
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => default;
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, System.Numerics.Vector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => Array.Empty<byte>();
        public GpuMemoryBudgetInfo QueryMemoryBudget() => Budget;
        public GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics() => Categories;
        public PreviewMemoryMetrics CaptureMemoryMetrics() => Categories.ToPreviewMemoryMetrics();
        public GpuFragmentationMetrics QueryFragmentationMetrics() => Fragmentation;
        public GpuMemoryTrimResult TrimUnusedMemory(GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Idle) => default;
        public void Dispose() { }
    }
}
