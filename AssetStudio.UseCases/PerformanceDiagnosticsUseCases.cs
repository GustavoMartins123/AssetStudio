#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio.BatchExport;
using AssetStudio.Caching;
using AssetStudio.Indexing;
using AssetStudio.Performance;
using AssetStudio.Scheduling;

namespace AssetStudio.UseCases;

/// <summary>
/// Optional non-owning runtime references and host callbacks supplied when capturing a
/// privacy-safe performance snapshot on demand.
/// </summary>
public sealed class PerformanceDiagnosticsCaptureContext
{
    public bool IncludeProcessOsProbes { get; init; } = true;
    public int ActiveProjectCount { get; init; }
    public int ConcurrentOperationCount { get; init; }
    public long SemanticEdgeCount { get; init; }

    public WeakReference<AdaptiveMemoryCoordinator>? MemoryCoordinatorRef { get; init; }
    public WeakReference<MemoryBudgetTracker>? MemoryBudgetTrackerRef { get; init; }
    public ConsolidatedMemoryLedger? MemoryLedger { get; init; }
    public ISystemMemorySensor? MemorySensor { get; init; }
    public Func<GpuAggregatedMemoryReport?>? GpuTelemetryProvider { get; init; }

    public Func<PerformanceFileHandlesSnapshot?>? FileHandlePoolProvider { get; init; }
    public Func<long>? BlockStreamCachedBytesProvider { get; init; }
    public Func<(long DecompressedBlockReads, long DecompressedBytes, long DirectZeroCopyReadBytes)>? BlockIoProvider { get; init; }
    public Func<(long MemoryHits, long DiskHits, long DiskMisses, long Invalidations)>? ShaderCacheProvider { get; init; }
    public Func<(long InFlightBytes, long PeakInFlightBytes, long BackpressureWaits)>? ExportPipelineProvider { get; init; }
    public Func<IReadOnlyList<PerformanceOperationCountEntry>>? ActiveOperationCountsProvider { get; init; }

    public PerformanceObjectCountsSnapshot? PreCapturedObjects { get; init; }
    public WeakReference<AssetsManager>? AssetsManagerRef { get; init; }
    public WeakReference<SQLiteProjectIndexCache>? SqliteCacheRef { get; init; }
    public WeakReference<PersistentThumbnailCache>? ThumbnailCacheRef { get; init; }

    public PerformanceMetricsHub? Hub { get; init; }
    public CacheCoordinatorRegistry? CacheRegistry { get; init; }
    public WeakReference<GlobalWorkloadCoordinator>? WorkloadCoordinatorRef { get; init; }

    public static PerformanceObjectCountsSnapshot CaptureObjectCounts(
        AssetsManager manager,
        long semanticEdgeCount = 0)
    {
        ArgumentNullException.ThrowIfNull(manager);

        long materializedCount = manager.GetMaterializedObjectCount();
        long lruCount = manager.LruCache.Count;
        long decodeCount = manager.MaterializationDecodeCount;
        long coalescedCount = manager.CoalescedMaterializationCount;

        var arena = manager.ProjectIndex?.Arena;
        bool indexedAvailable = arena != null;
        long indexedObjects = arena?.Count ?? 0;
        long originCount = arena?.OriginCount ?? 0;
        long internedStrings = arena?.InternedStringCount ?? 0;

        return new PerformanceObjectCountsSnapshot(
            MaterializedAvailable: true,
            ActiveMaterializedObjects: materializedCount,
            LruCachedObjects: lruCount,
            MaterializationDecodeCount: decodeCount,
            CoalescedMaterializationCount: coalescedCount,
            IndexedAvailable: indexedAvailable,
            IndexedObjects: indexedObjects,
            OriginCount: originCount,
            InternedStringCount: internedStrings,
            SemanticEdgeCount: Math.Max(0, semanticEdgeCount));
    }
}

/// <summary>
/// Stateless facade that gathers on-demand, privacy-safe performance metrics across core
/// subsystems without spawning background timers or retaining local paths, filenames,
/// project keys, or asset contents.
/// </summary>
public sealed class PerformanceDiagnosticsUseCases
{
    public PerformanceMetricSnapshot CaptureSnapshot(PerformanceDiagnosticsCaptureContext? context = null)
    {
        var hub = context?.Hub ?? PerformanceMetricsHub.Default;
        bool includeOsProbes = context?.IncludeProcessOsProbes ?? true;

        var baseSnapshot = hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: includeOsProbes));
        if (context is null)
        {
            return MergeDefaults(baseSnapshot, includeOsProbes);
        }

        AdaptiveMemoryCoordinator? coordinator = TryGetTarget(context.MemoryCoordinatorRef);
        AssetsManager? assetsManager = TryGetTarget(context.AssetsManagerRef);
        MemoryBudgetTracker? tracker = TryGetTarget(context.MemoryBudgetTrackerRef) ?? coordinator?.Tracker ?? assetsManager?.MemoryBudget;
        ConsolidatedMemoryLedger? ledger = context.MemoryLedger ?? coordinator?.Ledger;
        GlobalWorkloadCoordinator? workload = TryGetTarget(context.WorkloadCoordinatorRef) ?? GlobalWorkloadCoordinator.Default;
        CacheCoordinatorRegistry cacheRegistry = context.CacheRegistry ?? CacheCoordinatorRegistry.Default;
        SQLiteProjectIndexCache? sqliteCache = TryGetTarget(context.SqliteCacheRef);
        PersistentThumbnailCache? thumbnailCache = TryGetTarget(context.ThumbnailCacheRef);

        GpuAggregatedMemoryReport? gpuReport = null;
        if (context.GpuTelemetryProvider != null)
        {
            try
            {
                gpuReport = context.GpuTelemetryProvider();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        int activeProjects = context.ActiveProjectCount > 0
            ? context.ActiveProjectCount
            : coordinator?.ActiveProjectCount ?? 0;
        int concurrentOperations = Math.Max(0, context.ConcurrentOperationCount);

        SystemMemoryTelemetry? sysTelemetry = null;
        if (context.MemorySensor != null && (includeOsProbes || gpuReport != null))
        {
            try
            {
                sysTelemetry = context.MemorySensor.Capture(
                    activeProjects,
                    concurrentOperations,
                    tempSpillDirectory: null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
        else if (context.MemorySensor is null && includeOsProbes)
        {
            sysTelemetry = SafeCaptureDefaultSystemMemoryTelemetry(activeProjects, concurrentOperations);
        }

        PerformanceMetricSnapshotBuilder? coreBuilder = null;
        if (context.FileHandlePoolProvider is null
            || context.BlockStreamCachedBytesProvider is null
            || context.BlockIoProvider is null)
        {
            coreBuilder = CaptureCoreRuntimeBuilder();
        }

        PerformanceRamSnapshot ram = BuildRamSnapshot(baseSnapshot.Ram, sysTelemetry);
        PerformanceVramSnapshot vram = BuildVramSnapshot(baseSnapshot.Vram, gpuReport);
        CoordinatorTelemetrySnapshot? workloadSnapshot = SafeCaptureWorkloadSnapshot(workload);
        MemoryBudgetSnapshot? budgetSnapshot = SafeCaptureBudgetSnapshot(tracker);
        ConsolidatedMemorySnapshot? consolidatedSnapshot = SafeBuildConsolidatedSnapshot(coordinator, ledger, budgetSnapshot, sysTelemetry);

        PerformanceMemoryPressureSnapshot pressure = BuildPressureSnapshot(
            baseSnapshot.MemoryPressure,
            coordinator,
            workloadSnapshot,
            sysTelemetry);

        IReadOnlyList<PerformanceCategoryBudgetEntry> budgets = BuildCategoryBudgets(
            baseSnapshot.BudgetsByCategory,
            budgetSnapshot,
            consolidatedSnapshot);

        PerformanceObjectCountsSnapshot objects = BuildObjectCounts(
            baseSnapshot.Objects,
            context.PreCapturedObjects,
            assetsManager,
            context.SemanticEdgeCount);

        GlobalCacheTelemetrySnapshot cacheSnapshot = cacheRegistry.CaptureGlobalSnapshot();
        long defaultBlockStreamBytes = Math.Max(
            baseSnapshot.ResidentResources.BlockStreamCachedBytes,
            coreBuilder?.BlockStreamCachedBytes ?? 0L);
        long blockStreamCachedBytes = SafeInvokeLong(context.BlockStreamCachedBytesProvider, defaultBlockStreamBytes);
        PerformanceCachesSnapshot caches = BuildCachesSnapshot(baseSnapshot.Caches, cacheSnapshot, context.ShaderCacheProvider);
        PerformanceResidentResourcesSnapshot resident = BuildResidentResourcesSnapshot(
            baseSnapshot.ResidentResources,
            consolidatedSnapshot,
            cacheSnapshot,
            blockStreamCachedBytes,
            vram);

        PerformanceFileHandlesSnapshot handles = BuildFileHandlesSnapshot(
            baseSnapshot.FileHandles,
            context.FileHandlePoolProvider,
            coreBuilder);
        PerformanceIoActivitySnapshot io = BuildIoActivitySnapshot(
            baseSnapshot.IoActivity,
            context.BlockIoProvider,
            coreBuilder);
        PerformanceQueuesSnapshot queues = BuildQueuesSnapshot(
            baseSnapshot.Queues,
            workloadSnapshot,
            sqliteCache,
            thumbnailCache,
            context.ExportPipelineProvider);
        PerformanceActiveOperationsSnapshot activeOps = BuildActiveOperationsSnapshot(
            baseSnapshot.ActiveOperations,
            context.ActiveOperationCountsProvider);

        return new PerformanceMetricSnapshot(
            CapturedUtc: baseSnapshot.CapturedUtc,
            DetailedCollectionEnabled: baseSnapshot.DetailedCollectionEnabled,
            Ram: ram,
            Vram: vram,
            MemoryPressure: pressure,
            BudgetsByCategory: budgets,
            Objects: objects,
            ResidentResources: resident,
            FileHandles: handles,
            IoActivity: io,
            Queues: queues,
            ActiveOperations: activeOps,
            Caches: caches,
            LoadingTimes: baseSnapshot.LoadingTimes,
            ExportTimes: baseSnapshot.ExportTimes,
            FrameTimes: baseSnapshot.FrameTimes);
    }

    public PerformanceRegressionReport BuildRegressionReport(
        string appVersion,
        PerformanceDiagnosticsCaptureContext? context = null)
    {
        var snapshot = CaptureSnapshot(context);
        return PerformanceReportExporter.CreateReport(snapshot, appVersion);
    }

    public void ExportRegressionReport(PerformanceRegressionReport report, string outputPath)
    {
        PerformanceReportExporter.ExportToFile(report, outputPath);
    }

    public PerformanceRegressionComparison CompareReports(
        PerformanceRegressionReport baseline,
        PerformanceRegressionReport current)
    {
        return PerformanceReportExporter.Compare(baseline, current);
    }

    public PerformanceRegressionComparison CompareReportFiles(string baselinePath, string currentPath)
    {
        if (!TryCompareReportFiles(baselinePath, currentPath, out var comparison, out string? error) || comparison is null)
        {
            throw new InvalidDataException(error ?? "Unable to compare performance reports.");
        }

        return comparison;
    }

    public bool TryCompareReportFiles(
        string baselinePath,
        string currentPath,
        out PerformanceRegressionComparison? comparison,
        out string? error)
    {
        comparison = null;
        if (!PerformanceReportExporter.TryLoadFromFile(baselinePath, out var baseline, out string? baseError) || baseline is null)
        {
            error = $"Failed to load baseline report: {baseError ?? "unknown error"}";
            return false;
        }

        if (!PerformanceReportExporter.TryLoadFromFile(currentPath, out var current, out string? currError) || current is null)
        {
            error = $"Failed to load current report: {currError ?? "unknown error"}";
            return false;
        }

        comparison = PerformanceReportExporter.Compare(baseline, current);
        error = null;
        return true;
    }

    private static PerformanceMetricSnapshot MergeDefaults(PerformanceMetricSnapshot baseSnapshot, bool includeOsProbes)
    {
        CoordinatorTelemetrySnapshot? workloadSnapshot = SafeCaptureWorkloadSnapshot(GlobalWorkloadCoordinator.Default);
        GlobalCacheTelemetrySnapshot cacheSnapshot = CacheCoordinatorRegistry.Default.CaptureGlobalSnapshot();
        PerformanceMetricSnapshotBuilder coreBuilder = CaptureCoreRuntimeBuilder();
        SystemMemoryTelemetry? sysTelemetry = includeOsProbes
            ? SafeCaptureDefaultSystemMemoryTelemetry(activeProjectCount: 0, concurrentOperationCount: 0)
            : null;

        PerformanceRamSnapshot ram = BuildRamSnapshot(baseSnapshot.Ram, sysTelemetry);
        PerformanceMemoryPressureSnapshot pressure = BuildPressureSnapshot(
            baseSnapshot.MemoryPressure,
            coordinator: null,
            workloadSnapshot,
            sysTelemetry);
        PerformanceCachesSnapshot caches = BuildCachesSnapshot(baseSnapshot.Caches, cacheSnapshot, shaderCacheProvider: null);
        PerformanceResidentResourcesSnapshot resident = BuildResidentResourcesSnapshot(
            baseSnapshot.ResidentResources,
            consolidatedSnapshot: null,
            cacheSnapshot,
            Math.Max(baseSnapshot.ResidentResources.BlockStreamCachedBytes, coreBuilder.BlockStreamCachedBytes),
            baseSnapshot.Vram);
        PerformanceFileHandlesSnapshot handles = BuildFileHandlesSnapshot(
            baseSnapshot.FileHandles,
            provider: null,
            coreBuilder);
        PerformanceIoActivitySnapshot io = BuildIoActivitySnapshot(
            baseSnapshot.IoActivity,
            blockIoProvider: null,
            coreBuilder);
        PerformanceQueuesSnapshot queues = BuildQueuesSnapshot(
            baseSnapshot.Queues,
            workloadSnapshot,
            sqliteCache: null,
            thumbnailCache: null,
            exportPipelineProvider: null);

        return baseSnapshot with
        {
            Ram = ram,
            MemoryPressure = pressure,
            Caches = caches,
            ResidentResources = resident,
            FileHandles = handles,
            IoActivity = io,
            Queues = queues
        };
    }

    private static PerformanceMetricSnapshotBuilder CaptureCoreRuntimeBuilder()
    {
        var builder = new PerformanceMetricSnapshotBuilder();
        try
        {
            CorePerformanceMetricsBridge.PopulateCoreRuntimeMetrics(builder);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }

        return builder;
    }

    private static SystemMemoryTelemetry? SafeCaptureDefaultSystemMemoryTelemetry(
        int activeProjectCount,
        int concurrentOperationCount)
    {
        try
        {
            var sensor = new SystemMemorySensor();
            return sensor.Capture(
                activeProjectCount,
                concurrentOperationCount,
                tempSpillDirectory: null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static PerformanceRamSnapshot BuildRamSnapshot(
        PerformanceRamSnapshot baseRam,
        SystemMemoryTelemetry? sysTelemetry)
    {
        if (sysTelemetry is null)
        {
            return baseRam;
        }

        long workingSet = baseRam.WorkingSetBytes > 0 ? baseRam.WorkingSetBytes : Math.Max(0, sysTelemetry.ProcessWorkingSetBytes);
        long totalPhys = sysTelemetry.TotalPhysicalMemoryBytes > 0 ? sysTelemetry.TotalPhysicalMemoryBytes : baseRam.TotalPhysicalBytes;
        long availPhys = sysTelemetry.AvailablePhysicalMemoryBytes >= 0 && sysTelemetry.TotalPhysicalMemoryBytes > 0
            ? sysTelemetry.AvailablePhysicalMemoryBytes
            : baseRam.AvailablePhysicalBytes;

        return new PerformanceRamSnapshot(
            IsAvailable: baseRam.IsAvailable || workingSet > 0 || totalPhys > 0,
            WorkingSetBytes: workingSet,
            PrivateMemoryBytes: baseRam.PrivateMemoryBytes,
            ManagedHeapBytes: baseRam.ManagedHeapBytes,
            TotalPhysicalBytes: totalPhys,
            AvailablePhysicalBytes: availPhys,
            Gen0Collections: baseRam.Gen0Collections,
            Gen1Collections: baseRam.Gen1Collections,
            Gen2Collections: baseRam.Gen2Collections,
            GcPauseTimePercentage: baseRam.GcPauseTimePercentage);
    }

    private static PerformanceVramSnapshot BuildVramSnapshot(
        PerformanceVramSnapshot baseVram,
        GpuAggregatedMemoryReport? gpuReport)
    {
        if (baseVram.IsAvailable || gpuReport is null)
        {
            return baseVram;
        }

        string backendName = ResolveGpuBackendName(gpuReport.Devices);
        GpuFragmentationMetrics combinedFrag = default;
        for (int i = 0; i < gpuReport.Devices.Count; i++)
        {
            combinedFrag = combinedFrag.Combine(gpuReport.Devices[i].Fragmentation);
        }

        var categories = new List<PerformanceVramCategoryEntry>();
        foreach (GpuMemoryCategory category in GpuMemoryCategoryInfo.All)
        {
            long bytes = gpuReport.Categories.GetBytes(category);
            if (bytes > 0)
            {
                categories.Add(new PerformanceVramCategoryEntry(category.ToString(), bytes, 0));
            }
        }

        long dedicatedBudget = Math.Max(0, gpuReport.DedicatedBudgetBytes > 0
            ? gpuReport.DedicatedBudgetBytes
            : gpuReport.EffectiveBudgetBytes ?? 0);
        long dedicatedUsed = Math.Max(0, gpuReport.DedicatedUsageBytes > 0
            ? gpuReport.DedicatedUsageBytes
            : gpuReport.EffectiveUsageBytes ?? 0);

        return new PerformanceVramSnapshot(
            IsAvailable: gpuReport.Devices.Count > 0 || dedicatedBudget > 0 || dedicatedUsed > 0,
            BackendName: backendName,
            DedicatedUsedBytes: dedicatedUsed,
            DedicatedBudgetBytes: dedicatedBudget,
            SharedHostBytes: Math.Max(0, gpuReport.SharedHostUsageBytes),
            UmaAvoidedDoubleCountBytes: Math.Max(0, gpuReport.UmaOverlapAvoidedBytes),
            ResidentResourceCount: Math.Max(0, combinedFrag.DedicatedAllocationCount + combinedFrag.SlabCount),
            FragmentationRatio: combinedFrag.FragmentationRatio,
            Categories: categories.Count == 0 ? Array.Empty<PerformanceVramCategoryEntry>() : categories.ToArray());
    }

    private static string ResolveGpuBackendName(IReadOnlyList<GpuDeviceMemorySnapshot> devices)
    {
        if (devices.Count == 0)
        {
            return "None";
        }

        GpuBackendKind? single = null;
        for (int i = 0; i < devices.Count; i++)
        {
            GpuBackendKind kind = devices[i].Budget.BackendKind;
            if (single is null)
            {
                single = kind;
            }
            else if (single.Value != kind)
            {
                return "Mixed";
            }
        }

        return single?.ToString() ?? "Unknown";
    }

    private static PerformanceMemoryPressureSnapshot BuildPressureSnapshot(
        PerformanceMemoryPressureSnapshot basePressure,
        AdaptiveMemoryCoordinator? coordinator,
        CoordinatorTelemetrySnapshot? workloadSnapshot,
        SystemMemoryTelemetry? sysTelemetry)
    {
        if (basePressure.IsAvailable)
        {
            return basePressure;
        }

        if (coordinator != null)
        {
            var directives = coordinator.CurrentDirectives;
            var level = coordinator.CurrentPressureLevel;
            var recovery = coordinator.LastRecoverySummary;
            double loadPercent = sysTelemetry?.SystemMemoryLoadPercent ?? 0.0;
            double ratio = Math.Clamp(directives.EffectiveUtilizationRatio, 0.0, 1.0);
            if (ratio <= 0.0 && workloadSnapshot.HasValue)
            {
                ratio = Math.Clamp(workloadSnapshot.Value.Pressure.MemoryPressureRatio, 0.0, 1.0);
            }

            return new PerformanceMemoryPressureSnapshot(
                IsAvailable: true,
                Level: level.ToString(),
                MemoryLoadPercent: loadPercent,
                PressureRatio: ratio,
                ActiveDirectives: directives.ActiveActions == MemoryRecoveryAction.None ? string.Empty : directives.ActiveActions.ToString(),
                LastRecoveryReclaimedBytes: Math.Max(0, recovery?.TotalReclaimedBytes ?? 0));
        }

        if (workloadSnapshot.HasValue)
        {
            double pressureRatio = Math.Clamp(workloadSnapshot.Value.Pressure.MemoryPressureRatio, 0.0, 1.0);
            double loadPercent = sysTelemetry?.SystemMemoryLoadPercent ?? 0.0;
            if (loadPercent <= 0.0)
            {
                loadPercent = pressureRatio * 100.0;
            }
            if (pressureRatio <= 0.0 && loadPercent > 0.0)
            {
                pressureRatio = Math.Clamp(loadPercent / 100.0, 0.0, 1.0);
            }

            string level = InferPressureLevel(Math.Max(loadPercent, pressureRatio * 100.0));
            return new PerformanceMemoryPressureSnapshot(
                IsAvailable: true,
                Level: level,
                MemoryLoadPercent: loadPercent,
                PressureRatio: pressureRatio,
                ActiveDirectives: string.Empty,
                LastRecoveryReclaimedBytes: 0);
        }

        if (sysTelemetry != null && sysTelemetry.TotalPhysicalMemoryBytes > 0)
        {
            double loadPercent = sysTelemetry.SystemMemoryLoadPercent;
            return new PerformanceMemoryPressureSnapshot(
                IsAvailable: true,
                Level: InferPressureLevel(loadPercent),
                MemoryLoadPercent: loadPercent,
                PressureRatio: Math.Clamp(loadPercent / 100.0, 0.0, 1.0),
                ActiveDirectives: string.Empty,
                LastRecoveryReclaimedBytes: 0);
        }

        return basePressure;
    }

    private static string InferPressureLevel(double loadPercent)
    {
        if (loadPercent >= 90.0)
        {
            return nameof(MemoryPressureLevel.Critical);
        }
        if (loadPercent >= 75.0)
        {
            return nameof(MemoryPressureLevel.Elevated);
        }
        if (loadPercent >= 60.0)
        {
            return nameof(MemoryPressureLevel.Moderate);
        }
        return nameof(MemoryPressureLevel.Normal);
    }

    private static IReadOnlyList<PerformanceCategoryBudgetEntry> BuildCategoryBudgets(
        IReadOnlyList<PerformanceCategoryBudgetEntry> baseBudgets,
        MemoryBudgetSnapshot? budgetSnapshot,
        ConsolidatedMemorySnapshot? consolidatedSnapshot)
    {
        if (baseBudgets.Count > 0 || budgetSnapshot is null)
        {
            return baseBudgets;
        }

        var entries = new List<PerformanceCategoryBudgetEntry>(budgetSnapshot.CategoryUsage.Count);
        foreach (var pair in budgetSnapshot.CategoryUsage)
        {
            var usage = pair.Value;
            long retainedPool = 0;
            if (consolidatedSnapshot != null
                && consolidatedSnapshot.CategoryBreakdowns.TryGetValue(pair.Key, out var breakdown))
            {
                retainedPool = Math.Max(0, breakdown.RetainedPoolBytes);
            }

            entries.Add(new PerformanceCategoryBudgetEntry(
                Category: pair.Key.ToString(),
                ActiveLeases: Math.Max(0, usage.ActiveLeases),
                ReservedBytes: Math.Max(0, usage.CurrentReservedBytes),
                RetainedPoolBytes: retainedPool,
                PeakBytes: Math.Max(0, usage.PeakReservedBytes),
                BackpressureCount: Math.Max(0, usage.BackpressureWaits),
                DeniedCount: Math.Max(0, usage.DeniedLeases)));
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Category, b.Category));
        return entries.Count == 0 ? Array.Empty<PerformanceCategoryBudgetEntry>() : entries.ToArray();
    }

    private static PerformanceObjectCountsSnapshot BuildObjectCounts(
        PerformanceObjectCountsSnapshot baseObjects,
        PerformanceObjectCountsSnapshot? preCaptured,
        AssetsManager? assetsManager,
        long semanticEdgeCount)
    {
        PerformanceObjectCountsSnapshot? live = null;
        if (assetsManager != null)
        {
            try
            {
                live = PerformanceDiagnosticsCaptureContext.CaptureObjectCounts(assetsManager, semanticEdgeCount);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var chosen = live ?? preCaptured;
        if (chosen is null)
        {
            if (semanticEdgeCount > 0 && semanticEdgeCount != baseObjects.SemanticEdgeCount)
            {
                return baseObjects with { SemanticEdgeCount = semanticEdgeCount };
            }

            return baseObjects;
        }

        bool hasMaterialized = chosen.MaterializedAvailable || baseObjects.MaterializedAvailable;
        bool hasIndexed = chosen.IndexedAvailable || baseObjects.IndexedAvailable;
        return new PerformanceObjectCountsSnapshot(
            MaterializedAvailable: hasMaterialized,
            ActiveMaterializedObjects: chosen.MaterializedAvailable ? chosen.ActiveMaterializedObjects : baseObjects.ActiveMaterializedObjects,
            LruCachedObjects: chosen.MaterializedAvailable ? chosen.LruCachedObjects : baseObjects.LruCachedObjects,
            MaterializationDecodeCount: chosen.MaterializedAvailable ? chosen.MaterializationDecodeCount : baseObjects.MaterializationDecodeCount,
            CoalescedMaterializationCount: chosen.MaterializedAvailable ? chosen.CoalescedMaterializationCount : baseObjects.CoalescedMaterializationCount,
            IndexedAvailable: hasIndexed,
            IndexedObjects: chosen.IndexedAvailable ? chosen.IndexedObjects : baseObjects.IndexedObjects,
            OriginCount: chosen.IndexedAvailable ? chosen.OriginCount : baseObjects.OriginCount,
            InternedStringCount: chosen.InternedStringCount > 0 ? chosen.InternedStringCount : baseObjects.InternedStringCount,
            SemanticEdgeCount: Math.Max(baseObjects.SemanticEdgeCount, Math.Max(chosen.SemanticEdgeCount, semanticEdgeCount)));
    }

    private static PerformanceCachesSnapshot BuildCachesSnapshot(
        PerformanceCachesSnapshot baseCaches,
        GlobalCacheTelemetrySnapshot cacheSnapshot,
        Func<(long MemoryHits, long DiskHits, long DiskMisses, long Invalidations)>? shaderCacheProvider)
    {
        long shaderMemHits = baseCaches.ShaderMemoryHits;
        long shaderDiskHits = baseCaches.ShaderDiskHits;
        long shaderDiskMisses = baseCaches.ShaderDiskMisses;
        long shaderInvalidations = baseCaches.ShaderInvalidations;

        if (shaderCacheProvider != null)
        {
            try
            {
                var shaderStats = shaderCacheProvider();
                shaderMemHits = Math.Max(shaderMemHits, shaderStats.MemoryHits);
                shaderDiskHits = Math.Max(shaderDiskHits, shaderStats.DiskHits);
                shaderDiskMisses = Math.Max(shaderDiskMisses, shaderStats.DiskMisses);
                shaderInvalidations = Math.Max(shaderInvalidations, shaderStats.Invalidations);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        if (baseCaches.Categories.Count > 0)
        {
            return baseCaches with
            {
                ShaderMemoryHits = shaderMemHits,
                ShaderDiskHits = shaderDiskHits,
                ShaderDiskMisses = shaderDiskMisses,
                ShaderInvalidations = shaderInvalidations
            };
        }

        // Aggregate strictly by CacheCategory enum name; never include per-project keys.
        var categories = new List<PerformanceCacheCategorySnapshot>(cacheSnapshot.ByCategory.Count);
        long totalHits = 0;
        long totalMisses = 0;
        long totalEvictions = 0;

        foreach (var pair in cacheSnapshot.ByCategory)
        {
            var m = pair.Value;
            totalHits += m.Hits;
            totalMisses += m.Misses;
            totalEvictions += m.Evictions;
            categories.Add(new PerformanceCacheCategorySnapshot(
                Category: pair.Key.ToString(),
                Hits: m.Hits,
                Misses: m.Misses,
                HitRatio: m.HitRatio,
                Evictions: m.Evictions,
                ResidentBytes: m.ResidentBytes,
                PersistedBytes: m.PersistedBytes,
                ReclaimedBytes: m.ReclaimedBytes,
                SavedMs: m.EstimatedTimeSavedMs,
                RebuildMs: m.TotalRebuildTimeMs,
                InvalidEntries: m.InvalidEntries));
        }

        categories.Sort(static (a, b) => string.CompareOrdinal(a.Category, b.Category));
        double overallHitRatio = totalHits + totalMisses > 0
            ? (double)totalHits / (totalHits + totalMisses)
            : 0.0;

        return new PerformanceCachesSnapshot(
            TotalHits: totalHits,
            TotalMisses: totalMisses,
            OverallHitRatio: overallHitRatio,
            TotalEvictions: totalEvictions,
            ShaderMemoryHits: shaderMemHits,
            ShaderDiskHits: shaderDiskHits,
            ShaderDiskMisses: shaderDiskMisses,
            ShaderInvalidations: shaderInvalidations,
            Categories: categories.Count == 0 ? Array.Empty<PerformanceCacheCategorySnapshot>() : categories.ToArray());
    }

    private static PerformanceResidentResourcesSnapshot BuildResidentResourcesSnapshot(
        PerformanceResidentResourcesSnapshot baseResident,
        ConsolidatedMemorySnapshot? consolidatedSnapshot,
        GlobalCacheTelemetrySnapshot cacheSnapshot,
        long blockStreamCachedBytes,
        PerformanceVramSnapshot vram)
    {
        long totalResident = baseResident.TotalResidentBytes > 0 ? baseResident.TotalResidentBytes : cacheSnapshot.ResidentBytes;
        long totalPersisted = baseResident.TotalPersistedBytes > 0 ? baseResident.TotalPersistedBytes : cacheSnapshot.PersistedBytes;
        long trackedCount = baseResident.TrackedResourceCount > 0 ? baseResident.TrackedResourceCount : (consolidatedSnapshot?.TrackedResourceCount ?? 0);
        long pinnedCount = baseResident.PinnedResourceCount > 0 ? baseResident.PinnedResourceCount : (consolidatedSnapshot?.PinnedResourceCount ?? 0);
        long gpuCount = baseResident.GpuResidentCount > 0 ? baseResident.GpuResidentCount : vram.ResidentResourceCount;
        long gpuBytes = baseResident.GpuResidentBytes > 0 ? baseResident.GpuResidentBytes : vram.DedicatedUsedBytes;

        IReadOnlyList<PerformanceResidentCategoryEntry> byCategory = baseResident.ByCategory;
        if (byCategory.Count == 0 && cacheSnapshot.ByCategory.Count > 0)
        {
            var entries = new List<PerformanceResidentCategoryEntry>(cacheSnapshot.ByCategory.Count);
            foreach (var pair in cacheSnapshot.ByCategory)
            {
                if (pair.Value.ResidentBytes > 0 || pair.Value.PersistedBytes > 0)
                {
                    entries.Add(new PerformanceResidentCategoryEntry(
                        pair.Key.ToString(),
                        pair.Value.ResidentBytes,
                        pair.Value.PersistedBytes));
                }
            }

            entries.Sort(static (a, b) => string.CompareOrdinal(a.Category, b.Category));
            if (entries.Count > 0)
            {
                byCategory = entries.ToArray();
            }
        }

        return new PerformanceResidentResourcesSnapshot(
            TotalResidentBytes: Math.Max(0, totalResident),
            TotalPersistedBytes: Math.Max(0, totalPersisted),
            TrackedResourceCount: Math.Max(0, trackedCount),
            PinnedResourceCount: Math.Max(0, pinnedCount),
            BlockStreamCachedBytes: Math.Max(0, blockStreamCachedBytes),
            GpuResidentCount: Math.Max(0, gpuCount),
            GpuResidentBytes: Math.Max(0, gpuBytes),
            ByCategory: byCategory);
    }

    private static PerformanceFileHandlesSnapshot BuildFileHandlesSnapshot(
        PerformanceFileHandlesSnapshot baseHandles,
        Func<PerformanceFileHandlesSnapshot?>? provider,
        PerformanceMetricSnapshotBuilder? coreDefaults)
    {
        if (provider is null)
        {
            if (coreDefaults is null)
            {
                return baseHandles;
            }

            return baseHandles with
            {
                PooledOpenHandles = Math.Max(baseHandles.PooledOpenHandles, Math.Max(0, coreDefaults.PooledOpenHandles)),
                PooledRegisteredEntries = Math.Max(baseHandles.PooledRegisteredEntries, Math.Max(0, coreDefaults.PooledRegisteredEntries)),
                PoolEvictionCount = Math.Max(baseHandles.PoolEvictionCount, Math.Max(0L, coreDefaults.PoolEvictionCount)),
                PoolReopenCount = Math.Max(baseHandles.PoolReopenCount, Math.Max(0L, coreDefaults.PoolReopenCount))
            };
        }

        try
        {
            var supplied = provider();
            if (supplied is null)
            {
                return baseHandles;
            }

            bool osAvailable = supplied.IsProcessOsHandleCountAvailable || baseHandles.IsProcessOsHandleCountAvailable;
            int osCount = supplied.IsProcessOsHandleCountAvailable ? supplied.ProcessOsHandleCount : baseHandles.ProcessOsHandleCount;
            return new PerformanceFileHandlesSnapshot(
                PooledOpenHandles: Math.Max(0, supplied.PooledOpenHandles),
                PooledRegisteredEntries: Math.Max(0, supplied.PooledRegisteredEntries),
                PoolEvictionCount: Math.Max(0, supplied.PoolEvictionCount),
                PoolReopenCount: Math.Max(0, supplied.PoolReopenCount),
                SqliteReadConnectionsOpened: Math.Max(0, supplied.SqliteReadConnectionsOpened),
                SqliteReadPoolHits: Math.Max(0, supplied.SqliteReadPoolHits),
                IsProcessOsHandleCountAvailable: osAvailable,
                ProcessOsHandleCount: osCount);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return baseHandles;
        }
    }

    private static PerformanceIoActivitySnapshot BuildIoActivitySnapshot(
        PerformanceIoActivitySnapshot baseIo,
        Func<(long DecompressedBlockReads, long DecompressedBytes, long DirectZeroCopyReadBytes)>? blockIoProvider,
        PerformanceMetricSnapshotBuilder? coreDefaults)
    {
        if (blockIoProvider is null)
        {
            if (coreDefaults is null)
            {
                return baseIo;
            }

            return baseIo with
            {
                DecompressedBlockReads = Math.Max(baseIo.DecompressedBlockReads, Math.Max(0L, coreDefaults.DecompressedBlockReads)),
                DecompressedBytes = Math.Max(baseIo.DecompressedBytes, Math.Max(0L, coreDefaults.DecompressedBytes)),
                DirectZeroCopyReadBytes = Math.Max(baseIo.DirectZeroCopyReadBytes, Math.Max(0L, coreDefaults.DirectZeroCopyReadBytes))
            };
        }

        try
        {
            var blockStats = blockIoProvider();
            return baseIo with
            {
                DecompressedBlockReads = Math.Max(baseIo.DecompressedBlockReads, Math.Max(0, blockStats.DecompressedBlockReads)),
                DecompressedBytes = Math.Max(baseIo.DecompressedBytes, Math.Max(0, blockStats.DecompressedBytes)),
                DirectZeroCopyReadBytes = Math.Max(baseIo.DirectZeroCopyReadBytes, Math.Max(0, blockStats.DirectZeroCopyReadBytes))
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return baseIo;
        }
    }

    private static PerformanceQueuesSnapshot BuildQueuesSnapshot(
        PerformanceQueuesSnapshot baseQueues,
        CoordinatorTelemetrySnapshot? workloadSnapshot,
        SQLiteProjectIndexCache? sqliteCache,
        PersistentThumbnailCache? thumbnailCache,
        Func<(long InFlightBytes, long PeakInFlightBytes, long BackpressureWaits)>? exportPipelineProvider)
    {
        int globalWorkers = baseQueues.GlobalActiveWorkers;
        IReadOnlyList<PerformanceQueueLaneSnapshot> lanes = baseQueues.Lanes;

        if (workloadSnapshot.HasValue && lanes.Count == 0)
        {
            globalWorkers = Math.Max(globalWorkers, workloadSnapshot.Value.GlobalActiveWorkers);
            var laneList = new List<PerformanceQueueLaneSnapshot>(workloadSnapshot.Value.Lanes.Count);
            foreach (var pair in workloadSnapshot.Value.Lanes)
            {
                var lane = pair.Value;
                laneList.Add(new PerformanceQueueLaneSnapshot(
                    LaneName: pair.Key.ToString(),
                    ActiveCount: Math.Max(0, lane.ActiveCount),
                    QueuedInteractive: Math.Max(0, lane.QueuedInteractiveCount),
                    QueuedNormal: Math.Max(0, lane.QueuedNormalCount),
                    QueuedBackground: Math.Max(0, lane.QueuedBackgroundCount),
                    ObservedLatencyMs: lane.ObservedLatencyMs,
                    TotalAcquired: Math.Max(0, lane.TotalAcquired),
                    TotalCancelled: Math.Max(0, lane.TotalCancelled)));
            }

            laneList.Sort(static (a, b) => string.CompareOrdinal(a.LaneName, b.LaneName));
            lanes = laneList.Count == 0 ? Array.Empty<PerformanceQueueLaneSnapshot>() : laneList.ToArray();
        }

        int sqliteSemantic = baseQueues.SqlitePendingSemanticWrites;
        int sqlitePreview = baseQueues.SqlitePendingPreviewWrites;
        long sqlitePreviewBytes = baseQueues.SqlitePendingPreviewBytes;
        if (sqliteCache != null)
        {
            try
            {
                sqliteSemantic = Math.Max(0, sqliteCache.PendingLazySemanticWriteCount);
                sqlitePreview = Math.Max(0, sqliteCache.PendingPreviewWriteCount);
                sqlitePreviewBytes = Math.Max(0, sqliteCache.PendingPreviewQueuedBytes);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        int thumbPending = baseQueues.ThumbnailPendingWrites;
        if (thumbnailCache != null)
        {
            try
            {
                thumbPending = Math.Max(0, thumbnailCache.PendingWriteCount);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        long exportInFlight = baseQueues.ExportPipelineInFlightBytes;
        long exportPeak = baseQueues.ExportPipelinePeakInFlightBytes;
        long exportWaits = baseQueues.ExportPipelineBackpressureWaits;
        if (exportPipelineProvider != null)
        {
            try
            {
                var pipeline = exportPipelineProvider();
                exportInFlight = Math.Max(exportInFlight, Math.Max(0, pipeline.InFlightBytes));
                exportPeak = Math.Max(exportPeak, Math.Max(0, pipeline.PeakInFlightBytes));
                exportWaits = Math.Max(exportWaits, Math.Max(0, pipeline.BackpressureWaits));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
        else
        {
            try
            {
                var pipeline = BatchExportEngine.GetGlobalPipelineTelemetry();
                exportInFlight = Math.Max(exportInFlight, Math.Max(0, pipeline.InFlightBytes));
                exportPeak = Math.Max(exportPeak, Math.Max(0, pipeline.PeakInFlightBytes));
                exportWaits = Math.Max(exportWaits, Math.Max(0, pipeline.BackpressureWaits));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        return new PerformanceQueuesSnapshot(
            GlobalActiveWorkers: Math.Max(0, globalWorkers),
            Lanes: lanes,
            SqlitePendingSemanticWrites: sqliteSemantic,
            SqlitePendingPreviewWrites: sqlitePreview,
            SqlitePendingPreviewBytes: sqlitePreviewBytes,
            ThumbnailPendingWrites: thumbPending,
            ExportPipelineInFlightBytes: exportInFlight,
            ExportPipelinePeakInFlightBytes: exportPeak,
            ExportPipelineBackpressureWaits: exportWaits);
    }

    private static PerformanceActiveOperationsSnapshot BuildActiveOperationsSnapshot(
        PerformanceActiveOperationsSnapshot baseOps,
        Func<IReadOnlyList<PerformanceOperationCountEntry>>? provider)
    {
        if (provider is null)
        {
            return baseOps;
        }

        try
        {
            var extra = provider();
            if (extra is null || extra.Count == 0)
            {
                return baseOps;
            }

            var merged = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < baseOps.ByKind.Count; i++)
            {
                var e = baseOps.ByKind[i];
                if (e.ActiveCount > 0 && !string.IsNullOrEmpty(e.Kind))
                {
                    merged[e.Kind] = e.ActiveCount;
                }
            }

            for (int i = 0; i < extra.Count; i++)
            {
                var e = extra[i];
                if (e.ActiveCount > 0 && !string.IsNullOrEmpty(e.Kind))
                {
                    merged[e.Kind] = merged.TryGetValue(e.Kind, out int current)
                        ? current + e.ActiveCount
                        : e.ActiveCount;
                }
            }

            var list = new List<PerformanceOperationCountEntry>(merged.Count);
            int total = 0;
            foreach (var kv in merged)
            {
                total += kv.Value;
                list.Add(new PerformanceOperationCountEntry(kv.Key, kv.Value));
            }

            list.Sort(static (a, b) => string.CompareOrdinal(a.Kind, b.Kind));
            return new PerformanceActiveOperationsSnapshot(total, list.Count == 0 ? Array.Empty<PerformanceOperationCountEntry>() : list.ToArray());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return baseOps;
        }
    }

    private static T? TryGetTarget<T>(WeakReference<T>? reference) where T : class
    {
        if (reference != null && reference.TryGetTarget(out T? target))
        {
            return target;
        }

        return null;
    }

    private static long SafeInvokeLong(Func<long>? provider, long fallback)
    {
        if (provider is null)
        {
            return fallback;
        }

        try
        {
            return provider();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return fallback;
        }
    }

    private static CoordinatorTelemetrySnapshot? SafeCaptureWorkloadSnapshot(GlobalWorkloadCoordinator? coordinator)
    {
        if (coordinator is null)
        {
            return null;
        }

        try
        {
            return coordinator.GetTelemetrySnapshot();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static MemoryBudgetSnapshot? SafeCaptureBudgetSnapshot(MemoryBudgetTracker? tracker)
    {
        if (tracker is null)
        {
            return null;
        }

        try
        {
            return tracker.GetSnapshot();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static ConsolidatedMemorySnapshot? SafeBuildConsolidatedSnapshot(
        AdaptiveMemoryCoordinator? coordinator,
        ConsolidatedMemoryLedger? ledger,
        MemoryBudgetSnapshot? budgetSnapshot,
        SystemMemoryTelemetry? sysTelemetry)
    {
        if (coordinator != null)
        {
            try
            {
                return coordinator.GetConsolidatedSnapshot();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        if (ledger != null && budgetSnapshot != null && sysTelemetry != null)
        {
            try
            {
                var directives = new MemoryAdaptiveDirectives(
                    PressureLevel: MemoryPressureLevel.Normal,
                    ActiveActions: MemoryRecoveryAction.None,
                    ParallelismScale: 1.0,
                    PrefetchScale: 1.0,
                    AllowSpeculativeOperations: true,
                    ShouldSpillTemporaryBuffersToDisk: false,
                    SuspendSecondaryTasks: false,
                    DeferUnnecessaryMaterializations: false,
                    EffectiveAdaptiveBudgetBytes: budgetSnapshot.EffectiveMaxTotalMemoryBytes,
                    EffectiveUtilizationRatio: 0.0,
                    EvaluatedUtc: DateTimeOffset.UtcNow);
                return ledger.BuildSnapshot(budgetSnapshot, sysTelemetry, directives);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        return null;
    }
}
