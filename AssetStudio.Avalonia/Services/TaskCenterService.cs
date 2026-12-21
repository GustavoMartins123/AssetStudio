#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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
    UnsupportedFormat = 6
}

public sealed record OperationDiagnosticRecord(
    string Code,
    string Stage,
    string Severity,
    string Message,
    string? FilePath = null,
    long? PathId = null,
    string? AssetType = null);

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
        var rawSummary = string.IsNullOrWhiteSpace(errorSummary)
            ? exception.Message
            : errorSummary.Trim();
        var rawDiagnostic = $"{exception.GetType().FullName}: {exception.Message}";
        if (!string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            rawDiagnostic = rawDiagnostic + Environment.NewLine + exception.StackTrace;
        }

        var summary = _owner.RedactDiagnostic(_taskId, rawSummary);
        var diagnostic = _owner.RedactDiagnostic(_taskId, rawDiagnostic);
        var record = new OperationDiagnosticRecord(
            Code: exception.GetType().Name,
            Stage: _owner.GetCurrentStage(_taskId),
            Severity: "Error",
            Message: summary);
        _owner.FailTask(_taskId, summary, diagnostic, new[] { record });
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

public sealed class TaskCenterService : IDisposable
{
    private readonly object _syncRoot = new();
    private readonly object _notifyLock = new();
    private readonly Dictionary<string, TaskRecord> _recordsById = new(StringComparer.Ordinal);
    private readonly List<TaskRecord> _orderedRecords = new();
    private readonly Queue<QueuedWorkItem> _interactiveQueue = new();
    private readonly Queue<QueuedWorkItem> _batchQueue = new();
    private readonly Queue<TaskCompletionSource<QueuedWorkItem?>> _idleWorkerWaiters = new();
    private readonly Queue<TaskCenterChangeEvent> _pendingNotifications = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly int _maxConcurrency;
    private readonly int _interactiveBurstFairnessLimit;

    private volatile MemoryBudgetTracker? _budgetTracker;
    private long _nextSequence;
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
        var record = CreateRecord(id, sequence, descriptor, now, nowTimestamp, TaskCenterState.Queued, cts);
        record.CancelQueuedCompletion = () => tcs.TrySetCanceled(token);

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

        if (token.IsCancellationRequested)
        {
            tcs.TrySetCanceled(token);
            MarkTaskCancelled(id, detail: "Cancelled before execution.");
            return tcs.Task;
        }

        var handle = new TaskCenterTaskHandle(this, id, token);
        var lane = descriptor.Lane;
        var priority = descriptor.Priority;

        var workItem = new QueuedWorkItem(
            record,
            priority,
            async () =>
            {
                if (!TryTransitionQueuedToRunning(record))
                {
                    tcs.TrySetCanceled(token);
                    return;
                }

                ConcurrencyLease? laneLease = null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var tracker = _budgetTracker;
                    if (tracker != null)
                    {
                        laneLease = lane == ConcurrencyLane.Io
                            ? await tracker.AcquireIoSlotAsync(priority, token).ConfigureAwait(false)
                            : await tracker.AcquireCpuSlotAsync(priority, token).ConfigureAwait(false);
                    }

                    token.ThrowIfCancellationRequested();
                    var result = await work(handle, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(token);
                        MarkTaskCancelled(id);
                    }
                    else
                    {
                        CompleteTask(id);
                        tcs.TrySetResult(result);
                    }
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(token);
                    MarkTaskCancelled(id);
                }
                catch (Exception ex)
                {
                    handle.Fail(ex);
                    tcs.TrySetException(ex);
                }
                finally
                {
                    laneLease?.Dispose();
                }
            });

        if (!TryEnqueueWorkItem(workItem))
        {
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
        ConcurrencyLease? laneLease = null;

        try
        {
            token.ThrowIfCancellationRequested();
            var tracker = _budgetTracker;
            if (tracker != null)
            {
                laneLease = descriptor.Lane == ConcurrencyLane.Io
                    ? await tracker.AcquireIoSlotAsync(descriptor.Priority, token).ConfigureAwait(false)
                    : await tracker.AcquireCpuSlotAsync(descriptor.Priority, token).ConfigureAwait(false);
            }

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
        }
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

    public IReadOnlyList<TaskCenterEntry> GetSnapshot()
    {
        var nowTimestamp = Stopwatch.GetTimestamp();
        lock (_syncRoot)
        {
            var result = new TaskCenterEntry[_orderedRecords.Count];
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                result[i] = _orderedRecords[i].ToSnapshot(nowTimestamp);
            }

            return result;
        }
    }

    public IReadOnlyList<TaskCenterEntry> GetSessionSnapshot(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Array.Empty<TaskCenterEntry>();
        }

        var nowTimestamp = Stopwatch.GetTimestamp();
        lock (_syncRoot)
        {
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

        var isNotifyOwner = false;
        var changed = false;
        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return;
            }

            record.OutcomeKind = outcome;
            if (summary != null)
            {
                record.ResultSummary = ApplyRedactor(record.DiagnosticRedactor, summary.Trim());
            }

            if (diagnostics != null)
            {
                record.Diagnostics = CopyAndRedactDiagnostics(diagnostics, record.DiagnosticRedactor);
            }

            isNotifyOwner = EnqueueNotificationLocked(taskId, TaskCenterChangeKind.Updated, isHighPriority: false);
            changed = true;
        }

        if (changed && isNotifyOwner)
        {
            DrainNotifications();
        }
    }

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

            sb.AppendLine($"[{entry.Id}] [{categoryText}] [{stateText}] {entry.Title} ({progressText}, Elapsed={entry.Elapsed.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s)");
            if (!string.IsNullOrWhiteSpace(entry.SessionId) || !string.IsNullOrWhiteSpace(entry.ProjectKey) || !string.IsNullOrWhiteSpace(entry.OperationKind))
            {
                sb.AppendLine($"  Context: Session={entry.SessionId}, Project={entry.ProjectKey}, Kind={entry.OperationKind}, Outcome={entry.OutcomeKind}, Queue={entry.QueueDuration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s");
            }

            if (!string.IsNullOrWhiteSpace(entry.Stage))
            {
                sb.AppendLine($"  Stage: {entry.Stage}");
            }

            if (!string.IsNullOrWhiteSpace(entry.Detail))
            {
                sb.AppendLine($"  Detail: {entry.Detail}");
            }

            if (!string.IsNullOrWhiteSpace(entry.ResultSummary))
            {
                sb.AppendLine($"  Result: {entry.ResultSummary}");
            }

            if (!string.IsNullOrWhiteSpace(entry.ErrorSummary))
            {
                sb.AppendLine($"  Error: {entry.ErrorSummary}");
            }

            if (!string.IsNullOrWhiteSpace(entry.DiagnosticDetail))
            {
                sb.AppendLine("  Diagnostics:");
                foreach (var line in entry.DiagnosticDetail.Split('\n'))
                {
                    sb.AppendLine($"    {line.TrimEnd('\r')}");
                }
            }

            if (entry.Diagnostics.Count > 0)
            {
                for (var d = 0; d < entry.Diagnostics.Count; d++)
                {
                    var diag = entry.Diagnostics[d];
                    sb.AppendLine($"  [{diag.Severity}] {diag.Code} ({diag.Stage}): {diag.Message}");
                }
            }
        }

        return sb.ToString();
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
        IReadOnlyList<OperationDiagnosticRecord>? diagnostics = null)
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

            record.State = TaskCenterState.Failed;
            record.OutcomeKind = record.OutcomeKind == OperationOutcomeKind.None
                ? OperationOutcomeKind.Failed
                : record.OutcomeKind;
            record.IsPaused = false;
            record.StartedUtc ??= record.CreatedUtc;
            record.StartedTimestamp ??= record.CreatedTimestamp;
            record.FinishedUtc = DateTime.UtcNow;
            record.FinishedTimestamp = Stopwatch.GetTimestamp();
            record.CanCancel = false;

            var cleanError = string.IsNullOrWhiteSpace(errorSummary) ? "Task failed." : errorSummary.Trim();
            record.ErrorSummary = ApplyRedactor(record.DiagnosticRedactor, cleanError);
            record.DiagnosticDetail = diagnosticDetail != null
                ? ApplyRedactor(record.DiagnosticRedactor, diagnosticDetail.Trim())
                : string.Empty;
            if (diagnostics != null)
            {
                record.Diagnostics = CopyAndRedactDiagnostics(diagnostics, record.DiagnosticRedactor);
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
        List<CancellationTokenSource> ctsToDispose;
        List<Action> cancelQueuedCallbacks;
        List<TaskCompletionSource<QueuedWorkItem?>> idleWaiters;
        Task[]? workers;

        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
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
                }

                ScrubRecordReferencesLocked(record);
            }

            _interactiveQueue.Clear();
            _batchQueue.Clear();
            idleWaiters = new List<TaskCompletionSource<QueuedWorkItem?>>(_idleWorkerWaiters.Count);
            while (_idleWorkerWaiters.Count > 0)
            {
                idleWaiters.Add(_idleWorkerWaiters.Dequeue());
            }

            workers = _workerTasks;
            _workerTasks = null;
        }

        lock (_notifyLock)
        {
            _pendingNotifications.Clear();
        }

        TaskChanged = null;
        CancelSafely(_disposeCts);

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

        if (workers != null && workers.Length > 0)
        {
            var allWorkers = Task.WhenAll(workers);
            if (allWorkers.IsCompleted)
            {
                AsyncTaskObserver.Observe(allWorkers, "TaskCenterService.Workers");
                DisposeQuietly(_disposeCts);
            }
            else
            {
                var disposeCts = _disposeCts;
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
            DisposeQuietly(_disposeCts);
        }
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
        return externalCancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken, _disposeCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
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

        TaskCompletionSource<QueuedWorkItem?>? idleWaiter = null;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return false;
            }

            if (_idleWorkerWaiters.Count > 0)
            {
                idleWaiter = _idleWorkerWaiters.Dequeue();
            }
            else if (item.Priority == WorkPriority.Interactive)
            {
                _interactiveQueue.Enqueue(item);
            }
            else
            {
                _batchQueue.Enqueue(item);
            }
        }

        if (idleWaiter != null)
        {
            if (!idleWaiter.TrySetResult(item))
            {
                return TryEnqueueWorkItem(item);
            }
        }

        return true;
    }

    private Task<QueuedWorkItem?> DequeueWorkItemAsync()
    {
        lock (_syncRoot)
        {
            if (TryDequeueReadyItemLocked(out var readyItem))
            {
                return Task.FromResult<QueuedWorkItem?>(readyItem);
            }

            if (_disposed)
            {
                return Task.FromResult<QueuedWorkItem?>(null);
            }

            var waiter = new TaskCompletionSource<QueuedWorkItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _idleWorkerWaiters.Enqueue(waiter);
            return waiter.Task;
        }
    }

    private bool TryDequeueReadyItemLocked(out QueuedWorkItem item)
    {
        if (_interactiveQueue.Count > 0
            && (_batchQueue.Count == 0 || _consecutiveInteractiveDequeues < _interactiveBurstFairnessLimit))
        {
            item = _interactiveQueue.Dequeue();
            _consecutiveInteractiveDequeues++;
            return true;
        }

        if (_batchQueue.Count > 0)
        {
            item = _batchQueue.Dequeue();
            _consecutiveInteractiveDequeues = 0;
            return true;
        }

        item = default;
        return false;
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
                    await next.Value.ExecuteAsync().ConfigureAwait(false);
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
        if (redactor == null || string.IsNullOrEmpty(value))
        {
            return value;
        }

        try
        {
            return redactor(value) ?? string.Empty;
        }
        catch
        {
            return value;
        }
    }

    private static OperationDiagnosticRecord[] CopyAndRedactDiagnostics(
        IReadOnlyList<OperationDiagnosticRecord> source,
        Func<string, string>? redactor)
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
                    Message = ApplyRedactor(redactor, item.Message)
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
        ObjectDisposedException.ThrowIf(_disposed, this);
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
        public QueuedWorkItem(TaskRecord record, WorkPriority priority, Func<Task> executeAsync)
        {
            Record = record;
            Priority = priority;
            ExecuteAsync = executeAsync;
        }

        public TaskRecord Record { get; }
        public WorkPriority Priority { get; }
        public Func<Task> ExecuteAsync { get; }
    }
}
