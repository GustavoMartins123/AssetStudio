#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Diagnostics;
using AssetStudio.Performance;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

public enum TaskCenterCategory
{
    Loading = 0,
    Indexing = 1,
    Preview = 2,
    Export = 3,
    Patching = 4,
    Reconstruction = 5,
    Analysis = 6,
    General = 7
}

public enum TaskCenterState
{
    Queued = 0,
    Running = 1,
    Cancelling = 2,
    Completed = 3,
    Cancelled = 4,
    Failed = 5
}

public enum TaskCenterChangeKind
{
    Added = 0,
    Updated = 1,
    StateChanged = 2,
    ClearedHistory = 3
}

public enum OperationCompletionStrategy
{
    CommitIfCurrent = 0,
    DiscardIfStale = 1,
    LatestWinsSupersede = 2,
    PreservePartialOnCancel = 3
}

public enum OperationOutcomeKind
{
    None = 0,
    Succeeded = 1,
    Partial = 2,
    Cancelled = 3,
    Superseded = 4,
    Failed = 5,
    UnsupportedFormat = 6,
    Skipped = 7,
    MissingDependency = 8,
    UnavailableResource = 9,
    InvalidData = 10,
    DeviceFailed = 11,
    IoFailed = 12,
    RecoveryFailed = 13
}

public static class OperationOutcomeKindExtensions
{
    public static OperationOutcomeKind ToOperationOutcomeKind(this AssetOutcomeKind outcome) => outcome switch
    {
        AssetOutcomeKind.Succeeded => OperationOutcomeKind.Succeeded,
        AssetOutcomeKind.Partial => OperationOutcomeKind.Partial,
        AssetOutcomeKind.Canceled => OperationOutcomeKind.Cancelled,
        AssetOutcomeKind.Skipped => OperationOutcomeKind.Skipped,
        AssetOutcomeKind.UnsupportedFormat => OperationOutcomeKind.UnsupportedFormat,
        AssetOutcomeKind.MissingDependency => OperationOutcomeKind.MissingDependency,
        AssetOutcomeKind.UnavailableResource => OperationOutcomeKind.UnavailableResource,
        AssetOutcomeKind.InvalidData => OperationOutcomeKind.InvalidData,
        AssetOutcomeKind.ProcessingFailed => OperationOutcomeKind.Failed,
        AssetOutcomeKind.DeviceFailed => OperationOutcomeKind.DeviceFailed,
        AssetOutcomeKind.IoFailed => OperationOutcomeKind.IoFailed,
        AssetOutcomeKind.RecoveryFailed => OperationOutcomeKind.RecoveryFailed,
        _ => OperationOutcomeKind.Failed
    };
}

public sealed record OperationDiagnosticRecord(
    string Code,
    string Stage,
    string Severity,
    string Message,
    string? FilePath = null,
    long? PathId = null,
    string? AssetType = null)
{
    public static OperationDiagnosticRecord FromAssetDiagnostic(AssetDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return new OperationDiagnosticRecord(
            Code: diagnostic.Code,
            Stage: diagnostic.Stage.ToString(),
            Severity: diagnostic.Severity.ToString(),
            Message: diagnostic.Message,
            FilePath: diagnostic.FilePath,
            PathId: diagnostic.ObjectPathId,
            AssetType: diagnostic.AssetType?.ToString());
    }

    public AssetDiagnostic ToAssetDiagnostic()
    {
        var stage = Enum.TryParse<AssetOperationStage>(Stage, ignoreCase: true, out var parsedStage)
            && Enum.IsDefined(parsedStage)
            ? parsedStage
            : AssetOperationStage.Read;
        var severity = Enum.TryParse<AssetDiagnosticSeverity>(Severity, ignoreCase: true, out var parsedSeverity)
            && Enum.IsDefined(parsedSeverity)
            ? parsedSeverity
            : AssetDiagnosticSeverity.Warning;
        ClassIDType? assetType = !string.IsNullOrWhiteSpace(AssetType)
            && Enum.TryParse<ClassIDType>(AssetType, ignoreCase: true, out var parsedAssetType)
            && Enum.IsDefined(parsedAssetType)
            ? parsedAssetType
            : null;

        return new AssetDiagnostic(
            Code: Code,
            Stage: stage,
            Severity: severity,
            Message: Message,
            FilePath: FilePath,
            ObjectPathId: PathId,
            AssetType: assetType);
    }
}

public sealed record OperationDescriptor
{
    public TaskCenterCategory Category { get; init; } = TaskCenterCategory.General;
    public string Title { get; init; } = string.Empty;
    public string? Detail { get; init; }
    public string OperationKind { get; init; } = string.Empty;
    public string ProjectKey { get; init; } = string.Empty;
    public string ProjectRootPath { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public long SessionGeneration { get; init; }
    public string TabId { get; init; } = string.Empty;
    public long TabGeneration { get; init; }
    public long RequestGeneration { get; init; }
    public OperationCompletionStrategy CompletionStrategy { get; init; } = OperationCompletionStrategy.CommitIfCurrent;
    public IReadOnlyList<string>? ResourceKeys { get; init; }
    public bool CanCancel { get; init; } = true;
    public bool StartImmediately { get; init; } = true;
    public CancellationToken ExternalCancellationToken { get; init; }
    public ConcurrencyLane Lane { get; init; } = ConcurrencyLane.Cpu;
    public WorkPriority Priority { get; init; } = WorkPriority.Batch;
    public Action? OnCancelRequested { get; init; }
    public Func<string, string>? DiagnosticRedactor { get; init; }
    public string? Stage { get; init; }
    public long? TotalUnits { get; init; }
}

public readonly record struct TaskCenterChangeEvent(
    string? TaskId,
    TaskCenterChangeKind Kind,
    bool IsHighPriority);

public sealed class TaskCenterEntry
{
    public string Id { get; init; } = string.Empty;
    public long Sequence { get; init; }
    public TaskCenterCategory Category { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public TaskCenterState State { get; init; }
    public double? ProgressPercent { get; init; }
    public DateTime CreatedUtc { get; init; }
    public DateTime? StartedUtc { get; init; }
    public DateTime? FinishedUtc { get; init; }
    public string ErrorSummary { get; init; } = string.Empty;
    public string DiagnosticDetail { get; init; } = string.Empty;
    public bool CanCancel { get; init; }
    public string OperationKind { get; init; } = string.Empty;
    public string ProjectKey { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public long SessionGeneration { get; init; }
    public string TabId { get; init; } = string.Empty;
    public long TabGeneration { get; init; }
    public long RequestGeneration { get; init; }
    public TimeSpan Duration { get; init; }
    public TimeSpan QueueDuration { get; init; }
    public OperationOutcomeKind OutcomeKind { get; init; }
    public OperationCompletionStrategy CompletionStrategy { get; init; }
    public long? CompletedUnits { get; init; }
    public long? TotalUnits { get; init; }
    public string Stage { get; init; } = string.Empty;
    public string ResultSummary { get; init; } = string.Empty;
    public IReadOnlyList<OperationDiagnosticRecord> Diagnostics { get; init; } = Array.Empty<OperationDiagnosticRecord>();
    public bool IsPaused { get; init; }
    public ConcurrencyLane Lane { get; init; }
    public WorkPriority Priority { get; init; }

    internal bool HasMonotonicDuration { get; init; }

    public bool IsIndeterminate => !ProgressPercent.HasValue;

    public bool IsActive => State is TaskCenterState.Queued or TaskCenterState.Running or TaskCenterState.Cancelling;

    public bool IsTerminal => State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed;

    public TimeSpan Elapsed
    {
        get
        {
            if (HasMonotonicDuration)
            {
                return Duration < TimeSpan.Zero ? TimeSpan.Zero : Duration;
            }

            if (!StartedUtc.HasValue)
            {
                return TimeSpan.Zero;
            }

            var end = FinishedUtc ?? DateTime.UtcNow;
            var delta = end - StartedUtc.Value;
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }
    }
}

public sealed class TaskCenterTaskHandle : IDisposable
{
    private readonly TaskCenterService _owner;
    private readonly string _taskId;
    private readonly CancellationToken _token;
    private int _disposed;

    internal TaskCenterTaskHandle(TaskCenterService owner, string taskId, CancellationToken token)
    {
        _owner = owner;
        _taskId = taskId;
        _token = token;
    }

    public string TaskId => _taskId;

    public CancellationToken Token => _token;

    public bool IsCancellationRequested => _token.IsCancellationRequested;

    public void MarkRunning(string? detail = null, double? progressPercent = null)
    {
        _owner.MarkRunning(_taskId, detail, progressPercent);
    }

    public void MarkPaused(string? detail = null)
    {
        _owner.MarkPaused(_taskId, detail);
    }

    public void ReportProgress(double? progressPercent, string? detail = null, string? title = null)
    {
        _owner.ReportProgress(_taskId, progressPercent, detail, title);
    }

    public void ReportStructuredProgress(
        double? progressPercent,
        long? completedUnits = null,
        long? totalUnits = null,
        string? stage = null,
        string? detail = null,
        string? title = null)
    {
        _owner.ReportStructuredProgress(_taskId, progressPercent, completedUnits, totalUnits, stage, detail, title);
    }

    public void MarkCancelling(string? detail = null)
    {
        _owner.MarkCancelling(_taskId, detail);
    }

    public void Complete(string? detail = null)
    {
        _owner.CompleteTask(_taskId, detail);
    }

    public void MarkCancelled(string? detail = null)
    {
        _owner.MarkTaskCancelled(_taskId, detail);
    }

    public void MarkSuperseded(string? detail = null)
    {
        _owner.MarkSuperseded(_taskId, detail);
    }

    public void SetResult(
        OperationOutcomeKind outcome,
        string? summary = null,
        IReadOnlyList<OperationDiagnosticRecord>? diagnostics = null)
    {
        _owner.SetResult(_taskId, outcome, summary, diagnostics);
    }

    public void Fail(string errorSummary, string? diagnosticDetail = null)
    {
        _owner.FailTask(_taskId, errorSummary, diagnosticDetail);
    }

    public void Fail(Exception exception, string? errorSummary = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_owner.IsTaskTerminal(_taskId))
        {
            return;
        }

        var stageName = _owner.GetCurrentStage(_taskId);
        var stage = Enum.TryParse<AssetOperationStage>(stageName, ignoreCase: true, out var parsedStage)
            && Enum.IsDefined(parsedStage)
            ? parsedStage
            : AssetOperationStage.Read;
        var contextMessage = string.IsNullOrWhiteSpace(errorSummary) ? null : errorSummary.Trim();
        var classified = DiagnosticExceptionClassifier.Classify(
            exception,
            stage: stage,
            contextMessage: contextMessage);
        var rawSummary = string.IsNullOrWhiteSpace(errorSummary)
            ? classified.Message
            : errorSummary.Trim();
        if (exception is OperationCanceledException || classified.OutcomeKind == AssetOutcomeKind.Canceled)
        {
            DiagnosticExceptionClassifier.MarkRecorded(exception);
            MarkCancelled(_owner.RedactDiagnostic(_taskId, rawSummary));
            return;
        }
        var rawDiagnostic = DiagnosticExceptionClassifier.FormatExceptionDetails(exception);
        var record = new OperationDiagnosticRecord(
            Code: classified.Code,
            Stage: string.IsNullOrWhiteSpace(stageName) ? classified.Stage.ToString() : stageName,
            Severity: classified.Severity.ToString(),
            Message: rawSummary);
        DiagnosticExceptionClassifier.MarkRecorded(exception);
        _owner.FailTask(
            _taskId,
            rawSummary,
            rawDiagnostic,
            new[] { record },
            classified.OutcomeKind.ToOperationOutcomeKind());
    }

    public bool RequestCancel()
    {
        return _owner.CancelTask(_taskId);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _owner.OnHandleDisposed(_taskId);
    }
}

public sealed class TaskCenterService : IDisposable, IAsyncDisposable
{
    private readonly object _syncRoot = new();
    private readonly object _notifyLock = new();
    private readonly Dictionary<string, TaskRecord> _recordsById = new(StringComparer.Ordinal);
    private readonly List<TaskRecord> _orderedRecords = new();
    private readonly LinkedList<QueuedWorkItem> _interactiveQueue = new();
    private readonly LinkedList<QueuedWorkItem> _batchQueue = new();
    private readonly Queue<ReadyWorkItem> _readyQueue = new();
    private readonly Queue<TaskCompletionSource<ReadyWorkItem?>> _idleWorkerWaiters = new();
    private readonly Queue<TaskCenterChangeEvent> _pendingNotifications = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _ioInteractiveWatcherCts;
    private CancellationTokenSource? _ioBatchWatcherCts;
    private CancellationTokenSource? _cpuInteractiveWatcherCts;
    private CancellationTokenSource? _cpuBatchWatcherCts;
    private readonly int _maxConcurrency;
    private readonly int _interactiveBurstFairnessLimit;

    private volatile MemoryBudgetTracker? _budgetTracker;
    private long _nextSequence;
    private long _revision;
    private int _consecutiveInteractiveDequeues;
    private int _workersStarted;
    private Task[]? _workerTasks;
    private bool _isDispatchingNotifications;
    private bool _disposed;

    public TaskCenterService(int maxConcurrency = 0)
        : this(maxConcurrency, budgetTracker: null)
    {
    }

    public TaskCenterService(int maxConcurrency, MemoryBudgetTracker? budgetTracker)
    {
        _maxConcurrency = maxConcurrency > 0
            ? maxConcurrency
            : Math.Max(2, Environment.ProcessorCount / 2);
        _budgetTracker = budgetTracker;
        _interactiveBurstFairnessLimit = budgetTracker?.Policy.InteractiveBurstFairnessLimit
            ?? MemoryBudgetPolicy.DefaultInteractiveBurstFairnessLimit;
    }

    public event Action<TaskCenterChangeEvent>? TaskChanged;

    public long Revision => Volatile.Read(ref _revision);

    public int MaxConcurrency => _maxConcurrency;

    public MemoryBudgetTracker? BudgetTracker
    {
        get => _budgetTracker;
        set => _budgetTracker = value;
    }

    public TaskCenterTaskHandle BeginTrackedTask(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        Action? onCancelRequested = null,
        bool startImmediately = true)
    {
        return BeginOperation(new OperationDescriptor
        {
            Category = category,
            Title = title,
            Detail = detail,
            CanCancel = canCancel,
            OnCancelRequested = onCancelRequested,
            StartImmediately = startImmediately
        });
    }

    public TaskCenterTaskHandle BeginOperation(OperationDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ThrowIfDisposed();

        var now = DateTime.UtcNow;
        var nowTimestamp = Stopwatch.GetTimestamp();
        var sequence = Interlocked.Increment(ref _nextSequence);
        var id = $"task-{sequence}-{Guid.NewGuid():N}";
        var cts = CreateLinkedCts(descriptor.ExternalCancellationToken);
        var token = cts.Token;
        var preCancelled = token.IsCancellationRequested;

        var record = CreateRecord(id, sequence, descriptor, now, nowTimestamp,
            initialState: preCancelled ? TaskCenterState.Cancelled : (descriptor.StartImmediately ? TaskCenterState.Running : TaskCenterState.Queued),
            cts: preCancelled ? null : cts);

        if (preCancelled)
        {
            record.FinishedUtc = now;
            record.FinishedTimestamp = nowTimestamp;
            record.CanCancel = false;
            record.OutcomeKind = OperationOutcomeKind.Cancelled;
            record.OnCancelRequested = null;
            record.DiagnosticRedactor = null;
        }
        else if (descriptor.StartImmediately)
        {
            record.StartedUtc = now;
            record.StartedTimestamp = nowTimestamp;
        }

        bool isNotifyOwner;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                DisposeQuietly(cts);
                throw new ObjectDisposedException(nameof(TaskCenterService));
            }

            _recordsById[id] = record;
            _orderedRecords.Add(record);
            isNotifyOwner = EnqueueNotificationLocked(id, TaskCenterChangeKind.Added, isHighPriority: true);
        }

        if (preCancelled)
        {
            DisposeQuietly(cts);
        }

        if (isNotifyOwner)
        {
            DrainNotifications();
        }

        return new TaskCenterTaskHandle(this, id, token);
    }

    public Task<T> EnqueueAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        return EnqueueOperationAsync(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = initialDetail,
                CanCancel = canCancel,
                StartImmediately = false,
                ExternalCancellationToken = externalCancellationToken
            },
            work);
    }

    public Task EnqueueAsync(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return EnqueueOperationAsync<object?>(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = initialDetail,
                CanCancel = canCancel,
                StartImmediately = false,
                ExternalCancellationToken = externalCancellationToken
            },
            async (handle, token) =>
            {
                await work(handle, token).ConfigureAwait(false);
                return null;
            });
    }

    public Task<T> EnqueueOperationAsync<T>(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(work);
        ThrowIfDisposed();

        var now = DateTime.UtcNow;
        var nowTimestamp = Stopwatch.GetTimestamp();
        var sequence = Interlocked.Increment(ref _nextSequence);
        var id = $"task-{sequence}-{Guid.NewGuid():N}";
        var cts = CreateLinkedCts(descriptor.ExternalCancellationToken);
        var token = cts.Token;

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lane = descriptor.Lane;
        var priority = descriptor.Priority;
        var isInteractive = priority == WorkPriority.Interactive;
        var interactiveHintActive = isInteractive ? 1 : 0;
        if (isInteractive)
        {
            GlobalWorkloadCoordinator.Default.AdjustExternalInteractiveWaiters(1);
        }

        void ReleaseInteractiveHint()
        {
            if (Interlocked.Exchange(ref interactiveHintActive, 0) != 0)
            {
                GlobalWorkloadCoordinator.Default.AdjustExternalInteractiveWaiters(-1);
            }
        }

        var record = CreateRecord(id, sequence, descriptor, now, nowTimestamp, TaskCenterState.Queued, cts);
        record.CancelQueuedCompletion = () =>
        {
            ReleaseInteractiveHint();
            tcs.TrySetCanceled(token);
        };

        bool isNotifyOwner;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                ReleaseInteractiveHint();
                DisposeQuietly(cts);
                throw new ObjectDisposedException(nameof(TaskCenterService));
            }

            _recordsById[id] = record;
            _orderedRecords.Add(record);
            isNotifyOwner = EnqueueNotificationLocked(id, TaskCenterChangeKind.Added, isHighPriority: true);
        }

        if (isNotifyOwner)
        {
            DrainNotifications();
        }

        if (token.IsCancellationRequested)
        {
            ReleaseInteractiveHint();
            tcs.TrySetCanceled(token);
            MarkTaskCancelled(id, detail: "Cancelled before execution.");
            return tcs.Task;
        }

        var handle = new TaskCenterTaskHandle(this, id, token);
        var globalDescriptor = MapToGlobalDescriptor(lane, priority, "TaskCenter.Queued");

        var workItem = new QueuedWorkItem(
            record,
            lane,
            priority,
            async (preAcquiredLease, preAcquiredGlobalLease) =>
            {
                ConcurrencyLease? laneLease = preAcquiredLease;
                WorkloadLease? globalLease = preAcquiredGlobalLease;
                int completionKind = 0;
                T? completedResult = default;
                Exception? completedException = null;
                try
                {
                    if (!TryTransitionQueuedToRunning(record))
                    {
                        completionKind = 1;
                    }
                    else
                    {
                        token.ThrowIfCancellationRequested();
                        if (isInteractive)
                        {
                            if (laneLease == null)
                            {
                                var tracker = _budgetTracker;
                                if (tracker != null)
                                {
                                    laneLease = lane == ConcurrencyLane.Io
                                        ? await tracker.AcquireIoSlotAsync(priority, token).ConfigureAwait(false)
                                        : await tracker.AcquireCpuSlotAsync(priority, token).ConfigureAwait(false);
                                }
                            }

                            ReleaseInteractiveHint();
                        }
                        else
                        {
                            if (globalLease == null && laneLease == null)
                            {
                                globalLease = await GlobalWorkloadCoordinator.Default.AcquireLeaseAsync(globalDescriptor, token).ConfigureAwait(false);
                            }

                            token.ThrowIfCancellationRequested();
                            if (laneLease == null)
                            {
                                var tracker = _budgetTracker;
                                if (tracker != null)
                                {
                                    laneLease = lane == ConcurrencyLane.Io
                                        ? await tracker.AcquireIoSlotAsync(priority, token).ConfigureAwait(false)
                                        : await tracker.AcquireCpuSlotAsync(priority, token).ConfigureAwait(false);
                                }
                            }
                        }

                        token.ThrowIfCancellationRequested();
                        var result = await work(handle, token).ConfigureAwait(false);
                        if (token.IsCancellationRequested)
                        {
                            completionKind = 1;
                            MarkTaskCancelled(id);
                        }
                        else
                        {
                            completedResult = result;
                            completionKind = 2;
                            CompleteTask(id);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    completionKind = 1;
                    MarkTaskCancelled(id);
                }
                catch (Exception ex)
                {
                    completedException = ex;
                    completionKind = 3;
                    handle.Fail(ex);
                }
                finally
                {
                    try
                    {
                        try
                        {
                            laneLease?.Dispose();
                        }
                        finally
                        {
                            try
                            {
                                globalLease?.Dispose();
                            }
                            finally
                            {
                                try
                                {
                                    ReleaseInteractiveHint();
                                }
                                finally
                                {
                                    DispatchAvailableWork();
                                }
                            }
                        }
                    }
                    finally
                    {
                        switch (completionKind)
                        {
                            case 2:
                                tcs.TrySetResult(completedResult!);
                                break;
                            case 3:
                                tcs.TrySetException(completedException!);
                                break;
                            default:
                                tcs.TrySetCanceled(token);
                                break;
                        }
                    }
                }
            });

        if (!TryEnqueueWorkItem(workItem))
        {
            ReleaseInteractiveHint();
            tcs.TrySetCanceled(token);
            MarkTaskCancelled(id, detail: "Task queue closed.");
        }

        return tcs.Task;
    }

    public Task EnqueueOperationAsync(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return EnqueueOperationAsync<object?>(
            descriptor,
            async (handle, token) =>
            {
                await work(handle, token).ConfigureAwait(false);
                return null;
            });
    }

    public Task<T> RunTaskAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        return RunOperationAsync(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = initialDetail,
                CanCancel = canCancel,
                StartImmediately = true,
                ExternalCancellationToken = externalCancellationToken
            },
            work);
    }

    public Task RunTaskAsync(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RunOperationAsync<object?>(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = initialDetail,
                CanCancel = canCancel,
                StartImmediately = true,
                ExternalCancellationToken = externalCancellationToken
            },
            async (handle, token) =>
            {
                await work(handle, token).ConfigureAwait(false);
                return null;
            });
    }

    public async Task<T> RunOperationAsync<T>(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(work);
        ThrowIfDisposed();

        var now = DateTime.UtcNow;
        var nowTimestamp = Stopwatch.GetTimestamp();
        var sequence = Interlocked.Increment(ref _nextSequence);
        var id = $"task-{sequence}-{Guid.NewGuid():N}";
        var cts = CreateLinkedCts(descriptor.ExternalCancellationToken);
        var token = cts.Token;

        var record = CreateRecord(id, sequence, descriptor, now, nowTimestamp, TaskCenterState.Running, cts);
        record.StartedUtc = now;
        record.StartedTimestamp = nowTimestamp;

        bool isNotifyOwner;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                DisposeQuietly(cts);
                throw new ObjectDisposedException(nameof(TaskCenterService));
            }

            _recordsById[id] = record;
            _orderedRecords.Add(record);
            isNotifyOwner = EnqueueNotificationLocked(id, TaskCenterChangeKind.Added, isHighPriority: true);
        }

        if (isNotifyOwner)
        {
            DrainNotifications();
        }

        var handle = new TaskCenterTaskHandle(this, id, token);
        var isInteractive = descriptor.Priority == WorkPriority.Interactive;
        var interactiveHintActive = isInteractive ? 1 : 0;
        var globalDescriptor = MapToGlobalDescriptor(descriptor.Lane, descriptor.Priority, "TaskCenter.Run");
        ConcurrencyLease? laneLease = null;
        WorkloadLease? globalLease = null;

        void ReleaseInteractiveHint()
        {
            if (Interlocked.Exchange(ref interactiveHintActive, 0) != 0)
            {
                GlobalWorkloadCoordinator.Default.AdjustExternalInteractiveWaiters(-1);
            }
        }

        if (isInteractive)
        {
            GlobalWorkloadCoordinator.Default.AdjustExternalInteractiveWaiters(1);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            if (!isInteractive)
            {
                globalLease = await GlobalWorkloadCoordinator.Default.AcquireLeaseAsync(globalDescriptor, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            var tracker = _budgetTracker;
            if (tracker != null)
            {
                laneLease = descriptor.Lane == ConcurrencyLane.Io
                    ? await tracker.AcquireIoSlotAsync(descriptor.Priority, token).ConfigureAwait(false)
                    : await tracker.AcquireCpuSlotAsync(descriptor.Priority, token).ConfigureAwait(false);
            }

            ReleaseInteractiveHint();
            token.ThrowIfCancellationRequested();
            var result = await work(handle, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                MarkTaskCancelled(id);
                throw new OperationCanceledException(token);
            }

            CompleteTask(id);
            return result;
        }
        catch (OperationCanceledException)
        {
            MarkTaskCancelled(id);
            throw;
        }
        catch (Exception ex)
        {
            handle.Fail(ex);
            throw;
        }
        finally
        {
            laneLease?.Dispose();
            globalLease?.Dispose();
            ReleaseInteractiveHint();
            DispatchAvailableWork();
        }
    }

    private static WorkloadDescriptor MapToGlobalDescriptor(ConcurrencyLane lane, WorkPriority priority, string source)
    {
        if (priority == WorkPriority.Interactive)
        {
            return new WorkloadDescriptor(WorkloadKind.LatencySensitive, WorkloadPriority.Interactive, Source: source);
        }

        return lane == ConcurrencyLane.Io
            ? new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Background, Source: source)
            : new WorkloadDescriptor(WorkloadKind.Background, WorkloadPriority.Background, Source: source);
    }

    public Task RunOperationAsync(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RunOperationAsync<object?>(
            descriptor,
            async (handle, token) =>
            {
                await work(handle, token).ConfigureAwait(false);
                return null;
            });
    }

    public bool CancelTask(string taskId)
    {
        return CancelTaskCore(taskId, force: false, outcome: OperationOutcomeKind.Cancelled, detail: null);
    }

    public int CancelAllActive()
    {
        string[] activeIds;
        lock (_syncRoot)
        {
            var ids = new List<string>();
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                var record = _orderedRecords[i];
                if (record.CanCancel && record.State is TaskCenterState.Queued or TaskCenterState.Running)
                {
                    ids.Add(record.Id);
                }
            }

            activeIds = ids.ToArray();
        }

        var cancelledCount = 0;
        for (var i = 0; i < activeIds.Length; i++)
        {
            if (CancelTaskCore(activeIds[i], force: false, outcome: OperationOutcomeKind.Cancelled, detail: null))
            {
                cancelledCount++;
            }
        }

        return cancelledCount;
    }

    public int CancelSessionTasks(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        string[] matchingIds;
        lock (_syncRoot)
        {
            var ids = new List<string>();
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                var record = _orderedRecords[i];
                if (string.Equals(record.SessionId, sessionId, StringComparison.Ordinal)
                    && record.State is TaskCenterState.Queued or TaskCenterState.Running)
                {
                    ids.Add(record.Id);
                }
            }

            matchingIds = ids.ToArray();
        }

        var cancelledCount = 0;
        for (var i = 0; i < matchingIds.Length; i++)
        {
            if (CancelTaskCore(matchingIds[i], force: true, outcome: OperationOutcomeKind.Cancelled, detail: "Session closed."))
            {
                cancelledCount++;
            }
        }

        return cancelledCount;
    }

    public int CancelProjectTasks(string projectKey)
    {
        if (string.IsNullOrWhiteSpace(projectKey))
        {
            return 0;
        }

        string[] matchingIds;
        lock (_syncRoot)
        {
            var ids = new List<string>();
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                var record = _orderedRecords[i];
                if (string.Equals(record.ProjectKey, projectKey, StringComparison.Ordinal)
                    && record.State is TaskCenterState.Queued or TaskCenterState.Running)
                {
                    ids.Add(record.Id);
                }
            }

            matchingIds = ids.ToArray();
        }

        var cancelledCount = 0;
        for (var i = 0; i < matchingIds.Length; i++)
        {
            if (CancelTaskCore(matchingIds[i], force: true, outcome: OperationOutcomeKind.Cancelled, detail: "Project closed."))
            {
                cancelledCount++;
            }
        }

        return cancelledCount;
    }

    public int ClearCompletedHistory()
    {
        return ClearCompletedHistoryCore(sessionIdFilter: null);
    }

    public int ClearCompletedHistoryForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        return ClearCompletedHistoryCore(sessionId);
    }

    public TaskCenterEntry? GetTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        var nowTimestamp = Stopwatch.GetTimestamp();
        lock (_syncRoot)
        {
            return _recordsById.TryGetValue(taskId, out var record)
                ? record.ToSnapshot(nowTimestamp)
                : null;
        }
    }

    public IReadOnlyList<TaskCenterEntry> GetSnapshot() => GetSnapshotWithRevision(out _);

    internal IReadOnlyList<TaskCenterEntry> GetSnapshotWithRevision(out long revision)
    {
        var nowTimestamp = Stopwatch.GetTimestamp();
        lock (_syncRoot)
        {
            revision = Volatile.Read(ref _revision);
            var result = new TaskCenterEntry[_orderedRecords.Count];
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                result[i] = _orderedRecords[i].ToSnapshot(nowTimestamp);
            }

            return result;
        }
    }

    public IReadOnlyList<TaskCenterEntry> GetSessionSnapshot(string sessionId) =>
        GetSessionSnapshotWithRevision(sessionId, out _);

    internal IReadOnlyList<TaskCenterEntry> GetSessionSnapshotWithRevision(string sessionId, out long revision)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            lock (_syncRoot)
            {
                revision = Volatile.Read(ref _revision);
            }

            return Array.Empty<TaskCenterEntry>();
        }

        var nowTimestamp = Stopwatch.GetTimestamp();
        lock (_syncRoot)
        {
            revision = Volatile.Read(ref _revision);
            var matches = new List<TaskCenterEntry>();
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                var record = _orderedRecords[i];
                if (string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
                {
                    matches.Add(record.ToSnapshot(nowTimestamp));
                }
            }

            return matches;
        }
    }

    public void MarkSuperseded(string taskId, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        CancellationTokenSource? ctsToCancelAndDispose = null;
        Action? onCancelCallback = null;
        Action? cancelQueuedCompletion = null;
        var isNotifyOwner = false;
        var changed = false;

        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.State = TaskCenterState.Cancelled;
            record.OutcomeKind = OperationOutcomeKind.Superseded;
            record.Stage = "Superseded";
            record.IsPaused = false;
            record.FinishedUtc = DateTime.UtcNow;
            record.FinishedTimestamp = Stopwatch.GetTimestamp();
            record.CanCancel = false;
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            onCancelCallback = record.OnCancelRequested;
            cancelQueuedCompletion = record.CancelQueuedCompletion;
            ctsToCancelAndDispose = record.Cts;
            ScrubRecordReferencesLocked(record);
            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        CancelSafely(ctsToCancelAndDispose);
        InvokeCallbackSafely(onCancelCallback, "TaskCenterService.OnCancelRequested");
        InvokeCallbackSafely(cancelQueuedCompletion, "TaskCenterService.CancelQueuedCompletion");
        DisposeQuietly(ctsToCancelAndDispose);

        if (isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    public void MarkPaused(string taskId, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        var isNotifyOwner = false;
        var changed = false;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.IsPaused = true;
            record.Stage = "Paused";
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    public void SetResult(
        string taskId,
        OperationOutcomeKind outcome,
        string? summary = null,
        IReadOnlyList<OperationDiagnosticRecord>? diagnostics = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        Func<string, string>? redactor;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var existing))
            {
                return;
            }

            redactor = existing.DiagnosticRedactor;
        }

        Exception? redactionException = null;
        var redactedSummary = summary != null
            ? ApplyRedactor(redactor, summary.Trim(), ref redactionException)
            : null;
        var redactedDiagnostics = diagnostics != null
            ? CopyAndRedactDiagnostics(diagnostics, redactor, ref redactionException)
            : null;

        if (redactionException != null)
        {
            LogWarningSafe("TaskCenterService diagnostic redactor threw an exception; returning fail-closed placeholder.", redactionException);
        }

        var isNotifyOwner = false;
        var changed = false;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            record.OutcomeKind = outcome;
            if (redactedSummary != null)
            {
                record.ResultSummary = redactedSummary;
            }

            if (redactedDiagnostics != null)
            {
                record.Diagnostics = redactedDiagnostics;
            }

            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.Updated, isHighPriority: false);
            changed = true;
        }

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    public IReadOnlyList<PerformanceOperationCountEntry> GetActiveOperationCountsByKind()
    {
        var counts = new Dictionary<PerformanceOperationKind, int>();
        lock (_syncRoot)
        {
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                var record = _orderedRecords[i];
                if (record.State is not (TaskCenterState.Queued or TaskCenterState.Running or TaskCenterState.Cancelling))
                {
                    continue;
                }

                var kind = MapCategoryToOperationKind(record.Category);
                counts[kind] = counts.TryGetValue(kind, out var existing) ? existing + 1 : 1;
            }
        }

        if (counts.Count == 0)
        {
            return Array.Empty<PerformanceOperationCountEntry>();
        }

        var result = new PerformanceOperationCountEntry[counts.Count];
        var index = 0;
        foreach (var kv in counts)
        {
            result[index++] = new PerformanceOperationCountEntry(kv.Key.ToString(), kv.Value);
        }

        Array.Sort(result, static (a, b) => string.CompareOrdinal(a.Kind, b.Kind));
        return result;
    }

    private static PerformanceOperationKind MapCategoryToOperationKind(TaskCenterCategory category) => category switch
    {
        TaskCenterCategory.Loading => PerformanceOperationKind.Load,
        TaskCenterCategory.Indexing => PerformanceOperationKind.Indexing,
        TaskCenterCategory.Preview => PerformanceOperationKind.Preview,
        TaskCenterCategory.Export => PerformanceOperationKind.Export,
        TaskCenterCategory.Patching => PerformanceOperationKind.Export,
        TaskCenterCategory.Reconstruction => PerformanceOperationKind.LinkBuild,
        TaskCenterCategory.Analysis => PerformanceOperationKind.Scan,
        _ => PerformanceOperationKind.Other
    };

    public string BuildDiagnosticsReport(LocalizationService? localization = null)
    {
        var snapshot = GetSnapshot();
        var sb = new StringBuilder(1024);
        var activeCount = 0;
        var queuedCount = 0;
        var completedCount = 0;
        var cancelledCount = 0;
        var failedCount = 0;

        for (var i = 0; i < snapshot.Count; i++)
        {
            switch (snapshot[i].State)
            {
                case TaskCenterState.Queued:
                    activeCount++;
                    queuedCount++;
                    break;
                case TaskCenterState.Running:
                case TaskCenterState.Cancelling:
                    activeCount++;
                    break;
                case TaskCenterState.Completed:
                    completedCount++;
                    break;
                case TaskCenterState.Cancelled:
                    cancelledCount++;
                    break;
                case TaskCenterState.Failed:
                    failedCount++;
                    break;
            }
        }

        sb.AppendLine("AssetStudio Task Center Diagnostics");
        sb.AppendLine($"GeneratedUtc: {DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Totals: Total={snapshot.Count}, Active={activeCount}, Queued={queuedCount}, Completed={completedCount}, Cancelled={cancelledCount}, Failed={failedCount}");
        sb.AppendLine();

        for (var i = snapshot.Count - 1; i >= 0; i--)
        {
            var entry = snapshot[i];
            var stateText = localization != null
                ? localization.GetString($"TaskCenter.State.{entry.State}")
                : entry.State.ToString();
            var categoryText = localization != null
                ? localization.GetString($"TaskCenter.Category.{entry.Category}")
                : entry.Category.ToString();
            var progressText = entry.ProgressPercent.HasValue
                ? $"{entry.ProgressPercent.Value.ToString("0.0", CultureInfo.InvariantCulture)}%"
                : "Indeterminate";

            var entrySanitization = BuildEntrySanitizationOptions(entry.ProjectKey);
            var safeTitle = DiagnosticReportSanitizer.SanitizeText(entry.Title, entrySanitization);
            sb.AppendLine($"[{entry.Id}] [{categoryText}] [{stateText}] {safeTitle} ({progressText}, Elapsed={entry.Elapsed.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s)");
            var safeSessionId = SanitizeSessionIdForReport(entry.SessionId);
            if (!string.IsNullOrWhiteSpace(safeSessionId) || !string.IsNullOrWhiteSpace(entry.OperationKind))
            {
                var sessionPart = !string.IsNullOrWhiteSpace(safeSessionId) ? $"Session={safeSessionId}, " : string.Empty;
                var safeKind = DiagnosticReportSanitizer.SanitizeText(entry.OperationKind, entrySanitization);
                sb.AppendLine($"  Context: {sessionPart}Kind={safeKind}, Outcome={entry.OutcomeKind}, Queue={entry.QueueDuration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s");
            }

            if (!string.IsNullOrWhiteSpace(entry.Stage))
            {
                sb.AppendLine($"  Stage: {DiagnosticReportSanitizer.SanitizeText(entry.Stage, entrySanitization)}");
            }

            if (!string.IsNullOrWhiteSpace(entry.Detail))
            {
                sb.AppendLine($"  Detail: {DiagnosticReportSanitizer.SanitizeText(entry.Detail, entrySanitization)}");
            }

            if (!string.IsNullOrWhiteSpace(entry.ResultSummary))
            {
                sb.AppendLine($"  Result: {DiagnosticReportSanitizer.SanitizeText(entry.ResultSummary, entrySanitization)}");
            }

            if (!string.IsNullOrWhiteSpace(entry.ErrorSummary))
            {
                sb.AppendLine($"  Error: {DiagnosticReportSanitizer.SanitizeText(entry.ErrorSummary, entrySanitization)}");
            }

            if (!string.IsNullOrWhiteSpace(entry.DiagnosticDetail))
            {
                sb.AppendLine("  Diagnostics:");
                foreach (var line in entry.DiagnosticDetail.Split('\n'))
                {
                    sb.AppendLine($"    {DiagnosticReportSanitizer.SanitizeText(line.TrimEnd('\r'), entrySanitization)}");
                }
            }

            if (entry.Diagnostics.Count > 0)
            {
                for (var d = 0; d < entry.Diagnostics.Count; d++)
                {
                    var diag = entry.Diagnostics[d];
                    var safeCode = DiagnosticReportSanitizer.SanitizeText(diag.Code, entrySanitization);
                    var safeStage = DiagnosticReportSanitizer.SanitizeText(diag.Stage, entrySanitization);
                    var safeMessage = DiagnosticReportSanitizer.SanitizeText(diag.Message, entrySanitization);
                    sb.AppendLine($"  [{diag.Severity}] {safeCode} ({safeStage}): {safeMessage}");
                }
            }
        }

        return DiagnosticReportSanitizer.SanitizeText(sb.ToString());
    }

    private static DiagnosticSanitizationOptions BuildEntrySanitizationOptions(string? projectKey)
    {
        if (string.IsNullOrWhiteSpace(projectKey))
        {
            return DiagnosticSanitizationOptions.CreateDefault();
        }

        var trimmed = projectKey.Trim();
        if (trimmed.Length < DiagnosticSanitizationOptions.MinimumTokenLength)
        {
            return DiagnosticSanitizationOptions.CreateDefault();
        }

        return DiagnosticSanitizationOptions.CreateDefault(extraSensitiveTokens: new[] { trimmed });
    }

    private static string? SanitizeSessionIdForReport(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var trimmed = sessionId.Trim();
        if (Guid.TryParse(trimmed, out _))
        {
            return trimmed;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return $"sha256:{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}";
    }

    internal void MarkRunning(string taskId, string? detail, double? progressPercent)
    {
        var isNotifyOwner = false;
        var changed = false;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.State = TaskCenterState.Running;
            record.StartedUtc ??= DateTime.UtcNow;
            record.StartedTimestamp ??= Stopwatch.GetTimestamp();
            if (record.IsPaused)
            {
                record.IsPaused = false;
                if (string.Equals(record.Stage, "Paused", StringComparison.Ordinal))
                {
                    record.Stage = string.Empty;
                }
            }

            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            if (progressPercent.HasValue)
            {
                record.ProgressPercent = ClampProgress(progressPercent.Value);
            }

            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    internal void ReportProgress(string taskId, double? progressPercent, string? detail, string? title)
    {
        ReportStructuredProgress(taskId, progressPercent, completedUnits: null, totalUnits: null, stage: null, detail, title);
    }

    internal void ReportStructuredProgress(
        string taskId,
        double? progressPercent,
        long? completedUnits,
        long? totalUnits,
        string? stage,
        string? detail,
        string? title)
    {
        var isNotifyOwner = false;
        var changed = false;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            if (record.State == TaskCenterState.Queued)
            {
                record.State = TaskCenterState.Running;
                record.StartedUtc ??= DateTime.UtcNow;
                record.StartedTimestamp ??= Stopwatch.GetTimestamp();
            }

            if (record.IsPaused)
            {
                record.IsPaused = false;
                if (string.Equals(record.Stage, "Paused", StringComparison.Ordinal))
                {
                    record.Stage = string.Empty;
                }

                changed = true;
            }

            if (progressPercent.HasValue)
            {
                var clamped = ClampProgress(progressPercent.Value);
                if (!record.ProgressPercent.HasValue || Math.Abs(record.ProgressPercent.Value - clamped) >= 0.01)
                {
                    record.ProgressPercent = clamped;
                    changed = true;
                }
            }
            else if (record.ProgressPercent.HasValue)
            {
                record.ProgressPercent = null;
                changed = true;
            }

            if (completedUnits.HasValue && record.CompletedUnits != completedUnits.Value)
            {
                record.CompletedUnits = completedUnits.Value;
                changed = true;
            }

            if (totalUnits.HasValue && record.TotalUnits != totalUnits.Value)
            {
                record.TotalUnits = totalUnits.Value;
                changed = true;
            }

            if (stage != null)
            {
                var cleanStage = stage.Trim();
                if (!string.Equals(record.Stage, cleanStage, StringComparison.Ordinal))
                {
                    record.Stage = cleanStage;
                    changed = true;
                }
            }

            if (detail != null)
            {
                var cleanDetail = detail.Trim();
                if (!string.Equals(record.Detail, cleanDetail, StringComparison.Ordinal))
                {
                    record.Detail = cleanDetail;
                    changed = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                var cleanTitle = title.Trim();
                if (!string.Equals(record.Title, cleanTitle, StringComparison.Ordinal))
                {
                    record.Title = cleanTitle;
                    changed = true;
                }
            }

            if (changed)
            {
                isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.Updated, isHighPriority: false);
            }
        }

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    internal void MarkCancelling(string taskId, string? detail)
    {
        var isNotifyOwner = false;
        var changed = false;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.State = TaskCenterState.Cancelling;
            record.IsPaused = false;
            record.CanCancel = false;
            record.OnCancelRequested = null;
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    internal void CompleteTask(string taskId, string? detail = null)
    {
        CancellationTokenSource? ctsToDispose = null;
        var isNotifyOwner = false;
        var changed = false;

        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.State = TaskCenterState.Completed;
            record.OutcomeKind = record.OutcomeKind == OperationOutcomeKind.None
                ? OperationOutcomeKind.Succeeded
                : record.OutcomeKind;
            record.IsPaused = false;
            record.StartedUtc ??= record.CreatedUtc;
            record.StartedTimestamp ??= record.CreatedTimestamp;
            record.FinishedUtc = DateTime.UtcNow;
            record.FinishedTimestamp = Stopwatch.GetTimestamp();
            record.ProgressPercent = 100.0;
            record.CanCancel = false;
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            ctsToDispose = record.Cts;
            ScrubRecordReferencesLocked(record);
            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        DisposeQuietly(ctsToDispose);

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    internal void MarkTaskCancelled(string taskId, string? detail = null)
    {
        CancellationTokenSource? ctsToDispose = null;
        var isNotifyOwner = false;
        var changed = false;

        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.State = TaskCenterState.Cancelled;
            record.OutcomeKind = record.OutcomeKind == OperationOutcomeKind.None
                ? OperationOutcomeKind.Cancelled
                : record.OutcomeKind;
            record.IsPaused = false;
            record.FinishedUtc = DateTime.UtcNow;
            record.FinishedTimestamp = Stopwatch.GetTimestamp();
            record.CanCancel = false;
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            ctsToDispose = record.Cts;
            ScrubRecordReferencesLocked(record);
            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        DisposeQuietly(ctsToDispose);

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    internal void FailTask(
        string taskId,
        string errorSummary,
        string? diagnosticDetail = null,
        IReadOnlyList<OperationDiagnosticRecord>? diagnostics = null,
        OperationOutcomeKind? outcomeKind = null)
    {
        Func<string, string>? redactor;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var existing))
            {
                return;
            }

            if (existing.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            redactor = existing.DiagnosticRedactor;
        }

        var cleanError = string.IsNullOrWhiteSpace(errorSummary) ? "Task failed." : errorSummary.Trim();
        Exception? redactionException = null;
        var redactedError = ApplyRedactor(redactor, cleanError, ref redactionException);
        var redactedDiagnosticDetail = diagnosticDetail != null
            ? ApplyRedactor(redactor, diagnosticDetail.Trim(), ref redactionException)
            : string.Empty;
        var redactedDiagnostics = diagnostics != null
            ? CopyAndRedactDiagnostics(diagnostics, redactor, ref redactionException)
            : null;

        if (redactionException != null)
        {
            LogWarningSafe("TaskCenterService diagnostic redactor threw an exception; returning fail-closed placeholder.", redactionException);
        }

        CancellationTokenSource? ctsToDispose = null;
        var isNotifyOwner = false;
        var changed = false;

        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.State = TaskCenterState.Failed;
            record.OutcomeKind = outcomeKind is { } resolvedOutcome && resolvedOutcome != OperationOutcomeKind.None
                ? resolvedOutcome
                : record.OutcomeKind == OperationOutcomeKind.None
                    ? OperationOutcomeKind.Failed
                    : record.OutcomeKind;
            record.IsPaused = false;
            record.StartedUtc ??= record.CreatedUtc;
            record.StartedTimestamp ??= record.CreatedTimestamp;
            record.FinishedUtc = DateTime.UtcNow;
            record.FinishedTimestamp = Stopwatch.GetTimestamp();
            record.CanCancel = false;

            record.ErrorSummary = redactedError;
            record.DiagnosticDetail = redactedDiagnosticDetail;
            if (redactedDiagnostics != null)
            {
                record.Diagnostics = redactedDiagnostics;
            }

            if (string.IsNullOrWhiteSpace(record.Detail))
            {
                record.Detail = record.ErrorSummary;
            }

            ctsToDispose = record.Cts;
            ScrubRecordReferencesLocked(record);
            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        DisposeQuietly(ctsToDispose);

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    internal void UpdateTerminalTaskDetails(
        string taskId,
        string? detail = null,
        string? errorSummary = null,
        string? diagnosticDetail = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        var isNotifyOwner = false;
        var changed = false;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (detail != null)
            {
                var cleanDetail = detail.Trim();
                if (!string.Equals(record.Detail, cleanDetail, StringComparison.Ordinal))
                {
                    record.Detail = cleanDetail;
                    changed = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(errorSummary))
            {
                var cleanError = errorSummary.Trim();
                if (!string.Equals(record.ErrorSummary, cleanError, StringComparison.Ordinal))
                {
                    record.ErrorSummary = cleanError;
                    changed = true;
                }
            }

            if (diagnosticDetail != null)
            {
                var cleanDiag = diagnosticDetail.Trim();
                if (!string.Equals(record.DiagnosticDetail, cleanDiag, StringComparison.Ordinal))
                {
                    record.DiagnosticDetail = cleanDiag;
                    changed = true;
                }
            }

            if (changed)
            {
                isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            }
        }

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    internal string RedactDiagnostic(string taskId, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        Func<string, string>? redactor;
        lock (_syncRoot)
        {
            redactor = _recordsById.TryGetValue(taskId, out var record) ? record.DiagnosticRedactor : null;
        }

        return ApplyRedactor(redactor, value);
    }

    internal bool IsTaskTerminal(string taskId)
    {
        lock (_syncRoot)
        {
            return _recordsById.TryGetValue(taskId, out var record)
                && record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed;
        }
    }

    internal string GetCurrentStage(string taskId)
    {
        lock (_syncRoot)
        {
            return _recordsById.TryGetValue(taskId, out var record) ? record.Stage : string.Empty;
        }
    }

    internal void OnHandleDisposed(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        CancellationTokenSource? ctsToCancelAndDispose = null;
        Action? onCancelCallback = null;
        Action? cancelQueuedCompletion = null;
        var isNotifyOwner = false;
        var changed = false;

        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return;
            }

            record.State = TaskCenterState.Cancelled;
            record.OutcomeKind = record.OutcomeKind == OperationOutcomeKind.None
                ? OperationOutcomeKind.Cancelled
                : record.OutcomeKind;
            record.IsPaused = false;
            record.FinishedUtc = DateTime.UtcNow;
            record.FinishedTimestamp = Stopwatch.GetTimestamp();
            record.CanCancel = false;
            if (string.IsNullOrWhiteSpace(record.Detail))
            {
                record.Detail = "Handle disposed before completion.";
            }

            onCancelCallback = record.OnCancelRequested;
            cancelQueuedCompletion = record.CancelQueuedCompletion;
            ctsToCancelAndDispose = record.Cts;
            ScrubRecordReferencesLocked(record);
            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        CancelSafely(ctsToCancelAndDispose);
        InvokeCallbackSafely(onCancelCallback, "TaskCenterService.OnCancelRequested");
        InvokeCallbackSafely(cancelQueuedCompletion, "TaskCenterService.CancelQueuedCompletion");
        DisposeQuietly(ctsToCancelAndDispose);

        if (isNotifyOwner)
        {
            DrainNotifications();
        }
    }

    public void Dispose()
    {
        var workers = BeginDisposeCore(out var disposeCts);
        if (workers == null)
        {
            return;
        }

        if (workers.Length > 0)
        {
            var allWorkers = Task.WhenAll(workers);
            if (allWorkers.IsCompleted)
            {
                AsyncTaskObserver.Observe(allWorkers, "TaskCenterService.Workers");
                DisposeQuietly(disposeCts);
            }
            else
            {
                _ = allWorkers.ContinueWith(
                    static (completed, state) =>
                    {
                        AsyncTaskObserver.Observe(completed, "TaskCenterService.Workers");
                        DisposeQuietly((CancellationTokenSource)state!);
                    },
                    disposeCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        else
        {
            DisposeQuietly(disposeCts);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var workers = BeginDisposeCore(out var disposeCts);
        if (workers == null)
        {
            return;
        }

        if (workers.Length > 0)
        {
            var allWorkers = Task.WhenAll(workers);
            try
            {
                await allWorkers.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogWarningSafe("TaskCenterService worker faulted during async dispose.", ex);
            }
        }

        DisposeQuietly(disposeCts);
    }

    private Task[]? BeginDisposeCore(out CancellationTokenSource disposeCts)
    {
        List<CancellationTokenSource> ctsToDispose;
        List<ConcurrencyLease> readyLeasesToDispose;
        List<WorkloadLease> readyGlobalLeasesToDispose;
        List<Action> cancelQueuedCallbacks;
        List<TaskCompletionSource<ReadyWorkItem?>> idleWaiters;
        Task[]? workers;
        disposeCts = _disposeCts;

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            var now = DateTime.UtcNow;
            var nowTimestamp = Stopwatch.GetTimestamp();

            ctsToDispose = new List<CancellationTokenSource>(_orderedRecords.Count);
            cancelQueuedCallbacks = new List<Action>();
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                var record = _orderedRecords[i];
                if (record.Cts != null)
                {
                    ctsToDispose.Add(record.Cts);
                }

                if (record.State is TaskCenterState.Queued or TaskCenterState.Running or TaskCenterState.Cancelling)
                {
                    record.State = TaskCenterState.Cancelled;
                    record.OutcomeKind = record.OutcomeKind == OperationOutcomeKind.None
                        ? OperationOutcomeKind.Cancelled
                        : record.OutcomeKind;
                    record.IsPaused = false;
                    record.FinishedUtc = now;
                    record.FinishedTimestamp = nowTimestamp;
                    record.CanCancel = false;
                    if (record.CancelQueuedCompletion != null)
                    {
                        cancelQueuedCallbacks.Add(record.CancelQueuedCompletion);
                    }

                    Interlocked.Increment(ref _revision);
                }

                ScrubRecordReferencesLocked(record);
            }

            _interactiveQueue.Clear();
            _batchQueue.Clear();
            readyLeasesToDispose = new List<ConcurrencyLease>(_readyQueue.Count);
            readyGlobalLeasesToDispose = new List<WorkloadLease>(_readyQueue.Count);
            while (_readyQueue.Count > 0)
            {
                var ready = _readyQueue.Dequeue();
                if (ready.LaneLease != null)
                {
                    readyLeasesToDispose.Add(ready.LaneLease);
                }

                if (ready.GlobalLease != null)
                {
                    readyGlobalLeasesToDispose.Add(ready.GlobalLease);
                }
            }

            CancelWatcherSlotLocked(ref _ioInteractiveWatcherCts);
            CancelWatcherSlotLocked(ref _ioBatchWatcherCts);
            CancelWatcherSlotLocked(ref _cpuInteractiveWatcherCts);
            CancelWatcherSlotLocked(ref _cpuBatchWatcherCts);

            idleWaiters = new List<TaskCompletionSource<ReadyWorkItem?>>(_idleWorkerWaiters.Count);
            while (_idleWorkerWaiters.Count > 0)
            {
                idleWaiters.Add(_idleWorkerWaiters.Dequeue());
            }

            workers = _workerTasks;
            _workerTasks = null;
        }

        for (var i = 0; i < readyLeasesToDispose.Count; i++)
        {
            readyLeasesToDispose[i].Dispose();
        }

        for (var i = 0; i < readyGlobalLeasesToDispose.Count; i++)
        {
            readyGlobalLeasesToDispose[i].Dispose();
        }

        lock (_notifyLock)
        {
            _pendingNotifications.Clear();
        }

        TaskChanged = null;
        CancelSafely(disposeCts);

        for (var i = 0; i < idleWaiters.Count; i++)
        {
            idleWaiters[i].TrySetResult(null);
        }

        for (var i = 0; i < ctsToDispose.Count; i++)
        {
            CancelSafely(ctsToDispose[i]);
        }

        for (var i = 0; i < cancelQueuedCallbacks.Count; i++)
        {
            InvokeCallbackSafely(cancelQueuedCallbacks[i], "TaskCenterService.CancelQueuedCompletion");
        }

        for (var i = 0; i < ctsToDispose.Count; i++)
        {
            DisposeQuietly(ctsToDispose[i]);
        }

        return workers ?? Array.Empty<Task>();
    }

    private bool CancelTaskCore(string taskId, bool force, OperationOutcomeKind outcome, string? detail)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        CancellationTokenSource? ctsToCancel = null;
        CancellationTokenSource? ctsToDispose = null;
        Action? onCancelCallback = null;
        Action? cancelQueuedCompletion = null;
        var isNotifyOwner = false;
        var stateChanged = false;

        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return false;
            }

            if ((!force && !record.CanCancel)
                || record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return false;
            }

            if (record.State == TaskCenterState.Queued)
            {
                record.State = TaskCenterState.Cancelled;
                record.OutcomeKind = outcome;
                record.IsPaused = false;
                record.FinishedUtc = DateTime.UtcNow;
                record.FinishedTimestamp = Stopwatch.GetTimestamp();
                record.CanCancel = false;
                if (detail != null)
                {
                    record.Detail = detail.Trim();
                }

                ctsToCancel = record.Cts;
                ctsToDispose = record.Cts;
                onCancelCallback = record.OnCancelRequested;
                cancelQueuedCompletion = record.CancelQueuedCompletion;
                ScrubRecordReferencesLocked(record);
                isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
                stateChanged = true;
            }
            else if (record.State == TaskCenterState.Running)
            {
                record.State = TaskCenterState.Cancelling;
                record.IsPaused = false;
                record.CanCancel = false;
                if (detail != null)
                {
                    record.Detail = detail.Trim();
                }

                ctsToCancel = record.Cts;
                onCancelCallback = record.OnCancelRequested;
                record.OnCancelRequested = null;
                isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
                stateChanged = true;
            }
        }

        if (!stateChanged)
        {
            return false;
        }

        CancelSafely(ctsToCancel);
        InvokeCallbackSafely(onCancelCallback, "TaskCenterService.OnCancelRequested");
        InvokeCallbackSafely(cancelQueuedCompletion, "TaskCenterService.CancelQueuedCompletion");
        DisposeQuietly(ctsToDispose);

        if (isNotifyOwner)
        {
            DrainNotifications();
        }

        if (ctsToDispose != null)
        {
            DispatchAvailableWork();
        }

        return true;
    }

    private int ClearCompletedHistoryCore(string? sessionIdFilter)
    {
        var removed = 0;
        var ctsToDispose = new List<CancellationTokenSource>();
        var isNotifyOwner = false;

        lock (_syncRoot)
        {
            for (var i = _orderedRecords.Count - 1; i >= 0; i--)
            {
                var record = _orderedRecords[i];
                if (record.State is not (TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed))
                {
                    continue;
                }

                if (sessionIdFilter != null
                    && !string.Equals(record.SessionId, sessionIdFilter, StringComparison.Ordinal))
                {
                    continue;
                }

                _orderedRecords.RemoveAt(i);
                _recordsById.Remove(record.Id);
                if (record.Cts != null)
                {
                    ctsToDispose.Add(record.Cts);
                }

                ScrubRecordReferencesLocked(record);
                removed++;
            }

            if (removed > 0)
            {
                isNotifyOwner = EnqueueNotificationLocked(null, TaskCenterChangeKind.ClearedHistory, isHighPriority: true);
            }
        }

        for (var i = 0; i < ctsToDispose.Count; i++)
        {
            DisposeQuietly(ctsToDispose[i]);
        }

        if (removed > 0 && isNotifyOwner)
        {
            DrainNotifications();
        }

        return removed;
    }

    private CancellationTokenSource CreateLinkedCts(CancellationToken externalCancellationToken)
    {
        lock (_syncRoot)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(TaskCenterService));
            }

            var disposeToken = _disposeCts.Token;
            return externalCancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken, disposeToken)
                : CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
        }
    }

    private static TaskRecord CreateRecord(
        string id,
        long sequence,
        OperationDescriptor descriptor,
        DateTime now,
        long nowTimestamp,
        TaskCenterState initialState,
        CancellationTokenSource? cts)
    {
        return new TaskRecord
        {
            Id = id,
            Sequence = sequence,
            Category = descriptor.Category,
            Title = string.IsNullOrWhiteSpace(descriptor.Title) ? descriptor.Category.ToString() : descriptor.Title.Trim(),
            Detail = descriptor.Detail?.Trim() ?? string.Empty,
            State = initialState,
            ProgressPercent = null,
            CreatedUtc = now,
            CreatedTimestamp = nowTimestamp,
            CanCancel = descriptor.CanCancel,
            OperationKind = descriptor.OperationKind?.Trim() ?? string.Empty,
            ProjectKey = descriptor.ProjectKey?.Trim() ?? string.Empty,
            SessionId = descriptor.SessionId?.Trim() ?? string.Empty,
            SessionGeneration = descriptor.SessionGeneration,
            TabId = descriptor.TabId?.Trim() ?? string.Empty,
            TabGeneration = descriptor.TabGeneration,
            RequestGeneration = descriptor.RequestGeneration,
            CompletionStrategy = descriptor.CompletionStrategy,
            TotalUnits = descriptor.TotalUnits,
            Stage = descriptor.Stage?.Trim() ?? string.Empty,
            Lane = descriptor.Lane,
            Priority = descriptor.Priority,
            Cts = cts,
            OnCancelRequested = descriptor.OnCancelRequested,
            DiagnosticRedactor = descriptor.DiagnosticRedactor
        };
    }

    private bool TryTransitionQueuedToRunning(TaskRecord record)
    {
        bool isNotifyOwner;
        lock (_syncRoot)
        {
            if (record.State != TaskCenterState.Queued || record.Cts == null || record.Cts.IsCancellationRequested)
            {
                return false;
            }

            record.State = TaskCenterState.Running;
            record.StartedUtc = DateTime.UtcNow;
            record.StartedTimestamp = Stopwatch.GetTimestamp();
            record.CancelQueuedCompletion = null;
            isNotifyOwner = EnqueueNotificationLocked(record.Id, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        }

        if (isNotifyOwner)
        {
            DrainNotifications();
        }

        return true;
    }

    private bool TryEnqueueWorkItem(QueuedWorkItem item)
    {
        EnsureWorkersStarted();

        List<(TaskCompletionSource<ReadyWorkItem?> Waiter, ReadyWorkItem Item)>? dispatches = null;
        List<PendingWatcher>? watchers = null;

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return false;
            }

            if (item.Priority == WorkPriority.Interactive)
            {
                _interactiveQueue.AddLast(item);
            }
            else
            {
                _batchQueue.AddLast(item);
            }

            CollectDispatchesLocked(ref dispatches);
            watchers = CollectNeededLaneWatchersLocked();
        }

        CompleteDispatches(dispatches);
        StartLaneWatchers(watchers);
        return true;
    }

    private void DispatchAvailableWork()
    {
        List<(TaskCompletionSource<ReadyWorkItem?> Waiter, ReadyWorkItem Item)>? dispatches = null;
        List<PendingWatcher>? watchers = null;

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            CollectDispatchesLocked(ref dispatches);
            watchers = CollectNeededLaneWatchersLocked();
        }

        CompleteDispatches(dispatches);
        StartLaneWatchers(watchers);
    }

    private void CollectDispatchesLocked(ref List<(TaskCompletionSource<ReadyWorkItem?> Waiter, ReadyWorkItem Item)>? dispatches)
    {
        while (_idleWorkerWaiters.Count > 0)
        {
            ReadyWorkItem ready;
            if (_readyQueue.Count > 0)
            {
                ready = _readyQueue.Dequeue();
            }
            else if (!TryDequeueReadyItemLocked(out ready))
            {
                break;
            }

            dispatches ??= new List<(TaskCompletionSource<ReadyWorkItem?>, ReadyWorkItem)>();
            dispatches.Add((_idleWorkerWaiters.Dequeue(), ready));
        }
    }

    private void CompleteDispatches(List<(TaskCompletionSource<ReadyWorkItem?> Waiter, ReadyWorkItem Item)>? dispatches)
    {
        if (dispatches == null)
        {
            return;
        }

        for (var i = 0; i < dispatches.Count; i++)
        {
            var (waiter, ready) = dispatches[i];
            if (!waiter.TrySetResult(ready))
            {
                ConcurrencyLease? leaseToDispose = null;
                WorkloadLease? globalLeaseToDispose = null;
                lock (_syncRoot)
                {
                    if (_disposed)
                    {
                        leaseToDispose = ready.LaneLease;
                        globalLeaseToDispose = ready.GlobalLease;
                    }
                    else
                    {
                        _readyQueue.Enqueue(ready);
                    }
                }

                leaseToDispose?.Dispose();
                globalLeaseToDispose?.Dispose();
            }
        }
    }

    private Task<ReadyWorkItem?> DequeueWorkItemAsync()
    {
        List<PendingWatcher>? watchers = null;
        ReadyWorkItem? immediate = null;
        TaskCompletionSource<ReadyWorkItem?>? waiter = null;

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return Task.FromResult<ReadyWorkItem?>(null);
            }

            if (_readyQueue.Count > 0)
            {
                immediate = _readyQueue.Dequeue();
            }
            else if (TryDequeueReadyItemLocked(out var readyItem))
            {
                immediate = readyItem;
            }
            else
            {
                waiter = new TaskCompletionSource<ReadyWorkItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _idleWorkerWaiters.Enqueue(waiter);
            }

            watchers = CollectNeededLaneWatchersLocked();
        }

        StartLaneWatchers(watchers);
        return immediate.HasValue ? Task.FromResult<ReadyWorkItem?>(immediate) : waiter!.Task;
    }

    private bool TryDequeueReadyItemLocked(out ReadyWorkItem readyItem)
    {
        var tracker = _budgetTracker;
        var preferInteractive = _interactiveQueue.Count > 0
            && (_batchQueue.Count == 0 || _consecutiveInteractiveDequeues < _interactiveBurstFairnessLimit);

        if (preferInteractive)
        {
            if (TryDequeueEligibleFromQueueLocked(_interactiveQueue, tracker, out readyItem))
            {
                _consecutiveInteractiveDequeues++;
                return true;
            }

            if (TryDequeueEligibleFromQueueLocked(_batchQueue, tracker, out readyItem))
            {
                _consecutiveInteractiveDequeues = 0;
                return true;
            }
        }
        else
        {
            if (TryDequeueEligibleFromQueueLocked(_batchQueue, tracker, out readyItem))
            {
                _consecutiveInteractiveDequeues = 0;
                return true;
            }

            if (TryDequeueEligibleFromQueueLocked(_interactiveQueue, tracker, out readyItem))
            {
                _consecutiveInteractiveDequeues++;
                return true;
            }
        }

        readyItem = default;
        return false;
    }

    private static bool TryDequeueEligibleFromQueueLocked(
        LinkedList<QueuedWorkItem> queue,
        MemoryBudgetTracker? tracker,
        out ReadyWorkItem readyItem)
    {
        var node = queue.First;
        while (node != null)
        {
            var next = node.Next;
            var candidate = node.Value;

            if (tracker == null
                || candidate.Record.State != TaskCenterState.Queued
                || candidate.Record.Cts == null
                || candidate.Record.Cts.IsCancellationRequested)
            {
                queue.Remove(node);
                readyItem = new ReadyWorkItem(candidate, laneLease: null, globalLease: null);
                return true;
            }

            // Enforce GlobalWorkloadCoordinator -> MemoryBudgetTracker ordering for batch work;
            // interactive work does not acquire a global coordinator lease.
            var currentNode = node;
            WorkloadLease? globalLease = null;
            if (candidate.Priority == WorkPriority.Batch)
            {
                var globalDescriptor = MapToGlobalDescriptor(candidate.Lane, candidate.Priority, "TaskCenter.Queued");
                try
                {
                    if (!GlobalWorkloadCoordinator.Default.TryAcquireLease(globalDescriptor, out globalLease))
                    {
                        node = next;
                        continue;
                    }
                }
                catch (ObjectDisposedException)
                {
                    queue.Remove(currentNode);
                    readyItem = new ReadyWorkItem(candidate, laneLease: null, globalLease: null);
                    return true;
                }
            }

            ConcurrencyLease? lease = null;
            bool acquired;
            try
            {
                acquired = candidate.Lane == ConcurrencyLane.Io
                    ? tracker.TryAcquireIoSlot(out lease, candidate.Priority)
                    : tracker.TryAcquireCpuSlot(out lease, candidate.Priority);
            }
            catch (ObjectDisposedException)
            {
                globalLease?.Dispose();
                queue.Remove(currentNode);
                readyItem = new ReadyWorkItem(candidate, laneLease: null, globalLease: null);
                return true;
            }

            if (acquired)
            {
                queue.Remove(currentNode);
                readyItem = new ReadyWorkItem(candidate, lease, globalLease);
                return true;
            }

            globalLease?.Dispose();
            node = next;
        }

        readyItem = default;
        return false;
    }

    private bool TryDequeueItemForLaneAndPriorityLocked(ConcurrencyLane lane, WorkPriority priority, out QueuedWorkItem item)
    {
        var targetQueue = priority == WorkPriority.Interactive ? _interactiveQueue : _batchQueue;
        if (TryRemoveFirstLiveForLaneLocked(targetQueue, lane, out item))
        {
            if (priority == WorkPriority.Interactive)
            {
                _consecutiveInteractiveDequeues++;
            }
            else
            {
                _consecutiveInteractiveDequeues = 0;
            }

            return true;
        }

        return false;
    }

    private static bool TryRemoveFirstLiveForLaneLocked(LinkedList<QueuedWorkItem> queue, ConcurrencyLane lane, out QueuedWorkItem item)
    {
        for (var node = queue.First; node != null; node = node.Next)
        {
            var candidate = node.Value;
            if (candidate.Lane != lane)
            {
                continue;
            }

            if (candidate.Record.State != TaskCenterState.Queued || candidate.Record.Cts == null || candidate.Record.Cts.IsCancellationRequested)
            {
                continue;
            }

            queue.Remove(node);
            item = candidate;
            return true;
        }

        item = default;
        return false;
    }

    private List<PendingWatcher>? CollectNeededLaneWatchersLocked()
    {
        var tracker = _budgetTracker;
        if (_disposed || tracker == null || _idleWorkerWaiters.Count == 0)
        {
            CancelWatcherSlotLocked(ref _ioInteractiveWatcherCts);
            CancelWatcherSlotLocked(ref _ioBatchWatcherCts);
            CancelWatcherSlotLocked(ref _cpuInteractiveWatcherCts);
            CancelWatcherSlotLocked(ref _cpuBatchWatcherCts);
            return null;
        }

        bool needIoInteractive = false, needIoBatch = false;
        bool needCpuInteractive = false, needCpuBatch = false;

        ScanQueueForBlockedLanes(_interactiveQueue, ref needIoInteractive, ref needIoBatch, ref needCpuInteractive, ref needCpuBatch);
        ScanQueueForBlockedLanes(_batchQueue, ref needIoInteractive, ref needIoBatch, ref needCpuInteractive, ref needCpuBatch);

        if (!needIoInteractive) CancelWatcherSlotLocked(ref _ioInteractiveWatcherCts);
        if (!needIoBatch) CancelWatcherSlotLocked(ref _ioBatchWatcherCts);
        if (!needCpuInteractive) CancelWatcherSlotLocked(ref _cpuInteractiveWatcherCts);
        if (!needCpuBatch) CancelWatcherSlotLocked(ref _cpuBatchWatcherCts);

        List<PendingWatcher>? toStart = null;
        MaybeCreateWatcherLocked(tracker, ConcurrencyLane.Io, WorkPriority.Interactive, needIoInteractive, ref _ioInteractiveWatcherCts, ref toStart);
        MaybeCreateWatcherLocked(tracker, ConcurrencyLane.Io, WorkPriority.Batch, needIoBatch, ref _ioBatchWatcherCts, ref toStart);
        MaybeCreateWatcherLocked(tracker, ConcurrencyLane.Cpu, WorkPriority.Interactive, needCpuInteractive, ref _cpuInteractiveWatcherCts, ref toStart);
        MaybeCreateWatcherLocked(tracker, ConcurrencyLane.Cpu, WorkPriority.Batch, needCpuBatch, ref _cpuBatchWatcherCts, ref toStart);
        return toStart;
    }

    private static void ScanQueueForBlockedLanes(
        LinkedList<QueuedWorkItem> queue,
        ref bool needIoInteractive,
        ref bool needIoBatch,
        ref bool needCpuInteractive,
        ref bool needCpuBatch)
    {
        for (var node = queue.First; node != null; node = node.Next)
        {
            var item = node.Value;
            if (item.Record.State != TaskCenterState.Queued || item.Record.Cts == null || item.Record.Cts.IsCancellationRequested)
            {
                continue;
            }

            if (item.Lane == ConcurrencyLane.Io)
            {
                if (item.Priority == WorkPriority.Interactive) needIoInteractive = true;
                else needIoBatch = true;
            }
            else
            {
                if (item.Priority == WorkPriority.Interactive) needCpuInteractive = true;
                else needCpuBatch = true;
            }
        }
    }

    private void MaybeCreateWatcherLocked(
        MemoryBudgetTracker tracker,
        ConcurrencyLane lane,
        WorkPriority priority,
        bool needed,
        ref CancellationTokenSource? slot,
        ref List<PendingWatcher>? toStart)
    {
        if (!needed || slot != null)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        slot = cts;
        toStart ??= new List<PendingWatcher>(2);
        toStart.Add(new PendingWatcher(tracker, lane, priority, cts, cts.Token));
    }

    private static void CancelWatcherSlotLocked(ref CancellationTokenSource? slot)
    {
        var existing = slot;
        if (existing != null)
        {
            slot = null;
            CancelSafely(existing);
        }
    }

    private void ClearWatcherSlotIfMatchLocked(ConcurrencyLane lane, WorkPriority priority, CancellationTokenSource cts)
    {
        if (lane == ConcurrencyLane.Io)
        {
            if (priority == WorkPriority.Interactive)
            {
                if (ReferenceEquals(_ioInteractiveWatcherCts, cts)) _ioInteractiveWatcherCts = null;
            }
            else
            {
                if (ReferenceEquals(_ioBatchWatcherCts, cts)) _ioBatchWatcherCts = null;
            }
        }
        else
        {
            if (priority == WorkPriority.Interactive)
            {
                if (ReferenceEquals(_cpuInteractiveWatcherCts, cts)) _cpuInteractiveWatcherCts = null;
            }
            else
            {
                if (ReferenceEquals(_cpuBatchWatcherCts, cts)) _cpuBatchWatcherCts = null;
            }
        }
    }

    private void StartLaneWatchers(List<PendingWatcher>? watchers)
    {
        if (watchers == null)
        {
            return;
        }

        for (var i = 0; i < watchers.Count; i++)
        {
            var watcher = watchers[i];
            AsyncTaskObserver.Observe(WatchLaneSlotAsync(watcher), "TaskCenterService.LaneWatcher");
        }
    }

    private async Task WatchLaneSlotAsync(PendingWatcher watcher)
    {
        WorkloadLease? globalLease = null;
        ConcurrencyLease? lease = null;
        var leasesTransferred = false;
        try
        {
            if (watcher.Priority == WorkPriority.Batch)
            {
                var globalDescriptor = MapToGlobalDescriptor(watcher.Lane, watcher.Priority, "TaskCenter.Watcher");
                globalLease = await GlobalWorkloadCoordinator.Default.AcquireLeaseAsync(globalDescriptor, watcher.Token).ConfigureAwait(false);
            }

            lease = watcher.Lane == ConcurrencyLane.Io
                ? await watcher.Tracker.AcquireIoSlotAsync(watcher.Priority, watcher.Token).ConfigureAwait(false)
                : await watcher.Tracker.AcquireCpuSlotAsync(watcher.Priority, watcher.Token).ConfigureAwait(false);

            List<(TaskCompletionSource<ReadyWorkItem?> Waiter, ReadyWorkItem Item)>? dispatches = null;
            List<PendingWatcher>? nextWatchers = null;

            lock (_syncRoot)
            {
                ClearWatcherSlotIfMatchLocked(watcher.Lane, watcher.Priority, watcher.Cts);
                if (!_disposed
                    && ReferenceEquals(_budgetTracker, watcher.Tracker)
                    && _idleWorkerWaiters.Count > 0
                    && TryDequeueItemForLaneAndPriorityLocked(watcher.Lane, watcher.Priority, out var item))
                {
                    var ready = new ReadyWorkItem(item, lease, globalLease);
                    leasesTransferred = true;
                    dispatches = new List<(TaskCompletionSource<ReadyWorkItem?>, ReadyWorkItem)>(1)
                    {
                        (_idleWorkerWaiters.Dequeue(), ready)
                    };
                }

                CollectDispatchesLocked(ref dispatches);
                nextWatchers = CollectNeededLaneWatchersLocked();
            }

            CompleteDispatches(dispatches);
            StartLaneWatchers(nextWatchers);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogWarningSafe("TaskCenterService lane watcher failed unexpectedly.", ex);
        }
        finally
        {
            if (!leasesTransferred)
            {
                lease?.Dispose();
                globalLease?.Dispose();
            }

            lock (_syncRoot)
            {
                ClearWatcherSlotIfMatchLocked(watcher.Lane, watcher.Priority, watcher.Cts);
            }

            DisposeQuietly(watcher.Cts);
        }
    }

    private void EnsureWorkersStarted()
    {
        if (Interlocked.CompareExchange(ref _workersStarted, 1, 0) != 0)
        {
            return;
        }

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            var workers = new Task[_maxConcurrency];
            for (var i = 0; i < workers.Length; i++)
            {
                workers[i] = Task.Run(WorkerLoopAsync);
            }

            _workerTasks = workers;
        }
    }

    private async Task WorkerLoopAsync()
    {
        try
        {
            while (true)
            {
                var next = await DequeueWorkItemAsync().ConfigureAwait(false);
                if (!next.HasValue)
                {
                    return;
                }

                try
                {
                    await next.Value.Item.ExecuteAsync(next.Value.LaneLease, next.Value.GlobalLease).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    LogWarningSafe("TaskCenterService worker item failed unexpectedly.", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogErrorSafe("TaskCenterService worker loop terminated unexpectedly.", ex);
        }
    }

    private bool EnqueueNotificationLocked(string? taskId, TaskCenterChangeKind kind, bool isHighPriority)
    {
        lock (_notifyLock)
        {
            if (_disposed)
            {
                return false;
            }

            Interlocked.Increment(ref _revision);
            _pendingNotifications.Enqueue(new TaskCenterChangeEvent(taskId, kind, isHighPriority));
            if (_isDispatchingNotifications)
            {
                return false;
            }

            _isDispatchingNotifications = true;
            return true;
        }
    }

    private void DrainNotifications()
    {
        while (true)
        {
            TaskCenterChangeEvent evt;
            lock (_notifyLock)
            {
                if (_disposed || _pendingNotifications.Count == 0)
                {
                    _pendingNotifications.Clear();
                    _isDispatchingNotifications = false;
                    return;
                }

                evt = _pendingNotifications.Dequeue();
            }

            var handlers = TaskChanged;
            if (handlers == null)
            {
                continue;
            }

            var invocationList = handlers.GetInvocationList();
            for (var i = 0; i < invocationList.Length; i++)
            {
                try
                {
                    ((Action<TaskCenterChangeEvent>)invocationList[i])(evt);
                }
                catch (Exception ex)
                {
                    LogWarningSafe("TaskCenterService subscriber threw an exception during notification.", ex);
                }
            }
        }
    }

    private static void ScrubRecordReferencesLocked(TaskRecord record)
    {
        record.OnCancelRequested = null;
        record.CancelQueuedCompletion = null;
        record.DiagnosticRedactor = null;
        record.Cts = null;
    }

    private static string ApplyRedactor(Func<string, string>? redactor, string value)
    {
        Exception? redactionException = null;
        var result = ApplyRedactor(redactor, value, ref redactionException);
        if (redactionException != null)
        {
            LogWarningSafe("TaskCenterService diagnostic redactor threw an exception; returning fail-closed placeholder.", redactionException);
        }

        return result;
    }

    private static string ApplyRedactor(Func<string, string>? redactor, string value, ref Exception? redactionException)
    {
        if (redactor == null || string.IsNullOrEmpty(value))
        {
            return value;
        }

        try
        {
            return redactor(value) ?? string.Empty;
        }
        catch (Exception ex)
        {
            redactionException ??= ex;
            return "[redaction-error]";
        }
    }

    private static OperationDiagnosticRecord[] CopyAndRedactDiagnostics(
        IReadOnlyList<OperationDiagnosticRecord> source,
        Func<string, string>? redactor,
        ref Exception? redactionException)
    {
        if (source.Count == 0)
        {
            return Array.Empty<OperationDiagnosticRecord>();
        }

        var copy = new OperationDiagnosticRecord[source.Count];
        for (var i = 0; i < source.Count; i++)
        {
            var item = source[i];
            copy[i] = redactor == null
                ? item
                : item with
                {
                    Message = ApplyRedactor(redactor, item.Message, ref redactionException)
                };
        }

        return copy;
    }

    private static TimeSpan ElapsedFromTicks(long startTicks, long endTicks)
    {
        var delta = endTicks - startTicks;
        if (delta <= 0)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromSeconds((double)delta / Stopwatch.Frequency);
    }

    private static void InvokeCallbackSafely(Action? callback, string context)
    {
        if (callback == null)
        {
            return;
        }

        try
        {
            callback();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogWarningSafe($"Callback '{context}' threw an exception.", ex);
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException ex)
        {
            LogWarningSafe("Cancellation callback raised an exception.", ex);
        }
    }

    private static void LogWarningSafe(string message, Exception ex)
    {
        try
        {
            Logger.Warning($"{message} {ex.GetType().Name}: {ex.Message}");
        }
        catch
        {
        }
    }

    private static void LogErrorSafe(string message, Exception ex)
    {
        try
        {
            Logger.Error(message, ex);
        }
        catch
        {
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed))
        {
            throw new ObjectDisposedException(nameof(TaskCenterService));
        }
    }

    private static double ClampProgress(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return 0.0;
        }

        return Math.Clamp(value, 0.0, 100.0);
    }

    private static void DisposeQuietly(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal bool HasCancelCallback(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        lock (_syncRoot)
        {
            return _recordsById.TryGetValue(taskId, out var record) && record.OnCancelRequested != null;
        }
    }

    private sealed class TaskRecord
    {
        public string Id { get; init; } = string.Empty;
        public long Sequence { get; init; }
        public TaskCenterCategory Category { get; init; }
        public string Title { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public TaskCenterState State { get; set; }
        public double? ProgressPercent { get; set; }
        public DateTime CreatedUtc { get; init; }
        public DateTime? StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public long CreatedTimestamp { get; init; }
        public long? StartedTimestamp { get; set; }
        public long? FinishedTimestamp { get; set; }
        public string ErrorSummary { get; set; } = string.Empty;
        public string DiagnosticDetail { get; set; } = string.Empty;
        public bool CanCancel { get; set; }
        public string OperationKind { get; init; } = string.Empty;
        public string ProjectKey { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public long SessionGeneration { get; init; }
        public string TabId { get; init; } = string.Empty;
        public long TabGeneration { get; init; }
        public long RequestGeneration { get; init; }
        public OperationOutcomeKind OutcomeKind { get; set; }
        public OperationCompletionStrategy CompletionStrategy { get; init; }
        public long? CompletedUnits { get; set; }
        public long? TotalUnits { get; set; }
        public string Stage { get; set; } = string.Empty;
        public string ResultSummary { get; set; } = string.Empty;
        public OperationDiagnosticRecord[] Diagnostics { get; set; } = Array.Empty<OperationDiagnosticRecord>();
        public bool IsPaused { get; set; }
        public ConcurrencyLane Lane { get; init; }
        public WorkPriority Priority { get; init; }
        public CancellationTokenSource? Cts { get; set; }
        public Action? OnCancelRequested { get; set; }
        public Action? CancelQueuedCompletion { get; set; }
        public Func<string, string>? DiagnosticRedactor { get; set; }

        public TaskCenterEntry ToSnapshot(long nowTimestamp)
        {
            var queueEnd = StartedTimestamp ?? FinishedTimestamp ?? nowTimestamp;
            var queueDuration = ElapsedFromTicks(CreatedTimestamp, queueEnd);
            var duration = StartedTimestamp.HasValue
                ? ElapsedFromTicks(StartedTimestamp.Value, FinishedTimestamp ?? nowTimestamp)
                : TimeSpan.Zero;

            return new TaskCenterEntry
            {
                Id = Id,
                Sequence = Sequence,
                Category = Category,
                Title = Title,
                Detail = Detail,
                State = State,
                ProgressPercent = ProgressPercent,
                CreatedUtc = CreatedUtc,
                StartedUtc = StartedUtc,
                FinishedUtc = FinishedUtc,
                ErrorSummary = ErrorSummary,
                DiagnosticDetail = DiagnosticDetail,
                CanCancel = CanCancel,
                OperationKind = OperationKind,
                ProjectKey = ProjectKey,
                SessionId = SessionId,
                SessionGeneration = SessionGeneration,
                TabId = TabId,
                TabGeneration = TabGeneration,
                RequestGeneration = RequestGeneration,
                Duration = duration,
                QueueDuration = queueDuration,
                HasMonotonicDuration = true,
                OutcomeKind = OutcomeKind,
                CompletionStrategy = CompletionStrategy,
                CompletedUnits = CompletedUnits,
                TotalUnits = TotalUnits,
                Stage = Stage,
                ResultSummary = ResultSummary,
                Diagnostics = Diagnostics,
                IsPaused = IsPaused,
                Lane = Lane,
                Priority = Priority
            };
        }
    }

    private readonly struct QueuedWorkItem
    {
        public QueuedWorkItem(TaskRecord record, ConcurrencyLane lane, WorkPriority priority, Func<ConcurrencyLease?, WorkloadLease?, Task> executeAsync)
        {
            Record = record;
            Lane = lane;
            Priority = priority;
            ExecuteAsync = executeAsync;
        }

        public TaskRecord Record { get; }
        public ConcurrencyLane Lane { get; }
        public WorkPriority Priority { get; }
        public Func<ConcurrencyLease?, WorkloadLease?, Task> ExecuteAsync { get; }
    }

    private readonly struct ReadyWorkItem
    {
        public ReadyWorkItem(QueuedWorkItem item, ConcurrencyLease? laneLease, WorkloadLease? globalLease)
        {
            Item = item;
            LaneLease = laneLease;
            GlobalLease = globalLease;
        }

        public QueuedWorkItem Item { get; }
        public ConcurrencyLease? LaneLease { get; }
        public WorkloadLease? GlobalLease { get; }
    }

    private readonly struct PendingWatcher
    {
        public PendingWatcher(MemoryBudgetTracker tracker, ConcurrencyLane lane, WorkPriority priority, CancellationTokenSource cts, CancellationToken token)
        {
            Tracker = tracker;
            Lane = lane;
            Priority = priority;
            Cts = cts;
            Token = token;
        }

        public MemoryBudgetTracker Tracker { get; }
        public ConcurrencyLane Lane { get; }
        public WorkPriority Priority { get; }
        public CancellationTokenSource Cts { get; }
        public CancellationToken Token { get; }
    }
}
