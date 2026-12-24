#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Models;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

public enum ThumbnailWorkPriority
{
    Visible = 0,
    Prefetch = 1
}

public readonly record struct GalleryScrollTelemetry(
    int FirstVisibleRow,
    int LastVisibleRow,
    double VerticalOffset,
    double ViewportHeight,
    double RowHeight,
    double VelocityPxPerSec,
    int ScrollDirection,
    bool IsFastFlinging,
    int PrefetchStartRow,
    int PrefetchEndRow,
    long TimestampTicks);

/// <summary>
/// Disposable subscription handle returned when a caller attaches to a scheduled thumbnail decode job.
/// Disposing the subscription detaches the subscriber and cancels the underlying job only when no active
/// subscribers remain.
/// </summary>
public sealed class ThumbnailJobSubscription : IDisposable
{
    private GalleryThumbnailScheduler? _scheduler;
    private object? _jobToken;
    private object? _subscriberToken;
    private int _disposed;

    internal ThumbnailJobSubscription(
        GalleryThumbnailScheduler scheduler,
        object jobToken,
        object subscriberToken,
        ThumbnailCacheKey key,
        bool coalesced)
    {
        _scheduler = scheduler;
        _jobToken = jobToken;
        _subscriberToken = subscriberToken;
        Key = key;
        Coalesced = coalesced;
    }

    public ThumbnailCacheKey Key { get; }
    public bool Coalesced { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var scheduler = Interlocked.Exchange(ref _scheduler, null);
        var jobToken = Interlocked.Exchange(ref _jobToken, null);
        var subscriberToken = Interlocked.Exchange(ref _subscriberToken, null);
        if (scheduler != null && jobToken != null && subscriberToken != null)
        {
            scheduler.DetachSubscriber(jobToken, subscriberToken);
        }
    }
}

/// <summary>
/// Pure-MVVM thumbnail decode scheduler with scroll velocity and direction tracking, settle debounce,
/// visible-vs-prefetch priority ordering, dynamic promotion, stale-window cancellation, and single-flight
/// request coalescing keyed by <see cref="ThumbnailCacheKey"/>.
/// </summary>
public sealed class GalleryThumbnailScheduler : IDisposable
{
    public const double DefaultFastFlingVelocityThresholdPxPerSec = 3500.0;
    public const int DefaultSettleDelayMs = 65;
    public const int DefaultBasePrefetchRows = 4;
    private const long DefaultEstimatedJobBytes = 256L * 1024L;
    private const double MinOffsetMovementPx = 0.5;
    private const double PauseResetThresholdSeconds = 0.5;
    private const int BackgroundPausePollIntervalMs = 150;
    private static readonly WorkloadDescriptor VisibleThumbnailWorkload = new(
        WorkloadKind.LatencySensitive,
        WorkloadPriority.Interactive,
        Source: "GalleryThumbnail.Visible");
    private static readonly WorkloadDescriptor PrefetchThumbnailWorkload = new(
        WorkloadKind.Background,
        WorkloadPriority.Speculative,
        Source: "GalleryThumbnail.Prefetch");

    private enum JobState
    {
        Queued = 0,
        Running = 1,
        Completed = 2,
        Cancelled = 3,
        Faulted = 4
    }

    private sealed class JobSubscriber
    {
        public readonly string? SubscriberId;
        public readonly int RowIndex;
        public ThumbnailWorkPriority Priority;
        public bool IsDetached;
        public readonly Action<object?>? OnCompleted;
        public readonly Action<Exception>? OnFailed;
        public readonly Action? OnCancelled;
        public readonly TaskCompletionSource<object?>? Tcs;

        public JobSubscriber(
            string? subscriberId,
            int rowIndex,
            ThumbnailWorkPriority priority,
            Action<object?>? onCompleted,
            Action<Exception>? onFailed,
            Action? onCancelled,
            TaskCompletionSource<object?>? tcs)
        {
            SubscriberId = subscriberId;
            RowIndex = rowIndex;
            Priority = priority;
            OnCompleted = onCompleted;
            OnFailed = onFailed;
            OnCancelled = onCancelled;
            Tcs = tcs;
        }
    }

    private sealed class InFlightJob : IDisposable
    {
        public readonly long JobId;
        public readonly ThumbnailCacheKey Key;
        public readonly long Sequence;
        public readonly long EstimatedBytes;
        public readonly Func<CancellationToken, Task<object?>> WorkFactory;
        public readonly CancellationTokenSource Cts = new();
        public readonly List<JobSubscriber> Subscribers = new(2);
        public ThumbnailWorkPriority Priority;
        public JobState State = JobState.Queued;
        public bool CancelRequested;
        public bool InRegistry = true;
        public bool InVisibleQueue;
        public bool InPrefetchQueue;
        public IDisposable? AdaptiveOpRegistration;
        private int _disposed;

        public InFlightJob(
            long jobId,
            ThumbnailCacheKey key,
            long sequence,
            ThumbnailWorkPriority priority,
            long estimatedBytes,
            Func<CancellationToken, Task<object?>> workFactory)
        {
            JobId = jobId;
            Key = key;
            Sequence = sequence;
            Priority = priority;
            EstimatedBytes = Math.Max(0L, estimatedBytes);
            WorkFactory = workFactory;
        }

        public int GetBestSubscriberRow(double targetCenterRow)
        {
            int bestRow = int.MaxValue;
            double bestDistance = double.MaxValue;
            bool hasUnwindowed = false;

            for (int i = 0; i < Subscribers.Count; i++)
            {
                var sub = Subscribers[i];
                if (sub.IsDetached)
                {
                    continue;
                }

                if (sub.RowIndex < 0)
                {
                    hasUnwindowed = true;
                    continue;
                }

                double dist = Math.Abs(sub.RowIndex - targetCenterRow);
                if (dist < bestDistance)
                {
                    bestDistance = dist;
                    bestRow = sub.RowIndex;
                }
            }

            if (bestRow != int.MaxValue)
            {
                return bestRow;
            }

            return hasUnwindowed ? (int)Math.Round(targetCenterRow) : int.MaxValue;
        }

        public bool HasActiveVisibleSubscriber()
        {
            for (int i = 0; i < Subscribers.Count; i++)
            {
                var sub = Subscribers[i];
                if (!sub.IsDetached && sub.Priority == ThumbnailWorkPriority.Visible)
                {
                    return true;
                }
            }

            return false;
        }

        public bool HasAnyActiveSubscriber()
        {
            for (int i = 0; i < Subscribers.Count; i++)
            {
                if (!Subscribers[i].IsDetached)
                {
                    return true;
                }
            }

            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var opReg = Interlocked.Exchange(ref AdaptiveOpRegistration, null);
            opReg?.Dispose();
            Cts.Dispose();
        }
    }

    private readonly object _gate = new();
    private readonly AdaptiveMemoryCoordinator? _memoryCoordinator;
    private readonly Func<bool>? _shouldPauseBackgroundWork;
    private readonly Action<GalleryScrollTelemetry>? _onScrollSettled;
    private readonly long _timestampFrequency;
    private readonly Timer _settleTimer;

    private readonly Dictionary<ThumbnailCacheKey, InFlightJob> _jobsByKey = new();
    private readonly List<InFlightJob> _visibleQueue = new();
    private readonly List<InFlightJob> _prefetchQueue = new();
    private readonly List<Task> _workers = new();
    private TaskCompletionSource<bool> _wakeSignal = NewWakeSignal();

    private int _maxConcurrency;
    private double _parallelismScale = 1.0;
    private double _prefetchScale = 1.0;
    private double _fastFlingVelocityThreshold;
    private int _settleDelayMs;

    private int _visibleStartRow;
    private int _visibleEndRow = -1;
    private int _prefetchStartRow = -1;
    private int _prefetchEndRow = -1;

    private bool _hasLastScrollSample;
    private double _lastVerticalOffset;
    private long _lastTimestampTicks;
    private int _lastFirstVisibleRow;
    private int _lastLastVisibleRow;
    private double _smoothedVelocity;
    private int _scrollDirection;
    private bool _isFastFlinging;
    private GalleryScrollTelemetry _currentTelemetry;

    private int _workerCount;
    private int _activeWorkerCount;
    private int _activePrefetchCount;
    private long _nextJobId;
    private long _nextSequence;

    private long _enqueuedVisibleCount;
    private long _enqueuedPrefetchCount;
    private long _coalescedCount;
    private long _cancelledCount;
    private long _completedCount;
    private int _disposed;

    public GalleryThumbnailScheduler(
        int maxConcurrency = 0,
        AdaptiveMemoryCoordinator? memoryCoordinator = null,
        Func<bool>? shouldPauseBackgroundWork = null,
        double fastFlingVelocityThresholdPxPerSec = DefaultFastFlingVelocityThresholdPxPerSec,
        int settleDelayMs = DefaultSettleDelayMs,
        Action<GalleryScrollTelemetry>? onScrollSettled = null,
        long? timestampFrequency = null)
    {
        _maxConcurrency = maxConcurrency > 0 ? maxConcurrency : Math.Max(2, Environment.ProcessorCount);
        _memoryCoordinator = memoryCoordinator;
        _shouldPauseBackgroundWork = shouldPauseBackgroundWork;
        _onScrollSettled = onScrollSettled;
        _fastFlingVelocityThreshold = double.IsFinite(fastFlingVelocityThresholdPxPerSec) && fastFlingVelocityThresholdPxPerSec > 0
            ? fastFlingVelocityThresholdPxPerSec
            : DefaultFastFlingVelocityThresholdPxPerSec;
        _settleDelayMs = Math.Max(1, settleDelayMs);
        _timestampFrequency = timestampFrequency.HasValue && timestampFrequency.Value > 0
            ? timestampFrequency.Value
            : Stopwatch.Frequency;
        _settleTimer = new Timer(OnSettleTimerFired, null, Timeout.Infinite, Timeout.Infinite);
    }

    public event Action<GalleryScrollTelemetry>? ScrollSettled;

    public long EnqueuedVisibleCount => Volatile.Read(ref _enqueuedVisibleCount);
    public long EnqueuedPrefetchCount => Volatile.Read(ref _enqueuedPrefetchCount);
    public long CoalescedCount => Volatile.Read(ref _coalescedCount);
    public long CancelledCount => Volatile.Read(ref _cancelledCount);
    public long CompletedCount => Volatile.Read(ref _completedCount);

    public int InFlightCount
    {
        get { lock (_gate) { return _jobsByKey.Count; } }
    }

    public int RunningCount
    {
        get { lock (_gate) { return _activeWorkerCount; } }
    }

    public int QueuedVisibleCount
    {
        get { lock (_gate) { return _visibleQueue.Count; } }
    }

    public int QueuedPrefetchCount
    {
        get { lock (_gate) { return _prefetchQueue.Count; } }
    }

    public int MaxConcurrency
    {
        get { lock (_gate) { return _maxConcurrency; } }
    }

    public int EffectiveConcurrency
    {
        get
        {
            lock (_gate)
            {
                return ComputeEffectiveConcurrencyLocked();
            }
        }
    }

    public double ParallelismScale
    {
        get { lock (_gate) { return _parallelismScale; } }
    }

    public double PrefetchScale
    {
        get { lock (_gate) { return _prefetchScale; } }
    }

    public double FastFlingVelocityThresholdPxPerSec
    {
        get { lock (_gate) { return _fastFlingVelocityThreshold; } }
        set
        {
            if (double.IsFinite(value) && value > 0)
            {
                lock (_gate) { _fastFlingVelocityThreshold = value; }
            }
        }
    }

    public int SettleDelayMs
    {
        get { lock (_gate) { return _settleDelayMs; } }
        set
        {
            lock (_gate) { _settleDelayMs = Math.Max(1, value); }
        }
    }

    public GalleryScrollTelemetry CurrentTelemetry
    {
        get { lock (_gate) { return _currentTelemetry; } }
    }

    public bool IsFastFlinging
    {
        get { lock (_gate) { return _isFastFlinging; } }
    }

    public void SetMaxConcurrency(int maxConcurrency)
    {
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _maxConcurrency = Math.Max(1, maxConcurrency);
            EnsureWorkersLocked();
            SignalWorkersLocked();
        }
    }

    public void SetParallelismScale(double scale)
    {
        double clamped = double.IsFinite(scale) ? Math.Clamp(scale, 0.0, 1.0) : 1.0;
        lock (_gate)
        {
            _parallelismScale = clamped;
            if (_disposed == 0 && !_isFastFlinging)
            {
                EnsureWorkersLocked();
            }

            SignalWorkersLocked();
        }
    }

    public void SetPrefetchScale(double scale)
    {
        double clamped = double.IsFinite(scale) ? Math.Clamp(scale, 0.0, 2.0) : 1.0;
        lock (_gate)
        {
            _prefetchScale = clamped;
            SignalWorkersLocked();
        }
    }

    public void ApplyAdaptiveDirectives(MemoryAdaptiveDirectives directives)
    {
        ArgumentNullException.ThrowIfNull(directives);
        double nextParallelism = double.IsFinite(directives.ParallelismScale)
            ? Math.Clamp(directives.ParallelismScale, 0.0, 1.0)
            : 1.0;
        double nextPrefetch = directives.AllowSpeculativeOperations && double.IsFinite(directives.PrefetchScale)
            ? Math.Clamp(directives.PrefetchScale, 0.0, 2.0)
            : 0.0;

        lock (_gate)
        {
            _parallelismScale = nextParallelism;
            _prefetchScale = nextPrefetch;
            if (_disposed == 0 && !_isFastFlinging)
            {
                EnsureWorkersLocked();
            }

            SignalWorkersLocked();
        }
    }

    public GalleryScrollTelemetry ReportScroll(
        int firstVisibleRow,
        int lastVisibleRow,
        double verticalOffset,
        double viewportHeight,
        double rowHeight,
        long timestampTicks,
        int totalRows = int.MaxValue,
        int basePrefetchRows = DefaultBasePrefetchRows)
    {
        int clampedFirst = Math.Max(0, firstVisibleRow);
        int clampedLast = Math.Max(clampedFirst, lastVisibleRow);
        if (totalRows <= 0)
        {
            clampedFirst = 0;
            clampedLast = -1;
        }
        else if (totalRows < int.MaxValue)
        {
            clampedFirst = Math.Min(clampedFirst, totalRows - 1);
            clampedLast = Math.Min(clampedLast, totalRows - 1);
        }

        double safeOffset = double.IsFinite(verticalOffset) ? verticalOffset : 0.0;
        double safeViewport = double.IsFinite(viewportHeight) ? Math.Max(0.0, viewportHeight) : 0.0;
        double safeRowHeight = double.IsFinite(rowHeight) ? Math.Max(0.0, rowHeight) : 0.0;

        GalleryScrollTelemetry telemetry;
        bool armSettleTimer = false;
        bool disarmSettleTimer = false;
        int settleDelay;

        lock (_gate)
        {
            if (!_hasLastScrollSample)
            {
                _hasLastScrollSample = true;
                _lastVerticalOffset = safeOffset;
                _lastTimestampTicks = timestampTicks;
                _lastFirstVisibleRow = clampedFirst;
                _lastLastVisibleRow = clampedLast;
                _smoothedVelocity = 0.0;
                _scrollDirection = 0;
                _isFastFlinging = false;
            }
            else
            {
                double deltaOffset = safeOffset - _lastVerticalOffset;
                double dtSec = (double)(timestampTicks - _lastTimestampTicks) / _timestampFrequency;
                int rowDelta = clampedLast - _lastLastVisibleRow;
                if (rowDelta == 0)
                {
                    rowDelta = clampedFirst - _lastFirstVisibleRow;
                }

                if (deltaOffset > MinOffsetMovementPx || (Math.Abs(deltaOffset) <= MinOffsetMovementPx && rowDelta > 0))
                {
                    _scrollDirection = 1;
                }
                else if (deltaOffset < -MinOffsetMovementPx || (Math.Abs(deltaOffset) <= MinOffsetMovementPx && rowDelta < 0))
                {
                    _scrollDirection = -1;
                }
                else
                {
                    _scrollDirection = 0;
                }

                if (dtSec > PauseResetThresholdSeconds)
                {
                    _smoothedVelocity = 0.0;
                }
                else if (dtSec > 0.0)
                {
                    if (Math.Abs(deltaOffset) < MinOffsetMovementPx)
                    {
                        _smoothedVelocity *= 0.25;
                        if (_smoothedVelocity < 1.0)
                        {
                            _smoothedVelocity = 0.0;
                        }
                    }
                    else
                    {
                        double instantSpeed = Math.Abs(deltaOffset) / dtSec;
                        _smoothedVelocity = _smoothedVelocity <= 0.0
                            ? instantSpeed
                            : (_smoothedVelocity * 0.4) + (instantSpeed * 0.6);
                    }
                }

                _lastVerticalOffset = safeOffset;
                _lastTimestampTicks = timestampTicks;
                _lastFirstVisibleRow = clampedFirst;
                _lastLastVisibleRow = clampedLast;

                bool wasFlinging = _isFastFlinging;
                _isFastFlinging = _smoothedVelocity > _fastFlingVelocityThreshold
                    && Math.Abs(deltaOffset) >= MinOffsetMovementPx;

                if (_isFastFlinging)
                {
                    armSettleTimer = true;
                }
                else if (wasFlinging)
                {
                    disarmSettleTimer = true;
                }
            }

            double effectivePrefetchScale = GetEffectivePrefetchScaleLocked();
            int effectivePrefetchRows = (!_isFastFlinging && totalRows > 0 && basePrefetchRows > 0 && effectivePrefetchScale > 0.0)
                ? (int)Math.Floor(basePrefetchRows * effectivePrefetchScale)
                : 0;

            int prefetchStart = -1;
            int prefetchEnd = -1;
            if (effectivePrefetchRows > 0 && clampedLast >= clampedFirst)
            {
                if (_scrollDirection >= 0)
                {
                    long candidateStart = (long)clampedLast + 1L;
                    long maxRow = (long)totalRows - 1L;
                    if (candidateStart <= maxRow)
                    {
                        prefetchStart = (int)candidateStart;
                        prefetchEnd = (int)Math.Min(maxRow, candidateStart + effectivePrefetchRows - 1L);
                    }
                }
                else
                {
                    long candidateEnd = (long)clampedFirst - 1L;
                    if (candidateEnd >= 0L)
                    {
                        prefetchEnd = (int)candidateEnd;
                        prefetchStart = (int)Math.Max(0L, candidateEnd - effectivePrefetchRows + 1L);
                    }
                }
            }

            _currentTelemetry = new GalleryScrollTelemetry(
                clampedFirst,
                clampedLast,
                safeOffset,
                safeViewport,
                safeRowHeight,
                _smoothedVelocity,
                _scrollDirection,
                _isFastFlinging,
                prefetchStart,
                prefetchEnd,
                timestampTicks);

            telemetry = _currentTelemetry;
            settleDelay = _settleDelayMs;

            if (!_isFastFlinging)
            {
                SignalWorkersLocked();
            }
        }

        if (armSettleTimer)
        {
            TryUpdateSettleTimer(settleDelay);
        }
        else if (disarmSettleTimer)
        {
            TryUpdateSettleTimer(Timeout.Infinite);
        }

        return telemetry;
    }

    public int UpdateActiveWindows(
        int visibleStartRow,
        int visibleEndRow,
        int prefetchStartRow,
        int prefetchEndRow)
    {
        List<InFlightJob>? jobsToCancel = null;
        List<JobSubscriber>? detachedToCancel = null;

        lock (_gate)
        {
            _visibleStartRow = visibleStartRow;
            _visibleEndRow = visibleEndRow;
            _prefetchStartRow = prefetchStartRow;
            _prefetchEndRow = prefetchEndRow;

            if (_jobsByKey.Count == 0)
            {
                return 0;
            }

            var snapshot = new List<InFlightJob>(_jobsByKey.Values);
            for (int i = 0; i < snapshot.Count; i++)
            {
                var job = snapshot[i];
                if (job.CancelRequested || job.State is not (JobState.Queued or JobState.Running))
                {
                    continue;
                }

                bool hasVisible = false;
                bool hasPrefetch = false;
                bool hasUnwindowed = false;

                for (int s = 0; s < job.Subscribers.Count; s++)
                {
                    var sub = job.Subscribers[s];
                    if (sub.IsDetached)
                    {
                        continue;
                    }

                    if (sub.RowIndex < 0)
                    {
                        hasUnwindowed = true;
                        if (sub.Priority == ThumbnailWorkPriority.Visible)
                        {
                            hasVisible = true;
                        }
                        else
                        {
                            hasPrefetch = true;
                        }
                    }
                    else if (IsInWindow(sub.RowIndex, visibleStartRow, visibleEndRow))
                    {
                        sub.Priority = ThumbnailWorkPriority.Visible;
                        hasVisible = true;
                    }
                    else if (IsInWindow(sub.RowIndex, prefetchStartRow, prefetchEndRow))
                    {
                        sub.Priority = ThumbnailWorkPriority.Prefetch;
                        hasPrefetch = true;
                    }
                    else
                    {
                        sub.IsDetached = true;
                        detachedToCancel ??= new List<JobSubscriber>();
                        detachedToCancel.Add(sub);
                    }
                }

                if (!hasVisible && !hasPrefetch && !hasUnwindowed)
                {
                    CancelJobLocked(job, ref jobsToCancel);
                }
                else if (hasVisible && job.Priority == ThumbnailWorkPriority.Prefetch)
                {
                    PromoteJobLocked(job);
                }
                else if (!hasVisible && hasPrefetch && job.Priority == ThumbnailWorkPriority.Visible && job.State == JobState.Queued)
                {
                    DemoteJobLocked(job);
                }
            }

            SignalWorkersLocked();
        }

        NotifySubscribersCancelled(detachedToCancel);
        FinalizeCancelledJobs(jobsToCancel);
        return jobsToCancel?.Count ?? 0;
    }

    public ThumbnailJobSubscription Enqueue(
        ThumbnailCacheKey key,
        int rowIndex,
        ThumbnailWorkPriority priority,
        Func<CancellationToken, Task<object?>> workFactory,
        Action<object?>? onCompleted = null,
        Action<Exception>? onFailed = null,
        Action? onCancelled = null,
        string? subscriberId = null,
        long estimatedBytes = DefaultEstimatedJobBytes)
    {
        ArgumentNullException.ThrowIfNull(workFactory);
        return EnqueueCore(
            key,
            rowIndex,
            priority,
            workFactory,
            onCompleted,
            onFailed,
            onCancelled,
            tcs: null,
            subscriberId,
            estimatedBytes);
    }

    public Task<TResult?> EnqueueAsync<TResult>(
        ThumbnailCacheKey key,
        int rowIndex,
        ThumbnailWorkPriority priority,
        Func<CancellationToken, Task<TResult?>> workFactory,
        string? subscriberId = null,
        long estimatedBytes = DefaultEstimatedJobBytes)
    {
        ArgumentNullException.ThrowIfNull(workFactory);
        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueCore(
            key,
            rowIndex,
            priority,
            async ct => await workFactory(ct).ConfigureAwait(false),
            onCompleted: null,
            onFailed: null,
            onCancelled: null,
            tcs: tcs,
            subscriberId: subscriberId,
            estimatedBytes: estimatedBytes);

        return UnwrapTaskResultAsync<TResult>(tcs.Task);
    }

    private static async Task<TResult?> UnwrapTaskResultAsync<TResult>(Task<object?> task)
    {
        var result = await task.ConfigureAwait(false);
        return result is TResult typed ? typed : default;
    }

    private ThumbnailJobSubscription EnqueueCore(
        ThumbnailCacheKey key,
        int rowIndex,
        ThumbnailWorkPriority priority,
        Func<CancellationToken, Task<object?>> workFactory,
        Action<object?>? onCompleted,
        Action<Exception>? onFailed,
        Action? onCancelled,
        TaskCompletionSource<object?>? tcs,
        string? subscriberId,
        long estimatedBytes)
    {
        InFlightJob targetJob;
        JobSubscriber subscriber = new(subscriberId, rowIndex, priority, onCompleted, onFailed, onCancelled, tcs);
        bool coalesced = false;
        bool cancelledImmediately = false;
        bool shouldRegisterAdaptiveOp = false;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                cancelledImmediately = true;
                targetJob = new InFlightJob(0, key, 0, priority, 0, workFactory);
            }
            else
            {
                if (_jobsByKey.TryGetValue(key, out var existing))
                {
                    if (!existing.CancelRequested && existing.State is JobState.Queued or JobState.Running)
                    {
                        existing.Subscribers.Add(subscriber);
                        coalesced = true;
                        Interlocked.Increment(ref _coalescedCount);
                        if (priority == ThumbnailWorkPriority.Visible && existing.Priority == ThumbnailWorkPriority.Prefetch)
                        {
                            PromoteJobLocked(existing);
                        }

                        targetJob = existing;
                    }
                    else
                    {
                        existing.InRegistry = false;
                        _jobsByKey.Remove(key);
                        targetJob = CreateAndEnqueueJobLocked(key, priority, estimatedBytes, workFactory, subscriber);
                        shouldRegisterAdaptiveOp = _memoryCoordinator != null;
                    }
                }
                else
                {
                    targetJob = CreateAndEnqueueJobLocked(key, priority, estimatedBytes, workFactory, subscriber);
                    shouldRegisterAdaptiveOp = _memoryCoordinator != null;
                }

                if (!_isFastFlinging)
                {
                    EnsureWorkersLocked();
                    SignalWorkersLocked();
                }
            }
        }

        if (cancelledImmediately)
        {
            NotifySubscriberCancelled(subscriber);
            targetJob.Dispose();
            return new ThumbnailJobSubscription(this, targetJob, subscriber, key, coalesced: false);
        }

        if (shouldRegisterAdaptiveOp && _memoryCoordinator != null)
        {
            try
            {
                var reg = _memoryCoordinator.RegisterCancellableOperation(
                    $"gallery-thumb:{key.AssetUniqueId}",
                    priority == ThumbnailWorkPriority.Visible ? ResourcePriority.VisibleScene : ResourcePriority.Prefetch,
                    targetJob.EstimatedBytes,
                    () => CancelJobFromCoordinator(targetJob));

                bool disposeImmediately = false;
                lock (_gate)
                {
                    if (targetJob.State is JobState.Completed or JobState.Cancelled or JobState.Faulted || targetJob.CancelRequested)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        targetJob.AdaptiveOpRegistration = reg;
                    }
                }

                if (disposeImmediately)
                {
                    reg.Dispose();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return new ThumbnailJobSubscription(this, targetJob, subscriber, key, coalesced);
    }

    internal void DetachSubscriber(object jobToken, object subscriberToken)
    {
        if (jobToken is not InFlightJob job || subscriberToken is not JobSubscriber subscriber)
        {
            return;
        }

        List<InFlightJob>? jobsToCancel = null;
        bool notifyCancelled = false;

        lock (_gate)
        {
            if (subscriber.IsDetached)
            {
                return;
            }

            subscriber.IsDetached = true;
            if (job.State is JobState.Queued or JobState.Running)
            {
                notifyCancelled = true;
                if (!job.HasAnyActiveSubscriber())
                {
                    CancelJobLocked(job, ref jobsToCancel);
                }
                else if (job.Priority == ThumbnailWorkPriority.Visible
                    && job.State == JobState.Queued
                    && !job.HasActiveVisibleSubscriber())
                {
                    DemoteJobLocked(job);
                }
            }
        }

        if (notifyCancelled)
        {
            NotifySubscriberCancelled(subscriber);
        }

        FinalizeCancelledJobs(jobsToCancel);
    }

    public int CancelAll()
    {
        List<InFlightJob>? jobsToCancel = null;
        lock (_gate)
        {
            if (_jobsByKey.Count == 0)
            {
                return 0;
            }

            var snapshot = new List<InFlightJob>(_jobsByKey.Values);
            for (int i = 0; i < snapshot.Count; i++)
            {
                CancelJobLocked(snapshot[i], ref jobsToCancel);
            }

            SignalWorkersLocked();
        }

        FinalizeCancelledJobs(jobsToCancel);
        return jobsToCancel?.Count ?? 0;
    }

    public void Dispose()
    {
        List<InFlightJob>? jobsToCancel = null;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            if (_jobsByKey.Count > 0)
            {
                var snapshot = new List<InFlightJob>(_jobsByKey.Values);
                for (int i = 0; i < snapshot.Count; i++)
                {
                    CancelJobLocked(snapshot[i], ref jobsToCancel);
                }
            }

            SignalWorkersLocked();
        }

        _settleTimer.Dispose();
        FinalizeCancelledJobs(jobsToCancel);
    }

    private InFlightJob CreateAndEnqueueJobLocked(
        ThumbnailCacheKey key,
        ThumbnailWorkPriority priority,
        long estimatedBytes,
        Func<CancellationToken, Task<object?>> workFactory,
        JobSubscriber firstSubscriber)
    {
        var job = new InFlightJob(++_nextJobId, key, ++_nextSequence, priority, estimatedBytes, workFactory);
        job.Subscribers.Add(firstSubscriber);
        _jobsByKey[key] = job;

        if (priority == ThumbnailWorkPriority.Visible)
        {
            job.InVisibleQueue = true;
            _visibleQueue.Add(job);
            Interlocked.Increment(ref _enqueuedVisibleCount);
        }
        else
        {
            job.InPrefetchQueue = true;
            _prefetchQueue.Add(job);
            Interlocked.Increment(ref _enqueuedPrefetchCount);
        }

        return job;
    }

    private void PromoteJobLocked(InFlightJob job)
    {
        job.Priority = ThumbnailWorkPriority.Visible;
        if (job.State == JobState.Queued && job.InPrefetchQueue)
        {
            _prefetchQueue.Remove(job);
            job.InPrefetchQueue = false;
            if (!job.InVisibleQueue)
            {
                job.InVisibleQueue = true;
                _visibleQueue.Add(job);
            }
        }
    }

    private void DemoteJobLocked(InFlightJob job)
    {
        job.Priority = ThumbnailWorkPriority.Prefetch;
        if (job.State == JobState.Queued && job.InVisibleQueue)
        {
            _visibleQueue.Remove(job);
            job.InVisibleQueue = false;
            if (!job.InPrefetchQueue)
            {
                job.InPrefetchQueue = true;
                _prefetchQueue.Add(job);
            }
        }
    }

    private void CancelJobLocked(InFlightJob job, ref List<InFlightJob>? jobsToCancel)
    {
        if (job.CancelRequested || job.State is not (JobState.Queued or JobState.Running))
        {
            return;
        }

        job.CancelRequested = true;
        if (job.InRegistry && _jobsByKey.TryGetValue(job.Key, out var current) && ReferenceEquals(current, job))
        {
            _jobsByKey.Remove(job.Key);
            job.InRegistry = false;
        }

        if (job.State == JobState.Queued)
        {
            RemoveFromQueuesLocked(job);
            job.State = JobState.Cancelled;
        }

        jobsToCancel ??= new List<InFlightJob>();
        jobsToCancel.Add(job);
    }

    private void CancelJobFromCoordinator(InFlightJob job)
    {
        List<InFlightJob>? jobsToCancel = null;
        lock (_gate)
        {
            CancelJobLocked(job, ref jobsToCancel);
            SignalWorkersLocked();
        }

        FinalizeCancelledJobs(jobsToCancel);
    }

    private void RemoveFromQueuesLocked(InFlightJob job)
    {
        if (job.InVisibleQueue)
        {
            _visibleQueue.Remove(job);
            job.InVisibleQueue = false;
        }

        if (job.InPrefetchQueue)
        {
            _prefetchQueue.Remove(job);
            job.InPrefetchQueue = false;
        }
    }

    private void EnsureWorkersLocked()
    {
        _workers.RemoveAll(static t => t.IsCompleted);
        int effective = ComputeEffectiveConcurrencyLocked();
        while (_workerCount < effective && _workerCount < _maxConcurrency)
        {
            _workerCount++;
            var worker = Task.Run(WorkerLoopAsync);
            _workers.Add(worker);
        }
    }

    private static TaskCompletionSource<bool> NewWakeSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalWorkersLocked()
    {
        var previous = _wakeSignal;
        _wakeSignal = NewWakeSignal();
        previous.TrySetResult(true);
    }

    private int ComputeEffectiveConcurrencyLocked()
    {
        double scale = _parallelismScale;
        if (_memoryCoordinator != null)
        {
            double coordScale = _memoryCoordinator.CurrentDirectives.ParallelismScale;
            if (double.IsFinite(coordScale))
            {
                scale = Math.Min(scale, Math.Clamp(coordScale, 0.0, 1.0));
            }
        }

        int scaled = (int)Math.Floor(_maxConcurrency * Math.Clamp(scale, 0.0, 1.0));
        return Math.Clamp(scaled, 1, _maxConcurrency);
    }

    private double GetEffectivePrefetchScaleLocked()
    {
        double scale = _prefetchScale;
        if (_memoryCoordinator != null)
        {
            var directives = _memoryCoordinator.CurrentDirectives;
            if (!directives.AllowSpeculativeOperations || directives.SuspendSecondaryTasks)
            {
                return 0.0;
            }

            if (double.IsFinite(directives.PrefetchScale))
            {
                scale = Math.Min(scale, Math.Clamp(directives.PrefetchScale, 0.0, 2.0));
            }
        }

        return scale;
    }

    private async Task WorkerLoopAsync()
    {
        while (true)
        {
            InFlightJob? job = null;
            bool isPrefetch = false;
            bool shouldCheckPause = false;
            bool pauseBackground = false;
            Task? waitTask = null;
            bool waitWithPauseTimeout = false;

            lock (_gate)
            {
                if (_disposed != 0 || _workerCount > _maxConcurrency)
                {
                    _workerCount--;
                    return;
                }

                shouldCheckPause = _visibleQueue.Count == 0
                    && _prefetchQueue.Count > 0
                    && !_isFastFlinging
                    && _shouldPauseBackgroundWork != null;
            }

            if (shouldCheckPause && _shouldPauseBackgroundWork != null)
            {
                try
                {
                    pauseBackground = _shouldPauseBackgroundWork();
                }
                catch
                {
                    pauseBackground = false;
                }
            }

            lock (_gate)
            {
                if (_disposed != 0 || _workerCount > _maxConcurrency)
                {
                    _workerCount--;
                    return;
                }

                int effectiveLimit = ComputeEffectiveConcurrencyLocked();
                if (!_isFastFlinging && _activeWorkerCount < effectiveLimit)
                {
                    if (_visibleQueue.Count > 0)
                    {
                        job = DequeueBestVisibleLocked();
                        isPrefetch = false;
                    }
                    else if (_prefetchQueue.Count > 0)
                    {
                        if (!shouldCheckPause && _shouldPauseBackgroundWork != null)
                        {
                            continue;
                        }

                        bool allowPrefetch = !pauseBackground
                            && GetEffectivePrefetchScaleLocked() > 0.0
                            && (effectiveLimit == 1 || _activePrefetchCount < effectiveLimit - 1);

                        if (allowPrefetch)
                        {
                            job = DequeueBestPrefetchLocked();
                            isPrefetch = true;
                        }
                        else if (pauseBackground && GetEffectivePrefetchScaleLocked() > 0.0)
                        {
                            waitWithPauseTimeout = true;
                        }
                    }
                }

                if (job != null)
                {
                    job.State = JobState.Running;
                    _activeWorkerCount++;
                    if (isPrefetch)
                    {
                        _activePrefetchCount++;
                    }
                }
                else
                {
                    waitTask = _wakeSignal.Task;
                }
            }

            if (job != null)
            {
                await ExecuteJobAsync(job, isPrefetch).ConfigureAwait(false);
                continue;
            }

            if (waitTask != null)
            {
                if (waitWithPauseTimeout)
                {
                    try
                    {
                        await waitTask.WaitAsync(TimeSpan.FromMilliseconds(BackgroundPausePollIntervalMs)).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                    }
                }
                else
                {
                    await waitTask.ConfigureAwait(false);
                }
            }
        }
    }

    private async Task ExecuteJobAsync(InFlightJob job, bool isPrefetch)
    {
        object? result = null;
        Exception? failure = null;
        bool cancelled = false;

        try
        {
            if (job.CancelRequested || job.Cts.IsCancellationRequested)
            {
                cancelled = true;
            }
            else
            {
                var descriptor = isPrefetch ? PrefetchThumbnailWorkload : VisibleThumbnailWorkload;
                result = await GlobalWorkloadCoordinator.Default.RunAsync(
                    descriptor,
                    token => job.WorkFactory(token),
                    job.Cts.Token).ConfigureAwait(false);
                if (job.CancelRequested || job.Cts.IsCancellationRequested)
                {
                    cancelled = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            if (job.CancelRequested || job.Cts.IsCancellationRequested)
            {
                cancelled = true;
            }
            else
            {
                failure = ex;
            }
        }

        List<JobSubscriber>? activeSubscribers = null;
        lock (_gate)
        {
            _activeWorkerCount = Math.Max(0, _activeWorkerCount - 1);
            if (isPrefetch)
            {
                _activePrefetchCount = Math.Max(0, _activePrefetchCount - 1);
            }

            if (job.InRegistry && _jobsByKey.TryGetValue(job.Key, out var current) && ReferenceEquals(current, job))
            {
                _jobsByKey.Remove(job.Key);
                job.InRegistry = false;
            }

            if (job.CancelRequested || cancelled)
            {
                job.State = JobState.Cancelled;
                cancelled = true;
            }
            else if (failure != null)
            {
                job.State = JobState.Faulted;
            }
            else
            {
                job.State = JobState.Completed;
                Interlocked.Increment(ref _completedCount);
            }

            for (int i = 0; i < job.Subscribers.Count; i++)
            {
                var sub = job.Subscribers[i];
                if (!sub.IsDetached)
                {
                    activeSubscribers ??= new List<JobSubscriber>(job.Subscribers.Count);
                    activeSubscribers.Add(sub);
                    sub.IsDetached = true;
                }
            }

            SignalWorkersLocked();
        }

        job.Dispose();

        if (activeSubscribers == null)
        {
            return;
        }

        if (cancelled)
        {
            NotifySubscribersCancelled(activeSubscribers);
        }
        else if (failure != null)
        {
            for (int i = 0; i < activeSubscribers.Count; i++)
            {
                var sub = activeSubscribers[i];
                try
                {
                    sub.OnFailed?.Invoke(failure);
                }
                catch
                {
                }

                sub.Tcs?.TrySetException(failure);
            }
        }
        else
        {
            for (int i = 0; i < activeSubscribers.Count; i++)
            {
                var sub = activeSubscribers[i];
                try
                {
                    sub.OnCompleted?.Invoke(result);
                }
                catch
                {
                }

                sub.Tcs?.TrySetResult(result);
            }
        }
    }

    private InFlightJob DequeueBestVisibleLocked()
    {
        double center = _visibleEndRow >= _visibleStartRow
            ? (_visibleStartRow + _visibleEndRow) * 0.5
            : (_currentTelemetry.LastVisibleRow >= _currentTelemetry.FirstVisibleRow
                ? (_currentTelemetry.FirstVisibleRow + _currentTelemetry.LastVisibleRow) * 0.5
                : 0.0);

        int bestIdx = 0;
        double bestDistance = double.MaxValue;
        long bestSeq = long.MaxValue;

        for (int i = 0; i < _visibleQueue.Count; i++)
        {
            var candidate = _visibleQueue[i];
            int row = candidate.GetBestSubscriberRow(center);
            double dist = row == int.MaxValue ? double.MaxValue : Math.Abs(row - center);
            if (dist < bestDistance || (Math.Abs(dist - bestDistance) < 1e-6 && candidate.Sequence < bestSeq))
            {
                bestIdx = i;
                bestDistance = dist;
                bestSeq = candidate.Sequence;
            }
        }

        var selected = _visibleQueue[bestIdx];
        _visibleQueue.RemoveAt(bestIdx);
        selected.InVisibleQueue = false;
        return selected;
    }

    private InFlightJob DequeueBestPrefetchLocked()
    {
        double edge;
        if (_currentTelemetry.TimestampTicks != 0 || _currentTelemetry.LastVisibleRow > 0 || _currentTelemetry.FirstVisibleRow > 0)
        {
            edge = _scrollDirection < 0
                ? Math.Max(0, _currentTelemetry.FirstVisibleRow)
                : Math.Max(0, _currentTelemetry.LastVisibleRow);
        }
        else if (_visibleEndRow >= _visibleStartRow)
        {
            edge = _scrollDirection < 0
                ? Math.Max(0, _visibleStartRow)
                : Math.Max(0, _visibleEndRow);
        }
        else
        {
            edge = 0.0;
        }

        int bestIdx = 0;
        double bestDistance = double.MaxValue;
        long bestSeq = long.MaxValue;

        for (int i = 0; i < _prefetchQueue.Count; i++)
        {
            var candidate = _prefetchQueue[i];
            int row = candidate.GetBestSubscriberRow(edge);
            double dist = row == int.MaxValue ? double.MaxValue : Math.Abs(row - edge);
            if (dist < bestDistance || (Math.Abs(dist - bestDistance) < 1e-6 && candidate.Sequence < bestSeq))
            {
                bestIdx = i;
                bestDistance = dist;
                bestSeq = candidate.Sequence;
            }
        }

        var selected = _prefetchQueue[bestIdx];
        _prefetchQueue.RemoveAt(bestIdx);
        selected.InPrefetchQueue = false;
        return selected;
    }

    private void OnSettleTimerFired(object? state)
    {
        GalleryScrollTelemetry telemetry;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _isFastFlinging = false;
            _smoothedVelocity = 0.0;
            _currentTelemetry = _currentTelemetry with
            {
                VelocityPxPerSec = 0.0,
                IsFastFlinging = false
            };
            telemetry = _currentTelemetry;
            EnsureWorkersLocked();
            SignalWorkersLocked();
        }

        try
        {
            _onScrollSettled?.Invoke(telemetry);
        }
        catch
        {
        }

        try
        {
            ScrollSettled?.Invoke(telemetry);
        }
        catch
        {
        }
    }

    private void TryUpdateSettleTimer(int dueTimeMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _settleTimer.Change(dueTimeMs, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void FinalizeCancelledJobs(List<InFlightJob>? jobs)
    {
        if (jobs == null || jobs.Count == 0)
        {
            return;
        }

        Interlocked.Add(ref _cancelledCount, jobs.Count);
        List<JobSubscriber>? queuedSubscribers = null;

        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            try
            {
                job.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            bool wasQueued;
            lock (_gate)
            {
                wasQueued = job.State == JobState.Cancelled;
                if (wasQueued)
                {
                    for (int s = 0; s < job.Subscribers.Count; s++)
                    {
                        var sub = job.Subscribers[s];
                        if (!sub.IsDetached)
                        {
                            sub.IsDetached = true;
                            queuedSubscribers ??= new List<JobSubscriber>();
                            queuedSubscribers.Add(sub);
                        }
                    }
                }
            }

            if (wasQueued)
            {
                job.Dispose();
            }
        }

        NotifySubscribersCancelled(queuedSubscribers);
    }

    private static void NotifySubscribersCancelled(List<JobSubscriber>? subscribers)
    {
        if (subscribers == null)
        {
            return;
        }

        for (int i = 0; i < subscribers.Count; i++)
        {
            NotifySubscriberCancelled(subscribers[i]);
        }
    }

    private static void NotifySubscriberCancelled(JobSubscriber subscriber)
    {
        try
        {
            subscriber.OnCancelled?.Invoke();
        }
        catch
        {
        }

        subscriber.Tcs?.TrySetCanceled();
    }

    private static bool IsInWindow(int rowIndex, int startRow, int endRow) =>
        endRow >= startRow && rowIndex >= startRow && rowIndex <= endRow;
}
