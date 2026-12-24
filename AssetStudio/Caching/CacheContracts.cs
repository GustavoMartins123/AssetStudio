using System;
using System.Collections.Generic;

namespace AssetStudio.Caching;

public enum CacheCategory
{
    Metadata,
    Sqlite,
    Sidecar,
    TypeTree,
    DecompressedBundle,
    MaterializedObject,
    Texture,
    Thumbnail,
    Mesh,
    Geometry,
    Shader,
    Pipeline,
    Animation,
    Audio,
    Video,
    Scene3D,
    Reference,
    Snapshot
}

public enum CacheStorageTier
{
    Memory,
    Disk,
    Sqlite,
    Gpu,
    Temp
}

public enum CachePriority
{
    Speculative = 0,
    Low = 1,
    Normal = 2,
    High = 3,
    Pinned = 4
}

public readonly record struct CacheEntryOptions(
    long SizeBytes = 0,
    double RebuildCostMs = 0,
    CachePriority Priority = CachePriority.Normal,
    string? ProjectKey = null,
    string? SourceKey = null,
    IReadOnlyList<string>? Dependencies = null);

public readonly record struct CacheMetricsSnapshot(
    long Hits = 0,
    long Misses = 0,
    long Evictions = 0,
    long ResidentBytes = 0,
    long PersistedBytes = 0,
    long ReclaimedBytes = 0,
    double EstimatedTimeSavedMs = 0,
    double TotalRebuildTimeMs = 0,
    long InvalidEntries = 0)
{
    public double HitRatio => Hits + Misses <= 0 ? 0.0 : (double)Hits / (Hits + Misses);

    public CacheMetricsSnapshot Add(CacheMetricsSnapshot other)
        => new(
            Hits: Hits + other.Hits,
            Misses: Misses + other.Misses,
            Evictions: Evictions + other.Evictions,
            ResidentBytes: ResidentBytes + other.ResidentBytes,
            PersistedBytes: PersistedBytes + other.PersistedBytes,
            ReclaimedBytes: ReclaimedBytes + other.ReclaimedBytes,
            EstimatedTimeSavedMs: EstimatedTimeSavedMs + other.EstimatedTimeSavedMs,
            TotalRebuildTimeMs: TotalRebuildTimeMs + other.TotalRebuildTimeMs,
            InvalidEntries: InvalidEntries + other.InvalidEntries);
}

public readonly record struct CacheCategoryMetricsSnapshot(
    CacheCategory Category,
    long Hits = 0,
    long Misses = 0,
    long Evictions = 0,
    long ResidentBytes = 0,
    long PersistedBytes = 0,
    long ReclaimedBytes = 0,
    double EstimatedTimeSavedMs = 0,
    double TotalRebuildTimeMs = 0,
    long InvalidEntries = 0)
{
    public double HitRatio => Hits + Misses <= 0 ? 0.0 : (double)Hits / (Hits + Misses);
}

public readonly record struct CacheProjectMetricsSnapshot(
    string ProjectKey,
    long Hits = 0,
    long Misses = 0,
    long Evictions = 0,
    long ResidentBytes = 0,
    long PersistedBytes = 0,
    long ReclaimedBytes = 0,
    double EstimatedTimeSavedMs = 0,
    double TotalRebuildTimeMs = 0,
    long InvalidEntries = 0)
{
    public double HitRatio => Hits + Misses <= 0 ? 0.0 : (double)Hits / (Hits + Misses);
}

public readonly record struct GlobalCacheTelemetrySnapshot(
    long Hits,
    long Misses,
    long Evictions,
    long ResidentBytes,
    long PersistedBytes,
    long ReclaimedBytes,
    double EstimatedTimeSavedMs,
    double TotalRebuildTimeMs,
    long InvalidEntries,
    IReadOnlyDictionary<CacheCategory, CacheCategoryMetricsSnapshot> ByCategory,
    IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> ByProject)
{
    public double HitRatio => Hits + Misses <= 0 ? 0.0 : (double)Hits / (Hits + Misses);
}

public interface ICacheParticipant
{
    string Name { get; }
    CacheCategory Category { get; }
    CacheStorageTier Tier { get; }
    CacheMetricsSnapshot CaptureMetrics();
    int InvalidateBySource(string sourceKey);
    int InvalidateByProject(string projectKey);
    long TrimToFraction(double retainFraction);
}

public interface ICacheProjectMetricsProvider
{
    IReadOnlyDictionary<string, CacheProjectMetricsSnapshot> CaptureProjectMetrics();
}
