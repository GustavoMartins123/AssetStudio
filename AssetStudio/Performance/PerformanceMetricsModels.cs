#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Performance;

public enum PerformanceLoadStage
{
    Scan,
    Decompression,
    ObjectLoad,
    StructureBuild,
    SemanticLinks,
    TotalProjectOpen
}

public enum PerformanceExportStage
{
    Discovery,
    Decode,
    Convert,
    Encode,
    Write,
    TotalExport
}

public enum PerformanceOperationKind
{
    Scan,
    Load,
    Indexing,
    LinkBuild,
    Export,
    Preview,
    Other
}

public sealed record PerformanceDurationSummary(
    long Count,
    double TotalMs,
    double MinMs,
    double MeanMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    double LastMs)
{
    public static PerformanceDurationSummary Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);
}

public sealed record PerformanceRamSnapshot(
    bool IsAvailable,
    long WorkingSetBytes,
    long PrivateMemoryBytes,
    long ManagedHeapBytes,
    long TotalPhysicalBytes,
    long AvailablePhysicalBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    double GcPauseTimePercentage)
{
    public static PerformanceRamSnapshot Unavailable { get; } = new(false, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}

public sealed record PerformanceVramCategoryEntry(
    string Category,
    long Bytes,
    long ResourceCount);

public sealed record PerformanceVramSnapshot(
    bool IsAvailable,
    string BackendName,
    long DedicatedUsedBytes,
    long DedicatedBudgetBytes,
    long SharedHostBytes,
    long UmaAvoidedDoubleCountBytes,
    long ResidentResourceCount,
    double FragmentationRatio,
    IReadOnlyList<PerformanceVramCategoryEntry> Categories)
{
    public static PerformanceVramSnapshot Unavailable { get; } =
        new(false, "None", 0, 0, 0, 0, 0, 0, Array.Empty<PerformanceVramCategoryEntry>());
}

public sealed record PerformanceMemoryPressureSnapshot(
    bool IsAvailable,
    string Level,
    double MemoryLoadPercent,
    double PressureRatio,
    string ActiveDirectives,
    long LastRecoveryReclaimedBytes)
{
    public static PerformanceMemoryPressureSnapshot Unavailable { get; } =
        new(false, "Unknown", 0, 0, string.Empty, 0);
}

public sealed record PerformanceCategoryBudgetEntry(
    string Category,
    int ActiveLeases,
    long ReservedBytes,
    long RetainedPoolBytes,
    long PeakBytes,
    long BackpressureCount,
    long DeniedCount);

public sealed record PerformanceObjectCountsSnapshot(
    bool MaterializedAvailable,
    long ActiveMaterializedObjects,
    long LruCachedObjects,
    long MaterializationDecodeCount,
    long CoalescedMaterializationCount,
    bool IndexedAvailable,
    long IndexedObjects,
    long OriginCount,
    long InternedStringCount,
    long SemanticEdgeCount)
{
    public static PerformanceObjectCountsSnapshot Empty { get; } =
        new(false, 0, 0, 0, 0, false, 0, 0, 0, 0);
}

public sealed record PerformanceResidentCategoryEntry(
    string Category,
    long ResidentBytes,
    long PersistedBytes);

public sealed record PerformanceResidentResourcesSnapshot(
    long TotalResidentBytes,
    long TotalPersistedBytes,
    long TrackedResourceCount,
    long PinnedResourceCount,
    long BlockStreamCachedBytes,
    long GpuResidentCount,
    long GpuResidentBytes,
    IReadOnlyList<PerformanceResidentCategoryEntry> ByCategory);

public sealed record PerformanceFileHandlesSnapshot(
    int PooledOpenHandles,
    int PooledRegisteredEntries,
    long PoolEvictionCount,
    long PoolReopenCount,
    long SqliteReadConnectionsOpened,
    long SqliteReadPoolHits,
    bool IsProcessOsHandleCountAvailable,
    int ProcessOsHandleCount);

public sealed record PerformanceIoActivitySnapshot(
    bool IsDetailedActive,
    long ReadOps,
    long ReadBytes,
    long WriteOps,
    long WriteBytes,
    long SeekOps,
    long DecompressedBlockReads,
    long DecompressedBytes,
    long DirectZeroCopyReadBytes);

public sealed record PerformanceQueueLaneSnapshot(
    string LaneName,
    int ActiveCount,
    int QueuedInteractive,
    int QueuedNormal,
    int QueuedBackground,
    double ObservedLatencyMs,
    long TotalAcquired,
    long TotalCancelled);

public sealed record PerformanceQueuesSnapshot(
    int GlobalActiveWorkers,
    IReadOnlyList<PerformanceQueueLaneSnapshot> Lanes,
    int SqlitePendingSemanticWrites,
    int SqlitePendingPreviewWrites,
    long SqlitePendingPreviewBytes,
    int ThumbnailPendingWrites,
    long ExportPipelineInFlightBytes,
    long ExportPipelinePeakInFlightBytes,
    long ExportPipelineBackpressureWaits);

public sealed record PerformanceOperationCountEntry(
    string Kind,
    int ActiveCount);

public sealed record PerformanceActiveOperationsSnapshot(
    int TotalActive,
    IReadOnlyList<PerformanceOperationCountEntry> ByKind);

public sealed record PerformanceCacheCategorySnapshot(
    string Category,
    long Hits,
    long Misses,
    double HitRatio,
    long Evictions,
    long ResidentBytes,
    long PersistedBytes,
    long ReclaimedBytes,
    double SavedMs,
    double RebuildMs,
    long InvalidEntries);

public sealed record PerformanceCachesSnapshot(
    long TotalHits,
    long TotalMisses,
    double OverallHitRatio,
    long TotalEvictions,
    long ShaderMemoryHits,
    long ShaderDiskHits,
    long ShaderDiskMisses,
    long ShaderInvalidations,
    IReadOnlyList<PerformanceCacheCategorySnapshot> Categories);

public sealed record PerformanceStageTimingEntry(
    string Stage,
    PerformanceDurationSummary Stats);

public sealed record PerformanceLoadingTimesSnapshot(
    bool IsDetailedActive,
    IReadOnlyList<PerformanceStageTimingEntry> Stages);

public sealed record PerformanceExportTimesSnapshot(
    bool IsDetailedActive,
    long ExportedItemCount,
    IReadOnlyList<PerformanceStageTimingEntry> Stages);

public sealed record PerformanceFrameTimeSnapshot(
    bool IsAvailable,
    string BackendName,
    PerformanceDurationSummary TotalFrameMs,
    PerformanceDurationSummary PreparationMs,
    PerformanceDurationSummary DrawMs,
    PerformanceDurationSummary PostProcessingMs,
    PerformanceDurationSummary FinalCopyMs,
    PerformanceDurationSummary? GpuFrameMs)
{
    public static PerformanceFrameTimeSnapshot Unavailable { get; } = new(
        false,
        "None",
        PerformanceDurationSummary.Empty,
        PerformanceDurationSummary.Empty,
        PerformanceDurationSummary.Empty,
        PerformanceDurationSummary.Empty,
        PerformanceDurationSummary.Empty,
        null);
}

public sealed record PerformanceSnapshotRequest(
    bool IncludeProcessOsProbes = true);

public sealed record PerformanceMetricSnapshot(
    DateTimeOffset CapturedUtc,
    bool DetailedCollectionEnabled,
    PerformanceRamSnapshot Ram,
    PerformanceVramSnapshot Vram,
    PerformanceMemoryPressureSnapshot MemoryPressure,
    IReadOnlyList<PerformanceCategoryBudgetEntry> BudgetsByCategory,
    PerformanceObjectCountsSnapshot Objects,
    PerformanceResidentResourcesSnapshot ResidentResources,
    PerformanceFileHandlesSnapshot FileHandles,
    PerformanceIoActivitySnapshot IoActivity,
    PerformanceQueuesSnapshot Queues,
    PerformanceActiveOperationsSnapshot ActiveOperations,
    PerformanceCachesSnapshot Caches,
    PerformanceLoadingTimesSnapshot LoadingTimes,
    PerformanceExportTimesSnapshot ExportTimes,
    PerformanceFrameTimeSnapshot FrameTimes);

public interface IPerformanceMetricProvider
{
    void Populate(PerformanceMetricSnapshotBuilder builder);
}

public sealed class PerformanceMetricSnapshotBuilder
{
    public PerformanceRamSnapshot? Ram { get; set; }
    public PerformanceVramSnapshot? Vram { get; set; }
    public PerformanceMemoryPressureSnapshot? MemoryPressure { get; set; }
    public List<PerformanceCategoryBudgetEntry> BudgetsByCategory { get; } = new();
    public PerformanceObjectCountsSnapshot? Objects { get; set; }

    public long TotalResidentBytes { get; set; }
    public long TotalPersistedBytes { get; set; }
    public long TrackedResourceCount { get; set; }
    public long PinnedResourceCount { get; set; }
    public long BlockStreamCachedBytes { get; set; }
    public long GpuResidentCount { get; set; }
    public long GpuResidentBytes { get; set; }
    public List<PerformanceResidentCategoryEntry> ResidentCategories { get; } = new();

    public int PooledOpenHandles { get; set; }
    public int PooledRegisteredEntries { get; set; }
    public long PoolEvictionCount { get; set; }
    public long PoolReopenCount { get; set; }
    public long SqliteReadConnectionsOpened { get; set; }
    public long SqliteReadPoolHits { get; set; }
    public bool IsProcessOsHandleCountAvailable { get; set; }
    public int ProcessOsHandleCount { get; set; }

    public long IoReadOps { get; set; }
    public long IoReadBytes { get; set; }
    public long IoWriteOps { get; set; }
    public long IoWriteBytes { get; set; }
    public long IoSeekOps { get; set; }
    public long DecompressedBlockReads { get; set; }
    public long DecompressedBytes { get; set; }
    public long DirectZeroCopyReadBytes { get; set; }

    public int GlobalActiveWorkers { get; set; }
    public List<PerformanceQueueLaneSnapshot> QueueLanes { get; } = new();
    public int SqlitePendingSemanticWrites { get; set; }
    public int SqlitePendingPreviewWrites { get; set; }
    public long SqlitePendingPreviewBytes { get; set; }
    public int ThumbnailPendingWrites { get; set; }
    public long ExportPipelineInFlightBytes { get; set; }
    public long ExportPipelinePeakInFlightBytes { get; set; }
    public long ExportPipelineBackpressureWaits { get; set; }

    public Dictionary<string, int> ActiveOperationsByKind { get; } = new(StringComparer.Ordinal);

    public List<PerformanceCacheCategorySnapshot> CacheCategories { get; } = new();
    public long ShaderMemoryHits { get; set; }
    public long ShaderDiskHits { get; set; }
    public long ShaderDiskMisses { get; set; }
    public long ShaderInvalidations { get; set; }

    public List<PerformanceStageTimingEntry> LoadingStages { get; } = new();
    public long ExportedItemCount { get; set; }
    public List<PerformanceStageTimingEntry> ExportStages { get; } = new();
    public PerformanceFrameTimeSnapshot? FrameTimes { get; set; }

    public void AddCategoryBudget(PerformanceCategoryBudgetEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        BudgetsByCategory.Add(entry);
    }

    public void AddResidentCategory(string category, long residentBytes, long persistedBytes)
    {
        ResidentCategories.Add(new PerformanceResidentCategoryEntry(category, residentBytes, persistedBytes));
    }

    public void AddQueueLane(PerformanceQueueLaneSnapshot lane)
    {
        ArgumentNullException.ThrowIfNull(lane);
        QueueLanes.Add(lane);
    }

    public void AddCacheCategory(PerformanceCacheCategorySnapshot category)
    {
        ArgumentNullException.ThrowIfNull(category);
        CacheCategories.Add(category);
    }

    public void AddActiveOperation(string kind, int count)
    {
        if (count == 0 || string.IsNullOrEmpty(kind))
        {
            return;
        }

        if (ActiveOperationsByKind.TryGetValue(kind, out int existing))
        {
            ActiveOperationsByKind[kind] = Math.Max(0, existing + count);
        }
        else if (count > 0)
        {
            ActiveOperationsByKind[kind] = count;
        }
    }

    public void MergeObjects(
        bool materializedAvailable = false,
        long activeMaterializedObjects = 0,
        long lruCachedObjects = 0,
        long materializationDecodeCount = 0,
        long coalescedMaterializationCount = 0,
        bool indexedAvailable = false,
        long indexedObjects = 0,
        long originCount = 0,
        long internedStringCount = 0,
        long semanticEdgeCount = 0)
    {
        var current = Objects ?? PerformanceObjectCountsSnapshot.Empty;
        Objects = new PerformanceObjectCountsSnapshot(
            MaterializedAvailable: current.MaterializedAvailable || materializedAvailable,
            ActiveMaterializedObjects: materializedAvailable ? activeMaterializedObjects : current.ActiveMaterializedObjects,
            LruCachedObjects: materializedAvailable ? lruCachedObjects : current.LruCachedObjects,
            MaterializationDecodeCount: materializedAvailable ? materializationDecodeCount : current.MaterializationDecodeCount,
            CoalescedMaterializationCount: materializedAvailable ? coalescedMaterializationCount : current.CoalescedMaterializationCount,
            IndexedAvailable: current.IndexedAvailable || indexedAvailable,
            IndexedObjects: indexedAvailable ? indexedObjects : current.IndexedObjects,
            OriginCount: indexedAvailable ? originCount : current.OriginCount,
            InternedStringCount: internedStringCount > 0 ? internedStringCount : current.InternedStringCount,
            SemanticEdgeCount: indexedAvailable ? semanticEdgeCount : current.SemanticEdgeCount);
    }

    public PerformanceMetricSnapshot Build(DateTimeOffset capturedUtc, bool detailedCollectionEnabled)
    {
        long totalHits = 0;
        long totalMisses = 0;
        long totalEvictions = 0;
        for (int i = 0; i < CacheCategories.Count; i++)
        {
            var cat = CacheCategories[i];
            totalHits += cat.Hits;
            totalMisses += cat.Misses;
            totalEvictions += cat.Evictions;
        }

        double overallHitRatio = totalHits + totalMisses > 0
            ? (double)totalHits / (totalHits + totalMisses)
            : 0.0;

        int totalActiveOps = 0;
        var activeOpsList = new List<PerformanceOperationCountEntry>(ActiveOperationsByKind.Count);
        foreach (var kv in ActiveOperationsByKind)
        {
            if (kv.Value > 0)
            {
                totalActiveOps += kv.Value;
                activeOpsList.Add(new PerformanceOperationCountEntry(kv.Key, kv.Value));
            }
        }
        activeOpsList.Sort(static (a, b) => string.CompareOrdinal(a.Kind, b.Kind));

        return new PerformanceMetricSnapshot(
            CapturedUtc: capturedUtc,
            DetailedCollectionEnabled: detailedCollectionEnabled,
            Ram: Ram ?? PerformanceRamSnapshot.Unavailable,
            Vram: Vram ?? PerformanceVramSnapshot.Unavailable,
            MemoryPressure: MemoryPressure ?? PerformanceMemoryPressureSnapshot.Unavailable,
            BudgetsByCategory: BudgetsByCategory.Count == 0
                ? Array.Empty<PerformanceCategoryBudgetEntry>()
                : BudgetsByCategory.ToArray(),
            Objects: Objects ?? PerformanceObjectCountsSnapshot.Empty,
            ResidentResources: new PerformanceResidentResourcesSnapshot(
                TotalResidentBytes,
                TotalPersistedBytes,
                TrackedResourceCount,
                PinnedResourceCount,
                BlockStreamCachedBytes,
                GpuResidentCount,
                GpuResidentBytes,
                ResidentCategories.Count == 0
                    ? Array.Empty<PerformanceResidentCategoryEntry>()
                    : ResidentCategories.ToArray()),
            FileHandles: new PerformanceFileHandlesSnapshot(
                PooledOpenHandles,
                PooledRegisteredEntries,
                PoolEvictionCount,
                PoolReopenCount,
                SqliteReadConnectionsOpened,
                SqliteReadPoolHits,
                IsProcessOsHandleCountAvailable,
                ProcessOsHandleCount),
            IoActivity: new PerformanceIoActivitySnapshot(
                detailedCollectionEnabled,
                IoReadOps,
                IoReadBytes,
                IoWriteOps,
                IoWriteBytes,
                IoSeekOps,
                DecompressedBlockReads,
                DecompressedBytes,
                DirectZeroCopyReadBytes),
            Queues: new PerformanceQueuesSnapshot(
                GlobalActiveWorkers,
                QueueLanes.Count == 0
                    ? Array.Empty<PerformanceQueueLaneSnapshot>()
                    : QueueLanes.ToArray(),
                SqlitePendingSemanticWrites,
                SqlitePendingPreviewWrites,
                SqlitePendingPreviewBytes,
                ThumbnailPendingWrites,
                ExportPipelineInFlightBytes,
                ExportPipelinePeakInFlightBytes,
                ExportPipelineBackpressureWaits),
            ActiveOperations: new PerformanceActiveOperationsSnapshot(
                totalActiveOps,
                activeOpsList.Count == 0
                    ? Array.Empty<PerformanceOperationCountEntry>()
                    : activeOpsList.ToArray()),
            Caches: new PerformanceCachesSnapshot(
                totalHits,
                totalMisses,
                overallHitRatio,
                totalEvictions,
                ShaderMemoryHits,
                ShaderDiskHits,
                ShaderDiskMisses,
                ShaderInvalidations,
                CacheCategories.Count == 0
                    ? Array.Empty<PerformanceCacheCategorySnapshot>()
                    : CacheCategories.ToArray()),
            LoadingTimes: new PerformanceLoadingTimesSnapshot(
                detailedCollectionEnabled,
                LoadingStages.Count == 0
                    ? Array.Empty<PerformanceStageTimingEntry>()
                    : LoadingStages.ToArray()),
            ExportTimes: new PerformanceExportTimesSnapshot(
                detailedCollectionEnabled,
                ExportedItemCount,
                ExportStages.Count == 0
                    ? Array.Empty<PerformanceStageTimingEntry>()
                    : ExportStages.ToArray()),
            FrameTimes: FrameTimes ?? PerformanceFrameTimeSnapshot.Unavailable);
    }
}
