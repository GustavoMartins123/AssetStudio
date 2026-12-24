#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Scheduling;

/// <summary>
/// Process-wide adaptive workload coordinator regulating CPU, I/O, memory, GPU, interactive,
/// and background lanes with per-lane locking, reserved interactive headroom, anti-starvation
/// fairness, independent per-volume storage sub-limits, and instance-scoped nested parallelism collapse.
/// </summary>
public sealed class GlobalWorkloadCoordinator : IDisposable
{
    public const int DefaultInteractiveBurstFairnessLimit = 8;

    private const int LaneCount = 6;

    private static readonly GlobalWorkloadCoordinator s_default = new();

    private static readonly WorkloadKind[] s_cpuSharedLanes =
    {
        WorkloadKind.CpuBound,
        WorkloadKind.MemoryBound,
        WorkloadKind.Background
    };

    public static GlobalWorkloadCoordinator Default => s_default;

    [ThreadStatic]
    private static List<SyncNestingEntry>? t_syncNestingEntries;

    private sealed class AsyncNestingNode
    {
        public readonly AsyncNestingNode? Parent;
        public readonly int Depth;
        public readonly int LaneMask;

        public AsyncNestingNode(AsyncNestingNode? parent, int depth, int laneMask)
        {
            Parent = parent;
            Depth = depth;
            LaneMask = laneMask;
        }
    }

    private sealed class SyncNestingEntry
    {
        public readonly object OwnerTag;
        public readonly WorkloadKind Kind;
        public readonly CoordinatorNestingToken Token;

        public SyncNestingEntry(
            object ownerTag,
            WorkloadKind kind,
            CoordinatorNestingToken token)
        {
            OwnerTag = ownerTag;
            Kind = kind;
            Token = token;
        }
    }

    private sealed class PressureState
    {
        public readonly double Ratio;
        public readonly double ParallelismScale;
        public readonly long Version;

        public PressureState(double ratio, double parallelismScale, long version)
        {
            Ratio = ratio;
            ParallelismScale = parallelismScale;
            Version = version;
        }
    }

    private sealed class VolumeState
    {
        public readonly string Key;
        public int MaxConcurrentReads;
        public double SaturationRatio;
        public int ActiveCount;

        public VolumeState(string key, int maxConcurrentReads, double saturationRatio)
        {
            Key = key;
            MaxConcurrentReads = Math.Max(1, maxConcurrentReads);
            SaturationRatio = ClampUnit(saturationRatio);
        }

        public int EffectiveLimit
        {
            get
            {
                int max = Volatile.Read(ref MaxConcurrentReads);
                double sat = Volatile.Read(ref SaturationRatio);
                if (sat <= 0.0)
                {
                    return Math.Max(1, max);
                }

                double factor = Math.Clamp(1.0 - sat, 0.0, 1.0);
                return Math.Clamp((int)Math.Ceiling(max * factor), 1, Math.Max(1, max));
            }
        }

        public bool TryReserveSlot()
        {
            while (true)
            {
                int current = Volatile.Read(ref ActiveCount);
                if (current >= EffectiveLimit)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref ActiveCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void ReleaseSlot()
        {
            int next = Interlocked.Decrement(ref ActiveCount);
            if (next < 0)
            {
                Interlocked.CompareExchange(ref ActiveCount, 0, next);
            }
        }
    }

    private sealed class Waiter : IDisposable
    {
        public readonly WorkloadKind Kind;
        public readonly WorkloadPriority Priority;
        public readonly string? VolumeKey;
        public readonly bool CountsAgainstGlobalBudget;
        public readonly long EnqueuedTimestamp;
        public readonly TaskCompletionSource<WorkloadLease>? AsyncTcs;
        public LinkedListNode<Waiter>? Node;
        public CancellationTokenRegistration Registration;
        public int HasRegistration;
        public bool Completed;
        public bool WasCancelled;
        public bool WasDisposed;
        public bool SyncSignaled;
        public bool ReservedVolumeSlot;
        public bool ReservedUnprofiledIoSlot;
        public CancellationToken CancelledToken;

        public Waiter(
            WorkloadKind kind,
            WorkloadPriority priority,
            string? volumeKey,
            bool countsAgainstGlobalBudget,
            bool isAsync)
        {
            Kind = kind;
            Priority = priority;
            VolumeKey = volumeKey;
            CountsAgainstGlobalBudget = countsAgainstGlobalBudget;
            EnqueuedTimestamp = Stopwatch.GetTimestamp();
            if (isAsync)
            {
                AsyncTcs = new TaskCompletionSource<WorkloadLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void SetRegistration(CancellationTokenRegistration registration)
        {
            Registration = registration;
            Volatile.Write(ref HasRegistration, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref HasRegistration, 0) == 0)
            {
                return;
            }

            CancellationTokenRegistration registration = Registration;
            Registration = default;
            registration.Dispose();
        }
    }

    private sealed class LaneState
    {
        public readonly WorkloadKind Kind;
        public readonly object Gate = new();
        public readonly LinkedList<Waiter> InteractiveWaiters = new();
        public readonly LinkedList<Waiter> NormalWaiters = new();
        public readonly LinkedList<Waiter> BackgroundWaiters = new();
        public int Active;
        public int PeakActive;
        public int QueuedCount;
        public int ConsecutiveInteractiveGrants;
        public int ConsecutiveNormalGrants;
        public long TotalAcquired;
        public long TotalCancelled;
        public double LatencyEwmaMs;

        public LaneState(WorkloadKind kind)
        {
            Kind = kind;
        }
    }

    private readonly struct GrantedWaiter
    {
        public readonly Waiter Waiter;
        public readonly WorkloadLease Lease;

        public GrantedWaiter(Waiter waiter, WorkloadLease lease)
        {
            Waiter = waiter;
            Lease = lease;
        }
    }

    private readonly int _effectiveCpuCores;
    private readonly int _interactiveBurstFairnessLimit;
    private readonly LaneState[] _lanes;
    private readonly ConcurrentDictionary<string, VolumeState> _volumes;
    private readonly AsyncLocal<AsyncNestingNode?> _asyncNesting = new();
    private readonly object _nestingIdentity = new();
    private readonly object _pressureGate = new();
    private readonly StringComparer _volumeComparer;

    private PressureState _pressureState = new(0.0, 1.0, 0L);
    private int _globalActiveWorkers;
    private int _peakActiveWorkers;
    private int _globalQueuedWaiters;
    private int _interactiveQueuedWaiters;
    private int _externalInteractiveWaitersHint;
    private int _globalDispatchCursor;
    private int _unprofiledIoActive;
    private int _maxGpuSlots;
    private int _activeGpuSlots;
    private int _lastDownstreamCapacityHint;

    private long _totalAcquired;
    private long _totalCancelled;
    private long _totalNestedCollapsed;
    private long _interactiveWaitEwmaMsBits;

    private double _cpuUtilizationRatio;
    private volatile bool _disposed;

    public GlobalWorkloadCoordinator(
        int? effectiveCpuCores = null,
        int interactiveBurstFairnessLimit = DefaultInteractiveBurstFairnessLimit,
        int? maxGpuSlots = null)
    {
        if (effectiveCpuCores.HasValue && effectiveCpuCores.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(effectiveCpuCores), effectiveCpuCores.Value, "Effective CPU cores must be positive.");
        }

        if (interactiveBurstFairnessLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(interactiveBurstFairnessLimit), interactiveBurstFairnessLimit, "Fairness limit cannot be negative.");
        }

        if (maxGpuSlots.HasValue && maxGpuSlots.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGpuSlots), maxGpuSlots.Value, "GPU slot budget must be positive.");
        }

        _effectiveCpuCores = effectiveCpuCores ?? DetectEffectiveCpuCores();
        _interactiveBurstFairnessLimit = interactiveBurstFairnessLimit;
        _maxGpuSlots = maxGpuSlots ?? _effectiveCpuCores;
        _volumeComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _volumes = new ConcurrentDictionary<string, VolumeState>(_volumeComparer);

        _lanes = new LaneState[LaneCount];
        for (int i = 0; i < LaneCount; i++)
        {
            _lanes[i] = new LaneState((WorkloadKind)i);
        }
    }

    public int EffectiveCpuCores => _effectiveCpuCores;
    public int InteractiveBurstFairnessLimit => _interactiveBurstFairnessLimit;

    public bool IsInsideCoordinatedWork => CurrentNestingDepth > 0;

    public int CurrentNestingDepth
    {
        get
        {
            int asyncDepth = _asyncNesting.Value?.Depth ?? 0;
            int syncDepth = CountActiveSyncNesting(kindFilter: null);
            return asyncDepth + syncDepth;
        }
    }

    public bool IsInsideLane(WorkloadKind kind)
    {
        int index = ValidateKindIndex(kind);
        int mask = 1 << index;
        var asyncNode = _asyncNesting.Value;
        if (asyncNode != null && (asyncNode.LaneMask & mask) != 0)
        {
            return true;
        }

        return CountActiveSyncNesting(kindFilter: kind) > 0;
    }

    public void UpdateMemoryPressure(double ratio, double parallelismScale)
    {
        PushMemoryPressure(ratio, parallelismScale);
    }

    internal long PushMemoryPressure(double ratio, double parallelismScale)
    {
        double clampedRatio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
        double clampedScale = double.IsFinite(parallelismScale) ? Math.Clamp(parallelismScale, 0.0, 1.0) : 1.0;
        long nextVersion;
        lock (_pressureGate)
        {
            nextVersion = _pressureState.Version + 1;
            Volatile.Write(ref _pressureState, new PressureState(clampedRatio, clampedScale, nextVersion));
        }

        if (!_disposed)
        {
            DispatchAllEligibleWaiters();
        }

        return nextVersion;
    }

    internal void ResetMemoryPressureIfCurrent(long version)
    {
        if (version <= 0)
        {
            return;
        }

        bool reset = false;
        lock (_pressureGate)
        {
            if (_pressureState.Version == version)
            {
                Volatile.Write(ref _pressureState, new PressureState(0.0, 1.0, version + 1));
                reset = true;
            }
        }

        if (reset && !_disposed)
        {
            DispatchAllEligibleWaiters();
        }
    }

    public void UpdateCpuLoad(double utilizationRatio)
    {
        double clamped = double.IsFinite(utilizationRatio) ? Math.Clamp(utilizationRatio, 0.0, 1.0) : 0.0;
        Volatile.Write(ref _cpuUtilizationRatio, clamped);
        if (!_disposed)
        {
            DispatchAllEligibleWaiters();
        }
    }

    public void RegisterVolumeProfile(string volumeKey, int maxConcurrentReads, double saturationRatio = 0.0)
    {
        if (string.IsNullOrWhiteSpace(volumeKey))
        {
            return;
        }

        int clampedMax = Math.Max(1, maxConcurrentReads);
        double clampedSat = ClampUnit(saturationRatio);
        string normalized = volumeKey.Trim();
        _volumes.AddOrUpdate(
            normalized,
            key => new VolumeState(key, clampedMax, clampedSat),
            (_, existing) =>
            {
                Volatile.Write(ref existing.MaxConcurrentReads, clampedMax);
                Volatile.Write(ref existing.SaturationRatio, clampedSat);
                return existing;
            });

        if (!_disposed)
        {
            DrainLane(_lanes[(int)WorkloadKind.IoBound]);
        }
    }

    public void UpdateVolumeSaturation(string volumeKey, double saturationRatio)
    {
        if (string.IsNullOrWhiteSpace(volumeKey))
        {
            return;
        }

        if (_volumes.TryGetValue(volumeKey.Trim(), out var state))
        {
            Volatile.Write(ref state.SaturationRatio, ClampUnit(saturationRatio));
            if (!_disposed)
            {
                DrainLane(_lanes[(int)WorkloadKind.IoBound]);
            }
        }
    }

    public void UpdateGpuSlotBudget(int maxConcurrentGpuOperations)
    {
        if (maxConcurrentGpuOperations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentGpuOperations), maxConcurrentGpuOperations, "GPU slot budget must be positive.");
        }

        Volatile.Write(ref _maxGpuSlots, maxConcurrentGpuOperations);
        if (!_disposed)
        {
            DrainLane(_lanes[(int)WorkloadKind.GpuBound]);
        }
    }

    public void AdjustExternalInteractiveWaiters(int delta)
    {
        if (ApplyExternalInteractiveWaitersDelta(delta) && !_disposed)
        {
            DispatchGlobalWaiters();
        }
    }

    internal bool ApplyExternalInteractiveWaitersDelta(int delta)
    {
        if (delta == 0)
        {
            return false;
        }

        while (true)
        {
            int current = Volatile.Read(ref _externalInteractiveWaitersHint);
            long sum = (long)current + delta;
            int next = sum <= 0L ? 0 : (sum >= int.MaxValue ? int.MaxValue : (int)sum);
            if (Interlocked.CompareExchange(ref _externalInteractiveWaitersHint, next, current) == current)
            {
                return delta < 0 && next == 0 && current > 0;
            }
        }
    }

    internal void WakeGlobalWaitersIfPending()
    {
        if (!_disposed && Volatile.Read(ref _globalQueuedWaiters) > 0)
        {
            DispatchGlobalWaiters();
        }
    }

    public void ReportObservedLatency(WorkloadKind kind, TimeSpan duration)
    {
        int index = ValidateKindIndex(kind);
        double ms = Math.Max(0.0, duration.TotalMilliseconds);
        if (!double.IsFinite(ms))
        {
            return;
        }

        var lane = _lanes[index];
        lock (lane.Gate)
        {
            lane.LatencyEwmaMs = UpdateEwma(lane.LatencyEwmaMs, ms);
        }
    }

    public int GetEffectiveConcurrency(
        WorkloadKind kind,
        WorkloadPriority priority = WorkloadPriority.Normal,
        string? volumeKey = null,
        int downstreamCapacityHint = 0)
    {
        ValidateKindIndex(kind);
        if (downstreamCapacityHint > 0)
        {
            Volatile.Write(ref _lastDownstreamCapacityHint, downstreamCapacityHint);
        }

        int limit = ComputeLaneEffectiveLimit(kind, priority, NormalizeVolumeKey(volumeKey));
        if (downstreamCapacityHint > 0)
        {
            limit = Math.Min(limit, downstreamCapacityHint);
        }

        return Math.Max(1, limit);
    }

    public int GetRecommendedDegreeOfParallelism(
        WorkloadKind kind,
        WorkloadPriority priority,
        int requestedMax,
        string? volumeKey = null,
        int downstreamCapacityHint = 0)
    {
        string? normalizedVolume = NormalizeVolumeKey(volumeKey);
        int effectiveLimit = GetEffectiveConcurrency(kind, priority, normalizedVolume, downstreamCapacityHint);
        int effective = requestedMax > 0 ? Math.Min(effectiveLimit, requestedMax) : effectiveLimit;

        if (CurrentNestingDepth > 0)
        {
            int activeWorkers = GetActiveWorkerCountForCapacity(kind, normalizedVolume);
            int spare = Math.Max(0, effectiveLimit - activeWorkers);
            if (spare <= 1)
            {
                Interlocked.Increment(ref _totalNestedCollapsed);
                return 1;
            }

            effective = Math.Min(effective, spare);
        }

        return Math.Max(1, effective);
    }

    public bool TryAcquireLease(WorkloadDescriptor descriptor, out WorkloadLease? lease)
    {
        return TryAcquireLeaseCore(descriptor, allowReentrantPassThrough: true, out lease);
    }

    private bool TryAcquireLeaseCore(
        WorkloadDescriptor descriptor,
        bool allowReentrantPassThrough,
        out WorkloadLease? lease)
    {
        ValidateKindIndex(descriptor.Kind);
        ThrowIfDisposed();

        string? normalizedVolume = NormalizeVolumeKey(descriptor.VolumeKey);
        if (descriptor.DownstreamCapacityHint > 0)
        {
            Volatile.Write(ref _lastDownstreamCapacityHint, descriptor.DownstreamCapacityHint);
        }

        if (allowReentrantPassThrough && IsInsideLane(descriptor.Kind))
        {
            Interlocked.Increment(ref _totalNestedCollapsed);
            lease = new WorkloadLease(
                this,
                descriptor.Kind,
                descriptor.Priority,
                normalizedVolume,
                countsAgainstGlobalBudget: false,
                isReentrantPassThrough: true,
                syncNestingToken: null,
                reservedVolumeSlot: false,
                reservedUnprofiledIoSlot: false,
                Stopwatch.GetTimestamp());
            return true;
        }

        bool countsGlobal = SharesGlobalCpuBudget(descriptor.Kind);
        var lane = _lanes[(int)descriptor.Kind];

        lock (lane.Gate)
        {
            ThrowIfDisposed();
            if (TryCommitImmediateGrantLocked(
                lane,
                descriptor.Priority,
                normalizedVolume,
                countsGlobal,
                out var reservedVolume,
                out bool reservedUnprofiledIo))
            {
                if (IsInteractiveWaiter(descriptor.Kind, descriptor.Priority))
                {
                    UpdateInteractiveWaitEwma(0.0);
                }

                lease = CreateActiveLease(
                    descriptor.Kind,
                    descriptor.Priority,
                    normalizedVolume,
                    countsGlobal,
                    syncNestingToken: null,
                    reservedVolume != null,
                    reservedUnprofiledIo);
                return true;
            }
        }

        lease = null;
        return false;
    }

    public ValueTask<WorkloadLease> AcquireLeaseAsync(
        WorkloadDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ValidateKindIndex(descriptor.Kind);
        if (_disposed)
        {
            return ValueTask.FromException<WorkloadLease>(new ObjectDisposedException(nameof(GlobalWorkloadCoordinator)));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<WorkloadLease>(cancellationToken);
        }

        string? normalizedVolume = NormalizeVolumeKey(descriptor.VolumeKey);
        if (descriptor.DownstreamCapacityHint > 0)
        {
            Volatile.Write(ref _lastDownstreamCapacityHint, descriptor.DownstreamCapacityHint);
        }

        if (IsInsideLane(descriptor.Kind))
        {
            Interlocked.Increment(ref _totalNestedCollapsed);
            return ValueTask.FromResult(new WorkloadLease(
                this,
                descriptor.Kind,
                descriptor.Priority,
                normalizedVolume,
                countsAgainstGlobalBudget: false,
                isReentrantPassThrough: true,
                syncNestingToken: null,
                reservedVolumeSlot: false,
                reservedUnprofiledIoSlot: false,
                Stopwatch.GetTimestamp()));
        }

        bool countsGlobal = SharesGlobalCpuBudget(descriptor.Kind);
        var lane = _lanes[(int)descriptor.Kind];
        Waiter waiter;

        lock (lane.Gate)
        {
            if (_disposed)
            {
                return ValueTask.FromException<WorkloadLease>(new ObjectDisposedException(nameof(GlobalWorkloadCoordinator)));
            }

            if (TryCommitImmediateGrantLocked(
                lane,
                descriptor.Priority,
                normalizedVolume,
                countsGlobal,
                out var reservedVolume,
                out bool reservedUnprofiledIo))
            {
                if (IsInteractiveWaiter(descriptor.Kind, descriptor.Priority))
                {
                    UpdateInteractiveWaitEwma(0.0);
                }

                return ValueTask.FromResult(CreateActiveLease(
                    descriptor.Kind,
                    descriptor.Priority,
                    normalizedVolume,
                    countsGlobal,
                    syncNestingToken: null,
                    reservedVolume != null,
                    reservedUnprofiledIo));
            }

            waiter = new Waiter(descriptor.Kind, descriptor.Priority, normalizedVolume, countsGlobal, isAsync: true);
            EnqueueWaiterLocked(lane, waiter);
        }

        AttachCancellation(waiter, cancellationToken);

        // Re-check eligibility after publishing the waiter to close the lost-wakeup window.
        if (countsGlobal)
        {
            DispatchGlobalWaiters();
        }
        else
        {
            DrainLane(lane);
        }

        return new ValueTask<WorkloadLease>(waiter.AsyncTcs!.Task);
    }

    public WorkloadLease AcquireLease(
        WorkloadDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ValidateKindIndex(descriptor.Kind);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        string? normalizedVolume = NormalizeVolumeKey(descriptor.VolumeKey);
        if (descriptor.DownstreamCapacityHint > 0)
        {
            Volatile.Write(ref _lastDownstreamCapacityHint, descriptor.DownstreamCapacityHint);
        }

        if (IsInsideLane(descriptor.Kind))
        {
            Interlocked.Increment(ref _totalNestedCollapsed);
            return new WorkloadLease(
                this,
                descriptor.Kind,
                descriptor.Priority,
                normalizedVolume,
                countsAgainstGlobalBudget: false,
                isReentrantPassThrough: true,
                syncNestingToken: null,
                reservedVolumeSlot: false,
                reservedUnprofiledIoSlot: false,
                Stopwatch.GetTimestamp());
        }

        bool countsGlobal = SharesGlobalCpuBudget(descriptor.Kind);
        var lane = _lanes[(int)descriptor.Kind];
        Waiter? waiter = null;
        bool reservedVolumeSlot = false;
        bool reservedUnprofiledIoSlot = false;

        lock (lane.Gate)
        {
            ThrowIfDisposed();
            if (TryCommitImmediateGrantLocked(
                lane,
                descriptor.Priority,
                normalizedVolume,
                countsGlobal,
                out var reservedVolume,
                out bool reservedUnprofiledIo))
            {
                if (IsInteractiveWaiter(descriptor.Kind, descriptor.Priority))
                {
                    UpdateInteractiveWaitEwma(0.0);
                }

                var token = EnterThreadNesting(descriptor.Kind);
                return CreateActiveLease(
                    descriptor.Kind,
                    descriptor.Priority,
                    normalizedVolume,
                    countsGlobal,
                    token,
                    reservedVolume != null,
                    reservedUnprofiledIo);
            }

            waiter = new Waiter(descriptor.Kind, descriptor.Priority, normalizedVolume, countsGlobal, isAsync: false);
            EnqueueWaiterLocked(lane, waiter);
        }

        AttachCancellation(waiter, cancellationToken);

        if (countsGlobal)
        {
            DispatchGlobalWaiters();
        }
        else
        {
            DrainLane(lane);
        }

        bool wasDisposed;
        bool wasCancelled;
        lock (waiter)
        {
            while (!waiter.SyncSignaled)
            {
                Monitor.Wait(waiter);
            }

            wasCancelled = waiter.WasCancelled;
            wasDisposed = waiter.WasDisposed;
            reservedVolumeSlot = waiter.ReservedVolumeSlot;
            reservedUnprofiledIoSlot = waiter.ReservedUnprofiledIoSlot;
        }

        waiter.Dispose();

        if (wasCancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (wasDisposed)
        {
            throw new ObjectDisposedException(nameof(GlobalWorkloadCoordinator));
        }

        var nestingToken = EnterThreadNesting(descriptor.Kind);
        return CreateActiveLease(
            descriptor.Kind,
            descriptor.Priority,
            normalizedVolume,
            countsGlobal,
            nestingToken,
            reservedVolumeSlot,
            reservedUnprofiledIoSlot);
    }

    public async Task<T> RunAsync<T>(
        WorkloadDescriptor descriptor,
        Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var lease = await AcquireLeaseAsync(descriptor, cancellationToken).ConfigureAwait(false);
        var previous = PushAsyncNesting(descriptor.Kind);
        try
        {
            return await work(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _asyncNesting.Value = previous;
        }
    }

    public async Task RunAsync(
        WorkloadDescriptor descriptor,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var lease = await AcquireLeaseAsync(descriptor, cancellationToken).ConfigureAwait(false);
        var previous = PushAsyncNesting(descriptor.Kind);
        try
        {
            await work(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _asyncNesting.Value = previous;
        }
    }

    public async ValueTask<TResult> RunValueTaskAsync<TState, TResult>(
        WorkloadDescriptor descriptor,
        TState state,
        Func<TState, CancellationToken, ValueTask<TResult>> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var lease = await AcquireLeaseAsync(descriptor, cancellationToken).ConfigureAwait(false);
        var previous = PushAsyncNesting(descriptor.Kind);
        try
        {
            return await work(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _asyncNesting.Value = previous;
        }
    }

    public async Task ForEachAsync<T>(
        IEnumerable<T> source,
        WorkloadDescriptor descriptor,
        Func<T, CancellationToken, ValueTask> body,
        int maxDegreeOfParallelism = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(body);
        ThrowIfDisposed();

        bool isNested = CurrentNestingDepth > 0;
        int dop = GetRecommendedDegreeOfParallelism(
            descriptor.Kind,
            descriptor.Priority,
            maxDegreeOfParallelism,
            descriptor.VolumeKey,
            descriptor.DownstreamCapacityHint);

        if (dop <= 1)
        {
            if (isNested)
            {
                foreach (var item in source)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await body(item, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            using var lease = await AcquireLeaseAsync(descriptor, cancellationToken).ConfigureAwait(false);
            var previous = PushAsyncNesting(descriptor.Kind);
            try
            {
                foreach (var item in source)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await body(item, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _asyncNesting.Value = previous;
            }

            return;
        }

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = dop,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(source, options, async (item, ct) =>
        {
            WorkloadLease? lease = null;
            AsyncNestingNode? previous = null;
            bool pushedNesting = false;
            try
            {
                if (isNested)
                {
                    TryAcquireLeaseCore(descriptor, allowReentrantPassThrough: false, out lease);
                }
                else
                {
                    lease = await AcquireLeaseAsync(descriptor, ct).ConfigureAwait(false);
                }

                previous = PushAsyncNesting(descriptor.Kind);
                pushedNesting = true;
                await body(item, ct).ConfigureAwait(false);
            }
            finally
            {
                if (pushedNesting)
                {
                    _asyncNesting.Value = previous;
                }

                lease?.Dispose();
            }
        }).ConfigureAwait(false);
    }

    public void RunParallelFor(
        int fromInclusive,
        int toExclusive,
        WorkloadDescriptor descriptor,
        Action<int> body,
        int maxDegreeOfParallelism = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ThrowIfDisposed();

        if (fromInclusive >= toExclusive)
        {
            return;
        }

        bool isNested = CurrentNestingDepth > 0;
        int totalItems = toExclusive - fromInclusive;
        int requested = maxDegreeOfParallelism > 0 ? Math.Min(maxDegreeOfParallelism, totalItems) : totalItems;
        int dop = GetRecommendedDegreeOfParallelism(
            descriptor.Kind,
            descriptor.Priority,
            requested,
            descriptor.VolumeKey,
            descriptor.DownstreamCapacityHint);

        WorkloadLease? primaryLease = null;
        try
        {
            if (isNested)
            {
                if (!IsInsideLane(descriptor.Kind) && !SharesGlobalCpuBudget(descriptor.Kind))
                {
                    TryAcquireLeaseCore(descriptor, allowReentrantPassThrough: false, out primaryLease);
                }
            }
            else
            {
                primaryLease = AcquireLease(descriptor, cancellationToken);
            }

            if (dop <= 1)
            {
                for (int i = fromInclusive; i < toExclusive; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    body(i);
                }

                return;
            }

            var extraLeases = new List<WorkloadLease>(Math.Max(0, dop - 1));
            for (int i = 1; i < dop; i++)
            {
                if (!TryAcquireLeaseCore(descriptor, allowReentrantPassThrough: false, out var extraLease) || extraLease == null)
                {
                    break;
                }

                extraLeases.Add(extraLease);
            }

            if (extraLeases.Count == 0)
            {
                for (int i = fromInclusive; i < toExclusive; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    body(i);
                }

                return;
            }

            int nextOffset = -1;
            Exception? firstError = null;
            var workerTasks = new Task[extraLeases.Count];
            int startedCount = 0;

            void RunWorkerLoop(WorkloadLease? workerLease, bool ownsThreadNesting)
            {
                CoordinatorNestingToken? threadToken = null;
                AsyncNestingNode? previousAsync = null;
                if (ownsThreadNesting)
                {
                    threadToken = EnterThreadNesting(descriptor.Kind);
                    previousAsync = PushAsyncNesting(descriptor.Kind);
                }

                try
                {
                    while (Volatile.Read(ref firstError) == null)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int offset = Interlocked.Increment(ref nextOffset);
                        if ((uint)offset >= (uint)totalItems)
                        {
                            break;
                        }

                        body(fromInclusive + offset);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstError, ex, null);
                }
                finally
                {
                    if (ownsThreadNesting)
                    {
                        _asyncNesting.Value = previousAsync;
                        if (threadToken != null)
                        {
                            Volatile.Write(ref threadToken.Active, 0);
                        }
                    }

                    workerLease?.Dispose();
                }
            }

            try
            {
                for (int i = 0; i < extraLeases.Count; i++)
                {
                    var capturedLease = extraLeases[i];
                    workerTasks[i] = Task.Run(() => RunWorkerLoop(capturedLease, ownsThreadNesting: true), CancellationToken.None);
                    startedCount++;
                }
            }
            catch (Exception startEx)
            {
                Interlocked.CompareExchange(ref firstError, startEx, null);
                for (int j = startedCount; j < extraLeases.Count; j++)
                {
                    extraLeases[j].Dispose();
                }

                WaitForStartedWorkers(workerTasks, startedCount);
                ExceptionDispatchInfo.Capture(startEx).Throw();
            }

            RunWorkerLoop(workerLease: null, ownsThreadNesting: false);
            WaitForStartedWorkers(workerTasks, startedCount);

            var captured = Volatile.Read(ref firstError);
            if (captured != null)
            {
                ExceptionDispatchInfo.Capture(captured).Throw();
            }
        }
        finally
        {
            primaryLease?.Dispose();
        }
    }

    public CoordinatorTelemetrySnapshot GetTelemetrySnapshot()
    {
        var laneSnapshots = new Dictionary<WorkloadKind, CoordinatorLaneSnapshot>(LaneCount);
        int totalQueued = 0;
        double maxVolumeSaturation = 0.0;

        foreach (var pair in _volumes)
        {
            double sat = Volatile.Read(ref pair.Value.SaturationRatio);
            if (sat > maxVolumeSaturation)
            {
                maxVolumeSaturation = sat;
            }
        }

        for (int i = 0; i < LaneCount; i++)
        {
            var lane = _lanes[i];
            int effective = ComputeLaneEffectiveLimit(lane.Kind, WorkloadPriority.Normal, volumeKey: null);
            lock (lane.Gate)
            {
                int qInt = lane.InteractiveWaiters.Count;
                int qNorm = lane.NormalWaiters.Count;
                int qBg = lane.BackgroundWaiters.Count;
                totalQueued += qInt + qNorm + qBg;
                laneSnapshots[lane.Kind] = new CoordinatorLaneSnapshot(
                    Kind: lane.Kind,
                    EffectiveLimit: effective,
                    ActiveCount: lane.Active,
                    QueuedInteractiveCount: qInt,
                    QueuedNormalCount: qNorm,
                    QueuedBackgroundCount: qBg,
                    ObservedLatencyMs: lane.LatencyEwmaMs,
                    TotalAcquired: lane.TotalAcquired,
                    TotalCancelled: lane.TotalCancelled);
            }
        }

        PressureState pressureState = Volatile.Read(ref _pressureState);
        int maxGpu = Math.Max(1, Volatile.Read(ref _maxGpuSlots));
        int activeGpu = Math.Max(0, Volatile.Read(ref _activeGpuSlots));
        var pressure = new AdaptivePressureSnapshot(
            AvailableCpuCores: _effectiveCpuCores,
            CpuUtilizationRatio: Volatile.Read(ref _cpuUtilizationRatio),
            MemoryPressureRatio: pressureState.Ratio,
            MemoryParallelismScale: pressureState.ParallelismScale,
            ObservedInteractiveLatencyMs: laneSnapshots[WorkloadKind.LatencySensitive].ObservedLatencyMs,
            ObservedCpuLatencyMs: laneSnapshots[WorkloadKind.CpuBound].ObservedLatencyMs,
            ObservedIoLatencyMs: laneSnapshots[WorkloadKind.IoBound].ObservedLatencyMs,
            StorageSaturationRatio: maxVolumeSaturation,
            PendingOperationsCount: totalQueued,
            DownstreamCapacityHint: Volatile.Read(ref _lastDownstreamCapacityHint),
            AvailableGpuSlots: Math.Max(0, maxGpu - activeGpu),
            MaxGpuSlots: maxGpu);

        return new CoordinatorTelemetrySnapshot(
            GlobalActiveWorkers: Volatile.Read(ref _globalActiveWorkers),
            GlobalWorkerLimit: ComputeGlobalWorkerLimit(WorkloadPriority.Normal),
            PeakActiveWorkers: Volatile.Read(ref _peakActiveWorkers),
            TotalQueuedOperations: totalQueued,
            TotalAcquired: Interlocked.Read(ref _totalAcquired),
            TotalCancelled: Interlocked.Read(ref _totalCancelled),
            TotalNestedCollapsed: Interlocked.Read(ref _totalNestedCollapsed),
            InteractiveWaitEwmaMs: ReadInteractiveWaitEwmaMs(),
            Pressure: pressure,
            Lanes: laneSnapshots);
    }

    internal void ReleaseLease(WorkloadLease lease, TimeSpan elapsed)
    {
        if (lease.SyncNestingToken != null)
        {
            Volatile.Write(ref lease.SyncNestingToken.Active, 0);
        }

        if (lease.IsReentrantPassThrough)
        {
            return;
        }

        var lane = _lanes[(int)lease.Kind];
        double elapsedMs = Math.Max(0.0, elapsed.TotalMilliseconds);

        lock (lane.Gate)
        {
            if (lane.Active > 0)
            {
                lane.Active--;
            }

            if (double.IsFinite(elapsedMs))
            {
                lane.LatencyEwmaMs = UpdateEwma(lane.LatencyEwmaMs, elapsedMs);
            }
        }

        if (lease.ReservedVolumeSlot && lease.Kind == WorkloadKind.IoBound && lease.VolumeKey != null && _volumes.TryGetValue(lease.VolumeKey, out var volumeState))
        {
            volumeState.ReleaseSlot();
        }
        else if (lease.ReservedUnprofiledIoSlot && lease.Kind == WorkloadKind.IoBound)
        {
            DecrementNonNegative(ref _unprofiledIoActive);
        }

        if (lease.Kind == WorkloadKind.GpuBound)
        {
            ReleaseGpuSlot();
        }

        if (lease.CountsAgainstGlobalBudget)
        {
            DecrementNonNegative(ref _globalActiveWorkers);
        }

        if (_disposed)
        {
            return;
        }

        if (lease.CountsAgainstGlobalBudget && Volatile.Read(ref _globalQueuedWaiters) > 0)
        {
            DispatchGlobalWaiters();
        }
        else
        {
            DrainLane(lane);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var cancelledWaiters = new List<Waiter>();

        for (int i = 0; i < LaneCount; i++)
        {
            var lane = _lanes[i];
            lock (lane.Gate)
            {
                CollectAndClearWaitersLocked(lane, lane.InteractiveWaiters, cancelledWaiters);
                CollectAndClearWaitersLocked(lane, lane.NormalWaiters, cancelledWaiters);
                CollectAndClearWaitersLocked(lane, lane.BackgroundWaiters, cancelledWaiters);
            }
        }

        var disposedEx = new ObjectDisposedException(nameof(GlobalWorkloadCoordinator));
        for (int i = 0; i < cancelledWaiters.Count; i++)
        {
            var waiter = cancelledWaiters[i];
            waiter.Dispose();
            if (waiter.AsyncTcs != null)
            {
                waiter.AsyncTcs.TrySetException(disposedEx);
            }
            else
            {
                lock (waiter)
                {
                    waiter.SyncSignaled = true;
                    Monitor.PulseAll(waiter);
                }
            }
        }
    }

    private static void WaitForStartedWorkers(Task[] workerTasks, int startedCount)
    {
        if (startedCount <= 0)
        {
            return;
        }

        if (startedCount == workerTasks.Length)
        {
            Task.WaitAll(workerTasks);
            return;
        }

        var started = new Task[startedCount];
        Array.Copy(workerTasks, started, startedCount);
        Task.WaitAll(started);
    }

    private void CollectAndClearWaitersLocked(LaneState lane, LinkedList<Waiter> queue, List<Waiter> target)
    {
        while (queue.First != null)
        {
            var node = queue.First;
            queue.RemoveFirst();
            var waiter = node.Value;
            waiter.Node = null;
            if (waiter.Completed)
            {
                continue;
            }

            waiter.Completed = true;
            waiter.WasDisposed = true;
            lane.QueuedCount = Math.Max(0, lane.QueuedCount - 1);
            if (waiter.CountsAgainstGlobalBudget)
            {
                DecrementNonNegative(ref _globalQueuedWaiters);
            }

            if (IsInteractiveWaiter(waiter.Kind, waiter.Priority))
            {
                DecrementNonNegative(ref _interactiveQueuedWaiters);
            }

            target.Add(waiter);
        }
    }

    private void AttachCancellation(Waiter waiter, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return;
        }

        var registration = cancellationToken.Register(static state =>
        {
            var (coordinator, target, token) = ((GlobalWorkloadCoordinator, Waiter, CancellationToken))state!;
            coordinator.CancelWaiter(target, token);
        }, (this, waiter, cancellationToken));

        var lane = _lanes[(int)waiter.Kind];
        bool disposeImmediately;
        lock (lane.Gate)
        {
            if (waiter.Completed)
            {
                disposeImmediately = true;
            }
            else
            {
                waiter.SetRegistration(registration);
                disposeImmediately = false;
            }
        }

        if (disposeImmediately)
        {
            registration.Dispose();
        }
    }

    private void CancelWaiter(Waiter waiter, CancellationToken cancellationToken)
    {
        var lane = _lanes[(int)waiter.Kind];
        bool removed = false;

        lock (lane.Gate)
        {
            if (!waiter.Completed && waiter.Node != null)
            {
                var queue = GetQueueForPriority(lane, waiter.Priority);
                queue.Remove(waiter.Node);
                waiter.Node = null;
                waiter.Completed = true;
                waiter.WasCancelled = true;
                waiter.CancelledToken = cancellationToken;
                lane.QueuedCount = Math.Max(0, lane.QueuedCount - 1);
                lane.TotalCancelled++;
                Interlocked.Increment(ref _totalCancelled);

                if (waiter.CountsAgainstGlobalBudget)
                {
                    DecrementNonNegative(ref _globalQueuedWaiters);
                }

                if (IsInteractiveWaiter(waiter.Kind, waiter.Priority))
                {
                    DecrementNonNegative(ref _interactiveQueuedWaiters);
                }

                removed = true;
            }
        }

        if (!removed)
        {
            return;
        }

        waiter.Dispose();
        if (waiter.AsyncTcs != null)
        {
            waiter.AsyncTcs.TrySetCanceled(cancellationToken);
        }
        else
        {
            lock (waiter)
            {
                waiter.SyncSignaled = true;
                Monitor.PulseAll(waiter);
            }
        }

        if (!_disposed && waiter.CountsAgainstGlobalBudget && Volatile.Read(ref _globalQueuedWaiters) > 0)
        {
            DispatchGlobalWaiters();
        }
    }

    private bool TryCommitImmediateGrantLocked(
        LaneState lane,
        WorkloadPriority priority,
        string? normalizedVolume,
        bool countsGlobal,
        out VolumeState? reservedVolume,
        out bool reservedUnprofiledIo)
    {
        reservedVolume = null;
        reservedUnprofiledIo = false;

        if (HasHigherPriorityWaitersBlocked(lane, priority, normalizedVolume))
        {
            return false;
        }

        if (lane.Kind == WorkloadKind.IoBound)
        {
            if (normalizedVolume != null && _volumes.TryGetValue(normalizedVolume, out var volumeState))
            {
                if (!volumeState.TryReserveSlot())
                {
                    return false;
                }

                reservedVolume = volumeState;
            }
            else
            {
                if (!TryReserveUnprofiledIoSlot(priority))
                {
                    return false;
                }

                reservedUnprofiledIo = true;
            }
        }
        else
        {
            int laneLimit = ComputeLaneEffectiveLimit(lane.Kind, priority, normalizedVolume);
            if (lane.Active >= laneLimit)
            {
                return false;
            }
        }

        bool reservedGpu = false;
        if (lane.Kind == WorkloadKind.GpuBound)
        {
            if (!TryReserveGpuSlot())
            {
                return false;
            }

            reservedGpu = true;
        }

        if (countsGlobal && !TryReserveGlobalSlot(lane.Kind, priority))
        {
            reservedVolume?.ReleaseSlot();
            if (reservedUnprofiledIo)
            {
                DecrementNonNegative(ref _unprofiledIoActive);
            }

            if (reservedGpu)
            {
                ReleaseGpuSlot();
            }

            return false;
        }

        lane.Active++;
        if (lane.Active > lane.PeakActive)
        {
            lane.PeakActive = lane.Active;
        }

        lane.TotalAcquired++;
        Interlocked.Increment(ref _totalAcquired);
        return true;
    }

    private bool HasHigherPriorityWaitersBlocked(LaneState lane, WorkloadPriority priority, string? normalizedVolume)
    {
        if (lane.Kind == WorkloadKind.IoBound)
        {
            if (normalizedVolume != null && _volumes.ContainsKey(normalizedVolume))
            {
                if (priority < WorkloadPriority.Interactive && HasQueuedWaiterForVolume(lane.InteractiveWaiters, normalizedVolume))
                {
                    return true;
                }

                if (priority <= WorkloadPriority.Background && HasQueuedWaiterForVolume(lane.NormalWaiters, normalizedVolume))
                {
                    return true;
                }

                return false;
            }

            if (priority < WorkloadPriority.Interactive && HasQueuedUnprofiledIoWaiter(lane.InteractiveWaiters))
            {
                return true;
            }

            if (priority <= WorkloadPriority.Background && HasQueuedUnprofiledIoWaiter(lane.NormalWaiters))
            {
                return true;
            }

            return false;
        }

        if (priority < WorkloadPriority.Interactive && lane.InteractiveWaiters.Count > 0)
        {
            return true;
        }

        if (priority <= WorkloadPriority.Background && lane.NormalWaiters.Count > 0)
        {
            return true;
        }

        if (lane.Kind != WorkloadKind.LatencySensitive
            && priority <= WorkloadPriority.Background
            && HasPendingInteractivePressure())
        {
            return true;
        }

        return false;
    }

    private bool HasQueuedWaiterForVolume(LinkedList<Waiter> queue, string normalizedVolume)
    {
        for (var node = queue.First; node != null; node = node.Next)
        {
            if (!node.Value.Completed && node.Value.VolumeKey != null && _volumeComparer.Equals(node.Value.VolumeKey, normalizedVolume))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasQueuedUnprofiledIoWaiter(LinkedList<Waiter> queue)
    {
        for (var node = queue.First; node != null; node = node.Next)
        {
            var candidate = node.Value;
            if (!candidate.Completed && (candidate.VolumeKey == null || !_volumes.ContainsKey(candidate.VolumeKey)))
            {
                return true;
            }
        }

        return false;
    }

    private void EnqueueWaiterLocked(LaneState lane, Waiter waiter)
    {
        var queue = GetQueueForPriority(lane, waiter.Priority);
        var cursor = queue.Last;
        while (cursor != null && cursor.Value.Priority < waiter.Priority)
        {
            cursor = cursor.Previous;
        }

        waiter.Node = cursor == null
            ? queue.AddFirst(waiter)
            : queue.AddAfter(cursor, waiter);

        lane.QueuedCount++;
        if (waiter.CountsAgainstGlobalBudget)
        {
            Interlocked.Increment(ref _globalQueuedWaiters);
        }

        if (IsInteractiveWaiter(waiter.Kind, waiter.Priority))
        {
            Interlocked.Increment(ref _interactiveQueuedWaiters);
        }
    }

    private void DispatchAllEligibleWaiters()
    {
        DrainLane(_lanes[(int)WorkloadKind.IoBound]);
        DrainLane(_lanes[(int)WorkloadKind.GpuBound]);
        DispatchGlobalWaiters();
    }

    private void DispatchGlobalWaiters()
    {
        if (_disposed || Volatile.Read(ref _globalQueuedWaiters) <= 0)
        {
            return;
        }

        DrainLane(_lanes[(int)WorkloadKind.LatencySensitive]);

        int start = (Interlocked.Increment(ref _globalDispatchCursor) & int.MaxValue) % s_cpuSharedLanes.Length;
        for (int i = 0; i < s_cpuSharedLanes.Length; i++)
        {
            var kind = s_cpuSharedLanes[(start + i) % s_cpuSharedLanes.Length];
            DrainLane(_lanes[(int)kind], onlyInteractive: true);
        }

        for (int i = 0; i < s_cpuSharedLanes.Length; i++)
        {
            var kind = s_cpuSharedLanes[(start + i) % s_cpuSharedLanes.Length];
            DrainLane(_lanes[(int)kind]);
        }
    }

    private void DrainLane(LaneState lane, bool onlyInteractive = false)
    {
        if (_disposed || Volatile.Read(ref lane.QueuedCount) <= 0)
        {
            return;
        }

        List<GrantedWaiter>? granted = null;

        lock (lane.Gate)
        {
            if (_disposed)
            {
                return;
            }

            while (lane.QueuedCount > 0)
            {
                var selected = SelectAndReserveNextWaiterLocked(lane, onlyInteractive);
                if (selected == null)
                {
                    break;
                }

                lane.Active++;
                if (lane.Active > lane.PeakActive)
                {
                    lane.PeakActive = lane.Active;
                }

                lane.TotalAcquired++;
                Interlocked.Increment(ref _totalAcquired);

                if (IsInteractiveWaiter(selected.Kind, selected.Priority))
                {
                    double waitMs = Stopwatch.GetElapsedTime(selected.EnqueuedTimestamp).TotalMilliseconds;
                    if (double.IsFinite(waitMs))
                    {
                        UpdateInteractiveWaitEwma(waitMs);
                    }
                }

                var lease = CreateActiveLease(
                    selected.Kind,
                    selected.Priority,
                    selected.VolumeKey,
                    selected.CountsAgainstGlobalBudget,
                    syncNestingToken: null,
                    selected.ReservedVolumeSlot,
                    selected.ReservedUnprofiledIoSlot);
                granted ??= new List<GrantedWaiter>(4);
                granted.Add(new GrantedWaiter(selected, lease));
            }
        }

        if (granted == null)
        {
            return;
        }

        for (int i = 0; i < granted.Count; i++)
        {
            CompleteGrantedWaiter(granted[i]);
        }
    }

    private Waiter? SelectAndReserveNextWaiterLocked(LaneState lane, bool onlyInteractive)
    {
        bool hasInteractive = lane.InteractiveWaiters.Count > 0;
        bool hasNormal = lane.NormalWaiters.Count > 0;
        bool hasBackground = lane.BackgroundWaiters.Count > 0;

        if (onlyInteractive)
        {
            if (!hasInteractive)
            {
                return null;
            }

            if (_interactiveBurstFairnessLimit > 0
                && (hasNormal || hasBackground)
                && lane.ConsecutiveInteractiveGrants >= _interactiveBurstFairnessLimit)
            {
                return null;
            }

            var interactive = TryDequeueAndReserveFromQueueLocked(lane, lane.InteractiveWaiters);
            if (interactive != null)
            {
                lane.ConsecutiveInteractiveGrants = (hasNormal || hasBackground) ? lane.ConsecutiveInteractiveGrants + 1 : 0;
            }

            return interactive;
        }

        if (!hasInteractive && !hasNormal && !hasBackground)
        {
            return null;
        }

        bool preferLowerForFairness = _interactiveBurstFairnessLimit > 0
            && hasInteractive
            && (hasNormal || hasBackground)
            && lane.ConsecutiveInteractiveGrants >= _interactiveBurstFairnessLimit;

        if (preferLowerForFairness)
        {
            var fairNormal = TryDequeueAndReserveFromQueueLocked(lane, lane.NormalWaiters);
            if (fairNormal != null)
            {
                lane.ConsecutiveInteractiveGrants = 0;
                lane.ConsecutiveNormalGrants = hasBackground ? lane.ConsecutiveNormalGrants + 1 : 0;
                return fairNormal;
            }

            var fairBg = TryDequeueAndReserveFromQueueLocked(lane, lane.BackgroundWaiters);
            if (fairBg != null)
            {
                lane.ConsecutiveInteractiveGrants = 0;
                lane.ConsecutiveNormalGrants = 0;
                return fairBg;
            }
        }

        if (hasInteractive)
        {
            var interactive = TryDequeueAndReserveFromQueueLocked(lane, lane.InteractiveWaiters);
            if (interactive != null)
            {
                lane.ConsecutiveInteractiveGrants = (hasNormal || hasBackground) ? lane.ConsecutiveInteractiveGrants + 1 : 0;
                return interactive;
            }
        }

        bool preferBgForFairness = _interactiveBurstFairnessLimit > 0
            && hasNormal
            && hasBackground
            && lane.ConsecutiveNormalGrants >= _interactiveBurstFairnessLimit;

        if (preferBgForFairness)
        {
            var fairBg = TryDequeueAndReserveFromQueueLocked(lane, lane.BackgroundWaiters);
            if (fairBg != null)
            {
                lane.ConsecutiveNormalGrants = 0;
                return fairBg;
            }
        }

        if (hasNormal)
        {
            var normal = TryDequeueAndReserveFromQueueLocked(lane, lane.NormalWaiters);
            if (normal != null)
            {
                lane.ConsecutiveNormalGrants = hasBackground ? lane.ConsecutiveNormalGrants + 1 : 0;
                return normal;
            }
        }

        if (hasBackground)
        {
            var bg = TryDequeueAndReserveFromQueueLocked(lane, lane.BackgroundWaiters);
            if (bg != null)
            {
                lane.ConsecutiveNormalGrants = 0;
                return bg;
            }
        }

        return null;
    }

    private Waiter? TryDequeueAndReserveFromQueueLocked(LaneState lane, LinkedList<Waiter> queue)
    {
        var node = queue.First;
        while (node != null)
        {
            var next = node.Next;
            var candidate = node.Value;
            if (candidate.Completed)
            {
                queue.Remove(node);
                candidate.Node = null;
                node = next;
                continue;
            }

            VolumeState? volumeState = null;
            bool reservedUnprofiledIo = false;

            if (lane.Kind == WorkloadKind.IoBound)
            {
                if (candidate.VolumeKey != null && _volumes.TryGetValue(candidate.VolumeKey, out volumeState))
                {
                    if (!volumeState.TryReserveSlot())
                    {
                        node = next;
                        continue;
                    }
                }
                else
                {
                    if (!TryReserveUnprofiledIoSlot(candidate.Priority))
                    {
                        node = next;
                        continue;
                    }

                    reservedUnprofiledIo = true;
                }
            }
            else
            {
                int laneLimit = ComputeLaneEffectiveLimit(lane.Kind, candidate.Priority, candidate.VolumeKey);
                if (lane.Active >= laneLimit)
                {
                    return null;
                }
            }

            bool gpuReserved = false;
            if (lane.Kind == WorkloadKind.GpuBound)
            {
                if (!TryReserveGpuSlot())
                {
                    return null;
                }

                gpuReserved = true;
            }

            if (candidate.CountsAgainstGlobalBudget && !TryReserveGlobalSlot(lane.Kind, candidate.Priority))
            {
                volumeState?.ReleaseSlot();
                if (reservedUnprofiledIo)
                {
                    DecrementNonNegative(ref _unprofiledIoActive);
                }

                if (gpuReserved)
                {
                    ReleaseGpuSlot();
                }

                // Every waiter in this priority bucket shares the same global budget ceiling.
                return null;
            }

            queue.Remove(node);
            candidate.Node = null;
            candidate.Completed = true;
            candidate.ReservedVolumeSlot = volumeState != null;
            candidate.ReservedUnprofiledIoSlot = reservedUnprofiledIo;
            lane.QueuedCount = Math.Max(0, lane.QueuedCount - 1);
            if (candidate.CountsAgainstGlobalBudget)
            {
                DecrementNonNegative(ref _globalQueuedWaiters);
            }

            if (IsInteractiveWaiter(candidate.Kind, candidate.Priority))
            {
                DecrementNonNegative(ref _interactiveQueuedWaiters);
            }

            return candidate;
        }

        return null;
    }

    private void CompleteGrantedWaiter(GrantedWaiter grant)
    {
        var waiter = grant.Waiter;
        waiter.Dispose();

        if (waiter.AsyncTcs != null)
        {
            if (!waiter.AsyncTcs.TrySetResult(grant.Lease))
            {
                grant.Lease.Dispose();
            }
        }
        else
        {
            lock (waiter)
            {
                waiter.SyncSignaled = true;
                Monitor.PulseAll(waiter);
            }
        }
    }

    private bool TryReserveGlobalSlot(WorkloadKind kind, WorkloadPriority priority)
    {
        int limit = ComputeGlobalWorkerLimit(priority);
        bool isInteractive = IsInteractiveWaiter(kind, priority);
        if (!isInteractive && _effectiveCpuCores > 1)
        {
            int queuedInteractive = GetActiveInteractiveWaiterCount();
            if (queuedInteractive > 0)
            {
                int dynamicReserve = Math.Min(queuedInteractive, _effectiveCpuCores - 1);
                limit = Math.Max(1, Math.Min(limit, _effectiveCpuCores - dynamicReserve));
            }
        }

        while (true)
        {
            int current = Volatile.Read(ref _globalActiveWorkers);
            if (current >= limit)
            {
                return false;
            }

            int next = current + 1;
            if (Interlocked.CompareExchange(ref _globalActiveWorkers, next, current) == current)
            {
                UpdatePeak(ref _peakActiveWorkers, next);
                return true;
            }
        }
    }

    private bool TryReserveUnprofiledIoSlot(WorkloadPriority priority)
    {
        int limit = ComputeUnprofiledIoLimit(priority);
        while (true)
        {
            int current = Volatile.Read(ref _unprofiledIoActive);
            if (current >= limit)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _unprofiledIoActive, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private bool TryReserveGpuSlot()
    {
        int maxSlots = Math.Max(1, Volatile.Read(ref _maxGpuSlots));
        while (true)
        {
            int current = Volatile.Read(ref _activeGpuSlots);
            if (current >= maxSlots)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _activeGpuSlots, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private void ReleaseGpuSlot()
    {
        DecrementNonNegative(ref _activeGpuSlots);
    }

    private int GetActiveWorkerCountForCapacity(WorkloadKind kind, string? normalizedVolume)
    {
        if (kind == WorkloadKind.IoBound)
        {
            if (normalizedVolume != null && _volumes.TryGetValue(normalizedVolume, out var volumeState))
            {
                return Volatile.Read(ref volumeState.ActiveCount);
            }

            return Volatile.Read(ref _unprofiledIoActive);
        }

        if (kind == WorkloadKind.GpuBound)
        {
            return Volatile.Read(ref _activeGpuSlots);
        }

        return Volatile.Read(ref _globalActiveWorkers);
    }

    private int GetActiveInteractiveWaiterCount()
    {
        return Math.Max(0, Volatile.Read(ref _interactiveQueuedWaiters))
            + Math.Max(0, Volatile.Read(ref _externalInteractiveWaitersHint));
    }

    private int ComputeUnprofiledIoLimit(WorkloadPriority priority)
    {
        PressureState pressure = Volatile.Read(ref _pressureState);
        double scale = priority >= WorkloadPriority.Interactive ? 1.0 : pressure.ParallelismScale;
        int baseIo = Math.Max(_effectiveCpuCores, 8);
        return Math.Clamp((int)Math.Floor(baseIo * scale + 1e-9), 1, baseIo);
    }

    private int ComputeGlobalWorkerLimit(WorkloadPriority priority)
    {
        if (priority >= WorkloadPriority.Interactive)
        {
            return _effectiveCpuCores;
        }

        double scale = Volatile.Read(ref _pressureState).ParallelismScale;
        return Math.Clamp((int)Math.Floor(_effectiveCpuCores * scale + 1e-9), 1, _effectiveCpuCores);
    }

    private int ComputeLaneEffectiveLimit(WorkloadKind kind, WorkloadPriority priority, string? volumeKey)
    {
        int globalLimit = ComputeGlobalWorkerLimit(priority);
        switch (kind)
        {
            case WorkloadKind.LatencySensitive:
                return _effectiveCpuCores;

            case WorkloadKind.CpuBound:
                return globalLimit;

            case WorkloadKind.MemoryBound:
                return globalLimit;

            case WorkloadKind.GpuBound:
                return Math.Max(1, Volatile.Read(ref _maxGpuSlots));

            case WorkloadKind.IoBound:
            {
                if (volumeKey != null && _volumes.TryGetValue(volumeKey, out var volumeState))
                {
                    return volumeState.EffectiveLimit;
                }

                return ComputeUnprofiledIoLimit(priority);
            }

            case WorkloadKind.Background:
            {
                int queuedInteractive = GetActiveInteractiveWaiterCount();
                if (queuedInteractive <= 0)
                {
                    return globalLimit;
                }

                int dynamicReserve = Math.Min(queuedInteractive, Math.Max(0, _effectiveCpuCores - 1));
                return Math.Max(1, globalLimit - dynamicReserve);
            }

            default:
                return globalLimit;
        }
    }

    private bool HasPendingInteractivePressure()
    {
        return Volatile.Read(ref _interactiveQueuedWaiters) > 0
            || Volatile.Read(ref _externalInteractiveWaitersHint) > 0;
    }

    private WorkloadLease CreateActiveLease(
        WorkloadKind kind,
        WorkloadPriority priority,
        string? normalizedVolume,
        bool countsGlobal,
        CoordinatorNestingToken? syncNestingToken,
        bool reservedVolumeSlot,
        bool reservedUnprofiledIoSlot)
    {
        return new WorkloadLease(
            this,
            kind,
            priority,
            normalizedVolume,
            countsGlobal,
            isReentrantPassThrough: false,
            syncNestingToken,
            reservedVolumeSlot,
            reservedUnprofiledIoSlot,
            Stopwatch.GetTimestamp());
    }

    private static LinkedList<Waiter> GetQueueForPriority(LaneState lane, WorkloadPriority priority) => priority switch
    {
        WorkloadPriority.Interactive => lane.InteractiveWaiters,
        WorkloadPriority.High or WorkloadPriority.Normal => lane.NormalWaiters,
        _ => lane.BackgroundWaiters
    };

    private static bool SharesGlobalCpuBudget(WorkloadKind kind) => kind switch
    {
        WorkloadKind.CpuBound => true,
        WorkloadKind.MemoryBound => true,
        WorkloadKind.Background => true,
        WorkloadKind.LatencySensitive => true,
        _ => false
    };

    private static bool IsInteractiveWaiter(WorkloadKind kind, WorkloadPriority priority) =>
        kind == WorkloadKind.LatencySensitive || priority >= WorkloadPriority.Interactive;

    private AsyncNestingNode? PushAsyncNesting(WorkloadKind kind)
    {
        var previous = _asyncNesting.Value;
        int mask = (previous?.LaneMask ?? 0) | (1 << (int)kind);
        int depth = (previous?.Depth ?? 0) + 1;
        _asyncNesting.Value = new AsyncNestingNode(previous, depth, mask);
        return previous;
    }

    private CoordinatorNestingToken EnterThreadNesting(WorkloadKind kind)
    {
        var list = t_syncNestingEntries;
        if (list == null)
        {
            list = new List<SyncNestingEntry>(4);
            t_syncNestingEntries = list;
        }
        else
        {
            PruneInactiveSyncEntries(list);
        }

        var token = new CoordinatorNestingToken();
        list.Add(new SyncNestingEntry(_nestingIdentity, kind, token));
        return token;
    }

    private int CountActiveSyncNesting(WorkloadKind? kindFilter)
    {
        var list = t_syncNestingEntries;
        if (list == null || list.Count == 0)
        {
            return 0;
        }

        int count = 0;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (Volatile.Read(ref entry.Token.Active) == 0)
            {
                list.RemoveAt(i);
                continue;
            }

            if (ReferenceEquals(entry.OwnerTag, _nestingIdentity) && (!kindFilter.HasValue || entry.Kind == kindFilter.Value))
            {
                count++;
            }
        }

        return count;
    }

    private static void PruneInactiveSyncEntries(List<SyncNestingEntry> list)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (Volatile.Read(ref list[i].Token.Active) == 0)
            {
                list.RemoveAt(i);
            }
        }
    }

    private double ReadInteractiveWaitEwmaMs()
    {
        return BitConverter.Int64BitsToDouble(Interlocked.Read(ref _interactiveWaitEwmaMsBits));
    }

    private void UpdateInteractiveWaitEwma(double sampleMs)
    {
        if (!double.IsFinite(sampleMs))
        {
            return;
        }

        while (true)
        {
            long currentBits = Interlocked.Read(ref _interactiveWaitEwmaMsBits);
            double current = BitConverter.Int64BitsToDouble(currentBits);
            double updated = current <= 0.0 ? sampleMs : (current + sampleMs) * 0.5;
            long updatedBits = BitConverter.DoubleToInt64Bits(updated);
            if (Interlocked.CompareExchange(ref _interactiveWaitEwmaMsBits, updatedBits, currentBits) == currentBits)
            {
                return;
            }
        }
    }

    private static string? NormalizeVolumeKey(string? volumeKey)
    {
        return string.IsNullOrWhiteSpace(volumeKey) ? null : volumeKey.Trim();
    }

    private static int ValidateKindIndex(WorkloadKind kind)
    {
        int index = (int)kind;
        if ((uint)index >= LaneCount)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown workload kind.");
        }

        return index;
    }

    private static double ClampUnit(double value) => double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;

    private static double UpdateEwma(double current, double sample) =>
        current <= 0.0 ? sample : (current + sample) * 0.5;

    private static void UpdatePeak(ref int target, int candidate)
    {
        while (true)
        {
            int observed = Volatile.Read(ref target);
            if (candidate <= observed)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref target, candidate, observed) == observed)
            {
                return;
            }
        }
    }

    private static void DecrementNonNegative(ref int target)
    {
        int next = Interlocked.Decrement(ref target);
        if (next < 0)
        {
            Interlocked.CompareExchange(ref target, 0, next);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(GlobalWorkloadCoordinator));
        }
    }

    private static int DetectEffectiveCpuCores()
    {
        int cores = Math.Max(1, Environment.ProcessorCount);
        if (cores <= 64 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                long mask = process.ProcessorAffinity.ToInt64();
                int affinityCores = BitOperations.PopCount(unchecked((ulong)mask));
                if (affinityCores > 0 && affinityCores < cores)
                {
                    return affinityCores;
                }
            }
            catch
            {
            }
        }

        return cores;
    }
}
