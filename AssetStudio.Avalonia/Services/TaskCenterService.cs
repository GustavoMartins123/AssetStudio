#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Channels;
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

    public bool IsIndeterminate => !ProgressPercent.HasValue;

    public bool IsActive => State is TaskCenterState.Queued or TaskCenterState.Running or TaskCenterState.Cancelling;

    public bool IsTerminal => State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed;

    public TimeSpan Elapsed
    {
        get
        {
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

public sealed class TaskCenterTaskHandle
{
    private readonly TaskCenterService _owner;
    private readonly string _taskId;
    private readonly CancellationToken _token;

    internal TaskCenterTaskHandle(TaskCenterService owner, string taskId, CancellationToken token)
    {
        _owner = owner;
        _taskId = taskId;
        _token = token;
    }

    public string TaskId => _taskId;

    public CancellationToken Token => _token;

    public void MarkRunning(string? detail = null, double? progressPercent = null)
    {
        _owner.MarkRunning(_taskId, detail, progressPercent);
    }

    public void ReportProgress(double? progressPercent, string? detail = null, string? title = null)
    {
        _owner.ReportProgress(_taskId, progressPercent, detail, title);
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

    public void Fail(string errorSummary, string? diagnosticDetail = null)
    {
        _owner.FailTask(_taskId, errorSummary, diagnosticDetail);
    }

    public void Fail(Exception exception, string? errorSummary = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var summary = string.IsNullOrWhiteSpace(errorSummary)
            ? exception.Message
            : errorSummary.Trim();
        var diagnostic = $"{exception.GetType().FullName}: {exception.Message}";
        if (!string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            diagnostic = diagnostic + Environment.NewLine + exception.StackTrace;
        }

        _owner.FailTask(_taskId, summary, diagnostic);
    }

    public bool RequestCancel()
    {
        return _owner.CancelTask(_taskId);
    }
}

public sealed class TaskCenterService : IDisposable
{
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, TaskRecord> _recordsById = new(StringComparer.Ordinal);
    private readonly List<TaskRecord> _orderedRecords = new();
    private readonly Channel<QueuedWorkItem> _workChannel;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly int _maxConcurrency;

    private long _nextSequence;
    private int _workersStarted;
    private Task[]? _workerTasks;
    private bool _disposed;

    public TaskCenterService(int maxConcurrency = 0)
    {
        _maxConcurrency = maxConcurrency > 0
            ? maxConcurrency
            : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        _workChannel = Channel.CreateUnbounded<QueuedWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    public event Action<TaskCenterChangeEvent>? TaskChanged;

    public int MaxConcurrency => _maxConcurrency;

    public TaskCenterTaskHandle BeginTrackedTask(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        Action? onCancelRequested = null,
        bool startImmediately = true)
    {
        ThrowIfDisposed();

        var now = DateTime.UtcNow;
        var sequence = Interlocked.Increment(ref _nextSequence);
        var id = $"task-{sequence}-{Guid.NewGuid():N}";
        var cts = new CancellationTokenSource();

        var record = new TaskRecord
        {
            Id = id,
            Sequence = sequence,
            Category = category,
            Title = string.IsNullOrWhiteSpace(title) ? category.ToString() : title.Trim(),
            Detail = detail?.Trim() ?? string.Empty,
            State = startImmediately ? TaskCenterState.Running : TaskCenterState.Queued,
            ProgressPercent = null,
            CreatedUtc = now,
            StartedUtc = startImmediately ? now : null,
            CanCancel = canCancel,
            Cts = cts,
            OnCancelRequested = onCancelRequested
        };

        lock (_syncRoot)
        {
            _recordsById[id] = record;
            _orderedRecords.Add(record);
        }

        NotifyChanged(id, TaskCenterChangeKind.Added, isHighPriority: true);
        return new TaskCenterTaskHandle(this, id, cts.Token);
    }

    public Task<T> EnqueueAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        ThrowIfDisposed();

        var now = DateTime.UtcNow;
        var sequence = Interlocked.Increment(ref _nextSequence);
        var id = $"task-{sequence}-{Guid.NewGuid():N}";
        var cts = externalCancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken, _disposeCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var token = cts.Token;

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var record = new TaskRecord
        {
            Id = id,
            Sequence = sequence,
            Category = category,
            Title = string.IsNullOrWhiteSpace(title) ? category.ToString() : title.Trim(),
            Detail = initialDetail?.Trim() ?? string.Empty,
            State = TaskCenterState.Queued,
            ProgressPercent = null,
            CreatedUtc = now,
            CanCancel = canCancel,
            Cts = cts,
            CancelQueuedCompletion = () => tcs.TrySetCanceled(token)
        };

        lock (_syncRoot)
        {
            _recordsById[id] = record;
            _orderedRecords.Add(record);
        }

        NotifyChanged(id, TaskCenterChangeKind.Added, isHighPriority: true);

        if (token.IsCancellationRequested)
        {
            MarkTaskCancelled(id, detail: "Cancelled before execution.");
            tcs.TrySetCanceled(token);
            return tcs.Task;
        }

        var handle = new TaskCenterTaskHandle(this, id, token);
        EnsureWorkersStarted();

        var workItem = new QueuedWorkItem(
            record,
            async () =>
            {
                if (!TryTransitionQueuedToRunning(record))
                {
                    tcs.TrySetCanceled(token);
                    return;
                }

                try
                {
                    token.ThrowIfCancellationRequested();
                    var result = await work(handle, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                    {
                        MarkTaskCancelled(id);
                        tcs.TrySetCanceled(token);
                    }
                    else
                    {
                        CompleteTask(id);
                        tcs.TrySetResult(result);
                    }
                }
                catch (OperationCanceledException)
                {
                    MarkTaskCancelled(id);
                    tcs.TrySetCanceled(token);
                }
                catch (Exception ex)
                {
                    handle.Fail(ex);
                    tcs.TrySetException(ex);
                }
            });

        if (!_workChannel.Writer.TryWrite(workItem))
        {
            MarkTaskCancelled(id, detail: "Task queue closed.");
            tcs.TrySetCanceled();
        }

        return tcs.Task;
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
        return EnqueueAsync<object?>(
            category,
            title,
            async (handle, token) =>
            {
                await work(handle, token).ConfigureAwait(false);
                return null;
            },
            initialDetail,
            canCancel,
            externalCancellationToken);
    }

    public async Task<T> RunTaskAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        ThrowIfDisposed();

        var now = DateTime.UtcNow;
        var sequence = Interlocked.Increment(ref _nextSequence);
        var id = $"task-{sequence}-{Guid.NewGuid():N}";
        var cts = externalCancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken, _disposeCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var token = cts.Token;

        var record = new TaskRecord
        {
            Id = id,
            Sequence = sequence,
            Category = category,
            Title = string.IsNullOrWhiteSpace(title) ? category.ToString() : title.Trim(),
            Detail = initialDetail?.Trim() ?? string.Empty,
            State = TaskCenterState.Running,
            ProgressPercent = null,
            CreatedUtc = now,
            StartedUtc = now,
            CanCancel = canCancel,
            Cts = cts
        };

        lock (_syncRoot)
        {
            _recordsById[id] = record;
            _orderedRecords.Add(record);
        }

        NotifyChanged(id, TaskCenterChangeKind.Added, isHighPriority: true);
        var handle = new TaskCenterTaskHandle(this, id, token);

        try
        {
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
        return RunTaskAsync<object?>(
            category,
            title,
            async (handle, token) =>
            {
                await work(handle, token).ConfigureAwait(false);
                return null;
            },
            initialDetail,
            canCancel,
            externalCancellationToken);
    }

    public bool CancelTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        CancellationTokenSource? ctsToCancel = null;
        Action? onCancelCallback = null;
        Action? cancelQueuedCompletion = null;
        bool stateChanged = false;

        lock (_syncRoot)
        {
            if (!_recordsById.TryGetValue(taskId, out var record))
            {
                return false;
            }

            if (!record.CanCancel || record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
            {
                return false;
            }

            if (record.State == TaskCenterState.Queued)
            {
                record.State = TaskCenterState.Cancelled;
                record.FinishedUtc = DateTime.UtcNow;
                record.CanCancel = false;
                ctsToCancel = record.Cts;
                onCancelCallback = record.OnCancelRequested;
                record.OnCancelRequested = null;
                cancelQueuedCompletion = record.CancelQueuedCompletion;
                record.CancelQueuedCompletion = null;
                stateChanged = true;
            }
            else if (record.State == TaskCenterState.Running)
            {
                record.State = TaskCenterState.Cancelling;
                record.CanCancel = false;
                ctsToCancel = record.Cts;
                onCancelCallback = record.OnCancelRequested;
                record.OnCancelRequested = null;
                stateChanged = true;
            }
        }

        if (!stateChanged)
        {
            return false;
        }

        try
        {
            ctsToCancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            onCancelCallback?.Invoke();
        }
        catch
        {
        }

        try
        {
            cancelQueuedCompletion?.Invoke();
        }
        catch
        {
        }

        NotifyChanged(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        return true;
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
            if (CancelTask(activeIds[i]))
            {
                cancelledCount++;
            }
        }

        return cancelledCount;
    }

    public int ClearCompletedHistory()
    {
        var removed = 0;
        var ctsToDispose = new List<CancellationTokenSource>();

        lock (_syncRoot)
        {
            for (var i = _orderedRecords.Count - 1; i >= 0; i--)
            {
                var record = _orderedRecords[i];
                if (record.State is TaskCenterState.Completed or TaskCenterState.Cancelled or TaskCenterState.Failed)
                {
                    _orderedRecords.RemoveAt(i);
                    _recordsById.Remove(record.Id);
                    record.OnCancelRequested = null;
                    record.CancelQueuedCompletion = null;
                    if (record.Cts != null)
                    {
                        ctsToDispose.Add(record.Cts);
                        record.Cts = null;
                    }

                    removed++;
                }
            }
        }

        for (var i = 0; i < ctsToDispose.Count; i++)
        {
            DisposeQuietly(ctsToDispose[i]);
        }

        if (removed > 0)
        {
            NotifyChanged(null, TaskCenterChangeKind.ClearedHistory, isHighPriority: true);
        }

        return removed;
    }

    public TaskCenterEntry? GetTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        lock (_syncRoot)
        {
            return _recordsById.TryGetValue(taskId, out var record)
                ? record.ToSnapshot()
                : null;
        }
    }

    public IReadOnlyList<TaskCenterEntry> GetSnapshot()
    {
        lock (_syncRoot)
        {
            var result = new TaskCenterEntry[_orderedRecords.Count];
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                result[i] = _orderedRecords[i].ToSnapshot();
            }

            return result;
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
            if (!string.IsNullOrWhiteSpace(entry.Detail))
            {
                sb.AppendLine($"  Detail: {entry.Detail}");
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
        }

        return sb.ToString();
    }

    internal void MarkRunning(string taskId, string? detail, double? progressPercent)
    {
        bool changed = false;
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
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            if (progressPercent.HasValue)
            {
                record.ProgressPercent = ClampProgress(progressPercent.Value);
            }

            changed = true;
        }

        if (changed)
        {
            NotifyChanged(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        }
    }

    internal void ReportProgress(string taskId, double? progressPercent, string? detail, string? title)
    {
        bool changed = false;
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
        }

        if (changed)
        {
            NotifyChanged(taskId, TaskCenterChangeKind.Updated, isHighPriority: false);
        }
    }

    internal void MarkCancelling(string taskId, string? detail)
    {
        bool changed = false;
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
            record.CanCancel = false;
            record.OnCancelRequested = null;
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            changed = true;
        }

        if (changed)
        {
            NotifyChanged(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        }
    }

    internal void CompleteTask(string taskId, string? detail = null)
    {
        CancellationTokenSource? ctsToDispose = null;
        bool changed = false;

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
            record.StartedUtc ??= record.CreatedUtc;
            record.FinishedUtc = DateTime.UtcNow;
            record.ProgressPercent = 100.0;
            record.CanCancel = false;
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            record.OnCancelRequested = null;
            record.CancelQueuedCompletion = null;
            ctsToDispose = record.Cts;
            record.Cts = null;
            changed = true;
        }

        DisposeQuietly(ctsToDispose);

        if (changed)
        {
            NotifyChanged(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        }
    }

    internal void MarkTaskCancelled(string taskId, string? detail = null)
    {
        CancellationTokenSource? ctsToDispose = null;
        bool changed = false;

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
            record.FinishedUtc = DateTime.UtcNow;
            record.CanCancel = false;
            if (detail != null)
            {
                record.Detail = detail.Trim();
            }

            record.OnCancelRequested = null;
            record.CancelQueuedCompletion = null;
            ctsToDispose = record.Cts;
            record.Cts = null;
            changed = true;
        }

        DisposeQuietly(ctsToDispose);

        if (changed)
        {
            NotifyChanged(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        }
    }

    internal void FailTask(string taskId, string errorSummary, string? diagnosticDetail = null)
    {
        CancellationTokenSource? ctsToDispose = null;
        bool changed = false;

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
            record.StartedUtc ??= record.CreatedUtc;
            record.FinishedUtc = DateTime.UtcNow;
            record.CanCancel = false;
            record.ErrorSummary = string.IsNullOrWhiteSpace(errorSummary) ? "Task failed." : errorSummary.Trim();
            record.DiagnosticDetail = diagnosticDetail?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(record.Detail))
            {
                record.Detail = record.ErrorSummary;
            }

            record.OnCancelRequested = null;
            record.CancelQueuedCompletion = null;
            ctsToDispose = record.Cts;
            record.Cts = null;
            changed = true;
        }

        DisposeQuietly(ctsToDispose);

        if (changed)
        {
            NotifyChanged(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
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
        }

        if (changed)
        {
            NotifyChanged(taskId, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        }
    }

    public void Dispose()
    {
        List<CancellationTokenSource> ctsToDispose;
        lock (_syncRoot)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ctsToDispose = new List<CancellationTokenSource>(_orderedRecords.Count);
            for (var i = 0; i < _orderedRecords.Count; i++)
            {
                var record = _orderedRecords[i];
                record.OnCancelRequested = null;
                if (record.Cts != null)
                {
                    ctsToDispose.Add(record.Cts);
                    record.Cts = null;
                }

                if (record.State == TaskCenterState.Queued)
                {
                    record.State = TaskCenterState.Cancelled;
                    record.FinishedUtc = DateTime.UtcNow;
                    record.CanCancel = false;
                    try
                    {
                        record.CancelQueuedCompletion?.Invoke();
                    }
                    catch
                    {
                    }
                }

                record.CancelQueuedCompletion = null;
            }
        }

        TaskChanged = null;
        _workChannel.Writer.TryComplete();
        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
        }

        for (var i = 0; i < ctsToDispose.Count; i++)
        {
            try
            {
                ctsToDispose[i].Cancel();
            }
            catch
            {
            }

            DisposeQuietly(ctsToDispose[i]);
        }

        DisposeQuietly(_disposeCts);
    }

    private bool TryTransitionQueuedToRunning(TaskRecord record)
    {
        lock (_syncRoot)
        {
            if (record.State != TaskCenterState.Queued || record.Cts == null || record.Cts.IsCancellationRequested)
            {
                return false;
            }

            record.State = TaskCenterState.Running;
            record.StartedUtc = DateTime.UtcNow;
            record.CancelQueuedCompletion = null;
        }

        NotifyChanged(record.Id, TaskCenterChangeKind.StateChanged, isHighPriority: true);
        return true;
    }

    private void EnsureWorkersStarted()
    {
        if (Interlocked.CompareExchange(ref _workersStarted, 1, 0) != 0)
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

    private async Task WorkerLoopAsync()
    {
        var reader = _workChannel.Reader;
        try
        {
            while (await reader.WaitToReadAsync(_disposeCts.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    if (_disposeCts.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        await item.ExecuteAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void NotifyChanged(string? taskId, TaskCenterChangeKind kind, bool isHighPriority)
    {
        TaskChanged?.Invoke(new TaskCenterChangeEvent(taskId, kind, isHighPriority));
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
        catch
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
        public string ErrorSummary { get; set; } = string.Empty;
        public string DiagnosticDetail { get; set; } = string.Empty;
        public bool CanCancel { get; set; }
        public CancellationTokenSource? Cts { get; set; }
        public Action? OnCancelRequested { get; set; }
        public Action? CancelQueuedCompletion { get; set; }

        public TaskCenterEntry ToSnapshot()
        {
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
                CanCancel = CanCancel
            };
        }
    }

    private readonly struct QueuedWorkItem
    {
        public QueuedWorkItem(TaskRecord record, Func<Task> executeAsync)
        {
            Record = record;
            ExecuteAsync = executeAsync;
        }

        public TaskRecord Record { get; }
        public Func<Task> ExecuteAsync { get; }
    }
}
