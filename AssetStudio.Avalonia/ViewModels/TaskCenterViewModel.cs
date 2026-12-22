#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class TaskCenterItemViewModel : ViewModelBase
{
    private readonly Action<string> _cancelAction;
    private TaskCenterCategory _category;
    private string _categoryLabel = string.Empty;
    private string _title = string.Empty;
    private string _detail = string.Empty;
    private TaskCenterState _state;
    private string _stateLabel = string.Empty;
    private double _progressPercent;
    private bool _isIndeterminate = true;
    private string _progressText = "...";
    private DateTime _createdUtc;
    private DateTime? _startedUtc;
    private DateTime? _finishedUtc;
    private string _elapsedText = "0.0s";
    private string _errorSummary = string.Empty;
    private string _diagnosticDetail = string.Empty;
    private bool _canCancel;

    public TaskCenterItemViewModel(
        TaskCenterEntry entry,
        LocalizationService localization,
        Action<string> cancelAction)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(cancelAction);

        Id = entry.Id;
        Sequence = entry.Sequence;
        _cancelAction = cancelAction;
        CancelCommand = new RelayCommand(() => _cancelAction(Id), () => CanCancel);

        UpdateFrom(entry, localization);
    }

    public string Id { get; }

    public long Sequence { get; }

    public RelayCommand CancelCommand { get; }

    public TaskCenterCategory Category
    {
        get => _category;
        private set => SetProperty(ref _category, value);
    }

    public string CategoryLabel
    {
        get => _categoryLabel;
        private set => SetProperty(ref _categoryLabel, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Detail
    {
        get => _detail;
        private set
        {
            if (SetProperty(ref _detail, value))
            {
                OnPropertyChanged(nameof(HasDetail));
            }
        }
    }

    public bool HasDetail => !string.IsNullOrWhiteSpace(_detail);

    public TaskCenterState State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(IsCompleted));
                OnPropertyChanged(nameof(IsCancelled));
                OnPropertyChanged(nameof(IsFailed));
            }
        }
    }

    public string StateLabel
    {
        get => _stateLabel;
        private set => SetProperty(ref _stateLabel, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set => SetProperty(ref _isIndeterminate, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    public DateTime CreatedUtc
    {
        get => _createdUtc;
        private set => SetProperty(ref _createdUtc, value);
    }

    public DateTime? StartedUtc
    {
        get => _startedUtc;
        private set => SetProperty(ref _startedUtc, value);
    }

    public DateTime? FinishedUtc
    {
        get => _finishedUtc;
        private set => SetProperty(ref _finishedUtc, value);
    }

    public string ElapsedText
    {
        get => _elapsedText;
        private set => SetProperty(ref _elapsedText, value);
    }

    public string ErrorSummary
    {
        get => _errorSummary;
        private set
        {
            if (SetProperty(ref _errorSummary, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public string DiagnosticDetail
    {
        get => _diagnosticDetail;
        private set
        {
            if (SetProperty(ref _diagnosticDetail, value))
            {
                OnPropertyChanged(nameof(HasDiagnosticDetail));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorSummary);

    public bool HasDiagnosticDetail => !string.IsNullOrWhiteSpace(_diagnosticDetail);

    public bool CanCancel
    {
        get => _canCancel;
        private set
        {
            if (SetProperty(ref _canCancel, value))
            {
                CancelCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsActive => _state is TaskCenterState.Queued or TaskCenterState.Running or TaskCenterState.Cancelling;
    public bool IsCompleted => _state == TaskCenterState.Completed;
    public bool IsCancelled => _state == TaskCenterState.Cancelled;
    public bool IsFailed => _state == TaskCenterState.Failed;

    public void UpdateFrom(TaskCenterEntry entry, LocalizationService localization)
    {
        Category = entry.Category;
        CategoryLabel = localization.GetString($"TaskCenter.Category.{entry.Category}");
        Title = entry.Title;
        Detail = entry.Detail;
        State = entry.State;
        StateLabel = localization.GetString($"TaskCenter.State.{entry.State}");
        IsIndeterminate = entry.IsIndeterminate && entry.IsActive;
        ProgressPercent = entry.ProgressPercent ?? (entry.State == TaskCenterState.Completed ? 100.0 : 0.0);
        ProgressText = entry.ProgressPercent.HasValue
            ? localization.FormatNumber(entry.ProgressPercent.Value, "0.#") + "%"
            : (entry.State == TaskCenterState.Completed ? "100%" : "...");
        CreatedUtc = entry.CreatedUtc;
        StartedUtc = entry.StartedUtc;
        FinishedUtc = entry.FinishedUtc;
        ElapsedText = FormatElapsed(entry.Elapsed, localization.CurrentCulture);
        ErrorSummary = entry.ErrorSummary;
        DiagnosticDetail = entry.DiagnosticDetail;
        CanCancel = entry.CanCancel;
    }

    public void RefreshLocalizedLabels(LocalizationService localization)
    {
        CategoryLabel = localization.GetString($"TaskCenter.Category.{_category}");
        StateLabel = localization.GetString($"TaskCenter.State.{_state}");
        if (!IsIndeterminate)
        {
            ProgressText = localization.FormatNumber(_progressPercent, "0.#") + "%";
        }
    }

    private static string FormatElapsed(TimeSpan elapsed, CultureInfo culture)
    {
        if (elapsed.TotalHours >= 1.0)
        {
            return elapsed.ToString(@"hh\:mm\:ss", culture);
        }

        if (elapsed.TotalMinutes >= 1.0)
        {
            return elapsed.ToString(@"mm\:ss", culture);
        }

        return elapsed.TotalSeconds.ToString("0.0", culture) + "s";
    }
}

public sealed class TaskCenterViewModel : ViewModelBase, IDisposable
{
    public const int DefaultThrottleMs = 50;

    private readonly TaskCenterService _service;
    private readonly bool _ownsService;
    private readonly LocalizationService _localization;
    private readonly Action<Action> _dispatchToUi;
    private readonly int _throttleMs;
    private readonly Func<long> _clockTicksProvider;
    private readonly object _uiSyncLock = new();
    private readonly object _timerLock = new();
    private readonly Dictionary<string, TaskCenterItemViewModel> _itemsById = new(StringComparer.Ordinal);

    private Timer? _trailingFlushTimer;
    private int _trailingFlushScheduled;
    private long _lastSyncTicks;
    private int _syncQueued;
    private int _resyncRequested;
    private int _pendingProgressUpdate;
    private int _uiRefreshCount;
    private string? _sessionIdFilter;
    private string? _projectKeyFilter;
    private int _disposed;

    private int _activeTaskCount;
    private int _queuedTaskCount;
    private int _runningTaskCount;
    private int _completedTaskCount;
    private int _failedTaskCount;
    private int _totalTaskCount;
    private int _cancellableActiveCount;
    private double _overallProgressPercent;
    private bool _isOverallIndeterminate;
    private bool _isPanelOpen;
    private string _statusBadgeText = string.Empty;
    private string _headerSummaryText = string.Empty;
    private string _lastDiagnosticsStatus = string.Empty;

    public TaskCenterViewModel(
        TaskCenterService? service = null,
        LocalizationService? localization = null,
        Action<Action>? dispatchToUi = null,
        int throttleMs = DefaultThrottleMs,
        Func<long>? clockTicksProvider = null)
    {
        _ownsService = service == null;
        _service = service ?? new TaskCenterService();
        _localization = localization ?? LocalizationService.Default;
        _dispatchToUi = dispatchToUi ?? (static action => action());
        _throttleMs = Math.Max(0, throttleMs);
        _clockTicksProvider = clockTicksProvider ?? (static () => Environment.TickCount64);
        _lastSyncTicks = _clockTicksProvider() - _throttleMs - 1;

        Tasks = new ObservableCollection<TaskCenterItemViewModel>();
        ActiveTasks = new ObservableCollection<TaskCenterItemViewModel>();
        HistoryTasks = new ObservableCollection<TaskCenterItemViewModel>();

        TogglePanelCommand = new RelayCommand(() => IsPanelOpen = !IsPanelOpen);
        OpenPanelCommand = new RelayCommand(() => IsPanelOpen = true);
        ClosePanelCommand = new RelayCommand(() => IsPanelOpen = false);
        CancelTaskCommand = new RelayCommand<string>(
            taskId =>
            {
                if (!string.IsNullOrWhiteSpace(taskId))
                {
                    _service.CancelTask(taskId);
                }
            },
            taskId => !string.IsNullOrWhiteSpace(taskId));
        CancelAllActiveCommand = new RelayCommand(
            ExecuteCancelAllActive,
            () => _cancellableActiveCount > 0);
        ClearCompletedHistoryCommand = new RelayCommand(
            ExecuteClearCompletedHistory,
            () => HasHistoryTasks);
        CopyDiagnosticsCommand = new AsyncRelayCommand(
            ExecuteCopyDiagnosticsAsync,
            canExecute: () => Volatile.Read(ref _disposed) == 0);

        _service.TaskChanged += OnServiceTaskChanged;
        _localization.CultureChanged += OnLocalizationCultureChanged;

        SyncFromServiceOnUi();
    }

    public event Action<bool>? PanelOpenChanged;

    public TaskCenterService Service => _service;

    public ObservableCollection<TaskCenterItemViewModel> Tasks { get; }
    public ObservableCollection<TaskCenterItemViewModel> ActiveTasks { get; }
    public ObservableCollection<TaskCenterItemViewModel> HistoryTasks { get; }

    public RelayCommand TogglePanelCommand { get; }
    public RelayCommand OpenPanelCommand { get; }
    public RelayCommand ClosePanelCommand { get; }
    public RelayCommand<string> CancelTaskCommand { get; }
    public RelayCommand CancelAllActiveCommand { get; }
    public RelayCommand ClearCompletedHistoryCommand { get; }
    public AsyncRelayCommand CopyDiagnosticsCommand { get; }

    public Func<string, Task<bool>>? CopyToClipboardAsync { get; set; }

    public string? SessionIdFilter
    {
        get => _sessionIdFilter;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (SetProperty(ref _sessionIdFilter, normalized) && Volatile.Read(ref _disposed) == 0)
            {
                ScheduleUiSync(forceImmediate: true);
            }
        }
    }

    public string? ProjectKeyFilter
    {
        get => _projectKeyFilter;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (SetProperty(ref _projectKeyFilter, normalized) && Volatile.Read(ref _disposed) == 0)
            {
                ScheduleUiSync(forceImmediate: true);
            }
        }
    }

    public int UiRefreshCount => Volatile.Read(ref _uiRefreshCount);

    public int ActiveTaskCount
    {
        get => _activeTaskCount;
        private set
        {
            if (SetProperty(ref _activeTaskCount, value))
            {
                OnPropertyChanged(nameof(HasActiveTasks));
            }
        }
    }

    public int QueuedTaskCount
    {
        get => _queuedTaskCount;
        private set => SetProperty(ref _queuedTaskCount, value);
    }

    public int RunningTaskCount
    {
        get => _runningTaskCount;
        private set => SetProperty(ref _runningTaskCount, value);
    }

    public int CompletedTaskCount
    {
        get => _completedTaskCount;
        private set => SetProperty(ref _completedTaskCount, value);
    }

    public int FailedTaskCount
    {
        get => _failedTaskCount;
        private set
        {
            if (SetProperty(ref _failedTaskCount, value))
            {
                OnPropertyChanged(nameof(HasFailedTasks));
            }
        }
    }

    public int TotalTaskCount
    {
        get => _totalTaskCount;
        private set
        {
            if (SetProperty(ref _totalTaskCount, value))
            {
                OnPropertyChanged(nameof(HasAnyTasks));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public bool HasActiveTasks => _activeTaskCount > 0;
    public bool HasFailedTasks => _failedTaskCount > 0;
    public bool HasHistoryTasks => HistoryTasks.Count > 0;
    public bool HasAnyTasks => _totalTaskCount > 0;
    public bool IsEmpty => _totalTaskCount == 0;

    public double OverallProgressPercent
    {
        get => _overallProgressPercent;
        private set => SetProperty(ref _overallProgressPercent, value);
    }

    public bool IsOverallIndeterminate
    {
        get => _isOverallIndeterminate;
        private set => SetProperty(ref _isOverallIndeterminate, value);
    }

    public bool IsPanelOpen
    {
        get => _isPanelOpen;
        set
        {
            if (SetProperty(ref _isPanelOpen, value))
            {
                PanelOpenChanged?.Invoke(value);
            }
        }
    }

    public string StatusBadgeText
    {
        get => _statusBadgeText;
        private set => SetProperty(ref _statusBadgeText, value);
    }

    public string HeaderSummaryText
    {
        get => _headerSummaryText;
        private set => SetProperty(ref _headerSummaryText, value);
    }

    public string LastDiagnosticsStatus
    {
        get => _lastDiagnosticsStatus;
        private set => SetProperty(ref _lastDiagnosticsStatus, value);
    }

    public void FlushPendingUpdates()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ScheduleUiSync(forceImmediate: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _service.TaskChanged -= OnServiceTaskChanged;
        _localization.CultureChanged -= OnLocalizationCultureChanged;

        lock (_timerLock)
        {
            if (_trailingFlushTimer != null)
            {
                _trailingFlushTimer.Dispose();
                _trailingFlushTimer = null;
            }
            Interlocked.Exchange(ref _trailingFlushScheduled, 0);
        }

        CopyToClipboardAsync = null;

        _dispatchToUi(() =>
        {
            lock (_uiSyncLock)
            {
                _itemsById.Clear();
                Tasks.Clear();
                ActiveTasks.Clear();
                HistoryTasks.Clear();
            }

            CopyDiagnosticsCommand.NotifyCanExecuteChanged();
        });

        if (_ownsService)
        {
            _service.Dispose();
        }
    }

    private void OnServiceTaskChanged(TaskCenterChangeEvent change)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (change.IsHighPriority)
        {
            ScheduleUiSync(forceImmediate: true);
            return;
        }

        var now = _clockTicksProvider();
        var prev = Interlocked.Read(ref _lastSyncTicks);
        if (_throttleMs > 0 && now - prev < _throttleMs)
        {
            Volatile.Write(ref _pendingProgressUpdate, 1);
            var remainingMs = Math.Max(1, _throttleMs - (int)Math.Min(_throttleMs, Math.Max(0, now - prev)));
            EnsureTrailingFlushScheduled(remainingMs);
            return;
        }

        if (Interlocked.CompareExchange(ref _lastSyncTicks, now, prev) != prev)
        {
            Volatile.Write(ref _pendingProgressUpdate, 1);
            EnsureTrailingFlushScheduled(Math.Max(1, _throttleMs));
            return;
        }

        ScheduleUiSync(forceImmediate: false);
    }

    private void EnsureTrailingFlushScheduled(int delayMs)
    {
        if (Volatile.Read(ref _disposed) != 0 || _throttleMs <= 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _trailingFlushScheduled, 1, 0) != 0)
        {
            return;
        }

        lock (_timerLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _trailingFlushScheduled, 0);
                return;
            }

            if (_trailingFlushTimer == null)
            {
                _trailingFlushTimer = new Timer(OnTrailingFlushTimerFired, null, delayMs, Timeout.Infinite);
            }
            else
            {
                _trailingFlushTimer.Change(delayMs, Timeout.Infinite);
            }
        }
    }

    private void OnTrailingFlushTimerFired(object? state)
    {
        Interlocked.Exchange(ref _trailingFlushScheduled, 0);
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _pendingProgressUpdate) == 0)
        {
            return;
        }

        ScheduleUiSync(forceImmediate: true);
    }

    private void ScheduleUiSync(bool forceImmediate)
    {
        if (forceImmediate)
        {
            Interlocked.Exchange(ref _lastSyncTicks, _clockTicksProvider());
        }

        Volatile.Write(ref _pendingProgressUpdate, 0);
        Volatile.Write(ref _resyncRequested, 1);
        if (Interlocked.Exchange(ref _syncQueued, 1) != 0)
        {
            return;
        }

        _dispatchToUi(() =>
        {
            try
            {
                while (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _resyncRequested, 0) != 0)
                {
                    SyncFromServiceOnUi();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _syncQueued, 0);
            }

            if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _resyncRequested) != 0)
            {
                ScheduleUiSync(forceImmediate: false);
            }
        });
    }

    private void SyncFromServiceOnUi()
    {
        lock (_uiSyncLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Interlocked.Increment(ref _uiRefreshCount);

            var sessionFilter = _sessionIdFilter;
            var projectFilter = _projectKeyFilter;
            var rawSnapshot = sessionFilter != null
                ? _service.GetSessionSnapshot(sessionFilter)
                : _service.GetSnapshot();
            var snapshot = projectFilter != null
                ? FilterByProject(rawSnapshot, projectFilter)
                : rawSnapshot;
            var liveIds = new HashSet<string>(snapshot.Count, StringComparer.Ordinal);

            var activeCount = 0;
            var queuedCount = 0;
            var runningCount = 0;
            var completedCount = 0;
            var failedCount = 0;
            var cancellableActiveCount = 0;
            double determinateSum = 0.0;
            var determinateCount = 0;
            var anyIndeterminateActive = false;

            // Display newest entries first while mutating existing ViewModels in-place.
            var desiredOrder = new List<TaskCenterItemViewModel>(snapshot.Count);
            var desiredActive = new List<TaskCenterItemViewModel>();
            var desiredHistory = new List<TaskCenterItemViewModel>();

            for (var i = snapshot.Count - 1; i >= 0; i--)
            {
                var entry = snapshot[i];
                liveIds.Add(entry.Id);

                if (!_itemsById.TryGetValue(entry.Id, out var vm))
                {
                    vm = new TaskCenterItemViewModel(entry, _localization, id => _service.CancelTask(id));
                    _itemsById[entry.Id] = vm;
                }
                else
                {
                    vm.UpdateFrom(entry, _localization);
                }

                desiredOrder.Add(vm);

                if (entry.IsActive)
                {
                    activeCount++;
                    desiredActive.Add(vm);
                    if (entry.State == TaskCenterState.Queued)
                    {
                        queuedCount++;
                    }
                    else
                    {
                        runningCount++;
                    }

                    if (entry.CanCancel)
                    {
                        cancellableActiveCount++;
                    }

                    if (entry.ProgressPercent.HasValue)
                    {
                        determinateSum += entry.ProgressPercent.Value;
                        determinateCount++;
                    }
                    else
                    {
                        anyIndeterminateActive = true;
                    }
                }
                else
                {
                    desiredHistory.Add(vm);
                    if (entry.State == TaskCenterState.Completed)
                    {
                        completedCount++;
                    }
                    else if (entry.State == TaskCenterState.Failed)
                    {
                        failedCount++;
                    }
                }
            }

            // Remove purged history items from lookup map
            if (_itemsById.Count != liveIds.Count)
            {
                var staleIds = new List<string>();
                foreach (var key in _itemsById.Keys)
                {
                    if (!liveIds.Contains(key))
                    {
                        staleIds.Add(key);
                    }
                }

                for (var i = 0; i < staleIds.Count; i++)
                {
                    _itemsById.Remove(staleIds[i]);
                }
            }

            ReconcileCollection(Tasks, desiredOrder);
            ReconcileCollection(ActiveTasks, desiredActive);
            ReconcileCollection(HistoryTasks, desiredHistory);

            ActiveTaskCount = activeCount;
            QueuedTaskCount = queuedCount;
            RunningTaskCount = runningCount;
            CompletedTaskCount = completedCount;
            FailedTaskCount = failedCount;
            TotalTaskCount = snapshot.Count;

            if (_cancellableActiveCount != cancellableActiveCount)
            {
                _cancellableActiveCount = cancellableActiveCount;
                CancelAllActiveCommand.NotifyCanExecuteChanged();
            }

            OverallProgressPercent = determinateCount > 0
                ? Math.Clamp(determinateSum / determinateCount, 0.0, 100.0)
                : 0.0;
            IsOverallIndeterminate = activeCount > 0 && determinateCount == 0 && anyIndeterminateActive;

            OnPropertyChanged(nameof(HasHistoryTasks));
            ClearCompletedHistoryCommand.NotifyCanExecuteChanged();

            RefreshSummaryStrings();
        }
    }

    private static void ReconcileCollection(
        ObservableCollection<TaskCenterItemViewModel> target,
        List<TaskCenterItemViewModel> desired)
    {
        if (target.Count == desired.Count)
        {
            var identical = true;
            for (var i = 0; i < target.Count; i++)
            {
                if (!ReferenceEquals(target[i], desired[i]))
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
            {
                return;
            }
        }

        if (desired.Count == 0)
        {
            target.Clear();
            return;
        }

        var desiredSet = new HashSet<TaskCenterItemViewModel>(desired);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            if (i < target.Count)
            {
                if (!ReferenceEquals(target[i], item))
                {
                    var existingIndex = target.IndexOf(item);
                    if (existingIndex >= 0)
                    {
                        target.Move(existingIndex, i);
                    }
                    else
                    {
                        target.Insert(i, item);
                    }
                }
            }
            else
            {
                target.Add(item);
            }
        }
    }

    private static IReadOnlyList<TaskCenterEntry> FilterByProject(IReadOnlyList<TaskCenterEntry> entries, string projectKey)
    {
        var filtered = new List<TaskCenterEntry>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].ProjectKey, projectKey, StringComparison.Ordinal))
            {
                filtered.Add(entries[i]);
            }
        }

        return filtered;
    }

    private void ExecuteCancelAllActive()
    {
        if (_sessionIdFilter != null)
        {
            _service.CancelSessionTasks(_sessionIdFilter);
            return;
        }

        if (_projectKeyFilter != null)
        {
            _service.CancelProjectTasks(_projectKeyFilter);
            return;
        }

        _service.CancelAllActive();
    }

    private void ExecuteClearCompletedHistory()
    {
        var cleared = _sessionIdFilter != null
            ? _service.ClearCompletedHistoryForSession(_sessionIdFilter)
            : _service.ClearCompletedHistory();
        if (cleared > 0)
        {
            LastDiagnosticsStatus = _localization.FormatPlural(
                "TaskCenter.HistoryCleared.Singular",
                "TaskCenter.HistoryCleared.Plural",
                cleared);
        }
    }

    private async Task ExecuteCopyDiagnosticsAsync()
    {
        var report = _service.BuildDiagnosticsReport(_localization);
        if (CopyToClipboardAsync != null && await CopyToClipboardAsync(report))
        {
            LastDiagnosticsStatus = _localization.GetString("TaskCenter.DiagnosticsCopied");
        }
        else
        {
            LastDiagnosticsStatus = _localization.GetString("TaskCenter.DiagnosticsUnavailable");
        }
    }

    private void RefreshSummaryStrings()
    {
        if (_activeTaskCount > 0)
        {
            StatusBadgeText = _localization.FormatPlural(
                "TaskCenter.StatusBadge.Active.Singular",
                "TaskCenter.StatusBadge.Active.Plural",
                _activeTaskCount);
        }
        else if (_failedTaskCount > 0)
        {
            StatusBadgeText = _localization.FormatPlural(
                "TaskCenter.StatusBadge.Failed.Singular",
                "TaskCenter.StatusBadge.Failed.Plural",
                _failedTaskCount);
        }
        else
        {
            StatusBadgeText = _localization.GetString("TaskCenter.StatusBadge.Idle");
        }

        HeaderSummaryText = _localization.FormatString(
            "TaskCenter.HeaderSummary",
            _localization.FormatNumber(_activeTaskCount),
            _localization.FormatNumber(_queuedTaskCount),
            _localization.FormatNumber(_completedTaskCount),
            _localization.FormatNumber(_failedTaskCount));
    }

    private void OnLocalizationCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        _dispatchToUi(() =>
        {
            lock (_uiSyncLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                foreach (var item in Tasks)
                {
                    item.RefreshLocalizedLabels(_localization);
                }

                RefreshSummaryStrings();
            }
        });
    }
}
