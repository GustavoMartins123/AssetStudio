#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace AssetStudio.Scheduling;

/// <summary>
/// Categorizes work according to its dominant hardware or responsiveness constraint.
/// </summary>
public enum WorkloadKind
{
    CpuBound = 0,
    IoBound = 1,
    MemoryBound = 2,
    GpuBound = 3,
    LatencySensitive = 4,
    Background = 5
}

/// <summary>
/// Relative scheduling priority used to keep interactive work ahead of batch and speculative pipelines.
/// </summary>
public enum WorkloadPriority
{
    Speculative = 0,
    Background = 1,
    Normal = 2,
    High = 3,
    Interactive = 4
}

/// <summary>
/// Describes a unit of work submitted to <see cref="GlobalWorkloadCoordinator"/>.
/// </summary>
public readonly record struct WorkloadDescriptor(
    WorkloadKind Kind,
    WorkloadPriority Priority,
    string? VolumeKey = null,
    long EstimatedMemoryBytes = 0,
    int DownstreamCapacityHint = 0,
    string? Source = null);

/// <summary>
/// Point-in-time snapshot of hardware and backpressure signals driving adaptive concurrency.
/// </summary>
public readonly record struct AdaptivePressureSnapshot(
    int AvailableCpuCores,
    double CpuUtilizationRatio,
    double MemoryPressureRatio,
    double MemoryParallelismScale,
    double ObservedInteractiveLatencyMs,
    double ObservedCpuLatencyMs,
    double ObservedIoLatencyMs,
    double StorageSaturationRatio,
    int PendingOperationsCount,
    int DownstreamCapacityHint,
    int AvailableGpuSlots,
    int MaxGpuSlots);

/// <summary>
/// Point-in-time telemetry snapshot for a single workload lane.
/// </summary>
public readonly record struct CoordinatorLaneSnapshot(
    WorkloadKind Kind,
    int EffectiveLimit,
    int ActiveCount,
    int QueuedInteractiveCount,
    int QueuedNormalCount,
    int QueuedBackgroundCount,
    double ObservedLatencyMs,
    long TotalAcquired,
    long TotalCancelled);

/// <summary>
/// Aggregate telemetry snapshot exposed by <see cref="GlobalWorkloadCoordinator"/>.
/// </summary>
public readonly record struct CoordinatorTelemetrySnapshot(
    int GlobalActiveWorkers,
    int GlobalWorkerLimit,
    int PeakActiveWorkers,
    int TotalQueuedOperations,
    long TotalAcquired,
    long TotalCancelled,
    long TotalNestedCollapsed,
    double InteractiveWaitEwmaMs,
    AdaptivePressureSnapshot Pressure,
    IReadOnlyDictionary<WorkloadKind, CoordinatorLaneSnapshot> Lanes);

internal sealed class CoordinatorNestingToken
{
    public int Active = 1;
}

/// <summary>
/// Idempotent lease representing an active or reentrant slot in <see cref="GlobalWorkloadCoordinator"/>.
/// Disposing the lease returns the slot and records observed execution latency.
/// </summary>
public sealed class WorkloadLease : IDisposable
{
    private GlobalWorkloadCoordinator? _owner;
    private int _disposed;
    private readonly long _startTimestamp;
    private readonly bool _countsAgainstGlobalBudget;
    private readonly bool _isReentrantPassThrough;
    private readonly bool _reservedVolumeSlot;
    private readonly bool _reservedUnprofiledIoSlot;
    private readonly CoordinatorNestingToken? _syncNestingToken;
    private readonly string? _normalizedVolumeKey;

    internal WorkloadLease(
        GlobalWorkloadCoordinator owner,
        WorkloadKind kind,
        WorkloadPriority priority,
        string? normalizedVolumeKey,
        bool countsAgainstGlobalBudget,
        bool isReentrantPassThrough,
        CoordinatorNestingToken? syncNestingToken,
        bool reservedVolumeSlot,
        bool reservedUnprofiledIoSlot,
        long startTimestamp)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Kind = kind;
        Priority = priority;
        _normalizedVolumeKey = normalizedVolumeKey;
        _countsAgainstGlobalBudget = countsAgainstGlobalBudget;
        _isReentrantPassThrough = isReentrantPassThrough;
        _syncNestingToken = syncNestingToken;
        _reservedVolumeSlot = reservedVolumeSlot;
        _reservedUnprofiledIoSlot = reservedUnprofiledIoSlot;
        _startTimestamp = startTimestamp;
    }

    public WorkloadKind Kind { get; }
    public WorkloadPriority Priority { get; }
    public string? VolumeKey => _normalizedVolumeKey;
    public bool IsReentrantPassThrough => _isReentrantPassThrough;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public TimeSpan Elapsed => _startTimestamp == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_startTimestamp);

    internal bool CountsAgainstGlobalBudget => _countsAgainstGlobalBudget;
    internal bool ReservedVolumeSlot => _reservedVolumeSlot;
    internal bool ReservedUnprofiledIoSlot => _reservedUnprofiledIoSlot;
    internal CoordinatorNestingToken? SyncNestingToken => _syncNestingToken;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner != null)
        {
            owner.ReleaseLease(this, Elapsed);
        }
    }
}
