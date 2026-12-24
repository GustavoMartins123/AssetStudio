#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.BatchExport;
using AssetStudio.Caching;
using AssetStudio.Indexing;
using AssetStudio.Performance;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

public sealed class PerformanceSessionMetricsSource
{
    private readonly WeakReference<AssetsManager>? _assetsManagerRef;
    private readonly WeakReference<SQLiteProjectIndexCache>? _sqliteIndexCacheRef;
    private readonly WeakReference<PersistentThumbnailCache>? _thumbnailCacheRef;

    public PerformanceSessionMetricsSource(
        AssetsManager? AssetsManager,
        AssetIndexArena? IndexArena,
        SQLiteProjectIndexCache? SqliteIndexCache,
        PersistentThumbnailCache? ThumbnailCache = null)
    {
        _assetsManagerRef = AssetsManager != null ? new WeakReference<AssetsManager>(AssetsManager) : null;
        this.IndexArena = IndexArena;
        _sqliteIndexCacheRef = SqliteIndexCache != null ? new WeakReference<SQLiteProjectIndexCache>(SqliteIndexCache) : null;
        _thumbnailCacheRef = ThumbnailCache != null ? new WeakReference<PersistentThumbnailCache>(ThumbnailCache) : null;
    }

    public AssetsManager? AssetsManager =>
        _assetsManagerRef != null && _assetsManagerRef.TryGetTarget(out var value) ? value : null;

    public AssetIndexArena? IndexArena { get; }

    public SQLiteProjectIndexCache? SqliteIndexCache =>
        _sqliteIndexCacheRef != null && _sqliteIndexCacheRef.TryGetTarget(out var value) ? value : null;

    public PersistentThumbnailCache? ThumbnailCache =>
        _thumbnailCacheRef != null && _thumbnailCacheRef.TryGetTarget(out var value) ? value : null;
}

public sealed class PerformanceDiagnosticsSampler : IDisposable
{
    private readonly Func<IReadOnlyList<PerformanceSessionMetricsSource>>? _sessionsProvider;
    private readonly Func<AdaptiveMemoryCoordinator?>? _adaptiveMemoryProvider;
    private readonly Func<MemoryBudgetTracker?>? _memoryBudgetProvider;
    private readonly Func<GpuMemoryTelemetryHub?>? _gpuTelemetryHubProvider;
    private readonly Func<SharedPreviewDevicePool?>? _sharedDevicePoolProvider;
    private readonly Func<int>? _pendingThumbnailWritesProvider;
    private readonly TaskCenterService? _taskCenter;
    private readonly PerformanceMetricsHub _hub;
    private readonly HubProviderAdapter _providerAdapter;
    private readonly object _registrationLock = new();
    private IDisposable? _hubRegistrationLease;
    private int _activeRegistrationCount;
    private int _disposed;

    internal PerformanceDiagnosticsSampler(
        Func<IReadOnlyList<PerformanceSessionMetricsSource>>? sessionsProvider = null,
        Func<AdaptiveMemoryCoordinator?>? adaptiveMemoryProvider = null,
        Func<MemoryBudgetTracker?>? memoryBudgetProvider = null,
        Func<GpuMemoryTelemetryHub?>? gpuTelemetryHubProvider = null,
        Func<SharedPreviewDevicePool?>? sharedDevicePoolProvider = null,
        Func<int>? pendingThumbnailWritesProvider = null,
        TaskCenterService? taskCenter = null,
        PerformanceMetricsHub? metricsHub = null)
    {
        _sessionsProvider = sessionsProvider;
        _adaptiveMemoryProvider = adaptiveMemoryProvider;
        _memoryBudgetProvider = memoryBudgetProvider;
        _gpuTelemetryHubProvider = gpuTelemetryHubProvider;
        _sharedDevicePoolProvider = sharedDevicePoolProvider;
        _pendingThumbnailWritesProvider = pendingThumbnailWritesProvider;
        _taskCenter = taskCenter;
        _hub = metricsHub ?? PerformanceMetricsHub.Default;
        _providerAdapter = new HubProviderAdapter(this);
    }

    public PerformanceMetricsHub MetricsHub => _hub;

    public IDisposable AcquireHubProviderRegistration()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return NoopDisposable.Instance;
        }

        lock (_registrationLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return NoopDisposable.Instance;
            }

            _activeRegistrationCount++;
            if (_hubRegistrationLease == null)
            {
                _hubRegistrationLease = _hub.RegisterProvider(_providerAdapter);
            }
        }

        return new RegistrationLease(this);
    }

    public PerformanceMetricSnapshot CaptureSnapshot(bool includeOsProbes = true)
    {
        bool isRegisteredOnHub;
        lock (_registrationLock)
        {
            isRegisteredOnHub = _activeRegistrationCount > 0 && _hubRegistrationLease != null;
        }

        if (isRegisteredOnHub)
        {
            var snapshot = _hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: includeOsProbes));
            if (includeOsProbes && (!snapshot.Ram.IsAvailable || !snapshot.FileHandles.IsProcessOsHandleCountAvailable))
            {
                return SupplementMissingOsProbes(snapshot);
            }

            return snapshot;
        }

        var baseSnapshot = _hub.CaptureSnapshot(new PerformanceSnapshotRequest(IncludeProcessOsProbes: false));
        var builder = CreateBuilderFromHubSnapshot(baseSnapshot);
        PopulateExternalDomains(builder, includeOsProbes);
        return builder.Build(DateTimeOffset.UtcNow, baseSnapshot.DetailedCollectionEnabled);
    }

    public PerformanceRegressionReport BuildRegressionReport(string appVersion, bool includeOsProbes = true)
    {
        var snapshot = CaptureSnapshot(includeOsProbes);
        return PerformanceReportExporter.CreateReport(snapshot, appVersion);
    }

    public void ExportRegressionReport(string outputPath, string appVersion, bool includeOsProbes = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var report = BuildRegressionReport(appVersion, includeOsProbes);
        PerformanceReportExporter.ExportToFile(report, outputPath);
    }

    public string FormatPlainTextSummary(string appVersion, bool includeOsProbes = true)
    {
        var report = BuildRegressionReport(appVersion, includeOsProbes);
        return PerformanceReportExporter.FormatPlainTextSummary(report);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IDisposable? lease;
        lock (_registrationLock)
        {
            _activeRegistrationCount = 0;
            lease = _hubRegistrationLease;
            _hubRegistrationLease = null;
        }

        lease?.Dispose();
    }

    private void ReleaseHubProviderRegistration()
    {
        IDisposable? leaseToDispose = null;
        lock (_registrationLock)
        {
            if (_activeRegistrationCount > 0)
            {
                _activeRegistrationCount--;
            }

            if (_activeRegistrationCount == 0 && _hubRegistrationLease != null)
            {
                leaseToDispose = _hubRegistrationLease;
                _hubRegistrationLease = null;
            }
        }

        leaseToDispose?.Dispose();
    }

    private static PerformanceMetricSnapshotBuilder CreateBuilderFromHubSnapshot(PerformanceMetricSnapshot source)
    {
        var builder = new PerformanceMetricSnapshotBuilder
        {
            IoReadOps = source.IoActivity.ReadOps,
            IoReadBytes = source.IoActivity.ReadBytes,
            IoWriteOps = source.IoActivity.WriteOps,
            IoWriteBytes = source.IoActivity.WriteBytes,
            IoSeekOps = source.IoActivity.SeekOps,
            DecompressedBlockReads = source.IoActivity.DecompressedBlockReads,
            DecompressedBytes = source.IoActivity.DecompressedBytes,
            DirectZeroCopyReadBytes = source.IoActivity.DirectZeroCopyReadBytes,
            ExportedItemCount = source.ExportTimes.ExportedItemCount,
            FrameTimes = source.FrameTimes.IsAvailable ? source.FrameTimes : null
        };

        for (int i = 0; i < source.ActiveOperations.ByKind.Count; i++)
        {
            var entry = source.ActiveOperations.ByKind[i];
            builder.AddActiveOperation(entry.Kind, entry.ActiveCount);
        }

        for (int i = 0; i < source.LoadingTimes.Stages.Count; i++)
        {
            builder.LoadingStages.Add(source.LoadingTimes.Stages[i]);
        }

        for (int i = 0; i < source.ExportTimes.Stages.Count; i++)
        {
            builder.ExportStages.Add(source.ExportTimes.Stages[i]);
        }

        return builder;
    }

    private void PopulateExternalDomains(PerformanceMetricSnapshotBuilder builder, bool includeOsProbes)
    {
        var sessions = ReadSessionsSafe();
        var adaptiveMemory = SafeInvoke(_adaptiveMemoryProvider);
        var memoryBudget = SafeInvoke(_memoryBudgetProvider) ?? adaptiveMemory?.Tracker;
        var gpuHub = SafeInvoke(_gpuTelemetryHubProvider);
        var devicePool = SafeInvoke(_sharedDevicePoolProvider);

        var activeOpCounts = _taskCenter?.GetActiveOperationCountsByKind();
        int taskActiveTotal = 0;
        if (activeOpCounts != null)
        {
            for (int i = 0; i < activeOpCounts.Count; i++)
            {
                var entry = activeOpCounts[i];
                taskActiveTotal += Math.Max(0, entry.ActiveCount);
                builder.AddActiveOperation(entry.Kind, entry.ActiveCount);
            }
        }

        if (includeOsProbes)
        {
            PopulateRamAndOsHandles(builder, sessions.Count, taskActiveTotal);
        }

        PopulateVramAndGpuResidency(builder, gpuHub, devicePool);
        PopulatePressureAndBudgets(builder, adaptiveMemory, memoryBudget);
        PopulateObjectsAndSqlite(builder, sessions);
        PopulateCoreRuntimeMetrics(builder);
        PopulateCachesAndResidentResources(builder);
        PopulateQueues(builder, sessions);
    }

    private IReadOnlyList<PerformanceSessionMetricsSource> ReadSessionsSafe()
    {
        if (_sessionsProvider == null)
        {
            return Array.Empty<PerformanceSessionMetricsSource>();
        }

        try
        {
            return _sessionsProvider() ?? Array.Empty<PerformanceSessionMetricsSource>();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Array.Empty<PerformanceSessionMetricsSource>();
        }
    }

    private static T? SafeInvoke<T>(Func<T?>? provider) where T : class
    {
        if (provider == null)
        {
            return null;
        }

        try
        {
            return provider();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private int SafeInvokePendingThumbnailWrites()
    {
        if (_pendingThumbnailWritesProvider == null)
        {
            return 0;
        }

        try
        {
            return Math.Max(0, _pendingThumbnailWritesProvider());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return 0;
        }
    }

    private static void PopulateRamAndOsHandles(
        PerformanceMetricSnapshotBuilder builder,
        int activeProjectCount,
        int activeOperationCount)
    {
        long workingSet = 0;
        long privateBytes = 0;
        long totalPhysical = 0;
        long availablePhysical = 0;
        long managedHeap = 0;
        int gen0 = 0;
        int gen1 = 0;
        int gen2 = 0;
        double gcPausePercent = 0;
        bool ramAvailable = false;

        try
        {
            var sensor = new SystemMemorySensor();
            var telemetry = sensor.Capture(activeProjectCount, activeOperationCount);
            workingSet = telemetry.ProcessWorkingSetBytes;
            totalPhysical = telemetry.TotalPhysicalMemoryBytes;
            availablePhysical = telemetry.AvailablePhysicalMemoryBytes;
            ramAvailable = workingSet > 0 || totalPhysical > 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            if (workingSet <= 0)
            {
                workingSet = process.WorkingSet64;
            }
            privateBytes = process.PrivateMemorySize64;
            ramAvailable = true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        try
        {
            var gcInfo = GC.GetGCMemoryInfo();
            managedHeap = GC.GetTotalMemory(forceFullCollection: false);
            gen0 = GC.CollectionCount(0);
            gen1 = GC.CollectionCount(1);
            gen2 = GC.CollectionCount(2);
            gcPausePercent = gcInfo.PauseTimePercentage;
            if (totalPhysical <= 0 && gcInfo.TotalAvailableMemoryBytes > 0)
            {
                totalPhysical = gcInfo.TotalAvailableMemoryBytes;
                availablePhysical = Math.Max(0L, totalPhysical - gcInfo.MemoryLoadBytes);
            }
            ramAvailable = true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException)
        {
        }

        builder.Ram = new PerformanceRamSnapshot(
            IsAvailable: ramAvailable,
            WorkingSetBytes: workingSet,
            PrivateMemoryBytes: privateBytes,
            ManagedHeapBytes: managedHeap,
            TotalPhysicalBytes: totalPhysical,
            AvailablePhysicalBytes: availablePhysical,
            Gen0Collections: gen0,
            Gen1Collections: gen1,
            Gen2Collections: gen2,
            GcPauseTimePercentage: gcPausePercent);

        int osHandles = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount();
        if (osHandles >= 0)
        {
            builder.IsProcessOsHandleCountAvailable = true;
            builder.ProcessOsHandleCount = osHandles;
        }
    }

    private static PerformanceMetricSnapshot SupplementMissingOsProbes(PerformanceMetricSnapshot snapshot)
    {
        var ram = snapshot.Ram;
        var handles = snapshot.FileHandles;

        if (!ram.IsAvailable)
        {
            var tempBuilder = new PerformanceMetricSnapshotBuilder();
            PopulateRamAndOsHandles(tempBuilder, 0, snapshot.ActiveOperations.TotalActive);
            if (tempBuilder.Ram != null)
            {
                ram = tempBuilder.Ram;
            }
            if (!handles.IsProcessOsHandleCountAvailable && tempBuilder.IsProcessOsHandleCountAvailable)
            {
                handles = handles with
                {
                    IsProcessOsHandleCountAvailable = true,
                    ProcessOsHandleCount = tempBuilder.ProcessOsHandleCount
                };
            }
        }
        else if (!handles.IsProcessOsHandleCountAvailable)
        {
            int osHandles = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount();
            if (osHandles >= 0)
            {
                handles = handles with
                {
                    IsProcessOsHandleCountAvailable = true,
                    ProcessOsHandleCount = osHandles
                };
            }
        }

        return snapshot with
        {
            Ram = ram,
            FileHandles = handles
        };
    }

    private static void PopulateVramAndGpuResidency(
        PerformanceMetricSnapshotBuilder builder,
        GpuMemoryTelemetryHub? gpuHub,
        SharedPreviewDevicePool? devicePool)
    {
        if (gpuHub == null || gpuHub.RegisteredDeviceCount == 0)
        {
            builder.Vram = PerformanceVramSnapshot.Unavailable;
            if (devicePool != null)
            {
                builder.GpuResidentCount = devicePool.ActiveLeaseCount + devicePool.PooledDeviceCount;
            }
            return;
        }

        GpuAggregatedMemoryReport report;
        try
        {
            report = gpuHub.CaptureAggregatedReport();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            builder.Vram = PerformanceVramSnapshot.Unavailable;
            return;
        }

        if (report.Devices.Count == 0)
        {
            builder.Vram = PerformanceVramSnapshot.Unavailable;
            return;
        }

        string backendName = report.Devices.Count == 1
            ? SanitizeBackendName(report.Devices[0].Budget.BackendName, report.Devices[0].Budget.BackendKind)
            : "Multiple";

        GpuFragmentationMetrics combinedFrag = default;
        for (int i = 0; i < report.Devices.Count; i++)
        {
            combinedFrag = combinedFrag.Combine(report.Devices[i].Fragmentation);
        }

        var categoryBreakdown = report.Categories;
        var allCategories = GpuMemoryCategoryInfo.All;
        var categories = new List<PerformanceVramCategoryEntry>(allCategories.Length);
        for (int i = 0; i < allCategories.Length; i++)
        {
            var cat = allCategories[i];
            long bytes = categoryBreakdown.GetBytes(cat);
            if (bytes > 0L)
            {
                categories.Add(new PerformanceVramCategoryEntry(cat.ToString(), bytes, 0L));
            }
        }

        long dedicatedUsed = report.AnyUnifiedMemory
            ? (report.EffectiveUsageBytes ?? categoryBreakdown.TotalTrackedDeviceBytes)
            : (report.DedicatedUsageBytes > 0L ? report.DedicatedUsageBytes : (report.EffectiveUsageBytes ?? categoryBreakdown.TotalTrackedDeviceBytes));
        long dedicatedBudget = report.AnyUnifiedMemory
            ? (report.EffectiveBudgetBytes ?? 0L)
            : (report.DedicatedBudgetBytes > 0L ? report.DedicatedBudgetBytes : (report.EffectiveBudgetBytes ?? 0L));
        long gpuResidentCount = devicePool != null
            ? devicePool.ActiveLeaseCount + devicePool.PooledDeviceCount
            : report.Devices.Count;

        builder.GpuResidentCount = gpuResidentCount;
        builder.GpuResidentBytes = Math.Max(0L, categoryBreakdown.TotalTrackedDeviceBytes);

        builder.Vram = new PerformanceVramSnapshot(
            IsAvailable: true,
            BackendName: backendName,
            DedicatedUsedBytes: Math.Max(0L, dedicatedUsed),
            DedicatedBudgetBytes: Math.Max(0L, dedicatedBudget),
            SharedHostBytes: Math.Max(0L, report.SharedHostUsageBytes),
            UmaAvoidedDoubleCountBytes: Math.Max(0L, report.UmaOverlapAvoidedBytes),
            ResidentResourceCount: gpuResidentCount,
            FragmentationRatio: combinedFrag.FragmentationRatio,
            Categories: categories.Count == 0 ? Array.Empty<PerformanceVramCategoryEntry>() : categories.ToArray());
    }

    private static string SanitizeBackendName(string? backendName, GpuBackendKind kind)
    {
        if (kind != GpuBackendKind.Unknown)
        {
            return kind.ToString();
        }

        if (string.IsNullOrWhiteSpace(backendName))
        {
            return "Unknown";
        }

        string trimmed = backendName.Trim();
        if (trimmed.Contains("Direct3D", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("D3D11", StringComparison.OrdinalIgnoreCase))
        {
            return "Direct3D11";
        }
        if (trimmed.Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
        {
            return "Vulkan";
        }
        if (trimmed.Contains("OpenGL", StringComparison.OrdinalIgnoreCase))
        {
            return "OpenGL";
        }
        if (trimmed.Contains("Metal", StringComparison.OrdinalIgnoreCase))
        {
            return "Metal";
        }

        return "Unknown";
    }

    private static void PopulatePressureAndBudgets(
        PerformanceMetricSnapshotBuilder builder,
        AdaptiveMemoryCoordinator? adaptiveMemory,
        MemoryBudgetTracker? memoryBudget)
    {
        ConsolidatedMemorySnapshot? consolidated = null;
        if (adaptiveMemory != null)
        {
            try
            {
                consolidated = adaptiveMemory.GetConsolidatedSnapshot();
                var directives = consolidated.Directives;
                var lastRecovery = adaptiveMemory.LastRecoverySummary;
                double loadPercent = consolidated.SystemTelemetry.SystemMemoryLoadPercent;
                if (loadPercent <= 0.0 && builder.Ram is { IsAvailable: true, TotalPhysicalBytes: > 0 })
                {
                    loadPercent = Math.Clamp(
                        (double)(builder.Ram.TotalPhysicalBytes - builder.Ram.AvailablePhysicalBytes) * 100.0 / builder.Ram.TotalPhysicalBytes,
                        0.0,
                        100.0);
                }

                builder.MemoryPressure = new PerformanceMemoryPressureSnapshot(
                    IsAvailable: true,
                    Level: directives.PressureLevel.ToString(),
                    MemoryLoadPercent: loadPercent,
                    PressureRatio: directives.EffectiveUtilizationRatio,
                    ActiveDirectives: directives.ActiveActions == MemoryRecoveryAction.None ? string.Empty : directives.ActiveActions.ToString(),
                    LastRecoveryReclaimedBytes: lastRecovery?.TotalReclaimedBytes ?? 0L);

                builder.TrackedResourceCount = consolidated.TrackedResourceCount;
                builder.PinnedResourceCount = consolidated.PinnedResourceCount;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        if (memoryBudget == null)
        {
            return;
        }

        try
        {
            var budgetSnapshot = memoryBudget.GetSnapshot();
            foreach (var kv in budgetSnapshot.CategoryUsage)
            {
                var usage = kv.Value;
                long retainedPoolBytes = 0L;
                if (consolidated != null && consolidated.CategoryBreakdowns.TryGetValue(kv.Key, out var breakdown))
                {
                    retainedPoolBytes = breakdown.RetainedPoolBytes;
                }

                builder.AddCategoryBudget(new PerformanceCategoryBudgetEntry(
                    Category: kv.Key.ToString(),
                    ActiveLeases: usage.ActiveLeases,
                    ReservedBytes: usage.CurrentReservedBytes,
                    RetainedPoolBytes: retainedPoolBytes,
                    PeakBytes: usage.PeakReservedBytes,
                    BackpressureCount: usage.BackpressureWaits,
                    DeniedCount: usage.DeniedLeases));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    private static void PopulateObjectsAndSqlite(
        PerformanceMetricSnapshotBuilder builder,
        IReadOnlyList<PerformanceSessionMetricsSource> sessions)
    {
        bool materializedAvailable = false;
        long activeMaterialized = 0;
        long lruCached = 0;
        long decodeCount = 0;
        long coalescedCount = 0;
        bool indexedAvailable = false;
        long indexedObjects = 0;
        long originCount = 0;
        long internedStrings = 0;
        long sqliteReadOpened = 0;
        long sqliteReadPoolHits = 0;

        for (int i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session.AssetsManager != null)
            {
                materializedAvailable = true;
                activeMaterialized += session.AssetsManager.GetMaterializedObjectCount();
                lruCached += session.AssetsManager.LruCache.Count;
                decodeCount += session.AssetsManager.MaterializationDecodeCount;
                coalescedCount += session.AssetsManager.CoalescedMaterializationCount;
            }

            if (session.IndexArena != null)
            {
                indexedAvailable = true;
                indexedObjects += session.IndexArena.Count;
                originCount += session.IndexArena.OriginCount;
                internedStrings += session.IndexArena.InternedStringCount;
            }

            if (session.SqliteIndexCache != null)
            {
                sqliteReadOpened += session.SqliteIndexCache.PhysicalReadConnectionsOpened;
                sqliteReadPoolHits += session.SqliteIndexCache.ReadPoolHits;
            }
        }

        builder.MergeObjects(
            materializedAvailable: materializedAvailable,
            activeMaterializedObjects: activeMaterialized,
            lruCachedObjects: lruCached,
            materializationDecodeCount: decodeCount,
            coalescedMaterializationCount: coalescedCount,
            indexedAvailable: indexedAvailable,
            indexedObjects: indexedObjects,
            originCount: originCount,
            internedStringCount: internedStrings,
            semanticEdgeCount: 0L);

        builder.SqliteReadConnectionsOpened = sqliteReadOpened;
        builder.SqliteReadPoolHits = sqliteReadPoolHits;
    }

    private static void PopulateCoreRuntimeMetrics(PerformanceMetricSnapshotBuilder builder)
    {
        try
        {
            CorePerformanceMetricsBridge.PopulateCoreRuntimeMetrics(builder);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    private static void PopulateCachesAndResidentResources(PerformanceMetricSnapshotBuilder builder)
    {
        long totalResident = 0;
        long totalPersisted = 0;

        try
        {
            var cacheSnapshot = CacheCoordinatorRegistry.Default.CaptureGlobalSnapshot();
            totalResident = cacheSnapshot.ResidentBytes;
            totalPersisted = cacheSnapshot.PersistedBytes;

            // Aggregate strictly by CacheCategory enum name so ProjectKey paths never enter reports.
            foreach (var kv in cacheSnapshot.ByCategory)
            {
                var cat = kv.Value;
                string categoryName = kv.Key.ToString();
                builder.AddCacheCategory(new PerformanceCacheCategorySnapshot(
                    Category: categoryName,
                    Hits: cat.Hits,
                    Misses: cat.Misses,
                    HitRatio: cat.HitRatio,
                    Evictions: cat.Evictions,
                    ResidentBytes: cat.ResidentBytes,
                    PersistedBytes: cat.PersistedBytes,
                    ReclaimedBytes: cat.ReclaimedBytes,
                    SavedMs: cat.EstimatedTimeSavedMs,
                    RebuildMs: cat.TotalRebuildTimeMs,
                    InvalidEntries: cat.InvalidEntries));

                builder.AddResidentCategory(categoryName, cat.ResidentBytes, cat.PersistedBytes);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }

        builder.TotalResidentBytes = Math.Max(0L, totalResident);
        builder.TotalPersistedBytes = Math.Max(0L, totalPersisted);

        var shaderHub = ShaderArtifactShareHub.TryGetDefaultIfCreated();
        if (shaderHub != null)
        {
            builder.ShaderMemoryHits = shaderHub.SpirVTranslations.Hits;
            builder.ShaderDiskHits = shaderHub.DiskHits;
            builder.ShaderDiskMisses = shaderHub.DiskMisses;
            builder.ShaderInvalidations = shaderHub.DiskInvalidations;
        }
    }

    private void PopulateQueues(
        PerformanceMetricSnapshotBuilder builder,
        IReadOnlyList<PerformanceSessionMetricsSource> sessions)
    {
        try
        {
            var workload = GlobalWorkloadCoordinator.Default.GetTelemetrySnapshot();
            builder.GlobalActiveWorkers = workload.GlobalActiveWorkers;

            foreach (var kv in workload.Lanes)
            {
                var lane = kv.Value;
                builder.AddQueueLane(new PerformanceQueueLaneSnapshot(
                    LaneName: kv.Key.ToString(),
                    ActiveCount: lane.ActiveCount,
                    QueuedInteractive: lane.QueuedInteractiveCount,
                    QueuedNormal: lane.QueuedNormalCount,
                    QueuedBackground: lane.QueuedBackgroundCount,
                    ObservedLatencyMs: lane.ObservedLatencyMs,
                    TotalAcquired: lane.TotalAcquired,
                    TotalCancelled: lane.TotalCancelled));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }

        try
        {
            var (inFlightBytes, peakInFlightBytes, backpressureWaits) = BatchExportEngine.GetGlobalPipelineTelemetry();
            builder.ExportPipelineInFlightBytes = Math.Max(0L, inFlightBytes);
            builder.ExportPipelinePeakInFlightBytes = Math.Max(0L, peakInFlightBytes);
            builder.ExportPipelineBackpressureWaits = Math.Max(0L, backpressureWaits);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }

        int pendingSemantic = 0;
        int pendingPreview = 0;
        long pendingPreviewBytes = 0;
        int pendingThumbs = SafeInvokePendingThumbnailWrites();

        for (int i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session.SqliteIndexCache != null)
            {
                pendingSemantic += Math.Max(0, session.SqliteIndexCache.PendingLazySemanticWriteCount);
                pendingPreview += Math.Max(0, session.SqliteIndexCache.PendingPreviewWriteCount);
                pendingPreviewBytes += Math.Max(0L, session.SqliteIndexCache.PendingPreviewQueuedBytes);
            }

            if (session.ThumbnailCache != null)
            {
                pendingThumbs += Math.Max(0, session.ThumbnailCache.PendingWriteCount);
            }
        }

        builder.SqlitePendingSemanticWrites = pendingSemantic;
        builder.SqlitePendingPreviewWrites = pendingPreview;
        builder.SqlitePendingPreviewBytes = pendingPreviewBytes;
        builder.ThumbnailPendingWrites = pendingThumbs;
    }

    private sealed class HubProviderAdapter : IPerformanceMetricProvider
    {
        private readonly WeakReference<PerformanceDiagnosticsSampler> _ownerRef;

        public HubProviderAdapter(PerformanceDiagnosticsSampler owner)
        {
            _ownerRef = new WeakReference<PerformanceDiagnosticsSampler>(owner);
        }

        public void Populate(PerformanceMetricSnapshotBuilder builder)
        {
            if (_ownerRef.TryGetTarget(out var owner))
            {
                owner.PopulateExternalDomains(builder, includeOsProbes: false);
            }
        }
    }

    private sealed class RegistrationLease : IDisposable
    {
        private PerformanceDiagnosticsSampler? _owner;

        public RegistrationLease(PerformanceDiagnosticsSampler owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseHubProviderRegistration();
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
